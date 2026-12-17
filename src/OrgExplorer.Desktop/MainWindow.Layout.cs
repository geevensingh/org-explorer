using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private const double WideWorkspaceWidth = 960;
    private const double PeopleMinimum = 240;
    private const double PersonMinimum = 420;
    private const double DividerWidth = 8;
    private const double ArchivedPeopleMaxHeightCeiling = 220;
    private const double ArchivedPeopleMaxHeightShare = 0.40;
    private const double ArchivedPeopleHeaderFallbackHeight = 30;
    private bool wideWorkspace;
    private bool arrangingPanes;
    private bool draggingPane;
    private double paneResizeStartWidth;

    private void ResizeWorkspace(object sender, SizeChangedEventArgs e) => ArrangeWorkspace();
    private void ResizePersonBody(object sender, SizeChangedEventArgs e) => ArrangePersonBody();

    private void ResizeArchivedPeopleCap(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged) UpdateArchivedPeopleMaxHeight();
    }

    private void UpdateArchivedPeopleMaxHeight()
    {
        if (PeoplePanel is null || BrowsingPanel is null || ArchivedPeopleList is null ||
            PeoplePanel.Visibility != Visibility.Visible || BrowsingPanel.Visibility != Visibility.Visible ||
            !double.IsFinite(BrowsingPanel.ActualHeight) || BrowsingPanel.ActualHeight <= 0)
            return;

        // Derive available height from independent siblings and non-list disclosure chrome to avoid layout feedback loops.
        var reserved = VerticalFootprint(FavoritesSection) +
            VerticalFootprint(ReportingPopulationHeading) +
            ArchivedPeopleChromeHeight();
        var available = Math.Max(0, BrowsingPanel.ActualHeight - reserved);
        var cap = Math.Clamp(Math.Floor(available * ArchivedPeopleMaxHeightShare), 0, ArchivedPeopleMaxHeightCeiling);
        if (Math.Abs(ArchivedPeopleList.MaxHeight - cap) >= 0.5)
            ArchivedPeopleList.MaxHeight = cap;
    }

    private static double VerticalFootprint(FrameworkElement? element) =>
        element is null || element.Visibility != Visibility.Visible
            ? 0
            : element.ActualHeight + element.Margin.Top + element.Margin.Bottom;

    private double ArchivedPeopleChromeHeight()
    {
        var headerHeight = ArchivedPeopleDisclosure.Template?.FindName("HeaderToggle", ArchivedPeopleDisclosure) is ToggleButton { ActualHeight: > 0 } headerToggle
            ? headerToggle.ActualHeight
            : ArchivedPeopleHeaderFallbackHeight;
        return ArchivedPeopleSection.Margin.Top + ArchivedPeopleSection.Margin.Bottom +
            ArchivedPeopleSection.BorderThickness.Top + ArchivedPeopleSection.BorderThickness.Bottom +
            ArchivedPeopleSection.Padding.Top + ArchivedPeopleSection.Padding.Bottom +
            ArchivedPeopleDisclosure.Margin.Top + ArchivedPeopleDisclosure.Margin.Bottom +
            headerHeight +
            ArchivedPeopleList.Margin.Top + ArchivedPeopleList.Margin.Bottom;
    }

    private void ArrangeWorkspace()
    {
        if (PersonBody is null || arrangingPanes || draggingPane || ExplorerPanel.ActualWidth <= 0) return;
        arrangingPanes = true;
        try
        {
            EnsureTreeSizingWorkspace();
            var wide = ExplorerPanel.ActualWidth >= WideWorkspaceWidth;
            var transition = wide != wideWorkspace;
            if (transition)
            {
                if (workflow.PeopleNavigation.IsBrowsing && PeoplePanel.Visibility == Visibility.Visible)
                    RememberPeopleBrowsing();
                workflow.ShowPeopleOverlay(false);
            }
            wideWorkspace = wide;
            PeopleColumn.MinWidth = wide ? PeopleMinimum : 0;
            ExplorerPanel.ColumnDefinitions[2].MinWidth = wide ? PersonMinimum : 0;
            PeopleDividerColumn.Width = new(wide ? DividerWidth : 0);
            var proportions = workflow.PaneProportions;
            var peoplePercent = proportions.PeoplePercent;
            if (wide && temporaryPeopleWidth is { } temporary)
            {
                var usable = ExplorerPanel.ActualWidth - DividerWidth;
                var preferred = PreferredPeopleWidth();
                var allocation = Math.Max(preferred, Math.Min(temporary, AutomaticPeopleCeiling()));
                peoplePercent = 100 * allocation / usable;
            }
            // Mixed pixel/star splitter resizing can grow content beyond the viewport instead of constraining both panes.
            PeopleColumn.Width = wide ? new(peoplePercent, GridUnitType.Star) : new(0);
            ExplorerPanel.ColumnDefinitions[2].Width = new(wide ? 100 - peoplePercent : 100, GridUnitType.Star);
            PersonWorkspace.Margin = new Thickness(wide ? 12 : 0, 0, 0, 0);
            OpenPeopleButton.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            PeopleDivider.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            UpdatePeopleNavigation();
            if (transition && wide && workflow.PeopleNavigation.IsBrowsing)
            {
                if (pendingPeopleReveal is not null) RevealSelectedPerson();
                else RestorePeopleBrowsing();
            }
        }
        finally { arrangingPanes = false; }
        CheckTreeSizingGeometry();
        ArrangePersonBody();
    }

    private void ArrangePersonBody()
    {
        if (PersonBody is null || PersonBody.ActualWidth <= 0) return;
        var factColumns = Math.Clamp((int)(PersonBody.ActualWidth / 240), 1, 4);
        FactsGrid.ItemWidth = PersonBody.ActualWidth / factColumns;
        ProfileTextFields.Columns = PersonBody.ActualWidth >= 560 ? 2 : 1;
        var actionsBelow = PersonWorkspace.ActualWidth < 720;
        PlaceProfileElement(IdentityActions, actionsBelow ? IdentityDetails : PersonIdentity);
        ProfileHeading.TextWrapping = actionsBelow ? TextWrapping.NoWrap : TextWrapping.Wrap;
        ProfileHeading.MaxHeight = actionsBelow ? 32 : 64;
        ProfileHeading.TextTrimming = TextTrimming.CharacterEllipsis;
        IdentityActions.Margin = new Thickness(actionsBelow ? 0 : 12, actionsBelow ? 2 : 0, 0, 0);
    }

    private void BeginPaneResize(object sender, DragStartedEventArgs e)
    {
        paneResizeStartWidth = PeopleColumn.ActualWidth;
        CancelTreeSizing();
        draggingPane = true;
    }

    private void SavePaneBalance(object sender, DragCompletedEventArgs e)
    {
        draggingPane = false;
        var changed = !e.Canceled && PeopleColumn.ActualWidth != paneResizeStartWidth;
        if (changed)
        {
            PersistPaneBalance();
            PauseTreeSizing();
        }
        ArrangeWorkspace();
        if (changed) QueueTreeFit();
        else QueueTreeSizing();
    }

    private void ResizePaneWithKeyboard(object sender, KeyEventArgs e)
    {
        if (!wideWorkspace || e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        CancelTreeSizing();
        var column = PeopleColumn;
        var grid = ExplorerPanel;
        var maximum = grid.ActualWidth - DividerWidth - grid.ColumnDefinitions[2].MinWidth;
        // SizeChanged must not restore the previous ratio before the key's new balance is saved.
        arrangingPanes = true;
        try
        {
            column.Width = new(Math.Clamp(column.ActualWidth + (e.Key == Key.Right ? 10 : -10), column.MinWidth, maximum));
            grid.UpdateLayout();
            PersistPaneBalance();
            PauseTreeSizing();
        }
        finally { arrangingPanes = false; }
        ArrangeWorkspace();
        QueueTreeFit();
    }

    private void PersistPaneBalance()
    {
        if (!wideWorkspace || ExplorerPanel.ActualWidth < WideWorkspaceWidth || workflow.Compatibility.WorkspacePath is null) return;
        var current = workflow.PaneProportions;
        workflow.SavePaneProportions(
            100 * PeopleColumn.ActualWidth / (ExplorerPanel.ActualWidth - DividerWidth),
            current.ProfilePercent);
        ShowPanePreferenceStatus();
        ShowWorkspaceStartup();
    }

    private void ShowPanePreferenceStatus()
    {
        ShowOperationalNotice();
    }

    private void TogglePeople(object sender, RoutedEventArgs e)
    {
        if (workflow.PeopleNavigation.OverlayOpen && workflow.PeopleNavigation.IsBrowsing) RememberPeopleBrowsing();
        workflow.ShowPeopleOverlay(!workflow.PeopleNavigation.OverlayOpen);
        UpdatePeopleNavigation();
        if (workflow.PeopleNavigation.OverlayOpen)
        {
            if (workflow.PeopleNavigation.IsBrowsing)
            {
                if (pendingPeopleReveal is not null) RevealSelectedPerson();
                else RestorePeopleBrowsing();
            }
            Dispatcher.BeginInvoke(() =>
            {
                if (!workflow.PeopleNavigation.OverlayOpen) return;
                Control target = !workflow.PeopleNavigation.IsBrowsing
                    ? SearchResults
                    : FavoritesList.HasItems ? FavoritesList : PeopleList;
                FocusManager.SetFocusedElement(this, target);
                if (IsVisible) target.Focus();
            }, DispatcherPriority.Input);
        }
        else FocusPeopleEntry();
    }

    private void ClosePeople(object sender, RoutedEventArgs e)
    {
        if (workflow.PeopleNavigation.IsBrowsing) RememberPeopleBrowsing();
        workflow.ShowPeopleOverlay(false);
        UpdatePeopleNavigation();
        FocusPeopleEntry();
    }

    private void FocusPeopleEntry()
    {
        FocusManager.SetFocusedElement(this, OpenPeopleButton);
        if (IsVisible) OpenPeopleButton.Focus();
    }

    private void FocusPersonAfterOverlay()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (workflow.PeopleNavigation.OverlayOpen || ExplorerPanel.Visibility != Visibility.Visible) return;
            FocusManager.SetFocusedElement(this, Email);
            if (IsVisible) Email.Focus();
        }, DispatcherPriority.Input);
    }

    private void UpdatePeopleNavigation()
    {
        if (PeoplePanel is null || ReportsSection is null || ReportsList is null) return;
        PersonBackButton.IsEnabled = CanUsePersonHistory && workflow.CanNavigateBack;
        PersonForwardButton.IsEnabled = CanUsePersonHistory && workflow.CanNavigateForward;
        var overlay = !wideWorkspace && workflow.PeopleNavigation.OverlayOpen;
        PeoplePanel.Visibility = wideWorkspace || overlay ? Visibility.Visible : Visibility.Collapsed;
        PeoplePanel.Width = wideWorkspace ? double.NaN : Math.Min(360, ExplorerPanel.ActualWidth);
        PeoplePanel.HorizontalAlignment = wideWorkspace ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        KeyboardNavigation.SetTabNavigation(PeoplePanel, overlay ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
        Grid.SetColumnSpan(PeoplePanel, wideWorkspace ? 1 : 3);
        Panel.SetZIndex(PeoplePanel, overlay ? 20 : 0);
        PeopleDismissSurface.Visibility = overlay ? Visibility.Visible : Visibility.Collapsed;
        SearchPanel.Visibility = workflow.PeopleNavigation.IsBrowsing ? Visibility.Collapsed : Visibility.Visible;
        BrowsingPanel.Visibility = workflow.PeopleNavigation.IsBrowsing ? Visibility.Visible : Visibility.Collapsed;
        UpdateArchivedPeopleMaxHeight();
        ReportsSection.Visibility = ReportsList.HasItems && (!wideWorkspace || !workflow.PeopleNavigation.IsBrowsing)
            ? Visibility.Visible : Visibility.Collapsed;
        if (pendingPeopleReveal is not null) RevealSelectedPerson();
        RevealPreparedContext();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(parent, index)) is { } child) return child;
        return null;
    }

    private void RememberPeopleBrowsing()
    {
        var offset = PeoplePanel.Visibility == Visibility.Visible && FindScrollViewer(PeopleList) is { } scroll
            ? scroll.VerticalOffset
            : workflow.PeopleNavigation.BrowseOffset;
        workflow.RememberPeopleBrowsing(expandedPeople, offset);
    }

    private void RestorePeopleBrowsing()
    {
        var request = ++peopleBrowseRequest;
        var scrollGeneration = peopleScrollInteractionGeneration;
        // The logical snapshot includes accepted search paths and recursive expansion resets.
        expandedPeople.Clear();
        expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
        RestoreRealizedTreeState(PeopleList);
        Dispatcher.BeginInvoke(() =>
        {
            if (request == peopleBrowseRequest && scrollGeneration == peopleScrollInteractionGeneration &&
                workflow.PeopleNavigation.IsBrowsing && FindScrollViewer(PeopleList) is { } scroll)
            {
                scroll.ScrollToVerticalOffset(workflow.PeopleNavigation.BrowseOffset);
            }
        }, DispatcherPriority.Loaded);
    }

    private static VirtualizingPanel? FindItemsHost(DependencyObject root, ItemsControl owner)
    {
        if (root is VirtualizingPanel { IsItemsHost: true } panel && ItemsControl.GetItemsOwner(panel) == owner) return panel;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindItemsHost(VisualTreeHelper.GetChild(root, index), owner) is { } child) return child;
        return null;
    }
}
