using CDir.UI.Dialogs;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CDir.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;
using CDir.Localization;

namespace CDir.UI;

public partial class ExplorerTab : UserControl, INotifyPropertyChanged
{
    private readonly FileSystemService Files = new();
    private readonly ObservableCollection<FolderNode> Roots = [];
    private readonly List<string> History = [];
    private const int FolderWriteQuietMilliseconds = 550;
    private const int FolderWriteMaxWaitMilliseconds = 8000;
    private readonly DispatcherTimer RefreshTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(FolderWriteQuietMilliseconds) };
    private readonly string SettingsPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir", "Settings.json");
    private ICollectionView? View;
    private IReadOnlyList<FileEntry> Entries = [];
    private int HistoryIndex = -1;
    private int NavigationVersion;
    private CancellationTokenSource? NavigationReadCancellation;
    private int RefreshDispatchQueued;
    private int ImmediateFolderRefresh;
    private long LastFolderWrite;
    private long FolderRefreshStarted;
    private long RefreshDispatchCount;
    private string CurrentPath = "";
    private string? NavigatingPath;
    private bool Loading;
    // File operations run concurrently; browsing and file interactions stay
    // available. Only tab/window closing, Preferences and Undo wait for them.
    private int ActiveOperations;
    // Operations of closed tabs keep running on background threads, so the
    // process must not exit until every operation in it has finished.
    internal static int RunningOperationCount { get; private set; }
    private bool OperationBusy
    {
        get => this.ActiveOperations > 0;
        set => this.ActiveOperations = value ? Math.Max(this.ActiveOperations, 1) : 0;
    }
    private bool SyncingTree;
    private bool SuppressTreeSelectionScroll;
    private bool WindowClosed;
    private DirectoryChangeSubscription? Watcher;
    private int WatcherGeneration;
    private Func<string, Task>? BeforeFolderWatcherForTests;
    private bool FolderRefreshPending;
    private string SortProperty = nameof(FileEntry.Name);
    private ListSortDirection SortDirection = ListSortDirection.Ascending;
    private AppSettings Settings = new();
    private Action<IDataObject> WriteClipboardFiles = Data => Clipboard.SetDataObject(Data, true);
    private Func<IDataObject?> ReadClipboardFiles = Clipboard.GetDataObject;
    private Action ClearClipboardFiles = Clipboard.Clear;
    private Func<uint> ReadClipboardVersion = GetClipboardSequenceNumber;
    private static (uint Version, string Error)? FailedFileClipboard;

    internal ExplorerTab(MainWindow HostWindow, string? LayoutSettingsFile = null, string? InitialPath = null, AppSettings? InitialSettings = null, bool RunStartupChecks = false, FolderNode[]? InitialRoots = null, bool RefreshInheritedRoots = true,
        WorkspaceTabState? InitialWorkspace = null, bool DeferWorkspace = false, FolderGrouping? IncomingGrouping = null)
    {
        this.HostWindow = HostWindow;
        this.DeferredWorkspace = DeferWorkspace ? InitialWorkspace : null;
        if (this.DeferredWorkspace is not null) this.DeferredWorkspaceReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        this.InitialPath = InitialWorkspace?.Settings.LastPath ?? InitialPath;
        this.IncomingFolderGrouping = IncomingGrouping;
        if (ShellLocations.IsRecycleBin(this.InitialPath) && HostWindow.ActiveTab is { } Previous)
        {
            this.RecycleBinViewTarget = Previous.RecycleBinViewTarget;
            this.ReadRecycleEntries = Previous.ReadRecycleEntries;
        }
        this.Files.OperationHistory = SharedFileHistory;
        this.RunStartupChecks = RunStartupChecks;
        this.InheritedSettings = InitialWorkspace?.Settings ?? InitialSettings;
        this.InitialRoots = InitialRoots;
        this.RefreshInheritedRoots = RefreshInheritedRoots;
        if (LayoutSettingsFile is not null && (!AppMain.SmokeTest || !AppMain.IsInsideSmokeScope(LayoutSettingsFile)))
            throw new InvalidOperationException("Layout checks require an owned test settings file.");
        this.LayoutProbeSettingsFile = LayoutSettingsFile;
        AppMain.RecordSmokeProgress("Initializing language resources");
        this.InitializeLanguage();
        this.ApplyUIFonts();
        AppMain.RecordSmokeProgress("Loading window XAML");
        InitializeComponent();
        this.InitializeFileThumbScroll();
        this.InitializeRowNumbers();
        this.InitializeThumbnailPrefetch();
        this.PreviewMouseDown += (_, _) => { this.StartupInteraction |= this.PageLoaded; this.CancelWheelScrolling(); };
        this.PreviewMouseWheel += (_, _) => this.StartupInteraction |= this.PageLoaded;
        this.PreviewKeyDown += (_, _) => { this.StartupInteraction |= this.PageLoaded; this.CancelWheelScrolling(); };
        this.ShowBookmarkPaths = this.Settings.ShowBookmarkPaths;
        this.ShowSidebarDriveUsage = this.Settings.ShowSidebarDriveUsage;
        CutClipboardChanged += this.RefreshCutFeedback;
        this.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler(this.MainPanelPointerReleased), handledEventsToo: true);
        this.InitializeDriveUsage();
        this.RestoreSidebarWidth(this.Settings.SidebarWidth);
        this.ApplyShortcutHints();
        this.ApplyUIFonts();
        this.RestoreColumnLayout(this.Settings.ColumnOrder, this.Settings.HiddenColumns, this.Settings.EnabledColumns);
        // The first file read must know which hidden Shell properties the view needs.
        if (InitialWorkspace is { } State)
        {
            if (State.Sort is { } Sort && this.IsColumnKey(Sort)) this.SortProperty = Sort;
            this.SortDirection = State.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        }
        this.ApplyFileView();
        AppMain.RecordSmokeProgress("Initializing window state");
        this.InitializeVersionControl();
        this.InitializeSidebarCategories();
        this.FolderTree.ItemsSource = this.Roots;
        this.RefreshTimer.Tick += async (_, _) =>
        {
            this.RefreshTimer.Stop();
            if (this.CurrentSearch.IsActive) { this.FolderRefreshPending = true; return; }
            if (this.WindowClosed) return;
            var Now = Environment.TickCount64;
            if (this.Loading || this.FolderRefreshGate.CurrentCount == 0
                || Volatile.Read(ref this.ImmediateFolderRefresh) == 0
                    && Now - Volatile.Read(ref this.LastFolderWrite) < FolderWriteQuietMilliseconds
                    && Now - this.FolderRefreshStarted < FolderWriteMaxWaitMilliseconds)
            {
                this.RefreshTimer.Start();
                return;
            }
            Interlocked.Exchange(ref this.ImmediateFolderRefresh, 0);
            await this.RefreshAsync(BackgroundRefresh: true);
        };
        this.ApplyGridLines();
        this.FavoritesSection.IsExpanded = this.Settings.FavoritesExpanded;
        this.DirectoryTreeSection.IsExpanded = this.Settings.DirectoryTreeExpanded;
        AppMain.RecordSmokeProgress("Window construction completed");
    }

    private async void WindowLoaded(object Sender, RoutedEventArgs E)
    {
        if (this.HasDeferredWorkspace) this.StartDeferredWorkspaceLoad();
        else await this.LoadInitialPageAsync();
    }

    private async Task LoadInitialPageAsync(WorkspaceTabState? DeferredState = null, PreloadedDirectory? Preloaded = null,
        CancellationToken PreloadCancellation = default)
    {
        if (this.PageLoaded) return;
        this.PageLoaded = true;
        var ReadGate = this.HostWindow.InitialPageReadGate;
        await ReadGate.WaitAsync();
        try
        {
        if (this.WindowClosed) { this.InitialLayoutReady.TrySetResult(); return; }
        AppMain.RecordSmokeProgress("Loading initial test directory");
        var Home = AppMain.SmokeTest ? AppMain.SmokeRoot! : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Redirected known folders can also be on an unavailable network device.
        var Favorites = Preloaded is null ? Task.Run(this.ReadFavorites) : null;
        if (this.InitialRoots is { Length: > 0 })
            foreach (var Root in this.InitialRoots) this.InsertRootInPathOrder(Root);
        else if (AppMain.SmokeTest) this.Roots.Add(new FolderNode("Test Files", AppMain.SmokeRoot!));
        // Disk labels/readiness can block for seconds on disconnected devices.
        // The current folder does not depend on discovering every drive first.
        var Initial = this.InitialPath ?? (this.LayoutProbeSettingsFile is null ? AppMain.StartupPath : null) ?? this.Settings.LastPath ?? Home;
        var TreeKey = this.Settings.NavigationTreeKey;
        if (TreeKey is null || !this.SidebarSections.Any(Section => this.SidebarSectionKey(Section) == TreeKey)) TreeKey = "folder-tree";
        var TreeLayouts = this.Settings.SidebarTreeLayouts;
        var SidebarOffset = this.Settings.SidebarScrollOffset;
        this.InitialNavigationVersion = this.NavigationVersion + 1;
        if (!await this.NavigateAsync(Initial, RevealTree: false, SyncNavigationTree: false, TreeKey: TreeKey, Preloaded: Preloaded)
            && this.NavigationVersion == this.InitialNavigationVersion
            && !AppMain.SmokeTest && !string.Equals(Initial, Home, StringComparison.OrdinalIgnoreCase))
        {
            this.InitialNavigationVersion = this.NavigationVersion + 1;
            await this.NavigateAsync(Home, RevealTree: false, SyncNavigationTree: false, TreeKey: TreeKey);
        }
        this.IsInitialContentReady = true;
        if (DeferredState is not null)
        {
            // Apply the saved file view before the first frame, independently of
            // drive probing, known folders and the saved sidebar tree.
            if (Preloaded is not null && !this.IsTabSelected)
            {
                await FileViewIdleWork.For(this.Dispatcher).WaitForTurnAsync(PreloadCancellation);
                if (this.WindowClosed) { this.InitialLayoutReady.TrySetResult(); return; }
            }
            await this.RestoreInitialFileViewAsync(DeferredState, Preloading: Preloaded is not null);
            this.DeferredFileViewReady = true;
        }
        this.HostWindow.TabReady(this);
        if (this.IsTabSelected && !this.StartupInteraction) this.RestoreTabFocus();
        if (Preloaded is not null && !this.IsTabSelected && !this.WindowClosed)
        {
            this.DeferredSidebarLoad = () => this.CompleteInitialSidebarAsync(Favorites, TreeLayouts, TreeKey, SidebarOffset);
            this.Visibility = Visibility.Collapsed;
            return;
        }
        await this.CompleteInitialSidebarAsync(Favorites, TreeLayouts, TreeKey, SidebarOffset);
        }
        finally { ReadGate.Release(); }
        if (!this.RunStartupChecks || this.LayoutProbeSettingsFile is not null) return;
        if (AppMain.ScreenshotPath is not null || AppMain.SmokeTest)
        {
            try
            {
                AppMain.RecordSmokeProgress("Waiting for initial layout");
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var Checks = AppMain.SmokeTest ? await this.RunSmokeChecksAsync() : new List<string>();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Task.Delay(500);
                await this.RefreshVersionStatusesAsync();
                if (AppMain.ScreenshotPath is not null)
                {
                    UpdateLayout();
                    var Bitmap = new RenderTargetBitmap((int)this.HostWindow.ActualWidth, (int)this.HostWindow.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    Bitmap.Render(this.HostWindow);
                    var Encoder = new PngBitmapEncoder();
                    Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AppMain.ScreenshotPath)!);
                    using (var Stream = System.IO.File.Create(AppMain.ScreenshotPath)) Encoder.Save(Stream);
                    using var ReportProcess = System.Diagnostics.Process.GetCurrentProcess();
                    System.IO.File.WriteAllText(AppMain.ScreenshotPath + ".json", JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["passed"] = Checks, ["groups"] = this.CompletedSmokeGroups, ["skipped_groups"] = this.SkippedSmokeGroups,
                        ["requested_group"] = AppMain.SmokeGroup, ["path"] = this.CurrentPath, ["entries"] = this.Entries.Count,
                        ["release_version"] = typeof(AppMain).Assembly.GetName().Version?.ToString(3) ?? "",
                        ["captured_at"] = DateTimeOffset.Now.ToString("O"),
                        ["width"] = this.HostWindow.ActualWidth, ["height"] = this.HostWindow.ActualHeight,
                        ["scope_root"] = AppMain.SmokeRoot ?? "", ["desktop"] = "current",
                        ["render_mode"] = RenderOptions.ProcessRenderMode.ToString(), ["priority"] = ReportProcess.PriorityClass.ToString()
                    }, new JsonSerializerOptions { WriteIndented = true }));
                    if (System.IO.File.Exists(AppMain.ScreenshotPath + ".error.txt")) System.IO.File.Delete(AppMain.ScreenshotPath + ".error.txt");
                }
                AppMain.RecordSmokeProgress("Checks and report completed");
                if (AppMain.SmokeTest) Application.Current.Shutdown(0);
            }
            catch (System.Exception Ex)
            {
                if (AppMain.ScreenshotPath is not null) System.IO.File.WriteAllText(AppMain.ScreenshotPath + ".error.txt", Ex.ToString());
                if (AppMain.SmokeTest) Application.Current.Shutdown(1);
                else this.ShowNotice(Ex.Message, true);
            }
        }
    }

    private async Task CompleteInitialSidebarAsync(Task<FavoriteLocation[]>? Favorites,
        Dictionary<string, SidebarTreeLayout>? TreeLayouts, string TreeKey, double SidebarOffset)
    {
        // Paint and service input before optional device and sidebar restoration.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (this.WindowClosed) { this.InitialLayoutReady.TrySetResult(); return; }
        var LoadedFavorites = await (Favorites ?? Task.Run(this.ReadFavorites));
        if (this.WindowClosed) { this.InitialLayoutReady.TrySetResult(); return; }
        this.FavoritesList.ItemsSource = LoadedFavorites;
        this.QueueSubdirectoryProbe(LoadedFavorites.Where(Favorite => !Favorite.IsVirtual).Select(Favorite => Favorite.Node)
            .Concat(this.CustomCategories.SelectMany(Category => Category.Folders).Select(Folder => Folder.Node)));
        if (!AppMain.SmokeTest && this.InitialRoots is not { Length: > 0 }) await this.RefreshRootsAsync();
        if (this.InitialNavigationVersion == this.NavigationVersion && !this.WindowClosed)
        {
            if (TreeLayouts is null && !this.IsVirtualLocation)
                await this.SyncNavigationTreeAsync(TreeKey, this.CurrentPath, this.InitialNavigationVersion, Reveal: false);
            else await this.RestoreSidebarTreeLayoutsAsync(TreeLayouts, this.InitialNavigationVersion);
        }
        this.RestoringWindowLayout = false;
        this.UpdateLayout();
        if (this.InitialNavigationVersion == this.NavigationVersion && double.IsFinite(SidebarOffset) && SidebarOffset >= 0)
            this.SidebarScroll.ScrollToVerticalOffset(SidebarOffset);
        this.HostWindow.TabReady(this);
        this.InitialLayoutReady.TrySetResult();
        if (this.IsTabSelected && !this.StartupInteraction) this.RestoreTabFocus();
        this.QueueSidebarDriveUsageRefresh();
        // New tabs can use known drive metadata immediately; discover device changes afterward.
        if (this.RefreshInheritedRoots && this.InitialRoots is { Length: > 0 } && !AppMain.SmokeTest) _ = this.RefreshRootsAsync();
    }

    private static string GetDownloadsPath(string Home)
    {
        // Downloads can be redirected independently from the profile (for example to another disk).
        try
        {
            using var Key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (Key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string Path)
                return Environment.ExpandEnvironmentVariables(Path);
        }
        catch (System.Exception Ex) when (Ex is System.Security.SecurityException or UnauthorizedAccessException) { }
        return System.IO.Path.Combine(Home, "Downloads");
    }

    private async Task RefreshRootsAsync()
    {
        if (AppMain.SmokeTest) return;
        try
        {
            var Drives = await Task.Run(this.Files.GetRoots);
            if (this.WindowClosed) return;
            this.MergeDriveRoots(Drives);
            this.QueueSidebarDriveUsageRefresh();
        }
        catch (System.Exception Ex) { this.ShowNotice(LanguageService.Text("ReadDrivesError", Ex.Message), true); }
    }

    private void MergeDriveRoots(IReadOnlyList<DriveEntry> Drives)
    {
        var Paths = Drives.Select(Drive => Drive.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var Old in this.Roots.Where(Node => !Node.FullPath.StartsWith(@"\\") && !Paths.Contains(Node.FullPath)).ToArray())
            this.Roots.Remove(Old);
        foreach (var Drive in Drives)
            if (!this.Roots.Any(Node => SamePath(Node.FullPath, Drive.FullPath))) this.InsertRootInPathOrder(new(Drive));
    }

    private void InsertRootInPathOrder(FolderNode Root)
    {
        // Navigation can add a root before discovery completes. Insert each
        // root in drive-letter order without replacing existing tree nodes.
        var Index = 0;
        while (Index < this.Roots.Count &&
            StringComparer.OrdinalIgnoreCase.Compare(this.Roots[Index].FullPath, Root.FullPath) < 0)
            Index++;
        this.Roots.Insert(Index, Root);
    }

    private async Task<bool> NavigateAsync(string Raw, int? HistoryIndex = null, bool RecordHistory = true, bool PreserveFilter = false, bool RevealTree = true, bool SyncNavigationTree = true, string TreeKey = "folder-tree", PreloadedDirectory? Preloaded = null)
    {
        if (RecordHistory && !HistoryIndex.HasValue) ++this.BrowseHistoryEpoch;
        this.RememberBrowseState();
        this.ClearFileThumbScroll();
        this.CancelInlineRename();
        this.DismissFileDragFeedback();
        SmoothWheelScroll.Cancel(FindVisualChild<ScrollViewer>(this.ActiveFileControl));
        this.NavigationReadCancellation?.Cancel();
        if (this.FolderListingCompletion is { } PreviousListing)
        {
            this.FolderListingCompletion = null;
            PreviousListing.TrySetResult();
        }
        if (ShellLocations.IsRecycleBin(Raw)) return await this.NavigateRecycleBinAsync(HistoryIndex, RecordHistory);
        if (ShellLocations.IsComputer(Raw)) TreeKey = "quick-access";
        // A background refresh must not cancel a user's pending breadcrumb click.
        if (!PreserveFilter || RecordHistory || HistoryIndex.HasValue)
        {
            this.CancelAddressNavigation();
            this.CancelSidebarFolderClick();
        }
        if (this.WindowClosed) return false;
        var Version = ++this.NavigationVersion;
        using var ReadCancellation = new CancellationTokenSource();
        this.NavigationReadCancellation = ReadCancellation;
        var ReadToken = ReadCancellation.Token;
        this.CancelFolderSizes();
        this.RecycleReadCancellation?.Cancel();
        this.NavigatingTreeKey = TreeKey;
        this.NavigatingPath = null;
        this.CancelSearch();
        var SearchSelection = PreserveFilter ? this.SelectedEntries().Select(Entry => Entry.FullPath).ToArray() : [];
        var OldPath = this.CurrentPath;
        string? SelectPath = null;
        TaskCompletionSource? ListingCompletion = null;
        var ShowHidden = this.Settings.ShowHidden;
        this.Loading = true;
        this.ResetThumbnailViewport();
        this.UpdateActions();
        try
        {
            var Computer = ShellLocations.IsComputer(Raw);
            var ComputerRoots = Computer ? this.Roots.ToArray() : [];
            var Normalized = Computer ? ShellLocations.Computer : this.Files.NormalizePath(Raw, string.IsNullOrEmpty(this.CurrentPath) ? null : this.FileSystemWorkingDirectory);
            this.NavigatingPath = Normalized;
            if (AppMain.SmokeTest && !Computer && !AppMain.IsInsideSmokeScope(Normalized))
                throw new UnauthorizedAccessException("UI checks may only navigate inside their owned test scope.");
            var Result = !Computer && Preloaded is { } Listing && Listing.ShowHidden == ShowHidden && SamePath(Listing.Path, Normalized)
                ? (Path: Listing.Path, Listing.Entries, Reader: (IEnumerator<FileEntry>?)null) : await Task.Run(() =>
            {
                ReadToken.ThrowIfCancellationRequested();
                if (Computer)
                    return (Path: ShellLocations.Computer, Entries: this.ReadDriveRows(ComputerRoots), Reader: (IEnumerator<FileEntry>?)null);
                var Path = Normalized;
                if (System.IO.File.Exists(Path)) { SelectPath = Path; Path = System.IO.Path.GetDirectoryName(Path)!; }
                var Reader = this.Files.EnumerateEntries(Path, ShowHidden, ReadToken).GetEnumerator();
                try
                {
                    var First = ReadFileBatch(Reader, DirectoryFirstBatch, ReadToken);
                    if (First.Count == DirectoryFirstBatch) return (Path, Entries: (IReadOnlyList<FileEntry>)First, Reader);
                    Reader.Dispose();
                    return (Path, Entries: (IReadOnlyList<FileEntry>)First, Reader: (IEnumerator<FileEntry>?)null);
                }
                catch { Reader.Dispose(); throw; }
            }, ReadToken);
            using var Reader = Result.Reader;
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            var Entries = Result.Entries;
            var Group = Computer ? null : this.FolderGroupingForPath(Result.Path).Property;
            var Grouped = Group is { Length: > 0 } && this.IsColumnKey(Group);
            var ShellRows = Computer ? null
                : await this.PrepareShellOrderAsync(Result.Entries, Reader, this.SortProperty, Group, ReadToken);
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            var DestinationView = this.HostWindow.FolderViewFor(Result.Path);
            if (ShellRows is not null)
            {
                Entries = ShellRows;
                Grouped = true;
            }
            else if (Reader is not null)
            {
                var Sort = this.SortProperty;
                var Direction = this.SortDirection;
                var Pins = this.PinnedFilePaths;
                var Details = DestinationView == FileViewMode.Details;
                var Order = new FileViewComparer(Sort, Direction, Details);
                Entries = await Task.Run(() =>
                {
                    var Complete = ReadCompleteFolder(Entries, Reader, ReadToken);
                    if (!Grouped)
                    {
                        foreach (var Entry in Complete) Entry.IsPinned = Pins.Contains(Entry.FullPath);
                        Complete.Sort(Comparer<FileEntry>.Create(Order.Compare));
                    }
                    return Complete;
                }, ReadToken);
                if (Version != this.NavigationVersion || this.WindowClosed) return false;
                DestinationView = this.HostWindow.FolderViewFor(Result.Path);
                // The first frame may only be streamed when the rest of the
                // listing is already in that same order.
                Grouped |= Sort != this.SortProperty || Direction != this.SortDirection || !ReferenceEquals(Pins, this.PinnedFilePaths)
                    || Details != (DestinationView == FileViewMode.Details) || this.FolderGroupingForPath(Result.Path).Property is { Length: > 0 };
            }
            var StreamingRows = Reader is not null && !Grouped && Entries.Count > DirectoryFirstBatch
                ? new ObservableCollection<FileEntry>(Entries.Take(DirectoryFirstBatch)) : null;
            using var RemainingRows = StreamingRows is null ? null : Entries.Skip(DirectoryFirstBatch).GetEnumerator();
            if (StreamingRows is not null)
                this.FolderListingCompletion = ListingCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.CurrentPath = Result.Path;
            this.UpdateThumbnailCacheFolder();
            this.RestoreFolderGrouping();
            this.ApplyRememberedFolderView(DestinationView);
            this.CloseRecycleBinView();
            this.NotifyTabHeader();
            this.QueueDriveUsageRefresh(this.CurrentPath);
            this.AddressIcon.IsDrive = !Computer && SamePath(this.CurrentPath, System.IO.Path.GetPathRoot(this.CurrentPath)!);
            this.AddressIcon.Path = this.CurrentPath;
            this.AddressIcon.VersionStatus = VersionStatus.None;
            this.FolderEntries = StreamingRows is null ? Entries : StreamingRows;
            this.FolderRefreshPending = false;
            if (HistoryIndex.HasValue) this.HistoryIndex = HistoryIndex.Value;
            else if (RecordHistory && (this.HistoryIndex < 0 || !SamePath(this.History[this.HistoryIndex], this.CurrentPath)))
            {
                this.History.RemoveRange(this.HistoryIndex + 1, this.History.Count - this.HistoryIndex - 1);
                this.HistoryTreeKeys.RemoveRange(this.HistoryIndex + 1, this.HistoryTreeKeys.Count - this.HistoryIndex - 1);
                foreach (var Key in this.BrowseStates.Keys.Where(Key => Key > this.HistoryIndex).ToArray()) this.BrowseStates.Remove(Key);
                this.History.Add(this.CurrentPath);
                this.HistoryTreeKeys.Add(TreeKey);
                if (this.History.Count > 200)
                {
                    var Drop = this.History.Count - 200;
                    this.History.RemoveRange(0, Drop);
                    this.HistoryTreeKeys.RemoveRange(0, Drop);
                    var Shifted = this.BrowseStates.Where(Pair => Pair.Key >= Drop)
                        .ToDictionary(Pair => Pair.Key - Drop, Pair => Pair.Value);
                    this.BrowseStates.Clear();
                    foreach (var Pair in Shifted) this.BrowseStates[Pair.Key] = Pair.Value;
                }
                this.HistoryIndex = this.History.Count - 1;
            }
            this.UseNavigationTree(TreeKey);
            this.UpdateAddressPath(PreserveEditing: this.AddressEditing && (!this.IsInitialContentReady
                || !RecordHistory && PreserveFilter && SamePath(OldPath, this.CurrentPath)));
            if (!PreserveFilter) this.SearchBox.Text = "";
            // QueueSearch binds the normal directory's collection and restores its selection.
            // The virtual drive view handles its collection separately.
            if (Computer) this.ShowEntries(this.FolderEntries, SearchSelection);
            this.QueueSearch(Debounce: false, Selection: SelectPath is null ? SearchSelection : [SelectPath]);
            // Binding a different folder can retain the previous list's horizontal offset.
            // History and workspace restoration apply their saved offsets after navigation.
            if (!SamePath(OldPath, this.CurrentPath))
                FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.ScrollToHorizontalOffset(0);
            // The directory is committed. Optional sizing/tree recovery must not
            // keep Open, navigation and Preferences disabled behind a drawn frame.
            this.Loading = false;
            this.QueueThumbnailPrefetch();
            this.UpdateActions();
            if (!this.IsInitialContentReady)
            {
                this.IsInitialContentReady = true;
                this.HostWindow.TabReady(this);
            }
            await this.ConfigureWatcherAsync();
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            var TreeSync = !Computer && SyncNavigationTree
                ? this.SyncNavigationTreeAsync(TreeKey, this.CurrentPath, Version,
                    Reveal: RevealTree && (RecordHistory || HistoryIndex.HasValue || this.ActiveFileControl.IsKeyboardFocusWithin))
                : Task.CompletedTask;
            if (StreamingRows is not null && RemainingRows is not null)
            {
                await Task.WhenAll(this.PopulateFolderAsync(StreamingRows, RemainingRows, Version, ReadToken), TreeSync);
                if (Version != this.NavigationVersion || this.WindowClosed) return false;
                if (ReferenceEquals(this.FolderListingCompletion, ListingCompletion)) this.FolderListingCompletion = null;
                ListingCompletion!.TrySetResult();
                if (SelectPath is not null && this.SelectedEntries().Length == 0) this.SelectPath(SelectPath);
                this.QueueFolderSizes();
                this.QueueShellColumnValues();
            }
            else await TreeSync;
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            if (!Computer)
            {
                var HasChildDirs = this.FolderEntries.Any(Entry => Entry.IsDirectory);
                foreach (var Node in this.AllVersionNodes())
                    if (!Node.IsLoaded && Node.LoadTask is null && SamePath(Node.FullPath, this.CurrentPath)) Node.SetHasSubdirectories(HasChildDirs);
            }
            this.ScheduleVersionRefresh();
            // Fit newly opened folders; explicit refresh commands refit after the filtered list is ready.
            if (!Computer && !PreserveFilter && this.Settings.AutoFitColumnsOnNavigation)
                await this.FitVisibleColumnsAsync(Version);
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            if (Computer) this.SelectSidebarNode(null);
            if (Version != this.NavigationVersion || this.WindowClosed) return false;
            return true;
        }
        catch (OperationCanceledException) when (ReadToken.IsCancellationRequested) { return false; }
        catch (System.Exception Ex)
        {
            if (Version == this.NavigationVersion && !this.WindowClosed)
            {
                if (!this.AddressEditing) this.AddressBox.Text = this.CurrentPath;
                this.ShowNotice(LanguageService.Text("OpenLocationError", FriendlyError(Ex)), true);
                if (string.IsNullOrEmpty(OldPath)) { this.EmptyState.Visibility = Visibility.Visible; this.EmptyTitle.Text = LanguageService.Text("LocationUnavailable"); this.EmptyDescription.Text = LanguageService.Text("LocationUnavailableHint"); }
            }
            return false;
        }
        finally
        {
            if (ListingCompletion is not null)
            {
                if (ReferenceEquals(this.FolderListingCompletion, ListingCompletion)) this.FolderListingCompletion = null;
                ListingCompletion.TrySetResult();
            }
            if (ReferenceEquals(this.NavigationReadCancellation, ReadCancellation)) this.NavigationReadCancellation = null;
            if (Version == this.NavigationVersion)
            {
                this.NavigatingPath = null;
                this.NavigatingTreeKey = null;
                this.SyncingTree = false;
                if (this.Loading)
                {
                    this.Loading = false;
                    this.QueueThumbnailPrefetch();
                }
                this.UpdateActions();
                this.UpdateStickySidebar();
            }
        }
    }

    private async Task EnsureChildrenAsync(FolderNode Node, bool RestoringStartupTree = false)
    {
        if (ShellLocations.IsVirtual(Node.FullPath)) return;
        if (Node.IsPlaceholder || Node.IsLoaded) return;
        if (Node.LoadTask is not null) { await Node.LoadTask; return; }
        var ShowHidden = this.Settings.ShowHidden;
        var LoadVersion = Node.LoadVersion;
        async Task LoadAsync()
        {
            try
            {
                IReadOnlyList<DirectoryEntry> ReadChildren() => this.Files.GetDirectories(Node.FullPath, ShowHidden, ProbeChildren: true);
                var Children = await (RestoringStartupTree
                    ? this.HostWindow.ReadStartupTreeChildrenAsync(Node.FullPath, ShowHidden, ReadChildren) : Task.Run(ReadChildren));
                if (LoadVersion != Node.LoadVersion || this.WindowClosed) return;
                var Slice = Stopwatch.StartNew();
                var Overflow = new List<FolderNode>();
                var BatchCount = 0;
                if (Children.Count == 0 && Node.Children.Count == 1 && Node.Children[0].IsPlaceholder) Node.Children.RemoveAt(0);
                for (var Index = 0; Index < Children.Count; Index++)
                {
                    if (LoadVersion != Node.LoadVersion || this.WindowClosed) return;
                    var Child = Children[Index];
                    var ChildNode = new FolderNode(Child.Name, Child.FullPath, HasChildren: Child.HasSubdirectories);
                    if (Index == 0 && Node.Children.Count == 1 && Node.Children[0].IsPlaceholder)
                        Node.Children[0] = ChildNode;
                    else Node.Children.Add(ChildNode);
                    if (!Child.Probed) Overflow.Add(ChildNode);
                    if (++BatchCount < DirectoryUiBatch && Slice.Elapsed < DirectoryUiBudget) continue;
                    if (Index < DirectoryUiBatch && Overflow.Count > 0)
                    {
                        this.QueueSubdirectoryProbe(Overflow);
                        Overflow.Clear();
                    }
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    BatchCount = 0;
                    Slice.Restart();
                }
                Node.IsLoaded = true;
                if (Overflow.Count > 0) this.QueueSubdirectoryProbe(Overflow);
                this.ScheduleVersionRefresh();
            }
            catch (System.Exception Ex)
            {
                if (LoadVersion != Node.LoadVersion || this.WindowClosed) return;
                Node.Children.Clear();
                Node.Children.Add(new FolderNode("", "", NameKey: "TreeAccessError"));
                this.ShowNotice(LanguageService.Text("ExpandFolderError", FriendlyError(Ex)), true);
            }
        }
        Node.LoadTask = LoadAsync();
        try { await Node.LoadTask; }
        finally { if (LoadVersion == Node.LoadVersion) Node.LoadTask = null; }
    }

    private async Task SyncTreeAsync(string Path, int Version, bool Reveal, bool ScrollToSelection = false)
    {
        this.SyncingTree = true;
        try
        {
            if (Reveal) this.DirectoryTreeSection.IsExpanded = true;
            var RootPath = AppMain.SmokeTest ? AppMain.SmokeRoot! : System.IO.Path.GetPathRoot(Path)!;
            var Node = this.Roots.FirstOrDefault(X => SamePath(X.FullPath, RootPath));
            if (Node is null)
            {
                Node = new FolderNode(AppMain.SmokeTest ? "Test Files" : RootPath.TrimEnd('\\'), RootPath, !AppMain.SmokeTest);
                this.InsertRootInPathOrder(Node);
            }
            var Branch = new List<FolderNode> { Node };
            var Relative = System.IO.Path.GetRelativePath(RootPath, Path);
            if (Relative != ".")
                foreach (var Part in Relative.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    Node.IsExpanded = true;
                    await this.EnsureChildrenAsync(Node);
                    if (Version != this.NavigationVersion || this.WindowClosed) return;
                    var Next = Node.Children.FirstOrDefault(X => string.Equals(X.Name, Part, StringComparison.OrdinalIgnoreCase));
                    if (Next is null)
                    {
                        // Hidden paths remain navigable even while hidden items are filtered out of the tree.
                        Next = new FolderNode(Part, System.IO.Path.Combine(Node.FullPath, Part));
                        Node.Children.Add(Next);
                    }
                    Node = Next;
                    Branch.Add(Node);
                }
            if (Reveal)
            {
                Node.IsExpanded = true;
                await this.EnsureChildrenAsync(Node);
                if (Version != this.NavigationVersion || this.WindowClosed) return;
            }
            // Preserve the selected node instead of clearing and reselecting it on every
            // navigation. Mouse navigation also keeps the user's sidebar viewport intact.
            var WasSuppressed = this.SuppressTreeSelectionScroll;
            if (Version != this.NavigationVersion || this.NavigationTreeKey != "folder-tree" || this.WindowClosed) return;
            this.SuppressTreeSelectionScroll = WasSuppressed || !Reveal;
            try
            {
                this.SelectSidebarNode(Node);
            }
            finally { this.SuppressTreeSelectionScroll = WasSuppressed; }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            // Address/history navigation must still reveal an already selected folder
            // after the user has manually scrolled it out of view.
            if (Reveal && Version == this.NavigationVersion && !this.WindowClosed)
            {
                ItemsControl Owner = this.FolderTree;
                TreeViewItem? Item = null;
                foreach (var Part in Branch)
                {
                    Item = this.RevealSidebarTreeContainer(Owner, Part);
                    if (Item is null) break;
                    Owner = Item;
                }
                if (Item is not null) await this.QueueSidebarNodeIntoView(Item, Node, PositionHeader: ScrollToSelection);
            }
        }
        finally { if (Version == this.NavigationVersion) this.SyncingTree = false; }
    }

    private static void ClearTreeSelection(FolderNode Node, FolderNode? Except) { if (!ReferenceEquals(Node, Except)) Node.IsSelected = false; foreach (var Child in Node.Children) ClearTreeSelection(Child, Except); }
    private static bool SamePath(string A, string B) => string.Equals(System.IO.Path.TrimEndingDirectorySeparator(A), System.IO.Path.TrimEndingDirectorySeparator(B), StringComparison.OrdinalIgnoreCase);
    private async void TreeItemExpanded(object Sender, RoutedEventArgs E) { if (E.OriginalSource is TreeViewItem { DataContext: FolderNode Node }) { E.Handled = true; await this.EnsureChildrenAsync(Node); } }
    private void TreeItemSelected(object Sender, RoutedEventArgs E)
    {
        if (E.OriginalSource is not TreeViewItem Item) return;
        E.Handled = true;
        if (this.SyncingTree || this.SuppressTreeSelectionScroll || SidebarTreeItemsPanel.IsRealizingRows) return;
        this.QueueTreeItemIntoView(Item);
    }
    private void QueueTreeItemIntoView(TreeViewItem Item)
    {
        if (Item.DataContext is FolderNode Node) _ = this.QueueSidebarNodeIntoView(Item, Node);
    }
    private Task QueueSidebarNodeIntoView(FrameworkElement Item, FolderNode Node, bool PositionHeader = false)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            if (this.WindowClosed || !Item.IsVisible || !Node.IsSelected
                || Item is TreeViewItem && !ReferenceEquals(Item.DataContext, Node)
                || !SamePath(Node.FullPath, this.CurrentPath)) return;
            var Height = !PositionHeader ? 24 : Item is TreeViewItem TreeItem ? TreeHeaderHeight(TreeItem) : Item.ActualHeight;
            this.RevealSidebarHeaderVertically(Item, new Rect(0, 0, Item.ActualWidth, Height));
            if (!PositionHeader) return;
            this.SidebarScroll.UpdateLayout();
            this.UpdateStickySidebar();
            var Top = Item.TranslatePoint(new Point(), this.SidebarScroll).Y;
            var PinnedBottom = this.StickySidebar.Visibility == Visibility.Visible
                ? this.StickySidebar.TranslatePoint(new Point(0, this.StickySidebar.ActualHeight), this.SidebarScroll).Y : 0;
            var Viewport = this.SidebarScroll.ViewportHeight;
            // Pinned ancestor rows may grow during this layout. Place an obscured
            // header in the visible middle without scheduling a later scroll which
            // could override the user's next manual scroll or sidebar gesture.
            if (Top < PinnedBottom + 2 || Top + Height > Viewport)
            {
                var Target = Math.Clamp(Math.Max(PinnedBottom + 2, Viewport / 2), 0, Math.Max(0, Viewport - Height));
                this.SidebarScroll.ScrollToVerticalOffset(this.SidebarScroll.VerticalOffset + Top - Target);
                this.SidebarScroll.UpdateLayout();
            }
        }, DispatcherPriority.Loaded).Task;
    }
    private void SidebarHeaderRequestBringIntoView(object Sender, RequestBringIntoViewEventArgs E)
    {
        if (E.TargetObject is not FrameworkElement Target || !this.SidebarScroll.IsAncestorOf(Target)) return;
        // Intercept before either the tree or category ScrollViewer makes a wide
        // header visible. Focus/selection must never move a manually scrolled column.
        E.Handled = true;
        if (this.WindowClosed || this.SuppressTreeSelectionScroll || !Target.IsVisible) return;
        var Bounds = E.TargetRect.IsEmpty ? new Rect(Target.RenderSize) : E.TargetRect;
        this.RevealSidebarHeaderVertically(Target, Bounds);
    }
    private void RevealSidebarHeaderVertically(FrameworkElement Target, Rect Bounds)
    {
        var Top = Target.TranslatePoint(Bounds.TopLeft, this.SidebarScroll).Y;
        var Height = Math.Min(Bounds.Height, this.SidebarScroll.ViewportHeight);
        if (Top < 0) this.SidebarScroll.ScrollToVerticalOffset(this.SidebarScroll.VerticalOffset + Top);
        else if (Top + Height > this.SidebarScroll.ViewportHeight)
            this.SidebarScroll.ScrollToVerticalOffset(this.SidebarScroll.VerticalOffset + Top + Height - this.SidebarScroll.ViewportHeight);
    }
    private static TItem? FindVisualChild<TItem>(DependencyObject Parent) where TItem : DependencyObject
    {
        for (var I = 0; I < VisualTreeHelper.GetChildrenCount(Parent); I++)
        {
            var Child = VisualTreeHelper.GetChild(Parent, I);
            if (Child is TItem Found) return Found;
            if (FindVisualChild<TItem>(Child) is { } Descendant) return Descendant;
        }
        return null;
    }
    private async void FolderTreeSelectedItemChanged(object Sender, RoutedPropertyChangedEventArgs<object> E)
    {
        if (this.SyncingTree || SidebarTreeItemsPanel.IsRealizingRows || E.NewValue is not FolderNode { IsPlaceholder: false } Node
            || IsCollapsedAncestorSelection(E.OldValue, Node)) return;
        await this.NavigateFromTreeAsync(Node, "folder-tree");
    }
    private async void FavoriteClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        if (Sender is Button { DataContext: FavoriteLocation { IsVirtual: true } Location })
        {
            await this.NavigateAsync(Location.FullPath, TreeKey: "quick-access");
            return;
        }
        if (Sender is Button Button) await this.OpenSidebarFolderClickAsync(() => this.OpenBookmarkFolderAsync(Button, Navigate: true), Button);
    }
    private async void GoClick(object Sender, RoutedEventArgs E)
    {
        if (await this.NavigateAsync(this.AddressBox.Text)) this.ActiveFileControl.Focus();
        else if (this.AddressEditing) this.AddressBox.Focus();
    }
    private async void AddressBoxKeyDown(object Sender, KeyEventArgs E)
    {
        if (E.Key == System.Windows.Input.Key.Enter) { E.Handled = true; if (await this.NavigateAsync(this.AddressBox.Text)) this.ActiveFileControl.Focus(); }
        else if (E.Key == System.Windows.Input.Key.Escape) { this.CancelAddressEdit(); E.Handled = true; }
    }
    private async void BackClick(object Sender, RoutedEventArgs E) => await this.BackAsync();
    private readonly SemaphoreSlim BrowseHistoryGate = new(1);
    private int BrowseHistoryEpoch;
    internal async Task NavigateBrowseHistoryAsync(bool Forward)
    {
        var Epoch = this.BrowseHistoryEpoch;
        this.CancelAddressNavigation();
        this.CancelSidebarFolderClick();
        await this.BrowseHistoryGate.WaitAsync();
        try
        {
            if (this.WindowClosed || Epoch != this.BrowseHistoryEpoch) return;
            var Index = this.HistoryIndex + (Forward ? 1 : -1);
            if (Index >= 0 && Index < this.History.Count)
            {
                if (await this.NavigateAsync(this.History[Index], Index, TreeKey: this.HistoryTreeKeys[Index]))
                    await this.RestoreBrowseStateAsync(Index, this.NavigationVersion);
            }
        }
        finally { this.BrowseHistoryGate.Release(); }
    }
    private Task BackAsync() => this.NavigateBrowseHistoryAsync(false);
    private async void ForwardClick(object Sender, RoutedEventArgs E) => await this.ForwardAsync();
    private Task ForwardAsync() => this.NavigateBrowseHistoryAsync(true);
    private async void UpClick(object Sender, RoutedEventArgs E) => await this.UpAsync();
    private async Task UpAsync() { if (!this.IsVirtualLocation && !string.IsNullOrEmpty(this.CurrentPath) && this.Files.GetParent(this.CurrentPath) is { } Parent) await this.NavigateAsync(Parent, TreeKey: this.NavigationTreeKey); }
    private async void RefreshClick(object Sender, RoutedEventArgs E) => await this.RefreshAndFitColumnsAsync();
    private async Task RefreshAsync(bool RefreshTree = false, bool BackgroundRefresh = false)
    {
        if (string.IsNullOrEmpty(this.CurrentPath) || this.WindowClosed) return;
        if (this.IsComputer || this.IsRecycleBin) { await this.RefreshCurrentFolderAsync(RefreshTree); return; }
        var Version = this.NavigationVersion;
        var Key = this.NavigationTreeKey;
        // Keep the selected node's identity: overlapping bookmark roots can expose
        // the same path in several independent trees. Rebuilding loses its origin.
        await this.RefreshCurrentFolderAsync(RefreshTree, NavigationTreeOnly: true, BackgroundRefresh);
        if (RefreshTree && Version == this.NavigationVersion && Key == this.NavigationTreeKey
            && !this.Loading && this.InlineRenameTarget is null)
            await this.SyncNavigationTreeAsync(Key, this.CurrentPath, Version, Reveal: true, ScrollToSelection: true);
    }
    private void ClearSearchClick(object Sender, RoutedEventArgs E) => this.SearchBox.Clear();
    private void ApplySort()
    {
        if (this.View is null) return;
        using (this.View.DeferRefresh())
        {
            if (this.View is ListCollectionView List) List.CustomSort = null;
            this.View.GroupDescriptions.Clear();
            this.View.SortDescriptions.Clear();
            this.View.SortDescriptions.Add(new(nameof(FileEntry.IsDirectory), ListSortDirection.Descending));
            this.View.SortDescriptions.Add(new(this.IsComputer ? nameof(FileEntry.FullPath) : this.SortProperty, this.IsComputer ? ListSortDirection.Ascending : this.SortDirection));
            if (!this.IsComputer && this.SortProperty != nameof(FileEntry.Name)) this.View.SortDescriptions.Add(new(nameof(FileEntry.Name), ListSortDirection.Ascending));
            this.ApplyFileGroups();
        }
    }
    private void UpdateComputerSorting()
    {
        this.FileGrid.CanUserSortColumns = !this.IsComputer;
        foreach (var Column in this.FileGrid.Columns)
        {
            Column.CanUserSort = !this.IsComputer && Column.SortMemberPath != RowNumberColumnKey;
            Column.SortDirection = this.IsComputer ? (Column.SortMemberPath == nameof(FileEntry.Name) ? ListSortDirection.Ascending : null)
                : Column.SortMemberPath == this.SortProperty ? this.SortDirection : null;
        }
    }
    private void FileGridSorting(object Sender, DataGridSortingEventArgs E)
    {
        E.Handled = true;
        if (this.IsComputer || E.Column.SortMemberPath == RowNumberColumnKey) return;
        this.SortProperty = E.Column.SortMemberPath;
        this.SortDirection = E.Column.SortDirection == ListSortDirection.Descending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        foreach (var Column in this.FileGrid.Columns) Column.SortDirection = null;
        E.Column.SortDirection = this.SortDirection;
        this.ApplySort();
    }
    private System.ComponentModel.ICollectionView? CountedView;
    private bool FileCountsDirty = true;
    private int VisibleFileCount;
    private int VisibleDirectoryCount;

    private void FileCountsChanged(object? Sender, NotifyCollectionChangedEventArgs E)
    {
        if (this.FileCountsDirty) return;
        switch (E.Action)
        {
            case NotifyCollectionChangedAction.Add:
                foreach (FileEntry Entry in E.NewItems!)
                {
                    this.VisibleFileCount++;
                    if (Entry.IsDirectory) this.VisibleDirectoryCount++;
                }
                break;
            case NotifyCollectionChangedAction.Move:
                break;
            default:
                this.FileCountsDirty = true;
                break;
        }
    }

    private void UpdateCounts()
    {
        if (this.StatusText is null || this.View is null) return;
        if (!ReferenceEquals(this.CountedView, this.View))
        {
            if (this.CountedView is not null) this.CountedView.CollectionChanged -= this.FileCountsChanged;
            this.CountedView = this.View;
            this.CountedView.CollectionChanged += this.FileCountsChanged;
            this.FileCountsDirty = true;
        }
        // Selection and status updates are frequent. Recount only after the
        // visible collection changes, without allocating a full row snapshot.
        if (this.FileCountsDirty)
        {
            this.VisibleFileCount = this.VisibleDirectoryCount = 0;
            foreach (FileEntry Entry in this.View)
            {
                this.VisibleFileCount++;
                if (Entry.IsDirectory) this.VisibleDirectoryCount++;
            }
            this.FileCountsDirty = false;
        }
        var Visible = this.VisibleFileCount;
        var Filtered = this.CurrentSearch.IsActive;
        var CountText = Filtered ? LanguageService.Text(this.Searching ? "SearchProgressCount" : "SearchResultsCount", Visible) : LanguageService.Text("ItemsCount", Visible);
        var Selected = this.FileGrid.SelectedItems.Count;
        this.StatusText.Text = CountText + " = " + LanguageService.Text("FolderFileCount", this.VisibleDirectoryCount, Visible - this.VisibleDirectoryCount);
        this.SelectionStatusText.Text = Selected > 0 ? LanguageService.Text("SelectedCount", Selected) : "";
        this.SelectionStatusText.Visibility = Selected > 0 ? Visibility.Visible : Visibility.Collapsed;
        this.StatusText.Foreground = (Brush)FindResource("Muted");
        this.EmptyState.Visibility = Visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        this.EmptyTitle.Text = LanguageService.Text(this.Searching ? "SearchRunning" : Filtered ? "NoResults" : "EmptyFolder");
        this.EmptyDescription.Text = LanguageService.Text(this.Searching ? "SearchScopeHint" : Filtered ? "NoResultsHint" : "EmptyFolderHint");
        if (this.Loading && this.IsRecycleBin && Visible == 0)
        {
            this.EmptyTitle.Text = LanguageService.Text("Opening");
            this.EmptyDescription.Text = "";
        }
        if (this.CurrentSearch.ErrorKey is { } SearchError)
        {
            this.StatusText.Text = LanguageService.Text(SearchError);
            this.EmptyTitle.Text = LanguageService.Text("SearchPatternError");
            this.EmptyDescription.Text = LanguageService.Text(SearchError);
        }
    }
    private FileEntry[] SelectedEntries() => this.FileGrid.SelectedItems.Cast<FileEntry>().ToArray();
    private void FileGridPreviewKeyDown(object Sender, KeyEventArgs E)
    {
        if (!E.Handled && E.Key == Key.Escape && this.MarqueeOrigin is not null)
        {
            this.EndMarqueeSelection(Cancel: true);
            E.Handled = true;
            return;
        }
        if (E.Handled || E.Key != Key.Escape || E.KeyboardDevice.Modifiers != ModifierKeys.None
            || this.FileGrid.SelectedItems.Count == 0) return;
        this.ClearFileSelection();
        E.Handled = true;
    }

    private void FileGridSelectionChanged(object Sender, SelectionChangedEventArgs E)
    {
        if (this.RefreshingFileLayout) return;
        this.SyncTileSelection(E);
        if (!this.ApplyingSearchSelection) this.PendingSearchSelection.Clear();
        if (this.ApplyingMarqueeSelection) return;
        this.UpdateActions();
        this.UpdateCounts();
    }
    private void UpdateActions()
    {
        if (this.BackButton is null) return;
        var HasPath = !string.IsNullOrEmpty(this.CurrentPath);
        this.BackButton.IsEnabled = this.HistoryIndex > 0 && (!this.Loading || this.IsRecycleBin);
        this.ForwardButton.IsEnabled = this.HistoryIndex >= 0 && this.HistoryIndex < this.History.Count - 1 && (!this.Loading || this.IsRecycleBin);
        this.UpButton.IsEnabled = HasPath && !this.IsVirtualLocation && this.Files.GetParent(this.CurrentPath) is not null && !this.Loading;
        this.LoadingBar.Visibility = this.Loading || this.OperationBusy || this.Searching ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(this.HostWindow.ActiveTab, this) && this.HostWindow.PreferencesMenuItem is not null)
            this.HostWindow.PreferencesMenuItem.IsEnabled = !this.Loading && !this.OperationBusy;
    }
    private void SelectPath(string Path, bool Append = false, bool Reveal = true)
    {
        Path = System.IO.Path.TrimEndingDirectorySeparator(Path);
        var Entry = this.Entries.FirstOrDefault(X => SamePath(X.FullPath, Path));
        if (!Append) this.PendingSearchSelection.Clear();
        if (Entry is null || this.View?.Contains(Entry) != true)
        {
            if (this.Searching) this.PendingSearchSelection.Add(Path);
            return;
        }
        this.PendingSearchSelection.Remove(Path);
        this.ApplyingSearchSelection = true;
        try
        {
            if (!Append) { this.FileGrid.SelectedItems.Clear(); this.FileGrid.CurrentItem = Entry; }
            if (!this.FileGrid.SelectedItems.Contains(Entry)) this.FileGrid.SelectedItems.Add(Entry);
            if (Reveal) this.RevealFile(Entry);
        }
        finally { this.ApplyingSearchSelection = false; }
    }
    private async Task OpenSelectedAsync()
    {
        if (this.FileGrid.SelectedItem is not FileEntry Entry || this.Loading) return;
        if (this.IsRecycleBin) { await this.ExecuteRecycleSelectionAsync("properties"); return; }
        if (Entry.IsDirectory) await this.NavigateAsync(Entry.FullPath, TreeKey: this.NavigationTreeKey);
        else this.OpenFileWithDefaultApp(Entry);
    }
    private void OpenFileWithDefaultApp(FileEntry Entry)
    {
        try
        {
            SharedFileHistory.Audit("Open", [Entry.FullPath], "Invoked");
            this.Files.OpenPath(Entry.FullPath, this.FileSystemWorkingDirectory,
                new System.Windows.Interop.WindowInteropHelper(this.HostWindow).Handle);
        }
        catch (Exception Error) { this.ShowNotice(LanguageService.Text("OpenFileError", FriendlyError(Error)), true); }
    }
    private void OpenSelectedFilesWithDefaultApp()
    {
        if (this.Loading || this.IsVirtualLocation) return;
        foreach (var Entry in this.SelectedEntries().Where(Entry => !Entry.IsDirectory)) this.OpenFileWithDefaultApp(Entry);
    }
    private async void FileGridMouseDoubleClick(object Sender, MouseButtonEventArgs E)
    {
        if (FindAncestor<TextBoxBase>(E.OriginalSource as DependencyObject) is not null) return;
        if (E.ChangedButton != MouseButton.Left || FindAncestor<ButtonBase>(E.OriginalSource as DependencyObject) is not null
            || this.FileItemContainer(E.OriginalSource as DependencyObject) is null) return;
        E.Handled = true;
        await this.OpenSelectedAsync();
    }
    private void FileGridRightClick(object Sender, MouseButtonEventArgs E)
    {
        this.PendingFileContextEntries = null;
        if (FindAncestor<DataGridColumnHeader>(E.OriginalSource as DependencyObject) is not null) return;
        var Entries = this.FileContextEntries(E.OriginalSource as DependencyObject);
        this.PendingFileContextEntries = Entries;
        this.PendingFileContextNavigation = this.NavigationVersion;
        if (Entries.Length == 0) this.ClearFileSelection();
        else if (!this.FileGrid.SelectedItems.Contains(Entries[0]))
        { this.FileGrid.SelectedItems.Clear(); this.FileGrid.SelectedItem = Entries[0]; }
    }
    private static TItem? FindAncestor<TItem>(DependencyObject? Item) where TItem : DependencyObject
    {
        while (Item is not null) { if (Item is TItem Found) return Found; Item = VisualTreeHelper.GetParent(Item); }
        return null;
    }
    private void CopyCurrentPathClick(object Sender, RoutedEventArgs E) => this.CopyText(this.CurrentPath, LanguageService.Text("CurrentPathCopied"));
    private void CopyText(string Text, string Message) { if (string.IsNullOrEmpty(Text)) return; try { this.WriteClipboardText(Text); this.ShowNotice(Message); } catch (System.Exception Ex) { this.ShowNotice(LanguageService.Text("ClipboardError", Ex.Message), true); } }
    private void CopySelection(bool Cut)
    {
        if (this.IsComputer && Cut) return;
        if (this.IsRecycleBin) { if (!Cut) _ = this.ExecuteRecycleSelectionAsync("copy"); return; }
        this.CopyFilePathsToClipboard(this.SelectedEntries().Select(Entry => Entry.FullPath).ToArray(), Cut);
    }
    private void CopyFilePathsToClipboard(string[] FilePaths, bool Cut)
    {
        // Publishing selected paths does not mutate files. In particular, a pending
        // navigation or operation must not silently keep the previous clipboard.
        if (FilePaths.Length == 0) return;
        try
        {
            var Paths = new StringCollection();
            Paths.AddRange(FilePaths);
            var Data = new DataObject();
            Data.SetFileDropList(Paths);
            Data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(Cut ? 2 : 1)));
            var CutId = Guid.NewGuid().ToString("N");
            if (Cut) Data.SetData(CutClipboardFormat, CutId);
            this.WriteClipboardFiles(Data);
            FailedFileClipboard = null;
            SetCutClipboard(Cut ? new(CutId, FilePaths.ToHashSet(StringComparer.OrdinalIgnoreCase),
                this.ReadClipboardVersion(), this.ReadClipboardVersion, this.ReadClipboardFiles, this.ClearClipboardFiles) : null);
            SharedFileHistory.Audit(Cut ? "Cut" : "CopyToClipboard", FilePaths);
            this.ShowNotice(LanguageService.Text(Cut ? "CutItemsNotice" : "CopiedItemsNotice", FilePaths.Length));
        }
        catch (System.Exception Ex)
        {
            FailedFileClipboard = (this.ReadClipboardVersion(), Ex.Message);
            this.ShowNotice(LanguageService.Text("ClipboardError", Ex.Message), true);
        }
    }
    private async Task PasteAsync()
    {
        if (this.WindowClosed || this.Loading || this.IsVirtualLocation || this.CurrentPath.Length == 0) return;
        try
        {
            if (FailedFileClipboard is { } Failed && this.ReadClipboardVersion() == Failed.Version)
            {
                this.ShowNotice(LanguageService.Text("ClipboardError", Failed.Error), true);
                return;
            }
            var Data = this.ReadClipboardFiles();
            var ClipboardVersion = this.ReadClipboardVersion();
            if (Data?.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } Paths) { this.ShowNotice(LanguageService.Text("ClipboardEmpty")); return; }
            var Effect = Data.GetData("Preferred DropEffect");
            var EffectBytes = Effect is MemoryStream Stream ? Stream.ToArray() : Effect as byte[];
            var Move = EffectBytes is { Length: >= 4 } Bytes && (BitConverter.ToInt32(Bytes) & 2) != 0;
            var Destination = this.CurrentPath;
            var Success = await this.TransferFilesAsync(Paths, Destination, Move);
            if (Move && this.ReadClipboardVersion() == ClipboardVersion)
            {
                var Remaining = await Task.Run(() => Paths.Where(Path => File.Exists(Path) || Directory.Exists(Path)).ToArray());
                if (this.ReadClipboardVersion() == ClipboardVersion)
                {
                    if (Remaining.Length == 0) { this.ClearClipboardFiles(); SetCutClipboard(null); }
                    else if (Remaining.Length != Paths.Length)
                    {
                        var Notice = this.StatusText.Text;
                        this.CopyFilePathsToClipboard(Remaining, Cut: true);
                        this.ShowNotice(Notice, !Success);
                    }
                }
            }
        }
        catch (System.Exception Ex) { this.ShowNotice(LanguageService.Text("PasteError", FriendlyError(Ex)), true); }
    }
    private async Task NewFolderAsync()
    {
        if (this.Loading || this.IsVirtualLocation || this.CurrentPath.Length == 0) return;
        this.CancelInlineRename();
        var Parent = this.CurrentPath;
        var Navigation = this.NavigationVersion;
        string? NewPath = null;
        await this.RunOperationAsync(LanguageService.Text("CreatingFolder"), () => NewPath = this.CreateDefaultFolder(Parent),
            LanguageService.Text("FolderCreated"), RequiresSta: true, OnSuccessBeforeRefresh: () =>
            {
                if (NewPath is not null && !this.WindowClosed && Navigation == this.NavigationVersion)
                    this.BeginCreatedEntryRename(new FileEntry
                    {
                        FullPath = NewPath, Name = System.IO.Path.GetFileName(NewPath),
                        IsDirectory = true, TypeKey = "TypeFolder", Modified = DateTime.Now
                    });
            });
    }
    private Task RenameAsync()
    {
        if (!this.IsVirtualLocation && !this.Loading && this.SelectedEntries() is { Length: 1 } Entries)
            this.BeginFileRename(Entries[0].FullPath);
        return Task.CompletedTask;
    }
    private async Task DeleteAsync()
    {
        if (this.IsComputer) return;
        if (this.IsRecycleBin) { await this.ExecuteRecycleSelectionAsync("delete"); return; }
        if (this.Loading) return;
        var Entries = this.SelectedEntries();
        if (Entries.Length == 0) return;
        await this.DeleteShellSelectionAsync(Entries.Select(Entry => Entry.FullPath).ToArray(), Permanently: false);
    }
    private long OperationVersion;
    private async Task<bool> RunOperationAsync(string Progress, System.Action Action, string Success,
        bool RequiresSta = false, bool RefreshTabs = true, System.Action? OnSuccessBeforeRefresh = null)
    {
        var Version = ++this.OperationVersion;
        ++this.FolderRefreshVersion;
        this.RefreshTimer.Stop();
        this.ActiveOperations++;
        RunningOperationCount++;
        var Host = this.HostWindow;
        this.UpdateActions();
        this.ShowNotice(Progress);
        System.Exception? Failure = null;
        try
        {
            if (RequiresSta)
            {
                var Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                System.Threading.Thread Thread = new System.Threading.Thread(() => { try { Action(); Completion.SetResult(); } catch (System.Exception Ex) { Completion.SetException(Ex); } }) { IsBackground = true };
                Thread.SetApartmentState(ApartmentState.STA);
                Thread.Start();
                await Completion.Task;
            }
            else await Task.Run(Action);
        }
        catch (System.Exception Ex)
        {
            Failure = Ex is COMException ShellError && ShellContextMenu.IsShellCancellation(ShellError.HResult)
                ? new OperationCanceledException("The Windows operation was cancelled.", Ex) : Ex;
            try { SharedFileHistory.Audit("FileOperation", [], Failure is OperationCanceledException ? "Cancelled" : "Failed", Ex.Message); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        finally
        {
            this.ActiveOperations = Math.Max(0, this.ActiveOperations - 1);
            RunningOperationCount = Math.Max(0, RunningOperationCount - 1);
            this.UpdateActions();
        }
        void ShowResult()
        {
            // A newer operation owns the status line until it finishes.
            if (Version != this.OperationVersion) return;
            if (Failure is OperationCanceledException) this.ShowNotice(LanguageService.Text("OperationCancelled"));
            else if (Failure is not null) this.ShowNotice(LanguageService.Text("OperationIncomplete", FriendlyError(Failure)), true);
            else this.ShowNotice(Success);
        }
        // End progress before any slow folder/tree refresh, including after Cancel.
        ShowResult();
        if (Failure is null) OnSuccessBeforeRefresh?.Invoke();
        if (!RefreshTabs) return Failure is null;
        try
        {
            // The tab may have been closed while the operation ran; other tabs still refresh.
            if (!this.WindowClosed)
            {
                if (this.Loading) this.ScheduleRefresh();
                else await this.RefreshCurrentFolderAsync(true);
            }
            foreach (var Tab in Host.Tabs.Where(Tab => !ReferenceEquals(Tab, this)).OrderByDescending(Tab => Tab.IsTabSelected).ToArray())
            {
                if (Tab.Loading) Tab.ScheduleRefresh();
                else
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    await Tab.RefreshCurrentFolderAsync(false, BackgroundRefresh: true);
                }
            }
        }
        finally { ShowResult(); }
        return Failure is null;
    }
    private void ShowNotice(string Text, bool Error = false) { if (this.WindowClosed) return; this.StatusText.Text = Text; this.StatusText.Foreground = Error ? new SolidColorBrush(Color.FromRgb(176, 81, 61)) : (Brush)this.FindResource("Muted"); }
    private static string FriendlyError(System.Exception Exception) => Exception switch
    {
        UnauthorizedAccessException => LanguageService.Text("AccessDenied"),
        DirectoryNotFoundException => LanguageService.Text("DirectoryMissing"),
        FileNotFoundException => LanguageService.Text("FileMissing"),
        PathTooLongException => LanguageService.Text("PathTooLong"),
        _ => Exception.Message
    };
    internal async void WindowPreviewKeyDown(object Sender, KeyEventArgs E)
    {
        if (this.HandleInlineRenameKey(E)) return;
        System.Windows.Input.Key Key = E.Key == System.Windows.Input.Key.System ? E.SystemKey : E.Key;
        var InputSource = E.OriginalSource as DependencyObject;
        var InTerminal = this.IsTerminalInput(InputSource);
        if (Key == Key.Escape)
        {
            this.DismissFileDragFeedback();
            var Editing = this.AddressEditing;
            var Search = this.SearchTips.Visibility == Visibility.Visible || ReferenceEquals(FindAncestor<TextBox>(InputSource), this.SearchBox)
                || InputSource is null && this.SearchBox.IsKeyboardFocusWithin;
            if (Editing) this.CancelAddressEdit();
            this.DismissSearchTips();
            var CancelledCut = !this.OperationBusy && this.CancelCutClipboard();
            if (this.MarqueeOrigin is not null) this.EndMarqueeSelection(Cancel: true);
            else if (this.IsFileInput(InputSource) && !Editing && !Search && !CancelledCut
                && (this.FileGrid.SelectedItems.Count > 0 || this.MainPanelDragCandidate is not null
                    || this.MainPanelDeferredSelection is not null || this.PendingSearchSelection.Count > 0)) this.ClearFileSelection();
            else if (!Editing && !Search && !CancelledCut && !InTerminal) return;
            this.FocusMainFilePanel();
            E.Handled = true;
            return;
        }
        var Modifiers = E.KeyboardDevice.Modifiers;
        if (Key == Key.C && Modifiers == ModifierKeys.Control && this.TryCopySidebarFolderPath(E.OriginalSource as DependencyObject))
        {
            E.Handled = true;
            return;
        }
        var Shortcut = KeyboardShortcut.Match(this.ShortcutBindings, Key, Modifiers);
        if (Shortcut?.TerminalOnly == true)
        {
            E.Handled = this.HandleTerminalFontGesture(KeyboardShortcut.Format(Key, Modifiers));
            return;
        }
        if (InTerminal && Shortcut?.Id is not ("ToggleTerminal" or "ToggleSidebar" or "Search" or "NewWindow" or "SelectAll" or "Preferences")) return;
        var InText = InputSource is null ? Keyboard.FocusedElement is TextBoxBase : FindAncestor<TextBoxBase>(InputSource) is not null;
        var InFileList = this.IsFileInput(InputSource);
        if (!CanHandleShortcut(Shortcut, Key, Modifiers, InText, InFileList)) return;
        E.Handled = true;
        if ((Shortcut?.Id is "NewWindow" or "ToggleSidebar" or "Preferences" or "OpenWithDefault") && E.IsRepeat) return;
        await this.HandleShortcutAsync(Key, Modifiers, InText, InFileList);
    }
    private async Task ConfigureWatcherAsync()
    {
        var Path = this.CurrentPath;
        if (this.Watcher is { } Existing && SamePath(Existing.Path, Path)) return;
        this.StopWatchingFolder();
        if (this.IsVirtualLocation) return;
        var Generation = this.WatcherGeneration;
        var Probe = AppMain.SmokeTest ? this.BeforeFolderWatcherForTests : null;
        void FolderChanged(bool MetadataOnly = false)
        {
            if (Volatile.Read(ref this.WatcherGeneration) == Generation) this.ScheduleRefresh(MetadataOnly);
        }
        // Opening the root watcher can block on remote and removable drives.
        // Keep the file panel usable while this setup runs.
        var Watch = await Task.Run(async () =>
        {
            try
            {
                if (Probe is not null) await Probe(Path);
                return new DirectoryChangeSubscription(Path, Recursive: false,
                    Event => FolderChanged(Event.ChangeType == WatcherChangeTypes.Changed), () => FolderChanged());
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null; // Manual refresh remains available if the root cannot be watched.
            }
        });
        if (Generation == this.WatcherGeneration) this.Watcher = Watch;
        else Watch?.Dispose();
    }

    private void StopWatchingFolder()
    {
        Interlocked.Increment(ref this.WatcherGeneration);
        this.Watcher?.Dispose();
        this.Watcher = null;
    }
    private void ScheduleRefresh() => this.ScheduleRefresh(MetadataOnly: false);

    private void ScheduleRefresh(bool MetadataOnly)
    {
        if (this.WindowClosed || Dispatcher.HasShutdownStarted) return;
        if (MetadataOnly) Volatile.Write(ref this.LastFolderWrite, Environment.TickCount64);
        else Interlocked.Exchange(ref this.ImmediateFolderRefresh, 1);
        // Merge download writes until they settle. Creates, removes and renames
        // still use the first deadline so new or completed downloads appear promptly.
        if (Interlocked.Exchange(ref this.RefreshDispatchQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref this.RefreshDispatchQueued, 0);
            this.RefreshDispatchCount++;
            if (this.WindowClosed) return;
            // Search results are a snapshot. Background writes must not restart a full recursive scan.
            if (this.CurrentSearch.IsActive) { this.FolderRefreshPending = true; return; }
            if (!this.RefreshTimer.IsEnabled)
            {
                this.FolderRefreshStarted = Environment.TickCount64;
                this.RefreshTimer.Start();
            }
        });
    }
    internal async void PreferencesClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        await this.OpenPreferencesAsync();
    }

    private async Task OpenPreferencesAsync()
    {
        this.HostWindow.FileMenu.IsOpen = false;
        if (this.Loading || this.OperationBusy) return;
        new PreferencesWindow(this.HostWindow, Code => this.ChangeLanguage(Code), this.Settings.ShowGridLines,
            Value => this.ChangeSharedUI(() => this.ChangeGridLines(Value)),
            this.Settings.ShowHidden, this.ChangeShowHiddenAsync, this.Settings.Use12HourClock, this.ChangeTimeFormat,
            this.GetColumnPreferences(), (Key, Value) => this.TryChangeSharedUI(() => this.ChangeColumnEnabled(Key, Value)),
            this.Settings.BoldAllFonts, Value => this.ChangeSharedUI(() => this.ChangeBoldAllFonts(Value)),
            this.GetFontOptions(), (Key, Value) => this.TryChangeSharedUI(() => this.ChangeUIFontSize(Key, Value)),
            this.RestoreDefaultPreferencesAsync, this.ShortcutBindings, this.ChangeShortcut,
            this.GetTerminalFontSize(), this.GetTerminalBackgroundColor(), this.ChangeTerminalFontSize, this.ChangeTerminalBackgroundColor,
            this.GetTerminalForegroundColor(), this.ChangeTerminalForegroundColor,
            this.Settings.ExitOnClose, this.ChangeExitOnClose, this.Settings.CopyOnDrop, this.ChangeCopyOnDrop,
            this.Settings.CalculateFolderSizes, this.ChangeCalculateFolderSizes,
            this.Settings.ShowBookmarkPaths, Value => this.ChangeSharedUI(() => this.ChangeShowBookmarkPaths(Value)),
            this.Settings.ShowSidebarDriveUsage, Value => this.ChangeSharedUI(() => this.ChangeShowSidebarDriveUsage(Value)),
            this.HostWindow.ShareSidebarVisibilityInPane, this.ChangeSidebarVisibilitySharing,
            this.Settings.AutoFitColumnsOnNavigation, Value => this.AutoFitColumnsPreferenceUpdate = this.ChangeAutoFitColumnsOnNavigationAsync(Value),
            this.Settings.SeparatePinnedTabs, Value => this.ChangeSharedUI(() => this.ChangeSeparatePinnedTabs(Value)),
            this.ReadStartOnLogin(), this.ChangeStartOnLogin,
            this.Settings.RepositoryPairs ?? [], this.ChangeRepositoryPairs).ShowDialog();
        await this.HostWindow.SynchronizePreferencesAsync(this);
    }

    internal void DisposePage()
    {
        if (this.WindowClosed) return;
        this.EndMarqueeSelection();
        this.WindowClosed = true;
        this.UpdateThumbnailCacheFolder();
        this.ResetThumbnailViewport();
        this.ShellColumnsCancellation?.Cancel();
        this.ShellColumnsCancellation?.Dispose();
        this.ShellColumnsCancellation = null;
        this.SubdirectoryProbeCancellation?.Cancel();
        this.SubdirectoryProbeCancellation?.Dispose();
        this.SubdirectoryProbeCancellation = null;
        if (this.AddressChildrenMenu is { } Children) Children.IsOpen = false;
        this.CloseRecycleBinView();
        CutClipboardChanged -= this.RefreshCutFeedback;
        this.ClearFileTransferFeedback();
        this.ReleaseTerminalSession();
        this.TerminalSurface?.Dispose();
        this.CancelAddressNavigation();
        this.CancelSidebarFolderClick();
        this.CancelSearch();
        this.NavigationReadCancellation?.Cancel();
        this.NavigationVersion++;
        this.CancelFolderSizes();
        this.StopWatchingFolder();
        this.RefreshTimer.Stop();
        this.DriveUsageTimer.Stop();
        this.FileViewSaveTimer?.Stop();
        this.MarqueeScrollTimer?.Stop();
        this.StopVersionControl();
        if (this.CountedView is not null)
        {
            this.CountedView.CollectionChanged -= this.FileCountsChanged;
            this.CountedView = null;
        }
        // Detach bindings and clear per-tab caches so closed tabs and their
        // FileEntry/FolderNode/DataGridColumn trees are immediately reclaimable.
        this.SyncingFileViews = true;
        try { this.FileGrid.ItemsSource = null; this.FileTiles.ItemsSource = null; }
        finally { this.SyncingFileViews = false; }
        this.FileGrid.Columns.Clear();
        this.ColumnsByKey.Clear();
        this.ColumnHeaderHintStyles.Clear();
        this.FolderTree.ItemsSource = null;
        this.FavoritesList.ItemsSource = null;
        this.SidebarSectionsList.ItemsSource = null;
        this.StickyAncestorNodes.Clear();
        this.StickySidebarAncestors.ItemsSource = null;
        this.StickySidebarRoot.DataContext = null;
        this.StickySidebarSection.DataContext = null;
        this.StickySectionTarget = null;
        this.StickyRowLayouts.Clear();
        this.Entries = [];
        this.FolderEntries = [];
        this.View = null;
        this.Roots.Clear();
        this.CustomCategories.Clear();
        this.SidebarSections.Clear();
        this.History.Clear();
        this.HistoryTreeKeys.Clear();
        this.BrowseStates.Clear();
        this.PendingSearchSelection.Clear();
        this.ClearLifecycleHandlers();
    }

    [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
    private static extern uint GetClipboardSequenceNumber();
}
