using System.Collections.Specialized;
using System.Windows;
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
        this.FileTiles.Unloaded += (_, _) => this.CancelThumbnailPrefetch();
        this.FileTiles.IsVisibleChanged += (_, _) => this.QueueThumbnailPrefetch();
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

    private async void QueueThumbnailPrefetch()
    {
        this.CancelThumbnailPrefetch();
        if (this.WindowClosed || this.Loading || this.IsVirtualLocation || !this.FileTiles.IsLoaded || !this.FileTiles.IsVisible
            || this.FileTiles.Items.IsEmpty || this.FileTiles.Resources["FileViewIconPixels"] is not int Dips || Dips <= 16) return;
        var Size = ShellIcon.RasterSize(Dips, VisualTreeHelper.GetDpi(this.FileTiles));
        if (Size <= 32) return;

        using var Cancellation = new CancellationTokenSource();
        this.ThumbnailPrefetch = Cancellation;
        var Token = Cancellation.Token;
        try
        {
            // Give layout and the visible controls time to submit their requests.
            var BusyRetryDelay = TimeSpan.FromMilliseconds(80);
            await Task.Delay(TimeSpan.FromMilliseconds(200), Token);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Token.ThrowIfCancellationRequested();
            if (FindVisualChild<FileTilePanel>(this.FileTiles) is not { } Panel) return;
            var Items = this.FileTiles.Items;
            var Count = Items.Count;
            if (Count == 0) return;
            var Start = (Panel.LastRealizedIndex + 1) % Count;
            for (var Offset = 0; Offset < Count; Offset++)
            {
                if (Offset % 128 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                Token.ThrowIfCancellationRequested();
                var Index = (int)(((long)Start + Offset) % Count);
                if (Items[Index] is not FileEntry { IsDirectory: false } Entry || !ThumbnailMediaExtensions.Contains(Entry.Extension)) continue;
                Task<ShellIconService.ShellIconLoadResult>? Work;
                while ((Work = ShellIconService.TryPrefetchThumbnail(Entry.FullPath, Size, Entry.Modified.Ticks, Token)) is null)
                    await Task.Delay(BusyRetryDelay, Token);
                await Work;
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(this.ThumbnailPrefetch, Cancellation)) this.ThumbnailPrefetch = null;
        }
    }
}
