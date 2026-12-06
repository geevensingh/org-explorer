using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace OrgExplorer.Desktop;

internal enum WorkspaceSaveStatusState { Blank, Saved, Saving, Warning }

public partial class WorkspaceSaveStatusIndicator : UserControl
{
    private WorkspaceSaveStatusState currentState = WorkspaceSaveStatusState.Blank;
    private bool spinning;

    public WorkspaceSaveStatusIndicator()
    {
        InitializeComponent();
        Show(WorkspaceSaveStatusState.Blank, "Workspace save status: No Workspace open", tooltip: null);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && currentState == WorkspaceSaveStatusState.Saving) StartSpinner();
            else if (!IsVisible) StopSpinner();
        };
        Unloaded += (_, _) => StopSpinner();
    }

    internal WorkspaceSaveStatusState State => currentState;

    internal void Show(WorkspaceSaveStatusState state, string accessibleName, string? tooltip)
    {
        currentState = state;
        SavedIcon.Visibility = state == WorkspaceSaveStatusState.Saved ? Visibility.Visible : Visibility.Collapsed;
        SavingIcon.Visibility = state == WorkspaceSaveStatusState.Saving ? Visibility.Visible : Visibility.Collapsed;
        WarningIcon.Visibility = state == WorkspaceSaveStatusState.Warning ? Visibility.Visible : Visibility.Collapsed;
        if (state == WorkspaceSaveStatusState.Saving && IsVisible) StartSpinner();
        else StopSpinner();
        ToolTip = state == WorkspaceSaveStatusState.Blank ? null : tooltip;
        AutomationProperties.SetName(this, accessibleName);
        AutomationProperties.SetItemStatus(this, state.ToString());
        AutomationProperties.SetHelpText(this, state == WorkspaceSaveStatusState.Warning ? tooltip ?? "" : "");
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

    private sealed class IndicatorPeer(WorkspaceSaveStatusIndicator owner) : FrameworkElementAutomationPeer(owner)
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
