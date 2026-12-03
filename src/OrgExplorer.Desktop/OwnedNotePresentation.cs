using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

internal sealed class OwnedNotePresentation(NoteScope scope)
{
    private (WorkspaceViewModel Workflow, WorkspaceCompatibility Workspace, OwnedNote Note, NoteDraft Basis)? committedWriting;

    internal required TextBlock Status { get; init; }
    internal required TextBlock Kind { get; init; }
    internal required TextBlock Heading { get; init; }
    internal required Button Designate { get; init; }
    internal required Button Ongoing { get; init; }
    internal required Button New { get; init; }
    internal required TextBlock Empty { get; init; }
    internal required TextBlock EmptyBody { get; init; }
    internal required TextBlock OperationStatus { get; init; }
    internal required FrameworkElement Surface { get; init; }

    internal static bool NoteRequiresAttention(WorkspaceViewModel workflow, bool hasRetainedDraft, RetainedNoteDraft? retained) =>
        retained?.Error is not null ||
        hasRetainedDraft && (workflow.LocalSave.EditsPaused ||
            workflow.LocalSave.Phase == LocalSavePhase.Recovered ||
            !workflow.IsWorkspaceCurrent ||
            retained is null);

    internal void ShowOperationStatus(string message, bool requiresAttention = true)
    {
        OperationStatus.Text = message;
        OperationStatus.Visibility = requiresAttention && message.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(Surface, message);
    }

    internal void ShowOperationStatus(WorkspaceViewModel workflow, bool retainedDraft, RetainedNoteDraft? retained)
    {
        var machineStatus = workflow.LocalSaveError ?? workflow.Status;
        AutomationProperties.SetItemStatus(Surface, machineStatus);
        if (!NoteRequiresAttention(workflow, retainedDraft, retained))
        {
            OperationStatus.Text = workflow.Status;
            OperationStatus.Visibility = Visibility.Collapsed;
            return;
        }
        OperationStatus.Text = FormatConciseNoteFailure(workflow, retained);
        OperationStatus.Visibility = Visibility.Visible;
    }

    private static string FormatConciseNoteFailure(WorkspaceViewModel workflow, RetainedNoteDraft? retained)
    {
        if (workflow.LocalSave.Phase == LocalSavePhase.Stalled)
            return "This note save stalled after 3 seconds — changes are NOT confirmed saved yet.";
        if (workflow.LocalSave.Phase == LocalSavePhase.Indeterminate)
            return "This note save outcome is unknown — changes are NOT confirmed saved. Reconcile before retrying or discarding.";
        if (retained?.Error is { } error)
        {
            if (error.Contains("must be nonblank", StringComparison.OrdinalIgnoreCase))
                return "Note title cannot be blank — changes are NOT saved locally.";
            if (error.Contains("changed externally", StringComparison.OrdinalIgnoreCase))
                return "This note changed externally — changes are NOT saved locally. Discard draft before editing the delivered note.";
            if (error.Contains("did not commit", StringComparison.OrdinalIgnoreCase))
                return "Original note save did not commit — changes are NOT saved locally. Retry local save or discard draft.";
            return "Could not save this note — changes are NOT saved locally. Retry local save or discard draft.";
        }
        if (!workflow.IsWorkspaceCurrent)
            return "Workspace is unavailable — note changes are NOT saved locally.";
        return "Note draft is retained and NOT saved locally. Retry local save or discard draft.";
    }

    internal void ShowAcceptedWriting(WorkspaceViewModel workflow, OwnedNotesView view)
    {
        string? fingerprint = null;
        if (workflow.CanEditLocalWorkspace &&
            view.SelectedNote is { } note && view.OwnerEmail == note.OwnerEmail)
        {
            var retained = workflow.GetRetainedNoteDraft(scope, note.Id);
            var basis = retained?.Basis;
            if (retained is null)
            {
                var workspace = workflow.Compatibility;
                if (committedWriting is not { } cached || !ReferenceEquals(cached.Workflow, workflow) ||
                    !ReferenceEquals(cached.Workspace, workspace) || cached.Note != note)
                {
                    basis = workflow.BeginNoteDraft(scope, note.OwnerEmail, note.Id);
                    committedWriting = basis is null ? null : (workflow, workspace, note, basis);
                }
                else basis = cached.Basis;
            }
            else committedWriting = null;
            if (retained?.Error is null && basis?.Scope == scope && basis.Id == note.Id &&
                basis.OwnerEmail == note.OwnerEmail)
                fingerprint = basis.AcceptedWritingFingerprint;
        }
        else committedWriting = null;
        AutomationProperties.SetHelpText(Surface, fingerprint ?? "");
    }

    internal void Show(OwnedNotesView view, bool workspaceCurrent, bool retainedDraft)
    {
        Status.Text = view.IsEmpty ? "" : view.Feedback;
        Status.Visibility = Status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Empty.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        New.Content = view.IsEmpty ? $"Write a {scope} note" : $"New {scope} note";
        New.IsEnabled = view.OwnerEmail is not null && workspaceCurrent;
        EmptyBody.Visibility = view.SelectedNote is not null && !view.IsEditing && !retainedDraft &&
            string.IsNullOrWhiteSpace(view.SelectedNote.Markdown) ? Visibility.Visible : Visibility.Collapsed;
        EmptyBody.Text = view.SelectedNote?.Archived == true
            ? "This archived note is empty. Restore it to start writing."
            : "This note is empty. Choose Edit to start writing.";
        Kind.Text = view.SelectedNote is null ? "" :
            (view.IsOngoing ? $"Ongoing {scope} note" : $"Other {scope} note") +
            (view.SelectedNote.Archived ? " - Archived" : "");
        Heading.Visibility = Kind.Visibility = view.SelectedNote is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetHelpText(Heading, view.SelectedNote?.Id.ToString() ?? "");
        Designate.Visibility = view.SelectedNote is { Archived: false } ? Visibility.Visible : Visibility.Collapsed;
        Designate.IsEnabled = workspaceCurrent;
        Ongoing.Visibility = view.OngoingNoteId is not null && !view.IsOngoing ? Visibility.Visible : Visibility.Collapsed;
        Ongoing.IsEnabled = view.Notes.Any(n => n.Id == view.OngoingNoteId && !n.Archived);
    }
}
