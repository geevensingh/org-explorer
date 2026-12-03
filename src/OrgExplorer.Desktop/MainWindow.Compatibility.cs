using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OrgExplorer.Desktop;

internal enum OperationalNoticeSeverity { Info, Warning }

internal enum OperationalNoticeCategory
{
    PersistentBlocker,
    SynchronizationError,
    NavigationOrTarget,
    ClipboardCopy,
    BlockedAction,
    OneOffAction,
    PreferenceError,
    RememberedViewRecovery,
    UpdateError,
    UpdateProgress,
    Informational
}

internal sealed record OperationalNoticeItem(
    string Summary,
    OperationalNoticeSeverity Severity,
    bool Dismissible,
    OperationalNoticeCategory Category,
    string? Details = null);

public partial class MainWindow
{
    private static readonly SolidColorBrush WarningNoticeBackground = FreezeNoticeBrush(0xFF, 0xF4, 0xDC);
    private static readonly SolidColorBrush WarningNoticeBorder = FreezeNoticeBrush(0xE6, 0xD3, 0xAB);
    private static readonly SolidColorBrush InfoNoticeBackground = FreezeNoticeBrush(0xEA, 0xF3, 0xFF);
    private static readonly SolidColorBrush InfoNoticeBorder = FreezeNoticeBrush(0xB6, 0xD4, 0xFE);

    private sealed record TransientActionNotice(string Message, OperationalNoticeCategory Category,
        long? AssociatedOperationErrorGeneration);
    private sealed record InformationalNoticeState(string Summary, bool Dismissible, string? Details);

    private string? retainedWritingNavigationFeedback;
    private TransientActionNotice? transientActionNotice;
    private InformationalNoticeState? informationalNotice;
    private (long Generation, string Error)? dismissedSynchronizationError;
    private (long Generation, string Error)? dismissedOperationError;
    private (long Generation, string Message)? dismissedViewRecovery;
    private (long Generation, string Error)? dismissedViewPreferenceError;
    private (long Generation, string Error)? dismissedLayoutPreferenceError;
    private (long Generation, string Error)? dismissedWorkspacePreferenceError;
    private (long Generation, string Error)? dismissedUpdatePreferenceError;
    private string? importInlineReadError;

    internal OperationalNoticeSeverity? ActiveOperationalNoticeTone { get; private set; }

    private static SolidColorBrush FreezeNoticeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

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

    internal void ShowActionNotice(string? message, OperationalNoticeCategory category = OperationalNoticeCategory.OneOffAction)
    {
        if (string.IsNullOrEmpty(message)) return;
        long? associatedOpGen = null;
        if (workflow.OperationError is { } opError)
        {
            var firstLine = opError.Split('\n')[0];
            if (string.Equals(message, opError, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(firstLine) && message.Contains(firstLine, StringComparison.Ordinal)))
                associatedOpGen = workflow.OperationErrorGeneration;
        }
        transientActionNotice = new(message, category, associatedOpGen);
        StatusText.Text = message;
        ShowOperationalNotice();
    }

    internal void SetInformationalNotice(string? summary, bool dismissible = true, string? details = null)
    {
        informationalNotice = string.IsNullOrWhiteSpace(summary) ? null : new(summary, dismissible, details);
        ShowOperationalNotice();
    }

    private void ClearTransientNotice(params OperationalNoticeCategory[] categories)
    {
        var changed = false;
        foreach (var category in categories)
        {
            if (category == OperationalNoticeCategory.ClipboardCopy && profileCopyError is not null)
            {
                profileCopyError = null;
                changed = true;
            }
            if (transientActionNotice is { } active && active.Category == category)
            {
                if (active.AssociatedOperationErrorGeneration is { } gen &&
                    workflow.OperationError is { } opError &&
                    workflow.OperationErrorGeneration == gen)
                    dismissedOperationError = (gen, opError);
                transientActionNotice = null;
                if (category is OperationalNoticeCategory.NavigationOrTarget or OperationalNoticeCategory.BlockedAction)
                    retainedWritingNavigationFeedback = null;
                changed = true;
            }
        }
        if (changed) ShowOperationalNotice();
    }

    private void ResetTransientNoticesForWorkspaceOpen()
    {
        transientActionNotice = null;
        retainedWritingNavigationFeedback = null;
        profileCopyError = null;
        informationalNotice = null;
        dismissedSynchronizationError = null;
        dismissedOperationError = null;
        dismissedViewRecovery = null;
        dismissedViewPreferenceError = null;
        dismissedLayoutPreferenceError = null;
        dismissedWorkspacePreferenceError = null;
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

    private List<OperationalNoticeItem> CollectOperationalNoticeItems()
    {
        var items = new List<OperationalNoticeItem>();
        var localSave = workflow.LocalSave;
        var error = workflow.LocalSaveError;
        var retainedErrors = error?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var settingsOwnsOpeningRecovery = SettingsDisplaysOpeningRecovery;

        if (workflow.Synchronization.Error is null) dismissedSynchronizationError = null;
        if (workflow.OperationError is null) dismissedOperationError = null;
        if (workflow.ViewRecoveryFeedback is null) dismissedViewRecovery = null;
        if (workflow.ViewPreferenceFeedback is null) dismissedViewPreferenceError = null;
        if (workflow.LayoutPreferenceFeedback is null) dismissedLayoutPreferenceError = null;
        if (workspaceSettings.PreferenceError is null) dismissedWorkspacePreferenceError = null;
        if (updates?.PreferenceError is null) dismissedUpdatePreferenceError = null;

        // 1. Persistent local-save blockers (non-dismissible).
        if (localSave.EditsPaused)
        {
            var summary = localSave.Phase switch
            {
                Workflow.LocalSavePhase.Stalled =>
                    "Local save stalled after 3 seconds. Changes are NOT confirmed saved; editing is paused while browsing remains available.",
                Workflow.LocalSavePhase.Failed when localSave.Outcome == Workflow.LocalSaveOutcome.Committed =>
                    "Local revision committed, but evidence cleanup failed. Editing is paused; reconcile before retrying.",
                Workflow.LocalSavePhase.Failed =>
                    "Local save failed; changes are NOT saved locally. Editing is paused while browsing remains available. Reconcile before retrying.",
                _ =>
                    "Local save outcome is unknown; changes are NOT confirmed saved. Editing is paused while browsing remains available. Reconcile before retrying."
            };
            items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: false,
                OperationalNoticeCategory.PersistentBlocker,
                Details: localSave.Error ?? error ?? localSave.Message));
        }
        else if (localSave.Phase == Workflow.LocalSavePhase.Recovered && HasRetainedLocalFailure)
        {
            items.Add(new("Local saving recovered; retained drafts are NOT saved until retried or discarded.",
                OperationalNoticeSeverity.Warning, Dismissible: false,
                OperationalNoticeCategory.PersistentBlocker,
                Details: error ?? preferredNameSaveError ?? localSave.Message));
        }
        else if (error is not null)
        {
            foreach (var line in retainedErrors)
            {
                var separator = line.IndexOf(": ", StringComparison.Ordinal);
                var summary = separator < 0 ? line : line[..separator] + ".";
                var detail = separator < 0 && retainedErrors.Length == 1 ? null : error;
                items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: false,
                    OperationalNoticeCategory.PersistentBlocker, Details: detail));
            }
        }
        else if (workflow.HasFailedImport)
        {
            items.Add(new("Import failed; changes were NOT saved locally.",
                OperationalNoticeSeverity.Warning, Dismissible: false,
                OperationalNoticeCategory.PersistentBlocker, Details: workflow.Status));
        }

        // 2. Persistent open Workspace unavailable/incompatible blockers (not duplicated while Settings shows #191 WorkspaceStartupPanel).
        if (!settingsOwnsOpeningRecovery)
        {
            if (!workflow.IsWorkspaceCurrent && workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened)
            {
                var detail = !string.IsNullOrWhiteSpace(startupRestoreError) ? startupRestoreError
                    : !string.IsNullOrWhiteSpace(workflow.Compatibility.Guidance) ? workflow.Compatibility.Guidance
                    : WorkspaceFreshness.Text;
                items.Add(new("Workspace unavailable. Showing last validated information, if any.",
                    OperationalNoticeSeverity.Warning, Dismissible: false,
                    OperationalNoticeCategory.PersistentBlocker, Details: detail));
            }
            else if (failedWorkspaceOpen is not null && !workspaceOpenCancelled &&
                startupRestoreError?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } openFailure)
            {
                items.Add(new(openFailure, OperationalNoticeSeverity.Warning, Dismissible: false,
                    OperationalNoticeCategory.PersistentBlocker, Details: startupRestoreError));
            }
        }

        // 3. Synchronization divergence (persistent blocker) and non-diverged synchronization errors (dismissible).
        var sync = workflow.Synchronization;
        if (sync.Diverged)
        {
            var summary = sync.Error ?? "Workspace versions diverged. New edits are paused until you review and choose a complete version.";
            items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: false,
                OperationalNoticeCategory.PersistentBlocker, Details: sync.Summary));
        }
        else if (sync.Error is { } synchronizationError)
        {
            var dismissed = dismissedSynchronizationError is { } ds &&
                ds.Generation == sync.ErrorGeneration &&
                string.Equals(ds.Error, synchronizationError, StringComparison.Ordinal);
            if (!dismissed)
            {
                var lines = synchronizationError.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var summary = lines.FirstOrDefault() ?? synchronizationError;
                items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: true,
                    OperationalNoticeCategory.SynchronizationError,
                    Details: lines.Length > 1 ? synchronizationError : null));
            }
        }

        // 4. Dismissible transient action notices (blocked actions, unavailable targets, unrevealable People row, external links).
        if (transientActionNotice is { } actionNotice)
        {
            var lines = actionNotice.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var summary = lines.FirstOrDefault();
            if (!string.IsNullOrEmpty(summary) &&
                !retainedErrors.Contains(summary, StringComparer.Ordinal) &&
                !(error is not null && actionNotice.Message == retainedWritingNavigationFeedback))
            {
                items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: true,
                    actionNotice.Category, Details: lines.Length > 1 ? actionNotice.Message : null));
            }
        }

        // 5. Workflow operation errors (never healthy work, inline unreadable Import files, or duplicates).
        if (workflow.OperationError is { } opError)
        {
            var dismissed = dismissedOperationError is { } dop &&
                dop.Generation == workflow.OperationErrorGeneration &&
                string.Equals(dop.Error, opError, StringComparison.Ordinal);
            var suppressedOpeningFailure = settingsOwnsOpeningRecovery &&
                (!workflow.IsWorkspaceCurrent || opError == openingPreflightError);
            var suppressedInlineImportRead = workflow.IsImportOpen && importInlineReadError is not null &&
                string.Equals(opError, importInlineReadError, StringComparison.Ordinal);
            var suppressedDuplicateLocalSave = localSave.EditsPaused &&
                error is not null && error.Contains(opError, StringComparison.Ordinal);
            var suppressedDuplicateSync = sync.Error is not null &&
                (string.Equals(opError, sync.Summary, StringComparison.Ordinal) ||
                 string.Equals(opError, sync.Error, StringComparison.Ordinal));
            var suppressedByActionNotice = transientActionNotice is { } activeAction &&
                (activeAction.AssociatedOperationErrorGeneration == workflow.OperationErrorGeneration ||
                 string.Equals(activeAction.Message, opError, StringComparison.Ordinal));
            var lines = opError.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var feedbackLine = lines.FirstOrDefault();
            if (!dismissed && !suppressedOpeningFailure && !suppressedInlineImportRead &&
                !suppressedDuplicateLocalSave && !suppressedDuplicateSync && !suppressedByActionNotice &&
                !string.IsNullOrEmpty(feedbackLine) &&
                !retainedErrors.Contains(feedbackLine, StringComparer.Ordinal) &&
                !(error is not null && opError == retainedWritingNavigationFeedback))
            {
                items.Add(new(feedbackLine, OperationalNoticeSeverity.Warning, Dismissible: true,
                    OperationalNoticeCategory.OneOffAction, Details: lines.Length > 1 ? opError : null));
            }
        }

        // 6. Clipboard copy failure (dismissible, auto-cleared on next successful copy).
        if (profileCopyError is not null)
        {
            var lines = profileCopyError.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var summary = lines.FirstOrDefault() ?? profileCopyError;
            items.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: true,
                OperationalNoticeCategory.ClipboardCopy, Details: lines.Length > 1 ? profileCopyError : null));
        }

        // 7. Preference read/write failures (Workspace, view, pane, and update preferences: warm amber, dismissible, auto-cleared on successful write).
        static void AddPreferenceFailure(List<OperationalNoticeItem> target, string? message, long generation,
            (long Generation, string Error)? dismissed)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (dismissed is { } d && d.Generation == generation && string.Equals(d.Error, message, StringComparison.Ordinal))
                return;
            var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var summary = lines.FirstOrDefault() ?? message;
            target.Add(new(summary, OperationalNoticeSeverity.Warning, Dismissible: true,
                OperationalNoticeCategory.PreferenceError, Details: lines.Length > 1 ? message : null));
        }

        AddPreferenceFailure(items, workflow.ViewPreferenceFeedback, workflow.ViewPreferenceFeedbackGeneration,
            dismissedViewPreferenceError);
        AddPreferenceFailure(items, workflow.LayoutPreferenceFeedback, workflow.LayoutPreferenceFeedbackGeneration,
            dismissedLayoutPreferenceError);
        var standaloneWorkspacePrefError = workspaceSettings.PreferenceError is { } wsPref &&
            !string.Equals(wsPref, workflow.ViewPreferenceFeedback, StringComparison.Ordinal) &&
            !string.Equals(wsPref, workflow.LayoutPreferenceFeedback, StringComparison.Ordinal)
            ? wsPref : null;
        AddPreferenceFailure(items, standaloneWorkspacePrefError, workspaceSettings.PreferenceErrorGeneration,
            dismissedWorkspacePreferenceError);
        AddPreferenceFailure(items, updates?.PreferenceError, updates?.PreferenceErrorGeneration ?? 0,
            dismissedUpdatePreferenceError);

        // 8. Actionable/trust update failures (warm amber, dismissible) and active update install progress (soft blue, non-dismissible).
        CollectUpdateNoticeItems(items);

        // 9. Remembered Person/note unavailable recovery (soft blue informational, dismissible, auto-cleared on deliberate navigation).
        if (workflow.ViewRecoveryFeedback is { } viewRecovery)
        {
            var dismissed = dismissedViewRecovery is { } d &&
                d.Generation == workflow.ViewRecoveryFeedbackGeneration &&
                string.Equals(d.Message, viewRecovery, StringComparison.Ordinal);
            if (!dismissed)
            {
                var lines = viewRecovery.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var summary = lines.FirstOrDefault() ?? viewRecovery;
                items.Add(new(summary, OperationalNoticeSeverity.Info, Dismissible: true,
                    OperationalNoticeCategory.RememberedViewRecovery,
                    Details: lines.Length > 1 ? viewRecovery : null));
            }
        }

        // 10. Informational notices (soft blue when only informational notices are active).
        if (informationalNotice is { } info)
        {
            items.Add(new(info.Summary, OperationalNoticeSeverity.Info, info.Dismissible,
                OperationalNoticeCategory.Informational, Details: info.Details));
        }

        return items;
    }

    private void ShowOperationalNotice()
    {
        var items = CollectOperationalNoticeItems();
        var summaryText = string.Join("\n", items.Select(item => item.Summary).Distinct(StringComparer.Ordinal));
        NoticeSummary.Text = summaryText;
        LocalWritingDetails.Text = workflow.LocalSaveError ?? "";
        var visible = items.Count > 0;
        OperationalNotice.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // Two restrained tones: warm amber when any warning/error/blocker is active, soft blue when only Info notices are active.
        if (visible)
        {
            var warning = items.Any(item => item.Severity == OperationalNoticeSeverity.Warning);
            ActiveOperationalNoticeTone = warning ? OperationalNoticeSeverity.Warning : OperationalNoticeSeverity.Info;
            OperationalNotice.Background = warning ? WarningNoticeBackground : InfoNoticeBackground;
            OperationalNotice.BorderBrush = warning ? WarningNoticeBorder : InfoNoticeBorder;
        }
        else
        {
            ActiveOperationalNoticeTone = null;
            OperationalNotice.Background = WarningNoticeBackground;
            OperationalNotice.BorderBrush = WarningNoticeBorder;
        }

        // Contextual direct actions only.
        var unavailableOrFailedOpen = !SettingsDisplaysOpeningRecovery && (failedWorkspaceOpen is not null ||
            !workflow.IsWorkspaceCurrent && workflow.Compatibility.State != Workflow.WorkspaceCompatibilityState.NotOpened);
        NoticeRetryButton.Visibility = unavailableOrFailedOpen || workflow.LocalSave.EditsPaused
            ? Visibility.Visible : Visibility.Collapsed;
        NoticeRetryButton.IsEnabled = RetryWorkspaceButton.IsEnabled = !workPending && !updateHandoffPending &&
            workflow.LocalSave.OutstandingRequests == 0;

        NoticeChooseWorkspaceButton.Visibility = unavailableOrFailedOpen ? Visibility.Visible : Visibility.Collapsed;
        NoticeChooseWorkspaceButton.IsEnabled = !workPending && !openingViewPending && !updateHandoffPending &&
            workflow.LocalSave.OutstandingRequests == 0;

        var sync = workflow.Synchronization;
        NoticeReviewVersionsButton.Visibility = sync.Diverged ? Visibility.Visible : Visibility.Collapsed;
        NoticeReviewVersionsButton.IsEnabled = !synchronizationPending && !workflow.IsSynchronizing &&
            !updateHandoffPending && sync.Folder is not null;

        var allDismissible = visible && items.All(item => item.Dismissible);
        DismissNoticeButton.Visibility = allDismissible ? Visibility.Visible : Visibility.Collapsed;
        DismissNoticeButton.IsEnabled = allDismissible;

        NoticeSecondaryActions.Visibility = DiscardImportButton.Visibility == Visibility.Visible ||
            RetryProfileButton.Visibility == Visibility.Visible ||
            DiscardProfileButton.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

        // Collapsed Details expander shown only when diagnostic/technical text exists beyond the single-line summary.
        var extraDetails = items
            .Select(item => item.Details)
            .Where(detail => !string.IsNullOrWhiteSpace(detail) &&
                !string.Equals(detail!.Trim(), summaryText.Trim(), StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var hasAdditionalDetails = visible && (extraDetails.Length > 0 ||
            !string.IsNullOrWhiteSpace(LocalWritingDetails.Text) &&
            !string.Equals(LocalWritingDetails.Text.Trim(), summaryText.Trim(), StringComparison.Ordinal));
        var supplemental = extraDetails
            .Where(detail =>
                (string.IsNullOrEmpty(LocalWritingDetails.Text) || !LocalWritingDetails.Text.Contains(detail!, StringComparison.Ordinal)) &&
                (string.IsNullOrEmpty(StatusText.Text) || !StatusText.Text.Contains(detail!, StringComparison.Ordinal)) &&
                (string.IsNullOrEmpty(WorkflowActivity.Text) || !WorkflowActivity.Text.Contains(detail!, StringComparison.Ordinal)) &&
                (string.IsNullOrEmpty(WorkspaceFreshness.Text) || !WorkspaceFreshness.Text.Contains(detail!, StringComparison.Ordinal)))
            .ToArray();
        NoticeExtraDetails.Text = string.Join("\n", supplemental);
        NoticeExtraDetails.Visibility = NoticeExtraDetails.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OperationalDetails.Visibility = hasAdditionalDetails ? Visibility.Visible : Visibility.Collapsed;
        if (!hasAdditionalDetails) OperationalDetails.IsExpanded = false;

        UpdateWorkspaceSaveStatus();
    }

    private void DismissOperationalNotice(object sender, RoutedEventArgs e)
    {
        var items = CollectOperationalNoticeItems();
        if (items.Count == 0 || items.Any(item => !item.Dismissible)) return;

        // Dismissing never acknowledges external conflicts, discards retained drafts, or mutates Workspace state.
        transientActionNotice = null;
        retainedWritingNavigationFeedback = null;
        profileCopyError = null;
        if (informationalNotice is { Dismissible: true })
            informationalNotice = null;
        if (workflow.Synchronization is { Diverged: false, Error: { } syncError } sync)
            dismissedSynchronizationError = (sync.ErrorGeneration, syncError);
        if (workflow.OperationError is { } opError)
            dismissedOperationError = (workflow.OperationErrorGeneration, opError);
        if (workflow.ViewRecoveryFeedback is { } viewRecovery)
            dismissedViewRecovery = (workflow.ViewRecoveryFeedbackGeneration, viewRecovery);
        if (workflow.ViewPreferenceFeedback is { } viewPrefError)
            dismissedViewPreferenceError = (workflow.ViewPreferenceFeedbackGeneration, viewPrefError);
        if (workflow.LayoutPreferenceFeedback is { } layoutPrefError)
            dismissedLayoutPreferenceError = (workflow.LayoutPreferenceFeedbackGeneration, layoutPrefError);
        if (workspaceSettings.PreferenceError is { } wsPrefError)
            dismissedWorkspacePreferenceError = (workspaceSettings.PreferenceErrorGeneration, wsPrefError);
        if (updates?.PreferenceError is { } updatePrefError)
            dismissedUpdatePreferenceError = (updates.PreferenceErrorGeneration, updatePrefError);
        DismissUpdateNotices();
        ShowOperationalNotice();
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
            ShowActionNotice("Workspace validation waits while the safe update handoff is in progress. Settings remain available.",
                OperationalNoticeCategory.BlockedAction);
            return;
        }
        if (workPending) return;
        ClearTransientNotice(OperationalNoticeCategory.BlockedAction);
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
