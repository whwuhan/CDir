using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CDir.Controls;

// Expose the complete, fixed scroll range up front. The base presenter still
// realizes only a viewport of real rows; the final blank area is a render offset.
public sealed class FileListRowsPresenter : DataGridRowsPresenter, IScrollInfo
{
    private readonly TranslateTransform Shift = new();
    private double Top;
    private double AvailableHeight;
    private int UpdatingBase;
    private (ScrollViewer Owner, double Offset)? BaseRequest;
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

    public FileListRowsPresenter() => this.RenderTransform = this.Shift;

    private void UpdateTailOffset()
    {
        // WPF's hierarchical virtualizer owns group headers and nested rows.
        // The flat-list tail offset cannot represent that variable-height layout.
        if (this.Grouped) { this.Top = 0; this.Shift.Y = 0; this.BaseRequest = null; return; }
        this.Shift.Y = -Math.Max(0, this.Top - base.VerticalOffset) * this.RowHeight;
        base.ScrollOwner?.InvalidateScrollInfo();
    }

    private void RequestBaseOffset()
    {
        if (this.Grouped || base.ScrollOwner is not { } Owner) return;
        // WPF computes the native end during measure. Request the logical row
        // once and use the resulting offset for the trailing space. Feeding the
        // measured extent/viewport back into SetVerticalOffset can keep WPF
        // recycling and measuring the same rows after input has stopped.
        var Offset = Math.Floor(this.Top);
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
        this.Top = Math.Clamp(Value, 0, this.Maximum);
        this.RequestBaseOffset();
        this.UpdateTailOffset();
    }

    protected override Size MeasureOverride(Size Available)
    {
        if (double.IsFinite(Available.Height)) this.AvailableHeight = Available.Height;
        this.UpdatingBase++;
        Size Result;
        try { Result = base.MeasureOverride(Available); }
        finally { this.UpdatingBase--; }
        this.UpdateTailOffset();
        return Result;
    }
    protected override Size ArrangeOverride(Size Final)
    {
        var Result = base.ArrangeOverride(Final);
        this.UpdateTailOffset();
        return Result;
    }
    protected override void OnViewportOffsetChanged(Vector Old, Vector Current)
    {
        base.OnViewportOffsetChanged(Old, Current);
        if (this.Grouped) { this.Shift.Y = 0; return; }
        if (this.UpdatingBase != 0 || Old.Y == Current.Y) return;
        this.BaseRequest = null;
        this.Top = Math.Clamp(Current.Y, 0, this.Maximum);
        this.Shift.Y = 0;
        base.ScrollOwner?.InvalidateScrollInfo();
    }
    protected override void OnItemsChanged(object Sender, ItemsChangedEventArgs E)
    {
        this.UpdatingBase++;
        try { base.OnItemsChanged(Sender, E); }
        finally { this.UpdatingBase--; }
        if (E.Action == NotifyCollectionChangedAction.Reset) this.Top = 0;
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
                if (Index >= 0) Target = this.TopFor(Index);
                break;
            }
        this.UpdatingBase++;
        Rect Result;
        try { Result = base.MakeVisible(Visual, Bounds); }
        finally { this.UpdatingBase--; }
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
    void IScrollInfo.SetVerticalOffset(double Offset) { if (this.Grouped) base.SetVerticalOffset(Offset); else this.SetTop(Offset); }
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
