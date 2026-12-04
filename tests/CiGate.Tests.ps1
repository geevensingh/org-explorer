$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\eng\CiGate.ps1"
Assert-CiResults @('success', 'success', 'success', 'success')
foreach ($bad in @('failure', 'skipped', 'cancelled', 'timed_out', '', 'unknown')) {
    foreach ($lane in 0..3) {
        $results = @('success', 'success', 'success', 'success')
        $results[$lane] = $bad
        $rejected = $false
        try { Assert-CiResults $results } catch { $rejected = $true }
        if (!$rejected) { throw "CI accepted $bad in required lane $lane" }
    }
}
foreach ($results in @(@(), @('success'), @('success','success'), @('success','success','success'),
    @('success','success','success','success','success'))) {
    $rejected = $false
    try { Assert-CiResults $results } catch { $rejected = $true }
    if (!$rejected) { throw 'CI accepted missing or unexpected required jobs' }
}
Write-Host 'PASS: CI gate rejects failures, skips, cancellations, timeouts and incomplete lanes.'
$workflow = Get-Content "$PSScriptRoot\..\.github\workflows\ci.yml" -Raw
$budget = 0
foreach ($lane in @('core', 'filesystem', 'desktop', 'high-resolution', 'ci')) {
    $job = [regex]::Match($workflow, "(?ms)^  ${lane}:\r?`n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    if (!$job) { throw "Missing required CI lane $lane" }
    $minutes = if ($lane -eq 'high-resolution') {
        if (!$job.Contains("timeout-minutes: `${{ matrix.partition == 'reading' && 35 || 30 }}")) {
            throw 'Reading retains its 35-minute watchdog while context has temporary30-minute headroom.'
        }
        @(35, 30)
    } else {
        $value = [regex]::Match($job, 'timeout-minutes:\s*(\d+)').Groups[1].Value
        if (!$value) { throw "Missing execution deadline for $lane" }
        if ($lane -eq 'desktop') { @([int]$value, [int]$value) } else { @([int]$value) }
    }
    $budget += ($minutes | Measure-Object -Sum).Sum
    $expected = if ($lane -eq 'core') { 8 } elseif ($lane -eq 'ci') { 2 } `
        elseif ($lane -eq 'desktop') { @(15, 15) } elseif ($lane -eq 'high-resolution') { @(35, 30) } else { 11 }
    if (Compare-Object @($minutes) @($expected)) { throw "Required lane $lane changed its approved execution deadline." }
    if ($lane -ne 'ci' -and $job -match '(?m)^\s+needs:') { throw "Required lane $lane was serialized" }
    if ($lane -ne 'ci' -and $job -notmatch "Run-CiLane.ps1 $lane") { throw "Required lane $lane skipped the meaningful runner" }
    if ($lane -in @('desktop', 'high-resolution')) {
        $partitionPattern = if ($lane -eq 'desktop') { 'partition:\s*\[people,\s*workspace\]' } `
            else { 'partition:\s*\[reading,\s*context\]' }
        $argumentPattern = if ($lane -eq 'desktop') { 'DesktopPartition.*matrix.partition' } `
            else { 'HighResolutionPartition.*matrix.partition' }
        if ($job -notmatch 'fail-fast:\s*false' -or
            $job -notmatch $partitionPattern -or $job -notmatch $argumentPattern) {
            throw "Both isolated $lane partitions must execute without fail-fast cancellation."
        }
    }
    if ($lane -ne 'ci') {
        if ($job.IndexOf('id: origin') -lt 0 -or $job.IndexOf('id: origin') -gt $job.IndexOf('actions/checkout@v4') -or
            $job.IndexOf('id: receipt') -lt $job.IndexOf('actions/upload-artifact@v4') -or
            !$job.Contains('if: ${{ success() }}') -or !$job.Contains('Write-CiReceipt.ps1') -or
            !$job.Contains('steps.evidence.outputs.artifact-id')) {
            throw "$lane must capture execution origin before setup and publish receipts only after successful work/upload."
        }
        $keys = if ($lane -eq 'desktop') { @('people', 'workspace') } elseif ($lane -eq 'high-resolution') { @('reading', 'context') } else { @('') }
        foreach ($key in $keys) {
            $prefix = if ($key) { "${key}_" } else { '' }
            $originKey = if ($key) { $key } else { 'attempt' }
            $receiptKey = if ($key) { $key } else { 'receipt' }
            if (!$job.Contains("${prefix}origin: " + '${{ steps.origin.outputs.' + $originKey + ' }}') -or
                !$job.Contains("${prefix}receipt: " + '${{ steps.receipt.outputs.' + $receiptKey + ' }}')) {
                throw "$lane lacks distinct preserved origin/receipt outputs for '$key'."
            }
        }
        if ($lane -in @('desktop', 'high-resolution') -and !$job.Contains('if-no-files-found: error')) {
            throw 'Native producer evidence upload must fail rather than report success without an artifact.'
        }
    }
}
if ($budget -ne 116) { throw "The partitioned four-lane workflow ceiling must total116 minutes: $budget" }
if (!$workflow.Contains('needs: [core, filesystem, desktop, high-resolution]')) {
    throw 'The stable CI aggregate must require the independent high-resolution lane.'
}
if (!$workflow.Contains('Invoke-CiGate -Dependencies') -or !$workflow.Contains('CI_NEEDS: ${{ toJSON(needs) }}') -or
    !$workflow.Contains('CI_RUN_HEAD_SHA: ${{ github.event.pull_request.head.sha || github.sha }}') -or
    !$workflow.Contains('actions: read') -or !$workflow.Contains('ci-selection-attempt-${{ github.run_attempt }}') -or
    $workflow.Contains('pattern: desktop-*-attempt-') -or $workflow.Contains('pattern: high-resolution-*-attempt-')) {
    throw 'The CI gate must use the shared receipt selection interface, read-only exact artifact I/O and retained consuming-attempt reports.'
}
if ($workflow -match '(?m)^\s+paths(?:-ignore)?:') { throw 'Required CI cannot disappear on docs/test-only changes' }
Write-Host "PASS: four required logical lanes include two ordinary and two high-resolution workers; summed ceiling $budget minutes."
. "$PSScriptRoot\..\eng\TimingPolicy.ps1"
$highPolicy = Get-Content "$PSScriptRoot\..\eng\high-resolution-timing-policy.json" -Raw | ConvertFrom-Json -AsHashtable
$approvedHighPolicy = Get-ApprovedHighResolutionTimingPolicy $highPolicy.version
if ($highPolicy.Count -ne 1 -or $highPolicy.version -cne 'high-resolution-headroom-v2' -or
    $approvedHighPolicy.safetySeconds -ne 1800 -or $approvedHighPolicy.watchdogMinutes -ne 30) {
    throw 'The source marker and high-resolution runner/watchdog must describe the same temporary policy.'
}
$acceptancePolicyFile = Get-Content "$PSScriptRoot\..\eng\ci-acceptance-policy.json" -Raw | ConvertFrom-Json -AsHashtable
$approvedAcceptance = Get-ApprovedCiAcceptancePolicy $acceptancePolicyFile.version
if ($acceptancePolicyFile.Count -ne 1 -or $acceptancePolicyFile.version -cne 'ci-two-tier-v2' -or
    $approvedAcceptance.coreSelector -cne 'Category!=HigherTierGraph' -or
    $approvedAcceptance.coreSelectionId -cne 'lower-tier-core-v1' -or
    $approvedAcceptance.filesystemSelector -cne 'Category!=Performance' -or
    $approvedAcceptance.higherTierGraphSelector -cne 'Category=HigherTierGraph' -or
    $approvedAcceptance.higherTierGraphSelectionId -cne 'higher-tier-graph-v1' -or
    @($approvedAcceptance.higherTierGraphTests).Count -ne 1 -or
    $approvedAcceptance.higherTierGraphTests[0] -cne 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap') {
    throw 'The source CI acceptance policy marker must bind the disjoint two-tier core and higher-tier graph selections.'
}
$policyStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
$policyStart.UseShellExecute = $false
$policyStart.CreateNoWindow = $true
$policyStart.RedirectStandardOutput = $true
$policyStart.RedirectStandardError = $true
foreach ($arg in @('-NoProfile', '-NonInteractive', '-File', "$PSScriptRoot\CoreTimingPolicy.Tests.ps1")) {
    $policyStart.ArgumentList.Add($arg)
}
$policyProc = [Diagnostics.Process]::Start($policyStart)
$policyOut = $policyProc.StandardOutput.ReadToEndAsync()
$policyErr = $policyProc.StandardError.ReadToEndAsync()
try {
    & "$PSScriptRoot\CiAcceptance.Tests.ps1"
    if (!$policyProc.WaitForExit(120000)) {
        $policyProc.Kill($true)
        $policyProc.WaitForExit()
        throw 'CoreTimingPolicy.Tests.ps1 timed out.'
    }
    $outText = $policyOut.GetAwaiter().GetResult()
    $errText = $policyErr.GetAwaiter().GetResult()
    if ($outText) { Write-Host $outText.TrimEnd("`r", "`n") }
    if ($policyProc.ExitCode -ne 0) {
        throw "CoreTimingPolicy.Tests.ps1 failed (exit $($policyProc.ExitCode)):`n$errText"
    }
} finally {
    if (!$policyProc.HasExited) { $policyProc.Kill($true); $policyProc.WaitForExit() }
    $policyProc.Dispose()
}
