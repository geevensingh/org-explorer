param([string]$TimingFixtureMetadata)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"
. "$PSScriptRoot\..\eng\PerformanceSuite.ps1"
. "$PSScriptRoot\..\eng\TimingPolicy.ps1"
. "$PSScriptRoot\UiScaleUnionFixture.ps1"
. "$PSScriptRoot\ReleaseQualificationFixture.ps1"
$checks = 0
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    if (!$rejected) { throw "Release accepted $Reason." }
    $script:checks++
}
$root = Join-Path $PSScriptRoot ("..\.ci-results\rg-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$candidate = 'a' * 40
$month = [DateTimeOffset]::UtcNow.AddMonths(-1)
$started = [DateTimeOffset]::new($month.Year, $month.Month, 23, 17, 0, 0, [TimeSpan]::Zero)
$runName = 'run-' + ('b' * 32)
$uiScaleBase = Join-Path $root 'ui-scale-base'
function Write-FixtureReport([string]$Suite, [string]$Outcome = 'success', [string]$Revision = $candidate, [DateTimeOffset]$Start = $started.AddSeconds(1)) {
    $directory = Join-Path $root $Suite
    if ($Suite -eq 'ui-scale') {
        $isDefaultIdentity = ($Revision -ceq $candidate -and $Start -eq $started.AddSeconds(1))
        if ($isDefaultIdentity -and (Test-Path -LiteralPath $uiScaleBase)) {
            if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force }
            Copy-Item -LiteralPath $uiScaleBase -Destination $directory -Recurse
        } else {
            $fixture = New-UiScaleUnionFixture (Join-Path $root 'split-source') $Revision -StartedAt $Start
            & "$PSScriptRoot\..\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $fixture.prefix -TailDirectory $fixture.tail `
                -ExpectedRevision $Revision -RunId '123' -RunAttempt '2' -ResultsDirectory $directory -ExpectedPolicyVersion rich-scale-original-v1 -ExpectedTypingVersion rich-note-original-v1
            if ($isDefaultIdentity -and $Outcome -ceq 'success') {
                Copy-Item -LiteralPath $directory -Destination $uiScaleBase -Recurse
            }
        }
        if ($Outcome -cne 'success') {
            $report = Get-Content (Join-Path $directory 'result.json') -Raw | ConvertFrom-Json
            $report.outcome = $Outcome
            $report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $directory 'result.json')
            $report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $directory "$($report.runDirectory)\result.json")
        }
        return
    }
    $report = @{
        suite = $Suite; outcome = $Outcome; revision = $Revision; expectedRevision = $Revision
        trackedChanges = $false; untrackedChanges = $false; startedAt = $Start.ToString('O'); completedAt = $Start.AddSeconds(1).ToString('O')
        executionSeconds = 1; ceilingSeconds = 660; runDirectory = $runName
        runId = '123'; runAttempt = '2'
        filter = $PerformanceFilter; requiredTests = $PerformanceTests
    }
    New-Item (Join-Path $directory $runName) -ItemType Directory -Force | Out-Null
    $report | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $directory 'result.json')
    $report | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $directory "$runName\result.json")
}
function Verify { Assert-ReleaseVerification -PerformanceDirectory "$root\non-ui-performance" -UiScaleDirectory "$root\ui-scale" -Candidate $candidate -StartedAt $started -ExpectedPolicyVersion rich-scale-original-v1 }
if ($TimingFixtureMetadata) {
    $cleanupMetadata = Get-Content -LiteralPath $TimingFixtureMetadata -Raw | ConvertFrom-Json -AsHashtable -Depth 40
    if ($cleanupMetadata.policyVersion -ceq 'ci-timing-v4') {
        . "$PSScriptRoot\CleanupEvidenceFixture.ps1"
        function gh {
            if ($args[0] -cne 'api') { throw 'Unexpected fixture GitHub command.' }
            $global:LASTEXITCODE = 0
            Invoke-CleanupFixtureApi $args[1] $cleanupMetadata.sourceRemote $cleanupMetadata.cleanupContexts |
                ConvertTo-Json -Depth 40
        }
        function Start-Process {
            param([string]$FilePath, [object[]]$ArgumentList, [switch]$PassThru, [switch]$NoNewWindow,
                [string]$RedirectStandardOutput, [string]$RedirectStandardError)
            Start-CleanupFixtureProcess $FilePath $ArgumentList $cleanupMetadata.cleanupRoots -PassThru:$PassThru `
                -NoNewWindow:$NoNewWindow -RedirectStandardOutput $RedirectStandardOutput -RedirectStandardError $RedirectStandardError
        }
    }
}
try {
    Rejects { Verify } 'missing current-run artifacts'
    Write-FixtureReport non-ui-performance
    Write-FixtureReport ui-scale
    $trx = @"
<TestRun><Results><UnitTestResult testName="$($PerformanceTests[0])" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>
"@
    $trx | Set-Content "$root\non-ui-performance\$runName\results.trx"
    Verify
    $culture = [Threading.Thread]::CurrentThread.CurrentCulture
    try {
        [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('en-GB')
        Verify
    } finally { [Threading.Thread]::CurrentThread.CurrentCulture = $culture }
    foreach ($suite in @('non-ui-performance', 'ui-scale')) {
        foreach ($outcome in @('failure', 'running', 'skipped', 'cancelled', 'timed_out', '')) {
            Write-FixtureReport $suite $outcome
            Rejects { Verify } "$suite $outcome"
        }
        Write-FixtureReport $suite -Revision ('c' * 40)
        Rejects { Verify } "$suite wrong candidate"
        Write-FixtureReport $suite -Start $started.AddDays(-1)
        Rejects { Verify } "$suite past nightly success"
        Write-FixtureReport $suite
    }
    $trx.Replace('outcome="Passed"', 'outcome="NotExecuted"') | Set-Content "$root\non-ui-performance\$runName\results.trx"
    Rejects { Verify } 'unexecuted named performance workload'
    $trx | Set-Content "$root\non-ui-performance\$runName\results.trx"
    $unionReport = Get-Content "$root\ui-scale\result.json" -Raw | ConvertFrom-Json
    $workerReport = Get-Content "$root\ui-scale\$($unionReport.runDirectory)\tail\result.json" -Raw | ConvertFrom-Json
    $scenarioPath = "$root\ui-scale\$($unionReport.runDirectory)\tail\$($workerReport.runDirectory)\scenarios.json"
    $scenarios = Get-Content $scenarioPath -Raw | ConvertFrom-Json
    $scenarios.scenarios[1].status = 'NotRun'
    $scenarios | ConvertTo-Json -Depth 6 | Set-Content $scenarioPath
    Rejects { Verify } 'missing named WPF scale scenario'
    $active = New-UiScaleUnionFixture (Join-Path $root 'active') $candidate -StartedAt $started.AddSeconds(1) -TimingPolicyVersion ci-timing-v2
    $report = Get-Content (Join-Path $active.prefix 'result.json') -Raw | ConvertFrom-Json
    $report.executionSeconds = 661
    $report.completedAt = ([DateTimeOffset]$report.startedAt).AddSeconds(661).ToString('O')
    $report | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $active.prefix 'result.json')
    $report | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $active.prefix "$($active.runName)\result.json")
    foreach ($phase in @('normal-executable', 'background-export')) {
        $path = Join-Path $active.prefix "$($active.runName)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json"
        $note = Get-Content $path -Raw | ConvertFrom-Json
        $note.localDurability.samplesMs = @(400) * 19 + @(1030.138, 1600)
        $note.localDurability.p95Ms = 1030.138; $note.localDurability.goalMet = $false
        $note | ConvertTo-Json -Depth 12 | Set-Content $path
    }
    $activeUnion = Join-Path $root 'active-union'
    $timingRemote = Join-Path $root 'timing-history.git'
    git init --bare --quiet $timingRemote
    & "$PSScriptRoot\..\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $active.prefix -TailDirectory $active.tail `
        -ExpectedRevision $candidate -RunId 123 -RunAttempt 2 -ExpectedPolicyVersion ci-timing-v2 -ResultsDirectory $activeUnion -ExpectedTypingVersion rich-note-original-v1
    Assert-ReleaseVerification -PerformanceDirectory "$root\non-ui-performance" -UiScaleDirectory $activeUnion `
        -Candidate $candidate -StartedAt $started -ExpectedPolicyVersion ci-timing-v2 -TimingHistoryRemote $timingRemote -AllowLocalFixture
    $timing = @(Get-Content (Join-Path $activeUnion 'timing-evaluation.json') -Raw | ConvertFrom-Json)
    if ($timing.Count -ne 2 -or $timing[0].timingEvaluation.health -cne 'yellow' -or
        $timing[0].timingEvaluation.blocking -or $timing[0].timingEvaluation.version -cne 'ci-timing-v2' -or
        $timing[0].measurements.executionSeconds -ne 661) {
        throw 'Fresh661s release failed v2 or a known1030ms goal warning became blocking without a reference.'
    }
    $checks++
    Rejects {
        Assert-ReleaseVerification -PerformanceDirectory "$root\non-ui-performance" -UiScaleDirectory $activeUnion `
            -Candidate $candidate -StartedAt $started -ExpectedPolicyVersion rich-scale-original-v1
    } 'v2 artifacts claiming acceptance under an old source policy'
    if ($TimingFixtureMetadata) {
        $metadata = Get-Content -LiteralPath $TimingFixtureMetadata -Raw | ConvertFrom-Json
        if ($metadata.schemaVersion -ne 1 -or $metadata.hostedMeasurement -or
            $metadata.kind -cne 'isolated-non-production-public-contract-fixture') {
            throw 'Release timing tests require explicitly isolated public publisher fixtures.'
        }
        $beforeRemote = Join-Path $root 'before-collection.git'
        git init --bare --quiet $beforeRemote
        git "--git-dir=$beforeRemote" fetch --quiet $metadata.runningHistoryRemote 'refs/heads/main:refs/heads/main'
        $effective = Get-SourceTimingPolicyVersion $metadata.sourceB -GitDirectory $beforeRemote
        $originalBefore = $null
        foreach ($state in @(
            @{ name = 'before'; remote = $beforeRemote; blocked = $false; reference = $false },
            @{ name = 'during'; remote = $metadata.runningHistoryRemote; blocked = $false; reference = $true },
            @{ name = 'after'; remote = $metadata.rejectedHistoryRemote; blocked = $true; reference = $true }
        )) {
            $case = Join-Path $root "collection-$($state.name)"
            New-Item -ItemType Directory -Path $case | Out-Null
            $sample = $metadata.sampleDirectories[0]
            Copy-Item (Join-Path $sample 'non-ui') (Join-Path $case 'performance') -Recurse
            Copy-Item (Join-Path $sample 'active-union') (Join-Path $case 'ui-scale') -Recurse
            $raw = Get-Content (Join-Path $case 'performance\result.json') -Raw | ConvertFrom-Json
            # This synthetic collector fixture also needs the real release runner's identical owned report.
            Copy-Item (Join-Path $case 'performance\result.json') (Join-Path $case "performance\$($raw.runDirectory)\result.json")
            $failure = $null
            try {
                Assert-ReleaseVerification -PerformanceDirectory (Join-Path $case 'performance') -UiScaleDirectory (Join-Path $case 'ui-scale') `
                    -Candidate $metadata.sourceB -StartedAt ([DateTimeOffset]$raw.startedAt).AddSeconds(-1) `
                    -ExpectedPolicyVersion $effective -TimingHistoryRemote $state.remote -AllowLocalFixture
            } catch { $failure = $_ }
            $comparisonPath = Join-Path $case 'ui-scale\timing-comparison.json'
            if (!(Test-Path -LiteralPath $comparisonPath)) { throw "Fresh fixture rejection before comparison: $failure" }
            $comparison = Get-Content $comparisonPath -Raw | ConvertFrom-Json
            if (($null -ne $failure) -ne $state.blocked -or $comparison.timingEvaluation.blocking -ne $state.blocked -or
                ($null -ne $comparison.timingEvaluation.metrics.'prefix-executionSeconds'.reference) -ne $state.reference -or
                $comparison.samples.Count -ne 1 -or $comparison.samples[0].rich.seriesKey -cne $metadata.seriesKey -or
                $comparison.validation -cne 'success') {
                throw "Release timing failed $($state.name) collection: $failure"
            }
            if ($state.name -ceq 'before') { $originalBefore = Get-Content $comparisonPath -Raw }
            $checks++
        }
        if ((Get-Content (Join-Path $root 'collection-before\ui-scale\timing-comparison.json') -Raw) -cne $originalBefore) {
            throw 'A later collection finding rewrote an earlier completed release gate.'
        }
    }

    # --- Authoritative upstream Main validation qualification gate (Product Release) ---
    $upRoot = Join-Path $root 'up'
    $upSource = Join-Path $upRoot 's'
    $upRemote = Join-Path $upRoot 'a.git'
    New-Item -ItemType Directory -Path $upSource -Force | Out-Null
    & git init --bare --quiet -b main $upRemote
    & git clone --quiet -b main $upRemote $upSource 2>$null
    if ($LASTEXITCODE -ne 0) {
        & git -C $upSource init --quiet -b main
        & git -C $upSource remote add origin $upRemote
    }
    Write-TwoTierSourcePolicies $upSource
    'initial product A' | Set-Content (Join-Path $upSource 'product-a.txt')
    & git -C $upSource add --all
    & git -C $upSource -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Candidate A'
    $revA = (& git -C $upSource rev-parse HEAD).Trim()
    'newer pending B' | Set-Content (Join-Path $upSource 'product-b.txt')
    & git -C $upSource add --all
    & git -C $upSource -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Candidate B'
    $revB = (& git -C $upSource rev-parse HEAD).Trim()
    'extended candidate C' | Set-Content (Join-Path $upSource 'product-c.txt')
    & git -C $upSource add --all
    & git -C $upSource -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Candidate C'
    $revC = (& git -C $upSource rev-parse HEAD).Trim()
    & git -C $upSource push --quiet origin main
    if ($LASTEXITCODE -ne 0) { throw 'Upstream fixture push failed.' }

    # 1. Valid authoritative qualification for earlier commit A (retry-composed ci-two-tier-v2) while controller head_sha is newer commit B!
    $qualA = Add-ReleaseQualificationToHistory -WorkRoot $upRoot -HistoryRemote $upRemote -Revision $revA `
        -BootstrapRevision $revA -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 420 -CiConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1) `
        -ValidationRunId 900 -ValidationRunAttempt 1

    # 2. Valid 5-sample policy-extended yellow (nonblocking) qualification for candidate C (isolated remote)!
    $upRemoteC = Join-Path $upRoot 'c.git'
    & git init --bare --quiet -b main $upRemoteC
    $qualC = Add-ReleaseQualificationToHistory -WorkRoot $upRoot -HistoryRemote $upRemoteC -Revision $revC `
        -BootstrapRevision $revA -MainRevision $revC -ControllerHeadSha $revC `
        -CiRunId 421 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 901 -ValidationRunAttempt 1 -Extended

    # 3. Workflow-green-only Main validation run (902/1) for B with NO durable qualification record on ci-health-data!
    $greenOnlyB = @{
        revision = $revB; ciRunId = 422; ciConsumingAttempt = 1; validationRunId = 902; validationRunAttempt = 1
        ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone(); ciJobs = $qualA.ciJobs
        mvLatest = @{
            id = 902; run_attempt = 1; head_sha = $revC; head_branch = 'main'; event = 'workflow_run'
            path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        mvExact = @{
            id = 902; run_attempt = 1; head_sha = $revC; head_branch = 'main'; event = 'workflow_run'
            path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        mvJobs = $qualA.mvJobs
        qualificationRecord = $qualA.qualificationRecord
    }

    # 4. Valid 3-sample nonblocking inconclusive comparison qualification for candidate B (isolated remote, run 903/1)!
    $upRemoteInconclusive = Join-Path $upRoot 'i.git'
    & git init --bare --quiet -b main $upRemoteInconclusive
    $qualInconclusiveB = Add-ReleaseQualificationToHistory -WorkRoot $upRoot -HistoryRemote $upRemoteInconclusive -Revision $revB `
        -BootstrapRevision $revA -MainRevision $revC -ControllerHeadSha $revC `
        -CiRunId 423 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 903 -ValidationRunAttempt 1 -Inconclusive

    $upTreeCache = @{}
    $upBlobCache = @{}
    foreach ($upRev in @($revA, $revB, $revC)) {
        $entries = @(& git -C $upSource ls-tree -r $upRev -- eng)
        $treeRows = @()
        foreach ($line in $entries) {
            if ($line -cmatch '^[0-9]+ blob (?<sha>[0-9a-f]{40})\t(?<path>.+)$') {
                $treeRows += @{ path = $Matches.path; type = 'blob'; sha = $Matches.sha }
                if (!$upBlobCache.ContainsKey($Matches.sha)) {
                    $bText = (& git -C $upSource cat-file blob $Matches.sha) -join "`n"
                    $upBlobCache[$Matches.sha] = @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($bText)) }
                }
            }
        }
        $upTreeCache[$upRev] = @{ truncated = $false; tree = $treeRows }
    }

    function New-UpstreamReadApi($State) {
        $tCache = $upTreeCache
        $bCache = $upBlobCache
        return {
            param($Endpoint, $Paginate)
            if ($Endpoint -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') { return $tCache[$Matches.rev] }
            if ($Endpoint -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') { return $bCache[$Matches.sha] }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.ciRunId)") { return $State.ciLatest }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.ciRunId)/attempts/$($State.ciConsumingAttempt)") { return $State.ciExact }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.ciRunId)/attempts/$($State.ciConsumingAttempt)/jobs?per_page=100") {
                return @(@{ total_count = $State.ciJobs.Count; jobs = $State.ciJobs })
            }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.validationRunId)") { return $State.mvLatest }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.validationRunId)/attempts/$($State.validationRunAttempt)") { return $State.mvExact }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($State.validationRunId)/attempts/$($State.validationRunAttempt)/jobs?per_page=100") {
                return @(@{ total_count = $State.mvJobs.Count; jobs = $State.mvJobs })
            }
            throw "Unexpected upstream gate API call: $Endpoint"
        }.GetNewClosure()
    }

    # Auto-resolve candidate A from run 900/1 via real bare ci-health-data remote even though controller head_sha is newer commit B!
    $resolvedA = Assert-ReleaseUpstreamQualification -ValidationRunId 900 -ValidationRunAttempt 1 `
        -SourceDirectory $upSource -HistoryRemote $upRemote -AllowLocalFixture -ReadApi (New-UpstreamReadApi $qualA)
    if ($resolvedA.candidate -cne $revA -or $resolvedA.ciRunId -ne 420 -or $resolvedA.ciRunAttempt -ne 2 -or
        $resolvedA.validationRunId -ne 900 -or $resolvedA.validationRunAttempt -ne 1 -or
        !$resolvedA.qualification.lowerTierCi.hasReusedWorkers -or
        $resolvedA.qualification.higherTierGraph.countedAsCohortSample -or
        $resolvedA.cohortSampleCount -ne 3 -or $resolvedA.cohortExtended -or
        $resolvedA.qualificationPayloadSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $resolvedA.qualificationCommit -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Upstream qualification gate lost retry-composed CI or durable provenance on valid candidate A.'
    }
    $checks++

    $openedUpHistory = $qualA.history

    # Explicit -Candidate matching durable qualification succeeds.
    $explicitA = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
        -History $openedUpHistory -SourceDirectory $upSource -ReadApi (New-UpstreamReadApi $qualA)
    if ($explicitA.qualificationPayloadSha256 -cne $resolvedA.qualificationPayloadSha256) {
        throw 'Explicit candidate verification disagreed with auto-resolved qualification.'
    }
    $checks++

    # Extended 5-sample nonblocking yellow qualification succeeds visibly.
    $resolvedC = Assert-ReleaseUpstreamQualification -Candidate $revC -ValidationRunId 901 -ValidationRunAttempt 1 `
        -History $qualC.history -SourceDirectory $upSource -ReadApi (New-UpstreamReadApi $qualC)
    if ($resolvedC.cohortSampleCount -ne 5 -or !$resolvedC.cohortExtended -or
        $resolvedC.cohortTimingHealth -cne 'yellow' -or $resolvedC.cohortComparisonState -cne 'compared-yellow') {
        throw 'Extended 5-sample nonblocking yellow qualification lost sample count or honest comparison state.'
    }
    $checks++

    # Nonblocking inconclusive 3-sample qualification succeeds visibly without claiming reference eligibility.
    $resolvedInconclusiveB = Assert-ReleaseUpstreamQualification -Candidate $revB -ValidationRunId 903 -ValidationRunAttempt 1 `
        -History $qualInconclusiveB.history -SourceDirectory $upSource -ReadApi (New-UpstreamReadApi $qualInconclusiveB)
    if ($resolvedInconclusiveB.cohortSampleCount -ne 3 -or $resolvedInconclusiveB.cohortExtended -or
        $resolvedInconclusiveB.cohortTimingHealth -cne 'inconclusive' -or $resolvedInconclusiveB.cohortComparisonState -cne 'inconclusive' -or
        $resolvedInconclusiveB.qualification.referenceEligible) {
        throw 'Nonblocking inconclusive qualification lost honest comparison state or falsely claimed reference eligibility.'
    }
    $checks++

    # 5. Valid queued main-push candidate completed via queue-drain (workflow_dispatch on main backed by durable trusted-main-push claim + workflow_run enqueue)!
    $upRemoteQueued = Join-Path $upRoot 'q.git'
    & git init --bare --quiet -b main $upRemoteQueued
    $qualQueuedB = Add-ReleaseQualificationToHistory -WorkRoot $upRoot -HistoryRemote $upRemoteQueued -Revision $revB `
        -BootstrapRevision $revA -MainRevision $revC -ControllerHeadSha $revC `
        -CiRunId 424 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 904 -ValidationRunAttempt 1 -QueuedMainDispatch -ClaimSeq 1 -EnqueueRunId 884 -EnqueueRunAttempt 1
    $resolvedQueuedB = Assert-ReleaseUpstreamQualification -Candidate $revB -ValidationRunId 904 -ValidationRunAttempt 1 `
        -History $qualQueuedB.history -SourceDirectory $upSource -ReadApi (New-UpstreamReadApi $qualQueuedB)
    if ($resolvedQueuedB.candidate -cne $revB -or $resolvedQueuedB.ciRunId -ne 424 -or
        $resolvedQueuedB.validationRunId -ne 904 -or $resolvedQueuedB.validationRunAttempt -ne 1 -or
        $resolvedQueuedB.qualification.higherTierValidation.event -cne 'workflow_dispatch' -or
        $resolvedQueuedB.qualification.queue.entryKind -cne 'main-push' -or
        $resolvedQueuedB.qualification.queue.enqueueTriggerEvent -cne 'workflow_run') {
        throw 'Queued main-push queue-drain qualification failed Assert-ReleaseUpstreamQualification or lost queue provenance.'
    }
    $checks++

    # 5b. Authenticated scheduled-recovery main-push enqueue (enqueueTriggerEvent='schedule') drained via workflow_dispatch
    #     passes Assert-ReleaseUpstreamQualification while preserving durable claim and exact lower-tier CI checks!
    $upRemoteSchedQueued = Join-Path $upRoot 'qs.git'
    & git init --bare --quiet -b main $upRemoteSchedQueued
    $qualSchedQueuedB = Add-ReleaseQualificationToHistory -WorkRoot $upRoot -HistoryRemote $upRemoteSchedQueued -Revision $revB `
        -BootstrapRevision $revA -MainRevision $revC -ControllerHeadSha $revC `
        -CiRunId 427 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 907 -ValidationRunAttempt 1 -QueuedMainDispatch -EnqueueTriggerEvent schedule `
        -ClaimSeq 1 -EnqueueRunId 887 -EnqueueRunAttempt 1
    $resolvedSchedQueuedB = Assert-ReleaseUpstreamQualification -Candidate $revB -ValidationRunId 907 -ValidationRunAttempt 1 `
        -History $qualSchedQueuedB.history -SourceDirectory $upSource -ReadApi (New-UpstreamReadApi $qualSchedQueuedB)
    if ($resolvedSchedQueuedB.candidate -cne $revB -or $resolvedSchedQueuedB.ciRunId -ne 427 -or
        $resolvedSchedQueuedB.validationRunId -ne 907 -or $resolvedSchedQueuedB.validationRunAttempt -ne 1 -or
        $resolvedSchedQueuedB.qualification.higherTierValidation.event -cne 'workflow_dispatch' -or
        $resolvedSchedQueuedB.qualification.queue.entryKind -cne 'main-push' -or
        $resolvedSchedQueuedB.qualification.queue.enqueueTriggerEvent -cne 'schedule') {
        throw 'Scheduled-recovery queued main-push qualification failed Assert-ReleaseUpstreamQualification or lost schedule enqueue provenance.'
    }
    $checks++

    # Select-PendingQualifiedMainCandidate returns ALL ordered qualified candidates newest-first alongside selected!
    $multiHistory = @{
        directory = $openedUpHistory.directory; tip = $openedUpHistory.tip
        records = @($qualA.qualificationRecord, $qualQueuedB.qualificationRecord, $qualC.qualificationRecord)
    }
    $pendingAll = Select-PendingQualifiedMainCandidate -Root $upSource -History $multiHistory -MainRevision $revC
    if ($null -eq $pendingAll -or !$pendingAll.Contains('candidates') -or !$pendingAll.Contains('selected') -or
        @($pendingAll.candidates).Count -ne 3 -or
        ($pendingAll.candidates[0].candidate -cne $revC) -or ($pendingAll.candidates[1].candidate -cne $revB) -or ($pendingAll.candidates[2].candidate -cne $revA) -or
        $pendingAll.selected.candidate -cne $revC -or $pendingAll.candidate -cne $revC) {
        throw 'Select-PendingQualifiedMainCandidate did not return all ordered candidates newest-first alongside selected.'
    }
    $pendingAheadOfA = Select-PendingQualifiedMainCandidate -Root $upSource -History $multiHistory -MainRevision $revC `
        -LastRelease @{ sourceSha = $revA; tag = 'v0.1.0' }
    if ($null -eq $pendingAheadOfA -or @($pendingAheadOfA.candidates).Count -ne 2 -or
        $pendingAheadOfA.candidates[0].candidate -cne $revC -or $pendingAheadOfA.candidates[1].candidate -cne $revB) {
        throw 'Select-PendingQualifiedMainCandidate failed to filter strictly ahead of last published product release.'
    }
    $checks++

    # Live non-passing source CI or Main validation errors are distinguished from policy/auth/tamper errors for sweep fallback!
    $liveFailMut = @{
        ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
        validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
        ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone(); ciJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
        mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone(); mvJobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
    }
    $liveFailMut.mvLatest.run_attempt = 2; $liveFailMut.mvLatest.conclusion = 'failure'
    $liveFailTagged = $false
    try {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -History $openedUpHistory -ReadApi (New-UpstreamReadApi $liveFailMut)
    } catch { $liveFailTagged = ($null -ne $_.Exception.Data -and $_.Exception.Data['ReleaseLiveSourceNonPassing'] -eq $true) }
    if (!$liveFailTagged) { throw 'Live non-passing Main validation failure was not tagged for sweep fallback.' }

    $ciLiveFailMut = @{
        ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
        validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
        ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone(); ciJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
        mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone(); mvJobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
    }
    $ciLiveFailMut.ciLatest.run_attempt = 3; $ciLiveFailMut.ciLatest.conclusion = 'cancelled'
    $ciLiveFailTagged = $false
    try {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -History $openedUpHistory -ReadApi (New-UpstreamReadApi $ciLiveFailMut)
    } catch { $ciLiveFailTagged = ($null -ne $_.Exception.Data -and $_.Exception.Data['ReleaseLiveSourceNonPassing'] -eq $true) }
    if (!$ciLiveFailTagged) { throw 'Live non-passing lower-tier CI failure was not tagged for sweep fallback.' }

    $forkMut = @{
        ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
        validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
        ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone(); ciJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
        mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone(); mvJobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
    }
    $forkMut.mvLatest.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }
    $forkMut.mvExact.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }
    $forkTagged = $true
    try {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -History $openedUpHistory -ReadApi (New-UpstreamReadApi $forkMut)
    } catch { $forkTagged = ($null -ne $_.Exception.Data -and $_.Exception.Data['ReleaseLiveSourceNonPassing'] -eq $true) }
    if ($forkTagged) { throw 'Policy/auth fork failure must NEVER be tagged as skippable live-source non-passing.' }
    $checks++

    # Fail closed: workflow_dispatch without matching durable main-push queue claim (or with tampered non-main branch / legacy workflow paths)!
    foreach ($legacyPath in @('.github/workflows/non-ui-cohorts.yml', '.github/workflows/scale-verification.yml')) {
        $legacyMut = @{
            ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
            validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
            ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone(); ciJobs = $qualA.ciJobs
            mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone(); mvJobs = $qualA.mvJobs
        }
        $legacyMut.mvLatest.path = $legacyPath; $legacyMut.mvExact.path = $legacyPath
        Rejects {
            $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
                -History $openedUpHistory -ReadApi (New-UpstreamReadApi $legacyMut)
        } "in-flight legacy workflow $legacyPath bypassing upstream qualification"
    }

    # Fail closed: workflow-green-only without durable qualification record on ci-health-data!
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -ValidationRunId 902 -ValidationRunAttempt 1 `
            -History $openedUpHistory -ReadApi (New-UpstreamReadApi $greenOnlyB)
    } 'workflow-green-only Main validation without durable ci-health-data qualification'

    # Fail closed: candidate-supplied unauthenticated JSON (forged JSON differing from ci-health-data, or supplied for green-only B)!
    $forgedA = Copy-FixtureValue $qualA.qualificationRecord
    $forgedA.issuedAt = '2026-12-01T11:59:59Z'
    $forgedA.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $forgedA
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -History $openedUpHistory -CandidateRecord $forgedA -ReadApi (New-UpstreamReadApi $qualA)
    } 'forged candidate-supplied JSON differing from durable ci-health-data'
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revB -ValidationRunId 902 -ValidationRunAttempt 1 `
            -History $openedUpHistory -CandidateRecord $greenOnlyB.qualificationRecord -ReadApi (New-UpstreamReadApi $greenOnlyB)
    } 'candidate-supplied unauthenticated JSON without durable ci-health-data backing'

    # Fail closed: diagnostic nightly and manual proofs!
    foreach ($diag in @(@('diagnostic-nightly', 'schedule'), @('diagnostic-manual', 'workflow_dispatch'))) {
        $diagCol = $qualA.mvLatest.Clone(); $diagCol.event = $diag[1]
        $diagRec = New-MainQualificationRecord -LowerTierCi $qualA.lowerTierCi -HigherTierGraph $qualA.higherTierGraph `
            -CohortRecord $qualA.cohortRecord -CohortDecisionRecord $qualA.decisionRecord -CohortCommit $null `
            -Collection $diagCol -ControllerRevision $revB -Authority $diag[0]
        $diagState = $qualA.Clone(); $diagState.mvLatest = $diagCol; $diagState.mvExact = $diagCol.Clone()
        Rejects {
            $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
                -History $openedUpHistory -CandidateRecord $diagRec -ReadApi (New-UpstreamReadApi $diagState)
        } "diagnostic $($diag[0]) record"
        Rejects {
            $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
                -History $openedUpHistory -ReadApi (New-UpstreamReadApi $diagState)
        } "live $($diag[1]) Main validation event"
    }

    # Fail closed: mismatched/stale candidate revision!
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revB -ValidationRunId 900 -ValidationRunAttempt 1 `
            -History $openedUpHistory -ReadApi (New-UpstreamReadApi $qualA)
    } 'stale/mismatched candidate revision for upstream validation run'

    # Fail closed: CI alone, PR, fork, non-main branch, currently failing upstream CI/Main validation, failed graph job, unexpected sample 4!
    foreach ($case in @(
        @{ name = 'ci-workflow-alone'; mutate = { param($s) $s.mvLatest.path = '.github/workflows/ci.yml'; $s.mvExact.path = '.github/workflows/ci.yml'; $s.mvLatest.event = 'push'; $s.mvExact.event = 'push' } },
        @{ name = 'pull-request-event'; mutate = { param($s) $s.mvLatest.event = 'pull_request'; $s.mvExact.event = 'pull_request' } },
        @{ name = 'non-main-branch'; mutate = { param($s) $s.mvLatest.head_branch = 'feature'; $s.mvExact.head_branch = 'feature' } },
        @{ name = 'fork-head-repository'; mutate = { param($s) $s.mvLatest.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }; $s.mvExact.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' } } },
        @{ name = 'main-validation-latest-failing'; mutate = { param($s) $s.mvLatest.run_attempt = 2; $s.mvLatest.conclusion = 'failure' } },
        @{ name = 'main-validation-latest-running'; mutate = { param($s) $s.mvLatest.run_attempt = 2; $s.mvLatest.status = 'in_progress'; $s.mvLatest.conclusion = $null } },
        @{ name = 'main-validation-graph-job-failed'; mutate = { param($s) $s.mvJobs[1].conclusion = 'failure' } },
        @{ name = 'main-validation-unexpected-sample-4'; mutate = { param($s) $s.mvJobs += @{ id = 99401; name = 'rich-sample-4 / Non-UI cohort sample (4)'; status = 'completed'; conclusion = 'success' } } },
        @{ name = 'lower-tier-ci-latest-failing'; mutate = { param($s) $s.ciLatest.run_attempt = 3; $s.ciLatest.conclusion = 'failure' } },
        @{ name = 'lower-tier-ci-gate-job-failed'; mutate = { param($s) $s.ciJobs[6].conclusion = 'failure' } }
    )) {
        $mut = @{
            ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
            validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
            ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone()
            ciJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
            mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone()
            mvJobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
        }
        & $case.mutate $mut
        Rejects {
            $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
                -History $openedUpHistory -ReadApi (New-UpstreamReadApi $mut)
        } $case.name
    }

    # Fail closed: tampered cohort in ci-health-data behind qualification!
    $tamperedRemote = Join-Path $upRoot 't.git'
    Copy-Item -LiteralPath $upRemote -Destination $tamperedRemote -Recurse
    Set-FixtureTamperedCohortInBareRemote -BareRemote $tamperedRemote -CohortRelativePath "rich-scale-cohorts/$revA/900/1.json" `
        -Mutate { param($c) $c.observedAt = '2026-12-01T10:20:09Z' }
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -SourceDirectory $upSource -HistoryRemote $tamperedRemote -AllowLocalFixture -ReadApi (New-UpstreamReadApi $qualA)
    } 'tampered durable performance-cohort on ci-health-data'

    # --- Diagnostic rehearsal qualification gate (Release rehearsal consuming unified Main validation) ---
    $diagRunId = 950; $diagAttempt = 1
    $diagCol = @{
        id = $diagRunId; run_attempt = $diagAttempt; head_sha = $revA; head_branch = 'feature/rehearsal'
        event = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'
        status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $diagHtg = $qualA.higherTierGraph | ConvertTo-Json -Depth 10 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 10
    $diagHtg.runId = [string]$diagRunId; $diagHtg.runAttempt = [string]$diagAttempt
    $diagHtg.artifactName = "higher-tier-graph-$revA-$diagRunId-$diagAttempt"
    $diagCohort = $qualA.cohortRecord | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    $diagCohort.cohortId = "$revA-$diagRunId-$diagAttempt"
    $diagCohort.cohortRunId = [string]$diagRunId; $diagCohort.cohortRunAttempt = [string]$diagAttempt
    $diagCohort.authority = 'diagnostic-manual'; $diagCohort.eligibility = 'inconclusive'
    $diagRecord = New-MainQualificationRecord -HigherTierGraph $diagHtg -CohortRecord $diagCohort `
        -CohortDecisionRecord $qualA.decisionRecord -Collection $diagCol -ControllerRevision $revB `
        -Authority 'diagnostic-manual' -SourcePolicies $qualA.lowerTierCi.sourcePolicies -SourceBranch 'feature/rehearsal'
    $diagArtDir = Join-Path $upRoot 'diag-art-950'
    New-Item -ItemType Directory -Path $diagArtDir -Force | Out-Null
    $diagJson = $diagRecord | ConvertTo-Json -Depth 40
    $diagJson | Set-Content (Join-Path $diagArtDir 'qualification.json') -Encoding utf8NoBOM
    $diagJson | Set-Content (Join-Path $diagArtDir 'diagnostic-validation.json') -Encoding utf8NoBOM
    $diagArtId = '950900'
    $diagFixture = @{
        runLatest = $diagCol.Clone(); runExact = $diagCol.Clone()
        jobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
        artifacts = @(@{
            id = [long]$diagArtId; name = "main-validation-qualification-$diagRunId-$diagAttempt"
            expired = $false; size_in_bytes = 4096
            workflow_run = @{ id = $diagRunId; head_sha = $revA; repository_id = 7; head_repository_id = 7 }
        })
        artDir = $diagArtDir
    }
    function Invoke-DiagRehearsalGate($Fx, [string]$Cand = $revA, [string]$RId = '950', [string]$Att = '1', [DateTimeOffset]$AtNow = [DateTimeOffset]::UtcNow, [switch]$UseSourceDir) {
        $dId = 950; $dAtt = 1
        $tCache = $upTreeCache; $bCache = $upBlobCache
        $api = {
            param($Endpoint, $Paginate)
            if ($Endpoint -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') { return $tCache[$Matches.rev] }
            if ($Endpoint -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') { return $bCache[$Matches.sha] }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$dId") { return $Fx.runLatest }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$dId/attempts/$dAtt") { return $Fx.runExact }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$dId/attempts/$dAtt/jobs?per_page=100") {
                return @(@{ total_count = $Fx.jobs.Count; jobs = $Fx.jobs })
            }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$dId/artifacts?per_page=100") {
                return @(@{ total_count = $Fx.artifacts.Count; artifacts = $Fx.artifacts })
            }
            throw "Unexpected diagnostic rehearsal API endpoint: $Endpoint"
        }.GetNewClosure()
        $dl = {
            param($Repo, $ArtId, $Dest)
            New-Item -ItemType Directory -Path $Dest -Force | Out-Null
            Copy-Item -Path (Join-Path $Fx.artDir '*') -Destination $Dest -Recurse -Force
        }.GetNewClosure()
        $rehArgs = @{
            Candidate = $Cand; DiagnosticValidationRunId = $RId; DiagnosticValidationRunAttempt = $Att
            WorkingDirectory = (Join-Path $upRoot ('reh-' + [guid]::NewGuid().ToString('N').Substring(0, 6)))
            Now = $AtNow; ReadApi = $api; DownloadArtifact = $dl
        }
        if ($UseSourceDir) { $rehArgs.SourceDirectory = $upSource }
        return Assert-ReleaseRehearsalQualification @rehArgs
    }

    $rehOk = Invoke-DiagRehearsalGate $diagFixture -UseSourceDir
    if ($rehOk.source -cne 'diagnostic-rehearsal' -or $rehOk.recordType -cne 'diagnostic-validation' -or
        $rehOk.authority -cne 'diagnostic-manual' -or $rehOk.authoritative -or $rehOk.productionQualified -or
        $rehOk.referenceEligible -or !$rehOk.rehearsalOnly -or $rehOk.validationRunId -ne 950 -or
        $rehOk.validationRunAttempt -ne 1 -or $rehOk.cohortSampleCount -ne 3) {
        throw 'Valid diagnostic-manual proof failed Assert-ReleaseRehearsalQualification or claimed production authority.'
    }
    $checks++

    # Diagnostic rehearsal proof can NEVER be upgraded into production qualification!
    Rejects {
        $null = Assert-ReleaseUpstreamQualification -Candidate $revA -ValidationRunId 950 -ValidationRunAttempt 1 `
            -History $openedUpHistory -CandidateRecord $rehOk.proof -SourceDirectory $upSource -ReadApi { param($e, $p) throw 'Must reject before API' }
    } 'diagnostic rehearsal proof upgraded to production qualification'

    # Fail closed: missing/invalid run ID or attempt!
    foreach ($badInput in @(@('', '1'), @('0', '1'), @('abc', '1'), @('950', ''), @('950', '0'))) {
        Rejects { $null = Invoke-DiagRehearsalGate $diagFixture -RId $badInput[0] -Att $badInput[1] } "missing/invalid rehearsal run input ($($badInput[0])/$($badInput[1]))"
    }

    # Fail closed: stale age (>7 days) and future issuedAt!
    Rejects { $null = Invoke-DiagRehearsalGate $diagFixture -AtNow ([DateTimeOffset]::Parse($diagRecord.issuedAt).AddDays(8)) } 'stale diagnostic proof older than 7 days'
    Rejects { $null = Invoke-DiagRehearsalGate $diagFixture -AtNow ([DateTimeOffset]::Parse($diagRecord.issuedAt).AddMinutes(-10)) } 'future-dated diagnostic proof'

    # Fail closed: mismatched candidate revision!
    Rejects { $null = Invoke-DiagRehearsalGate $diagFixture -Cand $revB } 'diagnostic proof for different candidate revision'

    # Fail closed: missing/expired artifact, failed/running/superseded run, wrong workflow, fork repo, incomplete jobs, unexpected sample 4, tampered artifact, production record!
    foreach ($dCase in @(
        @{ name = 'missing-artifact'; mutate = { param($f) $f.artifacts = @() } },
        @{ name = 'expired-artifact'; mutate = { param($f) $f.artifacts[0].expired = $true } },
        @{ name = 'failed-run'; mutate = { param($f) $f.runLatest.conclusion = 'failure'; $f.runExact.conclusion = 'failure' } },
        @{ name = 'latest-in-progress'; mutate = { param($f) $f.runLatest.run_attempt = 2; $f.runLatest.status = 'in_progress'; $f.runLatest.conclusion = $null } },
        @{ name = 'superseded-attempt'; mutate = { param($f) $f.runLatest.run_attempt = 2 } },
        @{ name = 'wrong-workflow-scale'; mutate = { param($f) $f.runLatest.path = '.github/workflows/scale-verification.yml'; $f.runExact.path = '.github/workflows/scale-verification.yml' } },
        @{ name = 'fork-repo'; mutate = { param($f) $f.runLatest.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }; $f.runExact.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' } } },
        @{ name = 'failed-graph-job'; mutate = { param($f) $f.jobs[1].conclusion = 'failure' } },
        @{ name = 'missing-sample-3'; mutate = { param($f) $f.jobs = @($f.jobs | Where-Object { $_.name -notmatch '\(3\)' }) } },
        @{ name = 'unexpected-sample-4'; mutate = { param($f) $f.jobs += @{ id = 950401; name = 'rich-sample-4 / Non-UI cohort sample (4)'; status = 'completed'; conclusion = 'success' } } }
    )) {
        $df = @{
            runLatest = $diagFixture.runLatest.Clone(); runExact = $diagFixture.runExact.Clone()
            jobs = @($diagFixture.jobs | ForEach-Object { $_.Clone() })
            artifacts = @($diagFixture.artifacts | ForEach-Object { $c = $_.Clone(); $c.workflow_run = $_.workflow_run.Clone(); $c })
            artDir = $diagFixture.artDir
        }
        & $dCase.mutate $df
        Rejects { $null = Invoke-DiagRehearsalGate $df } "diagnostic rehearsal $($dCase.name)"
    }
    $mismatchArtDir = Join-Path $upRoot 'diag-art-mismatch'
    Copy-Item -LiteralPath $diagArtDir -Destination $mismatchArtDir -Recurse
    '{}' | Set-Content (Join-Path $mismatchArtDir 'diagnostic-validation.json') -Encoding utf8NoBOM
    $dfMismatch = @{ runLatest = $diagFixture.runLatest.Clone(); runExact = $diagFixture.runExact.Clone(); jobs = $diagFixture.jobs; artifacts = $diagFixture.artifacts; artDir = $mismatchArtDir }
    Rejects { $null = Invoke-DiagRehearsalGate $dfMismatch } 'disagreeing qualification.json and diagnostic-validation.json'

    # --- Manual CI release dispatch gates (Assert-ManualReleaseDispatchRun + Assert-ReleaseManualCiQualification) ---
    $manualDispatchRun = @{
        id = 780; run_attempt = 1; event = 'workflow_dispatch'; path = '.github/workflows/release.yml'
        head_branch = 'main'; head_sha = $revB; status = 'in_progress'; conclusion = $null
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $manualDispatchReadApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/780') { return $manualDispatchRun }
        throw "Unexpected manual dispatch API endpoint: $Endpoint"
    }
    $verifiedDispatch = Assert-ManualReleaseDispatchRun -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi $manualDispatchReadApi
    if ($verifiedDispatch.id -ne 780) { throw 'Assert-ManualReleaseDispatchRun failed on valid main workflow_dispatch run.' }
    $checks++
    foreach ($badDisp in @(
        @{ name = 'wrong-event'; apply = { $manualDispatchRun.event = 'pull_request' }; restore = { $manualDispatchRun.event = 'workflow_dispatch' } },
        @{ name = 'wrong-workflow'; apply = { $manualDispatchRun.path = '.github/workflows/ci.yml' }; restore = { $manualDispatchRun.path = '.github/workflows/release.yml' } },
        @{ name = 'non-main-branch'; apply = { $manualDispatchRun.head_branch = 'feature' }; restore = { $manualDispatchRun.head_branch = 'main' } },
        @{ name = 'fork-repo'; apply = { $manualDispatchRun.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' } }; restore = { $manualDispatchRun.head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' } } },
        @{ name = 'stale-attempt'; apply = { $manualDispatchRun.run_attempt = 0 }; restore = { $manualDispatchRun.run_attempt = 1 } }
    )) {
        & $badDisp.apply
        try { Rejects { $null = Assert-ManualReleaseDispatchRun -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi $manualDispatchReadApi } "manual dispatch run $($badDisp.name)" }
        finally { & $badDisp.restore }
    }

    # Valid retry-composed ci-two-tier-v2 main-push CI run (attempt 2): blank candidate auto-resolves head_sha, explicit candidate matches.
    $manualCiAuto = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $qualA)
    if ($manualCiAuto.source -cne 'manual-ci-dispatch' -or $manualCiAuto.authority -cne 'owner-manual-ci-dispatch' -or
        $manualCiAuto.candidate -cne $revA -or $manualCiAuto.ciRunId -ne 420 -or $manualCiAuto.ciRunAttempt -ne 2 -or
        $manualCiAuto.releaseRunId -ne 780 -or $manualCiAuto.releaseRunAttempt -ne 1 -or $manualCiAuto.mainValidationRun) {
        throw 'Assert-ReleaseManualCiQualification failed to resolve retry-composed main-push CI run with blank candidate.'
    }
    $checks++
    $manualCiExplicit = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -Candidate $revA -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $qualA)
    if ($manualCiExplicit.candidate -cne $revA) {
        throw 'Assert-ReleaseManualCiQualification failed with explicit matching candidate.'
    }
    $checks++
    # Refusals: mismatched candidate, ReleaseRunId == CiRunId, PR/manual/fork/non-main/incomplete/failed CI, latest attempt failing, failed required job!
    Rejects { $null = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -Candidate $revB -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $qualA) } 'manual CI mismatched candidate vs CI head_sha'
    Rejects { $null = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -Candidate 'not-a-sha' -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $qualA) } 'manual CI malformed candidate SHA'
    Rejects { $null = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -ReleaseRunId 420 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $qualA) } 'manual CI ReleaseRunId equalling CiRunId'
    foreach ($mcCase in @(
        @{ name = 'pr-event'; mutate = { param($s) $s.ciLatest.event = 'pull_request'; $s.ciExact.event = 'pull_request' } },
        @{ name = 'manual-ci-event'; mutate = { param($s) $s.ciLatest.event = 'workflow_dispatch'; $s.ciExact.event = 'workflow_dispatch' } },
        @{ name = 'non-main-branch'; mutate = { param($s) $s.ciLatest.head_branch = 'feature'; $s.ciExact.head_branch = 'feature' } },
        @{ name = 'fork-repo'; mutate = { param($s) $s.ciLatest.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }; $s.ciExact.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' } } },
        @{ name = 'wrong-workflow'; mutate = { param($s) $s.ciLatest.path = '.github/workflows/main-validation.yml'; $s.ciExact.path = '.github/workflows/main-validation.yml' } },
        @{ name = 'failed-ci'; mutate = { param($s) $s.ciLatest.conclusion = 'failure'; $s.ciExact.conclusion = 'failure' } },
        @{ name = 'in-progress-ci'; mutate = { param($s) $s.ciLatest.status = 'in_progress'; $s.ciLatest.conclusion = $null; $s.ciExact.status = 'in_progress'; $s.ciExact.conclusion = $null } },
        @{ name = 'latest-attempt-failing'; mutate = { param($s) $s.ciLatest.run_attempt = 3; $s.ciLatest.conclusion = 'failure' } },
        @{ name = 'failed-required-job'; mutate = { param($s) $s.ciJobs[6].conclusion = 'failure' } },
        @{ name = 'missing-desktop-partition'; mutate = { param($s) $s.ciJobs = @($s.ciJobs | Where-Object { $_.name -cne 'Actual Windows desktop smoke (workspace)' }) } }
    )) {
        $mcMut = @{
            ciRunId = $qualA.ciRunId; ciConsumingAttempt = $qualA.ciConsumingAttempt
            validationRunId = $qualA.validationRunId; validationRunAttempt = $qualA.validationRunAttempt
            ciLatest = $qualA.ciLatest.Clone(); ciExact = $qualA.ciExact.Clone()
            ciJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
            mvLatest = $qualA.mvLatest.Clone(); mvExact = $qualA.mvExact.Clone()
            mvJobs = @($qualA.mvJobs | ForEach-Object { $_.Clone() })
        }
        & $mcCase.mutate $mcMut
        Rejects {
            $null = Assert-ReleaseManualCiQualification -CiRunId 420 -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1 -ReadApi (New-UpstreamReadApi $mcMut)
        } "manual CI $($mcCase.name)"
    }

    Write-Host "PASS: $checks fail-closed release and upstream qualification gate checks."
} finally {
    if (Test-Path $root) { Remove-Item $root -Recurse -Force }
}
