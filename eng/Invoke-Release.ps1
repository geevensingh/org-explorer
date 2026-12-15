[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Publish')][string]$Mode = 'Plan',
    [AllowEmptyString()][string]$Candidate = '',
    [AllowEmptyString()][string]$CiRunId = '',
    [AllowEmptyString()][string]$CiRunAttempt = '1',
    [string]$ExpectedVersion,
    [switch]$SkipScale,
    [AllowEmptyString()][string]$HotfixReason = '',
    [string]$RepositoryRoot,
    [string]$CandidateRoot,
    [switch]$AllowLocalFixture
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
$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_relPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'Release.ps1'))
if ($null -eq $_ol -or $_ol.Value['Release.ps1'] -cne $_relPath) { . $_relPath }
$releasePrivateValue = $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8
$env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null

Push-Location $candidateDir
$key = $null
try {
    $triggerEvent = [string]$env:GITHUB_EVENT_NAME
    if ($triggerEvent -cnotin @('workflow_run', 'workflow_dispatch', 'schedule') -or
        $env:GITHUB_REPOSITORY -cne $ReleaseRepository -or
        $env:GITHUB_REF -cne 'refs/heads/main') {
        throw 'Production release runs only on main in the trusted workflow_run, schedule, or owner workflow_dispatch path; use standalone release-verification.yml before merge.'
    }
    $trimmedCandidate = if ($null -ne $Candidate) { $Candidate.Trim() } else { '' }
    if ($trimmedCandidate -and $trimmedCandidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Release candidate must be an exact 40-character lowercase commit SHA or blank.'
    }
    $trimmedCiId = if ($null -ne $CiRunId) { $CiRunId.Trim() } else { '' }
    $trimmedCiAttempt = if ([string]::IsNullOrWhiteSpace($CiRunAttempt)) { '1' } else { $CiRunAttempt.Trim() }
    $isScheduledPlan = $triggerEvent -ceq 'schedule' -and $Mode -eq 'Plan'
    if ($isScheduledPlan) {
        if (![string]::IsNullOrWhiteSpace($trimmedCiId) -or ![string]::IsNullOrWhiteSpace($trimmedCandidate)) {
            throw 'Scheduled release planning discovers the newest qualified main candidate from GitHub Actions and does not accept manual ci_run_id or candidate inputs.'
        }
        $ciRunIdNum = 0L
        $ciRunAttemptNum = 0
    } else {
        if ($trimmedCiId -cnotmatch '^[1-9][0-9]*\z') {
            throw "Release requires a positive integer ci_run_id, not '$CiRunId'."
        }
        if ($trimmedCiAttempt -cnotmatch '^[1-9][0-9]*\z') {
            throw "Release requires a positive integer ci_run_attempt, not '$CiRunAttempt'."
        }
        $ciRunIdNum = [long]$trimmedCiId
        $ciRunAttemptNum = [int]$trimmedCiAttempt
    }
    if (!$env:GITHUB_RUN_ID -or $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]*\z' -or
        !$env:GITHUB_RUN_ATTEMPT -or $env:GITHUB_RUN_ATTEMPT -cnotmatch '^[1-9][0-9]*\z') {
        throw 'Product release requires an authenticated GitHub Actions run ID and attempt.'
    }
    $releaseRunId = [long]$env:GITHUB_RUN_ID
    $releaseRunAttempt = [int]$env:GITHUB_RUN_ATTEMPT

    $event = $null
    if ($triggerEvent -ceq 'workflow_run') {
        if ($SkipScale -or ![string]::IsNullOrWhiteSpace($HotfixReason)) {
            throw 'skip_scale and hotfix_reason are only permitted on trusted main workflow_dispatch runs.'
        }
        if (!$env:GITHUB_EVENT_PATH -or !(Test-Path -LiteralPath $env:GITHUB_EVENT_PATH -PathType Leaf)) {
            throw 'workflow_run release invocation lacks its triggering GitHub event payload.'
        }
        $event = Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
        if (!$event.workflow_run -or
            [long]$event.workflow_run.id -le 0 -or
            [int]$event.workflow_run.run_attempt -lt 1 -or
            !(Test-ReleaseProperty $event.workflow_run 'head_sha') -or
            $event.workflow_run.head_sha -cnotmatch '^[0-9a-f]{40}\z' -or
            $event.workflow_run.event -cne 'push' -or
            $event.workflow_run.conclusion -cne 'success' -or
            $event.workflow_run.head_branch -cne 'main' -or
            $event.workflow_run.head_repository.full_name -cne $ReleaseRepository -or
            ((Test-ReleaseProperty $event.workflow_run 'path') -and $event.workflow_run.path -cne '.github/workflows/ci.yml')) {
            throw 'Release invocation differs from its triggering main-push Continuous integration workflow_run event.'
        }
        if ($Mode -eq 'Plan' -and (
            [long]$event.workflow_run.id -ne $ciRunIdNum -or
            [int]$event.workflow_run.run_attempt -ne $ciRunAttemptNum -or
            ($trimmedCandidate -and $event.workflow_run.head_sha -cne $trimmedCandidate))) {
            throw 'Release invocation differs from its triggering main-push Continuous integration workflow_run event.'
        }
    } elseif ($triggerEvent -ceq 'schedule') {
        if ($SkipScale -or ![string]::IsNullOrWhiteSpace($HotfixReason)) {
            throw 'skip_scale and hotfix_reason are only permitted on trusted main workflow_dispatch runs.'
        }
    }

    $null = Assert-ReleaseExecutionRun -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt -TriggerEvent $triggerEvent

    $rootState = Get-ReleaseCheckoutState $root
    $revision = $rootState.revision
    if ($rootState.dirty) { throw 'Release requires a clean checkout.' }
    if ($Mode -eq 'Publish') {
        if ($CandidateRoot) {
            if ($env:GITHUB_WORKFLOW_SHA -and $revision -cne $env:GITHUB_WORKFLOW_SHA) {
                throw 'Release publication requires a clean checkout of the trusted main controller.'
            }
            $candState = Get-ReleaseCheckoutState $candidateDir
            if ($candState.dirty) { throw 'Release publication requires a clean candidate checkout.' }
            $candidateRevision = $candState.revision
        } else {
            $candidateRevision = $revision
        }
        if (!$trimmedCandidate -or $candidateRevision -cne $trimmedCandidate) {
            throw 'Release publication requires a clean checkout of the exact qualified candidate.'
        }
    } elseif ($Mode -eq 'Plan' -and $env:GITHUB_WORKFLOW_SHA -and $revision -cne $env:GITHUB_WORKFLOW_SHA) {
        throw 'Release planning requires a clean checkout of the trusted main controller.'
    }

    $mainHead = (Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/heads/main").object.sha
    $mainline = Get-MainlineRevisionOrder -Root $candidateDir -MainRevision $mainHead
    $last = Get-LastSuccessfulRelease
    $lastSource = ''
    $lastIndex = -1
    if ($null -ne $last) {
        $lastSource = [string]$last.sourceSha
        if ($lastSource -cnotmatch '^[0-9a-f]{40}\z') {
            throw 'Last publication has invalid source provenance.'
        }
        if (!$mainline.order.ContainsKey($lastSource)) {
            throw "Last published app release $($last.tag) ($lastSource) is not on the first-parent mainline of trusted main ($mainHead). Owner must reconcile release history."
        }
        $lastIndex = $mainline.order[$lastSource]
    }

    if ($isScheduledPlan) {
        $qual = Resolve-NewestQualifiedMainCandidate -Mainline $mainline -AfterMainlineIndex $lastIndex `
            -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt -TriggerEvent 'schedule'
        if ($null -eq $qual) {
            $releasePrivateValue = $null
            $noopReason = if ($null -ne $last) {
                "No newer qualified main candidate ahead of $($last.tag) ($lastSource) — expected no-op."
            } else {
                'No qualified main-push CI candidate available on main — expected no-op.'
            }
            New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
            [ordered]@{
                schemaVersion = 1; publish = $false; noQualifiedMainCandidate = $true
                triggerEvent = $triggerEvent; sourceSha = ''
                lastSourceSha = $lastSource; lastTag = if ($null -ne $last) { [string]$last.tag } else { '' }
                mainRevision = $mainHead; ciRunId = $null; ciRunAttempt = $null
                releaseRunId = $releaseRunId; releaseRunAttempt = $releaseRunAttempt
                scaleVerified = $true; reason = $noopReason
            } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
            if ($env:GITHUB_OUTPUT) {
                'publish=false' >> $env:GITHUB_OUTPUT
                'version=' >> $env:GITHUB_OUTPUT
                'candidate=' >> $env:GITHUB_OUTPUT
                'ci_run_id=' >> $env:GITHUB_OUTPUT
                'ci_run_attempt=' >> $env:GITHUB_OUTPUT
                'skip_scale=false' >> $env:GITHUB_OUTPUT
                'hotfix_reason=' >> $env:GITHUB_OUTPUT
            }
            Write-Host $noopReason
            if ($env:GITHUB_STEP_SUMMARY) {
                @(
                    '## Product release planning'
                    ''
                    '**No release published - expected no-op.**'
                    ''
                    $noopReason
                ) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
            }
            return
        }
        $resolvedCandidate = $qual.candidate
        $ciRunIdNum = [long]$qual.ciRunId
        $ciRunAttemptNum = [int]$qual.ciRunAttempt
        Write-Host "Scheduled sweep selected newest qualified main candidate $resolvedCandidate (CI run $ciRunIdNum/$ciRunAttemptNum)."
    } else {
        $qual = Assert-ReleaseCiQualification -CiRunId $ciRunIdNum -CiRunAttempt $ciRunAttemptNum `
            -Candidate $trimmedCandidate -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt `
            -TriggerEvent $triggerEvent -SkipScale ([bool]$SkipScale) -HotfixReason $HotfixReason
        $resolvedCandidate = $qual.candidate
        if (!$mainline.order.ContainsKey($resolvedCandidate)) {
            throw "Candidate $resolvedCandidate is not on the first-parent mainline of trusted main ($mainHead). Off-mainline, side-parent, or force-pushed candidates cannot publish."
        }
        if ($Mode -eq 'Plan' -and $triggerEvent -ceq 'workflow_run') {
            $searchAfterIndex = [Math]::Max($mainline.order[$resolvedCandidate], $lastIndex)
            $newerQual = Resolve-NewestQualifiedMainCandidate -Mainline $mainline -AfterMainlineIndex $searchAfterIndex `
                -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt -TriggerEvent 'workflow_run'
            if ($null -ne $newerQual) {
                $triggerCandidate = $resolvedCandidate
                $triggerCiId = $ciRunIdNum
                $triggerCiAttempt = $ciRunAttemptNum
                $qual = $newerQual
                $resolvedCandidate = $qual.candidate
                $ciRunIdNum = [long]$qual.ciRunId
                $ciRunAttemptNum = [int]$qual.ciRunAttempt
                Write-Host "Recovered newer qualified main candidate $resolvedCandidate (CI run $ciRunIdNum/$ciRunAttemptNum) ahead of triggering candidate $triggerCandidate (CI run $triggerCiId/$triggerCiAttempt)."
            }
        } elseif ($Mode -eq 'Publish' -and $triggerEvent -ceq 'workflow_run') {
            $triggerSha = [string]$event.workflow_run.head_sha
            if (!$mainline.order.ContainsKey($triggerSha)) {
                throw 'Release invocation differs from its triggering main-push Continuous integration workflow_run event.'
            }
            $matchesExactTrigger = $resolvedCandidate -ceq $triggerSha -and
                [long]$event.workflow_run.id -eq $ciRunIdNum -and
                [int]$event.workflow_run.run_attempt -eq $ciRunAttemptNum
            $isCoalescedNewer = $mainline.order[$resolvedCandidate] -gt $mainline.order[$triggerSha]
            if (!$matchesExactTrigger -and !$isCoalescedNewer) {
                throw 'Release invocation differs from its triggering main-push Continuous integration workflow_run event.'
            }
        }
    }

    if ($Mode -eq 'Plan' -and $null -ne $last -and $mainline.order[$resolvedCandidate] -le $lastIndex) {
        $releasePrivateValue = $null
        $noopReason = "Already published or superseded by a newer published release on main — expected no-op (candidate $resolvedCandidate; current published release $($last.tag) at $lastSource)."
        New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
        [ordered]@{
            schemaVersion = 1; publish = $false; alreadyPublishedOrSuperseded = $true
            triggerEvent = $triggerEvent; sourceSha = $resolvedCandidate
            lastSourceSha = $lastSource; lastTag = [string]$last.tag; mainRevision = $mainHead
            ciRunId = $ciRunIdNum; ciRunAttempt = $ciRunAttemptNum
            releaseRunId = $releaseRunId; releaseRunAttempt = $releaseRunAttempt
            scaleVerified = $qual.scaleVerified; reason = $noopReason
        } | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
        if ($env:GITHUB_OUTPUT) {
            'publish=false' >> $env:GITHUB_OUTPUT
            'version=' >> $env:GITHUB_OUTPUT
            "candidate=$resolvedCandidate" >> $env:GITHUB_OUTPUT
            "ci_run_id=$ciRunIdNum" >> $env:GITHUB_OUTPUT
            "ci_run_attempt=$ciRunAttemptNum" >> $env:GITHUB_OUTPUT
            'skip_scale=false' >> $env:GITHUB_OUTPUT
            'hotfix_reason=' >> $env:GITHUB_OUTPUT
        }
        Write-Host $noopReason
        if ($env:GITHUB_STEP_SUMMARY) {
            @(
                '## Product release planning'
                ''
                '**No release published - expected no-op.**'
                ''
                $noopReason
            ) -join "`n" | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
        }
        return
    }

    $reserved = @(Get-ReservedReleaseVersions)
    $plan = Get-ReleasePlan -Root $candidateDir -Candidate $resolvedCandidate -LastRelease $last -ReservedVersions $reserved -MainRevision $mainHead

    if ($Mode -eq 'Plan') {
        $releasePrivateValue = $null
        New-Item (Join-Path $root '.artifacts') -ItemType Directory -Force | Out-Null
        $planRecord = [ordered]@{
            schemaVersion = $plan.schemaVersion; publish = $plan.publish; triggerEvent = $triggerEvent
            sourceSha = $plan.sourceSha; lastSourceSha = $plan.lastSourceSha; lastTag = $plan.lastTag
            version = $plan.version; tag = $plan.tag; changedPaths = $plan.changedPaths
            versionDecision = $plan.versionDecision; reason = $plan.reason; mainRevision = $mainHead
            releaseRunId = $releaseRunId; releaseRunAttempt = $releaseRunAttempt
            ciRunId = $ciRunIdNum; ciRunAttempt = $ciRunAttemptNum
            scaleVerified = $qual.scaleVerified
        }
        if (!$qual.scaleVerified) { $planRecord.hotfixReason = $qual.hotfixReason }
        $planRecord | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $root '.artifacts\release-plan.json') -Encoding utf8NoBOM
        if ($env:GITHUB_OUTPUT) {
            "publish=$($plan.publish.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
            "version=$($plan.version)" >> $env:GITHUB_OUTPUT
            "candidate=$resolvedCandidate" >> $env:GITHUB_OUTPUT
            "ci_run_id=$ciRunIdNum" >> $env:GITHUB_OUTPUT
            "ci_run_attempt=$ciRunAttemptNum" >> $env:GITHUB_OUTPUT
            "skip_scale=$((!$qual.scaleVerified).ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
            "hotfix_reason=$($qual.hotfixReason)" >> $env:GITHUB_OUTPUT
        }
        Write-Host "$($plan.reason) Candidate $resolvedCandidate (trigger=$triggerEvent, CI run $ciRunIdNum/$ciRunAttemptNum, scaleVerified=$($qual.scaleVerified)); next unreserved version $($plan.version)."
        if ($env:GITHUB_STEP_SUMMARY) {
            Write-ReleasePlanSummary -Plan $plan -Path $env:GITHUB_STEP_SUMMARY -Qualification $qual
        }
        return
    }

    if (!$plan.publish -or $resolvedCandidate -cne $trimmedCandidate) {
        throw 'The publication plan, version, or qualified candidate changed; obtain fresh planning for the current candidate.'
    }
    if ($ExpectedVersion -cne $plan.version) {
        $retryAllowed = $false
        if ($releaseRunAttempt -gt 1 -and
            $ExpectedVersion -cmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z' -and
            $ExpectedVersion -cin $reserved -and
            ($null -eq $last -or $last.version -cne $ExpectedVersion) -and
            $plan.versionDecision.bump -cin @('patch', 'minor')) {
            $expParts = $ExpectedVersion.Split('.')
            $planParts = $plan.version.Split('.')
            if ($expParts[0] -ceq $planParts[0] -and $expParts[1] -ceq $planParts[1] -and
                [int]$expParts[2] -lt [int]$planParts[2]) {
                $reservedTag = Invoke-ReleaseApi "repos/$ReleaseRepository/git/ref/tags/v$ExpectedVersion"
                if ($reservedTag -and $reservedTag.object.type -ceq 'commit' -and $reservedTag.object.sha -ceq $resolvedCandidate) {
                    $retryAllowed = $true
                    Write-Host "Retrying publication on attempt ${releaseRunAttempt}: planned version $ExpectedVersion was reserved for this candidate by an earlier failed attempt; advancing to next unreserved version $($plan.version)."
                }
            }
        }
        if (!$retryAllowed) {
            throw 'The publication plan, version, or qualified candidate changed; obtain fresh planning for the current candidate.'
        }
    }
    $null = Assert-ReleaseScaleJobs -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt -ScaleVerified $qual.scaleVerified

    $key = Open-ReleaseSigningKey -TrustFile (Join-Path $candidateDir 'src\OrgExplorer.Desktop\update-trust.json') `
        -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID -PrivateKeyBase64 $releasePrivateValue
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    & (Join-Path $candidateDir 'eng\Package-Windows.ps1') -Version $plan.version
    $release = Join-Path $candidateDir ".artifacts\installer\$($plan.version)\releases"
    & (Join-Path $root 'tests\Update.Trust.Tests.ps1') -Assembly (Join-Path $candidateDir ".artifacts\installer\$($plan.version)\publish\OrgExplorer.Desktop.dll") `
        -Configuration (Join-Path $candidateDir 'src\OrgExplorer.Desktop\update-trust.json')
    $null = New-SignedReleaseManifest -ReleaseDirectory $release -Version $plan.version -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID
    New-ReleaseProvenance -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunIdNum -CiRunAttempt $ciRunAttemptNum `
        -VerificationRunId $releaseRunId -VerificationRunAttempt $releaseRunAttempt `
        -TriggerEvent $triggerEvent -ScaleVerified $qual.scaleVerified -HotfixReason $qual.hotfixReason
    $afterCandState = Get-ReleaseCheckoutState $candidateDir
    if ($afterCandState.revision -cne $trimmedCandidate -or $afterCandState.dirty) { throw 'Candidate changed while packaging.' }
    Publish-Release -Plan $plan -ReleaseDirectory $release -CiRunId $ciRunIdNum -CiRunAttempt $ciRunAttemptNum `
        -ReleaseRunId $releaseRunId -ReleaseRunAttempt $releaseRunAttempt `
        -TriggerEvent $triggerEvent -ScaleVerified $qual.scaleVerified -HotfixReason $qual.hotfixReason `
        -Key $key -KeyId $env:ORG_EXPLORER_UPDATE_KEY_ID -Root $candidateDir
} finally {
    $releasePrivateValue = $null
    $env:ORG_EXPLORER_UPDATE_PRIVATE_KEY_PKCS8 = $null
    if ($key) { $key.Dispose() }
    Pop-Location
}
