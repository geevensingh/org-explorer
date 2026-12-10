$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

function Assert-ReleaseJsonFields($Element, [string[]]$Names) {
    $actual = @($Element.EnumerateObject().Name)
    if ($actual.Count -ne $Names.Count -or (Compare-Object $Names $actual -CaseSensitive)) { throw 'Signed metadata contains missing, extra or duplicate fields.' }
}

function Read-ReleaseAuthorization([string]$Text, [string]$TrustFile, $Product, [switch]$AllowExpired) {
    if ([Text.Encoding]::UTF8.GetByteCount($Text) -gt 65536) { throw 'Metadata exceeds protocol 1 limits.' }
    $options = [Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 16
    $envelopeDocument = [Text.Json.JsonDocument]::Parse($Text, $options)
    $payloadDocument = $null
    $key = $null
    try {
        Assert-ReleaseJsonFields $envelopeDocument.RootElement @('keyId', 'algorithm', 'payload', 'signature')
        foreach ($field in @('keyId', 'algorithm', 'payload', 'signature')) {
            if ($envelopeDocument.RootElement.GetProperty($field).ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Envelope fields must be JSON strings.' }
        }
        $envelope = $Text | ConvertFrom-Json
        if ($envelope.algorithm -cne 'ES256') { throw 'Unsupported metadata algorithm.' }
        $bytes = [Convert]::FromBase64String($envelope.payload)
        $signature = [Convert]::FromBase64String($envelope.signature)
        if ($bytes.Length -gt 65536 -or $signature.Length -ne 64) { throw 'Invalid signed metadata size/signature representation.' }
        $key = Open-ReleasePublicKey -TrustFile $TrustFile -KeyId $envelope.keyId
        if (!$key.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
                [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) { throw 'Original metadata authentication failed.' }
        $payloadDocument = [Text.Json.JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($bytes), $options)
        $json = $payloadDocument.RootElement
        Assert-ReleaseJsonFields $json @('protocolVersion', 'appId', 'version', 'platform', 'channel', 'releaseTag', 'issuedAt', 'expiresAt', 'assets')
        foreach ($field in @('appId', 'version', 'platform', 'channel', 'releaseTag', 'issuedAt', 'expiresAt')) {
            if ($json.GetProperty($field).ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Signed app identity/timestamps must be JSON strings.' }
        }
        if ($json.GetProperty('assets').ValueKind -ne [Text.Json.JsonValueKind]::Array -or $json.GetProperty('assets').GetArrayLength() -ne 1) { throw 'Signed assets must be a one-element JSON array.' }
        $payload = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
        $package = @($Product.artifacts | Where-Object { $_.fileName -ceq "geevensingh.OrgExplorer-$($Product.version)-full.nupkg" })
        if ($package.Count -ne 1 -or $package[0].size -le 0 -or $package[0].size -gt 2147483648 -or $package[0].sha256 -cnotmatch '^[0-9a-f]{64}\z') { throw 'Original package provenance is invalid.' }
        Assert-ReleaseVersion $Product.version
        if (@($payload.assets).Count -ne 1) { throw 'Original authorization must select exactly one full package.' }
        $asset = $json.GetProperty('assets')[0]
        Assert-ReleaseJsonFields $asset @('kind', 'fileName', 'size', 'sha256', 'url')
        foreach ($field in @('kind', 'fileName', 'sha256', 'url')) {
            if ($asset.GetProperty($field).ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Signed package identity must use JSON strings.' }
        }
        $issued = $json.GetProperty('issuedAt').GetString()
        $expires = $json.GetProperty('expiresAt').GetString()
        if ($json.GetProperty('protocolVersion').ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            $asset.GetProperty('size').ValueKind -ne [Text.Json.JsonValueKind]::Number -or
            $json.GetProperty('protocolVersion').GetInt32() -ne 1 -or $asset.GetProperty('size').GetInt64() -ne $package[0].size -or
            $payload.appId -cne 'geevensingh.OrgExplorer' -or
            $payload.version -cne $Product.version -or $payload.releaseTag -cne $Product.tag -or
            $payload.platform -cne 'win-x64' -or $payload.channel -cne 'win' -or $payload.assets[0].kind -cne 'full' -or
            $payload.assets[0].fileName -cne $package[0].fileName -or $payload.assets[0].size -ne $package[0].size -or
            $payload.assets[0].sha256 -ine $package[0].sha256 -or
            $payload.assets[0].url -cne "https://github.com/geevensingh/org-explorer/releases/download/$($Product.tag)/$($package[0].fileName)" -or
            $issued -cnotmatch '(Z|[+-][0-9]{2}:[0-9]{2})\z' -or $expires -cnotmatch '(Z|[+-][0-9]{2}:[0-9]{2})\z' -or
            [DateTimeOffset]$issued -gt [DateTimeOffset]::UtcNow.AddMinutes(5) -or [DateTimeOffset]$expires -le [DateTimeOffset]$issued -or
            ([DateTimeOffset]$expires - [DateTimeOffset]$issued).TotalDays -gt 31 -or
            (!$AllowExpired -and [DateTimeOffset]$expires -le [DateTimeOffset]::UtcNow)) { throw 'Authorization does not bind the exact original stable app/package/protocol and bounded validity.' }
        $payload.issuedAt = $issued
        $payload.expiresAt = $expires
        return $payload
    } finally {
        if ($key) { $key.Dispose() }
        if ($payloadDocument) { $payloadDocument.Dispose() }
        $envelopeDocument.Dispose()
    }
}

function Assert-RenewalOriginalQualificationProvenance {
    param(
        [Parameter(Mandatory)]$OriginalQualification,
        $Product = $null,
        [switch]$AllowDiagnosticRehearsal
    )
    if ($null -eq $OriginalQualification -or !(Test-ReleaseProperty $OriginalQualification 'source')) {
        throw 'Metadata renewal requires authenticated originalQualification provenance.'
    }
    $oq = $OriginalQualification
    $source = [string]$oq.source
    if (!(Test-ReleaseProperty $oq 'relabeledAsMainValidation') -or
        $oq.relabeledAsMainValidation -isnot [bool] -or $oq.relabeledAsMainValidation) {
        throw 'Metadata renewal originalQualification must explicitly record relabeledAsMainValidation = false.'
    }

    if ($source -ceq 'diagnostic-rehearsal') {
        if (!$AllowDiagnosticRehearsal) {
            throw 'Diagnostic rehearsal qualification cannot authorize production metadata renewal.'
        }
        if (!(Test-ReleaseProperty $oq 'authoritative') -or $oq.authoritative -isnot [bool] -or $oq.authoritative -or
            !(Test-ReleaseProperty $oq 'productionQualified') -or $oq.productionQualified -isnot [bool] -or $oq.productionQualified -or
            !(Test-ReleaseProperty $oq 'referenceEligible') -or $oq.referenceEligible -isnot [bool] -or $oq.referenceEligible -or
            !(Test-ReleaseProperty $oq 'recordType') -or $oq.recordType -cne 'diagnostic-validation' -or
            !(Test-ReleaseProperty $oq 'authority') -or $oq.authority -cnotin @('diagnostic-nightly', 'diagnostic-manual') -or
            !(Test-ReleaseProperty $oq 'workflowPath') -or $oq.workflowPath -cnotin @('.github/workflows/main-validation.yml', '.github/workflows/ci.yml') -or
            !(Test-ReleaseProperty $oq 'validationRunId') -or [long]$oq.validationRunId -le 0 -or
            !(Test-ReleaseProperty $oq 'validationRunAttempt') -or [int]$oq.validationRunAttempt -lt 1 -or
            !(Test-ReleaseProperty $oq 'cohortId') -or [string]::IsNullOrWhiteSpace([string]$oq.cohortId) -or
            !(Test-ReleaseProperty $oq 'qualificationPayloadSha256') -or $oq.qualificationPayloadSha256 -cnotmatch '^[0-9a-f]{64}\z') {
            throw 'Diagnostic rehearsal originalQualification provenance is invalid or claims unauthorized production authority.'
        }
        return
    }

    if (!(Test-ReleaseProperty $oq 'authoritative') -or $oq.authoritative -isnot [bool] -or !$oq.authoritative -or
        !(Test-ReleaseProperty $oq 'productionQualified') -or $oq.productionQualified -isnot [bool] -or !$oq.productionQualified -or
        !(Test-ReleaseProperty $oq 'durableHistoryUsed') -or $oq.durableHistoryUsed -isnot [bool]) {
        throw 'Production metadata renewal requires authoritative originalQualification provenance.'
    }

    if ($source -ceq 'main-validation') {
        if (!$oq.durableHistoryUsed) {
            throw 'Post-cutover main-validation originalQualification provenance in renewal is incomplete or tampered.'
        }
        Assert-ReleaseMainQualificationProvenanceFields -Record $oq `
            -ErrorMessage 'Post-cutover main-validation originalQualification provenance in renewal is incomplete or tampered.'
        if ($null -ne $Product) {
            if (!(Test-ReleaseProperty $Product 'upstreamQualification')) {
                throw 'Pre-cutover historical release cannot be relabelled as a Main validation qualification.'
            }
            $uq = $Product.upstreamQualification
            if ([long]$oq.validationRunId -ne [long]$uq.validationRunId -or
                [int]$oq.validationRunAttempt -ne [int]$uq.validationRunAttempt -or
                [long]$oq.ciRunId -ne [long]$uq.ciRunId -or
                [long]$oq.ciRunId -ne [long]$Product.ciRunId -or
                [int]$oq.ciRunAttempt -ne [int]$uq.ciRunAttempt -or
                [long]$oq.higherTierGraphJobId -ne [long]$uq.higherTierGraphJobId -or
                $oq.cohortId -cne $uq.cohortId -or
                $oq.cohortRecordPath -cne $uq.cohortRecordPath -or
                $oq.cohortRecordCommit -cne $uq.cohortRecordCommit -or
                $oq.cohortRecordSha256 -cne $uq.cohortRecordSha256 -or
                $oq.qualificationPath -cne $uq.qualificationPath -or
                $oq.qualificationCommit -cne $uq.qualificationCommit -or
                $oq.qualificationPayloadSha256 -cne $uq.qualificationPayloadSha256) {
                throw 'Renewal originalQualification disagrees with the original product upstreamQualification.'
            }
        }
        return
    }

    if ($source -ceq 'manual-ci-dispatch') {
        $actualManualProps = if ($oq -is [Collections.IDictionary]) { @($oq.Keys) }
            else { @($oq.PSObject.Properties.Name) }
        $expectedManualProps = @(
            'source', 'relabeledAsMainValidation', 'authoritative', 'productionQualified',
            'durableHistoryUsed', 'authority', 'ciWorkflowPath', 'ciRunId', 'ciRunAttempt',
            'originalReleaseWorkflowPath', 'originalReleaseRunId', 'originalReleaseRunAttempt',
            'mainValidationRun'
        )
        if ($actualManualProps.Count -ne $expectedManualProps.Count -or
            (Compare-Object @($expectedManualProps | Sort-Object) @($actualManualProps | Sort-Object) -CaseSensitive) -or
            $oq.durableHistoryUsed -or
            $oq.authority -cne 'owner-manual-ci-dispatch' -or
            $oq.ciWorkflowPath -cne '.github/workflows/ci.yml' -or
            ($oq.ciRunId -isnot [int] -and $oq.ciRunId -isnot [long]) -or [long]$oq.ciRunId -le 0 -or
            ($oq.ciRunAttempt -isnot [int] -and $oq.ciRunAttempt -isnot [long]) -or [int]$oq.ciRunAttempt -lt 1 -or
            $oq.originalReleaseWorkflowPath -cne '.github/workflows/release.yml' -or
            ($oq.originalReleaseRunId -isnot [int] -and $oq.originalReleaseRunId -isnot [long]) -or [long]$oq.originalReleaseRunId -le 0 -or
            ($oq.originalReleaseRunAttempt -isnot [int] -and $oq.originalReleaseRunAttempt -isnot [long]) -or [int]$oq.originalReleaseRunAttempt -lt 1 -or
            [long]$oq.originalReleaseRunId -eq [long]$oq.ciRunId -or
            $oq.mainValidationRun -isnot [bool] -or $oq.mainValidationRun) {
            throw 'Manual-CI dispatch originalQualification provenance in renewal is incomplete or tampered.'
        }
        if ($null -ne $Product) {
            if ((Test-ReleaseProperty $Product 'upstreamQualification') -or !(Test-ReleaseProperty $Product 'manualCiDispatch')) {
                throw 'Renewal manual-ci-dispatch originalQualification requires a product release carrying manualCiDispatch provenance.'
            }
            $mc = $Product.manualCiDispatch
            if ([long]$oq.ciRunId -ne [long]$mc.ciRunId -or
                [long]$oq.ciRunId -ne [long]$Product.ciRunId -or
                [int]$oq.ciRunAttempt -ne [int]$mc.ciRunAttempt -or
                [long]$oq.originalReleaseRunId -ne [long]$mc.releaseRunId -or
                [long]$oq.originalReleaseRunId -ne [long]$Product.verificationRunId -or
                [int]$oq.originalReleaseRunAttempt -ne [int]$mc.releaseRunAttempt) {
                throw 'Renewal manual-ci-dispatch originalQualification disagrees with the original product release provenance.'
            }
        }
        return
    }

    if ($source -ceq 'historical-pre-cutover-release') {
        if ($oq.durableHistoryUsed -or
            !(Test-ReleaseProperty $oq 'ciRunId') -or [long]$oq.ciRunId -le 0 -or
            !(Test-ReleaseProperty $oq 'originalVerificationRunId') -or [long]$oq.originalVerificationRunId -le 0 -or
            [long]$oq.originalVerificationRunId -eq [long]$oq.ciRunId -or
            !(Test-ReleaseProperty $oq 'originalVerificationWorkflowPath') -or $oq.originalVerificationWorkflowPath -cne '.github/workflows/release.yml' -or
            !(Test-ReleaseProperty $oq 'originalVerificationLayout') -or $oq.originalVerificationLayout -cnotin @('isolated-workers', 'legacy-single-worker')) {
            throw 'Historical pre-cutover originalQualification provenance in renewal is incomplete or tampered.'
        }
        if ($null -ne $Product) {
            if ((Test-ReleaseProperty $Product 'upstreamQualification') -or (Test-ReleaseProperty $Product 'manualCiDispatch')) {
                throw 'Post-cutover or manual-CI release cannot downgrade to historical-pre-cutover-release renewal provenance.'
            }
            if ([long]$oq.ciRunId -ne [long]$Product.ciRunId -or
                [long]$oq.originalVerificationRunId -ne [long]$Product.verificationRunId) {
                throw 'Historical renewal originalQualification disagrees with the original product release provenance.'
            }
        }
        return
    }

    throw "Unsupported metadata renewal originalQualification source: '$source'."
}

function Get-MetadataRenewalPlan(
    $State, $Authorization, [string]$ControllerRevision, [long]$RunId, [int]$Attempt,
    [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow,
    $OriginalQualification = $null,
    [switch]$AllowDiagnosticRehearsal
) {
    if ($ControllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or $RunId -le 0 -or $Attempt -le 0) { throw 'Renewal requires an exact controller revision and execution identity.' }
    if ($null -eq $State) { return @{ publish = $false; reason = 'No published product; metadata renewal cannot create an app release.' } }
    if ($null -ne $OriginalQualification) {
        Assert-RenewalOriginalQualificationProvenance -OriginalQualification $OriginalQualification -Product $State.product -AllowDiagnosticRehearsal:$AllowDiagnosticRehearsal
    }
    if ([DateTimeOffset]$Authorization.expiresAt -gt $Now.AddDays(7)) {
        return @{ publish = $false; reason = 'Authenticated metadata has more than seven days remaining.' }
    }
    $original = @($State.productRelease.assets | Where-Object name -CEQ 'release-provenance.json')
    $manifest = @($State.publicationRelease.assets | Where-Object name -CEQ 'org-explorer-update.win-x64.json')
    if ($original.Count -ne 1 -or $manifest.Count -ne 1 -or
        $original[0].digest -cnotmatch '^sha256:[0-9a-f]{64}\z' -or $manifest[0].digest -cnotmatch '^sha256:[0-9a-f]{64}\z') {
        throw 'Renewal requires immutable GitHub SHA256 provenance and manifest digests.'
    }
    $plan = [ordered]@{
        publish = $true; kind = 'metadata-renewal'; reason = 'Authenticated metadata expires within seven days.'
        version = $State.product.version; tag = $State.product.tag; sourceSha = $State.product.sourceSha
        ciRunId = $State.product.ciRunId; verificationRunId = $RunId; publicationTag = "metadata-$($State.product.tag)-$RunId-$Attempt"
        controllerSha = $ControllerRevision; originalReleaseId = $State.productRelease.id
        originalProvenanceSha256 = $original[0].digest.Substring(7)
        previousPublicationTag = $State.publicationRelease.tag_name; previousPublicationId = $State.publicationRelease.id
        previousManifestDigest = $manifest[0].digest
    }
    if ($null -ne $OriginalQualification) {
        $plan.originalQualification = $OriginalQualification
    }
    return $plan
}

function Assert-PublishedReleaseInventory($Release, $Provenance) {
    $expected = @('geevensingh.OrgExplorer-win-Setup.exe', "geevensingh.OrgExplorer-$($Provenance.version)-full.nupkg",
        'geevensingh.OrgExplorer-win-Portable.zip', 'releases.win.json', 'assets.win.json', 'RELEASES',
        'package-metadata.json', 'org-explorer-update.win-x64.json', 'release-provenance.json')
    if (@($Release.assets).Count -ne 9 -or @($Provenance.artifacts).Count -ne 8 -or
        (Compare-Object @($expected | Sort-Object) @($Release.assets.name | Sort-Object) -CaseSensitive) -or
        (Compare-Object @($expected | Where-Object { $_ -cne 'release-provenance.json' } | Sort-Object) @($Provenance.artifacts.fileName | Sort-Object) -CaseSensitive)) {
        throw 'Published original/bootstrap inventory is incomplete or ambiguous.'
    }
    foreach ($asset in $Release.assets) {
        if ($asset.size -le 0 -or $asset.digest -cnotmatch '^sha256:[0-9a-f]{64}\z') { throw 'Published bootstrap assets need positive lengths and GitHub SHA256 digests.' }
        if ($asset.name -ceq 'release-provenance.json') { continue }
        $item = @($Provenance.artifacts | Where-Object { $_.fileName -ceq $asset.name })
        if ($item.Count -ne 1 -or $item[0].size -ne $asset.size -or "sha256:$($item[0].sha256)" -cne $asset.digest) {
            throw 'Published bootstrap bytes differ from original provenance.'
        }
    }
}

function Assert-UnchangedPublishedBootstrapAssets($ProductProvenance, $PublicationProvenance) {
    foreach ($item in $ProductProvenance.artifacts) {
        if ($item.fileName -ceq 'org-explorer-update.win-x64.json') { continue }
        $matched = @($PublicationProvenance.artifacts | Where-Object { $_.fileName -ceq $item.fileName })
        if ($matched.Count -ne 1 -or $matched[0].size -ne $item.size -or $matched[0].sha256 -ine $item.sha256) {
            throw "Published renewal bootstrap asset '$($item.fileName)' differs from original product provenance; changed binaries cannot qualify for metadata-only renewal and require new authoritative main-push qualification."
        }
    }
}

function Assert-OriginalPackageTrust([string]$PackagePath, [string]$TrustFile) {
    Assert-ReleaseTrustJson $TrustFile
    $archive = [IO.Compression.ZipFile]::OpenRead($PackagePath)
    $memory = [IO.MemoryStream]::new()
    try {
        $entries = @($archive.Entries | Where-Object { $_.FullName -cmatch '^lib/[^/]+/OrgExplorer\.Desktop\.dll\z' })
        if ($entries.Count -ne 1) { throw 'Original full package has no unique product assembly.' }
        $input = $entries[0].Open()
        try { $input.CopyTo($memory) } finally { $input.Dispose() }
        $assembly = [Reflection.Assembly]::Load($memory.ToArray())
        if ($assembly.GetType('OrgExplorer.Desktop.ControlledUpdateEffectsMarker')) { throw 'Controlled update effects cannot authorize production renewal.' }
        $resource = $assembly.GetManifestResourceStream('OrgExplorer.UpdateTrust.json')
        if (!$resource) { throw 'Original product has no embedded public trust.' }
        $reader = [IO.StreamReader]::new($resource)
        try { $embedded = [Text.Json.Nodes.JsonNode]::Parse($reader.ReadToEnd()) } finally { $reader.Dispose() }
        $source = [Text.Json.Nodes.JsonNode]::Parse([string](Get-Content $TrustFile -Raw))
        # Git blob versus historic Windows checkout line endings need not be byte-identical.
        if (![Text.Json.Nodes.JsonNode]::DeepEquals($embedded, $source)) { throw 'Original package embedded trust differs from its exact source public trust.' }
    } finally { $memory.Dispose(); $archive.Dispose() }
}

function New-MetadataRenewalArtifacts(
    [string]$OriginalDirectory, [string]$Destination, $Plan, [Security.Cryptography.ECDsa]$Key, [string]$KeyId,
    [long]$VerificationRunId, [long]$ControllerCiRunId,
    [string]$TrustFile = '',
    [switch]$AllowDiagnosticRehearsal
) {
    if (!$Plan.publish -or $VerificationRunId -ne $Plan.verificationRunId -or $ControllerCiRunId -le 0 -or (Test-Path $Destination)) { throw 'Renewal needs a fresh output and verified execution identities.' }
    if (!(Test-ReleaseProperty $Plan 'originalQualification') -or $null -eq $Plan.originalQualification) {
        throw 'Metadata renewal requires authenticated originalQualification provenance on the renewal plan.'
    }
    $original = Get-Content (Join-Path $OriginalDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
    if ((Get-FileHash (Join-Path $OriginalDirectory 'release-provenance.json')).Hash.ToLowerInvariant() -cne $Plan.originalProvenanceSha256) { throw 'Original provenance bytes changed.' }
    Assert-ReleaseVersionDecisionProvenance $original
    Assert-RenewalOriginalQualificationProvenance -OriginalQualification $Plan.originalQualification -Product $original -AllowDiagnosticRehearsal:$AllowDiagnosticRehearsal
    New-Item $Destination -ItemType Directory | Out-Null
    foreach ($item in $original.artifacts) {
        if ($item.fileName -ceq 'org-explorer-update.win-x64.json') { continue }
        if ($item.fileName -cnotin @('geevensingh.OrgExplorer-win-Setup.exe', "geevensingh.OrgExplorer-$($Plan.version)-full.nupkg",
            'geevensingh.OrgExplorer-win-Portable.zip', 'releases.win.json', 'assets.win.json', 'RELEASES', 'package-metadata.json')) { throw 'Unexpected original bootstrap artifact.' }
        $sourcePath = Join-Path $OriginalDirectory $item.fileName
        $sourceFile = Get-Item -LiteralPath $sourcePath
        if ($sourceFile.Length -ne $item.size -or (Get-FileHash -LiteralPath $sourceFile.FullName -Algorithm SHA256).Hash -ine $item.sha256) {
            throw "Original product asset '$($item.fileName)' differs from immutable published provenance; changed binaries cannot qualify for metadata-only renewal and require new authoritative main-push qualification."
        }
        Copy-Item -LiteralPath $sourcePath -Destination (Join-Path $Destination $item.fileName)
    }
    $null = New-SignedReleaseManifest -ReleaseDirectory $Destination -Version $Plan.version -Key $Key -KeyId $KeyId
    [ordered]@{
        schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = $Plan.sourceSha; version = $Plan.version; tag = $Plan.tag
        publicationTag = $Plan.publicationTag; originalReleaseId = $Plan.originalReleaseId; originalProvenanceSha256 = $Plan.originalProvenanceSha256
        previousPublicationTag = $Plan.previousPublicationTag; controllerSha = $Plan.controllerSha; controllerCiRunId = $ControllerCiRunId
        ciRunId = $Plan.ciRunId; verificationRunId = $VerificationRunId; originalQualification = $Plan.originalQualification
        createdAt = [DateTimeOffset]::UtcNow.ToString('O')
        artifacts = @(Get-ReleaseInventory $Destination)
    } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $Destination 'release-provenance.json') -Encoding utf8NoBOM
    Assert-RenewalArtifacts -OriginalDirectory $OriginalDirectory -RenewalDirectory $Destination -Plan $Plan -Key $Key -KeyId $KeyId `
        -TrustFile $TrustFile -AllowDiagnosticRehearsal:$AllowDiagnosticRehearsal
}

function Assert-RenewalArtifacts(
    [string]$OriginalDirectory, [string]$RenewalDirectory, $Plan, [Security.Cryptography.ECDsa]$Key, [string]$KeyId,
    [string]$TrustFile = '',
    [switch]$AllowDiagnosticRehearsal
) {
    $originalPath = Join-Path $OriginalDirectory 'release-provenance.json'
    if ((Get-FileHash $originalPath).Hash.ToLowerInvariant() -cne $Plan.originalProvenanceSha256) { throw 'Original product provenance changed during renewal.' }
    $original = Get-Content $originalPath -Raw | ConvertFrom-Json
    if ($original.sourceSha -cne $Plan.sourceSha -or $original.tag -cne $Plan.tag -or
        $original.version -cne $Plan.version -or $original.ciRunId -ne $Plan.ciRunId) { throw 'Renewal cannot change original product identity/provenance.' }
    Assert-ReleaseVersionDecisionProvenance $original
    foreach ($item in $original.artifacts) {
        if ($item.fileName -ceq 'org-explorer-update.win-x64.json') { continue }
        $origFile = Get-Item -LiteralPath (Join-Path $OriginalDirectory $item.fileName)
        if ($origFile.Length -ne $item.size -or (Get-FileHash $origFile.FullName).Hash -ine $item.sha256) {
            throw "Original product asset '$($item.fileName)' changed; changed binaries cannot qualify for metadata-only renewal and require new authoritative main-push qualification."
        }
        $copy = Get-Item -LiteralPath (Join-Path $RenewalDirectory $item.fileName)
        if ($copy.Length -ne $item.size -or (Get-FileHash $copy.FullName).Hash -ine $item.sha256) {
            throw "Renewal bootstrap asset '$($item.fileName)' must be byte-identical to the original product publication; changed binaries cannot qualify for metadata-only renewal and require new authoritative main-push qualification."
        }
    }
    if ($TrustFile) {
        Assert-OriginalPackageTrust -PackagePath (Join-Path $RenewalDirectory "geevensingh.OrgExplorer-$($Plan.version)-full.nupkg") -TrustFile $TrustFile
    }
    Assert-ReleaseInventory -ReleaseDirectory $RenewalDirectory -Version $Plan.version -Key $Key -KeyId $KeyId
    $renewal = Get-Content (Join-Path $RenewalDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
    if (($renewal.PSObject.Properties.Name -ccontains 'upstreamQualification') -or
        ($renewal.PSObject.Properties.Name -ccontains 'manualCiDispatch')) {
        throw 'Metadata renewal provenance must record preserved originalQualification, never a new product upstreamQualification or manualCiDispatch.'
    }
    if ($renewal.kind -cne 'metadata-renewal' -or $renewal.publicationTag -cne $Plan.publicationTag -or
        $renewal.version -cne $Plan.version -or $renewal.tag -cne $Plan.tag -or
        $renewal.sourceSha -cne $Plan.sourceSha -or $renewal.ciRunId -ne $Plan.ciRunId -or
        $renewal.originalReleaseId -ne $Plan.originalReleaseId -or $renewal.originalProvenanceSha256 -cne $Plan.originalProvenanceSha256 -or
        $renewal.controllerSha -cne $Plan.controllerSha -or $renewal.verificationRunId -ne $Plan.verificationRunId -or $renewal.controllerCiRunId -le 0) {
        throw 'Renewal publication provenance is invalid.'
    }
    if (!(Test-ReleaseProperty $Plan 'originalQualification') -or $null -eq $Plan.originalQualification -or
        !(Test-ReleaseProperty $renewal 'originalQualification') -or $null -eq $renewal.originalQualification) {
        throw 'Renewal publication provenance lacks authenticated originalQualification.'
    }
    Assert-RenewalOriginalQualificationProvenance -OriginalQualification $renewal.originalQualification -Product $original -AllowDiagnosticRehearsal:$AllowDiagnosticRehearsal
    if ((Get-CanonicalJsonSha256Lower $renewal.originalQualification) -cne (Get-CanonicalJsonSha256Lower $Plan.originalQualification)) {
        throw 'Renewal provenance originalQualification disagrees with the authenticated renewal plan.'
    }
}

function Assert-RenewalSnapshot(
    $Plan,
    [long]$ControllerCiRunId,
    [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
    [Collections.IDictionary]$History = $null,
    [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
    [switch]$AllowLocalFixture,
    [scriptblock]$ReadApi
) {
    if (!(Test-ReleaseProperty $Plan 'originalQualification') -or $null -eq $Plan.originalQualification) {
        throw 'Renewal snapshot verification requires authenticated originalQualification on the renewal plan.'
    }
    Assert-RenewalOriginalQualificationProvenance -OriginalQualification $Plan.originalQualification
    $state = Get-ReleasePublicationState
    if ($null -eq $state -or $state.productRelease.id -ne $Plan.originalReleaseId -or $state.product.tag -cne $Plan.tag -or
        $state.product.sourceSha -cne $Plan.sourceSha -or $state.publicationRelease.id -ne $Plan.previousPublicationId -or
        $state.publicationRelease.tag_name -cne $Plan.previousPublicationTag) { throw 'A product or metadata publication superseded this renewal. Re-evaluate without replacing latest.' }
    Assert-PublishedReleaseInventory $state.productRelease $state.product
    if ($state.publicationRelease.id -ne $state.productRelease.id) {
        Assert-PublishedReleaseInventory $state.publicationRelease $state.publication
        Assert-UnchangedPublishedBootstrapAssets $state.product $state.publication
    }
    $manifest = @($state.publicationRelease.assets | Where-Object name -CEQ 'org-explorer-update.win-x64.json')
    $original = @($state.productRelease.assets | Where-Object name -CEQ 'release-provenance.json')
    if ($manifest.Count -ne 1 -or $manifest[0].digest -cne $Plan.previousManifestDigest -or
        $original.Count -ne 1 -or $original[0].digest -cne "sha256:$($Plan.originalProvenanceSha256)" -or
        (Invoke-ReleaseApi "repos/$ReleaseRepository/releases/latest").id -ne $Plan.previousPublicationId) { throw 'Latest bootstrap/manifest/provenance changed during renewal.' }
    $qualArgs = @{
        Product = $state.product
        SourceDirectory = $SourceDirectory
        HistoryRemote = $HistoryRemote
        AllowLocalFixture = [bool]$AllowLocalFixture
    }
    if ($null -ne $History) { $qualArgs.History = $History }
    if ($ReadApi) { $qualArgs.ReadApi = $ReadApi }
    $liveOriginalQualification = Assert-RenewalOriginalQualification @qualArgs
    if ((Get-CanonicalJsonSha256Lower $liveOriginalQualification) -cne (Get-CanonicalJsonSha256Lower $Plan.originalQualification)) {
        throw 'Re-authenticated original qualification changed or disagrees with the planned renewal.'
    }
    Assert-TrustedMainCi -Candidate $Plan.controllerSha -CiRunId $ControllerCiRunId
}

function Publish-MetadataRenewal(
    $Plan, [string]$OriginalDirectory, [string]$RenewalDirectory, [long]$ControllerCiRunId, [Security.Cryptography.ECDsa]$Key, [string]$KeyId,
    [string]$TrustFile = '',
    [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
    [Collections.IDictionary]$History = $null,
    [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
    [switch]$AllowLocalFixture,
    [scriptblock]$ReadApi
) {
    if (!$Plan.publish -or $Plan.kind -cne 'metadata-renewal' -or
        $Plan.publicationTag -cnotmatch ('^metadata-' + [regex]::Escape($Plan.tag) + '-[1-9][0-9]*-[1-9][0-9]*\z')) { throw 'Invalid immutable metadata renewal plan.' }
    if (!(Test-ReleaseProperty $Plan 'originalQualification') -or $null -eq $Plan.originalQualification) {
        throw 'Production metadata renewal requires authenticated originalQualification.'
    }
    Assert-RenewalOriginalQualificationProvenance -OriginalQualification $Plan.originalQualification
    $proof = Get-Content (Join-Path $RenewalDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
    if ($proof.controllerCiRunId -ne $ControllerCiRunId) { throw 'Renewal controller CI provenance differs from its guarded execution.' }
    $oq = $Plan.originalQualification
    $qualText = if ($oq.source -ceq 'main-validation') {
        "Durable original Main validation qualification ($($oq.validationRunId) attempt $($oq.validationRunAttempt); cohort $($oq.cohortId)) and renewal provenance are recorded in release-provenance.json."
    } elseif ($oq.source -ceq 'manual-ci-dispatch') {
        "Preserved owner-dispatched trusted main CI release provenance (release.yml run $($oq.originalReleaseRunId) attempt $($oq.originalReleaseRunAttempt); CI run $($oq.ciRunId) attempt $($oq.ciRunAttempt); Main validation not run) and renewal provenance are recorded in release-provenance.json."
    } else {
        "Preserved historical pre-cutover release qualification (release.yml run $($oq.originalVerificationRunId); CI run $($oq.ciRunId)) and renewal provenance are recorded in release-provenance.json."
    }
    Publish-VerifiedReleaseDraft -PublicationTag $Plan.publicationTag -SourceSha $Plan.sourceSha -Name "Org explorer $($Plan.version) update metadata renewal" `
        -Body "Metadata renewal only. Original app/package remains $($Plan.tag) at $($Plan.sourceSha); no new app version. Bootstrap assets are byte-identical. $qualText" `
        -ReleaseDirectory $RenewalDirectory -BeforePromotion {
            Assert-RenewalArtifacts -OriginalDirectory $OriginalDirectory -RenewalDirectory $RenewalDirectory -Plan $Plan -Key $Key -KeyId $KeyId -TrustFile $TrustFile
            Assert-RenewalSnapshot -Plan $Plan -ControllerCiRunId $ControllerCiRunId -SourceDirectory $SourceDirectory `
                -History $History -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -ReadApi $ReadApi
        }
}
