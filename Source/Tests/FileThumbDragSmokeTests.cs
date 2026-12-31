using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Controls;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunFileThumbDragChecksAsync(List<string> Passed)
    {
        const int FileCount = 50000;
        var Initial = this.CurrentPath;
        var Folder = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Large thumb drag")).FullName;
        AppMain.RecordSmokeProgress("File thumb: creating 50,000 owned file entries");
        await Task.Run(() =>
        {
            const int FolderCount = 512;
            for (var Index = 0; Index < FolderCount; Index++)
                Directory.CreateDirectory(Path.Combine(Folder, $"Folder {Index:00000}"));
            for (var Index = FolderCount; Index < FileCount; Index++)
                File.WriteAllBytes(Path.Combine(Folder, $"Item {Index:00000}.txt"), []);
        });

        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("File thumb check failed: " + Name);
            Passed.Add(Name);
            AppMain.RecordSmokeProgress("File thumb: " + Name);
        }

        var OriginalMode = this.Settings.FileView;
        try
        {
            Check(await this.NavigateAsync(Folder, RecordHistory: false, SyncNavigationTree: false), "The 50,000-file directory opened");
            this.ChangeFileView(Models.FileViewMode.Details, FocusPanel: false, SaveImmediately: false);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var Grid = this.FileGrid;
            var Viewer = FindVisualChild<ScrollViewer>(Grid)!;
            var Viewport = FindVisualChild<ScrollContentPresenter>(Viewer)!;
            var Rows = FindVisualChild<FileListRowsPresenter>(Grid)!;
            var Bar = (ScrollBar)Viewer.Template.FindName("PART_VerticalScrollBar", Viewer);
            var Thumb = FindVisualChild<Track>(Bar)!.Thumb!;
            Check(Grid.Items.Count == FileCount && Math.Abs(Viewer.ScrollableHeight - (FileCount - 1)) < .01,
                "All 50,000 files are available in the thumb range");

            var OriginalView = this.View;
            Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            Check(this.FileThumbScroll is not null, "The scrollbar holds pending file batches while the live list scrolls");
            Check((bool)Grid.GetValue(ShellIcon.DeferPathRequestsProperty),
                "A cold viewport defers per-path shell icon requests during fast thumb movement");

            void Send(double Offset) => ScrollBar.ScrollToVerticalOffsetCommand.Execute(Offset, Bar);
            var Frames = new List<double>();
            var Seen = new HashSet<double>();
            var Recycled = new List<(int Deferred, int Reused)>();
            var Clock = Stopwatch.StartNew();
            var LastFrame = TimeSpan.MinValue;
            double LastRender = 0;
            var Sent = 0;
            const double Final = 38921.375;
            void Sample(object? Sender, EventArgs E)
            {
                if (E is not RenderingEventArgs Render || Render.RenderingTime == LastFrame) return;
                LastFrame = Render.RenderingTime;
                var Offset = Viewer.VerticalOffset;
                if (Grid.ItemContainerGenerator.ContainerFromIndex((int)Offset) is DataGridRow)
                    Seen.Add(Offset);
                var Now = Clock.Elapsed.TotalMilliseconds;
                if (LastRender > 0) Frames.Add(Now - LastRender);
                LastRender = Now;
            }
            CompositionTarget.Rendering += Sample;
            var Trace = new ScrollDragTrace(Dispatcher, () =>
                Grid.ItemContainerGenerator.ContainerFromIndex((int)Viewer.VerticalOffset) is DataGridRow
                    ? Viewer.VerticalOffset : null);
            var Timer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(9) };
            Timer.Tick += (_, _) =>
            {
                var Sweep = (Clock.Elapsed.TotalMilliseconds % 450) / 225;
                var Offset = 150 + (Sweep <= 1 ? Sweep : 2 - Sweep) * (FileCount - 400);
                Trace.Command(Offset);
                Send(Offset);
                Sent++;
            };
            try
            {
                Rows.LayoutSample = Trace.Layout;
                Rows.RecycleSample = (Deferred, Reused) => Recycled.Add((Deferred, Reused));
                Timer.Start();
                await Task.Delay(2300);
            }
            finally
            {
                Timer.Stop();
                Rows.LayoutSample = null;
                Rows.RecycleSample = null;
                Trace.Dispose();
                CompositionTarget.Rendering -= Sample;
            }

            Send(Final);
            var FinalDeadline = Environment.TickCount64 + 2000;
            while ((Math.Abs(Viewer.VerticalOffset - Final) >= .01
                || Grid.ItemContainerGenerator.ContainerFromIndex((int)Final) is null)
                && Environment.TickCount64 < FinalDeadline)
                await Task.Delay(15);
            var HeldRow = Grid.ItemContainerGenerator.ContainerFromIndex((int)Final) as DataGridRow;
            Check(HeldRow is not null && Math.Abs(Viewer.VerticalOffset - Final) < .01 && this.FileThumbScroll is not null,
                "The original DataGrid draws the destination row while the thumb is still held");
            var GridPeer = (DataGridAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(Grid);
            Check(GridPeer.GetPattern(PatternInterface.Grid) is IGridProvider { RowCount: FileCount }
                && GridPeer.GetPattern(PatternInterface.ItemContainer) is IItemContainerProvider Items
                && Items.FindItemByProperty(null, 0, null) is not null,
                "Native accessible grid and virtual item queries remain available during dragging");
            Check(VirtualizingPanel.GetVirtualizationMode(Grid) == VirtualizationMode.Recycling
                && VirtualizingPanel.GetCacheLength(Grid) == new VirtualizationCacheLength(0),
                "A cross-screen thumb jump recycles the viewport without building offscreen pages");
            var HeldY = HeldRow!.TranslatePoint(new Point(), Viewport).Y;
            var HeldEntry = (Models.FileEntry)HeldRow.Item;
            var NameColumn = Grid.Columns.Single(Column => Column.SortMemberPath == nameof(Models.FileEntry.Name));
            TextBlock? ReadName(DataGridRow Row) => NameColumn.GetCellContent(Row) is { } Cell ? FindVisualChild<TextBlock>(Cell) : null;
            var HeldName = ReadName(HeldRow);
            var First = (int)Final;
            var End = Math.Min(FileCount, (int)Math.Ceiling(Final + Viewer.ViewportHeight));
            string[] IncorrectNames() => Enumerable.Range(First, End - First).Select(Index =>
            {
                var Row = Grid.ItemContainerGenerator.ContainerFromIndex(Index) as DataGridRow;
                var Entry = (Models.FileEntry)Grid.Items[Index];
                var Actual = Row is null ? null : ReadName(Row)?.Text;
                return ReferenceEquals(Row?.Item, Entry) && Actual == Entry.Name ? null : $"{Index}={Actual ?? "<unrealized>"}";
            }).OfType<string>().ToArray();
            var Incorrect = IncorrectNames();
            var Release = this.FileThumbScroll!.Completion.Task;
            Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await Release.WaitAsync(TimeSpan.FromSeconds(3));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(!(bool)Grid.GetValue(ShellIcon.DeferPathRequestsProperty),
                "Releasing the thumb resumes shell icon requests for settled rows");
            var EndRow = Grid.ItemContainerGenerator.ContainerFromIndex((int)Final) as DataGridRow;
            Check(ReferenceEquals(EndRow, HeldRow) && ReferenceEquals(OriginalView, this.View)
                && Math.Abs(Viewer.VerticalOffset - Final) < .01
                && Math.Abs(EndRow!.TranslatePoint(new Point(), Viewport).Y - HeldY) <= .5 && HeldName?.Text == HeldEntry.Name,
                "Release keeps the same DataGrid row at the same position without replacing the view");
            var Sorted = Frames.Order().ToArray();
            var P95 = Sorted.Length == 0 ? 0 : Sorted[(int)Math.Ceiling(Sorted.Length * .95) - 1];
            if (AppMain.ScreenshotPath is { } Output)
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Output)!, "FileThumbDrag.json"), JsonSerializer.Serialize(new
                {
                    files = FileCount, positions_sent = Sent, drawn_offsets = Seen.Count, frame_intervals_ms = Frames,
                    native_measure_ms = Trace.Slices.Where(Slice => Slice.Stage == "file measure").Select(Slice => Slice.WallMs),
                    cell_disconnects_deferred = Recycled.Sum(Sample => Sample.Deferred),
                    cell_disconnects_avoided = Recycled.Sum(Sample => Sample.Reused),
                    p95_ms = P95, max_ms = Sorted.LastOrDefault(),
                    commands = Trace.Commands, drawn_frames = Trace.Frames, stages = Trace.Slices.OrderBy(Slice => Slice.StartMs),
                    expected_offset = Final, actual_offset = Viewer.VerticalOffset
                }, new JsonSerializerOptions { WriteIndented = true }));
            Check(Sent > 2 && Seen.Count > 2, "The original DataGrid follows continuous bidirectional thumb positions");
            Check(Incorrect.Length == 0,
                $"Every visible recycled row shows its destination filename while the thumb is held ({string.Join(", ", Incorrect)}; viewport={Viewer.ViewportHeight:0.###})");
            Check(IncorrectNames().Length == 0, "Every visible filename and the partially visible last row survive release");
            Check(Recycled.Sum(Sample => Sample.Reused) > FileCount / 100,
                "Continuous thumb jumps reuse hundreds of native rows without disconnecting their cells first");
            await this.TraceTreeThumbDragAsync(FileCount, Folder);

            // Feed the real directory iterator again while the thumb is held.
            // The added names sort before the held file and exercise its anchor.
            this.StopWatchingFolder();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            this.RefreshTimer.Stop();
            const int AddedCount = 5000;
            await Task.Run(() =>
            {
                for (var Index = 0; Index < AddedCount; Index++)
                    File.WriteAllBytes(Path.Combine(Folder, $"Added {Index:0000}.txt"), []);
            });
            var BoundRows = this.Entries as ObservableCollection<Models.FileEntry>
                ?? throw new InvalidOperationException("The directory view does not have a live source.");
            var ReadAhead = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var Cancellation = new CancellationTokenSource();
            IEnumerable<Models.FileEntry> EnumerateAdded()
            {
                var Count = 0;
                foreach (var Entry in this.Files.EnumerateEntries(Folder, ShowHidden: false, Cancellation.Token))
                {
                    if (!Entry.Name.StartsWith("Added ", StringComparison.Ordinal)) continue;
                    Count++;
                    yield return Entry;
                }
                ReadAhead.TrySetResult(Count);
            }
            using var Reader = EnumerateAdded().GetEnumerator();
            Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            const double HeldOffset = 1750.5;
            Send(HeldOffset);
            var HeldItem = Grid.Items[(int)HeldOffset];
            var Stream = this.PopulateFolderAsync(BoundRows, Reader, this.NavigationVersion, Cancellation.Token);
            try
            {
                var ReadCount = await ReadAhead.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                Check(ReadCount == AddedCount && Grid.Items.Count == FileCount && !Stream.IsCompleted
                    && Math.Abs(Viewer.VerticalOffset - HeldOffset) < .01
                    && Math.Abs(Viewer.ScrollableHeight - (FileCount - 1)) < .01,
                    "The reader consumes 5,000 more files while the live list and thumb range stay stable");
                var ReleasedSession = this.FileThumbScroll!;
                Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
                await ReleasedSession.Completion.Task.WaitAsync(TimeSpan.FromSeconds(3));
                // Background batches may take longer to commit than release.
                await Stream.WaitAsync(TimeSpan.FromSeconds(75));
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                Check(Grid.Items.Count == FileCount + AddedCount && ReferenceEquals(Grid.Items[(int)Viewer.VerticalOffset], HeldItem)
                    && Math.Abs(Viewer.VerticalOffset - (HeldOffset + AddedCount)) < .01
                    && ReferenceEquals(OriginalView, this.View),
                    "Queued directory batches merge after release and retain the same fractional row anchor");
            }
            finally
            {
                this.ClearFileThumbScroll();
                Cancellation.Cancel();
                try { await Stream; }
                catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { }
            }
            this.ShowEntries(this.Entries.Take(64).ToArray());
            Viewer.ScrollToTop();
            var WarmDeadline = Environment.TickCount64 + 3000;
            while (Grid.ItemContainerGenerator.ContainerFromIndex(63) is null && Environment.TickCount64 < WarmDeadline)
                await Task.Delay(25);
            Check(Grid.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow
                && Grid.ItemContainerGenerator.ContainerFromIndex(63) is DataGridRow,
                "An idle short directory prepares its whole set of real rows");
            Check(GridPeer.GetPattern(PatternInterface.Grid) is IGridProvider ReadyGrid
                && ReadyGrid.GetItem(0, 0) is not null
                && GridPeer.GetChildren().OfType<DataGridItemAutomationPeer>().Any(Peer => Peer.GetChildren()?.Count > 0),
                "The settled native grid exposes cell peers and cell lookup");
        }
        finally
        {
            await this.NavigateAsync(Initial, RecordHistory: false);
            this.ChangeFileView(OriginalMode, FocusPanel: false, SaveImmediately: false);
        }
    }

    private async Task TraceTreeThumbDragAsync(int Count, string Path)
    {
        var Root = new Models.FolderNode("Long Tree Drag", Path, HasChildren: false) { IsLoaded = true };
        for (var Index = 0; Index < Count; Index++)
            Root.Children.Add(new Models.FolderNode($"Folder {Index:00000}",
                System.IO.Path.Combine(Path, $"Folder {Index:00000}"), HasChildren: false));
        Root.IsExpanded = true;
        var SavedRoots = this.Roots.ToArray();
        var Viewer = this.SidebarScroll;
        var OriginalOffset = Viewer.VerticalOffset;
        void ReplaceRoots(IEnumerable<Models.FolderNode> Roots)
        {
            var Syncing = this.SyncingTree;
            this.SyncingTree = true;
            try
            {
                this.Roots.Clear();
                foreach (var Node in Roots) this.Roots.Add(Node);
            }
            finally { this.SyncingTree = Syncing; }
        }

        try
        {
            ReplaceRoots([Root]);
            Viewer.ScrollToTop();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var TreeRow = (TreeViewItem)this.FolderTree.ItemContainerGenerator.ContainerFromItem(Root);
            var Panel = SidebarTreeItemsPanel.For(TreeRow)!;
            var RootPanel = SidebarTreeItemsPanel.For(this.FolderTree)!;
            var Bar = (ScrollBar)Viewer.Template.FindName("PART_VerticalScrollBar", Viewer);
            var Thumb = FindVisualChild<Track>(Bar)!.Thumb!;
            var Trace = new ScrollDragTrace(Dispatcher, () =>
                Panel.Children.Count > 0 ? Viewer.VerticalOffset : null);
            var Clock = Stopwatch.StartNew();
            var Timer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(9) };
            Timer.Tick += (_, _) =>
            {
                var Sweep = (Clock.Elapsed.TotalMilliseconds % 450) / 225;
                var Offset = (.003 + (Sweep <= 1 ? Sweep : 2 - Sweep) * .992) * Viewer.ScrollableHeight;
                Trace.Command(Offset);
                ScrollBar.ScrollToVerticalOffsetCommand.Execute(Offset, Bar);
            };
            try
            {
                Panel.LayoutSample = Trace.Layout;
                // The root measure includes child panel work, so keep both spans for comparison.
                RootPanel.LayoutSample = (_, Start) => Trace.Layout("tree root measure or arrange", Start);
                Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                Timer.Start();
                await Task.Delay(2300);
            }
            finally
            {
                Timer.Stop();
                RootPanel.LayoutSample = Panel.LayoutSample = null;
                Trace.Dispose();
                Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            }
            if (AppMain.ScreenshotPath is { } Output)
                File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Output)!, "TreeThumbDrag.json"),
                    JsonSerializer.Serialize(new
                    {
                        folders = Count, commands = Trace.Commands, drawn_frames = Trace.Frames,
                        stages = Trace.Slices.OrderBy(Slice => Slice.StartMs)
                    }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            ReplaceRoots(SavedRoots);
            Viewer.ScrollToVerticalOffset(OriginalOffset);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        }
    }
}
