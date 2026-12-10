$_loadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -ErrorAction SilentlyContinue
$_loadedKey = [IO.Path]::GetFileName($PSCommandPath)
$_loadedPath = [IO.Path]::GetFullPath($PSCommandPath)
if ($null -ne $_loadedScriptsVar -and $_loadedScriptsVar.Value[$_loadedKey] -ceq $_loadedPath) { return }
$_localLoadedScriptsVar = Get-Variable -Name OrgExplorerLoadedScripts -Scope Script -ErrorAction SilentlyContinue
if ($null -eq $_localLoadedScriptsVar) {
    $script:OrgExplorerLoadedScripts = if ($null -ne $_loadedScriptsVar) { $_loadedScriptsVar.Value.Clone() } else { @{} }
}
$script:OrgExplorerLoadedScripts[$_loadedKey] = $_loadedPath

$_depPath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'TimingPolicy.ps1'))
if ($script:OrgExplorerLoadedScripts['TimingPolicy.ps1'] -cne $_depPath) { . $_depPath }

function Get-HigherTierGraphConfiguration {
    $root = Split-Path $PSScriptRoot -Parent
    $projectDirectory = Join-Path $root 'tests\OrgExplorer.Core.Tests'
    [xml]$project = Get-Content -LiteralPath (Join-Path $projectDirectory 'OrgExplorer.Core.Tests.csproj') -Raw
    $paths = @('tests/OrgExplorer.Core.Tests', 'eng/Run-HigherTierGraph.ps1', 'eng/HigherTierGraphSuite.ps1',
        'eng/ScaleRunner.ps1', 'eng/TimingPolicy.ps1', 'eng/ci-acceptance-policy.json')
    foreach ($optional in @('Directory.Build.props', 'Directory.Build.targets', 'global.json')) {
        if (Test-Path -LiteralPath (Join-Path $root $optional)) { $paths += $optional }
    }
    foreach ($compile in @($project.SelectNodes('/Project/ItemGroup/Compile'))) {
        $include = $compile.GetAttribute('Include')
        if ([string]::IsNullOrWhiteSpace($include)) { continue }
        $path = [IO.Path]::GetFullPath((Join-Path $projectDirectory $include))
        $paths += [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
    }
    $tree = @(git -C $root ls-tree -r HEAD -- @paths)
    if ($LASTEXITCODE -ne 0 -or !$tree.Count) { throw 'Selected higher-tier graph workload identity could not be resolved.' }
    $fixtureTree = (($tree -join "`n") | git -C $root hash-object --stdin).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Selected higher-tier graph workload identity could not be hashed.' }
    $testTree = (git -C $root rev-parse --verify HEAD:tests/OrgExplorer.Core.Tests).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Core test-tree identity unavailable.' }
    $sdk = (dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Resolved SDK identity unavailable.' }
    $runtimes = @(dotnet --list-runtimes | ForEach-Object { $_ -replace ' \[.*\]$', '' })
    if ($LASTEXITCODE -ne 0 -or !$runtimes.Count) { throw 'Resolved runtime identity unavailable.' }
    return @{
        workload = 'OrgExplorer.Core.Tests'; testTree = $testTree; fixtureTree = $fixtureTree
        sdk = $sdk; runtimes = $runtimes; os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
        architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        processors = [Environment]::ProcessorCount; image = $env:ImageOS; imageVersion = $env:ImageVersion
        powershell = $PSVersionTable.PSVersion.ToString()
        setup = 'locked-restore;isolated-build;setup-and-cleanup-included'
    }
}

function Assert-HigherTierGraphResults([Parameter(Mandatory)][string]$Directory) {
    $trx = Read-TierTrxResults -Directory $Directory -Label 'higher-tier graph'
    $c = $trx.counters
    if ($trx.summary -cne 'Completed' -or
        $c.total -ne $HigherTierGraphTests.Count -or
        $c.executed -ne $HigherTierGraphTests.Count -or
        $c.passed -ne $HigherTierGraphTests.Count -or
        $c.failed -ne 0 -or $c.notExecuted -ne 0 -or
        $trx.results.Count -ne $HigherTierGraphTests.Count) {
        throw 'Higher-tier graph execution was failed, skipped, missing or incomplete.'
    }
    foreach ($test in $HigherTierGraphTests) {
        $match = @($trx.results | Where-Object { $_.testName -ceq $test })
        if ($match.Count -ne 1 -or $match[0].outcome -cne 'Passed') {
            throw "Required higher-tier graph test did not pass: $test"
        }
    }
    return @{
        total = $c.total; executed = $c.executed; passed = $c.passed
        failed = $c.failed; notExecuted = $c.notExecuted; summary = $trx.summary
        tests = @($HigherTierGraphTests)
    }
}

function Assert-HigherTierGraphSuiteResult {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string]$ExpectedRevision,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][string]$RunAttempt,
        [string]$SourceDirectory = (Split-Path $PSScriptRoot -Parent),
        [string]$GitDirectory,
        [scriptblock]$ReadApi,
        [string]$Repository = 'geevensingh/org-explorer'
    )
    if ($ExpectedRevision -cnotmatch '^[0-9a-f]{40}\z' -or
        $RunId -cnotmatch '^[1-9][0-9]*\z' -or $RunAttempt -cnotmatch '^[1-9][0-9]*\z') {
        throw 'Higher-tier graph suite validation requires an exact candidate revision, run ID and attempt.'
    }
    $acceptanceVersion = Get-SourceCiAcceptanceVersion -Revision $ExpectedRevision `
        -SourceDirectory $SourceDirectory -GitDirectory $GitDirectory -ReadApi $ReadApi -Repository $Repository
    if (!$acceptanceVersion) {
        throw 'Authenticated candidate does not declare a two-tier higher-tier graph selection.'
    }
    $policy = Get-ApprovedCiAcceptancePolicy $acceptanceVersion
    if (!$policy.higherTierGraphSelector -or !@($policy.higherTierGraphTests).Count) {
        throw 'Authenticated candidate acceptance contract does not define a higher-tier graph selection.'
    }
    $resolvedDirectory = (Resolve-Path -LiteralPath $Directory).Path
    foreach ($entry in @(Get-ChildItem -LiteralPath $resolvedDirectory -Recurse -Force)) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Higher-tier graph evidence must not contain filesystem links.'
        }
    }
    $rootPath = Join-Path $resolvedDirectory 'result.json'
    if (!(Test-Path -LiteralPath $rootPath -PathType Leaf)) { throw 'Missing higher-tier graph root result.json.' }
    $report = Get-Content -LiteralPath $rootPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
    if (!$report.Contains('runDirectory') -or $report.runDirectory -isnot [string] -or
        [string]::IsNullOrWhiteSpace($report.runDirectory)) {
        throw 'Higher-tier graph result lacks its unique run directory.'
    }
    $runPath = [IO.Path]::GetFullPath((Join-Path $resolvedDirectory $report.runDirectory))
    if (!$runPath.StartsWith($resolvedDirectory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        !(Test-Path -LiteralPath $runPath -PathType Container)) {
        throw 'Higher-tier graph run directory is missing or escapes its evidence root.'
    }
    $runReportPath = Join-Path $runPath 'result.json'
    if (!(Test-Path -LiteralPath $runReportPath -PathType Leaf)) { throw 'Missing higher-tier graph run result.json.' }
    $runReport = Get-Content -LiteralPath $runReportPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String -Depth 20
    foreach ($field in @('suite', 'tier', 'contractVersion', 'selectionId', 'filter', 'excludedFromLowerTierFilter',
        'workload', 'revision', 'expectedRevision', 'runId', 'runAttempt', 'outcome', 'observedOutcome', 'phase', 'runDirectory',
        'startedAt', 'completedAt')) {
        if (!$report.Contains($field) -or !$runReport.Contains($field) -or $report[$field] -cne $runReport[$field]) {
            throw "Higher-tier graph root and run reports disagree on '$field'."
        }
    }
    foreach ($boolField in @('trackedChanges', 'untrackedChanges', 'diagnosticOnly')) {
        if (!$report.Contains($boolField) -or $report[$boolField] -isnot [bool] -or $report[$boolField] -or
            !$runReport.Contains($boolField) -or $runReport[$boolField] -isnot [bool] -or $runReport[$boolField]) {
            throw "Higher-tier graph evidence failed clean non-diagnostic check: $boolField."
        }
    }
    if ($report.suite -cne 'higher-tier-graph' -or
        $report.tier -cne 'higher-tier-validation' -or
        $report.contractVersion -cne $policy.version -or
        $report.selectionId -cne $policy.higherTierGraphSelectionId -or
        $report.filter -cne $policy.higherTierGraphSelector -or
        $report.excludedFromLowerTierFilter -cne $policy.coreSelector -or
        $report.workload -cne 'OrgExplorer.Core.Tests' -or
        $report.revision -cne $ExpectedRevision -or
        $report.expectedRevision -cne $ExpectedRevision -or
        $report.runId -cne $RunId -or
        $report.runAttempt -cne $RunAttempt -or
        $report.outcome -cne 'success' -or
        $report.observedOutcome -cne 'success' -or
        $report.phase -cne 'finished') {
        throw 'Higher-tier graph result is unbound, failed, incomplete or mismatched to its source-authenticated tier contract.'
    }
    $requiredTests = @($report.requiredTests)
    if ($requiredTests.Count -ne $policy.higherTierGraphTests.Count -or
        (Compare-Object @($requiredTests) @($policy.higherTierGraphTests) -CaseSensitive)) {
        throw 'Higher-tier graph requiredTests do not match the source-authenticated selection.'
    }
    if (($report.executionSeconds -isnot [double] -and $report.executionSeconds -isnot [int] -and $report.executionSeconds -isnot [long] -and $report.executionSeconds -isnot [decimal]) -or
        ![double]::IsFinite([double]$report.executionSeconds) -or $report.executionSeconds -lt 0 -or
        ($report.ceilingSeconds -isnot [double] -and $report.ceilingSeconds -isnot [int] -and $report.ceilingSeconds -isnot [long] -and $report.ceilingSeconds -isnot [decimal]) -or
        $report.ceilingSeconds -ne 660 -or $report.executionSeconds -gt 660 -or
        !$runReport.Contains('executionSeconds') -or !$runReport.Contains('ceilingSeconds') -or
        $runReport.executionSeconds -ne $report.executionSeconds -or $runReport.ceilingSeconds -ne 660) {
        throw 'Higher-tier graph execution duration is invalid or exceeded the approved 660-second ceiling.'
    }
    $startedAt = [DateTimeOffset]::MinValue
    $completedAt = [DateTimeOffset]::MinValue
    if ($report.startedAt -isnot [string] -or $report.completedAt -isnot [string] -or
        ![DateTimeOffset]::TryParse($report.startedAt, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$startedAt) -or
        ![DateTimeOffset]::TryParse($report.completedAt, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$completedAt) -or
        $completedAt -lt $startedAt -or
        ($completedAt - $startedAt).TotalSeconds -gt 660) {
        throw 'Higher-tier graph wall-clock duration is invalid or exceeded the approved 660-second ceiling.'
    }
    $steps = @($report.steps)
    if ($steps.Count -ne 2 -or $steps[0].name -cne 'restore' -or $steps[0].exitCode -ne 0 -or
        $steps[1].name -cne 'test' -or $steps[1].exitCode -ne 0) {
        throw 'Higher-tier graph result lacks successful restore and test steps.'
    }
    $trx = Assert-HigherTierGraphResults -Directory $runPath
    return @{
        report = $report
        run = $runPath
        tests = $trx
        contractVersion = $policy.version
        selectionId = $policy.higherTierGraphSelectionId
        filter = $policy.higherTierGraphSelector
    }
}
