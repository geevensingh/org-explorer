$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

function Invoke-ReleaseApi([string]$Endpoint, [string[]]$Arguments = @()) {
    $text = & gh api $Endpoint @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'GitHub release API failed. Publication remains incomplete; do not overwrite existing tags/assets to recover.' }
    if ($text) { return (($text -join "`n") | ConvertFrom-Json -Depth 30) }
}

function Assert-TrustedCi([string]$Candidate, [long]$CiRunId, [switch]$RequireCurrentLayout,
    [ValidateRange(1, [int]::MaxValue)][int]$RunAttempt, [scriptblock]$ReadApi) {
    if ($Candidate -cnotmatch '^[0-9a-f]{40}$' -or $CiRunId -le 0) { throw 'An exact candidate and successful trusted CI run ID are required.' }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $runPath = "repos/$ReleaseRepository/actions/runs/$CiRunId"
    if ($PSBoundParameters.ContainsKey('RunAttempt')) { $runPath += "/attempts/$RunAttempt" }
    $run = & $read $runPath $false
    if ($PSBoundParameters.ContainsKey('RunAttempt') -and $run.run_attempt -ne $RunAttempt) {
        throw 'Required CI evidence differs from the exact requested attempt.'
    }
    if ($run.id -ne $CiRunId -or $run.event -cne 'push' -or $run.head_branch -cne 'main' -or
        $run.head_sha -cne $Candidate -or $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
        $run.path -cne '.github/workflows/ci.yml' -or $run.head_repository.full_name -cne $ReleaseRepository) {
        throw 'Publication requires successful ci.yml push CI from this repository main at the exact candidate. PR/manual/fork runs cannot authorize production.'
    }
    $required = @('Core and view models', 'Real filesystem persistence',
        'Actual Windows desktop smoke (people)', 'Actual Windows desktop smoke (workspace)',
        'High-resolution Windows smoke (reading)', 'High-resolution Windows smoke (context)', 'CI')
    if (!$RequireCurrentLayout) {
        $source = & $read "repos/$ReleaseRepository/contents/.github/workflows/ci.yml?ref=$Candidate" $false
        if ($source.type -cne 'file' -or $source.path -cne '.github/workflows/ci.yml' -or
            $source.sha -cnotmatch '^[0-9a-f]{40}\z') { throw 'Cannot authenticate the CI layout at the exact original product source.' }
        # Immutable historical workflow blobs, never a fallback inferred from missing jobs.
        $original = @('Core and view models', 'Real filesystem persistence', 'Actual Windows desktop smoke')
        switch -CaseSensitive ($source.sha) {
            { $_ -cin @('959f172a7a495274b15dd95598930d6ca17c8084', '2e07763102c4fd4187d6ea1f4094120e5efd0fc2') } {
                $required = @($original) + 'CI'
            }
            { $_ -cin @('299ed12a0c9513ec6740bd4300df7466a6399d05', '044330069aa2c0e80f663aad6816dc6795a54865',
                    'a8070b98ddb256dbf6dfd8880c0ededfe9cdb369') } {
                $required = @($original) + @('High-resolution Windows smoke', 'CI')
            }
        }
    }
    $pages = & $read "$runPath/jobs?per_page=100" $true
    $jobs = @($pages | ForEach-Object { $_.jobs })
    $nativeNames = @($required | Where-Object { $_ -match '^(Actual Windows desktop smoke|High-resolution Windows smoke)' })
    $nativeJobs = @($jobs | Where-Object { $_.name -match '^(Actual Windows desktop smoke|High-resolution Windows smoke)' })
    if ($nativeJobs.Count -ne $nativeNames.Count -or
        (Compare-Object @($nativeNames | Sort-Object) @($nativeJobs.name | Sort-Object) -CaseSensitive)) {
        throw 'Required CI desktop layout differs from the candidate policy. Missing, duplicate, unexpected or mixed partitions are not approval.'
    }
    foreach ($name in $required) {
        $matches = @($jobs | Where-Object { $_.name -ceq $name })
        if ($matches.Count -ne 1 -or $matches[0].status -cne 'completed' -or $matches[0].conclusion -cne 'success') {
            throw "Required CI lane did not succeed: $name. Missing/skipped/cancelled/timed-out work is not approval."
        }
    }
}

function Assert-TrustedMainCi([string]$Candidate, [long]$CiRunId) {
    Assert-TrustedCi -Candidate $Candidate -CiRunId $CiRunId -RequireCurrentLayout
    $head = Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/heads/main"
    if ($head.object.sha -cne $Candidate) { throw 'Main moved past this candidate. This older build must not publish or replace latest; wait for successful CI of the new main.' }
}

function Get-ReleasePublicationState {
    $pages = Invoke-ReleaseApi "repos/$ReleaseRepository/releases" @('--paginate', '--slurp')
    $published = @($pages | ForEach-Object { $_ } | Where-Object { !$_.draft -and !$_.prerelease })
    if ($published.Count -eq 0) { return $null }
    $ordered = @($published | Sort-Object @{ Expression = { [DateTimeOffset]$_.published_at }; Descending = $true },
        @{ Expression = { $_.id }; Descending = $true })
    $latest = $ordered[0]
    $products = @($ordered | Where-Object { $_.tag_name -cmatch '^v(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z' })
    if ($products.Count -eq 0) { throw 'Public metadata has no recognized original app release. Owner must reconcile provenance; no guessed baseline is allowed.' }
    $productRelease = $products[0]
    $product = Get-PublishedReleaseProvenance $productRelease
    if ($product.tag -cne $productRelease.tag_name -or
        ($product.PSObject.Properties.Name -contains 'kind' -and $product.kind -cne 'product-release')) { throw 'App release has invalid product provenance.' }
    $publication = $product
    if ($latest.tag_name -cne $productRelease.tag_name) {
        $publication = Get-PublishedReleaseProvenance $latest
        $original = @($productRelease.assets | Where-Object name -CEQ 'release-provenance.json')[0]
        if ($latest.tag_name -cnotmatch ('^metadata-' + [regex]::Escape($product.tag) + '-' + $publication.verificationRunId + '-[1-9][0-9]*\z') -or
            $publication.kind -cne 'metadata-renewal' -or $publication.publicationTag -cne $latest.tag_name -or
            $publication.sourceSha -cne $product.sourceSha -or $publication.version -cne $product.version -or
            $publication.tag -cne $product.tag -or $publication.ciRunId -ne $product.ciRunId -or
            $publication.originalReleaseId -ne $productRelease.id -or
            $publication.originalProvenanceSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
            "sha256:$($publication.originalProvenanceSha256)" -cne $original.digest -or
            $publication.controllerSha -cnotmatch '^[0-9a-f]{40}\z' -or $publication.controllerCiRunId -le 0) { throw 'Metadata publication does not reference the exact original app/provenance.' }
        if (Test-ReleaseProperty $publication 'originalQualification') {
            Assert-RenewalOriginalQualificationProvenance -OriginalQualification $publication.originalQualification -Product $product
        }
    }
    return @{ product = $product; productRelease = $productRelease; publication = $publication; publicationRelease = $latest }
}

function Get-PublishedReleaseProvenance($Release) {
    $assets = @($Release.assets | Where-Object { $_.name -ceq 'release-provenance.json' })
    if ($assets.Count -ne 1) { throw 'Last published release lacks unique release-provenance.json. Owner must reconcile legacy publication before automation proceeds.' }
    $provenance = Invoke-ReleaseApi "repos/$ReleaseRepository/releases/assets/$($assets[0].id)" @('-H', 'Accept: application/octet-stream')
    if ($provenance.schemaVersion -ne 1 -or $provenance.sourceSha -cnotmatch '^[0-9a-f]{40}$' -or
        $provenance.tag -cne "v$($provenance.version)" -or
        $provenance.ciRunId -le 0 -or $provenance.verificationRunId -le 0) { throw 'Last publication provenance is invalid.' }
    Assert-ReleaseUpstreamQualificationProvenance $provenance
    Assert-ReleaseVersionDecisionProvenance $provenance
    if ((Test-ReleaseProperty $provenance 'kind') -and $provenance.kind -ceq 'metadata-renewal' -and
        (Test-ReleaseProperty $provenance 'originalQualification')) {
        Assert-RenewalOriginalQualificationProvenance -OriginalQualification $provenance.originalQualification
    }
    Assert-ReleaseVersion $provenance.version
    $tag = Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/tags/$($Release.tag_name)"
    if ($tag.object.type -cne 'commit' -or $tag.object.sha -cne $provenance.sourceSha) { throw 'Published tag and recorded exact source disagree.' }
    return $provenance
}

function Get-LastSuccessfulRelease {
    $state = Get-ReleasePublicationState
    if ($null -ne $state) { return $state.product }
}

function Get-ReservedReleaseVersions {
    $pages = Invoke-ReleaseApi "repos/$ReleaseRepository/git/matching-refs/tags/v" @('--paginate', '--slurp')
    foreach ($reference in @($pages | ForEach-Object { $_ })) {
        if ($reference.ref -cmatch '^refs/tags/v((0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8}))$') { $Matches[1] }
    }
}

function Invoke-ReleaseWriteApi([string]$Endpoint, [string]$Method, $Body) {
    $directory = Join-Path $PSScriptRoot '..\.artifacts\release-requests'
    New-Item $directory -ItemType Directory -Force | Out-Null
    $path = Join-Path $directory ([guid]::NewGuid().ToString('N') + '.json')
    try {
        $Body | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $path -Encoding utf8NoBOM
        return Invoke-ReleaseApi $Endpoint @('--method', $Method, '--input', $path)
    } finally { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
}

function Assert-UnchangedReleaseBaseline($Plan) {
    $last = Get-LastSuccessfulRelease
    $source = if ($null -eq $last) { '' } else { $last.sourceSha }
    $tag = if ($null -eq $last) { '' } else { $last.tag }
    if ($source -cne $Plan.lastSourceSha -or $tag -cne $Plan.lastTag) { throw 'Another publication changed the comparison baseline. Replan from successful main CI; never replace it with an older build.' }
}

function Format-ReleaseSubject([string]$Subject, [string]$SourceSha) {
    if ([string]::IsNullOrWhiteSpace($Subject) -or $Subject -match '[\p{Cc}\u0085\u2028\u2029]') {
        throw "Unusable source commit subject for $SourceSha. Publication stopped before tag or draft creation."
    }
    # A padded code span preserves literal text, including GitHub mentions/emoji and embedded backticks.
    $delimiter = '`'
    foreach ($ticks in [regex]::Matches($Subject, '`+')) {
        if ($ticks.Length -ge $delimiter.Length) { $delimiter = '`' * ($ticks.Length + 1) }
    }
    return "$delimiter $Subject $delimiter"
}

function Assert-ReleasePlanVersionDecisionAgreement($Plan, $Provenance) {
    $planHasVd = Test-ReleaseProperty $Plan 'versionDecision'
    $provHasVd = Test-ReleaseProperty $Provenance 'versionDecision'
    if ($planHasVd -ne $provHasVd) {
        throw 'Packaged versionDecision provenance disagrees with the authorized release plan.'
    }
    if (!$planHasVd) { return }
    if ($null -eq $Plan.versionDecision) {
        throw 'Release plan versionDecision cannot be null.'
    }
    $lastTagVal = if ($null -eq $Plan.lastTag) { '' } else { [string]$Plan.lastTag }
    Assert-ReleaseVersionDecisionFields -Record $Plan.versionDecision `
        -ExpectedResolvedVersion ([string]$Plan.version) `
        -ExpectedLastTag $lastTagVal `
        -ErrorMessage 'Release plan versionDecision is invalid or mismatched.'
    if ((Get-CanonicalJsonSha256Lower $Provenance.versionDecision) -cne (Get-CanonicalJsonSha256Lower $Plan.versionDecision)) {
        throw 'Packaged versionDecision provenance differs from the authorized release plan.'
    }
}

function Format-ReleaseHighlights($VersionDecision) {
    if ($null -eq $VersionDecision -or !(Test-ReleaseProperty $VersionDecision 'bump') -or
        $VersionDecision.bump -cnotin @('minor', 'major')) {
        return @()
    }
    $bullets = [Collections.Generic.List[string]]::new()
    foreach ($intent in @($VersionDecision.intents)) {
        if ($null -eq $intent -or !(Test-ReleaseProperty $intent 'kind')) { continue }
        if ($intent.kind -cnotin @('minor', 'breaking', 'major')) { continue }
        $intentPath = if (Test-ReleaseProperty $intent 'path') { [string]$intent.path } else { '<release-intent>' }
        $intentSummary = if (Test-ReleaseProperty $intent 'summary') { [string]$intent.summary } else { '' }
        $formatted = Format-ReleaseSubject $intentSummary $intentPath
        $bullets.Add("- $formatted")
    }
    if ($bullets.Count -eq 0) {
        throw "Release bump '$($VersionDecision.bump)' requires at least one contributing bump-bearing Release intent for Release highlights."
    }
    return @(
        '## Release highlights'
        ''
        "**Release version:** ``v$($VersionDecision.previousVersion)`` -> ``v$($VersionDecision.resolvedVersion)`` (``$($VersionDecision.bump)``)"
        ''
    ) + @($bullets.ToArray()) + @('')
}

function Publish-Release {
    [CmdletBinding(DefaultParameterSetName = 'MainValidation')]
    param(
        $Plan,
        [string]$ReleaseDirectory,
        [long]$CiRunId,
        [Security.Cryptography.ECDsa]$Key,
        [string]$KeyId,
        [string]$Root = (Split-Path $PSScriptRoot -Parent),
        [Parameter(Mandatory, ParameterSetName = 'MainValidation')][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory, ParameterSetName = 'MainValidation')][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [Parameter(Mandatory, ParameterSetName = 'ManualCiDispatch')][switch]$ManualCiDispatch,
        [Parameter(Mandatory, ParameterSetName = 'ManualCiDispatch')][ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt,
        [Parameter(Mandatory, ParameterSetName = 'ManualCiDispatch')][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [Parameter(Mandatory, ParameterSetName = 'ManualCiDispatch')][ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt,
        [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
        [switch]$AllowLocalFixture,
        [scriptblock]$ReadApi
    )
    if (!$Plan.publish -or $Plan.tag -cne "v$($Plan.version)") { throw 'This plan does not authorize an app publication.' }
    Assert-ReleaseInventory -ReleaseDirectory $ReleaseDirectory -Version $Plan.version -Key $Key -KeyId $KeyId
    $provenance = Get-Content (Join-Path $ReleaseDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
    $isManual = $PSCmdlet.ParameterSetName -ceq 'ManualCiDispatch'
    $uq = $null
    $mc = $null
    if ($isManual) {
        if ($provenance.sourceSha -cne $Plan.sourceSha -or $provenance.ciRunId -ne $CiRunId -or
            $provenance.verificationRunId -ne $ReleaseRunId -or
            !($provenance.PSObject.Properties.Name -ccontains 'manualCiDispatch') -or
            ($provenance.PSObject.Properties.Name -ccontains 'upstreamQualification')) {
            throw 'Packaged source, CI, or manual CI dispatch provenance does not match the authorized candidate.'
        }
        $mc = $provenance.manualCiDispatch
        if ($mc.ciRunId -ne $CiRunId -or $mc.ciRunAttempt -ne $CiRunAttempt -or
            $mc.releaseRunId -ne $ReleaseRunId -or $mc.releaseRunAttempt -ne $ReleaseRunAttempt) {
            throw 'Packaged manual CI dispatch provenance differs from the triggering release execution.'
        }
    } else {
        if ($provenance.sourceSha -cne $Plan.sourceSha -or $provenance.ciRunId -ne $CiRunId -or
            $provenance.verificationRunId -ne $ValidationRunId -or
            !($provenance.PSObject.Properties.Name -ccontains 'upstreamQualification') -or
            ($provenance.PSObject.Properties.Name -ccontains 'manualCiDispatch')) {
            throw 'Packaged source, CI, or upstream Main validation qualification provenance does not match the authorized candidate.'
        }
        $uq = $provenance.upstreamQualification
        if ($uq.validationRunId -ne $ValidationRunId -or $uq.validationRunAttempt -ne $ValidationRunAttempt -or
            $uq.ciRunId -ne $CiRunId) {
            throw 'Packaged upstream Main validation provenance differs from the triggering validation execution.'
        }
    }
    Assert-ReleasePlanVersionDecisionAgreement -Plan $Plan -Provenance $provenance
    try {
        $subject = (Invoke-ReleaseGit $Root @('show', '-s', '--encoding=UTF-8', '--format=%s', $Plan.sourceSha, '--')) -join "`n"
    } catch { throw "Cannot resolve source commit subject for $($Plan.sourceSha). Publication stopped before tag or draft creation: $_" }
    $subject = Format-ReleaseSubject $subject $Plan.sourceSha
    try {
        if (Test-ReleaseShallowRepository $Root) {
            throw 'Release descriptions require complete history, not a shallow checkout. Fetch full history before publication.'
        }
        $range = $Plan.sourceSha
        if ($Plan.lastSourceSha) {
            $mainline = @(Invoke-ReleaseGit $Root @('rev-list', '--first-parent', $Plan.sourceSha, '--'))
            if ($Plan.lastSourceSha -cnotin $mainline) {
                throw 'The last successful app source is not on the candidate first-parent mainline. Reconcile the release history; do not guess a range.'
            }
            $range = "$($Plan.lastSourceSha)..$($Plan.sourceSha)"
        }
        $commits = @(Invoke-ReleaseGit $Root @('log', '--first-parent', '--reverse', '--encoding=UTF-8',
            '--format=%H%x00%s', $range, '--'))
    } catch { throw "Cannot resolve changes since the last successful release. Publication stopped before tag or draft creation: $_" }
    if ($commits.Count -eq 0) { throw 'No mainline changes in the authorized release range. Publication stopped before tag or draft creation.' }
    $repositoryUrl = "https://github.com/$ReleaseRepository"
    $highlightLines = @(if (Test-ReleaseProperty $Plan 'versionDecision') { Format-ReleaseHighlights $Plan.versionDecision })
    $description = ($highlightLines + @(
        '## Changes since the last successful release'
        ''
        if ($Plan.lastSourceSha) {
            "Since [$($Plan.lastTag)]($repositoryUrl/releases/tag/$($Plan.lastTag)). [Full comparison]($repositoryUrl/compare/$($Plan.lastSourceSha)...$($Plan.sourceSha))."
        } else {
            'First product release; no previous successful app release.'
        }
        ''
        foreach ($commit in $commits) {
            if ($commit -cnotmatch '^(?<sha>[0-9a-f]{40})\x00(?<subject>.*)\z') {
                throw 'Unusable mainline commit record. Publication stopped before tag or draft creation.'
            }
            $sha = $Matches.sha
            $changeSubject = Format-ReleaseSubject $Matches.subject $sha
            "- [$($sha.Substring(0, 7))]($repositoryUrl/commit/$sha) $changeSubject"
        }
        ''
        '## Technical provenance'
        ''
        "Source commit: $subject"
    )) -join "`n"
    $provenanceFooter = if ($isManual) {
        "Exact source: $($Plan.sourceSha). Trusted main CI: $CiRunId (attempt $CiRunAttempt). Owner-dispatched release run: $ReleaseRunId (attempt $ReleaseRunAttempt; Main validation not run). See release-provenance.json for manual CI dispatch provenance and immutable asset hashes. Project-key authenticated updates; not Windows publisher signing."
    } else {
        "Exact source: $($Plan.sourceSha). Trusted CI: $CiRunId (attempt $($uq.ciRunAttempt)). Authoritative Main validation qualification: $($uq.validationRunId) (attempt $($uq.validationRunAttempt); cohort $($uq.cohortId)). See release-provenance.json for durable qualification and immutable asset hashes. Project-key authenticated updates; not Windows publisher signing."
    }
    Publish-VerifiedReleaseDraft -PublicationTag $Plan.tag -SourceSha $Plan.sourceSha -Name "Org explorer $($Plan.version)" `
        -Body "$description`n`n$provenanceFooter" `
        -ReleaseDirectory $ReleaseDirectory -BeforePromotion {
            Assert-ReleaseInventory -ReleaseDirectory $ReleaseDirectory -Version $Plan.version -Key $Key -KeyId $KeyId
            $liveProvenance = Get-Content (Join-Path $ReleaseDirectory 'release-provenance.json') -Raw | ConvertFrom-Json
            Assert-ReleasePlanVersionDecisionAgreement -Plan $Plan -Provenance $liveProvenance
            $currentLast = Get-LastSuccessfulRelease
            $currentSource = if ($null -eq $currentLast) { '' } else { $currentLast.sourceSha }
            $currentTag = if ($null -eq $currentLast) { '' } else { $currentLast.tag }
            $mainHead = (Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/heads/main").object.sha
            $null = Assert-ReleaseMainlineOrder -Root $Root -Candidate $Plan.sourceSha -MainRevision $mainHead -LastRelease $currentLast
            if ($currentSource -cne $Plan.lastSourceSha -or $currentTag -cne $Plan.lastTag) {
                throw 'Another publication changed the comparison baseline. Replan from authoritative Main validation or trusted main CI; never replace it with an older build.'
            }
            if ($isManual) {
                $manualArgs = @{
                    CiRunId = $CiRunId
                    CiRunAttempt = $CiRunAttempt
                    Candidate = $Plan.sourceSha
                    ReleaseRunId = $ReleaseRunId
                    ReleaseRunAttempt = $ReleaseRunAttempt
                }
                if ($ReadApi) { $manualArgs.ReadApi = $ReadApi }
                $liveManual = Assert-ReleaseManualCiQualification @manualArgs
                if ($liveManual.candidate -cne $Plan.sourceSha -or
                    $liveManual.ciRunId -ne $mc.ciRunId -or
                    $liveManual.ciRunAttempt -ne $mc.ciRunAttempt) {
                    throw 'Authenticated live main CI run changed or disagrees with packaged release-provenance.json.'
                }
            } else {
                $qualArgs = @{
                    Candidate = $Plan.sourceSha
                    ValidationRunId = $ValidationRunId
                    ValidationRunAttempt = $ValidationRunAttempt
                    SourceDirectory = $Root
                    HistoryRemote = $HistoryRemote
                    AllowLocalFixture = [bool]$AllowLocalFixture
                }
                if ($ReadApi) { $qualArgs.ReadApi = $ReadApi }
                $liveQualification = Assert-ReleaseUpstreamQualification @qualArgs
                if ($liveQualification.ciRunId -ne $CiRunId -or
                    $liveQualification.qualificationPayloadSha256 -cne $uq.qualificationPayloadSha256 -or
                    $liveQualification.qualificationCommit -cne $uq.qualificationCommit) {
                    throw 'Authenticated durable upstream qualification changed or disagrees with packaged release-provenance.json.'
                }
            }
        }
}

function Publish-VerifiedReleaseDraft(
    [string]$PublicationTag, [string]$SourceSha, [string]$Name, [string]$Body, [string]$ReleaseDirectory, [scriptblock]$BeforePromotion
) {
    & $BeforePromotion
    # Creation is deliberately non-idempotent: a collision requires owner recovery, never a force update.
    $null = Invoke-ReleaseWriteApi "repos/$ReleaseRepository/git/refs" POST @{ ref = "refs/tags/$PublicationTag"; sha = $SourceSha }
    $release = Invoke-ReleaseWriteApi "repos/$ReleaseRepository/releases" POST @{
        tag_name = $PublicationTag; target_commitish = $SourceSha; name = $Name; body = $Body
        draft = $true; prerelease = $false; make_latest = 'false'
    }
    $inventory = @(Get-ReleaseInventory $ReleaseDirectory)
    $paths = @($inventory | ForEach-Object { Join-Path $ReleaseDirectory $_.fileName })
    & gh release upload $PublicationTag @paths --repo $ReleaseRepository
    if ($LASTEXITCODE -ne 0) { throw 'Release asset upload failed. The draft stays unpublished. Owner must reconcile the draft/tag; no assets are overwritten automatically.' }
    $uploaded = Invoke-ReleaseApi "repos/$ReleaseRepository/releases/$($release.id)"
    if (!$uploaded.draft -or $uploaded.tag_name -cne $PublicationTag -or @($uploaded.assets).Count -ne $inventory.Count) { throw 'Draft upload inventory is incomplete or changed.' }
    foreach ($item in $inventory) {
        $asset = @($uploaded.assets | Where-Object { $_.name -ceq $item.fileName })
        if ($asset.Count -ne 1 -or $asset[0].size -ne $item.size -or $asset[0].digest -cne "sha256:$($item.sha256)") {
            throw 'GitHub uploaded asset length/SHA256 differs or is unavailable. Leave the draft unpublished; do not waive digest verification.'
        }
    }
    & $BeforePromotion
    $tag = Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/tags/$PublicationTag"
    if ($tag.object.type -cne 'commit' -or $tag.object.sha -cne $SourceSha) { throw 'Candidate tag changed before publication.' }
    $published = Invoke-ReleaseWriteApi "repos/$ReleaseRepository/releases/$($release.id)" PATCH @{ draft = $false; make_latest = 'true' }
    if ($published.draft -or $published.prerelease -or $published.tag_name -cne $PublicationTag) { throw 'GitHub did not confirm the requested publication.' }
    Write-Host "Published $PublicationTag from exact source $SourceSha."
}
