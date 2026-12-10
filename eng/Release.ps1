$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$ReleaseRepository = 'geevensingh/org-explorer'
$ReleaseManifestName = 'org-explorer-update.win-x64.json'
$ReleaseGitExe = (Get-Command git -CommandType Application | Select-Object -First 1).Source
foreach ($_dep in @('ReleaseSigning.ps1', 'ReleaseVersioning.ps1', 'CompatibilityContracts.ps1', 'ReleaseGates.ps1', 'ReleaseGitHub.ps1',
    'ReleaseArtifacts.ps1', 'ReleaseRenewal.ps1', 'MetadataRenewalContext.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($script:OrgExplorerLoadedScripts[$_dep] -cne $_depPath) { . $_depPath }
}

function Get-NextReleaseVersion([string]$InitialVersion, [string]$LastVersion) {
    Assert-ReleaseVersion $InitialVersion
    if (!$LastVersion) { return $InitialVersion }
    Assert-ReleaseVersion $LastVersion
    $parts = $LastVersion.Split('.')
    if ([int]$parts[2] -eq 999999999) { throw 'Patch version space exhausted; an owner-reviewed version policy change is required.' }
    return "$($parts[0]).$($parts[1]).$([int]$parts[2] + 1)"
}

function Test-ProductImpact([string[]]$Paths, [string[]]$ShippedResources) {
    foreach ($path in $Paths) {
        if ($path -cin $ShippedResources -or
            $path -cmatch '^(src/|assets/|schemas/|Directory\.(Build|Packages)\.|NuGet\.Config$|global\.json$|\.config/dotnet-tools\.json$|eng/(Package-Windows|Release[^/]*|CompatibilityContracts|Invoke-Release|MetadataRenewalContext|Invoke-MetadataRenewal)\.ps1$|\.github/workflows/release\.yml$)') { return $true }
        if ($path -cmatch '^(docs/|tests/|eng/|\.github/)' -or
            $path -cmatch '(^|/)(README|AGENTS|CLAUDE|GLOSSARY|LICENSE)(\.[^/]*)?$' -or
            $path -cin @('.gitignore', '.gitattributes', '.editorconfig')) { continue }
        # Unknown build inputs are conservative product changes, not silent exclusions.
        return $true
    }

    return $false
}

function Invoke-ReleaseGit([string]$Root, [string[]]$Arguments) {
    return Invoke-ReleaseGitLines -Root $Root -Arguments $Arguments `
        -FailureMessage 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
}

function Resolve-ShippedResourcesFromTree([string]$Root, [string[]]$Files, [Collections.IDictionary]$ProjectTexts) {
    foreach ($projectPath in @($Files | Where-Object { $_ -cmatch '^src/.+\.csproj$' })) {
        [xml]$project = [string]$ProjectTexts[$projectPath]
        $projectDirectory = [IO.Path]::GetDirectoryName((Join-Path $Root $projectPath))
        $properties = @{ MSBuildProjectDirectory = $projectDirectory; MSBuildThisFileDirectory = $projectDirectory + '\' }
        foreach ($property in $project.SelectNodes('//PropertyGroup/*')) { $properties[$property.LocalName] = $property.InnerText }
        foreach ($item in $project.SelectNodes('//Content[@Include or @Update] | //EmbeddedResource[@Include or @Update] | //None[(@CopyToPublishDirectory or @CopyToOutputDirectory) and (@Include or @Update)]')) {
            if ($item.LocalName -ne 'EmbeddedResource' -and
                $item.GetAttribute('CopyToPublishDirectory') -ceq 'Never' -and
                $item.GetAttribute('CopyToOutputDirectory') -cin @('', 'Never')) { continue }
            $include = if ($item.HasAttribute('Include')) { $item.GetAttribute('Include') } else { $item.GetAttribute('Update') }
            for ($pass = 0; $pass -lt 16 -and $include.Contains('$('); $pass++) {
                $previous = $include
                $include = [regex]::Replace($include, '\$\(([A-Za-z_][A-Za-z0-9_]*)\)', {
                    param($match)
                    if ($properties.ContainsKey($match.Groups[1].Value)) { return $properties[$match.Groups[1].Value] }
                    return $match.Value
                })
                if ($include -ceq $previous) { break }
            }
            if ($include.Contains('$(') -or $include.Contains('@(') -or $include.Contains('%(')) {
                throw 'Cannot classify a shipped MSBuild resource expression. Add explicit repository-relative resource inputs; never silently exclude shipped documentation.'
            }
            foreach ($part in $include.Split(';', [StringSplitOptions]::RemoveEmptyEntries)) {
                $absolute = [IO.Path]::GetFullPath($part, $projectDirectory)
                $relative = [IO.Path]::GetRelativePath($Root, $absolute).Replace('\', '/')
                if ($relative.StartsWith('../')) { throw 'Shipped resources outside the checkout cannot be classified reproducibly.' }
                foreach ($file in $Files) {
                    if ($file -clike $relative) { $file }
                }
            }
        }
    }
}

function Get-ShippedResources([string]$Root, [string]$Revision) {
    $files = @(Invoke-ReleaseGit $Root @('ls-tree', '-r', '--name-only', $Revision))
    $projectPaths = @($files | Where-Object { $_ -cmatch '^src/.+\.csproj$' })
    if ($projectPaths.Count -eq 0) { return @() }
    $specs = [string[]]@($projectPaths | ForEach-Object { "${Revision}:$_" })
    $entries = @(Read-ReleaseGitBatch -Root $Root -Specs $specs -MaxBytes 1048576 `
        -FailureMessage 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.')
    $projectTexts = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt $projectPaths.Count; $i++) {
        if ($entries[$i].missing -or $entries[$i].type -cne 'blob') {
            throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        }
        $projectTexts[$projectPaths[$i]] = $entries[$i].text
    }
    return @(Resolve-ShippedResourcesFromTree $Root $files $projectTexts)
}

function Test-ReleaseGitCommit([string]$Root, [string]$Revision) {
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { return $false }
    $null = & git -C $Root cat-file -e "${Revision}^{commit}" 2>$null
    return $LASTEXITCODE -eq 0
}

function Test-ReleaseShallowRepository([string]$Root) {
    $dotGit = Join-Path $Root '.git'
    if (Test-Path -LiteralPath $dotGit -PathType Container) {
        return (Test-Path -LiteralPath (Join-Path $dotGit 'shallow') -PathType Leaf)
    }
    return ((Invoke-ReleaseGit $Root @('rev-parse', '--is-shallow-repository')) -cne 'false')
}

function Get-ReleaseCheckoutState([string]$Root) {
    $lines = @(Invoke-ReleaseGit $Root @('status', '--porcelain=v2', '--branch'))
    $oidLine = @($lines | Where-Object { $_.StartsWith('# branch.oid ', [StringComparison]::Ordinal) })
    $head = if ($oidLine.Count -eq 1) { $oidLine[0].Substring('# branch.oid '.Length).Trim() } else { '' }
    if ($head -cnotmatch '^[0-9a-f]{40}\z') {
        $head = (Invoke-ReleaseGit $Root @('rev-parse', 'HEAD')).Trim()
    }
    $dirty = @($lines | Where-Object { ![string]::IsNullOrEmpty($_) -and !$_.StartsWith('# ', [StringComparison]::Ordinal) }).Count -gt 0
    return @{ revision = $head; dirty = $dirty }
}

function Get-MainlineRevisionOrder([string]$Root, [string]$MainRevision) {
    if ($MainRevision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Mainline ancestry verification requires an exact 40-character trusted main SHA.'
    }
    if (Test-ReleaseShallowRepository $Root) {
        throw 'Mainline ancestry verification requires complete history, not a shallow checkout. Fetch full history before planning or publication.'
    }
    $commits = $null
    try {
        $commits = @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', '--reverse', "${MainRevision}^{commit}", '--'))
    } catch {
        $originUrl = (& $ReleaseGitExe -C $Root remote get-url origin 2>$null)
        if ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($originUrl)) {
            $fetchArgs = if ($originUrl.Trim().StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) {
                @('-c', 'credential.helper=', '-c', 'credential.helper=!gh auth git-credential', 'fetch', '--quiet', 'origin', 'refs/heads/main:refs/remotes/origin/main')
            } else {
                @('fetch', '--quiet', 'origin', 'refs/heads/main:refs/remotes/origin/main')
            }
            $null = & $ReleaseGitExe -C $Root @fetchArgs 2>$null
        }
        if (!(Test-ReleaseGitCommit $Root $MainRevision)) {
            throw "Trusted main tip $MainRevision is unavailable in repository history; cannot establish first-parent mainline ancestry."
        }
        $commits = @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', '--reverse', $MainRevision, '--'))
    }
    if ($commits.Count -eq 0) {
        throw "Trusted main tip $MainRevision produced an empty first-parent mainline."
    }
    $order = @{}
    for ($i = 0; $i -lt $commits.Count; $i++) {
        $order[$commits[$i]] = $i
    }
    return [ordered]@{ mainRevision = $MainRevision; commits = $commits; order = $order }
}

function Assert-ReleaseMainlineOrder([string]$Root, [string]$Candidate, [string]$MainRevision, $LastRelease = $null) {
    if ($Candidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Mainline ancestry ordering requires an exact 40-character candidate revision.'
    }
    $mainline = Get-MainlineRevisionOrder -Root $Root -MainRevision $MainRevision
    if (!$mainline.order.ContainsKey($Candidate)) {
        throw "Candidate $Candidate is not on the first-parent mainline of trusted main ($MainRevision). Off-mainline, side-parent, or force-pushed candidates cannot publish."
    }
    $candidateIndex = $mainline.order[$Candidate]
    $lastIndex = -1
    if ($null -ne $LastRelease) {
        $lastSource = [string]$LastRelease.sourceSha
        $lastTag = [string]$LastRelease.tag
        if ($lastSource -cnotmatch '^[0-9a-f]{40}\z') {
            throw 'Last publication has invalid source provenance.'
        }
        if (!$mainline.order.ContainsKey($lastSource)) {
            throw "Last published app release $lastTag ($lastSource) is not on the first-parent mainline of trusted main ($MainRevision). Owner must reconcile release history."
        }
        $lastIndex = $mainline.order[$lastSource]
        if ($candidateIndex -lt $lastIndex) {
            throw "Refusing to roll back already-published newer product release $lastTag ($lastSource) with older candidate $Candidate."
        }
        if ($candidateIndex -eq $lastIndex) {
            throw "Refusing to replace already-published product release $lastTag ($lastSource) with the same candidate $Candidate; candidate must be strictly ahead on first-parent mainline."
        }
    }
    return [ordered]@{ mainRevision = $MainRevision; candidateIndex = $candidateIndex; lastIndex = $lastIndex }
}

function Get-ReleasePlan([string]$Root, [string]$Candidate, $LastRelease = $null, [string[]]$ReservedVersions = @(), [string]$MainRevision = '') {
    if ($Candidate -cnotmatch '^[0-9a-f]{40}$') { throw 'A release candidate must be an exact full source SHA.' }
    $desktopProjectRel = 'src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj'
    $lastSource = ''
    $lastTag = ''
    $lastVersion = ''
    $addedIntents = @()
    $changedContracts = @()
    if ($MainRevision) {
        $null = Assert-ReleaseMainlineOrder -Root $Root -Candidate $Candidate -MainRevision $MainRevision -LastRelease $LastRelease
    }

    if ($null -ne $LastRelease) {
        $lastSource = [string]$LastRelease.sourceSha
        $lastTag = [string]$LastRelease.tag
        $lastVersion = [string]$LastRelease.version
        if ($lastSource -cnotmatch '^[0-9a-f]{40}$' -or $lastTag -cne "v$lastVersion") { throw 'Last publication has invalid source/version provenance.' }
        if (!$MainRevision -and $Candidate -ceq $lastSource) {
            throw "Refusing to replace already-published product release $lastTag ($lastSource) with the same candidate $Candidate; candidate must be strictly ahead on first-parent mainline."
        }

        $reader = Open-ReleaseGitBatchReader -Root $Root
        $readerCompleted = $false
        try {
            $commitObjs = Read-ReleaseGitBatchObjects -Reader $reader -Specs @("${Candidate}^{commit}", "${lastSource}^{commit}")
            $candCommitObj = $commitObjs[0]
            $lastCommitObj = $commitObjs[1]
            if ($candCommitObj.missing -or $candCommitObj.type -cne 'commit') {
                throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
            }
            if ($lastCommitObj.missing -or $lastCommitObj.type -cne 'commit') {
                if (!$MainRevision) {
                    throw "Last published app release $lastTag ($lastSource) is not a first-parent mainline ancestor of candidate $Candidate."
                }
                throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
            }

            if (!$MainRevision) {
                $foundFirstParent = $false
                $curObj = $candCommitObj
                for ($hop = 0; $hop -lt 64; $hop++) {
                    if (@($curObj.parents).Count -eq 0) { break }
                    $firstParent = $curObj.parents[0]
                    if ($firstParent -ceq $lastSource) { $foundFirstParent = $true; break }
                    $curObj = (Read-ReleaseGitBatchObjects -Reader $reader -Specs @($firstParent))[0]
                    if ($curObj.missing -or $curObj.type -cne 'commit') { break }
                }
                if (!$foundFirstParent) {
                    $candidateMainline = @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', $Candidate, '--'))
                    if ($lastSource -cnotin $candidateMainline) {
                        if ($Candidate -cin @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', $lastSource, '--'))) {
                            throw "Refusing to roll back already-published newer product release $lastTag ($lastSource) with older candidate $Candidate."
                        }
                        throw "Last published app release $lastTag ($lastSource) is not a first-parent mainline ancestor of candidate $Candidate."
                    }
                }
            }

            $treeDiff = Compare-ReleaseGitTrees -Reader $reader -BaseTreeSpec "${lastSource}^{tree}" -HeadTreeSpec "${Candidate}^{tree}"
            $pathList = [Collections.Generic.List[string]]::new()
            $pathSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            $addedIntentPathList = [Collections.Generic.List[string]]::new()
            $manifestTouched = $false
            foreach ($entry in $treeDiff.diffEntries) {
                $relPath = $entry.path
                $pathList.Add($relPath)
                $null = $pathSet.Add($relPath)
                if ($entry.status -ceq 'A' -and $relPath.StartsWith($ReleaseIntentsDirectoryPrefix, [StringComparison]::Ordinal)) {
                    $addedIntentPathList.Add($relPath)
                }
                if ($relPath -ceq $CompatibilityContractsManifestRelativePath) {
                    $manifestTouched = $true
                }
            }
            $paths = [string[]]@($pathList.ToArray())
            $candidateFiles = $treeDiff.headFiles
            $lastFiles = $treeDiff.baseFiles

            $candCsprojs = @($candidateFiles | Where-Object { $_ -cmatch '^src/.+\.csproj$' })
            $lastCsprojs = @($lastFiles | Where-Object { $_ -cmatch '^src/.+\.csproj$' })
            $lastDiffCsprojs = @($lastCsprojs | Where-Object { $pathSet.Contains($_) })
            $sortedAddedIntents = [string[]]@($addedIntentPathList.ToArray())
            [Array]::Sort($sortedAddedIntents, [StringComparer]::Ordinal)
            foreach ($relPath in $sortedAddedIntents) {
                Assert-ReleaseIntentRelativePath -RelativePath $relPath
            }

            $hasCandManifestFile = $CompatibilityContractsManifestRelativePath -cin $candidateFiles
            $hasLastManifestFile = $CompatibilityContractsManifestRelativePath -cin $lastFiles
            $needLastManifest = $hasLastManifestFile -and ($manifestTouched -or $sortedAddedIntents.Count -gt 0)

            $batchSpecs = [Collections.Generic.List[string]]::new()
            $specIndex = [Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
            $addSpec = {
                param([string]$Spec)
                if (!$specIndex.ContainsKey($Spec)) {
                    $specIndex[$Spec] = $batchSpecs.Count
                    $batchSpecs.Add($Spec)
                }
            }
            & $addSpec "${Candidate}:$desktopProjectRel"
            foreach ($p in $candCsprojs) { & $addSpec "${Candidate}:$p" }
            foreach ($p in $lastDiffCsprojs) { & $addSpec "${lastSource}:$p" }
            if ($hasCandManifestFile) {
                & $addSpec "${Candidate}:$CompatibilityContractsManifestRelativePath"
                foreach ($srcRel in $CompatibilityContractSourceFiles) { & $addSpec "${Candidate}:$srcRel" }
            }
            if ($needLastManifest) { & $addSpec "${lastSource}:$CompatibilityContractsManifestRelativePath" }
            foreach ($p in $sortedAddedIntents) { & $addSpec "${Candidate}:$p" }

            $batch = Read-ReleaseGitBatchObjects -Reader $reader -Specs @($batchSpecs.ToArray()) -MaxBytes 1048576
            $readerCompleted = $true
            Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero `
                -FailureMessage 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        } finally {
            if (!$readerCompleted) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
        }
        $desktopEntry = $batch[$specIndex["${Candidate}:$desktopProjectRel"]]
        if ($desktopEntry.missing -or $desktopEntry.type -cne 'blob') {
            throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        }
        [xml]$project = $desktopEntry.text
        $initial = [string]$project.Project.PropertyGroup.Version

        $candProjMap = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        foreach ($p in $candCsprojs) {
            $e = $batch[$specIndex["${Candidate}:$p"]]
            if ($e.missing -or $e.type -cne 'blob') {
                throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
            }
            $candProjMap[$p] = $e.text
        }
        $lastProjMap = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        foreach ($p in $lastCsprojs) {
            if ($pathSet.Contains($p)) {
                $e = $batch[$specIndex["${lastSource}:$p"]]
                if ($e.missing -or $e.type -cne 'blob') {
                    throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
                }
                $lastProjMap[$p] = $e.text
            } else {
                $lastProjMap[$p] = $candProjMap[$p]
            }
        }
        $resources = @(Resolve-ShippedResourcesFromTree $Root $candidateFiles $candProjMap) +
            @(Resolve-ShippedResourcesFromTree $Root $lastFiles $lastProjMap)

        $candidateManifest = $null
        if ($hasCandManifestFile) {
            $candManEntry = $batch[$specIndex["${Candidate}:$CompatibilityContractsManifestRelativePath"]]
            if ($candManEntry.missing -or $candManEntry.type -cne 'blob') {
                throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$Candidate'."
            }
            $candidateManifest = Read-CompatibilityContractsManifest -Json $candManEntry.text
            $candContractTexts = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
            foreach ($srcRel in $CompatibilityContractSourceFiles) {
                $srcEntry = $batch[$specIndex["${Candidate}:$srcRel"]]
                if ($srcEntry.missing -or $srcEntry.type -cne 'blob') {
                    throw "Live Compatibility contract source file '$srcRel' is missing at revision '$Candidate'."
                }
                $candContractTexts[$srcRel] = $srcEntry.text
            }
            $candidateManifest = Assert-CompatibilityContracts -Root $Root -Revision $Candidate `
                -Manifest $candidateManifest -FileTexts $candContractTexts
        }
        $baseManifest = $null
        if ($needLastManifest) {
            $baseManEntry = $batch[$specIndex["${lastSource}:$CompatibilityContractsManifestRelativePath"]]
            if ($baseManEntry.missing -or $baseManEntry.type -cne 'blob') {
                throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$lastSource'."
            }
            $baseManifest = Read-CompatibilityContractsManifest -Json $baseManEntry.text
        }

        if ($sortedAddedIntents.Count -gt 0) {
            $allowedContractIds = Get-AllowedCompatibilityContractIds -BaseManifest $baseManifest -HeadManifest $candidateManifest
            $parsedAdded = [Collections.Generic.List[object]]::new()
            foreach ($relPath in $sortedAddedIntents) {
                $e = $batch[$specIndex["${Candidate}:$relPath"]]
                if ($e.missing -or $e.type -cne 'blob') {
                    throw "Cannot read Release intent '$relPath' at revision '$Candidate'."
                }
                $readArgs = @{ Json = $e.text; RelativePath = $relPath }
                if ($null -ne $allowedContractIds) { $readArgs.KnownContractIds = $allowedContractIds }
                $parsedAdded.Add((Read-ReleaseIntent @readArgs))
            }
            $addedIntents = @($parsedAdded.ToArray())
        }
        if ($manifestTouched) {
            $changedContracts = @(Compare-CompatibilityContractsManifests -BaseManifest $baseManifest -HeadManifest $candidateManifest `
                -BaseLabel $lastSource -HeadLabel $Candidate)
            Assert-CompatibilityContractCoverage -ChangedContracts $changedContracts -AddedIntents $addedIntents
        }
    } else {
        $reader = Open-ReleaseGitBatchReader -Root $Root
        $readerCompleted = $false
        try {
            $paths = Read-ReleaseGitTreePaths -Reader $reader -RootTreeSpec "${Candidate}^{tree}"
            $candCsprojs = @($paths | Where-Object { $_ -cmatch '^src/.+\.csproj$' })
            $hasCandManifestFile = $CompatibilityContractsManifestRelativePath -cin $paths
            $treeIntentPaths = @($paths | Where-Object { $_.StartsWith($ReleaseIntentsDirectoryPrefix, [StringComparison]::Ordinal) })
            [Array]::Sort($treeIntentPaths, [StringComparer]::Ordinal)
            foreach ($relPath in $treeIntentPaths) {
                Assert-ReleaseIntentRelativePath -RelativePath $relPath
            }

            $batchSpecs = [Collections.Generic.List[string]]::new()
            $specIndex = [Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
            $addSpec = {
                param([string]$Spec)
                if (!$specIndex.ContainsKey($Spec)) {
                    $specIndex[$Spec] = $batchSpecs.Count
                    $batchSpecs.Add($Spec)
                }
            }
            & $addSpec "${Candidate}:$desktopProjectRel"
            foreach ($p in $candCsprojs) { & $addSpec "${Candidate}:$p" }
            if ($hasCandManifestFile) {
                & $addSpec "${Candidate}:$CompatibilityContractsManifestRelativePath"
                foreach ($srcRel in $CompatibilityContractSourceFiles) { & $addSpec "${Candidate}:$srcRel" }
            }
            foreach ($p in $treeIntentPaths) { & $addSpec "${Candidate}:$p" }

            $batch = Read-ReleaseGitBatchObjects -Reader $reader -Specs @($batchSpecs.ToArray()) -MaxBytes 1048576

            $candidateManifest = $null
            if ($hasCandManifestFile) {
                $candManEntry = $batch[$specIndex["${Candidate}:$CompatibilityContractsManifestRelativePath"]]
                if ($candManEntry.missing -or $candManEntry.type -cne 'blob') {
                    throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$Candidate'."
                }
                $candidateManifest = Read-CompatibilityContractsManifest -Json $candManEntry.text
                $candContractTexts = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
                foreach ($srcRel in $CompatibilityContractSourceFiles) {
                    $srcEntry = $batch[$specIndex["${Candidate}:$srcRel"]]
                    if ($srcEntry.missing -or $srcEntry.type -cne 'blob') {
                        throw "Live Compatibility contract source file '$srcRel' is missing at revision '$Candidate'."
                    }
                    $candContractTexts[$srcRel] = $srcEntry.text
                }
                $candidateManifest = Assert-CompatibilityContracts -Root $Root -Revision $Candidate `
                    -Manifest $candidateManifest -FileTexts $candContractTexts
            }

            $currentContractIdSet = $null
            if ($null -ne $candidateManifest) {
                $currentContractIdSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                foreach ($id in $candidateManifest.contractIds) { $null = $currentContractIdSet.Add($id) }
            }
            $introManifestCache = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            if ($null -ne $candidateManifest) { $introManifestCache[$Candidate] = $candidateManifest }
            $introParentsCache = [Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
            $readCommitParents = {
                param([string]$CommitSha)
                if ($introParentsCache.ContainsKey($CommitSha)) { return $introParentsCache[$CommitSha] }
                $commitObj = (Read-ReleaseGitBatchObjects -Reader $reader -Specs @("${CommitSha}^{commit}"))[0]
                if ($commitObj.missing -or $commitObj.type -cne 'commit') {
                    throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
                }
                $parentArr = [string[]]@($commitObj.parents)
                $introParentsCache[$CommitSha] = $parentArr
                return $parentArr
            }
            $readManifestAtCommit = {
                param([string]$CommitSha)
                if ($introManifestCache.ContainsKey($CommitSha)) { return $introManifestCache[$CommitSha] }
                $objs = Read-ReleaseGitBatchObjects -Reader $reader -Specs @(
                    "${CommitSha}^{commit}",
                    "${CommitSha}:$CompatibilityContractsManifestRelativePath"
                ) -MaxBytes $CompatibilityContractsManifestMaxBytes
                if ($objs[0].missing -or $objs[0].type -cne 'commit') {
                    throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
                }
                $parsedMan = $null
                if (!$objs[1].missing) {
                    if ($objs[1].type -cne 'blob') {
                        throw "Cannot read '$CompatibilityContractsManifestRelativePath' as a blob at revision '$CommitSha'."
                    }
                    $parsedMan = Read-CompatibilityContractsManifest -Json $objs[1].text
                }
                $introManifestCache[$CommitSha] = $parsedMan
                return $parsedMan
            }
            $getAllowedIdsForCommit = {
                param([string]$CommitSha)
                $parents = @(& $readCommitParents $CommitSha)
                $headMan = & $readManifestAtCommit $CommitSha
                $parentMan = if ($parents.Count -gt 0) { & $readManifestAtCommit $parents[0] } else { $null }
                $ids = Get-AllowedCompatibilityContractIds -BaseManifest $parentMan -HeadManifest $headMan
                if ($null -eq $ids) { return $null }
                return ,([string[]]@($ids))
            }
            $testContractsInAllowed = {
                param([string[]]$ContractIds, [AllowNull()][string[]]$AllowedIds)
                if ($null -eq $AllowedIds) { return $true }
                $allowedSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                foreach ($a in $AllowedIds) { $null = $allowedSet.Add($a) }
                foreach ($cid in $ContractIds) {
                    if (!$allowedSet.Contains($cid)) { return $false }
                }
                return $true
            }

            foreach ($relPath in $treeIntentPaths) {
                $e = $batch[$specIndex["${Candidate}:$relPath"]]
                if ($e.missing -or $e.type -cne 'blob') {
                    throw "Cannot read Release intent '$relPath' at revision '$Candidate'."
                }
                $parsedIntent = Read-ReleaseIntent -Json $e.text -RelativePath $relPath
                if ($null -ne $currentContractIdSet -and (Test-ReleaseProperty $parsedIntent 'contracts') -and $null -ne $parsedIntent.contracts) {
                    $intentContracts = [string[]]@($parsedIntent.contracts)
                    $allInCurrent = $true
                    foreach ($cid in $intentContracts) {
                        if (!$currentContractIdSet.Contains($cid)) { $allInCurrent = $false; break }
                    }
                    if (!$allInCurrent) {
                        $introLines = @(Invoke-ReleaseGit $Root @(
                            'log', '-m', '--first-parent', '--diff-filter=A', '--no-renames', '-n', '1', '--format=%H', $Candidate, '--', $relPath
                        ))
                        $introCommit = if ($introLines.Count -gt 0) { $introLines[0].Trim() } else { '' }
                        if ($introCommit -cnotmatch '^[0-9a-f]{40}\z') {
                            throw "Cannot determine introduction commit for Release intent '$relPath' at revision '$Candidate'."
                        }
                        $allowedAtIntro = & $getAllowedIdsForCommit $introCommit
                        $curCommit = $introCommit
                        $validated = $false
                        $seenIntroCommits = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                        while ($seenIntroCommits.Add($curCommit)) {
                            $allowedAtCur = if ($curCommit -ceq $introCommit) { $allowedAtIntro } else { & $getAllowedIdsForCommit $curCommit }
                            if (& $testContractsInAllowed $intentContracts $allowedAtCur) {
                                $validated = $true
                                break
                            }
                            $curParents = @(& $readCommitParents $curCommit)
                            if ($curParents.Count -le 1) { break }
                            $nextIntro = ''
                            for ($pi = 1; $pi -lt $curParents.Count; $pi++) {
                                $sideLines = @(Invoke-ReleaseGit $Root @(
                                    'log', '-m', '--first-parent', '--diff-filter=A', '--no-renames', '-n', '1', '--format=%H', $curParents[$pi], '--', $relPath
                                ))
                                if ($sideLines.Count -gt 0 -and $sideLines[0].Trim() -cmatch '^[0-9a-f]{40}\z') {
                                    $nextIntro = $sideLines[0].Trim()
                                    break
                                }
                            }
                            if ([string]::IsNullOrEmpty($nextIntro)) { break }
                            $curCommit = $nextIntro
                        }
                        if (!$validated -and $null -ne $allowedAtIntro) {
                            Assert-ReleaseIntentKnownContracts -Intent $parsedIntent -KnownContractIds $allowedAtIntro
                        }
                    }
                }
            }

            $readerCompleted = $true
            Close-ReleaseGitBatchReader -Reader $reader -ThrowOnNonZero `
                -FailureMessage 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        } finally {
            if (!$readerCompleted) { Close-ReleaseGitBatchReader -Reader $reader -Abort }
        }
        $desktopEntry = $batch[$specIndex["${Candidate}:$desktopProjectRel"]]
        if ($desktopEntry.missing -or $desktopEntry.type -cne 'blob') {
            throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        }
        [xml]$project = $desktopEntry.text
        $initial = [string]$project.Project.PropertyGroup.Version

        $candProjMap = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        foreach ($p in $candCsprojs) {
            $e = $batch[$specIndex["${Candidate}:$p"]]
            if ($e.missing -or $e.type -cne 'blob') {
                throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
            }
            $candProjMap[$p] = $e.text
        }
        $resources = @(Resolve-ShippedResourcesFromTree $Root $paths $candProjMap)
    }
    $hasProductImpact = Test-ProductImpact $paths $resources
    $hasBumpIntent = @($addedIntents | Where-Object { $_.kind -cin @('minor', 'breaking', 'major') }).Count -gt 0
    $publish = $hasProductImpact -or $hasBumpIntent
    $versionDecision = Resolve-ReleaseVersionDecision -InitialVersion $initial -LastVersion $lastVersion `
        -Intents $addedIntents -ReservedVersions $ReservedVersions -ChangedContracts $changedContracts
    $version = $versionDecision.resolvedVersion
    $reason = if ($hasProductImpact) {
        'Unpublished product effect since the last successful publication.'
    } elseif ($hasBumpIntent) {
        'Unpublished release intent since the last successful publication.'
    } else {
        'No unpublished product effect.'
    }
    return [ordered]@{
        schemaVersion = 1; publish = $publish; sourceSha = $Candidate; lastSourceSha = $lastSource; lastTag = $lastTag
        version = $version; tag = "v$version"; changedPaths = $paths; versionDecision = $versionDecision
        reason = $reason
    }
}

function Write-ReleasePlanSummary(
    [System.Collections.IDictionary]$Plan,
    [string]$Path,
    [System.Collections.IDictionary]$UpstreamQualification = $null,
    [System.Collections.IDictionary]$ManualCiDispatch = $null
) {
    $repositoryUrl = "https://github.com/$ReleaseRepository"
    $hasVersionDecision = $Plan.Contains('versionDecision') -and $null -ne $Plan.versionDecision
    $versionDecision = if ($hasVersionDecision) { $Plan.versionDecision } else { $null }
    $decisionIntents = @(if ($hasVersionDecision -and (Test-ReleaseProperty $versionDecision 'intents') -and $null -ne $versionDecision.intents) {
        $versionDecision.intents
    })
    $summary = @(
        if ($Plan.publish) {
            '## Release planned - publication pending'
            ''
            if ($null -ne $ManualCiDispatch) {
                "Owner-dispatched trusted main CI is authenticated for this candidate (Main validation not run). Release **$($Plan.tag)** still requires packaging, signing, verification and publication. This plan is not confirmation of a published release."
            } else {
                "Upstream Main validation qualification is authenticated for this candidate. Release **$($Plan.tag)** still requires packaging, signing, verification and publication. This plan is not confirmation of a published release."
            }
        } else {
            '## No release published - expected no-op'
            ''
            'This is a successful no-op, not a publication failure.'
            ''
            "**$($Plan.lastTag) remains the current app release.** No shipped product inputs changed since that release."
            ''
            if ($null -ne $ManualCiDispatch) {
                '**Trusted main CI succeeded for this candidate (manual CI dispatch; Main validation not run); product packaging and publication were intentionally skipped.**'
            } else {
                '**Upstream Main validation qualification succeeded for this candidate; product packaging and publication were intentionally skipped.**'
            }
        }
        ''
        [System.Net.WebUtility]::HtmlEncode($Plan.reason)
        ''
        '| Comparison | Source |'
        '| --- | --- |'
        if ($Plan.lastTag) {
            "| Last published app | [$($Plan.lastTag)]($repositoryUrl/releases/tag/$($Plan.lastTag)) - [$($Plan.lastSourceSha)]($repositoryUrl/commit/$($Plan.lastSourceSha)) |"
        } else {
            '| Last published app | None (first product release) |'
        }
        "| Candidate | [$($Plan.sourceSha)]($repositoryUrl/commit/$($Plan.sourceSha)) |"
        if ($Plan.publish -and $hasVersionDecision) {
            $vdPrev = [string]$versionDecision.previousVersion
            $vdResolved = [string]$versionDecision.resolvedVersion
            $vdBump = [string]$versionDecision.bump
            $transition = if ($vdPrev) {
                "**$vdResolved** (``$vdBump`` from ``$vdPrev``)"
            } else {
                "**$vdResolved** (``$vdBump``)"
            }
            "| Version decision | $transition |"
        }
        if ($null -ne $UpstreamQualification) {
            "| Authoritative Main validation | [run $($UpstreamQualification.validationRunId) attempt $($UpstreamQualification.validationRunAttempt)]($repositoryUrl/actions/runs/$($UpstreamQualification.validationRunId)/attempts/$($UpstreamQualification.validationRunAttempt)) (CI run $($UpstreamQualification.ciRunId) attempt $($UpstreamQualification.ciRunAttempt)) |"
        } elseif ($null -ne $ManualCiDispatch) {
            "| Trusted main CI (manual dispatch) | [CI run $($ManualCiDispatch.ciRunId) attempt $($ManualCiDispatch.ciRunAttempt)]($repositoryUrl/actions/runs/$($ManualCiDispatch.ciRunId)/attempts/$($ManualCiDispatch.ciRunAttempt)) (release run $($ManualCiDispatch.releaseRunId) attempt $($ManualCiDispatch.releaseRunAttempt); Main validation not run) |"
        }
        if ($decisionIntents.Count -gt 0) {
            ''
            if ($Plan.publish) { '### Contributing Release intents' } else { '### Non-publishing Release intents' }
            ''
            foreach ($intent in $decisionIntents) {
                $parts = [Collections.Generic.List[string]]::new()
                $header = "$([string]$intent.path) [$([string]$intent.kind)]"
                if ((Test-ReleaseProperty $intent 'targetVersion') -and ![string]::IsNullOrEmpty([string]$intent.targetVersion)) {
                    $header += " target=$([string]$intent.targetVersion)"
                }
                $parts.Add($header)
                if ((Test-ReleaseProperty $intent 'summary') -and ![string]::IsNullOrEmpty([string]$intent.summary)) {
                    $parts.Add("summary: $([string]$intent.summary)")
                }
                if ((Test-ReleaseProperty $intent 'rationale') -and ![string]::IsNullOrEmpty([string]$intent.rationale)) {
                    $singleLineRationale = ([string]$intent.rationale) -replace '\r\n|\r|\n', ' '
                    $parts.Add("rationale: $singleLineRationale")
                }
                if ((Test-ReleaseProperty $intent 'contracts') -and @($intent.contracts).Count -gt 0) {
                    $parts.Add("contracts: $(@($intent.contracts) -join ', ')")
                }
                "<pre><code>$([System.Net.WebUtility]::HtmlEncode(($parts -join ' | ')))</code></pre>"
            }
        }
        ''
        '<details>'
        '<summary>Changed files since the last published app (all files for a first release)</summary>'
        ''
        if (@($Plan.changedPaths).Count -eq 0) {
            'None.'
        } else {
            foreach ($changedPath in $Plan.changedPaths) {
                "<pre><code>$([System.Net.WebUtility]::HtmlEncode($changedPath))</code></pre>"
            }
        }
        ''
        '</details>'
        ''
    )
    $summary -join "`n" | Add-Content -LiteralPath $Path -Encoding utf8
}
