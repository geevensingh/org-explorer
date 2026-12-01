param(
    [ValidateSet('Admit', 'Run', 'Finalize')][string]$Phase = 'Admit',
    [string]$Revision
)
$ErrorActionPreference = 'Stop'

function Assert-OpeningDiagnosticAdmission([hashtable]$Context, [switch]$Terminal) {
    $branch = 'refs/heads/geevensingh-opening-clipboard-diagnostic'
    if ($Context.enabled -cne 'true' -or $Context.event -cne 'workflow_dispatch' -or
        $Context.repository -cne 'geevensingh/org-explorer' -or $Context.eventRepository -cne $Context.repository -or
        $Context.ref -cne $branch -or
        $Context.workflowRef -cne "geevensingh/org-explorer/.github/workflows/ci.yml@$branch") {
        throw 'Opening clipboard diagnostic requires its explicit branch-only hosted dispatch.'
    }
    if ($Context.revision -cnotmatch '^[0-9a-f]{40}$' -or
        @('head', 'workflowSha', 'eventRevision', 'dispatchedSha').Where({
            $Context[$_] -cne $Context.revision
        }).Count -ne 0) { throw 'Diagnostic source, workflow and independent full revision input must agree.' }
    if ($Context.actions -cne 'true' -or $Context.runner -cne 'github-hosted' -or !$Context.windows -or
        $Context.runId -cnotmatch '^[1-9][0-9]*$' -or $Context.attempt -cne '1') {
        throw 'Only one initial-attempt hosted Windows observation is admitted.'
    }
    if ($Context.core -cne 'false' -or $Context.scale -cne 'false' -or $Context.release -cne 'false' -or
        $Context.inheritedBinding) { throw 'Conflicting options or an inherited collector binding are refused.' }
    if (!$Context.clean -or !$Context.includesBaseline -or !$Context.protectedUnchanged -or
        $Context.origin -cnotmatch '^https://github\.com/geevensingh/org-explorer(\.git)?$') {
        throw 'Diagnostic needs a clean direct checkout of the exact approved baseline plus diagnostic-only delta.'
    }
    foreach ($key in @('workingDirectory', 'workspace', 'scriptRoot')) {
        if ([string]::IsNullOrWhiteSpace($Context.sourceRoot) -or
            ![string]::Equals($Context.sourceRoot, $Context[$key], [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Diagnostic sourceRoot/working directory/workspace/script checkout mismatch.'
        }
    }
    $started = [DateTimeOffset]::MinValue
    if (![DateTimeOffset]::TryParse($Context.started, [ref]$started) -or
        $started -gt [DateTimeOffset]::UtcNow -or
        (!$Terminal -and ([DateTimeOffset]::UtcNow - $started).TotalSeconds -ge 900)) {
        throw 'Original before-setup 900s clock is missing, invalid or exhausted.'
    }
}

function Invoke-OpeningGit([string[]]$Arguments) {
    $result = & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostic source inspection failed.' }
    return $result
}

function Get-OpeningDiagnosticContext([string]$ExpectedRevision) {
    $source = [IO.Path]::GetFullPath((Invoke-OpeningGit @('rev-parse', '--show-toplevel')))
    $baseline = 'f5e11b44232ba985fc2f30423741d6d3582114e2'
    $allowed = @('.github/workflows/ci.yml', 'docs/testing/desktop-harness.md',
        'eng/Invoke-OpeningClipboardDiagnostic.ps1', 'tests/OpeningClipboardDiagnostic.Tests.ps1',
        'tests/CoreCapacity.Tests.ps1', 'tests/Performance.Tests.ps1', 'tests/Release.Workflow.Tests.ps1',
        'tests/OrgExplorer.Core.Tests/OpeningClipboardDiagnosticTests.cs',
        'tests/OrgExplorer.Core.Tests/OrgExplorer.Core.Tests.csproj',
        'tests/OrgExplorer.Desktop.Smoke/ClipboardObservation.cs',
        'tests/OrgExplorer.Desktop.Smoke/OpeningClipboardDiagnostic.cs',
        'tests/OrgExplorer.Desktop.Smoke/OpeningClipboardNative.cs',
        'tests/OrgExplorer.Desktop.Smoke/OpeningDiagnosticFile.cs',
        'tests/OrgExplorer.Desktop.Smoke/WorkspaceOpening.Native.cs')
    $changed = @(Invoke-OpeningGit @('diff', '--name-only', $baseline, 'HEAD'))
    $null = & git merge-base --is-ancestor $baseline HEAD
    $includes = $LASTEXITCODE -eq 0
    $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json -AsHashtable
    return @{
        enabled = $event.inputs.opening_clipboard_diagnostic; repository = $env:GITHUB_REPOSITORY
        eventRepository = $event.repository.full_name; event = $env:GITHUB_EVENT_NAME; ref = $env:GITHUB_REF
        workflowRef = $env:GITHUB_WORKFLOW_REF; workflowSha = $env:GITHUB_WORKFLOW_SHA
        revision = $ExpectedRevision; eventRevision = $event.inputs.opening_clipboard_revision
        dispatchedSha = $env:GITHUB_SHA; head = (Invoke-OpeningGit @('rev-parse', 'HEAD'))
        runId = $env:GITHUB_RUN_ID; attempt = $env:GITHUB_RUN_ATTEMPT
        actions = $env:GITHUB_ACTIONS; runner = $env:RUNNER_ENVIRONMENT; windows = [OperatingSystem]::IsWindows()
        core = $event.inputs.core_capacity_diagnostic; scale = $event.inputs.run_scale_verification
        release = $event.inputs.run_release_verification
        sourceRoot = $source; workingDirectory = [IO.Path]::GetFullPath((Get-Location).Path)
        workspace = $env:GITHUB_WORKSPACE; scriptRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
        clean = @(Invoke-OpeningGit @('status', '--porcelain=v1', '--untracked-files=all')).Count -eq 0
        includesBaseline = $includes; protectedUnchanged = @($changed | Where-Object { $_ -cnotin $allowed }).Count -eq 0
        origin = (Invoke-OpeningGit @('remote', 'get-url', 'origin')); started = $env:LANE_STARTED_AT
        inheritedBinding = ![string]::IsNullOrEmpty($env:ORG_EXPLORER_OPENING_CLIPBOARD_BINDING)
    }
}

function Write-OpeningRecord([string]$Path, [hashtable]$Record) {
    if (!('OrgExplorer.Desktop.Smoke.OpeningDiagnosticFile' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot '..\tests\OrgExplorer.Desktop.Smoke\OpeningDiagnosticFile.cs')
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Record | ConvertTo-Json -Depth 20 -Compress))
    [OrgExplorer.Desktop.Smoke.OpeningDiagnosticFile]::Publish($Path, $bytes)
}

function Read-OpeningRecord([string]$Path) {
    try {
        if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return @{ state = 'UnknownMissing'; value = $null } }
        if ((Get-Item -LiteralPath $Path).Length -gt 1MB) { throw [IO.InvalidDataException]::new('Oversized diagnostic record.') }
        $bytes = [IO.File]::ReadAllBytes($Path)
        if ($bytes.Length -gt 1MB) { throw [IO.InvalidDataException]::new('Diagnostic record grew past its bound.') }
        $value = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable -DateKind String
        return @{ state = 'Present'; value = $value; sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) }
    } catch { return @{ state = 'UnknownFaulted'; value = $null; errorType = $_.Exception.GetType().FullName; hResult = $_.Exception.HResult } }
}

function Test-OpeningBinding($Actual, $Expected) {
    if ($Actual -isnot [hashtable]) { return $false }
    foreach ($key in $Expected.Keys) { if ($Actual[$key] -cne $Expected[$key]) { return $false } }
    return $true
}

function Test-OpeningStamp($Stamp) {
    $utc = [DateTimeOffset]::MinValue
    return ($Stamp -is [hashtable] -and $Stamp.ticks -gt 0 -and $Stamp.thread -gt 0 -and
        $Stamp.apartment -ceq 'STA' -and [DateTimeOffset]::TryParse($Stamp.utc, [ref]$utc) -and
        $utc -gt [DateTimeOffset]::MinValue -and $utc -le [DateTimeOffset]::UtcNow)
}

function Get-OpeningCollectionVerdict($Native, $Binding) {
    if ($Native.state -cne 'Present') { return 'UnknownMissingOrFaulted' }
    $record = $Native.value
    if ($record -isnot [hashtable] -or $record.evidence -isnot [hashtable]) { return 'Incomplete' }
    $e = $record.evidence
    if ($record.schemaVersion -ne 1 -or $record.fixtureCase -cne 'opening-native/read' -or
        !(Test-OpeningBinding $record.binding $Binding) -or
        $e.schemaVersion -ne 1 -or $e.diagnosticOnly -ne $true -or $e.complete -ne $false -or
        $e.harnessPid -le 0 -or $e.fixturePid -le 0 -or $e.harnessPid -eq $e.fixturePid -or
        $e.deadlineSeconds -ne 20 -or $e.frequency -le 0 -or $e.lostOrRacy -ne $false -or
        $e.collectorFailure -or $e.readsStarted -ne $e.readsCompleted -or
        $e.binaryIdentity.error -or $e.binaryIdentity.value.productSha256 -cnotmatch '^[A-F0-9]{64}$' -or
        $e.binaryIdentity.value.harnessSha256 -cnotmatch '^[A-F0-9]{64}$' -or
        [string]::IsNullOrWhiteSpace($e.binaryIdentity.value.runtime) -or
        !(Test-OpeningStamp $e.binaryIdentity.start) -or !(Test-OpeningStamp $e.binaryIdentity.end) -or
        $e.binaryIdentity.end.ticks -lt $e.binaryIdentity.start.ticks -or
        $e.rawNativeError -cnotmatch '^Unavailable/translated:' -or
        $e.readsStarted -ne ($e.returned + $e.busy + $e.unexpected)) { return 'Incomplete' }
    foreach ($read in @($e.first, $e.last)) {
        if (!(Test-OpeningStamp $read.start) -or !(Test-OpeningStamp $read.end) -or
            $read.start.thread -ne $read.end.thread -or $read.end.ticks -lt $read.start.ticks) { return 'Incomplete' }
    }
    if ($e.first.ordinal -ne 1 -or $e.last.ordinal -ne $e.readsStarted) { return 'Incomplete' }
    if ($e.observation -ceq 'NoFaultObserved' -and $e.functionalReadOutcome -ceq 'AcceptedRead' -and
        $e.readsStarted -gt 0 -and $e.unexpected -eq 0 -and !$e.fault -and !$e.owner -and !$e.harness -and !$e.fixture) {
        return 'NoFaultObserved'
    }
    $hResult = 0
    if ($e.observation -cne 'FaultObserved' -or $e.boundary -cne 'BeforeCleanup' -or
        $e.requiredFieldsAvailable -ne $true -or $e.unexpected -ne 1 -or !$e.fault.error.type -or
        ![int]::TryParse([string]$e.fault.error.hResult, [ref]$hResult) -or
        $e.fault.ordinal -ne $e.readsStarted -or $e.fault.outcome -cne 'Unexpected' -or
        !(Test-OpeningStamp $e.fault.start) -or !(Test-OpeningStamp $e.fault.end) -or
        $e.fault.start.thread -ne $e.fault.end.thread -or
        $e.fault.end.ticks -lt $e.fault.start.ticks) { return 'Incomplete' }
    $previous = $e.fault.end.ticks
    foreach ($name in @('owner', 'harness', 'fixture', 'binaryIdentity')) {
        $query = $e[$name]
        if (!$query -or $query.error -or !$query.value -or
            !(Test-OpeningStamp $query.start) -or !(Test-OpeningStamp $query.end) -or
            $query.start.thread -ne $e.fault.start.thread -or $query.end.thread -ne $e.fault.start.thread -or
            $query.start.ticks -lt $previous -or $query.end.ticks -lt $query.start.ticks) { return 'Incomplete' }
        $previous = $query.end.ticks
    }
    if ($e.harness.value.pid -ne $e.harnessPid -or $e.fixture.value.pid -ne $e.fixturePid -or
        !$e.harness.value.createdAt -or !$e.fixture.value.createdAt -or
        !$e.harness.value.ContainsKey('hasExited') -or !$e.fixture.value.ContainsKey('hasExited') -or
        $e.harness.value.hasExited -isnot [bool] -or $e.fixture.value.hasExited -isnot [bool] -or
        $e.owner.value.hwnd -eq 0 -or $e.owner.value.pid -le 0 -or $null -ne $e.owner.value.win32Error) { return 'Incomplete' }
    $identity = if ($e.owner.value.pid -eq $e.harnessPid) { 'OwnedHarness' } `
        elseif ($e.owner.value.pid -eq $e.fixturePid) { 'OwnedFixture' } else { 'Other' }
    if ($e.owner.value.identity -cne $identity) { return 'Incomplete' }
    if ($e.fault.error.type -ceq 'System.Windows.Automation.ElementNotAvailableException') { return 'TargetFaultObservedNonAtomic' }
    return 'DifferentUnexpectedFaultObservedNonAtomic'
}

function Test-OpeningOriginalResults($Execution, $Scenarios, $Binding) {
    if ($Execution.state -cne 'Present' -or $Scenarios.state -cne 'Present') { return $false }
    $e = $Execution.value
    if ($e.revision -cne $Binding.revision -or $e.runId -cne $Binding.runId -or
        $e.runAttempt -cne $Binding.runAttempt -or $e.lane -cne 'desktop' -or $e.partition -cne 'workspace' -or
        $e.complete -ne $true -or $e.ceilingSeconds -ne 900 -or $e.configurationErrors.Count -ne 0) { return $false }
    $primary = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows',
        'profile-note-refresh', 'update-yield', 'release-isolation')
    $companions = @('Update.Trust.Tests.ps1', 'ApplicationIcon.Tests.ps1', 'product-output-isolation')
    $scenarios = @($Scenarios.value.scenarios)
    foreach ($pair in @(@{ actual = @($e.steps); expected = $primary },
        @{ actual = @($e.companionSteps); expected = $companions },
        @{ actual = $scenarios; expected = @('archival-navigation', 'compatibility-settings', 'update-settings', 'external-refresh') })) {
        if ($pair.actual.Count -ne $pair.expected.Count -or
            ($pair.actual.name -join '|') -cne ($pair.expected -join '|') -or
            @($pair.actual | Where-Object status -CNE 'Passed').Count) { return $false }
    }
    return $true
}

if ($MyInvocation.InvocationName -eq '.') { return }
$context = Get-OpeningDiagnosticContext $Revision
Assert-OpeningDiagnosticAdmission $context -Terminal:($Phase -ceq 'Finalize')
$binding = @{
    revision = $Revision; baseline = 'f5e11b44232ba985fc2f30423741d6d3582114e2'
    runId = $context.runId; runAttempt = $context.attempt; workflowRef = $context.workflowRef
    workflowSha = $context.workflowSha; sourceRoot = $context.sourceRoot
    productTree = (Invoke-OpeningGit @('rev-parse', 'HEAD:src'))
    harnessTree = (Invoke-OpeningGit @('rev-parse', 'HEAD:tests/OrgExplorer.Desktop.Smoke'))
    runnerBlob = (Invoke-OpeningGit @('rev-parse', 'HEAD:eng/Run-CiLane.ps1'))
}
$directory = Join-Path $context.sourceRoot '.ci-results\opening-clipboard-diagnostic'
$ordinary = Join-Path $context.sourceRoot '.ci-results\desktop-workspace'
$record = @{
    schemaVersion = 1; diagnosticOnly = $true; complete = $false
    binding = $binding; phase = $Phase; recordedAt = [DateTimeOffset]::UtcNow.ToString('O'); wrapperPid = $PID
    startedBeforeSetup = $context.started; ceilingSeconds = 900; watchdogMinutes = 15; readDeadlineSeconds = 20
    originalRun = @{ revision = $binding.baseline; runId = '46563691698'; runAttempt = '1'; outcome = 'Failed/incomplete' }
    interpretation = 'Nonaccepting diagnostic only. Direct source provenance is not binary equivalence or a causal repair. All overhead is charged.'
}
switch ($Phase) {
    Admit {
        if ((Test-Path -LiteralPath $directory) -or (Test-Path -LiteralPath $ordinary)) {
            throw 'Preexisting diagnostic or ordinary results are refused; no overwrite or retry.'
        }
        $null = New-Item -ItemType Directory -Path $directory
        Write-OpeningRecord (Join-Path $directory 'initial.json') $record
    }
    Run {
        $initial = Read-OpeningRecord (Join-Path $directory 'initial.json')
        if ($initial.state -cne 'Present' -or !(Test-OpeningBinding $initial.value.binding $binding) -or
            $initial.value.schemaVersion -ne 1 -or $initial.value.diagnosticOnly -ne $true -or
            $initial.value.complete -ne $false -or $initial.value.phase -cne 'Admit' -or
            $initial.value.startedBeforeSetup -cne $context.started -or
            (Test-Path -LiteralPath $ordinary)) { throw 'Missing/mismatched initial admission or preexisting runner results.' }
        $record.phase = 'RunStart'
        Write-OpeningRecord (Join-Path $directory 'run-start.json') $record
        $env:ORG_EXPLORER_OPENING_CLIPBOARD_BINDING = $binding | ConvertTo-Json -Compress
        $failure = $null
        $publicationFailure = $null
        try {
            & "$PSScriptRoot\Run-CiLane.ps1" desktop -DesktopPartition workspace
            $record.functionalOutcome = 'Passed'
        } catch { $failure = $_; $record.functionalOutcome = 'Failed' }
        finally {
            $env:ORG_EXPLORER_OPENING_CLIPBOARD_BINDING = $null
            $record.phase = 'RunEnd'
            $record.recordedAt = [DateTimeOffset]::UtcNow.ToString('O')
            try { Write-OpeningRecord (Join-Path $directory 'run-end.json') $record }
            catch { $publicationFailure = $_; Write-Warning 'Diagnostic RunEnd publication failed; functional outcome is unchanged, collection incomplete.' }
        }
        if ($failure) { throw $failure }
        if ($publicationFailure) { throw $publicationFailure }
    }
    Finalize {
        if (!(Test-Path -LiteralPath $directory)) { $null = New-Item -ItemType Directory -Path $directory }
        $components = @{}
        foreach ($name in @('initial', 'run-start', 'run-end')) {
            $components[$name] = Read-OpeningRecord (Join-Path $directory "$name.json")
            if ($components[$name].state -ceq 'Present') {
                $component = $components[$name].value
                $expectedPhase = @{ initial = 'Admit'; 'run-start' = 'RunStart'; 'run-end' = 'RunEnd' }[$name]
                if (!(Test-OpeningBinding $component.binding $binding) -or $component.schemaVersion -ne 1 -or
                    $component.diagnosticOnly -ne $true -or $component.complete -ne $false -or
                    $component.phase -cne $expectedPhase -or $component.startedBeforeSetup -cne $context.started) {
                    $components[$name].state = 'UnknownMismatched'
                }
            }
        }
        $native = Read-OpeningRecord (Join-Path $ordinary 'opening-clipboard-read.json')
        $execution = Read-OpeningRecord (Join-Path $ordinary 'execution.json')
        $scenarios = Read-OpeningRecord (Join-Path $ordinary 'scenarios.json')
        try { $record.collectionVerdict = Get-OpeningCollectionVerdict $native $binding }
        catch {
            $record.collectionVerdict = 'UnknownProjectionFault'
            $record.projectionFailure = @{ type = $_.Exception.GetType().FullName; hResult = $_.Exception.HResult }
        }
        if (@($components.Values | Where-Object state -CNE 'Present').Count) { $record.collectionVerdict = 'IncompleteLifecycle' }
        $record.functionalOutcome = if ($components['run-end'].state -ceq 'Present') {
            $components['run-end'].value.functionalOutcome
        } else { 'Unknown' }
        $record.originalRunnerReceipt = $execution
        $record.originalScenariosReceipt = $scenarios
        try { $record.requiredPartitionVerified = Test-OpeningOriginalResults $execution $scenarios $binding }
        catch {
            $record.requiredPartitionVerified = $false
            $record.partitionProjectionFailure = @{ type = $_.Exception.GetType().FullName; hResult = $_.Exception.HResult }
        }
        $record.elapsedBeforeReceiptPublicationSeconds = ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($context.started)).TotalSeconds
        $record.withinOriginalBudgetAtPreparation = $record.elapsedBeforeReceiptPublicationSeconds -le 900
        $record.components = $components
        $record.nativeRecordState = $native.state
        $record.nativeRecordSha256 = $native.sha256
        $record.postKill = @{ state = 'Unknown'; reason = 'No independent post-kill boundary was observed; original runner retains kill ownership. Absence does not mean runner never ran.' }
        $record.requiredCompanions = 'All original commands remain mandatory; missing/unreached work is incomplete, never a pass.'
        Write-OpeningRecord (Join-Path $directory 'receipt.json') $record
        if ($record.functionalOutcome -cne 'Passed' -or !$record.requiredPartitionVerified -or
            ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($context.started)).TotalSeconds -gt 900 -or
            $record.collectionVerdict -notin @('NoFaultObserved', 'TargetFaultObservedNonAtomic')) {
            throw "Nonaccepting observation: functional=$($record.functionalOutcome); collection=$($record.collectionVerdict)."
        }
    }
}
