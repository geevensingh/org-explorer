param([switch]$CoreSmoke)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.test-workspaces\mv-queue-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
$gitTemplate = Join-Path $fixture 'git-template'
New-Item -ItemType Directory -Path $fixture, (Join-Path $gitTemplate 'hooks') -Force | Out-Null
$previousGitTemplateDir = $env:GIT_TEMPLATE_DIR
$env:GIT_TEMPLATE_DIR = $gitTemplate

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
    . "$PSScriptRoot\ReleaseQualificationFixture.ps1"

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

    # Build an isolated bare remote with main commits A -> B -> C and feature branch F via fast-import.
    $remote = Join-Path $fixture 'remote.git'
    & git init --bare --quiet -b main $remote
    $qInitSb = [Text.StringBuilder]::new()
    $null = $qInitSb.Append("commit refs/heads/main`nmark :1`nauthor Fixture <fixture@example.invalid> 1796119000 +0000`ncommitter Fixture <fixture@example.invalid> 1796119000 +0000`n")
    $null = $qInitSb.Append((Format-FixtureFastImportData 'Main A'))
    foreach ($kv in @(
        @('eng/ci-acceptance-policy.json', '{"version":"ci-two-tier-v2"}'),
        @('eng/timing-policy.json', '{"version":"ci-timing-v5"}'),
        @('eng/core-timing-policy.json', '{"version":"core-goal-safety-v2"}'),
        @('eng/desktop-timing-policy.json', '{"version":"desktop-reading-safety-v2"}'),
        @('eng/high-resolution-timing-policy.json', '{"version":"high-resolution-headroom-v2"}'),
        @('eng/note-typing-policy.json', '{"version":"rich-note-continuous-v2"}'),
        @('change.txt', 'commit A')
    )) {
        $null = $qInitSb.Append("M 100644 inline $($kv[0])`n")
        $null = $qInitSb.Append((Format-FixtureFastImportData $kv[1]))
    }
    $null = $qInitSb.Append("commit refs/heads/main`nmark :2`nauthor Fixture <fixture@example.invalid> 1796119001 +0000`ncommitter Fixture <fixture@example.invalid> 1796119001 +0000`n")
    $null = $qInitSb.Append((Format-FixtureFastImportData 'Main B'))
    $null = $qInitSb.Append("from :1`nM 100644 inline change.txt`n" + (Format-FixtureFastImportData 'commit B'))
    $null = $qInitSb.Append("commit refs/heads/main`nmark :3`nauthor Fixture <fixture@example.invalid> 1796119002 +0000`ncommitter Fixture <fixture@example.invalid> 1796119002 +0000`n")
    $null = $qInitSb.Append((Format-FixtureFastImportData 'Main C'))
    $null = $qInitSb.Append("from :2`nM 100644 inline change.txt`n" + (Format-FixtureFastImportData 'commit C'))
    $null = $qInitSb.Append("commit refs/heads/feature/diag`nmark :4`nauthor Fixture <fixture@example.invalid> 1796119003 +0000`ncommitter Fixture <fixture@example.invalid> 1796119003 +0000`n")
    $null = $qInitSb.Append((Format-FixtureFastImportData 'Feature diag'))
    $null = $qInitSb.Append("from :3`nM 100644 inline change.txt`n" + (Format-FixtureFastImportData 'feature diag'))
    $null = $qInitSb.Append("done`n")
    Invoke-FixtureFastImport $remote $qInitSb.ToString()
    $qShas = @(& git "--git-dir=$remote" rev-parse refs/heads/main~2 refs/heads/main~1 refs/heads/main refs/heads/feature/diag)
    if ($LASTEXITCODE -ne 0 -or $qShas.Count -ne 4) { throw 'Failed to resolve initial queue fixture SHAs.' }
    $revA = $qShas[0].Trim(); $revB = $qShas[1].Trim(); $revC = $qShas[2].Trim(); $revF = $qShas[3].Trim()
    $cleanTemplateRemote = Join-Path $fixture 'remote-template.git'
    if (!$CoreSmoke) { Copy-Item -LiteralPath $remote -Destination $cleanTemplateRemote -Recurse }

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
            "github.event_name == 'workflow_dispatch' &&",
            "github.ref == 'refs/heads/main'",
            "github.ref != 'refs/heads/main'",
            'uses: ./.github/workflows/main-validation-diagnostic.yml',
            'candidate_revision:',
            'claim_seq:',
            'queue_state:',
            'plan_run_attempt:',
            "needs.plan.outputs.plan_run_attempt == format('{0}', github.run_attempt)",
            'PLAN_RUN_ATTEMPT: ${{ needs.plan.outputs.plan_run_attempt }}',
            'needs.plan.outputs.candidate_revision',
            'higher-tier-graph-${{ needs.plan.outputs.candidate_revision }}-${{ github.run_id }}-${{ github.run_attempt }}',
            'UseQueue = $true',
            'DispatchNext = $true',
            '-Stage Release',
            '-DispatchNext',
            'actions: write'
        )) {
            Assert ($wfText.Contains($required)) "main-validation.yml missing required #195/#3 queue/trust-boundary contract: $required"
        }
        $planBlock = [regex]::Match($wfText, '(?ms)^  plan:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
        Assert ($planBlock -and $planBlock.Contains("github.ref == 'refs/heads/main'")) `
            'main-validation.yml trusted plan job (contents: write / actions: write) must require refs/heads/main on workflow_dispatch.'
        $diagCallerBlock = [regex]::Match($wfText, '(?ms)^  diagnostic:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
        Assert ($diagCallerBlock -and $diagCallerBlock.Contains("github.ref != 'refs/heads/main'") -and
            !$diagCallerBlock.Contains('contents: write') -and !$diagCallerBlock.Contains('actions: write') -and
            $diagCallerBlock.Contains('group: org-explorer-diagnostic-bridge') -and
            $diagCallerBlock.Contains('cancel-in-progress: false') -and
            $diagCallerBlock.Contains('uses: ./.github/workflows/main-validation-diagnostic.yml')) `
            'main-validation.yml non-main diagnostic job must delegate read-only to main-validation-diagnostic.yml with job-level org-explorer-diagnostic-bridge concurrency and zero write credentials.'
        $ciWfText = Get-Content -LiteralPath (Join-Path $root '.github\workflows\ci.yml') -Raw
        $ciScaleBlock = [regex]::Match($ciWfText, '(?ms)^  scale-verification:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
        Assert ($ciScaleBlock -and $ciScaleBlock.Contains('group: org-explorer-diagnostic-bridge') -and
            $ciScaleBlock.Contains('cancel-in-progress: false')) `
            'ci.yml scale-verification diagnostic bridge must declare job-level org-explorer-diagnostic-bridge concurrency (cancel-in-progress: false).'
        $diagWfPath = Join-Path $root '.github\workflows\main-validation-diagnostic.yml'
        Assert (Test-Path -LiteralPath $diagWfPath -PathType Leaf) 'Missing strictly read-only .github/workflows/main-validation-diagnostic.yml workflow.'
        $diagWfText = Get-Content -LiteralPath $diagWfPath -Raw
        Assert ($diagWfText -notmatch 'contents:\s*write' -and $diagWfText -notmatch 'actions:\s*write' -and
            $diagWfText -notmatch '(?m)^  (push|pull_request|schedule|workflow_run|workflow_dispatch):') `
            'main-validation-diagnostic.yml must be strictly workflow_call with ZERO contents: write or actions: write anywhere.'
        foreach ($diagReq in @(
            'workflow_call:', 'plan-diagnostic:', 'decision-diagnostic:', 'qualify-diagnostic:',
            'Main validation diagnostic qualification', 'Run-HigherTierGraph.ps1',
            'uses: ./.github/workflows/rich-cohort-sample.yml',
            'plan_run_attempt:',
            "needs.plan-diagnostic.outputs.plan_run_attempt == format('{0}', github.run_attempt)",
            'PLAN_RUN_ATTEMPT: ${{ needs.plan-diagnostic.outputs.plan_run_attempt }}'
        )) {
            Assert ($diagWfText.Contains($diagReq)) "main-validation-diagnostic.yml missing required contract: $diagReq"
        }
        $richSampleText = Get-Content -LiteralPath (Join-Path $root '.github\workflows\rich-cohort-sample.yml') -Raw
        foreach ($richReq in @(
            'plan_run_attempt:',
            'producer_attempt: ${{ steps.origin.outputs.attempt }}',
            "inputs.plan_run_attempt == '' || inputs.plan_run_attempt == format('{0}', github.run_attempt)",
            "needs.prefix.outputs.producer_attempt == format('{0}', github.run_attempt)"
        )) {
            Assert ($richSampleText.Contains($richReq)) "rich-cohort-sample.yml missing required same-attempt rerun guard: $richReq"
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
        Assert ($htgBlock -and !$htgBlock.Contains('contents: write') -and !$htgBlock.Contains('actions: write') -and
            $htgBlock.Contains("needs.plan.outputs.plan_run_attempt == format('{0}', github.run_attempt)")) `
            'higher-tier-graph job must not acquire write permissions and must require same-attempt plan_run_attempt.'
        foreach ($sampleNum in 1..5) {
            $sBlock = [regex]::Match($wfText, "(?ms)^  rich-sample-${sampleNum}:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
            Assert ($sBlock -and !$sBlock.Contains('contents: write') -and !$sBlock.Contains('actions: write') -and
                $sBlock.Contains('revision: ${{ needs.plan.outputs.candidate_revision }}') -and
                $sBlock.Contains('plan_run_attempt: ${{ needs.plan.outputs.plan_run_attempt }}') -and
                $sBlock.Contains("needs.plan.outputs.plan_run_attempt == format('{0}', github.run_attempt)")) `
                "rich-sample-$sampleNum must reuse candidate_revision, enforce same-attempt plan_run_attempt, and omit write permissions."
        }
        $qualBlock = [regex]::Match($wfText, '(?ms)^  qualify:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
        Assert ($qualBlock -and
            $qualBlock.Contains("if: `${{ always() && needs.plan.outputs.claim_seq != '' && needs.plan.outputs.plan_run_attempt == format('{0}', github.run_attempt) }}")) `
            'qualify Release step must only run on the attempt that owns the durable plan claim.'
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
        # Stalled active claim: still in_progress past deadline retains slot + emits one idempotent incident; confirmed completed reaps and unblocks B!
        $smokeLiveInProg = { param($ep, $pag) return @{ id = 1001; run_attempt = 1; status = 'in_progress'; conclusion = $null } }
        $retainedSmoke = Resolve-MainValidationQueueStaleClaim -History $hs -ObserverRunId 1098 -ObserverRunAttempt 1 -ControllerRevision $revC -ReadApi $smokeLiveInProg -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(65))
        Assert ($retainedSmoke.stalled -and !$retainedSmoke.reaped -and $null -ne $retainedSmoke.state.activeClaim -and $retainedSmoke.incident.incidentKind -ceq 'claim-stalled') `
            'Smoke stalled in_progress claim must retain slot and record claim-stalled incident.'
        $smokeTerminal = { param($ep, $pag) return @{ id = 1001; run_attempt = 1; status = 'completed'; conclusion = 'cancelled' } }
        $reap = Resolve-MainValidationQueueStaleClaim -History $hs -ObserverRunId 1099 -ObserverRunAttempt 1 -ControllerRevision $revC -ReadApi $smokeTerminal -MainCapacity 2 -DiagnosticCapacity 1 -Now ($t0.AddMinutes(66))
        Assert ($reap.reaped -and $reap.release.disposition -ceq 'stalled-reaped' -and $reap.state.unfinishedValidations.Count -eq 1 -and $reap.state.nextEntry.revision -ceq $revB) `
            'Smoke confirmed-terminal claim reap did not surface unfinished validation or unblock B.'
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
        # Live diagnostic detection paginates repo-wide /actions/runs (works pre-merge before main-validation.yml is on main,
        # catches ci.yml manual scale bridges and older diagnostics on later pages, and fails closed if enumeration fails).
        $seenCalls = [Collections.Generic.List[object]]::new()
        $page1Other = @(1..100 | ForEach-Object {
            @{ id = 9100 + $_; run_attempt = 1; status = 'in_progress'; event = 'push'; head_branch = 'main'; head_sha = $revC; path = '.github/workflows/lane-health.yml' }
        })
        $liveProbe = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9001 -ReadApi {
            param($ep, $pag)
            $seenCalls.Add(@{ endpoint = $ep; paginate = $pag })
            if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs?status=in_progress&per_page=100') {
                return @(
                    @{ workflow_runs = $page1Other },
                    @{ workflow_runs = @(
                        @{ id = 9001; run_attempt = 1; status = 'in_progress'; event = 'workflow_dispatch'; head_branch = 'feature/self'; head_sha = $revF; path = '.github/workflows/ci.yml' },
                        @{ id = 9003; run_attempt = 1; status = 'in_progress'; event = 'workflow_dispatch'; head_branch = 'feature/bridge'; head_sha = $revF; path = '.github/workflows/ci.yml' }
                    ) }
                )
            }
            if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs/9003/attempts/1/jobs?per_page=100') {
                return @(@{ jobs = @(@{ id = 90031; name = 'Optional manual scale verification / Higher-tier graph correctness'; status = 'in_progress'; conclusion = $null }) })
            }
            throw "Unexpected live-diagnostic probe endpoint: $ep"
        }
        Assert ($seenCalls[0].endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs?status=in_progress&per_page=100' -and
            $seenCalls[0].paginate -eq $true -and
            $null -ne $liveProbe -and $liveProbe.runId -ceq '9003' -and $liveProbe.headBranch -ceq 'feature/bridge') `
            'Get-LiveDiagnosticMainValidationRun did not paginate repo-wide in_progress runs or detect older diagnostic run on page 2.'
        Assert-Rejected {
            $null = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9001 -ReadApi {
                param($ep, $pag)
                throw 'Simulated HTTP 503 while enumerating in-progress runs'
            }
        } 'API failure during live diagnostic enumeration' '503'
        Assert-Rejected {
            $null = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9001 -ReadApi {
                param($ep, $pag)
                return @(@{ unexpected = 'malformed' })
            }
        } 'malformed in-progress runs page' 'Malformed'
        # Cutover single-active-cohort exclusivity (PRRT_kwDOVlqEMs6_iFkz): in-progress or queued legacy
        # Performance scale cohorts (non-ui-cohorts.yml, workflow_run) MUST also block new cohort admission!
        $legacyInProgress = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9001 -ReadApi {
            param($ep, $pag)
            if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs?status=in_progress&per_page=100') {
                return @(@{ workflow_runs = @(@{ id = 9501; run_attempt = 1; status = 'in_progress'; event = 'workflow_run'; head_branch = 'main'; head_sha = $revC; path = '.github/workflows/non-ui-cohorts.yml' }) })
            }
            return @(@{ workflow_runs = @() })
        }
        Assert ($null -ne $legacyInProgress -and $legacyInProgress.runId -ceq '9501' -and $legacyInProgress.activeJob.Contains('legacy Performance scale cohorts')) `
            'Get-LiveDiagnosticMainValidationRun ignored an in-progress legacy Performance scale cohorts workflow_run.'
        $legacyQueued = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9001 -ReadApi {
            param($ep, $pag)
            if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs?status=queued&per_page=100') {
                return @(@{ workflow_runs = @(@{ id = 9502; run_attempt = 1; status = 'queued'; event = 'workflow_run'; head_branch = 'main'; head_sha = $revC; path = '.github/workflows/non-ui-cohorts.yml' }) })
            }
            return @(@{ workflow_runs = @() })
        }
        Assert ($null -ne $legacyQueued -and $legacyQueued.runId -ceq '9502' -and $legacyQueued.activeJob.Contains('queued')) `
            'Get-LiveDiagnosticMainValidationRun ignored a queued legacy Performance scale cohorts workflow_run.'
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
    # Add main commit D to a fresh bare template copied from clean A->B->C+F repo.
    $remote2 = Join-Path $fixture 'remote2.git'
    Copy-Item -LiteralPath $cleanTemplateRemote -Destination $remote2 -Recurse
    $dSb = [Text.StringBuilder]::new()
    $null = $dSb.Append("commit refs/heads/main`nauthor Fixture <fixture@example.invalid> 1796119004 +0000`ncommitter Fixture <fixture@example.invalid> 1796119004 +0000`n")
    $null = $dSb.Append((Format-FixtureFastImportData 'Main D'))
    $null = $dSb.Append("from $revC`nM 100644 inline change.txt`n" + (Format-FixtureFastImportData 'commit D'))
    $null = $dSb.Append("done`n")
    Invoke-FixtureFastImport $remote2 $dSb.ToString()
    $revD = (& git "--git-dir=$remote2" rev-parse refs/heads/main).Trim()
    $cleanTemplateRemoteD = Join-Path $fixture 'remote-template-d.git'
    Copy-Item -LiteralPath $remote2 -Destination $cleanTemplateRemoteD -Recurse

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

    # Regression (PRRT_kwDOVlqEMs6-8c4r): When live run is STILL in_progress past 120m/240m stale deadline,
    # MUST retain slot (stalled=$true, reaped=$false, NO overlapping dispatch!) and emit ONE idempotent
    # claim-stalled incident per claimSeq (repeated sweeps must NOT flood ci-health-data)!
    $retainedStalled1 = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2091 -ObserverRunAttempt 1 `
        -ControllerRevision $revD -ReadApi $liveApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(125))
    $tipAfterFirstStall = $h2.tip
    Assert ($retainedStalled1.stalled -and !$retainedStalled1.reaped -and
        $null -eq $retainedStalled1.release -and
        $retainedStalled1.incident.incidentKind -ceq 'claim-stalled' -and
        $null -ne $retainedStalled1.state.activeClaim -and
        $retainedStalled1.state.activeClaim.claimSeq -eq 1 -and
        $null -eq $retainedStalled1.state.nextEntry) `
        'Live in_progress claim past stale deadline must retain slot and record claim-stalled incident without reaping.'

    $retainedStalled2 = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2091 -ObserverRunAttempt 2 `
        -ControllerRevision $revD -ReadApi $liveApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(155))
    $stalledForClaim1 = @($h2.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-incident' -and
        $_.incidentKind -ceq 'claim-stalled' -and [int]$_.details.claimSeq -eq 1
    })
    Assert ($retainedStalled2.stalled -and !$retainedStalled2.reaped -and
        $h2.tip -ceq $tipAfterFirstStall -and $stalledForClaim1.Count -eq 1) `
        'Repeated sweep while claim is still in_progress must NOT write duplicate claim-stalled incidents.'

    # API read failure must fail closed and retain the active slot!
    $failingApi = { param($Endpoint, $Paginate) throw 'Simulated GitHub API 503' }
    $apiFailRetained = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2091 -ObserverRunAttempt 3 `
        -ControllerRevision $revD -ReadApi $failingApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(160))
    Assert (!$apiFailRetained.reaped -and $null -ne $apiFailRetained.state.activeClaim -and $apiFailRetained.state.activeClaim.claimSeq -eq 1) `
        'API failure while checking live run status must fail closed and retain the active slot.'

    # Once run 2001 is confirmed terminal (status=completed, conclusion=timed_out), reap cleanly without duplicating claim-stalled incident!
    $terminalTimeoutApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/2001/attempts/1') {
            return @{ id = 2001; run_attempt = 1; status = 'completed'; conclusion = 'timed_out' }
        }
        throw "Unexpected Slice 2 terminal API call: $Endpoint"
    }
    $reapedTimeout = Resolve-MainValidationQueueStaleClaim -History $h2 -ObserverRunId 2091 -ObserverRunAttempt 4 `
        -ControllerRevision $revD -ReadApi $terminalTimeoutApi -MainCapacity 2 -DiagnosticCapacity 1 -Now ($s2t0.AddMinutes(165))
    $stalledForClaim1AfterReap = @($h2.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-incident' -and
        $_.incidentKind -ceq 'claim-stalled' -and [int]$_.details.claimSeq -eq 1
    })
    Assert ($reapedTimeout.reaped -and $reapedTimeout.stalled -and
        $reapedTimeout.release.disposition -ceq 'stalled-reaped' -and
        $reapedTimeout.incident.incidentKind -ceq 'claim-stalled' -and
        $stalledForClaim1AfterReap.Count -eq 1 -and
        $reapedTimeout.state.unfinishedValidations.Count -eq 1 -and
        $reapedTimeout.state.nextEntry.revision -ceq $revB) `
        'Confirmed-terminal timed-out active claim was not visibly reaped and surfaced in unfinishedValidations without duplicating claim-stalled incident.'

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
    Copy-Item -LiteralPath $cleanTemplateRemoteD -Destination $remote3 -Recurse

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
        liveRuns = @()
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
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs\?status=(?<st>in_progress|queued|waiting)(&per_page=100)?$') {
            $runsForStatus = @(if ($Matches.st -ceq 'in_progress') { $global:MvQueueE2e.liveRuns })
            ConvertTo-Json -InputObject @(@{ total_count = $runsForStatus.Count; workflow_runs = $runsForStatus }) -Depth 15; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/workflows/ci\.yml/runs\?branch=main&event=push&status=success(?:&per_page=(?<pp>[0-9]+))?(?:&page=(?<pg>[0-9]+))?$') {
            $pp = if ($Matches.pp) { [int]$Matches.pp } else { 100 }
            $pg = if ($Matches.pg) { [int]$Matches.pg } else { 1 }
            if ($global:MvQueueE2e.ContainsKey('mainCiPagesRequested')) { $global:MvQueueE2e.mainCiPagesRequested.Add($pg) }
            $list = if ($global:MvQueueE2e.ContainsKey('mainCiRuns')) { @($global:MvQueueE2e.mainCiRuns) } else { @() }
            $start = ($pg - 1) * $pp
            $slice = if ($start -lt $list.Count) {
                $end = [Math]::Min($list.Count - 1, $start + $pp - 1)
                @($list[$start..$end])
            } else { @() }
            @{ total_count = $list.Count; workflow_runs = $slice } | ConvertTo-Json -Depth 15; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)(?:/|$)' -and
            $global:MvQueueE2e.ContainsKey('transientFailCiRunIds') -and
            $global:MvQueueE2e.transientFailCiRunIds.Contains([string]$Matches.id)) {
            throw "Simulated transient HTTP 503 Service Unavailable for run $($Matches.id)"
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)/jobs\?per_page=100$') {
            $k = "$($Matches.id)-$($Matches.att)"
            $jobs = @(if ($global:MvQueueE2e.ciRuns.ContainsKey($k)) { $global:MvQueueE2e.ciRuns[$k].jobs } else { $global:MvQueueE2e.mvRuns[$k].jobs })
            ConvertTo-Json -InputObject @(@{ total_count = $jobs.Count; jobs = $jobs }) -Depth 20; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/artifacts\?per_page=100$') {
            $arts = [Collections.Generic.List[object]]::new()
            foreach ($k in $global:MvQueueE2e.ciRuns.Keys) { if ($k -clike "$($Matches.id)-*") { foreach ($a in @($global:MvQueueE2e.ciRuns[$k].artifacts)) { $arts.Add($a) } } }
            if ($arts.Count -eq 0) {
                foreach ($k in $global:MvQueueE2e.mvRuns.Keys) { if ($k -clike "$($Matches.id)-*") { foreach ($a in @($global:MvQueueE2e.mvRuns[$k].artifacts)) { $arts.Add($a) } } }
            }
            ConvertTo-Json -InputObject @(@{ artifacts = @($arts) }) -Depth 20; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)$') {
            $k = "$($Matches.id)-$($Matches.att)"
            $r = if ($global:MvQueueE2e.ciRuns.ContainsKey($k)) { $global:MvQueueE2e.ciRuns[$k].run } else { $global:MvQueueE2e.mvRuns[$k].run }
            $r | ConvertTo-Json -Depth 15; return
        }
        if ($endpoint -cmatch '^repos/geevensingh/org-explorer/actions/runs/(?<id>[0-9]+)$') {
            $runIdStr = [string]$Matches.id
            $bestCi = $null; $bestAtt = -1
            foreach ($k in $global:MvQueueE2e.ciRuns.Keys) {
                if ($k -cmatch "^$([regex]::Escape($runIdStr))-(?<aNum>[0-9]+)$" -and [int]$Matches.aNum -gt $bestAtt) {
                    $bestAtt = [int]$Matches.aNum; $bestCi = $global:MvQueueE2e.ciRuns[$k].latestRun
                }
            }
            if ($null -ne $bestCi) { $bestCi | ConvertTo-Json -Depth 15; return }
            foreach ($k in $global:MvQueueE2e.mvRuns.Keys) { if ($k -clike "$runIdStr-*") { $global:MvQueueE2e.mvRuns[$k].latestRun | ConvertTo-Json -Depth 15; return } }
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

        # Read-only manual diagnostic on feature branch arrives while main is active -> FAILS EXPLICITLY (non-zero exit),
        # writes visible busy summary, AND writes ZERO commits to ci-health-data (Spec #c3)!
        $tipBeforeBranchDiag = (& git "--git-dir=$remote3" rev-parse refs/heads/ci-health-data).Trim()
        $branchBusyErr = $null
        try {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode diagnostic-manual `
                -Authority diagnostic-manual -ControllerRef 'refs/heads/feature/diag' -TargetRef 'feature/diag' `
                -ValidationRunId 3005 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's3-plan-branch-busy') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remote3 -SourceGitDirectory $remote3
        } catch { $branchBusyErr = $_.Exception.Message }
        $tipAfterBranchDiag = (& git "--git-dir=$remote3" rev-parse refs/heads/ci-health-data).Trim()
        $pBranchBusy = Get-Content (Join-Path $fixture 's3-plan-branch-busy\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $sBranchBusy = Get-Content (Join-Path $fixture 's3-plan-branch-busy\summary.md') -Raw
        Assert ($null -ne $branchBusyErr -and $branchBusyErr -match 'never overlap|preempt|active|pending' -and
            $pBranchBusy.collect -eq $false -and $pBranchBusy.queueState -ceq 'deferred-behind-main' -and
            $sBranchBusy -match 'never overlap|preempt' -and
            $tipAfterBranchDiag -ceq $tipBeforeBranchDiag) `
            "Read-only feature-branch diagnostic must fail explicitly with visible summary and zero ci-health-data writes when main is busy (err=$branchBusyErr)."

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
        function Add-FullQueueGraphAndControllers([string]$Revision, [long]$ValRunId, [switch]$DiagnosticReadOnly, [string]$JobPrefix = '') {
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
            $planName = if ($DiagnosticReadOnly) { "${JobPrefix}plan-diagnostic" } else { 'plan' }
            $graphName = if ($DiagnosticReadOnly) { "${JobPrefix}Higher-tier graph correctness" } else { 'Higher-tier graph correctness' }
            $decName = if ($DiagnosticReadOnly) { "${JobPrefix}decision-diagnostic" } else { 'decision' }
            $qualName = if ($DiagnosticReadOnly) { "${JobPrefix}Main validation diagnostic qualification" } else { 'Main validation qualification' }
            $entry.jobs += @(
                @{ id = [int]($ValRunId * 1000 + 1); name = $planName; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 2); runner_id = [int]($ValRunId * 1000 + 502); name = $graphName; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 3); name = $decName; status = 'completed'; conclusion = 'success'; steps = @() },
                @{ id = [int]($ValRunId * 1000 + 4); name = $qualName; status = 'in_progress'; conclusion = $null; steps = @() }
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

        Add-FullQueueGraphAndControllers -Revision $revF -ValRunId 3008 -DiagnosticReadOnly -JobPrefix 'Diagnostic validation / '
        # Simulate real GitHub branch-dispatch job list: skipped top-level 'Higher-tier graph correctness' alongside succeeded nested diagnostic graph job!
        $global:MvQueueE2e.mvRuns['3008-1'].jobs = @(@{ id = 3008000; runner_id = 0; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped'; steps = @() }) + $global:MvQueueE2e.mvRuns['3008-1'].jobs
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
        foreach ($j in $global:MvQueueE2e.mvRuns['3008-1'].jobs) {
            if ($j.name -ceq 'Diagnostic validation / Main validation diagnostic qualification') { $j.status = 'completed'; $j.conclusion = 'success' }
        }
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

        # --- Slice 5: Queue stall/claim-leak regressions (Standards #1 + Spec #c2) & live non-main diagnostic exclusion (Spec #c3) ---
        $remoteReg = Join-Path $fixture 'remote-reg.git'
        Copy-Item -LiteralPath $remote3 -Destination $remoteReg -Recurse
        $null = & git "--git-dir=$remoteReg" update-ref refs/heads/main $revD
        $global:MvQueueE2e.remote = $remoteReg

        # (1) workflow_run Plan when Invoke-NonUiCohort Plan returns collect=$false (prior unqualified cohort-observation for same runId!)
        #     MUST release its claim instead of leaking it AND dispatch next queued entry when -DispatchNext is set!
        $hReg1 = Open-QueueHistory 'reg1-init' $remoteReg
        $stReg1 = Get-MainValidationQueueState -History $hReg1
        while ($null -ne $stReg1.nextEntry) {
            $cTmp1 = Request-MainValidationQueueClaim -History $hReg1 -ValidationRunId 3900 -ValidationRunAttempt 1 -ValidationEvent 'workflow_dispatch' -ControllerRevision $revD
            $null = Complete-MainValidationQueueClaim -History $hReg1 -ClaimSeq $cTmp1.claim.claimSeq -Disposition 'skipped-already-observed' `
                -Reason 'Reset queue for regression fixture' -ReleasedByRunId 3900 -ReleasedByRunAttempt 1 -ControllerRevision $revD
            $stReg1 = Get-MainValidationQueueState -History $hReg1
        }
        # Enqueue C (so there is a waiting queued candidate behind A), and record a prior cohort-observation for run 3101 so Invoke-NonUiCohort Plan returns collect=$false!
        $fD = New-QueueCiFixture -Revision $revD -CiRunId 604 -CiAttempt 1
        $global:MvQueueE2e.ciRuns['604-1'] = $fD
        $global:MvQueueE2e.evidenceById[$fD.selectionArtifactId] = $fD.selectionDir
        $fA2 = New-QueueCiFixture -Revision $revA -CiRunId 611 -CiAttempt 1
        $global:MvQueueE2e.ciRuns['611-1'] = $fA2
        $global:MvQueueE2e.evidenceById[$fA2.selectionArtifactId] = $fA2.selectionDir
        $fC2 = New-QueueCiFixture -Revision $revC -CiRunId 613 -CiAttempt 1
        $global:MvQueueE2e.ciRuns['613-1'] = $fC2
        $global:MvQueueE2e.evidenceById[$fC2.selectionArtifactId] = $fC2.selectionDir
        $null = Add-MainValidationQueueEntry -History $hReg1 -EntryKind 'main-push' -Revision $revC `
            -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 3102 -TriggerRunAttempt 1 `
            -CiRunId 613 -CiRunAttempt 1 -ControllerRevision $revD
        $obsPrior = @{
            schemaVersion = 1; recordType = 'cohort-observation'; repository = 'geevensingh/org-explorer'
            authority = 'trusted-controller-observation'; controllerRevision = $revD
            baselineEligible = $false; comparisonInputEligible = $false; revision = $null
            validation = 'incomplete'; timingHealth = 'inconclusive'
            cohortRunId = '3101'; cohortRunAttempt = '1'
            observedAt = '2026-12-01T10:00:00Z'; reason = 'Prior unqualified attempt on run 3101'
        }
        $hReg1.observationWriterAuthorized = $true
        $null = Publish-HealthRecord $hReg1 $obsPrior
        Register-MvRun 3101 'workflow_run' 'main' $revD
        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue -DispatchNext `
            -Revision $revA -CiRunId 611 -CiRunAttempt 1 -ValidationRunId 3101 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-wf-nocollect') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remoteReg -SourceGitDirectory $remoteReg `
            -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pWfNoCollect = Get-Content (Join-Path $fixture 's5-wf-nocollect\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $hReg1After = Open-QueueHistory 'reg1-after' $remoteReg
        $stReg1After = Get-MainValidationQueueState -History $hReg1After
        Assert ($pWfNoCollect.collect -eq $false -and $null -eq $pWfNoCollect.claimSeq -and
            $null -eq $stReg1After.activeClaim -and
            $global:MvQueueE2e.dispatches.Count -eq 1 -and
            $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            "workflow_run Plan with collect=false leaked its claim or failed to dispatch next queued candidate (active=$($null -ne $stReg1After.activeClaim), dispatches=$($global:MvQueueE2e.dispatches.Count))."

        # (2) queue-drain Plan when Invoke-NonUiCohort Plan returns collect=$false (prior cohort-observation on run 3103!)
        #     MUST release its claim AND dispatch next queued candidate (D) when -DispatchNext is set!
        $null = Add-MainValidationQueueEntry -History $hReg1After -EntryKind 'main-push' -Revision $revD `
            -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 3104 -TriggerRunAttempt 1 `
            -CiRunId 604 -CiRunAttempt 1 -ControllerRevision $revD
        $obsPriorDrain = $obsPrior.Clone(); $obsPriorDrain.cohortRunId = '3103'
        $hReg1After.observationWriterAuthorized = $true
        $null = Publish-HealthRecord $hReg1After $obsPriorDrain
        Register-MvRun 3103 'workflow_dispatch' 'main' $revD
        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue -DispatchNext `
            -ControllerRef 'refs/heads/main' -ValidationRunId 3103 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-drain-nocollect') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remoteReg -SourceGitDirectory $remoteReg `
            -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pDrainNoCollect = Get-Content (Join-Path $fixture 's5-drain-nocollect\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $hReg2After = Open-QueueHistory 'reg2-after' $remoteReg
        $stReg2After = Get-MainValidationQueueState -History $hReg2After
        Assert ($pDrainNoCollect.collect -eq $false -and $null -eq $pDrainNoCollect.claimSeq -and
            $null -eq $stReg2After.activeClaim -and
            $global:MvQueueE2e.dispatches.Count -eq 1 -and
            $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            "queue-drain Plan with collect=false leaked claim or stalled remaining queued candidate D (active=$($null -ne $stReg2After.activeClaim), dispatches=$($global:MvQueueE2e.dispatches.Count))."

        # (3) Plan exception AFTER claiming (simulate Invoke-NonUiCohort Plan failure by giving run 3105 an invalid event for PublishPlan!)
        #     MUST release claim as 'failed' AND dispatch next queued entry when -DispatchNext is set!
        #     D is still pending; enqueue another entry (diagnostic-nightly) so after D's claim fails, queue-drain dispatches next!
        $null = Add-MainValidationQueueEntry -History $hReg2After -EntryKind 'diagnostic-nightly' -Revision $revD `
            -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId 3106 -TriggerRunAttempt 1 -ControllerRevision $revD
        Register-MvRun 3105 'pull_request' 'main' $revD
        $global:MvQueueE2e.dispatches.Clear()
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue -DispatchNext `
                -ControllerRef 'refs/heads/main' -ValidationRunId 3105 -ValidationRunAttempt 1 `
                -WorkingDirectory (Join-Path $fixture 's5-drain-throw') -ApprovedPolicyVersion ci-timing-v5 `
                -PublishPlan -AllowLocalFixture -HistoryRemote $remoteReg -SourceGitDirectory $remoteReg `
                -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        } 'queue-drain Plan exception after claiming slot'
        $hReg3After = Open-QueueHistory 'reg3-after' $remoteReg
        $stReg3After = Get-MainValidationQueueState -History $hReg3After
        Assert ($null -eq $stReg3After.activeClaim -and $global:MvQueueE2e.dispatches.Count -eq 1 -and
            $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            "Plan exception after claiming failed to release claim and dispatch next queued entry (active=$($null -ne $stReg3After.activeClaim), dispatches=$($global:MvQueueE2e.dispatches.Count))."

        # (4) Observe -DispatchNext when NO active claim exists (already released earlier, NOT freshly reaped!) while queued work remains pending
        #     MUST still dispatch queue-drain (both via workflow_run Observe AND scheduled sweep Observe -TriggerEvent schedule)!
        Register-MvRun 3107 'workflow_dispatch' 'main' $revD -Status 'completed' -Conclusion 'success'
        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -ValidationRunId 3107 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-obs-stranded') -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteReg -DispatchNext -DispatchWorkflow $q3Dispatch
        Assert ($global:MvQueueE2e.dispatches.Count -eq 1 -and $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            'Observe -DispatchNext failed to dispatch stranded queued entry when no active claim existed.'

        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
            -ValidationRunId 3199 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-schedule') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DispatchNext -DispatchWorkflow $q3Dispatch
        Assert ($global:MvQueueE2e.dispatches.Count -eq 1 -and $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            'Scheduled sweep Observe -TriggerEvent schedule -DispatchNext failed to dispatch stranded queued entry.'

        # (5) Live non-main read-only diagnostic cohort execution prevents overlapping main-push cohort while retaining durable enqueue (Spec #c3)!
        #     Clear remaining diagnostic entry so queue is idle; add a live in-progress non-main diagnostic run 3150 executing Higher-tier graph correctness!
        $hReg5 = Open-QueueHistory 'reg5-init' $remoteReg
        $stReg5 = Get-MainValidationQueueState -History $hReg5
        while ($null -ne $stReg5.nextEntry) {
            $cTmp5 = Request-MainValidationQueueClaim -History $hReg5 -ValidationRunId 3905 -ValidationRunAttempt 1 -ValidationEvent 'workflow_dispatch' -ControllerRevision $revD
            $null = Complete-MainValidationQueueClaim -History $hReg5 -ClaimSeq $cTmp5.claim.claimSeq -Disposition 'skipped-already-observed' `
                -Reason 'Clear for live diagnostic test' -ReleasedByRunId 3905 -ReleasedByRunAttempt 1 -ControllerRevision $revD
            $stReg5 = Get-MainValidationQueueState -History $hReg5
        }
        $fD2 = New-QueueCiFixture -Revision $revD -CiRunId 614 -CiAttempt 1
        $global:MvQueueE2e.ciRuns['614-1'] = $fD2
        $global:MvQueueE2e.evidenceById[$fD2.selectionArtifactId] = $fD2.selectionDir
        Register-MvRun 3150 'workflow_dispatch' 'feature/diag' $revF -Status 'in_progress'
        $global:MvQueueE2e.mvRuns['3150-1'].jobs = @(
            @{ id = 31501; name = 'Diagnostic validation / plan-diagnostic'; status = 'completed'; conclusion = 'success' },
            @{ id = 31502; name = 'Diagnostic validation / Higher-tier graph correctness'; status = 'in_progress'; conclusion = $null }
        )
        $global:MvQueueE2e.liveRuns = @($global:MvQueueE2e.mvRuns['3150-1'].run)
        Register-MvRun 3151 'workflow_run' 'main' $revD
        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_run -UseQueue -DispatchNext `
            -Revision $revD -CiRunId 614 -CiRunAttempt 1 -ValidationRunId 3151 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-main-waits-diag') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remoteReg -SourceGitDirectory $remoteReg `
            -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pWaitDiag = Get-Content (Join-Path $fixture 's5-main-waits-diag\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        $hAfterWaitDiag = Open-QueueHistory 'reg5-after-wait' $remoteReg
        $stAfterWaitDiag = Get-MainValidationQueueState -History $hAfterWaitDiag
        Assert ($pWaitDiag.collect -eq $false -and $pWaitDiag.queueState -ceq 'queued' -and
            $null -eq $stAfterWaitDiag.activeClaim -and $stAfterWaitDiag.mainBacklogDepth -eq 1 -and
            $stAfterWaitDiag.pendingMain[0].revision -ceq $revD -and $global:MvQueueE2e.dispatches.Count -eq 0) `
            'Main-push run overlapped a live non-main diagnostic cohort or dropped its durable enqueue.'

        # Once the live diagnostic run completes, Observe -DispatchNext dispatches queue-drain and D claims cleanly!
        $global:MvQueueE2e.mvRuns['3150-1'].run.status = 'completed'; $global:MvQueueE2e.mvRuns['3150-1'].run.conclusion = 'success'
        $global:MvQueueE2e.mvRuns['3150-1'].latestRun = $global:MvQueueE2e.mvRuns['3150-1'].run.Clone()
        $global:MvQueueE2e.liveRuns = @()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -ValidationRunId 3150 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-obs-diag-done') -ApprovedPolicyVersion ci-timing-v5 `
            -AllowLocalFixture -HistoryRemote $remoteReg -DispatchNext -DispatchWorkflow $q3Dispatch
        Assert ($global:MvQueueE2e.dispatches.Count -eq 1 -and $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            'Completion of non-main diagnostic run did not dispatch queue-drain for durably queued main candidate D.'

        # Also verify a mere plan-diagnostic-only run (not executing cohort jobs!) does NOT block main queue-drain!
        Register-MvRun 3152 'workflow_dispatch' 'feature/diag' $revF -Status 'in_progress'
        $global:MvQueueE2e.mvRuns['3152-1'].jobs = @(
            @{ id = 31521; name = 'Diagnostic validation / plan-diagnostic'; status = 'in_progress'; conclusion = $null }
        )
        $global:MvQueueE2e.liveRuns = @($global:MvQueueE2e.mvRuns['3152-1'].run)
        Register-MvRun 3153 'workflow_dispatch' 'main' $revD
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue -DispatchNext `
            -ControllerRef 'refs/heads/main' -ValidationRunId 3153 -ValidationRunAttempt 1 `
            -WorkingDirectory (Join-Path $fixture 's5-drain-after-diag') -ApprovedPolicyVersion ci-timing-v5 `
            -PublishPlan -AllowLocalFixture -HistoryRemote $remoteReg -SourceGitDirectory $remoteReg `
            -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
        $pDrainAfterDiag = Get-Content (Join-Path $fixture 's5-drain-after-diag\plan.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($pDrainAfterDiag.collect -eq $true -and $pDrainAfterDiag.candidateRevision -ceq $revD -and $pDrainAfterDiag.claimSeq -gt 0) `
            'Main queue-drain was blocked by a non-cohort plan-diagnostic-only run or failed to claim D after diagnostic finished.'
        $global:MvQueueE2e.liveRuns = @()

        # (6) Live diagnostic scan MUST NOT skip head_branch == 'main' for ci.yml workflow_dispatch runs
        #     (while still skipping head_branch == 'main' for main-validation.yml runs which already use ci-health-data claims)!
        $liveCiMainApi = {
            param($Endpoint, $Paginate)
            if ($Endpoint -cmatch 'actions/runs\?status=in_progress') {
                return @{ workflow_runs = @(
                    @{ id = 4101; run_attempt = 1; status = 'in_progress'; event = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'; head_branch = 'main'; head_sha = $revD },
                    @{ id = 4102; run_attempt = 1; status = 'in_progress'; event = 'workflow_dispatch'; path = '.github/workflows/ci.yml'; head_branch = 'main'; head_sha = $revD }
                ) }
            }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/4102/attempts/1/jobs?per_page=100') {
                return @(@{ total_count = 1; jobs = @(@{ id = 41021; name = 'Optional manual scale verification / Higher-tier graph correctness'; status = 'in_progress'; conclusion = $null }) })
            }
            throw "Unexpected live ci.yml main scan API call: $Endpoint"
        }
        $foundCiMain = Get-LiveDiagnosticMainValidationRun -CurrentRunId 9999 -ReadApi $liveCiMainApi
        Assert ($null -ne $foundCiMain -and $foundCiMain.runId -ceq '4102' -and $foundCiMain.headBranch -ceq 'main') `
            'Get-LiveDiagnosticMainValidationRun skipped an in_progress ci.yml workflow_dispatch run on main.'

        # (7) Read-only diagnostic plan (without -UseQueue, e.g. ci.yml run_scale_verification on refs/heads/main) MUST fail cleanly
        #     directing operators to main-validation.yml --ref main -f mode=diagnostic-manual for atomic admission!
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode diagnostic-manual `
                -Authority diagnostic-manual -ControllerRef 'refs/heads/main' -Revision $revD `
                -ValidationRunId 3160 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-ci-main-bypass') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteIdle -SourceGitDirectory $remoteIdle
        } 'read-only diagnostic plan bypassing atomic queue on refs/heads/main' 'main-validation\.yml --ref main -f mode=diagnostic-manual'

        # (8) Regression (PRRT_kwDOVlqEMs6-8c6N): Scheduled Observe sweep on a cancelled queued queue-drain run MUST seal an immutable
        #     nonqualifying observation record (preserving any completed sample measurements and suppressing canonical reference promotion)
        #     BEFORE reaping the claim and dispatching the next queued candidate!
        #     At this point on $remoteReg, D is actively claimed on run 3153/1 (workflow_dispatch queue-drain with durable timing-plan!).
        #     Enqueue a waiting diagnostic-nightly entry behind D, add 1 completed sample on run 3153/1, then mark run 3153/1 completed/cancelled!
        $hSealPre = Open-QueueHistory 's5-seal-pre' $remoteReg
        $null = Add-MainValidationQueueEntry -History $hSealPre -EntryKind 'diagnostic-nightly' -Revision $revD `
            -SourceBranch 'main' -TriggerEvent 'schedule' -TriggerRunId 3165 -TriggerRunAttempt 1 -ControllerRevision $revD
        $refCountBeforeSeal = @($hSealPre.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-reference' }).Count
        Add-FullQueueSample -Revision $revD -ValRunId 3153 -Number 1
        $global:MvQueueE2e.mvRuns['3153-1'].jobs += @(
            @{ id = 3153901; name = 'rich-sample-2 / Non-UI cohort sample (2)'; status = 'completed'; conclusion = 'cancelled' },
            @{ id = 3153902; name = 'rich-sample-3 / Non-UI cohort sample (3)'; status = 'completed'; conclusion = 'cancelled' }
        )
        $global:MvQueueE2e.mvRuns['3153-1'].run.status = 'completed'
        $global:MvQueueE2e.mvRuns['3153-1'].run.conclusion = 'cancelled'
        $global:MvQueueE2e.mvRuns['3153-1'].latestRun = $global:MvQueueE2e.mvRuns['3153-1'].run.Clone()
        $global:MvQueueE2e.dispatches.Clear()

        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
            -ValidationRunId 3198 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-seal-cancelled') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DispatchNext -DispatchWorkflow $q3Dispatch

        $hSealPost = Open-QueueHistory 's5-seal-post' $remoteReg
        $stSealPost = Get-MainValidationQueueState -History $hSealPost
        $sealedCohorts3153 = @($hSealPost.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
            $_.cohortRunId -ceq '3153' -and $_.cohortRunAttempt -ceq '1'
        })
        $reapRel3153 = @($hSealPost.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and
            $_.validationRunId -ceq '3153' -and $_.validationRunAttempt -ceq '1' -and $_.disposition -ceq 'stalled-reaped'
        })
        $refCountAfterSeal = @($hSealPost.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-reference' }).Count
        Assert ($sealedCohorts3153.Count -eq 1 -and
            $sealedCohorts3153[0].validation -ceq 'rejected' -and
            $sealedCohorts3153[0].collectionOutcome -ceq 'cancelled' -and
            $sealedCohorts3153[0].samples[0].validation -ceq 'success' -and
            $sealedCohorts3153[0].samples[0].measurements.executionSeconds -eq 150.0 -and
            $refCountAfterSeal -eq $refCountBeforeSeal -and
            $reapRel3153.Count -eq 1 -and
            $null -eq $stSealPost.activeClaim -and
            $global:MvQueueE2e.dispatches.Count -eq 1 -and
            $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
            "Scheduled Observe on cancelled queued run 3153/1 did not seal partial measurements as nonqualifying history before reaping and dispatching next (sealed=$($sealedCohorts3153.Count), reaped=$($reapRel3153.Count), dispatches=$($global:MvQueueE2e.dispatches.Count))."
        # Confirm sealing commit is strictly an ancestor of the stalled-reaped release commit!
        $sealPath = Get-NonUiCohortPath $sealedCohorts3153[0]
        $relPath = Get-MainValidationQueuePath $reapRel3153[0]
        $sealCommit = (& git "--git-dir=$remoteReg" log -n 1 --format=%H refs/heads/ci-health-data -- $sealPath).Trim()
        $relCommit = (& git "--git-dir=$remoteReg" log -n 1 --format=%H refs/heads/ci-health-data -- $relPath).Trim()
        & git "--git-dir=$remoteReg" merge-base --is-ancestor $sealCommit $relCommit
        Assert ($LASTEXITCODE -eq 0 -and $sealCommit -cne $relCommit) `
            'Immutable observation record was not sealed BEFORE reaping the cancelled claim.'

        # (9) Regression (PRRT_kwDOVlqEMs6_YUic & PRRT_kwDOVlqEMs6_d8eT): Scheduled Observe sweep paginates beyond the
        #     first page (100 newer successful runs on page 1) to reconcile an older missed eligible main commit on page 2,
        #     authenticating its CI, re-enqueueing it with triggerEvent='schedule', and dispatching queue-drain!
        $remoteMiss = Join-Path $fixture 'remote-missed-admission.git'
        Copy-Item -LiteralPath $remote3 -Destination $remoteMiss -Recurse
        $null = & git "--git-dir=$remoteMiss" update-ref refs/heads/main $revD
        $null = & git "--git-dir=$remoteMiss" update-ref -d refs/heads/ci-health-data 2>$null
        $prevRemoteMiss = $global:MvQueueE2e.remote
        $global:MvQueueE2e.remote = $remoteMiss
        try {
            $fillerRuns = [Collections.Generic.List[object]]::new()
            $nowIso = [DateTimeOffset]::UtcNow.ToString('O')
            for ($fi = 0; $fi -lt 102; $fi++) {
                $fillerRuns.Add(@{
                    id = 90000 - $fi; run_attempt = 1; head_sha = ('f' * 40); head_branch = 'main'
                    event = 'push'; path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
                    created_at = $nowIso
                    repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                    head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                })
            }
            $run614WithDate = $global:MvQueueE2e.ciRuns['614-1'].run.Clone()
            $run614WithDate.created_at = $nowIso
            $fillerRuns.Add($run614WithDate)
            $global:MvQueueE2e.mainCiRuns = @($fillerRuns)
            $global:MvQueueE2e.mainCiPagesRequested = [Collections.Generic.List[int]]::new()
            $global:MvQueueE2e.dispatches.Clear()
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
                -ValidationRunId 3199 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-reconcile-missed') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteMiss `
                -DownloadArtifact $q3DownloadById -DispatchNext -DispatchWorkflow $q3Dispatch
            $pagesSeen = @($global:MvQueueE2e.mainCiPagesRequested)
            $global:MvQueueE2e.mainCiRuns = @()
            $hMissAfter = Open-QueueHistory 's5-miss-after' $remoteMiss
            $stMissAfter = Get-MainValidationQueueState -History $hMissAfter
            $reEnqD = @($hMissAfter.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
                $_.entryKind -ceq 'main-push' -and $_.revision -ceq $revD -and $_.ciRunId -ceq '614' -and $_.triggerEvent -ceq 'schedule'
            })
            Assert (($pagesSeen -contains 1) -and ($pagesSeen -contains 2) -and
                $reEnqD.Count -eq 1 -and $stMissAfter.mainBacklogDepth -eq 1 -and
                $stMissAfter.nextEntry.revision -ceq $revD -and
                $global:MvQueueE2e.dispatches.Count -eq 1 -and
                $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
                "Scheduled Observe did not paginate past page 1 to reconcile, re-enqueue, and dispatch missed main commit D (pages=$($pagesSeen -join ','), reEnq=$($reEnqD.Count))."

            # Idempotency: a second sweep does not duplicate the enqueue or re-fail on already-queued D.
            $global:MvQueueE2e.mainCiRuns = @($fillerRuns)
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
                -ValidationRunId 3200 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-reconcile-idem') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteMiss `
                -DownloadArtifact $q3DownloadById
            $global:MvQueueE2e.mainCiRuns = @()
            $hMissIdem = Open-QueueHistory 's5-miss-idem' $remoteMiss
            $reEnqD2 = @($hMissIdem.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
                $_.entryKind -ceq 'main-push' -and $_.revision -ceq $revD
            })
            Assert ($reEnqD2.Count -eq 1) 'Repeated scheduled Observe created duplicate enqueues for an already reconciled main commit.'

            # (10) Regression (PRRT_kwDOVlqEMs6_d8eC): A transient API error during queued CI re-authentication
            #      records a visible admission-failed incident while KEEPING the candidate pending (no terminal
            #      blocked claim), so the candidate recovers and claims cleanly once the API recovers; whereas
            #      confirmed nonpassing CI still terminally blocks the invalid entry and advances the queue!
            $global:MvQueueE2e.transientFailCiRunIds = [Collections.Generic.HashSet[string]]::new([string[]]@('614'), [StringComparer]::Ordinal)
            Assert-Rejected {
                & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue `
                    -ValidationRunId 3201 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-drain-transient-503') `
                    -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -AllowLocalFixture -HistoryRemote $remoteMiss `
                    -SourceGitDirectory $remoteMiss -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
            } 'transient API 503 during queued CI re-authentication' 'uncertain/transient'
            $global:MvQueueE2e.transientFailCiRunIds.Clear()
            $hAfterTransient = Open-QueueHistory 's5-after-transient' $remoteMiss
            $stAfterTransient = Get-MainValidationQueueState -History $hAfterTransient
            $blockedAfterTransient = @($hAfterTransient.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and $_.disposition -ceq 'blocked'
            })
            $incAfterTransient = @($hAfterTransient.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-incident' -and
                $_.incidentKind -ceq 'admission-failed' -and $_.revision -ceq $revD
            })
            Assert ($blockedAfterTransient.Count -eq 0 -and $incAfterTransient.Count -eq 1 -and
                $stAfterTransient.mainBacklogDepth -eq 1 -and $stAfterTransient.nextEntry.revision -ceq $revD) `
                "Transient CI re-authentication error terminally blocked D instead of keeping it pending with a visible incident (blocked=$($blockedAfterTransient.Count), backlog=$($stAfterTransient.mainBacklogDepth))."

            # Once the transient API error resolves, the next queue-drain claims and plans D cleanly!
            Register-MvRun 3202 'workflow_dispatch' 'main' $revD
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue `
                -ValidationRunId 3202 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-drain-recovered') `
                -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remoteMiss `
                -SourceGitDirectory $remoteMiss -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
            $planRecD = Get-Content (Join-Path $fixture 's5-drain-recovered\plan.json') -Raw | ConvertFrom-Json -AsHashtable
            Assert ($planRecD.collect -eq $true -and $planRecD.candidateRevision -ceq $revD -and [int]$planRecD.claimSeq -eq 1) `
                'Candidate D kept pending after transient API error did not recover and claim on retry.'

            # Confirmed nonpassing CI during queue-drain re-authentication STILL terminally blocks and advances!
            $hConfBlock = Open-QueueHistory 's5-conf-block-prep' $remoteMiss
            $null = Complete-MainValidationQueueClaim -History $hConfBlock -ClaimSeq 1 -Disposition 'qualified' `
                -ReleasedByRunId 3202 -ReleasedByRunAttempt 1 -ControllerRevision $revD -Reason 'Done'
            $fBadC = New-QueueCiFixture -Revision $revC -CiRunId 616 -CiAttempt 1
            $fBadC.run.conclusion = 'failure'; $fBadC.latestRun.conclusion = 'failure'
            $global:MvQueueE2e.ciRuns['616-1'] = $fBadC
            $global:MvQueueE2e.evidenceById[$fBadC.selectionArtifactId] = $fBadC.selectionDir
            $null = Add-MainValidationQueueEntry -History $hConfBlock -EntryKind 'main-push' -Revision $revC `
                -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 3203 -TriggerRunAttempt 1 `
                -CiRunId 616 -CiRunAttempt 1 -ControllerRevision $revD
            Assert-Rejected {
                & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -TriggerEvent workflow_dispatch -DispatchMode queue-drain -UseQueue `
                    -ValidationRunId 3204 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-drain-confirmed-fail') `
                    -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -AllowLocalFixture -HistoryRemote $remoteMiss `
                    -SourceGitDirectory $remoteMiss -DownloadArtifact $q3DownloadById -DispatchWorkflow $q3Dispatch
            } 'confirmed nonpassing CI during queued re-authentication' 'failed re-authentication'
            $hAfterConfBlock = Open-QueueHistory 's5-after-conf-block' $remoteMiss
            $stAfterConfBlock = Get-MainValidationQueueState -History $hAfterConfBlock
            $blockedConf = @($hAfterConfBlock.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and
                $_.disposition -ceq 'blocked' -and $_.revision -ceq $revC
            })
            Assert ($blockedConf.Count -eq 1 -and $stAfterConfBlock.mainBacklogDepth -eq 0) `
                'Confirmed nonpassing CI during queue-drain re-authentication was not terminally blocked.'

            # (11) Regression (PRRT_kwDOVlqEMs6_ekBR): After revC's CI 616/1 was terminally blocked BEFORE any
            #      higher-tier cohort executed, a newer successful CI attempt 616/2 IS recovered by scheduled Observe
            #      (while already-blocked 616/1 is skipped AND revD, whose cohort already executed/qualified, is NOT rerun
            #      even when a newer passing CI run 618/1 exists for revD)!
            $fGoodC2 = New-QueueCiFixture -Revision $revC -CiRunId 616 -CiAttempt 2
            $global:MvQueueE2e.ciRuns['616-2'] = $fGoodC2
            $global:MvQueueE2e.evidenceById[$fGoodC2.selectionArtifactId] = $fGoodC2.selectionDir
            $fNewD = New-QueueCiFixture -Revision $revD -CiRunId 618 -CiAttempt 1
            $global:MvQueueE2e.ciRuns['618-1'] = $fNewD
            $global:MvQueueE2e.evidenceById[$fNewD.selectionArtifactId] = $fNewD.selectionDir
            $runC2 = $fGoodC2.run.Clone(); $runC2.created_at = $nowIso
            $runC1Old = $fBadC.run.Clone(); $runC1Old.conclusion = 'success'; $runC1Old.created_at = $nowIso
            $runDNew = $fNewD.run.Clone(); $runDNew.created_at = $nowIso
            $global:MvQueueE2e.mainCiRuns = @($runDNew, $runC2, $runC1Old)
            $global:MvQueueE2e.dispatches.Clear()
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
                -ValidationRunId 3205 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-recover-newer-attempt') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteMiss `
                -DownloadArtifact $q3DownloadById -DispatchNext -DispatchWorkflow $q3Dispatch
            $global:MvQueueE2e.mainCiRuns = @()
            $hAfterRetryRec = Open-QueueHistory 's5-after-retry-rec' $remoteMiss
            $stAfterRetryRec = Get-MainValidationQueueState -History $hAfterRetryRec
            $enqC2 = @($hAfterRetryRec.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
                $_.entryKind -ceq 'main-push' -and $_.revision -ceq $revC -and $_.ciRunId -ceq '616' -and $_.ciRunAttempt -ceq '2'
            })
            $enqDNew = @($hAfterRetryRec.records | Where-Object {
                $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
                $_.entryKind -ceq 'main-push' -and $_.revision -ceq $revD -and $_.ciRunId -ceq '618'
            })
            Assert ($enqC2.Count -eq 1 -and $enqDNew.Count -eq 0 -and
                $stAfterRetryRec.mainBacklogDepth -eq 1 -and $stAfterRetryRec.nextEntry.entryId -ceq "$revC-616-2" -and
                $global:MvQueueE2e.dispatches.Count -eq 1 -and $global:MvQueueE2e.dispatches[0].inputs.mode -ceq 'queue-drain') `
                "Scheduled Observe failed to recover newer successful CI attempt 616/2 after pre-cohort blocked 616/1, or erroneously re-enqueued already-executed revD (enqC2=$($enqC2.Count), enqDNew=$($enqDNew.Count))."
        } finally {
            $global:MvQueueE2e.mainCiRuns = @()
            $null = $global:MvQueueE2e.Remove('mainCiPagesRequested')
            $null = $global:MvQueueE2e.Remove('transientFailCiRunIds')
            $global:MvQueueE2e.remote = $prevRemoteMiss
        }

        # Also test cancelled queued main-push claim with NO timing-plan yet -> seals immutable cohort-observation BEFORE reaping!
        $fC3 = New-QueueCiFixture -Revision $revC -CiRunId 615 -CiAttempt 1
        $global:MvQueueE2e.ciRuns['615-1'] = $fC3
        $global:MvQueueE2e.evidenceById[$fC3.selectionArtifactId] = $fC3.selectionDir
        $enqNoPlan = Add-MainValidationQueueEntry -History $hSealPost -EntryKind 'main-push' -Revision $revC `
            -SourceBranch 'main' -TriggerEvent 'workflow_run' -TriggerRunId 3170 -TriggerRunAttempt 1 `
            -CiRunId 615 -CiRunAttempt 1 -ControllerRevision $revD
        $claimNoPlan = Request-MainValidationQueueClaim -History $hSealPost -ValidationRunId 3171 -ValidationRunAttempt 1 `
            -ValidationEvent 'workflow_dispatch' -ControllerRevision $revD -ExpectedEntryId $enqNoPlan.record.entryId
        Register-MvRun 3171 'workflow_dispatch' 'main' $revD -Status 'completed' -Conclusion 'cancelled'
        $global:MvQueueE2e.mvRuns['3171-1'].jobs = @(@{ id = 317101; name = 'plan'; status = 'completed'; conclusion = 'cancelled' })
        $global:MvQueueE2e.dispatches.Clear()
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent schedule -ControllerRevision $revD `
            -ValidationRunId 3197 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 's5-obs-seal-noplan') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DispatchNext -DispatchWorkflow $q3Dispatch
        $hSealNoPlan = Open-QueueHistory 's5-seal-noplan-post' $remoteReg
        $obs3171 = @($hSealNoPlan.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and
            $_.cohortRunId -ceq '3171' -and $_.cohortRunAttempt -ceq '1'
        })
        $rel3171 = @($hSealNoPlan.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and
            $_.validationRunId -ceq '3171' -and $_.validationRunAttempt -ceq '1' -and $_.disposition -ceq 'stalled-reaped'
        })
        Assert ($obs3171.Count -eq 1 -and $obs3171[0].collectionOutcome -ceq 'cancelled' -and !$obs3171[0].baselineEligible -and
            $rel3171.Count -eq 1 -and $global:MvQueueE2e.dispatches.Count -eq 1) `
            'Cancelled queued run without timing-plan did not seal immutable cohort-observation before reaping and dispatching next.'

        # (12) Regression (PRRT_kwDOVlqEMs6_fPyn): When already-observed candidate revB is retriggered via
        #      workflow_run AFTER main has advanced to an unobserved commit (so controller run.head_sha is NOT observed),
        #      Observe reads candidateRevision + queueState='already-observed' from the exact-attempt plan artifact
        #      and exits cleanly with ZERO spurious immutable incomplete observation on ci-health-data!
        $unobservedControllerSha = 'e' * 40
        $tipBeforeAlreadyObs = (& git "--git-dir=$remoteReg" rev-parse refs/heads/ci-health-data).Trim()
        $alreadyObsPlanDir = Join-Path $fixture 's5-already-obs-plan-3172'
        New-Item -ItemType Directory -Path $alreadyObsPlanDir -Force | Out-Null
        @{
            collect = $false; authority = 'trusted-main-push'; candidateRevision = $revB; sourceBranch = 'main'
            ciRunId = '602'; ciRunAttempt = '1'; claimSeq = $null; queueState = 'already-observed'
            reason = 'Already durably observed; no retry-until-green.'
        } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $alreadyObsPlanDir 'plan.json') -Encoding utf8NoBOM
        $global:MvQueueE2e.evidenceById['3172001'] = $alreadyObsPlanDir
        Register-MvRun 3172 'workflow_run' 'main' $unobservedControllerSha -Status 'completed' -Conclusion 'success'
        $global:MvQueueE2e.mvRuns['3172-1'].jobs = @(
            @{ id = 317201; name = 'plan'; status = 'completed'; conclusion = 'success' },
            @{ id = 317202; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped' }
        )
        $global:MvQueueE2e.mvRuns['3172-1'].artifacts = @(
            @{
                id = 3172001; name = 'main-validation-plan-3172-1'; expired = $false; size_in_bytes = 256
                workflow_run = @{ id = 3172; head_sha = $unobservedControllerSha }
            }
        )
        $obsAlreadyWork = Join-Path $fixture 's5-obs-already-obs-retrigger'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent workflow_run `
            -ValidationRunId 3172 -ValidationRunAttempt 1 -WorkingDirectory $obsAlreadyWork `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DownloadArtifact $q3DownloadById
        $tipAfterAlreadyObs = (& git "--git-dir=$remoteReg" rev-parse refs/heads/ci-health-data).Trim()
        $obsAlreadySum = Get-Content -LiteralPath (Join-Path $obsAlreadyWork 'summary.md') -Raw
        Assert ($tipAfterAlreadyObs -ceq $tipBeforeAlreadyObs -and
            $obsAlreadySum.Contains('Main validation already observed') -and
            $obsAlreadySum.Contains($revB)) `
            "Observe wrote spurious history or checked unobserved controller head_sha ($unobservedControllerSha) instead of exact-attempt plan candidate ($revB) on already-observed retrigger.`nSummary:`n$obsAlreadySum"

        # (13) Regression (Main validation failed-job-only partial rerun refusal):
        #      When plan succeeded on attempt 1 and GitHub Actions 'Re-run failed jobs' runs attempt 2+,
        #      Decision/Qualify/Release fail closed with structured qualification-status.json (reason='partial-rerun-refused'),
        #      and Observe skips writing spurious unavailable cohort-observation commits once attempt 1 already has durable history!
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Authority trusted-main-push `
                -Revision $revD -CiRunId 614 -CiRunAttempt 1 -ClaimSeq 1 -PlanRunAttempt 1 `
                -ValidationRunId 3153 -ValidationRunAttempt 2 -WorkingDirectory (Join-Path $fixture 's5-partial-dec') `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg
        } 'partial rerun in Decision stage' 'Failed-job-only rerun refused'

        $partialAuthDir = Join-Path $fixture 's5-partial-qual-auth'
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority trusted-main-push `
                -Revision $revD -CiRunId 614 -CiRunAttempt 1 -ClaimSeq 1 -PlanRunAttempt 1 `
                -ValidationRunId 3153 -ValidationRunAttempt 2 -WorkingDirectory $partialAuthDir `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg
        } 'authoritative partial rerun in Qualify stage' 'Failed-job-only rerun refused'
        $partialAuthStatus = Get-Content -LiteralPath (Join-Path $partialAuthDir 'qualification-status.json') -Raw | ConvertFrom-Json -AsHashtable
        $partialAuthSum = Get-Content -LiteralPath (Join-Path $partialAuthDir 'summary.md') -Raw
        Assert (!$partialAuthStatus.qualified -and !$partialAuthStatus.productionQualified -and
            $partialAuthStatus.reason -ceq 'partial-rerun-refused' -and
            $partialAuthStatus.planRunAttempt -ceq '1' -and $partialAuthStatus.validationRunAttempt -ceq '2' -and
            $partialAuthSum.Contains('Main validation partial rerun REFUSED') -and
            $partialAuthSum.Contains('diagnostic-manual')) `
            'Authoritative partial rerun refusal did not emit structured qualification-status.json and actionable remediation.'

        $partialDiagDir = Join-Path $fixture 's5-partial-qual-diag'
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority diagnostic-manual `
                -Revision $revF -SourceBranch 'feature/diag' -PlanRunAttempt 1 `
                -ValidationRunId 3008 -ValidationRunAttempt 2 -WorkingDirectory $partialDiagDir `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg
        } 'diagnostic partial rerun in Qualify stage' 'Failed-job-only rerun refused'
        $partialDiagStatus = Get-Content -LiteralPath (Join-Path $partialDiagDir 'qualification-status.json') -Raw | ConvertFrom-Json -AsHashtable
        $partialDiagSum = Get-Content -LiteralPath (Join-Path $partialDiagDir 'summary.md') -Raw
        Assert (!$partialDiagStatus.qualified -and $partialDiagStatus.reason -ceq 'partial-rerun-refused' -and
            $partialDiagSum.Contains('Re-run all jobs') -and
            $partialDiagSum.Contains("-f mode=diagnostic-manual -f revision=$revF")) `
            'Diagnostic partial rerun refusal did not direct operator to Re-run all jobs or pin -f revision to the refused candidate.'

        # Defense-in-depth: even if -PlanRunAttempt is omitted, a stale ClaimSeq owned by attempt 1 of the same run fails closed as partial-rerun-refused.
        $claim3153 = @((Open-QueueHistory 's5-find-3153' $remoteReg).records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
            $_.validationRunId -ceq '3153' -and $_.validationRunAttempt -ceq '1'
        })[0]
        $global:MvQueueE2e.mvRuns['3153-2'] = @{
            run = @{
                id = 3153; run_attempt = 2; head_sha = $revD; event = 'workflow_dispatch'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'in_progress'; conclusion = $null
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            latestRun = @{
                id = 3153; run_attempt = 2; head_sha = $revD; event = 'workflow_dispatch'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'in_progress'; conclusion = $null
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            jobs = @()
            artifacts = @()
        }
        $partialNoParamDir = Join-Path $fixture 's5-partial-qual-noparam'
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Authority trusted-main-push `
                -Revision $revD -CiRunId 614 -CiRunAttempt 1 -ClaimSeq ([int]$claim3153.claimSeq) `
                -ValidationRunId 3153 -ValidationRunAttempt 2 -WorkingDirectory $partialNoParamDir `
                -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
                -SourceGitDirectory $remoteReg -DownloadArtifact $q3DownloadById
        } 'partial rerun with omitted PlanRunAttempt and stale attempt-1 ClaimSeq' 'Failed-job-only rerun refused'
        $partialNoParamStatus = Get-Content -LiteralPath (Join-Path $partialNoParamDir 'qualification-status.json') -Raw | ConvertFrom-Json -AsHashtable
        Assert ($partialNoParamStatus.reason -ceq 'partial-rerun-refused' -and $partialNoParamStatus.planRunAttempt -ceq '1') `
            'Defense-in-depth stale ClaimSeq check did not classify partial rerun cleanly.'

        # Stage Release refuses to release another attempt's claim!
        Assert-Rejected {
            & "$root\eng\Invoke-MainValidation.ps1" -Stage Release -ClaimSeq ([int]$claim3153.claimSeq) `
                -QualifyStepOutcome failure -ValidationRunId 3153 -ValidationRunAttempt 2 `
                -WorkingDirectory (Join-Path $fixture 's5-partial-release') -AllowLocalFixture -HistoryRemote $remoteReg
        } 'Release targeting another attempt claim' 'partial reruns cannot release'

        # Stage Observe recognizes refused partial rerun of a workflow_run whose attempt 1 already has durable history -> ZERO spurious ci-health-data writes!
        $tipBeforePartialObs = (& git "--git-dir=$remoteReg" rev-parse refs/heads/ci-health-data).Trim()
        $partialObsArtDir = Join-Path $fixture 's5-partial-obs-art'
        New-Item -ItemType Directory -Path $partialObsArtDir -Force | Out-Null
        @{
            qualified = $false; authoritative = $false; productionQualified = $false; authority = 'trusted-main-push'
            reason = 'partial-rerun-refused'; revision = $revD
            validationRunId = '3153'; validationRunAttempt = '2'; planRunAttempt = '1'
        } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $partialObsArtDir 'qualification-status.json') -Encoding utf8NoBOM
        $global:MvQueueE2e.evidenceById['3153002'] = $partialObsArtDir
        $global:MvQueueE2e.mvRuns['3153-2'] = @{
            run = @{
                id = 3153; run_attempt = 2; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            latestRun = @{
                id = 3153; run_attempt = 2; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            jobs = @(@{ id = 315399; name = 'Main validation qualification'; status = 'completed'; conclusion = 'failure' })
            artifacts = @(
                @{
                    id = 3153002; name = 'main-validation-qualification-3153-2'; expired = $false; size_in_bytes = 256
                    workflow_run = @{ id = 3153; head_sha = $revD }
                }
            )
        }
        $obsPartialWork = Join-Path $fixture 's5-obs-partial-rerun'
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent workflow_run `
            -ValidationRunId 3153 -ValidationRunAttempt 2 -WorkingDirectory $obsPartialWork `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DownloadArtifact $q3DownloadById
        $tipAfterPartialObs = (& git "--git-dir=$remoteReg" rev-parse refs/heads/ci-health-data).Trim()
        $obsPartialSum = Get-Content -LiteralPath (Join-Path $obsPartialWork 'summary.md') -Raw
        Assert ($tipAfterPartialObs -ceq $tipBeforePartialObs -and
            $obsPartialSum.Contains('Main validation partial rerun refused')) `
            "Observe wrote spurious unavailable history for a refused partial rerun whose attempt 1 already had durable history.`nSummary:`n$obsPartialSum"

        # Negative Observe check: a failed attempt 2 whose claimed planRunAttempt (1) has NO durable history on ci-health-data STILL records unavailable history!
        $global:MvQueueE2e.mvRuns['3999-2'] = @{
            run = @{
                id = 3999; run_attempt = 2; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            latestRun = @{
                id = 3999; run_attempt = 2; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            jobs = @(@{ id = 399999; name = 'Main validation qualification'; status = 'completed'; conclusion = 'failure' })
            artifacts = @(
                @{
                    id = 3999002; name = 'main-validation-qualification-3999-2'; expired = $false; size_in_bytes = 256
                    workflow_run = @{ id = 3999; head_sha = $revD }
                }
            )
        }
        $partialNoHistArtDir = Join-Path $fixture 's5-partial-obs-nohist-art'
        New-Item -ItemType Directory -Path $partialNoHistArtDir -Force | Out-Null
        @{
            qualified = $false; authoritative = $false; productionQualified = $false; authority = 'trusted-main-push'
            reason = 'partial-rerun-refused'; revision = $revD
            validationRunId = '3999'; validationRunAttempt = '2'; planRunAttempt = '1'
        } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $partialNoHistArtDir 'qualification-status.json') -Encoding utf8NoBOM
        $global:MvQueueE2e.evidenceById['3999002'] = $partialNoHistArtDir
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent workflow_run `
            -ValidationRunId 3999 -ValidationRunAttempt 2 -WorkingDirectory (Join-Path $fixture 's5-obs-partial-nohist') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DownloadArtifact $q3DownloadById
        $hAfterNoHist = Open-QueueHistory 's5-after-nohist' $remoteReg
        $obs3999 = @($hAfterNoHist.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and
            $_.cohortRunId -ceq '3999' -and $_.cohortRunAttempt -ceq '2'
        })
        Assert ($obs3999.Count -eq 1 -and !$obs3999[0].baselineEligible) `
            'Observe suppressed unavailable recording when the referenced earlier plan attempt had no durable history on ci-health-data.'

        # Malformed/truncated qualification-status.json in Observe must be treated as unverified and fall back to unavailable cohort-observation!
        $partialBadJsonDir = Join-Path $fixture 's5-partial-obs-badjson-art'
        New-Item -ItemType Directory -Path $partialBadJsonDir -Force | Out-Null
        '{ "reason": "partial-rerun-refused", truncated' | Set-Content -LiteralPath (Join-Path $partialBadJsonDir 'qualification-status.json') -Encoding utf8NoBOM
        $global:MvQueueE2e.evidenceById['3153003'] = $partialBadJsonDir
        $global:MvQueueE2e.mvRuns['3153-3'] = @{
            run = @{
                id = 3153; run_attempt = 3; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            latestRun = @{
                id = 3153; run_attempt = 3; head_sha = $revD; event = 'workflow_run'; head_branch = 'main'
                path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'
                repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            }
            jobs = @(@{ id = 315398; name = 'Main validation qualification'; status = 'completed'; conclusion = 'failure' })
            artifacts = @(
                @{
                    id = 3153003; name = 'main-validation-qualification-3153-3'; expired = $false; size_in_bytes = 64
                    workflow_run = @{ id = 3153; head_sha = $revD }
                }
            )
        }
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -TriggerEvent workflow_run `
            -ValidationRunId 3153 -ValidationRunAttempt 3 -WorkingDirectory (Join-Path $fixture 's5-obs-partial-badjson') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteReg `
            -DownloadArtifact $q3DownloadById
        $hAfterBadJson = Open-QueueHistory 's5-after-badjson' $remoteReg
        $obs3153BadJson = @($hAfterBadJson.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and
            $_.cohortRunId -ceq '3153' -and $_.cohortRunAttempt -ceq '3'
        })
        Assert ($obs3153BadJson.Count -eq 1 -and !$obs3153BadJson[0].baselineEligible) `
            'Observe failed or skipped unavailable recording when qualification-status.json was malformed/truncated.'

        Write-Host "PASS: Main validation queue Slice 3 & 5 full e2e ($checks checks)."
    } finally {
        Remove-Item Function:\gh -ErrorAction SilentlyContinue
        Remove-Variable MvQueueE2e -Scope Global -ErrorAction SilentlyContinue
    }
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
