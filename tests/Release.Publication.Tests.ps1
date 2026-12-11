$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"
. "$PSScriptRoot\ReleaseQualificationFixture.ps1"
$fixture = Join-Path $PSScriptRoot ("..\.test-workspaces\rp-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$history = "$fixture-h"
$qualRemoteA = "$fixture-a.git"
$qualRemoteB = "$fixture-b.git"
$qualRemoteMerge = "$fixture-m.git"
$qualWork = "$fixture-w"
New-Item $fixture, $history, $qualWork -ItemType Directory -Force | Out-Null
git -C $history init --quiet -b main
git init --bare --quiet -b main $qualRemoteA
git init --bare --quiet -b main $qualRemoteB
git init --bare --quiet -b main $qualRemoteMerge
Write-TwoTierSourcePolicies $history
git -C $history add --all
$candidateMessage = 'Ship café 🚀 *bold* _notes_ [link](https://example.invalid) `code` ``ticks`` <b> & &#65; \ #64 @owner :smile: ~done~ ! |'
$storageMessage = 'Make Workspace saves durable without blocking Person browsing (#119) café `notes` @owner'
foreach ($message in @('Previously released source', 'Make update-org startup, resume, and reporting turnkey (#115)',
    $storageMessage,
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
function Assert([bool]$Condition, [string]$Reason) { if (!$Condition) { throw $Reason }; $script:checks++ }
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Release accepted $Reason."
}

$qualFixtureA = Add-ReleaseQualificationToHistory -WorkRoot $qualWork -HistoryRemote $qualRemoteA -Revision $candidate `
    -BootstrapRevision $candidate -MainRevision $newerSource -ControllerHeadSha $newerSource `
    -CiRunId 420 -CiConsumingAttempt 2 -WorkerProducerAttempts @(1, 2, 1, 1, 1, 1) `
    -ValidationRunId 900 -ValidationRunAttempt 1
$qualFixtureA.historyRemote = $qualRemoteA
$qualFixtureB = Add-ReleaseQualificationToHistory -WorkRoot $qualWork -HistoryRemote $qualRemoteB -Revision $newerSource `
    -BootstrapRevision $candidate -MainRevision $newerSource -ControllerHeadSha $newerSource `
    -CiRunId 421 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
    -ValidationRunId 901 -ValidationRunAttempt 1
$qualFixtureB.historyRemote = $qualRemoteB
$upstreamStates = @{
    900 = $qualFixtureA
    901 = $qualFixtureB
}
$activeQual = $qualFixtureA

# $qualRemoteA undergoes one full real Open-HealthHistory fetch/validation round-trip; subsequent
# reads of unchanged read-only fixture remotes reuse the already-fetched/validated history handles
# so repeated Publish-Release assertions do not re-clone identical bare repos 15+ times.
$realOpenHealthHistory = (Get-Item Function:\Open-HealthHistory).ScriptBlock
$openedRemoteCache = @{
    $qualRemoteB = $qualFixtureB.history
}
function Open-HealthHistory([string]$Directory, [string]$Remote, [switch]$AllowLocalFixture, [hashtable]$RecordTypes = @{}) {
    if ($AllowLocalFixture -and $Remote -cin @($qualRemoteA, $qualRemoteB, $qualRemoteMerge)) {
        if (!$openedRemoteCache.ContainsKey($Remote)) {
            $cacheDir = Join-Path $qualWork ('opened-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.git')
            $openedRemoteCache[$Remote] = & $realOpenHealthHistory $cacheDir $Remote -AllowLocalFixture -RecordTypes $RecordTypes
        }
        $cached = $openedRemoteCache[$Remote]
        return @{
            directory = $cached.directory; tip = $cached.tip; records = $cached.records
            remote = $cached.remote; localFixture = $cached.localFixture
            recordTypes = $cached.recordTypes; observationWriterAuthorized = $false
        }
    }
    return & $realOpenHealthHistory $Directory $Remote -AllowLocalFixture:$AllowLocalFixture -RecordTypes $RecordTypes
}

function Get-FixtureUpstreamSummary($State) {
    return [ordered]@{
        qualification = $State.qualificationRecord
        candidate = $State.revision
        ciRunId = [long]$State.ciRunId
        ciRunAttempt = [int]$State.ciConsumingAttempt
        validationRunId = [long]$State.validationRunId
        validationRunAttempt = [int]$State.validationRunAttempt
        qualificationVersion = $State.qualificationRecord.qualificationVersion
        qualificationPath = $State.qualificationPath
        qualificationCommit = $State.qualificationCommit
        qualificationPayloadSha256 = $State.qualificationRecord.evidenceDigests.qualificationPayloadSha256
        cohortId = $State.qualificationRecord.cohort.cohortId
        cohortSampleCount = [int]$State.qualificationRecord.cohort.sampleCount
        cohortExtended = [bool]$State.qualificationRecord.cohort.extended
        cohortTimingHealth = $State.qualificationRecord.cohort.timingHealth
        cohortComparisonState = $State.qualificationRecord.cohort.comparisonState
        cohortRecordPath = $State.qualificationRecord.cohort.recordPath
        cohortRecordCommit = $State.qualificationRecord.cohort.recordCommit
        cohortRecordSha256 = $State.qualificationRecord.cohort.recordSha256
    }
}

function Update-FixtureProvenance([hashtable]$Plan, $QualState = $script:activeQual) {
    if (Test-Path "$fixture\release-provenance.json") { Remove-Item "$fixture\release-provenance.json" }
    $summary = Get-FixtureUpstreamSummary $QualState
    New-ReleaseProvenance -Plan $Plan -ReleaseDirectory $fixture -CiRunId $QualState.ciRunId -VerificationRunId $QualState.validationRunId -Qualification $summary
}
$run = @{
    id = 42; event = 'push'; head_branch = 'main'; head_sha = $candidate; conclusion = 'success'; status = 'completed'
    path = '.github/workflows/ci.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
}
$jobNames = @('Core and view models', 'Real filesystem persistence',
    'Actual Windows desktop smoke (people)', 'Actual Windows desktop smoke (workspace)',
    'High-resolution Windows smoke (reading)', 'High-resolution Windows smoke (context)', 'CI')
$jobs = @($jobNames | ForEach-Object { @{ name = $_; status = 'completed'; conclusion = 'success' } })
$workflowBlob = '6bca4e7e585fef8e9a8c2b6cbdb6a0562bcb5cb9'
$originalCiJobs = $null
$extraJobPage = @()
$main = $candidate
$effects = [Collections.Generic.List[string]]::new()
$releases = @()
$reservedRefs = @()
$assetResponse = $null
$remoteAssets = @()
$draft = $false
$failUpload = $false
$moveMainOnUpload = $false
$moveMainTargetOnUpload = $null
$publishNewerOnUpload = $false
$failUpstreamCiOnUpload = $false
$badDigest = $false
$missingRemoteAsset = $false
$currentTag = 'v0.1.0'
$uploadDirectory = $null
$latestRelease = $null
$manifestResponse = $null
$renewalProvenanceResponse = $null
$renewalManifestResponse = $null
$missingCurrentCi = $false
$controllerHeadOverride = $null
$createdBody = $null
$newerPublishedReleaseResponse = $null
$customTagTargets = @{}

# The only fake is the external GitHub CLI boundary. No production API is called.
function gh {
    $arguments = @($args)
    $global:LASTEXITCODE = 0
    if ($arguments[0] -eq 'release' -and $arguments[1] -eq 'upload') {
        if ($script:failUpload) { $global:LASTEXITCODE = 1; return }
        $script:effects.Add('upload')
        if ($script:moveMainOnUpload) {
            $script:main = if ($script:moveMainTargetOnUpload) { $script:moveMainTargetOnUpload } else { 'b' * 40 }
        }
        if ($script:publishNewerOnUpload) {
            $script:releases = @($script:releases) + @(@{
                id = 555; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'
                tag_name = 'v0.1.0'; assets = @(@{ name = 'release-provenance.json'; id = 55 })
            })
        }
        if ($script:failUpstreamCiOnUpload) {
            $script:activeQual.ciLatest.run_attempt = 3
            $script:activeQual.ciLatest.conclusion = 'failure'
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
    foreach ($valId in $script:upstreamStates.Keys) {
        $st = $script:upstreamStates[$valId]
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)") { $st.ciLatest | ConvertTo-Json -Depth 10 -Compress; return }
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)/attempts/$($st.ciConsumingAttempt)") { $st.ciExact | ConvertTo-Json -Depth 10 -Compress; return }
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.ciRunId)/attempts/$($st.ciConsumingAttempt)/jobs?per_page=100") {
            ConvertTo-Json -InputObject @(@{ total_count = $st.ciJobs.Count; jobs = $st.ciJobs }) -Depth 10 -Compress; return
        }
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)") { $st.mvLatest | ConvertTo-Json -Depth 10 -Compress; return }
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)/attempts/$($st.validationRunAttempt)") { $st.mvExact | ConvertTo-Json -Depth 10 -Compress; return }
        if ($endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/$($st.validationRunId)/attempts/$($st.validationRunAttempt)/jobs?per_page=100") {
            ConvertTo-Json -InputObject @(@{ total_count = $st.mvJobs.Count; jobs = $st.mvJobs }) -Depth 10 -Compress; return
        }
    }
    switch -Regex ($endpoint) {
        '/git/matching-refs/tags/v$' { ConvertTo-Json -InputObject @(@($script:reservedRefs)) -Depth 10 -Compress; return }
        '/actions/runs/(42|44)(/attempts/5)?/jobs\?per_page=100$' {
            if ($arguments -cnotcontains '--paginate' -or $arguments -cnotcontains '--slurp') {
                throw 'CI validation must inspect every jobs page.'
            }
            $selectedJobs = if ($endpoint.Contains('/42/') -and $null -ne $script:originalCiJobs) {
                $script:originalCiJobs
            } else { $script:jobs }
            ConvertTo-Json -InputObject @(@{ jobs = @($selectedJobs) }, @{ jobs = $script:extraJobPage }) -Depth 10 -Compress
            return
        }
        '/contents/\.github/workflows/ci\.yml\?ref=' {
            if ($endpoint -cne "repos/geevensingh/org-explorer/contents/.github/workflows/ci.yml?ref=$candidate") {
                throw 'Historical CI policy must come from the exact authenticated original source, not main.'
            }
            @{ type = 'file'; path = '.github/workflows/ci.yml'; sha = $script:workflowBlob } | ConvertTo-Json -Compress
            return
        }
        '/actions/runs/42(/attempts/[45])?$' { $script:run | ConvertTo-Json -Depth 10 -Compress; return }
        '/actions/runs/44$' {
            $newRun = $script:run.Clone(); $newRun.id = 44
            $newRun.head_sha = if ($script:controllerHeadOverride) { $script:controllerHeadOverride } else { 'd' * 40 }
            $newRun | ConvertTo-Json -Depth 10 -Compress; return
        }
        '/actions/workflows/ci.yml/runs\?' {
            $ctrlRun = if ($script:controllerHeadOverride) {
                $r44 = $script:run.Clone(); $r44.id = 44; $r44.head_sha = $script:controllerHeadOverride; $r44
            } else { $script:run }
            @{ workflow_runs = if ($script:missingCurrentCi) { @() } else { @($ctrlRun) } } | ConvertTo-Json -Depth 10 -Compress; return
        }
        '/git/ref/heads/main$' { @{ object = @{ sha = $script:main } } | ConvertTo-Json -Compress; return }
        '/git/ref/tags/(v0.0.9|metadata-v0.0.9-45-1)$' { @{ object = @{ sha = $previousSource; type = 'commit' } } | ConvertTo-Json -Compress; return }
        '/git/ref/tags/v0\.1\.1$' { @{ object = @{ sha = $newerSource; type = 'commit' } } | ConvertTo-Json -Compress; return }
        '/git/ref/tags/(v0.1.0|metadata-v0.1.0-[0-9]+-[0-9]+)$' {
            $tagTarget = if ($script:publishNewerOnUpload -or ($script:releases | Where-Object { $_.id -eq 555 })) { $newerSource } else { $candidate }
            @{ object = @{ sha = $tagTarget; type = 'commit' } } | ConvertTo-Json -Compress; return
        }
        '/git/ref/tags/(.+)$' {
            $tagName = $Matches[1]
            if ($script:customTagTargets.ContainsKey($tagName)) {
                @{ object = @{ sha = $script:customTagTargets[$tagName]; type = 'commit' } } | ConvertTo-Json -Compress; return
            }
            throw "Unexpected fake tag endpoint: $endpoint"
        }
        '/git/refs$' {
            Assert ($method -eq 'POST') 'Tags must be created, never force-updated.'
            $script:effects.Add('tag'); '{"object":{}}'; return
        }
        '/releases/assets/7$' { $script:assetResponse; return }
        '/releases/assets/8$' { $script:manifestResponse; return }
        '/releases/assets/9$' { $script:renewalProvenanceResponse; return }
        '/releases/assets/10$' { $script:renewalManifestResponse; return }
        '/releases/assets/55$' { $script:newerPublishedReleaseResponse; return }
        '/releases/latest$' { $script:latestRelease | ConvertTo-Json -Depth 10 -Compress; return }
        '/releases/99$' {
            if ($method -eq 'PATCH') {
                $inputIndex = [Array]::IndexOf($arguments, '--input')
                $body = Get-Content $arguments[$inputIndex + 1] -Raw | ConvertFrom-Json
                Assert ($body.draft -eq $false -and $body.make_latest -ceq 'true') 'Only fully uploaded verified drafts may become latest.'
                $script:effects.Add('publish'); $script:draft = $false
            }
            @{ id = 99; tag_name = $script:currentTag; draft = $script:draft; prerelease = $false; assets = $script:remoteAssets } | ConvertTo-Json -Depth 10 -Compress
            return
        }
        '/releases$' {
            if ($method -eq 'POST') {
                $inputIndex = [Array]::IndexOf($arguments, '--input')
                $body = Get-Content $arguments[$inputIndex + 1] -Raw | ConvertFrom-Json
                $script:currentTag = $body.tag_name
                $script:createdBody = $body.body
                Assert ($body.target_commitish -ceq $candidate -and $body.draft -eq $true -and $body.make_latest -ceq 'false') 'Public assets must not precede provenance and gates.'
                $script:effects.Add('draft'); $script:draft = $true
                '{"id":99}'; return
            }
            ConvertTo-Json -InputObject @(@($script:releases)) -Depth 10 -Compress; return
        }
        default { throw "Unexpected fake endpoint: $endpoint" }
    }
}
try {
    Assert-TrustedMainCi -Candidate $candidate -CiRunId 42
    Assert-TrustedCi -Candidate $candidate -CiRunId 42
    $run.run_attempt = 5
    for ($i = 0; $i -lt $jobs.Count; $i++) {
        $jobs[$i].id = 1000 + $i
        $jobs[$i].run_attempt = 5
        $jobs[$i].started_at = "2026-11-$('{0:d2}' -f (10 + $i))T12:00:00Z"
    }
    Assert-TrustedMainCi -Candidate $candidate -CiRunId 42
    Assert-TrustedCi -Candidate $candidate -CiRunId 42 -RunAttempt 5
    Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 -RunAttempt 4 } 'a different requested consuming attempt'
    foreach ($event in @('pull_request', 'workflow_dispatch', 'pull_request_target')) {
        $run.event = $event
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "$event retry-composed CI"
    }
    $run.event = 'push'
    Write-Host 'PASS: effective retry-composed trusted-main success retains release eligibility without granting PR/manual authority.'
    foreach ($field in @('id', 'event', 'head_branch', 'head_sha', 'status', 'conclusion', 'path')) {
        $old = $run[$field]; $run[$field] = 'untrusted'
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "untrusted CI $field"
        $run[$field] = $old
    }
    $run.head_repository.full_name = 'attacker/fork'
    Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } 'fork-origin CI'
    $run.head_repository.full_name = 'geevensingh/org-explorer'
    $currentJobs = $jobs
    foreach ($job in $currentJobs) {
        foreach ($bad in @('failure', 'skipped', 'cancelled', 'timed_out', '')) {
            $job.conclusion = $bad
            Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "required $($job.name) $bad"
        }
        $job.conclusion = 'success'
        $job.status = 'in_progress'
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "unfinished $($job.name)"
        $job.status = 'completed'
        $jobs = @($currentJobs | Where-Object { $_ -ne $job })
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "missing $($job.name)"
        $jobs = @($currentJobs) + @($job)
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } "duplicated $($job.name)"
        $jobs = $currentJobs
    }
    $extraJobPage = @($jobs[2])
    Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } 'a duplicated partition on a later jobs page'
    $extraJobPage = @()
    foreach ($layout in @(
        @{ blob = '959f172a7a495274b15dd95598930d6ca17c8084'; highResolution = $false },
        @{ blob = '2e07763102c4fd4187d6ea1f4094120e5efd0fc2'; highResolution = $false },
        @{ blob = '299ed12a0c9513ec6740bd4300df7466a6399d05'; highResolution = $true },
        @{ blob = '044330069aa2c0e80f663aad6816dc6795a54865'; highResolution = $true },
        @{ blob = 'a8070b98ddb256dbf6dfd8880c0ededfe9cdb369'; highResolution = $true }
    )) {
        $workflowBlob = $layout.blob
        $historicalNames = @('Core and view models', 'Real filesystem persistence', 'Actual Windows desktop smoke', 'CI')
        if ($layout.highResolution) { $historicalNames += 'High-resolution Windows smoke' }
        $jobs = @($historicalNames | ForEach-Object { @{ name = $_; status = 'completed'; conclusion = 'success' } })
        Assert-TrustedCi -Candidate $candidate -CiRunId 42
        Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } 'a historical-layout downgrade of current main approval'
        $historicalJobs = $jobs
        foreach ($job in $historicalJobs) {
            $jobs = @($historicalJobs | Where-Object { $_ -ne $job })
            Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } "missing historical $($job.name)"
            $jobs = @($historicalJobs) + @($job)
            Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } "duplicate historical $($job.name)"
            $jobs = $historicalJobs
            $job.conclusion = 'skipped'
            Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } "skipped historical $($job.name)"
            $job.conclusion = 'success'
        }
        $jobs = @($historicalJobs) + @($currentJobs[2])
        Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } 'a spoofed mixed historical/current subset'
        $jobs = $currentJobs
        Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } 'current job names substituted for the historical source layout'
    }
    $workflowBlob = '6bca4e7e585fef8e9a8c2b6cbdb6a0562bcb5cb9'
    $jobs = $historicalJobs
    Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } 'historical job names substituted for current source policy'
    $jobs = @($currentJobs[0], $currentJobs[1], $historicalJobs[2], $currentJobs[4], $currentJobs[5], $currentJobs[6])
    Rejects { Assert-TrustedCi -Candidate $candidate -CiRunId 42 } 'a singular desktop substituted for the required current partition pair'
    $jobs = $currentJobs
    $main = 'b' * 40
    Rejects { Assert-TrustedMainCi -Candidate $candidate -CiRunId 42 } 'older finishing candidate after main moves'
    $main = $candidate
    Assert ($effects.Count -eq 0) 'Rejected candidates must have no publication effects.'
    Assert ($null -eq (Get-LastSuccessfulRelease)) 'No publication is an explicit first-release state.'
    Assert (@(Get-ReservedReleaseVersions).Count -eq 0) 'No tags must allow an automatic first release.'
    $reservedRefs = @(@{ ref = 'refs/tags/v0.1.0' }, @{ ref = 'refs/tags/not-a-version' })
    Assert ((@(Get-ReservedReleaseVersions) -join ',') -ceq '0.1.0') 'Only canonical app-version tag reservations count.'
    $releases = @(@{ draft = $true; prerelease = $false }, @{ draft = $false; prerelease = $true })
    Assert ($null -eq (Get-LastSuccessfulRelease)) 'Failed drafts and prereleases must not consume app versions or become comparison baselines.'
    $release = @{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-09T00:00:00Z'; tag_name = 'v0.1.0'; assets = @() }
    $releases = @($release)
    Rejects { Get-LastSuccessfulRelease } 'a legacy release without exact source provenance'
    $release.assets = @(@{ name = 'release-provenance.json'; id = 7 })
    $assetResponse = @{ schemaVersion = 1; sourceSha = $candidate; tag = 'v0.1.0'; version = '0.1.0'; ciRunId = 42; verificationRunId = 43 } | ConvertTo-Json
    Assert ((Get-LastSuccessfulRelease).sourceSha -ceq $candidate) 'The last successful publication must supply its source, not an adjacent commit.'
    $assetResponse = $assetResponse.Replace($candidate, ('c' * 40))
    Rejects { Get-LastSuccessfulRelease } 'tag/source provenance mismatch'
    $releases = @()

    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $plan = @{ publish = $true; sourceSha = $candidate; lastSourceSha = ''; lastTag = ''; version = '0.1.0'; tag = 'v0.1.0' }
        foreach ($name in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.1.0-full.nupkg',
            'geevensingh.OrgExplorer-win-Portable.zip')) {
            [IO.File]::WriteAllBytes((Join-Path $fixture $name), [Text.Encoding]::UTF8.GetBytes('abc'))
        }
        @(@{ RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe'; Type = 'Installer' },
            @{ RelativeFileName = 'geevensingh.OrgExplorer-0.1.0-full.nupkg'; Type = 'Full' },
            @{ RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip'; Type = 'Portable' }) |
            ConvertTo-Json | Set-Content "$fixture\assets.win.json"
        'A9993E364706816ABA3E25717850C26C9CD0D89D geevensingh.OrgExplorer-0.1.0-full.nupkg 3' | Set-Content "$fixture\RELEASES"
        @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Type = 'Full'; Version = '0.1.0'; FileName = 'geevensingh.OrgExplorer-0.1.0-full.nupkg'; Size = 3
            SHA1 = 'A9993E364706816ABA3E25717850C26C9CD0D89D'; SHA256 = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' }) } |
            ConvertTo-Json -Depth 5 | Set-Content "$fixture\releases.win.json"
        @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = '0.1.0'; platform = 'win-x64'; channel = 'win'
            artifacts = @(Get-ChildItem $fixture -File | ForEach-Object {
            @{ fileName = $_.Name; size = $_.Length; sha256 = (Get-FileHash $_.FullName).Hash.ToLowerInvariant() }
        }) } | ConvertTo-Json -Depth 5 | Set-Content "$fixture\package-metadata.json"
        $null = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active
        # Verify New-ReleaseProvenance records upstreamQualification accurately and rejects tampered upstreamQualification.
        Update-FixtureProvenance -Plan $plan
        $recordedProv = Get-Content "$fixture\release-provenance.json" -Raw | ConvertFrom-Json
        Assert ($recordedProv.kind -ceq 'product-release' -and $recordedProv.ciRunId -eq 420 -and
            $recordedProv.verificationRunId -eq 900 -and
            $recordedProv.upstreamQualification.source -ceq 'main-validation' -and
            $recordedProv.upstreamQualification.qualificationVersion -ceq 'main-qualification-v1' -and
            $recordedProv.upstreamQualification.authority -ceq 'trusted-main-push' -and
            $recordedProv.upstreamQualification.validationRunId -eq 900 -and
            $recordedProv.upstreamQualification.validationRunAttempt -eq 1 -and
            $recordedProv.upstreamQualification.ciRunId -eq 420 -and
            $recordedProv.upstreamQualification.ciRunAttempt -eq 2 -and
            $recordedProv.upstreamQualification.ciContractVersion -ceq 'ci-two-tier-v2' -and
            $recordedProv.upstreamQualification.ciHasReusedWorkers -eq $true -and
            $recordedProv.upstreamQualification.higherTierGraphSelectionId -ceq 'higher-tier-graph-v1' -and
            $recordedProv.upstreamQualification.cohortSampleCount -eq 3 -and
            $recordedProv.upstreamQualification.durableHistoryBranch -ceq 'ci-health-data' -and
            $recordedProv.upstreamQualification.qualificationPath -ceq "qualifications/$candidate/900/1.json" -and
            $recordedProv.upstreamQualification.qualificationCommit -ceq $qualFixtureA.qualificationCommit -and
            $recordedProv.upstreamQualification.qualificationPayloadSha256 -ceq $qualFixtureA.qualificationRecord.evidenceDigests.qualificationPayloadSha256) 'release-provenance.json must record complete durable upstream Main validation qualification provenance.'
        Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active
        $originalAssets = Get-Content "$fixture\assets.win.json" -Raw
        $originalMetadata = Get-Content "$fixture\package-metadata.json" -Raw
        $originalProvenance = Get-Content "$fixture\release-provenance.json" -Raw
        # Tampered upstreamQualification fields must be rejected by Assert-ReleaseInventory and Get-PublishedReleaseProvenance.
        $tamperedProv = $originalProvenance | ConvertFrom-Json
        $tamperedProv.upstreamQualification.authority = 'diagnostic-nightly'
        $tamperedProv | ConvertTo-Json -Depth 10 | Set-Content "$fixture\release-provenance.json"
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } 'diagnostic authority in upstreamQualification provenance'
        $originalProvenance | Set-Content "$fixture\release-provenance.json" -NoNewline
        $originalAssets.Replace('-0.1.0-full', '-9.9.9-full') | Set-Content "$fixture\assets.win.json"
        $metadata = $originalMetadata | ConvertFrom-Json
        $changed = $metadata.artifacts | Where-Object fileName -CEQ 'assets.win.json'
        $changed.sha256 = (Get-FileHash "$fixture\assets.win.json").Hash.ToLowerInvariant()
        $changed.size = (Get-Item "$fixture\assets.win.json").Length
        $metadata | ConvertTo-Json -Depth 8 | Set-Content "$fixture\package-metadata.json"
        Update-FixtureProvenance -Plan $plan
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } 'a self-consistent inventory pointing a second feed at another app version'
        $originalAssets | Set-Content "$fixture\assets.win.json" -NoNewline
        $originalMetadata | Set-Content "$fixture\package-metadata.json" -NoNewline
        $originalProvenance | Set-Content "$fixture\release-provenance.json" -NoNewline
        'private material' | Set-Content "$fixture\private.pkcs8"
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } 'unexpected private/fixture publication input'
        Remove-Item "$fixture\private.pkcs8"
        Move-Item "$fixture\geevensingh.OrgExplorer-win-Setup.exe" "$fixture\missing-setup"
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } 'missing required installer'
        Move-Item "$fixture\missing-setup" "$fixture\geevensingh.OrgExplorer-win-Setup.exe"
        $saved = [IO.File]::ReadAllBytes("$fixture\geevensingh.OrgExplorer-0.1.0-full.nupkg")
        'tampered' | Set-Content "$fixture\geevensingh.OrgExplorer-0.1.0-full.nupkg"
        Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } 'changed package after authorization'
        [IO.File]::WriteAllBytes("$fixture\geevensingh.OrgExplorer-0.1.0-full.nupkg", $saved)

        function Invoke-PublishFixture([hashtable]$TargetPlan = $plan, [string]$TargetRoot = $history, $QualState = $script:activeQual) {
            Publish-Release -Plan $TargetPlan -ReleaseDirectory $fixture -CiRunId $QualState.ciRunId `
                -Key $key -KeyId test-active -Root $TargetRoot `
                -ValidationRunId $QualState.validationRunId -ValidationRunAttempt $QualState.validationRunAttempt `
                -HistoryRemote $QualState.historyRemote -AllowLocalFixture
        }

        # Legacy provenance without upstreamQualification must be refused for Product Release publication (zero side effects).
        Remove-Item "$fixture\release-provenance.json"
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -VerificationRunId 900
        Rejects { Invoke-PublishFixture } 'product publication lacking upstreamQualification provenance'
        Assert ($effects.Count -eq 0 -and !$draft) 'Missing upstreamQualification must fail before tag or draft creation.'
        Update-FixtureProvenance -Plan $plan

        $failUpload = $true
        Rejects { Invoke-PublishFixture } 'partial upload'
        Assert (!$effects.Contains('publish') -and $draft) 'Upload failure must leave only an unpublished draft.'
        $failUpload = $false; $effects.Clear(); $draft = $false
        $badDigest = $true
        Rejects { Invoke-PublishFixture } 'missing GitHub-uploaded digest'
        Assert (!$effects.Contains('publish')) 'Unavailable remote digest must block promotion.'
        $badDigest = $false; $effects.Clear(); $draft = $false; $missingRemoteAsset = $true
        Rejects { Invoke-PublishFixture } 'incomplete remote upload'
        Assert (!$effects.Contains('publish')) 'Missing remote asset must block promotion.'
        $missingRemoteAsset = $false; $effects.Clear(); $draft = $false

        # Main force-pushed / unrelated SHA dropping candidate from first-parent mainline during upload MUST block promotion!
        $moveMainOnUpload = $true; $moveMainTargetOnUpload = 'b' * 40
        Rejects { Invoke-PublishFixture } 'main force-pushed off candidate ancestry during upload'
        Assert (!$effects.Contains('publish') -and $draft) 'A candidate dropped from mainline ancestry during upload must never become public/latest.'
        $moveMainOnUpload = $false; $moveMainTargetOnUpload = $null; $main = $candidate; $effects.Clear(); $draft = $false

        # Upstream lower-tier CI failing during upload MUST block promotion!
        $failUpstreamCiOnUpload = $true
        Rejects { Invoke-PublishFixture } 'upstream lower-tier CI failing during upload'
        Assert (!$effects.Contains('publish') -and $draft) 'Currently failing upstream CI must block draft promotion.'
        $failUpstreamCiOnUpload = $false
        $qualFixtureA.ciLatest.run_attempt = 2; $qualFixtureA.ciLatest.conclusion = 'success'
        $effects.Clear(); $draft = $false

        # Anti-rollback during upload: a newer product release B publishing during upload MUST block promotion of older A!
        $newerPublishedReleaseResponse = @{
            schemaVersion = 1; sourceSha = $newerSource; tag = 'v0.1.0'; version = '0.1.0'; ciRunId = 421; verificationRunId = 901
        } | ConvertTo-Json
        $main = $newerSource
        $publishNewerOnUpload = $true
        Rejects { Invoke-PublishFixture } 'older candidate promoting after newer product release B published during upload'
        Assert (!$effects.Contains('publish') -and $draft) 'Anti-rollback must block promotion when a newer product release published during upload.'
        $publishNewerOnUpload = $false; $releases = @(); $effects.Clear(); $draft = $false

        # Anti-rollback BEFORE tag/draft creation: newer product release B is ALREADY published -> zero tag/draft/publish effects!
        $releases = @(@{ id = 555; draft = $false; prerelease = $false; published_at = '2026-12-01T12:00:00Z'
            tag_name = 'v0.1.0'; assets = @(@{ name = 'release-provenance.json'; id = 55 }) })
        $rollbackErr = $null
        try { Invoke-PublishFixture } catch { $rollbackErr = $_.Exception.Message }
        Assert ($rollbackErr -match 'roll back' -and $effects.Count -eq 0 -and !$draft) "Anti-rollback before tag/draft must fail closed with zero effects; got: $rollbackErr"
        $releases = @(); $effects.Clear(); $draft = $false

        # Earlier qualified commit A remains eligible to publish while main advances to pending/failed descendant B during upload!
        $main = $candidate
        $moveMainOnUpload = $true; $moveMainTargetOnUpload = $newerSource
        $consoleEncoding = [Console]::OutputEncoding
        try {
            [Console]::OutputEncoding = [Text.Encoding]::GetEncoding(1252)
            Invoke-PublishFixture
        } finally { [Console]::OutputEncoding = $consoleEncoding }
        $moveMainOnUpload = $false; $moveMainTargetOnUpload = $null
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $main -ceq $newerSource) 'Earlier qualified commit A must still publish cleanly when main advances to pending/failed descendant B without a newer publication.'
        $expectedProvenance = "Exact source: $candidate. Trusted CI: 420 (attempt 2). Authoritative Main validation qualification: 900 (attempt 1; cohort $candidate-900-1). See release-provenance.json for durable qualification and immutable asset hashes. Project-key authenticated updates; not Windows publisher signing."
        $expectedSubject = '``` Ship café 🚀 *bold* _notes_ [link](https://example.invalid) `code` ``ticks`` <b> & &#65; \ #64 @owner :smile: ~done~ ! | ```'
        $expectedPendingChanges = @(
            "- [$($startupSource.Substring(0, 7))](https://github.com/geevensingh/org-explorer/commit/$startupSource) " + '` Make update-org startup, resume, and reporting turnkey (#115) `'
            "- [$($storageSource.Substring(0, 7))](https://github.com/geevensingh/org-explorer/commit/$storageSource) " + '`` Make Workspace saves durable without blocking Person browsing (#119) café `notes` @owner ``'
            "- [$($candidate.Substring(0, 7))](https://github.com/geevensingh/org-explorer/commit/$candidate) $expectedSubject"
        ) -join "`n"
        $expectedFirstChanges = @(
            '## Changes since the last successful release'
            ''
            'First product release; no previous successful app release.'
            ''
            "- [$($previousSource.Substring(0, 7))](https://github.com/geevensingh/org-explorer/commit/$previousSource) " + '` Previously released source `'
            $expectedPendingChanges
            ''
            '## Technical provenance'
            ''
            "Source commit: $expectedSubject"
            ''
            $expectedProvenance
        ) -join "`n"
        Assert ($createdBody -ceq $expectedFirstChanges) 'A first product publication must explicitly identify the absence of a previous successful app release and list its complete mainline history through the exact candidate, without inventing a comparison baseline.'

        # Earlier qualified commit A publishing after historical pre-cutover release v0.0.9 while main is ALREADY at newer descendant B!
        $releases = @(@{ id = 1; draft = $false; prerelease = $false; published_at = '2026-11-09T00:00:00Z'
            tag_name = 'v0.0.9'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v0.0.9'; version = '0.0.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $plan.lastSourceSha = $previousSource; $plan.lastTag = 'v0.0.9'
        $main = $newerSource
        Update-FixtureProvenance -Plan $plan
        $effects.Clear(); $draft = $false
        Invoke-PublishFixture
        $expectedChanges = @(
            '## Changes since the last successful release'
            ''
            "Since [v0.0.9](https://github.com/geevensingh/org-explorer/releases/tag/v0.0.9). [Full comparison](https://github.com/geevensingh/org-explorer/compare/$previousSource...$candidate)."
            ''
            $expectedPendingChanges
            ''
            '## Technical provenance'
            ''
        ) -join "`n"
        Assert ($createdBody -ceq "$expectedChanges`nSource commit: $expectedSubject`n`n$expectedProvenance") 'The description must cover all three pending mainline changes chronologically, including durable Workspace saves, with literal subjects, exact-source links and upstream qualification technical provenance; released history, newer HEAD and private bodies must not enter it.'

        # --- Manual CI release dispatch provenance & Publish-Release -ManualCiDispatch ---
        $manualMeta = [ordered]@{
            source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
            workflowPath = '.github/workflows/release.yml'; releaseRunId = [long]780; releaseRunAttempt = 1
            ciWorkflowPath = '.github/workflows/ci.yml'; candidate = $candidate; ciRunId = [long]420; ciRunAttempt = 2
            mainValidationRun = $false
        }
        # Reject passing Main validation provenance to Publish-Release -ManualCiDispatch (zero side effects)!
        $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        } 'upstreamQualification provenance passed to Publish-Release -ManualCiDispatch'
        Assert ($effects.Count -eq 0 -and !$draft) 'Mismatched provenance on -ManualCiDispatch must fail before tag/draft creation.'

        # Create valid manualCiDispatch provenance and check all fields + tamper rejections!
        Remove-Item "$fixture\release-provenance.json"
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualMeta
        $manualProv = Get-Content "$fixture\release-provenance.json" -Raw | ConvertFrom-Json
        Assert ($manualProv.kind -ceq 'product-release' -and $manualProv.ciRunId -eq 420 -and
            $manualProv.verificationRunId -eq 780 -and
            !($manualProv.PSObject.Properties.Name -ccontains 'upstreamQualification') -and
            $manualProv.manualCiDispatch.source -ceq 'manual-ci-dispatch' -and
            $manualProv.manualCiDispatch.authority -ceq 'owner-manual-ci-dispatch' -and
            $manualProv.manualCiDispatch.workflowPath -ceq '.github/workflows/release.yml' -and
            $manualProv.manualCiDispatch.releaseRunId -eq 780 -and
            $manualProv.manualCiDispatch.releaseRunAttempt -eq 1 -and
            $manualProv.manualCiDispatch.ciWorkflowPath -ceq '.github/workflows/ci.yml' -and
            $manualProv.manualCiDispatch.ciRunId -eq 420 -and
            $manualProv.manualCiDispatch.ciRunAttempt -eq 2 -and
            $manualProv.manualCiDispatch.mainValidationRun -eq $false) 'Manual CI dispatch release-provenance.json must record honest manualCiDispatch provenance without upstreamQualification.'
        Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active

        $savedManualProvText = Get-Content "$fixture\release-provenance.json" -Raw
        foreach ($tamperCase in @(
            @{ name = 'wrong-source'; edit = { param($p) $p.manualCiDispatch.source = 'main-validation' } },
            @{ name = 'wrong-authority'; edit = { param($p) $p.manualCiDispatch.authority = 'trusted-main-push' } },
            @{ name = 'mainValidationRun-true'; edit = { param($p) $p.manualCiDispatch.mainValidationRun = $true } },
            @{ name = 'ci-equals-release-run'; edit = { param($p) $p.verificationRunId = 420; $p.manualCiDispatch.releaseRunId = 420 } },
            @{ name = 'mismatched-ciRunId'; edit = { param($p) $p.manualCiDispatch.ciRunId = 999 } },
            @{ name = 'null-manualCiDispatch'; edit = { param($p) $p.manualCiDispatch = $null } },
            @{ name = 'extra-smuggled-field'; edit = { param($p) $p.manualCiDispatch | Add-Member -NotePropertyName qualificationVersion -NotePropertyValue 'main-qualification-v1' } },
            @{ name = 'both-upstream-and-manual'; edit = { param($p) $p | Add-Member -NotePropertyName upstreamQualification -NotePropertyValue @{ source = 'main-validation' } } },
            @{ name = 'wrong-kind'; edit = { param($p) $p.kind = 'metadata-renewal' } }
        )) {
            $tp = $savedManualProvText | ConvertFrom-Json
            & $tamperCase.edit $tp
            $tp | ConvertTo-Json -Depth 10 | Set-Content "$fixture\release-provenance.json"
            Rejects { Assert-ReleaseInventory -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active } "tampered manualCiDispatch ($($tamperCase.name))"
        }
        $savedManualProvText | Set-Content "$fixture\release-provenance.json" -NoNewline

        # Get-PublishedReleaseProvenance accepts valid manualCiDispatch and rejects tampered manualCiDispatch.
        $savedReleasesManual = $releases; $savedAssetRespManual = $assetResponse
        $releases = @(@{ id = 11; draft = $false; prerelease = $false; published_at = '2026-12-02T00:00:00Z'
            tag_name = 'v0.1.0'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = $savedManualProvText
        $publishedManualProv = Get-LastSuccessfulRelease
        Assert ($publishedManualProv.sourceSha -ceq $candidate -and $publishedManualProv.manualCiDispatch.source -ceq 'manual-ci-dispatch' -and
            $publishedManualProv.manualCiDispatch.ciRunId -eq 420 -and $publishedManualProv.manualCiDispatch.releaseRunId -eq 780) `
            'Get-PublishedReleaseProvenance must read valid manualCiDispatch provenance cleanly.'
        $tpPub = $savedManualProvText | ConvertFrom-Json; $tpPub.manualCiDispatch.mainValidationRun = $true
        $assetResponse = $tpPub | ConvertTo-Json -Depth 10
        Rejects { Get-LastSuccessfulRelease } 'tampered published manualCiDispatch provenance'
        $releases = $savedReleasesManual; $assetResponse = $savedAssetRespManual

        # Publish-Release -ManualCiDispatch: BeforePromotion blocks promotion on CI failing during upload, force-push, and rollback!
        $failUpstreamCiOnUpload = $true; $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        } 'manual CI failing during upload'
        Assert (!$effects.Contains('publish') -and $draft) 'Failing live CI during upload must block manual-CI draft promotion.'
        $failUpstreamCiOnUpload = $false
        $qualFixtureA.ciLatest.run_attempt = 2; $qualFixtureA.ciLatest.conclusion = 'success'

        $moveMainOnUpload = $true; $moveMainTargetOnUpload = 'b' * 40; $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        } 'main force-pushed off candidate during manual-CI upload'
        Assert (!$effects.Contains('publish') -and $draft) 'Off-mainline force-push during upload must block manual-CI draft promotion.'
        $moveMainOnUpload = $false; $moveMainTargetOnUpload = $null; $main = $newerSource

        $publishNewerOnUpload = $true; $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        } 'newer product publishing during manual-CI upload (anti-rollback)'
        Assert (!$effects.Contains('publish') -and $draft) 'Anti-rollback must block manual-CI draft promotion.'
        $publishNewerOnUpload = $false; $releases = $savedReleasesManual; $main = $newerSource

        # Clean manual-CI publication formats honest Release body (never claiming Main validation)!
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        $expectedManualFooter = "Exact source: $candidate. Trusted main CI: 420 (attempt 2). Owner-dispatched release run: 780 (attempt 1; Main validation not run). See release-provenance.json for manual CI dispatch provenance and immutable asset hashes. Project-key authenticated updates; not Windows publisher signing."
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and
            $createdBody -ceq "$expectedChanges`nSource commit: $expectedSubject`n`n$expectedManualFooter" -and
            !$createdBody.Contains('Authoritative Main validation')) `
            "Manual-CI release publication must emit honest owner-dispatched trusted main CI provenance.`nBody:`n$createdBody"
        Update-FixtureProvenance -Plan $plan

        # Passing descendant B can publish after failed ancestor A without forcing A to rerun/pass!
        # Simulate A having NO qualification / failing, while B (qualFixtureB) is qualified and ships from v0.0.9 -> B!
        $savedCandidateForDesc = $candidate
        $candidate = $newerSource
        $planB = @{ publish = $true; sourceSha = $newerSource; lastSourceSha = $previousSource; lastTag = 'v0.0.9'; version = '0.1.0'; tag = 'v0.1.0' }
        $script:activeQual = $qualFixtureB
        Update-FixtureProvenance -Plan $planB -QualState $qualFixtureB
        $effects.Clear(); $draft = $false
        Invoke-PublishFixture -TargetPlan $planB -QualState $qualFixtureB
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and
            $createdBody.Contains($expectedPendingChanges) -and
            $createdBody.Contains('Adjacent newer revision must not enter the description') -and
            $createdBody.Contains("Authoritative Main validation qualification: 901 (attempt 1; cohort $newerSource-901-1)")) 'Passing descendant B must publish cleanly despite an earlier unpublished/failed ancestor without requiring A to pass.'
        $candidate = $savedCandidateForDesc
        $script:activeQual = $qualFixtureA
        $main = $candidate

        $previousRelease = $releases[0]
        $previousRelease.assets[0].digest = 'sha256:' + ('b' * 64)
        $renewalProvenanceResponse = @{
            schemaVersion = 1; kind = 'metadata-renewal'; sourceSha = $previousSource; tag = 'v0.0.9'; version = '0.0.9'
            ciRunId = 40; verificationRunId = 45; publicationTag = 'metadata-v0.0.9-45-1'
            originalReleaseId = 1; originalProvenanceSha256 = 'b' * 64; controllerSha = $storageSource; controllerCiRunId = 42
        } | ConvertTo-Json
        $releases = @($previousRelease,
            @{ id = 2; draft = $false; prerelease = $false; published_at = '2026-11-10T00:00:00Z'
                tag_name = 'metadata-v0.0.9-45-1'; assets = @(@{ name = 'release-provenance.json'; id = 9 }) },
            @{ id = 3; draft = $true; prerelease = $false; published_at = '2026-11-11T00:00:00Z'; tag_name = 'v0.1.0'; assets = @() },
            @{ id = 4; draft = $false; prerelease = $true; published_at = '2026-11-12T00:00:00Z'; tag_name = 'v0.1.1'; assets = @() })
        $lastApp = Get-LastSuccessfulRelease
        $plan.lastSourceSha = $lastApp.sourceSha; $plan.lastTag = $lastApp.tag
        Update-FixtureProvenance -Plan $plan
        $effects.Clear(); $draft = $false
        Invoke-PublishFixture
        Assert ($lastApp.sourceSha -ceq $previousSource -and $lastApp.tag -ceq 'v0.0.9' -and
            $createdBody -ceq "$expectedChanges`nSource commit: $expectedSubject`n`n$expectedProvenance") 'Later failed drafts, prereleases and authenticated metadata renewal must not truncate cumulative changes at a failed source or the renewal controller; the original published app source remains the baseline.'
        $releases = @($previousRelease)
        $savedCandidate = $candidate
        $savedPreviousSource = $previousSource
        $tree = (git -C $history rev-parse "$candidate^{tree}").Trim()
        $sideSource = (git -C $history -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $previousSource -m 'WIP implementation must not be duplicated').Trim()
        if ($LASTEXITCODE -ne 0) { throw 'Side-history fixture commit failed.' }
        $candidate = (git -C $history -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $candidate -p $sideSource -m 'Merge reviewed work (#122)').Trim()
        if ($LASTEXITCODE -ne 0) { throw 'Mainline merge fixture commit failed.' }
        $qualFixtureMerge = Add-ReleaseQualificationToHistory -WorkRoot $qualWork -HistoryRemote $qualRemoteMerge -Revision $candidate `
            -BootstrapRevision $savedCandidate -MainRevision $candidate -ControllerHeadSha $candidate `
            -CiRunId 422 -CiConsumingAttempt 1 -WorkerProducerAttempts @(1, 1, 1, 1, 1, 1) `
            -ValidationRunId 902 -ValidationRunAttempt 1
        $qualFixtureMerge.historyRemote = $qualRemoteMerge
        $openedRemoteCache[$qualRemoteMerge] = $qualFixtureMerge.history
        $upstreamStates[902] = $qualFixtureMerge
        $script:activeQual = $qualFixtureMerge
        $plan.sourceSha = $candidate; $main = $candidate; $run.head_sha = $candidate
        Update-FixtureProvenance -Plan $plan -QualState $qualFixtureMerge
        $effects.Clear(); $draft = $false
        Invoke-PublishFixture -QualState $qualFixtureMerge
        Assert ($createdBody.Contains($expectedPendingChanges) -and
            $createdBody.Contains("- [$($candidate.Substring(0, 7))](https://github.com/geevensingh/org-explorer/commit/$candidate) " + '` Merge reviewed work (#122) `') -and
            $createdBody.Contains("/compare/$previousSource...$candidate") -and
            [regex]::Matches($createdBody, '(?m)^- ').Count -eq 4 -and
            !$createdBody.Contains($sideSource) -and !$createdBody.Contains('WIP implementation')) 'Mainline merge subjects must cover the release without duplicating side-branch work-in-progress commits.'
        $previousSource = $sideSource
        $plan.lastSourceSha = $sideSource
        $assetResponse = @{ schemaVersion = 1; sourceSha = $sideSource; tag = 'v0.0.9'; version = '0.0.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        Update-FixtureProvenance -Plan $plan -QualState $qualFixtureMerge
        $effects.Clear(); $draft = $false
        $rangeError = $null
        try {
            Invoke-PublishFixture -QualState $qualFixtureMerge
        } catch { $rangeError = $_.Exception.Message }
        Assert ($rangeError -match 'first-parent' -and $effects.Count -eq 0 -and !$draft) 'An authenticated app source on a side parent, rather than the candidate mainline, must fail explicitly before tag or draft creation instead of manufacturing a misleading range.'
        foreach ($invalidBaseline in @(('f' * 40), (git -C $history rev-parse HEAD).Trim(), $candidate)) {
            $previousSource = $invalidBaseline; $plan.lastSourceSha = $invalidBaseline
            $assetResponse = @{ schemaVersion = 1; sourceSha = $invalidBaseline; tag = 'v0.0.9'; version = '0.0.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
            Update-FixtureProvenance -Plan $plan -QualState $qualFixtureMerge
            $effects.Clear(); $draft = $false
            $rangeError = $null
            try {
                Invoke-PublishFixture -QualState $qualFixtureMerge
            } catch { $rangeError = $_.Exception.Message }
            Assert ($rangeError -match 'changes since the last successful release|No mainline changes' -and
                $effects.Count -eq 0 -and !$draft) 'Missing, non-ancestor and empty comparison histories must fail explicitly before tag or draft creation, never substitute HEAD or another baseline.'
        }
        $candidate = $savedCandidate; $previousSource = $savedPreviousSource
        $script:activeQual = $qualFixtureA
        $plan.sourceSha = $candidate; $main = $candidate; $run.head_sha = $candidate
        $releases = @(); $plan.lastSourceSha = ''; $plan.lastTag = ''
        Update-FixtureProvenance -Plan $plan
        $effects.Clear(); $draft = $false
        $shallowHistory = "$fixture-shallow"
        git clone --quiet --no-local --depth 2 $history $shallowHistory
        if ($LASTEXITCODE -ne 0) { throw 'Shallow publication history fixture failed.' }
        Assert ((git -C $shallowHistory rev-parse --is-shallow-repository) -ceq 'true') 'The missing-history regression must use a genuinely shallow clone.'
        $rangeError = $null
        try {
            Invoke-PublishFixture -TargetRoot $shallowHistory
        } catch { $rangeError = $_.Exception.Message }
        Assert ($rangeError -match 'shallow' -and $effects.Count -eq 0 -and !$draft) 'A first publication with incomplete shallow history must fail explicitly before tag or draft creation, never present its truncated history as complete.'
        Remove-Item $shallowHistory -Recurse -Force
        $unavailableHistory = "$fixture-unavailable"
        git init --quiet $unavailableHistory
        $subjectError = $null
        try {
            Invoke-PublishFixture -TargetRoot $unavailableHistory
        } catch { $subjectError = $_.Exception.Message }
        Assert ($subjectError -match 'source commit subject' -and $effects.Count -eq 0 -and !$draft) 'Unavailable exact-source history must fail explicitly on subject resolution before creating a tag or draft, without falling back to another checkout.'
        Remove-Item $unavailableHistory -Recurse -Force
        $savedCandidate = $candidate
        foreach ($unusableMessage in @('', "Subject with an escape `e[31msequence")) {
            git -C $history -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet --allow-empty --allow-empty-message --cleanup=verbatim -m $unusableMessage
            if ($LASTEXITCODE -ne 0) { throw 'Unusable-subject fixture commit failed.' }
            $candidate = (git -C $history rev-parse HEAD).Trim()
            $plan.sourceSha = $candidate; $main = $candidate; $run.head_sha = $candidate
            $unusableQual = @{
                qualification = $qualFixtureA.qualificationRecord | ConvertTo-Json -Depth 30 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
                candidate = $candidate; ciRunId = 420; ciRunAttempt = 2; validationRunId = 900; validationRunAttempt = 1
                qualificationPath = "qualifications/$candidate/900/1.json"; qualificationCommit = $qualFixtureA.qualificationCommit
                qualificationPayloadSha256 = $qualFixtureA.qualificationRecord.evidenceDigests.qualificationPayloadSha256
            }
            $unusableQual.qualification.revision = $candidate
            $unusableQual.qualification.cohort.cohortId = "$candidate-900-1"
            $unusableQual.qualification.cohort.recordPath = "rich-scale-cohorts/$candidate/900/1.json"
            if (Test-Path "$fixture\release-provenance.json") { Remove-Item "$fixture\release-provenance.json" }
            New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -VerificationRunId 900 -Qualification $unusableQual
            $subjectError = $null
            try {
                Invoke-PublishFixture
            } catch { $subjectError = $_.Exception.Message }
            Assert ($subjectError -match 'source commit subject' -and $effects.Count -eq 0 -and !$draft) 'An empty or control-character Git subject must fail explicitly before tag or draft creation, never publish an unusable label or placeholder.'
        }
        git -C $history -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet --allow-empty -m 'Valid candidate after unusable unpublished subjects'
        if ($LASTEXITCODE -ne 0) { throw 'Valid-subject follow-up fixture commit failed.' }
        $candidate = (git -C $history rev-parse HEAD).Trim()
        $plan.sourceSha = $candidate; $main = $candidate; $run.head_sha = $candidate
        $unusableQual.candidate = $candidate
        $unusableQual.qualification.revision = $candidate
        $unusableQual.qualification.cohort.cohortId = "$candidate-900-1"
        $unusableQual.qualification.cohort.recordPath = "rich-scale-cohorts/$candidate/900/1.json"
        $unusableQual.qualificationPath = "qualifications/$candidate/900/1.json"
        if (Test-Path "$fixture\release-provenance.json") { Remove-Item "$fixture\release-provenance.json" }
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -VerificationRunId 900 -Qualification $unusableQual
        $subjectError = $null
        try {
            Invoke-PublishFixture
        } catch { $subjectError = $_.Exception.Message }
        Assert ($subjectError -match 'Unusable source commit subject' -and !$subjectError.Contains($candidate) -and
            $effects.Count -eq 0 -and !$draft) 'An unusable earlier mainline subject must block publication even when the exact candidate subject is valid; silently dropping a pending change is not a complete description.'
        $candidate = $savedCandidate; $plan.sourceSha = $candidate; $main = $candidate; $run.head_sha = $candidate
        Update-FixtureProvenance -Plan $plan
        Remove-Item "$fixture\org-explorer-update.win-x64.json", "$fixture\release-provenance.json"
        $null = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory $fixture -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $assetResponse = Get-Content "$fixture\release-provenance.json" -Raw
        $originalRelease = @{ id = 100; draft = $false; prerelease = $false; tag_name = 'v0.1.0'; published_at = [DateTimeOffset]::UtcNow.AddDays(-8).ToString('O')
            assets = @(Get-ReleaseInventory $fixture | ForEach-Object {
                @{ id = if ($_.fileName -ceq 'release-provenance.json') { 7 } else { 8 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
            }) }
        $releases = @($originalRelease); $latestRelease = $originalRelease
        $renewalState = Get-ReleasePublicationState
        $renewalAuthorization = @{ expiresAt = [DateTimeOffset]::UtcNow.AddDays(6).ToString('O') }
        $postOrigQual = Assert-RenewalOriginalQualification -Product $renewalState.product -SourceDirectory $history -HistoryRemote $qualRemoteA -AllowLocalFixture
        $renewalPlan = Get-MetadataRenewalPlan -State $renewalState -Authorization $renewalAuthorization -ControllerRevision $candidate -RunId 123 -Attempt 1 -OriginalQualification $postOrigQual
        $renewalDirectory = "$fixture-renewal"
        $uploadDirectory = $renewalDirectory
        New-MetadataRenewalArtifacts -OriginalDirectory $fixture -Destination $renewalDirectory -Plan $renewalPlan -Key $key -KeyId test-active -VerificationRunId 123 -ControllerCiRunId 42
        Assert-RenewalArtifacts -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -Plan $renewalPlan -Key $key -KeyId test-active
        $renewedEnvelope = Get-Content "$renewalDirectory\org-explorer-update.win-x64.json" -Raw | ConvertFrom-Json
        $renewedPayload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($renewedEnvelope.payload)) | ConvertFrom-Json
        Assert ($renewedPayload.version -ceq '0.1.0' -and $renewedPayload.releaseTag -ceq 'v0.1.0' -and
            $renewedPayload.assets[0].url -ceq 'https://github.com/geevensingh/org-explorer/releases/download/v0.1.0/geevensingh.OrgExplorer-0.1.0-full.nupkg' -and
            $renewedPayload.assets[0].size -eq 3 -and $renewedPayload.assets[0].sha256 -ceq 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') 'Renewal must pin the original full package URL/filename/version/length/SHA256, not its metadata release tag.'
        [IO.File]::WriteAllBytes("$renewalDirectory\geevensingh.OrgExplorer-win-Setup.exe", [Text.Encoding]::UTF8.GetBytes('changed bootstrap'))
        Rejects { Assert-RenewalArtifacts -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -Plan $renewalPlan -Key $key -KeyId test-active } 'changed copied latest-download bootstrap bytes'
        [IO.File]::WriteAllBytes("$renewalDirectory\geevensingh.OrgExplorer-win-Setup.exe", [Text.Encoding]::UTF8.GetBytes('abc'))
        $failUpload = $true; $effects.Clear(); $draft = $false
        Rejects { Publish-MetadataRenewal -Plan $renewalPlan -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -ControllerCiRunId 42 -Key $key -KeyId test-active -SourceDirectory $history -History $qualFixtureA.history } 'failed renewal upload'
        Assert (!$effects.Contains('publish')) 'Failed renewal must leave latest unchanged.'
        $failUpload = $false; $effects.Clear(); $draft = $false
        $latestRelease = @{ id = 101 }
        Rejects { Publish-MetadataRenewal -Plan $renewalPlan -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -ControllerCiRunId 42 -Key $key -KeyId test-active -SourceDirectory $history -History $qualFixtureA.history } 'a concurrent product/metadata latest promotion'
        Assert ($effects.Count -eq 0) 'Superseded latest must reject before any new tag or draft.'
        $latestRelease = $originalRelease
        $moveMainOnUpload = $true; $effects.Clear(); $draft = $false
        Rejects { Publish-MetadataRenewal -Plan $renewalPlan -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -ControllerCiRunId 42 -Key $key -KeyId test-active -SourceDirectory $history -History $qualFixtureA.history } 'renewal main advancing during upload'
        Assert (!$effects.Contains('publish')) 'Stale renewal cannot replace latest.'
        $moveMainOnUpload = $false; $main = $candidate; $effects.Clear(); $draft = $false
        $renewalPlan.controllerSha = 'd' * 40; $main = 'd' * 40
        $renewalProof = Get-Content "$renewalDirectory\release-provenance.json" -Raw | ConvertFrom-Json
        $renewalProof.controllerSha = 'd' * 40; $renewalProof.controllerCiRunId = 44
        $renewalProof | ConvertTo-Json -Depth 10 | Set-Content "$renewalDirectory\release-provenance.json"
        Publish-MetadataRenewal -Plan $renewalPlan -OriginalDirectory $fixture -RenewalDirectory $renewalDirectory -ControllerCiRunId 44 -Key $key -KeyId test-active -SourceDirectory $history -History $qualFixtureA.history
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'metadata-v0.1.0-123-1') 'Renewal must publish only an immutable metadata tag while preserving the original app version.'
        Assert ($createdBody -ceq "Metadata renewal only. Original app/package remains v0.1.0 at $candidate; no new app version. Bootstrap assets are byte-identical. Durable original Main validation qualification (900 attempt 1; cohort $candidate-900-1) and renewal provenance are recorded in release-provenance.json.") 'Post-cutover metadata renewal description must record durable original Main validation qualification truthfully without claiming fresh scale execution.'

        # Metadata renewal of a manual-CI product release must record honest manual-ci-dispatch description without claiming Main validation!
        $manualOrigQual = [ordered]@{
            source = 'manual-ci-dispatch'; relabeledAsMainValidation = $false
            authoritative = $true; productionQualified = $true; durableHistoryUsed = $false
            authority = 'owner-manual-ci-dispatch'; ciWorkflowPath = '.github/workflows/ci.yml'
            ciRunId = [long]420; ciRunAttempt = 2; originalReleaseWorkflowPath = '.github/workflows/release.yml'
            originalReleaseRunId = [long]780; originalReleaseRunAttempt = 1; mainValidationRun = $false
        }
        $manualProdMeta = [ordered]@{
            source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
            workflowPath = '.github/workflows/release.yml'; releaseRunId = [long]780; releaseRunAttempt = 1
            ciWorkflowPath = '.github/workflows/ci.yml'; candidate = $candidate; ciRunId = [long]420; ciRunAttempt = 2
            mainValidationRun = $false
        }
        $manualOrigDir = "$fixture-manual-orig"
        $manualRenDir = "$fixture-manual-ren"
        New-Item $manualOrigDir -ItemType Directory -Force | Out-Null
        foreach ($fn in @('geevensingh.OrgExplorer-win-Setup.exe', 'geevensingh.OrgExplorer-0.1.0-full.nupkg',
            'geevensingh.OrgExplorer-win-Portable.zip', 'releases.win.json', 'assets.win.json', 'RELEASES',
            'package-metadata.json', 'org-explorer-update.win-x64.json')) {
            Copy-Item -LiteralPath (Join-Path $fixture $fn) -Destination (Join-Path $manualOrigDir $fn)
        }
        New-ReleaseProvenance -Plan $plan -ReleaseDirectory $manualOrigDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualProdMeta
        $savedAssetRespForManualRen = $assetResponse; $savedReleasesForManualRen = $releases; $savedLatestForManualRen = $latestRelease; $savedUploadDirForManualRen = $uploadDirectory; $savedCurrentTagForManualRen = $currentTag
        $assetResponse = Get-Content "$manualOrigDir\release-provenance.json" -Raw
        $manualOriginalRelease = @{ id = 100; draft = $false; prerelease = $false; tag_name = 'v0.1.0'; published_at = [DateTimeOffset]::UtcNow.AddDays(-8).ToString('O')
            assets = @(Get-ReleaseInventory $manualOrigDir | ForEach-Object {
                @{ id = if ($_.fileName -ceq 'release-provenance.json') { 7 } else { 8 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
            }) }
        $releases = @($manualOriginalRelease); $latestRelease = $manualOriginalRelease; $uploadDirectory = $manualRenDir
        $manualRenState = Get-ReleasePublicationState
        $manualRenPlan = Get-MetadataRenewalPlan -State $manualRenState -Authorization $renewalAuthorization -ControllerRevision ('d' * 40) -RunId 124 -Attempt 1 -OriginalQualification $manualOrigQual
        New-MetadataRenewalArtifacts -OriginalDirectory $manualOrigDir -Destination $manualRenDir -Plan $manualRenPlan -Key $key -KeyId test-active -VerificationRunId 124 -ControllerCiRunId 44
        $manualRenReadApi = {
            param($Endpoint, $Paginate)
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/420/attempts/2') { return $qualFixtureA.ciExact }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/420/attempts/2/jobs?per_page=100') { return @(@{ jobs = $qualFixtureA.ciJobs }) }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/780/attempts/1') {
                return @{ id = 780; run_attempt = 1; path = '.github/workflows/release.yml'; event = 'workflow_dispatch'
                    head_branch = 'main'; head_sha = $newerSource; status = 'completed'; conclusion = 'success'
                    head_repository = @{ full_name = 'geevensingh/org-explorer' } }
            }
            if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/780/attempts/1/jobs?per_page=100') {
                return @(@{ jobs = @(
                    @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
                    @{ name = 'publish'; status = 'completed'; conclusion = 'success' },
                    @{ name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped' },
                    @{ name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped' }
                ) })
            }
            throw "Unexpected manual-CI renewal API endpoint: $Endpoint"
        }
        $effects.Clear(); $draft = $false; $main = 'd' * 40
        Publish-MetadataRenewal -Plan $manualRenPlan -OriginalDirectory $manualOrigDir -RenewalDirectory $manualRenDir -ControllerCiRunId 44 -Key $key -KeyId test-active -SourceDirectory $history -ReadApi $manualRenReadApi
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'metadata-v0.1.0-124-1' -and
            $createdBody -ceq "Metadata renewal only. Original app/package remains v0.1.0 at $candidate; no new app version. Bootstrap assets are byte-identical. Preserved owner-dispatched trusted main CI release provenance (release.yml run 780 attempt 1; CI run 420 attempt 2; Main validation not run) and renewal provenance are recorded in release-provenance.json.") `
            "Manual-CI metadata renewal must publish with honest owner-dispatched CI provenance wording.`nBody:`n$createdBody"
        $assetResponse = $savedAssetRespForManualRen; $releases = $savedReleasesForManualRen; $latestRelease = $savedLatestForManualRen; $uploadDirectory = $savedUploadDirForManualRen; $currentTag = $savedCurrentTagForManualRen
        Remove-Item $manualOrigDir, $manualRenDir -Recurse -Force
        $renewalProvenanceResponse = Get-Content "$renewalDirectory\release-provenance.json" -Raw
        $renewedRelease = @{ id = 99; tag_name = $currentTag; draft = $false; prerelease = $false; published_at = [DateTimeOffset]::UtcNow.ToString('O')
            assets = @(Get-ReleaseInventory $renewalDirectory | ForEach-Object {
                @{ id = if ($_.fileName -ceq 'release-provenance.json') { 9 } else { 10 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
            }) }
        $releases = @($originalRelease, $renewedRelease); $latestRelease = $renewedRelease
        Assert ((Get-LastSuccessfulRelease).sourceSha -ceq $candidate -and
            (Get-NextReleaseVersion -InitialVersion '0.1.0' -LastVersion (Get-LastSuccessfulRelease).version) -ceq '0.1.1') 'A genuinely generated metadata publication must preserve the original product baseline and next app version.'
        $releases = @($originalRelease); $latestRelease = $originalRelease
        Remove-Item $renewalDirectory -Recurse -Force

        # Pre-cutover historical product renewal context: no obsolete scale opt-out requirement; authenticates historical release.yml + ci.yml, and fails closed when historical verification run is missing!
        $sourceRoot = "$fixture-source"
        New-Item "$sourceRoot\src\OrgExplorer.Desktop" -ItemType Directory -Force | Out-Null
        @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
            keys = @(@{ keyId = 'test-active'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) }) } |
            ConvertTo-Json -Depth 5 | Set-Content "$sourceRoot\src\OrgExplorer.Desktop\update-trust.json"
        git -C $sourceRoot init --quiet
        git -C $sourceRoot add -- src\OrgExplorer.Desktop\update-trust.json
        git -C $sourceRoot -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Pre-cutover historical product without scale opt-out test'
        if ($LASTEXITCODE -ne 0) { throw 'Historical source commit failed.' }
        $histCandidate = (git -C $sourceRoot rev-parse HEAD).Trim()
        'controller change' | Set-Content "$sourceRoot\controller-note.txt"
        git -C $sourceRoot add -- controller-note.txt
        git -C $sourceRoot -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Trusted scheduled main controller ahead of product'
        if ($LASTEXITCODE -ne 0) { throw 'Controller commit failed.' }
        $controllerHead = (git -C $sourceRoot rev-parse HEAD).Trim()

        $candidate = $histCandidate; $main = $controllerHead; $run.head_sha = $histCandidate
        $histPlanObj = @{ sourceSha = $histCandidate; version = '0.1.0'; tag = 'v0.1.0'; lastSourceSha = ''; lastTag = '' }
        Remove-Item "$fixture\release-provenance.json"
        New-ReleaseProvenance -Plan $histPlanObj -ReleaseDirectory $fixture -CiRunId 42 -VerificationRunId 43
        $assetResponse = Get-Content "$fixture\release-provenance.json" -Raw
        $manifestResponse = Get-Content "$fixture\org-explorer-update.win-x64.json" -Raw
        $originalRelease.assets = @(Get-ReleaseInventory $fixture | ForEach-Object {
            @{ id = if ($_.fileName -ceq 'release-provenance.json') { 7 } else { 8 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
        })
        $histVerRun = @{
            id = 43; event = 'workflow_run'; head_branch = 'main'; head_sha = $histCandidate; status = 'completed'; conclusion = 'success'
            path = '.github/workflows/release.yml'; head_repository = @{ full_name = 'geevensingh/org-explorer' }
        }
        $histVerJobs = @(
            @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Thorough non-UI performance'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Rich combined normal and held-export saves'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Rich logical Join, delivery, reopen and navigation'; status = 'completed'; conclusion = 'success' },
            @{ name = 'scale / Complete scale acceptance union'; status = 'completed'; conclusion = 'success' },
            @{ name = 'publish'; status = 'completed'; conclusion = 'success' }
        )
        $histReadApi = {
            param($Endpoint, $Paginate)
            if ($Endpoint -match '/artifacts') { throw "Historical renewal must never query 30-day artifacts: $Endpoint" }
            switch -Regex ($Endpoint) {
                '/contents/\.github/workflows/ci\.yml\?ref=' { return @{ type = 'file'; path = '.github/workflows/ci.yml'; sha = 'a8070b98ddb256dbf6dfd8880c0ededfe9cdb369' } }
                '/actions/runs/42$' { return $script:run }
                '/actions/runs/42/jobs\?per_page=100$' { return @(@{ jobs = $script:historicalJobs }) }
                '/actions/runs/43$' { return $script:histVerRun }
                '/actions/runs/43/jobs\?per_page=100$' { return @(@{ jobs = $script:histVerJobs }) }
                default { throw "Unexpected historical readApi endpoint: $Endpoint" }
            }
        }
        $controllerRunObj = $run.Clone(); $controllerRunObj.id = 44; $controllerRunObj.head_sha = $controllerHead
        $savedControllerRun = $null
        # Temporarily map run 44 / ci workflow lookup to $controllerHead via $script:controllerHeadOverride
        $script:controllerHeadOverride = $controllerHead
        $effects.Clear()
        $context = Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi
        Assert ($context.plan.publish -and $context.plan.sourceSha -ceq $histCandidate -and $context.plan.controllerSha -ceq $controllerHead -and
            $context.controllerCiRunId -eq 44 -and $context.originalQualification.source -ceq 'historical-pre-cutover-release' -and
            !$context.originalQualification.relabeledAsMainValidation -and $effects.Count -eq 0) `
            'Scheduled evaluation must authenticate pre-cutover historical release separately from newer main controller without obsolete scale opt-out checks.'
        $missingCurrentCi = $true
        Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'a controller main without successful CI when renewal is due'
        $missingCurrentCi = $false
        $histVerRun.conclusion = 'failure'
        Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'a historical release whose original verification run cannot be authenticated'
        $histVerRun.conclusion = 'success'

        # Fresh (> 7 days remaining) manifest: missing controller CI must be a clean no-op, while release integrity / original qualification still fails closed!
        Remove-Item "$fixture\org-explorer-update.win-x64.json", "$fixture\release-provenance.json"
        $null = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active -Now ([DateTimeOffset]::UtcNow)
        New-ReleaseProvenance -Plan $histPlanObj -ReleaseDirectory $fixture -CiRunId 42 -VerificationRunId 43
        $assetResponse = Get-Content "$fixture\release-provenance.json" -Raw
        $manifestResponse = Get-Content "$fixture\org-explorer-update.win-x64.json" -Raw
        $originalRelease.assets = @(Get-ReleaseInventory $fixture | ForEach-Object {
            @{ id = if ($_.fileName -ceq 'release-provenance.json') { 7 } else { 8 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
        })
        $missingCurrentCi = $true
        $freshContext = Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi
        Assert (!$freshContext.plan.publish -and $null -eq $freshContext.controllerCiRunId -and
            $freshContext.originalQualification.source -ceq 'historical-pre-cutover-release') `
            'Scheduled evaluation with a fresh (> 7 days) manifest must return a clean no-op without failing on unpassed controller main CI.'
        $histVerRun.conclusion = 'failure'
        Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'an unauthenticated original qualification even when the manifest is fresh'
        $histVerRun.conclusion = 'success'
        $missingCurrentCi = $false

        # Distinct expired original product release (v0.1.0) + fresh latest metadata renewal release (metadata-v0.1.0-122-1):
        # missing controller CI must still return a clean publish=false no-op while validating both releases and unchanged bootstrap assets!
        Remove-Item "$fixture\org-explorer-update.win-x64.json", "$fixture\release-provenance.json"
        $null = New-SignedReleaseManifest -ReleaseDirectory $fixture -Version 0.1.0 -Key $key -KeyId test-active -Now ([DateTimeOffset]::UtcNow.AddDays(-20))
        New-ReleaseProvenance -Plan $histPlanObj -ReleaseDirectory $fixture -CiRunId 42 -VerificationRunId 43
        $assetResponse = Get-Content "$fixture\release-provenance.json" -Raw
        $manifestResponse = Get-Content "$fixture\org-explorer-update.win-x64.json" -Raw
        $originalRelease.assets = @(Get-ReleaseInventory $fixture | ForEach-Object {
            @{ id = if ($_.fileName -ceq 'release-provenance.json') { 7 } else { 8 }; name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
        })
        $releases = @($originalRelease); $latestRelease = $originalRelease
        $expiredContext = Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 122 -Attempt 1 -ReadApi $histReadApi
        Assert ($expiredContext.plan.publish -and $expiredContext.plan.publicationTag -ceq 'metadata-v0.1.0-122-1') 'Expired original product manifest must be due for renewal.'
        $freshRenewDir = "$fixture-fresh-renewal"
        try {
            New-MetadataRenewalArtifacts -OriginalDirectory $fixture -Destination $freshRenewDir -Plan $expiredContext.plan -Key $key -KeyId test-active -VerificationRunId 122 -ControllerCiRunId $expiredContext.controllerCiRunId
            $renewalProvenanceResponse = Get-Content "$freshRenewDir\release-provenance.json" -Raw
            $renewalManifestResponse = Get-Content "$freshRenewDir\org-explorer-update.win-x64.json" -Raw
            $freshRenewedRelease = @{
                id = 101; tag_name = $expiredContext.plan.publicationTag; draft = $false; prerelease = $false
                published_at = [DateTimeOffset]::UtcNow.ToString('O')
                assets = @(Get-ReleaseInventory $freshRenewDir | ForEach-Object {
                    @{ id = if ($_.fileName -ceq 'release-provenance.json') { 9 } elseif ($_.fileName -ceq 'org-explorer-update.win-x64.json') { 10 } else { 11 }
                       name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 }
                })
            }
            $releases = @($originalRelease, $freshRenewedRelease); $latestRelease = $freshRenewedRelease
            $missingCurrentCi = $true
            $renewedNoOpContext = Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi
            Assert (!$renewedNoOpContext.plan.publish -and $null -eq $renewedNoOpContext.controllerCiRunId -and
                $renewedNoOpContext.state.productRelease.id -eq 100 -and $renewedNoOpContext.state.publicationRelease.id -eq 101 -and
                $renewedNoOpContext.originalQualification.source -ceq 'historical-pre-cutover-release') `
                'Distinct expired product release and fresh renewal release must return publish=false without controller CI.'
            # Integrity checks must still fail closed on fresh no-op evaluations when controller CI is absent:
            $latestRelease = $originalRelease
            Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'a mismatched GitHub latest release even when renewal metadata is fresh'
            $latestRelease = $freshRenewedRelease
            $savedOriginalManifest = $manifestResponse
            $tamperedOriginalEnv = $savedOriginalManifest | ConvertFrom-Json
            $tamperedOriginalSig = [Convert]::FromBase64String($tamperedOriginalEnv.signature)
            $tamperedOriginalSig[0] = $tamperedOriginalSig[0] -bxor 0xff
            $tamperedOriginalEnv.signature = [Convert]::ToBase64String($tamperedOriginalSig)
            $manifestResponse = $tamperedOriginalEnv | ConvertTo-Json -Compress
            Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'an invalid original manifest signature even when renewal metadata is fresh'
            $manifestResponse = $savedOriginalManifest
            $savedRenewalAssets = $freshRenewedRelease.assets
            $savedRenewalProv = $renewalProvenanceResponse
            $freshRenewedRelease.assets = @($savedRenewalAssets | Where-Object { $_.name -cne 'RELEASES' })
            Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'an incomplete renewal release inventory even when renewal metadata is fresh'
            $tamperedBootSha = 'f' * 64
            $tamperedRenProvObj = $savedRenewalProv | ConvertFrom-Json
            ($tamperedRenProvObj.artifacts | Where-Object { $_.fileName -ceq 'geevensingh.OrgExplorer-win-Setup.exe' }).sha256 = $tamperedBootSha
            $renewalProvenanceResponse = $tamperedRenProvObj | ConvertTo-Json -Depth 10
            $freshRenewedRelease.assets = @($savedRenewalAssets | ForEach-Object {
                $copy = $_.Clone()
                if ($copy.name -ceq 'geevensingh.OrgExplorer-win-Setup.exe') { $copy.digest = "sha256:$tamperedBootSha" }
                $copy
            })
            Rejects { Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1 -ReadApi $histReadApi } 'a changed renewal bootstrap asset relative to the original product even when renewal metadata is fresh'
            $renewalProvenanceResponse = $savedRenewalProv
            $freshRenewedRelease.assets = $savedRenewalAssets
        } finally {
            $missingCurrentCi = $false
            $renewalManifestResponse = $null
            if (Test-Path $freshRenewDir) { Remove-Item $freshRenewDir -Recurse -Force }
        }

        $script:controllerHeadOverride = $null
        $releases = @()
        Assert (!(Get-MetadataRenewalContext -Root $sourceRoot -ControllerRevision $controllerHead -RunId 123 -Attempt 1).plan.publish) 'First scheduled evaluation without a public product must not require or fabricate an original source/release.'
        Remove-Item $sourceRoot -Recurse -Force

        # --- Release versioning provenance (versionDecision) persistence, inventory validation & legacy compatibility (#246) ---
        $candidate = $savedCandidate; $main = $newerSource; $run.head_sha = $candidate; $uploadDirectory = $null
        function New-VersionedFixtureDir([string]$Dir, [string]$Version) {
            if (Test-Path -LiteralPath $Dir) { Remove-Item -LiteralPath $Dir -Recurse -Force }
            New-Item -Path $Dir -ItemType Directory -Force | Out-Null
            $pkgName = "geevensingh.OrgExplorer-$Version-full.nupkg"
            foreach ($fn in @('geevensingh.OrgExplorer-win-Setup.exe', $pkgName, 'geevensingh.OrgExplorer-win-Portable.zip')) {
                [IO.File]::WriteAllBytes((Join-Path $Dir $fn), [Text.Encoding]::UTF8.GetBytes('abc'))
            }
            @(@{ RelativeFileName = 'geevensingh.OrgExplorer-win-Setup.exe'; Type = 'Installer' },
                @{ RelativeFileName = $pkgName; Type = 'Full' },
                @{ RelativeFileName = 'geevensingh.OrgExplorer-win-Portable.zip'; Type = 'Portable' }) |
                ConvertTo-Json | Set-Content (Join-Path $Dir 'assets.win.json') -Encoding utf8NoBOM
            "A9993E364706816ABA3E25717850C26C9CD0D89D $pkgName 3" | Set-Content (Join-Path $Dir 'RELEASES') -Encoding utf8NoBOM
            @{ Assets = @(@{ PackageId = 'geevensingh.OrgExplorer'; Type = 'Full'; Version = $Version; FileName = $pkgName; Size = 3
                SHA1 = 'A9993E364706816ABA3E25717850C26C9CD0D89D'; SHA256 = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' }) } |
                ConvertTo-Json -Depth 5 | Set-Content (Join-Path $Dir 'releases.win.json') -Encoding utf8NoBOM
            @{ schemaVersion = 1; appId = 'geevensingh.OrgExplorer'; version = $Version; platform = 'win-x64'; channel = 'win'
                artifacts = @(Get-ReleaseInventory $Dir) } |
                ConvertTo-Json -Depth 5 | Set-Content (Join-Path $Dir 'package-metadata.json') -Encoding utf8NoBOM
            $null = New-SignedReleaseManifest -ReleaseDirectory $Dir -Version $Version -Key $key -KeyId test-active
        }

        $vdDir = "$fixture-vd"
        $minorVersionDecision = [ordered]@{
            previousVersion = '0.1.9'
            resolvedVersion = '0.2.0'
            bump = 'minor'
            intents = @(
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-nav-history.json'
                    kind = 'minor'
                    summary = 'Add Back and Forward navigation'
                    rationale = 'User-visible browsing history.'
                },
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-sqlite-v2.json'
                    kind = 'breaking'
                    summary = 'Upgrade workspace SQLite format'
                    rationale = 'Pre-1.0 schema bump.'
                    contracts = @('workspace.sqlite')
                },
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-bridge-key.json'
                    kind = 'compatible-contract'
                    rationale = 'Additive bridge public key.'
                    contracts = @('update.trust')
                }
            )
            changedContracts = @('update.trust', 'workspace.sqlite')
        }
        $minorPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'
            version = '0.2.0'; tag = 'v0.2.0'; versionDecision = $minorVersionDecision
        }
        New-VersionedFixtureDir -Dir $vdDir -Version '0.2.0'
        New-ReleaseProvenance -Plan $minorPlan -ReleaseDirectory $vdDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $vdProv = Get-Content (Join-Path $vdDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert (($vdProv.PSObject.Properties.Name -ccontains 'versionDecision') -and
            $vdProv.versionDecision.previousVersion -ceq '0.1.9' -and
            $vdProv.versionDecision.resolvedVersion -ceq '0.2.0' -and
            $vdProv.versionDecision.bump -ceq 'minor' -and
            @($vdProv.versionDecision.intents).Count -eq 3 -and
            $vdProv.versionDecision.intents[0].path -ceq 'eng/release-intents/2026-12-09-nav-history.json' -and
            $vdProv.versionDecision.intents[0].summary -ceq 'Add Back and Forward navigation' -and
            $vdProv.versionDecision.intents[1].kind -ceq 'breaking' -and
            @($vdProv.versionDecision.intents[1].contracts) -ceq @('workspace.sqlite') -and
            !($vdProv.versionDecision.intents[2].PSObject.Properties.Name -ccontains 'summary') -and
            (@($vdProv.versionDecision.changedContracts) -join ',') -ceq 'update.trust,workspace.sqlite') `
            'New-ReleaseProvenance must persist complete versionDecision (previousVersion, resolvedVersion, bump, intents, changedContracts) into release-provenance.json.'
        Assert-ReleaseInventory -ReleaseDirectory $vdDir -Version '0.2.0' -Key $key -KeyId test-active

        # New-ReleaseProvenance must reject null or inconsistent versionDecision upfront.
        $badNewDir = "$fixture-vd-badnew"
        New-VersionedFixtureDir -Dir $badNewDir -Version '0.2.0'
        $badNullVdPlan = @{ sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'; version = '0.2.0'; tag = 'v0.2.0'; versionDecision = $null }
        Rejects { New-ReleaseProvenance -Plan $badNullVdPlan -ReleaseDirectory $badNewDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA) } 'null versionDecision in New-ReleaseProvenance'
        $badMismatchVdPlan = @{
            sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'; version = '0.2.0'; tag = 'v0.2.0'
            versionDecision = @{ previousVersion = '0.1.9'; resolvedVersion = '0.2.1'; bump = 'minor'; intents = @($minorVersionDecision.intents[0]); changedContracts = @() }
        }
        Rejects { New-ReleaseProvenance -Plan $badMismatchVdPlan -ReleaseDirectory $badNewDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA) } 'resolvedVersion mismatch in New-ReleaseProvenance'
        Remove-Item $badNewDir -Recurse -Force

        # Assert-ReleaseInventory must reject tampered versionDecision fields.
        $savedVdProvText = Get-Content (Join-Path $vdDir 'release-provenance.json') -Raw
        foreach ($tamperCase in @(
            @{ name = 'null-versionDecision'; edit = { param($p) $p.versionDecision = $null } },
            @{ name = 'extra-field'; edit = { param($p) $p.versionDecision | Add-Member -NotePropertyName extra -NotePropertyValue 1 } },
            @{ name = 'mismatched-resolvedVersion'; edit = { param($p) $p.versionDecision.resolvedVersion = '0.2.1' } },
            @{ name = 'mismatched-previousVersion'; edit = { param($p) $p.versionDecision.previousVersion = '0.1.8' } },
            @{ name = 'invalid-bump'; edit = { param($p) $p.versionDecision.bump = 'huge' } },
            @{ name = 'bump-contradicts-intents'; edit = { param($p) $p.versionDecision.bump = 'patch' } },
            @{ name = 'initial-with-lastTag'; edit = { param($p) $p.versionDecision.bump = 'initial'; $p.versionDecision.previousVersion = ''; $p.versionDecision.intents = @(); $p.versionDecision.changedContracts = @() } },
            @{ name = 'intents-not-array'; edit = { param($p) $p.versionDecision.intents = 'bad' } },
            @{ name = 'changedContracts-not-array'; edit = { param($p) $p.versionDecision.changedContracts = 'workspace.sqlite' } },
            @{ name = 'unaccounted-changedContract'; edit = { param($p) $p.versionDecision.changedContracts = @('update.trust', 'workspace.sqlite', 'import.schema') } },
            @{ name = 'invalid-intent-path'; edit = { param($p) $p.versionDecision.intents[0].path = '../evil.json' } },
            @{ name = 'compat-with-summary'; edit = { param($p) $p.versionDecision.intents[2] | Add-Member -NotePropertyName summary -NotePropertyValue 'Forbidden' } },
            @{ name = 'minor-with-targetVersion'; edit = { param($p) $p.versionDecision.intents[0] | Add-Member -NotePropertyName targetVersion -NotePropertyValue '1.0.0' } },
            @{ name = 'pre1-breaking-with-targetVersion'; edit = { param($p) $p.versionDecision.intents[1] | Add-Member -NotePropertyName targetVersion -NotePropertyValue '2.0.0' } },
            @{ name = 'minor-empty-contracts'; edit = { param($p) $p.versionDecision.intents[0] | Add-Member -NotePropertyName contracts -NotePropertyValue @() } },
            @{ name = 'breaking-empty-contracts'; edit = { param($p) $p.versionDecision.intents[1].contracts = @() } },
            @{ name = 'multiline-summary'; edit = { param($p) $p.versionDecision.intents[0].summary = "Line 1`nLine 2" } },
            @{ name = 'extra-intent-field'; edit = { param($p) $p.versionDecision.intents[0] | Add-Member -NotePropertyName extra -NotePropertyValue 'x' } }
        )) {
            $tp = $savedVdProvText | ConvertFrom-Json
            & $tamperCase.edit $tp
            $tp | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $vdDir 'release-provenance.json') -Encoding utf8NoBOM
            Rejects { Assert-ReleaseInventory -ReleaseDirectory $vdDir -Version '0.2.0' -Key $key -KeyId test-active } "tampered versionDecision ($($tamperCase.name))"
        }
        foreach ($emptyContractKind in @(
            @{ name = 'minor'; version = '0.2.0'; bump = 'minor'; intent = [ordered]@{ path = 'eng/release-intents/2026-12-09-empty-minor.json'; kind = 'minor'; summary = 'Feature'; rationale = 'Reason.'; contracts = @() } },
            @{ name = 'breaking'; version = '0.2.0'; bump = 'minor'; intent = [ordered]@{ path = 'eng/release-intents/2026-12-09-empty-breaking.json'; kind = 'breaking'; summary = 'Break'; rationale = 'Reason.'; contracts = @() } },
            @{ name = 'major'; version = '1.0.0'; bump = 'major'; intent = [ordered]@{ path = 'eng/release-intents/2026-12-09-empty-major.json'; kind = 'major'; summary = 'Graduate'; rationale = 'Reason.'; targetVersion = '1.0.0'; contracts = @() } }
        )) {
            $emptyContractsVd = [ordered]@{
                previousVersion  = '0.1.9'
                resolvedVersion  = $emptyContractKind.version
                bump             = $emptyContractKind.bump
                intents          = @($emptyContractKind.intent)
                changedContracts = @()
            }
            Rejects {
                Assert-ReleaseVersionDecisionFields -Record $emptyContractsVd -ExpectedResolvedVersion $emptyContractKind.version -ExpectedLastTag 'v0.1.9'
            } "Assert-ReleaseVersionDecisionFields empty contracts on $($emptyContractKind.name)"
        }
        $savedVdProvText | Set-Content (Join-Path $vdDir 'release-provenance.json') -NoNewline -Encoding utf8NoBOM

        # Get-PublishedReleaseProvenance / Get-LastSuccessfulRelease:
        # 1) Accepts valid published provenance WITH versionDecision;
        # 2) Rejects tampered versionDecision on published provenance;
        # 3) Remains backward-compatible with historical published provenance WITHOUT versionDecision!
        $customTagTargets['v0.2.0'] = $candidate
        $releases = @(@{ id = 201; draft = $false; prerelease = $false; published_at = '2026-12-09T00:00:00Z'
            tag_name = 'v0.2.0'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = $savedVdProvText
        $pubWithVd = Get-LastSuccessfulRelease
        Assert ($pubWithVd.version -ceq '0.2.0' -and $pubWithVd.versionDecision.bump -ceq 'minor' -and
            $pubWithVd.versionDecision.resolvedVersion -ceq '0.2.0' -and @($pubWithVd.versionDecision.intents).Count -eq 3) `
            'Get-PublishedReleaseProvenance must read valid published versionDecision provenance cleanly.'
        $tamperedPubVd = $savedVdProvText | ConvertFrom-Json
        $tamperedPubVd.versionDecision.resolvedVersion = '0.9.9'
        $assetResponse = $tamperedPubVd | ConvertTo-Json -Depth 10
        Rejects { Get-LastSuccessfulRelease } 'published provenance with mismatched versionDecision.resolvedVersion'
        $tamperedPubVd2 = $savedVdProvText | ConvertFrom-Json
        $tamperedPubVd2.versionDecision.bump = 'invalid'
        $assetResponse = $tamperedPubVd2 | ConvertTo-Json -Depth 10
        Rejects { Get-LastSuccessfulRelease } 'published provenance with invalid versionDecision.bump'

        # Legacy historical published provenance omitting versionDecision remains readable!
        $customTagTargets['v0.1.9'] = $previousSource
        $releases = @(@{ id = 200; draft = $false; prerelease = $false; published_at = '2026-11-15T00:00:00Z'
            tag_name = 'v0.1.9'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v0.1.9'; version = '0.1.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $pubLegacy = Get-LastSuccessfulRelease
        Assert ($pubLegacy.version -ceq '0.1.9' -and $pubLegacy.sourceSha -ceq $previousSource -and
            !($pubLegacy.PSObject.Properties.Name -ccontains 'versionDecision')) `
            'Get-PublishedReleaseProvenance must remain backward-compatible with historical releases lacking versionDecision.'
        $releases = @()
        Remove-Item $vdDir -Recurse -Force

        # --- GitHub Release highlights (minor/major), unchanged patch/initial bodies, manual-CI parity & versionDecision agreement (#246) ---
        $hlDir = "$fixture-hl"
        $injectionSummary = 'Ship [link](https://evil.invalid) <script>alert(1)</script> `code` ``ticks`` @owner #64 :smile: café 🚀 ~strike~ | \'
        $expectedInjectionHighlight = '``` Ship [link](https://evil.invalid) <script>alert(1)</script> `code` ``ticks`` @owner #64 :smile: café 🚀 ~strike~ | \ ```'
        $hlMinorVd = [ordered]@{
            previousVersion = '0.1.9'
            resolvedVersion = '0.2.0'
            bump = 'minor'
            intents = @(
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-nav-history.json'
                    kind = 'minor'
                    summary = $injectionSummary
                    rationale = 'User-visible browsing capability.'
                },
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-sqlite-v2.json'
                    kind = 'breaking'
                    summary = 'Upgrade workspace SQLite format'
                    rationale = 'Pre-1.0 schema bump.'
                    contracts = @('workspace.sqlite')
                },
                [ordered]@{
                    path = 'eng/release-intents/2026-12-09-bridge-key.json'
                    kind = 'compatible-contract'
                    rationale = 'Additive bridge public key.'
                    contracts = @('update.trust')
                }
            )
            changedContracts = @('update.trust', 'workspace.sqlite')
        }
        $hlMinorPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'
            version = '0.2.0'; tag = 'v0.2.0'; versionDecision = $hlMinorVd
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '0.2.0'
        New-ReleaseProvenance -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $customTagTargets['v0.1.9'] = $previousSource
        $customTagTargets['v0.2.0'] = $candidate
        $releases = @(@{ id = 200; draft = $false; prerelease = $false; published_at = '2026-11-15T00:00:00Z'
            tag_name = 'v0.1.9'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v0.1.9'; version = '0.1.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $uploadDirectory = $hlDir
        $main = $newerSource

        # Fail-closed versionDecision agreement checks BEFORE tag/draft creation (zero side effects).
        $savedHlProvText = Get-Content (Join-Path $hlDir 'release-provenance.json') -Raw
        $strippedVdProv = $savedHlProvText | ConvertFrom-Json
        $strippedVdProv.PSObject.Properties.Remove('versionDecision')
        $strippedVdProv | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $hlDir 'release-provenance.json') -Encoding utf8NoBOM
        $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        } 'plan with versionDecision when release-provenance.json omits versionDecision'
        Assert ($effects.Count -eq 0 -and !$draft) 'Missing provenance versionDecision must fail before tag or draft creation.'

        $alteredRationaleProv = $savedHlProvText | ConvertFrom-Json
        $alteredRationaleProv.versionDecision.intents[0].rationale = 'Tampered rationale.'
        $alteredRationaleProv | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $hlDir 'release-provenance.json') -Encoding utf8NoBOM
        $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        } 'provenance versionDecision disagreeing with plan versionDecision'
        Assert ($effects.Count -eq 0 -and !$draft) 'Mismatched provenance versionDecision must fail before tag or draft creation.'

        $savedHlProvText | Set-Content (Join-Path $hlDir 'release-provenance.json') -NoNewline -Encoding utf8NoBOM
        $planWithoutVd = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'
            version = '0.2.0'; tag = 'v0.2.0'
        }
        $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $planWithoutVd -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        } 'provenance with versionDecision when plan omits versionDecision'
        Assert ($effects.Count -eq 0 -and !$draft) 'Unexpected provenance versionDecision must fail before tag or draft creation.'

        # Automatic Main validation minor release: prepends safe Release highlights above Changes since the last successful release.
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        $expectedMinorHeaderAndChanges = @(
            '## Release highlights'
            ''
            '**Release version:** `v0.1.9` -> `v0.2.0` (`minor`)'
            ''
            "- $expectedInjectionHighlight"
            '- ` Upgrade workspace SQLite format `'
            ''
            '## Changes since the last successful release'
            ''
            "Since [v0.1.9](https://github.com/geevensingh/org-explorer/releases/tag/v0.1.9). [Full comparison](https://github.com/geevensingh/org-explorer/compare/$previousSource...$candidate)."
            ''
            $expectedPendingChanges
            ''
            '## Technical provenance'
            ''
            "Source commit: $expectedSubject"
        ) -join "`n"
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v0.2.0' -and
            $createdBody -ceq "$expectedMinorHeaderAndChanges`n`n$expectedProvenance" -and
            !$createdBody.Contains('Additive bridge public key')) `
            "Minor release must prepend safe Release highlights above Changes since the last successful release without compatible-contract entries.`nActual:`n$createdBody"

        # Manual CI dispatch minor release parity: exact same Release highlights and versionDecision provenance!
        Remove-Item (Join-Path $hlDir 'release-provenance.json')
        New-ReleaseProvenance -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualMeta
        $hlManualProv = Get-Content (Join-Path $hlDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert ($hlManualProv.manualCiDispatch.source -ceq 'manual-ci-dispatch' -and
            $hlManualProv.versionDecision.bump -ceq 'minor' -and
            $hlManualProv.versionDecision.resolvedVersion -ceq '0.2.0' -and
            @($hlManualProv.versionDecision.intents).Count -eq 3) `
            'Manual CI dispatch provenance must persist the exact same versionDecision as automatic Main validation.'
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v0.2.0' -and
            $createdBody -ceq "$expectedMinorHeaderAndChanges`n`n$expectedManualFooter") `
            "Manual CI dispatch minor release must render identical Release highlights with honest manual-CI provenance footer.`nActual:`n$createdBody"

        # Manual CI dispatch also fails closed on versionDecision mismatch with zero side effects!
        $tamperedManualVdProv = Get-Content (Join-Path $hlDir 'release-provenance.json') -Raw | ConvertFrom-Json
        $tamperedManualVdProv.versionDecision.intents[0].rationale = 'Tampered manual rationale.'
        $tamperedManualVdProv | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $hlDir 'release-provenance.json') -Encoding utf8NoBOM
        $effects.Clear(); $draft = $false
        Rejects {
            Publish-Release -Plan $hlMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
                -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        } 'manual CI dispatch provenance versionDecision disagreeing with plan versionDecision'
        Assert ($effects.Count -eq 0 -and !$draft) 'Mismatched manual CI versionDecision must fail before tag or draft creation.'

        # Reserved minor tag step (0.1.9 -> 0.2.1 when v0.2.0 was reserved): valid provenance and highlights report resolved v0.2.1 (minor).
        $hlReservedMinorVd = [ordered]@{
            previousVersion = '0.1.9'; resolvedVersion = '0.2.1'; bump = 'minor'
            intents = @([ordered]@{
                path = 'eng/release-intents/2026-12-09-nav-history.json'
                kind = 'minor'; summary = 'Add Back and Forward navigation'; rationale = 'User-visible browsing capability.'
            })
            changedContracts = @()
        }
        $hlReservedMinorPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'
            version = '0.2.1'; tag = 'v0.2.1'; versionDecision = $hlReservedMinorVd
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '0.2.1'
        New-ReleaseProvenance -Plan $hlReservedMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $customTagTargets['v0.2.1'] = $candidate
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlReservedMinorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v0.2.1' -and
            $createdBody.StartsWith("## Release highlights`n`n**Release version:** ``v0.1.9`` -> ``v0.2.1`` (``minor``)`n`n- `` Add Back and Forward navigation ```n`n## Changes since the last successful release", [StringComparison]::Ordinal)) `
            "Reserved-tag minor release must validate and show exact resolved v0.2.1 (minor) in Release highlights.`nActual:`n$createdBody"

        # Major 1.0.0 graduation release on BOTH automatic Main validation and manual CI dispatch!
        $hlMajorVd = [ordered]@{
            previousVersion = '0.4.2'
            resolvedVersion = '1.0.0'
            bump = 'major'
            intents = @(
                [ordered]@{
                    path = 'eng/release-intents/2026-12-10-graduate-v1.json'
                    kind = 'major'
                    summary = 'Graduate Org explorer to 1.0.0'
                    rationale = 'Owner-approved v1.0.0 milestone.'
                    targetVersion = '1.0.0'
                }
            )
            changedContracts = @()
        }
        $hlMajorPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.4.2'
            version = '1.0.0'; tag = 'v1.0.0'; versionDecision = $hlMajorVd
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '1.0.0'
        New-ReleaseProvenance -Plan $hlMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $customTagTargets['v0.4.2'] = $previousSource
        $customTagTargets['v1.0.0'] = $candidate
        $releases = @(@{ id = 202; draft = $false; prerelease = $false; published_at = '2026-11-20T00:00:00Z'
            tag_name = 'v0.4.2'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v0.4.2'; version = '0.4.2'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        $expectedMajorHeaderAndChanges = @(
            '## Release highlights'
            ''
            '**Release version:** `v0.4.2` -> `v1.0.0` (`major`)'
            ''
            '- ` Graduate Org explorer to 1.0.0 `'
            ''
            '## Changes since the last successful release'
            ''
            "Since [v0.4.2](https://github.com/geevensingh/org-explorer/releases/tag/v0.4.2). [Full comparison](https://github.com/geevensingh/org-explorer/compare/$previousSource...$candidate)."
            ''
            $expectedPendingChanges
            ''
            '## Technical provenance'
            ''
            "Source commit: $expectedSubject"
        ) -join "`n"
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v1.0.0' -and
            $createdBody -ceq "$expectedMajorHeaderAndChanges`n`n$expectedProvenance") `
            "Major graduation release must render Release highlights with version transition and major bump level.`nActual:`n$createdBody"

        Remove-Item (Join-Path $hlDir 'release-provenance.json')
        New-ReleaseProvenance -Plan $hlMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualMeta
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v1.0.0' -and
            $createdBody -ceq "$expectedMajorHeaderAndChanges`n`n$expectedManualFooter") `
            "Manual CI dispatch major release must match automatic Release highlights.`nActual:`n$createdBody"

        # Post-1.0 breaking release (v1.2.3 -> v2.0.0) resolves major and renders Release highlights!
        $hlBreakingMajorVd = [ordered]@{
            previousVersion = '1.2.3'
            resolvedVersion = '2.0.0'
            bump = 'major'
            intents = @(
                [ordered]@{
                    path = 'eng/release-intents/2026-12-11-protocol-v2.json'
                    kind = 'breaking'
                    summary = 'Require signed update protocol v2'
                    rationale = 'Incompatible update protocol change on >= 1.0.0.'
                    targetVersion = '2.0.0'
                    contracts = @('update.protocol')
                }
            )
            changedContracts = @('update.protocol')
        }
        $hlBreakingMajorPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v1.2.3'
            version = '2.0.0'; tag = 'v2.0.0'; versionDecision = $hlBreakingMajorVd
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '2.0.0'
        New-ReleaseProvenance -Plan $hlBreakingMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $customTagTargets['v1.2.3'] = $previousSource
        $customTagTargets['v2.0.0'] = $candidate
        $releases = @(@{ id = 203; draft = $false; prerelease = $false; published_at = '2026-11-22T00:00:00Z'
            tag_name = 'v1.2.3'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v1.2.3'; version = '1.2.3'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlBreakingMajorPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and $currentTag -ceq 'v2.0.0' -and
            $createdBody.StartsWith("## Release highlights`n`n**Release version:** ``v1.2.3`` -> ``v2.0.0`` (``major``)`n`n- `` Require signed update protocol v2 ```n`n## Changes since the last successful release", [StringComparison]::Ordinal)) `
            "Post-1.0 breaking release must render major Release highlights.`nActual:`n$createdBody"

        # Patch release (even with compatible-contract intent) and initial release must keep exact pre-feature body starting with Changes since the last successful release!
        $hlPatchVd = [ordered]@{
            previousVersion = '0.1.9'
            resolvedVersion = '0.1.10'
            bump = 'patch'
            intents = @(
                [ordered]@{
                    path = 'eng/release-intents/2026-12-12-bridge-key.json'
                    kind = 'compatible-contract'
                    rationale = 'Additive bridge key.'
                    contracts = @('update.trust')
                }
            )
            changedContracts = @('update.trust')
        }
        $hlPatchPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = $previousSource; lastTag = 'v0.1.9'
            version = '0.1.10'; tag = 'v0.1.10'; versionDecision = $hlPatchVd
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '0.1.10'
        New-ReleaseProvenance -Plan $hlPatchPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $customTagTargets['v0.1.10'] = $candidate
        $releases = @(@{ id = 200; draft = $false; prerelease = $false; published_at = '2026-11-15T00:00:00Z'
            tag_name = 'v0.1.9'; assets = @(@{ name = 'release-provenance.json'; id = 7 }) })
        $assetResponse = @{ schemaVersion = 1; sourceSha = $previousSource; tag = 'v0.1.9'; version = '0.1.9'; ciRunId = 40; verificationRunId = 41 } | ConvertTo-Json
        $expectedPatchBodyCore = @(
            '## Changes since the last successful release'
            ''
            "Since [v0.1.9](https://github.com/geevensingh/org-explorer/releases/tag/v0.1.9). [Full comparison](https://github.com/geevensingh/org-explorer/compare/$previousSource...$candidate)."
            ''
            $expectedPendingChanges
            ''
            '## Technical provenance'
            ''
            "Source commit: $expectedSubject"
        ) -join "`n"
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlPatchPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and
            $createdBody -ceq "$expectedPatchBodyCore`n`n$expectedProvenance" -and
            !$createdBody.Contains('## Release highlights')) `
            "Patch release must keep exact existing layout without Release highlights.`nActual:`n$createdBody"

        Remove-Item (Join-Path $hlDir 'release-provenance.json')
        New-ReleaseProvenance -Plan $hlPatchPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 780 -ManualCiDispatch $manualMeta
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlPatchPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ManualCiDispatch -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and
            $createdBody -ceq "$expectedPatchBodyCore`n`n$expectedManualFooter" -and
            !$createdBody.Contains('## Release highlights')) `
            "Manual CI dispatch patch release must keep exact existing layout without Release highlights.`nActual:`n$createdBody"

        $hlInitialPlan = [ordered]@{
            publish = $true; sourceSha = $candidate; lastSourceSha = ''; lastTag = ''
            version = '0.1.0'; tag = 'v0.1.0'
            versionDecision = [ordered]@{ previousVersion = ''; resolvedVersion = '0.1.0'; bump = 'initial'; intents = @(); changedContracts = @() }
        }
        New-VersionedFixtureDir -Dir $hlDir -Version '0.1.0'
        New-ReleaseProvenance -Plan $hlInitialPlan -ReleaseDirectory $hlDir -CiRunId 420 -VerificationRunId 900 -Qualification (Get-FixtureUpstreamSummary $qualFixtureA)
        $releases = @()
        $effects.Clear(); $draft = $false
        Publish-Release -Plan $hlInitialPlan -ReleaseDirectory $hlDir -CiRunId 420 -Key $key -KeyId test-active -Root $history `
            -ValidationRunId 900 -ValidationRunAttempt 1 -HistoryRemote $qualRemoteA -AllowLocalFixture
        Assert (($effects -join ',') -ceq 'tag,draft,upload,publish' -and
            $createdBody -ceq $expectedFirstChanges -and
            !$createdBody.Contains('## Release highlights')) `
            "Initial release with versionDecision must keep exact existing first-release layout.`nActual:`n$createdBody"

        $uploadDirectory = $null
        Remove-Item $hlDir -Recurse -Force

        # --- Non-publishing release rehearsal flow on a candidate repo carrying Release intents (#246) ---
        $rehRepo = "$fixture-reh-repo"
        $rehRelDir = "$fixture-reh-rel"
        $rehRenDir = "$fixture-reh-ren"
        New-Item -Path (Join-Path $rehRepo 'src\OrgExplorer.Desktop'), (Join-Path $rehRepo 'eng\release-intents') -ItemType Directory -Force | Out-Null
        git -C $rehRepo init --quiet -b feature-intents
        '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>' |
            Set-Content (Join-Path $rehRepo 'src\OrgExplorer.Desktop\OrgExplorer.Desktop.csproj') -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"minor","summary":"Add feature in PR branch","rationale":"User-visible feature."}' |
            Set-Content (Join-Path $rehRepo 'eng\release-intents\2026-12-09-pr-minor.json') -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"breaking","summary":"Pre-1.0 schema update","rationale":"Breaking pre-1.0 contract update.","contracts":["workspace.sqlite"]}' |
            Set-Content (Join-Path $rehRepo 'eng\release-intents\2026-12-09-pr-breaking.json') -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"major","summary":"Graduate to 1.0.0","rationale":"Owner-approved graduation.","targetVersion":"1.0.0"}' |
            Set-Content (Join-Path $rehRepo 'eng\release-intents\2026-12-09-pr-major.json') -Encoding utf8NoBOM
        '{"schemaVersion":1,"kind":"compatible-contract","rationale":"Additive signing key.","contracts":["update.trust"]}' |
            Set-Content (Join-Path $rehRepo 'eng\release-intents\2026-12-09-pr-compat.json') -Encoding utf8NoBOM
        git -C $rehRepo add --all
        git -C $rehRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Candidate branch with valid minor, breaking, major 1.0.0, and compatible-contract Release intents'
        if ($LASTEXITCODE -ne 0) { throw 'Rehearsal candidate repo commit failed.' }
        $rehCandSha = (git -C $rehRepo rev-parse HEAD).Trim()

        # Rehearsal planning has NO -LastRelease and requires ZERO live GitHub Release queries!
        $effects.Clear()
        $rehPlan = Get-ReleasePlan -Root $rehRepo -Candidate $rehCandSha
        Assert ($rehPlan.publish -and $rehPlan.version -ceq '0.1.0' -and $rehPlan.tag -ceq 'v0.1.0' -and
            $rehPlan.versionDecision.bump -ceq 'initial' -and $rehPlan.versionDecision.previousVersion -ceq '' -and
            $rehPlan.versionDecision.resolvedVersion -ceq '0.1.0' -and
            @($rehPlan.versionDecision.intents).Count -eq 0 -and @($rehPlan.versionDecision.changedContracts).Count -eq 0 -and
            $effects.Count -eq 0) `
            'Rehearsal Get-ReleasePlan without -LastRelease must succeed deterministically on a candidate branch carrying minor/breaking/major(1.0.0)/compatible-contract Release intents without live GitHub queries.'

        New-VersionedFixtureDir -Dir $rehRelDir -Version $rehPlan.version
        Remove-Item (Join-Path $rehRelDir 'org-explorer-update.win-x64.json')
        $rehManifest = New-SignedReleaseManifest -ReleaseDirectory $rehRelDir -Version $rehPlan.version -Key $key -KeyId test-active -Now ([DateTimeOffset]::UtcNow.AddDays(-8))
        New-ReleaseProvenance -Plan $rehPlan -ReleaseDirectory $rehRelDir -CiRunId 950 -VerificationRunId 951
        Assert-ReleaseInventory -ReleaseDirectory $rehRelDir -Version $rehPlan.version -Key $key -KeyId test-active
        $rehProv = Get-Content (Join-Path $rehRelDir 'release-provenance.json') -Raw | ConvertFrom-Json
        Assert ($rehProv.versionDecision.bump -ceq 'initial' -and $rehProv.versionDecision.resolvedVersion -ceq '0.1.0') `
            'Rehearsal release-provenance.json must persist valid initial versionDecision.'

        $rehTrustFile = Join-Path $rehRepo 'ephemeral-trust.json'
        @{ schemaVersion = 1; manifestUrl = 'https://github.com/geevensingh/org-explorer/releases/latest/download/org-explorer-update.win-x64.json'
            keys = @(@{ keyId = 'test-active'; algorithm = 'ES256'; publicKey = [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) }) } |
            ConvertTo-Json -Depth 5 | Set-Content $rehTrustFile -Encoding utf8NoBOM
        $rehOrigAssets = @(Get-ReleaseInventory $rehRelDir | ForEach-Object { @{ name = $_.fileName; size = $_.size; digest = 'sha256:' + $_.sha256 } })
        $rehOrigRel = @{ id = 1; tag_name = $rehPlan.tag; assets = $rehOrigAssets }
        $rehState = @{ product = $rehProv; productRelease = $rehOrigRel; publication = $rehProv; publicationRelease = $rehOrigRel }
        Assert-PublishedReleaseInventory $rehOrigRel $rehProv
        $rehAuth = Read-ReleaseAuthorization -Text (Get-Content $rehManifest -Raw) -TrustFile $rehTrustFile -Product $rehProv
        $rehDiagQual = [ordered]@{
            source = 'diagnostic-rehearsal'; relabeledAsMainValidation = $false
            authoritative = $false; productionQualified = $false; referenceEligible = $false
            recordType = 'diagnostic-validation'; authority = 'diagnostic-manual'
            workflowPath = '.github/workflows/main-validation.yml'
            validationRunId = [long]951; validationRunAttempt = 1; cohortId = "$rehCandSha-951-1"
            qualificationPayloadSha256 = 'a' * 64
        }
        $rehRenPlan = Get-MetadataRenewalPlan -State $rehState -Authorization $rehAuth -ControllerRevision $rehCandSha `
            -RunId 950 -Attempt 1 -OriginalQualification $rehDiagQual -AllowDiagnosticRehearsal
        Assert ($rehRenPlan.publish -and $rehRenPlan.version -ceq '0.1.0') 'Rehearsal metadata renewal must retain initial rehearsal app version.'
        New-MetadataRenewalArtifacts -OriginalDirectory $rehRelDir -Destination $rehRenDir -Plan $rehRenPlan -Key $key `
            -KeyId test-active -VerificationRunId 950 -ControllerCiRunId 950 -AllowDiagnosticRehearsal
        $rehRenewedAuth = Read-ReleaseAuthorization -Text (Get-Content (Join-Path $rehRenDir 'org-explorer-update.win-x64.json') -Raw) -TrustFile $rehTrustFile -Product $rehProv
        Assert (!(Get-MetadataRenewalPlan -State $rehState -Authorization $rehRenewedAuth -ControllerRevision $rehCandSha `
            -RunId 950 -Attempt 1 -OriginalQualification $rehDiagQual -AllowDiagnosticRehearsal).publish) `
            'Freshly renewed rehearsal metadata must evaluate as an idempotent no-op.'

        # Malformed checked-in Release intent must still fail rehearsal planning closed.
        '{"schemaVersion":1,"kind":"minor","summary":"Invalid","rationale":"Extra key.","badField":true}' |
            Set-Content (Join-Path $rehRepo 'eng\release-intents\2026-12-09-pr-bad.json') -Encoding utf8NoBOM
        git -C $rehRepo add -- eng/release-intents/2026-12-09-pr-bad.json
        git -C $rehRepo -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Add invalid Release intent'
        $rehBadSha = (git -C $rehRepo rev-parse HEAD).Trim()
        Rejects { Get-ReleasePlan -Root $rehRepo -Candidate $rehBadSha } 'malformed Release intent during non-publishing release rehearsal'

        Remove-Item $rehRepo, $rehRelDir, $rehRenDir -Recurse -Force
    } finally { $key.Dispose() }
    Write-Host "PASS: $checks trusted publication checks."
} finally {
    if ($realOpenHealthHistory) { Set-Item Function:\Open-HealthHistory $realOpenHealthHistory }
    Remove-Item Function:\gh
    Remove-Item $fixture -Recurse -Force
    Remove-Item $history -Recurse -Force
    foreach ($rem in @($qualRemoteA, $qualRemoteB, $qualRemoteMerge)) {
        if (Test-Path $rem) { Remove-Item $rem -Recurse -Force }
    }
    if (Test-Path $qualWork) { Remove-Item $qualWork -Recurse -Force }
    if (Test-Path "$fixture-renewal") { Remove-Item "$fixture-renewal" -Recurse -Force }
    if (Test-Path "$fixture-source") { Remove-Item "$fixture-source" -Recurse -Force }
    if (Test-Path "$fixture-unavailable") { Remove-Item "$fixture-unavailable" -Recurse -Force }
    if (Test-Path "$fixture-shallow") { Remove-Item "$fixture-shallow" -Recurse -Force }
    if (Test-Path "$fixture-vd") { Remove-Item "$fixture-vd" -Recurse -Force }
    if (Test-Path "$fixture-vd-badnew") { Remove-Item "$fixture-vd-badnew" -Recurse -Force }
    if (Test-Path "$fixture-hl") { Remove-Item "$fixture-hl" -Recurse -Force }
    if (Test-Path "$fixture-reh-repo") { Remove-Item "$fixture-reh-repo" -Recurse -Force }
    if (Test-Path "$fixture-reh-rel") { Remove-Item "$fixture-reh-rel" -Recurse -Force }
    if (Test-Path "$fixture-reh-ren") { Remove-Item "$fixture-reh-ren" -Recurse -Force }
}
