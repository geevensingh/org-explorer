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
    [ValidateRange(0, [int]::MaxValue)][int]$PlanRunAttempt = 0,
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

$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
foreach ($_dep in @('LaneHealth.ps1', 'MainValidation.ps1', 'MainValidationQueue.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($null -eq $_ol -or $_ol.Value[$_dep] -cne $_depPath) {
        . $_depPath
        $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
    }
}

New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
$readApi = { param($Endpoint, $Paginate) Invoke-MainValidationApi $Endpoint $Paginate }

function Open-MainValidationHistory([string]$SubDir, [switch]$SkipMainContext) {
    $history = Open-HealthHistory (Join-Path $WorkingDirectory $SubDir) $HistoryRemote `
        -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    if (!$SkipMainContext) { Set-TimingMainContext $history }
    return $history
}

function Write-MainValidationQueueOutputs([Collections.IDictionary]$PlanObj, [Collections.IDictionary]$QueueState, [string]$ExtraNote = '') {
    if (!$PlanObj.Contains('planRunAttempt') -or [string]::IsNullOrWhiteSpace([string]$PlanObj.planRunAttempt)) {
        $PlanObj.planRunAttempt = [string]$ValidationRunAttempt
    }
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

function Invoke-MainValidationDispatchIfRequested {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][string]$ControllerSha,
        [switch]$CheckLiveDiagnostic
    )
    if (!$DispatchNext) { return $null }
    $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($null -ne $state.activeClaim -or $null -eq $state.nextEntry) { return $null }
    if ($CheckLiveDiagnostic) {
        $liveDiag = Get-LiveDiagnosticMainValidationRun -CurrentRunId $ValidationRunId -ReadApi $readApi
        if ($null -ne $liveDiag) { return $null }
    }
    $dispArgs = @{
        History = $History; RunId = $ValidationRunId; RunAttempt = $ValidationRunAttempt
        ControllerRevision = $ControllerSha; MainCapacity = $MainCapacity; DiagnosticCapacity = $DiagnosticCapacity; Now = $Now
    }
    if ($DispatchWorkflow) { $dispArgs.DispatchWorkflow = $DispatchWorkflow }
    return Invoke-MainValidationQueueDispatch @dispArgs
}

function Complete-AndDispatchMainValidationClaim {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ClaimSeq,
        [Parameter(Mandatory)][string]$Disposition,
        [Parameter(Mandatory)][string]$Reason,
        [Parameter(Mandatory)][string]$ControllerSha,
        [switch]$PreserveCallerError
    )
    $rel = Complete-MainValidationQueueClaim -History $History -ClaimSeq $ClaimSeq -Disposition $Disposition `
        -Reason $Reason -ReleasedByRunId $ValidationRunId -ReleasedByRunAttempt $ValidationRunAttempt `
        -ControllerRevision $ControllerSha -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $dispatchResult = $null
    $dispatchError = $null
    if ($DispatchNext -and $null -ne $rel.nextEntry) {
        try {
            $dispatchResult = Invoke-MainValidationDispatchIfRequested -History $History -ControllerSha $ControllerSha -CheckLiveDiagnostic
        } catch {
            if ($PreserveCallerError) { $dispatchError = $_.Exception.Message } else { throw }
        }
    }
    return [ordered]@{ release = $rel; dispatch = $dispatchResult; dispatchError = $dispatchError }
}

function Invoke-MainValidationPlanClaimedMainPush {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][Collections.IDictionary]$ClaimResult,
        [Parameter(Mandatory)][string]$CandidateRevision,
        [Parameter(Mandatory)][long]$TargetCiRunId,
        [Parameter(Mandatory)][int]$TargetCiRunAttempt,
        [Parameter(Mandatory)][Collections.IDictionary]$LowerTierCi,
        [Parameter(Mandatory)][string]$ControllerSha,
        [switch]$AllowQueuedMainDispatch
    )
    try {
        & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $CandidateRevision `
            -CiRunId $TargetCiRunId -CiRunAttempt $TargetCiRunAttempt `
            -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
            -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
            -PublishPlan:$PublishPlan -InitializeBootstrap:$InitializeBootstrap `
            -AllowQueuedMainDispatch:$AllowQueuedMainDispatch `
            -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    } catch {
        $planErr = $_
        $relRes = Complete-AndDispatchMainValidationClaim -History $History -ClaimSeq $ClaimResult.claim.claimSeq `
            -Disposition 'failed' -Reason "Plan failed after claiming slot: $($planErr.Exception.Message)" `
            -ControllerSha $ControllerSha -PreserveCallerError
        if ($relRes.dispatchError) {
            throw "$($planErr.Exception.Message) (Queue dispatch after claim release also failed: $($relRes.dispatchError))"
        }
        throw
    }

    $plan = Get-Content -LiteralPath (Join-Path $WorkingDirectory 'plan.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
    $queueStateForOutput = $ClaimResult.state
    if (!$plan.collect) {
        $relRes = Complete-AndDispatchMainValidationClaim -History $History -ClaimSeq $ClaimResult.claim.claimSeq `
            -Disposition 'skipped-already-observed' -Reason $plan.reason -ControllerSha $ControllerSha
        $plan.claimSeq = $null
        $plan.queueState = 'already-observed'
        $queueStateForOutput = $relRes.release.state
    } else {
        $plan.claimSeq = [int]$ClaimResult.claim.claimSeq
        $plan.queueState = 'claimed'
    }
    $plan.authority = 'trusted-main-push'
    $plan.candidateRevision = $CandidateRevision
    $plan.sourceBranch = 'main'
    $LowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
    Write-MainValidationQueueOutputs $plan $queueStateForOutput
}

function Seal-CompletedClaimObservationBeforeReap {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History
    )
    $stateBefore = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($null -eq $stateBefore.activeClaim -or $stateBefore.activeClaim.entryKind -cne 'main-push') {
        return [ordered]@{ sealed = $false; history = $History; note = $null }
    }
    $claim = $stateBefore.activeClaim
    $runIdStr = [string]$claim.validationRunId
    $runAttStr = [string]$claim.validationRunAttempt
    $liveRun = $null
    try {
        $liveRun = & $readApi "repos/$FilesystemHealthRepository/actions/runs/$runIdStr/attempts/$runAttStr" $false
    } catch {
        return [ordered]@{ sealed = $false; history = $History; note = $null }
    }
    if (!$liveRun -or !$liveRun.Contains('status') -or $liveRun.status -cne 'completed') {
        return [ordered]@{ sealed = $false; history = $History; note = $null }
    }
    $hasObservation = {
        param($HistObj)
        @($HistObj.records | Where-Object {
            $_.Contains('recordType') -and
            $_.recordType -cin @('performance-cohort', 'cohort-observation') -and
            $_.cohortRunId -ceq $runIdStr -and $_.cohortRunAttempt -ceq $runAttStr
        }).Count -gt 0
    }
    if (& $hasObservation $History) {
        return [ordered]@{ sealed = $false; history = $History; note = $null }
    }

    $isQueuedDispatch = ($liveRun.Contains('event') -and $liveRun.event -ceq 'workflow_dispatch')
    $hasPlan = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-plan' -and
        $_.collect -and $_.revision -ceq $claim.revision -and
        $_.cohortRunId -ceq $runIdStr -and $_.cohortRunAttempt -ceq $runAttStr
    }).Count -eq 1

    $updatedHistory = $History
    $sealedKind = $null
    if ($hasPlan) {
        $sealDir = Join-Path $WorkingDirectory "sealed-cohort-$runIdStr-$runAttStr"
        try {
            & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $claim.revision `
                -CiRunId ([long]$claim.ciRunId) -CiRunAttempt ([int]$claim.ciRunAttempt) `
                -CohortRunId ([long]$runIdStr) -CohortRunAttempt ([int]$runAttStr) `
                -WorkingDirectory $sealDir -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
                -Publish -SuppressReferencePromotion -AllowQueuedMainDispatch:$isQueuedDispatch `
                -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
        } catch {
            Write-Warning "Sealing partial cohort for ended run $runIdStr/$runAttStr exited non-zero (expected for rejected/cancelled cohorts): $($_.Exception.Message)"
        }
        $updatedHistory = Open-MainValidationHistory "observe-post-seal-$runIdStr-$runAttStr.git"
        if (& $hasObservation $updatedHistory) {
            $sealedKind = 'performance-cohort'
        }
    }
    if (!$sealedKind) {
        $liveConclusion = if ($liveRun.Contains('conclusion') -and $null -ne $liveRun.conclusion) { [string]$liveRun.conclusion } else { 'unavailable' }
        $unavailDir = Join-Path $WorkingDirectory "sealed-unavailable-$runIdStr-$runAttStr.git"
        $null = Publish-TimingUnavailable $liveRun "Main validation run $runIdStr/$runAttStr ended ($liveConclusion) before qualification could seal cohort history." `
            $unavailDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$isQueuedDispatch
        $updatedHistory = Open-MainValidationHistory "observe-post-unavail-$runIdStr-$runAttStr.git"
        if (& $hasObservation $updatedHistory) {
            $sealedKind = 'cohort-observation'
        }
    }
    if (!$sealedKind) {
        throw "Failed to seal immutable nonqualifying observation record for ended Main validation run $runIdStr/$runAttStr before reaping claim #$($claim.claimSeq)."
    }
    return [ordered]@{
        sealed = $true
        kind = $sealedKind
        history = $updatedHistory
        note = "Sealed immutable nonqualifying $sealedKind observation for ended run $runIdStr/$runAttStr before reaping claim #$($claim.claimSeq)."
    }
}

function Restore-MissedMainCiAdmissions {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][string]$ControllerSha
    )
    $reconciled = [Collections.Generic.List[object]]::new()
    $errors = [Collections.Generic.List[string]]::new()
    if (!$History.Contains('mainRevision') -or !$History.mainRevision) {
        return [ordered]@{ enqueued = @(); errors = @() }
    }
    $firstParentList = @(& git "--git-dir=$($History.directory)" rev-list --first-parent $History.mainRevision 2>$null)
    if ($LASTEXITCODE -ne 0 -or $firstParentList.Count -eq 0) {
        return [ordered]@{ enqueued = @(); errors = @() }
    }
    $orderIndex = @{}
    for ($i = 0; $i -lt $firstParentList.Count; $i++) {
        $sha = $firstParentList[$i].Trim()
        if ($sha) { $orderIndex[$sha] = $i }
    }
    $queueState = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $revisionHandled = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $handledCiEntryIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ($null -ne $queueState.activeClaim -and $queueState.activeClaim.entryKind -ceq 'main-push' -and $queueState.activeClaim.revision) {
        $null = $revisionHandled.Add([string]$queueState.activeClaim.revision)
    }
    foreach ($pend in @($queueState.pendingMain)) {
        if ($pend.revision) { $null = $revisionHandled.Add([string]$pend.revision) }
    }
    foreach ($rec in $History.records) {
        if (!$rec.Contains('recordType') -or !$rec.Contains('revision') -or !$rec.revision) { continue }
        $rt = [string]$rec.recordType
        $revStr = [string]$rec.revision
        if ($rt -ceq 'main-validation-queue-enqueue' -and $rec.entryKind -ceq 'main-push') {
            if ($rec.Contains('entryId') -and $rec.entryId) {
                $null = $handledCiEntryIds.Add([string]$rec.entryId)
            }
            continue
        }
        if ($rt -ceq 'main-validation-queue-release' -and $rec.entryKind -ceq 'main-push' -and $rec.disposition -cne 'blocked') {
            # Non-blocked terminal releases (qualified/failed/incomplete/cancelled/timed_out/stalled-reaped/skipped-already-observed)
            # mean higher-tier work already executed or was intentionally skipped; never rerun the cohort.
            $null = $revisionHandled.Add($revStr)
            continue
        }
        if ($rt -cin @('main-qualification', 'cohort-observation', 'timing-plan', 'timing-decision') -or
            ($rt -ceq 'performance-cohort' -and $rec.schemaVersion -eq 2)) {
            $null = $revisionHandled.Add($revStr)
        }
    }
    $policyChangeCommits = @(& git "--git-dir=$($History.directory)" log --first-parent -m --format=%H $History.mainRevision -- eng/ci-acceptance-policy.json 2>$null |
        ForEach-Object { $_.Trim() } | Where-Object { $_ -and $orderIndex.ContainsKey($_) } | Select-Object -Unique)
    if ($policyChangeCommits.Count -eq 0) {
        return [ordered]@{ enqueued = @(); errors = @() }
    }
    $policyChangeVersions = @{}
    $earliestPolicyIdx = -1
    foreach ($pc in $policyChangeCommits) {
        if ($orderIndex[$pc] -gt $earliestPolicyIdx) { $earliestPolicyIdx = $orderIndex[$pc] }
        try {
            $policyChangeVersions[$pc] = Get-SourceCiAcceptanceVersion -Revision $pc -GitDirectory $History.directory
        } catch {
            $policyChangeVersions[$pc] = $null
        }
    }
    $ciTwoTierSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $unhandledEligible = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $maxCiTwoTierIdx = -1
    $currentAccVer = $null
    for ($i = $earliestPolicyIdx; $i -ge 0; $i--) {
        $sha = $firstParentList[$i].Trim()
        if (!$sha) { continue }
        if ($policyChangeVersions.ContainsKey($sha)) { $currentAccVer = $policyChangeVersions[$sha] }
        if ($currentAccVer -ceq 'ci-two-tier-v2') {
            $null = $ciTwoTierSet.Add($sha)
            if ($i -gt $maxCiTwoTierIdx) { $maxCiTwoTierIdx = $i }
            if (!$revisionHandled.Contains($sha)) { $null = $unhandledEligible.Add($sha) }
        }
    }
    if ($unhandledEligible.Count -eq 0) {
        return [ordered]@{ enqueued = @(); errors = @() }
    }

    $pageSize = 100
    $maxPages = 50
    $artifactRetentionCutoff = $Now.AddDays(-35)
    $latestBySha = @{}
    $fetchedTotal = 0L
    $truncated = $false
    for ($page = 1; $page -le $maxPages; $page++) {
        $ciRunsResp = $null
        try {
            $ciRunsResp = & $readApi "repos/$FilesystemHealthRepository/actions/workflows/ci.yml/runs?branch=main&event=push&status=success&per_page=$pageSize&page=$page" $false
        } catch {
            $errText = "Unable to inspect successful main CI runs (page $page) for missed admissions: $($_.Exception.Message)"
            $errors.Add($errText)
            try {
                $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'admission-failed' -EntryKind 'main-push' `
                    -Revision $null -RunId $ValidationRunId -RunAttempt $ValidationRunAttempt -ControllerRevision $ControllerSha `
                    -Reason $errText -Now $Now
            } catch {
                Write-Warning "Failed recording reconciliation API incident (page $page): $($_.Exception.Message)"
            }
            break
        }
        $pageRuns = if ($ciRunsResp -and $ciRunsResp.Contains('workflow_runs')) { @($ciRunsResp.workflow_runs) } else { @() }
        if ($pageRuns.Count -eq 0) { break }
        $fetchedTotal += $pageRuns.Count

        $sawCiTwoTierOnPage = $false
        $sawPreCutoverOnPage = $false
        $allHaveCreatedAtOnPage = $true
        $sawWithinArtifactWindowOnPage = $false
        foreach ($cr in $pageRuns) {
            if (!$cr -or !$cr.Contains('head_sha') -or !$cr.Contains('id')) { continue }
            if ($cr.Contains('created_at') -and $cr.created_at) {
                $parsedCreated = [DateTimeOffset]::MinValue
                if ([DateTimeOffset]::TryParse([string]$cr.created_at, [ref]$parsedCreated)) {
                    if ($parsedCreated -ge $artifactRetentionCutoff) { $sawWithinArtifactWindowOnPage = $true }
                } else {
                    $allHaveCreatedAtOnPage = $false
                }
            } else {
                $allHaveCreatedAtOnPage = $false
            }
            if ($cr.event -cne 'push' -or $cr.head_branch -cne 'main' -or
                $cr.status -cne 'completed' -or $cr.conclusion -cne 'success' -or
                !$cr.Contains('head_repository') -or $cr.head_repository.full_name -cne $FilesystemHealthRepository) {
                continue
            }
            $sha = [string]$cr.head_sha
            if ($ciTwoTierSet.Contains($sha)) {
                $sawCiTwoTierOnPage = $true
            } elseif ($orderIndex.ContainsKey($sha) -and $orderIndex[$sha] -gt $maxCiTwoTierIdx) {
                $sawPreCutoverOnPage = $true
            }
            if (!$unhandledEligible.Contains($sha)) { continue }
            $crId = [long]$cr.id
            $crAtt = if ($cr.Contains('run_attempt') -and [int]$cr.run_attempt -gt 0) { [int]$cr.run_attempt } else { 1 }
            $candEntryId = "$sha-$crId-$crAtt"
            if ($handledCiEntryIds.Contains($candEntryId)) { continue }
            if (!$latestBySha.ContainsKey($sha)) {
                $latestBySha[$sha] = $cr
            } else {
                $prev = $latestBySha[$sha]
                $prevId = [long]$prev.id
                $prevAtt = if ($prev.Contains('run_attempt') -and [int]$prev.run_attempt -gt 0) { [int]$prev.run_attempt } else { 1 }
                if ($crId -gt $prevId -or ($crId -eq $prevId -and $crAtt -gt $prevAtt)) {
                    $latestBySha[$sha] = $cr
                }
            }
        }
        if ($latestBySha.Count -ge $unhandledEligible.Count) { break }
        $hasMore = if ($ciRunsResp.Contains('total_count') -and $null -ne $ciRunsResp.total_count) {
            $fetchedTotal -lt [long]$ciRunsResp.total_count
        } else {
            $pageRuns.Count -ge $pageSize
        }
        if (!$hasMore) { break }
        if (!$sawCiTwoTierOnPage -and $sawPreCutoverOnPage) { break }
        if ($allHaveCreatedAtOnPage -and !$sawWithinArtifactWindowOnPage) { break }
        if ($page -eq $maxPages) { $truncated = $true }
    }
    if ($truncated) {
        $truncErr = "Scheduled missed-admission reconciliation reached its $maxPages-page pagination limit ($fetchedTotal runs inspected) with unhandled eligible main commit(s) still unmatched."
        $errors.Add($truncErr)
        try {
            $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'admission-failed' -EntryKind 'main-push' `
                -Revision $null -RunId $ValidationRunId -RunAttempt $ValidationRunAttempt -ControllerRevision $ControllerSha `
                -Reason $truncErr -Now $Now
        } catch {
            Write-Warning "Failed recording reconciliation pagination limit incident: $($_.Exception.Message)"
        }
    }
    if ($latestBySha.Count -eq 0) {
        return [ordered]@{ enqueued = @(); errors = @($errors) }
    }
    # Order oldest-first in first-parent mainline ancestry (largest distance from main tip first).
    $orderedCandidates = @($latestBySha.Keys | Sort-Object { -$orderIndex[$_] })
    foreach ($sha in $orderedCandidates) {
        $cr = $latestBySha[$sha]
        $ciId = [long]$cr.id
        $ciAtt = if ($cr.Contains('run_attempt') -and [int]$cr.run_attempt -gt 0) { [int]$cr.run_attempt } else { 1 }
        try {
            $lciArgs = Get-LowerTierCheckArgs $sha $ciId $ciAtt "reconcile-ci-$ciId-$ciAtt"
            $null = Assert-LowerTierCiAcceptance @lciArgs
            $enq = Add-MainValidationQueueEntry -History $History -EntryKind 'main-push' -Revision $sha `
                -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId $ValidationRunId -TriggerRunAttempt $ValidationRunAttempt `
                -CiRunId $ciId -CiRunAttempt $ciAtt -ControllerRevision $ControllerSha `
                -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
            if ($enq.enqueued) {
                $reconciled.Add([ordered]@{ revision = $sha; ciRunId = [string]$ciId; ciRunAttempt = [string]$ciAtt; entryId = $enq.record.entryId })
            }
        } catch {
            $errText = "Scheduled reconciliation failed to re-enqueue eligible main commit $sha (CI $ciId/$ciAtt): $($_.Exception.Message)"
            $errors.Add($errText)
            try {
                $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'admission-failed' -EntryKind 'main-push' `
                    -Revision $sha -RunId $ValidationRunId -RunAttempt $ValidationRunAttempt -ControllerRevision $ControllerSha `
                    -Reason $errText -Now $Now
            } catch {
                Write-Warning "Failed recording reconciliation admission incident for $($sha): $($_.Exception.Message)"
            }
        }
    }
    return [ordered]@{ enqueued = @($reconciled); errors = @($errors) }
}

function Invoke-MainValidationObserve {
    if ($TriggerEvent -ceq 'schedule') {
        $history = Open-MainValidationHistory 'observe-history.git'
        $ctrlSha = Resolve-ControllerSha $history $null
        $sealResult = Seal-CompletedClaimObservationBeforeReap -History $history
        $history = $sealResult.history
        $reap = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
            -ControllerRevision $ctrlSha -ReadApi $readApi `
            -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $reconcile = Restore-MissedMainCiAdmissions -History $history -ControllerSha $ctrlSha
        $dispResult = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
        $stateAfter = Get-MainValidationQueueState -History $history -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $stateAfter | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'queue-status.json') -Encoding utf8NoBOM
        $notes = [Collections.Generic.List[string]]::new()
        if ($sealResult.sealed -and $sealResult.note) { $notes.Add($sealResult.note) }
        if ($reap.reaped) { $notes.Add("Stalled claim #$($reap.release.claimSeq) was reaped visibly.") }
        elseif ($reap.stalled) { $notes.Add("Stalled active claim remains live; slot retained until run is confirmed terminal.") }
        if ($reconcile.enqueued.Count -gt 0) {
            $revs = ($reconcile.enqueued | ForEach-Object { $_.revision }) -join ', '
            $notes.Add("Re-enqueued $($reconcile.enqueued.Count) eligible main commit(s) missed during prior admission: $revs.")
        }
        if ($reconcile.errors.Count -gt 0) {
            $notes.Add("Missed-admission reconciliation warnings: $($reconcile.errors -join '; ')")
        }
        if ($dispResult -and $dispResult.dispatched) {
            $notes.Add("Dispatched queue-drain for next candidate $($dispResult.targetEntry.revision).")
        }
        $summary = Format-MainValidationQueueSummary $stateAfter
        if ($notes.Count -gt 0) { $summary += "`n`n" + ($notes -join ' ') }
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }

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
    $sealResult = Seal-CompletedClaimObservationBeforeReap -History $history
    $history = $sealResult.history
    $reap = Resolve-MainValidationQueueStaleClaim -History $history -ObserverRunId $ValidationRunId -ObserverRunAttempt $ValidationRunAttempt `
        -ControllerRevision $ctrlSha -ReadApi $readApi `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    $dispatchNote = ''
    if ($sealResult.sealed -and $sealResult.note) { $dispatchNote += " $($sealResult.note)" }
    $dispResult = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
    if ($dispResult -and $dispResult.dispatched) {
        $dispatchNote += " Dispatched queue-drain for next candidate $($dispResult.targetEntry.revision)."
    }
    $runMainClaims = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
        $_.entryKind -ceq 'main-push' -and
        $_.validationRunId -ceq [string]$ValidationRunId -and $_.validationRunAttempt -ceq [string]$ValidationRunAttempt
    })
    $isQueuedMainDrain = ($run.event -ceq 'workflow_dispatch' -and $runMainClaims.Count -gt 0)
    if ($run.event -cne 'workflow_run' -and !$isQueuedMainDrain) {
        $note = if ($reap.reaped) { "Stalled claim #$($reap.release.claimSeq) was reaped visibly.$dispatchNote" } else { "Diagnostic or non-workflow_run Main validation observed without writing canonical cohort history.$dispatchNote" }
        $summary = "### Main validation observation`n`n$note"
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $existing = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -cin @('performance-cohort', 'cohort-observation') -and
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
            $_.entryKind -ceq 'main-push' -and $_.triggerEvent -cin @('workflow_run', 'schedule') -and
            $_.triggerRunId -ceq [string]$ValidationRunId -and $_.triggerRunAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($queuedEnq.Count -gt 0) {
            $summary = "### Main validation candidate durably queued`n`nCandidate ``$($queuedEnq[0].revision)`` was durably queued behind an active cohort during run $ValidationRunId/$ValidationRunAttempt; its cohort will execute via queue-drain without rewriting history.$dispatchNote"
            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
            return
        }
        $attemptJobPages = & $readApi "repos/$FilesystemHealthRepository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" $true
        $attemptJobs = @($attemptJobPages | ForEach-Object { $_.jobs })
        $planJobs = @($attemptJobs | Where-Object { $_.name -ceq 'plan' -and $_.status -ceq 'completed' -and $_.conclusion -ceq 'success' })
        $nonPlanExecuted = @($attemptJobs | Where-Object { $_.name -cne 'plan' -and $_.conclusion -cne 'skipped' })
        if ($planJobs.Count -eq 1 -and $nonPlanExecuted.Count -eq 0) {
            $planArtName = "main-validation-plan-$ValidationRunId-$ValidationRunAttempt"
            $artPages = & $readApi "repos/$FilesystemHealthRepository/actions/runs/$ValidationRunId/artifacts?per_page=100" $true
            $planArts = @($artPages | ForEach-Object { $_.artifacts } | Where-Object {
                $_ -is [Collections.IDictionary] -and $_.name -ceq $planArtName -and
                [string]$_.id -cmatch '^[1-9][0-9]*\z' -and
                $_.expired -is [bool] -and !$_.expired -and $_.size_in_bytes -gt 0 -and
                $_.Contains('workflow_run') -and $_.workflow_run -is [Collections.IDictionary] -and
                $_.workflow_run.id -eq $ValidationRunId -and $_.workflow_run.head_sha -ceq $run.head_sha
            })
            if ($planArts.Count -eq 1) {
                $planDir = Join-Path $WorkingDirectory "observe-plan-$ValidationRunId-$ValidationRunAttempt"
                if (Test-Path -LiteralPath $planDir) { Remove-Item -LiteralPath $planDir -Recurse -Force }
                & $DownloadArtifact $FilesystemHealthRepository ([string]$planArts[0].id) $planDir
                $hasLink = $false
                foreach ($entry in @(Get-ChildItem -LiteralPath $planDir -Recurse -Force)) {
                    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { $hasLink = $true; break }
                }
                $planFile = Join-Path $planDir 'plan.json'
                if (!$hasLink -and (Test-Path -LiteralPath $planFile -PathType Leaf)) {
                    $planDoc = Get-Content -LiteralPath $planFile -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
                    if ($planDoc -is [Collections.IDictionary] -and
                        $planDoc.collect -is [bool] -and !$planDoc.collect -and
                        $planDoc.authority -ceq 'trusted-main-push' -and
                        $planDoc.queueState -ceq 'already-observed' -and
                        $planDoc.candidateRevision -is [string] -and
                        $planDoc.candidateRevision -cmatch '^[0-9a-f]{40}\z') {
                        $observedCandidate = [string]$planDoc.candidateRevision
                        $priorObserved = @($history.records | Where-Object {
                            $_.Contains('recordType') -and
                            (($_.recordType -ceq 'performance-cohort' -and $_.schemaVersion -eq 2 -and $_.revision -ceq $observedCandidate) -or
                             ($_.recordType -ceq 'main-qualification' -and $_.revision -ceq $observedCandidate))
                        })
                        if ($priorObserved.Count -gt 0) {
                            $summary = "### Main validation already observed`n`nCandidate ``$observedCandidate`` already had durable cohort history; run $ValidationRunId/$ValidationRunAttempt intentionally skipped re-collection without rewriting prior verdicts.$dispatchNote"
                            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
                            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
                            return
                        }
                    }
                }
            }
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
            $summary = "### Main validation already observed`n`nQueued main-push candidate was already durably observed; run $ValidationRunId/$ValidationRunAttempt released its claim without rewriting prior verdicts.$dispatchNote"
            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
            return
        }
    }
    if ($ValidationRunAttempt -gt 1 -and $runMainClaims.Count -eq 0 -and $run['conclusion'] -ceq 'failure') {
        $qualArtName = "main-validation-qualification-$ValidationRunId-$ValidationRunAttempt"
        $artPages = & $readApi "repos/$FilesystemHealthRepository/actions/runs/$ValidationRunId/artifacts?per_page=100" $true
        $qualArts = @($artPages | ForEach-Object { $_.artifacts } | Where-Object {
            $_ -is [Collections.IDictionary] -and $_.name -ceq $qualArtName -and
            [string]$_.id -cmatch '^[1-9][0-9]*\z' -and
            $_.expired -is [bool] -and !$_.expired -and $_.size_in_bytes -gt 0 -and
            $_.Contains('workflow_run') -and $_.workflow_run -is [Collections.IDictionary] -and
            $_.workflow_run.id -eq $ValidationRunId -and $_.workflow_run.head_sha -ceq $run.head_sha
        })
        if ($qualArts.Count -eq 1) {
            $qualDir = Join-Path $WorkingDirectory "observe-qual-$ValidationRunId-$ValidationRunAttempt"
            if (Test-Path -LiteralPath $qualDir) { Remove-Item -LiteralPath $qualDir -Recurse -Force }
            $downloaded = $false
            try {
                & $DownloadArtifact $FilesystemHealthRepository ([string]$qualArts[0].id) $qualDir
                $downloaded = $true
            } catch {
                Write-Warning "Qualification status artifact download failed for run $ValidationRunId/$ValidationRunAttempt ($($_.Exception.Message)); treating as unverified and falling back to unavailable history."
            }
            if ($downloaded) {
                $hasLink = $false
                foreach ($entry in @(Get-ChildItem -LiteralPath $qualDir -Recurse -Force)) {
                    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { $hasLink = $true; break }
                }
                $statusFile = Join-Path $qualDir 'qualification-status.json'
                if (!$hasLink -and (Test-Path -LiteralPath $statusFile -PathType Leaf)) {
                    $statusDoc = $null
                    try {
                        $statusDoc = Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
                    } catch {
                        Write-Warning "Qualification status artifact for run $ValidationRunId/$ValidationRunAttempt could not be parsed ($($_.Exception.Message)); treating as unverified and falling back to unavailable history."
                    }
                    if ($statusDoc -is [Collections.IDictionary] -and
                        $statusDoc.Contains('reason') -and $statusDoc.reason -ceq 'partial-rerun-refused' -and
                        $statusDoc.Contains('validationRunId') -and $statusDoc.validationRunId -ceq [string]$ValidationRunId -and
                        $statusDoc.Contains('validationRunAttempt') -and $statusDoc.validationRunAttempt -ceq [string]$ValidationRunAttempt -and
                        $statusDoc.Contains('planRunAttempt') -and $statusDoc.planRunAttempt -is [string] -and
                        $statusDoc.planRunAttempt -cmatch '^[1-9][0-9]*\z' -and
                        [int]$statusDoc.planRunAttempt -lt $ValidationRunAttempt) {
                        $originAttempt = [string]$statusDoc.planRunAttempt
                        $priorDurable = @($history.records | Where-Object {
                            $_.Contains('recordType') -and $_.recordType -cin @('performance-cohort', 'cohort-observation') -and
                            $_.cohortRunId -ceq [string]$ValidationRunId -and $_.cohortRunAttempt -ceq $originAttempt
                        })
                        if ($priorDurable.Count -gt 0) {
                            $summary = "### Main validation partial rerun refused`n`nRun $ValidationRunId/$ValidationRunAttempt was a failed-job-only rerun of planned attempt $originAttempt; cohort workers were skipped and original immutable history from attempt $originAttempt remains preserved without writing a duplicate unavailable record.$dispatchNote"
                            $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
                            if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
                            return
                        }
                    }
                }
            }
        }
    }
    $commit = Publish-TimingUnavailable $run 'Main validation ended before qualification could seal cohort history.' `
        (Join-Path $WorkingDirectory 'unavailable-history.git') $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$isQueuedMainDrain
    $summary = "### Main validation incomplete`n`nBaseline-ineligible unavailable attempt retained: $commit. Candidate qualification remains unavailable.$dispatchNote"
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}

function Invoke-MainValidationRelease {
    if ($ClaimSeq -le 0) { throw 'Stage Release requires a positive ClaimSeq.' }
    $history = Open-MainValidationHistory 'release-history.git'
    $claims = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and [int]$_.claimSeq -eq $ClaimSeq
    })
    if ($claims.Count -ne 1) { throw "Queue claim #$ClaimSeq not found on ci-health-data." }
    $claim = $claims[0]
    if ($claim.validationRunId -cne [string]$ValidationRunId -or $claim.validationRunAttempt -cne [string]$ValidationRunAttempt) {
        throw "Queue claim #$ClaimSeq belongs to Main validation run $($claim.validationRunId)/$($claim.validationRunAttempt), not $ValidationRunId/$ValidationRunAttempt; partial reruns cannot release another attempt's claim."
    }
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
    $relRes = Complete-AndDispatchMainValidationClaim -History $history -ClaimSeq $ClaimSeq -Disposition $effDisposition `
        -Reason $effReason -ControllerSha $ctrlSha
    $rel = $relRes.release
    $dispatchResult = $relRes.dispatch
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
}

if ($Stage -ceq 'Observe') {
    Invoke-MainValidationObserve
    return
}

if ($Stage -ceq 'Release') {
    Invoke-MainValidationRelease
    return
}

if ($Stage -ceq 'Plan') {
    $planHistoryRef = $null
    $planOutputsWritten = $false
    try {
    $isTrustedMainController = ($ControllerRef -ceq 'refs/heads/main')

    # Mode 1: Read-only queue-status inspection.
    if ($TriggerEvent -ceq 'workflow_dispatch' -and $DispatchMode -ceq 'queue-status') {
        $history = Open-MainValidationHistory 'plan-status-history.git' -SkipMainContext:(!$isTrustedMainController)
        $planHistoryRef = $history
        $state = Get-MainValidationQueueState -History $history -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        $planOut = [ordered]@{
            collect = $false; authority = 'diagnostic-manual'; candidateRevision = ''; sourceBranch = ''
            ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'status-only'
            reason = 'Read-only Main validation queue status snapshot.'
        }
        Write-MainValidationQueueOutputs $planOut $state
        $planOutputsWritten = $true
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
            $planOutputsWritten = $true
            return
        }
        $liveDiag = Get-LiveDiagnosticMainValidationRun -CurrentRunId $ValidationRunId -ReadApi $readApi
        if ($null -ne $liveDiag) {
            $planOut = [ordered]@{
                collect = $false; authority = 'trusted-main-push'; candidateRevision = ''; sourceBranch = 'main'
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'busy'
                reason = "Live read-only diagnostic Main validation run $($liveDiag.runId)/$($liveDiag.runAttempt) on branch '$($liveDiag.headBranch)' is currently executing cohort jobs ($($liveDiag.activeJob)); queued candidates remain retained until it finishes."
            }
            Write-MainValidationQueueOutputs $planOut $state $planOut.reason
            $planOutputsWritten = $true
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
                $isConfirmedRejection = Test-LowerTierCiConfirmedRejectionException $_
                $admitErr = if ($isConfirmedRejection) {
                    "Queued main-push candidate $($next.revision) (CI $nextCiId/$nextCiAtt) failed re-authentication during drain: $($_.Exception.Message)"
                } else {
                    "Queued main-push candidate $($next.revision) (CI $nextCiId/$nextCiAtt) encountered an uncertain/transient CI re-authentication error during drain; keeping candidate pending for retry: $($_.Exception.Message)"
                }
                $null = Add-MainValidationQueueIncident -History $history -IncidentKind 'admission-failed' -EntryKind 'main-push' `
                    -Revision $next.revision -RunId $ValidationRunId -RunAttempt $ValidationRunAttempt -ControllerRevision $ctrlSha -Reason $admitErr -Now $Now
                if ($isConfirmedRejection) {
                    $blockedClaim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                        -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
                        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
                    if ($blockedClaim.claimed) {
                        $null = Complete-AndDispatchMainValidationClaim -History $history -ClaimSeq $blockedClaim.claim.claimSeq `
                            -Disposition 'blocked' -Reason $admitErr -ControllerSha $ctrlSha -PreserveCallerError
                    }
                }
                throw $admitErr
            }
            $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
                -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
            if (!$claim.claimed) {
                $null = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
                $planOut = [ordered]@{
                    collect = $false; authority = 'trusted-main-push'; candidateRevision = $next.revision; sourceBranch = 'main'
                    ciRunId = $next.ciRunId; ciRunAttempt = $next.ciRunAttempt; claimSeq = $null; queueState = 'queued'; reason = $claim.reason
                }
                Write-MainValidationQueueOutputs $planOut $claim.state
                $planOutputsWritten = $true
                return
            }
            Invoke-MainValidationPlanClaimedMainPush -History $history -ClaimResult $claim -CandidateRevision $next.revision `
                -TargetCiRunId $nextCiId -TargetCiRunAttempt $nextCiAtt -LowerTierCi $lowerTierCi -ControllerSha $ctrlSha -AllowQueuedMainDispatch
            $planOutputsWritten = $true
            return
        }

        # Draining a deferred diagnostic entry (ONLY reached when pendingMain is empty!).
        $diagClaim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
            -ValidationEvent 'workflow_dispatch' -ControllerRevision $ctrlSha -ExpectedEntryId $next.entryId `
            -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
        if (!$diagClaim.claimed) {
            $null = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
            $planOut = [ordered]@{
                collect = $false; authority = $next.entryKind; candidateRevision = $next.revision; sourceBranch = $next.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'deferred-behind-main'; reason = $diagClaim.reason
            }
            Write-MainValidationQueueOutputs $planOut $diagClaim.state
            $planOutputsWritten = $true
            return
        }
        $planOut = [ordered]@{
            collect = $true; authority = $next.entryKind; candidateRevision = $next.revision; sourceBranch = $next.sourceBranch
            ciRunId = ''; ciRunAttempt = ''; claimSeq = [int]$diagClaim.claim.claimSeq; queueState = 'claimed'
            reason = "Draining deferred $($next.entryKind) diagnostic validation after main queue emptied."
        }
        Write-MainValidationQueueOutputs $planOut $diagClaim.state
        $planOutputsWritten = $true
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
        $SourceBranch = $target.sourceBranch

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
            $liveDiag = Get-LiveDiagnosticMainValidationRun -CurrentRunId $ValidationRunId -ReadApi $readApi
            if ($null -ne $liveDiag) {
                $planOut = [ordered]@{
                    collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                    ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'queued'
                    reason = "Live read-only diagnostic Main validation run $($liveDiag.runId)/$($liveDiag.runAttempt) on branch '$($liveDiag.headBranch)' is currently executing cohort jobs; diagnostic run remains durably queued."
                }
                Write-MainValidationQueueOutputs $planOut $enq.state $planOut.reason
                $planOutputsWritten = $true
                return
            }
            $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
                -ValidationEvent $TriggerEvent -ControllerRevision $ctrlSha -ExpectedEntryId $enq.record.entryId `
                -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now
            if (!$claim.claimed) {
                $null = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
                $planOut = [ordered]@{
                    collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                    ciRunId = ''; ciRunAttempt = ''; claimSeq = $null
                    queueState = if ($claim.deferredBehindMain) { 'deferred-behind-main' } else { 'queued' }
                    reason = $claim.reason
                }
                Write-MainValidationQueueOutputs $planOut $claim.state 'Diagnostic run deferred without cancelling, preempting, or displacing main-push candidates.'
                $planOutputsWritten = $true
                return
            }
            $planOut = [ordered]@{
                collect = $true; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = [int]$claim.claim.claimSeq; queueState = 'claimed'
                reason = "Claimed single active cohort slot for strictly diagnostic $effAuthority validation (non-publishing, no reference authority)."
            }
            Write-MainValidationQueueOutputs $planOut $claim.state
            $planOutputsWritten = $true
            return
        }

        # Non-main branch / workflow_call read-only diagnostic: NEVER writes to ci-health-data, NEVER overlaps/preempts main queue!
        if ($isTrustedMainController) {
            $bypassReason = "Read-only diagnostic validation on refs/heads/main (such as ci.yml run_scale_verification=true on main) cannot bypass Main validation's atomic queue; dispatch 'gh workflow run main-validation.yml --ref main -f mode=diagnostic-manual' instead for atomic admission."
            $planOut = [ordered]@{
                collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'main-bypass-refused'
                reason = $bypassReason
            }
            Write-MainValidationQueueOutputs $planOut $null "### Read-only diagnostic bypass on main refused`n`n$([Net.WebUtility]::HtmlEncode($bypassReason))"
            $planOutputsWritten = $true
            throw $bypassReason
        }
        $roHistory = Open-MainValidationHistory 'plan-diag-ro-history.git' -SkipMainContext
        $roState = Get-MainValidationQueueState -History $roHistory -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        if ($null -ne $roState.activeClaim -or $roState.mainBacklogDepth -gt 0) {
            $activeDesc = if ($null -ne $roState.activeClaim) {
                "active claim #$($roState.activeClaim.claimSeq) ($($roState.activeClaim.entryKind) for $($roState.activeClaim.revision), run $($roState.activeClaim.validationRunId)/$($roState.activeClaim.validationRunAttempt))"
            } else { 'no active claim' }
            $busyReason = "Main validation queue is busy ($activeDesc; $($roState.mainBacklogDepth) pending main-push candidate(s)); read-only diagnostic runs never overlap or preempt main. Retry once main validation drains or dispatch diagnostic-manual from refs/heads/main to queue durably."
            $planOut = [ordered]@{
                collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'deferred-behind-main'
                reason = $busyReason
            }
            Write-MainValidationQueueOutputs $planOut $roState "### Diagnostic Main validation refused — main queue busy`n`n$([Net.WebUtility]::HtmlEncode($busyReason))"
            $planOutputsWritten = $true
            throw $busyReason
        }
        $liveDiag = Get-LiveDiagnosticMainValidationRun -CurrentRunId $ValidationRunId -ReadApi $readApi
        if ($null -ne $liveDiag) {
            $busyDiagReason = "Another read-only diagnostic Main validation run ($($liveDiag.runId)/$($liveDiag.runAttempt) on branch '$($liveDiag.headBranch)', job '$($liveDiag.activeJob)') is currently executing cohort jobs; single-active-cohort policy refuses overlapping diagnostic cohorts."
            $planOut = [ordered]@{
                collect = $false; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
                ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'busy-diagnostic'
                reason = $busyDiagReason
            }
            Write-MainValidationQueueOutputs $planOut $roState "### Diagnostic Main validation refused — active diagnostic cohort running`n`n$([Net.WebUtility]::HtmlEncode($busyDiagReason))"
            $planOutputsWritten = $true
            throw $busyDiagReason
        }
        $planOut = [ordered]@{
            collect = $true; authority = $effAuthority; candidateRevision = $target.revision; sourceBranch = $target.sourceBranch
            ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'diagnostic-readonly'
            reason = "Read-only diagnostic $effAuthority validation (zero ci-health-data writes, non-publishing)."
        }
        Write-MainValidationQueueOutputs $planOut $roState
        $planOutputsWritten = $true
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
        $planOutputsWritten = $true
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
        $planOutputsWritten = $true
        return
    }

    $enq = Add-MainValidationQueueEntry -History $history -EntryKind 'main-push' -Revision $Revision `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId $ValidationRunId -TriggerRunAttempt $ValidationRunAttempt `
        -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt -ControllerRevision $ctrlSha `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now

    $liveDiag = Get-LiveDiagnosticMainValidationRun -CurrentRunId $ValidationRunId -ReadApi $readApi
    if ($null -ne $liveDiag) {
        $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
        $planWaitDiag = [ordered]@{
            collect = $false; authority = 'trusted-main-push'; candidateRevision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt; claimSeq = $null; queueState = 'queued'
            reason = "Live read-only diagnostic Main validation run $($liveDiag.runId)/$($liveDiag.runAttempt) on branch '$($liveDiag.headBranch)' is currently executing cohort jobs ($($liveDiag.activeJob)); main-push candidate $Revision remains durably queued on ci-health-data and will drain automatically once the active cohort finishes."
        }
        Write-MainValidationQueueOutputs $planWaitDiag $enq.state $planWaitDiag.reason
        $planOutputsWritten = $true
        return
    }

    $claim = Request-MainValidationQueueClaim -History $history -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
        -ValidationEvent 'workflow_run' -ControllerRevision $ctrlSha -ExpectedEntryId $enq.record.entryId `
        -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -StaleMinutes $StaleMinutes -Now $Now

    if (!$claim.claimed) {
        $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
        $null = Invoke-MainValidationDispatchIfRequested -History $history -ControllerSha $ctrlSha -CheckLiveDiagnostic
        $planQueued = [ordered]@{
            collect = $false; authority = 'trusted-main-push'; candidateRevision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt; claimSeq = $null; queueState = 'queued'
            reason = $claim.reason
        }
        Write-MainValidationQueueOutputs $planQueued $claim.state
        $planOutputsWritten = $true
        return
    }

    Invoke-MainValidationPlanClaimedMainPush -History $history -ClaimResult $claim -CandidateRevision $Revision `
        -TargetCiRunId $CiRunId -TargetCiRunAttempt $CiRunAttempt -LowerTierCi $lowerTierCi -ControllerSha $ctrlSha
    $planOutputsWritten = $true
    return
    } catch {
        if (!$planOutputsWritten) {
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
        }
        throw
    }
}

if ($Stage -ceq 'Decision') {
    if (!$Revision) { throw "Stage 'Decision' requires Revision." }
    if ($PlanRunAttempt -gt 0 -and $PlanRunAttempt -ne $ValidationRunAttempt) {
        throw "Failed-job-only rerun refused in Decision: plan executed on attempt $PlanRunAttempt while this job is running on attempt $ValidationRunAttempt. Higher-tier cohorts require a complete same-attempt execution and cannot reuse partial attempts."
    }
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
function Write-MainValidationQualificationFailure {
    param(
        [Parameter(Mandatory)][string[]]$Errors,
        [string]$FailureReason = 'qualification-blocked',
        [int]$OriginPlanAttempt = 0,
        [string]$Remediation = '',
        [switch]$PublicationAttempted,
        [string]$PublishedCommit = '',
        [string]$PublishedPath = ''
    )
    $status = [ordered]@{
        qualified = if ($PublicationAttempted) { $null } else { $false }
        authoritative = if ($PublicationAttempted) { $null } else { $false }
        productionQualified = if ($PublicationAttempted) { $null } else { $false }
        authority = $Authority
        reason = $FailureReason
        revision = if ($Revision) { $Revision } else { '' }
        validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
        planRunAttempt = if ($OriginPlanAttempt -gt 0) { [string]$OriginPlanAttempt } elseif ($PlanRunAttempt -gt 0) { [string]$PlanRunAttempt } else { $null }
        claimSeq = if ($ClaimSeq -gt 0) { $ClaimSeq } else { $null }
        ciRunId = if ($CiRunId -gt 0) { [string]$CiRunId } else { $null }
        ciRunAttempt = if ($CiRunAttempt -gt 0) { [string]$CiRunAttempt } else { $null }
        durableQualificationPublished = if ($PublishedCommit) { $true } elseif ($PublicationAttempted) { $null } else { $false }
        publishedQualificationCommit = if ($PublishedCommit) { $PublishedCommit } else { $null }
        publishedQualificationPath = if ($PublishedPath) { $PublishedPath } else { $null }
        errors = @($Errors)
        remediation = if ($Remediation) { $Remediation } else { $null }
        observedAt = [DateTimeOffset]::UtcNow.ToString('O')
    }
    $status | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification-status.json') -Encoding utf8NoBOM
    $heading = if ($FailureReason -ceq 'partial-rerun-refused') {
        '### Main validation partial rerun REFUSED'
    } elseif ($PublicationAttempted) {
        '### Main validation qualification FAILED'
    } else {
        '### Main validation qualification BLOCKED'
    }
    $leadLine = if ($PublishedCommit) {
        "Main validation qualification job failed for ``$Revision`` ($Authority) after durable publication of ``$PublishedPath`` (``$PublishedCommit``) on ``ci-health-data``."
    } elseif ($PublicationAttempted) {
        "Main validation qualification job failed for ``$Revision`` ($Authority) during durable publication; inspect ``ci-health-data`` to verify whether a qualification record was persisted."
    } else {
        "Candidate ``$Revision`` ($Authority) did NOT pass; no qualification record was issued."
    }
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add($heading)
    $lines.Add('')
    $lines.Add($leadLine)
    $lines.Add('')
    foreach ($err in $Errors) { $lines.Add("- $([Net.WebUtility]::HtmlEncode($err))") }
    if ($Remediation) {
        $lines.Add('')
        $lines.Add('#### Next steps')
        $lines.Add('')
        $lines.Add($Remediation)
    }
    $summary = $lines -join "`n"
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
}

function Invoke-MainValidationPartialRerunRefusal([int]$OriginPlanAttempt) {
    $isDiag = $Authority -cin @('diagnostic-nightly', 'diagnostic-manual')
    $msg = "Failed-job-only rerun refused: plan executed on attempt $OriginPlanAttempt while qualification is running on attempt $ValidationRunAttempt (run $ValidationRunId). Higher-tier Main validation cohorts forbid cross-attempt sample composition and require a same-attempt single-active-cohort plan."
    $remediation = if ($isDiag) {
        "Use **Re-run all jobs** on this diagnostic run (or dispatch a fresh ``diagnostic-manual`` run via ``gh workflow run main-validation.yml --ref main -f mode=diagnostic-manual -f revision=$Revision``) so ``plan`` and every cohort worker execute together on the same attempt."
    } else {
        "Original attempt $OriginPlanAttempt verdict remains preserved immutably on ``ci-health-data`` (no retry-until-green). To verify reproducibility diagnostically without production authority, run ``gh workflow run main-validation.yml --ref main -f mode=diagnostic-manual -f revision=$Revision``. To ship, merge a newer ``main`` commit (passing descendants publish without forcing a failed ancestor to pass) or use owner-authorized manual CI release dispatch on ``release.yml``."
    }
    Write-MainValidationQualificationFailure -Errors @($msg) -FailureReason 'partial-rerun-refused' `
        -OriginPlanAttempt $OriginPlanAttempt -Remediation $remediation
    throw $msg
}

$qualifyOutputsWritten = $false
$qualPublicationAttempted = $false
$qualPublishedCommit = ''
$qualPublishedPath = ''
try {
if (!$Revision) { throw "Stage 'Qualify' requires Revision." }
if ($PlanRunAttempt -gt 0 -and $PlanRunAttempt -ne $ValidationRunAttempt) {
    $qualifyOutputsWritten = $true
    Invoke-MainValidationPartialRerunRefusal -OriginPlanAttempt $PlanRunAttempt
}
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
    if ($collection.id -ne $ValidationRunId -or $collection.run_attempt -ne $ValidationRunAttempt -or
        !(Test-MainValidationDiagnosticRun -Run $collection -Authority $Authority)) {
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
        if ($matchedClaims.Count -ne 1) {
            $priorDiagClaims = @($diagHist.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and [int]$_.claimSeq -eq $ClaimSeq -and
                $_.entryKind -ceq $Authority -and $_.revision -ceq $Revision -and
                $_.validationRunId -ceq [string]$ValidationRunId -and [int]$_.validationRunAttempt -lt $ValidationRunAttempt
            })
            if ($priorDiagClaims.Count -eq 1) {
                $qualifyOutputsWritten = $true
                Invoke-MainValidationPartialRerunRefusal -OriginPlanAttempt ([int]$priorDiagClaims[0].validationRunAttempt)
            }
            throw "Diagnostic validation claim #$ClaimSeq could not be verified on ci-health-data."
        }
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
            if ($ClaimSeq -gt 0) {
                $priorClaims = @($qHist.records | Where-Object {
                    $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
                    [int]$_.claimSeq -eq $ClaimSeq -and $_.entryKind -ceq 'main-push' -and
                    $_.authority -ceq 'trusted-main-push' -and $_.revision -ceq $Revision -and
                    $_.ciRunId -ceq [string]$CiRunId -and $_.ciRunAttempt -ceq [string]$CiRunAttempt -and
                    $_.validationRunId -ceq [string]$ValidationRunId -and [int]$_.validationRunAttempt -lt $ValidationRunAttempt
                })
                if ($priorClaims.Count -eq 1) {
                    $qualifyOutputsWritten = $true
                    Invoke-MainValidationPartialRerunRefusal -OriginPlanAttempt ([int]$priorClaims[0].validationRunAttempt)
                }
            }
            throw 'Queued or claimed authoritative qualification lacks its uniquely durable trusted-main-push queue claim on ci-health-data.'
        }
        $queueClaim = $matchedClaims[0]
        $matchedEnqueues = @($qHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
            (Get-MainValidationQueuePath $_) -ceq $queueClaim.enqueuePath -and $_.triggerEvent -cin @('workflow_run', 'schedule')
        })
        if ($matchedEnqueues.Count -ne 1) {
            throw 'Queued authoritative qualification lacks its durable trusted-main enqueue record on ci-health-data.'
        }
        $queueEnqueue = $matchedEnqueues[0]
    }
    Assert-TimingAutomation $collection $ValidationRunId $ValidationRunAttempt -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$isQueuedDispatch
}

$blockingErrors = [Collections.Generic.List[string]]::new()

# Resolve controller job scope FIRST so higher-tier graph lookup matches only the active controller's
# exact graph job (ignoring skipped top-level graph jobs from unselected controller branches).
$ctrlSpec = Get-MainValidationControllerJobSpec -Run $collection -Jobs $jobs -IsDiagnostic $isDiagQualify
$checkedJobs = @(if ($ctrlSpec.scopePrefix) {
    $jobs | Where-Object { $_.name.StartsWith($ctrlSpec.scopePrefix, [StringComparison]::Ordinal) }
} else {
    $jobs
})

# 1. Verify higher-tier 10,001-Person graph test ran once and passed.
$higherTierGraph = $null
try {
    $htgArgs = @{
        Revision = $Revision; ValidationRunId = $ValidationRunId; ValidationRunAttempt = $ValidationRunAttempt
        Jobs = $checkedJobs; Artifacts = $artifacts; Collection = $collection
        WorkingDirectory = (Join-Path $WorkingDirectory 'higher-tier-graph')
        ReadApi = $readApi; DownloadArtifact = $DownloadArtifact
        ExpectedJobName = $ctrlSpec.graphJob
        AllowPrefixedJobName = $isDiagQualify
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

# 3. Verify controller jobs and absence of unexpected non-terminal failures BEFORE cohort publication
#    so any pre-cohort graph or controller failure suppresses canonical reference promotion while preserving raw history.
foreach ($requiredController in @($ctrlSpec.planJob, $ctrlSpec.decisionJob)) {
    $matched = @($checkedJobs | Where-Object { $_.name -ceq $requiredController })
    if ($matched.Count -ne 1 -or $matched[0].status -cne 'completed' -or $matched[0].conclusion -cne 'success') {
        $blockingErrors.Add("Required Main validation controller job '$requiredController' did not complete successfully.")
    }
}
foreach ($job in $checkedJobs) {
    if ($job.name -ceq $ctrlSpec.qualifyJob) { continue }
    if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
        $blockingErrors.Add("Main validation job '$($job.name)' did not succeed ($($job.status)/$($job.conclusion)).")
    }
}

# 4. Evaluate complete cohort (immutable publish for trusted-main-push; strictly read-only for diagnostic).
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
                -Publish:$Publish -SuppressReferencePromotion:($blockingErrors.Count -gt 0) `
                -TerminalControllerJob $MainValidationQualifyJobName `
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

if ($cohortRecord) {
    if ($cohortRecord.validation -cne 'success' -or $cohortRecord.richScaleAcceptance -cne 'complete' -or
        $cohortRecord.unexpectedExecutions -or
        ($cohortRecord.Contains('sourcePolicyCompatible') -and !$cohortRecord.sourcePolicyCompatible) -or
        !$cohortRecord.Contains('timingEvaluation') -or $cohortRecord.timingEvaluation.blocking) {
        $blockingErrors.Add("Complete cohort did not pass policy acceptance (validation=$($cohortRecord.validation), blocking=$($cohortRecord.timingEvaluation.blocking)).")
    }
}

if ($blockingErrors.Count -gt 0) {
    Write-MainValidationQualificationFailure -Errors @($blockingErrors.ToArray())
    $qualifyOutputsWritten = $true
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
    $qualPublicationAttempted = $true
    $qualCommit = Publish-HealthRecord $finalHistory $qualRecord
    $qualPublishedCommit = $qualCommit
    $qualPublishedPath = Get-MainQualificationPath $qualRecord
    $publication = "durable ci-health-data commit $qualCommit ($qualPublishedPath)"
    Assert-SingleMainQualificationInHistory -History $finalHistory -Record $qualRecord
}

$qualRecord | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification.json') -Encoding utf8NoBOM
$summary = Format-MainQualificationSummary $qualRecord $publication
$summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
$qualifyOutputsWritten = $true
} catch {
    if (!$qualifyOutputsWritten) {
        try {
            $failArgs = @{
                Errors = @($_.Exception.Message)
                FailureReason = if ($qualPublicationAttempted) { 'post-publication-error' } else { 'qualification-blocked' }
                PublicationAttempted = [bool]$qualPublicationAttempted
                PublishedCommit = $qualPublishedCommit
                PublishedPath = $qualPublishedPath
            }
            Write-MainValidationQualificationFailure @failArgs
        } catch {
            Write-Warning "Failed writing fallback qualification failure summary: $($_.Exception.Message)"
        }
    }
    throw
}
