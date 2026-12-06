[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Candidate,
    [Parameter(Mandatory)][AllowEmptyString()][string]$DiagnosticValidationRunId,
    [AllowEmptyString()][string]$DiagnosticValidationRunAttempt = '1',
    [string]$RepositoryRoot,
    [switch]$AllowLocalFixture
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (![string]::IsNullOrEmpty($env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8)) {
    throw 'Product release rehearsal must remain isolated from production signing secrets; ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 cannot be set.'
}
$scriptRepoRoot = Split-Path $PSScriptRoot -Parent
if ($RepositoryRoot) {
    if (!$AllowLocalFixture) { throw '-RepositoryRoot is only permitted for isolated local contract fixtures.' }
    $root = $RepositoryRoot
} else {
    $root = $scriptRepoRoot
}
$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_relPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'Release.ps1'))
if ($null -eq $_ol -or $_ol.Value['Release.ps1'] -cne $_relPath) { . $_relPath }
Push-Location $root
$fixture = Join-Path $root ('.test-workspaces\release-signing-' + [guid]::NewGuid().ToString('N'))
$key = $null
$signer = $null
$installer = $null
$result = Join-Path $root '.artifacts\release-verification'
$renewalDirectory = Join-Path $root '.artifacts\release-verification\renewal-fixture'
$productCheck = Join-Path $result 'product-check'
try {
    if ((Invoke-ReleaseGit $root @('rev-parse', 'HEAD')).Trim() -cne $Candidate -or
        @(Invoke-ReleaseGit $root @('status', '--porcelain')).Count -ne 0) { throw 'Candidate verification requires an exact clean checkout.' }
    $runId = [long]$env:GITHUB_RUN_ID
    $runAttempt = [int]$env:GITHUB_RUN_ATTEMPT
    if ($runId -le 0 -or $runAttempt -le 0) { throw 'Candidate rehearsal requires valid GITHUB_RUN_ID and GITHUB_RUN_ATTEMPT.' }

    New-Item $fixture, $result -ItemType Directory -Force | Out-Null
    $rehearsalQual = Assert-ReleaseRehearsalQualification -Candidate $Candidate `
        -DiagnosticValidationRunId $DiagnosticValidationRunId `
        -DiagnosticValidationRunAttempt $DiagnosticValidationRunAttempt `
        -WorkingDirectory (Join-Path $fixture 'diagnostic-validation') `
        -SourceDirectory $root

    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $version = (Get-ReleasePlan -Root $root -Candidate $Candidate).version
    $installer = Join-Path $root ".artifacts\installer\$version"

    $trustFile = Join-Path $fixture 'public-trust.json'
    @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
        keys = @(@{ keyId = 'ephemeral-candidate-verification'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) }) } |
        ConvertTo-Json -Depth 5 | Set-Content $trustFile
    $signer = Open-ReleaseSigningKey -TrustFile $trustFile -KeyId ephemeral-candidate-verification `
        -PrivateKeyBase64 ([Convert]::ToBase64String($key.ExportPkcs8PrivateKey()))
    & "$PSScriptRoot\Package-Windows.ps1" -Version $version -UpdateTrustFile $trustFile
    & "$scriptRepoRoot\tests\Update.Trust.Tests.ps1" -Assembly (Join-Path $installer 'publish\OrgExplorer.Desktop.dll') -Configuration $trustFile
    $release = Join-Path $installer 'releases'
    $manifest = New-SignedReleaseManifest -ReleaseDirectory $release -Version $version -Key $signer -KeyId ephemeral-candidate-verification -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
    $plan = Get-ReleasePlan -Root $root -Candidate $Candidate
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $release -CiRunId $runId -VerificationRunId $rehearsalQual.validationRunId
    Assert-ReleaseInventory -ReleaseDirectory $release -Version $version -Key $signer -KeyId ephemeral-candidate-verification
    Assert-OriginalPackageTrust -PackagePath (Join-Path $release "geevensingh.OrgExplorer-$version-full.nupkg") -TrustFile $trustFile
    $originalProvenance = Get-Content (Join-Path $release 'release-provenance.json') -Raw | ConvertFrom-Json
    $originalAssets = @(Get-ReleaseInventory $release | ForEach-Object {
        @{ name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
    })
    $originalRelease = @{ id = 1; tag_name = $plan.tag; assets = $originalAssets }
    $state = @{ product = $originalProvenance; productRelease = $originalRelease; publication = $originalProvenance; publicationRelease = $originalRelease }
    Assert-PublishedReleaseInventory $originalRelease $originalProvenance
    $authorization = Read-ReleaseAuthorization -Text (Get-Content $manifest -Raw) -TrustFile $trustFile -Product $originalProvenance
    $rehearsalOriginalQual = [ordered]@{
        source = 'diagnostic-rehearsal'
        relabeledAsMainValidation = $false
        authoritative = $false
        productionQualified = $false
        referenceEligible = $false
        recordType = $rehearsalQual.recordType
        authority = $rehearsalQual.authority
        workflowPath = $rehearsalQual.workflowPath
        validationRunId = $rehearsalQual.validationRunId
        validationRunAttempt = $rehearsalQual.validationRunAttempt
        cohortId = $rehearsalQual.cohortId
        qualificationPayloadSha256 = $rehearsalQual.qualificationPayloadSha256
    }
    $renewalPlan = Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $Candidate `
        -RunId $runId -Attempt $runAttempt -OriginalQualification $rehearsalOriginalQual -AllowDiagnosticRehearsal
    if (!$renewalPlan.publish -or $renewalPlan.version -cne $version) { throw 'Controlled due renewal did not retain the original app version.' }
    New-MetadataRenewalArtifacts -OriginalDirectory $release -Destination $renewalDirectory -Plan $renewalPlan -Key $signer `
        -KeyId ephemeral-candidate-verification -VerificationRunId $runId -ControllerCiRunId $runId -TrustFile $trustFile -AllowDiagnosticRehearsal
    # Confirm diagnostic-rehearsal renewal artifacts can never pass production renewal verification.
    $prodUpgradeRejected = $false
    try {
        Assert-RenewalArtifacts -OriginalDirectory $release -RenewalDirectory $renewalDirectory -Plan $renewalPlan -Key $signer -KeyId ephemeral-candidate-verification -TrustFile $trustFile
    } catch {
        if ($_.Exception.Message -cne 'Diagnostic rehearsal qualification cannot authorize production metadata renewal.') {
            throw
        }
        $prodUpgradeRejected = $true
    }
    if (!$prodUpgradeRejected) { throw 'Diagnostic rehearsal renewal artifacts must never be accepted as production renewal.' }
    $renewed = Join-Path $renewalDirectory 'org-explorer-update.win-x64.json'
    $renewedAuthorization = Read-ReleaseAuthorization -Text (Get-Content $renewed -Raw) -TrustFile $trustFile -Product $originalProvenance
    if ((Get-MetadataRenewalPlan -State $state -Authorization $renewedAuthorization -ControllerRevision $Candidate -RunId $runId -Attempt $runAttempt -OriginalQualification $rehearsalOriginalQual -AllowDiagnosticRehearsal).publish) {
        throw 'Fresh renewed metadata was not an idempotent evaluation no-op.'
    }
    Copy-Item $renewed (Join-Path $result 'ephemeral-renewal-manifest.json')
    Copy-Item $manifest (Join-Path $result 'ephemeral-signed-manifest.json')
    Copy-Item (Join-Path $release 'package-metadata.json') (Join-Path $result 'package-metadata.json')
    dotnet publish src\OrgExplorer.Desktop -c Release -o $productCheck
    if ($LASTEXITCODE -ne 0) { throw 'Production-isolation publish failed.' }
    & "$scriptRepoRoot\tests\Update.Trust.Tests.ps1" -Assembly (Join-Path $productCheck 'OrgExplorer.Desktop.dll') `
        -Configuration "$root\src\OrgExplorer.Desktop\update-trust.json"
    if ((Invoke-ReleaseGit $root @('rev-parse', 'HEAD')).Trim() -cne $Candidate -or
        @(Invoke-ReleaseGit $root @('status', '--porcelain')).Count -ne 0) { throw 'Candidate changed during release verification.' }
} finally {
    if ($signer) { $signer.Dispose() }
    if ($key) { $key.Dispose() }
    if ($fixture -and (Test-Path -LiteralPath $fixture)) { Remove-Item -LiteralPath $fixture -Recurse -Force }
    if ($installer -and (Test-Path -LiteralPath $installer)) { Remove-Item -LiteralPath $installer -Recurse -Force }
    if ($renewalDirectory -and (Test-Path -LiteralPath $renewalDirectory)) { Remove-Item -LiteralPath $renewalDirectory -Recurse -Force }
    if ($productCheck -and (Test-Path -LiteralPath $productCheck)) { Remove-Item -LiteralPath $productCheck -Recurse -Force }
    Pop-Location
}
if ((Test-Path -LiteralPath $fixture) -or ($installer -and (Test-Path -LiteralPath $installer)) -or
    (Test-Path -LiteralPath $renewalDirectory) -or (Test-Path -LiteralPath $productCheck)) {
    throw 'Rehearsal ephemeral cleanup verification failed: temporary fixture or build outputs remain on disk.'
}
[ordered]@{
    outcome = 'success'
    revision = $Candidate
    rehearsalRunId = $runId
    rehearsalRunAttempt = $runAttempt
    verificationRunId = $rehearsalQual.validationRunId
    verificationRunAttempt = $rehearsalQual.validationRunAttempt
    diagnosticValidationAuthority = $rehearsalQual.authority
    diagnosticValidationRecordType = $rehearsalQual.recordType
    diagnosticCohortId = $rehearsalQual.cohortId
    diagnosticQualificationPayloadSha256 = $rehearsalQual.qualificationPayloadSha256
    authoritative = $false
    productionQualified = $false
    referenceEligible = $false
    productionPublication = $false
    ephemeralSigningOnly = $true
    productionTrustIsolation = $true
    installationExecuted = $false
    scaleExecutedInRehearsal = $false
    metadataRenewalVerified = $true
    originalAppVersion = $version
    renewalAppVersion = $version
    cleanupVerified = $true
} | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $result 'result.json') -Encoding utf8NoBOM
Write-Host 'PASS: matching diagnostic Main validation proof, genuine original-package metadata renewal, ephemeral signing, production-trust isolation and verified cleanup. Zero scale executed in rehearsal; no publication or installation.'
