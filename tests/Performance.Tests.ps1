$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\PerformanceSuite.ps1"
. "$root\eng\ScaleRunner.ps1"

$results = Join-Path $root ".ci-results\performance-contract-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $results | Out-Null
$mainValidationSmokes = @()
try {
    # Run MainValidation and MainValidationQueue -CoreSmoke in isolated child processes while this
    # script executes its sleep-bound heartbeat/deadline checks, keeping every assertion intact.
    $pwshExe = (Get-Command pwsh -CommandType Application).Source
    foreach ($smokeScript in @('MainValidation.Tests.ps1', 'MainValidationQueue.Tests.ps1')) {
        $smokeStart = [Diagnostics.ProcessStartInfo]::new($pwshExe)
        $smokeStart.UseShellExecute = $false
        $smokeStart.CreateNoWindow = $true
        $smokeStart.RedirectStandardOutput = $true
        $smokeStart.RedirectStandardError = $true
        $smokeStart.WorkingDirectory = $root
        foreach ($key in @('SCALE_STARTED_AT', 'SCALE_TIMING_FILE', 'SCALE_DEADLINE_AT', 'LANE_STARTED_AT',
            'GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV')) {
            $null = $smokeStart.Environment.Remove($key)
        }
        foreach ($argument in @('-NoProfile', '-File', (Join-Path $PSScriptRoot $smokeScript), '-CoreSmoke')) {
            $smokeStart.ArgumentList.Add($argument)
        }
        $smokeProcess = [Diagnostics.Process]::Start($smokeStart)
        $mainValidationSmokes += @{
            name = $smokeScript
            process = $smokeProcess
            stdout = $smokeProcess.StandardOutput.ReadToEndAsync()
            stderr = $smokeProcess.StandardError.ReadToEndAsync()
        }
    }
    function Write-Result([string] $Outcome = 'Passed', [int] $Total = 1, [string] $Name = $PerformanceTests[0]) {
        @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult testName="$Name" outcome="$Outcome" /></Results>
  <ResultSummary outcome="Completed"><Counters total="$Total" executed="$Total" passed="$Total" failed="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@ | Set-Content (Join-Path $results 'results.trx')
    }
    function Assert-Rejected([scriptblock] $Action, [string] $Reason) {
        $rejected = $false
        try { & $Action } catch { $rejected = $true }
        if (!$rejected) { throw "Performance results accepted $Reason." }
    }
    function Invoke-RunnerProbe([string[]] $Arguments, [string] $Log) {
        $quoted = @('-NoProfile', '-File', "$root\eng\Run-Performance.ps1") + $Arguments |
            ForEach-Object { '"' + $_.Replace('"', '\"') + '"' }
        $process = Start-Process pwsh -ArgumentList $quoted -PassThru -NoNewWindow -RedirectStandardOutput $Log -RedirectStandardError "$Log-errors"
        try {
            if (!$process.WaitForExit(30000)) {
                $process.Kill($true)
                $process.WaitForExit()
                throw 'Runner rejection probe did not terminate within its bounded test deadline.'
            }
            return $process.ExitCode
        } finally {
            $process.Dispose()
        }
    }
    Assert-Rejected { Assert-PerformanceResults $results } 'missing results'
    Write-Result
    Assert-PerformanceResults $results
    foreach ($outcome in @('Failed', 'NotExecuted', 'Skipped', 'Timeout', 'Aborted', '')) {
        Write-Result -Outcome $outcome
        Assert-Rejected { Assert-PerformanceResults $results } $outcome
    }
    Write-Result -Total 0
    Assert-Rejected { Assert-PerformanceResults $results } 'zero discovered tests'
    Write-Result -Name 'Unrelated.passing.test'
    Assert-Rejected { Assert-PerformanceResults $results } 'a different passing test'
    Write-Result
    Copy-Item (Join-Path $results 'results.trx') (Join-Path $results 'stale.trx')
    Assert-Rejected { Assert-PerformanceResults $results } 'duplicate or stale results'
    Remove-Item (Join-Path $results 'stale.trx')
    (Get-Content (Join-Path $results 'results.trx') -Raw).Replace('outcome="Completed"', 'outcome="Failed"') |
        Set-Content (Join-Path $results 'results.trx')
    Assert-Rejected { Assert-PerformanceResults $results } 'an unsuccessful run summary'
    Write-Host 'PASS: performance results require the complete named workload, no skips, and one fresh successful run.'
    $probe = Join-Path $results 'revision-probe'
    New-Item -ItemType Directory $probe | Out-Null
    '{"outcome":"success","revision":"stale"}' | Set-Content (Join-Path $probe 'result.json')
    $exitCode = Invoke-RunnerProbe @('-ExpectedRevision', ('0' * 40), '-ResultsDirectory', $probe) (Join-Path $results 'probe.log')
    if ($exitCode -eq 0) { throw 'A different candidate revision passed performance verification.' }
    $status = Get-Content (Join-Path $probe 'result.json') -Raw | ConvertFrom-Json
    if ($status.outcome -ne 'failure' -or $status.revision -notmatch '^[0-9a-f]{40}$' -or
        $status.expectedRevision -ne ('0' * 40) -or $status.steps.Count -ne 0) {
        throw 'Candidate mismatch was not reported as a fresh failure before test execution.'
    }
    Write-Host 'PASS: candidate mismatch fails before execution with identifiable revision and fresh failure results.'
    $lifecycle = Join-Path $results 'lifecycle'
    $callerDeadline = [Environment]::GetEnvironmentVariable('SCALE_DEADLINE_AT')
    $callerDeadlinePresent = [Environment]::GetEnvironmentVariables().Contains('SCALE_DEADLINE_AT')
    Invoke-ScaleSuite -Suite contract -Label 'Scale contract' -ResultsDirectory $lifecycle -Selection @{} -Verify {
        param($run, $build)
        $running = Get-Content (Join-Path $run 'result.json') -Raw | ConvertFrom-Json
        if ($running.outcome -ne 'running' -or $running.revision -notmatch '^[0-9a-f]{40}$') {
            throw 'Owned commands did not begin with a fresh identifiable running report.'
        }
        New-Item -ItemType Directory $build | Out-Null
        'owned fixture' | Set-Content (Join-Path $build 'fixture.txt')
        Invoke-ScaleProcess success pwsh @('-NoProfile', '-Command', 'Write-Output owned-success; exit 0')
    }
    $status = Get-Content (Join-Path $lifecycle 'result.json') -Raw | ConvertFrom-Json
    if ([Environment]::GetEnvironmentVariables().Contains('SCALE_DEADLINE_AT') -ne $callerDeadlinePresent -or
        [Environment]::GetEnvironmentVariable('SCALE_DEADLINE_AT') -ne $callerDeadline) {
        throw 'Owned-command launch did not restore the caller deadline value and exact presence.'
    }
    if ($status.outcome -ne 'success' -or $status.steps.Count -ne 1 -or $status.steps[0].exitCode -ne 0 -or
        (Test-Path (Join-Path $lifecycle "$($status.runDirectory)\build"))) {
        throw 'Successful shared execution lost command evidence or fixture/build cleanup.'
    }
    $failed = Join-Path $results 'failed-command'
    Assert-Rejected {
        Invoke-ScaleSuite -Suite contract -Label 'Scale contract' -ResultsDirectory $failed -Selection @{} -Verify {
            param($run, $build)
            New-Item -ItemType Directory $build | Out-Null
            Invoke-ScaleProcess failure pwsh @('-NoProfile', '-Command', 'exit 7')
        }
    } 'an unsuccessful owned command'
    $status = Get-Content (Join-Path $failed 'result.json') -Raw | ConvertFrom-Json
    if ($status.outcome -ne 'failure' -or $status.steps.Count -ne 1 -or $status.steps[0].exitCode -ne 7 -or
        (Test-Path (Join-Path $failed "$($status.runDirectory)\build"))) {
        throw 'Failed shared execution lost the failing exit code or skipped cleanup.'
    }
    Write-Host 'PASS: shared scale execution records fresh running/success/failure evidence and cleans owned build trees.'
    if ($IsWindows) {
        $cleanupProbe = Join-Path $results 'held-cleanup-file'
        $lease = @{ file = $null; path = $null }
        try {
            Assert-Rejected {
                Invoke-ScaleSuite -Suite contract -Label 'Owned cleanup refusal' -ResultsDirectory $cleanupProbe -Selection @{} -Verify {
                    param($run, $build)
                    New-Item -ItemType Directory -Path $build | Out-Null
                    $lease.path = Join-Path $build 'e_sqlite3.dll'
                    [IO.File]::WriteAllText($lease.path, 'Fictitious owned cleanup resource, not a native binary.')
                    $lease.file = [IO.FileStream]::new($lease.path, [IO.FileMode]::Open,
                        [IO.FileAccess]::Read, [IO.FileShare]::Read)
                    Invoke-ScaleProcess success pwsh @('-NoProfile', '-Command', 'exit 0')
                }
            } 'a genuinely held cleanup file'
            $status = Get-Content -LiteralPath (Join-Path $cleanupProbe 'result.json') -Raw | ConvertFrom-Json
            $run = Join-Path $cleanupProbe $status.runDirectory
            $observation = Get-Content -LiteralPath (Join-Path $run 'cleanup-failure.json') -Raw | ConvertFrom-Json
            if ($status.outcome -ne 'failure' -or !$status.failure.Contains('e_sqlite3.dll') -or
                $observation.path -ne $lease.path -or $observation.outcome -ne 'failure' -or
                $observation.ownerQuery.operation -ne 'inventory' -or
                $observation.ownerQuery.error -ne 0 -or $observation.ownerQuery.count -gt 32) {
                throw 'Cleanup refusal lost its original failure or bounded exact-resource owner observation.'
            }
        } finally {
            if ($null -ne $lease.file) { $lease.file.Dispose() }
        }
        Write-Host 'PASS: real cleanup refusal remains failed and retains a read-only bounded exact-resource ownership observation.'
    }
    $reportFailureProbe = Join-Path $results 'report-failure-probe.ps1'
    $reportFailurePid = Join-Path $results 'report-failure.pid'
    @'
param([string] $Report, [string] $PidFile)
$ErrorActionPreference = 'Stop'
Start-Sleep -Seconds 10
[IO.File]::WriteAllText($PidFile, $PID.ToString())
New-Item -ItemType Directory -Path "$Report.writing" | Out-Null
Start-Sleep -Seconds 30
'@ | Set-Content -LiteralPath $reportFailureProbe
    $reportFailureStarted = $env:SCALE_STARTED_AT
    $reportFailureStarter = Get-Command Start-Process -CommandType Cmdlet
    $reportFailureIdentity = $null
    $reportFailureTarget = $null
    function Start-Process {
        param([string]$FilePath, [object[]]$ArgumentList, [switch]$PassThru, [switch]$NoNewWindow,
            [string]$RedirectStandardOutput, [string]$RedirectStandardError)
        $process = & $reportFailureStarter @PSBoundParameters
        $script:reportFailureIdentity = @{ id = $process.Id; startedAt = $process.StartTime.ToUniversalTime() }
        New-Item -ItemType Directory -Path "$reportFailureTarget.writing" | Out-Null
        return $process
    }
    try {
        $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.ToString('O')
        $reportRefusal = $null
        try {
            Invoke-ScaleSuite -Suite contract -Label 'Blocked scale report' `
                -ResultsDirectory (Join-Path $results 'blocked-report') -Selection @{} -Verify {
                    param($run, $build)
                    $script:reportFailureTarget = Join-Path $run 'result.json'
                    Invoke-ScaleProcess report-failure pwsh @('-NoProfile', '-File', $reportFailureProbe,
                        (Join-Path $run 'result.json'), $reportFailurePid)
                }
        } catch { $reportRefusal = $_ }
        if (!$reportRefusal -or !$reportRefusal.ToString().Contains('result.json.writing') -or
            !$reportFailureIdentity -or $reportFailureIdentity.id -le 0) {
            throw 'The report-failure probe did not retain an actual launch and reporting refusal.'
        }
        $childId = $reportFailureIdentity.id
        $child = Get-Process -Id $childId -ErrorAction SilentlyContinue
        try {
            if ($null -ne $child -and !$child.HasExited -and
                $child.StartTime.ToUniversalTime() -eq $reportFailureIdentity.startedAt) {
                Stop-Process -Id $childId -Force
                throw 'Report writing failure prevented termination of the owned command.'
            }
        } finally { if ($child) { $child.Dispose() } }
    } finally {
        Remove-Item Function:\Start-Process
        $env:SCALE_STARTED_AT = $reportFailureStarted
    }
    Write-Host 'PASS: report writing failure cannot prevent owned-command termination.'
    $heartbeatProbe = Join-Path $results 'heartbeat-probe.ps1'
    @'
param([string] $Report, [string] $Transport)
$ErrorActionPreference = 'Stop'
function Write-Progress([string] $Message) {
    if ($Transport -eq 'timing-file') {
        Add-Content -LiteralPath $env:SCALE_TIMING_FILE -Value $Message
    } else { Write-Output $Message }
}
Write-Progress 'SCALE BEGIN heartbeat-probe'
$first = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json
$deadline = [Environment]::GetEnvironmentVariable('SCALE_DEADLINE_AT')
if (!$deadline -or [DateTimeOffset]::Parse($deadline) -ne
    ([DateTimeOffset] $first.startedAt).AddSeconds($first.ceilingSeconds)) {
    throw 'The owned process did not inherit the original whole-suite deadline.'
}
Start-Sleep -Seconds 6
$current = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json
if ($current.activeCommand -ne 'heartbeat-probe' -or $current.activePhase -ne 'heartbeat-probe' -or
    $current.executionSeconds -le ($first.executionSeconds + 2) -or
    $current.lastProgress -ne 'SCALE BEGIN heartbeat-probe') {
    throw 'The running command report did not retain fresh active-phase evidence.'
}
Write-Progress 'SCALE END heartbeat-probe; outcome=Passed'
'@ | Set-Content -LiteralPath $heartbeatProbe
    $heartbeatRunner = Join-Path $results 'heartbeat-runner.ps1'
    @'
param([string]$Root, [string]$Results, [string]$Probe, [string]$Transport)
$ErrorActionPreference = 'Stop'
. "$Root\eng\ScaleRunner.ps1"
$heartbeatResults = Join-Path $Results "heartbeat-$Transport"
if ($Transport -eq 'stdout-with-inherited-timing-file') {
    $env:SCALE_TIMING_FILE = Join-Path $Results 'scale-measurements.log'
    'SCALE BEGIN unrelated-run' | Set-Content -LiteralPath $env:SCALE_TIMING_FILE
}
Invoke-ScaleSuite -Suite contract -Label "Scale heartbeat $Transport" -ResultsDirectory $heartbeatResults -Selection @{} -Verify {
    param($run, $build)
    if ($Transport -ne 'stdout-with-inherited-timing-file') {
        $env:SCALE_TIMING_FILE = Join-Path $run 'scale-measurements.log'
    }
    Invoke-ScaleProcess heartbeat-probe pwsh @('-NoProfile', '-File', $Probe,
        (Join-Path $run 'result.json'), $Transport)
}
$status = Get-Content -LiteralPath (Join-Path $heartbeatResults 'result.json') -Raw | ConvertFrom-Json
if ($status.lastProgress -ne 'SCALE END heartbeat-probe; outcome=Passed' -or
    $status.lastActivePhase -ne 'heartbeat-probe' -or $status.activePhase) {
    throw "Final progress did not retain the completed $Transport phase."
}
'@ | Set-Content -LiteralPath $heartbeatRunner
    $heartbeatProcs = [Collections.Generic.List[object]]::new()
    try {
        foreach ($transport in @('stdout', 'timing-file', 'stdout-with-inherited-timing-file')) {
            $hbStart = [Diagnostics.ProcessStartInfo]::new($pwshExe)
            $hbStart.UseShellExecute = $false
            $hbStart.CreateNoWindow = $true
            $hbStart.RedirectStandardOutput = $true
            $hbStart.RedirectStandardError = $true
            $hbStart.WorkingDirectory = $root
            foreach ($hbArg in @('-NoProfile', '-File', $heartbeatRunner, $root, $results, $heartbeatProbe, $transport)) {
                $hbStart.ArgumentList.Add($hbArg)
            }
            $hbProc = [Diagnostics.Process]::Start($hbStart)
            $heartbeatProcs.Add(@{
                transport = $transport; process = $hbProc
                stdout = $hbProc.StandardOutput.ReadToEndAsync(); stderr = $hbProc.StandardError.ReadToEndAsync()
            })
        }
        foreach ($hb in $heartbeatProcs) {
            if (!$hb.process.WaitForExit(60000)) {
                $hb.process.Kill($true); $hb.process.WaitForExit()
                throw "Heartbeat probe $($hb.transport) exceeded its bounded test deadline."
            }
            $hbOut = $hb.stdout.GetAwaiter().GetResult()
            $hbErr = $hb.stderr.GetAwaiter().GetResult()
            if ($hbOut) { [Console]::Out.Write($hbOut) }
            if ($hb.process.ExitCode -ne 0) {
                throw "Heartbeat probe $($hb.transport) failed (exit $($hb.process.ExitCode)):`n$hbErr"
            }
        }
    } finally {
        foreach ($hb in $heartbeatProcs) {
            if (!$hb.process.HasExited) { $hb.process.Kill($true); $hb.process.WaitForExit() }
            $hb.process.Dispose()
        }
    }
    Write-Host 'PASS: stdout and current-run timing files retain live and final phase evidence, ignoring unrelated inherited logs.'
    $diagnostic = Join-Path $results 'diagnostic-only'
    $deadlineProbe = Join-Path $results 'observation-deadline.ps1'
    @'
param([string] $Report)
$ErrorActionPreference = 'Stop'
$result = Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json
$deadline = [DateTimeOffset]::Parse($env:SCALE_DEADLINE_AT)
if ($deadline -ne ([DateTimeOffset]$result.startedAt).AddSeconds(900)) {
    throw 'Diagnostic held work inherited the acceptance deadline instead of the observation deadline.'
}
if ($result.ceilingSeconds -ne 660 -or !$result.diagnosticOnly) {
    throw 'Deadline propagation changed the original acceptance policy.'
}
Write-Output 'captured-diagnostic-deadline'
'@ | Set-Content -LiteralPath $deadlineProbe
    Assert-Rejected {
        Invoke-ScaleSuite -Suite contract -Label 'Diagnostic observation' -ResultsDirectory $diagnostic `
            -ObservationSeconds 900 -Selection @{} -Verify {
                param($run, $build)
                Invoke-ScaleProcess observation-deadline pwsh @('-NoProfile', '-File', $deadlineProbe,
                    (Join-Path $run 'result.json'))
            }
    } 'diagnostic observation as successful candidate verification'
    $status = Get-Content (Join-Path $diagnostic 'result.json') -Raw | ConvertFrom-Json
    if ($status.outcome -ne 'diagnostic_complete' -or !$status.diagnosticOnly -or
        $status.observedOutcome -ne 'success' -or $status.ceilingSeconds -ne 660 -or $status.observationSeconds -ne 900 -or
        $status.steps.Count -ne 1 -or $status.steps[0].exitCode -ne 0) {
        throw 'Extended observation did not retain the unchanged budget and non-verifying outcome.'
    }
    $priorStarted = $env:SCALE_STARTED_AT
    try {
        $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddSeconds(-659).ToString('O')
        $overBudget = Join-Path $results 'diagnostic-over-budget'
        Assert-Rejected {
            Invoke-ScaleSuite -Suite contract -Label 'Over-budget observation' -ResultsDirectory $overBudget `
                -ObservationSeconds 900 -Selection @{} -Verify {
                    param($run, $build)
                    Invoke-ScaleProcess observed pwsh @('-NoProfile', '-Command', 'Start-Sleep -Seconds 2; Write-Output observed-completion')
                }
        } 'observed completion beyond the original verification budget'
        $status = Get-Content (Join-Path $overBudget 'result.json') -Raw | ConvertFrom-Json
        if ($status.outcome -ne 'timed_out' -or $status.observedOutcome -ne 'success' -or
            !$status.diagnosticOnly -or $status.executionSeconds -le 660 -or $status.steps[0].exitCode -ne 0) {
            throw 'Completing within the observation window erased the original 660-second failure.'
        }
    } finally { $env:SCALE_STARTED_AT = $priorStarted }
    Write-Host 'PASS: extended observation never passes candidate verification or erases an exceeded original budget.'
    $started = $env:SCALE_STARTED_AT
    try {
        $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddMinutes(-12).ToString('O')
        $expired = Join-Path $results 'expired-probe'
        $exitCode = Invoke-RunnerProbe @('-ResultsDirectory', $expired) (Join-Path $results 'expired.log')
        if ($exitCode -eq 0) { throw 'Exhausted setup budget passed performance verification.' }
        $status = Get-Content (Join-Path $expired 'result.json') -Raw | ConvertFrom-Json
        if ($status.outcome -ne 'timed_out' -or $status.steps.Count -ne 0 -or $status.executionSeconds -le 660) {
            throw 'Performance setup did not consume the shared execution budget.'
        }
        # Leave setup room to admit the held child; its original 660-second ceiling still expires.
        $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddSeconds(-657).ToString('O')
        $held = Join-Path $results 'held-command'
        Assert-Rejected {
            Invoke-ScaleSuite -Suite contract -Label 'Scale contract' -ResultsDirectory $held -Selection @{} -Verify {
                param($run, $build)
                New-Item -ItemType Directory $build | Out-Null
                Invoke-ScaleProcess held pwsh @('-NoProfile', '-Command', '[Console]::WriteLine($PID); Start-Sleep -Seconds 30')
            }
        } 'a held owned command'
        $status = Get-Content (Join-Path $held 'result.json') -Raw | ConvertFrom-Json
        $run = Join-Path $held $status.runDirectory
        $childId = [int](Get-Content (Join-Path $run 'held.log') -TotalCount 1)
        $child = Get-Process -Id $childId -ErrorAction SilentlyContinue
        if ($null -ne $child) {
            Stop-Process -Id $childId -Force
            throw 'Timed-out shared execution left its owned command running.'
        }
        if ($status.outcome -ne 'timed_out' -or $status.steps.Count -ne 1 -or
            (Test-Path (Join-Path $run 'build'))) {
            throw 'Held execution did not fail closed, report the command, and clean after termination.'
        }
    } finally {
        $env:SCALE_STARTED_AT = $started
    }
    Write-Host 'PASS: exhausted setup starts no commands; held owned execution is terminated before cleanup and remains timed out.'
    $runner = Get-Content "$root\eng\Run-CiLane.ps1" -Raw
    if ($runner -notmatch "'--filter', 'Category!=Performance'") {
        throw 'Ordinary filesystem execution must exclude only the complete performance category.'
    }
    $workflow = Get-Content "$root\.github\workflows\scale-verification.yml" -Raw
    foreach ($required in @('workflow_dispatch:', 'probe-guard:',
        '!inputs.cleanup_signing_probe && !inputs.prefix_only_diagnostic && !inputs.extended_observation',
        'main-validation.yml', 'timeout-minutes: 30', 'SCALE_STARTED_AT=',
        'TESTED_REVISION=', 'if-no-files-found: error')) {
        if (!$workflow.Contains($required)) { throw "Specialized scale probe workflow is missing $required" }
    }
    if ($workflow -match '(?m)^  non-ui-performance:') {
        throw 'scale-verification.yml must not expose an un-gated default non-ui-performance workload; full validation lives in main-validation.yml.'
    }
    if ($workflow -match '(?m)^  (pull_request|push|schedule|workflow_run|workflow_call):' -or
        $workflow.Contains('non-ui-cohort-pilot') -or $workflow.Contains('non_ui_cohort_pilot') -or
        $workflow.Contains('rich_cohort_pilot') -or
        $workflow -notmatch 'if:\s*\$\{\{\s*always\(\)\s*\}\}') {
        throw 'scale-verification.yml must be strictly manual workflow_dispatch for specialized diagnostic probes only (no workflow_call, automatic triggers, or duplicated cohort pilots), with diagnostic artifacts even after failure.'
    }
    $richSampleWf = Get-Content "$root\.github\workflows\rich-cohort-sample.yml" -Raw
    foreach ($required in @('timeout-minutes: 13', 'SCALE_STARTED_AT=', 'if-no-files-found: error',
        'Invoke-ScaleWorker.ps1 -Stage Start -Worker non-ui-performance')) {
        if (!$richSampleWf.Contains($required)) { throw "Unified cohort sample workflow is missing $required" }
    }
    $ci = Get-Content "$root\.github\workflows\ci.yml" -Raw
    $scaleInput = [regex]::Match($ci, '(?ms)^      run_scale_verification:\r?\n(?<body>.*?)(?=^      [\w-]+:|^permissions:|\z)').Groups['body'].Value
    if ($scaleInput -notmatch '(?s)description:[^\r\n]+\s+required: false\s+default: false\s+type: boolean') {
        throw 'Registered CI must expose an opt-in Boolean scale verification input, defaulting to false.'
    }
    $bridge = [regex]::Match($ci, '(?ms)^  scale-verification:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    foreach ($required in @(
        'if: ${{ github.event_name == ''workflow_dispatch'' && !inputs.core_capacity_diagnostic && inputs.run_scale_verification && !inputs.run_release_verification }}',
        'uses: ./.github/workflows/main-validation-diagnostic.yml',
        'mode: diagnostic-manual',
        'revision: ${{ github.sha }}'
    )) {
        if (!$bridge.Contains($required)) { throw "Manual scale bridge is missing $required" }
    }
    if ($bridge -match '(?m)^\s+(steps|runs-on|needs|run):' -or $bridge -match 'contents:\s*write|actions:\s*write' -or $ci.Contains('Run-Performance.ps1')) {
        throw 'The manual bridge must call the read-only unified diagnostic workflow, not duplicate or acquire write credentials.'
    }
    $aggregate = [regex]::Match($ci, '(?ms)^  ci:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    if (!$aggregate.Contains('needs: [core, filesystem, desktop, high-resolution]')) {
        throw 'The stable required CI aggregate must depend on all four required lanes, outside explicit scale.'
    }
    Write-Host 'PASS: registered CI offers only manual opt-in reuse at its exact dispatch commit, outside the four required smoke lanes.'
    Write-Host 'PASS: ordinary selection and separate nightly/manual candidate-bound execution preserve their contracts.'
    foreach ($smoke in $mainValidationSmokes) {
        if (!$smoke.process.WaitForExit(180000)) {
            $smoke.process.Kill($true)
            $smoke.process.WaitForExit()
            throw "$($smoke.name) -CoreSmoke exceeded its bounded test deadline."
        }
        $smokeStdout = $smoke.stdout.GetAwaiter().GetResult()
        $smokeStderr = $smoke.stderr.GetAwaiter().GetResult()
        if ($smokeStdout) { [Console]::Out.Write($smokeStdout) }
        if ($smokeStderr) { [Console]::Error.Write($smokeStderr) }
        if ($smoke.process.ExitCode -ne 0) {
            throw "$($smoke.name) -CoreSmoke failed with exit code $($smoke.process.ExitCode)."
        }
    }
} finally {
    foreach ($smoke in $mainValidationSmokes) {
        if (!$smoke.process.HasExited) {
            $smoke.process.Kill($true)
            $smoke.process.WaitForExit()
        }
        $smoke.process.Dispose()
    }
    Remove-Item $results -Recurse -Force
}
