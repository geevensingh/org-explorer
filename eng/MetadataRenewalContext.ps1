$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

function Read-PublishedAuthorization($Release, [string]$TrustFile, $Product) {
    $assets = @($Release.assets | Where-Object name -CEQ 'org-explorer-update.win-x64.json')
    if ($assets.Count -ne 1) { throw 'Published release has no unique signed manifest.' }
    $text = & gh api "repos/$ReleaseRepository/releases/assets/$($assets[0].id)" -H 'Accept: application/octet-stream'
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read the original/current signed metadata; no renewal is authorized.' }
    return Read-ReleaseAuthorization -Text ($text -join "`n") -TrustFile $TrustFile -Product $Product -AllowExpired
}

function Get-MetadataRenewalContext(
    [string]$Root,
    [string]$ControllerRevision,
    [long]$RunId,
    [int]$Attempt,
    [Collections.IDictionary]$History = $null,
    [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
    [switch]$AllowLocalFixture,
    [scriptblock]$ReadApi
) {
    $state = Get-ReleasePublicationState
    if ($null -eq $state) {
        return @{ state = $null; originalQualification = $null; plan = (Get-MetadataRenewalPlan -State $null -Authorization $null -ControllerRevision $ControllerRevision -RunId $RunId -Attempt $Attempt) }
    }
    $null = Invoke-ReleaseGit $Root @('merge-base', '--is-ancestor', $state.product.sourceSha, $ControllerRevision)
    Assert-PublishedReleaseInventory $state.productRelease $state.product
    Assert-PublishedReleaseInventory $state.publicationRelease $state.publication
    if ($state.publicationRelease.id -ne $state.productRelease.id) {
        Assert-UnchangedPublishedBootstrapAssets $state.product $state.publication
    }
    if ((Invoke-ReleaseApi "repos/$ReleaseRepository/releases/latest").id -ne $state.publicationRelease.id) { throw 'GitHub latest differs from the recognized publication history; owner reconciliation is required.' }
    $directory = Join-Path $Root '.artifacts\metadata-renewal'
    New-Item $directory -ItemType Directory -Force | Out-Null
    $trustFile = Join-Path $directory 'original-public-trust.json'
    (Invoke-ReleaseGit $Root @('show', "$($state.product.sourceSha):src/OrgExplorer.Desktop/update-trust.json", '--')) -join "`n" |
        Set-Content $trustFile -Encoding utf8NoBOM
    $null = Read-PublishedAuthorization -Release $state.productRelease -TrustFile $trustFile -Product $state.product
    $authorization = Read-PublishedAuthorization -Release $state.publicationRelease -TrustFile $trustFile -Product $state.product

    $qualArgs = @{
        Product = $state.product
        SourceDirectory = $Root
        HistoryRemote = $HistoryRemote
        AllowLocalFixture = [bool]$AllowLocalFixture
    }
    if ($null -ne $History) { $qualArgs.History = $History }
    if ($ReadApi) { $qualArgs.ReadApi = $ReadApi }
    $originalQualification = Assert-RenewalOriginalQualification @qualArgs

    $plan = Get-MetadataRenewalPlan -State $state -Authorization $authorization -ControllerRevision $ControllerRevision -RunId $RunId -Attempt $Attempt -OriginalQualification $originalQualification
    if (!$plan.publish) {
        return @{
            state = $state; trustFile = $trustFile; controllerCiRunId = $null
            originalQualification = $originalQualification
            plan = $plan
        }
    }

    $runs = Invoke-ReleaseApi "repos/$ReleaseRepository/actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=$ControllerRevision&status=success&per_page=100"
    $matches = @($runs.workflow_runs | Where-Object { $_.head_sha -ceq $ControllerRevision -and $_.conclusion -ceq 'success' })
    if ($matches.Count -eq 0) { throw 'Renewal controller main has no successful trusted push CI. Wait for successful main CI; do not bypass it.' }
    $controllerCiRunId = [long]$matches[0].id
    Assert-TrustedMainCi -Candidate $ControllerRevision -CiRunId $controllerCiRunId
    return @{
        state = $state; trustFile = $trustFile; controllerCiRunId = $controllerCiRunId
        originalQualification = $originalQualification
        plan = $plan
    }
}

function Receive-OriginalRelease($State, [string]$Directory, [string]$TrustFile) {
    if (Test-Path $Directory) { throw 'Original release inspection requires a fresh directory, never a prior download/cache.' }
    & gh release download $State.product.tag --repo $ReleaseRepository --dir $Directory
    if ($LASTEXITCODE -ne 0) { throw 'Original immutable release download failed; no replacement feed/package is permitted.' }
    Assert-PublishedReleaseInventory $State.productRelease $State.product
    $actual = @(Get-ReleaseInventory $Directory)
    if ($actual.Count -ne @($State.productRelease.assets).Count) { throw 'Original download is incomplete or contains extra files.' }
    foreach ($asset in $State.productRelease.assets) {
        $item = @($actual | Where-Object { $_.fileName -ceq $asset.name })
        if ($item.Count -ne 1 -or $item[0].size -ne $asset.size -or "sha256:$($item[0].sha256)" -cne $asset.digest) { throw 'Original downloaded asset differs from immutable publication provenance/digest.' }
    }
    $envelope = Get-Content (Join-Path $Directory 'org-explorer-update.win-x64.json') -Raw
    $null = Read-ReleaseAuthorization -Text $envelope -TrustFile $TrustFile -Product $State.product -AllowExpired
    Assert-OriginalPackageTrust -PackagePath (Join-Path $Directory "geevensingh.OrgExplorer-$($State.product.version)-full.nupkg") -TrustFile $TrustFile
    & "$PSScriptRoot\..\tests\Installer.Artifacts.Tests.ps1" -ReleaseDirectory $Directory -Version $State.product.version
}
