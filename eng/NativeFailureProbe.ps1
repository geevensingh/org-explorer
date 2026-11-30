function Assert-NativeFailureProbeSource(
    [string]$Nonce, [string]$ExpectedRevision, [string]$ActualRevision,
    [string]$WorkflowRevision, [string]$EventName, [bool]$IncompatibleSelection
) {
    if ($Nonce -cnotmatch '^[a-z0-9-]{8,64}$' -or $EventName -cne 'workflow_dispatch' -or
        $ExpectedRevision -cnotmatch '^[0-9a-f]{40}$' -or $ExpectedRevision -cne $ActualRevision -or
        $ExpectedRevision -cne $WorkflowRevision -or $IncompatibleSelection) {
        throw 'Native failure probe requires its exact dispatched workflow source, bounded nonce and exclusive selection.'
    }
}

function Assert-NativeFailureProbeMarker(
    [string]$Log, [string]$Nonce, [string]$ExpectedRevision, [string]$RunId, [string]$RunAttempt,
    [string]$Selector, [string]$WorkingDirectory, [string]$HarnessAssembly, [string]$ProductExecutable,
    [switch]$Chronology
) {
    $prefix = 'DEBUG-native-failure-probe-executed '
    $lines = @(Get-Content -LiteralPath $Log | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
    if ($lines.Count -ne 1) { throw 'Native failure probe lacks exactly one executed harness marker.' }
    $marker = $lines[0].Substring($prefix.Length) | ConvertFrom-Json
    if ($Nonce -cnotmatch '^[a-z0-9-]{8,64}$' -or $ExpectedRevision -cnotmatch '^[0-9a-f]{40}$' -or
        $RunId -cnotmatch '^[1-9][0-9]*$' -or $RunAttempt -cnotmatch '^[1-9][0-9]*$' -or
        $Selector -cnotmatch '^--(ui-scale-(prefix|tail)|diagnose-import-apply-feedback|diagnose-note-acknowledgment)$' -or $marker.nonce -cne $Nonce -or
        $marker.revision -cne $ExpectedRevision -or $marker.runId -cne $RunId -or
        $marker.runAttempt -cne $RunAttempt -or $marker.selector -cne $Selector -or
        $marker.workingDirectory -cne [IO.Path]::GetFullPath($WorkingDirectory) -or
        $marker.processId -le 0 -or $marker.accepting -isnot [bool] -or $marker.accepting -or
        $marker.baselineEligible -isnot [bool] -or $marker.baselineEligible -or
        $marker.harnessSha256 -cne (Get-FileHash -LiteralPath $HarnessAssembly -Algorithm SHA256).Hash -or
        $marker.productExeSha256 -cne (Get-FileHash -LiteralPath $ProductExecutable -Algorithm SHA256).Hash) {
        throw 'Executed native failure probe marker differs from its nonce/source/invocation/binary/working directory.'
    }
    if ($Chronology -and ($marker.noteChronology -isnot [bool] -or !$marker.noteChronology -or
        $marker.desktopDllSha256 -cne (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($ProductExecutable, '.dll')) -Algorithm SHA256).Hash -or
        $marker.workflowDllSha256 -cne (Get-FileHash -LiteralPath (Join-Path (Split-Path $ProductExecutable -Parent) 'OrgExplorer.Workflow.dll') -Algorithm SHA256).Hash)) {
        throw 'Executed chronology marker lacks exact compiled Desktop/Workflow implementation hashes.'
    }
    return $marker
}

function Read-NativeFailureProbeJson([string]$Path) {
    try { return Get-Content -LiteralPath $Path -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop }
    catch [System.ArgumentException], [System.IO.IOException], [System.UnauthorizedAccessException] {
        Write-Warning "NOTE-CHRONOLOGY incomplete=true file=$([IO.Path]::GetFileName($Path)) type=$($_.Exception.GetType().Name)"
        return $null
    }
}

function Get-NativeNoteCoverageKey($Scope, $Owner, $Id, $TitleHash, $WritingHash) {
    return "$Scope/$Owner/$Id/$TitleHash/$WritingHash"
}

function Write-NativeFailureProbeEnvelope([string]$ResultsDirectory, [string]$Worker, [string]$Nonce) {
    $results = [IO.Path]::GetFullPath($ResultsDirectory)
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    $reportPath = Join-Path $results 'result.json'
    $report = if (Test-Path -LiteralPath $reportPath) { Read-NativeFailureProbeJson $reportPath } else { $null }
    $marker = $null
    if ($report -and $report.runDirectory -cmatch '^run-[0-9a-f]{32}$') {
        $markerPath = Join-Path $results "$($report.runDirectory)\native-failure-probe-marker.json"
        if (Test-Path -LiteralPath $markerPath) { $marker = Read-NativeFailureProbeJson $markerPath }
    }
    $verified = $null -ne $marker -and $marker.nonce -ceq $Nonce -and
        $marker.revision -ceq $env:GITHUB_SHA -and $marker.runId -ceq $env:GITHUB_RUN_ID -and
        $marker.runAttempt -ceq $env:GITHUB_RUN_ATTEMPT -and $marker.selector -ceq "--ui-scale-$Worker" -and
        $marker.processId -gt 0 -and $marker.accepting -is [bool] -and !$marker.accepting -and
        $marker.baselineEligible -is [bool] -and !$marker.baselineEligible -and
        $marker.harnessSha256 -cmatch '^[0-9A-F]{64}$' -and $marker.productExeSha256 -cmatch '^[0-9A-F]{64}$'
    $chronologyRequested = $env:ORG_NATIVE_NOTE_CHRONOLOGY -ceq '1'
    if ($chronologyRequested) {
        $verified = $verified -and $marker.noteChronology -is [bool] -and $marker.noteChronology -and
            $marker.desktopDllSha256 -cmatch '^[0-9A-F]{64}$' -and $marker.workflowDllSha256 -cmatch '^[0-9A-F]{64}$'
    }
    $chronology = @()
    $covered = @{}
    if ($chronologyRequested -and $report -and $report.runDirectory -cmatch '^run-[0-9a-f]{32}$') {
        foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $results $report.runDirectory) -Filter 'native-note-chronology-*.json' -File)) {
            $valid = $false
            $capture = $null
            try {
                $capture = Read-NativeFailureProbeJson $file.FullName
                $snapshot = $capture.snapshot
                $valid = $verified -and $capture.complete -is [bool] -and $capture.complete -and
                    $capture.collectorHarnessDllSha256 -ceq $marker.harnessSha256 -and
                    $capture.captureTriggerStage -ceq 'existing-StopApplication-pre-Kill' -and
                    $capture.captureStartedTimestamp -gt 0 -and $capture.snapshotReceivedTimestamp -ge $capture.captureStartedTimestamp -and
                    $capture.kernelServerProcessId -eq $capture.processId -and
                    $snapshot.nonce -ceq $Nonce -and $snapshot.revision -ceq $env:GITHUB_SHA -and
                    $snapshot.runId -ceq $env:GITHUB_RUN_ID -and $snapshot.runAttempt -ceq $env:GITHUB_RUN_ATTEMPT -and
                    $snapshot.processId -eq $capture.processId -and $file.BaseName -ceq "native-note-chronology-$($capture.processId)" -and
                    $snapshot.desktopDllSha256 -ceq $marker.desktopDllSha256 -and
                    $snapshot.workflowDllSha256 -ceq $marker.workflowDllSha256 -and
                    $snapshot.actorExeSha256 -ceq $marker.productExeSha256 -and
                    $snapshot.workingDirectory -ceq $marker.workingDirectory -and
                    $snapshot.protocol -eq 1 -and $snapshot.processId -gt 0 -and
                    $snapshot.timestampFrequency -eq [Diagnostics.Stopwatch]::Frequency -and
                    $snapshot.snapshotTimestamp -gt 0 -and $snapshot.capacity -eq 4096 -and
                    $snapshot.snapshotTimestamp -le $capture.snapshotReceivedTimestamp -and
                    $snapshot.complete -is [bool] -and $snapshot.complete -and
                    @($snapshot.events).Count -le 4096 -and
                    $snapshot.overflow -eq 0 -and $snapshot.bindingFailures -eq 0 -and
                    $snapshot.accepting -is [bool] -and !$snapshot.accepting -and
                    $snapshot.baselineEligible -is [bool] -and !$snapshot.baselineEligible -and
                    $snapshot.releaseEligible -is [bool] -and !$snapshot.releaseEligible
                if ($valid) {
                    foreach ($edit in @($snapshot.events | Where-Object { $_.Phase -ceq 'edit' })) {
                        if ($null -eq $edit.CurrentGeneration -or $edit.CurrentGeneration -le 0 -or
                            $edit.TitleSha256 -cnotmatch '^[0-9A-F]{64}$' -or $edit.WritingSha256 -cnotmatch '^[0-9A-F]{64}$') { continue }
                        foreach ($commit in @($snapshot.events | Where-Object { $_.Phase -ceq 'commit-end' -and
                            $_.CoveredSubmission -is [bool] -and $_.CoveredSubmission -and
                            $_.SubmissionId -cmatch '^[0-9a-f-]{36}$' -and $_.SubmissionId -cne '00000000-0000-0000-0000-000000000000' -and
                            $_.StoragePhaseId -cmatch '^[0-9a-f-]{36}$' -and $_.StoragePhaseId -cne '00000000-0000-0000-0000-000000000000' -and
                            $_.Scope -eq $edit.Scope -and $_.Id -ceq $edit.Id -and $_.Owner -ceq $edit.Owner -and
                            $_.TitleSha256 -ceq $edit.TitleSha256 -and $_.SubmittedGeneration -ge $edit.CurrentGeneration })) {
                            $submitted = @($snapshot.events | Where-Object { $_.Phase -ceq 'submitted' -and
                                $_.SubmissionId -ceq $commit.SubmissionId -and $_.SubmittedGeneration -eq $commit.SubmittedGeneration -and
                                $_.Scope -eq $commit.Scope -and $_.Id -ceq $commit.Id -and $_.Owner -ceq $commit.Owner -and
                                $_.TitleSha256 -ceq $commit.TitleSha256 -and $_.WritingSha256 -ceq $commit.WritingSha256 })
                            $begins = @($snapshot.events | Where-Object { $_.Phase -ceq 'commit-begin' -and
                                $_.StoragePhaseId -ceq $commit.StoragePhaseId -and $_.SubmissionId -ceq $commit.SubmissionId -and
                                $_.SubmittedGeneration -eq $commit.SubmittedGeneration -and $_.Scope -eq $commit.Scope -and
                                $_.Id -ceq $commit.Id -and $_.Owner -ceq $commit.Owner -and
                                $_.TitleSha256 -ceq $commit.TitleSha256 -and $_.WritingSha256 -ceq $commit.WritingSha256 })
                            if ($submitted.Count -eq 1 -and $begins.Count -eq 1) {
                                $key = Get-NativeNoteCoverageKey $edit.Scope $edit.Owner $edit.Id $edit.TitleSha256 $edit.WritingSha256
                                $covered[$key] = $true
                            }
                        }
                    }
                } else { Write-Warning "NOTE-CHRONOLOGY incomplete=true file=$($file.Name) binding-or-transport" }
            } catch [System.ArgumentException] { $valid = $false }
            $chronology += @{ file = $file.Name; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
                complete = [bool]$valid; captureTriggerStage = $capture.captureTriggerStage
                captureStartedTimestamp = $capture.captureStartedTimestamp; snapshotReceivedTimestamp = $capture.snapshotReceivedTimestamp }
        }
    }
    $noteCoverage = $null
    if ($chronologyRequested -and $report -and $report.runDirectory -cmatch '^run-[0-9a-f]{32}$') {
        $latencies = @(Get-ChildItem -LiteralPath (Join-Path $results $report.runDirectory) -Filter '*note-latency-rich-*-executable.json' -File)
        $noteCoverage = $latencies.Count -gt 0
        foreach ($latency in $latencies) {
            $data = Read-NativeFailureProbeJson $latency.FullName
            $requests = @($data.localDurability.acknowledgmentReadProbes | Where-Object { $null -ne $_ })
            if ($requests.Count -ne 21) { $noteCoverage = $false }
            $requestKeys = @{}
            foreach ($request in $requests) {
                if ($request.title -isnot [string] -or $null -eq $request.scope -or !$request.ownerEmail -or !$request.id) {
                    $noteCoverage = $false; continue
                }
                $titleHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($request.title)))
                $key = Get-NativeNoteCoverageKey $request.scope $request.ownerEmail $request.id $titleHash $request.requestSha256
                if ($requestKeys.ContainsKey($key)) { $noteCoverage = $false }
                $requestKeys[$key] = $true
                if (!$covered.ContainsKey($key)) { $noteCoverage = $false }
            }
        }
    }
    $envelope = @{
        schemaVersion = 1; nonce = $Nonce; worker = $Worker; revision = $env:GITHUB_SHA
        runId = $env:GITHUB_RUN_ID; runAttempt = $env:GITHUB_RUN_ATTEMPT
        accepting = $false; baselineEligible = $false; releaseEligible = $false
        executedMarkerVerified = [bool]$verified; executedMarker = $marker
        noteChronologyRequested = $chronologyRequested
        noteChronologySnapshots = $chronology
        noteChronologyTransportComplete = $chronologyRequested -and $chronology.Count -gt 0 -and @($chronology | Where-Object { !$_.complete }).Count -eq 0
        noteChronologyNoteCoverageComplete = $noteCoverage
        noteChronologyInterpretation = 'Opt-in teardown-only bounded read before existing Kill, including successful scenario teardown. Capture stage/timestamps are separate from the unchanged raw worker verdict. Missing, malformed, overflowed or mismatched snapshots are incomplete, not evidence that no Commit occurred. Generation coverage assumes the preserved append-only prescribed inputs; it is not arbitrary-edit prefix coverage.'
        rawWorkerOutcome = if ($report) { $report.outcome } else { $null }
        rawWorkerFailure = if ($report) { $report.failure } else { $null }
        rawWorkerReportSha256 = if (Test-Path -LiteralPath $reportPath) { (Get-FileHash -LiteralPath $reportPath -Algorithm SHA256).Hash } else { $null }
        interpretation = 'One diagnostic invocation; raw worker verdict retained only for strict prefix-to-snapshot-to-tail continuity. Not acceptance, replacement samples or release/reference evidence.'
    }
    $path = Join-Path $results 'native-failure-probe-envelope.json'
    if (Test-Path -LiteralPath $path) { throw 'Native failure probe envelope already exists.' }
    [IO.File]::WriteAllText($path, ($envelope | ConvertTo-Json -Depth 8))
    if (!$verified) { throw 'Native failure probe evidence is incomplete: missing or mismatched executed marker.' }
}
