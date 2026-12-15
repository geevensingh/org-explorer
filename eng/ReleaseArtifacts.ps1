$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$_verPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ReleaseVersioning.ps1'))
if ($script:OrgExplorerLoadedScripts['ReleaseVersioning.ps1'] -cne $_verPath) { . $_verPath }

function Assert-ReleasePayload([string]$ArchivePath) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            if ($name -match '(^/|^[A-Za-z]:|(^|/)\.\.(/|$))|(^|/)(people|photos|notes|history|generations|workspaces?|fixtures|\.git|\.test-workspaces|testresults)(/|$)|(^|/)workspace\.json$|\.(pkcs8|p8|der|pfx|p12|pem|key|pdb)$|OrgExplorer\.[^/]*(Tests|Smoke|Fixture)|ScaleFixture|ControlledUpdateEffects') {
                throw 'Workspace/company fixtures, private keys, test/debug material or unsafe archive paths cannot ship.'
            }
            if ($entry.Name.EndsWith('.json', [StringComparison]::OrdinalIgnoreCase) -and
                $entry.Name -cnotin @('OrgExplorer.Desktop.runtimeconfig.json', 'OrgExplorer.Desktop.deps.json')) {
                throw 'Only the product runtime/dependency JSON files may ship in application archives; Workspace/export/test/trust JSON must not be copied.'
            }
        }
    } finally { $archive.Dispose() }
}

function Get-ReleaseInventory([string]$Directory) {
    return @(Get-ChildItem -LiteralPath $Directory -File | Sort-Object Name | ForEach-Object {
        [ordered]@{ fileName = $_.Name; size = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    })
}

function Get-CanonicalJsonSha256Lower($Value) {
    if (!('OrgExplorer.Release.CanonicalJson' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
namespace OrgExplorer.Release {
    public static class CanonicalJson {
        public static string CanonicalSha256(string json) {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms)) {
                WriteCanonical(doc.RootElement, writer);
            }
            return Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
        }
        static void WriteCanonical(JsonElement element, Utf8JsonWriter writer) {
            switch (element.ValueKind) {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) {
                        writer.WritePropertyName(prop.Name);
                        WriteCanonical(prop.Value, writer);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray()) {
                        WriteCanonical(item, writer);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }
    }
}
'@
    }
    $json = $Value | ConvertTo-Json -Depth 40 -Compress
    return [OrgExplorer.Release.CanonicalJson]::CanonicalSha256($json)
}

function Assert-ReleaseProductProvenance($Provenance, [switch]$AllowLegacyBaseline) {
    $hasUpstream = Test-ReleaseProperty $Provenance 'upstreamQualification'
    $hasManualCi = Test-ReleaseProperty $Provenance 'manualCiDispatch'
    if ($hasUpstream -and $hasManualCi) {
        throw 'Release provenance cannot combine upstreamQualification and manualCiDispatch.'
    }
    if ($hasUpstream -or $hasManualCi) {
        if ($AllowLegacyBaseline) { return }
        throw 'Legacy upstreamQualification and manualCiDispatch provenance cannot be used for new publications or metadata renewals.'
    }
    if ((Test-ReleaseProperty $Provenance 'kind') -and $Provenance.kind -ceq 'metadata-renewal') {
        return
    }
    $hasSingleSchemaField = (Test-ReleaseProperty $Provenance 'ciRunAttempt') -or
        (Test-ReleaseProperty $Provenance 'verificationRunAttempt') -or
        (Test-ReleaseProperty $Provenance 'triggerEvent') -or
        (Test-ReleaseProperty $Provenance 'scaleVerified') -or
        (Test-ReleaseProperty $Provenance 'hotfixReason')
    if ($AllowLegacyBaseline -and !$hasSingleSchemaField -and
        (!(Test-ReleaseProperty $Provenance 'kind') -or $Provenance.kind -ceq 'product-release')) {
        return
    }
    if (!(Test-ReleaseProperty $Provenance 'kind') -or $Provenance.kind -cne 'product-release' -or
        !(Test-ReleaseProperty $Provenance 'ciRunAttempt') -or [int]$Provenance.ciRunAttempt -lt 1 -or
        !(Test-ReleaseProperty $Provenance 'verificationRunAttempt') -or [int]$Provenance.verificationRunAttempt -lt 1 -or
        !(Test-ReleaseProperty $Provenance 'triggerEvent') -or $Provenance.triggerEvent -cnotin @('workflow_run', 'workflow_dispatch', 'schedule') -or
        !(Test-ReleaseProperty $Provenance 'scaleVerified') -or $Provenance.scaleVerified -isnot [bool]) {
        throw 'Product release provenance in release-provenance.json is invalid or incomplete.'
    }
    $scaleVerified = [bool]$Provenance.scaleVerified
    if (!$scaleVerified) {
        if (!(Test-ReleaseProperty $Provenance 'hotfixReason')) {
            throw 'Hotfix release provenance with scaleVerified=false requires hotfixReason.'
        }
        $null = Assert-ReleaseHotfixReason -TriggerEvent ([string]$Provenance.triggerEvent) -SkipScale $true -HotfixReason ([string]$Provenance.hotfixReason)
    } elseif (Test-ReleaseProperty $Provenance 'hotfixReason') {
        throw 'Scale-verified release provenance must not record hotfixReason.'
    }
}

function Assert-ReleaseVersionDecisionFields {
    param(
        $Record,
        [string]$ExpectedResolvedVersion = '',
        [AllowEmptyString()][string]$ExpectedLastTag,
        [string]$ErrorMessage = 'Version decision in release-provenance.json is invalid or tampered.'
    )
    if ($null -eq $Record -or $Record -is [string] -or $Record -is [Collections.IList] -or
        !($Record -is [Collections.IDictionary] -or $Record -is [PSCustomObject])) {
        throw $ErrorMessage
    }
    $actualProps = if ($Record -is [Collections.IDictionary]) { @($Record.Keys) }
        else { @($Record.PSObject.Properties.Name) }
    $requiredProps = @('previousVersion', 'resolvedVersion', 'bump', 'intents', 'changedContracts')
    if ($actualProps.Count -ne $requiredProps.Count -or
        (Compare-Object @($requiredProps | Sort-Object) @($actualProps | Sort-Object) -CaseSensitive)) {
        throw $ErrorMessage
    }
    if ($Record.previousVersion -isnot [string] -or
        $Record.resolvedVersion -isnot [string] -or
        $Record.bump -isnot [string]) {
        throw $ErrorMessage
    }
    $previousVersion = $Record.previousVersion
    $resolvedVersion = $Record.resolvedVersion
    $bump = $Record.bump
    if ($bump -cnotin @('initial', 'patch', 'minor', 'major')) {
        throw $ErrorMessage
    }
    try { Assert-ReleaseVersion $resolvedVersion } catch { throw $ErrorMessage }
    if ($ExpectedResolvedVersion -and $resolvedVersion -cne $ExpectedResolvedVersion) {
        throw $ErrorMessage
    }
    if ($PSBoundParameters.ContainsKey('ExpectedLastTag')) {
        if ([string]::IsNullOrEmpty($ExpectedLastTag)) {
            if ($previousVersion -cne '' -or $bump -cne 'initial') { throw $ErrorMessage }
        } else {
            if ($ExpectedLastTag -cnotmatch '^v(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z' -or
                "v$previousVersion" -cne $ExpectedLastTag -or $bump -ceq 'initial') {
                throw $ErrorMessage
            }
        }
    }
    if ($null -eq $Record.intents -or !($Record.intents -is [Collections.IList])) {
        throw $ErrorMessage
    }
    try {
        $changedContracts = Assert-ReleaseContractIdList -Value $Record.changedContracts -Context 'changedContracts'
    } catch { throw $ErrorMessage }

    if ($bump -ceq 'initial') {
        if ($previousVersion -cne '' -or $Record.intents.Count -ne 0 -or $changedContracts.Count -ne 0) {
            throw $ErrorMessage
        }
        return
    }

    try { Assert-ReleaseVersion $previousVersion } catch { throw $ErrorMessage }
    $prevParts = $previousVersion.Split('.')
    $resParts = $resolvedVersion.Split('.')
    $prevMajor = [int]$prevParts[0]; $prevMinor = [int]$prevParts[1]; $prevPatch = [int]$prevParts[2]
    $resMajor = [int]$resParts[0]; $resMinor = [int]$resParts[1]; $resPatch = [int]$resParts[2]
    if ($bump -ceq 'patch') {
        if ($resMajor -ne $prevMajor -or $resMinor -ne $prevMinor -or $resPatch -le $prevPatch) { throw $ErrorMessage }
    } elseif ($bump -ceq 'minor') {
        if ($resMajor -ne $prevMajor -or $resMinor -ne ($prevMinor + 1) -or $resPatch -lt 0) { throw $ErrorMessage }
    } elseif ($bump -ceq 'major') {
        if ($resMajor -ne ($prevMajor + 1) -or $resMinor -ne 0 -or $resPatch -ne 0) { throw $ErrorMessage }
    }

    $seenPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $coveredContracts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $expectedRank = 1
    foreach ($intent in $Record.intents) {
        try {
            $validated = Assert-ReleaseIntentRecord -Intent $intent -PreviousMajor $prevMajor -ExpectedResolvedVersion $resolvedVersion
        } catch { throw $ErrorMessage }
        if (!$seenPaths.Add($validated.path)) { throw $ErrorMessage }
        $kind = $validated.kind
        if ($validated.Contains('contracts') -and $kind -cin @('breaking', 'major', 'compatible-contract')) {
            foreach ($cid in $validated.contracts) { $null = $coveredContracts.Add($cid) }
        }
        if ($kind -ceq 'minor') {
            if ($expectedRank -lt 2) { $expectedRank = 2 }
        } elseif ($kind -ceq 'breaking') {
            if ($prevMajor -eq 0) {
                if ($expectedRank -lt 2) { $expectedRank = 2 }
            } else {
                $expectedRank = 3
            }
        } elseif ($kind -ceq 'major') {
            $expectedRank = 3
        }
    }

    $derivedBump = switch ($expectedRank) {
        3 { 'major' }
        2 { 'minor' }
        default { 'patch' }
    }
    if ($bump -cne $derivedBump) { throw $ErrorMessage }
    foreach ($contractId in $changedContracts) {
        if (!$coveredContracts.Contains($contractId)) { throw $ErrorMessage }
    }
}

function Assert-ReleaseVersionDecisionProvenance($Provenance) {
    if (!(Test-ReleaseProperty $Provenance 'versionDecision')) { return }
    if ((Test-ReleaseProperty $Provenance 'kind') -and $Provenance.kind -ceq 'metadata-renewal') {
        throw 'Metadata renewal provenance must not record versionDecision.'
    }
    $vd = $Provenance.versionDecision
    if ($null -eq $vd) { throw 'Version decision in release-provenance.json cannot be null.' }
    $vdArgs = @{
        Record = $vd
        ExpectedResolvedVersion = [string]$Provenance.version
        ErrorMessage = 'Version decision in release-provenance.json is invalid or tampered.'
    }
    if (Test-ReleaseProperty $Provenance 'lastTag') {
        $lastTagVal = if ($null -eq $Provenance.lastTag) { '' } else { [string]$Provenance.lastTag }
        if (Test-ReleaseProperty $Provenance 'lastSourceSha') {
            $lastSourceVal = if ($null -eq $Provenance.lastSourceSha) { '' } else { [string]$Provenance.lastSourceSha }
            if ([string]::IsNullOrEmpty($lastSourceVal) -ne [string]::IsNullOrEmpty($lastTagVal)) {
                throw 'Release provenance lastSourceSha and lastTag are inconsistent.'
            }
        }
        $vdArgs.ExpectedLastTag = $lastTagVal
    }
    Assert-ReleaseVersionDecisionFields @vdArgs
}

function New-ReleaseProvenance(
    $Plan,
    [string]$ReleaseDirectory,
    [long]$CiRunId,
    [long]$VerificationRunId,
    [ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt = 1,
    [ValidateRange(1, [int]::MaxValue)][int]$VerificationRunAttempt = 1,
    [ValidateSet('workflow_run', 'workflow_dispatch', 'schedule')][string]$TriggerEvent = 'workflow_run',
    [bool]$ScaleVerified = $true,
    [AllowEmptyString()][string]$HotfixReason = ''
) {
    if ($CiRunId -le 0 -or $VerificationRunId -le 0) { throw 'Both trusted CI and verification execution IDs are required.' }
    $validatedHotfixReason = Assert-ReleaseHotfixReason -TriggerEvent $TriggerEvent -SkipScale (!$ScaleVerified) -HotfixReason $HotfixReason
    $record = [ordered]@{
        schemaVersion = 1
        kind = 'product-release'
        sourceSha = $Plan.sourceSha
        version = $Plan.version
        tag = $Plan.tag
        lastSourceSha = $Plan.lastSourceSha
        lastTag = $Plan.lastTag
        ciRunId = $CiRunId
        ciRunAttempt = $CiRunAttempt
        verificationRunId = $VerificationRunId
        verificationRunAttempt = $VerificationRunAttempt
        triggerEvent = $TriggerEvent
        scaleVerified = $ScaleVerified
    }
    if (!$ScaleVerified) {
        $record.hotfixReason = $validatedHotfixReason
    }
    $hasVersionDecision = if ($Plan -is [Collections.IDictionary]) { $Plan.Contains('versionDecision') }
        else { $Plan.PSObject.Properties.Name -ccontains 'versionDecision' }
    if ($hasVersionDecision) {
        $vd = $Plan.versionDecision
        if ($null -eq $vd) {
            throw 'Version decision passed to New-ReleaseProvenance cannot be null.'
        }
        $lastSourceVal = if ($null -eq $Plan.lastSourceSha) { '' } else { [string]$Plan.lastSourceSha }
        $lastTagVal = if ($null -eq $Plan.lastTag) { '' } else { [string]$Plan.lastTag }
        if ([string]::IsNullOrEmpty($lastSourceVal) -ne [string]::IsNullOrEmpty($lastTagVal)) {
            throw 'Release plan lastSourceSha and lastTag are inconsistent.'
        }
        Assert-ReleaseVersionDecisionFields -Record $vd `
            -ExpectedResolvedVersion ([string]$Plan.version) `
            -ExpectedLastTag $lastTagVal `
            -ErrorMessage 'Version decision passed to New-ReleaseProvenance is invalid or mismatched to the release plan.'
        $normalizedIntents = [Collections.Generic.List[object]]::new()
        foreach ($intent in $vd.intents) {
            $intentProps = if ($intent -is [Collections.IDictionary]) { @($intent.Keys) }
                else { @($intent.PSObject.Properties.Name) }
            $item = [ordered]@{
                path = [string]$intent.path
                kind = [string]$intent.kind
            }
            if ($intentProps -ccontains 'summary') { $item.summary = [string]$intent.summary }
            $item.rationale = [string]$intent.rationale
            if ($intentProps -ccontains 'targetVersion') { $item.targetVersion = [string]$intent.targetVersion }
            if ($intentProps -ccontains 'contracts') { $item.contracts = [string[]]@($intent.contracts) }
            $normalizedIntents.Add($item)
        }
        $record.versionDecision = [ordered]@{
            previousVersion  = [string]$vd.previousVersion
            resolvedVersion  = [string]$vd.resolvedVersion
            bump             = [string]$vd.bump
            intents          = @($normalizedIntents.ToArray())
            changedContracts = [string[]]@($vd.changedContracts)
        }
    }
    $record.createdAt = [DateTimeOffset]::UtcNow.ToString('O')
    $record.artifacts = @(Get-ReleaseInventory $ReleaseDirectory)
    $provenance = $record | ConvertTo-Json -Depth 10
    $stream = [IO.File]::Open((Join-Path $ReleaseDirectory 'release-provenance.json'), [IO.FileMode]::CreateNew)
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($provenance)); $stream.Flush($true) } finally { $stream.Dispose() }
}

function Assert-ReleaseInventory([string]$ReleaseDirectory, [string]$Version, [Security.Cryptography.ECDsa]$Key, [string]$KeyId) {
    Assert-ReleaseVersion $Version
    $expected = @(
        'geevensingh.OrgExplorer-win-Setup.exe', "geevensingh.OrgExplorer-$Version-full.nupkg",
        'geevensingh.OrgExplorer-win-Portable.zip', 'releases.win.json', 'assets.win.json', 'RELEASES',
        'package-metadata.json', 'org-explorer-update.win-x64.json', 'release-provenance.json'
    )
    $files = @(Get-ChildItem -LiteralPath $ReleaseDirectory -Force)
    if ($files.Count -ne $expected.Count -or @($files | Where-Object { $_.PSIsContainer -or $_.Length -le 0 }).Count -gt 0 -or
        (Compare-Object @($expected | Sort-Object) @($files.Name | Sort-Object) -CaseSensitive)) {
        throw 'Release assets must be exactly the installer, full package, portable, three Velopack feeds/inventories, package metadata, signed manifest and provenance. Missing/extra/private/fixture files cannot publish.'
    }
    $actual = @(Get-ReleaseInventory $ReleaseDirectory)
    $provenance = Get-Content (Join-Path $ReleaseDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
    $metadata = Get-Content (Join-Path $ReleaseDirectory 'package-metadata.json') -Raw | ConvertFrom-Json
    if ($provenance.schemaVersion -ne 1 -or $provenance.version -cne $Version -or $provenance.tag -cne "v$Version") { throw 'Artifact provenance does not match the candidate version.' }
    Assert-ReleaseProductProvenance $provenance
    Assert-ReleaseVersionDecisionProvenance $provenance
    if ($metadata.schemaVersion -ne 1 -or $metadata.appId -cne 'geevensingh.OrgExplorer' -or
        $metadata.version -cne $Version -or $metadata.platform -cne 'win-x64' -or $metadata.channel -cne 'win') { throw 'Package inventory identity differs from signed app identity.' }
    foreach ($inventorySource in @(
        @{ items = $metadata.artifacts; required = $expected[0..5] },
        @{ items = $provenance.artifacts; required = @($expected | Where-Object { $_ -cne 'release-provenance.json' }) }
    )) {
        $inventory = $inventorySource.items
        $names = @($inventory.fileName)
        $required = $inventorySource.required
        if ($names.Count -ne $required.Count -or (Compare-Object @($required | Sort-Object) @($names | Sort-Object) -CaseSensitive)) { throw 'Incomplete or duplicate artifact inventory.' }
        foreach ($item in $inventory) {
            $file = @($actual | Where-Object { $_.fileName -ceq $item.fileName })
            if ($file.Count -ne 1 -or $item.size -ne $file[0].size -or $item.sha256 -cne $file[0].sha256) { throw 'Artifact inventory changed after packaging/signing.' }
        }
    }
    $envelope = Get-Content (Join-Path $ReleaseDirectory 'org-explorer-update.win-x64.json') -Raw | ConvertFrom-Json
    $bytes = [Convert]::FromBase64String($envelope.payload)
    $signature = [Convert]::FromBase64String($envelope.signature)
    if ($envelope.keyId -cne $KeyId -or $envelope.algorithm -cne 'ES256' -or $signature.Length -ne 64 -or
        !$Key.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) { throw 'Release manifest authentication failed.' }
    $payload = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    $package = @($actual | Where-Object { $_.fileName -ceq "geevensingh.OrgExplorer-$Version-full.nupkg" })[0]
    if ($payload.protocolVersion -ne 1 -or $payload.appId -cne 'geevensingh.OrgExplorer' -or $payload.version -cne $Version -or
        $payload.platform -cne 'win-x64' -or $payload.channel -cne 'win' -or $payload.releaseTag -cne "v$Version" -or
        @($payload.assets).Count -ne 1 -or $payload.assets[0].kind -cne 'full' -or $payload.assets[0].fileName -cne $package.fileName -or
        $payload.assets[0].size -ne $package.size -or $payload.assets[0].sha256 -cne $package.sha256 -or
        $payload.assets[0].url -cne "https://github.com/geevensingh/org-explorer/releases/download/v$Version/$($package.fileName)" -or
        [DateTimeOffset]$payload.issuedAt -gt [DateTimeOffset]::UtcNow.AddMinutes(5) -or
        [DateTimeOffset]$payload.expiresAt -le [DateTimeOffset]::UtcNow -or
        ([DateTimeOffset]$payload.expiresAt - [DateTimeOffset]$payload.issuedAt).TotalDays -gt 31 -or
        [DateTimeOffset]$payload.expiresAt -le [DateTimeOffset]$payload.issuedAt) { throw 'Signed authorization does not bind this exact immutable full package or validity interval.' }
    $feed = Get-Content (Join-Path $ReleaseDirectory 'releases.win.json') -Raw | ConvertFrom-Json
    $sha1 = (Get-FileHash (Join-Path $ReleaseDirectory $package.fileName) -Algorithm SHA1).Hash
    if (@($feed.Assets).Count -ne 1 -or $feed.Assets[0].PackageId -cne 'geevensingh.OrgExplorer' -or
        $feed.Assets[0].Type -cne 'Full' -or $feed.Assets[0].Version -cne $Version -or
        $feed.Assets[0].FileName -cne $package.fileName -or $feed.Assets[0].Size -ne $package.size -or
        $feed.Assets[0].SHA256 -ine $package.sha256 -or $feed.Assets[0].SHA1 -ine $sha1) { throw 'Velopack feed and signed authorization disagree.' }
    $assets = @(Get-Content (Join-Path $ReleaseDirectory 'assets.win.json') -Raw | ConvertFrom-Json)
    if ($assets.Count -ne 3) { throw 'Velopack asset index must contain exactly installer/full/portable.' }
    foreach ($entry in @(
        @{ type = 'Installer'; name = 'geevensingh.OrgExplorer-win-Setup.exe' },
        @{ type = 'Full'; name = $package.fileName },
        @{ type = 'Portable'; name = 'geevensingh.OrgExplorer-win-Portable.zip' }
    )) {
        $matches = @($assets | Where-Object { $_.Type -ceq $entry.type -and $_.RelativeFileName -ceq $entry.name })
        if ($matches.Count -ne 1) { throw 'Velopack asset index differs from the authorized release inventory.' }
    }
    $legacy = @(Get-Content (Join-Path $ReleaseDirectory 'RELEASES') | Where-Object { $_.Trim().Length -gt 0 })
    if ($legacy.Count -ne 1 -or $legacy[0].Trim() -ine "$sha1 $($package.fileName) $($package.size)") {
        throw 'Legacy RELEASES index differs from the full package. SHA1 is legacy consistency only, never authentication.'
    }
}
