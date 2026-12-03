using System.IO;
using System.Windows;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private static string SettingsDirectory => Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrgExplorer");
    private readonly WorkspaceSettings workspaceSettings = new(Path.Combine(SettingsDirectory, "workspace-settings.json"));
    private string? startupRestorePath;
    private string? startupRestoreError;
    private string? openingPreflightError;
    private (string Path, WorkspaceOpenMode Mode)? failedWorkspaceOpen;
    private bool workspaceOpenCancelled;

    private async Task RestoreStartupWorkspaceAsync()
    {
        var updateWorkspace = updateJournal?.PendingWorkspace;
        if (updateJournal is not null && installedVersion is not null)
        {
            var opened = false;
            string? failure = null;
            if (updateWorkspace is not null) BeginOpeningView(updateWorkspace, WorkspaceOpenMode.ExistingOnly);
            try
            {
                await RunWorkflowAsync(() =>
                {
                    updateJournal.Recover(installedVersion, path =>
                    {
                        WorkspaceLocation.RequireIndependent(path);
                        return opened = workspaceSettings.RestoreWorkspace(workflow, path);
                    }, () => workflow.Status);
                    return true;
                }, "Reopening Workspace after update...");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                failure = error.Message;
                updateRecoveryError = "Update restart/Workspace recovery failed: " + error.Message +
                    " No successful recovery is claimed. Settings remain available.";
            }
            if (updateWorkspace is not null)
            {
                ShowWorkspaceOpenOutcome(updateWorkspace, WorkspaceOpenMode.ExistingOnly, opened, failure);
                PresentWorkspaceOpen();
                EndOpeningView();
                return;
            }
        }
        if (workspaceSettings.LastWorkspacePath is { } path)
            await OpenWorkspaceAtPathAsync(path, WorkspaceOpenMode.ExistingOnly);
        else
        {
            ShowWorkspaceStartup();
            ShowStatus();
        }
    }

    private async Task OpenWorkspaceAtPathAsync(string path, WorkspaceOpenMode mode = WorkspaceOpenMode.OpenOrCreate)
    {
        if (workPending) return;
        if (updateHandoffPending)
        {
            ShowNavigationBlocked("Workspace opening waits while the safe update handoff is in progress.",
                category: OperationalNoticeCategory.BlockedAction);
            return;
        }
        try { WorkspaceLocation.RequireIndependent(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            openingPreflightError = error.Message;
            StatusText.Text = error.Message;
            ShowWorkspaceOpenOutcome(path, mode, false, error.Message);
            if (openingViewPending) EndOpeningView();
            else UpdateMainViews();
            return;
        }
        openingPreflightError = null;
        SettingsPanel.Visibility = Visibility.Collapsed;
        UpdateMainViews();
        if (!TryLeaveLocalEdits()) return;
        var previousSettings = SettingsPanel.Visibility;
        BeginOpeningView(path, mode);
        try
        {
            var opened = await RunWorkflowAsync(() => mode == WorkspaceOpenMode.ExistingOnly
                ? workspaceSettings.RestoreWorkspace(workflow, path)
                : workspaceSettings.OpenWorkspace(workflow, path, mode), "Opening Workspace...");
            if (!opened && (workflow.LastWorkspaceOpenWasRejected || workflow.ProfileEdit is not null))
            {
                SettingsPanel.Visibility = previousSettings;
                ShowStatus();
                return;
            }
            ShowWorkspaceOpenOutcome(path, mode, opened);
            PresentWorkspaceOpen();
        }
        finally { EndOpeningView(); }
    }

    private void ShowWorkspaceOpenOutcome(string path, WorkspaceOpenMode mode, bool opened, string? failure = null)
    {
        failedWorkspaceOpen = opened ? null : (path, mode);
        workspaceOpenCancelled = !opened && failure is null &&
            workflow.Opening is { Outcome: WorkspaceOpeningOutcome.Cancelled } cancelled &&
            cancelled.Path == path && cancelled.Mode == mode;
        if (opened)
        {
            openingPreflightError = null;
            startupRestorePath = null;
            startupRestoreError = null;
            WorkspaceOpeningFailureEvidence.Text = "";
        }
        else if (workspaceOpenCancelled)
        {
            var created = workflow.Opening!.CreatedWorkspace;
            if (created) failedWorkspaceOpen = (path, WorkspaceOpenMode.ExistingOnly);
            startupRestorePath = path;
            startupRestoreError = $"Opening cancelled: {Path.GetFileName(Path.TrimEndingDirectorySeparator(path))}\n" +
                $"Location: {path}\n" + (created
                    ? "A new Workspace was created and saved at this location before cancellation stopped opening. " +
                        "It has been kept, not deleted or rolled back. "
                    : "") + "Open this Workspace again when ready. " +
                "The remembered Workspace is unchanged. No previous Workspace was automatically reopened.";
            WorkspaceOpeningFailureEvidence.Text = "";
            SettingsPanel.Visibility = Visibility.Visible;
            SettingsScroll.ScrollToTop();
        }
        else
        {
            startupRestorePath = path;
            var attempt = failure is null && workflow.Opening is { Outcome: WorkspaceOpeningOutcome.Failed } failed &&
                failed.Path == path && failed.Mode == mode ? failed : null;
            var heading = mode == WorkspaceOpenMode.ExistingOnly
                ? "The previous Workspace could not be reopened" : "Workspace could not be opened";
            startupRestoreError = $"{heading}: {System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path))}\n" +
                $"Location: {path}\n" + (failure ?? attempt?.FailureReason ?? workflow.Status) +
                "\nFailed step: " + (attempt is null ? "Before Workspace opening" : WorkspaceOpening.Describe(attempt.Step)) +
                "\nRetry this location, or choose another Workspace. No previous Workspace was automatically reopened.";
            WorkspaceOpeningFailureEvidence.Text = attempt is null ? failure ?? workflow.Status
                : workflow.OpeningPresentation!.Diagnostics + "\n\n" + attempt.TechnicalDetails;
            WorkspaceOpeningFailureDetails.IsExpanded = false;
            SettingsPanel.Visibility = Visibility.Visible;
            SettingsScroll.ScrollToTop();
        }
        ShowWorkspaceStartup();
        ShowOperationalNotice();
        if (!opened && !openingViewPending) FocusSettingsOpen();
    }

    private void ShowWorkspaceStartup()
    {
        WorkspaceStartupStatus.Text = string.Join("\n", new[] { startupRestoreError,
                workspaceSettings.PreferenceError == workflow.LayoutPreferenceFeedback ||
                workspaceSettings.PreferenceError == workflow.ViewPreferenceFeedback ? null : workspaceSettings.PreferenceError }
            .Where(text => !string.IsNullOrEmpty(text)));
        WorkspaceStartupPanel.Visibility = WorkspaceStartupStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RetryStartupWorkspaceButton.Visibility = startupRestorePath is null ? Visibility.Collapsed : Visibility.Visible;
        RetryStartupWorkspaceButton.Content = workspaceOpenCancelled ? "Open again" : "Retry";
        WorkspaceOpeningFailureDetails.Visibility = failedWorkspaceOpen is null || workspaceOpenCancelled
            ? Visibility.Collapsed : Visibility.Visible;
        RetryStartupWorkspaceButton.IsEnabled = ChooseAnotherWorkspaceButton.IsEnabled =
            !workPending && !openingViewPending && !updateHandoffPending && workflow.LocalSave.OutstandingRequests == 0;
    }

    private async void RetryStartupWorkspace(object sender, RoutedEventArgs e)
    {
        if (!RetryStartupWorkspaceButton.IsEnabled) return;
        if (failedWorkspaceOpen is { } failed) await OpenWorkspaceAtPathAsync(failed.Path, failed.Mode);
    }

    private async void CreateLocalSqliteWorkspace(object sender, RoutedEventArgs e)
    {
        if (CreateLocalSqliteWorkspaceButton.Visibility != Visibility.Visible || workPending || openingViewPending) return;
        var path = Path.Combine(SettingsDirectory, "LocalWorkspaces", Guid.NewGuid().ToString("D"));
        await OpenWorkspaceAtPathAsync(path);
    }

    private async void ChooseAnotherWorkspace(object sender, RoutedEventArgs e)
    {
        if (workPending || openingViewPending || updateHandoffPending) return;
        if (chooseWorkspaceFolder(this) is not { } path) return;
        await OpenWorkspaceAtPathAsync(path);
    }
}
