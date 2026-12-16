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
    private string? pendingPeopleRevealEmail;
    private bool pendingPeopleRevealFocus;
    private string? autoRevealedPeopleEmail;
    private double? autoRevealedBrowseOffset;
    private int peopleBrowseRequest;

    private void ClearAutoReveal()
    {
        autoRevealedPeopleEmail = null;
        autoRevealedBrowseOffset = null;
    }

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
        var headerHeight = FindVisualChild<ToggleButton>(ArchivedPeopleDisclosure)?.ActualHeight ?? 0;
        if (headerHeight <= 0)
            headerHeight = ArchivedPeopleHeader.ActualHeight > 0
                ? ArchivedPeopleHeader.ActualHeight + 10
                : ArchivedPeopleHeaderFallbackHeight;
        return ArchivedPeopleSection.Margin.Top + ArchivedPeopleSection.Margin.Bottom +
            ArchivedPeopleSection.BorderThickness.Top + ArchivedPeopleSection.BorderThickness.Bottom +
            ArchivedPeopleSection.Padding.Top + ArchivedPeopleSection.Padding.Bottom +
            ArchivedPeopleDisclosure.Margin.Top + ArchivedPeopleDisclosure.Margin.Bottom +
            headerHeight +
            ArchivedPeopleList.Margin.Top + ArchivedPeopleList.Margin.Bottom;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindVisualChild<T>(VisualTreeHelper.GetChild(parent, index)) is { } child) return child;
        return null;
    }

    private void ResizePeopleList(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || e.NewSize.Height <= 0 || e.NewSize.Height >= e.PreviousSize.Height) return;
        if (!wideWorkspace || !workflow.PeopleNavigation.IsBrowsing || workflow.IsImportOpen ||
            ExplorerPanel.Visibility != Visibility.Visible || PeoplePanel.Visibility != Visibility.Visible ||
            pendingPeopleRevealEmail is not null)
            return;
        var email = autoRevealedPeopleEmail;
        if (email is null || !string.Equals(email, selectedEmail, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(email, workflow.PeopleNavigation.SelectedEmail, StringComparison.OrdinalIgnoreCase) ||
            !workflow.IsWorkspaceCurrent)
            return;
        if (autoRevealedBrowseOffset is { } expectedOffset)
        {
            var currentOffset = FindScrollViewer(PeopleList)?.VerticalOffset ?? 0;
            if (Math.Abs(currentOffset - expectedOffset) >= 1)
            {
                ClearAutoReveal();
                return;
            }
        }
        if (IsSelectedPeopleRowVisible(email)) return;
        pendingPeopleRevealEmail = email;
        pendingPeopleRevealFocus = false;
        RevealSelectedPerson();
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
                if (pendingPeopleRevealEmail is not null) RevealSelectedPerson();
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
                if (pendingPeopleRevealEmail is not null) RevealSelectedPerson();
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
        if (pendingPeopleRevealEmail is not null) RevealSelectedPerson();
        RevealPreparedContext();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent) =>
        FindVisualChild<ScrollViewer>(parent);

    private void RememberPeopleBrowsing()
    {
        var scroll = FindScrollViewer(PeopleList);
        workflow.RememberPeopleBrowsing(expandedPeople, scroll?.VerticalOffset ?? 0);
    }

    private void RestorePeopleBrowsing()
    {
        ClearAutoReveal();
        var request = ++peopleBrowseRequest;
        // The logical snapshot includes accepted search paths and recursive expansion resets.
        expandedPeople.Clear();
        expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
        RestoreRealizedTreeState(PeopleList);
        Dispatcher.BeginInvoke(() =>
        {
            if (request == peopleBrowseRequest && workflow.PeopleNavigation.IsBrowsing && FindScrollViewer(PeopleList) is { } scroll)
            {
                scroll.ScrollToVerticalOffset(workflow.PeopleNavigation.BrowseOffset);
            }
        }, DispatcherPriority.Loaded);
    }

    private void RevealSelectedPerson()
    {
        if (!workflow.PeopleNavigation.IsBrowsing || ExplorerPanel.Visibility != Visibility.Visible ||
            PeoplePanel.Visibility != Visibility.Visible || workflow.IsImportOpen) return;
        var email = pendingPeopleRevealEmail;
        if (email is null) return;
        var focusRow = pendingPeopleRevealFocus;
        var request = ++peopleBrowseRequest;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsPeopleRevealCurrent(request, email)) return;
            FrameworkElement? row;
            if (workflow.GetRelationships(email)?.Person is { Archived: true } person)
            {
                workflow.ShowArchivedPeople(true);
                RefreshArchivedPeople();
                BrowsingPanel.UpdateLayout();
                var item = ArchivedPeopleList.Items.Cast<PersonProfile>().FirstOrDefault(p =>
                    p.Email.Equals(person.Email, StringComparison.OrdinalIgnoreCase));
                row = item is null ? null : RevealArchivedRow(item);
            }
            else
            {
                expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
                row = FindReportingRow(email, realize: true);
            }
            if (row is null)
            {
                ShowActionNotice("The Person is open, but their People row could not be revealed. Reopen People to try again.",
                    OperationalNoticeCategory.NavigationOrTarget);
                return;
            }
            // Expanded realization can publish its scroll extent after the current layout callback.
            Dispatcher.BeginInvoke(() =>
            {
                if (!IsPeopleRevealCurrent(request, email)) return;
                if (row is TreeViewItem)
                {
                    // Layout can recycle the first container before this queued scroll.
                    row = FindReportingRow(email, realize: false);
                    if (row is null || !row.IsDescendantOf(PeopleList))
                    {
                        ShowActionNotice("The Person is open, but their People row could not be revealed. Reopen People to try again.",
                            OperationalNoticeCategory.NavigationOrTarget);
                        return;
                    }
                }
                else if (row is ListBoxItem)
                {
                    var item = ArchivedPeopleList.Items.Cast<PersonProfile>().FirstOrDefault(p =>
                        p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                    row = item is null ? null : RevealArchivedRow(item);
                    if (row is null || !row.IsDescendantOf(ArchivedPeopleList))
                    {
                        ShowActionNotice("The Person is open, but their People row could not be revealed. Reopen People to try again.",
                            OperationalNoticeCategory.NavigationOrTarget);
                        return;
                    }
                }
                if (row is TreeViewItem)
                {
                    // Preserve leading-edge reveal without including the expanded subtree or trailing blank width.
                    var target = new Rect(0, 0, 1, Math.Min(28, row.ActualHeight));
                    row.BringIntoView(target);
                }
                ClearTransientNotice(OperationalNoticeCategory.NavigationOrTarget);
                if (wideWorkspace && focusRow)
                {
                    FocusManager.SetFocusedElement(this, row);
                    if (IsVisible) row.Focus();
                }
                autoRevealedPeopleEmail = email;
                autoRevealedBrowseOffset = null;
                pendingPeopleRevealEmail = null;
                // Capture browsing only after the one queued scroll request has applied.
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsPeopleRevealCurrent(request, email)) return;
                    RememberPeopleBrowsing();
                    autoRevealedBrowseOffset = FindScrollViewer(PeopleList)?.VerticalOffset ?? 0;
                }, DispatcherPriority.ContextIdle);
            }, DispatcherPriority.ContextIdle);
        }, DispatcherPriority.Loaded);
    }

    private ListBoxItem? RevealArchivedRow(PersonProfile item)
    {
        ArchivedPeopleList.ScrollIntoView(item);
        ArchivedPeopleList.UpdateLayout();
        if (FindScrollViewer(ArchivedPeopleList) is { } scroll && scroll.ScrollableHeight > 0 && scroll.CanContentScroll)
        {
            var index = ArchivedPeopleList.Items.IndexOf(item);
            var visibleCount = Math.Max(1, Math.Floor(scroll.ViewportHeight));
            if (index >= 0 && (index < scroll.VerticalOffset || index >= scroll.VerticalOffset + visibleCount))
            {
                var targetOffset = index < scroll.VerticalOffset ? index : index - visibleCount + 1;
                scroll.ScrollToVerticalOffset(Math.Clamp(targetOffset, 0, scroll.ScrollableHeight));
                ArchivedPeopleList.UpdateLayout();
            }
        }
        return ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
    }

    private bool IsSelectedPeopleRowVisible(string email)
    {
        if (workflow.GetRelationships(email)?.Person is { Archived: true }) return true;
        var row = FindReportingRow(email, realize: false);
        if (row is null || !row.IsDescendantOf(PeopleList) || row.ActualHeight <= 0) return false;
        var scroll = FindScrollViewer(PeopleList);
        var viewportHost = scroll?.Template?.FindName("PART_ScrollContentPresenter", scroll) is FrameworkElement presenter &&
            presenter.ActualHeight > 0 && row.IsDescendantOf(presenter)
            ? presenter : (FrameworkElement)PeopleList;
        var bounds = row.TransformToAncestor(viewportHost).TransformBounds(new Rect(0, 0, 1, Math.Min(28, row.ActualHeight)));
        return bounds.Top >= 0 && bounds.Bottom <= viewportHost.ActualHeight;
    }

    private bool IsPeopleRevealCurrent(int request, string email) =>
        request == peopleBrowseRequest && email == selectedEmail && email == workflow.PeopleNavigation.SelectedEmail &&
        workflow.IsWorkspaceCurrent && workflow.PeopleNavigation.IsBrowsing && !workflow.IsImportOpen &&
        ExplorerPanel.Visibility == Visibility.Visible && PeoplePanel.Visibility == Visibility.Visible;

    private TreeViewItem? FindReportingRow(string email, bool realize)
    {
        var path = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var context = workflow.GetRelationships(email); context is not null && visited.Add(context.Person.Email);
            context = context.Manager is { } manager ? workflow.GetRelationships(manager.Email) : null)
            path.Push(context.Person.Email);
        ItemsControl parent = PeopleList;
        TreeViewItem? row = null;
        while (path.TryPop(out var person))
        {
            var index = parent.Items.Cast<ReportingNode>().ToList().FindIndex(n =>
                n.Person.Email.Equals(person, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;
            if (realize)
            {
                parent.ApplyTemplate();
                parent.UpdateLayout();
                if (parent.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem)
                {
                    FindItemsHost(parent, parent)?.BringIndexIntoViewPublic(index);
                    parent.UpdateLayout();
                }
            }
            if (parent.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem container) return null;
            if (realize)
            {
                var wasLoading = loading;
                loading = true;
                try
                {
                    container.IsExpanded = expandedPeople.Contains(person);
                    container.IsSelected = path.Count == 0;
                }
                finally { loading = wasLoading; }
            }
            row = container;
            parent = container;
        }
        return row;
    }

    private static VirtualizingPanel? FindItemsHost(DependencyObject root, ItemsControl owner)
    {
        if (root is VirtualizingPanel { IsItemsHost: true } panel && ItemsControl.GetItemsOwner(panel) == owner) return panel;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindItemsHost(VisualTreeHelper.GetChild(root, index), owner) is { } child) return child;
        return null;
    }
}
