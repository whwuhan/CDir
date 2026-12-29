using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using CDir.Controls;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private readonly VersionControlService VersionControl = new(DiscoveryBoundary: AppMain.SmokeTest ? AppMain.SmokeRoot : null, CacheResults: true)
    {
        SharedSvnQueries = AppMain.SharedSvnQueries
    };
    private readonly DispatcherTimer VersionDebounce = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private const int SidebarVersionRefreshDelay = 180;
    private long LastSidebarScroll;
    private bool IsSidebarScrolling => Environment.TickCount64 - this.LastSidebarScroll < SidebarVersionRefreshDelay;
    private readonly Dictionary<string, DirectoryChangeSubscription> VersionWatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> VersionMetadataStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> VersionPrimedRoots = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<VersionSnapshot> VersionSnapshots = [];
    private IReadOnlyList<VersionSnapshot>? CachedStatusSnapshots;
    private readonly Dictionary<string, VersionStatus> VersionStatusByPath = new(StringComparer.Ordinal);
    private CancellationTokenSource? VersionCancellation;
    private long VersionEpoch;
    private int VersionInvalidationQueued;
    private bool VersionRefreshPending;
    private int VersionQueryNavigation;
    private long VersionMainEpoch;
    private bool VersionQueryIncludesSidebar;
    private string[] VersionReadDirectories = [];
    private long VersionReadEpoch = -1;
    private int VersionReadNavigation = -1;
    internal long VersionReadCount;

    private bool AffectsVersionPath(string Item, string? Changed)
    {
        if (Changed is null) return true;
        if (SamePath(Item, Changed) || Item.StartsWith(Changed.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || Changed.StartsWith(Item.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        var Normalized = Changed.Replace('/', '\\');
        if (!Normalized.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase) && !Normalized.Contains("\\.svn\\", StringComparison.OrdinalIgnoreCase)) return false;
        return this.VersionSnapshots.Any(Snapshot => Snapshot.Contains(Item) && Snapshot.WatchDirectories.Any(Root =>
            SamePath(Root, Changed) || Changed.StartsWith(Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    private void InitializeVersionControl()
    {
        this.VersionDebounce.Tick += async (_, _) =>
        {
            if (this.IsSidebarScrolling || this.VersionCancellation is not null && this.VersionQueryNavigation == this.NavigationVersion) return;
            this.VersionDebounce.Stop();
            if (!this.IsTabSelected && this.VersionReadCount == 0) return;
            if (this.Loading) { this.ScheduleVersionRefresh(); return; }
            await this.RefreshVersionStatusesAsync();
        };
        this.VersionControl.RepositoryLocated += Path =>
        {
            // RepositoryLocated runs on the query worker. Never hash index/database
            // files on the UI dispatcher, including large working-copy metadata.
            if (this.VersionPrimedRoots.TryAdd(Path, 0)) this.PrimeVersionMetadata(Path);
            if (!this.WindowClosed && !Dispatcher.HasShutdownStarted)
                Dispatcher.Invoke(() => { if (!this.WindowClosed) this.EnsureVersionWatcher(Path); });
        };
    }

    private IEnumerable<FolderNode> AllVersionNodes(IEnumerable<FolderNode>? Roots = null, bool ExpandedOnly = false)
    {
        var RootNodes = (Roots ?? this.Roots.Concat(this.SidebarBookmarkRoots())).ToArray();
        var Pending = new Stack<FolderNode>(RootNodes.Length);
        for (var Index = RootNodes.Length - 1; Index >= 0; Index--) Pending.Push(RootNodes[Index]);
        while (Pending.TryPop(out var Node))
        {
            if (!Node.IsPlaceholder) yield return Node;
            if (ExpandedOnly && !Node.IsExpanded) continue;
            for (var Index = Node.Children.Count - 1; Index >= 0; Index--) Pending.Push(Node.Children[Index]);
        }
    }

    private IEnumerable<FolderNode> VisibleVersionNodes()
    {
        // Bookmark headers and their independent child trees participate just like drive trees.
        // Use icon bounds: an expanded TreeViewItem includes its entire subtree in its height.
        IEnumerable<FolderNode> Visit(DependencyObject Parent)
        {
            if (Parent is SidebarTreeItemsPanel Panel)
            {
                var Top = -Panel.TranslatePoint(new Point(), this.SidebarScroll).Y;
                foreach (var Child in Panel.RealizedChildrenInRange(Top, Top + this.SidebarScroll.ViewportHeight))
                    if (Child.IsVisible)
                        foreach (var Node in Visit(Child)) yield return Node;
                yield break;
            }
            var Count = VisualTreeHelper.GetChildrenCount(Parent);
            for (var Index = 0; Index < Count; Index++)
            {
                var Child = VisualTreeHelper.GetChild(Parent, Index);
                if (Child is UIElement { IsVisible: false }) continue;
                if (Child is ShellIcon Icon)
                {
                    var Node = Icon.DataContext switch
                    {
                        FolderNode Folder => Folder,
                        CategoryFolder Folder => Folder.Node,
                        FavoriteLocation Folder => Folder.Node,
                        _ => null
                    };
                    var Top = Icon.TranslatePoint(new Point(), this.SidebarScroll).Y;
                    if (Node is { IsPlaceholder: false } && !ShellLocations.IsVirtual(Node.FullPath)
                        && Top + Icon.ActualHeight > 0 && Top < this.SidebarScroll.ViewportHeight)
                        yield return Node;
                }
                else foreach (var Node in Visit(Child)) yield return Node;
            }
        }
        return Visit(this.SidebarSectionsList).Distinct();
    }

    private void ScheduleVersionRefresh()
    {
        // A restored tab has no visible badges until one of the panes selects it.
        if (this.WindowClosed || !this.IsTabSelected && this.VersionReadCount == 0) return;
        if (!this.VersionDebounce.IsEnabled) this.VersionDebounce.Start();
    }

    private void SidebarScrollChanged(object Sender, ScrollChangedEventArgs E)
    {
        this.QueueStickySidebarUpdate();
        if (E.HorizontalChange != 0 && E.OriginalSource is ScrollViewer Viewer) this.RevealCategoryOverlayOnScroll(Viewer);
        if (!ReferenceEquals(E.OriginalSource, this.SidebarScroll)) return;
        if (E.VerticalChange != 0) this.LastSidebarScroll = Environment.TickCount64;
        if (E.VerticalChange != 0 || E.ExtentHeightChange != 0 || E.ViewportHeightChange != 0) this.ScheduleVersionRefresh();
    }

    private void InvalidateVersionStatuses(string? Path = null)
    {
        this.VersionControl.Invalidate(Path);
        Interlocked.Increment(ref this.VersionEpoch);
        var AffectsMain = this.CurrentPath.Length > 0 && this.AffectsVersionPath(this.CurrentPath, Path);
        if (AffectsMain) Interlocked.Increment(ref this.VersionMainEpoch);
        if (this.WindowClosed || Dispatcher.HasShutdownStarted) return;
        if (Interlocked.Exchange(ref this.VersionInvalidationQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref this.VersionInvalidationQueued, 0);
            if (this.WindowClosed) return;
            // Keep verified badges while checking notifications. Read-only VCS operations
            // and metadata maintenance must never flash every icon back to pending.
            if (AffectsMain && this.VersionQueryIncludesSidebar) this.VersionCancellation?.Cancel();
            this.ScheduleVersionRefresh();
        });
    }

    private async Task RefreshVersionStatusesAsync()
    {
        if (this.IsVirtualLocation) return;
        if (this.WindowClosed || this.CurrentPath.Length == 0) return;
        this.VersionDebounce.Stop();
        if (this.VersionCancellation is not null)
        {
            this.VersionRefreshPending = true;
            if (this.VersionQueryNavigation != this.NavigationVersion) this.VersionCancellation.Cancel();
            return;
        }
        this.VersionRefreshPending = false;
        using var Cancellation = new CancellationTokenSource();
        this.VersionCancellation = Cancellation;
        var Epoch = Interlocked.Read(ref this.VersionEpoch);
        var MainEpoch = Interlocked.Read(ref this.VersionMainEpoch);
        var Navigation = this.NavigationVersion;
        this.VersionQueryNavigation = Navigation;
        this.VersionQueryIncludesSidebar = false;
        var MainEntries = this.CurrentSearch.IsActive ? this.View?.Cast<FileEntry>() ?? [] : this.Entries;
        var MainDirectories = new[] { this.CurrentPath }
            .Concat(MainEntries.Where(Entry => Entry.IsDirectory && Entry.Name is not ".git" and not ".svn").Select(Entry => Entry.FullPath))
            // Recursive results can be files inside deeper/nested repositories.
            // SVN's shallow scopes must include each result's containing folder.
            .Concat(this.CurrentSearch.IsActive ? MainEntries.Where(Entry => !Entry.IsDirectory)
                .Select(Entry => Path.GetDirectoryName(Entry.FullPath)!).Where(Directory => Directory is not null) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var VisibleNodes = this.VisibleVersionNodes().ToArray();
        var Directories = MainDirectories.Concat(VisibleNodes.Select(Node => Node.FullPath))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (this.VersionReadEpoch == Epoch && this.VersionReadNavigation == Navigation
            && Directories.SequenceEqual(this.VersionReadDirectories, StringComparer.OrdinalIgnoreCase))
        {
            this.VersionCancellation = null;
            this.ApplyVersionSnapshots(VisibleNodes); // Newly materialized controls still receive their cached badges.
            return;
        }
        this.VersionReadCount++;
        async Task PublishReadyAsync(VersionSnapshot Snapshot)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (Cancellation.IsCancellationRequested || this.WindowClosed || Navigation != this.NavigationVersion) return;
                if (!Snapshot.IsComplete && Snapshot.Error is null && this.VersionSnapshots.Any(Previous => SamePath(Previous.Root, Snapshot.Root)
                    && Previous.IsComplete && Previous.Error is null)) return;
                var ScopedMain = !this.VersionQueryIncludesSidebar && !SamePath(Snapshot.CoverageRoot, Snapshot.Root);
                if (ScopedMain ? MainEpoch != Interlocked.Read(ref this.VersionMainEpoch) : Epoch != Interlocked.Read(ref this.VersionEpoch)) return;
                var WholeRepository = Snapshot.IsComplete && Snapshot.Error is null && SamePath(Snapshot.CoverageRoot, Snapshot.Root);
                this.VersionSnapshots = this.VersionSnapshots.Where(Previous => !SamePath(Previous.Root, Snapshot.Root)
                    || (!WholeRepository && !SamePath(Previous.CoverageRoot, Snapshot.CoverageRoot)))
                    .Append(Snapshot).OrderByDescending(Item => Item.CoverageRoot.Length).ToArray();
                this.ApplyVersionSnapshots(VisibleNodes, Complete: false);
            });
        }
        try
        {
            // Sidebars can contain slow or offline working copies. Display the main
            // pane first; completed repositories publish independently afterwards.
            var MainSnapshots = await this.VersionControl.ReadAsync(MainDirectories, Cancellation.Token, ShallowSvn: true,
                SnapshotReady: PublishReadyAsync, PriorityDirectory: this.CurrentSearch.IsActive ? null : this.CurrentPath);
            var Snapshots = MainSnapshots;
            if (Directories.Length > MainDirectories.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            {
                this.VersionQueryIncludesSidebar = true;
                Snapshots = await this.VersionControl.ReadAsync(Directories, Cancellation.Token, ShallowSvn: true, SnapshotReady: PublishReadyAsync);
            }
            if (Cancellation.IsCancellationRequested || this.WindowClosed || Navigation != this.NavigationVersion || Epoch != Interlocked.Read(ref this.VersionEpoch)) return;
            this.VersionSnapshots = Snapshots.Concat(MainSnapshots.Where(Main => !SamePath(Main.CoverageRoot, Main.Root)
                && Snapshots.Any(Full => SamePath(Full.Root, Main.Root) && Full.Error is not null)))
                .Distinct().OrderByDescending(Snapshot => Snapshot.CoverageRoot.Length).ToArray();
            this.ApplyVersionSnapshots(VisibleNodes);
            this.ConfigureVersionWatchers();
            this.VersionReadDirectories = Directories;
            this.VersionReadEpoch = Epoch;
            this.VersionReadNavigation = Navigation;
        }
        catch (OperationCanceledException) { }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (!Cancellation.IsCancellationRequested && !this.WindowClosed && Navigation == this.NavigationVersion)
            {
                this.VersionSnapshots = this.VersionSnapshots.Select(Snapshot => VersionSnapshot.Unavailable(Snapshot.Root, Snapshot.Provider, Error.Message)).ToArray();
                this.ApplyVersionSnapshots(VisibleNodes);
            }
        }
        finally
        {
            if (ReferenceEquals(this.VersionCancellation, Cancellation)) this.VersionCancellation = null;
            this.VersionQueryIncludesSidebar = false;
            if (this.VersionRefreshPending || Epoch != Interlocked.Read(ref this.VersionEpoch) || Navigation != this.NavigationVersion) this.ScheduleVersionRefresh();
        }
    }

    private VersionStatus CachedVersionStatus(string Path)
    {
        if (!ReferenceEquals(this.CachedStatusSnapshots, this.VersionSnapshots))
        {
            this.VersionStatusByPath.Clear();
            this.CachedStatusSnapshots = this.VersionSnapshots;
        }
        if (this.VersionSnapshots.Count == 0) return VersionStatus.None;
        if (this.VersionStatusByPath.TryGetValue(Path, out var Cached)) return Cached;
        var Status = VersionStatus.None;
        foreach (var Snapshot in this.VersionSnapshots)
            if (Snapshot.Covers(Path)) { Status = Snapshot.GetStatus(Path); break; }
        // Bound path retention even when a long recursive search continually
        // replaces its displayed batch without changing repository snapshots.
        if (this.VersionStatusByPath.Count >= 65536) this.VersionStatusByPath.Clear();
        this.VersionStatusByPath[Path] = Status;
        return Status;
    }

    private void ApplyMainVersionSnapshots()
    {
        foreach (var Entry in this.Entries) Entry.VersionStatus = this.CachedVersionStatus(Entry.FullPath);
        this.AddressIcon.VersionStatus = this.CachedVersionStatus(this.CurrentPath);
    }

    private void ApplyVersionSnapshots(IReadOnlyCollection<FolderNode>? Requested = null, bool Complete = true)
    {
        this.ApplyMainVersionSnapshots();
        // A query started before the gesture can still finish during it.
        if (this.IsSidebarScrolling)
        {
            if (Complete) this.ScheduleVersionRefresh();
            return;
        }
        var RequestedNodes = Complete ? (Requested ?? this.VisibleVersionNodes()).ToHashSet() : [];
        var ExpandedRoots = this.SidebarSections.Select(this.SidebarSectionElement).OfType<Expander>()
            .Where(Section => Section.IsExpanded).SelectMany(this.CategoryFolderRoots);
        var ExpandedNodes = Complete ? this.AllVersionNodes(ExpandedRoots, ExpandedOnly: true).ToHashSet() : [];
        foreach (var Node in this.AllVersionNodes())
        {
            var Status = this.CachedVersionStatus(Node.FullPath);
            // Leaving the viewport changes the query scope, not the verified
            // status. Clear an absent badge only after querying it or collapsing its branch.
            if (Status != VersionStatus.None || Complete && (RequestedNodes.Contains(Node) || !ExpandedNodes.Contains(Node)))
                Node.VersionStatus = Status;
        }
    }

    private void ConfigureVersionWatchers()
    {
        var Paths = this.VersionSnapshots.SelectMany(Snapshot => Snapshot.WatchDirectories).Select(Path => System.IO.Path.TrimEndingDirectorySeparator(Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var Wanted = Paths.Where(Path => !Paths.Any(Other => !string.Equals(Path, Other, StringComparison.OrdinalIgnoreCase)
            && Path.StartsWith(Other.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var Old in this.VersionWatchers.Keys.Where(Path => !Wanted.Contains(Path)).ToArray())
        {
            this.VersionControl.Invalidate(Old); // Unwatched repositories must be queried again when revisited.
            this.VersionWatchers[Old].Dispose();
            this.VersionWatchers.Remove(Old);
            this.VersionPrimedRoots.TryRemove(Old, out _);
            foreach (var Metadata in this.VersionMetadataStamps.Keys.Where(Path => Path.StartsWith(Old.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
                this.VersionMetadataStamps.TryRemove(Metadata, out _);
        }
        foreach (var Path in Wanted) this.EnsureVersionWatcher(Path);
    }

    private static bool IsVersionStatusChange(string Path)
    {
        var Normalized = Path.Replace('/', '\\');
        var SvnIndex = Normalized.IndexOf("\\.svn\\", StringComparison.OrdinalIgnoreCase);
        if (SvnIndex >= 0)
        {
            var SvnRelative = Normalized[(SvnIndex + 6)..];
            return SvnRelative.Equals("wc.db", StringComparison.OrdinalIgnoreCase)
                || SvnRelative.Equals("wc.db-wal", StringComparison.OrdinalIgnoreCase)
                || SvnRelative.Equals("entries", StringComparison.OrdinalIgnoreCase)
                || SvnRelative.Equals("format", StringComparison.OrdinalIgnoreCase);
        }
        var Index = Normalized.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase);
        if (Index < 0) return true;
        var Relative = Normalized[(Index + 6)..];
        if (Relative.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) return false;
        return Relative.Equals("index", StringComparison.OrdinalIgnoreCase) || Relative.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
            || Relative.Equals("packed-refs", StringComparison.OrdinalIgnoreCase) || Relative.Equals("refs", StringComparison.OrdinalIgnoreCase) || Relative.StartsWith("refs\\", StringComparison.OrdinalIgnoreCase)
            || Relative.Equals("config", StringComparison.OrdinalIgnoreCase) || Relative.Equals("config.worktree", StringComparison.OrdinalIgnoreCase)
            || Relative.Equals("commondir", StringComparison.OrdinalIgnoreCase) || Relative.Equals("info", StringComparison.OrdinalIgnoreCase)
            || Relative.Equals("info\\attributes", StringComparison.OrdinalIgnoreCase) || Relative.Equals("info\\exclude", StringComparison.OrdinalIgnoreCase) || Relative.StartsWith("worktrees\\", StringComparison.OrdinalIgnoreCase)
            || Relative.StartsWith("modules\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadVersionMetadataStamp(string Path, bool SvnDatabase = false)
    {
        try
        {
            using var Stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                SvnDatabase ? 1 : 4096);
            if (!SvnDatabase) return Convert.ToHexString(SHA256.HashData(Stream));
            // The rollback-journal SQLite header includes the transaction change
            // counter. WAL and unrecognized headers always trigger a fresh status.
            Span<byte> Header = stackalloc byte[100];
            if (Stream.ReadAtLeast(Header, Header.Length, false) != Header.Length
                || !Header.StartsWith("SQLite format 3\0"u8) || Header[18] != 1 || Header[19] != 1
                || !Header.Slice(24, 4).SequenceEqual(Header.Slice(92, 4))) return null;
            return $"{Stream.Length}:{Convert.ToHexString(Header)}";
        }
        catch (FileNotFoundException) { return "missing"; }
        catch (DirectoryNotFoundException) { return "missing"; }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { return null; }
    }

    private bool IsUnversionedSvnFile(string Path)
    {
        var Snapshot = Volatile.Read(ref this.VersionSnapshots).FirstOrDefault(Item => Item.Covers(Path));
        return Snapshot is { Provider: "SVN", IsComplete: true, Error: null }
            && Snapshot.GetStatus(Path).State is VersionState.Ignored or VersionState.Untracked;
    }

    private bool HasVersionStatusChange(string Path, bool Replaced = false)
    {
        if (!IsVersionStatusChange(Path)) return false;
        var Normalized = Path.Replace('/', '\\');
        if (!Normalized.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase) && !Normalized.Contains("\\.svn\\", StringComparison.OrdinalIgnoreCase)) return true;
        var SvnDatabase = Normalized.EndsWith(@"\.svn\wc.db", StringComparison.OrdinalIgnoreCase);
        if (Normalized.EndsWith(@"\.svn\wc.db-wal", StringComparison.OrdinalIgnoreCase)) return true;
        var Stamp = ReadVersionMetadataStamp(Path, SvnDatabase);
        if (Stamp is null) return true;
        var Previous = this.VersionMetadataStamps.GetValueOrDefault(Path);
        this.VersionMetadataStamps[Path] = Stamp;
        return Previous != Stamp || SvnDatabase && Replaced;
    }

    private void PrimeVersionMetadata(string Root)
    {
        var GitRoot = System.IO.Path.Combine(Root, ".git");
        if (!Directory.Exists(GitRoot)) GitRoot = File.Exists(System.IO.Path.Combine(Root, "HEAD"))
            && (File.Exists(System.IO.Path.Combine(Root, "index")) || Directory.Exists(System.IO.Path.Combine(Root, "objects"))
                || File.Exists(System.IO.Path.Combine(Root, "commondir"))) ? Root : null;
        foreach (var Relative in GitRoot is null ? Array.Empty<string>() : new[] { "index", "HEAD", "packed-refs", "config", "info/exclude", "info/attributes" })
        {
            var Metadata = System.IO.Path.GetFullPath(System.IO.Path.Combine(GitRoot!, Relative));
            if (ReadVersionMetadataStamp(Metadata) is { } Stamp) this.VersionMetadataStamps.TryAdd(Metadata, Stamp);
        }
        foreach (var Relative in new[] { "wc.db", "entries", "format" })
        {
            var Metadata = System.IO.Path.GetFullPath(System.IO.Path.Combine(Root, ".svn", Relative));
            if (ReadVersionMetadataStamp(Metadata, SvnDatabase: Relative == "wc.db") is { } Stamp)
                this.VersionMetadataStamps.TryAdd(Metadata, Stamp);
        }
    }

    private void EnsureVersionWatcher(string Path)
    {
        Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Path));
        if (this.VersionWatchers.Keys.Any(Root => Path.StartsWith(Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) return;
        if (this.VersionWatchers.ContainsKey(Path)) return;
        try
        {
            this.VersionWatchers.Add(Path, new DirectoryChangeSubscription(Path, Recursive: true, Event =>
            {
                if (Event is RenamedEventArgs Renamed)
                {
                    if (this.HasVersionStatusChange(Renamed.FullPath, Replaced: true)
                        | this.HasVersionStatusChange(Renamed.OldFullPath, Replaced: true)) this.InvalidateVersionStatuses();
                    return;
                }
                // A write to an already ignored or untracked file cannot change its badge.
                if (Event.ChangeType == WatcherChangeTypes.Changed
                    && (Directory.Exists(Event.FullPath) || this.IsUnversionedSvnFile(Event.FullPath))) return;
                if (this.HasVersionStatusChange(Event.FullPath, Replaced: Event.ChangeType != WatcherChangeTypes.Changed))
                    this.InvalidateVersionStatuses(Event.FullPath);
            }, () => this.InvalidateVersionStatuses()));
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // F5 remains available if the root cannot be watched.
        }
    }

    private void StopVersionControl()
    {
        this.VersionDebounce.Stop();
        this.VersionCancellation?.Cancel();
        foreach (var (Path, Watcher) in this.VersionWatchers)
        {
            Watcher.Dispose();
            AppMain.SharedSvnQueries.Invalidate(Path);
        }
        this.VersionWatchers.Clear();
        this.VersionMetadataStamps.Clear();
        this.VersionPrimedRoots.Clear();
        this.VersionControl.ClearCache();
        this.VersionSnapshots = [];
        this.CachedStatusSnapshots = null;
        this.VersionStatusByPath.Clear();
        this.VersionStatusByPath.TrimExcess();
        this.VersionReadDirectories = [];
    }
}
