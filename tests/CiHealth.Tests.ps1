$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\LaneHealth.ps1"
. "$root\eng\CiGate.ps1"
$fixture = Join-Path $root ('.test-workspaces\ch-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$source = Join-Path $fixture 'source'
$remote = Join-Path $fixture 'history.git'
$emptyRemote = Join-Path $fixture 'empty-history.git'
$uploads = Join-Path $fixture 'uploads'
$gitTemplate = Join-Path $fixture 'git-template'
New-Item -ItemType Directory -Path (Join-Path $gitTemplate 'hooks'), $uploads -Force | Out-Null
$previousGitTemplateDir = $env:GIT_TEMPLATE_DIR
$env:GIT_TEMPLATE_DIR = $gitTemplate
$script:gitExe = (Get-Command git -CommandType Application | Select-Object -First 1).Source
function Copy-DirectoryFast([string]$Source, [string]$Destination) {
    $srcFull = [IO.Path]::GetFullPath($Source).TrimEnd('\', '/')
    $dstFull = [IO.Path]::GetFullPath($Destination).TrimEnd('\', '/')
    [void][IO.Directory]::CreateDirectory($dstFull)
    foreach ($dir in [IO.Directory]::EnumerateDirectories($srcFull, '*', [IO.SearchOption]::AllDirectories)) {
        [void][IO.Directory]::CreateDirectory($dstFull + $dir.Substring($srcFull.Length))
    }
    foreach ($file in [IO.Directory]::EnumerateFiles($srcFull, '*', [IO.SearchOption]::AllDirectories)) {
        [IO.File]::Copy($file, $dstFull + $file.Substring($srcFull.Length), $true)
    }
}
$emptyBareTemplate = Join-Path $fixture 'empty-bare.git'
git init --bare --quiet $emptyBareTemplate
function New-EmptyBareRepo([string]$Path) { Copy-DirectoryFast $emptyBareTemplate $Path }
function Invoke-FastImport([string]$GitDir, [string]$Stream) {
    $psi = [Diagnostics.ProcessStartInfo]::new($script:gitExe)
    $psi.ArgumentList.Add("--git-dir=$GitDir")
    $psi.ArgumentList.Add('fast-import')
    $psi.ArgumentList.Add('--quiet')
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($psi)
    $bytes = [Text.Encoding]::UTF8.GetBytes($Stream)
    $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $process.StandardInput.Close()
    $stderr = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "fast-import failed ($($process.ExitCode)): $stderr" }
}
function Set-BareBranchFiles([string]$GitDir, [string]$Branch, [hashtable]$Files, [string]$Message) {
    $sb = [Text.StringBuilder]::new()
    [void]$sb.Append("commit refs/heads/$Branch`ncommitter Fixture <fixture@example.invalid> 1700000000 +0000`n")
    $msgBytes = [Text.Encoding]::UTF8.GetByteCount($Message)
    [void]$sb.Append("data $msgBytes`n$Message`n")
    $refFile = Join-Path $GitDir ("refs\heads\" + $Branch.Replace('/', '\'))
    if (Test-Path -LiteralPath $refFile -PathType Leaf) {
        [void]$sb.Append("from refs/heads/${Branch}^0`n")
    } else {
        $null = & $script:gitExe "--git-dir=$GitDir" rev-parse --verify --quiet "refs/heads/$Branch" 2>$null
        if ($LASTEXITCODE -eq 0) { [void]$sb.Append("from refs/heads/${Branch}^0`n") }
    }
    foreach ($path in ($Files.Keys | Sort-Object -CaseSensitive)) {
        $content = [string]$Files[$path]
        $len = [Text.Encoding]::UTF8.GetByteCount($content)
        [void]$sb.Append("M 100644 inline $path`ndata $len`n$content`n")
    }
    [void]$sb.Append("`ndone`n")
    Invoke-FastImport $GitDir $sb.ToString()
}
function Add-HealthRecordsFast([string]$GitDir, [object[]]$Records, [string]$Message = 'Record fixture CI health observations') {
    $types = Get-LaneHealthRecordTypes
    $files = @{}
    foreach ($record in $Records) {
        $path = Get-HealthRecordPath $record $types
        $files[$path] = ($record | ConvertTo-Json -Depth 30) + "`n"
    }
    Set-BareBranchFiles $GitDir 'ci-health-data' $files $Message
}
function Get-BranchTip([string]$GitDir, [string]$Branch = 'ci-health-data') {
    $refFile = Join-Path $GitDir ("refs\heads\" + $Branch.Replace('/', '\'))
    if (Test-Path -LiteralPath $refFile -PathType Leaf) { return [IO.File]::ReadAllText($refFile).Trim() }
    return (git --git-dir=$GitDir rev-parse "refs/heads/$Branch").Trim()
}
function Test-SelectionOriginRefused([string[]]$WorkerLanes = @('core')) {
    $descriptors = @(Get-LaneHealthJobs $run $jobs)
    $dir = Join-Path $fixture ('selchk-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $sel = Get-CiHealthSelection $run @($fixtureArtifacts.Values) $descriptors $dir $downloadArtifact
    foreach ($lane in $WorkerLanes) {
        $descriptor = @($descriptors | Where-Object { $_.lane -ceq $lane })[0]
        $threw = $false
        try { $null = Get-CiHealthWorkerOrigin $sel $descriptor $run }
        catch { $threw = $true }
        if (!$threw) { return $false }
    }
    return $true
}
$sourceResponses = @{}
$script:realV1SelectionJson = $null
$script:realV2SelectionJson = $null
$script:writerRevision = (git -C $root rev-parse HEAD).Trim()
. "$root\eng\TimingPolicy.ps1"
function Observe-Cached([object[]]$HistoryRecords = @(), [switch]$PublishObservations, [switch]$TimingPolicyPreview) {
    $directory = Join-Path $fixture ('oc-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $sourceRepository = if ($run.head_repository -and $run.head_repository.ContainsKey('full_name')) { $run.head_repository.full_name } else { 'unavailable' }
    $sourceBranch = if ($run.head_branch) { $run.head_branch } else { 'unavailable' }
    $trusted = Test-QualifiedHealthSource $run.event $sourceBranch $sourceRepository
    $artifactsList = @($fixtureArtifacts.Values)
    $descriptors = @(Get-LaneHealthJobs $run $jobs)
    $selection = Get-CiHealthSelection $run $artifactsList $descriptors $directory $downloadArtifact
    $downloads = @{}
    $sourcePolicies = @{}
    foreach ($descriptor in $descriptors) {
        $evidence = @{ state = 'missing'; artifactId = $null; digest = $null; expiresAt = $null
            url = "https://github.com/$FilesystemHealthRepository/actions/runs/51/attempts/$($run.run_attempt)" }
        $diagnostics = @()
        $dlDir = $null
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
        $selected = @($artifactsList | Where-Object { $_.name -cmatch $descriptor.artifactPattern })
        if ($origin -and $origin.artifactId) {
            $selected = @($selected | Where-Object { [string]$_.id -ceq $origin.artifactId -and $_.name -ceq $origin.artifactName })
        }
        if ($selected.Count -eq 1) {
            $artifact = $selected[0]
            if ($artifact.name -cmatch $descriptor.artifactPattern -and $Matches.ContainsKey('candidate')) { $candidate = $Matches.candidate }
            $evidence.artifactId = $artifact.id; $evidence.digest = $artifact.digest; $evidence.expiresAt = $artifact.expires_at
            $evidence.artifactName = $artifact.name
            if ($artifact.expired) { $evidence.state = 'expired' }
            elseif ($artifact.workflow_run.id -ne 51 -or $artifact.workflow_run.head_sha -cne $run.head_sha) { $evidence.state = 'rejected' }
            else {
                $dlDir = Join-Path $directory $descriptor.lane
                if ($retryWorker) {
                    try {
                        Assert-CiHealthArtifact $artifact $run $artifact.name
                        & $downloadArtifact $FilesystemHealthRepository ([string]$artifact.id) $dlDir
                        $evidence.state = 'available'
                    } catch { $evidence.state = 'unavailable'; $diagnostics += "Artifact download rejected: $($_.Exception.Message)" }
                } else {
                    Copy-DirectoryFast (Join-Path $uploads $artifact.name) $dlDir
                    $evidence.state = 'available'
                }
            }
        } else { $diagnostics += 'Missing or duplicate current-attempt artifact; stale evidence cannot fill the gap.' }
        $downloads[$descriptor.lane] = @{ evidence = $evidence; directory = $dlDir; diagnostics = $diagnostics; candidate = $candidate
            origin = $origin; retryWorker = $retryWorker }
    }
    $historyObj = @{ tip = $null; records = @($HistoryRecords) }
    $records = @()
    foreach ($descriptor in $descriptors) {
        $job = $descriptor.job
        $download = $downloads[$descriptor.lane]
        if ($download.origin -and $download.origin.execution -ceq 'reused') {
            $records += New-CiWorkerReference $selection $download.origin $descriptor $run $historyObj $trusted ([bool]$PublishObservations) `
                -WriterRevision $script:writerRevision
            continue
        }
        $evidence = $download.evidence
        $diagnostics = @($download.diagnostics)
        $measurement = $null
        $sourceRevision = $download.candidate
        if (!$sourcePolicies.ContainsKey($sourceRevision)) {
            $sourcePolicies[$sourceRevision] = Get-SourceTimingPolicyVersion $sourceRevision -Hosted
        }
        $effectivePolicy = $sourcePolicies[$sourceRevision]
        if ($effectivePolicy -and $descriptor.kind -cne 'controller' -and $evidence.state -ceq 'available') {
            try {
                $measurementRun = @{} + $run
                if ($descriptor.kind -cin @('core', 'filesystem', 'desktop', 'high-resolution')) { $measurementRun.head_sha = $download.candidate }
                $measurement = Get-LaneHealthMeasurement $descriptor $downloads $measurementRun $effectivePolicy
                if ($measurement.ContainsKey('diagnostics')) { $diagnostics += $measurement.diagnostics }
            } catch { $evidence.state = 'rejected'; $diagnostics += "Runner evidence rejected: $($_.Exception.Message)" }
        }
        $validation = switch -CaseSensitive ($job.conclusion) {
            'success' { if ($measurement) { $measurement.validation } elseif ($descriptor.kind -ceq 'controller') { 'success' } else { 'incomplete' } }
            'failure' { 'failure' }; 'cancelled' { 'cancelled' }; 'skipped' { 'skipped' }; default { 'incomplete' }
        }
        if ($job.status -cne 'completed') { $validation = 'incomplete' }
        $seriesKey = $null
        if ($measurement) {
            try { $seriesKey = Get-LaneHealthSeriesKey $measurement } catch { $diagnostics += "Comparison unavailable: $($_.Exception.Message)" }
        }
        $record = [ordered]@{
            schemaVersion = 2; recordType = if ($trusted) { 'lane-health' } else { 'lane-observation' }
            repository = $FilesystemHealthRepository; lane = $descriptor.lane
            revision = if ($measurement -and $measurement.ContainsKey('revision')) { $measurement.revision } else { $download.candidate }
            controllerRevision = $run.head_sha; runId = '51'; runAttempt = [string]$run.run_attempt
            writerRevision = $script:writerRevision; writerRunId = $null; writerScope = 'isolated fixture'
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
            historySnapshot = $null; evidence = $evidence
        }
        if ($download.retryWorker) {
            $record.executionOrigin = @{
                contractVersion = if ($selection.contractVersion) { $selection.contractVersion } else { 'unverified' }
                state = if ($download.origin) { 'new' } else { 'unverified' }
                producerAttempt = if ($download.origin) { $download.origin.producerAttempt } else { $null }
                selectionArtifactId = $selection.artifactId
            }
        }
        Set-LaneHealthComparison $record $historyObj
        if ($TimingPolicyPreview) { Set-TimingPolicyPreview $record $historyObj 'ci-timing-preview-v2' }
        $records += $record
    }
    $summary = Format-LaneHealth $records 'read-only observation'
    if ($TimingPolicyPreview) {
        foreach ($record in $records) {
            if ($record.Contains('policyPreview')) { $summary += Format-TimingPolicyPreview $record.policyPreview }
        }
    }
    return @{ records = $records; summary = $summary }
}
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}
function gh {
    $a = @($args)
    $global:LASTEXITCODE = 0
    if ($a[0] -ceq 'run' -and $a[1] -ceq 'download') {
        $name = $a[[Array]::IndexOf($a, '--name') + 1]
        $directory = $a[[Array]::IndexOf($a, '--dir') + 1]
        Copy-DirectoryFast (Join-Path $uploads $name) $directory
        return
    }
    if ($a[0] -cne 'api') { throw 'Unexpected GitHub mutation.' }
    $endpoint = $a[1] -creplace '^repos/geevensingh/org-explorer/', ''
    if ($sourceResponses.ContainsKey($endpoint)) { $sourceResponses[$endpoint]; return }
    if ($endpoint -cmatch '^git/trees/([0-9a-f]{40})\?recursive=1$') {
        $entries = @(git -C $source ls-tree -r $Matches[1] | ForEach-Object {
            if ($_ -cmatch '^[0-9]+ blob ([0-9a-f]{40})\t(.*)$') {
                @{ type = 'blob'; sha = $Matches[1]; path = $Matches[2] }
            }
        })
        $sourceResponses[$endpoint] = @{ truncated = $false; tree = $entries } | ConvertTo-Json -Depth 10
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^git/commits/([0-9a-f]{40})$') {
        $sha = $Matches[1]
        $parents = (git -C $source show -s --format=%P $sha) -split ' '
        $sourceResponses[$endpoint] = @{ sha = $sha; parents = @($parents | ForEach-Object { @{ sha = $_ } }) } | ConvertTo-Json -Depth 10
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^git/blobs/([0-9a-f]{40})$') {
        $text = (git -C $source cat-file blob $Matches[1]) -join "`n"
        $sourceResponses[$endpoint] = @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } |
            ConvertTo-Json
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^actions/runs/51(?:/attempts/[1-9][0-9]*)?$') {
        $run | ConvertTo-Json -Depth 10
    } elseif ($endpoint -cmatch '^actions/runs/51/attempts/([1-9][0-9]*)/jobs\?per_page=100$') {
        ConvertTo-Json -InputObject @(@{ jobs = $jobs }) -Depth 10
    } elseif ($endpoint -ceq 'actions/runs/51/artifacts?per_page=100') {
        ConvertTo-Json -InputObject @(@{ artifacts = @($fixtureArtifacts.Values) }) -Depth 10
    } elseif ($endpoint -cmatch '^actions/artifacts/([1-9][0-9]*)$') {
        if (!$fixtureArtifacts.ContainsKey($Matches[1])) { throw 'Selected artifact unavailable.' }
        $fixtureArtifacts[$Matches[1]] | ConvertTo-Json -Depth 10
    } else { throw "Unexpected GitHub endpoint: $endpoint" }
}
$readApi = {
    param($Endpoint, $Paginate)
    $arguments = if ($Paginate) { @('--paginate', '--slurp') } else { @() }
    Invoke-HealthApi ($Endpoint -creplace '^repos/geevensingh/org-explorer/', '') $arguments
}
$downloadArtifact = {
    param($Repository, $ArtifactId, $Directory)
    Assert ($Repository -ceq 'geevensingh/org-explorer') 'Artifact download crossed repositories.'
    $artifactDownloads.Add([string]$ArtifactId)
    $name = $fixtureArtifacts[[string]$ArtifactId].name
    Copy-DirectoryFast (Join-Path $uploads $name) $Directory
}
function Add-Artifact([string]$Id, [string]$Name) {
    $fixtureArtifacts[$Id] = @{
        id = [long]$Id; name = $Name; expired = $false; size_in_bytes = 100
        digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
        workflow_run = @{ id = 51; repository_id = 7; head_repository_id = 7; head_sha = $run.head_sha }
    }
}
function Write-Selection([int[]]$Origins, [int]$Attempt, [int]$FailedWorker = -1, [string]$ContractVersion = 'ci-retry-v1', [switch]$FromTemplate) {
    $run.run_attempt = $Attempt
    $templateJson = if ($ContractVersion -ceq 'ci-two-tier-v2') { $script:realV2SelectionJson } else { $script:realV1SelectionJson }
    if ($FromTemplate -and $templateJson -and $FailedWorker -lt 0) {
        $doc = $templateJson | ConvertFrom-Json -AsHashtable -Depth 12
        $doc.revision = $revision
        $doc.runHeadRevision = $run.head_sha
        $doc.consumingAttempt = [string]$Attempt
        $doc.hasReusedWorkers = (@($Origins | Where-Object { $_ -ne $Attempt }).Count -gt 0)
        for ($i = 0; $i -lt $workers.Count; $i++) {
            $row = $doc.workers[$i]
            $row.effectiveJobId = $jobs[$i].id
            $row.effectiveStatus = $jobs[$i].status
            $row.effectiveResult = $jobs[$i].conclusion
            $row.originAttempt = [string]$Origins[$i]
            $row.producerAttempt = [string]$Origins[$i]
            $row.execution = if ($Origins[$i] -eq $Attempt) { 'new' } else { 'reused' }
            $row.artifactId = [string](200 + $i + 10 * $Origins[$i])
            $row.artifactName = "$($workers[$i].worker)-attempt-$($Origins[$i])"
        }
        $upload = Join-Path $uploads "ci-selection-attempt-$Attempt"
        New-Item -ItemType Directory -Path $upload -Force | Out-Null
        $doc | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $upload 'selection.json') -Encoding utf8NoBOM
        'derived from real Invoke-CiGate selection' | Set-Content -LiteralPath (Join-Path $upload 'summary.md') -Encoding utf8NoBOM
        Add-Artifact ([string](500 + $Attempt)) "ci-selection-attempt-$Attempt"
        return
    }
    $dependencies = @{}
    for ($i = 0; $i -lt $workers.Count; $i++) {
        $worker = $workers[$i]
        if (!$dependencies.ContainsKey($worker.lane)) {
            $dependencies[$worker.lane] = @{ result = 'success'; outputs = @{} }
        }
        $prefix = if ($worker.partition) { "$($worker.partition)_" } else { '' }
        $dependencies[$worker.lane].outputs["${prefix}origin"] = [string]$Origins[$i]
        $receipt = if ($ContractVersion -ceq 'ci-two-tier-v2') {
            $workerSelection = switch -CaseSensitive ($worker.worker) {
                'core' { 'Category!=HigherTierGraph' }
                'filesystem' { 'Category!=Performance' }
                default { $worker.worker }
            }
            [ordered]@{
                schemaVersion = 2; contractVersion = 'ci-two-tier-v2'; tier = 'lower-tier-ci'
                worker = $worker.worker; selection = $workerSelection
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '51'
                producerAttempt = [string]$Origins[$i]; artifactId = [string](200 + $i + 10 * $Origins[$i])
                artifactName = "$($worker.worker)-attempt-$($Origins[$i])"
            }
        } else {
            @{
                schemaVersion = 1; contractVersion = $ContractVersion; worker = $worker.worker
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '51'
                producerAttempt = [string]$Origins[$i]; artifactId = [string](200 + $i + 10 * $Origins[$i])
                artifactName = "$($worker.worker)-attempt-$($Origins[$i])"
            }
        }
        $dependencies[$worker.lane].outputs["${prefix}receipt"] = $receipt | ConvertTo-Json -Compress
    }
    if ($FailedWorker -ge 0) {
        $worker = $workers[$FailedWorker]
        $dependencies[$worker.lane].result = 'failure'
        $prefix = if ($worker.partition) { "$($worker.partition)_" } else { '' }
        $dependencies[$worker.lane].outputs["${prefix}receipt"] = ''
        $jobs[$FailedWorker].conclusion = 'failure'
    }
    $directory = Join-Path $fixture ('selection-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $failure = $null
    try {
        Invoke-CiGate -Dependencies $dependencies -Repository geevensingh/org-explorer -Revision $revision `
            -RunId '51' -RunAttempt ([string]$Attempt) -RunHeadRevision $run.head_sha -SourceDirectory $source -OutputDirectory $directory `
            -ReadApi $readApi -DownloadArtifact $downloadArtifact
    } catch { $failure = $_.Exception.Message }
    if ($FailedWorker -ge 0) {
        Assert ($failure -clike '*Required CI lanes did not all succeed*') 'A failed matrix family did not keep CI red.'
    } elseif ($failure) { throw $failure }
    $upload = Join-Path $uploads "ci-selection-attempt-$Attempt"
    New-Item -ItemType Directory -Path $upload -Force | Out-Null
    Copy-Item (Join-Path $directory 'selection.json'), (Join-Path $directory 'summary.md') $upload
    if ($FailedWorker -lt 0 -and $ContractVersion -ceq 'ci-retry-v1' -and !$script:realV1SelectionJson) {
        $script:realV1SelectionJson = Get-Content (Join-Path $upload 'selection.json') -Raw
    } elseif ($FailedWorker -lt 0 -and $ContractVersion -ceq 'ci-two-tier-v2' -and !$script:realV2SelectionJson) {
        $script:realV2SelectionJson = Get-Content (Join-Path $upload 'selection.json') -Raw
    }
    Add-Artifact ([string](500 + $Attempt)) "ci-selection-attempt-$Attempt"
}
function Observe([switch]$Publish, [switch]$PublishObservations, [switch]$TimingPolicyPreview, [string]$HistoryRemote = $remote) {
    $directory = Join-Path $fixture ('o-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    & "$root\eng\Invoke-LaneHealth.ps1" -RunId 51 -RunAttempt $run.run_attempt -HistoryRemote $HistoryRemote `
        -AllowLocalFixture -WorkingDirectory $directory -Publish:$Publish -PublishObservations:$PublishObservations `
        -DownloadArtifact $downloadArtifact -TimingPolicyPreview:$TimingPolicyPreview
    return @{
        records = @(Get-Content (Join-Path $directory 'records.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30)
        summary = Get-Content (Join-Path $directory 'summary.md') -Raw
    }
}
function New-Execution([int]$WorkerIndex, [int]$Attempt, [int]$Seconds) {
    $worker = $workers[$WorkerIndex]
    $name = "$($worker.worker)-attempt-$Attempt"
    $directory = Join-Path $uploads $name
    Copy-DirectoryFast (Join-Path $uploads "$($worker.worker)-attempt-1") $directory
    $path = Join-Path $directory 'execution.json'
    $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
    $execution.runAttempt = [string]$Attempt
    $execution.revision = $revision
    $execution.executionSeconds = $Seconds
    $execution | ConvertTo-Json -Depth 12 | Set-Content $path
    Add-Artifact ([string](200 + $WorkerIndex + 10 * $Attempt)) $name
}
try {
    New-EmptyBareRepo $remote
    New-EmptyBareRepo $emptyRemote
    New-Item -ItemType Directory -Path $source -Force | Out-Null
    git -C $source init --quiet
    $sourceGitDir = Join-Path $source '.git'
    $retryJson = '{"version":"ci-retry-v1"}' + "`n"
    $timingV2Json = '{"version":"ci-timing-v2"}' + "`n"
    $unknownJson = '{"version":"unknown-future"}' + "`n"
    $twoTierJson = '{"version":"ci-two-tier-v2"}' + "`n"
    $sourceStream = @"
commit refs/heads/legacy
mark :1
committer Fixture <fixture@example.invalid> 1700000001 +0000
data 19
Legacy feature base

commit refs/heads/retry
mark :2
committer Fixture <fixture@example.invalid> 1700000002 +0000
data 22
Retry-qualified source
from :1
M 100644 inline eng/ci-acceptance-policy.json
data $([Text.Encoding]::UTF8.GetByteCount($retryJson))
$retryJson

commit refs/heads/pr-head
mark :3
committer Fixture <fixture@example.invalid> 1700000003 +0000
data 14
Legacy PR head
from :1

commit refs/heads/pr-merge
mark :4
committer Fixture <fixture@example.invalid> 1700000004 +0000
data 12
Tested merge
from :2
merge :3

commit refs/heads/pr-forged
mark :5
committer Fixture <fixture@example.invalid> 1700000005 +0000
data 38
Unobserved merge with the same parents
from :2
merge :3

commit refs/heads/pr-legacy-merge
mark :6
committer Fixture <fixture@example.invalid> 1700000006 +0000
data 19
Legacy tested merge
from :1
merge :3

commit refs/heads/timing-v2
mark :7
committer Fixture <fixture@example.invalid> 1700000007 +0000
data 31
Source-qualified optional scale
from :2
M 100644 inline eng/timing-policy.json
data $([Text.Encoding]::UTF8.GetByteCount($timingV2Json))
$timingV2Json

commit refs/heads/unknown-contract
mark :8
committer Fixture <fixture@example.invalid> 1700000008 +0000
data 23
Unknown source contract
from :2
M 100644 inline eng/ci-acceptance-policy.json
data $([Text.Encoding]::UTF8.GetByteCount($unknownJson))
$unknownJson

commit refs/heads/historical-no-contract
mark :9
committer Fixture <fixture@example.invalid> 1700000009 +0000
data 40
Historical source without retry contract
from :1

commit refs/heads/two-tier
mark :10
committer Fixture <fixture@example.invalid> 1700000010 +0000
data 25
Two-tier CI health source
from :1
M 100644 inline eng/ci-acceptance-policy.json
data $([Text.Encoding]::UTF8.GetByteCount($twoTierJson))
$twoTierJson

done
"@ -replace "`r`n", "`n"
    Invoke-FastImport $sourceGitDir $sourceStream
    $sourceRevs = @{}
    foreach ($line in @(git --git-dir=$sourceGitDir for-each-ref --format="%(refname:short) %(objectname)" refs/heads)) {
        $parts = $line -split ' '
        $sourceRevs[$parts[0]] = $parts[1]
    }
    $legacyRevision = $sourceRevs['legacy']
    $revision = $sourceRevs['retry']
    $prHeadRevision = $sourceRevs['pr-head']
    $prMergeRevision = $sourceRevs['pr-merge']
    $forgedPrMergeRevision = $sourceRevs['pr-forged']
    $legacyPrMergeRevision = $sourceRevs['pr-legacy-merge']
    $timingV2Revision = $sourceRevs['timing-v2']
    $unknownContractRevision = $sourceRevs['unknown-contract']
    $historicalRevision = $sourceRevs['historical-no-contract']
    $twoTierRevision = $sourceRevs['two-tier']
    $run = @{
        id = 51; run_attempt = 1; head_sha = $revision; path = '.github/workflows/ci.yml'
        status = 'completed'; event = 'push'; head_branch = 'main'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $jobs = @()
    $fixtureArtifacts = @{}
    $artifactDownloads = [Collections.Generic.List[string]]::new()
    $workers = @(
        @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models' },
        @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence' },
        @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)' },
        @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)' },
        @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)' },
        @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)' }
    )
    $configuration = @{
        workload = 'OrgExplorer.Core.Tests'; testTree = 'c' * 40; fixtureTree = 'd' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0')
        os = 'Windows'; architecture = 'X64'; processors = 4; image = 'win25'; imageVersion = '1'
        powershell = '7.6.10'; setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    for ($i = 0; $i -lt $workers.Count; $i++) {
        $worker = $workers[$i]
        $jobs += @{ id = 100 + $i; name = $worker.job; status = 'completed'; conclusion = 'success'
            run_attempt = 1; started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:02:05Z'; steps = @() }
        $directory = Join-Path $uploads "$($worker.worker)-attempt-1"
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        if (!$worker.partition) {
            $steps = if ($worker.worker -ceq 'core') { Get-CoreHealthSteps } else { @('restore', 'test') }
            @{
                schemaVersion = 1; lane = $worker.lane; revision = $revision; runId = '51'; runAttempt = '1'
                complete = $true; outcome = 'success'; executionSeconds = 120; targetSeconds = 300
                ceilingSeconds = if ($worker.worker -ceq 'core') { 300 } else { 660 }
                selector = if ($worker.worker -ceq 'core') { 'all' } else { 'Category!=Performance' }
                policyVersion = "$($worker.worker)-original-v1"; configuration = $configuration
                startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:02:00Z'
                steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1 } })
            } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'execution.json')
            '<TestRun><Results><UnitTestResult testName="Real.workflow" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                Set-Content (Join-Path $directory 'result.trx')
        } else {
            $partitions = Get-DesktopPartitions -HighResolution:($worker.lane -ceq 'high-resolution')
            $steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows')
            if ($worker.partition -ceq 'workspace') { $steps += @('profile-note-refresh', 'update-yield', 'release-isolation') }
            @{
                schemaVersion = 1; lane = $worker.lane; partition = $worker.partition
                revision = $revision; runId = '51'; runAttempt = '1'; complete = $true
                executionSeconds = 100; ceilingSeconds = 900; finishedAt = '2026-11-25T10:02:00Z'
                steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1 } })
            } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'execution.json')
            @{ schemaVersion = 1; scenarios = @($partitions[$worker.partition] | ForEach-Object {
                @{ name = $_; status = 'Passed'; seconds = 1; error = $null
                    startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:00:01Z' }
            }) } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'scenarios.json')
        }
        Add-Artifact ([string](210 + $i)) "$($worker.worker)-attempt-1"
    }
    Write-Selection @(1, 1, 1, 1, 1, 1) 1
    $original = Observe -Publish
    $originalTip = Get-BranchTip $remote
    $attempt1Remote = Join-Path $fixture 'attempt1-snapshot.git'
    Copy-DirectoryFast $remote $attempt1Remote
    foreach ($job in $jobs) { $job.id += 1000; $job.run_attempt = 2 }
    Write-Selection @(1, 1, 1, 1, 1, 1) 2
    $artifactDownloads.Clear()
    $reused = Observe -Publish
    $references = @($reused.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' })
    Assert ($references.Count -eq 6) "Gate-only retry did not persist six original-observation references: $($reused.summary)"
    $blobSpecs = @()
    foreach ($reference in $references) {
        Assert ($reference.originalObservation.path -ceq "lanes/51/1/$($reference.worker).json" -and
            $reference.originalObservation.runAttempt -ceq '1' -and
            $reference.originalObservation.validation -ceq 'success' -and
            $null -eq $reference.measurements -and !$reference.comparisonInputEligible -and !$reference.baselineEligible) `
            "Reuse changed the original identity/outcome or acquired a duplicate measurement input: $($reference | ConvertTo-Json -Depth 10 -Compress); originals: $($original.records | Where-Object { $_.lane -ceq $reference.worker } | ConvertTo-Json -Depth 10 -Compress)"
        $blobSpecs += "${originalTip}:lanes/51/1/$($reference.worker).json"
        $blobSpecs += "refs/heads/ci-health-data:lanes/51/1/$($reference.worker).json"
    }
    $resolvedBlobs = @(git --git-dir=$remote rev-parse @blobSpecs)
    for ($b = 0; $b -lt $resolvedBlobs.Count; $b += 2) {
        Assert ($resolvedBlobs[$b] -ceq $resolvedBlobs[$b + 1]) 'Retry publication changed immutable producer bytes.'
    }
    Assert (($artifactDownloads -join ',') -ceq '502' -and $reused.summary.Contains('not a new timing sample')) `
        'Reuse downloaded producers again or concealed its nonmeasurement scope.'
    $preview = Observe-Cached (@($original.records) + @($reused.records)) -TimingPolicyPreview
    Assert (@($preview.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 6 -and
        $preview.summary.Contains('not a new timing sample')) `
        'Timing preview failed to summarize reused workers without turning them into measurements.'
    $block1Records = [Collections.Generic.List[object]]::new()
    foreach ($r in $original.records) { $block1Records.Add($r) }
    foreach ($r in $reused.records) { $block1Records.Add($r) }
    New-Execution 2 3 140
    Write-Selection @(1, 1, 3, 1, 1, 1) 3
    $mixed = Observe-Cached $block1Records.ToArray()
    foreach ($r in $mixed.records) { $block1Records.Add($r) }
    $newNative = @($mixed.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' })[0]
    Assert ($newNative.validation -ceq 'success' -and $newNative.runAttempt -ceq '3' -and
        $newNative.measurements.executionSeconds -eq 140 -and $newNative.evidence.artifactId -eq 232 -and
        @($mixed.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 5) `
        "A new native execution required its reused sibling to become a fresh same-attempt measurement: $($newNative.diagnostics -join '; ')"
    New-Execution 1 4 150
    Write-Selection @(1, 4, 3, 1, 1, 1) 4 -FromTemplate
    $successive = Observe-Cached $block1Records.ToArray()
    foreach ($r in $successive.records) { $block1Records.Add($r) }
    Add-HealthRecordsFast $remote (@($mixed.records) + @($successive.records)) 'Record attempts 3 and 4'
    $newFilesystem = @($successive.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'filesystem' })[0]
    Assert ($newFilesystem.validation -ceq 'success' -and $newFilesystem.measurements.executionSeconds -eq 150 -and
        $newFilesystem.reliability.attempts -eq 2 -and $newFilesystem.reliability.success -eq 2) `
        'Successive retry lost a newly executed filesystem measurement or counted reuse references as executions.'
    $nativeReference = @($successive.records | Where-Object {
        $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'desktop-people'
    })[0]
    Assert ($nativeReference.originalObservation.path -ceq 'lanes/51/3/desktop-people.json' -and
        $nativeReference.originalObservation.executionSeconds -eq 140) 'Successive reuse formed a reference chain or lost its true producer.'
    $tip = Get-BranchTip $remote
    $duplicateFailure = $null
    try { $null = Observe -Publish } catch { $duplicateFailure = $_.Exception.Message }
    Assert ($duplicateFailure -clike '*already recorded*' -and
        (Get-BranchTip $remote) -ceq $tip) `
        'Repeated observation replaced an existing producer/reference or appended duplicate timing input.'
    $missingOriginal = Observe-Cached @()
    $types = Get-LaneHealthRecordTypes
    foreach ($r in $missingOriginal.records) { $null = Get-HealthRecordPath $r $types }
    $reference = @($missingOriginal.records | Where-Object recordType -CEQ 'ci-worker-reference')[0]
    Assert ($reference.originalObservation.state -ceq 'unavailable' -and
        $null -eq $reference.originalObservation.executionSeconds -and
        $missingOriginal.summary.Contains('not repaired or upgraded')) `
        'Later acceptance backfilled an unavailable original observation into a green measurement.'
    $run.run_attempt = 5
    New-Execution 0 5 301
    Write-Selection @(5, 4, 3, 1, 1, 1) 5 -FromTemplate
    $overrun = Observe-Cached $block1Records.ToArray()
    foreach ($r in $overrun.records) { $block1Records.Add($r) }
    Add-HealthRecordsFast $remote $overrun.records 'Record core overrun attempt 5'
    $failedCore = @($overrun.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
    Assert ($failedCore.validation -ceq 'failure' -and $failedCore.measurements.executionSeconds -eq 301 -and
        $failedCore.reliability.attempts -eq 2) 'Actual new core execution lost its original safety refusal.'
    $failedBlob = git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/5/core.json
    Write-Selection @(5, 4, 3, 1, 1, 1) 6 -FromTemplate
    $reusedFailure = Observe -Publish
    foreach ($r in $reusedFailure.records) { $block1Records.Add($r) }
    $failedReference = @($reusedFailure.records | Where-Object {
        $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'core'
    })[0]
    Assert ($failedReference.originalObservation.state -ceq 'rejected' -and
        $failedReference.originalObservation.validation -ceq 'failure' -and
        $failedReference.originalObservation.executionSeconds -eq 301 -and
        (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/5/core.json) -ceq $failedBlob) `
        'A later green gate upgraded the original overrun or rewrote failed history.'
    $selectionPath = Join-Path $uploads 'ci-selection-attempt-6\selection.json'
    $selectionText = Get-Content $selectionPath -Raw
    try {
        $changes = @(
            { $fixtureArtifacts['506'].expired = $true },
            { $fixtureArtifacts['506'].workflow_run.id = 99 },
            { $fixtureArtifacts['506'].workflow_run.repository_id = 99 },
            { $fixtureArtifacts['506'].workflow_run.head_repository_id = 99 },
            { $fixtureArtifacts['506'].workflow_run.head_sha = 'f' * 40 },
            { $document.runId = '99' },
            { $document.revision = 'f' * 40 },
            { $document.consumingAttempt = '5' },
            { $document.workers[0].originAuthenticated = $false; $document.workers[0].reason = 'New origin receipt refused.' },
            { $document.workers[0].producerAttempt = '7' },
            { $document.workers[0].effectiveResult = 'cancelled' },
            { $document.workers[0].effectiveJobId = 99999 }
        )
        for ($cIdx = 0; $cIdx -lt $changes.Count; $cIdx++) {
            $change = $changes[$cIdx]
            $metadata = $fixtureArtifacts['506'] | ConvertTo-Json -Depth 12
            $document = $selectionText | ConvertFrom-Json -AsHashtable
            try {
                & $change
                $document | ConvertTo-Json -Depth 12 | Set-Content $selectionPath
                if ($cIdx -eq 0) {
                    $refused = Observe -HistoryRemote $emptyRemote
                    $core = @($refused.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
                    Assert ($core.validation -ceq 'incomplete' -and $null -eq $core.measurements -and
                        $null -eq $core.hosted.seconds -and $refused.summary.Contains('Execution origin refused')) `
                        'Absent/rejected provenance became a new API-clock measurement or inherited an old pass.'
                } else {
                    Assert (Test-SelectionOriginRefused @('core')) `
                        'Absent/rejected provenance became a new API-clock measurement or inherited an old pass.'
                }
            } finally { $fixtureArtifacts['506'] = $metadata | ConvertFrom-Json -AsHashtable }
        }
    } finally { $selectionText | Set-Content $selectionPath }
    try {
        $document = $selectionText | ConvertFrom-Json -AsHashtable
        $document.workers[0].dependencyResult = 'unknown'
        $document.workers[1].lane = 'desktop'
        $document.workers[2].artifactId = ''
        $document.workers[3].artifactName = 'desktop-workspace-attempt-999'
        $document.workers[4].partition = 'context'
        $document.workers[5].execution = 'new'
        $document | ConvertTo-Json -Depth 12 | Set-Content $selectionPath
        Assert (Test-SelectionOriginRefused @('core', 'filesystem', 'desktop-people', 'desktop-workspace', 'high-resolution-reading', 'high-resolution-context')) `
            'Incomplete dependency/worker/partition/artifact provenance was accepted as an original execution identity.'
    } finally { $selectionText | Set-Content $selectionPath }
    $selectedMetadata = $fixtureArtifacts['506']
    $fixtureArtifacts.Remove('506')
    try {
        $absent = Observe-Cached @()
        $core = @($absent.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.validation -ceq 'incomplete' -and $null -eq $core.measurements -and
            $absent.summary.Contains('Missing or duplicate consuming-attempt')) 'Missing selection provenance inferred a fresh API execution.'
    } finally { $fixtureArtifacts['506'] = $selectedMetadata }
    $jobs[0].conclusion = 'cancelled'
    try {
        $cancelled = Observe-Cached @()
        $core = @($cancelled.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.validation -ceq 'cancelled' -and $null -eq $core.measurements -and
            $null -eq $core.hosted.seconds) 'An earlier selected pass concealed a newer unsuccessful effective outcome.'
    } finally { $jobs[0].conclusion = 'success' }
    $run.run_attempt = 7
    for ($i = 0; $i -lt 6; $i++) { New-Execution $i 7 110 }
    Write-Selection @(7, 7, 7, 7, 7, 7) 7 -FromTemplate
    $full = Observe-Cached $block1Records.ToArray()
    Add-HealthRecordsFast $remote $full.records 'Record full rerun attempt 7'
    Assert (@($full.records | Where-Object { $_.Contains('lane') -and $_.verificationScope -ceq 'runner' -and
        $_.validation -ceq 'success' -and $_.executionOrigin.state -ceq 'new' -and $_.measurements.executionSeconds -eq 110 }).Count -eq 6) `
        'Full rerun did not retain six actual new execution measurements.'
    $retained = Open-HealthHistory (Join-Path $fixture 'reader.git') $remote -AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    Assert (@($retained.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 15 -and
        @($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' -and $_.validation -ceq 'failure' }).Count -eq 1) `
        'The public history reader counted references as measurements or lost the immutable failed execution.'
    $forgedRemote = Join-Path $fixture 'forged.git'
    Copy-DirectoryFast $remote $forgedRemote
    $forgedReference = ((git --git-dir=$forgedRemote show 'refs/heads/ci-health-data:ci-worker-references/51/2/core.json') -join "`n") | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
    $forgedReference.originalObservation.executionSeconds = 999
    Set-BareBranchFiles $forgedRemote 'ci-health-data' @{ 'ci-worker-references/51/2/core.json' = ($forgedReference | ConvertTo-Json -Depth 20) + "`n" } 'Forged original duration'
    $readFailure = $null
    try {
        $null = Open-HealthHistory (Join-Path $fixture 'forged-reader.git') $forgedRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
    } catch { $readFailure = $_.Exception.Message }
    Assert ($readFailure -clike '*original observation*') 'The public reader allowed a reuse reference to change its original duration.'
    $oldTip = Get-BranchTip $remote
    $legacyFailure = $null
    try {
        & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 7 -HistoryRemote $remote -AllowLocalFixture `
            -WorkingDirectory (Join-Path $fixture 'old-writer') -Publish
    } catch { $legacyFailure = $_.Exception.Message }
    Assert ($legacyFailure -clike '*Invoke-LaneHealth.ps1*' -and
        (Get-BranchTip $remote) -ceq $oldTip) `
        'The standalone legacy filesystem writer could duplicate retry-aware execution samples.'
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'failed-matrix-history.git'
    Copy-DirectoryFast $attempt1Remote $remote
    try {
        $baselineTip = Get-BranchTip $remote
        New-Execution 2 2 141
        $path = Join-Path $uploads 'desktop-people-attempt-2\execution.json'
        $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $execution.complete = $false
        $execution.steps[-1].status = 'Failed'
        $execution | ConvertTo-Json -Depth 12 | Set-Content $path
        Write-Selection @(1, 1, 2, 1, 1, 1) 2 -FailedWorker 2
        $failed = Observe -Publish
        $workspace = @($failed.records | Where-Object {
            $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'desktop-workspace'
        })
        Assert ($workspace.Count -eq 1 -and $workspace[0].originalObservation.state -ceq 'retained' -and
            $workspace[0].originalObservation.path -ceq 'lanes/51/1/desktop-workspace.json') `
            'A failed native retry turned its successful reused sibling into a phantom history execution.'
        $people = @($failed.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' })[0]
        Assert ($people.validation -ceq 'failure' -and $people.executionOrigin.state -ceq 'new' -and
            $people.measurements.executionSeconds -eq 141 -and $people.hosted.seconds -eq 125 -and
            $people.evidence.artifactId -eq 222 -and $people.reliability.attempts -eq 2) `
            'An actually failed producer lost its authenticated available execution measurements.'
        Assert ((git --git-dir=$remote rev-parse "${baselineTip}:lanes/51/1/desktop-workspace.json") -ceq
            (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/1/desktop-workspace.json)) `
            'Failed-family observation rewrote the reused sibling original.'
        $jobs[2].conclusion = 'success'
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 3 112 }
        Write-Selection @(3, 3, 3, 3, 3, 3) 3 -FromTemplate
        $recovered = Observe-Cached (@($original.records) + @($failed.records))
        Add-HealthRecordsFast $remote $recovered.records 'Record failed-matrix recovery attempt 3'
        $workspace = @($recovered.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-workspace' })[0]
        Assert ($workspace.reliability.attempts -eq 2 -and $workspace.reliability.incomplete -eq 0) `
            'Persisted failed-family reuse inflated the next real execution reliability count.'
        $retained = Open-HealthHistory (Join-Path $fixture 'failed-matrix-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-workspace' }).Count -eq 2 -and
            @($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' -and
                $_.validation -ceq 'failure' -and $_.measurements.executionSeconds -eq 141 }).Count -eq 1) `
            'The public history reader lost the real failed execution or persisted phantom sibling work.'
        Write-Host 'PASS: failed matrix retries keep CI red, preserve sibling reuse and retain real failed measurements.'
    } finally { $remote = $ordinaryRemote; $jobs[2].conclusion = 'success' }
    $ordinaryRevision = $revision
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'unverified-history.git'
    New-EmptyBareRepo $remote
    try {
        $run.run_attempt = 13
        $unverified = Observe-Cached @()
        $core = @($unverified.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.executionOrigin.state -ceq 'unverified' -and $null -eq $core.reliability -and
            $unverified.summary.Contains('Execution: unverified')) `
            "Missing selection evidence invented execution statistics without authenticated history: $($core.reliability | ConvertTo-Json -Compress)"
        $revision = $legacyRevision; $run.head_sha = $revision; $run.run_attempt = 14
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 14 120 }
        $legacy = Observe-Cached $unverified.records
        $core = @($legacy.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert (!$core.Contains('executionOrigin') -and $core.reliability.attempts -eq 1 -and
            $core.reliability.success -eq 1 -and $core.reliability.incomplete -eq 0) `
            'Legacy execution counting included an unverified diagnostic or required the newer origin field.'
        $revision = $ordinaryRevision; $run.head_sha = $revision
        $seed15Records = @($original.records | ForEach-Object {
            $clone = ($_ | ConvertTo-Json -Depth 30) | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
            $clone.runAttempt = '15'
            $clone.evidence.url = 'https://github.com/geevensingh/org-explorer/actions/runs/51/attempts/15'
            $workerIdx = [array]::IndexOf(@($workers.worker), $clone.lane)
            if ($workerIdx -ge 0) {
                $clone.evidence.artifactId = 200 + $workerIdx + 150
                $clone.evidence.artifactName = "$($clone.lane)-attempt-15"
                $clone.executionOrigin.producerAttempt = '15'
                $clone.executionOrigin.selectionArtifactId = '515'
            }
            $clone
        })
        Write-Selection @(15, 15, 15, 15, 15, 15) 16 -FromTemplate
        $fixtureArtifacts['516'].expired = $true
        try { $expired = Observe-Cached (@($unverified.records) + @($legacy.records) + $seed15Records) }
        finally { $fixtureArtifacts['516'].expired = $false }
        Add-HealthRecordsFast $remote (@($unverified.records) + @($legacy.records) + $seed15Records + @($expired.records)) 'Record attempts 13 through 16'
        $core = @($expired.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.executionOrigin.state -ceq 'unverified' -and $core.reliability.attempts -eq 2 -and
            $core.reliability.success -eq 2 -and $core.reliability.incomplete -eq 0) `
            'An expired gate-only retry was counted as a new execution instead of preserving the two real attempts.'
        $diagnosticBlob = git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/16/core.json
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 17 120 }
        Write-Selection @(17, 17, 17, 17, 17, 17) 17 -FromTemplate
        $recovered = Observe -Publish
        $core = @($recovered.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.reliability.attempts -eq 3 -and $core.reliability.success -eq 3 -and
            $core.reliability.incomplete -eq 0 -and (@($core.recent.runAttempt | Sort-Object) -join ',') -ceq '14,15') `
            'Later real execution reliability included missing/expired diagnostic attempts or lost legacy history.'
        $retained = Open-HealthHistory (Join-Path $fixture 'unverified-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($retained.records | Where-Object { $_.Contains('executionOrigin') -and
            $_.executionOrigin.state -ceq 'unverified' -and $_.validation -ceq 'incomplete' -and
            $null -eq $_.measurements }).Count -eq 12 -and
            (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/16/core.json) -ceq $diagnosticBlob) `
            'Excluding unverified executions deleted or rewrote their immutable diagnostic records.'
    } finally { $remote = $ordinaryRemote; $revision = $ordinaryRevision; $run.head_sha = $revision }
    $ordinaryRevision = $revision
    $headRevision = $prHeadRevision
    $revision = $prMergeRevision
    $run.head_sha = $headRevision; $run.event = 'pull_request'; $run.head_branch = 'feature'
    $run.pull_requests = @(@{ number = 42; head = @{ sha = $headRevision; repo = @{ id = 7 } }
        base = @{ sha = $ordinaryRevision; repo = @{ id = 7 } } })
    $run.referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/scale-verification.yml@$revision"
        ref = 'refs/pull/42/merge'; sha = $revision })
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'pr-history.git'
    New-EmptyBareRepo $remote
    try {
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 8 115 }
        Write-Selection @(8, 8, 8, 8, 8, 8) 8
        $legacyFailure = $null
        try {
            & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 8 -HistoryRemote $remote -AllowLocalFixture `
                -WorkingDirectory (Join-Path $fixture 'legacy-pr-writer')
        } catch { $legacyFailure = $_.Exception.Message }
        Assert ($legacyFailure -clike '*Invoke-LaneHealth.ps1*') `
            'The legacy filesystem observer bypassed a retry-aware tested merge because its PR head was old.'
        $pr = Observe-Cached @() -PublishObservations
        Add-HealthRecordsFast $remote $pr.records 'Record PR attempt 8 observations'
        Assert (@($pr.records | Where-Object { $_.Contains('lane') -and $_.verificationScope -ceq 'runner' -and
            $_.validation -ceq 'success' -and $_.revision -ceq $revision -and !$_.comparisonInputEligible }).Count -eq 6) `
            'A legacy PR head hid its authenticated retry-aware tested merge or acquired comparison authority.'
        Write-Selection @(8, 8, 8, 8, 8, 8) 9 -FromTemplate
        $prRetry = Observe -PublishObservations
        Assert (@($prRetry.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' -and
            $_.originalObservation.state -ceq 'retained' -and $_.originalObservation.path -clike 'observations/51/8/*' }).Count -eq 6) `
            'PR retry lost its baseline-ineligible original-observation namespace.'
        $selectionPath = Join-Path $uploads 'ci-selection-attempt-9\selection.json'
        $selectionText = Get-Content $selectionPath -Raw
        $runText = $run | ConvertTo-Json -Depth 20
        $forgedRevision = $forgedPrMergeRevision
        $historyTip = Get-BranchTip $remote
        $prChanges = @(
            { $run.Remove('referenced_workflows') },
            { $run.referenced_workflows = @() },
            { $run.referenced_workflows[0].ref = 'refs/pull/999/merge' },
            { $run.pull_requests[0].base.sha = $legacyRevision },
            { $run.pull_requests[0].head.sha = $ordinaryRevision },
            { $run.referenced_workflows[0].sha = $headRevision },
            { $run.referenced_workflows += @{ path = "geevensingh/org-explorer/.github/workflows/release-verification.yml@$headRevision"
                ref = 'refs/pull/42/merge'; sha = $headRevision } },
            { $document.revision = $forgedRevision }
        )
        for ($pIdx = 0; $pIdx -lt $prChanges.Count; $pIdx++) {
            $change = $prChanges[$pIdx]
            try {
                $document = $selectionText | ConvertFrom-Json -AsHashtable
                & $change
                $document | ConvertTo-Json -Depth 20 | Set-Content $selectionPath
                if ($pIdx -eq 0) {
                    $refused = Observe
                    Assert (@($refused.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0 -and
                        @($refused.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 0 -and
                        $refused.summary.Contains('Execution origin refused')) `
                        'Unbound/moving PR source or an artifact-declared merge chose the observation contract.'
                } else {
                    Assert (Test-SelectionOriginRefused @('core', 'filesystem', 'desktop-people', 'desktop-workspace', 'high-resolution-reading', 'high-resolution-context')) `
                        'Unbound/moving PR source or an artifact-declared merge chose the observation contract.'
                }
            } finally {
                $run = $runText | ConvertFrom-Json -AsHashtable
                $selectionText | Set-Content $selectionPath
            }
        }
        Assert ((Get-BranchTip $remote) -ceq $historyTip) `
            'Source-provenance refusals changed existing PR observations.'
        $revision = $legacyPrMergeRevision
        $run.pull_requests[0].base.sha = $legacyRevision
        $run.referenced_workflows[0].sha = $revision
        $run.referenced_workflows[0].path = "geevensingh/org-explorer/.github/workflows/scale-verification.yml@$revision"
        $run.run_attempt = 10
        New-Execution 0 10 126
        $legacyPr = Observe-Cached @() -PublishObservations
        $legacyCore = @($legacyPr.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($legacyCore.validation -ceq 'success' -and $legacyCore.measurements.executionSeconds -eq 126 -and
            $legacyCore.revision -ceq $revision -and !$legacyCore.Contains('executionOrigin')) `
            'An authenticated legacy tested merge lost its original same-attempt contract.'
        Write-Host 'PASS: immutable tested PR source selects the merge contract and rejects artifact-only or conflicting source claims.'
    } finally {
        $remote = $ordinaryRemote; $revision = $ordinaryRevision; $run.head_sha = $revision
        $run.event = 'push'; $run.head_branch = 'main'
    }
    $ordinaryRevision = $revision
    $ordinaryRemote = $remote
    $ordinaryJobs = $jobs
    $revision = $timingV2Revision
    $run.head_sha = $revision; $run.event = 'workflow_dispatch'; $run.head_branch = 'feature'
    $remote = Join-Path $fixture 'optional-scale-history.git'
    New-EmptyBareRepo $remote
    try {
        $seed11Records = @($pr.records | ForEach-Object {
            $clone = ($_ | ConvertTo-Json -Depth 30) | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
            $clone.revision = $revision; $clone.controllerRevision = $revision
            $clone.sourcePolicyRevision = $revision; $clone.effectivePolicyVersion = 'ci-timing-v2'
            $clone.sourceEvent = 'workflow_dispatch'; $clone.runAttempt = '11'
            $clone.evidence.url = 'https://github.com/geevensingh/org-explorer/actions/runs/51/attempts/11'
            $workerIdx = [array]::IndexOf(@($workers.worker), $clone.lane)
            if ($workerIdx -ge 0) {
                $clone.evidence.artifactId = 200 + $workerIdx + 110
                $clone.evidence.artifactName = "$($clone.lane)-attempt-11"
                $clone.executionOrigin.producerAttempt = '11'
                $clone.executionOrigin.selectionArtifactId = '511'
            }
            $clone
        })
        Add-HealthRecordsFast $remote $seed11Records 'Record optional scale attempt 11 observations'
        Write-Selection @(11, 11, 11, 11, 11, 11) 12 -FromTemplate
        . "$PSScriptRoot\UiScaleUnionFixture.ps1"
        $rich = New-UiScaleUnionFixture (Join-Path $fixture 'optional-scale') $revision '51' '12' -TimingPolicyVersion ci-timing-v2
        $name = "ui-scale-$revision-51-12"
        & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
            -ExpectedRevision $revision -RunId 51 -RunAttempt 12 -ExpectedPolicyVersion ci-timing-v2 `
            -ExpectedTypingVersion rich-note-original-v1 -ResultsDirectory (Join-Path $uploads $name) | Out-Null
        Add-Artifact '900' $name
        $jobs += @{ id = 900; name = 'Optional manual scale verification / Complete scale acceptance union'
            status = 'completed'; conclusion = 'success'; steps = @()
            started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:03:00Z' }
        $optional = Observe
        $union = @($optional.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'optional-scale-ui-scale' })[0]
        Assert ($union.validation -ceq 'success' -and
            @($optional.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 6 -and
            $optional.summary.Contains('Optional manual scale verification / Complete scale acceptance union') -and
            $optional.summary.Contains('not a new timing sample')) `
            "Optional scale observation failed to summarize its union alongside reused nonmeasurement workers: $($union.diagnostics -join '; ')"
    } finally {
        $remote = $ordinaryRemote; $jobs = $ordinaryJobs; $revision = $ordinaryRevision
        $run.head_sha = $revision; $run.event = 'push'; $run.head_branch = 'main'
    }
    $revision = $unknownContractRevision; $run.head_sha = $revision
    $unknown = Observe-Cached @()
    Assert (@($unknown.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0 -and
        $unknown.summary.Contains('Unknown source CI acceptance contract') -and
        @($unknown.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 0) `
        'Artifact selection provenance opted into retry semantics despite an unknown authenticated source contract.'
    $revision = $historicalRevision; $run.head_sha = $revision; $run.run_attempt = 10
    New-Execution 0 10 125
    $legacy = Observe-Cached @()
    $legacyCore = @($legacy.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
    Assert ($legacyCore.validation -ceq 'success' -and $legacyCore.measurements.executionSeconds -eq 125 -and
        @($legacy.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0) `
        'Historical source lost its original same-attempt measurement rules.'

    # Exercise ci-two-tier-v2 observation, non-sample reuse references, cross-tier/cross-contract refusals, and legacy-writer refusal.
    $twoTierRemote = Join-Path $fixture 'two-tier-history.git'
    New-EmptyBareRepo $twoTierRemote
    $ordinaryRevision = $revision; $ordinaryRemote = $remote
    try {
        $revision = $twoTierRevision; $run.head_sha = $twoTierRevision; $remote = $twoTierRemote
        for ($i = 0; $i -lt 6; $i++) {
            New-Execution $i 20 118
            if ($i -eq 0) {
                $corePath = Join-Path $uploads 'core-attempt-20\execution.json'
                $coreExec = Get-Content $corePath -Raw | ConvertFrom-Json -AsHashtable
                $coreExec.selector = 'Category!=HigherTierGraph'
                $coreExec.acceptanceContract = 'ci-two-tier-v2'
                $coreExec.selectionId = 'lower-tier-core-v1'
                $coreExec | ConvertTo-Json -Depth 12 | Set-Content $corePath
            }
        }
        Write-Selection @(20, 20, 20, 20, 20, 20) 20 -ContractVersion 'ci-two-tier-v2'
        $v2Initial = Observe-Cached @()
        $v2Core = @($v2Initial.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($v2Core.validation -ceq 'success' -and $v2Core.selector -ceq 'Category!=HigherTierGraph' -and
            $v2Core.executionOrigin.contractVersion -ceq 'ci-two-tier-v2' -and $v2Core.executionOrigin.state -ceq 'new') `
            "Two-tier initial observation lost core selector or v2 contract provenance: $($v2Core | ConvertTo-Json -Depth 8 -Compress)"

        # Gate-only retry under ci-two-tier-v2: reused workers emit references, never new timing samples or cohort executions.
        foreach ($job in $jobs) { $job.id += 2000; $job.run_attempt = 21 }
        Write-Selection @(20, 20, 20, 20, 20, 20) 21 -ContractVersion 'ci-two-tier-v2' -FromTemplate
        $v2Reused = Observe-Cached $v2Initial.records
        Add-HealthRecordsFast $twoTierRemote (@($v2Initial.records) + @($v2Reused.records)) 'Record two-tier attempts 20 and 21'
        $v2Refs = @($v2Reused.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' })
        Assert ($v2Refs.Count -eq 6) "Two-tier gate-only retry did not emit six non-measurement references."
        $v2CoreRef = @($v2Refs | Where-Object { $_.worker -ceq 'core' })[0]
        Assert ($v2CoreRef.contractVersion -ceq 'ci-two-tier-v2' -and $v2CoreRef.tier -ceq 'lower-tier-ci' -and
            $v2CoreRef.selection -ceq 'Category!=HigherTierGraph' -and
            !$v2CoreRef.baselineEligible -and !$v2CoreRef.comparisonInputEligible -and $null -eq $v2CoreRef.measurements -and
            $v2CoreRef.originalObservation.path -ceq 'lanes/51/20/core.json' -and
            $v2CoreRef.originalObservation.state -ceq 'retained') `
            'Two-tier reused worker reference lost tier/selection provenance or acquired measurement/cohort authority.'

        # Partial retry re-executing core counts only actual executions, not the reused reference.
        New-Execution 0 22 135
        $core22Path = Join-Path $uploads 'core-attempt-22\execution.json'
        $core22 = Get-Content $core22Path -Raw | ConvertFrom-Json -AsHashtable
        $core22.selector = 'Category!=HigherTierGraph'
        $core22.acceptanceContract = 'ci-two-tier-v2'
        $core22.selectionId = 'lower-tier-core-v1'
        $core22 | ConvertTo-Json -Depth 12 | Set-Content $core22Path
        Write-Selection @(22, 20, 20, 20, 20, 20) 22 -ContractVersion 'ci-two-tier-v2'
        $v2Partial = Observe -Publish
        $v2Core22 = @($v2Partial.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($v2Core22.validation -ceq 'success' -and $v2Core22.reliability.attempts -eq 2 -and
            $v2Core22.reliability.success -eq 2 -and $v2Core22.selector -ceq 'Category!=HigherTierGraph' -and
            @($v2Partial.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 5) `
            'Two-tier partial retry counted a reused worker as an execution or lost five sibling references.'

        # Public history reader validates v2 records and references cleanly.
        $v2History = Open-HealthHistory (Join-Path $fixture 'v2-reader.git') $twoTierRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($v2History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'ci-worker-reference' -and $_.contractVersion -ceq 'ci-two-tier-v2' }).Count -eq 11) `
            'Public history reader failed to validate ci-two-tier-v2 non-measurement references.'

        # Tampered selection.json (relabelled v1 contract or old core selector='all') fails closed in CiHealth.
        $v2SelPath = Join-Path $uploads 'ci-selection-attempt-21\selection.json'
        $v2SelText = Get-Content $v2SelPath -Raw
        try {
            $run.run_attempt = 21
            $v2Tampers = @(
                { $doc.schemaVersion = 1; $doc.contractVersion = 'ci-retry-v1' },
                { $doc.tier = 'higher-tier-validation' },
                { $doc.selections.core = 'all' },
                { $doc.workers[0].selection = 'all' }
            )
            for ($tIdx = 0; $tIdx -lt $v2Tampers.Count; $tIdx++) {
                $doc = $v2SelText | ConvertFrom-Json -AsHashtable
                & $v2Tampers[$tIdx]
                $doc | ConvertTo-Json -Depth 12 | Set-Content $v2SelPath
                if ($tIdx -eq 0) {
                    $refusedObs = Observe -HistoryRemote $emptyRemote
                    $refusedCore = @($refusedObs.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
                    Assert ($refusedCore.validation -ceq 'incomplete' -and $null -eq $refusedCore.measurements -and
                        $null -eq $refusedCore.hosted.seconds -and $refusedCore.executionOrigin.state -ceq 'unverified') `
                        'Cross-tier or relabelled selection provenance was accepted by CiHealth.'
                } else {
                    Assert (Test-SelectionOriginRefused @('core')) `
                        'Cross-tier or relabelled selection provenance was accepted by CiHealth.'
                }
            }
        } finally { $v2SelText | Set-Content $v2SelPath }

        # Relabelled core artifact (selector='all' or TRX containing moved test) fails closed in Invoke-LaneHealth.
        $run.run_attempt = 22
        $origCore22 = Get-Content $core22Path -Raw
        try {
            $badCore22 = $origCore22 | ConvertFrom-Json -AsHashtable
            $badCore22.selector = 'all'
            $badCore22 | ConvertTo-Json -Depth 12 | Set-Content $core22Path
            $badObs = Observe-Cached @()
            $badCoreRec = @($badObs.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
            Assert ($badCoreRec.validation -ceq 'incomplete' -and $badCoreRec.evidence.state -ceq 'rejected' -and $null -eq $badCoreRec.measurements) `
                'Old selector=all core artifact was accepted as a valid ci-two-tier-v2 observation.'
        } finally { $origCore22 | Set-Content $core22Path }

        # Legacy Invoke-FilesystemHealth refuses ci-two-tier-v2 source.
        $v2Tip = Get-BranchTip $twoTierRemote
        $legacyV2Failure = $null
        try {
            & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 22 -HistoryRemote $twoTierRemote -AllowLocalFixture `
                -WorkingDirectory (Join-Path $fixture 'legacy-v2-writer') -Publish
        } catch { $legacyV2Failure = $_.Exception.Message }
        Assert ($legacyV2Failure -clike '*Invoke-LaneHealth.ps1*' -and
            (Get-BranchTip $twoTierRemote) -ceq $v2Tip) `
            'Legacy filesystem writer accepted a ci-two-tier-v2 run.'
    } finally {
        $revision = $ordinaryRevision; $run.head_sha = $ordinaryRevision; $remote = $ordinaryRemote
    }
    Write-Host 'PASS: retry and two-tier observation contracts.'
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    Remove-Item Function:\gh
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
