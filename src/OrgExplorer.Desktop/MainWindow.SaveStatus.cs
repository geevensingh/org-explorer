namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private bool HasRetainedLocalFailure =>
        workflow.LocalSaveError is not null ||
        workflow.HasFailedLocalNoteDrafts ||
        workflow.HasFailedPersonTextDrafts ||
        HasUnsavedRelationship ||
        workflow.HasFailedImport ||
        preferredNameSaveError is not null;

    private bool HasRecoveredRetainedDrafts =>
        workflow.LocalSave.Phase == Workflow.LocalSavePhase.Recovered &&
        (HasRetainedLocalFailure ||
         workflow.HasPendingLocalNoteDrafts ||
         (!workflow.CanSafelyClose && !HasUnsubmittedExplicitEdit));

    private bool HasUnsubmittedExplicitEdit =>
        workflow.HasUnsavedProfileEdits ||
        workflow.HasUnsubmittedPersonTextDrafts ||
        (preferredNameEditing && preferredNameDirty);

    private void UpdateWorkspaceSaveStatus()
    {
        var localSave = workflow.LocalSave;
        var phase = localSave.Phase;
        var hasOpenWorkspace = workflow.Compatibility.WorkspacePath is not null &&
            workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened;
        var unavailableOpenWorkspace = !workflow.IsWorkspaceCurrent &&
            workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened;

        // Priority 1: Warning / error icon (with concise hover ToolTip).
        string? warningCause = null;
        if (phase == Workflow.LocalSavePhase.Stalled)
            warningCause = "Local save stalled after 3 seconds. Edits are paused.";
        else if (!recoveryWorkPending && localSave.IsReadOnly)
            warningCause = "Validated local Workspace is read-only. Browsing remains available; reconcile local storage before editing.";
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
        else if (!recoveryWorkPending && (HasRetainedLocalFailure || HasRecoveredRetainedDrafts))
            warningCause = phase == Workflow.LocalSavePhase.Recovered
                ? "Local saving recovered; retained drafts remain unsaved until committed."
                : "Unsaved local changes failed to save.";

        if (warningCause is not null)
        {
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Warning,
                "Workspace save status: Warning — " + warningCause, warningCause);
            return;
        }

        // Priority 2: Subtle animated spinner (with concise activity hover ToolTip).
        if (saveSpinnerWorkPending || phase == Workflow.LocalSavePhase.Pending ||
            localSave.OutstandingRequests > 0 || workflow.HasPendingLocalNoteDrafts)
        {
            var (activityName, activityTooltip) = recoveryWorkPending
                ? ("Workspace save status: Reconciling local saves", "Reconciling local saves...")
                : validationWorkPending
                    ? ("Workspace save status: Validating local Workspace", "Validating local Workspace...")
                    : localImportPending
                        ? ("Workspace save status: Applying reviewed Import", "Applying reviewed Import...")
                        : ("Workspace save status: Saving locally", "Saving locally...");
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Saving, activityName, activityTooltip);
            return;
        }

        // Priority 3: Blank reserved slot (no Workspace open or unsubmitted explicit edit; tooltip-free).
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
            "Workspace save status: All local changes saved", "All local changes saved");
    }
}
