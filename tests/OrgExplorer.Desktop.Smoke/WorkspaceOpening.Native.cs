using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyHostedWorkspaceOpening(string executable, string root)
    {
        VerifyHostedWorkspaceOpening(executable, root, holdReturn: false);
        VerifyHostedWorkspaceOpening(executable, root, holdReturn: true);
    }

    private static void VerifyHostedWorkspaceOpening(string executable, string root, bool holdReturn)
    {
        var fixture = Path.Combine(root, holdReturn ? "opening-native-return" : "opening-native");
        var step = holdReturn ? "Preparing local access" : "Reading and validating saved data";
        var captureSuffix = holdReturn ? "-return" : "";
        var settings = Path.Combine(fixture, "settings");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        var name = "OrgExplorer-Opening-" + Guid.NewGuid().ToString("N");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-release");
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-entered");
        using var creationRelease = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-creation-release");
        using var creationEntered = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-creation-entered");
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.Environment["ORG_EXPLORER_SETTINGS_DIRECTORY"] = settings;
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "--workspace-opening-fixture",
            executable, fixture, name, holdReturn ? "return" : "read" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Opening host did not launch.");
        Applications.Add(process);
        var clipboardDiagnostic = holdReturn ? null : OpeningClipboardNative.Create(executable, process);
        try
        {
            var window = Window(process, allowOpening: true);
            Await(() => entered.WaitOne(0) && File.Exists(Path.Combine(fixture, "first-frame.json")));
            using var frame = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture, "first-frame.json")));
            if (!frame.RootElement.GetProperty("openingVisible").GetBoolean() ||
                !frame.RootElement.GetProperty("chromeExcluded").GetBoolean())
                throw new InvalidOperationException("The first rendered app frame flashed Explorer instead of loading.");
            void AssertGate(string? location = null, string? currentStep = null)
            {
                var state = ControlObservation.Capture(window, "WorkspaceOpening", "OpeningLocation", "OpeningStep",
                    "SearchQuery", "OpenSettings", "OpenWorkspace", "EditProfile", "ImportPath");
                if (state["WorkspaceOpening"].Cached.IsOffscreen ||
                    state["OpeningLocation"].Cached.Name != (location ?? Path.Combine(fixture, "local")) ||
                    state["OpeningStep"].Cached.Name != (currentStep ?? step))
                    throw new InvalidOperationException("Native opening lost actual location/progress.");
                foreach (var id in new[] { "SearchQuery", "OpenSettings", "OpenWorkspace", "EditProfile", "ImportPath" })
                {
                    if (state.Contains(id) && (!state[id].Cached.IsOffscreen || state[id].Cached.IsEnabled))
                        throw new InvalidOperationException(id + " remains an available Explorer interaction target.");
                }
            }
            AssertGate();
            CaptureVisualEvidence(window, "workspace-opening-first-frame" + captureSuffix);
            keybd_event(0x12, 0, 0, 0);
            PressCopyKey(0x53);
            keybd_event(0x12, 0, 2, 0);
            var details = Find(window, "OpeningDetails");
            ((ExpandCollapsePattern)details.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            var copy = Find(window, "CopyOpeningDiagnostics");
            copy.SetFocus();
            Await(() => Find(window, "CopyOpeningDiagnostics").Current.HasKeyboardFocus);
            System.Windows.Clipboard.SetText("Opening diagnostics not copied.");
            PrimaryClick(() => Find(window, "CopyOpeningDiagnostics"));
            var copied = ClipboardObservation.AwaitText(text => text.Contains(step), System.Windows.Clipboard.GetText, PumpUntil,
                clipboardDiagnostic);
            clipboardDiagnostic?.Accepted();
            if (!copied.Contains(Path.Combine(fixture, "local")) ||
                copied.Contains("casey@example.com") || copied.Contains("Ancestor team"))
                throw new InvalidOperationException("Native diagnostics omit the attempt or expose private records.");
            AssertGate();
            CaptureVisualEvidence(window, "workspace-opening-details" + captureSuffix);
            var preferencePath = Path.Combine(settings, "workspace-settings.json");
            var preferences = File.ReadAllBytes(preferencePath);
            var cancel = Find(window, "CancelWorkspaceOpening");
            if (holdReturn)
            {
                cancel.SetFocus();
                Await(() => Find(window, "CancelWorkspaceOpening").Current.HasKeyboardFocus);
                PressCopyKey(0x20);
            }
            else PrimaryClick(() => Find(window, "CancelWorkspaceOpening"));
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "OpeningHeading", "CancelWorkspaceOpening");
                return state["OpeningHeading"].Cached.Name == "Cancelling..." &&
                    !state["CancelWorkspaceOpening"].Cached.IsEnabled;
            });
            if (!Find(window, "OpeningSafeStop").Current.Name.Contains("stop safely"))
                throw new InvalidOperationException("Native cancellation did not explain pending safe-stop waiting.");
            AssertGate();
            Await(() => Find(window, "CopyOpeningDiagnostics").Current.HasKeyboardFocus);
            CaptureVisualEvidence(window, "workspace-opening-cancelling" + captureSuffix);
            release.Set();
            if (!holdReturn)
            {
                Await(() =>
                {
                    var state = ControlObservation.Capture(window, "WorkspaceStartupStatus", "RetryStartupWorkspace");
                    return state["WorkspaceStartupStatus"].Cached.Name.Contains("Opening cancelled") &&
                        state["RetryStartupWorkspace"].Cached.IsEnabled;
                });
                var cancelled = ControlObservation.Capture(window, "WorkspaceStartupStatus", "RetryStartupWorkspace");
                if (!cancelled["WorkspaceStartupStatus"].Cached.Name.Contains(Path.Combine(fixture, "local")) ||
                    cancelled["RetryStartupWorkspace"].Cached.Name != "Open again" ||
                    !preferences.SequenceEqual(File.ReadAllBytes(preferencePath)))
                    throw new InvalidOperationException("Native cancellation lost its neutral attempted location or changed preferences.");
                Await(() => Find(window, "RetryStartupWorkspace").Current.HasKeyboardFocus);
                CaptureVisualEvidence(window, "workspace-opening-cancelled-settings");
                PrimaryClick(() => Find(window, "RetryStartupWorkspace"));
            }
            AwaitRestoredWorkspace(window, Path.Combine(fixture, "local"), "casey@example.com");
            Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
            PublishSmokeWorkspace(window, Path.Combine(fixture, "local"));
            SetSettingsVisible(window, true);
            preferences = File.ReadAllBytes(preferencePath);
            PrimaryClick(() => Find(window, "CreateLocalSqliteWorkspace"));
            Await(() => creationEntered.WaitOne(0) && Find(window, "CancelWorkspaceOpening").Current.IsEnabled);
            var created = Find(window, "OpeningLocation").Current.Name;
            if (!created.StartsWith(Path.Combine(settings, "LocalWorkspaces") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Native Create lost its real managed destination.");
            var creationStep = holdReturn ? "Preparing local access" : "Creating local Workspace";
            AssertGate(created, creationStep);
            if (holdReturn)
            {
                Find(window, "CancelWorkspaceOpening").SetFocus();
                Await(() => Find(window, "CancelWorkspaceOpening").Current.HasKeyboardFocus);
                PressCopyKey(0x20);
            }
            else PrimaryClick(() => Find(window, "CancelWorkspaceOpening"));
            Await(() =>
            {
                var state = ControlObservation.Capture(window, "OpeningHeading", "CancelWorkspaceOpening");
                return state["OpeningHeading"].Cached.Name == "Cancelling..." &&
                    !state["CancelWorkspaceOpening"].Cached.IsEnabled;
            });
            var stopping = ControlObservation.Capture(window, "OpeningSafeStop", "CopyOpeningDiagnostics");
            if (!stopping["OpeningSafeStop"].Cached.Name.Contains("stop safely") ||
                !stopping["CopyOpeningDiagnostics"].Cached.IsEnabled)
                throw new InvalidOperationException("Native creation lost safe-stop waiting or diagnostics.");
            AssertGate(created, creationStep);
            Await(() => Find(window, "CopyOpeningDiagnostics").Current.HasKeyboardFocus);
            CaptureVisualEvidence(window, "workspace-creation-cancelling" + captureSuffix);
            creationRelease.Set();
            if (!holdReturn)
            {
                Await(() =>
                {
                    var state = ControlObservation.Capture(window, "WorkspaceStartupStatus", "RetryStartupWorkspace");
                    return state["WorkspaceStartupStatus"].Cached.Name.Contains("Workspace was created") &&
                        state["RetryStartupWorkspace"].Cached.IsEnabled;
                });
                var retained = ControlObservation.Capture(window, "WorkspaceStartupStatus", "RetryStartupWorkspace");
                var notice = retained["WorkspaceStartupStatus"].Cached.Name;
                if (!notice.Contains("Opening cancelled") || !notice.Contains(created) ||
                    retained["RetryStartupWorkspace"].Cached.Name != "Open again" ||
                    !preferences.SequenceEqual(File.ReadAllBytes(preferencePath)))
                    throw new InvalidOperationException("Native Settings did not explain retained creation without changing preferences.");
                using (var independent = OpenSmokeWorkspace(created))
                    if (independent.People.Count != 0)
                        throw new InvalidOperationException("Retained native creation did not reopen as its committed empty Workspace.");
                Await(() => Find(window, "RetryStartupWorkspace").Current.HasKeyboardFocus);
                CaptureVisualEvidence(window, "workspace-creation-retained-settings");
                PrimaryClick(() => Find(window, "RetryStartupWorkspace"));
            }
            AwaitRestoredWorkspace(window, created);
            if (new WorkspaceSettings(preferencePath).LastWorkspacePath != created)
                throw new InvalidOperationException("Native creation success/open-again did not remember its actual location.");
            Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
            CaptureVisualEvidence(window, "workspace-creation-ready" + captureSuffix);
            ClosePublishedWorkspace(process, created);
        }
        finally
        {
            clipboardDiagnostic?.BeforeCleanup();
            try
            {
                release.Set();
                creationRelease.Set();
                StopApplication(process);
            }
            finally
            {
                clipboardDiagnostic?.AfterCleanup();
                OpeningClipboardNative.ReportOutputFailure(clipboardDiagnostic);
            }
        }
    }

    private static int RunWorkspaceOpeningFixture(string[] args)
    {
        if (args.Length != 5 || args[4] is not ("read" or "return") || !Path.IsPathFullyQualified(args[2]) ||
            !args[2].Contains(Path.DirectorySeparatorChar + ".test-workspaces" + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) || !args[3].StartsWith("OrgExplorer-Opening-", StringComparison.Ordinal))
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
        using var creationRelease = EventWaitHandle.OpenExisting(args[3] + "-creation-release");
        using var creationEntered = EventWaitHandle.OpenExisting(args[3] + "-creation-entered");
        var assemblyPath = Path.ChangeExtension(args[1], ".dll");
        var resolver = new AssemblyDependencyResolver(assemblyPath);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            resolver.ResolveAssemblyToPath(name) is { } resolved ? context.LoadFromAssemblyPath(resolved) : null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window = (Window)Activator.CreateInstance(assembly.GetType("OrgExplorer.Desktop.MainWindow", true)!,
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: new NativeOpeningRead(entered, release,
                creationEntered, creationRelease, args[4] == "return"))], null)!;
        window.ContentRendered += (_, _) => File.WriteAllText(Path.Combine(root, "first-frame.json"),
            JsonSerializer.Serialize(new
            {
                revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                openingVisible = ((FrameworkElement)window.FindName("OpeningPanel")).IsVisible,
                chromeExcluded = !((FrameworkElement)window.FindName("ExplorerChrome")).IsVisible &&
                    !((FrameworkElement)window.FindName("ExplorerChrome")).IsEnabled
            }));
        return application.Run(window);
    }

    private sealed class NativeOpeningRead(EventWaitHandle entered, EventWaitHandle release,
        EventWaitHandle creationEntered, EventWaitHandle creationRelease, bool holdReturn) : IWorkspaceFileObserver
    {
        private bool creating;
        public void Observe(WorkspaceFileEffect effect)
        {
            if (effect.Kind != WorkspaceFileEffectKind.Flush || Path.GetFileName(effect.Path) != "local-workspace.format") return;
            creating = true;
            if (!holdReturn) Hold(creationEntered, creationRelease);
        }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (creating)
            {
                if (holdReturn && phase.Name == "local-sqlite-open" && phase.Kind == WorkspaceStoragePhaseKind.End)
                    Hold(creationEntered, creationRelease);
                return;
            }
            if (phase.Name != (holdReturn ? "local-sqlite-open" : "local-sqlite-read-snapshot") ||
                phase.Kind != (holdReturn ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin)) return;
            Hold(entered, release);
        }
        private static void Hold(EventWaitHandle signal, EventWaitHandle resume)
        {
            signal.Set();
            if (!resume.WaitOne(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("The native owner did not release actual opening work.");
        }
    }
}
