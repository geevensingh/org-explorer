param([Parameter(Mandatory)][string] $PreparedRoot)
$ErrorActionPreference = 'Stop'
$root = git rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Owned checkout unavailable.' }
foreach ($name in @('Prepare-Reading175.ps1', 'Invoke-Reading175.ps1', 'Test-Reading175.ps1')) {
    $tokens = $null; $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $PSScriptRoot $name), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "Invalid diagnostic PowerShell syntax: $name." }
}
$rejected = $false
try { & (Join-Path $PSScriptRoot 'Prepare-Reading175.ps1') -ScratchRoot $root }
catch {
    if ($_.Exception.Message -ne 'Preparation requires a new, external, explicitly owned scratch directory.') { throw }
    $rejected = $true
}
if (!$rejected) { throw 'Preparation did not reject the product checkout.' }
if ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_ACTIONS -cne 'true') {
    $rejected = $false
    try { & (Join-Path $PSScriptRoot 'Invoke-Reading175.ps1') -ScratchRoot $PreparedRoot }
    catch {
        if ($_.Exception.Message -ne 'Native collection requires its separately approved disposable GitHub-hosted Windows job.') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'Shared-local native execution was not rejected before launch.' }
}
$prepared = Get-Content -LiteralPath (Join-Path $PreparedRoot 'preparation.json') -Raw | ConvertFrom-Json
$source = Join-Path $PreparedRoot 'source'
$manifest = Get-Content -LiteralPath (Join-Path $source 'reading175-overlay.json') -Raw | ConvertFrom-Json
$changed = @{}
foreach ($file in $manifest.changedFiles) { $changed[$file.path] = $file.sha256 }
foreach ($file in $manifest.originalFiles) {
    if ($file.path.StartsWith('src\') -and $changed.ContainsKey($file.path)) { throw 'Product source was instrumented.' }
    $expected = if ($changed.ContainsKey($file.path)) { $changed[$file.path] } else { $file.sha256 }
    if ((Get-FileHash -LiteralPath (Join-Path $source $file.path)).Hash -cne $expected) {
        throw "Source input changed after preparation/build: $($file.path)."
    }
}
$runner = Get-Content -LiteralPath (Join-Path $source 'eng\Run-CiLane.ps1') -Raw
$original = (git show 'ce4c17c1926e6b2218e4be92a035bbbab71091a3:eng/Run-CiLane.ps1') -join "`n"
if ($LASTEXITCODE -ne 0) { throw 'Immutable original runner unavailable.' }
function Get-Watchdog([string] $Text) {
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($Text, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw 'Original/overlay runner parse failure.' }
    $function = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-BudgetedDotnet'
    }, $true)
    if (!$function) { throw 'Missing original watchdog.' }
    return $function.Extent.Text.Replace("`r`n", "`n")
}
$watchdog = Get-Watchdog $runner
if ($watchdog -cne (Get-Watchdog $original)) { throw 'The original wait/kill/remaining-budget function changed.' }
. ([scriptblock]::Create($watchdog))
$results = Join-Path $PreparedRoot 'owned-watchdog-test'
if (Test-Path -LiteralPath $results) { throw 'Owned watchdog test output already exists; do not reuse evidence.' }
New-Item -ItemType Directory -Path $results | Out-Null
$artifactBuild = Join-Path $PreparedRoot 'tool-build'
$steps = [Collections.Generic.List[object]]::new()
$index = 0
$ceilingSeconds = 900
$started = [DateTimeOffset]::UtcNow.AddSeconds(-898)
$fixture = Join-Path $results 'held-producer.bin'
$interrupted = $false
try {
    Invoke-BudgetedDotnet held-producer @('run', '--project', (Join-Path $PSScriptRoot 'Reading175.csproj'),
        '-c', 'Release', '--no-build', '--no-restore', '--', 'hold-fixture', $fixture)
} catch {
    if ($_.Exception.Message -ne 'held-producer exceeded the remaining execution budget.') { throw }
    $interrupted = $true
}
if (!$interrupted -or $steps.Count -ne 1 -or $steps[0].status -cne 'Failed' -or
    !(Test-Path -LiteralPath ($fixture + '.ready'))) {
    throw 'The original watchdog did not kill the actual held non-UI producer and retain failure.'
}
dotnet $prepared.tool snapshot $fixture (Join-Path $results 'after-original-kill.json')
if ($LASTEXITCODE -ne 0) { throw 'At-original-kill primitive state is incomplete.' }
$snapshot = Get-Content -LiteralPath (Join-Path $results 'after-original-kill.json') -Raw | ConvertFrom-Json
if ($snapshot.Active.Count -ne 1 -or $snapshot.Active[0].Site -ne 175) {
    throw 'Original watchdog lost the outstanding owned request.'
}
$workflow = Get-Content -LiteralPath (Join-Path $root '.github\workflows\ci.yml') -Raw
if ($workflow -match '(?m)^\s+pull_request:|^\s+push:' -or
    $workflow -notmatch 'timeout-minutes: 15' -or
    ([regex]::Matches($workflow, 'Invoke-Reading175.ps1').Count -ne 1)) {
    throw 'Diagnostic-only workflow gained normal CI triggers, changed deadline or repeated collection.'
}
Write-Host 'PASS: source bytes/policies preserved; shared UI blocked; original watchdog kills actual non-UI request and keeps Failed; launcher is one-shot nonaccepting.'
