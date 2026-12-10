param(
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$RunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$RunAttempt,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$ApprovedPolicyVersion,
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$AllowLocalFixture,
    [switch]$DispatchNext,
    [scriptblock]$DispatchWorkflow
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
foreach ($_dep in @('FilesystemHealth.ps1', 'NonUiCohort.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($null -eq $_ol -or $_ol.Value[$_dep] -cne $_depPath) {
        . $_depPath
        $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
    }
}
New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
try {
    $run = Invoke-HealthApi "actions/runs/$RunId/attempts/$RunAttempt"
    if ($run.id -eq $RunId -and $run.run_attempt -eq $RunAttempt -and $run.status -ceq 'completed' -and
        $run.path -ceq '.github/workflows/main-validation.yml' -and
        $run.event -cin @('workflow_run', 'schedule', 'workflow_dispatch') -and
        $run.head_repository.full_name -ceq $FilesystemHealthRepository) {
        $obsArgs = @{
            Stage = 'Observe'
            ValidationRunId = $RunId
            ValidationRunAttempt = $RunAttempt
            WorkingDirectory = $WorkingDirectory
            HistoryRemote = $HistoryRemote
            AllowLocalFixture = [bool]$AllowLocalFixture
            DispatchNext = [bool]$DispatchNext
        }
        if ($ApprovedPolicyVersion) { $obsArgs.ApprovedPolicyVersion = $ApprovedPolicyVersion }
        if ($DispatchWorkflow) { $obsArgs.DispatchWorkflow = $DispatchWorkflow }
        & "$PSScriptRoot\Invoke-MainValidation.ps1" @obsArgs
        return
    }
    if ($run.id -ne $RunId -or $run.run_attempt -ne $RunAttempt -or $run.status -cne 'completed' -or
        $run.path -cne '.github/workflows/non-ui-cohorts.yml' -or $run.event -cne 'workflow_run' -or
        $run.head_repository.full_name -cne $FilesystemHealthRepository) { throw 'Only a completed trusted automatic cohort can append history.' }
    if ($run['conclusion'] -ceq 'skipped') {
        $pages = Invoke-HealthApi "actions/runs/$RunId/attempts/$RunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
        $jobs = @($pages | ForEach-Object { $_.jobs })
        if ($run.head_sha -cnotmatch '^[0-9a-f]{40}$' -or $jobs.Count -eq 0 -or
            @($pages | Where-Object { !$_.ContainsKey('total_count') -or
                $_.total_count -isnot [ValueType] -or $_.total_count -is [bool] -or
                $_.total_count -ne $jobs.Count }).Count -ne 0 -or
            @($jobs | Where-Object { $_.name -ceq 'plan' }).Count -ne 1 -or
            @($jobs.id | Sort-Object -Unique).Count -ne $jobs.Count -or
            @($jobs | Where-Object { ($_.id -isnot [long] -and $_.id -isnot [int]) -or
                $_.id -le 0 -or $_.status -cne 'completed' -or
                $_.conclusion -cne 'skipped' -or @($_.steps).Count -ne 0 }).Count -ne 0) {
            throw 'Skipped cohort does not have complete, entirely nonexecuted exact-attempt jobs; candidate qualification remains unavailable.'
        }
        $summary = "### Non-UI cohort not executed`n`nNo cohort was executed: the exact-attempt plan and all jobs were skipped. Candidate qualification remains unavailable; no measurements, candidate or reference were created. Original historical verdicts remain unchanged."
        $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md')
        if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
        return
    }
    $name = "non-ui-cohort-plan-$RunId-$RunAttempt"
    $pages = Invoke-HealthApi "actions/runs/$RunId/artifacts?per_page=100" @('--paginate', '--slurp')
    $artifacts = @($pages | ForEach-Object { $_.artifacts } | Where-Object { $_.name -ceq $name })
    if ($artifacts.Count -ne 1 -or $artifacts[0].expired -or
        $artifacts[0].workflow_run.id -ne $RunId -or $artifacts[0].workflow_run.head_sha -cne $run.head_sha) {
        throw 'Exact-attempt plan is unavailable; no execution/candidate qualification can be inferred. Original hosted cancellation/failure is unchanged.'
    }
    $directory = Join-Path $WorkingDirectory 'plan'
    & gh run download $RunId --repo $FilesystemHealthRepository --name $name --dir $directory
    if ($LASTEXITCODE -ne 0) { throw 'Exact-attempt collection plan download failed.' }
    $plan = Get-Content -LiteralPath (Join-Path $directory 'plan.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 10
    $automatic = $plan.mode -ceq 'automatic-baseline'
    if ($plan.schemaVersion -notin @(1, 2) -or $plan.revision -cnotmatch '^[0-9a-f]{40}$' -or
        $plan.cohortRunId -cne [string]$RunId -or $plan.cohortRunAttempt -cne [string]$RunAttempt -or
        $plan.cohortId -cne "$($plan.revision)-$RunId-$RunAttempt" -or $plan.authority -cne 'trusted-main-push' -or
        $plan.collect -isnot [bool] -or $plan.mode -cnotin @('observation', 'automatic-baseline') -or $plan.promotion -cne 'disabled' -or
        ($plan.samples -join ',') -cne '1,2,3' -or
        ($automatic -and $plan.policyVersion -cnotin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) -or
        (!$automatic -and $plan.policyVersion -cne $(if ($plan.schemaVersion -eq 2) { 'rich-cohort-observation-v2' } else { 'non-ui-cohort-observation-v1' }))) {
        throw 'Collection plan is malformed/substituted; it is data, never execution or write authority.'
    }
    $policy = @{}
    if ($automatic) {
        if ($ApprovedPolicyVersion -cnotin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5') -or $plan.schemaVersion -ne 2) {
            throw 'A retrieved plan cannot approve or activate canonical policy; the trusted controller must select the approved version.'
        }
        Assert-TimingControl $plan (Get-TimingControlPath $plan)
        $policy.ApprovedPolicyVersion = $plan.policyVersion
    }
    if (!$plan.collect) {
        'No new cohort was executed: candidate already durably observed. No prior verdict was rewritten.' |
            Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md')
        return
    }
    & "$PSScriptRoot\Invoke-NonUiCohort.ps1" -Stage Summarize -Revision $plan.revision `
        -CiRunId ([long]$plan.ciRunId) -CiRunAttempt ([int]$plan.ciRunAttempt) `
        -CohortRunId $RunId -CohortRunAttempt $RunAttempt -WorkingDirectory (Join-Path $WorkingDirectory 'observation') `
        -HistoryRemote $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -Publish -RichScale:($plan.schemaVersion -eq 2) @policy
} catch {
    $originalError = $_
    $savedSummary = Join-Path $WorkingDirectory 'observation\summary.md'
    $summary = if (Test-Path -LiteralPath $savedSummary -PathType Leaf) {
        (Get-Content -LiteralPath $savedSummary -Raw) + "`n`nObserver error: $([Net.WebUtility]::HtmlEncode($_.Exception.Message)). Original collection/release verdicts remain unchanged."
    } else {
        "### Non-UI cohort history unavailable`n`n$([Net.WebUtility]::HtmlEncode($_.Exception.Message))`n`nOriginal collection/release verdicts are unchanged; unavailable execution evidence is not successful verification."
    }
    if ($ApprovedPolicyVersion -and !(Test-Path (Join-Path $WorkingDirectory 'observation\record.json')) -and
        (Get-Variable run -ErrorAction SilentlyContinue) -and $null -ne $run -and
        $run.Contains('path') -and $run.path -ceq '.github/workflows/non-ui-cohorts.yml') {
        try {
            $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
            $_lhPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'LaneHealth.ps1'))
            if ($null -eq $_ol -or $_ol.Value['LaneHealth.ps1'] -cne $_lhPath) { . $_lhPath }
            $commit = Publish-TimingUnavailable $run $originalError.Exception.Message `
                (Join-Path $WorkingDirectory 'unavailable-history.git') $HistoryRemote -AllowLocalFixture:$AllowLocalFixture
            $summary += "`n`nBaseline-ineligible unavailable attempt retained: $commit. Candidate qualification remains unknown."
        } catch { $summary += "`n`nUnavailable-attempt publication FAILED: $([Net.WebUtility]::HtmlEncode($_.Exception.Message))" }
    }
    $summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md')
    if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    throw $originalError
}
