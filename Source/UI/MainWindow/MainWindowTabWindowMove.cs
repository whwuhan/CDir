using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    // One transaction follows the live tab through tab strips and the native
    // window move. Empty panes collapse immediately and keep their split
    // placement available for Escape.
    internal sealed class TabWindowMove
    {
        private readonly ExplorerTab Page;
        private readonly MainWindow Origin;
        private readonly WorkspacePaneView OriginPane;
        private readonly WorkspacePaneView OriginActivePane;
        private readonly int OriginIndex;
        private readonly bool OriginPinned;
        private readonly ExplorerTab? OriginSelection;
        private readonly Dictionary<MainWindow, (WindowState State, Rect NormalBounds, TabWindowBounds? Bounds)> MovedWindows = [];
        private readonly HashSet<MainWindow> Windows = [];
        private readonly HashSet<MainWindow> NewWindows = [];
        private readonly List<Action> RestoreCollapsedPanes = [];
        private readonly Dictionary<WorkspacePaneView, ExplorerTab?> PreviousSelections = [];
        private readonly Dictionary<MainWindow, WorkspacePaneView> PreviousActivePanes = [];
        private readonly bool KeepPointerCapture;
        private DetachedTabWindow.MoveWindowVisibility? OriginVisibility;
        private MainWindow? MovingShell;
        private TabHeader? ParkedHeader;
        private bool Finished;
        private bool SentToAnotherProcess;

        internal TabWindowMove(ExplorerTab Page, WorkspacePaneView? ActiveBeforeDrag = null, bool KeepPointerCapture = false)
        {
            this.Page = Page;
            this.Origin = Page.HostWindow;
            this.OriginPane = this.Origin.PaneFor(Page);
            this.OriginActivePane = ActiveBeforeDrag ?? this.Origin.ActivePane;
            this.OriginIndex = this.Origin.Tabs.IndexOf(Page);
            this.OriginPinned = Page.IsTabPinned;
            this.OriginSelection = this.OriginPane.Selected;
            this.KeepPointerCapture = KeepPointerCapture;
            this.Visit(this.Origin);
        }

        private void Visit(MainWindow Window)
        {
            if (this.Windows.Add(Window))
            {
                this.PreviousActivePanes.TryAdd(Window, Window.ActivePane);
                Window.TabWindowDragActive = true;
            }
        }

        internal MainWindow Detach(TabWindowBounds Bounds, bool DeferPage = false)
        {
            var Source = this.Page.HostWindow;
            if (Source.Tabs.Count == 1)
            {
                var Handle = new WindowInteropHelper(Source).Handle;
                this.MovedWindows.TryAdd(Source, (Source.WindowState, Source.RestoreBounds, DetachedTabWindow.ReadBounds(Handle)));
                Source.WindowState = WindowState.Normal;
                DetachedTabWindow.ApplyBounds(Handle, Bounds);
                return Source;
            }

            var Window = new MainWindow(null, DragSource: Source)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowActivated = !DeferPage && !AppMain.SmokeTest,
                ShowInTaskbar = !AppMain.SmokeTest
            };
            this.NewWindows.Add(Window);
            this.Visit(Window);
            if (DeferPage)
            {
                this.MovingShell = Window;
                Window.ShowMovingTabHeader(DetachedTabWindow.PreviewHeader.FromTab(this.Page) with { IsTabSelected = true });
            }
            else this.Attach(Window, Window.ActivePane);
            Window.SourceInitialized += (_, _) =>
            {
                var Handle = new WindowInteropHelper(Window).Handle;
                if (DeferPage) DetachedTabWindow.SetShowTransitions(Handle, Enabled: false);
                DetachedTabWindow.ApplyBounds(Handle, Bounds);
            };
            Window.Show();
            var WindowHandle = new WindowInteropHelper(Window).Handle;
            if (DetachedTabWindow.ReadBounds(WindowHandle) != Bounds) DetachedTabWindow.ApplyBounds(WindowHandle, Bounds);
            if (DeferPage)
            {
                DetachedTabWindow.RaiseWithoutActivation(WindowHandle);
                // Show can flush layout on this dispatcher. Show just the moving
                // chrome before invalidating the source pane or moving any file views.
                var SourcePane = Source.PaneFor(this.Page);
                var Header = Source.Headers.Single(Item => ReferenceEquals(Item.Page, this.Page));
                this.RemovePage(Source);
                this.ParkedHeader = Header;
                this.CleanUpSource(Source, SourcePane);
            }
            else this.Page.ReconnectRecycleWatcher();
            return Window;
        }

        internal void CompleteDetachedPage(MainWindow Window)
        {
            if (ReferenceEquals(this.MovingShell, Window)) this.Attach(Window, Window.ActivePane);
        }

        internal readonly record struct DetachedPointerResult(DetachedTabWindow.Drop? Drop, MainWindow? AttachedWindow = null);

        internal async Task<DetachedPointerResult?> FollowPointerAsync(MainWindow Window, HwndSource Source,
            DetachedTabWindow.MoveWindowVisibility Visibility, System.Drawing.Point Start,
            Func<DetachedTabWindow.MoveInput> ReadInput, Func<Task> WaitForInput,
            Func<System.Drawing.Point, DetachedTabWindow.Drop?> FindTarget, Func<DetachedTabWindow.Drop, MainWindow?> ResolveTabWindow,
            IntPtr CaptureOwner = default)
        {
            using var Session = new DetachedTabWindow.NativeMoveSession(Source, Visibility,
                DetachedTabWindow.PreviewHeader.FromTab(this.Page) with { IsTabSelected = true },
                Start, FindTarget);
            // Let input and the first frame of both windows run before mounting
            // the live page. A quick release can attach directly to its target.
            var Mount = Window.Dispatcher.InvokeAsync(() => this.CompleteDetachedPage(Window), DispatcherPriority.Background);
            try
            {
                if (CaptureOwner != IntPtr.Zero)
                {
                    var Handoff = Session.RunSystemMove(CaptureOwner, Hit => TabStripReceiver(Hit) is not null);
                    if (Session.IsFinished) return Session.GetDrop() is { } Released ? new(Released) : null;
                    if (Handoff is { } Target && ReadInput() is { ButtonDown: true, Canceled: false, Position: { } Point }
                        && TryAttach(Point, Target) is { } Attached) return new(null, Attached);
                    Session.ResumePointerMove();
                }
                while (!Window.WorkspaceClosed)
                {
                    var Input = ReadInput();
                    if (!Session.Update(Input))
                        return Session.GetDrop() is { } Drop ? new(Drop) : null;
                    if (Input.Position is { } Point && Session.PreviewHit is { } Hit
                        && TryAttach(Point, Hit) is { } Attached) return new(null, Attached);
                    await WaitForInput();
                }
                return null;
            }
            finally
            {
                if (!Mount.Abort()) await Mount.Task;
            }

            MainWindow? TabStripReceiver(DetachedTabWindow.Drop Hit)
            {
                if (ResolveTabWindow(Hit) is not { } Local || ReferenceEquals(Local, Window) || !Local.CanPreviewIncomingTab)
                    return null;
                return Local.TabStripAt(Local.PointFromScreen(new Point(Hit.X, Hit.Y))) is not null ? Local : null;
            }

            MainWindow? TryAttach(System.Drawing.Point Point, DetachedTabWindow.Drop Hit)
            {
                if (TabStripReceiver(Hit with { X = Point.X, Y = Point.Y }) is not { } Local || FindTarget(Point)?.Window != Hit.Window)
                    return null;
                Visibility.SetHidden(true);
                Local.ClearNativeTabPreview(Source.Handle);
                if (this.TryAttachAt(Local, Local.PointFromScreen(new Point(Point.X, Point.Y))))
                {
                    DetachedTabWindow.RaiseWithoutActivation(Hit.Window);
                    return Local;
                }
                Visibility.SetHidden(false);
                return null;
            }
        }

        internal void Attach(MainWindow Window, WorkspacePaneView Pane, int? Index = null, bool? Pinned = null)
        {
            var Source = this.Page.HostWindow;
            if (this.ParkedHeader is null && ReferenceEquals(Source, Window) && Index is null) return;
            this.Visit(Window);
            this.PreviousSelections.TryAdd(Pane, Pane.Selected);
            WorkspacePaneView? SourcePane = null;
            var Shell = this.MovingShell;
            var Header = this.ParkedHeader;
            if (Header is null)
            {
                SourcePane = Source.PaneFor(this.Page);
                Header = Source.Headers.Single(Item => ReferenceEquals(Item.Page, this.Page));
                this.RemovePage(Source);
            }
            if (ReferenceEquals(Shell, Window)) Window.ClearMovingTabHeader();
            this.Page.ChangeTabHost(Window);
            if (Pinned is { } Pin && Pin != this.Page.IsTabPinned) this.Page.SetTabPinned(Pin);
            Window.AttachTab(this.Page, InsertAt: Index, Destination: Pane, Header: Header);
            this.ParkedHeader = null;
            this.MovingShell = null;
            if (Window.IsLoaded) this.Page.ReconnectRecycleWatcher();
            if (Shell is not null && !ReferenceEquals(Shell, Window)) this.CloseEmptyWindow(Shell);
            if (SourcePane is not null && (!ReferenceEquals(Source, Window) || !ReferenceEquals(SourcePane, Pane)))
                this.CleanUpSource(Source, SourcePane);
        }

        private void RemovePage(MainWindow Source)
        {
            this.Page.SetTabSelected(false);
            Source.RemoveTab(this.Page, Dispose: false, KeepEmptyPane: true);
        }

        private void CleanUpSource(MainWindow Source, WorkspacePaneView SourcePane)
        {
            if (Source.Tabs.Count != 0)
            {
                if (Source.PaneTabs(SourcePane).Length == 0
                    && Source.RemoveEmptyPane(SourcePane, CanRestore: !this.Finished) is { } Restore)
                    this.RestoreCollapsedPanes.Add(Restore);
                return;
            }
            this.CloseEmptyWindow(Source);
        }

        private void CloseEmptyWindow(MainWindow Source)
        {
            if (this.NewWindows.Remove(Source))
            {
                this.Windows.Remove(Source);
                this.MovedWindows.Remove(Source);
                Source.Close();
            }
            else if (this.KeepPointerCapture && ReferenceEquals(Source, this.Origin) && !this.Finished
                && PresentationSource.FromVisual(Source) is HwndSource Handle) this.VisibilityFor(Source, Handle).SetHidden(true);
            else if (Source.IsVisible) Source.Hide();
        }

        internal DetachedTabWindow.MoveWindowVisibility VisibilityFor(MainWindow Window, HwndSource Source) =>
            this.KeepPointerCapture && ReferenceEquals(Window, this.Origin)
                ? this.OriginVisibility ??= new(Source) : new(Source);

        internal void DisposeMovingVisibility(DetachedTabWindow.MoveWindowVisibility? Visibility)
        {
            if (!ReferenceEquals(Visibility, this.OriginVisibility)) Visibility?.Dispose();
        }

        internal bool Visited(MainWindow Window) => this.Windows.Contains(Window);

        internal bool TryAttachAt(MainWindow Window, Point Position)
        {
            if (Window.TabStripAt(Position) is not { } Pane) return false;
            var (Index, Pinned, _) = Window.IncomingTabPlacement(Pane, Position, this.Page.IsTabPinned, EnsureLayout: !this.KeepPointerCapture);
            this.Attach(Window, Pane, Index, Pinned);
            return true;
        }

        internal bool DropAt(MainWindow Window, IncomingTabTarget Target)
        {
            if (Target.Dock is not { } Dock) return this.TryAttachAt(Window, Target.Position);
            var Pane = Window.CreateSplitPane(Target.Pane, Dock);
            this.Attach(Window, Pane, Window.Tabs.Count);
            Window.UpdatePaneMinimums();
            return true;
        }

        internal void AcceptExternalTransfer()
        {
            this.SentToAnotherProcess = true;
            if (this.ParkedHeader is null)
                this.Page.HostWindow.RemoveTab(this.Page, Dispose: true, KeepEmptyPane: true);
            else
            {
                this.Page.DisposePage();
                this.ParkedHeader = null;
                if (this.MovingShell is { } Shell) this.CloseEmptyWindow(Shell);
                this.MovingShell = null;
            }
        }

        internal void Finish(bool Commit)
        {
            if (this.Finished) return;
            this.Finished = true;
            if (!Commit && !this.Origin.WorkspaceClosed)
            {
                for (var Index = this.RestoreCollapsedPanes.Count - 1; Index >= 0; Index--) this.RestoreCollapsedPanes[Index]();
                this.Page.SetTabPinned(this.OriginPinned);
                this.Attach(this.Origin, this.OriginPane, this.OriginIndex);
                if (!this.Origin.IsVisible) this.Origin.Show();
                foreach (var (Pane, Selected) in this.PreviousSelections)
                    if (!ReferenceEquals(Pane, this.OriginPane) && Selected is not null && Pane.Host.Tabs.Contains(Selected)
                        && ReferenceEquals(Selected.Parent, Pane.TabPages)) Pane.Host.SelectTab(Selected);
                foreach (var (Window, Active) in this.PreviousActivePanes)
                    if (!Window.WorkspaceClosed) Window.ActivatePane(Active);
                if (this.OriginSelection is not null) this.Origin.SelectTab(this.OriginSelection);
                this.Origin.ActivatePane(this.OriginActivePane);
            }
            if (this.ParkedHeader is not null) this.Page.DisposePage();
            foreach (var (Window, Placement) in this.MovedWindows)
            {
                if (Window.Tabs.Count != 0 && (!Commit || !ReferenceEquals(Window, this.Page.HostWindow)))
                {
                    Window.WindowState = WindowState.Normal;
                    if (Placement.State == WindowState.Normal && Placement.Bounds is { } Normal)
                        DetachedTabWindow.ApplyBounds(new WindowInteropHelper(Window).Handle, Normal);
                    else if (!Placement.NormalBounds.IsEmpty)
                    {
                        Window.Left = Placement.NormalBounds.Left;
                        Window.Top = Placement.NormalBounds.Top;
                        Window.Width = Placement.NormalBounds.Width;
                        Window.Height = Placement.NormalBounds.Height;
                    }
                    Window.WindowState = Placement.State;
                }
            }
            foreach (var Window in this.Windows)
            {
                if (Window.Tabs.Count == 0) { Window.Close(); continue; }
                foreach (var Pane in Window.Panes.Where(Pane => Window.PaneTabs(Pane).Length == 0).ToArray())
                    Window.RemoveEmptyPane(Pane);
                Window.TabWindowDragActive = false;
                Window.RefreshTabHeaders();
                if (this.NewWindows.Contains(Window))
                {
                    DetachedTabWindow.SetShowTransitions(new WindowInteropHelper(Window).Handle, Enabled: true);
                    if (!AppMain.SmokeTest) Window.Dispatcher.BeginInvoke(() =>
                    {
                        if (!Window.WorkspaceClosed && Window.Tabs.Count > 0) Window.StartDetachedWindowPersistence();
                    }, DispatcherPriority.Background);
                }
            }
            this.OriginVisibility?.Dispose();
            if (this.SentToAnotherProcess)
            {
                if (!this.Origin.WorkspaceClosed) this.Origin.PersistWorkspaceNow();
                return;
            }
            var Final = this.Page.HostWindow;
            if (Commit && !ReferenceEquals(Final, this.Origin) && !Final.WorkspaceClosed)
                Final.RememberTransferredFolderGrouping(this.Page);
            if (Final.WorkspaceClosed) Final = UserWindows().FirstOrDefault() ?? Final;
            if (Final.WorkspaceClosed) return;
            if (!Final.IsVisible) Final.Show();
            if (!AppMain.SmokeTest) Final.Activate();
            Final.ActiveTab?.RestoreTabFocus();
            // Let Windows paint the final surface before taking a workspace snapshot.
            Final.Dispatcher.BeginInvoke(() => Final.PersistWorkspaceNow(), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void ShowMovingTabHeader(DetachedTabWindow.PreviewHeader Header)
    {
        var Pane = this.ActivePane;
        var PinnedRow = this.SeparatePinnedTabs && Header.IsTabPinned;
        // The same header template is also used for cross-window insertion feedback.
        // Keep the moving window's single header independent of the parked page.
        var Items = PinnedRow ? Pane.PinnedTabHeaders : Pane.TabHeaders;
        Items.ItemsSource = new[] { new TabDropHeader(Header) };
        if (PinnedRow)
        {
            Pane.PinnedTabScroll.Visibility = Visibility.Visible;
            Pane.PinnedTabRow.Visibility = Visibility.Visible;
        }
        Pane.TabBar.IsHitTestVisible = false;
    }

    private void ClearMovingTabHeader()
    {
        var Pane = this.ActivePane;
        var Items = Pane.PinnedTabRow.Visibility == Visibility.Visible ? Pane.PinnedTabHeaders : Pane.TabHeaders;
        Items.SetBinding(ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding(
            ReferenceEquals(Items, Pane.PinnedTabHeaders) ? nameof(Pane.PinnedHeaders) : nameof(Pane.VisibleHeaders)) { Source = Pane });
        Pane.TabBar.ClearValue(IsHitTestVisibleProperty);
    }

    internal void AlignMovingTabGrab(IntPtr Handle, Point Screen, Point GrabPoint, bool Pinned)
    {
        var Items = this.SeparatePinnedTabs && Pinned ? this.ActivePane.PinnedTabHeaders : this.ActivePane.TabHeaders;
        Items.UpdateLayout();
        if (Items.ItemContainerGenerator.ContainerFromIndex(0) is not FrameworkElement Container
            || VisualTreeHelper.GetChildrenCount(Container) == 0
            || VisualTreeHelper.GetChild(Container, 0) is not FrameworkElement Surface
            || DetachedTabWindow.ReadBounds(Handle) is not { } Bounds) return;
        // Use the rendered tab in the detached HWND, including its actual DPI and window chrome.
        var Grab = new Point(Math.Clamp(GrabPoint.X, 0, Math.Max(0, Surface.ActualWidth - 1)),
            Math.Clamp(GrabPoint.Y, 0, Math.Max(0, Surface.ActualHeight - 1)));
        var Current = Surface.PointToScreen(Grab);
        var Delta = Screen - Current;
        if (Delta != default)
            DetachedTabWindow.MoveTo(Handle, Bounds.X + (int)Math.Round(Delta.X), Bounds.Y + (int)Math.Round(Delta.Y));
    }

    internal WorkspacePaneView? TabStripAt(Point Position)
    {
        if (!new Rect(this.RenderSize).Contains(Position)) return null;
        foreach (var Pane in this.Panes)
        {
            var Bar = Pane.TabBar;
            if (!Bar.IsVisible) continue;
            var Local = this.TranslatePoint(Position, Bar);
            if (Local.X >= 0 && Local.X < Bar.ActualWidth && Local.Y >= 0 && Local.Y < Bar.ActualHeight)
                return Pane;
        }
        return null;
    }

    private (int Index, bool Pinned, double MarkerX) IncomingTabPlacement(WorkspacePaneView Pane, Point Position, bool WasPinned, bool EnsureLayout = true)
    {
        var Pinned = this.SeparatePinnedTabs ? this.TabRowAt(Pane, Position) == Pane.PinnedTabRow : WasPinned;
        var Row = this.SeparatePinnedTabs && Pinned ? Pane.PinnedTabRow : Pane.NormalTabRow;
        var Items = this.SeparatePinnedTabs && Pinned ? Pane.PinnedTabHeaders : Pane.TabHeaders;
        if (EnsureLayout) Items.UpdateLayout();
        var X = this.TranslatePoint(Position, Row).X;
        var Tabs = this.PaneTabs(Pane);
        var MarkerX = this.SeparatePinnedTabs && Pinned ? 0 : NewTabInsertionX(Pane, Row);
        ExplorerTab? Last = null;
        foreach (var Tab in Tabs.Where(Tab => Tab.IsTabPinned == Pinned))
        {
            var Header = this.Headers.Single(Item => ReferenceEquals(Item.Page, Tab));
            if (Items.ItemContainerGenerator.ContainerFromItem(Header) is FrameworkElement Container)
            {
                var Left = Container.TranslatePoint(new Point(), Row).X;
                if (X < Left + Container.ActualWidth / 2) return (this.Tabs.IndexOf(Tab), Pinned, Left);
                MarkerX = Left + Container.ActualWidth;
            }
            Last = Tab;
        }
        if (Last is not null) return (this.Tabs.IndexOf(Last) + 1, Pinned, MarkerX);
        if (Tabs.Length == 0) return (this.Tabs.Count, Pinned, MarkerX);
        if (Pinned && !this.SeparatePinnedTabs && Items.ItemContainerGenerator.ContainerFromItem(
            this.Headers.Single(Header => ReferenceEquals(Header.Page, Tabs[0]))) is FrameworkElement First)
            MarkerX = First.TranslatePoint(new Point(), Row).X;
        return (Pinned ? this.Tabs.IndexOf(Tabs[0]) : this.Tabs.IndexOf(Tabs[^1]) + 1, Pinned, MarkerX);
    }

    private Border TabRowAt(WorkspacePaneView Pane, Point Position)
    {
        var Pinned = Pane.PinnedTabRow;
        return this.SeparatePinnedTabs && Pinned.IsVisible && this.TranslatePoint(Position, Pinned).Y < Pinned.ActualHeight
            ? Pinned : Pane.NormalTabRow;
    }

    private static MainWindow? FindLocalTabWindow(DetachedTabWindow.Drop Hit)
    {
        if (Hit.Process != Environment.ProcessId) return null;
        return UserWindows().FirstOrDefault(Window => Window.IsVisible && !Window.RestoringWorkspace && !Window.SessionIsEnding
            && Window.Tabs.Count > 0 && new WindowInteropHelper(Window).Handle == Hit.Window);
    }

    private sealed record ReleasedTabMove(TabWindowMove Move, MainWindow Window, DetachedTabWindow.Drop? Target,
        DetachedTabWindow.MoveWindowVisibility? Visibility);

    private async Task<ReleasedTabMove?> TrackTabMoveAsync(ExplorerTab Page, WorkspacePaneView ActiveBeforeDrag,
        TabDragResult Initial, Point GrabPoint, Func<DetachedTabWindow.MoveInput> ReadInput, Func<Task> WaitForInput, IntPtr CaptureOwner,
        Func<DetachedTabWindow.Drop, MainWindow?>? ResolveTabWindow = null)
    {
        ResolveTabWindow ??= FindLocalTabWindow;
        var Move = new TabWindowMove(Page, ActiveBeforeDrag, KeepPointerCapture: true);
        var Released = false;
        DetachedTabWindow.MoveWindowVisibility? Visibility = null;
        try
        {
            var Result = Initial;
            while (true)
            {
                var Window = Page.HostWindow;
                var Drop = Result.Attachment;
                MainWindow? Attached = null;
                if (Result.Bounds is { } Bounds)
                {
                    Window = Move.Detach(Bounds, DeferPage: true);
                    if (PresentationSource.FromVisual(Window) is not HwndSource Source) return null;
                    var Start = Result.Screen;
                    Window.AlignMovingTabGrab(Source.Handle, Start, GrabPoint, Page.IsTabPinned);
                    Visibility = Move.VisibilityFor(Window, Source);
                    if (Result.ButtonDown)
                    {
                        var Followed = await Move.FollowPointerAsync(Window, Source, Visibility,
                            new System.Drawing.Point((int)Start.X, (int)Start.Y), ReadInput, WaitForInput,
                            Point => DetachedTabWindow.FindDrop(Point, Source.Handle), ResolveTabWindow, CaptureOwner);
                        if (Followed is not { } Position) return null;
                        Drop = Position.Drop;
                        Attached = Position.AttachedWindow;
                    }
                }
                else if (Result.ButtonDown && Drop is { } Hit)
                {
                    var DirectPoint = Result.Screen;
                    if (ResolveTabWindow(Hit) is { } Local && Local.CanPreviewIncomingTab
                        && Move.TryAttachAt(Local, Local.PointFromScreen(DirectPoint))) Attached = Local;
                    else
                    {
                        Result = new(Window.TabBoundsAt(DirectPoint, GrabPoint), DirectPoint, true, null);
                        continue;
                    }
                }
                if (Attached is null)
                {
                    Released = true;
                    return new(Move, Window, Drop, Visibility);
                }
                Move.DisposeMovingVisibility(Visibility);
                Visibility = null;
                var Next = await TrackAttached(Attached);
                if (Next is null) return null;
                Result = Next;
            }

            async Task<TabDragResult?> TrackAttached(MainWindow Window)
            {
                var Data = new DataObject();
                var Payload = new TabDragPayload(Window, Page);
                Data.SetData(TabDragFormat, Payload);
                Window.ActiveTabDrag = Payload;
                try
                {
                    return await Window.TrackTabPointerAsync(Page, GrabPoint, Data, new WindowInteropHelper(Window).Handle,
                        Window.ActivePane, ReadInput, WaitForInput);
                }
                finally
                {
                    Window.ActiveTabDrag = null;
                    Window.ClearIncomingTabFeedback();
                }
            }
        }
        catch (Exception Error) when (Error is InvalidOperationException or System.IO.IOException or Win32Exception
            or UnauthorizedAccessException or OperationCanceledException)
        {
            Page.ShowTabTransferError(Error);
            return null;
        }
        finally
        {
            if (!Released)
            {
                try { Move.Finish(Commit: false); }
                finally { Visibility?.Dispose(); }
            }
        }
    }

    private async Task CompleteTabMoveAsync(ExplorerTab Page, ReleasedTabMove Release)
    {
        var (Move, Window, Drop, Visibility) = Release;
        var Commit = false;
        try
        {
            if (Drop is { } Destination
                && FindLocalTabWindow(Destination) is { } Local && !ReferenceEquals(Local, Window)
                && Local.IncomingTabTargetAt(Local.PointFromScreen(new Point(Destination.X, Destination.Y)), AllowDuringTabMove: Move.Visited(Local)) is { } Target)
            {
                Visibility?.SetHidden(true);
                if (Move.DropAt(Local, Target)) { Commit = true; return; }
            }
            if (Drop is { Process: > 0 } Peer && Peer.Process != Environment.ProcessId
                && Page.CanCaptureWorkspaceTab && InstanceWorkspaceService.IsUserInstance(Peer.Process))
            {
                Visibility?.SetHidden(true);
                var Tab = Page.CaptureWorkspaceTab(this);
                if (await TabExchange.TrySendDetachedTabAsync(Peer.Process, Peer.X, Peer.Y, Tab, Peer.Window.ToInt64()))
                {
                    Move.AcceptExternalTransfer();
                    Commit = true;
                    return;
                }
            }
            Move.CompleteDetachedPage(Window);
            // An empty-space drop commits the existing window and its live page.
            Visibility?.SetHidden(false);
            Commit = true;
        }
        catch (Exception Error) when (Error is InvalidOperationException or System.IO.IOException or Win32Exception
            or UnauthorizedAccessException or OperationCanceledException)
        {
            Page.ShowTabTransferError(Error);
        }
        finally
        {
            try { Move.Finish(Commit); }
            finally { Visibility?.Dispose(); }
        }
    }
}

public partial class ExplorerTab
{
    internal void ChangeTabHost(MainWindow Host)
    {
        if (ReferenceEquals(this.HostWindow, Host)) return;
        this.RecycleWatcher?.Dispose();
        this.RecycleWatcher = null;
        this.HostWindow = Host;
    }

    internal void ReconnectRecycleWatcher()
    {
        if (!this.IsRecycleBin || this.RecycleWatcher is not null) return;
        try { this.RecycleWatcher = new ShellFolderWatcher(this.HostWindow, this.RecycleBinViewTarget, this.ScheduleRefresh); }
        catch (Win32Exception) { }
    }
}
