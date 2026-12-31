using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunVideoThumbnailScrollingSmokeAsync(List<string> Passed, string Root, string Video)
    {
        const int VideoCount = 1200;
        var Folder = Directory.CreateDirectory(Path.Combine(Root, "Video Scrolling")).FullName;
        await Task.Run(() =>
        {
            for (var Index = 0; Index < VideoCount; Index++) File.Copy(Video, Path.Combine(Folder, $"Clip {Index:0000}.avi"));
        });
        var PreviousPath = this.CurrentPath;
        var PreviousMode = this.Settings.FileView;
        var PreviousSize = this.Settings.FileViewIconSize;
        var Extracted = new ConcurrentQueue<int>();
        var Samples = new List<object>();
        var Frames = new Dictionary<BitmapSource, bool>(ReferenceEqualityComparer.Instance);
        long PeakPrivateBytes = 0;
        var ReadsDuringDrag = 0;
        ShellIconService.BeforeThumbnailReadForTests = FilePath =>
        {
            if (Path.GetDirectoryName(FilePath) == Folder && int.TryParse(Path.GetFileNameWithoutExtension(FilePath).AsSpan(5), out var Index))
                Extracted.Enqueue(Index);
        };

        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Video thumbnail scrolling check failed: " + Name);
            Passed.Add(Name);
            AppMain.RecordSmokeProgress(Name);
        }

        bool HasVideoFrame(int Index)
        {
            var Container = this.FileTiles.ItemContainerGenerator.ContainerFromIndex(Index);
            if (Container is null || FindVisualChild<ShellIcon>(Container)?.Source is not BitmapSource Bitmap) return false;
            if (Frames.TryGetValue(Bitmap, out var Known)) return Known;
            var Pixels = new FormatConvertedBitmap(Bitmap, PixelFormats.Bgra32, null, 0);
            var Left = new byte[4];
            var Right = new byte[4];
            Pixels.CopyPixels(new Int32Rect(Bitmap.PixelWidth / 4, Bitmap.PixelHeight / 2, 1, 1), Left, 4, 0);
            Pixels.CopyPixels(new Int32Rect(Bitmap.PixelWidth * 3 / 4, Bitmap.PixelHeight / 2, 1, 1), Right, 4, 0);
            // The owned AVI has a solid blue left half and a solid red right half.
            var IsVideo = Left[0] > Left[2] + 80 && Right[2] > Right[0] + 80;
            Frames.Add(Bitmap, IsVideo);
            return IsVideo;
        }

        async Task MeasureAsync(FileTilePanel Panel, string Name, Stopwatch Clock)
        {
            var (First, End) = Panel.ViewportItems();
            var Visible = Enumerable.Range(First, End - First).ToArray();
            long? FirstFrame = null;
            var InitialCount = Visible.Count(HasVideoFrame);
            var Ready = InitialCount;
            while (Visible.Length > 0)
            {
                if (Ready > 0) FirstFrame ??= Clock.ElapsedMilliseconds;
                if (Ready == Visible.Length || Clock.ElapsedMilliseconds >= 25000) break;
                await Task.Delay(16);
                await Dispatcher.Yield(DispatcherPriority.Background);
                Ready = Visible.Count(HasVideoFrame);
            }
            using var CurrentProcess = Process.GetCurrentProcess();
            PeakPrivateBytes = Math.Max(PeakPrivateBytes, CurrentProcess.PrivateMemorySize64);
            Samples.Add(new { scenario = Name, first_index = First, visible = Visible.Length, ready_at_first_check = InitialCount,
                ready = Ready, first_frame_ms = FirstFrame, full_viewport_ms = Clock.ElapsedMilliseconds });
            Check(Visible.Length > 0 && Ready == Visible.Length, $"{Name} fills the viewport with actual video frames ({Ready}/{Visible.Length}, first {FirstFrame} ms, all {Clock.ElapsedMilliseconds} ms)");
        }

        try
        {
            Check(await this.NavigateAsync(Folder, RecordHistory: false), $"Open an owned folder containing {VideoCount} AVI videos");
            var Clock = Stopwatch.StartNew();
            this.ApplyRememberedFolderView(FileViewMode.LargeIcons, 96);
            await this.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var Panel = FindVisualChild<FileTilePanel>(this.FileTiles)!;
            await MeasureAsync(Panel, "Initial video viewport", Clock);

            var WarmOffset = Panel.ViewportHeight;
            var WarmTargets = Panel.ViewportItems(ScreensAfter: 1);
            var FirstOutside = Panel.ViewportItems().End;
            var Deadline = Environment.TickCount64 + 15000;
            while (!Extracted.Contains(WarmTargets.End - 1) && Environment.TickCount64 < Deadline) await Task.Delay(25);
            Check(WarmTargets.End > FirstOutside && Extracted.Contains(WarmTargets.End - 1),
                "Prefetch reaches the next screen of videos before any scrolling");
            Clock = Stopwatch.StartNew();
            Panel.SetVerticalOffset(WarmOffset);
            this.FileTiles.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Background);
            await MeasureAsync(Panel, "Scroll into prefetched videos", Clock);

            var Viewer = FindVisualChild<ScrollViewer>(this.FileTiles)!;
            var Bar = (ScrollBar)Viewer.Template.FindName("PART_VerticalScrollBar", Viewer);
            var Thumb = ((Track)Bar.Template.FindName("PART_Track", Bar)).Thumb;
            var BeforeDrag = Extracted.Count;
            Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            foreach (var Fraction in new[] { .20, .45, .68, .93 })
            {
                Panel.SetVerticalOffset((Panel.ExtentHeight - Panel.ViewportHeight) * Fraction);
                this.FileTiles.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.Background);
                await Task.Delay(35);
            }
            Clock = Stopwatch.StartNew();
            Panel.SetVerticalOffset((Panel.ExtentHeight - Panel.ViewportHeight) * .52);
            this.FileTiles.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Background);
            ReadsDuringDrag = Extracted.Count - BeforeDrag;
            Check(ReadsDuringDrag <= 1, "Dragging across intermediate viewports does not start new cold extractions");
            var BeforeJump = Extracted.Count;
            Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await Dispatcher.Yield(DispatcherPriority.Background);
            var Landing = Panel.ViewportItems();
            await MeasureAsync(Panel, "Rapid scrollbar jumps and reverse landing", Clock);
            var NewReads = Extracted.Skip(BeforeJump).ToArray();
            var LandingIndex = Array.FindIndex(NewReads, Index => Index >= Landing.First && Index < Landing.End);
            Check(Panel.ScrollDirection < 0 && LandingIndex is >= 0 and <= ShellIconService.ThumbnailWorkerCount,
                "New extraction moves to the landing viewport with at most the already-dispatched work ahead of it");
            if (AppMain.ScreenshotPath is { } Output)
            {
                var Bitmap = new RenderTargetBitmap((int)Math.Ceiling(this.HostWindow.ActualWidth),
                    (int)Math.Ceiling(this.HostWindow.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                Bitmap.Render(this.HostWindow);
                var Encoder = new PngBitmapEncoder();
                Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
                using var Image = File.Create(Path.Combine(Path.GetDirectoryName(Output)!, "VideoThumbnailViewport.png"));
                Encoder.Save(Image);
            }
        }
        finally
        {
            if (AppMain.ScreenshotPath is { } Output)
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Output)!, "VideoThumbnailScrolling.json"),
                    JsonSerializer.Serialize(new { videos = VideoCount, peak_private_bytes_at_samples = PeakPrivateBytes, native_reads_during_drag = ReadsDuringDrag, samples = Samples },
                        new JsonSerializerOptions { WriteIndented = true }));
            ShellIconService.BeforeThumbnailReadForTests = null;
            await this.NavigateAsync(PreviousPath, RecordHistory: false);
            this.ApplyRememberedFolderView(PreviousMode, PreviousSize);
        }
    }
}
