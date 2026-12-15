param(
    [Parameter(Mandatory)][ValidateSet('prefix', 'tail')][string] $Worker,
    [ValidatePattern('^[0-9a-f]{40}\z')][string] $ExpectedRevision,
    [string] $PrefixHandoffDirectory,
    [string] $RunId = $env:GITHUB_RUN_ID,
    [string] $ResultsDirectory = '.ci-results\ui-scale'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (![Environment]::UserInteractive) {
    throw 'UI scale requires an interactive, unlocked hosted or dedicated isolated Windows desktop. No rendering checks may be skipped.'
}
$root = Split-Path $PSScriptRoot -Parent

Push-Location $root
$envKeys = @('GITHUB_SHA', 'UI_SCALE_REVISION', 'GITHUB_RUN_ID', 'UI_SCALE_HANDOFF_DIRECTORY', 'DESKTOP_RESULTS_DIRECTORY', 'SCALE_TIMING_FILE', 'SCALE_DEADLINE_AT')
$previous = @{}
foreach ($k in $envKeys) { $previous[$k] = [Environment]::GetEnvironmentVariable($k) }
try {
    $revision = (& git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Cannot resolve HEAD revision.' }
    if ($ExpectedRevision -and $revision -cne $ExpectedRevision) {
        throw "Checked-out HEAD ($revision) does not match requested candidate ($ExpectedRevision)."
    }
    $resolvedRunId = if (![string]::IsNullOrWhiteSpace($RunId)) { $RunId.Trim() } else { 'local-' + [guid]::NewGuid().ToString('N') }
    $workers = Get-Content -LiteralPath (Join-Path $root 'tests\UiScaleWorkers.json') -Raw | ConvertFrom-Json -AsHashtable
    $requiredScenarios = @($workers[$Worker])
    if ($requiredScenarios.Count -eq 0) { throw "No UI scale scenarios declared for worker '$Worker'." }

    $results = [IO.Path]::GetFullPath($ResultsDirectory, $root)
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    foreach ($pattern in @('*.json', '*.png', '*.log')) {
        Get-ChildItem -LiteralPath $results -Filter $pattern -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction Stop
    }
    $buildDir = Join-Path $results 'build'
    $handoffDir = if ($Worker -ceq 'prefix') {
        $dir = Join-Path $results 'handoff'
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        $dir
    } else {
        if ([string]::IsNullOrWhiteSpace($PrefixHandoffDirectory)) {
            throw 'The UI scale tail worker requires -PrefixHandoffDirectory from ui-scale-prefix.'
        }
        $resolvedHandoff = [IO.Path]::GetFullPath($PrefixHandoffDirectory, $root)
        $handoffMetaPath = Join-Path $resolvedHandoff 'handoff.json'
        if (!(Test-Path -LiteralPath $handoffMetaPath -PathType Leaf)) {
            throw "Missing prefix handoff metadata: $handoffMetaPath"
        }
        $handoffMeta = Get-Content -LiteralPath $handoffMetaPath -Raw | ConvertFrom-Json
        if (!$handoffMeta.binding -or $handoffMeta.binding.revision -cne $revision -or $handoffMeta.binding.runId -cne $resolvedRunId) {
            throw "Prefix handoff binding (revision=$($handoffMeta.binding.revision), runId=$($handoffMeta.binding.runId)) does not match candidate $revision and runId $resolvedRunId."
        }
        $resolvedHandoff
    }

    $env:GITHUB_SHA = $revision
    $env:UI_SCALE_REVISION = $revision
    $env:GITHUB_RUN_ID = $resolvedRunId
    $env:UI_SCALE_HANDOFF_DIRECTORY = $handoffDir
    $env:DESKTOP_RESULTS_DIRECTORY = $results
    $env:SCALE_TIMING_FILE = Join-Path $results 'scale-measurements.log'
    if ([string]::IsNullOrWhiteSpace($env:SCALE_DEADLINE_AT)) {
        $env:SCALE_DEADLINE_AT = [DateTimeOffset]::UtcNow.AddMinutes(25).ToString('O')
    }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    & dotnet restore src\OrgExplorer.Desktop --locked-mode --artifacts-path $buildDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for OrgExplorer.Desktop.' }
    & dotnet restore tests\OrgExplorer.Desktop.Smoke --locked-mode --artifacts-path $buildDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for OrgExplorer.Desktop.Smoke.' }
    & dotnet build src\OrgExplorer.Desktop -c Release --no-restore --artifacts-path $buildDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed for OrgExplorer.Desktop.' }
    $displayCommand = if ($env:GITHUB_ACTIONS -ceq 'true' -and
        $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows') {
        '--prepare-high-resolution'
    } else { '--verify-high-resolution' }
    & dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-restore --artifacts-path $buildDir -- $displayCommand
    if ($LASTEXITCODE -ne 0) { throw "Hosted 1920x1080 display prerequisite ($displayCommand) failed." }
    $desktopExe = Join-Path $buildDir 'bin\OrgExplorer.Desktop\release\OrgExplorer.Desktop.exe'
    & dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-build --no-restore --artifacts-path $buildDir -- $desktopExe "--ui-scale-$Worker"
    if ($LASTEXITCODE -ne 0) { throw "UI scale worker '$Worker' failed." }

    $reportPath = Join-Path $results 'scenarios.json'
    if (!(Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw "Missing UI scale scenario results: $reportPath" }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    $scenarios = @($report.scenarios)
    if ($report.schemaVersion -ne 1 -or $scenarios.Count -ne $requiredScenarios.Count -or
        @($scenarios.name | Select-Object -Unique).Count -ne $requiredScenarios.Count -or
        (Compare-Object @($requiredScenarios | Sort-Object) @($scenarios.name | Sort-Object) -CaseSensitive)) {
        throw "UI scale scenario results do not match the required '$Worker' worker selection."
    }
    foreach ($scenario in $scenarios) {
        if ($scenario.status -cne 'Passed' -or $scenario.error -or !$scenario.startedAt -or !$scenario.finishedAt -or
            $null -eq $scenario.seconds -or $scenario.seconds -lt 0 -or
            [DateTimeOffset]$scenario.finishedAt -lt [DateTimeOffset]$scenario.startedAt) {
            throw "UI scale scenario '$($scenario.name)' did not finish successfully: $($scenario.status) $($scenario.error)"
        }
    }

    $latencies = [Collections.Generic.List[object]]::new()
    foreach ($file in @(Get-ChildItem -LiteralPath $results -Filter '*-latency*.json' -File | Sort-Object Name)) {
        $doc = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        $p95 = if ($doc.PSObject.Properties.Name -ccontains 'localDurability' -and $null -ne $doc.localDurability) {
            [double]$doc.localDurability.p95Ms
        } elseif ($doc.PSObject.Properties.Name -ccontains 'p95Ms') {
            [double]$doc.p95Ms
        } else { $null }
        if ($null -ne $p95) {
            $latencies.Add([ordered]@{ file = $file.Name; p95Ms = [Math]::Round($p95, 1); budgetMs = 1500 })
        }
    }
    $elapsed = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
    [ordered]@{
        suite = "ui-scale-$Worker"; candidate = $revision; runId = $resolvedRunId
        outcome = 'Passed'; executionSeconds = $elapsed
        scenarios = @($scenarios | ForEach-Object { [ordered]@{ name = $_.name; status = $_.status; seconds = [Math]::Round([double]$_.seconds, 2) } })
        latencies = @($latencies.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $results 'summary.json') -Encoding utf8NoBOM

    if ($env:GITHUB_STEP_SUMMARY) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("### UI 10,000-Person scale ($Worker)")
        $lines.Add('')
        $lines.Add("Candidate: ``$revision`` | Run: ``$resolvedRunId`` | Elapsed: **$elapsed s**")
        $lines.Add('')
        if ($latencies.Count -gt 0) {
            $lines.Add('| Hard C# p95 gate | Measured p95 | Budget |')
            $lines.Add('| --- | ---: | ---: |')
            foreach ($lat in $latencies) {
                $lines.Add("| ``$($lat.file)`` | $($lat.p95Ms) ms | <= $($lat.budgetMs) ms |")
            }
            $lines.Add('')
        }
        $lines.Add('| Scenario | Status | Duration (s) |')
        $lines.Add('| --- | --- | ---: |')
        foreach ($sc in $scenarios) {
            $lines.Add("| ``$($sc.name)`` | $($sc.status) | $([Math]::Round([double]$sc.seconds, 2)) |")
        }
        $lines.Add('')
        ($lines -join "`n") | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
} finally {
    foreach ($k in $envKeys) { [Environment]::SetEnvironmentVariable($k, $previous[$k]) }
    Pop-Location
}
