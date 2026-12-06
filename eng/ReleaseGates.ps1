$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

foreach ($_dep in @('LaneHealth.ps1', 'MainValidation.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($script:OrgExplorerLoadedScripts[$_dep] -cne $_depPath) { . $_depPath }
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
    $hasManualCi = Test-ReleaseProperty $Product 'manualCiDispatch'
    if ($hasUpstream -and $hasManualCi) {
        throw 'Original product release provenance cannot combine upstreamQualification and manualCiDispatch.'
    }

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

    if ($hasManualCi) {
        Assert-ReleaseManualCiDispatchProvenance $Product
        $mc = $Product.manualCiDispatch
        try {
            $ciArgs = @{
                Candidate = [string]$Product.sourceSha
                CiRunId = [long]$mc.ciRunId
                RunAttempt = [int]$mc.ciRunAttempt
                RequireCurrentLayout = $true
            }
            if ($ReadApi) { $ciArgs.ReadApi = $ReadApi }
            Assert-TrustedCi @ciArgs

            $readManualApi = {
                param([string]$Endpoint, [bool]$Paginate = $false)
                if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
                if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
                return Invoke-ReleaseApi $Endpoint
            }
            $relRunId = [long]$mc.releaseRunId
            $relRunAttempt = [int]$mc.releaseRunAttempt
            $relRunPath = "repos/$Repository/actions/runs/$relRunId/attempts/$relRunAttempt"
            $relRun = & $readManualApi $relRunPath $false
            if (!$relRun -or [long]$relRun.id -ne $relRunId -or
                [int]$relRun.run_attempt -ne $relRunAttempt -or
                $relRun.path -cne '.github/workflows/release.yml' -or
                $relRun.event -cne 'workflow_dispatch' -or
                !(Test-ReleaseProperty $relRun 'head_branch') -or $relRun.head_branch -cne 'main' -or
                !(Test-ReleaseProperty $relRun 'head_sha') -or $relRun.head_sha -cnotmatch '^[0-9a-f]{40}\z' -or
                $relRun.status -cne 'completed' -or $relRun.conclusion -cne 'success' -or
                !(Test-ReleaseProperty $relRun 'head_repository') -or $relRun.head_repository.full_name -cne $Repository -or
                ((Test-ReleaseProperty $relRun 'repository') -and $relRun.repository.full_name -cne $Repository)) {
                throw "Original manual-CI release.yml run $relRunId attempt $relRunAttempt is missing, failed, or mismatched."
            }
            $relPages = & $readManualApi "$relRunPath/jobs?per_page=100" $true
            $relJobs = @($relPages | ForEach-Object { $_.jobs })
            if ($relJobs.Count -eq 0) { throw "Original manual-CI release.yml run $relRunId attempt $relRunAttempt has no jobs." }
            foreach ($job in $relJobs) {
                if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
                    throw "Manual-CI release.yml run $relRunId attempt $relRunAttempt contains non-passing job '$($job.name)' ($($job.status)/$($job.conclusion))."
                }
                if ($job.name -cin @('renewal-plan', 'renew-metadata') -and $job.conclusion -cne 'skipped') {
                    throw "Manual-CI release.yml run $relRunId attempt $relRunAttempt unexpectedly executed renewal job '$($job.name)'."
                }
            }
            foreach ($requiredJob in @('plan', 'publish')) {
                $matched = @($relJobs | Where-Object { $_.name -ceq $requiredJob })
                if ($matched.Count -ne 1 -or $matched[0].conclusion -cne 'success') {
                    throw "Manual-CI release.yml run $relRunId attempt $relRunAttempt lacks passing required job '$requiredJob'."
                }
            }

            return [ordered]@{
                source = 'manual-ci-dispatch'
                relabeledAsMainValidation = $false
                authoritative = $true
                productionQualified = $true
                durableHistoryUsed = $false
                authority = 'owner-manual-ci-dispatch'
                ciWorkflowPath = '.github/workflows/ci.yml'
                ciRunId = [long]$mc.ciRunId
                ciRunAttempt = [int]$mc.ciRunAttempt
                originalReleaseWorkflowPath = '.github/workflows/release.yml'
                originalReleaseRunId = $relRunId
                originalReleaseRunAttempt = $relRunAttempt
                mainValidationRun = $false
            }
        } catch {
            throw "Manual-CI original qualification proof for $($Product.tag) ($($Product.sourceSha)) cannot be authenticated ($($_.Exception.Message)). Migration blocker: metadata renewal does not fabricate acceptance; ship a new product release instead."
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
        !(Test-MainValidationDiagnosticRun -Run $latestRun -Repository $Repository) -or
        $latestRun.status -cne 'completed' -or $latestRun.conclusion -cne 'success') {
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

function Resolve-ReleaseNonPublishingMainValidation {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'workflow_dispatch')][string]$TriggerEvent,
        [Collections.IDictionary]$History,
        [string]$Repository = $ReleaseRepository,
        [string]$HistoryRemote = "https://github.com/$ReleaseRepository.git",
        [string]$HistoryDirectory,
        [switch]$AllowLocalFixture,
        [scriptblock]$ReadApi,
        [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Product Release requires repository $ReleaseRepository, not $Repository."
    }
    $mvLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId" $false $ReadApi
    $mvExact = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt" $false $ReadApi
    foreach ($check in @(@('latest', $mvLatest, $null), @('exact attempt', $mvExact, $ValidationRunAttempt))) {
        $label = $check[0]; $run = $check[1]; $expectedAttempt = $check[2]
        if (!$run -or $run.id -ne $ValidationRunId -or
            ($null -ne $expectedAttempt -and $run.run_attempt -ne $expectedAttempt) -or
            $run.path -cne $MainValidationWorkflowPath -or
            $run.event -cne $TriggerEvent -or
            !$run.Contains('head_branch') -or $run.head_branch -cne 'main' -or
            $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
            !$run.Contains('head_repository') -or $run.head_repository.full_name -cne $Repository -or
            ($run.Contains('repository') -and $run.repository.full_name -cne $Repository)) {
            throw "Product Release triggering Main validation run $ValidationRunId/$ValidationRunAttempt failed live event/source verification ($label)."
        }
    }
    if ($mvLatest.run_attempt -lt $ValidationRunAttempt) {
        throw 'Main validation latest attempt metadata is inconsistent with the triggering attempt.'
    }

    $ownedHistoryDir = $null
    $workDir = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts\rnp-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
    try {
        if ($null -eq $History) {
            $targetDir = if ($HistoryDirectory) {
                $HistoryDirectory
            } else {
                $ownedHistoryDir = Join-Path (Split-Path $PSScriptRoot -Parent) ('.artifacts\rnph-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
                $ownedHistoryDir
            }
            $History = Open-HealthHistory $targetDir $HistoryRemote -AllowLocalFixture:$AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
        }

        $qualMatches = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification' -and
            $_.higherTierValidation -is [Collections.IDictionary] -and
            $_.higherTierValidation.runId -ceq [string]$ValidationRunId -and
            $_.higherTierValidation.runAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($qualMatches.Count -gt 0) { return $null }

        $mainClaims = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
            $_.entryKind -ceq 'main-push' -and
            $_.validationRunId -ceq [string]$ValidationRunId -and
            $_.validationRunAttempt -ceq [string]$ValidationRunAttempt
        })
        if ($mainClaims.Count -gt 0) {
            $skippedAlready = @($mainClaims | Where-Object {
                $seq = [int]$_.claimSeq
                @($History.records | Where-Object {
                    $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and
                    [int]$_.claimSeq -eq $seq -and $_.disposition -ceq 'skipped-already-observed'
                }).Count -eq 1
            })
            if ($skippedAlready.Count -ne $mainClaims.Count) {
                throw "Main validation run $ValidationRunId attempt $ValidationRunAttempt claimed a trusted-main-push queue slot but lacks a durable main-qualification record."
            }
        }

        $jobPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt/jobs?per_page=100" $true $ReadApi
        $jobs = @($jobPages | ForEach-Object { $_.jobs })
        $planJobs = @($jobs | Where-Object { $_.name -ceq 'plan' -and $_.status -ceq 'completed' -and $_.conclusion -ceq 'success' })
        if ($planJobs.Count -ne 1) { return $null }
        $nonPlanExecuted = @($jobs | Where-Object { $_.name -cne 'plan' -and $_.conclusion -cne 'skipped' })

        $planArtName = "main-validation-plan-$ValidationRunId-$ValidationRunAttempt"
        $artPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/artifacts?per_page=100" $true $ReadApi
        $artifacts = @($artPages | ForEach-Object { $_.artifacts })
        $planArts = @($artifacts | Where-Object {
            $_.name -ceq $planArtName -and $_.expired -is [bool] -and !$_.expired -and
            $_.size_in_bytes -gt 0 -and $_.workflow_run.id -eq $ValidationRunId -and
            $_.workflow_run.head_sha -ceq $mvExact.head_sha
        })
        if ($planArts.Count -ne 1) { return $null }

        $planDir = Join-Path $workDir 'plan'
        New-Item -ItemType Directory -Path $workDir -Force | Out-Null
        & $DownloadArtifact $Repository ([string]$planArts[0].id) $planDir
        foreach ($entry in @(Get-ChildItem -LiteralPath $planDir -Recurse -Force)) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Main validation plan artifact must not contain filesystem links.'
            }
        }
        $planJsonPath = Join-Path $planDir 'plan.json'
        if (!(Test-Path -LiteralPath $planJsonPath -PathType Leaf)) { return $null }
        $plan = Get-Content -LiteralPath $planJsonPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
        if (!$plan.Contains('collect') -or $plan.collect -isnot [bool] -or !$plan.Contains('authority') -or !$plan.Contains('queueState')) {
            return $null
        }

        if ($TriggerEvent -ceq 'workflow_dispatch') {
            if ($plan.authority -cin @('diagnostic-manual', 'diagnostic-nightly')) {
                if ($plan.collect) {
                    $qualArtName = "main-validation-qualification-$ValidationRunId-$ValidationRunAttempt"
                    $qualArts = @($artifacts | Where-Object {
                        $_.name -ceq $qualArtName -and $_.expired -is [bool] -and !$_.expired -and
                        $_.size_in_bytes -gt 0 -and $_.workflow_run.id -eq $ValidationRunId -and
                        $_.workflow_run.head_sha -ceq $mvExact.head_sha
                    })
                    if ($qualArts.Count -ne 1) { return $null }
                    $qualDir = Join-Path $workDir 'qual'
                    & $DownloadArtifact $Repository ([string]$qualArts[0].id) $qualDir
                    foreach ($entry in @(Get-ChildItem -LiteralPath $qualDir -Recurse -Force)) {
                        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                            throw 'Diagnostic qualification artifact must not contain filesystem links.'
                        }
                    }
                    $qPath = Join-Path $qualDir 'qualification.json'
                    $dPath = Join-Path $qualDir 'diagnostic-validation.json'
                    if (!(Test-Path -LiteralPath $qPath -PathType Leaf) -or !(Test-Path -LiteralPath $dPath -PathType Leaf) -or
                        (Get-FileSha256Lower $qPath) -cne (Get-FileSha256Lower $dPath)) {
                        return $null
                    }
                    $diagRec = Get-Content -LiteralPath $qPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
                    if ($diagRec.recordType -cne 'diagnostic-validation' -or
                        $diagRec.authority -cne $plan.authority -or
                        $diagRec.authoritative -or $diagRec.productionQualified -or $diagRec.referenceEligible) {
                        return $null
                    }
                } else {
                    if ($nonPlanExecuted.Count -gt 0 -or
                        $plan.queueState -cnotin @('status-only', 'idle', 'busy', 'queued', 'deferred-behind-main')) {
                        return $null
                    }
                }
                return [ordered]@{
                    nonPublishing = $true
                    kind = if ($plan.queueState -ceq 'status-only') { 'queue-status' } else { [string]$plan.authority }
                    authority = [string]$plan.authority
                    queueState = [string]$plan.queueState
                    reason = "Non-publishing Main validation workflow_dispatch run $ValidationRunId/$ValidationRunAttempt (authority=$($plan.authority), queueState=$($plan.queueState)) has zero production release authority; product publication was not authorized."
                }
            }
            if (!$plan.collect -and $nonPlanExecuted.Count -eq 0 -and
                $plan.queueState -cin @('status-only', 'idle', 'busy', 'queued', 'deferred-behind-main', 'already-observed')) {
                return [ordered]@{
                    nonPublishing = $true
                    kind = "workflow_dispatch-$($plan.queueState)"
                    authority = [string]$plan.authority
                    queueState = [string]$plan.queueState
                    reason = "Non-collecting Main validation workflow_dispatch run $ValidationRunId/$ValidationRunAttempt (queueState=$($plan.queueState)) did not qualify a candidate; product publication was not authorized."
                }
            }
            return $null
        }

        # workflow_run that did not collect (queued behind an active cohort or already durably observed).
        if (!$plan.collect -and $nonPlanExecuted.Count -eq 0 -and $plan.Contains('candidateRevision') -and
            $plan.candidateRevision -cmatch '^[0-9a-f]{40}\z') {
            if ($plan.queueState -ceq 'queued') {
                $enqMatches = @($History.records | Where-Object {
                    $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
                    $_.entryKind -ceq 'main-push' -and $_.authority -ceq 'trusted-main-push' -and
                    $_.triggerEvent -ceq 'workflow_run' -and
                    $_.triggerRunId -ceq [string]$ValidationRunId -and
                    $_.triggerRunAttempt -ceq [string]$ValidationRunAttempt -and
                    $_.revision -ceq $plan.candidateRevision
                })
                if ($enqMatches.Count -eq 1) {
                    return [ordered]@{
                        nonPublishing = $true
                        kind = 'workflow_run-queued'
                        authority = 'trusted-main-push'
                        queueState = 'queued'
                        candidateRevision = [string]$plan.candidateRevision
                        reason = "Main validation workflow_run $ValidationRunId/$ValidationRunAttempt queued candidate $($plan.candidateRevision) behind an active cohort (collect=false); Product Release will evaluate when its queue-drain run qualifies."
                    }
                }
            } elseif ($plan.queueState -ceq 'already-observed') {
                $priorMatches = @($History.records | Where-Object {
                    $_.Contains('recordType') -and
                    (($_.recordType -ceq 'performance-cohort' -and $_.schemaVersion -eq 2 -and $_.revision -ceq $plan.candidateRevision) -or
                     ($_.recordType -ceq 'main-qualification' -and $_.revision -ceq $plan.candidateRevision))
                })
                if ($priorMatches.Count -gt 0) {
                    return [ordered]@{
                        nonPublishing = $true
                        kind = 'workflow_run-already-observed'
                        authority = 'trusted-main-push'
                        queueState = 'already-observed'
                        candidateRevision = [string]$plan.candidateRevision
                        reason = "Main validation workflow_run $ValidationRunId/$ValidationRunAttempt skipped re-collection for already-observed candidate $($plan.candidateRevision); no new production publication was authorized."
                    }
                }
            }
        }
        return $null
    } finally {
        if (Test-Path -LiteralPath $workDir) { Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue }
        if ($ownedHistoryDir -and (Test-Path -LiteralPath $ownedHistoryDir)) {
            Remove-Item -LiteralPath $ownedHistoryDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Select-PendingQualifiedMainCandidate {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}\z')][string]$MainRevision,
        $LastRelease = $null
    )
    $mainline = Get-MainlineRevisionOrder -Root $Root -MainRevision $MainRevision
    $lastIndex = -1
    if ($null -ne $LastRelease) {
        $lastSource = [string]$LastRelease.sourceSha
        if ($lastSource -cnotmatch '^[0-9a-f]{40}\z') {
            throw 'Last publication has invalid source provenance.'
        }
        if (!$mainline.order.ContainsKey($lastSource)) {
            throw "Last published app release $($LastRelease.tag) ($lastSource) is not on the first-parent mainline of trusted main ($MainRevision). Owner must reconcile release history."
        }
        $lastIndex = $mainline.order[$lastSource]
    }

    $eligible = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification' -and
        $_.authority -ceq 'trusted-main-push' -and
        $_.authoritative -is [bool] -and $_.authoritative -and
        $_.productionQualified -is [bool] -and $_.productionQualified -and
        $_.verdict -ceq 'qualified' -and
        $_.revision -cmatch '^[0-9a-f]{40}\z' -and
        $mainline.order.ContainsKey($_.revision) -and
        $mainline.order[$_.revision] -gt $lastIndex -and
        $_.Contains('higherTierValidation') -and $_.higherTierValidation -is [Collections.IDictionary] -and
        $_.higherTierValidation.runId -cmatch '^[1-9][0-9]*\z' -and
        $_.higherTierValidation.runAttempt -cmatch '^[1-9][0-9]*\z'
    } | Sort-Object `
        @{ Expression = { $mainline.order[$_.revision] }; Descending = $true },
        @{ Expression = { [DateTimeOffset]$_.issuedAt }; Descending = $true },
        @{ Expression = { [long]$_.higherTierValidation.runId }; Descending = $true },
        @{ Expression = { [int]$_.higherTierValidation.runAttempt }; Descending = $true })

    if ($eligible.Count -eq 0) { return $null }
    $candidates = @($eligible | ForEach-Object {
        [ordered]@{
            candidate = [string]$_.revision
            validationRunId = [long]$_.higherTierValidation.runId
            validationRunAttempt = [int]$_.higherTierValidation.runAttempt
            qualification = $_
            mainlineIndex = $mainline.order[$_.revision]
            lastIndex = $lastIndex
        }
    })
    $selected = $candidates[0]
    return [ordered]@{
        candidate = $selected.candidate
        validationRunId = $selected.validationRunId
        validationRunAttempt = $selected.validationRunAttempt
        qualification = $selected.qualification
        mainlineIndex = $selected.mainlineIndex
        lastIndex = $selected.lastIndex
        selected = $selected
        candidates = $candidates
    }
}

function Assert-ManualReleaseDispatchRun {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Manual CI release dispatch requires repository $ReleaseRepository, not $Repository."
    }
    $read = {
        param([string]$Endpoint, [bool]$Paginate = $false)
        if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
        if ($Paginate) { return Invoke-ReleaseApi $Endpoint @('--paginate', '--slurp') }
        return Invoke-ReleaseApi $Endpoint
    }
    $run = & $read "repos/$Repository/actions/runs/$ReleaseRunId" $false
    if (!$run -or [long]$run.id -ne $ReleaseRunId -or
        $run.event -cne 'workflow_dispatch' -or
        $run.path -cne '.github/workflows/release.yml' -or
        !(Test-ReleaseProperty $run 'head_branch') -or $run.head_branch -cne 'main' -or
        !(Test-ReleaseProperty $run 'head_repository') -or $run.head_repository.full_name -cne $Repository -or
        ((Test-ReleaseProperty $run 'repository') -and $run.repository.full_name -cne $Repository) -or
        ((Test-ReleaseProperty $run 'run_attempt') -and [int]$run.run_attempt -lt $ReleaseRunAttempt)) {
        throw 'Manual CI release dispatch is not an authenticated main workflow_dispatch Product release run.'
    }
    return $run
}

function Assert-ReleaseManualCiQualification {
    param(
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$CiRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt = 1,
        [AllowEmptyString()][string]$Candidate = '',
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleaseRunId,
        [ValidateRange(1, [int]::MaxValue)][int]$ReleaseRunAttempt = 1,
        [string]$Repository = $ReleaseRepository,
        [scriptblock]$ReadApi
    )
    if ($Repository -cne $ReleaseRepository) {
        throw "Manual CI release dispatch requires repository $ReleaseRepository, not $Repository."
    }
    if ($ReleaseRunId -eq $CiRunId) {
        throw 'Manual CI release dispatch ci_run_id cannot equal the executing release run ID.'
    }
    $trimmedCandidate = if ($null -ne $Candidate) { $Candidate.Trim() } else { '' }
    if ($trimmedCandidate -and $trimmedCandidate -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Manual CI release dispatch candidate must be an exact 40-character lowercase commit SHA or blank.'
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
        throw "Manual CI release dispatch requires a completed passing main-push ci.yml run $CiRunId attempt $CiRunAttempt from $Repository; PR, fork, manual, incomplete, or failed CI runs cannot authorize publication."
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
        throw "Manual CI release dispatch requires live CI run $CiRunId to remain completed and successful on main at $resolvedCandidate."
    }
    $ciArgs = @{
        Candidate = $resolvedCandidate
        CiRunId = $CiRunId
        RunAttempt = $CiRunAttempt
        RequireCurrentLayout = $true
    }
    if ($ReadApi) { $ciArgs.ReadApi = $ReadApi }
    Assert-TrustedCi @ciArgs

    return [ordered]@{
        source = 'manual-ci-dispatch'
        authority = 'owner-manual-ci-dispatch'
        workflowPath = '.github/workflows/release.yml'
        releaseRunId = $ReleaseRunId
        releaseRunAttempt = $ReleaseRunAttempt
        ciWorkflowPath = '.github/workflows/ci.yml'
        candidate = $resolvedCandidate
        ciRunId = $CiRunId
        ciRunAttempt = $CiRunAttempt
        mainValidationRun = $false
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
            $run.event -cnotin @('workflow_run', 'workflow_dispatch') -or
            !$run.Contains('head_branch') -or $run.head_branch -cne 'main' -or
            !$run.Contains('head_repository') -or $run.head_repository.full_name -cne $Repository -or
            ($run.Contains('repository') -and $run.repository.full_name -cne $Repository)) {
            throw "Product Release requires an authoritative Main validation workflow_run or queued main-push drain on main ($label failed identity/policy verification); lower-tier CI alone, PR, fork, nightly or diagnostic manual runs cannot authorize publication."
        }
    }
    if ($mvLatest.run_attempt -lt $ValidationRunAttempt -or $mvLatest.event -cne $mvExact.event) {
        throw 'Main validation latest attempt metadata is inconsistent with the triggering attempt.'
    }
    foreach ($check in @(@('latest', $mvLatest), @('exact attempt', $mvExact))) {
        $label = $check[0]; $run = $check[1]
        if ($run.status -cne 'completed' -or $run.conclusion -cne 'success') {
            throw (New-ReleaseLiveSourceNonPassingException "Product Release requires a completed, successful authoritative Main validation workflow_run or queued main-push drain on main ($label status=$($run.status), conclusion=$($run.conclusion)).")
        }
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
            throw "No durable authenticated Main validation qualification record exists on ci-health-data for run $ValidationRunId attempt $ValidationRunAttempt; workflow-green status or diagnostic runs cannot authorize Product Release."
        }
        if ($matches.Count -gt 1) {
            throw "Multiple durable qualification records exist for Main validation run $ValidationRunId attempt $ValidationRunAttempt; ambiguous qualification cannot authorize Product Release."
        }
        $durable = $matches[0]
        if ($durable.higherTierValidation.event -cne $mvExact.event) {
            throw "Durable Main validation qualification event ($($durable.higherTierValidation.event)) disagrees with live Main validation run event ($($mvExact.event))."
        }
        if ($mvExact.event -ceq 'workflow_dispatch') {
            if (!$durable.Contains('queue') -or $null -eq $durable.queue -or
                $durable.queue.entryKind -cne 'main-push' -or
                $durable.queue.enqueueTriggerEvent -cnotin @('workflow_run', 'schedule')) {
                throw 'A workflow_dispatch Main validation run cannot authorize Product Release without a verified durable trusted-main-push queue claim and authenticated main-push enqueue (workflow_run or schedule reconciliation).'
            }
        }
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
        $resolvedGitDir = Resolve-ReleaseGitDirectory -GitDirectory $GitDirectory -SourceDirectory $SourceDirectory
        if ($resolvedGitDir) {
            $proofArgs.GitDirectory = $resolvedGitDir
        } elseif ($SourceDirectory) {
            $proofArgs.SourceDirectory = $SourceDirectory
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
