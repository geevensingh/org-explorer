using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace OrgExplorer.Desktop;

internal enum WorkspaceSaveStatusState { Blank, Saved, Saving, Warning }

public partial class WorkspaceSaveStatusIndicator : UserControl
{
    private WorkspaceSaveStatusState currentState = WorkspaceSaveStatusState.Blank;
    private readonly StatusIndicatorSpinner spinner;

    public WorkspaceSaveStatusIndicator()
    {
        InitializeComponent();
        spinner = new(this, SpinnerRotation);
        Show(WorkspaceSaveStatusState.Blank, "Workspace save status: No Workspace open", tooltip: null);
        IsVisibleChanged += (_, _) => spinner.Sync(currentState == WorkspaceSaveStatusState.Saving);
        Unloaded += (_, _) => spinner.Stop();
    }

    internal WorkspaceSaveStatusState State => currentState;

    internal void Show(WorkspaceSaveStatusState state, string accessibleName, string? tooltip)
    {
        currentState = state;
        SavedIcon.Visibility = state == WorkspaceSaveStatusState.Saved ? Visibility.Visible : Visibility.Collapsed;
        SavingIcon.Visibility = state == WorkspaceSaveStatusState.Saving ? Visibility.Visible : Visibility.Collapsed;
        WarningIcon.Visibility = state == WorkspaceSaveStatusState.Warning ? Visibility.Visible : Visibility.Collapsed;
        spinner.Sync(state == WorkspaceSaveStatusState.Saving);
        StatusIndicatorPresentation.Apply(this, state.ToString(), accessibleName, tooltip,
            isBlank: state == WorkspaceSaveStatusState.Blank, isWarning: state == WorkspaceSaveStatusState.Warning);
    }

    internal void StopSpinner() => spinner.Stop();

    protected override AutomationPeer OnCreateAutomationPeer() => new StatusIndicatorAutomationPeer(this);
}
