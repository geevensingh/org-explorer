using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class WorkspaceOpeningTests(WpfStaFixture sta)
{
    private sealed class CreationGateObserver(bool holdReturn) : IWorkspaceFileObserver, IDisposable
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
            if (!Release.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("CreationGateObserver was not released.");
        }

        public void Dispose()
        {
            Release.Set();
            Release.Dispose();
        }
    }

    private sealed class OpenReadGateObserver(bool holdReturn, string? phaseName = null) : IWorkspaceFileObserver, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();

        public void Observe(WorkspaceFileEffect effect) { }

        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            var expectedPhase = phaseName ?? (holdReturn ? "local-sqlite-open" : "local-sqlite-read-snapshot");
            var expectedKind = holdReturn ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin;
            if (phase.Name != expectedPhase || phase.Kind != expectedKind) return;
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("OpenReadGateObserver was not released.");
        }

        public void Dispose()
        {
            Release.Set();
            Release.Dispose();
        }
    }

    [Fact]
    public Task First_launch_shows_settings_and_pending_opening_gates_chrome_tracks_ten_second_threshold_and_redacts_diagnostics() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("open-pending");
        var firstWindow = host.CreateWindow();
        try
        {
            Assert.Equal(Visibility.Visible, firstWindow.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, firstWindow.ExplorerPanel.Visibility);
            WpfTestHost.Click(firstWindow.OpenSettingsButton);
            Assert.Equal(Visibility.Collapsed, firstWindow.SettingsPanel.Visibility);
            WpfTestHost.Click(firstWindow.OpenSettingsButton);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            Assert.Equal(Visibility.Visible, firstWindow.SettingsPanel.Visibility);
            Assert.Same(firstWindow.OpenWorkspaceButton, FocusManager.GetFocusedElement(firstWindow));
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(firstWindow);
        }

        var folder = Path.Combine(host.Root, "saved");
        WorkspaceFixtures.CopyCurrent(folder);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            Assert.True(new WorkspaceSettings(Path.Combine(host.SettingsDirectory, "workspace-settings.json")).OpenWorkspace(seed, folder));

        using var held = new OpenReadGateObserver(holdReturn: false);
        string? copied = null;
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: held),
            chooseFolder: _ => folder,
            writeClipboard: text => copied = text);
        try
        {
            var model = WpfTestHost.ModelOf(window);
            void AssertGate()
            {
                Assert.Equal(Visibility.Visible, window.OpeningPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.ExplorerChrome.Visibility);
                Assert.False(window.ExplorerChrome.IsEnabled);
                Assert.False(window.SearchQuery.IsEnabled);
                Assert.False(window.OpenSettingsButton.IsEnabled);
                Assert.False(window.OpenWorkspaceButton.IsEnabled);
                Assert.False(window.PersonNotes.IsEnabled);
                Assert.False(window.TeamNotes.IsEnabled);
                WpfTestHost.AssertInvisible(window);
            }

            AssertGate();
            Assert.Equal(Visibility.Collapsed, window.CancelWorkspaceOpeningButton.Visibility);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            WpfTestHost.Layout(window, 1024, 728);
            await held.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            AssertGate();
            await WpfTestHost.WaitUntilAsync(window, () => window.OpeningStep.Text == "Reading and validating saved data");
            Assert.False(window.OpeningDetails.IsExpanded);
            Assert.Equal(folder, window.OpeningLocation.Text);
            Assert.Equal("Checking location and format", window.OpeningCompleted.Text);

            // Deterministic 10-second slow-opening threshold via FakeTimeProvider.
            host.OpeningClock.Advance(TimeSpan.FromMilliseconds(9999));
            await WpfTestHost.WaitUntilAsync(window, () => window.OpeningElapsed.Text == "Elapsed: 9.9 seconds");
            Assert.Equal(Visibility.Collapsed, window.OpeningSlow.Visibility);

            host.OpeningClock.Advance(TimeSpan.FromMilliseconds(1));
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            Assert.Equal(Visibility.Visible, window.OpeningSlow.Visibility);

            host.OpeningClock.Advance(TimeSpan.FromMilliseconds(101));
            await WpfTestHost.WaitUntilAsync(window, () => window.OpeningElapsed.Text == "Elapsed: 10.1 seconds");
            Assert.Equal(WorkspaceOpeningOutcome.Opening, model.Opening!.Outcome);

            // Privacy-preserving diagnostics copy & focus retention.
            window.OpeningDetails.IsExpanded = true;
            WpfTestHost.Click(window.CopyOpeningDiagnosticsButton);
            Assert.NotNull(copied);
            Assert.Contains("Reading and validating saved data", copied, StringComparison.Ordinal);
            Assert.Contains(folder, copied, StringComparison.Ordinal);
            Assert.DoesNotContain("casey@example.com", copied, StringComparison.Ordinal);
            Assert.DoesNotContain("Ancestor team", copied, StringComparison.Ordinal);
            Assert.Same(window.CopyOpeningDiagnosticsButton, FocusManager.GetFocusedElement(window));

            held.Release.Set();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.True(model.IsWorkspaceCurrent);
            Assert.Equal("casey@example.com", model.PeopleNavigation.SelectedEmail);
            Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
            Assert.Equal(folder, AutomationProperties.GetHelpText(window.WorkspaceChrome));
        }
        finally
        {
            held.Release.Set();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Opening_cancellation_handles_early_cancel_late_completion_and_guarded_exit(bool holdReturn) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("open-cancel");
        var folder = Path.Combine(host.Root, "saved");
        WorkspaceFixtures.CopyCurrent(folder);
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            Assert.True(new WorkspaceSettings(prefsPath).OpenWorkspace(seed, folder));
        var originalPrefs = File.ReadAllBytes(prefsPath);

        using var held = new OpenReadGateObserver(holdReturn);
        var window = host.CreateWindow(application: ApplicationWorkflow.CreateFileBacked(fileObserver: held));
        try
        {
            var model = WpfTestHost.ModelOf(window);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await held.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(window, () => window.CancelWorkspaceOpeningButton.IsEnabled);
            var attemptId = model.Opening!.AttemptId;

            WpfTestHost.Click(window.CancelWorkspaceOpeningButton);
            Assert.Equal("Cancelling...", window.OpeningHeading.Text);
            Assert.Contains("stop safely", window.OpeningSafeStop.Text, StringComparison.Ordinal);
            Assert.False(window.CancelWorkspaceOpeningButton.IsEnabled);
            Assert.True(window.CopyOpeningDiagnosticsButton.IsEnabled);
            Assert.Equal(Visibility.Collapsed, window.ExplorerChrome.Visibility);

            // Duplicate Cancel is ignored and Close during cancellation opens guarded ExitDecision.
            WpfTestHost.Click(window.CancelWorkspaceOpeningButton);
            Assert.Equal(attemptId, model.Opening.AttemptId);
            window.Close();
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);
            Assert.Equal(Visibility.Visible, window.OpeningPanel.Visibility);
            WpfTestHost.Click(window.CancelExitButton);

            held.Release.Set();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");

            if (holdReturn)
            {
                Assert.True(model.IsWorkspaceCurrent);
                Assert.Equal(WorkspaceOpeningOutcome.Ready, model.Opening.Outcome);
                Assert.True(model.Opening.CancellationRequested);
                Assert.Equal(Visibility.Visible, window.ExplorerPanel.Visibility);
                Assert.False(model.CancelWorkspaceOpening(attemptId));
                return;
            }

            Assert.Equal(WorkspaceOpeningOutcome.Cancelled, model.Opening.Outcome);
            Assert.False(model.IsWorkspaceCurrent);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.Contains("Opening cancelled", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
            Assert.Contains(folder, window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Collapsed, window.WorkspaceOpeningFailureDetails.Visibility);
            Assert.Equal("Open again", window.RetryStartupWorkspaceButton.Content);
            Assert.Equal(originalPrefs, File.ReadAllBytes(prefsPath));

            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            Assert.Same(window.RetryStartupWorkspaceButton, FocusManager.GetFocusedElement(window));

            WpfTestHost.Click(window.RetryStartupWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.True(model.IsWorkspaceCurrent);
            Assert.Equal(WorkspaceOpeningOutcome.Ready, model.Opening.Outcome);
            Assert.NotEqual(attemptId, model.Opening.AttemptId);
            Assert.Equal(WorkspaceOpenMode.ExistingOnly, model.Opening.Mode);
        }
        finally
        {
            held.Release.Set();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task Creation_cancellation_retains_committed_workspace_or_reports_actual_failure(bool holdReturn, bool failCreation) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("create-cancel");
        var saved = Path.Combine(host.Root, "remembered");
        WorkspaceFixtures.CopyCurrent(saved);
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            Assert.True(new WorkspaceSettings(prefsPath).OpenWorkspace(seed, saved));
        var originalPrefs = File.ReadAllBytes(prefsPath);

        using var held = new CreationGateObserver(holdReturn);
        var window = host.CreateWindow(application: ApplicationWorkflow.CreateFileBacked(fileObserver: held));
        FileStream? blocker = null;
        try
        {
            var model = WpfTestHost.ModelOf(window);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.CreateLocalSqliteWorkspaceButton);
            await held.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(window, () => window.CancelWorkspaceOpeningButton.IsEnabled);

            var attempt = model.Opening!;
            var folder = attempt.Path;
            Assert.StartsWith(Path.Combine(host.SettingsDirectory, "LocalWorkspaces") + Path.DirectorySeparatorChar, folder, StringComparison.Ordinal);

            WpfTestHost.Click(window.CancelWorkspaceOpeningButton);
            Assert.Equal("Cancelling...", window.OpeningHeading.Text);
            Assert.False(window.CancelWorkspaceOpeningButton.IsEnabled);
            Assert.False(window.CreateLocalSqliteWorkspaceButton.IsEnabled);
            if (failCreation)
                blocker = new FileStream(Path.Combine(folder, "workspace.sqlite"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

            held.Release.Set();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");

            if (failCreation)
            {
                Assert.Equal(WorkspaceOpeningOutcome.Failed, model.Opening!.Outcome);
                Assert.False(model.Opening.CreatedWorkspace);
                Assert.Contains("Failed step: Creating local Workspace", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("Workspace was created", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
                Assert.Equal(Visibility.Visible, window.WorkspaceOpeningFailureDetails.Visibility);
                Assert.Equal("Retry", window.RetryStartupWorkspaceButton.Content);
                Assert.Equal(originalPrefs, File.ReadAllBytes(prefsPath));
                return;
            }

            using (var independent = ApplicationWorkflow.CreateFileBacked())
                Assert.True(independent.OpenWorkspace(folder, WorkspaceOpenMode.ExistingOnly) && independent.People.Count == 0);

            if (holdReturn)
            {
                Assert.True(model.IsWorkspaceCurrent);
                Assert.Equal(WorkspaceOpeningOutcome.Ready, model.Opening!.Outcome);
                Assert.True(model.Opening.CreatedWorkspace);
                Assert.Equal(folder, new WorkspaceSettings(prefsPath).LastWorkspacePath);
            }
            else
            {
                Assert.Equal(WorkspaceOpeningOutcome.Cancelled, model.Opening!.Outcome);
                Assert.True(model.Opening.CreatedWorkspace);
                Assert.Contains("Workspace was created", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
                Assert.Equal("Open again", window.RetryStartupWorkspaceButton.Content);
                Assert.Equal(originalPrefs, File.ReadAllBytes(prefsPath));
                WpfTestHost.Click(window.RetryStartupWorkspaceButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
                Assert.True(model.IsWorkspaceCurrent);
                Assert.Equal(WorkspaceOpenMode.ExistingOnly, model.Opening!.Mode);
            }
        }
        finally
        {
            held.Release.Set();
            blocker?.Dispose();
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Opening_recovery_handles_missing_folder_invalid_manual_open_preflight_retry_and_wal_failure() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("open-recovery");
        var saved = Path.Combine(host.Root, "remembered");
        var moved = Path.Combine(host.Root, "moved");
        var broken = Path.Combine(host.Root, "broken");
        WorkspaceFixtures.CopyCurrent(saved);
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "local-workspace.format"), "OrgExplorer local SQLite Workspace");
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            Assert.True(new WorkspaceSettings(prefsPath).OpenWorkspace(seed, saved));
        Directory.Move(saved, moved);

        var choices = new Queue<string?>([null, saved, broken]);
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            var model = WpfTestHost.ModelOf(window);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");

            // Missing startup folder fails ExistingOnly without recreating it.
            Assert.Equal(WorkspaceOpeningOutcome.Failed, model.Opening!.Outcome);
            Assert.Contains("Checking location and format", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.False(Directory.Exists(saved));

            // Cancelled picker retains failure; Retry starts a fresh ExistingOnly attempt.
            var failedAttempt = model.Opening.AttemptId;
            var notice = window.WorkspaceStartupStatus.Text;
            WpfTestHost.Click(window.ChooseAnotherWorkspaceButton);
            Assert.Equal(notice, window.WorkspaceStartupStatus.Text);
            WpfTestHost.Click(window.RetryStartupWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.NotEqual(failedAttempt, model.Opening.AttemptId);
            Assert.False(Directory.Exists(saved));

            // Restoring folder and choosing it recovers normal browsing.
            Directory.Move(moved, saved);
            WpfTestHost.Click(window.ChooseAnotherWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.True(model.IsWorkspaceCurrent);
            Assert.Equal(Visibility.Collapsed, window.WorkspaceStartupPanel.Visibility);

            // Manual open of broken folder fails then recovers on Retry after deleting invalid format file.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.Equal(WorkspaceOpeningOutcome.Failed, model.Opening.Outcome);
            Assert.Contains("Reading and validating saved data", window.WorkspaceStartupStatus.Text, StringComparison.Ordinal);
            File.Delete(Path.Combine(broken, "local-workspace.format"));
            WpfTestHost.Click(window.RetryStartupWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.OpeningPanel.Visibility == Visibility.Collapsed && window.WorkflowActivity.Text == "Ready");
            Assert.True(model.IsWorkspaceCurrent);
            Assert.Equal(WorkspaceOpenMode.OpenOrCreate, model.Opening.Mode);

            // Preflight failure after closing Settings collapses Explorer & WorkspaceSurface on NoticeRetryButton.
            choices.Enqueue(Path.Combine(AppContext.BaseDirectory, "inside-install-preflight"));
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenWorkspaceButton);
            WpfTestHost.Click(window.OpenSettingsButton);
            Assert.Equal(Visibility.Collapsed, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Visible, window.NoticeRetryButton.Visibility);
            WpfTestHost.Click(window.NoticeRetryButton);
            Assert.Equal(Visibility.Visible, window.SettingsPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ExplorerPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.WorkspaceSurface.Visibility);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Cancelled WAL setup failure recovers cleanly on Settings Retry on the same MainWindow.
        var walSettings = Path.Combine(host.Root, "wal-settings");
        host.UseSettingsDirectory(walSettings);
        var walFolder = Path.Combine(host.Root, "wal-workspace");
        WorkspaceFixtures.CopyCurrent(walFolder);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
            Assert.True(new WorkspaceSettings(Path.Combine(walSettings, "workspace-settings.json")).OpenWorkspace(seed, walFolder));

        string currentRevision;
        using (var prep = new SqliteConnection($"Data Source={Path.Combine(walFolder, "workspace.sqlite")};Pooling=False"))
        {
            prep.Open();
            using var cmd = prep.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=DELETE;";
            Assert.Equal("delete", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT revision FROM workspace WHERE singleton=1;";
            currentRevision = (string)cmd.ExecuteScalar()!;
        }
        for (var i = 0; i < 2; i++)
        {
            var id = Guid.NewGuid();
            File.WriteAllText(Path.Combine(walFolder, $"local-write-{id:N}.json"),
                JsonSerializer.Serialize(new { format = 1, id, baseRevision = currentRevision, nextRevision = Guid.NewGuid().ToString("D") }));
        }

        using var walGate = new OpenReadGateObserver(holdReturn: false, phaseName: "local-write-reconcile");
        using var blockerConn = new SqliteConnection($"Data Source={Path.Combine(walFolder, "workspace.sqlite")};Pooling=False");
        blockerConn.Open();
        SqliteTransaction? blockerTx = blockerConn.BeginTransaction(deferred: true);
        using (var cmd = blockerConn.CreateCommand())
        {
            cmd.Transaction = blockerTx;
            cmd.CommandText = "SELECT revision FROM workspace;";
            Assert.Equal(currentRevision, cmd.ExecuteScalar());
        }

        var walWindow = host.CreateWindow(application: ApplicationWorkflow.CreateFileBacked(fileObserver: walGate));
        try
        {
            var walModel = WpfTestHost.ModelOf(walWindow);
            walWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await walGate.Entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            await WpfTestHost.WaitUntilAsync(walWindow, () => walWindow.CancelWorkspaceOpeningButton.IsEnabled);
            WpfTestHost.Click(walWindow.CancelWorkspaceOpeningButton);
            walGate.Release.Set();
            await WpfTestHost.WaitUntilAsync(walWindow, () =>
                walWindow.OpeningPanel.Visibility == Visibility.Collapsed && walWindow.WorkflowActivity.Text == "Ready");
            Assert.Equal(WorkspaceOpeningOutcome.Failed, walModel.Opening?.Outcome);
            Assert.Null(walModel.LocalSaveError);
            Assert.True(walModel.CanSafelyClose);

            blockerTx.Dispose();
            blockerTx = null;
            blockerConn.Dispose();

            WpfTestHost.Click(walWindow.RetryStartupWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(walWindow, () =>
                walWindow.OpeningPanel.Visibility == Visibility.Collapsed && walWindow.WorkflowActivity.Text == "Ready");
            Assert.True(walModel.IsWorkspaceCurrent);
            Assert.True(walModel.CanEditLocalWorkspace);
            Assert.Equal(WorkspaceOpeningOutcome.Ready, walModel.Opening?.Outcome);
            Assert.Equal(Visibility.Visible, walWindow.ExplorerPanel.Visibility);
        }
        finally
        {
            walGate.Release.Set();
            blockerTx?.Dispose();
            await WpfTestHost.CloseWindowCleanlyAsync(walWindow);
        }
    });

    [Fact]
    public Task Remembered_exact_team_note_and_subsequent_person_restore_cleanly_across_reopen_with_periodic_sync_tick() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("rich-restoration");
        var workspace = Path.Combine(host.Root, "workspace");
        var transport = Path.Combine(host.Root, "transport");
        Directory.CreateDirectory(transport);
        Guid noteId = Guid.Empty;
        var prefsPath = Path.Combine(host.SettingsDirectory, "workspace-settings.json");

        WpfTestHost.SeedRecoveryWorkspace(workspace);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(workspace, WorkspaceOpenMode.ExistingOnly));
            noteId = seed.CreateTeamNote("morgan@example.com", "Remembered context", "Exact saved context")!.Id;
            Assert.True(seed.ConfigureSynchronizationFolder(transport));
            Assert.True(seed.SyncNow());
            var prefs = new WorkspaceSettings(prefsPath);
            Assert.True(prefs.OpenWorkspace(seed, workspace, WorkspaceOpenMode.ExistingOnly));
            Assert.True(prefs.SetLastView(workspace, new("morgan@example.com", SearchSource.OwnedTeamNote, noteId, "morgan@example.com")));
        }

        // First reopen restores Morgan + exact saved Team note in Read mode, fires 60s periodic read, then selects Avery.
        var localReads = 0;
        var readObserver = new LocalReadCounter(() => Interlocked.Increment(ref localReads));
        var firstWindow = host.CreateWindow(application: ApplicationWorkflow.CreateFileBacked(fileObserver: readObserver));
        try
        {
            var model = WpfTestHost.ModelOf(firstWindow);
            firstWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(firstWindow, () =>
                model.IsWorkspaceCurrent && AutomationProperties.GetItemStatus(firstWindow) == "Ready" &&
                firstWindow.OpenWorkspaceButton.IsEnabled);

            Assert.Equal("morgan@example.com", firstWindow.Email.Text);
            Assert.Equal(noteId, model.TeamNotesView.SelectedNote?.Id);
            Assert.Equal("Exact saved context", model.TeamNotesView.SelectedNote?.Markdown);
            Assert.False(model.TeamNotesView.IsEditing);
            Assert.Equal(Visibility.Collapsed, firstWindow.OperationalNotice.Visibility);

            var before = Volatile.Read(ref localReads);
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(firstWindow, () =>
                Volatile.Read(ref localReads) > before && !model.IsSynchronizing && firstWindow.SyncNowButton.IsEnabled);

            WpfTestHost.SelectTreePerson(firstWindow, "avery@example.com");
            await WpfTestHost.WaitUntilAsync(firstWindow, () =>
                firstWindow.Email.Text == "avery@example.com" &&
                new WorkspaceSettings(prefsPath).GetLastView(workspace)?.PersonEmail == "avery@example.com");
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(firstWindow); }

        // Second reopen restores Avery cleanly.
        var secondWindow = host.CreateWindow();
        try
        {
            var model = WpfTestHost.ModelOf(secondWindow);
            secondWindow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            await WpfTestHost.WaitUntilAsync(secondWindow, () =>
                model.IsWorkspaceCurrent && AutomationProperties.GetItemStatus(secondWindow) == "Ready");
            Assert.Equal("avery@example.com", secondWindow.Email.Text);
        }
        finally { await WpfTestHost.CloseWindowCleanlyAsync(secondWindow); }
    });

    private sealed class LocalReadCounter(Action onLocalRead) : IWorkspaceFileObserver
    {
        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Name == "snapshot.local-read" && phase.Kind == WorkspaceStoragePhaseKind.Begin)
                onLocalRead();
        }
    }
}
