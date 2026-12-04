param([switch]$ImportObservationOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$flow = Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\ScaleFlow.cs" -Raw
$importStart = $flow.IndexOf('var import = Path.Combine(fixture.Root, "refresh.json");', [StringComparison]::Ordinal)
$refreshStart = $flow.IndexOf('ScaleFixture.Measure("UI-validated-refresh"', $importStart, [StringComparison]::Ordinal)
$baseline = $flow.IndexOf('RequireUnappliedReviewedImport(fixture.Workspace, expected);', $importStart, [StringComparison]::Ordinal)
$refreshEnd = $flow.IndexOf('ScaleFixture.Measure("UI-external-delivery"', $refreshStart, [StringComparison]::Ordinal)
if ($importStart -lt 0 -or $refreshStart -le $importStart -or $refreshEnd -le $refreshStart -or
    $baseline -lt $importStart -or $baseline -ge $refreshStart) {
    throw 'The rich reviewed-Import baseline must be prepared before either user-operation measurement starts.'
}
$refresh = $flow.Substring($refreshStart, $refreshEnd - $refreshStart)
if ($refresh.Contains('RequireUnappliedReviewedImport') -or !$refresh.Contains('ReviewedImportApplied')) {
    throw 'Timed Import must retain its fresh committed-state observation, not its harness-only unapplied baseline.'
}
Write-Host 'PASS: actual rich Import call-site prepares its baseline before refresh/apply clocks and retains fresh committed-state observation.'
$capture = [regex]::Match($refresh,
    '(?s)applicationControls = ControlObservation\.Capture\(window,.*?return new\(applicationControls\["ApplyImport"\]\.Cached\.IsEnabled,\s*applicationControls\["PreviewImport"\]\.Cached\.IsEnabled\);').Value
$completion = [regex]::Match($refresh,
    'ReviewedImportApplied\((?<activity>\(\) => [^\r\n]+),\s*\(\) => Status\(window\), (?<path>\(\) => [^\r\n]+),\s*fixture\.Workspace, expected\)')
$program = Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\Program.cs" -Raw
$activity = [regex]::Match($program,
    'private static string Activity\(AutomationElement window\) => [^\r\n]+;').Value
if (!$capture -or !$completion.Success -or !$activity) {
    throw 'The actual native reviewed-Import read adapter could not be exercised.'
}
$typeName = 'ReviewedImportReadAdapter_' + [guid]::NewGuid().ToString('N')
$nativeAdapter = Add-Type -PassThru -TypeDefinition @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
public static class $typeName {
    private sealed class Info {
        internal bool IsEnabled;
        internal string ItemStatus = "Ready";
        internal string Name = "";
    }
    private sealed class Element { internal Info Cached = new(); }
    private sealed class AutomationElement {
        internal Info Current = new();
        internal bool PathEnabled = true;
    }
    private static class ControlReadiness {
        internal sealed record ImportApplication(bool ApplyEnabled, bool PreviewEnabled);
    }
    private sealed class ControlObservation {
        internal static int Captures;
        private readonly Dictionary<string, Element> elements;
        private ControlObservation(Dictionary<string, Element> elements) => this.elements = elements;
        internal Element this[string id] => elements[id];
        internal static ControlObservation Capture(AutomationElement window, params string[] ids) {
            Captures++;
            var available = new Dictionary<string, Element> {
                ["ApplyImport"] = new() { Cached = new() { IsEnabled = false } },
                ["PreviewImport"] = new() { Cached = new() { IsEnabled = true } },
                ["ImportPath"] = new() { Cached = new() { IsEnabled = window.PathEnabled } }
            };
            foreach (var id in ids)
                if (!available.ContainsKey(id))
                    throw new InvalidOperationException("The read adapter requested an unavailable collapsed child: " + id);
            return new(available.Where(pair => ids.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value));
        }
    }
    $activity
    public static void Verify() {
        var window = new AutomationElement();
        ControlObservation? applicationControls = null;
        ControlReadiness.ImportApplication Observe() {
            $capture
        }
        bool Ready() {
            var controls = applicationControls ?? throw new InvalidOperationException("Missing current observation.");
            Func<string> readActivity = $($completion.Groups['activity'].Value);
            Func<bool> readPath = $($completion.Groups['path'].Value);
            return readActivity() == "Ready" && readPath();
        }
        var first = Observe();
        if (first.ApplyEnabled || !first.PreviewEnabled || !Ready())
            throw new InvalidOperationException("Ready root activity and complete three-control state were not retained.");
        window.Current.ItemStatus = "Applying";
        Observe();
        if (Ready()) throw new InvalidOperationException("Non-Ready window activity was accepted.");
        window.Current.ItemStatus = "Ready";
        window.PathEnabled = false;
        Observe();
        if (Ready()) throw new InvalidOperationException("A disabled Import path was accepted.");
        window.PathEnabled = true;
        Observe();
        if (!Ready() || ControlObservation.Captures != 4)
            throw new InvalidOperationException("The next read did not capture fresh controls and root activity.");
    }
}
"@
$nativeType = $nativeAdapter | Where-Object FullName -CEQ $typeName
if ($nativeType -isnot [type]) { throw 'Actual native adapter compilation did not produce its expected type.' }
$nativeType::Verify()
Write-Host 'PASS: actual native Import read adapter uses fresh Apply/Preview/path and window activity with the collapsed child unavailable; controlled provider, not native UIA availability evidence.'
if ($ImportObservationOnly) { return }
$results = Join-Path $root ".ci-results\ui-scale-contract-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $results | Out-Null
function Invoke-RunnerProbe([string[]] $Arguments, [string] $Log) {
    $quoted = @('-NoProfile', '-File', "$root\eng\Run-UiScale.ps1", '-Worker', 'prefix') + $Arguments |
        ForEach-Object { '"' + $_.Replace('"', '\"') + '"' }
    $process = Start-Process pwsh -ArgumentList $quoted -PassThru -NoNewWindow -RedirectStandardOutput $Log -RedirectStandardError "$Log-errors"
    try {
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw 'UI-scale rejection probe did not terminate within its non-UI test deadline.'
        }
        return $process.ExitCode
    } finally { $process.Dispose() }
}
try {
    $notes = Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\LocalSqliteWorkspace.cs" -Raw
    $journeySignature = [regex]::Match($notes, 'RunLocalNoteAutosaveJourney\(\s*AutomationElement window')
    $journeyStart = if ($journeySignature.Success) { $journeySignature.Index } else { -1 }
    if ($journeyStart -lt 0) { throw 'The actual note journey could not be inspected.' }
    $journeyEnd = $notes.IndexOf('private static int ObserveNoteLatency(', $journeyStart, [StringComparison]::Ordinal)
    if ($journeyEnd -le $journeyStart) { throw 'The actual note journey boundaries could not be inspected.' }
    $notes = $notes.Substring($journeyStart, $journeyEnd - $journeyStart)
    $percentile = [regex]::Match($notes, '(?m)^\s*(?<body>double P95\(List<double> values\) => .+;)').Groups['body'].Value
    $condition = [regex]::Match($notes,
        '(?m)^\s*if \((?<body>P95\(.+)\)\r?\n\s*throw new InvalidOperationException\(\$"Hosted ordinary note').Groups['body'].Value
    $goal = [regex]::Match($notes,
        '(?m)^\s*(?<body>const int durabilityGoalMs = \d+;)').Groups['body'].Value
    $ceiling = [regex]::Match($notes,
        '(?m)^\s*(?<body>var durabilityCeilingMs = richFixture is null \? durabilityGoalMs : \d+;)').Groups['body'].Value
    $report = [regex]::Match($notes,
        '(?ms)^\s*Console\.WriteLine\((?<body>\$"PASS: hosted SQLite note durability.+?)\);\r?$').Groups['body'].Value
    if (!$percentile -or !$condition -or !$goal -or !$ceiling -or !$report) { throw 'The actual note-latency verdict/report could not be inspected.' }
    $typeName = 'NoteLatencyPolicy_' + [guid]::NewGuid().ToString('N')
    $policy = Add-Type -PassThru -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Linq;
public static class $typeName {
    public static bool Reject(double editor, double person, double commit, bool duringTyping, bool rich) =>
        RejectSeries(editor, person, new[] { commit }, duringTyping, rich);
    public static bool RejectSeries(double editor, double person, double[] commits, bool duringTyping, bool rich) {
        var richFixture = rich ? new object() : null;
        var editors = new List<double> { editor };
        var navigation = new List<double> { person };
        var durability = new List<double>(commits);
        var committedDuringTyping = new[] { duringTyping };
        $goal
        $ceiling
        $percentile
        return $condition;
    }
    public static string Report(double commit, bool rich) {
        var richFixture = rich ? new object() : null;
        var durability = new List<double> { commit };
        var editors = new List<double> { 1 };
        var navigation = new List<double> { 1 };
        $goal
        $ceiling
        $percentile
        return $report;
    }
}
"@
    if ($policy::Reject(102.4401, 120.0399, 228.7048, $true, $false) -or
        $policy::Reject(3000, 3000, 1000, $true, $false) -or
        !$policy::Reject(1, 1, 1000.1, $true, $false) -or
        !$policy::Reject(1, 1, 228.7048, $false, $false)) {
        throw 'Editor/navigation timings must be informational; one-second durability and during-typing commits must still fail closed.'
    }
    foreach ($case in @(
        @{ p95 = 1034.3852; rejected = $false },
        @{ p95 = 1499.9999; rejected = $false },
        @{ p95 = 1500.0; rejected = $false },
        @{ p95 = 1500.0001; rejected = $true }
    )) {
        # Rank 20/21 is the proposed p95; a single larger last sample is not another gate.
        $samples = [double[]](@(1) * 19 + @($case.p95, ($case.p95 + 20)))
        if ($policy::RejectSeries(3000, 3000, $samples, $true, $true) -ne $case.rejected) {
            throw "Actual rich note p95 verdict disagrees at $($case.p95) ms."
        }
        if (!$policy::RejectSeries(1, 1, $samples, $true, $false) -or
            !$policy::RejectSeries(1, 1, $samples, $false, $true)) {
            throw 'The temporary rich ceiling must not relax small-fixture durability or any during-typing requirement.'
        }
    }
    $overGoal = $policy::Report(1034.3852, $true)
    if (!$overGoal.Contains('goal=1000 ms (NOT met)') -or
        !$overGoal.Contains('acceptance ceiling=1500 ms (approved, enforced)') -or
        !$policy::Report(1000, $true).Contains('goal=1000 ms (met)') -or
        !$policy::Report(1000, $false).Contains('acceptance ceiling=1000 ms (enforced)')) {
        throw 'Actual note reporting must distinguish the1000ms goal from approved rich1500ms enforcement.'
    }
    Write-Host 'PASS: actual note verdict preserves informational editor/navigation and typing; small fixtures enforce1000ms, rich nearest-rank p95 accepts through approved1500ms only.'
    $probe = Join-Path $results 'revision-probe'
    New-Item -ItemType Directory $probe | Out-Null
    '{"outcome":"success","revision":"stale"}' | Set-Content (Join-Path $probe 'result.json')
    $exitCode = Invoke-RunnerProbe @('-ExpectedRevision', ('0' * 40), '-ResultsDirectory', $probe) (Join-Path $results 'revision.log')
    if ($exitCode -eq 0) { throw 'A different candidate revision passed UI-scale verification.' }
    $status = Get-Content (Join-Path $probe 'result.json') -Raw | ConvertFrom-Json
    if ($status.outcome -ne 'failure' -or $status.revision -notmatch '^[0-9a-f]{40}$' -or
        $status.expectedRevision -ne ('0' * 40) -or $status.steps.Count -ne 0 -or $status.suite -ne 'ui-scale' -or
        @($status.requiredScenarios).Count -ne 1 -or $status.worker -cne 'prefix' -or
        $status.policyVersion -cne ((git show HEAD:eng/timing-policy.json | ConvertFrom-Json).version) -or $status.ceilingSeconds -ne 900 -or
        $status.observationSeconds -ne 900 -or $status.diagnosticOnly) {
        throw 'Candidate mismatch was not reported as a fresh named UI-scale failure before execution.'
    }
    Write-Host 'PASS: UI-scale candidate mismatch replaces stale success before any build or desktop execution.'
    $started = $env:SCALE_STARTED_AT
    try {
        $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddMinutes(-16).ToString('O')
        $expired = Join-Path $results 'expired-probe'
        $exitCode = Invoke-RunnerProbe @('-ResultsDirectory', $expired) (Join-Path $results 'expired.log')
        if ($exitCode -eq 0) { throw 'Exhausted setup budget passed UI-scale verification.' }
        $status = Get-Content (Join-Path $expired 'result.json') -Raw | ConvertFrom-Json
        if ($status.outcome -ne 'timed_out' -or $status.steps.Count -ne 0 -or $status.executionSeconds -le 900) {
            throw 'UI-scale setup did not consume the shared bounded execution budget.'
        }
    } finally { $env:SCALE_STARTED_AT = $started }
    Write-Host 'PASS: exhausted UI-scale setup budget fails before any build or desktop execution.'
    $workflow = Get-Content "$root\.github\workflows\scale-verification.yml" -Raw
    if ($workflow -match '(?m)^\s*concurrency:') {
        throw 'Independent scale verification runs must not serialize or cancel one another on the same ref.'
    }
    if ($workflow -match '(?m)^  (non-ui-performance|ui-scale|ui-scale-tail|ui-scale-union):') {
        throw 'scale-verification.yml must retain only specialized single-worker probes (cleanup-signing-probe, prefix-only/extended prefix); full two-worker tail/union orchestration lives exclusively in rich-cohort-sample.yml via main-validation.yml.'
    }
    $probeGuard = [regex]::Match($workflow, '(?ms)^  probe-guard:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    if (!$probeGuard -or !$probeGuard.Contains('!inputs.cleanup_signing_probe && !inputs.prefix_only_diagnostic && !inputs.extended_observation') -or
        !$probeGuard.Contains('main-validation.yml')) {
        throw 'scale-verification.yml must fail closed via probe-guard when all specialized probe flags are false, directing callers to main-validation.yml.'
    }
    $prefixJob = [regex]::Match($workflow, '(?ms)^  ui-scale-prefix:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    foreach ($required in @('runs-on: windows-latest', 'timeout-minutes: 30', 'SCALE_STARTED_AT=',
        'TESTED_REVISION=', 'CANDIDATE_REVISION', 'if-no-files-found: error', 'diagnostic-ui-scale-prefix-',
        'inputs.prefix_only_diagnostic || inputs.extended_observation', 'Run-UiScale.ps1 -ExpectedRevision $env:TESTED_REVISION')) {
        if (!$prefixJob.Contains($required)) { throw "ui-scale-prefix is missing $required" }
    }
    if ($prefixJob -match '(?m)^\s+strategy:' -or $prefixJob -match '(?m)^\s+needs:' -or
        $prefixJob -notmatch 'if:\s*\$\{\{\s*always\(\)\s*\}\}' -or
        $prefixJob -notmatch 'ref: \$\{\{ inputs.revision \|\| github.sha \}\}') {
        throw 'Separate diagnostic prefix probe must run independently at the explicit candidate with failure artifacts.'
    }
    $richSample = Get-Content "$root\.github\workflows\rich-cohort-sample.yml" -Raw
    if ($richSample -match '(?m)^\s*concurrency:') {
        throw 'Reusable rich-cohort-sample.yml must not declare workflow-level concurrency that cancels sibling samples.'
    }
    foreach ($workerSpec in @(
        @{ job = 'non-ui'; timeout = 'timeout-minutes: 13'; workerArg = '-Worker non-ui-performance' },
        @{ job = 'prefix'; timeout = 'timeout-minutes: 30'; workerArg = '-Worker prefix' },
        @{ job = 'tail'; timeout = 'timeout-minutes: 13'; workerArg = '-Worker tail -PrefixResultsDirectory .ci-results\prefix' }
    )) {
        $jobBody = [regex]::Match($richSample, "(?ms)^  $([regex]::Escape($workerSpec.job)):\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
        if (!$jobBody) { throw "Unified rich-cohort-sample.yml is missing authoritative worker job '$($workerSpec.job)'." }
        foreach ($required in @('runs-on: windows-latest', $workerSpec.timeout, 'SCALE_STARTED_AT=',
            'ref: ${{ inputs.revision }}', $workerSpec.workerArg, 'if-no-files-found: error')) {
            if (!$jobBody.Contains($required)) {
                throw "Authoritative rich-cohort-sample.yml worker '$($workerSpec.job)' is missing $required"
            }
        }
        $clockIdx = $jobBody.IndexOf('SCALE_STARTED_AT=', [StringComparison]::Ordinal)
        $checkoutIdx = $jobBody.IndexOf('actions/checkout@v4', [StringComparison]::Ordinal)
        if ($clockIdx -lt 0 -or $checkoutIdx -lt 0 -or $clockIdx -ge $checkoutIdx) {
            throw "Authoritative rich-cohort-sample.yml worker '$($workerSpec.job)' must start SCALE_STARTED_AT before checkout/setup."
        }
        if ($jobBody -notmatch '(?ms)uses:\s*actions/upload-artifact@v4\s+if:\s*\$\{\{\s*always\(\)\s*\}\}') {
            throw "Authoritative rich-cohort-sample.yml worker '$($workerSpec.job)' must retain failure artifact upload under always()."
        }
    }
    $tail = [regex]::Match($richSample, '(?ms)^  tail:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    if (!$tail.Contains('needs: prefix') -or !$tail.Contains('actions/download-artifact@v4')) {
        throw 'The isolated cohort tail in rich-cohort-sample.yml must resume only its current prefix artifact, not rebuild an equivalent seed.'
    }
    $union = [regex]::Match($richSample, '(?ms)^  union:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    foreach ($required in @(
        'needs: [non-ui, prefix, tail]', 'runs-on: windows-latest', 'timeout-minutes: 13',
        'ref: ${{ inputs.revision }}', 'NON_UI_OUTCOME: ${{ needs.non-ui.result }}',
        'PREFIX_OUTCOME: ${{ needs.prefix.result }}', 'TAIL_OUTCOME: ${{ needs.tail.result }}',
        'Assert-UiScaleUnion.ps1', '-RequiredJobOutcomes @($env:NON_UI_OUTCOME, $env:PREFIX_OUTCOME, $env:TAIL_OUTCOME)',
        'if-no-files-found: error'
    )) {
        if (!$union.Contains($required)) { throw "Unified rich-cohort-sample.yml scale union is missing $required" }
    }
    if ($union -notmatch '(?ms)uses:\s*actions/upload-artifact@v4\s+if:\s*\$\{\{\s*always\(\)\s*\}\}') {
        throw 'Unified rich-cohort-sample.yml scale union must retain failure artifact upload under always().'
    }
    $runner = Get-Content "$root\eng\Run-UiScale.ps1" -Raw
    $tokens = $null
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile("$root\eng\Run-UiScale.ps1", [ref]$tokens, [ref]$parseErrors)
    $selection = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$displayCommand'
    }, $true)
    if (!$selection -or $parseErrors.Count) { throw 'UI-scale display selection could not be inspected.' }
    $selectDisplay = [scriptblock]::Create($selection.Extent.Text + '; $displayCommand')
    $previousDisplayEnvironment = @($env:GITHUB_ACTIONS, $env:RUNNER_ENVIRONMENT, $env:RUNNER_OS)
    try {
        foreach ($case in @(
            @('true', 'github-hosted', 'Windows', '--prepare-high-resolution'),
            @('true', 'self-hosted', 'Windows', '--verify-high-resolution'),
            @('true', 'github-hosted', 'Linux', '--verify-high-resolution'),
            @('', '', '', '--verify-high-resolution')
        )) {
            $env:GITHUB_ACTIONS, $env:RUNNER_ENVIRONMENT, $env:RUNNER_OS = $case[0..2]
            if ((& $selectDisplay) -cne $case[3]) {
                throw "UI-scale display selection must prepare only disposable hosted Windows; actual environment: $($case[0..2] -join ', ')."
            }
        }
    } finally { $env:GITHUB_ACTIONS, $env:RUNNER_ENVIRONMENT, $env:RUNNER_OS = $previousDisplayEnvironment }
    Write-Host 'PASS: actual UI-scale selection prepares only GitHub-hosted Windows and verifies other authorized desktops read-only.'
    foreach ($required in @('Assert-DesktopResults', 'Get-UiScalePlan', '"--ui-scale-$Worker"', 'Invoke-ScaleSuite',
        'Assert-UiScalePhases', 'Get-UiScaleWorkerResult', 'UI_SCALE_HANDOFF_DIRECTORY')) {
        if (!$runner.Contains($required)) { throw "UI-scale entry point is missing $required" }
    }
    $shared = Get-Content "$root\eng\ScaleRunner.ps1" -Raw
    if (!$shared.Contains('$process.Kill($true)')) { throw 'Shared scale execution lost owned process-tree termination.' }
    if (!$shared.Contains('$ceilingSeconds = 660') -or !$shared.Contains("'diagnostic_complete'") -or
        !$workflow.Contains('diagnostic-ui-scale-prefix-') -or
        !$runner.Contains('[switch] $ExtendedObservation')) {
        throw 'Extended observation must stay explicit, non-verifying and separate from the unchanged pass/fail budget.'
    }
    $ciRunner = Get-Content "$root\eng\Run-CiLane.ps1" -Raw
    $coreContracts = Get-Content "$root\eng\CoreContracts.ps1" -Raw
    if (!$ciRunner.Contains('Invoke-CoreContracts') -or !$coreContracts.Contains("'UiScale.Tests.ps1'")) {
        throw 'Required core execution must verify the UI-scale command contract without launching UI.'
    }
    $ci = Get-Content "$root\.github\workflows\ci.yml" -Raw
    if ($ci.Contains('Run-UiScale.ps1') -or !$ci.Contains('needs: [core, filesystem, desktop, high-resolution]')) {
        throw 'UI-scale execution must reuse the manual bridge, not become a required PR smoke lane.'
    }
    . "$root\eng\DesktopResults.ps1"
    . "$root\eng\UiScaleResults.ps1"
    $plan = Get-UiScalePlan
    $originalPhases = @{
        prefix = @('UI-mutation-open', 'UI-ordinary-save-latency', 'UI-publish-before-held-export',
            'UI-close-before-held-export', 'UI-background-export-independence', 'UI-profile-mutation', 'UI-handoff-capture')
        tail = @('UI-handoff-join', 'UI-ordinary-profile-latency', 'UI-favorite-mutation', 'UI-import-file',
            'UI-import-navigation', 'UI-validated-refresh', 'UI-import-preview', 'UI-import-apply', 'UI-import-return',
            'UI-external-delivery', 'UI-close-before-reopen', 'UI-reopen', 'UI-close',
            'UI-load', 'UI-tree', 'UI-current-search', 'UI-photo-render', 'UI-history-search',
            'UI-manager-navigation', 'UI-deep-profile', 'UI-final-person', 'UI-close')
    }
    foreach ($worker in @('prefix', 'tail')) {
        if ((@($plan.phases[$worker]) -join "`n") -cne ($originalPhases[$worker] -join "`n")) {
            throw 'The declared phase union must preserve every original prefix, tail and navigation stage without replacement.'
        }
    }
    $phaseLog = Join-Path $results 'phases.log'
    foreach ($worker in @('prefix', 'tail')) {
        $phases = @($plan.phases[$worker])
        $lines = @($phases | ForEach-Object { "SCALE BEGIN $_; utc=contract"; "SCALE END $_; outcome=Passed; ms=0" })
        $lines | Set-Content $phaseLog
        Assert-UiScalePhases $phaseLog $phases
        foreach ($bad in @(
            @($lines[2..($lines.Length - 1)]),
            @($lines + $lines[0..1]),
            @($lines | ForEach-Object { $_.Replace('outcome=Passed', 'outcome=Failed') })
        )) {
            $bad | Set-Content $phaseLog
            $rejected = $false
            try { Assert-UiScalePhases $phaseLog $phases } catch { $rejected = $true }
            if (!$rejected) { throw 'Missing, duplicate or failed original UI-scale phases passed.' }
        }
    }
    $source = Get-Content "$root\tests\OrgExplorer.Desktop.Smoke\ScaleFlow.cs" -Raw
    $treeSource = $source.Substring($source.IndexOf('ScaleFixture.Measure("UI-tree"'),
        $source.IndexOf('ScaleFixture.Measure("UI-current-search"') - $source.IndexOf('ScaleFixture.Measure("UI-tree"'))
    $subtreeSource = $source.Substring($source.IndexOf('private static void AssertScaleSubtreeExpansion'),
        $source.IndexOf('private static void RunScaleMutationPrefix') - $source.IndexOf('private static void AssertScaleSubtreeExpansion'))
    if (!$source.Contains('AwaitScale(Func<bool> condition) => AwaitScale(condition, 180)') -or
        !$source.Contains('AwaitScaleTree(Func<bool> condition) => AwaitScale(condition, 360)') -or
        $treeSource -match '\bAwaitScale\b' -or $subtreeSource -match '\bAwaitScale\b') {
        throw 'Temporary360s headroom must cover tree readiness/expansion only; other rich observations retain180s.'
    }
    $prefixSource = $source.Substring($source.IndexOf('private static void RunScaleMutationPrefix'),
        $source.IndexOf('private static void RunScaleMutationTail') - $source.IndexOf('private static void RunScaleMutationPrefix'))
    $tailSource = $source.Substring($source.IndexOf('private static void RunScaleMutationTail'))
    if (!$prefixSource.Contains('RunLocalNoteAutosaveJourney') -or !$prefixSource.Contains('RunRichBackgroundExport') -or
        !$prefixSource.Contains('UiScaleHandoff.Capture') -or $tailSource.Contains('fixture.Build()') -or
        !$tailSource.Contains('UiScaleHandoff.Receive') -or !$tailSource.Contains('RunRichProfileLatency') -or
        !$tailSource.Contains('ScaleFixture.Population') -or !$tailSource.Contains('joinExistingWorkspace: true')) {
        throw 'The split lost its original combined save or complete real tail, or reseeded instead of joining.'
    }
    Write-Host 'PASS: isolated scale workers preserve strict named phase/scenario union and use the actual logical handoff outside required PR smoke.'
    & "$PSScriptRoot\UiScaleUnion.Tests.ps1" -ResultsDirectory (Join-Path $results 'union')
} finally { Remove-Item $results -Recurse -Force }
