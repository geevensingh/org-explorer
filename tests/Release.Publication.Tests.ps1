$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"

$fixture = Join-Path $PSScriptRoot ("..\.test-workspaces\rp-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$history = "$fixture-h"
New-Item $fixture, $history -ItemType Directory -Force | Out-Null
git -C $history init --quiet -b main
$candidateMessage = 'Ship café *bold* _notes_ [link](https://example.invalid) `code` ``ticks`` <b> & &#65; \ #64 @owner'
$storageMessage = 'Make Workspace saves durable (#119) `notes` @owner'
foreach ($message in @('Previously released source', 'Turnkey reporting (#115)', $storageMessage,
    "$candidateMessage`n`nPrivate candidate body must not enter the description.",
    'Adjacent newer revision must not enter the description')) {
    git -C $history -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet --allow-empty -m $message
    if ($LASTEXITCODE -ne 0) { throw 'Publication source fixture commit failed.' }
}
$newerSource = (git -C $history rev-parse HEAD).Trim()
$candidate = (git -C $history rev-parse HEAD~1).Trim()
$storageSource = (git -C $history rev-parse HEAD~2).Trim()
$startupSource = (git -C $history rev-parse HEAD~3).Trim()
$previousSource = (git -C $history rev-parse HEAD~4).Trim()

$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Release accepted $Reason."
}

$jobNames = @(
    'Core and view models', 'Real filesystem persistence',
    'Release, packaging, and repo contracts', 'Desktop XAML and layout',
    'Desktop smoke (profile)', 'Desktop smoke (notes-search)',
    'Desktop smoke (lifecycle-updates)', 'Desktop smoke (responsive)', 'CI'
)
$ciRun = @{
    id = 420; run_attempt = 2; event = 'push'; head_branch = 'main'; head_sha = $candidate
    conclusion = 'success'; status = 'completed'; path = '.github/workflows/ci.yml'
    repository = @{ full_name = 'geevensingh/org-explorer' }
    head_repository = @{ full_name = 'geevensingh/org-explorer' }
}
$ciLatest = $ciRun.Clone()
$ciJobs = @($jobNames | ForEach-Object { @{ name = $_; status = 'completed'; conclusion = 'success' } })
$relRun = @{
    id = 780; run_attempt = 1; event = 'workflow_run'; head_branch = 'main'; head_sha = $newerSource
    conclusion = $null; status = 'in_progress'; path = '.github/workflows/release.yml'
    repository = @{ full_name = 'geevensingh/org-explorer' }
    head_repository = @{ full_name = 'geevensingh/org-explorer' }
}
function New-LiveRelScaleJobs([switch]$ScaleSkipped, [switch]$ScaleAbsent) {
    $jobs = @(
        @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
        @{ name = 'publish'; status = 'in_progress'; conclusion = $null }
    )
    if ($ScaleSkipped) {
        if (!$ScaleAbsent) { $jobs += @{ name = 'scale'; status = 'completed'; conclusion = 'skipped' } }
    } else {
        $jobs += @(
            @{ name = 'scale / Higher-tier reporting graph'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Non-UI 10K performance'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / UI 10K scale (prefix)'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / UI 10K scale (tail)'; status = 'completed'; conclusion = 'success' }
        )
    }
    return $jobs
}
$relJobs = @(New-LiveRelScaleJobs)
$main = $candidate
$effects = [Collections.Generic.List[string]]::new()
$releases = @()
$reservedRefs = @()
$assetResponses = @{}
$remoteAssets = @()
$draft = $false
$failUpload = $false
$moveMainTargetOnUpload = $null
$publishNewerOnUpload = $false
$failLiveCiOnUpload = $false
$failScaleOnUpload = $false
$badDigest = $false
$missingRemoteAsset = $false
$currentTag = 'v0.1.0'
$uploadDirectory = $null
$createdBody = $null
$customTagTargets = @{}

function gh {
    $arguments = @($args)
    $global:LASTEXITCODE = 0
    if ($arguments[0] -eq 'release' -and $arguments[1] -eq 'upload') {
        if ($script:failUpload) { $global:LASTEXITCODE = 1; return }
        $script:effects.Add('upload')
        if ($script:moveMainTargetOnUpload) { $script:main = $script:moveMainTargetOnUpload }
        if ($script:publishNewerOnUpload) {
            $script:releases = @($script:releases) + @(@{
                id = 555; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'
                tag_name = 'v0.1.1'; assets = @(@{ name = 'release-provenance.json'; id = 55 })
            })
        }
        if ($script:failLiveCiOnUpload) {
            $script:ciLatest.run_attempt = 3
            $script:ciLatest.conclusion = 'failure'
        }
        if ($script:failScaleOnUpload) {
            $script:relJobs = @($script:relJobs | ForEach-Object {
                if ($_.name -ceq 'scale / UI 10K scale (tail)') { @{ name = $_.name; status = 'completed'; conclusion = 'failure' } } else { $_ }
            })
        }
        $directory = if ($script:uploadDirectory) { $script:uploadDirectory } else { $fixture }
        $script:remoteAssets = @(Get-ChildItem $directory -File | ForEach-Object {
            @{ name = $_.Name; size = $_.Length; digest = 'sha256:' + (Get-FileHash $_.FullName).Hash.ToLowerInvariant() }
        })
        if ($script:badDigest) { $script:remoteAssets[0].digest = $null }
        if ($script:missingRemoteAsset) { $script:remoteAssets = @($script:remoteAssets | Select-Object -Skip 1) }
        return
    }
    if ($arguments[0] -ne 'api') { throw 'Unexpected fake GitHub operation.' }
    $endpoint = [string]$arguments[1]
    $methodIndex = [Array]::IndexOf($arguments, '--method')
    $method = if ($methodIndex -ge 0) { $arguments[$methodIndex + 1] } else { 'GET' }
    switch -Regex ($endpoint) {
        '/git/matching-refs/tags/v$' { ConvertTo-Json -InputObject @(@($script:reservedRefs)) -Depth 10 -Compress; return }
        '/actions/runs/420$' { $script:ciLatest | ConvertTo-Json -Depth 10 -Compress; return }
        '/actions/runs/420/attempts/2$' { $script:ciRun | ConvertTo-Json -Depth 10 -Compress; return }
        '/actions/runs/420(/attempts/2)?/jobs\?per_page=100$' {
            if ($arguments -cnotcontains '--paginate' -or $arguments -cnotcontains '--slurp') {
                throw 'CI validation must inspect every jobs page.'
            }
            ConvertTo-Json -InputObject @(@{ jobs = @($script:ciJobs) }) -Depth 10 -Compress; return
        }
        '/actions/runs/780$' { $script:relRun | ConvertTo-Json -Depth 10 -Compress; return }
        '/actions/runs/780/attempts/([1-9][0-9]*)/jobs\?per_page=100$' {
            if ($arguments -cnotcontains '--paginate' -or $arguments -cnotcontains '--slurp') {
                throw 'Release scale validation must inspect every jobs page.'
            }
            if ([int]$Matches[1] -ne [int]$script:relRun.run_attempt) {
                throw "Requested release attempt $($Matches[1]) does not match active attempt $($script:relRun.run_attempt)."
            }
            ConvertTo-Json -InputObject @(@{ jobs = @($script:relJobs) }) -Depth 10 -Compress; return
        }
        '/git/ref/heads/main$' { @{ object = @{ sha = $script:main } } | ConvertTo-Json -Compress; return }
        '/git/ref/tags/(.+)$' {
            $tagName = $Matches[1]
            if ($script:customTagTargets.ContainsKey($tagName)) {
                @{ object = @{ sha = $script:customTagTargets[$tagName]; type = 'commit' } } | ConvertTo-Json -Compress; return
            }
            if ($tagName -ceq 'v0.0.9') { @{ object = @{ sha = $previousSource; type = 'commit' } } | ConvertTo-Json -Compress; return }
            if ($tagName -ceq 'v0.1.1') { @{ object = @{ sha = $newerSource; type = 'commit' } } | ConvertTo-Json -Compress; return }
            @{ object = @{ sha = $candidate; type = 'commit' } } | ConvertTo-Json -Compress; return
        }
        '/git/refs$' {
            Assert ($method -eq 'POST') 'Tags must be created, never force-updated.'
            $script:effects.Add('tag'); '{"object":{}}'; return
        }
        '/releases/assets/([0-9]+)$' {
            $assetId = [int]$Matches[1]
            if ($script:assetResponses.ContainsKey($assetId)) { return $script:assetResponses[$assetId] }
            throw "Missing fake asset response: $assetId"
        }
        '/releases$' {
            if ($method -eq 'POST') {
                $inputPath = $arguments[[Array]::IndexOf($arguments, '--input') + 1]
                $body = Get-Content $inputPath -Raw | ConvertFrom-Json
                Assert ($body.draft -and !$body.prerelease -and $body.make_latest -ceq 'false') 'Releases must start as non-latest drafts.'
                $script:currentTag = $body.tag_name
                $script:createdBody = [string]$body.body
                $script:draft = $true
                $script:effects.Add('draft')
                @{ id = 99; draft = $true; tag_name = $body.tag_name; assets = @() } | ConvertTo-Json -Compress; return
            }
            ConvertTo-Json -InputObject @(@($script:releases)) -Depth 12 -Compress; return
        }
        '/releases/99$' {
            if ($method -eq 'PATCH') {
                $inputPath = $arguments[[Array]::IndexOf($arguments, '--input') + 1]
                $body = Get-Content $inputPath -Raw | ConvertFrom-Json
                Assert (!$body.draft -and $body.make_latest -ceq 'true') 'Only verified drafts may promote to latest.'
                $script:draft = $false
                $script:effects.Add('publish')
            }
            @{ id = 99; draft = $script:draft; prerelease = $false; tag_name = $script:currentTag; assets = $script:remoteAssets } |
                ConvertTo-Json -Depth 10 -Compress; return
        }
        default { throw "Unexpected fake GitHub endpoint: $endpoint" }
    }
}

$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
function New-PackageDir([string]$Dir, [string]$Version) {
    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    $pkgName = "geevensingh.OrgExplorer-$Version-full.nupkg"
    [IO.File]::WriteAllBytes((Join-Path $Dir $pkgName), [Text.Encoding]::UTF8.GetBytes("pkg-$Version"))
    [IO.File]::WriteAllBytes((Join-Path $Dir 'geevensingh.OrgExplorer-win-Setup.exe'), [Text.Encoding]::UTF8.GetBytes('setup'))
    [IO.File]::WriteAllBytes((Join-Path $Dir 'geevensingh.OrgExplorer-win-Portable.zip'), [Text.Encoding]::UTF8.GetBytes('portable'))
    $pkgPath = Join-Path $Dir $pkgName
    $pkgSize = (Get-Item $pkgPath).Length
    $sha256 = (Get-FileHash $pkgPath -Algorithm SHA256).Hash
    $sha1 = (Get-FileHash $pkgPath -Algorithm SHA1).Hash
    @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Type = 'Full'; Version = $Version; FileName = $pkgName; Size = $pkgSize; SHA256 = $sha256; SHA1 = $sha1 }) } |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Dir 'releases.win.json') -Encoding utf8NoBOM
    @(
        @{ Type = 'Installer'; RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe' },
        @{ Type = 'Full'; RelativeFileName = $pkgName },
        @{ Type = 'Portable'; RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip' }
    ) | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Dir 'assets.win.json') -Encoding utf8NoBOM
    "$sha1 $pkgName $pkgSize" | Set-Content (Join-Path $Dir 'RELEASES') -Encoding utf8NoBOM
    $artifacts = @(Get-ReleaseInventory $Dir)
    @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = $Version; platform = 'win-x64'; channel = 'win'; artifacts = $artifacts } |
        ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Dir 'package-metadata.json') -Encoding utf8NoBOM
    $null = New-SignedReleaseManifest -ReleaseDirectory $Dir -Version $Version -Key $key -KeyId 'prod-key'
}

try {
    # 1. Read-only prior-baseline tolerance in Get-PublishedReleaseProvenance (manualCiDispatch & upstreamQualification accepted ONLY for baseline reads)
    $script:assetResponses[10] = @{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $previousSource; version = '0.1.24'; tag = 'v0.1.24'
        ciRunId = 100; verificationRunId = 200
        manualCiDispatch = @{ source = 'manual-ci-dispatch'; releaseRunId = 200; ciRunId = 100 }
    } | ConvertTo-Json -Depth 8 -Compress
    $script:customTagTargets['v0.1.24'] = $previousSource
    $script:releases = @(@{ id = 10; draft = $false; prerelease = $false; published_at = '2026-12-14T00:00:00Z'; tag_name = 'v0.1.24'; assets = @(@{ id = 10; name = 'release-provenance.json' }) })
    $baselineManual = Get-LastSuccessfulRelease
    Assert ($baselineManual.tag -ceq 'v0.1.24' -and $baselineManual.sourceSha -ceq $previousSource) 'Get-LastSuccessfulRelease must tolerate legacy manualCiDispatch baseline (e.g. v0.1.24).'

    $script:assetResponses[11] = @{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $previousSource; version = '0.1.22'; tag = 'v0.1.22'
        ciRunId = 101; verificationRunId = 201
        upstreamQualification = @{ source = 'main-validation'; validationRunId = 201; ciRunId = 101 }
    } | ConvertTo-Json -Depth 8 -Compress
    $script:customTagTargets['v0.1.22'] = $previousSource
    $script:releases = @(@{ id = 11; draft = $false; prerelease = $false; published_at = '2026-12-12T00:00:00Z'; tag_name = 'v0.1.22'; assets = @(@{ id = 11; name = 'release-provenance.json' }) })
    $baselineUpstream = Get-LastSuccessfulRelease
    Assert ($baselineUpstream.tag -ceq 'v0.1.22' -and $baselineUpstream.sourceSha -ceq $previousSource) 'Get-LastSuccessfulRelease must tolerate legacy upstreamQualification baseline.'

    # Combined legacy fields must fail closed even on baseline read!
    $script:assetResponses[12] = @{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $previousSource; version = '0.1.22'; tag = 'v0.1.22'
        ciRunId = 101; verificationRunId = 201
        manualCiDispatch = @{ source = 'manual-ci-dispatch' }
        upstreamQualification = @{ source = 'main-validation' }
    } | ConvertTo-Json -Depth 8 -Compress
    $script:releases = @(@{ id = 12; draft = $false; prerelease = $false; published_at = '2026-12-12T00:00:00Z'; tag_name = 'v0.1.22'; assets = @(@{ id = 12; name = 'release-provenance.json' }) })
    Rejects { $null = Get-LastSuccessfulRelease } 'combined legacy manualCiDispatch + upstreamQualification baseline'

    # 2. Single-schema New-ReleaseProvenance + Assert-ReleaseInventory + Publish-Release (automatic workflow_run)
    $script:assetResponses[7] = @{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $previousSource; version = '0.0.9'; tag = 'v0.0.9'
        ciRunId = 10; ciRunAttempt = 1; verificationRunId = 20; verificationRunAttempt = 1
        triggerEvent = 'workflow_run'; scaleVerified = $true
    } | ConvertTo-Json -Depth 8 -Compress
    $script:assetResponses[55] = @{
        schemaVersion = 1; kind = 'product-release'; sourceSha = $newerSource; version = '0.1.1'; tag = 'v0.1.1'
        ciRunId = 421; ciRunAttempt = 1; verificationRunId = 781; verificationRunAttempt = 1
        triggerEvent = 'workflow_run'; scaleVerified = $true
    } | ConvertTo-Json -Depth 8 -Compress
    $script:releases = @(@{ id = 7; draft = $false; prerelease = $false; published_at = '2026-11-01T00:00:00Z'; tag_name = 'v0.0.9'; assets = @(@{ id = 7; name = 'release-provenance.json' }) })

    New-PackageDir $fixture '0.1.0'
    $plan = @{
        publish = $true; version = '0.1.0'; tag = 'v0.1.0'; sourceSha = $candidate
        lastSourceSha = $previousSource; lastTag = 'v0.0.9'; changedPaths = @('src/a.cs')
        reason = 'Unpublished product effect.'
        versionDecision = [ordered]@{
            previousVersion = '0.0.9'; resolvedVersion = '0.1.0'; bump = 'minor'
            intents = @([ordered]@{
                path = 'eng/release-intents/2026-12-15-feature.json'; kind = 'minor'
                summary = 'Add unified scale summary'; rationale = 'New user-visible workflow capability.'
            })
            changedContracts = @()
        }
    }
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -CiRunAttempt 2 `
        -VerificationRunId 780 -VerificationRunAttempt 1 -TriggerEvent 'workflow_run' -ScaleVerified $true
    Assert-ReleaseInventory -ReleaseDirectory $fixture -Version '0.1.0' -Key $key -KeyId 'prod-key'
    $prov = Get-Content (Join-Path $fixture 'release-provenance.json') -Raw | ConvertFrom-Json
    Assert ($prov.kind -ceq 'product-release' -and $prov.ciRunId -eq 420 -and $prov.ciRunAttempt -eq 2 -and
        $prov.verificationRunId -eq 780 -and $prov.verificationRunAttempt -eq 1 -and
        $prov.triggerEvent -ceq 'workflow_run' -and $prov.scaleVerified -and
        !($prov.PSObject.Properties.Name -ccontains 'hotfixReason') -and
        !($prov.PSObject.Properties.Name -ccontains 'upstreamQualification') -and
        !($prov.PSObject.Properties.Name -ccontains 'manualCiDispatch')) `
        'New-ReleaseProvenance did not emit clean single-schema product-release provenance.'

    # Reject legacy fields injected into new publication provenance!
    $provPath = Join-Path $fixture 'release-provenance.json'
    $savedProv = Get-Content $provPath -Raw
    foreach ($legacyField in @('manualCiDispatch', 'upstreamQualification')) {
        $tampered = $savedProv | ConvertFrom-Json
        $tampered | Add-Member -NotePropertyName $legacyField -NotePropertyValue @{ source = 'legacy' }
        $tampered | ConvertTo-Json -Depth 10 | Set-Content $provPath -Encoding utf8NoBOM
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version '0.1.0' -Key $key -KeyId 'prod-key' } "new publication carrying legacy $legacyField"
    }
    $savedProv | Set-Content $provPath -Encoding utf8NoBOM

    # Successful automatic workflow_run publication
    $script:effects.Clear()
    $script:uploadDirectory = $fixture
    Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_run' -ScaleVerified $true `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Publication did not follow tag->draft->upload->publish order.'
    Assert ($script:createdBody.Contains('## Release highlights') -and $script:createdBody.Contains('Add unified scale summary') -and
        $script:createdBody.Contains('10,000-Person scale verified') -and
        !$script:createdBody.Contains('Private candidate body') -and
        !$script:createdBody.Contains('Adjacent newer revision')) `
        'Automatic release body lost highlights, honest scale provenance, or commit range isolation.'

    # Main advancing strictly ahead during upload (rapid merge) still succeeds when baseline is unchanged!
    $script:effects.Clear()
    $script:moveMainTargetOnUpload = $newerSource
    Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_run' -ScaleVerified $true `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Valid mainline advance during upload must not abort in-flight publication.'
    $script:moveMainTargetOnUpload = $null
    $script:main = $candidate

    # Re-run failed jobs (attempt 2): GitHub Actions carries over passing scale jobs in /attempts/2/jobs!
    $script:effects.Clear()
    $script:relRun.run_attempt = 2
    $attempt2Dir = "$fixture-attempt2"
    New-PackageDir $attempt2Dir '0.1.0'
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $attempt2Dir -CiRunId 420 -CiRunAttempt 2 `
        -VerificationRunId 780 -VerificationRunAttempt 2 -TriggerEvent 'workflow_run' -ScaleVerified $true
    $script:uploadDirectory = $attempt2Dir
    Publish-Release -Plan $plan -ReleaseDirectory $attempt2Dir -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 2 -TriggerEvent 'workflow_run' -ScaleVerified $true `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Attempt 2 rerun with carried-over passing scale jobs must publish cleanly.'
    $script:relRun.run_attempt = 1
    $script:uploadDirectory = $fixture

    # 2b. Scheduled catch-up publication (triggerEvent: schedule, scaleVerified: true)
    $schedDir = "$fixture-schedule"
    New-PackageDir $schedDir '0.1.0'
    $script:relRun.event = 'schedule'
    $script:relJobs = @(New-LiveRelScaleJobs)
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $schedDir -CiRunId 420 -CiRunAttempt 2 `
        -VerificationRunId 780 -VerificationRunAttempt 1 -TriggerEvent 'schedule' -ScaleVerified $true
    Assert-ReleaseInventory -ReleaseDirectory $schedDir -Version '0.1.0' -Key $key -KeyId 'prod-key'
    $schedProv = Get-Content (Join-Path $schedDir 'release-provenance.json') -Raw | ConvertFrom-Json
    Assert ($schedProv.triggerEvent -ceq 'schedule' -and $schedProv.scaleVerified -and
        !($schedProv.PSObject.Properties.Name -ccontains 'hotfixReason')) `
        'Scheduled catch-up provenance must record triggerEvent=schedule and scaleVerified=true.'
    $script:effects.Clear()
    $script:uploadDirectory = $schedDir
    Publish-Release -Plan $plan -ReleaseDirectory $schedDir -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'schedule' -ScaleVerified $true `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Scheduled catch-up publication failed.'
    Rejects {
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory "$fixture-schedule-bad" -CiRunId 420 -CiRunAttempt 2 `
            -VerificationRunId 780 -VerificationRunAttempt 1 -TriggerEvent 'schedule' -ScaleVerified $false -HotfixReason 'Not allowed'
    } 'schedule provenance with scaleVerified=false'

    # 3. Emergency hotfix workflow_dispatch publication (scaleVerified: false + hotfixReason)
    $hotfixDir = "$fixture-hotfix"
    New-PackageDir $hotfixDir '0.1.0'
    $script:relRun.event = 'workflow_dispatch'
    $script:relJobs = @(New-LiveRelScaleJobs -ScaleSkipped)
    $hotfixReason = 'Emergency fix for `crash` on startup (#999)'
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $hotfixDir -CiRunId 420 -CiRunAttempt 2 `
        -VerificationRunId 780 -VerificationRunAttempt 1 -TriggerEvent 'workflow_dispatch' `
        -ScaleVerified $false -HotfixReason $hotfixReason
    Assert-ReleaseInventory -ReleaseDirectory $hotfixDir -Version '0.1.0' -Key $key -KeyId 'prod-key'
    $hotfixProv = Get-Content (Join-Path $hotfixDir 'release-provenance.json') -Raw | ConvertFrom-Json
    Assert (!$hotfixProv.scaleVerified -and $hotfixProv.hotfixReason -ceq $hotfixReason -and
        $hotfixProv.triggerEvent -ceq 'workflow_dispatch') 'Hotfix provenance must record scaleVerified=false and exact hotfixReason.'

    $script:effects.Clear()
    $script:uploadDirectory = $hotfixDir
    Publish-Release -Plan $plan -ReleaseDirectory $hotfixDir -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' `
        -ScaleVerified $false -HotfixReason $hotfixReason `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Hotfix bypass publication failed.'
    Assert ($script:createdBody.Contains('scaleVerified: false') -and
        $script:createdBody.Contains('Emergency fix for `crash` on startup (#999)')) `
        'Hotfix GitHub Release body must record scaleVerified: false and escaped hotfixReason.'

    # Hotfix bypass also succeeds when scale jobs are completely absent, and rejects unexpected passing scale jobs!
    $script:effects.Clear()
    $script:relJobs = @(New-LiveRelScaleJobs -ScaleSkipped -ScaleAbsent)
    Publish-Release -Plan $plan -ReleaseDirectory $hotfixDir -CiRunId 420 -CiRunAttempt 2 `
        -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' `
        -ScaleVerified $false -HotfixReason $hotfixReason `
        -Key $key -KeyId 'prod-key' -Root $history
    Assert (($script:effects -join ',') -ceq 'tag,draft,upload,publish') 'Hotfix bypass with absent scale jobs failed.'

    $script:effects.Clear()
    $script:relJobs = @(New-LiveRelScaleJobs)
    Rejects {
        Publish-Release -Plan $plan -ReleaseDirectory $hotfixDir -CiRunId 420 -CiRunAttempt 2 `
            -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' `
            -ScaleVerified $false -HotfixReason $hotfixReason `
            -Key $key -KeyId 'prod-key' -Root $history
    } 'hotfix bypass with unexpected passing scale jobs'
    Assert ($script:effects.Count -eq 0) 'Rejected hotfix bypass with unexpected scale jobs must not create tags or drafts.'

    # Fail closed on upload failure, missing digest, baseline change during upload, live CI failure, and missing/failed scale jobs!
    $script:relRun.event = 'workflow_run'
    $script:relJobs = @(New-LiveRelScaleJobs)
    $script:uploadDirectory = $fixture
    foreach ($failCase in @(
        @{ name = 'upload-failure'; expectEffects = 'tag,draft'; expectError = 'upload failed'; set = { $script:failUpload = $true }; reset = { $script:failUpload = $false } },
        @{ name = 'missing-digest'; expectEffects = 'tag,draft,upload'; expectError = 'digest'; set = { $script:badDigest = $true }; reset = { $script:badDigest = $false } },
        @{ name = 'missing-asset'; expectEffects = 'tag,draft,upload'; expectError = 'inventory is incomplete'; set = { $script:missingRemoteAsset = $true }; reset = { $script:missingRemoteAsset = $false } },
        @{ name = 'baseline-drift'; expectEffects = 'tag,draft,upload'; expectError = 'Refusing to roll back'; set = { $script:publishNewerOnUpload = $true; $script:moveMainTargetOnUpload = $newerSource }; reset = { $script:publishNewerOnUpload = $false; $script:moveMainTargetOnUpload = $null; $script:main = $candidate; $script:releases = @($script:releases | Where-Object { $_.id -ne 555 }) } },
        @{ name = 'live-ci-failed'; expectEffects = 'tag,draft,upload'; expectError = 'CI'; set = { $script:failLiveCiOnUpload = $true }; reset = { $script:failLiveCiOnUpload = $false; $script:ciLatest.run_attempt = 2; $script:ciLatest.conclusion = 'success' } },
        @{ name = 'missing-scale-job'; expectEffects = ''; expectError = 'scale / UI 10K scale (prefix)'; set = { $script:relJobs = @($script:relJobs | Where-Object { $_.name -cne 'scale / UI 10K scale (prefix)' }) }; reset = { $script:relJobs = @(New-LiveRelScaleJobs) } },
        @{ name = 'failed-scale-job'; expectEffects = ''; expectError = 'scale / Higher-tier reporting graph'; set = { $script:relJobs = @($script:relJobs | ForEach-Object { if ($_.name -ceq 'scale / Higher-tier reporting graph') { @{ name = $_.name; status = 'completed'; conclusion = 'failure' } } else { $_ } }) }; reset = { $script:relJobs = @(New-LiveRelScaleJobs) } },
        @{ name = 'scale-failed-before-promotion'; expectEffects = 'tag,draft,upload'; expectError = 'scale / UI 10K scale (tail)'; set = { $script:failScaleOnUpload = $true }; reset = { $script:failScaleOnUpload = $false; $script:relJobs = @(New-LiveRelScaleJobs) } }
    )) {
        $script:effects.Clear()
        & $failCase.set
        try {
            $errMsg = $null
            try {
                Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -CiRunAttempt 2 `
                    -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_run' -ScaleVerified $true `
                    -Key $key -KeyId 'prod-key' -Root $history
            } catch { $errMsg = $_.Exception.Message }
            Assert ($null -ne $errMsg) "Release accepted $($failCase.name)."
            Assert ($errMsg.IndexOf($failCase.expectError, [StringComparison]::OrdinalIgnoreCase) -ge 0) "Failure $($failCase.name) hit unexpected error '$errMsg' (expected '$($failCase.expectError)')."
            Assert (($script:effects -join ',') -ceq $failCase.expectEffects) "Failure $($failCase.name) stopped at unexpected stage '$($script:effects -join ',')' (expected '$($failCase.expectEffects)')."
            Assert ($script:effects -cnotcontains 'publish') "Failed case $($failCase.name) promoted draft."
        } finally { & $failCase.reset }
    }

    # 4. Write-ReleasePlanSummary checks
    $sumAuto = Join-Path $fixture 'summary-auto.md'
    Write-ReleasePlanSummary -Plan $plan -Path $sumAuto -Qualification @{
        triggerEvent = 'workflow_run'; ciRunId = 420; ciRunAttempt = 2; releaseRunId = 780; releaseRunAttempt = 1
        scaleVerified = $true; hotfixReason = ''
    }
    $sumAutoText = Get-Content $sumAuto -Raw
    Assert ($sumAutoText.Contains('Release planned - publication pending') -and $sumAutoText.Contains('CI run 420 attempt 2') -and
        !$sumAutoText.Contains('Main validation')) 'Automatic plan summary must describe direct trusted main CI without Main validation.'

    $sumHotfix = Join-Path $fixture 'summary-hotfix.md'
    Write-ReleasePlanSummary -Plan $plan -Path $sumHotfix -Qualification @{
        triggerEvent = 'workflow_dispatch'; ciRunId = 420; ciRunAttempt = 2; releaseRunId = 780; releaseRunAttempt = 1
        scaleVerified = $false; hotfixReason = 'Emergency <crash> patch'
    }
    $sumHotfixText = Get-Content $sumHotfix -Raw
    Assert ($sumHotfixText.Contains('scaleVerified: false') -and $sumHotfixText.Contains('Emergency &lt;crash&gt; patch')) `
        'Hotfix plan summary must record scaleVerified: false and HTML-encoded hotfixReason.'

    Write-Host "PASS: $checks single-schema publication and prior-baseline checks."
} finally {
    Remove-Item Function:\gh -ErrorAction SilentlyContinue
    if ($key) { $key.Dispose() }
    foreach ($dir in @($fixture, $history, "$fixture-attempt2", "$fixture-schedule", "$fixture-hotfix")) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    }
}
