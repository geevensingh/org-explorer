$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$_verPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'ReleaseVersioning.ps1'))
if ($script:OrgExplorerLoadedScripts['ReleaseVersioning.ps1'] -cne $_verPath) { . $_verPath }

$ReleaseScaleJobNames = @(
    'scale / Higher-tier reporting graph',
    'scale / Non-UI 10K performance',
    'scale / UI 10K scale (prefix)',
    'scale / UI 10K scale (tail)'
)

function Assert-ReleaseHotfixReason {
    param(
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'workflow_dispatch', 'schedule')][string]$TriggerEvent,
        [bool]$SkipScale = $false,
        [AllowEmptyString()][string]$HotfixReason = ''
    )
    $raw = if ($null -ne $HotfixReason) { $HotfixReason } else { '' }
    if (!$SkipScale) {
        if (![string]::IsNullOrWhiteSpace($raw)) {
            throw 'hotfix_reason may only be supplied when skip_scale is true.'
        }
        return ''
    }
    if ($TriggerEvent -cne 'workflow_dispatch') {
        throw 'skip_scale emergency hotfix bypass is only permitted on main workflow_dispatch runs, never on automatic workflow_run or schedule runs.'
    }
    $trimmed = $raw.Trim()
    if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed.Length -gt 500 -or
        $trimmed -match '[\p{Cc}\u0085\u2028\u2029]') {
        throw 'skip_scale=true requires a single-line non-empty hotfix_reason (max 500 characters, no control characters).'
    }
    return $trimmed
}

function Assert-ReleaseExecutionRun {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'workflow_dispatch', 'schedule')][string]$TriggerEvent,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product release requires repository $ReleaseRepository, not $Repository."
    }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $run = & $read "repos/$Repository/actions/runs/$ReleaseRunId" $false
    if (!$run -or [long]$run.id -ne $ReleaseRunId -or
        $run.event -cne $TriggerEvent -or
        $run.path -cne '.github/workflows/release.yml' -or
        !(Test-ReleaseProperty $run 'head_branch') -or $run.head_branch -cne 'main' -or
        !(Test-ReleaseProperty $run 'head_repository') -or $run.head_repository.full_name -cne $Repository -or
        ((Test-ReleaseProperty $run 'repository') -and $run.repository.full_name -cne $Repository) -or
        ((Test-ReleaseProperty $run 'run_attempt') -and [int]$run.run_attempt -lt $ReleaseRunAttempt)) {
        throw "Product release execution is not an authenticated main $TriggerEvent Product release run."
    }
    return $run
}

function Assert-ReleaseCiQualification {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$CiRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt = 1,
        [AllowEmptyString()][string]$Candidate = '',
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'workflow_dispatch', 'schedule')][string]$TriggerEvent,
        [bool]$SkipScale = $false,
        [AllowEmptyString()][string]$HotfixReason = '',
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product release requires repository $ReleaseRepository, not $Repository."
    }
    if ($ReleaseRunId -eq $CiRunId) {
        throw 'Release ci_run_id cannot equal the executing release run ID.'
    }
    $validatedHotfixReason = Assert-ReleaseHotfixReason -TriggerEvent $TriggerEvent -SkipScale $SkipScale -HotfixReason $HotfixReason
    $trimmedCandidate = if ($null -ne $Candidate) { $Candidate.Trim() } else { '' }
    if ($trimmedCandidate -and $trimmedCandidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Release candidate must be an exact 40-character lowercase commit SHA or blank.'
    }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $ciLatest = & $read "repos/$Repository/actions/runs/$CiRunId" $false
    $ciExact = & $read "repos/$Repository/actions/runs/$CiRunId/attempts/$CiRunAttempt" $false
    if (!$ciExact -or [long]$ciExact.id -ne $CiRunId -or
        [int]$ciExact.run_attempt -ne $CiRunAttempt -or
        !(Test-ReleaseProperty $ciExact 'head_sha') -or $ciExact.head_sha -cnotmatch '^[0-9a-f]{40}\z' -or
        $ciExact.event -cne 'push' -or $ciExact.head_branch -cne 'main' -or
        $ciExact.path -cne '.github/workflows/ci.yml' -or
        $ciExact.status -cne 'completed' -or $ciExact.conclusion -cne 'success' -or
        !(Test-ReleaseProperty $ciExact 'head_repository') -or $ciExact.head_repository.full_name -cne $Repository -or
        ((Test-ReleaseProperty $ciExact 'repository') -and $ciExact.repository.full_name -cne $Repository)) {
        throw "Product release requires a completed passing main-push ci.yml run $CiRunId attempt $CiRunAttempt from $Repository; PR, fork, manual, incomplete, or failed CI runs cannot authorize publication."
    }
    $resolvedCandidate = [string]$ciExact.head_sha
    if ($trimmedCandidate -and $trimmedCandidate -cne $resolvedCandidate) {
        throw "Requested candidate $trimmedCandidate does not match authenticated CI run $CiRunId attempt $CiRunAttempt head_sha $resolvedCandidate."
    }
    if (!$ciLatest -or [long]$ciLatest.id -ne $CiRunId -or
        $ciLatest.event -cne 'push' -or $ciLatest.head_branch -cne 'main' -or
        $ciLatest.head_sha -cne $resolvedCandidate -or
        $ciLatest.path -cne '.github/workflows/ci.yml' -or
        $ciLatest.status -cne 'completed' -or $ciLatest.conclusion -cne 'success' -or
        !(Test-ReleaseProperty $ciLatest 'head_repository') -or $ciLatest.head_repository.full_name -cne $Repository -or
        ((Test-ReleaseProperty $ciLatest 'repository') -and $ciLatest.repository.full_name -cne $Repository) -or
        ((Test-ReleaseProperty $ciLatest 'run_attempt') -and [int]$ciLatest.run_attempt -lt $CiRunAttempt)) {
        throw "Product release requires live CI run $CiRunId to remain completed and successful on main at $resolvedCandidate."
    }
    $ciArgs = @{
        Candidate = $resolvedCandidate
        CiRunId = $CiRunId
        RunAttempt = $CiRunAttempt
    }
    if ($ReadApi) { $ciArgs.ReadApi = $ReadApi }
    Assert-TrustedCi @ciArgs

    return [ordered]@{
        source = 'trusted-main-ci'
        triggerEvent = $TriggerEvent
        workflowPath = '.github/workflows/release.yml'
        releaseRunId = $ReleaseRunId
        releaseRunAttempt = $ReleaseRunAttempt
        ciWorkflowPath = '.github/workflows/ci.yml'
        candidate = $resolvedCandidate
        ciRunId = $CiRunId
        ciRunAttempt = $CiRunAttempt
        scaleVerified = (!$SkipScale)
        hotfixReason = $validatedHotfixReason
    }
}

function Resolve-NewestQualifiedMainCandidate {
    param(
        [Parameter(Mandatory)]$Mainline,
        [int]$AfterMainlineIndex = -1,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'schedule')][string]$TriggerEvent,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product release requires repository $Repository to match $ReleaseRepository."
    }
    $mainTipIndex = @($Mainline.commits).Count - 1
    if ($mainTipIndex -lt 0 -or $AfterMainlineIndex -ge $mainTipIndex) {
        return $null
    }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $runsResponse = & $read "repos/$Repository/actions/workflows/ci.yml/runs?branch=main&event=push&status=success&per_page=100" $false
    $rawRuns = if ($null -ne $runsResponse -and (Test-ReleaseProperty $runsResponse 'workflow_runs') -and $null -ne $runsResponse.workflow_runs) {
        @($runsResponse.workflow_runs)
    } else {
        @()
    }
    $eligible = @($rawRuns | Where-Object {
        $null -ne $_ -and
        (Test-ReleaseProperty $_ 'head_sha') -and $Mainline.order.ContainsKey([string]$_.head_sha) -and
        $Mainline.order[[string]$_.head_sha] -gt $AfterMainlineIndex -and
        $_.event -ceq 'push' -and $_.head_branch -ceq 'main' -and
        $_.status -ceq 'completed' -and $_.conclusion -ceq 'success' -and
        (!(Test-ReleaseProperty $_ 'path') -or $_.path -ceq '.github/workflows/ci.yml') -and
        (Test-ReleaseProperty $_ 'head_repository') -and $_.head_repository.full_name -ceq $Repository -and
        (!(Test-ReleaseProperty $_ 'repository') -or $_.repository.full_name -ceq $Repository) -and
        [long]$_.id -gt 0 -and [long]$_.id -ne $ReleaseRunId
    } | Sort-Object @{ Expression = { $Mainline.order[[string]$_.head_sha] }; Descending = $true },
        @{ Expression = { [long]$_.id }; Descending = $true })

    foreach ($run in $eligible) {
        $attempt = if ((Test-ReleaseProperty $run 'run_attempt') -and [int]$run.run_attempt -ge 1) {
            [int]$run.run_attempt
        } else { 1 }
        $qualArgs = @{
            CiRunId = [long]$run.id
            CiRunAttempt = $attempt
            Candidate = [string]$run.head_sha
            ReleaseRunId = $ReleaseRunId
            ReleaseRunAttempt = $ReleaseRunAttempt
            TriggerEvent = $TriggerEvent
            SkipScale = $false
            Repository = $Repository
        }
        if ($ReadApi) { $qualArgs.ReadApi = $ReadApi }
        try {
            return (Assert-ReleaseCiQualification @qualArgs)
        } catch {
            if ($_.Exception.Message.StartsWith('GitHub release API failed.', [StringComparison]::Ordinal)) {
                throw
            }
            Write-Warning "Skipping ineligible main CI run $($run.id) attempt $attempt for $($run.head_sha): $($_.Exception.Message)"
        }
    }
    return $null
}

function Assert-ReleaseScaleJobs {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [Parameter(Mandatory)][bool]$ScaleVerified,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product release scale verification requires repository $Repository to match $ReleaseRepository."
    }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $pages = & $read "repos/$Repository/actions/runs/$ReleaseRunId/attempts/$ReleaseRunAttempt/jobs?per_page=100" $true
    $relJobs = @($pages | ForEach-Object { $_.jobs } | Where-Object { $null -ne $_ })
    if ($relJobs.Count -eq 0) {
        throw "Release workflow run $ReleaseRunId attempt $ReleaseRunAttempt has no jobs."
    }
    if ($ScaleVerified) {
        foreach ($scaleJob in $ReleaseScaleJobNames) {
            $matched = @($relJobs | Where-Object { $_.name -ceq $scaleJob })
            if ($matched.Count -ne 1 -or $matched[0].status -cne 'completed' -or $matched[0].conclusion -cne 'success') {
                throw "Release workflow run $ReleaseRunId attempt $ReleaseRunAttempt lacks completed passing required scale job '$scaleJob'."
            }
        }
        foreach ($job in @($relJobs | Where-Object { $_.name -cmatch '^scale / ' -and $_.name -cnotin $ReleaseScaleJobNames })) {
            if ($job.status -cne 'completed' -or $job.conclusion -cne 'success') {
                throw "Release workflow run $ReleaseRunId attempt $ReleaseRunAttempt contains non-passing scale job '$($job.name)' ($($job.status)/$($job.conclusion))."
            }
        }
    } else {
        foreach ($job in @($relJobs | Where-Object { $_.name -ceq 'scale' -or $_.name -cmatch '^scale / ' -or $_.name -cin $ReleaseScaleJobNames })) {
            if ($job.status -cne 'completed' -or $job.conclusion -cne 'skipped') {
                throw "Hotfix release workflow run $ReleaseRunId attempt $ReleaseRunAttempt recorded non-skipped scale job '$($job.name)' ($($job.status)/$($job.conclusion)) despite scaleVerified=false."
            }
        }
    }
    return $relJobs
}

function Assert-RenewalOriginalQualification {
    param(
        [Parameter(Mandatory)]$Product,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Metadata renewal original qualification requires repository $Repository to match $ReleaseRepository."
    }
    if ($null -eq $Product -or
        !(Test-ReleaseProperty $Product 'sourceSha') -or $Product.sourceSha -cnotmatch '^[0-9a-f]{40}\z' -or
        !(Test-ReleaseProperty $Product 'version') -or !(Test-ReleaseProperty $Product 'tag') -or
        $Product.tag -cne "v$($Product.version)" -or
        !(Test-ReleaseProperty $Product 'ciRunId') -or [long]$Product.ciRunId -le 0 -or
        !(Test-ReleaseProperty $Product 'verificationRunId') -or [long]$Product.verificationRunId -le 0) {
        throw 'Original product release provenance is missing required identity or execution fields for metadata renewal.'
    }
    Assert-ReleaseVersion $Product.version
    if ((Test-ReleaseProperty $Product 'kind') -and $Product.kind -cne 'product-release') {
        throw "Metadata renewal original qualification requires a product-release record, not '$($Product.kind)'."
    }
    if ((Test-ReleaseProperty $Product 'upstreamQualification') -or
        (Test-ReleaseProperty $Product 'manualCiDispatch') -or
        !(Test-ReleaseProperty $Product 'ciRunAttempt') -or
        !(Test-ReleaseProperty $Product 'verificationRunAttempt') -or
        !(Test-ReleaseProperty $Product 'triggerEvent') -or
        !(Test-ReleaseProperty $Product 'scaleVerified')) {
        throw "Legacy or incomplete product release provenance for $($Product.tag) cannot be renewed under the Actions-API schema; ship a new product release instead."
    }

    $ciRunId = [long]$Product.ciRunId
    $ciRunAttempt = [int]$Product.ciRunAttempt
    $relRunId = [long]$Product.verificationRunId
    $relRunAttempt = [int]$Product.verificationRunAttempt
    $triggerEvent = [string]$Product.triggerEvent
    if ($ciRunAttempt -lt 1 -or $relRunAttempt -lt 1 -or $relRunId -eq $ciRunId -or
        $triggerEvent -cnotin @('workflow_run', 'workflow_dispatch', 'schedule') -or
        $Product.scaleVerified -isnot [bool]) {
        throw "Original product release provenance for $($Product.tag) has invalid execution or scale fields."
    }
    $scaleVerified = [bool]$Product.scaleVerified
    $hotfixReason = ''
    if (!$scaleVerified) {
        if (!(Test-ReleaseProperty $Product 'hotfixReason')) {
            throw "Original hotfix release $($Product.tag) lacks required hotfixReason provenance."
        }
        $hotfixReason = Assert-ReleaseHotfixReason -TriggerEvent $triggerEvent -SkipScale $true -HotfixReason ([string]$Product.hotfixReason)
    } elseif (Test-ReleaseProperty $Product 'hotfixReason') {
        throw "Original scale-verified release $($Product.tag) must not record hotfixReason."
    }

    try {
        $ciArgs = @{
            Candidate = [string]$Product.sourceSha
            CiRunId = $ciRunId
            RunAttempt = $ciRunAttempt
        }
        if ($ReadApi) { $ciArgs.ReadApi = $ReadApi }
        Assert-TrustedCi @ciArgs

        $read = {
            param([string]$Endpoint, [bool]$Paginate = $false)
            if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
            if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
            return Invoke-ReleaseApi $Endpoint
        }
        $relRunPath = "repos/$Repository/actions/runs/$relRunId/attempts/$relRunAttempt"
        $relRun = & $read $relRunPath $false
        if (!$relRun -or [long]$relRun.id -ne $relRunId -or
            [int]$relRun.run_attempt -ne $relRunAttempt -or
            $relRun.path -cne '.github/workflows/release.yml' -or
            $relRun.event -cne $triggerEvent -or
            !(Test-ReleaseProperty $relRun 'head_branch') -or $relRun.head_branch -cne 'main' -or
            !(Test-ReleaseProperty $relRun 'head_sha') -or $relRun.head_sha -cnotmatch '^[0-9a-f]{40}\z' -or
            $relRun.status -cne 'completed' -or $relRun.conclusion -cne 'success' -or
            !(Test-ReleaseProperty $relRun 'head_repository') -or $relRun.head_repository.full_name -cne $Repository -or
            ((Test-ReleaseProperty $relRun 'repository') -and $relRun.repository.full_name -cne $Repository)) {
            throw "Original release.yml run $relRunId attempt $relRunAttempt is missing, failed, or mismatched."
        }
        $scaleArgs = @{
            ReleaseRunId = $relRunId
            ReleaseRunAttempt = $relRunAttempt
            ScaleVerified = $scaleVerified
            Repository = $Repository
        }
        if ($ReadApi) { $scaleArgs.ReadApi = $ReadApi }
        $relJobs = @(Assert-ReleaseScaleJobs @scaleArgs)
        foreach ($job in $relJobs) {
            if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
                throw "Original release.yml run $relRunId attempt $relRunAttempt contains non-passing job '$($job.name)' ($($job.status)/$($job.conclusion))."
            }
            if ($job.name -cin @('renewal-plan', 'renew-metadata') -and $job.conclusion -cne 'skipped') {
                throw "Original release.yml run $relRunId attempt $relRunAttempt unexpectedly executed renewal job '$($job.name)'."
            }
        }
        foreach ($requiredJob in @('plan', 'publish')) {
            $matched = @($relJobs | Where-Object { $_.name -ceq $requiredJob })
            if ($matched.Count -ne 1 -or $matched[0].conclusion -cne 'success') {
                throw "Original release.yml run $relRunId attempt $relRunAttempt lacks passing required job '$requiredJob'."
            }
        }

        $result = [ordered]@{
            source = 'github-actions-release'
            authoritative = $true
            productionQualified = $true
            triggerEvent = $triggerEvent
            ciWorkflowPath = '.github/workflows/ci.yml'
            ciRunId = $ciRunId
            ciRunAttempt = $ciRunAttempt
            originalReleaseWorkflowPath = '.github/workflows/release.yml'
            originalReleaseRunId = $relRunId
            originalReleaseRunAttempt = $relRunAttempt
            scaleVerified = $scaleVerified
        }
        if (!$scaleVerified) {
            $result.hotfixReason = $hotfixReason
        }
        return $result
    } catch {
        throw "Original qualification proof for $($Product.tag) ($($Product.sourceSha)) cannot be authenticated ($($_.Exception.Message)). Metadata renewal does not fabricate acceptance; ship a new product release instead."
    }
}
