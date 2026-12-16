using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop.Tests;

internal static class SelectionRevealTestSupport
{
    internal static async Task LayoutAndSettleAsync(MainWindow window, double width = 1100, double height = 900)
    {
        WpfTestHost.Layout(window, width, height);
        await WpfTestHost.SettleAsync();
        WpfTestHost.Layout(window, width, height);
        await WpfTestHost.SettleAsync();
    }

    internal static ScrollViewer FindScrollViewer(DependencyObject control) =>
        WpfTestHost.VisualDescendants(control).OfType<ScrollViewer>().First();

    internal static FrameworkElement ViewportHostOf(FrameworkElement control, ScrollViewer scroll) =>
        scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is FrameworkElement presenter &&
        presenter.ActualHeight > 0
            ? presenter
            : control;

    internal static TreeViewItem? TryFindRealizedTreeRow(MainWindow window, string email) =>
        WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
            .FirstOrDefault(item => item.DataContext is ReportingNode node &&
                node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    internal static TreeViewItem FindRealizedTreeRow(MainWindow window, string email) =>
        WpfTestHost.VisualDescendants(window.PeopleList).OfType<TreeViewItem>()
            .Single(item => item.DataContext is ReportingNode node &&
                node.Person.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    internal static Rect HeaderBoundsInViewport(FrameworkElement row, FrameworkElement viewportHost)
    {
        var header = row is TreeViewItem item
            ? (item.Template?.FindName("Row", item) as FrameworkElement
                ?? item.Template?.FindName("PART_Header", item) as FrameworkElement
                ?? row)
            : row;
        var height = ReferenceEquals(header, row) && row is TreeViewItem
            ? Math.Min(28, row.ActualHeight)
            : header.ActualHeight;
        return header.TransformToAncestor(viewportHost)
            .TransformBounds(new Rect(0, 0, Math.Max(1, header.ActualWidth), height));
    }

    internal static async Task ActivateSearchAsync(MainWindow window, string query, string expectedEmail)
    {
        window.SearchQuery.Text = query;
        await WpfTestHost.WaitUntilAsync(window, () =>
            window.SearchResults.Items.Cast<PersonSearchResult>().Any(r =>
                r.Person.Email.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase)));
        window.SearchResults.SelectedItem = window.SearchResults.Items.Cast<PersonSearchResult>()
            .Single(r => r.Person.Email.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase));
        WpfTestHost.RaiseKey(window, window.SearchResults, Key.Enter);
        await WpfTestHost.WaitUntilAsync(window, () =>
            window.Email.Text.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase) &&
            window.SearchQuery.Text == "");
    }
}
