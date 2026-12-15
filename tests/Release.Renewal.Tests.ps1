$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"

$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Renewal accepted $Reason."
}

# Verify deleted ci-health-data parameters are gone from renewal functions.
foreach ($fn in @('Get-MetadataRenewalContext', 'Assert-RenewalSnapshot', 'Publish-MetadataRenewal')) {
    $pNames = (Get-Command $fn).Parameters.Keys
    Assert ($pNames -cnotcontains 'History' -and $pNames -cnotcontains 'HistoryRemote') "$fn must not retain ci-health-data History/HistoryRemote parameters."
}

$now = [DateTimeOffset]::Parse('2026-12-15T00:00:00Z')
$revA = 'a' * 40
$revC = 'c' * 40
$product = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
    ciRunId = 420; ciRunAttempt = 1; verificationRunId = 780; verificationRunAttempt = 1
    triggerEvent = 'workflow_run'; scaleVerified = $true
}
$oqValid = [ordered]@{
    source = 'github-actions-release'; authoritative = $true; productionQualified = $true
    triggerEvent = 'workflow_run'; ciWorkflowPath = '.github/workflows/ci.yml'
    ciRunId = 420; ciRunAttempt = 1; originalReleaseWorkflowPath = '.github/workflows/release.yml'
    originalReleaseRunId = 780; originalReleaseRunAttempt = 1; scaleVerified = $true
}
$state = @{
    product = $product
    productRelease = @{ id = 1; tag_name = 'v0.1.25'; assets = @(@{ name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
    publicationRelease = @{ id = 1; tag_name = 'v0.1.25'; assets = @(@{ name = 'org-explorer-update.win-x64.json'; digest = 'sha256:' + ('d' * 64) }) }
}

# 1. Renewal plan 14-day / <=7-day window & idempotency
$authorization = @{ expiresAt = $now.AddDays(8).ToString('O') }
Assert (!(Get-MetadataRenewalPlan -State $null -Authorization $null -ControllerRevision $revC -RunId 123 -Attempt 1 -Now $now).publish) 'No product must be no-op.'
Assert (!(Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $revC -RunId 123 -Attempt 1 -Now $now -OriginalQualification $oqValid).publish) 'Fresh (>7d) metadata must not publish.'
$authorization.expiresAt = $now.AddDays(7).ToString('O')
$plan = Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $revC -RunId 123 -Attempt 1 -Now $now -OriginalQualification $oqValid
Assert ($plan.publish -and $plan.version -ceq '0.1.25' -and $plan.tag -ceq 'v0.1.25' -and
    $plan.publicationTag -ceq 'metadata-v0.1.25-123-1' -and $plan.sourceSha -ceq $revA) 'Renewal at <=7 days must preserve app version and allocate metadata tag.'
$authorization.expiresAt = $now.AddDays(-1).ToString('O')
Assert ((Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $revC -RunId 123 -Attempt 2 -Now $now -OriginalQualification $oqValid).publicationTag -ceq 'metadata-v0.1.25-123-2') 'Overdue retry allocates new immutable metadata tag.'
$authorization.expiresAt = $now.AddDays(14).ToString('O')
Assert (!(Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $revC -RunId 124 -Attempt 1 -Now $now -OriginalQualification $oqValid).publish) 'Renewed 14-day metadata must be idempotent no-op.'

# 2. Assert-RenewalOriginalQualificationProvenance single-schema & legacy refusals
Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqValid -Product $product
$checks++

$productHotfix = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
    ciRunId = 420; ciRunAttempt = 1; verificationRunId = 780; verificationRunAttempt = 1
    triggerEvent = 'workflow_dispatch'; scaleVerified = $false; hotfixReason = 'Emergency fix'
}
$oqHotfix = [ordered]@{
    source = 'github-actions-release'; authoritative = $true; productionQualified = $true
    triggerEvent = 'workflow_dispatch'; ciWorkflowPath = '.github/workflows/ci.yml'
    ciRunId = 420; ciRunAttempt = 1; originalReleaseWorkflowPath = '.github/workflows/release.yml'
    originalReleaseRunId = 780; originalReleaseRunAttempt = 1; scaleVerified = $false
    hotfixReason = 'Emergency fix'
}
Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqHotfix -Product $productHotfix
$checks++

# Rehearsal qualification: accepted ONLY with -AllowRehearsal, rejected with exact message without it!
$oqRehearsal = [ordered]@{
    source = 'rehearsal'; authoritative = $false; productionQualified = $false
    rehearsalRunId = 900; rehearsalRunAttempt = 1
}
Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqRehearsal -AllowRehearsal
$checks++
$rehRejected = $false
try { Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqRehearsal }
catch {
    Assert ($_.Exception.Message -ceq 'Rehearsal qualification cannot authorize production metadata renewal.') "Unexpected rehearsal refusal message: $($_.Exception.Message)"
    $rehRejected = $true
}
Assert $rehRejected 'Rehearsal qualification must never pass production renewal verification.'

# All 3 deleted legacy renewal sources MUST be rejected!
foreach ($legacySource in @('main-validation', 'manual-ci-dispatch', 'historical-pre-cutover-release', 'diagnostic-rehearsal')) {
    Rejects {
        Assert-RenewalOriginalQualificationProvenance -OriginalQualification @{
            source = $legacySource; authoritative = $true; productionQualified = $true
        }
    } "deleted legacy renewal source '$legacySource'"
}
# Disagreement with Product must fail closed!
$oqMismatch = $oqValid | ConvertTo-Json -Depth 6 | ConvertFrom-Json -AsHashtable; $oqMismatch.originalReleaseRunId = 999
Rejects { Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqMismatch -Product $product } 'mismatched originalReleaseRunId'
$oqMismatch2 = $oqValid | ConvertTo-Json -Depth 6 | ConvertFrom-Json -AsHashtable; $oqMismatch2.scaleVerified = $false; $oqMismatch2.hotfixReason = 'forged'
Rejects { Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqMismatch2 -Product $product } 'mismatched scaleVerified'

# 3. Get-ReleasePublicationState + Get-LastSuccessfulRelease with new renewal provenance
$metadataProvenance = [ordered]@{
    schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
    publicationTag = 'metadata-v0.1.25-123-1'; originalReleaseId = 1; originalProvenanceSha256 = 'b' * 64
    controllerSha = $revC; controllerCiRunId = 421; ciRunId = 420; verificationRunId = 123
    originalQualification = $oqValid
}
$originalRelease = @{ id = 1; draft = $false; prerelease = $false; tag_name = 'v0.1.25'; published_at = '2026-12-01T00:00:00Z'
    assets = @(@{ id = 10; name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
$metadataRelease = @{ id = 2; draft = $false; prerelease = $false; tag_name = 'metadata-v0.1.25-123-1'; published_at = '2026-12-09T00:00:00Z'
    assets = @(@{ id = 20; name = 'release-provenance.json'; digest = 'sha256:' + ('e' * 64) }) }
$published = @($originalRelease, $metadataRelease)
function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -cne 'api') { throw 'Unexpected external effect in renewal read fixture.' }
    switch -Regex ($args[1]) {
        '/releases$' { ConvertTo-Json -InputObject @(@($script:published)) -Depth 15 -Compress; return }
        '/releases/assets/10$' { $script:product | ConvertTo-Json -Depth 10 -Compress; return }
        '/releases/assets/20$' { $script:metadataProvenance | ConvertTo-Json -Depth 10 -Compress; return }
        '/git/ref/tags/' { @{ object = @{ sha = $revA; type = 'commit' } } | ConvertTo-Json -Compress; return }
        default { throw "Unexpected external renewal request: $($args[1])" }
    }
}
try {
    $last = Get-LastSuccessfulRelease
    Assert ($last.tag -ceq 'v0.1.25' -and $last.version -ceq '0.1.25') 'Metadata renewal must never replace product baseline.'
    $remoteState = Get-ReleasePublicationState
    Assert ($remoteState.publicationRelease.tag_name -ceq 'metadata-v0.1.25-123-1' -and $remoteState.productRelease.id -eq 1) 'Renewal state lost original or latest release.'
    $metadataRelease.published_at = $originalRelease.published_at
    Assert ((Get-ReleasePublicationState).publicationRelease.id -eq 2) 'Same-second tiebreak must select newer ID.'
    $metadataRelease.published_at = '2026-12-09T00:00:00Z'
    foreach ($field in @('sourceSha', 'tag', 'version', 'originalReleaseId', 'originalProvenanceSha256', 'ciRunId')) {
        $old = $metadataProvenance[$field]; $metadataProvenance[$field] = 'wrong'
        Rejects { Get-LastSuccessfulRelease } "metadata with wrong $field"
        $metadataProvenance[$field] = $old
    }
    $published = @($metadataRelease)
    Rejects { Get-ReleasePublicationState } 'orphan metadata with no app release'

    # Legacy pre-cutover metadata-renewal baselines (manual-ci-dispatch, main-validation, historical-pre-cutover-release)
    # must NOT deadlock Get-LastSuccessfulRelease / Get-ReleasePublicationState, while new renewal planning remains strict!
    $savedProduct = $script:product
    $savedMetadata = $script:metadataProvenance
    foreach ($legacyCase in @(
        @{
            name = 'manual-ci-dispatch (v0.1.24)'
            version = '0.1.24'; tag = 'v0.1.24'; metaTag = 'metadata-v0.1.24-900-1'; runId = 900
            prod = [ordered]@{
                schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.24'; tag = 'v0.1.24'
                ciRunId = 410; verificationRunId = 710
                manualCiDispatch = [ordered]@{ source = 'manual-ci-dispatch'; releaseRunId = 710; ciRunId = 410 }
            }
            oq = [ordered]@{
                source = 'manual-ci-dispatch'; relabeledAsMainValidation = $false; authoritative = $true; productionQualified = $true
                durableHistoryUsed = $false; authority = 'owner-manual-ci-dispatch'; ciWorkflowPath = '.github/workflows/ci.yml'
                ciRunId = 410; ciRunAttempt = 1; originalReleaseWorkflowPath = '.github/workflows/release.yml'
                originalReleaseRunId = 710; originalReleaseRunAttempt = 1; mainValidationRun = $false
            }
        },
        @{
            name = 'main-validation (v0.1.22)'
            version = '0.1.22'; tag = 'v0.1.22'; metaTag = 'metadata-v0.1.22-901-1'; runId = 901
            prod = [ordered]@{
                schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.22'; tag = 'v0.1.22'
                ciRunId = 411; verificationRunId = 711
                upstreamQualification = [ordered]@{ source = 'main-validation'; validationRunId = 711; ciRunId = 411 }
            }
            oq = [ordered]@{
                source = 'main-validation'; relabeledAsMainValidation = $false; authoritative = $true; productionQualified = $true
                durableHistoryUsed = $true; ciRunId = 411; validationRunId = 711
            }
        },
        @{
            name = 'historical-pre-cutover-release (v0.1.14)'
            version = '0.1.14'; tag = 'v0.1.14'; metaTag = 'metadata-v0.1.14-902-1'; runId = 902
            prod = [ordered]@{
                schemaVersion = 1; sourceSha = $revA; version = '0.1.14'; tag = 'v0.1.14'
                ciRunId = 412; verificationRunId = 712
            }
            oq = [ordered]@{
                source = 'historical-pre-cutover-release'; relabeledAsMainValidation = $false; authoritative = $true; productionQualified = $true
                durableHistoryUsed = $false; ciRunId = 412; originalVerificationRunId = 712
                originalVerificationWorkflowPath = '.github/workflows/release.yml'; originalVerificationLayout = 'isolated-workers'
            }
        }
    )) {
        $script:product = $legacyCase.prod
        $script:metadataProvenance = [ordered]@{
            schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = $revA; version = $legacyCase.version; tag = $legacyCase.tag
            publicationTag = $legacyCase.metaTag; originalReleaseId = 1; originalProvenanceSha256 = 'b' * 64
            controllerSha = $revC; controllerCiRunId = 421; ciRunId = $legacyCase.prod.ciRunId; verificationRunId = $legacyCase.runId
            originalQualification = $legacyCase.oq
        }
        $legOrigRel = @{ id = 1; draft = $false; prerelease = $false; tag_name = $legacyCase.tag; published_at = '2026-12-01T00:00:00Z'
            assets = @(@{ id = 10; name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
        $legMetaRel = @{ id = 2; draft = $false; prerelease = $false; tag_name = $legacyCase.metaTag; published_at = '2026-12-09T00:00:00Z'
            assets = @(@{ id = 20; name = 'release-provenance.json'; digest = 'sha256:' + ('e' * 64) }) }
        $published = @($legOrigRel, $legMetaRel)

        $legLast = Get-LastSuccessfulRelease
        Assert ($legLast.tag -ceq $legacyCase.tag -and $legLast.version -ceq $legacyCase.version -and $legLast.sourceSha -ceq $revA) `
            "Get-LastSuccessfulRelease deadlocked on legacy renewal $($legacyCase.name)."
        $legState = Get-ReleasePublicationState
        Assert ($legState.product.tag -ceq $legacyCase.tag -and $legState.publicationRelease.tag_name -ceq $legacyCase.metaTag) `
            "Get-ReleasePublicationState lost product or legacy renewal for $($legacyCase.name)."

        # Strict renewal planning (no -AllowLegacyBaseline) MUST still refuse legacy sources!
        Rejects {
            Get-MetadataRenewalPlan -State $legState -Authorization @{ expiresAt = $now.AddDays(3).ToString('O') } `
                -ControllerRevision $revC -RunId 999 -Attempt 1 -Now $now -OriginalQualification $legacyCase.oq
        } "new renewal planning with legacy source $($legacyCase.name)"
    }

    # Even with -AllowLegacyBaseline on read-only inspection, rehearsal/tampered/mismatched renewals must fail closed!
    $script:product = [ordered]@{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.24'; tag = 'v0.1.24'
        ciRunId = 410; verificationRunId = 710
        manualCiDispatch = [ordered]@{ source = 'manual-ci-dispatch'; releaseRunId = 710; ciRunId = 410 }
    }
    $badLegOrigRel = @{ id = 1; draft = $false; prerelease = $false; tag_name = 'v0.1.24'; published_at = '2026-12-01T00:00:00Z'
        assets = @(@{ id = 10; name = 'release-provenance.json'; digest = 'sha256:' + ('b' * 64) }) }
    $badLegMetaRel = @{ id = 2; draft = $false; prerelease = $false; tag_name = 'metadata-v0.1.24-900-1'; published_at = '2026-12-09T00:00:00Z'
        assets = @(@{ id = 20; name = 'release-provenance.json'; digest = 'sha256:' + ('e' * 64) }) }
    $published = @($badLegOrigRel, $badLegMetaRel)
    foreach ($badLegacyOq in @(
        @{ name = 'diagnostic-rehearsal'; oq = @{ source = 'diagnostic-rehearsal'; authoritative = $false; productionQualified = $false } },
        @{ name = 'rehearsal'; oq = @{ source = 'rehearsal'; authoritative = $false; productionQualified = $false; rehearsalRunId = 900; rehearsalRunAttempt = 1 } },
        @{ name = 'non-authoritative legacy'; oq = @{ source = 'manual-ci-dispatch'; authoritative = $false; productionQualified = $true; ciRunId = 410 } },
        @{ name = 'mismatched legacy schema (main-validation on manualCiDispatch product)'; oq = @{ source = 'main-validation'; authoritative = $true; productionQualified = $true; ciRunId = 410 } },
        @{ name = 'mismatched legacy ciRunId'; oq = @{ source = 'manual-ci-dispatch'; authoritative = $true; productionQualified = $true; ciRunId = 999 } }
    )) {
        $script:metadataProvenance = [ordered]@{
            schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = $revA; version = '0.1.24'; tag = 'v0.1.24'
            publicationTag = 'metadata-v0.1.24-900-1'; originalReleaseId = 1; originalProvenanceSha256 = 'b' * 64
            controllerSha = $revC; controllerCiRunId = 421; ciRunId = 410; verificationRunId = 900
            originalQualification = $badLegacyOq.oq
        }
        Rejects { Get-LastSuccessfulRelease } "baseline read with $($badLegacyOq.name)"
    }
    $script:product = $savedProduct
    $script:metadataProvenance = $savedMetadata

    $published = @()
    Assert ($null -eq (Get-ReleasePublicationState)) 'No releases must remain no-op.'
} finally { Remove-Item Function:\gh }

# 4. Read-ReleaseAuthorization + New-MetadataRenewalArtifacts + Assert-RenewalArtifacts + Publish-MetadataRenewal
$fixture = Join-Path $PSScriptRoot ('..\.test-workspaces\metadata-renewal-' + [guid]::NewGuid().ToString('N'))
$origDir = Join-Path $fixture 'original'
$renDir = Join-Path $fixture 'renewed'
New-Item $origDir -ItemType Directory -Force | Out-Null
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $trustFile = Join-Path $fixture 'public-trust.json'
    @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
        keys = @(@{ keyId = 'original-app-key'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) }) } |
        ConvertTo-Json -Depth 5 | Set-Content $trustFile

    $pkgName = 'geevensingh.OrgExplorer-0.1.25-full.nupkg'
    [IO.File]::WriteAllBytes((Join-Path $origDir $pkgName), [Text.Encoding]::UTF8.GetBytes('abc'))
    [IO.File]::WriteAllBytes((Join-Path $origDir 'geevensingh.OrgExplorer-win-Setup.exe'), [Text.Encoding]::UTF8.GetBytes('setup'))
    [IO.File]::WriteAllBytes((Join-Path $origDir 'geevensingh.OrgExplorer-win-Portable.zip'), [Text.Encoding]::UTF8.GetBytes('portable'))
    $pkgPath = Join-Path $origDir $pkgName
    $sha256 = (Get-FileHash $pkgPath -Algorithm SHA256).Hash
    $sha1 = (Get-FileHash $pkgPath -Algorithm SHA1).Hash
    @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Type = 'Full'; Version = '0.1.25'; FileName = $pkgName; Size = 3; SHA256 = $sha256; SHA1 = $sha1 }) } |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $origDir 'releases.win.json') -Encoding utf8NoBOM
    @(
        @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
        @{ Type = 'Full'; RelativeFileName = $pkgName },
        @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
    ) | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $origDir 'assets.win.json') -Encoding utf8NoBOM
    "$sha1 $pkgName 3" | Set-Content (Join-Path $origDir 'RELEASES') -Encoding utf8NoBOM
    $baseArtifacts = @(Get-ReleaseInventory $origDir)
    @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = '0.1.25'; platform = 'win-x64'; channel = 'win'; artifacts = $baseArtifacts } |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $origDir 'package-metadata.json') -Encoding utf8NoBOM
    $manifestPath = New-SignedReleaseManifest -ReleaseDirectory $origDir -Version '0.1.25' -Key $key -KeyId 'original-app-key' -Now ([DateTimeOffset]::UtcNow.AddDays(-10))
    $origPlan = @{ sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'; lastSourceSha = ''; lastTag = '' }
    New-ReleaseProvenance -Plan $origPlan -ReleaseDirectory $origDir -CiRunId 420 -CiRunAttempt 1 `
        -VerificationRunId 780 -VerificationRunAttempt 1 -TriggerEvent 'workflow_run' -ScaleVerified $true

    $origProvObj = Get-Content (Join-Path $origDir 'release-provenance.json') -Raw | ConvertFrom-Json
    $origProvSha = (Get-FileHash (Join-Path $origDir 'release-provenance.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifestText = Get-Content $manifestPath -Raw
    $auth = Read-ReleaseAuthorization -Text $manifestText -TrustFile $trustFile -Product $origProvObj -AllowExpired
    Assert ($auth.releaseTag -ceq 'v0.1.25' -and ([DateTimeOffset]$auth.expiresAt - [DateTimeOffset]$auth.issuedAt).TotalDays -eq 14) '14-day signed manifest validity must be preserved.'
    Rejects { Read-ReleaseAuthorization -Text $manifestText.Replace('"ES256"', '"none"') -TrustFile $trustFile -Product $origProvObj -AllowExpired } 'untrusted algorithm'
    Rejects { Read-ReleaseAuthorization -Text $manifestText.Insert(1, '"keyId":"original-app-key",') -TrustFile $trustFile -Product $origProvObj -AllowExpired } 'duplicate envelope field'

    $origAssets = @(Get-ReleaseInventory $origDir | ForEach-Object { @{ id = 10; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 } })
    $origRel = @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-12-01T00:00:00Z'; tag_name = 'v0.1.25'; assets = $origAssets }
    $liveState = @{ product = $origProvObj; productRelease = $origRel; publication = $origProvObj; publicationRelease = $origRel }
    $renPlan = Get-MetadataRenewalPlan -State $liveState -Authorization $auth -ControllerRevision $revC -RunId 850 -Attempt 1 -OriginalQualification $oqValid
    Assert ($renPlan.publish -and $renPlan.originalProvenanceSha256 -ceq $origProvSha) 'Due renewal plan failed on real 14-day manifest with 4 days left.'

    New-MetadataRenewalArtifacts -OriginalDirectory $origDir -Destination $renDir -Plan $renPlan -Key $key -KeyId 'original-app-key' `
        -VerificationRunId 850 -ControllerCiRunId 421
    $renProv = Get-Content (Join-Path $renDir 'release-provenance.json') -Raw | ConvertFrom-Json
    Assert ($renProv.kind -ceq 'metadata-renewal' -and $renProv.originalQualification.source -ceq 'github-actions-release' -and
        !($renProv.PSObject.Properties.Name -ccontains 'versionDecision')) 'Renewal provenance must preserve single-schema originalQualification without versionDecision.'

    # Mutated binary in renewed directory must fail closed!
    $savedSetup = [IO.File]::ReadAllBytes((Join-Path $renDir 'geevensingh.OrgExplorer-win-Setup.exe'))
    [IO.File]::WriteAllBytes((Join-Path $renDir 'geevensingh.OrgExplorer-win-Setup.exe'), [Text.Encoding]::UTF8.GetBytes('tampered'))
    Rejects { Assert-RenewalArtifacts -OriginalDirectory $origDir -RenewalDirectory $renDir -Plan $renPlan -Key $key -KeyId 'original-app-key' } 'tampered renewal bootstrap binary'
    [IO.File]::WriteAllBytes((Join-Path $renDir 'geevensingh.OrgExplorer-win-Setup.exe'), $savedSetup)

    # Full Publish-MetadataRenewal with Actions-API re-auth in BeforePromotion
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
    $relJobs = @(
        @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / Higher-tier reporting graph'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / Non-UI 10K performance'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / UI 10K scale (prefix)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'scale / UI 10K scale (tail)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'publish'; status = 'completed'; conclusion = 'success' },
        @{ name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped' },
        @{ name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped' }
    )
    $effects = [Collections.Generic.List[string]]::new()
    $renRemoteAssets = @()
    $renDraft = $true
    $renBody = ''
    function gh {
        $arguments = @($args)
        $global:LASTEXITCODE = 0
        if ($arguments[0] -eq 'release' -and $arguments[1] -eq 'upload') {
            $script:effects.Add('upload')
            $script:renRemoteAssets = @(Get-ChildItem $renDir -File | ForEach-Object {
                @{ name = $_.Name; size = $_.Length; digest = 'sha256:' + (Get-FileHash $_.FullName).Hash.ToLowerInvariant() }
            })
            return
        }
        $endpoint = [string]$arguments[1]
        $methodIndex = [Array]::IndexOf($arguments, '--method')
        $method = if ($methodIndex -ge 0) { $arguments[$methodIndex + 1] } else { 'GET' }
        switch -Regex ($endpoint) {
            '/releases$' {
                if ($method -eq 'POST') {
                    $inputPath = $arguments[[Array]::IndexOf($arguments, '--input') + 1]
                    $b = Get-Content $inputPath -Raw | ConvertFrom-Json
                    $script:renBody = [string]$b.body
                    $script:effects.Add('draft')
                    @{ id = 99; draft = $true; tag_name = $b.tag_name; assets = @() } | ConvertTo-Json -Compress; return
                }
                ConvertTo-Json -InputObject @(@($origRel)) -Depth 12 -Compress; return
            }
            '/releases/latest$' { $origRel | ConvertTo-Json -Depth 12 -Compress; return }
            '/releases/assets/10$' { Get-Content (Join-Path $origDir 'release-provenance.json') -Raw; return }
            '/releases/99$' {
                if ($method -eq 'PATCH') { $script:renDraft = $false; $script:effects.Add('publish') }
                @{ id = 99; draft = $script:renDraft; prerelease = $false; tag_name = $renPlan.publicationTag; assets = $script:renRemoteAssets } | ConvertTo-Json -Depth 10 -Compress; return
            }
            '/git/refs$' { $script:effects.Add('tag'); '{"object":{}}'; return }
            '/git/ref/heads/main$' { @{ object = @{ sha = $revC } } | ConvertTo-Json -Compress; return }
            '/git/ref/tags/' { @{ object = @{ sha = $revA; type = 'commit' } } | ConvertTo-Json -Compress; return }
            '/actions/runs/420(/attempts/1)?$' {
                @{ id = 420; run_attempt = 1; event = 'push'; head_branch = 'main'; head_sha = $revA; status = 'completed'; conclusion = 'success'; path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' } } | ConvertTo-Json -Depth 8 -Compress; return
            }
            '/actions/runs/421$' {
                @{ id = 421; run_attempt = 1; event = 'push'; head_branch = 'main'; head_sha = $revC; status = 'completed'; conclusion = 'success'; path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' } } | ConvertTo-Json -Depth 8 -Compress; return
            }
            '/actions/runs/(420|421)(/attempts/1)?/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $ciJobs }) -Depth 8 -Compress; return }
            '/actions/runs/780/attempts/1$' {
                @{ id = 780; run_attempt = 1; event = 'workflow_run'; head_branch = 'main'; head_sha = $revC; status = 'completed'; conclusion = 'success'; path = '.github/workflows/release.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' } } | ConvertTo-Json -Depth 8 -Compress; return
            }
            '/actions/runs/780/attempts/1/jobs\?per_page=100$' { ConvertTo-Json -InputObject @(@{ jobs = $relJobs }) -Depth 8 -Compress; return }
            default { throw "Unexpected renewal publish API endpoint: $endpoint" }
        }
    }
    try {
        Publish-MetadataRenewal -Plan $renPlan -OriginalDirectory $origDir -RenewalDirectory $renDir `
            -ControllerCiRunId 421 -Key $key -KeyId 'original-app-key'
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish') 'Metadata renewal did not follow tag->draft->upload->publish.'
        Assert ($renBody.Contains('release.yml run 780 attempt 1') -and $renBody.Contains('CI run 420 attempt 1') -and !$renBody.Contains('Main validation')) `
            'Renewal release body must describe Actions-API qualification without Main validation.'
    } finally { Remove-Item Function:\gh }

    $oqSched = [ordered]@{
        source = 'github-actions-release'; authoritative = $true; productionQualified = $true
        triggerEvent = 'schedule'; ciWorkflowPath = '.github/workflows/ci.yml'
        ciRunId = 420; ciRunAttempt = 1; originalReleaseWorkflowPath = '.github/workflows/release.yml'
        originalReleaseRunId = 780; originalReleaseRunAttempt = 1; scaleVerified = $true
    }
    $prodSched = [ordered]@{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
        ciRunId = 420; ciRunAttempt = 1; verificationRunId = 780; verificationRunAttempt = 1
        triggerEvent = 'schedule'; scaleVerified = $true
    }
    Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqSched -Product $prodSched
    $checks++
    $oqSchedBad = [ordered]@{
        source = 'github-actions-release'; authoritative = $true; productionQualified = $true
        triggerEvent = 'schedule'; ciWorkflowPath = '.github/workflows/ci.yml'
        ciRunId = 420; ciRunAttempt = 1; originalReleaseWorkflowPath = '.github/workflows/release.yml'
        originalReleaseRunId = 780; originalReleaseRunAttempt = 1; scaleVerified = $false; hotfixReason = 'No'
    }
    Rejects { Assert-RenewalOriginalQualificationProvenance -OriginalQualification $oqSchedBad } 'schedule renewal provenance with scaleVerified=false'

    Write-Host "PASS: $checks single-schema metadata renewal checks."
} finally {
    if ($key) { $key.Dispose() }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
