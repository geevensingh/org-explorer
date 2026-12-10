param(
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$RunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$RunAttempt,
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [switch]$AllowLocalFixture,
    [switch]$Publish,
    [switch]$PublishObservations,
    [switch]$TimingPolicyPreview,
    [ValidateSet('ci-timing-preview-v1', 'ci-timing-preview-v2', 'ci-timing-preview-v3')][string]$TimingPolicyVersion = 'ci-timing-preview-v2',
    [scriptblock]$DownloadArtifact = { param($Repository, $ArtifactId, $Directory) Receive-CiArtifact $Repository $ArtifactId $Directory }
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
foreach ($_dep in @('LaneHealth.ps1', 'TimingPolicy.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($null -eq $_ol -or $_ol.Value[$_dep] -cne $_depPath) {
        . $_depPath
        $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
    }
}
if ($TimingPolicyPreview -and ($Publish -or $PublishObservations)) {
    throw 'Unapproved timing policy previews cannot write qualified or observational history.'
}
New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
$run = Invoke-HealthApi "actions/runs/$RunId/attempts/$RunAttempt"
if ($run.id -ne $RunId -or $run.run_attempt -ne $RunAttempt -or $run.status -cne 'completed' -or
    $run.head_sha -cnotmatch '^[0-9a-f]{40}$' -or $run.path -cnotin @('.github/workflows/ci.yml',
        '.github/workflows/scale-verification.yml', '.github/workflows/installer-verification.yml',
        '.github/workflows/release.yml', '.github/workflows/release-verification.yml')) {
    throw 'Completed exact supported workflow run/attempt required.'
}
$sourceRepository = if ($run.head_repository -and $run.head_repository.ContainsKey('full_name')) { $run.head_repository.full_name } else { 'unavailable' }
$sourceBranch = if ($run.head_branch) { $run.head_branch } else { 'unavailable' }
$trusted = Test-QualifiedHealthSource $run.event $sourceBranch $sourceRepository
if ($Publish -and $PublishObservations) { throw 'Choose qualified or baseline-ineligible publication, never both.' }
if ($Publish -and !$trusted) { throw 'Candidate/manual/fork data cannot authorize history publication.' }
if ($PublishObservations) {
    if ($trusted) { throw 'Qualified main sources use qualified history, not the ineligible namespace.' }
    Assert-HealthObservationController -AllowLocalFixture:$AllowLocalFixture
}
$writerRepoRoot = Split-Path $PSScriptRoot -Parent
$writerRevision = $null
$writerRevisionError = $null
$writerDotGit = Join-Path $writerRepoRoot '.git'
$writerGitDir = $null
if (Test-Path -LiteralPath $writerDotGit -PathType Container) { $writerGitDir = $writerDotGit }
elseif (Test-Path -LiteralPath $writerDotGit -PathType Leaf) {
    $gitDirText = [IO.File]::ReadAllText($writerDotGit).Trim()
    if ($gitDirText -cmatch '^gitdir:\s*(?<dir>.+)$') {
        $writerGitDir = [IO.Path]::GetFullPath($Matches.dir.Trim(), $writerRepoRoot)
    }
}
if ($writerGitDir -and (Test-Path -LiteralPath (Join-Path $writerGitDir 'HEAD') -PathType Leaf)) {
    $headText = [IO.File]::ReadAllText((Join-Path $writerGitDir 'HEAD')).Trim()
    if ($headText -cmatch '^[0-9a-f]{40}\z') { $writerRevision = $headText }
    elseif ($headText -cmatch '^ref:\s*(?<ref>.+)$') {
        $refRel = $Matches.ref.Trim().Replace('/', '\')
        $refCandidate = Join-Path $writerGitDir $refRel
        if (Test-Path -LiteralPath $refCandidate -PathType Leaf) {
            $shaText = [IO.File]::ReadAllText($refCandidate).Trim()
            if ($shaText -cmatch '^[0-9a-f]{40}\z') { $writerRevision = $shaText }
        }
    }
}
if (!$writerRevision) {
    $writerRevision = git -C $writerRepoRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -ne 0) { $writerRevision = $null; $writerRevisionError = 'Writer revision unavailable; code provenance is incomplete.' }
}
$pages = Invoke-HealthApi "actions/runs/$RunId/attempts/$RunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
$jobs = @($pages | ForEach-Object { $_.jobs })
$pages = Invoke-HealthApi "actions/runs/$RunId/artifacts?per_page=100" @('--paginate', '--slurp')
$artifacts = @($pages | ForEach-Object { $_.artifacts })
$descriptors = @(Get-LaneHealthJobs $run $jobs)
$selection = Get-CiHealthSelection $run $artifacts $descriptors $WorkingDirectory $DownloadArtifact
$downloads = @{}
$sourcePolicies = @{}
foreach ($descriptor in $descriptors) {
    $evidence = @{ state = 'missing'; artifactId = $null; digest = $null; expiresAt = $null
        url = "https://github.com/$FilesystemHealthRepository/actions/runs/$RunId/attempts/$RunAttempt" }
    $diagnostics = @()
    $directory = $null
    $candidate = $selection.revision
    $origin = $null
    $retryWorker = $selection.state -cne 'legacy' -and $descriptor.kind -cin @('core', 'filesystem', 'desktop', 'high-resolution')
    if ($retryWorker) {
        try { $origin = Get-CiHealthWorkerOrigin $selection $descriptor $run }
        catch { $diagnostics += "Execution origin refused for $($descriptor.lane): $($_.Exception.Message)" }
        if (!$origin -or $origin.execution -ceq 'reused') {
            $downloads[$descriptor.lane] = @{ evidence = $evidence; directory = $null; diagnostics = $diagnostics
                candidate = $candidate; origin = $origin; retryWorker = $true }
            continue
        }
    }
    $selected = @($artifacts | Where-Object { $_.name -cmatch $descriptor.artifactPattern })
    if ($origin -and $origin.artifactId) {
        $selected = @($selected | Where-Object { [string]$_.id -ceq $origin.artifactId -and $_.name -ceq $origin.artifactName })
    }
    if ($selected.Count -eq 1) {
        $artifact = $selected[0]
        if ($artifact.name -cmatch $descriptor.artifactPattern -and $Matches.ContainsKey('candidate')) { $candidate = $Matches.candidate }
        $evidence.artifactId = $artifact.id; $evidence.digest = $artifact.digest; $evidence.expiresAt = $artifact.expires_at
        $evidence.artifactName = $artifact.name
        if ($artifact.expired) { $evidence.state = 'expired' }
        elseif ($artifact.workflow_run.id -ne $RunId -or $artifact.workflow_run.head_sha -cne $run.head_sha) {
            $evidence.state = 'rejected'
        } else {
            $directory = Join-Path $WorkingDirectory $descriptor.lane
            if (Test-Path -LiteralPath $directory) { throw 'Observation working directory already contains candidate evidence.' }
            if ($retryWorker) {
                try {
                    Assert-CiHealthArtifact $artifact $run $artifact.name
                    & $DownloadArtifact $FilesystemHealthRepository ([string]$artifact.id) $directory
                    $evidence.state = 'available'
                } catch { $evidence.state = 'unavailable'; $diagnostics += "Artifact download rejected: $($_.Exception.Message)" }
            } else {
                & gh run download $RunId --repo $FilesystemHealthRepository --name $artifact.name --dir $directory
                if ($LASTEXITCODE -ne 0) { $evidence.state = 'unavailable'; $diagnostics += 'Artifact download failed.' }
                else { $evidence.state = 'available' }
            }
        }
    } else { $diagnostics += 'Missing or duplicate current-attempt artifact; stale evidence cannot fill the gap.' }
    $downloads[$descriptor.lane] = @{ evidence = $evidence; directory = $directory; diagnostics = $diagnostics; candidate = $candidate
        origin = $origin; retryWorker = $retryWorker }
}
$history = $null
$historyError = $null
try {
    $history = Open-HealthHistory (Join-Path $WorkingDirectory 'history.git') $HistoryRemote `
        -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    $history.observationWriterAuthorized = [bool]$PublishObservations
} catch { $historyError = $_ }
$records = @()
foreach ($descriptor in $descriptors) {
    $job = $descriptor.job
    $download = $downloads[$descriptor.lane]
    if ($download.origin -and $download.origin.execution -ceq 'reused') {
        $records += New-CiWorkerReference $selection $download.origin $descriptor $run $history $trusted ([bool]$PublishObservations) `
            -WriterRevision $writerRevision
        continue
    }
    $evidence = $download.evidence
    $diagnostics = @($download.diagnostics)
    if ($writerRevisionError) { $diagnostics += $writerRevisionError }
    $measurement = $null
    $sourceRevision = $download.candidate
    if (!$sourcePolicies.ContainsKey($sourceRevision)) {
        try { $sourcePolicies[$sourceRevision] = @{ version = Get-SourceTimingPolicyVersion $sourceRevision -Hosted; failure = $null } }
        catch {
            $sourcePolicies[$sourceRevision] = @{ version = $null; failure = $_.Exception.Message }
            Write-Warning "Source policy unavailable for ${sourceRevision}: $($_.Exception.Message)"
        }
    }
    $effectivePolicy = $sourcePolicies[$sourceRevision].version
    if ($sourcePolicies[$sourceRevision].failure) { $diagnostics += "Source policy unverified: $($sourcePolicies[$sourceRevision].failure)" }
    if ($effectivePolicy -and $descriptor.kind -cne 'controller' -and $evidence.state -ceq 'available') {
        try {
            $measurementRun = @{} + $run
            if ($descriptor.kind -cin @('core', 'filesystem', 'desktop', 'high-resolution')) {
                $measurementRun.head_sha = $download.candidate
            }
            $measurement = Get-LaneHealthMeasurement $descriptor $downloads $measurementRun $effectivePolicy
            if ($measurement.ContainsKey('diagnostics')) { $diagnostics += $measurement.diagnostics }
        } catch { $evidence.state = 'rejected'; $diagnostics += "Runner evidence rejected: $($_.Exception.Message)" }
    }
    $validation = switch -CaseSensitive ($job.conclusion) {
        'success' { if ($measurement) { $measurement.validation } elseif ($descriptor.kind -ceq 'controller') { 'success' } else { 'incomplete' } }
        'failure' { 'failure' }
        'cancelled' { 'cancelled' }
        'skipped' { 'skipped' }
        default { $diagnostics += "Unsupported/missing hosted job outcome: $($job.conclusion)"; 'incomplete' }
    }
    if ($job.status -cne 'completed') { $validation = 'incomplete'; $diagnostics += 'Missing/nonterminal current-attempt job.' }
    if ($descriptor.kind -ceq 'controller') {
        $diagnostics += 'Controller/job outcome only: optional skips or planning no-ops are not executed scale, product publication or release acceptance.'
    }
    if ($descriptor.lane -clike 'unmapped-*') { $diagnostics += 'Unmapped hosted job: workload/acceptance scope is unknown, not guessed.' }
    if ($historyError) { $diagnostics += "History read failed: $($historyError.Exception.Message)" }
    $seriesKey = $null
    if ($measurement) {
        try { $seriesKey = Get-LaneHealthSeriesKey $measurement }
        catch { $diagnostics += "Comparison unavailable: $($_.Exception.Message)" }
    }
    $record = [ordered]@{
        schemaVersion = 2; recordType = if ($trusted) { 'lane-health' } else { 'lane-observation' }
        repository = $FilesystemHealthRepository; lane = $descriptor.lane
        revision = if ($measurement -and $measurement.ContainsKey('revision')) { $measurement.revision } else { $download.candidate }
        controllerRevision = $run.head_sha; runId = [string]$RunId; runAttempt = [string]$RunAttempt
        writerRevision = $writerRevision
        writerRunId = if ($env:GITHUB_ACTIONS -ceq 'true') { $env:GITHUB_RUN_ID } else { $null }
        writerScope = if ($AllowLocalFixture) { 'isolated fixture' } elseif ($env:GITHUB_ACTIONS -ceq 'true') { 'workflow controller' } else { 'local CLI' }
        candidateState = if ($measurement) { 'validated-runner-binding' } else { 'source-run-identity-only; runner identity unverified' }
        authority = if ($trusted) { 'trusted-main-push' } elseif ($PublishObservations) { 'trusted-controller-observation' } else { 'untrusted-observation' }
        baselineEligible = $false; comparisonInputEligible = [bool]$trusted
        sourceEvent = $run.event; sourceBranch = $sourceBranch; sourceRepository = $sourceRepository
        workflowPath = $run.path; jobId = $job.id; jobName = $job.name; jobOutcome = $job.conclusion
        observedAt = [DateTimeOffset]::UtcNow.ToString('O')
        hosted = if ($download.retryWorker -and !$download.origin) {
            @{ seconds = $null; steps = @(); scope = 'execution origin unverified; API clocks are not new measurements' }
        } else { Get-HostedHealth $job }
        measuredAt = if ($measurement) { $measurement.measuredAt } else { $null }
        policyVersion = 'lane-observation-v2'; originalPolicy = if ($measurement) { $measurement.originalPolicy } else { 'unverified' }
        effectivePolicyVersion = $effectivePolicy; sourcePolicyRevision = $sourceRevision
        seriesKey = $seriesKey; configuration = if ($measurement) { $measurement.configuration } else { $null }
        nativeBinding = if ($measurement -and $measurement.Contains('nativeBinding')) { $measurement.nativeBinding } else { $null }
        selector = if ($measurement) { $measurement.selector } else { $null }
        validation = $validation
        verificationScope = if ($descriptor.kind -ceq 'controller') { 'controller job only' } elseif ($descriptor.kind -ceq 'rehearsal') { 'reported rehearsal only' } else { 'runner' }
        diagnostics = $diagnostics
        measurements = if ($measurement) { $measurement.measurements } else { $null }
        tests = if ($measurement) { $measurement.tests } else { $null }
        runnerOutcome = if ($measurement -and $measurement.ContainsKey('runnerOutcome')) { $measurement.runnerOutcome } else { $null }
        runnerComplete = if ($measurement -and $measurement.ContainsKey('runnerComplete')) { $measurement.runnerComplete } else { $null }
        correctnessChecks = if ($measurement -and $measurement.ContainsKey('correctnessChecks')) { $measurement.correctnessChecks } else { 'not separately established' }
        originalPolicyAcceptance = if ($measurement -and $measurement.ContainsKey('originalPolicyAcceptance')) { $measurement.originalPolicyAcceptance } else { $validation }
        timingHealth = 'inconclusive'; reference = $null; variability = $null; reliability = $null; recent = @()
        historySnapshot = if ($history) { $history.tip } else { $null }; evidence = $evidence
    }
    if ($download.retryWorker) {
        $record.executionOrigin = @{
            contractVersion = if ($selection.contractVersion) { $selection.contractVersion } else { 'unverified' }
            state = if ($download.origin) { 'new' } else { 'unverified' }
            producerAttempt = if ($download.origin) { $download.origin.producerAttempt } else { $null }
            selectionArtifactId = $selection.artifactId
        }
    }
    if ($history) { Set-LaneHealthComparison $record $history }
    if ($TimingPolicyPreview) { Set-TimingPolicyPreview $record $history $TimingPolicyVersion }
    if (!$TimingPolicyPreview -and $effectivePolicy -cin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
        Set-TimingPolicyEvaluation $record -PolicyVersion $effectivePolicy
        if ($descriptor.kind -ceq 'ui-scale' -and $record.validation -ceq 'success') {
            $scope = $record.lane.Substring(0, $record.lane.Length - 'ui-scale'.Length)
            $nonUiLane = "${scope}non-ui-performance"
            $nonUiRecords = @($records | Where-Object {
                $_.Contains('lane') -and $_.lane -ceq $nonUiLane -and $_.validation -ceq 'success'
            })
            if ($nonUiRecords.Count -eq 1 -and $downloads.ContainsKey($nonUiLane)) {
                try {
                    $unionReport = Get-Content (Join-Path $download.directory 'result.json') -Raw | ConvertFrom-Json
                    $owned = Join-Path $download.directory $unionReport.runDirectory
                    $execution = New-TimingExecutionRecord $downloads[$nonUiLane].directory (Join-Path $owned 'prefix') `
                        (Join-Path $owned 'tail') $record.revision $record.runId $record.runAttempt -ExpectedPolicyVersion $effectivePolicy
                    Set-TimingExecutionComparison $execution $history
                    $record.timingEvaluation = $execution.timingEvaluation
                    $record.executionTimingKey = Get-TimingCohortKey $execution
                    $record.knownSeriousCohorts = $execution.knownSeriousCohorts
                    $record.diagnostics += @($execution.comparisonDiagnostics)
                } catch {
                    $record.diagnostics += "Canonical execution comparison unavailable: $($_.Exception.Message)"
                    Write-Warning $record.diagnostics[-1]
                }
            } else { $record.diagnostics += 'Complete non-UI comparison inputs unavailable; union transfer cost is not a product-duration comparator.' }
        }
    }
    $records += $record
}
ConvertTo-Json -InputObject @($records) -Depth 30 | Set-Content (Join-Path $WorkingDirectory 'records.json')
$noOpScheduledReleaseSweep = Test-NoOpScheduledReleaseSweep $run $jobs
$publication = 'read-only observation'
$errorRecord = $null
if ($noOpScheduledReleaseSweep) {
    $publication = 'skipped (no-op scheduled release.yml sweep; zero durable ci-health-data records written)'
} elseif ($historyError) { $publication = 'FAILED: history read'; $errorRecord = $historyError }
elseif ($Publish -or $PublishObservations) {
    try {
        $publication = Publish-HealthRecords $history $records
    } catch { $errorRecord = $_; $publication = "FAILED: $($_.Exception.Message)" }
}
$summary = Format-LaneHealth $records $publication
if ($noOpScheduledReleaseSweep) {
    $summary += "`n`nNo-op scheduled release.yml sweep note: ``plan`` / ``renewal-plan`` succeeded with ``publish`` and ``renew-metadata`` skipped, so durable ``ci-health-data`` publication was intentionally skipped."
}
if ($TimingPolicyPreview) {
    foreach ($record in $records) {
        if ($record.Contains('policyPreview')) { $summary += Format-TimingPolicyPreview $record.policyPreview }
    }
}
foreach ($record in $records) {
    if ($record.Contains('timingEvaluation')) { $summary += Format-TimingPolicyEvaluation $record.timingEvaluation }
}
$summary | Set-Content (Join-Path $WorkingDirectory 'summary.md')
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content $env:GITHUB_STEP_SUMMARY }
if ($errorRecord) { throw $errorRecord }
if (@($records | Where-Object { $_.Contains('knownSeriousCohorts') -and $_.knownSeriousCohorts.Count }).Count) {
    throw 'Already available approved serious-relative evidence rejects the affected verification; original source outcomes remain recorded.'
}
