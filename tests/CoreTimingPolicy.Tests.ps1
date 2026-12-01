$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\LaneHealth.ps1"
$fixture = Join-Path $root ('.ci-results\core-policy-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    git -C $fixture init --quiet -b main
    'Original source without a core policy amendment.' | Set-Content -LiteralPath (Join-Path $fixture 'source.txt')
    git -C $fixture add .
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Original core source'
    $original = (git -C $fixture rev-parse HEAD).Trim()
    New-Item -ItemType Directory -Path (Join-Path $fixture 'eng') | Out-Null
    '{"version":"core-goal-safety-v2"}' | Set-Content -LiteralPath (Join-Path $fixture 'eng\core-timing-policy.json')
    git -C $fixture add .
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Approved goal and safety separation'
    if ($LASTEXITCODE -ne 0) { throw 'Core policy fixture source could not be committed.' }
    $current = (git -C $fixture rev-parse HEAD).Trim()
    foreach ($case in @(
        @{ revision = $original; version = 'core-original-v1'; seconds = 301.0; ceiling = 300; validation = 'failure'; health = 'red' },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 300.0; ceiling = 420; validation = 'success'; health = 'unbaselined' },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 311.6; ceiling = 420; validation = 'success'; health = 'yellow' },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 420.0; ceiling = 420; validation = 'success'; health = 'yellow' },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 420.001; ceiling = 420; validation = 'failure'; health = 'red' },
        @{ revision = $current; version = 'core-goal-safety-v2'; seconds = 311.6; ceiling = 420; validation = 'failure'; health = 'yellow'; failedWork = $true }
    )) {
        $directory = Join-Path $fixture ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $directory | Out-Null
        $finished = [DateTimeOffset]::UtcNow
        @{ schemaVersion = 1; lane = 'core'; revision = $case.revision; runId = '9001'; runAttempt = '1'
            selector = 'all'; policyVersion = $case.version; ceilingSeconds = $case.ceiling; targetSeconds = 300
            complete = $true; outcome = 'success'; executionSeconds = $case.seconds
            startedAt = $finished.AddSeconds(-$case.seconds).ToString('O'); finishedAt = $finished.ToString('O')
            steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
            configuration = @{} } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
        if ($case.failedWork) {
            $failed = Get-Content -LiteralPath (Join-Path $directory 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
            $failed.complete = $false; $failed.outcome = 'failure'; $failed.steps[2].status = 'Failed'
            $failed | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
        }
        '<TestRun><Results><UnitTestResult testName="Controlled input" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
            Set-Content -LiteralPath (Join-Path $directory 'input.trx')
        $measurement = Get-CoreHealthMeasurement $directory @{ head_sha = $case.revision; id = 9001; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git')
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
    $forged.revision = $original
    $forged | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'execution.json')
    $refused = $null
    try { $null = Get-CoreHealthMeasurement $directory @{ head_sha = $original; id = 9001; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git') }
    catch { $refused = $_ }
    if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'An artifact amended its source core policy.' }
    '{"version":"core-goal-safety-v2","safetySeconds":600}' | Set-Content -LiteralPath (Join-Path $fixture 'eng\core-timing-policy.json')
    git -C $fixture add .
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Unapproved fixture amendment'
    $amended = (git -C $fixture rev-parse HEAD).Trim()
    $refused = $null
    try { $null = Get-SourceTimingPolicyVersion $amended -Core -GitDirectory (Join-Path $fixture '.git') } catch { $refused = $_ }
    if (!$refused -or $refused.Exception.Message -cne 'Unknown or amended timing policy requires explicit approval and implementation.') {
        throw 'A source marker silently amended the approved numerical core policy.'
    }

    # Prove source-authenticated two-tier core selection identity, TRX exclusion, and separate comparison series keys.
    '{"version":"core-goal-safety-v2"}' | Set-Content -LiteralPath (Join-Path $fixture 'eng\core-timing-policy.json')
    '{"version":"ci-two-tier-v2"}' | Set-Content -LiteralPath (Join-Path $fixture 'eng\ci-acceptance-policy.json')
    git -C $fixture add .
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Two-tier lower core selection'
    if ($LASTEXITCODE -ne 0) { throw 'Two-tier core policy fixture commit failed.' }
    $twoTier = (git -C $fixture rev-parse HEAD).Trim()

    $hostConfig = @{
        workload = 'OrgExplorer.Core.Tests'; testTree = 'c' * 40; fixtureTree = 'd' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0')
        os = 'Windows'; architecture = 'X64'; processors = 4; image = 'win25'; imageVersion = '1'
        powershell = '7.6.10'; setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    $v1Dir = Join-Path $fixture 'series-v1'
    $v2Dir = Join-Path $fixture 'series-v2'
    New-Item -ItemType Directory -Path $v1Dir, $v2Dir | Out-Null
    $finished = [DateTimeOffset]::UtcNow
    @{ schemaVersion = 1; lane = 'core'; revision = $current; runId = '9002'; runAttempt = '1'
        selector = 'all'; policyVersion = 'core-goal-safety-v2'; ceilingSeconds = 420; targetSeconds = 300
        complete = $true; outcome = 'success'; executionSeconds = 120.0
        startedAt = $finished.AddSeconds(-120).ToString('O'); finishedAt = $finished.ToString('O')
        steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
        configuration = $hostConfig } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v1Dir 'execution.json')
    '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
        Set-Content -LiteralPath (Join-Path $v1Dir 'input.trx')
    $m1 = Get-CoreHealthMeasurement $v1Dir @{ head_sha = $current; id = 9002; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git')

    @{ schemaVersion = 1; lane = 'core'; revision = $twoTier; runId = '9003'; runAttempt = '1'
        selector = 'Category!=HigherTierGraph'; acceptanceContract = 'ci-two-tier-v2'; selectionId = 'lower-tier-core-v1'
        policyVersion = 'core-goal-safety-v2'; ceilingSeconds = 420; targetSeconds = 300
        complete = $true; outcome = 'success'; executionSeconds = 120.0
        startedAt = $finished.AddSeconds(-120).ToString('O'); finishedAt = $finished.ToString('O')
        steps = @(Get-CoreHealthSteps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1.0 } })
        configuration = $hostConfig } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
    '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
        Set-Content -LiteralPath (Join-Path $v2Dir 'input.trx')
    $m2 = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTier; id = 9003; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git')
    if ($m2.validation -cne 'success' -or $m2.selector -cne 'Category!=HigherTierGraph' -or $m2.originalPolicy -cne 'core-goal-safety-v2') {
        throw 'Two-tier core measurement lost its source-authenticated selector or policy.'
    }
    $k1 = Get-LaneHealthSeriesKey $m1
    $k2 = Get-LaneHealthSeriesKey $m2
    if ($k1 -ceq $k2) { throw 'Two-tier lower core selection reused the pre-split all-tests comparison series key.' }

    # Reject pre-split selector='all' artifact on ci-two-tier-v2 commit, and reject Category!=HigherTierGraph on historical commit.
    $oldOnNew = Get-Content -LiteralPath (Join-Path $v2Dir 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
    $oldOnNew.selector = 'all'
    $oldOnNew | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
    $refused = $null
    try { $null = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTier; id = 9003; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git') } catch { $refused = $_ }
    if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'Historical selector=all artifact was accepted for a ci-two-tier-v2 candidate.' }

    $newOnOld = Get-Content -LiteralPath (Join-Path $v1Dir 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
    $newOnOld.selector = 'Category!=HigherTierGraph'
    $newOnOld | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v1Dir 'execution.json')
    $refused = $null
    try { $null = Get-CoreHealthMeasurement $v1Dir @{ head_sha = $current; id = 9002; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git') } catch { $refused = $_ }
    if (!$refused -or $refused.Exception.Message -cne 'Unbound core policy/selection.') { throw 'Lower-tier filtered artifact was accepted for a historical unfiltered candidate.' }

    # Reject a relabelled execution.json whose TRX actually executed the moved 10,001-Person graph test.
    $oldOnNew.selector = 'Category!=HigherTierGraph'
    $oldOnNew | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $v2Dir 'execution.json')
    '<TestRun><Results><UnitTestResult testName="OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
        Set-Content -LiteralPath (Join-Path $v2Dir 'input.trx')
    $refused = $null
    try { $null = Get-CoreHealthMeasurement $v2Dir @{ head_sha = $twoTier; id = 9003; run_attempt = 1 } -SourceGitDirectory (Join-Path $fixture '.git') } catch { $refused = $_ }
    if (!$refused -or !$refused.Exception.Message.Contains('higher-tier graph test')) {
        throw 'A relabelled lower-tier core artifact containing the moved 10,001-Person graph test was accepted.'
    }
    Write-Host 'PASS: source-bound core goals, inclusive safety, yellow completion, two-tier selection binding and historical failure retention.'
} finally { Remove-Item -LiteralPath $fixture -Recurse -Force }
