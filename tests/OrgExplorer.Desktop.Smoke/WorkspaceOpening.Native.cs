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
        var fixture = Path.Combine(root, "opening-native");
        var settings = Path.Combine(fixture, "settings");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        var name = "OrgExplorer-Opening-" + Guid.NewGuid().ToString("N");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-release");
        using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-entered");
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.Environment["ORG_EXPLORER_SETTINGS_DIRECTORY"] = settings;
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "--workspace-opening-fixture",
            executable, fixture, name }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Opening host did not launch.");
        Applications.Add(process);
        try
        {
            var window = Window(process, allowOpening: true);
            Await(() => entered.WaitOne(0) && File.Exists(Path.Combine(fixture, "first-frame.json")));
            using var frame = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture, "first-frame.json")));
            if (!frame.RootElement.GetProperty("openingVisible").GetBoolean() ||
                !frame.RootElement.GetProperty("chromeExcluded").GetBoolean())
                throw new InvalidOperationException("The first rendered app frame flashed Explorer instead of loading.");
            void AssertGate()
            {
                if (Find(window, "WorkspaceOpening").Current.IsOffscreen ||
                    Find(window, "OpeningLocation").Current.Name != Path.Combine(fixture, "local") ||
                    Find(window, "OpeningStep").Current.Name != "Reading and validating saved data")
                    throw new InvalidOperationException("Native opening lost actual location/progress.");
                foreach (var id in new[] { "SearchQuery", "OpenSettings", "OpenWorkspace", "EditProfile", "ImportPath" })
                {
                    var control = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                    if (control is not null && (!control.Current.IsOffscreen || control.Current.IsEnabled))
                        throw new InvalidOperationException(id + " remains an available Explorer interaction target.");
                }
            }
            AssertGate();
            CaptureVisualEvidence(window, "workspace-opening-first-frame");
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
            Await(() => System.Windows.Clipboard.GetText().Contains("Reading and validating saved data"));
            var copied = System.Windows.Clipboard.GetText();
            if (!copied.Contains(Path.Combine(fixture, "local")) ||
                copied.Contains("casey@example.com") || copied.Contains("Ancestor team"))
                throw new InvalidOperationException("Native diagnostics omit the attempt or expose private records.");
            AssertGate();
            CaptureVisualEvidence(window, "workspace-opening-details");
            release.Set();
            AwaitRestoredWorkspace(window, Path.Combine(fixture, "local"), "casey@example.com");
            Await(() => Find(window, "SearchQuery").Current.HasKeyboardFocus);
            ClosePublishedWorkspace(process, Path.Combine(fixture, "local"));
        }
        finally
        {
            release.Set();
            StopApplication(process);
        }
    }

    private static int RunWorkspaceOpeningFixture(string[] args)
    {
        if (args.Length != 4 || !Path.IsPathFullyQualified(args[2]) ||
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
        var assemblyPath = Path.ChangeExtension(args[1], ".dll");
        var resolver = new AssemblyDependencyResolver(assemblyPath);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            resolver.ResolveAssemblyToPath(name) is { } resolved ? context.LoadFromAssemblyPath(resolved) : null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var window = (Window)Activator.CreateInstance(assembly.GetType("OrgExplorer.Desktop.MainWindow", true)!,
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: new NativeOpeningRead(entered, release)),
                (Func<Window, string?>)(_ => folder)], null)!;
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

    private sealed class NativeOpeningRead(EventWaitHandle entered, EventWaitHandle release) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-read-snapshot" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            entered.Set();
            if (!release.WaitOne(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("The native owner did not release the actual opening read.");
        }
    }
}
