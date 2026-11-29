param([Parameter(Mandatory)][string] $PreparedRoot)
$ErrorActionPreference = 'Stop'
$root = git rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Owned checkout unavailable.' }
foreach ($name in @('Binding.ps1', 'Prepare-Reading175.ps1', 'Invoke-Reading175.ps1', 'Test-Reading175.ps1')) {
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
. (Join-Path $PSScriptRoot 'Binding.ps1')
$bindingResults = Join-Path $PreparedRoot ('owned-binding-test-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $bindingResults
$initialPath = Join-Path $bindingResults 'binding.initial.json'
$fixtureBinding = @{
    schema = 1; acceptance = $false; phase = 'initial'; collectionComplete = $false
    functionalRunnerPassed = $null; sessionTag = [guid]::NewGuid().ToString('N')
    workflowSha = (git rev-parse HEAD); observedSourceRevision = $prepared.observedSourceRevision
    overlaySha256 = $prepared.overlaySha256; toolSha256 = $prepared.toolSha256; archiveSha256 = $prepared.archiveSha256
    runId = $null; runAttempt = $null; nonUiFixture = $true
    originalCeilingSeconds = 900; selection = '--high-resolution-reading'
}
Write-Reading175Binding -Path $initialPath -Binding $fixtureBinding
$initialHash = (Get-FileHash -LiteralPath $initialPath).Hash
$persisted = Get-Content -LiteralPath $initialPath -Raw | ConvertFrom-Json
if ($persisted.collectionComplete -or $null -ne $persisted.functionalRunnerPassed -or
    $persisted.sessionTag -cne $fixtureBinding.sessionTag -or
    $persisted.workflowSha -cne $fixtureBinding.workflowSha -or
    $persisted.toolSha256 -cne $prepared.toolSha256) {
    throw 'Initial binding did not persist incomplete independent provenance.'
}
$rejected = $false
try { Write-Reading175Binding -Path $initialPath -Binding @{ collectionComplete = $true } }
catch [IO.IOException] { $rejected = $true }
if (!$rejected -or (Get-FileHash -LiteralPath $initialPath).Hash -cne $initialHash) {
    throw 'Create-new initial provenance was overwritten by enrichment.'
}
$finalPath = Join-Path $bindingResults 'binding.json'
$heldOutput = [IO.File]::Open($finalPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $rejected = $false
    try { Write-Reading175Binding -Path $finalPath -Binding @{ collectionComplete = $true } }
    catch [IO.IOException] { $rejected = $true }
    if (!$rejected -or (Get-FileHash -LiteralPath $initialPath).Hash -cne $initialHash -or
        (Get-Content -LiteralPath $initialPath -Raw | ConvertFrom-Json).collectionComplete) {
        throw 'Failed final enrichment lost or promoted initial provenance.'
    }
} finally { $heldOutput.Dispose() }
Remove-Item -LiteralPath $finalPath
if (Test-Path -LiteralPath $finalPath) { throw 'Missing final enrichment unexpectedly exists.' }
Write-Host 'PASS: incomplete initial nonce/identity persists independently; enrichment cannot overwrite it or promote failed/missing final output.'
$finalBinding = @{} + $fixtureBinding
$finalBinding.phase = 'final'
$finalBinding.initialBindingSha256 = $initialHash
Write-Reading175Binding -Path $finalPath -Binding $finalBinding
if ((Get-FileHash -LiteralPath $initialPath).Hash -cne $initialHash -or
    (Get-Content -LiteralPath $finalPath -Raw | ConvertFrom-Json).initialBindingSha256 -cne $initialHash) {
    throw 'Final enrichment did not retain its independent initial binding.'
}
$failedFlushPath = Join-Path $bindingResults 'after-bytes.binding.json'
$failedFlushBinding = @{} + $finalBinding
$failedFlushBinding.collectionComplete = $true
$flushEvidence = @{ reached = $false; complete = $false; initialHash = $null; nonce = $null }
$rejected = $false
try {
    Write-Reading175Binding -Path $failedFlushPath -Binding $failedFlushBinding -FlushToDisk {
        param([IO.FileStream] $Stream)
        $Stream.Flush()
        $input = [IO.File]::Open($Stream.Name, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        $reader = [IO.StreamReader]::new($input)
        try {
            $visible = $reader.ReadToEnd() | ConvertFrom-Json
            $flushEvidence.reached = $true
            $flushEvidence.complete = $visible.collectionComplete
            $flushEvidence.initialHash = $visible.initialBindingSha256
            $flushEvidence.nonce = $visible.sessionTag
        } finally { $reader.Dispose() }
        throw [IO.IOException]::new('Owned durability failure after complete JSON bytes became readable.')
    }
} catch [IO.IOException] {
    if ($_.Exception.Message -ne 'Owned durability failure after complete JSON bytes became readable.') { throw }
    $rejected = $true
}
if (!$rejected -or !$flushEvidence.reached -or !$flushEvidence.complete -or
    $flushEvidence.initialHash -cne $initialHash -or $flushEvidence.nonce -cne $fixtureBinding.sessionTag) {
    throw 'Durability regression did not reach readable complete JSON with the correct initial identity.'
}
if ((Test-Path -LiteralPath $failedFlushPath) -or
    (Get-FileHash -LiteralPath $initialPath).Hash -cne $initialHash -or
    (Get-Content -LiteralPath $initialPath -Raw | ConvertFrom-Json).collectionComplete) {
    throw 'Failed durability after readable complete bytes exposed an authoritative final binding.'
}
Write-Host 'PASS: readable complete bytes followed by failed durable flush never publish an authoritative final binding.'
$committedPath = Join-Path $bindingResults 'committed.binding.json'
Write-Reading175Binding -Path $committedPath -Binding $failedFlushBinding
$committed = Get-Content -LiteralPath $committedPath -Raw | ConvertFrom-Json
if (!$committed.collectionComplete -or $committed.initialBindingSha256 -cne $initialHash -or
    $committed.sessionTag -cne $fixtureBinding.sessionTag) {
    throw 'Successful durable publication did not retain the final identity.'
}
$killedInitial = Join-Path $bindingResults 'killed.initial.json'
$killedFinal = Join-Path $bindingResults 'killed.final.json'
$bindingModule = (Join-Path $PSScriptRoot 'Binding.ps1').Replace("'", "''")
$fixtureJson = ($fixtureBinding | ConvertTo-Json -Depth 8 -Compress).Replace("'", "''")
$childScript = @"
`$ErrorActionPreference = 'Stop'
. '$bindingModule'
`$binding = '$fixtureJson' | ConvertFrom-Json -AsHashtable
Write-Reading175Binding -Path '$($killedInitial.Replace("'", "''"))' -Binding `$binding
`$binding.phase = 'final'
`$binding.collectionComplete = `$true
`$binding.initialBindingSha256 = (Get-FileHash -LiteralPath '$($killedInitial.Replace("'", "''"))').Hash
Write-Reading175Binding -Path '$($killedFinal.Replace("'", "''"))' -Binding `$binding -FlushToDisk {
    param([IO.FileStream] `$Stream)
    `$Stream.Flush()
    [IO.File]::WriteAllText('$($killedInitial.Replace("'", "''")).ready', `$Stream.Name)
    Start-Sleep -Seconds 60
    `$Stream.Flush(`$true)
}
"@
$startInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
foreach ($argument in @('-NoProfile', '-EncodedCommand',
    [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childScript)))) {
    $startInfo.ArgumentList.Add($argument)
}
$child = [Diagnostics.Process]::Start($startInfo)
try {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath ($killedInitial + '.ready')) -and !$child.HasExited -and $deadline.Elapsed.TotalSeconds -lt 10) {
        Start-Sleep -Milliseconds 20
    }
    if (!(Test-Path -LiteralPath ($killedInitial + '.ready'))) { throw 'Owned non-UI binding fixture did not reach the after-bytes durability boundary.' }
    $child.Kill($true)
    if (!$child.WaitForExit(5000)) { throw 'Owned non-UI binding fixture did not terminate.' }
    $survived = Get-Content -LiteralPath $killedInitial -Raw | ConvertFrom-Json
    $uncommittedPath = Get-Content -LiteralPath ($killedInitial + '.ready') -Raw
    $uncommitted = Get-Content -LiteralPath $uncommittedPath -Raw | ConvertFrom-Json
    if ($survived.collectionComplete -or $null -ne $survived.functionalRunnerPassed -or
        $survived.sessionTag -cne $fixtureBinding.sessionTag -or (Test-Path -LiteralPath $killedFinal) -or
        !$uncommitted.collectionComplete -or $uncommitted.sessionTag -cne $fixtureBinding.sessionTag -or
        $uncommitted.initialBindingSha256 -cne (Get-FileHash -LiteralPath $killedInitial).Hash) {
        throw 'Actual owned termination lost initial provenance or claimed missing enrichment complete.'
    }
} finally {
    if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
    $child.Dispose()
}
Write-Host 'PASS: actual owned non-UI termination after readable complete bytes retains incomplete initial evidence and no authoritative final.'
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
if ($workflow -notmatch 'reading175/binding.initial.json') { throw 'Artifact upload dropped initial provenance.' }
$launcher = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Invoke-Reading175.ps1') -Raw
if ($launcher -notmatch '(?s)Write-Reading175Binding -Path \$initialPath -Binding \$binding.*?Set-Location -LiteralPath \$source.*?Run-CiLane.ps1') {
    throw 'Durable initial binding must precede entry into the unchanged runner.'
}
Write-Host 'PASS: source bytes/policies preserved; shared UI blocked; original watchdog kills actual non-UI request and keeps Failed; launcher is one-shot nonaccepting.'
