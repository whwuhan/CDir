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
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetCursorPos")]
    private static extern bool GetTabCursor(out System.Drawing.Point Cursor);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr Window, out DragWindowRect Bounds);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DragWindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    // During OLE drag the pointer can leave every WPF HWND. Mouse.SetCursor
    // then has no active input provider, so set the native drag cursor directly.
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadDragCursor(IntPtr Instance, IntPtr Resource);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetCursor")]
    private static extern IntPtr SetDragCursor(IntPtr Cursor);

    internal const string TabDragFormat = "CDir.TabHeader";
    internal sealed record TabDragPayload(MainWindow Owner, ExplorerTab Page, Guid Ticket = default);
    private const double TabStripMargin = 16;
    private (ExplorerTab Page, Point Origin, Point GrabPoint)? TabDragCandidate;
    private long LastTabDragScrollAt;
    internal TabDragPayload? ActiveTabDrag;
    internal Func<DependencyObject, object, DragDropEffects, DragDropEffects> StartTabDragDrop = DragDrop.DoDragDrop;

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

    internal static bool UseDetachCursor(DragDropEffects Effect, bool Outside, bool CanSend) =>
        (Effect & ~DragDropEffects.Scroll) == DragDropEffects.None && Outside && CanSend;

    private Point? DetachedTabPosition(ExplorerTab Page, IntPtr SourceWindow, bool ButtonHeld = false)
    {
        if (!GetTabCursor(out var Cursor) || !GetWindowRect(SourceWindow, out var Bounds)) return null;
        var Screen = new Point(Cursor.X, Cursor.Y);
        var Outside = Cursor.X < Bounds.Left || Cursor.X >= Bounds.Right || Cursor.Y < Bounds.Top || Cursor.Y >= Bounds.Bottom;
        // Keep OLE routing alive across the navigation controls so the pointer
        // can reach a split edge in the same window.
        return Outside || (!ButtonHeld || this.Tabs.Count == 1) && this.IsTabDetachPosition(Page, this.PointFromScreen(Screen))
            ? Screen : null;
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
        if (this.ActiveTabDrag is not null || this.TabDragCandidate is not { } Candidate) return false;
        if (Math.Abs(Position.X - Candidate.Origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(Position.Y - Candidate.Origin.Y) < SystemParameters.MinimumVerticalDragDistance) return false;
        this.TabDragCandidate = null;
        if (!this.Tabs.Contains(Candidate.Page)) return false;
        if (Mouse.Captured is UIElement Captured && this.DragHeaderFromSource(Captured)?.Page == Candidate.Page)
            Captured.ReleaseMouseCapture();
        var Result = this.RunTabDragLoop(Candidate.Page, Candidate.GrabPoint);
        if (Result.Bounds is not null || Result.Attachment is not null)
            this.MoveTabBetweenWindows(Candidate.Page, Result);
        else if (Result.Ticket is { } Ticket) this.SendTab(Candidate.Page, Ticket);
        return true;
    }

    private sealed record TabDragResult(TabWindowBounds? Bounds = null, bool TakeOver = false, bool Canceled = false,
        Guid? Ticket = null, DetachedTabWindow.Drop? Attachment = null);

    private TabWindowBounds TabBoundsAt(Point Pointer, Point GrabPoint)
    {
        var Dpi = VisualTreeHelper.GetDpi(this);
        var ChromeHeight = this.WorkspaceSurface.TranslatePoint(new Point(), this.WindowContent).Y;
        var Size = this.WindowState == WindowState.Maximized && !this.RestoreBounds.IsEmpty
            ? this.RestoreBounds.Size : this.RenderSize;
        return DetachedTabWindow.AtPointer(Pointer, GrabPoint, ChromeHeight, Size, Dpi);
    }

    private TabDragResult RunTabDragLoop(ExplorerTab Page, Point GrabPoint)
    {
        var Ticket = Guid.NewGuid();
        var Payload = new TabDragPayload(this, Page, Ticket);
        var Data = new DataObject();
        Data.SetData(TabDragFormat, Payload);
        if (this.TrackInstances)
        {
            Data.SetData(TabExchange.Format, new System.IO.MemoryStream(Ticket.ToByteArray()), false);
            if (Page.IsTabPinned) Data.SetData(TabExchange.PinnedFormat, new System.IO.MemoryStream([1]), false);
        }
        this.LocalTabDrop = false;
        TabWindowBounds? Release = null;
        DetachedTabWindow.Drop? Attachment = null;
        var TakeOver = false;
        var Canceled = false;
        var Source = this.TabBar;
        var SourceWindow = new WindowInteropHelper(this).Handle;
        var LastEffect = DragDropEffects.None;
        var Ending = false;

        void Continue(object Sender, QueryContinueDragEventArgs E)
        {
            if (Ending) return;
            if (E.EscapePressed || E.Action == DragAction.Cancel
                || (E.KeyStates & (DragDropKeyStates.RightMouseButton | DragDropKeyStates.MiddleMouseButton)) != 0)
            {
                Ending = Canceled = true;
                E.Action = DragAction.Cancel;
                E.Handled = true;
                return;
            }
            if (!this.CanSendTab(Page)) return;
            var Held = (E.KeyStates & DragDropKeyStates.LeftMouseButton) != 0;
            var Hit = DetachedTabWindow.FindDropAtCursor(IntPtr.Zero);
            if (Hit is { } Peer && Peer.Window != SourceWindow && DetachedTabWindow.IsTabWindow(Peer))
            {
                // Let the foreign OLE target preview and receive its drop. A
                // quick local release may land before OLE sent it DragOver.
                if (Held || (LastEffect & DragDropEffects.Move) != 0) return;
                if (FindLocalTabWindow(Peer) is { } Target
                    && Target.IncomingTabTargetAt(Target.PointFromScreen(new Point(Peer.X, Peer.Y))) is not null)
                    Attachment = Peer;
                else if (Peer.Process != Environment.ProcessId)
                {
                    Attachment = Peer;
                    Release = this.TabBoundsAt(new Point(Peer.X, Peer.Y), GrabPoint);
                }
            }
            if (Attachment is null && UseDetachCursor(LastEffect, true, true)
                && this.DetachedTabPosition(Page, SourceWindow, ButtonHeld: Held) is { } Pointer)
            {
                Release = this.TabBoundsAt(Pointer, GrabPoint);
                TakeOver = Held;
            }
            if (Release is null && Attachment is null) return;
            Ending = true;
            // Release OLE capture before moving the window or attaching to another strip.
            E.Action = DragAction.Cancel;
            E.Handled = true;
        }

        void Feedback(object Sender, GiveFeedbackEventArgs E)
        {
            LastEffect = E.Effects;
            if (Ending || !this.CanSendTab(Page)
                || !UseDetachCursor(E.Effects, this.DetachedTabPosition(Page, SourceWindow, ButtonHeld: true).HasValue, true)) return;
            const int ArrowCursorResource = 32512; // IDC_ARROW
            SetDragCursor(LoadDragCursor(IntPtr.Zero, (IntPtr)ArrowCursorResource));
            E.UseDefaultCursors = false;
            E.Handled = true;
        }

        Source.AddHandler(DragDrop.PreviewQueryContinueDragEvent, new QueryContinueDragEventHandler(Continue), handledEventsToo: true);
        Source.AddHandler(DragDrop.PreviewGiveFeedbackEvent, new GiveFeedbackEventHandler(Feedback), handledEventsToo: true);
        this.ActiveTabDrag = Payload;
        try
        {
            var Effect = this.StartTabDragDrop(Source, Data, DragDropEffects.Move);
            if (!this.LocalTabDrop && !Canceled && Attachment is null && Release is null && Effect == DragDropEffects.None
                && !DetachedTabWindow.IsLeftButtonDown && this.CanSendTab(Page)
                && this.DetachedTabPosition(Page, SourceWindow) is { } Drop)
                Release = this.TabBoundsAt(Drop, GrabPoint);
            return this.LocalTabDrop ? new()
                : new(Release, TakeOver, Canceled, Release is null && Attachment is null && Effect == DragDropEffects.Move ? Ticket : null,
                    Attachment);
        }
        finally
        {
            Ending = true;
            Source.RemoveHandler(DragDrop.PreviewGiveFeedbackEvent, new GiveFeedbackEventHandler(Feedback));
            Source.RemoveHandler(DragDrop.PreviewQueryContinueDragEvent, new QueryContinueDragEventHandler(Continue));
            this.ActiveTabDrag = null;
            this.ClearTabDropFeedback();
            this.ClearSplitFeedback();
            Mouse.UpdateCursor();
        }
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
        var DraggedPage = Page;
        var TargetPinned = Pinned;
        var Others = this.Headers.Where(Header => ReferenceEquals(Header.Page.Parent, this.TabPages) && Header.Page.IsTabPinned == TargetPinned
            && !ReferenceEquals(Header.Page, DraggedPage)).ToArray();
        var Slot = 0;
        foreach (var Header in Others)
        {
            if (Items.ItemContainerGenerator.ContainerFromItem(Header) is not FrameworkElement Container) return false;
            var Left = Container.TranslatePoint(new Point(), Row).X;
            if (Position.X < Left + Container.ActualWidth / 2) break;
            Slot++;
        }
        Destination = (Pinned ? 0 : this.PaneTabs(this.ActivePane).Count(Tab => Tab.IsTabPinned && !ReferenceEquals(Tab, DraggedPage))) + Slot;
        if (Slot < Others.Length)
            MarkerX = ((FrameworkElement)Items.ItemContainerGenerator.ContainerFromItem(Others[Slot])).TranslatePoint(new Point(), Row).X;
        else if (Others.Length > 0)
        {
            var Last = (FrameworkElement)Items.ItemContainerGenerator.ContainerFromItem(Others[^1]);
            MarkerX = Last.TranslatePoint(new Point(Last.ActualWidth, 0), Row).X;
        }
        else if (Items.ItemContainerGenerator.ContainerFromItem(this.Headers.Single(Header => ReferenceEquals(Header.Page, DraggedPage))) is FrameworkElement Self)
            MarkerX = Self.TranslatePoint(new Point(), Row).X;
        else MarkerX = Pinned ? 0 : this.NewTabButton.TranslatePoint(new Point(), Row).X;
        return true;
    }

    internal DragDropEffects UpdateTabDragFeedback(IDataObject Data, bool PinnedRow, Point Position, bool EnsureLayout = true)
    {
        this.ClearTabDropFeedback();
        this.ClearSplitFeedback();
        if (!this.TryTabDropPlan(Data, PinnedRow, Position, out _, out _, out _, out var MarkerX, EnsureLayout)) return DragDropEffects.None;
        var Row = PinnedRow ? this.PinnedTabRow : this.NormalTabRow;
        var Scroll = PinnedRow ? this.PinnedTabScroll : this.TabScroll;
        if (this.ScrollTabDropRow(Row, Scroll, Position.X))
            this.TryTabDropPlan(Data, PinnedRow, Position, out _, out _, out _, out MarkerX);
        ShowTabDropMarker(Row, PinnedRow ? this.PinnedTabDropMarker : this.NormalTabDropMarker, MarkerX);
        return DragDropEffects.Move;
    }

    private bool ScrollTabDropRow(Border Row, ScrollViewer Scroll, double X)
    {
        if (Scroll.ScrollableWidth > 0 && Environment.TickCount64 - this.LastTabDragScrollAt >= 50)
        {
            var Step = X < 24 ? -24 : X > Row.ActualWidth - 24 ? 24 : 0;
            if (Step != 0)
            {
                this.LastTabDragScrollAt = Environment.TickCount64;
                Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset + Step);
                Scroll.UpdateLayout();
                return true;
            }
        }
        return false;
    }

    private static void ShowTabDropMarker(Border Row, Border Marker, double X)
    {
        Marker.Margin = new Thickness(Math.Clamp(X - Row.BorderThickness.Left, 0,
            Math.Max(0, Row.ActualWidth - Row.BorderThickness.Left - Row.BorderThickness.Right - Marker.Width)), 0, 0, 0);
        Marker.Visibility = Visibility.Visible;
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

    private void ClearTabDropFeedback()
    {
        foreach (var Pane in this.Panes)
        {
            Pane.PinnedTabDropMarker.Visibility = Visibility.Collapsed;
            Pane.NormalTabDropMarker.Visibility = Visibility.Collapsed;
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
