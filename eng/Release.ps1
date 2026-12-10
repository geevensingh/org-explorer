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

function Assert-ReleaseVersion([string]$Version) {
    if ($Version -cnotmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z') {
        throw 'Release versions must be canonical stable major.minor.patch, each component at most 999999999.'
    }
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
    $start = [Diagnostics.ProcessStartInfo]::new($ReleaseGitExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $true)
    foreach ($argument in @('-C', $Root) + $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    try {
        $process.WaitForExit()
        $global:LASTEXITCODE = $process.ExitCode
        $result = $output.GetAwaiter().GetResult()
        $errorOutput = $errors.GetAwaiter().GetResult()
        if ($errorOutput) { [Console]::Error.Write($errorOutput) }
        if ($process.ExitCode -ne 0) {
            throw 'Cannot establish release source history. Fetch full history and tags; do not guess a comparison baseline.'
        }
        if ($result.Length) {
            $lines = @($result -split '\r\n|\n|\r')
            if ($lines[-1] -ceq '') { return $lines[0..($lines.Count - 2)] }
            return $lines
        }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Get-ShippedResources([string]$Root, [string]$Revision) {
    $files = @(Invoke-ReleaseGit $Root @('ls-tree', '-r', '--name-only', $Revision))
    foreach ($projectPath in @($files | Where-Object { $_ -cmatch '^src/.+\.csproj$' })) {
        [xml]$project = (Invoke-ReleaseGit $Root @('show', "${Revision}:$projectPath")) -join "`n"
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
                foreach ($file in $files) {
                    if ($file -clike $relative) { $file }
                }
            }
        }
    }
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
    [xml]$project = (Invoke-ReleaseGit $Root @('show', "${Candidate}:src/OrgExplorer.Desktop/OrgExplorer.Desktop.csproj")) -join "`n"
    $initial = [string]$project.Project.PropertyGroup.Version
    $lastSource = ''
    $lastTag = ''
    $lastVersion = ''
    $resources = @(Get-ShippedResources $Root $Candidate)
    $addedIntents = @()
    $changedContracts = @()
    if ($MainRevision) {
        $null = Assert-ReleaseMainlineOrder -Root $Root -Candidate $Candidate -MainRevision $MainRevision -LastRelease $LastRelease
    }
    $candidateManifest = Read-CompatibilityContractsManifest -Root $Root -Revision $Candidate -AllowMissing
    $hasCandidateManifest = ($null -ne $candidateManifest)
    $knownContractIds = if ($hasCandidateManifest) { $candidateManifest.contractIds } else { $null }
    if ($null -ne $LastRelease) {
        $lastSource = [string]$LastRelease.sourceSha
        $lastTag = [string]$LastRelease.tag
        $lastVersion = [string]$LastRelease.version
        if ($lastSource -cnotmatch '^[0-9a-f]{40}$' -or $lastTag -cne "v$lastVersion") { throw 'Last publication has invalid source/version provenance.' }
        if (!$MainRevision) {
            if ($Candidate -ceq $lastSource) {
                throw "Refusing to replace already-published product release $lastTag ($lastSource) with the same candidate $Candidate; candidate must be strictly ahead on first-parent mainline."
            }
            $candidateMainline = @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', $Candidate, '--'))
            if ($lastSource -cnotin $candidateMainline) {
                if ((Test-ReleaseGitCommit $Root $lastSource) -and ($Candidate -cin @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', $lastSource, '--')))) {
                    throw "Refusing to roll back already-published newer product release $lastTag ($lastSource) with older candidate $Candidate."
                }
                throw "Last published app release $lastTag ($lastSource) is not a first-parent mainline ancestor of candidate $Candidate."
            }
        }
        $paths = @(Invoke-ReleaseGit $Root @('diff', '--name-only', '--no-renames', $lastSource, $Candidate))
        $resources += @(Get-ShippedResources $Root $lastSource)
        if (@($paths | Where-Object {
            $_.StartsWith('eng/release-intents/', [StringComparison]::Ordinal) -or
            $_.StartsWith('"eng/release-intents/', [StringComparison]::Ordinal)
        }).Count -gt 0) {
            $addedIntentArgs = @{ Root = $Root; BaseRevision = $lastSource; HeadRevision = $Candidate }
            if ($hasCandidateManifest) { $addedIntentArgs.KnownContractIds = $knownContractIds }
            $addedIntents = @(Get-AddedReleaseIntents @addedIntentArgs)
        }
        if ($CompatibilityContractsManifestRelativePath -cin $paths) {
            $changedContracts = @(Get-CompatibilityContractDiff -Root $Root -BaseRevision $lastSource -HeadRevision $Candidate)
            Assert-CompatibilityContractCoverage -ChangedContracts $changedContracts -AddedIntents $addedIntents
        }
    } else {
        $paths = @(Invoke-ReleaseGit $Root @('ls-tree', '-r', '--name-only', $Candidate))
        if (@($paths | Where-Object {
            $_.StartsWith('eng/release-intents/', [StringComparison]::Ordinal) -or
            $_.StartsWith('"eng/release-intents/', [StringComparison]::Ordinal)
        }).Count -gt 0) {
            $treeIntentArgs = @{ Root = $Root; Revision = $Candidate }
            if ($hasCandidateManifest) { $treeIntentArgs.KnownContractIds = $knownContractIds }
            $null = Assert-ReleaseIntentsInTree @treeIntentArgs
        }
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
    $decisionIntents = @(if ($hasVersionDecision -and (Test-ReleaseIntentProperty $versionDecision 'intents') -and $null -ne $versionDecision.intents) {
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
                if ((Test-ReleaseIntentProperty $intent 'targetVersion') -and ![string]::IsNullOrEmpty([string]$intent.targetVersion)) {
                    $header += " target=$([string]$intent.targetVersion)"
                }
                $parts.Add($header)
                if ((Test-ReleaseIntentProperty $intent 'summary') -and ![string]::IsNullOrEmpty([string]$intent.summary)) {
                    $parts.Add("summary: $([string]$intent.summary)")
                }
                if ((Test-ReleaseIntentProperty $intent 'rationale') -and ![string]::IsNullOrEmpty([string]$intent.rationale)) {
                    $singleLineRationale = ([string]$intent.rationale) -replace '\r\n|\r|\n', ' '
                    $parts.Add("rationale: $singleLineRationale")
                }
                if ((Test-ReleaseIntentProperty $intent 'contracts') -and @($intent.contracts).Count -gt 0) {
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
