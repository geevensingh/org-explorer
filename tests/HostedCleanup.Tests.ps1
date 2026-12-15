param([string]$NativeLibraryPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path $root ('.ci-results\hosted-cleanup-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$startProcess = Get-Command Start-Process -CommandType Cmdlet
$holder = $null
$signerHost = $null
$signer = $null
try {
    $stepResults = Join-Path $fixture 'step-lifetime'
    $stepStartInfo = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $stepStartInfo.UseShellExecute = $false
    $stepStartInfo.CreateNoWindow = $true
    $stepStartInfo.RedirectStandardOutput = $true
    $stepStartInfo.RedirectStandardError = $true
    $stepStartInfo.WorkingDirectory = $root
    foreach ($stepArg in @('-NoProfile', '-File', "$root\tests\ScaleWorkerStep.Tests.ps1", '-Stage', 'Start', '-EvidenceDirectory', $stepResults)) {
        $stepStartInfo.ArgumentList.Add($stepArg)
    }
    $stepStartProc = [Diagnostics.Process]::Start($stepStartInfo)
    $stepStartOut = $stepStartProc.StandardOutput.ReadToEndAsync()
    $stepStartErr = $stepStartProc.StandardError.ReadToEndAsync()
    & "$PSScriptRoot\CleanupRecord.Tests.ps1"
    if ($NativeLibraryPath -and (Test-Path -LiteralPath $NativeLibraryPath -PathType Leaf)) {
        $native = Get-Item -LiteralPath $NativeLibraryPath
    } else {
        $nativeBuild = Join-Path $fixture 'native-build'
        & dotnet build "$root\tests\OrgExplorer.Storage.ProcessFixture" --artifacts-path $nativeBuild `
            -c Release -p:RestoreLockedMode=true --nologo --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw 'The controlled native fixture could not be built.' }
        $native = @(Get-ChildItem -LiteralPath $nativeBuild -Filter e_sqlite3.dll -Recurse |
            Where-Object { $_.FullName.EndsWith('\runtimes\win-x64\native\e_sqlite3.dll') })[0]
        if (!$native) { throw 'The controlled fixture requires a real compiled x64 SQLite native image.' }
    }
    $signerAssembly = Join-Path $fixture 'CleanupProvenanceFixture.dll'
    Add-Type -Path "$root\tests\CleanupProvenanceFixture.cs" -OutputAssembly $signerAssembly -ReferencedAssemblies `
        System.Security.Cryptography.Pkcs,System.Security.Cryptography,System.Formats.Asn1,System.Text.Json,System.Runtime,System.Runtime.Numerics,System.Collections
    if (!('CleanupProvenanceFixture' -as [type])) {
        [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($signerAssembly))
    }
    $source = Join-Path $fixture 'source'
    New-Item -ItemType Directory -Path "$source\eng", "$source\tests" | Out-Null
    Copy-Item -Path "$root\eng\*.ps1" -Destination "$source\eng"
    Copy-Item -LiteralPath "$root\tests\OrgExplorer.Storage.ProcessFixture" -Destination "$source\tests" -Recurse
    '{"version":"ci-timing-v4"}' | Set-Content -LiteralPath "$source\eng\timing-policy.json"
    '.results/' | Set-Content -LiteralPath "$source\.gitignore"
    & git -C $source init --quiet -b main
    & git -C $source add .
    & git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controlled policy source'
    if ($LASTEXITCODE -ne 0) { throw 'The isolated policy source could not be committed.' }
    $revision = (& git -C $source rev-parse HEAD).Trim()
    'Separate immutable workflow controller' | Set-Content -LiteralPath "$source\controller.txt"
    & git -C $source add controller.txt
    & git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controller B'
    $controllerRevision = (& git -C $source rev-parse HEAD).Trim()
    & git -C $source checkout --quiet $revision
    $ghExecutable = @(Get-Command gh -CommandType Application)[0].Source
    $trust = Join-Path $fixture 'fixture-root.json'
    function gh {
        $global:LASTEXITCODE = 0
        if ($env:GH_HOST) { throw "GH_HOST leaked to gh api: $($env:GH_HOST)" }
        if ($args[0] -cne 'api') { throw 'Unexpected external GitHub operation.' }
        switch -Regex ($args[1]) {
            '/actions/runs/321/attempts/1$' {
                @{ id = 321; run_attempt = 1; head_sha = $controllerRevision; path = '.github/workflows/scale-verification.yml'
                    head_repository = @{ full_name = 'geevensingh/org-explorer' }; referenced_workflows = @() } |
                    ConvertTo-Json -Depth 10
            }
            '/git/trees/(?<sha>[0-9a-f]{40})\?recursive=1$' {
                $entry = (& git -C $source ls-tree $Matches.sha -- eng/timing-policy.json) -split '\s+'
                if ($LASTEXITCODE -ne 0 -or $entry.Count -lt 4) { throw 'Fixture source unavailable.' }
                @{ truncated = $false; tree = @(@{ path = 'eng/timing-policy.json'; type = 'blob'; sha = $entry[2] }) } |
                    ConvertTo-Json -Depth 10
            }
            '/git/blobs/(?<sha>[0-9a-f]{40})$' {
                $text = (& git -C $source cat-file blob $Matches.sha) -join "`n"
                if ($LASTEXITCODE -ne 0) { throw 'Fixture source blob unavailable.' }
                @{ encoding = 'base64'; content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text)) } |
                    ConvertTo-Json
            }
            default { throw "Unexpected external GitHub endpoint: $($args[1])" }
        }
    }
    function Start-Process {
        param([string]$FilePath, [object[]]$ArgumentList, [switch]$PassThru, [switch]$NoNewWindow,
            [string]$RedirectStandardOutput, [string]$RedirectStandardError)
        if ($FilePath -ceq 'gh') {
            if ($env:GH_HOST) { throw "GH_HOST leaked to gh process: $($env:GH_HOST)" }
            $ArgumentList += @('--custom-trusted-root', "`"$trust`"")
            $FilePath = $ghExecutable
        }
        & $startProcess -FilePath $FilePath -ArgumentList $ArgumentList -PassThru:$PassThru `
            -NoNewWindow:$NoNewWindow -RedirectStandardOutput $RedirectStandardOutput -RedirectStandardError $RedirectStandardError
    }
    $scopeProbe = Join-Path $fixture 'scale-runner-scope.ps1'
    @'
param([string]$Source)
$ErrorActionPreference = 'Stop'
. "$Source\eng\ScaleRunner.ps1"
. "$Source\eng\ScaleRunner.ps1"
foreach ($cmd in @('Read-NonUiCohortMeasurementLog', 'Assert-PerformanceResults', 'Read-FilesystemTests',
    'Read-RichCohortPhases', 'Read-UiScaleEvidence', 'Assert-UiScaleRichEvidence')) {
    if (!(Get-Command $cmd -ErrorAction SilentlyContinue)) {
        throw "ScaleRunner.ps1 did not export $cmd at script scope for repeated cleanup calls."
    }
}
'@ | Set-Content -LiteralPath $scopeProbe
    & $scopeProbe $source
    . "$source\eng\PerformanceSuite.ps1"
    . "$source\eng\TimingPolicy.ps1"
    . "$source\eng\ScaleRunner.ps1"
    . "$source\eng\NonUiCohort.ps1"
    $results = Join-Path $source '.results\hosted'
    $nativeHolder = Join-Path $fixture 'native-holder.ps1'
    @'
$ErrorActionPreference = 'Stop'
$handle = [IntPtr]::Zero
try {
    while ($null -ne ($line = [Console]::In.ReadLine())) {
        if ($line.StartsWith('LOAD ')) {
            if ($handle -ne [IntPtr]::Zero) {
                [Runtime.InteropServices.NativeLibrary]::Free($handle)
                $handle = [IntPtr]::Zero
            }
            $target = $line.Substring(5)
            if ($target -match '^[A-Za-z]:\\') { $target = "\\?\$target" }
            $handle = [Runtime.InteropServices.NativeLibrary]::Load($target)
            [Console]::Out.WriteLine('LOADED')
            [Console]::Out.Flush()
        } elseif ($line -ceq 'FREE') {
            if ($handle -ne [IntPtr]::Zero) {
                [Runtime.InteropServices.NativeLibrary]::Free($handle)
                $handle = [IntPtr]::Zero
            }
            [Console]::Out.WriteLine('FREED')
            [Console]::Out.Flush()
        } elseif ($line -ceq 'QUIT') { break }
    }
} finally {
    if ($handle -ne [IntPtr]::Zero) { [Runtime.InteropServices.NativeLibrary]::Free($handle) }
}
'@ | Set-Content -LiteralPath $nativeHolder
    $holderStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $holderStart.UseShellExecute = $false
    $holderStart.CreateNoWindow = $true
    $holderStart.RedirectStandardInput = $true
    $holderStart.RedirectStandardOutput = $true
    foreach ($arg in @('-NoProfile', '-File', $nativeHolder)) { $holderStart.ArgumentList.Add($arg) }
    $holder = [Diagnostics.Process]::Start($holderStart)
    $holderLoaded = $false
    function Lock-ControlledNative([string]$Path) {
        if ($script:holder.HasExited) { throw 'The controlled external native holder exited prematurely.' }
        $script:holder.StandardInput.WriteLine("LOAD $Path")
        $script:holder.StandardInput.Flush()
        $replyTask = $script:holder.StandardOutput.ReadLineAsync()
        if (!$replyTask.Wait(10000) -or $replyTask.Result -cne 'LOADED') {
            throw 'The controlled external native image was not held after completed workload.'
        }
        $script:holderLoaded = $true
    }
    function Unlock-ControlledNative {
        if (!$script:holderLoaded -or !$script:holder -or $script:holder.HasExited) { return }
        $script:holder.StandardInput.WriteLine('FREE')
        $script:holder.StandardInput.Flush()
        $replyTask = $script:holder.StandardOutput.ReadLineAsync()
        if (!$replyTask.Wait(5000) -or $replyTask.Result -cne 'FREED') {
            throw 'Controlled external native fixture did not release.'
        }
        $script:holderLoaded = $false
    }
    $selection = @{
        schemaVersion = 1; filter = $PerformanceFilter; requiredTests = $PerformanceTests
        invocationId = [guid]::NewGuid().ToString('N'); runId = '321'; runAttempt = '1'
        policyVersion = 'non-ui-original-v1'; configurationErrors = @()
        cohortId = "$revision-321-1"; sample = 1
        configuration = @{ workload = 'OrgExplorer.Persistence.Tests'; testTree = 'b' * 40; fixtureTree = 'c' * 40
            sdk = '10.0.404'; runtimes = @('Microsoft.NETCore.App 10.0.0'); os = 'Windows'; architecture = 'X64'
            processors = 4; image = 'win25'; imageVersion = '20261126'; powershell = '7.6'
            setup = 'locked-restore;isolated-build;setup-and-cleanup-included' }
    }
    $signingHostScript = Join-Path $fixture 'external-attestation-host.ps1'
    @'
param([string]$Assembly)
$ErrorActionPreference = 'Stop'
[void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($Assembly))
[Console]::Out.WriteLine('READY')
[Console]::Out.Flush()
while ($null -ne ($line = [Console]::In.ReadLine())) {
    if ($line -ceq 'QUIT') { break }
    if ($line.StartsWith('WATCH ')) {
        $req = $line.Substring(6) | ConvertFrom-Json
        $directory = Split-Path $req.proof -Parent
        $watcher = [IO.FileSystemWatcher]::new($directory, 'cleanup-proof.json')
        try {
            $watcher.EnableRaisingEvents = $true
            [Console]::Out.WriteLine('WATCHING')
            [Console]::Out.Flush()
            if (!(Test-Path -LiteralPath $req.proof)) {
                $event = $watcher.WaitForChanged(([IO.WatcherChangeTypes]::Created -bor [IO.WatcherChangeTypes]::Renamed), 30000)
                if ($event.TimedOut) { throw 'External fixture received no proof.' }
            }
            $data = Get-Content -LiteralPath $req.proof -Raw | ConvertFrom-Json
            $bundle = Join-Path $directory "$($data.runDirectory)\cleanup-attestation.json"
            if ($req.delaySeconds) { Start-Sleep -Seconds ([int]$req.delaySeconds) }
            if ($req.replayBundle) { [IO.File]::WriteAllText("$bundle.writing", (Get-Content -LiteralPath $req.replayBundle -Raw)) }
            else {
                $hosting = if ($req.hosting) { [string]$req.hosting } else { 'github-hosted' }
                [CleanupProvenanceFixture]::Sign($req.proof, "$bundle.writing", $req.trust, $req.revision, '321', '1', $hosting)
            }
            [IO.File]::Move("$bundle.writing", $bundle)
            [Console]::Out.WriteLine('SIGNED')
            [Console]::Out.Flush()
        } finally { $watcher.Dispose() }
    }
}
'@ | Set-Content -LiteralPath $signingHostScript
    $signerHostStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $signerHostStart.UseShellExecute = $false
    $signerHostStart.CreateNoWindow = $true
    $signerHostStart.RedirectStandardInput = $true
    $signerHostStart.RedirectStandardOutput = $true
    foreach ($arg in @('-NoProfile', '-File', $signingHostScript, $signerAssembly)) { $signerHostStart.ArgumentList.Add($arg) }
    $signerHost = [Diagnostics.Process]::Start($signerHostStart)
    $readyTask = $signerHost.StandardOutput.ReadLineAsync()
    if (!$readyTask.Wait(15000) -or $readyTask.Result -cne 'READY') { throw 'External signing host did not start.' }
    $script:pendingSignTask = $null
    function Start-HostedSignWatch([string]$Proof, [string]$TrustPath, [string]$Revision, [string]$ReplayBundle = '', [string]$Hosting = 'github-hosted') {
        $reqJson = @{ proof = $Proof; trust = $TrustPath; revision = $Revision; replayBundle = $ReplayBundle; delaySeconds = 0; hosting = $Hosting } | ConvertTo-Json -Compress
        $script:signerHost.StandardInput.WriteLine("WATCH $reqJson")
        $script:signerHost.StandardInput.Flush()
        $ack = $script:signerHost.StandardOutput.ReadLineAsync()
        if (!$ack.Wait(10000) -or $ack.Result -cne 'WATCHING') { throw 'External signing host did not arm watcher.' }
        $script:pendingSignTask = $script:signerHost.StandardOutput.ReadLineAsync()
    }
    function Wait-HostedSignComplete([int]$TimeoutMs = 10000) {
        if ($null -eq $script:pendingSignTask) { return }
        $task = $script:pendingSignTask
        $script:pendingSignTask = $null
        if (!$task.Wait($TimeoutMs) -or $task.Result -cne 'SIGNED') { throw 'The actual controlled signer did not finish.' }
    }
    $signing = Join-Path $fixture 'external-attestation-action.ps1'
    @'
param([string]$Proof, [string]$Trust, [string]$Assembly, [string]$Revision, [string]$ReplayBundle, [int]$DelaySeconds,
    [string]$Hosting = 'github-hosted')
$ErrorActionPreference = 'Stop'
if (!$ReplayBundle) { [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($Assembly)) }
$directory = Split-Path $Proof -Parent
$watcher = [IO.FileSystemWatcher]::new($directory, 'cleanup-proof.json')
try {
    $watcher.EnableRaisingEvents = $true
    if (!(Test-Path -LiteralPath $Proof)) {
        $event = $watcher.WaitForChanged(([IO.WatcherChangeTypes]::Created -bor [IO.WatcherChangeTypes]::Renamed), 30000)
        if ($event.TimedOut) { throw 'External fixture received no proof.' }
    }
    $data = Get-Content -LiteralPath $Proof -Raw | ConvertFrom-Json
    $bundle = Join-Path $directory "$($data.runDirectory)\cleanup-attestation.json"
    if ($DelaySeconds) { Start-Sleep -Seconds $DelaySeconds }
    if ($ReplayBundle) { [IO.File]::WriteAllText("$bundle.writing", (Get-Content -LiteralPath $ReplayBundle -Raw)) }
    else { [CleanupProvenanceFixture]::Sign($Proof, "$bundle.writing", $Trust, $Revision, '321', '1', $Hosting) }
    [IO.File]::Move("$bundle.writing", $bundle)
} finally { $watcher.Dispose() }
'@ | Set-Content -LiteralPath $signing
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    Start-HostedSignWatch -Proof "$results\cleanup-proof.json" -TrustPath $trust -Revision $controllerRevision
    $previousHosting = @($env:GITHUB_ACTIONS, $env:RUNNER_ENVIRONMENT, $env:RUNNER_OS)
    $previousGhHost = $env:GH_HOST
    $env:GITHUB_ACTIONS = 'true'; $env:RUNNER_ENVIRONMENT = 'github-hosted'; $env:RUNNER_OS = 'Windows'
    $env:GH_HOST = 'msft.ghe.com'
    $failure = $null
    $case = 'hosted'
    try {
        $verify = {
                param($run, $build)
                $project = if ($case -ceq 'wrong-target') { 'OrgExplorerxPersistencexTests' } else { 'OrgExplorer.Persistence.Tests' }
                $nativePath = Join-Path $build "bin\$project\release\runtimes\win-x64\native\e_sqlite3.dll"
                New-Item -ItemType Directory -Path (Split-Path $nativePath -Parent) -Force | Out-Null
                Copy-Item -LiteralPath $native.FullName -Destination $nativePath
                Invoke-ScaleProcess restore where.exe @('/Q', 'cmd.exe')
                Invoke-ScaleProcess test where.exe @('/Q', 'cmd.exe')
                @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results><UnitTestResult testName="$($PerformanceTests[0])" outcome="Passed" /></Results>
<ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>
</TestRun>
"@ | Set-Content -LiteralPath (Join-Path $run 'result.trx')
                Assert-PerformanceResults $run
                $profile = @{ samplesMs = @(140.0) * 21; p95Ms = 140.0; budgetMs = 1000
                    percentile = 'Nearest rank: sorted sample at ceil(0.95 * count), one based.' }
                @(@($NonUiCohortPhases | ForEach-Object { "SCALE END $_; outcome=Passed; ms=1.0;" });
                    'SCALE ORDINARY-PROFILE ' + ($profile | ConvertTo-Json -Compress)) |
                    Set-Content -LiteralPath (Join-Path $run 'scale-measurements.log')
                # Exercise the ordinary drive paths supplied by hosted runners.
                $holderPath = $nativePath -replace '^\\\\\?\\([A-Za-z]:\\)', '$1'
                Lock-ControlledNative $holderPath
                if ($case -ceq 'failed-work') { throw 'Intentional required assertion failure.' }
        }
        Invoke-ScaleSuite -Suite non-ui-performance -Label 'Hosted cleanup contract' `
            -ResultsDirectory $results -ExpectedRevision $revision -ExpectedPolicyVersion ci-timing-v4 `
            -Selection $selection -Verify $verify
        if ($env:GH_HOST -cne 'msft.ghe.com') { throw 'Cleanup verification did not restore caller GH_HOST.' }
    } catch { $failure = $_ }
    finally { $env:GH_HOST = $previousGhHost }
    $report = Get-Content -LiteralPath (Join-Path $results 'result.json') -Raw | ConvertFrom-Json
    if ($failure -or $report.outcome -cne 'success' -or $report.observedOutcome -cne 'success') {
        throw "Completed verification on the authenticated disposable fixture must retain a failed cleanup warning, not invalidate proof. Actual: $($report.outcome); authentication: $($report.cleanup.authenticationFailure); $($report.failure)"
    }
    if ($report.cleanup.outcome -cne 'failure' -or !$report.cleanup.warning -or
        $report.cleanup.errorType -cne 'System.UnauthorizedAccessException' -or
        $report.cleanup.phase -cne 'build-housekeeping' -or
        !$report.cleanup.path.EndsWith('\e_sqlite3.dll') -or
        $report.cleanup.remainingBuild.files.Count -lt 1) {
        throw 'The public warning lost failed cleanup, exact native refusal or remaining build metadata.'
    }
    Write-Host 'PASS: authenticated post-verification native-image refusal warns without inventing cleanup success.'
    $sample = @{ number = 1; diagnostics = @(); validation = 'incomplete' }
    Read-NonUiCohortSample $sample $results $revision "$revision-321-1" '321' '1' `
        -RequirePairedReport -ExpectedPolicyVersion ci-timing-v4
    if ($sample.validation -cne 'success' -or !$sample.runnerReport.cleanup.warning -or
        $sample.measurements.phasesMs.Count -ne 21 -or $sample.measurements.profile.samplesMs.Count -ne 21) {
        throw 'A signed warning bypassed complete raw phase/profile proof or lost failed housekeeping in retained history.'
    }
    Write-Host 'PASS: complete public result reader retains failed housekeeping and validates all raw counts with candidate A/controller B.'
    $original = Get-Content -LiteralPath (Join-Path $results 'result.json') -Raw
    $missingDrive = @([char[]](90..68) | Where-Object {
        !(Get-PSDrive -Name ([string]$_) -ErrorAction SilentlyContinue)
    }) | Select-Object -First 1
    if (!$missingDrive) { throw 'Historical cleanup readback requires an unavailable drive for its regression.' }
    $historicalResults = Join-Path $source '.results\historical-drive'
    Copy-ScaleEvidenceDirectory $results $historicalResults
    $historicalReport = $original | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    $historicalProof = $historicalReport.cleanup.proof | ConvertFrom-Json -AsHashtable -DateKind String -Depth 40
    $historicalProof.cleanup.remainingBuild.root = [string]$missingDrive +
        $historicalProof.cleanup.remainingBuild.root.Substring(1)
    $historicalProof.cleanup.path = [IO.Path]::Combine($historicalProof.cleanup.remainingBuild.root,
        $historicalProof.cleanup.native.relativePath)
    $historicalProof.cleanup.native.path = $historicalProof.cleanup.path
    $historicalReport.cleanup.path = $historicalProof.cleanup.path
    $historicalReport.cleanup.remainingBuild.root = $historicalProof.cleanup.remainingBuild.root
    $historicalReport.cleanup.proof = $historicalProof | ConvertTo-Json -Depth 40
    $historicalRun = Join-Path $historicalResults $historicalReport.runDirectory
    foreach ($directory in @($historicalResults, $historicalRun)) {
        [IO.File]::WriteAllText((Join-Path $directory 'cleanup-proof.json'), $historicalReport.cleanup.proof)
    }
    $originalTrust = Get-Content -LiteralPath $trust -Raw
    try {
        $historicalBundle = Join-Path $historicalRun 'cleanup-attestation.json'
        [CleanupProvenanceFixture]::Sign((Join-Path $historicalRun 'cleanup-proof.json'),
            $historicalBundle, $trust, $controllerRevision, '321', '1')
        $historicalReport.cleanup.attestation = Get-Content -LiteralPath $historicalBundle -Raw
        $completed = [DateTimeOffset]::UtcNow
        $historicalReport.completedAt = $completed.ToString('O')
        $historicalReport.executionSeconds = ($completed - [DateTimeOffset]$historicalReport.startedAt).TotalSeconds
        $historicalText = $historicalReport | ConvertTo-Json -Depth 40
        foreach ($directory in @($historicalResults, $historicalRun)) {
            [IO.File]::WriteAllText((Join-Path $directory 'result.json'), $historicalText)
        }
        $historicalSample = @{ number = 1; diagnostics = @(); validation = 'incomplete' }
        Read-NonUiCohortSample $historicalSample $historicalResults $revision "$revision-321-1" '321' '1' `
            -RequirePairedReport -ExpectedPolicyVersion ci-timing-v4
        if ($historicalSample.validation -cne 'success' -or !$historicalSample.runnerReport.cleanup.warning -or
            $historicalSample.runnerReport.cleanup.path -cne $historicalReport.cleanup.path -or
            $historicalSample.measurements.phasesMs.Count -ne 21 -or
            $historicalSample.measurements.profile.samplesMs.Count -ne 21) {
            throw 'Historical readback lost the signed original path, failed housekeeping or complete raw work.'
        }
    } finally { [IO.File]::WriteAllText($trust, $originalTrust) }
    Write-Host 'PASS: signed historical cleanup validates complete raw evidence without the original hosted drive.'
    foreach ($mutation in @(
        { param($data) $data.cleanup.path = 'C:\wrong\e_sqlite3.dll' },
        { param($data) $data.cleanup.errorType = 'System.IO.IOException' },
        { param($data) $data.cleanup.attestation = $null },
        { param($data) $data.verificationOutcome = 'failure' },
        { param($data) $data.executionSeconds = 660.001 },
        { param($data) $data.ceilingSeconds = 900 },
        { param($data) $data.steps[1].exitCode = 7 },
        { param($data) $data.runId = '322' }
    )) {
        $data = $original | ConvertFrom-Json -AsHashtable -DateKind String
        & $mutation $data
        $changed = $data | ConvertTo-Json -Depth 40
        [IO.File]::WriteAllText((Join-Path $results 'result.json'), $changed)
        [IO.File]::WriteAllText((Join-Path $results "$($report.runDirectory)\result.json"), $changed)
        $rejected = $false
        try {
            Read-NonUiCohortSample @{ number = 1; diagnostics = @(); validation = 'incomplete' } `
                $results $revision "$revision-321-1" '321' '1' -RequirePairedReport -ExpectedPolicyVersion ci-timing-v4
        } catch { $rejected = $true }
        if (!$rejected) { throw 'The public result reader accepted forged scope, failed work, missing signature or changed budget.' }
    }
    [IO.File]::WriteAllText((Join-Path $results 'result.json'), $original)
    [IO.File]::WriteAllText((Join-Path $results "$($report.runDirectory)\result.json"), $original)
    foreach ($legacy in @('rich-scale-original-v1', 'ci-timing-v2', 'ci-timing-v3')) {
        $rejected = $false
        try {
            Read-NonUiCohortSample @{ number = 1; diagnostics = @(); validation = 'incomplete' } `
                $results $revision "$revision-321-1" '321' '1' -RequirePairedReport -ExpectedPolicyVersion $legacy
        } catch { $rejected = $true }
        if (!$rejected) { throw 'Legacy acceptance was retroactively downgraded by an artifact policy or signature.' }
    }
    Write-Host 'PASS: public reader rejects forged scope/context, failed work, missing signatures, inflated/expired limits and legacy downgrade.'
    Unlock-ControlledNative
    Wait-HostedSignComplete 5000
    $originalHostedReport = $report
    $case = 'hosted'
    $results = Join-Path $source '.results\prepared'
    New-Item -ItemType Directory -Path $results | Out-Null
    Start-HostedSignWatch -Proof "$results\cleanup-proof.json" -TrustPath $trust -Revision $controllerRevision
    try {
        Invoke-ScaleSuite -Suite non-ui-performance -Label 'Prepared cleanup contract' `
            -ResultsDirectory $results -ExpectedRevision $revision -ExpectedPolicyVersion ci-timing-v4 `
            -PrepareCleanupAuthentication -Selection $selection -Verify $verify
        $prepared = Get-Content -LiteralPath (Join-Path $results 'result.json') -Raw |
            ConvertFrom-Json -AsHashtable -Depth 40 -DateKind String
        if ($prepared.outcome -cne 'running' -or $prepared.phase -cne 'cleanup-authentication' -or
            $prepared.cleanup.warning -or $prepared.verificationOutcome -cne 'success') {
            throw 'Prepared proof invented accepted verification before authentication.'
        }
        $pending = @{ number = 1; diagnostics = @(); validation = 'incomplete' }
        Read-NonUiCohortSample $pending $results $revision "$revision-321-1" '321' '1' `
            -RequirePairedReport -ExpectedPolicyVersion ci-timing-v4
        if ($pending.validation -ceq 'success') { throw 'Unsigned prepared evidence passed the public result reader.' }
        Wait-HostedSignComplete 10000
        $preparedText = $prepared | ConvertTo-Json -Depth 40
        $bundlePath = Join-Path $results "$($prepared.runDirectory)\cleanup-attestation.json"
        $bundleText = Get-Content -LiteralPath $bundlePath -Raw
        foreach ($invalid in @('signature', 'deadline')) {
            $invalidReport = $preparedText | ConvertFrom-Json -AsHashtable -Depth 40 -DateKind String
            if ($invalid -ceq 'signature') { [IO.File]::WriteAllText($bundlePath, '{}') }
            else { $invalidReport.acceptanceDeadlineAt = [DateTimeOffset]::UtcNow.AddSeconds(-1).ToString('O') }
            $refused = $null
            try { Complete-ScalePreparedCleanup $invalidReport $results } catch { $refused = $_ }
            if (!$refused -or $invalidReport.outcome -ceq 'success' -or $invalidReport.cleanup.warning) {
                throw "Prepared cleanup accepted invalid $invalid."
            }
            if ($invalid -ceq 'deadline' -and $invalidReport.outcome -cne 'timed_out') {
                throw 'Prepared signing escaped the original deadline.'
            }
            [IO.File]::WriteAllText($bundlePath, $bundleText)
            foreach ($path in @((Join-Path $results 'result.json'), (Join-Path $results "$($prepared.runDirectory)\result.json"))) {
                [IO.File]::WriteAllText($path, $preparedText)
            }
        }
        Complete-ScalePreparedCleanup $prepared $results
        $accepted = @{ number = 1; diagnostics = @(); validation = 'incomplete' }
        Read-NonUiCohortSample $accepted $results $revision "$revision-321-1" '321' '1' `
            -RequirePairedReport -ExpectedPolicyVersion ci-timing-v4
        if ($accepted.validation -cne 'success' -or !$accepted.runnerReport.cleanup.warning) {
            throw 'Prepared completion lost real authentication or raw verification.'
        }
        Write-Host 'PASS: prepared cleanup is unaccepted until actual signature verification and complete raw validation.'
    } finally {
        Unlock-ControlledNative
        if ($signer) {
            if (!$signer.HasExited) { $signer.Kill($true); $signer.WaitForExit() }
            $signer.Dispose(); $signer = $null
        }
    }
    $report = $originalHostedReport
    $replay = Join-Path $fixture 'replayed-valid-bundle.json'
    [IO.File]::WriteAllText($replay, $report.cleanup.attestation)
    $previousStarted = $env:SCALE_STARTED_AT
    foreach ($case in @('local', 'self-hosted', 'wrong-target', 'failed-work', 'replay', 'forged-host', 'forged-source', 'expired')) {
        $results = Join-Path $source ".results\$case"
        New-Item -ItemType Directory -Path $results | Out-Null
        $env:GITHUB_ACTIONS = if ($case -ceq 'local') { '' } else { 'true' }
        $env:RUNNER_ENVIRONMENT = if ($case -ceq 'self-hosted') { 'self-hosted' } else { 'github-hosted' }
        if ($case -ceq 'expired') { $env:SCALE_STARTED_AT = [DateTimeOffset]::UtcNow.AddSeconds(-658).ToString('O') }
        $probeFailure = $null
        try {
            if ($case -cin @('replay', 'forged-host', 'forged-source')) {
                $signingRevision = if ($case -ceq 'forged-source') { $revision } else { $controllerRevision }
                $signingReplay = if ($case -ceq 'replay') { $replay } else { '' }
                $signingHost = if ($case -ceq 'forged-host') { 'self-hosted' } else { 'github-hosted' }
                Start-HostedSignWatch -Proof "$results\cleanup-proof.json" -TrustPath $trust -Revision $signingRevision `
                    -ReplayBundle $signingReplay -Hosting $signingHost
            } elseif ($case -ceq 'expired') {
                $signerArguments = @('-NoProfile', '-File', "`"$signing`"", '-Proof', "`"$results\cleanup-proof.json`"",
                    '-Trust', "`"$trust`"", '-Assembly', "`"$signerAssembly`"", '-Revision', $controllerRevision, '-DelaySeconds', '3')
                $signer = & $startProcess pwsh -ArgumentList $signerArguments -PassThru -NoNewWindow
            }
            try {
                Invoke-ScaleSuite -Suite non-ui-performance -Label "Strict $case" -ResultsDirectory $results `
                    -ExpectedRevision $revision -ExpectedPolicyVersion ci-timing-v4 -Selection $selection -Verify $verify
            } catch { $probeFailure = $_ }
            $actual = Get-Content (Join-Path $results 'result.json') -Raw | ConvertFrom-Json
            if (!$probeFailure -or $actual.outcome -ceq 'success' -or $actual.cleanup.warning) {
                throw "The public native runner accepted $case."
            }
            if ($case -ceq 'failed-work' -and !$actual.failure.StartsWith('Intentional required assertion failure.')) {
                throw 'Native cleanup erased the initiating verification failure.'
            }
            if ($case -ceq 'expired' -and $actual.outcome -cne 'timed_out') { throw 'Expired signing time escaped the original budget.' }
        } finally {
            $env:SCALE_STARTED_AT = $previousStarted
            Unlock-ControlledNative
            if ($case -cin @('replay', 'forged-host', 'forged-source')) { Wait-HostedSignComplete 5000 }
            if ($signer) {
                if ($case -ceq 'expired' -and !$signer.HasExited) { $signer.Kill($true); $signer.WaitForExit() }
                elseif (!$signer.WaitForExit(5000)) { $signer.Kill($true); $signer.WaitForExit() }
                $signer.Dispose(); $signer = $null
            }
        }
    }
    Write-Host 'PASS: actual local/self-hosted/incorrect-project/failed-work/replay/forged-certificate-host-and-source/expired-budget native cases stay strict.'
    foreach ($legacy in @('rich-scale-original-v1', 'ci-timing-v2', 'ci-timing-v3')) {
        if ($legacy -ceq 'rich-scale-original-v1') { & git -C $source rm --quiet eng/timing-policy.json }
        else {
            @{ version = $legacy } | ConvertTo-Json | Set-Content -LiteralPath "$source\eng\timing-policy.json"
            & git -C $source add eng/timing-policy.json
        }
        & git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m "Controlled legacy source $legacy"
        $legacyRevision = (& git -C $source rev-parse HEAD).Trim()
        $selection.cohortId = "$legacyRevision-321-1"
        $case = $legacy
        $results = Join-Path $source ".results\$legacy"
        $legacyFailure = $null
        try {
            try {
                Invoke-ScaleSuite -Suite non-ui-performance -Label "Original $legacy" -ResultsDirectory $results `
                    -ExpectedRevision $legacyRevision -ExpectedPolicyVersion $legacy -Selection $selection -Verify $verify
            } catch { $legacyFailure = $_ }
            $actual = Get-Content (Join-Path $results 'result.json') -Raw | ConvertFrom-Json
            if ($actual.observedOutcome -cne 'success') {
                throw "Legacy cleanup control did not complete verification: $($actual.failure)"
            }
            if (!$legacyFailure -or $actual.outcome -cne 'failure' -or
                !$actual.failure.Contains('e_sqlite3.dll') -or $actual.PSObject.Properties['acceptancePolicyVersion']) {
                throw 'A current signature/policy reclassified original-policy native cleanup failure.'
            }
        } finally {
            Unlock-ControlledNative
        }
    }
    Write-Host 'PASS: actual v1/v2/v3 source-bound native refusals retain failed original verdicts.'
    '{"version":"ci-timing-v4"}' | Set-Content -LiteralPath "$source\eng\timing-policy.json"
    @'
param([string]$ExpectedRevision, [string]$ResultsDirectory)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\PerformanceSuite.ps1"
. "$PSScriptRoot\ScaleRunner.ps1"
$selection = @{ schemaVersion = 1; filter = $PerformanceFilter; requiredTests = $PerformanceTests
    invocationId = [guid]::NewGuid().ToString('N'); runId = '321'; runAttempt = '1'; policyVersion = 'non-ui-original-v1' }
Invoke-ScaleSuite -Suite non-ui-performance -Label 'Supervised public fixture' -ExpectedRevision $ExpectedRevision `
    -ResultsDirectory $ResultsDirectory -Selection $selection -Verify {
        param($run, $build)
        Invoke-ScaleProcess restore where.exe @('/Q', 'cmd.exe')
        Invoke-ScaleProcess test where.exe @('/Q', 'cmd.exe')
        "<TestRun><Results><UnitTestResult testName=`"$($PerformanceTests[0])`" outcome=`"Passed`" /></Results><ResultSummary outcome=`"Completed`"><Counters total=`"1`" executed=`"1`" passed=`"1`" failed=`"0`" notExecuted=`"0`" /></ResultSummary></TestRun>" |
            Set-Content -LiteralPath (Join-Path $run 'result.trx')
        Assert-PerformanceResults $run
    }
throw 'Intentional failure after terminal result writing.'
'@ | Set-Content -LiteralPath "$source\eng\Run-Performance.ps1"
    & git -C $source add eng/Run-Performance.ps1 eng/timing-policy.json
    & git -C $source -c user.name=Fixture -c user.email=fixture@example.invalid commit --quiet -m 'Controlled external process outcome'
    $supervisedRevision = (& git -C $source rev-parse HEAD).Trim()
    $supervisedResults = Join-Path $source '.results\supervised-failure'
    $supervisedFailure = $null
    try {
        & "$source\eng\Invoke-ScaleWorker.ps1" -Stage Start -Worker non-ui-performance `
            -ExpectedRevision $supervisedRevision -ResultsDirectory $supervisedResults
    } catch { $supervisedFailure = $_ }
    $receipt = Get-Content (Join-Path $supervisedResults 'worker-exit.json') -Raw | ConvertFrom-Json
    $terminal = Get-Content (Join-Path $supervisedResults 'result.json') -Raw | ConvertFrom-Json
    if (!$supervisedFailure -or $receipt.exitCode -ne 1 -or $terminal.outcome -cne 'success') {
        throw 'Saved success erased the real supervised process failure.'
    }
    Write-Host 'PASS: the public supervisor refuses a real failed process even after terminal success was saved.'
    if (!$stepStartProc.WaitForExit(60000)) {
        $stepStartProc.Kill($true); $stepStartProc.WaitForExit()
        throw 'ScaleWorkerStep Start exceeded its bounded test deadline.'
    }
    $stepStdout = $stepStartOut.GetAwaiter().GetResult()
    $stepStderr = $stepStartErr.GetAwaiter().GetResult()
    if ($stepStdout) { Write-Host $stepStdout.TrimEnd("`r", "`n") }
    if ($stepStartProc.ExitCode -ne 0) {
        throw "Actual worker exit was not observed before its controller returned (exit $($stepStartProc.ExitCode)):`n$stepStderr"
    }
    & (Get-Process -Id $PID).Path -NoProfile -File "$root\tests\ScaleWorkerStep.Tests.ps1" -Stage Complete -EvidenceDirectory $stepResults
    if ($LASTEXITCODE -ne 0) { throw 'Separate completion accepted missing exit or unsigned evidence.' }
} finally {
    if ($previousHosting) { $env:GITHUB_ACTIONS, $env:RUNNER_ENVIRONMENT, $env:RUNNER_OS = $previousHosting }
    if (Get-Variable -Name stepStartProc -ErrorAction SilentlyContinue) {
        if ($stepStartProc) {
            if (!$stepStartProc.HasExited) { $stepStartProc.Kill($true); $stepStartProc.WaitForExit() }
            $stepStartProc.Dispose()
        }
    }
    if ($holder) {
        try {
            if (!$holder.HasExited) {
                $holder.StandardInput.WriteLine('QUIT')
                $holder.StandardInput.Close()
                if (!$holder.WaitForExit(5000)) { $holder.Kill($true); $holder.WaitForExit() }
            }
        } finally { $holder.Dispose() }
    }
    if ($signerHost) {
        try {
            if (!$signerHost.HasExited) {
                $signerHost.StandardInput.WriteLine('QUIT')
                $signerHost.StandardInput.Close()
                if (!$signerHost.WaitForExit(5000)) { $signerHost.Kill($true); $signerHost.WaitForExit() }
            }
        } finally { $signerHost.Dispose() }
    }
    if ($signer) {
        if (!$signer.WaitForExit(5000)) { $signer.Kill($true); $signer.WaitForExit() }
        $signer.Dispose()
    }
    Set-Location $root
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
