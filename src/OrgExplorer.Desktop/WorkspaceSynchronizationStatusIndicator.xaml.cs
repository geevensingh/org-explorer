using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Animation;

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
    private bool spinning;

    public WorkspaceSynchronizationStatusIndicator()
    {
        InitializeComponent();
        Show(WorkspaceSynchronizationStatusState.Blank, "Synchronization status: No Workspace open", tooltip: null);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && currentState == WorkspaceSynchronizationStatusState.Syncing) StartSpinner();
            else if (!IsVisible) StopSpinner();
        };
        Unloaded += (_, _) => StopSpinner();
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
        if (state == WorkspaceSynchronizationStatusState.Syncing && IsVisible) StartSpinner();
        else StopSpinner();
        ToolTip = state == WorkspaceSynchronizationStatusState.Blank ? null : tooltip;
        AutomationProperties.SetName(this, accessibleName);
        AutomationProperties.SetItemStatus(this, state.ToString());
        AutomationProperties.SetHelpText(this, state == WorkspaceSynchronizationStatusState.Warning ? tooltip ?? "" : "");
    }

    private void StartSpinner()
    {
        if (spinning || !IsVisible) return;
        spinning = true;
        var animation = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(1100)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        SpinnerRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, animation);
    }

    internal void StopSpinner()
    {
        if (!spinning) return;
        spinning = false;
        SpinnerRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        SpinnerRotation.Angle = 0;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new IndicatorPeer(this);

    private sealed class IndicatorPeer(WorkspaceSynchronizationStatusIndicator owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override string GetLocalizedControlTypeCore() => "status indicator";
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
        protected override bool IsKeyboardFocusableCore() => false;
        protected override string GetNameCore() => AutomationProperties.GetName(owner);
        protected override string GetHelpTextCore() => AutomationProperties.GetHelpText(owner);
        public override object? GetPattern(PatternInterface patternInterface) => null;
    }
}
