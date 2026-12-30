using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CDir.Controls;

/// <summary>Continues the file list's row and column guides through the empty viewport.</summary>
public sealed class FileListGridLines : FrameworkElement
{
    public static readonly DependencyProperty GridOwnerProperty = DependencyProperty.Register(
        nameof(GridOwner), typeof(DataGrid), typeof(FileListGridLines),
        new PropertyMetadata(null, (Owner, _) => ((FileListGridLines)Owner).Attach()));
    public DataGrid? GridOwner { get => (DataGrid?)GetValue(GridOwnerProperty); set => SetValue(GridOwnerProperty, value); }

    private Rect Viewport;
    private double[] Columns = [];
    private readonly List<DataGridColumn> VisibleColumnsBuffer = [];
    private readonly List<double> PositionsBuffer = [];
    private DataGrid? CachedOwner;
    private ScrollViewer? CachedScroll;
    private ScrollContentPresenter? CachedPresenter;
    private Brush? CachedPenBrush;
    private double CachedDpiX;
    private double CachedDpiY;
    private Pen? CachedHorizontalPen;
    private Pen? CachedVerticalPen;
    private double RowOrigin;
    private double RowHeight;
    private Rect[]? GroupedRows;
    private double GroupedTail = double.NaN;

    public FileListGridLines()
    {
        this.IsHitTestVisible = false;
        this.Loaded += (_, _) => this.Attach();
        this.Unloaded += (_, _) => this.LayoutUpdated -= this.OwnerLayoutUpdated;
        this.IsVisibleChanged += (_, _) => this.Attach();
    }

    private void Attach()
    {
        this.LayoutUpdated -= this.OwnerLayoutUpdated;
        if (!ReferenceEquals(this.CachedOwner, this.GridOwner))
        {
            this.CachedOwner = this.GridOwner;
            this.CachedScroll = null;
            this.CachedPresenter = null;
        }
        if (this.IsLoaded && this.IsVisible) this.LayoutUpdated += this.OwnerLayoutUpdated;
        this.InvalidateVisual();
    }

    private static T? Descendant<T>(DependencyObject Parent) where T : DependencyObject
    {
        for (var Index = 0; Index < VisualTreeHelper.GetChildrenCount(Parent); Index++)
        {
            var Child = VisualTreeHelper.GetChild(Parent, Index);
            if (Child is T Match) return Match;
            if (Descendant<T>(Child) is { } Found) return Found;
        }
        return null;
    }

    private void OwnerLayoutUpdated(object? Sender, EventArgs E)
    {
        if (!this.IsVisible || this.GridOwner is not { IsVisible: true } Grid) return;
        if (!ReferenceEquals(this.CachedOwner, Grid) || this.CachedScroll is null || !Grid.IsAncestorOf(this.CachedScroll))
        {
            this.CachedOwner = Grid;
            this.CachedScroll = Descendant<ScrollViewer>(Grid);
            this.CachedPresenter = this.CachedScroll is null ? null : Descendant<ScrollContentPresenter>(this.CachedScroll);
        }
        else if (this.CachedPresenter is null || !this.CachedScroll.IsAncestorOf(this.CachedPresenter))
        {
            this.CachedPresenter = Descendant<ScrollContentPresenter>(this.CachedScroll);
        }
        var Scroll = this.CachedScroll;
        var Presenter = this.CachedPresenter;
        if (Scroll is null || Presenter is null || Presenter.ActualWidth <= 0 || Presenter.ActualHeight <= 0) return;
        var Viewport = new Rect(Presenter.TranslatePoint(new Point(), this), Presenter.RenderSize);
        Viewport.Intersect(new Rect(this.RenderSize));
        this.VisibleColumnsBuffer.Clear();
        foreach (var Column in Grid.Columns)
            if (Column.Visibility == Visibility.Visible) this.VisibleColumnsBuffer.Add(Column);
        this.VisibleColumnsBuffer.Sort(static (Left, Right) => Left.DisplayIndex.CompareTo(Right.DisplayIndex));
        this.PositionsBuffer.Clear();
        var X = Viewport.Left - Scroll.HorizontalOffset;
        foreach (var Column in this.VisibleColumnsBuffer)
        {
            X += Column.ActualWidth;
            if (X > Viewport.Left && X <= Viewport.Right) this.PositionsBuffer.Add(X);
        }
        // Use an actual row as the origin to follow both item and pixel scrolling.
        var FirstRow = Descendant<DataGridRow>(Grid);
        var Dpi = VisualTreeHelper.GetDpi(this);
        var RowHeight = FirstRow is { ActualHeight: > 0 } ? FirstRow.ActualHeight
            : Math.Round(Grid.RowHeight * Dpi.DpiScaleY) / Dpi.DpiScaleY;
        if (!double.IsFinite(RowHeight) || RowHeight <= 0) return;
        var RowOrigin = FirstRow is null ? Viewport.Top : FirstRow.TranslatePoint(new Point(), this).Y;
        RowOrigin = Viewport.Top + ((RowOrigin - Viewport.Top) % RowHeight + RowHeight) % RowHeight;
        Rect[]? GroupedRows = null;
        var GroupedTail = double.NaN;
        if (Grid.IsGrouping && Grid.Items.Count > 0)
        {
            // Group headers interrupt the regular row rhythm. Inspect only the
            // realized rows, so scrolling large groups stays virtualized.
            var Rows = new List<Rect>();
            void ReadRows(DependencyObject Parent)
            {
                for (var Index = 0; Index < VisualTreeHelper.GetChildrenCount(Parent); Index++)
                {
                    var Child = VisualTreeHelper.GetChild(Parent, Index);
                    if (Child is DataGridRow Row)
                    {
                        if (!Row.IsVisible || Row.ActualHeight <= 0) continue;
                        var Top = Row.TranslatePoint(new Point(), this).Y;
                        var Bottom = Top + Row.ActualHeight;
                        if (Bottom <= Viewport.Top || Top >= Viewport.Bottom) continue;
                        Rows.Add(new Rect(Viewport.Left, Top, Viewport.Width, Row.ActualHeight));
                        if (ReferenceEquals(Row.Item, Grid.Items[Grid.Items.Count - 1]) && Bottom < Viewport.Bottom) GroupedTail = Bottom;
                    }
                    else if (Child is not UIElement { IsVisible: false }) ReadRows(Child);
                }
            }
            ReadRows(Grid);
            Rows.Sort(static (Left, Right) => Left.Top.CompareTo(Right.Top));
            GroupedRows = Rows.ToArray();
        }
        var SameColumns = this.PositionsBuffer.Count == this.Columns.Length;
        for (var Index = 0; SameColumns && Index < this.Columns.Length; Index++)
            if (this.PositionsBuffer[Index] != this.Columns[Index]) SameColumns = false;
        if (Viewport == this.Viewport && SameColumns
            && RowOrigin == this.RowOrigin && RowHeight == this.RowHeight
            && GroupedTail.Equals(this.GroupedTail)
            && (GroupedRows is null ? this.GroupedRows is null : this.GroupedRows is not null && GroupedRows.SequenceEqual(this.GroupedRows))) return;
        this.Viewport = Viewport;
        this.Columns = this.PositionsBuffer.ToArray();
        this.RowOrigin = RowOrigin;
        this.RowHeight = RowHeight;
        this.GroupedRows = GroupedRows;
        this.GroupedTail = GroupedTail;
        this.InvalidateVisual();
    }

    protected override void OnRender(DrawingContext Context)
    {
        base.OnRender(Context);
        if (this.Viewport.IsEmpty || this.RowHeight <= 0) return;
        Context.PushClip(new RectangleGeometry(this.Viewport));
        if (this.GroupedRows is not { } Rows)
        {
            this.DrawFlatGrid(Context, this.Viewport, this.Columns, this.RowOrigin, this.RowHeight);
            Context.Pop();
            return;
        }
        var (Horizontal, Vertical, Dpi) = this.GridPens();
        var BandTop = double.NaN;
        var BandBottom = double.NaN;
        foreach (var Row in Rows)
        {
            if (double.IsNaN(BandTop) || Math.Abs(Row.Top - BandBottom) > .01)
            {
                if (!double.IsNaN(BandTop)) DrawColumns(Context, this.Columns, BandTop, BandBottom, Vertical, Dpi.DpiScaleX);
                BandTop = Row.Top;
                DrawRow(Context, this.Viewport, Row.Top, Horizontal, Dpi.DpiScaleY);
            }
            BandBottom = Row.Bottom;
            DrawRow(Context, this.Viewport, Row.Bottom, Horizontal, Dpi.DpiScaleY);
        }
        if (!double.IsNaN(BandTop)) DrawColumns(Context, this.Columns, BandTop, BandBottom, Vertical, Dpi.DpiScaleX);
        if (double.IsFinite(this.GroupedTail))
        {
            DrawColumns(Context, this.Columns, this.GroupedTail, this.Viewport.Bottom, Vertical, Dpi.DpiScaleX);
            for (var Y = this.GroupedTail + this.RowHeight; Y <= this.Viewport.Bottom; Y += this.RowHeight)
                DrawRow(Context, this.Viewport, Y, Horizontal, Dpi.DpiScaleY);
        }
        Context.Pop();
    }

    internal void DrawFlatGrid(DrawingContext Context, Rect Viewport, IEnumerable<double> Columns, double RowOrigin, double RowHeight)
    {
        var (Horizontal, Vertical, Dpi) = this.GridPens();
        DrawColumns(Context, Columns, Viewport.Top, Viewport.Bottom, Vertical, Dpi.DpiScaleX);
        for (var Y = RowOrigin; Y <= Viewport.Bottom; Y += RowHeight)
            DrawRow(Context, Viewport, Y, Horizontal, Dpi.DpiScaleY);
    }

    private (Pen Horizontal, Pen Vertical, DpiScale Dpi) GridPens()
    {
        var Dpi = VisualTreeHelper.GetDpi(this);
        var Brush = (Brush)this.FindResource("Line");
        if (!ReferenceEquals(this.CachedPenBrush, Brush) || this.CachedDpiX != Dpi.DpiScaleX || this.CachedDpiY != Dpi.DpiScaleY
            || this.CachedHorizontalPen is null || this.CachedVerticalPen is null)
        {
            this.CachedPenBrush = Brush;
            this.CachedDpiX = Dpi.DpiScaleX;
            this.CachedDpiY = Dpi.DpiScaleY;
            this.CachedHorizontalPen = new Pen(Brush, 1 / Dpi.DpiScaleY);
            this.CachedHorizontalPen.Freeze();
            this.CachedVerticalPen = new Pen(Brush, 1 / Dpi.DpiScaleX);
            this.CachedVerticalPen.Freeze();
        }
        return (this.CachedHorizontalPen, this.CachedVerticalPen, Dpi);
    }

    private static void DrawColumns(DrawingContext Context, IEnumerable<double> Columns, double Top, double Bottom, Pen Pen, double Dpi)
    {
        foreach (var X in Columns)
        {
            var Aligned = (Math.Round(X * Dpi) - 0.5) / Dpi;
            Context.DrawLine(Pen, new Point(Aligned, Top), new Point(Aligned, Bottom));
        }
    }

    private static void DrawRow(DrawingContext Context, Rect Viewport, double Y, Pen Pen, double Dpi)
    {
        if (Y <= Viewport.Top) return;
        var Aligned = (Math.Round(Y * Dpi) - 0.5) / Dpi;
        Context.DrawLine(Pen, new Point(Viewport.Left, Aligned), new Point(Viewport.Right, Aligned));
    }
}
