$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\LaneHealth.ps1"
. "$root\eng\CiGate.ps1"
$fixture = Join-Path $root ('.test-workspaces\ch-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$source = Join-Path $fixture 'source'
$remote = Join-Path $fixture 'history.git'
$uploads = Join-Path $fixture 'uploads'
$sourceResponses = @{}
function Assert([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}
function gh {
    $a = @($args)
    $global:LASTEXITCODE = 0
    if ($a[0] -ceq 'run' -and $a[1] -ceq 'download') {
        $name = $a[[Array]::IndexOf($a, '--name') + 1]
        $directory = $a[[Array]::IndexOf($a, '--dir') + 1]
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        Copy-Item (Join-Path $uploads "$name\*") $directory -Recurse
        return
    }
    if ($a[0] -cne 'api') { throw 'Unexpected GitHub mutation.' }
    $endpoint = $a[1] -creplace '^repos/geevensingh/org-explorer/', ''
    if ($sourceResponses.ContainsKey($endpoint)) { $sourceResponses[$endpoint]; return }
    if ($endpoint -cmatch '^git/trees/([0-9a-f]{40})\?recursive=1$') {
        $entries = @(git -C $source ls-tree -r $Matches[1] | ForEach-Object {
            if ($_ -cmatch '^[0-9]+ blob ([0-9a-f]{40})\t(.*)$') {
                @{ type = 'blob'; sha = $Matches[1]; path = $Matches[2] }
            }
        })
        $sourceResponses[$endpoint] = @{ truncated = $false; tree = $entries } | ConvertTo-Json -Depth 10
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^git/commits/([0-9a-f]{40})$') {
        $sha = $Matches[1]
        $parents = (git -C $source show -s --format=%P $sha) -split ' '
        $sourceResponses[$endpoint] = @{ sha = $sha; parents = @($parents | ForEach-Object { @{ sha = $_ } }) } | ConvertTo-Json -Depth 10
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^git/blobs/([0-9a-f]{40})$') {
        $text = (git -C $source cat-file blob $Matches[1]) -join "`n"
        $sourceResponses[$endpoint] = @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } |
            ConvertTo-Json
        $sourceResponses[$endpoint]
    } elseif ($endpoint -cmatch '^actions/runs/51(?:/attempts/[1-9][0-9]*)?$') {
        $run | ConvertTo-Json -Depth 10
    } elseif ($endpoint -cmatch '^actions/runs/51/attempts/([1-9][0-9]*)/jobs\?per_page=100$') {
        ConvertTo-Json -InputObject @(@{ jobs = $jobs }) -Depth 10
    } elseif ($endpoint -ceq 'actions/runs/51/artifacts?per_page=100') {
        ConvertTo-Json -InputObject @(@{ artifacts = @($fixtureArtifacts.Values) }) -Depth 10
    } elseif ($endpoint -cmatch '^actions/artifacts/([1-9][0-9]*)$') {
        if (!$fixtureArtifacts.ContainsKey($Matches[1])) { throw 'Selected artifact unavailable.' }
        $fixtureArtifacts[$Matches[1]] | ConvertTo-Json -Depth 10
    } else { throw "Unexpected GitHub endpoint: $endpoint" }
}
$readApi = {
    param($Endpoint, $Paginate)
    $arguments = if ($Paginate) { @('--paginate', '--slurp') } else { @() }
    Invoke-HealthApi ($Endpoint -creplace '^repos/geevensingh/org-explorer/', '') $arguments
}
$downloadArtifact = {
    param($Repository, $ArtifactId, $Directory)
    Assert ($Repository -ceq 'geevensingh/org-explorer') 'Artifact download crossed repositories.'
    $artifactDownloads.Add([string]$ArtifactId)
    $name = $fixtureArtifacts[[string]$ArtifactId].name
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    Copy-Item (Join-Path $uploads "$name\*") $Directory -Recurse
}
function Add-Artifact([string]$Id, [string]$Name) {
    $fixtureArtifacts[$Id] = @{
        id = [long]$Id; name = $Name; expired = $false; size_in_bytes = 100
        digest = 'sha256:' + ('b' * 64); expires_at = '2099-01-01T00:00:00Z'
        workflow_run = @{ id = 51; repository_id = 7; head_repository_id = 7; head_sha = $run.head_sha }
    }
}
function Write-Selection([int[]]$Origins, [int]$Attempt, [int]$FailedWorker = -1, [string]$ContractVersion = 'ci-retry-v1') {
    $run.run_attempt = $Attempt
    $dependencies = @{}
    for ($i = 0; $i -lt $workers.Count; $i++) {
        $worker = $workers[$i]
        if (!$dependencies.ContainsKey($worker.lane)) {
            $dependencies[$worker.lane] = @{ result = 'success'; outputs = @{} }
        }
        $prefix = if ($worker.partition) { "$($worker.partition)_" } else { '' }
        $dependencies[$worker.lane].outputs["${prefix}origin"] = [string]$Origins[$i]
        $receipt = if ($ContractVersion -ceq 'ci-two-tier-v2') {
            $workerSelection = switch -CaseSensitive ($worker.worker) {
                'core' { 'Category!=HigherTierGraph' }
                'filesystem' { 'Category!=Performance' }
                default { $worker.worker }
            }
            [ordered]@{
                schemaVersion = 2; contractVersion = 'ci-two-tier-v2'; tier = 'lower-tier-ci'
                worker = $worker.worker; selection = $workerSelection
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '51'
                producerAttempt = [string]$Origins[$i]; artifactId = [string](200 + $i + 10 * $Origins[$i])
                artifactName = "$($worker.worker)-attempt-$($Origins[$i])"
            }
        } else {
            @{
                schemaVersion = 1; contractVersion = $ContractVersion; worker = $worker.worker
                repository = 'geevensingh/org-explorer'; revision = $revision; runId = '51'
                producerAttempt = [string]$Origins[$i]; artifactId = [string](200 + $i + 10 * $Origins[$i])
                artifactName = "$($worker.worker)-attempt-$($Origins[$i])"
            }
        }
        $dependencies[$worker.lane].outputs["${prefix}receipt"] = $receipt | ConvertTo-Json -Compress
    }
    if ($FailedWorker -ge 0) {
        $worker = $workers[$FailedWorker]
        $dependencies[$worker.lane].result = 'failure'
        $prefix = if ($worker.partition) { "$($worker.partition)_" } else { '' }
        $dependencies[$worker.lane].outputs["${prefix}receipt"] = ''
        $jobs[$FailedWorker].conclusion = 'failure'
    }
    $directory = Join-Path $fixture ('selection-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $failure = $null
    try {
        Invoke-CiGate -Dependencies $dependencies -Repository geevensingh/org-explorer -Revision $revision `
            -RunId '51' -RunAttempt ([string]$Attempt) -RunHeadRevision $run.head_sha -SourceDirectory $source -OutputDirectory $directory `
            -ReadApi $readApi -DownloadArtifact $downloadArtifact
    } catch { $failure = $_.Exception.Message }
    if ($FailedWorker -ge 0) {
        Assert ($failure -clike '*Required CI lanes did not all succeed*') 'A failed matrix family did not keep CI red.'
    } elseif ($failure) { throw $failure }
    $upload = Join-Path $uploads "ci-selection-attempt-$Attempt"
    New-Item -ItemType Directory -Path $upload -Force | Out-Null
    Copy-Item (Join-Path $directory 'selection.json'), (Join-Path $directory 'summary.md') $upload
    Add-Artifact ([string](500 + $Attempt)) "ci-selection-attempt-$Attempt"
}
function Observe([switch]$Publish, [switch]$PublishObservations, [switch]$TimingPolicyPreview) {
    $directory = Join-Path $fixture ('o-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    & "$root\eng\Invoke-LaneHealth.ps1" -RunId 51 -RunAttempt $run.run_attempt -HistoryRemote $remote `
        -AllowLocalFixture -WorkingDirectory $directory -Publish:$Publish -PublishObservations:$PublishObservations `
        -DownloadArtifact $downloadArtifact -TimingPolicyPreview:$TimingPolicyPreview
    return @{
        records = @(Get-Content (Join-Path $directory 'records.json') -Raw | ConvertFrom-Json -AsHashtable)
        summary = Get-Content (Join-Path $directory 'summary.md') -Raw
    }
}
function New-Execution([int]$WorkerIndex, [int]$Attempt, [int]$Seconds) {
    $worker = $workers[$WorkerIndex]
    $name = "$($worker.worker)-attempt-$Attempt"
    $directory = Join-Path $uploads $name
    Copy-Item (Join-Path $uploads "$($worker.worker)-attempt-1") $directory -Recurse
    $path = Join-Path $directory 'execution.json'
    $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
    $execution.runAttempt = [string]$Attempt
    $execution.revision = $revision
    $execution.executionSeconds = $Seconds
    $execution | ConvertTo-Json -Depth 12 | Set-Content $path
    Add-Artifact ([string](200 + $WorkerIndex + 10 * $Attempt)) $name
}
try {
    New-Item -ItemType Directory -Path (Join-Path $source 'eng'), $uploads -Force | Out-Null
    git init --bare --quiet $remote
    git -C $source init --quiet
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet --allow-empty -m 'Legacy feature base'
    $legacyRevision = (git -C $source rev-parse HEAD).Trim()
    '{"version":"ci-retry-v1"}' | Set-Content (Join-Path $source 'eng\ci-acceptance-policy.json')
    git -C $source add .
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Retry-qualified source'
    $revision = (git -C $source rev-parse HEAD).Trim()
    $run = @{
        id = 51; run_attempt = 1; head_sha = $revision; path = '.github/workflows/ci.yml'
        status = 'completed'; event = 'push'; head_branch = 'main'
        repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
        head_repository = @{ id = 7; full_name = 'geevensingh/org-explorer' }
    }
    $jobs = @()
    $fixtureArtifacts = @{}
    $artifactDownloads = [Collections.Generic.List[string]]::new()
    $workers = @(
        @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models' },
        @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence' },
        @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)' },
        @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)' },
        @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)' },
        @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)' }
    )
    $configuration = @{
        workload = 'OrgExplorer.Core.Tests'; testTree = 'c' * 40; fixtureTree = 'd' * 40
        sdk = '10.0.100'; runtimes = @('Microsoft.NETCore.App 10.0.0')
        os = 'Windows'; architecture = 'X64'; processors = 4; image = 'win25'; imageVersion = '1'
        powershell = '7.6.10'; setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
    for ($i = 0; $i -lt $workers.Count; $i++) {
        $worker = $workers[$i]
        $jobs += @{ id = 100 + $i; name = $worker.job; status = 'completed'; conclusion = 'success'
            run_attempt = 1; started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:02:05Z'; steps = @() }
        $directory = Join-Path $uploads "$($worker.worker)-attempt-1"
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        if (!$worker.partition) {
            $steps = if ($worker.worker -ceq 'core') { Get-CoreHealthSteps } else { @('restore', 'test') }
            @{
                schemaVersion = 1; lane = $worker.lane; revision = $revision; runId = '51'; runAttempt = '1'
                complete = $true; outcome = 'success'; executionSeconds = 120; targetSeconds = 300
                ceilingSeconds = if ($worker.worker -ceq 'core') { 300 } else { 660 }
                selector = if ($worker.worker -ceq 'core') { 'all' } else { 'Category!=Performance' }
                policyVersion = "$($worker.worker)-original-v1"; configuration = $configuration
                startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:02:00Z'
                steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1 } })
            } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'execution.json')
            '<TestRun><Results><UnitTestResult testName="Real.workflow" outcome="Passed" /></Results><ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary></TestRun>' |
                Set-Content (Join-Path $directory 'result.trx')
        } else {
            $partitions = Get-DesktopPartitions -HighResolution:($worker.lane -ceq 'high-resolution')
            $steps = @('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'desktop-flows')
            if ($worker.partition -ceq 'workspace') { $steps += @('profile-note-refresh', 'update-yield', 'release-isolation') }
            @{
                schemaVersion = 1; lane = $worker.lane; partition = $worker.partition
                revision = $revision; runId = '51'; runAttempt = '1'; complete = $true
                executionSeconds = 100; ceilingSeconds = 900; finishedAt = '2026-11-25T10:02:00Z'
                steps = @($steps | ForEach-Object { @{ name = $_; status = 'Passed'; seconds = 1 } })
            } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'execution.json')
            @{ schemaVersion = 1; scenarios = @($partitions[$worker.partition] | ForEach-Object {
                @{ name = $_; status = 'Passed'; seconds = 1; error = $null
                    startedAt = '2026-11-25T10:00:00Z'; finishedAt = '2026-11-25T10:00:01Z' }
            }) } | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $directory 'scenarios.json')
        }
        Add-Artifact ([string](210 + $i)) "$($worker.worker)-attempt-1"
    }
    Write-Selection @(1, 1, 1, 1, 1, 1) 1
    $original = Observe -Publish
    $originalTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
    foreach ($job in $jobs) { $job.id += 1000; $job.run_attempt = 2 }
    Write-Selection @(1, 1, 1, 1, 1, 1) 2
    $artifactDownloads.Clear()
    $reused = Observe -Publish
    $references = @($reused.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' })
    Assert ($references.Count -eq 6) "Gate-only retry did not persist six original-observation references: $($reused.summary)"
    foreach ($reference in $references) {
        Assert ($reference.originalObservation.path -ceq "lanes/51/1/$($reference.worker).json" -and
            $reference.originalObservation.runAttempt -ceq '1' -and
            $reference.originalObservation.validation -ceq 'success' -and
            $null -eq $reference.measurements -and !$reference.comparisonInputEligible -and !$reference.baselineEligible) `
            "Reuse changed the original identity/outcome or acquired a duplicate measurement input: $($reference | ConvertTo-Json -Depth 10 -Compress); originals: $($original.records | Where-Object { $_.lane -ceq $reference.worker } | ConvertTo-Json -Depth 10 -Compress)"
        $oldBlob = git --git-dir=$remote rev-parse "${originalTip}:lanes/51/1/$($reference.worker).json"
        $newBlob = git --git-dir=$remote rev-parse "refs/heads/ci-health-data:lanes/51/1/$($reference.worker).json"
        Assert ($oldBlob -ceq $newBlob) 'Retry publication changed immutable producer bytes.'
    }
    Assert (($artifactDownloads -join ',') -ceq '502' -and $reused.summary.Contains('not a new timing sample')) `
        'Reuse downloaded producers again or concealed its nonmeasurement scope.'
    $preview = Observe -TimingPolicyPreview
    Assert (@($preview.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 6 -and
        $preview.summary.Contains('not a new timing sample')) `
        'Timing preview failed to summarize reused workers without turning them into measurements.'
    New-Execution 2 3 140
    Write-Selection @(1, 1, 3, 1, 1, 1) 3
    $mixed = Observe -Publish
    $newNative = @($mixed.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' })[0]
    Assert ($newNative.validation -ceq 'success' -and $newNative.runAttempt -ceq '3' -and
        $newNative.measurements.executionSeconds -eq 140 -and $newNative.evidence.artifactId -eq 232 -and
        @($mixed.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 5) `
        "A new native execution required its reused sibling to become a fresh same-attempt measurement: $($newNative.diagnostics -join '; ')"
    New-Execution 1 4 150
    Write-Selection @(1, 4, 3, 1, 1, 1) 4
    $successive = Observe -Publish
    $newFilesystem = @($successive.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'filesystem' })[0]
    Assert ($newFilesystem.validation -ceq 'success' -and $newFilesystem.measurements.executionSeconds -eq 150 -and
        $newFilesystem.reliability.attempts -eq 2 -and $newFilesystem.reliability.success -eq 2) `
        'Successive retry lost a newly executed filesystem measurement or counted reuse references as executions.'
    $nativeReference = @($successive.records | Where-Object {
        $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'desktop-people'
    })[0]
    Assert ($nativeReference.originalObservation.path -ceq 'lanes/51/3/desktop-people.json' -and
        $nativeReference.originalObservation.executionSeconds -eq 140) 'Successive reuse formed a reference chain or lost its true producer.'
    $tip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
    $duplicateFailure = $null
    try { $null = Observe -Publish } catch { $duplicateFailure = $_.Exception.Message }
    Assert ($duplicateFailure -clike '*already recorded*' -and
        (git --git-dir=$remote rev-parse refs/heads/ci-health-data) -ceq $tip) `
        'Repeated observation replaced an existing producer/reference or appended duplicate timing input.'
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'missing-history.git'
    git init --bare --quiet $remote
    try {
        $missingOriginal = Observe -Publish
        $reference = @($missingOriginal.records | Where-Object recordType -CEQ 'ci-worker-reference')[0]
        Assert ($reference.originalObservation.state -ceq 'unavailable' -and
            $null -eq $reference.originalObservation.executionSeconds -and
            $missingOriginal.summary.Contains('not repaired or upgraded')) `
            'Later acceptance backfilled an unavailable original observation into a green measurement.'
    } finally { $remote = $ordinaryRemote }
    $run.run_attempt = 5
    New-Execution 0 5 301
    Write-Selection @(5, 4, 3, 1, 1, 1) 5
    $overrun = Observe -Publish
    $failedCore = @($overrun.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
    Assert ($failedCore.validation -ceq 'failure' -and $failedCore.measurements.executionSeconds -eq 301 -and
        $failedCore.reliability.attempts -eq 2) 'Actual new core execution lost its original safety refusal.'
    $failedBlob = git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/5/core.json
    Write-Selection @(5, 4, 3, 1, 1, 1) 6
    $reusedFailure = Observe -Publish
    $failedReference = @($reusedFailure.records | Where-Object {
        $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'core'
    })[0]
    Assert ($failedReference.originalObservation.state -ceq 'rejected' -and
        $failedReference.originalObservation.validation -ceq 'failure' -and
        $failedReference.originalObservation.executionSeconds -eq 301 -and
        (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/5/core.json) -ceq $failedBlob) `
        'A later green gate upgraded the original overrun or rewrote failed history.'
    $selectionPath = Join-Path $uploads 'ci-selection-attempt-6\selection.json'
    $selectionText = Get-Content $selectionPath -Raw
    try {
        foreach ($change in @(
            { $fixtureArtifacts['506'].expired = $true },
            { $fixtureArtifacts['506'].workflow_run.id = 99 },
            { $fixtureArtifacts['506'].workflow_run.repository_id = 99 },
            { $fixtureArtifacts['506'].workflow_run.head_repository_id = 99 },
            { $fixtureArtifacts['506'].workflow_run.head_sha = 'f' * 40 },
            { $document.runId = '99' },
            { $document.revision = 'f' * 40 },
            { $document.consumingAttempt = '5' },
            { $document.workers[0].originAuthenticated = $false; $document.workers[0].reason = 'New origin receipt refused.' },
            { $document.workers[0].producerAttempt = '7' },
            { $document.workers[0].effectiveResult = 'cancelled' },
            { $document.workers[0].effectiveJobId = 99999 }
        )) {
            $metadata = $fixtureArtifacts['506'] | ConvertTo-Json -Depth 12
            $document = $selectionText | ConvertFrom-Json -AsHashtable
            try {
                & $change
                $document | ConvertTo-Json -Depth 12 | Set-Content $selectionPath
                $refused = Observe
                $core = @($refused.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
                Assert ($core.validation -ceq 'incomplete' -and $null -eq $core.measurements -and
                    $null -eq $core.hosted.seconds -and $refused.summary.Contains('Execution origin refused')) `
                    'Absent/rejected provenance became a new API-clock measurement or inherited an old pass.'
            } finally { $fixtureArtifacts['506'] = $metadata | ConvertFrom-Json -AsHashtable }
        }
    } finally { $selectionText | Set-Content $selectionPath }
    try {
        $document = $selectionText | ConvertFrom-Json -AsHashtable
        $document.workers[0].dependencyResult = 'unknown'
        $document.workers[1].lane = 'desktop'
        $document.workers[2].artifactId = ''
        $document.workers[3].artifactName = 'desktop-workspace-attempt-999'
        $document.workers[4].partition = 'context'
        $document.workers[5].execution = 'new'
        $document | ConvertTo-Json -Depth 12 | Set-Content $selectionPath
        $invalidRows = Observe
        Assert (@($invalidRows.records | Where-Object { $_.Contains('lane') -and $_.verificationScope -ceq 'runner' -and
            $_.validation -ceq 'incomplete' -and $null -eq $_.measurements -and $null -eq $_.hosted.seconds }).Count -eq 6) `
            'Incomplete dependency/worker/partition/artifact provenance was accepted as an original execution identity.'
    } finally { $selectionText | Set-Content $selectionPath }
    $selectedMetadata = $fixtureArtifacts['506']
    $fixtureArtifacts.Remove('506')
    try {
        $absent = Observe
        $core = @($absent.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.validation -ceq 'incomplete' -and $null -eq $core.measurements -and
            $absent.summary.Contains('Missing or duplicate consuming-attempt')) 'Missing selection provenance inferred a fresh API execution.'
    } finally { $fixtureArtifacts['506'] = $selectedMetadata }
    $jobs[0].conclusion = 'cancelled'
    try {
        $cancelled = Observe
        $core = @($cancelled.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.validation -ceq 'cancelled' -and $null -eq $core.measurements -and
            $null -eq $core.hosted.seconds) 'An earlier selected pass concealed a newer unsuccessful effective outcome.'
    } finally { $jobs[0].conclusion = 'success' }
    $run.run_attempt = 7
    for ($i = 0; $i -lt 6; $i++) { New-Execution $i 7 110 }
    Write-Selection @(7, 7, 7, 7, 7, 7) 7
    $full = Observe -Publish
    Assert (@($full.records | Where-Object { $_.Contains('lane') -and $_.verificationScope -ceq 'runner' -and
        $_.validation -ceq 'success' -and $_.executionOrigin.state -ceq 'new' -and $_.measurements.executionSeconds -eq 110 }).Count -eq 6) `
        'Full rerun did not retain six actual new execution measurements.'
    $retained = Open-HealthHistory (Join-Path $fixture 'reader.git') $remote -AllowLocalFixture -RecordTypes (Get-LaneHealthRecordTypes)
    Assert (@($retained.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 15 -and
        @($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' -and $_.validation -ceq 'failure' }).Count -eq 1) `
        'The public history reader counted references as measurements or lost the immutable failed execution.'
    $forgedRemote = Join-Path $fixture 'forged.git'
    $tamper = Join-Path $fixture 'tamper'
    git clone --quiet --bare $remote $forgedRemote
    git clone --quiet --branch ci-health-data $forgedRemote $tamper
    $referencePath = Join-Path $tamper 'ci-worker-references\51\2\core.json'
    $forgedReference = Get-Content $referencePath -Raw | ConvertFrom-Json -AsHashtable
    $forgedReference.originalObservation.executionSeconds = 999
    $forgedReference | ConvertTo-Json -Depth 20 | Set-Content $referencePath
    git -C $tamper add .
    git -C $tamper -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Forged original duration'
    git -C $tamper push --quiet
    $readFailure = $null
    try {
        $null = Open-HealthHistory (Join-Path $fixture 'forged-reader.git') $forgedRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
    } catch { $readFailure = $_.Exception.Message }
    Assert ($readFailure -clike '*original observation*') 'The public reader allowed a reuse reference to change its original duration.'
    $oldTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
    $legacyFailure = $null
    try {
        & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 7 -HistoryRemote $remote -AllowLocalFixture `
            -WorkingDirectory (Join-Path $fixture 'old-writer') -Publish
    } catch { $legacyFailure = $_.Exception.Message }
    Assert ($legacyFailure -clike '*Invoke-LaneHealth.ps1*' -and
        (git --git-dir=$remote rev-parse refs/heads/ci-health-data) -ceq $oldTip) `
        'The standalone legacy filesystem writer could duplicate retry-aware execution samples.'
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'failed-matrix-history.git'
    git init --bare --quiet $remote
    try {
        Write-Selection @(1, 1, 1, 1, 1, 1) 1
        $null = Observe -Publish
        $baselineTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
        New-Execution 2 2 141
        $path = Join-Path $uploads 'desktop-people-attempt-2\execution.json'
        $execution = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $execution.complete = $false
        $execution.steps[-1].status = 'Failed'
        $execution | ConvertTo-Json -Depth 12 | Set-Content $path
        Write-Selection @(1, 1, 2, 1, 1, 1) 2 -FailedWorker 2
        $failed = Observe -Publish
        $workspace = @($failed.records | Where-Object {
            $_.recordType -ceq 'ci-worker-reference' -and $_.worker -ceq 'desktop-workspace'
        })
        Assert ($workspace.Count -eq 1 -and $workspace[0].originalObservation.state -ceq 'retained' -and
            $workspace[0].originalObservation.path -ceq 'lanes/51/1/desktop-workspace.json') `
            'A failed native retry turned its successful reused sibling into a phantom history execution.'
        $people = @($failed.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' })[0]
        Assert ($people.validation -ceq 'failure' -and $people.executionOrigin.state -ceq 'new' -and
            $people.measurements.executionSeconds -eq 141 -and $people.hosted.seconds -eq 125 -and
            $people.evidence.artifactId -eq 222 -and $people.reliability.attempts -eq 2) `
            'An actually failed producer lost its authenticated available execution measurements.'
        Assert ((git --git-dir=$remote rev-parse "${baselineTip}:lanes/51/1/desktop-workspace.json") -ceq
            (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/1/desktop-workspace.json)) `
            'Failed-family observation rewrote the reused sibling original.'
        $jobs[2].conclusion = 'success'
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 3 112 }
        Write-Selection @(3, 3, 3, 3, 3, 3) 3
        $recovered = Observe -Publish
        $workspace = @($recovered.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-workspace' })[0]
        Assert ($workspace.reliability.attempts -eq 2 -and $workspace.reliability.incomplete -eq 0) `
            'Persisted failed-family reuse inflated the next real execution reliability count.'
        $retained = Open-HealthHistory (Join-Path $fixture 'failed-matrix-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-workspace' }).Count -eq 2 -and
            @($retained.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'desktop-people' -and
                $_.validation -ceq 'failure' -and $_.measurements.executionSeconds -eq 141 }).Count -eq 1) `
            'The public history reader lost the real failed execution or persisted phantom sibling work.'
        Write-Host 'PASS: failed matrix retries keep CI red, preserve sibling reuse and retain real failed measurements.'
    } finally { $remote = $ordinaryRemote; $jobs[2].conclusion = 'success' }
    $ordinaryRevision = $revision
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'unverified-history.git'
    git init --bare --quiet $remote
    try {
        $run.run_attempt = 13
        $unverified = Observe -Publish
        $core = @($unverified.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.executionOrigin.state -ceq 'unverified' -and $null -eq $core.reliability -and
            $unverified.summary.Contains('Execution: unverified')) `
            "Missing selection evidence invented execution statistics without authenticated history: $($core.reliability | ConvertTo-Json -Compress)"
        $revision = $legacyRevision; $run.head_sha = $revision; $run.run_attempt = 14
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 14 120 }
        $legacy = Observe -Publish
        $core = @($legacy.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert (!$core.Contains('executionOrigin') -and $core.reliability.attempts -eq 1 -and
            $core.reliability.success -eq 1 -and $core.reliability.incomplete -eq 0) `
            'Legacy execution counting included an unverified diagnostic or required the newer origin field.'
        $revision = $ordinaryRevision; $run.head_sha = $revision
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 15 120 }
        Write-Selection @(15, 15, 15, 15, 15, 15) 15
        $null = Observe -Publish
        Write-Selection @(15, 15, 15, 15, 15, 15) 16
        $fixtureArtifacts['516'].expired = $true
        try { $expired = Observe -Publish }
        finally { $fixtureArtifacts['516'].expired = $false }
        $core = @($expired.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.executionOrigin.state -ceq 'unverified' -and $core.reliability.attempts -eq 2 -and
            $core.reliability.success -eq 2 -and $core.reliability.incomplete -eq 0) `
            'An expired gate-only retry was counted as a new execution instead of preserving the two real attempts.'
        $diagnosticBlob = git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/16/core.json
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 17 120 }
        Write-Selection @(17, 17, 17, 17, 17, 17) 17
        $recovered = Observe -Publish
        $core = @($recovered.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($core.reliability.attempts -eq 3 -and $core.reliability.success -eq 3 -and
            $core.reliability.incomplete -eq 0 -and (@($core.recent.runAttempt | Sort-Object) -join ',') -ceq '14,15') `
            'Later real execution reliability included missing/expired diagnostic attempts or lost legacy history.'
        $retained = Open-HealthHistory (Join-Path $fixture 'unverified-reader.git') $remote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($retained.records | Where-Object { $_.Contains('executionOrigin') -and
            $_.executionOrigin.state -ceq 'unverified' -and $_.validation -ceq 'incomplete' -and
            $null -eq $_.measurements }).Count -eq 12 -and
            (git --git-dir=$remote rev-parse refs/heads/ci-health-data:lanes/51/16/core.json) -ceq $diagnosticBlob) `
            'Excluding unverified executions deleted or rewrote their immutable diagnostic records.'
    } finally { $remote = $ordinaryRemote; $revision = $ordinaryRevision; $run.head_sha = $revision }
    $ordinaryRevision = $revision
    $tree = git -C $source rev-parse "${legacyRevision}^{tree}"
    $headRevision = 'Legacy PR head' | git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $legacyRevision
    $tree = git -C $source rev-parse "${ordinaryRevision}^{tree}"
    $revision = 'Tested merge' | git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $ordinaryRevision -p $headRevision
    $run.head_sha = $headRevision; $run.event = 'pull_request'; $run.head_branch = 'feature'
    $run.pull_requests = @(@{ number = 42; head = @{ sha = $headRevision; repo = @{ id = 7 } }
        base = @{ sha = $ordinaryRevision; repo = @{ id = 7 } } })
    $run.referenced_workflows = @(@{ path = "geevensingh/org-explorer/.github/workflows/scale-verification.yml@$revision"
        ref = 'refs/pull/42/merge'; sha = $revision })
    $ordinaryRemote = $remote
    $remote = Join-Path $fixture 'pr-history.git'
    git init --bare --quiet $remote
    try {
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 8 115 }
        Write-Selection @(8, 8, 8, 8, 8, 8) 8
        $legacyFailure = $null
        try {
            & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 8 -HistoryRemote $remote -AllowLocalFixture `
                -WorkingDirectory (Join-Path $fixture 'legacy-pr-writer')
        } catch { $legacyFailure = $_.Exception.Message }
        Assert ($legacyFailure -clike '*Invoke-LaneHealth.ps1*') `
            'The legacy filesystem observer bypassed a retry-aware tested merge because its PR head was old.'
        $pr = Observe -PublishObservations
        Assert (@($pr.records | Where-Object { $_.Contains('lane') -and $_.verificationScope -ceq 'runner' -and
            $_.validation -ceq 'success' -and $_.revision -ceq $revision -and !$_.comparisonInputEligible }).Count -eq 6) `
            'A legacy PR head hid its authenticated retry-aware tested merge or acquired comparison authority.'
        Write-Selection @(8, 8, 8, 8, 8, 8) 9
        $prRetry = Observe -PublishObservations
        Assert (@($prRetry.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' -and
            $_.originalObservation.state -ceq 'retained' -and $_.originalObservation.path -clike 'observations/51/8/*' }).Count -eq 6) `
            'PR retry lost its baseline-ineligible original-observation namespace.'
        $selectionPath = Join-Path $uploads 'ci-selection-attempt-9\selection.json'
        $selectionText = Get-Content $selectionPath -Raw
        $runText = $run | ConvertTo-Json -Depth 20
        $forgedRevision = 'Unobserved merge with the same parents' |
            git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $ordinaryRevision -p $headRevision
        $historyTip = git --git-dir=$remote rev-parse refs/heads/ci-health-data
        foreach ($change in @(
            { $run.Remove('referenced_workflows') },
            { $run.referenced_workflows = @() },
            { $run.referenced_workflows[0].ref = 'refs/pull/999/merge' },
            { $run.pull_requests[0].base.sha = $legacyRevision },
            { $run.pull_requests[0].head.sha = $ordinaryRevision },
            { $run.referenced_workflows[0].sha = $headRevision },
            { $run.referenced_workflows += @{ path = "geevensingh/org-explorer/.github/workflows/release-verification.yml@$headRevision"
                ref = 'refs/pull/42/merge'; sha = $headRevision } },
            { $document.revision = $forgedRevision }
        )) {
            try {
                $document = $selectionText | ConvertFrom-Json -AsHashtable
                & $change
                $document | ConvertTo-Json -Depth 20 | Set-Content $selectionPath
                $refused = Observe
                Assert (@($refused.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0 -and
                    @($refused.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 0 -and
                    $refused.summary.Contains('Execution origin refused')) `
                    'Unbound/moving PR source or an artifact-declared merge chose the observation contract.'
            } finally {
                $run = $runText | ConvertFrom-Json -AsHashtable
                $selectionText | Set-Content $selectionPath
            }
        }
        Assert ((git --git-dir=$remote rev-parse refs/heads/ci-health-data) -ceq $historyTip) `
            'Source-provenance refusals changed existing PR observations.'
        $tree = git -C $source rev-parse "${legacyRevision}^{tree}"
        $revision = 'Legacy tested merge' |
            git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree $tree -p $legacyRevision -p $headRevision
        $run.pull_requests[0].base.sha = $legacyRevision
        $run.referenced_workflows[0].sha = $revision
        $run.referenced_workflows[0].path = "geevensingh/org-explorer/.github/workflows/scale-verification.yml@$revision"
        $run.run_attempt = 10
        New-Execution 0 10 126
        $legacyPr = Observe -PublishObservations
        $legacyCore = @($legacyPr.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($legacyCore.validation -ceq 'success' -and $legacyCore.measurements.executionSeconds -eq 126 -and
            $legacyCore.revision -ceq $revision -and !$legacyCore.Contains('executionOrigin')) `
            'An authenticated legacy tested merge lost its original same-attempt contract.'
        Write-Host 'PASS: immutable tested PR source selects the merge contract and rejects artifact-only or conflicting source claims.'
    } finally {
        $remote = $ordinaryRemote; $revision = $ordinaryRevision; $run.head_sha = $revision
        $run.event = 'push'; $run.head_branch = 'main'
    }
    $ordinaryRevision = $revision
    $ordinaryRemote = $remote
    $ordinaryJobs = $jobs
    '{"version":"ci-timing-v2"}' | Set-Content (Join-Path $source 'eng\timing-policy.json')
    git -C $source add .
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Source-qualified optional scale'
    $revision = (git -C $source rev-parse HEAD).Trim()
    $run.head_sha = $revision; $run.event = 'workflow_dispatch'; $run.head_branch = 'feature'
    $remote = Join-Path $fixture 'optional-scale-history.git'
    git init --bare --quiet $remote
    try {
        for ($i = 0; $i -lt 6; $i++) { New-Execution $i 11 120 }
        Write-Selection @(11, 11, 11, 11, 11, 11) 11
        $null = Observe -PublishObservations
        Write-Selection @(11, 11, 11, 11, 11, 11) 12
        . "$PSScriptRoot\UiScaleUnionFixture.ps1"
        $rich = New-UiScaleUnionFixture (Join-Path $fixture 'optional-scale') $revision '51' '12' -TimingPolicyVersion ci-timing-v2
        $name = "ui-scale-$revision-51-12"
        & "$root\eng\Assert-UiScaleUnion.ps1" -PrefixDirectory $rich.prefix -TailDirectory $rich.tail `
            -ExpectedRevision $revision -RunId 51 -RunAttempt 12 -ExpectedPolicyVersion ci-timing-v2 `
            -ExpectedTypingVersion rich-note-original-v1 -ResultsDirectory (Join-Path $uploads $name) | Out-Null
        Add-Artifact '900' $name
        $jobs += @{ id = 900; name = 'Optional manual scale verification / Complete scale acceptance union'
            status = 'completed'; conclusion = 'success'; steps = @()
            started_at = '2026-11-25T10:00:00Z'; completed_at = '2026-11-25T10:03:00Z' }
        $optional = Observe
        $union = @($optional.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'optional-scale-ui-scale' })[0]
        Assert ($union.validation -ceq 'success' -and
            @($optional.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 6 -and
            $optional.summary.Contains('Optional manual scale verification / Complete scale acceptance union') -and
            $optional.summary.Contains('not a new timing sample')) `
            "Optional scale observation failed to summarize its union alongside reused nonmeasurement workers: $($union.diagnostics -join '; ')"
    } finally {
        $remote = $ordinaryRemote; $jobs = $ordinaryJobs; $revision = $ordinaryRevision
        $run.head_sha = $revision; $run.event = 'push'; $run.head_branch = 'main'
        git -C $source rm --quiet eng/timing-policy.json
        git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Restore original timing source'
    }
    '{"version":"unknown-future"}' | Set-Content (Join-Path $source 'eng\ci-acceptance-policy.json')
    git -C $source add .
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Unknown source contract'
    $revision = (git -C $source rev-parse HEAD).Trim(); $run.head_sha = $revision
    $unknown = Observe
    Assert (@($unknown.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0 -and
        $unknown.summary.Contains('Unknown source CI acceptance contract') -and
        @($unknown.records | Where-Object { $_.Contains('measurements') -and $null -ne $_.measurements }).Count -eq 0) `
        'Artifact selection provenance opted into retry semantics despite an unknown authenticated source contract.'
    git -C $source rm --quiet eng/ci-acceptance-policy.json
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Historical source without retry contract'
    $revision = (git -C $source rev-parse HEAD).Trim(); $run.head_sha = $revision; $run.run_attempt = 10
    New-Execution 0 10 125
    $legacy = Observe
    $legacyCore = @($legacy.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
    Assert ($legacyCore.validation -ceq 'success' -and $legacyCore.measurements.executionSeconds -eq 125 -and
        @($legacy.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 0) `
        'Historical source lost its original same-attempt measurement rules.'

    # Exercise ci-two-tier-v2 observation, non-sample reuse references, cross-tier/cross-contract refusals, and legacy-writer refusal.
    New-Item -ItemType Directory -Path (Join-Path $source 'eng') -Force | Out-Null
    '{"version":"ci-two-tier-v2"}' | Set-Content (Join-Path $source 'eng\ci-acceptance-policy.json')
    git -C $source add .
    git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Two-tier CI health source'
    $twoTierRevision = (git -C $source rev-parse HEAD).Trim()
    $twoTierRemote = Join-Path $fixture 'two-tier-history.git'
    git init --bare --quiet $twoTierRemote
    $ordinaryRevision = $revision; $ordinaryRemote = $remote
    try {
        $revision = $twoTierRevision; $run.head_sha = $twoTierRevision; $remote = $twoTierRemote
        for ($i = 0; $i -lt 6; $i++) {
            New-Execution $i 20 118
            if ($i -eq 0) {
                $corePath = Join-Path $uploads 'core-attempt-20\execution.json'
                $coreExec = Get-Content $corePath -Raw | ConvertFrom-Json -AsHashtable
                $coreExec.selector = 'Category!=HigherTierGraph'
                $coreExec.acceptanceContract = 'ci-two-tier-v2'
                $coreExec.selectionId = 'lower-tier-core-v1'
                $coreExec | ConvertTo-Json -Depth 12 | Set-Content $corePath
            }
        }
        Write-Selection @(20, 20, 20, 20, 20, 20) 20 -ContractVersion 'ci-two-tier-v2'
        $v2Initial = Observe -Publish
        $v2Core = @($v2Initial.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($v2Core.validation -ceq 'success' -and $v2Core.selector -ceq 'Category!=HigherTierGraph' -and
            $v2Core.executionOrigin.contractVersion -ceq 'ci-two-tier-v2' -and $v2Core.executionOrigin.state -ceq 'new') `
            "Two-tier initial observation lost core selector or v2 contract provenance: $($v2Core | ConvertTo-Json -Depth 8 -Compress)"

        # Gate-only retry under ci-two-tier-v2: reused workers emit references, never new timing samples or cohort executions.
        foreach ($job in $jobs) { $job.id += 2000; $job.run_attempt = 21 }
        Write-Selection @(20, 20, 20, 20, 20, 20) 21 -ContractVersion 'ci-two-tier-v2'
        $v2Reused = Observe -Publish
        $v2Refs = @($v2Reused.records | Where-Object { $_.recordType -ceq 'ci-worker-reference' })
        Assert ($v2Refs.Count -eq 6) "Two-tier gate-only retry did not emit six non-measurement references."
        $v2CoreRef = @($v2Refs | Where-Object { $_.worker -ceq 'core' })[0]
        Assert ($v2CoreRef.contractVersion -ceq 'ci-two-tier-v2' -and $v2CoreRef.tier -ceq 'lower-tier-ci' -and
            $v2CoreRef.selection -ceq 'Category!=HigherTierGraph' -and
            !$v2CoreRef.baselineEligible -and !$v2CoreRef.comparisonInputEligible -and $null -eq $v2CoreRef.measurements -and
            $v2CoreRef.originalObservation.path -ceq 'lanes/51/20/core.json' -and
            $v2CoreRef.originalObservation.state -ceq 'retained') `
            'Two-tier reused worker reference lost tier/selection provenance or acquired measurement/cohort authority.'

        # Partial retry re-executing core counts only actual executions, not the reused reference.
        New-Execution 0 22 135
        $core22Path = Join-Path $uploads 'core-attempt-22\execution.json'
        $core22 = Get-Content $core22Path -Raw | ConvertFrom-Json -AsHashtable
        $core22.selector = 'Category!=HigherTierGraph'
        $core22.acceptanceContract = 'ci-two-tier-v2'
        $core22.selectionId = 'lower-tier-core-v1'
        $core22 | ConvertTo-Json -Depth 12 | Set-Content $core22Path
        Write-Selection @(22, 20, 20, 20, 20, 20) 22 -ContractVersion 'ci-two-tier-v2'
        $v2Partial = Observe -Publish
        $v2Core22 = @($v2Partial.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
        Assert ($v2Core22.validation -ceq 'success' -and $v2Core22.reliability.attempts -eq 2 -and
            $v2Core22.reliability.success -eq 2 -and $v2Core22.selector -ceq 'Category!=HigherTierGraph' -and
            @($v2Partial.records | Where-Object recordType -CEQ 'ci-worker-reference').Count -eq 5) `
            'Two-tier partial retry counted a reused worker as an execution or lost five sibling references.'

        # Public history reader validates v2 records and references cleanly.
        $v2History = Open-HealthHistory (Join-Path $fixture 'v2-reader.git') $twoTierRemote -AllowLocalFixture `
            -RecordTypes (Get-LaneHealthRecordTypes)
        Assert (@($v2History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'ci-worker-reference' -and $_.contractVersion -ceq 'ci-two-tier-v2' }).Count -eq 11) `
            'Public history reader failed to validate ci-two-tier-v2 non-measurement references.'

        # Tampered selection.json (relabelled v1 contract or old core selector='all') fails closed in CiHealth.
        $v2SelPath = Join-Path $uploads 'ci-selection-attempt-21\selection.json'
        $v2SelText = Get-Content $v2SelPath -Raw
        try {
            $run.run_attempt = 21
            foreach ($tamper in @(
                { $doc.schemaVersion = 1; $doc.contractVersion = 'ci-retry-v1' },
                { $doc.tier = 'higher-tier-validation' },
                { $doc.selections.core = 'all' },
                { $doc.workers[0].selection = 'all' }
            )) {
                $doc = $v2SelText | ConvertFrom-Json -AsHashtable
                & $tamper
                $doc | ConvertTo-Json -Depth 12 | Set-Content $v2SelPath
                $refusedObs = Observe
                $refusedCore = @($refusedObs.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
                Assert ($refusedCore.validation -ceq 'incomplete' -and $null -eq $refusedCore.measurements -and
                    $null -eq $refusedCore.hosted.seconds -and $refusedCore.executionOrigin.state -ceq 'unverified') `
                    'Cross-tier or relabelled selection provenance was accepted by CiHealth.'
            }
        } finally { $v2SelText | Set-Content $v2SelPath }

        # Relabelled core artifact (selector='all' or TRX containing moved test) fails closed in Invoke-LaneHealth.
        $run.run_attempt = 22
        $origCore22 = Get-Content $core22Path -Raw
        try {
            $badCore22 = $origCore22 | ConvertFrom-Json -AsHashtable
            $badCore22.selector = 'all'
            $badCore22 | ConvertTo-Json -Depth 12 | Set-Content $core22Path
            $badObs = Observe
            $badCoreRec = @($badObs.records | Where-Object { $_.Contains('lane') -and $_.lane -ceq 'core' })[0]
            Assert ($badCoreRec.validation -ceq 'incomplete' -and $badCoreRec.evidence.state -ceq 'rejected' -and $null -eq $badCoreRec.measurements) `
                'Old selector=all core artifact was accepted as a valid ci-two-tier-v2 observation.'
        } finally { $origCore22 | Set-Content $core22Path }

        # Legacy Invoke-FilesystemHealth refuses ci-two-tier-v2 source.
        $v2Tip = git --git-dir=$twoTierRemote rev-parse refs/heads/ci-health-data
        $legacyV2Failure = $null
        try {
            & "$root\eng\Invoke-FilesystemHealth.ps1" -RunId 51 -RunAttempt 22 -HistoryRemote $twoTierRemote -AllowLocalFixture `
                -WorkingDirectory (Join-Path $fixture 'legacy-v2-writer') -Publish
        } catch { $legacyV2Failure = $_.Exception.Message }
        Assert ($legacyV2Failure -clike '*Invoke-LaneHealth.ps1*' -and
            (git --git-dir=$twoTierRemote rev-parse refs/heads/ci-health-data) -ceq $v2Tip) `
            'Legacy filesystem writer accepted a ci-two-tier-v2 run.'
    } finally {
        $revision = $ordinaryRevision; $run.head_sha = $ordinaryRevision; $remote = $ordinaryRemote
    }
    Write-Host 'PASS: retry and two-tier observation contracts.'
} finally {
    Remove-Item Function:\gh
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
