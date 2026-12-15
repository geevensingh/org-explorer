using Microsoft.Extensions.Time.Testing;
using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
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
            VerifyCompiledOpeningCancellation(type, isolated, holdReturn: false);
            VerifyCompiledOpeningCancellation(type, isolated, holdReturn: true);
            VerifyCompiledCreationCancellation(type, holdReturn: false);
            VerifyCompiledCreationCancellation(type, holdReturn: true);
            VerifyCompiledCreationCancellation(type, holdReturn: false, failCreation: true);
            VerifyCompiledOpeningRecovery(type, isolated);
            VerifyCompiledWalFailureRecovery(type, isolated);
        }
        finally
        {
            window?.Close();
            Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previous);
        }
    }

    private static void VerifyCompiledOpeningCancellation(Type type, string root, bool holdReturn)
    {
        var isolated = Path.Combine(root, holdReturn ? "late-cancellation" : "cancellation");
        Directory.CreateDirectory(isolated);
        File.WriteAllText(Path.Combine(isolated, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", isolated);
        var folder = Path.Combine(isolated, "saved");
        WorkspaceFixtures.CopyCurrent(folder);
        var preferencesPath = Path.Combine(isolated, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!new WorkspaceSettings(preferencesPath).OpenWorkspace(seed, folder))
                throw new InvalidOperationException(seed.Status);
        var preferences = File.ReadAllBytes(preferencesPath);
        using var held = new OpeningHeldRead(holdReturn);
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held), (Func<Window, string?>)(_ => null)], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void Settle() => PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
            Control<TextBlock>("WorkflowActivity").Text == "Ready");
        try
        {
            if (Control<Button>("CancelWorkspaceOpeningButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A planned, not-yet-established attempt exposed Cancel.");
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => held.Entered.Task.IsCompleted && Control<Button>("CancelWorkspaceOpeningButton").IsEnabled);
            var attempt = model.Opening!.AttemptId;
            Control<Button>("CancelWorkspaceOpeningButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<TextBlock>("OpeningHeading").Text != "Cancelling..." ||
                !Control<TextBlock>("OpeningSafeStop").Text.Contains("stop safely") ||
                Control<Button>("CancelWorkspaceOpeningButton").IsEnabled ||
                Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("ExplorerChrome").Visibility != Visibility.Collapsed ||
                Control<Button>("OpenWorkspaceButton").IsEnabled ||
                Control<Button>("RetryStartupWorkspaceButton").IsEnabled ||
                !Control<Button>("CopyOpeningDiagnosticsButton").IsEnabled)
                throw new InvalidOperationException("Actual Cancel lost pending safe-stop feedback, diagnostics or competing-action gating.");
            Control<Button>("CancelWorkspaceOpeningButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (model.Opening.AttemptId != attempt || !model.Opening.CancellationRequested)
                throw new InvalidOperationException("Duplicate Cancel replaced or cleared the attempt.");
            window.Close();
            if (Control<FrameworkElement>("ExitDecision").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Closing during cancellation bypassed the existing guarded exit.");
            Control<Button>("CancelExitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            held.Release.Set();
            Settle();
            if (holdReturn)
            {
                if (!model.IsWorkspaceCurrent || model.Opening.Outcome != WorkspaceOpeningOutcome.Ready ||
                    !model.Opening.CancellationRequested || model.PeopleNavigation.SelectedEmail != "casey@example.com" ||
                    Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible ||
                    Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Collapsed ||
                    new WorkspaceSettings(preferencesPath).LastWorkspacePath != folder ||
                    model.CancelWorkspaceOpening(attempt))
                    throw new InvalidOperationException("Completed real local opening must beat an unobserved Cancel and show normal browsing.");
                return;
            }
            if (model.Opening.Outcome != WorkspaceOpeningOutcome.Cancelled || model.IsWorkspaceCurrent ||
                Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains("Opening cancelled") ||
                !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains(folder) ||
                Control<FrameworkElement>("WorkspaceOpeningFailureDetails").Visibility != Visibility.Collapsed ||
                Control<Button>("RetryStartupWorkspaceButton").Content.ToString() != "Open again" ||
                !preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                throw new InvalidOperationException("Cancelled opening lost neutral Settings recovery or changed remembered preferences.");
            var focused = false;
            window.Dispatcher.BeginInvoke(() => focused = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => focused);
            if (!ReferenceEquals(FocusManager.GetFocusedElement(window), Control<Button>("RetryStartupWorkspaceButton")))
                throw new InvalidOperationException("Cancellation did not direct logical focus to Open again.");
            Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            if (!model.IsWorkspaceCurrent || model.Opening.Outcome != WorkspaceOpeningOutcome.Ready ||
                model.Opening.AttemptId == attempt || model.Opening.Mode != WorkspaceOpenMode.ExistingOnly ||
                model.PeopleNavigation.SelectedEmail != "casey@example.com" ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible ||
                model.CancelWorkspaceOpening(attempt))
                throw new InvalidOperationException("Actual Open again did not start a fresh, ready existing-only Workspace.");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Cancellation checks must remain invisible without a native handle.");
        }
        finally
        {
            held.Release.Set();
            Settle();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyCompiledCreationCancellation(Type type, bool holdReturn, bool failCreation = false)
    {
        var isolated = Path.GetFullPath(Path.Combine(".test-workspaces", "create-" + Guid.NewGuid().ToString("N")[..12]));
        Directory.CreateDirectory(isolated);
        File.WriteAllText(Path.Combine(isolated, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", isolated);
        var saved = Path.Combine(isolated, "remembered");
        WorkspaceFixtures.CopyCurrent(saved);
        var preferencesPath = Path.Combine(isolated, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!new WorkspaceSettings(preferencesPath).OpenWorkspace(seed, saved))
                throw new InvalidOperationException(seed.Status);
        var preferences = File.ReadAllBytes(preferencesPath);
        using var held = new OpeningHeldCreation(holdReturn);
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held), (Func<Window, string?>)(_ => null)], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        FileStream? blocked = null;
        void Settle() => PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
            Control<TextBlock>("WorkflowActivity").Text == "Ready");
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Settle();
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("CreateLocalSqliteWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => held.Entered.Task.IsCompleted && Control<Button>("CancelWorkspaceOpeningButton").IsEnabled);
            var attempt = model.Opening!;
            var folder = attempt.Path;
            if (!folder.StartsWith(Path.Combine(isolated, "LocalWorkspaces") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Create did not use its isolated managed destination.");
            Control<Button>("CancelWorkspaceOpeningButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<TextBlock>("OpeningHeading").Text != "Cancelling..." ||
                !Control<TextBlock>("OpeningSafeStop").Text.Contains("stop safely") ||
                Control<Button>("CancelWorkspaceOpeningButton").IsEnabled ||
                Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("ExplorerChrome").Visibility != Visibility.Collapsed ||
                Control<Button>("OpenWorkspaceButton").IsEnabled || Control<Button>("CreateLocalSqliteWorkspaceButton").IsEnabled ||
                !Control<Button>("CopyOpeningDiagnosticsButton").IsEnabled || !holdReturn && model.IsWorkspaceCurrent)
                throw new InvalidOperationException("Creation cancellation did not retain the shared safe-stop gate.");
            Control<Button>("CancelWorkspaceOpeningButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (model.Opening!.AttemptId != attempt.AttemptId)
                throw new InvalidOperationException("Duplicate creation Cancel changed the attempt.");
            if (failCreation)
                blocked = new FileStream(Path.Combine(folder, "workspace.sqlite"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            held.Release.Set();
            Settle();
            if (failCreation)
            {
                if (model.Opening.Outcome != WorkspaceOpeningOutcome.Failed || model.Opening.CreatedWorkspace ||
                    !model.Opening.CancellationRequested || model.IsWorkspaceCurrent ||
                    Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                    !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains("Failed step: Creating local Workspace") ||
                    !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains(model.Opening.FailureReason!) ||
                    Control<TextBlock>("WorkspaceStartupStatus").Text.Contains("Workspace was created") ||
                    Control<FrameworkElement>("WorkspaceOpeningFailureDetails").Visibility != Visibility.Visible ||
                    Control<Button>("RetryStartupWorkspaceButton").Content.ToString() != "Retry" ||
                    !preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                    throw new InvalidOperationException("Actual creation failure during pending Cancel must retain persistent failure Settings, never confirmed creation.");
                return;
            }
            using (var independent = ApplicationWorkflow.CreateFileBacked())
                if (!independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly) || independent.People.Count != 0)
                    throw new InvalidOperationException("Cancelled creation did not retain a valid committed Workspace.");
            if (holdReturn)
            {
                if (!model.IsWorkspaceCurrent || model.Opening.Outcome != WorkspaceOpeningOutcome.Ready ||
                    !model.Opening.CreatedWorkspace || new WorkspaceSettings(preferencesPath).LastWorkspacePath != folder ||
                    Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Completed creation must beat late unobserved cancellation.");
            }
            else
            {
                if (model.Opening.Outcome != WorkspaceOpeningOutcome.Cancelled || !model.Opening.CreatedWorkspace ||
                    Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                    !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains("Workspace was created") ||
                    !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains(folder) ||
                    Control<FrameworkElement>("WorkspaceOpeningFailureDetails").Visibility != Visibility.Collapsed ||
                    Control<Button>("RetryStartupWorkspaceButton").Content.ToString() != "Open again" ||
                    !preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                    throw new InvalidOperationException("Neutral Settings must explicitly explain confirmed retained creation and preserve preferences.");
                var focused = false;
                window.Dispatcher.BeginInvoke(() => focused = true, DispatcherPriority.ContextIdle);
                PumpUntil(() => focused);
                if (!ReferenceEquals(FocusManager.GetFocusedElement(window), Control<Button>("RetryStartupWorkspaceButton")))
                    throw new InvalidOperationException("Retained creation did not focus Open again.");
                Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle();
                if (!model.IsWorkspaceCurrent || model.Opening.Outcome != WorkspaceOpeningOutcome.Ready ||
                    model.Opening.Mode != WorkspaceOpenMode.ExistingOnly || model.Opening.CreatedWorkspace ||
                    new WorkspaceSettings(preferencesPath).LastWorkspacePath != folder)
                    throw new InvalidOperationException("Retained-creation Open again must open the confirmed store without replacement.");
            }
            if (model.CancelWorkspaceOpening(attempt.AttemptId) ||
                window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Creation checks accepted stale Cancel or used a native window.");
        }
        finally
        {
            held.Release.Set();
            Settle();
            blocked?.Dispose();
            ClosePublishedCompiledWindow(window);
            Directory.Delete(isolated, recursive: true);
        }
    }

    private sealed class OpeningHeldCreation(bool holdReturn) : IWorkspaceFileObserver, IDisposable
    {
        private bool creating;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect)
        {
            if (effect.Kind != WorkspaceFileEffectKind.Flush || Path.GetFileName(effect.Path) != "local-workspace.format") return;
            creating = true;
            if (!holdReturn) Hold();
        }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (creating && holdReturn && phase.Name == "local-sqlite-open" && phase.Kind == WorkspaceStoragePhaseKind.End) Hold();
        }
        private void Hold()
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("The creation owner did not release actual storage work.");
        }
        public void Dispose() => Release.Dispose();
    }

    private static void VerifyCompiledOpeningRecovery(Type type, string root)
    {
        var isolated = Path.Combine(root, "recovery");
        Directory.CreateDirectory(isolated);
        File.WriteAllText(Path.Combine(isolated, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", isolated);
        var saved = Path.Combine(isolated, "remembered");
        WorkspaceFixtures.CopyCurrent(saved);
        var preferencesPath = Path.Combine(isolated, "workspace-settings.json");
        var settings = new WorkspaceSettings(preferencesPath);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!settings.OpenWorkspace(seed, saved)) throw new InvalidOperationException(seed.Status);
        var preferences = File.ReadAllBytes(preferencesPath);
        var moved = saved + "-moved";
        Directory.Move(saved, moved);
        var choices = new Queue<string?>();
        choices.Enqueue(null);
        choices.Enqueue(saved);
        var broken = Path.Combine(isolated, "interrupted");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "local-workspace.format"), "OrgExplorer local SQLite Workspace");
        choices.Enqueue(broken);
        choices.Enqueue(null);
        using var held = new OpeningHeldRead();
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held),
                (Func<Window, string?>)(_ => choices.Dequeue())], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void Settle() => PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
            Control<TextBlock>("WorkflowActivity").Text == "Ready");
        void AssertFailure(string path, string step)
        {
            var layout = (FrameworkElement)window.Content;
            layout.Measure(new Size(1100, 800));
            layout.Arrange(new Rect(0, 0, 1100, 800));
            layout.UpdateLayout();
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Visible ||
                !Control<FrameworkElement>("SettingsPanel").IsAncestorOf(Control<FrameworkElement>("WorkspaceStartupPanel")) ||
                !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains(path) ||
                !Control<TextBlock>("WorkspaceStartupStatus").Text.Contains(step))
                throw new InvalidOperationException("Failed opening must retain its attempted location and actual failed step inside Settings. " +
                    $"Settings={Control<FrameworkElement>("SettingsPanel").Visibility}; " +
                    $"Explorer={Control<FrameworkElement>("ExplorerPanel").Visibility}; " +
                    $"Notice={Control<TextBlock>("WorkspaceStartupStatus").Text}");
            var failure = model.Opening!;
            if (failure.Outcome != WorkspaceOpeningOutcome.Failed || model.IsWorkspaceCurrent ||
                model.PeopleNavigation.SelectedEmail is not null ||
                !preferences.SequenceEqual(File.ReadAllBytes(preferencesPath)))
                throw new InvalidOperationException("Failure retained the previous Workspace or changed remembered preferences.");
            if (Control<Expander>("WorkspaceOpeningFailureDetails").IsExpanded ||
                !Control<TextBlock>("WorkspaceOpeningFailureEvidence").Text.Contains(failure.Error!) ||
                !Control<Button>("RetryStartupWorkspaceButton").IsEnabled ||
                !Control<Button>("ChooseAnotherWorkspaceButton").IsEnabled)
                throw new InvalidOperationException("Settings failure lost its disclosure, real error evidence or recovery controls.");
            Control<Expander>("WorkspaceOpeningFailureDetails").IsExpanded = true;
            if (!Control<TextBlock>("WorkspaceOpeningFailureEvidence").Text.Contains(failure.TechnicalDetails!))
                throw new InvalidOperationException("Expanded failure Details discarded the real technical error.");
            Control<Expander>("WorkspaceOpeningFailureDetails").IsExpanded = false;
            var focused = false;
            window.Dispatcher.BeginInvoke(() => focused = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => focused);
            if (!ReferenceEquals(FocusManager.GetFocusedElement(window), Control<Button>("RetryStartupWorkspaceButton")))
                throw new InvalidOperationException("Failure must direct logical focus to Settings Retry.");
        }
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Settle();
            AssertFailure(saved, "Checking location and format");
            var failed = model.Opening!;
            var notice = Control<TextBlock>("WorkspaceStartupStatus").Text;
            Control<Button>("ChooseAnotherWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (model.Opening != failed || Control<TextBlock>("WorkspaceStartupStatus").Text != notice ||
                Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Cancelled recovery selection discarded the failure.");
            Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            AssertFailure(saved, "Checking location and format");
            if (model.Opening!.AttemptId == failed.AttemptId ||
                model.Opening.Mode != WorkspaceOpenMode.ExistingOnly || Directory.Exists(saved))
                throw new InvalidOperationException("Startup Retry must start a fresh ExistingOnly attempt, not create a replacement.");
            Directory.Move(moved, saved);
            Control<Button>("ChooseAnotherWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<FrameworkElement>("OpeningPanel").Visibility != Visibility.Visible ||
                Control<Button>("RetryStartupWorkspaceButton").IsEnabled ||
                Control<Button>("ChooseAnotherWorkspaceButton").IsEnabled)
                throw new InvalidOperationException("Recovery did not reenter the shared gate with competing actions disabled.");
            PumpUntil(() => held.Entered.Task.IsCompleted);
            if (Control<TextBlock>("OpeningStep").Text != "Reading and validating saved data")
                PumpUntil(() => Control<TextBlock>("OpeningStep").Text == "Reading and validating saved data");
                if (window.FindName("CancelWorkspaceOpeningButton") is not Button { IsEnabled: true, Visibility: Visibility.Visible })
                    throw new InvalidOperationException("The actual existing-store opening must expose a working Cancel control.");
            held.Release.Set();
            Settle();
            if (!model.IsWorkspaceCurrent || model.PeopleNavigation.SelectedEmail != "casey@example.com" ||
                Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Explicit previous-Workspace recovery did not restore ordinary browsing.");
            preferences = File.ReadAllBytes(preferencesPath);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            AssertFailure(broken, "Reading and validating saved data");
            notice = Control<TextBlock>("WorkspaceStartupStatus").Text;
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("ChooseAnotherWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<TextBlock>("WorkspaceStartupStatus").Text != notice)
                throw new InvalidOperationException("Returning to Settings or cancelling the picker lost the manual failure.");
            File.Delete(Path.Combine(broken, "local-workspace.format"));
            Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            if (!model.IsWorkspaceCurrent || model.Opening!.Mode != WorkspaceOpenMode.OpenOrCreate ||
                !model.Opening.CompletedSteps.Contains(WorkspaceOpeningStep.Creating) ||
                new WorkspaceSettings(preferencesPath).LastWorkspacePath != broken)
                throw new InvalidOperationException("Manual Retry did not preserve OpenOrCreate and remember actual success.");
            using var reopened = ApplicationWorkflow.CreateFileBacked();
            if (!reopened.OpenWorkspace(broken, WorkspaceOpenMode.ExistingOnly) || reopened.People.Count != 0)
                throw new InvalidOperationException("Successful Retry did not leave a real independently reopenable Workspace.");
            preferences = File.ReadAllBytes(preferencesPath);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var createBlocker = Path.Combine(isolated, "LocalWorkspaces");
            File.WriteAllText(createBlocker, "A real file blocks the managed creation directory.");
            Control<Button>("CreateLocalSqliteWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            var createdPath = model.Opening!.Path;
            AssertFailure(createdPath, "Checking location and format");
            if (model.Opening.Mode != WorkspaceOpenMode.OpenOrCreate ||
                !createdPath.StartsWith(createBlocker + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Create failure did not retain its actual managed destination and mode.");
            File.Delete(createBlocker);
            Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            if (!model.IsWorkspaceCurrent || model.Opening.Path != createdPath ||
                !model.Opening.CompletedSteps.Contains(WorkspaceOpeningStep.Creating) ||
                new WorkspaceSettings(preferencesPath).LastWorkspacePath != createdPath)
                throw new InvalidOperationException("Create Retry did not create and remember its original managed destination.");
            using (var created = ApplicationWorkflow.CreateFileBacked())
                if (!created.OpenWorkspace(createdPath, WorkspaceOpenMode.ExistingOnly) || created.People.Count != 0)
                    throw new InvalidOperationException("Create Retry did not leave an independently reopenable local store.");
            choices.Enqueue(saved);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            if (!model.IsWorkspaceCurrent || model.Compatibility.WorkspacePath != saved)
                throw new InvalidOperationException("Explicit return to the original Workspace failed after Create recovery.");
            // Preflight failure after closing Settings must collapse Explorer/WorkspaceSurface when reopening Settings.
            choices.Enqueue(Path.Combine(AppContext.BaseDirectory, "inside-install-preflight"));
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible ||
                Control<Button>("NoticeRetryButton").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Closing Settings after preflight rejection must return to Explorer with the notice Retry action.");
            Control<Button>("NoticeRetryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("WorkspaceSurface").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Preflight Retry must hide Explorer and WorkspaceSurface when showing Settings. " +
                    $"Settings={Control<FrameworkElement>("SettingsPanel").Visibility}; " +
                    $"Explorer={Control<FrameworkElement>("ExplorerPanel").Visibility}; " +
                    $"Surface={Control<FrameworkElement>("WorkspaceSurface").Visibility}");
            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Recovery control checks must not show a window or create a native handle.");
        }
        finally
        {
            held.Release.Set();
            Settle();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyCompiledWalFailureRecovery(Type type, string root)
    {
        var isolated = Path.Combine(root, "wal-recovery");
        Directory.CreateDirectory(isolated);
        File.WriteAllText(Path.Combine(isolated, "update-settings.json"),
            """{"schemaVersion":1,"checkOnStartup":false}""");
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", isolated);
        var folder = Path.Combine(isolated, "saved");
        WorkspaceFixtures.CopyCurrent(folder);
        var preferencesPath = Path.Combine(isolated, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!new WorkspaceSettings(preferencesPath).OpenWorkspace(seed, folder))
                throw new InvalidOperationException(seed.Status);
        string currentRevision;
        using (var fixture = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False"))
        {
            fixture.Open();
            using var command = fixture.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            if (!Equals(command.ExecuteScalar(), "delete"))
                throw new InvalidOperationException("Failed to prepare DELETE-journal fixture.");
            command.CommandText = "SELECT revision FROM workspace WHERE singleton=1;";
            currentRevision = (string)command.ExecuteScalar()!;
        }
        for (var i = 0; i < 2; i++)
        {
            var id = Guid.NewGuid();
            var receipt = System.Text.Json.JsonSerializer.Serialize(new
            {
                format = 1,
                id,
                baseRevision = currentRevision,
                nextRevision = Guid.NewGuid().ToString("D")
            });
            File.WriteAllText(Path.Combine(folder, $"local-write-{id:N}.json"), receipt);
        }
        using var held = new OpeningHeldRead(phaseName: "local-write-reconcile");
        using var blocker = new SqliteConnection($"Data Source={Path.Combine(folder, "workspace.sqlite")};Pooling=False");
        blocker.Open();
        var reader = blocker.BeginTransaction(deferred: true);
        using (var command = blocker.CreateCommand())
        {
            command.Transaction = reader;
            command.CommandText = "SELECT revision FROM workspace;";
            if (!Equals(command.ExecuteScalar(), currentRevision))
                throw new InvalidOperationException("Shared WAL blocker did not observe the expected revision.");
        }
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: held), (Func<Window, string?>)(_ => null)], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void Settle() => PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
            Control<TextBlock>("WorkflowActivity").Text == "Ready");
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            PumpUntil(() => held.Entered.Task.IsCompleted);
            PumpUntil(() => Control<Button>("CancelWorkspaceOpeningButton").IsEnabled);
            Control<Button>("CancelWorkspaceOpeningButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            held.Release.Set();
            Settle();
            if (model.Opening?.Outcome != WorkspaceOpeningOutcome.Failed ||
                Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                model.LocalSaveError is not null || !model.CanSafelyClose)
                throw new InvalidOperationException("Cancelled WAL setup failure must fail cleanly without leaving a blocking LocalSaveError. " +
                    $"Outcome={model.Opening?.Outcome}; LocalSaveError={model.LocalSaveError}; CanSafelyClose={model.CanSafelyClose}");
            reader.Dispose();
            reader = null;
            blocker.Dispose();
            Control<Button>("RetryStartupWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            if (!model.IsWorkspaceCurrent || !model.CanEditLocalWorkspace ||
                model.Opening?.Outcome != WorkspaceOpeningOutcome.Ready ||
                Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Settings Retry after cancelled WAL setup failure must recover on the same MainWindow. " +
                    $"Outcome={model.Opening?.Outcome}; Status={Control<TextBlock>("StatusText").Text}");
        }
        finally
        {
            held.Release.Set();
            reader?.Dispose();
            blocker.Dispose();
            Settle();
            ClosePublishedCompiledWindow(window);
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
        var clock = new FakeTimeProvider();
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
        const double openingWidth = 1024;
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
            var layout = (FrameworkElement)window.Content;
            layout.Measure(new Size(openingWidth, 728));
            layout.Arrange(new Rect(0, 0, openingWidth, 728));
            layout.UpdateLayout();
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
            layout.Measure(new Size(openingWidth, 728));
            layout.Arrange(new Rect(0, 0, openingWidth, 728));
            layout.UpdateLayout();
            WorkspaceRestoration.AssertRestored(() => new(
                System.Windows.Automation.AutomationProperties.GetHelpText(Control<FrameworkElement>("WorkspaceChrome")),
                Control<TextBlock>("WorkflowActivity").Text,
                System.Windows.Automation.AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceChrome")),
                System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(
                    Control<FrameworkElement>("Email")).GetName(), null),
                folder, awaitState: condition => PumpUntil(condition), expectedEmail: "casey@example.com");
            var focusSettled = false;
            window.Dispatcher.BeginInvoke(() => focusSettled = true, DispatcherPriority.SystemIdle);
            PumpUntil(() => focusSettled);
            if (Control<TreeView>("PeopleList").SelectedItem is not ReportingNode { Person.Email: "casey@example.com" })
                throw new InvalidOperationException("Opening did not retain the realized selected Person row.");
            if (!ReferenceEquals(FocusManager.GetFocusedElement(window), Control<TextBox>("SearchQuery")))
                throw new InvalidOperationException("Completed wide opening/restoration must retain Search logical focus, not " +
                    (FocusManager.GetFocusedElement(window)?.GetType().Name ?? "outside") +
                    " after the queued opening work settled; no native keyboard-focus claim.");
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

    private sealed class OpeningHeldRead(bool holdReturn = false, string? phaseName = null) : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            var expected = phaseName ?? (holdReturn ? "local-sqlite-open" : "local-sqlite-read-snapshot");
            if (phase.Name != expected ||
                phase.Kind != (holdReturn ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin)) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Opening fixture did not release its actual SQLite reader.");
        }
        public void Dispose() => Release.Dispose();
    }
}
