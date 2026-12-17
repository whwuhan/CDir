using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunTabDragSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Tab drag check failed: " + Name);
            Passed.Add(Name);
        }
        var SettingsFile = Path.Combine(AppMain.SmokeRoot!, "TabDrag.json");
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new AppSettings { LastPath = this.CurrentPath, SeparatePinnedTabs = false }));
        MainWindow? Probe = null;
        async Task Open()
        {
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true) { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show();
            await Probe.ActiveTab!.WaitUntilReadyAsync();
            await Probe.WorkspaceRestored;
        }
        FrameworkElement Header(ExplorerTab Page)
        {
            Probe!.UpdateLayout();
            var Item = Probe.Headers.Single(Header => ReferenceEquals(Header.Page, Page));
            var Items = Probe.PinnedHeaders.Contains(Item) ? Probe.PinnedTabHeaders : Probe.TabHeaders;
            return (FrameworkElement)Items.ItemContainerGenerator.ContainerFromItem(Item);
        }
        Button[] Buttons(ExplorerTab Page) => ((Grid)FindVisualChild<Border>(Header(Page))!.Child).Children.OfType<Button>().ToArray();
        Point At(ExplorerTab Page, bool After = false)
        {
            var Container = Header(Page);
            var Row = Probe!.PinnedHeaders.Any(Item => ReferenceEquals(Item.Page, Page)) ? Probe.PinnedTabRow : Probe.NormalTabRow;
            return Container.TranslatePoint(new Point(After ? Container.ActualWidth - 1 : 1, 8), Row);
        }
        DataObject Begin(ExplorerTab Page)
        {
            var Payload = new MainWindow.TabDragPayload(Probe!, Page);
            var Data = new DataObject();
            Data.SetData(MainWindow.TabDragFormat, Payload);
            Probe!.ActiveTabDrag = Payload;
            return Data;
        }
        void Drop(ExplorerTab Page, bool PinnedRow, Point Position, string Expected)
        {
            var Data = Begin(Page);
            try { Check(Probe!.CompleteTabDrop(Data, PinnedRow, Position), "A tab drop changes pin state or order: " + Expected); }
            finally { Probe!.ActiveTabDrag = null; }
            Check(string.Join("", Probe!.Tabs.Select(Page => Page.TabAlias)) == Expected
                && Probe.Headers.Select(Item => Item.Page).SequenceEqual(Probe.Tabs)
                && Probe.PinnedTabDropMarker.Visibility == Visibility.Collapsed && Probe.NormalTabDropMarker.Visibility == Visibility.Collapsed,
                "Rendered and logical tab order agree after drop: " + Expected);
        }
        void Capture(string Name)
        {
            if (AppMain.ScreenshotPath is not { } Output) return;
            Probe!.UpdateLayout();
            var Bitmap = new RenderTargetBitmap((int)Probe.ActualWidth, (int)Probe.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            Bitmap.Render(Probe);
            var Encoder = new PngBitmapEncoder();
            Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
            using var Stream = File.Create(Path.Combine(Path.GetDirectoryName(Output)!, Name + ".png"));
            Encoder.Save(Stream);
        }
        async Task CheckHoverReveal(ScrollViewer Viewer, string Row)
        {
            Viewer.UpdateLayout();
            var Bar = (ScrollBar)Viewer.Template.FindName("PART_HorizontalScrollBar", Viewer);
            var Track = (Track)Bar.Template.FindName("PART_Track", Bar);
            var HitTestVisible = Bar.IsHitTestVisible;
            var RowHeight = Viewer.ActualHeight;
            void Hover(bool Inside) => Bar.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                { RoutedEvent = Inside ? Mouse.MouseEnterEvent : Mouse.MouseLeaveEvent });
            try
            {
                // Exercise routed input without moving or depending on the user's pointer.
                Bar.IsHitTestVisible = false;
                Hover(false);
                Check(Bar.IsVisible && Bar.Orientation == Orientation.Horizontal && Viewer.ScrollableWidth > 0
                    && ScrollBarReveal.GetIsEnabled(Bar) && Track.Opacity == 0,
                    Row + " overflow scrollbar starts hidden with the directory-tree hover policy");
                Hover(true);
                Check(Track.Opacity == 0, Row + " scrollbar does not appear immediately on entry");
                await Task.Delay(35);
                Hover(false);
                await Task.Delay(ScrollBarReveal.HoverDelay + TimeSpan.FromMilliseconds(50));
                Check(Track.Opacity == 0 && !ScrollBarReveal.GetIsRevealed(Bar),
                    Row + " scrollbar stays hidden after a quick crossing cancels the delay");
                Hover(true);
                var Deadline = Environment.TickCount64 + 5000;
                while (Track.Opacity == 0 && Environment.TickCount64 < Deadline) await Task.Delay(20);
                Check(Track.Opacity == 1 && ScrollBarReveal.GetIsRevealed(Bar),
                    Row + " scrollbar appears after sustained hover");
                Capture(Row + "ScrollbarHover");
                Hover(false);
                Check(Track.Opacity == 0, Row + " scrollbar hides when the pointer leaves");
                Track.Thumb!.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                Hover(false);
                Check(Track.Opacity == 1, Row + " scrollbar remains visible while dragged outside its bounds");
                Track.Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Check(Track.Opacity == 0, Row + " scrollbar hides after dragging ends outside");
                Viewer.UpdateLayout();
                Check(Viewer.ActualHeight == RowHeight, Row + " hover visibility preserves tab row height");
                Capture(Row + "ScrollbarHidden");
            }
            finally
            {
                Hover(false);
                Bar.IsHitTestVisible = HitTestVisible;
            }
        }
        try
        {
            await Open();
            var A = Probe!.ActiveTab!; A.SetTabAlias("A");
            var Pointer = Probe.PointToScreen(new Point(120, 100));
            var Dpi = VisualTreeHelper.GetDpi(Probe);
            var NearStrip = Probe.TabBar.TranslatePoint(new Point(100, Probe.TabBar.ActualHeight + 8), Probe);
            var BeyondStrip = Probe.TabBar.TranslatePoint(new Point(100, Probe.TabBar.ActualHeight + 28), Probe);
            Check(new Rect(Probe.RenderSize).Contains(BeyondStrip)
                && !Probe.IsTabDetachPosition(A, NearStrip) && Probe.IsTabDetachPosition(A, BeyondStrip),
                "A lone tab can move its window as soon as it leaves the strip without crossing the window edge");
            Check(Probe.TabStripAt(NearStrip) is null && Probe.TabStripAt(BeyondStrip) is null,
                "The detach margin below the strip does not accept cross-window drops");
            Check(!DetachedTabWindow.MoveWasCanceled(EscapePressed: false, ReleaseSeen: false, ButtonDown: false)
                && DetachedTabWindow.MoveWasCanceled(EscapePressed: false, ReleaseSeen: false, ButtonDown: true)
                && DetachedTabWindow.MoveWasCanceled(EscapePressed: true, ReleaseSeen: true, ButtonDown: false),
                "The native loop requires a physical release and cancels on Escape");
            var Grab = new Point(38, 15);
            var DropBounds = DetachedTabWindow.AtPointer(Pointer, Grab, 48, Probe.RenderSize, Dpi);
            Check(DropBounds.X == (int)Pointer.X - (int)Math.Round(39 * Dpi.DpiScaleX)
                && DropBounds.Y == (int)Pointer.Y - (int)Math.Round(66 * Dpi.DpiScaleY),
                "The detached window keeps the mouse at the original tab grab point");
            var Ticket = Guid.NewGuid();
            var DataTicket = new DataObject();
            DataTicket.SetData(TabExchange.Format, new MemoryStream(Ticket.ToByteArray()), false);
            Check(MainWindow.ReadTabTicket(DataTicket, out var Parsed) && Parsed == Ticket, "The drag contains a single opaque tab ticket");
            Check(!DataTicket.GetDataPresent(MainWindow.TabDragFormat)
                && MainWindow.MatchesLocalTabTicket(new MainWindow.TabDragPayload(Probe, A, Ticket), Parsed)
                && !MainWindow.MatchesLocalTabTicket(new MainWindow.TabDragPayload(Probe, A, Guid.NewGuid()), Parsed),
                "A returning drag identifies its live tab from the same-process ticket without a managed payload");
            var State = new WorkspaceState { Tabs = [A.CaptureWorkspaceTab()],
                Width = Probe.Width, Height = Probe.Height };
            var Sending = TabExchange.SendAsync(Ticket, State);
            using (var Receipt = await TabExchange.ReceiveAsync(Parsed))
            {
                Check(!Sending.IsCompleted && Receipt.State.Tabs.Count == 1, "The source waits for confirmation");
                Check(await Probe.ImportTabAsync(Receipt.State.Tabs.Single()) && Probe.ActiveTab!.TabAlias == "A"
                    && Probe.ActiveTab != A && SamePath(A.TabPath, Probe.ActiveTab.TabPath), "The receiver restores the dragged tab and alias");
                await Receipt.ConfirmAsync();
                Check(await Sending, "Only an acknowledged tab transfer succeeds");
                Probe.CloseTab(Probe.ActiveTab!);
            }
            State.Tabs[0].Sort = nameof(FileEntry.Modified);
            State.Tabs[0].Descending = true;
            State.Tabs[0].Group = nameof(FileEntry.TypeName);
            State.Tabs[0].GroupDescending = true;
            State.Tabs[0].Search = "Example";
            State.Tabs[0].IsPinned = true;
            State.Tabs[0].Settings.AutoFitColumnsOnNavigation = true;
            State.Tabs[0].ColumnWidths[nameof(FileEntry.Name)] = 311;
            var ChildTicket = Guid.NewGuid();
            var Start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            Start.ArgumentList.Add("--smoke-test");
            Start.ArgumentList.Add("--take-tab");
            Start.ArgumentList.Add(ChildTicket.ToString("N"));
            Start.Environment["CDIR_TAB_TEST_PARENT"] = Environment.ProcessId.ToString();
            System.Diagnostics.Process? Peer = null;
            var LaunchThread = 0;
            var UiThread = Environment.CurrentManagedThreadId;
            var Timer = System.Diagnostics.Stopwatch.StartNew();
            var Transfer = TabExchange.SendAsync(ChildTicket, State, () =>
            {
                LaunchThread = Environment.CurrentManagedThreadId;
                return (Peer = System.Diagnostics.Process.Start(Start)!).Id;
            });
            var DispatchTime = Timer.Elapsed.TotalMilliseconds;
            Check(await Transfer && LaunchThread != UiThread,
                "An isolated CDir child restores sorting, grouping, filtering and column widths before acknowledging the tab"
                + $" (dispatch={DispatchTime:F2} ms, child acknowledgement={Timer.Elapsed.TotalMilliseconds:F2} ms)");
            using (Peer) await Peer!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using (var DropServerStop = new CancellationTokenSource())
            {
                var DropServer = TabExchange.ListenForDetachedDropsAsync(async (Handle, X, Y, Tab) =>
                    await Dispatcher.InvokeAsync(() => Handle == 123 && X == 40 && Y == 50 && Tab.Alias == "A"),
                    DropServerStop.Token);
                try
                {
                    Check(await TabExchange.TrySendDetachedTabAsync(Environment.ProcessId, 40, 50, State.Tabs[0], Handle: 123),
                        "The owned cross-process drop pipe includes the exact destination window and acknowledges ownership");
                    Check(!await TabExchange.TrySendDetachedTabAsync(Environment.ProcessId, 0, 0, State.Tabs[0]),
                        "A rejected cross-process drop does not transfer ownership");
                }
                finally
                {
                    DropServerStop.Cancel();
                    await DropServer;
                }
            }
            var Other = Probe.AddTab();
            await Other.WaitUntilReadyAsync();
            Probe.SelectTab(A);
            var Pane = Probe.ActivePane;
            var Body = A.SplitDropBounds(Pane);
            var SplitPoint = new Point(12, Body.Top + Body.Height / 2);
            Check(Probe.SplitDockAt(Pane, SplitPoint) is not null
                && !Probe.IsTabDetachPosition(A, Pane.TranslatePoint(SplitPoint, Probe)),
                "A valid split target keeps the tab attached until it is dropped in the pane");
            var HistoryBeforeMove = A.History.ToArray();
            var InitialEntries = A.Entries;
            var WindowCount = Application.Current.Windows.OfType<MainWindow>().Count();
            var OriginalHandle = new System.Windows.Interop.WindowInteropHelper(Probe).Handle;
            MainWindow? Shell = null;
            try
            {
                for (var Keep = 0; Keep < 2; Keep++)
                {
                    var Drag = new MainWindow.TabWindowMove(A);
                    Shell = Drag.Detach(DropBounds);
                    var Handle = new System.Windows.Interop.WindowInteropHelper(Shell).Handle;
                    Check(Shell != Probe && Shell.IsVisible && Handle != OriginalHandle
                        && Shell.Dispatcher == Probe.Dispatcher && Application.Current.Windows.OfType<MainWindow>().Count() == WindowCount + 1,
                        "Crossing the source window creates one visible window in the same process");
                    Check(!Probe.Tabs.Contains(A) && ReferenceEquals(Shell.ActiveTab, A) && ReferenceEquals(A.HostWindow, Shell)
                        && ReferenceEquals(A.Entries, InitialEntries) && A.History.SequenceEqual(HistoryBeforeMove),
                        "Detaching moves the existing loaded page, directory entries and history");
                    var Bounds = DetachedTabWindow.ReadBounds(Handle);
                    Check(Bounds == DropBounds, "The live window opens at the pointer with the expected bounds");
                    if (Keep == 0)
                    {
                        Drag.Finish(Commit: false);
                        Check(Probe.Tabs.SequenceEqual(new[] { A, Other }) && ReferenceEquals(A.HostWindow, Probe)
                            && ReferenceEquals(Probe.ActiveTab, A) && !Shell.IsVisible,
                            "Escape returns the same tab to its original position and closes the temporary window");
                        continue;
                    }
                    Drag.Finish(Commit: true);
                    Check(Shell.IsVisible && ReferenceEquals(Shell.ActiveTab, A) && Probe.Tabs.SequenceEqual(new[] { Other }),
                        "Keeping a dropped tab preserves the same window and leaves the other tab in the source");
                    var Snapshot = MainWindow.CaptureWindowGroup([Shell, Probe]);
                    var Restored = JsonSerializer.Deserialize<WorkspaceState>(JsonSerializer.Serialize(Snapshot));
                    Check(Restored?.Tabs.Single().Alias == A.TabAlias
                        && Restored?.OtherWindows?.Single().Tabs.Single().Settings.LastPath == Other.TabPath,
                        "Both windows are present in a round trip through the process workspace snapshot");
                    var Merge = new MainWindow.TabWindowMove(A);
                    Check(ReferenceEquals(Merge.Detach(DropBounds), Shell)
                        && Application.Current.Windows.OfType<MainWindow>().Count() == WindowCount + 1,
                        "Dragging a lone tab moves its existing window instead of creating another");
                    var RowPoint = At(Other);
                    var ReturnPoint = Probe.NormalTabRow.TranslatePoint(RowPoint, Probe);
                    var BelowStrip = Probe.NormalTabRow.TranslatePoint(new Point(RowPoint.X, Probe.NormalTabRow.ActualHeight + 6), Probe);
                    Check(!Merge.TryAttachAt(Probe, BelowStrip) && ReferenceEquals(A.HostWindow, Shell) && Shell.IsVisible,
                        "Releasing over the content area keeps the detached tab in its own window");
                    Check(Merge.TryAttachAt(Probe, ReturnPoint), "Releasing on the normal tab row accepts the detached tab");
                    Check(Probe.Tabs.SequenceEqual(new[] { A, Other }) && !Shell.IsVisible && ReferenceEquals(A.HostWindow, Probe),
                        "The returning live tab takes its insertion slot in the receiving strip");
                    Merge.Finish(Commit: false);
                    Check(Shell.IsVisible && ReferenceEquals(Shell.ActiveTab, A) && Probe.Tabs.SequenceEqual(new[] { Other })
                        && new System.Windows.Interop.WindowInteropHelper(Shell).Handle == Handle,
                        "Escape after attachment restores the original one-tab window and the receiving tab order");
                    var Receiver = Probe.ActivePane;
                    var ReceiverBody = Other.SplitDropBounds(Receiver);
                    var Edge = Receiver.TranslatePoint(new Point(12, ReceiverBody.Top + ReceiverBody.Height / 2), Probe);
                    var SplitTarget = Probe.IncomingTabTargetAt(Edge);
                    var SplitMove = new MainWindow.TabWindowMove(A);
                    Check(SplitTarget is { Dock: MainWindow.PaneDock.Left } && SplitMove.DropAt(Probe, SplitTarget)
                        && Probe.Panes.Count == 2 && ReferenceEquals(A.Entries, InitialEntries) && !Shell.IsVisible,
                        "A live tab from another window splits the destination while keeping the original loaded page");
                    SplitMove.Finish(Commit: false);
                    Check(Probe.Panes.Count == 1 && Shell.IsVisible && ReferenceEquals(Shell.ActiveTab, A),
                        "Rolling back a cross-window split restores both windows and removes the empty pane");
                    Probe.UpdateLayout();
                    ReturnPoint = Probe.NormalTabRow.TranslatePoint(At(Other), Probe);
                    var Return = new MainWindow.TabWindowMove(A);
                    Check(Return.TryAttachAt(Probe, ReturnPoint), "The receiving strip accepts the returning tab again");
                    Return.Finish(Commit: true);
                    Check(!Shell.IsVisible && Probe.Tabs.SequenceEqual(new[] { A, Other }) && ReferenceEquals(A.HostWindow, Probe)
                        && ReferenceEquals(A.Entries, InitialEntries), "Merging windows reparents the same tab and closes the empty window");
                }
            }
            finally
            {
                if (Shell?.IsVisible == true && !ReferenceEquals(Shell, Probe)) Shell.RequestExit();
            }
            Probe.CloseTab(Other);
            var Aborted = Guid.NewGuid();
            var Waiting = TabExchange.SendAsync(Aborted, State);
            (await TabExchange.ReceiveAsync(Aborted)).Dispose();
            try { Check(!await Waiting, "A disconnected receiver cannot remove a tab"); }
            catch (IOException) { Check(Probe.Tabs.Contains(A), "Disconnect keeps the original tab"); }
            var B = Probe.AddTab(); await B.WaitUntilReadyAsync(); B.SetTabAlias("B");
            var C = Probe.AddTab(); await C.WaitUntilReadyAsync(); C.SetTabAlias("C");
            var D = Probe.AddTab(); await D.WaitUntilReadyAsync(); D.SetTabAlias("D");
            var E = Probe.AddTab(); await E.WaitUntilReadyAsync(); E.SetTabAlias("E");
            var Active = Probe.ActiveTab;
            var OriginalPaths = Probe.Tabs.ToDictionary(Page => Page, Page => (Page.TabPath, History: Page.History.ToArray()));
            var HeaderButtons = Buttons(A);
            Check(Probe.PrepareTabDrag(FindVisualChild<TextBlock>(HeaderButtons[0])!, 1, new Point(10, 10))
                && !Probe.TryStartTabDrag(new Point(11, 11), true)
                && !Probe.TryStartTabDrag(new Point(80, 10), false)
                && !Probe.TryStartTabDrag(new Point(80, 10), true),
                "A click below the drag threshold or a released button never starts a tab drag");
            Check(!Probe.PrepareTabDrag(HeaderButtons[1], 1, new Point())
                && !Probe.PrepareTabDrag(FindVisualChild<TextBlock>(HeaderButtons[1])!, 1, new Point())
                && !Probe.PrepareTabDrag(HeaderButtons[2], 1, new Point())
                && !Probe.PrepareTabDrag(Probe.NewTabButton, 1, new Point())
                && !Probe.PrepareTabDrag(HeaderButtons[0], 2, new Point()),
                "Pin, Close, New Tab and double-click actions cannot start a drag");
            Check(MainWindow.UseDetachCursor(DragDropEffects.None, true, true)
                && MainWindow.UseDetachCursor(DragDropEffects.Scroll, true, true)
                && !MainWindow.UseDetachCursor(DragDropEffects.None, false, true)
                && !MainWindow.UseDetachCursor(DragDropEffects.None, true, false)
                && !MainWindow.UseDetachCursor(DragDropEffects.Move, true, true),
                "The detach cursor applies to movable tabs beyond the strip with no drop target");
            var StartCount = 0;
            var WindowsBeforeReorder = Application.Current.Windows.OfType<MainWindow>().Count();
            Probe.StartTabDragDrop = (Source, Data, Effects) =>
            {
                StartCount++;
                Check(Application.Current.Windows.OfType<MainWindow>().Count() == WindowsBeforeReorder,
                    "Starting a tab drag inside its window creates no temporary window");
                Check(ReferenceEquals(Source, Probe.TabBar) && Effects == DragDropEffects.Move && Probe.ActiveTabDrag?.Page == A,
                    "Crossing the threshold starts an owned Move session for the pressed tab");
                Check(Probe.UpdateTabDragFeedback((IDataObject)Data, false, At(B)) == DragDropEffects.Move
                    && Probe.NormalTabDropMarker.IsVisible, "An active drag displays its insertion marker");
                return DragDropEffects.None;
            };
            Check(Probe.PrepareTabDrag(HeaderButtons[0], 1, new Point()) && Probe.TryStartTabDrag(new Point(100, 0), true)
                && StartCount == 1 && Probe.ActiveTabDrag is null && !Probe.NormalTabDropMarker.IsVisible
                && Probe.Tabs.SequenceEqual(new[] { A, B, C, D, E }),
                "Cancelling a drag clears feedback and preserves all tab order");
            Probe.SetTabPinned(A, true); Probe.SetTabPinned(B, true); Probe.SetTabPinned(C, true);
            Drop(C, false, At(A), "CABDE");
            Drop(C, false, At(B), "ACBDE");
            Drop(A, false, At(B, After: true), "CBADE");
            Drop(E, false, At(D), "CBAED");
            Drop(D, false, At(E), "CBADE");
            Drop(B, false, new Point(Probe.NormalTabRow.ActualWidth - 4, 8), "CABDE");
            Drop(E, false, new Point(1, 8), "CABED");
            Check(Probe.Tabs.Take(3).All(Page => Page.IsTabPinned) && Probe.Tabs.Skip(3).All(Page => !Page.IsTabPinned),
                "Single-row reordering preserves the pinned and ordinary groups");
            var Stale = Begin(A); Probe.ActiveTabDrag = null;
            var Forged = new DataObject();
            var Token = new MainWindow.TabDragPayload(Probe, A); Probe.ActiveTabDrag = Token;
            Forged.SetData(MainWindow.TabDragFormat, new MainWindow.TabDragPayload(Probe, A));
            Check(!Probe.CompleteTabDrop(Stale, false, At(C)) && !Probe.CompleteTabDrop(Forged, false, At(C))
                && !Probe.CompleteTabDrop(new DataObject(DataFormats.FileDrop, new[] { this.CurrentPath }), false, At(C)),
                "Stale sessions, forged tokens and filesystem drops cannot reorder tabs");
            var Foreign = new DataObject();
            var ForeignToken = new MainWindow.TabDragPayload(this.HostWindow, this);
            Foreign.SetData(MainWindow.TabDragFormat, ForeignToken); Probe.ActiveTabDrag = ForeignToken;
            Check(!Probe.CompleteTabDrop(Foreign, false, At(C)), "A tab from another window cannot change this window's order");
            Probe.ActiveTabDrag = null;
            foreach (var Page in Probe.Tabs) Page.Settings.SeparatePinnedTabs = true;
            Probe.UpdatePinnedTabLayout(true);
            Check(ReferenceEquals(Probe.TabStripAt(Probe.PinnedTabRow.TranslatePoint(At(C), Probe)), Probe.ActivePane)
                && ReferenceEquals(Probe.TabStripAt(Probe.NormalTabRow.TranslatePoint(At(E), Probe)), Probe.ActivePane),
                "Both pinned and ordinary rows accept cross-window drops");
            Probe.ShowIncomingTabFeedback(Probe.IncomingTabTargetAt(Probe.PinnedTabRow.TranslatePoint(At(C), Probe)), Pinned: false);
            Check(Probe.PinnedTabDropMarker.IsVisible && !Probe.NormalTabDropMarker.IsVisible,
                "Dragging in from another window highlights the pinned insertion point");
            Probe.ShowIncomingTabFeedback(Probe.IncomingTabTargetAt(Probe.NormalTabRow.TranslatePoint(At(E), Probe)), Pinned: true);
            Check(!Probe.PinnedTabDropMarker.IsVisible && Probe.NormalTabDropMarker.IsVisible,
                "Moving to the ordinary row replaces the pinned insertion highlight");
            Probe.ShowIncomingTabFeedback(null, Pinned: false);
            Drop(B, true, At(C), "BCAED");
            Drop(D, false, At(E), "BCADE");
            Drop(D, true, At(C), "BDCAE");
            Check(D.IsTabPinned, "Dropping an ordinary tab into the pinned row pins it at the insertion point");
            Drop(C, false, At(E, After: true), "BDAEC");
            Check(!C.IsTabPinned, "Dropping a pinned tab into the ordinary row unpins it at the insertion point");
            Check(ReferenceEquals(Probe.ActiveTab, Active) && OriginalPaths.All(Pair => Pair.Key.TabPath == Pair.Value.TabPath
                && Pair.Key.History.SequenceEqual(Pair.Value.History)), "Dragging preserves the active workspace, every folder and navigation history");
            var Feedback = Begin(C);
            Check(Probe.UpdateTabDragFeedback(Feedback, true, At(D)) == DragDropEffects.Move && Probe.PinnedTabDropMarker.IsVisible,
                "A cross-row drop shows its destination before changing any state");
            Capture("TabDragInsertion");
            Probe.ActiveTabDrag = null;
            Probe.CompleteTabDrop(new DataObject(), true, new Point());
            Capture("TabDragBothRows");
            Check(Probe.PersistWorkspaceNow(), "The dragged tab order is saved while the window remains open");
            Probe.RequestExit(); Probe = null;
            await Open();
            Check(string.Join("", Probe!.Tabs.Select(Page => Page.TabAlias)) == "BDAEC"
                && Probe.Tabs.Select(Page => Page.IsTabPinned).SequenceEqual(new[] { true, true, true, false, false })
                && Probe.ActiveTab!.TabAlias == "E" && Probe.PinnedHeaders.Count == 3 && Probe.VisibleHeaders.Count == 2,
                "Reopening restores both reordered groups, pin states and the active tab");
            foreach (var Page in Probe.Tabs.Where(Page => Page.IsTabPinned).ToArray())
            {
                var Data = Begin(Page);
                Check(Probe.CompleteTabDrop(Data, false, new Point(Probe.NormalTabRow.ActualWidth - 4, 8)), "A pinned tab can be dragged into the ordinary row");
                Probe.ActiveTabDrag = null;
            }
            Check(Probe.PinnedTabRow.Visibility == Visibility.Collapsed && Probe.VisibleHeaders.Count == 5,
                "Dragging the last pinned tab out collapses its row");
            var MissingRowData = Begin(Probe.ActiveTab!);
            Check(Probe.UpdateTabDragFeedback(MissingRowData, true, new Point()) == DragDropEffects.None,
                "The hidden pinned row is not a drop target until a tab is pinned");
            Probe.ActiveTabDrag = null;
            Probe.Width = Probe.MinWidth;
            foreach (var Page in Probe.Tabs) Page.SetTabAlias("A long tab caption for drag overflow " + Probe.Tabs.IndexOf(Page));
            Probe.UpdatePinnedTabLayout(false);
            Probe.SelectTab(Probe.Tabs.Last());
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            await CheckHoverReveal(Probe.TabScroll, "OrdinaryTabs");
            var Offset = Probe.TabScroll.HorizontalOffset;
            var Overflow = Begin(Probe.Tabs.Last());
            Check(Offset > 0 && Probe.UpdateTabDragFeedback(Overflow, false, new Point(1, 8)) == DragDropEffects.Move
                && Probe.TabScroll.HorizontalOffset < Offset, "Dragging near an overflowing ordinary row's edge scrolls it");
            Probe.ActiveTabDrag = null;
            foreach (var Page in Probe.Tabs.ToArray()) Probe.SetTabPinned(Page, true);
            Probe.UpdatePinnedTabLayout(true);
            Probe.SelectTab(Probe.Tabs.Last());
            await Task.Delay(60);
            Probe.UpdateLayout();
            await CheckHoverReveal(Probe.PinnedTabScroll, "PinnedTabs");
            Offset = Probe.PinnedTabScroll.HorizontalOffset;
            Overflow = Begin(Probe.Tabs.Last());
            Check(Offset > 0 && Probe.UpdateTabDragFeedback(Overflow, true, new Point(1, 8)) == DragDropEffects.Move
                && Probe.PinnedTabScroll.HorizontalOffset < Offset, "Dragging near an overflowing pinned row's edge scrolls it");
            Probe.ActiveTabDrag = null;
        }
        finally { if (Probe is not null) { Probe.ActiveTabDrag = null; Probe.RequestExit(); } }
    }
}
