param([switch]$CoreSmoke)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.test-workspaces\main-validation-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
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
    Assert ($null -ne $caught) "Main validation accepted $Reason."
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
    . "$root\eng\MainValidation.ps1"
    . "$PSScriptRoot\ReleaseQualificationFixture.ps1"

    # Build an isolated real bare Git repository with authenticated two-tier source policies via fast-import.
    $remote = Join-Path $fixture 'remote.git'
    & git init --bare --quiet -b main $remote
    $initSb = [Text.StringBuilder]::new()
    $null = $initSb.Append("commit refs/heads/main`nmark :1`nauthor Fixture <fixture@example.invalid> 1796119000 +0000`ncommitter Fixture <fixture@example.invalid> 1796119000 +0000`n")
    $null = $initSb.Append((Format-FixtureFastImportData 'Legacy v1 policy commit'))
    foreach ($kv in @(
        @('eng/ci-acceptance-policy.json', '{"version":"ci-retry-v1"}'),
        @('eng/timing-policy.json', '{"version":"ci-timing-v5"}'),
        @('eng/core-timing-policy.json', '{"version":"core-goal-safety-v2"}'),
        @('eng/desktop-timing-policy.json', '{"version":"desktop-reading-safety-v2"}'),
        @('eng/high-resolution-timing-policy.json', '{"version":"high-resolution-headroom-v2"}'),
        @('eng/note-typing-policy.json', '{"version":"rich-note-continuous-v2"}')
    )) {
        $null = $initSb.Append("M 100644 inline $($kv[0])`n")
        $null = $initSb.Append((Format-FixtureFastImportData $kv[1]))
    }
    $null = $initSb.Append("commit refs/heads/main`nmark :2`nauthor Fixture <fixture@example.invalid> 1796119001 +0000`ncommitter Fixture <fixture@example.invalid> 1796119001 +0000`n")
    $null = $initSb.Append((Format-FixtureFastImportData 'Two-tier v2 docs commit'))
    $null = $initSb.Append("from :1`nM 100644 inline eng/ci-acceptance-policy.json`n" + (Format-FixtureFastImportData '{"version":"ci-two-tier-v2"}'))
    $null = $initSb.Append("M 100644 inline README.md`n" + (Format-FixtureFastImportData 'docs-only change'))
    $null = $initSb.Append("done`n")
    Invoke-FixtureFastImport $remote $initSb.ToString()
    $initShas = @(& git "--git-dir=$remote" rev-parse refs/heads/main~1 refs/heads/main)
    if ($LASTEXITCODE -ne 0 -or $initShas.Count -ne 2) { throw 'Failed to resolve initial fixture SHAs.' }
    $v1Rev = $initShas[0].Trim()
    $revA = $initShas[1].Trim()

    # Pre-load authenticated Git tree/blob snapshots once so repeated negative mutation loops can
    # exercise the hosted ReadApi policy path without spawning redundant git processes per iteration.
    $remoteTreeCache = @{}
    $remoteBlobCache = @{}
    foreach ($rKey in @($v1Rev, $revA)) {
        $entries = @(& git "--git-dir=$remote" ls-tree -r $rKey -- eng)
        $treeRows = @()
        foreach ($line in $entries) {
            if ($line -cmatch '^[0-9]+ blob (?<sha>[0-9a-f]{40})\t(?<path>.+)$') {
                $treeRows += @{ path = $Matches.path; type = 'blob'; sha = $Matches.sha }
                if (!$remoteBlobCache.ContainsKey($Matches.sha)) {
                    $bText = (& git "--git-dir=$remote" cat-file blob $Matches.sha) -join "`n"
                    $remoteBlobCache[$Matches.sha] = @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($bText)) }
                }
            }
        }
        $remoteTreeCache[$rKey] = @{ truncated = $false; tree = $treeRows }
    }

    function New-LowerTierCiFixture(
        [string]$Revision,
        [long]$CiRunId = 420,
        [int]$ConsumingAttempt = 2,
        [int[]]$WorkerProducerAttempts = @(1, 2, 1, 1, 1, 1)
    ) {
        $workerDefs = @(
            @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models'; selection = 'Category!=HigherTierGraph' },
            @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence'; selection = 'Category!=Performance' },
            @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)'; selection = 'desktop-people' },
            @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)'; selection = 'desktop-workspace' },
            @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)'; selection = 'high-resolution-reading' },
            @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)'; selection = 'high-resolution-context' }
        )
        $jobs = @()
        $rows = @()
        for ($i = 0; $i -lt $workerDefs.Count; $i++) {
            $def = $workerDefs[$i]
            $prod = [string]$WorkerProducerAttempts[$i]
            $exec = if ($prod -ceq [string]$ConsumingAttempt) { 'new' } else { 'reused' }
            $jobId = 5000 + $i
            $artId = [string](6000 + $i)
            $artName = "$($def.worker)-attempt-$prod"
            $jobs += @{ id = $jobId; name = $def.job; status = 'completed'; conclusion = 'success' }
            $rows += [ordered]@{
                worker = $def.worker; lane = $def.lane; partition = $def.partition
                dependencyResult = 'success'; effectiveStatus = 'completed'; effectiveResult = 'success'
                effectiveJobId = $jobId; originAttempt = $prod; producerAttempt = $prod; execution = $exec
                artifactId = $artId; artifactName = $artName
                originAuthenticated = $true; accepted = $true; reason = $null; selection = $def.selection
            }
        }
        $jobs += @{ id = 5099; name = 'CI'; status = 'completed'; conclusion = 'success' }
        $selection = [ordered]@{
            schemaVersion = 2; contractVersion = 'ci-two-tier-v2'; repository = 'geevensingh/org-explorer'
            revision = $Revision; runId = [string]$CiRunId; runHeadRevision = $Revision; consumingAttempt = [string]$ConsumingAttempt
            accepted = $true; hasReusedWorkers = (@($rows | Where-Object execution -CEQ 'reused').Count -gt 0)
            tier = 'lower-tier-ci'
            sourcePolicies = [ordered]@{
                acceptance = 'ci-two-tier-v2'; core = 'core-goal-safety-v2'
                desktop = 'desktop-reading-safety-v2'; highResolution = 'high-resolution-headroom-v2'
            }
            selections = [ordered]@{
                core = 'Category!=HigherTierGraph'; coreSelectionId = 'lower-tier-core-v1'
                filesystem = 'Category!=Performance'
                desktopPeople = 'desktop-people'; desktopWorkspace = 'desktop-workspace'
                highResolutionReading = 'high-resolution-reading'; highResolutionContext = 'high-resolution-context'
                higherTierGraphExcluded = 'Category=HigherTierGraph'; higherTierGraphSelectionId = 'higher-tier-graph-v1'
            }
            workers = $rows; errors = @()
        }
        $runAttempt = @{
            id = $CiRunId; run_attempt = $ConsumingAttempt; head_sha = $Revision; event = 'push'; head_branch = 'main'
            path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        $latestRun = $runAttempt.Clone()
        $selectionArtifact = @{
            id = 7777; name = "ci-selection-attempt-$ConsumingAttempt"; expired = $false; size_in_bytes = 2048
            digest = 'sha256:' + ('1' * 64)
            workflow_run = @{ id = $CiRunId; head_sha = $Revision; repository_id = 7; head_repository_id = 7 }
        }
        return @{
            runAttempt = $runAttempt; latestRun = $latestRun; jobs = $jobs
            artifacts = @($selectionArtifact); selection = $selection
        }
    }

    function Invoke-LowerTierCheck($CiState, [string]$Revision, [long]$CiRunId = 420, [int]$ConsumingAttempt = 2, [string]$Label = 'case', [switch]$UseReadApiPolicies) {
        $dir = Join-Path $fixture "ci-check-$Label-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
        $readApi = {
            param($Endpoint, $Paginate)
            if ($Endpoint -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') { return $remoteTreeCache[$Matches.rev] }
            if ($Endpoint -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') { return $remoteBlobCache[$Matches.sha] }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$CiRunId") { return $CiState.latestRun }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$CiRunId/attempts/$ConsumingAttempt") { return $CiState.runAttempt }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$CiRunId/attempts/$ConsumingAttempt/jobs?per_page=100") {
                return @(@{ total_count = $CiState.jobs.Count; jobs = $CiState.jobs })
            }
            if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$CiRunId/artifacts?per_page=100") {
                return @(@{ artifacts = $CiState.artifacts })
            }
            throw "Unexpected lower-tier CI API call: $Endpoint"
        }
        $download = {
            param($Repository, $ArtifactId, $Destination)
            New-Item -ItemType Directory -Path $Destination -Force | Out-Null
            $CiState.selection | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $Destination 'selection.json') -Encoding utf8NoBOM
        }
        $lciArgs = @{
            Revision = $Revision; CiRunId = $CiRunId; CiRunAttempt = $ConsumingAttempt
            WorkingDirectory = $dir; ReadApi = $readApi; DownloadArtifact = $download
        }
        if (!$UseReadApiPolicies) { $lciArgs.GitDirectory = $remote }
        return Assert-LowerTierCiAcceptance @lciArgs
    }

    # 1. Retry-composed two-tier lower-tier CI (attempt 2, 5 reused workers from attempt 1 + 1 new filesystem retry) passes!
    $retryCi = New-LowerTierCiFixture -Revision $revA -CiRunId 420 -ConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1)
    $accepted = Invoke-LowerTierCheck $retryCi $revA 420 2 'retry-composed'
    Assert ($accepted.accepted -eq $true -and $accepted.hasReusedWorkers -eq $true -and
        $accepted.consumingAttempt -ceq '2' -and $accepted.contractVersion -ceq 'ci-two-tier-v2' -and
        $accepted.tier -ceq 'lower-tier-ci' -and $accepted.selectionArtifactId -ceq '7777' -and
        $accepted.selectionJsonSha256 -cmatch '^[0-9a-f]{64}\z' -and
        $accepted.ciGateJobId -eq 5099 -and $accepted.workers.Count -eq 6) `
        'Valid retry-composed two-tier lower-tier CI acceptance lost provenance or failed.'
    $fsWorker = @($accepted.workers | Where-Object worker -CEQ 'filesystem')[0]
    $coreWorker = @($accepted.workers | Where-Object worker -CEQ 'core')[0]
    Assert ($fsWorker.producerAttempt -ceq '2' -and $fsWorker.execution -ceq 'new' -and !$fsWorker.cohortSampleEligible -and
        $coreWorker.producerAttempt -ceq '1' -and $coreWorker.execution -ceq 'reused' -and !$coreWorker.cohortSampleEligible) `
        'Reused/new lower-tier workers lost exact producerAttempt or became cohort-sample eligible.'

    # 2. Clean initial run (attempt 1, all new) passes.
    $cleanCi = New-LowerTierCiFixture -Revision $revA -CiRunId 420 -ConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1)
    $cleanAccepted = Invoke-LowerTierCheck $cleanCi $revA 420 1 'initial-clean'
    Assert ($cleanAccepted.accepted -eq $true -and $cleanAccepted.hasReusedWorkers -eq $false -and $cleanAccepted.consumingAttempt -ceq '1') `
        'Clean initial two-tier lower-tier CI was not accepted.'

    # 3. Fail-closed refusals on lower-tier CI prerequisite!
    # 3a. PR, fork, non-main branch, wrong workflow, failed/cancelled/skipped/in-progress CI.
    foreach ($mutation in @(
        @{ name = 'pr-event'; mutate = { param($s) $s.runAttempt.event = 'pull_request'; $s.latestRun.event = 'pull_request' } },
        @{ name = 'dispatch-event'; mutate = { param($s) $s.runAttempt.event = 'workflow_dispatch'; $s.latestRun.event = 'workflow_dispatch' } },
        @{ name = 'feature-branch'; mutate = { param($s) $s.runAttempt.head_branch = 'feature'; $s.latestRun.head_branch = 'feature' } },
        @{ name = 'fork-repo'; mutate = { param($s) $s.runAttempt.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }; $s.latestRun.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' } } },
        @{ name = 'wrong-workflow'; mutate = { param($s) $s.runAttempt.path = '.github/workflows/other.yml'; $s.latestRun.path = '.github/workflows/other.yml' } },
        @{ name = 'failed-attempt'; mutate = { param($s) $s.runAttempt.conclusion = 'failure'; $s.latestRun.conclusion = 'failure' } },
        @{ name = 'skipped-attempt'; mutate = { param($s) $s.runAttempt.conclusion = 'skipped'; $s.latestRun.conclusion = 'skipped' } },
        @{ name = 'later-attempt-failing'; mutate = { param($s) $s.latestRun.run_attempt = 3; $s.latestRun.conclusion = 'failure' } },
        @{ name = 'later-attempt-in-progress'; mutate = { param($s) $s.latestRun.run_attempt = 3; $s.latestRun.status = 'in_progress'; $s.latestRun.conclusion = $null } },
        @{ name = 'ci-job-failed'; mutate = { param($s) $s.jobs[6].conclusion = 'failure' } },
        @{ name = 'expired-selection'; mutate = { param($s) $s.artifacts[0].expired = $true } },
        @{ name = 'missing-selection'; mutate = { param($s) $s.artifacts = @() } },
        @{ name = 'selection-not-accepted'; mutate = { param($s) $s.selection.accepted = $false } },
        @{ name = 'wrong-core-selection'; mutate = { param($s) $s.selection.selections.core = 'all'; $s.selection.workers[0].selection = 'all' } },
        @{ name = 'mismatched-effective-job-id'; mutate = { param($s) $s.selection.workers[1].effectiveJobId = 99999 } },
        @{ name = 'future-producer-attempt'; mutate = { param($s) $s.selection.workers[0].producerAttempt = '3'; $s.selection.workers[0].originAttempt = '3' } },
        @{ name = 'missing-native-artifact'; mutate = { param($s) $s.selection.workers[2].artifactId = $null } },
        @{ name = 'unauthenticated-worker-origin'; mutate = { param($s) $s.selection.workers[0].originAuthenticated = $false } }
    )) {
        $bad = New-LowerTierCiFixture -Revision $revA -CiRunId 420 -ConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1)
        & $mutation.mutate $bad
        Assert-Rejected { $null = Invoke-LowerTierCheck $bad $revA 420 2 $mutation.name -UseReadApiPolicies } $mutation.name
    }

    # 3b. Legacy ci-retry-v1 candidate refused for two-tier main validation.
    $v1Ci = New-LowerTierCiFixture -Revision $v1Rev -CiRunId 420 -ConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1)
    Assert-Rejected { $null = Invoke-LowerTierCheck $v1Ci $v1Rev 420 1 'legacy-v1' } 'legacy ci-retry-v1 candidate'

    Write-Host "PASS: Main validation Slice 1 ($checks checks)."

    # --- Slice 2: Higher-tier graph evidence & skipped nonexecution ---
    function New-HigherTierGraphEvidenceDir([string]$Revision, [long]$ValidationRunId = 900, [int]$ValidationRunAttempt = 1, [string]$Label = 'valid') {
        $dir = Join-Path $fixture "htg-ev-$Label-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
        $inv = [guid]::NewGuid().ToString('N')
        $runDirName = "run-$inv"
        $runDir = Join-Path $dir $runDirName
        New-Item -ItemType Directory -Path $runDir -Force | Out-Null
        $movedTest = 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
        $report = [ordered]@{
            schemaVersion = 1; suite = 'higher-tier-graph'; tier = 'higher-tier-validation'
            contractVersion = 'ci-two-tier-v2'; selectionId = 'higher-tier-graph-v1'
            filter = 'Category=HigherTierGraph'; excludedFromLowerTierFilter = 'Category!=HigherTierGraph'
            workload = 'OrgExplorer.Core.Tests'; requiredTests = @($movedTest)
            invocationId = $inv; revision = $Revision; expectedRevision = $Revision
            runId = [string]$ValidationRunId; runAttempt = [string]$ValidationRunAttempt
            outcome = 'success'; observedOutcome = 'success'; phase = 'finished'
            trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
            executionSeconds = 42.5; ceilingSeconds = 660; observationSeconds = 660
            runDirectory = $runDirName
            startedAt = '2026-12-01T10:00:00Z'; completedAt = '2026-12-01T10:00:42.5Z'
            steps = @(@{ name = 'restore'; seconds = 5.0; exitCode = 0 }, @{ name = 'test'; seconds = 37.5; exitCode = 0 })
        }
        $json = $report | ConvertTo-Json -Depth 15
        [IO.File]::WriteAllText((Join-Path $dir 'result.json'), $json, [Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $runDir 'result.json'), $json, [Text.UTF8Encoding]::new($false))
        @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult testName="$movedTest" outcome="Passed" /></Results>
  <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@ | Set-Content -LiteralPath (Join-Path $runDir 'results.trx') -Encoding utf8NoBOM
        return @{ directory = $dir; report = $report; invocationId = $inv }
    }

    $graphEv = New-HigherTierGraphEvidenceDir -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 -Label 'ok'
    $collection = @{
        id = 900; run_attempt = 1; head_sha = $revA; event = 'workflow_run'
        path = '.github/workflows/main-validation.yml'; status = 'in_progress'; conclusion = $null
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $graphJob = @{ id = 8100; runner_id = 9100; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() }
    $graphArtifact = @{
        id = 8200; name = "higher-tier-graph-$revA-900-1"; expired = $false; size_in_bytes = 4096
        digest = 'sha256:' + ('2' * 64)
        workflow_run = @{ id = 900; head_sha = $revA; repository_id = 7; head_repository_id = 7 }
    }
    $graphDownload = {
        param($Repository, $ArtifactId, $Destination)
        Copy-Item -LiteralPath $graphEv.directory -Destination $Destination -Recurse
    }
    $verifiedGraph = Read-HigherTierGraphEvidence -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
        -Jobs @($graphJob) -Artifacts @($graphArtifact) -Collection $collection `
        -WorkingDirectory (Join-Path $fixture 'graph-read-ok') -GitDirectory $remote -DownloadArtifact $graphDownload
    Assert ($verifiedGraph.outcome -ceq 'success' -and $verifiedGraph.testsPassed -eq 1 -and $verifiedGraph.testsTotal -eq 1 -and
        $verifiedGraph.selectionId -ceq 'higher-tier-graph-v1' -and $verifiedGraph.filter -ceq 'Category=HigherTierGraph' -and
        $verifiedGraph.jobId -eq 8100 -and $verifiedGraph.runnerId -eq 9100 -and
        $verifiedGraph.invocationId -ceq $graphEv.invocationId -and $verifiedGraph.artifactId -ceq '8200' -and
        $verifiedGraph.resultJsonSha256 -cmatch '^[0-9a-f]{64}\z' -and $verifiedGraph.trxSha256 -cmatch '^[0-9a-f]{64}\z' -and
        !$verifiedGraph.countedAsCohortSample) `
        'Valid higher-tier graph evidence lost required provenance or became counted as a cohort sample.'

    # Regression (PRRT_kwDOVlqEMs6-8z3z): In a non-main branch diagnostic dispatch of main-validation.yml,
    # GitHub emits BOTH a skipped top-level 'Higher-tier graph correctness' job AND a succeeded nested
    # 'Diagnostic validation / Higher-tier graph correctness' job. Controller-scoped lookup must succeed
    # without reporting "Missing or duplicate higher-tier graph job", while genuine duplicate executed graph jobs still fail closed!
    $branchDiagColl = $collection.Clone(); $branchDiagColl.event = 'workflow_dispatch'; $branchDiagColl.head_branch = 'feature/diag'
    $skippedTopGraphJob = @{ id = 8099; runner_id = 0; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped'; steps = @() }
    $nestedDiagGraphJob = @{ id = 8100; runner_id = 9100; name = 'Diagnostic validation / Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() }
    $nestedDiagPlanJob = @{ id = 8098; runner_id = 9098; name = 'Diagnostic validation / plan-diagnostic'; status = 'completed'; conclusion = 'success'; steps = @() }
    $branchDiagJobs = @($skippedTopGraphJob, $nestedDiagPlanJob, $nestedDiagGraphJob)
    $branchCtrlSpec = Get-MainValidationControllerJobSpec -Run $branchDiagColl -Jobs $branchDiagJobs -IsDiagnostic $true
    Assert ($branchCtrlSpec.graphJob -ceq 'Diagnostic validation / Higher-tier graph correctness') `
        'Controller job spec did not resolve exact nested diagnostic graph job name.'
    $verifiedBranchGraph = Read-HigherTierGraphEvidence -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
        -Jobs $branchDiagJobs -Artifacts @($graphArtifact) -Collection $branchDiagColl `
        -WorkingDirectory (Join-Path $fixture 'graph-read-branch-diag') -GitDirectory $remote -DownloadArtifact $graphDownload `
        -ExpectedJobName $branchCtrlSpec.graphJob -AllowPrefixedJobName
    Assert ($verifiedBranchGraph.outcome -ceq 'success' -and $verifiedBranchGraph.jobId -eq 8100) `
        'Controller-scoped Read-HigherTierGraphEvidence failed when skipped top-level graph job coexisted with succeeded nested diagnostic graph job.'
    $verifiedBranchGraphPrefixed = Read-HigherTierGraphEvidence -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
        -Jobs $branchDiagJobs -Artifacts @($graphArtifact) -Collection $branchDiagColl `
        -WorkingDirectory (Join-Path $fixture 'graph-read-branch-diag-prefixed') -GitDirectory $remote -DownloadArtifact $graphDownload `
        -AllowPrefixedJobName
    Assert ($verifiedBranchGraphPrefixed.outcome -ceq 'success' -and $verifiedBranchGraphPrefixed.jobId -eq 8100) `
        'AllowPrefixedJobName Read-HigherTierGraphEvidence failed to ignore skipped top-level graph job alongside succeeded nested diagnostic graph job.'
    Assert-Rejected {
        $dupNestedJob = @{ id = 8101; runner_id = 9101; name = 'Diagnostic validation / Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() }
        $null = Read-HigherTierGraphEvidence -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
            -Jobs @($skippedTopGraphJob, $nestedDiagGraphJob, $dupNestedJob) -Artifacts @($graphArtifact) -Collection $branchDiagColl `
            -WorkingDirectory (Join-Path $fixture 'graph-read-branch-dup') -GitDirectory $remote -DownloadArtifact $graphDownload `
            -ExpectedJobName $branchCtrlSpec.graphJob -AllowPrefixedJobName
    } 'duplicate executed nested diagnostic graph jobs'

    # Reject failed/missing/expired/tampered graph job or artifact.
    foreach ($badCase in @(
        @{ name = 'failed-graph-job'; jobs = @(@{ id = 8100; runner_id = 9100; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'failure' }); arts = @($graphArtifact) },
        @{ name = 'skipped-graph-job'; jobs = @(@{ id = 8100; runner_id = 9100; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped' }); arts = @($graphArtifact) },
        @{ name = 'missing-graph-job'; jobs = @(); arts = @($graphArtifact) },
        @{ name = 'zero-runner-id'; jobs = @(@{ id = 8100; runner_id = 0; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success' }); arts = @($graphArtifact) },
        @{ name = 'missing-graph-artifact'; jobs = @($graphJob); arts = @() },
        @{ name = 'expired-graph-artifact'; jobs = @($graphJob); arts = @(@{ id = 8200; name = "higher-tier-graph-$revA-900-1"; expired = $true; size_in_bytes = 4096; workflow_run = @{ id = 900; head_sha = $revA } }) },
        @{ name = 'wrong-run-graph-artifact'; jobs = @($graphJob); arts = @(@{ id = 8200; name = "higher-tier-graph-$revA-900-1"; expired = $false; size_in_bytes = 4096; workflow_run = @{ id = 901; head_sha = $revA } }) }
    )) {
        Assert-Rejected {
            $null = Read-HigherTierGraphEvidence -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1 `
                -Jobs $badCase.jobs -Artifacts $badCase.arts -Collection $collection `
                -WorkingDirectory (Join-Path $fixture "graph-bad-$($badCase.name)") -GitDirectory $remote -DownloadArtifact $graphDownload
        } $badCase.name
    }

    # Skipped nonexecution verification for Main validation.
    $skippedRun = @{
        id = 905; run_attempt = 1; head_sha = $revA; event = 'workflow_run'
        path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'skipped'
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $skippedPages = @(
        @{ total_count = 2; jobs = @(@{ id = 101; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() }) },
        @{ total_count = 2; jobs = @(@{ id = 102; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped'; steps = @() }) }
    )
    $nonExec = Assert-MainValidationSkippedNonExecution -Run $skippedRun -JobPages $skippedPages
    Assert (!$nonExec.executed -and !$nonExec.qualified -and !$nonExec.referenceCreated -and
        $nonExec.measurementsCount -eq 0 -and
        $nonExec.summary.Contains('No Main validation cohort was executed') -and
        $nonExec.summary.Contains('Candidate qualification remains unavailable')) `
        'Entirely skipped Main validation was not recognized as explicit nonexecution.'

    # Reject partial/contradictory/truncated/malformed skipped runs.
    foreach ($skipBad in @(
        @{ name = 'non-skipped-conclusion'; run = @{ id = 905; run_attempt = 1; head_sha = $revA; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'failure'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }; pages = $skippedPages },
        @{ name = 'wrong-workflow'; run = @{ id = 905; run_attempt = 1; head_sha = $revA; event = 'workflow_run'; path = '.github/workflows/other.yml'; status = 'completed'; conclusion = 'skipped'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }; pages = $skippedPages },
        @{ name = 'truncated-pages'; run = $skippedRun; pages = @(@{ total_count = 5; jobs = @(@{ id = 101; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() }) }) },
        @{ name = 'executed-step'; run = $skippedRun; pages = @(@{ total_count = 1; jobs = @(@{ id = 101; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @(@{ name = 'x'; conclusion = 'success' }) }) }) },
        @{ name = 'failed-job-in-skipped'; run = $skippedRun; pages = @(@{ total_count = 2; jobs = @(@{ id = 101; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() }, @{ id = 102; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'failure'; steps = @() }) }) },
        @{ name = 'missing-plan'; run = $skippedRun; pages = @(@{ total_count = 1; jobs = @(@{ id = 102; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped'; steps = @() }) }) },
        @{ name = 'string-job-id'; run = $skippedRun; pages = @(@{ total_count = 1; jobs = @(@{ id = '101'; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() }) }) },
        @{ name = 'boolean-total-count'; run = $skippedRun; pages = @(@{ total_count = $true; jobs = @(@{ id = 101; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() }) }) }
    )) {
        Assert-Rejected {
            $null = Assert-MainValidationSkippedNonExecution -Run $skipBad.run -JobPages $skipBad.pages
        } "skipped-nonexecution $($skipBad.name)"
    }

    Write-Host "PASS: Main validation Slice 2 ($checks checks)."

    # --- Slice 3: Durable qualification record, ci-health-data registration & consumer proof verification ---
    . "$root\eng\LaneHealth.ps1"
    . "$PSScriptRoot\UiScaleUnionFixture.ps1"
    $allTypes = Get-LaneHealthRecordTypes
    Assert ($allTypes.ContainsKey('main-qualification')) 'ci-health-data record types do not register main-qualification.'

    function New-SyntheticCohortRecord(
        [string]$Revision,
        [long]$CiRunId,
        [int]$CiRunAttempt,
        [long]$ValidationRunId,
        [int]$ValidationRunAttempt,
        [string]$BootstrapRev,
        [string]$MainRev,
        [string]$HistoryTip,
        [int]$SampleCount = 3,
        [string]$TimingHealth = 'unbaselined',
        [string]$Eligibility = 'eligible',
        [int[]]$ExtraSamples = @(),
        [bool]$Blocking = $false,
        [string]$PolicyVersion = 'ci-timing-v5'
    ) {
        $cohortId = "$Revision-$ValidationRunId-$ValidationRunAttempt"
        $samples = @()
        $baseJobId = [int]($ValidationRunId * 100)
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
        $richTmpl = Get-ReleaseQualRichTemplate $fixture $PolicyVersion
        $valRunStr = [string]$ValidationRunId
        $valAttStr = [string]$ValidationRunAttempt
        $bindingBase = @{
            revision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
            sourceTree = ('b' * 40); testTree = ('c' * 40); engTree = ('d' * 40); workflowBlob = ('e' * 40)
            productFiles = @{ 'OrgExplorer.Desktop.exe' = ('A' * 64); 'OrgExplorer.Desktop.dll' = ('B' * 64) }
            harnessFiles = @{ 'OrgExplorer.Desktop.Smoke.dll' = ('C' * 64) }
            nativeVersion = 'synthetic-native'; nativeSourceId = 'synthetic-source'; loadedNativeSha256 = ('D' * 64)
        }
        $commonRich = @{
            revision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
            productExeSha256 = ('A' * 64); productAssemblySha256 = ('B' * 64)
        }
        $envInfo = @{ processors = 4; os = 'Windows'; runtime = '.NET 10'; powershell = '7.6'; image = 'win25'; imageVersion = '20261116' }
        function New-S3Note([string]$Phase) {
            $note = Copy-FixtureValue $commonRich
            $note.phase = $Phase; $note.richScale = $true; $note.heldExport = ($Phase -ceq 'background-export')
            $note.addTeamNote = @{ samplesMs = @(1) * 20; p95Ms = 1 }
            $note.personNavigation = @{ samplesMs = @(1) * 42; p95Ms = 1 }
            $note.localDurability = @{
                samplesMs = @(1) * 21; p95Ms = 1; goalMs = 1000; goalMet = $true; budgetMs = 1500; budgetEnforced = $true
                temporaryCeiling = $false; timingUse = 'acceptance'
                independentFullReopenVerificationMs = @(1) * 21
                independentVerificationScope = 'fresh-final-prefix-owner-and-exact-writing'
                committedDuringTyping = @($true) * 21; continuedEditsPerNote = 6; nominalEditSpacingMs = 250
                policyVersion = $PolicyVersion; receiptContract = 'native-request-scoped-note-v1'
                acknowledgment = @{ samples = $richTmpl.ackSamples }
            }
            return $note
        }
        function New-S3Prof([string]$Phase) {
            $prof = Copy-FixtureValue $commonRich
            $prof.phase = $Phase; $prof.samplesMs = @(1) * 21; $prof.p95Ms = 1
            $prof.budgetMs = 1500; $prof.goalMs = 1000; $prof.goalMet = $true; $prof.budgetEnforced = $true
            $prof.timingUse = 'acceptance'; $prof.policyVersion = $PolicyVersion
            $prof.independentFullReopenVerificationMs = @(1) * 21
            return $prof
        }
        $noteNormal = New-S3Note 'normal-executable'; $noteBg = New-S3Note 'background-export'
        $prefixProf = New-S3Prof 'background-export'; $tailProf = New-S3Prof 'normal-executable'
        $lifecycle = Copy-FixtureValue $commonRich
        $lifecycle.outcome = 'Passed'; $lifecycle.error = $null; $lifecycle.profileAdmittedAt = 1
        $lifecycle.profileBrowsedAt = 2; $lifecycle.admittedAt = 3; $lifecycle.localWritingVerifiedAt = 4
        $lifecycle.releasedAt = 5; $lifecycle.exportedRevision = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'; $lifecycle.latestRevision = $richTmpl.head
        $prefixPhases = $richTmpl.prefixPhases
        $tailPhases = $richTmpl.tailPhases
        for ($n = 1; $n -le $SampleCount; $n++) {
            $nonUiInv = [guid]::NewGuid().ToString('N')
            $prefixInv = [guid]::NewGuid().ToString('N')
            $tailInv = [guid]::NewGuid().ToString('N')
            $unionInv = [guid]::NewGuid().ToString('N')
            $prefixReport = @{
                suite = 'ui-scale'; worker = 'prefix'; selector = '--ui-scale-prefix'
                outcome = 'success'; observedOutcome = 'success'; phase = 'finished'; failure = $null
                revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
                cohortId = $cohortId; sample = $n
                trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
                environment = $envInfo; configuration = $richTmpl.cfg
                ceilingSeconds = 900; observationSeconds = 900; executionSeconds = 1
                startedAt = $richTmpl.startedAt; completedAt = $richTmpl.completedAt
                runDirectory = "run-$prefixInv"; requiredScenarios = @($richTmpl.plan.workers.prefix)
                completedPhases = @($richTmpl.plan.phases.prefix); handoffSha256 = $richTmpl.handoffSha
                steps = $richTmpl.steps; policyVersion = $PolicyVersion; acceptancePolicyVersion = $PolicyVersion
                verificationOutcome = 'success'; cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
            }
            $tailReport = @{
                suite = 'ui-scale'; worker = 'tail'; selector = '--ui-scale-tail'
                outcome = 'success'; observedOutcome = 'success'; phase = 'finished'; failure = $null
                revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
                cohortId = $cohortId; sample = $n
                trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
                environment = $envInfo; configuration = $richTmpl.cfg
                ceilingSeconds = 660; observationSeconds = 660; executionSeconds = 1
                startedAt = $richTmpl.startedAt; completedAt = $richTmpl.completedAt
                runDirectory = "run-$tailInv"; requiredScenarios = @($richTmpl.plan.workers.tail)
                completedPhases = @($richTmpl.plan.phases.tail); handoffSha256 = $richTmpl.handoffSha
                steps = $richTmpl.steps; policyVersion = $PolicyVersion; acceptancePolicyVersion = $PolicyVersion
                verificationOutcome = 'success'; cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
            }
            $unionReport = @{
                schemaVersion = 1; suite = 'ui-scale'; verificationMode = 'isolated-workers'; outcome = 'success'
                revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
                cohortId = $cohortId; sample = $n; runDirectory = "run-$unionInv"
                collectionStartedAt = $richTmpl.startedAt; collectionCompletedAt = $richTmpl.completedAt
                policyVersion = $PolicyVersion
            }
            $handoff = @{
                schemaVersion = 1; binding = $bindingBase; sourceRunDirectory = "run-$prefixInv"
                sourceWorkspace = 'C:\synthetic\source'; workspaceId = $richTmpl.workspaceId; head = $richTmpl.head
                snapshotFile = $richTmpl.snapshotFile; snapshotSha256 = ('1' * 64); payloadSha256 = ('E' * 64)
                preferencesSha256 = ('2' * 64); selection = @{ personEmail = 'owner@example.com' }
                publicStateSha256 = ('F' * 64)
            }
            $receipt = @{
                schemaVersion = 1; binding = $bindingBase; sourceRunDirectory = "run-$prefixInv"
                sourceWorkspace = 'C:\synthetic\source'; workspaceId = $richTmpl.workspaceId; head = $richTmpl.head
                snapshotSha256 = ('1' * 64); payloadSha256 = ('E' * 64); preferencesSha256 = ('2' * 64)
                selection = @{ personEmail = 'owner@example.com' }; publicStateSha256 = ('F' * 64)
                outcome = 'Passed'; handoffSha256 = $richTmpl.handoffSha; receiverWorkspace = 'C:\synthetic\receiver'
            }
            $runnerRep = @{
                schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
                cohortId = $cohortId; sample = $n; invocationId = $nonUiInv; runId = $valRunStr; runAttempt = $valAttStr
                outcome = 'success'; observedOutcome = 'success'; verificationOutcome = 'success'; diagnosticOnly = $false
                policyVersion = $PolicyVersion; acceptancePolicyVersion = $PolicyVersion
                cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
                executionSeconds = 150.0; ceilingSeconds = 660; observationSeconds = 660
            }
            $s = [ordered]@{
                number = $n; jobId = $baseJobId + ($n * 10); runnerId = $baseJobId + ($n * 10) + 5000; invocationId = $nonUiInv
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
                evidence = @{ state = 'available'; artifactId = $baseJobId + ($n * 10) + 1; digest = 'sha256:' + ('3' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                rich = [ordered]@{
                    validation = 'success'; seriesKey = $null; handoff = $handoff; receipt = $receipt
                    prefix = [ordered]@{
                        jobId = $baseJobId + ($n * 10) + 2; jobName = "Rich cohort prefix ($n)"; runnerId = $baseJobId + ($n * 10) + 5002
                        invocationId = $prefixReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                        report = $prefixReport; phasesMs = $prefixPhases
                        notes = @{ 'normal-executable' = $noteNormal; 'background-export' = $noteBg }
                        profile = $prefixProf; lifecycle = $lifecycle
                        evidence = @{ state = 'available'; artifactId = $baseJobId + ($n * 10) + 3; digest = 'sha256:' + ('4' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                    }
                    tail = [ordered]@{
                        jobId = $baseJobId + ($n * 10) + 4; jobName = "Rich cohort tail ($n)"; runnerId = $baseJobId + ($n * 10) + 5004
                        invocationId = $tailReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                        report = $tailReport; phasesMs = $tailPhases; notes = @{}; profile = $tailProf; lifecycle = $null
                        evidence = @{ state = 'available'; artifactId = $baseJobId + ($n * 10) + 5; digest = 'sha256:' + ('5' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                    }
                    union = [ordered]@{
                        jobId = $baseJobId + ($n * 10) + 6; jobName = "Rich cohort union ($n)"; runnerId = $baseJobId + ($n * 10) + 5006
                        invocationId = $unionReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                        report = $unionReport; phasesMs = @{}; notes = @{}; profile = $null; lifecycle = $null
                        evidence = @{ state = 'available'; artifactId = $baseJobId + ($n * 10) + 7; digest = 'sha256:' + ('6' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                    }
                }
            }
            $s.rich.seriesKey = Get-RichCohortSeriesKey $s $PolicyVersion
            $samples += $s
        }
        $metrics = Get-NonUiCohortMetrics $samples
        $rec = [ordered]@{
            schemaVersion = 2; recordType = 'performance-cohort'; repository = 'geevensingh/org-explorer'
            revision = $Revision; cohortId = $cohortId; cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
            ciRevision = $Revision; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt
            controllerRevision = $Revision; observedAt = '2026-12-01T10:20:00Z'
            jobOutcomes = @(); collectionStatus = 'in_progress'; collectionOutcome = 'unavailable'
            authority = 'trusted-main-push'; mode = 'automatic-baseline'; promotion = if ($Eligibility -ceq 'eligible') { 'eligible-after-comparison' } else { 'retained' }
            richScaleAcceptance = 'complete'; policyVersion = $PolicyVersion; effectivePolicyVersion = $PolicyVersion
            sourcePolicyVersion = $PolicyVersion; sourcePolicyRevision = $Revision; sourcePolicyCompatible = $true
            mainRevision = $MainRev; bootstrapRevision = $BootstrapRev; testPolicy = $null
            samples = $samples; reliability = [ordered]@{ attempts = $SampleCount; success = $SampleCount; failure = 0; incomplete = 0; cancelled = 0; skipped = 0 }
            validation = 'success'; timingHealth = $TimingHealth; eligibility = $Eligibility
            metrics = $metrics; extraSamples = @($ExtraSamples); requestedSamples = $SampleCount; unexpectedExecutions = $false
            reference = $null; historySnapshot = $HistoryTip; historyDiagnostics = @()
        }
        Set-TimingPolicyEvaluation $rec $null $HistoryTip -PolicyVersion $PolicyVersion
        $rec.timingHealth = $rec.timingEvaluation.health
        $rec.eligibility = $rec.timingEvaluation.eligibility
        $rec.extraSamples = @($rec.timingEvaluation.additionalSamples)
        $rec.promotion = if ($rec.eligibility -ceq 'eligible') { 'eligible-after-comparison' } else { 'retained' }
        return $rec
    }

    # Note: RichScaleCohort.ps1's Get-RichTypingVersion calls Get-SourceTimingPolicyVersion -Hosted;
    # set the cache for $revA so pure offline unit fixture doesn't touch external gh.
    $script:RichTypingVersions[$revA] = 'rich-note-original-v1'
    $s3History = Open-HealthHistory (Join-Path $fixture 's3-history.git') $remote -AllowLocalFixture -RecordTypes $allTypes
    $bootstrapRec = @{
        schemaVersion = 1; recordType = 'timing-bootstrap'; repository = 'geevensingh/org-explorer'
        authority = 'trusted-main-push'; revision = $revA; policyVersion = 'ci-timing-v5'
        mainRevision = $revA; observedAt = '2026-12-01T09:59:00Z'
    }
    $planRec = [ordered]@{
        schemaVersion = 2; recordType = 'timing-plan'; repository = 'geevensingh/org-explorer'
        revision = $revA; ciRevision = $revA; ciRunId = '420'; ciRunAttempt = '2'
        cohortId = "$revA-900-1"; cohortRunId = '900'; cohortRunAttempt = '1'
        samples = @(1, 2, 3); mode = 'automatic-baseline'; promotion = 'disabled'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        collect = $true; reason = 'New qualifying observation'
        bootstrapRevision = $revA; mainRevision = $revA; historySnapshot = $null
        observedAt = '2026-12-01T09:59:30Z'
    }
    $cohortRec = New-SyntheticCohortRecord -Revision $revA -CiRunId 420 -CiRunAttempt 2 `
        -ValidationRunId 900 -ValidationRunAttempt 1 -BootstrapRev $revA -MainRev $revA -HistoryTip $null
    $decisionRec = @{
        schemaVersion = 1; recordType = 'timing-decision'; repository = 'geevensingh/org-explorer'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        revision = $revA; cohortRunId = '900'; cohortRunAttempt = '1'; cohort = $cohortRec
    }
    $cohortCommit = Publish-HealthRecords $s3History @($bootstrapRec, $planRec, $decisionRec, $cohortRec)
    Assert ($cohortCommit -cmatch '^[0-9a-f]{40}\z') 'ci-timing-v5 timing-bootstrap, timing-plan, timing-decision and performance-cohort could not publish to ci-health-data.'

    $qualRecord = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
        -CohortRecord $cohortRec -CohortDecisionRecord $decisionRec -CohortCommit $cohortCommit `
        -Collection $collection -ControllerRevision $revA -Authority 'trusted-main-push' `
        -MainRevision $revA -BootstrapRevision $revA -HistorySnapshot $cohortCommit
    Assert ($qualRecord.recordType -ceq 'main-qualification' -and $qualRecord.authoritative -eq $true -and
        $qualRecord.productionQualified -eq $true -and $qualRecord.verdict -ceq 'qualified' -and
        $qualRecord.cohort.timingHealth -ceq 'unbaselined' -and $qualRecord.cohort.comparisonState -ceq 'unbaselined' -and
        $qualRecord.lowerTierCi.hasReusedWorkers -eq $true -and $qualRecord.higherTierGraph.countedAsCohortSample -eq $false -and
        $qualRecord.evidenceDigests.qualificationPayloadSha256 -cmatch '^[0-9a-f]{64}\z') `
        'Built main-qualification record missed required authoritative provenance or honest unbaselined comparison state.'

    $qualCommit = Publish-HealthRecord $s3History $qualRecord
    Assert ($qualCommit -cmatch '^[0-9a-f]{40}\z') 'Durable main-qualification record failed to publish to ci-health-data.'
    $expectedPath = "qualifications/$revA/900/1.json"
    $gitBlob = (& git "--git-dir=$remote" rev-parse "refs/heads/ci-health-data:$expectedPath").Trim()
    Assert ($LASTEXITCODE -eq 0 -and $gitBlob -cmatch '^[0-9a-f]{40}\z') 'Qualification record was not durably stored at its separate ci-health-data namespace.'

    # Re-open history cleanly and verify Get-MainQualificationRecord + Assert-MainQualificationProof (offline and live!).
    $reopened = Open-HealthHistory (Join-Path $fixture 's3-reopen.git') $remote -AllowLocalFixture -RecordTypes $allTypes
    $loadedQual = Get-MainQualificationRecord -History $reopened -Revision $revA -ValidationRunId 900 -ValidationRunAttempt 1
    Assert ($null -ne $loadedQual -and $loadedQual.evidenceDigests.qualificationPayloadSha256 -ceq $qualRecord.evidenceDigests.qualificationPayloadSha256) `
        'Get-MainQualificationRecord failed to retrieve durable record from ci-health-data.'
    $offlineVerified = Assert-MainQualificationProof -ExpectedRevision $revA -History $reopened -ValidationRunId 900 -ValidationRunAttempt 1 `
        -GitDirectory $remote -OfflineHistoryOnly
    Assert ($offlineVerified.productionQualified -eq $true -and $offlineVerified.revision -ceq $revA) `
        'Offline durable qualification proof failed on valid ci-health-data record.'

    # Live source cross-check (both CI run and Main validation run completed/success).
    $liveCiState = New-LowerTierCiFixture -Revision $revA -CiRunId 420 -ConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1)
    $liveMvLatest = @{
        id = 900; run_attempt = 1; head_sha = $revA; event = 'workflow_run'
        path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $liveMvAttempt = $liveMvLatest.Clone()
    $liveMvJobs = @(
        @{ id = 90001; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = 8100; runner_id = 9100; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = 90002; name = 'decision'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = 90003; name = 'Main validation qualification'; status = 'completed'; conclusion = 'success'; steps = @() }
    )
    foreach ($s in $cohortRec.samples) {
        $liveMvJobs += @(
            @{ id = $s.jobId; runner_id = $s.runnerId; name = "rich-sample-$($s.number) / Non-UI cohort sample ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.prefix.jobId; runner_id = $s.rich.prefix.runnerId; name = "rich-sample-$($s.number) / Rich cohort prefix ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.tail.jobId; runner_id = $s.rich.tail.runnerId; name = "rich-sample-$($s.number) / Rich cohort tail ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.union.jobId; runner_id = $s.rich.union.runnerId; name = "rich-sample-$($s.number) / Rich cohort union ($($s.number))"; status = 'completed'; conclusion = 'success' }
        )
    }
    function Invoke-LiveProof([Collections.IDictionary]$CiStateOverride = $liveCiState, [Collections.IDictionary]$MvLatestOverride = $liveMvLatest,
        [Collections.IDictionary]$MvAttemptOverride = $liveMvAttempt, [object[]]$MvJobsOverride = $liveMvJobs,
        [Collections.IDictionary]$CandidateRec = $null, [string]$ExpRev = $revA, [switch]$AllowDiag, [switch]$UseGitPolicies) {
        $api = {
            param($Endpoint, $Paginate)
            if ($Endpoint -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') { return $remoteTreeCache[$Matches.rev] }
            if ($Endpoint -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') { return $remoteBlobCache[$Matches.sha] }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/420') { return $CiStateOverride.latestRun }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/420/attempts/2') { return $CiStateOverride.runAttempt }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/420/attempts/2/jobs?per_page=100') {
                return @(@{ total_count = $CiStateOverride.jobs.Count; jobs = $CiStateOverride.jobs })
            }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/900') { return $MvLatestOverride }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/900/attempts/1') { return $MvAttemptOverride }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/900/attempts/1/jobs?per_page=100') {
                return @(@{ total_count = $MvJobsOverride.Count; jobs = $MvJobsOverride })
            }
            throw "Unexpected live proof API call: $Endpoint"
        }
        $argsMap = @{
            ExpectedRevision = $ExpRev; History = $reopened; ValidationRunId = 900; ValidationRunAttempt = 1
            ReadApi = $api; AllowDiagnostic = $AllowDiag
        }
        if ($UseGitPolicies) { $argsMap.GitDirectory = $remote }
        if ($null -ne $CandidateRec) { $argsMap.CandidateRecord = $CandidateRec }
        return Assert-MainQualificationProof @argsMap
    }

    $liveVerified = Invoke-LiveProof -UseGitPolicies
    Assert ($liveVerified.productionQualified -eq $true -and $liveVerified.verdict -ceq 'qualified') 'Valid live qualification proof was rejected.'

    # Diagnostic record isolation (nightly + manual): rejected for authoritative qualification and ci-health-data, allowed with -AllowDiagnostic for rehearsal!
    foreach ($diagAuthority in @('diagnostic-nightly', 'diagnostic-manual')) {
        $diagCollection = $collection.Clone()
        $diagCollection.event = if ($diagAuthority -ceq 'diagnostic-nightly') { 'schedule' } else { 'workflow_dispatch' }
        $diagRec = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
            -CohortRecord $cohortRec -CohortDecisionRecord $decisionRec -CohortCommit $null `
            -Collection $diagCollection -ControllerRevision $revA -Authority $diagAuthority
        Assert ($diagRec.recordType -ceq 'diagnostic-validation' -and !$diagRec.authoritative -and
            !$diagRec.productionQualified -and !$diagRec.referenceEligible) `
            "Diagnostic $diagAuthority record acquired production or reference authority."
        Assert-Rejected { $null = Publish-HealthRecord $reopened $diagRec } "publishing $diagAuthority to ci-health-data"
        Assert-Rejected { Assert-MainQualificationRecord -Record $diagRec } "authoritative validation of $diagAuthority"
        Assert-Rejected { $null = Invoke-LiveProof -CandidateRec $diagRec } "authoritative proof with $diagAuthority"
        $diagLive = $liveMvLatest.Clone(); $diagLive.event = $diagCollection.event
        $diagVerified = Invoke-LiveProof -MvLatestOverride $diagLive -MvAttemptOverride $diagLive -CandidateRec $diagRec -AllowDiag
        Assert (!$diagVerified.productionQualified -and !$diagVerified.authoritative -and $diagVerified.authority -ceq $diagAuthority) `
            "Diagnostic $diagAuthority rehearsal verification lost non-publishing isolation."
    }

    # Read-only diagnostic controller job names (non-main main-validation.yml & ci.yml bridge) accepted ONLY in diagnostic mode;
    # authoritative trusted-main-push STILL requires plan + decision + Main validation qualification on main-validation.yml!
    $diagRoJobs = @(
        @{ id = 9101; name = 'Diagnostic validation / plan-diagnostic'; status = 'completed'; conclusion = 'success' },
        @{ id = $verifiedGraph.jobId; name = 'Diagnostic validation / Higher-tier graph correctness'; status = 'completed'; conclusion = 'success' },
        @{ id = 9103; name = 'Diagnostic validation / decision-diagnostic'; status = 'completed'; conclusion = 'success' },
        @{ id = 9104; name = 'Diagnostic validation / Main validation diagnostic qualification'; status = 'completed'; conclusion = 'success' }
    )
    foreach ($s in $qualRecord.cohort.samples) {
        $diagRoJobs += @(
            @{ id = $s.nonUi.jobId; name = "Diagnostic validation / rich-sample-$($s.number) / Non-UI cohort sample ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.prefix.jobId; name = "Diagnostic validation / rich-sample-$($s.number) / Rich cohort prefix ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.tail.jobId; name = "Diagnostic validation / rich-sample-$($s.number) / Rich cohort tail ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.union.jobId; name = "Diagnostic validation / rich-sample-$($s.number) / Rich cohort union ($($s.number))"; status = 'completed'; conclusion = 'success' }
        )
    }
    $diagRoColl = $collection.Clone(); $diagRoColl.event = 'workflow_dispatch'
    $diagRoRec = New-MainQualificationRecord -LowerTierCi $null -HigherTierGraph $verifiedGraph `
        -CohortRecord $cohortRec -CohortDecisionRecord $decisionRec -CohortCommit $null `
        -Collection $diagRoColl -ControllerRevision $revA -Authority 'diagnostic-manual' -SourcePolicies $accepted.sourcePolicies -SourceBranch 'feature/diag'
    $diagRoLive = $liveMvLatest.Clone(); $diagRoLive.event = 'workflow_dispatch'
    $diagRoVerified = Invoke-LiveProof -MvLatestOverride $diagRoLive -MvAttemptOverride $diagRoLive -MvJobsOverride $diagRoJobs -CandidateRec $diagRoRec -AllowDiag
    Assert (!$diagRoVerified.productionQualified -and $diagRoVerified.authority -ceq 'diagnostic-manual') `
        'Read-only diagnostic controller jobs (plan-diagnostic/decision-diagnostic/Main validation diagnostic qualification) were not recognized in diagnostic mode.'
    # Same read-only diagnostic jobs MUST be rejected for authoritative trusted-main-push!
    Assert-Rejected { $null = Invoke-LiveProof -MvJobsOverride $diagRoJobs } 'diagnostic controller job names for authoritative trusted-main-push'

    # Read-only ci.yml bridge diagnostic run (with authenticated referenced_workflows -> main-validation-diagnostic.yml) passes diagnostic mode,
    # while ci.yml WITHOUT referenced_workflows is rejected!
    $ciBridgeColl = $collection.Clone(); $ciBridgeColl.event = 'workflow_dispatch'; $ciBridgeColl.path = '.github/workflows/ci.yml'
    $ciBridgeColl.referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/main-validation-diagnostic.yml@$revA"; sha = $revA })
    $ciBridgeRec = New-MainQualificationRecord -LowerTierCi $null -HigherTierGraph $verifiedGraph `
        -CohortRecord $cohortRec -CohortDecisionRecord $decisionRec -CohortCommit $null `
        -Collection $ciBridgeColl -ControllerRevision $revA -Authority 'diagnostic-manual' -SourcePolicies $accepted.sourcePolicies -SourceBranch 'feature/diag'
    $ciBridgeJobs = @($diagRoJobs | ForEach-Object {
        $c = $_.Clone(); $c.name = $c.name -replace '^Diagnostic validation / ', 'Optional manual scale verification / '; $c
    }) + @(@{ id = 9199; name = 'Core and view models'; status = 'completed'; conclusion = 'success' })
    $ciBridgeLive = $liveMvLatest.Clone(); $ciBridgeLive.event = 'workflow_dispatch'; $ciBridgeLive.path = '.github/workflows/ci.yml'
    $ciBridgeLive.referenced_workflows = $ciBridgeColl.referenced_workflows
    $ciBridgeVerified = Invoke-LiveProof -MvLatestOverride $ciBridgeLive -MvAttemptOverride $ciBridgeLive -MvJobsOverride $ciBridgeJobs -CandidateRec $ciBridgeRec -AllowDiag
    Assert (!$ciBridgeVerified.productionQualified -and $ciBridgeVerified.higherTierValidation.workflowPath -ceq '.github/workflows/ci.yml') `
        'ci.yml read-only bridge diagnostic run with main-validation-diagnostic.yml reference was not verified.'
    $spoofedCiLive = $ciBridgeLive.Clone(); $spoofedCiLive.referenced_workflows = @()
    Assert-Rejected { $null = Invoke-LiveProof -MvLatestOverride $spoofedCiLive -MvAttemptOverride $spoofedCiLive -MvJobsOverride $ciBridgeJobs -CandidateRec $ciBridgeRec -AllowDiag } `
        'ci.yml run lacking main-validation-diagnostic.yml referenced_workflows'

    # Reject forged / candidate-supplied JSON not matching durable ci-health-data.
    $forged = Copy-FixtureValue $qualRecord
    $forged.issuedAt = '2026-12-01T11:59:59Z'
    $forged.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $forged
    Assert-Rejected { $null = Invoke-LiveProof -CandidateRec $forged } 'forged candidate-supplied JSON differing from ci-health-data'

    # Reject stale/mismatched revision.
    Assert-Rejected { $null = Invoke-LiveProof -ExpRev $v1Rev } 'mismatched/stale revision'

    # Reject tampered payload digest, reused lower-tier jobId colliding with cohort sample, partial workers, misrepresented green health, and counted graph test.
    foreach ($tamper in @(
        @{ name = 'bad-digest'; change = { param($r) $r.issuedAt = '2026-12-01T12:00:00Z' } },
        @{ name = 'missing-ci-worker'; change = { param($r) $r.lowerTierCi.workers = @($r.lowerTierCi.workers | Select-Object -First 5); $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'ci-worker-cohort-eligible'; change = { param($r) $r.lowerTierCi.workers[0].cohortSampleEligible = $true; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'ci-job-reused-as-cohort-sample'; change = { param($r) $r.cohort.samples[0].nonUi.jobId = $r.lowerTierCi.workers[0].effectiveJobId; $r.evidenceDigests.samplesSummarySha256 = Get-CanonicalJsonSha256Lower $r.cohort.samples; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'graph-counted-as-cohort'; change = { param($r) $r.higherTierGraph.countedAsCohortSample = $true; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'graph-failed'; change = { param($r) $r.higherTierGraph.outcome = 'failure'; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'two-sample-partial-cohort'; change = { param($r) $r.cohort.samples = @($r.cohort.samples | Select-Object -First 2); $r.cohort.sampleCount = 2; $r.cohort.reliability.attempts = 2; $r.cohort.reliability.success = 2; $r.evidenceDigests.samplesSummarySha256 = Get-CanonicalJsonSha256Lower $r.cohort.samples; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'unbaselined-disguised-as-green'; change = { param($r) $r.cohort.timingHealth = 'unbaselined'; $r.cohort.comparisonState = 'compared-green'; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'cohort-blocking'; change = { param($r) $r.cohort.blocking = $true; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } },
        @{ name = 'same-ci-and-validation-run-id'; change = { param($r) $r.lowerTierCi.runId = '900'; $r.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $r } }
    )) {
        $copy = Copy-FixtureValue $qualRecord
        & $tamper.change $copy
        Assert-Rejected { Assert-MainQualificationRecord -Record $copy } "tampered record: $($tamper.name)"
    }

    # Reject records contradicted by a currently failing source execution!
    $failingCiLatest = New-LowerTierCiFixture -Revision $revA -CiRunId 420 -ConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1)
    $failingCiLatest.latestRun.run_attempt = 3; $failingCiLatest.latestRun.conclusion = 'failure'
    Assert-Rejected { $null = Invoke-LiveProof -CiStateOverride $failingCiLatest } 'record contradicted by currently failing lower-tier CI rerun'

    $failingMvLatest = $liveMvLatest.Clone(); $failingMvLatest.conclusion = 'failure'
    Assert-Rejected { $null = Invoke-LiveProof -MvLatestOverride $failingMvLatest } 'record contradicted by currently failing Main validation run'

    $failingMvJobs = @($liveMvJobs | ForEach-Object { $_.Clone() })
    $failingMvJobs[1].conclusion = 'failure'
    Assert-Rejected { $null = Invoke-LiveProof -MvJobsOverride $failingMvJobs } 'record contradicted by failed higher-tier graph job'

    $unexpectedSample4Jobs = @($liveMvJobs) + @(@{ id = 99401; name = 'rich-sample-4 / Non-UI cohort sample (4)'; status = 'completed'; conclusion = 'success' })
    Assert-Rejected { $null = Invoke-LiveProof -MvJobsOverride $unexpectedSample4Jobs } 'record contradicted by unexpected unrequested sample 4 execution'

    # Reject candidate-supplied JSON without durable ci-health-data history.
    Assert-Rejected {
        $null = Assert-MainQualificationProof -ExpectedRevision $revA -CandidateRecord $qualRecord -GitDirectory $remote -OfflineHistoryOnly
    } 'candidate-supplied JSON without durable ci-health-data history'

    # Reject ci-health-data whose linked performance-cohort was tampered after qualification.
    $tamperedRemote = Join-Path $fixture 'tampered-history.git'
    Copy-Item -LiteralPath $remote -Destination $tamperedRemote -Recurse
    Set-FixtureTamperedCohortInBareRemote -BareRemote $tamperedRemote -CohortRelativePath "rich-scale-cohorts/$revA/900/1.json" `
        -Mutate { param($c) $c.observedAt = '2026-12-01T10:20:01Z' }
    Assert-Rejected {
        $null = Open-HealthHistory (Join-Path $fixture 'tampered-reader.git') $tamperedRemote -AllowLocalFixture -RecordTypes $allTypes
    } 'tampered performance-cohort diverging from durable qualification'

    # Fast direct qualification checks for nonblocking inconclusive comparison, serious-regression blocking,
    # failed cohort blocking, and 4th/5th extension completeness (covered in both -CoreSmoke and full runs).
    $inconclusiveCohort = Copy-FixtureValue $cohortRec
    $inconclusiveCohort.timingHealth = 'inconclusive'; $inconclusiveCohort.eligibility = 'inconclusive'
    $inconclusiveCohort.timingEvaluation.health = 'inconclusive'; $inconclusiveCohort.timingEvaluation.eligibility = 'inconclusive'
    $inconclusiveCohort.timingEvaluation.blocking = $false
    $inconclusiveQual = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
        -CohortRecord $inconclusiveCohort -CohortDecisionRecord $decisionRec -CohortCommit $cohortCommit `
        -Collection $collection -ControllerRevision $revA -Authority 'trusted-main-push' `
        -MainRevision $revA -BootstrapRevision $revA -HistorySnapshot $cohortCommit
    Assert ($inconclusiveQual.productionQualified -eq $true -and $inconclusiveQual.cohort.timingHealth -ceq 'inconclusive' -and
        $inconclusiveQual.cohort.comparisonState -ceq 'inconclusive' -and !$inconclusiveQual.referenceEligible) `
        'Nonblocking inconclusive comparison did not qualify visibly without claiming healthy/reference eligibility.'

    $seriousCohort = Copy-FixtureValue $cohortRec
    $seriousCohort.timingHealth = 'red'; $seriousCohort.eligibility = 'rejected'; $seriousCohort.timingEvaluation.blocking = $true
    Assert-Rejected {
        $null = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
            -CohortRecord $seriousCohort -CohortDecisionRecord $decisionRec -CohortCommit $cohortCommit `
            -Collection $collection -ControllerRevision $revA -Authority 'trusted-main-push' `
            -MainRevision $revA -BootstrapRevision $revA -HistorySnapshot $cohortCommit
    } 'serious-regression blocking cohort'

    $failedCohort = Copy-FixtureValue $cohortRec
    $failedCohort.validation = 'rejected'; $failedCohort.richScaleAcceptance = 'rejected'; $failedCohort.timingEvaluation.blocking = $true
    Assert-Rejected {
        $null = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
            -CohortRecord $failedCohort -CohortDecisionRecord $decisionRec -CohortCommit $cohortCommit `
            -Collection $collection -ControllerRevision $revA -Authority 'trusted-main-push' `
            -MainRevision $revA -BootstrapRevision $revA -HistorySnapshot $cohortCommit
    } 'failed cohort'

    $extendPendingDecision = Copy-FixtureValue $decisionRec
    $extendPendingDecision.cohort.extraSamples = @(4, 5)
    Assert-Rejected {
        $null = New-MainQualificationRecord -LowerTierCi $accepted -HigherTierGraph $verifiedGraph `
            -CohortRecord $cohortRec -CohortDecisionRecord $extendPendingDecision -CohortCommit $cohortCommit `
            -Collection $collection -ControllerRevision $revA -Authority 'trusted-main-push' `
            -MainRevision $revA -BootstrapRevision $revA -HistorySnapshot $cohortCommit
    } '3-sample qualification when decision requested samples 4 and 5'

    Write-Host "PASS: Main validation Slice 3 ($checks checks)."

    # --- Slice 4: Unified Main validation workflow contract & end-to-end Invoke-MainValidation.ps1 orchestration ---
    $workflowPath = Join-Path $root '.github\workflows\main-validation.yml'
    Assert (Test-Path -LiteralPath $workflowPath -PathType Leaf) 'Missing unified .github/workflows/main-validation.yml workflow.'
    $workflowText = Get-Content -LiteralPath $workflowPath -Raw
    foreach ($required in @(
        'name: Main validation',
        'workflows: [Continuous integration]',
        'types: [completed]',
        'branches: [main]',
        'schedule:',
        'workflow_dispatch:',
        'github.event.workflow_run.event == ''push''',
        'github.event.workflow_run.head_branch == ''main''',
        'github.event.workflow_run.head_repository.full_name == github.repository',
        'github.repository == ''geevensingh/org-explorer''',
        'github.event.workflow_run.conclusion == ''success''',
        'Higher-tier graph correctness',
        'Run-HigherTierGraph.ps1',
        'higher-tier-graph-${{ needs.plan.outputs.candidate_revision }}-${{ github.run_id }}-${{ github.run_attempt }}',
        'uses: ./.github/workflows/rich-cohort-sample.yml',
        'Invoke-MainValidation.ps1 @planArgs',
        'Invoke-MainValidation.ps1 @decArgs',
        'Invoke-MainValidation.ps1 @qualArgs',
        'Invoke-MainValidation.ps1 -Stage Release',
        'Main validation qualification',
        "ApprovedPolicyVersion = 'ci-timing-v5'"
    )) {
        Assert ($workflowText.Contains($required)) "Unified Main validation workflow missing required contract: $required"
    }
    Assert ($workflowText -notmatch '(?m)^concurrency:') `
        'Main validation workflow must rely on explicit durable queueing rather than a workflow-level concurrency group.'
    if ($workflowText -match '(?m)^  (pull_request|push):' -or
        $workflowText -match '(?m)^\s+paths(?:-ignore)?:' -or
        $workflowText -match '(?i)cancel-in-progress:\s*true|--force|--clobber|secrets:\s*inherit') {
        throw 'Main validation workflow has forbidden PR/push/paths-ignore trigger, cancellation or force/secret inheritance.'
    }
    $graphJobBlock = [regex]::Match($workflowText, '(?ms)^  higher-tier-graph:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
    Assert ($graphJobBlock -and !$graphJobBlock.Contains('contents: write') -and $graphJobBlock.Contains('if-no-files-found: error')) `
        'Higher-tier graph job must be read-only and fail on missing evidence.'
    foreach ($sampleNum in 1..5) {
        $sampleJobBlock = [regex]::Match($workflowText, "(?ms)^  rich-sample-${sampleNum}:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
        Assert ($sampleJobBlock -and $sampleJobBlock.Contains('uses: ./.github/workflows/rich-cohort-sample.yml') -and
            $sampleJobBlock.Contains("sample: $sampleNum") -and !$sampleJobBlock.Contains('contents: write')) `
            "Main validation rich-sample-$sampleNum must reuse rich-cohort-sample.yml without write permissions."
        if ($sampleNum -ge 4) {
            Assert ($sampleJobBlock.Contains("needs.decision.outputs.extend == 'true'")) `
                "Main validation rich-sample-$sampleNum must run only when policy requests extension."
        }
    }

    # End-to-end isolated Git + controlled gh boundary orchestration via Invoke-MainValidation.ps1!
    $e2eRemote = Join-Path $fixture 'e2e-remote.git'
    $e2eSource = Join-Path $fixture 'e2e-source'
    $script:e2eCommitCounter = 0
    function Add-E2eBareMainCommit([string]$BareRepo, [string]$Message, [string]$FileName = 'README.md') {
        $script:e2eCommitCounter++
        $parent = (& git "--git-dir=$BareRepo" rev-parse --verify refs/heads/main 2>$null)
        $hasParent = ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($parent))
        $ts = 1796119100 + $script:e2eCommitCounter
        $sb = [Text.StringBuilder]::new()
        $null = $sb.Append("commit refs/heads/main`nauthor Fixture <fixture@example.invalid> $ts +0000`ncommitter Fixture <fixture@example.invalid> $ts +0000`n")
        $null = $sb.Append((Format-FixtureFastImportData $Message))
        if ($hasParent) { $null = $sb.Append("from $($parent.Trim())`n") }
        $null = $sb.Append("M 100644 inline $FileName`n" + (Format-FixtureFastImportData "$Message $([guid]::NewGuid().ToString('N'))"))
        $null = $sb.Append("done`n")
        Invoke-FixtureFastImport $BareRepo $sb.ToString()
        return (& git "--git-dir=$BareRepo" rev-parse refs/heads/main).Trim()
    }
    function Add-E2eMainCommit([string]$Message, [string]$FileName = 'README.md') {
        "$Message $([guid]::NewGuid().ToString('N'))" | Set-Content (Join-Path $e2eSource $FileName)
        $null = Invoke-FixtureGit $e2eSource @('add', '.')
        $null = Invoke-FixtureGit $e2eSource @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', $Message)
        $null = Invoke-FixtureGit $e2eSource @('push', '--quiet', 'origin', 'main')
        return Invoke-FixtureGit $e2eSource @('rev-parse', 'HEAD')
    }

    $global:MvE2e = @{
        remote = $null
        ciRuns = @{}
        mvRuns = @{}
        evidenceByName = @{}
        evidenceById = @{}
        treeCache = @{}
        blobCache = @{}
    }

    function gh {
        $global:LASTEXITCODE = 0
        if ($args[0] -ceq 'run' -and $args[1] -ceq 'download') {
            $name = $args[[Array]::IndexOf($args, '--name') + 1]
            $dest = $args[[Array]::IndexOf($args, '--dir') + 1]
            if (!$global:MvE2e.evidenceByName.ContainsKey($name)) { throw "Missing fixture download by name: $name" }
            Copy-Item -LiteralPath $global:MvE2e.evidenceByName[$name] -Destination $dest -Recurse
            return
        }
        $ep = $args[1]
        if ($ep -cmatch '/git/trees/(?<rev>[0-9a-f]{40})\?recursive=1$') {
            $revKey = $Matches.rev
            if (!$global:MvE2e.treeCache.ContainsKey($revKey)) {
                $lines = @(& git "--git-dir=$($global:MvE2e.remote)" ls-tree -r $revKey -- eng)
                if ($LASTEXITCODE -ne 0) { throw "Fixture tree lookup failed for $revKey" }
                $tree = @()
                foreach ($line in $lines) {
                    if ($line -cmatch '^100644 blob (?<sha>[0-9a-f]{40})\t(?<path>.+)$') {
                        $tree += @{ path = $Matches.path; type = 'blob'; sha = $Matches.sha }
                    }
                }
                $global:MvE2e.treeCache[$revKey] = (@{ truncated = $false; tree = $tree } | ConvertTo-Json -Depth 10)
            }
            $global:MvE2e.treeCache[$revKey]; return
        }
        if ($ep -cmatch '/git/blobs/(?<sha>[0-9a-f]{40})$') {
            $shaKey = $Matches.sha
            if (!$global:MvE2e.blobCache.ContainsKey($shaKey)) {
                $text = (& git "--git-dir=$($global:MvE2e.remote)" cat-file blob $shaKey) -join "`n"
                if ($LASTEXITCODE -ne 0) { throw "Fixture blob lookup failed for $shaKey" }
                $global:MvE2e.blobCache[$shaKey] = (@{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } | ConvertTo-Json)
            }
            $global:MvE2e.blobCache[$shaKey]; return
        }
        if ($ep -cmatch '/actions/runs\?status=(in_progress|queued|waiting)(&per_page=100)?$') {
            @{ total_count = 0; workflow_runs = @() } | ConvertTo-Json -Depth 10; return
        }
        if ($ep -cmatch '/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)/jobs\?per_page=100$') {
            $key = "$($Matches.id)-$($Matches.att)"
            if ($global:MvE2e.ciRuns.ContainsKey($key)) {
                ConvertTo-Json -InputObject @(@{ total_count = $global:MvE2e.ciRuns[$key].jobs.Count; jobs = $global:MvE2e.ciRuns[$key].jobs }) -Depth 10; return
            }
            if ($global:MvE2e.mvRuns.ContainsKey($key)) {
                $mv = $global:MvE2e.mvRuns[$key]
                $pages = if ($mv.ContainsKey('jobPages')) { $mv.jobPages } else { @(@{ total_count = $mv.jobs.Count; jobs = $mv.jobs }) }
                ConvertTo-Json -InputObject @($pages) -Depth 10; return
            }
        }
        if ($ep -cmatch '/actions/runs/(?<id>[0-9]+)/jobs\?per_page=100$') {
            $latestKey = @($global:MvE2e.ciRuns.Keys | Where-Object { $_.StartsWith("$($Matches.id)-") } | Sort-Object -Descending)[0]
            if ($latestKey) {
                ConvertTo-Json -InputObject @(@{ total_count = $global:MvE2e.ciRuns[$latestKey].jobs.Count; jobs = $global:MvE2e.ciRuns[$latestKey].jobs }) -Depth 10; return
            }
        }
        if ($ep -cmatch '/actions/runs/(?<id>[0-9]+)/artifacts\?per_page=100$') {
            $id = $Matches.id
            $ciMatch = @($global:MvE2e.ciRuns.Values | Where-Object { [string]$_.runAttempt.id -ceq $id })
            if ($ciMatch.Count) { ConvertTo-Json -InputObject @(@{ artifacts = $ciMatch[0].artifacts }) -Depth 10; return }
            $mvMatch = @($global:MvE2e.mvRuns.Values | Where-Object { [string]$_.run.id -ceq $id })
            if ($mvMatch.Count) { ConvertTo-Json -InputObject @(@{ artifacts = $mvMatch[0].artifacts }) -Depth 10; return }
        }
        if ($ep -cmatch '/actions/runs/(?<id>[0-9]+)/attempts/(?<att>[0-9]+)$') {
            $key = "$($Matches.id)-$($Matches.att)"
            if ($global:MvE2e.ciRuns.ContainsKey($key)) { $global:MvE2e.ciRuns[$key].runAttempt | ConvertTo-Json -Depth 10; return }
            if ($global:MvE2e.mvRuns.ContainsKey($key)) { $global:MvE2e.mvRuns[$key].run | ConvertTo-Json -Depth 10; return }
        }
        if ($ep -cmatch '/actions/runs/(?<id>[0-9]+)$') {
            $id = $Matches.id
            $ciMatch = @($global:MvE2e.ciRuns.Values | Where-Object { [string]$_.latestRun.id -ceq $id })
            if ($ciMatch.Count) { $ciMatch[0].latestRun | ConvertTo-Json -Depth 10; return }
            $mvMatch = @($global:MvE2e.mvRuns.Values | Where-Object { [string]$_.run.id -ceq $id })
            if ($mvMatch.Count) { $mvMatch[0].latestRun | ConvertTo-Json -Depth 10; return }
        }
        throw "Unexpected e2e gh call: $($args -join ' ')"
    }

    $e2eDownloadById = {
        param($Repository, $ArtifactId, $Destination)
        if (!$global:MvE2e.evidenceById.ContainsKey([string]$ArtifactId)) { throw "Missing fixture artifact ID: $ArtifactId" }
        Copy-Item -LiteralPath $global:MvE2e.evidenceById[[string]$ArtifactId] -Destination $Destination -Recurse
    }

    function Add-E2eSample(
        [string]$Revision, [long]$ValRunId, [int]$ValAttempt, [hashtable]$MvEntry,
        [int]$Number, [double]$Seconds, [double]$Latency, [bool]$FailedSample, [bool]$NullRichIdentity
    ) {
        $cohortId = "$Revision-$ValRunId-$ValAttempt"
        $sampleDir = Join-Path $fixture "e2e-s-$ValRunId-$Number"
        $nonUiDir = Join-Path $sampleDir 'non-ui'
        $inv = [guid]::NewGuid().ToString('N')
        $runDirName = "run-$inv"
        New-Item -ItemType Directory -Path (Join-Path $nonUiDir $runDirName) -Force | Out-Null
        $rep = @{
            schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
            cohortId = $cohortId; sample = $Number; invocationId = $inv; runId = [string]$ValRunId; runAttempt = [string]$ValAttempt
            filter = 'Category=Performance'; requiredTests = @($PerformanceTests)
            outcome = $(if ($FailedSample) { 'failure' } else { 'success' })
            observedOutcome = $(if ($FailedSample) { 'failure' } else { 'success' })
            verificationOutcome = $(if ($FailedSample) { 'failure' } else { 'success' })
            diagnosticOnly = $false; phase = 'finished'; trackedChanges = $false; untrackedChanges = $false
            ceilingSeconds = 660; observationSeconds = 660; executionSeconds = $Seconds; runDirectory = $runDirName
            policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
            cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
            startedAt = '2026-12-01T10:00:00Z'; completedAt = ([DateTimeOffset]'2026-12-01T10:00:00Z').AddSeconds($Seconds).ToString('O')
            steps = @(@{ name = 'restore'; seconds = 10; exitCode = 0 }, @{ name = 'test'; seconds = ($Seconds - 10); exitCode = $(if ($FailedSample) { 1 } else { 0 }) })
            configuration = @{ workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
                sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
                processors = 4; image = 'win25'; imageVersion = '20261116'; powershell = '7.6'
                setup = 'locked-restore;isolated-build;setup-and-cleanup-included' }
        }
        $rep | ConvertTo-Json -Depth 15 | Set-Content (Join-Path $nonUiDir 'result.json')
        Copy-Item -LiteralPath (Join-Path $nonUiDir 'result.json') -Destination (Join-Path $nonUiDir "$runDirName\result.json")
        $trxOutcome = if ($FailedSample) { 'Failed' } else { 'Passed' }
        $trxPassed = if ($FailedSample) { 0 } else { 1 }
        $trxFailed = if ($FailedSample) { 1 } else { 0 }
        @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results><UnitTestResult testName="$($PerformanceTests[0])" outcome="$trxOutcome" /></Results>
<ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="$trxPassed" failed="$trxFailed" notExecuted="0" /></ResultSummary>
</TestRun>
"@ | Set-Content (Join-Path $nonUiDir "$runDirName\result.trx")
        $log = @($NonUiCohortPhases | ForEach-Object { "SCALE BEGIN $_;"; "SCALE END $_; outcome=Passed; ms=10.0;" })
        $prof = @{ samplesMs = @($Latency) * 21; p95Ms = $Latency; budgetMs = 1000; percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' }
        $log += 'SCALE ORDINARY-PROFILE ' + ($prof | ConvertTo-Json -Compress)
        $log | Set-Content (Join-Path $nonUiDir "$runDirName\scale-measurements.log")

        $rich = New-UiScaleUnionFixture (Join-Path $sampleDir 'rich') $Revision ([string]$ValRunId) ([string]$ValAttempt) `
            -RunName ('run-' + [guid]::NewGuid().ToString('N')) -TailRunName ('run-' + [guid]::NewGuid().ToString('N')) `
            -TimingPolicyVersion ci-timing-v5 -TypingVersion rich-note-continuous-v2
        foreach ($worker in @('prefix', 'tail')) {
            $rPath = Join-Path $rich[$worker] 'result.json'
            $d = Get-Content $rPath -Raw | ConvertFrom-Json -AsHashtable -Depth 20
            $d.cohortId = $cohortId; $d.sample = $Number
            $d.executionSeconds = $Seconds; $d.startedAt = $rep.startedAt; $d.completedAt = $rep.completedAt
            if ($NullRichIdentity) { $d.configuration.display = $null; $d.configuration.native = $null }
            $d | ConvertTo-Json -Depth 20 | Set-Content $rPath
            $d | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $rich[$worker] "$($d.runDirectory)\result.json")
            $profPhase = if ($worker -ceq 'prefix') { 'background-export' } else { 'normal-executable' }
            $profScen = if ($worker -ceq 'prefix') { 'scale-mutation-save-prefix' } else { 'scale-mutation-delivery-tail' }
            $profFile = Join-Path $rich[$worker] "$($d.runDirectory)\$profScen-ui-sqlite-rich-profile-latency-$profPhase.json"
            $pObj = Get-Content $profFile -Raw | ConvertFrom-Json -AsHashtable -Depth 20
            $pObj.samplesMs = @($Latency) * 21; $pObj.p95Ms = $Latency; $pObj.goalMet = $Latency -le 1000
            $pObj | ConvertTo-Json -Depth 20 | Set-Content $profFile
            if ($worker -ceq 'prefix') {
                foreach ($np in @('normal-executable', 'background-export')) {
                    $nFile = Join-Path $rich.prefix "$($d.runDirectory)\scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$np.json"
                    $nObj = Get-Content $nFile -Raw | ConvertFrom-Json -AsHashtable -Depth 20
                    $nObj.localDurability.samplesMs = @($Latency) * 21
                    $nObj.localDurability.p95Ms = $Latency
                    $nObj.localDurability.goalMet = $Latency -le 1000
                    $nObj | ConvertTo-Json -Depth 20 | Set-Content $nFile
                }
            }
        }
        $rich.union = Join-Path $sampleDir 'union'
        & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
            -ExpectedRevision $Revision -RunId ([string]$ValRunId) -RunAttempt ([string]$ValAttempt) `
            -ResultsDirectory $rich.union -CohortId $cohortId -Sample $Number `
            -ExpectedPolicyVersion ci-timing-v5 -ExpectedTypingVersion rich-note-continuous-v2

        $base = [int]($ValRunId * 1000 + $Number * 20)
        foreach ($w in @('non-ui', 'prefix', 'tail', 'union')) {
            $idx = [array]::IndexOf(@('non-ui', 'prefix', 'tail', 'union'), $w)
            $artName = if ($w -ceq 'non-ui') { "non-ui-cohort-$cohortId-sample-$Number" } else { "rich-cohort-$cohortId-sample-$Number-$w" }
            $srcDir = if ($w -ceq 'non-ui') { $nonUiDir } else { $rich[$w] }
            $jobConc = if ($FailedSample -and $w -ceq 'non-ui') { 'failure' } else { 'success' }
            $global:MvE2e.evidenceByName[$artName] = $srcDir
            $global:MvE2e.evidenceById[[string]($base + 10 + $idx)] = $srcDir
            $MvEntry.jobs += @{
                id = $base + $idx; runner_id = $base + 500 + $idx; status = 'completed'; conclusion = $jobConc
                name = if ($w -ceq 'non-ui') { "rich-sample-$Number / Non-UI cohort sample ($Number)" } else { "rich-sample-$Number / Rich cohort $w ($Number)" }
            }
            $MvEntry.artifacts += @{
                id = $base + 10 + $idx; name = $artName; expired = $false
                expires_at = '2099-01-01T00:00:00Z'; digest = 'sha256:' + ('d' * 64)
                workflow_run = @{ id = $ValRunId; head_sha = $Revision; repository_id = 7; head_repository_id = 7 }
            }
        }
    }

    function Register-E2eScenario(
        [string]$Revision, [long]$CiRunId, [int]$CiAttempt, [int[]]$WorkerProducers,
        [long]$ValRunId, [int]$ValAttempt = 1, [AllowEmptyCollection()][double[]]$SampleSeconds = @(), [double[]]$SampleLatencies = @(495, 500, 505),
        [switch]$FailGraph, [int]$FailSampleNumber = 0, [switch]$NullRichIdentity
    ) {
        $ci = New-LowerTierCiFixture -Revision $Revision -CiRunId $CiRunId -ConsumingAttempt $CiAttempt -WorkerProducerAttempts $WorkerProducers
        $selArtId = [int]($CiRunId * 100 + 99)
        $ci.artifacts[0].id = $selArtId
        $selDir = Join-Path $fixture "e2e-sel-$CiRunId-$CiAttempt"
        New-Item -ItemType Directory -Path $selDir -Force | Out-Null
        $ci.selection | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $selDir 'selection.json') -Encoding utf8NoBOM
        $global:MvE2e.evidenceById[[string]$selArtId] = $selDir
        $global:MvE2e.ciRuns["$CiRunId-$CiAttempt"] = $ci

        $mvRun = @{
            id = $ValRunId; run_attempt = $ValAttempt; head_sha = $Revision; event = 'workflow_run'
            path = '.github/workflows/main-validation.yml'; status = 'in_progress'; conclusion = $null
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        $mvJobs = @(
            @{ id = [int]($ValRunId * 1000 + 1); name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() },
            @{ id = [int]($ValRunId * 1000 + 2); runner_id = [int]($ValRunId * 1000 + 502); name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = $(if ($FailGraph) { 'failure' } else { 'success' }); steps = @() },
            @{ id = [int]($ValRunId * 1000 + 3); name = 'decision'; status = 'completed'; conclusion = $(if ($FailSampleNumber -gt 0 -and $FailSampleNumber -le 3) { 'failure' } else { 'success' }); steps = @() },
            @{ id = [int]($ValRunId * 1000 + 4); name = 'Main validation qualification'; status = 'in_progress'; conclusion = $null; steps = @() }
        )
        $mvArtifacts = @()
        $graphEvLocal = New-HigherTierGraphEvidenceDir -Revision $Revision -ValidationRunId $ValRunId -ValidationRunAttempt $ValAttempt -Label "e2e-$ValRunId"
        $graphArtId = [int]($ValRunId * 1000 + 20)
        $graphArtName = "higher-tier-graph-$Revision-$ValRunId-$ValAttempt"
        $mvArtifacts += @{
            id = $graphArtId; name = $graphArtName; expired = $false; size_in_bytes = 4096
            digest = 'sha256:' + ('2' * 64)
            workflow_run = @{ id = $ValRunId; head_sha = $Revision; repository_id = 7; head_repository_id = 7 }
        }
        $global:MvE2e.evidenceById[[string]$graphArtId] = $graphEvLocal.directory
        $global:MvE2e.evidenceByName[$graphArtName] = $graphEvLocal.directory

        $mvEntry = @{ run = $mvRun; latestRun = $mvRun.Clone(); jobs = $mvJobs; artifacts = $mvArtifacts }
        $global:MvE2e.mvRuns["$ValRunId-$ValAttempt"] = $mvEntry

        for ($i = 0; $i -lt $SampleSeconds.Count; $i++) {
            $lat = if ($i -lt $SampleLatencies.Count) { $SampleLatencies[$i] } else { 500.0 }
            Add-E2eSample -Revision $Revision -ValRunId $ValRunId -ValAttempt $ValAttempt -MvEntry $mvEntry `
                -Number ($i + 1) -Seconds $SampleSeconds[$i] -Latency $lat -FailedSample ($FailSampleNumber -eq ($i + 1)) `
                -NullRichIdentity ([bool]$NullRichIdentity)
        }
        return @{ revision = $Revision; valRunId = $ValRunId; valAttempt = $ValAttempt; entry = $mvEntry; nullRich = [bool]$NullRichIdentity }
    }

    # Clean empty-history remote template (no prior cohorts) built via fast-import for Scenarios E, G, G2 (and A-F in full mode).
    $cleanTemplateRemote = Join-Path $fixture 'e2e-clean.git'
    & git init --bare --quiet -b main $cleanTemplateRemote
    $e2eBaseSb = [Text.StringBuilder]::new()
    $null = $e2eBaseSb.Append("commit refs/heads/main`nauthor Fixture <fixture@example.invalid> 1796119050 +0000`ncommitter Fixture <fixture@example.invalid> 1796119050 +0000`n")
    $null = $e2eBaseSb.Append((Format-FixtureFastImportData 'Main commit base'))
    foreach ($kv in @(
        @('eng/ci-acceptance-policy.json', '{"version":"ci-two-tier-v2"}'),
        @('eng/timing-policy.json', '{"version":"ci-timing-v5"}'),
        @('eng/core-timing-policy.json', '{"version":"core-goal-safety-v2"}'),
        @('eng/desktop-timing-policy.json', '{"version":"desktop-reading-safety-v2"}'),
        @('eng/high-resolution-timing-policy.json', '{"version":"high-resolution-headroom-v2"}'),
        @('eng/note-typing-policy.json', '{"version":"rich-note-continuous-v2"}'),
        @('base.md', 'Main commit base')
    )) {
        $null = $e2eBaseSb.Append("M 100644 inline $($kv[0])`n")
        $null = $e2eBaseSb.Append((Format-FixtureFastImportData $kv[1]))
    }
    $null = $e2eBaseSb.Append("done`n")
    Invoke-FixtureFastImport $cleanTemplateRemote $e2eBaseSb.ToString()
    $e2eRevBase = (& git "--git-dir=$cleanTemplateRemote" rev-parse refs/heads/main).Trim()

    function New-ClonedE2eRemote([string]$TemplateRemote, [string]$Tag) {
        $r = Join-Path $fixture "e2e-r-$Tag.git"
        Copy-Item -LiteralPath $TemplateRemote -Destination $r -Recurse
        $null = Invoke-FixtureGit $e2eSource @('remote', 'set-url', 'origin', $r)
        $global:MvE2e.remote = $r
        return $r
    }

    # Scenario E: Moved 10,001-Person higher-tier graph test FAILS -> samples skipped in workflow, blocks qualification!
    $remoteE = Join-Path $fixture 'e2e-r-E.git'
    Copy-Item -LiteralPath $cleanTemplateRemote -Destination $remoteE -Recurse
    $global:MvE2e.remote = $remoteE
    $e2eRevE = Add-E2eBareMainCommit $remoteE 'Main commit E (graph test failure)' 'product.txt'
    $null = Register-E2eScenario -Revision $e2eRevE -CiRunId 705 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 805 -SampleSeconds @() -FailGraph
    $global:MvE2e.mvRuns['805-1'].jobs[2].conclusion = 'skipped'
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevE -CiRunId 705 -CiRunAttempt 1 `
        -ValidationRunId 805 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-E-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remoteE `
        -DownloadArtifact $e2eDownloadById
    $tipAfterEPlan = (& git "--git-dir=$remoteE" rev-parse refs/heads/ci-health-data).Trim()
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevE -CiRunId 705 -CiRunAttempt 1 `
            -ValidationRunId 805 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-E-qualify') `
            -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteE `
            -DownloadArtifact $e2eDownloadById
    } 'failed higher-tier 10,001-Person graph test'
    $tipBeforeSkip = (& git "--git-dir=$remoteE" rev-parse refs/heads/ci-health-data).Trim()
    $qualEntriesE = @(& git "--git-dir=$remoteE" ls-tree -r $tipBeforeSkip -- qualifications/)
    Assert ($tipBeforeSkip -ceq $tipAfterEPlan -and $qualEntriesE.Count -eq 0) 'Failed higher-tier graph test published a qualification record.'

    # Scenario G: Observe an entirely skipped Main validation run (e.g. after lower-tier CI failure) -> explicit nonexecution, zero history writes!
    $global:MvE2e.mvRuns['807-1'] = @{
        run = @{ id = 807; run_attempt = 1; head_sha = $e2eRevE; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'skipped'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        latestRun = @{ id = 807; run_attempt = 1; head_sha = $e2eRevE; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'skipped'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        jobs = @(
            @{ id = 80701; name = 'plan'; status = 'completed'; conclusion = 'skipped'; steps = @() },
            @{ id = 80702; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped'; steps = @() }
        )
        artifacts = @()
    }
    $skipWork = Join-Path $fixture 'e2e-G-skipped'
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Observe -ValidationRunId 807 -ValidationRunAttempt 1 `
        -WorkingDirectory $skipWork -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteE
    $skipSummary = Get-Content (Join-Path $skipWork 'summary.md') -Raw
    $tipAfterSkip = (& git "--git-dir=$remoteE" rev-parse refs/heads/ci-health-data).Trim()
    Assert ($skipSummary.Contains('No Main validation cohort was executed') -and
        $skipSummary.Contains('Candidate qualification remains unavailable') -and
        $tipAfterSkip -ceq $tipBeforeSkip) `
        'Entirely skipped Main validation run wrote history or failed to report explicit nonexecution.'

    # Scenario G2: Invoke-NonUiCohortObservation.ps1 (used by non-ui-cohort-history.yml) routes Main validation runs cleanly!
    # (a) Skipped Main validation run -> explicit nonexecution, zero history writes!
    $obsSkipWork = Join-Path $fixture 'e2e-G2-obs-skipped'
    & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 807 -RunAttempt 1 `
        -WorkingDirectory $obsSkipWork -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteE
    $obsSkipSummary = Get-Content (Join-Path $obsSkipWork 'summary.md') -Raw
    $tipAfterObsSkip = (& git "--git-dir=$remoteE" rev-parse refs/heads/ci-health-data).Trim()
    Assert ($obsSkipSummary.Contains('No Main validation cohort was executed') -and
        $obsSkipSummary.Contains('Candidate qualification remains unavailable') -and
        $tipAfterObsSkip -ceq $tipBeforeSkip) `
        'Invoke-NonUiCohortObservation did not route skipped Main validation run to explicit nonexecution.'

    # (b) Queued Main validation workflow_run (collect=false, durable main-push enqueue, no claim) -> clean queued observation, zero spurious unavailable record!
    $obsQueueRemote = $remoteE
    $e2eRevQ1 = Add-E2eBareMainCommit $obsQueueRemote 'Main commit Q1 (queued behind active)' 'q1.txt'
    $e2eRevQ2 = Add-E2eBareMainCommit $obsQueueRemote 'Main commit Q2 (next after interrupted drain)' 'q2.txt'
    $enqQ1Rec = [ordered]@{
        schemaVersion = 1; recordType = 'main-validation-queue-enqueue'; queueVersion = $MainValidationQueueVersion
        repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
        entryKind = 'main-push'; entryId = "$e2eRevQ1-708-1"; revision = $e2eRevQ1; sourceBranch = 'main'
        triggerEvent = 'workflow_run'; triggerRunId = '808'; triggerRunAttempt = '1'
        ciRunId = '708'; ciRunAttempt = '1'; controllerRevision = $e2eRevQ2; mainRevision = $e2eRevQ2
        enqueuedAt = '2026-12-01T10:00:00Z'; capacityLimit = 32; backlogDepthAtEnqueue = 1
    }
    $enqQ2Rec = [ordered]@{
        schemaVersion = 1; recordType = 'main-validation-queue-enqueue'; queueVersion = $MainValidationQueueVersion
        repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
        entryKind = 'main-push'; entryId = "$e2eRevQ2-709-1"; revision = $e2eRevQ2; sourceBranch = 'main'
        triggerEvent = 'workflow_run'; triggerRunId = '809'; triggerRunAttempt = '1'
        ciRunId = '709'; ciRunAttempt = '1'; controllerRevision = $e2eRevQ2; mainRevision = $e2eRevQ2
        enqueuedAt = '2026-12-01T10:01:00Z'; capacityLimit = 32; backlogDepthAtEnqueue = 2
    }
    Assert-MainValidationQueueEnqueue -Record $enqQ1Rec -Path (Get-MainValidationQueuePath $enqQ1Rec)
    Assert-MainValidationQueueEnqueue -Record $enqQ2Rec -Path (Get-MainValidationQueuePath $enqQ2Rec)
    $tipBeforeQueuedObs = Write-FixtureRecordsCommitToBareRemote -BareRemote $obsQueueRemote -Records @($enqQ1Rec, $enqQ2Rec) `
        -RecordTypes $allTypes -ParentCommit $tipAfterObsSkip -Message 'Queue Q1 and Q2 for observation fixture'
    $global:MvE2e.mvRuns['808-1'] = @{
        run = @{ id = 808; run_attempt = 1; head_sha = $e2eRevQ1; head_branch = 'main'; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        latestRun = @{ id = 808; run_attempt = 1; head_sha = $e2eRevQ1; head_branch = 'main'; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        jobs = @(@{ id = 80801; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() })
        artifacts = @()
    }
    $obsQueuedWork = Join-Path $fixture 'e2e-G2-obs-queued'
    & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 808 -RunAttempt 1 `
        -WorkingDirectory $obsQueuedWork -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $obsQueueRemote
    $obsQueuedSummary = Get-Content (Join-Path $obsQueuedWork 'summary.md') -Raw
    $tipAfterQueuedObs = (& git "--git-dir=$obsQueueRemote" rev-parse refs/heads/ci-health-data).Trim()
    Assert ($obsQueuedSummary.Contains('durably queued') -and $tipAfterQueuedObs -ceq $tipBeforeQueuedObs) `
        "Healthy queued Main validation workflow_run wrote spurious unavailable history or failed observation: $obsQueuedSummary"

    # (c) Interrupted/cancelled queued workflow_dispatch drain holding a main-push claim -> reaps claim, dispatches next via -DispatchNext, and records unavailable cohort!
    $claimQ1Rec = [ordered]@{
        schemaVersion = 1; recordType = 'main-validation-queue-claim'; queueVersion = $MainValidationQueueVersion
        repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
        claimSeq = 1; entryKind = 'main-push'; entryId = $enqQ1Rec.entryId; enqueuePath = (Get-MainValidationQueuePath $enqQ1Rec)
        revision = $e2eRevQ1; sourceBranch = 'main'; ciRunId = '708'; ciRunAttempt = '1'
        validationRunId = '810'; validationRunAttempt = '1'; validationEvent = 'workflow_dispatch'
        controllerRevision = $e2eRevQ2; claimedAt = '2026-12-01T10:05:00Z'; staleAfterAt = '2026-12-01T14:05:00Z'
    }
    Assert-MainValidationQueueClaim -Record $claimQ1Rec -Path (Get-MainValidationQueuePath $claimQ1Rec)
    $claimQ1Tip = Write-FixtureRecordsCommitToBareRemote -BareRemote $obsQueueRemote -Records @($claimQ1Rec) `
        -RecordTypes $allTypes -ParentCommit $tipAfterQueuedObs -Message 'Claim Q1 for cancelled drain observation fixture'
    Assert ($claimQ1Tip -cmatch '^[0-9a-f]{40}\z') 'Failed to claim Q1 for interrupted drain observation test.'
    $global:MvE2e.mvRuns['810-1'] = @{
        run = @{ id = 810; run_attempt = 1; head_sha = $e2eRevQ2; head_branch = 'main'; event = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'cancelled'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        latestRun = @{ id = 810; run_attempt = 1; head_sha = $e2eRevQ2; head_branch = 'main'; event = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'cancelled'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        jobs = @(@{ id = 81001; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() }, @{ id = 81002; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'cancelled'; steps = @() })
        artifacts = @()
    }
    $obsDispatches = [Collections.Generic.List[object]]::new()
    $obsCancelledWork = Join-Path $fixture 'e2e-G2-obs-cancelled-drain'
    & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 810 -RunAttempt 1 `
        -WorkingDirectory $obsCancelledWork -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $obsQueueRemote `
        -DispatchNext -DispatchWorkflow { param($wf, $ref, $inp) $obsDispatches.Add(@{ workflow = $wf; ref = $ref; inputs = $inp }) }
    $histAfterCancelDrain = Open-HealthHistory (Join-Path $fixture 'e2e-g2q-after.git') $obsQueueRemote -AllowLocalFixture -RecordTypes $allTypes
    $qStateAfterCancel = Get-MainValidationQueueState -History $histAfterCancelDrain
    $unavailObs = @($histAfterCancelDrain.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and $_.cohortRunId -ceq '810' -and $_.cohortRunAttempt -ceq '1' })
    Assert ($null -eq $qStateAfterCancel.activeClaim -and $obsDispatches.Count -eq 1 -and
        $obsDispatches[0].inputs.mode -ceq 'queue-drain' -and $unavailObs.Count -eq 1) `
        'Interrupted queued main-push drain observation did not reap stalled claim, dispatch next candidate, and preserve unavailable cohort observation.'

    # (d) Regression (PRRT_kwDOVlqEMs6_g_de): When delegated Main validation observation fails while dispatching the next
    #     candidate on a completed workflow_run Main validation attempt, Invoke-NonUiCohortObservation's legacy catch
    #     MUST NOT publish an immutable incomplete cohort-observation for that Main validation run!
    $global:MvE2e.mvRuns['812-1'] = @{
        run = @{ id = 812; run_attempt = 1; head_sha = $e2eRevQ2; head_branch = 'main'; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        latestRun = @{ id = 812; run_attempt = 1; head_sha = $e2eRevQ2; head_branch = 'main'; event = 'workflow_run'; path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'; head_repository = @{ full_name = 'geevensingh/org-explorer' } }
        jobs = @(@{ id = 81201; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() })
        artifacts = @()
    }
    $obsDispFailWork = Join-Path $fixture 'e2e-G2-obs-dispatch-fail'
    Assert-Rejected {
        & "$root\eng\Invoke-NonUiCohortObservation.ps1" -RunId 812 -RunAttempt 1 `
            -WorkingDirectory $obsDispFailWork -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $obsQueueRemote `
            -DispatchNext -DispatchWorkflow { param($wf, $ref, $inp) throw 'Simulated dispatch API 503' }
    } 'Main validation observation dispatch failure' '503'
    $histAfterDispFail = Open-HealthHistory (Join-Path $fixture 'e2e-g2d-after.git') $obsQueueRemote -AllowLocalFixture -RecordTypes $allTypes
    $spurious812 = @($histAfterDispFail.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and $_.cohortRunId -ceq '812' -and $_.cohortRunAttempt -ceq '1'
    })
    Assert ($spurious812.Count -eq 0) `
        'Invoke-NonUiCohortObservation legacy catch wrote an immutable incomplete cohort-observation for a Main validation workflow_run after a dispatch failure.'

    if ($CoreSmoke) {
        Write-Host "PASS: Main validation core smoke ($checks checks)."
        return
    }

    # Full-mode end-to-end multi-sample cohort scenarios (A, B, C, D, F, E2):
    Copy-Item -LiteralPath $cleanTemplateRemote -Destination $e2eRemote -Recurse
    & git clone --quiet -b main $e2eRemote $e2eSource
    $global:MvE2e.remote = $e2eRemote

    # Scenario A: Docs-only main commit A with retry-composed lower-tier CI (attempt 2), 3 samples -> qualifies & establishes canonical reference!
    $e2eRevA = Add-E2eMainCommit 'Docs-only main commit A' 'docs-note.md'
    $null = Register-E2eScenario -Revision $e2eRevA -CiRunId 701 -CiAttempt 2 -WorkerProducers @(1, 2, 1, 1, 1, 1) `
        -ValRunId 801 -SampleSeconds @(148, 150, 152) -SampleLatencies @(495, 500, 505)
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevA -CiRunId 701 -CiRunAttempt 2 `
        -ValidationRunId 801 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-A-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $e2eRemote `
        -DownloadArtifact $e2eDownloadById
    $planA = Get-Content (Join-Path $fixture 'e2e-A-plan\plan.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($planA.collect -eq $true -and $planA.revision -ceq $e2eRevA) 'Scenario A plan did not schedule new docs-only main commit.'

    & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevA -CiRunId 701 -CiRunAttempt 2 `
        -ValidationRunId 801 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-A-decision') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $e2eRemote `
        -DownloadArtifact $e2eDownloadById
    $decA = Get-Content (Join-Path $fixture 'e2e-A-decision\record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert (@($decA.extraSamples).Count -eq 0 -and $decA.validation -ceq 'success') 'Scenario A 3-sample decision unexpectedly extended or failed.'

    & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevA -CiRunId 701 -CiRunAttempt 2 `
        -ValidationRunId 801 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-A-qualify') `
        -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $e2eRemote `
        -DownloadArtifact $e2eDownloadById
    $qualA = Get-Content (Join-Path $fixture 'e2e-A-qualify\qualification.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    Assert ($qualA.productionQualified -eq $true -and $qualA.authoritative -eq $true -and
        $qualA.lowerTierCi.hasReusedWorkers -eq $true -and $qualA.higherTierGraph.countedAsCohortSample -eq $false -and
        $qualA.cohort.sampleCount -eq 3 -and !$qualA.cohort.extended -and
        $qualA.cohort.timingHealth -ceq 'unbaselined' -and $qualA.cohort.comparisonState -ceq 'unbaselined' -and
        $qualA.referenceEligible -eq $true) `
        'Scenario A authoritative qualification lost retry/graph/unbaselined bindings.'
    # Mark run 801 completed and verify Assert-MainQualificationProof live against ci-health-data!
    $global:MvE2e.mvRuns['801-1'].run.status = 'completed'; $global:MvE2e.mvRuns['801-1'].run.conclusion = 'success'
    $global:MvE2e.mvRuns['801-1'].latestRun = $global:MvE2e.mvRuns['801-1'].run.Clone()
    $global:MvE2e.mvRuns['801-1'].jobs[3].status = 'completed'; $global:MvE2e.mvRuns['801-1'].jobs[3].conclusion = 'success'
    $histAfterA = Open-HealthHistory (Join-Path $fixture 'e2e-hist-A.git') $e2eRemote -AllowLocalFixture -RecordTypes $allTypes
    $proofA = Assert-MainQualificationProof -ExpectedRevision $e2eRevA -History $histAfterA -ValidationRunId 801 -ValidationRunAttempt 1 -GitDirectory $e2eRemote
    Assert ($proofA.productionQualified -eq $true -and $proofA.cohort.recordPath -ceq "rich-scale-cohorts/$e2eRevA/801/1.json") `
        'Scenario A durable qualification proof failed live verification.'

    $postARemote = Join-Path $fixture 'e2e-post-A.git'
    Copy-Item -LiteralPath $e2eRemote -Destination $postARemote -Recurse
    $null = Invoke-FixtureGit $e2eSource @('remote', 'set-url', 'origin', $cleanTemplateRemote)
    $null = Invoke-FixtureGit $e2eSource @('push', '--quiet', 'origin', 'main')

    # Scenario B: Commit B triggers 4th/5th extension (yellow wider range vs commit A reference 148/150/152);
    # premature qualification before 4/5 fails closed; qualifying after 4/5 succeeds with nonblocking yellow health!
    $null = Invoke-FixtureGit $e2eSource @('reset', '--hard', $e2eRevA)
    $remoteB = New-ClonedE2eRemote $postARemote 'B'
    $e2eRevB = Add-E2eMainCommit 'Main commit B (yellow 4/5 extension)' 'product.txt'
    $scenB = Register-E2eScenario -Revision $e2eRevB -CiRunId 702 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 802 -SampleSeconds @(145, 150, 158) -SampleLatencies @(495, 500, 505)
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevB -CiRunId 702 -CiRunAttempt 1 `
        -ValidationRunId 802 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-B-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -AllowLocalFixture -HistoryRemote $remoteB `
        -DownloadArtifact $e2eDownloadById
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevB -CiRunId 702 -CiRunAttempt 1 `
        -ValidationRunId 802 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-B-decision') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $remoteB `
        -DownloadArtifact $e2eDownloadById
    $decB = Get-Content (Join-Path $fixture 'e2e-B-decision\record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert (($decB.extraSamples -join ',') -ceq '4,5') 'Scenario B wider-range yellow 3-sample cohort did not request samples 4 and 5.'
    # Premature qualification before requested samples 4 and 5 run MUST fail closed!
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevB -CiRunId 702 -CiRunAttempt 1 `
            -ValidationRunId 802 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-B-premature') `
            -ApprovedPolicyVersion ci-timing-v5 -AllowLocalFixture -HistoryRemote $remoteB `
            -DownloadArtifact $e2eDownloadById
    } 'premature qualification before policy-requested samples 4 and 5 finish'
    # Now add samples 4 and 5 (still yellow/non-serious) and qualify!
    Add-E2eSample -Revision $scenB.revision -ValRunId $scenB.valRunId -ValAttempt $scenB.valAttempt -MvEntry $scenB.entry -Number 4 -Seconds 149 -Latency 498 -FailedSample $false -NullRichIdentity $false
    Add-E2eSample -Revision $scenB.revision -ValRunId $scenB.valRunId -ValAttempt $scenB.valAttempt -MvEntry $scenB.entry -Number 5 -Seconds 151 -Latency 502 -FailedSample $false -NullRichIdentity $false
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevB -CiRunId 702 -CiRunAttempt 1 `
        -ValidationRunId 802 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-B-qualify') `
        -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteB `
        -DownloadArtifact $e2eDownloadById
    $qualB = Get-Content (Join-Path $fixture 'e2e-B-qualify\qualification.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    Assert ($qualB.productionQualified -eq $true -and $qualB.cohort.sampleCount -eq 5 -and $qualB.cohort.extended -eq $true -and
        $qualB.cohort.timingHealth -ceq 'yellow' -and $qualB.cohort.comparisonState -ceq 'compared-yellow' -and
        !$qualB.referenceEligible) `
        'Scenario B 5-sample yellow extension lost extended qualification or misrepresented yellow as green/reference-eligible.'

    # Scenario C: Commit C shows serious relative regression across 5 samples -> blocks qualification, preserves immutable cohort!
    $null = Invoke-FixtureGit $e2eSource @('reset', '--hard', $e2eRevA)
    $remoteC = New-ClonedE2eRemote $postARemote 'C'
    $e2eRevC = Add-E2eMainCommit 'Main commit C (serious relative regression)' 'product.txt'
    $scenC = Register-E2eScenario -Revision $e2eRevC -CiRunId 703 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 803 -SampleSeconds @(200, 201, 202) -SampleLatencies @(495, 500, 505)
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevC -CiRunId 703 -CiRunAttempt 1 `
        -ValidationRunId 803 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-C-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -AllowLocalFixture -HistoryRemote $remoteC `
        -DownloadArtifact $e2eDownloadById
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevC -CiRunId 703 -CiRunAttempt 1 `
        -ValidationRunId 803 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-C-decision') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $remoteC `
        -DownloadArtifact $e2eDownloadById
    Add-E2eSample -Revision $scenC.revision -ValRunId $scenC.valRunId -ValAttempt $scenC.valAttempt -MvEntry $scenC.entry -Number 4 -Seconds 200 -Latency 499 -FailedSample $false -NullRichIdentity $false
    Add-E2eSample -Revision $scenC.revision -ValRunId $scenC.valRunId -ValAttempt $scenC.valAttempt -MvEntry $scenC.entry -Number 5 -Seconds 201 -Latency 501 -FailedSample $false -NullRichIdentity $false
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevC -CiRunId 703 -CiRunAttempt 1 `
            -ValidationRunId 803 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-C-qualify') `
            -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteC `
            -DownloadArtifact $e2eDownloadById
    } 'serious relative regression on 5-sample cohort'
    $histAfterC = Open-HealthHistory (Join-Path $fixture 'e2e-hist-C.git') $remoteC -AllowLocalFixture -RecordTypes $allTypes
    Assert ($null -eq (Get-MainQualificationRecord -History $histAfterC -Revision $e2eRevC)) 'Serious regression published a qualification record.'
    Assert (@($histAfterC.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and $_.revision -ceq $e2eRevC }).Count -eq 1) `
        'Serious regression did not preserve its immutable 5-sample cohort record in history.'

    # Scenario D: Failed sample 2 in 1..3 NEVER extends and blocks qualification while preserving immutable failure history!
    $null = Invoke-FixtureGit $e2eSource @('reset', '--hard', $e2eRevA)
    $remoteD = New-ClonedE2eRemote $cleanTemplateRemote 'D'
    $e2eRevD = Add-E2eMainCommit 'Main commit D (sample failure)' 'product.txt'
    $null = Register-E2eScenario -Revision $e2eRevD -CiRunId 704 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 804 -SampleSeconds @(150, 150, 150) -SampleLatencies @(495, 500, 505) -FailSampleNumber 2
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevD -CiRunId 704 -CiRunAttempt 1 `
        -ValidationRunId 804 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-D-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remoteD `
        -DownloadArtifact $e2eDownloadById
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevD -CiRunId 704 -CiRunAttempt 1 `
            -ValidationRunId 804 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-D-decision') `
            -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $remoteD `
            -DownloadArtifact $e2eDownloadById
    } 'failed sample 2 decision'
    $decD = Get-Content (Join-Path $fixture 'e2e-D-decision\record.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert (@($decD.extraSamples).Count -eq 0 -and $decD.validation -ceq 'rejected') 'Failed cohort requested extension samples.'
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevD -CiRunId 704 -CiRunAttempt 1 `
            -ValidationRunId 804 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-D-qualify') `
            -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteD `
            -DownloadArtifact $e2eDownloadById
    } 'failed sample 2 qualification'
    $histAfterD = Open-HealthHistory (Join-Path $fixture 'e2e-hist-D.git') $remoteD -AllowLocalFixture -RecordTypes $allTypes
    Assert ($null -eq (Get-MainQualificationRecord -History $histAfterD -Revision $e2eRevD)) 'Failed sample published a qualification record.'
    Assert (@($histAfterD.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and $_.revision -ceq $e2eRevD -and $_.validation -ceq 'rejected' }).Count -eq 1) `
        'Failed sample did not preserve immutable rejected cohort history.'

    # Scenario F: Nonblocking comparison uncertainty (missing display/native comparison identity) qualifies visibly as inconclusive!
    $null = Invoke-FixtureGit $e2eSource @('reset', '--hard', $e2eRevA)
    $remoteF = New-ClonedE2eRemote $cleanTemplateRemote 'F'
    $e2eRevF = Add-E2eMainCommit 'Main commit F (inconclusive comparison uncertainty)' 'product.txt'
    $null = Register-E2eScenario -Revision $e2eRevF -CiRunId 706 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 806 -SampleSeconds @(149, 150, 151) -SampleLatencies @(495, 500, 505) -NullRichIdentity
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevF -CiRunId 706 -CiRunAttempt 1 `
        -ValidationRunId 806 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-F-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remoteF `
        -DownloadArtifact $e2eDownloadById
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevF -CiRunId 706 -CiRunAttempt 1 `
        -ValidationRunId 806 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-F-decision') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $remoteF `
        -DownloadArtifact $e2eDownloadById
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevF -CiRunId 706 -CiRunAttempt 1 `
        -ValidationRunId 806 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-F-qualify') `
        -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteF `
        -DownloadArtifact $e2eDownloadById
    $qualF = Get-Content (Join-Path $fixture 'e2e-F-qualify\qualification.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    Assert ($qualF.productionQualified -eq $true -and $qualF.cohort.timingHealth -ceq 'inconclusive' -and
        $qualF.cohort.comparisonState -ceq 'inconclusive' -and !$qualF.referenceEligible) `
        'Scenario F nonblocking comparison uncertainty did not qualify or misrepresented inconclusive as healthy.'

    # Scenario E2 (Spec #c4): Failed higher-tier graph check with passing 3-sample cohort MUST preserve immutable
    # cohort history while NEVER promoting the failed candidate as a canonical timing reference!
    $null = Invoke-FixtureGit $e2eSource @('reset', '--hard', $e2eRevA)
    $remoteE2 = New-ClonedE2eRemote $cleanTemplateRemote 'E2'
    $e2eRevE2 = Add-E2eMainCommit 'Main commit E2 (graph failure must not promote timing reference)' 'product.txt'
    $null = Register-E2eScenario -Revision $e2eRevE2 -CiRunId 711 -CiAttempt 1 -WorkerProducers @(1, 1, 1, 1, 1, 1) `
        -ValRunId 811 -SampleSeconds @(148, 150, 152) -SampleLatencies @(495, 500, 505) -FailGraph
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Plan -Revision $e2eRevE2 -CiRunId 711 -CiRunAttempt 1 `
        -ValidationRunId 811 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-E2-plan') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishPlan -InitializeBootstrap -AllowLocalFixture -HistoryRemote $remoteE2 `
        -DownloadArtifact $e2eDownloadById
    & "$root\eng\Invoke-MainValidation.ps1" -Stage Decision -Revision $e2eRevE2 -CiRunId 711 -CiRunAttempt 1 `
        -ValidationRunId 811 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-E2-decision') `
        -ApprovedPolicyVersion ci-timing-v5 -PublishDecision -AllowLocalFixture -HistoryRemote $remoteE2 `
        -DownloadArtifact $e2eDownloadById
    Assert-Rejected {
        & "$root\eng\Invoke-MainValidation.ps1" -Stage Qualify -Revision $e2eRevE2 -CiRunId 711 -CiRunAttempt 1 `
            -ValidationRunId 811 -ValidationRunAttempt 1 -WorkingDirectory (Join-Path $fixture 'e2e-E2-qualify') `
            -ApprovedPolicyVersion ci-timing-v5 -Publish -AllowLocalFixture -HistoryRemote $remoteE2 `
            -DownloadArtifact $e2eDownloadById
    } 'failed higher-tier graph check with passing cohort samples'
    $histAfterE2 = Open-HealthHistory (Join-Path $fixture 'e2e-hist-E2.git') $remoteE2 -AllowLocalFixture -RecordTypes $allTypes
    $e2Cohorts = @($histAfterE2.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and $_.revision -ceq $e2eRevE2 })
    $e2Refs = @($histAfterE2.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-reference' -and $_.revision -ceq $e2eRevE2 })
    Assert ($null -eq (Get-MainQualificationRecord -History $histAfterE2 -Revision $e2eRevE2) -and
        $e2Cohorts.Count -eq 1 -and $e2Refs.Count -eq 0) `
        "Failed higher-tier graph candidate must preserve raw cohort ($($e2Cohorts.Count)) without promoting a canonical timing reference (refs=$($e2Refs.Count))."

    Write-Host "PASS: Main validation Slice 4 ($checks checks)."
} finally {
    $env:GIT_TEMPLATE_DIR = $previousGitTemplateDir
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction SilentlyContinue }
}
