using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private sealed class SaveStatusObserver : IWorkspaceFileObserver, IDisposable
    {
        private string? phaseToHold;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public void Hold(string phaseName)
        {
            Entered.Reset();
            Release.Reset();
            Volatile.Write(ref phaseToHold, phaseName);
        }

        public void ClearHold()
        {
            Volatile.Write(ref phaseToHold, null);
            Release.Set();
        }

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            var target = Volatile.Read(ref phaseToHold);
            if (target is null || phase.Name != target) return;
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Quiet save-status test did not release held phase: " + target);
        }

        public void Dispose()
        {
            ClearHold();
            Entered.Dispose();
            Release.Dispose();
        }
    }

    private static void VerifyQuietSaveStatusContracts(Type windowType, string root)
    {
        var previousSettings = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        try
        {
            void UseIsolatedSettings(string name)
            {
                var dir = Path.Combine(root, "settings-" + name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "update-settings.json"),
                    """{"schemaVersion":1,"checkOnStartup":false}""");
                Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", dir);
            }
            UseIsolatedSettings("icon-matrix");
            VerifyWorkspaceSaveStatusIconMatrixAndFootprint(windowType, root);
            UseIsolatedSettings("sync-matrix");
            VerifyWorkspaceSyncStatusContracts(windowType, root);
            UseIsolatedSettings("notice-admission");
            VerifyProblemOnlyNoticeAdmission(windowType, root);
            UseIsolatedSettings("quiet-notes");
            VerifyQuietNoteEditorsAndFailureDeDuplication(windowType, root);
            UseIsolatedSettings("recovered-clean-draft");
            VerifyRecoveredCleanRetainedNoteDraft(windowType, root);
            UseIsolatedSettings("readonly-validated-workspace");
            VerifyReadOnlyValidatedWorkspaceNoticeAndTooltip(windowType, root);
            UseIsolatedSettings("reveal-vertical-shrink");
            VerifyStartupRevealSurvivesVerticalViewportShrink(windowType, root);
            Console.WriteLine("PASS: fixed-footprint Workspace save-status and Synchronization status icon states, 1-second grace period, tooltips, accessible names, divergence ownership, problem-only infobar admission, quiet zero-shift note editors and failure deduplication verified without a native window.");
        }
        finally { Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previousSettings); }
    }

    private static void VerifyWorkspaceSaveStatusIconMatrixAndFootprint(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "icon-matrix");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000001",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id) ||
                seed.CreatePersonNote("avery@example.com", "Daily note", "Saved body") is null)
                throw new InvalidOperationException("Could not seed icon-matrix workspace: " + seed.Status);
        }

        using var observer = new SaveStatusObserver();
        var nextFolder = (string?)workspace;
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: observer), (Func<Window, string?>)(_ => nextFolder),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var content = (FrameworkElement)window.Content;
        void Layout(double width, double height)
        {
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();
        }
        Rect BoundsOf(FrameworkElement element) =>
            element.TransformToAncestor(content).TransformBounds(new Rect(new Size(element.ActualWidth, element.ActualHeight)));
        (Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) ToolbarGeometry(double width, double height)
        {
            Layout(width, height);
            var openPeople = Control<Button>("OpenPeopleButton");
            return (openPeople.Visibility == Visibility.Visible ? BoundsOf(openPeople) : null,
                BoundsOf(Control<FrameworkElement>("SearchQuery")),
                BoundsOf(Control<FrameworkElement>("WorkspaceSaveStatus")),
                BoundsOf(Control<FrameworkElement>("WorkspaceSyncStatus")),
                BoundsOf(Control<FrameworkElement>("OpenSettingsButton")));
        }
        void AssertStatusControl(string controlName, string expectedState, string? expectedTooltip, string context,
            bool requireNonEmptyTooltip = false)
        {
            if (expectedTooltip is not null && requireNonEmptyTooltip)
                throw new ArgumentException("Specify either an exact expectedTooltip or requireNonEmptyTooltip, not both.", nameof(requireNonEmptyTooltip));
            var icon = Control<FrameworkElement>(controlName);
            var actualState = AutomationProperties.GetItemStatus(icon);
            var accessibleName = AutomationProperties.GetName(icon);
            var tooltip = icon.ToolTip as string;
            var helpText = AutomationProperties.GetHelpText(icon);
            if (actualState != expectedState)
                throw new InvalidOperationException($"{context} ({controlName}): expected icon state '{expectedState}', got '{actualState}' (name='{accessibleName}', tooltip='{tooltip}').");
            if (string.IsNullOrWhiteSpace(accessibleName))
                throw new InvalidOperationException($"{context} ({controlName}): screen-reader AutomationProperties.Name must be populated in state '{expectedState}'.");
            if (requireNonEmptyTooltip)
            {
                if (string.IsNullOrWhiteSpace(tooltip))
                    throw new InvalidOperationException($"{context} ({controlName}): state '{expectedState}' must expose a concise explanatory hover ToolTip, got '{icon.ToolTip}'.");
            }
            else if (expectedTooltip is not null)
            {
                if (!string.Equals(tooltip, expectedTooltip, StringComparison.Ordinal))
                    throw new InvalidOperationException($"{context} ({controlName}): expected hover ToolTip '{expectedTooltip}' for state '{expectedState}', got '{icon.ToolTip}'.");
            }
            else if (icon.ToolTip is not null)
            {
                throw new InvalidOperationException($"{context} ({controlName}): state '{expectedState}' must not show a visual hover ToolTip, got '{icon.ToolTip}'.");
            }
            if (expectedState == "Warning")
            {
                if (string.IsNullOrWhiteSpace(helpText))
                    throw new InvalidOperationException($"{context} ({controlName}): Warning state must expose concise explanatory AutomationProperties.HelpText, got '{helpText}'.");
                if (expectedTooltip is not null && !string.Equals(helpText, expectedTooltip, StringComparison.Ordinal))
                    throw new InvalidOperationException($"{context} ({controlName}): Warning HelpText expected '{expectedTooltip}', got '{helpText}'.");
            }
            else if (!string.IsNullOrEmpty(helpText))
            {
                throw new InvalidOperationException($"{context} ({controlName}): non-Warning state '{expectedState}' must keep AutomationProperties.HelpText empty, got '{helpText}'.");
            }
        }
        void AssertIconState(string expectedState, string? expectedTooltip, string context, bool requireNonEmptyTooltip = false) =>
            AssertStatusControl("WorkspaceSaveStatus", expectedState, expectedTooltip, context, requireNonEmptyTooltip);
        void AssertSyncState(string expectedState, string? expectedTooltip, string context) =>
            AssertStatusControl("WorkspaceSyncStatus", expectedState, expectedTooltip, context);
        void AssertWarningIconState(string context) =>
            AssertIconState("Warning", expectedTooltip: null, context, requireNonEmptyTooltip: true);
        void AssertSameGeometry((Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) baseline,
            (Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) current, string context)
        {
            static bool Close(Rect a, Rect b) =>
                Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5 &&
                Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5;
            if (baseline.OpenPeople.HasValue != current.OpenPeople.HasValue ||
                baseline.OpenPeople is { } bPeople && current.OpenPeople is { } cPeople && !Close(bPeople, cPeople) ||
                !Close(baseline.Search, current.Search) || !Close(baseline.SaveIcon, current.SaveIcon) ||
                !Close(baseline.SyncIcon, current.SyncIcon) || !Close(baseline.Settings, current.Settings))
                throw new InvalidOperationException($"{context}: toolbar shifted! baseline={baseline}, current={current}.");
            if (window.FindName("WorkspaceName") is not null)
                throw new InvalidOperationException($"{context}: WorkspaceName must be removed from the everyday toolbar.");
            var chromeLeft = BoundsOf(Control<FrameworkElement>("ExplorerChrome")).Left;
            if (current.OpenPeople is { } compactPeople)
            {
                if (Math.Abs(compactPeople.Left - chromeLeft) > 1 || current.Search.Left < compactPeople.Right - 1)
                    throw new InvalidOperationException($"{context}: compact SearchQuery must sit immediately to the right of OpenPeople: {current}, chromeLeft={chromeLeft}.");
            }
            else if (Math.Abs(current.Search.Left - chromeLeft) > 1)
                throw new InvalidOperationException($"{context}: wide SearchQuery must start flush left at toolbar edge: {current}, chromeLeft={chromeLeft}.");
            if (current.SaveIcon.Left < current.Search.Right - 1 ||
                current.SyncIcon.Left < current.SaveIcon.Right - 1 ||
                current.SyncIcon.Right > current.Settings.Left + 1)
                throw new InvalidOperationException($"{context}: SaveIcon and SyncIcon must sit in order between SearchQuery and OpenSettings: {current}.");
        }

        try
        {
            // 1. No Workspace open -> Blank reserved slots, null ToolTip, accessible Name.
            AssertIconState("Blank", expectedTooltip: null, "no-workspace");
            AssertSyncState("Blank", expectedTooltip: null, "no-workspace");
            Invoke("OpenSettingsButton");
            var wideNoWorkspace = ToolbarGeometry(1100, 900);
            var compactNoWorkspace = ToolbarGeometry(700, 500);
            if (wideNoWorkspace.SaveIcon.Width != 20 || wideNoWorkspace.SaveIcon.Height != 20 ||
                compactNoWorkspace.SaveIcon.Width != 20 || compactNoWorkspace.SaveIcon.Height != 20 ||
                wideNoWorkspace.SyncIcon.Width != 20 || wideNoWorkspace.SyncIcon.Height != 20 ||
                compactNoWorkspace.SyncIcon.Width != 20 || compactNoWorkspace.SyncIcon.Height != 20)
                throw new InvalidOperationException($"Status icon 20x20 footprints invalid: wide={wideNoWorkspace}, compact={compactNoWorkspace}.");
            Invoke("OpenSettingsButton");

            // 2. Open healthy Workspace (unconfigured) -> Save=Saved, Sync=NotConfigured.
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "healthy-open");
            AssertSyncState("NotConfigured",
                expectedTooltip: "No synchronization folder configured — changes stay on this computer only", "healthy-open-unconfigured");
            var wideSaved = ToolbarGeometry(1100, 900);
            var compactSaved = ToolbarGeometry(700, 500);
            AssertSameGeometry(wideNoWorkspace, wideSaved, "wide-open-to-saved");
            AssertSameGeometry(compactNoWorkspace, compactSaved, "compact-open-to-saved");

            // Select Avery.
            var avery = model.ReportingRoots.Single().Reports.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));

            // 3. Healthy explicit Edit profile: clean stays Saved; dirty blanks ONLY Local save while Sync stays NotConfigured.
            Invoke("EditProfileButton");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "profile-edit-clean");
            AssertSyncState("NotConfigured",
                expectedTooltip: "No synchronization folder configured — changes stay on this computer only", "profile-edit-clean");
            Control<TextBox>("Department").Text = "Unsubmitted department";
            AssertIconState("Blank", expectedTooltip: null, "profile-edit-dirty");
            AssertSyncState("NotConfigured",
                expectedTooltip: "No synchronization folder configured — changes stay on this computer only", "profile-edit-dirty-sync-independent");
            AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-profile-dirty");
            AssertSameGeometry(compactSaved, ToolbarGeometry(700, 500), "compact-profile-dirty");
            var casey = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, casey, TreeView.SelectedItemChangedEvent));
            AssertIconState("Blank", expectedTooltip: null, "profile-edit-dirty-other-person");
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));
            Invoke("CancelProfileButton");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "profile-edit-cancelled");

            // 4. Healthy explicit Preferred name: open clean stays Saved; dirty blanks ONLY Local save; Cancel returns Saved.
            Invoke("EditPreferredNameButton");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "preferred-name-clean");
            Control<TextBox>("PreferredName").Text = "Ave";
            AssertIconState("Blank", expectedTooltip: null, "preferred-name-dirty");
            AssertSyncState("NotConfigured",
                expectedTooltip: "No synchronization folder configured — changes stay on this computer only", "preferred-name-dirty-sync-independent");
            AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-preferred-dirty");
            Invoke("CancelPreferredNameButton");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "preferred-name-cancelled");

            // 5. Pending/committing Person-note autosave -> Saving spinner with activity ToolTip, invariant toolbar geometry.
            var personNotes = Control<UserControl>("PersonNotes");
            ((TabControl)personNotes.FindName("Views")).SelectedItem = personNotes.FindName("EditTab");
            observer.Hold("local-sqlite-commit");
            try
            {
                ((TextBox)personNotes.FindName("MarkdownEditor")).Text = "Saved body + autosave typing";
                AssertIconState("Saving", expectedTooltip: "Saving locally...", "note-autosave-pending-debounce");
                AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-note-saving");
                AssertSameGeometry(compactSaved, ToolbarGeometry(700, 500), "compact-note-saving");
                PumpUntil(() => observer.Entered.IsSet);
                AssertIconState("Saving", expectedTooltip: "Saving locally...", "note-autosave-committing");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "note-autosave-committed");
            AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-after-note-save");

            // 6. Non-diverged sync failure keeps local save icon healthy (Saved) while Sync icon shows Warning.
            var syncFolder = Path.Combine(root, "sf");
            Directory.CreateDirectory(syncFolder);
            if (!model.ConfigureSynchronizationFolder(syncFolder))
                throw new InvalidOperationException("Failed to configure sync folder: " + model.Status);
            Directory.Delete(syncFolder, recursive: true);
            File.WriteAllText(syncFolder, "file blocking sync directory");
            try
            {
                if (model.SyncNow())
                    throw new InvalidOperationException("Sync should fail when sync folder is replaced by a file.");
                PumpUntil(() => model.Synchronization.Error is not null &&
                    AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "Warning");
                AssertIconState("Saved", expectedTooltip: "All local changes saved", "non-diverged-sync-failure");
                AssertSyncState("Warning",
                    expectedTooltip: "Synchronization failed — local edits still save. Open Settings for details.",
                    "non-diverged-sync-failure");
            }
            finally
            {
                File.Delete(syncFolder);
                Directory.CreateDirectory(syncFolder);
                model.SyncNow();
                PumpUntil(() => model.Synchronization.Error is null && !model.Synchronization.HasUnpublishedChanges &&
                    AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "Published");
            }
            AssertSyncState("Published",
                expectedTooltip: "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "sync-recovered-published");

            // 7. Actual note save failure (blank title) -> Local save Warning icon, invariant toolbar geometry.
            ((TextBox)personNotes.FindName("NoteTitle")).Text = "";
            PumpUntil(() => model.HasFailedLocalNoteDrafts);
            AssertWarningIconState("note-save-failed-blank-title");
            AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-warning");
            AssertSameGeometry(compactSaved, ToolbarGeometry(700, 500), "compact-warning");
            ((Button)personNotes.FindName("DiscardButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.CanSafelyClose);
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "note-discarded-healthy");

            // 8. Diverged synchronization (edits paused) -> Sync shows Warning while Local save stays Saved (no twin warning icons).
            var secondWorkspace = Path.Combine(root, "dp");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                if (!peer.OpenWorkspace(secondWorkspace) ||
                    !peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true) ||
                    !peer.SyncNow())
                    throw new InvalidOperationException("Peer join failed: " + peer.Status);
                if (!model.EditFavorite("avery@example.com", true))
                    throw new InvalidOperationException(model.Status);
                if (!peer.EditFavorite("casey@example.com", true) || !peer.SyncNow())
                    throw new InvalidOperationException("Peer sync failed: " + peer.Status);
            }
            model.SyncNow();
            PumpUntil(() => model.Synchronization.Diverged &&
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "Warning");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "sync-diverged-local-save-healthy");
            AssertSyncState("Warning",
                expectedTooltip: "Workspace versions diverged — edits paused. Review versions in Settings.",
                "sync-diverged");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                Control<Button>("NoticeReviewVersionsButton").Visibility != Visibility.Visible ||
                Control<Button>("DismissNoticeButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Diverged Workspace must still display non-dismissible amber infobar with Review versions.");
            AssertSameGeometry(wideSaved, ToolbarGeometry(1100, 900), "wide-sync-diverged");
            AssertSameGeometry(compactSaved, ToolbarGeometry(700, 500), "compact-sync-diverged");
            var review = model.GetWorkspaceVersionReview()!;
            if (!model.ChooseWorkspaceVersion(review.Id, review.Versions.First(v => v.IsLocal).Revision))
                throw new InvalidOperationException("Failed to resolve divergence: " + model.Status);
            PumpUntil(() => !model.Synchronization.Diverged &&
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "WaitingToPublish");
            AssertIconState("Saved", expectedTooltip: "All local changes saved", "sync-divergence-resolved");
            AssertSyncState("WaitingToPublish",
                expectedTooltip: "Saved locally — waiting to publish to synchronization folder",
                "sync-divergence-resolved-waiting-to-publish");
            model.SyncNow();
            PumpUntil(() => !model.Synchronization.HasUnpublishedChanges &&
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "Published");
            AssertSyncState("Published",
                expectedTooltip: "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "sync-divergence-resolved-published");

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Quiet save-status verification created a native window.");
        }
        finally
        {
            observer.ClearHold();
            ClosePublishedCompiledWindow(window);
        }
    }

    private sealed class SyncPublisherHold : IWorkspaceFilePublisher
    {
        public bool Hold;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new(true);
        public void Publish(string staged, string destination, string? backup,
            WorkspaceFilePublicationMode mode = WorkspaceFilePublicationMode.Automatic)
        {
            if (destination.EndsWith(".oesnapshot", StringComparison.Ordinal) && Volatile.Read(ref Hold))
            {
                Entered.Set();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Sync status test did not release held snapshot publication.");
            }
            new WorkspaceFilePublisher().Publish(staged, destination, backup, mode);
        }
    }

    private static void VerifyWorkspaceSyncStatusContracts(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "sm");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000021",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Could not seed sync-matrix workspace: " + seed.Status);
        }

        using var observer = new SaveStatusObserver();
        var publisher = new SyncPublisherHold();
        var clock = new SnapshotClock();
        var nextFolder = (string?)workspace;
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: observer, filePublisher: publisher),
                (Func<Window, string?>)(_ => nextFolder), (Action<string>)(_ => { }), clock], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var content = (FrameworkElement)window.Content;
        void Layout(double width, double height)
        {
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();
        }
        Rect BoundsOf(FrameworkElement element) =>
            element.TransformToAncestor(content).TransformBounds(new Rect(new Size(element.ActualWidth, element.ActualHeight)));
        (Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) ToolbarGeometry(double width, double height)
        {
            Layout(width, height);
            var openPeople = Control<Button>("OpenPeopleButton");
            return (openPeople.Visibility == Visibility.Visible ? BoundsOf(openPeople) : null,
                BoundsOf(Control<FrameworkElement>("SearchQuery")),
                BoundsOf(Control<FrameworkElement>("WorkspaceSaveStatus")),
                BoundsOf(Control<FrameworkElement>("WorkspaceSyncStatus")),
                BoundsOf(Control<FrameworkElement>("OpenSettingsButton")));
        }
        void AssertSameGeometry((Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) baseline,
            (Rect? OpenPeople, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings) current, string context)
        {
            static bool Close(Rect a, Rect b) =>
                Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5 &&
                Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5;
            if (baseline.OpenPeople.HasValue != current.OpenPeople.HasValue ||
                baseline.OpenPeople is { } bPeople && current.OpenPeople is { } cPeople && !Close(bPeople, cPeople) ||
                !Close(baseline.Search, current.Search) || !Close(baseline.SaveIcon, current.SaveIcon) ||
                !Close(baseline.SyncIcon, current.SyncIcon) || !Close(baseline.Settings, current.Settings))
                throw new InvalidOperationException($"{context}: toolbar shifted! baseline={baseline}, current={current}.");
        }
        void AssertSync(string expectedState, string? expectedTooltip, string context)
        {
            var icon = Control<FrameworkElement>("WorkspaceSyncStatus");
            var actualState = AutomationProperties.GetItemStatus(icon);
            var accessibleName = AutomationProperties.GetName(icon);
            var tooltip = icon.ToolTip as string;
            var helpText = AutomationProperties.GetHelpText(icon);
            if (actualState != expectedState)
                throw new InvalidOperationException($"{context}: expected Sync state '{expectedState}', got '{actualState}' (name='{accessibleName}', tooltip='{tooltip}').");
            if (string.IsNullOrWhiteSpace(accessibleName))
                throw new InvalidOperationException($"{context}: Sync accessible Name must be populated in state '{expectedState}'.");
            if (expectedTooltip is null)
            {
                if (icon.ToolTip is not null)
                    throw new InvalidOperationException($"{context}: Sync state '{expectedState}' must not have a ToolTip, got '{icon.ToolTip}'.");
            }
            else if (!string.Equals(tooltip, expectedTooltip, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{context}: expected Sync ToolTip '{expectedTooltip}', got '{icon.ToolTip}'.");
            }
            if (expectedState == "Warning")
            {
                if (!string.Equals(helpText, expectedTooltip, StringComparison.Ordinal))
                    throw new InvalidOperationException($"{context}: Sync Warning HelpText expected '{expectedTooltip}', got '{helpText}'.");
            }
            else if (!string.IsNullOrEmpty(helpText))
            {
                throw new InvalidOperationException($"{context}: non-Warning Sync state '{expectedState}' must keep HelpText empty, got '{helpText}'.");
            }
            var expectedCanvas = expectedState switch
            {
                "Published" => "PublishedIcon",
                "WaitingToPublish" => "WaitingIcon",
                "Syncing" => "SyncingIcon",
                "NotConfigured" => "NotConfiguredIcon",
                "Warning" => "WarningIcon",
                _ => null
            };
            foreach (var canvasName in new[] { "PublishedIcon", "WaitingIcon", "SyncingIcon", "NotConfiguredIcon", "WarningIcon" })
            {
                var canvas = (FrameworkElement?)icon.FindName(canvasName)
                    ?? throw new InvalidOperationException($"{context}: missing Sync glyph canvas '{canvasName}'.");
                var shouldShow = canvasName == expectedCanvas;
                if ((canvas.Visibility == Visibility.Visible) != shouldShow)
                    throw new InvalidOperationException($"{context}: expected '{canvasName}' visible={shouldShow} in state '{expectedState}', got {canvas.Visibility}.");
            }
        }
        void RequireNoticeCollapsed(string context)
        {
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{context}: OperationalNotice must stay Collapsed, got '{Control<TextBlock>("NoticeSummary").Text}'.");
        }

        try
        {
            // 1. Open unconfigured Workspace -> NotConfigured, infobar collapsed, zero shift.
            Invoke("OpenSettingsButton");
            var wideBase = ToolbarGeometry(1100, 900);
            var compactBase = ToolbarGeometry(700, 500);
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertSync("NotConfigured", "No synchronization folder configured — changes stay on this computer only", "unconfigured-open");
            RequireNoticeCollapsed("unconfigured-open");
            if (Control<TextBlock>("SynchronizationStatus").Text !=
                "No synchronization folder configured. Changes stay on this computer only.")
                throw new InvalidOperationException("Unconfigured Settings SynchronizationStatus mismatch: " +
                    Control<TextBlock>("SynchronizationStatus").Text);
            AssertSameGeometry(wideBase, ToolbarGeometry(1100, 900), "wide-not-configured");
            AssertSameGeometry(compactBase, ToolbarGeometry(700, 500), "compact-not-configured");

            // 2. Failed Configure folder leaving Folder null -> stays NotConfigured (NOT Warning), dismissible amber infobar shown.
            var nestedInvalidSync = Path.Combine(workspace, "nested-sync");
            nextFolder = nestedInvalidSync;
            Invoke("OpenSettingsButton");
            Invoke("ConfigureSynchronizationFolderButton");
            PumpUntil(() => model.Synchronization.Error is not null && Control<Button>("ConfigureSynchronizationFolderButton").IsEnabled);
            if (model.Synchronization.Folder is not null)
                throw new InvalidOperationException("Failed nested Configure should leave Folder null.");
            if (Control<TextBlock>("SynchronizationStatus").Text !=
                "No synchronization folder configured. Changes stay on this computer only.\n" + model.Synchronization.Error)
                throw new InvalidOperationException("Failed Configure Settings SynchronizationStatus mismatch: " +
                    Control<TextBlock>("SynchronizationStatus").Text);
            AssertSync("NotConfigured", "No synchronization folder configured — changes stay on this computer only", "failed-configure-folder-null");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                Control<Button>("DismissNoticeButton").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Failed Configure with Folder null must still open the dismissible amber infobar.");
            Invoke("DismissNoticeButton");
            RequireNoticeCollapsed("dismissed-failed-configure");

            // Failed Join on a non-empty Workspace leaving Folder null -> stays NotConfigured, dismissible amber infobar shown.
            var badJoinTarget = Path.Combine(root, "bj");
            Directory.CreateDirectory(badJoinTarget);
            if (model.ConfigureSynchronizationFolder(badJoinTarget, joinExistingWorkspace: true))
                throw new InvalidOperationException("Join on a non-empty Workspace must fail.");
            Invoke("OpenSettingsButton"); // refresh Explorer + close Settings so operational notice evaluates cleanly
            if (model.Synchronization.Folder is not null)
                throw new InvalidOperationException("Failed Join should leave Folder null.");
            AssertSync("NotConfigured", "No synchronization folder configured — changes stay on this computer only", "failed-join-folder-null");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                Control<Button>("DismissNoticeButton").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Failed Join with Folder null must open the dismissible amber infobar.");
            Invoke("DismissNoticeButton");
            RequireNoticeCollapsed("dismissed-failed-join");

            // 3. Active Configure folder -> immediately Syncing ("Configuring synchronization folder..."), visible even after returning to Explorer.
            var syncFolder = Path.Combine(root, "sf2");
            Directory.CreateDirectory(syncFolder);
            nextFolder = syncFolder;
            Invoke("OpenSettingsButton");
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                Invoke("ConfigureSynchronizationFolderButton");
                PumpUntil(() => observer.Entered.IsSet);
                AssertSync("Syncing", "Configuring synchronization folder...", "active-configure-folder");
                RequireNoticeCollapsed("active-configure-folder");
                Invoke("OpenSettingsButton");
                AssertSameGeometry(wideBase, ToolbarGeometry(1100, 900), "wide-syncing-configure");
                AssertSameGeometry(compactBase, ToolbarGeometry(700, 500), "compact-syncing-configure");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.Synchronization.Folder == syncFolder && Control<Button>("SyncNowButton").IsEnabled);
            AssertSync("WaitingToPublish", "Saved locally — waiting to publish to synchronization folder", "configured-waiting-to-publish");
            RequireNoticeCollapsed("configured-waiting-to-publish");

            // 4. Explicit draft independence on configured folder (WaitingToPublish): dirty Edit profile & Preferred name blank ONLY Local save.
            var avery = model.ReportingRoots.Single().Reports.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));
            Invoke("EditProfileButton");
            Control<TextBox>("Department").Text = "Draft department";
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Blank")
                throw new InvalidOperationException("Dirty Edit profile must blank Local save.");
            AssertSync("WaitingToPublish", "Saved locally — waiting to publish to synchronization folder", "dirty-profile-sync-waiting");
            Invoke("CancelProfileButton");

            // 5. Automatic periodic Publishing spins IMMEDIATELY (0ms elapsed on clock) with Publishing tooltip; infobar stays collapsed.
            publisher.Entered.Reset();
            publisher.Release.Reset();
            Volatile.Write(ref publisher.Hold, true);
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => publisher.Entered.IsSet && model.Synchronization.Phase == WorkspaceSynchronizationPhase.Publishing);
                AssertSync("Syncing", "Publishing to synchronization folder...", "automatic-publishing-immediate");
                RequireNoticeCollapsed("automatic-publishing-immediate");
                AssertSameGeometry(wideBase, ToolbarGeometry(1100, 900), "wide-syncing-publishing");
            }
            finally
            {
                Volatile.Write(ref publisher.Hold, false);
                publisher.Release.Set();
            }
            PumpUntil(() => !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges &&
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSyncStatus")) == "Published");
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "after-automatic-publish");
            RequireNoticeCollapsed("after-automatic-publish");

            // Explicit draft independence while Published: dirty Preferred name blanks ONLY Local save.
            Invoke("EditPreferredNameButton");
            Control<TextBox>("PreferredName").Text = "Ave Draft";
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Blank")
                throw new InvalidOperationException("Dirty Preferred name must blank Local save.");
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "dirty-preferred-name-sync-published");
            Invoke("CancelPreferredNameButton");

            // 6. Fast idle automatic Checking (< 1s) NEVER flashes Syncing.
            var syncControl = Control<FrameworkElement>("WorkspaceSyncStatus");
            var itemStatusDescriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                AutomationProperties.ItemStatusProperty, typeof(FrameworkElement));
            var flashedSyncing = false;
            EventHandler watchSyncFlash = (_, _) =>
            {
                if (AutomationProperties.GetItemStatus(syncControl) == "Syncing")
                    flashedSyncing = true;
            };
            itemStatusDescriptor.AddValueChanged(syncControl, watchSyncFlash);
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => model.IsSynchronizing);
                PumpUntil(() => !model.IsSynchronizing);
                // Settle dispatcher callbacks.
                var settled = false;
                _ = window.Dispatcher.BeginInvoke(() => settled = true, DispatcherPriority.ContextIdle);
                PumpUntil(() => settled);
            }
            finally { itemStatusDescriptor.RemoveValueChanged(syncControl, watchSyncFlash); }
            if (flashedSyncing)
                throw new InvalidOperationException("Fast automatic idle Checking (< 1s) must not flash Syncing.");
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "after-fast-idle-check");

            // 7. Automatic idle Checking grace threshold (1s): stays Published before 1s, spins at 1s, returns Published on release.
            observer.Hold("snapshot.local-read");
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => observer.Entered.IsSet && model.IsSynchronizing &&
                    model.Synchronization.Phase == WorkspaceSynchronizationPhase.Checking);
                var settledChecking = false;
                _ = window.Dispatcher.BeginInvoke(() => settledChecking = true, DispatcherPriority.ContextIdle);
                PumpUntil(() => settledChecking);
                AssertSync("Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                    "auto-checking-0ms");
                clock.Advance(TimeSpan.FromMilliseconds(900));
                var settled900 = false;
                _ = window.Dispatcher.BeginInvoke(() => settled900 = true, DispatcherPriority.ContextIdle);
                PumpUntil(() => settled900);
                AssertSync("Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                    "auto-checking-900ms");
                clock.Advance(TimeSpan.FromMilliseconds(100));
                PumpUntil(() => AutomationProperties.GetItemStatus(syncControl) == "Syncing");
                AssertSync("Syncing", "Checking synchronization folder...", "auto-checking-1000ms");
                RequireNoticeCollapsed("auto-checking-1000ms");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => !model.IsSynchronizing && AutomationProperties.GetItemStatus(syncControl) == "Published");
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "auto-checking-released");

            // 8. Cancelled grace timer on fast completion (< 1s): advancing clock past 1s after completion must NOT flash Syncing.
            observer.Hold("snapshot.local-read");
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => observer.Entered.IsSet && model.IsSynchronizing &&
                    model.Synchronization.Phase == WorkspaceSynchronizationPhase.Checking);
                clock.Advance(TimeSpan.FromMilliseconds(500));
                AssertSync("Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                    "auto-checking-500ms-before-release");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => !model.IsSynchronizing);
            clock.Advance(TimeSpan.FromSeconds(2));
            var settledAfterCancel = false;
            _ = window.Dispatcher.BeginInvoke(() => settledAfterCancel = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => settledAfterCancel);
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "auto-checking-cancelled-timer-no-late-flash");

            // 9. Manual Sync now spins IMMEDIATELY (0ms elapsed) on already-published Workspace.
            observer.Hold("snapshot.local-read");
            try
            {
                Invoke("OpenSettingsButton");
                Invoke("SyncNowButton");
                PumpUntil(() => observer.Entered.IsSet && model.IsSynchronizing);
                AssertSync("Syncing", "Checking synchronization folder...", "manual-sync-now-immediate");
                RequireNoticeCollapsed("manual-sync-now-immediate");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => !model.IsSynchronizing && Control<Button>("SyncNowButton").IsEnabled);
            AssertSync("Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                "manual-sync-now-finished");
            Invoke("OpenSettingsButton");

            // 10. Manual SynchronizeAsync joining an in-flight automatic Checking promotes immediately (before 1s).
            observer.Hold("snapshot.local-read");
            Task<bool>? promotedSync = null;
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => observer.Entered.IsSet && model.IsSynchronizing &&
                    model.Synchronization.Phase == WorkspaceSynchronizationPhase.Checking);
                clock.Advance(TimeSpan.FromMilliseconds(300));
                AssertSync("Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)",
                    "before-manual-promotion");
                promotedSync = model.SynchronizeAsync();
                PumpUntil(() => AutomationProperties.GetItemStatus(syncControl) == "Syncing");
                AssertSync("Syncing", "Checking synchronization folder...", "after-manual-promotion-immediate");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => promotedSync!.IsCompleted && !model.IsSynchronizing &&
                AutomationProperties.GetItemStatus(syncControl) == "Published");

            // 11. Adopting incoming snapshot spins IMMEDIATELY (0ms elapsed) with Adopting tooltip.
            var peerDir = Path.Combine(root, "pr");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                if (!peer.OpenWorkspace(peerDir) ||
                    !peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true) ||
                    !peer.SyncNow() ||
                    !peer.EditPreferredName("avery@example.com", "Adopted Avery") ||
                    !peer.SyncNow())
                    throw new InvalidOperationException("Peer incoming publish failed: " + peer.Status);
            }
            observer.Hold("snapshot.adopt-commit");
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => observer.Entered.IsSet && model.Synchronization.Phase == WorkspaceSynchronizationPhase.Adopting);
                AssertSync("Syncing", "Adopting incoming Workspace version...", "adopting-immediate");
                RequireNoticeCollapsed("adopting-immediate");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => !model.IsSynchronizing &&
                model.GetRelationships("avery@example.com")!.Person.PreferredName == "Adopted Avery" &&
                AutomationProperties.GetItemStatus(syncControl) == "Published");

            // 12. Local committed edit transitions Published -> WaitingToPublish without opening infobar.
            Invoke("FavoriteButton");
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                model.Synchronization.HasUnpublishedChanges);
            AssertSync("WaitingToPublish", "Saved locally — waiting to publish to synchronization folder", "local-edit-waiting-to-publish");
            RequireNoticeCollapsed("local-edit-waiting-to-publish");

            // 13. Active Join and pending Join on a fresh empty SQLite Workspace: spins immediately during Join, settles to WaitingToPublish.
            var emptyWorkspace = Path.Combine(root, "em");
            Directory.CreateDirectory(emptyWorkspace);
            nextFolder = emptyWorkspace;
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready" && model.People.Count == 0);
            AssertSync("NotConfigured", "No synchronization folder configured — changes stay on this computer only", "empty-sqlite-not-configured");
            nextFolder = syncFolder;
            Invoke("OpenSettingsButton");
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                Invoke("JoinSynchronizationFolderButton");
                PumpUntil(() => observer.Entered.IsSet);
                AssertSync("Syncing", "Configuring synchronization folder...", "active-join-folder");
                RequireNoticeCollapsed("active-join-folder");
                // Hiding the indicator leaves the spinner transform stopped/unanimated.
                syncControl.Visibility = Visibility.Collapsed;
                var spinnerRotation = (RotateTransform?)syncControl.FindName("SpinnerRotation")
                    ?? throw new InvalidOperationException("Missing SpinnerRotation transform on WorkspaceSyncStatus.");
                if (spinnerRotation.HasAnimatedProperties || Math.Abs(spinnerRotation.Angle) > 0.001)
                    throw new InvalidOperationException("Hiding WorkspaceSyncStatus must stop and reset spinner animation.");
                syncControl.Visibility = Visibility.Visible;
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.Synchronization.Folder == syncFolder && Control<Button>("SyncNowButton").IsEnabled);
            AssertSync("WaitingToPublish", "Saved locally — waiting to publish to synchronization folder", "pending-join-waiting-to-publish");
            RequireNoticeCollapsed("pending-join-waiting-to-publish");

            // 14. Unavailable/incompatible open Workspace blanks Sync indicator (while Local save shows Warning).
            var invalid = Path.Combine(root, "bad");
            Directory.CreateDirectory(invalid);
            File.WriteAllText(Path.Combine(invalid, "workspace.json"), "{invalid");
            nextFolder = invalid;
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertSync("Blank", expectedTooltip: null, "unavailable-workspace-sync-blank");
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Warning")
                throw new InvalidOperationException("Unavailable Workspace must still show Warning on Local save.");

            // Unsupported future-version Workspace blanks Sync indicator (while Local save shows Warning).
            var future = Path.Combine(root, "fut");
            Directory.CreateDirectory(future);
            File.WriteAllText(Path.Combine(future, "workspace.json"), """{"formatVersion":99,"schemaVersion":99}""");
            nextFolder = future;
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            AssertSync("Blank", expectedTooltip: null, "unsupported-workspace-sync-blank");
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Warning")
                throw new InvalidOperationException("Unsupported Workspace must still show Warning on Local save.");

            // Reopen valid workspace so teardown closes cleanly.
            nextFolder = workspace;
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Sync status verification created a native window.");
        }
        finally
        {
            observer.ClearHold();
            Volatile.Write(ref publisher.Hold, false);
            publisher.Release.Set();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyProblemOnlyNoticeAdmission(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "notice-admission");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000002",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
                """).Id) ||
                seed.CreatePersonNote("avery@example.com", "Note", "Initial body") is null)
                throw new InvalidOperationException("Could not seed notice-admission workspace: " + seed.Status);
        }

        using var observer = new SaveStatusObserver();
        var previewProxy = DispatchProxy.Create<IApplicationWorkflow, ImportPreviewSyncBoundary>();
        var previewBoundary = (ImportPreviewSyncBoundary)(object)previewProxy;
        previewBoundary.Inner = ApplicationWorkflow.CreateFileBacked(fileObserver: observer);
        var nextFolder = (string?)workspace;
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [previewProxy, (Func<Window, string?>)(_ => nextFolder),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        void RequireNoticeCollapsed(string stage)
        {
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{stage}: OperationalNotice must stay Collapsed, got summary='{Control<TextBlock>("NoticeSummary").Text}'.");
        }
        void RequireProfileRetryCollapsed(string stage)
        {
            if (Control<Button>("RetryProfileButton").Visibility != Visibility.Collapsed ||
                Control<Button>("DiscardProfileButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{stage}: RetryProfileButton and DiscardProfileButton must stay Collapsed during healthy editing.");
        }
        void RequireSavingIcon(string stage, string expectedTooltip, string? expectedAccessibleName = null)
        {
            var saveIcon = Control<FrameworkElement>("WorkspaceSaveStatus");
            var actualName = AutomationProperties.GetName(saveIcon);
            if (AutomationProperties.GetItemStatus(saveIcon) != "Saving" ||
                !string.Equals(saveIcon.ToolTip as string, expectedTooltip, StringComparison.Ordinal) ||
                (expectedAccessibleName is not null && !string.Equals(actualName, expectedAccessibleName, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"{stage}: expected Saving spinner with tooltip '{expectedTooltip}' and name '{expectedAccessibleName ?? "(any)"}', got state='{AutomationProperties.GetItemStatus(saveIcon)}', tooltip='{saveIcon.ToolTip}', name='{actualName}'.");
        }
        void RequireSavedIcon(string stage)
        {
            var saveIcon = Control<FrameworkElement>("WorkspaceSaveStatus");
            if (AutomationProperties.GetItemStatus(saveIcon) != "Saved" ||
                !string.Equals(saveIcon.ToolTip as string, "All local changes saved", StringComparison.Ordinal) ||
                !string.Equals(AutomationProperties.GetName(saveIcon), "Workspace save status: All local changes saved", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"{stage}: expected Saved icon, got state='{AutomationProperties.GetItemStatus(saveIcon)}', tooltip='{saveIcon.ToolTip}', name='{AutomationProperties.GetName(saveIcon)}'.");
        }
        void RequireInlineImportPreviewStatus(string stage, bool expectedVisible)
        {
            var status = Control<TextBlock>("ImportPreviewStatus");
            if (expectedVisible)
            {
                if (status.Visibility != Visibility.Visible ||
                    !string.Equals(status.Text, "Validating Import preview...", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"{stage}: expected visible ImportPreviewStatus 'Validating Import preview...', got visibility={status.Visibility}, text='{status.Text}'.");
            }
            else if (status.Visibility != Visibility.Collapsed || !string.IsNullOrEmpty(status.Text))
            {
                throw new InvalidOperationException(
                    $"{stage}: expected collapsed empty ImportPreviewStatus, got visibility={status.Visibility}, text='{status.Text}'.");
            }
        }

        try
        {
            // Open healthy workspace.
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("healthy-open");
            RequireProfileRetryCollapsed("healthy-open");

            var avery = model.ReportingRoots.Single().Reports.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, avery, TreeView.SelectedItemChangedEvent));

            // 1. Healthy Edit profile (clean, dirty, held mid-save, and completed) must never open OperationalNotice or Retry/Discard profile buttons.
            Invoke("EditProfileButton");
            RequireNoticeCollapsed("profile-edit-clean");
            RequireProfileRetryCollapsed("profile-edit-clean");
            Control<TextBox>("Department").Text = "Research";
            RequireNoticeCollapsed("profile-edit-dirty");
            RequireProfileRetryCollapsed("profile-edit-dirty");
            if (!Control<TextBlock>("WorkflowActivity").Text.StartsWith("Pending", StringComparison.Ordinal))
                throw new InvalidOperationException("Machine-readable WorkflowActivity lost Pending signal for dirty profile edit.");
            observer.Hold("local-sqlite-commit");
            try
            {
                Invoke("SaveProfileButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireNoticeCollapsed("profile-save-in-flight");
                RequireProfileRetryCollapsed("profile-save-in-flight");
                RequireSavingIcon("profile-save-in-flight", "Saving locally...");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.ProfileEdit is null && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("profile-save-completed");
            RequireProfileRetryCollapsed("profile-save-completed");

            // 2. Healthy Preferred name typing and held Save must never open OperationalNotice.
            Invoke("EditPreferredNameButton");
            Control<TextBox>("PreferredName").Text = "Ave";
            RequireNoticeCollapsed("preferred-name-dirty");
            RequireProfileRetryCollapsed("preferred-name-dirty");
            observer.Hold("local-sqlite-commit");
            try
            {
                Invoke("SavePreferredNameButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireNoticeCollapsed("preferred-name-save-in-flight");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => Control<FrameworkElement>("PreferredNameEditorPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("preferred-name-saved");

            // 3. Healthy Favorite toggle must never open OperationalNotice.
            observer.Hold("local-sqlite-commit");
            try
            {
                Invoke("FavoriteButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireNoticeCollapsed("favorite-save-in-flight");
                RequireSavingIcon("favorite-save-in-flight", "Saving locally...");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" && model.CanSafelyClose);
            RequireNoticeCollapsed("favorite-saved");

            // 4. Healthy Workspace validation (RefreshWorkspace) must never open OperationalNotice.
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                Invoke("RetryWorkspaceButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireNoticeCollapsed("workspace-validation-in-flight");
                RequireSavingIcon("workspace-validation-in-flight", "Validating local Workspace...");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("workspace-validated");

            // 5. Import path editing, valid Preview, valid Apply (in-flight & done), and unreadable Import file inline diagnostics.
            Invoke("OpenSettingsButton");
            Invoke("OpenImportButton");
            var validImport = Path.Combine(root, "valid-import.json");
            File.WriteAllText(validImport, """
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000003",
                 "observedAt":"2026-11-02T17:00:00Z","people":[
                 {"email":"avery@example.com","officeBuilding":"Oak"}]}
                """);
            Control<TextBox>("ImportPath").Text = validImport;
            RequireNoticeCollapsed("import-path-changed");
            RequireInlineImportPreviewStatus("import-path-changed", expectedVisible: false);
            using (var previewEntered = new ManualResetEventSlim())
            using (var previewRelease = new ManualResetEventSlim())
            {
                previewBoundary.BeforePreviewImportFile = () =>
                {
                    previewEntered.Set();
                    if (!previewRelease.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("Held valid Import preview gate was not released.");
                };
                try
                {
                    Invoke("PreviewButton");
                    PumpUntil(() => previewEntered.IsSet);
                    RequireNoticeCollapsed("import-preview-in-flight");
                    RequireSavingIcon("import-preview-in-flight", "Validating Import preview...",
                        "Workspace save status: Validating Import preview");
                    RequireInlineImportPreviewStatus("import-preview-in-flight", expectedVisible: true);
                }
                finally
                {
                    previewBoundary.BeforePreviewImportFile = null;
                    previewRelease.Set();
                }
            }
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("import-previewed");
            RequireSavedIcon("import-previewed");
            RequireInlineImportPreviewStatus("import-previewed", expectedVisible: false);
            observer.Hold("local-sqlite-commit");
            try
            {
                Invoke("ApplyButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireNoticeCollapsed("import-apply-in-flight");
                RequireSavingIcon("import-apply-in-flight", "Applying reviewed Import...",
                    "Workspace save status: Applying reviewed Import");
                RequireInlineImportPreviewStatus("import-apply-in-flight", expectedVisible: false);
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                model.GetRelationships("avery@example.com")!.Person.OfficeBuilding == "Oak");
            RequireNoticeCollapsed("import-applied");
            RequireSavedIcon("import-applied");

            // Unreadable Import file -> held spinner + inline validating status, then inline ImportDiagnostics Visible & accessible, OperationalNotice NEVER flashes Visible across preview, path edit, or return to People!
            var noticeControl = Control<FrameworkElement>("OperationalNotice");
            var visibilityDescriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                UIElement.VisibilityProperty, typeof(UIElement));
            var flashedDuringInlineImport = false;
            string? flashedSummary = null;
            EventHandler observeNoticeFlash = (_, _) =>
            {
                if (noticeControl.Visibility == Visibility.Visible)
                {
                    flashedDuringInlineImport = true;
                    flashedSummary = Control<TextBlock>("NoticeSummary").Text;
                }
            };
            visibilityDescriptor.AddValueChanged(noticeControl, observeNoticeFlash);
            try
            {
                Control<TextBox>("ImportPath").Text = Path.Combine(root, "does-not-exist-import.json");
                RequireNoticeCollapsed("import-missing-path-changed");
                using (var previewEntered = new ManualResetEventSlim())
                using (var previewRelease = new ManualResetEventSlim())
                {
                    previewBoundary.BeforePreviewImportFile = () =>
                    {
                        previewEntered.Set();
                        if (!previewRelease.Wait(TimeSpan.FromSeconds(15)))
                            throw new TimeoutException("Held unreadable Import preview gate was not released.");
                    };
                    try
                    {
                        Invoke("PreviewButton");
                        PumpUntil(() => previewEntered.IsSet);
                        RequireNoticeCollapsed("import-unreadable-preview-in-flight");
                        RequireSavingIcon("import-unreadable-preview-in-flight", "Validating Import preview...",
                            "Workspace save status: Validating Import preview");
                        RequireInlineImportPreviewStatus("import-unreadable-preview-in-flight", expectedVisible: true);
                    }
                    finally
                    {
                        previewBoundary.BeforePreviewImportFile = null;
                        previewRelease.Set();
                    }
                }
                PumpUntil(() => Control<TextBox>("ImportDiagnostics").Visibility == Visibility.Visible &&
                    Control<TextBlock>("WorkflowActivity").Text == "Ready");
                RequireSavedIcon("import-unreadable-file");
                RequireInlineImportPreviewStatus("import-unreadable-file", expectedVisible: false);
                var importDiagnostics = Control<TextBox>("ImportDiagnostics");
                if (!importDiagnostics.Text.Contains("Import file could not be read", StringComparison.Ordinal) ||
                    !AutomationProperties.GetName(importDiagnostics).Contains("Import file could not be read", StringComparison.Ordinal) ||
                    Control<Button>("ApplyButton").IsEnabled)
                    throw new InvalidOperationException($"Unreadable Import file must populate accessible inline ImportDiagnostics: text='{importDiagnostics.Text}'.");
                RequireNoticeCollapsed("import-unreadable-file");

                // Changing ImportPath or returning to People must NOT let the handled inline read error resurface globally!
                Control<TextBox>("ImportPath").Text = Path.Combine(root, "another-path-after-unreadable.json");
                RequireNoticeCollapsed("import-unreadable-path-changed");

                // Return to People.
                var backButton = LogicalDescendants(Control<FrameworkElement>("ImportPanel")).OfType<Button>()
                    .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
                backButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                RequireNoticeCollapsed("import-unreadable-returned-to-people");
            }
            finally { visibilityDescriptor.RemoveValueChanged(noticeControl, observeNoticeFlash); }
            if (flashedDuringInlineImport)
                throw new InvalidOperationException($"Unreadable Import preview transiently flashed OperationalNotice Visible: '{flashedSummary}'.");

            // 6. Unrelated note failure + healthy Edit profile -> OperationalNotice Visible for note, but RetryProfile/DiscardProfile stay Collapsed!
            var personNotes = Control<UserControl>("PersonNotes");
            ((TabControl)personNotes.FindName("Views")).SelectedItem = personNotes.FindName("EditTab");
            ((TextBox)personNotes.FindName("NoteTitle")).Text = "";
            PumpUntil(() => model.HasFailedLocalNoteDrafts);
            Invoke("EditProfileButton");
            Control<TextBox>("OfficeNumber").Text = "Healthy edit while note failed";
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible)
                throw new InvalidOperationException("OperationalNotice must remain visible for the active failed Person note.");
            RequireProfileRetryCollapsed("healthy-profile-while-note-failed");
            Invoke("CancelProfileButton");
            ((Button)personNotes.FindName("DiscardButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.CanSafelyClose);
            RequireNoticeCollapsed("after-clearing-note-failure");

            // 7. Actual failed Profile save -> OperationalNotice opens AND RetryProfileButton/DiscardProfileButton become Visible!
            Invoke("EditProfileButton");
            Control<TextBox>("OfficeNumber").Text = "Failing profile save";
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Invoke("SaveProfileButton");
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Failed &&
                    Control<Button>("NoticeRetryButton").IsEnabled);
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                    Control<Button>("RetryProfileButton").Visibility != Visibility.Visible ||
                    Control<Button>("DiscardProfileButton").Visibility != Visibility.Visible)
                    throw new InvalidOperationException("Actual failed profile save must show OperationalNotice and RetryProfile/DiscardProfile buttons.");
            }
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                Invoke("NoticeRetryButton");
                PumpUntil(() => observer.Entered.IsSet);
                RequireSavingIcon("reconciling-local-saves-in-flight", "Reconciling local saves...");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.CanEditLocalWorkspace);
            Invoke("CancelProfileButton");
            PumpUntil(() => model.CanSafelyClose);
            RequireNoticeCollapsed("after-failed-profile-cancel");

            // 8. #191 failed opening stays in Settings WorkspaceStartupPanel (NOT duplicated in OperationalNotice while Settings is open);
            // closing Settings shows OperationalNotice + NoticeRetryButton.
            var invalid = Path.Combine(root, "invalid-open");
            Directory.CreateDirectory(invalid);
            File.WriteAllText(Path.Combine(invalid, "workspace.json"), "{invalid");
            nextFolder = invalid;
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Visible ||
                Control<FrameworkElement>("WorkspaceStartupPanel").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Failed opening must display WorkspaceStartupPanel inside Settings.");
            RequireNoticeCollapsed("failed-open-while-settings-displays-startup-panel");
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Warning")
                throw new InvalidOperationException("Failed incompatible/unavailable open must show Warning on WorkspaceSaveStatus.");
            Invoke("OpenSettingsButton");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                Control<Button>("NoticeRetryButton").Visibility != Visibility.Visible)
                throw new InvalidOperationException("Closing Settings after failed open must expose OperationalNotice with NoticeRetryButton.");

            // Reopen valid workspace so teardown closes cleanly.
            nextFolder = workspace;
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            RequireNoticeCollapsed("reopened-valid-workspace");
        }
        finally
        {
            previewBoundary.BeforePreviewImportFile = null;
            previewBoundary.AfterPreviewImportFile = null;
            observer.ClearHold();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyQuietNoteEditorsAndFailureDeDuplication(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "quiet-notes");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000004",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
                """).Id) ||
                seed.CreatePersonNote("morgan@example.com", "Morgan personal", "Initial personal writing") is null ||
                seed.CreateTeamNote("morgan@example.com", "Morgan team", "Initial team writing") is null)
                throw new InvalidOperationException("Could not seed quiet-notes workspace: " + seed.Status);
        }

        using var observer = new SaveStatusObserver();
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: observer), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var content = (FrameworkElement)window.Content;
        void Layout(double width = 1100, double height = 900)
        {
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();
        }
        Rect BoundsOf(FrameworkElement element) =>
            element.TransformToAncestor(content).TransformBounds(new Rect(new Size(element.ActualWidth, element.ActualHeight)));

        try
        {
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var morgan = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, morgan, TreeView.SelectedItemChangedEvent));

            var personNotes = Control<UserControl>("PersonNotes");
            var teamNotes = Control<UserControl>("TeamNotes");
            T Note<T>(UserControl surface, string name) where T : FrameworkElement => (T)surface.FindName(name);

            // 1. Healthy typing & autosave in PersonNotes and TeamNotes: zero vertical shift, zero button/status flash!
            foreach (var (scopeName, surface) in new[] { ("Person", personNotes), ("Team", teamNotes) })
            {
                Note<TabControl>(surface, "Views").SelectedItem = Note<TabItem>(surface, "EditTab");
                Layout(1100, 900);
                var titleBefore = BoundsOf(Note<TextBox>(surface, "NoteTitle"));
                var bodyBefore = BoundsOf(Note<TextBox>(surface, "MarkdownEditor"));
                observer.Hold("local-sqlite-commit");
                try
                {
                    Note<TextBox>(surface, "MarkdownEditor").Text = $"Quiet healthy {scopeName} typing pass 1";
                    Layout(1100, 900);
                    void AssertQuietAndUnshifted(string phase)
                    {
                        if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                            throw new InvalidOperationException($"{scopeName} ({phase}): OperationalNotice opened during healthy autosave.");
                        if (Note<TextBlock>(surface, "NoteStatus").Visibility != Visibility.Collapsed ||
                            Note<Button>(surface, "RetryButton").Visibility != Visibility.Collapsed ||
                            Note<Button>(surface, "DiscardButton").Visibility != Visibility.Collapsed)
                            throw new InvalidOperationException($"{scopeName} ({phase}): note status or Retry/Discard flashed during healthy autosave.");
                        var titleNow = BoundsOf(Note<TextBox>(surface, "NoteTitle"));
                        var bodyNow = BoundsOf(Note<TextBox>(surface, "MarkdownEditor"));
                        if (Math.Abs(titleNow.Top - titleBefore.Top) > 0.01 || Math.Abs(bodyNow.Top - bodyBefore.Top) > 0.01)
                            throw new InvalidOperationException($"{scopeName} ({phase}): note editor shifted vertically! titleBefore={titleBefore.Top}, titleNow={titleNow.Top}, bodyBefore={bodyBefore.Top}, bodyNow={bodyNow.Top}.");
                    }
                    AssertQuietAndUnshifted("debounce-window");
                    if (!AutomationProperties.GetItemStatus(surface).StartsWith("Pending", StringComparison.Ordinal))
                        throw new InvalidOperationException($"{scopeName}: surface ItemStatus must remain machine-readable Pending during autosave.");
                    PumpUntil(() => observer.Entered.IsSet);
                    Layout(1100, 900);
                    AssertQuietAndUnshifted("during-sqlite-commit");
                }
                finally { observer.ClearHold(); }
                PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
                Layout(1100, 900);
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                    Note<TextBlock>(surface, "NoteStatus").Visibility != Visibility.Collapsed ||
                    Note<Button>(surface, "RetryButton").Visibility != Visibility.Collapsed ||
                    Note<Button>(surface, "DiscardButton").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException($"{scopeName}: healthy post-commit state left visible status or Retry/Discard.");
                var bodyAfter = BoundsOf(Note<TextBox>(surface, "MarkdownEditor"));
                if (Math.Abs(bodyAfter.Top - bodyBefore.Top) > 0.01)
                    throw new InvalidOperationException($"{scopeName}: editor shifted after healthy commit ({bodyBefore.Top} -> {bodyAfter.Top}).");
                if (!AutomationProperties.GetItemStatus(surface).Contains("saved locally", StringComparison.Ordinal))
                    throw new InvalidOperationException($"{scopeName}: surface ItemStatus lost post-save confirmation.");
            }

            // 2. Actual SQLite lock failure on Person note: single-line Workspace summary in OperationalNotice, concise distinct failure in PersonNotes, TeamNotes stays quiet!
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                Note<TextBox>(personNotes, "MarkdownEditor").Text = "Failing locked Person note draft";
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Failed && model.HasFailedLocalNoteDrafts &&
                    Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                var noticeSummary = Control<TextBlock>("NoticeSummary").Text;
                var personNoteStatus = Note<TextBlock>(personNotes, "NoteStatus");
                var details = Control<TextBlock>("LocalWritingDetails").Text;
                if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                    noticeSummary.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length != 1 ||
                    !noticeSummary.Contains("NOT saved", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(details))
                    throw new InvalidOperationException($"Locked note failure must show single-line Workspace summary in NoticeSummary and full text in Details: summary='{noticeSummary}', details='{details}'.");
                if (personNoteStatus.Visibility != Visibility.Visible ||
                    personNoteStatus.Text.Contains('\n') ||
                    !personNoteStatus.Text.Contains("NOT saved", StringComparison.Ordinal) ||
                    string.Equals(personNoteStatus.Text, noticeSummary, StringComparison.Ordinal) ||
                    Note<Button>(personNotes, "RetryButton").Visibility != Visibility.Visible ||
                    Note<Button>(personNotes, "DiscardButton").Visibility != Visibility.Visible)
                    throw new InvalidOperationException($"Affected Person note must show concise non-duplicated failure status and Retry/Discard: noteStatus='{personNoteStatus.Text}', noticeSummary='{noticeSummary}'.");
                if (Note<TextBlock>(teamNotes, "NoteStatus").Visibility != Visibility.Collapsed ||
                    Note<Button>(teamNotes, "RetryButton").Visibility != Visibility.Collapsed ||
                    Note<Button>(teamNotes, "DiscardButton").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Unaffected Team note must remain quiet while Person note failed.");
            }
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Recovered &&
                Note<Button>(personNotes, "RetryButton").IsEnabled);
            if (Note<TextBlock>(personNotes, "NoteStatus").Visibility != Visibility.Visible ||
                Note<Button>(personNotes, "RetryButton").Visibility != Visibility.Visible ||
                Note<Button>(personNotes, "DiscardButton").Visibility != Visibility.Visible ||
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Warning")
                throw new InvalidOperationException("Recovered Workspace with retained failed Person note must keep note recovery controls and Warning icon visible.");
            Note<Button>(personNotes, "RetryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                Note<TextBlock>(personNotes, "NoteStatus").Visibility != Visibility.Collapsed ||
                Note<Button>(personNotes, "RetryButton").Visibility != Visibility.Collapsed ||
                Note<Button>(personNotes, "DiscardButton").Visibility != Visibility.Collapsed ||
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Saved")
                throw new InvalidOperationException("Successful note retry did not restore quiet note editor and Saved icon.");

            // 3. Stalled Team note (>3 s): concise single-line NoticeSummary, distinct concise TeamNoteStatus, Retry/Discard visible & disabled while saving, PersonNotes quiet!
            observer.Hold("local-sqlite-commit");
            try
            {
                Note<TextBox>(teamNotes, "MarkdownEditor").Text = "Stalled Team note writing";
                PumpUntil(() => observer.Entered.IsSet);
                PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Stalled &&
                    Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Visible);
                var stallSummary = Control<TextBlock>("NoticeSummary").Text;
                var teamNoteStatus = Note<TextBlock>(teamNotes, "NoteStatus");
                if (stallSummary.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length != 1 ||
                    !stallSummary.Contains("3 seconds", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Stalled save must show concise single-line NoticeSummary: '{stallSummary}'.");
                if (teamNoteStatus.Visibility != Visibility.Visible ||
                    teamNoteStatus.Text.Contains('\n') ||
                    !teamNoteStatus.Text.Contains("3 seconds", StringComparison.Ordinal) ||
                    string.Equals(teamNoteStatus.Text, stallSummary, StringComparison.Ordinal) ||
                    Note<Button>(teamNotes, "RetryButton").Visibility != Visibility.Visible ||
                    Note<Button>(teamNotes, "RetryButton").IsEnabled ||
                    Note<Button>(teamNotes, "DiscardButton").Visibility != Visibility.Visible ||
                    Note<Button>(teamNotes, "DiscardButton").IsEnabled)
                    throw new InvalidOperationException($"Stalled Team note must show concise distinct stall status and disabled Retry/Discard: noteStatus='{teamNoteStatus.Text}', summary='{stallSummary}'.");
                if (Note<TextBlock>(personNotes, "NoteStatus").Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Unaffected Person note must stay quiet during Team-note stall.");
            }
            finally { observer.ClearHold(); }
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                Note<TextBlock>(teamNotes, "NoteStatus").Visibility != Visibility.Collapsed ||
                Note<Button>(teamNotes, "RetryButton").Visibility != Visibility.Collapsed ||
                Note<Button>(teamNotes, "DiscardButton").Visibility != Visibility.Collapsed ||
                AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Saved")
                throw new InvalidOperationException("Late stalled commit completion did not restore quiet Team editor and Saved icon.");

            // 4. Team-note review warnings remain conspicuous while healthy TeamNoteStatus stays collapsed.
            Invoke("EditProfileButton");
            Control<TextBox>("JobTitle").Text = "Director";
            Invoke("SaveProfileButton");
            PumpUntil(() => model.ProfileEdit is null && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Note<TextBlock>(teamNotes, "OwnedReviewWarnings").Visibility != Visibility.Visible ||
                Note<TextBlock>(teamNotes, "NoteStatus").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Team-note review warning must remain visible while healthy note status and infobar stay collapsed.");

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Quiet note-editor verification created a native window.");
        }
        finally
        {
            observer.ClearHold();
            ClosePublishedCompiledWindow(window);
        }
    }

    private sealed class UnknownCommitAfterWriteObserver(string workspace) : IWorkspaceFileObserver, IDisposable
    {
        private int armed;
        private FileStream? readLock;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public void Arm()
        {
            ReleaseReadLock();
            Entered.Reset();
            Release.Reset();
            Interlocked.Exchange(ref armed, 1);
        }

        public void ReleaseReadLock()
        {
            readLock?.Dispose();
            readLock = null;
        }

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-commit" || Volatile.Read(ref armed) == 0) return;
            if (phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                Entered.Set();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Unknown-commit test did not release held commit.");
            }
            else if (phase.Kind == WorkspaceStoragePhaseKind.End && Interlocked.Exchange(ref armed, 0) == 1)
            {
                readLock = new FileStream(Path.Combine(workspace, "workspace.sqlite"),
                    FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                readLock.Lock(0, 100);
                throw new IOException("Simulated post-commit acknowledgment drop.");
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref armed, 0);
            Release.Set();
            ReleaseReadLock();
            Entered.Dispose();
            Release.Dispose();
        }
    }

    private static void VerifyRecoveredCleanRetainedNoteDraft(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "recovered-clean-draft");
        Guid personNoteId, teamNoteId;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000008",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
            personNoteId = seed.CreatePersonNote("morgan@example.com", "Personal draft", "Initial body")!.Id;
            teamNoteId = seed.CreateTeamNote("morgan@example.com", "Team draft", "Initial team body")!.Id;
        }

        using var observer = new UnknownCommitAfterWriteObserver(workspace);
        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(fileObserver: observer), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        T Note<T>(UserControl surface, string name) where T : FrameworkElement => (T)surface.FindName(name);

        void VerifyScope(NoteScope scope, UserControl surface, Guid noteId, bool retry)
        {
            Note<TabControl>(surface, "Views").SelectedItem = Note<TabItem>(surface, "EditTab");
            observer.Arm();
            var firstCommitted = $"Committed first {scope} generation";
            var newerRetained = $"Newer unsaved {scope} generation after unknown commit";
            Note<TextBox>(surface, "MarkdownEditor").Text = firstCommitted;
            PumpUntil(() => observer.Entered.IsSet);
            Note<TextBox>(surface, "MarkdownEditor").Text = newerRetained;
            observer.Release.Set();
            PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Indeterminate &&
                Control<Button>("NoticeRetryButton").IsEnabled);
            observer.ReleaseReadLock();
            Invoke("NoticeRetryButton");
            PumpUntil(() => model.LocalSave.Phase == LocalSavePhase.Recovered &&
                Control<Button>("OpenWorkspaceButton").IsEnabled);

            var retained = model.GetRetainedNoteDraft(scope, noteId)
                ?? throw new InvalidOperationException($"{scope}: newer draft was not retained after reconciling unknown commit.");
            if (retained.Error is not null || retained.IsSaving || retained.Markdown != newerRetained || model.CanSafelyClose)
                throw new InvalidOperationException($"{scope}: expected clean retained draft with !CanSafelyClose; error='{retained.Error}', saving={retained.IsSaving}, canClose={model.CanSafelyClose}.");

            var saveIcon = Control<FrameworkElement>("WorkspaceSaveStatus");
            if (AutomationProperties.GetItemStatus(saveIcon) != "Warning" ||
                saveIcon.ToolTip is not string tooltip || string.IsNullOrWhiteSpace(tooltip))
                throw new InvalidOperationException($"{scope}: recovered clean retained draft must show Warning icon with tooltip (got state='{AutomationProperties.GetItemStatus(saveIcon)}', tooltip='{saveIcon.ToolTip}').");

            var notice = Control<GroupBox>("OperationalNotice");
            var noticeBg = (notice.Background as SolidColorBrush)?.Color;
            var summary = Control<TextBlock>("NoticeSummary").Text;
            if (notice.Visibility != Visibility.Visible ||
                noticeBg != Color.FromRgb(0xFF, 0xF4, 0xDC) ||
                Control<Button>("DismissNoticeButton").Visibility != Visibility.Collapsed ||
                !summary.Contains("Local saving recovered", StringComparison.Ordinal) ||
                !summary.Contains("retained drafts", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{scope}: recovered clean retained draft must show non-dismissible warm-amber OperationalNotice (visible={notice.Visibility}, bg={noticeBg}, dismiss={Control<Button>("DismissNoticeButton").Visibility}, summary='{summary}').");

            if (Note<TextBlock>(surface, "NoteStatus").Visibility != Visibility.Visible ||
                Note<Button>(surface, "RetryButton").Visibility != Visibility.Visible ||
                !Note<Button>(surface, "RetryButton").IsEnabled ||
                Note<Button>(surface, "DiscardButton").Visibility != Visibility.Visible ||
                !Note<Button>(surface, "DiscardButton").IsEnabled)
                throw new InvalidOperationException($"{scope}: note editor must expose NoteStatus and enabled Retry/Discard for recovered clean retained draft.");

            Note<Button>(surface, retry ? "RetryButton" : "DiscardButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => model.CanSafelyClose && Control<TextBlock>("WorkflowActivity").Text == "Ready");
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed ||
                AutomationProperties.GetItemStatus(saveIcon) != "Saved" ||
                saveIcon.ToolTip as string != "All local changes saved" ||
                Note<TextBlock>(surface, "NoteStatus").Visibility != Visibility.Collapsed ||
                Note<Button>(surface, "RetryButton").Visibility != Visibility.Collapsed ||
                Note<Button>(surface, "DiscardButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{scope}: {(retry ? "Retry" : "Discard")} did not clear recovered draft blocker and restore quiet Saved state.");

            using var reopened = ApplicationWorkflow.CreateFileBacked();
            if (!reopened.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly))
                throw new InvalidOperationException(reopened.Status);
            var durableMarkdown = scope == NoteScope.Person
                ? reopened.GetPersonNotes("morgan@example.com").Single(n => n.Id == noteId).Markdown
                : reopened.GetTeamNotes("morgan@example.com").Single(n => n.Id == noteId).Markdown;
            var expectedMarkdown = retry ? newerRetained : firstCommitted;
            if (durableMarkdown != expectedMarkdown)
                throw new InvalidOperationException($"{scope}: expected durable markdown '{expectedMarkdown}', got '{durableMarkdown}'.");
        }

        try
        {
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            var morgan = model.ReportingRoots.Single();
            Control<TreeView>("PeopleList").RaiseEvent(
                new RoutedPropertyChangedEventArgs<object>(null!, morgan, TreeView.SelectedItemChangedEvent));

            VerifyScope(NoteScope.Person, Control<UserControl>("PersonNotes"), personNoteId, retry: true);

            // After recovery has cleared, an ordinary unsubmitted explicit edit must still show Blank (never false Warning/infobar).
            Invoke("EditProfileButton");
            Control<TextBox>("Department").Text = "Post-recovery explicit draft";
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Blank" ||
                Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Healthy unsubmitted profile edit after past recovery must show Blank icon and keep OperationalNotice Collapsed.");
            Invoke("CancelProfileButton");
            if (AutomationProperties.GetItemStatus(Control<FrameworkElement>("WorkspaceSaveStatus")) != "Saved")
                throw new InvalidOperationException("Cancelling post-recovery explicit profile edit did not return to Saved.");

            VerifyScope(NoteScope.Team, Control<UserControl>("TeamNotes"), teamNoteId, retry: false);
        }
        finally
        {
            observer.Dispose();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyReadOnlyValidatedWorkspaceNoticeAndTooltip(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "readonly-validated");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            if (!seed.OpenWorkspace(workspace) || !seed.ApplyImport(seed.PreviewImport("""
                {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000009",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null},
                 {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"}]}
                """).Id))
                throw new InvalidOperationException("Seed failed: " + seed.Status);
        }

        using var external = new SqliteConnection($"Data Source={Path.Combine(workspace, "workspace.sqlite")};Pooling=False");
        external.Open();
        using var command = external.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        if (!string.Equals(command.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Could not switch seeded Workspace to DELETE journal mode.");
        SqliteTransaction? reader = external.BeginTransaction(deferred: true);
        command.Transaction = reader;
        command.CommandText = "PRAGMA schema_version;";
        command.ExecuteScalar();

        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        try
        {
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent &&
                Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<Button>("OpenWorkspaceButton").IsEnabled);

            if (Control<FrameworkElement>("SettingsPanel").Visibility != Visibility.Collapsed ||
                Control<FrameworkElement>("ExplorerPanel").Visibility != Visibility.Visible ||
                model.CanEditLocalWorkspace)
                throw new InvalidOperationException("Validated read-only Workspace must enter normal Explorer with edits paused.");

            var summary = Control<TextBlock>("NoticeSummary").Text;
            var saveIcon = Control<FrameworkElement>("WorkspaceSaveStatus");
            var tooltip = saveIcon.ToolTip as string ?? "";
            var helpText = UIElementAutomationPeer.CreatePeerForElement(saveIcon)!.GetHelpText();
            if (Control<FrameworkElement>("OperationalNotice").Visibility != Visibility.Visible ||
                Control<Button>("DismissNoticeButton").Visibility != Visibility.Collapsed ||
                Control<Button>("NoticeRetryButton").Visibility != Visibility.Visible ||
                !Control<Button>("NoticeRetryButton").IsEnabled ||
                Control<Expander>("OperationalDetails").Visibility != Visibility.Visible ||
                !summary.Contains("read-only", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("Local save failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Read-only validated Workspace must indicate its read-only access limitation without mislabelling it as a failed local save: summary='{summary}'.");

            if (AutomationProperties.GetItemStatus(saveIcon) != "Warning" ||
                !tooltip.Contains("read-only", StringComparison.OrdinalIgnoreCase) ||
                tooltip.Contains("Local save failed", StringComparison.OrdinalIgnoreCase) ||
                !helpText.Contains("read-only", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Read-only validated Workspace save-status tooltip/HelpText must indicate read-only limitation: state='{AutomationProperties.GetItemStatus(saveIcon)}', tooltip='{tooltip}', helpText='{helpText}'.");

            reader.Rollback();
            reader.Dispose();
            reader = null;
            external.Dispose();

            Invoke("NoticeRetryButton");
            PumpUntil(() => model.CanEditLocalWorkspace &&
                Control<FrameworkElement>("OperationalNotice").Visibility == Visibility.Collapsed);
            if (AutomationProperties.GetItemStatus(saveIcon) != "Saved" ||
                saveIcon.ToolTip as string != "All local changes saved" ||
                !string.IsNullOrEmpty(UIElementAutomationPeer.CreatePeerForElement(saveIcon)!.GetHelpText()))
                throw new InvalidOperationException("Reconciling read-only Workspace after releasing external reader did not restore Saved status.");
        }
        finally
        {
            reader?.Dispose();
            ClosePublishedCompiledWindow(window);
        }
    }

    private static void VerifyStartupRevealSurvivesVerticalViewportShrink(Type windowType, string root)
    {
        var workspace = Path.Combine(root, "reveal-vertical-shrink");
        var records = """
            {"email":"z-context@example.com","displayName":"Z single-report ancestor","managerEmail":null},
            {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"z-context@example.com"},
            {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"},
            """ + string.Join(",", Enumerable.Range(0, 24).Select(i =>
                $$"""{"email":"context{{i:00}}@example.com","displayName":"A context {{i:00}}","managerEmail":null}"""));
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            var settings = ReadSmokeWorkspacePreferences();
            if (!seed.OpenWorkspace(workspace) ||
                !seed.ApplyImport(seed.PreviewImport(SearchImport(records, 951)).Id) ||
                !seed.EditFavorite("avery@example.com", true) ||
                !settings.OpenWorkspace(seed, workspace) ||
                !settings.SetLastView(workspace, new RememberedView("avery@example.com", null, null, null)))
                throw new InvalidOperationException("Seed failed: " + seed.Status + " / " + settings.PreferenceError);
        }

        var window = (Window)Activator.CreateInstance(windowType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            [ApplicationWorkflow.CreateFileBacked(), (Func<Window, string?>)(_ => workspace),
                (Action<string>)(_ => { }), new SnapshotClock()], null)!;
        T Control<T>(string name) where T : FrameworkElement => (T?)window.FindName(name)
            ?? throw new InvalidOperationException("Missing control: " + name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var content = (FrameworkElement)window.Content;
        var tree = Control<TreeView>("PeopleList");
        var model = (WorkspaceViewModel)tree.DataContext;
        void Settle()
        {
            var settled = false;
            window.Dispatcher.BeginInvoke(() => settled = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => settled);
        }
        void Layout(Size size)
        {
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            Settle();
            content.UpdateLayout();
            Settle();
        }
        try
        {
            // Layout at unmaximized 1044x788 client size (1028x749) BEFORE opening, matching real startup on 1024x768.
            Layout(new Size(1028, 749));
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent &&
                Control<FrameworkElement>("OpeningPanel").Visibility == Visibility.Collapsed &&
                Control<TextBlock>("Email").Text == "avery@example.com" &&
                Control<TextBlock>("WorkflowActivity").Text == "Ready");
            Layout(new Size(1028, 749));

            // Maximize onto the 1024x720 hosted work area (689px client height): PeopleList shrinks vertically after initial reveal.
            Layout(new Size(1024, 689));

            var row = VisualDescendants(tree).OfType<TreeViewItem>().SingleOrDefault(item =>
                item.DataContext is ReportingNode node && node.Person.Email == "avery@example.com")
                ?? throw new InvalidOperationException("Selected People row for avery@example.com was not realized after vertical shrink.");
            var peer = UIElementAutomationPeer.CreatePeerForElement(row);
            var headerPeer = (UIElementAutomationPeer)(peer.GetChildren() ?? []).Single(child =>
                child.GetAutomationControlType() == AutomationControlType.Text);
            var header = (FrameworkElement)headerPeer.Owner;
            var viewport = tree.TransformToAncestor(content).TransformBounds(new Rect(tree.RenderSize));
            var headerBounds = header.TransformToAncestor(content).TransformBounds(new Rect(header.RenderSize));
            if (headerBounds.IsEmpty || headerBounds.Top < viewport.Top || headerBounds.Bottom > viewport.Bottom)
                throw new InvalidOperationException(
                    $"Selected People header fell outside viewport after vertical shrink: viewport={viewport}; headerBounds={headerBounds}.");
            var treeScroll = VisualDescendants(tree).OfType<ScrollViewer>().First();
            if (Math.Abs(model.PeopleNavigation.BrowseOffset - treeScroll.VerticalOffset) >= 1)
                throw new InvalidOperationException(
                    $"Remembered browsing offset did not match post-shrink scroll: remembered={model.PeopleNavigation.BrowseOffset}; actual={treeScroll.VerticalOffset}.");

            // Manual user scroll away from the auto-revealed offset must NOT be overridden by a subsequent vertical shrink.
            treeScroll.ScrollToVerticalOffset(0);
            treeScroll.UpdateLayout();
            Settle();
            Layout(new Size(1024, 620));
            if (treeScroll.VerticalOffset != 0)
                throw new InvalidOperationException(
                    $"Subsequent vertical shrink overrode manual user scroll offset: actual={treeScroll.VerticalOffset}.");

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Vertical-shrink reveal verification created a native window.");
        }
        finally
        {
            ClosePublishedCompiledWindow(window);
        }
    }
}
