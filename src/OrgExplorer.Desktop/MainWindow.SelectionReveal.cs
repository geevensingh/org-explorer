using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private const double SelectionRevealComfortMarginDip = 56.0;
    private const double SelectionRevealComfortMarginViewportFraction = 0.20;
    private const double SelectionRevealTargetViewportFraction = 1.0 / 3.0;
    private const double SelectionRevealToleranceDip = 0.01;

    private enum PeopleRevealFocus
    {
        Preserve,
        FocusRevealedRow
    }

    private sealed record HistoryFocusGuard(
        System.Windows.IInputElement Element,
        string? TreeEmail,
        string? ArchivedEmail);

    private sealed record SelectedPersonStructuralPosition(
        string Email,
        bool Archived,
        string? ManagerEmail);

    private sealed record PendingPeopleReveal(
        string Email,
        PeopleRevealFocus FocusMode,
        HistoryFocusGuard? HistoryFocusGuard = null,
        double? PreservedScrollOffset = null);

    private PendingPeopleReveal? pendingPeopleReveal;
    private SelectedPersonStructuralPosition? selectedStructuralPosition;
    private int? queuedPeopleRevealRequest;
    private int peopleBrowseRequest;
    private int peopleScrollInteractionGeneration;
    private int archivedScrollInteractionGeneration;

    private void InitializeSelectionRevealScrollTracking()
    {
        AttachUserScrollTracking(PeopleList, NotePeopleListUserScroll);
        AttachUserScrollTracking(ArchivedPeopleList, NoteArchivedListUserScroll);
    }

    private static void AttachUserScrollTracking(ItemsControl control, Action onUserScroll)
    {
        control.PreviewMouseWheel += (_, _) => onUserScroll();
        control.PreviewMouseDown += (_, e) =>
        {
            if (IsInScrollBar(e.OriginalSource as DependencyObject))
                onUserScroll();
        };
        control.AddHandler(ScrollBar.ScrollEvent,
            new ScrollEventHandler((_, _) => onUserScroll()), handledEventsToo: true);
        control.AddHandler(Thumb.DragStartedEvent,
            new DragStartedEventHandler((_, e) =>
            {
                if (IsInScrollBar(e.OriginalSource as DependencyObject))
                    onUserScroll();
            }), handledEventsToo: true);
        control.AddHandler(Thumb.DragDeltaEvent,
            new DragDeltaEventHandler((_, e) =>
            {
                if (IsInScrollBar(e.OriginalSource as DependencyObject))
                    onUserScroll();
            }), handledEventsToo: true);
        control.AddHandler(CommandManager.PreviewExecutedEvent,
            new ExecutedRoutedEventHandler((_, e) =>
            {
                if (IsVerticalScrollBarCommand(e.Command))
                    onUserScroll();
            }), handledEventsToo: true);
    }

    private void NotePeopleListUserScroll() => peopleScrollInteractionGeneration++;
    private void NoteArchivedListUserScroll() => archivedScrollInteractionGeneration++;

    private static bool IsInScrollBar(DependencyObject? source)
    {
        for (var current = source; current is not null; current = GetParentObject(current))
            if (current is ScrollBar) return true;
        return false;
    }

    private static bool IsVerticalScrollBarCommand(ICommand command) =>
        ReferenceEquals(command, ScrollBar.LineUpCommand) ||
        ReferenceEquals(command, ScrollBar.LineDownCommand) ||
        ReferenceEquals(command, ScrollBar.PageUpCommand) ||
        ReferenceEquals(command, ScrollBar.PageDownCommand) ||
        ReferenceEquals(command, ScrollBar.ScrollToTopCommand) ||
        ReferenceEquals(command, ScrollBar.ScrollToBottomCommand) ||
        ReferenceEquals(command, ScrollBar.ScrollToVerticalOffsetCommand) ||
        ReferenceEquals(command, ScrollBar.DeferScrollToVerticalOffsetCommand);

    private void ResetSelectedPersonStructuralPosition() =>
        selectedStructuralPosition = null;

    private bool UpdateSelectedPersonStructuralPosition(PersonProfile person, bool changedPerson)
    {
        var previous = selectedStructuralPosition;
        selectedStructuralPosition = new(person.Email, person.Archived, person.ManagerEmail);
        if (changedPerson || !workflow.IsWorkspaceCurrent || previous is null) return false;
        if (!string.Equals(previous.Email, person.Email, StringComparison.OrdinalIgnoreCase)) return false;
        return !person.Archived &&
            (previous.Archived ||
             !string.Equals(previous.ManagerEmail, person.ManagerEmail, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanRevealPeopleNow =>
        !openingViewPending &&
        ExplorerChrome.Visibility == Visibility.Visible &&
        ExplorerPanel.Visibility == Visibility.Visible &&
        PeoplePanel.Visibility == Visibility.Visible &&
        workflow.PeopleNavigation.IsBrowsing &&
        !workflow.IsImportOpen;

    private void CancelPendingPeopleReveal()
    {
        pendingPeopleReveal = null;
        queuedPeopleRevealRequest = null;
        peopleBrowseRequest++;
    }

    private void SchedulePeopleReveal(string email, PeopleRevealFocus focusMode,
        HistoryFocusGuard? historyFocusGuard = null, double? preservedScrollOffset = null)
    {
        pendingPeopleReveal = new(email, focusMode, historyFocusGuard, preservedScrollOffset);
        queuedPeopleRevealRequest = null;
        peopleBrowseRequest++;
    }

    private void SyncArchivedPeopleVisibility()
    {
        RefreshArchivedPeople();
    }

    private bool NavigateIndirectPerson(string email)
    {
        if (PeopleSearchWorkBlocked)
        {
            TryLeaveLocalEdits();
            return false;
        }
        if (!TryLeaveLocalEdits(browsing: true)) return false;
        if (!NavigateTo(email)) return false;
        SyncArchivedPeopleVisibility();
        SchedulePeopleReveal(email, PeopleRevealFocus.Preserve);
        UpdatePeopleNavigation();
        return true;
    }

    private void RestoreReportingScrollOffsetNow(double offset)
    {
        if (FindScrollViewer(PeopleList) is not { } scroll) return;
        PeopleList.ApplyTemplate();
        PeopleList.UpdateLayout();
        var clamped = Math.Clamp(offset, 0, scroll.ScrollableHeight);
        if (Math.Abs(scroll.VerticalOffset - clamped) > SelectionRevealToleranceDip)
        {
            scroll.ScrollToVerticalOffset(clamped);
            PeopleList.UpdateLayout();
        }
    }

    private void PreserveReportingScrollOffset(double offset)
    {
        var request = peopleBrowseRequest;
        var scrollGeneration = peopleScrollInteractionGeneration;
        Dispatcher.BeginInvoke(() =>
        {
            if (request != peopleBrowseRequest || scrollGeneration != peopleScrollInteractionGeneration ||
                pendingPeopleReveal is not null || !workflow.IsWorkspaceCurrent || !CanRevealPeopleNow)
                return;
            RestoreReportingScrollOffsetNow(offset);
            Dispatcher.BeginInvoke(() =>
            {
                if (request != peopleBrowseRequest || scrollGeneration != peopleScrollInteractionGeneration ||
                    pendingPeopleReveal is not null || !workflow.IsWorkspaceCurrent || !CanRevealPeopleNow)
                    return;
                RestoreReportingScrollOffsetNow(offset);
            }, DispatcherPriority.ContextIdle);
        }, DispatcherPriority.Loaded);
    }

    private System.Windows.IInputElement? CaptureCurrentFocus() =>
        System.Windows.Input.Keyboard.FocusedElement ?? System.Windows.Input.FocusManager.GetFocusedElement(this);

    private HistoryFocusGuard? CaptureHistoryFocusGuard()
    {
        var current = CaptureCurrentFocus();
        if (current is null || ReferenceEquals(current, this)) return null;
        var treeEmail = current is DependencyObject dep &&
            ReportingItemFrom(dep) is { DataContext: ReportingNode node } item &&
            item.IsDescendantOf(PeopleList)
            ? node.Person.Email
            : null;
        var archivedEmail = current is ListBoxItem { DataContext: PersonProfile archived } archivedItem &&
            archivedItem.IsDescendantOf(ArchivedPeopleList)
            ? archived.Email
            : null;
        return new HistoryFocusGuard(current, treeEmail, archivedEmail);
    }

    private bool IsDescendantOfWindow(DependencyObject element)
    {
        for (var current = element; current is not null; current = GetParentObject(current))
            if (ReferenceEquals(current, this)) return true;
        return false;
    }

    private bool IsFocusTargetAvailable(HistoryFocusGuard guard)
    {
        var element = guard.Element;
        if (ReferenceEquals(element, this) || element is not DependencyObject dependency || !IsDescendantOfWindow(dependency))
            return false;
        if (element is UIElement ui && (!ui.Focusable || !ui.IsEnabled)) return false;
        if (element is ContentElement content && (!content.Focusable || !content.IsEnabled)) return false;
        if (guard.TreeEmail is not null &&
            (ReportingItemFrom(dependency) is not { DataContext: ReportingNode node } item ||
             !item.IsDescendantOf(PeopleList) ||
             !node.Person.Email.Equals(guard.TreeEmail, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (guard.ArchivedEmail is not null &&
            (dependency is not ListBoxItem { DataContext: PersonProfile archived } archivedItem ||
             !archivedItem.IsDescendantOf(ArchivedPeopleList) ||
             !archived.Email.Equals(guard.ArchivedEmail, StringComparison.OrdinalIgnoreCase)))
            return false;
        for (var current = dependency; current is not null && !ReferenceEquals(current, this);
             current = GetParentObject(current))
        {
            if (current is UIElement ancestor && (ancestor.Visibility != Visibility.Visible || !ancestor.IsEnabled))
                return false;
        }
        if (IsVisible && element is UIElement visibleElement && !visibleElement.IsVisible)
            return false;
        return true;
    }

    private bool EnsureHistoryFocusFallback(HistoryFocusGuard? guard, FrameworkElement? revealedRow = null)
    {
        if (guard is null) return false;
        var current = CaptureCurrentFocus();
        if (current is not null && !ReferenceEquals(current, this) && !ReferenceEquals(current, guard.Element))
            return false;
        if (IsFocusTargetAvailable(guard))
        {
            if (IsVisible && System.Windows.Input.Keyboard.FocusedElement is null)
                guard.Element.Focus();
            return false;
        }
        FrameworkElement fallback = (guard.TreeEmail is not null || guard.ArchivedEmail is not null) &&
            revealedRow is { Focusable: true, IsEnabled: true }
            ? revealedRow
            : Email;
        System.Windows.Input.FocusManager.SetFocusedElement(this, fallback);
        if (IsVisible) fallback.Focus();
        return true;
    }

    private static double ComputeSelectionRevealComfortMargin(double viewportHeight) =>
        viewportHeight <= 0
            ? 0
            : Math.Min(SelectionRevealComfortMarginDip, viewportHeight * SelectionRevealComfortMarginViewportFraction);

    private static bool TryGetSelectionRevealHeaderBounds(
        FrameworkElement row, ItemsControl hostControl, ScrollViewer scroll,
        out FrameworkElement viewportHost, out Rect headerBounds)
    {
        viewportHost = scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is FrameworkElement presenter &&
            presenter.ActualHeight > 0 && row.IsDescendantOf(presenter)
            ? presenter
            : hostControl;
        headerBounds = Rect.Empty;
        if (viewportHost.ActualHeight <= 0 || !row.IsDescendantOf(viewportHost)) return false;

        FrameworkElement headerElement = row is TreeViewItem item
            ? (item.Template?.FindName("Row", item) as FrameworkElement
                ?? item.Template?.FindName("PART_Header", item) as FrameworkElement
                ?? item)
            : row;
        var headerHeight = ReferenceEquals(headerElement, row) && row is TreeViewItem
            ? Math.Min(28, row.ActualHeight)
            : headerElement.ActualHeight;
        if (headerHeight <= 0) return false;

        headerBounds = headerElement.TransformToAncestor(viewportHost)
            .TransformBounds(new Rect(0, 0, Math.Max(1, headerElement.ActualWidth), headerHeight));
        return !headerBounds.IsEmpty;
    }

    private static bool IsHeaderInComfortBand(Rect headerBounds, double viewportHeight)
    {
        var margin = ComputeSelectionRevealComfortMargin(viewportHeight);
        return headerBounds.Top >= margin - SelectionRevealToleranceDip &&
               headerBounds.Bottom <= viewportHeight - margin + SelectionRevealToleranceDip;
    }

    private static bool SettleVerticalScroll(
        ItemsControl hostControl,
        ScrollViewer scroll,
        FrameworkElement initialRow,
        Func<bool, FrameworkElement?> resolveRow,
        Func<Rect, double, double> computeDeltaDip,
        int maxPasses = 2,
        bool reRealizeOnRecycle = false)
    {
        hostControl.UpdateLayout();
        var row = resolveRow(false) ?? initialRow;
        if (!TryGetSelectionRevealHeaderBounds(row, hostControl, scroll, out var viewportHost, out var headerBounds))
            return false;

        var scrolled = false;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            if (scroll.ScrollableHeight <= 0) break;
            var deltaDip = computeDeltaDip(headerBounds, viewportHost.ActualHeight);
            if (Math.Abs(deltaDip) <= SelectionRevealToleranceDip) break;

            var targetOffset = Math.Clamp(scroll.VerticalOffset + deltaDip, 0, scroll.ScrollableHeight);
            if (Math.Abs(targetOffset - scroll.VerticalOffset) <= SelectionRevealToleranceDip) break;
            scroll.ScrollToVerticalOffset(targetOffset);
            scrolled = true;
            hostControl.UpdateLayout();

            var updated = resolveRow(false);
            if (updated is null ||
                !TryGetSelectionRevealHeaderBounds(updated, hostControl, scroll, out viewportHost, out headerBounds))
            {
                if (!reRealizeOnRecycle) break;
                // Scrolling up into unrealized expanded sibling subtrees can grow extent and recycle the row.
                updated = resolveRow(true);
                if (updated is null) break;
                hostControl.UpdateLayout();
                if (!TryGetSelectionRevealHeaderBounds(updated, hostControl, scroll, out viewportHost, out headerBounds))
                    break;
            }
        }
        return scrolled;
    }

    private static double ComputeSelectionRevealTargetTop(double viewportHeight, double headerHeight) =>
        viewportHeight <= 0
            ? 0
            : Math.Clamp(
                viewportHeight * SelectionRevealTargetViewportFraction,
                0,
                Math.Max(0, viewportHeight - Math.Max(0, headerHeight)));

    private static bool FrameRevealedRowVertically(
        FrameworkElement row, ItemsControl hostControl, bool requiredRealizationScroll,
        Func<bool, FrameworkElement?> resolveRow)
    {
        var scroll = FindScrollViewer(hostControl);
        if (scroll is null) return false;
        hostControl.UpdateLayout();
        row = resolveRow(false) ?? row;
        if (!TryGetSelectionRevealHeaderBounds(row, hostControl, scroll, out var viewportHost, out var headerBounds))
            return false;

        var viewportHeight = viewportHost.ActualHeight;
        if (!requiredRealizationScroll && IsHeaderInComfortBand(headerBounds, viewportHeight))
            return false;

        var targetTop = ComputeSelectionRevealTargetTop(viewportHeight, headerBounds.Height);
        var isItemBased = scroll.CanContentScroll && scroll.ViewportHeight > 0 &&
            Math.Abs(scroll.ViewportHeight - viewportHeight) > 1.0;

        if (isItemBased)
        {
            if (scroll.ScrollableHeight <= 0) return false;
            var unitHeight = headerBounds.Height > 0
                ? headerBounds.Height
                : viewportHeight / scroll.ViewportHeight;
            if (unitHeight <= 0) return false;
            var maxRowsAbove = Math.Max(0, Math.Floor((viewportHeight - unitHeight + SelectionRevealToleranceDip) / unitHeight));
            var rowsAbove = Math.Min(Math.Round(targetTop / unitHeight), maxRowsAbove);
            var itemIndex = hostControl.ItemContainerGenerator.IndexFromContainer(row);
            var targetOffset = itemIndex >= 0
                ? Math.Clamp(itemIndex - rowsAbove, 0, scroll.ScrollableHeight)
                : Math.Clamp(Math.Round(scroll.VerticalOffset + (headerBounds.Top - targetTop) / unitHeight), 0, scroll.ScrollableHeight);
            if (Math.Abs(targetOffset - scroll.VerticalOffset) <= SelectionRevealToleranceDip) return false;
            scroll.ScrollToVerticalOffset(targetOffset);
            hostControl.UpdateLayout();
            return true;
        }

        return SettleVerticalScroll(
            hostControl,
            scroll,
            row,
            resolveRow,
            static (bounds, height) =>
            {
                var delta = bounds.Top - ComputeSelectionRevealTargetTop(height, bounds.Height);
                return Math.Abs(delta) <= 0.5 ? 0 : delta;
            },
            maxPasses: 6,
            reRealizeOnRecycle: true);
    }

    private void RevealSelectedPerson()
    {
        if (!CanRevealPeopleNow || pendingPeopleReveal is not { } reveal) return;
        if (queuedPeopleRevealRequest == peopleBrowseRequest) return;

        var email = reveal.Email;
        var focusMode = reveal.FocusMode;
        var historyFocusGuard = reveal.HistoryFocusGuard;
        var preservedOffset = reveal.PreservedScrollOffset;
        var request = ++peopleBrowseRequest;
        var reportingScrollGeneration = peopleScrollInteractionGeneration;
        var archivedScrollGeneration = archivedScrollInteractionGeneration;
        bool HasUserScrolled(bool archivedTarget) => archivedTarget
            ? archivedScrollGeneration != archivedScrollInteractionGeneration
            : reportingScrollGeneration != peopleScrollInteractionGeneration;
        queuedPeopleRevealRequest = request;

        Dispatcher.BeginInvoke(() =>
        {
            var isArchived = workflow.GetRelationships(email)?.Person is { Archived: true };
            if (HasUserScrolled(isArchived) || !IsPeopleRevealCurrent(request, email))
            {
                if (queuedPeopleRevealRequest == request) queuedPeopleRevealRequest = null;
                if (HasUserScrolled(isArchived) && ReferenceEquals(pendingPeopleReveal, reveal))
                    pendingPeopleReveal = null;
                return;
            }

            FrameworkElement? row;
            PersonProfile? archivedItem = null;
            var scrolledToRealize = false;

            if (isArchived)
            {
                if (!workflow.PeopleNavigation.ArchivedPeopleVisible) workflow.ShowArchivedPeople(true);
                RefreshArchivedPeople();
                BrowsingPanel.UpdateLayout();
                UpdateArchivedPeopleMaxHeight();
                BrowsingPanel.UpdateLayout();
                ArchivedPeopleSection.UpdateLayout();
                ArchivedPeopleDisclosure.ApplyTemplate();
                ArchivedPeopleDisclosure.UpdateLayout();
                ArchivedPeopleList.ApplyTemplate();
                ArchivedPeopleList.UpdateLayout();
                archivedItem = ArchivedPeopleList.Items.Cast<PersonProfile>().FirstOrDefault(p =>
                    p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                row = archivedItem is null ? null : ResolveArchivedRow(archivedItem, realize: true, out scrolledToRealize);
            }
            else
            {
                expandedPeople.UnionWith(workflow.PeopleNavigation.ExpandedPeople);
                if (preservedOffset is { } offset) RestoreReportingScrollOffsetNow(offset);
                row = FindReportingRow(email, realize: true, out scrolledToRealize);
            }

            if (row is null)
            {
                if (queuedPeopleRevealRequest == request) queuedPeopleRevealRequest = null;
                if (ReferenceEquals(pendingPeopleReveal, reveal)) pendingPeopleReveal = null;
                ShowActionNotice("The Person is open, but their People row could not be revealed. Reopen People to try again.",
                    OperationalNoticeCategory.NavigationOrTarget);
                return;
            }

            // Expanded realization can publish its scroll extent after the current layout callback.
            Dispatcher.BeginInvoke(() =>
            {
                if (queuedPeopleRevealRequest == request) queuedPeopleRevealRequest = null;
                if (HasUserScrolled(isArchived) || !IsPeopleRevealCurrent(request, email))
                {
                    if (HasUserScrolled(isArchived) && ReferenceEquals(pendingPeopleReveal, reveal))
                        pendingPeopleReveal = null;
                    return;
                }

                if (!isArchived && !scrolledToRealize && preservedOffset is { } settledOffset)
                    RestoreReportingScrollOffsetNow(settledOffset);

                ItemsControl hostControl = isArchived ? ArchivedPeopleList : PeopleList;
                FrameworkElement? Resolve(bool realize) => isArchived
                    ? (archivedItem is null ? null : ResolveArchivedRow(archivedItem, realize, out _))
                    : FindReportingRow(email, realize, out _);

                row = Resolve(false);
                if (row is null || !row.IsDescendantOf(hostControl))
                {
                    // Single guarded recovery if layout recycled the container out before ContextIdle.
                    var recoveredScroll = false;
                    row = isArchived
                        ? (archivedItem is null ? null : ResolveArchivedRow(archivedItem, realize: true, out recoveredScroll))
                        : FindReportingRow(email, realize: true, out recoveredScroll);
                    scrolledToRealize |= recoveredScroll;
                    if (row is null || !row.IsDescendantOf(hostControl))
                    {
                        if (ReferenceEquals(pendingPeopleReveal, reveal)) pendingPeopleReveal = null;
                        ShowActionNotice("The Person is open, but their People row could not be revealed. Reopen People to try again.",
                            OperationalNoticeCategory.NavigationOrTarget);
                        return;
                    }
                }

                var scrolledToFrame = FrameRevealedRowVertically(row, hostControl, scrolledToRealize, Resolve);
                var needsUpperThird = scrolledToRealize || scrolledToFrame;
                row = Resolve(false) ?? row;

                ClearTransientNotice(OperationalNoticeCategory.NavigationOrTarget);
                if (wideWorkspace && focusMode == PeopleRevealFocus.FocusRevealedRow)
                {
                    System.Windows.Input.FocusManager.SetFocusedElement(this, row);
                    if (IsVisible) row.Focus();
                }
                else if (focusMode == PeopleRevealFocus.Preserve)
                {
                    EnsureHistoryFocusFallback(historyFocusGuard, revealedRow: row);
                }

                pendingPeopleReveal = null;

                // Re-settle once after WPF's background virtualization cache pass in case unrealized expanded
                // sibling subtrees above the target shifted extent or recycled the container, then capture browsing.
                var pass1Row = row;
                Dispatcher.BeginInvoke(() =>
                {
                    if (HasUserScrolled(isArchived) || !IsPeopleRevealCurrent(request, email))
                        return;
                    if (!isArchived && needsUpperThird)
                    {
                        var currentFocusBeforeSettlement = CaptureCurrentFocus();
                        var settledRow = Resolve(false);
                        if (settledRow is null || !settledRow.IsDescendantOf(hostControl))
                            settledRow = Resolve(true);
                        if (settledRow is not null && settledRow.IsDescendantOf(hostControl))
                        {
                            FrameRevealedRowVertically(settledRow, hostControl, requiredRealizationScroll: true, Resolve);
                            settledRow = Resolve(false) ?? settledRow;
                            if (wideWorkspace && focusMode == PeopleRevealFocus.FocusRevealedRow &&
                                FocusStillBelongsToReveal(currentFocusBeforeSettlement, pass1Row, settledRow, email))
                            {
                                var currentFocusAfterSettlement = CaptureCurrentFocus();
                                if (!ReferenceEquals(currentFocusAfterSettlement, settledRow) ||
                                    (IsVisible && System.Windows.Input.Keyboard.FocusedElement is null))
                                {
                                    System.Windows.Input.FocusManager.SetFocusedElement(this, settledRow);
                                    if (IsVisible) settledRow.Focus();
                                }
                            }
                        }
                    }
                    RememberPeopleBrowsing();
                }, DispatcherPriority.ContextIdle);
            }, DispatcherPriority.ContextIdle);
        }, DispatcherPriority.Loaded);
    }

    private bool FocusStillBelongsToReveal(
        System.Windows.IInputElement? currentFocus, FrameworkElement pass1Row, FrameworkElement settledRow, string email) =>
        currentFocus is null ||
        ReferenceEquals(currentFocus, this) ||
        ReferenceEquals(currentFocus, pass1Row) ||
        ReferenceEquals(currentFocus, settledRow) ||
        (ReferenceEquals(currentFocus, PeopleList) && !ReferenceEquals(settledRow, pass1Row)) ||
        (currentFocus is DependencyObject focusedDep &&
         ReportingItemFrom(focusedDep) is { DataContext: ReportingNode focusedNode } focusedItem &&
         focusedItem.IsDescendantOf(PeopleList) &&
         focusedNode.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    private ListBoxItem? ResolveArchivedRow(PersonProfile item, bool realize, out bool scrolledToRealize)
    {
        scrolledToRealize = false;
        if (ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem existing)
            return existing;
        if (!realize) return null;
        ArchivedPeopleList.ApplyTemplate();
        ArchivedPeopleList.UpdateLayout();
        if (ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem generated)
            return generated;
        ArchivedPeopleList.ScrollIntoView(item);
        ArchivedPeopleList.UpdateLayout();
        if (ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem &&
            FindScrollViewer(ArchivedPeopleList) is { ScrollableHeight: > 0, CanContentScroll: true } scroll)
        {
            var index = ArchivedPeopleList.Items.IndexOf(item);
            if (index >= 0)
            {
                scroll.ScrollToVerticalOffset(Math.Clamp(index, 0, scroll.ScrollableHeight));
                ArchivedPeopleList.UpdateLayout();
            }
        }
        scrolledToRealize = true;
        return ArchivedPeopleList.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
    }

    private bool IsPeopleRevealCurrent(int request, string email) =>
        request == peopleBrowseRequest &&
        string.Equals(email, selectedEmail, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(email, workflow.PeopleNavigation.SelectedEmail, StringComparison.OrdinalIgnoreCase) &&
        workflow.IsWorkspaceCurrent &&
        CanRevealPeopleNow;

    private TreeViewItem? FindReportingRow(string email, bool realize, out bool scrolledToRealize)
    {
        scrolledToRealize = false;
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
                if (parent.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem existing ||
                    existing.ActualHeight <= 0)
                {
                    FindItemsHost(parent, parent)?.BringIndexIntoViewPublic(index);
                    parent.UpdateLayout();
                    scrolledToRealize = true;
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
}
