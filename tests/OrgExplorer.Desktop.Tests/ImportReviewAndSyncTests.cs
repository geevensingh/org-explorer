using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;
using Xunit;

namespace OrgExplorer.Desktop.Tests;

[Collection("WpfSta")]
public sealed class ImportReviewAndSyncTests(WpfStaFixture sta)
{
    public class PreviewSyncBoundary : DispatchProxy
    {
        public IApplicationWorkflow Inner = null!;
        public Action? BeforePreviewImportFile;
        public Action? BeforeConfigure;
        public int SyncCompletions;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var isPreviewFile = method!.Name == nameof(IApplicationWorkflow.PreviewImportFile);
            var isSyncNow = method.Name == nameof(IApplicationWorkflow.SyncNow);
            if (isPreviewFile) BeforePreviewImportFile?.Invoke();
            if (method.Name == nameof(IApplicationWorkflow.ConfigureSynchronizationFolder)) BeforeConfigure?.Invoke();
            try
            {
                return method.Invoke(Inner, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            finally
            {
                if (isSyncNow) Interlocked.Increment(ref SyncCompletions);
            }
        }
    }

    [Fact]
    public Task Import_preview_shows_inline_validating_status_survives_same_revision_sync_and_invalidates_on_changed_revision() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-preview-sync");
        var path = Path.Combine(host.Root, "local");
        var transport = Path.Combine(host.Root, "sync");
        var holdPublish = false;
        using var publisher = new SnapshotPublicationGate(() => Volatile.Read(ref holdPublish));
        var innerStore = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        Assert.True(innerStore.OpenWorkspace(path));
        Assert.True(innerStore.ApplyImport(innerStore.PreviewImport("""
            {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com","officeNumber":"0001A"},
             {"email":"old@example.com","displayName":"Old manager","managerEmail":null}]}
            """).Id));
        Assert.True(innerStore.ConfigureSynchronizationFolder(transport));
        Assert.True(innerStore.SyncNow());

        var proxy = DispatchProxy.Create<IApplicationWorkflow, PreviewSyncBoundary>();
        var boundary = (PreviewSyncBoundary)(object)proxy;
        boundary.Inner = innerStore;

        var choices = new Queue<string?>();
        var window = host.CreateWindow(application: proxy, chooseFolder: _ => choices.Dequeue());
        var batchNumber = 10;
        string WriteBatch(string office)
        {
            var id = batchNumber++;
            var file = Path.Combine(host.Root, $"batch-{id}.json");
            File.WriteAllText(file, $$"""
                {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000{{id:000}}",
                 "observedAt":"2026-11-{{id:00}}T17:00:00Z","people":[
                 {"email":"report@example.com","officeNumber":"{{office}}"}]}
                """);
            return file;
        }

        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            // 1. Periodic sync firing BEFORE preview (completing after) on same revision keeps preview Apply enabled.
            Assert.True(model.EditFavorite("old@example.com", true));
            window.ImportPath.Text = WriteBatch("1001A");
            publisher.Reset();
            Volatile.Write(ref holdPublish, true);
            var syncBefore = Volatile.Read(ref boundary.SyncCompletions);
            try
            {
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await publisher.EnteredTask.WaitAsync(WpfTestHost.DefaultTimeout);
                WpfTestHost.Click(window.PreviewButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    window.WorkflowActivity.Text == "Ready" && window.PreviewButton.IsEnabled);
            }
            finally
            {
                Volatile.Write(ref holdPublish, false);
                publisher.Release();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                Volatile.Read(ref boundary.SyncCompletions) > syncBefore && !model.IsSynchronizing);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);
            Assert.True(window.ApplyButton.IsEnabled);
            Assert.Equal(Visibility.Visible, window.ImportImpactText.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ImportDiagnostics.Visibility);

            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.PreviewButton.IsEnabled && !window.ApplyButton.IsEnabled);

            // 2. While validating preview, WorkspaceSaveStatus spins and polite-live ImportPreviewStatus is visible;
            // periodic sync DURING preview preserves valid Apply.
            Assert.True(model.EditFavorite("old@example.com", false));
            window.ImportPath.Text = WriteBatch("1002A");
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var gateRelease = new ManualResetEventSlim();
            boundary.BeforePreviewImportFile = () =>
            {
                gateEntered.TrySetResult();
                if (!gateRelease.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("BeforePreviewImportFile gate was not released.");
            };
            try
            {
                WpfTestHost.Click(window.PreviewButton);
                await gateEntered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
                await WpfTestHost.SettleAsync();

                Assert.Equal("Saving", AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
                Assert.Equal("Validating Import preview...", window.WorkspaceSaveStatus.ToolTip as string);
                Assert.Equal(Visibility.Visible, window.ImportPreviewStatus.Visibility);
                Assert.Equal("Validating Import preview...", window.ImportPreviewStatus.Text);
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(window.ImportPreviewStatus));
                Assert.Equal(Visibility.Collapsed, window.OperationalNotice.Visibility);

                var syncDuring = Volatile.Read(ref boundary.SyncCompletions);
                host.SyncClock.Advance(TimeSpan.FromSeconds(60));
                await WpfTestHost.WaitUntilAsync(window, () =>
                    Volatile.Read(ref boundary.SyncCompletions) > syncDuring && !model.IsSynchronizing);
            }
            finally
            {
                boundary.BeforePreviewImportFile = null;
                gateRelease.Set();
            }
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.ApplyButton.IsEnabled);
            Assert.Equal("Saved", AutomationProperties.GetItemStatus(window.WorkspaceSaveStatus));
            Assert.Equal(Visibility.Collapsed, window.ImportPreviewStatus.Visibility);
            Assert.Equal("", window.ImportPreviewStatus.Text);

            // 3. External SQLite commit + periodic sync changes revision and invalidates stale preview cleanly.
            using (var external = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(external.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.True(external.ApplyImport(external.PreviewImport("""
                    {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000099",
                     "observedAt":"2026-11-25T17:00:00Z","people":[
                     {"email":"external@example.com","displayName":"External Person","managerEmail":null}]}
                    """).Id));
            }
            var syncInvalid = Volatile.Read(ref boundary.SyncCompletions);
            host.SyncClock.Advance(TimeSpan.FromSeconds(60));
            await WpfTestHost.WaitUntilAsync(window, () =>
                Volatile.Read(ref boundary.SyncCompletions) > syncInvalid && !model.IsSynchronizing);
            await WpfTestHost.SettleAsync(DispatcherPriority.ContextIdle);

            Assert.False(window.ApplyButton.IsEnabled);
            Assert.True(window.PreviewButton.IsEnabled);
            Assert.Equal(Visibility.Collapsed, window.ImportImpactText.Visibility);
            Assert.Equal(Visibility.Visible, window.ImportDiagnostics.Visibility);
            Assert.Contains("Preview again", window.ImportDiagnostics.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(window.ImportDiagnostics.Text, AutomationProperties.GetName(window.ImportDiagnostics));

            // 4. Adaptive compact Import disclosure renders cleanly at 700x500 without mutating bytes, and missing file shows ImportDiagnostics.
            var beforeBytes = WorkspaceFixtures.Bytes(path);
            var adaptiveFile = Path.Combine(host.Root, "adaptive.json");
            File.WriteAllText(adaptiveFile, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                batchId = Guid.NewGuid(),
                observedAt = "2026-11-26T17:00:00Z",
                people = new object[]
                {
                    new { email = "report@example.com", officeBuilding = new string('W', 140) + " complete end" },
                    new { email = "new.person@example.com", displayName = "New Person", managerEmail = (string?)null }
                }
            }));
            window.ImportPath.Text = adaptiveFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            WpfTestHost.Layout(window, 700, 500);
            Assert.True(window.PreviewText.Items.Count >= 2);
            WpfTestHost.AssertWorkspaceBytesUnchanged(path, beforeBytes);

            window.ImportPath.Text = Path.Combine(host.Root, "does-not-exist.json");
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.WorkflowActivity.Text == "Ready" && window.ImportDiagnostics.Visibility == Visibility.Visible);
            Assert.False(window.ApplyButton.IsEnabled);
        }
        finally
        {
            Volatile.Write(ref holdPublish, false);
            publisher.Release();
            boundary.BeforePreviewImportFile = null;
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Import_recovery_admission_allows_retrying_own_failed_import_while_independent_invalid_note_still_blocks() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("import-recovery");
        var path = Path.Combine(host.Root, "local");
        Guid noteId = Guid.Empty;
        WpfTestHost.SeedWorkspace(path, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000109",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null,"jobTitle":"Original title"}]}
            """, seed => noteId = seed.CreatePersonNote("owner@example.com", "Independent note", "Original writing")!.Id);

        var importFile = Path.Combine(host.Root, "retry.json");
        File.WriteAllText(importFile, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000110",
             "observedAt":"2026-11-02T17:00:00Z","people":[
             {"email":"owner@example.com","jobTitle":"Reviewed retry title"}]}
            """);

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue(), noteAutosaveClock: host.NoteAutosaveClock);
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, path);
            var model = WpfTestHost.ModelOf(window);
            void BackToPeople() => WpfTestHost.Click(
                WpfTestHost.LogicalDescendants(window.ImportPanel).OfType<Button>()
                    .Single(b => AutomationProperties.GetAutomationId(b) == "BackToPeople"));

            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            window.ImportPath.Text = importFile;
            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            var revision = model.Synchronization.LocalRevision;

            using (WorkspaceFixtures.LockLocalStore(path))
            {
                WpfTestHost.Click(window.ApplyButton);
                await WpfTestHost.WaitUntilAsync(window, () =>
                    model.HasFailedImport && model.LocalSave.Phase == LocalSavePhase.Failed &&
                    window.OpenWorkspaceButton.IsEnabled);
                BackToPeople();
            }

            WpfTestHost.Click(window.NoticeRetryButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.CanEditLocalWorkspace && model.CanEnterImport && window.OpenWorkspaceButton.IsEnabled);
            var error = model.LocalSaveError;
            Assert.NotNull(error);
            Assert.True(model.HasFailedImport);
            Assert.False(model.CanSafelyClose);

            // Re-entering Import with its own retained failure succeeds; preview does not clear error or mutate; Apply succeeds.
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.True(model.IsImportOpen);
            Assert.Equal(error, model.LocalSaveError);

            WpfTestHost.Click(window.PreviewButton);
            await WpfTestHost.WaitUntilAsync(window, () => window.ApplyButton.IsEnabled);
            Assert.Equal(error, model.LocalSaveError);
            Assert.Equal(revision, model.Synchronization.LocalRevision);

            WpfTestHost.Click(window.ApplyButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.LocalSaveError is null && !model.HasFailedImport && model.CanSafelyClose);
            BackToPeople();

            using (var reopened = ApplicationWorkflow.CreateFileBacked())
            {
                Assert.True(reopened.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly));
                Assert.Equal("Reviewed retry title", reopened.GetRelationships("owner@example.com")!.Person.JobTitle);
            }

            // Independent invalid note STILL blocks Import entry.
            WpfTestHost.SelectTreePerson(window, "owner@example.com");
            window.PersonNotes.Views.SelectedItem = window.PersonNotes.EditTab;
            window.PersonNotes.NoteTitle.Text = "";
            host.NoteAutosaveClock.Advance(TimeSpan.FromMilliseconds(250));
            await WpfTestHost.WaitUntilAsync(window, () =>
                model.GetRetainedNoteDraft(NoteScope.Person, noteId)?.Error is not null);
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.OpenImportButton);
            Assert.False(model.IsImportOpen);
            Assert.False(model.CanEnterImport);
            WpfTestHost.Click(window.PersonNotes.DiscardButton);
            await WpfTestHost.WaitUntilAsync(window, () => model.CanSafelyClose);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Fact]
    public Task Incoming_snapshot_waits_for_sixty_second_cadence_and_sync_now_adopts_immediately() => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost("sync-cadence");
        var workspace = Path.Combine(host.Root, "incoming");
        var syncFolder = Path.Combine(host.Root, "sync");
        Directory.CreateDirectory(syncFolder);
        WpfTestHost.SeedWorkspace(workspace, """
            {"schemaVersion":1,"batchId":"10000000-0000-4000-8000-000000000105",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"owner@example.com","displayName":"Owner","managerEmail":null}]}
            """, seed =>
        {
            Assert.True(seed.ConfigureSynchronizationFolder(syncFolder));
            Assert.True(seed.SyncNow());
        });

        using var peer = ApplicationWorkflow.CreateFileBacked();
        Assert.True(peer.OpenWorkspace(Path.Combine(host.Root, "peer")));
        Assert.True(peer.ConfigureSynchronizationFolder(syncFolder, joinExistingWorkspace: true));
        Assert.True(peer.SyncNow());

        var choices = new Queue<string?>();
        var window = host.CreateWindow(chooseFolder: _ => choices.Dequeue());
        try
        {
            await WpfTestHost.OpenWorkspaceAsync(window, choices, workspace);
            var model = WpfTestHost.ModelOf(window);
            WpfTestHost.SelectTreePerson(window, "owner@example.com");

            Assert.True(peer.EditPreferredName("owner@example.com", "Complete incoming continuation"));
            Assert.True(peer.SyncNow());

            host.SyncClock.Advance(TimeSpan.FromSeconds(59));
            await WpfTestHost.SettleAsync();
            Assert.Equal("Owner", window.ProfileHeading.Text);
            Assert.False(model.IsSynchronizing);

            host.SyncClock.Advance(TimeSpan.FromSeconds(1));
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == "Complete incoming continuation (Owner)" && !model.IsSynchronizing);

            Assert.True(peer.EditPreferredName("owner@example.com", "Manually received continuation"));
            Assert.True(peer.SyncNow());
            WpfTestHost.Click(window.OpenSettingsButton);
            WpfTestHost.Click(window.SyncNowButton);
            await WpfTestHost.WaitUntilAsync(window, () =>
                window.ProfileHeading.Text == "Manually received continuation (Owner)" && window.SyncNowButton.IsEnabled);
        }
        finally
        {
            await WpfTestHost.CloseWindowCleanlyAsync(window);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Queued_configure_and_join_synchronization_folder_reject_replaced_workspace_without_creating_folder(bool join) => sta.RunAsync(async () =>
    {
        using var host = new WpfTestHost(join ? "sync-join-own" : "sync-cfg-own");
        var source = Path.Combine(host.Root, "cfg-src");
        var replacement = Path.Combine(host.Root, "cfg-rep");
        var blockedFolder = Path.Combine(host.Root, "cfg-dir");
        var proxy = DispatchProxy.Create<IApplicationWorkflow, PreviewSyncBoundary>();
        var boundary = (PreviewSyncBoundary)(object)proxy;
        boundary.Inner = ApplicationWorkflow.CreateFileBacked();
        var nextChoice = source;
        var cfgWindow = host.CreateWindow(application: proxy, chooseFolder: _ => nextChoice);
        try
        {
            var cfgModel = WpfTestHost.ModelOf(cfgWindow);
            if (cfgWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(cfgWindow.OpenSettingsButton);
            WpfTestHost.Click(cfgWindow.OpenWorkspaceButton);
            await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                cfgModel.IsWorkspaceCurrent && cfgWindow.OpenWorkspaceButton.IsEnabled);
            var originalId = cfgModel.Synchronization.WorkspaceId;

            if (cfgWindow.SettingsPanel.Visibility != Visibility.Visible)
                WpfTestHost.Click(cfgWindow.OpenSettingsButton);
            var triggerButton = join
                ? cfgWindow.JoinSynchronizationFolderButton
                : cfgWindow.ConfigureSynchronizationFolderButton;
            Assert.True(triggerButton.IsEnabled);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            boundary.BeforeConfigure = () =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("BeforeConfigure gate was not released.");
            };
            nextChoice = blockedFolder;
            WpfTestHost.Click(triggerButton);
            try
            {
                await entered.Task.WaitAsync(WpfTestHost.DefaultTimeout);
                nextChoice = replacement;
                WpfTestHost.Click(cfgWindow.OpenWorkspaceButton);
                await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                    cfgModel.Compatibility.WorkspacePath == replacement && cfgWindow.OpenWorkspaceButton.IsEnabled);
                Assert.NotEqual(originalId, cfgModel.Synchronization.WorkspaceId);
            }
            finally
            {
                boundary.BeforeConfigure = null;
                release.Set();
            }
            await WpfTestHost.WaitUntilAsync(cfgWindow, () =>
                cfgWindow.SyncNowButton.IsEnabled || cfgWindow.ConfigureSynchronizationFolderButton.IsEnabled);
            Assert.Equal(replacement, cfgModel.Compatibility.WorkspacePath);
            Assert.Null(cfgModel.Synchronization.Folder);
            Assert.False(Directory.Exists(blockedFolder));
            Assert.Contains("changed", cfgModel.Status, StringComparison.OrdinalIgnoreCase);

            Assert.True(cfgModel.ConfigureSynchronizationFolder(Path.Combine(host.Root, "cfg-cleanup")));
            Assert.True(cfgModel.SyncNow());
        }
        finally
        {
            boundary.BeforeConfigure = null;
            await WpfTestHost.CloseWindowCleanlyAsync(cfgWindow);
        }
    });
}
