if (!(Get-Command Get-LaneHealthRecordTypes -ErrorAction SilentlyContinue) -or
    !(Get-Variable -Name RichTypingVersions -Scope Script -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\LaneHealth.ps1"
}
if (!(Get-Command Assert-MainQualificationProof -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\MainValidation.ps1"
}

function Test-ReleaseProperty($Object, [string]$Name) {
    if ($null -eq $Object) { return $false }
    if ($Object -is [Collections.IDictionary]) { return $Object.Contains($Name) }
    return ($Object.PSObject.Properties.Name -ccontains $Name)
}

function Resolve-ReleaseGitDirectory([string]$GitDirectory, [string]$SourceDirectory) {
    if ($GitDirectory) { return $GitDirectory }
    if (!$SourceDirectory) { return $null }
    $dotGit = Join-Path $SourceDirectory '.git'
    if (Test-Path -LiteralPath $dotGit -PathType Container) { return $dotGit }
    $resolved = (& git -C $SourceDirectory rev-parse --absolute-git-dir 2>$null)
    if ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($resolved)) { return $resolved.Trim() }
    return $null
}

function Assert-RenewalOriginalQualification {
    param(
        [Parameter(Mandatory)]$Product,
        [string]$Repository = $ReleaseRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [Collections.IDictionary]$History,
        [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
        [string]$HistoryDirectory,
        [switch]$AllowLocalFixture,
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

    $resolvedGitDir = Resolve-ReleaseGitDirectory -GitDirectory $GitDirectory -SourceDirectory $SourceDirectory
    $hasUpstream = Test-ReleaseProperty $Product 'upstreamQualification'

    if ($hasUpstream) {
        Assert-ReleaseUpstreamQualificationProvenance $Product
        $uq = $Product.upstreamQualification
        if ($uq.source -cne 'main-validation' -or $uq.recordType -cne 'main-qualification' -or
            $uq.authority -cne 'trusted-main-push') {
            throw 'Post-cutover metadata renewal requires authoritative main-validation original qualification.'
        }
        $ownedHistoryDir = $null
        try {
            if ($null -eq $History) {
                $targetDir = if ($HistoryDirectory) {
                    $HistoryDirectory
                } else {
                    $ownedHistoryDir = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts\rnq-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
                    $ownedHistoryDir
                }
                $History = Open-HealthHistory $targetDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
            }

            $proofArgs = @{
                ExpectedRevision = [string]$Product.sourceSha
                History = $History
                ValidationRunId = [long]$uq.validationRunId
                ValidationRunAttempt = [int]$uq.validationRunAttempt
                Repository = $Repository
                OfflineHistoryOnly = $true
            }
            if ($resolvedGitDir) { $proofArgs.GitDirectory = $resolvedGitDir }
            elseif ($SourceDirectory) { $proofArgs.SourceDirectory = $SourceDirectory }
            elseif ($ReadApi) { $proofArgs.ReadApi = $ReadApi }

            $proof = Assert-MainQualificationProof @proofArgs

            if (!$proof -or $proof.recordType -cne 'main-qualification' -or
                $proof.authority -cne 'trusted-main-push' -or
                $proof.authoritative -isnot [bool] -or !$proof.authoritative -or
                $proof.productionQualified -isnot [bool] -or !$proof.productionQualified -or
                $proof.verdict -cne 'qualified' -or
                $null -eq $proof.lowerTierCi -or
                $proof.lowerTierCi.contractVersion -cne 'ci-two-tier-v2' -or
                !$proof.lowerTierCi.accepted -or
                $proof.higherTierGraph.outcome -cne 'success' -or
                $proof.higherTierGraph.countedAsCohortSample -or
                $proof.cohort.validation -cne 'success' -or
                $proof.cohort.richScaleAcceptance -cne 'complete' -or
                $proof.cohort.blocking) {
                throw 'Durable ci-health-data record did not satisfy authoritative post-cutover original qualification.'
            }

            $qualPath = Get-MainQualificationPath $proof
            if ($qualPath -cne $uq.qualificationPath -or
                $proof.evidenceDigests.qualificationPayloadSha256 -cne $uq.qualificationPayloadSha256 -or
                [long]$proof.lowerTierCi.runId -ne [long]$uq.ciRunId -or
                [long]$proof.lowerTierCi.runId -ne [long]$Product.ciRunId -or
                [int]$proof.lowerTierCi.consumingAttempt -ne [int]$uq.ciRunAttempt -or
                [long]$proof.higherTierValidation.runId -ne [long]$uq.validationRunId -or
                [long]$proof.higherTierValidation.runId -ne [long]$Product.verificationRunId -or
                [int]$proof.higherTierValidation.runAttempt -ne [int]$uq.validationRunAttempt -or
                $proof.higherTierGraph.selectionId -cne $uq.higherTierGraphSelectionId -or
                [long]$proof.higherTierGraph.jobId -ne [long]$uq.higherTierGraphJobId -or
                $proof.cohort.cohortId -cne $uq.cohortId -or
                [int]$proof.cohort.sampleCount -ne [int]$uq.cohortSampleCount -or
                [bool]$proof.cohort.extended -ne [bool]$uq.cohortExtended -or
                $proof.cohort.timingHealth -cne $uq.cohortTimingHealth -or
                $proof.cohort.comparisonState -cne $uq.cohortComparisonState -or
                $proof.cohort.recordPath -cne $uq.cohortRecordPath -or
                $proof.cohort.recordCommit -cne $uq.cohortRecordCommit -or
                $proof.cohort.recordSha256 -cne $uq.cohortRecordSha256) {
                throw 'Published upstreamQualification provenance disagrees with the durable authenticated ci-health-data record.'
            }

            $null = Invoke-HealthGit $History.directory @('merge-base', '--is-ancestor', $uq.qualificationCommit, $History.tip)
            $savedBlob = (Invoke-HealthGit $History.directory @('rev-parse', "$($uq.qualificationCommit):$qualPath")).Trim()
            $currentBlob = (Invoke-HealthGit $History.directory @('rev-parse', "$($History.tip):$qualPath")).Trim()
            if ($savedBlob -cne $currentBlob) {
                throw 'Durable ci-health-data qualification record changed after original product publication.'
            }

            return [ordered]@{
                source = 'main-validation'
                relabeledAsMainValidation = $false
                authoritative = $true
                productionQualified = $true
                durableHistoryUsed = $true
                qualificationVersion = $proof.qualificationVersion
                recordType = $proof.recordType
                authority = $proof.authority
                workflowPath = $proof.higherTierValidation.workflowPath
                validationRunId = [long]$proof.higherTierValidation.runId
                validationRunAttempt = [int]$proof.higherTierValidation.runAttempt
                ciRunId = [long]$proof.lowerTierCi.runId
                ciRunAttempt = [int]$proof.lowerTierCi.consumingAttempt
                ciContractVersion = $proof.lowerTierCi.contractVersion
                ciHasReusedWorkers = [bool]$proof.lowerTierCi.hasReusedWorkers
                higherTierGraphSelectionId = $proof.higherTierGraph.selectionId
                higherTierGraphJobId = [long]$proof.higherTierGraph.jobId
                cohortId = $proof.cohort.cohortId
                cohortSampleCount = [int]$proof.cohort.sampleCount
                cohortExtended = [bool]$proof.cohort.extended
                cohortTimingHealth = $proof.cohort.timingHealth
                cohortComparisonState = $proof.cohort.comparisonState
                cohortRecordPath = $proof.cohort.recordPath
                cohortRecordCommit = $proof.cohort.recordCommit
                cohortRecordSha256 = $proof.cohort.recordSha256
                durableHistoryBranch = 'ci-health-data'
                qualificationPath = $qualPath
                qualificationCommit = [string]$uq.qualificationCommit
                qualificationPayloadSha256 = [string]$proof.evidenceDigests.qualificationPayloadSha256
            }
        } finally {
            if ($ownedHistoryDir -and (Test-Path -LiteralPath $ownedHistoryDir)) {
                Remove-Item -LiteralPath $ownedHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    # Pre-cutover historical release path (no upstreamQualification). Never downgrade a ci-two-tier-v2 release.
    $policyArgs = @{ Revision = [string]$Product.sourceSha; Repository = $Repository }
    if ($resolvedGitDir) { $policyArgs.GitDirectory = $resolvedGitDir }
    elseif ($SourceDirectory) { $policyArgs.SourceDirectory = $SourceDirectory }
    elseif ($ReadApi) { $policyArgs.ReadApi = $ReadApi }
    $sourcePolicies = Get-MainValidationSourcePolicies @policyArgs
    if ($sourcePolicies.acceptance -ceq 'ci-two-tier-v2') {
        throw "Post-cutover product release $($Product.tag) ($($Product.sourceSha)) uses ci-two-tier-v2 but lacks upstreamQualification; it cannot downgrade to pre-cutover historical renewal. Migration blocker: ship a new authoritative main-push product release qualified by Main validation."
    }

    try {
        if ([long]$Product.verificationRunId -eq [long]$Product.ciRunId) {
            throw 'Historical verificationRunId cannot equal ciRunId.'
        }
        $ciArgs = @{ Candidate = [string]$Product.sourceSha; CiRunId = [long]$Product.ciRunId }
        if ($ReadApi) { $ciArgs.ReadApi = $ReadApi }
        Assert-TrustedCi @ciArgs

        $readHistApi = {
            param([string]$Endpoint, [bool]$Paginate = $false)
            if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
            if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
            return Invoke-ReleaseApi $Endpoint
        }
        $verRunId = [long]$Product.verificationRunId
        $verRun = & $readHistApi "repos/$Repository/actions/runs/$verRunId" $false
        if (!$verRun -or [long]$verRun.id -ne $verRunId -or
            $verRun.path -cne '.github/workflows/release.yml' -or
            $verRun.event -cne 'workflow_run' -or
            !(Test-ReleaseProperty $verRun 'head_branch') -or $verRun.head_branch -cne 'main' -or
            $verRun.head_sha -cne $Product.sourceSha -or
            $verRun.status -cne 'completed' -or $verRun.conclusion -cne 'success' -or
            !(Test-ReleaseProperty $verRun 'head_repository') -or $verRun.head_repository.full_name -cne $Repository -or
            ((Test-ReleaseProperty $verRun 'repository') -and $verRun.repository.full_name -cne $Repository)) {
            throw "Original historical release.yml verification run $verRunId is missing, failed, or mismatched."
        }
        $verPages = & $readHistApi "repos/$Repository/actions/runs/$verRunId/jobs?per_page=100" $true
        $verJobs = @($verPages | ForEach-Object { $_.jobs })
        if ($verJobs.Count -eq 0) { throw "Original historical release.yml run $verRunId has no jobs." }
        foreach ($job in $verJobs) {
            if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
                throw "Historical release.yml run $verRunId contains non-passing job '$($job.name)' ($($job.status)/$($job.conclusion))."
            }
        }
        foreach ($requiredJob in @('plan', 'publish', 'scale / Thorough non-UI performance')) {
            $matched = @($verJobs | Where-Object { $_.name -ceq $requiredJob })
            if ($matched.Count -ne 1 -or $matched[0].conclusion -cne 'success') {
                throw "Historical release.yml run $verRunId lacks passing required job '$requiredJob'."
            }
        }
        $isolatedNames = @(
            'scale / Rich combined normal and held-export saves',
            'scale / Rich logical Join, delivery, reopen and navigation',
            'scale / Complete scale acceptance union'
        )
        $legacyName = 'scale / Genuine 10,000-Person WPF scale'
        $isolatedCounts = @($isolatedNames | ForEach-Object {
            $n = $_
            @($verJobs | Where-Object { $_.name -ceq $n -and $_.conclusion -ceq 'success' }).Count
        })
        $isolatedAny = @($verJobs | Where-Object { $_.name -cin $isolatedNames })
        $legacyMatched = @($verJobs | Where-Object { $_.name -ceq $legacyName -and $_.conclusion -ceq 'success' })
        $legacyAny = @($verJobs | Where-Object { $_.name -ceq $legacyName })

        $requiresIsolated = $false
        if ($resolvedGitDir) {
            $scaleWf = (& git "--git-dir=$resolvedGitDir" show "$($Product.sourceSha):.github/workflows/scale-verification.yml" 2>$null) -join "`n"
            if ($LASTEXITCODE -eq 0 -and $scaleWf.Contains('Complete scale acceptance union')) {
                $requiresIsolated = $true
            }
        }

        $layout = $null
        if ((@($isolatedCounts | Where-Object { $_ -eq 1 }).Count -eq 3) -and $isolatedAny.Count -eq 3 -and $legacyAny.Count -eq 0) {
            $layout = 'isolated-workers'
        } elseif (!$requiresIsolated -and $legacyAny.Count -eq 1 -and $legacyMatched.Count -eq 1 -and $isolatedAny.Count -eq 0) {
            $layout = 'legacy-single-worker'
        } else {
            throw "Historical release.yml run $verRunId lacks complete passing UI-scale verification jobs."
        }

        return [ordered]@{
            source = 'historical-pre-cutover-release'
            relabeledAsMainValidation = $false
            authoritative = $true
            productionQualified = $true
            durableHistoryUsed = $false
            ciRunId = [long]$Product.ciRunId
            originalVerificationRunId = $verRunId
            originalVerificationWorkflowPath = '.github/workflows/release.yml'
            originalVerificationLayout = $layout
        }
    } catch {
        throw "Historical pre-cutover original qualification proof for $($Product.tag) ($($Product.sourceSha)) cannot be authenticated ($($_.Exception.Message)). Migration blocker: metadata renewal does not fabricate acceptance or run hidden scale tests; ship a new authoritative main-push product release qualified by Main validation instead."
    }
}

function Assert-ReleaseRehearsalQualification {
    param(
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}\z')][string]$Candidate,
        [Parameter(Mandatory)][AllowEmptyString()][string]$DiagnosticValidationRunId,
        [AllowEmptyString()][string]$DiagnosticValidationRunAttempt = '1',
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Repository = $ReleaseRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [TimeSpan]$MaxAge = [TimeSpan]::FromDays(7),
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow,
        [scriptblock]$ReadApi,
        [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product release rehearsal requires repository $ReleaseRepository, not $Repository."
    }
    $trimmedRunId = if ($null -ne $DiagnosticValidationRunId) { $DiagnosticValidationRunId.Trim() } else { '' }
    $trimmedAttempt = if ($null -ne $DiagnosticValidationRunAttempt) { $DiagnosticValidationRunAttempt.Trim() } else { '' }
    if ($trimmedRunId -cnotmatch '^[1-9][0-9]*\z') {
        throw "Product release rehearsal requires an explicit completed diagnostic Main validation run ID (-DiagnosticValidationRunId) for candidate $Candidate. Run Main validation in diagnostic-manual mode for this exact candidate first; rehearsal does not run scale suites itself."
    }
    if ($trimmedAttempt -cnotmatch '^[1-9][0-9]*\z') {
        throw "Product release rehearsal requires a positive integer diagnostic Main validation attempt (-DiagnosticValidationRunAttempt), not '$DiagnosticValidationRunAttempt'."
    }
    $runId = [long]$trimmedRunId
    $runAttempt = [int]$trimmedAttempt

    $latestRun = Invoke-MainValidationApi "repos/$Repository/actions/runs/$runId" $false $ReadApi
    if (!$latestRun -or [long]$latestRun.id -ne $runId -or
        $latestRun.path -cne $MainValidationWorkflowPath -or
        $latestRun.status -cne 'completed' -or $latestRun.conclusion -cne 'success' -or
        !(Test-ReleaseProperty $latestRun 'head_repository') -or $latestRun.head_repository.full_name -cne $Repository -or
        ((Test-ReleaseProperty $latestRun 'repository') -and $latestRun.repository.full_name -cne $Repository)) {
        throw "Diagnostic Main validation run $runId is missing, failed, incomplete, or untrusted for rehearsal."
    }
    if ([int]$latestRun.run_attempt -ne $runAttempt) {
        throw "Diagnostic Main validation run $runId attempt $runAttempt is stale or superseded by attempt $($latestRun.run_attempt)."
    }

    $resolvedGitDir = Resolve-ReleaseGitDirectory -GitDirectory $GitDirectory -SourceDirectory $SourceDirectory
    $readArgs = @{
        ExpectedRevision = $Candidate
        ValidationRunId = $runId
        ValidationRunAttempt = $runAttempt
        WorkingDirectory = $WorkingDirectory
        Repository = $Repository
        DownloadArtifact = $DownloadArtifact
    }
    if ($resolvedGitDir) { $readArgs.GitDirectory = $resolvedGitDir }
    elseif ($SourceDirectory) { $readArgs.SourceDirectory = $SourceDirectory }
    if ($ReadApi) { $readArgs.ReadApi = $ReadApi }

    $proof = Read-DiagnosticValidationProof @readArgs

    if (!$proof -or $proof.recordType -cne 'diagnostic-validation' -or
        $proof.authority -cnotin @('diagnostic-nightly', 'diagnostic-manual') -or
        $proof.authoritative -isnot [bool] -or $proof.authoritative -or
        $proof.productionQualified -isnot [bool] -or $proof.productionQualified -or
        $proof.referenceEligible -isnot [bool] -or $proof.referenceEligible -or
        $proof.verdict -cne 'diagnostic-passed' -or
        $proof.revision -cne $Candidate -or
        $proof.higherTierGraph.outcome -cne 'success' -or
        $proof.higherTierGraph.countedAsCohortSample -or
        $proof.cohort.validation -cne 'success' -or
        $proof.cohort.richScaleAcceptance -cne 'complete' -or
        $proof.cohort.blocking) {
        throw 'Diagnostic validation proof did not satisfy non-publishing rehearsal qualification requirements.'
    }

    $issuedAt = [DateTimeOffset]::Parse($proof.issuedAt)
    if ($issuedAt -gt $Now.AddMinutes(5)) {
        throw 'Diagnostic validation proof has a future issuedAt timestamp.'
    }
    if ($MaxAge -gt [TimeSpan]::Zero -and ($Now - $issuedAt) -gt $MaxAge) {
        throw "Diagnostic validation proof from $($proof.issuedAt) is stale (older than $([int]$MaxAge.TotalHours) hours); run fresh diagnostic Main validation for candidate $Candidate."
    }

    return [ordered]@{
        source = 'diagnostic-rehearsal'
        relabeledAsMainValidation = $false
        recordType = $proof.recordType
        authority = $proof.authority
        authoritative = $false
        productionQualified = $false
        referenceEligible = $false
        rehearsalOnly = $true
        candidate = $Candidate
        validationRunId = $runId
        validationRunAttempt = $runAttempt
        workflowPath = $proof.higherTierValidation.workflowPath
        issuedAt = $proof.issuedAt
        higherTierGraphSelectionId = $proof.higherTierGraph.selectionId
        higherTierGraphJobId = [long]$proof.higherTierGraph.jobId
        cohortId = $proof.cohort.cohortId
        cohortSampleCount = [int]$proof.cohort.sampleCount
        cohortExtended = [bool]$proof.cohort.extended
        cohortTimingHealth = $proof.cohort.timingHealth
        cohortComparisonState = $proof.cohort.comparisonState
        qualificationPayloadSha256 = $proof.evidenceDigests.qualificationPayloadSha256
        proof = $proof
    }
}

function Assert-ReleaseUpstreamQualification {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [string]$Candidate,
        [Collections.IDictionary]$History,
        [Collections.IDictionary]$CandidateRecord,
        [string]$Repository = $ReleaseRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
        [string]$HistoryDirectory,
        [switch]$AllowLocalFixture,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product Release upstream qualification requires repository $ReleaseRepository, not $Repository."
    }
    if ($Candidate -and $Candidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Product Release upstream qualification requires an exact 40-character candidate revision.'
    }
    if ($null -ne $CandidateRecord) {
        if ($CandidateRecord.authority -cne 'trusted-main-push' -or
            $CandidateRecord.recordType -cne 'main-qualification' -or
            $CandidateRecord.authoritative -isnot [bool] -or !$CandidateRecord.authoritative -or
            $CandidateRecord.productionQualified -isnot [bool] -or !$CandidateRecord.productionQualified) {
            throw 'Diagnostic or non-authoritative validation records cannot satisfy Product Release qualification.'
        }
    }

    $mvLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId" $false $ReadApi
    $mvExact = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt" $false $ReadApi
    foreach ($check in @(@('latest', $mvLatest, $null), @('exact attempt', $mvExact, $ValidationRunAttempt))) {
        $label = $check[0]; $run = $check[1]; $expectedAttempt = $check[2]
        if (!$run -or $run.id -ne $ValidationRunId -or
            ($null -ne $expectedAttempt -and $run.run_attempt -ne $expectedAttempt) -or
            $run.path -cne $MainValidationWorkflowPath -or
            $run.event -cne 'workflow_run' -or
            !$run.Contains('head_branch') -or $run.head_branch -cne 'main' -or
            $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
            !$run.Contains('head_repository') -or $run.head_repository.full_name -cne $Repository -or
            ($run.Contains('repository') -and $run.repository.full_name -cne $Repository)) {
            throw "Product Release requires a completed, successful authoritative Main validation workflow_run on main ($label failed verification); lower-tier CI alone, PR, fork, nightly or manual runs cannot authorize publication."
        }
    }
    if ($mvLatest.run_attempt -lt $ValidationRunAttempt) {
        throw 'Main validation latest attempt metadata is inconsistent with the triggering attempt.'
    }

    $ownedHistoryDir = $null
    try {
        if ($null -eq $History) {
            $targetDir = if ($HistoryDirectory) {
                $HistoryDirectory
            } else {
                $ownedHistoryDir = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts\rq-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
                $ownedHistoryDir
            }
            $History = Open-HealthHistory $targetDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        }

        $matches = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification' -and
            $_.higherTierValidation -is [Collections.IDictionary] -and
            $_.higherTierValidation.runId -ceq [string]$ValidationRunId -and
            $_.higherTierValidation.runAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($matches.Count -eq 0) {
            throw "No durable authenticated Main validation qualification record exists on ci-health-data for run $ValidationRunId attempt $ValidationRunAttempt; workflow-green status alone cannot authorize Product Release."
        }
        if ($matches.Count -gt 1) {
            throw "Multiple durable qualification records exist for Main validation run $ValidationRunId attempt $ValidationRunAttempt; ambiguous qualification cannot authorize Product Release."
        }
        $durable = $matches[0]
        $resolvedCandidate = [string]$durable.revision
        if ($Candidate -and $resolvedCandidate -cne $Candidate) {
            throw "Durable Main validation qualification for run $ValidationRunId attempt $ValidationRunAttempt belongs to revision $resolvedCandidate, not requested candidate $Candidate."
        }

        $proofArgs = @{
            ExpectedRevision = $resolvedCandidate
            History = $History
            ValidationRunId = $ValidationRunId
            ValidationRunAttempt = $ValidationRunAttempt
            Repository = $Repository
        }
        if ($null -ne $CandidateRecord) { $proofArgs.CandidateRecord = $CandidateRecord }
        if ($GitDirectory) {
            $proofArgs.GitDirectory = $GitDirectory
        } elseif ($SourceDirectory) {
            $dotGit = Join-Path $SourceDirectory '.git'
            if (Test-Path -LiteralPath $dotGit -PathType Container) {
                $proofArgs.GitDirectory = $dotGit
            } else {
                $resolvedGitDir = (& git -C $SourceDirectory rev-parse --absolute-git-dir 2>$null)
                if ($LASTEXITCODE -eq 0 -and ![string]::IsNullOrWhiteSpace($resolvedGitDir)) {
                    $proofArgs.GitDirectory = $resolvedGitDir.Trim()
                } else {
                    $proofArgs.SourceDirectory = $SourceDirectory
                }
            }
        }
        if ($ReadApi) { $proofArgs.ReadApi = $ReadApi }
        $proof = Assert-MainQualificationProof @proofArgs

        if (!$proof -or $proof.recordType -cne 'main-qualification' -or
            $proof.authority -cne 'trusted-main-push' -or
            $proof.authoritative -isnot [bool] -or !$proof.authoritative -or
            $proof.productionQualified -isnot [bool] -or !$proof.productionQualified -or
            $proof.verdict -cne 'qualified' -or
            $null -eq $proof.lowerTierCi -or
            $proof.lowerTierCi.contractVersion -cne 'ci-two-tier-v2' -or
            !$proof.lowerTierCi.accepted -or
            $proof.higherTierGraph.outcome -cne 'success' -or
            $proof.higherTierGraph.countedAsCohortSample -or
            $proof.cohort.validation -cne 'success' -or
            $proof.cohort.richScaleAcceptance -cne 'complete' -or
            $proof.cohort.blocking) {
            throw 'Upstream Main validation proof did not satisfy authoritative Product Release qualification requirements.'
        }

        $ciLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$($proof.lowerTierCi.runId)" $false $ReadApi
        if (!$ciLatest -or $ciLatest.run_attempt -lt [int]$proof.lowerTierCi.consumingAttempt) {
            throw 'Lower-tier CI latest attempt metadata is inconsistent with the qualified consuming attempt.'
        }

        $qualPath = Get-MainQualificationPath $proof
        $qualCommit = (Invoke-HealthGit $History.directory @('log', '-n', '1', '--format=%H', $History.tip, '--', $qualPath)).Trim()
        if ($qualCommit -cnotmatch '^[0-9a-f]{40}\z') {
            throw "Cannot resolve durable ci-health-data commit for qualification record $qualPath."
        }

        return [ordered]@{
            qualification = $proof
            candidate = $resolvedCandidate
            ciRunId = [long]$proof.lowerTierCi.runId
            ciRunAttempt = [int]$proof.lowerTierCi.consumingAttempt
            validationRunId = [long]$proof.higherTierValidation.runId
            validationRunAttempt = [int]$proof.higherTierValidation.runAttempt
            qualificationVersion = $proof.qualificationVersion
            qualificationPath = $qualPath
            qualificationCommit = $qualCommit
            qualificationPayloadSha256 = $proof.evidenceDigests.qualificationPayloadSha256
            cohortId = $proof.cohort.cohortId
            cohortSampleCount = [int]$proof.cohort.sampleCount
            cohortExtended = [bool]$proof.cohort.extended
            cohortTimingHealth = $proof.cohort.timingHealth
            cohortComparisonState = $proof.cohort.comparisonState
            cohortRecordPath = $proof.cohort.recordPath
            cohortRecordCommit = $proof.cohort.recordCommit
            cohortRecordSha256 = $proof.cohort.recordSha256
            historyTip = $History.tip
        }
    } finally {
        if ($ownedHistoryDir -and (Test-Path -LiteralPath $ownedHistoryDir)) {
            Remove-Item -LiteralPath $ownedHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Assert-ReleaseVerification(
    [string]$PerformanceDirectory, [string]$UiScaleDirectory, [string]$Candidate, [DateTimeOffset]$StartedAt,
    [string]$ExpectedPolicyVersion,
    [string]$TimingHistoryRemote = 'https://github.com/geevensingh/org-explorer.git',
    [switch]$AllowLocalFixture,
    [ValidateSet('rich-note-original-v1', 'rich-note-continuous-v2')][string]$ExpectedTypingVersion
) {
    . "$PSScriptRoot\PerformanceSuite.ps1"
    . "$PSScriptRoot\DesktopResults.ps1"
    . "$PSScriptRoot\UiScaleResults.ps1"
    if (!$ExpectedPolicyVersion) { $ExpectedPolicyVersion = Get-SourceTimingPolicyVersion $Candidate }
    if (!$ExpectedTypingVersion) {
        $ExpectedTypingVersion = if ($AllowLocalFixture -or $ExpectedPolicyVersion -ceq 'rich-scale-original-v1') { 'rich-note-original-v1' }
            else { Get-SourceTimingPolicyVersion $Candidate -NoteTyping }
    }
    $policy = Get-ApprovedTimingPolicy $ExpectedPolicyVersion
    foreach ($suite in @('non-ui-performance', 'ui-scale')) {
        $directory = if ($suite -eq 'non-ui-performance') { $PerformanceDirectory } else { $UiScaleDirectory }
        $rootReport = Join-Path $directory 'result.json'
        $reportText = Get-Content -LiteralPath $rootReport -Raw
        $report = $reportText | ConvertFrom-Json
        if ($suite -eq 'ui-scale') {
            if ($report.suite -cne 'ui-scale' -or $report.outcome -cne 'success' -or
                $report.verificationMode -cne 'isolated-workers' -or $report.revision -cne $Candidate -or
                $report.expectedRevision -cne $Candidate -or $report.runDirectory -cnotmatch '^run-[0-9a-f]{32}$') {
                throw 'Release requires the fresh complete isolated UI-scale union, not a legacy single-worker result.'
            }
            $run = Join-Path $directory $report.runDirectory
            if ((Get-Content (Join-Path $run 'result.json') -Raw) -cne $reportText) {
                throw 'UI-scale union root and unique-run evidence disagree.'
            }
            Assert-UiScaleUnion (Join-Path $run 'prefix') (Join-Path $run 'tail') $Candidate $report.runId $report.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion -ExpectedTypingVersion $ExpectedTypingVersion
            foreach ($worker in @('prefix', 'tail')) {
                $execution = (Get-UiScaleWorkerResult (Join-Path $run $worker) $worker $Candidate $report.runId $report.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion).report
                $limit = if ($worker -ceq 'prefix') { $policy.prefixSafetySeconds } else { $policy.tailSafetySeconds }
                if ([DateTimeOffset]$execution.startedAt -lt $StartedAt -or
                    [DateTimeOffset]$execution.completedAt -gt [DateTimeOffset]::UtcNow -or
                    ([DateTimeOffset]$execution.completedAt - [DateTimeOffset]$execution.startedAt).TotalSeconds -gt $limit) {
                    throw 'Release requires both fresh current-execution rich workers within their source-bound safety limits.'
                }
            }
            continue
        }
        Assert-ScaleCleanupDisposition $report $ExpectedPolicyVersion $directory
        if ($report.suite -cne $suite -or $report.outcome -cne 'success' -or
            $report.revision -cne $Candidate -or $report.expectedRevision -cne $Candidate -or
            $report.trackedChanges -ne $false -or $report.untrackedChanges -ne $false -or
            $report.ceilingSeconds -ne 660 -or $report.executionSeconds -lt 0 -or $report.executionSeconds -gt 660 -or
            $report.runDirectory -cnotmatch '^run-[0-9a-f]{32}$' -or
            [DateTimeOffset]$report.startedAt -lt $StartedAt -or
            [DateTimeOffset]$report.completedAt -lt [DateTimeOffset]$report.startedAt -or
            [DateTimeOffset]$report.completedAt -gt [DateTimeOffset]::UtcNow -or
            ([DateTimeOffset]$report.completedAt - [DateTimeOffset]$report.startedAt).TotalSeconds -gt 660) {
            throw "Release requires fresh, complete, clean, exact-candidate $suite success from this execution. Nightly or previous artifacts are not approval."
        }
        $run = Join-Path $directory $report.runDirectory
        if ((Get-Content -LiteralPath (Join-Path $run 'result.json') -Raw) -cne $reportText) { throw 'Suite root and unique-run evidence disagree.' }
        if ($suite -eq 'non-ui-performance') {
            if ($report.filter -cne $PerformanceFilter -or
                (Compare-Object @($PerformanceTests) @($report.requiredTests))) { throw 'Incomplete release performance selection.' }
            Assert-PerformanceResults $run
        }
    }
    if ($ExpectedPolicyVersion -cin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
        $evaluations = @()
        $union = Get-Content (Join-Path $UiScaleDirectory 'result.json') -Raw | ConvertFrom-Json
        $owned = Join-Path $UiScaleDirectory $union.runDirectory
        foreach ($worker in @('prefix', 'tail')) {
            $result = Get-UiScaleWorkerResult (Join-Path $owned $worker) $worker $Candidate $union.runId $union.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion
            $metrics = @()
            if ($worker -ceq 'prefix') {
                foreach ($phase in @('normal-executable', 'background-export')) {
                    $note = Get-Content (Join-Path $result.run "scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json") -Raw |
                        ConvertFrom-Json -AsHashtable
                    $metrics += @{ name = "note-durability-$phase"; value = $note.localDurability.p95Ms
                        samples = $note.localDurability.samplesMs; budgetMs = 1500; goalMs = 1000 }
                }
            }
            if ($ExpectedPolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) {
                $phase = if ($worker -ceq 'prefix') { 'background-export' } else { 'normal-executable' }
                $scenario = if ($worker -ceq 'prefix') { 'scale-mutation-save-prefix' } else { 'scale-mutation-delivery-tail' }
                $profile = Get-Content (Join-Path $result.run "$scenario-ui-sqlite-rich-profile-latency-$phase.json") -Raw |
                    ConvertFrom-Json -AsHashtable
                $metrics += @{ name = "profile-save-$phase"; value = $profile.p95Ms
                    samples = $profile.samplesMs; budgetMs = $policy.richProfileCeilingMs; goalMs = $policy.richProfileGoalMs }
            }
            $record = @{
                recordType = 'release-verification'; lane = "ui-scale-$worker"; validation = 'success'
                revision = $Candidate; runId = $union.runId; runAttempt = $union.runAttempt
                measurements = @{ executionSeconds = $result.report.executionSeconds; metrics = $metrics }
            }
            Set-TimingPolicyEvaluation $record -PolicyVersion $ExpectedPolicyVersion
            $evaluations += $record
            if ($env:GITHUB_STEP_SUMMARY) { Format-TimingPolicyEvaluation $record.timingEvaluation | Add-Content $env:GITHUB_STEP_SUMMARY }
        }
        ConvertTo-Json -InputObject @($evaluations) -Depth 30 | Set-Content (Join-Path $UiScaleDirectory 'timing-evaluation.json')
        . "$PSScriptRoot\LaneHealth.ps1"
        $comparison = New-TimingExecutionRecord $PerformanceDirectory (Join-Path $owned 'prefix') (Join-Path $owned 'tail') $Candidate $union.runId $union.runAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion
        $history = $null
        try {
            $historyDirectory = Join-Path (Split-Path $UiScaleDirectory -Parent) ('th-' + [guid]::NewGuid().ToString('N').Substring(0, 12) + '.git')
            $history = Open-HealthHistory $historyDirectory `
                $TimingHistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
            Set-TimingExecutionComparison $comparison $history
        } catch {
            $comparison.comparisonDiagnostics += "Available-reference comparison is unavailable: $($_.Exception.Message)"
            Write-Warning $comparison.comparisonDiagnostics[-1]
            Set-TimingPolicyEvaluation $comparison $null $(if ($history) { $history.tip } else { $null }) -PolicyVersion $ExpectedPolicyVersion
        }
        $comparison.verificationScope = 'one fresh exact-candidate execution; never a three-to-five collection cohort'
        if ($comparison.comparisonDiagnostics.Count -and $comparison.timingEvaluation.health -ceq 'green') {
            $comparison.timingEvaluation.health = 'inconclusive'
        }
        if ($comparison.Contains('knownSeriousCohorts') -and $comparison.knownSeriousCohorts.Count) {
            $comparison.timingEvaluation.blocking = $true; $comparison.timingEvaluation.health = 'red'
        }
        $comparison | ConvertTo-Json -Depth 40 | Set-Content (Join-Path $UiScaleDirectory 'timing-comparison.json')
        if ($env:GITHUB_STEP_SUMMARY) { Format-TimingPolicyEvaluation $comparison.timingEvaluation | Add-Content $env:GITHUB_STEP_SUMMARY }
        if ($comparison.Contains('knownSeriousCohorts')) {
            foreach ($cohort in $comparison.knownSeriousCohorts) {
                $message = "Already available approved serious-relative evidence: [$($cohort.cohortId)]($($cohort.evidenceUrl)); pinned reference ``$($cohort.referenceRevision)``."
                if ($env:GITHUB_STEP_SUMMARY) { $message | Add-Content $env:GITHUB_STEP_SUMMARY }
            }
        }
        if ($comparison.timingEvaluation.blocking) { throw 'Fresh release validation passed, but already available approved serious-relative evidence blocks this candidate.' }
    }
}
