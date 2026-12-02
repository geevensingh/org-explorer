if (!(Get-Command Get-LaneHealthRecordTypes -ErrorAction SilentlyContinue) -or
    !(Get-Variable -Name RichTypingVersions -Scope Script -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\LaneHealth.ps1"
}
if (!(Get-Command Assert-MainQualificationProof -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\MainValidation.ps1"
}

function Assert-ReleaseUpstreamQualification {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [string]$Candidate,
        [Collections.IDictionary]$History,
        [Collections.IDictionary]$CandidateRecord,
        [string]$Repository = $ReleaseRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
        [string]$HistoryDirectory,
        [switch]$AllowLocalFixture,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product Release upstream qualification requires repository $ReleaseRepository, not $Repository."
    }
    if ($Candidate -and $Candidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Product Release upstream qualification requires an exact 40-character candidate revision.'
    }
    if ($null -ne $CandidateRecord) {
        if ($CandidateRecord.authority -cne 'trusted-main-push' -or
            $CandidateRecord.recordType -cne 'main-qualification' -or
            $CandidateRecord.authoritative -isnot [bool] -or !$CandidateRecord.authoritative -or
            $CandidateRecord.productionQualified -isnot [bool] -or !$CandidateRecord.productionQualified) {
            throw 'Diagnostic or non-authoritative validation records cannot satisfy Product Release qualification.'
        }
    }

    $mvLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId" $false $ReadApi
    $mvExact = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt" $false $ReadApi
    foreach ($check in @(@('latest', $mvLatest, $null), @('exact attempt', $mvExact, $ValidationRunAttempt))) {
        $label = $check[0]; $run = $check[1]; $expectedAttempt = $check[2]
        if (!$run -or $run.id -ne $ValidationRunId -or
            ($null -ne $expectedAttempt -and $run.run_attempt -ne $expectedAttempt) -or
            $run.path -cne $MainValidationWorkflowPath -or
            $run.event -cne 'workflow_run' -or
            !$run.Contains('head_branch') -or $run.head_branch -cne 'main' -or
            $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
            !$run.Contains('head_repository') -or $run.head_repository.full_name -cne $Repository -or
            ($run.Contains('repository') -and $run.repository.full_name -cne $Repository)) {
            throw "Product Release requires a completed, successful authoritative Main validation workflow_run on main ($label failed verification); lower-tier CI alone, PR, fork, nightly or manual runs cannot authorize publication."
        }
    }
    if ($mvLatest.run_attempt -lt $ValidationRunAttempt) {
        throw 'Main validation latest attempt metadata is inconsistent with the triggering attempt.'
    }

    $ownedHistoryDir = $null
    try {
        if ($null -eq $History) {
            $targetDir = if ($HistoryDirectory) {
                $HistoryDirectory
            } else {
                $ownedHistoryDir = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts\rq-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
                $ownedHistoryDir
            }
            $History = Open-HealthHistory $targetDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        }

        $matches = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification' -and
            $_.higherTierValidation -is [Collections.IDictionary] -and
            $_.higherTierValidation.runId -ceq [string]$ValidationRunId -and
            $_.higherTierValidation.runAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($matches.Count -eq 0) {
            throw "No durable authenticated Main validation qualification record exists on ci-health-data for run $ValidationRunId attempt $ValidationRunAttempt; workflow-green status alone cannot authorize Product Release."
        }
        if ($matches.Count -gt 1) {
            throw "Multiple durable qualification records exist for Main validation run $ValidationRunId attempt $ValidationRunAttempt; ambiguous qualification cannot authorize Product Release."
        }
        $durable = $matches[0]
        $resolvedCandidate = [string]$durable.revision
        if ($Candidate -and $resolvedCandidate -cne $Candidate) {
            throw "Durable Main validation qualification for run $ValidationRunId attempt $ValidationRunAttempt belongs to revision $resolvedCandidate, not requested candidate $Candidate."
        }

        $proofArgs = @{
            ExpectedRevision = $resolvedCandidate
            History = $History
            ValidationRunId = $ValidationRunId
            ValidationRunAttempt = $ValidationRunAttempt
            Repository = $Repository
        }
        if ($null -ne $CandidateRecord) { $proofArgs.CandidateRecord = $CandidateRecord }
        if ($GitDirectory) {
            $proofArgs.GitDirectory = $GitDirectory
        } elseif ($SourceDirectory) {
            $dotGit = Join-Path $SourceDirectory '.git'
            if (Test-Path -LiteralPath $dotGit -PathType Container) {
                $proofArgs.GitDirectory = $dotGit
            } else {
                $resolvedGitDir = (& git -C $SourceDirectory rev-parse --absolute-git-dir 2>$null)
                if ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($resolvedGitDir)) {
                    $proofArgs.GitDirectory = $resolvedGitDir.Trim()
                } else {
                    $proofArgs.SourceDirectory = $SourceDirectory
                }
            }
        }
        if ($ReadApi) { $proofArgs.ReadApi = $ReadApi }
        $proof = Assert-MainQualificationProof @proofArgs

        if (!$proof -or $proof.recordType -cne 'main-qualification' -or
            $proof.authority -cne 'trusted-main-push' -or
            $proof.authoritative -isnot [bool] -or !$proof.authoritative -or
            $proof.productionQualified -isnot [bool] -or !$proof.productionQualified -or
            $proof.verdict -cne 'qualified' -or
            $null -eq $proof.lowerTierCi -or
            $proof.lowerTierCi.contractVersion -cne 'ci-two-tier-v2' -or
            !$proof.lowerTierCi.accepted -or
            $proof.higherTierGraph.outcome -cne 'success' -or
            $proof.higherTierGraph.countedAsCohortSample -or
            $proof.cohort.validation -cne 'success' -or
            $proof.cohort.richScaleAcceptance -cne 'complete' -or
            $proof.cohort.blocking) {
            throw 'Upstream Main validation proof did not satisfy authoritative Product Release qualification requirements.'
        }

        $ciLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$($proof.lowerTierCi.runId)" $false $ReadApi
        if (!$ciLatest -or $ciLatest.run_attempt -lt [int]$proof.lowerTierCi.consumingAttempt) {
            throw 'Lower-tier CI latest attempt metadata is inconsistent with the qualified consuming attempt.'
        }

        $qualPath = Get-MainQualificationPath $proof
        $qualCommit = (Invoke-HealthGit $History.directory @('log', '-n', '1', '--format=%H', $History.tip, '--', $qualPath)).Trim()
        if ($qualCommit -cnotmatch '^[0-9a-f]{40}\z') {
            throw "Cannot resolve durable ci-health-data commit for qualification record $qualPath."
        }

        return [ordered]@{
            qualification = $proof
            candidate = $resolvedCandidate
            ciRunId = [long]$proof.lowerTierCi.runId
            ciRunAttempt = [int]$proof.lowerTierCi.consumingAttempt
            validationRunId = [long]$proof.higherTierValidation.runId
            validationRunAttempt = [int]$proof.higherTierValidation.runAttempt
            qualificationVersion = $proof.qualificationVersion
            qualificationPath = $qualPath
            qualificationCommit = $qualCommit
            qualificationPayloadSha256 = $proof.evidenceDigests.qualificationPayloadSha256
            cohortId = $proof.cohort.cohortId
            cohortSampleCount = [int]$proof.cohort.sampleCount
            cohortExtended = [bool]$proof.cohort.extended
            cohortTimingHealth = $proof.cohort.timingHealth
            cohortComparisonState = $proof.cohort.comparisonState
            cohortRecordPath = $proof.cohort.recordPath
            cohortRecordCommit = $proof.cohort.recordCommit
            cohortRecordSha256 = $proof.cohort.recordSha256
            historyTip = $History.tip
        }
    } finally {
        if ($ownedHistoryDir -and (Test-Path -LiteralPath $ownedHistoryDir)) {
            Remove-Item -LiteralPath $ownedHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Assert-ReleaseVerification(
    [string]$PerformanceDirectory, [string]$UiScaleDirectory, [string]$Candidate, [DateTimeOffset]$StartedAt,
    [string]$ExpectedPolicyVersion,
    [string]$TimingHistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$AllowLocalFixture,
    [ValidateSet('rich-note-original-v1', 'rich-note-continuous-v2')][string]$ExpectedTypingVersion
) {
    . "$PSScriptRoot\PerformanceSuite.ps1"
    . "$PSScriptRoot\DesktopResults.ps1"
    . "$PSScriptRoot\UiScaleResults.ps1"
    if (!$ExpectedPolicyVersion) { $ExpectedPolicyVersion = Get-SourceTimingPolicyVersion $Candidate }
    if (!$ExpectedTypingVersion) {
        $ExpectedTypingVersion = if ($AllowLocalFixture -or $ExpectedPolicyVersion -ceq 'rich-scale-original-v1') { 'rich-note-original-v1' }
            else { Get-SourceTimingPolicyVersion $Candidate -NoteTyping }
    }
    $policy = Get-ApprovedTimingPolicy $ExpectedPolicyVersion
    foreach ($suite in @('non-ui-performance', 'ui-scale')) {
        $directory = if ($suite -eq 'non-ui-performance') { $PerformanceDirectory } else { $UiScaleDirectory }
        $rootReport = Join-Path $directory 'result.json'
        $reportText = Get-Content -LiteralPath $rootReport -Raw
        $report = $reportText | ConvertFrom-Json
        if ($suite -eq 'ui-scale') {
            if ($report.suite -cne 'ui-scale' -or $report.outcome -cne 'success' -or
                $report.verificationMode -cne 'isolated-workers' -or $report.revision -cne $Candidate -or
                $report.expectedRevision -cne $Candidate -or $report.runDirectory -cnotmatch '^run-[0-9a-f]{32}$') {
                throw 'Release requires the fresh complete isolated UI-scale union, not a legacy single-worker result.'
            }
            $run = Join-Path $directory $report.runDirectory
            if ((Get-Content (Join-Path $run 'result.json') -Raw) -cne $reportText) {
                throw 'UI-scale union root and unique-run evidence disagree.'
            }
            Assert-UiScaleUnion (Join-Path $run 'prefix') (Join-Path $run 'tail') $Candidate $report.runId $report.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion -ExpectedTypingVersion $ExpectedTypingVersion
            foreach ($worker in @('prefix', 'tail')) {
                $execution = (Get-UiScaleWorkerResult (Join-Path $run $worker) $worker $Candidate $report.runId $report.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion).report
                $limit = if ($worker -ceq 'prefix') { $policy.prefixSafetySeconds } else { $policy.tailSafetySeconds }
                if ([DateTimeOffset]$execution.startedAt -lt $StartedAt -or
                    [DateTimeOffset]$execution.completedAt -gt [DateTimeOffset]::UtcNow -or
                    ([DateTimeOffset]$execution.completedAt - [DateTimeOffset]$execution.startedAt).TotalSeconds -gt $limit) {
                    throw 'Release requires both fresh current-execution rich workers within their source-bound safety limits.'
                }
            }
            continue
        }
        Assert-ScaleCleanupDisposition $report $ExpectedPolicyVersion $directory
        if ($report.suite -cne $suite -or $report.outcome -cne 'success' -or
            $report.revision -cne $Candidate -or $report.expectedRevision -cne $Candidate -or
            $report.trackedChanges -ne $false -or $report.untrackedChanges -ne $false -or
            $report.ceilingSeconds -ne 660 -or $report.executionSeconds -lt 0 -or $report.executionSeconds -gt 660 -or
            $report.runDirectory -cnotmatch '^run-[0-9a-f]{32}$' -or
            [DateTimeOffset]$report.startedAt -lt $StartedAt -or
            [DateTimeOffset]$report.completedAt -lt [DateTimeOffset]$report.startedAt -or
            [DateTimeOffset]$report.completedAt -gt [DateTimeOffset]::UtcNow -or
            ([DateTimeOffset]$report.completedAt - [DateTimeOffset]$report.startedAt).TotalSeconds -gt 660) {
            throw "Release requires fresh, complete, clean, exact-candidate $suite success from this execution. Nightly or previous artifacts are not approval."
        }
        $run = Join-Path $directory $report.runDirectory
        if ((Get-Content -LiteralPath (Join-Path $run 'result.json') -Raw) -cne $reportText) { throw 'Suite root and unique-run evidence disagree.' }
        if ($suite -eq 'non-ui-performance') {
            if ($report.filter -cne $PerformanceFilter -or
                (Compare-Object @($PerformanceTests) @($report.requiredTests))) { throw 'Incomplete release performance selection.' }
            Assert-PerformanceResults $run
        }
    }
    if ($ExpectedPolicyVersion -cin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
        $evaluations = @()
        $union = Get-Content (Join-Path $UiScaleDirectory 'result.json') -Raw | ConvertFrom-Json
        $owned = Join-Path $UiScaleDirectory $union.runDirectory
        foreach ($worker in @('prefix', 'tail')) {
            $result = Get-UiScaleWorkerResult (Join-Path $owned $worker) $worker $Candidate $union.runId $union.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion
            $metrics = @()
            if ($worker -ceq 'prefix') {
                foreach ($phase in @('normal-executable', 'background-export')) {
                    $note = Get-Content (Join-Path $result.run "scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json") -Raw |
                        ConvertFrom-Json -AsHashtable
                    $metrics += @{ name = "note-durability-$phase"; value = $note.localDurability.p95Ms
                        samples = $note.localDurability.samplesMs; budgetMs = 1500; goalMs = 1000 }
                }
            }
            if ($ExpectedPolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
                $phase = if ($worker -ceq 'prefix') { 'background-export' } else { 'normal-executable' }
                $scenario = if ($worker -ceq 'prefix') { 'scale-mutation-save-prefix' } else { 'scale-mutation-delivery-tail' }
                $profile = Get-Content (Join-Path $result.run "$scenario-ui-sqlite-rich-profile-latency-$phase.json") -Raw |
                    ConvertFrom-Json -AsHashtable
                $metrics += @{ name = "profile-save-$phase"; value = $profile.p95Ms
                    samples = $profile.samplesMs; budgetMs = $policy.richProfileCeilingMs; goalMs = $policy.richProfileGoalMs }
            }
            $record = @{
                recordType = 'release-verification'; lane = "ui-scale-$worker"; validation = 'success'
                revision = $Candidate; runId = $union.runId; runAttempt = $union.runAttempt
                measurements = @{ executionSeconds = $result.report.executionSeconds; metrics = $metrics }
            }
            Set-TimingPolicyEvaluation $record -PolicyVersion $ExpectedPolicyVersion
            $evaluations += $record
            if ($env:GITHUB_STEP_SUMMARY) { Format-TimingPolicyEvaluation $record.timingEvaluation | Add-Content $env:GITHUB_STEP_SUMMARY }
        }
        ConvertTo-Json -InputObject @($evaluations) -Depth 30 | Set-Content (Join-Path $UiScaleDirectory 'timing-evaluation.json')
        . "$PSScriptRoot\LaneHealth.ps1"
        $comparison = New-TimingExecutionRecord $PerformanceDirectory (Join-Path $owned 'prefix') (Join-Path $owned 'tail') $Candidate $union.runId $union.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion
        $history = $null
        try {
            $historyDirectory = Join-Path (Split-Path $UiScaleDirectory -Parent) ('th-' + [guid]::NewGuid().ToString('N').Substring(0, 12) + '.git')
            $history = Open-HealthHistory $historyDirectory `
                $TimingHistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
            Set-TimingExecutionComparison $comparison $history
        } catch {
            $comparison.comparisonDiagnostics += "Available-reference comparison is unavailable: $($_.Exception.Message)"
            Write-Warning $comparison.comparisonDiagnostics[-1]
            Set-TimingPolicyEvaluation $comparison $null $(if ($history) { $history.tip } else { $null }) -PolicyVersion $ExpectedPolicyVersion
        }
        $comparison.verificationScope = 'one fresh exact-candidate execution; never a three-to-five collection cohort'
        if ($comparison.comparisonDiagnostics.Count -and $comparison.timingEvaluation.health -ceq 'green') {
            $comparison.timingEvaluation.health = 'inconclusive'
        }
        if ($comparison.Contains('knownSeriousCohorts') -and $comparison.knownSeriousCohorts.Count) {
            $comparison.timingEvaluation.blocking = $true; $comparison.timingEvaluation.health = 'red'
        }
        $comparison | ConvertTo-Json -Depth 40 | Set-Content (Join-Path $UiScaleDirectory 'timing-comparison.json')
        if ($env:GITHUB_STEP_SUMMARY) { Format-TimingPolicyEvaluation $comparison.timingEvaluation | Add-Content $env:GITHUB_STEP_SUMMARY }
        if ($comparison.Contains('knownSeriousCohorts')) {
            foreach ($cohort in $comparison.knownSeriousCohorts) {
                $message = "Already available approved serious-relative evidence: [$($cohort.cohortId)]($($cohort.evidenceUrl)); pinned reference ``$($cohort.referenceRevision)``."
                if ($env:GITHUB_STEP_SUMMARY) { $message | Add-Content $env:GITHUB_STEP_SUMMARY }
            }
        }
        if ($comparison.timingEvaluation.blocking) { throw 'Fresh release validation passed, but already available approved serious-relative evidence blocks this candidate.' }
    }
}
