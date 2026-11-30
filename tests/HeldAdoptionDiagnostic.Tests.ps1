$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\HeldAdoptionDiagnostic.ps1"
$workflow = Get-Content "$root\.github\workflows\ci.yml" -Raw
if ($workflow -cnotmatch '(?s)held_adoption_diagnostic:\s+description:[^\r\n]+\s+required: false\s+default: false\s+type: boolean' -or
    !$workflow.Contains('HELD_DIAGNOSTIC_EXPECTED_REVISION: ${{ inputs.held_adoption_revision }}')) {
    throw 'The diagnostic must default off and require an independently supplied exact revision.'
}
foreach ($job in @('core', 'filesystem', 'desktop', 'high-resolution', 'ci', 'scale-verification', 'release-verification', 'core-capacity')) {
    $body = [regex]::Match($workflow, "(?ms)^  ${job}:\r?`n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    if ($body -cnotmatch 'if:[^\r\n]+!inputs\.held_adoption_diagnostic') {
        throw "Diagnostic selection must exclude other jobs and the accepting aggregate: $job"
    }
}
$diagnosticJob = [regex]::Match($workflow, '(?ms)^  held-adoption-diagnostic:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
foreach ($required in @('github.event_name == ''workflow_dispatch'' && inputs.held_adoption_diagnostic',
    'timeout-minutes: 15', 'LANE_STARTED_AT=', 'fetch-depth: 0', 'held-adoption-diagnostic-${{ github.run_id }}-${{ github.run_attempt }}',
    '-ExpectedRevision $env:HELD_DIAGNOSTIC_EXPECTED_REVISION', 'if: ${{ always() }}')) {
    if (!$diagnosticJob.Contains($required)) { throw "Required single-run diagnostic route contract missing: $required" }
}
if ($diagnosticJob -match 'matrix:|continue-on-error:|run_scale_verification=true|run_release_verification=true' -or
    ([regex]::Matches($diagnosticJob, 'Invoke-HeldAdoptionDiagnostic ')).Count -ne 1) {
    throw 'The bounded diagnostic route may admit only one original complete workspace invocation.'
}
$uploadPaths = @([regex]::Matches($diagnosticJob, '(?m)^            (\.ci-results/[^\r\n]+)').Groups |
    Where-Object Name -eq 1 | ForEach-Object Value)
if (($uploadPaths -join "`n") -cne (@('.ci-results/held-adoption-diagnostic.json',
    '.ci-results/desktop-workspace/*.json', '.ci-results/desktop-workspace/*.log',
    '.ci-results/desktop-workspace/*.png') -join "`n")) {
    throw 'Only authoritative JSON, original logs and PNGs may upload; uncommitted .stage output must stay excluded.'
}
$baselineSource = '3bfff2af66ab289fe79f1bd9c629bc893d93d42c'
function Get-Original([string]$Path) {
    $content = @(& git -C $root show "${baselineSource}:$Path")
    if ($LASTEXITCODE -ne 0) { throw "Original source unavailable: $Path" }
    ($content -join "`n").Replace("`r`n", "`n")
}
$originalControl = Get-Original 'tests/OrgExplorer.Desktop.Smoke/HeldSnapshotAdoption.cs'
$control = (Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\HeldSnapshotAdoption.cs" -Raw).Replace("`r`n", "`n").TrimEnd()
$driverMarker = 'internal static class HeldSnapshotAdoption'
if ($control.Substring($control.IndexOf($driverMarker)) -cne $originalControl.Substring($originalControl.IndexOf($driverMarker))) {
    throw 'The actual driver, held guards, capture ordering, release and exception/report arbitration must remain byte-identical.'
}
$phaseMarker = '    public void ObservePhase('
$phaseEnd = '    public void Dispose()'
if ($control.Substring($control.IndexOf($phaseMarker), $control.IndexOf($phaseEnd) - $control.IndexOf($phaseMarker)) -cne
    $originalControl.Substring($originalControl.IndexOf($phaseMarker), $originalControl.IndexOf($phaseEnd) - $originalControl.IndexOf($phaseMarker))) {
    throw 'The true producer admission, one-second wait, clock, shared-memory publication and release mechanics changed.'
}
$originalJourney = Get-Original 'tests/OrgExplorer.Desktop.Smoke/SnapshotSynchronization.cs'
$journey = (Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\SnapshotSynchronization.cs" -Raw).Replace("`r`n", "`n")
$journeyEnd = "        SetSettingsVisible(window, true);`n        Await(() => Find(window, `"SyncNow`")"
function Get-HeldJourney([string]$Text) {
    $start = $Text.LastIndexOf('HeldSnapshotAdoption.Run(')
    $end = $Text.IndexOf($journeyEnd, $start)
    if ($start -lt 0 -or $end -lt 0) { throw 'The actual held journey seam is missing.' }
    $Text.Substring($start, $end - $start)
}
$queryActionPattern = '\b(?:Find|SetSettingsVisible|PrepareAction|OpenSmokeWorkspace|CaptureVisualEvidence|PersonReady|DraftObserved|EditorReady)\([^)]*\)|\b(?:settingsAction|editAction|synchronization)\.Invoke\b|\bselection\.Select\b|\.GetUpdatedCache\([^)]*\)|\.GetCurrentPattern\([^)]*\)|\.Current\.(?:IsEnabled|IsOffscreen)|\.SetValue\("[^"]*"\)'
$originalCalls = [regex]::Matches((Get-HeldJourney $originalJourney), $queryActionPattern).Value -replace '\s+', ''
$calls = [regex]::Matches((Get-HeldJourney $journey), $queryActionPattern).Value -replace '\s+', ''
if (($calls -join "`n") -cne ($originalCalls -join "`n")) {
    throw 'Existing native actions, fresh provider/pattern requests, predicates or independent public reopen were added, removed or reordered.'
}
$originalCapture = Get-Original 'tests/OrgExplorer.Desktop.Smoke/VisualEvidence.cs'
$capture = Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\VisualEvidence.cs" -Raw
$capturePattern = '\b(?:GetSystemMetrics|GetDC|CreateCompatibleDC|CreateCompatibleBitmap|SelectObject|BitBlt|DeleteObject|DeleteDC|ReleaseDC|GetDpiForWindow)\(|window\.Current\.\w+|File\.Create\(|encoder\.Save\(|BitmapFrame\.Create\(|Imaging\.CreateBitmapSourceFromHBitmap\('
if (([regex]::Matches($capture, $capturePattern).Value -join "`n") -cne
    ([regex]::Matches($originalCapture, $capturePattern).Value -join "`n")) {
    throw 'Capture must retain the actual original provider/native calls, bitmap actions and inseparable Save(FileStream).'
}
& git -C $root diff --quiet $baselineSource -- src eng/Run-CiLane.ps1 eng/DesktopResults.ps1 eng/TimingPolicy.ps1 `
    eng/desktop-timing-policy.json eng/high-resolution-timing-policy.json tests/DesktopPartitions.json tests/DesktopScenarios.json
if ($LASTEXITCODE -ne 0) { throw 'Protected product/runner/selection/policy paths changed.' }
Write-Host 'PASS: original driver/producer mechanics are byte-identical; original ordered native/capture calls and protected product/runner/policies are unchanged.'
$location = Get-Location
$saved = @{}
foreach ($key in @('GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_ACTIONS',
    'GITHUB_REPOSITORY', 'GITHUB_EVENT_NAME', 'GITHUB_WORKFLOW_REF', 'GITHUB_WORKFLOW_SHA',
    'GITHUB_REF', 'RUNNER_ENVIRONMENT', 'ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC',
    'ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION', 'HELD_DIAGNOSTIC_CONFLICTING_SELECTIONS', 'LANE_STARTED_AT')) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
$fixtureRoot = Join-Path $root ('.test-workspaces\held diagnostic-' + [guid]::NewGuid().ToString('N'))
try {
    foreach ($damage in @('revision', 'environment-sha', 'repository', 'workflow', 'run', 'branch', 'dirty', 'cwd', 'product', 'policy',
        'conflicting-selection', 'none', 'runner-failure', 'report-failure')) {
        $fixture = Join-Path $fixtureRoot $damage
        New-Item -ItemType Directory -Path "$fixture\src", "$fixture\eng", "$fixture\tests" -Force | Out-Null
        'original product' | Set-Content "$fixture\src\product.txt"
        '.ci-results/' | Set-Content "$fixture\.gitignore"
        foreach ($file in @('Run-CiLane.ps1', 'DesktopResults.ps1', 'TimingPolicy.ps1',
            'desktop-timing-policy.json', 'high-resolution-timing-policy.json')) {
            'unchanged runner contract' | Set-Content "$fixture\eng\$file"
        }
        foreach ($file in @('DesktopScenarios.json', 'DesktopPartitions.json')) {
            'unchanged selection' | Set-Content "$fixture\tests\$file"
        }
        git -C $fixture init --quiet
        git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid add .
        git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m baseline
        $baseline = (git -C $fixture rev-parse HEAD).Trim()
        if ($damage -eq 'product') { 'changed product' | Set-Content "$fixture\src\product.txt" }
        if ($damage -eq 'policy') { 'changed policy' | Set-Content "$fixture\eng\desktop-timing-policy.json" }
        if ($damage -in @('product', 'policy')) {
            git -C $fixture add .
            git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m changed
        }
        $candidate = (git -C $fixture rev-parse HEAD).Trim()
        $env:GITHUB_SHA = $candidate
        $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
        $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
        $env:GITHUB_WORKFLOW_REF = 'geevensingh/org-explorer/.github/workflows/ci.yml@refs/heads/geevensingh-held-adoption-fixture'
        $env:GITHUB_WORKFLOW_SHA = $candidate
        $env:GITHUB_RUN_ID = '123'
        $env:GITHUB_RUN_ATTEMPT = '1'
        $env:GITHUB_ACTIONS = 'true'
        $env:RUNNER_ENVIRONMENT = 'github-hosted'
        $env:GITHUB_REF = 'refs/heads/geevensingh-held-adoption-fixture'
        $env:LANE_STARTED_AT = '2026-11-30T00:00:00Z'
        $env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC = 'previous value'
        $env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION = 'previous source'
        $env:HELD_DIAGNOSTIC_CONFLICTING_SELECTIONS = if ($damage -eq 'conflicting-selection') { 'true' } else { 'false' }
        if ($damage -eq 'revision') { $candidate = 'a' * 40 }
        if ($damage -eq 'environment-sha') { $env:GITHUB_SHA = 'b' * 40 }
        if ($damage -eq 'repository') { $env:GITHUB_REPOSITORY = 'other/repository' }
        if ($damage -eq 'workflow') { $env:GITHUB_WORKFLOW_SHA = 'c' * 40 }
        if ($damage -eq 'run') { $env:GITHUB_RUN_ID = '456' }
        if ($damage -eq 'branch') { $env:GITHUB_REF = 'refs/heads/main' }
        if ($damage -eq 'dirty') { 'untracked' | Set-Content "$fixture\unexpected.txt" }
        Set-Location $(if ($damage -eq 'cwd') { $root } else { $fixture })
        $script:invocations = 0
        $failure = $null
        try {
            Invoke-HeldAdoptionDiagnostic -RepositoryPath $fixture -BaselineRevision $baseline `
                -ExpectedRevision $candidate -RunId '123' -RunAttempt '1' -RunLane {
                param($actualRoot)
                $script:invocations++
                if ((Get-Location).Path -cne $actualRoot -or $env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC -cne '1' -or
                    $env:LANE_STARTED_AT -cne '2026-11-30T00:00:00Z') {
                    throw 'Runner source/directory/diagnostic flag or original execution clock changed.'
                }
                if ($env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION -cne $candidate) { throw 'Actual source pin was lost.' }
                if ($damage -eq 'report-failure') {
                    New-Item -ItemType Directory -Path "$actualRoot\.ci-results\held-adoption-diagnostic.json" -Force | Out-Null
                }
                if ($damage -in @('runner-failure', 'report-failure')) { throw 'Original complete lane failed.' }
            }
        } catch { $failure = $_ }
        $admitted = $damage -in @('none', 'runner-failure', 'report-failure')
        if ($script:invocations -ne [int]$admitted) { throw "Precheck admitted wrong source: $damage" }
        if ($admitted -and $damage -eq 'none' -and $failure) { throw $failure }
        if (!$admitted -and !$failure) { throw "Missing precheck rejection: $damage" }
        if ($damage -in @('runner-failure', 'report-failure') -and $failure.Exception.Message -cne 'Original complete lane failed.') {
            throw 'Diagnostic reporting replaced the original functional failure.'
        }
        if ($env:ORG_EXPLORER_HELD_ADOPTION_DIAGNOSTIC -cne 'previous value') { throw 'Diagnostic flag leaked.' }
        if ($env:ORG_EXPLORER_HELD_ADOPTION_SOURCE_REVISION -cne 'previous source') { throw 'Source pin leaked.' }
        if ($damage -eq 'report-failure') { continue }
        $record = Get-Content "$fixture\.ci-results\held-adoption-diagnostic.json" -Raw | ConvertFrom-Json
        if (!$record.diagnosticOnly -or $record.complete -or $record.runnerInvoked -ne $admitted -or
            $record.expectedRevision -cne $candidate -or $record.runId -cne '123' -or $record.runAttempt -cne '1') {
            throw "Nonaccepting source/runner receipt is invalid: $damage"
        }
    }
    Write-Host 'PASS: wrong source/binding/product/policy/directory refuses admission; one complete lane preserves its clock, flag, outcome and nonaccepting receipt.'
} finally {
    Set-Location $location
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
}
