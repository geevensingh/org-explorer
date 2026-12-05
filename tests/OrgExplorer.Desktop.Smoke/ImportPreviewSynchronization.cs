using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using OrgExplorer.TestFixtures;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    public class ImportPreviewSyncBoundary : DispatchProxy
    {
        public IApplicationWorkflow Inner = null!;
        public Action? BeforePreviewImportFile;
        public Action? AfterPreviewImportFile;
        public int SyncCompletions;

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var isPreviewFile = method!.Name == nameof(IApplicationWorkflow.PreviewImportFile);
            var isSyncNow = method.Name == nameof(IApplicationWorkflow.SyncNow);
            if (isPreviewFile) BeforePreviewImportFile?.Invoke();
            try
            {
                var result = method.Invoke(Inner, arguments);
                if (isPreviewFile) AfterPreviewImportFile?.Invoke();
                return result;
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

    private static void VerifyImportPreviewSynchronization(Type windowType, string root)
    {
        var path = Path.Combine(root, "preview-sync");
        var transport = Path.Combine(root, "preview-sync-snapshots");
        using var pubEntered = new ManualResetEventSlim();
        using var pubRelease = new ManualResetEventSlim(true);
        var holdPublication = false;
        var publisher = new AutomaticSnapshotPublicationGate(
            () => Volatile.Read(ref holdPublication),
            () => pubEntered.Set(),
            () => pubRelease.Wait(TimeSpan.FromSeconds(20)));

        var innerStore = ApplicationWorkflow.CreateFileBacked(filePublisher: publisher);
        if (!innerStore.OpenWorkspace(path) || !innerStore.ApplyImport(innerStore.PreviewImport("""
            {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000001",
             "observedAt":"2026-11-01T17:00:00Z","people":[
             {"email":"report@example.com","displayName":"Report","managerEmail":"old@example.com","officeNumber":"0001A"},
             {"email":"old@example.com","displayName":"Old manager","managerEmail":null},
             {"email":"new@example.com","displayName":"New manager","managerEmail":null}]}
            """).Id) || !innerStore.ConfigureSynchronizationFolder(transport) || !innerStore.SyncNow())
            throw new InvalidOperationException(innerStore.Status);

        var proxy = DispatchProxy.Create<IApplicationWorkflow, ImportPreviewSyncBoundary>();
        var boundary = (ImportPreviewSyncBoundary)(object)proxy;
        boundary.Inner = innerStore;

        var clock = new SnapshotClock();
        var window = CreateAutomaticSnapshotWindow(windowType, proxy, path, clock);
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Settle()
        {
            var settled = false;
            window.Dispatcher.BeginInvoke(() => settled = true, DispatcherPriority.ContextIdle);
            PumpUntil(() => settled);
        }
        var model = (WorkspaceViewModel)Control<TreeView>("PeopleList").DataContext;
        var batchCounter = 10;
        string WriteBatch(string officeNumber, string? managerEmail = null)
        {
            var id = batchCounter++;
            var file = Path.Combine(root, $"batch-{id}.json");
            var managerField = managerEmail is null ? "" : $$""","managerEmail":"{{managerEmail}}" """;
            File.WriteAllText(file, $$"""
                {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000{{id:000}}",
                 "observedAt":"2026-11-{{Math.Min(28, id):00}}T17:00:00Z","people":[
                 {"email":"report@example.com","officeNumber":"{{officeNumber}}"{{managerField}}}]}
                """);
            return file;
        }
        void AssertPreviewValid(string phase)
        {
            if (!Control<Button>("ApplyButton").IsEnabled)
                throw new InvalidOperationException($"{phase}: same-revision synchronization disabled ApplyButton.");
            if (Control<TextBlock>("ImportImpactText").Visibility != Visibility.Visible)
                throw new InvalidOperationException($"{phase}: ImportImpactText was hidden for an open valid preview.");
            if (Control<TextBox>("ImportDiagnostics").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{phase}: unexpected ImportDiagnostics '{Control<TextBox>("ImportDiagnostics").Text}'.");
            if (!AutomationProperties.GetName(Control<ListBox>("PreviewText")).Contains("report@example.com", StringComparison.Ordinal))
                throw new InvalidOperationException($"{phase}: PreviewText lost the reviewed Person.");
        }
        void AssertPreviewInvalidated(string phase, string expectedDiagnosticFragment = "Preview again")
        {
            if (Control<Button>("ApplyButton").IsEnabled)
                throw new InvalidOperationException($"{phase}: changed-revision refresh left ApplyButton enabled.");
            if (!model.IsImportOpen || !Control<Button>("PreviewButton").IsEnabled)
                throw new InvalidOperationException($"{phase}: changed-revision invalidation left Import unusable.");
            if (Control<TextBlock>("ImportImpactText").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException($"{phase}: changed-revision invalidation left stale ImportImpactText visible.");
            var diagnostics = Control<TextBox>("ImportDiagnostics");
            if (diagnostics.Visibility != Visibility.Visible ||
                !diagnostics.Text.Contains(expectedDiagnosticFragment, StringComparison.OrdinalIgnoreCase) ||
                !diagnostics.Text.Contains("Preview again", StringComparison.OrdinalIgnoreCase) ||
                AutomationProperties.GetName(diagnostics) != diagnostics.Text)
                throw new InvalidOperationException($"{phase}: changed-revision invalidation did not explain stale preview in ImportDiagnostics ('{diagnostics.Text}').");
            var previewList = Control<ListBox>("PreviewText");
            if (previewList.Items.Cast<object>().Any(item => item is not string) ||
                !AutomationProperties.GetName(previewList).Contains("Preview again", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{phase}: changed-revision invalidation left stale preview entries in PreviewText.");
        }
        void AdvancePeriodicSyncAndWait()
        {
            var before = Volatile.Read(ref boundary.SyncCompletions);
            clock.Advance(TimeSpan.FromSeconds(60));
            PumpUntil(() => Volatile.Read(ref boundary.SyncCompletions) > before && !model.IsSynchronizing);
            Settle();
        }
        void MakeUnpublishedLocalChange(bool favorite)
        {
            if (!model.EditFavorite("old@example.com", favorite) || !model.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("Failed to create unpublished local Favorite change: " + model.Status);
        }
        void ApplyAndVerifyOffice(string expectedOffice, string? expectedExternalEmail = null)
        {
            Invoke("ApplyButton");
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<Button>("PreviewButton").IsEnabled && !Control<Button>("ApplyButton").IsEnabled);
            Settle();
            using var reopened = OpenSmokeWorkspace(path);
            if (reopened.GetRelationships("report@example.com")?.Person.OfficeNumber != expectedOffice)
                throw new InvalidOperationException($"Applied Import did not persist OfficeNumber '{expectedOffice}'.");
            if (expectedExternalEmail is not null && reopened.GetRelationships(expectedExternalEmail) is null)
                throw new InvalidOperationException($"Applied Import lost externally committed Person '{expectedExternalEmail}'.");
        }
        void CommitExternalPerson(string email, string displayName, int batchNumber)
        {
            using var other = ApplicationWorkflow.CreateFileBacked();
            if (!other.OpenWorkspace(path, WorkspaceOpenMode.ExistingOnly) ||
                !other.ApplyImport(other.PreviewImport($$"""
                    {"schemaVersion":1,"batchId":"93000000-0000-4000-8000-000000000{{batchNumber:000}}",
                     "observedAt":"2026-11-05T17:00:00Z","people":[
                     {"email":"{{email}}","displayName":"{{displayName}}","managerEmail":null,"isFavorite":true}]}
                    """).Id))
                throw new InvalidOperationException("External SQLite commit failed: " + other.Status);
        }

        try
        {
            Invoke("OpenSettingsButton");
            Invoke("OpenWorkspaceButton");
            PumpUntil(() => model.IsWorkspaceCurrent && Control<Button>("OpenWorkspaceButton").IsEnabled);
            Invoke("OpenImportButton");
            Settle();

            // 1. Periodic sync fires BEFORE PreviewImport starts (in-flight during PreviewImport, completes after).
            MakeUnpublishedLocalChange(true);
            Control<TextBox>("ImportPath").Text = WriteBatch("1001A");
            pubEntered.Reset();
            pubRelease.Reset();
            Volatile.Write(ref holdPublication, true);
            var syncBefore1 = Volatile.Read(ref boundary.SyncCompletions);
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => pubEntered.IsSet && model.IsSynchronizing);
                Invoke("PreviewButton");
                PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                    Control<Button>("PreviewButton").IsEnabled);
            }
            finally
            {
                Volatile.Write(ref holdPublication, false);
                pubRelease.Set();
            }
            PumpUntil(() => Volatile.Read(ref boundary.SyncCompletions) > syncBefore1 && !model.IsSynchronizing);
            Settle();
            if (model.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("Before-preview periodic sync did not publish the local change.");
            AssertPreviewValid("periodic-sync-before-preview");
            ApplyAndVerifyOffice("1001A");

            // 2. Periodic sync fires DURING PreviewImport (before Inner.PreviewImportFile runs).
            MakeUnpublishedLocalChange(false);
            Control<TextBox>("ImportPath").Text = WriteBatch("1002A");
            using (var gateEntered = new ManualResetEventSlim())
            using (var gateRelease = new ManualResetEventSlim())
            {
                boundary.BeforePreviewImportFile = () =>
                {
                    gateEntered.Set();
                    if (!gateRelease.Wait(TimeSpan.FromSeconds(20)))
                        throw new TimeoutException("BeforePreviewImportFile gate was not released.");
                };
                try
                {
                    Invoke("PreviewButton");
                    PumpUntil(() => gateEntered.IsSet);
                    AdvancePeriodicSyncAndWait();
                }
                finally
                {
                    boundary.BeforePreviewImportFile = null;
                    gateRelease.Set();
                }
            }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<Button>("PreviewButton").IsEnabled);
            Settle();
            AssertPreviewValid("periodic-sync-during-preview-before-core");
            ApplyAndVerifyOffice("1002A");

            // 3. Periodic sync fires DURING PreviewImport (after Inner.PreviewImportFile set pending, before UI resumes).
            MakeUnpublishedLocalChange(true);
            Control<TextBox>("ImportPath").Text = WriteBatch("1003A");
            using (var gateEntered = new ManualResetEventSlim())
            using (var gateRelease = new ManualResetEventSlim())
            {
                boundary.AfterPreviewImportFile = () =>
                {
                    gateEntered.Set();
                    if (!gateRelease.Wait(TimeSpan.FromSeconds(20)))
                        throw new TimeoutException("AfterPreviewImportFile gate was not released.");
                };
                try
                {
                    Invoke("PreviewButton");
                    PumpUntil(() => gateEntered.IsSet);
                    AdvancePeriodicSyncAndWait();
                }
                finally
                {
                    boundary.AfterPreviewImportFile = null;
                    gateRelease.Set();
                }
            }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<Button>("PreviewButton").IsEnabled);
            Settle();
            AssertPreviewValid("periodic-sync-during-preview-after-core");
            ApplyAndVerifyOffice("1003A");

            // 4. Periodic sync (publish + no-op) and manual SyncNowButton AFTER PreviewImport.
            MakeUnpublishedLocalChange(false);
            Control<TextBox>("ImportPath").Text = WriteBatch("1004A");
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            AdvancePeriodicSyncAndWait(); // publishes Favorite mutation (same revision)
            if (model.Synchronization.HasUnpublishedChanges)
                throw new InvalidOperationException("After-preview periodic sync did not publish.");
            AssertPreviewValid("periodic-sync-after-preview-publish");
            AdvancePeriodicSyncAndWait(); // clean no-op check (same revision)
            AssertPreviewValid("periodic-sync-after-preview-noop");
            Invoke("OpenSettingsButton");
            Invoke("SyncNowButton");
            PumpUntil(() => Control<Button>("SyncNowButton").IsEnabled && !model.IsSynchronizing);
            Invoke("OpenSettingsButton");
            Settle();
            AssertPreviewValid("manual-syncnow-after-preview-same-revision");
            ApplyAndVerifyOffice("1004A");

            // 5. Genuine changed-revision external refresh AFTER PreviewImport invalidates preview with explanation.
            var batch5 = WriteBatch("1005A", "new@example.com");
            Control<TextBox>("ImportPath").Text = batch5;
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            CommitExternalPerson("external1@example.com", "External One", 501);
            AdvancePeriodicSyncAndWait();
            AssertPreviewInvalidated("changed-revision-after-preview");
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            AssertPreviewValid("repreview-after-external-revision-change");
            ApplyAndVerifyOffice("1005A", "external1@example.com");

            // 5b. Changed-revision sync with slow publication must invalidate the stale preview
            //     immediately upon the Publishing notification, before publication finishes.
            AdvancePeriodicSyncAndWait(); // ensure sync folder has a delivered snapshot so SyncNow reloads before Publishing
            Control<TextBox>("ImportPath").Text = WriteBatch("1005B");
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            CommitExternalPerson("external-slow-pub@example.com", "External Slow Pub", 503);
            pubEntered.Reset();
            pubRelease.Reset();
            Volatile.Write(ref holdPublication, true);
            var syncBefore5b = Volatile.Read(ref boundary.SyncCompletions);
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
                PumpUntil(() => pubEntered.IsSet && model.IsSynchronizing &&
                    model.Synchronization.Phase == WorkspaceSynchronizationPhase.Publishing);
                Settle();
                if (!model.IsSynchronizing || pubRelease.IsSet)
                    throw new InvalidOperationException("Slow publication was not held while asserting immediate invalidation.");
                AssertPreviewInvalidated("changed-revision-during-slow-publication");
            }
            finally
            {
                Volatile.Write(ref holdPublication, false);
                pubRelease.Set();
            }
            PumpUntil(() => Volatile.Read(ref boundary.SyncCompletions) > syncBefore5b && !model.IsSynchronizing);
            Settle();
            AssertPreviewInvalidated("changed-revision-after-slow-publication");
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            AssertPreviewValid("repreview-after-slow-publication");
            ApplyAndVerifyOffice("1005B", "external-slow-pub@example.com");

            // 6. Genuine changed-revision external refresh DURING PreviewImport (after core preview computed) invalidates preview with explanation.
            var batch6 = WriteBatch("1006A");
            Control<TextBox>("ImportPath").Text = batch6;
            using (var gateEntered = new ManualResetEventSlim())
            using (var gateRelease = new ManualResetEventSlim())
            {
                boundary.AfterPreviewImportFile = () =>
                {
                    gateEntered.Set();
                    if (!gateRelease.Wait(TimeSpan.FromSeconds(20)))
                        throw new TimeoutException("AfterPreviewImportFile changed-revision gate was not released.");
                };
                try
                {
                    Invoke("PreviewButton");
                    PumpUntil(() => gateEntered.IsSet);
                    CommitExternalPerson("external2@example.com", "External Two", 502);
                    AdvancePeriodicSyncAndWait();
                }
                finally
                {
                    boundary.AfterPreviewImportFile = null;
                    gateRelease.Set();
                }
            }
            PumpUntil(() => Control<TextBlock>("WorkflowActivity").Text == "Ready" &&
                Control<Button>("PreviewButton").IsEnabled);
            Settle();
            AssertPreviewInvalidated("changed-revision-during-preview");
            Invoke("PreviewButton");
            PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
            Settle();
            AssertPreviewValid("repreview-after-during-preview-revision-change");
            ApplyAndVerifyOffice("1006A", "external2@example.com");

            // 7. Incoming peer snapshot deferred while preview is open preserves the preview;
            //    divergent snapshot invalidates the preview with explicit explanation and unblocks version choice.
            AdvancePeriodicSyncAndWait(); // publish 1006A as shared ancestor
            var peerLocal = Path.Combine(root, "peer-local");
            using (var peer = ApplicationWorkflow.CreateFileBacked())
            {
                if (!peer.OpenWorkspace(peerLocal) ||
                    !peer.ConfigureSynchronizationFolder(transport, joinExistingWorkspace: true) || !peer.SyncNow())
                    throw new InvalidOperationException("Peer join failed: " + peer.Status);
                Control<TextBox>("ImportPath").Text = WriteBatch("1007A");
                Invoke("PreviewButton");
                PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
                Settle();
                if (!peer.EditFavorite("new@example.com", true) || !peer.SyncNow())
                    throw new InvalidOperationException("Peer continuation publish failed: " + peer.Status);
                AdvancePeriodicSyncAndWait();
                if (model.Synchronization.Error is not { } deferredError ||
                    !deferredError.Contains("Incoming version is waiting", StringComparison.Ordinal))
                    throw new InvalidOperationException("Incoming snapshot was not deferred while preview was open: " + model.Synchronization.Error);
                AssertPreviewValid("deferred-incoming-snapshot-preserves-preview");
                ApplyAndVerifyOffice("1007A"); // local advances to a divergent branch from the shared ancestor

                Control<TextBox>("ImportPath").Text = WriteBatch("1008A");
                Invoke("PreviewButton");
                PumpUntil(() => Control<Button>("ApplyButton").IsEnabled);
                Settle();
                AdvancePeriodicSyncAndWait(); // detects divergence between local 1007A and peer continuation
                if (!model.Synchronization.Diverged)
                    throw new InvalidOperationException("Periodic sync did not preserve expected divergence.");
                AssertPreviewInvalidated("divergence-during-preview", "diverged");
                var review = model.GetWorkspaceVersionReview()
                    ?? throw new InvalidOperationException("Expected version review after divergence: " + model.Status);
                var localChoice = review.Versions.Single(v => v.IsLocal);
                if (!model.ChooseWorkspaceVersion(review.Id, localChoice.Revision))
                    throw new InvalidOperationException("Divergence resolution remained blocked by invalidated preview: " + model.Status);
            }

            if (window.IsVisible || new WindowInteropHelper(window).Handle != IntPtr.Zero)
                throw new InvalidOperationException("Import preview synchronization verification cannot create a native window.");
            Console.WriteLine("PASS: compiled Import preview survives same-revision periodic/manual synchronization before, during, and after PreviewImport, and invalidates with explicit guidance on genuine changed-revision refreshes and divergence.");
        }
        finally
        {
            Volatile.Write(ref holdPublication, false);
            pubRelease.Set();
            boundary.BeforePreviewImportFile = null;
            boundary.AfterPreviewImportFile = null;
            ClosePublishedCompiledWindow(window, awaitClosed: true);
        }
    }
}
