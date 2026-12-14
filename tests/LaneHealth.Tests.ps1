param([switch]$ScopedPolicyOnly, [switch]$NativeIdentityOnly, [switch]$LegacyNativeOnly, [string]$TimingFixtureMetadata,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3')][string]$ScopedPolicyVersion = 'ci-timing-v2')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.test-workspaces\lh-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$remote = Join-Path $fixture 'history.git'
$emptyRemote = Join-Path $fixture 'empty-history.git'
$evidence = Join-Path $fixture 'evidence'
$gitTemplate = Join-Path $fixture 'git-template'
New-Item -ItemType Directory -Path $evidence, (Join-Path $gitTemplate 'hooks') -Force | Out-Null
$previousGitTemplateDir = $env:GIT_TEMPLATE_DIR
$previousGitNoSystem = $env:GIT_CONFIG_NOSYSTEM
$previousGitGlobal = $env:GIT_CONFIG_GLOBAL
$env:GIT_TEMPLATE_DIR = $gitTemplate
$env:GIT_CONFIG_NOSYSTEM = '1'
$env:GIT_CONFIG_GLOBAL = 'NUL'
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
function Add-HealthRecordsFast([string]$GitDir, [object[]]$Records, [string]$Message = 'Record fixture health observations') {
    $types = Get-LaneHealthRecordTypes
    $files = @{}
    foreach ($record in $Records) {
        $path = Get-HealthRecordPath $record $types
        $files[$path] = ($record | ConvertTo-Json -Depth 30) + "`n"
    }
    Set-BareBranchFiles $GitDir 'ci-health-data' $files $Message
}
New-EmptyBareRepo $remote
New-EmptyBareRepo $emptyRemote
$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected $Reason
}
$run = @{
    id = 51; run_attempt = 1; head_sha = 'a' * 40; event = 'push'; head_branch = 'main'
    path = '.github/workflows/ci.yml'; status = 'completed'
    head_repository = @{ full_name = 'geevensingh/org-explorer' }
}
$jobs = @(
    @{ id = 101; name = 'Core and view models'; status = 'completed'; conclusion = 'success'
        started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:02:05Z'
        steps = @(@{ name = 'Setup .NET'; conclusion = 'success'; started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:00:05Z' }) }
)
$artifacts = @(@{
    id = 201; name = 'core-attempt-1'; expired = $false; expires_at = '2099-01-01T00:00:00Z'
    digest = 'sha256:' + ('b' * 64); workflow_run = @{ id = 51; head_sha = $run.head_sha }
})
$global:LaneHealthFixture = @{ run = $run; jobs = $jobs; artifacts = $artifacts; evidence = $evidence }
$cleanupMetadata = if ($TimingFixtureMetadata) { Get-Content $TimingFixtureMetadata -Raw | ConvertFrom-Json -AsHashtable -Depth 40 } else { $null }
if ($cleanupMetadata -and $cleanupMetadata.policyVersion -ceq 'ci-timing-v4') {
    . "$PSScriptRoot\CleanupEvidenceFixture.ps1"
    function Start-Process {
        param([string]$FilePath, [object[]]$ArgumentList, [switch]$PassThru, [switch]$NoNewWindow,
            [string]$RedirectStandardOutput, [string]$RedirectStandardError)
        Start-CleanupFixtureProcess $FilePath $ArgumentList $cleanupMetadata.cleanupRoots -PassThru:$PassThru `
            -NoNewWindow:$NoNewWindow -RedirectStandardOutput $RedirectStandardOutput -RedirectStandardError $RedirectStandardError
    }
}
function gh {
    $arguments = @($args)
    $global:LASTEXITCODE = 0
    if ($arguments[0] -ceq 'run' -and $arguments[1] -ceq 'download') {
        $destination = $arguments[[Array]::IndexOf($arguments, '--dir') + 1]
        $name = $arguments[[Array]::IndexOf($arguments, '--name') + 1]
        Copy-DirectoryFast (Join-Path $global:LaneHealthFixture.evidence $name) $destination
        return
    }
    if ($arguments[0] -cne 'api') { throw 'Unexpected external operation.' }
    if ($cleanupMetadata -and $cleanupMetadata.policyVersion -ceq 'ci-timing-v4') {
        $endpoint = $arguments[1]
        if ($endpoint -match '/git/(trees|blobs)/') {
            Invoke-CleanupFixtureApi $endpoint $cleanupMetadata.sourceRemote $cleanupMetadata.cleanupContexts | ConvertTo-Json -Depth 40
            return
        }
        if ($endpoint -match '/actions/runs/(?<run>[0-9]+)/attempts/(?<attempt>[0-9]+)$') {
            $key = "$($Matches.run)-$($Matches.attempt)"
            if ($cleanupMetadata.cleanupContexts.ContainsKey($key)) {
                $context = $cleanupMetadata.cleanupContexts[$key]
                if ($Matches.run -eq [string]$global:LaneHealthFixture.run.id) {
                    $context = @{} + $global:LaneHealthFixture.run
                    $context.referenced_workflows = $cleanupMetadata.cleanupContexts[$key].referenced_workflows
                }
                $context | ConvertTo-Json -Depth 40
                return
            }
        }
    }
    switch -Regex ($arguments[1]) {
        '/git/trees/[0-9a-f]{40}\?recursive=1$' {
            if ($global:LaneHealthFixture.ContainsKey('sourceUnavailable') -and $global:LaneHealthFixture.sourceUnavailable) {
                $global:LASTEXITCODE = 1; return
            }
            $tree = @{ truncated = $false; tree = @() }
            if ($global:LaneHealthFixture.ContainsKey('activePolicy') -and $global:LaneHealthFixture.activePolicy) {
                $tree.tree = @(@{ path = 'eng/timing-policy.json'; type = 'blob'; sha = 'c' * 40 })
            }
            if ($global:LaneHealthFixture.ContainsKey('highResolutionPolicy')) {
                $tree.tree += @{ path = 'eng/high-resolution-timing-policy.json'; type = 'blob'; sha = 'e' * 40 }
            }
            if ($global:LaneHealthFixture.ContainsKey('activeDesktopPolicy') -and $global:LaneHealthFixture.activeDesktopPolicy) {
                $tree.tree += @{ path = 'eng/desktop-timing-policy.json'; type = 'blob'; sha = 'd' * 40 }
            }
            if ($global:LaneHealthFixture.ContainsKey('failCoreContractsBlob') -and $global:LaneHealthFixture.failCoreContractsBlob) {
                $tree.tree += @{ path = 'eng/CoreContracts.ps1'; type = 'blob'; sha = 'f' * 40 }
            }
            $tree | ConvertTo-Json -Depth 8; return
        }
        '/git/blobs/[0-9a-f]{40}$' {
            if ($arguments[1].EndsWith('/' + ('f' * 40)) -and
                $global:LaneHealthFixture.ContainsKey('failCoreContractsBlob') -and $global:LaneHealthFixture.failCoreContractsBlob) {
                $global:LASTEXITCODE = 1; return
            }
            $version = if ($arguments[1].EndsWith('/' + ('e' * 40))) {
                $global:LaneHealthFixture.highResolutionPolicy
            } elseif ($arguments[1].EndsWith('/' + ('d' * 40))) { 'desktop-reading-safety-v2' }
                elseif ($global:LaneHealthFixture.ContainsKey('policyVersion')) { $global:LaneHealthFixture.policyVersion } else { 'ci-timing-v2' }
            $policy = @{ version = $version } | ConvertTo-Json -Compress
            @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($policy)) } |
                ConvertTo-Json; return
        }
        '/git/commits/([0-9a-f]{40})$' {
            @{ sha = $Matches[1]; parents = @(@{ sha = 'a' * 40 }, @{ sha = $global:LaneHealthFixture.run.head_sha }) } |
                ConvertTo-Json -Depth 5; return
        }
        '/actions/runs/(51|102)/attempts/[1-9][0-9]*$' { $global:LaneHealthFixture.run | ConvertTo-Json -Depth 10 -Compress; return }
        '/actions/runs/(51|102)/attempts/[1-9][0-9]*/jobs\?per_page=100$' {
            ConvertTo-Json -InputObject @(@{ jobs = $global:LaneHealthFixture.jobs }) -Depth 10 -Compress; return
        }
        '/actions/runs/(51|102)/artifacts\?per_page=100$' {
            ConvertTo-Json -InputObject @(@{ artifacts = $global:LaneHealthFixture.artifacts }) -Depth 10 -Compress; return
        }
        '/actions/runs/999$' { $global:LaneHealthFixture.controller | ConvertTo-Json -Depth 10 -Compress; return }
        default { throw "Unexpected endpoint: $($arguments[1])" }
    }
}
function Test-OriginalNativeRetention {
    $currentRoot = $root
    $previousFixture = $global:LaneHealthFixture
    $sourceRoot = Join-Path $fixture 'source255'
    $archive = Join-Path $fixture 'source255.zip'
    git -C $currentRoot archive --format=zip --output $archive 2555cc93300620e4ced45dd1f3e3d88ee647f6b7 `
        eng tests/UiScaleUnionFixture.ps1 tests/UiScaleScenarios.json tests/UiScaleWorkers.json tests/UiScalePhases.json
    if ($LASTEXITCODE -ne 0) { throw 'Original 255 source fixture export failed.' }
    Expand-Archive -LiteralPath $archive -DestinationPath $sourceRoot
    $remote = Join-Path $fixture 'history255.git'
    git init --bare --quiet $remote
    $legacyEvidence = Join-Path $fixture 'evidence255'
    New-Item -ItemType Directory -Path $legacyEvidence -Force | Out-Null
    $run = @{ id = 51; run_attempt = 1; head_sha = 'f' * 40; event = 'push'; head_branch = 'main'
        path = '.github/workflows/scale-verification.yml'; status = 'completed'
        head_repository = @{ full_name = 'geevensingh/org-explorer' } }
    $global:LaneHealthFixture = @{ run = $run; jobs = @(); artifacts = @(); evidence = $legacyEvidence
        activePolicy = $true; policyVersion = 'ci-timing-v4' }
    try {
        . "$sourceRoot\tests\UiScaleUnionFixture.ps1"
        $rich = New-UiScaleUnionFixture (Join-Path $fixture 'raw255') $run.head_sha '51' '1' -TimingPolicyVersion ci-timing-v4
        foreach ($worker in @('prefix', 'tail')) {
            $data = Get-Content (Join-Path $rich[$worker] 'result.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 30
            if ($worker -ceq 'tail') {
                $data.configuration.native.Remove('sourceId')
                $data | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $rich[$worker] 'result.json')
                $data | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $rich[$worker] "$($data.runDirectory)\result.json")
            }
            Assert ($data.configuration.display.width -eq 1920 -and $data.configuration.display.height -eq 1080 -and
                !$data.configuration.display.Contains('state')) 'The actual original255 fixture was replaced by a current display shape.'
            $name = "ui-scale-$worker-$($run.head_sha)-51-1"
            Copy-Item -LiteralPath $rich[$worker] -Destination (Join-Path $legacyEvidence $name) -Recurse
            $global:LaneHealthFixture.jobs += @{ id = 110 + $global:LaneHealthFixture.jobs.Count
                name = if ($worker -ceq 'prefix') { 'Rich combined normal and held-export saves' }
                    else { 'Rich logical Join, delivery, reopen and navigation' }
                status = 'completed'; conclusion = 'success'; steps = @()
                started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:04:00Z' }
            $global:LaneHealthFixture.artifacts += @{ id = 210 + $global:LaneHealthFixture.artifacts.Count; name = $name
                expired = $false; digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
                workflow_run = @{ id = 51; head_sha = $run.head_sha } }
        }
        $root = $sourceRoot
        $original = Observe -Publish
        $originalTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
        foreach ($worker in @('prefix', 'tail')) {
            $record = @($original.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($record.validation -ceq 'success' -and $record.seriesKey -match '^[0-9a-f]{64}$' -and
                !$record.Contains('nativeBinding')) 'Original255 did not produce its own accepted legacy native observation/hash.'
        }
        $root = $currentRoot
        . "$currentRoot\eng\LaneHealth.ps1"
        $readFailure = $null; $retained = $null
        try {
            $retained = Open-HealthHistory (Join-Path $fixture 'reader255.git') $remote -AllowLocalFixture `
                -RecordTypes (Get-LaneHealthRecordTypes)
        } catch { $readFailure = $_.Exception.Message }
        if ($LegacyNativeOnly) { Write-Host "PUBLIC ORIGINAL255 RETENTION failure=$readFailure" }
        Assert ($null -eq $readFailure) "Current public history rejected an original255 successful observation: $readFailure"
        $observed = Observe -AllowGateFailure
        Assert ($null -eq $observed.gateFailure) 'Old comparison metadata alone failed the whole current observer.'
        foreach ($worker in @('prefix', 'tail')) {
            $old = @($original.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $saved = @($retained.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $current = @($observed.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($saved.validation -ceq $old.validation -and $saved.seriesKey -ceq $old.seriesKey -and
                $current.validation -ceq 'success' -and $null -eq $current.seriesKey -and $null -eq $current.reference -and
                !$current.timingEvaluation.blocking) 'Original255 raw verdict/hash changed or its obsolete comparison shape was upgraded.'
        }
        . "$currentRoot\tests\UiScaleUnionFixture.ps1"
        $run.run_attempt = 2; $run.head_sha = 'e' * 40
        $currentFixture = New-UiScaleUnionFixture (Join-Path $fixture 'current255') $run.head_sha '51' '2' `
            -TimingPolicyVersion ci-timing-v4
        $global:LaneHealthFixture.artifacts = @()
        foreach ($worker in @('prefix', 'tail')) {
            $name = "ui-scale-$worker-$($run.head_sha)-51-2"
            Copy-Item -LiteralPath $currentFixture[$worker] -Destination (Join-Path $legacyEvidence $name) -Recurse
            $global:LaneHealthFixture.artifacts += @{ id = 230 + $global:LaneHealthFixture.artifacts.Count; name = $name
                expired = $false; digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
                workflow_run = @{ id = 51; head_sha = $run.head_sha } }
        }
        $published = Observe -Publish
        $newTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
        foreach ($worker in @('prefix', 'tail')) {
            $current = @($published.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $oldBlob = git --git-dir=$remote rev-parse "${originalTip}:lanes/51/1/ui-scale-$worker.json"
            $newBlob = git --git-dir=$remote rev-parse "${newTip}:lanes/51/1/ui-scale-$worker.json"
            Assert ($current.validation -ceq 'success' -and $current.seriesKey -match '^[0-9a-f]{64}$' -and
                $null -eq $current.reference -and $current.reliability.attempts -eq 2 -and $oldBlob -ceq $newBlob) `
                'Current publication rewrote old255 bytes, failed because of old metadata, or upgraded a legacy reference.'
        }
        & "$currentRoot\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $currentFixture.prefix -TailDirectory $currentFixture.tail `
            -ExpectedRevision $run.head_sha -RunId 51 -RunAttempt 2 -ExpectedPolicyVersion ci-timing-v4 -ExpectedTypingVersion rich-note-original-v1 `
            -ResultsDirectory (Join-Path $fixture 'release255-union')
        . "$currentRoot\eng\Release.ps1"
        $nonUi = Join-Path $fixture 'release255-non-ui'
        $prefixReport = Get-Content (Join-Path $currentFixture.prefix 'result.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 30
        $runDirectory = 'run-' + ('a' * 32)
        New-Item -ItemType Directory -Path (Join-Path $nonUi $runDirectory) -Force | Out-Null
        $configuration = @{} + $prefixReport.configuration
        $configuration.workload = 'OrgExplorer.Persistence.Tests'
        $configuration.Remove('display'); $configuration.Remove('native')
        $report = @{ schemaVersion = 1; suite = 'non-ui-performance'; outcome = 'success'; observedOutcome = 'success'
            phase = 'finished'; diagnosticOnly = $false; observationSeconds = 660
            revision = $run.head_sha; expectedRevision = $run.head_sha
            runId = '51'; runAttempt = '2'; trackedChanges = $false; untrackedChanges = $false
            startedAt = $prefixReport.startedAt; completedAt = $prefixReport.completedAt; executionSeconds = 1; ceilingSeconds = 660
            runDirectory = $runDirectory; filter = $PerformanceFilter; requiredTests = @($PerformanceTests)
            steps = @(@{ name = 'restore'; seconds = 0; exitCode = 0 }, @{ name = 'test'; seconds = 0; exitCode = 0 })
            configuration = $configuration; policyVersion = 'ci-timing-v4'; acceptancePolicyVersion = 'ci-timing-v4'
            verificationOutcome = 'success'; cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' } }
        $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $nonUi 'result.json')
        $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $nonUi "$runDirectory\result.json")
        "<TestRun><Results><UnitTestResult testName=`"$($PerformanceTests[0])`" outcome=`"Passed`" /></Results><ResultSummary outcome=`"Completed`"><Counters total=`"1`" executed=`"1`" passed=`"1`" failed=`"0`" notExecuted=`"0`" /></ResultSummary></TestRun>" |
            Set-Content (Join-Path $nonUi "$runDirectory\result.trx")
        $profile = @{ samplesMs = @(1) * 21; p95Ms = 1; budgetMs = 1000 }
        (@($NonUiCohortPhases | ForEach-Object { "SCALE BEGIN $_;"; "SCALE END $_; outcome=Passed; ms=1;" }) +
            ('SCALE ORDINARY-PROFILE ' + ($profile | ConvertTo-Json -Compress))) |
            Set-Content (Join-Path $nonUi "$runDirectory\scale-measurements.log")
        Assert-ReleaseVerification -PerformanceDirectory $nonUi -UiScaleDirectory (Join-Path $fixture 'release255-union') `
            -Candidate $run.head_sha -StartedAt ([DateTimeOffset]$report.startedAt).AddSeconds(-1) `
            -ExpectedPolicyVersion ci-timing-v4 -TimingHistoryRemote $remote -AllowLocalFixture
        $release = Get-Content (Join-Path $fixture 'release255-union\timing-comparison.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 40
        Assert ($release.validation -ceq 'success' -and !$release.timingEvaluation.blocking -and
            @($release.comparisonDiagnostics | Where-Object { $_ -clike '*history*' -or $_ -clike '*display state*' }).Count -eq 0) `
            'An original255 observation alone caused current release history failure or blocking.'
    } finally { $global:LaneHealthFixture = $previousFixture }
}
function Observe([switch]$Publish, [switch]$PublishObservations, [switch]$TimingPolicyPreview,
    [string]$TimingPolicyVersion = 'ci-timing-preview-v1', [switch]$AllowGateFailure,
    [string]$HistoryRemote = $remote) {
    $work = Join-Path $fixture ('o-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $failure = $null
    try {
        & "$root\eng\Invoke-LaneHealth.ps1" -RunId $run.id -RunAttempt $run.run_attempt -HistoryRemote $HistoryRemote `
            -AllowLocalFixture -WorkingDirectory $work -Publish:$Publish -PublishObservations:$PublishObservations `
            -TimingPolicyPreview:$TimingPolicyPreview -TimingPolicyVersion $TimingPolicyVersion
    } catch { if (!$AllowGateFailure) { throw }; $failure = $_ }
    return @{
        records = @(Get-Content (Join-Path $work 'records.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30)
        summary = Get-Content (Join-Path $work 'summary.md') -Raw
        gateFailure = $failure
    }
}
function Test-StandaloneNativeIdentity {
    . "$PSScriptRoot\UiScaleUnionFixture.ps1"
    . "$root\eng\LaneHealth.ps1"
    $previousFixture = $global:LaneHealthFixture
    $remote = Join-Path $fixture 'native-history.git'
    git init --bare --quiet $remote
    $run = @{ id = 51; run_attempt = 1; head_sha = 'a' * 40; event = 'push'; head_branch = 'main'
        path = '.github/workflows/scale-verification.yml'; status = 'completed'
        head_repository = @{ full_name = 'geevensingh/org-explorer' } }
    $nativeEvidence = Join-Path $fixture 'native-evidence'
    New-Item -ItemType Directory -Path $nativeEvidence -Force | Out-Null
    $global:LaneHealthFixture = @{ run = $run; jobs = @(); artifacts = @(); evidence = $nativeEvidence
        activePolicy = $true; policyVersion = 'ci-timing-v4' }
    try {
        $observations = @()
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            $run.run_attempt = $attempt
            $run.head_sha = ([char](96 + $attempt)).ToString() * 40
            $rich = New-UiScaleUnionFixture (Join-Path $fixture "native-$attempt") $run.head_sha '51' ([string]$attempt) `
                -TimingPolicyVersion ci-timing-v4
            $global:LaneHealthFixture.jobs = @(); $global:LaneHealthFixture.artifacts = @()
            foreach ($worker in @('prefix', 'tail')) {
                if ($attempt -gt 1 -and $attempt -le 4) {
                    $report = Get-Content (Join-Path $rich[$worker] 'result.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 30
                    if ($attempt -le 3) {
                        $report.configuration.native.version = 'unknown'; $report.configuration.native.sourceId = 'unknown'
                    } else { $report.configuration.native.sourceId = 'synthetic-source-other' }
                    $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $rich[$worker] 'result.json')
                    $report | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $rich[$worker] "$($report.runDirectory)\result.json")
                }
                $name = "ui-scale-$worker-$($run.head_sha)-51-$attempt"
                Copy-Item -LiteralPath $rich[$worker] -Destination (Join-Path $nativeEvidence $name) -Recurse
                $global:LaneHealthFixture.jobs += @{ id = 110 + $global:LaneHealthFixture.jobs.Count
                    name = if ($worker -ceq 'prefix') { 'Rich combined normal and held-export saves' }
                        else { 'Rich logical Join, delivery, reopen and navigation' }
                    status = 'completed'; conclusion = 'success'; steps = @()
                    started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:04:00Z' }
                $global:LaneHealthFixture.artifacts += @{ id = 210 + $global:LaneHealthFixture.artifacts.Count; name = $name
                    expired = $false; digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
                    workflow_run = @{ id = 51; head_sha = $run.head_sha } }
            }
            $observations += Observe -Publish
        }
        foreach ($worker in @('prefix', 'tail')) {
            $prior = @($observations[0].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $current = @($observations[2].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($prior.validation -ceq 'success' -and $prior.seriesKey -match '^[0-9a-f]{64}$' -and
                $current.validation -ceq 'success' -and $current.reliability.success -eq 3) `
                'Standalone native identity controls lost completed worker validation or an original attempt.'
            if ($NativeIdentityOnly) {
                Write-Host ("PUBLIC STANDALONE NATIVE " + (@{ worker = $worker; validation = $current.validation
                    key = $current.seriesKey; reference = $current.reference; health = $current.timingHealth } |
                    ConvertTo-Json -Depth 5 -Compress))
            }
            Assert ($null -eq $current.seriesKey -and $null -eq $current.reference -and
                $current.timingHealth -ceq 'inconclusive' -and $current.timingEvaluation.health -ceq 'inconclusive' -and
                $current.timingEvaluation.eligibility -ceq 'inconclusive' -and !$current.timingEvaluation.blocking -and
                !$current.timingEvaluation.validationBlocking -and !$current.timingEvaluation.additionalSamples.Count -and
                @($current.diagnostics | Where-Object { $_ -clike '*native*binding*' }).Count -gt 0) `
                'Standalone unknown native claims became a matching series or selected a retained prior comparison.'
            $mismatch = @($observations[3].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($mismatch.validation -ceq 'success' -and $null -eq $mismatch.seriesKey -and
                $null -eq $mismatch.reference -and !$mismatch.timingEvaluation.blocking -and
                $mismatch.timingEvaluation.health -ceq 'inconclusive' -and
                $mismatch.nativeBinding.nativeSourceId -ceq 'synthetic-source') `
                'A well-formed standalone native mismatch overrode the retained validated actual binding.'
            $matched = @($observations[4].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($matched.validation -ceq 'success' -and $matched.seriesKey -ceq $prior.seriesKey -and
                $matched.reference.runAttempt -ceq '1' -and $matched.reliability.success -eq 5) `
                'A complete matching native configuration lost its valid prior reference or erased uncertain attempts.'
        }
        $history = Open-HealthHistory (Join-Path $fixture 'native-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        $workers = @($history.records | Where-Object { $_.lane -cin @('ui-scale-prefix', 'ui-scale-tail') })
        Assert ($workers.Count -eq 10 -and @($workers | Where-Object { $_.validation -cne 'success' }).Count -eq 0) `
            'The public history reader lost original standalone successful attempts.'
        foreach ($worker in @('prefix', 'tail')) {
            $current = @($observations[2].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0] |
                ConvertTo-Json -Depth 30 | ConvertFrom-Json -AsHashtable -Depth 30
            $known = @($observations[0].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $current.seriesKey = $known.seriesKey; $current.comparisonInputEligible = $true
            Set-LaneHealthComparison $current $history
            Assert ($current.validation -ceq 'success' -and $null -eq $current.seriesKey -and $null -eq $current.reference) `
                'A cached lane key or comparison eligibility flag bypassed actual native tuple validation.'
            $current.selector = 'Category=Performance'
            Set-LaneHealthComparison $current $history
            Assert ($current.validation -ceq 'success' -and $null -eq $current.seriesKey -and $null -eq $current.reference) `
                'An artifact selector bypassed the declared rich lane native comparison requirement.'
        }
        $legacyRemote = Join-Path $fixture 'native-legacy.git'
        Copy-DirectoryFast $remote $legacyRemote
        $legacyFiles = @{}
        foreach ($worker in @('prefix', 'tail')) {
            $relPath = "lanes/51/1/ui-scale-$worker.json"
            $legacy = ((git --git-dir=$legacyRemote show "refs/heads/ci-health-data:$relPath") -join "`n") | ConvertFrom-Json -AsHashtable -Depth 30
            $legacy.Remove('nativeBinding')
            $legacyFiles[$relPath] = ($legacy | ConvertTo-Json -Depth 30) + "`n"
        }
        Set-BareBranchFiles $legacyRemote 'ci-health-data' $legacyFiles 'Legacy native observations lack retained actual binding'
        $legacyHistory = Open-HealthHistory (Join-Path $fixture 'native-legacy-reader.git') $legacyRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        $remote = $legacyRemote
        $legacyObserved = Observe
        foreach ($worker in @('prefix', 'tail')) {
            $known = @($observations[0].records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            $legacy = @($legacyHistory.records | Where-Object {
                $_.lane -ceq "ui-scale-$worker" -and $_.runAttempt -ceq '1'
            })[0]
            $current = @($legacyObserved.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($legacy.validation -ceq 'success' -and $legacy.seriesKey -ceq $known.seriesKey -and
                $current.validation -ceq 'success' -and $current.seriesKey -ceq $known.seriesKey -and
                $null -eq $current.reference -and $current.reliability.attempts -eq 5 -and
                @($current.diagnostics | Where-Object { $_ -clike '*Prior comparison unavailable*native*' }).Count -gt 0) `
                'Legacy raw verdict/hash was rewritten or a missing actual binding was upgraded through a cached reference key.'
        }
    } finally { $global:LaneHealthFixture = $previousFixture }
}
try {
    if ($LegacyNativeOnly) {
        Test-OriginalNativeRetention
        Write-Host "PASS: $checks original-source native retention checks."
        return
    }
    if ($NativeIdentityOnly) {
        Test-StandaloneNativeIdentity
        Write-Host "PASS: $checks standalone native identity checks."
        return
    }
    if ($TimingFixtureMetadata) {
        $metadata = Get-Content $TimingFixtureMetadata -Raw | ConvertFrom-Json
        if ($metadata.hostedMeasurement -or $metadata.kind -cne 'isolated-non-production-public-contract-fixture') {
            throw 'Canonical lane tests require isolated public publisher fixtures.'
        }
        $run.id = 102; $run.head_sha = $metadata.sourceB; $run.path = '.github/workflows/scale-verification.yml'
        $run.event = 'workflow_dispatch'; $global:LaneHealthFixture.activePolicy = $true
        $global:LaneHealthFixture.policyVersion = $metadata.policyVersion
        $sample = $metadata.sampleDirectories[0]
        $global:LaneHealthFixture.jobs = @(); $global:LaneHealthFixture.artifacts = @()
        foreach ($item in @(
            @('non-ui-performance', 'Thorough non-UI performance', (Join-Path $sample 'non-ui')),
            @('ui-scale-prefix', 'Rich combined normal and held-export saves', (Join-Path $sample 'rich\prefix')),
            @('ui-scale-tail', 'Rich logical Join, delivery, reopen and navigation', (Join-Path $sample 'rich\tail')),
            @('ui-scale', 'Complete scale acceptance union', (Join-Path $sample 'active-union'))
        )) {
            $name = "$($item[0])-$($run.head_sha)-102-1"
            $destination = Join-Path $evidence $name
            Copy-Item $item[2] $destination -Recurse
            if ($item[0] -ceq 'non-ui-performance') {
                $raw = Get-Content (Join-Path $destination 'result.json') -Raw | ConvertFrom-Json
                Copy-Item (Join-Path $destination 'result.json') (Join-Path $destination "$($raw.runDirectory)\result.json")
                $log = Join-Path $destination "$($raw.runDirectory)\scale-measurements.log"
                $lines = @(Get-Content $log)
                if (!@($lines | Where-Object { $_.StartsWith('SCALE BEGIN ') }).Count) {
                    @($lines | ForEach-Object {
                        if ($_ -cmatch '^SCALE END (?<name>[^;]+);') { "SCALE BEGIN $($Matches.name);" }
                        $_
                    }) | Set-Content $log
                }
            }
            $global:LaneHealthFixture.jobs += @{ id = 110 + $global:LaneHealthFixture.jobs.Count; name = $item[1]
                status = 'completed'; conclusion = 'success'; steps = @()
                started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:04:00Z' }
            $global:LaneHealthFixture.artifacts += @{ id = 210 + $global:LaneHealthFixture.artifacts.Count
                name = $name; expired = $false; digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
                workflow_run = @{ id = 102; head_sha = $run.head_sha } }
        }
        foreach ($case in @(
            @{ remote = $metadata.runningHistoryRemote; blocked = $false },
            @{ remote = $metadata.rejectedHistoryRemote; blocked = $true }
        )) {
            $remote = $case.remote
            $observed = Observe -AllowGateFailure
            $union = @($observed.records | Where-Object { $_.lane -ceq 'ui-scale' })[0]
            if (!$union.Contains('executionTimingKey')) {
                $nonUi = @($observed.records | Where-Object { $_.lane -ceq 'non-ui-performance' })[0]
                throw "Canonical lane comparison was not produced: $($union.validation); $($union.diagnostics -join '; '); non-UI $($nonUi.validation): $($nonUi.diagnostics -join '; '); $($observed.gateFailure)"
            }
            Assert ($union.validation -ceq 'success' -and $union.executionTimingKey -ceq $metadata.seriesKey -and
                $union.timingEvaluation.blocking -eq $case.blocked -and
                ($null -ne $observed.gateFailure) -eq $case.blocked -and
                $union.timingEvaluation.metrics.'prefix-executionSeconds'.reference.revision -ceq $metadata.sourceA) `
                'Public lane gate lost its canonical source reference or waited for collection instead of using available evidence.'
        }
        Write-Host 'PASS: public lane reporting uses pinned canonical references and enforces already available serious five-run evidence.'
        return
    }
    if ($ScopedPolicyOnly) {
        . "$PSScriptRoot\UiScaleUnionFixture.ps1"
        $global:LaneHealthFixture.activePolicy = $true
        $global:LaneHealthFixture.policyVersion = $ScopedPolicyVersion
        $run.path = '.github/workflows/release.yml'; $run.event = 'workflow_run'
        $rich = New-UiScaleUnionFixture (Join-Path $fixture 'scoped-source') $run.head_sha '51' '1' -TimingPolicyVersion $ScopedPolicyVersion
        $path = Join-Path $rich.prefix 'result.json'
        $report = Get-Content $path -Raw | ConvertFrom-Json
        $report.executionSeconds = 661
        $report.startedAt = [DateTimeOffset]::UtcNow.AddMinutes(-12).ToString('O')
        $report.completedAt = ([DateTimeOffset]$report.startedAt).AddSeconds(661).ToString('O')
        $report | ConvertTo-Json -Depth 12 | Set-Content $path
        $report | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $rich.prefix "$($report.runDirectory)\result.json")
        foreach ($phase in @('normal-executable', 'background-export')) {
            $path = Join-Path $rich.prefix "$($report.runDirectory)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json"
            $note = Get-Content $path -Raw | ConvertFrom-Json
            $note.localDurability.samplesMs = @(400) * 19 + @(1030.138, 1600)
            $note.localDurability.p95Ms = 1030.138; $note.localDurability.goalMet = $false
            $note | ConvertTo-Json -Depth 12 | Set-Content $path
        }
        $name = "ui-scale-prefix-$($run.head_sha)-51-1"
        Copy-Item -LiteralPath $rich.prefix -Destination (Join-Path $evidence $name) -Recurse
        $global:LaneHealthFixture.artifacts = @(@{ id = 201; name = $name; expired = $false
            expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('b' * 64)
            workflow_run = @{ id = 51; head_sha = $run.head_sha } })
        if ($ScopedPolicyVersion -ceq 'ci-timing-v3') {
            foreach ($phase in @(
                @{ worker = 'prefix'; scenario = 'scale-mutation-save-prefix'; phase = 'background-export' },
                @{ worker = 'tail'; scenario = 'scale-mutation-delivery-tail'; phase = 'normal-executable' }
            )) {
                $path = Join-Path $rich[$phase.worker] "$($rich.runName)\$($phase.scenario)-ui-sqlite-rich-profile-latency-$($phase.phase).json"
                $profile = Get-Content $path -Raw | ConvertFrom-Json
                $profile.samplesMs = @(400) * 19 + @(1500, 1600); $profile.p95Ms = 1500; $profile.goalMet = $false
                $profile | ConvertTo-Json -Depth 12 | Set-Content $path
                $artifactName = "ui-scale-$($phase.worker)-$($run.head_sha)-51-1"
                if ($phase.worker -ceq 'prefix') {
                    Copy-Item $path (Join-Path $evidence "$artifactName\$($rich.runName)\$(Split-Path $path -Leaf)")
                } else {
                    Copy-Item -LiteralPath $rich.tail -Destination (Join-Path $evidence $artifactName) -Recurse
                    $global:LaneHealthFixture.artifacts += @{ id = 202; name = $artifactName; expired = $false
                        expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('b' * 64)
                        workflow_run = @{ id = 51; head_sha = $run.head_sha } }
                }
            }
        }
        foreach ($scope in @('scale', 'renewal-scale')) {
            $remote = Join-Path $fixture "scoped-$scope.git"
            git init --bare --quiet $remote
            $global:LaneHealthFixture.jobs = @(@{ id = 101; name = "$scope / Rich combined normal and held-export saves"
                status = 'completed'; conclusion = 'success'; steps = @()
                started_at = $report.startedAt; completed_at = $report.completedAt })
            if ($ScopedPolicyVersion -ceq 'ci-timing-v3') {
                $global:LaneHealthFixture.jobs += @{ id = 102; name = "$scope / Rich logical Join, delivery, reopen and navigation"
                    status = 'completed'; conclusion = 'success'; steps = @()
                    started_at = $report.startedAt; completed_at = $report.completedAt }
            }
            $result = Observe -Publish
            $record = @($result.records | Where-Object { $_.lane -ceq "$scope-ui-scale-prefix" })[0]
            Assert ($record.validation -ceq 'success' -and $record.timingEvaluation.health -ceq 'yellow' -and
                !$record.timingEvaluation.blocking -and $record.measurements.executionSeconds -eq 661 -and
                $record.measurements.ceilingSeconds -eq 900 -and
                $record.timingEvaluation.metrics.'note-durability-background-export'.hardLimit -eq 1500) `
                'Scoped public collection/evaluation/publication did not retain approved900s/1500ms policy.'
            Assert ($result.summary.Contains('this lane record is not a canonical baseline') -and
                !$result.summary.Contains('canonical baseline eligibility remains pending calibration')) `
                'Qualified active lane reporting confused an observation with pending canonical calibration.'
            if ($ScopedPolicyVersion -ceq 'ci-timing-v3') {
                foreach ($phase in @('background-export', 'normal-executable')) {
                    $worker = if ($phase -ceq 'background-export') { 'prefix' } else { 'tail' }
                    $profileRecord = @($result.records | Where-Object { $_.lane -ceq "$scope-ui-scale-$worker" })[0]
                    $metric = $profileRecord.timingEvaluation.metrics["profile-save-$phase"]
                    Assert ($profileRecord.validation -ceq 'success' -and !$profileRecord.timingEvaluation.blocking -and
                        $profileRecord.timingEvaluation.version -ceq 'ci-timing-v3' -and
                        $metric.hardLimit -eq 1500 -and $metric.goal -eq 1000 -and
                        !$metric.goalMet -and $metric.health -ceq 'yellow') `
                        'Scoped native-profile goal miss became red or lost its source-bound v3 ceiling.'
                }
            }
        }
        Write-Host 'PASS: scoped release/renewal prefix661s +1030ms is yellow/nonblocking and publishes under900s/1500ms.'
        return
    }
    $core = Join-Path $evidence 'core-attempt-1'
    New-Item -ItemType Directory -Path $core | Out-Null
    $companions = @('CiGate', 'CiRunner', 'CoreContracts', 'CoreContracts.Failures', 'HigherTierGraph',
        'FilesystemHealth', 'LaneHealth', 'MixedHealth', 'ImplementationBaseline',
        'DocumentationHandoff', 'TestingDocumentation', 'DraftDiscard', 'Performance', 'HostedCleanup', 'NonUiCohort', 'DesktopResults', 'UiScale', 'Release',
        'Release.Gates', 'Release.Publication', 'Release.Renewal', 'Release.Workflow', 'Release.Payload',
        'Update.TrustLifetime', 'ApplicationIcon')
    $execution = @{
        schemaVersion = 1; lane = 'core'; revision = $run.head_sha; runId = '51'; runAttempt = '1'
        complete = $true; outcome = 'success'; executionSeconds = 120; ceilingSeconds = 300
        targetSeconds = 300; selector = 'all'; policyVersion = 'core-original-v1'
        startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:02:00Z'
        configuration = @{
            workload = 'OrgExplorer.Core.Tests'; testTree = 'c' * 40; fixtureTree = 'd' * 40
            sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0')
            os = 'Windows'; architecture = 'X64'; processors = 4; image = 'win25'; imageVersion = '1'
            powershell = '7.6.10'; setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
        }
        steps = @(@{ name = 'restore'; seconds = 10; status = 'Passed' },
            @{ name = 'test'; seconds = 60; status = 'Passed' }) +
            @($companions | ForEach-Object { @{ name = "$_.Tests.ps1"; seconds = 1; status = 'Passed' } })
    }
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    '<TestRun><Results><UnitTestResult testName="Real.workflow" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
        Set-Content (Join-Path $core 'result.trx')
    $observed = Observe -Publish
    $publicationCount = [int](git --git-dir=$remote rev-list --count refs/heads/ci-health-data)
    Assert ($publicationCount -eq 1) 'One observed attempt was not published atomically as one immutable history append.'
    $publishedPaths = @(git --git-dir=$remote ls-tree -r --name-only refs/heads/ci-health-data)
    Assert ($publishedPaths.Count -eq $observed.records.Count) 'Atomic publication omitted a lane record.'
    $saved = (git --git-dir=$remote show refs/heads/ci-health-data:lanes/51/1/core.json) -join "`n" | ConvertFrom-Json -AsHashtable
    Assert ($saved.validation -ceq 'success' -and $saved.measurements.executionSeconds -eq 120 -and
        $saved.measurements.headroomSeconds -eq 180 -and $saved.tests.total -eq 1 -and
        ($saved.measurements.steps.name -join "`n") -ceq
            ((@('restore', 'test') + @($companions | ForEach-Object { "$_.Tests.ps1" })) -join "`n")) `
        'Core lost complete runner/companion evidence.'
    Assert ($saved.timingHealth -ceq 'unbaselined' -and $null -eq $saved.reference -and
        $observed.summary.Contains('Core and view models') -and $observed.summary.Contains('observation only')) 'Core invented comparative health.'
    . "$root\eng\LaneHealth.ps1"
    . "$root\eng\TimingPolicy.ps1"
    $completeCoreSteps = $execution.steps
    try {
        $execution.steps = @($execution.steps | Where-Object name -CNE 'TestingDocumentation.Tests.ps1')
        $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
        $missingDocumentation = Get-CoreHealthMeasurement $core $run
        Assert ($missingDocumentation.validation -ceq 'incomplete' -and
            $missingDocumentation.runnerOutcome -ceq 'success' -and
            $missingDocumentation.runnerComplete -and
            [int](git --git-dir=$remote rev-list --count refs/heads/ci-health-data) -eq $publicationCount) `
            'A green core worker concealed its missing documentation companion or rewrote prior history.'
    } finally {
        $execution.steps = $completeCoreSteps
        $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    }
    $execution.configuration.coreContracts = @{
        scheduling = 'bounded-process-queue-v1'; maxParallelism = 2
        manifest = 'core-contracts-v2'; process = 'pwsh-no-profile'; ownership = 'windows-job-admission-v1'
    }
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $twoMeasurement = Get-CoreHealthMeasurement $core $run
    $twoProcesses = @{ seriesKey = (Get-LaneHealthSeriesKey $twoMeasurement); validation = $twoMeasurement.validation }
    Assert ($twoProcesses.seriesKey -cne $saved.seriesKey -and $twoProcesses.validation -ceq 'success') 'Process scheduling silently reused a legacy serial timing series.'
    $execution.configuration.coreContracts.maxParallelism = 4
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $fourMeasurement = Get-CoreHealthMeasurement $core $run
    $fourProcesses = @{ seriesKey = (Get-LaneHealthSeriesKey $fourMeasurement); configuration = $fourMeasurement.configuration }
    Assert ($fourProcesses.seriesKey -cne $twoProcesses.seriesKey -and
        $fourProcesses.configuration.coreContracts.maxParallelism -eq 4 -and
        [int](git --git-dir=$remote rev-list --count refs/heads/ci-health-data) -eq $publicationCount) 'Resolved parallelism was omitted from comparison identity or rewrote historical evidence.'
    # Historical core-contracts-v1 (22 companions) remains accepted for pre-v2 sources, while a v2 source refuses v1 downgrade.
    $v1Steps = @(Get-CoreHealthSteps 'core-contracts-v1' | ForEach-Object { @{ name = $_; seconds = 1; status = 'Passed' } })
    $execution.steps = $v1Steps
    $execution.configuration.coreContracts.manifest = 'core-contracts-v1'
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $legacyV1 = Get-CoreHealthMeasurement $core $run
    Assert ($legacyV1.validation -ceq 'success' -and (Get-LaneHealthSeriesKey $legacyV1) -cne $fourProcesses.seriesKey) 'Historical core-contracts-v1 evidence was rejected or merged into the core-contracts-v2 series.'
    $v2SourceDir = Join-Path $fixture 'core-manifest-v2-source'
    New-Item -ItemType Directory -Path (Join-Path $v2SourceDir 'eng') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'eng\CoreContracts.ps1') -Destination (Join-Path $v2SourceDir 'eng\CoreContracts.ps1')
    git -C $v2SourceDir init --quiet -b main
    git -C $v2SourceDir -c core.autocrlf=false add eng/CoreContracts.ps1
    git -C $v2SourceDir -c core.autocrlf=false -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'v2 core manifest'
    $v2SourceSha = (git -C $v2SourceDir rev-parse HEAD).Trim()
    $execution.revision = $v2SourceSha
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $downgradedV1 = Get-CoreHealthMeasurement $core @{ head_sha = $v2SourceSha; id = 51; run_attempt = 1 } -SourceGitDirectory (Join-Path $v2SourceDir '.git')
    Assert ($downgradedV1.validation -ceq 'incomplete') 'A core-contracts-v2 candidate accepted a downgraded core-contracts-v1 step list.'
    # A source lookup failure during core-contracts-v1 fallback must fail closed, never accept v1.
    $v1LookupFailed = $false
    $originalTreeHook = $global:LaneHealthFixture.ContainsKey('failCoreContractsBlob')
    $global:LaneHealthFixture['failCoreContractsBlob'] = $true
    $execution.revision = $run.head_sha
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    try {
        $null = Get-CoreHealthMeasurement $core $run
    } catch { $v1LookupFailed = $true }
    finally {
        if (!$originalTreeHook) { $global:LaneHealthFixture.Remove('failCoreContractsBlob') }
    }
    Assert $v1LookupFailed 'A source lookup failure fell back to core-contracts-v1 instead of failing closed.'
    $execution.steps = $completeCoreSteps
    $execution.configuration.Remove('coreContracts')
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $lanePreview = Observe -TimingPolicyPreview
    Assert ($lanePreview.records[0].policyPreview.currentValidation -ceq 'success' -and
        $lanePreview.records[0].policyPreview.metrics.executionSeconds.health -ceq 'unbaselined' -and
        !$lanePreview.records[0].policyPreview.blocking -and
        $lanePreview.summary.Contains('ci-timing-preview-v1') -and
        [int](git --git-dir=$remote rev-list --count refs/heads/ci-health-data) -eq $publicationCount) `
        'One lane observation acquired a comparative baseline, rewrote history or changed its enforced verdict.'
    $execution.executionSeconds = 667.61; $execution.finishedAt = '2026-11-25T10:11:07.6100000Z'
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    $overBudget = Observe -HistoryRemote $emptyRemote
    $overBudgetCore = @($overBudget.records | Where-Object { $_.lane -ceq 'core' })[0]
    Assert ($overBudgetCore.validation -ceq 'failure' -and $overBudgetCore.runnerOutcome -ceq 'success' -and
        $overBudgetCore.correctnessChecks -ceq 'success' -and $overBudgetCore.originalPolicyAcceptance -ceq 'failure' -and
        $overBudgetCore.measurements.headroomSeconds -eq -367.61 -and !$overBudgetCore.baselineEligible -and
        $overBudget.summary.Contains('original-policy acceptance: **failure**')) 'Successful named checks concealed an original-budget overrun.'
    $execution.executionSeconds = 120; $execution.finishedAt = '2026-11-25T10:02:00Z'
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $core 'execution.json')
    foreach ($lane in @('desktop', 'high-resolution')) {
        $partitions = Get-Content "$root\tests\$(if ($lane -ceq 'desktop') { 'Desktop' } else { 'HighResolution' })Partitions.json" -Raw |
            ConvertFrom-Json -AsHashtable
        foreach ($partition in $partitions.Keys) {
            $name = "$lane-$partition-attempt-1"
            $directory = Join-Path $evidence $name
            New-Item -ItemType Directory -Path $directory | Out-Null
            $steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows')
            if ($partition -ceq 'workspace') { $steps += @('profile-note-refresh', 'update-yield', 'release-isolation') }
            @{ schemaVersion = 1; lane = $lane; partition = $partition; revision = $run.head_sha
                runId = '51'; runAttempt = '1'; complete = $true; ceilingSeconds = 900; executionSeconds = 100
                steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 5 } })
            } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $directory 'execution.json')
            @{ schemaVersion = 1; scenarios = @($partitions[$partition] | ForEach-Object {
                @{ name = $_; status = 'Passed'; error = $null; seconds = 10
                    startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:00:10Z' }
            }) } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $directory 'scenarios.json')
            $jobs += @{ id = $jobs.Count + 102; name = "$(if ($lane -ceq 'desktop') { 'Actual Windows desktop smoke' } else { 'High-resolution Windows smoke' }) ($partition)"
                status = 'completed'; conclusion = 'success'; started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:02:00Z'; steps = @() }
            $artifacts += @{ id = $artifacts.Count + 202; name = $name; expired = $false
                digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
                workflow_run = @{ id = 51; head_sha = $run.head_sha } }
        }
    }
    $global:LaneHealthFixture.jobs = $jobs
    $global:LaneHealthFixture.artifacts = $artifacts
    $native = Observe -HistoryRemote $emptyRemote
    foreach ($lane in @('desktop-people', 'desktop-workspace', 'high-resolution-reading', 'high-resolution-context')) {
        $record = @($native.records | Where-Object { $_.lane -ceq $lane })[0]
        Assert ($record.validation -ceq 'success' -and $record.measurements.executionSeconds -eq 100 -and
            $record.measurements.headroomSeconds -eq 800) "$lane did not validate the real complete native selection."
    }
    $highDescriptor = @{ lane = 'high-resolution-reading'; kind = 'high-resolution' }
    $highEvidence = @{}
    foreach ($partition in @('reading', 'context')) {
        $highEvidence["high-resolution-$partition"] = @{
            directory = Join-Path $evidence "high-resolution-$partition-attempt-1"
        }
    }
    foreach ($case in @(
        @{ policy = 'high-resolution-original-v1'; ceiling = 900; seconds = 900.001; validation = 'incomplete' },
        @{ policy = 'high-resolution-headroom-v2'; ceiling = 1800; seconds = 900.001; validation = 'success' },
        @{ policy = 'high-resolution-headroom-v2'; ceiling = 1800; seconds = 1800; validation = 'success' },
        @{ policy = 'high-resolution-headroom-v2'; ceiling = 1800; seconds = 1800.001; validation = 'incomplete' }
    )) {
        if ($case.policy -ceq 'high-resolution-headroom-v2') {
            $global:LaneHealthFixture.highResolutionPolicy = $case.policy
        } else { $global:LaneHealthFixture.Remove('highResolutionPolicy') }
        foreach ($partition in @('reading', 'context')) {
            $path = Join-Path $highEvidence["high-resolution-$partition"].directory 'execution.json'
            $metadata = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
            $metadata.ceilingSeconds = $case.ceiling; $metadata.executionSeconds = $case.seconds
            $metadata | ConvertTo-Json -Depth 10 | Set-Content $path
        }
        $collection = Join-Path $evidence 'high-resolution-collection'
        if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
        $measurement = Get-DesktopHealthMeasurement $highDescriptor $highEvidence $run
        Assert ($measurement.originalPolicy -ceq $case.policy -and
            $measurement.measurements.ceilingSeconds -eq $case.ceiling -and
            $measurement.validation -ceq $case.validation) 'Source-bound high-resolution collection changed acceptance or historical limits.'
        $timed = @{ recordType = 'lane-observation'; lane = 'high-resolution-reading'
            originalPolicy = $measurement.originalPolicy; validation = $measurement.validation
            selector = $measurement.selector; measurements = $measurement.measurements }
        Set-TimingPolicyEvaluation $timed -PolicyVersion ci-timing-v4
        Assert ($timed.timingEvaluation.metrics.executionSeconds.limit -eq $case.ceiling -and
            $timed.timingEvaluation.blocking -eq ($case.validation -cne 'success')) 'Timing evaluation upgraded an original failure or ignored inclusive temporary safety.'
    }
    $global:LaneHealthFixture.Remove('highResolutionPolicy')
    $forgedHigh = Get-DesktopHealthMeasurement $highDescriptor $highEvidence $run
    Assert ($forgedHigh.validation -ceq 'incomplete' -and $forgedHigh.measurements.ceilingSeconds -eq 900) `
        'Artifact-only1800s budget amended an original900s source.'
    foreach ($partition in @('reading', 'context')) {
        $path = Join-Path $highEvidence["high-resolution-$partition"].directory 'execution.json'
        $metadata = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $metadata.ceilingSeconds = 900; $metadata.executionSeconds = 100
        $metadata | ConvertTo-Json -Depth 10 | Set-Content $path
    }
    if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
    $readingPath = Join-Path $evidence 'high-resolution-reading-attempt-1\execution.json'
    $reading = Get-Content $readingPath -Raw | ConvertFrom-Json -AsHashtable
    $reading.ceilingSeconds = 2000; $reading.executionSeconds = 1000
    $reading | ConvertTo-Json -Depth 10 | Set-Content $readingPath
    $global:LaneHealthFixture.activeDesktopPolicy = $true
    $allCiArtifacts = $global:LaneHealthFixture.artifacts
    $global:LaneHealthFixture.artifacts = @($allCiArtifacts | Where-Object { $_.name -clike 'high-resolution-*' })
    try {
        if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
        $extendedMeasurement = Get-DesktopHealthMeasurement $highDescriptor $highEvidence $run
        $extended = @{ recordType = 'lane-observation'; lane = 'high-resolution-reading'
            originalPolicy = $extendedMeasurement.originalPolicy; validation = $extendedMeasurement.validation
            selector = $extendedMeasurement.selector; measurements = $extendedMeasurement.measurements }
        Set-TimingPolicyEvaluation $extended -PolicyVersion ci-timing-v4
        Assert ($extended.validation -ceq 'success' -and $extended.originalPolicy -ceq 'desktop-reading-safety-v2' -and
            $extended.measurements.headroomSeconds -eq 1000 -and
            $extended.timingEvaluation.metrics.executionSeconds.limit -eq 2000 -and
            !$extended.timingEvaluation.blocking) 'Source-approved slow reading was still rejected under the original900s limit.'
        $reading.executionSeconds = 2000.1
        $reading | ConvertTo-Json -Depth 10 | Set-Content $readingPath
        if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
        $expiredMeasurement = Get-DesktopHealthMeasurement $highDescriptor $highEvidence $run
        $expiredReading = @{ recordType = 'lane-observation'; lane = 'high-resolution-reading'
            originalPolicy = $expiredMeasurement.originalPolicy; validation = $expiredMeasurement.validation
            selector = $expiredMeasurement.selector; measurements = $expiredMeasurement.measurements }
        Set-TimingPolicyEvaluation $expiredReading -PolicyVersion ci-timing-v4
        Assert ($expiredReading.validation -cne 'success' -and $expiredReading.timingEvaluation.blocking -and
            $expiredReading.timingEvaluation.health -ceq 'red') 'Reading could exceed its approved2000s safety limit.'
        $global:LaneHealthFixture.activeDesktopPolicy = $false
        $reading.executionSeconds = 1000
        $reading | ConvertTo-Json -Depth 10 | Set-Content $readingPath
        if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
        $unapprovedReading = Get-DesktopHealthMeasurement $highDescriptor $highEvidence $run
        Assert ($unapprovedReading.validation -cne 'success' -and
            $unapprovedReading.originalPolicy -ceq 'high-resolution-original-v1' -and
            $unapprovedReading.measurements.ceilingSeconds -eq 900) 'An artifact changed its source-approved native safety limit.'
    } finally { $global:LaneHealthFixture.artifacts = $allCiArtifacts }
    $reading.ceilingSeconds = 900; $reading.executionSeconds = 100
    $reading | ConvertTo-Json -Depth 10 | Set-Content $readingPath
    $global:LaneHealthFixture.activeDesktopPolicy = $true
    $global:LaneHealthFixture.highResolutionPolicy = 'high-resolution-headroom-v2'
    foreach ($case in @(
        @{ reading = 2000; context = 1800; validation = 'success' },
        @{ reading = 2000.001; context = 1800; validation = 'incomplete' },
        @{ reading = 2000; context = 1800.001; validation = 'incomplete' }
    )) {
        foreach ($partition in @('reading', 'context')) {
            $path = Join-Path $highEvidence["high-resolution-$partition"].directory 'execution.json'
            $metadata = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
            $metadata.ceilingSeconds = if ($partition -ceq 'reading') { 2000 } else { 1800 }
            $metadata.executionSeconds = $case[$partition]
            $metadata | ConvertTo-Json -Depth 10 | Set-Content $path
        }
        if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
        foreach ($partition in @('reading', 'context')) {
            $measurement = Get-DesktopHealthMeasurement @{ lane = "high-resolution-$partition"; kind = 'high-resolution' } $highEvidence $run
            $expectedPolicy = if ($partition -ceq 'reading') { 'desktop-reading-safety-v2' } else { 'high-resolution-headroom-v2' }
            Assert ($measurement.originalPolicy -ceq $expectedPolicy -and
                $measurement.validation -ceq $case.validation) 'Combined source policies lost upstream reading safety, context headroom or partition-pair rejection.'
        }
    }
    $global:LaneHealthFixture.activeDesktopPolicy = $false
    $global:LaneHealthFixture.Remove('highResolutionPolicy')
    foreach ($partition in @('reading', 'context')) {
        $path = Join-Path $highEvidence["high-resolution-$partition"].directory 'execution.json'
        $metadata = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $metadata.ceilingSeconds = 900; $metadata.executionSeconds = 100
        $metadata | ConvertTo-Json -Depth 10 | Set-Content $path
    }
    if (Test-Path $collection) { Remove-Item -LiteralPath $collection -Recurse -Force }
    $workspacePath = Join-Path $evidence 'desktop-workspace-attempt-1\execution.json'
    $workspace = Get-Content $workspacePath -Raw | ConvertFrom-Json -AsHashtable
    $workspace.steps = @($workspace.steps | Where-Object { $_.name -cne 'profile-note-refresh' })
    $workspace | ConvertTo-Json -Depth 10 | Set-Content $workspacePath
    $global:LaneHealthFixture.artifacts = @($allCiArtifacts | Where-Object { $_.name -clike 'desktop-*' })
    try {
        $broken = Observe -HistoryRemote $emptyRemote
    } finally { $global:LaneHealthFixture.artifacts = $allCiArtifacts }
    $brokenWorkspace = @($broken.records | Where-Object { $_.lane -ceq 'desktop-workspace' })[0]
    Assert ($brokenWorkspace.validation -ceq 'incomplete' -and $broken.summary.Contains('required command')) 'A green native job concealed a missing compiled companion.'
    . "$root\tests\UiScaleUnionFixture.ps1"
    $rich = New-UiScaleUnionFixture (Join-Path $fixture 'rich') $run.head_sha '51' '1'
    $normalPath = Join-Path $rich.prefix "$($rich.runName)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-normal-executable.json"
    $normal = Get-Content $normalPath -Raw | ConvertFrom-Json -AsHashtable
    $normal.localDurability.samplesMs = @(400) * 19 + @(500, 700)
    $normal.localDurability.p95Ms = 500
    $normal | ConvertTo-Json -Depth 12 | Set-Content $normalPath
    $union = Join-Path $fixture 'union'
    & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
        -ExpectedRevision $run.head_sha -RunId 51 -RunAttempt 1 -ResultsDirectory $union `
        -RequiredJobOutcomes @('success', 'success', 'success') -ExpectedPolicyVersion rich-scale-original-v1 -ExpectedTypingVersion rich-note-original-v1
    $performance = Join-Path $fixture 'performance'
    $ownedRun = 'run-' + ('e' * 32)
    New-Item -ItemType Directory -Path (Join-Path $performance $ownedRun) -Force | Out-Null
    $performanceTest = 'OrgExplorer.Persistence.Tests.ScaleWorkflowTests.Ten_thousand_People_keep_complete_durable_current_and_frozen_context_through_mutations_and_delivery'
    "<TestRun><Results><UnitTestResult testName=`"$performanceTest`" outcome=`"Passed`" /></Results><ResultSummary outcome=`"Completed`"><Counters total=`"1`" executed=`"1`" passed=`"1`" failed=`"0`" notExecuted=`"0`" /></ResultSummary></TestRun>" |
        Set-Content (Join-Path $performance "$ownedRun\result.trx")
    $performanceReport = @{
        suite = 'non-ui-performance'; outcome = 'success'; observedOutcome = 'success'; phase = 'finished'; failure = $null
        revision = $run.head_sha; expectedRevision = $run.head_sha; runId = '51'; runAttempt = '1'
        trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false; observationSeconds = 660
        ceilingSeconds = 660; executionSeconds = 120; runDirectory = $ownedRun
        startedAt = '2026-11-25T10:00:00Z'; completedAt = '2026-11-25T10:02:00Z'
        filter = 'Category=Performance'; requiredTests = @($performanceTest)
        steps = @(@{ name = 'restore'; seconds = 10; exitCode = 0 }, @{ name = 'test'; seconds = 100; exitCode = 0 })
    }
    $performanceReport | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $performance 'result.json')
    Copy-Item (Join-Path $performance 'result.json') (Join-Path $performance "$ownedRun\result.json")
    $run.path = '.github/workflows/scale-verification.yml'
    $global:LaneHealthFixture.jobs = @()
    $global:LaneHealthFixture.artifacts = @()
    foreach ($item in @(
        @('non-ui-performance', 'Thorough non-UI performance', $performance),
        @('ui-scale-prefix', 'Rich combined normal and held-export saves', $rich.prefix),
        @('ui-scale-tail', 'Rich logical Join, delivery, reopen and navigation', $rich.tail),
        @('ui-scale', 'Complete scale acceptance union', $union)
    )) {
        $name = "$($item[0])-$($run.head_sha)-51-1"
        Copy-Item -LiteralPath $item[2] -Destination (Join-Path $evidence $name) -Recurse
        $global:LaneHealthFixture.jobs += @{ id = 110 + $global:LaneHealthFixture.jobs.Count; name = $item[1]
            status = 'completed'; conclusion = 'success'; steps = @()
            started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:03:00Z' }
        $global:LaneHealthFixture.artifacts += @{ id = 210 + $global:LaneHealthFixture.artifacts.Count; name = $name
            expired = $false; digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
            workflow_run = @{ id = 51; head_sha = $run.head_sha } }
    }
    $scale = Observe -HistoryRemote $emptyRemote
    foreach ($lane in @('non-ui-performance', 'ui-scale-prefix', 'ui-scale-tail', 'ui-scale')) {
        $record = @($scale.records | Where-Object { $_.lane -ceq $lane })[0]
        Assert ($record.validation -ceq 'success') "Complete $lane real validator evidence was lost."
    }
    $prefixRecord = @($scale.records | Where-Object { $_.lane -ceq 'ui-scale-prefix' })[0]
    $metric = @($prefixRecord.measurements.metrics | Where-Object { $_.name -ceq 'note-durability-normal-executable' })[0]
    Assert ($metric.value -eq 500 -and $metric.samples.Count -eq 21 -and $metric.samples[-1] -eq 700) 'Rich original p95/raw sample inputs were changed.'
    $allScaleArtifacts = $global:LaneHealthFixture.artifacts
    $prefixOnlyArtifacts = @($allScaleArtifacts | Where-Object { $_.name -clike 'ui-scale-prefix-*' })
    $downloadedNote = Join-Path $evidence "ui-scale-prefix-$($run.head_sha)-51-1\$($rich.runName)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-normal-executable.json"
    $goalNoteOriginal = Get-Content $downloadedNote -Raw
    $global:LaneHealthFixture.artifacts = $prefixOnlyArtifacts
    try {
        $goalNote = $goalNoteOriginal | ConvertFrom-Json -AsHashtable
        $goalNote.localDurability.samplesMs = @(400) * 19 + @(1030.138, 1202.2564)
        $goalNote.localDurability.p95Ms = 1030.138
        $goalNote.localDurability.goalMet = $false
        $goalNote | ConvertTo-Json -Depth 12 | Set-Content $downloadedNote
        $goalObservation = Observe -TimingPolicyPreview -HistoryRemote $emptyRemote
        $goalPrefix = @($goalObservation.records | Where-Object { $_.lane -ceq 'ui-scale-prefix' })[0]
        $goalPreview = $goalPrefix.policyPreview.metrics.'note-durability-normal-executable'
        Assert ($goalPreview.health -ceq 'yellow' -and $goalPreview.relativeHealth -ceq 'unbaselined' -and
            $null -eq $goalPreview.reference -and $goalPrefix.validation -ceq 'success' -and
            !$goalPrefix.policyPreview.blocking -and $goalPrefix.policyPreview.promotion -ceq 'disabled' -and
            $goalObservation.summary.Contains('1030.138') -and $goalObservation.summary.Contains('1000')) `
            'The actual1030.138ms goal miss disappeared without a comparator or changed original1050ms acceptance.'
        $goalNote.localDurability.samplesMs = @(400) * 19 + @(1051, 1202.2564)
        $goalNote.localDurability.p95Ms = 1051
        $goalNote | ConvertTo-Json -Depth 12 | Set-Content $downloadedNote
        $hardJob = @($global:LaneHealthFixture.jobs | Where-Object { $_.name -ceq 'Rich combined normal and held-export saves' })[0]
        $hardJob.conclusion = 'failure'
        try {
            $hardM = Get-ScaleHealthMeasurement @{ lane = 'ui-scale-prefix'; kind = 'ui-scale-prefix' } @{
                'ui-scale-prefix' = @{ directory = (Join-Path $evidence "ui-scale-prefix-$($run.head_sha)-51-1"); candidate = $run.head_sha }
            } $run 'rich-scale-original-v1'
            $hardPrefix = @{ recordType = 'lane-health'; lane = 'ui-scale-prefix'; validation = 'failure'; measurements = $hardM.measurements }
            Set-TimingPolicyPreview $hardPrefix @{ tip = $null; records = @() } 'ci-timing-preview-v1'
            $hardPreview = $hardPrefix.policyPreview.metrics.'note-durability-normal-executable'
            Assert ($hardPreview.health -ceq 'red' -and $hardPreview.relativeHealth -ceq 'unbaselined' -and
                $null -eq $hardPreview.reference -and $hardPreview.headroom -eq -1 -and
                $hardPrefix.validation -ceq 'failure' -and !$hardPrefix.policyPreview.blocking) `
                'An absolute1050ms violation was hidden by goal yellow or missing comparison evidence.'
        } finally { $hardJob.conclusion = 'success' }
    } finally { $goalNoteOriginal | Set-Content $downloadedNote }
    $amendedJob = @($global:LaneHealthFixture.jobs | Where-Object { $_.name -ceq 'Rich combined normal and held-export saves' })[0]
    $prefixArtifact = Join-Path $evidence "ui-scale-prefix-$($run.head_sha)-51-1"
    $prefixDescriptor = @{ lane = 'ui-scale-prefix'; kind = 'ui-scale-prefix' }
    $prefixEvidenceMap = @{ 'ui-scale-prefix' = @{ directory = $prefixArtifact; candidate = $run.head_sha } }
    $emptyHistoryObject = @{ tip = $null; records = @() }
    foreach ($phase in @('normal-executable', 'background-export')) {
        $amendedPath = Join-Path $prefixArtifact "$($rich.runName)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json"
        $amendedOriginal = Get-Content $amendedPath -Raw
        try {
            foreach ($case in @(
                @{ value = 1000; health = 'unbaselined'; absolute = 'satisfied'; originalValidation = 'success' },
                @{ value = 1030.138; health = 'yellow'; absolute = 'satisfied'; originalValidation = 'success' },
                @{ value = 1051; health = 'yellow'; absolute = 'satisfied'; originalValidation = 'failure' },
                @{ value = 1500; health = 'yellow'; absolute = 'satisfied'; originalValidation = 'failure' },
                @{ value = 1500.1; health = 'red'; absolute = 'violated'; originalValidation = 'failure' }
            )) {
                $amended = $amendedOriginal | ConvertFrom-Json -AsHashtable
                $amended.localDurability.samplesMs = @(400) * 19 + @($case.value, 1600)
                $amended.localDurability.p95Ms = $case.value
                $amended.localDurability.goalMet = $case.value -le 1000
                $amended | ConvertTo-Json -Depth 12 | Set-Content $amendedPath
                $amendedJob.conclusion = $case.originalValidation
                $m = Get-ScaleHealthMeasurement $prefixDescriptor $prefixEvidenceMap $run 'rich-scale-original-v1'
                $amendedPrefix = @{
                    recordType = 'lane-health'; lane = 'ui-scale-prefix'
                    validation = if ($case.originalValidation -ceq 'success') { $m.validation } else { $case.originalValidation }
                    measurements = $m.measurements
                }
                Set-TimingPolicyPreview $amendedPrefix $emptyHistoryObject 'ci-timing-preview-v2'
                $amendedPreview = $amendedPrefix.policyPreview.metrics["note-durability-$phase"]
                Assert ($amendedPreview.health -ceq $case.health -and
                    $amendedPreview.absoluteRequirement -ceq $case.absolute -and
                    $amendedPreview.goal -eq 1000 -and $amendedPreview.hardLimit -eq 1500 -and
                    $amendedPreview.originalLimit -eq 1050 -and
                    $amendedPreview.relativeHealth -ceq 'unbaselined' -and $null -eq $amendedPreview.reference -and
                    $amendedPrefix.validation -ceq $case.originalValidation -and
                    $amendedPrefix.policyPreview.version -ceq 'ci-timing-preview-v2' -and
                    $amendedPrefix.policyPreview.approval -ceq 'approved' -and
                    $amendedPrefix.policyPreview.prefixWatchdogMinutes -eq 30 -and
                    $amendedPrefix.policyPreview.prefixSafetySeconds -eq 900 -and
                    !$amendedPrefix.policyPreview.blocking -and $amendedPrefix.policyPreview.promotion -ceq 'disabled') `
                    "Amended $phase policy disagrees at$($case.value)ms or rewrites original1050ms validation."
            }
        } finally {
            $amendedOriginal | Set-Content $amendedPath
            $amendedJob.conclusion = 'success'
        }
    }
    $wrongAttemptNote = Get-Content $downloadedNote -Raw | ConvertFrom-Json -AsHashtable
    $wrongAttemptNote.runAttempt = '2'
    $wrongAttemptNote | ConvertTo-Json -Depth 12 | Set-Content $downloadedNote
    $staleValidation = 'success'
    try { $staleValidation = (Get-ScaleHealthMeasurement $prefixDescriptor $prefixEvidenceMap $run 'rich-scale-original-v1').validation }
    catch { $staleValidation = 'incomplete' }
    Assert ($staleValidation -ceq 'incomplete') 'A rich metric from a different attempt was attributed to the current worker.'
    $wrongAttemptNote.runAttempt = '1'
    $wrongAttemptNote | ConvertTo-Json -Depth 12 | Set-Content $downloadedNote
    $originalPrefixText = Get-Content (Join-Path $prefixArtifact 'result.json') -Raw
    $partialReport = $originalPrefixText | ConvertFrom-Json -AsHashtable
    $partialReport.outcome = 'timed_out'; $partialReport.observedOutcome = 'timed_out'
    $partialReport.failure = 'Shared execution budget exhausted'; $partialReport.executionSeconds = 661
    $partialReport.startedAt = [DateTimeOffset]::UtcNow.AddSeconds(-662).ToString('O')
    $partialReport.completedAt = [DateTimeOffset]::UtcNow.AddSeconds(-1).ToString('O')
    $partialReport | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $prefixArtifact 'result.json')
    Copy-Item (Join-Path $prefixArtifact 'result.json') (Join-Path $prefixArtifact "$($rich.runName)\result.json") -Force
    $partialBinding = Join-Path $prefixArtifact "$($rich.runName)\handoff\handoff.json"
    Remove-Item -LiteralPath $partialBinding
    $prefixJob = @($global:LaneHealthFixture.jobs | Where-Object { $_.name -ceq 'Rich combined normal and held-export saves' })[0]
    $prefixJob.conclusion = 'failure'
    $partial = Observe -HistoryRemote $emptyRemote
    $partialPrefix = @($partial.records | Where-Object { $_.lane -ceq 'ui-scale-prefix' })[0]
    Assert ($partialPrefix.validation -ceq 'failure' -and $partialPrefix.measurements.executionSeconds -eq 661 -and
        @($partialPrefix.measurements.metrics | Where-Object { $_.name -ceq 'note-durability-normal-executable' })[0].value -eq 500 -and
        $partial.summary.Contains('handoff unavailable')) 'An interrupted prefix lost safe prior measurements or fabricated complete handoff proof.'
    $originalPrefixText | Set-Content (Join-Path $prefixArtifact 'result.json')
    Copy-Item (Join-Path $prefixArtifact 'result.json') (Join-Path $prefixArtifact "$($rich.runName)\result.json") -Force
    Copy-Item (Join-Path $rich.prefix "$($rich.runName)\handoff\handoff.json") $partialBinding
    $prefixJob.conclusion = 'success'
    $unionArtifact = Join-Path $evidence "ui-scale-$($run.head_sha)-51-1"
    Remove-Item (Join-Path $unionArtifact "$((Get-Content (Join-Path $union 'result.json') -Raw | ConvertFrom-Json).runDirectory)\tail\$($rich.runName)\handoff-received.json")
    $unionRecord = Get-ScaleHealthMeasurement @{ lane = 'ui-scale'; kind = 'ui-scale' } @{
        'ui-scale' = @{ directory = $unionArtifact; candidate = $run.head_sha }
    } $run 'rich-scale-original-v1'
    Assert ($unionRecord.validation -ceq 'incomplete') 'A green union artifact substituted for actual complete prefix-to-tail proof.'
    $global:LaneHealthFixture.artifacts = $allScaleArtifacts
    $global:LaneHealthFixture.activePolicy = $true
    $active = New-UiScaleUnionFixture (Join-Path $fixture 'active') $run.head_sha '51' '1' -TimingPolicyVersion ci-timing-v2
    foreach ($phase in @('normal-executable', 'background-export')) {
        $path = Join-Path $active.prefix "$($active.runName)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json"
        $note = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $note.localDurability.samplesMs = @(400) * 19 + @(1030.138, 1600)
        $note.localDurability.p95Ms = 1030.138; $note.localDurability.goalMet = $false
        $note | ConvertTo-Json -Depth 12 | Set-Content $path
    }
    $activeUnion = Join-Path $fixture 'active-union'
    & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $active.prefix -TailDirectory $active.tail `
        -ExpectedRevision $run.head_sha -RunId 51 -RunAttempt 1 -ResultsDirectory $activeUnion -ExpectedPolicyVersion ci-timing-v2 -ExpectedTypingVersion rich-note-original-v1
    foreach ($item in @(@('ui-scale-prefix', $active.prefix), @('ui-scale-tail', $active.tail), @('ui-scale', $activeUnion))) {
        $destination = Join-Path $evidence "$($item[0])-$($run.head_sha)-51-1"
        Remove-Item -LiteralPath $destination -Recurse -Force
        Copy-DirectoryFast $item[1] $destination
    }
    $scaleRemote = Join-Path $fixture 'scale-history.git'
    New-EmptyBareRepo $scaleRemote
    $activeObservation = Observe -Publish -HistoryRemote $scaleRemote
    $activePrefix = @($activeObservation.records | Where-Object { $_.lane -ceq 'ui-scale-prefix' })[0]
    Assert ($activePrefix.validation -ceq 'success' -and $activePrefix.timingEvaluation.health -ceq 'yellow' -and
        !$activePrefix.timingEvaluation.blocking -and $activePrefix.originalPolicy -ceq 'ci-timing-v2' -and
        $activePrefix.measurements.ceilingSeconds -eq 900 -and
        $activePrefix.timingEvaluation.metrics.'note-durability-background-export'.hardLimit -eq 1500 -and
        $activeObservation.summary.Contains('APPROVED AND ENFORCED')) `
        'Source-bound current runner evidence failed activation or suppressed unbaselined1030ms yellow.'
    $originalReports = @{}
    foreach ($worker in @('prefix', 'tail')) {
        $directory = Join-Path $evidence "ui-scale-$worker-$($run.head_sha)-51-1"
        $path = Join-Path $directory 'result.json'
        $text = Get-Content $path -Raw
        $data = $text | ConvertFrom-Json -AsHashtable -Depth 30
        $originalReports[$directory] = @{ text = $text; runDirectory = $data.runDirectory }
        $data.configuration.native.version = 'unknown'; $data.configuration.native.sourceId = 'unknown'
        $data | ConvertTo-Json -Depth 30 | Set-Content $path
        $data | ConvertTo-Json -Depth 30 | Set-Content (Join-Path $directory "$($data.runDirectory)\result.json")
    }
    $global:LaneHealthFixture.artifacts = @($allScaleArtifacts | Where-Object { $_.name -clike 'ui-scale-prefix-*' -or $_.name -clike 'ui-scale-tail-*' })
    try {
        $unknownNative = Observe -HistoryRemote $scaleRemote
        foreach ($worker in @('prefix', 'tail')) {
            $record = @($unknownNative.records | Where-Object { $_.lane -ceq "ui-scale-$worker" })[0]
            Assert ($record.validation -ceq 'success' -and $null -eq $record.seriesKey -and $null -eq $record.reference -and
                !$record.timingEvaluation.blocking -and $record.timingEvaluation.eligibility -ceq 'inconclusive' -and
                @($record.diagnostics | Where-Object { $_ -clike '*native*binding*' }).Count -gt 0) `
                'Required standalone lane reporting treated unknown native identity as comparable or failed intact work.'
        }
    } finally {
        $global:LaneHealthFixture.artifacts = $allScaleArtifacts
        foreach ($directory in $originalReports.Keys) {
            $original = $originalReports[$directory]
            $original.text | Set-Content (Join-Path $directory 'result.json')
            $original.text | Set-Content (Join-Path $directory "$($original.runDirectory)\result.json")
        }
    }
    $global:LaneHealthFixture.sourceUnavailable = $true
    $global:LaneHealthFixture.artifacts = $prefixOnlyArtifacts
    try {
        $unverified = Observe -HistoryRemote $emptyRemote
    } finally { $global:LaneHealthFixture.artifacts = $allScaleArtifacts }
    $unverifiedPrefix = @($unverified.records | Where-Object { $_.lane -ceq 'ui-scale-prefix' })[0]
    Assert ($unverifiedPrefix.validation -ceq 'incomplete' -and $null -eq $unverifiedPrefix.effectivePolicyVersion -and
        $null -eq $unverifiedPrefix.measurements -and $unverified.summary.Contains('Source policy unverified')) `
        'An unavailable source policy let artifact metadata grant current acceptance or lost the attempt record.'
    $global:LaneHealthFixture.sourceUnavailable = $false
    $scopedJobs = $global:LaneHealthFixture.jobs
    $scopedRemote = $remote
    $scopedPath = $run.path; $scopedEvent = $run.event
    $prefixPath = Join-Path $evidence "ui-scale-prefix-$($run.head_sha)-51-1\result.json"
    $scopedPrefix = Get-Content $prefixPath -Raw | ConvertFrom-Json
    $scopedPrefix.executionSeconds = 661
    $scopedPrefix.startedAt = [DateTimeOffset]::UtcNow.AddMinutes(-12).ToString('O')
    $scopedPrefix.completedAt = ([DateTimeOffset]$scopedPrefix.startedAt).AddSeconds(661).ToString('O')
    $scopedPrefix | ConvertTo-Json -Depth 12 | Set-Content $prefixPath
    $scopedPrefix | ConvertTo-Json -Depth 12 | Set-Content (Join-Path (Split-Path $prefixPath) "$($scopedPrefix.runDirectory)\result.json")
    $remote = Join-Path $fixture 'scoped-release.git'
    New-EmptyBareRepo $remote
    $run.path = '.github/workflows/release.yml'; $run.event = 'workflow_run'
    $scopedJobsList = @()
    foreach ($scope in @('scale', 'renewal-scale')) {
        $scopedJob = @{} + $amendedJob
        $scopedJob.id = 300 + $scopedJobsList.Count
        $scopedJob.name = "$scope / Rich combined normal and held-export saves"
        $scopedJobsList += $scopedJob
    }
    $global:LaneHealthFixture.jobs = $scopedJobsList
    $global:LaneHealthFixture.artifacts = $prefixOnlyArtifacts
    $scoped = Observe -Publish
    foreach ($scope in @('scale', 'renewal-scale')) {
        $scopedRecord = @($scoped.records | Where-Object { $_.lane -ceq "$scope-ui-scale-prefix" })[0]
        Assert ($scopedRecord.validation -ceq 'success' -and !$scopedRecord.timingEvaluation.blocking -and
            $scopedRecord.timingEvaluation.health -ceq 'yellow' -and $scopedRecord.measurements.executionSeconds -eq 661 -and
            $scopedRecord.measurements.ceilingSeconds -eq 900 -and
            $scopedRecord.timingEvaluation.metrics.'note-durability-background-export'.hardLimit -eq 1500) `
            'Scoped release/renewal names changed prefix900s safety or rich1500ms hard policy during collection/evaluation/publication.'
    }
    $global:LaneHealthFixture.artifacts = $allScaleArtifacts
    $global:LaneHealthFixture.jobs = $scopedJobs; $run.path = $scopedPath; $run.event = $scopedEvent; $remote = $scopedRemote
    $global:LaneHealthFixture.activePolicy = $false
    $run.path = '.github/workflows/installer-verification.yml'
    $run.event = 'workflow_dispatch'
    $installerName = 'isolated-installer-evidence-1'
    $installerDirectory = Join-Path $evidence $installerName
    New-Item -ItemType Directory -Path $installerDirectory | Out-Null
    @{ result = 'passed'; sourceCommit = $run.head_sha; runId = '51'; runAttempt = '1'; executionSeconds = 200
        os = @{ description = 'Windows Server'; windows11Client = $false; coverageLimit = 'Hosted Server is not Windows 11 client evidence.' }
        trustLimitations = 'Unsigned fixture installers; not publisher trust or production signing.'
    } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $installerDirectory 'result.json')
    $global:LaneHealthFixture.jobs = @(@{ id = 120; name = 'Isolated Windows installer lifecycle'; status = 'completed'; conclusion = 'success'
        started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:05:00Z'; steps = @() })
    $global:LaneHealthFixture.artifacts = @(@{ id = 220; name = $installerName; expired = $false
        expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('b' * 64); workflow_run = @{ id = 51; head_sha = $run.head_sha } })
    $installer = Observe -HistoryRemote $emptyRemote
    Assert ($installer.records[0].validation -ceq 'success' -and $installer.records[0].measurements.executionSeconds -eq 200 -and
        $installer.summary.Contains('not Windows 11') -and $installer.summary.Contains('Unsigned fixture')) "Installer lost its actual platform/trust boundary: $($installer.summary)"
    $run.path = '.github/workflows/release.yml'
    $run.event = 'workflow_run'
    $global:LaneHealthFixture.jobs = @(
        @{ id = 121; name = 'plan'; status = 'completed'; conclusion = 'success'
            started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:00:10Z'; steps = @() },
        @{ id = 122; name = 'publish'; status = 'completed'; conclusion = 'skipped'
            started_at = '2026-11-25T10:00:01Z'; completed_at = '2026-11-25T10:00:00Z'; steps = @() }
    )
    $global:LaneHealthFixture.artifacts = @()
    $release = Observe -HistoryRemote $emptyRemote
    $publication = @($release.records | Where-Object { $_.lane -ceq 'release-publish' })[0]
    Assert ($publication.validation -ceq 'skipped' -and $null -eq $publication.measurements -and
        $null -eq $publication.hosted.seconds -and !$publication.hosted.clockValid -and
        $release.summary.Contains('no-ops are not executed scale')) 'Release no-op or invalid skip clocks fabricated verification.'

    # Scheduled release.yml pure no-op sweep must skip durable ci-health-data publication,
    # while executed publish / renew-metadata or any failing/cancelled job still publishes durable records!
    $sweepRemote = Join-Path $fixture 'release-sweep-health.git'
    New-EmptyBareRepo $sweepRemote
    $savedRunConclusion = if ($run.ContainsKey('conclusion')) { $run.conclusion } else { $null }
    try {
        $run.path = '.github/workflows/release.yml'
        $run.event = 'schedule'
        $run.conclusion = 'success'
        $run.run_attempt = 1
        $global:LaneHealthFixture.artifacts = @()
        $global:LaneHealthFixture.jobs = @(
            @{ id = 131; name = 'plan'; status = 'completed'; conclusion = 'success'
                started_at = '2026-11-25T09:17:00Z'; completed_at = '2026-11-25T09:17:10Z'; steps = @() },
            @{ id = 132; name = 'publish'; status = 'completed'; conclusion = 'skipped'
                started_at = '2026-11-25T09:17:11Z'; completed_at = '2026-11-25T09:17:10Z'; steps = @() },
            @{ id = 133; name = 'renewal-plan'; status = 'completed'; conclusion = 'success'
                started_at = '2026-11-25T09:17:12Z'; completed_at = '2026-11-25T09:17:20Z'; steps = @() },
            @{ id = 134; name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped'
                started_at = '2026-11-25T09:17:21Z'; completed_at = '2026-11-25T09:17:20Z'; steps = @() }
        )
        $noopSweep = Observe -Publish -HistoryRemote $sweepRemote
        $noopRef = (& git --git-dir=$sweepRemote show-ref --heads refs/heads/ci-health-data 2>$null)
        Assert (!$noopRef -and $noopSweep.summary.Contains('no-op scheduled release.yml sweep')) `
            "Pure no-op scheduled release.yml sweep must skip durable ci-health-data publication and record an explicit summary note.`nSummary:`n$($noopSweep.summary)"

        # When renew-metadata executes, durable lane-health records MUST still be published!
        $run.run_attempt = 2
        $global:LaneHealthFixture.jobs[3].conclusion = 'success'
        $global:LaneHealthFixture.jobs[3].completed_at = '2026-11-25T09:18:00Z'
        $null = Observe -Publish -HistoryRemote $sweepRemote
        $afterRenewCount = [int](git --git-dir=$sweepRemote rev-list --count refs/heads/ci-health-data)
        Assert ($afterRenewCount -eq 1) 'Scheduled release.yml sweep executing renew-metadata failed to publish durable lane-health records.'

        # When publish executes, durable lane-health records MUST still be published!
        $run.run_attempt = 3
        $global:LaneHealthFixture.jobs[1].conclusion = 'success'
        $global:LaneHealthFixture.jobs[1].completed_at = '2026-11-25T09:18:30Z'
        $global:LaneHealthFixture.jobs[2].conclusion = 'skipped'
        $global:LaneHealthFixture.jobs[3].conclusion = 'skipped'
        $null = Observe -Publish -HistoryRemote $sweepRemote
        $afterPublishCount = [int](git --git-dir=$sweepRemote rev-list --count refs/heads/ci-health-data)
        Assert ($afterPublishCount -eq 2) 'Scheduled release.yml sweep executing publish failed to publish durable lane-health records.'

        # When plan fails (even with publish/renew-metadata skipped), durable lane-health records MUST still be published!
        $run.run_attempt = 4
        $run.conclusion = 'failure'
        $global:LaneHealthFixture.jobs[0].conclusion = 'failure'
        $global:LaneHealthFixture.jobs[1].conclusion = 'skipped'
        $global:LaneHealthFixture.jobs[2].conclusion = 'success'
        $global:LaneHealthFixture.jobs[3].conclusion = 'skipped'
        $null = Observe -Publish -HistoryRemote $sweepRemote
        $afterFailureCount = [int](git --git-dir=$sweepRemote rev-list --count refs/heads/ci-health-data)
        Assert ($afterFailureCount -eq 3) 'Failed scheduled release.yml sweep failed to publish durable lane-health records.'

        # Manual workflow_dispatch release.yml run on main must be cleanly observed in observations/ under -PublishObservations
        # without breaking or writing into qualified lanes/ history!
        $run.event = 'workflow_dispatch'
        $run.conclusion = 'success'
        $run.run_attempt = 5
        $global:LaneHealthFixture.jobs = @(
            @{ id = 141; name = 'plan'; status = 'completed'; conclusion = 'success'
                started_at = '2026-11-25T11:00:00Z'; completed_at = '2026-11-25T11:00:10Z'; steps = @() },
            @{ id = 142; name = 'publish'; status = 'completed'; conclusion = 'success'
                started_at = '2026-11-25T11:00:11Z'; completed_at = '2026-11-25T11:02:00Z'; steps = @() },
            @{ id = 143; name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped'
                started_at = '2026-11-25T11:02:01Z'; completed_at = '2026-11-25T11:02:00Z'; steps = @() },
            @{ id = 144; name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped'
                started_at = '2026-11-25T11:02:01Z'; completed_at = '2026-11-25T11:02:00Z'; steps = @() }
        )
        $manualDispObs = Observe -PublishObservations -HistoryRemote $sweepRemote
        $manualPlanRec = @($manualDispObs.records | Where-Object { $_.lane -ceq 'release-plan' })[0]
        $manualPubRec = @($manualDispObs.records | Where-Object { $_.lane -ceq 'release-publish' })[0]
        $manualPaths = @(git --git-dir=$sweepRemote ls-tree -r --name-only refs/heads/ci-health-data)
        Assert ($manualPlanRec.recordType -ceq 'lane-observation' -and $manualPlanRec.authority -ceq 'trusted-controller-observation' -and
            $manualPlanRec.sourceEvent -ceq 'workflow_dispatch' -and !$manualPlanRec.baselineEligible -and !$manualPlanRec.comparisonInputEligible -and
            $manualPubRec.validation -ceq 'success' -and
            ($manualPaths -ccontains 'observations/51/5/release-plan.json') -and
            ($manualPaths -ccontains 'observations/51/5/release-publish.json') -and
            !($manualPaths -ccontains 'lanes/51/5/release-publish.json')) `
            'Manual workflow_dispatch release.yml run was not cleanly observed under observations/ without entering qualified lanes/ history.'
    } finally {
        $run.run_attempt = 1
        if ($null -eq $savedRunConclusion) { $run.Remove('conclusion') } else { $run.conclusion = $savedRunConclusion }
    }
    $run.path = '.github/workflows/release-verification.yml'; $run.event = 'workflow_dispatch'
    $rehearsalName = "secret-free-release-evidence-$($run.head_sha)-51-1"
    $rehearsalDirectory = Join-Path $evidence $rehearsalName
    New-Item -ItemType Directory -Path $rehearsalDirectory | Out-Null
    $rehearsalResult = @{ outcome = 'success'; revision = $run.head_sha; verificationRunId = 51; runAttempt = '1'
        productionPublication = $false; installationExecuted = $false; ephemeralSigningOnly = $true
        productionTrustIsolation = $true; metadataRenewalVerified = $true }
    $rehearsalResult | ConvertTo-Json | Set-Content (Join-Path $rehearsalDirectory 'result.json')
    $global:LaneHealthFixture.jobs = @(@{ id = 123; name = 'package'; status = 'completed'; conclusion = 'success'
        started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:05:00Z'; steps = @() })
    $global:LaneHealthFixture.artifacts = @(@{ id = 223; name = $rehearsalName; expired = $false
        expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('b' * 64); workflow_run = @{ id = 51; head_sha = $run.head_sha } })
    $rehearsal = Observe -HistoryRemote $emptyRemote
    Assert ($rehearsal.records[0].validation -ceq 'success' -and $rehearsal.summary.Contains('not production publication')) 'A rehearsal lost its explicit non-production scope.'
    $rehearsalResult.runAttempt = '2'
    $rehearsalResult | ConvertTo-Json | Set-Content (Join-Path $rehearsalDirectory 'result.json')
    $staleRehearsalRejected = $false
    try {
        $null = Get-LifecycleHealthMeasurement @{ lane = 'rehearsal-package'; kind = 'rehearsal' } @{
            'rehearsal-package' = @{ directory = $rehearsalDirectory; candidate = $run.head_sha }
        } $run
    } catch { $staleRehearsalRejected = $true }
    Assert $staleRehearsalRejected 'A stale rehearsal result became fresh acceptance.'
    # Two-tier rehearsal schema: rehearsalRunId/rehearsalRunAttempt bind the rehearsal run while
    # verificationRunId/verificationRunAttempt identify the separate upstream diagnostic Main validation run.
    $twoTierRehearsal = @{
        outcome = 'success'; revision = $run.head_sha
        rehearsalRunId = 51; rehearsalRunAttempt = 1
        verificationRunId = 905; verificationRunAttempt = 1
        scaleExecutedInRehearsal = $false; authoritative = $false; productionQualified = $false
        productionPublication = $false; installationExecuted = $false; ephemeralSigningOnly = $true
        productionTrustIsolation = $true; metadataRenewalVerified = $true
    }
    $twoTierRehearsal | ConvertTo-Json | Set-Content (Join-Path $rehearsalDirectory 'result.json')
    $twoTierObserved = Observe -HistoryRemote $emptyRemote
    Assert ($twoTierObserved.records[0].validation -ceq 'success' -and $twoTierObserved.summary.Contains('not production publication')) `
        'Two-tier rehearsal result with rehearsalRunId/rehearsalRunAttempt and distinct upstream verificationRunId was rejected by lane health.'
    foreach ($badCase in @(
        @{ field = 'rehearsalRunId'; val = 52; msg = 'wrong rehearsalRunId' },
        @{ field = 'rehearsalRunAttempt'; val = 2; msg = 'stale rehearsalRunAttempt' },
        @{ field = 'verificationRunId'; val = 0; msg = 'missing/zero upstream verificationRunId' },
        @{ field = 'scaleExecutedInRehearsal'; val = $true; msg = 'rehearsal reporting scale execution' },
        @{ field = 'scaleExecutedInRehearsal'; remove = $true; msg = 'missing scaleExecutedInRehearsal flag' },
        @{ field = 'authoritative'; remove = $true; msg = 'missing authoritative flag' },
        @{ field = 'productionQualified'; remove = $true; msg = 'missing productionQualified flag' }
    )) {
        $mut = $twoTierRehearsal.Clone()
        if ($badCase.ContainsKey('remove') -and $badCase.remove) { $null = $mut.Remove($badCase.field) }
        else { $mut[$badCase.field] = $badCase.val }
        $mut | ConvertTo-Json | Set-Content (Join-Path $rehearsalDirectory 'result.json')
        $badRejected = $false
        try {
            $null = Get-LifecycleHealthMeasurement @{ lane = 'rehearsal-package'; kind = 'rehearsal' } @{
                'rehearsal-package' = @{ directory = $rehearsalDirectory; candidate = $run.head_sha }
            } $run
        } catch { $badRejected = $true }
        Assert $badRejected "Two-tier rehearsal accepted $($badCase.msg)."
    }
    $run.path = '.github/workflows/ci.yml'; $run.event = 'push'; $run.run_attempt = 2; $run.head_sha = 'f' * 40
    $secondCore = Join-Path $evidence 'core-attempt-2'
    Copy-Item -LiteralPath $core -Destination $secondCore -Recurse
    $execution.revision = $run.head_sha; $execution.runAttempt = '2'; $execution.executionSeconds = 150
    $execution.finishedAt = '2026-11-25T10:02:30Z'; $execution.complete = $false; $execution.outcome = 'failure'
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $secondCore 'execution.json')
    '<TestRun><Results><UnitTestResult testName="Real.workflow" outcome="Failed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="0" failed="1" notExecuted="0" /></ResultSummary></TestRun>' |
        Set-Content (Join-Path $secondCore 'result.trx')
    $coreJob = @{ id = 101; name = 'Core and view models'; status = 'completed'; conclusion = 'failure'; steps = @()
        started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:05:00Z' }
    $coreArtifact = @{ id = 201; name = 'core-attempt-2'; expired = $false; expires_at = '2099-01-01T00:00:00Z'
        digest = 'sha256:' + ('b' * 64); workflow_run = @{ id = 51; head_sha = $run.head_sha } }
    $global:LaneHealthFixture.jobs = @($coreJob); $global:LaneHealthFixture.artifacts = @($coreArtifact)
    $failedAttempt = Observe
    Add-HealthRecordsFast $remote $failedAttempt.records 'Record core attempt 2 failure'
    $failedCore = @($failedAttempt.records | Where-Object { $_.lane -ceq 'core' })[0]
    Assert ($failedCore.validation -ceq 'failure' -and $failedCore.tests.failed -eq 1 -and
        $failedCore.reference.revision -ceq ('a' * 40) -and $failedCore.reference.deltaSeconds -eq 30) 'Failed attempt lost its real tests or descriptive non-self comparison.'
    $run.run_attempt = 3; $coreJob.conclusion = 'success'; $coreArtifact.name = 'core-attempt-3'
    $thirdCore = Join-Path $evidence 'core-attempt-3'
    Copy-Item -LiteralPath $core -Destination $thirdCore -Recurse
    $execution.runAttempt = '3'; $execution.complete = $true; $execution.outcome = 'success'
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $thirdCore 'execution.json')
    $recovered = Observe
    Add-HealthRecordsFast $remote $recovered.records 'Record core attempt 3 recovery'
    $recoveredCore = @($recovered.records | Where-Object { $_.lane -ceq 'core' })[0]
    Assert ($recoveredCore.validation -ceq 'success' -and $recoveredCore.reference.revision -ceq ('a' * 40) -and
        $recoveredCore.reliability.attempts -eq 3 -and $recoveredCore.reliability.failure -eq 1 -and
        $recoveredCore.recent[0].validation -ceq 'failure') 'A successful rerun erased earlier failure history or became its own reference.'
    $run.run_attempt = 4; $coreJob.conclusion = 'cancelled'; $global:LaneHealthFixture.artifacts = @()
    $cancelled = Observe
    Add-HealthRecordsFast $remote $cancelled.records 'Record core attempt 4 cancellation'
    $cancelledCore = @($cancelled.records | Where-Object { $_.lane -ceq 'core' })[0]
    Assert ($cancelledCore.validation -ceq 'cancelled' -and $null -eq $cancelledCore.measurements -and
        $cancelledCore.reliability.attempts -eq 4 -and $cancelledCore.reliability.failureRatePercent -eq 25) 'Cancellation fabricated measurements or normalized all-attempt reliability.'
    $run.event = 'pull_request'; $run.head_repository.full_name = 'attacker/fork'
    Rejects { Observe -Publish } 'A fork acquired authoritative history access.'
    $run.run_attempt = 5; $run.head_branch = 'feature'; $run.head_sha = '1' * 40; $coreJob.conclusion = 'success'
    $mergeRevision = '3' * 40
    $run.repository = @{ id = 7 }; $run.head_repository.id = 8
    $run.pull_requests = @(@{ number = 42; head = @{ sha = $run.head_sha; repo = @{ id = 8 } }
        base = @{ sha = 'a' * 40; repo = @{ id = 7 } } })
    $run.referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/scale-verification.yml@$mergeRevision"
        ref = 'refs/pull/42/merge'; sha = $mergeRevision })
    $fifthCore = Join-Path $evidence 'core-attempt-5'
    Copy-Item -LiteralPath $core -Destination $fifthCore -Recurse
    $execution.revision = $mergeRevision; $execution.runAttempt = '5'; $execution.complete = $true
    $execution.outcome = 'success'; $execution.executionSeconds = 120; $execution.finishedAt = '2026-11-25T10:02:40Z'
    $execution.baselineEligible = $true; $execution.comparisonInputEligible = $true
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $fifthCore 'execution.json')
    "'candidate code must not execute' | Set-Content '$fixture\candidate-executed.txt'" |
        Set-Content (Join-Path $fifthCore 'candidate.ps1')
    $coreArtifact.name = 'core-attempt-5'; $coreArtifact.workflow_run.head_sha = $run.head_sha
    $global:LaneHealthFixture.artifacts = @($coreArtifact)
    $unqualified = Observe -PublishObservations
    $unqualifiedCore = @($unqualified.records | Where-Object { $_.lane -ceq 'core' })[0]
    $savedUnqualified = (git --git-dir=$remote show refs/heads/ci-health-data:observations/51/5/core.json) -join "`n" | ConvertFrom-Json -AsHashtable
    Assert (!$savedUnqualified.baselineEligible -and !$savedUnqualified.comparisonInputEligible -and
        $savedUnqualified.authority -ceq 'trusted-controller-observation' -and
        $savedUnqualified.validation -ceq 'success' -and !(Test-Path (Join-Path $fixture 'candidate-executed.txt'))) 'Candidate eligibility claims acquired authority or executable access.'
    Assert ($unqualified.summary.Contains('baseline-ineligible') -and $unqualifiedCore.reference.revision -ceq ('f' * 40)) 'Separate observation eligibility or a qualified reference was lost.'
    $oldEnvironment = @{}
    foreach ($name in @('GITHUB_ACTIONS', 'GITHUB_REPOSITORY', 'GITHUB_RUN_ID', 'HEALTH_CONTROLLER_REVISION')) {
        $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    try {
        $env:GITHUB_ACTIONS = 'true'; $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
        $env:GITHUB_RUN_ID = '999'; $env:HEALTH_CONTROLLER_REVISION = (git -C $root rev-parse HEAD).Trim()
        $global:LaneHealthFixture.controller = @{ path = '.github/workflows/ci.yml'; event = 'pull_request'
            head_branch = 'feature'; head_sha = $env:HEALTH_CONTROLLER_REVISION; head_repository = @{ full_name = 'attacker/fork' } }
        $before = (git --git-dir=$remote rev-parse refs/heads/ci-health-data).Trim()
        Rejects {
            & "$root\eng\Invoke-LaneHealth.ps1" -RunId 51 -RunAttempt 5 -HistoryRemote $remote `
                -WorkingDirectory (Join-Path $fixture 'unauthorized-controller') -PublishObservations
        } 'Candidate/fork code impersonated the trusted observation writer.'
        Assert ((git --git-dir=$remote rev-parse refs/heads/ci-health-data).Trim() -ceq $before) 'Rejected controller altered durable history.'
    } finally {
        foreach ($name in $oldEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name]) }
    }
    $run.event = 'push'; $run.head_repository.full_name = 'geevensingh/org-explorer'; $run.head_branch = 'main'
    $run.run_attempt = 6; $run.head_sha = '2' * 40
    $sixthCore = Join-Path $evidence 'core-attempt-6'
    Copy-Item -LiteralPath $core -Destination $sixthCore -Recurse
    $execution.revision = $run.head_sha; $execution.runAttempt = '6'; $execution.executionSeconds = 130
    $execution | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $sixthCore 'execution.json')
    $coreArtifact.name = 'core-attempt-6'; $coreArtifact.workflow_run.head_sha = $run.head_sha
    $qualified = Observe -Publish
    $qualifiedCore = @($qualified.records | Where-Object { $_.lane -ceq 'core' })[0]
    Assert ($qualifiedCore.comparisonInputEligible -and !$qualifiedCore.baselineEligible -and
        $qualifiedCore.reference.revision -ceq ('f' * 40) -and $qualifiedCore.reference.revision -cne ('1' * 40)) 'A PR observation became a comparison/baseline input.'
    $run.event = 'push'; $run.head_repository.full_name = 'geevensingh/org-explorer'
    $badRecord = ((git --git-dir=$remote show 'refs/heads/ci-health-data:lanes/51/1/core.json') -join "`n") | ConvertFrom-Json -AsHashtable
    $badRecord.seriesKey = '0' * 64
    Set-BareBranchFiles $remote 'ci-health-data' @{ 'lanes/51/1/core.json' = ($badRecord | ConvertTo-Json -Depth 30) + "`n" } 'Invalid series fixture'
    Rejects { Observe } 'Malformed durable comparison configuration was silently accepted.'
    $previousStart = $env:LANE_STARTED_AT
    $previousSummary = $env:GITHUB_STEP_SUMMARY
    $previousTiming = $env:SCALE_TIMING_FILE
    $previousSha = $env:GITHUB_SHA
    try {
        $probe = Join-Path $fixture 'core-probe'
        New-Item -ItemType Directory -Path (Join-Path $probe 'eng'), (Join-Path $probe 'tests') -Force | Out-Null
        foreach ($name in @('Run-CiLane.ps1', 'DesktopResults.ps1', 'CoreContracts.ps1', 'TimingPolicy.ps1')) {
            Copy-Item "$root\eng\$name" (Join-Path $probe "eng\$name")
        }
        foreach ($name in @('DesktopScenarios.json', 'DesktopPartitions.json')) {
            Copy-Item "$root\tests\$name" (Join-Path $probe "tests\$name")
        }
        git -C $probe init --quiet
        git -C $probe add .
        git -C $probe -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Isolated runner'
        $env:LANE_STARTED_AT = [DateTimeOffset]::UtcNow.AddSeconds(-301).ToString('O')
        $env:GITHUB_STEP_SUMMARY = ''
        $env:GITHUB_SHA = ''
        & pwsh -NoProfile -File (Join-Path $probe 'eng\Run-CiLane.ps1') core *> (Join-Path $fixture 'core-probe.log')
        Assert ($LASTEXITCODE -ne 0) 'An exhausted core budget passed.'
        $terminal = Get-Content (Join-Path $probe '.ci-results\core\execution.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert (!$terminal.complete -and $terminal.outcome -ceq 'timed_out' -and $terminal.steps.Count -eq 0 -and
            $terminal.executionSeconds -gt 300 -and $terminal.selector -ceq 'all') 'Core setup failure lost its original terminal runner result.'
    } finally {
        $env:LANE_STARTED_AT = $previousStart
        $env:GITHUB_STEP_SUMMARY = $previousSummary
        $env:SCALE_TIMING_FILE = $previousTiming
        $env:GITHUB_SHA = $previousSha
    }

    # Regression: scoped tree/blob caching, real-repo local-Git fast-path, and skipping live REST
    # source-policy re-verification on historical reads of non-authoritative observations/ records
    # while keeping full verification on write and for all authoritative lanes/ records.
    $policyTestTypes = Get-LaneHealthRecordTypes
    $newPolicyRecord = {
        param([string]$RecordType, [string]$Lane, [string]$Revision, [string]$RunId, [string]$RunAttempt,
            [string]$OriginalPolicy, [double]$CeilingSeconds, [double]$ExecutionSeconds = 100.0)
        $isObs = $RecordType -ceq 'lane-observation'
        return [ordered]@{
            schemaVersion = 2; recordType = $RecordType; repository = $FilesystemHealthRepository
            lane = $Lane; revision = $Revision; controllerRevision = $Revision
            runId = $RunId; runAttempt = $RunAttempt
            authority = if ($isObs) { 'trusted-controller-observation' } else { 'trusted-main-push' }
            baselineEligible = $false; comparisonInputEligible = !$isObs
            sourceEvent = if ($isObs) { 'pull_request' } else { 'push' }
            sourceBranch = if ($isObs) { 'feature-pr' } else { 'main' }
            sourceRepository = if ($isObs) { 'attacker/fork' } else { $FilesystemHealthRepository }
            workflowPath = '.github/workflows/ci.yml'; validation = 'success'; timingHealth = 'unbaselined'
            policyVersion = 'lane-observation-v2'; originalPolicy = $OriginalPolicy
            verificationScope = 'runner'; observedAt = '2026-12-01T10:05:00Z'; measuredAt = '2026-12-01T10:02:00Z'
            writerRevision = $null; seriesKey = $null; configuration = $null; selector = $null
            hosted = @{ seconds = $ExecutionSeconds; steps = @() }
            measurements = @{
                executionSeconds = $ExecutionSeconds; ceilingSeconds = $CeilingSeconds
                headroomSeconds = ($CeilingSeconds - $ExecutionSeconds); steps = @(); metrics = @()
            }
            tests = $null; reference = $null; variability = $null; reliability = $null
            evidence = @{ state = 'available'; expiresAt = '2099-01-01T00:00:00Z'
                url = "https://github.com/$FilesystemHealthRepository/actions/runs/$RunId/attempts/$RunAttempt" }
        }
    }
    $savedGh = (Get-Item Function:\gh).ScriptBlock
    $apiCounters = @{ trees = 0; blobs = 0; treeRevs = [Collections.Generic.List[string]]::new() }
    $apiPolicyState = @{ fail = $false; includeCore = $true; includeDesktop = $true; includeHigh = $true }
    try {
        function gh {
            $a = @($args)
            $global:LASTEXITCODE = 0
            if ($a[0] -cne 'api') { throw "Unexpected non-API gh invocation: $($a -join ' ')" }
            if ($a[1] -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') {
                $apiCounters.trees++
                $apiCounters.treeRevs.Add($Matches.rev)
                if ($apiPolicyState.fail) { $global:LASTEXITCODE = 1; return }
                $entries = @()
                if ($apiPolicyState.includeCore) { $entries += @{ path = 'eng/core-timing-policy.json'; type = 'blob'; sha = '1' * 40 } }
                if ($apiPolicyState.includeDesktop) { $entries += @{ path = 'eng/desktop-timing-policy.json'; type = 'blob'; sha = '2' * 40 } }
                if ($apiPolicyState.includeHigh) { $entries += @{ path = 'eng/high-resolution-timing-policy.json'; type = 'blob'; sha = '3' * 40 } }
                @{ truncated = $false; tree = $entries } | ConvertTo-Json -Depth 8; return
            }
            if ($a[1] -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') {
                $apiCounters.blobs++
                if ($apiPolicyState.fail) { $global:LASTEXITCODE = 1; return }
                $ver = switch -CaseSensitive ($Matches.sha) {
                    ('1' * 40) { 'core-goal-safety-v2' }
                    ('2' * 40) { 'desktop-reading-safety-v2' }
                    ('3' * 40) { 'high-resolution-headroom-v2' }
                    default { throw "Unexpected blob SHA: $($Matches.sha)" }
                }
                $json = (@{ version = $ver } | ConvertTo-Json -Compress)
                @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)) } | ConvertTo-Json; return
            }
            throw "Unexpected API endpoint in policy-cache regression test: $($a[1])"
        }

        # 1. Scoped tree/blob caching within a single Open-HealthHistory read, cleared in finally.
        $nonLocalRev = '9' * 40
        $cacheRemote = Join-Path $fixture 'policy-cache.git'
        New-EmptyBareRepo $cacheRemote
        $cacheFiles = @{
            'lanes/701/1/core.json'                    = ((& $newPolicyRecord 'lane-health' 'core' $nonLocalRev '701' '1' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/701/2/core.json'                    = ((& $newPolicyRecord 'lane-health' 'core' $nonLocalRev '701' '2' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/701/1/high-resolution-reading.json' = ((& $newPolicyRecord 'lane-health' 'high-resolution-reading' $nonLocalRev '701' '1' 'desktop-reading-safety-v2' 2000) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/701/1/high-resolution-context.json' = ((& $newPolicyRecord 'lane-health' 'high-resolution-context' $nonLocalRev '701' '1' 'high-resolution-headroom-v2' 1800) | ConvertTo-Json -Depth 20) + "`n"
        }
        Set-BareBranchFiles $cacheRemote 'ci-health-data' $cacheFiles 'Seed multi-lane same-revision history'
        $apiCounters.trees = 0; $apiCounters.blobs = 0; $apiCounters.treeRevs.Clear()
        $cachedHistory = Open-HealthHistory (Join-Path $fixture 'cache-read-1.git') $cacheRemote -AllowLocalFixture -RecordTypes $policyTestTypes
        Assert ($cachedHistory.records.Count -eq 4 -and $apiCounters.trees -eq 1 -and $apiCounters.blobs -eq 3) `
            "Open-HealthHistory did not cache tree/blob lookups within a read (trees=$($apiCounters.trees), blobs=$($apiCounters.blobs))."
        # Cache must be cleared after Open-HealthHistory returns so subsequent calls observe fresh policy state.
        $apiPolicyState.includeCore = $false
        Assert ((Get-SourceTimingPolicyVersion $nonLocalRev -Hosted -Core) -ceq 'core-original-v1') `
            'Scoped policy cache leaked after Open-HealthHistory returned.'
        Rejects {
            $null = Open-HealthHistory (Join-Path $fixture 'cache-read-2.git') $cacheRemote -AllowLocalFixture -RecordTypes $policyTestTypes
        } 'Second Open-HealthHistory reused stale cached policy instead of re-verifying against current state.'
        $apiPolicyState.includeCore = $true

        # 2. Local-Git fast-path when reading real history (!$AllowLocalFixture):
        #    Stage eng/*.ps1 into an isolated Git repo containing both a policy-free commit and a
        #    policy-bearing commit so this check is deterministic in both shallow (fetch-depth: 1)
        #    and full checkouts without weakening production guards.
        $isolatedSource = Join-Path $fixture 'local-git-source'
        $isolatedEng = Join-Path $isolatedSource 'eng'
        New-Item -ItemType Directory -Path $isolatedEng -Force | Out-Null
        foreach ($engName in @('LaneHealth.ps1', 'FilesystemHealth.ps1', 'DesktopResults.ps1', 'TimingPolicy.ps1',
            'PerformanceSuite.ps1', 'UiScaleResults.ps1', 'ScaleCleanupPolicy.ps1', 'NonUiCohort.ps1',
            'RichScaleCohort.ps1', 'TimingReferences.ps1', 'MainValidation.ps1', 'HigherTierGraphSuite.ps1',
            'MainValidationQueue.ps1', 'CoreContracts.ps1', 'CiHealth.ps1', 'CiGate.ps1')) {
            [IO.File]::Copy((Join-Path $root "eng\$engName"), (Join-Path $isolatedEng $engName), $true)
        }
        $null = & $script:gitExe init --quiet --template= $isolatedSource
        if ($LASTEXITCODE -ne 0) { throw 'Failed to initialize isolated local-Git source fixture.' }
        $isolatedGitDir = Join-Path $isolatedSource '.git'
        $srcStream = [Text.StringBuilder]::new()
        $freeContent = "Original policy-free commit.`n"
        [void]$srcStream.Append("commit refs/heads/policy-free`ncommitter Fixture <fixture@example.invalid> 1700000000 +0000`ndata 25`nPolicy-free source commit`n")
        [void]$srcStream.Append("M 100644 inline source.txt`ndata $([Text.Encoding]::UTF8.GetByteCount($freeContent))`n$freeContent`n")
        [void]$srcStream.Append("commit refs/heads/with-policies`ncommitter Fixture <fixture@example.invalid> 1700000001 +0000`ndata 28`nPolicy-bearing source commit`n")
        foreach ($entry in @(
            @('eng/core-timing-policy.json', '{"version":"core-goal-safety-v2"}' + "`n"),
            @('eng/desktop-timing-policy.json', '{"version":"desktop-reading-safety-v2"}' + "`n"),
            @('eng/high-resolution-timing-policy.json', '{"version":"high-resolution-headroom-v2"}' + "`n")
        )) {
            [void]$srcStream.Append("M 100644 inline $($entry[0])`ndata $([Text.Encoding]::UTF8.GetByteCount($entry[1]))`n$($entry[1])`n")
        }
        [void]$srcStream.Append("`ndone`n")
        Invoke-FastImport $isolatedGitDir $srcStream.ToString()
        $isolatedShas = @(& $script:gitExe -C $isolatedSource rev-parse refs/heads/policy-free refs/heads/with-policies)
        $policyFreeSha = $isolatedShas[0].Trim()
        $withPoliciesSha = $isolatedShas[1].Trim()
        Assert ($policyFreeSha -cmatch '^[0-9a-f]{40}$' -and $withPoliciesSha -cmatch '^[0-9a-f]{40}$' -and
            $policyFreeSha -cne $withPoliciesSha) 'Isolated local-Git source commits did not resolve distinctly.'
        $localGitRemote = Join-Path $fixture 'local-git-fastpath.git'
        New-EmptyBareRepo $localGitRemote
        $localGitFiles = @{
            'lanes/702/1/core.json'                    = ((& $newPolicyRecord 'lane-health' 'core' $withPoliciesSha '702' '1' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/702/1/high-resolution-reading.json' = ((& $newPolicyRecord 'lane-health' 'high-resolution-reading' $withPoliciesSha '702' '1' 'desktop-reading-safety-v2' 2000) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/702/1/high-resolution-context.json' = ((& $newPolicyRecord 'lane-health' 'high-resolution-context' $withPoliciesSha '702' '1' 'high-resolution-headroom-v2' 1800) | ConvertTo-Json -Depth 20) + "`n"
            'lanes/703/1/core.json'                    = ((& $newPolicyRecord 'lane-health' 'core' $nonLocalRev '703' '1' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
        }
        Set-BareBranchFiles $localGitRemote 'ci-health-data' $localGitFiles 'Seed local-repo and fallback history'
        $tamperedLocalRemote = Join-Path $fixture 'local-git-tampered.git'
        New-EmptyBareRepo $tamperedLocalRemote
        $tamperedLocalFile = @{
            'lanes/704/1/core.json' = ((& $newPolicyRecord 'lane-health' 'core' $policyFreeSha '704' '1' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
        }
        Set-BareBranchFiles $tamperedLocalRemote 'ci-health-data' $tamperedLocalFile 'Tampered policy on policy-free commit'
        $isolatedCheckScript = Join-Path $isolatedSource 'check-local-git.ps1'
        @'
param(
    [Parameter(Mandatory)][string]$ReadDir,
    [Parameter(Mandatory)][string]$TamperedDir,
    [Parameter(Mandatory)][string]$RemoteUrl,
    [Parameter(Mandatory)][string]$GoodRemoteUri,
    [Parameter(Mandatory)][string]$TamperedRemoteUri
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\eng\LaneHealth.ps1"
$types = Get-LaneHealthRecordTypes
$prevCount = $env:GIT_CONFIG_COUNT
$prevKey0 = $env:GIT_CONFIG_KEY_0
$prevVal0 = $env:GIT_CONFIG_VALUE_0
try {
    $env:GIT_CONFIG_COUNT = '1'
    $env:GIT_CONFIG_KEY_0 = "url.$GoodRemoteUri.insteadOf"
    $env:GIT_CONFIG_VALUE_0 = $RemoteUrl
    $apiCounters.trees = 0; $apiCounters.blobs = 0; $apiCounters.treeRevs.Clear()
    $realModeHistory = Open-HealthHistory $ReadDir $RemoteUrl -RecordTypes $types
    $goodResult = @{
        count = $realModeHistory.records.Count
        trees = $apiCounters.trees
        blobs = $apiCounters.blobs
        revs  = @($apiCounters.treeRevs)
    }
    $env:GIT_CONFIG_KEY_0 = "url.$TamperedRemoteUri.insteadOf"
    $apiCounters.trees = 0; $apiCounters.blobs = 0; $apiCounters.treeRevs.Clear()
    $tamperedRejected = $false
    try {
        $null = Open-HealthHistory $TamperedDir $RemoteUrl -RecordTypes $types
    } catch { $tamperedRejected = $true }
    return @{
        good             = $goodResult
        tamperedRejected = $tamperedRejected
        tamperedTrees    = $apiCounters.trees
        tamperedBlobs    = $apiCounters.blobs
    }
} finally {
    $env:GIT_CONFIG_COUNT = $prevCount
    $env:GIT_CONFIG_KEY_0 = $prevKey0
    $env:GIT_CONFIG_VALUE_0 = $prevVal0
}
'@ | Set-Content -LiteralPath $isolatedCheckScript -Encoding utf8NoBOM
        $localGitResult = & $isolatedCheckScript `
            -ReadDir (Join-Path $fixture 'real-mode-1.git') `
            -TamperedDir (Join-Path $fixture 'real-mode-tampered.git') `
            -RemoteUrl "https://github.com/$FilesystemHealthRepository.git" `
            -GoodRemoteUri ([Uri]::new([IO.Path]::GetFullPath($localGitRemote)).AbsoluteUri) `
            -TamperedRemoteUri ([Uri]::new([IO.Path]::GetFullPath($tamperedLocalRemote)).AbsoluteUri)
        Assert ($localGitResult.good.count -eq 4 -and $localGitResult.good.trees -eq 1 -and
            $localGitResult.good.blobs -eq 1 -and $localGitResult.good.revs.Count -eq 1 -and
            $localGitResult.good.revs[0] -ceq $nonLocalRev) `
            "Local-Git commits did not resolve via local Git with 0 REST calls (trees=$($localGitResult.good.trees), blobs=$($localGitResult.good.blobs), revs=$($localGitResult.good.revs -join ','))."
        Assert $localGitResult.tamperedRejected `
            'Local-Git fast-path accepted a forged core-goal-safety-v2 policy on a policy-free commit.'
        Assert ($localGitResult.tamperedTrees -eq 0 -and $localGitResult.tamperedBlobs -eq 0) `
            'Tampered policy-free commit rejection fell back to REST instead of failing closed via local Git.'

        # 3. Historical reads skip live REST source-policy re-checks for already-committed observations/ records,
        #    while still enforcing schema/headroom/ceiling/eligibility invariants, write-time verification for
        #    observations/, and read+write verification for authoritative lanes/ records.
        $prRev = '8' * 40
        $obsRemote = Join-Path $fixture 'obs-skip-rest.git'
        New-EmptyBareRepo $obsRemote
        $obsFiles = @{
            'observations/801/1/core.json'                    = ((& $newPolicyRecord 'lane-observation' 'core' $prRev '801' '1' 'core-goal-safety-v2' 420) | ConvertTo-Json -Depth 20) + "`n"
            'observations/801/1/high-resolution-reading.json' = ((& $newPolicyRecord 'lane-observation' 'high-resolution-reading' $prRev '801' '1' 'desktop-reading-safety-v2' 2000) | ConvertTo-Json -Depth 20) + "`n"
            'observations/801/1/high-resolution-context.json' = ((& $newPolicyRecord 'lane-observation' 'high-resolution-context' $prRev '801' '1' 'high-resolution-headroom-v2' 1800) | ConvertTo-Json -Depth 20) + "`n"
        }
        Set-BareBranchFiles $obsRemote 'ci-health-data' $obsFiles 'Seed historical observations'
        $apiPolicyState.fail = $true
        $apiCounters.trees = 0; $apiCounters.blobs = 0; $apiCounters.treeRevs.Clear()
        $obsHistory = Open-HealthHistory (Join-Path $fixture 'obs-read.git') $obsRemote -AllowLocalFixture -RecordTypes $policyTestTypes
        Assert ($obsHistory.records.Count -eq 3 -and $apiCounters.trees -eq 0 -and $apiCounters.blobs -eq 0) `
            "Historical read of observations/ made unexpected REST calls (trees=$($apiCounters.trees), blobs=$($apiCounters.blobs))."
        # Invariants still enforced on historical observations/ reads (end-to-end Open-HealthHistory
        # plus all 5 invariant mutations under historical-read mode):
        $badObsRemote = Join-Path $fixture 'obs-bad-e2e.git'
        New-EmptyBareRepo $badObsRemote
        $badObsE2e = & $newPolicyRecord 'lane-observation' 'core' $prRev '802' '1' 'core-goal-safety-v2' 420
        $badObsE2e.measurements.ceilingSeconds = 999; $badObsE2e.measurements.headroomSeconds = 899
        Set-BareBranchFiles $badObsRemote 'ci-health-data' @{ 'observations/802/1/core.json' = ($badObsE2e | ConvertTo-Json -Depth 20) + "`n" } 'Bad observation'
        Rejects {
            $null = Open-HealthHistory (Join-Path $fixture 'obs-bad-e2e-r.git') $badObsRemote -AllowLocalFixture -RecordTypes $policyTestTypes
        } 'Historical observation read failed to enforce ceiling mismatch end-to-end.'
        $prevReadCtxVar = Get-Variable -Name HealthHistoryReadContext -Scope Script -ErrorAction SilentlyContinue
        $prevReadCtx = if ($null -ne $prevReadCtxVar) { $prevReadCtxVar.Value } else { $null }
        $script:HealthHistoryReadContext = @{
            isHistoricalRead = $true; useLocalGit = $false; trees = @{}; blobs = @{}
            localPolicyText = @{}; localCommitMissing = @{}
        }
        try {
            foreach ($badCase in @(
                @{ name = 'headroom mismatch'; mutate = { param($r) $r.measurements.headroomSeconds = 999 } },
                @{ name = 'ceiling mismatch'; mutate = { param($r) $r.measurements.ceilingSeconds = 999; $r.measurements.headroomSeconds = 899 } },
                @{ name = 'unapproved policy'; mutate = { param($r) $r.originalPolicy = 'core-forged-v9' } },
                @{ name = 'baselineEligible true'; mutate = { param($r) $r.baselineEligible = $true } },
                @{ name = 'comparisonInputEligible true'; mutate = { param($r) $r.comparisonInputEligible = $true } }
            )) {
                $badObs = & $newPolicyRecord 'lane-observation' 'core' $prRev '802' '1' 'core-goal-safety-v2' 420
                & $badCase.mutate $badObs
                Rejects {
                    Assert-LaneHealthRecord $badObs 'observations/802/1/core.json'
                } "Historical observation read failed to enforce $($badCase.name)."
            }
        } finally {
            $script:HealthHistoryReadContext = $prevReadCtx
        }
        # Write-time Publish-HealthRecords for a NEW lane-observation MUST still run live REST source-policy verification!
        $obsHistory.observationWriterAuthorized = $true
        $newObsRec = & $newPolicyRecord 'lane-observation' 'core' $prRev '803' '1' 'core-goal-safety-v2' 420
        $apiCounters.trees = 0; $apiCounters.blobs = 0
        Rejects { $null = Publish-HealthRecords $obsHistory @($newObsRec) } `
            'Write-time Publish-HealthRecords skipped live source-policy verification for a new lane-observation.'
        Assert ($apiCounters.trees -eq 1) 'Write-time lane-observation verification did not query live REST policy.'
        $apiPolicyState.fail = $false
        $apiCounters.trees = 0; $apiCounters.blobs = 0
        $null = Publish-HealthRecords $obsHistory @($newObsRec)
        Assert ($apiCounters.trees -eq 1 -and $apiCounters.blobs -eq 1) `
            'Write-time lane-observation publication did not verify source policy via REST.'
        # Authoritative lanes/ records MUST still verify source policy during Open-HealthHistory even when REST fails!
        $apiPolicyState.fail = $true
        $apiCounters.trees = 0; $apiCounters.blobs = 0
        Rejects {
            $null = Open-HealthHistory (Join-Path $fixture 'lanes-must-verify.git') $cacheRemote -AllowLocalFixture -RecordTypes $policyTestTypes
        } 'Authoritative lanes/ historical read skipped live source-policy verification.'
        Assert ($apiCounters.trees -ge 1) 'Authoritative lanes/ read failed without consulting source policy.'
    } finally {
        Set-Item Function:\gh $savedGh
    }

    Write-Host "PASS: $checks lane observation contracts."
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    $env:GIT_CONFIG_NOSYSTEM = $previousGitNoSystem
    $env:GIT_CONFIG_GLOBAL = $previousGitGlobal
    Remove-Item Function:\gh
    Remove-Variable LaneHealthFixture -Scope Global
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
