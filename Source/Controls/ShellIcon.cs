using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Globalization;
using CDir.Localization;
using CDir.Models;
using CDir.Services;

namespace CDir.Controls;

/// <summary>Loads a Windows Shell icon without blocking navigation or recycled item containers.</summary>
public sealed class ShellIcon : FrameworkElement
{
    // The icon slot is sized by the view. A decoded image may have a different
    // aspect ratio, but publishing it only invalidates that slot's rendering.
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(ShellIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    internal static readonly DependencyProperty DeferPathRequestsProperty = DependencyProperty.RegisterAttached(
        "DeferPathRequests", typeof(bool), typeof(ShellIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits, (Target, Args) =>
        {
            if (!(bool)Args.NewValue && Target is ShellIcon { NeedsRefresh: true } Icon) Icon.QueueRefresh();
        }));

    public static readonly DependencyProperty IsInFileViewportProperty = DependencyProperty.RegisterAttached(
        "IsInFileViewport", typeof(bool), typeof(ShellIcon),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, (Target, Args) =>
        {
            if (Target is not ShellIcon { IsLoaded: true } Icon) return;
            Icon.NeedsRefresh = true;
            Icon.RetryCount = 0;
            if ((bool)Args.NewValue && Icon.IsVisible) Icon.QueueRefresh();
            else Icon.CancelLoad();
        }));

    public static bool GetIsInFileViewport(DependencyObject Target) => (bool)Target.GetValue(IsInFileViewportProperty);
    public static void SetIsInFileViewport(DependencyObject Target, bool Value) => Target.SetValue(IsInFileViewportProperty, Value);

    internal static readonly DependencyProperty ThumbnailLoadModeProperty = DependencyProperty.RegisterAttached(
        "ThumbnailLoadMode", typeof(ShellIconService.ThumbnailLoadMode), typeof(ShellIcon),
        new FrameworkPropertyMetadata(default(ShellIconService.ThumbnailLoadMode), FrameworkPropertyMetadataOptions.Inherits,
            (Target, _) =>
            {
                if (Target is ShellIcon { IsLoaded: true, ShowThumbnails: true, IsDirectory: false } Icon
                    && (Icon.NeedsRefresh || Icon.PendingLoad is not null))
                    Icon.QueueRefresh();
            }));

    public static readonly DependencyProperty VersionStatusProperty = DependencyProperty.Register(
        nameof(VersionStatus), typeof(VersionStatus), typeof(ShellIcon),
        new FrameworkPropertyMetadata(VersionStatus.None, FrameworkPropertyMetadataOptions.AffectsRender, VersionStatusChanged));
    public VersionStatus VersionStatus { get => (VersionStatus)GetValue(VersionStatusProperty); set => SetValue(VersionStatusProperty, value); }
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register(
        nameof(Path), typeof(string), typeof(ShellIcon), new PropertyMetadata(null, IconPropertyChanged));
    public static readonly DependencyProperty IsDirectoryProperty = DependencyProperty.Register(
        nameof(IsDirectory), typeof(bool), typeof(ShellIcon), new PropertyMetadata(false, IconPropertyChanged));
    public static readonly DependencyProperty IsDriveProperty = DependencyProperty.Register(
        nameof(IsDrive), typeof(bool), typeof(ShellIcon), new PropertyMetadata(false, IconPropertyChanged));
    public static readonly DependencyProperty OpenFolderProperty = DependencyProperty.Register(
        nameof(OpenFolder), typeof(bool), typeof(ShellIcon), new PropertyMetadata(false, IconPropertyChanged));
    public static readonly DependencyProperty HideWhenEmptyProperty = DependencyProperty.Register(
        nameof(HideWhenEmpty), typeof(bool), typeof(ShellIcon), new PropertyMetadata(false, IconPropertyChanged));
    public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
        nameof(IconSize), typeof(int), typeof(ShellIcon),
        new FrameworkPropertyMetadata(16, FrameworkPropertyMetadataOptions.AffectsMeasure, IconPropertyChanged),
        Value => Value is int Size && Size is >= 8 and <= 256);

    public static readonly DependencyProperty ShowThumbnailsProperty = DependencyProperty.Register(nameof(ShowThumbnails), typeof(bool), typeof(ShellIcon), new PropertyMetadata(false, IconPropertyChanged));
    public bool ShowThumbnails { get => (bool)GetValue(ShowThumbnailsProperty); set => SetValue(ShowThumbnailsProperty, value); }
    public static readonly DependencyProperty ThumbnailStampProperty = DependencyProperty.Register(nameof(ThumbnailStamp), typeof(long), typeof(ShellIcon), new PropertyMetadata(0L, IconPropertyChanged));
    public long ThumbnailStamp { get => (long)GetValue(ThumbnailStampProperty); set => SetValue(ThumbnailStampProperty, value); }
    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }
    public bool IsDirectory { get => (bool)GetValue(IsDirectoryProperty); set => SetValue(IsDirectoryProperty, value); }
    public bool IsDrive { get => (bool)GetValue(IsDriveProperty); set => SetValue(IsDriveProperty, value); }
    public bool OpenFolder { get => (bool)GetValue(OpenFolderProperty); set => SetValue(OpenFolderProperty, value); }
    public bool HideWhenEmpty { get => (bool)GetValue(HideWhenEmptyProperty); set => SetValue(HideWhenEmptyProperty, value); }
    public int IconSize { get => (int)GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }

    private CancellationTokenSource? PendingLoad;
    private int LoadVersion;
    private bool RefreshQueued;
    private bool NeedsRefresh;
    private long LoadedGeneration = -1;
    private int RetryCount;
    private IconIdentity? DisplayedIdentity;
    private sealed record IconIdentity(string? Path, bool IsDirectory, bool IsDrive, bool Thumbnails);
    private static readonly object BadgeSync = new();
    private static readonly Dictionary<(VersionState State, bool Pending, double Size, double Dpi), DrawingGroup> BadgeDrawings = [];
    private static readonly Typeface BadgeTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    internal static int RasterSize(int Pixels) => Pixels switch
    {
        <= 32 => Pixels, <= 48 => 48, <= 64 => 64,
        <= 96 => 96, <= 128 => 128, <= 192 => 192, _ => 256
    };

    internal static int RasterSize(int Dips, DpiScale Dpi) =>
        RasterSize(Math.Clamp((int)Math.Ceiling(Dips * Dpi.DpiScaleX), 8, 256));

    public ShellIcon()
    {
        this.SnapsToDevicePixels = true;
        this.UseLayoutRounding = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        this.Loaded += (_, _) =>
        {
            ShellIconService.CacheInvalidated -= this.CacheInvalidated;
            ShellIconService.CacheInvalidated += this.CacheInvalidated;
            ShellIconService.PathInvalidated -= this.PathInvalidated;
            ShellIconService.PathInvalidated += this.PathInvalidated;
            LanguageService.LanguageChanged -= this.VersionLanguageChanged;
            LanguageService.LanguageChanged += this.VersionLanguageChanged;
            this.NeedsRefresh = true;
            this.RetryCount = 0;
            if (this.IsVisible) this.QueueRefresh();
            this.UpdateVersionTooltip();
        };
        this.Unloaded += (_, _) =>
        {
            ShellIconService.CacheInvalidated -= this.CacheInvalidated;
            ShellIconService.PathInvalidated -= this.PathInvalidated;
            LanguageService.LanguageChanged -= this.VersionLanguageChanged;
            this.CancelLoad();
        };
        this.IsVisibleChanged += (_, _) =>
        {
            if (!this.IsVisible) { this.CancelLoad(); return; }
            if (this.IsLoaded && (this.NeedsRefresh || this.LoadedGeneration != ShellIconService.CurrentGeneration
                || this.Source is null && !(this.HideWhenEmpty && string.IsNullOrWhiteSpace(this.Path))))
            {
                this.RetryCount = 0;
                this.QueueRefresh();
            }
        };
    }

    private static void IconPropertyChanged(DependencyObject Target, DependencyPropertyChangedEventArgs E)
    {
        if (Target is not ShellIcon { IsLoaded: true } Icon) return;
        // A folder timestamp (or a file in Details view) cannot change a thumbnail.
        if (E.Property == ThumbnailStampProperty && (!Icon.ShowThumbnails || Icon.IsDirectory || Icon.IconSize <= 16)) return;
        if (E.Property == IconSizeProperty && E.OldValue is int OldSize && E.NewValue is int NewSize && OldSize > 32 && NewSize > 32)
        {
            var Scale = VisualTreeHelper.GetDpi(Icon).DpiScaleX;
            if (RasterSize(Math.Clamp((int)Math.Ceiling(OldSize * Scale), 8, 256))
                == RasterSize(Math.Clamp((int)Math.Ceiling(NewSize * Scale), 8, 256))) return;
        }
        Icon.NeedsRefresh = true;
        Icon.RetryCount = 0;
        if (Icon.IsVisible) Icon.QueueRefresh();
        else Icon.CancelLoad();
        Icon.UpdateVersionTooltip();
    }

    private static void VersionStatusChanged(DependencyObject Target, DependencyPropertyChangedEventArgs E) => ((ShellIcon)Target).UpdateVersionTooltip();
    private void VersionLanguageChanged(object? Sender, EventArgs E) => this.UpdateVersionTooltip();
    private void UpdateVersionTooltip() => ToolTip = this.VersionStatus.State == VersionState.None ? null : this.Path + Environment.NewLine + this.VersionStatus.Description;

    protected override Size MeasureOverride(Size Available) =>
        new(Math.Min(Available.Width, this.IconSize), Math.Min(Available.Height, this.IconSize));

    protected override void OnRender(DrawingContext Context)
    {
        base.OnRender(Context);
        if (this.Source is { Width: > 0, Height: > 0 } Image)
        {
            var Scale = Math.Min(ActualWidth / Image.Width, ActualHeight / Image.Height);
            var Width = Image.Width * Scale;
            var Height = Image.Height * Scale;
            Context.DrawImage(Image, new Rect((ActualWidth - Width) / 2, (ActualHeight - Height) / 2, Width, Height));
        }
        var State = this.VersionStatus.State;
        if (State == VersionState.None || ActualWidth < 8 || ActualHeight < 8) return;
        var IconExtent = Math.Min(ActualWidth, ActualHeight);
        var Size = Math.Min(IconExtent, Math.Max(10, IconExtent / 4));
        var Key = (State, State == VersionState.Unknown && string.IsNullOrEmpty(this.VersionStatus.Error), Size, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        DrawingGroup Badge;
        lock (BadgeSync)
        {
            if (!BadgeDrawings.TryGetValue(Key, out Badge!))
            {
                Badge = CreateBadge(State, Key.Item2, Size, Key.Item4);
                if (BadgeDrawings.Count >= 512) BadgeDrawings.Clear();
                BadgeDrawings[Key] = Badge;
            }
        }
        Context.PushTransform(new TranslateTransform(ActualWidth - Size, ActualHeight - Size));
        Context.DrawDrawing(Badge);
        Context.Pop();
    }

    private static DrawingGroup CreateBadge(VersionState State, bool Pending, double Size, double Dpi)
    {
        var Drawing = new DrawingGroup();
        using (var Context = Drawing.Open()) DrawBadge(Context, State, Pending, Size, Dpi);
        Drawing.Freeze();
        return Drawing;
    }

    private static void DrawBadge(DrawingContext Context, VersionState State, bool Pending, double Size, double Dpi)
    {
        var (Glyph, Color) = State switch
        {
            VersionState.Clean => ("✓", "#25854B"),
            VersionState.Modified => ("!", "#C94B35"),
            VersionState.Conflict => ("×", "#BE2737"),
            VersionState.Added => ("+", "#25854B"),
            VersionState.Deleted => ("−", "#C94B35"),
            VersionState.Renamed => ("↗", "#386ECB"),
            VersionState.Untracked => ("?", "#386ECB"),
            VersionState.Ignored => ("−", "#8993A1"),
            _ => ("?", "#8993A1")
        };
        // Keep compact list/tree badges readable, and scale the whole vector
        // badge with the displayed icon or thumbnail in larger views.
        var Center = new Point(Size / 2, Size / 2);
        Context.DrawEllipse((Brush)new BrushConverter().ConvertFromString(Color)!, new Pen(Brushes.White, Size * 0.08), Center, Size / 2, Size / 2);
        if (Pending)
        {
            // Draw the pending ellipsis as geometry so all three dots remain
            // legible in a 16px icon, independently of the installed font.
            for (var Index = -1; Index <= 1; Index++)
                Context.DrawEllipse(Brushes.White, null, new Point(Center.X + Index * Size * 0.22, Center.Y + Size * 0.1), Size * 0.075, Size * 0.075);
            return;
        }
        var Text = new FormattedText(Glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            BadgeTypeface, Size * 0.8, Brushes.White, Dpi);
        Context.DrawText(Text, new Point(Center.X - Text.Width / 2, Center.Y - Text.Height / 2 - Size * 0.02));
    }

    protected override void OnDpiChanged(DpiScale OldDpi, DpiScale NewDpi)
    {
        base.OnDpiChanged(OldDpi, NewDpi);
        this.NeedsRefresh = true;
        this.RetryCount = 0;
        if (this.IsLoaded && this.IsVisible) this.QueueRefresh();
    }

    private void CacheInvalidated(object? Sender, EventArgs E)
    {
        void Handle()
        {
            if (!this.IsLoaded) return;
            this.NeedsRefresh = true;
            this.RetryCount = 0;
            if (this.IsVisible) this.QueueRefresh();
            else this.CancelLoad();
        }
        if (this.Dispatcher.CheckAccess()) Handle();
        else if (!this.Dispatcher.HasShutdownStarted) this.Dispatcher.BeginInvoke(Handle);
    }

    private void PathInvalidated(object? Sender, string InvalidatedPath)
    {
        void Handle()
        {
            if (!this.IsLoaded || !ShellIconService.SameIconPath(this.Path, InvalidatedPath)) return;
            this.NeedsRefresh = true;
            this.RetryCount = 0;
            if (this.IsVisible) this.QueueRefresh();
            else this.CancelLoad();
        }
        if (this.Dispatcher.CheckAccess()) Handle();
        else if (!this.Dispatcher.HasShutdownStarted) this.Dispatcher.BeginInvoke(Handle);
    }

    private void QueueRefresh()
    {
        this.CancelLoad();
        if (!this.IsLoaded || !this.IsVisible || !GetIsInFileViewport(this)) return;
        if (this.RefreshQueued) return;
        this.RefreshQueued = true;
        this.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            this.RefreshQueued = false;
            if (this.IsLoaded && this.IsVisible) this.RefreshIcon();
        });
    }

    private void CancelLoad()
    {
        this.LoadVersion++;
        this.PendingLoad?.Cancel();
        this.PendingLoad?.Dispose();
        this.PendingLoad = null;
    }

    private async void RefreshIcon()
    {
        this.CancelLoad();
        if (!this.IsLoaded || !this.IsVisible || !GetIsInFileViewport(this)) return;
        if (this.HideWhenEmpty && string.IsNullOrWhiteSpace(this.Path))
        {
            this.Source = null;
            this.DisplayedIdentity = null;
            this.NeedsRefresh = false;
            this.LoadedGeneration = ShellIconService.CurrentGeneration;
            this.RetryCount = 0;
            return;
        }
        var Version = this.LoadVersion;
        var Generation = ShellIconService.CurrentGeneration;
        var PixelSize = RasterSize(this.IconSize, VisualTreeHelper.GetDpi(this));
        var Fallback = this.IsDrive
            ? ShellIconService.GetDriveFallbackIcon(PixelSize)
            : ShellIconService.GetFallbackIcon(this.IsDirectory, PixelSize);
        var Thumbnails = this.ShowThumbnails && !this.IsDirectory && PixelSize > 32 && this.IconSize > 16;
        // Retain the same path's icon across open/closed folder state and cache
        // invalidations so Quick Access and tree folders never flash to stock icons.
        var Identity = new IconIdentity(this.Path, this.IsDirectory, this.IsDrive, Thumbnails);
        var RetainImage = this.Source is not null && this.DisplayedIdentity == Identity;
        if ((bool)this.GetValue(DeferPathRequestsProperty))
        {
            if (!RetainImage) this.Source = Fallback;
            // The displayed identity still belongs to the old path. Leave it
            // unset for the fallback so the settled row requests its own icon.
            if (!RetainImage) this.DisplayedIdentity = null;
            this.NeedsRefresh = true;
            return;
        }
        var Cancellation = new CancellationTokenSource();
        this.PendingLoad = Cancellation;
        var Mode = Thumbnails ? (ShellIconService.ThumbnailLoadMode)this.GetValue(ThumbnailLoadModeProperty) : default;
        this.DisplayedIdentity = Identity;
        try
        {
            var Pending = ShellIconService.GetIconResultAsync(this.Path, this.IsDirectory, PixelSize, this.OpenFolder,
                Thumbnails, this.ThumbnailStamp, Cancellation.Token, Mode);
            // A cache hit paints immediately, without flashing a generic icon.
            if (Pending.IsCompletedSuccessfully)
            {
                if (this.IsLoaded && this.IsVisible && Version == this.LoadVersion)
                    this.ApplyLoadResult(Pending.Result, Fallback, RetainImage, Generation, Version, Mode.CacheOnly);
                return;
            }
            // Keep a same-file image while refreshing its timestamp/size. Falling
            // back to a square stock icon can resize a wide preview and shift its
            // neighboring text on every external write. Recycled paths still clear.
            if (!RetainImage) this.Source = Fallback;
            if (Thumbnails && !Mode.CacheOnly && !RetainImage)
            {
                // The fast icon lane provides a sharp associated-type icon while
                // the independent preview workers wait for a media provider.
                var Default = ShellIconService.GetIconResultAsync(this.Path, this.IsDirectory, PixelSize, this.OpenFolder, CancellationToken: Cancellation.Token);
                if (await Task.WhenAny(Pending, Default) == Default)
                {
                    var IconSource = await Default;
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (!Pending.IsCompleted && this.IsLoaded && this.IsVisible && Version == this.LoadVersion && !IconSource.Retryable)
                        this.Source = IconSource.Image ?? Fallback;
                }
            }
            var Result = await Pending;
            if (Thumbnails) await Dispatcher.Yield(DispatcherPriority.Background);
            if (this.IsLoaded && this.IsVisible && Version == this.LoadVersion)
                this.ApplyLoadResult(Result, Fallback, RetainImage, Generation, Version, Mode.CacheOnly);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (this.IsLoaded && this.IsVisible && Version == this.LoadVersion && !RetainImage) this.Source = Fallback;
        }
        finally
        {
            if (ReferenceEquals(this.PendingLoad, Cancellation)) this.PendingLoad = null;
            Cancellation.Dispose();
        }
    }

    private void ApplyLoadResult(ShellIconService.ShellIconLoadResult Result, ImageSource? Fallback, bool RetainImage, long Generation, int Version, bool CacheOnly)
    {
        if (CacheOnly && (Result.Image is null || Result.Retryable))
        {
            this.NeedsRefresh = true;
            if (!RetainImage) this.Source = Fallback;
            return;
        }
        if (!Result.Retryable)
        {
            this.Source = Result.Image ?? Fallback;
            this.NeedsRefresh = false;
            this.LoadedGeneration = Generation;
            this.RetryCount = 0;
            return;
        }
        // Evicted or queue-timed-out reads must not replace a valid displayed icon
        // with a generic folder. Retry once the current burst drains.
        if (!RetainImage && this.Source is null) this.Source = Fallback;
        if (this.RetryCount >= 6)
        {
            if (!RetainImage) this.Source = Result.Image ?? Fallback;
            return;
        }
        this.ScheduleRetry(Version, 150 * ++this.RetryCount);
    }

    private async void ScheduleRetry(int Version, int DelayMilliseconds)
    {
        try { await Task.Delay(DelayMilliseconds); }
        catch (Exception) { return; }
        if (this.IsLoaded && this.IsVisible && Version == this.LoadVersion && !this.Dispatcher.HasShutdownStarted)
            this.QueueRefresh();
    }
}
