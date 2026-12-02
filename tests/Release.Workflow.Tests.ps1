$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$release = Get-Content "$root\.github\workflows\release.yml" -Raw
foreach ($required in @(
    'workflows: [Main validation]', 'types: [completed]', 'branches: [main]',
    'group: org-explorer-production-release', 'cancel-in-progress: false',
    "github.event_name == 'workflow_run'",
    "github.event.workflow_run.event == 'workflow_run'", 'github.event.workflow_run.head_repository.full_name == github.repository',
    'github.repository == ''geevensingh/org-explorer''',
    'github.event.workflow_run.conclusion == ''success''', 'github.event.workflow_run.head_branch == ''main''',
    "github.event_name == 'schedule'", "cron: '*/30 * * * *'", "cron: '17 9 * * *'",
    "github.event.schedule == '17 9 * * *'",
    'ref: ${{ github.workflow_sha }}', 'ref: ${{ needs.plan.outputs.candidate }}', 'fetch-depth: 0', 'persist-credentials: false',
    'needs: [plan]', 'needs.plan.result == ''success''', 'needs.plan.outputs.publish == ''true''',
    'needs.plan.outputs.validation-run-id', 'needs.plan.outputs.validation-run-attempt',
    'secrets.ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'vars.ORG_EXPLORER_UPDATE_KEY_ID',
    'Invoke-Release.ps1 -Mode Plan', 'Invoke-Release.ps1 -Mode Publish', 'actions: read', 'contents: write'
)) {
    if (!$release.Contains($required)) { throw "Production release contract missing: $required" }
}
if ($release.Contains('workflow_dispatch')) {
    throw 'release.yml must NEVER admit workflow_dispatch triggers (human diagnostic-manual/queue-status runs on main must not invoke Product release; queued main-push qualifications are swept on schedule).'
}
if ($release.Contains('workflows: [Continuous integration]')) {
    throw 'Product release must trigger from authoritative Main validation, never from Continuous integration alone.'
}
if ($release -match '(?m)^  scale:' -or $release.Contains('needs: [plan, scale]') -or $release.Contains('needs.scale.result')) {
    throw 'Product release must not contain a release-time scale job.'
}
$productReleaseBlock = [regex]::Match($release, '(?ms)^  plan:.*?(?=^  renewal-plan:|\z)').Value
if (!$productReleaseBlock) { throw 'Could not isolate Product release jobs block in release.yml.' }
foreach ($forbidden in @('scale-verification.yml', 'actions/download-artifact', 'non-ui-performance', 'ui-scale',
    'Run-Performance', 'Run-UiScale', 'Assert-UiScaleUnion', 'release-gates', 'renewal-scale')) {
    if ($release.Contains($forbidden)) {
        throw "release.yml (Product release and scheduled metadata renewal) must run zero scale/performance suites and download zero scale artifacts: $forbidden"
    }
}
if ($release -match '(?m)^  (pull_request|push|workflow_dispatch):' -or
    $release -match '(?i)--clobber|--force|secrets:\s*inherit') { throw 'Production publication must have no PR/manual entry or force/implicit secret path.' }

$invokeRelease = Get-Content "$root\eng\Invoke-Release.ps1" -Raw
foreach ($forbidden in @('Assert-ReleaseVerification', 'GatesDirectory', 'non-ui-performance', 'ui-scale', 'Assert-TrustedMainCi')) {
    if ($invokeRelease.Contains($forbidden)) {
        throw "Invoke-Release.ps1 must drop release-own-run scale artifact and CI-only tip assumptions: $forbidden"
    }
}
$invokeRenewal = Get-Content "$root\eng\Invoke-MetadataRenewal.ps1" -Raw
foreach ($forbidden in @('Assert-ReleaseVerification', 'GatesDirectory', 'non-ui-performance', 'ui-scale')) {
    if ($invokeRenewal.Contains($forbidden)) {
        throw "Invoke-MetadataRenewal.ps1 must not invoke scale verification or consume release-gates artifacts: $forbidden"
    }
}
$renewalContext = Get-Content "$root\eng\MetadataRenewalContext.ps1" -Raw
foreach ($forbidden in @('Scale_fixtures_opt_out_of_production_updates', 'checkOnStartup = false')) {
    if ($renewalContext.Contains($forbidden)) {
        throw "MetadataRenewalContext.ps1 must drop obsolete scale production-update opt-out checks now that renewal runs zero scale suites: $forbidden"
    }
}

$ci = Get-Content "$root\.github\workflows\ci.yml" -Raw
if (!$ci.Contains('inputs.run_scale_verification && !inputs.run_release_verification')) {
    throw 'Selecting both manual verification options must run scale only through release verification, without duplicate artifact names.'
}
if ($ci -notmatch '(?s)run_release_verification:\s+description:[^\r\n]+\s+required: false\s+default: false\s+type: boolean' -or
    !$ci.Contains('diagnostic_validation_run_id:') -or !$ci.Contains('diagnostic_validation_run_attempt:') -or
    !$ci.Contains('github.event_name == ''workflow_dispatch'' && !inputs.core_capacity_diagnostic && inputs.run_release_verification') -or
    !$ci.Contains('uses: ./.github/workflows/release-verification.yml') -or
    !$ci.Contains('diagnostic_validation_run_id: ${{ inputs.diagnostic_validation_run_id }}') -or
    !$ci.Contains('diagnostic_validation_run_attempt: ${{ inputs.diagnostic_validation_run_attempt }}')) {
    throw 'PR-safe release verification must be a default-off manual bridge forwarding diagnostic Main validation run/attempt inputs.'
}
$ciRehearsalJob = [regex]::Match($ci, '(?ms)^  release-verification:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if ($ciRehearsalJob -match 'id-token:\s*write|attestations:\s*write|contents:\s*write|scale-verification\.yml') {
    throw 'Manual release rehearsal bridge must not acquire write/attestation permissions or invoke scale-verification.yml.'
}
$verification = Get-Content "$root\.github\workflows\release-verification.yml" -Raw
foreach ($required in @('workflow_call:', 'revision:', 'diagnostic_validation_run_id:', 'diagnostic_validation_run_attempt:',
    'Test-ReleaseCandidate.ps1', '-DiagnosticValidationRunId', '-DiagnosticValidationRunAttempt')) {
    if (!$verification.Contains($required)) { throw "Diagnostic release rehearsal workflow contract missing: $required" }
}
foreach ($forbidden in @('scale-verification.yml', 'actions/download-artifact', 'non-ui-performance', 'ui-scale',
    'needs: scale', 'needs.scale.result', 'Run-Performance', 'Run-UiScale', 'Assert-UiScaleUnion', 'release-gates')) {
    if ($verification.Contains($forbidden)) {
        throw "release-verification.yml must run zero scale/performance suites and download zero release-run scale artifacts: $forbidden"
    }
}
if ($verification -match '(?m)^  scale:') {
    throw 'release-verification.yml must not declare a scale job.'
}
if ($verification -match 'contents: write|secrets\.|Invoke-Release\.ps1 -Mode Publish') { throw 'Candidate verification must not acquire production secrets/publication permissions.' }
$testCandidate = Get-Content "$root\eng\Test-ReleaseCandidate.ps1" -Raw
foreach ($forbidden in @('Assert-ReleaseVerification', 'GatesDirectory', 'non-ui-performance', 'ui-scale')) {
    if ($testCandidate.Contains($forbidden)) {
        throw "Test-ReleaseCandidate.ps1 must consume unified diagnostic Main validation rather than legacy scale gates: $forbidden"
    }
}
foreach ($required in @('Assert-ReleaseRehearsalQualification', 'AllowDiagnosticRehearsal', 'ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'scaleExecutedInRehearsal')) {
    if (!$testCandidate.Contains($required)) {
        throw "Test-ReleaseCandidate.ps1 missing rehearsal isolation/diagnostic contract: $required"
    }
}
foreach ($required in @('schedule:', "cron: '17 9 * * *'", 'renewal-plan:', 'renew-metadata:',
    'needs: [renewal-plan]', "needs.renewal-plan.result == 'success' && needs.renewal-plan.outputs.renew == 'true'",
    'Invoke-MetadataRenewal.ps1 -Mode Plan', 'Invoke-MetadataRenewal.ps1 -Mode Publish')) {
    if (!$release.Contains($required)) { throw "Automatic immutable metadata renewal contract missing: $required" }
}
if (!$verification.Contains('.\tests\Release.Renewal.Tests.ps1') -or !$verification.Contains('ephemeral-renewal-manifest.json')) {
    throw 'Safe hosted candidate proof must include renewal contracts and genuine original-package renewal evidence.'
}

# Cross-workflow live cutover topology contracts across ALL .github/workflows/*.yml files:
$workflowDir = Join-Path $root '.github\workflows'
if (Test-Path -LiteralPath (Join-Path $workflowDir 'non-ui-cohorts.yml')) {
    throw 'Legacy automatic post-CI cohort workflow (.github/workflows/non-ui-cohorts.yml) must be retired at cutover.'
}
if (Test-Path -LiteralPath (Join-Path $workflowDir 'non-ui-cohort-execution.yml')) {
    throw 'Duplicate manual cohort workflow (.github/workflows/non-ui-cohort-execution.yml) must be deleted.'
}
$allWorkflows = @{}
foreach ($wfFile in @(Get-ChildItem -LiteralPath $workflowDir -Filter '*.yml' -File)) {
    $allWorkflows[$wfFile.Name] = Get-Content -LiteralPath $wfFile.FullName -Raw
}
# 1. Exactly three workflows declare schedule triggers: Main validation (nightly), non-ui-cohort-history (queue recovery sweep), and Product release (pending-qualification sweep + metadata renewal).
$scheduledWorkflows = @($allWorkflows.Keys | Where-Object { $allWorkflows[$_] -match '(?m)^  schedule:' } | Sort-Object)
if (($scheduledWorkflows -join ',') -cne 'main-validation.yml,non-ui-cohort-history.yml,release.yml') {
    throw "Only main-validation.yml, non-ui-cohort-history.yml, and release.yml may declare schedule triggers; found: $($scheduledWorkflows -join ', ')"
}
if ($allWorkflows['scale-verification.yml'] -match '(?m)^  (schedule|push|pull_request|workflow_run|workflow_call):' -or
    $allWorkflows['scale-verification.yml'] -match 'non-ui-cohort-pilot|non_ui_cohort_pilot|rich_cohort_pilot') {
    throw 'scale-verification.yml must have zero automatic triggers, zero workflow_call, and zero duplicated cohort pilots.'
}
# 2. Only main-validation.yml (higher-tier) and lane-health.yml (read-only lane observer) trigger on Continuous integration completion.
$ciTriggered = @($allWorkflows.Keys | Where-Object { $allWorkflows[$_] -match 'workflows:\s*\[[^\]]*Continuous integration' } | Sort-Object)
if (($ciTriggered -join ',') -cne 'lane-health.yml,main-validation.yml') {
    throw "Duplicate automatic post-CI triggers detected; expected only lane-health.yml and main-validation.yml, found: $($ciTriggered -join ', ')"
}
# 3. Only main-validation.yml invokes full scale/cohort/higher-tier-graph runners from an automatic trigger.
foreach ($wfName in $allWorkflows.Keys) {
    $text = $allWorkflows[$wfName]
    $hasAutoTrigger = $text -match '(?m)^  (push|pull_request|schedule|workflow_run):'
    if (!$hasAutoTrigger) { continue }
    if ($wfName -cne 'main-validation.yml') {
        foreach ($higherTierRef in @('rich-cohort-sample.yml', 'non-ui-cohort-execution.yml', 'scale-verification.yml', 'Run-HigherTierGraph.ps1', 'Run-Performance.ps1', 'Run-UiScale.ps1', 'Assert-UiScaleUnion.ps1')) {
            if ($text.Contains($higherTierRef)) {
                throw "Workflow $wfName has an automatic trigger and must not invoke higher-tier/scale path '$higherTierRef'."
            }
        }
    }
}
# 4. non-ui-cohort-history.yml observes ONLY Main validation AND runs a periodic schedule sweep on main for queue recovery.
$cohortHistoryWf = $allWorkflows['non-ui-cohort-history.yml']
if (!$cohortHistoryWf -or
    !$cohortHistoryWf.Contains('workflows: [Main validation]') -or
    !$cohortHistoryWf.Contains('schedule:') -or
    !$cohortHistoryWf.Contains("github.event_name == 'schedule' && github.ref == 'refs/heads/main'") -or
    !$cohortHistoryWf.Contains('Invoke-MainValidation.ps1 -Stage Observe -TriggerEvent schedule') -or
    $cohortHistoryWf.Contains('Non-UI performance cohorts') -or
    $cohortHistoryWf.Contains('Performance scale cohorts') -or
    !$cohortHistoryWf.Contains('Invoke-NonUiCohortObservation.ps1') -or
    !$cohortHistoryWf.Contains('-DispatchNext')) {
    throw 'non-ui-cohort-history.yml must observe only Main validation AND run a periodic main schedule sweep calling Invoke-MainValidation.ps1 -Stage Observe -DispatchNext.'
}
# 5. main-validation.yml has NO workflow-level concurrency group and owns authoritative main-push, nightly schedule, and manual diagnostic/drain modes.
$mainValWf = $allWorkflows['main-validation.yml']
if (!$mainValWf -or $mainValWf -match '(?m)^concurrency:' -or
    !$mainValWf.Contains("cron: '23 10 * * *'") -or
    !$mainValWf.Contains('workflows: [Continuous integration]') -or
    !$mainValWf.Contains('diagnostic-manual') -or !$mainValWf.Contains('queue-drain') -or !$mainValWf.Contains('queue-status')) {
    throw 'main-validation.yml violated single unified higher-tier / non-superseding queue contract.'
}
# 6. No workflow other than release.yml invokes production publication or accesses ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8.
foreach ($wfName in $allWorkflows.Keys) {
    if ($wfName -ceq 'release.yml') { continue }
    $text = $allWorkflows[$wfName]
    if ($text.Contains('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8') -or
        $text.Contains('Invoke-Release.ps1') -or $text.Contains('Invoke-MetadataRenewal.ps1')) {
        throw "Workflow $wfName must not access production signing secrets or invoke production publication/renewal scripts."
    }
}
# 7. Disjoint lower-tier CI policy marker and ci.yml manual scale bridge stay strictly non-publishing and manual-only.
$ciPolicy = Get-Content (Join-Path $root 'eng\ci-acceptance-policy.json') -Raw | ConvertFrom-Json
if ($ciPolicy.version -cne 'ci-two-tier-v2') {
    throw "Cutover requires eng/ci-acceptance-policy.json version 'ci-two-tier-v2', found '$($ciPolicy.version)'."
}
$ciScaleJob = [regex]::Match($ci, '(?ms)^  scale-verification:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if ($ciScaleJob -match 'contents:\s*write|actions:\s*write' -or
    !$ciScaleJob.Contains("github.event_name == 'workflow_dispatch'")) {
    throw 'ci.yml manual scale probe bridge must remain strictly manual workflow_dispatch and read-only on repository contents.'
}

# End-to-end Invoke-Release.ps1 Plan and Publish boundary checks (controlled gh boundary + isolated Git repos).
. "$PSScriptRoot\..\eng\Release.ps1"
. "$PSScriptRoot\ReleaseQualificationFixture.ps1"
$work = Join-Path $root ('.test-workspaces\rw-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$repo = Join-Path $work 'r'
$remA = Join-Path $work 'a.git'
$remD = Join-Path $work 'd.git'
$remQ = Join-Path $work 'q.git'
$remEmpty = Join-Path $work 'empty.git'
New-Item -ItemType Directory -Path "$repo\src\OrgExplorer.Desktop" -Force | Out-Null
& git -C $repo init --quiet -b main
& git init --bare --quiet -b main $remEmpty
Copy-Item -LiteralPath $remEmpty -Destination $remA -Recurse
Copy-Item -LiteralPath $remEmpty -Destination $remD -Recurse
Copy-Item -LiteralPath $remEmpty -Destination $remQ -Recurse
$savedEnv = @{}
foreach ($name in @('GITHUB_EVENT_NAME', 'GITHUB_REPOSITORY', 'GITHUB_REF', 'GITHUB_EVENT_PATH', 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY', 'GITHUB_WORKFLOW_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT')) {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}
$renTrustKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    Write-TwoTierSourcePolicies $repo
    '**/.artifacts/' | Set-Content "$repo\.gitignore" -Encoding utf8NoBOM
    '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>' |
        Set-Content "$repo\src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj"
    @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
       keys = @(@{ keyId = 'wf-ren-key'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($renTrustKey.ExportSubjectPublicKeyInfo()) }) } |
        ConvertTo-Json -Depth 5 | Set-Content "$repo\src\OrgExplorer.Desktop\update-trust.json" -Encoding utf8NoBOM
    & git -C $repo add --all
    & git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Released baseline L'
    $revL = (& git -C $repo rev-parse HEAD).Trim()

    'docs only' | Set-Content "$repo\README.md"
    & git -C $repo add --all
    & git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Docs only D'
    $revD = (& git -C $repo rev-parse HEAD).Trim()

    'product A' | Set-Content "$repo\src\feature-a.txt"
    & git -C $repo add --all
    & git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Product A'
    $revA = (& git -C $repo rev-parse HEAD).Trim()

    'pending B' | Set-Content "$repo\src\feature-b.txt"
    & git -C $repo add --all
    & git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Pending B'
    $revB = (& git -C $repo rev-parse HEAD).Trim()

    $qualA = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remA -Revision $revA `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 420 -CiConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1) `
        -ValidationRunId 900 -ValidationRunAttempt 1
    $qualD = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remD -Revision $revD `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 421 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 901 -ValidationRunAttempt 1
    $qualQ = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remQ -Revision $revA `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 425 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 905 -ValidationRunAttempt 1 -QueuedMainDispatch -ClaimSeq 1 -EnqueueRunId 885 -EnqueueRunAttempt 1

    # Also build non-publishing Main validation workflow_dispatch fixtures on main:
    # - Run 910: diagnostic-manual executed on main (plan.json authority=diagnostic-manual + diagnostic-validation.json)
    # - Run 911: queue-status on main (plan.json collect=false, queueState=status-only, all non-plan jobs skipped)
    # - Run 912: queued main-push workflow_run on main (collect=false, queueState=queued, durable main-push enqueue on $remQ)
    $diagPlanDir910 = Join-Path $work 'plan-910'; New-Item -ItemType Directory -Path $diagPlanDir910 -Force | Out-Null
    @{ collect = $true; authority = 'diagnostic-manual'; candidateRevision = $revB; sourceBranch = 'main'; ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'claimed' } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $diagPlanDir910 'plan.json') -Encoding utf8NoBOM
    $diagQualDir910 = Join-Path $work 'qual-910'; New-Item -ItemType Directory -Path $diagQualDir910 -Force | Out-Null
    $diagRec910 = @{ recordType = 'diagnostic-validation'; authority = 'diagnostic-manual'; authoritative = $false; productionQualified = $false; referenceEligible = $false; verdict = 'diagnostic-passed'; revision = $revB } | ConvertTo-Json -Depth 5
    $diagRec910 | Set-Content (Join-Path $diagQualDir910 'qualification.json') -Encoding utf8NoBOM
    $diagRec910 | Set-Content (Join-Path $diagQualDir910 'diagnostic-validation.json') -Encoding utf8NoBOM

    $statusPlanDir911 = Join-Path $work 'plan-911'; New-Item -ItemType Directory -Path $statusPlanDir911 -Force | Out-Null
    @{ collect = $false; authority = 'diagnostic-manual'; candidateRevision = ''; sourceBranch = ''; ciRunId = ''; ciRunAttempt = ''; claimSeq = $null; queueState = 'status-only' } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $statusPlanDir911 'plan.json') -Encoding utf8NoBOM

    $queuedPlanDir912 = Join-Path $work 'plan-912'; New-Item -ItemType Directory -Path $queuedPlanDir912 -Force | Out-Null
    @{ collect = $false; authority = 'trusted-main-push'; candidateRevision = $revA; sourceBranch = 'main'; ciRunId = '425'; ciRunAttempt = '1'; claimSeq = $null; queueState = 'queued' } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $queuedPlanDir912 'plan.json') -Encoding utf8NoBOM

    $global:ReleaseWorkflowFixture = @{
        stateMap = @{ 900 = $qualA; 901 = $qualD; 905 = $qualQ }
        nonPubRuns = @{
            910 = @{
                run = @{ id = 910; run_attempt = 1; head_sha = $revB; head_branch = 'main'; event = 'workflow_dispatch'
                    path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
                    repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                    head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' } }
                jobs = @(
                    @{ id = 9101; name = 'plan'; status = 'completed'; conclusion = 'success' },
                    @{ id = 9102; name = 'Main validation qualification'; status = 'completed'; conclusion = 'success' }
                )
                artifacts = @(
                    @{ id = 91001; name = 'main-validation-plan-910-1'; expired = $false; size_in_bytes = 256; workflow_run = @{ id = 910; head_sha = $revB } },
                    @{ id = 91002; name = 'main-validation-qualification-910-1'; expired = $false; size_in_bytes = 512; workflow_run = @{ id = 910; head_sha = $revB } }
                )
            }
            911 = @{
                run = @{ id = 911; run_attempt = 1; head_sha = $revB; head_branch = 'main'; event = 'workflow_dispatch'
                    path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
                    repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                    head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' } }
                jobs = @(
                    @{ id = 9111; name = 'plan'; status = 'completed'; conclusion = 'success' },
                    @{ id = 9112; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped' }
                )
                artifacts = @(
                    @{ id = 91101; name = 'main-validation-plan-911-1'; expired = $false; size_in_bytes = 256; workflow_run = @{ id = 911; head_sha = $revB } }
                )
            }
            885 = @{
                run = @{ id = 885; run_attempt = 1; head_sha = $revA; head_branch = 'main'; event = 'workflow_run'
                    path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
                    repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
                    head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' } }
                jobs = @(
                    @{ id = 8851; name = 'plan'; status = 'completed'; conclusion = 'success' },
                    @{ id = 8852; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'skipped' }
                )
                artifacts = @(
                    @{ id = 88501; name = 'main-validation-plan-885-1'; expired = $false; size_in_bytes = 256; workflow_run = @{ id = 885; head_sha = $revA } }
                )
            }
        }
        artifactDirs = @{
            '91001' = $diagPlanDir910
            '91002' = $diagQualDir910
            '91101' = $statusPlanDir911
            '88501' = $queuedPlanDir912
        }
        publishedReleases = @(
            @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'
               tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) }
        )
        provByAssetId = @{
            '7' = (@{ schemaVersion = 1; sourceSha = $revL; tag = 'v0.1.0'; version = '0.1.0'; ciRunId = 400; verificationRunId = 401 } | ConvertTo-Json -Compress)
            '8' = (@{ schemaVersion = 1; sourceSha = $revB; tag = 'v0.1.1'; version = '0.1.1'; ciRunId = 422; verificationRunId = 902 } | ConvertTo-Json -Compress)
        }
        tagTargets = @{ 'v0.1.0' = $revL; 'v0.1.1' = $revB }
        liveMain = $revB
        greenOnlyRun999 = @{
            id = 999; run_attempt = 1; head_sha = $revB; head_branch = 'main'; event = 'workflow_run'
            path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
            repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
            head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        }
        scheduleSweepRun = @{
            id = 776; event = 'schedule'; path = '.github/workflows/release.yml'; head_sha = $revB
            head_branch = 'main'; status = 'in_progress'; conclusion = $null
            head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
    }
    $downloadStub = {
        param($Repo, $ArtifactId, $Dir)
        $src = $global:ReleaseWorkflowFixture.artifactDirs[[string]$ArtifactId]
        if (!$src) { throw "Missing workflow test artifact ID: $ArtifactId" }
        Copy-Item -LiteralPath $src -Destination $Dir -Recurse
    }
    function gh {
        $fx = $global:ReleaseWorkflowFixture
        $global:LASTEXITCODE = 0
        if ($args[0] -cne 'api') { throw "Unexpected gh command: $($args[0])" }
        $ep = [string]$args[1]
        if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999' -or $ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999/attempts/1') {
            $fx.greenOnlyRun999 | ConvertTo-Json -Depth 10 -Compress; return
        }
        if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999/attempts/1/jobs?per_page=100') {
            ConvertTo-Json -InputObject @(@{ total_count = 0; jobs = @() }) -Depth 10 -Compress; return
        }
        if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999/artifacts?per_page=100') {
            ConvertTo-Json -InputObject @(@{ artifacts = @() }) -Depth 10 -Compress; return
        }
        foreach ($npId in $fx.nonPubRuns.Keys) {
            $np = $fx.nonPubRuns[$npId]
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$npId" -or $ep -ceq "repos/geevensingh/org-explorer/actions/runs/$npId/attempts/1") {
                $np.run | ConvertTo-Json -Depth 10 -Compress; return
            }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$npId/attempts/1/jobs?per_page=100") {
                ConvertTo-Json -InputObject @(@{ total_count = $np.jobs.Count; jobs = $np.jobs }) -Depth 10 -Compress; return
            }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$npId/artifacts?per_page=100") {
                ConvertTo-Json -InputObject @(@{ artifacts = $np.artifacts }) -Depth 10 -Compress; return
            }
        }
        foreach ($vid in $fx.stateMap.Keys) {
            $st = $fx.stateMap[$vid]
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)") { $st.ciLatest | ConvertTo-Json -Depth 10 -Compress; return }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)/attempts/$($st.ciConsumingAttempt)") { $st.ciExact | ConvertTo-Json -Depth 10 -Compress; return }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)/attempts/$($st.ciConsumingAttempt)/jobs?per_page=100") {
                ConvertTo-Json -InputObject @(@{ total_count = $st.ciJobs.Count; jobs = $st.ciJobs }) -Depth 10 -Compress; return
            }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)") { $st.mvLatest | ConvertTo-Json -Depth 10 -Compress; return }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)/attempts/$($st.validationRunAttempt)") { $st.mvExact | ConvertTo-Json -Depth 10 -Compress; return }
            if ($ep -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)/attempts/$($st.validationRunAttempt)/jobs?per_page=100") {
                ConvertTo-Json -InputObject @(@{ total_count = $st.mvJobs.Count; jobs = $st.mvJobs }) -Depth 10 -Compress; return
            }
        }
        switch -Regex ($ep) {
            '/actions/runs/776$' { $fx.scheduleSweepRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/777$' { $fx.scheduleRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/778$' { $fx.controllerCiRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/778/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $fx.controllerCiJobs }) -Depth 10 -Compress; return }
            '/actions/workflows/ci\.yml/runs\?' { @{ workflow_runs = @($fx.controllerCiRun) } | ConvertTo-Json -Depth 10 -Compress; return }
            '/releases/latest$' { $fx.latestRelease | ConvertTo-Json -Depth 10 -Compress; return }
            '/git/ref/heads/main$' { @{ object = @{ sha = $fx.liveMain } } | ConvertTo-Json -Compress; return }
            '/git/trees/[0-9a-f]{40}\?recursive=1$' { @{ truncated = $false; tree = @() } | ConvertTo-Json -Compress; return }
            '/git/matching-refs/tags/v$' { ConvertTo-Json -InputObject @(@(@{ ref = 'refs/tags/v0.1.0' })) -Depth 5 -Compress; return }
            '/releases$' { ConvertTo-Json -InputObject @(@($fx.publishedReleases)) -Depth 10 -Compress; return }
            '/releases/assets/([0-9]+)$' { $fx.provByAssetId[$Matches[1]]; return }
            '/git/ref/tags/(.+)$' { @{ object = @{ type = 'commit'; sha = $fx.tagTargets[$Matches[1]] } } | ConvertTo-Json -Compress; return }
            default { throw "Unexpected workflow test gh api endpoint: $ep" }
        }
    }

    function Write-TriggerEvent([long]$RunId, [int]$Attempt = 1, [string]$Event = 'workflow_run', [string]$Path = '.github/workflows/main-validation.yml', [string]$Conclusion = 'success', [string]$Branch = 'main', [string]$HeadRepo = 'geevensingh/org-explorer') {
        $evPath = Join-Path $work "ev-$RunId-$Attempt.json"
        @{
            workflow_run = @{
                id = $RunId; run_attempt = $Attempt; event = $Event; path = $Path
                conclusion = $Conclusion; head_branch = $Branch; head_sha = $revB
                head_repository = @{ full_name = $HeadRepo }
            }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $evPath -Encoding utf8NoBOM
        return $evPath
    }

    $env:GITHUB_EVENT_NAME = 'workflow_run'
    $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_WORKFLOW_SHA = $revB

    # 1. Plan resolves earlier qualified commit A even though checkout/main/workflow_run.head_sha are at newer pending B!
    # Run #1 via fresh child-scope '&' to exercise cold standalone script loading + real remote Open-HealthHistory round-trip.
    $outA = Join-Path $work 'out-a.txt'; $sumA = Join-Path $work 'sum-a.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $env:GITHUB_OUTPUT = $outA; $env:GITHUB_STEP_SUMMARY = $sumA
    & "$root\eng\Invoke-Release.ps1" -Mode Plan -ValidationRunId 900 -ValidationRunAttempt 1 -RepositoryRoot $repo -HistoryRemote $remA -AllowLocalFixture
    $outAText = Get-Content -LiteralPath $outA -Raw
    $sumAText = Get-Content -LiteralPath $sumA -Raw
    if (!$outAText.Contains('publish=true') -or !$outAText.Contains('version=0.1.1') -or
        !$outAText.Contains("candidate=$revA") -or !$outAText.Contains('ci-run-id=420') -or !$outAText.Contains('ci-run-attempt=2') -or
        !$outAText.Contains('validation-run-id=900') -or !$outAText.Contains('validation-run-attempt=1') -or
        !$sumAText.Contains('Upstream Main validation qualification is authenticated') -or
        !$sumAText.Contains('run 900 attempt 1')) {
        throw "Invoke-Release Plan failed to resolve earlier qualified commit A while main is at pending B.`nOutputs:`n$outAText`nSummary:`n$sumAText"
    }

    # For subsequent read-only workflow boundary invocations, reuse already-loaded helper definitions
    # and cache immutable fixture remote fetches after one real Open-HealthHistory round-trip per remote
    # ($remA was already fetched above; $remQ and $remEmpty undergo real Open-HealthHistory on first use).
    $realOpenHealthHistory = (Get-Item Function:\Open-HealthHistory).ScriptBlock
    $openedWorkflowCache = @{
        $remA = $qualA.history
        $remD = $qualD.history
    }
    function Open-HealthHistory([string]$Directory, [string]$Remote, [switch]$AllowLocalFixture, [hashtable]$RecordTypes = @{}) {
        if ($AllowLocalFixture -and $Remote -cin @($remA, $remD, $remQ, $remEmpty)) {
            if (!$openedWorkflowCache.ContainsKey($Remote)) {
                $cacheDir = Join-Path $work ('opened-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.git')
                $openedWorkflowCache[$Remote] = & $realOpenHealthHistory $cacheDir $Remote -AllowLocalFixture -RecordTypes $RecordTypes
            }
            $cached = $openedWorkflowCache[$Remote]
            return @{
                directory = $cached.directory; tip = $cached.tip; records = $cached.records
                remote = $cached.remote; localFixture = $cached.localFixture
                recordTypes = $cached.recordTypes; observationWriterAuthorized = $false
            }
        }
        return & $realOpenHealthHistory $Directory $Remote -AllowLocalFixture:$AllowLocalFixture -RecordTypes $RecordTypes
    }
    function Invoke-WorkflowScript([string]$ScriptPath, [hashtable]$Params) {
        . $ScriptPath @Params
    }

    # 1b. Direct workflow_run trigger strictly REJECTS workflow_dispatch events (so human diagnostic-manual/queue-status on main NEVER trigger Product release),
    #     while trusted scheduled pending-qualification sweep on main discovers queued main-push candidate A completed via queue-drain (run 905) and authorizes publish=true!
    $wfDispatchRejected = $false
    try {
        $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 905 -Attempt 1 -Event 'workflow_dispatch'
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 905; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remQ; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    } catch { $wfDispatchRejected = $true }
    if (!$wfDispatchRejected) {
        throw 'Invoke-Release Plan under workflow_run must strictly reject event.workflow_run.event == workflow_dispatch.'
    }

    $outQ = Join-Path $work 'out-q.txt'; $sumQ = Join-Path $work 'sum-q.md'
    $env:GITHUB_EVENT_NAME = 'schedule'
    $env:GITHUB_RUN_ID = '776'
    $env:GITHUB_RUN_ATTEMPT = '1'
    $env:GITHUB_OUTPUT = $outQ; $env:GITHUB_STEP_SUMMARY = $sumQ
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remQ; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    $outQText = Get-Content -LiteralPath $outQ -Raw
    $sumQText = Get-Content -LiteralPath $sumQ -Raw
    if (!$outQText.Contains('publish=true') -or !$outQText.Contains('version=0.1.1') -or
        !$outQText.Contains("candidate=$revA") -or !$outQText.Contains('ci-run-id=425') -or !$outQText.Contains('ci-run-attempt=1') -or
        !$outQText.Contains('validation-run-id=905') -or !$outQText.Contains('validation-run-attempt=1') -or
        !$sumQText.Contains('Upstream Main validation qualification is authenticated')) {
        throw "Scheduled pending-qualification sweep failed to discover and authorize queued main-push queue-drain run 905.`nOutputs:`n$outQText`nSummary:`n$sumQText"
    }

    # Scheduled sweep when no newer qualified candidate exists ahead of last published release (or only empty/diagnostic history) -> clean publish=false!
    $outNoPend = Join-Path $work 'out-nopend.txt'; $sumNoPend = Join-Path $work 'sum-nopend.md'
    $env:GITHUB_OUTPUT = $outNoPend; $env:GITHUB_STEP_SUMMARY = $sumNoPend
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remEmpty; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    $outNoPendText = Get-Content -LiteralPath $outNoPend -Raw
    if (!$outNoPendText.Contains('publish=false') -or $outNoPendText.Contains('publish=true')) {
        throw "Scheduled pending-qualification sweep did not emit clean publish=false when no pending qualified candidate exists.`nOutputs:`n$outNoPendText"
    }

    # Scheduled sweep with newer B already published as v0.1.1 MUST NOT roll back to older qualified A (clean publish=false, zero rollback)!
    $global:ReleaseWorkflowFixture.publishedReleases = @(
        @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'; tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) },
        @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'; tag_name = 'v0.1.1'; assets = @(@{ id = 8; name = 'release-provenance.json' }) }
    )
    $outNoRollback = Join-Path $work 'out-norollback.txt'; $sumNoRollback = Join-Path $work 'sum-norollback.md'
    $env:GITHUB_OUTPUT = $outNoRollback; $env:GITHUB_STEP_SUMMARY = $sumNoRollback
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remQ; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    $outNoRollbackText = Get-Content -LiteralPath $outNoRollback -Raw
    if (!$outNoRollbackText.Contains('publish=false') -or $outNoRollbackText.Contains('publish=true')) {
        throw "Scheduled sweep attempted to roll back already-published newer B to older qualified A.`nOutputs:`n$outNoRollbackText"
    }
    $global:ReleaseWorkflowFixture.publishedReleases = @($global:ReleaseWorkflowFixture.publishedReleases[0])

    # Scheduled Publish mode also rejects candidate HEAD mismatch (checkout is $revB, candidate is $revA)!
    $schedPubRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Publish'; Candidate = $revA; ValidationRunId = 905; ValidationRunAttempt = 1; ExpectedVersion = '0.1.1'; RepositoryRoot = $repo; HistoryRemote = $remQ; AllowLocalFixture = $true }
    } catch { $schedPubRejected = $true }
    if (!$schedPubRejected) { throw 'Scheduled Publish mode accepted checkout HEAD differing from exact qualified candidate.' }

    # Restore workflow_run event for remaining direct workflow_run tests.
    $env:GITHUB_EVENT_NAME = 'workflow_run'

    # 1c. Queued workflow_run waiter (885) on main emits clean publish=false in Plan (zero production authority),
    #     while Publish FAILS CLOSED on queued waiter and diagnostic runs!
    $outNp = Join-Path $work 'out-np-queued-main-waiter.txt'
    $sumNp = Join-Path $work 'sum-np-queued-main-waiter.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 885 -Attempt 1 -Event 'workflow_run'
    $env:GITHUB_OUTPUT = $outNp; $env:GITHUB_STEP_SUMMARY = $sumNp
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 885; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remQ; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    $outNpText = Get-Content -LiteralPath $outNp -Raw
    $sumNpText = Get-Content -LiteralPath $sumNp -Raw
    $planNp = Get-Content (Join-Path $repo '.artifacts\release-plan.json') -Raw | ConvertFrom-Json
    if (!$outNpText.Contains('publish=false') -or $outNpText.Contains('publish=true') -or
        $planNp.publish -ne $false -or $planNp.authorized -ne $false -or !$planNp.nonPublishingSource -or
        !$sumNpText.Contains('non-publishing')) {
        throw "Invoke-Release Plan did not cleanly refuse production authority for queued-main-waiter.`nOutputs:`n$outNpText`nSummary:`n$sumNpText"
    }
    foreach ($npCase in @(
        @{ name = 'diagnostic-manual'; runId = 910; ev = 'workflow_dispatch'; rem = $remEmpty },
        @{ name = 'queue-status'; runId = 911; ev = 'workflow_dispatch'; rem = $remEmpty },
        @{ name = 'queued-main-waiter'; runId = 885; ev = 'workflow_run'; rem = $remQ }
    )) {
        $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId $npCase.runId -Attempt 1 -Event $npCase.ev
        $pubRejected = $false
        try {
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Publish'; Candidate = $revB; ValidationRunId = $npCase.runId; ValidationRunAttempt = 1; ExpectedVersion = '0.1.1'; RepositoryRoot = $repo; HistoryRemote = $npCase.rem; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
        } catch { $pubRejected = $true }
        if (!$pubRejected) { throw "Invoke-Release Publish failed to reject non-authoritative run: $($npCase.name)" }
    }

    # 2. Docs-only qualified commit D is an explicit release no-op without implying qualification was skipped!
    $outD = Join-Path $work 'out-d.txt'; $sumD = Join-Path $work 'sum-d.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 901 -Attempt 1
    $env:GITHUB_OUTPUT = $outD; $env:GITHUB_STEP_SUMMARY = $sumD
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 901; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remD; AllowLocalFixture = $true }
    $outDText = Get-Content -LiteralPath $outD -Raw
    $sumDText = Get-Content -LiteralPath $sumD -Raw
    if (!$outDText.Contains('publish=false') -or !$outDText.Contains("candidate=$revD") -or
        !$sumDText.Contains('Upstream Main validation qualification succeeded for this candidate; product packaging and publication were intentionally skipped.') -or
        $sumDText.Contains('Scale verification and publication were intentionally skipped')) {
        throw "Invoke-Release Plan mishandled docs-only qualified no-op.`nOutputs:`n$outDText`nSummary:`n$sumDText"
    }

    # 3. Anti-rollback in Plan: once newer B is published as v0.1.1, late-finishing older A fails closed!
    $global:ReleaseWorkflowFixture.publishedReleases = @(
        @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'; tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) },
        @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'; tag_name = 'v0.1.1'; assets = @(@{ id = 8; name = 'release-provenance.json' }) }
    )
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $rollbackCaught = $null
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 900; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $rollbackCaught = $_.Exception.Message }
    if (!$rollbackCaught -or $rollbackCaught -notmatch 'roll back') {
        throw "Invoke-Release Plan failed to reject rollback of newer published B by older A: $rollbackCaught"
    }
    $global:ReleaseWorkflowFixture.publishedReleases = @($global:ReleaseWorkflowFixture.publishedReleases[0])

    # 4. Reject workflow-green-only (run 999 with no durable qualification), CI-only trigger, nightly/manual trigger, fork/PR trigger, and Publish HEAD mismatch!
    foreach ($badTrigger in @(
        @{ name = 'workflow-green-only'; evName = 'workflow_run'; runId = 999; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'ci-alone-push'; evName = 'workflow_run'; runId = 900; ev = 'push'; path = '.github/workflows/ci.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'legacy-cohorts-inflight'; evName = 'workflow_run'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/non-ui-cohorts.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'legacy-scale-inflight'; evName = 'workflow_run'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/scale-verification.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'nightly-schedule'; evName = 'workflow_run'; runId = 900; ev = 'schedule'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'spoofed-manual-dispatch'; evName = 'workflow_run'; runId = 900; ev = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'direct-manual'; evName = 'workflow_dispatch'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'fork-repo'; evName = 'workflow_run'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'attacker/org-explorer' }
    )) {
        $env:GITHUB_EVENT_NAME = $badTrigger.evName
        $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId $badTrigger.runId -Event $badTrigger.ev -Path $badTrigger.path -Branch $badTrigger.branch -HeadRepo $badTrigger.hrepo
        $rejected = $false
        try {
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = $badTrigger.runId; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remEmpty; AllowLocalFixture = $true }
        } catch { $rejected = $true }
        if (!$rejected) { throw "Invoke-Release accepted untrusted trigger: $($badTrigger.name)" }
    }
    $env:GITHUB_EVENT_NAME = 'workflow_run'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $headMismatchRejected = $false
    try {
        # Checkout HEAD is $revB, NOT $revA -> Publish mode must refuse!
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Publish'; Candidate = $revA; ValidationRunId = 900; ValidationRunAttempt = 1; ExpectedVersion = '0.1.1'; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $headMismatchRejected = $true }
    if (!$headMismatchRejected) { throw 'Invoke-Release Publish accepted checkout HEAD differing from exact qualified candidate.' }

    # 5. End-to-end Invoke-MetadataRenewal.ps1 Plan: trusted scheduled main controller ($revB) renews older post-cutover product ($revA) using durable ci-health-data offline without touching Actions artifacts!
    $renPkgDir = Join-Path $work 'ren-pkg'
    New-Item -ItemType Directory -Path $renPkgDir -Force | Out-Null
    foreach ($fn in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.1.0-full.nupkg', 'geevensingh.OrgExplorer-win-Portable.zip')) {
        [IO.File]::WriteAllBytes((Join-Path $renPkgDir $fn), [Text.Encoding]::UTF8.GetBytes('abc'))
    }
    $rPkg = Get-Item (Join-Path $renPkgDir 'geevensingh.OrgExplorer-0.1.0-full.nupkg')
    $rSha256 = (Get-FileHash $rPkg.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $rSha1 = (Get-FileHash $rPkg.FullName -Algorithm SHA1).Hash
    @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Version = '0.1.0'; Type = 'Full'; FileName = $rPkg.Name; SHA1 = $rSha1; SHA256 = $rSha256; Size = $rPkg.Length }) } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $renPkgDir 'releases.win.json') -Encoding utf8NoBOM
    @(
        @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
        @{ Type = 'Full'; RelativeFileName = $rPkg.Name },
        @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
    ) | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $renPkgDir 'assets.win.json') -Encoding utf8NoBOM
    "$rSha1 $($rPkg.Name) $($rPkg.Length)" | Set-Content (Join-Path $renPkgDir 'RELEASES') -Encoding utf8NoBOM
    @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = '0.1.0'; platform = 'win-x64'; channel = 'win'
       artifacts = @(Get-ReleaseInventory $renPkgDir) } |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $renPkgDir 'package-metadata.json') -Encoding utf8NoBOM
    $null = New-SignedReleaseManifest -ReleaseDirectory $renPkgDir -Version '0.1.0' -Key $renTrustKey -KeyId 'wf-ren-key' -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
    $renProdPlan = @{ sourceSha = $revA; version = '0.1.0'; tag = 'v0.1.0'; lastSourceSha = ''; lastTag = '' }
    $renProdQual = [ordered]@{
        qualification = $qualA.qualificationRecord; candidate = $revA; ciRunId = 420; ciRunAttempt = 2
        validationRunId = 900; validationRunAttempt = 1; qualificationPath = $qualA.qualificationPath
        qualificationCommit = $qualA.qualificationCommit; qualificationPayloadSha256 = $qualA.qualificationRecord.evidenceDigests.qualificationPayloadSha256
    }
    New-ReleaseProvenance -Plan $renProdPlan -ReleaseDirectory $renPkgDir -CiRunId 420 -VerificationRunId 900 -Qualification $renProdQual
    $renProdAssets = @(Get-ReleaseInventory $renPkgDir | ForEach-Object {
        @{ id = if ($_.fileName -ceq 'release-provenance.json') { 71 } elseif ($_.fileName -ceq 'org-explorer-update.win-x64.json') { 72 } else { 73 }
           name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
    })
    $renProdRel = @{ id = 70; draft = $false; prerelease = $false; published_at = '2026-11-01T00:00:00Z'; tag_name = 'v0.1.0'; assets = $renProdAssets }
    $global:ReleaseWorkflowFixture.publishedReleases = @($renProdRel)
    $global:ReleaseWorkflowFixture.latestRelease = $renProdRel
    $global:ReleaseWorkflowFixture.provByAssetId['71'] = Get-Content (Join-Path $renPkgDir 'release-provenance.json') -Raw
    $global:ReleaseWorkflowFixture.provByAssetId['72'] = Get-Content (Join-Path $renPkgDir 'org-explorer-update.win-x64.json') -Raw
    $global:ReleaseWorkflowFixture.tagTargets['v0.1.0'] = $revA
    $global:ReleaseWorkflowFixture.scheduleRun = @{
        id = 777; event = 'schedule'; path = '.github/workflows/release.yml'; head_sha = $revB
        head_branch = 'main'; status = 'completed'; conclusion = 'success'; created_at = [DateTimeOffset]::UtcNow.ToString('O')
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $global:ReleaseWorkflowFixture.controllerCiRun = @{
        id = 778; event = 'push'; path = '.github/workflows/ci.yml'; head_sha = $revB
        head_branch = 'main'; status = 'completed'; conclusion = 'success'
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $global:ReleaseWorkflowFixture.controllerCiJobs = @(
        'Core and view models', 'Real filesystem persistence',
        'Actual Windows desktop smoke (people)', 'Actual Windows desktop smoke (workspace)',
        'High-resolution Windows smoke (reading)', 'High-resolution Windows smoke (context)', 'CI'
    ) | ForEach-Object { @{ name = $_; status = 'completed'; conclusion = 'success' } }
    # Remove original product run 420 & 900 from live API so any attempt to hit original product Actions runs/artifacts FAILS!
    $global:ReleaseWorkflowFixture.stateMap.Remove(900)

    $outRen = Join-Path $work 'out-ren.txt'
    $env:GITHUB_EVENT_NAME = 'schedule'
    $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_RUN_ID = '777'
    $env:GITHUB_RUN_ATTEMPT = '1'
    $env:GITHUB_OUTPUT = $outRen
    Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    $outRenText = Get-Content -LiteralPath $outRen -Raw
    if (!$outRenText.Contains('renew=true') -or !$outRenText.Contains("product-revision=$revA") -or
        !$outRenText.Contains('previous-publication=v0.1.0') -or !$outRenText.Contains('qualification-source=main-validation')) {
        throw "Invoke-MetadataRenewal Plan failed to authenticate post-cutover durable renewal offline.`nOutputs:`n$outRenText"
    }
    # Reject non-schedule trigger on Invoke-MetadataRenewal.ps1!
    $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
    $nonSchedRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $nonSchedRejected = $true }
    if (!$nonSchedRejected) { throw 'Invoke-MetadataRenewal accepted non-schedule trigger.' }

    # 6. End-to-end Test-ReleaseCandidate.ps1 fail-closed boundary checks (before any packaging runs):
    # (a) Missing diagnostic validation run ID fails closed.
    $missingDiagRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Test-ReleaseCandidate.ps1" @{ Candidate = $revB; DiagnosticValidationRunId = ''; RepositoryRoot = $repo; AllowLocalFixture = $true }
    } catch { $missingDiagRejected = $true }
    if (!$missingDiagRejected) { throw 'Test-ReleaseCandidate accepted missing DiagnosticValidationRunId.' }
    # (b) Failed/unmatched diagnostic validation run fails closed.
    $failedDiagRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Test-ReleaseCandidate.ps1" @{ Candidate = $revB; DiagnosticValidationRunId = '999'; DiagnosticValidationRunAttempt = '1'; RepositoryRoot = $repo; AllowLocalFixture = $true }
    } catch { $failedDiagRejected = $true }
    if (!$failedDiagRejected) { throw 'Test-ReleaseCandidate accepted unmatched/non-diagnostic validation run.' }
    # (c) Production signing secret present in environment fails closed!
    $savedSecret = [Environment]::GetEnvironmentVariable('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8')
    try {
        $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = 'simulated-production-secret-must-never-exist-in-rehearsal'
        $secretRejected = $false
        try {
            Invoke-WorkflowScript "$root\eng\Test-ReleaseCandidate.ps1" @{ Candidate = $revB; DiagnosticValidationRunId = '999'; DiagnosticValidationRunAttempt = '1'; RepositoryRoot = $repo; AllowLocalFixture = $true }
        } catch { $secretRejected = ($_.Exception.Message -match 'production signing secret|isolated') }
        if (!$secretRejected) { throw 'Test-ReleaseCandidate did not fail closed when production signing secret was present.' }
    } finally { [Environment]::SetEnvironmentVariable('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', $savedSecret) }
} finally {
    if ($renTrustKey) { $renTrustKey.Dispose() }
    if (Get-Variable -Name realOpenHealthHistory -ErrorAction SilentlyContinue) { Set-Item Function:\Open-HealthHistory $realOpenHealthHistory }
    if (Test-Path Function:\gh) { Remove-Item Function:\gh }
    Remove-Variable -Name ReleaseWorkflowFixture -Scope Global -ErrorAction SilentlyContinue
    foreach ($name in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnv[$name]) }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

Write-Host 'PASS: trusted upstream Main validation release wiring, zero release-time scale, Invoke-Release orchestration, and secret-free rehearsal contracts.'
