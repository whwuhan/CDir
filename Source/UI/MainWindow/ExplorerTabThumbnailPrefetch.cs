using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private static readonly HashSet<string> ThumbnailMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".avif", ".bmp", ".dib", ".gif", ".heic", ".heif", ".ico", ".jfif", ".jpeg", ".jpg",
        ".jxl", ".png", ".svg", ".tif", ".tiff", ".webp", ".wdp", ".arw", ".cr2", ".cr3",
        ".dng", ".nef", ".orf", ".raf", ".rw2",
        ".3gp", ".asf", ".avi", ".flv", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg",
        ".mpg", ".mts", ".ts", ".vob", ".webm", ".wmv"
    };

    private CancellationTokenSource? ThumbnailPrefetch;
    private bool ThumbnailPrefetchQueued;
    private bool ThumbnailMotion;
    private Thumb? ThumbnailScrollThumb;
    private DispatcherTimer? ThumbnailLandingTimer;
    private (int First, int End) PreviousThumbnailViewport;
    private readonly object ThumbnailFolderOwner = new();

    private void UpdateThumbnailCacheFolder()
    {
        var Folder = this.IsTabSelected && !this.WindowClosed && !this.IsVirtualLocation && this.CurrentPath.Length > 0
            ? this.CurrentPath : null;
        if (ShellIconService.SetThumbnailFolder(this.ThumbnailFolderOwner, Folder, this.CurrentSearch.IsActive))
        {
            // A tab switch updates both tabs in the same dispatcher turn.
            this.Dispatcher.BeginInvoke(ShellIconService.TrimThumbnailCache, DispatcherPriority.Background);
        }
    }

    private void InitializeThumbnailPrefetch()
    {
        ((INotifyCollectionChanged)this.FileTiles.Items).CollectionChanged += (_, _) => this.QueueThumbnailPrefetch();
        this.FileTiles.Loaded += (_, _) => this.QueueThumbnailPrefetch();
        this.FileTiles.Unloaded += (_, _) => this.ResetThumbnailViewport();
        this.FileTiles.IsVisibleChanged += (_, _) =>
        {
            if (this.FileTiles.IsVisible) this.QueueThumbnailPrefetch();
            else this.ResetThumbnailViewport();
        };
        this.FileTiles.AddHandler(FileTilePanel.ThumbnailViewportChangedEvent, new RoutedEventHandler(this.ThumbnailViewportChanged));
        this.FileTiles.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(this.ThumbnailThumbStarted), handledEventsToo: true);
        this.FileTiles.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(this.ThumbnailThumbCompleted), handledEventsToo: true);
    }

    private void ThumbnailThumbStarted(object Sender, DragStartedEventArgs E)
    {
        if (E.OriginalSource is not Thumb Thumb || FindAncestor<ScrollBar>(Thumb) is null) return;
        this.ThumbnailScrollThumb = Thumb;
        this.ThumbnailLandingTimer?.Stop();
        this.BeginThumbnailMotion();
    }

    private void ThumbnailThumbCompleted(object Sender, DragCompletedEventArgs E)
    {
        if (this.ThumbnailScrollThumb is null || !ReferenceEquals(E.OriginalSource, this.ThumbnailScrollThumb)) return;
        this.ThumbnailScrollThumb = null;
        this.CompleteThumbnailLanding();
    }

    private void ThumbnailViewportChanged(object Sender, RoutedEventArgs E)
    {
        if (E.OriginalSource is not FileTilePanel Panel || this.Loading || this.WindowClosed) return;
        var Previous = this.PreviousThumbnailViewport;
        var Current = Panel.ViewportItems();
        this.PreviousThumbnailViewport = Current;
        if (this.ThumbnailScrollThumb is not null) return;
        // A sequence of large programmatic or wheel jumps has no thumb-release
        // event. Wait briefly for its last viewport before starting cold reads.
        var Jumped = Previous.End > Previous.First && Math.Abs(Current.First - Previous.First) >= Math.Max(1, (Previous.End - Previous.First) / 2);
        if (Jumped || this.ThumbnailMotion)
        {
            this.BeginThumbnailMotion();
            if (this.ThumbnailLandingTimer is null)
            {
                this.ThumbnailLandingTimer = new DispatcherTimer(DispatcherPriority.Background, this.Dispatcher)
                    { Interval = TimeSpan.FromMilliseconds(75) };
                this.ThumbnailLandingTimer.Tick += (_, _) => this.CompleteThumbnailLanding();
            }
            this.ThumbnailLandingTimer.Stop();
            this.ThumbnailLandingTimer.Start();
            return;
        }
        this.QueueThumbnailPrefetch();
    }

    private void BeginThumbnailMotion()
    {
        this.CancelThumbnailPrefetch();
        if (this.ThumbnailMotion) return;
        this.ThumbnailMotion = true;
        this.FileTiles.SetValue(ShellIcon.ThumbnailLoadModeProperty, new ShellIconService.ThumbnailLoadMode(CacheOnly: true));
    }

    private void CompleteThumbnailLanding()
    {
        this.ThumbnailLandingTimer?.Stop();
        this.ThumbnailMotion = false;
        if (this.WindowClosed || this.Loading || !this.FileTiles.IsVisible) return;
        this.FileTiles.SetValue(ShellIcon.ThumbnailLoadModeProperty,
            new ShellIconService.ThumbnailLoadMode(CacheOnly: false, LandingUntil: Environment.TickCount64 + 4000));
        this.QueueThumbnailPrefetch();
    }

    private void ResetThumbnailViewport()
    {
        this.CancelThumbnailPrefetch();
        this.ThumbnailLandingTimer?.Stop();
        this.ThumbnailScrollThumb = null;
        this.ThumbnailMotion = false;
        this.PreviousThumbnailViewport = default;
        this.FileTiles.ClearValue(ShellIcon.ThumbnailLoadModeProperty);
    }

    protected override void OnDpiChanged(DpiScale OldDpi, DpiScale NewDpi)
    {
        base.OnDpiChanged(OldDpi, NewDpi);
        if (this.FileTiles is not null) this.QueueThumbnailPrefetch();
    }

    private void CancelThumbnailPrefetch()
    {
        this.ThumbnailPrefetch?.Cancel();
        this.ThumbnailPrefetch = null;
    }

    private void QueueThumbnailPrefetch()
    {
        this.CancelThumbnailPrefetch();
        if (this.ThumbnailMotion || this.ThumbnailPrefetchQueued || this.WindowClosed || this.Dispatcher.HasShutdownStarted) return;
        this.ThumbnailPrefetchQueued = true;
        // Coalesce streaming collection changes and viewport movement. Let
        // arranged rows publish their visible requests before filling a spare worker.
        this.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            this.ThumbnailPrefetchQueued = false;
            this.RunThumbnailPrefetch();
        });
    }

    private async void RunThumbnailPrefetch()
    {
        if (this.ThumbnailMotion || this.WindowClosed || this.Loading || this.IsVirtualLocation || !this.FileTiles.IsLoaded || !this.FileTiles.IsVisible
            || this.FileTiles.Items.IsEmpty || this.FileTiles.Resources["FileViewIconPixels"] is not int Dips || Dips <= 16) return;
        var Size = ShellIcon.RasterSize(Dips, VisualTreeHelper.GetDpi(this.FileTiles));
        if (Size <= 32 || FindVisualChild<FileTilePanel>(this.FileTiles) is not { } Panel) return;
        var Items = this.FileTiles.Items;
        var Visible = Panel.ViewportItems();
        if (Visible == (0, 0) || Visible.End > Items.Count) return;
        var Forward = Panel.ScrollDirection >= 0;
        var Nearby = Panel.ViewportItems(ScreensBefore: Forward ? 1 : 3, ScreensAfter: Forward ? 3 : 1);
        var Order = Forward
            ? Positions(Visible.End, Nearby.End).Concat(Positions(Nearby.First, Visible.First, Reverse: true))
                .Concat(Positions(Nearby.End, Items.Count)).Concat(Positions(0, Nearby.First, Reverse: true))
            : Positions(Nearby.First, Visible.First, Reverse: true).Concat(Positions(Visible.End, Nearby.End))
                .Concat(Positions(0, Nearby.First, Reverse: true)).Concat(Positions(Nearby.End, Items.Count));

        using var Cancellation = new CancellationTokenSource();
        this.ThumbnailPrefetch = Cancellation;
        var Token = Cancellation.Token;
        try
        {
            var Scanned = 0;
            foreach (var Index in Order)
            {
                if (++Scanned % 128 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                Token.ThrowIfCancellationRequested();
                if (Items[Index] is not FileEntry { IsDirectory: false } Entry || !ThumbnailMediaExtensions.Contains(Entry.Extension)) continue;
                var Work = ShellIconService.PrefetchThumbnailAsync(Entry.FullPath, Size, Entry.Modified.Ticks, Token);
                // Keep synchronous cache-hit scans cheap and put I/O continuations
                // behind input/layout so a jump can cancel the old viewport first.
                if (!Work.IsCompletedSuccessfully)
                {
                    await Work;
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(this.ThumbnailPrefetch, Cancellation)) this.ThumbnailPrefetch = null;
        }
    }

    private static IEnumerable<int> Positions(int First, int End, bool Reverse = false)
    {
        for (var Index = 0; Index < End - First; Index++)
            yield return Reverse ? End - 1 - Index : First + Index;
    }
}
