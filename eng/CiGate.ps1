$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

function Assert-CiResults {
    param([AllowEmptyCollection()][AllowEmptyString()][string[]] $Results)
    if ($Results.Count -ne 4 -or @($Results | Where-Object { $_ -cne 'success' }).Count -ne 0) {
        throw "Required CI lanes did not all succeed: $($Results -join ', ')"
    }
}

$_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'DesktopResults.ps1'))
if ($script:OrgExplorerLoadedScripts['DesktopResults.ps1'] -cne $_depPath) { . $_depPath }

function Invoke-CiApi([string]$Endpoint, [bool]$Paginate = $false) {
    $arguments = @('api', $Endpoint)
    if ($Paginate) { $arguments += @('--paginate', '--slurp') }
    $text = & gh @arguments
    if ($LASTEXITCODE -ne 0) { throw "GitHub metadata lookup failed: $Endpoint. Check actions:read access." }
    return ($text -join "`n") | ConvertFrom-Json -AsHashtable -Depth 30
}

function Receive-CiArtifact([string]$Repository, [string]$ArtifactId, [string]$Directory) {
    $archive = "$Directory.zip"
    try {
        & gh api "repos/$Repository/actions/artifacts/$ArtifactId/zip" > $archive
        if ($LASTEXITCODE -ne 0) { throw "GitHub download failed for artifact ID $ArtifactId. Check availability and actions:read access." }
        Expand-Archive -LiteralPath $archive -DestinationPath $Directory
    } finally {
        if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    }
}

function Invoke-CiGate {
    param(
        [Parameter(Mandatory)][hashtable]$Dependencies,
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][string]$RunAttempt,
        [string]$RunHeadRevision = $Revision,
        [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
        [string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) '.ci-results\ci-selection'),
        [scriptblock]$ReadApi = { param($Endpoint, $Paginate) Invoke-CiApi $Endpoint $Paginate },
        [scriptblock]$DownloadArtifact = { param($Repository, $ArtifactId, $Directory) Receive-CiArtifact $Repository $ArtifactId $Directory }
    )
    $ErrorActionPreference = 'Stop'
    $workers = @(
        @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models' },
        @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence' },
        @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)' },
        @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)' },
        @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)' },
        @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)' }
    )
    $record = [ordered]@{
        schemaVersion = 1; contractVersion = 'ci-retry-v1'; repository = $Repository; revision = $Revision
        runId = $RunId; runHeadRevision = $RunHeadRevision; consumingAttempt = $RunAttempt
        accepted = $false; hasReusedWorkers = $false; workers = @(); errors = @()
    }
    foreach ($worker in $workers) {
        $dependency = $Dependencies[$worker.lane]
        $dependencyResult = if ($dependency -is [Collections.IDictionary] -and $dependency.Contains('result')) {
            $dependency.result
        } else { '' }
        $originKey = if ($worker.partition) { "$($worker.partition)_origin" } else { 'origin' }
        $origin = if ($dependency -is [Collections.IDictionary] -and $dependency.Contains('outputs') -and
            $dependency.outputs -is [Collections.IDictionary]) { $dependency.outputs[$originKey] } else { $null }
        $record.workers += [ordered]@{
            worker = $worker.worker; lane = $worker.lane; partition = $worker.partition
            dependencyResult = $dependencyResult; effectiveStatus = $null; effectiveResult = $null
            effectiveJobId = $null; originAttempt = $origin; producerAttempt = $null; execution = $null
            artifactId = $null; artifactName = $null; originAuthenticated = $false; accepted = $false; reason = $null
        }
    }
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    try {
        if ($Repository -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z' -or
            $Revision -cnotmatch '^[0-9a-f]{40}\z' -or $RunHeadRevision -cnotmatch '^[0-9a-f]{40}\z' -or
            $RunId -cnotmatch '^[1-9][0-9]*\z' -or $RunAttempt -cnotmatch '^[1-9][0-9]*\z') {
            throw 'CI selection requires an explicit repository, exact candidate/run head, run and positive consuming attempt.'
        }
        $acceptanceVersion = Get-SourceCiAcceptanceVersion -Revision $Revision -SourceDirectory $SourceDirectory
        if (!$acceptanceVersion) {
            throw 'Authenticated candidate does not contain the retry acceptance contract; retain its original workflow semantics.'
        }
        $acceptancePolicy = Get-ApprovedCiAcceptancePolicy $acceptanceVersion
        $isTwoTier = $acceptancePolicy.version -ceq 'ci-two-tier-v2'
        $record.schemaVersion = $acceptancePolicy.selectionSchemaVersion
        $record.contractVersion = $acceptancePolicy.version
        $sourceContextVar = Get-Variable -Name HealthHistoryReadContext -ErrorAction SilentlyContinue
        $sourceDirectoryCache = if ($sourceContextVar -and
            $sourceContextVar.Value -is [Collections.IDictionary] -and
            $sourceContextVar.Value.Contains('localGitDirectories') -and $sourceContextVar.Value.useLocalGit) {
            $sourceContextVar.Value.localGitDirectories
        } else { $null }
        $gitDirectory = if ($null -ne $sourceDirectoryCache -and $sourceDirectoryCache.Contains($SourceDirectory)) {
            $sourceDirectoryCache[$SourceDirectory]
        } else {
            $resolvedDirectory = git -C $SourceDirectory rev-parse --absolute-git-dir
            if ($LASTEXITCODE -ne 0) { throw 'Cannot authenticate candidate timing policy source.' }
            if ($null -ne $sourceDirectoryCache) { $sourceDirectoryCache[$SourceDirectory] = $resolvedDirectory }
            $resolvedDirectory
        }
        $desktopPolicy = Get-SourceTimingPolicyVersion $Revision -Desktop -GitDirectory $gitDirectory
        $highPolicy = Get-SourceTimingPolicyVersion $Revision -HighResolution -GitDirectory $gitDirectory
        if ($isTwoTier) {
            $corePolicy = Get-SourceTimingPolicyVersion $Revision -Core -GitDirectory $gitDirectory
            $record.tier = $acceptancePolicy.tier
            $record.sourcePolicies = [ordered]@{
                acceptance = $acceptancePolicy.version; core = $corePolicy
                desktop = $desktopPolicy; highResolution = $highPolicy
            }
            $record.selections = [ordered]@{
                core = $acceptancePolicy.coreSelector
                coreSelectionId = $acceptancePolicy.coreSelectionId
                filesystem = $acceptancePolicy.filesystemSelector
                desktopPeople = 'desktop-people'
                desktopWorkspace = 'desktop-workspace'
                highResolutionReading = 'high-resolution-reading'
                highResolutionContext = 'high-resolution-context'
                higherTierGraphExcluded = $acceptancePolicy.higherTierGraphSelector
                higherTierGraphSelectionId = $acceptancePolicy.higherTierGraphSelectionId
            }
            foreach ($row in $record.workers) { $row.selection = $null }
        } else {
            $record.sourcePolicies = @{ desktop = $desktopPolicy; highResolution = $highPolicy }
        }
        $lanes = @('core', 'filesystem', 'desktop', 'high-resolution')
        try {
            Assert-CiResults @($lanes | ForEach-Object {
                $lane = $_
                @($record.workers | Where-Object lane -CEQ $lane)[0].dependencyResult
            })
        }
        catch { $record.errors += "$_" }
        $run = & $ReadApi "repos/$Repository/actions/runs/$RunId" $false
        if (@($run).Count -ne 1 -or $run.id -ne $RunId -or $run.run_attempt -ne $RunAttempt -or $run.head_sha -cne $RunHeadRevision -or
            $run.path -cne '.github/workflows/ci.yml' -or $run.repository.full_name -cne $Repository -or
            $run.repository.id -le 0 -or $run.head_repository.id -le 0) {
            throw 'Authenticated GitHub run differs from the consuming repository, run, attempt or source.'
        }
        $pages = & $ReadApi "repos/$Repository/actions/runs/$RunId/attempts/$RunAttempt/jobs?per_page=100" $true
        $jobs = @($pages | ForEach-Object { $_.jobs })
        $unexpectedNative = @($jobs | Where-Object {
            $_.name -cmatch '^(Actual Windows desktop smoke|High-resolution Windows smoke)' -and
            $_.name -cnotin $workers.job
        })
        if ($unexpectedNative.Count) { throw 'Duplicate or unexpected native execution layout.' }
        foreach ($worker in $workers) {
            $row = @($record.workers | Where-Object worker -CEQ $worker.worker)[0]
            try {
                $prefix = if ($worker.partition) { "$($worker.partition)_" } else { '' }
                $job = @($jobs | Where-Object name -CEQ $worker.job)
                if ($job.Count -ne 1) { throw 'Missing or duplicate effective worker job.' }
                $row.effectiveJobId = $job[0].id
                $row.effectiveStatus = $job[0].status
                $row.effectiveResult = $job[0].conclusion
                if ($job[0].status -cne 'completed' -or $job[0].conclusion -cne 'success') {
                    if ($row.originAttempt -is [string] -and $row.originAttempt -ceq $RunAttempt) {
                        $row.producerAttempt = $RunAttempt
                        $row.execution = 'new'
                        $row.originAuthenticated = $true
                    }
                    throw "Current worker did not succeed: $($job[0].status)/$($job[0].conclusion)."
                }
                $outputs = $Dependencies[$worker.lane].outputs
                if ($outputs -isnot [Collections.IDictionary]) { throw 'Missing execution receipt outputs.' }
                $json = $outputs["${prefix}receipt"]
                try {
                    $document = [Text.Json.JsonDocument]::Parse([string]$json)
                    try {
                        if ($document.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
                            throw 'Receipt must be one object.'
                        }
                        $fields = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                        foreach ($property in $document.RootElement.EnumerateObject()) {
                            if (!$fields.Add($property.Name)) { throw "Duplicate receipt field: $($property.Name)." }
                        }
                    } finally { $document.Dispose() }
                    $receipt = $json | ConvertFrom-Json -AsHashtable
                } catch { throw "Malformed execution receipt: $_" }
                $requiredFields = if ($isTwoTier) {
                    @('schemaVersion', 'contractVersion', 'tier', 'worker', 'selection', 'repository', 'revision',
                        'runId', 'producerAttempt', 'artifactId', 'artifactName')
                } else {
                    @('schemaVersion', 'contractVersion', 'worker', 'repository', 'revision',
                        'runId', 'producerAttempt', 'artifactId', 'artifactName')
                }
                $stringFields = if ($isTwoTier) {
                    @('contractVersion', 'tier', 'worker', 'selection', 'repository', 'revision', 'runId', 'producerAttempt')
                } else {
                    @('contractVersion', 'worker', 'repository', 'revision', 'runId', 'producerAttempt')
                }
                $expectedSelection = if ($isTwoTier) { Get-LowerTierWorkerSelection $acceptancePolicy.version $worker.worker } else { $null }
                if ($receipt.Count -ne $requiredFields.Count -or
                    @($receipt.Keys | Where-Object { $_ -cnotin $requiredFields }).Count -or
                    @($stringFields | Where-Object { $receipt[$_] -isnot [string] }).Count -or
                    ($null -ne $receipt.artifactId -and $receipt.artifactId -isnot [string]) -or
                    ($null -ne $receipt.artifactName -and $receipt.artifactName -isnot [string]) -or
                    ($receipt.schemaVersion -isnot [long] -and $receipt.schemaVersion -isnot [int]) -or
                    $receipt.schemaVersion -ne $acceptancePolicy.receiptSchemaVersion -or
                    $receipt.contractVersion -cne $acceptancePolicy.version -or
                    ($isTwoTier -and ($receipt.tier -cne $acceptancePolicy.tier -or $receipt.selection -cne $expectedSelection)) -or
                    $receipt.worker -cne $worker.worker -or $receipt.repository -cne $Repository -or
                    $receipt.revision -cne $Revision -or $receipt.runId -cne $RunId -or
                    $receipt.producerAttempt -isnot [string] -or $receipt.producerAttempt -cnotmatch '^[1-9][0-9]*\z' -or
                    [long]$receipt.producerAttempt -gt [long]$RunAttempt -or
                    $row.originAttempt -isnot [string] -or $row.originAttempt -cne $receipt.producerAttempt) {
                    throw 'Missing, stale or mismatched execution receipt/origin.'
                }
                if ($isTwoTier) { $row.selection = $receipt.selection }
                $row.producerAttempt = $receipt.producerAttempt
                $row.execution = if ($receipt.producerAttempt -ceq $RunAttempt) { 'new' } else { 'reused' }
                $row.artifactId = $receipt.artifactId
                $row.artifactName = $receipt.artifactName
                if ($worker.partition) {
                    $expectedName = "$($worker.worker)-attempt-$($receipt.producerAttempt)"
                    if ($receipt.artifactId -isnot [string] -or $receipt.artifactId -cnotmatch '^[1-9][0-9]*\z' -or $receipt.artifactName -cne $expectedName) {
                        throw 'Native receipt lacks its exact successful upload identity/name.'
                    }
                }
                $row.originAuthenticated = $true
                if ($worker.partition) {
                    $artifact = & $ReadApi "repos/$Repository/actions/artifacts/$($receipt.artifactId)" $false
                    if (@($artifact).Count -ne 1 -or $artifact.id -ne $receipt.artifactId -or $artifact.name -cne $expectedName -or
                        $artifact.expired -isnot [bool] -or $artifact.expired -or $artifact.size_in_bytes -le 0 -or
                        $artifact.workflow_run.id -ne $RunId -or
                        $artifact.workflow_run.repository_id -ne $run.repository.id -or
                        $artifact.workflow_run.head_repository_id -ne $run.head_repository.id -or
                        $artifact.workflow_run.head_sha -cne $RunHeadRevision) {
                        throw 'Selected artifact is expired, unavailable or mismatched to its worker/run/source.'
                    }
                    $directory = Join-Path $OutputDirectory "evidence\$expectedName"
                    if (Test-Path -LiteralPath $directory) { throw 'Selected evidence destination is not empty.' }
                    New-Item -ItemType Directory -Path $directory -Force | Out-Null
                    & $DownloadArtifact $Repository $receipt.artifactId $directory
                    Assert-DesktopPartition -Path $directory -Partition $worker.partition -Revision $Revision `
                        -RunId $RunId -RunAttempt $receipt.producerAttempt `
                        -HighResolution:($worker.lane -ceq 'high-resolution') `
                        -PolicyVersion $desktopPolicy -HighResolutionPolicyVersion $highPolicy
                }
                if ($row.dependencyResult -cne 'success') {
                    throw "Current required lane did not succeed: $($row.dependencyResult)."
                }
                $row.accepted = $true
            } catch {
                $row.reason = "$($worker.worker) (origin $($row.originAttempt)): $_ Rerun this worker and dependent CI, or rerun all jobs. A gate-only retry cannot repair absent producer evidence."
                $record.errors += $row.reason
            }
        }
        $record.accepted = $record.errors.Count -eq 0
        $record.hasReusedWorkers = @($record.workers | Where-Object execution -CEQ 'reused').Count -gt 0
    } catch {
        $record.errors += "CI selection refused: $_"
        foreach ($row in $record.workers) {
            $row.accepted = $false
            $row.reason = "$($row.worker) (origin $($row.originAttempt)): CI selection refused: $_ Check metadata access/source; rerun this worker and dependent CI, or rerun all jobs if producer evidence is absent."
        }
    } finally {
        $record | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'selection.json') -Encoding utf8NoBOM
        $summary = @('## Required CI evidence selection', '',
            "Repository: $Repository; candidate: $Revision; run: $RunId; consuming attempt: $RunAttempt; contract: $($record.contractVersion).",
            '', '| Worker | Effective result | Origin | Execution | Artifact ID | Origin authenticated | Accepted |',
            '|---|---|---|---|---|---|---|')
        foreach ($row in $record.workers) {
            $origin = if ($row.producerAttempt) { $row.producerAttempt } else { "$($row.originAttempt) (unverified)" }
            $summary += "| $($row.worker) | $($row.effectiveStatus)/$($row.effectiveResult) | $origin | $($row.execution) | $($row.artifactId) | $($row.originAuthenticated) | $($row.accepted) |"
        }
        foreach ($errorMessage in $record.errors) {
            $summary += "`n" + [Net.WebUtility]::HtmlEncode([string]$errorMessage)
        }
        $summary | Set-Content -LiteralPath (Join-Path $OutputDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8NoBOM }
    }
    if (!$record.accepted) { throw ($record.errors -join "`n") }
}
