[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Publish')][string]$Mode = 'Plan',
    [ValidatePattern('^[0-9a-f]{40}$')][string]$Candidate,
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
    [string]$ExpectedVersion,
    [string]$RepositoryRoot,
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$AllowLocalFixture,
    [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptRepoRoot = Split-Path $PSScriptRoot -Parent
if ($RepositoryRoot) {
    if (!$AllowLocalFixture) { throw '-RepositoryRoot is only permitted for isolated local contract fixtures.' }
    $root = $RepositoryRoot
} else {
    $root = $scriptRepoRoot
}
. "$PSScriptRoot\Release.ps1"
$releasePrivateValue = $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8
$env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null

Push-Location $root
$key = $null
try {
    if ($env:GITHUB_EVENT_NAME -cne 'workflow_run' -or $env:GITHUB_REPOSITORY -cne $ReleaseRepository -or
        $env:GITHUB_REF -cne 'refs/heads/main') {
        throw 'Production release runs only in the trusted main workflow_run path triggered by authoritative Main validation; use the secret-free verification bridge before merge.'
    }
    if (!$env:GITHUB_EVENT_PATH -or !(Test-Path -LiteralPath $env:GITHUB_EVENT_PATH -PathType Leaf)) {
        throw 'Release invocation lacks its triggering GitHub workflow_run event payload.'
    }
    $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
    if (!$event.workflow_run -or
        $event.workflow_run.id -ne $ValidationRunId -or
        $event.workflow_run.run_attempt -ne $ValidationRunAttempt -or
        $event.workflow_run.event -cnotin @('workflow_run', 'workflow_dispatch') -or
        $event.workflow_run.conclusion -cne 'success' -or
        $event.workflow_run.head_branch -cne 'main' -or
        $event.workflow_run.head_repository.full_name -cne $ReleaseRepository -or
        ($event.workflow_run.PSObject.Properties.Name -contains 'path' -and $event.workflow_run.path -cne '.github/workflows/main-validation.yml')) {
        throw 'Release invocation differs from its triggering authoritative Main validation workflow_run event.'
    }

    $revision = (Invoke-ReleaseGit $root @('rev-parse', 'HEAD')).Trim()
    if (@(Invoke-ReleaseGit $root @('status', '--porcelain')).Count -ne 0) {
        throw 'Release requires a clean checkout.'
    }
    $planHistory = $null
    $planHistoryDir = $null
    try {
    if ($Mode -eq 'Plan') {
        if ($env:GITHUB_WORKFLOW_SHA -and $revision -cne $env:GITHUB_WORKFLOW_SHA) {
            throw 'Release planning requires a clean checkout of the trusted main controller.'
        }
        $planHistoryDir = Join-Path $root ('.artifacts\rph-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
        $planHistory = Open-HealthHistory $planHistoryDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        $nonPub = Resolve-ReleaseNonPublishingMainValidation -ValidationRunId $ValidationRunId `
            -ValidationRunAttempt $ValidationRunAttempt -TriggerEvent $event.workflow_run.event `
            -History $planHistory -DownloadArtifact $DownloadArtifact
        if ($null -ne $nonPub) {
            $releasePrivateValue = $null
            New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
            $nonPubRecord = [ordered]@{
                schemaVersion = 1
                publish = $false
                authorized = $false
                nonPublishingSource = $true
                nonPublishingKind = $nonPub.kind
                authority = $nonPub.authority
                queueState = $nonPub.queueState
                validationRunId = $ValidationRunId
                validationRunAttempt = $ValidationRunAttempt
                reason = $nonPub.reason
            }
            $nonPubRecord | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
            if ($env:GITHUB_OUTPUT) {
                'publish=false' >> $env:GITHUB_OUTPUT
                'version=' >> $env:GITHUB_OUTPUT
                'candidate=' >> $env:GITHUB_OUTPUT
                'ci-run-id=' >> $env:GITHUB_OUTPUT
                'ci-run-attempt=' >> $env:GITHUB_OUTPUT
            }
            Write-Host $nonPub.reason
            if ($env:GITHUB_STEP_SUMMARY) {
                @(
                    '## Product release planning'
                    ''
                    '**No release published - non-publishing Main validation run.**'
                    ''
                    $nonPub.reason
                    ''
                    'Diagnostic, queue-status, and queued non-collecting Main validation runs never acquire production release authority.'
                ) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
            }
            return
        }
    } else {
        if (!$Candidate -or $revision -cne $Candidate) {
            throw 'Release publication requires a clean checkout of the exact qualified candidate.'
        }
    }

    $mainHead = (Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/heads/main").object.sha
    $null = Get-MainlineRevisionOrder -Root $root -MainRevision $mainHead

    $qualArgs = @{
        ValidationRunId = $ValidationRunId
        ValidationRunAttempt = $ValidationRunAttempt
        SourceDirectory = $root
        HistoryRemote = $HistoryRemote
        AllowLocalFixture = [bool]$AllowLocalFixture
    }
    if ($null -ne $planHistory) { $qualArgs.History = $planHistory }
    if ($Candidate) { $qualArgs.Candidate = $Candidate }
    $upstream = Assert-ReleaseUpstreamQualification @qualArgs
    } finally {
        if ($planHistoryDir -and (Test-Path -LiteralPath $planHistoryDir)) {
            Remove-Item -LiteralPath $planHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $resolvedCandidate = $upstream.candidate
    $ciRunId = $upstream.ciRunId

    $last = Get-LastSuccessfulRelease
    $reserved = @(Get-ReservedReleaseVersions)
    $plan = Get-ReleasePlan -Root $root -Candidate $resolvedCandidate -LastRelease $last -ReservedVersions $reserved -MainRevision $mainHead

    if ($Mode -eq 'Plan') {
        $releasePrivateValue = $null
        New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
        $planRecord = [ordered]@{
            schemaVersion = $plan.schemaVersion
            publish = $plan.publish
            sourceSha = $plan.sourceSha
            lastSourceSha = $plan.lastSourceSha
            lastTag = $plan.lastTag
            version = $plan.version
            tag = $plan.tag
            changedPaths = $plan.changedPaths
            reason = $plan.reason
            mainRevision = $mainHead
            validationRunId = $upstream.validationRunId
            validationRunAttempt = $upstream.validationRunAttempt
            ciRunId = $upstream.ciRunId
            ciRunAttempt = $upstream.ciRunAttempt
            qualificationPath = $upstream.qualificationPath
            qualificationCommit = $upstream.qualificationCommit
            qualificationPayloadSha256 = $upstream.qualificationPayloadSha256
        }
        $planRecord | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
        if ($env:GITHUB_OUTPUT) {
            "publish=$($plan.publish.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
            "version=$($plan.version)" >> $env:GITHUB_OUTPUT
            "candidate=$resolvedCandidate" >> $env:GITHUB_OUTPUT
            "ci-run-id=$ciRunId" >> $env:GITHUB_OUTPUT
            "ci-run-attempt=$($upstream.ciRunAttempt)" >> $env:GITHUB_OUTPUT
        }
        Write-Host "$($plan.reason) Candidate $resolvedCandidate (Main validation run $ValidationRunId/$ValidationRunAttempt, CI run $ciRunId/$($upstream.ciRunAttempt)); next unreserved version $($plan.version)."
        if ($env:GITHUB_STEP_SUMMARY) {
            Write-ReleasePlanSummary -Plan $plan -Path $env:GITHUB_STEP_SUMMARY -UpstreamQualification $upstream
        }
        return
    }

    if (!$plan.publish -or $ExpectedVersion -cne $plan.version -or $resolvedCandidate -cne $Candidate) {
        throw 'The publication plan, version, or qualified candidate changed; obtain fresh planning for the current candidate.'
    }

    $key = Open-ReleaseSigningKey -TrustFile "$root\src\OrgExplorer.Desktop\update-trust.json" `
        -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID -PrivateKeyBase64 $releasePrivateValue
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    & "$PSScriptRoot\Package-Windows.ps1" -Version $plan.version
    $release = Join-Path $root ".artifacts\installer\$($plan.version)\releases"
    & "$root\tests\Update.Trust.Tests.ps1" -Assembly ".artifacts\installer\$($plan.version)\publish\OrgExplorer.Desktop.dll" `
        -Configuration 'src\OrgExplorer.Desktop\update-trust.json'
    $null = New-SignedReleaseManifest -ReleaseDirectory $release -Version $plan.version -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunId -VerificationRunId $ValidationRunId -Qualification $upstream
    if ((Invoke-ReleaseGit $root @('rev-parse', 'HEAD')).Trim() -cne $Candidate -or
        @(Invoke-ReleaseGit $root @('status', '--porcelain')).Count -ne 0) { throw 'Candidate changed while packaging.' }
    Publish-Release -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunId -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID `
        -Root $root -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
        -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
} finally {
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    if ($key) { $key.Dispose() }
    Pop-Location
}
