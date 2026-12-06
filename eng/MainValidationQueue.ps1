$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

foreach ($_dep in @('FilesystemHealth.ps1', 'TimingReferences.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($script:OrgExplorerLoadedScripts[$_dep] -cne $_depPath) { . $_depPath }
}

$MainValidationQueueVersion = 'main-validation-queue-v1'
$MainValidationQueueDefaultMainCapacity = 32
$MainValidationQueueDefaultDiagnosticCapacity = 8
$MainValidationQueueDefaultStaleMinutes = 240

function Get-MainValidationQueuePath([Collections.IDictionary]$Record) {
    switch -CaseSensitive ($Record.recordType) {
        'main-validation-queue-enqueue' { return "validation-queue/enqueues/$($Record.entryKind)/$($Record.entryId).json" }
        'main-validation-queue-claim' { return "validation-queue/claims/$($Record.claimSeq).json" }
        'main-validation-queue-release' { return "validation-queue/releases/$($Record.claimSeq).json" }
        'main-validation-queue-incident' { return "validation-queue/incidents/$($Record.incidentId).json" }
        default { throw "Unsupported Main validation queue recordType: $($Record.recordType)." }
    }
}

function Assert-MainValidationQueueEnqueue([Collections.IDictionary]$Record, [string]$Path) {
    if (($Record.schemaVersion -isnot [int] -and $Record.schemaVersion -isnot [long]) -or
        $Record.schemaVersion -ne 1 -or
        $Record.recordType -cne 'main-validation-queue-enqueue' -or
        $Record.queueVersion -cne $MainValidationQueueVersion -or
        $Record.repository -cne $FilesystemHealthRepository -or
        $Record.entryKind -cnotin @('main-push', 'diagnostic-nightly', 'diagnostic-manual') -or
        $Record.entryId -isnot [string] -or $Record.entryId -cnotmatch '^[a-z0-9][a-z0-9-]*\z' -or
        $Record.revision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.controllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.mainRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        [string]::IsNullOrWhiteSpace($Record.sourceBranch) -or
        $Record.triggerRunId -isnot [string] -or $Record.triggerRunId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.triggerRunAttempt -isnot [string] -or $Record.triggerRunAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        $Path -cne (Get-MainValidationQueuePath $Record)) {
        throw 'Malformed Main validation queue enqueue provenance.'
    }
    Assert-HealthDate $Record.enqueuedAt 'queue enqueue enqueuedAt'
    Assert-HealthNumber $Record.capacityLimit 'queue enqueue capacityLimit'
    Assert-HealthNumber $Record.backlogDepthAtEnqueue 'queue enqueue backlogDepthAtEnqueue'
    if ($Record.capacityLimit -le 0) { throw 'Queue enqueue capacityLimit must be positive.' }

    if ($Record.entryKind -ceq 'main-push') {
        if ($Record.authority -cne 'trusted-main-push' -or
            $Record.sourceBranch -cne 'main' -or
            $Record.triggerEvent -cnotin @('workflow_run', 'schedule') -or
            $Record.ciRunId -isnot [string] -or $Record.ciRunId -cnotmatch '^[1-9][0-9]*\z' -or
            $Record.ciRunAttempt -isnot [string] -or $Record.ciRunAttempt -cnotmatch '^[1-9][0-9]*\z' -or
            $Record.entryId -cne "$($Record.revision)-$($Record.ciRunId)-$($Record.ciRunAttempt)") {
            throw 'Main-push queue enqueue requires trusted-main-push authority, workflow_run or schedule trigger, main branch and exact lower-tier CI identity.'
        }
    } else {
        $expectedEvent = if ($Record.entryKind -ceq 'diagnostic-nightly') { 'schedule' } else { 'workflow_dispatch' }
        if ($Record.authority -cne 'trusted-controller-observation' -or
            $Record.triggerEvent -cne $expectedEvent -or
            $null -ne $Record.ciRunId -or $null -ne $Record.ciRunAttempt -or
            ($Record.entryKind -ceq 'diagnostic-nightly' -and $Record.sourceBranch -cne 'main') -or
            $Record.entryId -cne "$($Record.revision)-$($Record.triggerRunId)-$($Record.triggerRunAttempt)") {
            throw 'Diagnostic queue enqueue cannot acquire trusted-main-push authority or fabricate lower-tier CI provenance.'
        }
    }
}

function Assert-MainValidationQueueClaim([Collections.IDictionary]$Record, [string]$Path) {
    if (($Record.schemaVersion -isnot [int] -and $Record.schemaVersion -isnot [long]) -or
        $Record.schemaVersion -ne 1 -or
        $Record.recordType -cne 'main-validation-queue-claim' -or
        $Record.queueVersion -cne $MainValidationQueueVersion -or
        $Record.repository -cne $FilesystemHealthRepository -or
        ($Record.claimSeq -isnot [int] -and $Record.claimSeq -isnot [long]) -or $Record.claimSeq -le 0 -or
        $Record.entryKind -cnotin @('main-push', 'diagnostic-nightly', 'diagnostic-manual') -or
        $Record.entryId -isnot [string] -or $Record.entryId -cnotmatch '^[a-z0-9][a-z0-9-]*\z' -or
        $Record.enqueuePath -cne "validation-queue/enqueues/$($Record.entryKind)/$($Record.entryId).json" -or
        $Record.revision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.controllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        [string]::IsNullOrWhiteSpace($Record.sourceBranch) -or
        $Record.validationRunId -isnot [string] -or $Record.validationRunId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.validationRunAttempt -isnot [string] -or $Record.validationRunAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        $Path -cne (Get-MainValidationQueuePath $Record)) {
        throw 'Malformed Main validation queue claim provenance.'
    }
    Assert-HealthDate $Record.claimedAt 'queue claim claimedAt'
    Assert-HealthDate $Record.staleAfterAt 'queue claim staleAfterAt'
    if ([DateTimeOffset]$Record.staleAfterAt -le [DateTimeOffset]$Record.claimedAt) {
        throw 'Queue claim staleAfterAt must be later than claimedAt.'
    }

    if ($Record.entryKind -ceq 'main-push') {
        if ($Record.authority -cne 'trusted-main-push' -or
            $Record.sourceBranch -cne 'main' -or
            $Record.validationEvent -cnotin @('workflow_run', 'workflow_dispatch') -or
            $Record.ciRunId -isnot [string] -or $Record.ciRunId -cnotmatch '^[1-9][0-9]*\z' -or
            $Record.ciRunAttempt -isnot [string] -or $Record.ciRunAttempt -cnotmatch '^[1-9][0-9]*\z') {
            throw 'Main-push queue claim requires trusted-main-push authority, main branch and bound lower-tier CI identity.'
        }
    } else {
        $allowedEvents = if ($Record.entryKind -ceq 'diagnostic-nightly') { @('schedule', 'workflow_dispatch') } else { @('workflow_dispatch') }
        if ($Record.authority -cne 'trusted-controller-observation' -or
            $Record.validationEvent -cnotin $allowedEvents -or
            $null -ne $Record.ciRunId -or $null -ne $Record.ciRunAttempt -or
            ($Record.entryKind -ceq 'diagnostic-nightly' -and $Record.sourceBranch -cne 'main')) {
            throw 'Diagnostic queue claim cannot acquire trusted-main-push authority or lower-tier CI provenance.'
        }
    }
}

function Assert-MainValidationQueueRelease([Collections.IDictionary]$Record, [string]$Path) {
    $validDispositions = @(
        'qualified', 'diagnostic-passed', 'failed', 'blocked', 'incomplete',
        'cancelled', 'timed_out', 'stalled-reaped', 'skipped-already-observed'
    )
    if (($Record.schemaVersion -isnot [int] -and $Record.schemaVersion -isnot [long]) -or
        $Record.schemaVersion -ne 1 -or
        $Record.recordType -cne 'main-validation-queue-release' -or
        $Record.queueVersion -cne $MainValidationQueueVersion -or
        $Record.repository -cne $FilesystemHealthRepository -or
        ($Record.claimSeq -isnot [int] -and $Record.claimSeq -isnot [long]) -or $Record.claimSeq -le 0 -or
        $Record.entryKind -cnotin @('main-push', 'diagnostic-nightly', 'diagnostic-manual') -or
        $Record.entryId -isnot [string] -or $Record.entryId -cnotmatch '^[a-z0-9][a-z0-9-]*\z' -or
        $Record.revision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.validationRunId -isnot [string] -or $Record.validationRunId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.validationRunAttempt -isnot [string] -or $Record.validationRunAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.releasedByRunId -isnot [string] -or $Record.releasedByRunId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.releasedByRunAttempt -isnot [string] -or $Record.releasedByRunAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.controllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.disposition -cnotin $validDispositions -or
        [string]::IsNullOrWhiteSpace($Record.reason) -or
        $Path -cne (Get-MainValidationQueuePath $Record)) {
        throw 'Malformed Main validation queue release provenance.'
    }
    Assert-HealthDate $Record.releasedAt 'queue release releasedAt'
    if ($Record.entryKind -ceq 'main-push') {
        if ($Record.authority -cnotin @('trusted-main-push', 'trusted-controller-observation') -or
            $Record.disposition -ceq 'diagnostic-passed') {
            throw 'Main-push queue release has invalid authority or diagnostic disposition.'
        }
    } else {
        if ($Record.authority -cne 'trusted-controller-observation' -or $Record.disposition -ceq 'qualified') {
            throw 'Diagnostic queue release cannot claim trusted-main-push authority or qualified disposition.'
        }
    }
}

function Assert-MainValidationQueueIncident([Collections.IDictionary]$Record, [string]$Path) {
    $validKinds = @('capacity-exceeded', 'admission-failed', 'claim-stalled', 'dispatch-failed', 'diagnostic-deferred')
    if (($Record.schemaVersion -isnot [int] -and $Record.schemaVersion -isnot [long]) -or
        $Record.schemaVersion -ne 1 -or
        $Record.recordType -cne 'main-validation-queue-incident' -or
        $Record.queueVersion -cne $MainValidationQueueVersion -or
        $Record.repository -cne $FilesystemHealthRepository -or
        $Record.authority -cne 'trusted-controller-observation' -or
        $Record.incidentId -isnot [string] -or $Record.incidentId -cnotmatch '^[a-z0-9][a-z0-9-]*\z' -or
        $Record.incidentKind -cnotin $validKinds -or
        $Record.entryKind -cnotin @('main-push', 'diagnostic-nightly', 'diagnostic-manual') -or
        $Record.controllerRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $Record.runId -isnot [string] -or $Record.runId -cnotmatch '^[1-9][0-9]*\z' -or
        $Record.runAttempt -isnot [string] -or $Record.runAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        [string]::IsNullOrWhiteSpace($Record.reason) -or
        $Path -cne (Get-MainValidationQueuePath $Record)) {
        throw 'Malformed Main validation queue incident provenance.'
    }
    if ($null -ne $Record.revision -and $Record.revision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Queue incident revision must be null or an exact 40-character SHA.'
    }
    Assert-HealthDate $Record.observedAt 'queue incident observedAt'
}

function Assert-MainValidationQueueHistory([Collections.IDictionary]$History) {
    $enqueues = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' })
    $claims = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' })
    $releases = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' })
    if (!$enqueues.Count -and !$claims.Count -and !$releases.Count) { return }

    $enqueueByPath = @{}
    foreach ($e in $enqueues) {
        $enqueueByPath[(Get-MainValidationQueuePath $e)] = $e
    }
    $claimBySeq = @{}
    foreach ($c in $claims) {
        $seq = [int]$c.claimSeq
        if ($claimBySeq.ContainsKey($seq)) { throw "Duplicate Main validation queue claim sequence: $seq." }
        if (!$enqueueByPath.ContainsKey($c.enqueuePath)) {
            throw "Queue claim #$seq references missing enqueue record: $($c.enqueuePath)."
        }
        $e = $enqueueByPath[$c.enqueuePath]
        if ($e.entryKind -cne $c.entryKind -or $e.entryId -cne $c.entryId -or
            $e.revision -cne $c.revision -or $e.sourceBranch -cne $c.sourceBranch -or
            $e.ciRunId -cne $c.ciRunId -or $e.ciRunAttempt -cne $c.ciRunAttempt) {
            throw "Queue claim #$seq disagrees with its durable enqueue record."
        }
        $claimBySeq[$seq] = $c
    }
    $maxSeq = $claims.Count
    for ($seq = 1; $seq -le $maxSeq; $seq++) {
        if (!$claimBySeq.ContainsKey($seq)) {
            throw "Main validation queue claim sequence has a gap at #$seq."
        }
    }

    $releaseBySeq = @{}
    foreach ($r in $releases) {
        $seq = [int]$r.claimSeq
        if ($releaseBySeq.ContainsKey($seq)) { throw "Duplicate Main validation queue release for claim #$seq." }
        if (!$claimBySeq.ContainsKey($seq)) { throw "Orphan Main validation queue release for missing claim #$seq." }
        $c = $claimBySeq[$seq]
        if ($c.entryKind -cne $r.entryKind -or $c.entryId -cne $r.entryId -or
            $c.revision -cne $r.revision -or $c.validationRunId -cne $r.validationRunId -or
            $c.validationRunAttempt -cne $r.validationRunAttempt) {
            throw "Queue release #$seq disagrees with its durable claim record."
        }
        $releaseBySeq[$seq] = $r
    }

    $unreleased = @($claims | Where-Object { !$releaseBySeq.ContainsKey([int]$_.claimSeq) })
    if ($unreleased.Count -gt 1) {
        throw 'Main validation queue violates single-active-cohort invariant: multiple unreleased claims exist.'
    }
    if ($unreleased.Count -eq 1 -and [int]$unreleased[0].claimSeq -ne $maxSeq) {
        throw "Main validation queue violates single-active-cohort ordering: claim #$($unreleased[0].claimSeq) remained unreleased after claim #$maxSeq."
    }
}

function Get-MainValidationQueueRecordTypes {
    return @{
        'main-validation-queue-enqueue' = @{
            PathPattern              = '^validation-queue/enqueues/(main-push|diagnostic-nightly|diagnostic-manual)/[a-z0-9][a-z0-9-]*\.json$'
            GetPath                  = { param($record) Get-MainValidationQueuePath $record }
            Validate                 = { param($record, $path) Assert-MainValidationQueueEnqueue $record $path }
            ValidateHistory          = { param($history) Assert-MainValidationQueueHistory $history }
            ObservationWriterAllowed = $true
        }
        'main-validation-queue-claim' = @{
            PathPattern              = '^validation-queue/claims/[1-9][0-9]*\.json$'
            GetPath                  = { param($record) Get-MainValidationQueuePath $record }
            Validate                 = { param($record, $path) Assert-MainValidationQueueClaim $record $path }
            ObservationWriterAllowed = $true
        }
        'main-validation-queue-release' = @{
            PathPattern              = '^validation-queue/releases/[1-9][0-9]*\.json$'
            GetPath                  = { param($record) Get-MainValidationQueuePath $record }
            Validate                 = { param($record, $path) Assert-MainValidationQueueRelease $record $path }
            ObservationWriterAllowed = $true
        }
        'main-validation-queue-incident' = @{
            PathPattern              = '^validation-queue/incidents/[a-z0-9][a-z0-9-]*\.json$'
            GetPath                  = { param($record) Get-MainValidationQueuePath $record }
            Validate                 = { param($record, $path) Assert-MainValidationQueueIncident $record $path }
            ObservationWriterAllowed = $true
        }
    }
}

function Get-MainValidationQueueState {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $enqueues = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' })
    $claims = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' })
    $releases = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' })
    $incidents = @($History.records | Where-Object { $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-incident' } |
        Sort-Object @{ Expression = { [DateTimeOffset]$_.observedAt } }, @{ Expression = { $_.incidentId } })

    $releaseBySeq = @{}
    foreach ($r in $releases) { $releaseBySeq[[int]$r.claimSeq] = $r }

    $claimsByEntryKey = @{}
    $activeClaim = $null
    $maxClaimSeq = 0
    foreach ($c in $claims) {
        $seq = [int]$c.claimSeq
        if ($seq -gt $maxClaimSeq) { $maxClaimSeq = $seq }
        $key = "$($c.entryKind)::$($c.entryId)"
        if (!$claimsByEntryKey.ContainsKey($key)) { $claimsByEntryKey[$key] = @() }
        $claimsByEntryKey[$key] += $c
        if (!$releaseBySeq.ContainsKey($seq)) { $activeClaim = $c }
    }

    $hasMainOrder = $History.Contains('mainOrder') -and $null -ne $History.mainOrder
    $pendingMain = @()
    $pendingDiagnostic = @()
    foreach ($e in $enqueues) {
        $key = "$($e.entryKind)::$($e.entryId)"
        if ($claimsByEntryKey.ContainsKey($key)) { continue }
        if ($e.entryKind -ceq 'main-push') { $pendingMain += $e }
        else { $pendingDiagnostic += $e }
    }

    $pendingMain = @($pendingMain | Sort-Object `
        @{ Expression = { if ($hasMainOrder -and $History.mainOrder.ContainsKey($_.revision)) { 0 } else { 1 } } },
        @{ Expression = { if ($hasMainOrder -and $History.mainOrder.ContainsKey($_.revision)) { [int]$History.mainOrder[$_.revision] } else { [int]::MaxValue } } },
        @{ Expression = { [DateTimeOffset]$_.enqueuedAt } },
        @{ Expression = { [long]$_.ciRunId } },
        @{ Expression = { [int]$_.ciRunAttempt } })

    $pendingDiagnostic = @($pendingDiagnostic | Sort-Object `
        @{ Expression = { [DateTimeOffset]$_.enqueuedAt } },
        @{ Expression = { $_.entryId } })

    $activeStalled = $false
    $activeStallReason = $null
    $activeAgeSeconds = $null
    if ($null -ne $activeClaim) {
        $activeAgeSeconds = [Math]::Round(($Now - [DateTimeOffset]$activeClaim.claimedAt).TotalSeconds, 2)
        if ($Now -gt [DateTimeOffset]$activeClaim.staleAfterAt) {
            $activeStalled = $true
            $activeStallReason = "Active claim #$($activeClaim.claimSeq) exceeded stale deadline ($($activeClaim.staleAfterAt))."
        }
    }

    $unfinished = @($releases | Where-Object {
        $_.disposition -cin @('incomplete', 'cancelled', 'timed_out', 'stalled-reaped')
    } | Sort-Object @{ Expression = { [int]$_.claimSeq } })

    $nextEntry = if ($null -ne $activeClaim) { $null }
        elseif ($pendingMain.Count -gt 0) { $pendingMain[0] }
        elseif ($pendingDiagnostic.Count -gt 0) { $pendingDiagnostic[0] }
        else { $null }

    return [ordered]@{
        queueVersion = $MainValidationQueueVersion
        observedAt = $Now.ToString('O')
        maxClaimSeq = $maxClaimSeq
        activeClaim = $activeClaim
        activeClaimStalled = $activeStalled
        activeClaimStallReason = $activeStallReason
        activeClaimAgeSeconds = $activeAgeSeconds
        pendingMain = $pendingMain
        pendingDiagnostic = $pendingDiagnostic
        mainBacklogDepth = $pendingMain.Count
        mainCapacity = $MainCapacity
        mainAtCapacity = ($pendingMain.Count -ge $MainCapacity)
        diagnosticBacklogDepth = $pendingDiagnostic.Count
        diagnosticCapacity = $DiagnosticCapacity
        diagnosticAtCapacity = ($pendingDiagnostic.Count -ge $DiagnosticCapacity)
        nextEntry = $nextEntry
        unfinishedValidations = $unfinished
        incidents = $incidents
        totalEnqueued = $enqueues.Count
        totalClaims = $claims.Count
        totalReleases = $releases.Count
    }
}

function Add-MainValidationQueueIncident {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateSet('capacity-exceeded', 'admission-failed', 'claim-stalled', 'dispatch-failed', 'diagnostic-deferred')][string]$IncidentKind,
        [Parameter(Mandatory)][ValidateSet('main-push', 'diagnostic-nightly', 'diagnostic-manual')][string]$EntryKind,
        [string]$Revision,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$RunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$RunAttempt,
        [Parameter(Mandatory)][string]$ControllerRevision,
        [Parameter(Mandatory)][string]$Reason,
        [Collections.IDictionary]$Details = @{},
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $History.observationWriterAuthorized = $true
    $suffix = [guid]::NewGuid().ToString('N').Substring(0, 12)
    $incidentId = "$($IncidentKind)-$RunId-$RunAttempt-$suffix"
    $record = [ordered]@{
        schemaVersion = 1
        recordType = 'main-validation-queue-incident'
        queueVersion = $MainValidationQueueVersion
        repository = $FilesystemHealthRepository
        authority = 'trusted-controller-observation'
        incidentId = $incidentId
        incidentKind = $IncidentKind
        entryKind = $EntryKind
        revision = if ([string]::IsNullOrWhiteSpace($Revision)) { $null } else { $Revision }
        runId = [string]$RunId
        runAttempt = [string]$RunAttempt
        controllerRevision = $ControllerRevision
        observedAt = $Now.ToString('O')
        reason = $Reason
        details = $Details
    }
    $commit = Publish-HealthRecord $History $record
    return [ordered]@{ recorded = $true; commit = $commit; incident = $record }
}

function Add-MainValidationQueueEntry {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateSet('main-push', 'diagnostic-nightly', 'diagnostic-manual')][string]$EntryKind,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
        [Parameter(Mandatory)][string]$SourceBranch,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'schedule', 'workflow_dispatch')][string]$TriggerEvent,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$TriggerRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$TriggerRunAttempt,
        [long]$CiRunId = 0,
        [int]$CiRunAttempt = 0,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ControllerRevision,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    if (!$History.Contains('mainRevision') -or !$History.mainRevision) { Set-TimingMainContext $History }
    $isMainPush = $EntryKind -ceq 'main-push'
    if ($isMainPush) {
        Assert-TimingMainRevision $History $Revision
        if ($CiRunId -le 0 -or $CiRunAttempt -le 0) {
            throw 'Main-push queue admission requires exact lower-tier CI runId and runAttempt.'
        }
    }

    $entryId = if ($isMainPush) { "$Revision-$CiRunId-$CiRunAttempt" } else { "$Revision-$TriggerRunId-$TriggerRunAttempt" }
    $existing = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
        $_.entryKind -ceq $EntryKind -and $_.entryId -ceq $entryId
    })
    if ($existing.Count -gt 0) {
        $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        return [ordered]@{ enqueued = $true; alreadyExisted = $true; commit = $History.tip; record = $existing[0]; state = $state }
    }

    $stateBefore = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($isMainPush -and $stateBefore.mainAtCapacity) {
        $reason = "Main-push validation queue reached capacity ($($stateBefore.mainBacklogDepth)/$MainCapacity pending) while admitting $Revision (CI $CiRunId/$CiRunAttempt); candidate was NOT silently dropped."
        $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'capacity-exceeded' -EntryKind $EntryKind `
            -Revision $Revision -RunId $TriggerRunId -RunAttempt $TriggerRunAttempt -ControllerRevision $ControllerRevision `
            -Reason $reason -Details ([ordered]@{
                backlogDepth = $stateBefore.mainBacklogDepth; capacityLimit = $MainCapacity
                activeRevision = if ($stateBefore.activeClaim) { $stateBefore.activeClaim.revision } else { $null }
                pendingRevisions = @($stateBefore.pendingMain | ForEach-Object { $_.revision })
            }) -Now $Now
        throw $reason
    }
    if (!$isMainPush -and $stateBefore.diagnosticAtCapacity) {
        $reason = "Diagnostic validation queue reached capacity ($($stateBefore.diagnosticBacklogDepth)/$DiagnosticCapacity pending) while admitting $EntryKind for $Revision."
        $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'capacity-exceeded' -EntryKind $EntryKind `
            -Revision $Revision -RunId $TriggerRunId -RunAttempt $TriggerRunAttempt -ControllerRevision $ControllerRevision `
            -Reason $reason -Details ([ordered]@{
                backlogDepth = $stateBefore.diagnosticBacklogDepth; capacityLimit = $DiagnosticCapacity
                mainBacklogDepth = $stateBefore.mainBacklogDepth
            }) -Now $Now
        throw $reason
    }

    if (!$isMainPush) { $History.observationWriterAuthorized = $true }
    $record = [ordered]@{
        schemaVersion = 1
        recordType = 'main-validation-queue-enqueue'
        queueVersion = $MainValidationQueueVersion
        repository = $FilesystemHealthRepository
        authority = if ($isMainPush) { 'trusted-main-push' } else { 'trusted-controller-observation' }
        entryKind = $EntryKind
        entryId = $entryId
        revision = $Revision
        sourceBranch = $SourceBranch
        triggerEvent = $TriggerEvent
        triggerRunId = [string]$TriggerRunId
        triggerRunAttempt = [string]$TriggerRunAttempt
        ciRunId = if ($isMainPush) { [string]$CiRunId } else { $null }
        ciRunAttempt = if ($isMainPush) { [string]$CiRunAttempt } else { $null }
        controllerRevision = $ControllerRevision
        mainRevision = $History.mainRevision
        enqueuedAt = $Now.ToString('O')
        capacityLimit = if ($isMainPush) { $MainCapacity } else { $DiagnosticCapacity }
        backlogDepthAtEnqueue = if ($isMainPush) { $stateBefore.mainBacklogDepth + 1 } else { $stateBefore.diagnosticBacklogDepth + 1 }
    }
    $commit = Publish-HealthRecord $History $record
    $stateAfter = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    return [ordered]@{ enqueued = $true; alreadyExisted = $false; commit = $commit; record = $record; state = $stateAfter }
}

function Request-MainValidationQueueClaim {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [Parameter(Mandatory)][ValidateSet('workflow_run', 'schedule', 'workflow_dispatch')][string]$ValidationEvent,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ControllerRevision,
        [string]$ExpectedEntryId,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [ValidateRange(1, 1440)][int]$StaleMinutes = $MainValidationQueueDefaultStaleMinutes,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($null -ne $state.activeClaim) {
        return [ordered]@{
            claimed = $false
            raceLost = $false
            deferredBehindMain = ($state.activeClaim.entryKind -ceq 'main-push' -or $state.mainBacklogDepth -gt 0)
            activeClaim = $state.activeClaim
            nextEntry = $null
            claim = $null
            enqueue = $null
            reason = "Active cohort claim #$($state.activeClaim.claimSeq) ($($state.activeClaim.entryKind) for $($state.activeClaim.revision)) is currently running; single active cohort enforced."
            state = $state
        }
    }
    $candidate = $state.nextEntry
    if ($null -eq $candidate) {
        return [ordered]@{
            claimed = $false; raceLost = $false; deferredBehindMain = $false
            activeClaim = $null; nextEntry = $null; claim = $null; enqueue = $null
            reason = 'Main validation queue is idle; no pending candidates.'
            state = $state
        }
    }
    if ($ExpectedEntryId -and $candidate.entryId -cne $ExpectedEntryId) {
        $deferredMain = ($candidate.entryKind -ceq 'main-push')
        return [ordered]@{
            claimed = $false
            raceLost = $false
            deferredBehindMain = $deferredMain
            activeClaim = $null
            nextEntry = $candidate
            claim = $null
            enqueue = $null
            reason = "Candidate $ExpectedEntryId cannot preempt higher-priority/earlier mainline entry $($candidate.entryId) ($($candidate.entryKind) for $($candidate.revision))."
            state = $state
        }
    }

    $isMainPush = $candidate.entryKind -ceq 'main-push'
    if (!$isMainPush) { $History.observationWriterAuthorized = $true }
    $nextSeq = $state.maxClaimSeq + 1
    $claim = [ordered]@{
        schemaVersion = 1
        recordType = 'main-validation-queue-claim'
        queueVersion = $MainValidationQueueVersion
        repository = $FilesystemHealthRepository
        authority = if ($isMainPush) { 'trusted-main-push' } else { 'trusted-controller-observation' }
        claimSeq = $nextSeq
        entryKind = $candidate.entryKind
        entryId = $candidate.entryId
        enqueuePath = Get-MainValidationQueuePath $candidate
        revision = $candidate.revision
        sourceBranch = $candidate.sourceBranch
        ciRunId = $candidate.ciRunId
        ciRunAttempt = $candidate.ciRunAttempt
        validationRunId = [string]$ValidationRunId
        validationRunAttempt = [string]$ValidationRunAttempt
        validationEvent = $ValidationEvent
        controllerRevision = $ControllerRevision
        claimedAt = $Now.ToString('O')
        staleAfterAt = $Now.AddMinutes($StaleMinutes).ToString('O')
    }

    try {
        $commit = Publish-HealthRecord $History $claim
        $stateAfter = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        return [ordered]@{
            claimed = $true; raceLost = $false; deferredBehindMain = $false
            commit = $commit; claim = $claim; enqueue = $candidate
            activeClaim = $claim; nextEntry = $null
            reason = "Claimed single active cohort slot #$nextSeq for $($candidate.entryKind) $($candidate.revision)."
            state = $stateAfter
        }
    } catch {
        $errMsg = $_.Exception.Message
        if ($errMsg -notmatch 'Concurrent publication recorded different data|already recorded') {
            throw
        }
        $refreshDir = Join-Path (Split-Path $History.directory -Parent) ('qrace-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.git')
        $refreshed = Open-HealthHistory $refreshDir $History.remote -AllowLocalFixture:$History.localFixture -RecordTypes $History.recordTypes
        $refreshed.observationWriterAuthorized = $History.observationWriterAuthorized
        if ($History.Contains('mainRevision') -and $History.mainRevision) { Set-TimingMainContext $refreshed }
        $History.directory = $refreshed.directory
        $History.tip = $refreshed.tip
        $History.records = $refreshed.records
        if ($refreshed.Contains('mainOrder')) {
            $History.mainRevision = $refreshed.mainRevision
            $History.mainOrder = $refreshed.mainOrder
            $History.mainContextDirectory = $refreshed.mainContextDirectory
        }
        $updatedState = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        if ($null -eq $updatedState.activeClaim) { throw }
        return [ordered]@{
            claimed = $false
            raceLost = $true
            deferredBehindMain = ($updatedState.activeClaim.entryKind -ceq 'main-push' -or $updatedState.mainBacklogDepth -gt 0)
            activeClaim = $updatedState.activeClaim
            nextEntry = $null
            claim = $null
            enqueue = $null
            reason = "Active cohort slot #$($updatedState.activeClaim.claimSeq) was claimed concurrently by run $($updatedState.activeClaim.validationRunId)/$($updatedState.activeClaim.validationRunAttempt); candidate remains durably queued."
            state = $updatedState
        }
    }
}

function Complete-MainValidationQueueClaim {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ClaimSeq,
        [Parameter(Mandatory)][ValidateSet('qualified', 'diagnostic-passed', 'failed', 'blocked', 'incomplete', 'cancelled', 'timed_out', 'stalled-reaped', 'skipped-already-observed')][string]$Disposition,
        [Parameter(Mandatory)][string]$Reason,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ReleasedByRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ReleasedByRunAttempt,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ControllerRevision,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $claims = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and [int]$_.claimSeq -eq $ClaimSeq
    })
    if ($claims.Count -ne 1) { throw "Cannot release missing Main validation queue claim #$ClaimSeq." }
    $claim = $claims[0]

    $existingRel = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-release' -and [int]$_.claimSeq -eq $ClaimSeq
    })
    if ($existingRel.Count -gt 0) {
        $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        return [ordered]@{
            released = $true; alreadyReleased = $true; commit = $History.tip
            release = $existingRel[0]; nextEntry = $state.nextEntry; state = $state
        }
    }

    $isMainPush = $claim.entryKind -ceq 'main-push'
    $releaseAuthority = if ($isMainPush -and $Disposition -cne 'stalled-reaped') { 'trusted-main-push' } else { 'trusted-controller-observation' }
    if ($releaseAuthority -ceq 'trusted-controller-observation') { $History.observationWriterAuthorized = $true }

    $release = [ordered]@{
        schemaVersion = 1
        recordType = 'main-validation-queue-release'
        queueVersion = $MainValidationQueueVersion
        repository = $FilesystemHealthRepository
        authority = $releaseAuthority
        claimSeq = $ClaimSeq
        entryKind = $claim.entryKind
        entryId = $claim.entryId
        revision = $claim.revision
        validationRunId = $claim.validationRunId
        validationRunAttempt = $claim.validationRunAttempt
        disposition = $Disposition
        reason = $Reason
        releasedByRunId = [string]$ReleasedByRunId
        releasedByRunAttempt = [string]$ReleasedByRunAttempt
        controllerRevision = $ControllerRevision
        releasedAt = $Now.ToString('O')
    }
    $commit = Publish-HealthRecord $History $release
    $stateAfter = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    return [ordered]@{
        released = $true; alreadyReleased = $false; commit = $commit
        release = $release; nextEntry = $stateAfter.nextEntry; state = $stateAfter
    }
}

function Resolve-MainValidationQueueStaleClaim {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ObserverRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ObserverRunAttempt,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ControllerRevision,
        [scriptblock]$ReadApi,
        [switch]$CheckLiveRun,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($null -eq $state.activeClaim) {
        return [ordered]@{ stalled = $false; reaped = $false; incident = $null; release = $null; state = $state }
    }
    $claim = $state.activeClaim
    $endpoint = "repos/$FilesystemHealthRepository/actions/runs/$($claim.validationRunId)/attempts/$($claim.validationRunAttempt)"
    $run = $null
    try {
        $run = if ($ReadApi) { & $ReadApi $endpoint $false } else { Invoke-HealthApi "actions/runs/$($claim.validationRunId)/attempts/$($claim.validationRunAttempt)" }
    } catch {
        Write-Warning "Unable to query live run status for active claim #$($claim.claimSeq) (run $($claim.validationRunId)/$($claim.validationRunAttempt)): $($_.Exception.Message). Failing closed and retaining cohort slot."
        return [ordered]@{ stalled = $state.activeClaimStalled; reaped = $false; apiUnavailable = $true; incident = $null; release = $null; state = $state }
    }
    if (!$run -or !$run.Contains('status')) {
        Write-Warning "Live run status missing for active claim #$($claim.claimSeq) (run $($claim.validationRunId)/$($claim.validationRunAttempt)). Failing closed and retaining cohort slot."
        return [ordered]@{ stalled = $state.activeClaimStalled; reaped = $false; apiUnavailable = $true; incident = $null; release = $null; state = $state }
    }
    $observedStatus = [string]$run.status
    $observedConclusion = if ($run.Contains('conclusion') -and $null -ne $run.conclusion) { [string]$run.conclusion } else { 'unavailable' }

    $existingStall = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-incident' -and
        $_.incidentKind -ceq 'claim-stalled' -and
        $_.Contains('details') -and $_.details -is [Collections.IDictionary] -and
        $_.details.Contains('claimSeq') -and [int]$_.details.claimSeq -eq [int]$claim.claimSeq
    })

    # ONLY reap/release when the active claim's live run is confirmed terminal (status == 'completed').
    if ($observedStatus -cne 'completed') {
        if (!$state.activeClaimStalled) {
            return [ordered]@{ stalled = $false; reaped = $false; incident = $null; release = $null; state = $state }
        }
        if ($existingStall.Count -gt 0) {
            return [ordered]@{ stalled = $true; reaped = $false; incidentRecorded = $false; incident = $existingStall[0]; release = $null; state = $state }
        }
        $History.observationWriterAuthorized = $true
        $retainReason = "Active claim #$($claim.claimSeq) ($($claim.entryKind) $($claim.revision)) workflow run $($claim.validationRunId)/$($claim.validationRunAttempt) is still $observedStatus past stale deadline ($($claim.staleAfterAt)); retaining cohort slot until run is confirmed terminal."
        $incident = [ordered]@{
            schemaVersion = 1
            recordType = 'main-validation-queue-incident'
            queueVersion = $MainValidationQueueVersion
            repository = $FilesystemHealthRepository
            authority = 'trusted-controller-observation'
            incidentId = "claim-stalled-$($claim.claimSeq)"
            incidentKind = 'claim-stalled'
            entryKind = $claim.entryKind
            revision = $claim.revision
            runId = [string]$ObserverRunId
            runAttempt = [string]$ObserverRunAttempt
            controllerRevision = $ControllerRevision
            observedAt = $Now.ToString('O')
            reason = $retainReason
            details = [ordered]@{
                claimSeq = [int]$claim.claimSeq
                stalledRunId = $claim.validationRunId
                stalledRunAttempt = $claim.validationRunAttempt
                claimedAt = $claim.claimedAt
                staleAfterAt = $claim.staleAfterAt
                ageSeconds = $state.activeClaimAgeSeconds
                observedStatus = $observedStatus
                observedConclusion = $observedConclusion
                slotRetained = $true
            }
        }
        $commit = Publish-HealthRecord $History $incident
        $stateAfter = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
        return [ordered]@{
            stalled = $true; reaped = $false; incidentRecorded = $true; commit = $commit
            incident = $incident; release = $null; state = $stateAfter
        }
    }

    $stallReason = "Active claim #$($claim.claimSeq) ($($claim.entryKind) $($claim.revision)) workflow run $($claim.validationRunId)/$($claim.validationRunAttempt) already completed ($observedConclusion) without releasing the cohort slot."
    $History.observationWriterAuthorized = $true
    $release = [ordered]@{
        schemaVersion = 1
        recordType = 'main-validation-queue-release'
        queueVersion = $MainValidationQueueVersion
        repository = $FilesystemHealthRepository
        authority = 'trusted-controller-observation'
        claimSeq = [int]$claim.claimSeq
        entryKind = $claim.entryKind
        entryId = $claim.entryId
        revision = $claim.revision
        validationRunId = $claim.validationRunId
        validationRunAttempt = $claim.validationRunAttempt
        disposition = 'stalled-reaped'
        reason = $stallReason
        releasedByRunId = [string]$ObserverRunId
        releasedByRunAttempt = [string]$ObserverRunAttempt
        controllerRevision = $ControllerRevision
        releasedAt = $Now.ToString('O')
    }
    if ($existingStall.Count -gt 0) {
        $incident = $existingStall[0]
        $commit = Publish-HealthRecord $History $release
    } else {
        $incident = [ordered]@{
            schemaVersion = 1
            recordType = 'main-validation-queue-incident'
            queueVersion = $MainValidationQueueVersion
            repository = $FilesystemHealthRepository
            authority = 'trusted-controller-observation'
            incidentId = "claim-stalled-$($claim.claimSeq)"
            incidentKind = 'claim-stalled'
            entryKind = $claim.entryKind
            revision = $claim.revision
            runId = [string]$ObserverRunId
            runAttempt = [string]$ObserverRunAttempt
            controllerRevision = $ControllerRevision
            observedAt = $Now.ToString('O')
            reason = $stallReason
            details = [ordered]@{
                claimSeq = [int]$claim.claimSeq
                stalledRunId = $claim.validationRunId
                stalledRunAttempt = $claim.validationRunAttempt
                claimedAt = $claim.claimedAt
                staleAfterAt = $claim.staleAfterAt
                ageSeconds = $state.activeClaimAgeSeconds
                observedStatus = $observedStatus
                observedConclusion = $observedConclusion
                slotRetained = $false
            }
        }
        $commit = Publish-HealthRecords $History @($incident, $release)
    }
    $stateAfter = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    return [ordered]@{
        stalled = $true; reaped = $true; commit = $commit
        incident = $incident; release = $release; state = $stateAfter
    }
}

function Get-LiveDiagnosticMainValidationRun {
    param(
        [long]$CurrentRunId = 0,
        [string]$Repository = $FilesystemHealthRepository,
        [scriptblock]$ReadApi
    )
    # Query repository-wide non-terminal runs across ALL pages (not /workflows/main-validation.yml/runs,
    # which 404s before main-validation.yml reaches main and misses ci.yml manual diagnostic bridges and
    # in-flight/queued legacy non-ui-cohorts.yml cutover runs), failing closed on enumeration errors.
    $cohortJobPattern = '(^| / )(Higher-tier graph correctness|Non-UI cohort sample \([1-9][0-9]*\)|Rich cohort (prefix|tail|union) \([1-9][0-9]*\)|decision-diagnostic|qualify-diagnostic|Main validation diagnostic qualification)$'
    foreach ($runStatus in @('in_progress', 'queued', 'waiting')) {
        $runsEndpoint = "repos/$Repository/actions/runs?status=$runStatus&per_page=100"
        $runPagesRaw = if ($ReadApi) {
            & $ReadApi $runsEndpoint $true
        } else {
            Invoke-HealthApi "actions/runs?status=$runStatus&per_page=100" @('--paginate', '--slurp')
        }
        if ($null -eq $runPagesRaw) {
            throw "Unable to enumerate $runStatus workflow runs to verify single-active-cohort exclusivity."
        }
        $runPages = if ($runPagesRaw -is [Collections.IDictionary]) { @($runPagesRaw) } else { @($runPagesRaw) }
        $runs = [Collections.Generic.List[object]]::new()
        foreach ($page in $runPages) {
            if ($page -isnot [Collections.IDictionary] -or !$page.Contains('workflow_runs') -or $null -eq $page.workflow_runs) {
                throw "Malformed $runStatus workflow runs response while verifying single-active-cohort exclusivity."
            }
            foreach ($r in @($page.workflow_runs)) { $runs.Add($r) }
        }
        foreach ($run in $runs) {
            if (!$run -or !$run.Contains('id') -or ($CurrentRunId -gt 0 -and [long]$run.id -eq $CurrentRunId)) { continue }
            $runPath = if ($run.Contains('path')) { [string]$run.path } else { '' }
            # Cutover single-active-cohort exclusivity: wait for any non-terminal legacy Performance scale cohorts
            # run (including workflow_run/queued/waiting/in_progress) before admitting a new Main validation cohort.
            if ($runPath -ceq '.github/workflows/non-ui-cohorts.yml' -and
                $run.status -cin @('in_progress', 'queued', 'waiting')) {
                $runId = [long]$run.id
                $runAttempt = if ($run.Contains('run_attempt') -and [int]$run.run_attempt -gt 0) { [int]$run.run_attempt } else { 1 }
                return [ordered]@{
                    runId = [string]$runId
                    runAttempt = [string]$runAttempt
                    headBranch = if ($run.Contains('head_branch')) { [string]$run.head_branch } else { '' }
                    headSha = if ($run.Contains('head_sha')) { [string]$run.head_sha } else { '' }
                    activeJob = "legacy Performance scale cohorts ($($run.status))"
                }
            }
            if ($runStatus -cne 'in_progress' -or $run.status -cne 'in_progress' -or $run.event -cne 'workflow_dispatch') { continue }
            if ($runPath -and $runPath -cnotin @('.github/workflows/main-validation.yml', '.github/workflows/ci.yml')) { continue }
            # Skip main-branch main-validation.yml runs (which coordinate via ci-health-data claims),
            # but NEVER skip ci.yml workflow_dispatch runs on main.
            if ($runPath -cne '.github/workflows/ci.yml' -and $run.Contains('head_branch') -and $run.head_branch -ceq 'main') { continue }
            $runId = [long]$run.id
            $runAttempt = if ($run.Contains('run_attempt') -and [int]$run.run_attempt -gt 0) { [int]$run.run_attempt } else { 1 }
            $jobsEndpoint = "repos/$Repository/actions/runs/$runId/attempts/$runAttempt/jobs?per_page=100"
            $jobPages = if ($ReadApi) {
                & $ReadApi $jobsEndpoint $true
            } else {
                Invoke-HealthApi "actions/runs/$runId/attempts/$runAttempt/jobs?per_page=100" @('--paginate', '--slurp')
            }
            $jobs = @($jobPages | ForEach-Object { $_.jobs })
            $activeCohortJobs = @($jobs | Where-Object {
                $_.name -cmatch $cohortJobPattern -and $_.conclusion -cne 'skipped'
            })
            if ($activeCohortJobs.Count -gt 0) {
                return [ordered]@{
                    runId = [string]$runId
                    runAttempt = [string]$runAttempt
                    headBranch = if ($run.Contains('head_branch')) { [string]$run.head_branch } else { '' }
                    headSha = if ($run.Contains('head_sha')) { [string]$run.head_sha } else { '' }
                    activeJob = [string]$activeCohortJobs[0].name
                }
            }
        }
    }
    return $null
}

function Invoke-MainValidationQueueDispatch {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$RunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$RunAttempt,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$ControllerRevision,
        [scriptblock]$DispatchWorkflow,
        [ValidateRange(1, 1000)][int]$MainCapacity = $MainValidationQueueDefaultMainCapacity,
        [ValidateRange(1, 1000)][int]$DiagnosticCapacity = $MainValidationQueueDefaultDiagnosticCapacity,
        [DateTimeOffset]$Now = [DateTimeOffset]::UtcNow
    )
    $state = Get-MainValidationQueueState -History $History -MainCapacity $MainCapacity -DiagnosticCapacity $DiagnosticCapacity -Now $Now
    if ($null -ne $state.activeClaim -or $null -eq $state.nextEntry) {
        return [ordered]@{ dispatched = $false; targetEntry = $null; state = $state }
    }
    $target = $state.nextEntry
    $inputs = [ordered]@{ mode = 'queue-drain' }
    try {
        if ($DispatchWorkflow) {
            & $DispatchWorkflow 'main-validation.yml' 'main' $inputs
        } else {
            $output = & gh api --method POST "repos/$FilesystemHealthRepository/actions/workflows/main-validation.yml/dispatches" `
                -f ref=main -f 'inputs[mode]=queue-drain' 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "GitHub Actions workflow_dispatch failed: $($output -join ' ')"
            }
        }
        return [ordered]@{ dispatched = $true; targetEntry = $target; workflow = 'main-validation.yml'; ref = 'main'; inputs = $inputs; state = $state }
    } catch {
        $reason = "Failed to dispatch queue-drain for $($target.entryKind) $($target.revision) ($($target.entryId)); entry remains durably retained in queue. Error: $($_.Exception.Message)"
        $null = Add-MainValidationQueueIncident -History $History -IncidentKind 'dispatch-failed' -EntryKind $target.entryKind `
            -Revision $target.revision -RunId $RunId -RunAttempt $RunAttempt -ControllerRevision $ControllerRevision `
            -Reason $reason -Details ([ordered]@{
                targetEntryId = $target.entryId; targetRevision = $target.revision
                mainBacklogDepth = $state.mainBacklogDepth; diagnosticBacklogDepth = $state.diagnosticBacklogDepth
            }) -Now $Now
        throw $reason
    }
}

function Format-MainValidationQueueSummary([Collections.IDictionary]$State) {
    $lines = @(
        '### Main validation queue status'
        ''
        "Observed at: ``$($State.observedAt)`` | Main-push backlog: **$($State.mainBacklogDepth)/$($State.mainCapacity)** | Diagnostic backlog: **$($State.diagnosticBacklogDepth)/$($State.diagnosticCapacity)**."
    )
    if ($null -ne $State.activeClaim) {
        $a = $State.activeClaim
        $stallNote = if ($State.activeClaimStalled) { " (**STALLED**: $([Net.WebUtility]::HtmlEncode($State.activeClaimStallReason)))" } else { '' }
        $lines += "Active cohort: claim **#$($a.claimSeq)** — ``$($a.entryKind)`` for ``$($a.revision)`` (run $($a.validationRunId)/$($a.validationRunAttempt), age $($State.activeClaimAgeSeconds)s)$stallNote."
    } else {
        $lines += 'Active cohort: **none** (single cohort slot available).'
    }
    if ($State.pendingMain.Count -gt 0) {
        $lines += ''
        $lines += '#### Pending main-push candidates (mainline first-parent order)'
        foreach ($item in $State.pendingMain) {
            $lines += "- ``$($item.revision)`` (CI run $($item.ciRunId)/$($item.ciRunAttempt), enqueued $($item.enqueuedAt))"
        }
    }
    if ($State.pendingDiagnostic.Count -gt 0) {
        $lines += ''
        $lines += '#### Pending diagnostic runs (lower priority; never preempts main)'
        foreach ($item in $State.pendingDiagnostic) {
            $lines += "- ``$($item.entryKind)`` for ``$($item.revision)`` on branch ``$([Net.WebUtility]::HtmlEncode($item.sourceBranch))`` (enqueued $($item.enqueuedAt))"
        }
    }
    if ($State.unfinishedValidations.Count -gt 0) {
        $lines += ''
        $lines += '#### Unfinished / stalled validations'
        foreach ($u in $State.unfinishedValidations) {
            $lines += "- Claim #$($u.claimSeq) ``$($u.entryKind)`` ``$($u.revision)`` (run $($u.validationRunId)/$($u.validationRunAttempt)): **$($u.disposition)** — $([Net.WebUtility]::HtmlEncode($u.reason))"
        }
    }
    if ($State.incidents.Count -gt 0) {
        $lines += ''
        $lines += '#### Queue incidents'
        foreach ($inc in $State.incidents) {
            $lines += "- [$($inc.observedAt)] **$($inc.incidentKind)** (``$($inc.entryKind)``): $([Net.WebUtility]::HtmlEncode($inc.reason))"
        }
    }
    return $lines -join "`n"
}
