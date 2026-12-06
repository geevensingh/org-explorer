$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

foreach ($_dep in @('FilesystemHealth.ps1', 'TimingPolicy.ps1', 'CiGate.ps1', 'HigherTierGraphSuite.ps1', 'MainValidationQueue.ps1')) {
    $_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $_dep))
    if ($script:OrgExplorerLoadedScripts[$_dep] -cne $_depPath) { . $_depPath }
}

$MainValidationWorkflowPath = '.github/workflows/main-validation.yml'
$MainValidationDiagnosticWorkflowPath = '.github/workflows/main-validation-diagnostic.yml'
$MainValidationWorkflowName = 'Main validation'
$MainQualificationVersion = 'main-qualification-v1'
$HigherTierGraphJobName = 'Higher-tier graph correctness'
$MainValidationQualifyJobName = 'Main validation qualification'
$MainValidationDiagnosticQualifyJobName = 'Main validation diagnostic qualification'

function New-ReleaseLiveSourceNonPassingException([string]$Message) {
    $ex = [InvalidOperationException]::new($Message)
    $ex.Data['ReleaseLiveSourceNonPassing'] = $true
    return $ex
}

function New-LowerTierCiConfirmedRejectionException([string]$Message) {
    $ex = [InvalidOperationException]::new($Message)
    $ex.Data['LowerTierCiConfirmedRejection'] = $true
    return $ex
}

function Test-LowerTierCiConfirmedRejectionException($ErrorOrException) {
    $ex = if ($ErrorOrException -is [Management.Automation.ErrorRecord]) {
        $ErrorOrException.Exception
    } elseif ($ErrorOrException -is [Exception]) {
        $ErrorOrException
    } else {
        $null
    }
    while ($null -ne $ex) {
        if ($null -ne $ex.Data -and $ex.Data['LowerTierCiConfirmedRejection'] -eq $true) {
            return $true
        }
        $ex = $ex.InnerException
    }
    return $false
}

function Test-MainValidationDiagnosticRun {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Run,
        [string]$Authority = '',
        [string]$Repository = $FilesystemHealthRepository
    )
    if (!$Run -or !$Run.Contains('head_repository') -or $Run.head_repository.full_name -cne $Repository -or
        ($Run.Contains('repository') -and $Run.repository.full_name -cne $Repository)) {
        return $false
    }
    $allowedEvents = if ($Authority -ceq 'diagnostic-nightly') { @('schedule', 'workflow_dispatch') }
        elseif ($Authority -ceq 'diagnostic-manual') { @('workflow_dispatch') }
        else { @('schedule', 'workflow_dispatch') }
    if ($Run.event -cnotin $allowedEvents) { return $false }
    if ($Run.path -ceq $MainValidationWorkflowPath) { return $true }
    if ($Authority -cne 'diagnostic-nightly' -and $Run.path -ceq '.github/workflows/ci.yml' -and
        $Run.event -ceq 'workflow_dispatch' -and $Run.Contains('referenced_workflows')) {
        $diagPrefix = "$Repository/$MainValidationDiagnosticWorkflowPath@"
        $refs = @($Run.referenced_workflows | Where-Object {
            $_.Contains('path') -and $_.path -is [string] -and $_.path.StartsWith($diagPrefix, [StringComparison]::Ordinal)
        })
        if ($refs.Count -ge 1) { return $true }
    }
    return $false
}

function Get-MainValidationControllerJobSpec {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Run,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Jobs,
        [bool]$IsDiagnostic
    )
    if (!$IsDiagnostic) {
        return [ordered]@{
            isDiagnosticController = $false
            planJob = 'plan'
            decisionJob = 'decision'
            qualifyJob = $MainValidationQualifyJobName
            graphJob = $HigherTierGraphJobName
            scopePrefix = $null
        }
    }
    $diagPlans = @($Jobs | Where-Object { $_.name -cmatch '(^| / )plan-diagnostic$' })
    if ($diagPlans.Count -eq 1) {
        $prefix = if ($diagPlans[0].name -cmatch '^(?<pfx>.+ / )plan-diagnostic$') { $Matches.pfx } else { '' }
        return [ordered]@{
            isDiagnosticController = $true
            planJob = "${prefix}plan-diagnostic"
            decisionJob = "${prefix}decision-diagnostic"
            qualifyJob = "${prefix}$MainValidationDiagnosticQualifyJobName"
            graphJob = "${prefix}$HigherTierGraphJobName"
            scopePrefix = if ($Run.path -ceq '.github/workflows/ci.yml' -and $prefix) { $prefix } else { $null }
        }
    }
    return [ordered]@{
        isDiagnosticController = $false
        planJob = 'plan'
        decisionJob = 'decision'
        qualifyJob = $MainValidationQualifyJobName
        graphJob = $HigherTierGraphJobName
        scopePrefix = $null
    }
}

$MainValidationLowerTierWorkers = @(
    @{ worker = 'core'; lane = 'core'; partition = ''; job = 'Core and view models' },
    @{ worker = 'filesystem'; lane = 'filesystem'; partition = ''; job = 'Real filesystem persistence' },
    @{ worker = 'desktop-people'; lane = 'desktop'; partition = 'people'; job = 'Actual Windows desktop smoke (people)' },
    @{ worker = 'desktop-workspace'; lane = 'desktop'; partition = 'workspace'; job = 'Actual Windows desktop smoke (workspace)' },
    @{ worker = 'high-resolution-reading'; lane = 'high-resolution'; partition = 'reading'; job = 'High-resolution Windows smoke (reading)' },
    @{ worker = 'high-resolution-context'; lane = 'high-resolution'; partition = 'context'; job = 'High-resolution Windows smoke (context)' }
)

function Invoke-MainValidationApi([string]$Endpoint, [bool]$Paginate = $false, [scriptblock]$ReadApi) {
    if ($ReadApi) { return & $ReadApi $Endpoint $Paginate }
    $arguments = if ($Paginate) { @('--paginate', '--slurp') } else { @() }
    $relative = $Endpoint -creplace "^repos/$([regex]::Escape($FilesystemHealthRepository))/", ''
    if ($relative -cne $Endpoint) { return Invoke-HealthApi $relative $arguments }
    return Invoke-CiApi $Endpoint $Paginate
}

function Get-MainValidationSourcePolicies {
    param(
        [Parameter(Mandatory)][string]$Revision,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { throw (New-LowerTierCiConfirmedRejectionException 'Source policy authentication requires an exact 40-character candidate revision.') }
    $policySpecs = @(
        @{ key = 'acceptance'; path = 'eng/ci-acceptance-policy.json'; default = $null; approved = @('ci-retry-v1', 'ci-two-tier-v2') },
        @{ key = 'timing'; path = 'eng/timing-policy.json'; default = 'rich-scale-original-v1'; approved = @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5') },
        @{ key = 'core'; path = 'eng/core-timing-policy.json'; default = 'core-original-v1'; approved = @('core-goal-safety-v2') },
        @{ key = 'desktop'; path = 'eng/desktop-timing-policy.json'; default = 'desktop-original-v1'; approved = @('desktop-reading-safety-v2') },
        @{ key = 'highResolution'; path = 'eng/high-resolution-timing-policy.json'; default = 'high-resolution-original-v1'; approved = @('high-resolution-headroom-v2') },
        @{ key = 'noteTyping'; path = 'eng/note-typing-policy.json'; default = 'rich-note-original-v1'; approved = @('rich-note-continuous-v2') }
    )
    $texts = @{}
    $paths = @($policySpecs | ForEach-Object { $_.path })
    if ($GitDirectory -or (!$ReadApi -and $SourceDirectory)) {
        [string[]]$gitArgs = if ($GitDirectory) { @("--git-dir=$GitDirectory") } else { @('-C', $SourceDirectory) }
        $entries = @(& git @gitArgs ls-tree $Revision -- @paths 2>$null)
        if ($LASTEXITCODE -ne 0) { throw 'Authenticated source policy revision is unavailable.' }
        $blobMap = @{}
        foreach ($line in $entries) {
            if ($line -cmatch '^[0-9]+ blob (?<sha>[0-9a-f]{40})\t(?<path>.+)$') {
                $blobMap[$Matches.path] = $Matches.sha
            }
        }
        $orderedPaths = @($blobMap.Keys | Sort-Object -CaseSensitive)
        if ($orderedPaths.Count -gt 0) {
            $blobShas = @($orderedPaths | ForEach-Object { $blobMap[$_] })
            try { $splitTexts = @(Read-HealthGitBlobs $gitArgs $blobShas) }
            catch { throw 'Authenticated source policy blobs cannot be read.' }
            if ($splitTexts.Count -ne $orderedPaths.Count) { throw 'Authenticated source policy blob cardinality disagrees.' }
            for ($i = 0; $i -lt $orderedPaths.Count; $i++) {
                $texts[$orderedPaths[$i]] = $splitTexts[$i]
            }
        }
    } else {
        $api = if ($ReadApi) { $ReadApi } else { { param($Endpoint, $Paginate) Invoke-MainValidationApi $Endpoint $Paginate } }
        $tree = & $api "repos/$Repository/git/trees/$Revision`?recursive=1" $false
        if ($tree.truncated) { throw 'Truncated source tree cannot establish source policy.' }
        foreach ($p in $paths) {
            $matched = @($tree.tree | Where-Object { $_.path -ceq $p })
            if (!$matched.Count) { continue }
            if ($matched.Count -ne 1 -or $matched[0].type -cne 'blob') { throw (New-LowerTierCiConfirmedRejectionException "Invalid source policy entry: $p.") }
            $blob = & $api "repos/$Repository/git/blobs/$($matched[0].sha)" $false
            if ($blob.encoding -cne 'base64') { throw (New-LowerTierCiConfirmedRejectionException "Unsupported source policy encoding: $p.") }
            $texts[$p] = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($blob.content))
        }
    }

    $result = [ordered]@{}
    foreach ($spec in $policySpecs) {
        if (!$texts.ContainsKey($spec.path)) {
            $result[$spec.key] = $spec.default
            continue
        }
        $parsed = $null
        try {
            $parsed = $texts[$spec.path] | ConvertFrom-Json -AsHashtable
        } catch {
            throw (New-LowerTierCiConfirmedRejectionException "Malformed source policy JSON at $($spec.path): $($_.Exception.Message)")
        }
        if ($parsed -isnot [Collections.IDictionary] -or $parsed.Count -ne 1 -or $parsed.version -isnot [string] -or $parsed.version -cnotin $spec.approved) {
            throw (New-LowerTierCiConfirmedRejectionException "Unknown or amended policy at $($spec.path) requires explicit approval and implementation.")
        }
        $result[$spec.key] = $parsed.version
    }
    return $result
}

function Get-FileSha256Lower([string]$Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    return [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($bytes))
}

function Get-CanonicalJsonSha256Lower($Value) {
    if (!('OrgExplorer.Ci.MainQualificationJson' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
namespace OrgExplorer.Ci {
    public static class MainQualificationJson {
        public static string CanonicalSha256(string json) {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms)) {
                WriteCanonical(doc.RootElement, writer);
            }
            return Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
        }
        public static string CanonicalJson(string json) {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms)) {
                WriteCanonical(doc.RootElement, writer);
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }
        static void WriteCanonical(JsonElement element, Utf8JsonWriter writer) {
            switch (element.ValueKind) {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) {
                        writer.WritePropertyName(prop.Name);
                        WriteCanonical(prop.Value, writer);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray()) {
                        WriteCanonical(item, writer);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }
    }
}
'@
    }
    $json = $Value | ConvertTo-Json -Depth 40 -Compress
    return [OrgExplorer.Ci.MainQualificationJson]::CanonicalSha256($json)
}

function Assert-LowerTierCiAcceptance {
    param(
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$CiRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$CiRunAttempt,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi,
        [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI prerequisite requires an exact 40-character candidate revision.')
    }
    $sourcePolicies = Get-MainValidationSourcePolicies -Revision $Revision -Repository $Repository `
        -GitDirectory $GitDirectory -SourceDirectory $SourceDirectory -ReadApi $ReadApi
    if ($sourcePolicies.acceptance -cne 'ci-two-tier-v2') {
        throw (New-LowerTierCiConfirmedRejectionException 'Unified Main validation requires an authenticated ci-two-tier-v2 candidate source.')
    }
    $acceptancePolicy = Get-ApprovedCiAcceptancePolicy $sourcePolicies.acceptance

    $latestRun = Invoke-MainValidationApi "repos/$Repository/actions/runs/$CiRunId" $false $ReadApi
    $runAttempt = Invoke-MainValidationApi "repos/$Repository/actions/runs/$CiRunId/attempts/$CiRunAttempt" $false $ReadApi

    foreach ($runCheck in @(@('exact attempt', $runAttempt, $CiRunAttempt), @('latest run', $latestRun, $null))) {
        $label = $runCheck[0]; $run = $runCheck[1]; $expectedAttempt = $runCheck[2]
        if (!$run -or $run.id -ne $CiRunId -or
            ($null -ne $expectedAttempt -and $run.run_attempt -ne $expectedAttempt) -or
            $run.event -cne 'push' -or $run.head_branch -cne 'main' -or
            $run.head_sha -cne $Revision -or $run.path -cne '.github/workflows/ci.yml' -or
            $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
            !$run.Contains('head_repository') -or $run.head_repository.full_name -cne $Repository -or
            ($run.Contains('repository') -and $run.repository.full_name -cne $Repository)) {
            throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI $label failed authoritative main-push verification; PR, fork, manual, non-main or failing CI cannot qualify.")
        }
    }
    if ($latestRun.run_attempt -lt $CiRunAttempt) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI latest attempt metadata is inconsistent with the requested consuming attempt.')
    }

    $jobPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$CiRunId/attempts/$CiRunAttempt/jobs?per_page=100" $true $ReadApi
    $jobs = @($jobPages | ForEach-Object { $_.jobs })
    $expectedNativeJobs = @($MainValidationLowerTierWorkers | Where-Object { $_.partition } | ForEach-Object { $_.job })
    $actualNativeJobs = @($jobs | Where-Object { $_.name -cmatch '^(Actual Windows desktop smoke|High-resolution Windows smoke)' })
    if ($actualNativeJobs.Count -ne $expectedNativeJobs.Count -or
        (Compare-Object @($expectedNativeJobs | Sort-Object) @($actualNativeJobs.name | Sort-Object) -CaseSensitive)) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI native partition layout differs from the required six-worker policy.')
    }

    $jobByName = @{}
    foreach ($requiredName in (@($MainValidationLowerTierWorkers | ForEach-Object { $_.job }) + @('CI'))) {
        $matched = @($jobs | Where-Object { $_.name -ceq $requiredName })
        if ($matched.Count -ne 1 -or $matched[0].status -cne 'completed' -or $matched[0].conclusion -cne 'success' -or
            ($matched[0].id -isnot [int] -and $matched[0].id -isnot [long]) -or $matched[0].id -le 0) {
            throw (New-LowerTierCiConfirmedRejectionException "Required lower-tier CI job did not complete successfully: $requiredName.")
        }
        $jobByName[$requiredName] = $matched[0]
    }

    $selectionName = "ci-selection-attempt-$CiRunAttempt"
    $artifactPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$CiRunId/artifacts?per_page=100" $true $ReadApi
    $artifactMatches = @($artifactPages | ForEach-Object { $_.artifacts } | Where-Object { $_.name -ceq $selectionName })
    if ($artifactMatches.Count -ne 1) {
        throw (New-LowerTierCiConfirmedRejectionException "Missing or duplicate lower-tier CI selection artifact: $selectionName.")
    }
    $selectionArtifact = $artifactMatches[0]
    if ([string]$selectionArtifact.id -cnotmatch '^[1-9][0-9]*\z' -or
        $selectionArtifact.name -cne $selectionName -or
        $selectionArtifact.expired -isnot [bool] -or $selectionArtifact.expired -or
        $selectionArtifact.size_in_bytes -le 0 -or
        $selectionArtifact.workflow_run.id -ne $CiRunId -or
        $selectionArtifact.workflow_run.head_sha -cne $Revision) {
        throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI selection artifact $selectionName is expired, unavailable or mismatched.")
    }
    if ($runAttempt.Contains('repository') -and $runAttempt.repository.Contains('id') -and
        $selectionArtifact.workflow_run.Contains('repository_id') -and
        $selectionArtifact.workflow_run.repository_id -ne $runAttempt.repository.id) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection artifact repository ID does not match the authenticated run.')
    }
    if ($runAttempt.head_repository.Contains('id') -and
        $selectionArtifact.workflow_run.Contains('head_repository_id') -and
        $selectionArtifact.workflow_run.head_repository_id -ne $runAttempt.head_repository.id) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection artifact head repository ID does not match the authenticated run.')
    }

    New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
    $selectionDir = Join-Path $WorkingDirectory "ci-selection-$CiRunId-$CiRunAttempt"
    if (Test-Path -LiteralPath $selectionDir) { Remove-Item -LiteralPath $selectionDir -Recurse -Force }
    & $DownloadArtifact $Repository ([string]$selectionArtifact.id) $selectionDir
    foreach ($entry in @(Get-ChildItem -LiteralPath $selectionDir -Recurse -Force)) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection artifact must not contain filesystem links.')
        }
    }
    $selectionPath = Join-Path $selectionDir 'selection.json'
    if (!(Test-Path -LiteralPath $selectionPath -PathType Leaf)) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection artifact lacks selection.json.')
    }
    $selectionJsonSha256 = Get-FileSha256Lower $selectionPath
    $selection = $null
    try {
        $selection = Get-Content -LiteralPath $selectionPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 30
    } catch {
        throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI selection.json is not valid JSON: $($_.Exception.Message)")
    }

    if ($selection -isnot [Collections.IDictionary] -or
        ($selection.schemaVersion -isnot [int] -and $selection.schemaVersion -isnot [long]) -or
        $selection.schemaVersion -ne $acceptancePolicy.selectionSchemaVersion -or
        $selection.contractVersion -cne $acceptancePolicy.version -or
        !$selection.Contains('tier') -or $selection.tier -cne $acceptancePolicy.tier -or
        $selection.repository -cne $Repository -or
        $selection.revision -cne $Revision -or
        $selection.runHeadRevision -cne $Revision -or
        $selection.runId -cne [string]$CiRunId -or
        $selection.consumingAttempt -cne [string]$CiRunAttempt -or
        $selection.accepted -isnot [bool] -or !$selection.accepted -or
        $selection.hasReusedWorkers -isnot [bool] -or
        @($selection.errors).Count -ne 0) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection record is rejected, incomplete or mismatched to this candidate/run/attempt.')
    }

    if (!$selection.Contains('sourcePolicies') -or $selection.sourcePolicies -isnot [Collections.IDictionary] -or
        $selection.sourcePolicies.acceptance -cne $sourcePolicies.acceptance -or
        $selection.sourcePolicies.core -cne $sourcePolicies.core -or
        $selection.sourcePolicies.desktop -cne $sourcePolicies.desktop -or
        $selection.sourcePolicies.highResolution -cne $sourcePolicies.highResolution) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection sourcePolicies disagree with the authenticated candidate commit.')
    }

    if (!$selection.Contains('selections') -or $selection.selections -isnot [Collections.IDictionary] -or
        $selection.selections.core -cne $acceptancePolicy.coreSelector -or
        $selection.selections.coreSelectionId -cne $acceptancePolicy.coreSelectionId -or
        $selection.selections.filesystem -cne $acceptancePolicy.filesystemSelector -or
        $selection.selections.desktopPeople -cne 'desktop-people' -or
        $selection.selections.desktopWorkspace -cne 'desktop-workspace' -or
        $selection.selections.highResolutionReading -cne 'high-resolution-reading' -or
        $selection.selections.highResolutionContext -cne 'high-resolution-context' -or
        $selection.selections.higherTierGraphExcluded -cne $acceptancePolicy.higherTierGraphSelector -or
        $selection.selections.higherTierGraphSelectionId -cne $acceptancePolicy.higherTierGraphSelectionId) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection tier selectors disagree with the authenticated two-tier contract.')
    }

    if (@($selection.workers).Count -ne $MainValidationLowerTierWorkers.Count) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection does not contain the exact six required workers.')
    }

    $verifiedWorkers = @()
    $reusedCount = 0
    foreach ($def in $MainValidationLowerTierWorkers) {
        $rows = @($selection.workers | Where-Object { $_.worker -ceq $def.worker })
        if ($rows.Count -ne 1) { throw (New-LowerTierCiConfirmedRejectionException "Missing or duplicate lower-tier CI worker row: $($def.worker).") }
        $row = $rows[0]
        $job = $jobByName[$def.job]
        $expectedSelection = Get-LowerTierWorkerSelection $acceptancePolicy.version $def.worker
        if ($row.lane -cne $def.lane -or $row.partition -cne $def.partition -or
            $row.dependencyResult -cne 'success' -or
            $row.effectiveStatus -cne 'completed' -or $row.effectiveResult -cne 'success' -or
            $row.effectiveJobId -ne $job.id -or
            $row.originAuthenticated -isnot [bool] -or !$row.originAuthenticated -or
            $row.accepted -isnot [bool] -or !$row.accepted -or
            !$row.Contains('selection') -or $row.selection -cne $expectedSelection -or
            $row.producerAttempt -isnot [string] -or $row.producerAttempt -cnotmatch '^[1-9][0-9]*\z' -or
            [long]$row.producerAttempt -gt $CiRunAttempt -or
            $row.originAttempt -cne $row.producerAttempt) {
            throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI worker '$($def.worker)' failed origin, selection or effective-job authentication.")
        }
        $expectedExecution = if ($row.producerAttempt -ceq [string]$CiRunAttempt) { 'new' } else { 'reused' }
        if ($row.execution -cne $expectedExecution) {
            throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI worker '$($def.worker)' execution state disagrees with its producer attempt.")
        }
        if ($expectedExecution -ceq 'reused') { $reusedCount++ }
        $isNative = -not [string]::IsNullOrEmpty($def.partition)
        $artifactId = if ($row.Contains('artifactId') -and $null -ne $row.artifactId -and $row.artifactId -cne '') { [string]$row.artifactId } else { $null }
        $artifactName = if ($row.Contains('artifactName') -and $null -ne $row.artifactName -and $row.artifactName -cne '') { [string]$row.artifactName } else { $null }
        if ($isNative -or $artifactId) {
            if (!$artifactId -or $artifactId -cnotmatch '^[1-9][0-9]*\z' -or
                $artifactName -cne "$($def.worker)-attempt-$($row.producerAttempt)") {
                throw (New-LowerTierCiConfirmedRejectionException "Lower-tier CI worker '$($def.worker)' lacks valid producer artifact identity.")
            }
        }
        $verifiedWorkers += [ordered]@{
            worker = $def.worker
            lane = $def.lane
            partition = $def.partition
            selection = $expectedSelection
            producerAttempt = $row.producerAttempt
            execution = $expectedExecution
            effectiveJobId = $job.id
            artifactId = $artifactId
            artifactName = $artifactName
            originAuthenticated = $true
            accepted = $true
            cohortSampleEligible = $false
        }
    }
    if (($reusedCount -gt 0) -ne $selection.hasReusedWorkers) {
        throw (New-LowerTierCiConfirmedRejectionException 'Lower-tier CI selection hasReusedWorkers flag disagrees with worker producer attempts.')
    }

    return [ordered]@{
        workflowPath = '.github/workflows/ci.yml'
        repository = $Repository
        revision = $Revision
        runHeadRevision = $Revision
        runId = [string]$CiRunId
        consumingAttempt = [string]$CiRunAttempt
        contractVersion = $acceptancePolicy.version
        tier = $acceptancePolicy.tier
        accepted = $true
        hasReusedWorkers = ($reusedCount -gt 0)
        selectionArtifactId = [string]$selectionArtifact.id
        selectionArtifactName = $selectionName
        selectionArtifactDigest = if ($selectionArtifact.Contains('digest')) { $selectionArtifact.digest } else { $null }
        selectionJsonSha256 = $selectionJsonSha256
        ciGateJobId = $jobByName['CI'].id
        sourcePolicies = $sourcePolicies
        selections = [ordered]@{
            tier = $acceptancePolicy.tier
            core = $acceptancePolicy.coreSelector
            coreSelectionId = $acceptancePolicy.coreSelectionId
            filesystem = $acceptancePolicy.filesystemSelector
            desktopPeople = 'desktop-people'
            desktopWorkspace = 'desktop-workspace'
            highResolutionReading = 'high-resolution-reading'
            highResolutionContext = 'high-resolution-context'
            higherTierGraphExcluded = $acceptancePolicy.higherTierGraphSelector
        }
        workers = $verifiedWorkers
    }
}

function Read-HigherTierGraphEvidence {
    param(
        [Parameter(Mandatory)][string]$Revision,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Jobs,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Artifacts,
        [Parameter(Mandatory)][Collections.IDictionary]$Collection,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi,
        [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory },
        [string]$ExpectedJobName,
        [switch]$AllowPrefixedJobName
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Higher-tier graph verification requires an exact 40-character candidate revision.'
    }
    $matchedJobs = @(if ($ExpectedJobName) {
        $Jobs | Where-Object { $_.name -ceq $ExpectedJobName }
    } elseif ($AllowPrefixedJobName) {
        $prefixed = @($Jobs | Where-Object { $_.name -cmatch ('(^| / )' + [regex]::Escape($HigherTierGraphJobName) + '$') })
        $executed = @($prefixed | Where-Object { $_.conclusion -cne 'skipped' })
        if ($executed.Count -gt 0) { $executed } else { $prefixed }
    } else {
        $Jobs | Where-Object { $_.name -ceq $HigherTierGraphJobName }
    })
    if ($matchedJobs.Count -ne 1) {
        throw 'Missing or duplicate higher-tier graph job; the moved 10,001-Person graph test must execute exactly once.'
    }
    $job = $matchedJobs[0]
    if ($job.status -cne 'completed' -or $job.conclusion -cne 'success' -or
        ($job.id -isnot [int] -and $job.id -isnot [long]) -or $job.id -le 0 -or
        !$job.Contains('runner_id') -or ($job.runner_id -isnot [int] -and $job.runner_id -isnot [long]) -or $job.runner_id -le 0) {
        throw "Higher-tier graph job did not succeed with valid hosted execution identity ($($job.status)/$($job.conclusion))."
    }

    $artifactName = "higher-tier-graph-$Revision-$ValidationRunId-$ValidationRunAttempt"
    $matchedArtifacts = @($Artifacts | Where-Object { $_.name -ceq $artifactName })
    if ($matchedArtifacts.Count -ne 1) {
        throw "Missing or duplicate higher-tier graph artifact: $artifactName."
    }
    $artifact = $matchedArtifacts[0]
    if ([string]$artifact.id -cnotmatch '^[1-9][0-9]*\z' -or
        $artifact.name -cne $artifactName -or
        $artifact.expired -isnot [bool] -or $artifact.expired -or
        $artifact.size_in_bytes -le 0 -or
        $artifact.workflow_run.id -ne $ValidationRunId -or
        $artifact.workflow_run.head_sha -cne $Collection.head_sha) {
        throw "Higher-tier graph artifact $artifactName is expired, unavailable or mismatched to this validation run."
    }

    New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
    $downloadDir = Join-Path $WorkingDirectory "higher-tier-graph-$ValidationRunId-$ValidationRunAttempt"
    if (Test-Path -LiteralPath $downloadDir) { Remove-Item -LiteralPath $downloadDir -Recurse -Force }
    & $DownloadArtifact $Repository ([string]$artifact.id) $downloadDir

    $suiteArgs = @{
        Directory = $downloadDir
        ExpectedRevision = $Revision
        RunId = [string]$ValidationRunId
        RunAttempt = [string]$ValidationRunAttempt
        Repository = $Repository
    }
    if ($GitDirectory) { $suiteArgs.GitDirectory = $GitDirectory }
    elseif ($SourceDirectory) { $suiteArgs.SourceDirectory = $SourceDirectory }
    elseif ($ReadApi) { $suiteArgs.ReadApi = $ReadApi }
    $validated = Assert-HigherTierGraphSuiteResult @suiteArgs

    $resultSha256 = Get-FileSha256Lower (Join-Path $downloadDir 'result.json')
    $trxFiles = @(Get-ChildItem -LiteralPath $validated.run -Filter '*.trx' -File)
    if ($trxFiles.Count -ne 1) { throw 'Expected exactly one validated higher-tier graph TRX file.' }
    $trxSha256 = Get-FileSha256Lower $trxFiles[0].FullName

    return [ordered]@{
        suite = 'higher-tier-graph'
        tier = 'higher-tier-validation'
        contractVersion = $validated.contractVersion
        selectionId = $validated.selectionId
        filter = $validated.filter
        excludedFromLowerTierFilter = $validated.report.excludedFromLowerTierFilter
        requiredTests = @($validated.tests.tests)
        revision = $Revision
        runId = [string]$ValidationRunId
        runAttempt = [string]$ValidationRunAttempt
        jobId = $job.id
        runnerId = $job.runner_id
        invocationId = $validated.report.invocationId
        runDirectory = $validated.report.runDirectory
        outcome = 'success'
        testsPassed = $validated.tests.passed
        testsTotal = $validated.tests.total
        executionSeconds = $validated.report.executionSeconds
        ceilingSeconds = $validated.report.ceilingSeconds
        artifactId = [string]$artifact.id
        artifactName = $artifactName
        artifactDigest = if ($artifact.Contains('digest')) { $artifact.digest } else { $null }
        resultJsonSha256 = $resultSha256
        trxSha256 = $trxSha256
        countedAsCohortSample = $false
    }
}

function Assert-MainValidationSkippedNonExecution {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Run,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$JobPages,
        [string]$Repository = $FilesystemHealthRepository
    )
    if ($Run.status -cne 'completed' -or $Run.conclusion -cne 'skipped' -or
        $Run.path -cne $MainValidationWorkflowPath -or $Run.event -cne 'workflow_run' -or
        !$Run.Contains('head_repository') -or $Run.head_repository.full_name -cne $Repository -or
        $Run.head_sha -cnotmatch '^[0-9a-f]{40}\z' -or
        ($Run.id -isnot [int] -and $Run.id -isnot [long]) -or $Run.id -le 0 -or
        ($Run.run_attempt -isnot [int] -and $Run.run_attempt -isnot [long]) -or $Run.run_attempt -le 0) {
        throw 'Skipped Main validation nonexecution requires a completed skipped trusted workflow_run attempt.'
    }
    $jobs = @($JobPages | ForEach-Object { $_.jobs })
    if ($jobs.Count -eq 0 -or
        @($JobPages | Where-Object {
            !$_.Contains('total_count') -or
            ($_.total_count -isnot [int] -and $_.total_count -isnot [long]) -or
            $_.total_count -ne $jobs.Count
        }).Count -ne 0 -or
        @($jobs | Where-Object { $_.name -ceq 'plan' }).Count -ne 1 -or
        @($jobs | ForEach-Object { $_.id } | Sort-Object -Unique).Count -ne $jobs.Count -or
        @($jobs | Where-Object {
            ($_.id -isnot [int] -and $_.id -isnot [long]) -or $_.id -le 0 -or
            $_.status -cne 'completed' -or $_.conclusion -cne 'skipped' -or
            @($_.steps).Count -ne 0
        }).Count -ne 0) {
        throw 'Skipped Main validation does not have complete, entirely nonexecuted exact-attempt jobs; candidate qualification remains unavailable.'
    }
    $summary = @(
        '### Main validation not executed'
        ''
        "No Main validation cohort was executed for ``$($Run.head_sha)`` (run $($Run.id)/$($Run.run_attempt)): the exact-attempt plan and all jobs were skipped."
        'Candidate qualification remains unavailable; zero measurements, no qualification record, and no reference baseline were created. Original historical verdicts remain unchanged.'
    ) -join "`n"
    return [ordered]@{
        executed = $false
        qualified = $false
        referenceCreated = $false
        measurementsCount = 0
        runId = [string]$Run.id
        runAttempt = [string]$Run.run_attempt
        revision = $Run.head_sha
        jobCount = $jobs.Count
        summary = $summary
    }
}

function Get-MainQualificationPath($Record) {
    return "qualifications/$($Record.revision)/$($Record.higherTierValidation.runId)/$($Record.higherTierValidation.runAttempt).json"
}

function Get-MainQualificationComparisonState([string]$TimingHealth) {
    switch -CaseSensitive ($TimingHealth) {
        'green' { return 'compared-green' }
        'yellow' { return 'compared-yellow' }
        'unbaselined' { return 'unbaselined' }
        'inconclusive' { return 'inconclusive' }
        default { throw "Unsupported qualifying cohort timingHealth: $TimingHealth." }
    }
}

function Get-MainQualificationPayloadDigest([Collections.IDictionary]$Record) {
    $copy = $Record | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    if ($copy.Contains('evidenceDigests') -and $copy.evidenceDigests -is [Collections.IDictionary]) {
        $copy.evidenceDigests.Remove('qualificationPayloadSha256')
    }
    return Get-CanonicalJsonSha256Lower $copy
}

function Get-MainQualificationRecordTypes {
    $types = @{
        'main-qualification' = @{
            PathPattern = '^qualifications/[0-9a-f]{40}/[1-9][0-9]*/[1-9][0-9]*\.json$'
            GetPath = { param($record) Get-MainQualificationPath $record }
            Validate = { param($record, $path) Assert-MainQualificationRecord -Record $record -Path $path }
            ValidateHistory = { param($history) Assert-MainQualificationHistory -History $history }
        }
    }
    foreach ($entry in (Get-MainValidationQueueRecordTypes).GetEnumerator()) { $types[$entry.Key] = $entry.Value }
    return $types
}

function Resolve-MainValidationTarget {
    param(
        [Parameter(Mandatory)][ValidateSet('diagnostic-nightly', 'diagnostic-manual')][string]$Authority,
        [string]$TargetRef,
        [string]$Revision,
        [string]$DefaultBranch = 'main',
        [string]$DefaultRevision,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi
    )
    function Resolve-BranchSha([string]$BranchName) {
        $normalized = $BranchName -creplace '^refs/heads/', ''
        if ([string]::IsNullOrWhiteSpace($normalized) -or $normalized -cmatch '\s|\.\.|[\x00-\x1f\x7f~^:?*\[\\]') {
            throw "Invalid pushed branch name: $BranchName."
        }
        if ($GitDirectory -or (!$ReadApi -and $SourceDirectory)) {
            [string[]]$gitArgs = if ($GitDirectory) { @("--git-dir=$GitDirectory") } else { @('-C', $SourceDirectory) }
            $sha = (& git @gitArgs rev-parse --verify "refs/heads/$normalized^{commit}" 2>$null)
            if ($LASTEXITCODE -ne 0 -or !$sha -or $sha.Trim() -cnotmatch '^[0-9a-f]{40}\z') {
                throw "Pushed branch '$normalized' could not be resolved to an exact commit."
            }
            return [ordered]@{ revision = $sha.Trim(); sourceBranch = $normalized }
        }
        $encoded = [Uri]::EscapeDataString($normalized).Replace('%2F', '/')
        $ref = Invoke-MainValidationApi "repos/$Repository/git/ref/heads/$encoded" $false $ReadApi
        if (!$ref -or !$ref.Contains('object') -or $ref.object.sha -cnotmatch '^[0-9a-f]{40}\z') {
            throw "Pushed branch '$normalized' could not be resolved on GitHub."
        }
        return [ordered]@{ revision = $ref.object.sha; sourceBranch = $normalized }
    }

    function Assert-CommitExists([string]$Sha) {
        if ($Sha -cnotmatch '^[0-9a-f]{40}\z') {
            throw "Diagnostic target revision must be an exact 40-character commit SHA: $Sha."
        }
        if ($GitDirectory -or (!$ReadApi -and $SourceDirectory)) {
            [string[]]$gitArgs = if ($GitDirectory) { @("--git-dir=$GitDirectory") } else { @('-C', $SourceDirectory) }
            $null = & git @gitArgs cat-file -e "$Sha^{commit}" 2>$null
            if ($LASTEXITCODE -ne 0) {
                throw "Target commit '$Sha' does not exist in the repository."
            }
            return
        }
        $commit = Invoke-MainValidationApi "repos/$Repository/git/commits/$Sha" $false $ReadApi
        if (!$commit -or $commit.sha -cne $Sha) {
            throw "Target commit '$Sha' could not be authenticated in $Repository."
        }
    }

    if ($Authority -ceq 'diagnostic-nightly') {
        $resolved = Resolve-BranchSha 'main'
        if ($Revision -and $Revision -cne $resolved.revision) {
            throw 'Diagnostic nightly must target current main tip.'
        }
        return [ordered]@{ revision = $resolved.revision; sourceBranch = 'main'; authority = 'diagnostic-nightly' }
    }

    $trimmedRef = if ($TargetRef) { $TargetRef.Trim() } else { '' }
    $trimmedRev = if ($Revision) { $Revision.Trim().ToLowerInvariant() } else { '' }

    if ($trimmedRef -and $trimmedRev) {
        $resolved = Resolve-BranchSha $trimmedRef
        Assert-CommitExists $trimmedRev
        if ($resolved.revision -cne $trimmedRev) {
            throw "Manual diagnostic target_ref '$trimmedRef' ($($resolved.revision)) disagrees with explicit revision '$trimmedRev'."
        }
        return [ordered]@{ revision = $trimmedRev; sourceBranch = $resolved.sourceBranch; authority = 'diagnostic-manual' }
    }
    if ($trimmedRef) {
        $resolved = Resolve-BranchSha $trimmedRef
        return [ordered]@{ revision = $resolved.revision; sourceBranch = $resolved.sourceBranch; authority = 'diagnostic-manual' }
    }
    if ($trimmedRev) {
        Assert-CommitExists $trimmedRev
        $branch = if (![string]::IsNullOrWhiteSpace($DefaultBranch)) { $DefaultBranch -creplace '^refs/heads/', '' } else { 'detached' }
        return [ordered]@{ revision = $trimmedRev; sourceBranch = $branch; authority = 'diagnostic-manual' }
    }
    if ($DefaultRevision) {
        $normDefault = $DefaultRevision.Trim().ToLowerInvariant()
        Assert-CommitExists $normDefault
        $branch = if (![string]::IsNullOrWhiteSpace($DefaultBranch)) { $DefaultBranch -creplace '^refs/heads/', '' } else { 'main' }
        return [ordered]@{ revision = $normDefault; sourceBranch = $branch; authority = 'diagnostic-manual' }
    }
    $fallback = Resolve-BranchSha $(if (![string]::IsNullOrWhiteSpace($DefaultBranch)) { $DefaultBranch } else { 'main' })
    return [ordered]@{ revision = $fallback.revision; sourceBranch = $fallback.sourceBranch; authority = 'diagnostic-manual' }
}

function Read-DiagnosticValidationProof {
    param(
        [Parameter(Mandatory)][string]$ExpectedRevision,
        [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$ValidationRunId,
        [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$ValidationRunAttempt,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi,
        [scriptblock]$DownloadArtifact = { param($Repo, $ArtifactId, $Directory) Receive-CiArtifact $Repo $ArtifactId $Directory }
    )
    if ($ExpectedRevision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Diagnostic validation verification requires an exact 40-character candidate revision.'
    }
    $run = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/attempts/$ValidationRunAttempt" $false $ReadApi
    if (!$run -or $run.id -ne $ValidationRunId -or $run.run_attempt -ne $ValidationRunAttempt -or
        !(Test-MainValidationDiagnosticRun -Run $run -Repository $Repository) -or
        $run.status -cne 'completed' -or $run.conclusion -cne 'success') {
        throw 'Diagnostic validation proof requires a completed passing diagnostic Main validation run.'
    }

    $artifactName = "main-validation-qualification-$ValidationRunId-$ValidationRunAttempt"
    $artifactPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ValidationRunId/artifacts?per_page=100" $true $ReadApi
    $matched = @($artifactPages | ForEach-Object { $_.artifacts } | Where-Object { $_.name -ceq $artifactName })
    if ($matched.Count -ne 1) {
        throw "Missing or duplicate diagnostic validation artifact: $artifactName."
    }
    $art = $matched[0]
    if ([string]$art.id -cnotmatch '^[1-9][0-9]*\z' -or
        $art.expired -isnot [bool] -or $art.expired -or
        $art.size_in_bytes -le 0 -or
        $art.workflow_run.id -ne $ValidationRunId -or
        $art.workflow_run.head_sha -cne $run.head_sha) {
        throw "Diagnostic validation artifact $artifactName is expired, unavailable or mismatched."
    }

    New-Item -ItemType Directory -Path $WorkingDirectory -Force | Out-Null
    $dest = Join-Path $WorkingDirectory "diag-proof-$ValidationRunId-$ValidationRunAttempt"
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    & $DownloadArtifact $Repository ([string]$art.id) $dest
    foreach ($entry in @(Get-ChildItem -LiteralPath $dest -Recurse -Force)) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Diagnostic validation artifact must not contain filesystem links.'
        }
    }
    $qualPath = Join-Path $dest 'qualification.json'
    if (!(Test-Path -LiteralPath $qualPath -PathType Leaf)) {
        throw 'Diagnostic validation artifact lacks qualification.json.'
    }
    $diagCopyPath = Join-Path $dest 'diagnostic-validation.json'
    if (Test-Path -LiteralPath $diagCopyPath -PathType Leaf) {
        if ((Get-FileSha256Lower $qualPath) -cne (Get-FileSha256Lower $diagCopyPath)) {
            throw 'Diagnostic validation artifact qualification.json and diagnostic-validation.json disagree.'
        }
    }
    $candidateRecord = Get-Content -LiteralPath $qualPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    if ($candidateRecord.recordType -cne 'diagnostic-validation' -or
        $candidateRecord.authority -cnotin @('diagnostic-nightly', 'diagnostic-manual') -or
        $candidateRecord.authoritative -or $candidateRecord.productionQualified -or $candidateRecord.referenceEligible) {
        throw 'Artifact does not contain a strictly non-publishing diagnostic-validation record.'
    }

    $proofArgs = @{
        ExpectedRevision = $ExpectedRevision
        CandidateRecord = $candidateRecord
        ValidationRunId = $ValidationRunId
        ValidationRunAttempt = $ValidationRunAttempt
        Repository = $Repository
        AllowDiagnostic = $true
    }
    if ($GitDirectory) { $proofArgs.GitDirectory = $GitDirectory }
    elseif ($SourceDirectory) { $proofArgs.SourceDirectory = $SourceDirectory }
    if ($ReadApi) { $proofArgs.ReadApi = $ReadApi }
    return Assert-MainQualificationProof @proofArgs
}

function New-MainQualificationRecord {
    param(
        [Collections.IDictionary]$LowerTierCi,
        [Parameter(Mandatory)][Collections.IDictionary]$HigherTierGraph,
        [Parameter(Mandatory)][Collections.IDictionary]$CohortRecord,
        [Collections.IDictionary]$CohortDecisionRecord,
        [string]$CohortCommit,
        [Parameter(Mandatory)][Collections.IDictionary]$Collection,
        [Parameter(Mandatory)][string]$ControllerRevision,
        [ValidateSet('trusted-main-push', 'diagnostic-nightly', 'diagnostic-manual')][string]$Authority = 'trusted-main-push',
        [Collections.IDictionary]$SourcePolicies,
        [string]$MainRevision,
        [string]$BootstrapRevision,
        [string]$HistorySnapshot,
        [string]$SourceBranch = 'main',
        [Collections.IDictionary]$QueueClaim,
        [Collections.IDictionary]$QueueEnqueue,
        [string]$Repository = $FilesystemHealthRepository
    )
    $authoritative = $Authority -ceq 'trusted-main-push'
    $revision = $CohortRecord.revision
    $valRunId = [string]$Collection.id
    $valRunAttempt = [string]$Collection.run_attempt
    $policies = if ($SourcePolicies) { $SourcePolicies }
        elseif ($LowerTierCi -and $LowerTierCi.Contains('sourcePolicies')) { $LowerTierCi.sourcePolicies }
        else { throw 'Qualification record requires authenticated candidate sourcePolicies.' }

    $cohortEval = if ($CohortRecord.Contains('timingEvaluation')) { $CohortRecord.timingEvaluation } else { $null }
    if (!$cohortEval -or $cohortEval.blocking -or $CohortRecord.validation -cne 'success' -or
        $CohortRecord.richScaleAcceptance -cne 'complete' -or $CohortRecord.unexpectedExecutions) {
        throw 'Cannot emit a qualification record for a failed, incomplete, unexpected or policy-blocked cohort.'
    }
    $sampleCount = @($CohortRecord.samples).Count
    $extended = $sampleCount -eq 5
    $decisionCohort = if ($CohortDecisionRecord) {
        if ($CohortDecisionRecord.Contains('cohort')) { $CohortDecisionRecord.cohort } else { $CohortDecisionRecord }
    } else { $null }
    $extraRequested = @(if ($decisionCohort) { @($decisionCohort.extraSamples) }
        elseif ($extended) { @(4, 5) } else { @() })
    if (($extended -and ($extraRequested -join ',') -cne '4,5') -or
        (!$extended -and ($sampleCount -ne 3 -or @($extraRequested).Count -ne 0))) {
        throw 'Cohort sample count disagrees with the preserved three-sample extension decision.'
    }
    if ($CohortRecord.Contains('extraSamples') -and @($CohortRecord.extraSamples).Count -ne 0) {
        throw 'Qualification cannot be issued while policy-requested fourth and fifth samples remain pending.'
    }

    $sampleIdentities = @()
    foreach ($s in $CohortRecord.samples) {
        $sampleIdentities += [ordered]@{
            number = [int]$s.number
            validation = $s.validation
            seriesKey = $s.seriesKey
            richSeriesKey = $s.rich.seriesKey
            nonUi = [ordered]@{
                jobId = $s.jobId
                runnerId = $s.runnerId
                invocationId = $s.invocationId
                artifactId = [string]$s.evidence.artifactId
                artifactDigest = $s.evidence.digest
                executionSeconds = $s.measurements.executionSeconds
            }
            prefix = [ordered]@{
                jobId = $s.rich.prefix.jobId
                runnerId = $s.rich.prefix.runnerId
                invocationId = $s.rich.prefix.invocationId
                artifactId = [string]$s.rich.prefix.evidence.artifactId
                artifactDigest = $s.rich.prefix.evidence.digest
                executionSeconds = $s.rich.prefix.report.executionSeconds
                handoffSha256 = $s.rich.prefix.report.handoffSha256
            }
            tail = [ordered]@{
                jobId = $s.rich.tail.jobId
                runnerId = $s.rich.tail.runnerId
                invocationId = $s.rich.tail.invocationId
                artifactId = [string]$s.rich.tail.evidence.artifactId
                artifactDigest = $s.rich.tail.evidence.digest
                executionSeconds = $s.rich.tail.report.executionSeconds
                handoffSha256 = $s.rich.tail.report.handoffSha256
            }
            union = [ordered]@{
                jobId = $s.rich.union.jobId
                runnerId = $s.rich.union.runnerId
                invocationId = $s.rich.union.invocationId
                artifactId = [string]$s.rich.union.evidence.artifactId
                artifactDigest = $s.rich.union.evidence.digest
            }
        }
    }

    $cohortRecordSha256 = Get-CanonicalJsonSha256Lower $CohortRecord
    $samplesSummarySha256 = Get-CanonicalJsonSha256Lower $sampleIdentities
    $comparisonState = Get-MainQualificationComparisonState $CohortRecord.timingHealth
    $referenceEligible = $authoritative -and ($CohortRecord.eligibility -ceq 'eligible')
    $sourceEvent = if ($authoritative) { 'push' } elseif ($Authority -ceq 'diagnostic-nightly') { 'schedule' } else { 'workflow_dispatch' }

    $lowerTierSummary = if ($LowerTierCi) {
        [ordered]@{
            workflowPath = $LowerTierCi.workflowPath
            repository = $LowerTierCi.repository
            revision = $LowerTierCi.revision
            runHeadRevision = $LowerTierCi.runHeadRevision
            runId = $LowerTierCi.runId
            consumingAttempt = $LowerTierCi.consumingAttempt
            contractVersion = $LowerTierCi.contractVersion
            tier = $LowerTierCi.tier
            accepted = $true
            hasReusedWorkers = [bool]$LowerTierCi.hasReusedWorkers
            selectionArtifactId = $LowerTierCi.selectionArtifactId
            selectionArtifactName = $LowerTierCi.selectionArtifactName
            selectionArtifactDigest = $LowerTierCi.selectionArtifactDigest
            selectionJsonSha256 = $LowerTierCi.selectionJsonSha256
            ciGateJobId = $LowerTierCi.ciGateJobId
            workers = @($LowerTierCi.workers)
        }
    } else { $null }

    $acceptancePolicy = Get-ApprovedCiAcceptancePolicy $policies.acceptance
    $record = [ordered]@{
        schemaVersion = 1
        recordType = if ($authoritative) { 'main-qualification' } else { 'diagnostic-validation' }
        qualificationVersion = $MainQualificationVersion
        repository = $Repository
        revision = $revision
        authority = $Authority
        authoritative = $authoritative
        productionQualified = $authoritative
        referenceEligible = $referenceEligible
        verdict = if ($authoritative) { 'qualified' } else { 'diagnostic-passed' }
        issuedAt = [DateTimeOffset]::UtcNow.ToString('O')
        sourceEvent = $sourceEvent
        sourceBranch = $SourceBranch
        sourceRepository = $Repository
        controller = [ordered]@{
            workflowPath = $MainValidationWorkflowPath
            workflowName = $MainValidationWorkflowName
            controllerRevision = $ControllerRevision
            mainRevision = if ($authoritative) { $MainRevision } else { $null }
            bootstrapRevision = if ($authoritative) { $BootstrapRevision } else { $null }
            historySnapshot = if ($authoritative) { $HistorySnapshot } else { $null }
        }
        sourcePolicies = [ordered]@{
            acceptance = $policies.acceptance
            timing = $policies.timing
            core = $policies.core
            desktop = $policies.desktop
            highResolution = $policies.highResolution
            noteTyping = $policies.noteTyping
        }
        selections = [ordered]@{
            lowerTier = [ordered]@{
                tier = $acceptancePolicy.tier
                core = $acceptancePolicy.coreSelector
                coreSelectionId = $acceptancePolicy.coreSelectionId
                filesystem = $acceptancePolicy.filesystemSelector
                desktopPeople = 'desktop-people'
                desktopWorkspace = 'desktop-workspace'
                highResolutionReading = 'high-resolution-reading'
                highResolutionContext = 'high-resolution-context'
                higherTierGraphExcluded = $acceptancePolicy.higherTierGraphSelector
            }
            higherTier = [ordered]@{
                tier = 'higher-tier-validation'
                graphSelectionId = $acceptancePolicy.higherTierGraphSelectionId
                graphFilter = $acceptancePolicy.higherTierGraphSelector
                graphTests = @($acceptancePolicy.higherTierGraphTests)
                nonUiFilter = 'Category=Performance'
                nonUiTests = @('OrgExplorer.Persistence.Tests.ScaleWorkflowTests.Ten_thousand_People_keep_complete_durable_current_and_frozen_context_through_mutations_and_delivery')
                richScaleMode = 'isolated-workers'
                richScaleWorkers = @('prefix', 'tail', 'union')
            }
        }
        lowerTierCi = $lowerTierSummary
        higherTierValidation = [ordered]@{
            workflowPath = if (!$authoritative -and $Authority -ceq 'diagnostic-manual' -and $Collection.Contains('path') -and $Collection.path -ceq '.github/workflows/ci.yml') { '.github/workflows/ci.yml' } else { $MainValidationWorkflowPath }
            repository = $Repository
            revision = $revision
            runId = $valRunId
            runAttempt = $valRunAttempt
            event = $Collection.event
            url = "https://github.com/$Repository/actions/runs/$valRunId/attempts/$valRunAttempt"
        }
        higherTierGraph = $HigherTierGraph
        cohort = [ordered]@{
            cohortId = $CohortRecord.cohortId
            recordPath = if ($authoritative) { "rich-scale-cohorts/$revision/$valRunId/$valRunAttempt.json" } else { $null }
            recordCommit = if ($authoritative) { $CohortCommit } else { $null }
            recordSha256 = $cohortRecordSha256
            decisionPath = if ($authoritative) { "timing-decisions/$revision/$valRunId/$valRunAttempt/3.json" } else { $null }
            planPath = if ($authoritative) { "timing-plans/$revision/$valRunId/$valRunAttempt.json" } else { $null }
            policyVersion = $CohortRecord.policyVersion
            sourcePolicyVersion = if ($CohortRecord.Contains('sourcePolicyVersion')) { $CohortRecord.sourcePolicyVersion } else { $policies.timing }
            sourcePolicyCompatible = $true
            validation = $CohortRecord.validation
            richScaleAcceptance = $CohortRecord.richScaleAcceptance
            blocking = $false
            timingHealth = $CohortRecord.timingHealth
            comparisonState = $comparisonState
            eligibility = $CohortRecord.eligibility
            referenceEligible = $referenceEligible
            referenceRevision = if ($CohortRecord.reference) { $CohortRecord.reference.revision } else { $null }
            referenceCohortId = if ($CohortRecord.reference) { $CohortRecord.reference.cohortId } else { $null }
            sampleCount = $sampleCount
            requestedSamples = [int]$CohortRecord.requestedSamples
            extended = $extended
            extraSamplesRequested = @($extraRequested)
            unexpectedExecutions = $false
            reliability = $CohortRecord.reliability
            samples = $sampleIdentities
        }
        evidenceDigests = [ordered]@{
            lowerTierSelectionSha256 = if ($LowerTierCi) { $LowerTierCi.selectionJsonSha256 } else { $null }
            higherTierGraphResultSha256 = $HigherTierGraph.resultJsonSha256
            higherTierGraphTrxSha256 = $HigherTierGraph.trxSha256
            cohortRecordSha256 = $cohortRecordSha256
            samplesSummarySha256 = $samplesSummarySha256
            qualificationPayloadSha256 = ''
        }
    }
    if ($QueueClaim -or $QueueEnqueue) {
        if (!$QueueClaim -or !$QueueEnqueue) {
            throw 'Queue provenance on qualification record requires both QueueClaim and QueueEnqueue.'
        }
        $record.queue = [ordered]@{
            queueVersion = $MainValidationQueueVersion
            claimSeq = [int]$QueueClaim.claimSeq
            entryKind = $QueueClaim.entryKind
            entryId = $QueueClaim.entryId
            enqueuePath = $QueueClaim.enqueuePath
            enqueueTriggerEvent = $QueueEnqueue.triggerEvent
            enqueueRunId = $QueueEnqueue.triggerRunId
            enqueueRunAttempt = $QueueEnqueue.triggerRunAttempt
        }
    }
    $record.evidenceDigests.qualificationPayloadSha256 = Get-MainQualificationPayloadDigest $record
    Assert-MainQualificationRecord -Record $record -AllowDiagnostic:(!$authoritative)
    return $record
}

function Assert-MainQualificationRecord {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Record,
        [string]$Path,
        [switch]$AllowDiagnostic
    )
    if (($Record.schemaVersion -isnot [int] -and $Record.schemaVersion -isnot [long]) -or
        $Record.schemaVersion -ne 1 -or
        $Record.qualificationVersion -cne $MainQualificationVersion -or
        $Record.repository -cne $FilesystemHealthRepository -or
        $Record.revision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Malformed qualification schema, version, repository or revision.'
    }
    Assert-HealthDate $Record.issuedAt 'qualification issuedAt'

    $isAuthoritative = $Record.authority -ceq 'trusted-main-push'
    $isDiagnostic = $Record.authority -cin @('diagnostic-nightly', 'diagnostic-manual')
    if (!$isAuthoritative -and !$isDiagnostic) {
        throw "Unsupported qualification authority: $($Record.authority)."
    }
    if ($isDiagnostic -and (!$AllowDiagnostic -or $Path)) {
        throw 'Diagnostic validation records have no production qualification or main-push authority.'
    }
    if ($Record.authoritative -isnot [bool] -or $Record.authoritative -ne $isAuthoritative -or
        $Record.productionQualified -isnot [bool] -or $Record.productionQualified -ne $isAuthoritative -or
        $Record.referenceEligible -isnot [bool] -or
        ($isDiagnostic -and $Record.referenceEligible)) {
        throw 'Qualification authority flags are inconsistent or grant unauthorized production/reference authority.'
    }
    if ($isAuthoritative) {
        if ($Record.recordType -cne 'main-qualification' -or $Record.verdict -cne 'qualified' -or
            $Record.sourceEvent -cne 'push' -or $Record.sourceBranch -cne 'main' -or
            $Record.sourceRepository -cne $FilesystemHealthRepository) {
            throw 'Authoritative qualification must originate from a trusted main-push event.'
        }
    } else {
        $expectedEvent = if ($Record.authority -ceq 'diagnostic-nightly') { 'schedule' } else { 'workflow_dispatch' }
        if ($Record.recordType -cne 'diagnostic-validation' -or $Record.verdict -cne 'diagnostic-passed' -or
            $Record.sourceEvent -cne $expectedEvent -or [string]::IsNullOrWhiteSpace($Record.sourceBranch) -or
            $Record.sourceRepository -cne $FilesystemHealthRepository) {
            throw 'Diagnostic validation record has invalid source provenance.'
        }
    }

    $ctrl = $Record.controller
    if ($ctrl -isnot [Collections.IDictionary] -or
        $ctrl.workflowPath -cne $MainValidationWorkflowPath -or
        $ctrl.workflowName -cne $MainValidationWorkflowName -or
        $ctrl.controllerRevision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Invalid Main validation controller provenance.'
    }
    if ($isAuthoritative -and ($ctrl.mainRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $ctrl.bootstrapRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $ctrl.historySnapshot -cnotmatch '^[0-9a-f]{40}\z')) {
        throw 'Authoritative qualification lacks verified main, bootstrap or history snapshot provenance.'
    }

    $sp = $Record.sourcePolicies
    if ($sp -isnot [Collections.IDictionary] -or
        $sp.acceptance -cne 'ci-two-tier-v2' -or
        $sp.timing -cnotin @('ci-timing-v2', 'ci-timing-v3', 'ci-timing-v4', 'ci-timing-v5') -or
        $sp.core -cnotin @('core-original-v1', 'core-goal-safety-v2') -or
        $sp.desktop -cnotin @('desktop-original-v1', 'desktop-reading-safety-v2') -or
        $sp.highResolution -cnotin @('high-resolution-original-v1', 'high-resolution-headroom-v2') -or
        $sp.noteTyping -cnotin @('rich-note-original-v1', 'rich-note-continuous-v2')) {
        throw 'Qualification sourcePolicies are missing or unsupported.'
    }

    $acceptancePolicy = Get-ApprovedCiAcceptancePolicy $sp.acceptance
    $sel = $Record.selections
    if ($sel -isnot [Collections.IDictionary] -or
        $sel.lowerTier -isnot [Collections.IDictionary] -or $sel.higherTier -isnot [Collections.IDictionary] -or
        $sel.lowerTier.tier -cne 'lower-tier-ci' -or
        $sel.lowerTier.core -cne $acceptancePolicy.coreSelector -or
        $sel.lowerTier.coreSelectionId -cne $acceptancePolicy.coreSelectionId -or
        $sel.lowerTier.filesystem -cne $acceptancePolicy.filesystemSelector -or
        $sel.lowerTier.desktopPeople -cne 'desktop-people' -or
        $sel.lowerTier.desktopWorkspace -cne 'desktop-workspace' -or
        $sel.lowerTier.highResolutionReading -cne 'high-resolution-reading' -or
        $sel.lowerTier.highResolutionContext -cne 'high-resolution-context' -or
        $sel.lowerTier.higherTierGraphExcluded -cne $acceptancePolicy.higherTierGraphSelector -or
        $sel.higherTier.tier -cne 'higher-tier-validation' -or
        $sel.higherTier.graphSelectionId -cne $acceptancePolicy.higherTierGraphSelectionId -or
        $sel.higherTier.graphFilter -cne $acceptancePolicy.higherTierGraphSelector -or
        (@($sel.higherTier.graphTests) -join "`n") -cne (@($acceptancePolicy.higherTierGraphTests) -join "`n") -or
        $sel.higherTier.nonUiFilter -cne 'Category=Performance' -or
        (@($sel.higherTier.nonUiTests) -join "`n") -cne 'OrgExplorer.Persistence.Tests.ScaleWorkflowTests.Ten_thousand_People_keep_complete_durable_current_and_frozen_context_through_mutations_and_delivery' -or
        $sel.higherTier.richScaleMode -cne 'isolated-workers' -or
        (@($sel.higherTier.richScaleWorkers) -join ',') -cne 'prefix,tail,union') {
        throw 'Qualification lower-tier or higher-tier selection contract is incomplete or mismatched.'
    }

    $htv = $Record.higherTierValidation
    $hasQueue = $Record.Contains('queue') -and $null -ne $Record.queue
    if ($hasQueue) {
        $qMeta = $Record.queue
        $expectedEntryKind = if ($isAuthoritative) { 'main-push' } else { $Record.authority }
        $allowedEnqueueEvents = if ($isAuthoritative) { @('workflow_run', 'schedule') } elseif ($Record.authority -ceq 'diagnostic-nightly') { @('schedule') } else { @('workflow_dispatch') }
        if ($qMeta -isnot [Collections.IDictionary] -or
            $qMeta.queueVersion -cne $MainValidationQueueVersion -or
            ($qMeta.claimSeq -isnot [int] -and $qMeta.claimSeq -isnot [long]) -or $qMeta.claimSeq -le 0 -or
            $qMeta.entryKind -cne $expectedEntryKind -or
            $qMeta.entryId -isnot [string] -or $qMeta.entryId -cnotmatch '^[a-z0-9][a-z0-9-]*\z' -or
            $qMeta.enqueuePath -cne "validation-queue/enqueues/$expectedEntryKind/$($qMeta.entryId).json" -or
            $qMeta.enqueueTriggerEvent -cnotin $allowedEnqueueEvents -or
            $qMeta.enqueueRunId -isnot [string] -or $qMeta.enqueueRunId -cnotmatch '^[1-9][0-9]*\z' -or
            $qMeta.enqueueRunAttempt -isnot [string] -or $qMeta.enqueueRunAttempt -cnotmatch '^[1-9][0-9]*\z') {
            throw 'Qualification queue provenance is malformed or mismatched to its authority.'
        }
    }
    $allowedHtvEvents = if ($isAuthoritative) {
        if ($hasQueue) { @('workflow_run', 'workflow_dispatch') } else { @('workflow_run') }
    } elseif ($Record.authority -ceq 'diagnostic-nightly') {
        if ($hasQueue) { @('schedule', 'workflow_dispatch') } else { @('schedule') }
    } else {
        @('workflow_dispatch')
    }
    $allowedHtvPaths = if ($Record.authority -ceq 'diagnostic-manual') {
        @($MainValidationWorkflowPath, '.github/workflows/ci.yml')
    } else {
        @($MainValidationWorkflowPath)
    }
    if ($htv -isnot [Collections.IDictionary] -or
        $htv.workflowPath -cnotin $allowedHtvPaths -or
        $htv.repository -cne $FilesystemHealthRepository -or
        $htv.revision -cne $Record.revision -or
        $htv.runId -isnot [string] -or $htv.runId -cnotmatch '^[1-9][0-9]*\z' -or
        $htv.runAttempt -isnot [string] -or $htv.runAttempt -cnotmatch '^[1-9][0-9]*\z' -or
        $htv.event -cnotin $allowedHtvEvents -or
        $htv.url -cne "https://github.com/$FilesystemHealthRepository/actions/runs/$($htv.runId)/attempts/$($htv.runAttempt)") {
        throw 'Higher-tier validation run provenance is missing or mismatched.'
    }
    if ($Path -and $Path -cne (Get-MainQualificationPath $Record)) {
        throw 'Qualification path disagrees with its bound candidate, run and attempt.'
    }

    $seenJobs = @{}
    $seenRunners = @{}
    $seenInvocations = @{}
    $seenArtifacts = @{}

    function Add-UniqueIdentity([hashtable]$Map, [string]$Value, [string]$Label) {
        if ($Map.ContainsKey($Value)) {
            throw "Qualification reused or collided $Label identity ($Value); reused lower-tier workers cannot count as cohort samples."
        }
        $Map[$Value] = $true
    }

    $lci = $Record.lowerTierCi
    if ($isAuthoritative -and $null -eq $lci) {
        throw 'Authoritative qualification requires authenticated lower-tier CI provenance.'
    }
    if ($null -ne $lci) {
        if ($lci -isnot [Collections.IDictionary] -or
            $lci.workflowPath -cne '.github/workflows/ci.yml' -or
            $lci.repository -cne $FilesystemHealthRepository -or
            $lci.revision -cne $Record.revision -or
            $lci.runHeadRevision -cne $Record.revision -or
            $lci.runId -isnot [string] -or $lci.runId -cnotmatch '^[1-9][0-9]*\z' -or
            $lci.runId -ceq $htv.runId -or
            $lci.consumingAttempt -isnot [string] -or $lci.consumingAttempt -cnotmatch '^[1-9][0-9]*\z' -or
            $lci.contractVersion -cne 'ci-two-tier-v2' -or
            $lci.tier -cne 'lower-tier-ci' -or
            $lci.accepted -isnot [bool] -or !$lci.accepted -or
            $lci.hasReusedWorkers -isnot [bool] -or
            $lci.selectionArtifactId -isnot [string] -or $lci.selectionArtifactId -cnotmatch '^[1-9][0-9]*\z' -or
            $lci.selectionArtifactName -cne "ci-selection-attempt-$($lci.consumingAttempt)" -or
            $lci.selectionJsonSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
            ($lci.ciGateJobId -isnot [int] -and $lci.ciGateJobId -isnot [long]) -or $lci.ciGateJobId -le 0) {
            throw 'Lower-tier CI provenance in qualification record is incomplete or mismatched.'
        }
        Add-UniqueIdentity $seenJobs ([string]$lci.ciGateJobId) 'lower-tier CI gate jobId'
        Add-UniqueIdentity $seenArtifacts $lci.selectionArtifactId 'lower-tier CI selection artifactId'
        $workers = @($lci.workers)
        if ($workers.Count -ne $MainValidationLowerTierWorkers.Count) {
            throw 'Lower-tier CI provenance lacks the complete six-worker set.'
        }
        $reusedCount = 0
        foreach ($def in $MainValidationLowerTierWorkers) {
            $matched = @($workers | Where-Object { $_.worker -ceq $def.worker })
            if ($matched.Count -ne 1) { throw "Missing or duplicate lower-tier CI worker: $($def.worker)." }
            $w = $matched[0]
            $expectedSel = Get-LowerTierWorkerSelection 'ci-two-tier-v2' $def.worker
            if ($w.lane -cne $def.lane -or $w.partition -cne $def.partition -or
                $w.selection -cne $expectedSel -or
                $w.producerAttempt -isnot [string] -or $w.producerAttempt -cnotmatch '^[1-9][0-9]*\z' -or
                [long]$w.producerAttempt -gt [long]$lci.consumingAttempt -or
                $w.execution -cne $(if ($w.producerAttempt -ceq $lci.consumingAttempt) { 'new' } else { 'reused' }) -or
                ($w.effectiveJobId -isnot [int] -and $w.effectiveJobId -isnot [long]) -or $w.effectiveJobId -le 0 -or
                $w.originAuthenticated -isnot [bool] -or !$w.originAuthenticated -or
                $w.accepted -isnot [bool] -or !$w.accepted -or
                $w.cohortSampleEligible -isnot [bool] -or $w.cohortSampleEligible) {
                throw "Lower-tier CI worker '$($def.worker)' provenance is invalid or marked cohort-sample eligible."
            }
            if ($w.execution -ceq 'reused') { $reusedCount++ }
            Add-UniqueIdentity $seenJobs ([string]$w.effectiveJobId) "lower-tier worker $($def.worker) jobId"
            $isNative = -not [string]::IsNullOrEmpty($def.partition)
            if ($isNative -or $w.artifactId) {
                if ($w.artifactId -isnot [string] -or $w.artifactId -cnotmatch '^[1-9][0-9]*\z' -or
                    $w.artifactName -cne "$($def.worker)-attempt-$($w.producerAttempt)") {
                    throw "Lower-tier CI worker '$($def.worker)' lacks valid artifact identity."
                }
                Add-UniqueIdentity $seenArtifacts $w.artifactId "lower-tier worker $($def.worker) artifactId"
            }
        }
        if (($reusedCount -gt 0) -ne $lci.hasReusedWorkers) {
            throw 'Lower-tier CI hasReusedWorkers flag disagrees with worker provenance.'
        }
    }

    $htg = $Record.higherTierGraph
    if ($htg -isnot [Collections.IDictionary] -or
        $htg.suite -cne 'higher-tier-graph' -or $htg.tier -cne 'higher-tier-validation' -or
        $htg.contractVersion -cne 'ci-two-tier-v2' -or
        $htg.selectionId -cne $acceptancePolicy.higherTierGraphSelectionId -or
        $htg.filter -cne $acceptancePolicy.higherTierGraphSelector -or
        $htg.excludedFromLowerTierFilter -cne $acceptancePolicy.coreSelector -or
        (@($htg.requiredTests) -join "`n") -cne (@($acceptancePolicy.higherTierGraphTests) -join "`n") -or
        $htg.revision -cne $Record.revision -or
        $htg.runId -cne $htv.runId -or $htg.runAttempt -cne $htv.runAttempt -or
        ($htg.jobId -isnot [int] -and $htg.jobId -isnot [long]) -or $htg.jobId -le 0 -or
        ($htg.runnerId -isnot [int] -and $htg.runnerId -isnot [long]) -or $htg.runnerId -le 0 -or
        $htg.invocationId -cnotmatch '^[0-9a-f]{32}\z' -or
        $htg.runDirectory -cnotmatch '^run-[0-9a-f]{32}\z' -or
        $htg.outcome -cne 'success' -or
        $htg.testsPassed -ne 1 -or $htg.testsTotal -ne 1 -or
        $htg.artifactId -isnot [string] -or $htg.artifactId -cnotmatch '^[1-9][0-9]*\z' -or
        $htg.artifactName -cne "higher-tier-graph-$($Record.revision)-$($htv.runId)-$($htv.runAttempt)" -or
        $htg.resultJsonSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $htg.trxSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $htg.countedAsCohortSample -isnot [bool] -or $htg.countedAsCohortSample) {
        throw 'Higher-tier graph outcome is failed, incomplete, mismatched or counted as a cohort sample.'
    }
    Assert-HealthNumber $htg.executionSeconds 'higherTierGraph.executionSeconds'
    Assert-HealthNumber $htg.ceilingSeconds 'higherTierGraph.ceilingSeconds'
    if ($htg.ceilingSeconds -ne 660 -or $htg.executionSeconds -gt 660) {
        throw 'Higher-tier graph execution exceeded the approved 660-second ceiling.'
    }
    Add-UniqueIdentity $seenJobs ([string]$htg.jobId) 'higher-tier graph jobId'
    Add-UniqueIdentity $seenRunners ([string]$htg.runnerId) 'higher-tier graph runnerId'
    Add-UniqueIdentity $seenInvocations $htg.invocationId 'higher-tier graph invocationId'
    Add-UniqueIdentity $seenArtifacts $htg.artifactId 'higher-tier graph artifactId'

    $cohort = $Record.cohort
    if ($cohort -isnot [Collections.IDictionary] -or
        $cohort.cohortId -cne "$($Record.revision)-$($htv.runId)-$($htv.runAttempt)" -or
        $cohort.recordSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $cohort.policyVersion -cne $sp.timing -or
        $cohort.sourcePolicyVersion -cne $sp.timing -or
        $cohort.sourcePolicyCompatible -isnot [bool] -or !$cohort.sourcePolicyCompatible -or
        $cohort.validation -cne 'success' -or
        $cohort.richScaleAcceptance -cne 'complete' -or
        $cohort.blocking -isnot [bool] -or $cohort.blocking -or
        $cohort.unexpectedExecutions -isnot [bool] -or $cohort.unexpectedExecutions -or
        $cohort.extended -isnot [bool] -or
        $cohort.referenceEligible -isnot [bool] -or
        $cohort.referenceEligible -ne $Record.referenceEligible -or
        $cohort.timingHealth -cnotin @('green', 'yellow', 'unbaselined', 'inconclusive') -or
        $cohort.eligibility -cnotin @('eligible', 'inconclusive')) {
        throw 'Qualification cohort verdict is incomplete, blocking or mismatched.'
    }
    if ($cohort.comparisonState -cne (Get-MainQualificationComparisonState $cohort.timingHealth)) {
        throw 'Qualification cohort comparisonState misrepresents its actual timingHealth.'
    }
    if ($cohort.timingHealth -ceq 'inconclusive' -and $cohort.eligibility -ceq 'eligible') {
        throw 'Inconclusive cohort comparison cannot claim canonical reference eligibility.'
    }
    if ($isAuthoritative) {
        if ($cohort.recordPath -cne "rich-scale-cohorts/$($Record.revision)/$($htv.runId)/$($htv.runAttempt).json" -or
            $cohort.recordCommit -cnotmatch '^[0-9a-f]{40}\z' -or
            $cohort.decisionPath -cne "timing-decisions/$($Record.revision)/$($htv.runId)/$($htv.runAttempt)/3.json" -or
            $cohort.planPath -cne "timing-plans/$($Record.revision)/$($htv.runId)/$($htv.runAttempt).json" -or
            $cohort.referenceEligible -ne ($cohort.eligibility -ceq 'eligible')) {
            throw 'Authoritative qualification lacks bound durable cohort/decision/plan history provenance.'
        }
    }
    if (($cohort.sampleCount -isnot [int] -and $cohort.sampleCount -isnot [long]) -or
        $cohort.sampleCount -notin @(3, 5) -or
        $cohort.requestedSamples -ne $cohort.sampleCount -or
        $cohort.extended -ne ($cohort.sampleCount -eq 5)) {
        throw 'Qualification requires exactly three complete samples or five samples after policy extension.'
    }
    $extraJoined = (@($cohort.extraSamplesRequested) -join ',')
    if (($cohort.extended -and $extraJoined -cne '4,5') -or (!$cohort.extended -and $extraJoined -cne '')) {
        throw 'Qualification sample count disagrees with recorded extension request.'
    }
    $rel = $cohort.reliability
    if ($rel -isnot [Collections.IDictionary] -or
        $rel.attempts -ne $cohort.sampleCount -or $rel.success -ne $cohort.sampleCount -or
        $rel.failure -ne 0 -or $rel.incomplete -ne 0 -or $rel.cancelled -ne 0 -or $rel.skipped -ne 0) {
        throw 'Qualification cohort reliability contains failed, incomplete, cancelled or skipped samples.'
    }
    $samples = @($cohort.samples)
    if ($samples.Count -ne $cohort.sampleCount) {
        throw 'Qualification cohort sample list count disagrees with sampleCount.'
    }
    for ($index = 0; $index -lt $samples.Count; $index++) {
        $s = $samples[$index]
        if ($s.number -ne ($index + 1) -or $s.validation -cne 'success') {
            throw "Qualification cohort sample $($index + 1) is out of order or did not succeed."
        }
        foreach ($partName in @('nonUi', 'prefix', 'tail', 'union')) {
            $p = $s[$partName]
            if ($p -isnot [Collections.IDictionary] -or
                ($p.jobId -isnot [int] -and $p.jobId -isnot [long]) -or $p.jobId -le 0 -or
                ($p.runnerId -isnot [int] -and $p.runnerId -isnot [long]) -or $p.runnerId -le 0 -or
                $p.invocationId -cnotmatch '^[0-9a-f]{32}\z' -or
                $p.artifactId -isnot [string] -or $p.artifactId -cnotmatch '^[1-9][0-9]*\z') {
                throw "Qualification sample $($s.number) $partName lacks valid independent hosted execution identity."
            }
            Add-UniqueIdentity $seenJobs ([string]$p.jobId) "sample $($s.number) $partName jobId"
            Add-UniqueIdentity $seenRunners ([string]$p.runnerId) "sample $($s.number) $partName runnerId"
            Add-UniqueIdentity $seenInvocations $p.invocationId "sample $($s.number) $partName invocationId"
            Add-UniqueIdentity $seenArtifacts $p.artifactId "sample $($s.number) $partName artifactId"
        }
        if ($s.prefix.handoffSha256 -cnotmatch '^[0-9A-F]{64}\z' -or
            $s.tail.handoffSha256 -cne $s.prefix.handoffSha256) {
            throw "Qualification sample $($s.number) lacks matching prefix-to-tail logical snapshot handoff SHA-256."
        }
    }

    $digests = $Record.evidenceDigests
    if ($digests -isnot [Collections.IDictionary] -or
        ($null -ne $lci -and $digests.lowerTierSelectionSha256 -cne $lci.selectionJsonSha256) -or
        ($null -eq $lci -and $null -ne $digests.lowerTierSelectionSha256) -or
        $digests.higherTierGraphResultSha256 -cne $htg.resultJsonSha256 -or
        $digests.higherTierGraphTrxSha256 -cne $htg.trxSha256 -or
        $digests.cohortRecordSha256 -cne $cohort.recordSha256 -or
        $digests.samplesSummarySha256 -cne (Get-CanonicalJsonSha256Lower $samples) -or
        $digests.qualificationPayloadSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
        $digests.qualificationPayloadSha256 -cne (Get-MainQualificationPayloadDigest $Record)) {
        throw 'Qualification evidenceDigests failed self-integrity verification.'
    }
}

function Assert-SingleMainQualificationInHistory {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][Collections.IDictionary]$Record
    )
    $q = $Record
    Assert-MainQualificationRecord -Record $q -Path (Get-MainQualificationPath $q)
    $rev = $q.revision
    $runId = $q.higherTierValidation.runId
    $runAttempt = $q.higherTierValidation.runAttempt

    $cohorts = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'performance-cohort' -and
        $_.revision -ceq $rev -and $_.cohortRunId -ceq $runId -and $_.cohortRunAttempt -ceq $runAttempt
    })
    if ($cohorts.Count -ne 1) {
        throw "Durable qualification for $rev ($runId/$runAttempt) lacks its uniquely preserved performance-cohort record."
    }
    $cohort = $cohorts[0]
    if ($cohort.validation -cne 'success' -or $cohort.richScaleAcceptance -cne 'complete' -or
        !$cohort.Contains('timingEvaluation') -or $cohort.timingEvaluation.blocking -or
        $cohort.samples.Count -ne $q.cohort.sampleCount -or
        $cohort.timingHealth -cne $q.cohort.timingHealth -or
        $cohort.eligibility -cne $q.cohort.eligibility -or
        $cohort.policyVersion -cne $q.cohort.policyVersion -or
        $cohort.ciRunId -cne $q.lowerTierCi.runId -or
        $cohort.ciRunAttempt -cne $q.lowerTierCi.consumingAttempt -or
        (Get-CanonicalJsonSha256Lower $cohort) -cne $q.cohort.recordSha256) {
        throw "Durable qualification for $rev ($runId/$runAttempt) disagrees with its preserved performance-cohort record."
    }
    if ($History.tip) {
        $savedBlob = Invoke-HealthGit $History.directory @('rev-parse', "$($q.cohort.recordCommit):$($q.cohort.recordPath)")
        $currentBlob = Invoke-HealthGit $History.directory @('rev-parse', "$($History.tip):$($q.cohort.recordPath)")
        if ($savedBlob -cne $currentBlob) {
            throw 'Immutable performance-cohort record changed after qualification publication.'
        }
    }

    $plans = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-plan' -and
        $_.revision -ceq $rev -and $_.cohortRunId -ceq $runId -and $_.cohortRunAttempt -ceq $runAttempt
    })
    if ($plans.Count -ne 1 -or !$plans[0].collect -or
        $plans[0].ciRunId -cne $q.lowerTierCi.runId -or $plans[0].ciRunAttempt -cne $q.lowerTierCi.consumingAttempt) {
        throw "Durable qualification for $rev ($runId/$runAttempt) lost its immutable timing-plan."
    }

    $decisions = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-decision' -and
        $_.revision -ceq $rev -and $_.cohortRunId -ceq $runId -and $_.cohortRunAttempt -ceq $runAttempt
    })
    if ($decisions.Count -ne 1) {
        throw "Durable qualification for $rev ($runId/$runAttempt) lacks its frozen three-sample timing-decision."
    }
    $decisionExtended = (@($decisions[0].cohort.extraSamples) -join ',') -ceq '4,5'
    if ($decisionExtended -ne $q.cohort.extended -or
        $q.cohort.sampleCount -ne $(if ($decisionExtended) { 5 } else { 3 })) {
        throw "Durable qualification for $rev ($runId/$runAttempt) disagrees with its frozen three-sample extension decision."
    }

    $bootstraps = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'timing-bootstrap' -and
        $_.policyVersion -ceq $q.sourcePolicies.timing
    })
    if ($bootstraps.Count -ne 1 -or $bootstraps[0].revision -cne $q.controller.bootstrapRevision) {
        throw "Durable qualification for $rev ($runId/$runAttempt) lacks its pinned timing-bootstrap."
    }

    $needsQueueVerification = ($q.higherTierValidation.event -ceq 'workflow_dispatch') -or ($q.Contains('queue') -and $null -ne $q.queue)
    if ($needsQueueVerification) {
        if (!$q.Contains('queue') -or $null -eq $q.queue) {
            throw 'Queued workflow_dispatch authoritative qualification requires durable main-push queue provenance.'
        }
        $qMeta = $q.queue
        $matchedClaims = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-claim' -and
            [int]$_.claimSeq -eq [int]$qMeta.claimSeq
        })
        $matchedEnqueues = @($History.records | Where-Object {
            $_.Contains('recordType') -and $_.recordType -ceq 'main-validation-queue-enqueue' -and
            (Get-MainValidationQueuePath $_) -ceq $qMeta.enqueuePath
        })
        if ($matchedClaims.Count -ne 1 -or $matchedEnqueues.Count -ne 1) {
            throw "Durable qualification for $rev ($runId/$runAttempt) lacks its durable main-push queue claim or enqueue on ci-health-data."
        }
        $qc = $matchedClaims[0]; $qe = $matchedEnqueues[0]
        if ($qc.entryKind -cne 'main-push' -or $qc.authority -cne 'trusted-main-push' -or
            $qc.entryId -cne $qMeta.entryId -or $qc.enqueuePath -cne $qMeta.enqueuePath -or
            $qc.revision -cne $rev -or $qc.ciRunId -cne $q.lowerTierCi.runId -or
            $qc.ciRunAttempt -cne $q.lowerTierCi.consumingAttempt -or
            $qc.validationRunId -cne $runId -or $qc.validationRunAttempt -cne $runAttempt -or
            $qc.validationEvent -cne $q.higherTierValidation.event -or
            $qe.entryKind -cne 'main-push' -or $qe.authority -cne 'trusted-main-push' -or
            $qe.triggerEvent -cnotin @('workflow_run', 'schedule') -or
            $qMeta.enqueueTriggerEvent -cne $qe.triggerEvent -or $qe.revision -cne $rev -or
            $qe.ciRunId -cne $q.lowerTierCi.runId -or $qe.ciRunAttempt -cne $q.lowerTierCi.consumingAttempt) {
            throw "Durable qualification for $rev ($runId/$runAttempt) disagrees with its durable main-push queue claim/enqueue."
        }
    }
}

function Assert-MainQualificationHistory {
    param([Parameter(Mandatory)][Collections.IDictionary]$History)
    $qualifications = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification'
    })
    foreach ($q in $qualifications) {
        Assert-SingleMainQualificationInHistory -History $History -Record $q
    }
}

function Get-MainQualificationRecord {
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$History,
        [Parameter(Mandatory)][string]$Revision,
        [long]$ValidationRunId,
        [int]$ValidationRunAttempt
    )
    if ($Revision -cnotmatch '^[0-9a-f]{40}\z') { throw 'Qualification lookup requires an exact 40-character revision.' }
    $matches = @($History.records | Where-Object {
        $_.Contains('recordType') -and $_.recordType -ceq 'main-qualification' -and
        $_.revision -ceq $Revision -and
        (!$PSBoundParameters.ContainsKey('ValidationRunId') -or !$ValidationRunId -or $_.higherTierValidation.runId -ceq [string]$ValidationRunId) -and
        (!$PSBoundParameters.ContainsKey('ValidationRunAttempt') -or !$ValidationRunAttempt -or $_.higherTierValidation.runAttempt -ceq [string]$ValidationRunAttempt)
    } | Sort-Object @{ Expression = { [DateTimeOffset]$_.issuedAt }; Descending = $true },
        @{ Expression = { [long]$_.higherTierValidation.runId }; Descending = $true },
        @{ Expression = { [int]$_.higherTierValidation.runAttempt }; Descending = $true })
    if (!$matches.Count) { return $null }
    return $matches[0]
}

function Assert-MainQualificationProof {
    param(
        [Parameter(Mandatory)][string]$ExpectedRevision,
        [Collections.IDictionary]$History,
        [Collections.IDictionary]$CandidateRecord,
        [long]$ValidationRunId,
        [int]$ValidationRunAttempt,
        [string]$Repository = $FilesystemHealthRepository,
        [string]$GitDirectory,
        [string]$SourceDirectory,
        [scriptblock]$ReadApi,
        [switch]$OfflineHistoryOnly,
        [switch]$AllowDiagnostic
    )
    if ($ExpectedRevision -cnotmatch '^[0-9a-f]{40}\z') {
        throw 'Qualification proof verification requires an exact 40-character candidate revision.'
    }

    $record = $null
    if ($AllowDiagnostic -and $CandidateRecord -and $CandidateRecord.authority -cin @('diagnostic-nightly', 'diagnostic-manual')) {
        Assert-MainQualificationRecord -Record $CandidateRecord -AllowDiagnostic
        $record = $CandidateRecord
    } else {
        if ($CandidateRecord -and $CandidateRecord.authority -cin @('diagnostic-nightly', 'diagnostic-manual')) {
            throw 'Diagnostic validation records cannot satisfy authoritative production qualification.'
        }
        if ($null -eq $History) {
            throw 'Authoritative qualification verification requires durable ci-health-data history; candidate-supplied JSON alone cannot establish trust.'
        }
        $lookupArgs = @{ History = $History; Revision = $ExpectedRevision }
        if ($ValidationRunId -gt 0) { $lookupArgs.ValidationRunId = $ValidationRunId }
        if ($ValidationRunAttempt -gt 0) { $lookupArgs.ValidationRunAttempt = $ValidationRunAttempt }
        $durable = Get-MainQualificationRecord @lookupArgs
        if ($null -eq $durable) {
            throw "No durable authenticated Main validation qualification record exists on ci-health-data for $ExpectedRevision."
        }
        if ($null -ne $CandidateRecord) {
            Assert-MainQualificationRecord -Record $CandidateRecord -Path (Get-MainQualificationPath $durable)
            $durableCanonical = Get-CanonicalJsonSha256Lower $durable
            $candidateCanonical = Get-CanonicalJsonSha256Lower $CandidateRecord
            if ($durableCanonical -cne $candidateCanonical) {
                throw 'Supplied qualification JSON differs from the durable authenticated ci-health-data record; forged or candidate-supplied proof is rejected.'
            }
        }
        Assert-SingleMainQualificationInHistory -History $History -Record $durable
        $record = $durable
    }

    if ($record.repository -cne $Repository -or $record.revision -cne $ExpectedRevision) {
        throw 'Qualification record belongs to a different repository or candidate revision.'
    }
    if ($ValidationRunId -gt 0 -and $record.higherTierValidation.runId -cne [string]$ValidationRunId) {
        throw 'Qualification record belongs to a different higher-tier validation run.'
    }
    if ($ValidationRunAttempt -gt 0 -and $record.higherTierValidation.runAttempt -cne [string]$ValidationRunAttempt) {
        throw 'Qualification record belongs to a different higher-tier validation attempt.'
    }

    $policyGitDir = if ($GitDirectory) { $GitDirectory }
        elseif ($History -and $History.Contains('mainContextDirectory') -and $History.mainContextDirectory) { $History.mainContextDirectory }
        else { $null }
    $sourcePolicies = Get-MainValidationSourcePolicies -Revision $ExpectedRevision -Repository $Repository `
        -GitDirectory $policyGitDir -SourceDirectory $SourceDirectory -ReadApi $ReadApi
    foreach ($key in @('acceptance', 'timing', 'core', 'desktop', 'highResolution', 'noteTyping')) {
        if ($record.sourcePolicies[$key] -cne $sourcePolicies[$key]) {
            throw "Qualification sourcePolicies.$key ($($record.sourcePolicies[$key])) disagrees with candidate Git source ($($sourcePolicies[$key]))."
        }
    }

    if (!$OfflineHistoryOnly) {
        if ($record.lowerTierCi) {
            $ciRunId = [long]$record.lowerTierCi.runId
            $ciAttempt = [int]$record.lowerTierCi.consumingAttempt
            $ciLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ciRunId" $false $ReadApi
            $ciExact = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ciRunId/attempts/$ciAttempt" $false $ReadApi
            foreach ($check in @(@('latest', $ciLatest, $null), @('consuming attempt', $ciExact, $ciAttempt))) {
                $lbl = $check[0]; $r = $check[1]; $expAtt = $check[2]
                if (!$r -or $r.id -ne $ciRunId -or ($null -ne $expAtt -and $r.run_attempt -ne $expAtt) -or
                    $r.event -cne 'push' -or $r.head_branch -cne 'main' -or
                    $r.head_sha -cne $ExpectedRevision -or $r.path -cne '.github/workflows/ci.yml' -or
                    !$r.Contains('head_repository') -or $r.head_repository.full_name -cne $Repository) {
                    throw "Qualification is contradicted by its lower-tier CI $lbl identity; untrusted or mismatched CI cannot authorize publication."
                }
                if ($r.status -cne 'completed' -or $r.conclusion -cne 'success') {
                    throw (New-ReleaseLiveSourceNonPassingException "Qualification is contradicted by its lower-tier CI $lbl state (status=$($r.status), conclusion=$($r.conclusion)); an earlier passing receipt cannot override a currently non-passing execution.")
                }
            }
            $ciJobPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$ciRunId/attempts/$ciAttempt/jobs?per_page=100" $true $ReadApi
            $ciJobs = @($ciJobPages | ForEach-Object { $_.jobs })
            foreach ($def in $MainValidationLowerTierWorkers) {
                $wRow = @($record.lowerTierCi.workers | Where-Object { $_.worker -ceq $def.worker })[0]
                $matched = @($ciJobs | Where-Object { $_.name -ceq $def.job })
                if ($matched.Count -ne 1 -or $matched[0].id -ne $wRow.effectiveJobId) {
                    throw "Qualification is contradicted by lower-tier CI worker job '$($def.job)' identity."
                }
                if ($matched[0].status -cne 'completed' -or $matched[0].conclusion -cne 'success') {
                    throw (New-ReleaseLiveSourceNonPassingException "Qualification is contradicted by non-passing lower-tier CI worker job '$($def.job)' ($($matched[0].status)/$($matched[0].conclusion)).")
                }
            }
            $ciGateMatched = @($ciJobs | Where-Object { $_.name -ceq 'CI' })
            if ($ciGateMatched.Count -ne 1 -or $ciGateMatched[0].id -ne $record.lowerTierCi.ciGateJobId) {
                throw 'Qualification is contradicted by the lower-tier CI aggregate job identity.'
            }
            if ($ciGateMatched[0].status -cne 'completed' -or $ciGateMatched[0].conclusion -cne 'success') {
                throw (New-ReleaseLiveSourceNonPassingException "Qualification is contradicted by non-passing lower-tier CI aggregate job ($($ciGateMatched[0].status)/$($ciGateMatched[0].conclusion)).")
            }
        }

        $isDiagRecord = $record.authority -cin @('diagnostic-nightly', 'diagnostic-manual')
        $mvRunId = [long]$record.higherTierValidation.runId
        $mvAttempt = [int]$record.higherTierValidation.runAttempt
        $mvLatest = Invoke-MainValidationApi "repos/$Repository/actions/runs/$mvRunId" $false $ReadApi
        $mvExact = Invoke-MainValidationApi "repos/$Repository/actions/runs/$mvRunId/attempts/$mvAttempt" $false $ReadApi
        foreach ($check in @(@('latest', $mvLatest, $null), @('exact attempt', $mvExact, $mvAttempt))) {
            $lbl = $check[0]; $r = $check[1]; $expAtt = $check[2]
            $pathOk = if ($isDiagRecord) {
                $r.path -ceq $record.higherTierValidation.workflowPath -and
                (Test-MainValidationDiagnosticRun -Run $r -Authority $record.authority -Repository $Repository)
            } else {
                $r.path -ceq $MainValidationWorkflowPath
            }
            if (!$r -or $r.id -ne $mvRunId -or ($null -ne $expAtt -and $r.run_attempt -ne $expAtt) -or
                !$pathOk -or $r.event -cne $record.higherTierValidation.event -or
                !$r.Contains('head_repository') -or $r.head_repository.full_name -cne $Repository) {
                throw "Qualification is contradicted by its higher-tier Main validation $lbl execution identity."
            }
            if ($r.status -cne 'completed' -or $r.conclusion -cne 'success') {
                throw (New-ReleaseLiveSourceNonPassingException "Qualification is contradicted by its higher-tier Main validation $lbl execution (status=$($r.status), conclusion=$($r.conclusion)).")
            }
        }
        $mvJobPages = Invoke-MainValidationApi "repos/$Repository/actions/runs/$mvRunId/attempts/$mvAttempt/jobs?per_page=100" $true $ReadApi
        $mvJobs = @($mvJobPages | ForEach-Object { $_.jobs })
        $ctrlSpec = Get-MainValidationControllerJobSpec -Run $mvExact -Jobs $mvJobs -IsDiagnostic $isDiagRecord
        $checkedJobs = @(if ($ctrlSpec.scopePrefix) {
            $mvJobs | Where-Object { $_.name.StartsWith($ctrlSpec.scopePrefix, [StringComparison]::Ordinal) }
        } else {
            $mvJobs
        })
        foreach ($job in $checkedJobs) {
            if ($job.status -cne 'completed' -or $job.conclusion -cnotin @('success', 'skipped')) {
                throw (New-ReleaseLiveSourceNonPassingException "Qualification is contradicted by non-passing Main validation job '$($job.name)' ($($job.status)/$($job.conclusion)).")
            }
        }
        $graphJobs = @($checkedJobs | Where-Object { $_.name -ceq $ctrlSpec.graphJob })
        if ($graphJobs.Count -ne 1 -or $graphJobs[0].conclusion -cne 'success' -or $graphJobs[0].id -ne $record.higherTierGraph.jobId) {
            throw 'Qualification is contradicted by the higher-tier graph job.'
        }
        foreach ($ctrlJob in @($ctrlSpec.planJob, $ctrlSpec.decisionJob, $ctrlSpec.qualifyJob)) {
            $matched = @($checkedJobs | Where-Object { $_.name -ceq $ctrlJob })
            if ($matched.Count -ne 1 -or $matched[0].conclusion -cne 'success') {
                throw "Qualification is contradicted by Main validation controller job '$ctrlJob'."
            }
        }
        foreach ($s in $record.cohort.samples) {
            $n = $s.number
            $expectedJobs = @(
                @{ pattern = "(^| / )Non-UI cohort sample \($n\)$"; id = $s.nonUi.jobId; label = "sample $n non-UI" },
                @{ pattern = "(^| / )Rich cohort prefix \($n\)$"; id = $s.prefix.jobId; label = "sample $n prefix" },
                @{ pattern = "(^| / )Rich cohort tail \($n\)$"; id = $s.tail.jobId; label = "sample $n tail" },
                @{ pattern = "(^| / )Rich cohort union \($n\)$"; id = $s.union.jobId; label = "sample $n union" }
            )
            foreach ($exp in $expectedJobs) {
                $matched = @($checkedJobs | Where-Object { $_.name -cmatch $exp.pattern })
                if ($matched.Count -ne 1 -or $matched[0].conclusion -cne 'success' -or $matched[0].id -ne $exp.id) {
                    throw "Qualification is contradicted by $($exp.label) job outcome or identity."
                }
            }
        }
        if (!$record.cohort.extended) {
            $unexpected = @($checkedJobs | Where-Object {
                $_.conclusion -cne 'skipped' -and
                $_.name -cmatch '(^| / )(Non-UI cohort sample|Rich cohort (prefix|tail|union)) \([45]\)$'
            })
            if ($unexpected.Count -gt 0) {
                throw 'Qualification is contradicted by unexpected unrequested sample 4 or 5 execution.'
            }
        }
    }

    return $record
}

function Format-MainQualificationSummary([Collections.IDictionary]$Record, [string]$Publication) {
    $lciLine = if ($Record.lowerTierCi) {
        "Lower-tier CI: run ``$($Record.lowerTierCi.runId)`` attempt ``$($Record.lowerTierCi.consumingAttempt)`` (contract ``$($Record.lowerTierCi.contractVersion)``; reused workers: **$($Record.lowerTierCi.hasReusedWorkers)**; reused workers never count as cohort samples)."
    } else { 'Lower-tier CI: not required in diagnostic mode (non-publishing).' }
    $lines = @(
        '### Main validation qualification'
        ''
        "Candidate: ``$($Record.revision)``; authority: **$($Record.authority)**; verdict: **$($Record.verdict)**; production qualified: **$($Record.productionQualified)**."
        $lciLine
        "Higher-tier graph test: **$($Record.higherTierGraph.outcome)** ($($Record.higherTierGraph.testsPassed)/$($Record.higherTierGraph.testsTotal) passed; selection ``$($Record.higherTierGraph.selectionId)``; separate from cohort samples)."
        "Complete cohort: **$($Record.cohort.sampleCount)** samples (extended: **$($Record.cohort.extended)**); timing health: **$($Record.cohort.timingHealth)**; comparison state: **$($Record.cohort.comparisonState)**; canonical reference eligible: **$($Record.referenceEligible)**."
        "Durable publication: $([Net.WebUtility]::HtmlEncode($Publication))."
    )
    return $lines -join "`n"
}
