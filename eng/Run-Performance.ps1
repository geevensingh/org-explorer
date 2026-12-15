param(
    [ValidatePattern('^[0-9a-f]{40}\z')][string] $ExpectedRevision,
    [string] $ResultsDirectory = '.ci-results\non-ui-performance'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot\PerformanceSuite.ps1"

Push-Location $root
$previousTiming = $env:SCALE_TIMING_FILE
try {
    $revision = (& git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Cannot resolve HEAD revision.' }
    if ($ExpectedRevision -and $revision -cne $ExpectedRevision) {
        throw "Checked-out HEAD ($revision) does not match requested candidate ($ExpectedRevision)."
    }
    $results = [IO.Path]::GetFullPath($ResultsDirectory, $root)
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    foreach ($stale in @(Get-ChildItem -LiteralPath $results -Filter '*.trx' -File -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $stale.FullName -Force
    }
    $timingFile = Join-Path $results 'scale-measurements.log'
    if (Test-Path -LiteralPath $timingFile) { Remove-Item -LiteralPath $timingFile -Force }
    $env:SCALE_TIMING_FILE = $timingFile

    $timer = [Diagnostics.Stopwatch]::StartNew()
    & dotnet restore tests\OrgExplorer.Persistence.Tests --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for OrgExplorer.Persistence.Tests.' }
    & dotnet test tests\OrgExplorer.Persistence.Tests -c Release --no-restore --filter $PerformanceFilter --logger trx --results-directory $results
    if ($LASTEXITCODE -ne 0) { throw 'Non-UI 10,000-Person performance test failed.' }
    Assert-PerformanceResults $results

    $operations = [Collections.Generic.List[object]]::new()
    $profileLatency = $null
    if (Test-Path -LiteralPath $timingFile -PathType Leaf) {
        foreach ($line in @(Get-Content -LiteralPath $timingFile)) {
            if ($line -cmatch '^SCALE ORDINARY-PROFILE (?<json>\{.+\})\z') {
                $profileLatency = $Matches.json | ConvertFrom-Json -AsHashtable
            } elseif ($line -cmatch '^SCALE (?<op>[A-Za-z0-9_-]+): (?<ms>[0-9]+(?:\.[0-9]+)?) ms\z') {
                $operations.Add([ordered]@{ operation = $Matches.op; ms = [double]$Matches.ms })
            }
        }
    }
    $elapsed = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
    $summary = [ordered]@{
        suite = 'non-ui-performance'; candidate = $revision; runId = $env:GITHUB_RUN_ID
        outcome = 'Passed'; executionSeconds = $elapsed
        profileSaveP95Ms = if ($profileLatency) { [Math]::Round([double]$profileLatency.p95Ms, 1) } else { $null }
        profileSaveBudgetMs = if ($profileLatency) { [int]$profileLatency.budgetMs } else { 1000 }
        operations = @($operations.ToArray())
    }
    $summary | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $results 'summary.json') -Encoding utf8NoBOM

    if ($env:GITHUB_STEP_SUMMARY) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add('### Non-UI 10,000-Person SQLite performance')
        $lines.Add('')
        $lines.Add("Candidate: ``$revision`` | Elapsed: **$elapsed s**")
        $lines.Add('')
        if ($profileLatency) {
            $lines.Add('| Hard C# p95 gate | Measured p95 | Budget |')
            $lines.Add('| --- | ---: | ---: |')
            $lines.Add("| Ordinary profile Save (21 samples) | $([Math]::Round([double]$profileLatency.p95Ms, 1)) ms | <= $($profileLatency.budgetMs) ms |")
            $lines.Add('')
        }
        if ($operations.Count -gt 0) {
            $lines.Add('| Operation | Duration (ms) |')
            $lines.Add('| --- | ---: |')
            foreach ($op in $operations) { $lines.Add("| ``$($op.operation)`` | $([Math]::Round($op.ms, 1)) |") }
            $lines.Add('')
        }
        ($lines -join "`n") | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
} finally {
    $env:SCALE_TIMING_FILE = $previousTiming
    Pop-Location
}
