param([Parameter(Mandatory)][string] $ScratchRoot)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Binding.ps1')
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'Native collection requires its separately approved disposable GitHub-hosted Windows job.'
}
if ($env:GITHUB_RUN_ID -notmatch '^[0-9]{1,20}$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[0-9]{1,10}$' -or
    $env:GITHUB_SHA -notmatch '^[a-f0-9]{40}$' -or !$env:LANE_STARTED_AT) {
    throw 'Actual dispatch identity and original pre-setup clock are required.'
}
$head = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $env:GITHUB_SHA) { throw 'Diagnostic checkout differs from the real workflow revision.' }
$scratch = [IO.Path]::GetFullPath($ScratchRoot)
$preparationPath = Join-Path $scratch 'preparation.json'
if ((Get-Item -LiteralPath $preparationPath).Length -gt 65536) { throw 'Preparation binding exceeds its bound.' }
$prepared = Get-Content -LiteralPath $preparationPath -Raw | ConvertFrom-Json
if ($prepared.diagnosticCheckoutSha -cne $head -or
    $prepared.observedSourceRevision -cne 'ce4c17c1926e6b2218e4be92a035bbbab71091a3') {
    throw 'Prepared diagnostic identity does not match this dispatch.'
}
$source = Join-Path $scratch 'source'
$tool = Join-Path $scratch 'tool-build\bin\Reading175\release\Reading175.dll'
if ($prepared.source -cne $source -or $prepared.tool -cne $tool) { throw 'Prepared paths escaped their owned outputs.' }
$overlayPath = Join-Path $source 'reading175-overlay.json'
if ((Get-Item -LiteralPath $overlayPath).Length -gt 16MB) { throw 'Overlay manifest exceeds its bound.' }
if ((Get-FileHash -LiteralPath $overlayPath).Hash -cne $prepared.overlaySha256 -or
    (Get-FileHash -LiteralPath $prepared.tool).Hash -cne $prepared.toolSha256) {
    throw 'Prepared overlay/tool identity changed.'
}
$overlay = Get-Content -LiteralPath $overlayPath -Raw | ConvertFrom-Json
if ($overlay.originalFiles.Count -gt 5000 -or $overlay.sites.Count -gt 20000 -or $overlay.changedFiles.Count -gt 5000) {
    throw 'Overlay record bounds exceeded.'
}
$changed = @{}
$expectedPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in @($overlay.originalFiles) + @($overlay.changedFiles)) {
    if ([IO.Path]::IsPathFullyQualified($file.path) -or $file.path.Split('\') -contains '..') {
        throw 'Source binding path escaped the immutable archive.'
    }
    $null = $expectedPaths.Add($file.path)
}
$null = $expectedPaths.Add('reading175-overlay.json')
$actualFiles = @(Get-ChildItem -LiteralPath $source -Recurse -File -Force)
if ($actualFiles.Count -ne $expectedPaths.Count -or
    @($actualFiles | Where-Object { !$expectedPaths.Contains([IO.Path]::GetRelativePath($source, $_.FullName)) }).Count) {
    throw 'Unbound added/removed source files would change the original build.'
}
foreach ($file in $overlay.changedFiles) { $changed[$file.path] = $file.sha256 }
foreach ($file in $overlay.originalFiles) {
    $expected = if ($changed.ContainsKey($file.path)) { $changed[$file.path] } else { $file.sha256 }
    if ((Get-FileHash -LiteralPath (Join-Path $source $file.path)).Hash -cne $expected) {
        throw 'Prepared original/overlay source bytes changed.'
    }
}
foreach ($file in $overlay.changedFiles) {
    if ((Get-FileHash -LiteralPath (Join-Path $source $file.path)).Hash -cne $file.sha256) {
        throw 'Prepared added probe bytes changed.'
    }
}
$once = [IO.File]::Open((Join-Path $scratch 'collection-started'), [IO.FileMode]::CreateNew)
$once.Dispose()
$previousDirectory = Get-Location
$previousTransport = $env:READING175_TRANSPORT
$previousTag = $env:READING175_SESSION_TAG
$transport = Join-Path $scratch 'primitive.bin'
foreach ($name in @('primitive.bin', 'primitive.json', 'binding.initial.json', 'binding.json')) {
    if (Test-Path -LiteralPath (Join-Path $scratch $name)) { throw 'Stale diagnostic outputs must not be reused.' }
}
$env:READING175_TRANSPORT = $transport
$env:READING175_SESSION_TAG = [guid]::NewGuid().ToString('N')
$primary = $null
$collectionFault = $null
$collectionExit = $null
$runnerInvoked = $false
$started = [Diagnostics.Stopwatch]::GetTimestamp()
$binding = @{
    schema = 1; acceptance = $false; phase = 'initial'; collectionComplete = $false
    functionalRunnerInvoked = $false; functionalRunnerPassed = $null
    workflowSha = $env:GITHUB_SHA; observedSourceRevision = $prepared.observedSourceRevision
    sessionTag = $env:READING175_SESSION_TAG
    runId = $env:GITHUB_RUN_ID; runAttempt = $env:GITHUB_RUN_ATTEMPT
    overlaySha256 = $prepared.overlaySha256; toolSha256 = $prepared.toolSha256; archiveSha256 = $prepared.archiveSha256
    originalLaneStartedAt = $env:LANE_STARTED_AT; originalCeilingSeconds = 900
    selection = '--high-resolution-reading'; fixture = 'original responsive-workspace full matrix'
    launcherStartedTicks = $started; launcherFrequency = [Diagnostics.Stopwatch]::Frequency
    actualConfiguration = @{ os = [Environment]::OSVersion.VersionString; processArchitecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
        launcherFramework = [Runtime.InteropServices.RuntimeInformation]::FrameworkDescription; runnerEnvironment = $env:RUNNER_ENVIRONMENT
        runnerImage = $env:ImageOS; runnerImageVersion = $env:ImageVersion; dotnet = (dotnet --version) }
    limitations = 'Nonaccepting diagnostic. No historical host/binary equivalence or timing authority. Missing/torn/output faults invalidate collection, never repair the original functional verdict.'
}
try {
    $initialPath = Join-Path $scratch 'binding.initial.json'
    Write-Reading175Binding -Path $initialPath -Binding $binding
    $binding.initialBindingSha256 = (Get-FileHash -LiteralPath $initialPath).Hash
    Set-Location -LiteralPath $source
    $runnerInvoked = $true
    & (Join-Path $source 'eng\Run-CiLane.ps1') high-resolution -HighResolutionPartition reading
} catch {
    $primary = $_
} finally {
    # No collection work is inserted before or inside the original watchdog's kill.
    $binding.originalReturnedTicks = [Diagnostics.Stopwatch]::GetTimestamp()
    Set-Location -LiteralPath $previousDirectory
    $env:READING175_TRANSPORT = $previousTransport
    $env:READING175_SESSION_TAG = $previousTag
    try {
        if (!(Test-Path -LiteralPath $transport)) { throw 'Primitive transport unavailable: the producer never activated or failed to open it.' }
        dotnet $prepared.tool snapshot $transport (Join-Path $scratch 'primitive.json')
        $collectionExit = $LASTEXITCODE
        if ($collectionExit -notin @(0, 2)) { throw "Primitive snapshot failed with exit code $collectionExit." }
        $snapshot = Get-Content -LiteralPath (Join-Path $scratch 'primitive.json') -Raw | ConvertFrom-Json
        if ($snapshot.SessionTag -cne $binding.sessionTag) { throw 'Primitive transport belongs to a different collection.' }
        $binding.producerRuntime = @{ major = $snapshot.RuntimeMajor; minor = $snapshot.RuntimeMinor
            build = $snapshot.RuntimeBuild; revision = $snapshot.RuntimeRevision; architecture = $snapshot.ProcessArchitecture }
        $binding.observedProductProcessIds = @($snapshot.Events | Where-Object { $_.Kind -eq 6 } |
            Select-Object -ExpandProperty Value -Unique)
        $binding.productProcessBindingAvailable = $binding.observedProductProcessIds.Count -gt 0
        $binding.assemblyBinding = 'Hashes of actual built disk artifacts, not loaded-module enumeration or historical binary equivalence.'
        $binding.assemblies = @(Get-ChildItem -LiteralPath (Join-Path $source '.ci-results\high-resolution-reading\build\bin') -Recurse -File |
            Where-Object { $_.Name -like 'OrgExplorer.*.dll' -or $_.Name -eq 'OrgExplorer.Desktop.exe' } |
            ForEach-Object { @{ path = [IO.Path]::GetRelativePath($source, $_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash } })
        if ($binding.assemblies.Count -gt 32) { throw 'Assembly manifest bound exceeded.' }
        $binding.primitiveSha256 = (Get-FileHash -LiteralPath $transport).Hash
        $binding.decodedPrimitiveSha256 = (Get-FileHash -LiteralPath (Join-Path $scratch 'primitive.json')).Hash
    } catch {
        $collectionFault = @{ type = $_.Exception.GetType().FullName; hResult = $_.Exception.HResult }
        Write-Error -Message 'READING175: output/transport incomplete; original functional outcome is separate.' -ErrorAction Continue
    }
    $binding.phase = 'final'
    $binding.functionalRunnerInvoked = $runnerInvoked
    $binding.functionalRunnerPassed = if ($runnerInvoked) { $null -eq $primary } else { $null }
    $binding.functionalFault = if ($runnerInvoked -and $primary) { @{ type = $primary.Exception.GetType().FullName; hResult = $primary.Exception.HResult } } else { $null }
    $binding.launcherFault = if (!$runnerInvoked -and $primary) { @{ type = $primary.Exception.GetType().FullName; hResult = $primary.Exception.HResult } } else { $null }
    $binding.collectionComplete = $runnerInvoked -and $collectionExit -eq 0 -and $null -eq $collectionFault -and
        $null -ne $binding.initialBindingSha256
    $binding.collectionFault = $collectionFault
    $binding.postOutcomeCollectionTicks = [Diagnostics.Stopwatch]::GetTimestamp() - $binding.originalReturnedTicks
    try { Write-Reading175Binding -Path (Join-Path $scratch 'binding.json') -Binding $binding }
    catch {
        Write-Error -Message 'READING175: binding output failed; collection incomplete.' -ErrorAction Continue
        if (!$primary) { $collectionFault = $_ }
    }
}
if ($primary) { throw $primary }
if ($collectionFault -or $collectionExit -ne 0) { throw 'Nonaccepting collection incomplete; consult primitive/binding faults.' }
