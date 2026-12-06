if (!(Get-Command Get-LaneHealthRecordTypes -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\..\eng\LaneHealth.ps1"
}
if (!(Get-Command New-RichCohortSampleFixture -ErrorAction SilentlyContinue)) {
    . "$PSScriptRoot\UiScaleUnionFixture.ps1"
}

$script:ReleaseQualTemplateCache = @{}
$script:FixtureGitExe = (Get-Command git -CommandType Application | Select-Object -First 1).Source

function Format-FixtureFastImportData([string]$Text) {
    $byteCount = [Text.Encoding]::UTF8.GetByteCount($Text)
    return "data $byteCount`n$Text`n"
}

function Invoke-FixtureFastImport([string]$GitDirectory, [string]$Stream) {
    $start = [Diagnostics.ProcessStartInfo]::new($script:FixtureGitExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add("--git-dir=$GitDirectory")
    $start.ArgumentList.Add('fast-import')
    $start.ArgumentList.Add('--quiet')
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $bytes = [Text.Encoding]::UTF8.GetBytes($Stream)
        $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        $process.StandardInput.Close()
        $process.WaitForExit()
        $outText = $stdout.GetAwaiter().GetResult()
        $errText = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw "Fixture git fast-import failed (exit $($process.ExitCode)): $errText"
        }
        if ($outText) { return $outText }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Copy-FixtureValue($Value) {
    if ($Value -is [Collections.IDictionary]) {
        $copy = @{}
        foreach ($key in $Value.Keys) { $copy[$key] = Copy-FixtureValue $Value[$key] }
        return $copy
    }
    if ($Value -is [Collections.IList]) {
        $arr = New-Object object[] $Value.Count
        for ($i = 0; $i -lt $Value.Count; $i++) { $arr[$i] = Copy-FixtureValue $Value[$i] }
        return ,$arr
    }
    return $Value
}

function Write-FixtureRecordsCommitToBareRemote {
    param(
        [Parameter(Mandatory)][string]$BareRemote,
        [Parameter(Mandatory)][object[]]$Records,
        [Parameter(Mandatory)][hashtable]$RecordTypes,
        [string]$ParentCommit = '',
        [string]$Branch = 'ci-health-data',
        [string]$Message = 'Record fixture health history'
    )
    $sb = [Text.StringBuilder]::new()
    $null = $sb.Append("commit refs/heads/$Branch`n")
    $null = $sb.Append("mark :1`n")
    $null = $sb.Append("author CI observation <ci-observation@users.noreply.github.com> 1796119200 +0000`n")
    $null = $sb.Append("committer CI observation <ci-observation@users.noreply.github.com> 1796119200 +0000`n")
    $null = $sb.Append((Format-FixtureFastImportData $Message))
    if ($ParentCommit) { $null = $sb.Append("from $ParentCommit`n") }
    foreach ($record in $Records) {
        $path = Get-HealthRecordPath $record $RecordTypes
        $json = ($record | ConvertTo-Json -Depth 30 -Compress) + [Environment]::NewLine
        $null = $sb.Append("M 100644 inline $path`n")
        $null = $sb.Append((Format-FixtureFastImportData $json))
    }
    $null = $sb.Append("get-mark :1`ndone`n")
    $tip = (Invoke-FixtureFastImport $BareRemote $sb.ToString()).Trim()
    if ($tip -cnotmatch '^[0-9a-f]{40}\z') {
        throw "Failed to resolve fixture commit tip on $Branch."
    }
    return $tip
}

function Set-FixtureTamperedCohortInBareRemote {
    param(
        [Parameter(Mandatory)][string]$BareRemote,
        [Parameter(Mandatory)][string]$CohortRelativePath,
        [Parameter(Mandatory)][scriptblock]$Mutate
    )
    $tip = (& git "--git-dir=$BareRemote" rev-parse refs/heads/ci-health-data).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Failed to read ci-health-data tip for tamper fixture.' }
    $cohort = ((& git "--git-dir=$BareRemote" show "${tip}:$CohortRelativePath") -join "`n") | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    & $Mutate $cohort
    $json = ($cohort | ConvertTo-Json -Depth 40) + [Environment]::NewLine
    $sb = [Text.StringBuilder]::new()
    $null = $sb.Append("commit refs/heads/ci-health-data`n")
    $null = $sb.Append("author Fixture <fixture@example.invalid> 1796119260 +0000`n")
    $null = $sb.Append("committer Fixture <fixture@example.invalid> 1796119260 +0000`n")
    $null = $sb.Append((Format-FixtureFastImportData 'Tamper cohort'))
    $null = $sb.Append("from $tip`n")
    $null = $sb.Append("M 100644 inline $CohortRelativePath`n")
    $null = $sb.Append((Format-FixtureFastImportData $json))
    $null = $sb.Append("done`n")
    Invoke-FixtureFastImport $BareRemote $sb.ToString()
}

function Get-ReleaseQualRichTemplate([string]$WorkRoot, [string]$PolicyVersion = 'ci-timing-v5') {
    if (!$script:ReleaseQualTemplateCache.ContainsKey($PolicyVersion)) {
        $plan = Get-UiScalePlan
        $startedAt = '2026-12-01T10:00:00.0000000Z'
        $completedAt = '2026-12-01T10:00:01.0000000Z'
        $handoffSha = 'F' * 64
        $head = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
        $workspaceId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
        $snapshotFile = "$workspaceId-$head.oesnapshot"
        $cfg = @{
            workload = 'OrgExplorer.Desktop.Smoke'; testTree = 'c' * 40; fixtureTree = 'd' * 40
            sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
            processors = 4; image = 'win25'; imageVersion = '20261116'; powershell = '7.6'
            setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
            display = @{
                schemaVersion = 1; command = '--verify-high-resolution'
                state = @{
                    Device = '\\.\DISPLAY1'
                    Mode = @{ Width = 1920; Height = 1080; BitsPerPixel = 32; Frequency = 60 }
                    MonitorWidth = 1920; MonitorHeight = 1080; WorkWidth = 1920; WorkHeight = 1040
                    Dpi = 96; MaximumTrackWidth = 1936; MaximumTrackHeight = 1096
                }
            }
            native = @{ version = 'synthetic-native'; sourceId = 'synthetic-source'; loadedSha256 = 'D' * 64 }
        }
        $steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'ui-scale' |
            ForEach-Object { @{ name = $_; exitCode = 0; seconds = 0 } })
        $ackSamples = @(1..21 | ForEach-Object {
            @{
                scope = if ($_ -eq 1) { 'Person' } else { 'Team' }; ownerEmail = 'owner@example.com'
                noteId = [guid]::NewGuid().ToString(); requestSha256 = 'A' * 64
                acceptedWritingFingerprint = 'note-writing-v1:' + ('B' * 64)
                acknowledgmentObservedAt = 123; independentlyVerifiedOwnerAndRequest = $true
            }
        })
        $script:ReleaseQualTemplateCache[$PolicyVersion] = @{
            plan = $plan; startedAt = $startedAt; completedAt = $completedAt; handoffSha = $handoffSha
            head = $head; workspaceId = $workspaceId; snapshotFile = $snapshotFile
            cfg = $cfg; steps = $steps; ackSamples = $ackSamples
            prefixPhases = Read-RichCohortPhases @($plan.phases.prefix | ForEach-Object { "SCALE END $_; outcome=Passed; ms=0" })
            tailPhases = Read-RichCohortPhases @($plan.phases.tail | ForEach-Object { "SCALE END $_; outcome=Passed; ms=0" })
        }
    }
    return $script:ReleaseQualTemplateCache[$PolicyVersion]
}

function Write-TwoTierSourcePolicies([string]$SourceDirectory) {
    $eng = Join-Path $SourceDirectory 'eng'
    New-Item -ItemType Directory -Path $eng -Force | Out-Null
    '{"version":"ci-two-tier-v2"}' | Set-Content (Join-Path $eng 'ci-acceptance-policy.json') -Encoding utf8NoBOM
    '{"version":"ci-timing-v5"}' | Set-Content (Join-Path $eng 'timing-policy.json') -Encoding utf8NoBOM
    '{"version":"core-goal-safety-v2"}' | Set-Content (Join-Path $eng 'core-timing-policy.json') -Encoding utf8NoBOM
    '{"version":"desktop-reading-safety-v2"}' | Set-Content (Join-Path $eng 'desktop-timing-policy.json') -Encoding utf8NoBOM
    '{"version":"high-resolution-headroom-v2"}' | Set-Content (Join-Path $eng 'high-resolution-timing-policy.json') -Encoding utf8NoBOM
}

function Add-ReleaseQualificationToHistory {
    param(
        [Parameter(Mandatory)][string]$WorkRoot,
        [Parameter(Mandatory)][string]$HistoryRemote,
        [Parameter(Mandatory)][string]$Revision,
        [string]$BootstrapRevision,
        [string]$MainRevision,
        [string]$ControllerHeadSha,
        [long]$CiRunId = 420,
        [int]$CiConsumingAttempt = 2,
        [int[]]$WorkerProducerAttempts = @(1, 2, 1, 1, 1, 1),
        [long]$ValidationRunId = 900,
        [int]$ValidationRunAttempt = 1,
        [switch]$Extended,
        [switch]$Inconclusive,
        [switch]$OmitQualification,
        [switch]$QueuedMainDispatch,
        [int]$ClaimSeq = 1,
        [ValidateSet('workflow_run', 'schedule')][string]$EnqueueTriggerEvent = 'workflow_run',
        [long]$EnqueueRunId = 880,
        [int]$EnqueueRunAttempt = 1
    )
    if (!$BootstrapRevision) { $BootstrapRevision = $Revision }
    if (!$MainRevision) { $MainRevision = $Revision }
    if (!$ControllerHeadSha) { $ControllerHeadSha = $MainRevision }

    $script:RichTypingVersions[$Revision] = 'rich-note-original-v1'
    $allTypes = Get-LaneHealthRecordTypes
    $existingTip = $null
    $existingRecords = @()
    $looseRefPath = Join-Path $HistoryRemote 'refs\heads\ci-health-data'
    if (Test-Path -LiteralPath $looseRefPath -PathType Leaf) {
        $resolvedTip = [IO.File]::ReadAllText($looseRefPath).Trim()
    } elseif (Test-Path -LiteralPath (Join-Path $HistoryRemote 'packed-refs') -PathType Leaf) {
        $resolvedTip = (& git "--git-dir=$HistoryRemote" rev-parse --verify refs/heads/ci-health-data 2>$null)
        if ($LASTEXITCODE -ne 0) { $resolvedTip = $null }
    } else {
        $resolvedTip = $null
    }
    if (![string]::IsNullOrWhiteSpace($resolvedTip)) {
        $existingTip = $resolvedTip.Trim()
        $existingPaths = @()
        foreach ($entry in @((Invoke-HealthGit $HistoryRemote @('ls-tree', '-r', $existingTip)) -split "`n")) {
            if ($entry -cmatch '^100644 blob [0-9a-f]{40}\t(?<path>.*)$') { $existingPaths += $Matches.path }
        }
        if ($existingPaths.Count -gt 0) {
            $existingRecords = @(Read-HealthHistoryJson $HistoryRemote $existingTip $existingPaths)
        }
    }
    $history = @{ directory = $HistoryRemote; tip = $existingTip; records = $existingRecords; remote = $HistoryRemote
        localFixture = $true; recordTypes = $allTypes; observationWriterAuthorized = $false }

    $workerDefs = @(
        @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models'; selection = 'Category!=HigherTierGraph' },
        @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence'; selection = 'Category!=Performance' },
        @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)'; selection = 'desktop-people' },
        @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)'; selection = 'desktop-workspace' },
        @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)'; selection = 'high-resolution-reading' },
        @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)'; selection = 'high-resolution-context' }
    )
    $ciJobs = @()
    $workerRows = @()
    $baseCiJobId = [int]($CiRunId * 100)
    $baseCiArtId = [int]($CiRunId * 1000)
    for ($i = 0; $i -lt $workerDefs.Count; $i++) {
        $def = $workerDefs[$i]
        $prod = [string]$WorkerProducerAttempts[$i]
        $exec = if ($prod -ceq [string]$CiConsumingAttempt) { 'new' } else { 'reused' }
        $jobId = $baseCiJobId + $i + 1
        $artId = [string]($baseCiArtId + $i + 1)
        $ciJobs += @{ id = $jobId; name = $def.job; status = 'completed'; conclusion = 'success' }
        $workerRows += [ordered]@{
            worker = $def.worker; lane = $def.lane; partition = $def.partition
            selection = $def.selection; producerAttempt = $prod; execution = $exec
            effectiveJobId = $jobId; artifactId = $artId; artifactName = "$($def.worker)-attempt-$prod"
            originAuthenticated = $true; accepted = $true; cohortSampleEligible = $false
        }
    }
    $ciGateJobId = $baseCiJobId + 99
    $ciJobs += @{ id = $ciGateJobId; name = 'CI'; status = 'completed'; conclusion = 'success' }

    $sourcePolicies = [ordered]@{
        acceptance = 'ci-two-tier-v2'; timing = 'ci-timing-v5'
        core = 'core-goal-safety-v2'; desktop = 'desktop-reading-safety-v2'
        highResolution = 'high-resolution-headroom-v2'; noteTyping = 'rich-note-original-v1'
    }
    $lowerTierCi = [ordered]@{
        workflowPath = '.github/workflows/ci.yml'
        repository = 'geevensingh/org-explorer'
        revision = $Revision
        runHeadRevision = $Revision
        runId = [string]$CiRunId
        consumingAttempt = [string]$CiConsumingAttempt
        contractVersion = 'ci-two-tier-v2'
        tier = 'lower-tier-ci'
        accepted = $true
        hasReusedWorkers = (@($workerRows | Where-Object { $_.execution -ceq 'reused' }).Count -gt 0)
        selectionArtifactId = [string]($baseCiArtId + 99)
        selectionArtifactName = "ci-selection-attempt-$CiConsumingAttempt"
        selectionArtifactDigest = 'sha256:' + ('1' * 64)
        selectionJsonSha256 = 'a' * 64
        ciGateJobId = $ciGateJobId
        sourcePolicies = $sourcePolicies
        workers = $workerRows
    }

    $graphJobId = [int]($ValidationRunId * 1000) + 1
    $graphRunnerId = [int]($ValidationRunId * 1000) + 501
    $graphArtId = [string]([int]($ValidationRunId * 1000) + 901)
    $graphInv = [guid]::NewGuid().ToString('N')
    $movedTest = 'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
    $higherTierGraph = [ordered]@{
        suite = 'higher-tier-graph'; tier = 'higher-tier-validation'
        contractVersion = 'ci-two-tier-v2'; selectionId = 'higher-tier-graph-v1'
        filter = 'Category=HigherTierGraph'; excludedFromLowerTierFilter = 'Category!=HigherTierGraph'
        requiredTests = @($movedTest)
        revision = $Revision; runId = [string]$ValidationRunId; runAttempt = [string]$ValidationRunAttempt
        jobId = $graphJobId; runnerId = $graphRunnerId
        invocationId = $graphInv; runDirectory = "run-$graphInv"
        outcome = 'success'; testsPassed = 1; testsTotal = 1
        executionSeconds = 42.5; ceilingSeconds = 660
        artifactId = $graphArtId
        artifactName = "higher-tier-graph-$Revision-$ValidationRunId-$ValidationRunAttempt"
        artifactDigest = 'sha256:' + ('2' * 64)
        resultJsonSha256 = 'b' * 64; trxSha256 = 'c' * 64
        countedAsCohortSample = $false
    }

    $hasBootstrap = @($history.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-bootstrap' -and $_.policyVersion -ceq 'ci-timing-v5'
    }).Count -gt 0
    $planBatch = @()
    if (!$hasBootstrap) {
        $planBatch += @{
            schemaVersion = 1; recordType = 'timing-bootstrap'; repository = 'geevensingh/org-explorer'
            authority = 'trusted-main-push'; revision = $BootstrapRevision; policyVersion = 'ci-timing-v5'
            mainRevision = $MainRevision; observedAt = '2026-12-01T09:59:00Z'
        }
    }
    $planRec = [ordered]@{
        schemaVersion = 2; recordType = 'timing-plan'; repository = 'geevensingh/org-explorer'
        revision = $Revision; ciRevision = $Revision; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
        cohortId = "$Revision-$ValidationRunId-$ValidationRunAttempt"
        cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
        samples = @(1, 2, 3); mode = 'automatic-baseline'; promotion = 'disabled'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        collect = $true; reason = 'New qualifying observation'
        bootstrapRevision = $BootstrapRevision; mainRevision = $MainRevision; historySnapshot = $history.tip
        observedAt = '2026-12-01T09:59:30Z'
    }
    $planBatch += $planRec
    $priorHistoryTip = $history.tip

    $sampleCount = if ($Extended) { 5 } else { 3 }
    $cohortId = "$Revision-$ValidationRunId-$ValidationRunAttempt"
    $samples = @()
    $baseSampleJobId = [int]($ValidationRunId * 1000) + 10
    $url = "https://github.com/geevensingh/org-explorer/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt"
    $phasesMs = @{}
    foreach ($p in $NonUiCohortPhases) { $phasesMs[$p] = @{ value = 10.0; outcome = 'Passed' } }
    $cfg = @{
        workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
        processors = 4; image = 'win25'; imageVersion = '20261116'; powershell = '7.6'
        setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    $nonUiSeries = Get-HealthSeriesKey @{ policyVersion = 'non-ui-original-v1'; selector = $PerformanceFilter; configuration = $cfg }

    $richTmpl = Get-ReleaseQualRichTemplate $WorkRoot 'ci-timing-v5'
    $tmplPrefixPhases = $richTmpl.prefixPhases
    $tmplTailPhases = $richTmpl.tailPhases
    $valRunStr = [string]$ValidationRunId
    $valAttStr = [string]$ValidationRunAttempt
    $bindingBase = @{
        revision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
        sourceTree = ('b' * 40); testTree = ('c' * 40); engTree = ('d' * 40); workflowBlob = ('e' * 40)
        productFiles = @{ 'OrgExplorer.Desktop.exe' = ('A' * 64); 'OrgExplorer.Desktop.dll' = ('B' * 64) }
        harnessFiles = @{ 'OrgExplorer.Desktop.Smoke.dll' = ('C' * 64) }
        nativeVersion = 'synthetic-native'; nativeSourceId = 'synthetic-source'; loadedNativeSha256 = ('D' * 64)
    }
    $commonRich = @{
        revision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
        productExeSha256 = ('A' * 64); productAssemblySha256 = ('B' * 64)
    }
    $envInfo = @{ processors = 4; os = 'Windows'; runtime = '.NET 10'; powershell = '7.6'; image = 'win25'; imageVersion = '20261116' }

    function New-InMemoryNote([string]$Phase, [bool]$ExtendedNote) {
        $note = Copy-FixtureValue $commonRich
        $note.phase = $Phase; $note.richScale = $true; $note.heldExport = ($Phase -ceq 'background-export')
        $note.addTeamNote = @{ samplesMs = @(1) * 20; p95Ms = 1 }
        $note.personNavigation = @{ samplesMs = @(1) * 42; p95Ms = 1 }
        $samplesMs = if ($ExtendedNote) { @(400.0) * 19 + @(1050.0, 1200.0) } else { @(1) * 21 }
        $note.localDurability = @{
            samplesMs = $samplesMs; p95Ms = $(if ($ExtendedNote) { 1050.0 } else { 1 })
            goalMs = 1000; goalMet = !$ExtendedNote; budgetMs = 1500; budgetEnforced = $true
            temporaryCeiling = $false; timingUse = 'acceptance'
            independentFullReopenVerificationMs = @(1) * 21
            independentVerificationScope = 'fresh-final-prefix-owner-and-exact-writing'
            committedDuringTyping = @($true) * 21
            continuedEditsPerNote = 6; nominalEditSpacingMs = 250
            policyVersion = 'ci-timing-v5'; receiptContract = 'native-request-scoped-note-v1'
            acknowledgment = @{ samples = $richTmpl.ackSamples }
        }
        return $note
    }
    function New-InMemoryProfile([string]$Phase) {
        $prof = Copy-FixtureValue $commonRich
        $prof.phase = $Phase; $prof.samplesMs = @(1) * 21; $prof.p95Ms = 1
        $prof.budgetMs = 1500; $prof.goalMs = 1000; $prof.goalMet = $true; $prof.budgetEnforced = $true
        $prof.timingUse = 'acceptance'; $prof.policyVersion = 'ci-timing-v5'
        $prof.independentFullReopenVerificationMs = @(1) * 21
        return $prof
    }
    $baseNoteNormal = New-InMemoryNote 'normal-executable' ([bool]$Extended)
    $baseNoteBg = New-InMemoryNote 'background-export' $false
    $basePrefixProf = New-InMemoryProfile 'background-export'
    $baseTailProf = New-InMemoryProfile 'normal-executable'
    $baseLifecycle = Copy-FixtureValue $commonRich
    $baseLifecycle.outcome = 'Passed'; $baseLifecycle.error = $null; $baseLifecycle.profileAdmittedAt = 1
    $baseLifecycle.profileBrowsedAt = 2; $baseLifecycle.admittedAt = 3; $baseLifecycle.localWritingVerifiedAt = 4
    $baseLifecycle.releasedAt = 5; $baseLifecycle.exportedRevision = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'; $baseLifecycle.latestRevision = $richTmpl.head

    for ($n = 1; $n -le $sampleCount; $n++) {
        $nonUiInv = [guid]::NewGuid().ToString('N')
        $prefixInv = [guid]::NewGuid().ToString('N')
        $tailInv = [guid]::NewGuid().ToString('N')
        $unionInv = [guid]::NewGuid().ToString('N')
        $prefixCfg = Copy-FixtureValue $richTmpl.cfg
        if ($Inconclusive) { $prefixCfg.Remove('display') }
        $prefixReport = @{
            suite = 'ui-scale'; worker = 'prefix'; selector = '--ui-scale-prefix'
            outcome = 'success'; observedOutcome = 'success'; phase = 'finished'; failure = $null
            revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
            cohortId = $cohortId; sample = $n
            trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
            environment = $envInfo; configuration = $prefixCfg
            ceilingSeconds = 900; observationSeconds = 900; executionSeconds = 1
            startedAt = $richTmpl.startedAt; completedAt = $richTmpl.completedAt
            runDirectory = "run-$prefixInv"; requiredScenarios = @($richTmpl.plan.workers.prefix)
            completedPhases = @($richTmpl.plan.phases.prefix); handoffSha256 = $richTmpl.handoffSha
            steps = $richTmpl.steps; policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
            verificationOutcome = 'success'; cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
        }
        $tailReport = @{
            suite = 'ui-scale'; worker = 'tail'; selector = '--ui-scale-tail'
            outcome = 'success'; observedOutcome = 'success'; phase = 'finished'; failure = $null
            revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
            cohortId = $cohortId; sample = $n
            trackedChanges = $false; untrackedChanges = $false; diagnosticOnly = $false
            environment = $envInfo; configuration = $richTmpl.cfg
            ceilingSeconds = 660; observationSeconds = 660; executionSeconds = 1
            startedAt = $richTmpl.startedAt; completedAt = $richTmpl.completedAt
            runDirectory = "run-$tailInv"; requiredScenarios = @($richTmpl.plan.workers.tail)
            completedPhases = @($richTmpl.plan.phases.tail); handoffSha256 = $richTmpl.handoffSha
            steps = $richTmpl.steps; policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
            verificationOutcome = 'success'; cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
        }
        $unionReport = @{
            schemaVersion = 1; suite = 'ui-scale'; verificationMode = 'isolated-workers'; outcome = 'success'
            revision = $Revision; expectedRevision = $Revision; runId = $valRunStr; runAttempt = $valAttStr
            cohortId = $cohortId; sample = $n; runDirectory = "run-$unionInv"
            collectionStartedAt = $richTmpl.startedAt; collectionCompletedAt = $richTmpl.completedAt
            policyVersion = 'ci-timing-v5'
        }
        $handoff = @{
            schemaVersion = 1; binding = $bindingBase; sourceRunDirectory = "run-$prefixInv"
            sourceWorkspace = 'C:\synthetic\source'; workspaceId = $richTmpl.workspaceId; head = $richTmpl.head
            snapshotFile = $richTmpl.snapshotFile; snapshotSha256 = ('1' * 64); payloadSha256 = ('E' * 64)
            preferencesSha256 = ('2' * 64); selection = @{ personEmail = 'owner@example.com' }
            publicStateSha256 = ('F' * 64)
        }
        $receipt = @{
            schemaVersion = 1; binding = $bindingBase; sourceRunDirectory = "run-$prefixInv"
            sourceWorkspace = 'C:\synthetic\source'; workspaceId = $richTmpl.workspaceId; head = $richTmpl.head
            snapshotSha256 = ('1' * 64); payloadSha256 = ('E' * 64); preferencesSha256 = ('2' * 64)
            selection = @{ personEmail = 'owner@example.com' }; publicStateSha256 = ('F' * 64)
            outcome = 'Passed'; handoffSha256 = $richTmpl.handoffSha; receiverWorkspace = 'C:\synthetic\receiver'
        }
        $noteNormal = $baseNoteNormal; $noteBg = $baseNoteBg
        $prefixProf = $basePrefixProf; $tailProf = $baseTailProf; $lifecycle = $baseLifecycle
        $prefixPhases = $tmplPrefixPhases
        $tailPhases = $tmplTailPhases
        $runnerRep = @{
            schemaVersion = 1; suite = 'non-ui-performance'; revision = $Revision; expectedRevision = $Revision
            cohortId = $cohortId; sample = $n; invocationId = $nonUiInv; runId = [string]$ValidationRunId; runAttempt = [string]$ValidationRunAttempt
            outcome = 'success'; observedOutcome = 'success'; verificationOutcome = 'success'; diagnosticOnly = $false
            policyVersion = 'ci-timing-v5'; acceptancePolicyVersion = 'ci-timing-v5'
            cleanup = @{ outcome = 'success'; warning = $false; phase = 'build-housekeeping' }
            executionSeconds = 150.0; ceilingSeconds = 660; observationSeconds = 660
        }
        $off = $baseSampleJobId + ($n * 20)
        $s = [ordered]@{
            number = $n; jobId = $off; runnerId = $off + 50000; invocationId = $nonUiInv
            jobOutcome = 'success'; runnerOutcome = 'success'; runnerFailure = $null; validation = 'success'
            configuration = $cfg; seriesKey = $nonUiSeries; runnerReport = $runnerRep
            tests = @{ total = 1; executed = 1; passed = 1; failed = 0; notExecuted = 0; summary = 'Completed'; requiredNames = @($PerformanceTests) }
            measurements = [ordered]@{
                executionSeconds = 150.0; headroomSeconds = 510.0; phasesMs = $phasesMs
                profile = @{ samplesMs = @(400.0) * 21; p95Ms = 400.0; budgetMs = 1000; percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' }
                steps = @(@{ name = 'restore'; seconds = 10.0; exitCode = 0 }, @{ name = 'test'; seconds = 140.0; exitCode = 0 })
                startedAt = '2026-12-01T10:00:00Z'; completedAt = '2026-12-01T10:02:30Z'
            }
            diagnostics = @()
            evidence = @{ state = 'available'; artifactId = $off + 1; digest = 'sha256:' + ('3' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
            rich = [ordered]@{
                validation = 'success'; seriesKey = $null; handoff = $handoff; receipt = $receipt
                prefix = [ordered]@{
                    jobId = $off + 2; jobName = "Rich cohort prefix ($n)"; runnerId = $off + 50002
                    invocationId = $prefixReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $prefixReport; phasesMs = $prefixPhases
                    notes = @{ 'normal-executable' = $noteNormal; 'background-export' = $noteBg }
                    profile = $prefixProf; lifecycle = $lifecycle
                    evidence = @{ state = 'available'; artifactId = $off + 3; digest = 'sha256:' + ('4' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
                tail = [ordered]@{
                    jobId = $off + 4; jobName = "Rich cohort tail ($n)"; runnerId = $off + 50004
                    invocationId = $tailReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $tailReport; phasesMs = $tailPhases; notes = @{}; profile = $tailProf; lifecycle = $null
                    evidence = @{ state = 'available'; artifactId = $off + 5; digest = 'sha256:' + ('5' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
                union = [ordered]@{
                    jobId = $off + 6; jobName = "Rich cohort union ($n)"; runnerId = $off + 50006
                    invocationId = $unionReport.runDirectory.Substring(4); jobOutcome = 'success'; validation = 'success'
                    report = $unionReport; phasesMs = @{}; notes = @{}; profile = $null; lifecycle = $null
                    evidence = @{ state = 'available'; artifactId = $off + 7; digest = 'sha256:' + ('6' * 64); expiresAt = '2099-01-01T00:00:00Z'; url = $url }
                }
            }
        }
        if ($Inconclusive) {
            $s.rich.seriesKey = $null
        } else {
            $s.rich.seriesKey = Get-RichCohortSeriesKey $s 'ci-timing-v5'
        }
        $samples += $s
    }

    function Build-CohortRec([object[]]$SampleSlice) {
        $metrics = Get-NonUiCohortMetrics $SampleSlice
        $rec = [ordered]@{
            schemaVersion = 2; recordType = 'performance-cohort'; repository = 'geevensingh/org-explorer'
            revision = $Revision; cohortId = $cohortId
            cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
            ciRevision = $Revision; ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            controllerRevision = $ControllerHeadSha; observedAt = '2026-12-01T10:20:00Z'
            jobOutcomes = @(); collectionStatus = 'in_progress'; collectionOutcome = 'unavailable'
            authority = 'trusted-main-push'; mode = 'automatic-baseline'; promotion = 'eligible-after-comparison'
            richScaleAcceptance = 'complete'; policyVersion = 'ci-timing-v5'; effectivePolicyVersion = 'ci-timing-v5'
            sourcePolicyVersion = 'ci-timing-v5'; sourcePolicyRevision = $Revision; sourcePolicyCompatible = $true
            mainRevision = $MainRevision; bootstrapRevision = $BootstrapRevision; testPolicy = $null
            samples = @($SampleSlice)
            reliability = [ordered]@{ attempts = $SampleSlice.Count; success = $SampleSlice.Count; failure = 0; incomplete = 0; cancelled = 0; skipped = 0 }
            validation = 'success'; timingHealth = 'unbaselined'; eligibility = 'eligible'
            metrics = $metrics; extraSamples = @(); requestedSamples = $SampleSlice.Count; unexpectedExecutions = $false
            reference = $null; historySnapshot = $priorHistoryTip; historyDiagnostics = @()
        }
        Set-TimingPolicyEvaluation $rec $null $priorHistoryTip -PolicyVersion 'ci-timing-v5'
        $rec.timingHealth = $rec.timingEvaluation.health
        $rec.eligibility = $rec.timingEvaluation.eligibility
        $rec.extraSamples = @($rec.timingEvaluation.additionalSamples)
        $rec.promotion = if ($rec.eligibility -ceq 'eligible') { 'eligible-after-comparison' } else { 'retained' }
        return $rec
    }

    $decisionCohort = Build-CohortRec -SampleSlice @($samples[0..2])
    $decisionRec = @{
        schemaVersion = 1; recordType = 'timing-decision'; repository = 'geevensingh/org-explorer'
        authority = 'trusted-main-push'; policyVersion = 'ci-timing-v5'
        revision = $Revision; cohortRunId = [string]$ValidationRunId; cohortRunAttempt = [string]$ValidationRunAttempt
        cohort = $decisionCohort
    }

    $finalCohort = if ($sampleCount -eq 3) { $decisionCohort } else { Build-CohortRec -SampleSlice $samples }
    $queueEnqueue = $null
    $queueClaim = $null
    $queueRecords = @()
    if ($QueuedMainDispatch) {
        $entryId = "$Revision-$CiRunId-$CiConsumingAttempt"
        $enqueuePath = "validation-queue/enqueues/main-push/$entryId.json"
        $queueEnqueue = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-enqueue'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            entryKind = 'main-push'; entryId = $entryId; revision = $Revision; sourceBranch = 'main'
            triggerEvent = $EnqueueTriggerEvent; triggerRunId = [string]$EnqueueRunId; triggerRunAttempt = [string]$EnqueueRunAttempt
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            controllerRevision = $ControllerHeadSha; mainRevision = $MainRevision
            enqueuedAt = '2026-12-01T09:58:00Z'; capacityLimit = 32; backlogDepthAtEnqueue = 1
        }
        $queueClaim = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-claim'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            claimSeq = $ClaimSeq; entryKind = 'main-push'; entryId = $entryId; enqueuePath = $enqueuePath
            revision = $Revision; sourceBranch = 'main'
            ciRunId = [string]$CiRunId; ciRunAttempt = [string]$CiConsumingAttempt
            validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
            validationEvent = 'workflow_dispatch'; controllerRevision = $ControllerHeadSha
            claimedAt = '2026-12-01T09:59:10Z'; staleAfterAt = '2026-12-01T13:59:10Z'
        }
        $queueRelease = [ordered]@{
            schemaVersion = 1; recordType = 'main-validation-queue-release'; queueVersion = $MainValidationQueueVersion
            repository = 'geevensingh/org-explorer'; authority = 'trusted-main-push'
            claimSeq = $ClaimSeq; entryKind = 'main-push'; entryId = $entryId
            revision = $Revision; validationRunId = [string]$ValidationRunId; validationRunAttempt = [string]$ValidationRunAttempt
            disposition = 'qualified'; reason = 'Queued main-push candidate qualified via queue-drain.'
            releasedByRunId = [string]$ValidationRunId; releasedByRunAttempt = [string]$ValidationRunAttempt
            controllerRevision = $ControllerHeadSha; releasedAt = '2026-12-01T10:25:00Z'
        }
        $queueRecords = @($queueEnqueue, $queueClaim, $queueRelease)
    }
    $commit1Records = @($planBatch) + @($queueRecords) + @($decisionRec, $finalCohort)
    $cohortCommit = Write-FixtureRecordsCommitToBareRemote -BareRemote $HistoryRemote -Records $commit1Records `
        -RecordTypes $allTypes -ParentCommit ([string]$priorHistoryTip) -Message "Record cohort fixture $Revision/$ValidationRunId/$ValidationRunAttempt"
    $history.tip = $cohortCommit
    $history.records = @($history.records) + @($commit1Records)

    $collection = @{
        id = $ValidationRunId; run_attempt = $ValidationRunAttempt; head_sha = $ControllerHeadSha
        head_branch = 'main'; event = $(if ($QueuedMainDispatch) { 'workflow_dispatch' } else { 'workflow_run' })
        path = '.github/workflows/main-validation.yml'; status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $qualNewArgs = @{
        LowerTierCi = $lowerTierCi; HigherTierGraph = $higherTierGraph
        CohortRecord = $finalCohort; CohortDecisionRecord = $decisionRec; CohortCommit = $cohortCommit
        Collection = $collection; ControllerRevision = $ControllerHeadSha; Authority = 'trusted-main-push'
        MainRevision = $MainRevision; BootstrapRevision = $BootstrapRevision; HistorySnapshot = $cohortCommit
    }
    if ($QueuedMainDispatch) {
        $qualNewArgs.QueueClaim = $queueClaim
        $qualNewArgs.QueueEnqueue = $queueEnqueue
    }
    $qualRecord = New-MainQualificationRecord @qualNewArgs
    $qualCommit = $null
    if (!$OmitQualification) {
        $qualCommit = Write-FixtureRecordsCommitToBareRemote -BareRemote $HistoryRemote -Records @($qualRecord) `
            -RecordTypes $allTypes -ParentCommit $cohortCommit -Message "Record qualification fixture $Revision/$ValidationRunId/$ValidationRunAttempt"
        $history.tip = $qualCommit
        $history.records = @($history.records) + @($qualRecord)
    }

    $ciRun = @{
        id = $CiRunId; run_attempt = $CiConsumingAttempt; head_sha = $Revision; event = 'push'; head_branch = 'main'
        path = '.github/workflows/ci.yml'; status = 'completed'; conclusion = 'success'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $mvJobs = @(
        @{ id = [int]($ValidationRunId * 1000) + 901; name = 'plan'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = $graphJobId; runner_id = $graphRunnerId; name = 'Higher-tier graph correctness'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = [int]($ValidationRunId * 1000) + 902; name = 'decision'; status = 'completed'; conclusion = 'success'; steps = @() },
        @{ id = [int]($ValidationRunId * 1000) + 903; name = 'Main validation qualification'; status = 'completed'; conclusion = 'success'; steps = @() }
    )
    foreach ($s in $finalCohort.samples) {
        $mvJobs += @(
            @{ id = $s.jobId; runner_id = $s.runnerId; name = "rich-sample-$($s.number) / Non-UI cohort sample ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.prefix.jobId; runner_id = $s.rich.prefix.runnerId; name = "rich-sample-$($s.number) / Rich cohort prefix ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.tail.jobId; runner_id = $s.rich.tail.runnerId; name = "rich-sample-$($s.number) / Rich cohort tail ($($s.number))"; status = 'completed'; conclusion = 'success' },
            @{ id = $s.rich.union.jobId; runner_id = $s.rich.union.runnerId; name = "rich-sample-$($s.number) / Rich cohort union ($($s.number))"; status = 'completed'; conclusion = 'success' }
        )
    }

    return @{
        revision = $Revision
        ciRunId = $CiRunId
        ciConsumingAttempt = $CiConsumingAttempt
        validationRunId = $ValidationRunId
        validationRunAttempt = $ValidationRunAttempt
        ciLatest = $ciRun.Clone()
        ciExact = $ciRun.Clone()
        ciJobs = $ciJobs
        mvLatest = $collection.Clone()
        mvExact = $collection.Clone()
        mvJobs = $mvJobs
        lowerTierCi = $lowerTierCi
        higherTierGraph = $higherTierGraph
        cohortRecord = $finalCohort
        decisionRecord = $decisionRec
        cohortCommit = $cohortCommit
        qualificationRecord = $qualRecord
        qualificationCommit = $qualCommit
        qualificationPath = Get-MainQualificationPath $qualRecord
        history = $history
    }
}
