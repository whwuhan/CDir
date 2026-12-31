using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunThumbnailSmokeAsync(List<string> Passed)
    {
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Thumbnails")).FullName;
        var ImagePath = Path.Combine(Root, "Landscape.png");
        var VideoPath = Path.Combine(Root, "Colored frames.avi");
        const int Width = 64, Height = 48;
        var Pixels = new byte[Width * Height * 3];
        for (var I = 0; I < Width * Height; I++)
        {
            Pixels[I * 3] = I % Width < Width / 2 ? (byte)220 : (byte)15;
            Pixels[I * 3 + 2] = I % Width < Width / 2 ? (byte)15 : (byte)220;
        }
        var Encoder = new PngBitmapEncoder();
        var FixtureImage = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr24, null, Pixels, Width * 3);
        Encoder.Frames.Add(BitmapFrame.Create(FixtureImage));
        using (var Stream = File.Create(ImagePath)) Encoder.Save(Stream);
        WriteThumbnailAvi(VideoPath, Width, Height, Pixels);
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Thumbnail check failed: " + Name);
            Passed.Add(Name);
        }
        CheckThumbnailMemoryCache(FixtureImage, Check);
        using var Preferences = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
        var ThumbnailsEnabled = Preferences?.GetValue("IconsOnly") is not int IconsOnly || IconsOnly == 0;
        foreach (var Path in new[] { ImagePath, VideoPath })
        {
            var Thumbnail = await ShellIconService.GetIconAsync(Path, false, 96, ShowThumbnails: true, ThumbnailStamp: 1);
            var Icon = await ShellIconService.GetIconAsync(Path, false, 96);
            Check(Thumbnail is BitmapSource { IsFrozen: true } Bitmap && Bitmap.PixelWidth > 0 && Bitmap.PixelHeight > 0,
                System.IO.Path.GetExtension(Path) + " obtains a frozen Windows Shell thumbnail or the system provider's icon fallback");
            if (ThumbnailsEnabled && Path == ImagePath)
                Check(!IconPixelsEqual(Thumbnail, Icon), "Large image items display image contents rather than the associated application's icon");
            var Again = await ShellIconService.GetIconAsync(Path, false, 96, ShowThumbnails: true, ThumbnailStamp: 1);
            Check(ReferenceEquals(Thumbnail, Again) && !ReferenceEquals(Thumbnail, Icon),
                "Thumbnail and icon requests have independent, reusable cache entries: " + System.IO.Path.GetExtension(Path));
            if (Thumbnail is BitmapSource Result && AppMain.ScreenshotPath is { } Output)
            {
                var Capture = new PngBitmapEncoder(); Capture.Frames.Add(BitmapFrame.Create(Result));
                using var Stream = File.Create(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Output)!, "Thumbnail" + System.IO.Path.GetExtension(Path).Replace(".", "-") + ".png"));
                Capture.Save(Stream);
            }
        }
        var First = await ShellIconService.GetIconAsync(ImagePath, false, 96, ShowThumbnails: true, ThumbnailStamp: 1);
        var Updated = await ShellIconService.GetIconAsync(ImagePath, false, 96, ShowThumbnails: true, ThumbnailStamp: 2);
        Check(!ReferenceEquals(First, Updated), "A changed file timestamp requests a fresh thumbnail without flushing unrelated icons");
        var Control = new ShellIcon { Path = ImagePath, ShowThumbnails = true, ThumbnailStamp = 3, IconSize = 96 };
        Check(Control.ShowThumbnails && Control.IconSize == 96 && Control.ThumbnailStamp == 3,
            "Main-panel thumbnail controls carry the requested preview size and modification timestamp");
        await this.RunThumbnailSchedulingSmokeAsync(Passed, ImagePath);
        if (ThumbnailsEnabled)
        {
            await this.RunThumbnailPrefetchSmokeAsync(Passed, Root, ImagePath, VideoPath);
            await this.RunVideoThumbnailScrollingSmokeAsync(Passed, Root, VideoPath);
        }
    }

    private static void CheckThumbnailMemoryCache(BitmapSource Image, Action<bool, string> Check)
    {
        const string Folder = @"C:\Root\Media";
        const string Parent = @"C:\Root";
        var First = new ShellIconService.IconKey(Folder + @"\first.png", false, 96, false, true, 1);
        var Second = First with { Path = Folder + @"\other.png" };
        var Third = First with { Path = Folder + @"\third.png" };
        var Measure = new ShellIconService.ThumbnailMemoryCache(long.MaxValue);
        Measure.Add(First, Image);
        var Budget = Measure.Bytes * 2;
        var Cache = new ShellIconService.ThumbnailMemoryCache(Budget);
        var Owner = new object();
        Cache.SetFolder(Owner, Folder, IncludeSubfolders: false);
        Cache.Add(First, Image);
        Cache.Add(Second, Image);
        Check(Cache.Bytes == Budget && Cache.TryGet(First, true, out _) && Cache.TryGet(Second, false, out _),
            "The thumbnail cache retains all entries at its memory limit and promotes a visible cache hit");
        Cache.Add(Third, Image);
        Check(Cache.Bytes > Budget && Cache.TryGet(First, false, out _) && Cache.TryGet(Second, false, out _)
            && Cache.TryGet(Third, false, out _),
            "An open folder retains all its thumbnails when it exceeds the memory budget");
        var OtherPane = new object();
        Cache.SetFolder(OtherPane, Folder, IncludeSubfolders: false);
        Cache.SetFolder(Owner, Parent, IncludeSubfolders: false);
        Cache.Trim();
        Check(Cache.Bytes > Budget && Cache.TryGet(Second, false, out _),
            "Leaving a folder in one pane preserves thumbnails still needed by another pane");
        Cache.SetFolder(OtherPane, null, IncludeSubfolders: false);
        Cache.Trim();
        Check(Cache.Bytes == Budget && Cache.TryGet(First, false, out _) && !Cache.TryGet(Second, false, out _)
            && Cache.TryGet(Third, false, out _),
            "Leaving an over-budget folder trims the least recently used thumbnail");
        Cache.Add(Second, Image);
        Check(Cache.Bytes == Budget && !Cache.TryGet(Second, false, out _),
            "A late thumbnail from the previous folder cannot exceed the budget");
        Cache.SetFolder(Owner, Parent, IncludeSubfolders: true);
        Cache.Add(Second, Image);
        Cache.Trim();
        Check(Cache.Bytes > Budget && Cache.TryGet(Second, false, out _),
            "A recursive search protects thumbnails from the displayed subfolders");
    }

    private async Task RunThumbnailPrefetchSmokeAsync(List<string> Passed, string Root, string ImagePath, string VideoPath)
    {
        var Folder = Directory.CreateDirectory(Path.Combine(Root, "Prefetch")).FullName;
        var VisiblePath = Path.Combine(Folder, "000 Visible.png");
        var OffscreenPaths = new[] { Path.Combine(Folder, "998 Offscreen.png"), Path.Combine(Folder, "999 Offscreen.avi") };
        File.Copy(ImagePath, VisiblePath);
        File.Copy(ImagePath, OffscreenPaths[0]);
        File.Copy(VideoPath, OffscreenPaths[1]);
        for (var Index = 1; Index <= 60; Index++)
            File.WriteAllText(Path.Combine(Folder, $"{Index:000}.txt"), "Owned thumbnail fixture");

        var PreviousPath = this.CurrentPath;
        var PreviousMode = this.Settings.FileView;
        var PreviousSize = this.Settings.FileViewIconSize;
        var Reads = new ConcurrentQueue<string>();
        ShellIconService.BeforeThumbnailReadForTests = FilePath =>
        {
            if (FilePath == VisiblePath || OffscreenPaths.Contains(FilePath)) Reads.Enqueue(FilePath);
        };
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Thumbnail prefetch check failed: " + Name);
            Passed.Add(Name);
        }
        try
        {
            Check(await this.NavigateAsync(Folder, RecordHistory: false), "The owned thumbnail prefetch folder opens");
            this.ApplyRememberedFolderView(FileViewMode.ExtraLargeIcons, 256);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var Entries = OffscreenPaths.Select(FilePath => this.FileTiles.Items.Cast<FileEntry>().Single(Entry => Entry.FullPath == FilePath)).ToArray();
            var Deadline = Environment.TickCount64 + 12000;
            while ((!OffscreenPaths.All(FilePath => Reads.Contains(FilePath)) || ShellIconService.GetDiagnostics().PendingCount > 0)
                && Environment.TickCount64 < Deadline)
                await Task.Delay(25);
            Check(Reads.TryPeek(out var First) && First == VisiblePath
                && OffscreenPaths.All(FilePath => Reads.Contains(FilePath))
                && Entries.All(Entry => this.FileTiles.ItemContainerGenerator.ContainerFromItem(Entry) is null),
                "Visible thumbnails load first and offscreen images and videos are extracted without realizing their tiles");

            var Cached = new Dictionary<FileEntry, ImageSource?>();
            foreach (var Entry in Entries)
            {
                var Request = ShellIconService.GetIconResultAsync(Entry.FullPath, false, 256, ShowThumbnails: true, ThumbnailStamp: Entry.Modified.Ticks);
                Check(Request.IsCompletedSuccessfully && Request.Result.Image is not null,
                    "An offscreen media thumbnail is immediately available in the visible tile cache: " + Entry.Extension);
                Cached.Add(Entry, Request.Result.Image);
                this.RevealFile(Entry);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var Container = this.FileTiles.ItemContainerGenerator.ContainerFromItem(Entry);
                Check(Container is not null && ReferenceEquals(FindVisualChild<ShellIcon>(Container)?.Source, Request.Result.Image),
                    "Scrolling into view displays the prefetched media thumbnail: " + Entry.Extension);
            }
            Check(await this.NavigateAsync(PreviousPath, RecordHistory: false)
                && await this.NavigateAsync(Folder, RecordHistory: false),
                "The test leaves and reopens the media folder");
            foreach (var Entry in Entries)
            {
                var Request = ShellIconService.GetIconResultAsync(Entry.FullPath, false, 256, ShowThumbnails: true, ThumbnailStamp: Entry.Modified.Ticks);
                Check(Request.IsCompletedSuccessfully && ReferenceEquals(Request.Result.Image, Cached[Entry]),
                    "Returning to the folder reuses the original cached thumbnail: " + Entry.Extension);
            }
        }
        finally
        {
            ShellIconService.BeforeThumbnailReadForTests = null;
            await this.NavigateAsync(PreviousPath, RecordHistory: false);
            this.ApplyRememberedFolderView(PreviousMode, PreviousSize);
        }
    }

    private static void WriteThumbnailAvi(string Path, int Width, int Height, byte[] Frame)
    {
        byte[] Data(Action<BinaryWriter> Write)
        {
            using var Stream = new MemoryStream(); using (var Writer = new BinaryWriter(Stream, Encoding.ASCII, true)) Write(Writer); return Stream.ToArray();
        }
        byte[] Chunk(string Name, byte[] Payload) => Data(W => { W.Write(Encoding.ASCII.GetBytes(Name)); W.Write(Payload.Length); W.Write(Payload); if ((Payload.Length & 1) != 0) W.Write((byte)0); });
        byte[] List(string Name, params byte[][] Children) => Chunk("LIST", Data(W => { W.Write(Encoding.ASCII.GetBytes(Name)); foreach (var Child in Children) W.Write(Child); }));
        var Avih = Chunk("avih", Data(W =>
        {
            foreach (var Value in new[] { 200000, Frame.Length * 5, 0, 16, 10, 0, 1, Frame.Length, Width, Height, 0, 0, 0, 0 }) W.Write(Value);
        }));
        var Strh = Chunk("strh", Data(W =>
        {
            W.Write(Encoding.ASCII.GetBytes("vidsDIB ")); W.Write(0); W.Write((ushort)0); W.Write((ushort)0);
            foreach (var Value in new[] { 0, 1, 5, 0, 10, Frame.Length, -1, 0 }) W.Write(Value);
            W.Write((short)0); W.Write((short)0); W.Write((short)Width); W.Write((short)Height);
        }));
        var Strf = Chunk("strf", Data(W =>
        {
            W.Write(40); W.Write(Width); W.Write(Height); W.Write((ushort)1); W.Write((ushort)24);
            foreach (var Value in new[] { 0, Frame.Length, 0, 0, 0, 0 }) W.Write(Value);
        }));
        var Frames = Enumerable.Range(0, 10).Select(_ => Chunk("00db", Frame)).ToArray();
        var Index = Chunk("idx1", Data(W =>
        {
            for (var I = 0; I < 10; I++) { W.Write(Encoding.ASCII.GetBytes("00db")); W.Write(16); W.Write(4 + I * (Frame.Length + 8)); W.Write(Frame.Length); }
        }));
        var Body = Data(W => { W.Write(Encoding.ASCII.GetBytes("AVI ")); W.Write(List("hdrl", Avih, List("strl", Strh, Strf))); W.Write(List("movi", Frames)); W.Write(Index); });
        File.WriteAllBytes(Path, Chunk("RIFF", Body));
    }
}
