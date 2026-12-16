using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    public static RoutedUICommand FocusSearchCommand { get; } =
        new("Focus local search", nameof(FocusSearchCommand), typeof(MainWindow));
    public static RoutedUICommand NavigatePersonBackCommand { get; } =
        new("Back to previous Person", nameof(NavigatePersonBackCommand), typeof(MainWindow));
    public static RoutedUICommand NavigatePersonForwardCommand { get; } =
        new("Forward to next Person", nameof(NavigatePersonForwardCommand), typeof(MainWindow));

    private bool IsWindowShortcutBlocked =>
        openingViewPending ||
        ExitDecision.Visibility == Visibility.Visible ||
        ComponentDispatcher.IsThreadModal ||
        OwnedWindows.Cast<Window>().Any(window => window.IsVisible);

    private DependencyObject? EffectiveShortcutSource(object? source)
    {
        if (source is DependencyObject element && !ReferenceEquals(element, this))
            return element;
        return (Keyboard.FocusedElement as DependencyObject) ??
            (FocusManager.GetFocusedElement(this) as DependencyObject) ??
            source as DependencyObject;
    }

    internal static DependencyObject? GetParentObject(DependencyObject current) =>
        current is Visual or Visual3D
            ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    private bool HasOpenTransientPopup(object? source)
    {
        if (preferredNameEditing || PreferredNamePopup.IsOpen ||
            ManagerChoices.IsDropDownOpen ||
            PersonMoreMenu.IsSubmenuOpen || PersonMoreMenu.IsKeyboardFocusWithin)
            return true;
        for (var current = EffectiveShortcutSource(source); current is not null; current = GetParentObject(current))
        {
            if (current is ComboBox { IsDropDownOpen: true } ||
                current is MenuItem { IsSubmenuOpen: true } ||
                current is MenuBase ||
                current is ContextMenu { IsOpen: true })
                return true;
        }
        return false;
    }

    private bool IsSearchSource(object? source)
    {
        for (var current = EffectiveShortcutSource(source); current is not null; current = GetParentObject(current))
        {
            if (ReferenceEquals(current, SearchQuery) ||
                ReferenceEquals(current, ClearSearchButton) ||
                ReferenceEquals(current, SearchPanel))
                return true;
        }
        return false;
    }

    private bool IsInlineEditingSource(object? source)
    {
        for (var current = EffectiveShortcutSource(source); current is not null; current = GetParentObject(current))
        {
            if (ReferenceEquals(current, ProfileForm)) return true;
            if (current is TextBox { IsReadOnly: false } textBox && !ReferenceEquals(textBox, SearchQuery))
                return true;
        }
        return false;
    }

    private bool CanFocusSearch(object? source)
    {
        if (IsWindowShortcutBlocked || HasOpenTransientPopup(source) || PeopleSearchWorkBlocked)
            return false;
        if (ExplorerChrome.Visibility != Visibility.Visible ||
            SearchQuery.Visibility != Visibility.Visible || !SearchQuery.IsEnabled)
            return false;
        if (SettingsPanel.Visibility == Visibility.Visible && !workflow.IsWorkspaceCurrent)
            return false;
        if (workflow.IsImportOpen && workPending)
            return false;
        return true;
    }

    private void FocusSearchQuery(bool selectAll)
    {
        FocusManager.SetFocusedElement(this, SearchQuery);
        if (IsVisible) SearchQuery.Focus();
        if (selectAll && SearchQuery.Text.Length > 0) SearchQuery.SelectAll();
    }

    private void ExecuteFocusSearch()
    {
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            UpdateMainViews();
            ShowOperationalNotice();
        }
        if (workflow.IsImportOpen)
            ShowPeopleView(this, new RoutedEventArgs());
        if (ExplorerPanel.Visibility != Visibility.Visible) return;
        if (!wideWorkspace && !workflow.PeopleNavigation.IsBrowsing && !workflow.PeopleNavigation.OverlayOpen)
        {
            workflow.ShowPeopleOverlay(true);
            UpdatePeopleNavigation();
        }
        FocusSearchQuery(selectAll: true);
    }

    private void CanFocusSearchCommand(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanFocusSearch(e.OriginalSource);
        e.Handled = true;
    }

    private void ExecuteFocusSearchCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (!CanFocusSearch(e.OriginalSource)) return;
        ExecuteFocusSearch();
        e.Handled = true;
    }

    private bool CanHandleHistoryShortcut(object? source) =>
        !IsWindowShortcutBlocked && PersonHistoryViewActive && !HasOpenTransientPopup(source);

    private void CanNavigatePersonBackCommand(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanHandleHistoryShortcut(e.OriginalSource) && CanUsePersonHistory && workflow.CanNavigateBack;
        e.Handled = true;
    }

    private void ExecuteNavigatePersonBackCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (!CanHandleHistoryShortcut(e.OriginalSource)) return;
        NavigatePersonHistory(forward: false);
        e.Handled = true;
    }

    private void CanNavigatePersonForwardCommand(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanHandleHistoryShortcut(e.OriginalSource) && CanUsePersonHistory && workflow.CanNavigateForward;
        e.Handled = true;
    }

    private void ExecuteNavigatePersonForwardCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (!CanHandleHistoryShortcut(e.OriginalSource)) return;
        NavigatePersonHistory(forward: true);
        e.Handled = true;
    }

    private void HandleWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        // Intercept Ctrl+F/Ctrl+K before FlowDocumentScrollViewer's built-in ApplicationCommands.Find.
        if (modifiers == ModifierKeys.Control && key is Key.F or Key.K)
        {
            if (CanFocusSearch(e.OriginalSource))
            {
                e.Handled = true;
                if (!e.IsRepeat) ExecuteFocusSearch();
            }
            return;
        }

        if (modifiers == ModifierKeys.Alt && key is Key.Left or Key.Right)
        {
            if (CanHandleHistoryShortcut(e.OriginalSource))
            {
                e.Handled = true;
                if (!e.IsRepeat) NavigatePersonHistory(forward: key == Key.Right);
            }
            return;
        }

        if (modifiers != ModifierKeys.None || key != Key.Escape || e.IsRepeat) return;
        if (IsWindowShortcutBlocked || HasOpenTransientPopup(e.OriginalSource)) return;

        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            ToggleSettings(sender, e);
            return;
        }

        if (workflow.IsImportOpen && ImportPanel.Visibility == Visibility.Visible)
        {
            if (workPending) return;
            e.Handled = true;
            ShowPeopleView(sender, e);
            FocusSearchQuery(selectAll: false);
            return;
        }

        if (workflow.PeopleNavigation.OverlayOpen)
        {
            e.Handled = true;
            ClosePeople(sender, e);
            return;
        }

        if (ExplorerPanel.Visibility == Visibility.Visible && SearchQuery.IsEnabled &&
            ((IsSearchSource(e.OriginalSource) && SearchQuery.Text.Length > 0) ||
             (!workflow.PeopleNavigation.IsBrowsing && !IsInlineEditingSource(e.OriginalSource))))
        {
            e.Handled = true;
            ClearSearch(sender, e);
        }
    }
}
