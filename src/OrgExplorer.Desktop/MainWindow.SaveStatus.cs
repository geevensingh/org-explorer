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
        var reconciling = activeWorkflowSpinner == WorkflowSpinnerKind.ReconcilingLocalSaves;
        var validatingWorkspace = activeWorkflowSpinner == WorkflowSpinnerKind.ValidatingWorkspace;
        string? warningCause = null;
        if (phase == Workflow.LocalSavePhase.Stalled)
            warningCause = "Local save stalled after 3 seconds. Edits are paused.";
        else if (!reconciling && localSave.IsReadOnly)
            warningCause = "Validated local Workspace is read-only. Browsing remains available; reconcile local storage before editing.";
        else if (!reconciling && phase == Workflow.LocalSavePhase.Failed)
            warningCause = "Local save failed. Edits are paused until reconciled.";
        else if (!reconciling && phase == Workflow.LocalSavePhase.Indeterminate)
            warningCause = "Local save outcome is unknown. Edits are paused until reconciled.";
        else if (!validatingWorkspace && unavailableOpenWorkspace)
            warningCause = workflow.Compatibility.State == Workflow.WorkspaceCompatibilityState.Unsupported
                ? "Workspace format is unsupported."
                : "Workspace is unavailable.";
        else if (!reconciling && (HasRetainedLocalFailure || HasRecoveredRetainedDrafts))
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
        if (activeWorkflowSpinner != WorkflowSpinnerKind.None || phase == Workflow.LocalSavePhase.Pending ||
            localSave.OutstandingRequests > 0 || workflow.HasPendingLocalNoteDrafts)
        {
            var activity = activeWorkflowSpinner switch
            {
                WorkflowSpinnerKind.ReconcilingLocalSaves => "Reconciling local saves",
                WorkflowSpinnerKind.ValidatingWorkspace => "Validating local Workspace",
                WorkflowSpinnerKind.ValidatingImportPreview => "Validating Import preview",
                WorkflowSpinnerKind.ApplyingImport => "Applying reviewed Import",
                _ => "Saving locally"
            };
            WorkspaceSaveStatus.Show(WorkspaceSaveStatusState.Saving,
                $"Workspace save status: {activity}", $"{activity}...");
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
