using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace OrgExplorer.Desktop;

public sealed class ReportingTreePanel : VirtualizingStackPanel, IScrollInfo
{
    // Recycled row sizes can retain a wider extent after the vertical gutter appears.
    double IScrollInfo.ExtentWidth => CanHorizontallyScroll ? ExtentWidth : ViewportWidth;

    void IScrollInfo.SetHorizontalOffset(double offset) =>
        base.SetHorizontalOffset(CanHorizontallyScroll ? offset : 0);

    void IScrollInfo.LineLeft() { if (CanHorizontallyScroll) LineLeft(); }
    void IScrollInfo.LineRight() { if (CanHorizontallyScroll) LineRight(); }
    void IScrollInfo.PageLeft() { if (CanHorizontallyScroll) PageLeft(); }
    void IScrollInfo.PageRight() { if (CanHorizontallyScroll) PageRight(); }
    void IScrollInfo.MouseWheelLeft() { if (CanHorizontallyScroll) MouseWheelLeft(); }
    void IScrollInfo.MouseWheelRight() { if (CanHorizontallyScroll) MouseWheelRight(); }
}

public sealed class ReportingTreeView : TreeView
{
    internal Action<TreeViewItem>? RestoreItem { get; set; }
    internal Action? TextGeometryChanged { get; set; }
    internal bool IsCollapsingItem => collapsingDepth > 0;
    private int collapsingDepth;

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

    private sealed class ReportingTreeViewItem : TreeViewItem
    {
        static ReportingTreeViewItem()
        {
            // TreeViewItem.OnIsExpandedChanged calls HandleSelectionAndCollapsed before OnCollapsed,
            // so track true->false transitions across coercion and property-change notification.
            IsExpandedProperty.OverrideMetadata(
                typeof(ReportingTreeViewItem),
                new FrameworkPropertyMetadata(OnIsExpandedChanged, CoerceIsExpanded));
        }

        private readonly ReportingTreeView owner;
        private readonly Action<DependencyObject> restore;
        private int collapsingCount;

        public ReportingTreeViewItem(ReportingTreeView owner, Action<DependencyObject> restore)
        {
            this.owner = owner;
            this.restore = restore;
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
    }
}
