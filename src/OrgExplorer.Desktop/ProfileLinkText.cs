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
    public ProfileLinkText()
    {
        Focusable = false;
        KeyboardNavigation.SetIsTabStop(this, false);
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
        value.SetValue(CanOpenPropertyKey, canOpen);
        value.Cursor = canOpen ? Cursors.Hand : null;
        value.Focusable = canOpen;
        KeyboardNavigation.SetIsTabStop(value, canOpen);
    }

    private void RequestOpen()
    {
        if (CanOpen && IsEnabled) RaiseEvent(new RoutedEventArgs(OpenRequestedEvent));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!CanOpen || !IsEnabled) return;
        if (IsVisible) Focus();
        RequestOpen();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Enter or Key.Space) || !CanOpen || !IsEnabled) return;
        e.Handled = true;
        if (!e.IsRepeat) RequestOpen();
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
            owner.Dispatcher.BeginInvoke(owner.RequestOpen, DispatcherPriority.Input);
        }
    }
}
