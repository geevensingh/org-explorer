using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private void InitializeDirectTreeInteraction()
    {
        PeopleList.DirectRowClicked = HandleDirectTreeRowClicked;
        PeopleList.PreviewKeyDown += HandlePeopleTreePreviewKeyDown;
    }

    private void HandleDirectTreeRowClicked(TreeViewItem item)
    {
        if (loading || changingTreePresentation || !CanRevealPeopleNow) return;
        if (item.DataContext is not ReportingNode node) return;
        var email = node.Person.Email;
        if (!string.Equals(selectedEmail, email, StringComparison.OrdinalIgnoreCase)) return;

        using (PeopleList.SuppressBringIntoView())
        {
            EnsureTreeHeaderVisibleMinimally(item, email);
        }
        RememberPeopleBrowsing();
    }

    private void HandlePeopleTreePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
        if (loading || changingTreePresentation || !CanRevealPeopleNow || HasOpenTransientPopup(e.OriginalSource))
            return;

        var visible = CollectVisibleReportingNodes();
        if (visible.Count == 0) return;

        e.Handled = true;
        var currentIndex = FindCurrentVisibleReportingIndex(visible, e.OriginalSource as DependencyObject);
        var scroll = FindScrollViewer(PeopleList);
        var viewportHeight = GetTreeViewportHeight(scroll);
        var targetIndex = e.Key switch
        {
            Key.Home => 0,
            Key.End => visible.Count - 1,
            Key.Up => currentIndex < 0 ? visible.Count - 1 : Math.Max(0, currentIndex - 1),
            Key.Down => currentIndex < 0 ? 0 : Math.Min(visible.Count - 1, currentIndex + 1),
            Key.PageUp => currentIndex < 0
                ? visible.Count - 1
                : Math.Max(0, currentIndex - ComputeTreePageRowStep(visible, currentIndex, scroll, viewportHeight)),
            Key.PageDown => currentIndex < 0
                ? 0
                : Math.Min(visible.Count - 1, currentIndex + ComputeTreePageRowStep(visible, currentIndex, scroll, viewportHeight)),
            _ => currentIndex
        };

        var targetNode = visible[targetIndex];
        var overlay = workflow.PeopleNavigation.OverlayOpen;
        if (!string.Equals(selectedEmail, targetNode.Person.Email, StringComparison.OrdinalIgnoreCase))
        {
            RememberPeopleBrowsing();
            if (!OpenPerson(targetNode.Person))
            {
                RestorePersonSelection();
                return;
            }
            RefreshArchivedPeople();
        }

        using (PeopleList.SuppressBringIntoView())
        {
            PeopleList.UpdateLayout();
            scroll ??= FindScrollViewer(PeopleList);
            if (scroll is not null)
            {
                if (e.Key == Key.Home)
                {
                    scroll.ScrollToVerticalOffset(0);
                    PeopleList.UpdateLayout();
                }
                else if (e.Key == Key.End)
                {
                    scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
                    PeopleList.UpdateLayout();
                }
                else if (e.Key is Key.PageUp or Key.PageDown && scroll.ScrollableHeight > 0)
                {
                    var pageDelta = e.Key == Key.PageDown ? viewportHeight : -viewportHeight;
                    var pageOffset = Math.Clamp(scroll.VerticalOffset + pageDelta, 0, scroll.ScrollableHeight);
                    scroll.ScrollToVerticalOffset(pageOffset);
                    PeopleList.UpdateLayout();
                }
            }

            var targetRow = ResolveAndSelectTreeRow(targetNode.Person.Email);
            if (targetRow is not null)
            {
                if (e.Key is Key.Up or Key.Down)
                    ApplyKeyboardLookaheadScrolloff(targetRow, targetNode.Person.Email, e.Key == Key.Down ? 1 : -1);
                else
                    EnsureTreeHeaderVisibleMinimally(targetRow, targetNode.Person.Email);

                targetRow = ResolveAndSelectTreeRow(targetNode.Person.Email) ?? targetRow;
                if (overlay) FocusPersonAfterOverlay();
                else if (targetRow is { Focusable: true, IsEnabled: true })
                {
                    FocusManager.SetFocusedElement(this, targetRow);
                    if (IsVisible) targetRow.Focus();
                }
            }
            else if (overlay)
            {
                FocusPersonAfterOverlay();
            }
        }
        RememberPeopleBrowsing();
    }

    private double GetTreeViewportHeight(ScrollViewer? scroll)
    {
        if (scroll is not null &&
            scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is FrameworkElement presenter &&
            presenter.ActualHeight > 0)
            return presenter.ActualHeight;
        if (PeopleList.ActualHeight > 0) return PeopleList.ActualHeight;
        return scroll?.ViewportHeight ?? 0;
    }

    private int ComputeTreePageRowStep(List<ReportingNode> visible, int currentIndex,
        ScrollViewer? scroll, double viewportHeight)
    {
        var rowHeight = 28.0;
        if (scroll is not null && currentIndex >= 0 && currentIndex < visible.Count &&
            FindReportingRow(visible[currentIndex].Person.Email, realize: false, out _) is { } currentRow &&
            TryGetSelectionRevealHeaderBounds(currentRow, PeopleList, scroll, out _, out var bounds) &&
            bounds.Height > 1.0)
        {
            rowHeight = bounds.Height;
        }
        return viewportHeight > 0 ? Math.Max(1, (int)Math.Floor(viewportHeight / rowHeight)) : 1;
    }

    private List<ReportingNode> CollectVisibleReportingNodes()
    {
        var visible = new List<ReportingNode>();
        var stack = new Stack<ReportingNode>();
        var roots = PeopleList.Items;
        for (var i = roots.Count - 1; i >= 0; i--)
            if (roots[i] is ReportingNode root) stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            visible.Add(node);
            if (node.Reports.Count > 0 && expandedPeople.Contains(node.Person.Email))
            {
                for (var i = node.Reports.Count - 1; i >= 0; i--)
                    stack.Push(node.Reports[i]);
            }
        }
        return visible;
    }

    private int FindCurrentVisibleReportingIndex(List<ReportingNode> visible, DependencyObject? source)
    {
        string? email = null;
        if (ReportingItemFrom(source) is { DataContext: ReportingNode sourceNode } sourceItem &&
            sourceItem.IsDescendantOf(PeopleList))
            email = sourceNode.Person.Email;
        else if (CaptureCurrentFocus() is DependencyObject focusedDep &&
                 ReportingItemFrom(focusedDep) is { DataContext: ReportingNode focusedNode } focusedItem &&
                 focusedItem.IsDescendantOf(PeopleList))
            email = focusedNode.Person.Email;
        else if (PeopleList.SelectedItem is ReportingNode selectedNode)
            email = selectedNode.Person.Email;
        else
            email = selectedEmail;

        if (email is null) return -1;
        return visible.FindIndex(node => node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
    }

    private TreeViewItem? ResolveAndSelectTreeRow(string email)
    {
        var row = FindReportingRow(email, realize: false, out _) ??
                  FindReportingRow(email, realize: true, out _);
        if (row is null) return null;
        var wasLoading = loading;
        loading = true;
        try
        {
            if (!row.IsSelected) row.IsSelected = true;
        }
        finally { loading = wasLoading; }
        return row;
    }

    private void ApplyKeyboardLookaheadScrolloff(TreeViewItem row, string email, int direction)
    {
        var scroll = FindScrollViewer(PeopleList);
        if (scroll is null) return;
        PeopleList.UpdateLayout();
        row = FindReportingRow(email, realize: false, out _) ?? row;
        if (!TryGetSelectionRevealHeaderBounds(row, PeopleList, scroll, out var viewportHost, out var headerBounds))
            return;

        for (var pass = 0; pass < 2; pass++)
        {
            if (scroll.ScrollableHeight <= 0) break;
            var viewportHeight = viewportHost.ActualHeight;
            var rawMargin = ComputeSelectionRevealComfortMargin(viewportHeight);
            var margin = Math.Min(rawMargin, Math.Max(0, (viewportHeight - headerBounds.Height) / 2.0));

            double deltaDip;
            if (direction > 0)
            {
                if (headerBounds.Top < -SelectionRevealToleranceDip)
                    deltaDip = headerBounds.Top - margin;
                else if (headerBounds.Bottom > viewportHeight - margin + SelectionRevealToleranceDip)
                    deltaDip = headerBounds.Bottom - (viewportHeight - margin);
                else
                    break;
            }
            else
            {
                if (headerBounds.Bottom > viewportHeight + SelectionRevealToleranceDip)
                    deltaDip = headerBounds.Bottom - (viewportHeight - margin);
                else if (headerBounds.Top < margin - SelectionRevealToleranceDip)
                    deltaDip = headerBounds.Top - margin;
                else
                    break;
            }

            if (Math.Abs(deltaDip) <= 0.5) break;
            var targetOffset = Math.Clamp(scroll.VerticalOffset + deltaDip, 0, scroll.ScrollableHeight);
            if (Math.Abs(targetOffset - scroll.VerticalOffset) <= SelectionRevealToleranceDip) break;
            scroll.ScrollToVerticalOffset(targetOffset);
            PeopleList.UpdateLayout();

            var updated = FindReportingRow(email, realize: false, out _);
            if (updated is null ||
                !TryGetSelectionRevealHeaderBounds(updated, PeopleList, scroll, out viewportHost, out headerBounds))
                break;
        }
    }

    private void EnsureTreeHeaderVisibleMinimally(TreeViewItem row, string email)
    {
        var scroll = FindScrollViewer(PeopleList);
        if (scroll is null) return;
        PeopleList.UpdateLayout();
        row = FindReportingRow(email, realize: false, out _) ?? row;
        if (!TryGetSelectionRevealHeaderBounds(row, PeopleList, scroll, out var viewportHost, out var headerBounds))
            return;

        for (var pass = 0; pass < 2; pass++)
        {
            if (scroll.ScrollableHeight <= 0) break;
            var viewportHeight = viewportHost.ActualHeight;
            double deltaDip;
            if (headerBounds.Top < -SelectionRevealToleranceDip)
                deltaDip = headerBounds.Top;
            else if (headerBounds.Bottom > viewportHeight + SelectionRevealToleranceDip)
                deltaDip = headerBounds.Bottom - viewportHeight;
            else
                break;

            var targetOffset = Math.Clamp(scroll.VerticalOffset + deltaDip, 0, scroll.ScrollableHeight);
            if (Math.Abs(targetOffset - scroll.VerticalOffset) <= SelectionRevealToleranceDip) break;
            scroll.ScrollToVerticalOffset(targetOffset);
            PeopleList.UpdateLayout();

            var updated = FindReportingRow(email, realize: false, out _);
            if (updated is null ||
                !TryGetSelectionRevealHeaderBounds(updated, PeopleList, scroll, out viewportHost, out headerBounds))
                break;
        }
    }
}
