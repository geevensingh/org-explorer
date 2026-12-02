param(
    [Parameter(Mandatory)][ValidateSet('Plan', 'Decision', 'Qualify', 'Release', 'Observe')][string]$Stage,
    [ValidateSet('trusted-main-push', 'diagnostic-nightly', 'diagnostic-manual')][string]$Authority = 'trusted-main-push',
    [ValidateSet('workflow_run', 'schedule', 'workflow_dispatch')][string]$TriggerEvent = 'workflow_run',
    [ValidateSet('diagnostic-manual', 'queue-drain', 'queue-status')][string]$DispatchMode = 'diagnostic-manual',
    [string]$Revision,
    [string]$TargetRef,
    [string]$SourceBranch = 'main',
    [string]$ControllerRef = 'refs/heads/main',
    [string]$ControllerRevision,
    [ValidateRange(0, [long]::MaxValue)][long]$CiRunId = 0,
    [ValidateRange(0, [int]::MaxValue)][int]$CiRunAttempt = 0,
    [ValidateRange(0, [int]::MaxValue)][int]$ClaimSeq = 0,
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$ApprovedPolicyVersion = 'ci-timing-v5',
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [string]$SourceGitDirectory,
    [string]$DiagnosticDecisionPath,
    [ValidateSet('', 'qualified', 'diagnostic-passed', 'failed', 'blocked', 'incomplete', 'cancelled', 'timed_out', 'stalled-reaped', 'skipped-already-observed')][string]$Disposition = '',
    [string]$QualifyStepOutcome = '',
    [string]$Reason = '',
    [ValidateRange(1, 1000)][int]$MainCapacity = 32,
    [ValidateRange(1, 1000)][int]$DiagnosticCapacity = 8,
    [ValidateRange(1, 1440)][int]$StaleMinutes = 240,
    [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow,
    [switch]$UseQueue,
    [switch]$DispatchNext,
    [switch]$InitializeBootstrap,
    [switch]$PublishPlan,
    [switch]$PublishDecision,
    [switch]$Publish,
    [switch]$AllowLocalFixture,
    [scriptblock]$DownloadArtifact = { param($Repository, $ArtifactId, $Directory) Receive-CiArtifact $Repository $ArtifactId $Directory },
    [scriptblock]$DispatchWorkflow
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. "$PSScriptRoot\LaneHealth.ps1"
. "$PSScriptRoot\MainValidation.ps1"
. "$PSScriptRoot\MainValidationQueue.ps1"

New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
$readApi = { param($Endpoint, $Paginate) Invoke-MainValidationApi $Endpoint $Paginate }

function Open-MainValidationHistory([string]$SubDir, [switch]$SkipMainContext) {
    $history = Open-HealthHistory (Join-Path $WorkingDirectory $SubDir) $HistoryRemote `
        -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    if (!$SkipMainContext) { Set-TimingMainContext $history }
    return $history
}

function Write-MainValidationQueueOutputs([Collections.IDictionary]$PlanObj, [Collections.IDictionary]$QueueState, [string]$ExtraNote = '') {
    $PlanObj | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'plan.json') -Encoding utf8NoBOM
    if ($QueueState) {
        $QueueState | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'queue-status.json') -Encoding utf8NoBOM
        $summary = Format-MainValidationQueueSummary $QueueState
        if ($ExtraNote) { $summary += "`n`n$ExtraNote" }
    } else {
        $summary = if ($ExtraNote) { $ExtraNote } else { "### Main validation plan`n`nMode: **$($PlanObj.authority)**; collect: **$($PlanObj.collect)**." }
    }
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}

function Resolve-ControllerSha($HistoryObj, $CollectionObj) {
    if ($ControllerRevision -and $ControllerRevision -cmatch '^[0-9a-f]{40}\z') { return $ControllerRevision }
    if ($CollectionObj -and $CollectionObj.Contains('head_sha') -and $CollectionObj.head_sha -cmatch '^[0-9a-f]{40}\z') { return $CollectionObj.head_sha }
    if ($HistoryObj -and $HistoryObj.Contains('mainRevision') -and $HistoryObj.mainRevision -cmatch '^[0-9a-f]{40}\z') { return $HistoryObj.mainRevision }
    $head = (& git -C (Split-Path $PSScriptRoot -Parent) rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $head -and $head.Trim() -cmatch '^[0-9a-f]{40}\z') { return $head.Trim() }
    throw 'Cannot determine authenticated Main validation controller revision.'
}

function Get-LowerTierCheckArgs([string]$CandidateRev, [long]$RunId, [int]$RunAtt, [string]$SubDir) {
    $argsMap = @{
        Revision = $CandidateRev
        CiRunId = $RunId
        CiRunAttempt = $RunAtt
        WorkingDirectory = (Join-Path $WorkingDirectory $SubDir)
        ReadApi = $readApi
        DownloadArtifact = $DownloadArtifact
    }
    if ($SourceGitDirectory) { $argsMap.GitDirectory = $SourceGitDirectory }
    return $argsMap
}

if ($Stage -ceq 'Observe') {
    $run = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
    if ($run.id -ne $ValidationRunId -or $run.run_attempt -ne $ValidationRunAttempt -or
        $run.status -cne 'completed' -or $run.path -cne $MainValidationWorkflowPath -or
        $run.event -cnotin @('workflow_run', 'schedule', 'workflow_dispatch') -or
        $run.head_repository.full_name -cne $FilesystemHealthRepository) {
        throw 'Main validation observation requires a completed trusted Main validation attempt.'
    }
    if ($run['conclusion'] -ceq 'skipped' -and $run.event -ceq 'workflow_run') {
        $pages = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
        $nonExec = Assert-MainValidationSkippedNonExecution -Run $run -JobPages @($pages)
        $nonExec.summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $nonExec.summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $history = Open-MainValidationHistory 'observe-history.git'
    $ctrlSha = Resolve-ControllerSha $history $run
    $reap = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
        -ControllerRevision $ctrlSha -ReadApi $readApi `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $dispatchNote = ''
    if ($reap.reaped -and $DispatchNext -and $null -ne $reap.state.nextEntry) {
        $dispArgs = @{
            History = $history; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt
            ControllerRevision = $ctrlSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now
        }
        if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
        $dispResult = Invoke-MainValidationQueueDispatch @dispArgs
        if ($dispResult -and $dispResult.dispatched) {
            $dispatchNote = " Dispatched queue-drain for next candidate $($dispResult.targetEntry.revision)."
        }
    }
    $runMainClaims = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
        $_.entryKind -ceq 'main-push' -and
        $_.validationRunId -ceq [string]$ValidationRunId -and $_.validationRunAttempt -ceq [string]$ValidationRunAttempt
    })
    $isQueuedMainDrain = ($run.event -ceq 'workflow_dispatch' -and $runMainClaims.Count -gt 0)
    if ($run.event -cne 'workflow_run' -and !$isQueuedMainDrain) {
        $note = if ($reap.reaped) { "Stalled claim #$($reap.release.claimSeq) was reaped visibly.$dispatchNote" } else { 'Diagnostic or non-workflow_run Main validation observed without writing canonical cohort history.' }
        $summary = "### Main validation observation`n`n$note"
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $existing = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
        $_.cohortRunId -ceq [string]$ValidationRunId -and $_.cohortRunAttempt -ceq [string]$ValidationRunAttempt
    })
    if ($existing.Count -gt 0) {
        $summary = "### Main validation history retained`n`nImmutable cohort history for run $ValidationRunId/$ValidationRunAttempt is already recorded; no prior verdict was rewritten.$dispatchNote"
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    if ($run['conclusion'] -ceq 'success' -and $runMainClaims.Count -eq 0 -and $run.event -ceq 'workflow_run') {
        $queuedEnq = @($history.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
            $_.entryKind -ceq 'main-push' -and $_.triggerEvent -ceq 'workflow_run' -and
            $_.triggerRunId -ceq [string]$ValidationRunId -and $_.triggerRunAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($queuedEnq.Count -gt 0) {
            $summary = "### Main validation candidate durably queued`n`nCandidate ``$($queuedEnq[0].revision)`` was durably queued behind an active cohort during run $ValidationRunId/$ValidationRunAttempt; its cohort will execute via queue-drain without rewriting history."
            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
            return
        }
        $priorObserved = @($history.records | Where-Object {
            $_.Contains('recordType') -and
            (($_.recordType -ceq 'performance-cohort' -and $_.schemaVersion -eq 2 -and $_.revision -ceq $run.head_sha) -or
             ($_.recordType -ceq 'main-qualification' -and $_.revision -ceq $run.head_sha))
        })
        if ($priorObserved.Count -gt 0) {
            $summary = "### Main validation already observed`n`nCandidate ``$($run.head_sha)`` already had durable cohort history; run $ValidationRunId/$ValidationRunAttempt intentionally skipped re-collection without rewriting prior verdicts."
            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
            return
        }
    }
    if ($isQueuedMainDrain -and $run['conclusion'] -ceq 'success') {
        $skippedRelease = @($runMainClaims | Where-Object {
            $seq = [int]$_.claimSeq
            @($history.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and
                [int]$_.claimSeq -eq $seq -and $_.disposition -ceq 'skipped-already-observed'
            }).Count -eq 1
        })
        if ($skippedRelease.Count -eq $runMainClaims.Count) {
            $summary = "### Main validation already observed`n`nQueued main-push candidate was already durably observed; run $ValidationRunId/$ValidationRunAttempt released its claim without rewriting prior verdicts."
            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
            return
        }
    }
    $commit = Publish-TimingUnavailable $run 'Main validation ended before qualification could seal cohort history.' `
        (Join-Path $WorkingDirectory 'unavailable-history.git') $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$isQueuedMainDrain
    $summary = "### Main validation incomplete`n`nBaseline-ineligible unavailable attempt retained: $commit. Candidate qualification remains unavailable.$dispatchNote"
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    return
}

if ($Stage -ceq 'Release') {
    if ($ClaimSeq -le 0) { throw 'Stage Release requires a positive ClaimSeq.' }
    $history = Open-MainValidationHistory 'release-history.git'
    $claims = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and [int]$_.claimSeq -eq $ClaimSeq
    })
    if ($claims.Count -ne 1) { throw "Queue claim #$ClaimSeq not found on ci-health-data." }
    $claim = $claims[0]
    $ctrlSha = Resolve-ControllerSha $history $null
    $effDisposition = if ($Disposition) {
        $Disposition
    } elseif ($QualifyStepOutcome -ceq 'success') {
        if ($claim.entryKind -ceq 'main-push') { 'qualified' } else { 'diagnostic-passed' }
    } elseif ($QualifyStepOutcome -ceq 'cancelled') {
        'cancelled'
    } else {
        'blocked'
    }
    $effReason = if ($Reason) { $Reason } else { "Main validation run $ValidationRunId/$ValidationRunAttempt finished ($effDisposition)." }
    $rel = Complete-MainValidationQueueClaim -History $history -ClaimSeq $ClaimSeq -Disposition $effDisposition `
        -Reason $effReason -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt `
        -ControllerRevision $ctrlSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $dispatchResult = $null
    if ($DispatchNext -and $null -ne $rel.nextEntry) {
        $dispArgs = @{
            History = $history; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt
            ControllerRevision = $ctrlSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now
        }
        if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
        $dispatchResult = Invoke-MainValidationQueueDispatch @dispArgs
    }
    $releaseOut = [ordered]@{
        claimSeq = $ClaimSeq; released = $rel.released; disposition = $effDisposition
        nextDispatched = [bool]($dispatchResult -and $dispatchResult.dispatched)
        nextEntry = if ($rel.nextEntry) { [ordered]@{ entryKind = $rel.nextEntry.entryKind; entryId = $rel.nextEntry.entryId; revision = $rel.nextEntry.revision } } else { $null }
    }
    $releaseOut | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'release.json') -Encoding utf8NoBOM
    $rel.state | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'queue-status.json') -Encoding utf8NoBOM
    $summary = Format-MainValidationQueueSummary $rel.state
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    return
}

if ($Stage -ceq 'Plan') {
    $planHistoryRef = $null
    try {
    $isTrustedMainController = ($ControllerRef -ceq 'refs/heads/main')

    # Mode 1: Read-only queue-status inspection.
    if ($TriggerEvent -ceq 'workflow_dispatch' -and $DispatchMode -ceq 'queue-status') {
        $history = Open-MainValidationHistory 'plan-status-history.git'
        $planHistoryRef = $history
        $state = Get-MainValidationQueueState -History $history -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $planOut = [ordered]@{
            collect = $false; authority = 'diagnostic-manual'; candidateRevision = ''; sourceBranch = ''
            ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'status-only'
            reason = 'Read-only Main validation queue status snapshot.'
        }
        Write-MainValidationQueueOutputs $planOut $state
        return
    }

    # Mode 2: Explicit queue-drain on trusted main controller.
    if ($TriggerEvent -ceq 'workflow_dispatch' -and $DispatchMode -ceq 'queue-drain') {
        if (!$isTrustedMainController) {
            throw 'Queue drain can only execute from the trusted main branch controller (refs/heads/main).'
        }
        $history = Open-MainValidationHistory 'plan-drain-history.git'
        $planHistoryRef = $history
        $ctrlSha = Resolve-ControllerSha $history $null
        $null = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
            -ControllerRevision $ctrlSha -ReadApi $readApi -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $state = Get-MainValidationQueueState -History $history -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        if ($null -ne $state.activeClaim -or $null -eq $state.nextEntry) {
            $qState = if ($null -ne $state.activeClaim) { 'busy' } else { 'idle' }
            $planOut = [ordered]@{
                collect = $false; authority = 'trusted-main-push'; candidateRevision = ''; sourceBranch = 'main'
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = $qState
                reason = if ($qState -ceq 'busy') { "Active claim #$($state.activeClaim.claimSeq) is already executing." } else { 'Queue is idle.' }
            }
            Write-MainValidationQueueOutputs $planOut $state
            return
        }
        $next = $state.nextEntry
        if ($next.entryKind -ceq 'main-push') {
            $nextCiId = [long]$next.ciRunId; $nextCiAtt = [int]$next.ciRunAttempt
            $lowerTierCi = $null
            try {
                $lciArgs = Get-LowerTierCheckArgs $next.revision $nextCiId $nextCiAtt 'lower-tier-ci'
                $lowerTierCi = Assert-LowerTierCiAcceptance @lciArgs
            } catch {
                $admitErr = "Queued main-push candidate $($next.revision) (CI $nextCiId/$nextCiAtt) failed re-authentication during drain: $($_.Exception.Message)"
                $null = Add-MainValidationQueueIncident -History $history -IncidentKind 'admission-failed' -EntryKind 'main-push' `
                    -Revision $next.revision -RunId $ValidationRunId -RunAttempt $ValidationRunAttempt -ControllerRevision $ctrlSha -Reason $admitErr -Now $Now
                $blockedClaim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                    -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
                    -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
                if ($blockedClaim.claimed) {
                    $relBlocked = Complete-MainValidationQueueClaim -History $history -ClaimSeq $blockedClaim.claim.claimSeq -Disposition 'blocked' `
                        -Reason $admitErr -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt -ControllerRevision $ctrlSha `
                        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
                    if ($DispatchNext -and $null -ne $relBlocked.nextEntry) {
                        $dispArgs = @{ History = $history; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt; ControllerRevision = $ctrlSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now }
                        if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
                        $null = Invoke-MainValidationQueueDispatch @dispArgs
                    }
                }
                throw $admitErr
            }
            $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
                -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
            if (!$claim.claimed) {
                $planOut = [ordered]@{
                    collect = $false; authority = 'trusted-main-push'; candidateRevision = $next.revision; sourceBranch = 'main'
                    ciRunId = $next.ciRunId; ciRunAttempt = $next.ciRunAttempt; claimSeq = $null; queueState = 'queued'; reason = $claim.reason
                }
                Write-MainValidationQueueOutputs $planOut $claim.state
                return
            }
            try {
                & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $next.revision `
                    -CiRunId $nextCiId -CiRunAttempt $nextCiAtt `
                    -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
                    -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
                    -PublishPlan:$PublishPlan -InitializeBootstrap:$InitializeBootstrap -AllowQueuedMainDispatch `
                    -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
            } catch {
                $null = Complete-MainValidationQueueClaim -History $history -ClaimSeq $claim.claim.claimSeq -Disposition 'failed' `
                    -Reason "Plan failed after claiming slot: $($_.Exception.Message)" -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt `
                    -ControllerRevision $ctrlSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
                throw
            }
            $plan = Get-Content -LiteralPath (Join-Path $WorkingDirectory 'plan.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
            if (!$plan.collect) {
                $null = Complete-MainValidationQueueClaim -History $history -ClaimSeq $claim.claim.claimSeq -Disposition 'skipped-already-observed' `
                    -Reason $plan.reason -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt `
                    -ControllerRevision $ctrlSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
                $plan.claimSeq = $null; $plan.queueState = 'already-observed'
            } else {
                $plan.claimSeq = [int]$claim.claim.claimSeq; $plan.queueState = 'claimed'
            }
            $plan.authority = 'trusted-main-push'; $plan.candidateRevision = $next.revision; $plan.sourceBranch = 'main'
            $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
            Write-MainValidationQueueOutputs $plan $claim.state
            return
        }

        # Draining a deferred diagnostic entry (ONLY reached when pendingMain is empty!).
        $diagClaim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
            -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
            -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
        if (!$diagClaim.claimed) {
            $planOut = [ordered]@{
                collect = $false; authority = $next.entryKind; candidateRevision = $next.revision; sourceBranch = $next.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'deferred-behind-main'; reason = $diagClaim.reason
            }
            Write-MainValidationQueueOutputs $planOut $diagClaim.state
            return
        }
        $planOut = [ordered]@{
            collect = $true; authority = $next.entryKind; candidateRevision = $next.revision; sourceBranch = $next.sourceBranch
            ciRunId = ''; ciRunAttempt = ''; claimSeq = [int]$diagClaim.claim.claimSeq; queueState = 'claimed'
            reason = "Draining deferred $($next.entryKind) diagnostic validation after main queue emptied."
        }
        Write-MainValidationQueueOutputs $planOut $diagClaim.state
        return
    }

    # Mode 3: Diagnostic nightly (schedule) or diagnostic manual (workflow_dispatch diagnostic-manual).
    $isDiagPlan = ($TriggerEvent -ceq 'schedule') -or ($TriggerEvent -ceq 'workflow_dispatch' -and $DispatchMode -ceq 'diagnostic-manual') -or ($Authority -cin @('diagnostic-nightly', 'diagnostic-manual'))
    if ($isDiagPlan) {
        $effAuthority = if ($TriggerEvent -ceq 'schedule') { 'diagnostic-nightly' } else { 'diagnostic-manual' }
        $resolveArgs = @{ Authority = $effAuthority; DefaultBranch = ($ControllerRef -creplace '^refs/heads/', '') }
        if ($TargetRef) { $resolveArgs.TargetRef = $TargetRef }
        if ($Revision) { $resolveArgs.Revision = $Revision }
        if ($SourceGitDirectory) { $resolveArgs.GitDirectory = $SourceGitDirectory } else { $resolveArgs.ReadApi = $readApi }
        $target = Resolve-MainValidationTarget @resolveArgs

        $policyArgs = @{ Revision = $target.revision }
        if ($SourceGitDirectory) { $policyArgs.GitDirectory = $SourceGitDirectory } else { $policyArgs.ReadApi = $readApi }
        $srcPolicies = Get-MainValidationSourcePolicies @policyArgs
        if ($srcPolicies.acceptance -cne 'ci-two-tier-v2') {
            throw 'Unified diagnostic Main validation requires a ci-two-tier-v2 candidate source.'
        }

        if ($UseQueue -and $isTrustedMainController) {
            $history = Open-MainValidationHistory 'plan-diag-history.git'
            $planHistoryRef = $history
            $ctrlSha = Resolve-ControllerSha $history $null
            $null = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
                -ControllerRevision $ctrlSha -ReadApi $readApi -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
            $enq = Add-MainValidationQueueEntry -History $history -EntryKind $effAuthority -Revision $target.revision `
                -SourceBranch $target.sourceBranch -TriggerEvent $TriggerEvent -TriggerRunId $ValidationRunId -TriggerRunAttempt $ValidationRunAttempt `
                -ControllerRevision $ctrlSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
            $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                -ValidationEvent $TriggerEvent -ControllerRevision $ctrlSha -ExpectedEntryId $enq.record.entryId `
                -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
            if (!$claim.claimed) {
                if ($null -eq $claim.activeClaim -and $null -ne $claim.nextEntry -and $DispatchNext) {
                    $dispArgs = @{ History = $history; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt; ControllerRevision = $ctrlSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now }
                    if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
                    $null = Invoke-MainValidationQueueDispatch @dispArgs
                }
                $planOut = [ordered]@{
                    collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                    ciRunId = ''; ciRunAttempt = ''; claimSeq = $null
                    queueState = if ($claim.deferredBehindMain) { 'deferred-behind-main' } else { 'queued' }
                    reason = $claim.reason
                }
                Write-MainValidationQueueOutputs $planOut $claim.state 'Diagnostic run deferred without cancelling, preempting, or displacing main-push candidates.'
                return
            }
            $planOut = [ordered]@{
                collect = $true; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = [int]$claim.claim.claimSeq; queueState = 'claimed'
                reason = "Claimed single active cohort slot for strictly diagnostic $effAuthority validation (non-publishing, no reference authority)."
            }
            Write-MainValidationQueueOutputs $planOut $claim.state
            return
        }

        # Non-main branch read-only diagnostic: NEVER writes to ci-health-data, NEVER overlaps/preempts main queue!
        $roHistory = Open-MainValidationHistory 'plan-diag-ro-history.git' -SkipMainContext
        $roState = Get-MainValidationQueueState -History $roHistory -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        if ($null -ne $roState.activeClaim -or $roState.mainBacklogDepth -gt 0) {
            $planOut = [ordered]@{
                collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'deferred-behind-main'
                reason = 'Main validation queue is active or has pending main-push candidates; read-only branch diagnostic will not overlap or preempt main.'
            }
            Write-MainValidationQueueOutputs $planOut $roState
            return
        }
        $planOut = [ordered]@{
            collect = $true; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
            ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'diagnostic-readonly'
            reason = "Read-only diagnostic $effAuthority validation (zero ci-health-data writes, non-publishing)."
        }
        Write-MainValidationQueueOutputs $planOut $roState
        return
    }

    # Mode 4: Authoritative main-push workflow_run.
    if (!$Revision -or $CiRunId -le 0 -or $CiRunAttempt -le 0) {
        throw "Stage 'Plan' for main-push requires Revision, CiRunId and CiRunAttempt."
    }
    $lciArgs = Get-LowerTierCheckArgs $Revision $CiRunId $CiRunAttempt 'lower-tier-ci'
    $lowerTierCi = Assert-LowerTierCiAcceptance @lciArgs

    if (!$UseQueue) {
        & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $Revision `
            -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
            -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
            -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
            -PublishPlan:$PublishPlan -InitializeBootstrap:$InitializeBootstrap `
            -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
        $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
        return
    }

    $history = Open-MainValidationHistory 'plan-queue-history.git'
    $planHistoryRef = $history
    $ctrlSha = Resolve-ControllerSha $history $null
    $null = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
        -ControllerRevision $ctrlSha -ReadApi $readApi -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now

    $alreadyObserved = @($history.records | Where-Object {
        $_.Contains('recordType') -and
        (($_.recordType -ceq 'performance-cohort' -and $_.schemaVersion -eq 2 -and $_.revision -ceq $Revision) -or
         ($_.recordType -ceq 'main-qualification' -and $_.revision -ceq $Revision))
    })
    if ($alreadyObserved.Count -gt 0) {
        $stateObs = Get-MainValidationQueueState -History $history -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $planObs = [ordered]@{
            collect = $false; authority = 'trusted-main-push'; candidateRevision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt; claimSeq = $null; queueState = 'already-observed'
            reason = 'Already durably observed; no retry-until-green.'
        }
        $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
        Write-MainValidationQueueOutputs $planObs $stateObs
        return
    }

    $enq = Add-MainValidationQueueEntry -History $history -EntryKind 'main-push' -Revision $Revision `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId $ValidationRunId -TriggerRunAttempt $ValidationRunAttempt `
        -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt -ControllerRevision $ctrlSha `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
        -ValidationEvent 'workflow_run' -ControllerRevision $ctrlSha -ExpectedEntryId $enq.record.entryId `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now

    $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
    if (!$claim.claimed) {
        if ($null -eq $claim.activeClaim -and $null -ne $claim.nextEntry -and $DispatchNext) {
            $dispArgs = @{ History = $history; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt; ControllerRevision = $ctrlSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now }
            if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
            $null = Invoke-MainValidationQueueDispatch @dispArgs
        }
        $planQueued = [ordered]@{
            collect = $false; authority = 'trusted-main-push'; candidateRevision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt; claimSeq = $null; queueState = 'queued'
            reason = $claim.reason
        }
        Write-MainValidationQueueOutputs $planQueued $claim.state
        return
    }

    try {
        & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $Revision `
            -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
            -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
            -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
            -PublishPlan:$PublishPlan -InitializeBootstrap:$InitializeBootstrap `
            -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    } catch {
        $null = Complete-MainValidationQueueClaim -History $history -ClaimSeq $claim.claim.claimSeq -Disposition 'failed' `
            -Reason "Plan failed after claiming slot: $($_.Exception.Message)" -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt `
            -ControllerRevision $ctrlSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        throw
    }
    $plan = Get-Content -LiteralPath (Join-Path $WorkingDirectory 'plan.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
    $plan.authority = 'trusted-main-push'; $plan.candidateRevision = $Revision; $plan.sourceBranch = 'main'
    $plan.claimSeq = [int]$claim.claim.claimSeq; $plan.queueState = 'claimed'
    Write-MainValidationQueueOutputs $plan $claim.state
    return
    } catch {
        $errMsg = $_.Exception.Message
        $errState = if ($null -ne $planHistoryRef) {
            try { Get-MainValidationQueueState -History $planHistoryRef -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now } catch { $null }
        } else { $null }
        $errPlan = [ordered]@{
            collect = $false; authority = $Authority; candidateRevision = if ($Revision) { $Revision } else { '' }
            sourceBranch = $SourceBranch; ciRunId = if ($CiRunId -gt 0) { [string]$CiRunId } else { '' }
            ciRunAttempt = if ($CiRunAttempt -gt 0) { [string]$CiRunAttempt } else { '' }
            claimSeq = $null; queueState = 'admission-failed'; error = $errMsg
        }
        Write-MainValidationQueueOutputs $errPlan $errState "### Main validation admission / planning FAILED`n`n$([Net.WebUtility]::HtmlEncode($errMsg))"
        throw
    }
}

if ($Stage -ceq 'Decision') {
    if (!$Revision) { throw "Stage 'Decision' requires Revision." }
    if ($Authority -cin @('diagnostic-nightly', 'diagnostic-manual')) {
        $cohortArgs = @{
            Stage = 'Summarize'; Revision = $Revision
            CohortRunId = $ValidationRunId; CohortRunAttempt = $ValidationRunAttempt
            WorkingDirectory = $WorkingDirectory; RichScale = $true; ApprovedPolicyVersion = $ApprovedPolicyVersion
            DiagnosticMode = $Authority; HistoryRemote = $HistoryRemote; AllowLocalFixture = [bool]$AllowLocalFixture
        }
        if ($SourceGitDirectory) { $cohortArgs.SourceGitDirectory = $SourceGitDirectory }
        & "$PSScriptRoot\Invoke-NonUiCohort.ps1" @cohortArgs
        return
    }
    if ($CiRunId -le 0 -or $CiRunAttempt -le 0) {
        throw "Stage 'Decision' for trusted-main-push requires CiRunId and CiRunAttempt."
    }
    $lciArgs = Get-LowerTierCheckArgs $Revision $CiRunId $CiRunAttempt 'lower-tier-ci'
    $null = Assert-LowerTierCiAcceptance @lciArgs
    & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $Revision `
        -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
        -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
        -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
        -PublishDecision:$PublishDecision -AllowQueuedMainDispatch:($ClaimSeq -gt 0) `
        -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    return
}

# Stage -ceq 'Qualify'
if (!$Revision) { throw "Stage 'Qualify' requires Revision." }
$isDiagQualify = $Authority -cin @('diagnostic-nightly', 'diagnostic-manual')
$collection = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
$jobPages = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
$jobs = @($jobPages | ForEach-Object { $_.jobs })
$artifactPages = Invoke-HealthApi "actions/runs/$ValidationRunId/artifacts?per_page=100" @('--paginate', '--slurp')
$artifacts = @($artifactPages | ForEach-Object { $_.artifacts })

$lowerTierCi = $null
$sourcePolicies = $null
$queueClaim = $null
$queueEnqueue = $null
$isQueuedDispatch = $false

if ($isDiagQualify) {
    $allowedDiagEvents = if ($Authority -ceq 'diagnostic-nightly') { @('schedule', 'workflow_dispatch') } else { @('workflow_dispatch') }
    if ($collection.id -ne $ValidationRunId -or $collection.run_attempt -ne $ValidationRunAttempt -or
        $collection.path -cne $MainValidationWorkflowPath -or $collection.event -cnotin $allowedDiagEvents -or
        $collection.head_repository.full_name -cne $FilesystemHealthRepository) {
        throw "Diagnostic $Authority validation requires an authenticated Main validation run."
    }
    $policyArgs = @{ Revision = $Revision }
    if ($SourceGitDirectory) { $policyArgs.GitDirectory = $SourceGitDirectory } else { $policyArgs.ReadApi = $readApi }
    $sourcePolicies = Get-MainValidationSourcePolicies @policyArgs
    if ($ClaimSeq -gt 0) {
        $diagHist = Open-MainValidationHistory 'diag-claim-history.git' -SkipMainContext
        $matchedClaims = @($diagHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and [int]$_.claimSeq -eq $ClaimSeq -and
            $_.entryKind -ceq $Authority -and $_.revision -ceq $Revision -and
            $_.validationRunId -ceq [string]$ValidationRunId -and $_.validationRunAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($matchedClaims.Count -ne 1) { throw "Diagnostic validation claim #$ClaimSeq could not be verified on ci-health-data." }
        $queueClaim = $matchedClaims[0]
        $matchedEnqueues = @($diagHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and (Get-MainValidationQueuePath $_) -ceq $queueClaim.enqueuePath
        })
        if ($matchedEnqueues.Count -ne 1) { throw "Diagnostic validation enqueue for claim #$ClaimSeq is missing." }
        $queueEnqueue = $matchedEnqueues[0]
    }
    if ($Authority -ceq 'diagnostic-nightly' -and $collection.event -ceq 'workflow_dispatch' -and !$queueClaim) {
        throw 'Queue-drained diagnostic-nightly validation requires its durable diagnostic-nightly queue claim.'
    }
} else {
    if ($CiRunId -le 0 -or $CiRunAttempt -le 0) {
        throw "Stage 'Qualify' for trusted-main-push requires Revision, CiRunId and CiRunAttempt."
    }
    $lciArgs = Get-LowerTierCheckArgs $Revision $CiRunId $CiRunAttempt 'lower-tier-ci'
    $lowerTierCi = Assert-LowerTierCiAcceptance @lciArgs
    $sourcePolicies = $lowerTierCi.sourcePolicies

    if ($collection.id -ne $ValidationRunId -or $collection.run_attempt -ne $ValidationRunAttempt -or
        $collection.path -cne $MainValidationWorkflowPath -or
        $collection.head_repository.full_name -cne $FilesystemHealthRepository) {
        throw 'Only an authenticated Main validation attempt can issue authoritative qualification.'
    }
    $isQueuedDispatch = $collection.event -ceq 'workflow_dispatch'
    if ($collection.event -cne 'workflow_run') {
        if (!$isQueuedDispatch -or ($collection.Contains('head_branch') -and $collection.head_branch -cne 'main')) {
            throw 'Only an authenticated Main validation workflow_run or queued main workflow_dispatch attempt can issue authoritative qualification.'
        }
    }
    if ($isQueuedDispatch -or $ClaimSeq -gt 0) {
        $qHist = Open-MainValidationHistory 'qualify-claim-history.git'
        $matchedClaims = @($qHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
            $_.entryKind -ceq 'main-push' -and $_.authority -ceq 'trusted-main-push' -and
            $_.revision -ceq $Revision -and $_.ciRunId -ceq [string]$CiRunId -and $_.ciRunAttempt -ceq [string]$CiRunAttempt -and
            $_.validationRunId -ceq [string]$ValidationRunId -and $_.validationRunAttempt -ceq [string]$ValidationRunAttempt -and
            ($ClaimSeq -le 0 -or [int]$_.claimSeq -eq $ClaimSeq)
        })
        if ($matchedClaims.Count -ne 1) {
            throw 'Queued or claimed authoritative qualification lacks its uniquely durable trusted-main-push queue claim on ci-health-data.'
        }
        $queueClaim = $matchedClaims[0]
        $matchedEnqueues = @($qHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
            (Get-MainValidationQueuePath $_) -ceq $queueClaim.enqueuePath -and $_.triggerEvent -ceq 'workflow_run'
        })
        if ($matchedEnqueues.Count -ne 1) {
            throw 'Queued authoritative qualification lacks its original workflow_run enqueue record on ci-health-data.'
        }
        $queueEnqueue = $matchedEnqueues[0]
    }
    Assert-TimingAutomation $collection $ValidationRunId $ValidationRunAttempt -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$isQueuedDispatch
}

$blockingErrors = [Collections.Generic.List[string]]::new()

# 1. Verify higher-tier 10,001-Person graph test ran once and passed.
$higherTierGraph = $null
try {
    $htgArgs = @{
        Revision = $Revision; ValidationRunId = $ValidationRunId; ValidationRunAttempt = $ValidationRunAttempt
        Jobs = $jobs; Artifacts = $artifacts; Collection = $collection
        WorkingDirectory = (Join-Path $WorkingDirectory 'higher-tier-graph')
        ReadApi = $readApi; DownloadArtifact = $DownloadArtifact
    }
    if ($SourceGitDirectory) { $htgArgs.GitDirectory = $SourceGitDirectory }
    $higherTierGraph = Read-HigherTierGraphEvidence @htgArgs
} catch {
    $blockingErrors.Add("Higher-tier graph check failed: $($_.Exception.Message)")
}

# 2. For diagnostic mode, locate/download three-sample decision artifact if not explicitly supplied.
$diagDecisionRecord = $null
$resolvedDiagDecisionPath = $DiagnosticDecisionPath
if ($isDiagQualify -and !$resolvedDiagDecisionPath) {
    $decArtName = "main-validation-decision-$ValidationRunId-$ValidationRunAttempt"
    $decArts = @($artifacts | Where-Object {
        $_.name -ceq $decArtName -and !$_.expired -and
        $_.workflow_run.id -eq $ValidationRunId -and $_.workflow_run.head_sha -ceq $collection.head_sha
    })
    if ($decArts.Count -eq 1) {
        $decDownloadDir = Join-Path $WorkingDirectory 'downloaded-decision'
        if (Test-Path -LiteralPath $decDownloadDir) { Remove-Item -LiteralPath $decDownloadDir -Recurse -Force }
        & $DownloadArtifact $FilesystemHealthRepository ([string]$decArts[0].id) $decDownloadDir
        foreach ($entry in @(Get-ChildItem -LiteralPath $decDownloadDir -Recurse -Force)) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Diagnostic decision artifact must not contain filesystem links.'
            }
        }
        $candidatePath = Join-Path $decDownloadDir 'record.json'
        if (Test-Path -LiteralPath $candidatePath -PathType Leaf) {
            $resolvedDiagDecisionPath = $candidatePath
        }
    }
}
if ($isDiagQualify) {
    if ($resolvedDiagDecisionPath -and (Test-Path -LiteralPath $resolvedDiagDecisionPath -PathType Leaf)) {
        $diagDecisionRecord = Get-Content -LiteralPath $resolvedDiagDecisionPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    } else {
        $blockingErrors.Add('Missing, expired or mismatched diagnostic three-sample decision artifact.')
    }
}

# 3. Evaluate complete cohort (immutable publish for trusted-main-push; strictly read-only for diagnostic).
$sampleJobs = @($jobs | Where-Object {
    $_.name -cmatch '(^| / )(Non-UI cohort sample|Rich cohort (prefix|tail|union)) \([1-9][0-9]*\)$'
})
$executedSampleJobs = @($sampleJobs | Where-Object { $_.conclusion -cne 'skipped' })
$cohortWorkDir = Join-Path $WorkingDirectory 'cohort'
$cohortRecord = $null
if ($executedSampleJobs.Count -gt 0) {
    try {
        if ($isDiagQualify) {
            $diagCohortArgs = @{
                Stage = 'Summarize'; Revision = $Revision
                CohortRunId = $ValidationRunId; CohortRunAttempt = $ValidationRunAttempt
                WorkingDirectory = $cohortWorkDir; RichScale = $true; ApprovedPolicyVersion = $ApprovedPolicyVersion
                DiagnosticMode = $Authority; HistoryRemote = $HistoryRemote; AllowLocalFixture = [bool]$AllowLocalFixture
            }
            if ($resolvedDiagDecisionPath) { $diagCohortArgs.DiagnosticDecisionPath = $resolvedDiagDecisionPath }
            if ($SourceGitDirectory) { $diagCohortArgs.SourceGitDirectory = $SourceGitDirectory }
            & "$PSScriptRoot\Invoke-NonUiCohort.ps1" @diagCohortArgs
        } else {
            & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $Revision `
                -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
                -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
                -WorkingDirectory $cohortWorkDir -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
                -Publish:$Publish -TerminalControllerJob $MainValidationQualifyJobName `
                -AllowQueuedMainDispatch:$isQueuedDispatch `
                -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
        }
    } catch {
        $blockingErrors.Add("Cohort evaluation failed: $($_.Exception.Message)")
    }
    $cohortRecordPath = Join-Path $cohortWorkDir 'record.json'
    if (Test-Path -LiteralPath $cohortRecordPath -PathType Leaf) {
        $cohortRecord = Get-Content -LiteralPath $cohortRecordPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    }
} else {
    $blockingErrors.Add('No higher-tier cohort samples executed; validation requires three complete samples (or five after extension).')
}

# 4. Verify controller jobs (plan, decision) and absence of unexpected non-terminal failures.
foreach ($requiredController in @('plan', 'decision')) {
    $matched = @($jobs | Where-Object { $_.name -ceq $requiredController })
    if ($matched.Count -ne 1 -or $matched[0].status -cne 'completed' -or $matched[0].conclusion -cne 'success') {
        $blockingErrors.Add("Required Main validation controller job '$requiredController' did not complete successfully.")
    }
}
foreach ($job in $jobs) {
    if ($job.name -ceq $MainValidationQualifyJobName) { continue }
    if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
        $blockingErrors.Add("Main validation job '$($job.name)' did not succeed ($($job.status)/$($job.conclusion)).")
    }
}

if ($cohortRecord) {
    if ($cohortRecord.validation -cne 'success' -or $cohortRecord.richScaleAcceptance -cne 'complete' -or
        $cohortRecord.unexpectedExecutions -or
        ($cohortRecord.Contains('sourcePolicyCompatible') -and !$cohortRecord.sourcePolicyCompatible) -or
        !$cohortRecord.Contains('timingEvaluation') -or $cohortRecord.timingEvaluation.blocking) {
        $blockingErrors.Add("Complete cohort did not pass policy acceptance (validation=$($cohortRecord.validation), blocking=$($cohortRecord.timingEvaluation.blocking)).")
    }
}

if ($blockingErrors.Count -gt 0) {
    $status = [ordered]@{
        qualified = $false; authoritative = $false; productionQualified = $false; authority = $Authority
        revision = $Revision; validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
        ciRunId = if ($CiRunId -gt 0) { [string]$CiRunId } else { $null }
        ciRunAttempt = if ($CiRunAttempt -gt 0) { [string]$CiRunAttempt } else { $null }
        errors = @($blockingErrors.ToArray())
        observedAt = [DateTimeOffset]::UtcNow.ToString('O')
    }
    $status | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification-status.json') -Encoding utf8NoBOM
    $summary = @(
        '### Main validation qualification BLOCKED'
        ''
        "Candidate ``$Revision`` ($Authority) did NOT pass; no qualification record was issued."
        ''
        foreach ($err in $blockingErrors) { "- $([Net.WebUtility]::HtmlEncode($err))" }
    ) -join "`n"
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    throw ($blockingErrors -join "`n")
}

# 5a. Diagnostic mode: emit verifiable non-publishing diagnostic-validation record; write ZERO commits to ci-health-data!
if ($isDiagQualify) {
    $diagArgs = @{
        LowerTierCi = $null
        HigherTierGraph = $higherTierGraph
        CohortRecord = $cohortRecord
        CohortDecisionRecord = $diagDecisionRecord
        CohortCommit = $null
        Collection = $collection
        ControllerRevision = $collection.head_sha
        Authority = $Authority
        SourcePolicies = $sourcePolicies
        SourceBranch = $SourceBranch
    }
    if ($queueClaim -and $queueEnqueue) {
        $diagArgs.QueueClaim = $queueClaim
        $diagArgs.QueueEnqueue = $queueEnqueue
    }
    $diagRecord = New-MainQualificationRecord @diagArgs
    $diagJson = $diagRecord | ConvertTo-Json -Depth 30
    $diagJson | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification.json') -Encoding utf8NoBOM
    $diagJson | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'diagnostic-validation.json') -Encoding utf8NoBOM
    $summary = Format-MainQualificationSummary $diagRecord 'diagnostic artifact only (zero ci-health-data qualification or reference writes)'
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    return
}

# 5b. Authoritative main-push: bind exact durable cohort commit, decision, bootstrap, queue claim and publish durable main-qualification!
$finalHistory = Open-MainValidationHistory 'qualify-history.git'
$savedCohorts = @($finalHistory.records | Where-Object {
    $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
    $_.revision -ceq $Revision -and $_.cohortRunId -ceq [string]$ValidationRunId -and $_.cohortRunAttempt -ceq [string]$ValidationRunAttempt
})
$savedDecisions = @($finalHistory.records | Where-Object {
    $_.Contains('recordType') -and $_.recordType -ceq 'timing-decision' -and
    $_.revision -ceq $Revision -and $_.cohortRunId -ceq [string]$ValidationRunId -and $_.cohortRunAttempt -ceq [string]$ValidationRunAttempt
})
if ($savedDecisions.Count -ne 1) {
    throw 'Authoritative qualification requires its preserved three-sample timing-decision on ci-health-data.'
}
$authoritativeCohort = if ($Publish) {
    if ($savedCohorts.Count -ne 1) { throw 'Published performance-cohort record is missing from ci-health-data.' }
    $savedCohorts[0]
} else { $cohortRecord }

$cohortPath = Get-NonUiCohortPath $authoritativeCohort
$cohortCommit = if ($Publish) {
    (Invoke-HealthGit $finalHistory.directory @('log', '-n', '1', '--format=%H', $finalHistory.tip, '--', $cohortPath)).Trim()
} else { $finalHistory.tip }
$bootstrapRev = Get-TimingBootstrap $finalHistory -PolicyVersion $ApprovedPolicyVersion

$qualArgs = @{
    LowerTierCi = $lowerTierCi; HigherTierGraph = $higherTierGraph
    CohortRecord = $authoritativeCohort; CohortDecisionRecord = $savedDecisions[0]; CohortCommit = $cohortCommit
    Collection = $collection; ControllerRevision = $collection.head_sha; Authority = 'trusted-main-push'
    SourcePolicies = $lowerTierCi.sourcePolicies; MainRevision = $finalHistory.mainRevision
    BootstrapRevision = $bootstrapRev; HistorySnapshot = $finalHistory.tip
}
if ($queueClaim -and $queueEnqueue) {
    $qualArgs.QueueClaim = $queueClaim
    $qualArgs.QueueEnqueue = $queueEnqueue
}
$qualRecord = New-MainQualificationRecord @qualArgs

$publication = 'read-only qualification preview'
if ($Publish) {
    $qualCommit = Publish-HealthRecord $finalHistory $qualRecord
    $publication = "durable ci-health-data commit $qualCommit ($(Get-MainQualificationPath $qualRecord))"
    Assert-SingleMainQualificationInHistory -History $finalHistory -Record $qualRecord
}

$qualRecord | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification.json') -Encoding utf8NoBOM
$summary = Format-MainQualificationSummary $qualRecord $publication
$summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
