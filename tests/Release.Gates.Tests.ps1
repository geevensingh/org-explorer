$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\..\eng\Release.ps1"

$checks = 0
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
    $script:checks++
}
function Rejects([scriptblock]$Action, [string]$Reason) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert $rejected "Gate accepted $Reason."
}

$revA = 'a' * 40
$revB = 'b' * 40
$revC = 'c' * 40

function New-CiJobs {
    @(
        @{ name = 'Core and view models'; status = 'completed'; conclusion = 'success' },
        @{ name = 'Real filesystem persistence'; status = 'completed'; conclusion = 'success' },
        @{ name = 'Actual Windows desktop smoke (people)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'Actual Windows desktop smoke (workspace)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'High-resolution Windows smoke (reading)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'High-resolution Windows smoke (context)'; status = 'completed'; conclusion = 'success' },
        @{ name = 'CI'; status = 'completed'; conclusion = 'success' }
    )
}

function New-ScaleReleaseJobs([switch]$ScaleSkipped) {
    $jobs = @(
        @{ name = 'plan'; status = 'completed'; conclusion = 'success' },
        @{ name = 'publish'; status = 'completed'; conclusion = 'success' },
        @{ name = 'renewal-plan'; status = 'completed'; conclusion = 'skipped' },
        @{ name = 'renew-metadata'; status = 'completed'; conclusion = 'skipped' }
    )
    if ($ScaleSkipped) {
        $jobs += @{ name = 'scale'; status = 'completed'; conclusion = 'skipped' }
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

function New-GateState([string]$Candidate = $revA, [long]$CiRunId = 420, [int]$CiAttempt = 1,
    [long]$ReleaseRunId = 780, [int]$ReleaseAttempt = 1, [string]$ReleaseEvent = 'workflow_run',
    [switch]$ScaleSkipped) {
    $ciRun = @{
        id = $CiRunId; run_attempt = $CiAttempt; event = 'push'; head_branch = 'main'
        head_sha = $Candidate; status = 'completed'; conclusion = 'success'
        path = '.github/workflows/ci.yml'
        repository = @{ full_name = 'geevensingh/org-explorer' }
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    $relRun = @{
        id = $ReleaseRunId; run_attempt = $ReleaseAttempt; event = $ReleaseEvent
        head_branch = 'main'; head_sha = $revC; status = 'completed'; conclusion = 'success'
        path = '.github/workflows/release.yml'
        repository = @{ full_name = 'geevensingh/org-explorer' }
        head_repository = @{ full_name = 'geevensingh/org-explorer' }
    }
    return @{
        ciLatest = $ciRun.Clone()
        ciExact = $ciRun.Clone()
        ciJobs = @(New-CiJobs)
        relRun = $relRun.Clone()
        relJobs = @(New-ScaleReleaseJobs -ScaleSkipped:$ScaleSkipped)
        failRelApi = $false
    }
}

function New-GateReadApi($State) {
    return {
        param([string]$Endpoint, [bool]$Paginate)
        if ($Endpoint -match '/contents/\.github/workflows/ci\.yml') {
            throw "Assert-TrustedCi must validate only the current layout without historical blob-SHA lookups: $Endpoint"
        }
        if ($Endpoint -match '/artifacts') {
            throw "Release/renewal qualification must never depend on Actions artifacts: $Endpoint"
        }
        $ciId = $State.ciExact.id
        $ciAtt = $State.ciExact.run_attempt
        $relId = $State.relRun.id
        $relAtt = $State.relRun.run_attempt
        switch ($Endpoint) {
            "repos/geevensingh/org-explorer/actions/runs/$ciId" { return $State.ciLatest }
            "repos/geevensingh/org-explorer/actions/runs/$ciId/attempts/$ciAtt" { return $State.ciExact }
            "repos/geevensingh/org-explorer/actions/runs/$ciId/jobs?per_page=100" {
                if (!$Paginate) { throw 'Jobs query must paginate.' }
                return @(@{ jobs = $State.ciJobs })
            }
            "repos/geevensingh/org-explorer/actions/runs/$ciId/attempts/$ciAtt/jobs?per_page=100" {
                if (!$Paginate) { throw 'Jobs query must paginate.' }
                return @(@{ jobs = $State.ciJobs })
            }
            "repos/geevensingh/org-explorer/actions/runs/$relId" {
                if ($State.failRelApi) { throw 'HTTP 404' }
                return $State.relRun
            }
            "repos/geevensingh/org-explorer/actions/runs/$relId/attempts/$relAtt" {
                if ($State.failRelApi) { throw 'HTTP 404' }
                return $State.relRun
            }
            "repos/geevensingh/org-explorer/actions/runs/$relId/attempts/$relAtt/jobs?per_page=100" {
                if (!$Paginate) { throw 'Jobs query must paginate.' }
                if ($State.failRelApi) { throw 'HTTP 404' }
                return @(@{ jobs = $State.relJobs })
            }
            default { throw "Unexpected gate API endpoint: $Endpoint" }
        }
    }.GetNewClosure()
}

# 1. Assert-TrustedCi (single current layout, no blob-SHA switch, tolerates PR 3 non-native Desktop XAML and layout)
$trustedParams = (Get-Command Assert-TrustedCi).Parameters.Keys
Assert ($trustedParams -cnotcontains 'RequireCurrentLayout') 'Assert-TrustedCi must drop legacy RequireCurrentLayout branching.'

$s = New-GateState
Assert-TrustedCi -Candidate $revA -CiRunId 420 -RunAttempt 1 -ReadApi (New-GateReadApi $s)
$checks++

# PR 3 additive non-native job passes cleanly.
$sPr3 = New-GateState
$sPr3.ciJobs += @{ name = 'Desktop XAML and layout'; status = 'completed'; conclusion = 'success' }
Assert-TrustedCi -Candidate $revA -CiRunId 420 -RunAttempt 1 -ReadApi (New-GateReadApi $sPr3)
$checks++

# Unexpected extra native desktop job is still rejected.
$sExtraNative = New-GateState
$sExtraNative.ciJobs += @{ name = 'Actual Windows desktop smoke (extra)'; status = 'completed'; conclusion = 'success' }
Rejects { Assert-TrustedCi -Candidate $revA -CiRunId 420 -RunAttempt 1 -ReadApi (New-GateReadApi $sExtraNative) } 'unexpected extra native desktop partition'

foreach ($badCi in @(
    @{ name = 'pr-event'; mutate = { param($x) $x.ciExact.event = 'pull_request' } },
    @{ name = 'manual-event'; mutate = { param($x) $x.ciExact.event = 'workflow_dispatch' } },
    @{ name = 'non-main'; mutate = { param($x) $x.ciExact.head_branch = 'feature' } },
    @{ name = 'wrong-sha'; mutate = { param($x) $x.ciExact.head_sha = $revB } },
    @{ name = 'fork-repo'; mutate = { param($x) $x.ciExact.head_repository = @{ full_name = 'attacker/org-explorer' } } },
    @{ name = 'wrong-workflow'; mutate = { param($x) $x.ciExact.path = '.github/workflows/scale-verification.yml' } },
    @{ name = 'failed-conclusion'; mutate = { param($x) $x.ciExact.conclusion = 'failure' } },
    @{ name = 'missing-high-res-context'; mutate = { param($x) $x.ciJobs = @($x.ciJobs | Where-Object { $_.name -cne 'High-resolution Windows smoke (context)' }) } },
    @{ name = 'skipped-ci-aggregator'; mutate = { param($x) $x.ciJobs[6].conclusion = 'skipped' } }
)) {
    $mut = New-GateState
    & $badCi.mutate $mut
    Rejects { Assert-TrustedCi -Candidate $revA -CiRunId 420 -RunAttempt 1 -ReadApi (New-GateReadApi $mut) } "Assert-TrustedCi $($badCi.name)"
}

# 2. Assert-ReleaseExecutionRun
foreach ($ev in @('workflow_run', 'workflow_dispatch')) {
    $sExec = New-GateState -ReleaseEvent $ev
    $sExec.relRun.status = 'in_progress'
    $sExec.relRun.conclusion = $null
    $verified = Assert-ReleaseExecutionRun -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent $ev -ReadApi (New-GateReadApi $sExec)
    Assert ($verified.id -eq 780 -and $verified.event -ceq $ev) "Assert-ReleaseExecutionRun failed for valid $ev."
}
foreach ($badExec in @(
    @{ name = 'wrong-event'; mutate = { param($x) $x.relRun.event = 'pull_request' } },
    @{ name = 'wrong-workflow'; mutate = { param($x) $x.relRun.path = '.github/workflows/ci.yml' } },
    @{ name = 'non-main'; mutate = { param($x) $x.relRun.head_branch = 'feature' } },
    @{ name = 'fork-repo'; mutate = { param($x) $x.relRun.head_repository = @{ full_name = 'attacker/org-explorer' } } },
    @{ name = 'stale-attempt'; mutate = { param($x) $x.relRun.run_attempt = 0 } }
)) {
    $mut = New-GateState -ReleaseEvent 'workflow_dispatch'
    & $badExec.mutate $mut
    Rejects { $null = Assert-ReleaseExecutionRun -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -ReadApi (New-GateReadApi $mut) } "Assert-ReleaseExecutionRun $($badExec.name)"
}

# 3. Assert-ReleaseCiQualification (automatic workflow_run + manual workflow_dispatch + hotfix bypass)
$sAuto = New-GateState -CiAttempt 2 -ReleaseEvent 'workflow_run'
$qAuto = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1 `
    -TriggerEvent 'workflow_run' -ReadApi (New-GateReadApi $sAuto)
Assert ($qAuto.candidate -ceq $revA -and $qAuto.ciRunId -eq 420 -and $qAuto.ciRunAttempt -eq 2 -and
    $qAuto.releaseRunId -eq 780 -and $qAuto.releaseRunAttempt -eq 1 -and
    $qAuto.triggerEvent -ceq 'workflow_run' -and $qAuto.scaleVerified -and $qAuto.hotfixReason -ceq '') `
    'Automatic workflow_run CI qualification did not produce expected single-schema record.'

# workflow_run can NEVER bypass scale!
Rejects {
    $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 2 -ReleaseRunId 780 -ReleaseRunAttempt 1 `
        -TriggerEvent 'workflow_run' -SkipScale $true -HotfixReason 'Not permitted on automatic runs' -ReadApi (New-GateReadApi $sAuto)
} 'skip_scale=true on workflow_run'

# Manual workflow_dispatch with normal scale gate
$sManual = New-GateState -ReleaseEvent 'workflow_dispatch'
$qManual = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -Candidate $revA -ReleaseRunId 780 -ReleaseRunAttempt 1 `
    -TriggerEvent 'workflow_dispatch' -SkipScale $false -ReadApi (New-GateReadApi $sManual)
Assert ($qManual.triggerEvent -ceq 'workflow_dispatch' -and $qManual.scaleVerified -and $qManual.hotfixReason -ceq '') `
    'Normal workflow_dispatch qualification must preserve scaleVerified=true.'

# Manual workflow_dispatch emergency hotfix bypass
$qHotfix = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -Candidate $revA -ReleaseRunId 780 -ReleaseRunAttempt 1 `
    -TriggerEvent 'workflow_dispatch' -SkipScale $true -HotfixReason '  Critical startup crash fix (#999)  ' -ReadApi (New-GateReadApi $sManual)
Assert ($qHotfix.triggerEvent -ceq 'workflow_dispatch' -and !$qHotfix.scaleVerified -and
    $qHotfix.hotfixReason -ceq 'Critical startup crash fix (#999)') `
    'Emergency hotfix bypass must record scaleVerified=false and trimmed hotfixReason.'

# Hotfix validation refusals
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -SkipScale $true -HotfixReason '' -ReadApi (New-GateReadApi $sManual) } 'skip_scale=true with blank hotfix_reason'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -SkipScale $true -HotfixReason "   `t  " -ReadApi (New-GateReadApi $sManual) } 'skip_scale=true with whitespace hotfix_reason'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -SkipScale $true -HotfixReason "line1`npublish=true" -ReadApi (New-GateReadApi $sManual) } 'skip_scale=true with newline injection in hotfix_reason'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -SkipScale $true -HotfixReason ('x' * 501) -ReadApi (New-GateReadApi $sManual) } 'skip_scale=true with oversized hotfix_reason'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -SkipScale $false -HotfixReason 'unexpected stray reason' -ReadApi (New-GateReadApi $sManual) } 'non-empty hotfix_reason when skip_scale=false'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -Candidate $revB -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -ReadApi (New-GateReadApi $sManual) } 'mismatched candidate SHA'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 420 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_dispatch' -ReadApi (New-GateReadApi $sManual) } 'ReleaseRunId equalling CiRunId'

$sLatestFail = New-GateState -ReleaseEvent 'workflow_run'
$sLatestFail.ciLatest.run_attempt = 2
$sLatestFail.ciLatest.conclusion = 'failure'
Rejects { $null = Assert-ReleaseCiQualification -CiRunId 420 -CiRunAttempt 1 -ReleaseRunId 780 -ReleaseRunAttempt 1 -TriggerEvent 'workflow_run' -ReadApi (New-GateReadApi $sLatestFail) } 'latest CI attempt failing'

# 3b. Assert-ReleaseScaleJobs (live Publish attempt 1, attempt 2 carried-over rerun, hotfix bypass, and fail-closed checks)
foreach ($attemptNum in @(1, 2)) {
    $sScaleLive = New-GateState -ReleaseAttempt $attemptNum -ReleaseEvent 'workflow_run'
    $sScaleLive.relJobs = @($sScaleLive.relJobs | ForEach-Object {
        if ($_.name -ceq 'publish') { @{ name = 'publish'; status = 'in_progress'; conclusion = $null } } else { $_ }
    })
    $returnedJobs = @(Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt $attemptNum -ScaleVerified $true -ReadApi (New-GateReadApi $sScaleLive))
    Assert ($returnedJobs.Count -eq $sScaleLive.relJobs.Count) "Assert-ReleaseScaleJobs failed for passing attempt $attemptNum."
}

# Hotfix bypass (ScaleVerified=$false): passes when scale is skipped OR completely absent
$sHotfixSkipped = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_dispatch' -ScaleSkipped
$null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $false -ReadApi (New-GateReadApi $sHotfixSkipped)
$checks++

$sHotfixAbsent = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_dispatch' -ScaleSkipped
$sHotfixAbsent.relJobs = @($sHotfixAbsent.relJobs | Where-Object { $_.name -cne 'scale' })
$null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $false -ReadApi (New-GateReadApi $sHotfixAbsent)
$checks++

# Reject missing, failed, skipped, in_progress, or duplicate scale jobs when ScaleVerified=$true
foreach ($scaleJob in $ReleaseScaleJobNames) {
    $sMiss = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_run'
    $sMiss.relJobs = @($sMiss.relJobs | Where-Object { $_.name -cne $scaleJob })
    Rejects { $null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $true -ReadApi (New-GateReadApi $sMiss) } "Assert-ReleaseScaleJobs missing '$scaleJob'"

    foreach ($badJob in @(
        @{ label = 'failed'; status = 'completed'; conclusion = 'failure' },
        @{ label = 'skipped'; status = 'completed'; conclusion = 'skipped' },
        @{ label = 'in_progress'; status = 'in_progress'; conclusion = $null }
    )) {
        $sBad = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_run'
        $sBad.relJobs = @($sBad.relJobs | ForEach-Object {
            if ($_.name -ceq $scaleJob) { @{ name = $scaleJob; status = $badJob.status; conclusion = $badJob.conclusion } } else { $_ }
        })
        Rejects { $null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $true -ReadApi (New-GateReadApi $sBad) } "Assert-ReleaseScaleJobs $($badJob.label) '$scaleJob'"
    }

    $sDup = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_run'
    $sDup.relJobs += @{ name = $scaleJob; status = 'completed'; conclusion = 'success' }
    Rejects { $null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $true -ReadApi (New-GateReadApi $sDup) } "Assert-ReleaseScaleJobs duplicate '$scaleJob'"
}

# Reject unexpected passing, failed, or in-progress scale jobs when ScaleVerified=$false
foreach ($badHotfixJob in @(
    @{ label = 'passing nested scale job'; job = @{ name = 'scale / Higher-tier reporting graph'; status = 'completed'; conclusion = 'success' } },
    @{ label = 'failed nested scale job'; job = @{ name = 'scale / UI 10K scale (prefix)'; status = 'completed'; conclusion = 'failure' } },
    @{ label = 'in-progress scale job'; job = @{ name = 'scale / Non-UI 10K performance'; status = 'in_progress'; conclusion = $null } }
)) {
    $sBadHotfix = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_dispatch' -ScaleSkipped
    $sBadHotfix.relJobs = @($sBadHotfix.relJobs | Where-Object { $_.name -cne 'scale' }) + @($badHotfixJob.job)
    Rejects { $null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $false -ReadApi (New-GateReadApi $sBadHotfix) } "Assert-ReleaseScaleJobs hotfix with $($badHotfixJob.label)"
}

$sEmptyJobs = New-GateState -ReleaseAttempt 1 -ReleaseEvent 'workflow_run'
$sEmptyJobs.relJobs = @()
Rejects { $null = Assert-ReleaseScaleJobs -ReleaseRunId 780 -ReleaseRunAttempt 1 -ScaleVerified $false -ReadApi (New-GateReadApi $sEmptyJobs) } 'Assert-ReleaseScaleJobs empty jobs list'

# 4. Assert-RenewalOriginalQualification (strictly Actions API; zero legacy branches)
$prodAuto = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
    ciRunId = 420; ciRunAttempt = 1; verificationRunId = 780; verificationRunAttempt = 2
    triggerEvent = 'workflow_run'; scaleVerified = $true
}
$sRenAuto = New-GateState -ReleaseAttempt 2 -ReleaseEvent 'workflow_run'
$oqAuto = Assert-RenewalOriginalQualification -Product $prodAuto -ReadApi (New-GateReadApi $sRenAuto)
Assert ($oqAuto.source -ceq 'github-actions-release' -and $oqAuto.authoritative -and $oqAuto.productionQualified -and
    $oqAuto.triggerEvent -ceq 'workflow_run' -and $oqAuto.ciRunId -eq 420 -and $oqAuto.ciRunAttempt -eq 1 -and
    $oqAuto.originalReleaseRunId -eq 780 -and $oqAuto.originalReleaseRunAttempt -eq 2 -and
    $oqAuto.scaleVerified -and !$oqAuto.Contains('hotfixReason')) `
    'Actions-API renewal failed to authenticate valid workflow_run product release (attempt 2 rerun).'

# Hotfix bypass original release (scaleVerified: false) authenticates honestly with skipped scale
$prodHotfix = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.25'; tag = 'v0.1.25'
    ciRunId = 420; ciRunAttempt = 1; verificationRunId = 780; verificationRunAttempt = 1
    triggerEvent = 'workflow_dispatch'; scaleVerified = $false; hotfixReason = 'Emergency crash patch'
}
$sRenHotfix = New-GateState -ReleaseEvent 'workflow_dispatch' -ScaleSkipped
$oqHotfix = Assert-RenewalOriginalQualification -Product $prodHotfix -ReadApi (New-GateReadApi $sRenHotfix)
Assert ($oqHotfix.source -ceq 'github-actions-release' -and !$oqHotfix.scaleVerified -and
    $oqHotfix.hotfixReason -ceq 'Emergency crash patch') `
    'Actions-API renewal failed to authenticate valid hotfix-bypass product release.'

# All 3 legacy provenance formats MUST be rejected on renewal!
$legacyManual = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.24'; tag = 'v0.1.24'
    ciRunId = 420; verificationRunId = 780
    manualCiDispatch = [ordered]@{
        source = 'manual-ci-dispatch'; authority = 'owner-manual-ci-dispatch'
        workflowPath = '.github/workflows/release.yml'; releaseRunId = 780; releaseRunAttempt = 1
        ciWorkflowPath = '.github/workflows/ci.yml'; ciRunId = 420; ciRunAttempt = 1; mainValidationRun = $false
    }
}
Rejects { $null = Assert-RenewalOriginalQualification -Product $legacyManual -ReadApi (New-GateReadApi $sRenHotfix) } 'legacy manualCiDispatch provenance on renewal'

$legacyUpstream = [ordered]@{
    schemaVersion = 1; kind = 'product-release'; sourceSha = $revA; version = '0.1.22'; tag = 'v0.1.22'
    ciRunId = 420; verificationRunId = 900
    upstreamQualification = [ordered]@{ source = 'main-validation' }
}
Rejects { $null = Assert-RenewalOriginalQualification -Product $legacyUpstream -ReadApi (New-GateReadApi $sRenAuto) } 'legacy upstreamQualification provenance on renewal'

$legacyHistorical = [ordered]@{
    schemaVersion = 1; sourceSha = $revA; version = '0.1.14'; tag = 'v0.1.14'
    ciRunId = 420; verificationRunId = 780
}
Rejects { $null = Assert-RenewalOriginalQualification -Product $legacyHistorical -ReadApi (New-GateReadApi $sRenAuto) } 'legacy pre-cutover provenance on renewal'

# Missing/failed scale job when scaleVerified=true MUST fail closed!
foreach ($scaleJob in @(
    'scale / Higher-tier reporting graph',
    'scale / Non-UI 10K performance',
    'scale / UI 10K scale (prefix)',
    'scale / UI 10K scale (tail)'
)) {
    $sMiss = New-GateState -ReleaseAttempt 2 -ReleaseEvent 'workflow_run'
    $sMiss.relJobs = @($sMiss.relJobs | Where-Object { $_.name -cne $scaleJob })
    Rejects { $null = Assert-RenewalOriginalQualification -Product $prodAuto -ReadApi (New-GateReadApi $sMiss) } "missing scale job '$scaleJob' on renewal"

    $sFail = New-GateState -ReleaseAttempt 2 -ReleaseEvent 'workflow_run'
    foreach ($j in $sFail.relJobs) { if ($j.name -ceq $scaleJob) { $j.conclusion = 'failure' } }
    Rejects { $null = Assert-RenewalOriginalQualification -Product $prodAuto -ReadApi (New-GateReadApi $sFail) } "failed scale job '$scaleJob' on renewal"
}

foreach ($badRen in @(
    @{ name = 'missing-release-run'; mutate = { param($x) $x.failRelApi = $true } },
    @{ name = 'failed-release-run'; mutate = { param($x) $x.relRun.conclusion = 'failure' } },
    @{ name = 'wrong-release-event'; mutate = { param($x) $x.relRun.event = 'workflow_dispatch' } },
    @{ name = 'wrong-release-workflow'; mutate = { param($x) $x.relRun.path = '.github/workflows/ci.yml' } },
    @{ name = 'missing-publish-job'; mutate = { param($x) $x.relJobs = @($x.relJobs | Where-Object { $_.name -cne 'publish' }) } },
    @{ name = 'executed-renewal-job'; mutate = { param($x) $x.relJobs[2].conclusion = 'success' } },
    @{ name = 'failed-ci-job'; mutate = { param($x) $x.ciJobs[0].conclusion = 'failure' } }
)) {
    $mut = New-GateState -ReleaseAttempt 2 -ReleaseEvent 'workflow_run'
    & $badRen.mutate $mut
    Rejects { $null = Assert-RenewalOriginalQualification -Product $prodAuto -ReadApi (New-GateReadApi $mut) } "renewal $($badRen.name)"
}

Write-Host "PASS: $checks fail-closed single-schema release and renewal gate checks."
