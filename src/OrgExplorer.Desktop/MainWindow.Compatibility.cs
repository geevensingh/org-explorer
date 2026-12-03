using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private string? retainedWritingNavigationFeedback;
    private string? transientActionNotice;
    private string? importInlineReadError;

    private void InitializeOperationalNotices()
    {
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        EventHandler changed = (_, _) => ShowOperationalNotice();
        foreach (var control in new[] { StatusText, WorkflowActivity, WorkspaceFreshness })
            text.AddValueChanged(control, changed);
        Closed += (_, _) =>
        {
            WorkspaceSaveStatus.StopSpinner();
            foreach (var control in new[] { StatusText, WorkflowActivity, WorkspaceFreshness })
                text.RemoveValueChanged(control, changed);
        };
        ShowOperationalNotice();
    }

    internal void ShowActionNotice(string? message)
    {
        if (string.IsNullOrEmpty(message)) return;
        transientActionNotice = message;
        StatusText.Text = message;
        ShowOperationalNotice();
    }

    private bool SettingsDisplaysOpeningRecovery =>
        SettingsPanel.Visibility == Visibility.Visible &&
        WorkspaceStartupPanel.Visibility == Visibility.Visible &&
        failedWorkspaceOpen is not null;

    private bool HasRetainedLocalFailure =>
        workflow.LocalSaveError is not null ||
        workflow.HasFailedLocalNoteDrafts ||
        workflow.HasFailedPersonTextDrafts ||
        HasUnsavedRelationship ||
        workflow.HasFailedImport ||
        preferredNameSaveError is not null;

    private bool HasUnsubmittedExplicitEdit =>
        workflow.HasUnsavedProfileEdits ||
        workflow.HasUnsubmittedPersonTextDrafts ||
        (preferredNameEditing && preferredNameDirty);

    private void UpdateWorkspaceSaveStatus()
    {
        var phase = workflow.LocalSave.Phase;
        var hasOpenWorkspace = workflow.Compatibility.WorkspacePath is not null &&
            workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened;
        var unavailableOpenWorkspace = !workflow.IsWorkspaceCurrent &&
            workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened;

        // Priority 1: Warning / error icon (with concise hover ToolTip).
        string? warningCause = null;
        if (phase == Workflow.LocalSavePhase.Stalled)
            warningCause = "Local save stalled after 3 seconds. Edits are paused.";
        else if (!recoveryWorkPending && phase == Workflow.LocalSavePhase.Failed)
            warningCause = "Local save failed. Edits are paused until reconciled.";
        else if (!recoveryWorkPending && phase == Workflow.LocalSavePhase.Indeterminate)
            warningCause = "Local save outcome is unknown. Edits are paused until reconciled.";
        else if (!validationWorkPending && unavailableOpenWorkspace)
            warningCause = workflow.Compatibility.State == Workflow.WorkspaceCompatibilityState.Unsupported
                ? "Workspace format is unsupported."
                : "Workspace is unavailable.";
        else if (workflow.Synchronization.Diverged)
            warningCause = "Workspace versions diverged. Edits are paused.";
        else if (!recoveryWorkPending && HasRetainedLocalFailure)
            warningCause = phase == Workflow.LocalSavePhase.Recovered
                ? "Local saving recovered; retained drafts are not yet saved."
                : "Unsaved local changes failed to save.";

        if (warningCause is not null)
        {
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Warning,
                "Workspace save status: Warning — " + warningCause, warningCause);
            return;
        }

        // Priority 2: Subtle animated spinner (no visual hover ToolTip).
        if (saveSpinnerWorkPending || phase == Workflow.LocalSavePhase.Pending ||
            workflow.LocalSave.OutstandingRequests > 0 || workflow.HasPendingLocalNoteDrafts)
        {
            var activityName = recoveryWorkPending ? "Workspace save status: Reconciling local saves"
                : validationWorkPending ? "Workspace save status: Validating local Workspace"
                : localImportPending ? "Workspace save status: Applying reviewed Import"
                : "Workspace save status: Saving locally";
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Saving, activityName, tooltip: null);
            return;
        }

        // Priority 3: Blank reserved slot (no Workspace open or unsubmitted explicit edit).
        if (!hasOpenWorkspace)
        {
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Blank,
                "Workspace save status: No Workspace open", tooltip: null);
            return;
        }
        if (HasUnsubmittedExplicitEdit)
        {
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Blank,
                "Workspace save status: Unsubmitted edits waiting to be saved", tooltip: null);
            return;
        }

        // Priority 4: Quiet muted checkmark (healthy and locally saved, even during non-diverged sync errors).
        WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Saved,
            "Workspace save status: All local changes saved", tooltip: null);
    }

    private List<string> CollectOperationalNotices()
    {
        var messages = new List<string>();
        var localSave = workflow.LocalSave;
        var error = workflow.LocalSaveError;
        var retainedErrors = error?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var settingsOwnsOpeningRecovery = SettingsDisplaysOpeningRecovery;

        // 1. Local save stall / fault / indeterminate / recovered with retained unsaved failures.
        if (localSave.EditsPaused)
        {
            messages.Add(localSave.Phase switch
            {
                Workflow.LocalSavePhase.Stalled =>
                    "Local save stalled after 3 seconds. Changes are NOT confirmed saved; editing is paused while browsing remains available.",
                Workflow.LocalSavePhase.Failed when localSave.Outcome == Workflow.LocalSaveOutcome.Committed =>
                    "Local revision committed, but evidence cleanup failed. Editing is paused; reconcile before retrying.",
                Workflow.LocalSavePhase.Failed =>
                    "Local save failed; changes are NOT saved locally. Editing is paused while browsing remains available. Reconcile before retrying.",
                _ =>
                    "Local save outcome is unknown; changes are NOT confirmed saved. Editing is paused while browsing remains available. Reconcile before retrying."
            });
        }
        else if (localSave.Phase == Workflow.LocalSavePhase.Recovered && HasRetainedLocalFailure)
        {
            messages.Add("Local saving recovered; retained drafts are NOT saved until retried or discarded.");
        }
        else if (error is not null)
        {
            foreach (var line in retainedErrors)
            {
                var separator = line.IndexOf(": ", StringComparison.Ordinal);
                messages.Add(separator < 0 ? line : line[..separator] + ".");
            }
        }

        // 2. Open Workspace unavailable/incompatible (not duplicated while Settings shows #191 WorkspaceStartupPanel).
        if (!settingsOwnsOpeningRecovery)
        {
            if (!workflow.IsWorkspaceCurrent && workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened)
                messages.Add("Workspace unavailable. Showing last validated information, if any.");
            else if (failedWorkspaceOpen is not null && !workspaceOpenCancelled &&
                startupRestoreError?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } openFailure)
                messages.Add(openFailure);
        }

        // 3. Action / operation errors (never healthy work, healthy editing, inline unreadable Import files, or duplicated opening failures).
        var feedback = transientActionNotice ?? workflow.OperationError;
        if (!string.IsNullOrEmpty(feedback))
        {
            var suppressedOpeningFailure = settingsOwnsOpeningRecovery && transientActionNotice is null &&
                (!workflow.IsWorkspaceCurrent || feedback == openingPreflightError);
            var suppressedInlineImportRead = workflow.IsImportOpen && importInlineReadError is not null &&
                string.Equals(feedback, importInlineReadError, StringComparison.Ordinal);
            var suppressedDuplicateLocalSave = localSave.EditsPaused && transientActionNotice is null &&
                error is not null && error.Contains(feedback, StringComparison.Ordinal);
            var feedbackLine = feedback.Split('\n')[0];
            if (!suppressedOpeningFailure && !suppressedInlineImportRead && !suppressedDuplicateLocalSave &&
                !string.IsNullOrEmpty(feedbackLine) &&
                !retainedErrors.Contains(feedbackLine, StringComparer.Ordinal) &&
                !(error is not null && feedback == retainedWritingNavigationFeedback))
                messages.Add(feedbackLine);
        }

        // 4. Clipboard copy failure and synchronization errors.
        if (profileCopyError is not null) messages.Add(profileCopyError);
        if (workflow.Synchronization.Error is { } synchronizationError) messages.Add(synchronizationError);
        return messages;
    }

    private void ShowOperationalNotice()
    {
        var messages = CollectOperationalNotices();
        NoticeSummary.Text = string.Join("\n", messages.Distinct());
        LocalWritingDetails.Text = workflow.LocalSaveError ?? "";
        OperationalNotice.Visibility = messages.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoticeRetryButton.Visibility =
            (!SettingsDisplaysOpeningRecovery && (failedWorkspaceOpen is not null ||
                !workflow.IsWorkspaceCurrent && workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened) ||
                workflow.LocalSave.EditsPaused)
            ? Visibility.Visible : Visibility.Collapsed;
        NoticeRetryButton.IsEnabled = RetryWorkspaceButton.IsEnabled = !workPending && !updateHandoffPending &&
            workflow.LocalSave.OutstandingRequests == 0;
        UpdateWorkspaceSaveStatus();
    }

    private void OpenRecoverySettings(object sender, RoutedEventArgs e)
    {
        if (SettingsPanel.Visibility != Visibility.Visible) ToggleSettings(sender, e);
        TechnicalDetails.IsExpanded = true;
        TechnicalDetails.BringIntoView();
    }

    private void ToggleSettings(object sender, RoutedEventArgs e)
    {
        if (openingViewPending) return;
        CancelPreferredNameEntry();
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (SettingsPanel.Visibility == Visibility.Visible && workflow.PeopleNavigation.OverlayOpen)
        {
            if (workflow.PeopleNavigation.IsBrowsing) RememberPeopleBrowsing();
            workflow.ShowPeopleOverlay(false);
        }
        UpdateMainViews();
        ShowOperationalNotice();
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            SettingsScroll.ScrollToTop();
            FocusSettingsOpen();
        }
        else
        {
            FocusManager.SetFocusedElement(this, OpenSettingsButton);
            if (IsVisible) OpenSettingsButton.Focus();
        }
    }

    private async void RetryWorkspace(object sender, RoutedEventArgs e)
    {
        if (updateHandoffPending)
        {
            ShowActionNotice("Workspace validation waits while the safe update handoff is in progress. Settings remain available.");
            return;
        }
        if (workPending) return;
        if (workflow.Compatibility.SupportsNonblockingNoteAutosave && workflow.LocalSave.EditsPaused)
        {
            await RunWorkflowAsync(workflow.ReconcileLocalSaves, "Reconciling the original local save outcome...",
                browseSafeRecovery: true);
            ShowStatus();
            return;
        }
        if (failedWorkspaceOpen is { } failed)
        {
            await OpenWorkspaceAtPathAsync(failed.Path, failed.Mode);
            return;
        }
        await RunWorkflowCoreAsync(workflow.RefreshWorkspace, "Validating Workspace…",
            isImport: false, ordinarySave: false, browseSafeRecovery: false,
            showsSaveSpinner: true, validatingWorkspace: true);
        RefreshExternalWorkspace();
    }
}
