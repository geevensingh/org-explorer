param([string]$PublicationChild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\Invoke-OpeningClipboardDiagnostic.ps1"
if ($PublicationChild) {
    Add-Type -Path "$root\tests\OrgExplorer.Desktop.Smoke\OpeningDiagnosticFile.cs"
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
public sealed class HeldOpeningPublication : FileStream {
    private readonly string ready;
    public HeldOpeningPublication(string path, string ready)
        : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) { this.ready = ready; }
    protected override void Dispose(bool disposing) {
        base.Dispose(disposing);
        if (disposing) { File.WriteAllText(ready, "closed-before-publication"); Thread.Sleep(Timeout.Infinite); }
    }
}
'@
    $factory = [Func[string, IO.FileStream]] {
        param($stage)
        [HeldOpeningPublication]::new($stage, (Join-Path $PublicationChild 'ready'))
    }
    [OrgExplorer.Desktop.Smoke.OpeningDiagnosticFile]::Publish(
        (Join-Path $PublicationChild 'authoritative.json'),
        [Text.Encoding]::UTF8.GetBytes('{"complete":false,"diagnosticOnly":true}'), $factory)
    exit 0
}
$branch = 'refs/heads/geevensingh-opening-clipboard-diagnostic'
$revision = '1234567890123456789012345678901234567890'
$context = @{
    enabled = 'true'; repository = 'geevensingh/org-explorer'; eventRepository = 'geevensingh/org-explorer'
    event = 'workflow_dispatch'; ref = $branch; workflowRef = "geevensingh/org-explorer/.github/workflows/ci.yml@$branch"
    revision = $revision; head = $revision; workflowSha = $revision; eventRevision = $revision; dispatchedSha = $revision
    runId = '1234'; attempt = '1'; actions = 'true'; runner = 'github-hosted'; windows = $true
    core = 'false'; scale = 'false'; release = 'false'; clean = $true; includesBaseline = $true
    protectedUnchanged = $true; sourceRoot = $root; workingDirectory = $root; workspace = $root; scriptRoot = $root
    origin = 'https://github.com/geevensingh/org-explorer'; started = [DateTimeOffset]::UtcNow.ToString('O')
    inheritedBinding = $false
}
Assert-OpeningDiagnosticAdmission $context
foreach ($change in @(
    @{ enabled = 'false' }, @{ repository = 'other/repo' }, @{ eventRepository = 'other/repo' },
    @{ event = 'push' }, @{ ref = 'refs/heads/main' }, @{ workflowRef = 'other/workflow' },
    @{ revision = '1234567' }, @{ head = ('a' * 40) }, @{ workflowSha = ('b' * 40) },
    @{ eventRevision = ('c' * 40) }, @{ dispatchedSha = ('d' * 40) }, @{ runId = '' }, @{ attempt = '2' },
    @{ actions = 'false' }, @{ runner = 'self-hosted' }, @{ windows = $false },
    @{ core = 'true' }, @{ scale = 'true' }, @{ release = 'true' }, @{ clean = $false },
    @{ includesBaseline = $false }, @{ protectedUnchanged = $false },
    @{ sourceRoot = "$root\elsewhere" }, @{ workingDirectory = "$root\elsewhere" },
    @{ workspace = "$root\elsewhere" }, @{ scriptRoot = "$root\elsewhere" }, @{ origin = 'https://other/repo' },
    @{ started = [DateTimeOffset]::UtcNow.AddSeconds(-901).ToString('O') }, @{ started = '' },
    @{ inheritedBinding = $true }
)) {
    $candidate = $context.Clone()
    foreach ($key in $change.Keys) { $candidate[$key] = $change[$key] }
    $refused = $false
    try { Assert-OpeningDiagnosticAdmission $candidate } catch { $refused = $true }
    if (!$refused) { throw "Admission accepted invalid $($change.Keys -join ',')." }
}
Write-Host 'PASS: explicit revision, source/repo/workflow/run/attempt/root, baseline, options and charged setup fail closed.'

$binding = @{ revision = $revision; runId = '1234'; runAttempt = '1' }
foreach ($native in @(@{ state = 'UnknownMissing' }, @{ state = 'UnknownFaulted' },
    @{ state = 'Present'; value = @{} }, @{ state = 'Present'; value = @{ schemaVersion = 1; binding = $binding; evidence = @{ complete = $true } } })) {
    if ((Get-OpeningCollectionVerdict $native $binding) -in @('NoFaultObserved', 'TargetFaultObservedNonAtomic')) {
        throw 'Missing/faulted/malformed/unbound evidence acquired collection authority.'
    }
}
$stamp = @{ utc = '2000-01-01T00:00:00+00:00'; ticks = 1; thread = 1; apartment = 'STA' }
$fault = @{ ordinal = 1; start = $stamp.Clone(); end = $stamp.Clone(); outcome = 'Unexpected'
    error = @{ type = 'System.Windows.Automation.ElementNotAvailableException'; hResult = -2146233079 } }
$native = @{ state = 'Present'; value = @{ schemaVersion = 1; fixtureCase = 'opening-native/read'; binding = $binding.Clone()
    evidence = @{ schemaVersion = 1; diagnosticOnly = $true; complete = $false
        harnessPid = 10; fixturePid = 20; deadlineSeconds = 20; frequency = 10000000; lostOrRacy = $false
        readsStarted = 1; readsCompleted = 1; returned = 0; busy = 0; unexpected = 1; collectorFailure = $null
        observation = 'FaultObserved'; boundary = 'BeforeCleanup'; functionalReadOutcome = 'UnexpectedReadFailed'
        requiredFieldsAvailable = $true; fault = $fault; first = $fault; last = $fault
        rawNativeError = 'Unavailable/translated: managed HResult only.'
        owner = @{ start = $stamp.Clone(); end = $stamp.Clone(); value = @{ hwnd = 99; pid = 20; identity = 'OwnedFixture'; win32Error = $null } }
        harness = @{ start = $stamp.Clone(); end = $stamp.Clone(); value = @{ pid = 10; createdAt = '1999-01-01T00:00:00Z'; hasExited = $false; exitCode = $null } }
        fixture = @{ start = $stamp.Clone(); end = $stamp.Clone(); value = @{ pid = 20; createdAt = '1999-01-01T00:00:00Z'; hasExited = $false; exitCode = $null } }
        binaryIdentity = @{ start = $stamp.Clone(); end = $stamp.Clone(); value = @{ productSha256 = 'A' * 64; harnessSha256 = 'B' * 64; runtime = 'controlled metadata, not native evidence' } }
    } } }
if ((Get-OpeningCollectionVerdict $native $binding) -cne 'TargetFaultObservedNonAtomic') { throw 'A bound complete set of non-atomic primitive fields was not recognized.' }
$noFault = $native | ConvertTo-Json -Depth 20 -Compress | ConvertFrom-Json -AsHashtable -DateKind String
$noFault.value.evidence.observation = 'NoFaultObserved'
$noFault.value.evidence.boundary = 'AfterCleanup'
$noFault.value.evidence.functionalReadOutcome = 'AcceptedRead'
$noFault.value.evidence.unexpected = 0
$noFault.value.evidence.returned = 1
$noFault.value.evidence.fault = $null
$noFault.value.evidence.owner = $null
$noFault.value.evidence.harness = $null
$noFault.value.evidence.fixture = $null
$noFault.value.evidence.requiredFieldsAvailable = $false
foreach ($read in @($noFault.value.evidence.first, $noFault.value.evidence.last)) { $read.outcome = 'Returned'; $read.error = $null }
if ((Get-OpeningCollectionVerdict $noFault $binding) -cne 'NoFaultObserved') { throw 'A successful read must remain NoFaultObserved, not a repair or fault explanation.' }
foreach ($change in @(
    { param($n) $n.value.binding.runId = '999' },
    { param($n) $n.value.evidence.lostOrRacy = $true },
    { param($n) $n.value.evidence.readsCompleted = 0 },
    { param($n) $n.value.evidence.owner.value.pid = $null },
    { param($n) $n.value.evidence.owner.value.identity = 'Other' },
    { param($n) $n.value.evidence.fixture.value.pid = 21 },
    { param($n) $n.value.evidence.fault.start.apartment = $null },
    { param($n) $n.value.evidence.owner.start.utc = $null },
    { param($n) $n.value.evidence.fixture.value.Remove('hasExited') },
    { param($n) $n.value.evidence.fixture.value.hasExited = $null },
    { param($n) $n.value.evidence.binaryIdentity.start = $null },
    { param($n) $n.value.evidence.harness.start.thread = 2 },
    { param($n) $n.value.evidence.fault.error.Remove('hResult') },
    { param($n) $n.value.evidence.rawNativeError = 'independent raw native proof' }
)) {
    $candidate = $native | ConvertTo-Json -Depth 20 -Compress | ConvertFrom-Json -AsHashtable -DateKind String
    $null = & $change $candidate
    if ((Get-OpeningCollectionVerdict $candidate $binding) -cne 'Incomplete') { throw "Required field loss/race/mismatch acquired collection authority: $change" }
}
Write-Host 'PASS: raw-error translation, STA/query clock context, identity and required-field loss stay nonaccepting/incomplete.'
if (Test-OpeningOriginalResults @{ state = 'UnknownMissing' } @{ state = 'UnknownMissing' } $binding) {
    throw 'Missing runner receipts cannot mean the runner never ran, or establish complete required work.'
}
$execution = @{ revision = $revision; runId = '1234'; runAttempt = '1'; lane = 'desktop'; partition = 'workspace'
    complete = $true; ceilingSeconds = 900; configurationErrors = @()
    steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows',
        'profile-note-refresh', 'update-yield', 'release-isolation') | ForEach-Object { @{ name = $_; status = 'Passed' } }
    companionSteps = @('Update.Trust.Tests.ps1', 'ApplicationIcon.Tests.ps1', 'product-output-isolation') |
        ForEach-Object { @{ name = $_; status = 'Passed' } }
}
$scenarios = @{ scenarios = @('archival-navigation', 'compatibility-settings', 'update-settings', 'external-refresh') |
    ForEach-Object { @{ name = $_; status = 'Passed' } } }
if (!(Test-OpeningOriginalResults @{ state = 'Present'; value = $execution } @{ state = 'Present'; value = $scenarios } $binding)) {
    throw 'The full ordinary workspace manifest and companions were not recognized.'
}
foreach ($step in @($execution.steps) + @($execution.companionSteps) + @($scenarios.scenarios)) {
    $step.status = 'NotRun'
    if (Test-OpeningOriginalResults @{ state = 'Present'; value = $execution } @{ state = 'Present'; value = $scenarios } $binding) {
        throw 'Unreached required native/compiled work was accepted.'
    }
    $step.status = 'Passed'
}
Write-Host 'PASS: missing evidence remains unknown and every original workspace scenario/companion remains mandatory.'

$baseline = 'f5e11b44232ba985fc2f30423741d6d3582114e2'
$null = git diff --exit-code $baseline -- src eng\Run-CiLane.ps1 eng\TimingPolicy.ps1 eng\DesktopResults.ps1 `
    eng\desktop-timing-policy.json eng\high-resolution-timing-policy.json eng\core-timing-policy.json `
    tests\DesktopPartitions.json tests\DesktopScenarios.json tests\HighResolutionPartitions.json tests\HighResolutionScenarios.json `
    tests\OrgExplorer.Desktop.Smoke\CompiledXaml.cs tests\OrgExplorer.Desktop.Smoke\ProfileJourney.cs `
    tests\OrgExplorer.Desktop.Smoke\WorkspaceCompatibilityFlow.cs tests\OrgExplorer.Desktop.Smoke\SmokeScenarioRunner.cs
if ($LASTEXITCODE) { throw 'Protected product/runner/pump/policies/scenarios/prior-copy paths changed.' }
function Get-BaselineText([string]$Path) {
    $text = git show "${baseline}:$Path"
    if ($LASTEXITCODE) { throw 'Original source is unavailable.' }
    return ($text -join "`n").TrimEnd()
}
function Get-CurrentText([string]$Path) { return (Get-Content (Join-Path $root $Path) -Raw).Replace("`r`n", "`n").TrimEnd() }
$observer = Get-CurrentText 'tests\OrgExplorer.Desktop.Smoke\ClipboardObservation.cs'
$observer = $observer.Replace("Action<Func<bool>> awaitState,`n        OpeningClipboardDiagnostic? diagnostic = null)",
    'Action<Func<bool>> awaitState)').Replace('diagnostic is null ? readText() : diagnostic.ReadText(readText)', 'readText()')
if ($observer -cne (Get-BaselineText 'tests/OrgExplorer.Desktop.Smoke/ClipboardObservation.cs')) {
    throw 'Original exception filter, accepted-read latch, predicates or wait policy changed.'
}
$native = Get-CurrentText 'tests\OrgExplorer.Desktop.Smoke\WorkspaceOpening.Native.cs'
$native = $native.Replace("        var clipboardDiagnostic = holdReturn ? null : OpeningClipboardNative.Create(executable, process);`n", '')
$native = $native.Replace("PumpUntil,`n                clipboardDiagnostic);`n            clipboardDiagnostic?.Accepted();", 'PumpUntil);')
$diagnosticCleanup = @'
            clipboardDiagnostic?.BeforeCleanup();
            try
            {
                release.Set();
                creationRelease.Set();
                StopApplication(process);
            }
            finally
            {
                clipboardDiagnostic?.AfterCleanup();
                OpeningClipboardNative.ReportOutputFailure(clipboardDiagnostic);
            }
'@
$originalCleanup = @'
            release.Set();
            creationRelease.Set();
            StopApplication(process);
'@
$native = $native.Replace($diagnosticCleanup.Replace("`r`n", "`n"), $originalCleanup.Replace("`r`n", "`n"))
if ($native -cne (Get-BaselineText 'tests/OrgExplorer.Desktop.Smoke/WorkspaceOpening.Native.cs')) {
    throw 'Opening gestures, held work, predicate/privacy assertions or original finally cleanup changed.'
}
$ci = Get-CurrentText '.github\workflows\ci.yml'
$originalCi = Get-BaselineText '.github/workflows/ci.yml'
foreach ($job in @('core', 'filesystem', 'desktop', 'high-resolution', 'ci', 'scale-verification', 'release-verification', 'core-capacity')) {
    $pattern = '(?ms)^  ' + [regex]::Escape($job) + ':\n(?<body>.*?)(?=^  [\w-]+:|\z)'
    $body = [regex]::Match($ci, $pattern).Groups['body'].Value.TrimEnd()
    $oldBody = [regex]::Match($originalCi, $pattern).Groups['body'].Value.TrimEnd()
    if (!$body.Contains('!inputs.opening_clipboard_diagnostic') -or
        $body.Replace(' && !inputs.opening_clipboard_diagnostic', '') -cne $oldBody) {
        throw "Normal $job changed beyond the explicit diagnostic opt-out."
    }
}
$job = [regex]::Match($ci, '(?ms)^  opening-clipboard:\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if ($job -cnotmatch 'timeout-minutes: 15' -or
    ([regex]::Matches($job, '-Phase Run -Revision')).Count -ne 1 -or
    $job -cnotmatch 'ref: \$\{\{ inputs.opening_clipboard_revision \}\}' -or
    $job -match '/\*\.json' -or $job -match 'stage-') { throw 'Diagnostic source, single original partition, watchdog or authoritative upload selection changed.' }
Write-Host 'PASS: product, runner, PumpUntil, actions, predicates, latch and policies are original; all normal jobs differ only by explicit opt-out.'

$directory = Join-Path $root ('.ci-results\opening-publication-contract-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $directory
$process = $null
try {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-NoProfile', '-File', $PSCommandPath, '-PublicationChild', $directory)) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(25)
    while (!(Test-Path -LiteralPath (Join-Path $directory 'ready')) -and !$process.HasExited -and [DateTimeOffset]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 25
    }
    if (!(Test-Path -LiteralPath (Join-Path $directory 'ready'))) {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        throw "Owned non-UI publication child did not reach closed-stage boundary: $($stderr.GetAwaiter().GetResult())"
    }
    $process.Kill($true)
    $process.WaitForExit()
    if (Test-Path -LiteralPath (Join-Path $directory 'authoritative.json')) { throw 'Interrupted stage advertised authoritative JSON.' }
    $stage = @(Get-ChildItem -LiteralPath $directory -File -Force | Where-Object Name -Like '.stage-*')
    if ($stage.Count -ne 1 -or [IO.File]::ReadAllText($stage[0].FullName) -cne '{"complete":false,"diagnosticOnly":true}') {
        throw 'The real durable closed-stage interruption was not observed.'
    }
    $recordPath = Join-Path $directory 'receipt.json'
    Write-OpeningRecord $recordPath @{ complete = $false; diagnosticOnly = $true }
    $read = Read-OpeningRecord $recordPath
    if ($read.state -cne 'Present' -or $read.value.complete -ne $false -or !$read.value.diagnosticOnly) { throw 'Published exact-byte receipt could not be read.' }
    $refused = $false
    try { Write-OpeningRecord $recordPath @{ complete = $true } } catch { $refused = $true }
    if (!$refused -or (Read-OpeningRecord $recordPath).sha256 -cne $read.sha256) { throw 'An authoritative receipt was overwritten.' }
    $invalidPath = Join-Path $directory 'invalid.json'
    [IO.File]::WriteAllText($invalidPath, '{')
    if ((Read-OpeningRecord $invalidPath).state -cne 'UnknownFaulted') { throw 'Malformed JSON was not an explicit read fault.' }
    [IO.File]::WriteAllBytes($invalidPath, [byte[]]::new(1MB + 1))
    if ((Read-OpeningRecord $invalidPath).state -cne 'UnknownFaulted') { throw 'Oversized evidence was truncated or accepted.' }
    if ((Read-OpeningRecord (Join-Path $directory 'absent.json')).state -cne 'UnknownMissing') { throw 'Missing evidence was not unknown.' }
    Write-Host 'PASS: real owned non-UI interruption after durable flush/close cannot publish; no-overwrite preserves exact authoritative bytes.'
} finally {
    if ($process) { if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }; $process.Dispose() }
    Remove-Item -LiteralPath $directory -Recurse -Force
}
