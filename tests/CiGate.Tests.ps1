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
}
if ($budget -ne 116) { throw "The partitioned four-lane workflow ceiling must total116 minutes: $budget" }
if (!$workflow.Contains('needs: [core, filesystem, desktop, high-resolution]') -or
    !$workflow.Contains('HIGH_RESOLUTION_RESULT: ${{ needs.high-resolution.result }}') -or
    !$workflow.Contains('$env:HIGH_RESOLUTION_RESULT')) {
    throw 'The stable CI aggregate must require the independent high-resolution lane.'
}
if (!$workflow.Contains('Assert-DesktopPartitions') -or
    !$workflow.Contains('desktop-${{ matrix.partition }}-attempt-${{ github.run_attempt }}') -or
    !$workflow.Contains('desktop-*-attempt-${{ github.run_attempt }}')) {
    throw 'The CI gate must collect and validate both exact-attempt desktop artifacts.'
}
if (!$workflow.Contains('high-resolution-${{ matrix.partition }}-attempt-${{ github.run_attempt }}') -or
    !$workflow.Contains('high-resolution-*-attempt-${{ github.run_attempt }}') -or
    !$workflow.Contains('Assert-DesktopPartitions -Path .ci-results\high-resolution-collection') -or
    !$workflow.Contains('-RunAttempt $env:GITHUB_RUN_ATTEMPT -HighResolution')) {
    throw 'The CI gate must collect and validate both exact-attempt high-resolution artifacts.'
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
& "$PSScriptRoot\CoreTimingPolicy.Tests.ps1"
