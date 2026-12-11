using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using OrgExplorer.Workflow;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private readonly TimeProvider treeSizingClock;
    private ITimer? treeSizingTimer;
    private int treeSizingRequest;
    private string? treeSizingWorkspace;
    private double? temporaryPeopleWidth;
    private bool treeSizingPaused;
    private bool treeSizingQuietPending;
    private double treeSizingGeometry;

    private void InitializeTreeSizing()
    {
        PeopleList.TextGeometryChanged = QueueTreeSizing;
        PeopleList.PreviewMouseDown += (_, _) => PostponeTreeFit();
        PeopleList.PreviewMouseWheel += (_, _) => PostponeTreeFit();
        PeopleList.PreviewKeyDown += (_, _) => PostponeTreeFit();
        PeopleList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 && ReferenceEquals(e.OriginalSource, FindScrollViewer(PeopleList)))
                PostponeTreeFit();
        }));
        PeopleList.SelectedItemChanged += (_, _) => PostponeTreeFit();
        Closed += (_, _) => CancelTreeSizing();
    }

    private void CancelTreeSizing()
    {
        treeSizingRequest++;
        treeSizingTimer?.Dispose();
        treeSizingTimer = null;
        treeSizingQuietPending = false;
    }

    private void ResetTreeSizing()
    {
        CancelTreeSizing();
        temporaryPeopleWidth = null;
        treeSizingPaused = false;
        treeSizingWorkspace = workflow.Compatibility.WorkspacePath;
        treeSizingGeometry = 0;
    }

    private void EnsureTreeSizingWorkspace()
    {
        if (!string.Equals(treeSizingWorkspace, workflow.Compatibility.WorkspacePath, StringComparison.OrdinalIgnoreCase))
            ResetTreeSizing();
    }

    private void PauseTreeSizing()
    {
        CancelTreeSizing();
        temporaryPeopleWidth = null;
        treeSizingPaused = true;
    }

    private double PreferredPeopleWidth()
    {
        var usable = ExplorerPanel.ActualWidth - DividerWidth;
        return Math.Clamp(usable * workflow.PaneProportions.PeoplePercent / 100,
            PeopleMinimum, Math.Max(PeopleMinimum, usable - PersonMinimum));
    }

    private double AutomaticPeopleCeiling()
    {
        var usable = ExplorerPanel.ActualWidth - DividerWidth;
        return Math.Min(usable / 2, usable - PersonMinimum);
    }

    private bool CanSizeTree => wideWorkspace && !draggingPane &&
        workflow.IsWorkspaceCurrent && treeSizingWorkspace is not null &&
        workflow.PeopleTreeExpansion is not { IsRunning: true };

    private void CheckTreeSizingGeometry()
    {
        if (treeSizingGeometry == ExplorerPanel.ActualWidth) return;
        treeSizingGeometry = ExplorerPanel.ActualWidth;
        QueueTreeSizing();
    }

    private void QueueTreeSizing()
    {
        EnsureTreeSizingWorkspace();
        CancelTreeSizing();
        if (!CanSizeTree) return;
        ScheduleTreeSizing(TimeSpan.FromMilliseconds(150), quiet: false);
    }

    private void QueueTreeFit()
    {
        if (!CanSizeTree || (!treeSizingPaused && temporaryPeopleWidth is null)) return;
        if (RequiredPeopleWidth() <= PreferredPeopleWidth())
            ScheduleTreeSizing(TimeSpan.FromSeconds(2), quiet: true);
    }

    private void PostponeTreeFit()
    {
        if (!treeSizingQuietPending) return;
        CancelTreeSizing();
        if (CanSizeTree)
            ScheduleTreeSizing(TimeSpan.FromSeconds(2), quiet: true);
    }

    private void ScheduleTreeSizing(TimeSpan delay, bool quiet)
    {
        var request = ++treeSizingRequest;
        var workspace = treeSizingWorkspace;
        var geometry = ExplorerPanel.ActualWidth;
        var roots = PeopleList.ItemsSource;
        var expansion = expandedPeople.ToHashSet(StringComparer.OrdinalIgnoreCase);
        treeSizingTimer?.Dispose();
        treeSizingQuietPending = quiet;
        treeSizingTimer = treeSizingClock.CreateTimer(_ => Dispatcher.BeginInvoke(() =>
        {
            if (request != treeSizingRequest || !CanSizeTree ||
                !string.Equals(workspace, workflow.Compatibility.WorkspacePath, StringComparison.OrdinalIgnoreCase) ||
                geometry != ExplorerPanel.ActualWidth)
                return;
            CancelTreeSizing();
            if (!ReferenceEquals(roots, PeopleList.ItemsSource) ||
                !ReferenceEquals(roots, workflow.ReportingRoots) || !expansion.SetEquals(expandedPeople))
            {
                QueueTreeFit();
                return;
            }
            var required = RequiredPeopleWidth();
            var preferred = PreferredPeopleWidth();
            if (quiet)
            {
                if (required > preferred) return;
                treeSizingPaused = false;
                temporaryPeopleWidth = null;
                ArrangeWorkspace();
                return;
            }
            if (!treeSizingPaused && required > preferred)
            {
                var allocation = Math.Min(required, AutomaticPeopleCeiling());
                if (allocation > Math.Max(preferred, temporaryPeopleWidth ?? 0))
                {
                    temporaryPeopleWidth = allocation;
                    ArrangeWorkspace();
                }
            }
            if (CanSizeTree && (treeSizingPaused || temporaryPeopleWidth is not null) && required <= preferred)
                ScheduleTreeSizing(TimeSpan.FromSeconds(2), quiet: true);
        }, DispatcherPriority.Background), null, delay, Timeout.InfiniteTimeSpan);
    }

    private double RequiredPeopleWidth()
    {
        // Measure the real compiled row template without attaching containers or
        // children to the virtualized tree. Tooltip-only identity is not measured.
        var template = (DataTemplate)PeopleList.FindResource(new DataTemplateKey(typeof(ReportingNode)));
        var header = (TextBlock)template.LoadContent();
        var displayedText = BindingOperations.GetBinding(header, TextBlock.TextProperty);
        var row = new TreeViewItem
        {
            Header = header,
            Style = PeopleList.ItemContainerStyle,
            FontFamily = PeopleList.FontFamily,
            FontSize = PeopleList.FontSize,
            FontWeight = PeopleList.FontWeight,
            FontStyle = PeopleList.FontStyle,
            FontStretch = PeopleList.FontStretch,
            FlowDirection = PeopleList.FlowDirection
        };
        VisualTreeHelper.SetRootDpi(row, VisualTreeHelper.GetDpi(PeopleList));
        var stack = new Stack<(ReportingNode Node, int Depth)>();
        foreach (var node in PeopleList.Items.OfType<ReportingNode>()) stack.Push((node, 0));
        var maximum = 0d;
        var indentation = 0d;
        var childShare = 1d;
        var childMinimum = 0d;
        while (stack.TryPop(out var exposed))
        {
            header.DataContext = exposed.Node;
            row.DataContext = exposed.Node;
            // A detached template cannot wait for inherited-context dispatcher updates.
            BindingOperations.SetBinding(header, TextBlock.TextProperty, new Binding
            {
                Path = displayedText.Path, Source = exposed.Node, Converter = displayedText.Converter,
                ConverterParameter = displayedText.ConverterParameter, ConverterCulture = displayedText.ConverterCulture,
                StringFormat = displayedText.StringFormat
            });
            InvalidateRowMeasurement(row);
            row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (indentation == 0 && VisualTreeHelper.GetChildrenCount(row) > 0 &&
                VisualTreeHelper.GetChild(row, 0) is Grid grid)
            {
                indentation = grid.ColumnDefinitions[0].MaxWidth;
                childShare = grid.ColumnDefinitions[1].Width.Value / grid.ColumnDefinitions[0].Width.Value;
                childMinimum = grid.ColumnDefinitions[1].MinWidth;
            }
            var content = (Border)row.Template.FindName("Row", row);
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = Math.Max(content.DesiredSize.Width, childMinimum);
            // Invert the template's compressed 1:8 indentation from the leaf
            // outwards, rather than charging 18 DIP at every constrained level.
            var remaining = width > childMinimum ? exposed.Depth : 0;
            while (remaining > 0 && width < indentation * childShare)
            {
                width += width / childShare;
                remaining--;
            }
            width += remaining * indentation;
            maximum = Math.Max(maximum, width);
            if (expandedPeople.Contains(exposed.Node.Person.Email))
                foreach (var child in exposed.Node.Reports) stack.Push((child, exposed.Depth + 1));
        }
        var container = (FrameworkElement)PeoplePanel.Content;
        var chrome = PeoplePanel.Padding.Left + PeoplePanel.Padding.Right +
            PeoplePanel.BorderThickness.Left + PeoplePanel.BorderThickness.Right +
            container.Margin.Left + container.Margin.Right +
            BrowsingPanel.Margin.Left + BrowsingPanel.Margin.Right +
            PeopleList.Margin.Left + PeopleList.Margin.Right;
        return maximum + chrome + PeopleList.Padding.Left + PeopleList.Padding.Right +
            PeopleList.BorderThickness.Left + PeopleList.BorderThickness.Right + SystemParameters.VerticalScrollBarWidth;
    }

    private static void InvalidateRowMeasurement(DependencyObject element)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            InvalidateRowMeasurement(VisualTreeHelper.GetChild(element, index));
        if (element is UIElement control) control.InvalidateMeasure();
    }
}
