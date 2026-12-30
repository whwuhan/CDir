using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using System.Diagnostics;
using CDir.Models;

namespace CDir.Controls;

/// <summary>Supplies the shared sidebar viewport to a nested virtualizing tree.</summary>
public sealed class SidebarTreeViewport : VirtualizingPanel
{
    private const double BufferGuard = 96;
    private const double PrefetchStep = 160;
    private const int PrefetchIdleMilliseconds = 64;
    // Larger trees keep a working set so that thousands of live WPF templates
    // cannot make every subsequent resize or theme change a full-tree layout.
    internal const int FullPreparationRowLimit = 1536;
    private readonly DispatcherTimer PrefetchTimer;
    private Rect PrefetchTarget;
    private double PreviousTop;
    private double PreviousBottom;
    private long LastViewportChange;
    private bool ScrollDown = true;
    private ScrollViewer? Sidebar;
    private bool LocatedSidebar;

    protected override bool CanHierarchicallyScrollAndVirtualizeCore => true;

    public SidebarTreeViewport()
    {
        this.PrefetchTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, this.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        this.PrefetchTimer.Tick += this.Prefetch;
        this.Loaded += (_, _) =>
        {
            // A reattached tab can reuse already measured content. Reconnect
            // here even when WPF does not call MeasureOverride again.
            this.LocateSidebar();
            this.LayoutUpdated += this.UpdateViewport;
            this.UpdateViewport(this, EventArgs.Empty);
        };
        this.Unloaded += (_, _) =>
        {
            this.LayoutUpdated -= this.UpdateViewport;
            this.PrefetchTimer.Stop();
            this.Sidebar = null;
            this.LocatedSidebar = false;
            this.PrefetchTarget = default;
            this.PreviousTop = 0;
            this.PreviousBottom = 0;
        };
    }

    private void UpdateViewport(object? Sender, EventArgs Args)
    {
        if (this.Sidebar is not { } Scroll || Scroll.ViewportHeight <= 0 || !this.IsVisible
            || this.Children.Count == 0 || this.Children[0] is not SidebarVirtualizedTree Tree)
        {
            this.PrefetchTimer.Stop();
            return;
        }
        var Height = Math.Ceiling(this.ActualHeight);
        var Panel = SidebarTreeItemsPanel.For(Tree);
        // Child data can change while its panel is collapsed or unrealized. The
        // root still has to recompute its model extent before it can expose it.
        if (Panel is { HasStaleRootGeometry: true }) Panel.InvalidateMeasure();
        var PrepareAll = Panel is { RowCount: > 0 and <= FullPreparationRowLimit };
        var Current = Tree.BufferedViewport;
        if (PrepareAll && Current.Top == 0 && Current.Bottom == Height)
        {
            this.PrefetchTimer.Stop();
            return;
        }
        var Bounds = Scroll.TransformToVisual(this)
            .TransformBounds(new Rect(0, 0, Scroll.ViewportWidth, Scroll.ViewportHeight));
        var Top = Math.Clamp(Math.Floor(Bounds.Top), 0, Height);
        var Bottom = Math.Clamp(Math.Ceiling(Bounds.Bottom), Top, Height);
        var Buffer = Math.Max(128, Math.Ceiling(Scroll.ViewportHeight));
        if (Top != this.PreviousTop || Bottom != this.PreviousBottom)
        {
            this.ScrollDown = Top != this.PreviousTop ? Top > this.PreviousTop : Bottom > this.PreviousBottom;
            this.LastViewportChange = Environment.TickCount64;
        }
        this.PreviousTop = Top;
        this.PreviousBottom = Bottom;
        if (Bottom <= Top)
        {
            this.PrefetchTimer.Stop();
            if (!PrepareAll && (Bounds.Bottom < -Buffer || Bounds.Top > Height + Buffer))
                SetViewport(Tree, 0, 0);
            return;
        }

        var TargetTop = PrepareAll ? 0 : Math.Max(0, Top - Buffer);
        var TargetBottom = PrepareAll ? Height : Math.Min(Height, Bottom + Buffer);
        var Exposed = Current.Height == 0 || Top < Current.Top || Bottom > Current.Bottom;
        if (Exposed)
        {
            // Present missing visible rows in the current layout pass. Keep
            // overlapping rows for reversals, but never fill a gap left by a jump.
            var Overlaps = Current.Height > 0 && Current.Bottom > Top && Current.Top < Bottom;
            SetViewport(Tree,
                Overlaps ? Math.Max(TargetTop, Math.Min(Top, Current.Top)) : Top,
                Overlaps ? Math.Min(TargetBottom, Math.Max(Bottom, Current.Bottom)) : Bottom);
            Current = Tree.BufferedViewport;
        }
        if (!PrepareAll && Current.Height > Bottom - Top + 2 * Buffer)
            SetViewport(Tree, Math.Max(TargetTop, Current.Top), Math.Min(TargetBottom, Current.Bottom));
        var NeedsAhead = Tree.BufferedViewport.Bottom < Math.Min(Height, Bottom + BufferGuard);
        var NeedsBehind = Tree.BufferedViewport.Top > Math.Max(0, Top - BufferGuard);
        if (PrepareAll || Exposed || NeedsAhead || NeedsBehind || this.PrefetchTimer.IsEnabled)
        {
            this.PrefetchTarget = new Rect(0, TargetTop, 0, TargetBottom - TargetTop);
            if (!this.PrefetchTimer.IsEnabled) this.PrefetchTimer.Start();
        }
    }

    private void Prefetch(object? Sender, EventArgs E)
    {
        if (Environment.TickCount64 - this.LastViewportChange < PrefetchIdleMilliseconds) return;
        if (this.Children.Count == 0 || this.Children[0] is not SidebarVirtualizedTree Tree)
        {
            this.PrefetchTimer.Stop();
            return;
        }
        var Top = Tree.BufferedViewport.Top;
        var Bottom = Tree.BufferedViewport.Bottom;
        var Before = Top > this.PrefetchTarget.Top;
        var After = Bottom < this.PrefetchTarget.Bottom;
        if (!Before && !After)
        {
            this.PrefetchTimer.Stop();
            return;
        }
        // WPF containers are dispatcher-affine. Extend the cache in small idle
        // steps so input and rendering can run between them.
        if (After && (this.ScrollDown || !Before)) Bottom += PrefetchStep;
        else Top -= PrefetchStep;
        SetViewport(Tree, Math.Max(Top, this.PrefetchTarget.Top), Math.Min(Bottom, this.PrefetchTarget.Bottom));
    }

    private static void SetViewport(SidebarVirtualizedTree Tree, double Top, double Bottom)
        => Tree.SetViewport(new Rect(0, Top, 0, Bottom - Top));

    internal void ResetViewport(SidebarVirtualizedTree Tree)
    {
        if (this.Sidebar is null) return;
        this.PrefetchTimer.Stop();
        this.LastViewportChange = Environment.TickCount64;
        SetViewport(Tree, 0, 0);
    }

    private void LocateSidebar()
    {
        this.LocatedSidebar = true;
        this.Sidebar = null;
        for (DependencyObject? Parent = VisualTreeHelper.GetParent(this); Parent is not null; Parent = VisualTreeHelper.GetParent(Parent))
            if (Parent is ScrollViewer { Name: "SidebarScroll" } Scroll)
            {
                this.Sidebar = Scroll;
                break;
            }
    }

    protected override Size MeasureOverride(Size Available)
    {
        if (this.Children.Count == 0) return default;
        var Tree = (SidebarVirtualizedTree)this.Children[0];
        if (!this.LocatedSidebar) this.LocateSidebar();
        if (this.Sidebar is null) SetViewport(Tree, 0, 480);
        Tree.Measure(Available);
        return Tree.DesiredSize;
    }

    protected override Size ArrangeOverride(Size Size)
    {
        if (this.Children.Count > 0) this.Children[0].Arrange(new Rect(Size));
        return Size;
    }
}

public sealed class SidebarVirtualizedTree : TreeView
{
    public static readonly DependencyProperty UseVirtualizationProperty =
        DependencyProperty.Register(nameof(UseVirtualization), typeof(bool), typeof(SidebarVirtualizedTree),
            new PropertyMetadata(true));
    public bool UseVirtualization
    {
        get => (bool)this.GetValue(UseVirtualizationProperty);
        set => this.SetValue(UseVirtualizationProperty, value);
    }

    private Rect Viewport;
    internal Rect BufferedViewport => this.Viewport;

    internal void SetViewport(Rect Viewport)
    {
        if (this.Viewport == Viewport) return;
        this.Viewport = Viewport;
        SidebarTreeItemsPanel.For(this)?.InvalidateMeasure();
    }
}

public sealed class SidebarTreeItemsPanel : VirtualizingPanel
{
    internal Action<string, long>? LayoutSample;
    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.RegisterAttached("RowHeight",
        typeof(double), typeof(SidebarTreeItemsPanel), new PropertyMetadata(double.NaN));
    public static double GetRowHeight(DependencyObject Owner) => (double)Owner.GetValue(RowHeightProperty);
    public static void SetRowHeight(DependencyObject Owner, double Value) => Owner.SetValue(RowHeightProperty, Value);

    public static readonly DependencyProperty RowFontSizeProperty = DependencyProperty.Register(nameof(RowFontSize),
        typeof(double), typeof(SidebarTreeItemsPanel), new FrameworkPropertyMetadata(12d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double RowFontSize { get => (double)this.GetValue(RowFontSizeProperty); set => this.SetValue(RowFontSizeProperty, value); }
    public static readonly DependencyProperty ShowPathsProperty = DependencyProperty.Register(nameof(ShowPaths),
        typeof(bool), typeof(SidebarTreeItemsPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public bool ShowPaths { get => (bool)this.GetValue(ShowPathsProperty); set => this.SetValue(ShowPathsProperty, value); }
    public static readonly DependencyProperty ShowDriveUsageProperty = DependencyProperty.Register(nameof(ShowDriveUsage),
        typeof(bool), typeof(SidebarTreeItemsPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public bool ShowDriveUsage { get => (bool)this.GetValue(ShowDriveUsageProperty); set => this.SetValue(ShowDriveUsageProperty, value); }

    private sealed class Geometry(double RowHeight, long Revision)
    {
        internal readonly double RowHeight = RowHeight;
        internal readonly long Revision = Revision;
        private readonly Dictionary<FolderNode, int> ExpandedCounts = [];

        internal int RowCount(object Item)
        {
            if (Item is not FolderNode { IsExpanded: true, Children.Count: > 0 } Node) return 1;
            if (this.ExpandedCounts.TryGetValue(Node, out var Count)) return Count;
            Count = 1;
            foreach (var Child in Node.Children) Count += this.RowCount(Child);
            this.ExpandedCounts.Add(Node, Count);
            return Count;
        }
    }

    private static readonly DependencyProperty SliceProperty = DependencyProperty.RegisterAttached("Slice",
        typeof(Slice), typeof(SidebarTreeItemsPanel), new PropertyMetadata(null, (Owner, _) =>
        {
            if (Owner is TreeViewItem Item) For(Item)?.InvalidateMeasure();
        }));
    private sealed record Slice(Geometry Geometry, double Top, double Bottom);
    private int[] Starts = [];
    internal int RowCount => this.Starts.Length == 0 ? 0 : this.Starts[^1];
    internal bool HasStaleRootGeometry => this.RootGeometry is { } Geometry && Geometry.Revision != FolderNode.LayoutRevision;
    private readonly List<int> DriveIndexes = [];
    private Geometry? RootGeometry;
    private Geometry? MeasuredGeometry;
    private (double Available, double FontSize, bool Paths, bool DriveUsage)? WidthKey;
    private double MeasuredWidth;
    private double RowHeight;
    private object? RequestedItem;
    [ThreadStatic]
    private static int MeasureDepth;
    internal static bool IsRealizingRows => MeasureDepth != 0;

    internal static SidebarTreeItemsPanel? For(ItemsControl Owner)
    {
        var Part = Owner is TreeViewItem ? "ItemsHost" : "TreeItems";
        return Owner.Template?.FindName(Part, Owner) is ItemsPresenter Presenter && VisualTreeHelper.GetChildrenCount(Presenter) != 0
            ? VisualTreeHelper.GetChild(Presenter, 0) as SidebarTreeItemsPanel : null;
    }

    internal IEnumerable<UIElement> RealizedChildrenInRange(double Top, double Bottom)
    {
        if (this.Starts.Length == 0 || this.RowHeight <= 0 || Bottom <= 0 || Bottom <= Top
            || ItemsControl.GetItemsOwner(this) is not ItemsControl Owner) yield break;
        var First = this.Boundary(Math.Max(0, Top), End: false);
        var End = Math.Min(Owner.Items.Count, this.Boundary(Bottom, End: true));
        for (var Index = First; Index < End; Index++)
            if (Owner.ItemContainerGenerator.ContainerFromIndex(Index) is UIElement Child) yield return Child;
    }

    protected override bool ShouldItemsChangeAffectLayoutCore(bool AreItemChangesLocal, ItemsChangedEventArgs Args) => true;

    protected override Size MeasureOverride(Size Available)
    {
        if (ItemsControl.GetItemsOwner(this) is not ItemsControl Owner) return default;
        Slice Visible;
        if (Owner is SidebarVirtualizedTree Tree)
        {
            var Viewport = Tree.BufferedViewport;
            var Font = TextElement.GetFontFamily(Tree);
            var Height = Math.Max(20, Math.Ceiling(Font.LineSpacing * this.RowFontSize) + 4);
            var Revision = FolderNode.LayoutRevision;
            if (this.RootGeometry is not { } Cached || Cached.RowHeight != Height || Cached.Revision != Revision)
                this.RootGeometry = new Geometry(Height, Revision);
            Visible = new Slice(this.RootGeometry!, Viewport.Top, Viewport.Bottom);
        }
        else if (Owner.GetValue(SliceProperty) is Slice ChildSlice) Visible = ChildSlice;
        else return default;

        var Sample = this.LayoutSample;
        var Start = Sample is null ? 0 : Stopwatch.GetTimestamp();
        ++MeasureDepth;
        try
        {
            // Derive extents from the folder model. The size of an expanded
            // container must never become an estimate for unseen siblings.
            var Items = Owner.Items;
            this.RowHeight = Visible.Geometry.RowHeight;
            if (!ReferenceEquals(this.MeasuredGeometry, Visible.Geometry) || this.Starts.Length != Items.Count + 1)
            {
                this.MeasuredGeometry = Visible.Geometry;
                if (this.Starts.Length != Items.Count + 1) this.Starts = new int[Items.Count + 1];
                this.DriveIndexes.Clear();
                for (var Index = 0; Index < Items.Count; Index++)
                {
                    var Item = Items[Index];
                    this.Starts[Index + 1] = this.Starts[Index] + Visible.Geometry.RowCount(Item);
                    if (Item is FolderNode { IsDrive: true }) this.DriveIndexes.Add(Index);
                }
            }
            _ = this.InternalChildren;
            var Generator = this.ItemContainerGenerator;
            var First = Boundary(Visible.Top, End: false);
            var End = Visible.Bottom > Visible.Top ? Boundary(Visible.Bottom, End: true) : First;
            var Keep = new SortedSet<int>(this.DriveIndexes);
            for (var Index = First; Index < End; Index++) Keep.Add(Index);
            if (this.RequestedItem is { } Requested)
            {
                var RequestedIndex = Items.IndexOf(Requested);
                if (RequestedIndex < 0 || RequestedIndex >= First && RequestedIndex < End) this.RequestedItem = null;
                else Keep.Add(RequestedIndex);
            }
            var Retained = new Dictionary<int, UIElement>();
            for (var Index = this.InternalChildren.Count - 1; Index >= 0; Index--)
            {
                var Child = this.InternalChildren[Index];
                var Position = new GeneratorPosition(Index, 0);
                var ItemIndex = Generator.IndexFromGeneratorPosition(Position);
                if (ItemIndex >= 0 && (Keep.Contains(ItemIndex) || Child.IsKeyboardFocusWithin))
                {
                    Keep.Add(ItemIndex);
                    Retained.Add(ItemIndex, Child);
                    continue;
                }
                Generator.Remove(Position, 1);
                this.RemoveInternalChildRange(Index, 1);
            }

            // A shorter newly visible row should not shrink the horizontal
            // extent and toggle the scrollbar in the middle of a wheel gesture.
            var Width = (Available.Width, this.RowFontSize, this.ShowPaths, this.ShowDriveUsage);
            if (this.WidthKey != Width) { this.WidthKey = Width; this.MeasuredWidth = 0; }
            var Wanted = Keep.ToArray();
            for (var PositionInSlice = 0; PositionInSlice < Wanted.Length;)
            {
                var FirstMissing = Wanted[PositionInSlice];
                if (Retained.ContainsKey(FirstMissing)) { PositionInSlice++; continue; }
                var Position = Generator.GeneratorPositionFromIndex(FirstMissing);
                var ChildIndex = Position.Offset == 0 ? Position.Index : Position.Index + 1;
                using var Scope = Generator.StartAt(Position, GeneratorDirection.Forward, true);
                // Generate contiguous runs in one generator session.
                var Expected = FirstMissing;
                while (PositionInSlice < Wanted.Length && Wanted[PositionInSlice] == Expected && !Retained.ContainsKey(Expected))
                {
                    var Child = (UIElement)Generator.GenerateNext(out var New);
                    if (New)
                    {
                        this.InsertInternalChild(ChildIndex, Child);
                        Generator.PrepareItemContainer(Child);
                    }
                    Retained.Add(Expected, Child);
                    Expected++;
                    ChildIndex++;
                    PositionInSlice++;
                }
            }
            foreach (var Index in Wanted)
            {
                var Child = Retained[Index];
                if (GetRowHeight(Child) != this.RowHeight) SetRowHeight(Child, this.RowHeight);
                var ChildTop = (this.Starts[Index] + 1) * this.RowHeight;
                var Height = (this.Starts[Index + 1] - this.Starts[Index] - 1) * this.RowHeight;
                var Top = Math.Clamp(Visible.Top - ChildTop, 0, Height);
                var Bottom = Math.Clamp(Visible.Bottom - ChildTop, Top, Height);
                if (Child.GetValue(SliceProperty) is not Slice Old || !ReferenceEquals(Old.Geometry, Visible.Geometry)
                    || Old.Top != Top || Old.Bottom != Bottom)
                    Child.SetValue(SliceProperty, new Slice(Visible.Geometry, Top, Bottom));
                Child.Measure(new Size(Available.Width, double.PositiveInfinity));
                this.MeasuredWidth = Math.Max(this.MeasuredWidth, Child.DesiredSize.Width);
            }
            return new Size(this.MeasuredWidth, this.Starts[^1] * this.RowHeight);
        }
        finally { --MeasureDepth; Sample?.Invoke("tree measure", Start); }
    }

    private int Boundary(double Offset, bool End)
    {
        var Row = Offset / this.RowHeight;
        var Low = 0;
        var High = this.Starts.Length - 1;
        while (Low < High)
        {
            var Middle = Low + (High - Low) / 2;
            var Boundary = this.Starts[End ? Middle : Middle + 1];
            if (End ? Boundary < Row : Boundary <= Row) Low = Middle + 1;
            else High = Middle;
        }
        return Low;
    }

    protected override Size ArrangeOverride(Size Available)
    {
        var Sample = this.LayoutSample;
        var Start = Sample is null ? 0 : Stopwatch.GetTimestamp();
        for (var Index = 0; Index < this.InternalChildren.Count; Index++)
        {
            var Item = this.ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(Index, 0));
            if (Item < 0 || Item + 1 >= this.Starts.Length) continue;
            this.InternalChildren[Index].Arrange(new Rect(0, this.Starts[Item] * this.RowHeight, Available.Width,
                (this.Starts[Item + 1] - this.Starts[Item]) * this.RowHeight));
        }
        Sample?.Invoke("tree arrange", Start);
        return Available;
    }

    protected override void BringIndexIntoView(int Index)
    {
        if (ItemsControl.GetItemsOwner(this) is not ItemsControl Owner || Index < 0 || Index >= Owner.Items.Count) return;
        this.RequestedItem = Owner.Items[Index];
        this.InvalidateMeasure();
        this.UpdateLayout();
    }

    protected override void OnItemsChanged(object Sender, ItemsChangedEventArgs Args)
    {
        this.MeasuredGeometry = null;
        this.WidthKey = null;
        if (Args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            && ItemsControl.GetItemsOwner(this) is SidebarVirtualizedTree Tree
            && VisualTreeHelper.GetParent(Tree) is SidebarTreeViewport Viewport)
            Viewport.ResetViewport(Tree);
        if (Args.ItemUICount > 0 && Args.Action is (System.Collections.Specialized.NotifyCollectionChangedAction.Remove
            or System.Collections.Specialized.NotifyCollectionChangedAction.Replace or System.Collections.Specialized.NotifyCollectionChangedAction.Move))
        {
            var Position = Args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move ? Args.OldPosition : Args.Position;
            this.RemoveInternalChildRange(Position.Index, Args.ItemUICount);
        }
        this.InvalidateMeasure();
    }
}
