using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace OrgExplorer.Desktop;

public sealed class ProfileLinkText : TextBlock
{
    private bool mousePressActive;

    public ProfileLinkText()
    {
        Focusable = false;
        KeyboardNavigation.SetIsTabStop(this, false);
        IsEnabledChanged += (_, _) => CancelMousePress();
    }

    public static readonly DependencyProperty LinkUrlProperty = DependencyProperty.Register(
        nameof(LinkUrl), typeof(string), typeof(ProfileLinkText), new PropertyMetadata(null, LinkUrlChanged));
    private static readonly DependencyPropertyKey CanOpenPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CanOpen), typeof(bool), typeof(ProfileLinkText), new PropertyMetadata(false));
    public static readonly DependencyProperty CanOpenProperty = CanOpenPropertyKey.DependencyProperty;

    public string? LinkUrl
    {
        get => (string?)GetValue(LinkUrlProperty);
        set => SetValue(LinkUrlProperty, value);
    }

    public bool CanOpen => (bool)GetValue(CanOpenProperty);

    public static readonly RoutedEvent OpenRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ProfileLinkText));

    public event RoutedEventHandler OpenRequested
    {
        add => AddHandler(OpenRequestedEvent, value);
        remove => RemoveHandler(OpenRequestedEvent, value);
    }

    private static void LinkUrlChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var value = (ProfileLinkText)sender;
        var canOpen = !string.IsNullOrEmpty(value.LinkUrl);
        value.CancelMousePress();
        value.SetValue(CanOpenPropertyKey, canOpen);
        value.Cursor = canOpen ? Cursors.Hand : null;
        value.Focusable = canOpen;
        KeyboardNavigation.SetIsTabStop(value, canOpen);
    }

    private void CancelMousePress()
    {
        mousePressActive = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void RequestOpen(string? expectedUrl)
    {
        if (CanOpen && IsEnabled && !string.IsNullOrEmpty(expectedUrl) &&
            string.Equals(LinkUrl, expectedUrl, StringComparison.Ordinal))
            RaiseEvent(new RoutedEventArgs(OpenRequestedEvent));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!CanOpen || !IsEnabled) return;
        mousePressActive = true;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        CancelMousePress();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        mousePressActive = false;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var wasPressed = mousePressActive;
        var captured = IsMouseCaptured;
        CancelMousePress();
        if (!wasPressed || !CanOpen || !IsEnabled) return;
        if (captured && !new Rect(RenderSize).Contains(e.GetPosition(this))) return;
        if (IsVisible) Focus();
        RequestOpen(LinkUrl);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Enter or Key.Space) || !CanOpen || !IsEnabled) return;
        e.Handled = true;
        if (!e.IsRepeat) RequestOpen(LinkUrl);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LinkPeer(this);

    private sealed class LinkPeer(ProfileLinkText owner) : TextBlockAutomationPeer(owner), IInvokeProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke && owner.CanOpen ? this : base.GetPattern(patternInterface);

        protected override AutomationControlType GetAutomationControlTypeCore() =>
            owner.CanOpen ? AutomationControlType.Hyperlink : AutomationControlType.Text;

        protected override bool IsEnabledCore() => owner.CanOpen && base.IsEnabledCore();

        public void Invoke()
        {
            if (!owner.CanOpen || !IsEnabled()) throw new ElementNotEnabledException();
            var requestedUrl = owner.LinkUrl;
            owner.Dispatcher.BeginInvoke(() => owner.RequestOpen(requestedUrl), DispatcherPriority.Input);
        }
    }
}
