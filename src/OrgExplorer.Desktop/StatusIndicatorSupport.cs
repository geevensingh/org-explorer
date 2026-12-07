using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace OrgExplorer.Desktop;

internal sealed class StatusIndicatorSpinner(FrameworkElement owner, RotateTransform rotation)
{
    private bool spinning;

    public void Sync(bool active)
    {
        if (active && owner.IsVisible) Start();
        else Stop();
    }

    public void Start()
    {
        if (spinning || !owner.IsVisible) return;
        spinning = true;
        var animation = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(1100)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        rotation.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    public void Stop()
    {
        if (!spinning) return;
        spinning = false;
        rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        rotation.Angle = 0;
    }
}

internal sealed class StatusIndicatorAutomationPeer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    protected override string GetLocalizedControlTypeCore() => "status indicator";
    protected override bool IsControlElementCore() => true;
    protected override bool IsContentElementCore() => true;
    protected override bool IsKeyboardFocusableCore() => false;
    protected override string GetNameCore() => AutomationProperties.GetName(Owner);
    protected override string GetHelpTextCore() => AutomationProperties.GetHelpText(Owner);
    public override object? GetPattern(PatternInterface patternInterface) => null;
}

internal static class StatusIndicatorPresentation
{
    public static void Apply(FrameworkElement control, string itemStatus, string accessibleName,
        string? tooltip, bool isBlank, bool isWarning)
    {
        control.ToolTip = isBlank ? null : tooltip;
        AutomationProperties.SetName(control, accessibleName);
        AutomationProperties.SetItemStatus(control, itemStatus);
        AutomationProperties.SetHelpText(control, isWarning ? tooltip ?? "" : "");
    }
}
