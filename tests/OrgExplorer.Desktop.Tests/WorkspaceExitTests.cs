using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using OrgExplorer.Workflow.Updates;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class WorkspaceExitTests(WpfStaFixture sta)
{
    public class SyncWorkflowProxy : DispatchProxy
    {
        public IApplicationWorkflow Inner = null!;
        public Action? BeforeConfigure;
        public Action? BeforeSync;
        public Action? AfterExitVerification;
        public bool CallerOwnsLifetime;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == nameof(IDisposable.Dispose) && CallerOwnsLifetime) return null;
            if (method.Name == nameof(IApplicationWorkflow.ConfigureSynchronizationFolder)) BeforeConfigure?.Invoke();
            if (method.Name == nameof(IApplicationWorkflow.SyncNow)) BeforeSync?.Invoke();
            try
            {
                var result = method.Invoke(Inner, arguments);
                if (method.Name == nameof(IApplicationWorkflow.VerifyExitPublication) && result is true)
                    AfterExitVerification?.Invoke();
                return result;
            }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }
    }

    private sealed class ClosePublicationObserver : IWorkspaceFileObserver
    {
        public int PublicationReads;
        public int ValidationWrites;

        public void Observe(WorkspaceFileEffect effect) { }
        public void ObservePhase(WorkspaceStoragePhase phase)
        {
            if (phase.Kind != WorkspaceStoragePhaseKind.Begin) return;
            if (phase.Name == "exit.publication-read") Interlocked.Increment(ref PublicationReads);
            if (phase.Name == "snapshot.validate-write") Interlocked.Increment(ref ValidationWrites);
        }
    }

    [Fact]
    public Task Normal_exit_exposes_nonmodal_decision_preserves_exact_draft_on_cancel_and_publishes_latest_on_close() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-normal");
        var path = Path.Combine(host.Root, "local");
        var syncFolder = Path.Combine(host.Root, "sync");
        WpfTestHost.SeedRecoveryWorkspace(path);
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        }

        var holdExport = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdExport));
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(filePublisher: publisher),
            chooseFolder: _ => choices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");

            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Unsubmitted exit department";
            var draft = model.ProfileEdit;
            var selection = model.PeopleNavigation;

            Assert.Equal("ExitDecision", UIElementAutomationPeer.CreatePeerForElement(window.ExitDecision)?.GetAutomationId());
            window.Close();
            Assert.False(closed);
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);

            WpfTestHost.Click(window.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ExitDecision.Visibility == Visibility.Collapsed);
            Assert.False(closed);
            Assert.Equal(draft, model.ProfileEdit);
            Assert.Equal(selection, model.PeopleNavigation);
            Assert.Equal("Unsubmitted exit department", window.Department.Text);
            WpfTestHost.Click(window.CancelProfileButton);

            // Repeated close requests share one intent; Cancel invalidates an in-flight older export.
            WpfTestHost.Click(window.TeamNotes.NewButton);
            window.TeamNotes.MarkdownEditor.Text = "Before held exit publication";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);

            publisher.Reset();
            Volatile.Write(ref holdExport, true);
            window.Close();
            await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
            window.Close();
            WpfTestHost.Click(window.CancelExitButton);
            window.TeamNotes.MarkdownEditor.Text = "Newer writing after canceled exit";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);

            Volatile.Write(ref holdExport, false);
            publisher.Release();
            await WpfTestHost.WaitUntilAsync(window, () => !model.IsSynchronizing);
            Assert.False(closed);
            Assert.Equal(Visibility.Collapsed, window.ExitDecision.Visibility);
            Assert.True(model.Synchronization.HasUnpublishedChanges);
            Assert.Equal("Newer writing after canceled exit", window.TeamNotes.MarkdownEditor.Text);

            window.Close();
            await WpfTestHost.WaitUntilAsync(window, () => closed);
        }
        finally
        {
            Volatile.Write(ref holdExport, false);
            publisher.Release();
            if (!closed) await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
        Assert.Null(reopened.GetRelationships("morgan@example.com")!.Person.Department);
        Assert.False(reopened.Synchronization.HasUnpublishedChanges);
        Assert.Equal("Newer writing after canceled exit",
            reopened.GetTeamNotes("morgan@example.com").Single().Markdown);
    });

    [Fact]
    public Task Local_only_exit_closes_quietly_without_flashing_decision_while_explicit_draft_and_held_autosave_still_guard() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-local-only");
        var path = Path.Combine(host.Root, "local");
        WpfTestHost.SeedRecoveryWorkspace(path);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var exitDecisionShown = false;
        var visDescriptor = DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(FrameworkElement))!;
        EventHandler watchVis = (_, _) => { if (window.ExitDecision.Visibility == Visibility.Visible) exitDecisionShown = true; };
        visDescriptor.AddValueChanged(window.ExitDecision, watchVis);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            Assert.Equal("NotConfigured", AutomationProperties.GetItemStatus(window.WorkspaceSyncStatus));

            // Establish Person history and explicit profile draft; close suspends mouse history and shows local-loss wording.
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.SelectTreePerson(window, "avery@example.com");
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Unsubmitted local-only department";
            window.SearchQuery.Text = "unmatched-exit-query";

            window.Close();
            Assert.False(closed);
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);
            Assert.False(window.PersonBackButton.IsEnabled);
            Assert.False(window.PersonForwardButton.IsEnabled);
            Assert.Contains("may be lost", window.ExitRisk.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("remains on this computer", window.ExitRisk.Text, StringComparison.Ordinal);
            WpfTestHost.RaiseHistoryMouse(window.CancelExitButton, forward: false, expectedHandled: false);
            WpfTestHost.RaiseHistoryMouse(window.CancelExitButton, forward: true, expectedHandled: false);
            Assert.Equal(Visibility.Visible, window.ExitDecision.Visibility);

            WpfTestHost.Click(window.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ExitDecision.Visibility == Visibility.Collapsed);
            Assert.Equal("morgan@example.com", window.Email.Text);
            Assert.True(window.PersonBackButton.IsEnabled);
            Assert.Equal("unmatched-exit-query", window.SearchQuery.Text);
            WpfTestHost.Click(window.CancelProfileButton);

            // Clean local-only normal close succeeds without ever flashing ExitDecision.
            exitDecisionShown = false;
            window.Close();
            await WpfTestHost.WaitUntilAsync(window, () => closed);
            Assert.False(exitDecisionShown);
        }
        finally
        {
            visDescriptor.RemoveValueChanged(window.ExitDecision, watchVis);
            if (!closed) await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Local-only pending note autosave holds exit with local-loss wording, drains, then closes cleanly.
        var notePath = Path.Combine(host.Root, "local-note");
        WpfTestHost.SeedRecoveryWorkspace(notePath);
        using var commitGate = new PhaseGateObserver();
        var noteChoices = new Queue<string?>();
        var noteWindow = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate),
            chooseFolder: _ => noteChoices.Dequeue(),
            noteAutosaveClock: host.NoteAutosaveClock);
        var noteClosed = false;
        noteWindow.Closed += (_, _) => noteClosed = true;
        Guid noteId = Guid.Empty;
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(noteWindow, noteChoices, notePath);
            var noteModel = WpfTestHost.ModelOf(noteWindow);
            WpfTestHost.SelectTreePerson(noteWindow, "morgan@example.com");
            WpfTestHost.Click(noteWindow.TeamNotes.NewButton);
            noteId = noteModel.TeamNotesView.SelectedNote!.Id;
            commitGate.Hold("local-sqlite-commit");
            noteWindow.TeamNotes.NoteTitle.Text = "Local-only exit drain";
            noteWindow.TeamNotes.MarkdownEditor.Text = "Drained before local-only close";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

            noteWindow.Close();
            Assert.False(noteClosed);
            Assert.Equal(Visibility.Visible, noteWindow.ExitDecision.Visibility);
            Assert.Contains("may be lost", noteWindow.ExitRisk.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("remains on this computer", noteWindow.ExitRisk.Text, StringComparison.Ordinal);

            commitGate.Release();
            await WpfTestHost.WaitUntilAsync(noteWindow, () => noteClosed);
        }
        finally
        {
            commitGate.Release();
            if (!noteClosed) await WpfTestHost.CloseWindowCleanlyAsync(noteWindow);
        }

        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(notePath, WorkspaceOpenMode.ExistingOnly));
        Assert.Equal("Drained before local-only close",
            reopened.BeginNoteDraft(NoteScope.Team, "morgan@example.com", noteId)?.Markdown);
    });

    [Fact]
    public Task Exit_during_held_synchronization_configuration_shows_single_progress_message_without_data_loss_warning_and_publishes_on_release() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-held-config");
        var configPath = Path.Combine(host.Root, "local-only-active-config");
        var configFolder = Path.Combine(host.Root, "local-only-active-sync");
        WpfTestHost.SeedRecoveryWorkspace(configPath);

        using var configStore = ApplicationWorkflow.CreateFileBacked();
        Assert.True(configStore.OpenWorkspace(configPath, WorkspaceOpenMode.ExistingOnly));

        var proxy = DispatchProxy.Create<IApplicationWorkflow, SyncWorkflowProxy>();
        var boundary = (SyncWorkflowProxy)(object)proxy;
        boundary.Inner = configStore;
        boundary.CallerOwnsLifetime = true;

        var configEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var configRelease = new ManualResetEventSlim(false);
        boundary.BeforeConfigure = () =>
        {
            configEntered.TrySetResult();
            if (!configRelease.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Held synchronization configuration was not released.");
        };

        var configWindow = host.CreateWindow(application: proxy, chooseFolder: _ => configFolder);
        var configClosed = false;
        configWindow.Closed += (_, _) => configClosed = true;
        try
        {
            var configModel = WpfTestHost.ModelOf(configWindow);
            if (configWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(configWindow.OpenSettingsButton);
            WpfTestHost.Click(configWindow.ConfigureSynchronizationFolderButton);
            await configEntered.Task.WaitAsync(WpfTestHost.DefaultTimeout);

            Assert.Equal("Syncing", AutomationProperties.GetItemStatus(configWindow.WorkspaceSyncStatus));

            configWindow.Close();
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            host.ExitClock.Advance(TimeSpan.FromMilliseconds(150));
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            Assert.False(configClosed);
            Assert.Equal(Visibility.Visible, configWindow.ExitDecision.Visibility);
            var exitRiskText = configWindow.ExitRisk.Text;
            var configNoticeCount = exitRiskText.Split("configuration is in progress", StringSplitOptions.None).Length - 1;
            Assert.Equal(1, configNoticeCount);
            Assert.DoesNotContain("may be lost", exitRiskText, StringComparison.OrdinalIgnoreCase);

            configRelease.Set();
            await WpfTestHost.WaitUntilAsync(configWindow, () =>
                configModel.Synchronization.Folder == configFolder &&
                !configModel.IsConfiguringSynchronization &&
                configWindow.ConfigureSynchronizationFolderButton.IsEnabled);
            host.ExitClock.Advance(TimeSpan.FromMilliseconds(100));
            await WpfTestHost.WaitUntilAsync(configWindow, () => configClosed);
        }
        finally
        {
            boundary.BeforeConfigure = null;
            configRelease.Set();
            await WpfTestHost.CloseWindowCleanlyAsync(configWindow);
        }

        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(configPath, WorkspaceOpenMode.ExistingOnly));
        Assert.Equal(configFolder, reopened.Synchronization.Folder);
        Assert.False(reopened.Synchronization.HasUnpublishedChanges);
        Assert.Equal(reopened.Synchronization.LocalRevision, reopened.Synchronization.PublishedRevision);
    });

    [Theory]
    [InlineData("failed-export")]
    [InlineData("active-export")]
    [InlineData("pending-save")]
    [InlineData("stalled-save")]
    [InlineData("committed-unknown")]
    [InlineData("failed-save")]
    [InlineData("profile-saving")]
    [InlineData("divergence")]
    public Task All_eight_exit_risk_modes_surface_truthful_exit_decision_copy_without_spawning_child_processes(string mode) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-" + mode);
        var path = Path.Combine(host.Root, "local");
        var syncFolder = Path.Combine(host.Root, "sync");
        var unavailable = Path.Combine(host.Root, "unavailable");
        WpfTestHost.SeedRecoveryWorkspace(path);

        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
            if (mode == "divergence")
            {
                var incoming = Path.Combine(host.Root, "incoming");
                Directory.CreateDirectory(incoming);
                foreach (var file in Directory.GetFiles(syncFolder, "*.oesnapshot"))
                    File.Copy(file, Path.Combine(incoming, Path.GetFileName(file)));
                using var other = ApplicationWorkflow.CreateFileBacked();
                Assert.True(other.OpenWorkspace(Path.Combine(host.Root, "other")));
                Assert.True(other.ConfigureSynchronizationFolder(incoming, joinExistingWorkspace: true));
                Assert.True(other.SyncNow());
                Assert.True(other.EditPreferredName("avery@example.com", "Other complete version"));
                Assert.True(other.SyncNow());
                foreach (var file in Directory.GetFiles(incoming, "*.oesnapshot"))
                    File.Copy(file, Path.Combine(syncFolder, Path.GetFileName(file)), overwrite: true);
            }
            if (mode is "active-export" or "failed-export" or "divergence")
                Assert.True(seed.EditPreferredName("morgan@example.com", "Durable unpublished exit writing"));
        }
        if (mode == "failed-export") Directory.Move(syncFolder, unavailable);

        using var commitGate = new PhaseGateObserver();
        var holdPublish = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdPublish));
        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate, filePublisher: publisher),
            chooseFolder: _ => choices.Dequeue(),
            workflowClock: host.WorkflowClock,
            noteAutosaveClock: host.NoteAutosaveClock);
        IDisposable? storageLock = null;
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");

            switch (mode)
            {
                case "active-export":
                    publisher.Reset();
                    Volatile.Write(ref holdPublish, true);
                    break;
                case "pending-save":
                case "stalled-save":
                case "committed-unknown":
                    commitGate.Hold("local-sqlite-commit",
                        mode == "committed-unknown" ? WorkspaceStoragePhaseKind.End : WorkspaceStoragePhaseKind.Begin);
                    WpfTestHost.Click(window.TeamNotes.NewButton);
                    window.TeamNotes.NoteTitle.Text = "Exit transaction";
                    window.TeamNotes.MarkdownEditor.Text = "Exact interrupted owner writing";
                    host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
                    await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                    if (mode is "stalled-save" or "committed-unknown")
                    {
                        host.WorkflowClock.Advance(TimeSpan.FromSeconds(3));
                        await WpfTestHost.WaitUntilAsync(window, () => model.LocalSave.Phase == LocalSavePhase.Stalled);
                    }
                    break;
                case "failed-save":
                    WpfTestHost.Click(window.EditProfileButton);
                    window.Department.Text = "Unconfirmed exit department";
                    storageLock = WorkspaceFixtures.LockLocalStore(path);
                    WpfTestHost.Click(window.SaveProfileButton);
                    await WpfTestHost.WaitUntilAsync(window, () => model.LocalSave.Phase == LocalSavePhase.Failed);
                    break;
                case "profile-saving":
                    commitGate.Hold("local-sqlite-commit");
                    WpfTestHost.Click(window.EditProfileButton);
                    window.Department.Text = "Unconfirmed exit department";
                    WpfTestHost.Click(window.SaveProfileButton);
                    await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                    break;
            }

            window.Close();
            if (mode == "active-export")
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ExitDecision.Visibility == Visibility.Visible &&
                (mode != "divergence" || model.Synchronization.Diverged) &&
                (mode != "failed-export" || model.Synchronization.Error is not null));

            // Advance exit feedback timer deterministically so ExitRisk reflects latest state.
            host.ExitClock.Advance(TimeSpan.FromMilliseconds(100));
            await WpfTestHost.SettleAsync();

            var risk = window.ExitRisk.Text;
            Assert.False(string.IsNullOrWhiteSpace(risk));
            Assert.False(model.ExitStatus.CanClose);
            Assert.Equal(Visibility.Visible, window.ExitAnywayButton.Visibility);
            Assert.Equal(Visibility.Visible, window.CancelExitButton.Visibility);

            switch (mode)
            {
                case "failed-export":
                    Assert.Contains("remains on this computer", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("synchronization folder is unavailable", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.False(model.ExitStatus.HasUnsavedChanges);
                    break;
                case "active-export":
                    Assert.Contains("remains on this computer", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("in progress", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.False(model.ExitStatus.HasUnsavedChanges);
                    break;
                case "pending-save":
                case "stalled-save":
                case "committed-unknown":
                case "failed-save":
                case "profile-saving":
                    Assert.Contains("may be lost", risk, StringComparison.OrdinalIgnoreCase);
                    break;
                case "divergence":
                    Assert.True(model.Synchronization.Diverged);
                    Assert.True(model.ExitStatus.HasConflict);
                    Assert.Contains("diverg", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("conflict is unresolved", risk, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("remains on this computer", risk, StringComparison.OrdinalIgnoreCase);
                    break;
            }

            WpfTestHost.Click(window.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ExitDecision.Visibility == Visibility.Collapsed);
        }
        finally
        {
            Volatile.Write(ref holdPublish, false);
            publisher.Release();
            commitGate.Release();
            storageLock?.Dispose();
            if (Directory.Exists(unavailable) && !Directory.Exists(syncFolder))
                Directory.Move(unavailable, syncFolder);
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Exit_anyway_terminates_during_pending_update_handoff_and_held_save_and_preserves_recoverable_workspace() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-update-handoff");
        var path = Path.Combine(host.Root, "local");
        var syncFolder = Path.Combine(host.Root, "sync");
        WpfTestHost.SeedRecoveryWorkspace(path);
        Guid? initialRevision;
        using (var seed = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(seed.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
            initialRevision = seed.Synchronization.LocalRevision;
        }

        using var fixture = new SignedReleaseFixture { Package = WpfTestHost.CreateValidVelopackFullPackage("9999.0.0") };
        var trust = UpdateTrust.Parse(fixture.Configuration());
        var envelope = fixture.Sign(fixture.Manifest("9999.0.0"));
        using var commitGate = new PhaseGateObserver();
        var handoffInvoked = false;
        int? terminatedCode = null;
        var closed = false;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(
            application: ApplicationWorkflow.CreateFileBacked(fileObserver: commitGate),
            chooseFolder: _ => choices.Dequeue(),
            loadUpdateTrust: () => trust,
            createReleaseFeed: (_, _) => new SignedReleaseFixture.FixtureFeed(envelope),
            createUpdateTransport: _ => new InMemoryPackageTransport(fixture.Package),
            createUpdateRestart: _ => new DelegateUpdateRestart(() => handoffInvoked = true),
            terminateProcess: code => terminatedCode = code);
        window.Closed += (_, _) => closed = true;
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            WpfTestHost.SelectTreePerson(window, "morgan@example.com");
            WpfTestHost.Click(window.EditProfileButton);
            window.Department.Text = "Held during update handoff";

            commitGate.Hold("local-sqlite-commit");
            WpfTestHost.Click(window.SaveProfileButton);
            await commitGate.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);

            WpfTestHost.Click(window.CheckForUpdatesButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                !window.ExplorerPanel.IsEnabled && !window.OpenImportButton.IsEnabled);
            Assert.False(handoffInvoked);

            window.Close();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ExitDecision.Visibility == Visibility.Visible &&
                window.ExitRisk.Text.Contains("Update handoff is pending", StringComparison.Ordinal));
            Assert.Contains("may be lost", window.ExitRisk.Text, StringComparison.Ordinal);
            Assert.False(closed);
            Assert.Null(terminatedCode);

            // Cancel preserves the held state without terminating, then confirmed Exit anyway terminates immediately
            // while both the signed updater handoff and the held local save are still blocked.
            WpfTestHost.Click(window.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ExitDecision.Visibility == Visibility.Collapsed);
            Assert.Null(terminatedCode);
            Assert.False(closed);
            Assert.False(handoffInvoked);
            Assert.Equal("Held during update handoff", window.Department.Text);

            window.Close();
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ExitDecision.Visibility == Visibility.Visible &&
                window.ExitRisk.Text.Contains("Update handoff is pending", StringComparison.Ordinal));

            WpfTestHost.Click(window.ExitAnywayButton);
            Assert.Equal(0, terminatedCode);
            Assert.False(closed);
            Assert.False(handoffInvoked);
            Assert.True(commitGate.IsEntered && !commitGate.IsReleased);
            Assert.False(window.ExplorerPanel.IsEnabled);
            Assert.False(window.OpenImportButton.IsEnabled);
            Assert.NotEmpty(Directory.GetFiles(path, "local-write-*.json"));

            // Simulate process exit rolling back the uncommitted SQLite transaction and releasing the intent lease.
            commitGate.FailAndRelease(new IOException("Simulated process termination during Exit anyway."));
            await WpfTestHost.CloseWindowCleanlyAsync(window);
            Assert.False(handoffInvoked);
        }
        finally
        {
            if (!commitGate.IsReleased)
                commitGate.FailAndRelease(new IOException("Test teardown rollback."));
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }

        // Verify full Workspace recovery & republication from the orphaned write-intent receipt on disk.
        Assert.NotEmpty(Directory.GetFiles(path, "local-write-*.json"));
        using var reopened = ApplicationWorkflow.CreateFileBacked();
        Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly), reopened.Status);
        if (reopened.LocalSave.EditsPaused)
            Assert.True(reopened.ReconcileLocalSaves(), reopened.Status);
        Assert.Empty(Directory.GetFiles(path, "local-write-*.json"));
        Assert.Null(reopened.GetRelationships("morgan@example.com")!.Person.Department);
        Assert.Equal("Independent exact recovery writing",
            reopened.GetPersonNotes("morgan@example.com").Single().Markdown);
        Assert.Equal(initialRevision, reopened.Synchronization.LocalRevision);
        Assert.True(reopened.SyncNow(), reopened.Status);
        Assert.False(reopened.Synchronization.HasUnpublishedChanges);
        Assert.Equal(initialRevision, reopened.Synchronization.LocalRevision);
    });

    [Fact]
    public Task Close_publication_verifies_receipt_detects_sibling_commit_suppresses_periodic_sync_and_preserves_incoming_folder() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("exit-close-pub");

        // 1. Clean published close verifies receipt without re-export; sibling commit advances head and publishes latest.
        foreach (var siblingCommit in new[] { false, true })
        {
            var path = Path.Combine(host.Root, siblingCommit ? "sib" : "pub");
            var folder = path + "-sync";
            var observer = new ClosePublicationObserver();
            var store = host.Track(ApplicationWorkflow.CreateFileBacked(fileObserver: observer));
            Assert.True(store.OpenWorkspace(path));
            Assert.True(store.ApplyImport(store.PreviewImport("""
                {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000102",
                 "observedAt":"2026-11-01T17:00:00Z","people":[
                 {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
                """).Id));
            Assert.True(store.ConfigureSynchronizationFolder(folder));
            Assert.True(store.SyncNow());

            var window = host.CreateWindow(application: store);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            var model = WpfTestHost.ModelOf(window);
            var expectedRevision = model.Synchronization.LocalRevision;
            if (siblingCommit)
            {
                using var sibling = ApplicationWorkflow.CreateFileBacked();
                Assert.True(sibling.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.True(sibling.EditPreferredName("owner@example.com", "Sibling writing after cached Ready"));
                expectedRevision = sibling.Synchronization.LocalRevision;
            }

            observer.ValidationWrites = 0;
            observer.PublicationReads = 0;
            window.Close();
            await WpfTestHost.WaitUntilAsync(window, () => closed);
            Assert.True(observer.PublicationReads > 0);
            if (!siblingCommit) Assert.Equal(0, observer.ValidationWrites);

            using var receiver = ApplicationWorkflow.CreateFileBacked();
            Assert.True(receiver.OpenWorkspace(path + "-rx"));
            Assert.True(receiver.ConfigureSynchronizationFolder(folder, joinExistingWorkspace: true));
            Assert.True(receiver.SyncNow());
            Assert.Equal(expectedRevision, receiver.Synchronization.LocalRevision);
            if (siblingCommit)
                Assert.Equal("Sibling writing after cached Ready", receiver.GetRelationships("owner@example.com")!.Person.PreferredName);
        }

        // 2. Periodic synchronization stays suppressed across exit intent and restores 60s cadence on Cancel.
        var supPath = Path.Combine(host.Root, "sup");
        var supFolder = supPath + "-sync";
        var supStore = host.Track(ApplicationWorkflow.CreateFileBacked());
        Assert.True(supStore.OpenWorkspace(supPath));
        Assert.True(supStore.ApplyImport(supStore.PreviewImport("""
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000103",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """).Id));
        Assert.True(supStore.ConfigureSynchronizationFolder(supFolder));
        Assert.True(supStore.SyncNow());

        var proxy = DispatchProxy.Create<IApplicationWorkflow, SyncWorkflowProxy>();
        var boundary = (SyncWorkflowProxy)(object)proxy;
        boundary.Inner = supStore;
        boundary.CallerOwnsLifetime = true;
        var syncCalls = 0;
        boundary.BeforeSync = () => Interlocked.Increment(ref syncCalls);

        var supWindow = host.CreateWindow(application: proxy);
        var supClosed = false;
        var supClosedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        supWindow.Closed += (_, _) =>
        {
            supClosed = true;
            supClosedTcs.TrySetResult();
        };
        try
        {
            var model = WpfTestHost.ModelOf(supWindow);
            var owner = model.GetRelationships("owner@example.com")!.Person;
            model.RetainPersonTextDraft(owner, PersonTextField.PreferredName, "Draft holding exit");
            host.SyncClock.Advance(TimeSpan.FromSeconds(20));
            supWindow.Close();
            Assert.Equal(Visibility.Visible, supWindow.ExitDecision.Visibility);
            host.SyncClock.Advance(TimeSpan.FromSeconds(40));
            Assert.False(model.IsSynchronizing);
            Assert.Equal(0, Volatile.Read(ref syncCalls));
            host.SyncClock.Advance(TimeSpan.FromSeconds(15));
            Assert.Equal(0, Volatile.Read(ref syncCalls));

            WpfTestHost.Click(supWindow.CancelExitButton);
            await WpfTestHost.WaitUntilAsync(supWindow, () => supWindow.ExitDecision.Visibility == Visibility.Collapsed);
            await WpfTestHost.SettleAsync();
            model.DiscardPersonTextDraft(owner, PersonTextField.PreferredName);
            Assert.True(model.EditPreferredName("owner@example.com", "Published after cancel"));
            var latest = model.Synchronization.LocalRevision;

            host.SyncClock.Advance(TimeSpan.FromSeconds(44));
            Assert.False(model.IsSynchronizing);
            Assert.Equal(0, Volatile.Read(ref syncCalls));
            Assert.True(model.Synchronization.HasUnpublishedChanges);
            host.SyncClock.Advance(TimeSpan.FromSeconds(1));
            await WpfTestHost.WaitUntilAsync(supWindow, () =>
                !model.IsSynchronizing && !model.Synchronization.HasUnpublishedChanges);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.Equal(latest, model.Synchronization.PublishedRevision);
            Assert.Null(model.Synchronization.Error);

            // Probe both pre-PrepareForExitAsync and post-PrepareForExitAsync/pre-Close yield gaps via dispatcher barrier.
            var exitVerified = 0;
            var gapProbePosted = 0;
            var gapProbed = false;
            Exception? probeFailure = null;

            void OnOperationPosted(object? sender, DispatcherHookEventArgs e)
            {
                // ContinueExitAsync yields at DispatcherPriority.Background immediately after PrepareForExitAsync finishes
                // and before Close() runs. Posting at Input (higher than Background) deterministically intercepts that gap.
                if (Volatile.Read(ref exitVerified) == 0 ||
                    e.Operation.Priority != DispatcherPriority.Background ||
                    Interlocked.Exchange(ref gapProbePosted, 1) != 0)
                    return;
                _ = supWindow.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    try
                    {
                        if (supClosed)
                            throw new InvalidOperationException("Window closed before the post-PrepareForExitAsync yield probe ran.");
                        host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                        if (model.IsSynchronizing || Volatile.Read(ref syncCalls) != 1)
                            throw new InvalidOperationException("A 60 s periodic tick fired during the post-PrepareForExitAsync yield/close gap.");
                        gapProbed = true;
                    }
                    catch (Exception error)
                    {
                        probeFailure = error;
                    }
                });
            }

            supWindow.Dispatcher.Hooks.OperationPosted += OnOperationPosted;
            boundary.AfterExitVerification = () => Volatile.Write(ref exitVerified, 1);
            try
            {
                supWindow.Close();
                // Pre-PrepareForExitAsync yield gap check.
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                Assert.False(model.IsSynchronizing);
                Assert.Equal(1, Volatile.Read(ref syncCalls));

                await supClosedTcs.Task.WaitAsync(WpfTestHost.DefaultTimeout);
            }
            finally
            {
                supWindow.Dispatcher.Hooks.OperationPosted -= OnOperationPosted;
                boundary.AfterExitVerification = null;
            }
            if (probeFailure is not null) ExceptionDispatchInfo.Capture(probeFailure).Throw();
            Assert.Equal(1, Volatile.Read(ref exitVerified));
            Assert.True(gapProbed, "Post-PrepareForExitAsync/pre-Close dispatcher barrier probe did not execute.");
            Assert.True(supClosed);
            Assert.Equal(1, Volatile.Read(ref syncCalls));
            Assert.Null(model.Synchronization.Error);
        }
        finally
        {
            boundary.AfterExitVerification = null;
            if (!supClosed) await WpfTestHost.CloseWindowCleanlyAsync(supWindow);
        }

        // 3. Configured incoming transport survives close/reopen and adopts delivered peer continuation cleanly.
        var srcPath = Path.Combine(host.Root, "cfg-src");
        var dstPath = Path.Combine(host.Root, "cfg-dst");
        var outgoing = Path.Combine(host.Root, "cfg-out");
        var incoming = Path.Combine(host.Root, "cfg-in");
        Directory.CreateDirectory(incoming);
        using var first = ApplicationWorkflow.CreateFileBacked();
        Assert.True(first.OpenWorkspace(srcPath));
        Assert.True(first.ApplyImport(first.PreviewImport("""
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000199",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"morgan@example.com","displayName":"Morgan Example","managerEmail":null}]}
            """).Id));
        var transportNote = first.CreateTeamNote("morgan@example.com", "Exact transport note", "Original body")!;
        Assert.True(first.ConfigureSynchronizationFolder(outgoing));
        Assert.True(first.SyncNow());
        void DeliverSnapshots()
        {
            foreach (var file in Directory.GetFiles(outgoing, "*.oesnapshot"))
                File.Copy(file, Path.Combine(incoming, Path.GetFileName(file)), overwrite: true);
        }
        DeliverSnapshots();
        using (var join = ApplicationWorkflow.CreateFileBacked())
        {
            Assert.True(join.OpenWorkspace(dstPath));
            Assert.True(join.ConfigureSynchronizationFolder(incoming, joinExistingWorkspace: true));
            Assert.True(join.SyncNow());
        }

        for (var pass = 0; pass < 2; pass++)
        {
            var passChoices = new Queue<string?>();
            var passWindow = host.CreateWindow(chooseFolder: _ => passChoices.Dequeue());
            var passClosed = false;
            passWindow.Closed += (_, _) => passClosed = true;
            try
            {
                await WpfTestHost.OpenWorkspaceAsync(passWindow, passChoices, dstPath);
                var passModel = WpfTestHost.ModelOf(passWindow);
                Assert.Equal(incoming, passModel.Synchronization.Folder);
                if (pass == 1)
                {
                    WpfTestHost.Click(passWindow.OpenSettingsButton);
                    WpfTestHost.Click(passWindow.SyncNowButton);
                    await WpfTestHost.WaitUntilAsync(passWindow, () =>
                        !passModel.IsSynchronizing && passWindow.SyncNowButton.IsEnabled &&
                        passModel.Synchronization.LocalRevision == first.Synchronization.LocalRevision);
                    Assert.Equal("Delivered in original incoming",
                        passModel.GetTeamNotes("morgan@example.com").Single(n => n.Id == transportNote.Id).Markdown);
                }
                passWindow.Close();
                await WpfTestHost.WaitUntilAsync(passWindow, () => passClosed);
            }
            finally { if (!passClosed) await WpfTestHost.CloseWindowCleanlyAsync(passWindow); }

            if (pass == 0)
            {
                Assert.True(first.EditTeamNote(transportNote.Id, transportNote.Title, "Delivered in original incoming"));
                Assert.True(first.SyncNow());
                DeliverSnapshots();
            }
        }
    });

    private sealed class InMemoryPackageTransport(byte[] bytes) : IReleasePackageTransport
    {
        public Task<Stream> OpenPackageAsync(AuthorizedRelease release, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    private sealed class DelegateUpdateRestart(Action onRestart) : IUpdateRestart
    {
        public void ApplyAndRestart(AuthorizedRelease release, string packagePath, string? workspacePath) => onRestart();
    }
}
