$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'CiGate.ps1'))
if ($script:OrgExplorerLoadedScripts['CiGate.ps1'] -cne $_depPath) { . $_depPath }

function Get-CiHealthSourceRevision($Run) {
    if ($Run.event -cne 'pull_request') { return $Run.head_sha }
    if (!$Run.Contains('referenced_workflows') -or !$Run.Contains('pull_requests')) {
        throw 'Immutable tested PR merge source is unavailable in the authenticated run.'
    }
    $references = @($Run.referenced_workflows | Where-Object {
        $_.path -clike "$FilesystemHealthRepository/.github/workflows/scale-verification.yml@*" -or
        $_.path -clike "$FilesystemHealthRepository/.github/workflows/release-verification.yml@*"
    })
    if (!$references.Count) { throw 'Immutable tested PR merge source is unavailable in the authenticated run.' }
    $revision = $references[0].sha
    $mergeRef = $references[0].ref
    if ($revision -cnotmatch '^[0-9a-f]{40}\z' -or $mergeRef -cnotmatch '^refs/pull/([1-9][0-9]*)/merge\z') {
        throw 'Invalid authenticated PR workflow source.'
    }
    $number = $Matches[1]
    foreach ($reference in $references) {
        if ($reference.sha -cne $revision -or $reference.ref -cne $mergeRef -or
            !$reference.path.EndsWith("@$revision", [StringComparison]::Ordinal)) {
            throw 'Ambiguous authenticated PR workflow source.'
        }
    }
    $pullRequests = @($Run.pull_requests | Where-Object { [string]$_.number -ceq $number })
    if ($pullRequests.Count -ne 1 -or $pullRequests[0].head.sha -cne $Run.head_sha -or
        $pullRequests[0].head.repo.id -ne $Run.head_repository.id -or
        $pullRequests[0].base.repo.id -ne $Run.repository.id -or
        $pullRequests[0].base.sha -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Tested merge source is not bound to the authenticated run PR snapshot.'
    }
    $commit = Invoke-HealthApi "git/commits/$revision"
    if ($commit.sha -cne $revision -or @($commit.parents).Count -ne 2 -or
        $commit.parents[0].sha -cne $pullRequests[0].base.sha -or $commit.parents[1].sha -cne $Run.head_sha) {
        throw 'Tested merge source is not bound to the authenticated PR base/head.'
    }
    return $revision
}

function Get-CiHealthSelection($Run, $Artifacts, $Descriptors, [string]$WorkingDirectory, [scriptblock]$DownloadArtifact) {
    $result = @{ state = 'legacy'; contractVersion = $null; revision = $Run.head_sha; rows = @{}; artifactId = $null; diagnostic = $null }
    if ($Run.path -cne '.github/workflows/ci.yml') { return $result }
    try {
        $readApi = {
            param($Endpoint, $Paginate)
            Invoke-HealthApi ($Endpoint -creplace "^repos/$FilesystemHealthRepository/", '')
        }
        $result.revision = Get-CiHealthSourceRevision $Run
        $version = Get-SourceCiAcceptanceVersion -Revision $result.revision -ReadApi $readApi
        if (!$version) { return $result }
        $result.contractVersion = $version
        $policy = Get-ApprovedCiAcceptancePolicy $version
        $result.state = 'unavailable'
        $name = "ci-selection-attempt-$($Run.run_attempt)"
        $matches = @($Artifacts | Where-Object name -CEQ $name)
        if ($matches.Count -ne 1) { throw 'Missing or duplicate consuming-attempt CI selection artifact.' }
        $artifact = $matches[0]
        Assert-CiHealthArtifact $artifact $Run $name
        $result.artifactId = [string]$artifact.id
        $directory = Join-Path $WorkingDirectory 'ci-selection'
        & $DownloadArtifact $FilesystemHealthRepository ([string]$artifact.id) $directory
        foreach ($entry in Get-ChildItem -LiteralPath $directory -Recurse -Force) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'CI selection must not contain filesystem links.' }
        }
        $selection = Get-Content -LiteralPath (Join-Path $directory 'selection.json') -Raw |
            ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
        if (($selection.schemaVersion -isnot [int] -and $selection.schemaVersion -isnot [long]) -or
            $selection.schemaVersion -ne $policy.selectionSchemaVersion -or $selection.contractVersion -cne $version -or
            $selection.repository -cne $FilesystemHealthRepository -or $selection.runId -cne [string]$Run.id -or
            $selection.consumingAttempt -cne [string]$Run.run_attempt -or
            $selection.runHeadRevision -cne $Run.head_sha -or $selection.revision -cne $result.revision -or
            $selection.accepted -isnot [bool] -or $selection.hasReusedWorkers -isnot [bool]) {
            throw 'CI selection does not bind this repository, candidate head, run and consuming attempt.'
        }
        if ($version -ceq 'ci-two-tier-v2') {
            if (!$selection.Contains('tier') -or $selection.tier -cne $policy.tier -or
                !$selection.Contains('sourcePolicies') -or $selection.sourcePolicies -isnot [Collections.IDictionary] -or
                $selection.sourcePolicies.acceptance -cne $version -or
                !$selection.Contains('selections') -or $selection.selections -isnot [Collections.IDictionary] -or
                $selection.selections.core -cne $policy.coreSelector -or
                $selection.selections.coreSelectionId -cne $policy.coreSelectionId -or
                $selection.selections.filesystem -cne $policy.filesystemSelector -or
                $selection.selections.higherTierGraphExcluded -cne $policy.higherTierGraphSelector -or
                $selection.selections.higherTierGraphSelectionId -cne $policy.higherTierGraphSelectionId) {
                throw 'CI selection does not bind the authenticated two-tier selection contract.'
            }
        }
        $workers = @($Descriptors | Where-Object { $_.kind -cin @('core', 'filesystem', 'desktop', 'high-resolution') })
        if (@($selection.workers).Count -ne $workers.Count) { throw 'CI selection lacks the exact required worker set.' }
        foreach ($descriptor in $workers) {
            $rows = @($selection.workers | Where-Object worker -CEQ $descriptor.lane)
            if ($rows.Count -ne 1) { throw "Missing or duplicate CI selection worker: $($descriptor.lane)." }
            $result.rows[$descriptor.lane] = $rows[0]
        }
        $result.revision = $selection.revision
        $result.state = 'available'
    } catch {
        $result.state = 'unavailable'
        $result.diagnostic = "CI execution provenance unavailable: $($_.Exception.Message) No execution or reuse is inferred from API job IDs/attempts."
    }
    return $result
}

function Assert-CiHealthArtifact($Artifact, $Run, [string]$Name) {
    if ([string]$Artifact.id -cnotmatch '^[1-9][0-9]*\z' -or $Artifact.name -cne $Name -or
        $Artifact.expired -isnot [bool] -or $Artifact.expired -or $Artifact.size_in_bytes -le 0 -or
        $Artifact.workflow_run.id -ne $Run.id -or $Artifact.workflow_run.head_sha -cne $Run.head_sha -or
        $Artifact.workflow_run.repository_id -ne $Run.repository.id -or
        $Artifact.workflow_run.head_repository_id -ne $Run.head_repository.id) {
        throw "Selected artifact $Name is expired, unavailable or mismatched to the authenticated run/source."
    }
}

function Get-CiHealthWorkerOrigin($Selection, $Descriptor, $Run) {
    if ($Selection.state -cne 'available') { throw $Selection.diagnostic }
    $row = $Selection.rows[$Descriptor.lane]
    $authenticated = if ($row.Contains('originAuthenticated')) { $row.originAuthenticated } else { $row.accepted }
    if ($authenticated -isnot [bool] -or !$authenticated) { throw "Worker selection origin refused: $($row.reason)" }
    $native = $Descriptor.kind -cin @('desktop', 'high-resolution')
    $partition = if ($native) { $Descriptor.lane.Substring($Descriptor.kind.Length + 1) } else { '' }
    if ($row.lane -cne $Descriptor.kind -or $row.partition -cne $partition -or
        $row.dependencyResult -cnotin @('success', 'failure', 'cancelled', 'skipped') -or
        $row.producerAttempt -isnot [string] -or $row.producerAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        [long]$row.producerAttempt -gt [long]$Run.run_attempt -or $row.originAttempt -cne $row.producerAttempt -or
        $row.execution -cne $(if ($row.producerAttempt -ceq [string]$Run.run_attempt) { 'new' } else { 'reused' }) -or
        $row.effectiveJobId -ne $Descriptor.job.id -or $row.effectiveStatus -cne $Descriptor.job.status -or
        $row.effectiveResult -cne $Descriptor.job.conclusion -or
        ($row.execution -ceq 'reused' -and
            ($Descriptor.job.status -cne 'completed' -or $Descriptor.job.conclusion -cne 'success'))) {
        throw 'Worker selection origin/current effective outcome is missing or mismatched.'
    }
    if ((($native -and $Descriptor.job.conclusion -ceq 'success') -or $row.artifactId) -and
        ($row.artifactId -isnot [string] -or $row.artifactId -cnotmatch '^[1-9][0-9]*\z' -or
            $row.artifactName -cne "$($Descriptor.lane)-attempt-$($row.producerAttempt)")) {
        throw 'Worker selection lacks its original artifact identity/name.'
    }
    if ($Selection.contractVersion -ceq 'ci-two-tier-v2' -and
        $Descriptor.job.status -ceq 'completed' -and $Descriptor.job.conclusion -ceq 'success') {
        $expectedSelection = Get-LowerTierWorkerSelection $Selection.contractVersion $Descriptor.lane
        if (!$row.Contains('selection') -or $row.selection -cne $expectedSelection) {
            throw 'Worker selection lacks its authenticated two-tier selection identity.'
        }
    }
    return $row
}

function New-CiWorkerReference($Selection, $Row, $Descriptor, $Run, $History, [bool]$Trusted, [bool]$PublishObservations,
    [string]$WriterRevision) {
    $namespace = if ($Trusted) { 'lanes' } else { 'observations' }
    $path = "$namespace/$($Run.id)/$($Row.producerAttempt)/$($Descriptor.lane).json"
    $contractVersion = $Selection.contractVersion
    $originals = @(if ($History) { $History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq $(if ($Trusted) { 'lane-health' } else { 'lane-observation' }) -and
        $_.runId -ceq [string]$Run.id -and $_.runAttempt -ceq $Row.producerAttempt -and $_.lane -ceq $Descriptor.lane
    } })
    $original = if ($originals.Count -eq 1) { $originals[0] } else { $null }
    $bound = $original -and $original.revision -ceq $Selection.revision -and
        (!$Row.artifactId -or [string]$original.evidence.artifactId -ceq $Row.artifactId) -and
        ($contractVersion -cne 'ci-two-tier-v2' -or (
            (!$original.Contains('executionOrigin') -or $original.executionOrigin.contractVersion -ceq 'ci-two-tier-v2') -and
            ($Descriptor.lane -cne 'core' -or $original.selector -ceq $LowerTierCoreFilter)
        ))
    $available = $bound -and $original.validation -ceq 'success' -and $null -ne $original.measurements
    $reference = [ordered]@{
        schemaVersion = 1; recordType = 'ci-worker-reference'; contractVersion = $contractVersion
        repository = $FilesystemHealthRepository; worker = $Descriptor.lane
        revision = $Selection.revision; runId = [string]$Run.id; runAttempt = [string]$Run.run_attempt
        controllerRevision = $Run.head_sha; writerRevision = $WriterRevision
        producerAttempt = $Row.producerAttempt; workflowPath = $Run.path
        sourceEvent = $Run.event; sourceBranch = $Run.head_branch; sourceRepository = $Run.head_repository.full_name
        authority = if ($Trusted) { 'trusted-main-push' } elseif ($PublishObservations) { 'trusted-controller-observation' } else { 'untrusted-observation' }
        baselineEligible = $false; comparisonInputEligible = $false; measurements = $null
        observedAt = [DateTimeOffset]::UtcNow.ToString('O')
        effectiveJobId = $Descriptor.job.id; jobOutcome = $Descriptor.job.conclusion
        selectionArtifactId = $Selection.artifactId
        originalObservation = @{
            path = $path; revision = $Selection.revision; runId = [string]$Run.id; runAttempt = $Row.producerAttempt
            state = if ($available) { 'retained' } elseif ($original) { 'rejected' } else { 'unavailable' }
            validation = if ($bound) { $original.validation } else { $null }
            measuredAt = if ($bound) { $original.measuredAt } else { $null }
            executionSeconds = if ($bound -and $original.measurements) { $original.measurements.executionSeconds } else { $null }
            hosted = if ($bound) { $original.hosted } else { $null }
            jobId = if ($bound) { $original.jobId } else { $null }
            artifactId = if ($bound) { [string]$original.evidence.artifactId } else { $Row.artifactId }
            artifactName = if ($bound -and $original.evidence.Contains('artifactName')) { $original.evidence.artifactName } else { $Row.artifactName }
        }
        diagnostics = @('Reused execution: not a new timing sample or a fresh complete same-attempt cohort.') +
            $(if (!$available) { @('Original observation unavailable or rejected; retained history is not repaired or upgraded from later successful selection.') } else { @() })
    }
    if ($contractVersion -ceq 'ci-two-tier-v2') {
        $reference.tier = 'lower-tier-ci'
        $reference.selection = Get-LowerTierWorkerSelection $contractVersion $Descriptor.lane
    }
    return $reference
}

function Assert-CiWorkerReference($Record, [string]$Path) {
    $qualified = Test-QualifiedHealthSource $Record.sourceEvent $Record.sourceBranch $Record.sourceRepository
    $original = $Record.originalObservation
    $namespace = if ($qualified) { 'lanes' } else { 'observations' }
    Assert-HealthNumber $Record.schemaVersion 'schemaVersion'
    foreach ($field in @('worker', 'revision', 'controllerRevision', 'runId', 'runAttempt', 'producerAttempt',
        'workflowPath', 'sourceEvent', 'sourceBranch', 'sourceRepository', 'authority', 'selectionArtifactId')) {
        if ($Record[$field] -isnot [string] -or [string]::IsNullOrWhiteSpace($Record[$field])) {
            throw "Invalid CI reuse reference field: $field."
        }
    }
    if ($Record.schemaVersion -ne 1 -or $Record.recordType -cne 'ci-worker-reference' -or
        $Record.contractVersion -cnotin @('ci-retry-v1', 'ci-two-tier-v2') -or $Record.repository -cne $FilesystemHealthRepository -or
        $Record.worker -cnotmatch '^(core|filesystem|desktop-(people|workspace)|high-resolution-(reading|context))\z' -or
        $Record.revision -cnotmatch '^[0-9a-f]{40}\z' -or $Record.runId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.controllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.runAttempt -cnotmatch '^[1-9][0-9]*\z' -or $Record.producerAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        [long]$Record.producerAttempt -ge [long]$Record.runAttempt -or
        $Record.workflowPath -cne '.github/workflows/ci.yml' -or
        $Record.sourceEvent -cnotin @('push', 'schedule', 'workflow_run', 'pull_request', 'workflow_dispatch') -or
        $Record.authority -cne $(if ($qualified) { 'trusted-main-push' } else { 'trusted-controller-observation' }) -or
        $Record.baselineEligible -isnot [bool] -or $Record.baselineEligible -or
        $Record.comparisonInputEligible -isnot [bool] -or $Record.comparisonInputEligible -or
        $null -ne $Record.measurements -or $Record.jobOutcome -cne 'success' -or
        $Record.selectionArtifactId -cnotmatch '^[1-9][0-9]*\z' -or
        $Path -cne "ci-worker-references/$($Record.runId)/$($Record.runAttempt)/$($Record.worker).json" -or
        $original.path -cne "$namespace/$($Record.runId)/$($Record.producerAttempt)/$($Record.worker).json" -or
        $original.revision -cne $Record.revision -or $original.runId -cne $Record.runId -or
        $original.runAttempt -cne $Record.producerAttempt -or $original.state -cnotin @('retained', 'rejected', 'unavailable')) {
        throw 'Invalid CI worker reuse reference; reuse cannot become a measurement or comparison input.'
    }
    if ($Record.contractVersion -ceq 'ci-two-tier-v2' -and
        (!$Record.Contains('tier') -or $Record.tier -cne 'lower-tier-ci' -or
         !$Record.Contains('selection') -or $Record.selection -cne (Get-LowerTierWorkerSelection 'ci-two-tier-v2' $Record.worker))) {
        throw 'Invalid two-tier CI worker reuse reference; tier or selection binding is missing or mismatched.'
    }
    Assert-HealthDate $Record.observedAt 'observedAt'
    if ($Record.writerRevision -and $Record.writerRevision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Invalid CI reference writer revision.' }
    if ($null -eq $original.validation -and ($null -ne $original.measuredAt -or $null -ne $original.executionSeconds -or
        $null -ne $original.hosted -or $null -ne $original.jobId)) {
        throw 'Unavailable original observation cannot supply invented measurements or clocks.'
    }
    if ($null -ne $original.validation -and $original.validation -cnotin @('success', 'failure', 'incomplete', 'cancelled', 'skipped')) {
        throw 'Invalid original observation outcome.'
    }
    if ($original.state -ceq 'unavailable' -and $null -ne $original.validation) { throw 'Unavailable original observation acquired a verdict.' }
    if ($original.artifactId -and ($original.artifactId -isnot [string] -or $original.artifactId -cnotmatch '^[1-9][0-9]*\z')) {
        throw 'Invalid original observation artifact identity.'
    }
    if ($original.artifactName -and $original.artifactName -cne "$($Record.worker)-attempt-$($Record.producerAttempt)") {
        throw 'Invalid original observation artifact name.'
    }
    if ($original.state -ceq 'retained') {
        if ($original.validation -cne 'success') { throw 'A reused reference cannot upgrade a failed original observation.' }
        Assert-HealthNumber $original.executionSeconds 'original.executionSeconds'
        Assert-HealthDate $original.measuredAt 'original.measuredAt'
        if ([DateTimeOffset]$original.measuredAt -gt [DateTimeOffset]$Record.observedAt) {
            throw 'Original measurement is later than the reuse observation.'
        }
    }

}

function Assert-CiWorkerReferenceHistory($History) {
    $originals = @{}
    foreach ($record in $History.records) {
        if ($record.Contains('recordType') -and $record.recordType -cin @('lane-health', 'lane-observation')) {
            $namespace = if ($record.recordType -ceq 'lane-health') { 'lanes' } else { 'observations' }
            $originals["$namespace/$($record.runId)/$($record.runAttempt)/$($record.lane).json"] = $record
        }
    }
    foreach ($record in $History.records) {
        if (!$record.Contains('recordType') -or $record.recordType -cne 'ci-worker-reference') { continue }
        $snapshot = $record.originalObservation
        if ($null -eq $snapshot.validation) { continue }
        $original = $originals[$snapshot.path]
        if (!$original -or $original.revision -cne $record.revision -or
            $original.validation -cne $snapshot.validation -or $original.measuredAt -cne $snapshot.measuredAt -or
            $original.jobId -ne $snapshot.jobId -or [string]$original.evidence.artifactId -cne $snapshot.artifactId -or
            ($original.evidence.Contains('artifactName') -and $original.evidence.artifactName -cne $snapshot.artifactName) -or
            $(if ($original.measurements) { $original.measurements.executionSeconds } else { $null }) -ne $snapshot.executionSeconds -or
            ($record.contractVersion -ceq 'ci-two-tier-v2' -and (
                ($original.Contains('executionOrigin') -and $original.executionOrigin.contractVersion -cne 'ci-two-tier-v2') -or
                ($record.worker -ceq 'core' -and $original.selector -cne $LowerTierCoreFilter)
            )) -or
            ((ConvertTo-HealthCanonicalValue $original.hosted | ConvertTo-Json -Depth 20 -Compress) -cne
                (ConvertTo-HealthCanonicalValue $snapshot.hosted | ConvertTo-Json -Depth 20 -Compress))) {
            throw 'CI reuse reference changed or lost its immutable original observation.'
        }
    }
}
