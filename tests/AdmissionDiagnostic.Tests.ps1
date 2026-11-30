$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$root\eng\Invoke-AdmissionDiagnostic.ps1"
$workflow = Get-Content "$root\.github\workflows\ci.yml" -Raw
$expectedConditions = @{
    core = '!inputs.core_capacity_diagnostic'; filesystem = '!inputs.core_capacity_diagnostic'
    desktop = '!inputs.core_capacity_diagnostic'; 'high-resolution' = '!inputs.core_capacity_diagnostic'
    ci = 'always() && !inputs.core_capacity_diagnostic'
    'scale-verification' = "github.event_name == 'workflow_dispatch' && !inputs.core_capacity_diagnostic && inputs.run_scale_verification && !inputs.run_release_verification"
    'release-verification' = "github.event_name == 'workflow_dispatch' && !inputs.core_capacity_diagnostic && inputs.run_release_verification"
    'core-capacity' = "github.event_name == 'workflow_dispatch' && inputs.core_capacity_diagnostic"
}
foreach ($name in $expectedConditions.Keys) {
    $job = [regex]::Match($workflow, "(?ms)^  ${name}:\r?`n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    $condition = [regex]::Match($job, '(?m)^    if: \$\{\{ (.*?) \}\}').Groups[1].Value
    if (!$condition.Contains('!inputs.admission_diagnostic') -or
        $condition.Replace(' && !inputs.admission_diagnostic', '') -cne $expectedConditions[$name]) {
        throw "Default-off admission changed existing routing for $name."
    }
}
foreach ($case in @(@('admission-filesystem', 'filesystem', 11), @('admission-workspace', 'desktop-workspace', 15))) {
    $job = [regex]::Match($workflow, "(?ms)^  $($case[0]):\r?`n(?<body>.*?)(?=^  [\w-]+:|\z)").Groups['body'].Value
    if (!$job.Contains("if: `${{ github.event_name == 'workflow_dispatch' && inputs.admission_diagnostic }}") -or
        !$job.Contains("timeout-minutes: $($case[2])") -or
        !$job.Contains("Invoke-AdmissionDiagnostic.ps1 -Lane $($case[1])") -or
        !$job.Contains('-CoreCapacityDiagnostic:') -or !$job.Contains('-ScaleVerification:') -or
        !$job.Contains('-ReleaseVerification:') -or !$job.Contains('if-no-files-found: error') -or
        $job -match 'matrix:|continue-on-error:|run_workflow|installer') {
        throw 'Admission jobs must be explicit complete single observations at the original watchdogs.'
    }
}
if ($workflow -notmatch '(?s)admission_diagnostic:.*?default: false.*?type: boolean') { throw 'Admission must default off.' }
Write-Host 'PASS: registered workflow preserves all default conditions, rejects mixed modes and has two explicit original-budget jobs without repeats.'

$fixture = Join-Path $root ('.ci-results\admission runner-' + [guid]::NewGuid().ToString('N'))
$environment = @{}
foreach ($name in @('GITHUB_ACTIONS', 'GITHUB_SHA', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_WORKFLOW_REF',
    'GITHUB_WORKFLOW_SHA', 'GITHUB_EVENT_NAME', 'LANE_STARTED_AT', 'ADMISSION_FIXTURE_DAMAGE')) {
    $environment[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $null = New-Item -ItemType Directory -Path "$fixture\eng", "$fixture\.github\workflows" -Force
    Copy-Item "$root\eng\Run-CiLane.ps1" "$fixture\eng\Run-CiLane.ps1"
    Copy-Item "$root\.github\workflows\ci.yml" "$fixture\.github\workflows\ci.yml"
    Copy-Item "$root\tests\AdmissionDiagnostics.cs" "$fixture\AdmissionDiagnostics.cs"
    ".ci-results/`n.fixture-build/`n.workspace/`nobj/`nbin/" | Set-Content "$fixture\.gitignore"
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="$root\src\OrgExplorer.Workflow\OrgExplorer.Workflow.csproj" /></ItemGroup>
</Project>
"@ | Set-Content "$fixture\OrgExplorer.Persistence.Tests.csproj"
    @'
using System.Xml.Linq;
using System.Text.Json;
using OrgExplorer.Workflow;
using OrgExplorer.TestFixtures;
var output = new StringWriter();
Console.SetOut(output);
var workspace = Path.Combine(Environment.CurrentDirectory, ".workspace", Guid.NewGuid().ToString("N"));
foreach (var scope in new[] { "public-read-End", "final-note-Person", "final-note-Team" })
{
    var diagnostic = AdmissionDiagnostics.FromEnvironment(scope)!;
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var target = scope == "public-read-End" ? AdmissionStage.ReadSnapshot : AdmissionStage.Commit;
    var kind = scope == "public-read-End" ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin;
    var observer = new Observer(diagnostic, phase =>
    {
        if (phase.Name != (scope == "public-read-End" ? "local-sqlite-read-snapshot" : "local-sqlite-commit") || phase.Kind != kind) return;
        entered.TrySetResult();
        if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Runner fixture release expired.");
    });
    using (var seed = ApplicationWorkflow.CreateFileBacked())
    {
        if (!seed.OpenWorkspace(workspace)) throw new InvalidOperationException("Real runner fixture Open failed.");
        if (seed.People.Count == 0 && !seed.ApplyImport(seed.PreviewImport("""
            {"schemaVersion":1,"batchId":"41000000-0000-4000-8000-000000000094",
             "observedAt":"2026-11-01T17:00:00Z","people":[{"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """).Id)) throw new InvalidOperationException("Runner fixture Import failed.");
    }
    var app = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
    if (scope != "public-read-End" && !app.OpenWorkspace(workspace)) throw new InvalidOperationException("Runner save fixture Open failed.");
    using (var lifetime = new AdmissionDiagnostics.Lifetime(app, diagnostic, target, kind))
    {
        var noteScope = scope == "final-note-Team" ? NoteScope.Team : NoteScope.Person;
        var draft = scope == "public-read-End" ? null : app.BeginNoteDraft(noteScope, "owner@example.com");
        var task = diagnostic.Start<object?>(() => scope == "public-read-End" ? app.OpenWorkspace(workspace) :
            app.SaveNoteDraft(draft!, "Exact runner fixture", "Retained public writing"));
        diagnostic.Mark(AdmissionSlot.WaitStarted);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); diagnostic.Mark(AdmissionSlot.WaitSignaled); }
        catch (Exception error) { lifetime.Failure = error; diagnostic.Mark(AdmissionSlot.WaitFailed, error); throw; }
        finally
        {
            diagnostic.Mark(AdmissionSlot.ReleaseStarted); release.Set(); diagnostic.Mark(AdmissionSlot.ReleaseEnded);
            diagnostic.Mark(AdmissionSlot.JoinStarted); await task.WaitAsync(TimeSpan.FromSeconds(10));
            diagnostic.Mark(AdmissionSlot.JoinEnded);
        }
    }
}
var text = output.ToString();
Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
Console.Write(text);
var raw = Path.Combine(Environment.CurrentDirectory, ".ci-results", "filesystem");
new XDocument(new XElement("TestRun", new XElement("Results", new XElement("UnitTestResult",
    new XElement("Output", new XElement("StdOut", text)))))).Save(Path.Combine(raw, "actual.trx"));
File.WriteAllText(Path.Combine(raw, "execution.json"), JsonSerializer.Serialize(new {
    schemaVersion = 1, lane = "filesystem", revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
    selector = "Category!=Performance", ceilingSeconds = 660, complete = true, outcome = "success"
}));
sealed class Observer(AdmissionDiagnostics diagnostic, Action<WorkspaceStoragePhase> callback) : IWorkspaceFileObserver
{
    public void Observe(WorkspaceFileEffect effect) => diagnostic.Observe(effect);
    public void ObservePhase(WorkspaceStoragePhase phase) { diagnostic.Observe(phase); callback(phase); }
}
'@ | Set-Content "$fixture\Program.cs"
    @"
param([string]`$Lane, [string]`$AdmissionDiagnosticNonce, [string]`$AdmissionDiagnosticGate)
`$ErrorActionPreference='Stop'
. '$root\eng\Invoke-AdmissionDiagnostic.ps1'
Assert-AdmissionDiagnosticChild `$AdmissionDiagnosticNonce `$AdmissionDiagnosticGate `$Lane ''
`$raw = Join-Path `$PWD '.ci-results\filesystem'
`$assembly = Join-Path `$PWD '.fixture-build\bin\OrgExplorer.Persistence.Tests\release\OrgExplorer.Persistence.Tests.dll'
`$null = New-Item -ItemType Directory -Path (Join-Path `$raw 'build\bin\OrgExplorer.Persistence.Tests\release') -Force
Copy-Item `$assembly (Join-Path `$raw 'build\bin\OrgExplorer.Persistence.Tests\release\OrgExplorer.Persistence.Tests.dll')
& dotnet `$assembly
if (`$LASTEXITCODE -ne 0) { exit `$LASTEXITCODE }
switch (`$env:ADMISSION_FIXTURE_DAMAGE) {
  'missing-trx' { Remove-Item (Join-Path `$raw 'actual.trx') }
  'missing-execution' { Remove-Item (Join-Path `$raw 'execution.json') }
  'binding' { Write-Output 'DIAGNOSTIC: admission-binding {"marker":"passive-admission-binding-v1","nonce":"invalid"}' }
  { `$_ -in @('module', 'source') } {
    [xml]`$trx=Get-Content (Join-Path `$raw 'actual.trx') -Raw
    `$text=`$trx.SelectSingleNode("//*[local-name()='StdOut']").InnerText
    `$value=[regex]::Match(`$text,'DIAGNOSTIC: admission-binding ([^\r\n]+)').Groups[1].Value | ConvertFrom-Json -AsHashtable
    if (`$env:ADMISSION_FIXTURE_DAMAGE -eq 'module') { `$value.moduleId=[guid]::NewGuid().ToString('D') }
    else { `$value.informationalVersion='1.0.0+unbound' }
    Write-Output ('DIAGNOSTIC: admission-binding ' + (`$value | ConvertTo-Json -Compress))
  }
  'incomplete' {
    [xml]`$trx=Get-Content (Join-Path `$raw 'actual.trx') -Raw
    `$text=`$trx.SelectSingleNode("//*[local-name()='StdOut']").InnerText
    `$value=[regex]::Match(`$text,'DIAGNOSTIC: passive-admission ([^\r\n]+)').Groups[1].Value | ConvertFrom-Json -AsHashtable
    `$value.Complete='false'
    Write-Output ('DIAGNOSTIC: passive-admission ' + (`$value | ConvertTo-Json -Compress -Depth 20))
  }
  'report' { `$null=New-Item -ItemType Directory -Path '.ci-results\admission-filesystem\envelope.json' }
  'failure' {
    `$record=Get-Content (Join-Path `$raw 'execution.json') -Raw | ConvertFrom-Json -AsHashtable
    `$record.complete=`$false; `$record.outcome='failure'
    `$record | ConvertTo-Json | Set-Content (Join-Path `$raw 'execution.json')
    & dotnet --admission-fixture-invalid-command
    exit `$LASTEXITCODE
  }
}
"@ | Set-Content "$fixture\fixture-runner.ps1"
    & git -C $fixture init --quiet
    & git -C $fixture add .
    & git -C $fixture -c user.name=Fixture -c user.email=fixture@example.com commit --quiet -m 'Frozen admission runner fixture'
    if ($LASTEXITCODE -ne 0) { throw 'Fixture source could not be frozen.' }
    $revision = (& git -C $fixture rev-parse HEAD).Trim()
    & dotnet build "$fixture\OrgExplorer.Persistence.Tests.csproj" -c Release --artifacts-path "$fixture\.fixture-build" --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw 'Real public runner fixture did not compile.' }
    $env:GITHUB_ACTIONS = ''; $env:GITHUB_SHA = $revision; $env:GITHUB_RUN_ID = 'fixture-run'
    $env:GITHUB_RUN_ATTEMPT = '1'; $env:GITHUB_WORKFLOW_REF = 'fixture/.github/workflows/ci.yml@refs/heads/frozen'
    $env:GITHUB_WORKFLOW_SHA = $revision; $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
    $nonces = [Collections.Generic.HashSet[string]]::new()
    foreach ($damage in @('none', 'failure', 'missing-trx', 'missing-execution', 'binding', 'module', 'source', 'incomplete', 'report', 'expired',
        'capacity-combination', 'scale-combination', 'release-combination', 'missing-source')) {
        $env:ADMISSION_FIXTURE_DAMAGE = $damage
        $env:LANE_STARTED_AT = $(if ($damage -ceq 'expired') { [DateTimeOffset]::UtcNow.AddSeconds(-661) } else { [DateTimeOffset]::UtcNow }).ToString('O')
        $error = $null
        try {
            Invoke-AdmissionDiagnostic -Lane filesystem -ExpectedRevision $(if ($damage -ceq 'missing-source') { '' } else { $revision }) `
                -AllowLocalFixture -RepositoryPath $fixture -FixtureRunner "$fixture\fixture-runner.ps1" `
                -CoreCapacityDiagnostic:($damage -ceq 'capacity-combination') `
                -ScaleVerification:($damage -ceq 'scale-combination') -ReleaseVerification:($damage -ceq 'release-combination')
        } catch { $error = $_ }
        $path = Join-Path $fixture '.ci-results\admission-filesystem'
        $file = if ($damage -ceq 'report') { Join-Path $path 'envelope-fault.json' } else { Join-Path $path 'envelope.json' }
        $envelope = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable
        if ($envelope.complete -ne $false -or $envelope.diagnosticOnly -ne $true -or
            !$nonces.Add($envelope.binding.nonce) -or
            ($damage -ceq 'none' -and ($error -or !$envelope.observationComplete -or $envelope.laneOutcome -cne 'success')) -or
            ($damage -cne 'none' -and !$error)) { throw "Admission result contract failed for $damage`: $error" }
        if ($damage -ceq 'failure' -and ($envelope.laneOutcome -cne 'failure' -or $envelope.processOutcome -cne 'failure')) {
            throw 'Admission lost the actual failed child/raw verdict.'
        }
        if ($damage -cin @('missing-trx', 'missing-execution', 'binding', 'module', 'source', 'incomplete', 'report', 'expired',
            'capacity-combination', 'scale-combination', 'release-combination', 'missing-source') -and
            $envelope.observationComplete) { throw 'Incomplete admission evidence acquired success authority.' }
        foreach ($artifact in $envelope.artifacts) {
            if ((Get-FileHash (Join-Path $fixture $artifact.path) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $artifact.sha256) {
                throw 'An admission artifact hash was not the actual retained raw bytes.'
            }
            if ($damage -cin @('module', 'source') -and $envelope.issues -cnotcontains 'loaded-binding-mismatch') {
                throw 'Source/MVID corruption was not rejected by the executing identity adapter.'
            }
        }
        if (($damage.EndsWith('-combination') -or $damage -ceq 'missing-source') -and $envelope.binding.launcherPid) {
            throw 'Unbound or mixed modes launched a lane.'
        }
        Remove-Item -LiteralPath $path -Recurse -Force
        Remove-Item -LiteralPath (Join-Path $fixture '.ci-results\filesystem') -Recurse -Force
    }
    Write-Host 'PASS: real owned child/SQLite work, executing module/source/nonce, raw failure/hash preservation, missing/binding/report faults, original expiry and mixed-mode refusal are nonaccepting.'
} finally {
    foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $environment[$name]) }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
