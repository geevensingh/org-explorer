param(
    [ValidateRange(0, 60000)][int]$HolderStartupDelayMilliseconds = 10000,
    [switch]$TerminalBudgetOnly,
    [ValidateSet('All', 'Core', 'Failures')][string]$ControlGroup = 'All'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\CoreContracts.ps1"
$fixtureRoot = Join-Path $root ('.ci-results\core contracts ' + [guid]::NewGuid().ToString('N'))
$template = Join-Path $fixtureRoot 'template'
$names = @((Get-CoreContractManifest $root).name)
$pwshExe = (Get-Command pwsh).Source

function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}

function Invoke-ControlledCore([string]$FixturePath, [string]$Mode = 'overlap', [int]$BudgetUsed = 0,
    [int]$WaitMilliseconds = 120000, [int]$ProcessorCount = 4) {
    foreach ($name in @('first.started', 'second.started')) {
        $path = Join-Path $FixturePath $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($pwshExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $root
    foreach ($argument in @('-NoProfile', '-File', (Join-Path $FixturePath 'eng\Run-CiLane.ps1'), 'core')) {
        $start.ArgumentList.Add($argument)
    }
    foreach ($key in @('LANE_STARTED_AT', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
        'GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV', 'CORE_CONTRACT_ISOLATION')) { $null = $start.Environment.Remove($key) }
    $start.Environment['CORE_CONTRACT_MODE'] = $Mode
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = [string]$ProcessorCount
    $start.Environment['CORE_CONTRACT_HOLDER_STARTUP_DELAY_MS'] = [string]$HolderStartupDelayMilliseconds
    if ($script:scopeAssemblyPath) { $start.Environment['ORG_EXPLORER_CORE_CONTRACT_SCOPE_DLL'] = $script:scopeAssemblyPath }
    $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
    if ($BudgetUsed -and $Mode -cne 'timeout') {
        $start.Environment['LANE_STARTED_AT'] = [DateTimeOffset]::UtcNow.AddSeconds(-$BudgetUsed).ToString('O')
    }
    if ($Mode -ceq 'timeout') { $start.Environment['CORE_CONTRACT_OWNERSHIP_BUDGET_USED'] = [string]$BudgetUsed }
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    try {
        if (!$process.WaitForExit($WaitMilliseconds)) { throw 'Controlled runner exceeded its test deadline.' }
        return @{ exitCode = $process.ExitCode; output = $stdout.GetAwaiter().GetResult(); errors = $stderr.GetAwaiter().GetResult()
            execution = Get-Content -LiteralPath (Join-Path $FixturePath '.ci-results\core\execution.json') -Raw | ConvertFrom-Json -AsHashtable }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

$workerPrelude = @'
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$($ctx.root)\eng\LaneHealth.ps1"
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}
function Invoke-ControlledCore([string]$FixturePath, [string]$Mode = 'overlap', [int]$BudgetUsed = 0,
    [int]$WaitMilliseconds = 120000, [int]$ProcessorCount = 4) {
    foreach ($name in @('first.started', 'second.started')) {
        $path = Join-Path $FixturePath $name
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($ctx.pwshExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $ctx.root
    foreach ($argument in @('-NoProfile', '-File', (Join-Path $FixturePath 'eng\Run-CiLane.ps1'), 'core')) {
        $start.ArgumentList.Add($argument)
    }
    foreach ($key in @('LANE_STARTED_AT', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
        'GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV', 'CORE_CONTRACT_ISOLATION')) { $null = $start.Environment.Remove($key) }
    $start.Environment['CORE_CONTRACT_MODE'] = $Mode
    $start.Environment['DOTNET_PROCESSOR_COUNT'] = [string]$ProcessorCount
    $start.Environment['CORE_CONTRACT_HOLDER_STARTUP_DELAY_MS'] = [string]$ctx.holderDelayMs
    if ($ctx.scopeAssemblyPath) { $start.Environment['ORG_EXPLORER_CORE_CONTRACT_SCOPE_DLL'] = $ctx.scopeAssemblyPath }
    $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
    if ($BudgetUsed -and $Mode -cne 'timeout') {
        $start.Environment['LANE_STARTED_AT'] = [DateTimeOffset]::UtcNow.AddSeconds(-$BudgetUsed).ToString('O')
    }
    if ($Mode -ceq 'timeout') { $start.Environment['CORE_CONTRACT_OWNERSHIP_BUDGET_USED'] = [string]$BudgetUsed }
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    try {
        if (!$process.WaitForExit($WaitMilliseconds)) { throw 'Controlled runner exceeded its test deadline.' }
        return @{ exitCode = $process.ExitCode; output = $stdout.GetAwaiter().GetResult(); errors = $stderr.GetAwaiter().GetResult()
            execution = Get-Content -LiteralPath (Join-Path $FixturePath '.ci-results\core\execution.json') -Raw | ConvertFrom-Json -AsHashtable }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}
'@

function Invoke-ParallelSlots([object[]]$SlotDefinitions, [hashtable]$Context) {
    $workers = [Math]::Min(2, [Math]::Min([Environment]::ProcessorCount, [Math]::Max(1, $SlotDefinitions.Count)))
    $pool = [RunspaceFactory]::CreateRunspacePool(1, $workers)
    $pool.Open()
    $jobs = [Collections.Generic.List[object]]::new()
    try {
        foreach ($slot in $SlotDefinitions) {
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            $null = $ps.AddScript("param(`$ctx)`n$workerPrelude`n$($slot.body)").AddArgument($Context)
            $jobs.Add(@{ name = $slot.name; ps = $ps; ar = $ps.BeginInvoke() })
        }
        $slotResults = @{}
        foreach ($job in $jobs) {
            try {
                $out = $job.ps.EndInvoke($job.ar)
                if ($job.ps.InvocationStateInfo.State -eq [Management.Automation.PSInvocationState]::Failed) {
                    throw $job.ps.InvocationStateInfo.Reason
                }
                if ($job.ps.Streams.Error.Count -gt 0) {
                    throw $job.ps.Streams.Error[0].Exception
                }
                $slotResults[$job.name] = @($out)
            } finally { $job.ps.Dispose() }
        }
        return $slotResults
    } finally {
        $pool.Close()
        $pool.Dispose()
    }
}

try {
    New-Item -ItemType Directory -Path (Join-Path $template 'eng'),
        (Join-Path $template 'tests\OrgExplorer.Core.Tests') -Force | Out-Null
    foreach ($name in @('Run-CiLane.ps1', 'DesktopResults.ps1', 'CoreContracts.ps1', 'TimingPolicy.ps1')) {
        $path = Join-Path $root "eng\$name"
        if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path (Join-Path $template "eng\$name") }
    }
    $runnerPath = Join-Path $template 'eng\Run-CiLane.ps1'
    $runner = Get-Content -LiteralPath $runnerPath -Raw
    $queueCall = 'Invoke-CoreContracts $root $results $artifactBuild $started $ceilingSeconds $steps'
    Assert ([regex]::Matches($runner, [regex]::Escape($queueCall)).Count -eq 1) 'Controlled ownership clock has no unique public queue seam.'
    $controlledQueue = @'
if ($env:CORE_CONTRACT_MODE -ceq 'timeout') {
                $started = [DateTimeOffset]::UtcNow.AddSeconds(-[int]$env:CORE_CONTRACT_OWNERSHIP_BUDGET_USED)
            }
            Invoke-CoreContracts $root $results $artifactBuild $started $ceilingSeconds $steps
'@
    [IO.File]::WriteAllText($runnerPath, $runner.Replace($queueCall, $controlledQueue))
    $runner = Get-Content -LiteralPath $runnerPath -Raw
    $terminalClock = '$elapsed = ([DateTimeOffset]::UtcNow - $started).TotalSeconds'
    Assert ([regex]::Matches($runner, [regex]::Escape($terminalClock)).Count -eq 1) 'Terminal clock has no unique reporting seam.'
    $terminalAdvance = @'
if ($env:CORE_CONTRACT_MODE -ceq 'terminal-budget') {
        $started = [DateTimeOffset]::UtcNow.AddSeconds(-($ceilingSeconds + 1))
    }
    $elapsed = ([DateTimeOffset]::UtcNow - $started).TotalSeconds
'@
    [IO.File]::WriteAllText($runnerPath, $runner.Replace($terminalClock, $terminalAdvance))
    $runner = Get-Content -LiteralPath $runnerPath -Raw
    $finalGuard = "if (`$Lane -ceq 'core' -and !`$CoreCapacityDiagnostic -and `$complete -and`n"
    $normalized = $runner.Replace("`r`n", "`n")
    Assert ([regex]::Matches($normalized, [regex]::Escape($finalGuard)).Count -eq 1) 'Final reporting budget has no unique clock seam.'
    $finalAdvance = @'
if ($env:CORE_CONTRACT_MODE -ceq 'terminal-reporting') {
        $started = [DateTimeOffset]::UtcNow.AddSeconds(-($ceilingSeconds + 1))
    }
    if ($Lane -ceq 'core' -and !$CoreCapacityDiagnostic -and $complete -and
'@
    [IO.File]::WriteAllText($runnerPath, $normalized.Replace($finalGuard, $finalAdvance + "`n"))
    foreach ($name in @('DesktopScenarios.json', 'DesktopPartitions.json')) {
        Copy-Item -LiteralPath (Join-Path $root "tests\$name") (Join-Path $template "tests\$name")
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
'@ | Set-Content -LiteralPath (Join-Path $template 'tests\OrgExplorer.Core.Tests\OrgExplorer.Core.Tests.csproj')
    '{"version":"ci-two-tier-v2"}' | Set-Content -LiteralPath (Join-Path $template 'eng\ci-acceptance-policy.json')
    '{"version":"core-goal-safety-v2"}' | Set-Content -LiteralPath (Join-Path $template 'eng\core-timing-policy.json')
    'public class ControlledWorkload { [Xunit.Fact] public void CompilationCompleted() { if (System.Environment.GetEnvironmentVariable("CORE_CONTRACT_MODE") == "compiled-failure") throw new System.InvalidOperationException("Controlled compiled failure."); } }' |
        Set-Content -LiteralPath (Join-Path $template 'tests\OrgExplorer.Core.Tests\ControlledWorkload.cs')
    @'
using Xunit;
namespace OrgExplorer.Core.Tests;
public class ReportingImportTests {
    [Fact]
    [Trait("Category", "HigherTierGraph")]
    public void Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap() =>
        throw new System.InvalidOperationException("Moved higher-tier graph test must not execute in lower-tier core CI.");
}
'@ | Set-Content -LiteralPath (Join-Path $template 'tests\OrgExplorer.Core.Tests\ReportingImportTests.cs')
    @'
if ($env:CORE_CONTRACT_HOLDER_STARTUP_DELAY_MS) {
    Start-Sleep -Milliseconds ([int]$env:CORE_CONTRACT_HOLDER_STARTUP_DELAY_MS)
}
$PID | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'owned-holder.pid')
Write-Output 'OWNED-HOLDER-STARTED'
Start-Sleep -Seconds 60
'@ | Set-Content -LiteralPath (Join-Path $template 'held-child.ps1')
    foreach ($name in $names) {
        @'
param([string]$Assembly, [string]$ControlGroup, [string]$NativeLibraryPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$name = Split-Path $PSCommandPath -Leaf
Write-Output "CONTROLLED-RUNTIME-PROCESSORS $([Environment]::ProcessorCount)"
if ([Environment]::ProcessorCount -ne 1) {
    throw 'A companion inherited the whole runner CPU budget instead of its admitted share.'
}
foreach ($channel in @('GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV')) {
    $path = [Environment]::GetEnvironmentVariable($channel)
    if (!$path -or !$path.StartsWith((Join-Path $root '.ci-results\core') + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase) -or !(Split-Path $path -Leaf).Contains($name)) {
        throw "A companion inherited the outer workflow's $channel channel."
    }
    [IO.File]::AppendAllText($path, "$name`n")
}
if (!(Get-ChildItem -LiteralPath (Join-Path $root '.ci-results\core') -Filter *.trx)) {
    throw 'A companion started before compiled test completion.'
}
if ($name -cin @('DraftDiscard.Tests.ps1', 'HigherTierGraph.Tests.ps1') -and
    ($Assembly -cne (Join-Path $root '.ci-results\core\build\bin\OrgExplorer.Core.Tests\release\OrgExplorer.Core.Tests.dll') -or
        !(Test-Path -LiteralPath $Assembly))) {
    throw "The already-built assembly argument was lost for $name."
}
if ($name -ceq 'CoreContracts.Tests.ps1' -and $ControlGroup -cne 'Core') {
    throw 'CoreContracts.Tests.ps1 lost its manifest ControlGroup argument.'
}
if ((Get-Location).Path -cne $root) { throw 'A companion lost its runner-owned working directory.' }
if ($env:CORE_CONTRACT_MODE -ceq 'timeout') {
    if ($name -ceq 'CiGate.Tests.ps1') {
        $start = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh).Source)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        foreach ($argument in @('-NoProfile', '-File', (Join-Path $root 'held-child.ps1'))) { $start.ArgumentList.Add($argument) }
        $child = [Diagnostics.Process]::Start($start)
        Write-Output "OWNED-DESCENDANT $($child.Id) $($child.StartTime.ToUniversalTime().ToString('O'))"
        $child.Dispose()
        exit 0
    }
    Start-Sleep -Seconds 60
}
if ($name -ceq 'CiGate.Tests.ps1') {
    $env:CORE_CONTRACT_ISOLATION = 'child-only'
    function global:gh { throw 'A fake external binding leaked between companions.' }
    New-Item -ItemType File -Path (Join-Path $root 'first.started') -Force | Out-Null
    Set-Location -LiteralPath (Join-Path $root 'tests')
    if ($env:CORE_CONTRACT_MODE -ceq 'overlap') {
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(3)
        while (!(Test-Path -LiteralPath (Join-Path $root 'second.started'))) {
            if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Required companions did not overlap.' }
            Start-Sleep -Milliseconds 20
        }
        Start-Sleep -Milliseconds 150
    }
}
if ($name -ceq 'CiRunner.Tests.ps1') {
    if ($env:CORE_CONTRACT_ISOLATION) { throw 'A companion inherited another companion environment mutation.' }
    if ((Get-Command gh).CommandType -ne 'Application') { throw 'A companion inherited another companion function binding.' }
    New-Item -ItemType File -Path (Join-Path $root 'second.started') -Force | Out-Null
}
Write-Output "CONTROLLED-COMPANION $name"
if ($env:CORE_CONTRACT_MODE -ceq 'failure' -and $name -ceq 'FilesystemHealth.Tests.ps1') {
    throw 'Controlled required assertion failed.'
}
'@ | Set-Content -LiteralPath (Join-Path $template "tests\$name")
    }
    git -C $template init --quiet
    git -C $template -c core.autocrlf=false add .
    git -C $template -c core.autocrlf=false -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controlled runner workload'
    Assert ($LASTEXITCODE -eq 0) 'Controlled source could not be committed.'
    . "$root\eng\LaneHealth.ps1"
    $scopeAssemblyPath = Join-Path $fixtureRoot 'CoreContractProcessScope.dll'
    $coreContractsText = Get-Content -LiteralPath (Join-Path $root 'eng\CoreContracts.ps1') -Raw
    $scopeSourceMatch = [regex]::Match($coreContractsText, "(?s)Add-Type -TypeDefinition @'\r?\n(?<src>.*?)\r?\n'@")
    if ($scopeSourceMatch.Success) {
        Add-Type -TypeDefinition $scopeSourceMatch.Groups['src'].Value -OutputAssembly $scopeAssemblyPath
    } else { $scopeAssemblyPath = $null }

    $f1 = Join-Path $fixtureRoot 'slot 1'
    Copy-Item -LiteralPath $template -Destination $f1 -Recurse
    $f2 = $null
    if ($TerminalBudgetOnly -or $ControlGroup -ceq 'All') {
        $f2 = Join-Path $fixtureRoot 'slot 2'
        Copy-Item -LiteralPath $template -Destination $f2 -Recurse
    }

    if ($TerminalBudgetOnly) {
        $ctx = @{ root = $root; pwshExe = $pwshExe; holderDelayMs = $HolderStartupDelayMilliseconds; names = $names; f1 = $f1; f2 = $f2; scopeAssemblyPath = $scopeAssemblyPath }
        $termSlots = @(
            @{
                name = 'terminal-budget'
                body = @'
$terminal = Invoke-ControlledCore $ctx.f1 'terminal-budget'
Assert ([regex]::Matches($terminal.output, '(?m)^CONTROLLED-RUNTIME-PROCESSORS 1\r?$').Count -eq $ctx.names.Count) 'Required companions did not receive their admitted one-CPU runtime share.'
Assert ($terminal.exitCode -ne 0 -and !$terminal.execution.complete -and
    $terminal.execution.outcome -ceq 'timed_out') 'Completed core receipts waived terminal safety expiry.'
Assert ($terminal.execution.steps.Count -eq $ctx.names.Count + 2 -and
    @($terminal.execution.steps | Where-Object { $_.status -cne 'Passed' }).Count -eq 0) 'Terminal refusal lost earlier complete successful receipts.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f1 '.ci-results\core') (Join-Path $ctx.f1 'terminal projection') $terminal.exitCode
Assert ($projection.validation -cne 'success') 'Terminal expiry acquired successful local acceptance.'
return 'ok'
'@
            },
            @{
                name = 'terminal-reporting'
                body = @'
$terminal = Invoke-ControlledCore $ctx.f2 'terminal-reporting'
Assert ([regex]::Matches($terminal.output, '(?m)^CONTROLLED-RUNTIME-PROCESSORS 1\r?$').Count -eq $ctx.names.Count) 'Required companions did not receive their admitted one-CPU runtime share.'
Assert ($terminal.exitCode -ne 0 -and !$terminal.execution.complete -and
    $terminal.execution.outcome -ceq 'timed_out') 'Completed core receipts waived terminal safety expiry.'
Assert ($terminal.execution.steps.Count -eq $ctx.names.Count + 2 -and
    @($terminal.execution.steps | Where-Object { $_.status -cne 'Passed' }).Count -eq 0) 'Terminal refusal lost earlier complete successful receipts.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f2 '.ci-results\core') (Join-Path $ctx.f2 'terminal projection') $terminal.exitCode
Assert ($projection.validation -cne 'success') 'Terminal expiry acquired successful local acceptance.'
return 'ok'
'@
            }
        )
        $termOut = Invoke-ParallelSlots $termSlots $ctx
        Assert ($termOut['terminal-budget'][0] -ceq 'ok' -and $termOut['terminal-reporting'][0] -ceq 'ok') 'Terminal budget controls did not complete.'
        Write-Host 'PASS: actual successful compiled/companion receipts remain nonaccepting after terminal safety expiry.'
        return
    }

    # Independent control groups share the admitted runtime budget; explicit runner configurations remain under test.
    $runCore = $ControlGroup -cin @('All', 'Core')
    $runFailures = $ControlGroup -cin @('All', 'Failures')
    $failuresFixture = if ($ControlGroup -ceq 'All') { $f2 } else { $f1 }
    $phase1Ctx = @{ root = $root; pwshExe = $pwshExe; holderDelayMs = $HolderStartupDelayMilliseconds; names = $names; f1 = $f1; f2 = $failuresFixture; scopeAssemblyPath = $scopeAssemblyPath }
    $phase1Slots = [Collections.Generic.List[object]]::new()
    if ($runCore) {
        $phase1Slots.Add(@{
            name = 'core-serial'
            body = @'
$serial = Invoke-ControlledCore $ctx.f1 -Mode serial -ProcessorCount 1
Assert ($serial.exitCode -eq 0 -and $serial.execution.complete -and $serial.execution.outcome -ceq 'success') "One-CPU serial execution failed: $($serial.errors)`n$($serial.output)"
Assert ($serial.execution.configuration.processors -eq 1 -and
    $serial.execution.configuration.coreContracts.maxParallelism -eq 1) 'One-CPU execution did not retain its resolved serial scheduling bound.'
Assert (($serial.execution.steps.name -join "`n") -ceq ((@('restore', 'test') + $ctx.names) -join "`n") -and
    @([regex]::Matches($serial.output, 'CONTROLLED-COMPANION ')).Count -eq $ctx.names.Count) 'Serial execution lost complete ordered receipts or repeated a companion.'
for ($index = 2; $index -lt $serial.execution.steps.Count; $index++) {
    $record = $serial.execution.steps[$index]
    Assert ($record.status -ceq 'Passed' -and $record.exitCode -eq 0) 'A serial companion did not complete successfully.'
    foreach ($channel in @('GITHUB_STEP_SUMMARY', 'GITHUB_OUTPUT', 'GITHUB_ENV')) {
        $path = Join-Path $ctx.f1 ".ci-results\core\$($record.reporting.$channel)"
        Assert ((Get-Content -LiteralPath $path -Raw).Trim() -ceq $record.name) 'A companion lost or shared its owned workflow reporting channel.'
    }
    if ($index -gt 2) {
        Assert ([DateTimeOffset]$record.startedAt -ge [DateTimeOffset]$serial.execution.steps[$index - 1].finishedAt) 'The one-worker queue overlapped companion executions.'
    }
}
$projection = Export-LocalCoreHealth (Join-Path $ctx.f1 '.ci-results\core') (Join-Path $ctx.f1 'serial projection') $serial.exitCode
Assert ($projection.validation -ceq 'success' -and $projection.tests.total -eq 1 -and
    $projection.configuration.coreContracts.maxParallelism -eq 1 -and !$projection.baselineEligible) 'Serial execution lost actual TRX validation or truthful local scheduling configuration.'

$compiledFailure = Invoke-ControlledCore $ctx.f1 'compiled-failure' -ProcessorCount 1
Assert ($compiledFailure.exitCode -ne 0 -and !$compiledFailure.execution.complete -and
    $compiledFailure.execution.steps.Count -eq 2 -and $compiledFailure.execution.steps[1].status -ceq 'Failed' -and
    !$compiledFailure.output.Contains('CONTROLLED-COMPANION ')) 'A failed compiled core selection launched companions or acquired success.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f1 '.ci-results\core') (Join-Path $ctx.f1 'compiled failure projection') $compiledFailure.exitCode
Assert ($projection.validation -ceq 'failure' -and $projection.tests.failed -eq 1) 'Real failed compiled test evidence lost its failure.'
return 'ok'
'@
        })
    }
    if ($runFailures) {
        $phase1Slots.Add(@{
            name = 'failures-terminal'
            body = @'
$failure = Invoke-ControlledCore $ctx.f2 'failure' -ProcessorCount 3
Assert ($failure.exitCode -ne 0 -and !$failure.execution.complete -and $failure.execution.outcome -ceq 'failure') 'A real required assertion failure became successful execution.'
Assert (($failure.execution.steps.name -join "`n") -ceq ((@('restore', 'test') + $ctx.names) -join "`n")) 'Failure lost complete ordered receipts.'
$failed = @($failure.execution.steps | Where-Object { $_.name -ceq 'FilesystemHealth.Tests.ps1' })[0]
Assert ($null -ne $failed -and $failed.status -ceq 'Failed' -and $failed.exitCode -ne 0 -and
    (Get-Content -LiteralPath (Join-Path $ctx.f2 ".ci-results\core\$($failed.stderr)") -Raw).Contains('Controlled required assertion failed.')) 'An actual child failure lost its error stream or exit.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f2 '.ci-results\core') (Join-Path $ctx.f2 'failure projection') $failure.exitCode
Assert ($projection.validation -ceq 'failure' -and $projection.observedCommandExitCode -ne 0) 'Local validation hid a real companion failure.'

$blockedLog = Join-Path $ctx.f2 '.ci-results\core\2-CiGate.Tests.ps1.log'
if (Test-Path -LiteralPath $blockedLog) { Remove-Item -LiteralPath $blockedLog -Force }
New-Item -ItemType Directory -Path $blockedLog | Out-Null
try {
    $reportFailure = Invoke-ControlledCore $ctx.f2 'report-failure' -ProcessorCount 2
    Assert ($reportFailure.exitCode -ne 0 -and !$reportFailure.execution.complete -and
        $reportFailure.execution.outcome -ceq 'failure' -and $reportFailure.execution.error.Contains('WriteAllText')) 'Reporting failure hid its initiating write refusal or became successful execution.'
    Assert (($reportFailure.execution.steps.name -join "`n") -ceq ((@('restore', 'test') + $ctx.names) -join "`n") -and
        @($reportFailure.execution.steps | Where-Object { $_.status -cne 'Passed' }).Count -gt 0) 'Reporting failure lost ordered nonaccepting receipts.'
} finally { Remove-Item -LiteralPath $blockedLog }

$terminal = Invoke-ControlledCore $ctx.f2 'terminal-budget' -ProcessorCount 3
Assert ($terminal.exitCode -ne 0 -and !$terminal.execution.complete -and
    $terminal.execution.outcome -ceq 'timed_out') 'Completed core receipts waived terminal safety expiry.'
Assert ($terminal.execution.steps.Count -eq $ctx.names.Count + 2 -and
    @($terminal.execution.steps | Where-Object { $_.status -cne 'Passed' }).Count -eq 0) 'Terminal refusal lost earlier complete successful receipts.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f2 '.ci-results\core') (Join-Path $ctx.f2 'terminal projection terminal-budget') $terminal.exitCode
Assert ($projection.validation -cne 'success') 'Terminal expiry acquired successful local acceptance.'

$terminal = Invoke-ControlledCore $ctx.f2 'terminal-reporting' -ProcessorCount 3
Assert ($terminal.exitCode -ne 0 -and !$terminal.execution.complete -and
    $terminal.execution.outcome -ceq 'timed_out') 'Completed core receipts waived terminal safety expiry.'
Assert ($terminal.execution.steps.Count -eq $ctx.names.Count + 2 -and
    @($terminal.execution.steps | Where-Object { $_.status -cne 'Passed' }).Count -eq 0) 'Terminal refusal lost earlier complete successful receipts.'
$projection = Export-LocalCoreHealth (Join-Path $ctx.f2 '.ci-results\core') (Join-Path $ctx.f2 'terminal projection terminal-reporting') $terminal.exitCode
Assert ($projection.validation -cne 'success') 'Terminal expiry acquired successful local acceptance.'
return 'ok'
'@
        })
    }
    $phase1Out = Invoke-ParallelSlots @($phase1Slots.ToArray()) $phase1Ctx
    foreach ($slot in $phase1Slots) {
        Assert ($phase1Out[$slot.name][0] -ceq 'ok') "Phase 1 core contract control '$($slot.name)' did not complete."
    }
    if ($runFailures) {
        Write-Host 'PASS: a real failing child retains its failure, diagnostics, every ordered receipt and failed local projection.'
        Write-Host 'PASS: reporting refusal preserves its initiating error and nonaccepting ordered receipts.'
        Write-Host 'PASS: actual successful compiled/companion receipts remain nonaccepting after terminal safety expiry.'
    }
    if (!$runCore) { return }
    Write-Host 'PASS: one-CPU execution serializes every required companion with complete ordered receipts and successful local validation.'

    # Phase 2: run timing-sensitive 4-CPU overlap and deadline/owned-descendant cancellation solo on warm fixture.
    $fixture = if ($ControlGroup -ceq 'All') { $f2 } else { $f1 }
    $success = Invoke-ControlledCore $fixture
    $execution = $success.execution
    Assert ($success.exitCode -eq 0) "Controlled runner failed: $($success.errors)`n$($success.output)"
    Assert ($execution.complete -and $execution.outcome -ceq 'success') 'Overlapping execution did not complete.'
    Assert ($execution.selector -ceq 'Category!=HigherTierGraph' -and
        $execution.acceptanceContract -ceq 'ci-two-tier-v2' -and
        $execution.selectionId -ceq 'lower-tier-core-v1' -and
        $execution.ceilingSeconds -eq 420) 'Lower-tier core runner did not record its source-authenticated two-tier selection and unchanged safety budget.'
    Assert ($execution.configuration.processors -eq 4 -and $execution.configuration.coreContracts.maxParallelism -eq 4) 'The overlap fixture did not resolve its controlled four-CPU child configuration.'
    Assert (($execution.steps.name -join "`n") -ceq ((@('restore', 'test') + $names) -join "`n")) 'Required receipts lost manifest order.'
    $first = $execution.steps[2]; $second = $execution.steps[3]
    Assert ([DateTimeOffset]$second.startedAt -lt [DateTimeOffset]$first.finishedAt) 'Required companion clocks do not overlap.'
    Assert (@([regex]::Matches($success.output, 'CONTROLLED-COMPANION ')).Count -eq $names.Count) 'A companion was omitted or repeated.'
    foreach ($record in @($execution.steps | Select-Object -Skip 2)) {
        $overlapping = @($execution.steps | Select-Object -Skip 2 | Where-Object {
            [DateTimeOffset]$_.startedAt -le [DateTimeOffset]$record.startedAt -and
            [DateTimeOffset]$_.finishedAt -gt [DateTimeOffset]$record.startedAt
        })
        Assert ($overlapping.Count -le $execution.configuration.coreContracts.maxParallelism) 'Companion ownership exceeded the resolved scheduling bound.'
        Assert ($record.exitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $fixture ".ci-results\core\$($record.stdout)")) -and
            (Test-Path -LiteralPath (Join-Path $fixture ".ci-results\core\$($record.stderr)"))) 'A completed receipt lost actual exit or output diagnostics.'
    }
    $projection = Export-LocalCoreHealth (Join-Path $fixture '.ci-results\core') (Join-Path $fixture 'success projection') $success.exitCode
    Assert ($projection.validation -ceq 'success' -and $projection.tests.total -eq 1 -and
        $projection.selector -ceq 'Category!=HigherTierGraph' -and
        $projection.originalPolicy -ceq 'core-goal-safety-v2' -and !$projection.baselineEligible) 'Real runner/TRX evidence did not pass the local public validator or failed to exclude the moved higher-tier graph test.'
    Write-Host 'PASS: Run-CiLane.ps1 core enforces Category!=HigherTierGraph under ci-two-tier-v2 while excluding the moved graph test.'
    $omission = Join-Path $fixture 'omitted cleanup'
    New-Item -ItemType Directory -Path $omission -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $fixture '.ci-results\core') -File | Copy-Item -Destination $omission
    $omitted = $execution | ConvertTo-Json -Depth 20 | ConvertFrom-Json -AsHashtable
    $omitted.steps = @($omitted.steps | Where-Object { $_.name -cne 'HostedCleanup.Tests.ps1' })
    $omitted.configuration.coreContracts.manifest = 'legacy-without-cleanup'
    $omitted | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $omission 'execution.json')
    $projection = Export-LocalCoreHealth $omission (Join-Path $fixture 'omission projection') 0
    Assert ($projection.validation -cne 'success') 'Artifact-advertised legacy selection omitted required native cleanup conformance.'
    Write-Host 'PASS: public core execution overlaps isolated companions after compiled success with ordered complete receipts.'
    Write-Host 'PASS: compiled failure starts no companions and remains failed through actual TRX validation.'

    $unrelatedStart = [Diagnostics.ProcessStartInfo]::new($pwshExe)
    $unrelatedStart.UseShellExecute = $false
    $unrelatedStart.CreateNoWindow = $true
    foreach ($argument in @('-NoProfile', '-Command', 'Start-Sleep -Seconds 60')) { $unrelatedStart.ArgumentList.Add($argument) }
    $unrelated = [Diagnostics.Process]::Start($unrelatedStart)
    $ownedId = $null
    $ownedStarted = $null
    try {
        $timeout = Invoke-ControlledCore $fixture timeout 412 45000
        Assert ($timeout.exitCode -ne 0 -and !$timeout.execution.complete -and $timeout.execution.outcome -ceq 'timed_out') 'An exhausted core budget did not retain its failed incomplete execution.'
        Assert (($timeout.execution.steps.name -join "`n") -ceq ((@('restore', 'test') + $names) -join "`n")) 'Cancellation omitted ordered unfinished receipts.'
        Assert (@($timeout.execution.steps | Where-Object { $_.outcome -ceq 'not_started' }).Count -gt 0) 'A bounded queue launched work after deadline.'
        Assert (!$unrelated.HasExited) 'Cancellation terminated an unrelated process.'
        $launches = [regex]::Matches($timeout.output,
            '(?m)^OWNED-DESCENDANT (?<pid>[1-9][0-9]*) (?<started>[^\r\n]+)\r?$')
        Assert ($launches.Count -eq 1) "Deadline fixture did not retain an actual owned descendant launch before expiry: $($timeout.output)`n$($timeout.errors)"
        $ownedId = [int]$launches[0].Groups['pid'].Value
        $ownedStarted = [DateTimeOffset]::Parse($launches[0].Groups['started'].Value).UtcDateTime
        Assert ($timeout.execution.steps[2].exitCode -eq 0) 'The owned descendant parent did not exit before deadline cleanup.'
        if ($HolderStartupDelayMilliseconds -ge 10000) {
            Assert (!(Test-Path -LiteralPath (Join-Path $fixture 'owned-holder.pid'))) 'The delayed-start case did not exercise cancellation before the holder readiness file existed.'
        }
        $ownedProcess = Get-Process -Id $ownedId -ErrorAction SilentlyContinue
        Assert (!$ownedProcess -or $ownedProcess.HasExited -or
            $ownedProcess.StartTime.ToUniversalTime() -ne $ownedStarted) 'Cancellation left an owned descendant alive after its parent exited.'
        $projection = Export-LocalCoreHealth (Join-Path $fixture '.ci-results\core') (Join-Path $fixture 'timeout projection') $timeout.exitCode
        Assert ($projection.validation -cne 'success' -and !$projection.runnerComplete -and
            $projection.runnerOutcome -ceq 'timed_out') 'Incomplete deadline evidence acquired successful local validation.'
        Write-Host 'PASS: deadline cancellation bounds owned descendants and pending receipts without touching unrelated processes.'
    } finally {
        if (!$unrelated.HasExited) { $unrelated.Kill($true); $unrelated.WaitForExit() }
        $unrelated.Dispose()
        if ($ownedId -and $ownedStarted) {
            $ownedProcess = Get-Process -Id $ownedId -ErrorAction SilentlyContinue
            if ($ownedProcess -and !$ownedProcess.HasExited -and
                $ownedProcess.StartTime.ToUniversalTime() -eq $ownedStarted) {
                Stop-Process -Id $ownedId -Force
            }
        }
    }
} finally {
    Remove-Item -LiteralPath $fixtureRoot -Recurse -Force
}
