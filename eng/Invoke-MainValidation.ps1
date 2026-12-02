param(
    [Parameter(Mandatory)][ValidateSet('Plan', 'Decision', 'Qualify', 'Observe')][string]$Stage,
    [ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [ValidateRange(1, [long]::MaxValue)][long]$CiRunId,
    [ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt,
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$ApprovedPolicyVersion = 'ci-timing-v5',
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$InitializeBootstrap,
    [switch]$PublishPlan,
    [switch]$PublishDecision,
    [switch]$Publish,
    [switch]$AllowLocalFixture,
    [scriptblock]$DownloadArtifact = { param($Repository, $ArtifactId, $Directory) Receive-CiArtifact $Repository $ArtifactId $Directory }
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. "$PSScriptRoot\LaneHealth.ps1"
. "$PSScriptRoot\MainValidation.ps1"

New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null

function Open-MainValidationHistory([string]$SubDir) {
    $history = Open-HealthHistory (Join-Path $WorkingDirectory $SubDir) $HistoryRemote `
        -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    Set-TimingMainContext $history
    return $history
}

if ($Stage -ceq 'Observe') {
    $run = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
    if ($run.id -ne $ValidationRunId -or $run.run_attempt -ne $ValidationRunAttempt -or
        $run.status -cne 'completed' -or $run.path -cne $MainValidationWorkflowPath -or
        $run.event -cne 'workflow_run' -or $run.head_repository.full_name -cne $FilesystemHealthRepository) {
        throw 'Main validation observation requires a completed trusted Main validation workflow_run attempt.'
    }
    if ($run['conclusion'] -ceq 'skipped') {
        $pages = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
        $nonExec = Assert-MainValidationSkippedNonExecution -Run $run -JobPages @($pages)
        $nonExec.summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $nonExec.summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $history = Open-HealthHistory (Join-Path $WorkingDirectory 'observe-history.git') $HistoryRemote `
        -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    $existing = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
        $_.cohortRunId -ceq [string]$ValidationRunId -and $_.cohortRunAttempt -ceq [string]$ValidationRunAttempt
    })
    if ($existing.Count -gt 0) {
        $summary = "### Main validation history retained`n`nImmutable cohort history for run $ValidationRunId/$ValidationRunAttempt is already recorded; no prior verdict was rewritten."
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $commit = Publish-TimingUnavailable $run 'Main validation ended before qualification could seal cohort history.' `
        (Join-Path $WorkingDirectory 'unavailable-history.git') $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    $summary = "### Main validation incomplete`n`nBaseline-ineligible unavailable attempt retained: $commit. Candidate qualification remains unavailable."
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    return
}

if (!$Revision -or $CiRunId -le 0 -or $CiRunAttempt -le 0) {
    throw "Stage '$Stage' requires Revision, CiRunId and CiRunAttempt."
}

$readApi = { param($Endpoint, $Paginate) Invoke-MainValidationApi $Endpoint $Paginate }
$lowerTierCi = Assert-LowerTierCiAcceptance -Revision $Revision -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
    -WorkingDirectory (Join-Path $WorkingDirectory 'lower-tier-ci') -ReadApi $readApi `
    -DownloadArtifact $DownloadArtifact

if ($Stage -ceq 'Plan') {
    & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Plan -Revision $Revision `
        -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
        -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
        -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
        -PublishPlan:$PublishPlan -InitializeBootstrap:$InitializeBootstrap `
        -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    $lowerTierCi | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'lower-tier-ci.json') -Encoding utf8NoBOM
    return
}

if ($Stage -ceq 'Decision') {
    & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $Revision `
        -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
        -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
        -WorkingDirectory $WorkingDirectory -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
        -PublishDecision:$PublishDecision -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    return
}

# Stage -ceq 'Qualify'
$collection = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
if ($collection.id -ne $ValidationRunId -or $collection.run_attempt -ne $ValidationRunAttempt -or
    $collection.path -cne $MainValidationWorkflowPath -or $collection.event -cne 'workflow_run' -or
    $collection.head_repository.full_name -cne $FilesystemHealthRepository) {
    throw 'Only an authenticated Main validation workflow_run attempt can issue authoritative qualification.'
}
Assert-TimingAutomation $collection $ValidationRunId $ValidationRunAttempt -AllowLocalFixture:$AllowLocalFixture

$jobPages = Invoke-HealthApi "actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
$jobs = @($jobPages | ForEach-Object { $_.jobs })
$artifactPages = Invoke-HealthApi "actions/runs/$ValidationRunId/artifacts?per_page=100" @('--paginate', '--slurp')
$artifacts = @($artifactPages | ForEach-Object { $_.artifacts })

$blockingErrors = [Collections.Generic.List[string]]::new()

# 1. Verify higher-tier 10,001-Person graph test ran once and passed.
$higherTierGraph = $null
try {
    $higherTierGraph = Read-HigherTierGraphEvidence -Revision $Revision `
        -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
        -Jobs $jobs -Artifacts $artifacts -Collection $collection `
        -WorkingDirectory (Join-Path $WorkingDirectory 'higher-tier-graph') `
        -ReadApi $readApi -DownloadArtifact $DownloadArtifact
} catch {
    $blockingErrors.Add("Higher-tier graph check failed: $($_.Exception.Message)")
}

# 2. Check whether any cohort sample actually executed; if so, always preserve immutable cohort history.
$sampleJobs = @($jobs | Where-Object {
    $_.name -cmatch '(^| / )(Non-UI cohort sample|Rich cohort (prefix|tail|union)) \([1-9][0-9]*\)$'
})
$executedSampleJobs = @($sampleJobs | Where-Object { $_.conclusion -cne 'skipped' })
$cohortWorkDir = Join-Path $WorkingDirectory 'cohort'
$cohortRecord = $null
if ($executedSampleJobs.Count -gt 0) {
    try {
        & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $Revision `
            -CiRunId $CiRunId -CiRunAttempt $CiRunAttempt `
            -CohortRunId $ValidationRunId -CohortRunAttempt $ValidationRunAttempt `
            -WorkingDirectory $cohortWorkDir -RichScale -ApprovedPolicyVersion $ApprovedPolicyVersion `
            -Publish:$Publish -TerminalControllerJob $MainValidationQualifyJobName `
            -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
    } catch {
        $blockingErrors.Add("Cohort evaluation failed: $($_.Exception.Message)")
    }
    $cohortRecordPath = Join-Path $cohortWorkDir 'record.json'
    if (Test-Path -LiteralPath $cohortRecordPath -PathType Leaf) {
        $cohortRecord = Get-Content -LiteralPath $cohortRecordPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    }
} else {
    $blockingErrors.Add('No higher-tier cohort samples executed; qualification requires three complete samples (or five after extension).')
}

# 3. Verify controller jobs (plan, decision) and absence of unexpected non-terminal failures.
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
        qualified = $false; authoritative = $false; productionQualified = $false
        revision = $Revision; validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
        ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt
        errors = @($blockingErrors.ToArray())
        observedAt = [DateTimeOffset]::UtcNow.ToString('O')
    }
    $status | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'qualification-status.json') -Encoding utf8NoBOM
    $summary = @(
        '### Main validation qualification BLOCKED'
        ''
        "Candidate ``$Revision`` did NOT qualify; no durable qualification record was issued."
        ''
        foreach ($err in $blockingErrors) { "- $([Net.WebUtility]::HtmlEncode($err))" }
    ) -join "`n"
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md') -Encoding utf8NoBOM
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    throw ($blockingErrors -join "`n")
}

# 4. Re-open ci-health-data to bind exact durable cohort commit, decision, bootstrap, and publish durable main-qualification!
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

$qualRecord = New-MainQualificationRecord -LowerTierCi $lowerTierCi -HigherTierGraph $higherTierGraph `
    -CohortRecord $authoritativeCohort -CohortDecisionRecord $savedDecisions[0] -CohortCommit $cohortCommit `
    -Collection $collection -ControllerRevision $collection.head_sha -Authority 'trusted-main-push' `
    -SourcePolicies $lowerTierCi.sourcePolicies -MainRevision $finalHistory.mainRevision `
    -BootstrapRevision $bootstrapRev -HistorySnapshot $finalHistory.tip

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
