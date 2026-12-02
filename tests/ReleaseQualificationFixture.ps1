if (!(Get-Command Get-LaneHealthRecordTypes -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\..\eng\LaneHealth.ps1"
}
if (!(Get-Command New-RichCohortSampleFixture -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\UiScaleUnionFixture.ps1"
}

function Write-TwoTierSourcePolicies([string]$SourceDirectory) {
    $eng = Join-Path $SourceDirectory 'eng'
    New-Item -ItemType Directory -Path $eng -Force | Out-Null
    '{"version":"ci-two-tier-v2"}' | Set-Content (Join-Path $eng 'ci-acceptance-policy.json') -Encoding utf8NoBOM
    '{"version":"ci-timing-v5"}' | Set-Content (Join-Path $eng 'timing-policy.json') -Encoding utf8NoBOM
    '{"version":"core-goal-safety-v2"}' | Set-Content (Join-Path $eng 'core-timing-policy.json') -Encoding utf8NoBOM
    '{"version":"desktop-reading-safety-v2"}' | Set-Content (Join-Path $eng 'desktop-timing-policy.json') -Encoding utf8NoBOM
    '{"version":"high-resolution-headroom-v2"}' | Set-Content (Join-Path $eng 'high-resolution-timing-policy.json') -Encoding utf8NoBOM
}

function Add-ReleaseQualificationToHistory {
    param(
        [Parameter(Mandatory)][string]$WorkRoot,
        [Parameter(Mandatory)][string]$HistoryRemote,
        [Parameter(Mandatory)][string]$Revision,
        [string]$BootstrapRevision,
        [string]$MainRevision,
        [string]$ControllerHeadSha,
        [long]$CiRunId = 420,
        [int]$CiConsumingAttempt = 2,
        [int[]]$WorkerProducerAttempts = @(1, 2, 1, 1, 1, 1),
        [long]$ValidationRunId = 900,
        [int]$ValidationRunAttempt = 1,
        [switch]$Extended,
        [switch]$Inconclusive,
        [switch]$OmitQualification,
        [switch]$QueuedMainDispatch,
        [int]$ClaimSeq = 1,
        [long]$EnqueueRunId = 880,
        [int]$EnqueueRunAttempt = 1
    )
    if (!$BootstrapRevision) { $BootstrapRevision = $Revision }
    if (!$MainRevision) { $MainRevision = $Revision }
    if (!$ControllerHeadSha) { $ControllerHeadSha = $MainRevision }

    $script:RichTypingVersions[$Revision] = 'rich-note-original-v1'
    $allTypes = Get-LaneHealthRecordTypes
    $histDir = Join-Path $WorkRoot ("hist-" + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.git')
    $history = Open-HealthHistory $histDir $HistoryRemote -AllowLocalFixture -RecordTypes $allTypes

    $workerDefs = @(
        @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models'; selection = 'Category!=HigherTierGraph' },
        @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence'; selection = 'Category!=Performance' },
        @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)'; selection = 'desktop-people' },
        @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)'; selection = 'desktop-workspace' },
        @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)'; selection = 'high-resolution-reading' },
        @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)'; selection = 'high-resolution-context' }
    )
    $ciJobs = @()
    $workerRows = @()
    $baseCiJobId = [int]($CiRunId * 100)
    $baseCiArtId = [int]($CiRunId * 1000)
    for ($i = 0; $i -lt $workerDefs.Count; $i++) {
        $def = $workerDefs[$i]
        $prod = [string]$WorkerProducerAttempts[$i]
        $exec = if ($prod -ceq [string]$CiConsumingAttempt) { 'new' } else { 'reused' }
        $jobId = $baseCiJobId + $i + 1
        $artId = [string]($baseCiArtId + $i + 1)
        $ciJobs += @{ id = $jobId; name = $def.job; status = 'completed'; conclusion = 'success' }
        $workerRows += [ordered]@{
            worker = $def.worker; lane = $def.lane; partition = $def.partition
            selection = $def.selection; producerAttempt = $prod; execution = $exec
            effectiveJobId = $jobId; artifactId = $artId; artifactName = "$($def.worker)-attempt-$prod"
            originAuthenticated = $true; accepted = $true; cohortSampleEligible = $false
        }
    }
    $ciGateJobId = $baseCiJobId + 99
    $ciJobs += @{ id = $ciGateJobId; name = 'CI'; status = 'completed'; conclusion = 'success' }

    $sourcePolicies = [ordered]@{
        acceptance = 'ci-two-tier-v2'; timing = 'ci-timing-v5'
        core = 'core-goal-safety-v2'; desktop = 'desktop-reading-safety-v2'
        highResolution = 'high-resolution-headroom-v2'; noteTyping = 'rich-note-original-v1'
    }
    $lowerTierCi = [ordered]@{
        workflowPath = '.github/workflows/ci.yml'
        repository = 'geevensingh/org-explorer'
        revision = $Revision
        runHeadRevision = $Revision
        runId = [string]$CiRunId
        consumingAttempt = [string]$CiConsumingAttempt
        contractVersion = 'ci-two-tier-v2'
        tier = 'lower-tier-ci'
        accepted = $true
        hasReusedWorkers = (@($workerRows | Where-Object { $_.execution -ceq 'reused' }).Count -gt 0)
        selectionArtifactId = [string]($baseCiArtId + 99)
        selectionArtifactName = "ci-selection-attempt-$CiConsumingAttempt"
        selectionArtifactDigest = 'sha256:' + ('1' * 64)
        selectionJsonSha256 = 'a' * 64
        ciGateJobId = $ciGateJobId
        sourcePolicies = $sourcePolicies
        workers = $workerRows
    }

    $graphJobId = [int]($ValidationRunId * 1000) + 1
    $graphRunnerId = [int]($ValidationRunId * 1000) + 501
    $graphArtId = [string]([int]($ValidationRunId * 1000) + 901)
    $graphInv = [guid]::NewGuid().ToString('N')
    $movedTest = 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
    $higherTierGraph = [ordered]@{
        suite = 'higher-tier-graph'; tier = 'higher-tier-validation'
        contractVersion = 'ci-two-tier-v2'; selectionId = 'higher-tier-graph-v1'
        filter = 'Category=HigherTierGraph'; excludedFromLowerTierFilter = 'Category!=HigherTierGraph'
        requiredTests = @($movedTest)
        revision = $Revision; runId = [string]$ValidationRunId; runAttempt = [string]$ValidationRunAttempt
        jobId = $graphJobId; runnerId = $graphRunnerId
        invocationId = $graphInv; runDirectory = "run-$graphInv"
        outcome = 'success'; testsPassed = 1; testsTotal = 1
        executionSeconds = 42.5; ceilingSeconds = 660
        artifactId = $graphArtId
        artifactName = "higher-tier-graph-$Revision-$ValidationRunId-$ValidationRunAttempt"
        artifactDigest = 'sha256:' + ('2' * 64)
        resultJsonSha256 = 'b' * 64; trxSha256 = 'c' * 64
        countedAsCohortSample = $false
    }

    $hasBootstrap = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-bootstrap' -and $_.policyVersion -ceq 'ci-timing-v5'
    }).Count -gt 0
    $planBatch = @()
    if (!$hasBootstrap) {
        $planBatch += @{
            schemaVersion = 1; recordType = 'timing-bootstrap'; repository = 'geevensingh/org-explorer'
            authority = 'trusted-main-push'; revision = $BootstrapRevision; policyVersion = 'ci-timing-v5'
            mainRevision = $MainRevision; observedAt = '2026-12-01T09:59:00Z'
        }
    }
    $planRec = [ordered]@{
        schemaVersion = 2; recordType = 'timing-plan'; repository = 'geevensingh/org-explorer'
        revision = $Revision; ciRevision = $Revision; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
        cohortId = "$Revision-$ValidationRunId-$ValidationRunAttempt"
        cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
        samples = @(1, 2, 3); mode = 'automatic-baseline'; promotion = 'disabled'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        collect = $true; reason = 'New qualifying observation'
        bootstrapRevision = $BootstrapRevision; mainRevision = $MainRevision; historySnapshot = $history.tip
        observedAt = '2026-12-01T09:59:30Z'
    }
    $planBatch += $planRec
    $priorHistoryTip = $history.tip

    $sampleCount = if ($Extended) { 5 } else { 3 }
    $cohortId = "$Revision-$ValidationRunId-$ValidationRunAttempt"
    $samples = @()
    $baseSampleJobId = [int]($ValidationRunId * 1000) + 10
    $url = "https://github.com/geevensingh/org-explorer/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
    $phasesMs = @{}
    foreach ($p in $NonUiCohortPhases) { $phasesMs[$p] = @{ value = 10.0; outcome = 'Passed' } }
    $cfg = @{
        workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
        processors = 4; image = 'win25'; imageVersion = '20261116'; powershell = '7.6'
        setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    $nonUiSeries = Get-HealthSeriesKey @{ policyVersion = 'non-ui-original-v1'; selector = $PerformanceFilter; configuration = $cfg }

    $templateRich = New-RichCohortSampleFixture (Join-Path $WorkRoot "rich-$ValidationRunId-tmpl-$([guid]::NewGuid().ToString('N').Substring(0, 6))") `
        $Revision 1 ([string]$ValidationRunId) ([string]$ValidationRunAttempt) 'ci-timing-v5'
    $tmplPrefixReportJson = Get-Content (Join-Path $templateRich.prefix 'result.json') -Raw
    $tmplTailReportJson = Get-Content (Join-Path $templateRich.tail 'result.json') -Raw
    $tmplUnionReportJson = Get-Content (Join-Path $templateRich.union 'result.json') -Raw
    $tmplPrefixRun = ($tmplPrefixReportJson | ConvertFrom-Json).runDirectory
    $tmplTailRun = ($tmplTailReportJson | ConvertFrom-Json).runDirectory
    $tmplHandoffJson = Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\handoff\handoff.json") -Raw
    $tmplReceiptJson = Get-Content (Join-Path $templateRich.tail "$tmplTailRun\handoff-received.json") -Raw
    $tmplNoteNormalJson = Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-normal-executable.json") -Raw
    $tmplNoteBgJson = Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-background-export.json") -Raw
    $tmplPrefixProfJson = Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\scale-mutation-save-prefix-ui-sqlite-rich-profile-latency-background-export.json") -Raw
    $tmplTailProfJson = Get-Content (Join-Path $templateRich.tail "$tmplTailRun\scale-mutation-delivery-tail-ui-sqlite-rich-profile-latency-normal-executable.json") -Raw
    $tmplLifecycleJson = Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\scale-mutation-save-prefix-ui-sqlite-rich-export-lifecycle.json") -Raw
    $tmplPrefixPhases = Read-RichCohortPhases @(Get-Content (Join-Path $templateRich.prefix "$tmplPrefixRun\ui-scale.log"))
    $tmplTailPhases = Read-RichCohortPhases @(Get-Content (Join-Path $templateRich.tail "$tmplTailRun\ui-scale.log"))

    for ($n = 1; $n -le $sampleCount; $n++) {
        $nonUiInv = [guid]::NewGuid().ToString('N')
        $prefixInv = [guid]::NewGuid().ToString('N')
        $tailInv = [guid]::NewGuid().ToString('N')
        $unionInv = [guid]::NewGuid().ToString('N')
        $prefixReport = $tmplPrefixReportJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
        $tailReport = $tmplTailReportJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
        $unionReport = $tmplUnionReportJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
        $prefixReport.sample = $n; $prefixReport.runDirectory = "run-$prefixInv"
        $tailReport.sample = $n; $tailReport.runDirectory = "run-$tailInv"
        $unionReport.sample = $n; $unionReport.runDirectory = "run-$unionInv"
        $handoff = $tmplHandoffJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $receipt = $tmplReceiptJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $handoff.sourceRunDirectory = "run-$prefixInv"
        $receipt.sourceRunDirectory = "run-$prefixInv"
        $noteNormal = $tmplNoteNormalJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $noteBg = $tmplNoteBgJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $prefixProf = $tmplPrefixProfJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $tailProf = $tmplTailProfJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        $lifecycle = $tmplLifecycleJson | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        if ($Extended) {
            $noteNormal.localDurability.samplesMs = @(400.0) * 19 + @(1050.0, 1200.0)
            $noteNormal.localDurability.p95Ms = 1050.0
            $noteNormal.localDurability.goalMet = $false
        }
        if ($Inconclusive) {
            $prefixReport.configuration.Remove('display')
        }
        $prefixPhases = $tmplPrefixPhases
        $tailPhases = $tmplTailPhases
        $runnerRep = @{
            schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
            cohortId = $cohortId; sample = $n; invocationId = $nonUiInv; runId = [string]$ValidationRunId; runAttempt = [string]$ValidationRunAttempt
            outcome = 'success'; observedOutcome = 'success'; verificationOutcome = 'success'; diagnosticOnly = $false
            policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
            cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
            executionSeconds = 150.0; ceilingSeconds = 660; observationSeconds = 660
        }
        $off = $baseSampleJobId + ($n * 20)
        $s = [ordered]@{
            number = $n; jobId = $off; runnerId = $off + 50000; invocationId = $nonUiInv
            jobOutcome = 'success'; runnerOutcome = 'success'; runnerFailure = $null; validation = 'success'
            configuration = $cfg; seriesKey = $nonUiSeries; runnerReport = $runnerRep
            tests = @{ total = 1; executed = 1; passed = 1; failed = 0; notExecuted = 0; summary = 'Completed'; requiredNames = @($PerformanceTests) }
            measurements = [ordered]@{
                executionSeconds = 150.0; headroomSeconds = 510.0; phasesMs = $phasesMs
                profile = @{ samplesMs = @(400.0) * 21; p95Ms = 400.0; budgetMs = 1000; percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' }
                steps = @(@{ name = 'restore'; seconds = 10.0; exitCode = 0 }, @{ name = 'test'; seconds = 140.0; exitCode = 0 })
                startedAt = '2026-12-01T10:00:00Z'; completedAt = '2026-12-01T10:02:30Z'
            }
            diagnostics = @()
            evidence = @{ state = 'available'; artifactId = $off + 1; digest = 'sha256:' + ('3' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
            rich = [ordered]@{
                validation = 'success'; seriesKey = $null; handoff = $handoff; receipt = $receipt
                prefix = [ordered]@{
                    jobId = $off + 2; jobName = "Rich cohort prefix ($n)"; runnerId = $off + 50002
                    invocationId = $prefixReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $prefixReport; phasesMs = $prefixPhases
                    notes = @{ 'normal-executable' = $noteNormal; 'background-export' = $noteBg }
                    profile = $prefixProf; lifecycle = $lifecycle
                    evidence = @{ state = 'available'; artifactId = $off + 3; digest = 'sha256:' + ('4' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
                tail = [ordered]@{
                    jobId = $off + 4; jobName = "Rich cohort tail ($n)"; runnerId = $off + 50004
                    invocationId = $tailReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $tailReport; phasesMs = $tailPhases; notes = @{}; profile = $tailProf; lifecycle = $null
                    evidence = @{ state = 'available'; artifactId = $off + 5; digest = 'sha256:' + ('5' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
                union = [ordered]@{
                    jobId = $off + 6; jobName = "Rich cohort union ($n)"; runnerId = $off + 50006
                    invocationId = $unionReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $unionReport; phasesMs = @{}; notes = @{}; profile = $null; lifecycle = $null
                    evidence = @{ state = 'available'; artifactId = $off + 7; digest = 'sha256:' + ('6' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
            }
        }
        if ($Inconclusive) {
            $s.rich.seriesKey = $null
        } else {
            $s.rich.seriesKey = Get-RichCohortSeriesKey $s 'ci-timing-v5'
        }
        $samples += $s
    }

    function Build-CohortRec([object[]]$SampleSlice) {
        $metrics = Get-NonUiCohortMetrics $SampleSlice
        $rec = [ordered]@{
            schemaVersion = 2; recordType = 'performance-cohort'; repository = 'geevensingh/org-explorer'
            revision = $Revision; cohortId = $cohortId
            cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
            ciRevision = $Revision; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            controllerRevision = $ControllerHeadSha; observedAt = '2026-12-01T10:20:00Z'
            jobOutcomes = @(); collectionStatus = 'in_progress'; collectionOutcome = 'unavailable'
            authority = 'trusted-main-push'; mode = 'automatic-baseline'; promotion = 'eligible-after-comparison'
            richScaleAcceptance = 'complete'; policyVersion = 'ci-timing-v5'; effectivePolicyVersion = 'ci-timing-v5'
            sourcePolicyVersion = 'ci-timing-v5'; sourcePolicyRevision = $Revision; sourcePolicyCompatible = $true
            mainRevision = $MainRevision; bootstrapRevision = $BootstrapRevision; testPolicy = $null
            samples = @($SampleSlice)
            reliability = [ordered]@{ attempts = $SampleSlice.Count; success = $SampleSlice.Count; failure = 0; incomplete = 0; cancelled = 0; skipped = 0 }
            validation = 'success'; timingHealth = 'unbaselined'; eligibility = 'eligible'
            metrics = $metrics; extraSamples = @(); requestedSamples = $SampleSlice.Count; unexpectedExecutions = $false
            reference = $null; historySnapshot = $priorHistoryTip; historyDiagnostics = @()
        }
        Set-TimingPolicyEvaluation $rec $null $priorHistoryTip -PolicyVersion 'ci-timing-v5'
        $rec.timingHealth = $rec.timingEvaluation.health
        $rec.eligibility = $rec.timingEvaluation.eligibility
        $rec.extraSamples = @($rec.timingEvaluation.additionalSamples)
        $rec.promotion = if ($rec.eligibility -ceq 'eligible') { 'eligible-after-comparison' } else { 'retained' }
        return $rec
    }

    $decisionCohort = Build-CohortRec -SampleSlice @($samples[0..2])
    $decisionRec = @{
        schemaVersion = 1; recordType = 'timing-decision'; repository = 'geevensingh/org-explorer'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        revision = $Revision; cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
        cohort = $decisionCohort
    }

    $finalCohort = Build-CohortRec -SampleSlice $samples
    $queueEnqueue = $null
    $queueClaim = $null
    $queueRecords = @()
    if ($QueuedMainDispatch) {
        $entryId = "$Revision-$CiRunId-$CiConsumingAttempt"
        $enqueuePath = "validation-queue/enqueues/main-push/$entryId.json"
        $queueEnqueue = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-enqueue'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            entryKind = 'main-push'; entryId = $entryId; revision = $Revision; sourceBranch = 'main'
            triggerEvent = 'workflow_run'; triggerRunId = [string]$EnqueueRunId; triggerRunAttempt = [string]$EnqueueRunAttempt
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            controllerRevision = $ControllerHeadSha; mainRevision = $MainRevision
            enqueuedAt = '2026-12-01T09:58:00Z'; capacityLimit = 32; backlogDepthAtEnqueue = 1
        }
        $queueClaim = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-claim'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            claimSeq = $ClaimSeq; entryKind = 'main-push'; entryId = $entryId; enqueuePath = $enqueuePath
            revision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
            validationEvent = 'workflow_dispatch'; controllerRevision = $ControllerHeadSha
            claimedAt = '2026-12-01T09:59:10Z'; staleAfterAt = '2026-12-01T13:59:10Z'
        }
        $queueRelease = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-release'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            claimSeq = $ClaimSeq; entryKind = 'main-push'; entryId = $entryId
            revision = $Revision; validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
            disposition = 'qualified'; reason = 'Queued main-push candidate qualified via queue-drain.'
            releasedByRunId = [string]$ValidationRunId; releasedByRunAttempt = [string]$ValidationRunAttempt
            controllerRevision = $ControllerHeadSha; releasedAt = '2026-12-01T10:25:00Z'
        }
        $queueRecords = @($queueEnqueue, $queueClaim, $queueRelease)
    }
    $cohortCommit = Publish-HealthRecords $history ($planBatch + $queueRecords + @($decisionRec, $finalCohort))

    $collection = @{
        id = $ValidationRunId; run_attempt = $ValidationRunAttempt; head_sha = $ControllerHeadSha
        head_branch = 'main'; event = $(if ($QueuedMainDispatch) { 'workflow_dispatch' } else { 'workflow_run' })
        path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $qualNewArgs = @{
        LowerTierCi = $lowerTierCi; HigherTierGraph = $higherTierGraph
        CohortRecord = $finalCohort; CohortDecisionRecord = $decisionRec; CohortCommit = $cohortCommit
        Collection = $collection; ControllerRevision = $ControllerHeadSha; Authority = 'trusted-main-push'
        MainRevision = $MainRevision; BootstrapRevision = $BootstrapRevision; HistorySnapshot = $cohortCommit
    }
    if ($QueuedMainDispatch) {
        $qualNewArgs.QueueClaim = $queueClaim
        $qualNewArgs.QueueEnqueue = $queueEnqueue
    }
    $qualRecord = New-MainQualificationRecord @qualNewArgs
    $qualCommit = $null
    if (!$OmitQualification) {
        $qualCommit = Publish-HealthRecord $history $qualRecord
    }

    $ciRun = @{
        id = $CiRunId; run_attempt = $CiConsumingAttempt; head_sha = $Revision; event = 'push'; head_branch = 'main'
        path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $mvJobs = @(
        @{ id = [int]($ValidationRunId * 1000) + 901; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = $graphJobId; runner_id = $graphRunnerId; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = [int]($ValidationRunId * 1000) + 902; name = 'decision'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = [int]($ValidationRunId * 1000) + 903; name = 'Main validation qualification'; status = 'completed'; conclusion = 'success'; steps = @() }
    )
    foreach ($s in $finalCohort.samples) {
        $mvJobs += @(
            @{ id = $s.jobId; runner_id = $s.runnerId; name = "rich-sample-$($s.number) / Non-UI cohort sample ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.prefix.jobId; runner_id = $s.rich.prefix.runnerId; name = "rich-sample-$($s.number) / Rich cohort prefix ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.tail.jobId; runner_id = $s.rich.tail.runnerId; name = "rich-sample-$($s.number) / Rich cohort tail ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.union.jobId; runner_id = $s.rich.union.runnerId; name = "rich-sample-$($s.number) / Rich cohort union ($($s.number))"; status = 'completed'; conclusion = 'success' }
        )
    }

    Remove-Item -LiteralPath $histDir -Recurse -Force -ErrorAction SilentlyContinue
    return @{
        revision = $Revision
        ciRunId = $CiRunId
        ciConsumingAttempt = $CiConsumingAttempt
        validationRunId = $ValidationRunId
        validationRunAttempt = $ValidationRunAttempt
        ciLatest = $ciRun.Clone()
        ciExact = $ciRun.Clone()
        ciJobs = $ciJobs
        mvLatest = $collection.Clone()
        mvExact = $collection.Clone()
        mvJobs = $mvJobs
        lowerTierCi = $lowerTierCi
        higherTierGraph = $higherTierGraph
        cohortRecord = $finalCohort
        decisionRecord = $decisionRec
        cohortCommit = $cohortCommit
        qualificationRecord = $qualRecord
        qualificationCommit = $qualCommit
        qualificationPath = Get-MainQualificationPath $qualRecord
    }
}
