using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace CDir.Controls;

// Keep the logical scrollbar independent of the native virtualizer's anchor.
// Scroll through arranged cached rows with a transform before moving the anchor.
public sealed class FileListRowsPresenter : DataGridRowsPresenter, IScrollInfo
{
    private const int PrefetchIdleMilliseconds = 64;
    internal const int WholeFolderCacheLimit = 64;
    private readonly TranslateTransform Shift = new();
    private readonly DispatcherTimer Prefetch;
    private (int First, int Last, double Anchor)? ArrangedRows;
    private double Top;
    private double AvailableHeight;
    private int UpdatingBase;
    private (ScrollViewer Owner, double Offset)? BaseRequest;
    private bool TrackingThumb;
    private (DataGrid Grid, VirtualizationCacheLength Original)? CacheOverride;
    private readonly List<(DataGridColumn Column, DataGridLength Original, DataGridLength Fixed)> FixedWidths = [];
    private DispatcherOperation? PendingThumbLayout;
    private double PendingThumbOffset;
    internal Action<string, long>? LayoutSample;
    internal Action<int, int>? RecycleSample;
    private DataGrid? Grid => ItemsControl.GetItemsOwner(this) as DataGrid;
    private bool Grouped => this.Grid?.IsGrouping == true;
    private int Count => this.Grid?.Items.Count ?? 0;
    private double RowHeight
    {
        get
        {
            var Actual = this.InternalChildren.OfType<DataGridRow>().FirstOrDefault()?.ActualHeight ?? 0;
            if (Actual > 0) return Actual;
            var Height = this.Grid?.RowHeight ?? 22;
            if (!double.IsFinite(Height) || Height <= 0) Height = 22;
            var Dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
            return Math.Max(1, Math.Round(Height * Dpi) / Dpi);
        }
    }
    private double ViewportPixels
    {
        get
        {
            for (var Parent = VisualTreeHelper.GetParent(this); Parent is not null; Parent = VisualTreeHelper.GetParent(Parent))
                if (Parent is ScrollContentPresenter { ActualHeight: > 0 } Viewport) return Viewport.ActualHeight;
            return this.AvailableHeight;
        }
    }
    private double RowsPerPage => Math.Max(1, this.ViewportPixels / this.RowHeight);
    private double Maximum => Math.Max(0, this.Count - 1);

    public FileListRowsPresenter()
    {
        this.RenderTransform = this.Shift;
        this.Prefetch = new DispatcherTimer(DispatcherPriority.ApplicationIdle, this.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(PrefetchIdleMilliseconds)
        };
        this.Prefetch.Tick += (_, _) =>
        {
            this.Prefetch.Stop();
            // Recenter the native WPF cache once input pauses. The current
            // visual position is preserved while the cache fills on either side.
            if (!this.IsVisible || this.TrackingThumb || this.Grouped) return;
            this.RestoreColumnWidths();
            this.WarmRowCache();
            this.RequestBaseOffset(Math.Floor(this.Top));
        };
        this.Unloaded += (_, _) => this.ResetPrefetch();
        this.IsVisibleChanged += (_, _) => { if (!this.IsVisible) this.ResetPrefetch(); };
    }

    internal void BeginThumbTracking()
    {
        this.Prefetch.Stop();
        this.TrackingThumb = true;
        if (this.Grid is FileListGrid Grid) Grid.BeginThumbRecycle();
    }

    internal void EndThumbTracking()
    {
        if (!this.TrackingThumb) return;
        this.FlushThumbOffset();
        this.TrackingThumb = false;
        if (this.Grid is FileListGrid Grid) Grid.EndThumbRecycle();
        this.SchedulePrefetch();
    }

    private void ResetPrefetch()
    {
        this.Prefetch.Stop();
        this.PendingThumbLayout?.Abort();
        this.PendingThumbLayout = null;
        this.RestoreColumnWidths();
        this.RestoreCache();
    }

    private void SchedulePrefetch()
    {
        if (!this.IsVisible || this.TrackingThumb || this.Grouped) return;
        this.Prefetch.Stop();
        this.Prefetch.Start();
    }

    private void SetCache(VirtualizationCacheLength Length)
    {
        if (this.Grid is not { } Grid || VirtualizingPanel.GetCacheLength(Grid) == Length) return;
        this.CacheOverride ??= (Grid, VirtualizingPanel.GetCacheLength(Grid));
        Grid.SetCurrentValue(VirtualizingPanel.CacheLengthProperty, Length);
    }

    private void RestoreCache()
    {
        if (this.CacheOverride is not { } Override) return;
        this.CacheOverride = null;
        Override.Grid.SetCurrentValue(VirtualizingPanel.CacheLengthProperty, Override.Original);
    }

    private void WarmRowCache()
    {
        if (this.Count is > 0 and <= WholeFolderCacheLimit
            && this.Grid is { } Grid && VirtualizingPanel.GetCacheLengthUnit(Grid) == VirtualizationCacheLengthUnit.Page)
        {
            // WPF creates real recycled rows in its idle cache pass. A small
            // listing fits entirely; large listings keep the normal page cache.
            var Pages = Math.Ceiling(this.Count / this.RowsPerPage);
            this.SetCache(new VirtualizationCacheLength(Pages));
        }
        else this.RestoreCache();
    }

    private void HoldColumnWidths()
    {
        if (this.FixedWidths.Count != 0 || this.Grid is not { } Grid) return;
        foreach (var Column in Grid.Columns)
        {
            if (Column.Visibility != Visibility.Visible || !Column.Width.IsStar || Column.ActualWidth <= 0) continue;
            var Fixed = new DataGridLength(Column.ActualWidth);
            this.FixedWidths.Add((Column, Column.Width, Fixed));
            // Reuse the already negotiated pixel width while rows recycle.
            // Star sizing otherwise measures cells again at each new anchor.
            Column.SetCurrentValue(DataGridColumn.WidthProperty, Fixed);
        }
    }

    private void RestoreColumnWidths()
    {
        foreach (var (Column, Original, Fixed) in this.FixedWidths)
            if (Column.Width.IsAbsolute && Column.Width.Value == Fixed.Value)
                Column.SetCurrentValue(DataGridColumn.WidthProperty, Original);
        this.FixedWidths.Clear();
    }

    private void QueueThumbOffset(double Offset)
    {
        this.PendingThumbOffset = Offset;
        // Native thumb commands may arrive in a burst. Draw the latest target
        // through the same DataGrid, without building intermediate viewports.
        this.PendingThumbLayout ??= this.Dispatcher.InvokeAsync(this.FlushThumbOffset, DispatcherPriority.Background);
    }

    private void FlushThumbOffset()
    {
        if (this.PendingThumbLayout is not { } Operation) return;
        this.PendingThumbLayout = null;
        if (Operation.Status == DispatcherOperationStatus.Pending) Operation.Abort();
        var Sample = this.LayoutSample;
        var Start = Sample is null ? 0 : Stopwatch.GetTimestamp();
        this.SetTop(this.PendingThumbOffset);
        Sample?.Invoke("file offset", Start);
    }

    private bool ViewportIsArranged()
    {
        var First = (int)Math.Floor(this.Top);
        var Last = Math.Min(this.Count - 1, (int)Math.Ceiling(this.Top + this.RowsPerPage) - 1);
        return this.ArrangedRows is { } Rows && First >= Rows.First && Last <= Rows.Last;
    }

    private void UpdateTailOffset()
    {
        // WPF's hierarchical virtualizer owns group headers and nested rows.
        // The flat-list tail offset cannot represent that variable-height layout.
        if (this.Grouped) { this.Top = 0; this.Shift.Y = 0; this.BaseRequest = null; return; }
        this.Shift.Y = (base.VerticalOffset - this.Top) * this.RowHeight;
        base.ScrollOwner?.InvalidateScrollInfo();
    }

    private void RequestBaseOffset(double Offset)
    {
        if (this.Grouped || base.ScrollOwner is not { } Owner) return;
        // WPF computes the native end during measure. Request the logical row
        // once and use the resulting offset for the trailing space. Feeding the
        // measured extent/viewport back into SetVerticalOffset can keep WPF
        // recycling and measuring the same rows after input has stopped.
        var Request = (Owner, Offset);
        if (this.BaseRequest == Request) return;
        this.BaseRequest = Request;
        this.UpdatingBase++;
        try { base.SetVerticalOffset(Offset); }
        finally { this.UpdatingBase--; }
    }

    private void SetTop(double Value)
    {
        if (double.IsNaN(Value)) throw new ArgumentOutOfRangeException(nameof(Value));
        var Previous = this.Top;
        this.Top = Math.Clamp(Value, 0, this.Maximum);
        this.SynchronizeTop();
        if (Previous != this.Top && !this.TrackingThumb && !this.Grouped && this.IsVisible)
        {
            this.Prefetch.Stop();
            this.Prefetch.Start();
        }
    }

    private void SynchronizeTop()
    {
        if (this.ViewportIsArranged() && this.ArrangedRows is { } Rows)
        {
            // Replace any outstanding jump with the anchor that still covers
            // this viewport, including when input reverses before layout.
            this.RequestBaseOffset(Rows.Anchor);
            this.UpdateTailOffset();
        }
        else
        {
            if (this.TrackingThumb && !this.Grouped)
            {
                // The existing cache handles nearby moves. A jump that misses
                // it only needs the destination rows on the critical path.
                this.SetCache(new VirtualizationCacheLength(0));
                this.HoldColumnWidths();
            }
            this.RequestBaseOffset(Math.Floor(this.Top));
        }
    }

    protected override Size MeasureOverride(Size Available)
    {
        var Sample = this.LayoutSample;
        var Start = Sample is null ? 0 : Stopwatch.GetTimestamp();
        if (double.IsFinite(Available.Height)) this.AvailableHeight = Available.Height;
        var FastGrid = this.CacheOverride is not null && this.Grid is FileListGrid { IsGrouping: false } Grid
            && VirtualizingPanel.GetCacheLength(Grid) == new VirtualizationCacheLength(0) ? Grid : null;
        var Recycling = FastGrid is not null && this.TrackingThumb && !this.ViewportIsArranged() ? FastGrid : null;
        var NativeAvailable = Available;
        if (FastGrid is not null && double.IsFinite(Available.Height))
        {
            // The native anchor is a whole row. Include the bottom sliver
            // exposed when the logical thumb offset shifts its rows upward.
            var Height = this.RowHeight;
            var Fraction = this.Top - Math.Floor(this.Top);
            var WholeViewport = Available.Height / Height;
            if (Math.Ceiling(WholeViewport + Fraction) > Math.Ceiling(WholeViewport))
                NativeAvailable.Height += Fraction * Height;
        }
        Recycling?.BeginViewportRecycle();
        this.UpdatingBase++;
        Size Result;
        try { Result = base.MeasureOverride(NativeAvailable); }
        finally
        {
            if (Recycling is not null)
            {
                var (Deferred, Reused) = Recycling.EndViewportRecycle(this);
                this.RecycleSample?.Invoke(Deferred, Reused);
            }
            this.UpdatingBase--;
        }
        Sample?.Invoke("file measure", Start);
        if (NativeAvailable.Height > Available.Height) Result.Height = Math.Min(Result.Height, Available.Height);
        return Result;
    }
    protected override Size ArrangeOverride(Size Final)
    {
        var Sample = this.LayoutSample;
        var Start = Sample is null ? 0 : Stopwatch.GetTimestamp();
        var Result = base.ArrangeOverride(Final);
        Sample?.Invoke("file arrange", Start);
        if (Sample is not null) Start = Stopwatch.GetTimestamp();
        this.ReadArrangedRows();
        this.UpdateTailOffset();
        if (!this.Prefetch.IsEnabled && !this.TrackingThumb && !this.Grouped
            && this.CacheOverride is null && this.Count is > 0 and <= WholeFolderCacheLimit
            && this.Count > this.RowsPerPage && this.ArrangedRows is { } Rows
            && (Rows.First > 0 || Rows.Last < this.Count - 1)) this.SchedulePrefetch();
        Sample?.Invoke("file arrange bookkeeping", Start);
        return Result;
    }

    private void ReadArrangedRows()
    {
        this.ArrangedRows = null;
        if (this.Grid is not { IsGrouping: false } Grid) return;
        var Anchor = (int)base.VerticalOffset;
        var Height = this.RowHeight;
        var First = -1;
        var Last = -1;
        foreach (var Child in this.InternalChildren)
        {
            if (Child is not DataGridRow Row) continue;
            // A focused row can survive outside the cache. Count only a
            // contiguous run laid out at its expected position.
            var Y = VisualTreeHelper.GetOffset(Row).Y;
            var Index = Anchor + (int)Math.Round(Y / Height);
            if ((uint)Index >= (uint)Grid.Items.Count || !ReferenceEquals(Row.Item, Grid.Items[Index])
                || Math.Abs(Y - (Index - Anchor) * Height) > 1) continue;
            if (Index != Last + 1 || First < 0) First = Index;
            Last = Index;
            if (First <= Anchor && Anchor <= Last) this.ArrangedRows = (First, Last, base.VerticalOffset);
        }
    }
    protected override void OnViewportOffsetChanged(Vector Old, Vector Current)
    {
        base.OnViewportOffsetChanged(Old, Current);
        if (this.Grouped) { this.Shift.Y = 0; return; }
        if (this.UpdatingBase != 0 || Old.Y == Current.Y) return;
        this.BaseRequest = null;
        this.ArrangedRows = null;
        this.Top = Math.Clamp(Current.Y, 0, this.Maximum);
        this.Shift.Y = 0;
        base.ScrollOwner?.InvalidateScrollInfo();
    }
    protected override void OnItemsChanged(object Sender, ItemsChangedEventArgs E)
    {
        this.ArrangedRows = null;
        this.Prefetch.Stop();
        this.UpdatingBase++;
        try { base.OnItemsChanged(Sender, E); }
        finally { this.UpdatingBase--; }
        if (E.Action == NotifyCollectionChangedAction.Reset)
        {
            this.ResetPrefetch();
            this.Top = 0;
        }
        else if (this.Count > WholeFolderCacheLimit && !this.TrackingThumb) this.RestoreCache();
        this.SetTop(this.Top);
    }
    private double TopFor(int Index)
    {
        // The underlying logical virtualizer only counts fully visible rows.
        // A fractional reveal target makes MakeVisible advance to the next row
        // while Synchronize moves it back, causing an endless layout oscillation.
        // Keep fractional thumb/tail scrolling, but reveal items on whole rows.
        var VisibleRows = Math.Max(1, Math.Floor(this.RowsPerPage));
        return Index < this.Top ? Index
            : Index + 1 > Math.Floor(this.Top) + VisibleRows ? Index + 1 - VisibleRows : this.Top;
    }
    protected override void BringIndexIntoView(int Index)
    {
        if (this.Grouped) { base.BringIndexIntoView(Index); return; }
        var Target = this.TopFor(Index);
        this.UpdatingBase++;
        try { base.BringIndexIntoView(Index); }
        finally { this.UpdatingBase--; }
        this.ArrangedRows = null;
        this.BaseRequest = null;
        this.SetTop(Target);
    }
    private Rect MakeRowVisible(Visual Visual, Rect Bounds)
    {
        if (this.Grouped) return base.MakeVisible(Visual, Bounds);
        var Target = this.Top;
        for (DependencyObject? Node = Visual; Node is not null && !ReferenceEquals(Node, this); Node = VisualTreeHelper.GetParent(Node))
            if (Node is DataGridRow Row && this.Grid is { } Grid)
            {
                var Index = Grid.ItemContainerGenerator.IndexFromContainer(Row);
                if (Index >= 0)
                {
                    Target = this.TopFor(Index);
                    if (!Bounds.IsEmpty && base.ViewportWidth > 0 && this.ViewportPixels > 0)
                    {
                        var InPresenter = Visual.TransformToAncestor(this).TransformBounds(Bounds);
                        var Width = base.ViewportWidth;
                        if ((InPresenter.Left >= 0 && InPresenter.Right <= Width)
                            || (InPresenter.Left <= 0 && InPresenter.Right >= Width))
                        {
                            // A vertical-only reveal already has a logical target.
                            // Asking the native virtualizer to reveal the row too
                            // can keep moving its anchor back and forth.
                            var InRow = ReferenceEquals(Visual, Row)
                                ? Bounds : Visual.TransformToAncestor(Row).TransformBounds(Bounds);
                            this.SetTop(Target);
                            InPresenter.Y = (Index - this.Top) * this.RowHeight + InRow.Y;
                            InPresenter.Intersect(new Rect(0, 0, Width, this.ViewportPixels));
                            return InPresenter;
                        }
                    }
                }
                break;
            }
        this.UpdatingBase++;
        var Anchor = this.BaseRequest;
        Rect Result;
        try { Result = base.MakeVisible(Visual, Bounds); }
        finally { this.UpdatingBase--; }
        // WPF may have requested a vertical offset even when we can reveal
        // the row with the transform. Restore our anchor after the base call.
        this.BaseRequest = null;
        if (Anchor is { } Previous) this.RequestBaseOffset(Previous.Offset);
        this.SetTop(Target);
        if (!Result.IsEmpty) Result.Offset(0, this.Shift.Y);
        return Result;
    }
    private double WheelRows => SystemParameters.WheelScrollLines < 0 ? this.RowsPerPage : SystemParameters.WheelScrollLines;
    public override void LineUp() { if (this.Grouped) base.LineUp(); else this.SetTop(this.Top - 1); }
    public override void LineDown() { if (this.Grouped) base.LineDown(); else this.SetTop(this.Top + 1); }
    public override void PageUp() { if (this.Grouped) base.PageUp(); else this.SetTop(this.Top - this.RowsPerPage); }
    public override void PageDown() { if (this.Grouped) base.PageDown(); else this.SetTop(this.Top + this.RowsPerPage); }
    public override void MouseWheelUp() { if (this.Grouped) base.MouseWheelUp(); else this.SetTop(this.Top - this.WheelRows); }
    public override void MouseWheelDown() { if (this.Grouped) base.MouseWheelDown(); else this.SetTop(this.Top + this.WheelRows); }

    bool IScrollInfo.CanHorizontallyScroll { get => base.CanHorizontallyScroll; set => base.CanHorizontallyScroll = value; }
    bool IScrollInfo.CanVerticallyScroll { get => base.CanVerticallyScroll; set => base.CanVerticallyScroll = value; }
    double IScrollInfo.ExtentWidth => base.ExtentWidth;
    double IScrollInfo.ExtentHeight => this.Grouped ? base.ExtentHeight : this.Count == 0 ? 0 : this.Maximum + this.RowsPerPage;
    double IScrollInfo.ViewportWidth => base.ViewportWidth;
    double IScrollInfo.ViewportHeight => this.Grouped ? base.ViewportHeight : this.RowsPerPage;
    double IScrollInfo.HorizontalOffset => base.HorizontalOffset;
    double IScrollInfo.VerticalOffset => this.Grouped ? base.VerticalOffset : this.Top;
    ScrollViewer IScrollInfo.ScrollOwner { get => base.ScrollOwner; set => base.ScrollOwner = value; }
    void IScrollInfo.SetHorizontalOffset(double Offset) => base.SetHorizontalOffset(Offset);
    void IScrollInfo.SetVerticalOffset(double Offset)
    {
        if (this.Grouped) base.SetVerticalOffset(Offset);
        else if (this.TrackingThumb) this.QueueThumbOffset(Offset);
        else this.SetTop(Offset);
    }
    Rect IScrollInfo.MakeVisible(Visual Visual, Rect Bounds) => this.MakeRowVisible(Visual, Bounds);
    void IScrollInfo.LineUp() => this.LineUp();
    void IScrollInfo.LineDown() => this.LineDown();
    void IScrollInfo.PageUp() => this.PageUp();
    void IScrollInfo.PageDown() => this.PageDown();
    void IScrollInfo.MouseWheelUp() => this.MouseWheelUp();
    void IScrollInfo.MouseWheelDown() => this.MouseWheelDown();
    void IScrollInfo.LineLeft() => base.LineLeft();
    void IScrollInfo.LineRight() => base.LineRight();
    void IScrollInfo.PageLeft() => base.PageLeft();
    void IScrollInfo.PageRight() => base.PageRight();
    void IScrollInfo.MouseWheelLeft() => base.MouseWheelLeft();
    void IScrollInfo.MouseWheelRight() => base.MouseWheelRight();
}
