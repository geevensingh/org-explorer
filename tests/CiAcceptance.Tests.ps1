param(
    [string]$WorkerPartition,
    [string]$SharedRoot,
    [string]$RevisionsJson
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\eng\CiGate.ps1"

$workers = @(
    @{ worker = 'core'; lane = 'core'; key = ''; job = 'Core and view models' },
    @{ worker = 'filesystem'; lane = 'filesystem'; key = ''; job = 'Real filesystem persistence' },
    @{ worker = 'desktop-people'; lane = 'desktop'; key = 'people'; job = 'Actual Windows desktop smoke (people)' },
    @{ worker = 'desktop-workspace'; lane = 'desktop'; key = 'workspace'; job = 'Actual Windows desktop smoke (workspace)' },
    @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; key = 'reading'; job = 'High-resolution Windows smoke (reading)' },
    @{ worker = 'high-resolution-context'; lane = 'high-resolution'; key = 'context'; job = 'High-resolution Windows smoke (context)' }
)

function Assert([bool]$Condition, [string]$Reason) { if (!$Condition) { throw $Reason } }

if (!$WorkerPartition) {
    $root = Join-Path "$PSScriptRoot\..\.test-workspaces" ("ci-acceptance-" + [guid]::NewGuid().ToString('N'))
    $source = Join-Path $root 'source'
    New-Item $source -ItemType Directory -Force | Out-Null
    try {
        git -C $source init --quiet
        if ($LASTEXITCODE) { throw 'CI source fixture init failed.' }

        $desktopPolicyBytes = [IO.File]::ReadAllText("$PSScriptRoot\..\eng\desktop-timing-policy.json")
        $highResPolicyBytes = [IO.File]::ReadAllText("$PSScriptRoot\..\eng\high-resolution-timing-policy.json")
        $corePolicyBytes = [IO.File]::ReadAllText("$PSScriptRoot\..\eng\core-timing-policy.json")

        $sb = [Text.StringBuilder]::new()
        $addCommit = {
            param([string]$Ref, [int]$Mark, [int]$ParentMark, [int]$Timestamp, [string]$Message)
            $msgBytes = [Text.Encoding]::UTF8.GetByteCount($Message)
            $null = $sb.Append("commit $Ref`nmark :$Mark`ncommitter Fixture <fixture@example.invalid> $Timestamp +0000`ndata $msgBytes`n$Message`n")
            if ($ParentMark -gt 0) { $null = $sb.Append("from :$ParentMark`n") }
        }
        $addFile = {
            param([string]$Path, [string]$Content)
            $bytes = [Text.Encoding]::UTF8.GetByteCount($Content)
            $null = $sb.Append("M 100644 inline $Path`ndata $bytes`n$Content`n")
        }
        & $addCommit 'refs/heads/legacy' 1 0 1700000000 'Historical source without receipt semantics'
        & $addCommit 'refs/heads/original-policy' 2 1 1700000001 'Receipt source with original native deadlines'
        & $addFile 'eng/ci-acceptance-policy.json' '{"version":"ci-retry-v1"}'
        & $addCommit 'refs/heads/current' 3 2 1700000002 'Receipt-qualified source'
        & $addFile 'eng/desktop-timing-policy.json' $desktopPolicyBytes
        & $addFile 'eng/high-resolution-timing-policy.json' $highResPolicyBytes
        & $addCommit 'refs/heads/two-tier' 4 3 1700000003 'Two-tier acceptance source'
        & $addFile 'eng/ci-acceptance-policy.json' '{"version":"ci-two-tier-v2"}'
        & $addFile 'eng/core-timing-policy.json' $corePolicyBytes
        & $addCommit 'refs/heads/unknown' 5 4 1700000004 'Unknown future contract'
        & $addFile 'eng/ci-acceptance-policy.json' '{"version":"unknown"}'
        $null = $sb.Append("done`n")

        $gitExe = (Get-Command git -CommandType Application | Select-Object -First 1).Source
        $fiStart = [Diagnostics.ProcessStartInfo]::new($gitExe)
        $fiStart.UseShellExecute = $false
        $fiStart.CreateNoWindow = $true
        $fiStart.RedirectStandardInput = $true
        $fiStart.RedirectStandardError = $true
        foreach ($arg in @('-C', $source, 'fast-import', '--quiet', '--done')) { $fiStart.ArgumentList.Add($arg) }
        $fiProc = [Diagnostics.Process]::Start($fiStart)
        try {
            $fiErr = $fiProc.StandardError.ReadToEndAsync()
            $fiBytes = ([Text.UTF8Encoding]::new($false)).GetBytes($sb.ToString())
            $fiProc.StandardInput.BaseStream.Write($fiBytes, 0, $fiBytes.Length)
            $fiProc.StandardInput.Close()
            $fiProc.WaitForExit()
            $errText = $fiErr.GetAwaiter().GetResult()
            if ($fiProc.ExitCode -ne 0) { throw "CI source fixture setup failed: $errText" }
        } finally { $fiProc.Dispose() }

        $shas = @(git -C $source rev-parse refs/heads/legacy refs/heads/original-policy refs/heads/current refs/heads/two-tier refs/heads/unknown)
        if ($LASTEXITCODE -or $shas.Count -ne 5) { throw 'CI source fixture revisions could not be resolved.' }
        $revisions = @{
            legacy = $shas[0].Trim()
            originalPolicy = $shas[1].Trim()
            current = $shas[2].Trim()
            twoTier = $shas[3].Trim()
            unknown = $shas[4].Trim()
        }

        # Pre-generate read-only native upload artifacts once per (revision, origin) pair.
        $uploadPlan = @(
            @{ rev = $revisions.current; origins = @(1, 2, 3, 4) },
            @{ rev = $revisions.twoTier; origins = @(1, 2, 3, 4) },
            @{ rev = $revisions.originalPolicy; origins = @(1) },
            @{ rev = $revisions.legacy; origins = @(1) },
            @{ rev = $revisions.unknown; origins = @(1) }
        )
        foreach ($plan in $uploadPlan) {
            foreach ($origin in $plan.origins) {
                foreach ($worker in $workers) {
                    if (!$worker.key) { continue }
                    $name = "$($worker.worker)-attempt-$origin"
                    $directory = Join-Path $root "uploads\$($plan.rev)\$name"
                    New-Item $directory -ItemType Directory -Force | Out-Null
                    $names = switch ($worker.worker) {
                        desktop-people { @('profile-journey', 'draft-navigation', 'person-note-rendering', 'team-context-history', 'search-favorites') }
                        desktop-workspace { @('archival-navigation', 'compatibility-settings', 'update-settings', 'external-refresh') }
                        high-resolution-reading { @('responsive-workspace') }
                        high-resolution-context { @('responsive-draft-navigation', 'responsive-team-history') }
                    }
                    $steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows')
                    if ($worker.key -ceq 'workspace') { $steps += @('profile-note-refresh', 'update-yield', 'release-isolation') }
                    @{
                        schemaVersion = 1; lane = $worker.lane; partition = $worker.key
                        revision = $plan.rev; runId = '123'; runAttempt = [string]$origin; complete = $true
                        ceilingSeconds = if ($worker.key -ceq 'reading') { 2000 } elseif ($worker.key -ceq 'context') { 1800 } else { 900 }
                        executionSeconds = 120
                        steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1 } })
                    } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $directory 'execution.json')
                    @{ schemaVersion = 1; scenarios = @($names | ForEach-Object {
                        @{ name = $_; status = 'Passed'; startedAt = '2026-11-01T17:00:00Z'
                            finishedAt = '2026-11-01T17:00:01Z'; seconds = 1; error = $null }
                    }) } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $directory 'scenarios.json')
                }
            }
        }

        $revisionsPayload = $revisions | ConvertTo-Json -Compress
        $pwshExe = (Get-Process -Id $PID).Path
        $partitions = @('p1,p2', 'p3,p4')
        $launched = [Collections.Generic.List[object]]::new()
        try {
            foreach ($p in $partitions) {
                $start = [Diagnostics.ProcessStartInfo]::new($pwshExe)
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardOutput = $true
                $start.RedirectStandardError = $true
                foreach ($arg in @('-NoProfile', '-NonInteractive', '-File', $PSCommandPath,
                    '-WorkerPartition', $p, '-SharedRoot', $root, '-RevisionsJson', $revisionsPayload)) {
                    $start.ArgumentList.Add($arg)
                }
                $start.Environment['GITHUB_STEP_SUMMARY'] = Join-Path $root "step-summary-$($p.Replace(',', '-')).md"
                $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
                $start.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
                $proc = [Diagnostics.Process]::Start($start)
                $launched.Add(@{
                    partition = $p
                    process = $proc
                    stdout = $proc.StandardOutput.ReadToEndAsync()
                    stderr = $proc.StandardError.ReadToEndAsync()
                })
            }
            foreach ($item in $launched) {
                if (!$item.process.WaitForExit(180000)) {
                    $item.process.Kill($true)
                    $item.process.WaitForExit()
                    throw "CiAcceptance partition $($item.partition) timed out."
                }
                $outText = $item.stdout.GetAwaiter().GetResult()
                $errText = $item.stderr.GetAwaiter().GetResult()
                if ($item.process.ExitCode -ne 0) {
                    throw "CiAcceptance partition $($item.partition) failed (exit $($item.process.ExitCode)):`n$outText`n$errText"
                }
            }
        } finally {
            foreach ($item in $launched) {
                if (!$item.process.HasExited) { $item.process.Kill($true); $item.process.WaitForExit() }
                $item.process.Dispose()
            }
        }

        Write-Host 'PASS: the real CI gate accepts complete initial evidence by exact artifact identity.'
        Write-Host 'PASS: full and partial retries retain exact origins; newer failure and missing new evidence cannot inherit an old pass.'
        Write-Host 'PASS: current outcomes dominate old passes; ambiguous, absent and cross-boundary evidence fails closed.'
        Write-Host 'PASS: real producer outputs feed the gate; missing uploads publish no usable native receipt.'
        Write-Host 'PASS: two-tier selection receipts, real native completeness/deadline validators, PR merge provenance and source-qualified historical refusals remain effective.'
        Write-Host 'PASS: immutable source-policy reads and Git-directory resolution are bounded within each isolated fixture worker.'
    } finally {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
    return
}

$root = $SharedRoot
$source = Join-Path $root 'source'
$revisions = $RevisionsJson | ConvertFrom-Json -AsHashtable
$legacyRevision = $revisions.legacy
$originalPolicyRevision = $revisions.originalPolicy
$revision = $revisions.current
$twoTierRevision = $revisions.twoTier
$unknownRevision = $revisions.unknown
$caseNumber = 0
$uploadOverride = @{}
$script:HealthHistoryReadContext = @{
    useLocalGit = $true
    localPolicyText = @{}
    localCommitMissing = @{}
    localGitDirectories = @{}
    trees = @{}
    blobs = @{}
}
$policyReads = @{}
$nativeGit = (Get-Command git -CommandType Application | Select-Object -First 1).Source
Set-Item Function:git -Value ({
    if ($args -contains 'ls-tree' -or $args -contains 'show' -or $args -contains '--absolute-git-dir') {
        $key = $args -join '|'
        if (!$policyReads.ContainsKey($key)) { $policyReads[$key] = 0 }
        $policyReads[$key]++
    }
    & $nativeGit @args
    $global:LASTEXITCODE = $LASTEXITCODE
}.GetNewClosure())

function Reset-Selection([int[]]$Origins = @(1, 1, 1, 1, 1, 1), [int]$Attempt = 1, [string]$ContractVersion = 'ci-retry-v1') {
    $script:attempt = $Attempt
    $script:dependencies = @{}
    $script:uploadOverride = @{}
    $script:gateRun = @{
        id = 123; run_attempt = $Attempt; head_sha = $revision; path = '.github/workflows/ci.yml'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $script:gateJobs = @()
    $script:artifacts = @{}
    $script:downloads = [Collections.Generic.List[string]]::new()
    $script:lookups = [Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $workers.Count; $i++) {
        $worker = $workers[$i]
        if (!$dependencies.ContainsKey($worker.lane)) {
            $dependencies[$worker.lane] = @{ result = 'success'; outputs = @{} }
        }
        $id = [string](100 + 10 * $Origins[$i] + $i)
        $name = "$($worker.worker)-attempt-$($Origins[$i])"
        $receipt = if ($ContractVersion -ceq 'ci-two-tier-v2') {
            $workerSelection = switch -CaseSensitive ($worker.worker) {
                'core' { 'Category!=HigherTierGraph' }
                'filesystem' { 'Category!=Performance' }
                default { $worker.worker }
            }
            [ordered]@{
                schemaVersion = 2; contractVersion = 'ci-two-tier-v2'; tier = 'lower-tier-ci'
                worker = $worker.worker; selection = $workerSelection
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '123'
                producerAttempt = [string]$Origins[$i]; artifactId = $id; artifactName = $name
            }
        } else {
            @{
                schemaVersion = 1; contractVersion = $ContractVersion; worker = $worker.worker
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '123'
                producerAttempt = [string]$Origins[$i]; artifactId = $id; artifactName = $name
            }
        }
        $prefix = if ($worker.key) { "$($worker.key)_" } else { '' }
        $dependencies[$worker.lane].outputs["${prefix}origin"] = [string]$Origins[$i]
        $dependencies[$worker.lane].outputs["${prefix}receipt"] = $receipt | ConvertTo-Json -Compress
        $script:gateJobs += @{ id = 900 + $i; name = $worker.job; status = 'completed'; conclusion = 'success' }
        $script:artifacts[$id] = @{
            id = [long]$id; name = $name; expired = $false; size_in_bytes = 100
            workflow_run = @{ id = 123; repository_id = 7; head_repository_id = 7; head_sha = $revision }
        }
    }
}
$readApi = {
    param($Endpoint, $Paginate)
    $script:lookups.Add($Endpoint)
    if ($Endpoint -ceq 'repos/geevensingh/org-explorer/actions/runs/123') { return $script:gateRun }
    if ($Endpoint -ceq "repos/geevensingh/org-explorer/actions/runs/123/attempts/$script:attempt/jobs?per_page=100") {
        Assert $Paginate 'Effective jobs must include every API page.'
        return @(@{ jobs = @($script:gateJobs | Select-Object -First 3) },
            @{ jobs = @($script:gateJobs | Select-Object -Skip 3) })
    }
    if ($Endpoint -cmatch '^repos/geevensingh/org-explorer/actions/artifacts/([1-9][0-9]*)$') {
        if (!$script:artifacts.ContainsKey($Matches[1])) { throw 'GitHub artifact lookup returned 404.' }
        return $script:artifacts[$Matches[1]]
    }
    throw "Unexpected GitHub lookup: $Endpoint"
}
$downloadArtifact = {
    param($Repository, $ArtifactId, $Directory)
    Assert ($Repository -ceq 'geevensingh/org-explorer') 'Download crossed repository boundary.'
    $script:downloads.Add([string]$ArtifactId)
    $name = $script:artifacts[[string]$ArtifactId].name
    $srcDir = if ($script:uploadOverride.ContainsKey($name)) {
        $script:uploadOverride[$name]
    } else {
        Join-Path $root "uploads\$revision\$name"
    }
    Copy-Item -Path (Join-Path $srcDir '*') -Destination $Directory
}
function Invoke-Selection([string]$RunHeadRevision = $revision) {
    $script:caseNumber++
    $script:outputDirectory = Join-Path $root "selection-$($WorkerPartition.Replace(',', '-'))-$caseNumber"
    Invoke-CiGate -Dependencies $dependencies -Repository geevensingh/org-explorer -Revision $revision `
        -RunId '123' -RunAttempt ([string]$script:attempt) -RunHeadRevision $RunHeadRevision -SourceDirectory $source -OutputDirectory $outputDirectory `
        -ReadApi $readApi -DownloadArtifact $downloadArtifact
    return Get-Content (Join-Path $outputDirectory 'selection.json') -Raw | ConvertFrom-Json -AsHashtable
}
function Assert-Refused([string]$Reason, [string]$Worker) {
    $failure = $null
    try { $null = Invoke-Selection } catch { $failure = "$_" }
    Assert ($failure -and $failure -match $Reason) "CI did not refuse with the expected diagnostic '$Reason': $failure"
    $selection = Get-Content (Join-Path $outputDirectory 'selection.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert (!$selection.accepted -and $selection.workers.Count -eq 6) 'Refusal did not retain all six worker decisions.'
    if ($Worker) {
        $row = @($selection.workers | Where-Object worker -CEQ $Worker)[0]
        Assert (!$row.accepted -and $row.reason -match 'Rerun this worker and dependent CI, or rerun all jobs') 'Refusal lacks worker-specific recovery.'
    }
    return $selection
}

foreach ($_partition in ($WorkerPartition -split ',')) {
$revision = $revisions.current
switch -CaseSensitive ($_partition) {
    'p1' {
        Reset-Selection
        $selection = Invoke-Selection
        Assert ($selection.accepted -and $selection.workers.Count -eq 6) 'Initial CI did not accept all six required workers.'
        Assert (($downloads -join ',') -ceq '112,113,114,115') 'Initial selection did not download the four exact artifact IDs.'
        Assert (@($selection.workers | Where-Object execution -CNE 'new').Count -eq 0) 'Initial workers were not reported as new.'
        Assert ($selection.consumingAttempt -ceq '1' -and $selection.revision -ceq $revision) 'Selection lost the consuming attempt/candidate.'
        foreach ($case in @(
            @{ name = 'full rerun'; origins = @(2, 2, 2, 2, 2, 2); attempt = 2; ids = '122,123,124,125' },
            @{ name = 'filesystem-only retry'; origins = @(1, 2, 1, 1, 1, 1); attempt = 2; ids = '112,113,114,115' },
            @{ name = 'one native retry'; origins = @(1, 1, 2, 1, 1, 1); attempt = 2; ids = '122,113,114,115' },
            @{ name = 'successive partial retries'; origins = @(1, 2, 3, 1, 4, 2); attempt = 4; ids = '132,113,144,125' },
            @{ name = 'gate-only retry'; origins = @(1, 2, 3, 1, 4, 2); attempt = 5; ids = '132,113,144,125' }
        )) {
            Reset-Selection $case.origins $case.attempt
            $selection = Invoke-Selection
            Assert ($selection.accepted -and ($downloads -join ',') -ceq $case.ids) "Wrong artifact selection after $($case.name)."
            for ($i = 0; $i -lt 6; $i++) {
                $row = $selection.workers[$i]
                Assert ($row.producerAttempt -ceq [string]$case.origins[$i]) "Wrong execution origin after $($case.name)."
                $expectedExecution = if ($case.origins[$i] -eq $case.attempt) { 'new' } else { 'reused' }
                Assert ($row.execution -ceq $expectedExecution) "Wrong reuse reporting after $($case.name)."
            }
            Assert (@($lookups | Where-Object { $_ -match '/artifacts/' }).Count -eq 4) 'Gate searched for artifacts beyond the selected identities.'
        }
        Reset-Selection @(1, 1, 1, 1, 1, 1) 2
        $dependencies.filesystem.result = 'failure'
        $gateJobs[1].conclusion = 'failure'
        $null = Assert-Refused 'Required CI lanes did not all succeed' filesystem
        Reset-Selection @(1, 1, 1, 1, 1, 1) 2
        $dependencies.desktop.outputs.people_origin = '2'
        $selection = Assert-Refused 'origin 2' desktop-people
        Assert (@($downloads | Where-Object { $_ -ceq '112' }).Count -eq 0) 'A new execution reused its stale receipt.'

        Reset-Selection @(1, 2, 3, 1, 4, 2) 5
        foreach ($worker in $workers) {
            $prefix = if ($worker.key) { "$($worker.key)_" } else { '' }
            $origin = $dependencies[$worker.lane].outputs["${prefix}origin"]
            $old = $dependencies[$worker.lane].outputs["${prefix}receipt"] | ConvertFrom-Json -AsHashtable
            $output = Join-Path $root "$($worker.worker)-outputs.txt"
            $json = & "$PSScriptRoot\..\eng\Write-CiReceipt.ps1" -Worker $worker.worker `
                -Repository geevensingh/org-explorer -Revision $revision -RunId 123 `
                -ProducerAttempt $origin -ExecutionAttempt $origin -ArtifactId $old.artifactId -OutputPath $output `
                -SourceDirectory $source
            $dependencies[$worker.lane].outputs["${prefix}receipt"] = $json
            $key = if ($worker.key) { $worker.key } else { 'receipt' }
            Assert ((Get-Content $output -Raw).Trim() -ceq "$key=$json") 'Producer did not publish its distinct preserved receipt output.'
        }
        $selection = Invoke-Selection
        Assert ($selection.accepted -and $selection.hasReusedWorkers) 'Real producer receipts did not survive a composed gate-only retry.'
        $failedOutput = Join-Path $root 'failed-upload-outputs.txt'
        $refused = $false
        try {
            & "$PSScriptRoot\..\eng\Write-CiReceipt.ps1" -Worker desktop-people `
                -Repository geevensingh/org-explorer -Revision $revision -RunId 123 `
                -ProducerAttempt 2 -ExecutionAttempt 2 -ArtifactId '' -OutputPath $failedOutput
        } catch { $refused = $true }
        Assert ($refused -and !(Test-Path $failedOutput)) 'A missing native upload published a usable receipt.'
        $refused = $false
        try {
            & "$PSScriptRoot\..\eng\Write-CiReceipt.ps1" -Worker desktop-people `
                -Repository geevensingh/org-explorer -Revision $revision -RunId 123 `
                -ProducerAttempt 1 -ExecutionAttempt 2 -ArtifactId 122 -OutputPath $failedOutput
        } catch { $refused = $true }
        Assert ($refused -and !(Test-Path $failedOutput)) 'Producer published a receipt for a different actual execution attempt.'
        Reset-Selection
        $core = $dependencies.core.outputs.receipt | ConvertFrom-Json -AsHashtable
        $core.artifactId = $null
        $core.artifactName = $null
        $dependencies.core.outputs.receipt = $core | ConvertTo-Json -Compress
        $selection = Invoke-Selection
        Assert $selection.accepted 'Core origin reporting introduced a native-style raw-artifact acceptance gate.'
        Reset-Selection
        $headRevision = 'c' * 40
        $gateRun.head_sha = $headRevision
        $gateRun.head_repository.id = 8
        $gateRun.head_repository.full_name = 'contributor/fork'
        foreach ($artifact in $artifacts.Values) {
            $artifact.workflow_run.head_sha = $headRevision
            $artifact.workflow_run.head_repository_id = 8
        }
        $selection = Invoke-Selection -RunHeadRevision $headRevision
        Assert ($selection.accepted -and $selection.revision -ceq $revision -and $selection.runHeadRevision -ceq $headRevision) 'PR merge candidate was confused with the API run head.'

        Reset-Selection
        $receipt = $dependencies.desktop.outputs.people_receipt
        $dependencies.desktop.outputs.people_receipt = $receipt.Replace('{', '{"producerAttempt":"9",')
        $null = Assert-Refused 'Duplicate receipt field' desktop-people
        $outcomes = @('failure', 'cancelled', 'timed_out', 'skipped', '', 'in_progress')
        foreach ($workerIndex in 0..5) {
            Reset-Selection @(1, 1, 1, 1, 1, 1) 2
            $outcome = $outcomes[$workerIndex]
            if ($outcome -ceq 'in_progress') { $gateJobs[$workerIndex].status = 'in_progress' }
            else { $gateJobs[$workerIndex].conclusion = $outcome }
            $null = Assert-Refused 'Current worker did not succeed' $workers[$workerIndex].worker
        }

        $revision = $twoTierRevision
        foreach ($tamper in @(
            @{ worker = 'core'; lane = 'core'; key = ''; field = 'tier'; value = 'higher-tier-validation' },
            @{ worker = 'core'; lane = 'core'; key = ''; field = 'selection'; value = 'all' },
            @{ worker = 'core'; lane = 'core'; key = ''; field = 'selection'; value = 'Category=HigherTierGraph' }
        )) {
            Reset-Selection @(1, 1, 1, 1, 1, 1) 1 'ci-two-tier-v2'
            $prefix = if ($tamper.key) { "$($tamper.key)_" } else { '' }
            $receipt = $dependencies[$tamper.lane].outputs["${prefix}receipt"] | ConvertFrom-Json -AsHashtable
            $receipt[$tamper.field] = $tamper.value
            $dependencies[$tamper.lane].outputs["${prefix}receipt"] = $receipt | ConvertTo-Json -Compress
            $null = Assert-Refused 'receipt' $tamper.worker
        }
    }
    'p2' {
        foreach ($case in @(
            @{ field = 'schemaVersion'; value = @(1, 1) },
            @{ field = 'worker'; value = 'desktop-workspace' },
            @{ field = 'repository'; value = 'attacker/fork' },
            @{ field = 'repository'; value = @('geevensingh/org-explorer', 'geevensingh/org-explorer') },
            @{ field = 'revision'; value = ('b' * 40) },
            @{ field = 'runId'; value = '999' },
            @{ field = 'producerAttempt'; value = '0' },
            @{ field = 'producerAttempt'; value = '-1' },
            @{ field = 'producerAttempt'; value = '2' },
            @{ field = 'artifactId'; value = '' },
            @{ field = 'artifactName'; value = 'desktop-workspace-attempt-1' }
        )) {
            Reset-Selection
            $receipt = $dependencies.desktop.outputs.people_receipt | ConvertFrom-Json -AsHashtable
            $receipt[$case.field] = $case.value
            $dependencies.desktop.outputs.people_receipt = $receipt | ConvertTo-Json -Compress
            $null = Assert-Refused 'receipt|upload' desktop-people
        }
        foreach ($change in @(
            { $script:artifacts.Remove('112') },
            { $script:artifacts['112'].expired = $true },
            { $script:artifacts['112'].id = 999 },
            { $script:artifacts['112'].name = 'desktop-workspace-attempt-1' },
            { $script:artifacts['112'].size_in_bytes = 0 },
            { $script:artifacts['112'].workflow_run.id = 999 },
            { $script:artifacts['112'].workflow_run.repository_id = 999 },
            { $script:artifacts['112'].workflow_run.head_repository_id = 999 },
            { $script:artifacts['112'].workflow_run.head_sha = 'b' * 40 },
            { $script:artifacts['112'] = @($script:artifacts['112'], $script:artifacts['112']) }
        )) {
            Reset-Selection
            & $change
            $null = Assert-Refused 'artifact|404' desktop-people
            Assert (@($downloads | Where-Object { $_ -ceq '112' }).Count -eq 0) 'Invalid metadata was downloaded anyway.'
        }
        Reset-Selection
        $gateJobs += $gateJobs[2]
        $null = Assert-Refused 'duplicate effective worker' desktop-people
        Reset-Selection
        $gateJobs = @($gateJobs | Where-Object name -CNE 'Actual Windows desktop smoke (people)')
        $null = Assert-Refused 'Missing or duplicate effective worker' desktop-people
    }
    'p3' {
        Reset-Selection
        $gateJobs += @{ name = 'Actual Windows desktop smoke (unexpected)'; status = 'completed'; conclusion = 'success' }
        $null = Assert-Refused 'unexpected native' ''
        Reset-Selection
        $gateRun.repository.full_name = 'attacker/fork'
        $null = Assert-Refused 'Authenticated GitHub run differs' ''

        Reset-Selection
        $normalReader = $readApi
        try {
            $readApi = { param($Endpoint, $Paginate) throw 'GitHub metadata access denied (403).' }
            $null = Assert-Refused 'GitHub metadata access denied' ''
            $readApi = {
                param($Endpoint, $Paginate)
                if ($Endpoint -match '/artifacts/112$') { throw 'GitHub artifact access denied (403).' }
                & $normalReader $Endpoint $Paginate
            }
            $null = Assert-Refused 'GitHub artifact access denied' desktop-people
        } finally { $readApi = $normalReader }
        Reset-Selection
        $normalDownloader = $downloadArtifact
        try {
            $downloadArtifact = {
                param($Repository, $ArtifactId, $Directory)
                if ($ArtifactId -ceq '112') { throw 'Selected artifact ZIP download unavailable (503).' }
                & $normalDownloader $Repository $ArtifactId $Directory
            }
            $null = Assert-Refused 'ZIP download unavailable' desktop-people
        } finally { $downloadArtifact = $normalDownloader }
        Reset-Selection @(1, 1, 2, 1, 1, 1) 2
        $artifacts.Remove('122')
        $artifacts['112'] = @{ id = 112; name = 'desktop-people-attempt-1' }
        $null = Assert-Refused '404' desktop-people
        Assert (@($lookups | Where-Object { $_ -match '/artifacts/112$' }).Count -eq 0) 'Missing new evidence caused an older-artifact fallback.'

        foreach ($receipt in @('', '{', '[]', 'null', '[{},{}]')) {
            Reset-Selection
            $dependencies.desktop.outputs.people_receipt = $receipt
            $null = Assert-Refused 'receipt' desktop-people
        }
        foreach ($case in @('incomplete', 'missing-command', 'failed-command', 'failed-scenario', 'omitted-scenario',
            'duplicate-scenario', 'deadline', 'embedded-attempt', 'embedded-partition', 'missing-execution', 'malformed')) {
            Reset-Selection
            $directory = Join-Path $root "uploads-mut-$case"
            New-Item $directory -ItemType Directory -Force | Out-Null
            Copy-Item -Path (Join-Path $root "uploads\$revision\desktop-workspace-attempt-1\*") -Destination $directory
            $script:uploadOverride['desktop-workspace-attempt-1'] = $directory
            $path = Join-Path $directory 'execution.json'
            $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
            switch ($case) {
                incomplete { $execution.complete = $false }
                missing-command { $execution.steps = @($execution.steps | Where-Object name -CNE 'update-yield') }
                failed-command { $execution.steps[0].status = 'Failed' }
                deadline { $execution.executionSeconds = 900.001 }
                embedded-attempt { $execution.runAttempt = '2' }
                embedded-partition { $execution.partition = 'people' }
                missing-execution { Remove-Item -LiteralPath $path }
                malformed { '{' | Set-Content $path }
                default {
                    $path = Join-Path $directory 'scenarios.json'
                    $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
                    if ($case -ceq 'failed-scenario') { $execution.scenarios[0].status = 'Failed' }
                    elseif ($case -ceq 'omitted-scenario') { $execution.scenarios = @($execution.scenarios | Select-Object -Skip 1) }
                    else { $execution.scenarios[1] = $execution.scenarios[0] }
                }
            }
            if ($case -cnotin @('missing-execution', 'malformed')) { $execution | ConvertTo-Json -Depth 8 | Set-Content $path }
            $null = Assert-Refused 'desktop-workspace' desktop-workspace
        }
        # Write-CiReceipt refuses legacy source without acceptance contract.
        $legacyReceiptOut = Join-Path $root 'legacy-receipt.txt'
        $refused = $false
        try {
            & "$PSScriptRoot\..\eng\Write-CiReceipt.ps1" -Worker core -Repository geevensingh/org-explorer `
                -Revision $legacyRevision -RunId 123 -ProducerAttempt 1 -ExecutionAttempt 1 -ArtifactId '' `
                -OutputPath $legacyReceiptOut -SourceDirectory $source
        } catch { $refused = $true }
        Assert ($refused -and !(Test-Path $legacyReceiptOut)) 'Write-CiReceipt published a receipt for a legacy source without an acceptance contract.'

        $revision = $legacyRevision
        Reset-Selection
        $null = Assert-Refused 'original workflow semantics' ''
        Assert ($lookups.Count -eq 0) 'A historical source entered the new receipt acceptance path.'
        $revision = $unknownRevision
        Reset-Selection
        $null = Assert-Refused 'Unknown source CI acceptance contract' ''
    }
    'p4' {
        # Reject ci-two-tier-v2 receipts presented to a historical ci-retry-v1 candidate.
        Reset-Selection @(1, 1, 1, 1, 1, 1) 1 'ci-two-tier-v2'
        $null = Assert-Refused 'receipt' core

        $revision = $originalPolicyRevision
        Reset-Selection
        $null = Assert-Refused 'deadline' high-resolution-reading

        $revision = $twoTierRevision
        foreach ($case in @(
            @{ name = 'initial'; origins = @(1, 1, 1, 1, 1, 1); attempt = 1; ids = '112,113,114,115'; writeReceipts = $true },
            @{ name = 'full rerun'; origins = @(2, 2, 2, 2, 2, 2); attempt = 2; ids = '122,123,124,125'; writeReceipts = $false },
            @{ name = 'filesystem-only retry'; origins = @(1, 2, 1, 1, 1, 1); attempt = 2; ids = '112,113,114,115'; writeReceipts = $false },
            @{ name = 'one native retry'; origins = @(1, 1, 2, 1, 1, 1); attempt = 2; ids = '122,113,114,115'; writeReceipts = $false },
            @{ name = 'successive partial retries'; origins = @(1, 2, 3, 1, 4, 2); attempt = 4; ids = '132,113,144,125'; writeReceipts = $false },
            @{ name = 'gate-only retry'; origins = @(1, 2, 3, 1, 4, 2); attempt = 5; ids = '132,113,144,125'; writeReceipts = $true }
        )) {
            Reset-Selection $case.origins $case.attempt 'ci-two-tier-v2'
            if ($case.writeReceipts) {
                foreach ($worker in $workers) {
                    $prefix = if ($worker.key) { "$($worker.key)_" } else { '' }
                    $origin = $dependencies[$worker.lane].outputs["${prefix}origin"]
                    $old = $dependencies[$worker.lane].outputs["${prefix}receipt"] | ConvertFrom-Json -AsHashtable
                    $output = Join-Path $root "v2-$($case.name.Replace(' ', '-'))-$($worker.worker)-outputs.txt"
                    $json = & "$PSScriptRoot\..\eng\Write-CiReceipt.ps1" -Worker $worker.worker `
                        -Repository geevensingh/org-explorer -Revision $revision -RunId 123 `
                        -ProducerAttempt $origin -ExecutionAttempt $origin -ArtifactId $old.artifactId -OutputPath $output `
                        -SourceDirectory $source
                    $dependencies[$worker.lane].outputs["${prefix}receipt"] = $json
                }
            }
            $selection = Invoke-Selection
            Assert ($selection.accepted -and $selection.schemaVersion -eq 2 -and
                $selection.contractVersion -ceq 'ci-two-tier-v2' -and
                $selection.tier -ceq 'lower-tier-ci' -and
                $selection.sourcePolicies.acceptance -ceq 'ci-two-tier-v2' -and
                $selection.sourcePolicies.core -ceq 'core-goal-safety-v2' -and
                $selection.selections.core -ceq 'Category!=HigherTierGraph' -and
                $selection.selections.coreSelectionId -ceq 'lower-tier-core-v1' -and
                $selection.selections.filesystem -ceq 'Category!=Performance' -and
                $selection.selections.higherTierGraphExcluded -ceq 'Category=HigherTierGraph' -and
                $selection.selections.higherTierGraphSelectionId -ceq 'higher-tier-graph-v1' -and
                ($downloads -join ',') -ceq $case.ids) `
                "Two-tier CI gate lost selection/policy bindings or retry semantics after $($case.name)."
            Assert ($selection.workers[0].selection -ceq 'Category!=HigherTierGraph' -and
                $selection.workers[1].selection -ceq 'Category!=Performance' -and
                $selection.workers[2].selection -ceq 'desktop-people') `
                "Two-tier worker selection provenance was lost after $($case.name)."
        }

        # Historical ci-retry-v1 receipts cannot be accepted for ci-two-tier-v2.
        Reset-Selection @(1, 1, 1, 1, 1, 1) 1 'ci-retry-v1'
        $null = Assert-Refused 'receipt' core
        $null = Assert-Refused 'receipt' desktop-people

        foreach ($tamper in @(
            @{ worker = 'core'; lane = 'core'; key = ''; field = 'schemaVersion'; value = 1 },
            @{ worker = 'core'; lane = 'core'; key = ''; field = 'contractVersion'; value = 'ci-retry-v1' },
            @{ worker = 'filesystem'; lane = 'filesystem'; key = ''; field = 'selection'; value = 'all' },
            @{ worker = 'desktop-people'; lane = 'desktop'; key = 'people'; field = 'selection'; value = 'desktop-workspace' }
        )) {
            Reset-Selection @(1, 1, 1, 1, 1, 1) 1 'ci-two-tier-v2'
            $prefix = if ($tamper.key) { "$($tamper.key)_" } else { '' }
            $receipt = $dependencies[$tamper.lane].outputs["${prefix}receipt"] | ConvertFrom-Json -AsHashtable
            $receipt[$tamper.field] = $tamper.value
            $dependencies[$tamper.lane].outputs["${prefix}receipt"] = $receipt | ConvertTo-Json -Compress
            $null = Assert-Refused 'receipt' $tamper.worker
        }

        # Core null artifactId remains accepted under ci-two-tier-v2 (no native raw-artifact gate on core).
        Reset-Selection @(1, 1, 1, 1, 1, 1) 1 'ci-two-tier-v2'
        $core = $dependencies.core.outputs.receipt | ConvertFrom-Json -AsHashtable
        $core.artifactId = $null
        $core.artifactName = $null
        $dependencies.core.outputs.receipt = $core | ConvertTo-Json -Compress
        $selection = Invoke-Selection
        Assert ($selection.accepted -and $selection.workers[0].selection -ceq 'Category!=HigherTierGraph') `
            'Two-tier core receipt introduced a native-style raw-artifact gate.'

        # Newer failed worker still blocks under ci-two-tier-v2 despite earlier passing receipt.
        Reset-Selection @(1, 1, 1, 1, 1, 1) 2 'ci-two-tier-v2'
        $dependencies.core.result = 'failure'
        $gateJobs[0].conclusion = 'failure'
        $null = Assert-Refused 'Current worker did not succeed' core
    }
    default { throw "Unknown CiAcceptance worker partition: $_partition" }
}
}
Assert ($policyReads.Count -gt 0 -and $HealthHistoryReadContext.localPolicyText.Count -gt 0) `
    'The acceptance matrix did not authenticate real source policy bytes.'
foreach ($key in $policyReads.Keys) {
    Assert ($policyReads[$key] -eq 1) "Immutable source authentication was repeated $($policyReads[$key]) times: $key"
}
