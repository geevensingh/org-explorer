using System.Windows;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private static readonly TimeSpan AutomaticCheckingGracePeriod = TimeSpan.FromSeconds(1);
    private bool synchronizationPending;
    private bool synchronizationConfigurationPending;
    private bool manualSynchronizationPending;
    private ITimer? automaticCheckingGraceTimer;
    private long automaticCheckingGraceGeneration;
    private bool automaticCheckingGraceElapsed;
    private bool synchronizationIndicatorClosed;

    private void ShowSynchronizationStatus()
    {
        var state = workflow.Synchronization;
        var pending = synchronizationPending || workflow.IsSynchronizing;
        SynchronizationPanel.Visibility = state.Supported ? Visibility.Visible : Visibility.Collapsed;
        SynchronizationFolder.Text = state.Folder ?? "No synchronization folder configured";
        SynchronizationStatus.Text = (pending ? "Synchronization in progress. Browsing and local saves remain independent.\n" : "") +
            state.Summary;
        ConfigureSynchronizationFolderButton.IsEnabled = !pending && !updateHandoffPending;
        JoinSynchronizationFolderButton.IsEnabled = !pending && !updateHandoffPending &&
            workflow.People.Count == 0 && workflow.CanSafelyClose;
        SyncNowButton.IsEnabled = !pending && !updateHandoffPending && state.Folder is not null;
        ShowWorkspaceVersionStatus();
        ShowOperationalNotice();
    }

    private void UpdateWorkspaceSyncStatus()
    {
        var state = workflow.Synchronization;
        var hasOpenWorkspace = workflow.Compatibility.WorkspacePath is not null &&
            workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened;

        // Priority 1: Blank reserved slot (no Workspace open, or open Workspace unavailable / unsupported).
        if (!hasOpenWorkspace || !workflow.IsWorkspaceCurrent || !state.Supported)
        {
            ResetAutomaticCheckingGrace();
            var blankName = !hasOpenWorkspace
                ? "Synchronization status: No Workspace open"
                : workflow.Compatibility.State == Workflow.WorkspaceCompatibilityState.Unsupported
                    ? "Synchronization status: Workspace format is unsupported"
                    : !workflow.IsWorkspaceCurrent
                        ? "Synchronization status: Workspace is unavailable"
                        : "Synchronization status: Not supported for this Workspace";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Blank, blankName, tooltip: null);
            return;
        }

        // Priority 2: Actively syncing (immediate for Configure/Join, Publishing, Adopting, manual Sync now;
        // ~1-second grace period on automatic periodic idle Checking).
        if (synchronizationConfigurationPending || workflow.IsConfiguringSynchronization)
        {
            ResetAutomaticCheckingGrace();
            const string configuring = "Configuring synchronization folder...";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Syncing,
                "Synchronization status: Configuring synchronization folder", configuring);
            return;
        }
        if (state.Phase == Workflow.WorkspaceSynchronizationPhase.Publishing)
        {
            ResetAutomaticCheckingGrace();
            const string publishing = "Publishing to synchronization folder...";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Syncing,
                "Synchronization status: Publishing to synchronization folder", publishing);
            return;
        }
        if (state.Phase == Workflow.WorkspaceSynchronizationPhase.Adopting)
        {
            ResetAutomaticCheckingGrace();
            const string adopting = "Adopting incoming Workspace version...";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Syncing,
                "Synchronization status: Adopting incoming Workspace version", adopting);
            return;
        }
        var explicitSync = manualSynchronizationPending ||
            (workflow.IsSynchronizing && workflow.SynchronizationTrigger == Workflow.WorkspaceSynchronizationTrigger.Explicit);
        if (explicitSync)
        {
            ResetAutomaticCheckingGrace();
            const string checking = "Checking synchronization folder...";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Syncing,
                "Synchronization status: Checking synchronization folder", checking);
            return;
        }
        var automaticChecking = workflow.IsSynchronizing &&
            workflow.SynchronizationTrigger == Workflow.WorkspaceSynchronizationTrigger.Automatic &&
            state.Phase is Workflow.WorkspaceSynchronizationPhase.Idle or Workflow.WorkspaceSynchronizationPhase.Checking;
        if (automaticChecking)
        {
            if (automaticCheckingGraceElapsed)
            {
                const string checking = "Checking synchronization folder...";
                WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Syncing,
                    "Synchronization status: Checking synchronization folder", checking);
                return;
            }
            StartAutomaticCheckingGrace();
        }
        else
        {
            ResetAutomaticCheckingGrace();
        }

        // Priority 3: Not configured (open SQLite Workspace with Folder null, not actively configuring —
        // including after a failed Configure/Join attempt that left Folder null).
        if (state.Folder is null)
        {
            const string notConfigured = "No synchronization folder configured — changes stay on this computer only";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.NotConfigured,
                "Synchronization status: " + notConfigured, notConfigured);
            return;
        }

        // Priority 4: Sync warning / error (configured folder with divergence or non-diverged synchronization error).
        if (state.Diverged)
        {
            const string diverged = "Workspace versions diverged — edits paused. Review versions in Settings.";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Warning,
                "Synchronization status: Warning — " + diverged, diverged);
            return;
        }
        if (state.Error is not null)
        {
            const string failed = "Synchronization failed — local edits still save. Open Settings for details.";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Warning,
                "Synchronization status: Warning — " + failed, failed);
            return;
        }

        // Priority 5: Waiting to publish (configured folder, idle, healthy, unpublished changes or pending Join).
        if (state.HasUnpublishedChanges)
        {
            const string waiting = "Saved locally — waiting to publish to synchronization folder";
            WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.WaitingToPublish,
                "Synchronization status: " + waiting, waiting);
            return;
        }

        // Priority 6: Published (configured folder, idle, healthy, latest revision published).
        const string published = "Published to synchronization folder (delivery to other computers depends on your sync provider)";
        WorkspaceSyncStatus.Show(WorkspaceSynchronizationStatusState.Published,
            "Synchronization status: " + published, published);
    }

    private void StartAutomaticCheckingGrace()
    {
        if (synchronizationIndicatorClosed || automaticCheckingGraceTimer is not null || automaticCheckingGraceElapsed) return;
        var generation = ++automaticCheckingGraceGeneration;
        automaticCheckingGraceTimer = synchronizationClock.CreateTimer(state =>
        {
            var expected = (long)state!;
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            if (Dispatcher.CheckAccess()) CompleteAutomaticCheckingGrace(expected);
            else _ = Dispatcher.BeginInvoke(() => CompleteAutomaticCheckingGrace(expected));
        }, generation, AutomaticCheckingGracePeriod, Timeout.InfiniteTimeSpan);
    }

    private void CompleteAutomaticCheckingGrace(long expectedGeneration)
    {
        if (synchronizationIndicatorClosed || expectedGeneration != automaticCheckingGraceGeneration) return;
        automaticCheckingGraceTimer?.Dispose();
        automaticCheckingGraceTimer = null;
        automaticCheckingGraceElapsed = true;
        UpdateWorkspaceSyncStatus();
    }

    private void ResetAutomaticCheckingGrace()
    {
        automaticCheckingGraceGeneration++;
        automaticCheckingGraceElapsed = false;
        automaticCheckingGraceTimer?.Dispose();
        automaticCheckingGraceTimer = null;
    }

    private void StopSynchronizationIndicator()
    {
        synchronizationIndicatorClosed = true;
        ResetAutomaticCheckingGrace();
        WorkspaceSyncStatus.StopSpinner();
    }

    private void ConfigureSynchronizationFolder(object sender, RoutedEventArgs e) => ConfigureSynchronization(join: false);
    private void JoinSynchronizationFolder(object sender, RoutedEventArgs e) => ConfigureSynchronization(join: true);

    private async void ConfigureSynchronization(bool join)
    {
        if (synchronizationPending || workflow.IsSynchronizing || updateHandoffPending ||
            !workflow.Synchronization.Supported) return;
        var path = workflow.Compatibility.WorkspacePath;
        var identity = workflow.Synchronization.WorkspaceId;
        if (chooseWorkspaceFolder(this) is not { } folder) return;
        synchronizationPending = true;
        synchronizationConfigurationPending = true;
        ShowSynchronizationStatus();
        try { await Task.Run(() => workflow.ConfigureSynchronizationFolder(folder, join, path, identity)); }
        finally
        {
            synchronizationConfigurationPending = false;
            synchronizationPending = false;
            ShowStatus();
        }
    }

    private async void SynchronizeNow(object sender, RoutedEventArgs e)
    {
        if (synchronizationPending || updateHandoffPending) return;
        synchronizationPending = true;
        manualSynchronizationPending = true;
        ShowSynchronizationStatus();
        try { await workflow.SynchronizeAsync(); }
        finally
        {
            manualSynchronizationPending = false;
            synchronizationPending = false;
            RefreshExternalWorkspace();
        }
    }
}
