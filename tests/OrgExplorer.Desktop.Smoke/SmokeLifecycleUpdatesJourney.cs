using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void RunSmokeLifecycleAndUpdates(string executable, string root)
    {
        VerifyHostedWindowPlacement(executable, root);
        var appSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")
            ?? throw new InvalidOperationException("Lifecycle smoke requires isolated app-settings.");
        var lifecycleSettings = Path.Combine(root, "lifecycle-settings");
        SmokeScenarioRunner.DisableStartupUpdates(lifecycleSettings);

        // Sub-phase A: v99 unsupported-version refusal (nonmutation) + missing-folder recovery + real-EXE locked-SQLite ExitDecision termination + reopen
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", lifecycleSettings);
        try
        {
            var current = Path.Combine(root, "current");
            WorkspaceFixtures.CopyCurrent(current);
            var unsupported = Path.Combine(root, "future-v99");
            WorkspaceFixtures.CopyVersion(99, unsupported);
            var unsupportedBefore = WorkspaceFixtures.Bytes(unsupported);

            using (var process = Launch(executable))
            {
                try
                {
                    var window = Window(process);
                    Await(() => Status(window) == "Choose a Workspace.");
                    SetSettingsVisible(window, true);
                    PickWorkspaceFolder(window, current);
                    AwaitRestoredWorkspace(window, current, "casey@example.com");

                    // v99 refusal with zero file mutation
                    SetSettingsVisible(window, true);
                    PickWorkspaceFolder(window, unsupported);
                    Await(() => Status(window).Contains("does not migrate"));
                    SetSettingsVisible(window, false);
                    Await(() =>
                    {
                        var edit = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "EditPreferredName"));
                        var fav = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "ToggleFavorite"));
                        return edit?.Current.IsEnabled != true && fav?.Current.IsEnabled != true;
                    });
                    if (HasObservedPersonIdentity(window))
                        throw new InvalidOperationException("Unsupported v99 Workspace fabricated a Person.");
                    AssertWorkspaceBytes(unsupported, unsupportedBefore);

                    // Recover to valid Workspace and close cleanly so it is remembered
                    SetSettingsVisible(window, true);
                    PickWorkspaceFolder(window, current);
                    AwaitRestoredWorkspace(window, current, "casey@example.com");
                    CloseLocalOnlyWorkspace(process);
                }
                finally { StopApplication(process); }
            }

            // Missing-folder startup recovery + Retry + 1 real-EXE locked-SQLite ExitDecision termination & SQLite reopen
            var moved = Path.Combine(root, "temporarily-moved");
            Directory.Move(current, moved);
            using (var process = Launch(executable))
            {
                try
                {
                    var window = Window(process);
                    AwaitStartupRecovery(window, current);
                    if (Directory.Exists(current))
                        throw new InvalidOperationException("Startup recreated a missing Workspace.");
                    Directory.Move(moved, current);
                    Find(window, "RetryStartupWorkspace").SetFocus();
                    Await(() => Find(window, "RetryStartupWorkspace").Current.HasKeyboardFocus);
                    PressCopyKey(0x20);
                    AwaitRestoredWorkspace(window, current, "casey@example.com");

                    // 1 real-EXE locked-SQLite ExitDecision: CancelExit -> browse -> ExitAnyway -> clean reopen
                    OpenPerson(window, "casey@example.com", "alex@example.com");
                    Click(window, "NewPersonNote");
                    Await(() => Find(window, "PersonNoteTitle").Current.IsEnabled);
                    Set(window, "PersonNoteTitle", "Exit decision probe");
                    Set(window, "PersonNoteMarkdown", "Committed baseline before lock");
                    Await(() => NoteFeedback(window, "Person").Contains("saved locally"));
                    var noteId = SmokeNoteId(current, "avery@example.com", "Exit decision probe");

                    using (WorkspaceFixtures.LockLocalStore(current))
                    {
                        Set(window, "PersonNoteMarkdown", "Unsaved writing blocked by real SQLite lock");
                        Await(() => Find(window, "PersonNoteStatus").Current.Name.Contains("NOT saved"));
                        if (!process.CloseMainWindow())
                            throw new InvalidOperationException("App refused native close request.");
                        Await(() =>
                        {
                            var state = ControlObservation.Capture(window, "ExitDecision", "ExitRisk", "CancelExit", "ExitAnyway");
                            return state.IsVisible("ExitDecision") &&
                                state["ExitRisk"].Cached.Name.Contains("may be lost", StringComparison.Ordinal) &&
                                state["CancelExit"].Cached.IsEnabled && state["ExitAnyway"].Cached.IsEnabled;
                        });
                        Click(window, "CancelExit");
                        Await(() => !ExitDecisionVisible(window));
                        Click(window, "NavigateManager");
                        Await(() => CurrentPersonEmail(window) == "alex@example.com");
                        SelectTreePerson(window, "avery@example.com", recovery: true);
                        SelectTab(window, "PersonNoteEditTab");
                        AssertValue(window, "PersonNoteMarkdown", "Unsaved writing blocked by real SQLite lock");

                        if (!process.CloseMainWindow())
                            throw new InvalidOperationException("App refused second native close request.");
                        Await(() => ExitDecisionVisible(window) && Find(window, "ExitAnyway").Current.IsEnabled);
                        try { Click(window, "ExitAnyway"); }
                        catch (ElementNotAvailableException) when (process.HasExited) { }
                        if (!process.WaitForExit((int)currentUiDeadlines.CloseExit.TotalMilliseconds) || process.ExitCode != 0)
                            throw new TimeoutException("Confirmed Exit anyway did not cleanly terminate the real EXE.");
                    }

                    using var reopened = OpenSmokeWorkspace(current);
                    var restored = reopened.BeginNoteDraft(NoteScope.Person, "avery@example.com", noteId);
                    if (restored?.Markdown != "Committed baseline before lock")
                        throw new InvalidOperationException("Reopened SQLite Workspace after forced Exit anyway lost committed baseline.");
                }
                finally { StopApplication(process); }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", appSettings);
        }

        // Sub-phase B: 1 minimal --workspace-opening-fixture check (first-frame ContentRendered gate, native diagnostics clipboard copy, CancelWorkspaceOpening)
        VerifyMinimalHostedWorkspaceOpening(executable, root);

        // Sub-phase C: 2-launch loopback signed update flow (controlled trust/effects build only)
        RunTwoLaunchSignedUpdateFlow(executable, root);
        Console.WriteLine("PASS: smoke-lifecycle-and-updates (native placement close/relaunch, v99 refusal, missing-folder recovery, opening-fixture first-frame/clipboard/cancel, real-EXE ExitDecision termination + reopen, 2-launch loopback signed update handoff).");
    }

    private static void RunTwoLaunchSignedUpdateFlow(string executable, string root)
    {
        var fixtureDirectory = Environment.GetEnvironmentVariable("ORG_EXPLORER_UPDATE_FIXTURE")
            ?? throw new InvalidOperationException("Prepare an ephemeral embedded trust build using eng\\Invoke-DesktopSmoke.ps1 -Scenario smoke-lifecycle-and-updates -ControlledUpdates.");
        using var configuration = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "trust.json")));
        var endpoint = new Uri(configuration.RootElement.GetProperty("manifestUrl").GetString()!);
        using var fixture = new SignedReleaseFixture();
        fixture.Key.ImportFromPem(File.ReadAllText(Path.Combine(fixtureDirectory, "ephemeral-private.pem")));
        using var attacker = new SignedReleaseFixture();
        using var server = new LocalReleaseServer(() => attacker.Sign(attacker.Manifest("9999.0.0")), endpoint.Port);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldResponse = held.Task;
        var updateWorkspace = Path.Combine(root, "update-workspace");
        WorkspaceFixtures.CopyCurrent(updateWorkspace);

        // Launch 1: held check with responsive local edit + bad-signature OperationalNotice + opt-out toggle
        using (var process = Launch(executable))
        {
            try
            {
                var window = Window(process);
                SetSettingsVisible(window, true);
                Await(() => server.RequestArrived.Task.IsCompleted && Find(window, "UpdateGuidance").Current.Name.Contains("Checking"));
                if (IsVisible(window, "OperationalNotice"))
                    throw new InvalidOperationException("Routine startup update checking must stay inside Settings.");
                var startup = (TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern);
                if (startup.Current.ToggleState != ToggleState.On || Find(window, "CheckForUpdates").Current.IsEnabled)
                    throw new InvalidOperationException("Startup check default or duplicate-check guard failed.");

                PickWorkspaceFolder(window, updateWorkspace);
                AwaitRestoredWorkspace(window, updateWorkspace, "casey@example.com");
                OpenPerson(window, "casey@example.com", "alex@example.com");
                Click(window, "EditPreferredName");
                var entry = PreferredNameEntry(window);
                Set(entry, "PreferredName", "Editable during update check");
                Click(entry, "SavePreferredName");
                Await(() => Status(window) == "Saved locally.");
                AssertPreferredNameReading(window, "Editable during update check (Avery Example)", "Edit");

                SetSettingsVisible(window, true);
                if (!Find(window, "UpdateGuidance").Current.Name.Contains("Checking"))
                    throw new InvalidOperationException("Controlled update feed did not stay pending during local edit.");
                held.SetResult();
                AwaitUpdateFailure(window, "project signature is invalid");

                ShowTechnicalSettings(window);
                startup = (TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern);
                startup.Toggle();
                AwaitStartupPreference(window, ToggleState.Off);
                SetSettingsVisible(window, false);
                CloseLocalOnlyWorkspace(process);
            }
            finally { held.TrySetResult(); StopApplication(process); }
        }

        // Launch 2: opt-out verified + manual valid signed controlled handoff after flushing note draft
        server.HoldResponse = null;
        fixture.Package = ControlledFullPackage("9999.0.0");
        File.WriteAllBytes(Path.Combine(fixtureDirectory, "package.nupkg"), fixture.Package);
        server.Response = () => fixture.Sign(fixture.Manifest("9999.0.0"));
        var handoff = Path.Combine(fixtureDirectory, "handoff.json");
        File.Delete(handoff);
        var beforeReopen = server.Requests;

        using var reopened = Launch(executable);
        try
        {
            var window = Window(reopened);
            AwaitRestoredWorkspace(window, updateWorkspace, "avery@example.com");
            ShowTechnicalSettings(window);
            AwaitStartupPreference(window, ToggleState.Off);
            if (server.Requests != beforeReopen)
                throw new InvalidOperationException("Disabled startup update check did not survive reopen.");
            SetSettingsVisible(window, false);

            Click(window, "NewPersonNote");
            Set(window, "PersonNoteTitle", "Automatic update writing");
            Set(window, "PersonNoteMarkdown", "Durable draft before update");
            AwaitLocalWorkIdle(window);
            var noteId = SmokeNoteId(updateWorkspace, "avery@example.com", "Automatic update writing");

            var manualHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.HoldResponse = manualHold.Task;
            SetSettingsVisible(window, true);
            Click(window, "CheckForUpdates");
            Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("Checking"));
            SetSettingsVisible(window, false);
            Set(window, "PersonNoteMarkdown", "Final private writing flushed before update");
            manualHold.TrySetResult();
            server.HoldResponse = null;

            Await(() => IsVisible(window, "OperationalNotice") &&
                Find(window, "NoticeSummary").Current.Name.Contains("Controlled installer process boundary"));
            SetSettingsVisible(window, true);
            Await(() => Find(window, "UpdateGuidance").Current.Name.Contains("Controlled installer process boundary"));
            SetSettingsVisible(window, false);

            var sqliteFile = Path.Combine(updateWorkspace, "workspace.sqlite");
            using var request = JsonDocument.Parse(File.ReadAllText(handoff));
            if (request.RootElement.GetProperty("workspace").GetString() != updateWorkspace ||
                request.RootElement.GetProperty("version").GetString() != "9999.0.0")
                throw new InvalidOperationException("Update handoff lost active Workspace or exact authorized version.");
            var expectedHash = request.RootElement.GetProperty("workspaceFiles")
                .GetProperty(Path.GetRelativePath(updateWorkspace, sqliteFile)).GetString();
            if (ReadSmokePersonNote(updateWorkspace, noteId).Markdown != "Final private writing flushed before update" ||
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sqliteFile))) != expectedHash)
                throw new InvalidOperationException("Update handoff preceded durable WPF note flush.");
            CloseLocalOnlyWorkspace(reopened);
        }
        finally { StopApplication(reopened); }
    }

    private static void VerifyMinimalHostedWorkspaceOpening(string executable, string root)
    {
        var fixture = Path.Combine(root, "opening-native");
        const string step = "Reading and validating saved data";
        var settings = Path.Combine(fixture, "settings");
        SmokeScenarioRunner.DisableStartupUpdates(settings);
        var name = "OrgExplorer-Opening-" + Guid.NewGuid().ToString("N");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-release");
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-entered");
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.Environment["ORG_EXPLORER_SETTINGS_DIRECTORY"] = settings;
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "--workspace-opening-fixture", executable, fixture, name })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Opening host did not launch.");
        Applications.Add(process);
        try
        {
            var window = Window(process, allowOpening: true);
            Await(() => entered.WaitOne(0) && File.Exists(Path.Combine(fixture, "first-frame.json")));
            using var frame = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture, "first-frame.json")));
            if (!frame.RootElement.GetProperty("openingVisible").GetBoolean() ||
                !frame.RootElement.GetProperty("chromeExcluded").GetBoolean())
                throw new InvalidOperationException("First rendered app frame flashed Explorer instead of OpeningPanel.");
            var gate = ControlObservation.Capture(window, "WorkspaceOpening", "OpeningLocation", "OpeningStep", "SearchQuery", "OpenSettings");
            if (!gate.IsVisible("WorkspaceOpening") ||
                gate["OpeningLocation"].Cached.Name != Path.Combine(fixture, "local") ||
                gate["OpeningStep"].Cached.Name != step ||
                gate.IsVisible("SearchQuery") || gate.IsVisible("OpenSettings"))
                throw new InvalidOperationException("Native opening gate lost location/step or leaked Explorer controls.");

            var details = Find(window, "OpeningDetails");
            ((ExpandCollapsePattern)details.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            System.Windows.Clipboard.SetText("Opening diagnostics not copied.");
            PrimaryClick(() => Find(window, "CopyOpeningDiagnostics"));
            var copied = ClipboardObservation.AwaitText(text => text.Contains(step), System.Windows.Clipboard.GetText, PumpUntil);
            if (!copied.Contains(Path.Combine(fixture, "local")) || copied.Contains("casey@example.com"))
                throw new InvalidOperationException("Native opening diagnostics omitted attempt or exposed private records.");

            PrimaryClick(() => Find(window, "CancelWorkspaceOpening"));
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "OpeningHeading", "CancelWorkspaceOpening", "OpeningSafeStop");
                return state["OpeningHeading"].Cached.Name == "Cancelling..." &&
                    !state["CancelWorkspaceOpening"].Cached.IsEnabled &&
                    state["OpeningSafeStop"].Cached.Name.Contains("stop safely");
            });
            release.Set();
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "WorkspaceStartupStatus", "RetryStartupWorkspace");
                return state["WorkspaceStartupStatus"].Cached.Name.Contains("Opening cancelled") &&
                    state["RetryStartupWorkspace"].Cached.IsEnabled;
            });
            PrimaryClick(() => Find(window, "RetryStartupWorkspace"));
            AwaitRestoredWorkspace(window, Path.Combine(fixture, "local"), "casey@example.com");
            CloseLocalOnlyWorkspace(process);
        }
        finally { release.Set(); StopApplication(process); }
    }

    private static int RunWorkspaceOpeningFixture(string[] args)
    {
        if (args.Length != 4 || !Path.IsPathFullyQualified(args[2]) ||
            !args[2].Contains(Path.DirectorySeparatorChar + ".test-workspaces" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !args[3].StartsWith("OrgExplorer-Opening-", StringComparison.Ordinal))
            throw new ArgumentException("Opening host requires an owned isolated fixture and event identity.");
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var root = args[2];
        var folder = Path.Combine(root, "local");
        WorkspaceFixtures.CopyCurrent(folder);
        var settings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY")
            ?? throw new InvalidOperationException("Opening fixture requires isolated settings.");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!new WorkspaceSettings(Path.Combine(settings, "workspace-settings.json")).OpenWorkspace(seed, folder))
                throw new InvalidOperationException(seed.Status);
        using var release = EventWaitHandle.OpenExisting(args[3] + "-release");
        using var entered = EventWaitHandle.OpenExisting(args[3] + "-entered");
        var assemblyPath = Path.ChangeExtension(args[1], ".dll");
        var resolver = new AssemblyDependencyResolver(assemblyPath);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            resolver.ResolveAssemblyToPath(name) is { } resolved ? context.LoadFromAssemblyPath(resolved) : null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window = (Window)Activator.CreateInstance(assembly.GetType("OrgExplorer.Desktop.MainWindow", true)!,
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: new NativeOpeningRead(entered, release))], null)!;
        window.ContentRendered += (_, _) => File.WriteAllText(Path.Combine(root, "first-frame.json"),
            JsonSerializer.Serialize(new
            {
                openingVisible = ((FrameworkElement)window.FindName("OpeningPanel")).IsVisible,
                chromeExcluded = !((FrameworkElement)window.FindName("ExplorerChrome")).IsVisible &&
                    !((FrameworkElement)window.FindName("ExplorerChrome")).IsEnabled
            }));
        return application.Run(window);
    }

    private sealed class NativeOpeningRead(EventWaitHandle entered, EventWaitHandle release) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-read-snapshot" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            entered.Set();
            if (!release.WaitOne(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("The native owner did not release actual opening work.");
        }
    }

    private static bool ExitDecisionVisible(AutomationElement window) => IsVisible(window, "ExitDecision");

    private static WorkspaceSettings ReadSmokeWorkspacePreferences()
    {
        var directory = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("Remembered reopening requires the fixture's isolated app-settings directory.");
        return new(Path.Combine(directory, "workspace-settings.json"));
    }

    private static void AwaitStartupRecovery(AutomationElement window, string workspace)
    {
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "WorkspaceStartupStatus", "WorkspaceChrome", "WorkspacePath",
                "RetryStartupWorkspace", "ChooseAnotherWorkspace");
            return state.IsVisible("WorkspaceStartupStatus") &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains(workspace) &&
                state["WorkspaceStartupStatus"].Cached.Name.Contains("could not be reopened") &&
                state["WorkspaceChrome"].Cached.HelpText == "" &&
                state["WorkspacePath"].Cached.Name == "No Workspace open" &&
                state["RetryStartupWorkspace"].Cached.IsEnabled &&
                state["ChooseAnotherWorkspace"].Cached.IsEnabled &&
                Activity(window) == "Ready";
        });
        if (HasObservedPersonIdentity(window))
            throw new InvalidOperationException("Failed startup retained a Person identity.");
    }

    private static void AwaitStartupPreference(AutomationElement window, ToggleState expected)
    {
        var guidance = expected == ToggleState.On ? "Startup update checks are enabled." : "Startup update checks are disabled.";
        Await(() => ((TogglePattern)Find(window, "StartupUpdateChecks").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == expected &&
            Find(window, "StartupUpdateStatus").Current.Name == guidance);
    }

    private static void AwaitUpdateFailure(AutomationElement window, string expected)
    {
        Await(() =>
        {
            var state = ControlObservation.Capture(window, "UpdateGuidance", "OperationalNotice", "DismissNotice", "NoticeSummary");
            return state.Contains("UpdateGuidance") &&
                state["UpdateGuidance"].Cached.Name.Contains(expected, StringComparison.OrdinalIgnoreCase) &&
                state.IsVisible("OperationalNotice") && state.IsVisible("DismissNotice") &&
                state["NoticeSummary"].Cached.Name.Contains(expected, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static byte[] ControlledFullPackage(string version)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("geevensingh.OrgExplorer.nuspec").Open(), Encoding.UTF8))
                writer.Write($"""
                    <?xml version="1.0"?>
                    <package><metadata><id>geevensingh.OrgExplorer</id><version>{version}</version>
                    <authors>Fixture</authors><description>Never installed in desktop smoke</description></metadata></package>
                    """);
            using var exe = zip.CreateEntry("lib/net45/OrgExplorer.Desktop.exe").Open();
            exe.Write("Never executed."u8);
        }
        return output.ToArray();
    }
}
