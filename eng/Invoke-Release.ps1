[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Publish')][string]$Mode = 'Plan',
    [ValidatePattern('^[0-9a-f]{40}$')][string]$Candidate,
    [ValidateRange(0, [long]::MaxValue)][long]$ValidationRunId = 0,
    [ValidateRange(0, [int]::MaxValue)][int]$ValidationRunAttempt = 0,
    [string]$ExpectedVersion,
    [string]$RepositoryRoot,
    [string]$CandidateRoot,
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$AllowLocalFixture,
    [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$scriptRepoRoot = Split-Path $PSScriptRoot -Parent
if ($RepositoryRoot) {
    if (!$AllowLocalFixture) { throw '-RepositoryRoot is only permitted for isolated local contract fixtures.' }
    $root = (Resolve-Path -LiteralPath $RepositoryRoot).Path
} else {
    $root = $scriptRepoRoot
}
$candidateDir = if ($CandidateRoot) {
    if ($Mode -cne 'Publish') { throw '-CandidateRoot is only supported in Publish mode.' }
    (Resolve-Path -LiteralPath $CandidateRoot).Path
} else {
    $root
}
. "$PSScriptRoot\Release.ps1"
$SourcePolicyCache = New-SourcePolicyCache
$releasePrivateValue = $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8
$env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null

Push-Location $candidateDir
$key = $null
try {
    $isWorkflowRun = $env:GITHUB_EVENT_NAME -ceq 'workflow_run'
    $isScheduledSweep = $env:GITHUB_EVENT_NAME -ceq 'schedule'
    if ((!$isWorkflowRun -and !$isScheduledSweep) -or $env:GITHUB_REPOSITORY -cne $ReleaseRepository -or
        $env:GITHUB_REF -cne 'refs/heads/main') {
        throw 'Production release runs only in the trusted main workflow_run or scheduled main sweep path triggered by authoritative Main validation; use the secret-free verification bridge before merge.'
    }
    if ($isWorkflowRun) {
        if ($ValidationRunId -le 0 -or $ValidationRunAttempt -le 0) {
            throw 'workflow_run release invocation requires positive ValidationRunId and ValidationRunAttempt.'
        }
        if (!$env:GITHUB_EVENT_PATH -or !(Test-Path -LiteralPath $env:GITHUB_EVENT_PATH -PathType Leaf)) {
            throw 'Release invocation lacks its triggering GitHub workflow_run event payload.'
        }
        $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
        if (!$event.workflow_run -or
            $event.workflow_run.id -ne $ValidationRunId -or
            $event.workflow_run.run_attempt -ne $ValidationRunAttempt -or
            $event.workflow_run.event -cne 'workflow_run' -or
            $event.workflow_run.conclusion -cne 'success' -or
            $event.workflow_run.head_branch -cne 'main' -or
            $event.workflow_run.head_repository.full_name -cne $ReleaseRepository -or
            ($event.workflow_run.PSObject.Properties.Name -contains 'path' -and $event.workflow_run.path -cne '.github/workflows/main-validation.yml')) {
            throw 'Release invocation differs from its triggering authoritative Main validation workflow_run event.'
        }
    } else {
        if (!$env:GITHUB_RUN_ID -or $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]*\z') {
            throw 'Scheduled release sweep requires an authenticated GitHub Actions run ID.'
        }
        $schedRunId = [long]$env:GITHUB_RUN_ID
        $schedRun = Invoke-ReleaseApi "repos/$ReleaseRepository/actions/runs/$schedRunId"
        if (!$schedRun -or [long]$schedRun.id -ne $schedRunId -or
            $schedRun.event -cne 'schedule' -or
            $schedRun.path -cne '.github/workflows/release.yml' -or
            !(Test-ReleaseProperty $schedRun 'head_branch') -or $schedRun.head_branch -cne 'main' -or
            !(Test-ReleaseProperty $schedRun 'head_repository') -or $schedRun.head_repository.full_name -cne $ReleaseRepository) {
            throw 'Scheduled release sweep is not an authenticated main scheduled Product release run.'
        }
        if ($Mode -eq 'Publish' -and ($ValidationRunId -le 0 -or $ValidationRunAttempt -le 0)) {
            throw 'Scheduled release publication requires explicit planned ValidationRunId and ValidationRunAttempt.'
        }
    }

    $revision = (Invoke-ReleaseGit $root @('rev-parse', 'HEAD')).Trim()
    if (@(Invoke-ReleaseGit $root @('status', '--porcelain')).Count -ne 0) {
        throw 'Release requires a clean checkout.'
    }
    if ($Mode -eq 'Publish' -and $CandidateRoot) {
        if ($env:GITHUB_WORKFLOW_SHA -and $revision -cne $env:GITHUB_WORKFLOW_SHA) {
            throw 'Release publication requires a clean checkout of the trusted main controller.'
        }
        $candidateRevision = (Invoke-ReleaseGit $candidateDir @('rev-parse', 'HEAD')).Trim()
        if (@(Invoke-ReleaseGit $candidateDir @('status', '--porcelain')).Count -ne 0) {
            throw 'Release publication requires a clean candidate checkout.'
        }
    } else {
        $candidateRevision = $revision
    }
    $mainHead = (Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/heads/main").object.sha
    $mainline = Get-MainlineRevisionOrder -Root $candidateDir -MainRevision $mainHead
    $last = $null
    $planHistory = $null
    $planHistoryDir = $null
    $upstream = $null
    $skippedSweepCandidates = @()
    try {
    if ($Mode -eq 'Plan') {
        if ($env:GITHUB_WORKFLOW_SHA -and $revision -cne $env:GITHUB_WORKFLOW_SHA) {
            throw 'Release planning requires a clean checkout of the trusted main controller.'
        }
        $planHistoryDir = Join-Path $root ('.artifacts\rph-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
        $planHistory = Open-HealthHistory $planHistoryDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        if ($isWorkflowRun) {
            $nonPub = Resolve-ReleaseNonPublishingMainValidation -ValidationRunId $ValidationRunId `
                -ValidationRunAttempt $ValidationRunAttempt -TriggerEvent 'workflow_run' `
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
                    'validation-run-id=' >> $env:GITHUB_OUTPUT
                    'validation-run-attempt=' >> $env:GITHUB_OUTPUT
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
            $last = Get-LastSuccessfulRelease
            $pending = Select-PendingQualifiedMainCandidate -Root $root -History $planHistory -MainRevision $mainHead -LastRelease $last
            if ($null -eq $pending) {
                $releasePrivateValue = $null
                $noPendingReason = 'No pending qualified main-push candidate strictly ahead of the last successfully published product release.'
                New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
                [ordered]@{
                    schemaVersion = 1
                    publish = $false
                    scheduledSweep = $true
                    mainRevision = $mainHead
                    lastTag = if ($null -ne $last) { [string]$last.tag } else { '' }
                    lastSourceSha = if ($null -ne $last) { [string]$last.sourceSha } else { '' }
                    reason = $noPendingReason
                } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
                if ($env:GITHUB_OUTPUT) {
                    'publish=false' >> $env:GITHUB_OUTPUT
                    'version=' >> $env:GITHUB_OUTPUT
                    'candidate=' >> $env:GITHUB_OUTPUT
                    'ci-run-id=' >> $env:GITHUB_OUTPUT
                    'ci-run-attempt=' >> $env:GITHUB_OUTPUT
                    'validation-run-id=' >> $env:GITHUB_OUTPUT
                    'validation-run-attempt=' >> $env:GITHUB_OUTPUT
                }
                Write-Host $noPendingReason
                if ($env:GITHUB_STEP_SUMMARY) {
                    @(
                        '## Product release scheduled qualification sweep'
                        ''
                        '**No release published - no pending qualified candidate.**'
                        ''
                        $noPendingReason
                    ) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
                }
                return
            }
            $orderedCandidates = if ($pending.Contains('candidates') -and @($pending.candidates).Count -gt 0) {
                @($pending.candidates)
            } else { @($pending) }
            foreach ($cand in $orderedCandidates) {
                $candQualArgs = @{
                    Candidate = $cand.candidate
                    ValidationRunId = $cand.validationRunId
                    ValidationRunAttempt = $cand.validationRunAttempt
                    SourceDirectory = $root
                    History = $planHistory
                    HistoryRemote = $HistoryRemote
                    AllowLocalFixture = [bool]$AllowLocalFixture
                }
                try {
                    $upstream = Assert-ReleaseUpstreamQualification @candQualArgs
                    $ValidationRunId = $cand.validationRunId
                    $ValidationRunAttempt = $cand.validationRunAttempt
                    break
                } catch {
                    $isLiveNonPassing = ($null -ne $_.Exception.Data -and $_.Exception.Data['ReleaseLiveSourceNonPassing'] -eq $true)
                    if (!$isLiveNonPassing) { throw }
                    $skipNote = "Skipping qualified candidate $($cand.candidate) (Main validation run $($cand.validationRunId)/$($cand.validationRunAttempt)) because its live source execution is confirmed non-passing: $($_.Exception.Message)"
                    Write-Host $skipNote
                    $skippedSweepCandidates += [ordered]@{
                        candidate = $cand.candidate
                        validationRunId = $cand.validationRunId
                        validationRunAttempt = $cand.validationRunAttempt
                        reason = $_.Exception.Message
                    }
                }
            }
            if ($null -eq $upstream) {
                $releasePrivateValue = $null
                $allSkippedReason = 'All pending qualified main-push candidates were skipped because their live source CI or Main validation execution is confirmed non-passing.'
                New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
                [ordered]@{
                    schemaVersion = 1
                    publish = $false
                    scheduledSweep = $true
                    mainRevision = $mainHead
                    lastTag = if ($null -ne $last) { [string]$last.tag } else { '' }
                    lastSourceSha = if ($null -ne $last) { [string]$last.sourceSha } else { '' }
                    skippedCandidates = @($skippedSweepCandidates)
                    reason = $allSkippedReason
                } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
                if ($env:GITHUB_OUTPUT) {
                    'publish=false' >> $env:GITHUB_OUTPUT
                    'version=' >> $env:GITHUB_OUTPUT
                    'candidate=' >> $env:GITHUB_OUTPUT
                    'ci-run-id=' >> $env:GITHUB_OUTPUT
                    'ci-run-attempt=' >> $env:GITHUB_OUTPUT
                    'validation-run-id=' >> $env:GITHUB_OUTPUT
                    'validation-run-attempt=' >> $env:GITHUB_OUTPUT
                }
                Write-Host $allSkippedReason
                if ($env:GITHUB_STEP_SUMMARY) {
                    $skipLines = @($skippedSweepCandidates | ForEach-Object {
                        "- ``$($_.candidate)`` (run $($_.validationRunId)/$($_.validationRunAttempt)): $([Net.WebUtility]::HtmlEncode($_.reason))"
                    })
                    (@(
                        '## Product release scheduled qualification sweep'
                        ''
                        '**No release published - pending candidates skipped due to non-passing live source.**'
                        ''
                        $allSkippedReason
                        ''
                    ) + $skipLines) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
                }
                return
            }
        }
    } else {
        if (!$Candidate -or $candidateRevision -cne $Candidate) {
            throw 'Release publication requires a clean checkout of the exact qualified candidate.'
        }
    }

    if ($null -eq $upstream) {
        $qualArgs = @{
            ValidationRunId = $ValidationRunId
            ValidationRunAttempt = $ValidationRunAttempt
            SourceDirectory = $candidateDir
            HistoryRemote = $HistoryRemote
            AllowLocalFixture = [bool]$AllowLocalFixture
        }
        if ($null -ne $planHistory) { $qualArgs.History = $planHistory }
        if ($Candidate) { $qualArgs.Candidate = $Candidate }
        $upstream = Assert-ReleaseUpstreamQualification @qualArgs
    }
    } finally {
        if ($planHistoryDir -and (Test-Path -LiteralPath $planHistoryDir)) {
            Remove-Item -LiteralPath $planHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $resolvedCandidate = $upstream.candidate
    $ciRunId = $upstream.ciRunId

    if ($null -eq $last) { $last = Get-LastSuccessfulRelease }
    if ($Mode -eq 'Plan' -and $isWorkflowRun -and $null -ne $last) {
        if (!$mainline.order.ContainsKey($resolvedCandidate)) {
            throw "Candidate $resolvedCandidate is not on the first-parent mainline of trusted main ($mainHead). Off-mainline, side-parent, or force-pushed candidates cannot publish."
        }
        $lastSource = [string]$last.sourceSha
        if ($lastSource -cnotmatch '^[0-9a-f]{40}\z') {
            throw 'Last publication has invalid source provenance.'
        }
        if (!$mainline.order.ContainsKey($lastSource)) {
            throw "Last published app release $($last.tag) ($lastSource) is not on the first-parent mainline of trusted main ($mainHead). Owner must reconcile release history."
        }
        if ($mainline.order[$resolvedCandidate] -le $mainline.order[$lastSource]) {
            $releasePrivateValue = $null
            $noopReason = "Already published or superseded by a newer published release on main — expected no-op (candidate $resolvedCandidate; current published release $($last.tag) at $lastSource)."
            New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
            [ordered]@{
                schemaVersion = 1
                publish = $false
                alreadyPublishedOrSuperseded = $true
                sourceSha = $resolvedCandidate
                lastSourceSha = $lastSource
                lastTag = [string]$last.tag
                mainRevision = $mainHead
                validationRunId = $upstream.validationRunId
                validationRunAttempt = $upstream.validationRunAttempt
                ciRunId = $upstream.ciRunId
                ciRunAttempt = $upstream.ciRunAttempt
                reason = $noopReason
            } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
            if ($env:GITHUB_OUTPUT) {
                'publish=false' >> $env:GITHUB_OUTPUT
                'version=' >> $env:GITHUB_OUTPUT
                "candidate=$resolvedCandidate" >> $env:GITHUB_OUTPUT
                "ci-run-id=$ciRunId" >> $env:GITHUB_OUTPUT
                "ci-run-attempt=$($upstream.ciRunAttempt)" >> $env:GITHUB_OUTPUT
                "validation-run-id=$($upstream.validationRunId)" >> $env:GITHUB_OUTPUT
                "validation-run-attempt=$($upstream.validationRunAttempt)" >> $env:GITHUB_OUTPUT
            }
            Write-Host $noopReason
            if ($env:GITHUB_STEP_SUMMARY) {
                @(
                    '## Product release planning'
                    ''
                    '**No release published - expected no-op.**'
                    ''
                    $noopReason
                ) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
            }
            return
        }
    }
    $reserved = @(Get-ReservedReleaseVersions)
    $plan = Get-ReleasePlan -Root $candidateDir -Candidate $resolvedCandidate -LastRelease $last -ReservedVersions $reserved -MainRevision $mainHead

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
            skippedCandidates = @($skippedSweepCandidates)
        }
        $planRecord | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
        if ($env:GITHUB_OUTPUT) {
            "publish=$($plan.publish.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
            "version=$($plan.version)" >> $env:GITHUB_OUTPUT
            "candidate=$resolvedCandidate" >> $env:GITHUB_OUTPUT
            "ci-run-id=$ciRunId" >> $env:GITHUB_OUTPUT
            "ci-run-attempt=$($upstream.ciRunAttempt)" >> $env:GITHUB_OUTPUT
            "validation-run-id=$($upstream.validationRunId)" >> $env:GITHUB_OUTPUT
            "validation-run-attempt=$($upstream.validationRunAttempt)" >> $env:GITHUB_OUTPUT
        }
        Write-Host "$($plan.reason) Candidate $resolvedCandidate (Main validation run $ValidationRunId/$ValidationRunAttempt, CI run $ciRunId/$($upstream.ciRunAttempt)); next unreserved version $($plan.version)."
        if ($env:GITHUB_STEP_SUMMARY) {
            Write-ReleasePlanSummary -Plan $plan -Path $env:GITHUB_STEP_SUMMARY -UpstreamQualification $upstream
            if ($skippedSweepCandidates.Count -gt 0) {
                $skipLines = @($skippedSweepCandidates | ForEach-Object {
                    "- Skipped newer candidate ``$($_.candidate)`` (run $($_.validationRunId)/$($_.validationRunAttempt)) due to non-passing live source: $([Net.WebUtility]::HtmlEncode($_.reason))"
                })
                (@('', '### Skipped newer candidates during scheduled sweep', '') + $skipLines) -join "`n" |
                    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
            }
        }
        return
    }

    if (!$plan.publish -or $ExpectedVersion -cne $plan.version -or $resolvedCandidate -cne $Candidate) {
        throw 'The publication plan, version, or qualified candidate changed; obtain fresh planning for the current candidate.'
    }

    $key = Open-ReleaseSigningKey -TrustFile (Join-Path $candidateDir 'src\OrgExplorer.Desktop\update-trust.json') `
        -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID -PrivateKeyBase64 $releasePrivateValue
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    & (Join-Path $candidateDir 'eng\Package-Windows.ps1') -Version $plan.version
    $release = Join-Path $candidateDir ".artifacts\installer\$($plan.version)\releases"
    & (Join-Path $root 'tests\Update.Trust.Tests.ps1') -Assembly (Join-Path $candidateDir ".artifacts\installer\$($plan.version)\publish\OrgExplorer.Desktop.dll") `
        -Configuration (Join-Path $candidateDir 'src\OrgExplorer.Desktop\update-trust.json')
    $null = New-SignedReleaseManifest -ReleaseDirectory $release -Version $plan.version -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunId -VerificationRunId $ValidationRunId -Qualification $upstream
    if ((Invoke-ReleaseGit $candidateDir @('rev-parse', 'HEAD')).Trim() -cne $Candidate -or
        @(Invoke-ReleaseGit $candidateDir @('status', '--porcelain')).Count -ne 0) { throw 'Candidate changed while packaging.' }
    Publish-Release -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunId -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID `
        -Root $candidateDir -ValidationRunId $ValidationRunId -ValidationRunAttempt $ValidationRunAttempt `
        -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
} finally {
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    if ($key) { $key.Dispose() }
    Pop-Location
}
