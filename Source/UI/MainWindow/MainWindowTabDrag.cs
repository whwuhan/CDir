using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    internal const string TabDragFormat = "CDir.TabHeader";
    internal sealed record TabDragPayload(MainWindow Owner, ExplorerTab Page, Guid Ticket = default);
    private sealed record TabDropHeader(DetachedTabWindow.PreviewHeader Page)
    {
        public bool IsDropPreview => true;
    }
    private readonly record struct TabPreviewPlacement(WorkspacePaneView Pane, bool PinnedRow, double X, double ScrollOffset,
        Size RowSize, Size HeadersSize, int Count, DetachedTabWindow.PreviewHeader Header, ExplorerTab? DraggedPage);
    private readonly record struct LiveTabPlacement(FrameworkElement Container, double Left, double Width, double Slot,
        double ScrollOffset, Size HeadersSize, int Count);
    private const double TabStripMargin = 16;
    private (ExplorerTab Page, Point Origin, Point GrabPoint)? TabDragCandidate;
    private long LastTabDragScrollAt;
    private readonly List<FrameworkElement> ShiftedTabPreviewElements = [];
    private FrameworkElement? HiddenTabPreviewSource;
    private TabPreviewPlacement? VisibleTabPreview;
    private LiveTabPlacement? VisibleLiveTabPreview;
    private double VisibleTabPreviewWidth;
    private FrameworkElement? TabPointerVisual;
    private FrameworkElement? RaisedTabPointerContainer;
    private TranslateTransform? TabPointerTranslation;
    internal TabDragPayload? ActiveTabDrag;
    internal Func<DetachedTabWindow.MoveInput>? ReadTabDragInputForTests;

    private TabHeader? DragHeaderFromSource(DependencyObject? Source)
    {
        TabHeader? Found = null;
        var Element = Source;
        for (; Element is not null && !ReferenceEquals(Element, this.TabBar);
            Element = Element is Visual ? VisualTreeHelper.GetParent(Element) : LogicalTreeHelper.GetParent(Element))
        {
            if (Element is ScrollBar || Element is Button { Name: "PinTabButton" or "CloseTabButton" or "NewTabButton" }) return null;
            if (Element is FrameworkElement { DataContext: TabHeader Header }) Found = Header;
        }
        return ReferenceEquals(Element, this.TabBar) ? Found : null;
    }

    internal bool PrepareTabDrag(DependencyObject Source, int ClickCount, Point Position)
    {
        this.TabDragCandidate = null;
        if (this.TabWindowDragActive) return false;
        if (this.PaneFromSource(Source) is { } Pane) this.ActivatePane(Pane);
        if (ClickCount != 1 || this.DragHeaderFromSource(Source) is not { } Header || !this.Tabs.Contains(Header.Page)) return false;
        var GrabPoint = new Point(40, 12);
        for (var Element = Source; Element is Visual; Element = VisualTreeHelper.GetParent(Element))
        {
            if (Element is not FrameworkElement { Name: "TabSurface" } Tab) continue;
            var Local = this.TabBar.TranslatePoint(Position, Tab);
            GrabPoint = new Point(Math.Clamp(Local.X, 0, Tab.ActualWidth), Math.Clamp(Local.Y, 0, Tab.ActualHeight));
            break;
        }
        this.TabDragCandidate = (Header.Page, Position, GrabPoint);
        return true;
    }

    internal bool IsTabDetachPosition(ExplorerTab Page, Point WindowPoint)
    {
        var SourcePane = this.PaneFor(Page);
        bool NearStrip(WorkspacePaneView Pane)
        {
            var Bar = Pane.TabBar;
            var Local = this.TranslatePoint(WindowPoint, Bar);
            return new Rect(-TabStripMargin, -TabStripMargin,
                Bar.ActualWidth + 2 * TabStripMargin, Bar.ActualHeight + 2 * TabStripMargin).Contains(Local);
        }

        if (NearStrip(SourcePane)) return false;
        var Target = this.SplitTargetAt(WindowPoint);
        if (Target is null) return true;
        if (!ReferenceEquals(SourcePane, Target) && NearStrip(Target)) return false;
        // Keep explicit pane split targets available while letting tabs detach
        // over the rest of the window as soon as they leave the strip.
        return ReferenceEquals(SourcePane, Target) && this.PaneTabs(SourcePane).Length < 2
            || this.SplitDockAt(Target, this.TranslatePoint(WindowPoint, Target)) is null;
    }

    internal bool TryStartTabDrag(Point Position, bool LeftPressed)
    {
        if (!LeftPressed) { this.TabDragCandidate = null; return false; }
        if (this.TabWindowDragActive || this.ActiveTabDrag is not null || this.TabDragCandidate is not { } Candidate) return false;
        if (Math.Abs(Position.X - Candidate.Origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(Position.Y - Candidate.Origin.Y) < SystemParameters.MinimumVerticalDragDistance) return false;
        this.TabDragCandidate = null;
        if (!this.Tabs.Contains(Candidate.Page)) return false;
        if (Mouse.Captured is UIElement Captured && this.DragHeaderFromSource(Captured)?.Page == Candidate.Page)
            Captured.ReleaseMouseCapture();
        this.StartTabPointerDrag(Candidate.Page, Candidate.GrabPoint);
        return true;
    }

    private sealed record TabDragResult(TabWindowBounds? Bounds, Point Screen, bool ButtonDown, DetachedTabWindow.Drop? Attachment)
    {
        internal bool RequiresWindowMove => this.Bounds is not null || this.Attachment is not null;
    }

    private TabWindowBounds TabBoundsAt(Point Pointer, Point GrabPoint)
    {
        var Dpi = VisualTreeHelper.GetDpi(this);
        var ChromeHeight = this.WorkspaceSurface.TranslatePoint(new Point(), this.WindowContent).Y;
        var Size = this.WindowState == WindowState.Maximized && !this.RestoreBounds.IsEmpty
            ? this.RestoreBounds.Size : this.RenderSize;
        return DetachedTabWindow.AtPointer(Pointer, GrabPoint, ChromeHeight, Size, Dpi);
    }

    private async void StartTabPointerDrag(ExplorerTab Page, Point GrabPoint)
    {
        var Payload = new TabDragPayload(this, Page);
        var Data = new DataObject();
        Data.SetData(TabDragFormat, Payload);
        var SourceWindow = new WindowInteropHelper(this).Handle;
        var ActiveBeforeDrag = this.ActivePane;
        ReleasedTabMove? Release;
        this.ActiveTabDrag = Payload;
        try
        {
            Release = AppMain.SmokeTest && this.ReadTabDragInputForTests is { } ReadTestInput
                ? await Track(ReadTestInput, () => Task.Delay(16))
                : await DetachedTabWindow.WithPointerCaptureAsync(this, SourceWindow, Track);
        }
        finally
        {
            this.ActiveTabDrag = null;
            this.ClearIncomingTabFeedback();
        }
        if (Release is not null) await this.CompleteTabMoveAsync(Page, Release);

        async Task<ReleasedTabMove?> Track(Func<DetachedTabWindow.MoveInput> ReadInput, Func<Task> WaitForInput)
        {
            var Result = await this.TrackTabPointerAsync(Page, GrabPoint, Data, SourceWindow, ActiveBeforeDrag, ReadInput, WaitForInput);
            if (Result is null || !Result.RequiresWindowMove) return null;
            this.ActiveTabDrag = null;
            this.ClearIncomingTabFeedback();
            return await this.TrackTabMoveAsync(Page, ActiveBeforeDrag, Result, GrabPoint, ReadInput, WaitForInput,
                AppMain.SmokeTest ? IntPtr.Zero : SourceWindow);
        }
    }

    private async Task<TabDragResult?> TrackTabPointerAsync(ExplorerTab Page, Point GrabPoint, IDataObject Data,
        IntPtr SourceWindow, WorkspacePaneView ActiveBeforeDrag, Func<DetachedTabWindow.MoveInput> ReadInput,
        Func<Task>? WaitForInput = null)
    {
        WaitForInput ??= () => Task.Delay(16);
        System.Drawing.Point? LastPosition = null;
        while (!this.WorkspaceClosed && this.Tabs.Contains(Page))
        {
            var Input = ReadInput();
            if (Input.Canceled)
            {
                this.ActivatePane(ActiveBeforeDrag);
                return null;
            }
            if (Input.Position is null && Input.ButtonDown)
            {
                await WaitForInput();
                continue;
            }
            if ((Input.Position ?? LastPosition) is not { } Cursor) return null;
            LastPosition = Cursor;
            var Screen = new Point(Cursor.X, Cursor.Y);
            var Position = this.PointFromScreen(Screen);
            var Inside = new Rect(this.RenderSize).Contains(Position);
            var Strip = this.TabStripAt(Position);
            if (Strip is null && this.CanMoveTab(Page))
            {
                var Detached = !Inside || this.IsTabDetachPosition(Page, Position);
                if (Detached && Input.ButtonDown && Inside)
                    return new(this.TabBoundsAt(Screen, GrabPoint), Screen, true, null);
                var Hit = DetachedTabWindow.FindDrop(Cursor);
                var Peer = Hit is { } Other && Other.Window != SourceWindow && DetachedTabWindow.IsTabWindow(Other) ? Hit : null;
                if (Peer is not null || Detached)
                {
                    if (Peer is { } Destination && FindLocalTabWindow(Destination) is { } Window)
                    {
                        var Local = Window.PointFromScreen(Screen);
                        if (Input.ButtonDown && Window.CanPreviewIncomingTab && Window.TabStripAt(Local) is not null)
                            return new(null, Screen, true, Destination);
                        if (!Input.ButtonDown && Window.IncomingTabTargetAt(Local) is not null)
                            return new(null, Screen, false, Destination);
                    }
                    return new(this.TabBoundsAt(Screen, GrabPoint), Screen, Input.ButtonDown, Peer);
                }
            }
            if (Strip is not null)
            {
                this.ActivatePane(Strip);
                var Row = this.TabRowAt(Strip, Position);
                var Pinned = ReferenceEquals(Row, Strip.PinnedTabRow);
                var RowPoint = this.TranslatePoint(Position, Row);
                if (!Input.ButtonDown)
                {
                    this.CompleteTabDrop(Data, Pinned, RowPoint);
                    // The tab may already be in its final slot after a window handoff.
                    return new(null, Screen, false, null);
                }
                this.UpdateTabDragFeedback(Data, Pinned, RowPoint, EnsureLayout: false, GrabX: GrabPoint.X);
            }
            else if (this.SplitTargetAt(Position) is { } Pane)
            {
                var PanePoint = this.TranslatePoint(Position, Pane);
                if (!Input.ButtonDown)
                    return this.CompleteSplitDrop(Data, Pane, PanePoint) ? new(null, Screen, false, null) : null;
                this.UpdateSplitFeedback(Data, Pane, PanePoint);
            }
            else this.ClearIncomingTabFeedback();
            if (!Input.ButtonDown) return null;
            await WaitForInput();
        }
        return null;
    }

    private void TabHeaderDragMouseDown(object Sender, MouseButtonEventArgs E)
    {
        if (E.OriginalSource is DependencyObject Source) this.PrepareTabDrag(Source, E.ClickCount, E.GetPosition(this.TabBar));
    }

    private void TabHeaderDragMouseMove(object Sender, MouseEventArgs E)
    {
        if (this.TryStartTabDrag(E.GetPosition(this.TabBar), E.LeftButton == MouseButtonState.Pressed)) E.Handled = true;
    }

    private void TabHeaderDragMouseUp(object Sender, MouseButtonEventArgs E) => this.TabDragCandidate = null;

    private bool TryTabDropPlan(IDataObject Data, bool PinnedRow, Point Position,
        out ExplorerTab Page, out bool Pinned, out int Destination, out double MarkerX, bool EnsureLayout = true)
    {
        Page = null!; Pinned = false; Destination = 0; MarkerX = 0;
        if (!Data.GetDataPresent(TabDragFormat, false)
            || Data.GetData(TabDragFormat, false) is not TabDragPayload Payload
            || !ReferenceEquals(Payload, this.ActiveTabDrag) || !ReferenceEquals(Payload.Owner, this)
            || !this.Tabs.Contains(Payload.Page)) return false;
        if (PinnedRow && (!this.SeparatePinnedTabs || this.PinnedHeaders.Count == 0)) return false;
        Page = Payload.Page;
        // A single row keeps both groups intact. Separate rows also allow pin/unpin.
        Pinned = this.SeparatePinnedTabs ? PinnedRow : Page.IsTabPinned;
        var Row = PinnedRow ? this.PinnedTabRow : this.NormalTabRow;
        var Items = PinnedRow ? this.PinnedTabHeaders : this.TabHeaders;
        if (EnsureLayout) Items.UpdateLayout();
        var Pages = this.TabPages;
        var HasNeighbor = false;
        var Slot = 0;
        foreach (var Header in this.Headers)
        {
            if (ReferenceEquals(Header.Page, Page) || Header.Page.IsTabPinned != Pinned || !ReferenceEquals(Header.Page.Parent, Pages))
                continue;
            if (Items.ItemContainerGenerator.ContainerFromItem(Header) is not FrameworkElement Container) return false;
            HasNeighbor = true;
            var Left = Container.TranslatePoint(new Point(), Row).X;
            MarkerX = Left;
            if (Position.X < Left + Container.ActualWidth / 2) break;
            MarkerX += Container.ActualWidth;
            Slot++;
        }
        var DraggedPage = Page;
        Destination = (Pinned ? 0 : this.PaneTabs(this.ActivePane).Count(Tab => Tab.IsTabPinned && !ReferenceEquals(Tab, DraggedPage))) + Slot;
        if (!HasNeighbor)
        {
            MarkerX = this.GetTabContainer(Items, Page) is { } Self
                ? Self.TranslatePoint(new Point(), Row).X : Pinned ? 0 : NewTabInsertionX(this.ActivePane, Row);
        }
        return true;
    }

    internal DragDropEffects UpdateTabDragFeedback(IDataObject Data, bool PinnedRow, Point Position,
        bool EnsureLayout = true, double? GrabX = null)
    {
        this.ClearSplitFeedback();
        if (!this.TryTabDropPlan(Data, PinnedRow, Position, out var Page, out var Pinned, out var Destination, out var MarkerX, EnsureLayout))
        {
            this.ClearTabDropFeedback();
            return DragDropEffects.None;
        }
        var Row = PinnedRow ? this.PinnedTabRow : this.NormalTabRow;
        var Scroll = PinnedRow ? this.PinnedTabScroll : this.TabScroll;
        if (this.ScrollTabDropRow(Row, Scroll, Position.X, EnsureLayout) && EnsureLayout
            && !this.TryTabDropPlan(Data, PinnedRow, Position, out _, out _, out Destination, out MarkerX, EnsureLayout: false))
        {
            this.ClearTabDropFeedback();
            return DragDropEffects.None;
        }
        var SamePane = ReferenceEquals(this.PaneFor(Page), this.ActivePane);
        if (SamePane && Page.IsTabPinned == Pinned)
        {
            var Items = PinnedRow ? this.PinnedTabHeaders : this.TabHeaders;
            if (GrabX is { } Grab && this.GetTabContainer(Items, Page) is { } Container
                && VisualTreeHelper.GetChildrenCount(Container) > 0 && VisualTreeHelper.GetChild(Container, 0) is FrameworkElement Surface)
            {
                this.MoveLiveTab(Row, Scroll, Items, Container, Surface, MarkerX, Position.X - Grab);
                return DragDropEffects.Move;
            }
            if (this.PaneTabs(this.ActivePane).ElementAtOrDefault(Destination) == Page)
            {
                if (this.VisibleTabPreview is not null || this.VisibleLiveTabPreview is not null) this.ClearTabDropFeedback();
                return DragDropEffects.Move;
            }
        }
        var Header = DetachedTabWindow.PreviewHeader.FromTab(Page) with
        {
            IsTabPinned = Pinned,
            IsTabSelected = Page.IsTabSelected || !SamePane
        };
        this.ShowTabDropMarker(this.ActivePane, PinnedRow, MarkerX, Header, Page);
        if (GrabX is { } Offset)
        {
            var Marker = PinnedRow ? this.PinnedTabDropMarker : this.NormalTabDropMarker;
            var PointerLeft = Position.X - Offset;
            this.MoveTabVisual(Marker, Canvas.GetLeft(Marker) + Row.BorderThickness.Left, PointerLeft);
            if (!PinnedRow && this.TabHeaders.Items.Count == 0)
                this.PositionNewTabButtonBesideDrag(this.ActivePane, PointerLeft, this.VisibleTabPreviewWidth);
        }
        return DragDropEffects.Move;
    }

    private FrameworkElement? GetTabContainer(ItemsControl Items, ExplorerTab Page) =>
        Items.ItemContainerGenerator.ContainerFromItem(this.Headers.Single(Header => ReferenceEquals(Header.Page, Page))) as FrameworkElement;

    // The live header tracks every pointer update. Adjacent headers only shift
    // when the insertion slot changes, using their existing layout slots.
    private void MoveLiveTab(Border Row, ScrollViewer Scroll, ItemsControl Items, FrameworkElement Container,
        FrameworkElement Surface, double MarkerX, double PointerLeft)
    {
        var Left = Container.TranslatePoint(new Point(), Row).X;
        var Width = Container.ActualWidth;
        var Slot = MarkerX > Left ? MarkerX - Width : MarkerX;
        var Placement = new LiveTabPlacement(Container, Left, Width, Slot, Scroll.HorizontalOffset, Items.RenderSize, Items.Items.Count);
        if (this.VisibleLiveTabPreview != Placement)
        {
            this.ClearTabDropFeedback();
            this.VisibleLiveTabPreview = Placement;
            if (Math.Abs(Slot - Left) >= 0.5)
            {
                foreach (var Item in Items.Items)
                {
                    if (Items.ItemContainerGenerator.ContainerFromItem(Item) is not FrameworkElement Neighbor
                        || ReferenceEquals(Neighbor, Container) || VisualTreeHelper.GetChildrenCount(Neighbor) == 0
                        || VisualTreeHelper.GetChild(Neighbor, 0) is not FrameworkElement NeighborSurface) continue;
                    var X = Neighbor.TranslatePoint(new Point(), Row).X;
                    var Removed = X > Left ? -Width : 0;
                    var Shift = Removed + (X + Removed >= Slot - 0.5 ? Width : 0);
                    if (Shift == 0) continue;
                    NeighborSurface.RenderTransform = new TranslateTransform(Shift, 0);
                    this.ShiftedTabPreviewElements.Add(NeighborSurface);
                }
            }
        }
        this.MoveTabVisual(Surface, Left, PointerLeft, Container);
        if (ReferenceEquals(Row, this.NormalTabRow) && Items.Items.Count == 1)
            this.PositionNewTabButtonBesideDrag(this.ActivePane, PointerLeft, Width);
    }

    private void PositionNewTabButtonBesideDrag(WorkspacePaneView Pane, double TabLeft, double TabWidth)
    {
        var Row = Pane.NormalTabRow;
        var Button = Pane.NewTabButton;
        var Gap = Button.Margin.Left;
        var LayoutLeft = NewTabInsertionX(Pane, Row);
        var Leading = LayoutLeft - Pane.TabHeaders.ActualWidth + Pane.TabScroll.HorizontalOffset;
        // An otherwise empty row keeps New Tab at its leading edge until the moving header needs that space.
        var Left = TabLeft >= Leading + Button.ActualWidth + Gap ? Leading : Math.Max(Leading, TabLeft + TabWidth + Gap);
        if (Button.RenderTransform is not TranslateTransform Translation)
        {
            Translation = new TranslateTransform();
            Button.RenderTransform = Translation;
            this.ShiftedTabPreviewElements.Add(Button);
        }
        Translation.X = Left - LayoutLeft;
    }

    private void MoveTabVisual(FrameworkElement Element, double LayoutLeft, double PointerLeft,
        FrameworkElement? Container = null)
    {
        if (!ReferenceEquals(this.TabPointerVisual, Element))
        {
            this.ClearTabPointerVisual();
            this.TabPointerVisual = Element;
            this.TabPointerTranslation = new TranslateTransform();
            Element.RenderTransform = this.TabPointerTranslation;
            this.RaisedTabPointerContainer = Container;
            if (Container is not null) Panel.SetZIndex(Container, 1);
        }
        // The row clips the preview. Clamping its position here would move the grab point away from the pointer.
        this.TabPointerTranslation!.X = PointerLeft - LayoutLeft;
    }

    private void ClearTabPointerVisual()
    {
        this.TabPointerVisual?.ClearValue(UIElement.RenderTransformProperty);
        this.RaisedTabPointerContainer?.ClearValue(Panel.ZIndexProperty);
        this.TabPointerVisual = null;
        this.RaisedTabPointerContainer = null;
        this.TabPointerTranslation = null;
    }

    private bool ScrollTabDropRow(Border Row, ScrollViewer Scroll, double X, bool EnsureLayout = true)
    {
        if (Scroll.ScrollableWidth > 0 && Environment.TickCount64 - this.LastTabDragScrollAt >= 50)
        {
            var Step = X < 24 ? -24 : X > Row.ActualWidth - 24 ? 24 : 0;
            var Offset = Math.Clamp(Scroll.HorizontalOffset + Step, 0, Scroll.ScrollableWidth);
            if (Offset != Scroll.HorizontalOffset)
            {
                this.LastTabDragScrollAt = Environment.TickCount64;
                Scroll.ScrollToHorizontalOffset(Offset);
                if (EnsureLayout) Scroll.UpdateLayout();
                return true;
            }
        }
        return false;
    }

    private static double NewTabInsertionX(WorkspacePaneView Pane, Border Row)
    {
        // The preview translates the painted button. Its layout slot remains
        // the anchor for inserting into an empty group.
        var Offset = VisualTreeHelper.GetOffset(Pane.NewTabButton);
        return VisualTreeHelper.GetParent(Pane.NewTabButton) is UIElement Parent
            ? Parent.TranslatePoint(new Point(Offset.X, Offset.Y), Row).X : 0;
    }

    private void ShowTabDropMarker(WorkspacePaneView Pane, bool PinnedRow, double X, DetachedTabWindow.PreviewHeader Header,
        ExplorerTab? DraggedPage = null)
    {
        var Row = PinnedRow ? Pane.PinnedTabRow : Pane.NormalTabRow;
        var Marker = PinnedRow ? Pane.PinnedTabDropMarker : Pane.NormalTabDropMarker;
        var Items = PinnedRow ? Pane.PinnedTabHeaders : Pane.TabHeaders;
        var Scroll = PinnedRow ? Pane.PinnedTabScroll : Pane.TabScroll;
        var Placement = new TabPreviewPlacement(Pane, PinnedRow, X, Scroll.HorizontalOffset, Row.RenderSize, Items.RenderSize,
            Items.Items.Count, Header, DraggedPage);
        if (this.VisibleTabPreview == Placement && Marker.DesiredSize.Width == this.VisibleTabPreviewWidth) return;
        this.ClearTabDropFeedback(Marker);
        this.VisibleTabPreview = Placement;
        var Presenter = (ContentPresenter)Marker.Child;
        if (Presenter.Content is not TabDropHeader Current || Current.Page != Header)
            Presenter.Content = new TabDropHeader(Header);
        Marker.Visibility = Visibility.Visible;
        Marker.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var PreviewWidth = Marker.DesiredSize.Width;
        this.VisibleTabPreviewWidth = PreviewWidth;
        var SourcePane = DraggedPage is null ? null : this.PaneFor(DraggedPage);
        var SourcePinnedRow = this.SeparatePinnedTabs && DraggedPage?.IsTabPinned == true;
        var SourceItems = SourcePinnedRow ? SourcePane?.PinnedTabHeaders : SourcePane?.TabHeaders;
        var Source = SourceItems is not null && DraggedPage is not null ? this.GetTabContainer(SourceItems, DraggedPage) : null;
        if (Source is not null && VisualTreeHelper.GetChildrenCount(Source) > 0
            && VisualTreeHelper.GetChild(Source, 0) is FrameworkElement SourceSurface)
        {
            SourceSurface.Opacity = 0;
            this.HiddenTabPreviewSource = SourceSurface;
        }
        // Only remove the source slot from insertion geometry when it belongs to this row.
        var DestinationSource = ReferenceEquals(SourceItems, Items) ? Source : null;
        var SourceLeft = DestinationSource?.TranslatePoint(new Point(), Row).X ?? double.PositiveInfinity;
        var SourceWidth = DestinationSource?.ActualWidth ?? 0;
        if (X > SourceLeft) X -= SourceWidth;
        var Width = Row.ActualWidth - Row.BorderThickness.Left - Row.BorderThickness.Right;
        var Left = Math.Clamp(X - Row.BorderThickness.Left, 0, Math.Max(0, Width - PreviewWidth));
        Canvas.SetLeft(Marker, Left);
        // Keep the container geometry used by the drop calculation unchanged.
        // Paint the final order, closing the old slot when reordering in this row.
        var LeadingOffset = Math.Min(0, Left + Row.BorderThickness.Left - X);
        foreach (var Item in Items.Items)
        {
            if (Items.ItemContainerGenerator.ContainerFromItem(Item) is not FrameworkElement Container || ReferenceEquals(Container, Source)
                || VisualTreeHelper.GetChildrenCount(Container) == 0
                || VisualTreeHelper.GetChild(Container, 0) is not FrameworkElement Surface) continue;
            var ContainerX = Container.TranslatePoint(new Point(), Row).X;
            var RemovalOffset = ContainerX > SourceLeft ? -SourceWidth : 0;
            var InsertionOffset = ContainerX + RemovalOffset >= X - 0.5 ? PreviewWidth : 0;
            Shift(Surface, LeadingOffset + RemovalOffset + InsertionOffset);
        }
        if (!PinnedRow) Shift(Pane.NewTabButton, LeadingOffset - SourceWidth + PreviewWidth);

        void Shift(FrameworkElement Element, double Offset)
        {
            if (Offset == 0) return;
            Element.RenderTransform = new TranslateTransform(Offset, 0);
            this.ShiftedTabPreviewElements.Add(Element);
        }
    }

    internal bool CompleteTabDrop(IDataObject Data, bool PinnedRow, Point Position)
    {
        try
        {
            if (!this.TryTabDropPlan(Data, PinnedRow, Position, out var Page, out var Pinned, out var Destination, out _)) return false;
            var Source = this.PaneFor(Page);
            var Target = this.ActivePane;
            var Transferred = !ReferenceEquals(Source, Target);
            if (Transferred) this.TransferTab(Page, Source, Target);
            var Moved = this.MoveTab(Page, Pinned, Destination);
            if (Transferred) this.SelectTab(Page);
            return Transferred || Moved;
        }
        finally { this.ClearTabDropFeedback(); }
    }

    private void ClearTabDropFeedback(Border? Keep = null)
    {
        this.ClearTabPointerVisual();
        if (this.VisibleTabPreview is null && this.VisibleLiveTabPreview is null) return;
        this.VisibleTabPreview = null;
        this.VisibleLiveTabPreview = null;
        this.HiddenTabPreviewSource?.ClearValue(UIElement.OpacityProperty);
        this.HiddenTabPreviewSource = null;
        foreach (var Element in this.ShiftedTabPreviewElements) Element.ClearValue(UIElement.RenderTransformProperty);
        this.ShiftedTabPreviewElements.Clear();
        foreach (var Pane in this.Panes)
        {
            if (!ReferenceEquals(Pane.PinnedTabDropMarker, Keep)) Pane.PinnedTabDropMarker.Visibility = Visibility.Collapsed;
            if (!ReferenceEquals(Pane.NormalTabDropMarker, Keep)) Pane.NormalTabDropMarker.Visibility = Visibility.Collapsed;
        }
    }

    internal void TabRowDragOver(object Sender, DragEventArgs E)
    {
        E.Effects = (E.AllowedEffects & DragDropEffects.Move) != 0
            ? this.UpdateTabDragFeedback(E.Data, ReferenceEquals(Sender, this.PinnedTabRow), E.GetPosition((IInputElement)Sender))
            : DragDropEffects.None;
        E.Handled = true;
    }

    internal void TabRowDragLeave(object Sender, DragEventArgs E)
    {
        var Row = (FrameworkElement)Sender;
        if (!new Rect(Row.RenderSize).Contains(E.GetPosition(Row))) this.ClearTabDropFeedback();
    }

    internal void TabRowDrop(object Sender, DragEventArgs E)
    {
        E.Effects = (E.AllowedEffects & DragDropEffects.Move) != 0
            && this.CompleteTabDrop(E.Data, ReferenceEquals(Sender, this.PinnedTabRow), E.GetPosition((IInputElement)Sender))
            ? DragDropEffects.Move : DragDropEffects.None;
        E.Handled = true;
    }
}
