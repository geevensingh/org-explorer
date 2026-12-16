namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private void AttachTeamNotes()
    {
        TeamNotes.Attach(workflow, () =>
        {
            if (syncingNoteControls) return;
            SyncImportPreviewState();
            ShowStatus();
        });
        TeamNotes.OwnerRequested += noteId =>
        {
            if (PeopleSearchWorkBlocked)
            {
                TryLeaveLocalEdits();
                return;
            }
            if (!TryLeaveLocalEdits(browsing: true)) return;
            if (!workflow.NavigateInheritedTeamNote(noteId))
            {
                ShowNavigationBlocked(workflow.Status);
                return;
            }
            var ownerEmail = workflow.PeopleNavigation.SelectedEmail!;
            if (NavigateTo(ownerEmail, searchNavigation: true))
            {
                ClearSearchContext();
                TeamNotes.OpenNote(noteId);
                TeamNotes.BringIntoView();
                SyncArchivedPeopleVisibility();
                SchedulePeopleReveal(ownerEmail, PeopleRevealFocus.Preserve);
                ShowStatus();
            }
        };
    }
}
