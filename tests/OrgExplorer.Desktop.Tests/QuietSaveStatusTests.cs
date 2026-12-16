using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class QuietSaveStatusTests(WpfStaFixture sta)
{
    private readonly record struct ToolbarBounds(
        Rect? OpenPeople, Rect Back, Rect Forward, Rect Search, Rect SaveIcon, Rect SyncIcon, Rect Settings);

    private static ToolbarBounds MeasureToolbar(MainWindow window, double width, double height)
    {
        WpfTestHost.Layout(window, width, height);
        var content = (FrameworkElement)window.Content;
        return new(
            window.OpenPeopleButton.Visibility == Visibility.Visible ? WpfTestHost.BoundsIn(content, window.OpenPeopleButton) : null,
            WpfTestHost.BoundsIn(content, window.PersonBackButton),
            WpfTestHost.BoundsIn(content, window.PersonForwardButton),
            WpfTestHost.BoundsIn(content, window.SearchQuery),
            WpfTestHost.BoundsIn(content, window.WorkspaceSaveStatus),
            WpfTestHost.BoundsIn(content, window.WorkspaceSyncStatus),
            WpfTestHost.BoundsIn(content, window.OpenSettingsButton));
    }

    private static void AssertSameToolbar(MainWindow window, ToolbarBounds baseline, ToolbarBounds current)
    {
        static void AssertClose(Rect a, Rect b)
        {
            Assert.True(Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5 &&
                        Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5,
                $"Toolbar shifted: expected {a}, actual {b}.");
        }

        Assert.Equal(baseline.OpenPeople.HasValue, current.OpenPeople.HasValue);
        if (baseline.OpenPeople is { } bp && current.OpenPeople is { } cp) AssertClose(bp, cp);
        AssertClose(baseline.Back, current.Back);
        AssertClose(baseline.Forward, current.Forward);
        AssertClose(baseline.Search, current.Search);
        AssertClose(baseline.SaveIcon, current.SaveIcon);
        AssertClose(baseline.SyncIcon, current.SyncIcon);
        AssertClose(baseline.Settings, current.Settings);

        Assert.True(current.SaveIcon.Left >= current.Search.Right - 1);
        Assert.True(current.SyncIcon.Left >= current.SaveIcon.Right - 1);
        Assert.True(current.SyncIcon.Right <= current.Settings.Left + 1);
    }

    private static void AssertStatusControl(FrameworkElement icon, string expectedState, string? expectedTooltip,
        bool requireNonEmptyTooltip = false)
    {
        Assert.Equal(expectedState, AutomationProperties.GetItemStatus(icon));
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(icon)));
        if (requireNonEmptyTooltip)
            Assert.False(string.IsNullOrWhiteSpace(icon.ToolTip as string));
        else if (expectedTooltip is not null)
            Assert.Equal(expectedTooltip, icon.ToolTip as string);
        else
            Assert.Null(icon.ToolTip);

        var helpText = AutomationProperties.GetHelpText(icon);
        if (expectedState == "Warning")
        {
            Assert.False(string.IsNullOrWhiteSpace(helpText));
            if (expectedTooltip is not null) Assert.Equal(expectedTooltip, helpText);
        }
        else
        {
            Assert.True(string.IsNullOrEmpty(helpText));
        }
    }

    private static void AssertSyncGlyph(WorkspaceSynchronizationStatusIndicator icon, string expectedState, string? expectedTooltip)
    {
        AssertStatusControl(icon, expectedState, expectedTooltip);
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
            var canvas = Assert.IsAssignableFrom<FrameworkElement>(icon.FindName(canvasName));
            Assert.Equal(canvasName == expectedCanvas, canvas.Visibility == Visibility.Visible);
        }
    }

    [Fact]
    public Task Save_status_icon_matrix_keeps_fixed_20x20_footprint_and_quiet_note_editors_zero_shift() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("save-icon-matrix");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """, seed => Assert.NotNull(seed.CreatePersonNote("avery@example.com", "Daily note", "Saved body")));

        using var observer = new PhaseGateObserver();
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: observer),
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            var model = WpfTestHost.ModelOf(window);

            // 1. No Workspace open -> Blank reserved slots.
            AssertStatusControl(window.WorkspaceSaveStatus, "Blank", null);
            AssertStatusControl(window.WorkspaceSyncStatus, "Blank", null);
            WpfTestHost.Click(window.OpenSettingsButton);
            var wideBaseline = MeasureToolbar(window, 1100, 900);
            var compactBaseline = MeasureToolbar(window, 700, 500);
            Assert.Equal(20, wideBaseline.SaveIcon.Width);
            Assert.Equal(20, wideBaseline.SaveIcon.Height);
            Assert.Equal(20, wideBaseline.SyncIcon.Width);
            Assert.Equal(20, wideBaseline.SyncIcon.Height);

            // 2. Open healthy unconfigured Workspace -> Save=Saved, Sync=NotConfigured, zero shift.
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            AssertStatusControl(window.WorkspaceSyncStatus, "NotConfigured",
                "No synchronization folder configured — changes stay on this computer only");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
            AssertSameToolbar(window, compactBaseline, MeasureToolbar(window, 700, 500));

            WpfTestHost.SelectTreePerson(window, "avery@example.com");

            // 3. Explicit profile & Preferred-name edits blank ONLY Local save while Sync stays independent;
            //    a healthy held profile Save shows the save spinner while keeping infobar and profile Retry/Discard hidden.
            WpfTestHost.Click(window.EditProfileButton);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.RetryProfileButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DiscardProfileButton.Visibility);
            window.Department.Text = "Unsubmitted department";
            AssertStatusControl(window.WorkspaceSaveStatus, "Blank", null);
            AssertStatusControl(window.WorkspaceSyncStatus, "NotConfigured",
                "No synchronization folder configured — changes stay on this computer only");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.RetryProfileButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DiscardProfileButton.Visibility);
            AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
            WpfTestHost.Click(window.CancelProfileButton);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");

            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Research";
            AssertStatusControl(window.WorkspaceSaveStatus, "Blank", null);
            Assert.StartsWith("Pending", window.WorkflowActivity.Text, StringComparison.Ordinal);
            observer.Hold("local-sqlite-commit");
            try
            {
                WpfTestHost.Click(window.SaveProfileButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();

                AssertStatusControl(window.WorkspaceSaveStatus, "Saving", "Saving locally...");
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                Assert.Equal(Visibility.Collapsed, window.RetryProfileButton.Visibility);
                Assert.Equal(Visibility.Collapsed, window.DiscardProfileButton.Visibility);
                AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.ProfileEdit is null && window.WorkflowActivity.Text == "Ready" && model.CanSafelyClose);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.RetryProfileButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DiscardProfileButton.Visibility);
            AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
            Assert.Equal("Research", model.GetRelationships("avery@example.com")!.Person.Department);

            WpfTestHost.Click(window.EditPreferredNameButton);
            window.PreferredName.Text = "Ave";
            AssertStatusControl(window.WorkspaceSaveStatus, "Blank", null);
            WpfTestHost.Click(window.CancelPreferredNameButton);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");

            // 4. Pending/committing Person-note autosave -> Saving spinner, quiet zero-shift editor.
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            WpfTestHost.Layout(window, 1100, 900);
            var editorTopBefore = WpfTestHost.BoundsIn((FrameworkElement)window.Content, window.PersonNotes.MarkdownEditor).Top;
            observer.Hold("local-sqlite-commit");
            try
            {
                window.PersonNotes.MarkdownEditor.Text = "Saved body + autosave typing";
                AssertStatusControl(window.WorkspaceSaveStatus, "Saving", "Saving locally...");
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
                Assert.Equal(Visibility.Collapsed, window.PersonNotes.NoteStatus.Visibility);
                Assert.Equal(Visibility.Collapsed, window.PersonNotes.RetryButton.Visibility);
                Assert.Equal(Visibility.Collapsed, window.PersonNotes.DiscardButton.Visibility);
                AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
                var editorTopDuring = WpfTestHost.BoundsIn((FrameworkElement)window.Content, window.PersonNotes.MarkdownEditor).Top;
                Assert.True(Math.Abs(editorTopDuring - editorTopBefore) <= 1, "Healthy note typing shifted editor vertically.");

                host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                AssertStatusControl(window.WorkspaceSaveStatus, "Saving", "Saving locally...");
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose && window.WorkflowActivity.Text == "Ready");
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PersonNotes.NoteStatus.Visibility);

            // 5. Failed note save (blank title) -> Warning icon, invariant toolbar, Discard restores Saved.
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.HasFailedLocalNoteDrafts &&
                AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus) == "Warning");
            AssertStatusControl(window.WorkspaceSaveStatus, "Warning", null, requireNonEmptyTooltip: true);
            Assert.Equal(Visibility.Visible, window.PersonNotes.NoteStatus.Visibility);
            Assert.Equal(Visibility.Visible, window.PersonNotes.RetryButton.Visibility);
            Assert.Equal(Visibility.Visible, window.PersonNotes.DiscardButton.Visibility);
            AssertSameToolbar(window, wideBaseline, MeasureToolbar(window, 1100, 900));
            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
        }
        finally
        {
            observer.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Sync_status_covers_all_six_states_one_second_checking_grace_period_and_divergence_ownership() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("sync-status-matrix");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000021",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"casey@example.com","displayName":"Casey Example","managerEmail":null},
             {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"casey@example.com"}]}
            """);

        using var observer = new PhaseGateObserver();
        var holdPublish = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdPublish));
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: observer, filePublisher: publisher),
            chooseFolder: _ => choices.Dequeue());
        try
        {
            var model = WpfTestHost.ModelOf(window);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var wideBase = MeasureToolbar(window, 1100, 900);

            AssertSyncGlyph(window.WorkspaceSyncStatus, "NotConfigured",
                "No synchronization folder configured — changes stay on this computer only");
            Assert.Equal("No synchronization folder configured. Changes stay on this computer only.",
                window.SynchronizationStatus.Text);

            // Failed Configure leaving Folder null keeps NotConfigured (not Warning) and opens dismissible amber notice.
            choices.Enqueue(Path.Combine(workspace, "nested-sync"));
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.ConfigureSynchronizationFolderButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.Synchronization.Error is not null && window.ConfigureSynchronizationFolderButton.IsEnabled);
            Assert.Null(model.Synchronization.Folder);
            AssertSyncGlyph(window.WorkspaceSyncStatus, "NotConfigured",
                "No synchronization folder configured — changes stay on this computer only");
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Visible, window.DismissNoticeButton.Visibility);
            WpfTestHost.Click(window.DismissNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

            // Active Configure spins immediately, then settles to WaitingToPublish.
            var syncFolder = Path.Combine(host.Root, "sync");
            Directory.CreateDirectory(syncFolder);
            choices.Enqueue(syncFolder);
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                WpfTestHost.Click(window.ConfigureSynchronizationFolderButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Configuring synchronization folder...");
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.Synchronization.Folder == syncFolder && window.SyncNowButton.IsEnabled);
            WpfTestHost.Click(window.OpenSettingsButton);
            AssertSyncGlyph(window.WorkspaceSyncStatus, "WaitingToPublish",
                "Saved locally — waiting to publish to synchronization folder");

            // Automatic periodic Publishing spins immediately (0ms grace) -> Published.
            publisher.Reset();
            Volatile.Write(ref holdPublish, true);
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.Synchronization.Phase == WorkspaceSynchronizationPhase.Publishing);
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Publishing to synchronization folder...");
                AssertSameToolbar(window, wideBase, MeasureToolbar(window, 1100, 900));
            }
            finally
            {
                Volatile.Write(ref holdPublish, false);
                publisher.Release();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges &&
                AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Published");
            AssertSyncGlyph(window.WorkspaceSyncStatus, "Published",
                "Published to synchronization folder (delivery to other computers depends on your sync provider)");

            // Fast automatic idle Checking (< 1s) never flashes Syncing; reaching 1,000ms transitions to Syncing.
            var flashed = false;
            var statusDescriptor = DependencyPropertyDescriptor.FromProperty(
                AutomationProperties.ItemStatusProperty, typeof(FrameworkElement))!;
            EventHandler watchFlash = (_, _) =>
            {
                if (AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Syncing") flashed = true;
            };
            statusDescriptor.AddValueChanged(window.WorkspaceSyncStatus, watchFlash);
            observer.Hold("snapshot.local-read");
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();
                observer.Release();
                await WpfTestHost.WaitUntilAsync(window, () => !model.IsSynchronizing);
                await WpfTestHost.SettleAsync();
            }
            finally
            {
                observer.Release();
                statusDescriptor.RemoveValueChanged(window.WorkspaceSyncStatus, watchFlash);
            }
            Assert.False(flashed, "Fast automatic idle Checking (< 1s) must never flash Syncing.");

            observer.Hold("snapshot.local-read");
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)");
                host.SyncClock.Advance(TimeSpan.FromMilliseconds(999));
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)");
                host.SyncClock.Advance(TimeSpan.FromMilliseconds(1));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Syncing");
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Checking synchronization folder...");
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Published");

            // Manual SyncNow spins immediately (0ms elapsed).
            observer.Hold("snapshot.local-read");
            try
            {
                WpfTestHost.Click(window.OpenSettingsButton);
                WpfTestHost.Click(window.SyncNowButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Checking synchronization folder...");
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () => !model.IsSynchronizing && window.SyncNowButton.IsEnabled);
            WpfTestHost.Click(window.OpenSettingsButton);

            // Manual SynchronizeAsync joining an in-flight automatic Checking promotes immediately (before 1s grace).
            observer.Hold("snapshot.local-read");
            Task<bool>? promotedSync = null;
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.IsSynchronizing && model.Synchronization.Phase == WorkspaceSynchronizationPhase.Checking);
                host.SyncClock.Advance(TimeSpan.FromMilliseconds(300));
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Published",
                    "Published to synchronization folder (delivery to other computers depends on your sync provider)");

                promotedSync = model.SynchronizeAsync();
                await WpfTestHost.WaitUntilAsync(window, () =>
                    AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Syncing");
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Checking synchronization folder...");
            }
            finally { observer.Release(); }
            Assert.True(await promotedSync!.WaitAsync(WpfTestHost.DefaultTimeout));
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Published");

            // Non-diverged sync error keeps Save=Saved while Sync=Warning.
            Directory.Delete(syncFolder, recursive: true);
            File.WriteAllText(syncFolder, "blocking sync folder");
            try
            {
                Assert.False(model.SyncNow());
                await WpfTestHost.WaitUntilAsync(window, () =>
                    AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Warning");
                AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Warning",
                    "Synchronization failed — local edits still save. Open Settings for details.");
            }
            finally
            {
                File.Delete(syncFolder);
                Directory.CreateDirectory(syncFolder);
                Assert.True(model.SyncNow());
                await WpfTestHost.WaitUntilAsync(window, () =>
                    AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Published");
            }

            // Diverged Workspace keeps Save=Saved while Sync=Warning; resolving transitions Sync to WaitingToPublish.
            var peerWorkspace = Path.Combine(host.Root, "peer");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(peer.OpenWorkspace(peerWorkspace));
                Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
                Assert.True(peer.SyncNow());
                Assert.True(model.EditFavorite("avery@example.com", true));
                Assert.True(peer.EditFavorite("casey@example.com", true));
                Assert.True(peer.SyncNow());
            }
            model.SyncNow();
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.Synchronization.Diverged &&
                AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Warning");
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            AssertSyncGlyph(window.WorkspaceSyncStatus, "Warning",
                "Workspace versions diverged — edits paused. Review versions in Settings.");
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Visible, window.NoticeReviewVersionsButton.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DismissNoticeButton.Visibility);

            var review = model.GetWorkspaceVersionReview()!;
            Assert.True(model.ChooseWorkspaceVersion(review.Id, review.Versions.First(v => v.IsLocal).Revision));
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.Synchronization.Diverged &&
                AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "WaitingToPublish");
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
            AssertSyncGlyph(window.WorkspaceSyncStatus, "WaitingToPublish",
                "Saved locally — waiting to publish to synchronization folder");

            // Publish resolved version so an empty SQLite Workspace can exercise held Join and spinner stop/reset on hide.
            Assert.True(model.SyncNow());
            await WpfTestHost.WaitUntilAsync(window, () =>
                !model.IsSynchronizing && AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus) == "Published");

            var emptyWorkspace = Path.Combine(host.Root, "empty-join");
            Directory.CreateDirectory(emptyWorkspace);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, emptyWorkspace);
            Assert.Empty(model.People);
            AssertSyncGlyph(window.WorkspaceSyncStatus, "NotConfigured",
                "No synchronization folder configured — changes stay on this computer only");

            choices.Enqueue(syncFolder);
            if (window.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(window.OpenSettingsButton);
            observer.Hold("local-sqlite-read-snapshot");
            try
            {
                WpfTestHost.Click(window.JoinSynchronizationFolderButton);
                await observer.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();
                AssertSyncGlyph(window.WorkspaceSyncStatus, "Syncing", "Configuring synchronization folder...");
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

                // Hiding the indicator stops and resets its spinner animation.
                window.WorkspaceSyncStatus.Visibility = Visibility.Collapsed;
                var spinnerRotation = Assert.IsType<RotateTransform>(window.WorkspaceSyncStatus.FindName("SpinnerRotation"));
                Assert.False(spinnerRotation.HasAnimatedProperties);
                Assert.True(Math.Abs(spinnerRotation.Angle) <= 0.001,
                    $"Expected spinner angle reset on hide, got {spinnerRotation.Angle}.");
                window.WorkspaceSyncStatus.Visibility = Visibility.Visible;
            }
            finally { observer.Release(); }
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.Synchronization.Folder == syncFolder && window.SyncNowButton.IsEnabled);
            AssertSyncGlyph(window.WorkspaceSyncStatus, "WaitingToPublish",
                "Saved locally — waiting to publish to synchronization folder");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
        }
        finally
        {
            observer.Release();
            publisher.Release();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Read_only_validated_workspace_shows_specific_readonly_notice_and_recovers_on_retry() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("readonly-validated");
        var workspace = Path.Combine(host.Root, "workspace");
        WpfTestHost.SeedRecoveryWorkspace(workspace);

        using var external = new SqliteConnection($"Data Source={Path.Combine(workspace, "workspace.sqlite")};Pooling=False");
        external.Open();
        using var command = external.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        Assert.Equal("delete", command.ExecuteScalar() as string, ignoreCase: true);
        SqliteTransaction? reader = external.BeginTransaction(deferred: true);
        command.Transaction = reader;
        command.CommandText = "PRAGMA schema_version;";
        command.ExecuteScalar();

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            var model = WpfTestHost.ModelOf(window);
            choices.Enqueue(workspace);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.IsWorkspaceCurrent &&
                window.OpeningPanel.Visibility == Visibility.Collapsed &&
                window.OpenWorkspaceButton.IsEnabled);

            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.False(model.CanEditLocalWorkspace);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DismissNoticeButton.Visibility);
            Assert.Equal(Visibility.Visible, window.NoticeRetryButton.Visibility);
            Assert.True(window.NoticeRetryButton.IsEnabled);
            Assert.Equal(Visibility.Visible, window.OperationalDetails.Visibility);
            Assert.Contains("read-only", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Local save failed", window.NoticeSummary.Text, StringComparison.OrdinalIgnoreCase);

            var tooltip = window.WorkspaceSaveStatus.ToolTip as string ?? "";
            var helpText = UIElementAutomationPeer.CreatePeerForElement(window.WorkspaceSaveStatus)!.GetHelpText();
            Assert.Equal("Warning", AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
            Assert.Contains("read-only", tooltip, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Local save failed", tooltip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("read-only", helpText, StringComparison.OrdinalIgnoreCase);

            reader.Rollback();
            reader.Dispose();
            reader = null;
            external.Dispose();

            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && window.OperationalNotice.Visibility == Visibility.Collapsed);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");
        }
        finally
        {
            reader?.Dispose();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Startup_reveal_does_not_jump_on_vertical_viewport_shrink_or_override_manual_scroll() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("reveal-shrink");
        var workspace = Path.Combine(host.Root, "workspace");
        var records = """
            {"email":"z-context@example.com","displayName":"Z single-report ancestor","managerEmail":null},
            {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":"z-context@example.com"},
            {"email":"avery@example.com","displayName":"Avery Example","managerEmail":"morgan@example.com"},
            """ + string.Join(",", Enumerable.Range(0, 24).Select(i =>
            $$"""{"email":"context{{i:00}}@example.com","displayName":"A context {{i:00}}","managerEmail":null}"""));
        WpfTestHost.SeedWorkspace(workspace, $$"""
            {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000951",
             "observedAt":"2026-11-01T17:00:00Z","people":[{{records}}]}
            """, seed =>
        {
            var prefs = new WorkspaceSettings(Path.Combine(host.SettingsDirectory, "workspace-settings.json"));
            Assert.True(seed.EditFavorite("avery@example.com", true));
            Assert.True(prefs.OpenWorkspace(seed, workspace));
            Assert.True(prefs.SetLastView(workspace, new RememberedView("avery@example.com", null, null, null)));
        });

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            var model = WpfTestHost.ModelOf(window);
            var content = (FrameworkElement)window.Content;

            async Task LayoutAndSettleAsync(double width, double height)
            {
                WpfTestHost.Layout(window, width, height);
                await WpfTestHost.SettleAsync();
                WpfTestHost.Layout(window, width, height);
                await WpfTestHost.SettleAsync();
            }

            await LayoutAndSettleAsync(1028, 749);
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            await WpfTestHost.WaitUntilAsync(window, () => window.Email.Text == "avery@example.com");
            await LayoutAndSettleAsync(1028, 749);

            var row = WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
                .Single(item => item.DataContext is ReportingNode node && node.Person.Email == "avery@example.com");
            var headerPeer = (UIElementAutomationPeer)(UIElementAutomationPeer.CreatePeerForElement(row).GetChildren() ?? [])
                .Single(child => child.GetAutomationControlType() == AutomationControlType.Text);
            var header = (FrameworkElement)headerPeer.Owner;
            var viewport = WpfTestHost.BoundsIn(content, window.PeopleList);
            var headerBounds = WpfTestHost.BoundsIn(content, header);
            Assert.False(headerBounds.IsEmpty);
            Assert.True(headerBounds.Top >= viewport.Top && headerBounds.Bottom <= viewport.Bottom,
                $"Selected People row fell outside viewport after startup reveal: viewport={viewport}, header={headerBounds}.");

            var treeScroll = WpfTestHost.VisualDescendants(window.PeopleList).OfType<ScrollViewer>().First();
            var startupOffset = treeScroll.VerticalOffset;
            Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - startupOffset) < 1);

            // Vertical viewport shrink (matching maximize onto 1024x720 work area) must not auto-scroll or jump the tree.
            await LayoutAndSettleAsync(1024, 689);
            Assert.Equal(startupOffset, treeScroll.VerticalOffset);
            Assert.True(Math.Abs(model.PeopleNavigation.BrowseOffset - startupOffset) < 1);

            // Manual user scroll away must also remain untouched by a later shrink.
            treeScroll.ScrollToVerticalOffset(0);
            treeScroll.UpdateLayout();
            await WpfTestHost.SettleAsync();
            await LayoutAndSettleAsync(1024, 620);
            Assert.Equal(0, treeScroll.VerticalOffset);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    private sealed class UnknownCommitAfterWriteObserver(string workspace) : IWorkspaceFileObserver, IDisposable
    {
        private readonly object gate = new();
        private bool armed;
        private FileStream? readBlocker;
        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(true);

        public void Arm()
        {
            lock (gate)
            {
                Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Release.Reset();
                armed = true;
            }
        }

        public void ReleaseReadLock()
        {
            FileStream? blocker;
            lock (gate)
            {
                blocker = readBlocker;
                readBlocker = null;
            }
            blocker?.Dispose();
        }

        public void DisarmAndRelease()
        {
            FileStream? blocker;
            lock (gate)
            {
                armed = false;
                blocker = readBlocker;
                readBlocker = null;
            }
            blocker?.Dispose();
            Release.Set();
        }

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name != "local-sqlite-commit") return;
            if (phase.Kind == WorkspaceStoragePhaseKind.Begin)
            {
                TaskCompletionSource? signal;
                lock (gate)
                {
                    if (!armed) return;
                    signal = Entered;
                }
                signal.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("UnknownCommitAfterWriteObserver was not released.");
            }
            else if (phase.Kind == WorkspaceStoragePhaseKind.End)
            {
                lock (gate)
                {
                    if (!armed) return;
                    armed = false;
                    readBlocker = new FileStream(Path.Combine(workspace, "workspace.sqlite"),
                        FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                    readBlocker.Lock(0, 100);
                }
                throw new IOException("Simulated lost acknowledgment after local SQLite commit.");
            }
        }

        public void Dispose()
        {
            DisarmAndRelease();
            Release.Dispose();
        }
    }

    [Theory]
    [InlineData(NoteScope.Person, true)]
    [InlineData(NoteScope.Team, false)]
    public Task Recovered_clean_retained_note_draft_shows_non_dismissible_warning_until_retried_or_discarded(
        NoteScope scope, bool retry) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("recovered-draft");
        var workspace = Path.Combine(host.Root, "workspace");
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"97000000-0000-4000-8000-000000000008",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null}]}
            """, seed => noteId = scope == NoteScope.Person
            ? seed.CreatePersonNote("morgan@example.com", "Personal draft", "Initial body")!.Id
            : seed.CreateTeamNote("morgan@example.com", "Team draft", "Initial team body")!.Id);

        using var observer = new UnknownCommitAfterWriteObserver(workspace);
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: observer),
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");

            UserControl surface = scope == NoteScope.Person ? window.PersonNotes : window.TeamNotes;
            ((TabControl)surface.FindName("Views")).SelectedItem = surface.FindName("EditTab");
            var firstCommitted = $"Committed first {scope} generation";
            var newerRetained = $"Newer unsaved {scope} generation";

            observer.Arm();
            ((TextBox)surface.FindName("MarkdownEditor")).Text = firstCommitted;
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await observer.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            ((TextBox)surface.FindName("MarkdownEditor")).Text = newerRetained;
            observer.Release.Set();

            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSave.Phase == LocalSavePhase.Indeterminate && window.NoticeRetryButton.IsEnabled);
            observer.ReleaseReadLock();
            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSave.Phase == LocalSavePhase.Recovered && window.OpenWorkspaceButton.IsEnabled);

            var retained = model.GetRetainedNoteDraft(scope, noteId);
            Assert.NotNull(retained);
            Assert.Null(retained!.Error);
            Assert.False(retained.IsSaving);
            Assert.Equal(newerRetained, retained.Markdown);
            Assert.False(model.CanSafelyClose);

            AssertStatusControl(window.WorkspaceSaveStatus, "Warning", null, requireNonEmptyTooltip: true);
            Assert.Equal(Visibility.Visible, window.OperationalNotice.Visibility);
            Assert.Equal(Visibility.Collapsed, window.DismissNoticeButton.Visibility);
            Assert.Contains("Local saving recovered", window.NoticeSummary.Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Visible, ((TextBlock)surface.FindName("NoteStatus")).Visibility);
            Assert.True(((Button)surface.FindName("RetryButton")).IsEnabled);
            Assert.True(((Button)surface.FindName("DiscardButton")).IsEnabled);

            WpfTestHost.Click((Button)surface.FindName(retry ? "RetryButton" : "DiscardButton"));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanSafelyClose && window.WorkflowActivity.Text == "Ready");
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");

            // Post-recovery healthy unsubmitted profile edit shows Blank (not Warning) and keeps OperationalNotice collapsed.
            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Post-recovery explicit draft";
            AssertStatusControl(window.WorkspaceSaveStatus, "Blank", null);
            Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);
            WpfTestHost.Click(window.CancelProfileButton);
            AssertStatusControl(window.WorkspaceSaveStatus, "Saved", "All local changes saved");

            using var reopened = ApplicationWorkflow.CreateFileBacked();
            Assert.True(reopened.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
            var saved = scope == NoteScope.Person
                ? reopened.GetPersonNotes("morgan@example.com").Single(n => n.Id == noteId).Markdown
                : reopened.GetTeamNotes("morgan@example.com").Single(n => n.Id == noteId).Markdown;
            Assert.Equal(retry ? newerRetained : firstCommitted, saved);
        }
        finally
        {
            observer.DisarmAndRelease();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });
}
