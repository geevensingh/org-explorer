using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyCompiledWorkspaceExit(Type windowType, string settings)
    {
        var path = Path.Combine(settings, "compiled-exit");
        SeedRecoveryWorkspace(path);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            if (!seed.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly) ||
                !seed.ConfigureSynchronizationFolder(Path.Combine(settings, "compiled-exit-sync")) || !seed.SyncNow())
                throw new InvalidOperationException(seed.Status);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = false;
        var publisher = new AutomaticSnapshotPublicationGate(() => hold, entered.Set,
            () => release.Wait(TimeSpan.FromSeconds(10)));
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(filePublisher: publisher), (Func<Window, string?>)(_ => CompiledWorkspaceChoices.Dequeue())], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ChooseCompiledWorkspace(window, path);
            PumpUntil(() => model.People.Count == 2 && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var manager = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, manager, TreeView.SelectedItemChangedEvent));
            Control<Button>("EditProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<TextBox>("Department").Text = "Unsubmitted exit department";
            var draft = model.ProfileEdit;
            var selection = model.PeopleNavigation;
            if (window.FindName("ExitDecision") is not FrameworkElement decision ||
                UIElementAutomationPeer.CreatePeerForElement(decision)?.GetAutomationId() != "ExitDecision" ||
                window.FindName("CancelExitButton") is not Button cancel)
                throw new InvalidOperationException("The compiled window has no nonmodal exit decision.");
            window.Close();
            if (window.FindName("ExitDecision") is not FrameworkElement { Visibility: Visibility.Visible } ||
                closed)
                throw new InvalidOperationException("Normal close must expose a nonmodal Exit anyway / Cancel decision, not a secondary profile dialog or silent veto.");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<FrameworkElement>("ExitDecision").Visibility == Visibility.Collapsed);
            if (closed || model.ProfileEdit != draft || model.PeopleNavigation != selection ||
                Control<TextBox>("Department").Text != "Unsubmitted exit department" || window.IsVisible ||
                new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Cancel changed the exact profile/selection or created a native window.");
            Control<Button>("CancelProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var notes = Control<UserControl>("TeamNotes");
            ((Button)notes.FindName("NewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((TextBox)notes.FindName("MarkdownEditor")).Text = "Before held exit publication";
            PumpUntil(() => model.CanSafelyClose);
            hold = true;
            window.Close();
            PumpUntil(() => entered.IsSet);
            // Repeated close requests share this intent; Cancel invalidates all of them.
            window.Close();
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((TextBox)notes.FindName("MarkdownEditor")).Text = "Newer writing after canceled exit";
            PumpUntil(() => model.CanSafelyClose);
            hold = false;
            release.Set();
            PumpUntil(() => !model.IsSynchronizing);
            if (closed || Control<FrameworkElement>("ExitDecision").Visibility != Visibility.Collapsed ||
                !model.Synchronization.HasUnpublishedChanges ||
                ((TextBox)notes.FindName("MarkdownEditor")).Text != "Newer writing after canceled exit")
                throw new InvalidOperationException("A repeated/canceled close intent's old publication closed the window or acknowledged newer writing.");
            window.Close();
            PumpUntil(() => closed);
            using var reading = ApplicationWorkflow.CreateFileBacked();
            if (!reading.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly) ||
                reading.GetRelationships("morgan@example.com")!.Person.Department is not null ||
                reading.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("Normal exit implicitly saved an explicit draft or failed latest publication.");
            Console.WriteLine("PASS: invisible compiled exit decision, exact Cancel, explicit profile nonmutation and latest-publication normal close; no native interaction claimed.");
        }
        finally
        {
            hold = false;
            release.Set();
            if (!closed)
            {
                model.CancelProfileEdit();
                window.Close();
                PumpUntil(() => closed);
            }
        }
        VerifyCompiledLocalOnlyWorkspaceExit(windowType, settings);
    }

    private static void VerifyCompiledLocalOnlyWorkspaceExit(Type windowType, string settings)
    {
        // 1. Clean local-only Workspace (including after a failed Configure leaving Folder null):
        //    Settings summary reports local-only text, toolbar stays NotConfigured, explicit draft still blocks,
        //    and clean close finishes without ever showing ExitDecision.
        var path = Path.Combine(settings, "local-only-exit");
        SeedRecoveryWorkspace(path);
        var choices = new Queue<string>();
        choices.Enqueue(path);
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => choices.Dequeue())], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var exitDecisionShown = false;
        var decision = Control<FrameworkElement>("ExitDecision");
        var visibilityDescriptor = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(FrameworkElement));
        EventHandler watchDecision = (_, _) =>
        {
            if (decision.Visibility == Visibility.Visible) exitDecisionShown = true;
        };
        visibilityDescriptor.AddValueChanged(decision, watchDecision);
        try
        {
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.People.Count == 2 && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var syncIcon = Control<FrameworkElement>("WorkspaceSyncStatus");
            if (AutomationProperties.GetItemStatus(syncIcon) != "NotConfigured" ||
                !string.Equals(syncIcon.ToolTip as string,
                    "No synchronization folder configured — changes stay on this computer only", StringComparison.Ordinal))
                throw new InvalidOperationException("Unconfigured local-only Workspace did not show NotConfigured toolbar status.");
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Control<TextBlock>("SynchronizationStatus").Text !=
                "No synchronization folder configured. Changes stay on this computer only.")
                throw new InvalidOperationException("Settings summary did not report local-only text: " +
                    Control<TextBlock>("SynchronizationStatus").Text);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var manager = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, manager, TreeView.SelectedItemChangedEvent));

            // Local-only explicit draft must still open ExitDecision ("may be lost", not "remains on this computer").
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(manager, manager.Reports.Single(), TreeView.SelectedItemChangedEvent));
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(manager.Reports.Single(), manager, TreeView.SelectedItemChangedEvent));
            Control<Button>("EditProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<TextBox>("Department").Text = "Unsubmitted local-only department";
            Control<TextBox>("SearchQuery").Text = "unmatched-exit-query";
            var draft = model.ProfileEdit;
            var personNotes = Control<UserControl>("PersonNotes");
            var personWriting = ((TextBox)personNotes.FindName("MarkdownEditor")).Text;
            void AssertRetainedHistory()
            {
                if (closed || Control<TextBlock>("Email").Text != "morgan@example.com" ||
                    model.PeopleNavigation.SelectedEmail != "morgan@example.com" ||
                    !Control<Button>("PersonBackButton").IsEnabled || Control<Button>("PersonForwardButton").IsEnabled ||
                    Control<TextBox>("SearchQuery").Text != "unmatched-exit-query" ||
                    model.ProfileEdit != draft || Control<TextBox>("Department").Text != "Unsubmitted local-only department" ||
                    ((TextBox)personNotes.FindName("MarkdownEditor")).Text != personWriting)
                    throw new InvalidOperationException("Canceled local-only exit changed the exact Person, history, query or retained writing before the opposite mouse input.");
            }
            AssertRetainedHistory();
            ControlReadiness.AssertExcludedMousePersonHistory(
                forward =>
                {
                    window.Close();
                    if (closed || decision.Visibility != Visibility.Visible ||
                        Control<Button>("PersonBackButton").IsEnabled || Control<Button>("PersonForwardButton").IsEnabled ||
                        !Control<TextBlock>("ExitRisk").Text.Contains("may be lost", StringComparison.Ordinal) ||
                        Control<TextBlock>("ExitRisk").Text.Contains("remains on this computer", StringComparison.Ordinal))
                        throw new InvalidOperationException("Local-only explicit draft did not suspend history and show local-loss ExitDecision: " +
                            Control<TextBlock>("ExitRisk").Text);
                    RaiseCompiledHistoryMouse(Control<Button>("CancelExitButton"), forward, consumed: false);
                    if (decision.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("Excluded mouse history dismissed the local-only exit decision.");
                },
                () =>
                {
                    Control<Button>("CancelExitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => decision.Visibility == Visibility.Collapsed);
                }, AssertRetainedHistory);
            Control<Button>("CancelProfileButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // Failed Configure leaving Folder null keeps NotConfigured and shows error under local-only Settings summary.
            choices.Enqueue(Path.Combine(path, "nested-sync"));
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Control<Button>("ConfigureSynchronizationFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.Synchronization.Error is not null &&
                Control<Button>("ConfigureSynchronizationFolderButton").IsEnabled);
            if (model.Synchronization.Folder is not null ||
                AutomationProperties.GetItemStatus(syncIcon) != "NotConfigured" ||
                Control<TextBlock>("SynchronizationStatus").Text !=
                "No synchronization folder configured. Changes stay on this computer only.\n" + model.Synchronization.Error)
                throw new InvalidOperationException("Failed Configure with Folder null produced unexpected status: " +
                    Control<TextBlock>("SynchronizationStatus").Text);
            Control<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // Clean local-only normal close succeeds without ever showing ExitDecision.
            exitDecisionShown = false;
            window.Close();
            PumpUntil(() => closed);
            if (exitDecisionShown || decision.Visibility != Visibility.Collapsed ||
                window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Clean local-only normal close flashed ExitDecision or created a native window.");
        }
        finally
        {
            visibilityDescriptor.RemoveValueChanged(decision, watchDecision);
            if (!closed)
            {
                model.CancelProfileEdit();
                Control<Button>("CancelExitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                model.Dispose();
            }
        }
        using (var reopened = ApplicationWorkflow.CreateFileBacked())
        {
            var laterSync = Path.Combine(settings, "local-only-later-sync");
            if (!reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly) ||
                reopened.GetPersonNotes("morgan@example.com").Single().Markdown != "Independent exact recovery writing" ||
                !reopened.ConfigureSynchronizationFolder(laterSync) || !reopened.SyncNow() ||
                reopened.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("Reopened local-only Workspace lost committed edits or failed later publication: " +
                    reopened.Status);
        }

        // 2. Local-only pending note autosave holds exit until locally committed, then closes cleanly without SyncNow.
        var notePath = Path.Combine(settings, "local-only-note-exit");
        SeedRecoveryWorkspace(notePath);
        using var commitObserver = new SaveStatusObserver();
        var noteChoices = new Queue<string>([notePath]);
        var noteWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: commitObserver),
                (Func<Window, string?>)(_ => noteChoices.Dequeue())], null)!;
        T NoteControl<T>(string name) where T : FrameworkElement => (T)noteWindow.FindName(name);
        var noteModel = (WorkspaceViewModel)NoteControl<TreeView>("PeopleList").DataContext;
        var noteClosed = false;
        noteWindow.Closed += (_, _) => noteClosed = true;
        Guid? pendingNoteId = null;
        try
        {
            NoteControl<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NoteControl<Button>("OpenWorkspaceButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => noteModel.People.Count == 2 && NoteControl<TextBlock>("WorkflowActivity").Text == "Ready");
            var manager = noteModel.ReportingRoots.Single();
            NoteControl<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, manager, TreeView.SelectedItemChangedEvent));
            var notes = NoteControl<UserControl>("TeamNotes");
            ((Button)notes.FindName("NewButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pendingNoteId = noteModel.TeamNotesView.SelectedNote!.Id;
            commitObserver.Hold("local-sqlite-commit");
            ((TextBox)notes.FindName("NoteTitle")).Text = "Local-only exit drain";
            ((TextBox)notes.FindName("MarkdownEditor")).Text = "Drained before local-only close";
            PumpUntil(() => commitObserver.Entered.IsSet);
            noteWindow.Close();
            if (noteClosed || NoteControl<FrameworkElement>("ExitDecision").Visibility != Visibility.Visible ||
                !NoteControl<TextBlock>("ExitRisk").Text.Contains("may be lost", StringComparison.Ordinal) ||
                NoteControl<TextBlock>("ExitRisk").Text.Contains("remains on this computer", StringComparison.Ordinal))
                throw new InvalidOperationException("Held local-only note autosave did not hold exit with local-loss messaging.");
            commitObserver.ClearHold();
            PumpUntil(() => noteClosed);
        }
        finally
        {
            commitObserver.ClearHold();
            if (!noteClosed)
            {
                NoteControl<Button>("CancelExitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                noteModel.Dispose();
            }
        }
        using (var reopened = ApplicationWorkflow.CreateFileBacked())
        {
            if (!reopened.OpenWorkspace(notePath, WorkspaceOpenMode.ExistingOnly) ||
                reopened.BeginNoteDraft(NoteScope.Team, "morgan@example.com", pendingNoteId!.Value)?.Markdown !=
                "Drained before local-only close")
                throw new InvalidOperationException("Local-only close did not commit held note writing before exiting.");
        }

        // 3. Active Configure folder on a local-only Workspace still holds close and publishes once completed.
        var configPath = Path.Combine(settings, "local-only-active-config");
        var configFolder = Path.Combine(settings, "local-only-active-sync");
        SeedRecoveryWorkspace(configPath);
        using var configStore = ApplicationWorkflow.CreateFileBacked();
        if (!configStore.OpenWorkspace(configPath, WorkspaceOpenMode.ExistingOnly))
            throw new InvalidOperationException(configStore.Status);
        var proxy = DispatchProxy.Create<IApplicationWorkflow, QueuedSynchronizationBoundary>();
        var boundary = (QueuedSynchronizationBoundary)(object)proxy;
        boundary.Inner = configStore;
        boundary.CallerOwnsLifetime = true;
        using var configEntered = new ManualResetEventSlim();
        using var configRelease = new ManualResetEventSlim();
        boundary.BeforeConfigure = () =>
        {
            configEntered.Set();
            if (!configRelease.Wait(TimeSpan.FromSeconds(10)))
                throw new IOException("Held local-only Configure was not released.");
        };
        var configWindow = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [proxy, (Func<Window, string?>)(_ => configFolder)], null)!;
        T ConfigControl<T>(string name) where T : FrameworkElement => (T)configWindow.FindName(name);
        var configModel = (WorkspaceViewModel)ConfigControl<TreeView>("PeopleList").DataContext;
        var configClosed = false;
        configWindow.Closed += (_, _) => configClosed = true;
        try
        {
            ConfigControl<Button>("OpenSettingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ConfigControl<Button>("ConfigureSynchronizationFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => configEntered.IsSet);
            if (AutomationProperties.GetItemStatus(ConfigControl<FrameworkElement>("WorkspaceSyncStatus")) != "Syncing")
                throw new InvalidOperationException("Active Configure from local-only did not show Syncing toolbar indicator.");
            configWindow.Close();
            var waiting = Stopwatch.StartNew();
            PumpUntil(() => configClosed || waiting.Elapsed >= TimeSpan.FromMilliseconds(200));
            var exitRiskText = ConfigControl<TextBlock>("ExitRisk").Text;
            var configNoticeCount = exitRiskText.Split("configuration is in progress", StringSplitOptions.None).Length - 1;
            if (configClosed || ConfigControl<FrameworkElement>("ExitDecision").Visibility != Visibility.Visible ||
                configNoticeCount != 1 || exitRiskText.Contains("may be lost", StringComparison.Ordinal))
                throw new InvalidOperationException("Active Configure from local-only did not hold exit with a single configuration message: " +
                    exitRiskText);
            configRelease.Set();
            PumpUntil(() => configClosed);
        }
        finally
        {
            configRelease.Set();
            if (!configClosed)
            {
                ConfigControl<Button>("CancelExitButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                configModel.Dispose();
                SpinWait.SpinUntil(() => !configModel.IsSynchronizing, TimeSpan.FromSeconds(5));
            }
        }
        using (var reopened = ApplicationWorkflow.CreateFileBacked())
        {
            if (!reopened.OpenWorkspace(configPath, WorkspaceOpenMode.ExistingOnly) ||
                reopened.Synchronization.Folder != configFolder ||
                reopened.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("Close during active Configure from local-only did not finish and publish: " +
                    reopened.Status);
        }
        Console.WriteLine("PASS: compiled local-only clean exit (including after failed Configure), local-only draft/autosave blocking, and active Configure hold/publish verified without a native window.");
    }
}
