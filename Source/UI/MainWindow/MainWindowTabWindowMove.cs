using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    // One transaction follows the live tab through tab strips and the native
    // window move. Keep the origin pane available until Escape can no longer
    // return the tab to its original position.
    internal sealed class TabWindowMove
    {
        private readonly ExplorerTab Page;
        private readonly MainWindow Origin;
        private readonly WorkspacePaneView OriginPane;
        private readonly int OriginIndex;
        private readonly bool OriginPinned;
        private readonly ExplorerTab? OriginSelection;
        private readonly Dictionary<MainWindow, (WindowState State, Rect NormalBounds, TabWindowBounds? Bounds)> MovedWindows = [];
        private readonly HashSet<MainWindow> Windows = [];
        private readonly HashSet<MainWindow> NewWindows = [];
        private bool Finished;
        private bool SentToAnotherProcess;
        private bool ReleasedWindow;

        internal TabWindowMove(ExplorerTab Page)
        {
            this.Page = Page;
            this.Origin = Page.HostWindow;
            this.OriginPane = this.Origin.PaneFor(Page);
            this.OriginIndex = this.Origin.Tabs.IndexOf(Page);
            this.OriginPinned = Page.IsTabPinned;
            this.OriginSelection = this.Origin.ActiveTab;
            this.Visit(this.Origin);
        }

        private void Visit(MainWindow Window)
        {
            if (this.Windows.Add(Window)) Window.TabWindowDragActive = true;
        }

        internal MainWindow Detach(TabWindowBounds Bounds)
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
                ShowActivated = !AppMain.SmokeTest,
                ShowInTaskbar = !AppMain.SmokeTest
            };
            this.NewWindows.Add(Window);
            this.Visit(Window);
            this.Attach(Window, Window.ActivePane);
            Window.SourceInitialized += (_, _) => DetachedTabWindow.ApplyBounds(new WindowInteropHelper(Window).Handle, Bounds);
            Window.Show();
            DetachedTabWindow.ApplyBounds(new WindowInteropHelper(Window).Handle, Bounds);
            this.Page.ReconnectRecycleWatcher();
            return Window;
        }

        internal void Attach(MainWindow Window, WorkspacePaneView Pane, int? Index = null, bool? Pinned = null)
        {
            var Source = this.Page.HostWindow;
            if (ReferenceEquals(Source, Window) && Index is null) return;
            this.Visit(Window);
            var Header = Source.Headers.Single(Item => ReferenceEquals(Item.Page, this.Page));
            this.Page.SetTabSelected(false);
            Source.RemoveTab(this.Page, Dispose: false, KeepEmptyPane: true);
            this.Page.ChangeTabHost(Window);
            if (Pinned is { } Pin && Pin != this.Page.IsTabPinned) this.Page.SetTabPinned(Pin);
            Window.AttachTab(this.Page, InsertAt: Index, Destination: Pane, Header: Header);
            if (Window.IsLoaded) this.Page.ReconnectRecycleWatcher();
            if (Source.Tabs.Count != 0) return;
            if (this.NewWindows.Remove(Source))
            {
                this.Windows.Remove(Source);
                this.MovedWindows.Remove(Source);
                Source.Close();
            }
            else if (Source.IsVisible) Source.Hide();
        }

        internal bool TryAttachAt(MainWindow Window, Point Position)
        {
            if (Window.TabStripAt(Position) is not { } Pane) return false;
            var (Index, Pinned, _) = Window.IncomingTabPlacement(Pane, Position, this.Page.IsTabPinned);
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

        internal bool CreatedWindow(MainWindow Window) => this.NewWindows.Contains(Window);

        internal void KeepReleasedWindow() => this.ReleasedWindow = true;

        internal void AcceptExternalTransfer()
        {
            this.SentToAnotherProcess = true;
            this.Page.HostWindow.RemoveTab(this.Page, Dispose: true, KeepEmptyPane: true);
        }

        internal void Finish(bool Commit)
        {
            if (this.Finished) return;
            this.Finished = true;
            Commit |= this.ReleasedWindow;
            if (!Commit && !this.Origin.WorkspaceClosed)
            {
                this.Page.SetTabPinned(this.OriginPinned);
                this.Attach(this.Origin, this.OriginPane, this.OriginIndex);
                if (!this.Origin.IsVisible) this.Origin.Show();
                if (this.OriginSelection is not null) this.Origin.SelectTab(this.OriginSelection);
            }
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
                if (this.NewWindows.Contains(Window) && !AppMain.SmokeTest) Window.StartDetachedWindowPersistence();
            }
            if (this.SentToAnotherProcess)
            {
                if (!this.Origin.WorkspaceClosed) this.Origin.PersistWorkspaceNow();
                return;
            }
            var Final = this.Page.HostWindow;
            if (Final.WorkspaceClosed) Final = UserWindows().FirstOrDefault() ?? Final;
            if (Final.WorkspaceClosed) return;
            if (!Final.IsVisible) Final.Show();
            if (!AppMain.SmokeTest) Final.Activate();
            Final.ActiveTab?.RestoreTabFocus();
            // Let Windows paint the final surface before taking a workspace snapshot.
            Final.Dispatcher.BeginInvoke(() => Final.PersistWorkspaceNow(), System.Windows.Threading.DispatcherPriority.Background);
        }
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

    private async void MoveTabBetweenWindows(ExplorerTab Page, TabDragResult Result)
    {
        var Move = new TabWindowMove(Page);
        var Commit = false;
        DetachedTabWindow.MoveWindowVisibility? Visibility = null;
        try
        {
            var Window = Page.HostWindow;
            var Drop = Result.Attachment;
            if (Result.Bounds is { } Bounds)
            {
                Window = Move.Detach(Bounds);
                if (Result.MoveFrom is { } Start)
                {
                    if (PresentationSource.FromVisual(Window) is not HwndSource Source) return;
                    Visibility = new DetachedTabWindow.MoveWindowVisibility(Source);
                    Drop = DetachedTabWindow.RunNativeMove(Window, Source, Visibility, DetachedTabWindow.PreviewHeader.FromTab(Page),
                        new System.Drawing.Point((int)Start.X, (int)Start.Y));
                    if (Drop is null) return;
                }
            }
            if (Drop is { } Destination
                && FindLocalTabWindow(Destination) is { } Local && !ReferenceEquals(Local, Window)
                && Local.IncomingTabTargetAt(Local.PointFromScreen(new Point(Destination.X, Destination.Y)), AllowDuringTabMove: ReferenceEquals(Local, this)) is { } Target
                && Move.DropAt(Local, Target))
            {
                Commit = true;
                return;
            }
            // A mouse release finishes the move. Transferring ownership is
            // optional; keep the live window if opening or merging fails.
            if (Result.Bounds is not null) Move.KeepReleasedWindow();
            if (Drop is { Process: > 0 } Peer && Peer.Process != Environment.ProcessId
                && InstanceWorkspaceService.IsUserInstance(Peer.Process))
            {
                var Tab = Page.CaptureWorkspaceTab(this);
                if (await TabExchange.TrySendDetachedTabAsync(Peer.Process, Peer.X, Peer.Y, Tab, Peer.Window.ToInt64()))
                    Move.AcceptExternalTransfer();
                return;
            }
            if (Move.CreatedWindow(Window))
            {
                var State = this.CaptureTabForTransfer(Page);
                var Placement = Window.CapturePersistenceBounds();
                State.Left = Placement.Left; State.Top = Placement.Top;
                State.Width = Placement.Width; State.Height = Placement.Height;
                if (await TabExchange.OpenWindowAsync(State)) Move.AcceptExternalTransfer();
            }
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
