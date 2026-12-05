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
            if (!TryLeaveLocalEdits(browsing: true)) return;
            if (!workflow.NavigateInheritedTeamNote(noteId))
            {
                ShowNavigationBlocked(workflow.Status);
                return;
            }
            if (NavigateTo(workflow.PeopleNavigation.SelectedEmail!, searchNavigation: true))
            {
                ClearSearchContext();
                TeamNotes.OpenNote(noteId);
                TeamNotes.BringIntoView();
                ShowStatus();
            }
        };
    }
}
