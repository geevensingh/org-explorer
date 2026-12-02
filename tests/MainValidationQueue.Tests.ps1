param([switch]$CoreSmoke)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.test-workspaces\mv-queue-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null

$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Assert-Rejected([scriptblock]$Action, [string]$Reason, [string]$ExpectedPattern = '') {
    $caught = $null
    try { & $Action } catch { $caught = $_.Exception.Message }
    Assert ($null -ne $caught) "Main validation queue accepted $Reason."
    if ($ExpectedPattern) {
        Assert ($caught -match $ExpectedPattern) "Refusal for '$Reason' did not match '$ExpectedPattern': $caught"
    }
}
function Invoke-FixtureGit([string]$Directory, [string[]]$Arguments) {
    $output = & git -C $Directory @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed ($($Arguments -join ' ')): $($output -join ' ')" }
    return ($output -join "`n").Trim()
}

try {
    . "$root\eng\LaneHealth.ps1"
    . "$root\eng\MainValidation.ps1"
    . "$root\eng\MainValidationQueue.ps1"

    # --- Slice 1: Durable queue registration, non-superseding A->B->C retention, mainline order, single active cohort & CAS race ---
    $allTypes = Get-LaneHealthRecordTypes
    $cohortTypes = Get-NonUiCohortRecordTypes
    foreach ($recordType in @(
        'main-validation-queue-enqueue',
        'main-validation-queue-claim',
        'main-validation-queue-release',
        'main-validation-queue-incident'
    )) {
        Assert ($allTypes.ContainsKey($recordType)) "LaneHealth record types missing $recordType."
        Assert ($cohortTypes.ContainsKey($recordType)) "NonUiCohort record types missing $recordType."
    }

    # Build an isolated bare remote + working repo with main commits A -> B -> C and feature branch F.
    $remote = Join-Path $fixture 'remote.git'
    $source = Join-Path $fixture 'source'
    & git init --bare --quiet $remote
    & git clone --quiet $remote $source
    $null = Invoke-FixtureGit $source @('checkout', '--quiet', '-b', 'main')
    New-Item -ItemType Directory -Path (Join-Path $source 'eng') -Force | Out-Null
    '{"version":"ci-two-tier-v2"}' | Set-Content (Join-Path $source 'eng\ci-acceptance-policy.json')
    '{"version":"ci-timing-v5"}' | Set-Content (Join-Path $source 'eng\timing-policy.json')
    '{"version":"core-goal-safety-v2"}' | Set-Content (Join-Path $source 'eng\core-timing-policy.json')
    '{"version":"desktop-reading-safety-v2"}' | Set-Content (Join-Path $source 'eng\desktop-timing-policy.json')
    '{"version":"high-resolution-headroom-v2"}' | Set-Content (Join-Path $source 'eng\high-resolution-timing-policy.json')
    '{"version":"rich-note-continuous-v2"}' | Set-Content (Join-Path $source 'eng\note-typing-policy.json')
    'commit A' | Set-Content (Join-Path $source 'change.txt')
    $null = Invoke-FixtureGit $source @('add', '.')
    $null = Invoke-FixtureGit $source @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'Main A')
    $revA = Invoke-FixtureGit $source @('rev-parse', 'HEAD')

    'commit B' | Set-Content (Join-Path $source 'change.txt')
    $null = Invoke-FixtureGit $source @('add', 'change.txt')
    $null = Invoke-FixtureGit $source @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'Main B')
    $revB = Invoke-FixtureGit $source @('rev-parse', 'HEAD')

    'commit C' | Set-Content (Join-Path $source 'change.txt')
    $null = Invoke-FixtureGit $source @('add', 'change.txt')
    $null = Invoke-FixtureGit $source @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'Main C')
    $revC = Invoke-FixtureGit $source @('rev-parse', 'HEAD')
    $null = Invoke-FixtureGit $source @('push', '--quiet', 'origin', 'main')

    $null = Invoke-FixtureGit $source @('checkout', '--quiet', '-b', 'feature/diag')
    'feature diag' | Set-Content (Join-Path $source 'change.txt')
    $null = Invoke-FixtureGit $source @('add', 'change.txt')
    $null = Invoke-FixtureGit $source @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'Feature diag')
    $revF = Invoke-FixtureGit $source @('rev-parse', 'HEAD')
    $null = Invoke-FixtureGit $source @('push', '--quiet', 'origin', 'feature/diag')

    function Open-QueueHistory([string]$Tag, [string]$RemotePath = $remote) {
        $h = Open-HealthHistory (Join-Path $fixture "qh-$Tag-$([guid]::NewGuid().ToString('N').Substring(0, 6)).git") `
            $RemotePath -AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        $h.observationWriterAuthorized = $true
        Set-TimingMainContext $h
        return $h
    }

    $t0 = [DateTimeOffset]'2026-12-01T10:00:00Z'

    function Assert-WorkflowContract {
        $workflowPath = Join-Path $root '.github\workflows\main-validation.yml'
        Assert (Test-Path -LiteralPath $workflowPath -PathType Leaf) 'Missing .github/workflows/main-validation.yml.'
        $wfText = Get-Content -LiteralPath $workflowPath -Raw
        Assert ($wfText -notmatch '(?m)^concurrency:') `
            'main-validation.yml still defines a workflow-level concurrency group which drops intermediate pending runs.'
        foreach ($required in @(
            'name: Main validation',
            'workflows: [Continuous integration]',
            'schedule:',
            "cron: '23 10 * * *'",
            'workflow_dispatch:',
            'diagnostic-manual',
            'queue-drain',
            'queue-status',
            'target_ref:',
            'revision:',
            'candidate_revision:',
            'claim_seq:',
            'queue_state:',
            'needs.plan.outputs.candidate_revision',
            'higher-tier-graph-${{ needs.plan.outputs.candidate_revision }}-${{ github.run_id }}-${{ github.run_attempt }}',
            'UseQueue = $true',
            'DispatchNext = $true',
            '-Stage Release',
            '-DispatchNext',
            'actions: write'
        )) {
            Assert ($wfText.Contains($required)) "main-validation.yml missing required #195 queue/diagnostic contract: $required"
        }
        if ($wfText -match '(?m)^  (pull_request|push):' -or
            $wfText -match '(?m)^\s+paths(?:-ignore)?:' -or
            $wfText -match '(?i)cancel-in-progress:\s*true|--force|--clobber|secrets:\s*inherit') {
            throw 'main-validation.yml has forbidden trigger, cancellation, force or secret inheritance.'
        }
        Assert (([regex]::Matches($wfText, 'Run-HigherTierGraph\.ps1')).Count -eq 1) `
            'main-validation.yml duplicated higher-tier graph runner invocation instead of reusing one unified job.'
        Assert (([regex]::Matches($wfText, 'uses:\s*\./\.github/workflows/rich-cohort-sample\.yml')).Count -eq 5) `
            'main-validation.yml did not reuse rich-cohort-sample.yml across the exact 5 unified cohort sample jobs.'
        $htgBlock = [regex]::Match($wfText, '(?ms)^  higher-tier-graph:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
        Assert ($htgBlock -and !$htgBlock.Contains('contents: write') -and !$htgBlock.Contains('actions: write')) `
            'higher-tier-graph job must not acquire write permissions.'
        foreach ($sampleNum in 1..5) {
            $sBlock = [regex]::Match($wfText, "(?ms)^  rich-sample-${sampleNum}:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
            Assert ($sBlock -and !$sBlock.Contains('contents: write') -and !$sBlock.Contains('actions: write') -and
                $sBlock.Contains('revision: ${{ needs.plan.outputs.candidate_revision }}')) `
                "rich-sample-$sampleNum must reuse candidate_revision without write permissions."
        }
        $ciWfText = Get-Content -LiteralPath (Join-Path $root '.github\workflows\ci.yml') -Raw
        Assert (!$ciWfText.Contains('main-validation-cohort-execution')) `
            'Lower-tier ci.yml became coupled to higher-tier cohort concurrency.'
    }

    if ($CoreSmoke) {
        # Fast CoreSmoke path (~25s): verifies all #195 invariants on one isolated remote + workflow contract.
        Assert-WorkflowContract
        $nt = Resolve-MainValidationTarget -Authority 'diagnostic-nightly' -GitDirectory $remote
        Assert ($nt.revision -ceq $revC -and $nt.sourceBranch -ceq 'main') 'Nightly target did not resolve current main.'
        $bt = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'feature/diag' -GitDirectory $remote
        Assert ($bt.revision -ceq $revF -and $bt.sourceBranch -ceq 'feature/diag') 'Manual branch target did not resolve feature/diag.'
        Assert-Rejected { $null = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'missing/branch' -GitDirectory $remote } 'nonexistent branch'
        Assert-Rejected { $null = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'feature/diag' -Revision $revC -GitDirectory $remote } 'mismatched ref and revision'

        $hs = Open-QueueHistory 'smoke'
        $sA = Add-MainValidationQueueEntry -History $hs -EntryKind 'main-push' -Revision $revA -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1001 -TriggerRunAttempt 1 -CiRunId 401 -CiRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now $t0
        $cA = Request-MainValidationQueueClaim -History $hs -ValidationRunId 1001 -ValidationRunAttempt 1 -ValidationEvent 'workflow_run' -ControllerRevision $revC -ExpectedEntryId $sA.record.entryId -MainCapacity 2 -DiagnosticCapacity 1 -StaleMinutes 60 -Now $t0
        Assert ($cA.claimed -and $cA.claim.claimSeq -eq 1) 'Smoke failed to claim A.'
        $null = Add-MainValidationQueueEntry -History $hs -EntryKind 'main-push' -Revision $revC -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1003 -TriggerRunAttempt 1 -CiRunId 403 -CiRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(1))
        $sB = Add-MainValidationQueueEntry -History $hs -EntryKind 'main-push' -Revision $revB -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1002 -TriggerRunAttempt 1 -CiRunId 402 -CiRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(2))
        $sN = Add-MainValidationQueueEntry -History $hs -EntryKind 'diagnostic-nightly' -Revision $revC -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId 1004 -TriggerRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(3))
        $blocked = Request-MainValidationQueueClaim -History $hs -ValidationRunId 1002 -ValidationRunAttempt 1 -ValidationEvent 'workflow_run' -ControllerRevision $revC -ExpectedEntryId $sB.record.entryId -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(3))
        $st = Get-MainValidationQueueState -History $hs -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(3))
        Assert (!$blocked.claimed -and $st.mainBacklogDepth -eq 2 -and $st.mainAtCapacity -and $st.diagnosticBacklogDepth -eq 1 -and
            $st.pendingMain[0].revision -ceq $revB -and $st.pendingMain[1].revision -ceq $revC) `
            'Smoke did not enforce single active cohort, mainline order [B, C], and separate diagnostic lane.'
        # Capacity exceeded -> visible durable incident + fail closed.
        Assert-Rejected {
            $null = Add-MainValidationQueueEntry -History $hs -EntryKind 'main-push' -Revision $revA -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1009 -TriggerRunAttempt 1 -CiRunId 409 -CiRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(4))
        } 'main queue capacity exceeded' 'capacity.*2/2'
        # Stalled active claim reaped -> unblocks B, diagnostic STILL cannot preempt B!
        $reap = Resolve-MainValidationQueueStaleClaim -History $hs -ObserverRunId 1099 -ObserverRunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(65))
        Assert ($reap.reaped -and $reap.release.disposition -ceq 'stalled-reaped' -and $reap.state.unfinishedValidations.Count -eq 1 -and $reap.state.nextEntry.revision -ceq $revB) `
            'Smoke stale claim reap did not surface unfinished validation or unblock B.'
        $diagPre = Request-MainValidationQueueClaim -History $hs -ValidationRunId 1004 -ValidationRunAttempt 1 -ValidationEvent 'schedule' -ControllerRevision $revC -ExpectedEntryId $sN.record.entryId -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(66))
        Assert (!$diagPre.claimed -and $diagPre.deferredBehindMain) 'Smoke diagnostic preempted pending main candidate B.'
        $dispLog = [Collections.Generic.List[object]]::new()
        $disp = Invoke-MainValidationQueueDispatch -History $hs -RunId 1099 -RunAttempt 1 -ControllerRevision $revC -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(66)) `
            -DispatchWorkflow { param($w, $r, $i) $dispLog.Add(@{ workflow = $w; ref = $r; inputs = $i }) }
        Assert ($disp.dispatched -and $disp.targetEntry.revision -ceq $revB -and $dispLog[0].inputs.mode -ceq 'queue-drain') `
            'Smoke dispatcher did not dispatch queue-drain for B.'
        # Authority tamper checks.
        $badDiag = $sN.record | ConvertTo-Json -Depth 10 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 10
        $badDiag.authority = 'trusted-main-push'
        Assert-Rejected { Assert-MainValidationQueueEnqueue -Record $badDiag -Path (Get-MainValidationQueuePath $badDiag) } 'diagnostic trusted-main-push'
        Write-Host "PASS: Main validation queue core smoke ($checks checks)."
        return
    }

    $h1 = Open-QueueHistory 's1'

    # 1. Enqueue and claim A.
    $enqA = Add-MainValidationQueueEntry -History $h1 -EntryKind 'main-push' -Revision $revA `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1001 -TriggerRunAttempt 1 `
        -CiRunId 401 -CiRunAttempt 1 -ControllerRevision $revC -Now $t0
    Assert ($enqA.enqueued -and $enqA.record.entryKind -ceq 'main-push' -and $enqA.record.authority -ceq 'trusted-main-push') `
        'Failed to durably enqueue main-push candidate A.'

    $claimA = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1001 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_run' -ControllerRevision $revC -ExpectedEntryId $enqA.record.entryId -Now $t0
    Assert ($claimA.claimed -and $claimA.claim.claimSeq -eq 1 -and $claimA.claim.revision -ceq $revA -and $claimA.claim.entryKind -ceq 'main-push') `
        'Candidate A did not claim slot #1.'

    # 2. While A is active, C arrives BEFORE B (out-of-order CI completion); BOTH are retained without cancelling A or dropping either!
    $enqC = Add-MainValidationQueueEntry -History $h1 -EntryKind 'main-push' -Revision $revC `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1003 -TriggerRunAttempt 1 `
        -CiRunId 403 -CiRunAttempt 1 -ControllerRevision $revC -Now ($t0.AddMinutes(1))
    $enqB = Add-MainValidationQueueEntry -History $h1 -EntryKind 'main-push' -Revision $revB `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 1002 -TriggerRunAttempt 1 `
        -CiRunId 402 -CiRunAttempt 1 -ControllerRevision $revC -Now ($t0.AddMinutes(2))
    Assert ($enqC.enqueued -and $enqB.enqueued) 'Main-push candidates B and C were not durably retained while A was active.'

    # Attempting to claim while A is active MUST NOT start a second cohort!
    $blockedB = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1002 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_run' -ControllerRevision $revC -ExpectedEntryId $enqB.record.entryId -Now ($t0.AddMinutes(2))
    Assert (!$blockedB.claimed -and $blockedB.activeClaim.claimSeq -eq 1 -and $blockedB.activeClaim.revision -ceq $revA) `
        'Second cohort claim was allowed while candidate A was still active.'

    # Verify queue state reports mainline first-parent order [B, C], NOT arrival order [C, B]!
    $state1 = Get-MainValidationQueueState -History $h1 -Now ($t0.AddMinutes(2))
    Assert ($null -ne $state1.activeClaim -and $state1.activeClaim.revision -ceq $revA -and
        $state1.pendingMain.Count -eq 2 -and
        $state1.pendingMain[0].revision -ceq $revB -and
        $state1.pendingMain[1].revision -ceq $revC -and
        $state1.mainBacklogDepth -eq 2 -and $state1.mainCapacity -eq 32) `
        'Queue state did not retain B and C in mainline first-parent order while A was active.'

    # 3. Diagnostic nightly & manual arrive while A is active and [B, C] are pending:
    #    Enqueued in separate diagnostic lane; NEVER cancel A, displace B/C, or consume main capacity.
    $enqNightly = Add-MainValidationQueueEntry -History $h1 -EntryKind 'diagnostic-nightly' -Revision $revC `
        -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId 1004 -TriggerRunAttempt 1 `
        -ControllerRevision $revC -Now ($t0.AddMinutes(3))
    $enqManual = Add-MainValidationQueueEntry -History $h1 -EntryKind 'diagnostic-manual' -Revision $revF `
        -SourceBranch 'feature/diag' -TriggerEvent 'workflow_dispatch' -TriggerRunId 1005 -TriggerRunAttempt 1 `
        -ControllerRevision $revC -Now ($t0.AddMinutes(4))
    Assert ($enqNightly.enqueued -and $enqNightly.record.authority -ceq 'trusted-controller-observation' -and $null -eq $enqNightly.record.ciRunId -and
        $enqManual.enqueued -and $enqManual.record.authority -ceq 'trusted-controller-observation' -and $null -eq $enqManual.record.ciRunId) `
        'Diagnostic entries failed to enqueue cleanly with non-authoritative observation identity.'

    $state2 = Get-MainValidationQueueState -History $h1 -Now ($t0.AddMinutes(4))
    Assert ($state2.mainBacklogDepth -eq 2 -and $state2.diagnosticBacklogDepth -eq 2 -and
        $state2.pendingMain[0].revision -ceq $revB -and $state2.pendingMain[1].revision -ceq $revC) `
        'Diagnostic entries displaced main-push candidates or consumed main queue capacity.'

    # 4. Release A -> diagnostic STILL cannot preempt pending main [B, C]; C cannot jump ahead of B!
    $relA = Complete-MainValidationQueueClaim -History $h1 -ClaimSeq 1 -Disposition 'qualified' `
        -Reason 'Commit A qualified cleanly' -ReleasedByRunId 1001 -ReleasedByRunAttempt 1 `
        -ControllerRevision $revC -Now ($t0.AddMinutes(30))
    Assert ($relA.released -and $relA.release.disposition -ceq 'qualified' -and $relA.nextEntry.revision -ceq $revB) `
        'Releasing A did not select B (next in mainline order) over C and diagnostic runs.'

    $diagPreempt = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1004 -ValidationRunAttempt 1 `
        -ValidationEvent 'schedule' -ControllerRevision $revC -ExpectedEntryId $enqNightly.record.entryId -Now ($t0.AddMinutes(31))
    Assert (!$diagPreempt.claimed -and $diagPreempt.deferredBehindMain) `
        'Diagnostic nightly run preempted queued main-push candidates!'

    $jumpC = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1003 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_run' -ControllerRevision $revC -ExpectedEntryId $enqC.record.entryId -Now ($t0.AddMinutes(31))
    Assert (!$jumpC.claimed) 'Later main commit C jumped ahead of earlier pending mainline ancestor B!'

    # Drain B -> C -> nightly -> manual in strict priority & mainline order!
    $claimB = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1006 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_dispatch' -ControllerRevision $revC -Now ($t0.AddMinutes(32))
    Assert ($claimB.claimed -and $claimB.claim.claimSeq -eq 2 -and $claimB.claim.revision -ceq $revB -and $claimB.claim.entryKind -ceq 'main-push') `
        'Queue drain did not claim B next in mainline order.'
    $relB = Complete-MainValidationQueueClaim -History $h1 -ClaimSeq 2 -Disposition 'qualified' `
        -Reason 'Commit B qualified' -ReleasedByRunId 1006 -ReleasedByRunAttempt 1 -ControllerRevision $revC -Now ($t0.AddMinutes(60))
    Assert ($relB.nextEntry.revision -ceq $revC -and $relB.nextEntry.entryKind -ceq 'main-push') `
        'After B finished, next candidate was not C.'

    $claimC = Request-MainValidationQueueClaim -History $h1 -ValidationRunId 1007 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_dispatch' -ControllerRevision $revC -Now ($t0.AddMinutes(61))
    Assert ($claimC.claimed -and $claimC.claim.claimSeq -eq 3 -and $claimC.claim.revision -ceq $revC) `
        'Queue drain did not claim C after B.'
    $relC = Complete-MainValidationQueueClaim -History $h1 -ClaimSeq 3 -Disposition 'qualified' `
        -Reason 'Commit C qualified' -ReleasedByRunId 1007 -ReleasedByRunAttempt 1 -ControllerRevision $revC -Now ($t0.AddMinutes(90))
    Assert ($relC.nextEntry.entryKind -ceq 'diagnostic-nightly') `
        'After main queue emptied, next entry was not the earliest waiting diagnostic run.'

    # 5. Concurrent CAS claim race: two independent readers both see slot #4 free; ONLY ONE wins!
    $raceReader1 = Open-QueueHistory 'race1'
    $raceReader2 = Open-QueueHistory 'race2'
    $winClaim = Request-MainValidationQueueClaim -History $raceReader1 -ValidationRunId 1008 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_dispatch' -ControllerRevision $revC -Now ($t0.AddMinutes(91))
    $loseClaim = Request-MainValidationQueueClaim -History $raceReader2 -ValidationRunId 1009 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_dispatch' -ControllerRevision $revC -Now ($t0.AddMinutes(91))
    Assert ($winClaim.claimed -and $winClaim.claim.claimSeq -eq 4 -and $winClaim.claim.entryKind -ceq 'diagnostic-nightly') `
        'First concurrent claim did not win slot #4.'
    Assert (!$loseClaim.claimed -and $loseClaim.activeClaim.claimSeq -eq 4 -and $loseClaim.activeClaim.validationRunId -ceq '1008') `
        'Second concurrent claimer did not fail closed and observe the winning active claim.'

    # Re-open fresh history to confirm full queue history validation passes cleanly!
    $verifiedHistory = Open-QueueHistory 'verify'
    $summaryMd = Format-MainValidationQueueSummary (Get-MainValidationQueueState -History $verifiedHistory -Now ($t0.AddMinutes(92)))
    Assert ($summaryMd.Contains('Main validation queue') -and $summaryMd.Contains('diagnostic-nightly')) `
        'Queue summary did not surface active diagnostic claim cleanly.'

    # 6. History tamper / authority refusal checks!
    $badDiagEnqueue = $enqNightly.record | ConvertTo-Json -Depth 15 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 15
    $badDiagEnqueue.authority = 'trusted-main-push'
    Assert-Rejected {
        Assert-MainValidationQueueEnqueue -Record $badDiagEnqueue -Path (Get-MainValidationQueuePath $badDiagEnqueue)
    } 'diagnostic enqueue claiming trusted-main-push authority'

    $badMainEnqueue = $enqA.record | ConvertTo-Json -Depth 15 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 15
    $badMainEnqueue.triggerEvent = 'workflow_dispatch'
    Assert-Rejected {
        Assert-MainValidationQueueEnqueue -Record $badMainEnqueue -Path (Get-MainValidationQueuePath $badMainEnqueue)
    } 'main-push enqueue triggered by workflow_dispatch instead of workflow_run'

    Write-Host "PASS: Main validation queue Slice 1 ($checks checks)."

    # --- Slice 2: Capacity limits, visible incidents, stalled/unfinished reaping & dispatcher ---
    # Add main commit D to the isolated repo.
    $null = Invoke-FixtureGit $source @('checkout', '--quiet', 'main')
    'commit D' | Set-Content (Join-Path $source 'change.txt')
    $null = Invoke-FixtureGit $source @('add', 'change.txt')
    $null = Invoke-FixtureGit $source @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'Main D')
    $revD = Invoke-FixtureGit $source @('rev-parse', 'HEAD')
    $null = Invoke-FixtureGit $source @('push', '--quiet', 'origin', 'main')

    # Isolated fresh remote for Slice 2 capacity + stall + dispatch tests.
    $remote2 = Join-Path $fixture 'remote2.git'
    & git init --bare --quiet $remote2
    $null = Invoke-FixtureGit $source @('remote', 'set-url', 'origin', $remote2)
    $null = Invoke-FixtureGit $source @('push', '--quiet', 'origin', 'main', 'feature/diag')

    $h2 = Open-QueueHistory 's2' $remote2
    $s2t0 = [DateTimeOffset]'2026-12-01T12:00:00Z'

    # Enqueue & claim A (active), then enqueue B and C (fills MainCapacity = 2).
    $s2A = Add-MainValidationQueueEntry -History $h2 -EntryKind 'main-push' -Revision $revA `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 2001 -TriggerRunAttempt 1 `
        -CiRunId 501 -CiRunAttempt 1 -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now $s2t0
    $s2ClaimA = Request-MainValidationQueueClaim -History $h2 -ValidationRunId 2001 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_run' -ControllerRevision $revD -ExpectedEntryId $s2A.record.entryId `
        -MainCapacity 2 -DiagnosticCapacity 1 -StaleMinutes 120 -Now $s2t0
    Assert ($s2ClaimA.claimed -and $s2ClaimA.claim.claimSeq -eq 1) 'Slice 2 failed to claim A.'

    $null = Add-MainValidationQueueEntry -History $h2 -EntryKind 'main-push' -Revision $revB `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 2002 -TriggerRunAttempt 1 `
        -CiRunId 502 -CiRunAttempt 1 -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(1))
    $null = Add-MainValidationQueueEntry -History $h2 -EntryKind 'main-push' -Revision $revC `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 2003 -TriggerRunAttempt 1 `
        -CiRunId 503 -CiRunAttempt 1 -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(2))

    # 3rd pending main candidate D hits MainCapacity=2 -> fails closed AND records durable capacity-exceeded incident!
    Assert-Rejected {
        $null = Add-MainValidationQueueEntry -History $h2 -EntryKind 'main-push' -Revision $revD `
            -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 2004 -TriggerRunAttempt 1 `
            -CiRunId 504 -CiRunAttempt 1 -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(3))
    } 'main-push candidate exceeding queue capacity' 'capacity.*2/2'

    $capState = Get-MainValidationQueueState -History $h2 -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(3))
    Assert ($capState.mainAtCapacity -and $capState.mainBacklogDepth -eq 2 -and
        @($capState.incidents | Where-Object { $_.incidentKind -ceq 'capacity-exceeded' -and $_.revision -ceq $revD }).Count -eq 1) `
        'Main queue capacity breach did not record a durable visible capacity-exceeded incident.'

    # Separate diagnostic capacity (1): fills independently and never consumes or overwrites main backlog!
    $null = Add-MainValidationQueueEntry -History $h2 -EntryKind 'diagnostic-nightly' -Revision $revD `
        -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId 2005 -TriggerRunAttempt 1 `
        -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(4))
    Assert-Rejected {
        $null = Add-MainValidationQueueEntry -History $h2 -EntryKind 'diagnostic-manual' -Revision $revF `
            -SourceBranch 'feature/diag' -TriggerEvent 'workflow_dispatch' -TriggerRunId 2006 -TriggerRunAttempt 1 `
            -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(5))
    } 'diagnostic candidate exceeding separate diagnostic capacity' 'capacity.*1/1'

    # Stale claim check while A is still live (in_progress and within 120m window) -> NOT reaped!
    $liveApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/2001/attempts/1') {
            return @{ id = 2001; run_attempt = 1; status = 'in_progress'; conclusion = $null }
        }
        throw "Unexpected Slice 2 API call: $Endpoint"
    }
    $notStale = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2090 -ObserverRunAttempt 1 `
        -ControllerRevision $revD -ReadApi $liveApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(60))
    Assert (!$notStale.reaped -and !$notStale.stalled) 'Live active claim within stale deadline was prematurely reaped.'

    # Stale claim check after 120m timeout -> visibly reaped as stalled-reaped + claim-stalled incident, unblocking B!
    $reapedTimeout = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2091 -ObserverRunAttempt 1 `
        -ControllerRevision $revD -ReadApi $liveApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(125))
    Assert ($reapedTimeout.reaped -and $reapedTimeout.stalled -and
        $reapedTimeout.release.disposition -ceq 'stalled-reaped' -and
        $reapedTimeout.incident.incidentKind -ceq 'claim-stalled' -and
        $reapedTimeout.state.unfinishedValidations.Count -eq 1 -and
        $reapedTimeout.state.nextEntry.revision -ceq $revB) `
        'Timed-out active claim was not visibly reaped and surfaced in unfinishedValidations.'

    # Claim B; now simulate run 2002 dying/cancelling on GitHub BEFORE timeout -> live run inspection reaps immediately!
    $claimB2 = Request-MainValidationQueueClaim -History $h2 -ValidationRunId 2010 -ValidationRunAttempt 1 `
        -ValidationEvent 'workflow_dispatch' -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -StaleMinutes 120 -Now ($s2t0.AddMinutes(126))
    Assert ($claimB2.claimed -and $claimB2.claim.claimSeq -eq 2 -and $claimB2.claim.revision -ceq $revB) 'B did not claim slot #2 after A stalled.'

    # Main backlog is now 1/2 (C only), so D can NOW be admitted EVEN THOUGH diagnostic queue is still 1/1!
    $enqD2 = Add-MainValidationQueueEntry -History $h2 -EntryKind 'main-push' -Revision $revD `
        -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 2011 -TriggerRunAttempt 1 `
        -CiRunId 504 -CiRunAttempt 1 -ControllerRevision $revD -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(127))
    Assert ($enqD2.enqueued) 'Main-push candidate D was blocked by full diagnostic queue after main capacity freed.'

    $cancelledApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/2010/attempts/1') {
            return @{ id = 2010; run_attempt = 1; status = 'completed'; conclusion = 'cancelled' }
        }
        throw "Unexpected Slice 2 cancelled API call: $Endpoint"
    }
    $reapedDead = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2092 -ObserverRunAttempt 1 `
        -ControllerRevision $revD -ReadApi $cancelledApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(130))
    Assert ($reapedDead.reaped -and $reapedDead.release.disposition -ceq 'stalled-reaped' -and
        $reapedDead.release.reason.Contains('cancelled') -and
        $reapedDead.state.unfinishedValidations.Count -eq 2 -and
        $reapedDead.state.nextEntry.revision -ceq $revC) `
        'Abandoned completed/cancelled active run was not reaped before timeout.'

    # Explicit dispatcher: dispatches queue-drain for C when slot is free, records dispatch-failed incident on transient API error!
    $dispatchCalls = [Collections.Generic.List[object]]::new()
    $okDispatch = Invoke-MainValidationQueueDispatch -History $h2 -RunId 2092 -RunAttempt 1 -ControllerRevision $revD `
        -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(131)) `
        -DispatchWorkflow { param($Workflow, $Ref, $Inputs) $dispatchCalls.Add(@{ workflow = $Workflow; ref = $Ref; inputs = $Inputs }) }
    Assert ($okDispatch.dispatched -and $okDispatch.targetEntry.revision -ceq $revC -and
        $dispatchCalls.Count -eq 1 -and $dispatchCalls[0].workflow -ceq 'main-validation.yml' -and
        $dispatchCalls[0].ref -ceq 'main' -and $dispatchCalls[0].inputs.mode -ceq 'queue-drain') `
        'Queue dispatcher did not invoke queue-drain on main for next pending main candidate C.'

    Assert-Rejected {
        $null = Invoke-MainValidationQueueDispatch -History $h2 -RunId 2093 -RunAttempt 1 -ControllerRevision $revD `
            -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(132)) `
            -DispatchWorkflow { param($Workflow, $Ref, $Inputs) throw 'Simulated HTTP 503 dispatch failure' }
    } 'transient dispatch failure' 'dispatch'
    $afterDispFail = Get-MainValidationQueueState -History $h2 -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(132))
    Assert (@($afterDispFail.incidents | Where-Object { $_.incidentKind -ceq 'dispatch-failed' }).Count -eq 1 -and
        $afterDispFail.pendingMain[0].revision -ceq $revC) `
        'Failed dispatch did not record visible dispatch-failed incident or dropped candidate C.'

    $summary2 = Format-MainValidationQueueSummary $afterDispFail
    Assert ($summary2.Contains('Unfinished / stalled validations') -and
        $summary2.Contains('capacity-exceeded') -and
        $summary2.Contains('claim-stalled') -and
        $summary2.Contains('dispatch-failed')) `
        'Queue summary failed to surface unfinished validations and queue incidents visibly.'

    Write-Host "PASS: Main validation queue Slice 2 ($checks checks)."

    # --- Slice 3.1: Target resolution for diagnostic-nightly and diagnostic-manual ---
    $nightlyTarget = Resolve-MainValidationTarget -Authority 'diagnostic-nightly' -GitDirectory $remote2
    Assert ($nightlyTarget.revision -ceq $revD -and $nightlyTarget.sourceBranch -ceq 'main') `
        'Nightly target resolution did not resolve current main tip.'

    $branchTarget = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'feature/diag' -GitDirectory $remote2
    Assert ($branchTarget.revision -ceq $revF -and $branchTarget.sourceBranch -ceq 'feature/diag') `
        'Manual branch target resolution did not resolve pushed branch feature/diag.'

    $shaTarget = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -Revision $revF -GitDirectory $remote2
    Assert ($shaTarget.revision -ceq $revF) 'Manual exact commit resolution failed for pushed SHA.'

    Assert-Rejected {
        $null = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'nonexistent/branch' -GitDirectory $remote2
    } 'nonexistent branch for manual diagnostic'
    Assert-Rejected {
        $null = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -TargetRef 'feature/diag' -Revision $revD -GitDirectory $remote2
    } 'mismatched target_ref and revision for manual diagnostic'
    Assert-Rejected {
        $null = Resolve-MainValidationTarget -Authority 'diagnostic-manual' -Revision 'not-a-sha' -GitDirectory $remote2
    } 'malformed revision for manual diagnostic'

    # --- Slice 4: Unified main-validation.yml workflow contract ---
    Assert-WorkflowContract
    Write-Host "PASS: Main validation queue Slice 4 ($checks checks)."

    # --- Slice 3.2+: End-to-end Invoke-MainValidation.ps1 queue admission, non-preemption, release & queue-drain! ---
    $remote3 = Join-Path $fixture 'remote3.git'
    & git init --bare --quiet $remote3
    $null = Invoke-FixtureGit $source @('remote', 'set-url', 'origin', $remote3)
    $null = Invoke-FixtureGit $source @('push', '--quiet', 'origin', 'main', 'feature/diag')

    function New-QueueCiFixture([string]$Revision, [long]$CiRunId, [int]$CiAttempt = 1) {
        $workerDefs = @(
            @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models'; selection = 'Category!=HigherTierGraph' },
            @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence'; selection = 'Category!=Performance' },
            @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)'; selection = 'desktop-people' },
            @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)'; selection = 'desktop-workspace' },
            @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)'; selection = 'high-resolution-reading' },
            @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)'; selection = 'high-resolution-context' }
        )
        $jobs = @(); $rows = @()
        for ($i = 0; $i -lt $workerDefs.Count; $i++) {
            $d = $workerDefs[$i]; $jid = [int]($CiRunId * 100 + $i + 1); $aid = [string]($CiRunId * 100 + 50 + $i)
            $jobs += @{ id = $jid; name = $d.job; status = 'completed'; conclusion = 'success' }
            $rows += [ordered]@{
                worker = $d.worker; lane = $d.lane; partition = $d.partition
                dependencyResult = 'success'; effectiveStatus = 'completed'; effectiveResult = 'success'
                effectiveJobId = $jid; originAttempt = [string]$CiAttempt; producerAttempt = [string]$CiAttempt; execution = 'new'
                artifactId = $aid; artifactName = "$($d.worker)-attempt-$CiAttempt"
                originAuthenticated = $true; accepted = $true; reason = $null; selection = $d.selection
            }
        }
        $jobs += @{ id = [int]($CiRunId * 100 + 99); name = 'CI'; status = 'completed'; conclusion = 'success' }
        $sel = [ordered]@{
            schemaVersion = 2; contractVersion = 'ci-two-tier-v2'; repository = 'geevensingh/org-explorer'
            revision = $Revision; runId = [string]$CiRunId; runHeadRevision = $Revision; consumingAttempt = [string]$CiAttempt
            accepted = $true; hasReusedWorkers = $false; tier = 'lower-tier-ci'
            sourcePolicies = [ordered]@{ acceptance = 'ci-two-tier-v2'; core = 'core-goal-safety-v2'; desktop = 'desktop-reading-safety-v2'; highResolution = 'high-resolution-headroom-v2' }
            selections = [ordered]@{
                core = 'Category!=HigherTierGraph'; coreSelectionId = 'lower-tier-core-v1'; filesystem = 'Category!=Performance'
                desktopPeople = 'desktop-people'; desktopWorkspace = 'desktop-workspace'
                highResolutionReading = 'high-resolution-reading'; highResolutionContext = 'high-resolution-context'
                higherTierGraphExcluded = 'Category=HigherTierGraph'; higherTierGraphSelectionId = 'higher-tier-graph-v1'
            }
            workers = $rows; errors = @()
        }
        $run = @{
            id = $CiRunId; run_attempt = $CiAttempt; head_sha = $Revision; event = 'push'; head_branch = 'main'
            path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        $selArtId = [int]($CiRunId * 100 + 90)
        $selDir = Join-Path $fixture "q3-sel-$CiRunId-$CiAttempt"
        New-Item -ItemType Directory -Path $selDir -Force | Out-Null
        $sel | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $selDir 'selection.json') -Encoding utf8NoBOM
        $art = @{
            id = $selArtId; name = "ci-selection-attempt-$CiAttempt"; expired = $false; size_in_bytes = 2048
            digest = 'sha256:' + ('1' * 64)
            workflow_run = @{ id = $CiRunId; head_sha = $Revision; repository_id = 7; head_repository_id = 7 }
        }
        return @{ run = $run; latestRun = $run.Clone(); jobs = $jobs; artifacts = @($art); selectionDir = $selDir; selectionArtifactId = [string]$selArtId }
    }

    $global:MvQueueE2e = @{
        remote = $remote3
        ciRuns = @{}
        mvRuns = @{}
        evidenceById = @{}
        evidenceByName = @{}
        dispatches = [Collections.Generic.List[object]]::new()
    }
    foreach ($pair in @(@($revA, 601), @($revB, 602), @($revC, 603))) {
        $f = New-QueueCiFixture -Revision $pair[0] -CiRunId $pair[1] -CiAttempt 1
        $global:MvQueueE2e.ciRuns["$($pair[1])-1"] = $f
        $global:MvQueueE2e.evidenceById[$f.selectionArtifactId] = $f.selectionDir
    }
    function Register-MvRun([long]$RunId, [string]$Event, [string]$HeadBranch, [string]$HeadSha, [string]$Status = 'in_progress', [string]$Conclusion = $null) {
        $r = @{
            id = $RunId; run_attempt = 1; head_sha = $HeadSha; event = $Event; head_branch = $HeadBranch
            path = '.github/workflows/main-validation.yml'; status = $Status; conclusion = $Conclusion
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        $global:MvQueueE2e.mvRuns["$RunId-1"] = @{ run = $r; latestRun = $r.Clone(); jobs = @(); artifacts = @() }
    }
    Register-MvRun 3001 'workflow_run' 'main' $revD
    Register-MvRun 3002 'workflow_run' 'main' $revD
    Register-MvRun 3003 'workflow_run' 'main' $revD
    Register-MvRun 3004 'schedule' 'main' $revD
    Register-MvRun 3005 'workflow_dispatch' 'feature/diag' $revF
    Register-MvRun 3006 'workflow_dispatch' 'main' $revD
    Register-MvRun 3007 'schedule' 'main' $revD
    Register-MvRun 3008 'workflow_dispatch' 'feature/diag' $revF

    function gh {
        $global:LASTEXITCODE = 0
        if ($args[0] -ceq 'run' -and $args[1] -ceq 'download') {
            $name = $args[[Array]::IndexOf($args, '--name') + 1]
            $dest = $args[[Array]::IndexOf($args, '--dir') + 1]
            New-Item -ItemType Directory -Path $dest -Force | Out-Null
            Copy-Item -Path (Join-Path $global:MvQueueE2e.evidenceByName[$name] '*') -Destination $dest -Recurse
            return
        }
        $endpoint = $args[1]
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') {
            $entries = @(& git "--git-dir=$($global:MvQueueE2e.remote)" ls-tree -r $Matches.rev -- eng/ 2>$null)
            $tree = @()
            foreach ($line in $entries) {
                if ($line -cmatch '^[0-9]+ blob (?<sha>[0-9a-f]{40})\t(?<path>.+)$') {
                    $tree += @{ path = $Matches.path; type = 'blob'; sha = $Matches.sha }
                }
            }
            @{ truncated = $false; tree = $tree } | ConvertTo-Json -Depth 10; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/git/blobs/(?<sha>[0-9a-f]{40})$') {
            $text = (& git "--git-dir=$($global:MvQueueE2e.remote)" cat-file blob $Matches.sha) -join "`n"
            @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } | ConvertTo-Json; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)/jobs\?per_page=100$') {
            $k = "$($Matches.id)-$($Matches.att)"
            $jobs = if ($global:MvQueueE2e.ciRuns.ContainsKey($k)) { $global:MvQueueE2e.ciRuns[$k].jobs } else { $global:MvQueueE2e.mvRuns[$k].jobs }
            ConvertTo-Json -InputObject @(@{ total_count = $jobs.Count; jobs = $jobs }) -Depth 20; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/artifacts\?per_page=100$') {
            $arts = $null
            foreach ($k in $global:MvQueueE2e.ciRuns.Keys) { if ($k -clike "$($Matches.id)-*") { $arts = $global:MvQueueE2e.ciRuns[$k].artifacts; break } }
            if ($null -eq $arts) {
                foreach ($k in $global:MvQueueE2e.mvRuns.Keys) { if ($k -clike "$($Matches.id)-*") { $arts = $global:MvQueueE2e.mvRuns[$k].artifacts; break } }
            }
            ConvertTo-Json -InputObject @(@{ artifacts = @($arts) }) -Depth 20; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)$') {
            $k = "$($Matches.id)-$($Matches.att)"
            $r = if ($global:MvQueueE2e.ciRuns.ContainsKey($k)) { $global:MvQueueE2e.ciRuns[$k].run } else { $global:MvQueueE2e.mvRuns[$k].run }
            $r | ConvertTo-Json -Depth 15; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)$') {
            foreach ($k in $global:MvQueueE2e.ciRuns.Keys) { if ($k -clike "$($Matches.id)-*") { $global:MvQueueE2e.ciRuns[$k].latestRun | ConvertTo-Json -Depth 15; return } }
            foreach ($k in $global:MvQueueE2e.mvRuns.Keys) { if ($k -clike "$($Matches.id)-*") { $global:MvQueueE2e.mvRuns[$k].latestRun | ConvertTo-Json -Depth 15; return } }
        }
        throw "Unexpected Slice 3 gh API call: $($args -join ' ')"
    }
    $q3DownloadById = {
        param($Repository, $ArtifactId, $Destination)
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        Copy-Item -Path (Join-Path $global:MvQueueE2e.evidenceById[[string]$ArtifactId] '*') -Destination $Destination -Recurse
    }
    $q3Dispatch = {
        param($Workflow, $Ref, $Inputs)
        $global:MvQueueE2e.dispatches.Add(@{ workflow = $Workflow; ref = $Ref; inputs = $Inputs })
    }

    try {
        # A claims immediately; B and C enqueue cleanly without cancelling A; nightly & manual branch diagnostic NEVER preempt!
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue `
            -Revision $revA -CiRunId 601 -CiRunAttempt 1 -ValidationRunId 3001 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-plan-A') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remote3 `
            -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pA = Get-Content (Join-Path $fixture 's3-plan-A\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pA.collect -eq $true -and $pA.claimSeq -eq 1 -and $pA.candidateRevision -ceq $revA -and $pA.authority -ceq 'trusted-main-push') `
            'Invoke-MainValidation Plan did not claim A on slot #1.'

        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue `
            -Revision $revC -CiRunId 603 -CiRunAttempt 1 -ValidationRunId 3003 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-plan-C') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remote3 `
            -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pC = Get-Content (Join-Path $fixture 's3-plan-C\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pC.collect -eq $false -and $pC.queueState -ceq 'queued') 'C started concurrently or failed to queue while A was active.'

        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue `
            -Revision $revB -CiRunId 602 -CiRunAttempt 1 -ValidationRunId 3002 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-plan-B') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remote3 `
            -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pB = Get-Content (Join-Path $fixture 's3-plan-B\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pB.collect -eq $false -and $pB.queueState -ceq 'queued') 'B started concurrently or failed to queue while A was active.'

        # Nightly arrives while A is active and [B, C] queued -> defers without preempting or starting cohort!
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent schedule -Authority diagnostic-nightly -UseQueue `
            -ControllerRef 'refs/heads/main' -ValidationRunId 3004 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-plan-nightly') -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3 -DispatchWorkflow $q3Dispatch
        $pNightly = Get-Content (Join-Path $fixture 's3-plan-nightly\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pNightly.collect -eq $false -and $pNightly.queueState -ceq 'deferred-behind-main' -and $pNightly.authority -ceq 'diagnostic-nightly') `
            'Nightly diagnostic preempted or overlapped active main-push cohort.'

        # Read-only manual diagnostic on feature branch arrives while main is active -> refuses to overlap AND writes ZERO commits to ci-health-data!
        $tipBeforeBranchDiag = (& git "--git-dir=$remote3" rev-parse refs/heads/ci-health-data).Trim()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode diagnostic-manual `
            -Authority diagnostic-manual -ControllerRef 'refs/heads/feature/diag' -TargetRef 'feature/diag' `
            -ValidationRunId 3005 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's3-plan-branch-busy') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3
        $tipAfterBranchDiag = (& git "--git-dir=$remote3" rev-parse refs/heads/ci-health-data).Trim()
        $pBranchBusy = Get-Content (Join-Path $fixture 's3-plan-branch-busy\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pBranchBusy.collect -eq $false -and $pBranchBusy.queueState -ceq 'deferred-behind-main' -and
            $tipAfterBranchDiag -ceq $tipBeforeBranchDiag) `
            'Read-only feature-branch diagnostic preempted main or mutated ci-health-data.'

        # Release A -> dispatches queue-drain -> queue-drain claims B (mainline order, ahead of C and nightly)!
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Release -ClaimSeq 1 -Disposition qualified `
            -Reason 'A completed' -ValidationRunId 3001 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-rel-A') -AllowLocalFixture -HistoryRemote $remote3 `
            -DispatchNext -DispatchWorkflow $q3Dispatch
        Assert ($global:MvQueueE2e.dispatches.Count -eq 1 -and $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            'Release of A did not dispatch queue-drain for waiting main candidate B.'

        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue `
            -ControllerRef 'refs/heads/main' -ValidationRunId 3006 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-plan-drain-B') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3 `
            -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pDrainB = Get-Content (Join-Path $fixture 's3-plan-drain-B\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pDrainB.collect -eq $true -and $pDrainB.claimSeq -eq 2 -and $pDrainB.candidateRevision -ceq $revB -and
            $pDrainB.ciRunId -ceq '602' -and $pDrainB.authority -ceq 'trusted-main-push') `
            'Queue-drain did not claim B next in mainline order with its bound lower-tier CI.'

        # Unqueued workflow_dispatch MUST be rejected if it tries to run authoritative Qualify!
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority trusted-main-push `
                -Revision $revC -CiRunId 603 -CiRunAttempt 1 -ValidationRunId 3008 -ValidationRunAttempt 1 `
                -WorkingDirectory (Join-Path $fixture 's3-forged-dispatch') -ApprovedPolicyVersion ci-timing-v5 `
                -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById
        } 'unqueued workflow_dispatch attempting authoritative main-push qualification'

        Write-Host "PASS: Main validation queue Slice 3 core ($checks checks)."

        # Full end-to-end rich cohort verification for:
        # (a) Queued main-push B via queue-drain -> durable main-qualification passing Assert-MainQualificationProof!
        # (b) Diagnostic nightly against unchanged main -> zero canonical ci-health-data writes, verifiable diagnostic-validation record!
        # (c) Diagnostic manual on pushed feature branch feature/diag (NO lower-tier CI!) -> Read-DiagnosticValidationProof passes for #197 rehearsal!
        . "$PSScriptRoot\UiScaleUnionFixture.ps1"
        function Add-FullQueueSample([string]$Revision, [long]$ValRunId, [int]$Number, [double]$Seconds = 150.0, [double]$Latency = 500.0) {
            $cohortId = "$Revision-$ValRunId-1"
            $sampleDir = Join-Path $fixture "q3-samp-$ValRunId-$Number"
            $nonUiDir = Join-Path $sampleDir 'non-ui'
            $nonUiInv = [guid]::NewGuid().ToString('N')
            $nonUiRun = Join-Path $nonUiDir "run-$nonUiInv"
            New-Item -ItemType Directory -Path $nonUiRun -Force | Out-Null
            $nonUiReport = [ordered]@{
                schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
                cohortId = $cohortId; sample = $Number; invocationId = $nonUiInv; runId = [string]$ValRunId; runAttempt = '1'
                filter = 'Category=Performance'; requiredTests = @($PerformanceTests)
                outcome = 'success'; observedOutcome = 'success'; verificationOutcome = 'success'; diagnosticOnly = $false
                phase = 'finished'; trackedChanges = $false; untrackedChanges = $false
                policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
                cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
                ceilingSeconds = 660; observationSeconds = 660; executionSeconds = $Seconds; runDirectory = "run-$nonUiInv"
                startedAt = '2026-12-01T10:00:00Z'; completedAt = ([DateTimeOffset]'2026-12-01T10:00:00Z').AddSeconds($Seconds).ToString('O')
                steps = @(@{ name = 'restore'; seconds = 10.0; exitCode = 0 }, @{ name = 'test'; seconds = ($Seconds - 10.0); exitCode = 0 })
                configuration = @{
                    workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
                    sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
                    processors = 4; image = 'win25'; imageVersion = '20261116'; powershell = '7.6'
                    setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
                }
            }
            $nonUiJson = $nonUiReport | ConvertTo-Json -Depth 20
            [IO.File]::WriteAllText((Join-Path $nonUiDir 'result.json'), $nonUiJson, [Text.UTF8Encoding]::new($false))
            [IO.File]::WriteAllText((Join-Path $nonUiRun 'result.json'), $nonUiJson, [Text.UTF8Encoding]::new($false))
            "<TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`"><Results><UnitTestResult testName=`"$($PerformanceTests[0])`" outcome=`"Passed`" /></Results><ResultSummary outcome=`"Completed`"><Counters total=`"1`" executed=`"1`" passed=`"1`" failed=`"0`" notExecuted=`"0`" /></ResultSummary></TestRun>" |
                Set-Content -LiteralPath (Join-Path $nonUiRun 'results.trx') -Encoding utf8NoBOM
            $logLines = @($NonUiCohortPhases | ForEach-Object { "SCALE END $_; outcome=Passed; ms=10.0; detail=ok" })
            $logLines += 'SCALE ORDINARY-PROFILE ' + (@{ samplesMs = @($Latency) * 21; p95Ms = $Latency; budgetMs = 1000; percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' } | ConvertTo-Json -Compress)
            $logLines | Set-Content -LiteralPath (Join-Path $nonUiRun 'scale-measurements.log') -Encoding utf8NoBOM

            $rich = New-UiScaleUnionFixture (Join-Path $sampleDir 'rich') $Revision ([string]$ValRunId) '1' `
                -RunName ('run-' + [guid]::NewGuid().ToString('N')) -TailRunName ('run-' + [guid]::NewGuid().ToString('N')) `
                -TimingPolicyVersion ci-timing-v5 -TypingVersion rich-note-continuous-v2
            foreach ($worker in @('prefix', 'tail')) {
                $rPath = Join-Path $rich[$worker] 'result.json'
                $d = Get-Content $rPath -Raw | ConvertFrom-Json -AsHashtable -Depth 20
                $d.cohortId = $cohortId; $d.sample = $Number
                $d.executionSeconds = $Seconds; $d.startedAt = $nonUiReport.startedAt; $d.completedAt = $nonUiReport.completedAt
                $d | ConvertTo-Json -Depth 20 | Set-Content $rPath
                $d | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $rich[$worker] "$($d.runDirectory)\result.json")
            }
            $rich.union = Join-Path $sampleDir 'union'
            & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
                -ExpectedRevision $Revision -RunId ([string]$ValRunId) -RunAttempt '1' `
                -ResultsDirectory $rich.union -CohortId $cohortId -Sample $Number `
                -ExpectedPolicyVersion ci-timing-v5 -ExpectedTypingVersion rich-note-continuous-v2

            $entry = $global:MvQueueE2e.mvRuns["$ValRunId-1"]
            $base = [int]($ValRunId * 1000 + $Number * 20)
            foreach ($w in @('non-ui', 'prefix', 'tail', 'union')) {
                $idx = [array]::IndexOf(@('non-ui', 'prefix', 'tail', 'union'), $w)
                $artName = if ($w -ceq 'non-ui') { "non-ui-cohort-$cohortId-sample-$Number" } else { "rich-cohort-$cohortId-sample-$Number-$w" }
                $srcDir = if ($w -ceq 'non-ui') { $nonUiDir } else { $rich[$w] }
                $global:MvQueueE2e.evidenceByName[$artName] = $srcDir
                $global:MvQueueE2e.evidenceById[[string]($base + 10 + $idx)] = $srcDir
                $entry.jobs += @{
                    id = $base + $idx; runner_id = $base + 500 + $idx; status = 'completed'; conclusion = 'success'
                    name = if ($w -ceq 'non-ui') { "rich-sample-$Number / Non-UI cohort sample ($Number)" } else { "rich-sample-$Number / Rich cohort $w ($Number)" }
                }
                $entry.artifacts += @{
                    id = $base + 10 + $idx; name = $artName; expired = $false; size_in_bytes = 4096
                    expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('d' * 64)
                    workflow_run = @{ id = $ValRunId; head_sha = $entry.run.head_sha; repository_id = 7; head_repository_id = 7 }
                }
            }
        }
        function Add-FullQueueGraphAndControllers([string]$Revision, [long]$ValRunId) {
            $entry = $global:MvQueueE2e.mvRuns["$ValRunId-1"]
            $dir = Join-Path $fixture "q3-htg-$ValRunId"
            $inv = [guid]::NewGuid().ToString('N'); $runDir = Join-Path $dir "run-$inv"
            New-Item -ItemType Directory -Path $runDir -Force | Out-Null
            $movedTest = 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
            $rep = [ordered]@{
                schemaVersion = 1; suite = 'higher-tier-graph'; tier = 'higher-tier-validation'
                contractVersion = 'ci-two-tier-v2'; selectionId = 'higher-tier-graph-v1'
                filter = 'Category=HigherTierGraph'; excludedFromLowerTierFilter = 'Category!=HigherTierGraph'
                workload = 'OrgExplorer.Core.Tests'; requiredTests = @($movedTest)
                invocationId = $inv; revision = $Revision; expectedRevision = $Revision
                runId = [string]$ValRunId; runAttempt = '1'; outcome = 'success'; observedOutcome = 'success'
                phase = 'finished'; trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
                executionSeconds = 40.0; ceilingSeconds = 660; observationSeconds = 660; runDirectory = "run-$inv"
                startedAt = '2026-12-01T10:00:00Z'; completedAt = '2026-12-01T10:00:40Z'
                steps = @(@{ name = 'restore'; seconds = 5.0; exitCode = 0 }, @{ name = 'test'; seconds = 35.0; exitCode = 0 })
            }
            $json = $rep | ConvertTo-Json -Depth 15
            [IO.File]::WriteAllText((Join-Path $dir 'result.json'), $json, [Text.UTF8Encoding]::new($false))
            [IO.File]::WriteAllText((Join-Path $runDir 'result.json'), $json, [Text.UTF8Encoding]::new($false))
            "<TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`"><Results><UnitTestResult testName=`"$movedTest`" outcome=`"Passed`" /></Results><ResultSummary outcome=`"Completed`"><Counters total=`"1`" executed=`"1`" passed=`"1`" failed=`"0`" notExecuted=`"0`" /></ResultSummary></TestRun>" |
                Set-Content -LiteralPath (Join-Path $runDir 'results.trx') -Encoding utf8NoBOM
            $artId = [int]($ValRunId * 1000 + 5); $artName = "higher-tier-graph-$Revision-$ValRunId-1"
            $global:MvQueueE2e.evidenceById[[string]$artId] = $dir
            $global:MvQueueE2e.evidenceByName[$artName] = $dir
            $entry.jobs += @(
                @{ id = [int]($ValRunId * 1000 + 1); name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 2); runner_id = [int]($ValRunId * 1000 + 502); name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 3); name = 'decision'; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 4); name = 'Main validation qualification'; status = 'in_progress'; conclusion = $null; steps = @() }
            )
            $entry.artifacts += @{
                id = $artId; name = $artName; expired = $false; size_in_bytes = 4096
                digest = 'sha256:' + ('2' * 64)
                workflow_run = @{ id = $ValRunId; head_sha = $entry.run.head_sha; repository_id = 7; head_repository_id = 7 }
            }
        }

        # (a) Complete queued main-push B (run 3006, workflow_dispatch queue-drain, claim #2)!
        Add-FullQueueGraphAndControllers -Revision $revB -ValRunId 3006
        foreach ($n in 1..3) { Add-FullQueueSample -Revision $revB -ValRunId 3006 -Number $n }
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Authority trusted-main-push -ClaimSeq 2 `
            -Revision $revB -CiRunId 602 -CiRunAttempt 1 -ValidationRunId 3006 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-dec-B') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishDecision -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority trusted-main-push -ClaimSeq 2 `
            -Revision $revB -CiRunId 602 -CiRunAttempt 1 -ValidationRunId 3006 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-qual-B') -ApprovedPolicyVersion ci-timing-v5 `
            -Publish -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3 -DownloadArtifact $q3DownloadById
        $qualB = Get-Content (Join-Path $fixture 's3-qual-B\qualification.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
        Assert ($qualB.productionQualified -eq $true -and $qualB.authoritative -eq $true -and
            $qualB.higherTierValidation.event -ceq 'workflow_dispatch' -and
            $qualB.queue.claimSeq -eq 2 -and $qualB.queue.enqueueTriggerEvent -ceq 'workflow_run') `
            'Queue-drained main-push commit B did not publish durable authoritative qualification bound to its queue claim.'
        $global:MvQueueE2e.mvRuns['3006-1'].run.status = 'completed'; $global:MvQueueE2e.mvRuns['3006-1'].run.conclusion = 'success'
        $global:MvQueueE2e.mvRuns['3006-1'].latestRun = $global:MvQueueE2e.mvRuns['3006-1'].run.Clone()
        $global:MvQueueE2e.mvRuns['3006-1'].jobs[3].status = 'completed'; $global:MvQueueE2e.mvRuns['3006-1'].jobs[3].conclusion = 'success'
        $histB = Open-QueueHistory 'verify-B' $remote3
        $proofB = Assert-MainQualificationProof -ExpectedRevision $revB -History $histB -ValidationRunId 3006 -ValidationRunAttempt 1 -GitDirectory $remote3
        Assert ($proofB.productionQualified -eq $true -and $proofB.revision -ceq $revB) `
            'Queue-drained durable qualification for B failed live Assert-MainQualificationProof.'

        # (b) Diagnostic nightly against ALREADY-QUALIFIED unchanged main ($revB as main tip!):
        #     Release B (claim #2) and set up a repo whose main tip is ALREADY qualified $revB with NO pending main queue!
        #     Verify: main-push Plan returns already-observed (collect=$false), whereas diagnostic-nightly STILL collects (collect=$true)
        #     against unchanged main, writes ZERO canonical cohort/reference/qualification commits, and leaves B's qualification untouched!
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Release -ClaimSeq 2 -QualifyStepOutcome success `
            -ValidationRunId 3006 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's3-rel-B') `
            -AllowLocalFixture -HistoryRemote $remote3 -DispatchWorkflow $q3Dispatch
        $remoteUnchanged = Join-Path $fixture 'remote-unchanged.git'
        Copy-Item -LiteralPath $remote3 -Destination $remoteUnchanged -Recurse
        # Drain pending C and nightly entries on remoteUnchanged by marking them claimed+released so main queue is empty,
        # and point main at already-qualified $revB to simulate unchanged main!
        $null = & git "--git-dir=$remoteUnchanged" update-ref refs/heads/main $revB
        $hUnch = Open-QueueHistory 'unch-prep' $remoteUnchanged
        $stUnch = Get-MainValidationQueueState -History $hUnch
        while ($null -ne $stUnch.nextEntry) {
            $cTmp = Request-MainValidationQueueClaim -History $hUnch -ValidationRunId 3090 -ValidationRunAttempt 1 -ValidationEvent 'workflow_dispatch' -ControllerRevision $revB
            $null = Complete-MainValidationQueueClaim -History $hUnch -ClaimSeq $cTmp.claim.claimSeq -Disposition 'skipped-already-observed' `
                -Reason 'Clear prior test entries for unchanged-main nightly check' -ReleasedByRunId 3090 -ReleasedByRunAttempt 1 -ControllerRevision $revB
            $stUnch = Get-MainValidationQueueState -History $hUnch
        }
        $global:MvQueueE2e.remote = $remoteUnchanged
        $global:MvQueueE2e.mvRuns['3007-1'].run.head_sha = $revB
        $global:MvQueueE2e.mvRuns['3007-1'].latestRun.head_sha = $revB

        # Confirm authoritative main-push on already-qualified $revB does NOT re-run (no retry-until-green).
        Register-MvRun 3011 'workflow_run' 'main' $revB
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue `
            -Revision $revB -CiRunId 602 -CiRunAttempt 1 -ValidationRunId 3011 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-already-obs-B') -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteUnchanged -SourceGitDirectory $remoteUnchanged -DownloadArtifact $q3DownloadById
        $pAlreadyB = Get-Content (Join-Path $fixture 's3-already-obs-B\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pAlreadyB.collect -eq $false -and $pAlreadyB.queueState -ceq 'already-observed') `
            'Authoritative main-push attempted to re-run an already-qualified commit.'

        # Now diagnostic-nightly against THAT EXACT SAME already-qualified unchanged main ($revB) MUST still run!
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent schedule -Authority diagnostic-nightly -UseQueue `
            -ControllerRef 'refs/heads/main' -ValidationRunId 3007 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-nightly-plan') -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteUnchanged -SourceGitDirectory $remoteUnchanged -DispatchWorkflow $q3Dispatch
        $pNightlyRun = Get-Content (Join-Path $fixture 's3-nightly-plan\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pNightlyRun.collect -eq $true -and $pNightlyRun.candidateRevision -ceq $revB -and
            $pNightlyRun.authority -ceq 'diagnostic-nightly' -and $pNightlyRun.claimSeq -gt 0) `
            'Diagnostic nightly did not run against unchanged already-qualified main.'
        $nightlyClaimSeq = [int]$pNightlyRun.claimSeq

        Add-FullQueueGraphAndControllers -Revision $revB -ValRunId 3007
        foreach ($n in 1..3) { Add-FullQueueSample -Revision $revB -ValRunId 3007 -Number $n }
        $decDirN = Join-Path $fixture 's3-nightly-dec'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Authority diagnostic-nightly -ClaimSeq $nightlyClaimSeq `
            -Revision $revB -SourceBranch 'main' -ValidationRunId 3007 -ValidationRunAttempt 1 `
            -WorkingDirectory $decDirN -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteUnchanged -SourceGitDirectory $remoteUnchanged -DownloadArtifact $q3DownloadById
        $decArtIdN = 3007901
        $global:MvQueueE2e.evidenceById[[string]$decArtIdN] = $decDirN
        $global:MvQueueE2e.mvRuns['3007-1'].artifacts += @{
            id = $decArtIdN; name = 'main-validation-decision-3007-1'; expired = $false; size_in_bytes = 2048
            workflow_run = @{ id = 3007; head_sha = $revB; repository_id = 7; head_repository_id = 7 }
        }
        $qualDirN = Join-Path $fixture 's3-nightly-qual'
        $tipBeforeNightlyQual = (& git "--git-dir=$remoteUnchanged" rev-parse refs/heads/ci-health-data).Trim()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority diagnostic-nightly -ClaimSeq $nightlyClaimSeq `
            -Revision $revB -SourceBranch 'main' -ValidationRunId 3007 -ValidationRunAttempt 1 `
            -WorkingDirectory $qualDirN -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteUnchanged -SourceGitDirectory $remoteUnchanged -DownloadArtifact $q3DownloadById
        $tipAfterNightlyQual = (& git "--git-dir=$remoteUnchanged" rev-parse refs/heads/ci-health-data).Trim()
        $diagN = Get-Content (Join-Path $qualDirN 'qualification.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
        Assert ($tipAfterNightlyQual -ceq $tipBeforeNightlyQual -and
            $diagN.recordType -ceq 'diagnostic-validation' -and $diagN.authority -ceq 'diagnostic-nightly' -and
            !$diagN.authoritative -and !$diagN.productionQualified -and !$diagN.referenceEligible -and
            $null -eq $diagN.lowerTierCi -and $diagN.verdict -ceq 'diagnostic-passed') `
            'Diagnostic nightly wrote canonical history or acquired production/reference/CI authority.'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Release -ClaimSeq $nightlyClaimSeq -QualifyStepOutcome success `
            -ValidationRunId 3007 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's3-nightly-rel') `
            -AllowLocalFixture -HistoryRemote $remoteUnchanged -DispatchNext -DispatchWorkflow $q3Dispatch

        # (c) Diagnostic manual on pushed feature branch feature/diag ($revF, read-only non-main controller, NO lower-tier CI!)
        $remoteIdle = $remoteUnchanged
        $tipBeforeManual = (& git "--git-dir=$remoteIdle" rev-parse refs/heads/ci-health-data).Trim()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode diagnostic-manual `
            -Authority diagnostic-manual -ControllerRef 'refs/heads/feature/diag' -TargetRef 'feature/diag' `
            -ValidationRunId 3008 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's3-manual-plan') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteIdle -SourceGitDirectory $remoteIdle
        $pMan = Get-Content (Join-Path $fixture 's3-manual-plan\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pMan.collect -eq $true -and $pMan.candidateRevision -ceq $revF -and $pMan.sourceBranch -ceq 'feature/diag' -and
            $pMan.authority -ceq 'diagnostic-manual' -and $null -eq $pMan.claimSeq) `
            'Manual branch diagnostic did not plan feature/diag in read-only mode.'

        Add-FullQueueGraphAndControllers -Revision $revF -ValRunId 3008
        foreach ($n in 1..3) { Add-FullQueueSample -Revision $revF -ValRunId 3008 -Number $n }
        $decDirM = Join-Path $fixture 's3-manual-dec'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Authority diagnostic-manual `
            -Revision $revF -SourceBranch 'feature/diag' -ValidationRunId 3008 -ValidationRunAttempt 1 `
            -WorkingDirectory $decDirM -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteIdle -SourceGitDirectory $remoteIdle -DownloadArtifact $q3DownloadById
        $decArtIdM = 3008901
        $global:MvQueueE2e.evidenceById[[string]$decArtIdM] = $decDirM
        $global:MvQueueE2e.mvRuns['3008-1'].artifacts += @{
            id = $decArtIdM; name = 'main-validation-decision-3008-1'; expired = $false; size_in_bytes = 2048
            workflow_run = @{ id = 3008; head_sha = $revF; repository_id = 7; head_repository_id = 7 }
        }
        $qualDirM = Join-Path $fixture 's3-manual-qual'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority diagnostic-manual `
            -Revision $revF -SourceBranch 'feature/diag' -ValidationRunId 3008 -ValidationRunAttempt 1 `
            -WorkingDirectory $qualDirM -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteIdle -SourceGitDirectory $remoteIdle -DownloadArtifact $q3DownloadById
        $tipAfterManual = (& git "--git-dir=$remoteIdle" rev-parse refs/heads/ci-health-data).Trim()
        Assert ($tipAfterManual -ceq $tipBeforeManual -and
            (Test-Path -LiteralPath (Join-Path $qualDirM 'qualification.json')) -and
            (Test-Path -LiteralPath (Join-Path $qualDirM 'diagnostic-validation.json'))) `
            'Manual feature-branch diagnostic mutated ci-health-data or failed to emit verifiable diagnostic artifact files.'

        # Verify downstream #197 rehearsal consumer interface Read-DiagnosticValidationProof!
        $global:MvQueueE2e.mvRuns['3008-1'].run.status = 'completed'; $global:MvQueueE2e.mvRuns['3008-1'].run.conclusion = 'success'
        $global:MvQueueE2e.mvRuns['3008-1'].latestRun = $global:MvQueueE2e.mvRuns['3008-1'].run.Clone()
        $global:MvQueueE2e.mvRuns['3008-1'].jobs[3].status = 'completed'; $global:MvQueueE2e.mvRuns['3008-1'].jobs[3].conclusion = 'success'
        $qualArtIdM = 3008902
        $global:MvQueueE2e.evidenceById[[string]$qualArtIdM] = $qualDirM
        $global:MvQueueE2e.mvRuns['3008-1'].artifacts += @{
            id = $qualArtIdM; name = 'main-validation-qualification-3008-1'; expired = $false; size_in_bytes = 4096
            workflow_run = @{ id = 3008; head_sha = $revF; repository_id = 7; head_repository_id = 7 }
        }
        $rehearsalProof = Read-DiagnosticValidationProof -ExpectedRevision $revF -ValidationRunId 3008 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's3-rehearsal-consume') -GitDirectory $remoteIdle -DownloadArtifact $q3DownloadById
        Assert ($rehearsalProof.recordType -ceq 'diagnostic-validation' -and $rehearsalProof.authority -ceq 'diagnostic-manual' -and
            $rehearsalProof.revision -ceq $revF -and $rehearsalProof.sourceBranch -ceq 'feature/diag' -and
            !$rehearsalProof.authoritative -and !$rehearsalProof.productionQualified -and !$rehearsalProof.referenceEligible) `
            'Read-DiagnosticValidationProof failed to verify diagnostic-manual artifact cleanly for #197 rehearsal.'

        # Confirm diagnostic proof is STRICTLY REJECTED for authoritative production qualification!
        $histIdle = Open-QueueHistory 'verify-idle' $remoteIdle
        Assert-Rejected {
            $null = Assert-MainQualificationProof -ExpectedRevision $revF -History $histIdle -CandidateRecord $rehearsalProof `
                -ValidationRunId 3008 -ValidationRunAttempt 1 -GitDirectory $remoteIdle
        } 'diagnostic-manual validation record for authoritative production qualification'

        Write-Host "PASS: Main validation queue Slice 3 full e2e ($checks checks)."
    } finally {
        Remove-Item Function:\gh -ErrorAction SilentlyContinue
        Remove-Variable MvQueueE2e -Scope Global -ErrorAction SilentlyContinue
    }
} finally {
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
