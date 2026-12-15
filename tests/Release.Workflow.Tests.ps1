$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\Release.ps1"

$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Workflow contract accepted $Reason."
}

# 1. Cross-workflow topology across .github/workflows/*.yml
$workflowDir = Join-Path $root '.github\workflows'
$allWorkflows = @{}
foreach ($wfFile in @(Get-ChildItem -LiteralPath $workflowDir -Filter '*.yml' -File)) {
    $allWorkflows[$wfFile.Name] = Get-Content -LiteralPath $wfFile.FullName -Raw
}
$expectedWorkflows = @('ci.yml', 'installer-verification.yml', 'release-verification.yml', 'release.yml', 'scale-verification.yml')
Assert ((($allWorkflows.Keys | Sort-Object) -join ',') -ceq ($expectedWorkflows -join ',')) `
    "Expected exactly 5 workflows ($($expectedWorkflows -join ', ')); found: $(($allWorkflows.Keys | Sort-Object) -join ', ')"

$scheduledWorkflows = @($allWorkflows.Keys | Where-Object { $allWorkflows[$_] -match '(?m)^  schedule:' } | Sort-Object)
Assert (($scheduledWorkflows -join ',') -ceq 'release.yml,scale-verification.yml') `
    "Only release.yml and scale-verification.yml may declare schedule triggers; found: $($scheduledWorkflows -join ', ')"

$ciTriggered = @($allWorkflows.Keys | Where-Object { $allWorkflows[$_] -match 'workflows:\s*\[[^\]]*Continuous integration' } | Sort-Object)
Assert (($ciTriggered -join ',') -ceq 'release.yml') `
    "Only release.yml may trigger on Continuous integration completion; found: $($ciTriggered -join ', ')"

foreach ($wfName in $allWorkflows.Keys) {
    $text = $allWorkflows[$wfName]
    Assert (!$text.Contains('ci-health-data')) "Workflow $wfName must have zero ci-health-data references."
    Assert (!$text.Contains('actions/attest@')) "Workflow $wfName must not use retired cleanup signing attestations."
    Assert ($text -notmatch '(?i)--clobber|--force|secrets:\s*inherit') "Workflow $wfName must not use force/clobber or implicit secrets: inherit."
    if ($wfName -cne 'release.yml') {
        Assert (!$text.Contains('ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8') -and
            !$text.Contains('Invoke-Release.ps1 -Mode Publish') -and
            !$text.Contains('Invoke-MetadataRenewal.ps1 -Mode Publish')) `
            "Non-release workflow $wfName must never access signing keys or publish."
    }
}

# 2. release.yml single-hop + inline scale + hotfix bypass + once-daily renewal contract
$release = $allWorkflows['release.yml']
foreach ($required in @(
    'workflows: [Continuous integration]', 'types: [completed]', 'branches: [main]',
    "'org-explorer-production-release'", 'org-explorer-production-release-ignored-', 'cancel-in-progress: false',
    "github.event_name == 'workflow_run'",
    "github.event.workflow_run.event == 'push'",
    'github.event.workflow_run.head_repository.full_name == github.repository',
    "github.repository == 'geevensingh/org-explorer'",
    "github.event.workflow_run.conclusion == 'success'",
    "github.event.workflow_run.head_branch == 'main'",
    "cron: '17 9 * * *'",
    'workflow_dispatch:', 'ci_run_id:', 'ci_run_attempt:', 'candidate:', 'skip_scale:', 'hotfix_reason:',
    "github.event_name == 'workflow_dispatch'", "github.ref == 'refs/heads/main'",
    'uses: ./.github/workflows/scale-verification.yml',
    'candidate: ${{ needs.plan.outputs.candidate }}',
    "needs.plan.outputs.publish == 'true' && needs.plan.outputs.skip_scale != 'true'",
    'needs: [plan, scale]',
    "!cancelled() && needs.plan.result == 'success' && needs.plan.outputs.publish == 'true' && (needs.scale.result == 'success' || (needs.plan.outputs.skip_scale == 'true' && needs.scale.result == 'skipped'))",
    "!cancelled() && needs.renewal-plan.result == 'success' && needs.renewal-plan.outputs.renew == 'true'",
    'ref: ${{ github.workflow_sha }}', 'ref: ${{ needs.plan.outputs.candidate }}', 'fetch-depth: 0', 'persist-credentials: false',
    'path: controller', 'path: candidate',
    'secrets.ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'vars.ORG_EXPLORER_UPDATE_KEY_ID',
    'Invoke-Release.ps1 -Mode Plan',
    '.\controller\eng\Invoke-Release.ps1 -Mode Publish -CandidateRoot candidate',
    'renewal-plan:', 'renew-metadata:',
    'Invoke-MetadataRenewal.ps1 -Mode Plan', 'Invoke-MetadataRenewal.ps1 -Mode Publish'
)) {
    Assert ($release.Contains($required)) "release.yml missing required contract: $required"
}
Assert (!$release.Contains('always()')) 'release.yml must use !cancelled() instead of always() on publish and renew-metadata.'
Assert ($release -notmatch '(?m)^  (pull_request|push):') 'release.yml must have no PR/push trigger.'
Assert ($release -notmatch '(?m)^\s+environment:') 'release.yml must have no post-merge manual approval pause.'
Assert (!$release.Contains('Main validation')) 'release.yml must not reference retired Main validation.'
$scaleJobBlock = [regex]::Match($release, '(?ms)^  scale:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($scaleJobBlock -and $scaleJobBlock.Contains('contents: read') -and !$scaleJobBlock.Contains('secrets') -and !$scaleJobBlock.Contains('contents: write')) `
    'release.yml scale job must run with read-only permissions and zero signing secrets.'
$planBlock = [regex]::Match($release, '(?ms)^  plan:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($planBlock.Contains("github.event_name == 'schedule'") -and $planBlock.Contains("github.ref == 'refs/heads/main'") -and
    $planBlock.Contains('.\eng\Invoke-Release.ps1 -Mode Plan')) `
    'plan job must run on main schedule to recover coalesced qualified main candidates.'
$renewalPlanBlock = [regex]::Match($release, '(?ms)^  renewal-plan:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($renewalPlanBlock.Contains('needs: [plan, scale, publish]') -and
    $renewalPlanBlock.Contains('!cancelled()') -and
    $renewalPlanBlock.Contains("github.event_name == 'schedule'") -and
    $renewalPlanBlock.Contains("github.ref == 'refs/heads/main'") -and
    $renewalPlanBlock.Contains("needs.publish.result != 'success'")) `
    'renewal-plan must run on main schedule after plan/scale/publish whenever product publication did not succeed.'

# 3. scale-verification.yml unified reusable + nightly + manual contract
$scaleWf = $allWorkflows['scale-verification.yml']
foreach ($required in @(
    'workflow_call:', 'schedule:', "cron: '17 7 * * *'", 'workflow_dispatch:', 'candidate:',
    'higher-tier-graph:', 'name: Higher-tier reporting graph',
    'non-ui-performance:', 'name: Non-UI 10K performance',
    'ui-scale-prefix:', 'name: UI 10K scale (prefix)',
    'ui-scale-tail:', 'name: UI 10K scale (tail)', 'needs: [ui-scale-prefix]',
    'timeout-minutes: 25', 'Category=HigherTierGraph',
    'Run-Performance.ps1', 'Run-UiScale.ps1',
    'ui-scale-prefix-handoff-${{ github.run_id }}'
)) {
    Assert ($scaleWf.Contains($required)) "scale-verification.yml missing required contract: $required"
}
foreach ($forbidden in @('probe-guard', 'cleanup_signing_probe', 'prefix_only_diagnostic', 'extended_observation',
    'UI_SCALE_SOURCE_TREE', 'UI_SCALE_ENG_TREE', 'UI_SCALE_WORKFLOW_BLOB', 'Invoke-ScaleWorker', 'Assert-UiScaleUnion')) {
    Assert (!$scaleWf.Contains($forbidden)) "scale-verification.yml must not retain retired plumbing: $forbidden"
}

$uiScalePath = Join-Path $root 'eng\Run-UiScale.ps1'
$uiScaleText = Get-Content -LiteralPath $uiScalePath -Raw
$usTokens = $null; $usErrors = $null
$usAst = [Management.Automation.Language.Parser]::ParseFile($uiScalePath, [ref]$usTokens, [ref]$usErrors)
Assert ($usErrors.Count -eq 0) "Parse errors in Run-UiScale.ps1: $($usErrors -join '; ')"
$envKeysAssign = $usAst.Find({
    param($n)
    $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -ceq '$envKeys'
}, $true)
Assert ($null -ne $envKeysAssign -and $envKeysAssign.Right.Extent.Text.Contains("'SCALE_DEADLINE_AT'")) `
    'Run-UiScale.ps1 must include SCALE_DEADLINE_AT in $envKeys so it is restored/cleared in finally.'
Assert ($uiScaleText.Contains("if ([string]::IsNullOrWhiteSpace(`$env:SCALE_DEADLINE_AT))") -and
    $uiScaleText.Contains("`$env:SCALE_DEADLINE_AT = [DateTimeOffset]::UtcNow.AddMinutes(25).ToString('O')")) `
    'Run-UiScale.ps1 must supply a 25-minute round-trip SCALE_DEADLINE_AT before launching OrgExplorer.Desktop.Smoke.'
Assert ($uiScaleText.IndexOf('$env:SCALE_DEADLINE_AT =') -lt $uiScaleText.IndexOf('OrgExplorer.Desktop.Smoke')) `
    'Run-UiScale.ps1 must set SCALE_DEADLINE_AT before invoking OrgExplorer.Desktop.Smoke.'
$parsedDeadline = [DateTimeOffset]::MinValue
Assert ([DateTimeOffset]::TryParseExact([DateTimeOffset]::UtcNow.AddMinutes(25).ToString('O'), 'O',
    [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsedDeadline)) `
    'Run-UiScale.ps1 SCALE_DEADLINE_AT format must parse with exact round-trip format O.'

# 4. Standalone release-verification.yml + Test-ReleaseCandidate.ps1 isolation contract
$verification = $allWorkflows['release-verification.yml']
foreach ($required in @(
    'workflow_dispatch:', 'contents: read', 'Test-ReleaseCandidate.ps1',
    '.\tests\Release.Tests.ps1', '.\tests\Release.Gates.Tests.ps1', '.\tests\Release.Publication.Tests.ps1',
    '.\tests\Release.Renewal.Tests.ps1', '.\tests\Release.Workflow.Tests.ps1', '.\tests\Release.Payload.Tests.ps1',
    '.\tests\Update.TrustLifetime.Tests.ps1', 'ephemeral-renewal-manifest.json'
)) {
    Assert ($verification.Contains($required)) "release-verification.yml missing required contract: $required"
}
foreach ($forbidden in @('workflow_call:', 'diagnostic_validation_run_id', 'contents: write', 'secrets.', 'scale-verification.yml')) {
    Assert (!$verification.Contains($forbidden)) "release-verification.yml must be standalone secret-free rehearsal: $forbidden"
}

$testCandidate = Get-Content "$root\eng\Test-ReleaseCandidate.ps1" -Raw
$tcTokens = $null; $tcErrors = $null
$tcAst = [Management.Automation.Language.Parser]::ParseFile("$root\eng\Test-ReleaseCandidate.ps1", [ref]$tcTokens, [ref]$tcErrors)
Assert ($tcErrors.Count -eq 0) "Parse errors in Test-ReleaseCandidate.ps1: $($tcErrors -join '; ')"
$negTry = $tcAst.Find({
    param($n)
    $n -is [Management.Automation.Language.TryStatementAst] -and
    $n.Body.Extent.Text.Contains('Assert-RenewalArtifacts') -and
    $n.CatchClauses.Count -eq 1
}, $true)
Assert ($null -ne $negTry) 'Test-ReleaseCandidate.ps1 must retain exact Assert-RenewalArtifacts negative try/catch.'
$negHarness = [scriptblock]::Create(@"
param([scriptblock]`$Stub)
function Assert-RenewalArtifacts { & `$Stub }
`$release = ''; `$renewalDirectory = ''; `$renewalPlan = `$null; `$signer = `$null; `$trustFile = ''
`$prodUpgradeRejected = `$false
$($negTry.Extent.Text)
return `$prodUpgradeRejected
"@)
Assert (& $negHarness { throw 'Rehearsal qualification cannot authorize production metadata renewal.' }) 'Test-ReleaseCandidate.ps1 negative check must accept exact rehearsal refusal.'
$unrelatedRethrown = $false
try { $null = & $negHarness { throw 'Simulated unrelated tamper failure.' } }
catch { $unrelatedRethrown = ($_.Exception.Message -ceq 'Simulated unrelated tamper failure.') }
Assert $unrelatedRethrown 'Test-ReleaseCandidate.ps1 must rethrow unrelated exceptions.'

# 5. Final 8-worker + CI aggregator ci.yml contract (zero path filtering, no self-kill cutoffs, failure-only 14-day artifacts)
$ci = $allWorkflows['ci.yml']
Assert ($ci -notmatch '(?m)^\s+paths(-ignore)?:') 'ci.yml must have zero PR/push path filtering.'
foreach ($requiredJobContract in @(
    @{ id = 'core'; name = 'Core and view models'; timeout = 'timeout-minutes: 20' },
    @{ id = 'filesystem'; name = 'Real filesystem persistence'; timeout = 'timeout-minutes: 20' },
    @{ id = 'contracts'; name = 'Release, packaging, and repo contracts'; timeout = 'timeout-minutes: 20' },
    @{ id = 'desktop-xaml'; name = 'Desktop XAML and layout'; timeout = 'timeout-minutes: 20' },
    @{ id = 'desktop-smoke'; name = 'Desktop smoke (${{ matrix.journey }})'; timeout = 'timeout-minutes: 25' },
    @{ id = 'ci'; name = 'CI'; timeout = 'timeout-minutes: 5' }
)) {
    $jobBody = [regex]::Match($ci, "(?ms)^  $([regex]::Escape($requiredJobContract.id)):\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    Assert ($jobBody -and $jobBody.Contains("name: $($requiredJobContract.name)") -and $jobBody.Contains($requiredJobContract.timeout)) `
        "ci.yml job '$($requiredJobContract.id)' must declare name '$($requiredJobContract.name)' and $($requiredJobContract.timeout)."
}

$ciCoreJob = [regex]::Match($ci, '(?ms)^  core:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($ciCoreJob.Contains('dotnet restore tests\OrgExplorer.Core.Tests --locked-mode') -and
    $ciCoreJob.Contains('dotnet test tests\OrgExplorer.Core.Tests -c Release --no-restore --filter Category!=HigherTierGraph --logger trx --results-directory .ci-results\core') -and
    $ciCoreJob.Contains('if: ${{ failure() }}') -and $ciCoreJob.Contains('retention-days: 14') -and
    !$ciCoreJob.Contains('fetch-depth: 0') -and !$ciCoreJob.Contains('PR_BASE_SHA') -and !$ciCoreJob.Contains('GH_TOKEN')) `
    'ci.yml core job must be pure C# shallow checkout with locked-mode restore/test and failure-only 14-day TRX upload.'

$ciFsJob = [regex]::Match($ci, '(?ms)^  filesystem:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($ciFsJob.Contains('dotnet restore tests\OrgExplorer.Persistence.Tests --locked-mode') -and
    $ciFsJob.Contains('dotnet test tests\OrgExplorer.Persistence.Tests -c Release --no-restore --filter Category!=Performance --logger trx --results-directory .ci-results\filesystem') -and
    $ciFsJob.Contains('if: ${{ failure() }}') -and $ciFsJob.Contains('retention-days: 14') -and
    !$ciFsJob.Contains('fetch-depth: 0')) `
    'ci.yml filesystem job must be pure C# shallow checkout with locked-mode restore/test and failure-only 14-day TRX upload.'

$ciContractsJob = [regex]::Match($ci, '(?ms)^  contracts:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($ciContractsJob -match '(?s)-\s+uses:\s+actions/checkout@v4\r?\n\s+with:\r?\n\s+fetch-depth:\s*0\b' -and
    $ciContractsJob.Contains("github.event_name == 'pull_request'") -and
    $ciContractsJob.Contains('PR_BASE_SHA: ${{ github.event.pull_request.base.sha }}') -and
    $ciContractsJob.Contains('GH_TOKEN: ${{ github.token }}') -and
    $ciContractsJob.Contains('Assert-ReleasePrGuardrail') -and
    $ciContractsJob.Contains('-FromCiEnvironment') -and
    $ciContractsJob.Contains('.\eng\Test-Contracts.ps1') -and
    $ciContractsJob.Contains('if: ${{ failure() }}') -and $ciContractsJob.Contains('retention-days: 14')) `
    'ci.yml contracts job must fetch full history, run explicit named PR guardrail step on pull_request, run eng\Test-Contracts.ps1, and upload failure-only 14-day diagnostics.'

$desktopXamlJob = [regex]::Match($ci, '(?ms)^  desktop-xaml:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($desktopXamlJob.Contains('timeout-minutes: 20') -and
    $desktopXamlJob.Contains('dotnet restore tests\OrgExplorer.Desktop.Tests --locked-mode') -and
    $desktopXamlJob.Contains('dotnet test tests\OrgExplorer.Desktop.Tests -c Release --no-restore --logger trx --results-directory .ci-results\desktop-xaml') -and
    $desktopXamlJob.Contains('if: ${{ failure() }}') -and
    $desktopXamlJob.Contains('retention-days: 14') -and
    !$desktopXamlJob.Contains('fetch-depth: 0') -and
    !$desktopXamlJob.Contains('dotnet publish') -and
    !$desktopXamlJob.Contains('--prepare-high-resolution')) `
    'ci.yml desktop-xaml job must be shallow-checkout, locked-mode, failure-only 14-day TRX, no display prep, and no duplicate publish.'

$desktopSmokeJob = [regex]::Match($ci, '(?ms)^  desktop-smoke:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert ($desktopSmokeJob.Contains('fail-fast: false') -and
    $desktopSmokeJob.Contains('journey: profile') -and $desktopSmokeJob.Contains('scenario: smoke-profile-and-pixels') -and
    $desktopSmokeJob.Contains('journey: notes-search') -and $desktopSmokeJob.Contains('scenario: smoke-notes-search-and-refresh') -and
    $desktopSmokeJob.Contains('journey: lifecycle-updates') -and $desktopSmokeJob.Contains('scenario: smoke-lifecycle-and-updates') -and
    $desktopSmokeJob.Contains('journey: responsive') -and $desktopSmokeJob.Contains('scenario: smoke-responsive-layout') -and
    $desktopSmokeJob.Contains('.\eng\Invoke-DesktopSmoke.ps1') -and
    $desktopSmokeJob.Contains('if: ${{ failure() }}') -and $desktopSmokeJob.Contains('retention-days: 14') -and
    ([regex]::Matches($desktopSmokeJob, 'controlled_updates:\s*true').Count -eq 1) -and
    ([regex]::Matches($desktopSmokeJob, 'high_resolution:\s*true').Count -eq 1) -and
    !$desktopSmokeJob.Contains('fetch-depth: 0')) `
    'ci.yml desktop-smoke job must declare the 4-journey matrix with controlled_updates only on lifecycle-updates, high_resolution only on responsive, and failure-only 14-day uploads.'

foreach ($forbidden in @('Write-CiReceipt', 'CiGate', 'ci-selection', 'core_capacity_diagnostic', 'run_scale_verification',
    'run_release_verification', 'diagnostic_validation_run_id', 'core-capacity:', 'main-validation-diagnostic',
    'LANE_STARTED_AT', 'Run-CiLane', 'CoreContracts', 'DesktopResults', 'Actual Windows desktop smoke', 'High-resolution Windows smoke')) {
    Assert (!$ci.Contains($forbidden)) "ci.yml must drop retired runner/cutoff/partition plumbing: $forbidden"
}
$ciAggBlock = [regex]::Match($ci, '(?ms)^  ci:\r?\n(?<body>.*?)(?=^  [\w-]+:|\z)').Groups['body'].Value
Assert (!$ciAggBlock.Contains('actions/checkout') -and $ciAggBlock.Contains('needs: [core, filesystem, contracts, desktop-xaml, desktop-smoke]')) `
    'ci.yml CI aggregator must be checkout-free and check all 5 worker job IDs directly.'

# Verify Release.Tests.ps1 extracted live PR guardrail, Test-Contracts.ps1/Invoke-DesktopSmoke.ps1 parse cleanly, and Run-UiScale.ps1 dropped DesktopResults.ps1
$releaseTestsText = Get-Content -LiteralPath (Join-Path $root 'tests\Release.Tests.ps1') -Raw
Assert (!$releaseTestsText.Contains('$liveGuardrail = Assert-ReleasePrGuardrail')) 'tests/Release.Tests.ps1 must stay pure offline unit tests without live PR guardrail execution.'
Assert (!$uiScaleText.Contains('DesktopResults.ps1')) 'eng/Run-UiScale.ps1 must not dot-source retired DesktopResults.ps1.'
foreach ($scriptRel in @('eng\Test-Contracts.ps1', 'eng\Invoke-DesktopSmoke.ps1')) {
    $scriptPath = Join-Path $root $scriptRel
    Assert (Test-Path -LiteralPath $scriptPath -PathType Leaf) "Missing required script: $scriptRel"
    $sTokens = $null; $sErrors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$sTokens, [ref]$sErrors)
    Assert ($sErrors.Count -eq 0) "Parse errors in ${scriptRel}: $($sErrors -join '; ')"
}
$invokeSmokeText = Get-Content -LiteralPath (Join-Path $root 'eng\Invoke-DesktopSmoke.ps1') -Raw
Assert ($invokeSmokeText.Contains('New-UpdateTestFixture.ps1') -and $invokeSmokeText.Contains('finally') -and
    $invokeSmokeText.Contains('Remove-Item') -and $invokeSmokeText.Contains('UpdateTrustFile') -and $invokeSmokeText.Contains('UpdateEffectsFile')) `
    'eng/Invoke-DesktopSmoke.ps1 must isolate controlled update trust/effects and guarantee ephemeral key removal in finally.'
$testContractsText = Get-Content -LiteralPath (Join-Path $root 'eng\Test-Contracts.ps1') -Raw
foreach ($suiteName in @('Release.Tests.ps1', 'Release.Gates.Tests.ps1', 'Release.Publication.Tests.ps1',
    'Release.Renewal.Tests.ps1', 'Release.Workflow.Tests.ps1', 'Release.Payload.Tests.ps1',
    'Update.TrustLifetime.Tests.ps1', 'ApplicationIcon.Tests.ps1', 'Update.Trust.Tests.ps1')) {
    Assert ($testContractsText.Contains($suiteName)) "eng/Test-Contracts.ps1 missing required contract check: $suiteName"
}
Assert ($testContractsText.Contains('UseSharedCompilation=false') -and $testContractsText.Contains('ControlledUpdateEffects')) `
    'eng/Test-Contracts.ps1 must perform non-UI Release publish isolation and product-output leak verification.'

# 6. End-to-end Invoke-Release.ps1 Plan orchestration boundary tests
$work = Join-Path $root ('.test-workspaces\rw-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$repo = Join-Path $work 'repo'
New-Item -ItemType Directory -Path (Join-Path $repo 'src\OrgExplorer.Desktop') -Force | Out-Null
git -C $repo init --quiet -b main
'.artifacts/' | Set-Content (Join-Path $repo '.gitignore') -Encoding utf8NoBOM
'<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>' |
    Set-Content (Join-Path $repo 'src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj') -Encoding utf8NoBOM
'v1' | Set-Content (Join-Path $repo 'src\app.cs') -Encoding utf8NoBOM
git -C $repo add --all
git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Initial release'
$shaBase = (git -C $repo rev-parse HEAD).Trim()

'docs only' | Set-Content (Join-Path $repo 'README.md') -Encoding utf8NoBOM
git -C $repo add --all
git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Docs change'
$shaDocs = (git -C $repo rev-parse HEAD).Trim()

'v2' | Set-Content (Join-Path $repo 'src\app.cs') -Encoding utf8NoBOM
git -C $repo add --all
git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Product change'
$shaProd = (git -C $repo rev-parse HEAD).Trim()

$ciJobs = @(
    @{ name = 'Core and view models'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Real filesystem persistence'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Release, packaging, and repo contracts'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Desktop XAML and layout'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Desktop smoke (profile)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Desktop smoke (notes-search)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Desktop smoke (lifecycle-updates)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'Desktop smoke (responsive)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'CI'; status = 'completed'; conclusion = 'success' }
)
$relScaleJobs = @(
    @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
    @{ name = 'scale / Higher-tier reporting graph'; status = 'completed'; conclusion = 'success' },
    @{ name = 'scale / Non-UI 10K performance'; status = 'completed'; conclusion = 'success' },
    @{ name = 'scale / UI 10K scale (prefix)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'scale / UI 10K scale (tail)'; status = 'completed'; conclusion = 'success' },
    @{ name = 'publish'; status = 'in_progress'; conclusion = $null }
)
$global:ReleaseWorkflowTestApiState = @{
    mainHead = $shaProd
    ciHeadSha = $shaProd
    ciRunId = 500
    ciAttempt = 1
    extraCiRuns = @{}
    workflowRuns = @()
    relRunId = 900
    relAttempt = 1
    relEvent = 'workflow_run'
    lastPublishedSha = $shaBase
    lastPublishedVersion = '0.1.24'
    lastPublishedTag = 'v0.1.24'
    extraReservedTags = @()
    ciJobs = $ciJobs
    relJobs = $relScaleJobs
}
function gh {
    $arguments = @($args)
    $global:LASTEXITCODE = 0
    $st = $global:ReleaseWorkflowTestApiState
    if ($arguments[0] -cne 'api') { throw "Unexpected gh command: $($arguments -join ' ')" }
    $ep = [string]$arguments[1]
    switch -Regex ($ep) {
        '/git/ref/heads/main$' { @{ object = @{ sha = $st.mainHead } } | ConvertTo-Json -Compress; return }
        '/git/matching-refs/tags/v$' {
            $refs = @(@{ ref = "refs/tags/$($st.lastPublishedTag)" }) + @($st.extraReservedTags | ForEach-Object { @{ ref = "refs/tags/$($_.tag)" } })
            ConvertTo-Json -InputObject @(,$refs) -Depth 6 -Compress; return
        }
        '/git/ref/tags/(.+)$' {
            $tagName = $Matches[1]
            $extra = @($st.extraReservedTags | Where-Object { $_.tag -ceq $tagName })
            $targetSha = if ($extra.Count -gt 0) { $extra[0].sha } else { $st.lastPublishedSha }
            @{ object = @{ sha = $targetSha; type = 'commit' } } | ConvertTo-Json -Compress; return
        }
        '/releases$' {
            ConvertTo-Json -InputObject @(@(@{
                id = 1; draft = $false; prerelease = $false; published_at = '2026-12-14T00:00:00Z'
                tag_name = $st.lastPublishedTag
                assets = @(@{ id = 10; name = 'release-provenance.json' })
            })) -Depth 10 -Compress; return
        }
        '/releases/assets/10$' {
            @{
                schemaVersion = 1; kind = 'product-release'; sourceSha = $st.lastPublishedSha
                version = $st.lastPublishedVersion; tag = $st.lastPublishedTag
                ciRunId = 100; verificationRunId = 200
                manualCiDispatch = @{ source = 'manual-ci-dispatch' }
            } | ConvertTo-Json -Depth 6 -Compress; return
        }
        '/actions/workflows/ci\.yml/runs\?branch=main&event=push&status=success&per_page=100$' {
            @{ workflow_runs = @($st.workflowRuns) } | ConvertTo-Json -Depth 10 -Compress; return
        }
        "/actions/runs/$($st.relRunId)$" {
            @{
                id = $st.relRunId; run_attempt = $st.relAttempt; event = $st.relEvent
                head_branch = 'main'; head_sha = $st.mainHead; status = 'in_progress'; conclusion = $null
                path = '.github/workflows/release.yml'
                repository = @{ full_name = 'geevensingh/org-explorer' }
                head_repository = @{ full_name = 'geevensingh/org-explorer' }
            } | ConvertTo-Json -Depth 8 -Compress; return
        }
        "/actions/runs/$($st.relRunId)/attempts/$($st.relAttempt)/jobs\?per_page=100$" {
            if ($arguments -cnotcontains '--paginate' -or $arguments -cnotcontains '--slurp') {
                throw 'Release scale job validation must inspect every jobs page.'
            }
            ConvertTo-Json -InputObject @(@{ jobs = @($st.relJobs) }) -Depth 8 -Compress; return
        }
        '/actions/runs/([0-9]+)(/attempts/([0-9]+))?$' {
            $rid = [long]$Matches[1]
            if ($st.extraCiRuns.ContainsKey($rid)) {
                $st.extraCiRuns[$rid].run | ConvertTo-Json -Depth 8 -Compress; return
            }
            if ($rid -eq $st.ciRunId) {
                @{
                    id = $st.ciRunId; run_attempt = $st.ciAttempt; event = 'push'
                    head_branch = 'main'; head_sha = $st.ciHeadSha; status = 'completed'; conclusion = 'success'
                    path = '.github/workflows/ci.yml'
                    repository = @{ full_name = 'geevensingh/org-explorer' }
                    head_repository = @{ full_name = 'geevensingh/org-explorer' }
                } | ConvertTo-Json -Depth 8 -Compress; return
            }
            throw "Unexpected CI run ID: $rid"
        }
        '/actions/runs/([0-9]+)(/attempts/([0-9]+))?/jobs\?per_page=100$' {
            $rid = [long]$Matches[1]
            if ($st.extraCiRuns.ContainsKey($rid)) {
                ConvertTo-Json -InputObject @(@{ jobs = $st.extraCiRuns[$rid].jobs }) -Depth 8 -Compress; return
            }
            if ($rid -eq $st.ciRunId) {
                ConvertTo-Json -InputObject @(@{ jobs = $st.ciJobs }) -Depth 8 -Compress; return
            }
            throw "Unexpected CI jobs run ID: $rid"
        }
        default { throw "Unexpected workflow test API endpoint: $ep" }
    }
}

$savedEnv = @{}
foreach ($k in @('GITHUB_EVENT_NAME', 'GITHUB_REPOSITORY', 'GITHUB_REF', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
    'GITHUB_WORKFLOW_SHA', 'GITHUB_EVENT_PATH', 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY',
    'ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'ORG_EXPLORER_UPDATE_KEY_ID')) {
    $savedEnv[$k] = [Environment]::GetEnvironmentVariable($k)
}
function Invoke-ReleasePlanCase([string]$EventName, [hashtable]$Params, [string]$CandidateSha) {
    $st = $global:ReleaseWorkflowTestApiState
    $outPath = Join-Path $work ('out-' + [guid]::NewGuid().ToString('N') + '.txt')
    $sumPath = Join-Path $work ('sum-' + [guid]::NewGuid().ToString('N') + '.md')
    $evPath = Join-Path $work ('ev-' + [guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($outPath, '')
    [IO.File]::WriteAllText($sumPath, '')
    @{
        workflow_run = @{
            id = $st.ciRunId; run_attempt = $st.ciAttempt; event = 'push'
            conclusion = 'success'; head_branch = 'main'; head_sha = $CandidateSha
            path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
    } | ConvertTo-Json -Depth 6 | Set-Content $evPath -Encoding utf8NoBOM
    $env:GITHUB_EVENT_NAME = $EventName
    $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_RUN_ID = [string]$st.relRunId
    $env:GITHUB_RUN_ATTEMPT = [string]$st.relAttempt
    $env:GITHUB_WORKFLOW_SHA = $shaProd
    $env:GITHUB_EVENT_PATH = $evPath
    $env:GITHUB_OUTPUT = $outPath
    $env:GITHUB_STEP_SUMMARY = $sumPath
    $st.relEvent = $EventName
    $st.ciHeadSha = $CandidateSha
    $invokeParams = @{ Mode = 'Plan'; RepositoryRoot = $repo; AllowLocalFixture = $true } + $Params
    & "$root\eng\Invoke-Release.ps1" @invokeParams
    $outputs = @{}
    foreach ($line in @(Get-Content $outPath)) {
        if ($line -match '^([^=]+)=(.*)$') { $outputs[$Matches[1]] = $Matches[2] }
    }
    return @{ outputs = $outputs; summary = (Get-Content $sumPath -Raw); plan = (Get-Content (Join-Path $repo '.artifacts\release-plan.json') -Raw | ConvertFrom-Json) }
}

try {
    # Case A: automatic workflow_run on product diff -> publish=true, v0.1.25 (reads v0.1.24 legacy baseline cleanly!)
    $resProd = Invoke-ReleasePlanCase 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd } $shaProd
    Assert ($resProd.outputs['publish'] -ceq 'true' -and $resProd.outputs['version'] -ceq '0.1.25' -and
        $resProd.outputs['candidate'] -ceq $shaProd -and $resProd.outputs['ci_run_id'] -ceq '500' -and
        $resProd.outputs['ci_run_attempt'] -ceq '1' -and $resProd.outputs['skip_scale'] -ceq 'false' -and
        $resProd.outputs['hotfix_reason'] -ceq '') 'Automatic workflow_run product plan failed.'

    # Case B: automatic workflow_run on docs-only diff -> publish=false expected no-op
    $resDocs = Invoke-ReleasePlanCase 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaDocs } $shaDocs
    Assert ($resDocs.outputs['publish'] -ceq 'false' -and $resDocs.summary.Contains('expected no-op')) 'Non-product diff must exit as clean publish=false no-op.'

    # Case C: already-published candidate -> publish=false expected no-op
    $resDup = Invoke-ReleasePlanCase 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaBase } $shaBase
    Assert ($resDup.outputs['publish'] -ceq 'false' -and $resDup.plan.alreadyPublishedOrSuperseded) 'Already-published candidate must be expected no-op.'

    # Case D: workflow_dispatch emergency hotfix bypass (skip_scale=true + hotfix_reason)
    $resHotfix = Invoke-ReleasePlanCase 'workflow_dispatch' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; SkipScale = $true; HotfixReason = 'Critical crash fix' } $shaProd
    Assert ($resHotfix.outputs['publish'] -ceq 'true' -and $resHotfix.outputs['skip_scale'] -ceq 'true' -and
        $resHotfix.outputs['hotfix_reason'] -ceq 'Critical crash fix' -and !$resHotfix.plan.scaleVerified) 'Hotfix workflow_dispatch plan failed.'

    # Case E: coalesced workflow_run recovery — older commit ($shaBase or $shaDocs) finishing CI late recovers newer qualified $shaProd (CI run 501/2)
    $newerProdRun = @{
        id = 501L; run_attempt = 2; event = 'push'; head_branch = 'main'; head_sha = $shaProd
        status = 'completed'; conclusion = 'success'; path = '.github/workflows/ci.yml'
        repository = @{ full_name = 'geevensingh/org-explorer' }
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $docsRun = @{
        id = 502L; run_attempt = 1; event = 'push'; head_branch = 'main'; head_sha = $shaDocs
        status = 'completed'; conclusion = 'success'; path = '.github/workflows/ci.yml'
        repository = @{ full_name = 'geevensingh/org-explorer' }
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $global:ReleaseWorkflowTestApiState.extraCiRuns = @{
        501L = @{ run = $newerProdRun; jobs = $ciJobs }
        502L = @{ run = $docsRun; jobs = $ciJobs }
    }
    $global:ReleaseWorkflowTestApiState.workflowRuns = @($docsRun, $newerProdRun)
    foreach ($olderTrigger in @($shaBase, $shaDocs)) {
        $resCoalesced = Invoke-ReleasePlanCase 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $olderTrigger } $olderTrigger
        Assert ($resCoalesced.outputs['publish'] -ceq 'true' -and $resCoalesced.outputs['version'] -ceq '0.1.25' -and
            $resCoalesced.outputs['candidate'] -ceq $shaProd -and $resCoalesced.outputs['ci_run_id'] -ceq '501' -and
            $resCoalesced.outputs['ci_run_attempt'] -ceq '2' -and $resCoalesced.outputs['skip_scale'] -ceq 'false') `
            "Coalesced workflow_run from older trigger $olderTrigger must recover newer qualified main candidate $shaProd."
    }

    # Case F: workflow_dispatch MUST stay pinned to its explicit requested candidate (never auto-advance to $shaProd!)
    $resPinnedDispatch = Invoke-ReleasePlanCase 'workflow_dispatch' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaDocs } $shaDocs
    Assert ($resPinnedDispatch.outputs['publish'] -ceq 'false' -and $resPinnedDispatch.outputs['candidate'] -ceq $shaDocs -and
        $resPinnedDispatch.outputs['ci_run_id'] -ceq '500') `
        'Manual workflow_dispatch must honor its explicit candidate instead of substituting a newer commit.'

    # Case G: scheduled sweep recovers coalesced qualified product candidate ($shaProd), and cleanly no-ops when none or docs-only!
    $resSchedRecover = Invoke-ReleasePlanCase 'schedule' @{} $shaProd
    Assert ($resSchedRecover.outputs['publish'] -ceq 'true' -and $resSchedRecover.outputs['version'] -ceq '0.1.25' -and
        $resSchedRecover.outputs['candidate'] -ceq $shaProd -and $resSchedRecover.outputs['ci_run_id'] -ceq '501' -and
        $resSchedRecover.outputs['ci_run_attempt'] -ceq '2' -and $resSchedRecover.plan.triggerEvent -ceq 'schedule' -and
        $resSchedRecover.plan.scaleVerified) 'Scheduled sweep must recover coalesced qualified main product candidate.'

    $global:ReleaseWorkflowTestApiState.workflowRuns = @($docsRun)
    $resSchedDocsOnly = Invoke-ReleasePlanCase 'schedule' @{} $shaDocs
    Assert ($resSchedDocsOnly.outputs['publish'] -ceq 'false' -and $resSchedDocsOnly.outputs['candidate'] -ceq $shaDocs) `
        'Scheduled sweep with only docs-only qualified commits must exit as clean publish=false no-op so renewal-plan can run.'

    $global:ReleaseWorkflowTestApiState.workflowRuns = @()
    $resSchedNone = Invoke-ReleasePlanCase 'schedule' @{} $shaBase
    Assert ($resSchedNone.outputs['publish'] -ceq 'false' -and $resSchedNone.plan.noQualifiedMainCandidate) `
        'Scheduled sweep with no newer qualified main candidate must exit as clean publish=false no-op so renewal-plan can run.'

    # Refusals: skip_scale on workflow_run/schedule, skip_scale with empty reason, manual inputs on schedule Plan, untrusted pull_request event
    Rejects { Invoke-ReleasePlanCase 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; SkipScale = $true; HotfixReason = 'No' } $shaProd } 'skip_scale on workflow_run'
    Rejects { Invoke-ReleasePlanCase 'schedule' @{ SkipScale = $true; HotfixReason = 'No' } $shaProd } 'skip_scale on schedule'
    Rejects { Invoke-ReleasePlanCase 'workflow_dispatch' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; SkipScale = $true; HotfixReason = '' } $shaProd } 'skip_scale with blank hotfix_reason'
    Rejects { Invoke-ReleasePlanCase 'schedule' @{ CiRunId = '500'; CiRunAttempt = '1' } $shaProd } 'manual ci_run_id passed to schedule Plan'
    Rejects { Invoke-ReleasePlanCase 'pull_request' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd } $shaProd } 'pull_request calling Invoke-Release.ps1'

    # 7. Invoke-Release.ps1 -Mode Publish HEAD verification (with and without -CandidateRoot) and Assert-ReleaseScaleJobs gate
    function Invoke-ReleasePublishExpectFailure([string]$EventName, [hashtable]$Params, [string]$CandidateSha, [string]$WorkflowSha = $shaProd, [string]$EventSha = '') {
        $st = $global:ReleaseWorkflowTestApiState
        $evSha = if ($EventSha) { $EventSha } else { $CandidateSha }
        $evPath = Join-Path $work ('ev-pub-' + [guid]::NewGuid().ToString('N') + '.json')
        @{
            workflow_run = @{
                id = $st.ciRunId; run_attempt = $st.ciAttempt; event = 'push'
                conclusion = 'success'; head_branch = 'main'; head_sha = $evSha
                path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
            }
        } | ConvertTo-Json -Depth 6 | Set-Content $evPath -Encoding utf8NoBOM
        $env:GITHUB_EVENT_NAME = $EventName
        $env:GITHUB_REPOSITORY = 'geevensingh/org-explorer'
        $env:GITHUB_REF = 'refs/heads/main'
        $env:GITHUB_RUN_ID = [string]$st.relRunId
        $env:GITHUB_RUN_ATTEMPT = [string]$st.relAttempt
        $env:GITHUB_WORKFLOW_SHA = $WorkflowSha
        $env:GITHUB_EVENT_PATH = $evPath
        $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
        $env:ORG_EXPLORER_UPDATE_KEY_ID = $null
        $st.relEvent = $EventName
        $st.ciHeadSha = $CandidateSha
        $invokeParams = @{ Mode = 'Publish'; RepositoryRoot = $repo; AllowLocalFixture = $true } + $Params
        try {
            & "$root\eng\Invoke-Release.ps1" @invokeParams
            throw 'Expected Publish invocation to stop before signing/packaging.'
        } catch {
            return $_.Exception.Message
        }
    }

    # Without -CandidateRoot, mismatched HEAD and blank Candidate MUST be rejected immediately!
    $msgWrongHead = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaDocs; ExpectedVersion = '0.1.25' } $shaDocs
    Assert ($msgWrongHead -ceq 'Release publication requires a clean checkout of the exact qualified candidate.') "Publish without -CandidateRoot did not enforce HEAD match: $msgWrongHead"

    $msgBlankCand = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CiRunId = '500'; CiRunAttempt = '1'; Candidate = ''; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgBlankCand -ceq 'Release publication requires a clean checkout of the exact qualified candidate.') "Publish without -CandidateRoot accepted blank Candidate: $msgBlankCand"

    # With -CandidateRoot, mismatched controller GITHUB_WORKFLOW_SHA MUST be rejected!
    $msgWrongCtrl = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd $shaDocs
    Assert ($msgWrongCtrl -ceq 'Release publication requires a clean checkout of the trusted main controller.') "Publish with -CandidateRoot did not verify controller revision: $msgWrongCtrl"

    # Publish mode MUST API-verify all 4 scale jobs before opening signing keys!
    $global:ReleaseWorkflowTestApiState.relAttempt = 1
    $global:ReleaseWorkflowTestApiState.relJobs = @($relScaleJobs | Where-Object { $_.name -cne 'scale / UI 10K scale (prefix)' })
    $msgMissingScale = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgMissingScale.Contains("lacks completed passing required scale job 'scale / UI 10K scale (prefix)'")) "Publish mode did not reject missing scale job: $msgMissingScale"

    $global:ReleaseWorkflowTestApiState.relJobs = @($relScaleJobs | ForEach-Object {
        if ($_.name -ceq 'scale / Non-UI 10K performance') { @{ name = $_.name; status = 'completed'; conclusion = 'failure' } } else { $_ }
    })
    $msgFailedScale = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgFailedScale.Contains("lacks completed passing required scale job 'scale / Non-UI 10K performance'")) "Publish mode did not reject failed scale job: $msgFailedScale"

    # Hotfix (SkipScale) MUST reject unexpected passing scale jobs!
    $global:ReleaseWorkflowTestApiState.relJobs = $relScaleJobs
    $msgHotfixScale = Invoke-ReleasePublishExpectFailure 'workflow_dispatch' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25'; SkipScale = $true; HotfixReason = 'Emergency fix' } $shaProd
    Assert ($msgHotfixScale.Contains('recorded non-skipped scale job')) "Hotfix Publish mode did not reject unexpected passing scale job: $msgHotfixScale"

    # Passing scale jobs on BOTH attempt 1 and attempt 2 (Re-run failed jobs) clear Assert-ReleaseScaleJobs and reach signing-key validation!
    foreach ($att in @(1, 2)) {
        $global:ReleaseWorkflowTestApiState.relAttempt = $att
        $global:ReleaseWorkflowTestApiState.relJobs = $relScaleJobs
        $msgAfterScale = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
        Assert (!$msgAfterScale.Contains('scale job') -and !$msgAfterScale.Contains('clean checkout')) "Publish mode attempt $att unexpectedly failed before signing-key load: $msgAfterScale"
    }

    # Retry-aware Publish after failed tag creation: attempt 2 advances past a tag reserved for THIS exact candidate,
    # while attempt 1 or a tag pointing to another commit still fails closed!
    $global:ReleaseWorkflowTestApiState.extraReservedTags = @(@{ tag = 'v0.1.25'; sha = $shaProd })
    $global:ReleaseWorkflowTestApiState.relAttempt = 2
    $global:ReleaseWorkflowTestApiState.relJobs = $relScaleJobs
    $msgRetryOk = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgRetryOk.Contains('Release signing is not configured')) "Attempt-2 publish retry after reserved candidate tag did not advance to signing: $msgRetryOk"

    $global:ReleaseWorkflowTestApiState.relAttempt = 1
    $msgRetryAtt1 = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgRetryAtt1.Contains('publication plan, version, or qualified candidate changed')) "Attempt-1 publish must not skip an already-reserved expected version: $msgRetryAtt1"

    $global:ReleaseWorkflowTestApiState.extraReservedTags = @(@{ tag = 'v0.1.25'; sha = $shaDocs })
    $global:ReleaseWorkflowTestApiState.relAttempt = 2
    $msgRetryWrongSha = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '500'; CiRunAttempt = '1'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgRetryWrongSha.Contains('publication plan, version, or qualified candidate changed')) "Attempt-2 publish retry must reject a reserved tag pointing to another commit: $msgRetryWrongSha"

    $global:ReleaseWorkflowTestApiState.extraReservedTags = @()
    $global:ReleaseWorkflowTestApiState.relAttempt = 1

    # Coalesced Publish: workflow_run triggered by older $shaDocs (CI 500) publishes newer qualified $shaProd (CI 501/2) cleanly,
    # while swapping CI run ID on the same SHA or rolling back behind the triggering SHA fails closed!
    $global:ReleaseWorkflowTestApiState.relAttempt = 1
    $global:ReleaseWorkflowTestApiState.relJobs = $relScaleJobs
    $msgCoalescedPub = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '501'; CiRunAttempt = '2'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd $shaProd $shaDocs
    Assert ($msgCoalescedPub.Contains('Release signing is not configured')) "Coalesced workflow_run Publish did not advance to signing: $msgCoalescedPub"

    $msgSameShaWrongCi = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '501'; CiRunAttempt = '2'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd $shaProd $shaProd
    Assert ($msgSameShaWrongCi.Contains('differs from its triggering main-push Continuous integration workflow_run event')) "Publish must reject different CI run ID for the same triggering SHA: $msgSameShaWrongCi"

    git -C $repo checkout --quiet $shaDocs
    try {
        $msgRollbackTrigger = Invoke-ReleasePublishExpectFailure 'workflow_run' @{ CandidateRoot = $repo; CiRunId = '502'; CiRunAttempt = '1'; Candidate = $shaDocs; ExpectedVersion = '0.1.25' } $shaDocs $shaDocs $shaProd
        Assert ($msgRollbackTrigger.Contains('differs from its triggering main-push Continuous integration workflow_run event')) "Publish must reject rolling back behind the triggering workflow_run SHA: $msgRollbackTrigger"
    } finally {
        git -C $repo checkout --quiet main
    }

    # Scheduled catch-up Publish authenticates schedule run + CI 501/2 + all 4 scale jobs and reaches signing-key load!
    $msgSchedPub = Invoke-ReleasePublishExpectFailure 'schedule' @{ CandidateRoot = $repo; CiRunId = '501'; CiRunAttempt = '2'; Candidate = $shaProd; ExpectedVersion = '0.1.25' } $shaProd
    Assert ($msgSchedPub.Contains('Release signing is not configured')) "Scheduled catch-up Publish did not advance to signing: $msgSchedPub"

    $msgSchedHotfix = Invoke-ReleasePublishExpectFailure 'schedule' @{ CandidateRoot = $repo; CiRunId = '501'; CiRunAttempt = '2'; Candidate = $shaProd; ExpectedVersion = '0.1.25'; SkipScale = $true; HotfixReason = 'No' } $shaProd
    Assert ($msgSchedHotfix.Contains('only permitted on trusted main workflow_dispatch runs')) "Scheduled Publish must reject SkipScale: $msgSchedHotfix"

    $global:ReleaseWorkflowTestApiState.extraCiRuns = @{}
    $global:ReleaseWorkflowTestApiState.workflowRuns = @()

    # Run-UiScale.ps1 must align GITHUB_SHA with checked-out candidate and clear stale worker evidence without touching handoff
    $uiScaleScript = Get-Content -LiteralPath (Join-Path $root 'eng\Run-UiScale.ps1') -Raw
    Assert ($uiScaleScript.Contains("'GITHUB_SHA'") -and $uiScaleScript.Contains('$env:GITHUB_SHA = $revision')) 'Run-UiScale.ps1 must save/set/restore GITHUB_SHA to the checked-out candidate.'
    Assert ($uiScaleScript.Contains("'*.json'") -and $uiScaleScript.Contains('Remove-Item -Force')) 'Run-UiScale.ps1 must clear stale top-level worker evidence files before launching the harness.'

    Write-Host "PASS: $checks single-hop release, unified scale, standalone rehearsal, simplified CI, and Invoke-Release checks."
} finally {
    Remove-Item Function:\gh -ErrorAction SilentlyContinue
    Remove-Variable -Name ReleaseWorkflowTestApiState -Scope Global -ErrorAction SilentlyContinue
    foreach ($k in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($k, $savedEnv[$k]) }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
