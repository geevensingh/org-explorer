$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"
$checks = 0
function Assert([bool]$Condition, [string]$Reason) { if (!$Condition) { throw $Reason }; $script:checks++ }
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Renewal accepted $Reason."
}
$now = [DateTimeOffset]::Parse('2026-11-10T00:00:00Z')
$product = @{ sourceSha = 'a' * 40; version = '0.1.0'; tag = 'v0.1.0'; ciRunId = 42 }
$state = @{
    product = $product
    productRelease = @{ id = 1; tag_name = 'v0.1.0'; assets = @(@{ name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
    publicationRelease = @{ id = 1; tag_name = 'v0.1.0'; assets = @(@{ name = 'org-explorer-update.win-x64.json'; digest = 'sha256:' + ('c' * 64) }) }
}
$authorization = @{ expiresAt = $now.AddDays(8).ToString('O') }
Assert (!(Get-MetadataRenewalPlan -State $null -Authorization $null -ControllerRevision ('d' * 40) -RunId 123 -Attempt 1 -Now $now).publish) 'No public product must be an explicit no-op, not a first app release.'
Assert (!(Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision ('d' * 40) -RunId 123 -Attempt 1 -Now $now).publish) 'Fresh metadata must not publish.'
$authorization.expiresAt = $now.AddDays(7).ToString('O')
$plan = Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision ('d' * 40) -RunId 123 -Attempt 1 -Now $now
Assert ($plan.publish -and $plan.version -ceq '0.1.0' -and $plan.tag -ceq 'v0.1.0' -and
    $plan.publicationTag -ceq 'metadata-v0.1.0-123-1' -and $plan.sourceSha -ceq ('a' * 40)) 'Renewal must preserve the exact app identity/source and allocate only a metadata tag.'
$authorization.expiresAt = $now.AddDays(-1).ToString('O')
Assert ((Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision ('d' * 40) -RunId 123 -Attempt 2 -Now $now).publicationTag -ceq 'metadata-v0.1.0-123-2') 'Overdue/failed attempts recover with a new immutable metadata tag, not a new app version.'
$authorization.expiresAt = $now.AddDays(14).ToString('O')
Assert (!(Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision ('d' * 40) -RunId 124 -Attempt 1 -Now $now).publish) 'Repeated evaluation after a successful renewal must be idempotent.'
$originalProvenance = @{ schemaVersion = 1; sourceSha = 'a' * 40; version = '0.1.0'; tag = 'v0.1.0'; ciRunId = 42; verificationRunId = 43 }
$metadataProvenance = @{
    schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = 'a' * 40; version = '0.1.0'; tag = 'v0.1.0'
    publicationTag = 'metadata-v0.1.0-123-1'; originalReleaseId = 1; originalProvenanceSha256 = 'b' * 64
    controllerSha = 'd' * 40; controllerCiRunId = 42; ciRunId = 42; verificationRunId = 123
}
$originalRelease = @{ id = 1; draft = $false; prerelease = $false; tag_name = 'v0.1.0'; published_at = '2026-11-01T00:00:00Z'
    assets = @(@{ id = 10; name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
$metadataRelease = @{ id = 2; draft = $false; prerelease = $false; tag_name = 'metadata-v0.1.0-123-1'; published_at = '2026-11-09T00:00:00Z'
    assets = @(@{ id = 20; name = 'release-provenance.json'; digest = 'sha256:' + ('e' * 64) }) }
$published = @($originalRelease, $metadataRelease)
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -cne 'api') { throw 'Unexpected external effect in renewal read fixture.' }
    switch -Regex ($args[1]) {
        '/releases$' { ConvertTo-Json -InputObject @(@($script:published)) -Depth 15 -Compress; return }
        '/releases/assets/10$' { $script:originalProvenance | ConvertTo-Json -Depth 10 -Compress; return }
        '/releases/assets/20$' { $script:metadataProvenance | ConvertTo-Json -Depth 10 -Compress; return }
        '/git/ref/tags/' { @{ object = @{ sha = 'a' * 40; type = 'commit' } } | ConvertTo-Json -Compress; return }
        default { throw "Unexpected external renewal request: $($args[1])" }
    }
}
try {
    $last = Get-LastSuccessfulRelease
    Assert ($last.tag -ceq 'v0.1.0' -and $last.version -ceq '0.1.0') 'Metadata renewal must never become the product-effect/version comparison baseline.'
    $remoteState = Get-ReleasePublicationState
    Assert ($remoteState.publicationRelease.tag_name -ceq 'metadata-v0.1.0-123-1' -and $remoteState.productRelease.id -eq 1) 'Renewal discovery must retain both immutable original app and latest metadata identities.'
    $metadataRelease.published_at = $originalRelease.published_at
    Assert ((Get-ReleasePublicationState).publicationRelease.id -eq 2) 'Same-second publications must select the newer immutable release ID, not array order.'
    $metadataRelease.published_at = '2026-11-09T00:00:00Z'
    foreach ($field in @('sourceSha', 'tag', 'version', 'originalReleaseId', 'originalProvenanceSha256', 'ciRunId')) {
        $old = $metadataProvenance[$field]; $metadataProvenance[$field] = 'wrong'
        Rejects { Get-LastSuccessfulRelease } "metadata with wrong original $field"
        $metadataProvenance[$field] = $old
    }
    $published = @($metadataRelease)
    Rejects { Get-ReleasePublicationState } 'orphan metadata with no actual app publication'
    $published = @()
    Assert ($null -eq (Get-ReleasePublicationState)) 'No public releases must remain a no-op.'
} finally { Remove-Item Function:\gh }
$fixture = Join-Path $PSScriptRoot ('..\.test-workspaces\metadata-renewal-' + [guid]::NewGuid().ToString('N'))
New-Item $fixture -ItemType Directory -Force | Out-Null
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $trustFile = Join-Path $fixture 'public-trust.json'
    @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
        keys = @(@{ keyId = 'original-app-key'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) }) } |
        ConvertTo-Json -Depth 5 | Set-Content $trustFile
    [IO.File]::WriteAllBytes((Join-Path $fixture 'geevensingh.OrgExplorer-0.1.0-full.nupkg'), [Text.Encoding]::UTF8.GetBytes('abc'))
    $manifestPath = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId original-app-key -Now ([DateTimeOffset]::UtcNow.AddDays(-20))
    $product.artifacts = @(@{ fileName = 'geevensingh.OrgExplorer-0.1.0-full.nupkg'; size = 3; sha256 = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' })
    $text = Get-Content $manifestPath -Raw
    $authorization = Read-ReleaseAuthorization -Text $text -TrustFile $trustFile -Product $product -AllowExpired
    Assert ($authorization.releaseTag -ceq 'v0.1.0' -and [DateTimeOffset]$authorization.expiresAt -lt [DateTimeOffset]::UtcNow) 'Authentic expired original metadata can authorize renewal, not client availability.'
    Rejects { Read-ReleaseAuthorization -Text $text -TrustFile $trustFile -Product $product } 'expired client authorization'
    Rejects { Read-ReleaseAuthorization -Text $text.Replace('"ES256"', '"none"') -TrustFile $trustFile -Product $product -AllowExpired } 'untrusted algorithm'
    Rejects { Read-ReleaseAuthorization -Text $text.Insert(1, '"keyId":"original-app-key",') -TrustFile $trustFile -Product $product -AllowExpired } 'ambiguous duplicate envelope fields'
    $wrongType = $text | ConvertFrom-Json
    $wrongType.algorithm = @('ES256')
    Rejects { Read-ReleaseAuthorization -Text ($wrongType | ConvertTo-Json -Compress) -TrustFile $trustFile -Product $product -AllowExpired } 'array-valued envelope algorithm that the actual client rejects'
    $wrongType = $text | ConvertFrom-Json
    $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($wrongType.payload)) | ConvertFrom-Json
    $payload.version = @('0.1.0')
    $bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 8 -Compress))
    $wrongType.payload = [Convert]::ToBase64String($bytes)
    $wrongType.signature = [Convert]::ToBase64String($key.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation))
    Rejects { Read-ReleaseAuthorization -Text ($wrongType | ConvertTo-Json -Compress) -TrustFile $trustFile -Product $product -AllowExpired } 'even owner-signed unsupported array-valued app identity'
    $product.artifacts[0].size = 4
    Rejects { Read-ReleaseAuthorization -Text $text -TrustFile $trustFile -Product $product -AllowExpired } 'original provenance/package binding mismatch'
    $product.artifacts[0].size = 3
    $changedTrust = (Get-Content $trustFile -Raw).Replace('original-app-key', 'current-but-not-original')
    $changedTrust | Set-Content "$fixture\wrong-trust.json"
    Rejects { Read-ReleaseAuthorization -Text $text -TrustFile "$fixture\wrong-trust.json" -Product $product -AllowExpired } 'a current key not embedded in the original app'
} finally { $key.Dispose(); Remove-Item $fixture -Recurse -Force }

# --- Slice 1: Original qualification verification for metadata-only renewal ---
. "$PSScriptRoot\ReleaseQualificationFixture.ps1"
$qualFixture = Join-Path $PSScriptRoot ('..\.test-workspaces\rnq-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$postRepo = Join-Path $qualFixture 'post'
$histRepo = Join-Path $qualFixture 'hist'
$qualRemote = Join-Path $qualFixture 'q.git'
New-Item -ItemType Directory -Path $postRepo, $histRepo -Force | Out-Null
& git init --bare --quiet -b main $qualRemote
try {
    # Post-cutover source repo (ci-two-tier-v2) with product commit P and newer controller commit C.
    & git -C $postRepo init --quiet -b main
    Write-TwoTierSourcePolicies $postRepo
    'product v0.1.0' | Set-Content (Join-Path $postRepo 'app.txt')
    & git -C $postRepo add --all
    & git -C $postRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Product P'
    $revP = (& git -C $postRepo rev-parse HEAD).Trim()
    'controller main C' | Set-Content (Join-Path $postRepo 'controller.txt')
    & git -C $postRepo add --all
    & git -C $postRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controller C'
    $revC = (& git -C $postRepo rev-parse HEAD).Trim()

    $qualP = Add-ReleaseQualificationToHistory -WorkRoot $qualFixture -HistoryRemote $qualRemote -Revision $revP `
        -BootstrapRevision $revP -MainRevision $revC -ControllerHeadSha $revC `
        -CiRunId 420 -CiConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1) `
        -ValidationRunId 900 -ValidationRunAttempt 1

    # Simulate 45-day-old expired Actions artifacts: ANY GitHub API call must throw!
    $forbidApi = { param($Endpoint, $Paginate) throw "Post-cutover offline renewal must not depend on live Actions API or 30-day artifacts: $Endpoint" }
    $postProduct = [ordered]@{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $revP; version = '0.1.0'; tag = 'v0.1.0'
        ciRunId = 420; verificationRunId = 900
        upstreamQualification = [ordered]@{
            source = 'main-validation'; qualificationVersion = 'main-qualification-v1'; recordType = 'main-qualification'
            authority = 'trusted-main-push'; workflowPath = '.github/workflows/main-validation.yml'
            validationRunId = 900; validationRunAttempt = 1; ciRunId = 420; ciRunAttempt = 2
            ciContractVersion = 'ci-two-tier-v2'; ciHasReusedWorkers = $true
            higherTierGraphSelectionId = 'higher-tier-graph-v1'; higherTierGraphJobId = $qualP.higherTierGraph.jobId
            cohortId = $qualP.qualificationRecord.cohort.cohortId; cohortSampleCount = 3; cohortExtended = $false
            cohortTimingHealth = $qualP.qualificationRecord.cohort.timingHealth
            cohortComparisonState = $qualP.qualificationRecord.cohort.comparisonState
            cohortRecordPath = $qualP.qualificationRecord.cohort.recordPath
            cohortRecordCommit = $qualP.qualificationRecord.cohort.recordCommit
            cohortRecordSha256 = $qualP.qualificationRecord.cohort.recordSha256
            durableHistoryBranch = 'ci-health-data'
            qualificationPath = $qualP.qualificationPath; qualificationCommit = $qualP.qualificationCommit
            qualificationPayloadSha256 = $qualP.qualificationRecord.evidenceDigests.qualificationPayloadSha256
        }
    }
    $verifiedPost = Assert-RenewalOriginalQualification -Product $postProduct -SourceDirectory $postRepo `
        -HistoryRemote $qualRemote -AllowLocalFixture -ReadApi $forbidApi
    Assert ($verifiedPost.source -ceq 'main-validation' -and !$verifiedPost.relabeledAsMainValidation -and
        $verifiedPost.authoritative -and $verifiedPost.productionQualified -and $verifiedPost.durableHistoryUsed -and
        $verifiedPost.validationRunId -eq 900 -and $verifiedPost.validationRunAttempt -eq 1 -and
        $verifiedPost.ciRunId -eq 420 -and $verifiedPost.ciRunAttempt -eq 2 -and
        $verifiedPost.qualificationCommit -ceq $qualP.qualificationCommit -and
        $verifiedPost.qualificationPayloadSha256 -ceq $qualP.qualificationRecord.evidenceDigests.qualificationPayloadSha256) `
        'Post-cutover renewal must authenticate durable ci-health-data qualification offline without touching Actions artifacts.'

    # Tampered qualification digest, wrong revision, or missing durable history must fail closed.
    $badDigest = $postProduct | ConvertTo-Json -Depth 12 | ConvertFrom-Json
    $badDigest.upstreamQualification.qualificationPayloadSha256 = 'f' * 64
    Rejects { $null = Assert-RenewalOriginalQualification -Product $badDigest -SourceDirectory $postRepo -History $qualP.history -ReadApi $forbidApi } 'tampered upstream qualification payload digest'
    $badCommit = $postProduct | ConvertTo-Json -Depth 12 | ConvertFrom-Json
    $badCommit.upstreamQualification.qualificationCommit = 'e' * 40
    Rejects { $null = Assert-RenewalOriginalQualification -Product $badCommit -SourceDirectory $postRepo -History $qualP.history -ReadApi $forbidApi } 'unauthenticated qualification commit'
    $emptyRemote = Join-Path $qualFixture 'empty.git'
    & git init --bare --quiet -b main $emptyRemote
    Rejects { $null = Assert-RenewalOriginalQualification -Product $postProduct -SourceDirectory $postRepo -HistoryRemote $emptyRemote -AllowLocalFixture -ReadApi $forbidApi } 'missing durable ci-health-data qualification'

    # Anti-downgrade: a ci-two-tier-v2 commit lacking upstreamQualification cannot downgrade to historical pre-cutover renewal!
    $downgraded = [ordered]@{ schemaVersion = 1; sourceSha = $revP; version = '0.1.0'; tag = 'v0.1.0'; ciRunId = 420; verificationRunId = 421 }
    $downgradeError = $null
    try { $null = Assert-RenewalOriginalQualification -Product $downgraded -SourceDirectory $postRepo -History $qualP.history -ReadApi $forbidApi } catch { $downgradeError = $_.Exception.Message }
    Assert ($downgradeError -and $downgradeError -match 'ci-two-tier-v2|upstreamQualification|Migration blocker') 'Post-cutover ci-two-tier-v2 release without upstreamQualification must be refused.'

    # Owner-dispatched manual-CI product release (on ci-two-tier-v2 commit P, dispatched when main was at C) authenticates cleanly without /artifacts!
    $manualProduct = [ordered]@{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $revP; version = '0.1.0'; tag = 'v0.1.0'
        ciRunId = 420; verificationRunId = 780
        manualCiDispatch = [ordered]@{
            source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
            workflowPath = '.github/workflows/release.yml'; releaseRunId = 780; releaseRunAttempt = 1
            ciWorkflowPath = '.github/workflows/ci.yml'; ciRunId = 420; ciRunAttempt = 2
            mainValidationRun = $false
        }
    }
    $manualApiState = @{
        ciRun = $qualP.ciExact.Clone()
        ciJobs = @($qualP.ciJobs | ForEach-Object { $_.Clone() })
        relRun = @{
            id = 780; run_attempt = 1; path = '.github/workflows/release.yml'; event = 'workflow_dispatch'
            head_branch = 'main'; head_sha = $revC; status = 'completed'; conclusion = 'success'
            repository = @{ full_name = 'geevensingh/org-explorer' }
            head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        relJobs = @(
            @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
            @{ name = 'publish'; status = 'completed'; conclusion = 'success' },
            @{ name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped' },
            @{ name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped' }
        )
        failRelApi = $false
    }
    $manualReadApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -match '/artifacts') { throw "Manual-CI renewal must never depend on 30-day Actions artifacts: $Endpoint" }
        switch -Regex ($Endpoint) {
            '/actions/runs/420/attempts/2$' { return $manualApiState.ciRun }
            '/actions/runs/420/attempts/2/jobs\?per_page=100$' { return @(@{ jobs = $manualApiState.ciJobs }) }
            '/actions/runs/780/attempts/1$' { if ($manualApiState.failRelApi) { throw 'HTTP 404: Not Found' }; return $manualApiState.relRun }
            '/actions/runs/780/attempts/1/jobs\?per_page=100$' { if ($manualApiState.failRelApi) { throw 'HTTP 404: Not Found' }; return @(@{ jobs = $manualApiState.relJobs }) }
            default { throw "Unexpected manual-CI renewal API endpoint: $Endpoint" }
        }
    }
    $verifiedManual = Assert-RenewalOriginalQualification -Product $manualProduct -SourceDirectory $postRepo -ReadApi $manualReadApi
    Assert ($verifiedManual.source -ceq 'manual-ci-dispatch' -and !$verifiedManual.relabeledAsMainValidation -and
        $verifiedManual.authoritative -and $verifiedManual.productionQualified -and !$verifiedManual.durableHistoryUsed -and
        $verifiedManual.authority -ceq 'owner-manual-ci-dispatch' -and !$verifiedManual.mainValidationRun -and
        $verifiedManual.ciRunId -eq 420 -and $verifiedManual.ciRunAttempt -eq 2 -and
        $verifiedManual.originalReleaseRunId -eq 780 -and $verifiedManual.originalReleaseRunAttempt -eq 1) `
        'Manual-CI product release must authenticate truthfully for metadata renewal without relabelling as Main validation or touching artifacts.'
    # Refusals: missing/failed/wrong-event release run, executed renewal job, failed/PR CI run, combined upstreamQualification + manualCiDispatch!
    $savedManualRelJobs = $manualApiState.relJobs
    foreach ($badManual in @(
        @{ name = 'missing-release-run'; apply = { $manualApiState.failRelApi = $true }; restore = { $manualApiState.failRelApi = $false } },
        @{ name = 'failed-release-run'; apply = { $manualApiState.relRun.conclusion = 'failure' }; restore = { $manualApiState.relRun.conclusion = 'success' } },
        @{ name = 'wrong-release-event'; apply = { $manualApiState.relRun.event = 'workflow_run' }; restore = { $manualApiState.relRun.event = 'workflow_dispatch' } },
        @{ name = 'wrong-release-workflow'; apply = { $manualApiState.relRun.path = '.github/workflows/ci.yml' }; restore = { $manualApiState.relRun.path = '.github/workflows/release.yml' } },
        @{ name = 'missing-publish-job'; apply = { $manualApiState.relJobs = @($manualApiState.relJobs | Where-Object { $_.name -cne 'publish' }) }; restore = { $manualApiState.relJobs = $savedManualRelJobs } },
        @{ name = 'executed-renewal-job'; apply = { $manualApiState.relJobs[2].conclusion = 'success' }; restore = { $manualApiState.relJobs[2].conclusion = 'skipped' } },
        @{ name = 'pr-ci-run'; apply = { $manualApiState.ciRun.event = 'pull_request' }; restore = { $manualApiState.ciRun.event = 'push' } },
        @{ name = 'failed-ci-job'; apply = { $manualApiState.ciJobs[6].conclusion = 'failure' }; restore = { $manualApiState.ciJobs[6].conclusion = 'success' } }
    )) {
        & $badManual.apply
        $mErr = $null
        try { $null = Assert-RenewalOriginalQualification -Product $manualProduct -SourceDirectory $postRepo -ReadApi $manualReadApi } catch { $mErr = $_.Exception.Message }
        & $badManual.restore
        Assert ($mErr -and $mErr -match 'Migration blocker') "Manual-CI renewal failed to block $($badManual.name) with migration blocker: $mErr"
    }
    $combinedProduct = $postProduct | ConvertTo-Json -Depth 12 | ConvertFrom-Json
    $combinedProduct | Add-Member -NotePropertyName manualCiDispatch -NotePropertyValue $manualProduct.manualCiDispatch
    Rejects { $null = Assert-RenewalOriginalQualification -Product $combinedProduct -SourceDirectory $postRepo -History $qualP.history -ReadApi $manualReadApi } 'product combining upstreamQualification and manualCiDispatch'

    # Pre-cutover historical source repo (no ci-two-tier-v2 policy, no obsolete scale opt-out test required).
    & git -C $histRepo init --quiet -b main
    'historical pre-cutover product' | Set-Content (Join-Path $histRepo 'app.txt')
    & git -C $histRepo add --all
    & git -C $histRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Historical H'
    $revH = (& git -C $histRepo rev-parse HEAD).Trim()

    $histState = @{
        ciRun = @{
            id = 42; event = 'push'; head_branch = 'main'; head_sha = $revH; status = 'completed'; conclusion = 'success'
            path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        ciBlob = 'a8070b98ddb256dbf6dfd8880c0ededfe9cdb369'
        ciJobs = @(
            @{ name = 'Core and view models'; status = 'completed'; conclusion = 'success' },
            @{ name = 'Real filesystem persistence'; status = 'completed'; conclusion = 'success' },
            @{ name = 'Actual Windows desktop smoke'; status = 'completed'; conclusion = 'success' },
            @{ name = 'High-resolution Windows smoke'; status = 'completed'; conclusion = 'success' },
            @{ name = 'CI'; status = 'completed'; conclusion = 'success' }
        )
        verRun = @{
            id = 43; event = 'workflow_run'; head_branch = 'main'; head_sha = $revH; status = 'completed'; conclusion = 'success'
            path = '.github/workflows/release.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        verJobs = @(
            @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Thorough non-UI performance'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Rich combined normal and held-export saves'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Rich logical Join, delivery, reopen and navigation'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Complete scale acceptance union'; status = 'completed'; conclusion = 'success' },
            @{ name = 'publish'; status = 'completed'; conclusion = 'success' }
        )
        failVerApi = $false
    }
    $histReadApi = {
        param($Endpoint, $Paginate)
        if ($Endpoint -match '/artifacts') { throw "Historical renewal must never depend on 30-day Actions artifacts: $Endpoint" }
        switch -Regex ($Endpoint) {
            '/contents/\.github/workflows/ci\.yml\?ref=' { return @{ type = 'file'; path = '.github/workflows/ci.yml'; sha = $histState.ciBlob } }
            '/actions/runs/42$' { return $histState.ciRun }
            '/actions/runs/42/jobs\?per_page=100$' { return @(@{ jobs = $histState.ciJobs }) }
            '/actions/runs/43$' { if ($histState.failVerApi) { throw 'HTTP 404: Not Found' }; return $histState.verRun }
            '/actions/runs/43/jobs\?per_page=100$' { if ($histState.failVerApi) { throw 'HTTP 404: Not Found' }; return @(@{ jobs = $histState.verJobs }) }
            default { throw "Unexpected historical API endpoint: $Endpoint" }
        }
    }
    $histProduct = [ordered]@{ schemaVersion = 1; sourceSha = $revH; version = '0.1.0'; tag = 'v0.1.0'; ciRunId = 42; verificationRunId = 43 }
    $verifiedHist = Assert-RenewalOriginalQualification -Product $histProduct -SourceDirectory $histRepo -ReadApi $histReadApi
    Assert ($verifiedHist.source -ceq 'historical-pre-cutover-release' -and !$verifiedHist.relabeledAsMainValidation -and
        $verifiedHist.authoritative -and $verifiedHist.productionQualified -and !$verifiedHist.durableHistoryUsed -and
        $verifiedHist.ciRunId -eq 42 -and $verifiedHist.originalVerificationRunId -eq 43 -and
        $verifiedHist.originalVerificationWorkflowPath -ceq '.github/workflows/release.yml' -and
        $verifiedHist.originalVerificationLayout -ceq 'isolated-workers') `
        'Pre-cutover historical release must retain its actual historical qualification source without relabelling as Main validation.'

    # Pre-split legacy single-worker historical release layout is also authenticated without relabelling.
    $savedVerJobs = $histState.verJobs
    $histState.verJobs = @(
        @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / Thorough non-UI performance'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / Genuine 10,000-Person WPF scale'; status = 'completed'; conclusion = 'success' },
        @{ name = 'publish'; status = 'completed'; conclusion = 'success' }
    )
    $verifiedLegacy = Assert-RenewalOriginalQualification -Product $histProduct -SourceDirectory $histRepo -ReadApi $histReadApi
    Assert ($verifiedLegacy.source -ceq 'historical-pre-cutover-release' -and !$verifiedLegacy.relabeledAsMainValidation -and
        $verifiedLegacy.originalVerificationLayout -ceq 'legacy-single-worker') 'Pre-split legacy historical release must be recognized truthfully.'
    $histState.verJobs = $savedVerJobs

    # Missing / unavailable / failed / incomplete / wrong-workflow historic qualification fails closed with explicit actionable migration blocker!
    $histState.failVerApi = $true
    $blockerErr = $null
    try { $null = Assert-RenewalOriginalQualification -Product $histProduct -SourceDirectory $histRepo -ReadApi $histReadApi } catch { $blockerErr = $_.Exception.Message }
    Assert ($blockerErr -and $blockerErr -match 'Migration blocker' -and $blockerErr -match 'Main validation') `
        "Missing historical qualification proof must fail closed with an actionable migration blocker: $blockerErr"
    $histState.failVerApi = $false

    foreach ($badHist in @(
        @{ name = 'failed-ver-run'; apply = { $histState.verRun.conclusion = 'failure' }; restore = { $histState.verRun.conclusion = 'success' } },
        @{ name = 'wrong-ver-workflow'; apply = { $histState.verRun.path = '.github/workflows/scale-verification.yml' }; restore = { $histState.verRun.path = '.github/workflows/release.yml' } },
        @{ name = 'wrong-ver-event'; apply = { $histState.verRun.event = 'workflow_dispatch' }; restore = { $histState.verRun.event = 'workflow_run' } },
        @{ name = 'wrong-ver-sha'; apply = { $histState.verRun.head_sha = '0' * 40 }; restore = { $histState.verRun.head_sha = $revH } },
        @{ name = 'missing-scale-union'; apply = { $histState.verJobs = @($histState.verJobs | Where-Object { $_.name -cne 'scale / Complete scale acceptance union' }) }; restore = { $histState.verJobs = $savedVerJobs } },
        @{ name = 'failed-non-ui-scale'; apply = { $histState.verJobs[1].conclusion = 'failure' }; restore = { $histState.verJobs[1].conclusion = 'success' } }
    )) {
        & $badHist.apply
        $err = $null
        try { $null = Assert-RenewalOriginalQualification -Product $histProduct -SourceDirectory $histRepo -ReadApi $histReadApi } catch { $err = $_.Exception.Message }
        & $badHist.restore
        Assert ($err -and $err -match 'Migration blocker') "Historical renewal failed to block $($badHist.name) with migration blocker: $err"
    }

    # --- Slice 2: Renewal plan, unchanged-binary enforcement, truthful originalQualification provenance & diagnostic non-publication ---
    $renWork = Join-Path $qualFixture 'ren-art'
    $origPostDir = Join-Path $renWork 'orig-post'
    $origHistDir = Join-Path $renWork 'orig-hist'
    $outPostDir = Join-Path $renWork 'out-post'
    $outHistDir = Join-Path $renWork 'out-hist'
    $outDiagDir = Join-Path $renWork 'out-diag'
    New-Item -ItemType Directory -Path $origPostDir, $origHistDir -Force | Out-Null
    $renKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        function Populate-ReleaseDir([string]$Dir, [string]$SourceSha, $QualSummary = $null, [long]$CiId = 420, [long]$VerId = 900) {
            foreach ($name in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.1.0-full.nupkg', 'geevensingh.OrgExplorer-win-Portable.zip')) {
                [IO.File]::WriteAllBytes((Join-Path $Dir $name), [Text.Encoding]::UTF8.GetBytes('abc'))
            }
            $pkg = Get-Item (Join-Path $Dir 'geevensingh.OrgExplorer-0.1.0-full.nupkg')
            $sha256 = (Get-FileHash $pkg.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            $sha1 = (Get-FileHash $pkg.FullName -Algorithm SHA1).Hash
            @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Version = '0.1.0'; Type = 'Full'; FileName = $pkg.Name; SHA1 = $sha1; SHA256 = $sha256; Size = $pkg.Length }) } |
                ConvertTo-Json -Depth 5 | Set-Content (Join-Path $Dir 'releases.win.json') -Encoding utf8NoBOM
            @(
                @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
                @{ Type = 'Full'; RelativeFileName = $pkg.Name },
                @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
            ) | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $Dir 'assets.win.json') -Encoding utf8NoBOM
            "$sha1 $($pkg.Name) $($pkg.Length)" | Set-Content (Join-Path $Dir 'RELEASES') -Encoding utf8NoBOM
            @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = '0.1.0'; platform = 'win-x64'; channel = 'win'
               artifacts = @(Get-ReleaseInventory $Dir) } |
                ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Dir 'package-metadata.json') -Encoding utf8NoBOM
            $null = New-SignedReleaseManifest -ReleaseDirectory $Dir -Version '0.1.0' -Key $renKey -KeyId 'ren-key' -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
            $dummyPlan = @{ sourceSha = $SourceSha; version = '0.1.0'; tag = 'v0.1.0'; lastSourceSha = ''; lastTag = '' }
            New-ReleaseProvenance -Plan $dummyPlan -ReleaseDirectory $Dir -CiRunId $CiId -VerificationRunId $VerId -Qualification $QualSummary
            $prov = Get-Content (Join-Path $Dir 'release-provenance.json') -Raw | ConvertFrom-Json
            $assets = @(Get-ReleaseInventory $Dir | ForEach-Object { @{ name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 } })
            $rel = @{ id = 100; tag_name = 'v0.1.0'; assets = $assets }
            return @{ product = $prov; productRelease = $rel; publication = $prov; publicationRelease = $rel }
        }

        $postQualSummary = [ordered]@{
            qualification = $qualP.qualificationRecord; candidate = $revP; ciRunId = 420; ciRunAttempt = 2
            validationRunId = 900; validationRunAttempt = 1
            qualificationPath = $qualP.qualificationPath; qualificationCommit = $qualP.qualificationCommit
            qualificationPayloadSha256 = $qualP.qualificationRecord.evidenceDigests.qualificationPayloadSha256
        }
        $postState = Populate-ReleaseDir -Dir $origPostDir -SourceSha $revP -QualSummary $postQualSummary -CiId 420 -VerId 900
        $histStateRel = Populate-ReleaseDir -Dir $origHistDir -SourceSha $revH -QualSummary $null -CiId 42 -VerId 43
        $dueAuth = @{ expiresAt = [DateTimeOffset]::UtcNow.AddDays(6).ToString('O') }

        # Post-cutover renewal plan + artifacts carry truthful main-validation originalQualification (never upstreamQualification).
        $postPlan = Get-MetadataRenewalPlan -State $postState -Authorization $dueAuth -ControllerRevision $revC -RunId 501 -Attempt 1 -OriginalQualification $verifiedPost
        Assert ($postPlan.publish -and $postPlan.version -ceq '0.1.0' -and $postPlan.sourceSha -ceq $revP -and $postPlan.controllerSha -ceq $revC -and
            $postPlan.originalQualification.source -ceq 'main-validation' -and $postPlan.originalQualification.validationRunId -eq 900) `
            'Post-cutover renewal plan must separate controllerSha from product sourceSha and bind originalQualification.'
        New-MetadataRenewalArtifacts -OriginalDirectory $origPostDir -Destination $outPostDir -Plan $postPlan -Key $renKey -KeyId 'ren-key' `
            -VerificationRunId 501 -ControllerCiRunId 777
        $postRenProv = Get-Content (Join-Path $outPostDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert ($postRenProv.kind -ceq 'metadata-renewal' -and $postRenProv.version -ceq '0.1.0' -and
            !($postRenProv.PSObject.Properties.Name -ccontains 'upstreamQualification') -and
            $postRenProv.originalQualification.source -ceq 'main-validation' -and
            $postRenProv.originalQualification.durableHistoryBranch -ceq 'ci-health-data' -and
            $postRenProv.originalQualification.qualificationCommit -ceq $qualP.qualificationCommit -and
            $postRenProv.originalQualification.validationRunId -eq 900 -and
            $postRenProv.verificationRunId -eq 501) `
            'Post-cutover renewed provenance must truthfully preserve durable original Main validation qualification separately from renewal run ID.'

        # Pre-cutover historical renewal artifacts record historical-pre-cutover-release WITHOUT relabelling as Main validation!
        $histPlan = Get-MetadataRenewalPlan -State $histStateRel -Authorization $dueAuth -ControllerRevision $revC -RunId 502 -Attempt 1 -OriginalQualification $verifiedHist
        New-MetadataRenewalArtifacts -OriginalDirectory $origHistDir -Destination $outHistDir -Plan $histPlan -Key $renKey -KeyId 'ren-key' `
            -VerificationRunId 502 -ControllerCiRunId 777
        $histRenProv = Get-Content (Join-Path $outHistDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert ($histRenProv.kind -ceq 'metadata-renewal' -and $histRenProv.version -ceq '0.1.0' -and
            $histRenProv.originalQualification.source -ceq 'historical-pre-cutover-release' -and
            !$histRenProv.originalQualification.relabeledAsMainValidation -and
            $histRenProv.originalQualification.originalVerificationRunId -eq 43 -and
            $histRenProv.originalQualification.originalVerificationWorkflowPath -ceq '.github/workflows/release.yml') `
            'Historical pre-cutover renewal provenance must retain its actual original qualification source without relabelling as Main validation.'

        # Owner-dispatched manual-CI renewal artifacts preserve manual-ci-dispatch originalQualification honestly without Main validation relabelling!
        $origManualDir = Join-Path $renWork 'orig-manual'
        $outManualDir = Join-Path $renWork 'out-manual'
        New-Item -ItemType Directory -Path $origManualDir -Force | Out-Null
        foreach ($fn in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.1.0-full.nupkg',
            'geevensingh.OrgExplorer-win-Portable.zip', 'releases.win.json', 'assets.win.json', 'RELEASES',
            'package-metadata.json', 'org-explorer-update.win-x64.json')) {
            Copy-Item -LiteralPath (Join-Path $origPostDir $fn) -Destination (Join-Path $origManualDir $fn)
        }
        $manualDispatchForDir = [ordered]@{
            source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
            workflowPath = '.github/workflows/release.yml'; releaseRunId = [long]780; releaseRunAttempt = 1
            ciWorkflowPath = '.github/workflows/ci.yml'; candidate = $revP; ciRunId = [long]420; ciRunAttempt = 2
            mainValidationRun = $false
        }
        New-ReleaseProvenance -Plan @{ sourceSha = $revP; version = '0.1.0'; tag = 'v0.1.0'; lastSourceSha = ''; lastTag = '' } `
            -ReleaseDirectory $origManualDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualDispatchForDir
        $origManualProv = Get-Content (Join-Path $origManualDir 'release-provenance.json') -Raw | ConvertFrom-Json
        $origManualAssets = @(Get-ReleaseInventory $origManualDir | ForEach-Object { @{ name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 } })
        $origManualRel = @{ id = 105; tag_name = 'v0.1.0'; assets = $origManualAssets }
        $manualStateRel = @{ product = $origManualProv; productRelease = $origManualRel; publication = $origManualProv; publicationRelease = $origManualRel }
        $manualPlan = Get-MetadataRenewalPlan -State $manualStateRel -Authorization $dueAuth -ControllerRevision $revC -RunId 504 -Attempt 1 -OriginalQualification $verifiedManual
        New-MetadataRenewalArtifacts -OriginalDirectory $origManualDir -Destination $outManualDir -Plan $manualPlan -Key $renKey -KeyId 'ren-key' `
            -VerificationRunId 504 -ControllerCiRunId 777
        $manualRenProv = Get-Content (Join-Path $outManualDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert ($manualRenProv.kind -ceq 'metadata-renewal' -and $manualRenProv.version -ceq '0.1.0' -and
            !($manualRenProv.PSObject.Properties.Name -ccontains 'upstreamQualification') -and
            !($manualRenProv.PSObject.Properties.Name -ccontains 'manualCiDispatch') -and
            $manualRenProv.originalQualification.source -ceq 'manual-ci-dispatch' -and
            !$manualRenProv.originalQualification.relabeledAsMainValidation -and
            !$manualRenProv.originalQualification.mainValidationRun -and
            $manualRenProv.originalQualification.ciRunId -eq 420 -and $manualRenProv.originalQualification.ciRunAttempt -eq 2 -and
            $manualRenProv.originalQualification.originalReleaseRunId -eq 780 -and $manualRenProv.originalQualification.originalReleaseRunAttempt -eq 1) `
            'Manual-CI metadata renewal must record preserved manual-ci-dispatch originalQualification without relabelling or carrying product manualCiDispatch.'
        # Refuse relabelling/downgrading/tampering manual-CI renewal provenance!
        Rejects { $null = Get-MetadataRenewalPlan -State $manualStateRel -Authorization $dueAuth -ControllerRevision $revC -RunId 505 -Attempt 1 -OriginalQualification $verifiedPost } 'manual-CI product relabelled as main-validation'
        Rejects { $null = Get-MetadataRenewalPlan -State $manualStateRel -Authorization $dueAuth -ControllerRevision $revC -RunId 505 -Attempt 1 -OriginalQualification $verifiedHist } 'manual-CI product downgraded to historical-pre-cutover-release'
        Rejects { $null = Get-MetadataRenewalPlan -State $postState -Authorization $dueAuth -ControllerRevision $revC -RunId 505 -Attempt 1 -OriginalQualification $verifiedManual } 'main-validation product relabelled as manual-ci-dispatch'
        $tamperedManualRen = $manualRenProv | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $tamperedManualRen.originalQualification.mainValidationRun = $true
        $tamperedManualRen | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outManualDir 'release-provenance.json') -Encoding utf8NoBOM
        Rejects { Assert-RenewalArtifacts -OriginalDirectory $origManualDir -RenewalDirectory $outManualDir -Plan $manualPlan -Key $renKey -KeyId 'ren-key' } 'manual-CI renewal with mainValidationRun=true'
        $tamperedManualRen = $manualRenProv | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $tamperedManualRen | Add-Member -NotePropertyName manualCiDispatch -NotePropertyValue $manualDispatchForDir
        $tamperedManualRen | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outManualDir 'release-provenance.json') -Encoding utf8NoBOM
        Rejects { Assert-RenewalArtifacts -OriginalDirectory $origManualDir -RenewalDirectory $outManualDir -Plan $manualPlan -Key $renKey -KeyId 'ren-key' } 'renewal provenance carrying manualCiDispatch property'
        $manualRenProv | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outManualDir 'release-provenance.json') -Encoding utf8NoBOM

        # Changed application binary in either original download or renewal directory MUST fail closed!
        $origNupkg = Join-Path $origPostDir 'geevensingh.OrgExplorer-0.1.0-full.nupkg'
        $savedBytes = [IO.File]::ReadAllBytes($origNupkg)
        [IO.File]::WriteAllBytes($origNupkg, [Text.Encoding]::UTF8.GetBytes('changed binary'))
        $changedErr = $null
        try {
            New-MetadataRenewalArtifacts -OriginalDirectory $origPostDir -Destination (Join-Path $renWork 'out-changed') -Plan $postPlan -Key $renKey -KeyId 'ren-key' `
                -VerificationRunId 501 -ControllerCiRunId 777
        } catch { $changedErr = $_.Exception.Message }
        [IO.File]::WriteAllBytes($origNupkg, $savedBytes)
        Assert ($changedErr -and $changedErr -match 'changed binaries|authoritative main-push qualification|byte-identical') `
            "Changed original binary must be rejected for metadata-only renewal: $changedErr"

        $outNupkg = Join-Path $outPostDir 'geevensingh.OrgExplorer-0.1.0-full.nupkg'
        [IO.File]::WriteAllBytes($outNupkg, [Text.Encoding]::UTF8.GetBytes('changed renewal binary'))
        Rejects { Assert-RenewalArtifacts -OriginalDirectory $origPostDir -RenewalDirectory $outPostDir -Plan $postPlan -Key $renKey -KeyId 'ren-key' } 'changed full package binary in renewal directory'
        [IO.File]::WriteAllBytes($outNupkg, $savedBytes)

        # Tampered originalQualification (relabelling historical as main-validation, or missing originalQualification) MUST fail closed!
        $planNoQual = [ordered]@{}
        foreach ($k in $postPlan.Keys) { $planNoQual[$k] = $postPlan[$k] }
        $planNoQual.Remove('originalQualification')
        Rejects { New-MetadataRenewalArtifacts -OriginalDirectory $origPostDir -Destination (Join-Path $renWork 'out-noqual') -Plan $planNoQual -Key $renKey -KeyId 'ren-key' -VerificationRunId 501 -ControllerCiRunId 777 } 'renewal without originalQualification'
        $tamperedHist = $histRenProv | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $tamperedHist.originalQualification.source = 'main-validation'
        $tamperedHist | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outHistDir 'release-provenance.json') -Encoding utf8NoBOM
        Rejects { Assert-RenewalArtifacts -OriginalDirectory $origHistDir -RenewalDirectory $outHistDir -Plan $histPlan -Key $renKey -KeyId 'ren-key' } 'historical renewal relabelled as main-validation'

        # Diagnostic rehearsal qualification is ONLY allowed with -AllowDiagnosticRehearsal and NEVER in production Publish-MetadataRenewal!
        $diagOrigQual = [ordered]@{
            source = 'diagnostic-rehearsal'; relabeledAsMainValidation = $false
            authoritative = $false; productionQualified = $false; referenceEligible = $false
            recordType = 'diagnostic-validation'; authority = 'diagnostic-manual'
            workflowPath = '.github/workflows/main-validation.yml'
            validationRunId = 900; validationRunAttempt = 1; cohortId = $qualP.qualificationRecord.cohort.cohortId
            qualificationPayloadSha256 = $qualP.qualificationRecord.evidenceDigests.qualificationPayloadSha256
        }
        Rejects { $null = Get-MetadataRenewalPlan -State $postState -Authorization $dueAuth -ControllerRevision $revC -RunId 503 -Attempt 1 -OriginalQualification $diagOrigQual } 'diagnostic-rehearsal plan without -AllowDiagnosticRehearsal'
        $diagPlan = Get-MetadataRenewalPlan -State $postState -Authorization $dueAuth -ControllerRevision $revC -RunId 503 -Attempt 1 -OriginalQualification $diagOrigQual -AllowDiagnosticRehearsal
        New-MetadataRenewalArtifacts -OriginalDirectory $origPostDir -Destination $outDiagDir -Plan $diagPlan -Key $renKey -KeyId 'ren-key' `
            -VerificationRunId 503 -ControllerCiRunId 777 -AllowDiagnosticRehearsal
        $diagProdErr = $null
        try {
            Assert-RenewalArtifacts -OriginalDirectory $origPostDir -RenewalDirectory $outDiagDir -Plan $diagPlan -Key $renKey -KeyId 'ren-key'
        } catch { $diagProdErr = $_.Exception.Message }
        Assert ($diagProdErr -ceq 'Diagnostic rehearsal qualification cannot authorize production metadata renewal.') `
            "Expected exact diagnostic-qualification refusal message from Assert-RenewalArtifacts, got: $diagProdErr"
        # An unrelated failure (e.g. missing original directory) must throw a distinct error, not the diagnostic-qualification refusal!
        $unrelatedErr = $null
        try {
            Assert-RenewalArtifacts -OriginalDirectory (Join-Path $renWork 'missing-orig') -RenewalDirectory $outDiagDir -Plan $diagPlan -Key $renKey -KeyId 'ren-key'
        } catch { $unrelatedErr = $_.Exception.Message }
        Assert ($null -ne $unrelatedErr -and $unrelatedErr -cne 'Diagnostic rehearsal qualification cannot authorize production metadata renewal.') `
            "Expected distinct unrelated exception message, got: $unrelatedErr"
        Rejects { Publish-MetadataRenewal -Plan $diagPlan -OriginalDirectory $origPostDir -RenewalDirectory $outDiagDir -ControllerCiRunId 777 -Key $renKey -KeyId 'ren-key' } 'diagnostic-rehearsal renewal published to production'

        # --- Slice 3: Metadata-only renewal isolation from newer Release intents & versionDecision compatibility (#246) ---
        $isoRepo = Join-Path $qualFixture 'iso-intents'
        $isoRemote = Join-Path $qualFixture 'iso-q.git'
        $origMinorDir = Join-Path $renWork 'orig-minor'
        $outMinorDir = Join-Path $renWork 'out-minor'
        New-Item -ItemType Directory -Path (Join-Path $isoRepo 'src\OrgExplorer.Desktop'), $origMinorDir -Force | Out-Null
        & git init --bare --quiet -b main $isoRemote
        & git -C $isoRepo init --quiet -b main
        Write-TwoTierSourcePolicies $isoRepo
        @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
            keys = @(@{ keyId = 'ren-key'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($renKey.ExportSubjectPublicKeyInfo()) }) } |
            ConvertTo-Json -Depth 5 | Set-Content (Join-Path $isoRepo 'src\OrgExplorer.Desktop\update-trust.json') -Encoding utf8NoBOM
        'product v0.2.0' | Set-Content (Join-Path $isoRepo 'app.txt') -Encoding utf8NoBOM
        & git -C $isoRepo add --all
        & git -C $isoRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Product v0.2.0'
        $revMinorP = (& git -C $isoRepo rev-parse HEAD).Trim()

        # Commit newer Release intents (minor + major 1.0.0) on main AFTER the published v0.2.0 product release!
        New-Item -ItemType Directory -Path (Join-Path $isoRepo 'eng\release-intents') -Force | Out-Null
        '{"schemaVersion":1,"kind":"minor","summary":"Future minor on main","rationale":"Must not affect metadata-only renewal."}' |
            Set-Content (Join-Path $isoRepo 'eng\release-intents\2026-12-10-future-minor.json') -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"major","summary":"Future 1.0.0 graduation on main","rationale":"Must not affect metadata-only renewal.","targetVersion":"1.0.0"}' |
            Set-Content (Join-Path $isoRepo 'eng\release-intents\2026-12-11-future-major.json') -Encoding utf8NoBOM
        & git -C $isoRepo add --all
        & git -C $isoRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Add newer Release intents on main'
        $revMainIntents = (& git -C $isoRepo rev-parse HEAD).Trim()

        $qualMinor = Add-ReleaseQualificationToHistory -WorkRoot $qualFixture -HistoryRemote $isoRemote -Revision $revMinorP `
            -BootstrapRevision $revMinorP -MainRevision $revMainIntents -ControllerHeadSha $revMainIntents `
            -CiRunId 430 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
            -ValidationRunId 910 -ValidationRunAttempt 1

        # Build original v0.2.0 product artifacts WITH full minor versionDecision in release-provenance.json.
        foreach ($name in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.2.0-full.nupkg', 'geevensingh.OrgExplorer-win-Portable.zip')) {
            [IO.File]::WriteAllBytes((Join-Path $origMinorDir $name), [Text.Encoding]::UTF8.GetBytes('v020'))
        }
        $minorPkg = Get-Item (Join-Path $origMinorDir 'geevensingh.OrgExplorer-0.2.0-full.nupkg')
        $minorSha256 = (Get-FileHash $minorPkg.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $minorSha1 = (Get-FileHash $minorPkg.FullName -Algorithm SHA1).Hash
        @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Version = '0.2.0'; Type = 'Full'; FileName = $minorPkg.Name; SHA1 = $minorSha1; SHA256 = $minorSha256; Size = $minorPkg.Length }) } |
            ConvertTo-Json -Depth 5 | Set-Content (Join-Path $origMinorDir 'releases.win.json') -Encoding utf8NoBOM
        @(
            @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
            @{ Type = 'Full'; RelativeFileName = $minorPkg.Name },
            @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
        ) | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $origMinorDir 'assets.win.json') -Encoding utf8NoBOM
        "$minorSha1 $($minorPkg.Name) $($minorPkg.Length)" | Set-Content (Join-Path $origMinorDir 'RELEASES') -Encoding utf8NoBOM
        @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = '0.2.0'; platform = 'win-x64'; channel = 'win'
           artifacts = @(Get-ReleaseInventory $origMinorDir) } |
            ConvertTo-Json -Depth 6 | Set-Content (Join-Path $origMinorDir 'package-metadata.json') -Encoding utf8NoBOM
        $null = New-SignedReleaseManifest -ReleaseDirectory $origMinorDir -Version '0.2.0' -Key $renKey -KeyId 'ren-key' -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
        $minorProdQual = [ordered]@{
            qualification = $qualMinor.qualificationRecord; candidate = $revMinorP; ciRunId = 430; ciRunAttempt = 1
            validationRunId = 910; validationRunAttempt = 1
            qualificationPath = $qualMinor.qualificationPath; qualificationCommit = $qualMinor.qualificationCommit
            qualificationPayloadSha256 = $qualMinor.qualificationRecord.evidenceDigests.qualificationPayloadSha256
        }
        $minorProdPlan = [ordered]@{
            sourceSha = $revMinorP; version = '0.2.0'; tag = 'v0.2.0'; lastSourceSha = ('1' * 40); lastTag = 'v0.1.9'
            versionDecision = [ordered]@{
                previousVersion = '0.1.9'; resolvedVersion = '0.2.0'; bump = 'minor'
                intents = @([ordered]@{
                    path = 'eng/release-intents/2026-12-08-shipped-minor.json'
                    kind = 'minor'; summary = 'Shipped minor capability'; rationale = 'Shipped feature.'
                })
                changedContracts = @()
            }
        }
        New-ReleaseProvenance -Plan $minorProdPlan -ReleaseDirectory $origMinorDir -CiRunId 430 -VerificationRunId 910 -Qualification $minorProdQual
        Assert-ReleaseInventory -ReleaseDirectory $origMinorDir -Version '0.2.0' -Key $renKey -KeyId 'ren-key'

        $isoProvText = Get-Content (Join-Path $origMinorDir 'release-provenance.json') -Raw
        $isoManifestText = Get-Content (Join-Path $origMinorDir 'org-explorer-update.win-x64.json') -Raw
        $isoRelAssets = @(Get-ReleaseInventory $origMinorDir | ForEach-Object {
            @{ id = if ($_.fileName -ceq 'release-provenance.json') { 81 } elseif ($_.fileName -ceq 'org-explorer-update.win-x64.json') { 82 } else { 83 }
               name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
        })
        $isoProductRel = @{ id = 80; draft = $false; prerelease = $false; published_at = '2026-12-08T00:00:00Z'; tag_name = 'v0.2.0'; assets = $isoRelAssets }
        $isoPublishedList = @($isoProductRel)
        $isoLatestRel = $isoProductRel
        $isoRenewedProvText = $null
        $isoCtrlJobs = @('Core and view models', 'Real filesystem persistence',
            'Actual Windows desktop smoke (people)', 'Actual Windows desktop smoke (workspace)',
            'High-resolution Windows smoke (reading)', 'High-resolution Windows smoke (context)', 'CI' |
            ForEach-Object { @{ name = $_; status = 'completed'; conclusion = 'success' } })
        $isoCtrlRun = @{
            id = 888; event = 'push'; head_branch = 'main'; head_sha = $revMainIntents; conclusion = 'success'; status = 'completed'
            path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        function gh {
            $global:LASTEXITCODE = 0
            if ($args[0] -cne 'api') { throw 'Unexpected gh command in renewal isolation fixture.' }
            switch -Regex ($args[1]) {
                '/releases$' { ConvertTo-Json -InputObject @(@($script:isoPublishedList)) -Depth 15 -Compress; return }
                '/releases/latest$' { $script:isoLatestRel | ConvertTo-Json -Depth 15 -Compress; return }
                '/releases/assets/81$' { $script:isoProvText; return }
                '/releases/assets/82$' { $script:isoManifestText; return }
                '/releases/assets/91$' { $script:isoRenewedProvText; return }
                '/git/ref/heads/main$' { @{ object = @{ sha = $script:revMainIntents } } | ConvertTo-Json -Compress; return }
                '/git/ref/tags/(v0\.2\.0|metadata-v0\.2\.0-510-1)$' { @{ object = @{ sha = $script:revMinorP; type = 'commit' } } | ConvertTo-Json -Compress; return }
                '/actions/workflows/ci\.yml/runs\?' { @{ workflow_runs = @($script:isoCtrlRun) } | ConvertTo-Json -Depth 10 -Compress; return }
                '/actions/runs/888$' { $script:isoCtrlRun | ConvertTo-Json -Depth 10 -Compress; return }
                '/actions/runs/888/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $script:isoCtrlJobs }) -Depth 10 -Compress; return }
                default { throw "Unexpected renewal isolation endpoint: $($args[1])" }
            }
        }
        try {
            $isoCtx = Get-MetadataRenewalContext -Root $isoRepo -ControllerRevision $revMainIntents -RunId 510 -Attempt 1 `
                -HistoryRemote $isoRemote -AllowLocalFixture
            Assert ($isoCtx.plan.publish -and $isoCtx.plan.version -ceq '0.2.0' -and $isoCtx.plan.tag -ceq 'v0.2.0' -and
                $isoCtx.plan.sourceSha -ceq $revMinorP -and $isoCtx.plan.controllerSha -ceq $revMainIntents -and
                $isoCtx.plan.publicationTag -ceq 'metadata-v0.2.0-510-1' -and
                $isoCtx.state.product.versionDecision.bump -ceq 'minor' -and
                $isoCtx.state.product.versionDecision.resolvedVersion -ceq '0.2.0') `
                'Metadata-only renewal must preserve original v0.2.0 Release version and sourceSha without evaluating newer minor/major Release intents on main.'

            New-MetadataRenewalArtifacts -OriginalDirectory $origMinorDir -Destination $outMinorDir -Plan $isoCtx.plan -Key $renKey -KeyId 'ren-key' `
                -VerificationRunId 510 -ControllerCiRunId 888
            $isoRenProv = Get-Content (Join-Path $outMinorDir 'release-provenance.json') -Raw | ConvertFrom-Json
            $isoRenEnv = Get-Content (Join-Path $outMinorDir 'org-explorer-update.win-x64.json') -Raw | ConvertFrom-Json
            $isoRenPayload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($isoRenEnv.payload)) | ConvertFrom-Json
            Assert ($isoRenProv.kind -ceq 'metadata-renewal' -and $isoRenProv.version -ceq '0.2.0' -and
                $isoRenProv.tag -ceq 'v0.2.0' -and $isoRenProv.sourceSha -ceq $revMinorP -and
                !($isoRenProv.PSObject.Properties.Name -ccontains 'versionDecision') -and
                $isoRenPayload.version -ceq '0.2.0' -and $isoRenPayload.releaseTag -ceq 'v0.2.0' -and
                $isoRenPayload.assets[0].url -ceq 'https://github.com/geevensingh/org-explorer/releases/download/v0.2.0/geevensingh.OrgExplorer-0.2.0-full.nupkg') `
                'Renewed metadata artifacts must preserve exact original v0.2.0 app version/package URL and omit versionDecision.'

            # Get-ReleasePublicationState / Get-LastSuccessfulRelease reading both v0.2.0 (with versionDecision) and its renewal returns v0.2.0 cleanly.
            $isoRenewedProvText = Get-Content (Join-Path $outMinorDir 'release-provenance.json') -Raw
            $isoRenAssets = @(Get-ReleaseInventory $outMinorDir | ForEach-Object {
                @{ id = if ($_.fileName -ceq 'release-provenance.json') { 91 } else { 92 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
            })
            $isoRenewedRel = @{ id = 85; draft = $false; prerelease = $false; published_at = '2026-12-12T00:00:00Z'; tag_name = 'metadata-v0.2.0-510-1'; assets = $isoRenAssets }
            $isoPublishedList = @($isoProductRel, $isoRenewedRel); $isoLatestRel = $isoRenewedRel
            $afterRenState = Get-ReleasePublicationState
            Assert ($afterRenState.product.version -ceq '0.2.0' -and $afterRenState.product.versionDecision.bump -ceq 'minor' -and
                $afterRenState.publication.kind -ceq 'metadata-renewal' -and
                $afterRenState.publicationRelease.tag_name -ceq 'metadata-v0.2.0-510-1') `
                'Get-ReleasePublicationState must read a renewed product release carrying versionDecision cleanly.'

            # Smuggling versionDecision onto a metadata-renewal provenance must fail closed in Assert-RenewalArtifacts AND Get-PublishedReleaseProvenance!
            $smuggledRen = $isoRenProv | ConvertTo-Json -Depth 12 | ConvertFrom-Json
            $smuggledRen | Add-Member -NotePropertyName versionDecision -NotePropertyValue $minorProdPlan.versionDecision
            $smuggledRenText = $smuggledRen | ConvertTo-Json -Depth 12
            $smuggledRenText | Set-Content (Join-Path $outMinorDir 'release-provenance.json') -Encoding utf8NoBOM
            Rejects { Assert-RenewalArtifacts -OriginalDirectory $origMinorDir -RenewalDirectory $outMinorDir -Plan $isoCtx.plan -Key $renKey -KeyId 'ren-key' } 'metadata-renewal provenance carrying versionDecision'
            $isoRenewedProvText = $smuggledRenText
            Rejects { Get-ReleasePublicationState } 'published metadata-renewal provenance carrying versionDecision'
            $isoRenProv | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $outMinorDir 'release-provenance.json') -Encoding utf8NoBOM

            # Tampered versionDecision on original product provenance must be rejected even when originalProvenanceSha256 matches on direct Assert-RenewalArtifacts!
            $tamperedOrigDir = Join-Path $renWork 'orig-minor-tampered'
            Copy-Item -Path $origMinorDir -Destination $tamperedOrigDir -Recurse -Force
            $badOrigProv = $isoProvText | ConvertFrom-Json
            $badOrigProv.versionDecision.bump = 'invalid'
            $badOrigProv | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $tamperedOrigDir 'release-provenance.json') -Encoding utf8NoBOM
            $tamperedPlan = [ordered]@{}
            foreach ($k in $isoCtx.plan.Keys) { $tamperedPlan[$k] = $isoCtx.plan[$k] }
            $tamperedPlan.originalProvenanceSha256 = (Get-FileHash (Join-Path $tamperedOrigDir 'release-provenance.json') -Algorithm SHA256).Hash.ToLowerInvariant()
            $tamperedOutDir = Join-Path $renWork 'out-minor-tampered'
            Copy-Item -Path $outMinorDir -Destination $tamperedOutDir -Recurse -Force
            $tamperedOutProv = Get-Content (Join-Path $tamperedOutDir 'release-provenance.json') -Raw | ConvertFrom-Json
            $tamperedOutProv.originalProvenanceSha256 = $tamperedPlan.originalProvenanceSha256
            $tamperedOutProv | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $tamperedOutDir 'release-provenance.json') -Encoding utf8NoBOM
            Rejects { Assert-RenewalArtifacts -OriginalDirectory $tamperedOrigDir -RenewalDirectory $tamperedOutDir -Plan $tamperedPlan -Key $renKey -KeyId 'ren-key' } 'original product provenance with tampered versionDecision in Assert-RenewalArtifacts'
        } finally { Remove-Item Function:\gh }
    } finally { $renKey.Dispose() }
} finally {
    if (Test-Path -LiteralPath $qualFixture) { Remove-Item -LiteralPath $qualFixture -Recurse -Force }
}
Write-Host "PASS: $checks metadata renewal checks."
