using System.Windows;
using System.Windows.Input;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private string? preferredNameOwner;
    private PersonProfile? displayedPreferredNameBase;
    private PersonProfile? preferredNameBasis;
    private readonly Dictionary<string, PersonProfile> pendingPreferredNameCancellations = new(StringComparer.OrdinalIgnoreCase);
    private bool preferredNameEditing;
    private bool preferredNameDirty;
    private bool preferredNameSavePending;
    private long preferredNameEntryVersion;
    private string? preferredNameSaveError;
    private bool HasPreferredNameDraft => preferredNameEditing && (preferredNameDirty || preferredNameSaveError is not null);
    private bool RetainsPersonDrafts => workflow.Compatibility.SupportsNonblockingNoteAutosave;

    private void LoadPreferredName(PersonProfile person)
    {
        if (!string.Equals(preferredNameOwner, person.Email, StringComparison.OrdinalIgnoreCase))
        {
            preferredNameOwner = person.Email;
            FinishPreferredNameEntry();
            if (RetainsPersonDrafts && workflow.GetPersonTextDraft(person.Email, PersonTextField.PreferredName) is { } retained)
            {
                preferredNameBasis = retained.Basis;
                PreferredName.Text = retained.Value ?? "";
                preferredNameDirty = retained.Value != retained.Basis.PreferredName;
                preferredNameSaveError = retained.Error;
                SetPreferredNameEditing(true);
            }
        }
        var action = person.PreferredName is null ? "Add preferred name" : "Edit preferred name";
        System.Windows.Automation.AutomationProperties.SetName(EditPreferredNameButton, action);
        EditPreferredNameButton.ToolTip = action;
        if (!preferredNameEditing)
        {
            displayedPreferredNameBase = person;
            PreferredName.Text = person.PreferredName ?? "";
        }
        PreferredNameContext.IsEnabled = CanEditCurrentWorkspace;
        UpdatePreferredNameActions();
    }

    private void SetPreferredNameEditing(bool editing)
    {
        // A restored entry is a new generation, not the entry an earlier Cancel dismissed.
        if (editing && preferredNameOwner is { } owner)
            pendingPreferredNameCancellations.Remove(owner);
        preferredNameEditing = editing;
        PreferredNameEditorPanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        // Invisible compiled-control checks must not create the Popup's native window.
        PreferredNamePopup.IsOpen = editing && IsVisible;
        UpdatePreferredNameActions();
    }

    private void EditPreferredName(object sender, RoutedEventArgs e)
    {
        if (selectedEmail is null || !CanEditCurrentWorkspace || workPending) return;
        if (preferredNameEditing) return;
        var retained = RetainsPersonDrafts
            ? workflow.GetPersonTextDraft(selectedEmail, PersonTextField.PreferredName) : null;
        preferredNameBasis = retained?.Basis ?? displayedPreferredNameBase;
        if (preferredNameBasis is null) return;
        preferredNameEntryVersion++;
        preferredNameDirty = retained is not null && retained.Value != retained.Basis.PreferredName;
        preferredNameSaveError = retained?.Error;
        loading = true;
        PreferredName.Text = retained is null
            ? preferredNameBasis.PreferredName ?? preferredNameBasis.DirectoryName ?? ""
            : retained.Value ?? "";
        loading = false;
        SetPreferredNameEditing(true);
        if (IsVisible)
            Dispatcher.BeginInvoke(() =>
            {
                if (!preferredNameEditing) return;
                PreferredName.Focus();
                PreferredName.SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private async void SavePreferredName(object sender, RoutedEventArgs e) => await SubmitPreferredName();

    private async Task SubmitPreferredName()
    {
        if (!preferredNameEditing || preferredNameBasis is not { } basis || workPending) return;
        var entry = preferredNameEntryVersion;
        var text = PreferredName.Text;
        var value = text.Length == 0 ? null : text;
        if (RetainsPersonDrafts)
            workflow.RetainPersonTextSubmission(basis, PersonTextField.PreferredName, value);
        preferredNameSavePending = true;
        PersonProfile? accepted;
        try
        {
            accepted = await RunWorkflowAsync(
                () => workflow.SavePersonTextDraft(basis, PersonTextField.PreferredName, value),
                "Saving Preferred name…", ordinarySave: true);
        }
        finally { preferredNameSavePending = false; }
        var returnFocus = entry == preferredNameEntryVersion && accepted is not null && PreferredName.Text == text;
        var currentEntry = entry == preferredNameEntryVersion;
        var restoredOwner = RetainsPersonDrafts && preferredNameEditing &&
            string.Equals(preferredNameOwner, basis.Email, StringComparison.OrdinalIgnoreCase);
        if (accepted is not null && (currentEntry || restoredOwner))
        {
            preferredNameBasis = accepted;
            preferredNameSaveError = null;
            if (currentEntry && PreferredName.Text == text) FinishPreferredNameEntry();
            else
            {
                preferredNameDirty = PreferredName.Text != (accepted.PreferredName ?? "");
                if (RetainsPersonDrafts && preferredNameDirty)
                    workflow.RetainPersonTextDraft(accepted, PersonTextField.PreferredName,
                        PreferredName.Text.Length == 0 ? null : PreferredName.Text);
            }
        }
        else if (!currentEntry)
        {
            // Dismissal cannot revoke an admitted write or acknowledge its durable conflict.
            if (!RetainsPersonDrafts) workflow.DiscardPersonTextDraft(basis, PersonTextField.PreferredName);
        }
        else preferredNameSaveError = workflow.Status;
        RefreshPeople();
        ShowStatus();
        if (returnFocus && IsVisible) EditPreferredNameButton.Focus();
    }

    private void FinishPreferredNameEntry()
    {
        preferredNameEntryVersion++;
        preferredNameBasis = null;
        preferredNameDirty = false;
        preferredNameSaveError = null;
        SetPreferredNameEditing(false);
    }

    private void CancelPreferredNameEntry()
    {
        if (!preferredNameEditing) return;
        var basis = preferredNameBasis;
        FinishPreferredNameEntry();
        if (workPending)
        {
            if (basis is not null && (!preferredNameSavePending || RetainsPersonDrafts))
                pendingPreferredNameCancellations[basis.Email] = basis;
            StatusText.Text = "Preferred-name entry closed. Admitted local work is still in progress; wait for its outcome.";
            return;
        }
        if (basis is not null) workflow.DiscardPersonTextDraft(basis, PersonTextField.PreferredName);
        RefreshPeople();
        ShowStatus();
    }

    private void CancelPreferredName(object sender, RoutedEventArgs e)
    {
        CancelPreferredNameEntry();
        if (IsVisible && !workPending) EditPreferredNameButton.Focus();
    }

    private void PreferredNameDismissed(object sender, EventArgs e)
    {
        if (!PreferredNamePopup.IsOpen && preferredNameEditing)
            CancelPreferredNameEntry();
    }

    private async void PreferredNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelPreferredName(sender, e);
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && PreferredName.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await SubmitPreferredName();
        }
    }

    private void UpdatePreferredNameActions()
    {
        var ownerUnavailable = preferredNameEditing && preferredNameOwner is { } owner &&
            workflow.GetRelationships(owner) is null;
        PreferredName.IsEnabled = preferredNameEditing && CanEditCurrentWorkspace &&
            (!workPending || preferredNameSavePending);
        SavePreferredNameButton.IsEnabled = preferredNameEditing && !workPending && CanEditCurrentWorkspace &&
            !ownerUnavailable;
        CancelPreferredNameButton.IsEnabled = preferredNameEditing;
        PreferredNameError.Text = ownerUnavailable
            ? "This Person is unavailable. Your entry is retained. Cancel to leave this entry."
            : preferredNameSaveError is null ? "" :
                "Could not save. Your entry is retained. See Details before retrying.";
        PreferredNameError.Visibility = PreferredNameError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetHelpText(PreferredNameError, preferredNameSaveError ?? PreferredNameError.Text);
        PreferredNameErrorDetails.Text = preferredNameSaveError ?? "";
        PreferredNameFailureDetails.Visibility = preferredNameSaveError is null ? Visibility.Collapsed : Visibility.Visible;
        if (preferredNameSaveError is null) PreferredNameFailureDetails.IsExpanded = false;
        UpdateWorkspaceSaveStatus();
    }
}
