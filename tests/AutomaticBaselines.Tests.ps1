param([switch]$PlanOnly, [switch]$SmokeOnly, [switch]$RichIdentityOnly, [switch]$RichIdentitySourceOnly,
    [switch]$RichNativeIdentityOnly, [string]$GateSnapshotDirectory,
    [string]$EventVersionMetadata, [string]$EventVersionCase,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4')][string]$GatePolicyVersion = 'ci-timing-v2')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.test-workspaces\baselines-' + [guid]::NewGuid().ToString('N'))
if ($RichIdentityOnly -or $RichIdentitySourceOnly -or $RichNativeIdentityOnly) {
    $fixture = Join-Path $root ('.test-workspaces\ri-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
}
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$gitTemplate = Join-Path $fixture 'git-template'
New-Item -ItemType Directory -Path (Join-Path $gitTemplate 'hooks') -Force | Out-Null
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
& $script:gitExe init --bare --quiet $emptyBareTemplate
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
$script:fastImportTimestamp = 1700000000
function Set-BareBranchFiles([string]$GitDir, [string]$Branch, [hashtable]$Files, [string]$Message) {
    $script:fastImportTimestamp++
    $sb = [Text.StringBuilder]::new()
    [void]$sb.Append("commit refs/heads/$Branch`ncommitter Fixture <fixture@example.invalid> $($script:fastImportTimestamp) +0000`n")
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
function Get-BranchTip([string]$GitDir, [string]$Branch = 'main') {
    $refFile = Join-Path $GitDir ("refs\heads\" + $Branch.Replace('/', '\'))
    if (Test-Path -LiteralPath $refFile -PathType Leaf) { return [IO.File]::ReadAllText($refFile).Trim() }
    return (& $script:gitExe "--git-dir=$GitDir" rev-parse "refs/heads/$Branch").Trim()
}
. "$PSScriptRoot\UiScaleUnionFixture.ps1"
. "$root\eng\NonUiCohort.ps1"
$checks = 0
$cleanupRoots = @{}
$cleanupContexts = @{}
. "$PSScriptRoot\CleanupEvidenceFixture.ps1"
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected $Reason
}
function Invoke-FixtureGit([string]$Directory, [string[]]$Arguments) {
    $output = & git -C $Directory @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $($output -join ' ')" }
    return ($output -join "`n")
}
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -ceq 'run' -and $args[1] -ceq 'download') {
        if ($global:BaselineFixture.ContainsKey('downloadHook')) {
            $hook = $global:BaselineFixture.downloadHook
            $global:BaselineFixture.Remove('downloadHook')
            & $hook
        }
        $name = $args[[Array]::IndexOf($args, '--name') + 1]
        $destination = $args[[Array]::IndexOf($args, '--dir') + 1]
        Copy-DirectoryFast $global:BaselineFixture.evidence[$name] $destination
        return
    }
    $endpoint = $args[1]
    $ciId = $global:BaselineFixture.ci.id
    $cohortRun = $global:BaselineFixture.cohortRun
    if ($endpoint -match '/actions/runs/(?<run>[0-9]+)/attempts/(?<attempt>[0-9]+)$') {
        $key = "$($Matches.run)-$($Matches.attempt)"
        if ($cleanupContexts.ContainsKey($key) -and $Matches.run -ne [string]$cohortRun) {
            $cleanupContexts[$key] | ConvertTo-Json -Depth 20
            return
        }
    }
    switch -Regex ($endpoint) {
        '/git/trees/(?<revision>[0-9a-f]{40})\?recursive=1$' {
            $entry = & git "--git-dir=$($global:BaselineFixture.sourceRemote)" ls-tree $Matches.revision -- eng/timing-policy.json
            if ($LASTEXITCODE -ne 0) { throw 'Fixture source tree unavailable.' }
            $tree = @()
            if ($entry -match '^100644 blob (?<blob>[0-9a-f]{40})') {
                $tree = @(@{ path = 'eng/timing-policy.json'; type = 'blob'; sha = $Matches.blob })
            }
            @{ truncated = $false; tree = $tree } | ConvertTo-Json -Depth 10; return
        }
        '/git/blobs/(?<blob>[0-9a-f]{40})$' {
            $text = (& git "--git-dir=$($global:BaselineFixture.sourceRemote)" cat-file blob $Matches.blob) -join "`n"
            if ($LASTEXITCODE -ne 0) { throw 'Fixture policy blob unavailable.' }
            @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } |
                ConvertTo-Json; return
        }
        "/actions/runs/$ciId/attempts/1$" { $global:BaselineFixture.ci | ConvertTo-Json -Depth 10; return }
        "/actions/runs/$ciId(/attempts/1)?/jobs\?per_page=100$" {
            ConvertTo-Json -InputObject @(@{ jobs = $global:BaselineFixture.ciJobs }) -Depth 10; return
        }
        "/actions/runs/$ciId/artifacts\?per_page=100$" {
            ConvertTo-Json -InputObject @(@{ artifacts = @() }) -Depth 10; return
        }
        "/actions/runs/$cohortRun/attempts/1$" {
            @{ id = $cohortRun; run_attempt = 1; head_sha = $global:BaselineFixture.controller
                event = 'workflow_run'; path = '.github/workflows/non-ui-cohorts.yml'; status = $global:BaselineFixture.status
                conclusion = $global:BaselineFixture.outcome
                referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/rich-cohort-sample.yml@$($global:BaselineFixture.controller)"
                    ref = 'refs/heads/main'; sha = $global:BaselineFixture.controller })
                head_repository = @{ full_name = 'geevensingh/org-explorer' } } | ConvertTo-Json -Depth 10
            return
        }
        "/actions/runs/$cohortRun/attempts/1/jobs\?per_page=100$" {
            ConvertTo-Json -InputObject @(@{ jobs = $global:BaselineFixture.jobs }) -Depth 10; return
        }
        "/actions/runs/$cohortRun/artifacts\?per_page=100$" {
            ConvertTo-Json -InputObject @(@{ artifacts = $global:BaselineFixture.artifacts }) -Depth 10; return
        }
        default { throw "Unexpected external GitHub operation: $($args -join ' ')" }
    }
}
function Start-Process {
    param([string]$FilePath, [object[]]$ArgumentList, [switch]$PassThru, [switch]$NoNewWindow,
        [string]$RedirectStandardOutput, [string]$RedirectStandardError)
    Start-CleanupFixtureProcess $FilePath $ArgumentList $cleanupRoots -PassThru:$PassThru `
        -NoNewWindow:$NoNewWindow -RedirectStandardOutput $RedirectStandardOutput -RedirectStandardError $RedirectStandardError
}
function Add-MainFixtureRevision([string]$Text, [string]$PolicyVersion = $null) {
    $files = @{ 'product.txt' = ($Text + "`n") }
    if ($PolicyVersion) {
        $files['eng/timing-policy.json'] = (@{ version = $PolicyVersion } | ConvertTo-Json -Compress) + "`n"
    }
    Set-BareBranchFiles $remote 'main' $files $Text
    return Get-BranchTip $remote 'main'
}
function Select-BaselineFixture([string]$Revision, [int]$CiId, [int]$CohortRun) {
    $global:BaselineFixture.ci.head_sha = $Revision; $global:BaselineFixture.ci.id = $CiId
    $global:BaselineFixture.cohortRun = $CohortRun; $global:BaselineFixture.controller = $Revision
    $global:BaselineFixture.status = 'in_progress'; $global:BaselineFixture.outcome = $null
    $global:BaselineFixture.jobs = @(); $global:BaselineFixture.artifacts = @()
    $cleanupContexts["$CohortRun-1"] = @{
        id = $CohortRun; run_attempt = 1; head_sha = $Revision; event = 'workflow_run'
        path = '.github/workflows/non-ui-cohorts.yml'; status = 'completed'; conclusion = 'success'
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
        referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/rich-cohort-sample.yml@$Revision"
            ref = 'refs/heads/main'; sha = $Revision })
    }
}
function New-CompleteBaselineSample([int]$Number, [string]$Revision, [double]$Seconds, [double]$Latency,
    [string]$ImageVersion = '20261116', [string]$TimingPolicyVersion = 'ci-timing-v2',
    [switch]$SuccessfulCleanup) {
    $runId = [string]$global:BaselineFixture.cohortRun
    $directory = Join-Path $fixture "evidence-$Revision-$runId-$Number"
    $nonUi = Join-Path $directory 'non-ui'
    $invocation = [guid]::NewGuid().ToString('N')
    $runName = "run-$invocation"
    $cohortId = "$Revision-$runId-1"
    New-Item -ItemType Directory -Path (Join-Path $nonUi $runName) -Force | Out-Null
    $report = @{
        schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
        cohortId = $cohortId; sample = $Number; invocationId = $invocation; runId = $runId; runAttempt = '1'
        filter = 'Category=Performance'; requiredTests = @($PerformanceTests)
        outcome = 'success'; observedOutcome = 'success'; diagnosticOnly = $false; phase = 'finished'
        trackedChanges = $false; untrackedChanges = $false; ceilingSeconds = 660; observationSeconds = 660
        executionSeconds = $Seconds; runDirectory = $runName
        startedAt = '2026-11-25T10:00:00Z'; completedAt = ([DateTimeOffset]'2026-11-25T10:00:00Z').AddSeconds($Seconds).ToString('O')
        steps = @(@{ name = 'restore'; seconds = 10; exitCode = 0 }, @{ name = 'test'; seconds = 100; exitCode = 0 })
        configuration = @{ workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
            sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
            processors = 4; image = 'win25'; imageVersion = $ImageVersion; powershell = '7.6'
            setup = 'locked-restore;isolated-build;setup-and-cleanup-included' }
    }
    if ($TimingPolicyVersion -ceq 'ci-timing-v4' -and $SuccessfulCleanup) {
        $report.policyVersion = $TimingPolicyVersion
        $report.acceptancePolicyVersion = $TimingPolicyVersion
        $report.verificationOutcome = 'success'
        $report.cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
    }
    $report | ConvertTo-Json -Depth 15 | Set-Content (Join-Path $nonUi 'result.json')
    Copy-Item -LiteralPath (Join-Path $nonUi 'result.json') -Destination (Join-Path $nonUi "$runName\result.json")
    @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results><UnitTestResult testName="$($PerformanceTests[0])" outcome="Passed" /></Results>
<ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@ | Set-Content (Join-Path $nonUi "$runName\result.trx")
    $log = @($NonUiCohortPhases | ForEach-Object { "SCALE END $_; outcome=Passed; ms=10.0;" })
    $profile = @{ samplesMs = @($Latency) * 21; p95Ms = $Latency; budgetMs = 1000
        percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' }
    $log += 'SCALE ORDINARY-PROFILE ' + ($profile | ConvertTo-Json -Compress)
    if ($TimingPolicyVersion -ceq 'ci-timing-v4') {
        $log = @($log | ForEach-Object {
            if ($_ -cmatch '^SCALE END (?<name>[^;]+);') { "SCALE BEGIN $($Matches.name);" }
            $_
        })
    }
    $log | Set-Content (Join-Path $nonUi "$runName\scale-measurements.log")
    if ($TimingPolicyVersion -ceq 'ci-timing-v4' -and !$SuccessfulCleanup) {
        Add-SignedCleanupFixture $nonUi $global:BaselineFixture.controller $cleanupRoots
    }
    $rich = New-UiScaleUnionFixture (Join-Path $directory 'rich') $Revision $runId '1' `
        -RunName ('run-' + [guid]::NewGuid().ToString('N')) -TailRunName ('run-' + [guid]::NewGuid().ToString('N')) `
        -TimingPolicyVersion $TimingPolicyVersion
    foreach ($worker in @('prefix', 'tail')) {
        $path = Join-Path $rich[$worker] 'result.json'
        $data = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $data.cohortId = $cohortId; $data.sample = $Number
        $data.policyVersion = $TimingPolicyVersion
        $data.configuration.imageVersion = $ImageVersion
        if ($worker -ceq 'prefix') { $data.ceilingSeconds = 900; $data.observationSeconds = 900 }
        $data.executionSeconds = $Seconds
        $data.startedAt = $report.startedAt; $data.completedAt = $report.completedAt
        $data | ConvertTo-Json -Depth 15 | Set-Content $path
        $data | ConvertTo-Json -Depth 15 | Set-Content (Join-Path $rich[$worker] "$($data.runDirectory)\result.json")
        $profilePath = Join-Path $rich[$worker] "$($data.runDirectory)\scale-mutation-$(if ($worker -ceq 'prefix') { 'save-prefix' } else { 'delivery-tail' })-ui-sqlite-rich-profile-latency-$(if ($worker -ceq 'prefix') { 'background-export' } else { 'normal-executable' }).json"
        $rawProfile = Get-Content $profilePath -Raw | ConvertFrom-Json -AsHashtable
        $rawProfile.samplesMs = @($Latency) * 21; $rawProfile.p95Ms = $Latency
        if ($TimingPolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4')) { $rawProfile.goalMet = $Latency -le 1000 }
        $rawProfile | ConvertTo-Json -Depth 15 | Set-Content $profilePath
        if ($worker -ceq 'prefix') {
            foreach ($phase in @('normal-executable', 'background-export')) {
                $notePath = Join-Path $rich.prefix "$($data.runDirectory)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json"
                $note = Get-Content $notePath -Raw | ConvertFrom-Json -AsHashtable
                $note.localDurability.samplesMs = @($Latency) * 21; $note.localDurability.p95Ms = $Latency
                $note.localDurability.budgetMs = 1500; $note.localDurability.policyVersion = $TimingPolicyVersion
                $note.localDurability.temporaryCeiling = $false
                $note.localDurability.goalMet = $Latency -le 1000
                $note | ConvertTo-Json -Depth 15 | Set-Content $notePath
            }
        }
    }
    if ($TimingPolicyVersion -ceq 'ci-timing-v4' -and !$SuccessfulCleanup) {
        foreach ($worker in @('prefix', 'tail')) { Add-SignedCleanupFixture $rich[$worker] $global:BaselineFixture.controller $cleanupRoots }
    }
    & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
        -ExpectedRevision $Revision -RunId $runId -RunAttempt 1 -ResultsDirectory (Join-Path $directory 'active-union') `
        -CohortId $cohortId -Sample $Number -ExpectedPolicyVersion $TimingPolicyVersion -ExpectedTypingVersion rich-note-original-v1
    $rich.union = Join-Path $directory 'active-union'
    foreach ($worker in @('non-ui', 'prefix', 'tail', 'union')) {
        $name = if ($worker -ceq 'non-ui') { "non-ui-cohort-$cohortId-sample-$Number" }
            else { "rich-cohort-$cohortId-sample-$Number-$worker" }
        $global:BaselineFixture.evidence[$name] = if ($worker -ceq 'non-ui') { $nonUi } else { $rich[$worker] }
        $id = [int]$runId * 100 + 10 * $Number + [array]::IndexOf(@('non-ui', 'prefix', 'tail', 'union'), $worker)
        $global:BaselineFixture.jobs += @{ id = $id; runner_id = $id + 1000; status = 'completed'; conclusion = 'success'
            name = if ($worker -ceq 'non-ui') { "Non-UI cohort sample ($Number)" } else { "Rich cohort $worker ($Number)" } }
        $global:BaselineFixture.artifacts += @{ id = $id + 2000; name = $name; expired = $false
            expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('d' * 64)
            workflow_run = @{ id = [long]$runId; head_sha = $global:BaselineFixture.controller } }
    }
}
function Set-RichBaselineConfiguration([int]$Number, [string]$Worker, [scriptblock]$Change) {
    $cohortId = "$($global:BaselineFixture.ci.head_sha)-$($global:BaselineFixture.cohortRun)-1"
    $directory = $global:BaselineFixture.evidence["rich-cohort-$cohortId-sample-$Number-$Worker"]
    $union = $global:BaselineFixture.evidence["rich-cohort-$cohortId-sample-$Number-union"]
    $unionReport = Get-Content (Join-Path $union 'result.json') -Raw | ConvertFrom-Json
    foreach ($copy in @($directory, (Join-Path $union "$($unionReport.runDirectory)\$Worker"))) {
        $report = Get-Content (Join-Path $copy 'result.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 30
        & $Change $report.configuration
        $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $copy 'result.json')
        $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $copy "$($report.runDirectory)\result.json")
    }
}
try {
    if ($EventVersionMetadata) {
        . "$root\eng\LaneHealth.ps1"
        . "$root\eng\TimingPolicy.ps1"
        $metadata = Get-Content -LiteralPath $EventVersionMetadata -Raw | ConvertFrom-Json -AsHashtable
        if ($metadata.kind -cne 'isolated-non-production-public-contract-fixture' -or $metadata.hostedMeasurement) {
            throw 'Version refusal requires an explicitly isolated publisher-produced contract fixture.'
        }
        $types = Get-LaneHealthRecordTypes
        $eventRemote = if ($metadata.ContainsKey('eventHistoryRemote')) { $metadata.eventHistoryRemote }
            else { $metadata.rejectedHistoryRemote }
        $original = Open-HealthHistory (Join-Path $fixture 'original.git') $eventRemote `
            -AllowLocalFixture -RecordTypes $types
        $known = Get-TimingCanonicalReference $original $metadata.seriesKey $metadata.sourceB
        Assert ($known.revision -ceq $metadata.sourceA -and $known.eligibility -ceq 'eligible') `
            'The current producer fixture does not expose its valid non-self canonical predecessor.'
        $bundle = $metadata.sampleDirectories[0]
        $execution = New-TimingExecutionRecord (Join-Path $bundle 'non-ui') (Join-Path $bundle 'rich\prefix') `
            (Join-Path $bundle 'rich\tail') $metadata.sourceB '102' '1' -ExpectedPolicyVersion $metadata.policyVersion
        $eventTypes = @('timing-bootstrap', 'timing-plan', 'timing-decision', 'timing-reference')
        if ($metadata.ContainsKey('eventHistoryRemote')) { $eventTypes += 'cohort-observation' }
        foreach ($type in $eventTypes) {
            $events = @($original.records | Where-Object { $_.recordType -ceq $type })
            $event = if ($type -ceq 'timing-plan') {
                @($events | Where-Object { $_.revision -ceq $metadata.sourceB })[0]
            } else { $events[0] }
            $path = Get-HealthRecordPath $event $types
            foreach ($variant in @(
                @{ name = 'unsupported'; value = 999 },
                @{ name = 'missing' },
                @{ name = 'string'; value = [string]$event.schemaVersion },
                @{ name = 'null'; value = $null },
                @{ name = 'floating'; value = [double]$event.schemaVersion },
                @{ name = 'boolean'; value = $true }
            )) {
                $case = "$type-$($variant.name)"
                if ($EventVersionCase -and $EventVersionCase -cne $case) { continue }
                $remote = Join-Path $fixture "$case.git"
                Copy-Item -LiteralPath $eventRemote -Destination $remote -Recurse
                $tip = Invoke-HealthGit $remote @('rev-parse', 'refs/heads/ci-health-data')
                $record = (Invoke-HealthGit $remote @('show', "${tip}:$path")) |
                    ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
                if ($variant.name -ceq 'missing') { $record.Remove('schemaVersion') }
                else { $record.schemaVersion = $variant.value }
                $inputPath = Join-Path $fixture "$case.json"
                $record | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $inputPath
                $null = Invoke-HealthGit $remote @('read-tree', $tip)
                $blob = Invoke-HealthGit $remote @('hash-object', '-w', $inputPath)
                $null = Invoke-HealthGit $remote @('update-index', '--add', '--cacheinfo', "100644,$blob,$path")
                $tree = Invoke-HealthGit $remote @('write-tree')
                $commit = Invoke-HealthGit $remote @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid',
                    'commit-tree', $tree, '-p', $tip, '-m', "Mutate only $case event schema")
                $null = Invoke-HealthGit $remote @('update-ref', 'refs/heads/ci-health-data', $commit, $tip)
                $reason = $null
                $pointer = $null
                try {
                    $replay = Open-HealthHistory (Join-Path $fixture "$case-reader.git") $remote -AllowLocalFixture -RecordTypes $types
                    $pointer = Get-TimingCanonicalReference $replay $metadata.seriesKey $metadata.sourceB
                } catch { $reason = $_.Exception.Message }
                Assert ($null -eq $pointer -and $reason -match '(?i)schema|version') `
                    "Unknown $case protocol replay obtained a canonical pointer or failed for an unrelated reason: $reason"
                $publication = @{} + $original
                $publication.remote = $remote
                if ($type -ceq 'cohort-observation') { $publication.observationWriterAuthorized = $true }
                $publicationReason = $null
                try { $null = Publish-HealthRecord $publication $record }
                catch { $publicationReason = $_.Exception.Message }
                Assert ($publicationReason -match '(?i)schema|version') `
                    "Unknown $case version reached immutable publication without explicit protocol refusal: $publicationReason"
                $consumer = $execution | ConvertTo-Json -Depth 30 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
                $consumerReason = $null
                try {
                    $consumerHistory = Open-HealthHistory (Join-Path $fixture "$case-consumer.git") $remote -AllowLocalFixture -RecordTypes $types
                    Set-TimingExecutionComparison $consumer $consumerHistory
                } catch { $consumerReason = $_.Exception.Message }
                Assert (!$consumer.Contains('timingEvaluation') -and $consumerReason -match '(?i)schema|version') `
                    "Unknown $case protocol yielded an enforced consumer comparison instead of refusal: $consumerReason"
            }
        }
        Assert ($checks -gt 1) 'Requested event version case did not run any protocol mutation.'
        Write-Host "PASS: $checks public publisher-event version refusal checks."
        $global:LASTEXITCODE = 0
        return
    }
    $remote = Join-Path $fixture 'remote with spaces.git'
    New-EmptyBareRepo $remote
    $v2PolicyJson = '{"version":"ci-timing-v2"}' + "`n"
    $initStream = @"
commit refs/heads/main
mark :1
committer Fixture <fixture@example.invalid> 1699999901 +0000
data 18
First main fixture
M 100644 inline product.txt
data 23
First product revision

commit refs/heads/main
mark :2
committer Fixture <fixture@example.invalid> 1699999902 +0000
data 19
Second main fixture
from :1
M 100644 inline product.txt
data 24
Second product revision

M 100644 inline eng/timing-policy.json
data $([Text.Encoding]::UTF8.GetByteCount($v2PolicyJson))
$v2PolicyJson

done
"@ -replace "`r`n", "`n"
    Invoke-FastImport $remote $initStream
    $initRevs = @(& $script:gitExe "--git-dir=$remote" rev-list --reverse refs/heads/main)
    $first = $initRevs[0].Trim()
    $second = $initRevs[1].Trim()
    $ci = @{
        id = 42; run_attempt = 1; head_sha = $second; event = 'push'; head_branch = 'main'
        path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $ciJobId = 100
    $ciJobs = @(@('Core and view models', 'Real filesystem persistence', 'Actual Windows desktop smoke (people)',
        'Actual Windows desktop smoke (workspace)', 'High-resolution Windows smoke (reading)',
        'High-resolution Windows smoke (context)', 'CI') | ForEach-Object {
        $ciJobId++
        @{ id = $ciJobId; name = $_; status = 'completed'; conclusion = 'success'; steps = @()
            started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:03:00Z' }
    })
    $global:BaselineFixture = @{ ci = $ci; ciJobs = $ciJobs; controller = $second; cohortRun = 99; status = 'in_progress'
        outcome = $null; jobs = @(); artifacts = @(); evidence = @{}; sourceRemote = $remote }
    if ($RichIdentityOnly -or $RichIdentitySourceOnly -or $RichNativeIdentityOnly) {
        $identityRevision = Add-MainFixtureRevision 'Complete rich identity public fixture' -PolicyVersion 'ci-timing-v4'
        Select-BaselineFixture $identityRevision 42 99
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $identityRevision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'identity-plan') `
            -RichScale -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v4
        for ($number = 1; $number -le 3; $number++) {
            New-CompleteBaselineSample $number $identityRevision 150 500 -TimingPolicyVersion ci-timing-v4 -SuccessfulCleanup
            foreach ($worker in @('prefix', 'tail')) {
                $name = "rich-cohort-$identityRevision-99-1-sample-$number-$worker"
                $directory = $global:BaselineFixture.evidence[$name]
                $unionDirectory = $global:BaselineFixture.evidence["rich-cohort-$identityRevision-99-1-sample-$number-union"]
                $unionReport = Get-Content (Join-Path $unionDirectory 'result.json') -Raw | ConvertFrom-Json
                foreach ($copy in @($directory, (Join-Path $unionDirectory "$($unionReport.runDirectory)\$worker"))) {
                    $report = Get-Content (Join-Path $copy 'result.json') -Raw | ConvertFrom-Json -AsHashtable
                    $report.configuration.display = $null; $report.configuration.native = $null
                    $report | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $copy 'result.json')
                    $report | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $copy "$($report.runDirectory)\result.json")
                }
            }
        }
        $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
        $identityWork = Join-Path $fixture 'identity-comparison'
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $identityRevision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory $identityWork -RichScale -Publish `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v4
        $identity = Get-Content (Join-Path $identityWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($identity.validation -ceq 'success' -and $identity.richScaleAcceptance -ceq 'complete' -and
            $identity.metrics.Count -eq 64 -and $identity.samples.Count -eq 3) `
            'Missing comparison identity must preserve the complete successful 64-family workload.'
        Assert ($identity.eligibility -ceq 'inconclusive' -and $identity.promotion -ceq 'retained' -and
            $identity.timingHealth -ceq 'inconclusive' -and !$identity.timingEvaluation.blocking -and
            !$identity.extraSamples.Count -and @($identity.samples | Where-Object { $null -ne $_.rich.seriesKey }).Count -eq 0) `
            'Complete v4 samples with null rich identity must remain nonblocking, comparison-inconclusive and unable to promote.'
        . "$root\eng\Release.ps1"
        $nonUiDirectory = $global:BaselineFixture.evidence["non-ui-cohort-$identityRevision-99-1-sample-1"]
        $unionDirectory = $global:BaselineFixture.evidence["rich-cohort-$identityRevision-99-1-sample-1-union"]
        Assert-ReleaseVerification -PerformanceDirectory $nonUiDirectory -UiScaleDirectory $unionDirectory `
            -Candidate $identityRevision -StartedAt ([DateTimeOffset]'2026-11-25T09:59:59Z') `
            -ExpectedPolicyVersion ci-timing-v4 -TimingHistoryRemote $remote -AllowLocalFixture
        $release = Get-Content (Join-Path $unionDirectory 'timing-comparison.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($release.validation -ceq 'success' -and $release.timingEvaluation.health -ceq 'inconclusive' -and
            $release.timingEvaluation.eligibility -ceq 'inconclusive' -and !$release.timingEvaluation.blocking -and
            !$release.timingEvaluation.validationBlocking -and $release.comparisonDiagnostics.Count -gt 0) `
            'Fresh release with unresolved rich identity must pass validation and report nonblocking inconclusive comparison, not an eligible new series.'
        . "$root\eng\LaneHealth.ps1"
        $history = Open-HealthHistory (Join-Path $fixture 'identity-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        $cached = $identity | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable -Depth 40 -DateKind String
        foreach ($sample in $cached.samples) { $sample.rich.seriesKey = 'f' * 64 }
        $cached.eligibility = 'eligible'; $cached.promotion = 'eligible-after-comparison'
        Set-TimingCanonicalComparison $cached $history
        Assert ($cached.eligibility -ceq 'inconclusive' -and $cached.promotion -ceq 'retained' -and
            !$cached.extraSamples.Count -and !$cached.timingEvaluation.blocking) `
            'Cached matching hashes or artifact eligibility flags must not bypass unresolved actual rich identity.'
        Assert-NonUiCohortRecord $cached (Get-NonUiCohortPath $cached)
        Assert (@($history.records | Where-Object { $_.recordType -ceq 'timing-reference' }).Count -eq 0) `
            'Unresolved comparison identity published a canonical reference.'
        $completeRevision = Add-MainFixtureRevision 'Independent complete identity candidate'
        Select-BaselineFixture $completeRevision 42 100
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $completeRevision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId 100 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'complete-plan') `
            -RichScale -PublishPlan -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v4
        for ($number = 1; $number -le 3; $number++) {
            New-CompleteBaselineSample $number $completeRevision 150 500 -TimingPolicyVersion ci-timing-v4 -SuccessfulCleanup
        }
        $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
        $completeWork = Join-Path $fixture 'complete-comparison'
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $completeRevision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId 100 -CohortRunAttempt 1 -WorkingDirectory $completeWork -RichScale -Publish `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v4
        $complete = Get-Content (Join-Path $completeWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 40
        Assert ($complete.validation -ceq 'success' -and $complete.eligibility -ceq 'eligible' -and
            $complete.promotion -ceq 'eligible-after-comparison' -and $complete.timingHealth -ceq 'unbaselined' -and
            $complete.metrics.Count -eq 64 -and !$complete.timingEvaluation.blocking -and
            @($complete.samples.rich.seriesKey | Select-Object -Unique).Count -eq 1) `
            'Complete actual display/DPI/native configuration lost eligible new-series bootstrap.'
        $priorKey = $complete.samples[0].rich.seriesKey
        $cases = @(
            @{ name = 'missing-display'; field = 'display'; change = { param($c) $c.Remove('display') } },
            @{ name = 'null-display'; field = 'display'; change = { param($c) $c.display = $null } },
            @{ name = 'partial-display'; field = 'display.Dpi'; change = { param($c) $c.display.state.Remove('Dpi') } },
            @{ name = 'malformed-display'; field = 'display'; change = { param($c) $c.display = '1920x1080' } },
            @{ name = 'string-dpi'; field = 'display.Dpi'; change = { param($c) $c.display.state.Dpi = '96' } },
            @{ name = 'zero-dpi'; field = 'display.Dpi'; change = { param($c) $c.display.state.Dpi = 0 } },
            @{ name = 'fractional-width'; field = 'display.Width'; change = { param($c) $c.display.state.Mode.Width = 1920.5 } },
            @{ name = 'string-display-schema'; field = 'display'; change = { param($c) $c.display.schemaVersion = '1' } },
            @{ name = 'missing-native'; field = 'native'; change = { param($c) $c.Remove('native') } },
            @{ name = 'null-native'; field = 'native'; change = { param($c) $c.native = $null } },
            @{ name = 'partial-native'; field = 'native.sourceId'; change = { param($c) $c.native.Remove('sourceId') } },
            @{ name = 'malformed-native'; field = 'native'; change = { param($c) $c.native = 'synthetic-native' } },
            @{ name = 'empty-native-version'; field = 'native.version'; change = { param($c) $c.native.version = '' } },
            @{ name = 'malformed-native-hash'; field = 'native.loadedSha256'; change = { param($c) $c.native.loadedSha256 = 'unresolved' } }
        )
        $nativeCases = @(
            @{ name = 'unknown-native'; field = 'native'; allSamples = $true
                change = { param($c) $c.native.version = 'unknown'; $c.native.sourceId = 'unknown' } },
            @{ name = 'mismatched-native-version'; field = 'native.version'; allSamples = $true
                change = { param($c) $c.native.version = 'synthetic-native-other' } },
            @{ name = 'mismatched-native-source'; field = 'native.sourceId'; allSamples = $true
                change = { param($c) $c.native.sourceId = 'synthetic-source-other' } },
            @{ name = 'mismatched-native-hash'; field = 'native.loadedSha256'; allSamples = $true
                change = { param($c) $c.native.loadedSha256 = 'F' * 64 } }
        )
        if ($RichNativeIdentityOnly) { $cases = $nativeCases } else { $cases += $nativeCases }
        if ($RichIdentitySourceOnly) { $cases = @() }
        $runId = 100
        foreach ($worker in @('prefix', 'tail')) {
            foreach ($case in $cases) {
                $runId++
                $revision = Add-MainFixtureRevision "$worker $($case.name) public fixture"
                $caseRemote = Join-Path $fixture "h-$runId.git"
                Copy-DirectoryFast $remote $caseRemote
                Select-BaselineFixture $revision 42 $runId
                & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
                    -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture "p-$runId") `
                    -RichScale -PublishPlan -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
                for ($number = 1; $number -le 3; $number++) {
                    New-CompleteBaselineSample $number $revision 150 500 -TimingPolicyVersion ci-timing-v4 -SuccessfulCleanup
                }
                $affectedSample = 1 + ($runId % 3)
                $affectedSamples = if ($case.ContainsKey('allSamples') -and $case.allSamples) { @(1, 2, 3) }
                    else { @($affectedSample) }
                foreach ($number in $affectedSamples) { Set-RichBaselineConfiguration $number $worker $case.change }
                $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
                $caseWork = Join-Path $fixture "s-$runId"
                $publish = $case.name -ceq 'null-native' -or $case.ContainsKey('allSamples')
                & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
                    -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory $caseWork -RichScale -Publish:$publish `
                    -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
                $record = Get-Content (Join-Path $caseWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 40
                Assert ($record.validation -ceq 'success' -and $record.metrics.Count -eq 64 -and
                    $record.reliability.success -eq 3 -and $record.richScaleAcceptance -ceq 'complete') `
                    'Unavailable comparison identity changed the original complete successful workload.'
                if ($RichNativeIdentityOnly) {
                    Write-Host ("PUBLIC NATIVE COMPARISON " + (@{ worker = $worker; case = $case.name
                        validation = $record.validation; eligibility = $record.eligibility; promotion = $record.promotion
                        health = $record.timingHealth; metrics = $record.metrics.Count
                        keys = @($record.samples.rich.seriesKey) } | ConvertTo-Json -Compress))
                }
                Assert ($record.validation -ceq 'success' -and $record.richScaleAcceptance -ceq 'complete' -and
                    $record.metrics.Count -eq 64 -and $record.eligibility -ceq 'inconclusive' -and
                    $record.timingHealth -ceq 'inconclusive' -and $record.promotion -ceq 'retained' -and
                    !$record.timingEvaluation.blocking -and !$record.timingEvaluation.validationBlocking -and
                    !$record.extraSamples.Count -and $null -eq $record.samples[$affectedSample - 1].rich.seriesKey -and
                    @($affectedSamples | Where-Object { $null -ne $record.samples[$_ - 1].rich.seriesKey }).Count -eq 0 -and
                    @($record.samples[$affectedSample - 1].diagnostics | Where-Object {
                        $_ -clike "*--ui-scale-$worker*$($case.field)*"
                    }).Count -gt 0) "Missing/malformed $worker $($case.name) did not retain intact workload and precise comparison uncertainty."
                $read = Open-HealthHistory (Join-Path $fixture "r-$runId.git") $caseRemote -AllowLocalFixture `
                    -RecordTypes (Get-LaneHealthRecordTypes)
                $prior = Get-TimingCanonicalReference $read $priorKey $revision
                Assert ($prior.revision -ceq $completeRevision -and
                    @($read.records | Where-Object { $_.recordType -ceq 'timing-reference' }).Count -eq 1 -and
                    @($read.records | Where-Object { $_.recordType -ceq 'performance-cohort' }).Count -eq $(if ($publish) { 3 } else { 2 }) -and
                    @($read.records | Where-Object { $_.recordType -ceq 'performance-cohort' -and
                        $_.revision -ceq $identityRevision -and $_.eligibility -ceq 'inconclusive' }).Count -eq 1) `
                    'Unresolved identity replaced the prior immutable reference or lost an original attempt.'
                if ($case.ContainsKey('allSamples')) {
                    $nonUiDirectory = $global:BaselineFixture.evidence["non-ui-cohort-$revision-$runId-1-sample-1"]
                    $unionDirectory = $global:BaselineFixture.evidence["rich-cohort-$revision-$runId-1-sample-1-union"]
                    Assert-ReleaseVerification -PerformanceDirectory $nonUiDirectory -UiScaleDirectory $unionDirectory `
                        -Candidate $revision -StartedAt ([DateTimeOffset]'2026-11-25T09:59:59Z') `
                        -ExpectedPolicyVersion ci-timing-v4 -TimingHistoryRemote $caseRemote -AllowLocalFixture
                    $release = Get-Content (Join-Path $unionDirectory 'timing-comparison.json') -Raw |
                        ConvertFrom-Json -AsHashtable -Depth 40
                    Assert ($release.validation -ceq 'success' -and $release.timingEvaluation.health -ceq 'inconclusive' -and
                        $release.timingEvaluation.eligibility -ceq 'inconclusive' -and !$release.timingEvaluation.blocking -and
                        !$release.timingEvaluation.validationBlocking -and !$release.timingEvaluation.additionalSamples.Count -and
                        $null -eq $release.samples[0].rich.seriesKey -and
                        @($release.comparisonDiagnostics | Where-Object { $_ -clike "*--ui-scale-$worker*$($case.field)*" }).Count -gt 0) `
                        'Native configuration inconsistent with validated actual binding became eligible or blocked intact release work.'
                }
            }
        }
        if ($RichNativeIdentityOnly) {
            Write-Host "PASS: $checks public rich native comparison identity checks."
            return
        }
        foreach ($policy in @('ci-timing-v2', 'ci-timing-v3')) {
            $runId++
            $revision = Add-MainFixtureRevision "$policy source compatibility fixture" -PolicyVersion $policy
            $caseRemote = Join-Path $fixture "h-$runId.git"
            Copy-DirectoryFast $remote $caseRemote
            Select-BaselineFixture $revision 42 $runId
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
                -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture "p-$runId") `
                -RichScale -PublishPlan -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
            for ($number = 1; $number -le 3; $number++) {
                New-CompleteBaselineSample $number $revision 150 500 -TimingPolicyVersion $policy
            }
            $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
            $caseWork = Join-Path $fixture "s-$runId"
            $refusal = $null
            try {
                & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
                    -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory $caseWork -RichScale -Publish `
                    -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
            } catch {
                $refusal = $_.Exception.Message
            }
            $legacy = Get-Content (Join-Path $caseWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 40
            Assert ($refusal -ceq 'Approved timing policy rejects this cohort; all original attempts remain recorded.' -and
                $legacy.validation -ceq 'rejected' -and $legacy.reliability.success -eq 3 -and
                $legacy.effectivePolicyVersion -ceq $policy -and
                $legacy.sourcePolicyVersion -ceq $policy -and !$legacy.sourcePolicyCompatible -and
                $legacy.eligibility -ceq 'rejected' -and $legacy.promotion -ceq 'retained' -and
                !$legacy.extraSamples.Count -and $legacy.timingEvaluation.validationBlocking -and
                @($legacy.samples | Where-Object { $_.validation -cne 'success' }).Count -eq 0 -and
                $legacy.samples[0].rich.prefix.profile.budgetMs -eq $(if ($policy -ceq 'ci-timing-v2') { 1000 } else { 1500 })) `
                'Current comparison identity validation changed an older source verdict or conferred newer policy approval.'
        }
        $runId++
        $revision = Add-MainFixtureRevision 'Distinct complete display and image identity' -PolicyVersion 'ci-timing-v4'
        $caseRemote = Join-Path $fixture "h-$runId.git"
        Copy-DirectoryFast $remote $caseRemote
        Select-BaselineFixture $revision 42 $runId
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture "p-$runId") `
            -RichScale -PublishPlan -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
        for ($number = 1; $number -le 3; $number++) {
            New-CompleteBaselineSample $number $revision 150 500 '20261117' -TimingPolicyVersion ci-timing-v4 -SuccessfulCleanup
            foreach ($worker in @('prefix', 'tail')) {
                Set-RichBaselineConfiguration $number $worker { param($c) $c.display.state.Mode.Frequency = 75 }
            }
        }
        $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
        $caseWork = Join-Path $fixture "s-$runId"
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $revision -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId $runId -CohortRunAttempt 1 -WorkingDirectory $caseWork -RichScale -Publish `
            -AllowLocalFixture -HistoryRemote $caseRemote -ApprovedPolicyVersion ci-timing-v4
        $distinct = Get-Content (Join-Path $caseWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 40
        Assert ($distinct.validation -ceq 'success' -and $distinct.eligibility -ceq 'eligible' -and
            $distinct.timingHealth -ceq 'unbaselined' -and $null -eq $distinct.reference -and
            $distinct.samples[0].rich.seriesKey -cne $priorKey) `
            'Distinct complete display/image configuration was normalized into the previous matching series.'
        $read = Open-HealthHistory (Join-Path $fixture "r-$runId.git") $caseRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert ((Get-TimingCanonicalReference $read $priorKey $revision).revision -ceq $completeRevision -and
            @($read.records | Where-Object { $_.recordType -ceq 'timing-reference' }).Count -eq 2) `
            'A complete new environment series overwrote the original incompatible reference.'
        Write-Host "PASS: $checks public rich comparison identity checks."
        return
    }
    $work = Join-Path $fixture 'plan'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $second -CiRunId 42 -CiRunAttempt 1 `
        -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory $work -RichScale -CheckHistory `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2 -BootstrapRevision $second
    $plan = Get-Content (Join-Path $work 'plan.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($plan.mode -ceq 'automatic-baseline' -and $plan.policyVersion -ceq 'ci-timing-v2' -and
        ($plan.samples -join ',') -ceq '1,2,3' -and $plan.bootstrapRevision -ceq $second -and
        $plan.mainRevision -ceq $second -and $null -eq $plan.historySnapshot -and $plan.collect) `
        'Trusted automatic plan did not retain explicit bootstrap, approved policy, actual main and exactly three executions.'
    if ($PlanOnly) { Write-Host "PASS: $checks automatic baseline plan checks."; return }
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $second -CiRunId 42 -CiRunAttempt 1 `
        -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'durable-plan') -RichScale `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2 -InitializeBootstrap -PublishPlan
    $bootstrap = (& git --git-dir=$remote show 'refs/heads/ci-health-data:timing-bootstrap/ci-timing-v2.json') -join "`n" |
        ConvertFrom-Json -AsHashtable
    Assert ($bootstrap.revision -ceq $second -and $bootstrap.policyVersion -ceq 'ci-timing-v2') `
        'Explicit first bootstrap was not durable before collection/promotion.'
    $third = Add-MainFixtureRevision 'Main advances during collection'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $second -CiRunId 42 -CiRunAttempt 1 `
        -CohortRunId 100 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'advanced-main-plan') -RichScale `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $advanced = Get-Content (Join-Path $fixture 'advanced-main-plan\plan.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($advanced.bootstrapRevision -ceq $second -and $advanced.mainRevision -ceq $third -and $advanced.collect) `
        'Advancing main moved the once-pinned bootstrap or starved the previously planned candidate.'
    $planHistory = Open-HealthHistory (Join-Path $fixture 'plan-validation-history.git') $remote -AllowLocalFixture `
        -RecordTypes (Get-NonUiCohortRecordTypes)
    Set-TimingMainContext $planHistory
    Rejects {
        $null = Get-TimingBootstrap $planHistory $third -PolicyVersion 'ci-timing-v2'
    } 'A new main tip replaced the durable bootstrap.'
    Rejects {
        Assert-TimingMainRevision $planHistory ('f' * 40)
    } 'Advertised CI provenance replaced actual main membership.'
    $emptyRemote = Join-Path $fixture 'empty.git'
    New-EmptyBareRepo $emptyRemote
    Rejects {
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $second -CiRunId 42 -CiRunAttempt 1 `
            -CohortRunId 103 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'missing-source') -RichScale `
            -AllowLocalFixture -HistoryRemote $emptyRemote -ApprovedPolicyVersion ci-timing-v2 -BootstrapRevision $second
    } 'A failed actual-main fetch became empty-history bootstrap success.'
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $second @(148, 150, 152)[$number - 1] @(495, 500, 505)[$number - 1]
    }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $requestedJobs = $global:BaselineFixture.jobs
    foreach ($number in @(4, 5)) {
        foreach ($worker in @('prefix', 'tail', 'union')) {
            $global:BaselineFixture.jobs += @{ id = 50000 + $number * 10 + [array]::IndexOf(@('prefix', 'tail', 'union'), $worker)
                name = "rich-sample-$number / Rich cohort $worker ($number)"
                status = 'completed'; conclusion = 'skipped'; runner_id = 0 }
        }
    }
    $conditionalWork = Join-Path $fixture 'unrequested-conditional-skips'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $second -CiRunId 42 -CiRunAttempt 1 `
        -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory $conditionalWork -RichScale `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $conditional = Get-Content (Join-Path $conditionalWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($conditional.samples.Count -eq 3 -and !$conditional.unexpectedExecutions -and
        $conditional.validation -ceq 'success' -and $conditional.eligibility -ceq 'eligible') `
        'Unrequested conditional fourth/fifth jobs were counted as attempted executions or required skips.'
    $global:BaselineFixture.jobs = $requestedJobs
    $candidateWork = Join-Path $fixture 'first-reference'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $second -CiRunId 42 -CiRunAttempt 1 `
        -CohortRunId 99 -CohortRunAttempt 1 -WorkingDirectory $candidateWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $candidate = Get-Content (Join-Path $candidateWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($candidate.validation -ceq 'success' -and $candidate.eligibility -ceq 'eligible' -and
        $candidate.timingHealth -ceq 'unbaselined' -and $null -eq $candidate.reference -and
        $candidate.samples.Count -eq 3 -and $candidate.samples[0].rich.prefix.notes.'normal-executable'.localDurability.samplesMs.Count -eq 21) `
        'First complete approved series did not bootstrap unbaselined with full raw evidence.'
    $referencePaths = @(& git --git-dir=$remote ls-tree -r --name-only refs/heads/ci-health-data |
        Where-Object { $_.StartsWith('timing-references/') })
    Assert ($referencePaths.Count -eq 1) 'An eligible complete first series did not publish an immutable canonical reference.'
    Assert ((Get-Content (Join-Path $candidateWork 'summary.md') -Raw).Contains('eligible reference event published') -and
        !(Get-Content (Join-Path $candidateWork 'summary.md') -Raw).Contains('Active-reference promotion: **disabled**')) `
        'Successful automatic promotion still reported observation-only disabled policy.'
    if ($GateSnapshotDirectory) {
        if (Test-Path -LiteralPath $GateSnapshotDirectory) { throw 'Fixture export must not overwrite an existing directory.' }
        if ($GatePolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4')) {
            $second = Add-MainFixtureRevision 'Approved native-profile v3 starts a separate comparison series' -PolicyVersion $GatePolicyVersion
            Select-BaselineFixture $second 42 98
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $second -CiRunId 42 -CiRunAttempt 1 `
                -CohortRunId 98 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'v3-plan') -RichScale -PublishPlan `
                -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion $GatePolicyVersion -InitializeBootstrap
            for ($number = 1; $number -le 3; $number++) {
                New-CompleteBaselineSample $number $second @(148, 150, 152)[$number - 1] @(495, 500, 505)[$number - 1] -TimingPolicyVersion $GatePolicyVersion
            }
            $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
            $v3Work = Join-Path $fixture 'v3-first-reference'
            try {
                & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $second -CiRunId 42 -CiRunAttempt 1 `
                    -CohortRunId 98 -CohortRunAttempt 1 -WorkingDirectory $v3Work -RichScale -Publish `
                    -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion $GatePolicyVersion
            } catch {
                if (Test-Path (Join-Path $v3Work 'record.json')) {
                    $failed = Get-Content (Join-Path $v3Work 'record.json') -Raw | ConvertFrom-Json -AsHashtable
                    foreach ($sample in $failed.samples) { Write-Output "Sample $($sample.number) $($sample.validation): $($sample.diagnostics -join '; ')" }
                }
                throw
            }
            $v3 = Get-Content (Join-Path $v3Work 'record.json') -Raw | ConvertFrom-Json -AsHashtable
            Assert ($v3.eligibility -ceq 'eligible' -and $v3.timingEvaluation.version -ceq $GatePolicyVersion -and
                $null -eq $v3.reference -and $v3.metrics.'profile-p95-ms'.median -eq 500 -and
                $v3.samples[0].rich.prefix.profile.budgetMs -eq 1500 -and
                $v3.samples[0].measurements.profile.budgetMs -eq 1000) `
                'Public v3 promotion mixed policies or weakened the non-UI profile limit.'
            if ($GatePolicyVersion -ceq 'ci-timing-v4') {
                Assert ($v3.extraSamples.Count -eq 0 -and $v3.samples[0].runnerReport.cleanup.outcome -ceq 'failure' -and
                    $v3.samples[0].runnerReport.cleanup.warning -and
                    $v3.samples[0].rich.prefix.report.cleanup.warning -and
                    $v3.samples[0].rich.tail.report.cleanup.warning -and
                    (Get-Content (Join-Path $v3Work 'summary.md') -Raw).Contains('housekeeping **FAILED**')) `
                    'A scoped cleanup warning lost failed housekeeping, requested replacement samples or prevented qualified eligibility.'
            }
        }
        $gateRevision = Add-MainFixtureRevision 'Serious relative fixture without an absolute violation'
        Select-BaselineFixture $gateRevision 45 102
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $gateRevision -CiRunId 45 -CiRunAttempt 1 `
            -CohortRunId 102 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'gate-plan') -RichScale -PublishPlan `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion $GatePolicyVersion
        for ($number = 1; $number -le 3; $number++) {
            New-CompleteBaselineSample $number $gateRevision @(200, 202, 204)[$number - 1] @(600, 602, 604)[$number - 1] -TimingPolicyVersion $GatePolicyVersion
        }
        $gateDecisionWork = Join-Path $fixture 'gate-decision'
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $gateRevision -CiRunId 45 -CiRunAttempt 1 `
            -CohortRunId 102 -CohortRunAttempt 1 -WorkingDirectory $gateDecisionWork -RichScale -PublishDecision `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion $GatePolicyVersion
        $gateDecision = Get-Content (Join-Path $gateDecisionWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($gateDecision.eligibility -ceq 'extend' -and $gateDecision.reference.revision -ceq $second -and
            ($gateDecision.extraSamples -join ',') -ceq '4,5') 'Serious fixture did not preserve a nonblocking three-run decision before bounded extension.'
        New-Item -ItemType Directory -Path $GateSnapshotDirectory -Force | Out-Null
        $runningRemote = Join-Path $GateSnapshotDirectory 'collecting.git'
        Copy-Item -LiteralPath $remote -Destination $runningRemote -Recurse
        foreach ($number in @(4, 5)) { New-CompleteBaselineSample $number $gateRevision 202 602 -TimingPolicyVersion $GatePolicyVersion }
        $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
        $gateWork = Join-Path $fixture 'gate-rejected'
        Rejects {
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $gateRevision -CiRunId 45 -CiRunAttempt 1 `
                -CohortRunId 102 -CohortRunAttempt 1 -WorkingDirectory $gateWork -RichScale -Publish `
                -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion $GatePolicyVersion
        } 'Five stable practically significant separated values did not block.'
        $gateRecord = Get-Content (Join-Path $gateWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($gateRecord.samples.Count -eq 5 -and $gateRecord.validation -ceq 'success' -and
            $gateRecord.eligibility -ceq 'rejected' -and $gateRecord.timingHealth -ceq 'red' -and
            $gateRecord.timingEvaluation.metrics.executionSeconds.seriousRegression -and
            $gateRecord.timingEvaluation.metrics.'profile-p95-ms'.seriousRegression -and
            $gateRecord.reference.revision -ceq $second -and $gateRecord.extraSamples.Count -eq 0) `
            'Serious five-run fixture changed strict acceptance, lost practical evidence or promoted the rejected candidate.'
        $after = @(& git --git-dir=$remote ls-tree -r --name-only refs/heads/ci-health-data |
            Where-Object { $_.StartsWith('timing-references/') })
        Assert ($after.Count -eq $(if ($GatePolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4')) { 2 } else { 1 })) 'Serious relative rejection replaced the prior eligible reference.'
        $rejectedRemote = Join-Path $GateSnapshotDirectory 'rejected.git'
        Copy-Item -LiteralPath $remote -Destination $rejectedRemote -Recurse
        $eventRemote = Join-Path $GateSnapshotDirectory 'events.git'
        Copy-Item -LiteralPath $remote -Destination $eventRemote -Recurse
        Rejects {
            & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 102 -RunAttempt 1 `
                -WorkingDirectory (Join-Path $fixture 'event-unavailable-plan') `
                -HistoryRemote $eventRemote -AllowLocalFixture -ApprovedPolicyVersion $GatePolicyVersion
        } 'Unavailable plan fabricated qualified collection evidence instead of retaining an ineligible event.'
        $samplePaths = @()
        $exportRoots = @{}
        for ($number = 1; $number -le 5; $number++) {
            $path = Join-Path $GateSnapshotDirectory "sample-$number"
            Copy-Item -LiteralPath (Join-Path $fixture "evidence-$gateRevision-102-$number") -Destination $path -Recurse
            $samplePaths += $path
            foreach ($subject in Get-ChildItem -LiteralPath $path -Filter cleanup-proof.json -File -Recurse) {
                $workerRoot = Split-Path (Split-Path $subject.FullName -Parent) -Parent
                $exportRoots[(Get-FileHash -LiteralPath $subject.FullName).Hash] = Join-Path $workerRoot 'fixture-trust-root.json'
            }
        }
        $exportSource = Join-Path $GateSnapshotDirectory 'source.git'
        Copy-Item -LiteralPath $global:BaselineFixture.sourceRemote -Destination $exportSource -Recurse
        $trustDirectory = Join-Path $GateSnapshotDirectory 'trust'
        New-Item -ItemType Directory -Path $trustDirectory -Force | Out-Null
        foreach ($hash in $cleanupRoots.Keys) {
            $trustPath = Join-Path $trustDirectory "$hash.json"
            Copy-Item -LiteralPath $cleanupRoots[$hash] -Destination $trustPath
            $exportRoots[$hash] = $trustPath
        }
        @{
            schemaVersion = 1; kind = 'isolated-non-production-public-contract-fixture'; hostedMeasurement = $false
            sourceA = $second; sourceB = $gateRevision; policyVersion = $GatePolicyVersion
            priorCohortId = "$second-$(if ($GatePolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4')) { '98' } else { '99' })-1"; currentCohortId = "$gateRevision-102-1"
            seriesKey = $gateRecord.samples[0].rich.seriesKey
            runningHistoryRemote = $runningRemote; rejectedHistoryRemote = $rejectedRemote
            eventHistoryRemote = $eventRemote; sampleDirectories = $samplePaths
            sourceRemote = $exportSource; cleanupContexts = $cleanupContexts; cleanupRoots = $exportRoots
        } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $GateSnapshotDirectory 'metadata.json')
        Copy-Item -LiteralPath (Join-Path $gateDecisionWork 'record.json') -Destination (Join-Path $GateSnapshotDirectory 'decision.json')
        Copy-Item -LiteralPath (Join-Path $gateWork 'record.json') -Destination (Join-Path $GateSnapshotDirectory 'rejected.json')
        if ($GatePolicyVersion -ceq 'ci-timing-v4') {
            & "$PSScriptRoot\CleanupHistory.Tests.ps1" -TimingFixtureMetadata (Join-Path $GateSnapshotDirectory 'metadata.json')
        }
        Write-Host "PASS: public eligible-three/running-extension/serious-five snapshots: $GateSnapshotDirectory"
        $global:LASTEXITCODE = 0
        return
    }
    if ($SmokeOnly) {
        Write-Host "PASS: $checks public automatic baseline smoke checks."
        $global:LASTEXITCODE = 0
        return
    }
    $ci.id = 43; $ci.head_sha = $third
    $global:BaselineFixture.cohortRun = 100; $global:BaselineFixture.controller = $third
    $global:BaselineFixture.jobs = @(); $global:BaselineFixture.artifacts = @()
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $third -CiRunId 43 -CiRunAttempt 1 `
        -CohortRunId 100 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'next-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $third @(149, 150, 151)[$number - 1] @(496, 500, 504)[$number - 1]
    }
    $nextWork = Join-Path $fixture 'next-reference'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $third -CiRunId 43 -CiRunAttempt 1 `
        -CohortRunId 100 -CohortRunAttempt 1 -WorkingDirectory $nextWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $next = Get-Content (Join-Path $nextWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($next.eligibility -ceq 'eligible' -and $next.reference.revision -ceq $second -and
        $next.extraSamples.Count -eq 0 -and $next.reference.medianSeconds -eq 150 -and $next.reference.deltaSeconds -eq 0) `
        'New application revision required identical code, self-baselined or failed automatic compatible three-run promotion.'
    $fourth = Add-MainFixtureRevision 'Otherwise complete warning candidate'
    Select-BaselineFixture $fourth 44 101
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $fourth -CiRunId 44 -CiRunAttempt 1 `
        -CohortRunId 101 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'extension-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $fourth @(151, 151.5, 153)[$number - 1] @(501, 502, 503)[$number - 1]
    }
    $decisionWork = Join-Path $fixture 'extension-decision'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $fourth -CiRunId 44 -CiRunAttempt 1 `
        -CohortRunId 101 -CohortRunAttempt 1 -WorkingDirectory $decisionWork -RichScale -PublishDecision `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $decision = Get-Content (Join-Path $decisionWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($decision.eligibility -ceq 'extend' -and ($decision.extraSamples -join ',') -ceq '4,5' -and
        $decision.reference.revision -ceq $third) 'Otherwise complete warning did not preserve comparison before exactly two additional executions.'
    foreach ($number in @(4, 5)) { New-CompleteBaselineSample $number $fourth 152 502 }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $fiveWork = Join-Path $fixture 'extended-reference'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $fourth -CiRunId 44 -CiRunAttempt 1 `
        -CohortRunId 101 -CohortRunAttempt 1 -WorkingDirectory $fiveWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $five = Get-Content (Join-Path $fiveWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($five.samples.Count -eq 5 -and $five.eligibility -ceq 'eligible' -and $five.timingHealth -ceq 'yellow' -and
        $five.extraSamples.Count -eq 0 -and $five.historySnapshot -ceq $decision.historySnapshot -and
        $five.reference.revision -ceq $third -and $five.metrics.executionSeconds.median -eq 152) `
        'Stable five-run warning lost its pinned comparison, median, warning history or automatic eligible promotion.'
    $availableArtifacts = $global:BaselineFixture.artifacts
    $global:BaselineFixture.artifacts = @($availableArtifacts | Where-Object {
        $_.name -cne "rich-cohort-$fourth-101-1-sample-5-tail"
    })
    $missingWork = Join-Path $fixture 'missing-extended-tail'
    Rejects {
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $fourth -CiRunId 44 -CiRunAttempt 1 `
            -CohortRunId 101 -CohortRunAttempt 1 -WorkingDirectory $missingWork -RichScale `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    } 'Missing extended evidence became successful acceptance.'
    Assert (Test-Path (Join-Path $missingWork 'record.json')) `
        'Missing extended evidence aborted comparison instead of preserving all attempts and the pinned predecessor.'
    $missing = Get-Content (Join-Path $missingWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($missing.samples.Count -eq 5 -and $missing.reliability.success -eq 4 -and
        $missing.eligibility -ceq 'rejected' -and $missing.reference.revision -ceq $third -and
        $missing.extraSamples.Count -eq 0 -and $missing.samples[4].rich.tail.evidence.state -ceq 'missing') `
        'A missing fifth tail was removed, replaced, promoted or lost its initial pinned comparison.'
    $global:BaselineFixture.artifacts = @()
    $expiredWork = Join-Path $fixture 'unavailable-extended-evidence'
    Rejects {
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $fourth -CiRunId 44 -CiRunAttempt 1 `
            -CohortRunId 101 -CohortRunAttempt 1 -WorkingDirectory $expiredWork -RichScale `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    } 'Unavailable raw evidence became fresh complete acceptance.'
    Assert (Test-Path (Join-Path $expiredWork 'record.json')) `
        'Unavailable comparison keys erased the observed cohort instead of retaining its pinned metadata and all five outcomes.'
    $global:BaselineFixture.artifacts = $availableArtifacts
    $olderRevision = Add-MainFixtureRevision 'Older eligible cohort awaiting publication'
    Select-BaselineFixture $olderRevision 45 102
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $olderRevision -CiRunId 45 -CiRunAttempt 1 `
        -CohortRunId 102 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'older-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $olderRevision @(151.8, 152, 152.2)[$number - 1] @(501.8, 502, 502.2)[$number - 1]
    }
    $olderContext = $global:BaselineFixture | ConvertTo-Json -Depth 15 | ConvertFrom-Json -AsHashtable
    $newerRevision = Add-MainFixtureRevision 'Newer eligible main cohort published first'
    Select-BaselineFixture $newerRevision 46 103
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $newerRevision -CiRunId 46 -CiRunAttempt 1 `
        -CohortRunId 103 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'newer-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $newerRevision @(151.8, 152, 152.2)[$number - 1] @(501.8, 502, 502.2)[$number - 1]
    }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $newerWork = Join-Path $fixture 'newer-published'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $newerRevision -CiRunId 46 -CiRunAttempt 1 `
        -CohortRunId 103 -CohortRunAttempt 1 -WorkingDirectory $newerWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $newer = Get-Content (Join-Path $newerWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    $global:BaselineFixture = $olderContext
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $olderWork = Join-Path $fixture 'older-published-late'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $olderRevision -CiRunId 45 -CiRunAttempt 1 `
        -CohortRunId 102 -CohortRunAttempt 1 -WorkingDirectory $olderWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $older = Get-Content (Join-Path $olderWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($older.eligibility -ceq 'eligible' -and $older.reference.revision -ceq $fourth -and
        (Get-Content (Join-Path $olderWork 'summary.md') -Raw).Contains('older or already eligible main revision')) `
        'Out-of-order eligible completion compared against a future candidate or overwrote a newer pointer.'
    . "$root\eng\NonUiCohort.ps1"
    . "$root\eng\TimingPolicy.ps1"
    . "$root\eng\LaneHealth.ps1"
    $orderedHistory = Open-HealthHistory (Join-Path $fixture 'ordered-reader.git') $remote -AllowLocalFixture `
        -RecordTypes (Get-LaneHealthRecordTypes)
    $currentReference = Get-TimingCanonicalReference $orderedHistory $newer.samples[0].rich.seriesKey
    $selfPredecessor = Get-TimingCanonicalReference $orderedHistory $newer.samples[0].rich.seriesKey $newerRevision
    Assert ($currentReference.revision -ceq $newerRevision -and $selfPredecessor.revision -ceq $fourth -and
        @($orderedHistory.records | Where-Object { $_.recordType -ceq 'performance-cohort' -and $_.revision -ceq $olderRevision }).Count -eq 1) `
        'Public reference reader lost the main-order pointer, non-self predecessor or immutable older comparison.'
    $conflictRevision = Add-MainFixtureRevision 'Concurrent immutable attempt publication'
    Select-BaselineFixture $conflictRevision 47 104
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $conflictRevision -CiRunId 47 -CiRunAttempt 1 `
        -CohortRunId 104 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'conflict-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) { New-CompleteBaselineSample $number $conflictRevision 152 502 }
    $beforeConflict = (& git --git-dir=$remote rev-parse refs/heads/ci-health-data).Trim()
    $global:BaselineFixture.downloadHook = {
        $outer = $global:BaselineFixture
        $peer = @{} + $outer
        $peer.ci = @{} + $outer.ci; $peer.ci.id = 88
        $global:BaselineFixture = $peer
        try {
            & "$root\eng\Invoke-LaneHealth.ps1" -RunId 88 -RunAttempt 1 -WorkingDirectory (Join-Path $fixture 'concurrent-lane') `
                -HistoryRemote $remote -AllowLocalFixture -Publish
        } finally { $global:BaselineFixture = $outer }
    }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $conflictWork = Join-Path $fixture 'conflict-published'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $conflictRevision -CiRunId 47 -CiRunAttempt 1 `
        -CohortRunId 104 -CohortRunAttempt 1 -WorkingDirectory $conflictWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $conflict = Get-Content (Join-Path $conflictWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    $conflictHistory = Open-HealthHistory (Join-Path $fixture 'mixed-canonical-reader.git') $remote -AllowLocalFixture `
        -RecordTypes (Get-LaneHealthRecordTypes)
    Assert ($conflict.historySnapshot -ceq $beforeConflict -and $conflict.reference.revision -ceq $newerRevision -and
        @($conflictHistory.records | Where-Object { $_.recordType -ceq 'lane-health' -and $_.runId -ceq '88' }).Count -eq 9 -and
        @($conflictHistory.records | Where-Object { $_.recordType -ceq 'performance-cohort' -and $_.revision -ceq $conflictRevision }).Count -eq 1) `
        'Real nonforce conflict reconciliation discarded a simultaneous namespace or recalculated the pinned comparison.'
    $changedRevision = Add-MainFixtureRevision 'New environment series establishes automatically'
    Select-BaselineFixture $changedRevision 48 105
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $changedRevision -CiRunId 48 -CiRunAttempt 1 `
        -CohortRunId 105 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'changed-series-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $changedRevision @(148, 150, 152)[$number - 1] @(495, 500, 505)[$number - 1] '20261117'
    }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $changedWork = Join-Path $fixture 'changed-series'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $changedRevision -CiRunId 48 -CiRunAttempt 1 `
        -CohortRunId 105 -CohortRunAttempt 1 -WorkingDirectory $changedWork -RichScale -Publish `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $changed = Get-Content (Join-Path $changedWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($changed.eligibility -ceq 'eligible' -and $changed.timingHealth -ceq 'unbaselined' -and
        $null -eq $changed.reference -and $changed.samples[0].rich.seriesKey -cne $conflict.samples[0].rich.seriesKey) `
        'Changed environment required manual upkeep or compared incompatible series.'
    $failureRevision = Add-MainFixtureRevision 'Individual failures retain the prior reference'
    Select-BaselineFixture $failureRevision 49 106
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $failureRevision -CiRunId 49 -CiRunAttempt 1 `
        -CohortRunId 106 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'failure-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) {
        New-CompleteBaselineSample $number $failureRevision @(149, 150, 151)[$number - 1] @(496, 500, 504)[$number - 1] '20261117'
    }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $configurationPath = Join-Path $global:BaselineFixture.evidence["non-ui-cohort-$failureRevision-106-1-sample-1"] 'result.json'
    $completeConfiguration = Get-Content $configurationPath -Raw
    $unresolvedConfiguration = $completeConfiguration | ConvertFrom-Json -AsHashtable
    $unresolvedConfiguration.configuration.Remove('sdk')
    $unresolvedConfiguration | ConvertTo-Json -Depth 15 | Set-Content $configurationPath
    $configurationRun = $unresolvedConfiguration.runDirectory
    Copy-Item -LiteralPath $configurationPath -Destination (Join-Path (Split-Path $configurationPath -Parent) "$configurationRun\result.json")
    $unknownConfigurationWork = Join-Path $fixture 'unknown-runtime-configuration'
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $failureRevision -CiRunId 49 -CiRunAttempt 1 `
        -CohortRunId 106 -CohortRunAttempt 1 -WorkingDirectory $unknownConfigurationWork -RichScale `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    $unknownConfiguration = Get-Content (Join-Path $unknownConfigurationWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($unknownConfiguration.validation -ceq 'success' -and $unknownConfiguration.eligibility -ceq 'inconclusive' -and
        !$unknownConfiguration.timingEvaluation.blocking -and $unknownConfiguration.extraSamples.Count -eq 0) `
        'Unknown runtime configuration either fabricated eligible comparison/promotion or blocked complete strict product validation.'
    $completeConfiguration | Set-Content $configurationPath
    Copy-Item -LiteralPath $configurationPath -Destination (Join-Path (Split-Path $configurationPath -Parent) "$configurationRun\result.json")
    $failedJob = @($global:BaselineFixture.jobs | Where-Object { $_.name -ceq 'Non-UI cohort sample (2)' })[0]
    foreach ($outcome in @('failure', 'cancelled', 'skipped', 'timed_out')) {
        $failedJob.conclusion = $outcome
        $failureWork = Join-Path $fixture "individual-$outcome"
        Rejects {
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $failureRevision -CiRunId 49 -CiRunAttempt 1 `
                -CohortRunId 106 -CohortRunAttempt 1 -WorkingDirectory $failureWork -RichScale `
                -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        } "An individual $outcome became current acceptance."
        $failed = Get-Content (Join-Path $failureWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($failed.samples.Count -eq 3 -and $failed.reliability.success -eq 2 -and
            $failed.samples[1].jobOutcome -ceq $outcome -and $failed.eligibility -ceq 'rejected' -and
            $failed.extraSamples.Count -eq 0 -and $failed.reference.revision -ceq $changedRevision) `
            "Original $outcome was dropped, replaced, promoted or lost its prior reference."
    }
    $failedJob.conclusion = 'success'
    $profileReport = Get-Content (Join-Path $global:BaselineFixture.evidence["non-ui-cohort-$failureRevision-106-1-sample-1"] 'result.json') -Raw |
        ConvertFrom-Json -AsHashtable
    $profileLog = Join-Path $global:BaselineFixture.evidence["non-ui-cohort-$failureRevision-106-1-sample-1"] "$($profileReport.runDirectory)\scale-measurements.log"
    $validProfileLog = Get-Content $profileLog -Raw
    foreach ($defect in @('hard', 'malformed-p95')) {
        $lines = @($validProfileLog -split "\r?\n" | Where-Object { $_ -and !$_.StartsWith('SCALE ORDINARY-PROFILE ') })
        $profileLine = @($validProfileLog -split "\r?\n" | Where-Object { $_.StartsWith('SCALE ORDINARY-PROFILE ') })[0]
        $rawProfile = $profileLine.Substring('SCALE ORDINARY-PROFILE '.Length) | ConvertFrom-Json -AsHashtable
        if ($defect -ceq 'hard') { $rawProfile.samplesMs = @(1000.1) * 21; $rawProfile.p95Ms = 1000.1 }
        else { $rawProfile.p95Ms = 999 }
        $lines += 'SCALE ORDINARY-PROFILE ' + ($rawProfile | ConvertTo-Json -Depth 10 -Compress)
        $lines | Set-Content $profileLog
        $defectWork = Join-Path $fixture $defect
        Rejects {
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $failureRevision -CiRunId 49 -CiRunAttempt 1 `
                -CohortRunId 106 -CohortRunAttempt 1 -WorkingDirectory $defectWork -RichScale `
                -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        } 'An individual hard outcome or malformed raw percentile became accepting evidence.'
        $defective = Get-Content (Join-Path $defectWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($defective.eligibility -ceq 'rejected' -and $defective.reliability.success -eq 2 -and
            $defective.extraSamples.Count -eq 0 -and $defective.samples.Count -eq 3) `
            'A hard/malformed attempt was averaged away or replaced by extra samples.'
        if ($defect -ceq 'hard') {
            Assert ($defective.metrics.'profile-p95-ms'.median -eq 504 -and
                $defective.timingEvaluation.metrics.'profile-p95-ms'.health -ceq 'red') `
                'A passing cohort median concealed the original individual hard violation.'
        }
    }
    $validProfileLog | Set-Content $profileLog
    $hookPath = Join-Path $remote 'hooks\pre-receive'
    $beforeRefusal = (& git --git-dir=$remote rev-parse refs/heads/ci-health-data).Trim()
    "#!/bin/sh`nexit 1" | Set-Content -LiteralPath $hookPath -Encoding utf8NoBOM
    $refusedWork = Join-Path $fixture 'write-refused'
    try {
        Rejects {
            & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $failureRevision -CiRunId 49 -CiRunAttempt 1 `
                -CohortRunId 106 -CohortRunAttempt 1 -WorkingDirectory $refusedWork -RichScale -Publish `
                -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        } 'Rejected Git publication was reported as durable promotion.'
        Assert ((Get-Content (Join-Path $refusedWork 'summary.md') -Raw).Contains('History publication: FAILED') -and
            (& git --git-dir=$remote rev-parse refs/heads/ci-health-data).Trim() -ceq $beforeRefusal) `
            'A failed nonforce write hid its error or changed the prior canonical state.'
    } finally { Remove-Item -LiteralPath $hookPath -Force }
    $unavailableWork = Join-Path $fixture 'missing-plan-observer'
    Rejects {
        & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 106 -RunAttempt 1 -WorkingDirectory $unavailableWork `
            -HistoryRemote $remote -AllowLocalFixture -ApprovedPolicyVersion ci-timing-v2
    } 'Missing plan inferred trusted candidate qualification.'
    $unavailable = (& git --git-dir=$remote show 'refs/heads/ci-health-data:observations/cohorts/106/1.json') -join "`n" |
        ConvertFrom-Json -AsHashtable
    Assert (!$unavailable.baselineEligible -and !$unavailable.comparisonInputEligible -and
        $null -eq $unavailable.revision -and $unavailable.jobs.Count -eq 12 -and
        $unavailable.collectionOutcome -ceq 'success') `
        'Unavailable plan lost original jobs/outcome, invented candidate identity or became a comparison input.'
    foreach ($case in @(
        @{ name = 'persistent-variance'; ci = 50; run = 107; image = '20261117'; durations = @(100, 150, 200); extra = 150; reference = $changedRevision },
        @{ name = 'bootstrap-low-headroom'; ci = 51; run = 108; image = '20261118'; durations = @(600, 630, 640); extra = 635; reference = $null }
    )) {
        $inconclusiveRevision = Add-MainFixtureRevision $case.name
        Select-BaselineFixture $inconclusiveRevision $case.ci $case.run
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $inconclusiveRevision -CiRunId $case.ci -CiRunAttempt 1 `
            -CohortRunId $case.run -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture "$($case.name)-plan") -RichScale -PublishPlan `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        for ($number = 1; $number -le 3; $number++) {
            New-CompleteBaselineSample $number $inconclusiveRevision $case.durations[$number - 1] @(495, 500, 505)[$number - 1] $case.image
        }
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $inconclusiveRevision -CiRunId $case.ci -CiRunAttempt 1 `
            -CohortRunId $case.run -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture "$($case.name)-decision") -RichScale -PublishDecision `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        foreach ($number in @(4, 5)) { New-CompleteBaselineSample $number $inconclusiveRevision $case.extra 500 $case.image }
        $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
        $inconclusiveWork = Join-Path $fixture $case.name
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $inconclusiveRevision -CiRunId $case.ci -CiRunAttempt 1 `
            -CohortRunId $case.run -CohortRunAttempt 1 -WorkingDirectory $inconclusiveWork -RichScale -Publish `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
        $inconclusive = Get-Content (Join-Path $inconclusiveWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($inconclusive.validation -ceq 'success' -and $inconclusive.samples.Count -eq 5 -and
            $inconclusive.eligibility -ceq 'inconclusive' -and $inconclusive.extraSamples.Count -eq 0 -and
            $(if ($case.reference) { $inconclusive.reference.revision -ceq $case.reference } else { $null -eq $inconclusive.reference })) `
            'Terminal five-execution uncertainty manufactured a reference or requested further repetitions.'
    }
    Select-BaselineFixture $first 52 109
    & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $first -CiRunId 52 -CiRunAttempt 1 `
        -CohortRunId 109 -CohortRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'legacy-source-plan') -RichScale -PublishPlan `
        -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    for ($number = 1; $number -le 3; $number++) { New-CompleteBaselineSample $number $first 150 500 }
    $global:BaselineFixture.status = 'completed'; $global:BaselineFixture.outcome = 'success'
    $legacyWork = Join-Path $fixture 'legacy-source-active-artifacts'
    Rejects {
        & "$root\eng\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $first -CiRunId 52 -CiRunAttempt 1 `
            -CohortRunId 109 -CohortRunAttempt 1 -WorkingDirectory $legacyWork -RichScale -Publish `
            -AllowLocalFixture -HistoryRemote $remote -ApprovedPolicyVersion ci-timing-v2
    } 'Artifact-declared active policy rewrote an original unactivated source as canonical evidence.'
    $legacySource = Get-Content (Join-Path $legacyWork 'record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($legacySource.sourcePolicyVersion -ceq 'rich-scale-original-v1' -and !$legacySource.sourcePolicyCompatible -and
        $legacySource.eligibility -ceq 'rejected' -and $legacySource.samples.Count -eq 3 -and $legacySource.extraSamples.Count -eq 0) `
        'Mixed-source qualification accepted artifact approval or lost original legacy source policy.'
    $badRemote = Join-Path $fixture 'malformed-history.git'
    Copy-DirectoryFast $remote $badRemote
    $badRelPath = "rich-scale-cohorts/$changedRevision/105/1.json"
    $bad = ((& $script:gitExe "--git-dir=$badRemote" show "refs/heads/ci-health-data:$badRelPath") -join "`n") | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
    $bad.timingEvaluation.metrics.executionSeconds.median = 999
    Set-BareBranchFiles $badRemote 'ci-health-data' @{ $badRelPath = ($bad | ConvertTo-Json -Depth 30) + "`n" } 'Malformed stored comparison fixture'
    $malformedReason = $null
    try {
        $null = Open-HealthHistory (Join-Path $fixture 'bad-reader.git') $badRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
    } catch { $malformedReason = $_.Exception.Message }
    Assert ($malformedReason -like 'Stored timing health/eligibility does not reproduce*') `
        'Stored grade inputs were not rejected for the actual immutable-comparison mismatch.'
    Write-Host "PASS: $checks public automatic baseline checks."
    $global:LASTEXITCODE = 0
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    Remove-Variable BaselineFixture -Scope Global -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
