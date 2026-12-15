using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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

        internal void AttachAt(MainWindow Window, Point Position)
        {
            var Strip = Window.TabStripAt(Position);
            var Pane = Strip ?? Window.SplitTargetAt(Position) ?? Window.ActivePane;
            var Pinned = Strip is not null && Window.SeparatePinnedTabs
                ? Window.TabRowAt(Pane, Position) == Pane.PinnedTabRow : this.Page.IsTabPinned;
            var Row = Window.SeparatePinnedTabs && Pinned ? Pane.PinnedTabRow : Pane.NormalTabRow;
            var Items = Window.SeparatePinnedTabs && Pinned ? Pane.PinnedTabHeaders : Pane.TabHeaders;
            var Tabs = Window.PaneTabs(Pane);
            var Local = Window.TranslatePoint(Position, Row);
            var Index = Window.IncomingTabIndex(Tabs, Row, Items, Pinned, Strip is not null ? Local.X : double.PositiveInfinity);
            this.Attach(Window, Pane, Index, Pinned);
        }

        internal void AcceptExternalTransfer()
        {
            this.Page.HostWindow.RemoveTab(this.Page, Dispose: true, KeepEmptyPane: true);
        }

        internal void Finish(bool Commit)
        {
            if (this.Finished) return;
            this.Finished = true;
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
            if (new Rect(0, -TabStripMargin, Bar.ActualWidth, Bar.ActualHeight + 2 * TabStripMargin).Contains(Local))
                return Pane;
        }
        return null;
    }

    private Border TabRowAt(WorkspacePaneView Pane, Point Position)
    {
        var Pinned = Pane.PinnedTabRow;
        return this.SeparatePinnedTabs && Pinned.IsVisible && this.TranslatePoint(Position, Pinned).Y < Pinned.ActualHeight
            ? Pinned : Pane.NormalTabRow;
    }

    private int IncomingTabIndex(ExplorerTab[] Tabs, Border Row, ItemsControl Items, bool Pinned, double X)
    {
        var Group = Tabs.Where(Tab => Tab.IsTabPinned == Pinned).ToArray();
        foreach (var Tab in Group)
        {
            var Header = this.Headers.Single(Item => ReferenceEquals(Item.Page, Tab));
            if (Items.ItemContainerGenerator.ContainerFromItem(Header) is FrameworkElement Container
                && X < Container.TranslatePoint(new Point(), Row).X + Container.ActualWidth / 2)
                return this.Tabs.IndexOf(Tab);
        }
        if (Group.LastOrDefault() is { } Last) return this.Tabs.IndexOf(Last) + 1;
        if (Tabs.Length == 0) return this.Tabs.Count;
        return Pinned ? this.Tabs.IndexOf(Tabs[0]) : this.Tabs.IndexOf(Tabs[^1]) + 1;
    }

    private static MainWindow? FindLocalTabWindow(DetachedTabWindow.Drop Hit)
    {
        if (Hit.Process != Environment.ProcessId) return null;
        return UserWindows().FirstOrDefault(Window => Window.IsVisible && !Window.RestoringWorkspace && !Window.SessionIsEnding
            && Window.Tabs.Count > 0 && new WindowInteropHelper(Window).Handle == Hit.Window);
    }

    private async Task<TabDragResult> TrackAttachedTabAsync(ExplorerTab Page, Point Grab)
    {
        var Completion = new TaskCompletionSource<TabDragResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var Payload = new TabDragPayload(this, Page);
        var Data = new DataObject(TabDragFormat, Payload);
        this.ActiveTabDrag = Payload;
        var Handle = new WindowInteropHelper(this).Handle;
        var Captured = false;

        void Update(Point Position, bool Released)
        {
            if (Completion.Task.IsCompleted) return;
            var Screen = this.PointToScreen(Position);
            if (this.IsTabDetachPosition(Page, Position) && this.CanSendTab(Page))
            {
                if (DetachedTabWindow.FindDrop(new System.Drawing.Point((int)Screen.X, (int)Screen.Y)) is { } Hit
                    && Hit.Window != Handle && FindLocalTabWindow(Hit) is { } Local
                    && Local.TabStripAt(Local.PointFromScreen(Screen)) is not null)
                    Completion.TrySetResult(new(Attachment: Hit with { Hover = !Released }));
                else Completion.TrySetResult(new(this.TabBoundsAt(Screen, Grab), TakeOver: !Released));
                return;
            }
            if (this.TabStripAt(Position) is { } Pane)
            {
                this.ActivatePane(Pane);
                var Row = this.TabRowAt(Pane, Position);
                var Local = this.TranslatePoint(Position, Row);
                var Pinned = ReferenceEquals(Row, Pane.PinnedTabRow);
                if (Released) this.CompleteTabDrop(Data, Pinned, Local);
                else this.UpdateTabDragFeedback(Data, Pinned, Local, EnsureLayout: false);
            }
            else if (this.SplitTargetAt(Position) is { } Split)
            {
                var Local = this.TranslatePoint(Position, Split);
                if (Released) this.CompleteSplitDrop(Data, Split, Local);
                else this.UpdateSplitFeedback(Data, Split, Local);
            }
            if (Released) Completion.TrySetResult(new());
        }
        void Moved(object Sender, MouseEventArgs E)
        {
            Update(E.GetPosition(this), !DetachedTabWindow.IsLeftButtonDown);
            E.Handled = true;
        }
        void Released(object Sender, MouseButtonEventArgs E)
        {
            if (E.ChangedButton != MouseButton.Left) return;
            Update(E.GetPosition(this), Released: true);
            E.Handled = true;
        }
        void Lost(object Sender, MouseEventArgs E)
        {
            if (Captured && ReferenceEquals(E.OriginalSource, this))
            {
                if (DetachedTabWindow.IsLeftButtonDown) Completion.TrySetResult(new(Canceled: true));
                else Update(E.GetPosition(this), Released: true);
            }
        }
        void KeyPressed(object Sender, KeyEventArgs E)
        {
            if (E.Key != Key.Escape) return;
            Completion.TrySetResult(new(Canceled: true));
            E.Handled = true;
        }
        void ClosedWindow(object? Sender, EventArgs E) => Completion.TrySetResult(new(Canceled: true));

        this.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(Moved), true);
        this.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(Released), true);
        this.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(Lost), true);
        this.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(KeyPressed), true);
        this.Closed += ClosedWindow;
        try
        {
            this.Activate();
            Page.RestoreTabFocus();
            if (!DetachedTabWindow.IsLeftButtonDown) return new();
            Captured = Mouse.Capture(this, CaptureMode.Element);
            if (!Captured) return new(); // The already attached page can stay in this tab strip.
            if (!DetachedTabWindow.IsLeftButtonDown) Update(Mouse.GetPosition(this), Released: true);
            return await Completion.Task;
        }
        finally
        {
            this.RemoveHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(Moved));
            this.RemoveHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(Released));
            this.RemoveHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(Lost));
            this.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(KeyPressed));
            this.Closed -= ClosedWindow;
            if (ReferenceEquals(Mouse.Captured, this)) Mouse.Capture(null);
            this.ActiveTabDrag = null;
            this.ClearTabDropFeedback();
            this.ClearSplitFeedback();
        }
    }

    private async void MoveTabBetweenWindows(ExplorerTab Page, Point Grab, TabDragResult Result)
    {
        var Move = new TabWindowMove(Page);
        var Commit = false;
        try
        {
            while (Result.Bounds is not null || Result.Attachment is not null)
            {
                var Window = Page.HostWindow;
                var Drop = Result.Attachment;
                if (Result.Bounds is { } Bounds)
                {
                    Window = Move.Detach(Bounds);
                    if (!Result.TakeOver) break;
                    var Targets = UserWindows().Where(Target => !ReferenceEquals(Target, Window) && Target.IsVisible
                        && !Target.RestoringWorkspace && !Target.SessionIsEnding).ToArray();
                    var Strips = Targets.SelectMany(Target => Target.Panes.Where(Pane => Pane.TabBar.IsVisible).Select(Pane =>
                    {
                        var Bar = Pane.TabBar;
                        var Area = new Rect(Bar.PointToScreen(new Point()), Bar.PointToScreen(new Point(Bar.ActualWidth, Bar.ActualHeight)));
                        Area.Inflate(0, TabStripMargin * VisualTreeHelper.GetDpi(Bar).DpiScaleY);
                        return Area;
                    })).ToArray();
                    Drop = DetachedTabWindow.RunNativeMove(Window, Point => Strips.Any(Area => Area.Contains(new Point(Point.X, Point.Y))),
                        Hit => FindLocalTabWindow(Hit) is { } Target && Target.TabStripAt(Target.PointFromScreen(new Point(Hit.X, Hit.Y))) is not null);
                    if (Drop is null) return;
                }
                if (Drop is not { } Destination) break;
                if (FindLocalTabWindow(Destination) is { } Local && !ReferenceEquals(Local, Window))
                {
                    Move.AttachAt(Local, Local.PointFromScreen(new Point(Destination.X, Destination.Y)));
                    if (Destination.Hover && DetachedTabWindow.IsLeftButtonDown)
                    {
                        Result = await Local.TrackAttachedTabAsync(Page, Grab);
                        if (Result.Canceled) return;
                        continue;
                    }
                }
                else if (Destination.Process > 0 && Destination.Process != Environment.ProcessId
                    && InstanceWorkspaceService.IsUserInstance(Destination.Process)
                    && await TabExchange.TryMergeDetachedTabAsync(Destination.Process, Destination.X, Destination.Y,
                        Window.CaptureTabForTransfer(Page)))
                    Move.AcceptExternalTransfer();
                break;
            }
            Commit = true;
        }
        catch (Exception Error) when (Error is InvalidOperationException or System.IO.IOException or Win32Exception)
        {
            Page.ShowTabTransferError(Error);
        }
        finally { Move.Finish(Commit); }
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
