$_loadedScripts = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -ne $_loadedScripts -and $_loadedScripts.Value.ContainsKey($PSCommandPath)) { return }
if ($null -eq $_loadedScripts) { $script:OrgExplorerLoadedScripts = @{} }
$script:OrgExplorerLoadedScripts[$PSCommandPath] = $true

$LowerTierCoreFilter = 'Category!=HigherTierGraph'
$HigherTierGraphFilter = 'Category=HigherTierGraph'
$HigherTierGraphTests = @(
    'OrgExplorer.Core.Tests.ReportingImportTests.Ten_thousand_people_and_a_long_reporting_chain_have_no_artificial_import_cap'
)

function Read-CiSourcePolicySnapshot([string]$GitDirectory, [string]$Revision) {
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Source policy requires an exact authenticated revision.' }
    $paths = @('eng/ci-acceptance-policy.json', 'eng/core-timing-policy.json',
        'eng/desktop-timing-policy.json', 'eng/high-resolution-timing-policy.json')
    $texts = @{}
    foreach ($path in $paths) { $texts[$path] = $null }
    $entries = @(git "--git-dir=$GitDirectory" ls-tree "${Revision}^{commit}" -- @paths 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy revision is unavailable.' }
    $present = [Collections.Generic.List[string]]::new()
    foreach ($entry in $entries) {
        if ($entry -cnotmatch '^100(644|755) blob [0-9a-f]{40}\t(?<path>.+)$' -or
            !$texts.ContainsKey($Matches.path) -or $present.Contains($Matches.path)) {
            throw 'Invalid source policy entry.'
        }
        $present.Add($Matches.path)
    }
    if ($present.Count) {
        $objects = @($present | ForEach-Object { "${Revision}:$_" })
        $raw = @(git "--git-dir=$GitDirectory" --no-pager show @objects 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy cannot be read.' }
        $values = @(Split-HealthHistoryJson ($raw -join "`n"))
        if ($values.Count -ne $present.Count) { throw 'Source policy blob/JSON cardinality disagrees.' }
        for ($index = 0; $index -lt $present.Count; $index++) { $texts[$present[$index]] = $values[$index] }
    }
    return @{ directory = $GitDirectory; revision = $Revision; texts = $texts }
}

function Get-SourcePolicyText {
    param(
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][string]$Path,
        [string]$GitDirectory,
        [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
        [scriptblock]$ReadApi,
        [string]$Repository = 'geevensingh/org-explorer'
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Source policy requires an exact authenticated revision.' }
    $snapshotVariable = Get-Variable -Name CiSourcePolicySnapshot -Scope Script -ErrorAction SilentlyContinue
    if (!$ReadApi -and $null -ne $snapshotVariable -and $null -ne $snapshotVariable.Value) {
        $snapshot = $snapshotVariable.Value
        if ($snapshot.directory -ceq $GitDirectory -and $snapshot.revision -ceq $Revision -and
            $snapshot.texts.ContainsKey($Path)) { return $snapshot.texts[$Path] }
    }
    $readContextVar = Get-Variable -Name HealthHistoryReadContext -Scope Script -ErrorAction SilentlyContinue
    $readContext = if ($null -ne $readContextVar) { $readContextVar.Value } else { $null }
    if ($ReadApi) {
        if ($null -ne $readContext -and $readContext.useLocalGit -and $Repository -ceq 'geevensingh/org-explorer') {
            $localDir = if ($GitDirectory) { $GitDirectory } else { $SourceDirectory }
            $commitKey = "$localDir|$Revision"
            $pathKey = "$commitKey|$Path"
            if ($readContext.localPolicyText.ContainsKey($pathKey)) {
                return $readContext.localPolicyText[$pathKey]
            }
            if (!$readContext.localCommitMissing.ContainsKey($commitKey)) {
                [string[]]$localGitArgs = if ($GitDirectory) { @("--git-dir=$GitDirectory") } else { @('-C', $SourceDirectory) }
                $entry = @(git @localGitArgs ls-tree "${Revision}^{commit}" -- $Path 2>$null)
                if ($LASTEXITCODE -eq 0) {
                    if (!$entry.Count) {
                        $readContext.localPolicyText[$pathKey] = $null
                        return $null
                    }
                    if ($entry.Count -ne 1 -or $entry[0] -cnotmatch '^100(644|755) blob [0-9a-f]{40}\t') {
                        throw 'Invalid source policy entry.'
                    }
                    $text = git @localGitArgs show "${Revision}:$Path" 2>$null
                    if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy cannot be read.' }
                    $joined = ($text -join "`n")
                    $readContext.localPolicyText[$pathKey] = $joined
                    return $joined
                }
                $readContext.localCommitMissing[$commitKey] = $true
                $global:LASTEXITCODE = 0
            }
        }
        $treeKey = "$Repository|$Revision"
        $tree = if ($null -ne $readContext -and $readContext.trees.ContainsKey($treeKey)) {
            $readContext.trees[$treeKey]
        } else {
            $fetchedTree = & $ReadApi "repos/$Repository/git/trees/$Revision`?recursive=1" $false
            if ($fetchedTree.truncated) { throw 'Truncated source tree cannot establish source policy.' }
            if ($null -ne $readContext) { $readContext.trees[$treeKey] = $fetchedTree }
            $fetchedTree
        }
        $entries = @($tree.tree | Where-Object path -CEQ $Path)
        if (!$entries.Count) { return $null }
        if ($entries.Count -ne 1 -or $entries[0].type -cne 'blob') { throw 'Invalid source policy entry.' }
        $blobKey = "$Repository|$($entries[0].sha)"
        if ($null -ne $readContext -and $readContext.blobs.ContainsKey($blobKey)) {
            return $readContext.blobs[$blobKey]
        }
        $blob = & $ReadApi "repos/$Repository/git/blobs/$($entries[0].sha)" $false
        if ($blob.encoding -cne 'base64') { throw 'Unsupported source policy encoding.' }
        $decoded = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($blob.content))
        if ($null -ne $readContext) { $readContext.blobs[$blobKey] = $decoded }
        return $decoded
    }
    [string[]]$gitArguments = if ($GitDirectory) { @("--git-dir=$GitDirectory") } else { @('-C', $SourceDirectory) }
    $entry = @(git @gitArguments ls-tree $Revision -- $Path 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy revision is unavailable.' }
    if (!$entry.Count) { return $null }
    $text = git @gitArguments show "${Revision}:$Path" 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy cannot be read.' }
    return ($text -join "`n")
}

function Get-TimingLane([string]$Lane) {
    if ($Lane -cmatch '(^|-)non-ui-performance$') { return 'non-ui-performance' }
    if ($Lane -cmatch '(^|-)ui-scale-prefix$') { return 'ui-scale-prefix' }
    if ($Lane -cmatch '(^|-)ui-scale-tail$') { return 'ui-scale-tail' }
    if ($Lane -cmatch '(^|-)ui-scale$') { return 'ui-scale' }
    return $Lane
}

function Get-ApprovedTimingPolicy(
    [ValidateSet('rich-scale-original-v1', 'ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$Version = 'ci-timing-v2') {
    return @{
        version = $Version
        prefixSafetySeconds = if ($Version -cne 'rich-scale-original-v1') { 900 } else { 660 }
        prefixWatchdogMinutes = if ($Version -cne 'rich-scale-original-v1') { 30 } else { 13 }
        tailSafetySeconds = 660
        richNoteGoalMs = 1000
        richNoteCeilingMs = if ($Version -cne 'rich-scale-original-v1') { 1500 } else { 1050 }
        richProfileGoalMs = 1000
        richProfileCeilingMs = if ($Version -cin @('ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) { 1500 } else { 1000 }
    }
}

function Get-ApprovedCoreTimingPolicy(
    [ValidateSet('core-original-v1', 'core-goal-safety-v2')][string]$Version = 'core-original-v1') {
    return @{ version = $Version; goalSeconds = 300
        safetySeconds = if ($Version -ceq 'core-goal-safety-v2') { 420 } else { 300 }
        watchdogMinutes = if ($Version -ceq 'core-goal-safety-v2') { 8 } else { 5 } }
}

function Get-ApprovedHighResolutionTimingPolicy(
    [ValidateSet('high-resolution-original-v1', 'high-resolution-headroom-v2')][string]$Version = 'high-resolution-original-v1') {
    return @{ version = $Version
        safetySeconds = if ($Version -ceq 'high-resolution-headroom-v2') { 1800 } else { 900 }
        watchdogMinutes = if ($Version -ceq 'high-resolution-headroom-v2') { 30 } else { 15 } }
}

function Get-ApprovedDesktopTimingPolicy(
    [ValidateSet('desktop-original-v1', 'high-resolution-original-v1', 'desktop-reading-safety-v2')]
    [string]$Version = 'desktop-reading-safety-v2') {
    return @{ version = $Version; safetySeconds = 900; watchdogMinutes = 15
        readingSafetySeconds = if ($Version -ceq 'desktop-reading-safety-v2') { 2000 } else { 900 }
        readingWatchdogMinutes = if ($Version -ceq 'desktop-reading-safety-v2') { 35 } else { 15 } }
}

function Get-DesktopPartitionTimingPolicy(
    [string]$PolicyVersion = 'desktop-reading-safety-v2',
    [string]$HighResolutionPolicyVersion = 'high-resolution-headroom-v2',
    [switch]$HighResolution, [string]$Partition) {
    $desktop = Get-ApprovedDesktopTimingPolicy $PolicyVersion
    $high = Get-ApprovedHighResolutionTimingPolicy $HighResolutionPolicyVersion
    $reading = $HighResolution -and $Partition -ceq 'reading'
    $safety = if ($reading) { $desktop.readingSafetySeconds } else { $desktop.safetySeconds }
    $watchdog = if ($reading) { $desktop.readingWatchdogMinutes } else { $desktop.watchdogMinutes }
    if ($HighResolution -and $high.safetySeconds -gt $safety) { return $high }
    $version = if ($HighResolution -and $PolicyVersion -ceq 'desktop-original-v1') {
        'high-resolution-original-v1'
    } else { $PolicyVersion }
    return @{ version = $version; safetySeconds = $safety; watchdogMinutes = $watchdog }
}

function Get-SourceTimingPolicyVersion([string]$Revision, [switch]$Hosted, [string]$GitDirectory,
    [switch]$Core, [switch]$Desktop, [switch]$HighResolution, [switch]$NoteTyping) {
    if ($Revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Timing policy requires an exact trusted source revision.' }
    if (([int]$Core.IsPresent + [int]$Desktop.IsPresent + [int]$HighResolution.IsPresent + [int]$NoteTyping.IsPresent) -gt 1) {
        throw 'Select only one timing-policy source.'
    }
    $path = if ($Core) { 'eng/core-timing-policy.json' } elseif ($Desktop) { 'eng/desktop-timing-policy.json' } `
        elseif ($HighResolution) { 'eng/high-resolution-timing-policy.json' } elseif ($NoteTyping) { 'eng/note-typing-policy.json' } else { 'eng/timing-policy.json' }
    $original = if ($Core) { 'core-original-v1' } elseif ($Desktop) { 'desktop-original-v1' } `
        elseif ($HighResolution) { 'high-resolution-original-v1' } elseif ($NoteTyping) { 'rich-note-original-v1' } else { 'rich-scale-original-v1' }
    $readApi = if ($Hosted) {
        { param($Endpoint, $Paginate) Invoke-HealthApi ($Endpoint -creplace '^repos/geevensingh/org-explorer/', '') }
    } else { $null }
    $text = Get-SourcePolicyText -Revision $Revision -Path $path -GitDirectory $GitDirectory -ReadApi $readApi
    if ($null -eq $text) { return $original }
    $policy = $text | ConvertFrom-Json -AsHashtable
    $approved = if ($Core) { @('core-goal-safety-v2') } elseif ($Desktop) { @('desktop-reading-safety-v2') } `
        elseif ($HighResolution) { @('high-resolution-headroom-v2') } elseif ($NoteTyping) { @('rich-note-continuous-v2') } else { @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5') }
    if ($policy.Count -ne 1 -or $policy.version -isnot [string] -or $policy.version -cnotin $approved) {
        throw 'Unknown or amended timing policy requires explicit approval and implementation.'
    }
    return $policy.version
}

function New-TimingExecutionRecord([string]$PerformanceDirectory, [string]$PrefixDirectory, [string]$TailDirectory,
    [string]$Revision, [string]$RunId, [string]$RunAttempt,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$ExpectedPolicyVersion = 'ci-timing-v2') {
    $record = @{
        schemaVersion = 2; recordType = 'verification-execution'; revision = $Revision; validation = 'success'
        runId = $RunId; runAttempt = $RunAttempt; policyVersion = $ExpectedPolicyVersion
        observedAt = [DateTimeOffset]::UtcNow.ToString('O'); unexpectedExecutions = $false; measurements = $null
        samples = @(); metrics = @{}; comparisonDiagnostics = @()
        verificationScope = 'one complete exact-candidate execution; never a three-to-five collection cohort'
    }
    function Add-Metric([string]$Name, $Value) {
        Assert-HealthNumber $Value $Name
        $record.metrics[$Name] = @{ count = 1; minimum = $Value; maximum = $Value; median = $Value; range = 0 }
    }
    $sample = @{ configuration = $null; rich = @{ seriesKey = $null } }
    foreach ($worker in @('prefix', 'tail')) {
        $directory = if ($worker -ceq 'prefix') { $PrefixDirectory } else { $TailDirectory }
        $validated = Get-UiScaleWorkerResult $directory $worker $Revision $RunId $RunAttempt -ExpectedPolicyVersion $ExpectedPolicyVersion
        $sample.rich[$worker] = @{ run = $validated.run
            report = $validated.report | ConvertTo-Json -Depth 30 | ConvertFrom-Json -AsHashtable -Depth 30 -DateKind String }
        Add-Metric "$worker-executionSeconds" $validated.report.executionSeconds
        $phase = if ($worker -ceq 'prefix') { 'background-export' } else { 'normal-executable' }
        $scenario = if ($worker -ceq 'prefix') { 'scale-mutation-save-prefix' } else { 'scale-mutation-delivery-tail' }
        $profile = Get-Content (Join-Path $validated.run "$scenario-ui-sqlite-rich-profile-latency-$phase.json") -Raw | ConvertFrom-Json
        Add-Metric "$worker-profile-p95-ms" $profile.p95Ms
    }
    $report = Get-Content (Join-Path $PerformanceDirectory 'result.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    Assert-ScaleCleanupDisposition $report $ExpectedPolicyVersion $PerformanceDirectory
    if ($report.revision -cne $Revision -or $report.expectedRevision -cne $Revision -or
        $report.runId -cne $RunId -or $report.runAttempt -cne $RunAttempt -or $report.outcome -cne 'success') {
        throw 'Timing comparison requires the same complete non-UI candidate/run/attempt.'
    }
    if ($report.Contains('configuration')) { $sample.configuration = $report.configuration }
    if ($report.Contains('cleanup')) { $sample.runnerReport = $report }
    Add-Metric executionSeconds $report.executionSeconds
    $sample.rich.handoff = Get-Content (Join-Path $sample.rich.prefix.run 'handoff\handoff.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    $sample.rich.receipt = Get-Content (Join-Path $sample.rich.tail.run 'handoff-received.json') -Raw | ConvertFrom-Json -AsHashtable -DateKind String
    foreach ($phase in @('normal-executable', 'background-export')) {
        $note = Get-Content (Join-Path $sample.rich.prefix.run "scale-mutation-save-prefix-ui-sqlite-note-latency-rich-$phase.json") -Raw | ConvertFrom-Json
        Add-Metric "prefix-$phase-localDurability-p95-ms" $note.localDurability.p95Ms
    }
    $log = Join-Path $PerformanceDirectory "$($report.runDirectory)\scale-measurements.log"
    $lines = @()
    if (Test-Path -LiteralPath $log) { $lines = @(Get-Content $log | Where-Object { $_.StartsWith('SCALE ORDINARY-PROFILE ') }) }
    if ($lines.Count -eq 1) {
        $profile = $lines[0].Substring('SCALE ORDINARY-PROFILE '.Length) | ConvertFrom-Json -AsHashtable
        $metric = Read-HealthLatency $profile 'profile-save' 21
        Add-Metric profile-p95-ms $metric.value
    } else { $record.comparisonDiagnostics += 'Non-UI profile timing unavailable; no substitute or zero was supplied.' }
    $record.samples = @($sample)
    return $record
}

function Set-TimingExecutionComparison($Record, $History) {
    $sample = $Record.samples[0]
    $sample.rich.seriesKey = $null
    if ($null -eq $sample.configuration) { throw 'Resolved non-UI comparison configuration is unavailable.' }
    $sample.rich.seriesKey = Get-RichCohortSeriesKey $sample $Record.policyVersion
    $reference = $null
    $Record.knownSeriousCohorts = @()
    if ($History -and @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'timing-reference' }).Count) {
        if (!$History.Contains('mainOrder')) { Set-TimingMainContext $History }
        $candidate = if ($History.mainOrder.ContainsKey($Record.revision)) { $Record.revision } else { $null }
        $reference = Get-TimingCanonicalReference $History $sample.rich.seriesKey $candidate
        foreach ($cohort in @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
            $_.policyVersion -ceq $Record.policyVersion -and $_.revision -ceq $Record.revision -and
            $_.samples.Count -eq 5 -and $_.validation -ceq 'success' -and
            (Get-TimingCohortKey $_) -ceq $sample.rich.seriesKey
        })) {
            $copy = $cohort | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable -Depth 40 -DateKind String
            $pinned = Get-TimingPinnedReference $copy $History
            Set-TimingPolicyEvaluation $copy $pinned $History.tip -PolicyVersion $Record.policyVersion
            if (@($copy.timingEvaluation.metrics.Values | Where-Object { $_.Contains('seriousRegression') -and $_.seriousRegression }).Count) {
                $Record.knownSeriousCohorts += @{ cohortId = $copy.cohortId; evidenceUrl = $copy.samples[0].evidence.url
                    referenceRevision = $pinned.revision }
            }
        }
    }
    Set-TimingPolicyEvaluation $Record $reference $(if ($History) { $History.tip } else { $null }) -PolicyVersion $Record.policyVersion
    if ($Record.knownSeriousCohorts.Count) { $Record.timingEvaluation.blocking = $true; $Record.timingEvaluation.health = 'red' }
}

function Set-TimingPolicyPreview($Record, $History,
    [ValidateSet('ci-timing-preview-v1', 'ci-timing-preview-v2', 'ci-timing-preview-v3')][string]$PolicyVersion = 'ci-timing-preview-v2',
    $PinnedReference = $null, [switch]$Active) {
    $richNoteCeiling = if ($PolicyVersion -ceq 'ci-timing-preview-v1') { 1050 } else { 1500 }
    $richProfileCeiling = if ($PolicyVersion -ceq 'ci-timing-preview-v3') { 1500 } else { 1000 }
    $prefixWatchdog = if ($PolicyVersion -ceq 'ci-timing-preview-v1') { 17 } else { 30 }
    $approval = if ($PolicyVersion -ceq 'ci-timing-preview-v1') { 'pending' } else { 'approved' }
    if ($Record.recordType -cne 'performance-cohort' -and !($Active -and $Record.recordType -ceq 'verification-execution')) {
        $metrics = @{}
        if ($Record.measurements) {
            $metrics.executionSeconds = @{
                health = if ($Record.validation -ceq 'success') { 'unbaselined' } else { 'inconclusive' }
                median = $Record.measurements.executionSeconds; range = $null; count = 1; reference = $null
                reason = 'A single lane execution is not an independent three-to-five reference cohort.'
            }
            foreach ($metric in $Record.measurements.metrics) {
                $richNote = (Get-TimingLane $Record.lane) -cin @('ui-scale-prefix', 'ui-scale') -and
                    $metric.name -cmatch '^note-durability-(normal-executable|background-export)$'
                $richProfile = $PolicyVersion -ceq 'ci-timing-preview-v3' -and
                    (Get-TimingLane $Record.lane) -cin @('ui-scale-prefix', 'ui-scale-tail', 'ui-scale') -and
                    $metric.name -cmatch '^profile-save-(normal-executable|background-export)$'
                $goal = if ($richNote) { 1000 } elseif ($metric.Contains('goalMs')) { $metric.goalMs } else { $null }
                $budget = if ($richNote) { $richNoteCeiling } elseif ($metric.Contains('budgetMs') -and
                    (!$metric.Contains('budgetEnforced') -or $metric.budgetEnforced)) { $metric.budgetMs } else { $null }
                if ($Active -and !$richNote) {
                    $goal = if ($richProfile) { 1000 } else { $null }
                    $budget = if ($richProfile) { $richProfileCeiling }
                        elseif ($metric.name -cmatch '^(profile-save|note-durability)(-|$)') { 1000 } else { $null }
                }
                $metrics[$metric.name] = @{
                    health = 'unbaselined'; median = $metric.value; range = $null; count = 1; reference = $null
                    relativeHealth = 'unbaselined'
                    reason = 'No independent compatible cohort for this metric.'
                }
                if ($null -ne $goal) {
                    $metrics[$metric.name].goal = $goal
                    $metrics[$metric.name].goalMet = $metric.value -le $goal
                    if ($metric.value -gt $goal) {
                        $metrics[$metric.name].health = 'yellow'
                        $metrics[$metric.name].reason = "Policy${goal}ms goal missed; relative comparison remains unbaselined."
                    }
                }
                if ($metric.Contains('budgetMs')) { $metrics[$metric.name].originalLimit = $metric.budgetMs }
                if ($null -ne $budget) {
                    $metrics[$metric.name].limit = $budget
                    $metrics[$metric.name].hardLimit = $budget
                    $metrics[$metric.name].headroom = $budget - $metric.value
                    $metrics[$metric.name].absoluteRequirement = if ($metric.value -le $budget) { 'satisfied' } else { 'violated' }
                }
                if ($null -ne $budget -and $metric.value -gt $budget) {
                    $metrics[$metric.name].health = 'red'
                    $metrics[$metric.name].reason = "Policy${budget}ms absolute ceiling violated; original validation remains unchanged."
                }
            }
        }
        $Record.policyPreview = @{
            version = $PolicyVersion; mode = 'observation'; approval = $approval
            prefixSafetySeconds = 900; prefixWatchdogMinutes = $prefixWatchdog
            practicalFloors = if ($PolicyVersion -cne 'ci-timing-preview-v1') {
                @{ medianIncreasePercent = 20; productLatencyIncreaseMs = 100; durationIncreaseSeconds = 30 }
            } else { $null }
            blocking = $false; promotion = 'disabled'; currentValidation = $Record.validation
            historySnapshot = if ($History) { $History.tip } else { $null }
            metrics = $metrics; additionalSamples = @(); eligibility = 'pending'
        }
        return
    }
    $key = Get-TimingCohortKey $Record
    $reference = $null
    if ($Active) {
        if ($PinnedReference -and $key -and $PinnedReference.revision -cne $Record.revision -and
            $PinnedReference.validation -ceq 'success' -and $PinnedReference.authority -ceq 'trusted-main-push' -and
            (Get-TimingCohortKey $PinnedReference) -ceq $key) {
            $reference = $PinnedReference
        }
    } elseif ($History -and $key) {
        $references = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
            $_.schemaVersion -eq $Record.schemaVersion -and $_.validation -ceq 'success' -and
            $_.authority -ceq 'trusted-main-push' -and $_.revision -cne $Record.revision -and
            [DateTimeOffset]$_.observedAt -le [DateTimeOffset]$Record.observedAt -and
            (Get-TimingCohortKey $_) -ceq $key
        } | Sort-Object @{ Expression = { [DateTimeOffset]$_.observedAt }; Descending = $true })
        if ($references.Count) { $reference = $references[0] }
    }
    $metrics = @{}
    $inconsistent = $false
    $widerRange = $false
    $lowHeadroom = $false
    $serious = $false
    foreach ($name in $Record.metrics.Keys) {
        $metric = $Record.metrics[$name]
        $gateable = $name -cin @('executionSeconds', 'prefix-executionSeconds', 'tail-executionSeconds',
            'profile-p95-ms', 'prefix-profile-p95-ms', 'tail-profile-p95-ms') -or
            $name -cmatch '^prefix-.*-localDurability-p95-ms$'
        $preview = @{
            health = 'unbaselined'; median = $metric.median; range = $metric.range
            count = $metric.count; reference = $null; seriousRegression = $false; lowHeadroom = $false
            deltaAbsolute = $null; deltaPercent = $null; practicalSignificance = $null
            relativeRule = if ($gateable) { 'proposed-gate; not activated' } else { 'informational' }
            reason = 'No complete compatible non-self reference cohort; no green comparison.'
        }
        if ($reference -and $reference.metrics.ContainsKey($name)) {
            $prior = $reference.metrics[$name]
            $preview.deltaAbsolute = $metric.median - $prior.median
            if ($prior.median -gt 0) { $preview.deltaPercent = 100 * $preview.deltaAbsolute / $prior.median }
            $preview.reference = @{
                revision = $reference.revision; cohortId = $reference.cohortId
                median = $prior.median; minimum = $prior.minimum; maximum = $prior.maximum
                range = $prior.range; count = $prior.count
                ageSeconds = ([DateTimeOffset]$Record.observedAt - [DateTimeOffset]$reference.observedAt).TotalSeconds
                kind = 'proposal-reference-observation; not canonical'
            }
            $completeTiming = $Record.validation -ceq 'success'
            if (!$Active -and !$completeTiming -and $name -ceq 'prefix-executionSeconds' -and $Record.schemaVersion -eq 2) {
                $plan = Get-UiScalePlan
                $completeTiming = !@($Record.samples | Where-Object {
                    $report = $_.rich.prefix.report
                    !$report -or $report.observedOutcome -cne 'success' -or $report.phase -cne 'finished' -or
                    $report.outcome -cnotin @('success', 'timed_out') -or
                    $report.diagnosticOnly -or $report.trackedChanges -or $report.untrackedChanges -or
                    $report.executionSeconds -gt 900 -or
                    (@($report.completedPhases) -join "`n") -cne (@($plan.phases.prefix) -join "`n") -or
                    (@($report.requiredScenarios) -join "`n") -cne (@($plan.workers.prefix) -join "`n") -or
                    (@($report.steps.name) -join "`n") -cne (@('restore-app', 'restore-tests', 'build-app', 'display-prerequisite', 'ui-scale') -join "`n") -or
                    @($report.steps | Where-Object { $_.exitCode -ne 0 }).Count
                }).Count
            }
            if (!$completeTiming -or
                $metric.count -ne $Record.samples.Count -or $prior.count -ne $reference.samples.Count) {
                $preview.health = 'inconclusive'
                $preview.reason = 'Failed/incomplete verification or missing measurements cannot supply a complete comparison.'
            } elseif ($prior.range -eq 0) {
                $preview.health = 'inconclusive'
                $preview.reason = 'Zero observed reference range cannot establish a calibrated noise floor.'
            } elseif ($PolicyVersion -cne 'ci-timing-preview-v1' -and $gateable -and $prior.median -le 0) {
                $preview.health = 'inconclusive'
                $preview.reason = 'Reference median is zero; practical percentage significance is unavailable.'
            } else {
                $variable = $metric.range -gt $prior.range
                $widerRange = $widerRange -or $variable
                $warning = $variable -or $metric.maximum -gt $prior.maximum
                $preview.health = if ($warning) { 'yellow' } else { 'green' }
                $preview.reason = if ($warning) { 'Outside the observed reference envelope or wider observed range; not a proven regression.' }
                    else { 'Within the observed reference envelope and variability; not a calibrated probability.' }
                $durationMetric = $name -cin @('executionSeconds', 'prefix-executionSeconds', 'tail-executionSeconds')
                $absoluteFloor = if ($durationMetric) { 30 } else { 100 }
                $practical = $PolicyVersion -ceq 'ci-timing-preview-v1' -or
                    ($null -ne $preview.deltaPercent -and $preview.deltaPercent -ge 20 -and $preview.deltaAbsolute -ge $absoluteFloor)
                if ($gateable -and $PolicyVersion -cne 'ci-timing-preview-v1') { $preview.practicalSignificance = $practical }
                if ($gateable -and $practical -and $Record.validation -ceq 'success' -and $Record.samples.Count -eq 5 -and
                    !$variable -and $metric.minimum -gt ($prior.maximum + $prior.range) -and
                    $metric.median - $prior.median -gt $prior.range) {
                    $preview.health = 'red'; $preview.seriousRegression = $true
                    $preview.reason = 'All five complete measurements exceed the reference maximum by more than its full observed range, with no wider candidate range and all applicable practical floors met.'
                    $serious = $true
                }
                $inconsistent = $inconsistent -or $variable -or $warning
            }
        }
        $preview.relativeHealth = $preview.health
        $richNote = $name -cmatch '^prefix-.*-localDurability-p95-ms$'
        $richProfile = $PolicyVersion -ceq 'ci-timing-preview-v3' -and $name -cmatch '^(prefix|tail)-profile-p95-ms$'
        $hardLimit = if ($richProfile) { $richProfileCeiling }
            elseif ($name -ceq 'profile-p95-ms' -or $name -cmatch '^(prefix|tail)-profile-p95-ms$') { 1000 }
            elseif ($richNote) { $richNoteCeiling } else { $null }
        $executionLimit = if ($name -cin @('executionSeconds', 'tail-executionSeconds')) { 660 }
            elseif ($name -ceq 'prefix-executionSeconds') { 900 } else { $null }
        $limit = if ($null -ne $hardLimit) { $hardLimit } else { $executionLimit }
        if ($null -ne $limit) {
            $preview.headroom = $limit - $metric.maximum
            $preview.limit = $limit
            $headroomRange = if ($preview.reference) { $preview.reference.range } else { $metric.range }
            if ($Record.validation -ceq 'success' -and $preview.headroom -le $headroomRange) {
                $preview.lowHeadroom = $true
                $lowHeadroom = $true
                if ($preview.health -cne 'red') { $preview.health = 'yellow' }
                $preview.reason = if ($preview.reference) {
                    'Remaining headroom is no larger than one full observed reference range.'
                } else { 'The observed bootstrap range spans remaining headroom; relative comparison remains unbaselined.' }
                $inconsistent = $true
            }
            if ($Active -and $null -ne $executionLimit -and $metric.maximum -gt $executionLimit) {
                $preview.health = 'red'
                $preview.reason = 'An individual whole execution exceeds its approved safety limit.'
            }
        }
        if ($null -ne $hardLimit) {
            $preview.hardLimit = $hardLimit
            $preview.headroom = $hardLimit - $metric.maximum
            $preview.absoluteRequirement = if ($metric.maximum -le $hardLimit) { 'satisfied' } else { 'violated' }
            if ($metric.maximum -gt $hardLimit) {
                $preview.health = 'red'; $preview.seriousRegression = $false
                $preview.reason = 'An individual policy absolute ceiling is violated; original validation and raw evidence remain unchanged.'
            }
            if ($richNote -or $richProfile) {
                $preview.goal = 1000; $preview.goalMet = $metric.maximum -le 1000
            }
            if (($richNote -or $richProfile) -and $metric.maximum -gt 1000 -and $metric.maximum -le $hardLimit -and $preview.health -cne 'red') {
                $preview.health = 'yellow'
                $preview.reason = "Policy1000ms goal missed within${hardLimit}ms absolute ceiling; relative comparison remains " + $preview.relativeHealth + '.'
            }
        }
        $metrics[$name] = $preview
    }
    $Record.policyPreview = @{
        version = $PolicyVersion; mode = 'observation'; approval = $approval
        prefixSafetySeconds = 900; prefixWatchdogMinutes = $prefixWatchdog
        practicalFloors = if ($PolicyVersion -cne 'ci-timing-preview-v1') {
            @{ medianIncreasePercent = 20; productLatencyIncreaseMs = 100; durationIncreaseSeconds = 30 }
        } else { $null }
        blocking = $false; promotion = 'disabled'; currentValidation = $Record.validation
        historySnapshot = if ($History) { $History.tip } else { $null }
        metrics = $metrics; additionalSamples = @(); eligibility = 'pending'
    }
    if ($Record.validation -ceq 'success' -and $key -and !$Record.unexpectedExecutions -and $inconsistent -and $Record.samples.Count -eq 3) {
        $Record.policyPreview.additionalSamples = @(4, 5)
        $Record.policyPreview.eligibility = 'extend-proposed; no dispatch authorized'
    }
    if ($serious) { $Record.policyPreview.eligibility = 'rejected-proposed-relative; current gates unchanged' }
    elseif ($Record.samples.Count -eq 5 -and ($widerRange -or $lowHeadroom)) { $Record.policyPreview.eligibility = 'inconclusive' }
    if ($Record.validation -cne 'success') { $Record.policyPreview.eligibility = 'rejected-current-validation' }
}

function Set-TimingPolicyEvaluation($Record, $PinnedReference = $null, [string]$HistoryTip = $null,
    [ValidateSet('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')][string]$PolicyVersion = 'ci-timing-v2') {
    if ($Record.recordType -cin @('performance-cohort', 'verification-execution')) {
        foreach ($entry in @($Record.metrics.GetEnumerator())) {
            $metric = $entry.Value
            foreach ($field in @('median', 'minimum', 'maximum', 'range', 'count')) {
                Assert-HealthNumber $metric[$field] "candidate $($entry.Key).$field"
            }
        }
        if ($PinnedReference) {
            if ($PinnedReference.policyVersion -cne $PolicyVersion -or
                $PinnedReference.samples.Count -notin @(3, 5)) {
                throw 'Pinned reference is not an eligible approved-policy cohort.'
            }
            foreach ($entry in @($PinnedReference.metrics.GetEnumerator())) {
                foreach ($field in @('median', 'minimum', 'maximum', 'range', 'count')) {
                    Assert-HealthNumber $entry.Value[$field] "reference $($entry.Key).$field"
                }
            }
        }
    }
    $previousPreview = if ($Record.Contains('policyPreview')) { $Record.policyPreview } else { $null }
    $previewVersion = if ($PolicyVersion -cin @('ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5')) { 'ci-timing-preview-v3' } else { 'ci-timing-preview-v2' }
    Set-TimingPolicyPreview $Record $null $previewVersion -PinnedReference $PinnedReference -Active
    $evaluation = $Record.policyPreview
    if ($null -ne $previousPreview) { $Record.policyPreview = $previousPreview } else { $Record.Remove('policyPreview') }
    $evaluation.version = $PolicyVersion; $evaluation.mode = 'enforced'; $evaluation.approval = 'approved'
    $evaluation.historySnapshot = $HistoryTip
    $evaluation.promotion = 'external; never a release prerequisite'
    $evaluation.validationBlocking = $Record.validation -cne 'success'
    if ($Record.recordType -cne 'performance-cohort' -and $Record.measurements) {
        $duration = $evaluation.metrics.executionSeconds
        $lane = Get-TimingLane $Record.lane
        $corePolicy = if ($lane -ceq 'core') { Get-ApprovedCoreTimingPolicy $(if ($Record.originalPolicy) { $Record.originalPolicy } else { 'core-original-v1' }) } else { $null }
        $limit = if ($lane -ceq 'core') { $corePolicy.safetySeconds }
            elseif ($lane -cmatch '^high-resolution-' -and $Record.originalPolicy -ceq 'high-resolution-headroom-v2') {
                (Get-ApprovedHighResolutionTimingPolicy $Record.originalPolicy).safetySeconds
            }
            elseif ($lane -cmatch '^(desktop-|high-resolution-)') {
                $desktopPolicy = Get-ApprovedDesktopTimingPolicy $(if ($Record.originalPolicy) { $Record.originalPolicy } else { 'desktop-original-v1' })
                if ($lane -ceq 'high-resolution-reading') { $desktopPolicy.readingSafetySeconds } else { $desktopPolicy.safetySeconds }
            }
            elseif ($lane -ceq 'ui-scale-prefix') { 900 }
            elseif ($lane -cin @('filesystem', 'non-ui-performance', 'ui-scale-tail')) { 660 } else { $null }
        if ($null -ne $limit) {
            $duration.limit = $limit; $duration.headroom = $limit - $duration.median
            if ($duration.median -gt $limit) {
                $duration.health = 'red'; $duration.reason = 'Whole execution exceeds its effective safety limit.'
            } elseif ($lane -ceq 'core') {
                $duration.goal = $corePolicy.goalSeconds
                $duration.goalMet = $duration.median -le $duration.goal
                if (!$duration.goalMet -and $duration.health -cne 'red') {
                    $duration.health = 'yellow'; $duration.reason = 'Core execution completed within safety but exceeded its 300-second goal.'
                }
            }
        }
    }
    $red = @($evaluation.metrics.Values | Where-Object { $_.health -ceq 'red' }).Count -gt 0
    $yellow = @($evaluation.metrics.Values | Where-Object { $_.health -ceq 'yellow' }).Count -gt 0
    $evaluation.health = if ($red) { 'red' } elseif ($yellow) { 'yellow' }
        elseif ($evaluation.validationBlocking) { 'inconclusive' }
        elseif (!$evaluation.metrics.Count -or @($evaluation.metrics.Values | Where-Object { $_.health -cne 'green' }).Count) { 'unbaselined' } else { 'green' }
    $evaluation.blocking = $evaluation.validationBlocking -or $red
    $configurationUncertain = $Record.recordType -cin @('performance-cohort', 'verification-execution') -and
        !(Get-TimingCohortKey $Record)
    if ($Record.recordType -cin @('lane-health', 'lane-observation') -and
        $Record.selector -clike '--ui-scale-*' -and $null -eq $Record.seriesKey) { $configurationUncertain = $true }
    if ($configurationUncertain -and $evaluation.health -cnotin @('red', 'yellow')) {
        $evaluation.health = 'inconclusive'
    }
    $relativeUncertain = @($evaluation.metrics.Values | Where-Object {
        $_.Contains('relativeRule') -and $_.relativeRule -cne 'informational' -and $_.relativeHealth -ceq 'inconclusive'
    }).Count -gt 0
    if ($Record.recordType -ceq 'performance-cohort' -and !$evaluation.blocking -and !$relativeUncertain -and
        (Get-TimingCohortKey $Record) -and $Record.samples.Count -eq 3 -and $yellow) {
        $evaluation.additionalSamples = @(4, 5)
    }
    $evaluation.eligibility = if ($evaluation.blocking) { 'rejected' }
        elseif ($relativeUncertain -or $configurationUncertain) { 'inconclusive' }
        elseif ($evaluation.additionalSamples.Count) { 'extend' }
        elseif ($evaluation.eligibility -ceq 'inconclusive') { 'inconclusive' } else { 'eligible' }
    if (!$evaluation.blocking -and $Record.Contains('sourcePolicyCompatible') -and !$Record.sourcePolicyCompatible) {
        $evaluation.eligibility = 'inconclusive'; $evaluation.additionalSamples = @()
    }
    foreach ($metric in $evaluation.metrics.Values) {
        if ($metric.Contains('relativeRule') -and $metric.relativeRule -cne 'informational') { $metric.relativeRule = 'approved-gate' }
        if ($metric.reference) { $metric.reference.kind = 'pinned-eligible-reference' }
    }
    $Record.timingEvaluation = $evaluation
}

function Format-TimingPolicyEvaluation($Evaluation) {
    $text = Format-TimingPolicyPreview $Evaluation
    $text = $text.Replace('### Timing policy preview', '### Active timing policy')
    $text = $text.Replace('OBSERVATION ONLY; numerical policy approved; activation pending. No new gate or canonical promotion.',
        'APPROVED AND ENFORCED. Reference selection/promotion remains independent.')
    $text = $text.Replace('These are separate limits, not current activation.', 'Watchdog allowance is not accepting execution time.')
    $text = $text.Replace('preview blocking: **false**', "gate blocking: **$($Evaluation.blocking)**")
    return $text + "`nTiming health: **$($Evaluation.health)**. Measurement overhead is included; unknown overhead remains unquantified, never subtracted."
}

function Get-TimingCohortKey($Record) {
    $key = $null
    foreach ($sample in $Record.samples) {
        $value = if ($Record.schemaVersion -eq 2) { $sample.rich.seriesKey } else { $sample.seriesKey }
        if ($value -isnot [string] -or $value -cnotmatch '^[0-9a-f]{64}$') { return $null }
        if ($null -ne $key -and $key -cne $value) { return $null }
        $key = $value
    }
    return $key
}

function Format-TimingPolicyPreview($Preview) {
    $approval = if ($Preview.approval -ceq 'approved') { 'numerical policy approved; activation pending' } else { 'approval pending' }
    $lines = @('', '### Timing policy preview', '',
        "``$($Preview.version)``; OBSERVATION ONLY; $approval. No new gate or canonical promotion.",
        "Policy prefix safety: $($Preview.prefixSafetySeconds)s; watchdog: $($Preview.prefixWatchdogMinutes)min. These are separate limits, not current activation.",
        "Current validation remains **$($Preview.currentValidation)**; preview blocking: **false**.",
        'Release never waits for a reference. Fixture previews are not hosted timing acceptance.',
        '', '| Metric | Health | Median | Range | Reference envelope | Headroom | Reason |',
        '|---|---|---:|---:|---|---:|---|')
    foreach ($name in @($Preview.metrics.Keys | Sort-Object)) {
        $metric = $Preview.metrics[$name]
        $reference = if ($metric.reference) {
            "``$($metric.reference.revision)``; $($metric.reference.minimum)-$($metric.reference.maximum); age $($metric.reference.ageSeconds)s"
        } else { 'unavailable' }
        $range = if ($null -ne $metric.range) { $metric.range } else { 'unavailable' }
        $headroom = if ($metric.Contains('headroom')) { "$($metric.headroom) (limit $($metric.limit))" } else { 'unavailable' }
        $label = [Net.WebUtility]::HtmlEncode($name).Replace('|', '&#124;')
        $reason = [Net.WebUtility]::HtmlEncode($metric.reason).Replace('|', '&#124;')
        $lines += "| $label | $($metric.health) | $($metric.median) | $range | $reference | $headroom | $reason |"
    }
    if ($Preview.practicalFloors) {
        $lines += 'Selected serious-relative gates also require BOTH median increase >=20% and >=100ms product latency or >=30s whole execution, inclusive. Missing/zero reference median cannot establish percentage significance.'
    }
    return $lines -join "`n"
}

function Get-ApprovedCiAcceptancePolicy([string]$Version) {
    switch -CaseSensitive ($Version) {
        'ci-retry-v1' {
            return @{
                version = 'ci-retry-v1'
                tier = 'lower-tier-ci'
                receiptSchemaVersion = 1
                selectionSchemaVersion = 1
                coreSelector = 'all'
                coreSelectionId = 'core-all-v1'
                filesystemSelector = 'Category!=Performance'
                higherTierGraphSelector = $null
                higherTierGraphSelectionId = $null
                higherTierGraphTests = @()
            }
        }
        'ci-two-tier-v2' {
            return @{
                version = 'ci-two-tier-v2'
                tier = 'lower-tier-ci'
                receiptSchemaVersion = 2
                selectionSchemaVersion = 2
                coreSelector = $LowerTierCoreFilter
                coreSelectionId = 'lower-tier-core-v1'
                filesystemSelector = 'Category!=Performance'
                higherTierGraphSelector = $HigherTierGraphFilter
                higherTierGraphSelectionId = 'higher-tier-graph-v1'
                higherTierGraphTests = @($HigherTierGraphTests)
            }
        }
        default { throw 'Unknown source CI acceptance contract.' }
    }
}

function Get-SourceCiAcceptanceVersion {
    param(
        [Parameter(Mandatory)][string]$Revision,
        [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
        [string]$GitDirectory,
        [switch]$Hosted,
        [scriptblock]$ReadApi,
        [string]$Repository = 'geevensingh/org-explorer'
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Cannot authenticate candidate source revision for CI acceptance.' }
    if ($Hosted -and !$ReadApi) {
        $ReadApi = { param($Endpoint, $Paginate) Invoke-HealthApi ($Endpoint -creplace "^repos/$Repository/", '') }
    }
    $text = Get-SourcePolicyText -Revision $Revision -Path 'eng/ci-acceptance-policy.json' `
        -GitDirectory $GitDirectory -SourceDirectory $SourceDirectory -ReadApi $ReadApi -Repository $Repository
    if ($null -eq $text) { return $null }
    $policy = $text | ConvertFrom-Json -AsHashtable
    if ($policy.Count -ne 1 -or $policy.version -isnot [string] -or
        $policy.version -cnotin @('ci-retry-v1', 'ci-two-tier-v2')) {
        throw 'Unknown source CI acceptance contract.'
    }
    return $policy.version
}

function Get-SourceCoreSelector([AllowNull()][AllowEmptyString()][string]$AcceptanceVersion) {
    if ([string]::IsNullOrEmpty($AcceptanceVersion)) { return 'all' }
    return (Get-ApprovedCiAcceptancePolicy $AcceptanceVersion).coreSelector
}

function Get-LowerTierWorkerSelection([Parameter(Mandatory)][string]$PolicyVersion, [Parameter(Mandatory)][string]$Worker) {
    $policy = Get-ApprovedCiAcceptancePolicy $PolicyVersion
    switch -CaseSensitive ($Worker) {
        'core' { return $policy.coreSelector }
        'filesystem' { return $policy.filesystemSelector }
        'desktop-people' { return 'desktop-people' }
        'desktop-workspace' { return 'desktop-workspace' }
        'high-resolution-reading' { return 'high-resolution-reading' }
        'high-resolution-context' { return 'high-resolution-context' }
        default { throw "Unsupported lower-tier CI worker: $Worker." }
    }
}

function Read-TierTrxResults([Parameter(Mandatory)][string]$Directory, [string]$Label = 'TRX') {
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter '*.trx' -File)
    if ($files.Count -ne 1) { throw "Expected exactly one fresh $Label TRX result." }
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($files[0].FullName, $settings)
    try { $xml = [xml]::new(); $xml.Load($reader) } finally { $reader.Dispose() }
    $testRun = $xml.DocumentElement
    if ($null -eq $testRun -or $testRun.LocalName -cne 'TestRun') { throw "Invalid $Label TRX document." }
    $summaryNode = $testRun.SelectSingleNode('*[local-name()="ResultSummary"]')
    $countersNode = if ($summaryNode) { $summaryNode.SelectSingleNode('*[local-name()="Counters"]') } else { $null }
    if ($null -eq $summaryNode -or $null -eq $countersNode) { throw "Missing $Label TRX summary or counters." }
    $counters = @{}
    foreach ($name in @('total', 'executed', 'passed', 'failed', 'notExecuted')) {
        $text = $countersNode.GetAttribute($name)
        if ($text -cnotmatch '^(0|[1-9][0-9]*)\z') { throw "Invalid $Label TRX counter: $name." }
        $counters[$name] = [long]$text
    }
    $resultNodes = @($testRun.SelectNodes('*[local-name()="Results"]/*[local-name()="UnitTestResult"]'))
    $results = @($resultNodes | ForEach-Object {
        @{ testName = $_.GetAttribute('testName'); outcome = $_.GetAttribute('outcome') }
    })
    return @{
        file = $files[0].FullName
        summary = $summaryNode.GetAttribute('outcome')
        counters = $counters
        results = $results
    }
}

function Assert-LowerTierCoreTrxExclusion([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$ExpectedSelector) {
    if ($ExpectedSelector -cne $LowerTierCoreFilter) { return }
    $trx = Read-TierTrxResults -Directory $Directory -Label 'lower-tier core'
    foreach ($result in $trx.results) {
        if ($HigherTierGraphTests -ccontains $result.testName) {
            throw "Lower-tier core TRX executed a higher-tier graph test: $($result.testName)"
        }
    }
}

function Assert-LowerTierCoreTrxResults([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$ExpectedSelector) {
    $trx = Read-TierTrxResults -Directory $Directory -Label 'lower-tier core'
    $c = $trx.counters
    if ($trx.summary -cne 'Completed' -or $c.total -le 0 -or
        $c.executed -ne $c.total -or $c.passed -ne $c.total -or
        $c.failed -ne 0 -or $c.notExecuted -ne 0 -or
        $trx.results.Count -ne $c.total -or
        @($trx.results | Where-Object { $_.outcome -cne 'Passed' }).Count -ne 0) {
        throw 'Lower-tier core execution was failed, skipped, missing or incomplete.'
    }
    Assert-LowerTierCoreTrxExclusion -Directory $Directory -ExpectedSelector $ExpectedSelector
}
