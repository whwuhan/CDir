using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunFileListScrollTailSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("File-list scroll tail check failed: " + Name);
            Passed.Add(Name);
        }
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Scroll tail")).FullName;
        var Folder = Directory.CreateDirectory(Path.Combine(Root, "Files")).FullName;
        var Empty = Directory.CreateDirectory(Path.Combine(Root, "Empty")).FullName;
        const int FileCount = 152;
        for (var Index = 0; Index < FileCount; Index++) File.WriteAllText(Path.Combine(Folder, $"Item {Index:000}.txt"), "Owned scroll fixture");
        var SettingsFile = Path.Combine(Root, "Settings.json");
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new AppSettings { LastPath = Folder, ExitOnClose = true }));
        var Probe = new MainWindow(SettingsFile) { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false,
            Width = 1000, Height = 620 };
        async Task Settle()
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Probe.UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        }
        try
        {
            Probe.Show();
            var Page = Probe.ActiveTab!;
            await Page.WaitUntilReadyAsync(); await Settle();
            var Viewer = FindVisualChild<ScrollViewer>(Page.FileGrid)!;
            var Viewport = FindVisualChild<ScrollContentPresenter>(Viewer)!;
            async Task WaitForCache()
            {
                var Deadline = Environment.TickCount64 + 8000;
                bool CacheReady() => FindVisualChild<FileListRowsPresenter>(Page.FileGrid)?.IsFolderCacheReady == true;
                while (!CacheReady() && Environment.TickCount64 < Deadline)
                    await Task.Delay(30);
                var Realized = Enumerable.Range(0, Page.FileGrid.Items.Count)
                    .Where(Index => Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(Index) is DataGridRow).ToArray();
                var Cache = VirtualizingPanel.GetCacheLength(Page.FileGrid);
                var CacheUnit = VirtualizingPanel.GetCacheLengthUnit(Page.FileGrid);
                Check(CacheReady() && Realized.Length == FileCount,
                    $"Idle passes cache the entire 152-item folder (realized {Realized.Length}, "
                    + $"first {Realized.FirstOrDefault()}, last {Realized.LastOrDefault()}, cache {Cache} {CacheUnit}, viewport {Viewer.ViewportHeight:0.##})");
            }
            await WaitForCache();
            var FirstRow = Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(0);
            var VerticalBar = (ScrollBar)Viewer.Template.FindName("PART_VerticalScrollBar", Viewer);
            var DragThumb = FindVisualChild<Track>(VerticalBar)!.Thumb;
            DragThumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            try
            {
                DragThumb.RaiseEvent(new DragDeltaEventArgs(-1000, 36) { RoutedEvent = Thumb.DragDeltaEvent });
                await Settle();
                var DownOffset = Viewer.VerticalOffset;
                Check(DownOffset > 0, "Dragging far left still scrolls the file list down");
                DragThumb.RaiseEvent(new DragDeltaEventArgs(1000, -18) { RoutedEvent = Thumb.DragDeltaEvent });
                await Settle();
                Check(Viewer.VerticalOffset > 0 && Viewer.VerticalOffset < DownOffset,
                    "Dragging far right still scrolls the file list up without resetting the drag");
            }
            finally
            {
                DragThumb.RaiseEvent(new DragCompletedEventArgs(1000, 18, false) { RoutedEvent = Thumb.DragCompletedEvent });
                await Settle();
            }
            async Task EndAtTop(string Case)
            {
                Viewer.ScrollToTop(); await Settle();
                var Last = Page.FileGrid.Items[Page.FileGrid.Items.Count - 1];
                var Metrics = (Viewer.ExtentHeight, Viewer.ViewportHeight, Viewer.ScrollableHeight);
                var Bar = Viewer.Template.FindName("PART_VerticalScrollBar", Viewer) as ScrollBar;
                var Thumb = Bar is null ? null : FindVisualChild<Track>(Bar)?.Thumb;
                var ThumbHeight = Thumb?.ActualHeight;
                Check(Viewer.ComputedVerticalScrollBarVisibility == Visibility.Visible && Thumb is { ActualHeight: > 0 }
                    && Math.Abs(Viewer.ScrollableHeight - (Page.FileGrid.Items.Count - 1)) < .01,
                    Case + ": the complete trailing-space range and scrollbar are available before scrolling");
                var StableScrollbar = true;
                for (var Step = 1; Step <= 20; Step++)
                {
                    var Target = (Page.FileGrid.Items.Count - 1) * Step / 20.0;
                    Viewer.ScrollToVerticalOffset(Target); await Settle();
                    StableScrollbar &= Metrics == (Viewer.ExtentHeight, Viewer.ViewportHeight, Viewer.ScrollableHeight)
                        && Thumb?.ActualHeight == ThumbHeight && Math.Abs(Viewer.VerticalOffset - Target) < .01;
                }
                var Row = Page.FileGrid.ItemContainerGenerator.ContainerFromItem(Last) as DataGridRow;
                Check(Row is not null && Math.Abs(Row.TranslatePoint(new Point(), Viewport).Y) <= 1.5 && StableScrollbar,
                    Case + ": dragging through the full range reaches the last row at the top without changing thumb length");
                Viewer.ScrollToTop(); await Settle();
                var Presenter = FindVisualChild<CDir.Controls.FileListRowsPresenter>(Page.FileGrid)!;
                var PreviousOffset = Viewer.VerticalOffset;
                var Monotonic = true;
                var WheelSteps = Math.Max(50, (int)Math.Ceiling(
                    (Page.FileGrid.Items.Count - 1) / (double)Math.Max(1, SystemParameters.WheelScrollLines)));
                for (var Tick = 0; Tick < WheelSteps; Tick++)
                {
                    Presenter.MouseWheelDown();
                    await Settle();
                    Monotonic &= Viewer.VerticalOffset >= PreviousOffset && Viewer.VerticalOffset <= Page.FileGrid.Items.Count - 1;
                    StableScrollbar &= Metrics == (Viewer.ExtentHeight, Viewer.ViewportHeight, Viewer.ScrollableHeight)
                        && Thumb?.ActualHeight == ThumbHeight;
                    PreviousOffset = Viewer.VerticalOffset;
                }
                Row = Page.FileGrid.ItemContainerGenerator.ContainerFromItem(Last) as DataGridRow;
                Check(Row is not null && Math.Abs(Row.TranslatePoint(new Point(), Viewport).Y) <= 1.5,
                    Case + ": wheel scrolling aligns the final real row with the top of the file viewport");
                Check(Monotonic && StableScrollbar,
                    Case + ": repeated downward wheel steps never bounce or change scrollbar range or thumb size");
                var Offset = Viewer.VerticalOffset;
                Viewer.LineDown(); Viewer.PageDown(); await Settle();
                Check(Math.Abs(Viewer.VerticalOffset - Offset) < .01 && Page.FileGrid.Items.OfType<FileEntry>().Count() == Page.FileGrid.Items.Count,
                    Case + $": further downward scrolling stops without adding selectable placeholder items (offset {Offset} -> {Viewer.VerticalOffset})");
                var Blank = Page.FileGrid.InputHitTest(Viewport.TranslatePoint(new Point(30, Viewport.ActualHeight - 15), Page.FileGrid)) as DependencyObject;
                Check(FindAncestor<DataGridRow>(Blank) is null, Case + ": the space below the final row is an actual blank hit area");
                Presenter.MouseWheelUp(); await Settle();
                Check(Viewer.VerticalOffset < Offset && Thumb?.ActualHeight == ThumbHeight,
                    Case + ": upward wheel scrolling moves the scrollbar through the same fixed range");
                Viewer.ScrollToEnd(); await Settle();
                Check(Math.Abs(((DataGridRow)Page.FileGrid.ItemContainerGenerator.ContainerFromItem(Last)).TranslatePoint(new Point(), Viewport).Y) <= 1.5,
                    Case + ": the normal scrollbar end command also places the last row at the top");
            }
            await EndAtTop("Long list");
            Check(FirstRow is not null && ReferenceEquals(FirstRow, Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(0)),
                "Scrolling to the final row keeps the original first row cached");
            // Restore a saved fractional offset close to the native end while
            // the viewport is changing, then leave the dispatcher idle.
            Viewer.ScrollToVerticalOffset(Page.FileGrid.Items.Count - 3.5);
            Probe.Height += 13;
            await Settle();
            var Realizations = 0;
            void CountRow(object? Sender, DataGridRowEventArgs Args) => Realizations++;
            Page.FileGrid.LoadingRow += CountRow;
            try
            {
                await Task.Delay(150);
                await Settle();
                Check(Realizations == 0 && Math.Abs(Viewer.VerticalOffset - (Page.FileGrid.Items.Count - 3.5)) < .01,
                    "A fractional offset near the native end survives a resize and stops recycling rows at idle");
            }
            finally { Page.FileGrid.LoadingRow -= CountRow; }
            Viewer.ScrollToTop(); await Settle();
            Check(Viewer.VerticalOffset == 0 && (Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow)?.Margin.Bottom == 0,
                "Scrolling back recycles rows without retaining the final row's padding");
            Page.SearchBox.Text = "Item 07"; await Page.SearchTask; await Settle();
            await EndAtTop("Filtered list");
            Probe.Height = 800; await Settle(); await EndAtTop("Resized list");
            Page.SearchBox.Clear(); await Page.SearchTask;
            Page.SortDirection = System.ComponentModel.ListSortDirection.Descending;
            Page.ApplySort(); await Settle(); await EndAtTop("Reverse-sorted list");
            Check(await Page.NavigateAsync(Empty), "An empty folder remains navigable after scrolling to the end");
            await Settle();
            Check(Page.FileGrid.Items.Count == 0 && Viewer.VerticalOffset == 0 && Viewer.ScrollableHeight == 0,
                "An empty folder has no trailing scroll range");
            var VisibleBeforeOffscreen = false;
            var SawPartialCache = false;
            void RecordCacheGrowth(object? Sender, EventArgs Args)
            {
                if (Page.FileGrid.Items.Count != FileCount
                    || Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(0) is not DataGridRow
                    || Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(FileCount - 1) is not null) return;
                VisibleBeforeOffscreen = true;
                SawPartialCache |= Page.FileGrid.ItemContainerGenerator.ContainerFromIndex(64) is DataGridRow;
            }
            Page.FileGrid.LayoutUpdated += RecordCacheGrowth;
            try
            {
                Check(await Page.NavigateAsync(Folder, SyncNavigationTree: false), "Reopen the folder after navigating away");
                await WaitForCache();
                Check(VisibleBeforeOffscreen && SawPartialCache,
                    "Reopening a folder draws the visible rows first and grows its offscreen cache in separate passes");
            }
            finally { Page.FileGrid.LayoutUpdated -= RecordCacheGrowth; }
        }
        finally { Probe.RequestExit(); }
    }
}
