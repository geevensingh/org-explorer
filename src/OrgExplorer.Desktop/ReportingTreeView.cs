using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace OrgExplorer.Desktop;

public sealed class ReportingTreePanel : VirtualizingStackPanel, IScrollInfo
{
    // Recycled row sizes can retain a wider extent after the vertical gutter appears.
    double IScrollInfo.ExtentWidth => CanHorizontallyScroll ? ExtentWidth : ViewportWidth;

    void IScrollInfo.SetHorizontalOffset(double offset) =>
        base.SetHorizontalOffset(CanHorizontallyScroll ? offset : 0);

    Rect IScrollInfo.MakeVisible(Visual visual, Rect rectangle) =>
        ItemsControl.GetItemsOwner(this) is ReportingTreeView { IsBringIntoViewSuppressed: true }
            ? rectangle
            : base.MakeVisible(visual, rectangle);

    void IScrollInfo.LineLeft() { if (CanHorizontallyScroll) LineLeft(); }
    void IScrollInfo.LineRight() { if (CanHorizontallyScroll) LineRight(); }
    void IScrollInfo.PageLeft() { if (CanHorizontallyScroll) PageLeft(); }
    void IScrollInfo.PageRight() { if (CanHorizontallyScroll) PageRight(); }
    void IScrollInfo.MouseWheelLeft() { if (CanHorizontallyScroll) MouseWheelLeft(); }
    void IScrollInfo.MouseWheelRight() { if (CanHorizontallyScroll) MouseWheelRight(); }
}

public sealed class ReportingTreeView : TreeView
{
    private int bringIntoViewSuppressionDepth;
    private bool pointerSuppressionActive;

    internal Action<TreeViewItem>? RestoreItem { get; set; }
    internal Action? TextGeometryChanged { get; set; }
    internal Action<TreeViewItem>? DirectRowClicked { get; set; }
    internal bool IsCollapsingItem => collapsingDepth > 0;
    private int collapsingDepth;

    internal bool IsBringIntoViewSuppressed => bringIntoViewSuppressionDepth > 0;

    public ReportingTreeView()
    {
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(HandlePreviewMouseDown), handledEventsToo: true);
        AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler(HandleMouseDown), handledEventsToo: true);
    }

    internal BringIntoViewSuppressionScope SuppressBringIntoView() => new(this);

    internal readonly struct BringIntoViewSuppressionScope : IDisposable
    {
        private readonly ReportingTreeView owner;

        internal BringIntoViewSuppressionScope(ReportingTreeView owner)
        {
            this.owner = owner;
            owner.bringIntoViewSuppressionDepth++;
        }

        public void Dispose() => owner.bringIntoViewSuppressionDepth = Math.Max(0, owner.bringIntoViewSuppressionDepth - 1);
    }

    private void HandlePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (!IsInsideReportingRow(e.OriginalSource as DependencyObject)) return;
        BeginPointerSuppression();
    }

    private void HandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            EndPointerSuppression();
    }

    private void BeginPointerSuppression()
    {
        if (pointerSuppressionActive) return;
        pointerSuppressionActive = true;
        bringIntoViewSuppressionDepth++;
        // Guarantee cleanup if PreviewMouseDown is cancelled before MouseDown bubbles back.
        Dispatcher.BeginInvoke(EndPointerSuppression, DispatcherPriority.Input);
    }

    private void EndPointerSuppression()
    {
        if (!pointerSuppressionActive) return;
        pointerSuppressionActive = false;
        bringIntoViewSuppressionDepth = Math.Max(0, bringIntoViewSuppressionDepth - 1);
    }

    private static DependencyObject? ParentOf(DependencyObject current) =>
        current is Visual or Visual3D
            ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    private static bool IsInsideReportingRow(DependencyObject? source)
    {
        for (var current = source; current is not null; current = ParentOf(current))
            if (current is TreeViewItem) return true;
        return false;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == FontFamilyProperty || e.Property == FontSizeProperty ||
            e.Property == FontWeightProperty || e.Property == FontStyleProperty ||
            e.Property == FontStretchProperty || e.Property == FlowDirectionProperty)
            TextGeometryChanged?.Invoke();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        TextGeometryChanged?.Invoke();
    }

    protected override DependencyObject GetContainerForItemOverride() =>
        new ReportingTreeViewItem(this, RestoreContainer);

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        // WPF restores its item cache after preparation; Loaded is too late for cold rows.
        RestoreContainer(element);
    }

    private void RestoreContainer(DependencyObject element)
    {
        if (element is TreeViewItem container) RestoreItem?.Invoke(container);
    }

    private sealed class ReportingTreeViewItem(ReportingTreeView owner, Action<DependencyObject> restore) : TreeViewItem
    {
        private readonly ReportingTreeView owner = owner;
        private int collapsingCount;

        static ReportingTreeViewItem()
        {
            EventManager.RegisterClassHandler(
                typeof(ReportingTreeViewItem),
                RequestBringIntoViewEvent,
                new RequestBringIntoViewEventHandler(HandleRequestBringIntoView));
            // TreeViewItem.OnIsExpandedChanged calls HandleSelectionAndCollapsed before OnCollapsed,
            // so track true->false transitions across coercion and property-change notification.
            IsExpandedProperty.OverrideMetadata(
                typeof(ReportingTreeViewItem),
                new FrameworkPropertyMetadata(OnIsExpandedChanged, CoerceIsExpanded));
        }

        private static void HandleRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
        {
            if (sender is ReportingTreeViewItem item && item.owner.IsBringIntoViewSuppressed)
                e.Handled = true;
        }

        protected override DependencyObject GetContainerForItemOverride() =>
            new ReportingTreeViewItem(owner, restore);

        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            restore(element);
        }

        private static object CoerceIsExpanded(DependencyObject d, object baseValue)
        {
            if (d is ReportingTreeViewItem item && baseValue is false && item.IsExpanded)
            {
                item.collapsingCount++;
                item.owner.collapsingDepth++;
            }
            return baseValue;
        }

        private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ReportingTreeViewItem item && e.OldValue is true && e.NewValue is false && item.collapsingCount > 0)
            {
                item.collapsingCount--;
                item.owner.collapsingDepth = Math.Max(0, item.owner.collapsingDepth - 1);
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (e.Handled || !IsEnabled || !IsDirectRowClick(e.OriginalSource as DependencyObject))
            {
                base.OnMouseLeftButtonDown(e);
                return;
            }
            using (owner.SuppressBringIntoView())
            {
                base.OnMouseLeftButtonDown(e);
                if (!e.Handled && !IsVisible)
                {
                    if (FocusManager.GetFocusScope(this) is { } scope)
                        FocusManager.SetFocusedElement(scope, this);
                    if (!IsSelected) IsSelected = true;
                    e.Handled = true;
                }
            }
            if (e.Handled)
                owner.DirectRowClicked?.Invoke(this);
        }

        private bool IsDirectRowClick(DependencyObject? source)
        {
            for (var current = source; current is not null; current = ParentOf(current))
            {
                if (current is ToggleButton) return false;
                if (current is TreeViewItem item) return ReferenceEquals(item, this);
            }
            return false;
        }
    }
}
