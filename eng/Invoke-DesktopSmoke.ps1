param(
    [Parameter(Mandatory)]
    [ValidateSet('smoke-profile-and-pixels', 'smoke-notes-search-and-refresh', 'smoke-lifecycle-and-updates', 'smoke-responsive-layout')]
    [string] $Scenario,
    [switch] $ControlledUpdates,
    [switch] $HighResolution,
    [string] $ResultsDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($ControlledUpdates -and $Scenario -cne 'smoke-lifecycle-and-updates') {
    throw 'Controlled update trust/effects overrides are permitted only for smoke-lifecycle-and-updates.'
}
if ($HighResolution -and $Scenario -cne 'smoke-responsive-layout') {
    throw 'High-resolution 1920x1080 display preparation is reserved for smoke-responsive-layout.'
}

$root = Split-Path $PSScriptRoot -Parent
$resultsRel = if ([string]::IsNullOrWhiteSpace($ResultsDirectory)) { ".ci-results\desktop-smoke-$Scenario" } else { $ResultsDirectory }
$results = [IO.Path]::GetFullPath($resultsRel, $root)
New-Item -ItemType Directory -Path $results -Force | Out-Null
foreach ($pattern in @('*.json', '*.png', '*.log')) {
    Get-ChildItem -LiteralPath $results -Filter $pattern -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction Stop
}
$buildDir = Join-Path $results 'build'

$previousResults = $env:DESKTOP_RESULTS_DIRECTORY
$previousFixture = $env:ORG_EXPLORER_UPDATE_FIXTURE
$updateFixture = $null

Push-Location $root
try {
    $env:DESKTOP_RESULTS_DIRECTORY = $results
    if ($ControlledUpdates) {
        $updateFixture = Join-Path $root ('.test-workspaces\update-trust-' + [guid]::NewGuid().ToString('N'))
        & (Join-Path $root 'eng\New-UpdateTestFixture.ps1') -Directory $updateFixture
        $env:ORG_EXPLORER_UPDATE_FIXTURE = $updateFixture
    } else {
        $env:ORG_EXPLORER_UPDATE_FIXTURE = $null
    }

    & dotnet restore src\OrgExplorer.Desktop --locked-mode --artifacts-path $buildDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for OrgExplorer.Desktop.' }
    & dotnet restore tests\OrgExplorer.Desktop.Smoke --locked-mode --artifacts-path $buildDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed for OrgExplorer.Desktop.Smoke.' }

    $buildArgs = @('build', 'src\OrgExplorer.Desktop', '-c', 'Release', '--no-restore', '--artifacts-path', $buildDir)
    if ($ControlledUpdates) {
        $buildArgs += @(
            "-p:UpdateTrustFile=$(Join-Path $updateFixture 'trust.json')",
            "-p:UpdateEffectsFile=$(Join-Path $root 'tests\ControlledUpdateEffects.cs')"
        )
    }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed for OrgExplorer.Desktop.' }

    $displayCommand = if ($HighResolution) {
        if ($env:GITHUB_ACTIONS -ceq 'true' -and
            $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows') {
            '--prepare-high-resolution'
        } else {
            '--verify-high-resolution'
        }
    } else {
        '--verify-standard-display'
    }
    & dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-restore --artifacts-path $buildDir -- $displayCommand
    if ($LASTEXITCODE -ne 0) { throw "Desktop display prerequisite ($displayCommand) failed." }

    $desktopExe = Join-Path $buildDir 'bin\OrgExplorer.Desktop\release\OrgExplorer.Desktop.exe'
    & dotnet run --project tests\OrgExplorer.Desktop.Smoke -c Release --no-build --no-restore --artifacts-path $buildDir -- $desktopExe $Scenario
    if ($LASTEXITCODE -ne 0) { throw "Desktop smoke scenario '$Scenario' failed." }

    $reportPath = Join-Path $results 'scenarios.json'
    if (!(Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw "Missing desktop scenario results: $reportPath" }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    $entries = @($report.scenarios)
    if ($report.schemaVersion -ne 1 -or $entries.Count -ne 1 -or $entries[0].name -cne $Scenario -or
        $entries[0].status -cne 'Passed' -or $entries[0].error) {
        throw "Desktop smoke scenario '$Scenario' did not record a clean Passed result."
    }
} finally {
    $env:DESKTOP_RESULTS_DIRECTORY = $previousResults
    $env:ORG_EXPLORER_UPDATE_FIXTURE = $previousFixture
    if ($updateFixture -and (Test-Path -LiteralPath $updateFixture)) {
        Remove-Item -LiteralPath $updateFixture -Recurse -Force
    }
    Pop-Location
}
