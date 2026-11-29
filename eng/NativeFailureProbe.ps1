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
    [string]$Selector, [string]$WorkingDirectory, [string]$HarnessAssembly, [string]$ProductExecutable
) {
    $prefix = 'DEBUG-native-failure-probe-executed '
    $lines = @(Get-Content -LiteralPath $Log | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
    if ($lines.Count -ne 1) { throw 'Native failure probe lacks exactly one executed harness marker.' }
    $marker = $lines[0].Substring($prefix.Length) | ConvertFrom-Json
    if ($Nonce -cnotmatch '^[a-z0-9-]{8,64}$' -or $ExpectedRevision -cnotmatch '^[0-9a-f]{40}$' -or
        $RunId -cnotmatch '^[1-9][0-9]*$' -or $RunAttempt -cnotmatch '^[1-9][0-9]*$' -or
        $Selector -cnotmatch '^--(ui-scale-(prefix|tail)|diagnose-import-apply-feedback)$' -or $marker.nonce -cne $Nonce -or
        $marker.revision -cne $ExpectedRevision -or $marker.runId -cne $RunId -or
        $marker.runAttempt -cne $RunAttempt -or $marker.selector -cne $Selector -or
        $marker.workingDirectory -cne [IO.Path]::GetFullPath($WorkingDirectory) -or
        $marker.processId -le 0 -or $marker.accepting -isnot [bool] -or $marker.accepting -or
        $marker.baselineEligible -isnot [bool] -or $marker.baselineEligible -or
        $marker.harnessSha256 -cne (Get-FileHash -LiteralPath $HarnessAssembly -Algorithm SHA256).Hash -or
        $marker.productExeSha256 -cne (Get-FileHash -LiteralPath $ProductExecutable -Algorithm SHA256).Hash) {
        throw 'Executed native failure probe marker differs from its nonce/source/invocation/binary/working directory.'
    }
    return $marker
}

function Write-NativeFailureProbeEnvelope([string]$ResultsDirectory, [string]$Worker, [string]$Nonce) {
    $results = [IO.Path]::GetFullPath($ResultsDirectory)
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    $reportPath = Join-Path $results 'result.json'
    $report = if (Test-Path -LiteralPath $reportPath) { Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json } else { $null }
    $marker = $null
    if ($report -and $report.runDirectory -cmatch '^run-[0-9a-f]{32}$') {
        $markerPath = Join-Path $results "$($report.runDirectory)\native-failure-probe-marker.json"
        if (Test-Path -LiteralPath $markerPath) { $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json }
    }
    $verified = $null -ne $marker -and $marker.nonce -ceq $Nonce -and
        $marker.revision -ceq $env:GITHUB_SHA -and $marker.runId -ceq $env:GITHUB_RUN_ID -and
        $marker.runAttempt -ceq $env:GITHUB_RUN_ATTEMPT -and $marker.selector -ceq "--ui-scale-$Worker"
    $envelope = @{
        schemaVersion = 1; nonce = $Nonce; worker = $Worker; revision = $env:GITHUB_SHA
        runId = $env:GITHUB_RUN_ID; runAttempt = $env:GITHUB_RUN_ATTEMPT
        accepting = $false; baselineEligible = $false; releaseEligible = $false
        executedMarkerVerified = [bool]$verified; executedMarker = $marker
        rawWorkerOutcome = if ($report) { $report.outcome } else { $null }
        rawWorkerFailure = if ($report) { $report.failure } else { $null }
        rawWorkerReportSha256 = if ($report) { (Get-FileHash -LiteralPath $reportPath -Algorithm SHA256).Hash } else { $null }
        interpretation = 'One diagnostic invocation; raw worker verdict retained only for strict prefix-to-snapshot-to-tail continuity. Not acceptance, replacement samples or release/reference evidence.'
    }
    $path = Join-Path $results 'native-failure-probe-envelope.json'
    if (Test-Path -LiteralPath $path) { throw 'Native failure probe envelope already exists.' }
    [IO.File]::WriteAllText($path, ($envelope | ConvertTo-Json -Depth 8))
    if (!$verified) { throw 'Native failure probe evidence is incomplete: missing or mismatched executed marker.' }
}
