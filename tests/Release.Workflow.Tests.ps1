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
    "github.event_name == 'schedule'", "cron: '17 1,3,5,7,9,11,13,15,17,19,21,23 * * *'",
    'workflow_dispatch:', 'ci_run_id:', 'ci_run_attempt:', 'candidate:',
    "github.event_name == 'workflow_dispatch'", "github.ref == 'refs/heads/main'",
    "needs.publish.result != 'success'",
    'ref: ${{ github.workflow_sha }}', 'ref: ${{ needs.plan.outputs.candidate }}', 'fetch-depth: 0', 'persist-credentials: false',
    'path: controller', 'path: candidate',
    'needs: [plan]', 'needs.plan.result == ''success''', 'needs.plan.outputs.publish == ''true''',
    'needs.plan.outputs.ci-run-id', 'needs.plan.outputs.ci-run-attempt',
    'needs.plan.outputs.validation-run-id', 'needs.plan.outputs.validation-run-attempt',
    'secrets.ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'vars.ORG_EXPLORER_UPDATE_KEY_ID',
    'Invoke-Release.ps1 -Mode Plan', '-CiRunId $env:DISPATCH_CI_RUN_ID -CiRunAttempt $env:DISPATCH_CI_RUN_ATTEMPT -Candidate $env:DISPATCH_CANDIDATE',
    '.\controller\eng\Invoke-Release.ps1 -Mode Publish -CandidateRoot candidate',
    '-CiRunId $env:CI_RUN_ID -CiRunAttempt $env:CI_RUN_ATTEMPT', 'actions: read', 'contents: write'
)) {
    if (!$release.Contains($required)) { throw "Production release contract missing: $required" }
}
$planJobBlock = [regex]::Match($release, '(?ms)^  plan:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if (!$planJobBlock.Contains("github.event_name == 'workflow_dispatch' &&") -or
    !$planJobBlock.Contains("github.ref == 'refs/heads/main'") -or
    !$planJobBlock.Contains("github.event.workflow_run.event == 'workflow_run'")) {
    throw 'release.yml plan job must restrict workflow_dispatch to refs/heads/main while keeping workflow_run restricted to Main validation workflow_run events.'
}
if ($release.Contains('workflows: [Continuous integration]')) {
    throw 'Product release must trigger automatically from authoritative Main validation, never from Continuous integration alone.'
}
if ($release -match '(?m)^  scale:' -or $release.Contains('needs: [plan, scale]') -or $release.Contains('needs.scale.result')) {
    throw 'Product release must not contain a release-time scale job.'
}
$productReleaseBlock = [regex]::Match($release, '(?ms)^  plan:.*?(?=^  renewal-plan:|\z)').Value
if (!$productReleaseBlock) { throw 'Could not isolate Product release jobs block in release.yml.' }
$publishJobBlock = [regex]::Match($release, '(?ms)^  publish:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if (!$publishJobBlock.Contains('ref: ${{ github.workflow_sha }}') -or
    !$publishJobBlock.Contains('path: controller') -or
    !$publishJobBlock.Contains('ref: ${{ needs.plan.outputs.candidate }}') -or
    !$publishJobBlock.Contains('path: candidate') -or
    !$publishJobBlock.Contains('.\controller\eng\Invoke-Release.ps1 -Mode Publish -CandidateRoot candidate')) {
    throw 'release.yml publish job must check out both trusted controller (workflow_sha) and candidate (fetch-depth: 0) and run publication gates from controller.'
}
foreach ($forbidden in @('scale-verification.yml', 'actions/download-artifact', 'non-ui-performance', 'ui-scale',
    'Run-Performance', 'Run-UiScale', 'Assert-UiScaleUnion', 'release-gates', 'renewal-scale')) {
    if ($release.Contains($forbidden)) {
        throw "release.yml (Product release and scheduled metadata renewal) must run zero scale/performance suites and download zero scale artifacts: $forbidden"
    }
}
if ($release -match '(?m)^  (pull_request|push):' -or
    $release -match '(?i)--clobber|--force|secrets:\s*inherit') { throw 'Production publication must have no PR/push entry or force/implicit secret path.' }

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
$ciCoreJob = [regex]::Match($ci, '(?ms)^  core:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if (!$ciCoreJob -or
    $ciCoreJob -notmatch '(?s)-\s+uses:\s+actions/checkout@v4\r?\n\s+with:\r?\n\s+fetch-depth:\s*0\b' -or
    $ciCoreJob -notmatch '(?s)env:\r?\n\s+PR_BASE_SHA:\s*\$\{\{\s*github\.event\.pull_request\.base\.sha\s*\}\}\r?\n\s+GH_TOKEN:\s*\$\{\{\s*github\.token\s*\}\}\r?\n\s+run:\s*\.\\eng\\Run-CiLane\.ps1 core\b') {
    throw 'ci.yml core job must checkout with fetch-depth: 0 and pass PR_BASE_SHA and GH_TOKEN to .\eng\Run-CiLane.ps1 core.'
}
foreach ($requiredJobContract in @(
    @{ id = 'core'; name = 'Core and view models' },
    @{ id = 'filesystem'; name = 'Real filesystem persistence' },
    @{ id = 'desktop'; name = 'Actual Windows desktop smoke (${{ matrix.partition }})'; partitions = 'partition: [people, workspace]' },
    @{ id = 'high-resolution'; name = 'High-resolution Windows smoke (${{ matrix.partition }})'; partitions = 'partition: [reading, context]' },
    @{ id = 'ci'; name = 'CI' }
)) {
    $jobBody = [regex]::Match($ci, "(?ms)^  $([regex]::Escape($requiredJobContract.id)):\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    if (!$jobBody -or !$jobBody.Contains("name: $($requiredJobContract.name)")) {
        throw "ci.yml required job '$($requiredJobContract.id)' must retain exact name '$($requiredJobContract.name)'."
    }
    if ($requiredJobContract.ContainsKey('partitions') -and !$jobBody.Contains($requiredJobContract.partitions)) {
        throw "ci.yml required matrix job '$($requiredJobContract.id)' must retain '$($requiredJobContract.partitions)'."
    }
}
if ($release -match '(?m)^\s+environment:' -or
    $release -match '(?i)(OPENAI_API_KEY|ANTHROPIC_API_KEY|AZURE_OPENAI|COPILOT_TOKEN|models\.inference\.ai\.azure\.com|api\.openai\.com|api\.anthropic\.com|\bgh\s+models\b|manual[_ -]?approval)') {
    throw 'release.yml must retain PR-authorized publication with zero post-merge approval pauses and zero LLM runtime dependencies.'
}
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
foreach ($required in @('Assert-ReleaseRehearsalQualification', 'AllowDiagnosticRehearsal', 'ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'scaleExecutedInRehearsal',
    'Diagnostic rehearsal qualification cannot authorize production metadata renewal.')) {
    if (!$testCandidate.Contains($required)) {
        throw "Test-ReleaseCandidate.ps1 missing rehearsal isolation/diagnostic contract: $required"
    }
}
# Regression (PRRT_kwDOVlqEMs6-8c6-): Test-ReleaseCandidate.ps1's Assert-RenewalArtifacts negative check must accept ONLY
# the exact diagnostic-qualification refusal and rethrow any unrelated exception!
$tcTokens = $null; $tcErrors = $null
$tcAst = [Management.Automation.Language.Parser]::ParseFile("$root\eng\Test-ReleaseCandidate.ps1", [ref]$tcTokens, [ref]$tcErrors)
if ($tcErrors.Count -gt 0) { throw "Parse errors in Test-ReleaseCandidate.ps1: $($tcErrors -join '; ')" }
$negTry = $tcAst.Find({
    param($n)
    $n -is [Management.Automation.Language.TryStatementAst] -and
    $n.Body.Extent.Text.Contains('Assert-RenewalArtifacts') -and
    $n.CatchClauses.Count -eq 1
}, $true)
if ($null -eq $negTry) { throw 'Could not locate Assert-RenewalArtifacts negative try/catch in Test-ReleaseCandidate.ps1.' }
$negHarness = [scriptblock]::Create(@"
param([scriptblock]`$Stub)
function Assert-RenewalArtifacts { & `$Stub }
`$release = ''; `$renewalDirectory = ''; `$renewalPlan = `$null; `$signer = `$null; `$trustFile = ''
`$prodUpgradeRejected = `$false
$($negTry.Extent.Text)
return `$prodUpgradeRejected
"@)
if (!(& $negHarness { throw 'Diagnostic rehearsal qualification cannot authorize production metadata renewal.' })) {
    throw 'Test-ReleaseCandidate.ps1 negative check did not accept the exact diagnostic-qualification refusal.'
}
$unrelatedRethrown = $false
try {
    $null = & $negHarness { throw 'Simulated unrelated I/O or tamper failure during Assert-RenewalArtifacts.' }
} catch {
    $unrelatedRethrown = ($_.Exception.Message -ceq 'Simulated unrelated I/O or tamper failure during Assert-RenewalArtifacts.')
}
if (!$unrelatedRethrown) {
    throw 'Test-ReleaseCandidate.ps1 swallowed an unrelated exception in its Assert-RenewalArtifacts negative check instead of rethrowing it.'
}
foreach ($required in @('schedule:', "cron: '17 1,3,5,7,9,11,13,15,17,19,21,23 * * *'", 'renewal-plan:', 'renew-metadata:',
    'needs: [renewal-plan]', "needs.renewal-plan.result == 'success' && needs.renewal-plan.outputs.renew == 'true'",
    'Invoke-MetadataRenewal.ps1 -Mode Plan', 'Invoke-MetadataRenewal.ps1 -Mode Publish')) {
    if (!$release.Contains($required)) { throw "Automatic immutable metadata renewal contract missing: $required" }
}
if ($release.Contains('*/30 * * * *') -or $release.Contains("cron: '17 9 * * *'") -or $release.Contains("github.event.schedule == '17 9 * * *'")) {
    throw 'release.yml must use a single 2-hourly schedule cron (including 09:17 UTC) without duplicate cron triggers or schedule-string gating on renewal-plan.'
}
$renewalPlanJob = [regex]::Match($release, '(?ms)^  renewal-plan:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
if ($renewalPlanJob.Contains("needs.plan.result == 'success'") -or $renewalPlanJob.Contains("needs.plan.result == 'skipped'") -or
    !$renewalPlanJob.Contains("always()") -or !$renewalPlanJob.Contains("needs.publish.result != 'success'")) {
    throw 'renewal-plan must run on any main schedule whenever needs.publish.result != ''success'' (including after a failed product-release sweep or failed publication).'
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
    $allWorkflows['scale-verification.yml'] -match '(?m)^  non-ui-performance:' -or
    !$allWorkflows['scale-verification.yml'].Contains('probe-guard:') -or
    !$allWorkflows['scale-verification.yml'].Contains('!inputs.cleanup_signing_probe && !inputs.prefix_only_diagnostic && !inputs.extended_observation') -or
    $allWorkflows['scale-verification.yml'] -match 'non-ui-cohort-pilot|non_ui_cohort_pilot|rich_cohort_pilot') {
    throw 'scale-verification.yml must have zero automatic triggers, zero workflow_call, zero un-gated default workloads, fail-closed probe-guard, and zero duplicated cohort pilots.'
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
# 4. non-ui-cohort-history.yml observes Main validation (and keeps Performance scale cohorts during cutover for any in-flight legacy run while non-ui-cohorts.yml stays deleted) AND runs a periodic schedule sweep on main for queue recovery.
$cohortHistoryWf = $allWorkflows['non-ui-cohort-history.yml']
if (!$cohortHistoryWf -or
    !$cohortHistoryWf.Contains('workflows: [Main validation, Performance scale cohorts]') -or
    !$cohortHistoryWf.Contains('schedule:') -or
    !$cohortHistoryWf.Contains("github.event_name == 'schedule' && github.ref == 'refs/heads/main'") -or
    !$cohortHistoryWf.Contains('Invoke-MainValidation.ps1 -Stage Observe -TriggerEvent schedule') -or
    $cohortHistoryWf.Contains('Non-UI performance cohorts') -or
    !$cohortHistoryWf.Contains('Invoke-NonUiCohortObservation.ps1') -or
    !$cohortHistoryWf.Contains('-DispatchNext')) {
    throw 'non-ui-cohort-history.yml must observe Main validation + in-flight Performance scale cohorts during cutover AND run a periodic main schedule sweep calling Invoke-MainValidation.ps1 -Stage Observe -DispatchNext.'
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
$remAB = Join-Path $work 'ab.git'
$remEmpty = Join-Path $work 'empty.git'
New-Item -ItemType Directory -Path "$repo\src\OrgExplorer.Desktop" -Force | Out-Null
& git -C $repo init --quiet -b main
& git init --bare --quiet -b main $remEmpty
Copy-Item -LiteralPath $remEmpty -Destination $remA -Recurse
Copy-Item -LiteralPath $remEmpty -Destination $remD -Recurse
Copy-Item -LiteralPath $remEmpty -Destination $remQ -Recurse
Copy-Item -LiteralPath $remEmpty -Destination $remAB -Recurse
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
    $remSchedQ = Join-Path $work 'hist-schedq.git'
    & git init --bare --quiet -b main $remSchedQ
    $qualSchedQ = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remSchedQ -Revision $revA `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 428 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 908 -ValidationRunAttempt 1 -QueuedMainDispatch -EnqueueTriggerEvent schedule -ClaimSeq 1 -EnqueueRunId 888 -EnqueueRunAttempt 1
    $null = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remAB -Revision $revA `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 425 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 905 -ValidationRunAttempt 1 -QueuedMainDispatch -ClaimSeq 1 -EnqueueRunId 885 -EnqueueRunAttempt 1
    $qualB = Add-ReleaseQualificationToHistory -WorkRoot $work -HistoryRemote $remAB -Revision $revB `
        -BootstrapRevision $revL -MainRevision $revB -ControllerHeadSha $revB `
        -CiRunId 426 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
        -ValidationRunId 906 -ValidationRunAttempt 1 -QueuedMainDispatch -ClaimSeq 2 -EnqueueRunId 886 -EnqueueRunAttempt 1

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
        stateMap = @{ 900 = $qualA; 901 = $qualD; 905 = $qualQ; 906 = $qualB; 908 = $qualSchedQ }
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
            '9' = (@{ schemaVersion = 1; sourceSha = $revA; tag = 'v0.1.1'; version = '0.1.1'; ciRunId = 420; verificationRunId = 900 } | ConvertTo-Json -Compress)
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
        manualDispatchRun = @{
            id = 780; run_attempt = 1; event = 'workflow_dispatch'; path = '.github/workflows/release.yml'; head_sha = $revB
            head_branch = 'main'; status = 'in_progress'; conclusion = $null
            repository = @{ full_name = 'geevensingh/org-explorer' }
            head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        manualCompletedRelRun = @{
            id = 780; run_attempt = 1; event = 'workflow_dispatch'; path = '.github/workflows/release.yml'; head_sha = $revB
            head_branch = 'main'; status = 'completed'; conclusion = 'success'
            repository = @{ full_name = 'geevensingh/org-explorer' }
            head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        manualCompletedRelJobs = @(
            @{ id = 7801; name = 'plan'; status = 'completed'; conclusion = 'success' },
            @{ id = 7802; name = 'publish'; status = 'completed'; conclusion = 'success' },
            @{ id = 7803; name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped' },
            @{ id = 7804; name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped' }
        )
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
        if ($args[0] -ceq 'release' -and $args[1] -ceq 'upload') {
            $tag = [string]$args[2]
            $uploaded = @()
            for ($i = 3; $i -lt $args.Count; $i++) {
                if ($args[$i] -ceq '--repo') { $i++; continue }
                $item = Get-Item -LiteralPath $args[$i]
                $uploaded += @{
                    name = $item.Name
                    size = $item.Length
                    digest = 'sha256:' + (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            }
            $fx.publishState.uploadedAssets = $uploaded
            return
        }
        if ($args[0] -cne 'api') { throw "Unexpected gh command: $($args[0])" }
        $ep = [string]$args[1]
        $method = 'GET'
        $inputFile = $null
        for ($i = 2; $i -lt $args.Count; $i++) {
            if ($args[$i] -ceq '--method' -and ($i + 1) -lt $args.Count) { $method = [string]$args[$i + 1]; $i++ }
            elseif ($args[$i] -ceq '--input' -and ($i + 1) -lt $args.Count) { $inputFile = [string]$args[$i + 1]; $i++ }
        }
        if ($method -cne 'GET') {
            $body = if ($inputFile) { Get-Content -LiteralPath $inputFile -Raw | ConvertFrom-Json } else { $null }
            if ($method -ceq 'POST' -and $ep -ceq 'repos/geevensingh/org-explorer/git/refs') {
                $tName = $body.ref -creplace '^refs/tags/', ''
                $fx.tagTargets[$tName] = $body.sha
                $fx.publishState.createdTag = $tName
                $fx.publishState.createdSha = $body.sha
                @{ ref = $body.ref; object = @{ type = 'commit'; sha = $body.sha } } | ConvertTo-Json -Depth 5 -Compress; return
            }
            if ($method -ceq 'POST' -and $ep -ceq 'repos/geevensingh/org-explorer/releases') {
                $fx.publishState.draft = @{ id = 555; draft = $true; prerelease = $false; tag_name = $body.tag_name; body = $body.body; assets = @() }
                $fx.publishState.draft | ConvertTo-Json -Depth 6 -Compress; return
            }
            if ($method -ceq 'PATCH' -and $ep -ceq 'repos/geevensingh/org-explorer/releases/555') {
                $fx.publishState.draft.draft = [bool]$body.draft
                $fx.publishState.published = $true
                $fx.publishState.draft | ConvertTo-Json -Depth 6 -Compress; return
            }
            throw "Unexpected workflow test write gh api call: $method $ep"
        }
        if ($ep -ceq 'repos/geevensingh/org-explorer/releases/555') {
            $d = $fx.publishState.draft.Clone()
            $d.assets = $fx.publishState.uploadedAssets
            $d | ConvertTo-Json -Depth 8 -Compress; return
        }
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
            '/actions/runs/780$' { $fx.manualDispatchRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/780/attempts/1$' { $fx.manualCompletedRelRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/780/attempts/1/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $fx.manualCompletedRelJobs }) -Depth 10 -Compress; return }
            '/actions/runs/420/attempts/2$' { $fx.manualRenewalCiRun | ConvertTo-Json -Depth 10 -Compress; return }
            '/actions/runs/420/attempts/2/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $fx.manualRenewalCiJobs }) -Depth 10 -Compress; return }
            '/actions/workflows/ci\.yml/runs\?' { @{ workflow_runs = @(if ($null -ne $fx.controllerCiRun) { $fx.controllerCiRun }) } | ConvertTo-Json -Depth 10 -Compress; return }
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
    $planA = Get-Content (Join-Path $repo '.artifacts\release-plan.json') -Raw | ConvertFrom-Json
    if (!$outAText.Contains('publish=true') -or !$outAText.Contains('version=0.1.1') -or
        !$outAText.Contains("candidate=$revA") -or !$outAText.Contains('ci-run-id=420') -or !$outAText.Contains('ci-run-attempt=2') -or
        !$outAText.Contains('validation-run-id=900') -or !$outAText.Contains('validation-run-attempt=1') -or
        $null -eq $planA.versionDecision -or $planA.versionDecision.previousVersion -cne '0.1.0' -or
        $planA.versionDecision.resolvedVersion -cne '0.1.1' -or $planA.versionDecision.bump -cne 'patch' -or
        @($planA.versionDecision.intents).Count -ne 0 -or @($planA.versionDecision.changedContracts).Count -ne 0 -or
        !$sumAText.Contains('Upstream Main validation qualification is authenticated') -or
        !$sumAText.Contains('Version decision') -or !$sumAText.Contains('`patch`') -or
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
        if ($AllowLocalFixture -and $Remote -cin @($remA, $remD, $remQ, $remSchedQ, $remAB, $remEmpty)) {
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

    # 1c. Scheduled-recovery main-push enqueue (enqueueTriggerEvent='schedule') completed via queue-drain (run 908)
    #     is discovered and authorized through release planning (publish=true)!
    $outSQ = Join-Path $work 'out-sq.txt'; $sumSQ = Join-Path $work 'sum-sq.md'
    $env:GITHUB_OUTPUT = $outSQ; $env:GITHUB_STEP_SUMMARY = $sumSQ
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remSchedQ; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
    $outSQText = Get-Content -LiteralPath $outSQ -Raw
    $sumSQText = Get-Content -LiteralPath $sumSQ -Raw
    if (!$outSQText.Contains('publish=true') -or !$outSQText.Contains('version=0.1.1') -or
        !$outSQText.Contains("candidate=$revA") -or !$outSQText.Contains('ci-run-id=428') -or !$outSQText.Contains('ci-run-attempt=1') -or
        !$outSQText.Contains('validation-run-id=908') -or !$outSQText.Contains('validation-run-attempt=1') -or
        !$sumSQText.Contains('Upstream Main validation qualification is authenticated')) {
        throw "Scheduled pending-qualification sweep failed to authorize scheduled-recovery main-push queue-drain run 908.`nOutputs:`n$outSQText`nSummary:`n$sumSQText"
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

    # Scheduled sweep fallback: when newest candidate B's live Main validation or live CI is confirmed non-passing,
    # visibly skip B and fall back to earlier qualified candidate A!
    $savedMvLatestB = $qualB.mvLatest.Clone()
    $savedCiLatestB = $qualB.ciLatest.Clone()
    try {
        $qualB.mvLatest.run_attempt = 2; $qualB.mvLatest.conclusion = 'failure'
        $outFallbackMv = Join-Path $work 'out-fb-mv.txt'; $sumFallbackMv = Join-Path $work 'sum-fb-mv.md'
        $env:GITHUB_OUTPUT = $outFallbackMv; $env:GITHUB_STEP_SUMMARY = $sumFallbackMv
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remAB; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
        $outFbMvText = Get-Content -LiteralPath $outFallbackMv -Raw
        $sumFbMvText = Get-Content -LiteralPath $sumFallbackMv -Raw
        if (!$outFbMvText.Contains('publish=true') -or !$outFbMvText.Contains("candidate=$revA") -or
            !$outFbMvText.Contains('validation-run-id=905') -or !$sumFbMvText.Contains($revB)) {
            throw "Scheduled sweep failed to skip live-failing B and fall back to earlier qualified A.`nOutputs:`n$outFbMvText`nSummary:`n$sumFbMvText"
        }

        $qualB.mvLatest = $savedMvLatestB.Clone()
        $qualB.ciLatest.run_attempt = 2; $qualB.ciLatest.conclusion = 'timed_out'
        $outFallbackCi = Join-Path $work 'out-fb-ci.txt'; $sumFallbackCi = Join-Path $work 'sum-fb-ci.md'
        $env:GITHUB_OUTPUT = $outFallbackCi; $env:GITHUB_STEP_SUMMARY = $sumFallbackCi
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remAB; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
        $outFbCiText = Get-Content -LiteralPath $outFallbackCi -Raw
        if (!$outFbCiText.Contains('publish=true') -or !$outFbCiText.Contains("candidate=$revA") -or
            !$outFbCiText.Contains('validation-run-id=905')) {
            throw "Scheduled sweep failed to skip live-CI-failing B and fall back to earlier qualified A.`nOutputs:`n$outFbCiText"
        }

        # Policy/auth failure on newest candidate B MUST fail closed immediately and NEVER fall back to A!
        $qualB.ciLatest = $savedCiLatestB.Clone()
        $qualB.mvLatest.head_repository = @{ id = 99; full_name = 'attacker/org-explorer' }
        $policyFailClosed = $false
        try {
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; RepositoryRoot = $repo; HistoryRemote = $remAB; AllowLocalFixture = $true; DownloadArtifact = $downloadStub }
        } catch { $policyFailClosed = $true }
        if (!$policyFailClosed) { throw 'Scheduled sweep fell back past a policy/auth error on newest candidate B instead of failing closed.' }
    } finally {
        $qualB.mvLatest = $savedMvLatestB
        $qualB.ciLatest = $savedCiLatestB
    }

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

    # 3. workflow_run Plan no-op for already-published or superseded first-parent main candidates,
    #    while preserving strict anti-rollback throwing in Publish mode!
    # (a) Candidate A is ALREADY published as v0.1.1 -> clean publish=false no-op!
    $global:ReleaseWorkflowFixture.tagTargets['v0.1.1'] = $revA
    $global:ReleaseWorkflowFixture.publishedReleases = @(
        @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'; tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) },
        @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'; tag_name = 'v0.1.1'; assets = @(@{ id = 9; name = 'release-provenance.json' }) }
    )
    $outAlreadyPub = Join-Path $work 'out-alreadypub.txt'; $sumAlreadyPub = Join-Path $work 'sum-alreadypub.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $env:GITHUB_OUTPUT = $outAlreadyPub; $env:GITHUB_STEP_SUMMARY = $sumAlreadyPub
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 900; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    $outAlreadyPubText = Get-Content -LiteralPath $outAlreadyPub -Raw
    $sumAlreadyPubText = Get-Content -LiteralPath $sumAlreadyPub -Raw
    if (!$outAlreadyPubText.Contains('publish=false') -or $outAlreadyPubText.Contains('publish=true') -or
        !$sumAlreadyPubText.Contains('Already published or superseded by a newer published release on main')) {
        throw "workflow_run Plan did not emit clean publish=false no-op for already-published candidate A.`nOutputs:`n$outAlreadyPubText`nSummary:`n$sumAlreadyPubText"
    }

    # (b) Newer B is ALREADY published as v0.1.1 -> late-finishing older first-parent main candidate A emits clean publish=false no-op in Plan!
    $global:ReleaseWorkflowFixture.tagTargets['v0.1.1'] = $revB
    $global:ReleaseWorkflowFixture.publishedReleases = @(
        @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'; tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) },
        @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'; tag_name = 'v0.1.1'; assets = @(@{ id = 8; name = 'release-provenance.json' }) }
    )
    $outSuperseded = Join-Path $work 'out-superseded.txt'; $sumSuperseded = Join-Path $work 'sum-superseded.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $env:GITHUB_OUTPUT = $outSuperseded; $env:GITHUB_STEP_SUMMARY = $sumSuperseded
    Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Plan'; ValidationRunId = 900; ValidationRunAttempt = 1; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    $outSupText = Get-Content -LiteralPath $outSuperseded -Raw
    $sumSupText = Get-Content -LiteralPath $sumSuperseded -Raw
    if (!$outSupText.Contains('publish=false') -or $outSupText.Contains('publish=true') -or
        !$sumSupText.Contains('Already published or superseded by a newer published release on main')) {
        throw "workflow_run Plan did not emit clean publish=false no-op for superseded candidate A.`nOutputs:`n$outSupText`nSummary:`n$sumSupText"
    }

    # (c) Publish mode MUST STILL fail closed with strict anti-rollback error when newer B is published and checkout is at older A!
    $repoAtA = Join-Path $work 'repo-at-a'
    & git clone --quiet $repo $repoAtA
    & git -C $repoAtA checkout --quiet $revA
    $rollbackCaught = $null
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{ Mode = 'Publish'; Candidate = $revA; ValidationRunId = 900; ValidationRunAttempt = 1; ExpectedVersion = '0.1.2'; RepositoryRoot = $repoAtA; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $rollbackCaught = $_.Exception.Message }
    if (!$rollbackCaught -or $rollbackCaught -notmatch 'roll back') {
        throw "Invoke-Release Publish failed to reject rollback of newer published B by older A: $rollbackCaught"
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

    # 4b. Separate trusted controller checkout (shallow at $revB == GITHUB_WORKFLOW_SHA) + candidate checkout (full at $revA)
    #     via -CandidateRoot runs all release gates from controller while verifying and packaging <candidateDir>!
    $ctrlDir = Join-Path $work 'pub-controller'
    $candDir = Join-Path $work 'pub-candidate'
    & git clone --quiet --depth 1 "file:///$($repo.Replace('\', '/'))" $ctrlDir
    & git clone --quiet $repo $candDir
    & git -C $candDir checkout --quiet $revA
    $ctrlTrustMarker = Join-Path $work 'ctrl-trust-verified.txt'
    $candPkgMarker = Join-Path $work 'cand-packaged.txt'
    # Commit trusted trust-verifier stub in a separate controller checkout is NOT needed because we can place it on a dedicated controller commit OR copy into clean controller commit!
    New-Item -ItemType Directory -Path "$ctrlDir\tests" -Force | Out-Null
    @"
param([Parameter(Mandatory)][string]`$Assembly, [Parameter(Mandatory)][string]`$Configuration)
@(`$Assembly, `$Configuration) -join "`n" | Set-Content -LiteralPath '$ctrlTrustMarker' -Encoding utf8NoBOM
"@ | Set-Content -LiteralPath "$ctrlDir\tests\Update.Trust.Tests.ps1" -Encoding utf8NoBOM
    & git -C $ctrlDir add --all
    & git -C $ctrlDir -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controller trust verifier stub'
    $ctrlHead = (& git -C $ctrlDir rev-parse HEAD).Trim()

    # Add Package-Windows.ps1 stub onto $candDir without dirtying git status (put it in .git/info/exclude so candidate stays clean at exact $revA!).
    New-Item -ItemType Directory -Path "$candDir\eng" -Force | Out-Null
    'eng/Package-Windows.ps1' | Add-Content -LiteralPath (Join-Path $candDir '.git\info\exclude')
    @"
param([Parameter(Mandatory)][string]`$Version)
`$ErrorActionPreference = 'Stop'
`$candRoot = (Resolve-Path (Join-Path `$PSScriptRoot '..')).Path
`$pub = Join-Path `$candRoot ".artifacts\installer\`$Version\publish"
`$rel = Join-Path `$candRoot ".artifacts\installer\`$Version\releases"
New-Item -ItemType Directory -Path `$pub, `$rel -Force | Out-Null
[IO.File]::WriteAllBytes((Join-Path `$pub 'OrgExplorer.Desktop.dll'), [Text.Encoding]::UTF8.GetBytes('dll'))
foreach (`$fn in @('geevensingh.OrgExplorer-win-Setup.exe', "geevensingh.OrgExplorer-`$Version-full.nupkg", 'geevensingh.OrgExplorer-win-Portable.zip')) {
    [IO.File]::WriteAllBytes((Join-Path `$rel `$fn), [Text.Encoding]::UTF8.GetBytes('pkg'))
}
`$pkg = Get-Item (Join-Path `$rel "geevensingh.OrgExplorer-`$Version-full.nupkg")
`$sha256 = (Get-FileHash `$pkg.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
`$sha1 = (Get-FileHash `$pkg.FullName -Algorithm SHA1).Hash
@{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Version = `$Version; Type = 'Full'; FileName = `$pkg.Name; SHA1 = `$sha1; SHA256 = `$sha256; Size = `$pkg.Length }) } |
    ConvertTo-Json -Depth 5 | Set-Content (Join-Path `$rel 'releases.win.json') -Encoding utf8NoBOM
@(
    @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
    @{ Type = 'Full'; RelativeFileName = `$pkg.Name },
    @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
) | ConvertTo-Json -Depth 5 | Set-Content (Join-Path `$rel 'assets.win.json') -Encoding utf8NoBOM
"`$sha1 `$(`$pkg.Name) `$(`$pkg.Length)" | Set-Content (Join-Path `$rel 'RELEASES') -Encoding utf8NoBOM
`$metaArtifacts = @(Get-ChildItem `$rel -File | Sort-Object Name | ForEach-Object {
    [ordered]@{ fileName = `$_.Name; size = `$_.Length; sha256 = (Get-FileHash `$_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
})
@{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = `$Version; platform = 'win-x64'; channel = 'win'; artifacts = `$metaArtifacts } |
    ConvertTo-Json -Depth 6 | Set-Content (Join-Path `$rel 'package-metadata.json') -Encoding utf8NoBOM
`$candRoot | Set-Content -LiteralPath '$candPkgMarker' -Encoding utf8NoBOM
"@ | Set-Content -LiteralPath "$candDir\eng\Package-Windows.ps1" -Encoding utf8NoBOM

    $global:ReleaseWorkflowFixture.publishState = @{ uploadedAssets = @(); draft = $null; published = $false; createdTag = ''; createdSha = '' }
    $savedKeyId = [Environment]::GetEnvironmentVariable('ORG_EXPLORER_UPDATE_KEY_ID')
    $savedPrivKey = [Environment]::GetEnvironmentVariable('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8')
    try {
        $env:GITHUB_WORKFLOW_SHA = $ctrlHead
        $env:ORG_EXPLORER_UPDATE_KEY_ID = 'wf-ren-key'
        $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = [Convert]::ToBase64String($renTrustKey.ExportPkcs8PrivateKey())
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Publish'; Candidate = $revA; ValidationRunId = 900; ValidationRunAttempt = 1; ExpectedVersion = '0.1.1'
            RepositoryRoot = $ctrlDir; CandidateRoot = $candDir; HistoryRemote = $remA; AllowLocalFixture = $true
        }
        $packagedRoot = (Get-Content -LiteralPath $candPkgMarker -Raw).Trim()
        $trustLines = @(Get-Content -LiteralPath $ctrlTrustMarker)
        if (!$global:ReleaseWorkflowFixture.publishState.published -or
            $global:ReleaseWorkflowFixture.publishState.createdTag -cne 'v0.1.1' -or
            $global:ReleaseWorkflowFixture.publishState.createdSha -cne $revA -or
            $packagedRoot -cne (Resolve-Path -LiteralPath $candDir).Path -or
            $trustLines.Count -ne 2 -or
            !$trustLines[0].StartsWith((Resolve-Path -LiteralPath $candDir).Path, [StringComparison]::OrdinalIgnoreCase) -or
            !$trustLines[1].StartsWith((Resolve-Path -LiteralPath $candDir).Path, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Invoke-Release -Mode Publish -CandidateRoot failed to execute gates from controller while verifying and packaging candidateDir."
        }
        # Controller SHA mismatch must fail closed when -CandidateRoot is supplied!
        $env:GITHUB_WORKFLOW_SHA = $revB
        $ctrlMismatchRejected = $false
        try {
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
                Mode = 'Publish'; Candidate = $revA; ValidationRunId = 900; ValidationRunAttempt = 1; ExpectedVersion = '0.1.1'
                RepositoryRoot = $ctrlDir; CandidateRoot = $candDir; HistoryRemote = $remA; AllowLocalFixture = $true
            }
        } catch { $ctrlMismatchRejected = $true }
        if (!$ctrlMismatchRejected) { throw 'Invoke-Release -Mode Publish -CandidateRoot accepted controller checkout differing from GITHUB_WORKFLOW_SHA.' }

        # 4c. End-to-end manual CI workflow_dispatch Plan & Publish (passing retry-composed main-push CI 420/2 for $revA)!
        $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
        $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
        $env:GITHUB_REF = 'refs/heads/main'
        $env:GITHUB_RUN_ID = '780'
        $env:GITHUB_RUN_ATTEMPT = '1'
        $env:GITHUB_WORKFLOW_SHA = $revB

        # (a) Plan with blank candidate resolves head_sha ($revA) from CI run 420 attempt 2 without touching ci-health-data!
        $outManAuto = Join-Path $work 'out-man-auto.txt'; $sumManAuto = Join-Path $work 'sum-man-auto.md'
        $env:GITHUB_OUTPUT = $outManAuto; $env:GITHUB_STEP_SUMMARY = $sumManAuto
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; Candidate = ''; RepositoryRoot = $repo; AllowLocalFixture = $true
        }
        $outManAutoText = Get-Content -LiteralPath $outManAuto -Raw
        $sumManAutoText = Get-Content -LiteralPath $sumManAuto -Raw
        $planManAuto = Get-Content (Join-Path $repo '.artifacts\release-plan.json') -Raw | ConvertFrom-Json
        if (!$outManAutoText.Contains('publish=true') -or !$outManAutoText.Contains('version=0.1.1') -or
            !$outManAutoText.Contains("candidate=$revA") -or !$outManAutoText.Contains('ci-run-id=420') -or
            !$outManAutoText.Contains('ci-run-attempt=2') -or
            ($outManAutoText -cnotmatch '(?m)^validation-run-id=\r?$') -or
            ($outManAutoText -cnotmatch '(?m)^validation-run-attempt=\r?$') -or
            !$planManAuto.manualCiDispatch -or $planManAuto.mainValidationRun -ne $false -or $planManAuto.releaseRunId -ne 780 -or
            $null -eq $planManAuto.versionDecision -or $planManAuto.versionDecision.previousVersion -cne '0.1.0' -or
            $planManAuto.versionDecision.resolvedVersion -cne '0.1.1' -or $planManAuto.versionDecision.bump -cne 'patch' -or
            @($planManAuto.versionDecision.intents).Count -ne 0 -or @($planManAuto.versionDecision.changedContracts).Count -ne 0 -or
            !$sumManAutoText.Contains('Owner-dispatched trusted main CI is authenticated') -or
            !$sumManAutoText.Contains('Version decision') -or !$sumManAutoText.Contains('`patch`') -or
            $sumManAutoText.Contains('Upstream Main validation qualification')) {
            throw "Manual CI workflow_dispatch Plan (blank candidate) failed.`nOutputs:`n$outManAutoText`nSummary:`n$sumManAutoText"
        }

        # (b) Plan with explicit matching candidate succeeds identically!
        $outManExp = Join-Path $work 'out-man-exp.txt'; $sumManExp = Join-Path $work 'sum-man-exp.md'
        $env:GITHUB_OUTPUT = $outManExp; $env:GITHUB_STEP_SUMMARY = $sumManExp
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; Candidate = $revA; RepositoryRoot = $repo; AllowLocalFixture = $true
        }
        $outManExpText = Get-Content -LiteralPath $outManExp -Raw
        if (!$outManExpText.Contains('publish=true') -or !$outManExpText.Contains("candidate=$revA")) {
            throw "Manual CI workflow_dispatch Plan (explicit candidate) failed.`nOutputs:`n$outManExpText"
        }

        # (c) Plan with docs-only candidate ($revD, CI run 421/1) emits clean publish=false no-op with honest manual-CI summary!
        $outManDocs = Join-Path $work 'out-man-docs.txt'; $sumManDocs = Join-Path $work 'sum-man-docs.md'
        $env:GITHUB_OUTPUT = $outManDocs; $env:GITHUB_STEP_SUMMARY = $sumManDocs
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Plan'; CiRunId = '421'; CiRunAttempt = '1'; Candidate = ''; RepositoryRoot = $repo; AllowLocalFixture = $true
        }
        $outManDocsText = Get-Content -LiteralPath $outManDocs -Raw
        $sumManDocsText = Get-Content -LiteralPath $sumManDocs -Raw
        if (!$outManDocsText.Contains('publish=false') -or !$outManDocsText.Contains("candidate=$revD") -or
            !$sumManDocsText.Contains('Trusted main CI succeeded for this candidate (manual CI dispatch; Main validation not run)') -or
            $sumManDocsText.Contains('Upstream Main validation qualification')) {
            throw "Manual CI workflow_dispatch Plan (docs-only) failed.`nOutputs:`n$outManDocsText`nSummary:`n$sumManDocsText"
        }

        # (d) Plan for already-published / superseded candidate emits clean publish=false expected no-op,
        #     while Publish mode strictly refuses rollback and already-published candidates!
        $global:ReleaseWorkflowFixture.tagTargets['v0.1.1'] = $revB
        $global:ReleaseWorkflowFixture.publishedReleases = @(
            @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'; tag_name = 'v0.1.0'; assets = @(@{ id = 7; name = 'release-provenance.json' }) },
            @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'; tag_name = 'v0.1.1'; assets = @(@{ id = 8; name = 'release-provenance.json' }) }
        )
        $outManSup = Join-Path $work 'out-man-sup.txt'; $sumManSup = Join-Path $work 'sum-man-sup.md'
        $env:GITHUB_OUTPUT = $outManSup; $env:GITHUB_STEP_SUMMARY = $sumManSup
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true
        }
        $outManSupText = Get-Content -LiteralPath $outManSup -Raw
        if (!$outManSupText.Contains('publish=false') -or $outManSupText.Contains('publish=true')) {
            throw "Manual CI workflow_dispatch Plan did not emit clean no-op for superseded candidate A.`nOutputs:`n$outManSupText"
        }
        $manRollbackErr = $null
        try {
            $env:GITHUB_WORKFLOW_SHA = $ctrlHead
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
                Mode = 'Publish'; Candidate = $revA; CiRunId = '420'; CiRunAttempt = '2'; ExpectedVersion = '0.1.2'
                RepositoryRoot = $ctrlDir; CandidateRoot = $candDir; AllowLocalFixture = $true
            }
        } catch { $manRollbackErr = $_.Exception.Message }
        if (!$manRollbackErr -or $manRollbackErr -notmatch 'roll back') {
            throw "Manual CI workflow_dispatch Publish failed to refuse rollback of newer B by older A: $manRollbackErr"
        }
        $global:ReleaseWorkflowFixture.tagTargets['v0.1.1'] = $revA
        $global:ReleaseWorkflowFixture.publishedReleases[1].assets[0].id = 9
        $manAlreadyPubErr = $null
        try {
            Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
                Mode = 'Publish'; Candidate = $revA; CiRunId = '420'; CiRunAttempt = '2'; ExpectedVersion = '0.1.2'
                RepositoryRoot = $ctrlDir; CandidateRoot = $candDir; AllowLocalFixture = $true
            }
        } catch { $manAlreadyPubErr = $_.Exception.Message }
        if (!$manAlreadyPubErr -or $manAlreadyPubErr -notmatch 'already-published') {
            throw "Manual CI workflow_dispatch Publish failed to refuse replacing already-published candidate A: $manAlreadyPubErr"
        }
        $global:ReleaseWorkflowFixture.publishedReleases = @($global:ReleaseWorkflowFixture.publishedReleases[0])
        $env:GITHUB_WORKFLOW_SHA = $revB

        # (e) Refusals: non-main ref, mismatched candidate, non-push/PR/failed CI, off-mainline candidate, invalid CI inputs, wrong dispatch run event!
        $sideTree = (& git -C $repo rev-parse "$revA^{tree}").Trim()
        $offMainRev = (& git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $sideTree -p $revL -m 'Off-mainline side commit').Trim()
        foreach ($badMan in @(
            @{ name = 'non-main-ref'; apply = { $env:GITHUB_REF = 'refs/heads/feature' }; restore = { $env:GITHUB_REF = 'refs/heads/main' }; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'mismatched-candidate'; apply = {}; restore = {}; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; Candidate = $revB; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'off-mainline-candidate'; apply = { $qualA.ciExact.head_sha = $offMainRev; $qualA.ciLatest.head_sha = $offMainRev }; restore = { $qualA.ciExact.head_sha = $revA; $qualA.ciLatest.head_sha = $revA }; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'missing-ci-run-id'; apply = {}; restore = {}; p = @{ Mode = 'Plan'; CiRunId = ''; CiRunAttempt = '1'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'invalid-ci-attempt'; apply = {}; restore = {}; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '0'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'pr-ci-run'; apply = { $qualA.ciExact.event = 'pull_request'; $qualA.ciLatest.event = 'pull_request' }; restore = { $qualA.ciExact.event = 'push'; $qualA.ciLatest.event = 'push' }; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'failed-ci-run'; apply = { $qualA.ciExact.conclusion = 'failure'; $qualA.ciLatest.conclusion = 'failure' }; restore = { $qualA.ciExact.conclusion = 'success'; $qualA.ciLatest.conclusion = 'success' }; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true } },
            @{ name = 'wrong-release-run-event'; apply = { $global:ReleaseWorkflowFixture.manualDispatchRun.event = 'pull_request' }; restore = { $global:ReleaseWorkflowFixture.manualDispatchRun.event = 'workflow_dispatch' }; p = @{ Mode = 'Plan'; CiRunId = '420'; CiRunAttempt = '2'; RepositoryRoot = $repo; AllowLocalFixture = $true } }
        )) {
            & $badMan.apply
            $badManRej = $false
            try { Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" $badMan.p } catch { $badManRej = $true }
            & $badMan.restore
            if (!$badManRej) { throw "Manual CI workflow_dispatch accepted invalid case: $($badMan.name)" }
        }

        # (f) Full end-to-end manual CI workflow_dispatch Publish with -CandidateRoot!
        $candRelDir = Join-Path $candDir '.artifacts\installer\0.1.1'
        if (Test-Path -LiteralPath $candRelDir) { Remove-Item -LiteralPath $candRelDir -Recurse -Force }
        $global:ReleaseWorkflowFixture.publishState = @{ uploadedAssets = @(); draft = $null; published = $false; createdTag = ''; createdSha = '' }
        $env:GITHUB_WORKFLOW_SHA = $ctrlHead
        $env:ORG_EXPLORER_UPDATE_KEY_ID = 'wf-ren-key'
        $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = [Convert]::ToBase64String($renTrustKey.ExportPkcs8PrivateKey())
        Invoke-WorkflowScript "$root\eng\Invoke-Release.ps1" @{
            Mode = 'Publish'; Candidate = $revA; CiRunId = '420'; CiRunAttempt = '2'; ExpectedVersion = '0.1.1'
            RepositoryRoot = $ctrlDir; CandidateRoot = $candDir; AllowLocalFixture = $true
        }
        $manPublishedProv = Get-Content (Join-Path $candDir '.artifacts\installer\0.1.1\releases\release-provenance.json') -Raw | ConvertFrom-Json
        $manDraftBody = [string]$global:ReleaseWorkflowFixture.publishState.draft.body
        if (!$global:ReleaseWorkflowFixture.publishState.published -or
            $global:ReleaseWorkflowFixture.publishState.createdTag -cne 'v0.1.1' -or
            $global:ReleaseWorkflowFixture.publishState.createdSha -cne $revA -or
            ($manPublishedProv.PSObject.Properties.Name -ccontains 'upstreamQualification') -or
            $manPublishedProv.manualCiDispatch.source -cne 'manual-ci-dispatch' -or
            $manPublishedProv.manualCiDispatch.ciRunId -ne 420 -or $manPublishedProv.manualCiDispatch.ciRunAttempt -ne 2 -or
            $manPublishedProv.manualCiDispatch.releaseRunId -ne 780 -or $manPublishedProv.manualCiDispatch.releaseRunAttempt -ne 1 -or
            $manPublishedProv.manualCiDispatch.mainValidationRun -ne $false -or
            !$manDraftBody.Contains('Trusted main CI: 420 (attempt 2). Owner-dispatched release run: 780 (attempt 1; Main validation not run).') -or
            $manDraftBody.Contains('Authoritative Main validation')) {
            throw "Manual CI workflow_dispatch Publish did not produce honest manualCiDispatch provenance and release body.`nBody:`n$manDraftBody"
        }
    } finally {
        $env:GITHUB_EVENT_NAME = 'workflow_run'
        $env:GITHUB_WORKFLOW_SHA = $revB
        [Environment]::SetEnvironmentVariable('ORG_EXPLORER_UPDATE_KEY_ID', $savedKeyId)
        [Environment]::SetEnvironmentVariable('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', $savedPrivKey)
    }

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
    # Reject due renewal when controller main has no passing push CI!
    $savedControllerCiRun = $global:ReleaseWorkflowFixture.controllerCiRun
    $global:ReleaseWorkflowFixture.controllerCiRun = $null
    $dueMissingCiRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $dueMissingCiRejected = ($_.Exception.Message -match 'Renewal controller main has no successful trusted push CI') }
    if (!$dueMissingCiRejected) { throw 'Invoke-MetadataRenewal Plan accepted a due renewal when controller main lacked passing push CI.' }

    # Fresh (> 7 days remaining) manifest: scheduled Plan emits clean renew=false even when controller main has no passing push CI!
    Remove-Item (Join-Path $renPkgDir 'org-explorer-update.win-x64.json'), (Join-Path $renPkgDir 'release-provenance.json')
    $null = New-SignedReleaseManifest -ReleaseDirectory $renPkgDir -Version '0.1.0' -Key $renTrustKey -KeyId 'wf-ren-key' -Now ([DateTimeOffset]::UtcNow)
    New-ReleaseProvenance -Plan $renProdPlan -ReleaseDirectory $renPkgDir -CiRunId 420 -VerificationRunId 900 -Qualification $renProdQual
    $freshRenProdAssets = @(Get-ReleaseInventory $renPkgDir | ForEach-Object {
        @{ id = if ($_.fileName -ceq 'release-provenance.json') { 71 } elseif ($_.fileName -ceq 'org-explorer-update.win-x64.json') { 72 } else { 73 }
           name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
    })
    $freshRenProdRel = @{ id = 70; draft = $false; prerelease = $false; published_at = '2026-11-01T00:00:00Z'; tag_name = 'v0.1.0'; assets = $freshRenProdAssets }
    $global:ReleaseWorkflowFixture.publishedReleases = @($freshRenProdRel)
    $global:ReleaseWorkflowFixture.latestRelease = $freshRenProdRel
    $global:ReleaseWorkflowFixture.provByAssetId['71'] = Get-Content (Join-Path $renPkgDir 'release-provenance.json') -Raw
    $global:ReleaseWorkflowFixture.provByAssetId['72'] = Get-Content (Join-Path $renPkgDir 'org-explorer-update.win-x64.json') -Raw
    $outFreshRen = Join-Path $work 'out-fresh-ren.txt'
    $env:GITHUB_OUTPUT = $outFreshRen
    Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    $outFreshRenText = Get-Content -LiteralPath $outFreshRen -Raw
    if (!$outFreshRenText.Contains('renew=false') -or $outFreshRenText.Contains('renew=true')) {
        throw "Invoke-MetadataRenewal Plan did not emit clean renew=false for a fresh manifest without controller main push CI.`nOutputs:`n$outFreshRenText"
    }
    # Restore due manifest and controller CI for subsequent 5b test.
    $global:ReleaseWorkflowFixture.controllerCiRun = $savedControllerCiRun
    Remove-Item (Join-Path $renPkgDir 'org-explorer-update.win-x64.json')
    $null = New-SignedReleaseManifest -ReleaseDirectory $renPkgDir -Version '0.1.0' -Key $renTrustKey -KeyId 'wf-ren-key' -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
    $global:ReleaseWorkflowFixture.provByAssetId['72'] = Get-Content (Join-Path $renPkgDir 'org-explorer-update.win-x64.json') -Raw

    # Reject non-schedule trigger on Invoke-MetadataRenewal.ps1!
    $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
    $nonSchedRejected = $false
    try {
        Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remA; AllowLocalFixture = $true }
    } catch { $nonSchedRejected = $true }
    if (!$nonSchedRejected) { throw 'Invoke-MetadataRenewal accepted non-schedule trigger.' }

    # 5b. Scheduled Invoke-MetadataRenewal.ps1 Plan for a release originally published via manual-CI dispatch!
    $global:ReleaseWorkflowFixture.manualRenewalCiRun = $qualA.ciExact.Clone()
    $global:ReleaseWorkflowFixture.manualRenewalCiJobs = @($qualA.ciJobs | ForEach-Object { $_.Clone() })
    Remove-Item (Join-Path $renPkgDir 'release-provenance.json')
    $manRenProdDispatch = [ordered]@{
        source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
        workflowPath = '.github/workflows/release.yml'; releaseRunId = [long]780; releaseRunAttempt = 1
        ciWorkflowPath = '.github/workflows/ci.yml'; candidate = $revA; ciRunId = [long]420; ciRunAttempt = 2
        mainValidationRun = $false
    }
    New-ReleaseProvenance -Plan $renProdPlan -ReleaseDirectory $renPkgDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manRenProdDispatch
    $manRenProdAssets = @(Get-ReleaseInventory $renPkgDir | ForEach-Object {
        @{ id = if ($_.fileName -ceq 'release-provenance.json') { 71 } elseif ($_.fileName -ceq 'org-explorer-update.win-x64.json') { 72 } else { 73 }
           name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
    })
    $manRenProdRel = @{ id = 75; draft = $false; prerelease = $false; published_at = '2026-11-01T00:00:00Z'; tag_name = 'v0.1.0'; assets = $manRenProdAssets }
    $global:ReleaseWorkflowFixture.publishedReleases = @($manRenProdRel)
    $global:ReleaseWorkflowFixture.latestRelease = $manRenProdRel
    $global:ReleaseWorkflowFixture.provByAssetId['71'] = Get-Content (Join-Path $renPkgDir 'release-provenance.json') -Raw
    $outManRen = Join-Path $work 'out-man-ren.txt'
    $env:GITHUB_EVENT_NAME = 'schedule'
    $env:GITHUB_OUTPUT = $outManRen
    Invoke-WorkflowScript "$root\eng\Invoke-MetadataRenewal.ps1" @{ Mode = 'Plan'; ControllerRevision = $revB; RepositoryRoot = $repo; HistoryRemote = $remEmpty; AllowLocalFixture = $true }
    $outManRenText = Get-Content -LiteralPath $outManRen -Raw
    if (!$outManRenText.Contains('renew=true') -or !$outManRenText.Contains("product-revision=$revA") -or
        !$outManRenText.Contains('previous-publication=v0.1.0') -or !$outManRenText.Contains('qualification-source=manual-ci-dispatch')) {
        throw "Invoke-MetadataRenewal Plan failed to authenticate manual-CI product release for renewal.`nOutputs:`n$outManRenText"
    }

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
