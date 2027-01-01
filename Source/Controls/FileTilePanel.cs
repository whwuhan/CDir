using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CDir.Models;

namespace CDir.Controls;

// Fixed-size cells allow selection, keyboard navigation and virtualization to use
// the same geometry, including cells that have not been realized yet.
public sealed class FileTilePanel : VirtualizingPanel, IScrollInfo
{
    internal static readonly RoutedEvent ThumbnailViewportChangedEvent = EventManager.RegisterRoutedEvent(
        "ThumbnailViewportChanged", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FileTilePanel));
    public static readonly DependencyProperty GroupedProperty = DependencyProperty.Register(nameof(Grouped), typeof(bool), typeof(FileTilePanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public bool Grouped { get => (bool)GetValue(GroupedProperty); set => SetValue(GroupedProperty, value); }
    private sealed record ItemGroup(string Label, int Start, int Count)
    {
        public double Top { get; set; }
        public double Bottom { get; set; }
    }
    private readonly List<ItemGroup> ItemGroups = [];
    private bool GroupsDirty = true;
    private readonly List<(string Label, double Top)> GroupHeaders = [];
    private static readonly Pen GroupHeaderLinePen = CreateGroupHeaderLinePen();
    private (FontFamily Family, FontWeight Weight, double Size, Brush Foreground, double Dpi, System.Globalization.CultureInfo Culture)? CachedHeaderStyle;
    private Typeface? CachedHeaderTypeface;
    private readonly Dictionary<string, FormattedText> HeaderTextCache = new(StringComparer.Ordinal);
    private static Pen CreateGroupHeaderLinePen() { var Pen = new Pen(SystemColors.ControlLightBrush, 1); Pen.Freeze(); return Pen; }
    public static readonly DependencyProperty CellWidthProperty = DependencyProperty.Register(nameof(CellWidth), typeof(double), typeof(FileTilePanel), new FrameworkPropertyMetadata(112d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double CellWidth { get => (double)GetValue(CellWidthProperty); set => SetValue(CellWidthProperty, value); }
    public static readonly DependencyProperty CellHeightProperty = DependencyProperty.Register(nameof(CellHeight), typeof(double), typeof(FileTilePanel), new FrameworkPropertyMetadata(112d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double CellHeight { get => (double)GetValue(CellHeightProperty); set => SetValue(CellHeightProperty, value); }
    public static readonly DependencyProperty FillDownProperty = DependencyProperty.Register(nameof(FillDown), typeof(bool), typeof(FileTilePanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public bool FillDown { get => (bool)GetValue(FillDownProperty); set => SetValue(FillDownProperty, value); }
    public static readonly DependencyProperty FullWidthProperty = DependencyProperty.Register(nameof(FullWidth), typeof(bool), typeof(FileTilePanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public bool FullWidth { get => (bool)GetValue(FullWidthProperty); set => SetValue(FullWidthProperty, value); }
    private int Across = 1;
    private int Down = 1;
    private int Count;
    private (int First, int Last) RealizedRange;
    private (int First, int End) ReportedViewport;
    private int ReportedDirection = 1;
    internal int ScrollDirection { get; private set; } = 1;
    private int ResizeAnchor = -1;
    private (object Item, Vector Offset)? ViewportAnchor;
    public void RevealAfterResize(int Index) { this.ResizeAnchor = Index; InvalidateMeasure(); }
    internal void KeepViewportItem(object Item, Vector Offset)
    {
        this.ViewportAnchor = (Item, Offset);
        InvalidateMeasure();
    }
    public Rect ItemBounds(int Index)
    {
        if (this.Grouped && Index >= 0 && Index < Count)
        {
            var Low = 0;
            var High = this.ItemGroups.Count - 1;
            while (Low <= High)
            {
                var Middle = Low + (High - Low) / 2;
                var Group = this.ItemGroups[Middle];
                if (Index < Group.Start) High = Middle - 1;
                else if (Index >= Group.Start + Group.Count) Low = Middle + 1;
                else return new Rect((Index - Group.Start) % Across * ActualCellWidth,
                    Group.Top + (Index - Group.Start) / Across * CellHeight, ActualCellWidth, CellHeight);
            }
        }
        return new Rect((FillDown ? Index / Down : Index % Across) * this.ActualCellWidth,
            (FillDown ? Index % Down : Index / Across) * CellHeight, this.ActualCellWidth, CellHeight);
    }
    private double ActualCellWidth => FullWidth ? Math.Max(1, ViewportWidth) : CellWidth;
    internal int FirstVisibleIndex => this.TileRange(0).First;
    private bool ScrollsHorizontally => this.FillDown && !this.Grouped;

    // Item bounds increase monotonically along the scrolling axis, including
    // across group headers. This keeps viewport lookups independent of folder size.
    internal (int First, int End) ViewportItems(int ScreensBefore = 0, int ScreensAfter = 0)
    {
        var Horizontal = this.ScrollsHorizontally;
        var Offset = Horizontal ? this.HorizontalOffset : this.VerticalOffset;
        var Extent = Horizontal ? this.ViewportWidth : this.ViewportHeight;
        return Extent <= 0 ? (0, 0) : (Boundary(Offset - Extent * ScreensBefore, false), Boundary(Offset + Extent * (ScreensAfter + 1), true));

        int Boundary(double Position, bool End)
        {
            var Low = 0;
            var High = this.Count;
            while (Low < High)
            {
                var Middle = Low + (High - Low) / 2;
                var Bounds = this.ItemBounds(Middle);
                var Edge = Horizontal ? End ? Bounds.Left : Bounds.Right : End ? Bounds.Top : Bounds.Bottom;
                if (End ? Edge < Position : Edge <= Position) Low = Middle + 1;
                else High = Middle;
            }
            return Low;
        }
    }

    private void ReportThumbnailViewport((int First, int End) Range)
    {
        if (this.ReportedViewport == Range && this.ReportedDirection == this.ScrollDirection) return;
        this.ReportedViewport = Range;
        this.ReportedDirection = this.ScrollDirection;
        this.RaiseEvent(new RoutedEventArgs(ThumbnailViewportChangedEvent));
    }

    protected override Size MeasureOverride(Size Available)
    {
        var Owner = ItemsControl.GetItemsOwner(this);
        if (Owner is null) return new();
        ViewportWidth = double.IsFinite(Available.Width) ? Available.Width : 800;
        ViewportHeight = double.IsFinite(Available.Height) ? Available.Height : 600;
        if (Count != Owner.Items.Count) this.GroupsDirty = true;
        Count = Owner.Items.Count;
        Across = FullWidth ? 1 : Math.Max(1, (int)(ViewportWidth / CellWidth));
        Down = Math.Max(1, (int)(ViewportHeight / CellHeight));
        ExtentWidth = FillDown ? Math.Ceiling((double)Count / Down) * CellWidth : ViewportWidth;
        ExtentHeight = FillDown ? ViewportHeight : Math.Ceiling((double)Count / Across) * CellHeight;
        this.GroupHeaders.Clear();
        if (this.Grouped)
        {
            // Membership changes with the collection, not with zoom or scrolling.
            // Keep one range per group instead of allocating a rectangle per file.
            if (this.GroupsDirty)
            {
                this.ItemGroups.Clear();
                for (var Start = 0; Start < Count;)
                {
                    var Label = (Owner.Items[Start] as FileEntry)?.ViewGroup ?? "";
                    var End = Start + 1;
                    while (End < Count && (Owner.Items[End] as FileEntry)?.ViewGroup == Label) End++;
                    this.ItemGroups.Add(new ItemGroup(Label, Start, End - Start));
                    Start = End;
                }
                this.GroupsDirty = false;
            }
            var Top = 0d;
            var HeaderHeight = Math.Max(28, (Owner as Control)?.FontSize + 12 ?? 28);
            foreach (var Group in this.ItemGroups)
            {
                this.GroupHeaders.Add(($"{Group.Label} ({Group.Count})", Top)); Top += HeaderHeight;
                Group.Top = Top;
                Top += Math.Ceiling((double)Group.Count / Across) * CellHeight;
                Group.Bottom = Top;
            }
            ExtentWidth = ViewportWidth;
            ExtentHeight = Top;
            InvalidateVisual();
        }
        if (this.ViewportAnchor is { } Anchor && Owner.Items.IndexOf(Anchor.Item) is var AnchorIndex && AnchorIndex >= 0)
        {
            var Bounds = this.ItemBounds(AnchorIndex);
            this.HorizontalOffset = this.ScrollsHorizontally ? Bounds.Left - Anchor.Offset.X : 0;
            this.VerticalOffset = this.ScrollsHorizontally ? 0 : Bounds.Top - Anchor.Offset.Y;
        }
        this.ViewportAnchor = null;
        // Resolve the zoom anchor using the new geometry before realizing items.
        // Otherwise a deep folder first realizes the old offset, discards those
        // controls, then realizes the anchor in a second synchronous layout.
        if (this.ResizeAnchor >= 0 && this.ResizeAnchor < Count)
        {
            var Bounds = this.ItemBounds(this.ResizeAnchor);
            HorizontalOffset = Math.Max(Bounds.Right - ViewportWidth, Math.Min(HorizontalOffset, Bounds.Left));
            VerticalOffset = Math.Max(Bounds.Bottom - ViewportHeight, Math.Min(VerticalOffset, Bounds.Top));
        }
        this.ResizeAnchor = -1;
        HorizontalOffset = Math.Clamp(HorizontalOffset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        VerticalOffset = Math.Clamp(VerticalOffset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        ScrollOwner?.InvalidateScrollInfo();
        var (First, Last) = this.TileRange(1);
        if (this.Grouped)
        {
            First = Count;
            Last = -1;
            foreach (var Group in this.ItemGroups)
            {
                if (Group.Bottom < VerticalOffset) continue;
                if (Group.Top > VerticalOffset + ViewportHeight + CellHeight) break;
                var FirstRow = Math.Max(0, (int)Math.Ceiling((VerticalOffset - Group.Top) / CellHeight) - 1);
                var LastRow = (int)Math.Floor((VerticalOffset + ViewportHeight + CellHeight - Group.Top) / CellHeight);
                First = Math.Min(First, Group.Start + FirstRow * Across);
                Last = Math.Min(Group.Start + Group.Count - 1, Group.Start + (LastRow + 1) * Across - 1);
            }
        }
        this.RealizedRange = (First, Last);
        // Accessing InternalChildren connects the panel to its items generator.
        _ = this.InternalChildren;
        var Generator = this.ItemContainerGenerator;
        for (var ChildIndex = InternalChildren.Count - 1; ChildIndex >= 0; ChildIndex--)
        {
            var ItemIndex = Generator.IndexFromGeneratorPosition(new GeneratorPosition(ChildIndex, 0));
            if (ItemIndex >= First && ItemIndex <= Last) continue;
            Generator.Remove(new GeneratorPosition(ChildIndex, 0), 1);
            RemoveInternalChildRange(ChildIndex, 1);
        }
        if (Count > 0 && First <= Last)
        {
            var Position = Generator.GeneratorPositionFromIndex(First);
            var ChildIndex = Position.Offset == 0 ? Position.Index : Position.Index + 1;
            using (Generator.StartAt(Position, GeneratorDirection.Forward, true))
                for (var Index = First; Index <= Last; Index++, ChildIndex++)
                {
                    var Child = (UIElement)Generator.GenerateNext(out var New);
                    if (New)
                    {
                        ShellIcon.SetIsInFileViewport(Child, false);
                        InsertInternalChild(ChildIndex, Child);
                        Generator.PrepareItemContainer(Child);
                    }
                    Child.Measure(new Size(ActualCellWidth, CellHeight));
                }
        }
        return new Size(ViewportWidth, ViewportHeight);
    }

    protected override Size ArrangeOverride(Size FinalSize)
    {
        var Range = this.ViewportItems();
        for (var Index = 0; Index < InternalChildren.Count; Index++)
        {
            var Item = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(Index, 0));
            var Bounds = ItemBounds(Item);
            Bounds.Offset(-HorizontalOffset, -VerticalOffset);
            var Child = InternalChildren[Index];
            ShellIcon.SetIsInFileViewport(Child, Item >= Range.First && Item < Range.End);
            Child.Arrange(Bounds);
        }
        this.ReportThumbnailViewport(Range);
        return FinalSize;
    }
    protected override void OnRender(DrawingContext Context)
    {
        base.OnRender(Context);
        if (this.GroupHeaders.Count == 0 || ItemsControl.GetItemsOwner(this) is not Control Owner) return;
        var Weight = (FontWeight)Owner.FindResource("UIHeadingFontWeight");
        var Dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var Culture = CDir.Localization.LanguageService.Culture;
        var Signature = (Owner.FontFamily, Weight, Owner.FontSize, Owner.Foreground, Dpi, Culture);
        if (this.CachedHeaderStyle is not { } Cached || !Cached.Equals(Signature) || this.CachedHeaderTypeface is null)
        {
            this.CachedHeaderStyle = Signature;
            this.CachedHeaderTypeface = new Typeface(Owner.FontFamily, FontStyles.Normal, Weight, FontStretches.Normal);
            this.HeaderTextCache.Clear();
        }
        foreach (var (Label, Top) in this.GroupHeaders)
        {
            var Y = Top - VerticalOffset + 6;
            if (Y < -40 || Y > ViewportHeight) continue;
            if (!this.HeaderTextCache.TryGetValue(Label, out var Text))
            {
                if (this.HeaderTextCache.Count >= 256) this.HeaderTextCache.Clear();
                Text = new FormattedText(Label, Culture, FlowDirection.LeftToRight,
                    this.CachedHeaderTypeface, Owner.FontSize, Owner.Foreground, Dpi);
                this.HeaderTextCache[Label] = Text;
            }
            Context.DrawText(Text, new Point(8, Y));
            Context.DrawLine(GroupHeaderLinePen, new Point(Math.Min(ViewportWidth, Text.Width + 20), Y + Text.Height / 2), new Point(ViewportWidth, Y + Text.Height / 2));
        }
    }
    protected override void OnItemsChanged(object Sender, ItemsChangedEventArgs Args)
    {
        this.GroupsDirty = true;
        this.ResizeAnchor = -1;
        if (Args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) this.ViewportAnchor = null;
        // Collection-view refreshes can invalidate all previously generated positions.
        if (Args.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove
            or System.Collections.Specialized.NotifyCollectionChangedAction.Replace
            or System.Collections.Specialized.NotifyCollectionChangedAction.Move)
        {
            // Move reports the destination in Position, which can be -1 when
            // offscreen. Remove the old realized container, and leave moves of
            // entirely virtualized items alone (ItemUICount == 0).
            var Position = Args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move ? Args.OldPosition : Args.Position;
            if (Args.ItemUICount > 0) RemoveInternalChildRange(Position.Index, Args.ItemUICount);
        }
        InvalidateMeasure();
    }
    public void Reveal(int Index)
    {
        var Bounds = ItemBounds(Index);
        if (Bounds.Left < HorizontalOffset) SetHorizontalOffset(Bounds.Left);
        else if (Bounds.Right > HorizontalOffset + ViewportWidth) SetHorizontalOffset(Bounds.Right - ViewportWidth);
        if (Bounds.Top < VerticalOffset) SetVerticalOffset(Bounds.Top);
        else if (Bounds.Bottom > VerticalOffset + ViewportHeight) SetVerticalOffset(Bounds.Bottom - ViewportHeight);
    }
    protected override void BringIndexIntoView(int Index) => Reveal(Index);
    public Rect MakeVisible(Visual Visual, Rect Rectangle)
    {
        var Owner = ItemsControl.GetItemsOwner(this);
        if (Owner is not null && ItemsControl.ContainerFromElement(Owner, Visual) is { } Container)
            Reveal(Owner.ItemContainerGenerator.IndexFromContainer(Container));
        return Rectangle;
    }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset { get; private set; }
    public double VerticalOffset { get; private set; }
    public ScrollViewer? ScrollOwner { get; set; }
    private (int First, int Last) TileRange(int Overscan)
    {
        var Offset = FillDown ? HorizontalOffset : VerticalOffset;
        var Viewport = FillDown ? ViewportWidth : ViewportHeight;
        var Step = FillDown ? CellWidth : CellHeight;
        var Stride = FillDown ? Down : Across;
        var First = Math.Max(0, (int)(Offset / Step) - Overscan) * Stride;
        var Last = Math.Min(Count - 1, ((int)Math.Ceiling((Offset + Viewport) / Step) + Overscan) * Stride - 1);
        return (First, Last);
    }
    private void OffsetChanged()
    {
        var Visible = this.TileRange(0);
        // Keep scrolling within the realized buffer on the arrange path.
        // Grouped views still need to reposition their drawn group headers.
        if (!this.Grouped && Visible.First >= this.RealizedRange.First && Visible.Last <= this.RealizedRange.Last)
            InvalidateArrange();
        else InvalidateMeasure();
        this.ReportThumbnailViewport(this.ViewportItems());
        ScrollOwner?.InvalidateScrollInfo();
    }
    public void SetHorizontalOffset(double Offset)
    {
        var Next = Math.Clamp(Offset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        if (HorizontalOffset == Next) return;
        if (this.ScrollsHorizontally) this.ScrollDirection = Next > this.HorizontalOffset ? 1 : -1;
        HorizontalOffset = Next;
        this.OffsetChanged();
    }
    public void SetVerticalOffset(double Offset)
    {
        var Next = Math.Clamp(Offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (VerticalOffset == Next) return;
        if (!this.ScrollsHorizontally) this.ScrollDirection = Next > this.VerticalOffset ? 1 : -1;
        VerticalOffset = Next;
        this.OffsetChanged();
    }
    public void LineUp() => SetVerticalOffset(VerticalOffset - CellHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + CellHeight);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - CellWidth);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + CellWidth);
    public void MouseWheelUp() { if (FillDown) LineLeft(); else SetVerticalOffset(VerticalOffset - 3 * CellHeight); }
    public void MouseWheelDown() { if (FillDown) LineRight(); else SetVerticalOffset(VerticalOffset + 3 * CellHeight); }
    public void MouseWheelLeft() => LineLeft();
    public void MouseWheelRight() => LineRight();
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
}
