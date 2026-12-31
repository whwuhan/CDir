using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CDir.Services;

/// <summary>
/// Retrieves owned Windows Shell icons on bounded background COM STA workers. Returned images are
/// frozen; callers may display them on any dispatcher. Size is in physical pixels, not DIPs.
/// </summary>
public static class ShellIconService
{
    internal const int CacheCapacity = 1024;
    internal const long CacheByteBudget = 96 * 1024 * 1024;
    internal const long ThumbnailCacheByteBudget = 128 * 1024 * 1024;
    internal const int ThumbnailWorkerCount = 2;
    internal const int PendingCapacity = 128 + 1 + ThumbnailWorkerCount + 1;
    private const int QueueCapacity = 128;
    private const int RequestTimeoutMilliseconds = 2000;
    private const long CacheLifetimeMilliseconds = 300000;
    private const long FailureLifetimeMilliseconds = 10000;
    private static readonly object Sync = new();
    private static readonly AutoResetEvent WorkAvailable = new(false);
    private static readonly SemaphoreSlim ThumbnailWorkAvailable = new(0);
    private static readonly Queue<IconRequest> Queue = new();
    private static readonly Queue<IconRequest> ThumbnailQueue = new();
    private static IconRequest? QueuedPrefetch;
    private static bool PrefetchRunning;
    private static readonly Dictionary<IconKey, IconRequest> Pending = new();
    private static readonly Dictionary<IconKey, LinkedListNode<CacheEntry>> Cache = new();
    private static readonly LinkedList<CacheEntry> Recent = new();
    private static readonly ThumbnailMemoryCache ThumbnailCache = new(ThumbnailCacheByteBudget);
    private static long CacheBytes;
    // Four stock kinds and 249 allowed pixel sizes bound this separate, never-evicted fallback cache.
    private static readonly Dictionary<StockKey, BitmapSource> StockCache = new();
    private static bool Stopping;
    private static long NativeRequestCount;
    private static long Generation;
    // Only the explicit, isolated smoke-test process may install a scheduling probe.
    internal static Action<string>? BeforeThumbnailReadForTests;
    public static event EventHandler? CacheInvalidated;
    internal static event EventHandler<string>? PathInvalidated;
    internal static long CurrentGeneration => Volatile.Read(ref Generation);

    static ShellIconService()
    {
        StartWorker(false, 0);
        for (var Index = 0; Index < ThumbnailWorkerCount; Index++) StartWorker(true, Index);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Sync) Stopping = true;
            WorkAvailable.Set();
            ThumbnailWorkAvailable.Release(ThumbnailWorkerCount);
        };
    }

    private static void StartWorker(bool Thumbnails, int Index)
    {
        var Worker = new Thread(() => WorkerMain(Thumbnails)) { IsBackground = true, Name = Thumbnails ? "CDir.Thumbnails." + Index : "CDir.ShellIcons" };
        Worker.SetApartmentState(ApartmentState.STA);
        Worker.Start();
    }

    public static Task<ImageSource?> GetIconAsync(string? Path, bool IsDirectory, int Size = 16, bool OpenFolder = false, bool ShowThumbnails = false, long ThumbnailStamp = 0, CancellationToken CancellationToken = default)
    {
        var PendingResult = GetIconResultAsync(Path, IsDirectory, Size, OpenFolder, ShowThumbnails, ThumbnailStamp, CancellationToken);
        if (PendingResult.IsCompletedSuccessfully) return Task.FromResult(PendingResult.Result.Image);
        return UnwrapAsync(PendingResult);
        static async Task<ImageSource?> UnwrapAsync(Task<ShellIconLoadResult> Task) => (await Task.ConfigureAwait(false)).Image;
    }

    internal static Task<ShellIconLoadResult> GetIconResultAsync(string? Path, bool IsDirectory, int Size = 16, bool OpenFolder = false, bool ShowThumbnails = false, long ThumbnailStamp = 0, CancellationToken CancellationToken = default)
    {
        if (CancellationToken.IsCancellationRequested) return Task.FromCanceled<ShellIconLoadResult>(CancellationToken);
        var Pixels = NormalizeSize(Size);
        var Normalized = NormalizePath(Path);
        var Kind = GetStockKind(Normalized, IsDirectory, OpenFolder);
        // A null path deliberately requests the system fallback, also through the STA queue.
        var Key = new IconKey(Normalized ?? string.Empty, IsDirectory, Pixels, OpenFolder && IsDirectory, ShowThumbnails && !IsDirectory && Pixels > 32, ShowThumbnails && !IsDirectory && Pixels > 32 ? ThumbnailStamp : 0);
        lock (Sync)
        {
            if (TryGetCached(Key, out var Cached)) return Task.FromResult(new ShellIconLoadResult(Cached, Retryable: false));
            if (Normalized is null && GetCachedStock(Kind, Pixels, false) is { } Stock)
                return Task.FromResult(new ShellIconLoadResult(Stock, Retryable: false));
            if (Pending.TryGetValue(Key, out var Existing) && !Existing.Abandoned)
            {
                if (ReferenceEquals(QueuedPrefetch, Existing))
                {
                    QueuedPrefetch = null;
                    Enqueue(Existing, false);
                }
                return Subscribe(Existing, CancellationToken);
            }
            if (Stopping) return Task.FromResult(new ShellIconLoadResult(GetCachedStock(Kind, Pixels), Retryable: false));

            var Request = new IconRequest(Key, Kind, Generation);
            Request.Result = WaitForResultAsync(Request);
            Pending[Key] = Request;
            // Cached thumbnails are cheap to probe on the icon lane; only a cache
            // miss is handed to the extraction lanes that can wait on codecs.
            Enqueue(Request, false);
            return Subscribe(Request, CancellationToken);
        }
    }

    // A null task means foreground work is still pending. The caller can retry
    // later without filling either work queue or occupying a second thumbnail worker.
    internal static Task<ShellIconLoadResult>? TryPrefetchThumbnail(string Path, int Size, long Stamp, CancellationToken Token)
    {
        Token.ThrowIfCancellationRequested();
        var Normalized = NormalizePath(Path);
        if (Normalized is null) return Task.FromResult(default(ShellIconLoadResult));
        var Key = new IconKey(Normalized, false, Size, false, true, Stamp);
        lock (Sync)
        {
            if (Stopping || TryGetCached(Key, out _, Promote: false))
                return Task.FromResult(default(ShellIconLoadResult));
            if (Pending.Count > 0 || QueuedPrefetch is not null || PrefetchRunning) return null;
            var Request = new IconRequest(Key, StockIconId.Document, Generation);
            Request.Result = Request.Completion.Task;
            Pending[Key] = QueuedPrefetch = Request;
            ThumbnailWorkAvailable.Release();
            return Subscribe(Request, Token);
        }
    }

    private static void Enqueue(IconRequest Request, bool ExtractThumbnail)
    {
        // Called under Sync. Discard canceled entries before evicting an active item.
        static void DropAbandoned(Queue<IconRequest> Source)
        {
            while (Source.Count > 0 && Source.Peek().Abandoned)
            {
                var Stale = Source.Dequeue();
                if (Pending.TryGetValue(Stale.Key, out var Current) && ReferenceEquals(Current, Stale)) Pending.Remove(Stale.Key);
                Stale.Completion.TrySetResult(new ShellIconLoadResult(GetCachedStock(Stale.Kind, Stale.Key.Size), Retryable: true));
            }
        }
        DropAbandoned(Queue);
        DropAbandoned(ThumbnailQueue);
        // Prefer newly-visible rows during virtualized scrolling, and mark evicted
        // items retryable so visible controls keep their icon and reload after the burst.
        if (Queue.Count + ThumbnailQueue.Count >= QueueCapacity)
        {
            var OldQueue = ThumbnailQueue.Count > 0 && (Queue.Count == 0 || ThumbnailQueue.Peek().CreatedAt <= Queue.Peek().CreatedAt) ? ThumbnailQueue : Queue;
            var Dropped = OldQueue.Dequeue();
            if (Pending.TryGetValue(Dropped.Key, out var Current) && ReferenceEquals(Current, Dropped)) Pending.Remove(Dropped.Key);
            Dropped.Completion.TrySetResult(new ShellIconLoadResult(GetCachedStock(Dropped.Kind, Dropped.Key.Size), Retryable: true));
        }
        if (ExtractThumbnail) { ThumbnailQueue.Enqueue(Request); ThumbnailWorkAvailable.Release(); }
        else { Queue.Enqueue(Request); WorkAvailable.Set(); }
    }

    // Cancellation belongs to a caller, not a shared native request. Recycled rows
    // abandon queued work only after its last subscriber has left.
    private static Task<ShellIconLoadResult> Subscribe(IconRequest Request, CancellationToken Cancellation)
    {
        Request.Consumers++;
        return Wait();
        async Task<ShellIconLoadResult> Wait()
        {
            try { return await Request.Result.WaitAsync(Cancellation).ConfigureAwait(false); }
            finally
            {
                lock (Sync)
                    if (--Request.Consumers == 0 && !Request.Started) Request.Abandoned = true;
            }
        }
    }

    /// <summary>Never calls the Shell or waits. May be null until asynchronous startup preheating finishes.</summary>
    public static ImageSource? GetFallbackIcon(bool IsDirectory, int Size = 16)
    {
        var Pixels = NormalizeSize(Size);
        var Kind = IsDirectory ? StockIconId.Folder : StockIconId.Document;
        lock (Sync)
        {
            var Cached = GetCachedStock(Kind, Pixels);
            if (GetCachedStock(Kind, Pixels, false) is not null) return Cached;
        }
        _ = GetIconAsync(null, IsDirectory, Pixels);
        lock (Sync) return GetCachedStock(Kind, Pixels);
    }

    /// <summary>Returns a previously-loaded generic system drive icon without performing filesystem I/O.</summary>
    public static ImageSource? GetDriveFallbackIcon(int Size = 16)
    {
        var Pixels = NormalizeSize(Size);
        lock (Sync) return GetCachedStock(StockIconId.FixedDrive, Pixels);
    }


    /// <summary>Refreshes path-specific icons. Cached thumbnails remain keyed by file modification time.</summary>
    public static void InvalidateCache()
    {
        lock (Sync)
        {
            Volatile.Write(ref Generation, Generation + 1);
            Cache.Clear();
            Recent.Clear();
            CacheBytes = 0;
            foreach (var Request in Pending.Values)
                Request.Completion.TrySetResult(new ShellIconLoadResult(GetCachedStock(Request.Kind, Request.Key.Size), Retryable: true));
            Pending.Clear();
            Queue.Clear();
            ThumbnailQueue.Clear();
            QueuedPrefetch = null;
        }
        // Subscribers may immediately enqueue fresh requests; never invoke them under the cache lock.
        CacheInvalidated?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Refreshes cached icons for one location (such as the Recycle Bin) without flushing unrelated entries.</summary>
    internal static void InvalidatePath(string? Path)
    {
        var Normalized = NormalizePath(Path);
        if (Normalized is null) return;
        lock (Sync)
        {
            ThumbnailCache.RemovePath(Normalized);
            foreach (var Key in Cache.Keys.Where(Entry => string.Equals(Entry.Path, Normalized, StringComparison.OrdinalIgnoreCase)).ToArray())
                if (Cache.Remove(Key, out var Node))
                {
                    CacheBytes = Math.Max(0, CacheBytes - Node.Value.Bytes);
                    Recent.Remove(Node);
                }
            foreach (var Key in Pending.Keys.Where(Entry => string.Equals(Entry.Path, Normalized, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                if (!Pending.Remove(Key, out var Request)) continue;
                Request.Abandoned = true;
                Request.Completion.TrySetResult(new ShellIconLoadResult(GetCachedStock(Request.Kind, Request.Key.Size), Retryable: true));
            }
        }
        PathInvalidated?.Invoke(null, Normalized);
    }

    internal static bool SameIconPath(string? Raw, string NormalizedTarget)
    {
        if (string.IsNullOrWhiteSpace(Raw)) return false;
        if (string.Equals(Raw, NormalizedTarget, StringComparison.OrdinalIgnoreCase)) return true;
        if (ShellLocations.IsVirtual(NormalizedTarget)) return false;
        return string.Equals(NormalizePath(Raw), NormalizedTarget, StringComparison.OrdinalIgnoreCase);
    }

    internal static ShellIconDiagnostics GetDiagnostics()
    {
        lock (Sync) return new(Cache.Count, Pending.Count, Queue.Count + ThumbnailQueue.Count + (QueuedPrefetch is null ? 0 : 1), Interlocked.Read(ref NativeRequestCount), StockCache.Count, CacheBytes);
    }

    internal static bool SetThumbnailFolder(object Owner, string? Path, bool IncludeSubfolders)
    {
        lock (Sync) return ThumbnailCache.SetFolder(Owner, Path, IncludeSubfolders);
    }

    internal static void TrimThumbnailCache()
    {
        lock (Sync) ThumbnailCache.Trim();
    }

    private static async Task<ShellIconLoadResult> WaitForResultAsync(IconRequest Request)
    {
        try
        {
            // A slow installed video provider must not leave a still-visible item
            // permanently showing a fallback after an arbitrary ten-second cutoff.
            return Request.Key.Thumbnail ? await Request.Completion.Task.ConfigureAwait(false)
                : await Request.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(RequestTimeoutMilliseconds)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Windows offers no safe cancellation for a running SHGetFileInfo call. Bound the caller's
            // wait while leaving at most one native call active; never spawn replacement threads.
            lock (Sync) return new ShellIconLoadResult(GetCachedStock(Request.Kind, Request.Key.Size), Retryable: true);
        }
    }

    private static void WorkerMain(bool Thumbnails)
    {
        var ComResult = CoInitializeEx(IntPtr.Zero, 0x2); // COINIT_APARTMENTTHREADED
        try
        {
            if (ComResult < 0) return;
            if (!Thumbnails) foreach (var Pixels in new[] { 16, 32, 256 })
                foreach (var Kind in new[] { StockIconId.Document, StockIconId.Folder, StockIconId.OpenFolder, StockIconId.FixedDrive })
                    LoadStockIcon(Kind, Pixels);

            while (true)
            {
                if (Thumbnails) ThumbnailWorkAvailable.Wait();
                IconRequest? Request;
                var RunningPrefetch = false;
                lock (Sync)
                {
                    if (Stopping) break;
                    var Requests = Thumbnails ? ThumbnailQueue : Queue;
                    Request = Requests.Count > 0 ? Requests.Dequeue() : null;
                    if (Request is null && Thumbnails && QueuedPrefetch is { } Prefetch)
                    {
                        Request = Prefetch;
                        QueuedPrefetch = null;
                        PrefetchRunning = RunningPrefetch = true;
                    }
                    if (Request is not null) Request.Started = true;
                }
                if (Request is null) { if (!Thumbnails) WorkAvailable.WaitOne(); continue; }
                BitmapSource? Icon = null;
                var Succeeded = false;
                var NeedsExtraction = false;
                var ExpiredInQueue = false;
                try
                {
                    ExpiredInQueue = !Request.Key.Thumbnail && Environment.TickCount64 - Request.CreatedAt > RequestTimeoutMilliseconds;
                    if (!Request.Abandoned && !ExpiredInQueue)
                    {
                        if (Thumbnails && AppMain.SmokeTest) Volatile.Read(ref BeforeThumbnailReadForTests)?.Invoke(Request.Key.Path);
                        if (Request.Key.Thumbnail && !Thumbnails)
                        {
                            Icon = ReadLargeIcon(Request.Key, CacheOnly: true);
                            NeedsExtraction = Icon is null;
                        }
                        else if (Request.Key.Path.Length > 0) Icon = ReadPathIcon(Request.Key);
                        Succeeded = Icon is not null;
                        if (!NeedsExtraction) Icon ??= LoadStockIcon(Request.Kind, Request.Key.Size);
                    }
                    else
                    {
                        lock (Sync) Icon = GetCachedStock(Request.Kind, Request.Key.Size);
                    }
                }
                catch (Exception Error) when (Error is not OutOfMemoryException and not StackOverflowException)
                {
                    Debug.WriteLine($"Shell icon retrieval failed: {Error.GetType().Name}");
                    lock (Sync) Icon = GetCachedStock(Request.Kind, Request.Key.Size);
                }
                lock (Sync)
                {
                    if (RunningPrefetch) PrefetchRunning = false;
                    if (NeedsExtraction && Request.Consumers == 0) Request.Abandoned = true;
                    if (NeedsExtraction && !Request.Abandoned && Request.Consumers > 0 && Request.Generation == Generation && !Stopping)
                    {
                        Request.Started = false;
                        Enqueue(Request, true);
                        continue;
                    }
                    if (Pending.TryGetValue(Request.Key, out var Current) && ReferenceEquals(Current, Request))
                        Pending.Remove(Request.Key);
                    if (!Request.Abandoned && !ExpiredInQueue && Request.Key.Path.Length > 0 && Request.Generation == Generation)
                    {
                        if (Request.Key.Thumbnail && Succeeded && Icon is not null)
                            ThumbnailCache.Add(Request.Key, Icon);
                        else AddCached(Request.Key, Icon, Succeeded ? CacheLifetimeMilliseconds : FailureLifetimeMilliseconds);
                    }
                }
                Request.Completion.TrySetResult(new ShellIconLoadResult(Icon, Retryable: ExpiredInQueue));
            }
        }
        catch (Exception Error) when (Error is not OutOfMemoryException and not StackOverflowException)
        {
            Debug.WriteLine($"Shell icon worker stopped: {Error.GetType().Name}");
        }
        finally
        {
            // If COM initialization or a lane itself fails, finish every waiter
            // with a fallback rather than leave visible previews waiting forever.
            lock (Sync)
            {
                Stopping = true;
                foreach (var Request in Pending.Values)
                    Request.Completion.TrySetResult(new ShellIconLoadResult(GetCachedStock(Request.Kind, Request.Key.Size), Retryable: false));
                Pending.Clear(); Queue.Clear(); ThumbnailQueue.Clear(); QueuedPrefetch = null;
            }
            WorkAvailable.Set();
            ThumbnailWorkAvailable.Release(ThumbnailWorkerCount);
            if (ComResult >= 0) CoUninitialize();
        }
    }

    private static BitmapSource? ReadPathIcon(IconKey Key)
    {
        if (ShellLocations.IsVirtual(Key.Path))
        {
            var List = ShellLocations.IsComputer(Key.Path) ? ShellLocations.ComputerIdList() : ShellLocations.RecycleBinIdList();
            var RecycleInfo = new ShellFileInfo { DisplayName = string.Empty, TypeName = string.Empty };
            try
            {
                Interlocked.Increment(ref NativeRequestCount);
                var RecycleFlags = FileInfoFlags.Icon | (FileInfoFlags)8; // SHGFI_PIDL reads the actual virtual folder's icon.
                if (Key.Size <= 16) RecycleFlags |= FileInfoFlags.SmallIcon;
                var RecycleResult = SHGetFileInfoIdList(List, 0, ref RecycleInfo, (uint)Marshal.SizeOf<ShellFileInfo>(), RecycleFlags);
                return RecycleResult != IntPtr.Zero && RecycleInfo.Icon != IntPtr.Zero ? CopyIcon(RecycleInfo.Icon, Key.Size) : null;
            }
            finally
            {
                if (RecycleInfo.Icon != IntPtr.Zero) DestroyIcon(RecycleInfo.Icon);
                Marshal.FreeCoTaskMem(List);
            }
        }
        // This metadata check also stays on the STA worker. Missing or inaccessible paths use stock icons.
        try { File.GetAttributes(Key.Path); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
        if (Key.Size > 32 && ReadLargeIcon(Key) is { } Large) return Large;
        var Info = new ShellFileInfo { DisplayName = string.Empty, TypeName = string.Empty };
        // Version-control and sync overlays belong to external Shell extensions and may be stale.
        // We do not verify their status, so request the base icon; add only shortcut arrows below.
        var Flags = FileInfoFlags.Icon;
        if (Key.Size <= 16) Flags |= FileInfoFlags.SmallIcon;
        if (Key.OpenFolder) Flags |= FileInfoFlags.OpenIcon;
        if (string.Equals(System.IO.Path.GetExtension(Key.Path), ".lnk", StringComparison.OrdinalIgnoreCase)) Flags |= FileInfoFlags.LinkOverlay;
        try
        {
            Interlocked.Increment(ref NativeRequestCount);
            var Result = SHGetFileInfo(Key.Path, 0, ref Info, (uint)Marshal.SizeOf<ShellFileInfo>(), Flags);
            return Result != IntPtr.Zero && Info.Icon != IntPtr.Zero ? CopyIcon(Info.Icon, Key.Size) : null;
        }
        finally
        {
            if (Info.Icon != IntPtr.Zero) DestroyIcon(Info.Icon);
        }
    }

    private static BitmapSource? LoadStockIcon(StockIconId Kind, int Size)
    {
        lock (Sync)
            if (GetCachedStock(Kind, Size, false) is { } Cached) return Cached;
        var Info = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>(), Path = string.Empty };
        var Flags = StockIconFlags.Icon | StockIconFlags.SystemImageIndex | (Size <= 16 ? StockIconFlags.SmallIcon : StockIconFlags.LargeIcon);
        try
        {
            Interlocked.Increment(ref NativeRequestCount);
            if (SHGetStockIconInfo(Kind, Flags, ref Info) < 0 || Info.Icon == IntPtr.Zero) return null;
            var Bitmap = (Size > 32 ? ReadSystemIcon(Info.SystemImageIndex, Size) : null) ?? CopyIcon(Info.Icon, Size);
            lock (Sync) StockCache[new StockKey(Kind, Size)] = Bitmap;
            return Bitmap;
        }
        finally
        {
            if (Info.Icon != IntPtr.Zero) DestroyIcon(Info.Icon);
        }
    }

    private static BitmapSource? ReadLargeIcon(IconKey Key, bool CacheOnly = false)
    {
        object? Item = null;
        IntPtr Bitmap = IntPtr.Zero;
        try
        {
            var Id = typeof(IShellItemImageFactory).GUID;
            Interlocked.Increment(ref NativeRequestCount);
            if (SHCreateItemFromParsingName(Key.Path, IntPtr.Zero, ref Id, out Item) < 0 || Item is not IShellItemImageFactory Factory) return null;
            // RESIZETOFIT allows Windows' installed image/video thumbnail providers.
            // Respect Explorer's global “Always show icons, never thumbnails” setting.
            var Thumbnails = Key.Thumbnail;
            if (Thumbnails)
            {
                using var Preferences = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                Thumbnails = Preferences?.GetValue("IconsOnly") is not int IconsOnly || IconsOnly == 0;
            }
            // Let WPF downsample reasonably sized artwork rather than asking the Shell
            // for a low-quality GDI stretch, but cap oversized bitmaps (>256px) so
            // full-resolution thumbnails never pin megabytes each in the icon cache.
            var Flags = 1u | (Thumbnails ? CacheOnly ? 0x18u : 0u : 4u);
            if (Factory.GetImage(new NativeIconSize { Width = Key.Size, Height = Key.Size }, Flags, out Bitmap) < 0 || Bitmap == IntPtr.Zero) return null;
            BitmapSource Image = Imaging.CreateBitmapSourceFromHBitmap(Bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var MaxSide = Math.Max(Image.PixelWidth, Image.PixelHeight);
            var Limit = Math.Max(Key.Size, 256);
            if (MaxSide > Limit)
            {
                var Scale = (double)Limit / MaxSide;
                var Scaled = new TransformedBitmap(Image, new ScaleTransform(Scale, Scale));
                var Materialized = new WriteableBitmap(Scaled);
                Materialized.Freeze();
                return Materialized;
            }
            Image.Freeze();
            return Image;
        }
        catch (COMException) { return null; }
        finally
        {
            if (Bitmap != IntPtr.Zero) DeleteObject(Bitmap);
            if (Item is not null && Marshal.IsComObject(Item)) Marshal.FinalReleaseComObject(Item);
        }
    }

    private static BitmapSource? ReadSystemIcon(int Index, int Size)
    {
        IImageList? Images = null;
        IntPtr Icon = IntPtr.Zero;
        try
        {
            var Id = typeof(IImageList).GUID;
            // Jumbo contains the native 256px artwork, not a stretched 32px HICON.
            if (SHGetImageList(Size > 48 ? 4 : 2, ref Id, out Images) < 0 || Images is null
                || Images.GetIcon(Index, 1, out Icon) < 0 || Icon == IntPtr.Zero) return null;
            return CopyIcon(Icon, Size);
        }
        finally
        {
            if (Icon != IntPtr.Zero) DestroyIcon(Icon);
            if (Images is not null) Marshal.FinalReleaseComObject(Images);
        }
    }

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr Image, IntPtr Mask, out int Index);
        [PreserveSig] int ReplaceIcon(int Index, IntPtr Icon, out int NewIndex);
        [PreserveSig] int SetOverlayImage(int Image, int Overlay);
        [PreserveSig] int Replace(int Index, IntPtr Image, IntPtr Mask);
        [PreserveSig] int AddMasked(IntPtr Image, uint Color, out int Index);
        [PreserveSig] int Draw(IntPtr Parameters);
        [PreserveSig] int Remove(int Index);
        [PreserveSig] int GetIcon(int Index, uint Flags, out IntPtr Icon);
    }
    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetImageList(int ImageList, ref Guid InterfaceId, [MarshalAs(UnmanagedType.Interface)] out IImageList? Images);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIconSize { public int Width; public int Height; }
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeIconSize Size, uint Flags, out IntPtr Bitmap);
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string Path, IntPtr Context, ref Guid InterfaceId, [MarshalAs(UnmanagedType.Interface)] out object? Item);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr Object);

    private static BitmapSource CopyIcon(IntPtr Icon, int Size)
    {
        var Bitmap = Imaging.CreateBitmapSourceFromHIcon(Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(Size, Size));
        Bitmap.Freeze();
        return Bitmap;
    }

    // All cache helpers are called while holding Sync. No Shell call occurs inside the cache lock.
    private static BitmapSource? GetCachedStock(StockIconId Kind, int Size, bool AllowOtherSize = true)
    {
        if (StockCache.TryGetValue(new StockKey(Kind, Size), out var Exact)) return Exact;
        if (!AllowOtherSize) return null;
        BitmapSource? Larger = null;
        var LargerSize = int.MaxValue;
        foreach (var Entry in StockCache)
            if (Entry.Key.Kind == Kind && Entry.Key.Size >= Size && Entry.Key.Size < LargerSize) { Larger = Entry.Value; LargerSize = Entry.Key.Size; }
        if (Larger is not null) return Larger;
        if (StockCache.TryGetValue(new StockKey(Kind, Size <= 16 ? 16 : 32), out var Standard)) return Standard;
        return StockCache.TryGetValue(new StockKey(Kind, 16), out var Small) ? Small : null;
    }

    private static bool TryGetCached(IconKey Key, out BitmapSource? Icon, bool Promote = true)
    {
        if (Key.Thumbnail && ThumbnailCache.TryGet(Key, Promote, out Icon)) return true;
        Icon = null;
        if (!Cache.TryGetValue(Key, out var Node)) return false;
        if (Node.Value.ExpiresAt < Environment.TickCount64)
        {
            CacheBytes = Math.Max(0, CacheBytes - Node.Value.Bytes);
            Recent.Remove(Node);
            Cache.Remove(Key);
            return false;
        }
        if (Promote)
        {
            Recent.Remove(Node);
            Recent.AddFirst(Node);
        }
        Icon = Node.Value.Icon;
        return true;
    }

    private static long EstimateBytes(BitmapSource? Icon) => Icon is null ? 0 : (long)Icon.PixelWidth * Icon.PixelHeight * 4L;

    private static void AddCached(IconKey Key, BitmapSource? Icon, long Lifetime)
    {
        var Now = Environment.TickCount64;
        if (Cache.Remove(Key, out var Existing))
        {
            CacheBytes = Math.Max(0, CacheBytes - Existing.Value.Bytes);
            Recent.Remove(Existing);
        }
        // Purge expired tail entries before admitting new bitmaps.
        while (Recent.Last is { } Expired && Expired.Value.ExpiresAt < Now)
        {
            Recent.RemoveLast();
            Cache.Remove(Expired.Value.Key);
            CacheBytes = Math.Max(0, CacheBytes - Expired.Value.Bytes);
        }
        var Bytes = EstimateBytes(Icon);
        var Node = Recent.AddFirst(new CacheEntry(Key, Icon, Now + Lifetime, Bytes));
        Cache[Key] = Node;
        CacheBytes += Bytes;
        while ((Cache.Count > CacheCapacity || CacheBytes > CacheByteBudget) && Cache.Count > 1 && Recent.Last is { } Oldest)
        {
            Recent.RemoveLast();
            Cache.Remove(Oldest.Value.Key);
            CacheBytes = Math.Max(0, CacheBytes - Oldest.Value.Bytes);
        }
    }

    private static int NormalizeSize(int Size) => Math.Clamp(Size, 8, 256);

    private static string? NormalizePath(string? Path)
    {
        if (ShellLocations.IsRecycleBin(Path)) return ShellLocations.RecycleBin;
        if (ShellLocations.IsComputer(Path)) return ShellLocations.Computer;
        if (string.IsNullOrWhiteSpace(Path) || Path.Length > 32767) return null;
        try { return System.IO.Path.GetFullPath(Path); }
        catch (Exception Error) when (Error is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static StockIconId GetStockKind(string? Path, bool IsDirectory, bool OpenFolder)
    {
        if (!IsDirectory) return StockIconId.Document;
        if (Path is not null && string.Equals(Path.TrimEnd('\\', '/'), System.IO.Path.GetPathRoot(Path)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return StockIconId.FixedDrive;
        return OpenFolder ? StockIconId.OpenFolder : StockIconId.Folder;
    }

    internal sealed record IconKey(string Path, bool IsDirectory, int Size, bool OpenFolder, bool Thumbnail, long ThumbnailStamp);
    // Open folders can exceed the budget until navigation releases their previews.
    // The Shell service holds Sync during all access to this cache.
    internal sealed class ThumbnailMemoryCache(long ByteBudget)
    {
        private sealed record Entry(IconKey Key, BitmapSource Image, long Bytes);
        private readonly Dictionary<IconKey, LinkedListNode<Entry>> Entries = new();
        private readonly LinkedList<Entry> Recency = new();
        private readonly Dictionary<object, (string Prefix, bool IncludeSubfolders)> Folders = new();
        internal long Bytes { get; private set; }

        internal bool SetFolder(object Owner, string? Path, bool IncludeSubfolders)
        {
            if (Path is null) return this.Folders.Remove(Owner);
            var Prefix = Path.TrimEnd('\\', '/') + '\\';
            var Changed = this.Folders.TryGetValue(Owner, out var Previous)
                && !string.Equals(Previous.Prefix, Prefix, StringComparison.OrdinalIgnoreCase);
            this.Folders[Owner] = (Prefix, IncludeSubfolders);
            return Changed;
        }

        internal bool TryGet(IconKey Key, bool Promote, out BitmapSource? Image)
        {
            Image = null;
            if (!this.Entries.TryGetValue(Key, out var Node)) return false;
            if (Promote)
            {
                this.Recency.Remove(Node);
                this.Recency.AddFirst(Node);
            }
            Image = Node.Value.Image;
            return true;
        }

        internal void Add(IconKey Key, BitmapSource Image)
        {
            var Bytes = (long)Image.PixelWidth * Image.PixelHeight * Math.Max(32, Image.Format.BitsPerPixel) / 8
                + 256 + Key.Path.Length * sizeof(char);
            this.Entries.TryGetValue(Key, out var Existing);
            // A read already in progress can finish after the user leaves. Keep
            // that result only if it still fits or another view needs it.
            if (this.Bytes - (Existing?.Value.Bytes ?? 0) + Bytes > ByteBudget && !this.IsInOpenFolder(Key.Path)) return;
            if (Existing is not null) this.Remove(Existing);
            this.Entries.Add(Key, this.Recency.AddFirst(new Entry(Key, Image, Bytes)));
            this.Bytes += Bytes;
        }

        internal void Trim()
        {
            var Node = this.Recency.Last;
            while (this.Bytes > ByteBudget && Node is not null)
            {
                var Previous = Node.Previous;
                if (!this.IsInOpenFolder(Node.Value.Key.Path)) this.Remove(Node);
                Node = Previous;
            }
        }

        private bool IsInOpenFolder(string Path)
        {
            foreach (var (Prefix, IncludeSubfolders) in this.Folders.Values)
                if (Path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                    && (IncludeSubfolders || Path.AsSpan(Prefix.Length).IndexOf('\\') < 0))
                    return true;
            return false;
        }

        internal void RemovePath(string Path)
        {
            foreach (var Node in this.Entries.Values.Where(Node =>
                string.Equals(Node.Value.Key.Path, Path, StringComparison.OrdinalIgnoreCase)).ToArray())
                this.Remove(Node);
        }

        private void Remove(LinkedListNode<Entry> Node)
        {
            this.Entries.Remove(Node.Value.Key);
            this.Recency.Remove(Node);
            this.Bytes -= Node.Value.Bytes;
        }
    }

    private sealed record StockKey(StockIconId Kind, int Size);
    private sealed record CacheEntry(IconKey Key, BitmapSource? Icon, long ExpiresAt, long Bytes);
    private sealed class IconRequest(IconKey Key, StockIconId Kind, long Generation)
    {
        public IconKey Key { get; } = Key;
        public StockIconId Kind { get; } = Kind;
        public long Generation { get; } = Generation;
        public long CreatedAt { get; } = Environment.TickCount64;
        public int Consumers;
        public bool Started;
        public bool Abandoned;
        public TaskCompletionSource<ShellIconLoadResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ShellIconLoadResult> Result { get; set; } = Task.FromResult(new ShellIconLoadResult(null, Retryable: false));
    }

    internal readonly record struct ShellIconLoadResult(ImageSource? Image, bool Retryable);
    internal sealed record ShellIconDiagnostics(int CacheCount, int PendingCount, int QueuedCount, long NativeRequestCount, int StockCacheCount, long CacheBytes = 0);

    [Flags]
    private enum FileInfoFlags : uint { SmallIcon = 0x1, OpenIcon = 0x2, Icon = 0x100, LinkOverlay = 0x8000 }
    [Flags]
    private enum StockIconFlags : uint { LargeIcon = 0, SmallIcon = 0x1, Icon = 0x100, SystemImageIndex = 0x4000 }
    // Documented SHSTOCKICONID identifiers; these are not DLL resource indexes.
    private enum StockIconId : uint { Document = 0, Folder = 3, OpenFolder = 4, FixedDrive = 8 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint Size;
        public IntPtr Icon;
        public int SystemImageIndex;
        public int IconIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string Path, uint FileAttributes, ref ShellFileInfo Info, uint Size, FileInfoFlags Flags);
    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoIdList(IntPtr Path, uint FileAttributes, ref ShellFileInfo Info, uint Size, FileInfoFlags Flags);
    [DllImport("shell32.dll", EntryPoint = "SHGetStockIconInfo", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(StockIconId Kind, StockIconFlags Flags, ref StockIconInfo Info);
    [DllImport("user32.dll", EntryPoint = "DestroyIcon")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr Icon);
    [DllImport("ole32.dll", EntryPoint = "CoInitializeEx")]
    private static extern int CoInitializeEx(IntPtr Reserved, uint Flags);
    [DllImport("ole32.dll", EntryPoint = "CoUninitialize")]
    private static extern void CoUninitialize();
}
