$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\LaneHealth.ps1"
$fixture = Join-Path $root ('.ci-results\core-policy-' + [guid]::NewGuid().ToString('N'))
$gitDir = Join-Path $fixture '.git'
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    git init --quiet --bare $gitDir
    if ($LASTEXITCODE -ne 0) { throw 'Core policy fixture repository could not be initialized.' }
    $sb = [Text.StringBuilder]::new()
    $addCommit = {
        param([string]$Ref, [int]$Mark, [int]$ParentMark, [int]$Timestamp, [string]$Message)
        $msgBytes = [Text.Encoding]::UTF8.GetByteCount($Message)
        $null = $sb.Append("commit $Ref`nmark :$Mark`ncommitter Fixture <fixture@example.invalid> $Timestamp +0000`ndata $msgBytes`n$Message`n")
        if ($ParentMark -gt 0) { $null = $sb.Append("from :$ParentMark`n") }
    }
    $addFile = {
        param([string]$Path, [string]$Content)
        $bytes = [Text.Encoding]::UTF8.GetByteCount($Content)
        $null = $sb.Append("M 100644 inline $Path`ndata $bytes`n$Content`n")
    }
    & $addCommit 'refs/heads/original' 1 0 1700000000 'Original core source'
    & $addFile 'source.txt' "Original source without a core policy amendment.`n"
    & $addCommit 'refs/heads/current' 2 1 1700000001 'Approved goal and safety separation'
    & $addFile 'eng/core-timing-policy.json' '{"version":"core-goal-safety-v2"}'
    & $addCommit 'refs/heads/amended' 3 2 1700000002 'Unapproved fixture amendment'
    & $addFile 'eng/core-timing-policy.json' '{"version":"core-goal-safety-v2","safetySeconds":600}'
    & $addCommit 'refs/heads/two-tier' 4 3 1700000003 'Two-tier lower core selection'
    & $addFile 'eng/core-timing-policy.json' '{"version":"core-goal-safety-v2"}'
    & $addFile 'eng/ci-acceptance-policy.json' '{"version":"ci-two-tier-v2"}'
    $null = $sb.Append("done`n")

    $fiStart = [Diagnostics.ProcessStartInfo]::new((Get-Command git -CommandType Application | Select-Object -First 1).Source)
    $fiStart.UseShellExecute = $false
    $fiStart.CreateNoWindow = $true
    $fiStart.RedirectStandardInput = $true
    $fiStart.RedirectStandardError = $true
    foreach ($arg in @("--git-dir=$gitDir", 'fast-import', '--quiet', '--done')) { $fiStart.ArgumentList.Add($arg) }
    $fiProc = [Diagnostics.Process]::Start($fiStart)
    try {
        $fiErr = $fiProc.StandardError.ReadToEndAsync()
        $utf8 = [Text.UTF8Encoding]::new($false)
        $fiBytes = $utf8.GetBytes($sb.ToString())
        $fiProc.StandardInput.BaseStream.Write($fiBytes, 0, $fiBytes.Length)
        $fiProc.StandardInput.Close()
        $fiProc.WaitForExit()
        $errText = $fiErr.GetAwaiter().GetResult()
        if ($fiProc.ExitCode -ne 0) { throw "Core policy fixture source could not be committed: $errText" }
    } finally { $fiProc.Dispose() }

    $shas = @(git --git-dir=$gitDir rev-parse refs/heads/original refs/heads/current refs/heads/amended refs/heads/two-tier)
    if ($LASTEXITCODE -ne 0 -or $shas.Count -ne 4) { throw 'Core policy fixture revisions could not be resolved.' }
    $original = $shas[0].Trim()
    $current = $shas[1].Trim()
    $amended = $shas[2].Trim()
    $twoTier = $shas[3].Trim()

    $hostConfig = @{
        workload = 'OrgExplorer.Core.Tests'; testTree = 'c' * 40; fixtureTree = 'd' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0')
        os = 'Windows'; architecture = 'X64'; processors = 4; image = 'win25'; imageVersion = '1'
        powershell = '7.6.10'; setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    $cases = @(
        @{ revision = $original; version = 'core-original-v1'; seconds = 301.0; ceiling = 300; validation = 'failure'; health = 'red'; failedWork = $false },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 300.0; ceiling = 420; validation = 'success'; health = 'unbaselined'; failedWork = $false },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 311.6; ceiling = 420; validation = 'success'; health = 'yellow'; failedWork = $false },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 420.0; ceiling = 420; validation = 'success'; health = 'yellow'; failedWork = $false },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 420.001; ceiling = 420; validation = 'failure'; health = 'red'; failedWork = $false },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 311.6; ceiling = 420; validation = 'failure'; health = 'yellow'; failedWork = $true }
    )

    $prevNoSys = $env:GIT_CONFIG_NOSYSTEM
    $prevGlobal = $env:GIT_CONFIG_GLOBAL
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = 'NUL'
    # Keep CoreTimingPolicy single-threaded so CoreContracts' 4-slot outer runner does not oversubscribe 4-vCPU hosted VMs.
    $pool = [RunspaceFactory]::CreateRunspacePool(1, 1)
    $pool.Open()
    $jobs = [Collections.Generic.List[object]]::new()
    try {
        $startTask = {
            param([scriptblock]$Body, [object[]]$TaskArgs)
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            $null = $ps.AddScript($Body)
            foreach ($a in $TaskArgs) { $null = $ps.AddArgument($a) }
            $jobs.Add(@{ ps = $ps; ar = $ps.BeginInvoke() })
        }

        # Group A: first 3 goal/safety cases
        & $startTask {
            param($rootPath, $fixturePath, $gitPath, $subset)
            $ErrorActionPreference = 'Stop'
            . "$rootPath\eng\LaneHealth.ps1"
            foreach ($case in $subset) {
                $directory = Join-Path $fixturePath ([guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $directory | Out-Null
                $finished = [DateTimeOffset]::UtcNow
                $payload = @{ schemaVersion = 1; lane = 'core'; revision = $case.revision; runId = '9001'; runAttempt = '1'
                    selector = 'all'; policyVersion = $case.version; ceilingSeconds = $case.ceiling; targetSeconds = 300
                    complete = $true; outcome = 'success'; executionSeconds = $case.seconds
                    startedAt = $finished.AddSeconds(-$case.seconds).ToString('O'); finishedAt = $finished.ToString('O')
                    steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
                    configuration = @{} }
                if ($case.failedWork) {
                    $payload.complete = $false; $payload.outcome = 'failure'; $payload.steps[2].status = 'Failed'
                }
                $payload | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
                '<TestRun><Results><UnitTestResult testName="Controlled input" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                    Set-Content -LiteralPath (Join-Path $directory 'input.trx')
                $measurement = Get-CoreHealthMeasurement $directory @{ head_sha = $case.revision; id = 9001; run_attempt = 1 } -SourceGitDirectory $gitPath
                if ($measurement.validation -cne $case.validation -or $measurement.originalPolicy -cne $case.version) {
                    throw 'Core validation changed a historical policy or ignored the trusted source.'
                }
                $record = @{ schemaVersion = 2; recordType = 'lane-observation'; lane = 'core'
                    validation = $measurement.validation; originalPolicy = $measurement.originalPolicy; measurements = $measurement.measurements }
                Set-TimingPolicyEvaluation $record -PolicyVersion ci-timing-v4
                if ($record.timingEvaluation.health -cne $case.health -or
                    $record.timingEvaluation.blocking -ne ($case.validation -ceq 'failure')) {
                    throw "Goal/safety classification differs for $($case.version) at $($case.seconds)s."
                }
            }
            return @{ key = 'groupA'; value = $subset.Count }
        } @($root, $fixture, $gitDir, @($cases[0..2]))

        # Group B: remaining 3 goal/safety cases + forged revision + amended source marker
        & $startTask {
            param($rootPath, $fixturePath, $gitPath, $subset, $origSha, $amendedSha)
            $ErrorActionPreference = 'Stop'
            . "$rootPath\eng\LaneHealth.ps1"
            $directory = $null
            foreach ($case in $subset) {
                $directory = Join-Path $fixturePath ([guid]::NewGuid().ToString('N'))
                New-Item -ItemType Directory -Path $directory | Out-Null
                $finished = [DateTimeOffset]::UtcNow
                $payload = @{ schemaVersion = 1; lane = 'core'; revision = $case.revision; runId = '9001'; runAttempt = '1'
                    selector = 'all'; policyVersion = $case.version; ceilingSeconds = $case.ceiling; targetSeconds = 300
                    complete = $true; outcome = 'success'; executionSeconds = $case.seconds
                    startedAt = $finished.AddSeconds(-$case.seconds).ToString('O'); finishedAt = $finished.ToString('O')
                    steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
                    configuration = @{} }
                if ($case.failedWork) {
                    $payload.complete = $false; $payload.outcome = 'failure'; $payload.steps[2].status = 'Failed'
                }
                $payload | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
                '<TestRun><Results><UnitTestResult testName="Controlled input" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                    Set-Content -LiteralPath (Join-Path $directory 'input.trx')
                $measurement = Get-CoreHealthMeasurement $directory @{ head_sha = $case.revision; id = 9001; run_attempt = 1 } -SourceGitDirectory $gitPath
                if ($measurement.validation -cne $case.validation -or $measurement.originalPolicy -cne $case.version) {
                    throw 'Core validation changed a historical policy or ignored the trusted source.'
                }
                $record = @{ schemaVersion = 2; recordType = 'lane-observation'; lane = 'core'
                    validation = $measurement.validation; originalPolicy = $measurement.originalPolicy; measurements = $measurement.measurements }
                Set-TimingPolicyEvaluation $record -PolicyVersion ci-timing-v4
                if ($record.timingEvaluation.health -cne $case.health -or
                    $record.timingEvaluation.blocking -ne ($case.validation -ceq 'failure')) {
                    throw "Goal/safety classification differs for $($case.version) at $($case.seconds)s."
                }
            }
            $forged = Get-Content -LiteralPath (Join-Path $directory 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
            $forged.revision = $origSha
            $forged | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
            $refused = $null
            try { $null = Get-CoreHealthMeasurement $directory @{ head_sha = $origSha; id = 9001; run_attempt = 1 } -SourceGitDirectory $gitPath }
            catch { $refused = $_ }
            if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'An artifact amended its source core policy.' }
            $refused = $null
            try { $null = Get-SourceTimingPolicyVersion $amendedSha -Core -GitDirectory $gitPath } catch { $refused = $_ }
            if (!$refused -or $refused.Exception.Message -cne 'Unknown or amended timing policy requires explicit approval and implementation.') {
                throw 'A source marker silently amended the approved numerical core policy.'
            }
            return @{ key = 'groupB'; value = $subset.Count + 2 }
        } @($root, $fixture, $gitDir, @($cases[3..5]), $original, $amended)

        # Group C: v1 series measurement + newOnOld refusal
        & $startTask {
            param($rootPath, $fixturePath, $gitPath, $curSha, $cfg)
            $ErrorActionPreference = 'Stop'
            . "$rootPath\eng\LaneHealth.ps1"
            $v1Dir = Join-Path $fixturePath 'series-v1'
            New-Item -ItemType Directory -Path $v1Dir | Out-Null
            $finished = [DateTimeOffset]::UtcNow
            @{ schemaVersion = 1; lane = 'core'; revision = $curSha; runId = '9002'; runAttempt = '1'
                selector = 'all'; policyVersion = 'core-goal-safety-v2'; ceilingSeconds = 420; targetSeconds = 300
                complete = $true; outcome = 'success'; executionSeconds = 120.0
                startedAt = $finished.AddSeconds(-120).ToString('O'); finishedAt = $finished.ToString('O')
                steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
                configuration = $cfg } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v1Dir 'execution.json')
            '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                Set-Content -LiteralPath (Join-Path $v1Dir 'input.trx')
            $m1 = Get-CoreHealthMeasurement $v1Dir @{ head_sha = $curSha; id = 9002; run_attempt = 1 } -SourceGitDirectory $gitPath
            $k1 = Get-LaneHealthSeriesKey $m1
            $newOnOld = Get-Content -LiteralPath (Join-Path $v1Dir 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
            $newOnOld.selector = 'Category!=HigherTierGraph'
            $newOnOld | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v1Dir 'execution.json')
            $refused = $null
            try { $null = Get-CoreHealthMeasurement $v1Dir @{ head_sha = $curSha; id = 9002; run_attempt = 1 } -SourceGitDirectory $gitPath } catch { $refused = $_ }
            if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'Lower-tier filtered artifact was accepted for a historical unfiltered candidate.' }
            return @{ key = 'k1'; value = $k1 }
        } @($root, $fixture, $gitDir, $current, $hostConfig)

        # Group D: v2 series measurement + oldOnNew refusal + relabelled TRX refusal
        & $startTask {
            param($rootPath, $fixturePath, $gitPath, $twoTierSha, $cfg)
            $ErrorActionPreference = 'Stop'
            . "$rootPath\eng\LaneHealth.ps1"
            $v2Dir = Join-Path $fixturePath 'series-v2'
            New-Item -ItemType Directory -Path $v2Dir | Out-Null
            $finished = [DateTimeOffset]::UtcNow
            @{ schemaVersion = 1; lane = 'core'; revision = $twoTierSha; runId = '9003'; runAttempt = '1'
                selector = 'Category!=HigherTierGraph'; acceptanceContract = 'ci-two-tier-v2'; selectionId = 'lower-tier-core-v1'
                policyVersion = 'core-goal-safety-v2'; ceilingSeconds = 420; targetSeconds = 300
                complete = $true; outcome = 'success'; executionSeconds = 120.0
                startedAt = $finished.AddSeconds(-120).ToString('O'); finishedAt = $finished.ToString('O')
                steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
                configuration = $cfg } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
            '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                Set-Content -LiteralPath (Join-Path $v2Dir 'input.trx')
            $m2 = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTierSha; id = 9003; run_attempt = 1 } -SourceGitDirectory $gitPath
            if ($m2.validation -cne 'success' -or $m2.selector -cne 'Category!=HigherTierGraph' -or $m2.originalPolicy -cne 'core-goal-safety-v2') {
                throw 'Two-tier core measurement lost its source-authenticated selector or policy.'
            }
            $k2 = Get-LaneHealthSeriesKey $m2
            $oldOnNew = Get-Content -LiteralPath (Join-Path $v2Dir 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
            $oldOnNew.selector = 'all'
            $oldOnNew | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
            $refused = $null
            try { $null = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTierSha; id = 9003; run_attempt = 1 } -SourceGitDirectory $gitPath } catch { $refused = $_ }
            if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'Historical selector=all artifact was accepted for a ci-two-tier-v2 candidate.' }
            $oldOnNew.selector = 'Category!=HigherTierGraph'
            $oldOnNew | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
            '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                Set-Content -LiteralPath (Join-Path $v2Dir 'input.trx')
            $refused = $null
            try { $null = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTierSha; id = 9003; run_attempt = 1 } -SourceGitDirectory $gitPath } catch { $refused = $_ }
            if (!$refused -or !$refused.Exception.Message.Contains('higher-tier graph test')) {
                throw 'A relabelled lower-tier core artifact containing the moved 10,001-Person graph test was accepted.'
            }
            return @{ key = 'k2'; value = $k2 }
        } @($root, $fixture, $gitDir, $twoTier, $hostConfig)

        $keys = @{}
        foreach ($job in $jobs) {
            try {
                $out = $job.ps.EndInvoke($job.ar)
                if ($job.ps.InvocationStateInfo.State -eq [Management.Automation.PSInvocationState]::Failed) {
                    throw $job.ps.InvocationStateInfo.Reason
                }
                if ($job.ps.Streams.Error.Count -gt 0) {
                    throw $job.ps.Streams.Error[0].Exception
                }
                foreach ($item in $out) {
                    if ($item -is [hashtable] -and $item.ContainsKey('key')) { $keys[$item.key] = $item.value }
                }
            } finally { $job.ps.Dispose() }
        }
        if ($keys['groupA'] -ne 3 -or $keys['groupB'] -ne 5 -or !$keys.ContainsKey('k1') -or !$keys.ContainsKey('k2')) {
            throw 'Not all CoreTimingPolicy worker groups completed.'
        }
        if ($keys['k1'] -ceq $keys['k2']) { throw 'Two-tier lower core selection reused the pre-split all-tests comparison series key.' }
    } finally {
        $pool.Close()
        $pool.Dispose()
        $env:GIT_CONFIG_NOSYSTEM = $prevNoSys
        $env:GIT_CONFIG_GLOBAL = $prevGlobal
    }
    Write-Host 'PASS: source-bound core goals, inclusive safety, yellow completion, two-tier selection binding and historical failure retention.'
} finally { Remove-Item -LiteralPath $fixture -Recurse -Force }
