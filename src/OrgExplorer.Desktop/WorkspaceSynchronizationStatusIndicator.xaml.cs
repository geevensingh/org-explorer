using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace OrgExplorer.Desktop;

internal enum WorkspaceSynchronizationStatusState
{
    Blank,
    Published,
    WaitingToPublish,
    Syncing,
    NotConfigured,
    Warning
}

public partial class WorkspaceSynchronizationStatusIndicator : UserControl
{
    private WorkspaceSynchronizationStatusState currentState = WorkspaceSynchronizationStatusState.Blank;
    private readonly StatusIndicatorSpinner spinner;

    public WorkspaceSynchronizationStatusIndicator()
    {
        InitializeComponent();
        spinner = new(this, SpinnerRotation);
        Show(WorkspaceSynchronizationStatusState.Blank, "Synchronization status: No Workspace open", tooltip: null);
        IsVisibleChanged += (_, _) => spinner.Sync(currentState == WorkspaceSynchronizationStatusState.Syncing);
        Unloaded += (_, _) => spinner.Stop();
    }

    internal WorkspaceSynchronizationStatusState State => currentState;

    internal void Show(WorkspaceSynchronizationStatusState state, string accessibleName, string? tooltip)
    {
        currentState = state;
        PublishedIcon.Visibility = state == WorkspaceSynchronizationStatusState.Published ? Visibility.Visible : Visibility.Collapsed;
        WaitingIcon.Visibility = state == WorkspaceSynchronizationStatusState.WaitingToPublish ? Visibility.Visible : Visibility.Collapsed;
        SyncingIcon.Visibility = state == WorkspaceSynchronizationStatusState.Syncing ? Visibility.Visible : Visibility.Collapsed;
        NotConfiguredIcon.Visibility = state == WorkspaceSynchronizationStatusState.NotConfigured ? Visibility.Visible : Visibility.Collapsed;
        WarningIcon.Visibility = state == WorkspaceSynchronizationStatusState.Warning ? Visibility.Visible : Visibility.Collapsed;
        spinner.Sync(state == WorkspaceSynchronizationStatusState.Syncing);
        StatusIndicatorPresentation.Apply(this, state.ToString(), accessibleName, tooltip,
            isBlank: state == WorkspaceSynchronizationStatusState.Blank, isWarning: state == WorkspaceSynchronizationStatusState.Warning);
    }

    internal void StopSpinner() => spinner.Stop();

    protected override AutomationPeer OnCreateAutomationPeer() => new StatusIndicatorAutomationPeer(this);
}
