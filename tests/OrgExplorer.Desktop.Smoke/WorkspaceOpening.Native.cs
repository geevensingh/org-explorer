using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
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
        var focus = CreateOpeningFocusCapture(OpeningFocusCapture.Role.Parent, name,
            Path.ChangeExtension(executable, ".dll"));
        MemoryMappedFile? focusSection = null;
        MemoryMappedViewAccessor? focusView = null;
        OpeningFocusChannel? focusChannel = null;
        try
        {
            focusSection = MemoryMappedFile.CreateNew(name + "-focus", OpeningFocusChannel.Bytes);
            focusView = focusSection.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
            focusChannel = new(focusView);
            focusChannel.Initialize();
        }
        catch (Exception error) { focus.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error); }
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.Environment["ORG_EXPLORER_SETTINGS_DIRECTORY"] = settings;
        foreach (var argument in new[] { typeof(Program).Assembly.Location, "--workspace-opening-fixture",
            executable, fixture, name }) start.ArgumentList.Add(argument);
        Process? process = null;
        var ownedProcessId = -1;
        var terminal = new OpeningFocusTerminal();
        var verdict = OpeningFocusCapture.Outcome.Interrupted;
        Exception? original = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Opening host did not launch.");
            Applications.Add(process);
            ownedProcessId = process.Id;
            try { _ = terminal.ObserveAsync(process.StandardError); }
            catch (Exception error) { focus.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error); }
            focus.Phase(OpeningFocusCapture.Boundary.Constructed);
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
            focus.Phase(OpeningFocusCapture.Boundary.FirstFrame);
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
            focus.Phase(OpeningFocusCapture.Boundary.BeforeRelease);
            release.Set();
            AwaitRestoredWorkspace(window, Path.Combine(fixture, "local"), "casey@example.com");
            focus.Phase(OpeningFocusCapture.Boundary.Restored);
            focus.Phase(OpeningFocusCapture.Boundary.FocusWait);
            Await(() =>
            {
                AutomationElement? search = null;
                return focus.ObservePredicate(
                    () => (search = Find(window, "SearchQuery")).Current.HasKeyboardFocus,
                    () =>
                    {
                        if (search is null) return null;
                        var current = search.Current;
                        var bounds = current.BoundingRectangle;
                        return new OpeningFocusCapture.State(Enabled: current.IsEnabled,
                            Focusable: current.IsKeyboardFocusable, Offscreen: current.IsOffscreen,
                            Bounds: bounds.IsEmpty ? null : new(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                            BoundsEmpty: bounds.IsEmpty);
                    });
            });
            ClosePublishedWorkspace(process, Path.Combine(fixture, "local"));
            verdict = OpeningFocusCapture.Outcome.Passed;
        }
        catch (Exception error)
        {
            original = error;
            verdict = error is OperationCanceledException
                ? OpeningFocusCapture.Outcome.Interrupted : OpeningFocusCapture.Outcome.Failed;
            throw;
        }
        finally
        {
            focus.Phase(OpeningFocusCapture.Boundary.Outcome);
            OpeningFocusChannel.ReadResult? fixtureEvidence = null;
            int? exitCode = null;
            try
            {
                release.Set();
                if (process is not null)
                {
                    StopApplication(process);
                    if (process.HasExited) exitCode = process.ExitCode;
                }
                fixtureEvidence = focusChannel?.Read(ownedProcessId);
                process?.Dispose();
            }
            catch (Exception error)
            {
                if (original is null)
                {
                    original = error;
                    verdict = OpeningFocusCapture.Outcome.Failed;
                }
                throw;
            }
            finally
            {
                DisposeOpeningFocus(focusView, focus);
                DisposeOpeningFocus(focusSection, focus);
                focus.EmitOnce(verdict, original, () => fixtureEvidence,
                    json => File.WriteAllText(Path.Combine(Path.GetDirectoryName(diagnostics)!,
                        name + "-" + OpeningFocusCapture.Prefix + ".json"), json), Console.Error.WriteLine,
                    () => terminal.Snapshot with { ExitCode = exitCode });
            }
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
        var focus = CreateOpeningFocusCapture(OpeningFocusCapture.Role.Fixture, args[3], assembly.Location);
        MemoryMappedFile? focusSection = null;
        MemoryMappedViewAccessor? focusView = null;
        OpeningFocusChannel? focusChannel = null;
        try
        {
            focusSection = MemoryMappedFile.OpenExisting(args[3] + "-focus");
            focusView = focusSection.CreateViewAccessor(0, OpeningFocusChannel.Bytes);
            focusChannel = new(focusView);
            focusChannel.Probe(focus, () => focusChannel.PublishBinding(focus.Snapshot.Binding!));
        }
        catch (Exception error) { focus.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error); }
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
        var exitCode = 0;
        var terminalOutputSucceeded = true;
        try
        {
            ObserveOpeningFocus(window, focus, focusChannel);
            exitCode = application.Run(window);
        }
        finally
        {
            terminalOutputSucceeded = OpeningFocusTerminal.FinishChild(focus,
                [focusView, focusSection], Console.Error.WriteLine);
        }
        return !terminalOutputSucceeded && exitCode == 0 ? OpeningFocusTerminal.OutputFailureExitCode : exitCode;
    }

    private static OpeningFocusCapture CreateOpeningFocusCapture(OpeningFocusCapture.Role role,
        string identity, string assembly) => OpeningFocusCapture.Create(role, identity,
            Environment.GetEnvironmentVariable("GITHUB_SHA"), Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), () =>
            {
                using var stream = File.OpenRead(assembly);
                return Convert.ToHexString(SHA256.HashData(stream));
            });

    private static void DisposeOpeningFocus(IDisposable? resource, OpeningFocusCapture capture)
    {
        try { resource?.Dispose(); }
        catch (Exception error)
        {
            capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Transport, error);
            try { Console.Error.WriteLine(OpeningFocusCapture.Prefix + " collectionComplete=false disposalFault=" +
                error.GetType().Name + " hResult=" + error.HResult); }
            catch (Exception fallback) { capture.DiagnosticFault(OpeningFocusCapture.FaultStage.Emit, fallback); }
        }
    }

    private static void ObserveOpeningFocus(Window window, OpeningFocusCapture capture, OpeningFocusChannel? channel)
    {
        try
        {
            var search = (UIElement)window.FindName("SearchQuery");
            var copy = (UIElement)window.FindName("CopyOpeningDiagnosticsButton");
            var opening = (FrameworkElement)window.FindName("OpeningPanel");
            var boundary = OpeningFocusCapture.Boundary.Constructed;
            OpeningFocusCapture.Subject Classify(object? element) =>
                ReferenceEquals(element, search) ? OpeningFocusCapture.Subject.Search :
                ReferenceEquals(element, copy) ? OpeningFocusCapture.Subject.Copy :
                element is DependencyObject dependency && System.Windows.Window.GetWindow(dependency) == window
                    ? OpeningFocusCapture.Subject.OtherOwned : OpeningFocusCapture.Subject.Outside;
            void Record(OpeningFocusCapture.Signal signal, object? source = null)
            {
                void Probe()
                {
                    var sample = capture.Capture(signal, boundary, () => new(
                        Enabled: search.IsEnabled, Focusable: search.Focusable, Visible: search.IsVisible,
                        WindowActive: window.IsActive, OpeningVisible: opening.IsVisible,
                        Logical: Classify(FocusManager.GetFocusedElement(window)),
                        Keyboard: Classify(Keyboard.FocusedElement), EventSource: Classify(source)));
                    channel?.Publish(sample);
                }
                if (channel is null) Probe();
                else channel.Probe(capture, Probe);
            }
            window.Activated += (_, _) => Record(OpeningFocusCapture.Signal.Activated);
            window.Deactivated += (_, _) => Record(OpeningFocusCapture.Signal.Deactivated);
            window.ContentRendered += (_, _) =>
            {
                if (boundary == OpeningFocusCapture.Boundary.Constructed)
                    boundary = OpeningFocusCapture.Boundary.FirstFrame;
                Record(OpeningFocusCapture.Signal.Phase);
            };
            opening.IsVisibleChanged += (_, _) =>
            {
                if (!opening.IsVisible && boundary != OpeningFocusCapture.Boundary.Constructed)
                    boundary = OpeningFocusCapture.Boundary.Restored;
                Record(OpeningFocusCapture.Signal.OpeningVisibility);
            };
            window.AddHandler(UIElement.GotFocusEvent, new RoutedEventHandler((_, e) =>
                Record(OpeningFocusCapture.Signal.LogicalGot, e.OriginalSource)), true);
            window.AddHandler(UIElement.LostFocusEvent, new RoutedEventHandler((_, e) =>
                Record(OpeningFocusCapture.Signal.LogicalLost, e.OriginalSource)), true);
            window.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
                Record(OpeningFocusCapture.Signal.KeyboardGot, e.NewFocus)), true);
            window.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
                Record(OpeningFocusCapture.Signal.KeyboardLost, e.OldFocus)), true);
            Record(OpeningFocusCapture.Signal.Phase);
        }
        catch (Exception error)
        {
            capture.DiagnosticFault(OpeningFocusCapture.FaultStage.AdditionalRead, error);
            channel?.Probe(capture, () => { });
        }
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
