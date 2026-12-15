using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ContextualInfobarTests(WpfStaFixture sta)
{
    private static void AssertButtons(MainWindow window, bool retry = false, bool choose = false, bool review = false,
        bool profileActions = false, bool discardImport = false, bool details = false)
    {
        Assert.Equal(retry, window.NoticeRetryButton.Visibility == Visibility.Visible);
        Assert.Equal(choose, window.NoticeChooseWorkspaceButton.Visibility == Visibility.Visible);
        Assert.Equal(review, window.NoticeReviewVersionsButton.Visibility == Visibility.Visible);
        Assert.Equal(profileActions, window.RetryProfileButton.Visibility == Visibility.Visible);
        Assert.Equal(profileActions, window.DiscardProfileButton.Visibility == Visibility.Visible);
        Assert.Equal(discardImport, window.DiscardImportButton.Visibility == Visibility.Visible);
        Assert.Equal(details, window.OperationalDetails.Visibility == Visibility.Visible);
        if (details) Assert.False(window.OperationalDetails.IsExpanded);
    }

    private static void AssertTone(MainWindow window, Color bg, Color border, bool expectDismiss, bool expectDetails)
    {
        Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
        Assert.Equal(bg, (window.OperationalNotice.Background as SolidColorBrush)?.Color);
        Assert.Equal(border, (window.OperationalNotice.BorderBrush as SolidColorBrush)?.Color);
        Assert.Equal(expectDismiss, window.DismissNoticeButton.Visibility == Visibility.Visible);
        Assert.Equal(expectDetails, window.OperationalDetails.Visibility == Visibility.Visible);
    }

    [Fact]
    public Task Contextual_infobar_exposes_exact_action_buttons_and_collapsed_details_per_failure_class() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("contextual-actions");
        var workspace = Path.Combine(host.Root, "workspace");
        var importFile = Path.Combine(host.Root, "import.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000002",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"avery@example.com","officeBuilding":"Maple"}]}
            """);
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """);

        string? nextFolder = workspace;
        var failCopy = false;
        var copied = "";
        var window = host.CreateWindow(
            chooseFolder: _ => nextFolder,
            writeClipboard: text =>
            {
                if (failCopy) throw new ExternalException("Simulated clipboard refusal.");
                copied = text;
            });
        try
        {
            var model = WpfTestHost.ModelOf(window);
            Assert.Null(window.FindName("NoticeRecoveryButton"));
            Assert.DoesNotContain(WpfTestHost.LogicalDescendants(window.OperationalNotice).OfType<Button>(),
                b => AutomationProperties.GetAutomationId(b) == "NoticeRecovery" ||
                     string.Equals(b.Content as string, "Settings", StringComparison.OrdinalIgnoreCase));

            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            // 1. Simple single-line clipboard failure -> no action buttons, Details collapsed; success auto-clears.
            failCopy = true;
            var copyPeer = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(window.Email)
                .GetPattern(PatternInterface.Invoke);
            copyPeer.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OperationalNotice.Visibility == Visibility.Visible &&
                window.NoticeSummary.Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertButtons(window, details: false);
            Assert.Equal(window.WorkflowActivity.Text, AutomationProperties.GetItemStatus(window));
            Assert.Equal(window.StatusText.Text, AutomationProperties.GetHelpText(window));
            failCopy = false;
            copyPeer.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () =>
                copied == "avery@example.com" && window.OperationalNotice.Visibility == Visibility.Collapsed);

            // 2. Locked profile save failure -> Retry + RetryProfile/DiscardProfile + collapsed Details.
            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "Lock-test 208";
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && window.NoticeRetryButton.IsEnabled);
                AssertButtons(window, retry: true, profileActions: true, details: true);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanEditLocalWorkspace);
            WpfTestHost.Click(window.CancelProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanSafelyClose && window.OperationalNotice.Visibility == Visibility.Collapsed);

            // 3. Locked failed Import -> Retry + Choose + DiscardImport + Details; after reconcile -> ONLY DiscardImport + Details.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = importFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                WpfTestHost.Click(window.ApplyButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.HasFailedImport && window.NoticeRetryButton.IsEnabled);
                AssertButtons(window, retry: true, choose: true, discardImport: true, details: true);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && model.IsWorkspaceCurrent && model.HasFailedImport);
            AssertButtons(window, discardImport: true, details: true);
            WpfTestHost.Click(window.DiscardImportButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.HasFailedImport && window.OperationalNotice.Visibility == Visibility.Collapsed);
            var backButton = WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople");
            WpfTestHost.Click(backButton);

            // 4. Diverged sync -> NoticeReviewVersions ONLY + Details; clicking deep-link reloads fresh choices without auto-selecting.
            var syncFolder = Path.Combine(host.Root, "sync");
            Directory.CreateDirectory(syncFolder);
            Assert.True(model.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(model.SyncNow());
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
                Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
                Assert.True(peer.SyncNow());
                Assert.True(model.EditFavorite("avery@example.com", true));
                WpfTestHost.Click(window.OpenSettingsButton);
                WpfTestHost.Click(window.ReviewWorkspaceVersionsButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.WorkspaceVersionChoices.Items.Count == 1 && window.ReviewWorkspaceVersionsButton.IsEnabled);
                WpfTestHost.Click(window.OpenSettingsButton);
                Assert.True(peer.EditFavorite("casey@example.com", true));
                Assert.True(peer.SyncNow());
            }
            model.SyncNow();
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.Synchronization.Diverged && window.OperationalNotice.Visibility == Visibility.Visible);
            AssertButtons(window, review: true, details: true);
            WpfTestHost.Click(window.NoticeReviewVersionsButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.SettingsPanel.Visibility == Visibility.Visible &&
                window.WorkspaceVersionsPanel.Visibility == Visibility.Visible &&
                window.WorkspaceVersionChoices.Items.Count >= 2 &&
                window.WorkspaceVersionChoices.Items.Cast<WorkspaceVersion>().Any(v => !v.IsLocal) &&
                window.ReviewWorkspaceVersionsButton.IsEnabled);
            Assert.Null(window.WorkspaceVersionChoices.SelectedItem);
            Assert.False(window.ChooseWorkspaceVersionButton.IsEnabled);
            window.WorkspaceVersionChoices.SelectedItem =
                window.WorkspaceVersionChoices.Items.Cast<WorkspaceVersion>().First(v => v.IsLocal);
            WpfTestHost.Click(window.ChooseWorkspaceVersionButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.Synchronization.Diverged && window.OperationalNotice.Visibility == Visibility.Collapsed);
            WpfTestHost.Click(window.OpenSettingsButton);

            // 5. Incompatible Workspace with Settings closed -> Retry + Choose + Details; Choose opens valid Workspace.
            var incompatible = Path.Combine(host.Root, "incompatible");
            Directory.CreateDirectory(incompatible);
            File.WriteAllText(Path.Combine(incompatible, "workspace.json"), "{invalid");
            nextFolder = incompatible;
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            AssertButtons(window, retry: true, choose: true, details: true);
            nextFolder = workspace;
            WpfTestHost.Click(window.NoticeChooseWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // 6. Already-open Workspace becomes unavailable -> non-dismissible Retry + Choose + Details.
            var tempWorkspace = Path.Combine(host.Root, "temp-open");
            using (var seed = ApplicationWorkflow.CreateFileBacked()) Assert.True(seed.OpenWorkspace(tempWorkspace));
            nextFolder = tempWorkspace;
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");
            using (File.Open(Path.Combine(tempWorkspace, "workspace.sqlite"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                WpfTestHost.Click(window.RetryWorkspaceButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    !model.IsWorkspaceCurrent && window.NoticeChooseWorkspaceButton.IsEnabled);
                Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
                Assert.Equal(Visibility.Collapsed, window.DismissNoticeButton.Visibility);
                AssertButtons(window, retry: true, choose: true, details: true);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && model.CanEditLocalWorkspace &&
                window.OperationalNotice.Visibility == Visibility.Collapsed);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Two_tone_infobar_preserves_persistent_blockers_and_cancelling_open_never_leaks_action_buttons() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("tones-and-cancel-leak");
        var workspace = Path.Combine(host.Root, "workspace");
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"98000000-0000-4000-8000-000000000010",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """, seed =>
        {
            var archived = seed.CreatePersonNote("avery@example.com", "Archived remembered note", "Archived body")!;
            Assert.True(seed.ArchivePersonNote(archived.Id));
            var prefs = new WorkspaceSettings(prefsPath);
            Assert.True(prefs.OpenWorkspace(seed, workspace, WorkspaceOpenMode.ExistingOnly));
            Assert.True(prefs.SetLastView(workspace, new RememberedView("avery@example.com", SearchSource.PersonNote, archived.Id, "avery@example.com")));
        });

        var failCopy = false;
        var copied = "";
        var window = host.CreateWindow(
            chooseFolder: _ => workspace,
            writeClipboard: text =>
            {
                if (failCopy) throw new ExternalException("Clipboard refusal");
                copied = text;
            });
        try
        {
            var model = WpfTestHost.ModelOf(window);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent && window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.WorkflowActivity.Text == "Ready");

            // Soft blue dismissible remembered-view Info notice.
            AssertTone(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder, expectDismiss: true, expectDetails: false);
            var copyPeer = (IInvokeProvider)UIElementAutomationPeer.CreatePeerForElement(window.Email)
                .GetPattern(PatternInterface.Invoke);

            // Mixing Info + Warning elevates to warm amber; clearing Warning restores soft blue.
            failCopy = true;
            copyPeer.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () => window.NoticeSummary.Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, expectDismiss: true, expectDetails: false);
            failCopy = false;
            copyPeer.Invoke();
            await WpfTestHost.WaitUntilAsync(window, () =>
                copied == "avery@example.com" && !window.NoticeSummary.Text.Contains("Copy failed", StringComparison.Ordinal));
            AssertTone(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder, expectDismiss: true, expectDetails: false);

            // Persistent locked profile failure overrides to non-dismissible warm amber; programmatic Dismiss refuses;
            // resolving restores soft blue Info!
            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Locked blocker";
            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.LocalSave.Phase == LocalSavePhase.Failed && window.NoticeRetryButton.IsEnabled);
                AssertTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, expectDismiss: false, expectDetails: true);
                WpfTestHost.Click(window.DismissNoticeButton);
                AssertTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, expectDismiss: false, expectDetails: true);
            }
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSave.Phase == LocalSavePhase.Recovered && window.RetryProfileButton.IsEnabled);
            AssertTone(window, WpfTestHost.AmberBackground, WpfTestHost.AmberBorder, expectDismiss: false, expectDetails: true);
            WpfTestHost.Click(window.RetryProfileButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose && window.WorkflowActivity.Text == "Ready");
            AssertTone(window, WpfTestHost.BlueBackground, WpfTestHost.BlueBorder, expectDismiss: true, expectDetails: false);
            WpfTestHost.Click(window.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Cancelled opening never leaks NoticeRetry or NoticeChooseWorkspace onto an unrelated notice.
        host.UseSettingsDirectory(Path.Combine(host.Root, "cancel-settings"));
        using var held = new PhaseGateObserver();
        held.Hold("local-sqlite-open");
        var cancelWindow = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: held),
            chooseFolder: _ => workspace);
        try
        {
            var cancelModel = WpfTestHost.ModelOf(cancelWindow);
            cancelWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(cancelWindow, () =>
                cancelWindow.OpenWorkspaceButton.IsEnabled && cancelWindow.WorkflowActivity.Text == "Ready");
            WpfTestHost.Click(cancelWindow.OpenWorkspaceButton);
            await held.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(cancelWindow, () => cancelWindow.CancelWorkspaceOpeningButton.IsEnabled);
            WpfTestHost.Click(cancelWindow.CancelWorkspaceOpeningButton);
            held.Release();
            await WpfTestHost.WaitUntilAsync(cancelWindow, () =>
                cancelWindow.OpeningPanel.Visibility == Visibility.Collapsed && cancelWindow.WorkflowActivity.Text == "Ready");
            Assert.Equal(WorkspaceOpeningOutcome.Cancelled, cancelModel.Opening?.Outcome);

            var updatePrefs = Path.Combine(host.SettingsDirectory, "update-settings.json");
            using (File.Open(updatePrefs, FileMode.Open, FileAccess.Read, FileShare.Read))
                cancelWindow.StartupUpdateChecks.IsChecked = true;
            WpfTestHost.Click(cancelWindow.OpenSettingsButton);
            await WpfTestHost.WaitUntilAsync(cancelWindow, () =>
                cancelWindow.OperationalNotice.Visibility == Visibility.Visible &&
                cancelWindow.NoticeSummary.Text.Contains("Update preference was not saved", StringComparison.Ordinal));
            Assert.Equal(Visibility.Visible, cancelWindow.DismissNoticeButton.Visibility);
            Assert.Equal(Visibility.Collapsed, cancelWindow.NoticeRetryButton.Visibility);
            Assert.Equal(Visibility.Collapsed, cancelWindow.NoticeChooseWorkspaceButton.Visibility);
        }
        finally
        {
            held.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(cancelWindow);
        }
    });

    [Fact]
    public Task Profile_only_discard_keeps_independent_invalid_note_blocking_workspace_replacement() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("independent-note-leave");
        var workspace = Path.Combine(host.Root, "workspace");
        var destination = Path.Combine(host.Root, "other");
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000107",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null,"officeNumber":"001A"}]}
            """, seed => noteId = seed.CreatePersonNote("owner@example.com", "Exact saved title", "Exact committed writing")!.Id);

        var choice = workspace;
        var window = host.CreateWindow(chooseFolder: _ => choice, noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.IsWorkspaceCurrent && window.OpenWorkspaceButton.IsEnabled);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");

            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.GetRetainedNoteDraft(NoteScope.Person, noteId)?.Error is not null);
            var retained = model.GetRetainedNoteDraft(NoteScope.Person, noteId)!;

            WpfTestHost.Click(window.EditProfileButton);
            window.OfficeNumber.Text = "Discard this profile only";
            Assert.True(model.TryLeaveProfileEdit(ProfileLeaveDecision.Discard));
            Assert.Null(model.ProfileEdit);

            var activityChanges = new List<string>();
            var descriptor = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
            EventHandler onActivity = (_, _) => activityChanges.Add(window.WorkflowActivity.Text);
            descriptor.AddValueChanged(window.WorkflowActivity, onActivity);
            choice = destination;
            try
            {
                WpfTestHost.Click(window.OpenSettingsButton);
                Assert.True(window.OpenWorkspaceButton.IsEnabled);
                WpfTestHost.Click(window.OpenWorkspaceButton);
                await WpfTestHost.SettleAsync();
            }
            finally { descriptor.RemoveValueChanged(window.WorkflowActivity, onActivity); }

            Assert.Empty(activityChanges);
            Assert.Equal(retained.Error, model.LocalSaveError);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Equal(retained, model.GetRetainedNoteDraft(NoteScope.Person, noteId));
            Assert.False(Directory.Exists(destination));

            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Discarding_failed_import_while_local_store_lock_is_still_held_clears_preview_without_clearing_fault_or_importing_people() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-discard-locked");
        var workspace = Path.Combine(host.Root, "workspace");
        Directory.CreateDirectory(workspace);
        var importFile = Path.Combine(host.Root, "failed-import.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000104",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"imported@example.com","displayName":"Never partially accepted","managerEmail":null}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            Assert.Empty(model.People);

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = importFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);

            using (WorkspaceFixtures.LockLocalStore(workspace))
            {
                WpfTestHost.Click(window.ApplyButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.HasFailedImport && window.DiscardImportButton.IsEnabled && window.NoticeRetryButton.IsEnabled);
                AssertButtons(window, retry: true, choose: true, discardImport: true, details: true);

                // Click Discard while the SQLite lock is STILL held (before reconciliation makes editing available again).
                WpfTestHost.Click(window.DiscardImportButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    !model.HasFailedImport && window.DiscardImportButton.Visibility == Visibility.Collapsed);

                Assert.False(window.ApplyButton.IsEnabled);
                Assert.DoesNotContain(window.PreviewText.Items.Cast<object>(), item => item is not string);
                Assert.Contains("preview again", AutomationProperties.GetName(window.PreviewText), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Visibility.Collapsed, window.DiscardImportButton.Visibility);
                Assert.Equal(Visibility.Collapsed, window.ImportImpactText.Visibility);
                Assert.Equal(LocalSavePhase.Failed, model.LocalSave.Phase);
                Assert.False(model.CanSafelyClose);
                Assert.False(model.CanEditLocalWorkspace);
                Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
                AssertButtons(window, retry: true, choose: true, discardImport: false, details: true);
                Assert.Empty(model.People);

                using var unchanged = ApplicationWorkflow.CreateFileBacked();
                Assert.True(unchanged.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
                Assert.Empty(unchanged.People);
            }

            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanSafelyClose && model.CanEditLocalWorkspace &&
                window.OperationalNotice.Visibility == Visibility.Collapsed);
            Assert.Empty(model.People);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
