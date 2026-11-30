param(
    [Alias('Lane')][ValidateSet('filesystem', 'desktop-workspace')][string]$ObservationLane,
    [Alias('ExpectedRevision')][string]$SourceRevision,
    [Alias('CoreCapacityDiagnostic')][switch]$RejectCapacity,
    [Alias('ScaleVerification')][switch]$RejectScale,
    [Alias('ReleaseVerification')][switch]$RejectRelease
)
$ErrorActionPreference = 'Stop'

function Assert-AdmissionDiagnosticChild([string]$Nonce, [string]$Gate, [string]$Lane, [string]$Partition) {
    $parsed = [guid]::Empty
    if (![guid]::TryParseExact($Nonce, 'D', [ref]$parsed) -or $parsed -eq [guid]::Empty -or
        $env:ORG_EXPLORER_ADMISSION_DIAGNOSTIC -cne '1' -or $env:ORG_EXPLORER_ADMISSION_NONCE -cne $Nonce -or
        !$Gate -or ($Lane -cne 'filesystem' -and !($Lane -ceq 'desktop' -and $Partition -ceq 'workspace'))) {
        throw 'Admission observation requires its bound nonce, owned gate and complete allowed lane.'
    }
    $release = [Threading.EventWaitHandle]::OpenExisting($Gate)
    try {
        $ceiling = if ($Lane -ceq 'filesystem') { 660 } else { 900 }
        $remaining = $ceiling - ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($env:LANE_STARTED_AT)).TotalSeconds
        if ($remaining -le 0 -or !$release.WaitOne([TimeSpan]::FromSeconds([Math]::Max(0, $remaining)))) {
            throw 'Admission runner ownership was not established within its original lane budget.'
        }
    } finally { $release.Dispose() }
}

function Get-AdmissionDiagnosticEvidence($Root, $Raw, $Directory, $Binding, $ProcessOutcome, $ExitCode) {
    $issues = [Collections.Generic.List[string]]::new()
    $files = [Collections.Generic.List[object]]::new()
    $loaded = [Collections.Generic.List[object]]::new()
    $texts = [Collections.Generic.List[string]]::new()
    foreach ($directoryPath in @($Raw, $Directory)) {
        foreach ($file in @(Get-ChildItem -LiteralPath $directoryPath -File -ErrorAction Stop |
            Where-Object Extension -cin @('.json', '.trx', '.log', '.png'))) {
            if ($file.Name -ceq 'envelope.json') { continue }
            $files.Add(@{ path = [IO.Path]::GetRelativePath($Root, $file.FullName)
                bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() })
            if ($file.Extension -ceq '.log') { $texts.Add([IO.File]::ReadAllText($file.FullName)) }
            if ($file.Extension -ceq '.trx') {
                try {
                    $xml = [xml][IO.File]::ReadAllText($file.FullName)
                    foreach ($node in $xml.SelectNodes("//*[local-name()='StdOut']")) { $texts.Add($node.InnerText) }
                } catch { $issues.Add('invalid-trx') }
            }
        }
    }
    foreach ($text in $texts) {
        foreach ($match in [regex]::Matches($text, '(?m)^DIAGNOSTIC: admission-binding ([^\r\n]+)')) {
            try { $loaded.Add(($match.Groups[1].Value | ConvertFrom-Json -AsHashtable -DateKind String)) }
            catch { $issues.Add('invalid-loaded-binding') }
        }
    }
    $role = if ($Binding.lane -ceq 'filesystem') { 'OrgExplorer.Persistence.Tests' } else { 'OrgExplorer.Desktop.Smoke' }
    $loaded = @($loaded | Group-Object { $_ | ConvertTo-Json -Compress } | ForEach-Object { $_.Group[0] })
    if (!$loaded.Count) { $issues.Add('missing-loaded-binding') }
    $assembly = Join-Path $Raw "build\bin\$role\release\$role.dll"
    $moduleId = $null
    if (Test-Path -LiteralPath $assembly -PathType Leaf) {
        $stream = [IO.File]::OpenRead($assembly)
        try {
            $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                $moduleId = $metadata.GetGuid($metadata.GetModuleDefinition().Mvid).ToString('D')
            } finally { $pe.Dispose() }
        } finally { $stream.Dispose() }
        $files.Add(@{ path = [IO.Path]::GetRelativePath($Root, $assembly)
            bytes = (Get-Item -LiteralPath $assembly).Length
            sha256 = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash.ToLowerInvariant(); moduleId = $moduleId })
    } else { $issues.Add('missing-executed-assembly') }
    foreach ($record in $loaded) {
        if ($record.marker -cne 'passive-admission-binding-v1' -or $record.nonce -cne $Binding.nonce -or
            $record.assembly -cne $role -or $record.moduleId -cne $moduleId -or
            $record.informationalVersion -notmatch ('\+' + [regex]::Escape($Binding.checkoutSha) + '$') -or
            $record.processId -le 0 -or $record.expectedRevision -cne $Binding.checkoutSha -or
            $record.lane -cne $Binding.lane -or $record.requestedSource -cne $Binding.requestedSource -or
            $record.runId -cne $Binding.runId -or $record.runAttempt -cne $Binding.runAttempt -or
            $record.workflowRef -cne $Binding.workflowRef -or $record.workflowSha -cne $Binding.workflowSha) {
            $issues.Add('loaded-binding-mismatch')
        }
    }
    $execution = $null
    try { $execution = Get-Content -LiteralPath (Join-Path $Raw 'execution.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String }
    catch { $issues.Add('missing-or-invalid-raw-execution') }
    if ($execution) {
        if ($execution.complete -isnot [bool] -or $execution.schemaVersion -ne 1) { $issues.Add('invalid-raw-execution-shape') }
        if ($Binding.lane -ceq 'filesystem' -and ($execution.outcome -cnotin @('success', 'failure', 'timed_out') -or
            $execution.complete -ne ($execution.outcome -ceq 'success'))) { $issues.Add('contradictory-raw-outcome') }
        $expectedLane = if ($Binding.lane -ceq 'filesystem') { 'filesystem' } else { 'desktop' }
        if ($execution.revision -cne $Binding.checkoutSha -or $execution.runId -cne $Binding.runId -or
            $execution.runAttempt -cne $Binding.runAttempt -or $execution.lane -cne $expectedLane -or
            $execution.ceilingSeconds -ne $Binding.ceilingSeconds -or
            ($expectedLane -ceq 'filesystem' -and $execution.selector -cne 'Category!=Performance') -or
            ($expectedLane -ceq 'desktop' -and $execution.partition -cne 'workspace')) {
            $issues.Add('raw-execution-binding-mismatch')
        }
        if ($ProcessOutcome -ceq 'success' -and !$execution.complete) { $issues.Add('process-success-with-incomplete-lane') }
        if ($ProcessOutcome -cne 'success' -and $execution.complete) { $issues.Add('process-failure-with-complete-lane') }
    }
    if ($Binding.lane -ceq 'filesystem' -and !@($files | Where-Object path -Like '*.trx').Count) { $issues.Add('missing-trx') }
    if ($Binding.lane -ceq 'desktop-workspace' -and !(Test-Path -LiteralPath (Join-Path $Raw 'scenarios.json'))) {
        $issues.Add('missing-scenarios')
    }
    $passive = [Collections.Generic.List[object]]::new()
    foreach ($text in $texts) {
        foreach ($match in [regex]::Matches($text, '(?m)^DIAGNOSTIC: passive-admission ([^\r\n]+)')) {
            try { $passive.Add(($match.Groups[1].Value | ConvertFrom-Json -AsHashtable -DateKind String)) }
            catch { $issues.Add('invalid-passive-record') }
        }
        if ($text -match 'ADMISSION-REPORT-FAULT|ADOPTION-REPORT-FAULT') { $issues.Add('diagnostic-report-fault') }
    }
    if ($Binding.lane -ceq 'filesystem') {
        foreach ($scope in @('public-read-End', 'final-note-Person', 'final-note-Team')) {
            $records = @($passive | Where-Object Scope -CEQ $scope)
            if (!$records.Count) { $issues.Add("missing-passive-$scope") }
        }
    } else {
        $observations = @(Get-ChildItem -LiteralPath $Raw -Filter '*-sqlite-held-adoption-observation.json' -File)
        if (!$observations.Count) { $issues.Add('missing-native-adoption-observation') }
        foreach ($file in $observations) {
            try {
                $data = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable -DateKind String
                if ($data.observation.DiagnosticsComplete -isnot [bool] -or !$data.observation.DiagnosticsComplete) {
                    $issues.Add('incomplete-adoption-observation')
                }
                $passive.Add($data.observation.PassiveAdmission)
            } catch { $issues.Add('invalid-adoption-observation') }
        }
    }
    foreach ($record in $passive) {
        if (!$record -or $record.Complete -isnot [bool] -or !$record.Complete -or $record.Nonce -cne $Binding.nonce -or
            $record.ExecutedModuleId -cne $moduleId -or
            $record.ExecutedSource -notmatch ('\+' + [regex]::Escape($Binding.checkoutSha) + '$')) {
            $issues.Add('incomplete-or-unbound-passive-record')
        }
    }
    return @{ schemaVersion = 1; diagnosticOnly = $true; complete = $false
        observationComplete = ($issues.Count -eq 0); processOutcome = $ProcessOutcome; exitCode = $ExitCode
        laneOutcome = if (!$execution) { 'missing' } elseif ($execution.ContainsKey('outcome')) { $execution.outcome } `
            elseif ($execution.complete) { 'success' } elseif (@($execution.steps | Where-Object outcome -CEQ 'timed_out').Count) { 'timed_out' } else { 'failure' }
        binding = $Binding; loaded = @($loaded); artifacts = @($files.ToArray()); issues = @($issues.ToArray()) }
}

function Invoke-AdmissionDiagnostic {
    param([Parameter(Mandatory)][ValidateSet('filesystem', 'desktop-workspace')][string]$Lane,
        [Parameter(Mandatory)][AllowEmptyString()][string]$ExpectedRevision,
        [switch]$CoreCapacityDiagnostic, [switch]$ScaleVerification, [switch]$ReleaseVerification,
        [switch]$AllowLocalFixture, [string]$RepositoryPath, [string]$FixtureRunner)
    $root = if ($RepositoryPath) { [IO.Path]::GetFullPath($RepositoryPath) } else { Split-Path $PSScriptRoot -Parent }
    $started = if ($env:LANE_STARTED_AT) { [DateTimeOffset]::Parse($env:LANE_STARTED_AT) } else { [DateTimeOffset]::UtcNow }
    $ceiling = if ($Lane -ceq 'filesystem') { 660 } else { 900 }
    $nonce = [guid]::NewGuid().ToString('D')
    $raw = Join-Path $root ('.ci-results\' + $(if ($Lane -ceq 'filesystem') { 'filesystem' } else { 'desktop-workspace' }))
    $directory = Join-Path $root ".ci-results\admission-$Lane"
    if (Test-Path -LiteralPath $directory) { throw 'Admission output must not overwrite an earlier observation.' }
    $null = New-Item -ItemType Directory -Path $directory -Force
    $binding = @{ lane = $Lane; nonce = $nonce; expectedRevision = $ExpectedRevision; checkoutSha = $null; checkoutTree = $null
        workflowBlob = $null; executedWorkflowBlob = $null; runnerBlob = $null; requestedSource = $env:GITHUB_SHA; runId = $env:GITHUB_RUN_ID
        runAttempt = $env:GITHUB_RUN_ATTEMPT; workflowRef = $env:GITHUB_WORKFLOW_REF; workflowSha = $env:GITHUB_WORKFLOW_SHA
        ceilingSeconds = $ceiling; localFixture = [bool]$AllowLocalFixture; launcherPid = $null
        startedAt = $started.ToString('O') }
    $outcome = 'not_started'; $exitCode = $null; $failure = $null; $scope = $null; $process = $null; $gate = $null
    try {
        if ($CoreCapacityDiagnostic -or $ScaleVerification -or $ReleaseVerification) { throw 'Admission mode cannot be combined with capacity, scale or release modes.' }
        if ($AllowLocalFixture) {
            if ($env:GITHUB_ACTIONS -ceq 'true' -or !$FixtureRunner -or !$RepositoryPath) { throw 'Local fixtures cannot certify hosted admission.' }
        } elseif ($FixtureRunner -or $RepositoryPath -or $env:GITHUB_ACTIONS -cne 'true' -or
            $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or ![OperatingSystem]::IsWindows() -or
            $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch') { throw 'Admission requires a fresh explicit hosted Windows dispatch.' }
        if ($ExpectedRevision -cnotmatch '^[0-9a-f]{40}$' -or !$binding.runId -or !$binding.runAttempt -or
            !$binding.workflowRef -or $binding.workflowSha -cnotmatch '^[0-9a-f]{40}$') { throw 'Admission identity is missing or invalid.' }
        $binding.checkoutSha = (& git -C $root rev-parse HEAD).Trim()
        if ($LASTEXITCODE -ne 0 -or $binding.checkoutSha -cne $ExpectedRevision -or $env:GITHUB_SHA -cne $ExpectedRevision) {
            throw 'Admission checkout differs from the explicitly frozen dispatch source.'
        }
        $dirty = & git -C $root status --porcelain --untracked-files=all
        if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Admission source is not clean.' }
        foreach ($item in @(@('checkoutTree', 'HEAD^{tree}'), @('workflowBlob', 'HEAD:.github/workflows/ci.yml'),
            @('runnerBlob', 'HEAD:eng/Run-CiLane.ps1'), @('executedWorkflowBlob', "$($binding.workflowSha):.github/workflows/ci.yml"))) {
            $binding[$item[0]] = (& git -C $root rev-parse --verify $item[1]).Trim()
            if ($LASTEXITCODE -ne 0) { throw 'Admission source tree/workflow/runner identity is unavailable.' }
        }
        if (Test-Path -LiteralPath $raw) { throw 'Admission raw output is not a fresh observation.' }
        $null = New-Item -ItemType Directory -Path $raw -Force
        . (Join-Path $PSScriptRoot 'CoreContracts.ps1')
        $scope = New-CoreContractProcessScope
        $gateName = 'Local\OrgExplorer-admission-runner-' + $nonce
        $gate = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $gateName)
        $start = [Diagnostics.ProcessStartInfo]::new('pwsh')
        $start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.WorkingDirectory = $root
        $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
        $runner = if ($AllowLocalFixture) { $FixtureRunner } else { Join-Path $root 'eng\Run-CiLane.ps1' }
        $arguments = @('-NoProfile', '-File', $runner, $(if ($Lane -ceq 'filesystem') { 'filesystem' } else { 'desktop' }))
        if ($Lane -ceq 'desktop-workspace') { $arguments += @('-DesktopPartition', 'workspace') }
        $arguments += @('-AdmissionDiagnosticNonce', $nonce, '-AdmissionDiagnosticGate', $gateName)
        foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
        $start.Environment['ORG_EXPLORER_ADMISSION_DIAGNOSTIC'] = '1'
        $start.Environment['ORG_EXPLORER_ADMISSION_NONCE'] = $nonce
        $start.Environment['ORG_EXPLORER_ADMISSION_SOURCE'] = $ExpectedRevision
        $start.Environment['ORG_EXPLORER_ADMISSION_LANE'] = $Lane
        $start.Environment['LANE_STARTED_AT'] = $started.ToString('O')
        $process = [Diagnostics.Process]::Start($start); $binding.launcherPid = $process.Id
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
        $scope.Own($process); $gate.Set() | Out-Null
        $remaining = $ceiling - ([DateTimeOffset]::UtcNow - $started).TotalSeconds
        if ($remaining -le 0 -or !$process.WaitForExit([TimeSpan]::FromSeconds([Math]::Max(0, $remaining)))) {
            $outcome = 'timed_out'; $scope.Dispose(); $scope = $null
            $process.WaitForExit()
        } else { $outcome = if ($process.ExitCode -eq 0) { 'success' } else { 'failure' } }
        $exitCode = $process.ExitCode
    } catch { $failure = $_; if ($outcome -cne 'timed_out') { $outcome = 'failure' } }
    finally {
        try { if ($scope) { $scope.Dispose() } }
        catch { if (!$failure) { $failure = $_ } }
        try {
            if ($process) {
                if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
                [IO.File]::WriteAllText((Join-Path $directory 'launcher.log'), $stdout.GetAwaiter().GetResult())
                [IO.File]::WriteAllText((Join-Path $directory 'launcher-errors.log'), $stderr.GetAwaiter().GetResult())
            }
        } catch { if (!$failure) { $failure = $_ } }
        finally {
            if ($process) { $process.Dispose() }
            if ($gate) { $gate.Dispose() }
        }
        try {
            if (!(Test-Path -LiteralPath $raw)) { $null = New-Item -ItemType Directory -Path $raw -Force }
            $envelope = Get-AdmissionDiagnosticEvidence $root $raw $directory $binding $outcome $exitCode
            if ($failure) { $envelope.issues += 'adapter-or-binding-fault'; $envelope.observationComplete = $false
                $envelope.fault = @{ type = $failure.Exception.GetType().FullName; hresult = $failure.Exception.HResult } }
            $envelope.finishedAt = [DateTimeOffset]::UtcNow.ToString('O')
            if (([DateTimeOffset]::UtcNow - $started).TotalSeconds -ge $ceiling) {
                $envelope.issues += 'terminal-budget-expired'; $envelope.observationComplete = $false
            }
            $envelope | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $directory 'envelope.json')
            if (([DateTimeOffset]::UtcNow - $started).TotalSeconds -ge $ceiling) {
                $envelope.issues += 'report-budget-expired'; $envelope.observationComplete = $false
                $envelope.finishedAt = [DateTimeOffset]::UtcNow.ToString('O')
                $envelope | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $directory 'envelope.json')
            }
        } catch {
            $reportFailure = $_
            @{ schemaVersion = 1; diagnosticOnly = $true; complete = $false; observationComplete = $false
                binding = $binding; processOutcome = $outcome; laneOutcome = 'unavailable'; exitCode = $exitCode; issues = @('evidence-report-fault')
                fault = @{ type = $_.Exception.GetType().FullName; hresult = $_.Exception.HResult } } |
                ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $directory 'envelope-fault.json')
            if (!$failure) { $failure = $reportFailure }
        }
    }
    if ($failure) { throw $failure }
    if ($outcome -cne 'success' -or !$envelope.observationComplete) { throw 'Nonaccepting admission observation failed or has incomplete evidence.' }
    Write-Host 'DIAGNOSTIC ONLY: observed lane success; complete=false, no candidate/reference/release authority.'
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-AdmissionDiagnostic -Lane $ObservationLane -ExpectedRevision $SourceRevision -CoreCapacityDiagnostic:$RejectCapacity `
        -ScaleVerification:$RejectScale -ReleaseVerification:$RejectRelease
}
