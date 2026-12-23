using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Models;

namespace CDir.Controls;

/// <summary>Supplies the shared sidebar viewport to a nested virtualizing tree.</summary>
public sealed class SidebarTreeViewport : VirtualizingPanel
{
    private Rect Viewport = Rect.Empty;
    private Rect PendingViewport = Rect.Empty;
    private bool ViewportUpdateQueued;
    private ScrollViewer? Sidebar;

    protected override bool CanHierarchicallyScrollAndVirtualizeCore => true;

    public SidebarTreeViewport()
    {
        this.Loaded += (_, _) =>
        {
            for (DependencyObject? Parent = VisualTreeHelper.GetParent(this); Parent is not null; Parent = VisualTreeHelper.GetParent(Parent))
                if (Parent is ScrollViewer { Name: "SidebarScroll" } Scroll)
                {
                    this.Sidebar = Scroll;
                    break;
                }
            this.LayoutUpdated += this.UpdateViewport;
            this.UpdateViewport(this, EventArgs.Empty);
        };
        this.Unloaded += (_, _) =>
        {
            this.LayoutUpdated -= this.UpdateViewport;
            this.Sidebar = null;
            this.Viewport = Rect.Empty;
            this.PendingViewport = Rect.Empty;
        };
    }

    private void UpdateViewport(object? Sender, EventArgs Args)
    {
        if (this.Sidebar is not { } Scroll || Scroll.ViewportHeight <= 0 || !this.IsVisible
            || this.Children.Count == 0 || this.Children[0] is not SidebarVirtualizedTree Tree) return;
        var Bounds = Scroll.TransformToVisual(this)
            .TransformBounds(new Rect(0, 0, Scroll.ViewportWidth, Scroll.ViewportHeight));
        // Keep a small margin so estimates for newly realized rows do not
        // continually invalidate the viewport as a section moves by a few DIPs.
        const int Margin = 32;
        var Top = Math.Max(0, Math.Floor(Bounds.Top) - Margin);
        var Next = new Rect(0, Top, Math.Ceiling(Bounds.Width), Math.Max(0, Math.Ceiling(Bounds.Bottom) + Margin - Top));
        var EnableVirtualization = !Tree.UseVirtualization && Tree.NeedsVirtualization();
        if (!EnableVirtualization && !this.PendingViewport.IsEmpty
            && Math.Abs(this.PendingViewport.Top - Next.Top) <= Margin / 2
            && Math.Abs(this.PendingViewport.Bottom - Next.Bottom) <= Margin / 2
            && Math.Abs(this.PendingViewport.Width - Next.Width) <= Margin / 2) return;
        this.PendingViewport = Next;
        if (this.ViewportUpdateQueued) return;
        this.ViewportUpdateQueued = true;
        // Applying the new extent can move later sections. Let the current
        // render pass finish before feeding those positions back into measure.
        this.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            this.ViewportUpdateQueued = false;
            if (!this.IsLoaded || this.PendingViewport.IsEmpty) return;
            this.Viewport = this.PendingViewport;
            Tree.SetViewport(this.Viewport);
            if (!Tree.UseVirtualization && Tree.NeedsVirtualization()) Tree.UseVirtualization = true;
        });
    }

    protected override Size MeasureOverride(Size Available)
    {
        if (this.Children.Count == 0) return default;
        var Tree = (SidebarVirtualizedTree)this.Children[0];
        var Bounds = this.Viewport.IsEmpty
            ? new Rect(0, 0, double.IsFinite(Available.Width) ? Available.Width : 320, 480)
            : this.Viewport;
        Tree.SetViewport(Bounds);
        Tree.Measure(Available);
        return Tree.DesiredSize;
    }

    protected override Size ArrangeOverride(Size Size)
    {
        if (this.Children.Count > 0) this.Children[0].Arrange(new Rect(Size));
        return Size;
    }
}

public sealed class SidebarVirtualizedTree : TreeView, IHierarchicalVirtualizationAndScrollInfo
{
    public static readonly DependencyProperty UseVirtualizationProperty =
        DependencyProperty.Register(nameof(UseVirtualization), typeof(bool), typeof(SidebarVirtualizedTree));
    public bool UseVirtualization
    {
        get => (bool)this.GetValue(UseVirtualizationProperty);
        set => this.SetValue(UseVirtualizationProperty, value);
    }

    private HierarchicalVirtualizationConstraints Constraints;

    internal bool NeedsVirtualization()
    {
        // Estimating the height of a short nested tree is more expensive than
        // measuring it and can churn the shared extent during branch switches.
        // Limit this check by a row budget, even for a deeply expanded tree.
        var Remaining = 256;
        return ExceedsBudget(this.Items.OfType<FolderNode>());

        bool ExceedsBudget(IEnumerable<FolderNode> Nodes)
        {
            foreach (var Node in Nodes)
                if (--Remaining < 0 || Node.Children.Count > Remaining && Node.IsLoaded
                    || Node.IsExpanded && ExceedsBudget(Node.Children)) return true;
            return false;
        }
    }

    internal void SetViewport(Rect Viewport)
    {
        var Next = new HierarchicalVirtualizationConstraints(new VirtualizationCacheLength(96),
            VirtualizationCacheLengthUnit.Pixel, Viewport);
        // WPF's constraints equality operator can ignore the viewport rectangle.
        if (this.Constraints.Viewport == Viewport && this.Constraints.CacheLength == Next.CacheLength) return;
        this.Constraints = Next;
        ((IHierarchicalVirtualizationAndScrollInfo)this).ItemsHost?.InvalidateMeasure();
    }

    HierarchicalVirtualizationConstraints IHierarchicalVirtualizationAndScrollInfo.Constraints
    {
        get => this.Constraints;
        set => this.Constraints = value;
    }
    HierarchicalVirtualizationHeaderDesiredSizes IHierarchicalVirtualizationAndScrollInfo.HeaderDesiredSizes => default;
    HierarchicalVirtualizationItemDesiredSizes IHierarchicalVirtualizationAndScrollInfo.ItemDesiredSizes { get; set; }
    Panel? IHierarchicalVirtualizationAndScrollInfo.ItemsHost => SidebarTreeItemsPanel.For(this);
    bool IHierarchicalVirtualizationAndScrollInfo.MustDisableVirtualization { get; set; }
    bool IHierarchicalVirtualizationAndScrollInfo.InBackgroundLayout { get; set; }

}

public sealed class SidebarTreeItemsPanel : VirtualizingStackPanel
{
    [ThreadStatic]
    private static int MeasureDepth;
    internal static bool IsRealizingRows => MeasureDepth != 0;

    internal static SidebarTreeItemsPanel? For(ItemsControl Owner)
    {
        var Part = Owner is TreeViewItem ? "ItemsHost" : "TreeItems";
        return Owner.Template?.FindName(Part, Owner) is ItemsPresenter Presenter && VisualTreeHelper.GetChildrenCount(Presenter) != 0
            ? VisualTreeHelper.GetChild(Presenter, 0) as SidebarTreeItemsPanel : null;
    }

    // The shared viewport wrapper is a layout parent, not an item generator.
    // Remeasure the extent on collection changes instead of using the native
    // shortcut that tries to send the change through a parent's generator.
    protected override bool ShouldItemsChangeAffectLayoutCore(bool AreItemChangesLocal, ItemsChangedEventArgs Args) => true;

    protected override Size MeasureOverride(Size Available)
    {
        ++MeasureDepth;
        try
        {
            var Desired = base.MeasureOverride(Available);
            // The physical horizontal scroller must include retained drive
            // headers even when the current vertical slice did not size them.
            foreach (UIElement Child in this.InternalChildren)
                if (!GetIsContainerVirtualizable(Child)) Desired.Width = Math.Max(Desired.Width, Child.DesiredSize.Width);
            return Desired;
        }
        finally { --MeasureDepth; }
    }
}
