param([string]$Assembly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\HigherTierGraphSuite.ps1"
. "$root\eng\ScaleRunner.ps1"

function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    if (!$rejected) { throw "Higher-tier graph contract accepted $Reason." }
}

function Get-DiscoveredTestsMap([string]$TargetAssembly, [string[]]$Filters) {
    $dotnetExe = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $launched = [Collections.Generic.List[object]]::new()
    try {
        foreach ($filter in $Filters) {
            $start = [Diagnostics.ProcessStartInfo]::new($dotnetExe)
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            $start.ArgumentList.Add('test')
            $start.ArgumentList.Add($TargetAssembly)
            $start.ArgumentList.Add('--list-tests')
            if ($filter) {
                $start.ArgumentList.Add('--filter')
                $start.ArgumentList.Add($filter)
            }
            $process = [Diagnostics.Process]::Start($start)
            $launched.Add(@{
                filter = $filter
                process = $process
                stdout = $process.StandardOutput.ReadToEndAsync()
                stderr = $process.StandardError.ReadToEndAsync()
            })
        }
        $results = @{}
        foreach ($item in $launched) {
            if (!$item.process.WaitForExit(120000)) {
                $item.process.Kill($true)
                $item.process.WaitForExit()
                throw "dotnet test --list-tests timed out (filter='$($item.filter)')."
            }
            $outText = $item.stdout.GetAwaiter().GetResult()
            $errText = $item.stderr.GetAwaiter().GetResult()
            if ($item.process.ExitCode -ne 0) {
                throw "dotnet test --list-tests failed (filter='$($item.filter)'): $outText`n$errText"
            }
            $lines = @($outText -split '\r?\n')
            $marker = [Array]::IndexOf($lines, 'The following Tests are available:')
            if ($marker -lt 0) { throw "Test discovery header missing (filter='$($item.filter)'): $outText`n$errText" }
            $discovered = [Collections.Generic.List[string]]::new()
            for ($i = $marker + 1; $i -lt $lines.Count; $i++) {
                if ($lines[$i] -match '^\s{4}(\S.*)$') { $discovered.Add($Matches[1].Trim()) }
            }
            $results[$item.filter] = @($discovered.ToArray())
        }
        return $results
    } finally {
        foreach ($item in $launched) {
            if (!$item.process.HasExited) { $item.process.Kill($true); $item.process.WaitForExit() }
            $item.process.Dispose()
        }
    }
}

function Start-GraphRunnerProbe([string]$ScriptPath, [string[]]$Arguments, [string]$Log, [hashtable]$ExtraEnvironment = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh -CommandType Application).Source)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = Split-Path (Split-Path $ScriptPath -Parent) -Parent
    foreach ($argument in @('-NoProfile', '-File', $ScriptPath) + $Arguments) {
        $start.ArgumentList.Add($argument)
    }
    foreach ($key in @('LANE_STARTED_AT', 'SCALE_STARTED_AT', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
        'GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV')) {
        $null = $start.Environment.Remove($key)
    }
    foreach ($key in $ExtraEnvironment.Keys) {
        $start.Environment[$key] = [string]$ExtraEnvironment[$key]
    }
    $process = [Diagnostics.Process]::Start($start)
    return @{
        process = $process
        stdout = $process.StandardOutput.ReadToEndAsync()
        stderr = $process.StandardError.ReadToEndAsync()
        log = $Log
    }
}

function Wait-GraphRunnerProbe($Handle) {
    try {
        if (!$Handle.process.WaitForExit(120000)) {
            $Handle.process.Kill($true)
            $Handle.process.WaitForExit()
            throw 'Higher-tier graph runner probe exceeded its bounded test deadline.'
        }
        [IO.File]::WriteAllText($Handle.log, $Handle.stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText("$($Handle.log)-errors", $Handle.stderr.GetAwaiter().GetResult())
        return $Handle.process.ExitCode
    } finally {
        if (!$Handle.process.HasExited) { $Handle.process.Kill($true); $Handle.process.WaitForExit() }
        $Handle.process.Dispose()
    }
}

function Invoke-GraphRunnerProbe([string]$ScriptPath, [string[]]$Arguments, [string]$Log, [hashtable]$ExtraEnvironment = @{}) {
    $handle = Start-GraphRunnerProbe $ScriptPath $Arguments $Log $ExtraEnvironment
    return Wait-GraphRunnerProbe $handle
}

$movedTest = 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
$work = Join-Path $root ('.ci-results\htg-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$revHandle = $null
$expHandle = $null
$v1Handle = $null
$v2Handle = $null
try {
    # Kick off independent isolated runner probes early so they overlap with assembly discovery and TRX validation.
    $probe = Join-Path $work 'revision-probe'
    New-Item -ItemType Directory -Path $probe | Out-Null
    '{"outcome":"success","revision":"stale"}' | Set-Content -LiteralPath (Join-Path $probe 'result.json')
    $expired = Join-Path $work 'expired-probe'
    $revHandle = Start-GraphRunnerProbe "$root\eng\Run-HigherTierGraph.ps1" @('-ExpectedRevision', ('0' * 40), '-ResultsDirectory', $probe) (Join-Path $work 'rev-probe.log')
    $expHandle = Start-GraphRunnerProbe "$root\eng\Run-HigherTierGraph.ps1" @('-ResultsDirectory', $expired) (Join-Path $work 'exp-probe.log') `
        @{ SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddMinutes(-12).ToString('O') }

    # Prepare isolated v1 and v2 git fixtures and launch both probes in parallel.
    $fixtureV1 = Join-Path $work 'fixture-v1'
    $fixtureV2 = Join-Path $work 'fixture-v2'
    New-Item -ItemType Directory -Path (Join-Path $fixtureV1 'eng'), (Join-Path $fixtureV1 'tests\OrgExplorer.Core.Tests') -Force | Out-Null
    foreach ($name in @('Run-HigherTierGraph.ps1', 'HigherTierGraphSuite.ps1', 'ScaleRunner.ps1', 'ScaleCleanupPolicy.ps1', 'FilesystemHealth.ps1', 'TimingPolicy.ps1')) {
        Copy-Item -LiteralPath (Join-Path $root "eng\$name") -Destination (Join-Path $fixtureV1 "eng\$name")
    }
    @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject>
    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $fixtureV1 'tests\OrgExplorer.Core.Tests\OrgExplorer.Core.Tests.csproj')
    @'
using Xunit;
namespace OrgExplorer.Core.Tests;
public class ReportingImportTests {
    [Fact]
    public void Lower_tier_case_must_not_run_in_higher_tier() => throw new System.InvalidOperationException("Lower-tier test ran in higher-tier graph runner.");

    [Fact]
    [Trait("Category", "HigherTierGraph")]
    public void Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap() => Assert.True(true);
}
'@ | Set-Content -LiteralPath (Join-Path $fixtureV1 'tests\OrgExplorer.Core.Tests\ReportingImportTests.cs')
    ".ci-results/`ntests/OrgExplorer.Core.Tests/packages.lock.json`n" | Set-Content -LiteralPath (Join-Path $fixtureV1 '.gitignore') -NoNewline
    '{"version":"ci-retry-v1"}' | Set-Content -LiteralPath (Join-Path $fixtureV1 'eng\ci-acceptance-policy.json')
    git -C $fixtureV1 init --quiet -b main
    git -C $fixtureV1 -c core.autocrlf=false add .
    git -C $fixtureV1 -c core.autocrlf=false -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'v1 source without two-tier split'
    if ($LASTEXITCODE -ne 0) { throw 'Higher-tier graph v1 fixture commit failed.' }
    $v1Sha = (git -C $fixtureV1 rev-parse HEAD).Trim()

    Copy-Item -LiteralPath $fixtureV1 -Destination $fixtureV2 -Recurse
    '{"version":"ci-two-tier-v2"}' | Set-Content -LiteralPath (Join-Path $fixtureV2 'eng\ci-acceptance-policy.json')
    git -C $fixtureV2 -c core.autocrlf=false add eng/ci-acceptance-policy.json
    git -C $fixtureV2 -c core.autocrlf=false -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'v2 two-tier split source'
    if ($LASTEXITCODE -ne 0) { throw 'Higher-tier graph v2 fixture commit failed.' }
    $v2Sha = (git -C $fixtureV2 rev-parse HEAD).Trim()

    $v1Results = Join-Path $fixtureV1 '.ci-results\v1-refused'
    $v2Results = Join-Path $fixtureV2 '.ci-results\higher-tier-graph'
    $v1Handle = Start-GraphRunnerProbe (Join-Path $fixtureV1 'eng\Run-HigherTierGraph.ps1') `
        @('-ExpectedRevision', $v1Sha, '-RunId', '77', '-RunAttempt', '1', '-ResultsDirectory', '.ci-results\v1-refused') (Join-Path $work 'v1-fixture.log')
    $v2Handle = Start-GraphRunnerProbe (Join-Path $fixtureV2 'eng\Run-HigherTierGraph.ps1') `
        @('-ExpectedRevision', $v2Sha, '-RunId', '77', '-RunAttempt', '1', '-ResultsDirectory', '.ci-results\higher-tier-graph') (Join-Path $work 'v2-fixture.log')

    # 1. Prove disjointness and completeness on the real compiled OrgExplorer.Core.Tests assembly (discovery only, no 10,001-Person execution).
    $assemblyPath = $null
    if ($Assembly) {
        $assemblyPath = (Resolve-Path -LiteralPath $Assembly).Path
    } else {
        $buildDir = Join-Path $work 'b'
        $restoreOut = & dotnet restore --artifacts-path $buildDir (Join-Path $root 'tests\OrgExplorer.Core.Tests') --locked-mode 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Core test restore failed during tier-selection contract check: $($restoreOut -join "`n")" }
        $buildOut = & dotnet build --artifacts-path $buildDir (Join-Path $root 'tests\OrgExplorer.Core.Tests') -c Release --no-restore 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Core test build failed during tier-selection contract check: $($buildOut -join "`n")" }
        $assemblyPath = Join-Path $buildDir 'bin\OrgExplorer.Core.Tests\release\OrgExplorer.Core.Tests.dll'
    }
    Assert (Test-Path -LiteralPath $assemblyPath -PathType Leaf) "Compiled core test assembly missing: $assemblyPath"

    $discovered = Get-DiscoveredTestsMap $assemblyPath @('', 'Category!=HigherTierGraph', 'Category=HigherTierGraph', 'Category=Filesystem', 'Category=Runner')
    $allTests = @($discovered[''])
    $lowerTests = @($discovered['Category!=HigherTierGraph'])
    $higherTests = @($discovered['Category=HigherTierGraph'])

    Assert ($allTests.Count -gt 50) "Unexpectedly small core test set: $($allTests.Count)"
    Assert ($higherTests.Count -eq 1 -and $higherTests[0] -ceq $movedTest) `
        "Higher-tier graph selection must contain ONLY the 10,001-Person reporting-chain test; found: $($higherTests -join ', ')"
    Assert ($lowerTests -cnotcontains $movedTest) 'Moved 10,001-Person graph test was not excluded from lower-tier core selection.'

    $lowerSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($t in $lowerTests) { $null = $lowerSet.Add($t) }
    foreach ($t in $higherTests) {
        Assert (!$lowerSet.Contains($t)) "Lower-tier and higher-tier selections overlap on: $t"
    }
    $union = @($lowerTests + $higherTests)
    Assert ($union.Count -eq $allTests.Count -and
        !(Compare-Object @($allTests | Sort-Object) @($union | Sort-Object) -CaseSensitive)) `
        "Disjoint tier selections lost or duplicated core tests (all=$($allTests.Count), lower=$($lowerTests.Count), higher=$($higherTests.Count))."

    foreach ($retained in @(
        'OrgExplorer.Core.Tests.ReportingImportTests.Batch_impact_counts_each_Person_once_and_existing_actions_overlap_without_counting_Add_baselines',
        'OrgExplorer.Core.Tests.ReportingImportTests.Archived_people_stay_archived_on_partial_updates_and_reactivate_with_same_batch_Manager',
        'OrgExplorer.Core.Tests.WorkspaceCompatibilityTests.Unsupported_future_workspace_version_is_refused_without_mutating_files',
        'OrgExplorer.Core.Tests.DesktopScenarioRunnerTests.Required_desktop_partitions_cover_every_scenario_once'
    )) {
        if ($allTests -ccontains $retained) {
            Assert ($lowerSet.Contains($retained)) "Required lower-tier core check disappeared from lower-tier selection: $retained"
        }
    }
    # Verify remaining ReportingImportTests, Category=Filesystem, and Category=Runner stay in lower-tier selection.
    $allReporting = @($allTests | Where-Object { $_.StartsWith('OrgExplorer.Core.Tests.ReportingImportTests.', [StringComparison]::Ordinal) })
    $lowerReporting = @($lowerTests | Where-Object { $_.StartsWith('OrgExplorer.Core.Tests.ReportingImportTests.', [StringComparison]::Ordinal) })
    Assert ($allReporting.Count -gt 10 -and $lowerReporting.Count -eq ($allReporting.Count - 1)) `
        "Only one ReportingImportTests case may move (all=$($allReporting.Count), lower=$($lowerReporting.Count))."
    $filesystemInCore = @($discovered['Category=Filesystem'])
    $runnerInCore = @($discovered['Category=Runner'])
    Assert ($filesystemInCore.Count -gt 0 -and $runnerInCore.Count -gt 0) 'Expected Category=Filesystem and Category=Runner cases in OrgExplorer.Core.Tests.'
    foreach ($t in @($filesystemInCore + $runnerInCore)) {
        Assert ($lowerSet.Contains($t)) "Lower-tier core dropped required categorized test: $t"
    }
    Write-Host "PASS: real OrgExplorer.Core.Tests discovery is disjoint and complete (lower=$($lowerTests.Count), higher=1, all=$($allTests.Count))."

    # 2. Prove TRX validators for higher-tier graph and lower-tier core exclusion.
    $trxDir = Join-Path $work 'trx'
    New-Item -ItemType Directory -Path $trxDir -Force | Out-Null
    function Write-GraphTrx([string]$Directory, [string]$Outcome = 'Passed', [int]$Total = 1, [string]$Name = $movedTest, [string]$ExtraTest = '') {
        $rows = "<UnitTestResult testName=`"$Name`" outcome=`"$Outcome`" />"
        if ($ExtraTest) { $rows += "<UnitTestResult testName=`"$ExtraTest`" outcome=`"Passed`" />" }
        $passed = if ($Outcome -ceq 'Passed') { $Total } else { 0 }
        $failed = if ($Outcome -ceq 'Failed') { 1 } else { 0 }
        $notExecuted = if ($Outcome -cin @('NotExecuted', 'Skipped')) { 1 } else { 0 }
        $executed = $Total - $notExecuted
        @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>$rows</Results>
  <ResultSummary outcome="Completed"><Counters total="$Total" executed="$executed" passed="$passed" failed="$failed" notExecuted="$notExecuted" /></ResultSummary>
</TestRun>
"@ | Set-Content -LiteralPath (Join-Path $Directory 'results.trx')
    }

    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'missing TRX'
    Write-GraphTrx $trxDir
    $summary = Assert-HigherTierGraphResults $trxDir
    Assert ($summary.total -eq 1 -and $summary.passed -eq 1 -and $summary.tests[0] -ceq $movedTest) 'Valid higher-tier graph TRX was rejected.'
    foreach ($outcome in @('Failed', 'NotExecuted', 'Skipped', 'Timeout', 'Aborted', '')) {
        Write-GraphTrx $trxDir -Outcome $outcome
        Assert-Rejected { Assert-HigherTierGraphResults $trxDir } "outcome $outcome"
    }
    Write-GraphTrx $trxDir -Total 0
    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'zero discovered tests'
    Write-GraphTrx $trxDir -Name 'OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview'
    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'a different passing test'
    Write-GraphTrx $trxDir -Total 2 -ExtraTest 'OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview'
    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'an extra test alongside the moved test'
    Write-GraphTrx $trxDir
    Copy-Item -LiteralPath (Join-Path $trxDir 'results.trx') -Destination (Join-Path $trxDir 'stale.trx')
    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'duplicate TRX files'
    Remove-Item -LiteralPath (Join-Path $trxDir 'stale.trx')
    (Get-Content -LiteralPath (Join-Path $trxDir 'results.trx') -Raw).Replace('outcome="Completed"', 'outcome="Failed"') |
        Set-Content -LiteralPath (Join-Path $trxDir 'results.trx')
    Assert-Rejected { Assert-HigherTierGraphResults $trxDir } 'an unsuccessful ResultSummary'

    # Lower-tier core TRX exclusion checks
    $lowerTrxDir = Join-Path $work 'lower-trx'
    New-Item -ItemType Directory -Path $lowerTrxDir -Force | Out-Null
    Write-GraphTrx $lowerTrxDir -Name 'OrgExplorer.Core.Tests.ReportingImportTests.Email_only_partial_update_has_visible_no_change_preview'
    Assert-LowerTierCoreTrxResults -Directory $lowerTrxDir -ExpectedSelector 'Category!=HigherTierGraph'
    Write-GraphTrx $lowerTrxDir -Name $movedTest
    Assert-Rejected { Assert-LowerTierCoreTrxResults -Directory $lowerTrxDir -ExpectedSelector 'Category!=HigherTierGraph' } 'lower-tier core TRX containing moved higher-tier graph test'
    Assert-LowerTierCoreTrxResults -Directory $lowerTrxDir -ExpectedSelector 'all'
    Write-Host 'PASS: higher-tier graph TRX validator and lower-tier core exclusion guard enforce exact disjoint coverage.'

    # 3. Verify candidate mismatch and budget expiry probes launched at start.
    $exitCode = Wait-GraphRunnerProbe $revHandle; $revHandle = $null
    $expExitCode = Wait-GraphRunnerProbe $expHandle; $expHandle = $null
    $status = Get-Content -LiteralPath (Join-Path $probe 'result.json') -Raw | ConvertFrom-Json
    Assert ($exitCode -ne 0 -and $status.outcome -ceq 'failure' -and $status.revision -cmatch '^[0-9a-f]{40}$' -and
        $status.expectedRevision -ceq ('0' * 40) -and $status.steps.Count -eq 0) `
        'Higher-tier graph runner accepted a mismatched candidate or launched commands before refusing.'
    $expStatus = Get-Content -LiteralPath (Join-Path $expired 'result.json') -Raw | ConvertFrom-Json
    Assert ($expExitCode -ne 0 -and $expStatus.outcome -ceq 'timed_out' -and $expStatus.steps.Count -eq 0 -and $expStatus.executionSeconds -gt 660) `
        'Higher-tier graph runner did not enforce the shared setup-through-cleanup execution budget.'
    Write-Host 'PASS: Run-HigherTierGraph.ps1 refuses candidate mismatch and expired budget before execution.'

    # 4. Verify v1 refusal and v2 end-to-end execution + suite result validator.
    $v1ExitCode = Wait-GraphRunnerProbe $v1Handle; $v1Handle = $null
    $v1Report = Get-Content -LiteralPath (Join-Path $v1Results 'result.json') -Raw | ConvertFrom-Json
    Assert ($v1ExitCode -ne 0 -and $v1Report.outcome -ceq 'failure' -and $v1Report.steps.Count -eq 0) `
        'Higher-tier graph runner accepted a historical ci-retry-v1 source.'

    # Overlap Step 5 cleanup contract while v2-fixture finishes if still running.
    $runnerSource = Get-Content -LiteralPath (Join-Path $root 'eng\Run-HigherTierGraph.ps1') -Raw
    Assert ($runnerSource.Contains('-ShortBuildPath') -and !$runnerSource.Contains('Remove-Item')) `
        'Run-HigherTierGraph.ps1 must use Invoke-ScaleSuite -ShortBuildPath instead of raw Remove-Item cleanup inside -Verify.'

    $cleanupPassed = $false
    if ($IsWindows) {
        $cleanupDir = Join-Path $work 'short-build-cleanup'
        $held = @{ file = $null; path = $null; build = $null }
        try {
            $caught = $null
            try {
                Invoke-ScaleSuite -Suite 'higher-tier-graph' -Label 'Higher-tier graph cleanup contract' `
                    -ResultsDirectory $cleanupDir -Selection @{} -ShortBuildPath -Verify {
                        param($run, $build)
                        $held.build = $build
                        Assert ($build -cmatch '\\\.ci-results\\b-[0-9a-f]{8}\z') `
                            "Expected short build path under .ci-results\b-<8hex>, got: $build"
                        New-Item -ItemType Directory -Path $build -Force | Out-Null
                        $held.path = Join-Path $build 'locked-artifact.bin'
                        [IO.File]::WriteAllText($held.path, 'Held owned build file for cleanup contract regression.')
                        $held.file = [IO.FileStream]::new($held.path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                        throw 'Simulated higher-tier graph test failure'
                    }
            } catch { $caught = $_.Exception.Message }
            Assert ($null -ne $caught -and $caught.Contains('Simulated higher-tier graph test failure') -and
                $caught.Contains('locked-artifact.bin')) `
                "Short-build cleanup failure masked the original test failure or lost cleanup refusal: $caught"
            $cleanupStatus = Get-Content -LiteralPath (Join-Path $cleanupDir 'result.json') -Raw | ConvertFrom-Json
            $cleanupRunDir = Join-Path $cleanupDir $cleanupStatus.runDirectory
            $cleanupObsPath = Join-Path $cleanupRunDir 'cleanup-failure.json'
            Assert (Test-Path -LiteralPath $cleanupObsPath -PathType Leaf) `
                'Short-build cleanup failure bypassed Write-ScaleCleanupFailure and did not write cleanup-failure.json.'
            $cleanupObs = Get-Content -LiteralPath $cleanupObsPath -Raw | ConvertFrom-Json
            Assert ($cleanupStatus.outcome -ceq 'failure' -and
                $cleanupStatus.failure.Contains('Simulated higher-tier graph test failure') -and
                $cleanupStatus.failure.Contains('locked-artifact.bin') -and
                $cleanupObs.outcome -ceq 'failure' -and
                $cleanupObs.path -ceq $held.path -and
                $cleanupObs.ownerQuery.operation -ceq 'inventory' -and
                $cleanupObs.ownerQuery.error -eq 0) `
                'Short-build cleanup failure observation lost path, owner query, or non-masking test failure details.'
            $cleanupPassed = $true
        } finally {
            if ($null -ne $held.file) { $held.file.Dispose() }
            if ($held.build -and (Test-Path -LiteralPath $held.build)) {
                Remove-Item -LiteralPath $held.build -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    $v2ExitCode = Wait-GraphRunnerProbe $v2Handle; $v2Handle = $null
    Assert ($v2ExitCode -eq 0) "Fixture Run-HigherTierGraph.ps1 failed (exit $v2ExitCode): $(Get-Content (Join-Path $work 'v2-fixture.log') -Raw)`n$(Get-Content (Join-Path $work 'v2-fixture.log-errors') -Raw)"

    $validated = Assert-HigherTierGraphSuiteResult -Directory $v2Results -ExpectedRevision $v2Sha -RunId '77' -RunAttempt '1' -SourceDirectory $fixtureV2
    Assert ($validated.contractVersion -ceq 'ci-two-tier-v2' -and $validated.selectionId -ceq 'higher-tier-graph-v1' -and
        $validated.filter -ceq 'Category=HigherTierGraph' -and $validated.tests.passed -eq 1 -and
        $validated.report.tier -ceq 'higher-tier-validation' -and
        $validated.report.excludedFromLowerTierFilter -ceq 'Category!=HigherTierGraph') `
        'Validated higher-tier graph result lost its source-authenticated tier/selection bindings.'

    # Verify Assert-HigherTierGraphSuiteResult rejects tampered/mismatched provenance across bounded parallel workers.
    $originalReportText = Get-Content -LiteralPath (Join-Path $v2Results 'result.json') -Raw
    $runRel = [IO.Path]::GetRelativePath($v2Results, $validated.run)
    $refusalBatches = @(
        @(
            @{ kind = 'mismatch'; rev = $v1Sha; runId = '77'; attempt = '1'; reason = 'historical v1 source' },
            @{ kind = 'mismatch'; rev = $v2Sha; runId = '78'; attempt = '1'; reason = 'mismatched runId' },
            @{ kind = 'mismatch'; rev = $v2Sha; runId = '77'; attempt = '2'; reason = 'mismatched runAttempt' }
        ),
        @(
            @{ kind = 'tamper'; field = 'tier'; value = 'lower-tier-ci' },
            @{ kind = 'tamper'; field = 'contractVersion'; value = 'ci-retry-v1' },
            @{ kind = 'tamper'; field = 'selectionId'; value = 'lower-tier-core-v1' }
        ),
        @(
            @{ kind = 'tamper'; field = 'filter'; value = 'Category!=HigherTierGraph' },
            @{ kind = 'tamper'; field = 'excludedFromLowerTierFilter'; value = 'all' },
            @{ kind = 'tamper'; field = 'diagnosticOnly'; value = $true }
        ),
        @(
            @{ kind = 'tamper'; field = 'trackedChanges'; value = $true },
            @{ kind = 'tamper'; field = 'outcome'; value = 'failure' },
            @{ kind = 'tamperMulti'; label = 'inflated-ceiling-and-duration'; fields = @{ executionSeconds = 700; ceilingSeconds = 900 } },
            @{ kind = 'tamperMulti'; label = 'inflated-ceiling-only'; fields = @{ ceilingSeconds = 900 } },
            @{ kind = 'tamperMulti'; label = 'wall-clock-over-660'; fields = @{ startedAt = '2026-12-01T10:00:00Z'; completedAt = '2026-12-01T10:11:30Z' } }
        )
    )
    $prevNoSys = $env:GIT_CONFIG_NOSYSTEM
    $prevGlobal = $env:GIT_CONFIG_GLOBAL
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = 'NUL'
    $pool = [RunspaceFactory]::CreateRunspacePool(1, [Math]::Min(4, [Environment]::ProcessorCount))
    $pool.Open()
    $jobs = [Collections.Generic.List[object]]::new()
    try {
        $batchIndex = 0
        foreach ($batch in $refusalBatches) {
            $batchIndex++
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            $null = $ps.AddScript(@'
param($rootPath, $workPath, $v2ResultsPath, $runRelPath, $origText, $fixturePath, $v2ShaVal, $items, $idx)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$rootPath\eng\HigherTierGraphSuite.ps1"
$checked = 0
$copyDir = $null
foreach ($item in $items) {
    if ($item.kind -ceq 'mismatch') {
        $rejected = $false
        try { $null = Assert-HigherTierGraphSuiteResult -Directory $v2ResultsPath -ExpectedRevision $item.rev -RunId $item.runId -RunAttempt $item.attempt -SourceDirectory $fixturePath }
        catch { $rejected = $true }
        if (!$rejected) { throw "Higher-tier graph contract accepted $($item.reason)." }
    } else {
        if (!$copyDir) {
            $copyDir = Join-Path $workPath "tamper-$idx"
            Copy-Item -LiteralPath $v2ResultsPath -Destination $copyDir -Recurse
        }
        $tampered = $origText | ConvertFrom-Json -AsHashtable -Depth 20
        if ($item.kind -ceq 'tamperMulti') {
            foreach ($kv in $item.fields.GetEnumerator()) { $tampered[$kv.Key] = $kv.Value }
            $tamperLabel = $item.label
        } else {
            $tampered[$item.field] = $item.value
            $tamperLabel = $item.field
        }
        $json = $tampered | ConvertTo-Json -Depth 20
        $json | Set-Content -LiteralPath (Join-Path $copyDir 'result.json')
        $json | Set-Content -LiteralPath (Join-Path (Join-Path $copyDir $runRelPath) 'result.json')
        $rejected = $false
        try { $null = Assert-HigherTierGraphSuiteResult -Directory $copyDir -ExpectedRevision $v2ShaVal -RunId '77' -RunAttempt '1' -SourceDirectory $fixturePath }
        catch { $rejected = $true }
        if (!$rejected) { throw "Higher-tier graph contract accepted tampered $tamperLabel." }
    }
    $checked++
}
return $checked
'@).AddArgument($root).AddArgument($work).AddArgument($v2Results).AddArgument($runRel).AddArgument($originalReportText).AddArgument($fixtureV2).AddArgument($v2Sha).AddArgument($batch).AddArgument($batchIndex)
            $jobs.Add(@{ ps = $ps; ar = $ps.BeginInvoke() })
        }
        $refusalCount = 0
        foreach ($job in $jobs) {
            try {
                $out = $job.ps.EndInvoke($job.ar)
                if ($job.ps.InvocationStateInfo.State -eq [Management.Automation.PSInvocationState]::Failed) {
                    throw $job.ps.InvocationStateInfo.Reason
                }
                if ($job.ps.Streams.Error.Count -gt 0) {
                    throw $job.ps.Streams.Error[0].Exception
                }
                foreach ($v in $out) { $refusalCount += [int]$v }
            } finally { $job.ps.Dispose() }
        }
        Assert ($refusalCount -eq 14) "Expected 14 higher-tier graph provenance refusal checks, got $refusalCount."
    } finally {
        $pool.Close()
        $pool.Dispose()
        $env:GIT_CONFIG_NOSYSTEM = $prevNoSys
        $env:GIT_CONFIG_GLOBAL = $prevGlobal
    }
    Write-Host 'PASS: source-authenticated higher-tier graph runner and suite validator enforce exact tier/selection bindings.'
    if ($cleanupPassed) {
        Write-Host 'PASS: Run-HigherTierGraph.ps1 uses ScaleRunner.ps1 -ShortBuildPath cleanup-failure contract without masking failures.'
    }
} finally {
    foreach ($handle in @($revHandle, $expHandle, $v1Handle, $v2Handle)) {
        if ($null -ne $handle) {
            if (!$handle.process.HasExited) { $handle.process.Kill($true); $handle.process.WaitForExit() }
            $handle.process.Dispose()
        }
    }
    Remove-Item -LiteralPath $work -Recurse -Force
}
