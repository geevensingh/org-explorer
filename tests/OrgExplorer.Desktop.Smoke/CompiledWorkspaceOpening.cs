using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyCompiledWorkspaceOpening(Type type, string settings)
    {
        var previous = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        var isolated = System.IO.Path.Combine(settings, "opening");
        Directory.CreateDirectory(isolated);
        File.WriteAllText(Path.Combine(isolated, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", isolated);
        Window? window = null;
        try
        {
            window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
                [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => null)], null)!;
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility != Visibility.Visible ||
                ((FrameworkElement)window.FindName("ExplorerPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("First launch must present usable Settings, not empty Explorer.");
            ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Explicit first-run Settings preparation did not close Settings.");
            ((Button)window.FindName("OpenSettingsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settled = false;
            window.Dispatcher.BeginInvoke(() => settled = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => settled);
            if (((FrameworkElement)window.FindName("SettingsPanel")).Visibility != Visibility.Visible ||
                FocusManager.GetFocusedElement(window) is not Button { Name: "OpenWorkspaceButton" })
                throw new InvalidOperationException("The profile-journey first-run Settings gesture lost OpenWorkspace.");
            window.Close();
            window = null;
            VerifyCompiledPendingOpening(type, isolated);
        }
        finally
        {
            window?.Close();
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previous);
        }
    }

    private static void VerifyCompiledPendingOpening(Type type, string root)
    {
        var folder = Path.Combine(root, "local");
        WorkspaceFixtures.CopyCurrent(folder);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!new WorkspaceSettings(Path.Combine(root, "workspace-settings.json")).OpenWorkspace(seed, folder))
                throw new InvalidOperationException(seed.Status);
        using var held = new OpeningHeldRead();
        var clock = new SnapshotClock();
        string? copied = null;
        var choices = new Queue<string?>();
        choices.Enqueue(null);
        choices.Enqueue(folder);
        var invalid = Path.Combine(root, "invalid");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "local-workspace.format"), "invalid");
        choices.Enqueue(invalid);
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held), (Func<Window, string?>)(_ => choices.Dequeue()),
                    (Action<string>)(text => copied = text), TimeProvider.System, clock], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void AssertGate()
        {
            if (Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("ExplorerChrome").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("ExplorerChrome").IsEnabled ||
                new WindowInteropHelper(window).Handle != IntPtr.Zero || window.IsVisible)
                throw new InvalidOperationException("Opening must exclude all Explorer chrome before Show, without a native handle.");
            foreach (var name in new[] { "SearchQuery", "OpenSettingsButton", "OpenWorkspaceButton", "PersonNotes", "TeamNotes" })
                if (Control<FrameworkElement>(name).IsEnabled)
                    throw new InvalidOperationException(name + " remains reachable during opening.");
        }
        try
        {
            AssertGate();
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => held.Entered.Task.IsCompleted);
            AssertGate();
            PumpUntil(() => Control<TextBlock>("OpeningStep").Text == "Reading and validating saved data");
            if (Control<Expander>("OpeningDetails").IsExpanded ||
                Control<TextBlock>("OpeningLocation").Text != folder ||
                Control<TextBlock>("OpeningCompleted").Text != "Checking location and format")
                throw new InvalidOperationException("Essential real progress must be visible outside collapsed Details.");
            clock.Advance(TimeSpan.FromMilliseconds(9999));
            PumpUntil(() => Control<TextBlock>("OpeningElapsed").Text == "Elapsed: 9.9 seconds");
            if (Control<TextBlock>("OpeningSlow").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The slow-opening notice appeared before ten seconds.");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var dispatched = false;
            window.Dispatcher.BeginInvoke(() => dispatched = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => dispatched);
            if (Control<TextBlock>("OpeningSlow").Visibility != Visibility.Visible)
                throw new InvalidOperationException("The real presentation did not acknowledge ten seconds.");
            clock.Advance(TimeSpan.FromMilliseconds(101));
            PumpUntil(() => Control<TextBlock>("OpeningElapsed").Text == "Elapsed: 10.1 seconds");
            if (Control<TextBlock>("OpeningCompleted").Text != "Checking location and format" ||
                model.Opening!.Outcome != WorkspaceOpeningOutcome.Opening)
                throw new InvalidOperationException("Controlled time fabricated stage completion.");
            Control<Expander>("OpeningDetails").IsExpanded = true;
            Control<Button>("CopyOpeningDiagnosticsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (copied is null || !copied.Contains("Reading and validating saved data") || !copied.Contains(folder) ||
                copied.Contains("casey@example.com") || copied.Contains("Ancestor team"))
                throw new InvalidOperationException("Pending Copy must describe actual attempt evidence without private records.");
            if (FocusManager.GetFocusedElement(window) is not Button { Name: "CopyOpeningDiagnosticsButton" })
                throw new InvalidOperationException("Logical focus escaped the loading controls.");
            held.Release.Set();
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (!model.IsWorkspaceCurrent || model.PeopleNavigation.SelectedEmail != "casey@example.com" ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Ready must retain the normal selected browsing view.");
            var preferences = File.ReadAllBytes(Path.Combine(root, "workspace-settings.json"));
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                !preferences.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "workspace-settings.json"))))
                throw new InvalidOperationException("Chooser cancellation changed the ready Workspace/view.");
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible ||
                Control<TextBlock>("OpeningCompleted").Text.Length != 0)
                throw new InvalidOperationException("Manual reopen reused stale completed progress.");
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed);
            if (model.Opening!.Outcome != WorkspaceOpeningOutcome.Failed ||
                !Control<TextBlock>("StatusText").Text.Contains("could not be opened") ||
                !preferences.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "workspace-settings.json"))))
                throw new InvalidOperationException("Failed open must leave loading with its original error and preference.");
        }
        finally
        {
            held.Release.Set();
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready");
            ClosePublishedCompiledWindow(window);
        }
    }

    private sealed class OpeningHeldRead : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-read-snapshot" || phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Opening fixture did not release its actual SQLite reader.");
        }
        public void Dispose() => Release.Dispose();
    }
}
