param(
    [Parameter(Mandatory)][ValidateSet('Plan', 'Summarize')][string]$Stage,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [ValidateRange(0, [long]::MaxValue)][long]$CiRunId = 0,
    [ValidateRange(0, [int]::MaxValue)][int]$CiRunAttempt = 0,
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$CohortRunId,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$CohortRunAttempt,
    [Parameter(Mandatory)][string]$WorkingDirectory,
    [switch]$Pilot,
    [switch]$RichScale,
    [ValidateSet(3, 5)][int]$ExpectedSamples = 3,
    [hashtable]$TestPolicy,
    [switch]$AllowLocalFixture,
    [switch]$CheckHistory,
    [switch]$ReadHistory,
    [switch]$TimingPolicyPreview,
    [ValidateSet('ci-timing-preview-v1', 'ci-timing-preview-v2', 'ci-timing-preview-v3')][string]$TimingPolicyVersion = 'ci-timing-preview-v2',
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$ApprovedPolicyVersion,
    [ValidatePattern('^[0-9a-f]{40}$')][string]$BootstrapRevision,
    [switch]$InitializeBootstrap,
    [switch]$PublishPlan,
    [switch]$PublishDecision,
    [switch]$Publish,
    [switch]$SuppressReferencePromotion,
    [switch]$AllowQueuedMainDispatch,
    [ValidateSet('', 'diagnostic-nightly', 'diagnostic-manual')][string]$DiagnosticMode = '',
    [string]$DiagnosticDecisionPath,
    [string]$TerminalControllerJob,
    [string]$HistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [string]$SourceGitDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
foreach ($_dep in @('FilesystemHealth.ps1', 'ReleaseGitHub.ps1', 'NonUiCohort.ps1', 'TimingPolicy.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($null -eq $_ol -or $_ol.Value[$_dep] -cne $_depPath) {
        . $_depPath
        $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
    }
}
$ReleaseRepository = $FilesystemHealthRepository
$isDiagnostic = -not [string]::IsNullOrEmpty($DiagnosticMode)
if (!$isDiagnostic -and ($CiRunId -le 0 -or $CiRunAttempt -le 0)) {
    throw 'Non-diagnostic cohort execution requires exact CiRunId and CiRunAttempt.'
}
if ($isDiagnostic -and ($Publish -or $PublishPlan -or $PublishDecision -or $InitializeBootstrap -or $Pilot -or $TimingPolicyPreview -or $null -ne $TestPolicy -or $Stage -cne 'Summarize' -or !$RichScale -or !$ApprovedPolicyVersion)) {
    throw 'Diagnostic cohort mode is strictly read-only Summarize with RichScale and ApprovedPolicyVersion, and cannot publish canonical history or references.'
}
if ($AllowQueuedMainDispatch -and (!$ApprovedPolicyVersion -or $isDiagnostic)) {
    throw 'Queued main dispatch requires approved automatic baseline policy, never diagnostic mode.'
}
if ($SourceGitDirectory -and !$AllowLocalFixture) {
    throw 'A local source Git directory is reserved for explicit isolated public-contract fixtures.'
}
$effectivePolicy = $null
if (!$ApprovedPolicyVersion -or $isDiagnostic) {
    $effectivePolicy = if ($SourceGitDirectory) {
        Get-SourceTimingPolicyVersion $Revision -GitDirectory $SourceGitDirectory
    } else { Get-SourceTimingPolicyVersion $Revision -Hosted }
} elseif ($SourceGitDirectory) {
    throw 'Automatic baseline source policy comes only from its verified actual-main object store.'
}
New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
if ($Publish -and ($Pilot -or $null -ne $TestPolicy)) { throw 'Manual pilot/TEST policy cannot publish authoritative live history.' }
if ($TimingPolicyPreview -and ($Publish -or $Stage -cne 'Summarize')) {
    throw 'Unapproved policy previews are read-only summaries, never collection or canonical history writes.'
}
if ($ApprovedPolicyVersion -and (!$RichScale -or $Pilot -or $TimingPolicyPreview -or $null -ne $TestPolicy)) {
    throw 'Automatic baselines require explicit approved complete-rich policy, never pilot, TEST or preview authority.'
}
if ($PublishPlan -and (!$ApprovedPolicyVersion -or $Stage -cne 'Plan')) {
    throw 'Durable collection plans require explicit approved automatic planning.'
}
if ($InitializeBootstrap -and (!$PublishPlan -or $BootstrapRevision)) {
    throw 'Explicit latest-main bootstrap initialization is trusted automatic planning only, never a moving replacement.'
}
if ($PublishDecision -and (!$ApprovedPolicyVersion -or $Stage -cne 'Summarize' -or $ExpectedSamples -ne 3)) {
    throw 'Only the approved three-execution decision can authorize bounded cohort extension.'
}
if ($null -ne $TestPolicy) {
    if (!$AllowLocalFixture -or $TestPolicy.version -cne $(if ($RichScale) { 'TEST-rich-range-v2' } else { 'TEST-non-ui-range-v1' })) {
        throw 'Explicit TEST policy is allowed only at the isolated fixture boundary, never live calibration.'
    }
    Assert-HealthNumber $TestPolicy.maximumRangeSeconds 'TEST maximumRangeSeconds'
} elseif ($ExpectedSamples -eq 5 -and !$TimingPolicyPreview -and !$ApprovedPolicyVersion) { throw 'Live extension eligibility/noise policy is pending calibration; five samples cannot be invented.' }
$run = $null
if (!$isDiagnostic) {
    $run = Invoke-HealthApi "actions/runs/$CiRunId/attempts/$CiRunAttempt"
    if ($run.id -ne $CiRunId -or $run.run_attempt -ne $CiRunAttempt) {
        throw 'Required CI run/attempt identity differs from the collection request.'
    }
    Assert-TrustedCi -Candidate $run.head_sha -CiRunId $CiRunId -RunAttempt $CiRunAttempt -RequireCurrentLayout
    if (!$Pilot -and $run.head_sha -cne $Revision) { throw 'Collection requires successful required CI at this exact candidate.' }
}
$history = $null
$historyError = $null
if ($CheckHistory -or $ReadHistory -or $Publish -or $ApprovedPolicyVersion) {
    try {
        $_ol = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
        $_lhPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'LaneHealth.ps1'))
        if ($null -eq $_ol -or $_ol.Value['LaneHealth.ps1'] -cne $_lhPath) { . $_lhPath }
        $recordTypes = Get-LaneHealthRecordTypes
        foreach ($type in (Get-NonUiCohortRecordTypes).GetEnumerator()) { $recordTypes[$type.Key] = $type.Value }
        $history = Open-HealthHistory (Join-Path $WorkingDirectory 'history.git') $HistoryRemote `
            -RecordTypes $recordTypes -AllowLocalFixture:$AllowLocalFixture
        if ($ApprovedPolicyVersion -and !$isDiagnostic) {
            Set-TimingMainContext $history
            Assert-TimingMainRevision $history $Revision
        }
    } catch { $historyError = $_ }
}

function Assert-QueuedMainDispatchClaim($HistoryObj, $CollectionObj) {
    if ($CollectionObj.event -cne 'workflow_dispatch') { return }
    if (!$AllowQueuedMainDispatch -or $CollectionObj.path -cne '.github/workflows/main-validation.yml' -or
        ($CollectionObj.Contains('head_branch') -and $CollectionObj.head_branch -cne 'main')) {
        throw 'workflow_dispatch cannot authorize automatic baseline collection without a verified durable main-push queue claim.'
    }
    if (!$HistoryObj) { throw 'Queued main dispatch requires verified ci-health-data queue history.' }
    $matched = @($HistoryObj.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
        $_.entryKind -ceq 'main-push' -and $_.authority -ceq 'trusted-main-push' -and
        $_.revision -ceq $Revision -and $_.ciRunId -ceq [string]$CiRunId -and $_.ciRunAttempt -ceq [string]$CiRunAttempt -and
        $_.validationRunId -ceq [string]$CohortRunId -and $_.validationRunAttempt -ceq [string]$CohortRunAttempt -and
        $_.validationEvent -ceq 'workflow_dispatch'
    })
    if ($matched.Count -ne 1) {
        throw 'Queued main dispatch lacks its uniquely durable trusted-main-push queue claim on ci-health-data.'
    }
}
if ($Stage -ceq 'Plan') {
    if ($null -ne $historyError) { throw $historyError }
    $previous = @()
    if ($null -ne $history) {
        $previous = @($history.records | Where-Object { $_.ContainsKey('recordType') -and $_.recordType -ceq 'performance-cohort' -and
            $_.schemaVersion -eq $(if ($RichScale) { 2 } else { 1 }) })
    }
    $collect = !@($previous | Where-Object { $_.revision -ceq $Revision }).Count
    $unqualifiedAttempts = @()
    if ($history) {
        $unqualifiedAttempts = @($history.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'cohort-observation' -and
            $_.cohortRunId -ceq [string]$CohortRunId
        })
    }
    if ($unqualifiedAttempts.Count) { $collect = $false }
    if ($ApprovedPolicyVersion) {
        if ($InitializeBootstrap -and !@($history.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'timing-bootstrap' -and $_.policyVersion -ceq $ApprovedPolicyVersion
        }).Count) { $BootstrapRevision = $history.mainRevision }
        $BootstrapRevision = Get-TimingBootstrap $history $BootstrapRevision -PolicyVersion $ApprovedPolicyVersion
    } elseif (!$Pilot) {
        $main = Invoke-HealthApi 'git/ref/heads/main'
        if (!$previous.Count -and $main.object.sha -cne $Revision) { throw 'Initial collection must use the qualifying latest main revision.' }
        if ($previous.Count -and $main.object.sha -cne $Revision) {
            $comparison = Invoke-HealthApi "compare/$Revision...$($main.object.sha)"
            if ($comparison.status -cnotin @('ahead', 'identical')) { throw 'Queued candidate is no longer in trusted main ancestry.' }
        }
    }
    $plan = [ordered]@{
        schemaVersion = if ($RichScale) { 2 } else { 1 }; revision = $Revision
        ciRevision = $run.head_sha; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiRunAttempt
        cohortId = "$Revision-$CohortRunId-$CohortRunAttempt"
        cohortRunId = [string]$CohortRunId; cohortRunAttempt = [string]$CohortRunAttempt
        samples = @(1, 2, 3); mode = if ($ApprovedPolicyVersion) { 'automatic-baseline' } else { 'observation' }; promotion = 'disabled'
        authority = if ($Pilot) { 'pilot-observation' } else { 'trusted-main-push' }
        policyVersion = if ($ApprovedPolicyVersion) { $ApprovedPolicyVersion } elseif ($RichScale) { 'rich-cohort-observation-v2' } else { 'non-ui-cohort-observation-v1' }
        collect = $collect; reason = if ($collect) { 'New qualifying observation' }
            elseif ($unqualifiedAttempts.Count) { 'Original unqualified attempt retained; reruns cannot manufacture a new eligible cohort.' }
            else { 'Already durably observed; no retry-until-green.' }
    }
    if ($ApprovedPolicyVersion) {
        $plan.bootstrapRevision = $BootstrapRevision
        $plan.mainRevision = $history.mainRevision
        $plan.historySnapshot = $history.tip
        $plan.recordType = 'timing-plan'; $plan.repository = $FilesystemHealthRepository
        $plan.observedAt = [DateTimeOffset]::UtcNow.ToString('O')
    }
    if ($PublishPlan) {
        $collection = Invoke-HealthApi "actions/runs/$CohortRunId/attempts/$CohortRunAttempt"
        Assert-QueuedMainDispatchClaim $history $collection
        Assert-TimingAutomation $collection $CohortRunId $CohortRunAttempt -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$AllowQueuedMainDispatch
        $pending = @()
        if (!@($history.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-bootstrap' -and $_.policyVersion -ceq $ApprovedPolicyVersion }).Count) {
            $pending += @{
                schemaVersion = 1; recordType = 'timing-bootstrap'; repository = $FilesystemHealthRepository
                authority = 'trusted-main-push'; revision = $BootstrapRevision; policyVersion = $ApprovedPolicyVersion
                mainRevision = $history.mainRevision; observedAt = $plan.observedAt
            }
        }
        $pending += $plan
        $null = Publish-HealthRecords $history $pending
    }
    $plan | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'plan.json')
    return
}
$collection = Invoke-HealthApi "actions/runs/$CohortRunId/attempts/$CohortRunAttempt"
if ($isDiagnostic) {
    $diagAllowedEvents = if ($DiagnosticMode -ceq 'diagnostic-nightly') { @('schedule', 'workflow_dispatch') } else { @('workflow_dispatch') }
    $diagPathOk = $collection.path -ceq '.github/workflows/main-validation.yml'
    if (!$diagPathOk -and $DiagnosticMode -ceq 'diagnostic-manual' -and $collection.path -ceq '.github/workflows/ci.yml' -and
        $collection.event -ceq 'workflow_dispatch' -and $collection.Contains('referenced_workflows')) {
        $diagPrefix = "$FilesystemHealthRepository/.github/workflows/main-validation-diagnostic.yml@"
        $diagPathOk = @($collection.referenced_workflows | Where-Object {
            $_.Contains('path') -and $_.path -is [string] -and $_.path.StartsWith($diagPrefix, [StringComparison]::Ordinal)
        }).Count -ge 1
    }
    if ($collection.id -ne $CohortRunId -or $collection.run_attempt -ne $CohortRunAttempt -or
        $collection.head_repository.full_name -cne $FilesystemHealthRepository -or
        !$diagPathOk -or
        $collection.event -cnotin $diagAllowedEvents) {
        throw 'Diagnostic cohort evaluation requires an authenticated Main validation schedule or workflow_dispatch attempt.'
    }
} else {
    $autoAllowedEvent = $collection.event -ceq 'workflow_run' -or
        ($AllowQueuedMainDispatch -and $collection.path -ceq '.github/workflows/main-validation.yml' -and
            $collection.event -ceq 'workflow_dispatch' -and
            (!$collection.Contains('head_branch') -or $collection.head_branch -ceq 'main'))
    if ($collection.id -ne $CohortRunId -or $collection.run_attempt -ne $CohortRunAttempt -or
        $collection.head_repository.full_name -cne $FilesystemHealthRepository -or
        (!$Pilot -and (!$autoAllowedEvent -or $collection.path -cnotin @('.github/workflows/non-ui-cohorts.yml', '.github/workflows/main-validation.yml'))) -or
        ($Pilot -and ($collection.event -cne 'workflow_dispatch' -or $collection.path -cne '.github/workflows/scale-verification.yml'))) {
        throw 'Only the authenticated trusted collection workflow or explicit read-only pilot can collect samples.'
    }
    if (!$Pilot) { Assert-QueuedMainDispatchClaim $history $collection }
}
if ($Pilot -and $collection.head_sha -cne $Revision) { throw 'A pilot must execute its explicitly selected trusted controller revision, never arbitrary candidate code.' }
$terminalControllerSealing = $Publish -and $TerminalControllerJob -and $collection.path -ceq '.github/workflows/main-validation.yml' -and $collection.status -ceq 'in_progress'
if ($Publish -and $collection.status -cne 'completed' -and !$terminalControllerSealing) { throw 'An in-progress cohort cannot seal immutable authoritative history.' }
$cohortId = "$Revision-$CohortRunId-$CohortRunAttempt"
$sourcePolicyVersion = $null
$diagDecision = $null
$decisions = @()
if ($isDiagnostic) {
    $null = Get-ApprovedTimingPolicy $ApprovedPolicyVersion
    $sourcePolicyVersion = $effectivePolicy
    if ($DiagnosticDecisionPath) {
        if (!(Test-Path -LiteralPath $DiagnosticDecisionPath -PathType Leaf)) {
            throw 'Diagnostic cohort decision file is missing.'
        }
        $diagDecision = Get-Content -LiteralPath $DiagnosticDecisionPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
        if ($diagDecision.revision -cne $Revision -or $diagDecision.cohortRunId -cne [string]$CohortRunId -or
            $diagDecision.cohortRunAttempt -cne [string]$CohortRunAttempt -or @($diagDecision.samples).Count -ne 3) {
            throw 'Diagnostic three-sample decision record does not match this candidate, run and attempt.'
        }
        if (($diagDecision.extraSamples -join ',') -ceq '4,5') { $ExpectedSamples = 5 }
    }
} elseif ($ApprovedPolicyVersion) {
    $null = Get-ApprovedTimingPolicy $ApprovedPolicyVersion
    if ($null -ne $historyError) {
        $failure = "### Automatic timing history FAILED`n`n$([Net.WebUtility]::HtmlEncode($historyError.Exception.Message))`nPrevious canonical references and original collection/release outcomes are unchanged."
        $failure | Set-Content (Join-Path $WorkingDirectory 'summary.md')
        if ($env:GITHUB_STEP_SUMMARY) { $failure | Add-Content $env:GITHUB_STEP_SUMMARY }
        throw $historyError
    }
    $BootstrapRevision = Get-TimingBootstrap $history $BootstrapRevision -PolicyVersion $ApprovedPolicyVersion
    $plans = @($history.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-plan' -and
        $_.revision -ceq $Revision -and $_.cohortRunId -ceq [string]$CohortRunId -and $_.cohortRunAttempt -ceq [string]$CohortRunAttempt })
    if ($plans.Count -ne 1 -or !$plans[0].collect -or $plans[0].ciRunId -cne [string]$CiRunId -or
        $plans[0].ciRunAttempt -cne [string]$CiRunAttempt) { throw 'Automatic collection requires its uniquely durable authenticated plan.' }
    $sourcePolicyVersion = Get-SourceTimingPolicyVersion $Revision -GitDirectory $history.directory
    $effectivePolicy = $sourcePolicyVersion
    $decisions = @($history.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-decision' -and
        $_.revision -ceq $Revision -and $_.cohortRunId -ceq [string]$CohortRunId -and $_.cohortRunAttempt -ceq [string]$CohortRunAttempt })
    if ($decisions.Count -eq 1 -and ($decisions[0].cohort.extraSamples -join ',') -ceq '4,5') { $ExpectedSamples = 5 }
    elseif ($ExpectedSamples -eq 5) { throw 'Five executions require the preserved eligible three-execution extension decision, never artifact authority.' }
    if ($Publish -or $PublishDecision) {
        Assert-TimingAutomation $collection $CohortRunId $CohortRunAttempt -AllowLocalFixture:$AllowLocalFixture -AllowQueuedMainDispatch:$AllowQueuedMainDispatch
    }
}
$pages = Invoke-HealthApi "actions/runs/$CohortRunId/attempts/$CohortRunAttempt/jobs?per_page=100" @('--paginate', '--slurp')
$jobs = @($pages | ForEach-Object { $_.jobs })
if ($terminalControllerSealing) {
    $terminalMatches = @($jobs | Where-Object { $_.name -ceq $TerminalControllerJob })
    $unfinishedOthers = @($jobs | Where-Object { $_.name -cne $TerminalControllerJob -and $_.status -cne 'completed' })
    if ($terminalMatches.Count -ne 1 -or $unfinishedOthers.Count -ne 0) {
        throw 'An in-progress cohort cannot seal immutable authoritative history while measurement jobs remain unfinished.'
    }
}
$pages = Invoke-HealthApi "actions/runs/$CohortRunId/artifacts?per_page=100" @('--paginate', '--slurp')
$artifacts = @($pages | ForEach-Object { $_.artifacts })
$requestedSamples = $ExpectedSamples
$maximumObserved = 0
foreach ($job in $jobs) {
    if ($ApprovedPolicyVersion -and $job.conclusion -ceq 'skipped') { continue }
    if ($job.name -cmatch '(^| / )Non-UI cohort sample \((?<number>[1-9][0-9]*)\)$') {
        $maximumObserved = [Math]::Max($maximumObserved, [int]$Matches.number)
    }
    if ($RichScale -and $job.name -cmatch '(^| / )Rich cohort (prefix|tail|union) \((?<number>[1-9][0-9]*)\)$') {
        $maximumObserved = [Math]::Max($maximumObserved, [int]$Matches.number)
    }
}
foreach ($artifact in $artifacts) {
    if ($artifact.name -cmatch ("^non-ui-cohort-" + [regex]::Escape($cohortId) + '-sample-(?<number>[1-9][0-9]*)$')) {
        $maximumObserved = [Math]::Max($maximumObserved, [int]$Matches.number)
    }
    if ($RichScale -and $artifact.name -cmatch ("^rich-cohort-" + [regex]::Escape($cohortId) + '-sample-(?<number>[1-9][0-9]*)-(prefix|tail|union)$')) {
        $maximumObserved = [Math]::Max($maximumObserved, [int]$Matches.number)
    }
}
if ($maximumObserved -gt 5) { throw 'Unexpected execution exceeds the five-execution controller bound; no eligible cohort can be inferred.' }
$unexpectedExecutions = $maximumObserved -gt $ExpectedSamples
if ($unexpectedExecutions) { $ExpectedSamples = 5 }
$samples = @()
for ($number = 1; $number -le $ExpectedSamples; $number++) {
    $name = "non-ui-cohort-$cohortId-sample-$number"
    $matches = @($jobs | Where-Object { $_.name -cmatch "(^| / )Non-UI cohort sample \($number\)$" })
    $sample = [ordered]@{
        number = $number; jobId = $null; runnerId = $null; invocationId = $null; jobOutcome = 'missing'
        runnerOutcome = 'unavailable'; runnerFailure = $null; validation = 'incomplete'; measurements = $null; tests = $null
        seriesKey = $null; configuration = $null; diagnostics = @()
        evidence = @{ state = 'missing'; artifactId = $null; digest = $null; expiresAt = $null
            url = "https://github.com/$FilesystemHealthRepository/actions/runs/$CohortRunId/attempts/$CohortRunAttempt" }
    }
    if ($matches.Count -eq 1) {
        $sample.jobId = $matches[0].id
        $sample.runnerId = if ($matches[0].Contains('runner_id')) { $matches[0].runner_id } else { $null }
        $sample.jobOutcome = $matches[0].conclusion
        $sample.validation = switch -CaseSensitive ($matches[0].conclusion) {
            'failure' { 'failure' }; 'cancelled' { 'cancelled' }; 'skipped' { 'skipped' }; default { 'incomplete' }
        }
    } else { $sample.diagnostics += 'Missing or duplicate independent sample job.' }
    $found = @($artifacts | Where-Object { $_.name -ceq $name })
    if ($found.Count -eq 1) {
        $artifact = $found[0]
        $sample.evidence.artifactId = $artifact.id; $sample.evidence.digest = $artifact.digest
        $sample.evidence.expiresAt = $artifact.expires_at
        if ($artifact.expired) { $sample.evidence.state = 'expired' }
        elseif ($artifact.workflow_run.id -ne $CohortRunId -or $artifact.workflow_run.head_sha -cne $collection.head_sha) {
            $sample.evidence.state = 'rejected'; $sample.diagnostics += 'Artifact controller/run identity differs.'
        } else {
            $directory = Join-Path $WorkingDirectory "sample-$number-$([guid]::NewGuid().ToString('N'))"
            & gh run download $CohortRunId --repo $FilesystemHealthRepository --name $name --dir $directory
            if ($LASTEXITCODE -ne 0) {
                $sample.evidence.state = 'unavailable'; $sample.diagnostics += 'Artifact download failed.'
            } else {
                $sample.evidence.state = 'available'
                try { Read-NonUiCohortSample $sample $directory $Revision $cohortId ([string]$CohortRunId) ([string]$CohortRunAttempt) -RequirePairedReport:([bool]$ApprovedPolicyVersion) -ExpectedPolicyVersion $effectivePolicy }
                catch {
                    $sample.evidence.state = 'rejected'
                    if ($sample.validation -ceq 'success') { $sample.validation = 'incomplete' }
                    $sample.diagnostics += "Complete sample rejected: $($_.Exception.Message)"
                }
                if ($matches.Count -ne 1 -or $matches[0].status -cne 'completed') { $sample.validation = 'incomplete' }
                elseif ($matches[0].conclusion -cne 'success') {
                    $sample.validation = switch -CaseSensitive ($matches[0].conclusion) {
                        'failure' { 'failure' }; 'cancelled' { 'cancelled' }; 'skipped' { 'skipped' }; default { 'incomplete' }
                    }
                }
            }
        }
    } else { $sample.diagnostics += 'Missing or duplicate exact-sample artifact; other executions cannot fill the gap.' }
    if ($RichScale) {
        Read-RichCohortSample $sample $WorkingDirectory $Revision $cohortId ([string]$CohortRunId) ([string]$CohortRunAttempt) $jobs $artifacts $collection $effectivePolicy
    }
    $samples += $sample
}
if ($ApprovedPolicyVersion -and $ExpectedSamples -eq 5 -and (($decisions.Count -eq 1) -or ($null -ne $diagDecision))) {
    $initialSamples = if ($decisions.Count -eq 1) { $decisions[0].cohort.samples } else { $diagDecision.samples }
    for ($index = 0; $index -lt 3; $index++) {
        $initial = ConvertTo-HealthCanonicalValue $initialSamples[$index] | ConvertTo-Json -Depth 30 -Compress
        $current = ConvertTo-HealthCanonicalValue $samples[$index] | ConvertTo-Json -Depth 30 -Compress
        if ($initial -cne $current) {
            $samples[$index].validation = 'incomplete'
            $samples[$index].diagnostics += 'The preserved original three-execution evidence changed or became unavailable; replacements cannot authorize an eligible extension.'
        }
    }
}
$seen = @{}
foreach ($sample in $samples) {
    $parts = @($sample)
    if ($RichScale) { $parts += @($sample.rich.prefix, $sample.rich.tail, $sample.rich.union) }
    foreach ($part in $parts) {
      foreach ($field in @('jobId', 'runnerId', 'invocationId')) {
        if ($null -eq $part[$field]) { continue }
        $key = "$field-$($part[$field])"
        if ($seen.ContainsKey($key)) {
            $previous = $seen[$key]
            foreach ($duplicate in @($previous, $sample)) {
                if ($duplicate.validation -ceq 'success') { $duplicate.validation = 'incomplete' }
                $duplicate.diagnostics += "Independent execution identity was reused: $field."
            }
        } else { $seen[$key] = $sample }
      }
    }
}
$reliability = [ordered]@{ attempts = $samples.Count }
foreach ($outcome in @('success', 'failure', 'incomplete', 'cancelled', 'skipped')) {
    $reliability[$outcome] = @($samples | Where-Object { $_.validation -ceq $outcome }).Count
}
$complete = $reliability.success -eq $ExpectedSamples -and !$unexpectedExecutions
if ($ApprovedPolicyVersion -and ($sourcePolicyVersion -cne $ApprovedPolicyVersion -or
    ($collection.status -ceq 'completed' -and $collection.conclusion -cne 'success'))) { $complete = $false }
$compatible = !@($samples | Where-Object { $null -eq $_.seriesKey }).Count -and
    @($samples | ForEach-Object { $_.seriesKey } | Select-Object -Unique).Count -eq 1
if ($RichScale) {
    $compatible = $compatible -and !@($samples | Where-Object { $null -eq $_.rich.seriesKey }).Count -and
        @($samples | ForEach-Object { $_.rich.seriesKey } | Select-Object -Unique).Count -eq 1
}
$metrics = Get-NonUiCohortMetrics $samples
$eligibility = if (!$complete) { 'rejected' } elseif (!$compatible) { 'inconclusive' } else { 'pending-calibration' }
$extraSamples = @()
if ($complete -and $compatible -and $null -ne $TestPolicy) {
    $inconsistent = $metrics.executionSeconds.range -gt $TestPolicy.maximumRangeSeconds
    if ($RichScale) {
        $inconsistent = $inconsistent -or $metrics.'prefix-executionSeconds'.range -gt $TestPolicy.maximumRangeSeconds -or
            $metrics.'tail-executionSeconds'.range -gt $TestPolicy.maximumRangeSeconds
    }
    if ($inconsistent) {
        $eligibility = if ($ExpectedSamples -eq 3) { 'inconsistent' } else { 'inconclusive' }
        if ($ExpectedSamples -eq 3) { $extraSamples = @(4, 5) }
    } else { $eligibility = 'TEST-eligible' }
}
$record = [ordered]@{
    schemaVersion = if ($RichScale) { 2 } else { 1 }; recordType = 'performance-cohort'; repository = $FilesystemHealthRepository
    revision = $Revision; cohortId = $cohortId; cohortRunId = [string]$CohortRunId; cohortRunAttempt = [string]$CohortRunAttempt
    ciRevision = if ($run) { $run.head_sha } else { $null }; ciRunId = if ($isDiagnostic) { $null } else { [string]$CiRunId }; ciRunAttempt = if ($isDiagnostic) { $null } else { [string]$CiRunAttempt }
    controllerRevision = $collection.head_sha; observedAt = [DateTimeOffset]::UtcNow.ToString('O')
    jobOutcomes = @($jobs | ForEach-Object { @{ id = $_.id; name = $_.name; status = $_.status; outcome = $_.conclusion } })
    collectionStatus = $collection.status
    collectionOutcome = if ($collection.ContainsKey('conclusion') -and $collection.conclusion) { $collection.conclusion } else { 'unavailable' }
    authority = if ($isDiagnostic) { $DiagnosticMode } elseif ($Pilot) { 'pilot-observation' } else { 'trusted-main-push' }
    mode = if ($isDiagnostic) { 'diagnostic' } else { 'observation' }; promotion = 'disabled'; richScaleAcceptance = if (!$RichScale) { 'not-executed' } elseif ($complete) { 'complete' } else { 'rejected' }
    policyVersion = if ($null -ne $TestPolicy) { $TestPolicy.version } elseif ($RichScale) { 'rich-cohort-observation-v2' } else { 'non-ui-cohort-observation-v1' }
    effectivePolicyVersion = $effectivePolicy; sourcePolicyRevision = $Revision
    testPolicy = $TestPolicy; samples = $samples; reliability = $reliability
    validation = if ($complete) { 'success' } else { 'rejected' }
    timingHealth = if ($complete) { 'unbaselined' } else { 'inconclusive' }
    eligibility = $eligibility; metrics = $metrics; extraSamples = $extraSamples
    requestedSamples = $requestedSamples; unexpectedExecutions = $unexpectedExecutions
    reference = $null; historySnapshot = $null
    historyDiagnostics = if ($null -ne $historyError) { @("History read failed: $($historyError.Exception.Message)") } else { @() }
}
if ($isDiagnostic) {
    $record.policyVersion = $ApprovedPolicyVersion
    $record.sourcePolicyVersion = $sourcePolicyVersion
    $record.sourcePolicyCompatible = $sourcePolicyVersion -ceq $ApprovedPolicyVersion
    if (!$record.sourcePolicyCompatible) { $record.historyDiagnostics += 'Candidate source policy differs from approved diagnostic policy.' }
    foreach ($sample in $record.samples) {
        $sample.rich.seriesKey = $null
        try { $sample.rich.seriesKey = Get-RichCohortSeriesKey $sample $effectivePolicy }
        catch {
            $diagMsg = "Complete cohort comparison unavailable: $($_.Exception.Message)"
            if ($sample.diagnostics -cnotcontains $diagMsg) { $sample.diagnostics += $diagMsg }
        }
    }
    $diagRef = $null
    $diagSnapshot = if ($history) { $history.tip } else { $null }
    if ($history) {
        if ($diagDecision -and $diagDecision.Contains('reference') -and $null -ne $diagDecision.reference -and $diagDecision.reference.Contains('recordPath')) {
            $diagSnapshot = $diagDecision.historySnapshot
            $diagRef = Get-TimingSavedCohort $history $diagDecision.reference.recordPath
        } else {
            $key = Get-TimingCohortKey $record
            if ($key) { $diagRef = Get-TimingCanonicalReference $history $key $Revision -AllowNonMainCandidate }
        }
    }
    $record.historySnapshot = $diagSnapshot
    if ($diagRef) {
        $record.reference = @{
            kind = 'pinned-eligible-reference'; recordPath = Get-NonUiCohortPath $diagRef
            revision = $diagRef.revision; cohortId = $diagRef.cohortId; observedAt = $diagRef.observedAt
            ageSeconds = ([DateTimeOffset]$record.observedAt - [DateTimeOffset]$diagRef.observedAt).TotalSeconds
            medianSeconds = $diagRef.metrics.executionSeconds.median
            deltaSeconds = if ($record.metrics.Contains('executionSeconds')) { $record.metrics.executionSeconds.median - $diagRef.metrics.executionSeconds.median } else { $null }
            evidenceUrl = $diagRef.samples[0].evidence.url
            evidenceState = 'retained-metadata-only'
        }
    }
    Set-TimingPolicyEvaluation $record $diagRef $diagSnapshot -PolicyVersion $ApprovedPolicyVersion
    $record.eligibility = $record.timingEvaluation.eligibility
    $record.timingHealth = $record.timingEvaluation.health
    $record.extraSamples = @($record.timingEvaluation.additionalSamples)
    $record.promotion = 'disabled'
} elseif ($ApprovedPolicyVersion) {
    $record.mode = 'automatic-baseline'; $record.policyVersion = $ApprovedPolicyVersion
    $record.mainRevision = $history.mainRevision; $record.bootstrapRevision = $BootstrapRevision
    $record.sourcePolicyVersion = $sourcePolicyVersion
    $record.sourcePolicyCompatible = $sourcePolicyVersion -ceq $ApprovedPolicyVersion
    if (!$record.sourcePolicyCompatible) { $record.historyDiagnostics += 'Original source policy is not activated; legacy observations cannot be promoted as current eligible evidence.' }
    Set-TimingCanonicalComparison $record $history
} elseif ($null -ne $history) { Set-NonUiCohortComparison $record $history }
if (!$isDiagnostic) { Assert-NonUiCohortRecord $record (Get-NonUiCohortPath $record) }
if ($TimingPolicyPreview) { Set-TimingPolicyPreview $record $history $TimingPolicyVersion }
elseif (!$ApprovedPolicyVersion -and $effectivePolicy -cin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
    Set-TimingPolicyEvaluation $record -PolicyVersion $effectivePolicy
}
$record | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'record.json')
$publication = if ($isDiagnostic) { 'diagnostic read-only (no canonical history or reference writes)' } else { 'read-only observation' }
$publicationError = $null
if ($null -ne $historyError) { $publication = 'blocked: history read failed' }
elseif ($Publish) {
    try {
        $publication = Publish-HealthRecord $history $record
        if ($ApprovedPolicyVersion) {
            if ($SuppressReferencePromotion) {
                $publication += '; retained: canonical reference promotion suppressed by upstream validation failure'
            } else {
                $publication += '; ' + (Publish-TimingReference $history $record $publication)
            }
        }
    }
    catch { $publicationError = $_; $publication = "FAILED: $($_.Exception.Message)" }
} elseif ($PublishDecision) {
    try {
        $decision = @{
            schemaVersion = 1; recordType = 'timing-decision'; repository = $FilesystemHealthRepository
            authority = 'trusted-main-push'; policyVersion = $ApprovedPolicyVersion
            revision = $Revision; cohortRunId = [string]$CohortRunId; cohortRunAttempt = [string]$CohortRunAttempt
            cohort = $record
        }
        $publication = Publish-HealthRecord $history $decision
    } catch { $publicationError = $_; $publication = "FAILED: $($_.Exception.Message)" }
}
$summary = Format-NonUiCohort $record $publication
if ($TimingPolicyPreview) { $summary += Format-TimingPolicyPreview $record.policyPreview }
elseif ($record.Contains('timingEvaluation')) { $summary += Format-TimingPolicyEvaluation $record.timingEvaluation }
$summary | Set-Content -LiteralPath (Join-Path $WorkingDirectory 'summary.md')
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
if ($null -ne $historyError) { throw $historyError }
if ($null -ne $publicationError) { throw $publicationError }
if ($record.Contains('timingEvaluation') -and $record.timingEvaluation.blocking) {
    throw 'Approved timing policy rejects this cohort; all original attempts remain recorded.'
}
