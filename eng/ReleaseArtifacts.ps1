$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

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

function Assert-ReleaseMainQualificationProvenanceFields {
    param(
        [Parameter(Mandatory)]$Record,
        [string]$ExpectedSourceSha = '',
        [long]$ExpectedValidationRunId = 0,
        [long]$ExpectedCiRunId = 0,
        [string]$ErrorMessage = 'Main validation qualification provenance is invalid or tampered.'
    )
    $hasProp = {
        param([string]$Name)
        if ($Record -is [Collections.IDictionary]) { return $Record.Contains($Name) }
        return ($Record.PSObject.Properties.Name -ccontains $Name)
    }
    $requiredProps = @(
        'source', 'qualificationVersion', 'recordType', 'authority', 'workflowPath',
        'validationRunId', 'validationRunAttempt', 'ciRunId', 'ciRunAttempt',
        'ciContractVersion', 'ciHasReusedWorkers', 'higherTierGraphSelectionId', 'higherTierGraphJobId',
        'cohortId', 'cohortSampleCount', 'cohortExtended', 'cohortTimingHealth', 'cohortComparisonState',
        'cohortRecordPath', 'cohortRecordCommit', 'cohortRecordSha256',
        'durableHistoryBranch', 'qualificationPath', 'qualificationCommit', 'qualificationPayloadSha256'
    )
    foreach ($prop in $requiredProps) {
        if (!(& $hasProp $prop)) { throw $ErrorMessage }
    }
    if ($Record.source -cne 'main-validation' -or
        $Record.qualificationVersion -cne 'main-qualification-v1' -or
        $Record.recordType -cne 'main-qualification' -or
        $Record.authority -cne 'trusted-main-push' -or
        $Record.workflowPath -cne '.github/workflows/main-validation.yml' -or
        [long]$Record.validationRunId -le 0 -or
        ($ExpectedValidationRunId -gt 0 -and [long]$Record.validationRunId -ne $ExpectedValidationRunId) -or
        [int]$Record.validationRunAttempt -lt 1 -or
        [long]$Record.ciRunId -le 0 -or
        ($ExpectedCiRunId -gt 0 -and [long]$Record.ciRunId -ne $ExpectedCiRunId) -or
        [int]$Record.ciRunAttempt -lt 1 -or
        $Record.ciContractVersion -cne 'ci-two-tier-v2' -or
        $Record.ciHasReusedWorkers -isnot [bool] -or
        $Record.higherTierGraphSelectionId -cne 'higher-tier-graph-v1' -or
        [long]$Record.higherTierGraphJobId -le 0 -or
        [string]::IsNullOrWhiteSpace([string]$Record.cohortId) -or
        ([int]$Record.cohortSampleCount -notin @(3, 5)) -or
        $Record.cohortExtended -isnot [bool] -or ([bool]$Record.cohortExtended -ne ([int]$Record.cohortSampleCount -eq 5)) -or
        $Record.cohortTimingHealth -cnotin @('green', 'yellow', 'unbaselined', 'inconclusive') -or
        $Record.cohortComparisonState -cnotin @('compared-green', 'compared-yellow', 'unbaselined', 'inconclusive') -or
        [string]::IsNullOrWhiteSpace([string]$Record.cohortRecordPath) -or
        $Record.cohortRecordCommit -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.cohortRecordSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $Record.durableHistoryBranch -cne 'ci-health-data' -or
        [string]::IsNullOrWhiteSpace([string]$Record.qualificationPath) -or
        $Record.qualificationCommit -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.qualificationPayloadSha256 -cnotmatch '^[0-9a-f]{64}\z') {
        throw $ErrorMessage
    }
    if ($ExpectedSourceSha) {
        $expectedCohortId = "$ExpectedSourceSha-$($Record.validationRunId)-$($Record.validationRunAttempt)"
        if ($Record.cohortId -cne $expectedCohortId -or
            $Record.cohortRecordPath -cne "rich-scale-cohorts/$ExpectedSourceSha/$($Record.validationRunId)/$($Record.validationRunAttempt).json" -or
            $Record.qualificationPath -cne "qualifications/$ExpectedSourceSha/$($Record.validationRunId)/$($Record.validationRunAttempt).json") {
            throw $ErrorMessage
        }
    }
}

function Assert-ReleaseManualCiProvenanceFields {
    param(
        [Parameter(Mandatory)]$Record,
        [long]$ExpectedReleaseRunId = 0,
        [int]$ExpectedReleaseRunAttempt = 0,
        [long]$ExpectedCiRunId = 0,
        [int]$ExpectedCiRunAttempt = 0,
        [string]$ErrorMessage = 'Manual CI dispatch provenance in release-provenance.json is invalid or tampered.'
    )
    if ($null -eq $Record) { throw $ErrorMessage }
    $actualProps = if ($Record -is [Collections.IDictionary]) { @($Record.Keys) }
        else { @($Record.PSObject.Properties.Name) }
    $requiredProps = @(
        'source', 'authority', 'workflowPath', 'releaseRunId', 'releaseRunAttempt',
        'ciWorkflowPath', 'ciRunId', 'ciRunAttempt', 'mainValidationRun'
    )
    if ($actualProps.Count -ne $requiredProps.Count -or
        (Compare-Object @($requiredProps | Sort-Object) @($actualProps | Sort-Object) -CaseSensitive)) {
        throw $ErrorMessage
    }
    if ($Record.source -cne 'manual-ci-dispatch' -or
        $Record.authority -cne 'owner-manual-ci-dispatch' -or
        $Record.workflowPath -cne '.github/workflows/release.yml' -or
        $Record.ciWorkflowPath -cne '.github/workflows/ci.yml' -or
        ($Record.releaseRunId -isnot [int] -and $Record.releaseRunId -isnot [long]) -or
        [long]$Record.releaseRunId -le 0 -or
        ($ExpectedReleaseRunId -gt 0 -and [long]$Record.releaseRunId -ne $ExpectedReleaseRunId) -or
        ($Record.releaseRunAttempt -isnot [int] -and $Record.releaseRunAttempt -isnot [long]) -or
        [int]$Record.releaseRunAttempt -lt 1 -or
        ($ExpectedReleaseRunAttempt -gt 0 -and [int]$Record.releaseRunAttempt -ne $ExpectedReleaseRunAttempt) -or
        ($Record.ciRunId -isnot [int] -and $Record.ciRunId -isnot [long]) -or
        [long]$Record.ciRunId -le 0 -or
        ($ExpectedCiRunId -gt 0 -and [long]$Record.ciRunId -ne $ExpectedCiRunId) -or
        ($Record.ciRunAttempt -isnot [int] -and $Record.ciRunAttempt -isnot [long]) -or
        [int]$Record.ciRunAttempt -lt 1 -or
        ($ExpectedCiRunAttempt -gt 0 -and [int]$Record.ciRunAttempt -ne $ExpectedCiRunAttempt) -or
        [long]$Record.releaseRunId -eq [long]$Record.ciRunId -or
        $Record.mainValidationRun -isnot [bool] -or $Record.mainValidationRun) {
        throw $ErrorMessage
    }
}

function Assert-ReleaseManualCiDispatchProvenance($Provenance) {
    $hasUpstream = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('upstreamQualification') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'upstreamQualification' }
    $hasManualCi = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('manualCiDispatch') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'manualCiDispatch' }
    if ($hasUpstream -and $hasManualCi) {
        throw 'Release provenance cannot combine upstreamQualification and manualCiDispatch.'
    }
    if (!$hasManualCi) { return }
    $hasKind = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('kind') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'kind' }
    if (!$hasKind -or $Provenance.kind -cne 'product-release') {
        throw 'Manual CI dispatch provenance requires kind = product-release.'
    }
    $hasCiRunId = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('ciRunId') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'ciRunId' }
    $hasVerRunId = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('verificationRunId') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'verificationRunId' }
    if (!$hasCiRunId -or !$hasVerRunId -or
        ($Provenance.ciRunId -isnot [int] -and $Provenance.ciRunId -isnot [long]) -or [long]$Provenance.ciRunId -le 0 -or
        ($Provenance.verificationRunId -isnot [int] -and $Provenance.verificationRunId -isnot [long]) -or [long]$Provenance.verificationRunId -le 0) {
        throw 'Manual CI dispatch provenance requires positive top-level ciRunId and verificationRunId.'
    }
    $mc = $Provenance.manualCiDispatch
    if ($null -eq $mc) { throw 'Manual CI dispatch provenance cannot be null.' }
    Assert-ReleaseManualCiProvenanceFields -Record $mc `
        -ExpectedReleaseRunId ([long]$Provenance.verificationRunId) `
        -ExpectedCiRunId ([long]$Provenance.ciRunId) `
        -ErrorMessage 'Manual CI dispatch provenance in release-provenance.json is invalid or tampered.'
}

function Assert-ReleaseUpstreamQualificationProvenance($Provenance) {
    Assert-ReleaseManualCiDispatchProvenance $Provenance
    $hasUpstream = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('upstreamQualification') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'upstreamQualification' }
    if (!$hasUpstream) { return }
    $uq = $Provenance.upstreamQualification
    if ($null -eq $uq) { throw 'Upstream qualification provenance cannot be null.' }
    Assert-ReleaseMainQualificationProvenanceFields -Record $uq `
        -ExpectedSourceSha ([string]$Provenance.sourceSha) `
        -ExpectedValidationRunId ([long]$Provenance.verificationRunId) `
        -ExpectedCiRunId ([long]$Provenance.ciRunId) `
        -ErrorMessage 'Upstream Main validation qualification provenance in release-provenance.json is invalid or tampered.'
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
    if ($null -eq $Record.changedContracts -or !($Record.changedContracts -is [Collections.IList])) {
        throw $ErrorMessage
    }

    $changedContracts = [Collections.Generic.List[string]]::new()
    $seenChanged = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($contractId in $Record.changedContracts) {
        if ($contractId -isnot [string] -or [string]::IsNullOrWhiteSpace($contractId) -or
            $contractId -cne $contractId.Trim() -or $contractId -match '[\p{Cc}\u0085\u2028\u2029]' -or
            !$seenChanged.Add($contractId)) {
            throw $ErrorMessage
        }
        $changedContracts.Add($contractId)
    }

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

    $allowedIntentProps = @('path', 'kind', 'summary', 'rationale', 'targetVersion', 'contracts')
    $seenPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $coveredContracts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $expectedRank = 1
    foreach ($intent in $Record.intents) {
        if ($null -eq $intent -or $intent -is [string] -or $intent -is [Collections.IList] -or
            !($intent -is [Collections.IDictionary] -or $intent -is [PSCustomObject])) {
            throw $ErrorMessage
        }
        $intentProps = if ($intent -is [Collections.IDictionary]) { @($intent.Keys) }
            else { @($intent.PSObject.Properties.Name) }
        foreach ($propName in $intentProps) {
            if ($propName -cnotin $allowedIntentProps) { throw $ErrorMessage }
        }
        foreach ($reqProp in @('path', 'kind', 'rationale')) {
            if ($reqProp -cnotin $intentProps) { throw $ErrorMessage }
        }
        if ($intent.path -isnot [string] -or $intent.kind -isnot [string] -or $intent.rationale -isnot [string]) {
            throw $ErrorMessage
        }
        try { Assert-ReleaseIntentRelativePath -RelativePath $intent.path } catch { throw $ErrorMessage }
        if (!$seenPaths.Add($intent.path)) { throw $ErrorMessage }
        $kind = $intent.kind
        if ($kind -cnotin @('minor', 'breaking', 'major', 'compatible-contract')) { throw $ErrorMessage }
        $rationale = $intent.rationale
        if ([string]::IsNullOrWhiteSpace($rationale) -or $rationale -cne $rationale.Trim() -or
            $rationale -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F\u0080-\u009F\u2028\u2029]') {
            throw $ErrorMessage
        }

        $hasSummary = $intentProps -ccontains 'summary'
        if ($kind -ceq 'compatible-contract') {
            if ($hasSummary) { throw $ErrorMessage }
        } else {
            if (!$hasSummary -or $intent.summary -isnot [string] -or
                [string]::IsNullOrWhiteSpace($intent.summary) -or $intent.summary -cne $intent.summary.Trim() -or
                $intent.summary -match '[\p{Cc}\u0085\u2028\u2029]') {
                throw $ErrorMessage
            }
        }

        $hasTarget = $intentProps -ccontains 'targetVersion'
        if ($kind -cin @('minor', 'compatible-contract')) {
            if ($hasTarget) { throw $ErrorMessage }
        } elseif ($kind -ceq 'major') {
            if (!$hasTarget -or $intent.targetVersion -isnot [string] -or
                $intent.targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z' -or
                $intent.targetVersion -cne $resolvedVersion) {
                throw $ErrorMessage
            }
        } elseif ($kind -ceq 'breaking') {
            if ($prevMajor -eq 0) {
                if ($hasTarget) { throw $ErrorMessage }
            } else {
                if (!$hasTarget -or $intent.targetVersion -isnot [string] -or
                    $intent.targetVersion -cnotmatch '^[1-9][0-9]{0,8}\.0\.0\z' -or
                    $intent.targetVersion -ceq '1.0.0' -or
                    $intent.targetVersion -cne $resolvedVersion) {
                    throw $ErrorMessage
                }
            }
        }

        $hasContracts = $intentProps -ccontains 'contracts'
        if ($kind -ceq 'compatible-contract' -and !$hasContracts) { throw $ErrorMessage }
        if ($hasContracts) {
            if ($null -eq $intent.contracts -or !($intent.contracts -is [Collections.IList])) { throw $ErrorMessage }
            $seenIntentContracts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($cid in $intent.contracts) {
                if ($cid -isnot [string] -or [string]::IsNullOrWhiteSpace($cid) -or
                    $cid -cne $cid.Trim() -or $cid -match '[\p{Cc}\u0085\u2028\u2029]' -or
                    !$seenIntentContracts.Add($cid)) {
                    throw $ErrorMessage
                }
                if ($kind -cin @('breaking', 'major', 'compatible-contract')) {
                    $null = $coveredContracts.Add($cid)
                }
            }
            if ($kind -ceq 'compatible-contract' -and $seenIntentContracts.Count -eq 0) { throw $ErrorMessage }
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
    $hasVd = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('versionDecision') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'versionDecision' }
    if (!$hasVd) { return }
    $hasKind = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('kind') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'kind' }
    if ($hasKind -and $Provenance.kind -ceq 'metadata-renewal') {
        throw 'Metadata renewal provenance must not record versionDecision.'
    }
    $vd = $Provenance.versionDecision
    if ($null -eq $vd) { throw 'Version decision in release-provenance.json cannot be null.' }
    $vdArgs = @{
        Record = $vd
        ExpectedResolvedVersion = [string]$Provenance.version
        ErrorMessage = 'Version decision in release-provenance.json is invalid or tampered.'
    }
    $hasLastTag = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('lastTag') }
        else { $Provenance.PSObject.Properties.Name -ccontains 'lastTag' }
    if ($hasLastTag) {
        $lastTagVal = if ($null -eq $Provenance.lastTag) { '' } else { [string]$Provenance.lastTag }
        $hasLastSource = if ($Provenance -is [Collections.IDictionary]) { $Provenance.Contains('lastSourceSha') }
            else { $Provenance.PSObject.Properties.Name -ccontains 'lastSourceSha' }
        if ($hasLastSource) {
            $lastSourceVal = if ($null -eq $Provenance.lastSourceSha) { '' } else { [string]$Provenance.lastSourceSha }
            if ([string]::IsNullOrEmpty($lastSourceVal) -ne [string]::IsNullOrEmpty($lastTagVal)) {
                throw 'Release provenance lastSourceSha and lastTag are inconsistent.'
            }
        }
        $vdArgs.ExpectedLastTag = $lastTagVal
    }
    Assert-ReleaseVersionDecisionFields @vdArgs
}

function New-ReleaseProvenance($Plan, [string]$ReleaseDirectory, [long]$CiRunId, [long]$VerificationRunId, [Collections.IDictionary]$Qualification = $null, [Collections.IDictionary]$ManualCiDispatch = $null) {
    if ($CiRunId -le 0 -or $VerificationRunId -le 0) { throw 'Both trusted CI and verification execution IDs are required.' }
    if ($null -ne $Qualification -and $null -ne $ManualCiDispatch) {
        throw 'Release provenance cannot combine upstream Main validation qualification with manual CI dispatch.'
    }
    $record = [ordered]@{
        schemaVersion = 1
    }
    if ($null -ne $Qualification) {
        $q = $Qualification.qualification
        if (!$q -or $Qualification.candidate -cne $Plan.sourceSha -or
            [long]$Qualification.ciRunId -ne $CiRunId -or
            [long]$Qualification.validationRunId -ne $VerificationRunId -or
            $q.recordType -cne 'main-qualification' -or $q.authority -cne 'trusted-main-push' -or
            !$q.authoritative -or !$q.productionQualified) {
            throw 'Upstream qualification passed to New-ReleaseProvenance is unauthenticated or mismatched to the candidate.'
        }
        $record.kind = 'product-release'
    } elseif ($null -ne $ManualCiDispatch) {
        if ($ManualCiDispatch.source -cne 'manual-ci-dispatch' -or
            $ManualCiDispatch.authority -cne 'owner-manual-ci-dispatch' -or
            $ManualCiDispatch.workflowPath -cne '.github/workflows/release.yml' -or
            $ManualCiDispatch.ciWorkflowPath -cne '.github/workflows/ci.yml' -or
            $ManualCiDispatch.candidate -cne $Plan.sourceSha -or
            [long]$ManualCiDispatch.ciRunId -ne $CiRunId -or
            [int]$ManualCiDispatch.ciRunAttempt -lt 1 -or
            [long]$ManualCiDispatch.releaseRunId -ne $VerificationRunId -or
            [int]$ManualCiDispatch.releaseRunAttempt -lt 1 -or
            $VerificationRunId -eq $CiRunId -or
            $ManualCiDispatch.mainValidationRun -isnot [bool] -or $ManualCiDispatch.mainValidationRun) {
            throw 'Manual CI dispatch provenance passed to New-ReleaseProvenance is unauthenticated or mismatched to the candidate.'
        }
        $record.kind = 'product-release'
    }
    $record.sourceSha = $Plan.sourceSha
    $record.version = $Plan.version
    $record.tag = $Plan.tag
    $record.lastSourceSha = $Plan.lastSourceSha
    $record.lastTag = $Plan.lastTag
    $record.ciRunId = $CiRunId
    $record.verificationRunId = $VerificationRunId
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
    if ($null -ne $Qualification) {
        $q = $Qualification.qualification
        $record.upstreamQualification = [ordered]@{
            source = 'main-validation'
            qualificationVersion = $q.qualificationVersion
            recordType = $q.recordType
            authority = $q.authority
            workflowPath = $q.higherTierValidation.workflowPath
            validationRunId = [long]$q.higherTierValidation.runId
            validationRunAttempt = [int]$q.higherTierValidation.runAttempt
            ciRunId = [long]$q.lowerTierCi.runId
            ciRunAttempt = [int]$q.lowerTierCi.consumingAttempt
            ciContractVersion = $q.lowerTierCi.contractVersion
            ciHasReusedWorkers = [bool]$q.lowerTierCi.hasReusedWorkers
            higherTierGraphSelectionId = $q.higherTierGraph.selectionId
            higherTierGraphJobId = $q.higherTierGraph.jobId
            cohortId = $q.cohort.cohortId
            cohortSampleCount = [int]$q.cohort.sampleCount
            cohortExtended = [bool]$q.cohort.extended
            cohortTimingHealth = $q.cohort.timingHealth
            cohortComparisonState = $q.cohort.comparisonState
            cohortRecordPath = $q.cohort.recordPath
            cohortRecordCommit = $q.cohort.recordCommit
            cohortRecordSha256 = $q.cohort.recordSha256
            durableHistoryBranch = 'ci-health-data'
            qualificationPath = $Qualification.qualificationPath
            qualificationCommit = $Qualification.qualificationCommit
            qualificationPayloadSha256 = $Qualification.qualificationPayloadSha256
        }
    } elseif ($null -ne $ManualCiDispatch) {
        $record.manualCiDispatch = [ordered]@{
            source = 'manual-ci-dispatch'
            authority = 'owner-manual-ci-dispatch'
            workflowPath = '.github/workflows/release.yml'
            releaseRunId = [long]$ManualCiDispatch.releaseRunId
            releaseRunAttempt = [int]$ManualCiDispatch.releaseRunAttempt
            ciWorkflowPath = '.github/workflows/ci.yml'
            ciRunId = [long]$ManualCiDispatch.ciRunId
            ciRunAttempt = [int]$ManualCiDispatch.ciRunAttempt
            mainValidationRun = $false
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
    Assert-ReleaseUpstreamQualificationProvenance $provenance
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
