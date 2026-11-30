param([string]$ExecutedMarkerLog)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\NativeFailureProbe.ps1"
$directory = Join-Path $root ".ci-results\native-probe-contract-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $directory | Out-Null
function Refuses([scriptblock]$Action) {
    $refused = $false
    try { & $Action | Out-Null } catch { $refused = $true }
    if (!$refused) { throw 'Invalid native diagnostic evidence was accepted.' }
}
try {
    $revision = 'a' * 40
    $nonce = 'native-failure-20261129-a1'
    $source = @{ Nonce = $nonce; ExpectedRevision = $revision; ActualRevision = $revision
        WorkflowRevision = $revision; EventName = 'workflow_dispatch'; IncompatibleSelection = $false }
    Assert-NativeFailureProbeSource @source
    foreach ($change in @(
        @{ Nonce = '' }, @{ Nonce = '../../escape' }, @{ EventName = 'push' },
        @{ ExpectedRevision = 'main' }, @{ ActualRevision = ('b' * 40) },
        @{ WorkflowRevision = ('b' * 40) }, @{ IncompatibleSelection = $true }
    )) {
        $bad = $source.Clone()
        foreach ($key in $change.Keys) { $bad[$key] = $change[$key] }
        Refuses { Assert-NativeFailureProbeSource @bad }
    }
    $harness = Join-Path $directory 'harness.dll'
    $product = Join-Path $directory 'product.exe'
    [IO.File]::WriteAllBytes($harness, [byte[]](1, 2, 3))
    [IO.File]::WriteAllBytes($product, [byte[]](4, 5, 6))
    $log = Join-Path $directory 'worker.log'
    $marker = @{
        nonce = $nonce; revision = $revision; runId = '123'; runAttempt = '1'; processId = 42
        workingDirectory = $root; selector = '--ui-scale-prefix'; accepting = $false; baselineEligible = $false
        harnessSha256 = (Get-FileHash $harness).Hash; productExeSha256 = (Get-FileHash $product).Hash
    }
    $arguments = @{ Log = $log; Nonce = $nonce; ExpectedRevision = $revision; RunId = '123'; RunAttempt = '1'
        Selector = '--ui-scale-prefix'; WorkingDirectory = $root; HarnessAssembly = $harness; ProductExecutable = $product }
    function Save-Marker($Value) { "DEBUG-native-failure-probe-executed $($Value | ConvertTo-Json -Compress)" | Set-Content $log }
    Save-Marker $marker
    $null = Assert-NativeFailureProbeMarker @arguments
    [IO.File]::WriteAllBytes([IO.Path]::ChangeExtension($product, '.dll'), [byte[]](7, 8, 9))
    [IO.File]::WriteAllBytes("$directory\OrgExplorer.Workflow.dll", [byte[]](10, 11, 12))
    $chronologyMarker = $marker.Clone()
    $chronologyMarker.noteChronology = $true
    $chronologyMarker.desktopDllSha256 = (Get-FileHash ([IO.Path]::ChangeExtension($product, '.dll'))).Hash
    $chronologyMarker.workflowDllSha256 = (Get-FileHash "$directory\OrgExplorer.Workflow.dll").Hash
    Save-Marker $chronologyMarker
    $null = Assert-NativeFailureProbeMarker @arguments -Chronology
    foreach ($field in @('noteChronology', 'desktopDllSha256', 'workflowDllSha256')) {
        $bad = $chronologyMarker.Clone(); $bad.Remove($field)
        Save-Marker $bad
        Refuses { Assert-NativeFailureProbeMarker @arguments -Chronology }
    }
    $bad = $chronologyMarker.Clone(); $bad.workflowDllSha256 = '0' * 64
    Save-Marker $bad
    Refuses { Assert-NativeFailureProbeMarker @arguments -Chronology }
    foreach ($change in @(
        @{ nonce = 'different-probe' }, @{ revision = ('b' * 40) }, @{ runId = '124' },
        @{ runAttempt = '2' }, @{ selector = '--ui-scale-tail' }, @{ workingDirectory = $directory },
        @{ harnessSha256 = ('0' * 64) }, @{ productExeSha256 = ('0' * 64) },
        @{ accepting = $true }, @{ baselineEligible = $true }
    )) {
        $bad = $marker.Clone()
        foreach ($key in $change.Keys) { $bad[$key] = $change[$key] }
        Save-Marker $bad
        Refuses { Assert-NativeFailureProbeMarker @arguments }
    }
    'No executed marker' | Set-Content $log
    Refuses { Assert-NativeFailureProbeMarker @arguments }
    Save-Marker $marker
    Get-Content $log | Add-Content $log
    Refuses { Assert-NativeFailureProbeMarker @arguments }
    'DEBUG-native-failure-probe-executed {' | Set-Content $log
    Refuses { Assert-NativeFailureProbeMarker @arguments }
    $savedEnvironment = @{}
    foreach ($name in @('GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'ORG_NATIVE_NOTE_CHRONOLOGY')) {
        $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    try {
        $env:GITHUB_SHA = $revision; $env:GITHUB_RUN_ID = '123'; $env:GITHUB_RUN_ATTEMPT = '1'
        $env:ORG_NATIVE_NOTE_CHRONOLOGY = ''
        $run = 'run-' + ('a' * 32)
        New-Item -ItemType Directory -Path "$directory\$run" | Out-Null
        $report = @{ runDirectory = $run; outcome = 'failure'; failure = 'Original note predicate refused.' }
        $report | ConvertTo-Json | Set-Content "$directory\result.json"
        $originalHash = (Get-FileHash "$directory\result.json").Hash
        $marker | ConvertTo-Json | Set-Content "$directory\$run\native-failure-probe-marker.json"
        Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce
        $envelope = Get-Content "$directory\native-failure-probe-envelope.json" -Raw | ConvertFrom-Json
        if ($envelope.accepting -or $envelope.baselineEligible -or $envelope.releaseEligible -or
            !$envelope.executedMarkerVerified -or $envelope.rawWorkerOutcome -cne 'failure' -or
            $envelope.rawWorkerReportSha256 -cne $originalHash) { throw 'Diagnostic envelope rewrote or promoted the failed worker.' }
        Refuses { Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce }
        Remove-Item -LiteralPath "$directory\native-failure-probe-envelope.json","$directory\$run\native-failure-probe-marker.json"
        Refuses { Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce }
        $envelope = Get-Content "$directory\native-failure-probe-envelope.json" -Raw | ConvertFrom-Json
        if ($envelope.executedMarkerVerified -or $envelope.rawWorkerOutcome -cne 'failure' -or
            (Get-FileHash "$directory\result.json").Hash -cne $originalHash) { throw 'Missing marker lost the raw failure.' }
        $env:ORG_NATIVE_NOTE_CHRONOLOGY = '1'
        $chronologyMarker | ConvertTo-Json | Set-Content "$directory\$run\native-failure-probe-marker.json"
        $events = @(); $requests = @()
        foreach ($index in 1..21) {
            $id = [guid]::NewGuid().ToString(); $submission = [guid]::NewGuid().ToString()
            $phase = [guid]::NewGuid().ToString()
            $title = "Exact title $index"
            $titleHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($title)))
            $row = @{ Scope = 1; Id = $id; Owner = 'owner@example.com'; TitleSha256 = $titleHash
                WritingSha256 = ('C' * 64); CurrentGeneration = 3; SubmittedGeneration = 3
                SubmissionId = $submission; StoragePhaseId = $phase; CoveredSubmission = $true }
            foreach ($kind in @('edit', 'submitted', 'commit-begin', 'commit-end')) {
                $item = $row.Clone(); $item.Phase = $kind; $events += $item
            }
            $requests += @{ scope = 1; id = $id; ownerEmail = 'owner@example.com'; title = $title; requestSha256 = ('C' * 64) }
        }
        $snapshot = @{ protocol = 1; nonce = $nonce; revision = $revision; runId = '123'; runAttempt = '1'
            processId = 42; workingDirectory = $root; timestampFrequency = [Diagnostics.Stopwatch]::Frequency
            snapshotTimestamp = [Diagnostics.Stopwatch]::GetTimestamp(); capacity = 4096; events = $events
            desktopDllSha256 = $chronologyMarker.desktopDllSha256; workflowDllSha256 = $chronologyMarker.workflowDllSha256
            actorExeSha256 = $marker.productExeSha256; complete = $true; overflow = 0; bindingFailures = 0
            accepting = $false; baselineEligible = $false; releaseEligible = $false }
        $capture = @{ complete = $true; processId = 42; collectorHarnessDllSha256 = $marker.harnessSha256; snapshot = $snapshot
            captureTriggerStage = 'existing-StopApplication-pre-Kill'; kernelServerProcessId = 42
            captureStartedTimestamp = 1; snapshotReceivedTimestamp = $snapshot.snapshotTimestamp + 1 }
        $capturePath = "$directory\$run\native-note-chronology-42.json"
        $latencyPath = "$directory\$run\note-latency-rich-test-executable.json"
        function Check-Coverage($Value, $Inputs, [bool]$Expected) {
            Remove-Item -LiteralPath "$directory\native-failure-probe-envelope.json" -ErrorAction SilentlyContinue
            $Value | ConvertTo-Json -Depth 12 | Set-Content $capturePath
            @{ localDurability = @{ acknowledgmentReadProbes = @($Inputs) } } | ConvertTo-Json -Depth 8 | Set-Content $latencyPath
            Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce
            $result = Get-Content "$directory\native-failure-probe-envelope.json" -Raw | ConvertFrom-Json
            if ($result.noteChronologyNoteCoverageComplete -ne $Expected -or $result.rawWorkerOutcome -cne 'failure' -or
                (Get-FileHash "$directory\result.json").Hash -cne $originalHash) { throw 'Chronology inferred unmatched coverage or changed the original failure.' }
        }
        Check-Coverage $capture $requests $true
        foreach ($field in @('Scope', 'Owner', 'TitleSha256', 'WritingSha256', 'SubmittedGeneration', 'SubmissionId')) {
            $changed = $capture | ConvertTo-Json -Depth 12 | ConvertFrom-Json
            $changed.snapshot.events[3].$field = $(if ($field -in @('Scope', 'SubmittedGeneration')) { 0 } else { 'mismatch' })
            Check-Coverage $changed $requests $false
        }
        $changed = $capture | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $changed.snapshot.events = @($changed.snapshot.events | Where-Object { $_.SubmissionId -cne $events[0].SubmissionId -or $_.Phase -cne 'submitted' })
        Check-Coverage $changed $requests $false
        $changed.snapshot.events = @($changed.snapshot.events | Where-Object { $_.SubmissionId -cne $events[0].SubmissionId -or $_.Phase -cne 'commit-begin' })
        Check-Coverage $changed $requests $false
        Check-Coverage $capture @() $false
        Check-Coverage $capture @($requests[0]) $false
        Check-Coverage $capture (@($requests[0]) * 21) $false
        '{' | Set-Content $capturePath
        Remove-Item -LiteralPath "$directory\native-failure-probe-envelope.json"
        Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce
        $broken = Get-Content "$directory\native-failure-probe-envelope.json" -Raw | ConvertFrom-Json
        if ($broken.noteChronologyTransportComplete -or $broken.noteChronologyNoteCoverageComplete) { throw 'Malformed snapshot was complete.' }
        $capture | ConvertTo-Json -Depth 12 | Set-Content $capturePath
        '{' | Set-Content $latencyPath
        Remove-Item -LiteralPath "$directory\native-failure-probe-envelope.json"
        Write-NativeFailureProbeEnvelope -ResultsDirectory $directory -Worker prefix -Nonce $nonce
        $broken = Get-Content "$directory\native-failure-probe-envelope.json" -Raw | ConvertFrom-Json
        if ($broken.noteChronologyNoteCoverageComplete) { throw 'Malformed native request record was covered.' }
    } finally {
        foreach ($name in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    }

    $workflow = Get-Content "$root\.github\workflows\scale-verification.yml" -Raw
    $jobs = @{}
    foreach ($match in [regex]::Matches($workflow, '(?ms)^  ([a-z-]+):\r?\n(.*?)(?=^  [a-z-]+:|\z)')) {
        $guard = [regex]::Match($match.Groups[2].Value, '(?m)^    if: \$\{\{ (.+) \}\}')
        if ($guard.Success) { $jobs[$match.Groups[1].Value] = $guard.Groups[1].Value }
    }
    function Enabled([string]$Job, [hashtable]$Flags, [bool]$Probe) {
        $expression = $jobs[$Job]
        if (!$expression) { throw "Missing job guard: $Job" }
        $expression = $expression.Replace("github.event_name == 'workflow_dispatch'", '$true').Replace('always()', '$true')
        $expression = $expression.Replace('inputs.native_failure_probe_nonce', $(if ($Probe) { '$true' } else { '$false' }))
        foreach ($key in $Flags.Keys) {
            $expression = $expression.Replace("inputs.$key", $(if ($Flags[$key]) { '$true' } else { '$false' }))
        }
        $expression = $expression.Replace('&&', '-and').Replace('||', '-or').Replace('!', '-not ')
        return [bool](& ([scriptblock]::Create($expression)))
    }
    for ($bits = 0; $bits -lt 32; $bits++) {
        $flags = @{ cleanup_signing_probe = [bool]($bits -band 1); prefix_only_diagnostic = [bool]($bits -band 2)
            non_ui_cohort_pilot = [bool]($bits -band 4); rich_cohort_pilot = [bool]($bits -band 8)
            extended_observation = [bool]($bits -band 16) }
        $ordinary = !$flags.cleanup_signing_probe -and !$flags.prefix_only_diagnostic -and
            !$flags.non_ui_cohort_pilot -and !$flags.rich_cohort_pilot
        $expected = @{
            'cleanup-signing-probe' = $flags.cleanup_signing_probe
            'non-ui-cohort-pilot' = !$flags.cleanup_signing_probe -and !$flags.prefix_only_diagnostic -and
                ($flags.non_ui_cohort_pilot -or $flags.rich_cohort_pilot)
            'non-ui-performance' = $ordinary
            'ui-scale-prefix' = !$flags.cleanup_signing_probe -and
                ($flags.prefix_only_diagnostic -or (!$flags.non_ui_cohort_pilot -and !$flags.rich_cohort_pilot))
            'ui-scale-tail' = $ordinary
            'ui-scale' = $ordinary
        }
        foreach ($job in $expected.Keys) {
            if ((Enabled $job $flags $false) -ne $expected[$job]) { throw "Empty-nonce job selection changed: $job/$bits" }
        }
    }
    $flags = @{ cleanup_signing_probe = $false; prefix_only_diagnostic = $false; non_ui_cohort_pilot = $false
        rich_cohort_pilot = $false; extended_observation = $false }
    foreach ($job in @('cleanup-signing-probe', 'non-ui-cohort-pilot', 'non-ui-performance', 'ui-scale')) {
        if (Enabled $job $flags $true) { throw "Diagnostic selection acquired unrelated/accepting job: $job" }
    }
    if (!(Enabled 'ui-scale-prefix' $flags $true) -or !(Enabled 'ui-scale-tail' $flags $true) -or
        $workflow -cnotmatch '(?m)^    needs: ui-scale-prefix\r?$') { throw 'Diagnostic selection lost strict prefix-to-tail dependency.' }
    if ($ExecutedMarkerLog) {
        $live = (Get-Content $ExecutedMarkerLog | Where-Object { $_.StartsWith('DEBUG-native-failure-probe-executed ') })
        $liveMarker = $live.Substring('DEBUG-native-failure-probe-executed '.Length) | ConvertFrom-Json
        $liveArguments = @{
            Log = $ExecutedMarkerLog; Nonce = $nonce; ExpectedRevision = (& git -C $root rev-parse HEAD).Trim()
            RunId = '123'; RunAttempt = '1'; Selector = '--diagnose-import-apply-feedback'; WorkingDirectory = $root
            HarnessAssembly = "$root\tests\OrgExplorer.Desktop.Smoke\bin\Release\net10.0-windows\OrgExplorer.Desktop.Smoke.dll"
            ProductExecutable = "$root\src\OrgExplorer.Desktop\bin\Release\net10.0-windows\OrgExplorer.Desktop.exe"
        }
        $null = Assert-NativeFailureProbeMarker @liveArguments
        $liveArguments.Nonce = 'mismatched-live-probe'
        Refuses { Assert-NativeFailureProbeMarker @liveArguments }
    }
    Write-Host 'PASS: nonce/source/actual-binary/cwd markers reject missing, duplicate and mismatched evidence; all32 empty-nonce selection combinations unchanged; diagnostic jobs remain nonaccepting.'
} finally { Remove-Item -LiteralPath $directory -Recurse -Force }
