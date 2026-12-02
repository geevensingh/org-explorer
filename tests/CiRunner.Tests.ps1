param([string]$Assembly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$tokens = $null
$errors = $null
$runner = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $root 'eng\Run-CiLane.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'CI runner syntax is invalid.' }
if (!@($runner.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'DesktopPartition' }).Count) {
    throw 'CI must explicitly select an isolated ordinary desktop partition.'
}
if (!@($runner.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'HighResolutionPartition' }).Count) {
    throw 'CI must explicitly select an isolated high-resolution partition.'
}
$contractsAssignment = $runner.Find({
    param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -eq '$runDesktopContracts'
}, $true)
if (!$contractsAssignment) { throw 'Compiled/update/release execution must be assigned explicitly.' }
foreach ($case in @(
    @{ lane = 'desktop'; partition = ''; expected = $true },
    @{ lane = 'desktop'; partition = 'people'; expected = $false },
    @{ lane = 'desktop'; partition = 'workspace'; expected = $true },
    @{ lane = 'high-resolution'; partition = ''; expected = $false }
)) {
    $Lane = $case.lane
    $DesktopPartition = $case.partition
    . ([scriptblock]::Create($contractsAssignment.Extent.Text))
    if ($runDesktopContracts -ne $case.expected) { throw 'A required desktop companion command was dropped or duplicated.' }
}
$source = (Get-Content (Join-Path $root 'eng\Run-CiLane.ps1') -Raw) +
    (Get-Content (Join-Path $root 'eng\CoreContracts.ps1') -Raw)
foreach ($required in @("'high-resolution'", "'--prepare-high-resolution'", "'--verify-standard-display'",
    "'--high-resolution'", 'HighResolutionScenarios.json', "'--verify-update-yield'", 'ImplementationBaseline.Tests.ps1')) {
    if (!$source.Contains($required)) { throw "Required CI execution is missing $required" }
}
$laneSwitch = $runner.Find({
    param($node)
    $node -is [Management.Automation.Language.SwitchStatementAst] -and $node.Condition.Extent.Text -eq '$Lane'
}, $true)
$coreClause = @($laneSwitch.Clauses | Where-Object { $_.Item1.Extent.Text -eq 'core' })[0].Item2
$queueCall = {
    param($node)
    $node -is [Management.Automation.Language.CommandAst] -and
        $node.CommandElements[0].Extent.Text -ceq 'Invoke-CoreContracts'
}
. "$root\eng\CoreContracts.ps1"
if (@($coreClause.FindAll($queueCall, $true)).Count -ne 1 -or
    @($runner.FindAll($queueCall, $true)).Count -ne 1 -or
    @((Get-CoreContractManifest $PSScriptRoot) | Where-Object name -CEQ 'TestingDocumentation.Tests.ps1').Count -ne 1) {
    throw 'Testing documentation fixtures and the real graph must run exactly once, only in the existing core lane.'
}
$uiScale = Get-Content (Join-Path $root 'eng\Run-UiScale.ps1') -Raw
foreach ($required in @("'--prepare-high-resolution'", "'--verify-high-resolution'")) {
    if (!$uiScale.Contains($required)) { throw "Explicit UI scale must share verified display preparation: $required" }
}
$command = $runner.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Invoke-BudgetedDotnet'
}, $true)
if (!$command) { throw 'Missing budgeted CI command.' }
. ([scriptblock]::Create($command.Extent.Text))
$companion = $runner.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Invoke-CiCompanion'
}, $true)
if (!$companion) { throw 'Missing CI companion execution.' }
. ([scriptblock]::Create($companion.Extent.Text))
$budgetAssignment = $runner.Find({
    param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -eq '$ceilingSeconds'
}, $true)
if (!$budgetAssignment) { throw 'Missing CI lane budget selection.' }
. "$root\eng\TimingPolicy.ps1"
$desktopPolicy = Get-ApprovedDesktopTimingPolicy
$highResolutionPolicyVersion = 'high-resolution-headroom-v2'
$HighResolutionPartition = ''
$results = Join-Path $root ('.ci-results\ci runner-' + [guid]::NewGuid().ToString('N'))
$artifactBuild = Join-Path $results 'build output'
$steps = [Collections.Generic.List[object]]::new()
$index = 0
$null = New-Item -ItemType Directory -Path $results
try {
    $companionSteps = [Collections.Generic.List[object]]::new()
    'published component' | Set-Content -LiteralPath (Join-Path $results 'component.txt')
    $component = Invoke-CiCompanion 'read-published-component' {
        Get-Content -LiteralPath (Join-Path $results 'component.txt')
    } $companionSteps
    if ($component -cne 'published component' -or $companionSteps.Count -ne 1 -or
        $companionSteps[0].status -cne 'Passed') {
        throw 'A desktop companion lost its caller-owned published component path or successful receipt.'
    }
    $companionFailure = $null
    try {
        Invoke-CiCompanion 'reject-published-component' {
            $component = Get-Content -LiteralPath (Join-Path $results 'component.txt')
            throw "Rejected $component"
        } $companionSteps
    } catch { $companionFailure = $_ }
    if (!$companionFailure -or $companionFailure.Exception.Message -cne 'Rejected published component' -or
        $companionSteps.Count -ne 2 -or $companionSteps[1].status -cne 'Failed' -or
        $companionSteps[0].status -cne 'Passed') {
        throw 'A desktop companion lost its caller-owned path or initiating failure when retaining timing.'
    }
    Write-Host 'PASS: actual CI companions retain the caller-owned published path and independent success/failure receipts.'
    foreach ($Lane in @('desktop', 'high-resolution')) {
        . ([scriptblock]::Create($budgetAssignment.Extent.Text))
        $admittedSeconds = if ($Lane -eq 'high-resolution') { 901 } else { 661 }
        $started = [DateTimeOffset]::UtcNow.AddSeconds(-$admittedSeconds)
        $previousSteps = $steps.Count
        Invoke-BudgetedDotnet restore @('restore', (Join-Path $root 'tests\OrgExplorer.Core.Tests'), '--locked-mode')
        if (!(Test-Path -LiteralPath (Join-Path $artifactBuild 'obj\OrgExplorer.Core.Tests\project.assets.json')) -or
            $steps.Count -ne $previousSteps + 1 -or $steps[$previousSteps].name -ne 'restore') {
            throw 'CI restore did not retain the complete artifacts path containing spaces.'
        }
        Write-Host "PASS: $Lane work can continue at${admittedSeconds}s within its${ceilingSeconds}s budget."
    }
    Write-Host 'PASS: the actual budgeted CI runner preserves arguments containing spaces.'
    $Lane = 'high-resolution'
    $HighResolutionPartition = 'reading'
    . ([scriptblock]::Create($budgetAssignment.Extent.Text))
    $started = [DateTimeOffset]::UtcNow.AddSeconds(-901)
    $previousSteps = $steps.Count
    Invoke-BudgetedDotnet restore @('restore', (Join-Path $root 'tests\OrgExplorer.Core.Tests'), '--locked-mode')
    if ($ceilingSeconds -ne 2000 -or $steps.Count -ne $previousSteps + 1 -or
        $steps[$previousSteps].status -cne 'Passed') {
        throw 'Reading could not continue beyond its former 900-second budget.'
    }
    $HighResolutionPartition = ''
    foreach ($Lane in @('core', 'filesystem', 'desktop', 'high-resolution')) {
        $corePolicy = if ($Lane -eq 'core') {
            Get-ApprovedCoreTimingPolicy (Get-SourceTimingPolicyVersion (git -C $root rev-parse HEAD).Trim() -Core)
        } else { $null }
        . ([scriptblock]::Create($budgetAssignment.Extent.Text))
        $expiredSeconds = if ($Lane -eq 'core') {
            . "$root\eng\TimingPolicy.ps1"
            (Get-ApprovedCoreTimingPolicy (Get-SourceTimingPolicyVersion (git -C $root rev-parse HEAD).Trim() -Core)).safetySeconds + 1
        } elseif ($Lane -eq 'high-resolution') { 1801 } elseif ($Lane -eq 'desktop') { 901 } else { 661 }
        $started = [DateTimeOffset]::UtcNow.AddSeconds(-$expiredSeconds)
        $rejected = $false
        try {
            Invoke-BudgetedDotnet restore @('restore', (Join-Path $root 'tests\OrgExplorer.Core.Tests'), '--locked-mode')
        } catch {
            if ($_.Exception.Message -ne 'The lane budget (including setup) is exhausted.') { throw }
            $rejected = $true
        }
        if (!$rejected -or $steps.Count -ne 3) { throw "Expired $Lane work was not rejected before launch." }
    }
    Write-Host 'PASS: ordinary desktop expires at900s, high-resolution context at1800s and reading at2000s; core/filesystem unchanged.'
    $started = [DateTimeOffset]::UtcNow
    $failed = $false
    try { Invoke-BudgetedDotnet failed-command @('test', '--not-a-supported-option') }
    catch {
        if (!$_.Exception.Message.StartsWith('failed-command failed with exit code ')) { throw }
        $failed = $true
    }
    if (!$failed -or $steps[-1].status -cne 'Failed' -or $steps[0].status -cne 'Passed') {
        throw 'Execution metadata hid an actual command failure.'
    }
    $rejected = $false
    try { & "$root\eng\Run-CiLane.ps1" core -DesktopPartition people }
    catch {
        if ($_.Exception.Message -ne 'Only ordinary desktop execution supports partitions.') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'A desktop partition changed another lane.' }
    foreach ($case in @(
        @{ lane = 'core'; desktop = ''; high = 'reading' },
        @{ lane = 'desktop'; desktop = ''; high = 'context' },
        @{ lane = 'high-resolution'; desktop = 'people'; high = 'reading' }
    )) {
        $rejected = $false
        $arguments = @{ Lane = $case.lane; HighResolutionPartition = $case.high }
        if ($case.desktop) { $arguments.DesktopPartition = $case.desktop }
        try { & "$root\eng\Run-CiLane.ps1" @arguments }
        catch {
            if ($_.Exception.Message -notin @('Only ordinary desktop execution supports partitions.',
                'Only high-resolution desktop execution supports high-resolution partitions.')) { throw }
            $rejected = $true
        }
        if (!$rejected) { throw 'Resolution partition selection changed another lane.' }
    }
    $fixture = Join-Path $results 'partition-fixture'
    New-Item -ItemType Directory -Path (Join-Path $fixture 'eng'), (Join-Path $fixture 'tests') -Force | Out-Null
    foreach ($name in @('Run-CiLane.ps1', 'DesktopResults.ps1', 'CoreContracts.ps1', 'TimingPolicy.ps1',
        'desktop-timing-policy.json', 'high-resolution-timing-policy.json')) {
        Copy-Item -LiteralPath (Join-Path $root "eng\$name") -Destination (Join-Path $fixture "eng\$name")
    }
    foreach ($name in @('DesktopScenarios.json', 'DesktopPartitions.json',
        'HighResolutionScenarios.json', 'HighResolutionPartitions.json')) {
        Copy-Item -LiteralPath (Join-Path $root "tests\$name") -Destination (Join-Path $fixture "tests\$name")
    }
    git -C $fixture init --quiet -b main
    git -C $fixture add .
    git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Source-bound native timing fixture'
    if ($LASTEXITCODE -ne 0) { throw 'Native timing fixture source could not be committed.' }
    $previousDirectory = Get-Location
    $previousStarted = $env:LANE_STARTED_AT
    $previousRevision = $env:GITHUB_SHA
    $previousDesktopResults = $env:DESKTOP_RESULTS_DIRECTORY
    $previousTiming = $env:SCALE_TIMING_FILE
    try {
        $env:GITHUB_SHA = (git -C $fixture rev-parse HEAD).Trim()
        foreach ($partition in @('reading', 'context')) {
            $expectedCeiling = if ($partition -ceq 'reading') { 2000 } else { 1800 }
            $env:LANE_STARTED_AT = [DateTimeOffset]::UtcNow.AddSeconds(-($expectedCeiling + 1)).ToString('O')
            $rejected = $false
            try { & (Join-Path $fixture 'eng\Run-CiLane.ps1') high-resolution -HighResolutionPartition $partition }
            catch {
                if ($_.Exception.Message -ne 'The lane budget (including setup) is exhausted.') { throw }
                $rejected = $true
            }
            $metadata = Get-Content -LiteralPath (Join-Path $fixture ".ci-results\high-resolution-$partition\execution.json") -Raw |
                ConvertFrom-Json
            if (!$rejected -or $metadata.lane -cne 'high-resolution' -or $metadata.partition -cne $partition -or
                $metadata.complete -or $metadata.ceilingSeconds -ne $expectedCeiling -or $metadata.executionSeconds -le $expectedCeiling -or
                @($metadata.steps).Count -ne 0) {
                throw 'A high-resolution partition did not retain its isolated results and expired-deadline failure.'
            }
        }
    } finally {
        Set-Location -LiteralPath $previousDirectory
        $env:LANE_STARTED_AT = $previousStarted
        $env:GITHUB_SHA = $previousRevision
        $env:DESKTOP_RESULTS_DIRECTORY = $previousDesktopResults
        $env:SCALE_TIMING_FILE = $previousTiming
    }
    Write-Host 'PASS: failed command metadata stays failed and desktop partitioning cannot alter another lane.'
    # Prove Run-CiLane.ps1 core applies Category!=HigherTierGraph on ci-two-tier-v2 sources and keeps 'all' on historical sources.
    $tierFixture = Join-Path $results 'tier-core'
    New-Item -ItemType Directory -Path (Join-Path $tierFixture 'eng'), (Join-Path $tierFixture 'tests\OrgExplorer.Core.Tests') -Force | Out-Null
    foreach ($name in @('Run-CiLane.ps1', 'DesktopResults.ps1', 'CoreContracts.ps1', 'TimingPolicy.ps1')) {
        Copy-Item -LiteralPath (Join-Path $root "eng\$name") -Destination (Join-Path $tierFixture "eng\$name")
    }
    foreach ($name in @('DesktopScenarios.json', 'DesktopPartitions.json')) {
        Copy-Item -LiteralPath (Join-Path $root "tests\$name") -Destination (Join-Path $tierFixture "tests\$name")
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
'@ | Set-Content -LiteralPath (Join-Path $tierFixture 'tests\OrgExplorer.Core.Tests\OrgExplorer.Core.Tests.csproj')
    @'
using Xunit;
namespace OrgExplorer.Core.Tests;
public class ReportingImportTests {
    [Fact]
    public void Lower_tier_case_runs_in_core() => Assert.True(true);

    [Fact]
    [Trait("Category", "HigherTierGraph")]
    public void Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap() =>
        throw new System.InvalidOperationException("Moved higher-tier graph test must not execute in lower-tier core CI.");
}
'@ | Set-Content -LiteralPath (Join-Path $tierFixture 'tests\OrgExplorer.Core.Tests\ReportingImportTests.cs')
    & dotnet restore (Join-Path $tierFixture 'tests\OrgExplorer.Core.Tests') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Tier-core fixture lock-file generation failed.' }
    Remove-Item -LiteralPath (Join-Path $tierFixture 'tests\OrgExplorer.Core.Tests\obj') -Recurse -Force
    foreach ($entry in (Get-CoreContractManifest $PSScriptRoot)) {
        'param([string]$Assembly); exit 0' | Set-Content -LiteralPath (Join-Path $tierFixture "tests\$($entry.name)")
    }
    '.ci-results/' | Set-Content -LiteralPath (Join-Path $tierFixture '.gitignore')
    '{"version":"ci-two-tier-v2"}' | Set-Content -LiteralPath (Join-Path $tierFixture 'eng\ci-acceptance-policy.json')
    '{"version":"core-goal-safety-v2"}' | Set-Content -LiteralPath (Join-Path $tierFixture 'eng\core-timing-policy.json')
    git -C $tierFixture init --quiet -b main
    git -C $tierFixture add .
    git -C $tierFixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Two-tier core runner fixture'
    if ($LASTEXITCODE -ne 0) { throw 'Tier-core fixture could not be committed.' }
    $tierStart = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh -CommandType Application).Source)
    $tierStart.UseShellExecute = $false
    $tierStart.CreateNoWindow = $true
    $tierStart.RedirectStandardOutput = $true
    $tierStart.RedirectStandardError = $true
    $tierStart.WorkingDirectory = $tierFixture
    foreach ($argument in @('-NoProfile', '-File', (Join-Path $tierFixture 'eng\Run-CiLane.ps1'), 'core')) {
        $tierStart.ArgumentList.Add($argument)
    }
    foreach ($key in @('LANE_STARTED_AT', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
        'GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV')) {
        $null = $tierStart.Environment.Remove($key)
    }
    $tierProcess = [Diagnostics.Process]::Start($tierStart)
    try {
        $tierStdout = $tierProcess.StandardOutput.ReadToEndAsync()
        $tierStderr = $tierProcess.StandardError.ReadToEndAsync()
        if (!$tierProcess.WaitForExit(180000)) {
            $tierProcess.Kill($true)
            $tierProcess.WaitForExit()
            throw 'Lower-tier core runner timed out on ci-two-tier-v2 fixture.'
        }
        $tierOut = ($tierStdout.GetAwaiter().GetResult() + "`n" + $tierStderr.GetAwaiter().GetResult()).Trim()
        if ($tierProcess.ExitCode -ne 0) { throw "Lower-tier core runner failed on ci-two-tier-v2 fixture: $tierOut" }
    } finally { $tierProcess.Dispose() }
    $tierExecution = Get-Content -LiteralPath (Join-Path $tierFixture '.ci-results\core\execution.json') -Raw | ConvertFrom-Json
    if (!$tierExecution.complete -or $tierExecution.outcome -cne 'success' -or
        $tierExecution.selector -cne 'Category!=HigherTierGraph' -or
        $tierExecution.acceptanceContract -cne 'ci-two-tier-v2' -or
        $tierExecution.selectionId -cne 'lower-tier-core-v1' -or
        $tierExecution.ceilingSeconds -ne 420) {
        throw 'Lower-tier core runner did not record its source-authenticated two-tier selection and unchanged safety budget.'
    }
    Write-Host 'PASS: Run-CiLane.ps1 core enforces Category!=HigherTierGraph under ci-two-tier-v2 while excluding the moved graph test.'
    & "$PSScriptRoot\CoreContracts.Tests.ps1"
    $graphArgs = @{}
    if ($Assembly) { $graphArgs.Assembly = $Assembly }
    & "$PSScriptRoot\HigherTierGraph.Tests.ps1" @graphArgs
} finally {
    Remove-Item -LiteralPath $results -Recurse -Force
}
