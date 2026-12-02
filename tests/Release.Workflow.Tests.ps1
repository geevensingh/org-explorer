$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$release = Get-Content "$root\.github\workflows\release.yml" -Raw
foreach ($required in @(
    'workflows: [Main validation]', 'types: [completed]', 'branches: [main]',
    'group: org-explorer-production-release', 'cancel-in-progress: false',
    'github.event.workflow_run.event == ''workflow_run''', 'github.event.workflow_run.head_repository.full_name == github.repository',
    'github.event.workflow_run.conclusion == ''success''', 'github.event.workflow_run.head_branch == ''main''',
    'ref: ${{ github.workflow_sha }}', 'ref: ${{ needs.plan.outputs.candidate }}', 'fetch-depth: 0', 'persist-credentials: false',
    'needs: [plan]', 'needs.plan.result == ''success''', 'needs.plan.outputs.publish == ''true''',
    'secrets.ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8', 'vars.ORG_EXPLORER_UPDATE_KEY_ID',
    'Invoke-Release.ps1 -Mode Plan', 'Invoke-Release.ps1 -Mode Publish', 'actions: read', 'contents: write'
)) {
    if (!$release.Contains($required)) { throw "Production release contract missing: $required" }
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
    'Run-Performance', 'Run-UiScale', 'Assert-UiScaleUnion', 'release-gates')) {
    if ($productReleaseBlock.Contains($forbidden)) {
        throw "Product release jobs must not invoke scale verification or consume release-own-run scale artifacts: $forbidden"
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

$ci = Get-Content "$root\.github\workflows\ci.yml" -Raw
if (!$ci.Contains('inputs.run_scale_verification && !inputs.run_release_verification')) {
    throw 'Selecting both manual verification options must run scale only through release verification, without duplicate artifact names.'
}
if ($ci -notmatch '(?s)run_release_verification:\s+description:[^\r\n]+\s+required: false\s+default: false\s+type: boolean' -or
    !$ci.Contains('github.event_name == ''workflow_dispatch'' && !inputs.core_capacity_diagnostic && inputs.run_release_verification') -or
    !$ci.Contains('uses: ./.github/workflows/release-verification.yml')) { throw 'PR-safe release verification must be a default-off manual bridge.' }
$verification = Get-Content "$root\.github\workflows\release-verification.yml" -Raw
foreach ($required in @('workflow_call:', 'uses: ./.github/workflows/scale-verification.yml', 'revision: ${{ inputs.revision }}',
    'needs.scale.result == ''success''', 'Test-ReleaseCandidate.ps1', 'actions/download-artifact@v4',
    'non-ui-performance-${{ inputs.revision }}-${{ github.run_id }}-${{ github.run_attempt }}',
    'ui-scale-${{ inputs.revision }}-${{ github.run_id }}-${{ github.run_attempt }}')) {
    if (!$verification.Contains($required)) { throw "Fresh hosted verification contract missing: $required" }
}
if ($verification -match 'contents: write|secrets\.|Invoke-Release\.ps1 -Mode Publish') { throw 'Candidate verification must not acquire production secrets/publication permissions.' }
foreach ($required in @('schedule:', "cron: '17 9 * * *'", 'renewal-plan:', 'renewal-scale:', 'renew-metadata:',
    'revision: ${{ needs.renewal-plan.outputs.product-revision }}', 'needs: [renewal-plan, renewal-scale]',
    'needs.renewal-scale.result == ''success''', 'Invoke-MetadataRenewal.ps1 -Mode Plan', 'Invoke-MetadataRenewal.ps1 -Mode Publish')) {
    if (!$release.Contains($required)) { throw "Automatic immutable metadata renewal contract missing: $required" }
}
if (!$verification.Contains('.\tests\Release.Renewal.Tests.ps1') -or !$verification.Contains('ephemeral-renewal-manifest.json')) {
    throw 'Safe hosted candidate proof must include renewal contracts and genuine original-package renewal evidence.'
}

# End-to-end Invoke-Release.ps1 Plan and Publish boundary checks (controlled gh boundary + isolated Git repos).
. "$PSScriptRoot\..\eng\Release.ps1"
. "$PSScriptRoot\ReleaseQualificationFixture.ps1"
$work = Join-Path $root ('.test-workspaces\rw-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$repo = Join-Path $work 'r'
$remA = Join-Path $work 'a.git'
$remD = Join-Path $work 'd.git'
New-Item -ItemType Directory -Path "$repo\src\OrgExplorer.Desktop" -Force | Out-Null
& git -C $repo init --quiet -b main
& git init --bare --quiet -b main $remA
& git init --bare --quiet -b main $remD
$savedEnv = @{}
foreach ($name in @('GITHUB_EVENT_NAME', 'GITHUB_REPOSITORY', 'GITHUB_REF', 'GITHUB_EVENT_PATH', 'GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY', 'GITHUB_WORKFLOW_SHA')) {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    Write-TwoTierSourcePolicies $repo
    '**/.artifacts/' | Set-Content "$repo\.gitignore" -Encoding utf8NoBOM
    '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>' |
        Set-Content "$repo\src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj"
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

    $global:ReleaseWorkflowFixture = @{
        stateMap = @{ 900 = $qualA; 901 = $qualD }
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
    }
    function gh {
        $fx = $global:ReleaseWorkflowFixture
        $global:LASTEXITCODE = 0
        if ($args[0] -cne 'api') { throw "Unexpected gh command: $($args[0])" }
        $ep = [string]$args[1]
        if ($ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999' -or $ep -ceq 'repos/geevensingh/org-explorer/actions/runs/999/attempts/1') {
            $fx.greenOnlyRun999 | ConvertTo-Json -Depth 10 -Compress; return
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
    $outA = Join-Path $work 'out-a.txt'; $sumA = Join-Path $work 'sum-a.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $env:GITHUB_OUTPUT = $outA; $env:GITHUB_STEP_SUMMARY = $sumA
    & "$root\eng\Invoke-Release.ps1" -Mode Plan -ValidationRunId 900 -ValidationRunAttempt 1 -RepositoryRoot $repo -HistoryRemote $remA -AllowLocalFixture
    $outAText = Get-Content -LiteralPath $outA -Raw
    $sumAText = Get-Content -LiteralPath $sumA -Raw
    if (!$outAText.Contains('publish=true') -or !$outAText.Contains('version=0.1.1') -or
        !$outAText.Contains("candidate=$revA") -or !$outAText.Contains('ci-run-id=420') -or !$outAText.Contains('ci-run-attempt=2') -or
        !$sumAText.Contains('Upstream Main validation qualification is authenticated') -or
        !$sumAText.Contains('run 900 attempt 1')) {
        throw "Invoke-Release Plan failed to resolve earlier qualified commit A while main is at pending B.`nOutputs:`n$outAText`nSummary:`n$sumAText"
    }

    # 2. Docs-only qualified commit D is an explicit release no-op without implying qualification was skipped!
    $outD = Join-Path $work 'out-d.txt'; $sumD = Join-Path $work 'sum-d.md'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 901 -Attempt 1
    $env:GITHUB_OUTPUT = $outD; $env:GITHUB_STEP_SUMMARY = $sumD
    & "$root\eng\Invoke-Release.ps1" -Mode Plan -ValidationRunId 901 -ValidationRunAttempt 1 -RepositoryRoot $repo -HistoryRemote $remD -AllowLocalFixture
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
        & "$root\eng\Invoke-Release.ps1" -Mode Plan -ValidationRunId 900 -ValidationRunAttempt 1 -RepositoryRoot $repo -HistoryRemote $remA -AllowLocalFixture
    } catch { $rollbackCaught = $_.Exception.Message }
    if (!$rollbackCaught -or $rollbackCaught -notmatch 'roll back') {
        throw "Invoke-Release Plan failed to reject rollback of newer published B by older A: $rollbackCaught"
    }
    $global:ReleaseWorkflowFixture.publishedReleases = @($global:ReleaseWorkflowFixture.publishedReleases[0])

    # 4. Reject workflow-green-only (run 999 with no durable qualification), CI-only trigger, nightly/manual trigger, fork/PR trigger, and Publish HEAD mismatch!
    foreach ($badTrigger in @(
        @{ name = 'workflow-green-only'; evName = 'workflow_run'; runId = 999; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'ci-alone-push'; evName = 'workflow_run'; runId = 900; ev = 'push'; path = '.github/workflows/ci.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'nightly-schedule'; evName = 'workflow_run'; runId = 900; ev = 'schedule'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'manual-dispatch'; evName = 'workflow_run'; runId = 900; ev = 'workflow_dispatch'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'direct-manual'; evName = 'workflow_dispatch'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'geevensingh/org-explorer' },
        @{ name = 'fork-repo'; evName = 'workflow_run'; runId = 900; ev = 'workflow_run'; path = '.github/workflows/main-validation.yml'; branch = 'main'; hrepo = 'attacker/org-explorer' }
    )) {
        $env:GITHUB_EVENT_NAME = $badTrigger.evName
        $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId $badTrigger.runId -Event $badTrigger.ev -Path $badTrigger.path -Branch $badTrigger.branch -HeadRepo $badTrigger.hrepo
        $rejected = $false
        try {
            & "$root\eng\Invoke-Release.ps1" -Mode Plan -ValidationRunId $badTrigger.runId -ValidationRunAttempt 1 -RepositoryRoot $repo -HistoryRemote $remA -AllowLocalFixture
        } catch { $rejected = $true }
        if (!$rejected) { throw "Invoke-Release accepted untrusted trigger: $($badTrigger.name)" }
    }
    $env:GITHUB_EVENT_NAME = 'workflow_run'
    $env:GITHUB_EVENT_PATH = Write-TriggerEvent -RunId 900 -Attempt 1
    $headMismatchRejected = $false
    try {
        # Checkout HEAD is $revB, NOT $revA -> Publish mode must refuse!
        & "$root\eng\Invoke-Release.ps1" -Mode Publish -Candidate $revA -ValidationRunId 900 -ValidationRunAttempt 1 -ExpectedVersion '0.1.1' -RepositoryRoot $repo -HistoryRemote $remA -AllowLocalFixture
    } catch { $headMismatchRejected = $true }
    if (!$headMismatchRejected) { throw 'Invoke-Release Publish accepted checkout HEAD differing from exact qualified candidate.' }
} finally {
    if (Test-Path Function:\gh) { Remove-Item Function:\gh }
    Remove-Variable -Name ReleaseWorkflowFixture -Scope Global -ErrorAction SilentlyContinue
    foreach ($name in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnv[$name]) }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

Write-Host 'PASS: trusted upstream Main validation release wiring, zero release-time scale, Invoke-Release orchestration, and secret-free rehearsal contracts.'
