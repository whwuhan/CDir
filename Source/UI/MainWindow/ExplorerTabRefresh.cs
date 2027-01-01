using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private long FolderRefreshVersion;
    private readonly SemaphoreSlim FolderRefreshGate = new(1);

    // Refresh the current location without navigating, rebuilding its controls, or
    // collapsing the sidebar. A later navigation/operation always wins an old read.
    private async Task RefreshCurrentFolderAsync(bool RefreshTree, bool NavigationTreeOnly = false, bool BackgroundRefresh = false)
    {
        // A watcher read must not supersede the refresh awaited by a completed
        // operation. Serialize reads so completion also means the visible rows are current.
        await this.FolderRefreshGate.WaitAsync();
        try
        {
            var Navigation = this.NavigationVersion;
            await this.WaitForFileThumbAsync();
            if (this.FolderListingCompletion is { } Listing) await Listing.Task;
            if (Navigation == this.NavigationVersion)
                await this.RefreshCurrentFolderCoreAsync(RefreshTree, NavigationTreeOnly, BackgroundRefresh);
        }
        finally { this.FolderRefreshGate.Release(); }
    }

    private async Task RefreshCurrentFolderCoreAsync(bool RefreshTree, bool NavigationTreeOnly, bool BackgroundRefresh)
    {
        if (this.WindowClosed || this.CurrentPath.Length == 0) return;
        if (this.InlineRenameTarget is not null) { this.FolderRefreshPending = true; return; }
        if (this.IsRecycleBin) { await this.RefreshRecycleBinAsync(); return; }
        if (this.IsComputer)
        {
            var Version = this.NavigationVersion;
            var Drives = this.Roots.ToArray();
            var Entries = await Task.Run(() => this.ReadDriveRows(Drives));
            await this.WaitForFileThumbAsync();
            if (!this.WindowClosed && Version == this.NavigationVersion && this.IsComputer)
            {
                this.FolderEntries = Entries;
                this.RefreshFileRows(Entries);
            }
            return;
        }
        var Request = ++this.FolderRefreshVersion;
        var Navigation = this.NavigationVersion;
        var Search = this.SearchVersion;
        var Path = this.CurrentPath;
        var ShowHidden = this.Settings.ShowHidden;
        var Roots = this.NavigationTreeKey == "folder-tree" ? this.Roots.ToArray()
            : this.NavigationSection(this.NavigationTreeKey) is { } Section ? this.CategoryFolderRoots(Section) : [];
        var Nodes = RefreshTree ? this.AllVersionNodes(NavigationTreeOnly ? Roots : null).Where(Node => Node.IsLoaded && Node.LoadTask is null)
            .Select(Node => (Node, Version: Node.LoadVersion)).ToArray() : [];
        try
        {
            var Updated = await Task.Run(() => this.Files.GetEntries(Path, ShowHidden, SortByName: false));
            if (BackgroundRefresh) await Dispatcher.Yield(DispatcherPriority.Background);
            await this.WaitForFileThumbAsync();
            bool Current() => !this.WindowClosed && !this.Loading && Navigation == this.NavigationVersion
                && Search == this.SearchVersion && Request == this.FolderRefreshVersion && SamePath(Path, this.CurrentPath);
            if (this.InlineRenameTarget is not null) { this.FolderRefreshPending = true; return; }
            if (!Current()) return;
            // Explicit refresh also remeasures completed folder totals. Retaining
            // row objects must not retain the previous scan's completion markers.
            if (RefreshTree && NavigationTreeOnly)
            {
                this.CancelFolderSizes();
                foreach (var Entry in this.Entries) Entry.RecheckFolderSize();
            }
            this.FolderEntries = Updated;
            this.FolderRefreshPending = false;
            if (this.CurrentSearch.IsActive)
            {
                var Query = this.CurrentSearch;
                this.CancelSearch();
                Search = this.SearchVersion;
                using var Cancellation = new CancellationTokenSource();
                this.SearchCancellation = Cancellation;
                try
                {
                    var Matches = await Task.Run(() => this.Files.SearchEntries(Path, Query, ShowHidden, Cancellation.Token));
                    await this.WaitForFileThumbAsync(Cancellation.Token);
                    if (!Current()) return;
                    this.RefreshFileRows(Matches);
                }
                catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { return; }
                finally { if (ReferenceEquals(this.SearchCancellation, Cancellation)) this.SearchCancellation = null; }
            }
            else if (!this.RefreshFileRows(Updated, KeepVisibleRows: BackgroundRefresh) && BackgroundRefresh) return;
            this.QueueShellColumnValues();
            this.QueueDriveUsageRefresh(Path);
            var HasChildDirs = Updated.Any(Entry => Entry.IsDirectory);
            foreach (var Node in this.AllVersionNodes())
                if (!Node.IsLoaded && Node.LoadTask is null && SamePath(Node.FullPath, Path)) Node.SetHasSubdirectories(HasChildDirs);
            var Trees = await Task.Run(() =>
            {
                var Known = new Dictionary<string, IReadOnlyList<DirectoryEntry>?>(StringComparer.OrdinalIgnoreCase);
                IReadOnlyList<DirectoryEntry>? ReadChildren(string Directory)
                {
                    if (Known.TryGetValue(Directory, out var Cached)) return Cached;
                    try { return Known[Directory] = this.Files.GetDirectories(Directory, ShowHidden, ProbeChildren: true); }
                    catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { return Known[Directory] = null; }
                }
                return Nodes.Select(Item => (Item.Node, Item.Version, Children: ReadChildren(Item.Node.FullPath))).ToArray();
            });
            if (!Current()) return;
            var WasSyncing = this.SyncingTree;
            var WasSuppressed = this.SuppressTreeSelectionScroll;
            this.SyncingTree = true;
            this.SuppressTreeSelectionScroll = true;
            var Unprobed = new List<FolderNode>();
            try
            {
                foreach (var Tree in Trees)
                {
                    if (Tree.Children is null || !Tree.Node.IsLoaded || Tree.Node.LoadTask is not null || Tree.Node.LoadVersion != Tree.Version) continue;
                    var Existing = Tree.Node.Children.Where(Node => !Node.IsPlaceholder)
                        .ToDictionary(Node => Node.FullPath, StringComparer.OrdinalIgnoreCase);
                    var Children = Tree.Children.Select(Child =>
                    {
                        if (Existing.TryGetValue(Child.FullPath, out var Node) && Node.Name == Child.Name)
                        {
                            if (Node.IsLoaded) return Node;
                            if (Child.Probed) Node.SetHasSubdirectories(Child.HasSubdirectories);
                            else Unprobed.Add(Node);
                            return Node;
                        }
                        var Created = new FolderNode(Child.Name, Child.FullPath, HasChildren: Child.HasSubdirectories);
                        if (!Child.Probed) Unprobed.Add(Created);
                        return Created;
                    }).ToArray();
                    ReconcileItems(Tree.Node.Children, Children);
                }
            }
            finally { this.SyncingTree = WasSyncing; this.SuppressTreeSelectionScroll = WasSuppressed; }
            if (Unprobed.Count > 0) this.QueueSubdirectoryProbe(Unprobed);


            this.ScheduleVersionRefresh();
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!this.WindowClosed && Navigation == this.NavigationVersion && Request == this.FolderRefreshVersion)
                this.ShowNotice(LanguageService.Text("OpenLocationError", FriendlyError(Error)), true);
        }
    }

    private bool RefreshFileRows(IReadOnlyList<FileEntry> Updated, bool KeepVisibleRows = false)
    {
        if (this.Entries is not ObservableCollection<FileEntry> Items)
        { this.ShowEntries(Updated); return true; }
        var Today = DateTime.Today;
        // The common watcher read has identical rows and metadata. Compare in
        // place before allocating path maps, selection snapshots or a new array.
        var Unchanged = Items.Count == Updated.Count;
        for (var Index = 0; Unchanged && Index < Items.Count; Index++)
        {
            var Previous = Items[Index]; var Entry = Updated[Index];
            Unchanged = SameFileRowIdentity(Previous, Entry) && Previous.Modified == Entry.Modified
                && Previous.IsHidden == Entry.IsHidden && (Previous.IsDirectory || Previous.Size == Entry.Size)
                && Previous.Use12HourClock == this.Settings.Use12HourClock
                && (this.FileGroupProperty.Length == 0 || Previous.ViewGroup == this.GroupLabel(Previous, Today));
        }
        if (Unchanged) { this.ResumePendingFolderSizes(Items); return false; }
        // Metadata commits can reorder a sorted/grouped view before collection
        // reconciliation. Capture the user's viewport before either can move it.
        var Viewer = FindVisualChild<ScrollViewer>(this.ActiveFileControl);
        var Vertical = Viewer?.VerticalOffset ?? 0;
        var Horizontal = Viewer?.HorizontalOffset ?? 0;
        var RestoreAnchor = KeepVisibleRows ? this.CaptureLoadingAnchor(KeepFirstRow: true) : null;
        var Selected = this.SelectedEntries().Select(Entry => Entry.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var Existing = Items.ToDictionary(Entry => Entry.FullPath, StringComparer.OrdinalIgnoreCase);
        var MetadataChanged = false;
        var Repositioned = false;
        var FolderSizesChanged = false;
        var Desired = Updated.Select(Entry =>
        {
            if (Existing.TryGetValue(Entry.FullPath, out var Previous))
            {
                if (SameFileRowIdentity(Previous, Entry))
                {
                    // Commit only changes which affect the active ordering/group.
                    // Ordinary timestamp/size updates must not remove and reinsert
                    // rows, reset the view, or disturb virtualized icon containers.
                    var Modified = Previous.Modified != Entry.Modified;
                    var Size = !Previous.IsDirectory && Previous.Size != Entry.Size;
                    var GroupEntry = this.FileGroupProperty is nameof(FileEntry.Modified) or nameof(FileEntry.Size) ? Entry : Previous;
                    var GroupChanged = this.FileGroupProperty.Length > 0 && Previous.ViewGroup != this.GroupLabel(GroupEntry, Today);
                    if (!Modified && !Size && !GroupChanged && Previous.IsHidden == Entry.IsHidden
                        && Previous.Use12HourClock == this.Settings.Use12HourClock) return Previous;
                    MetadataChanged = true;
                    FolderSizesChanged |= Previous.IsDirectory && Modified;
                    var Reposition = GroupChanged || Modified && this.SortProperty == nameof(FileEntry.Modified)
                        || Size && this.SortProperty == nameof(FileEntry.Size);
                    Repositioned |= Reposition;
                    this.UpdateFileRowOrder(Previous, Reposition, () =>
                    {
                        Previous.UpdateMetadata(Entry);
                        Previous.Use12HourClock = this.Settings.Use12HourClock;
                        this.AssignFileGroup(Previous, Today);
                    });
                    return Previous;
                }
                Entry.VersionStatus = Previous.VersionStatus;
                Entry.IsCut = Previous.IsCut;
            }
            Entry.Use12HourClock = this.Settings.Use12HourClock;
            this.AssignFileGroup(Entry, Today);
            return Entry;
        }).ToArray();
        var RowsChanged = Items.Count != Desired.Length || Desired.Any(Entry =>
            !Existing.TryGetValue(Entry.FullPath, out var Previous) || !ReferenceEquals(Previous, Entry));
        if (!RowsChanged && !Repositioned)
        {
            // An explicit refresh can invalidate recursive totals even when the
            // directory's immediate metadata is unchanged. Resume those totals
            // without restarting a scan that is already running.
            if (FolderSizesChanged) { this.CancelFolderSizes(); this.QueueFolderSizes(); }
            else this.ResumePendingFolderSizes(Items);
            return MetadataChanged;
        }
        if (RowsChanged || FolderSizesChanged) this.CancelFolderSizes();
        var WasApplying = this.ApplyingSearchSelection;
        this.ApplyingSearchSelection = true;
        try
        {
            if (RowsChanged)
            {
                // The sorted view owns display order. Filesystem enumeration can
                // change its raw order without any retained row having moved.
                var Retained = Desired.ToHashSet();
                for (var Index = Items.Count - 1; Index >= 0; Index--)
                    if (!Retained.Contains(Items[Index])) Items.RemoveAt(Index);
                foreach (var Entry in Desired)
                    if (!Existing.TryGetValue(Entry.FullPath, out var Previous) || !ReferenceEquals(Previous, Entry))
                        Items.Add(Entry);
            }
            foreach (var Entry in Desired.Where(Entry => Selected.Contains(Entry.FullPath)))
                if (!this.FileGrid.SelectedItems.Contains(Entry)) this.FileGrid.SelectedItems.Add(Entry);
        }
        finally { this.ApplyingSearchSelection = WasApplying; }
        this.RefreshCutFeedback();
        if (RestoreAnchor is not null) RestoreAnchor();
        else if (Viewer is not null)
        {
            this.ActiveFileControl.UpdateLayout();
            if (Math.Abs(Viewer.VerticalOffset - Vertical) > 0.001) Viewer.ScrollToVerticalOffset(Vertical);
            if (Math.Abs(Viewer.HorizontalOffset - Horizontal) > 0.001) Viewer.ScrollToHorizontalOffset(Horizontal);
        }
        this.UpdateActions();
        this.UpdateCounts();
        this.ResumePendingFolderSizes(Items);
        return true;
    }

    private void UpdateFileRowOrder(FileEntry Entry, bool Reposition, Action Update)
    {
        var List = Reposition && this.View is System.Windows.Data.ListCollectionView View && View.Contains(Entry) ? View : null;
        List?.EditItem(Entry);
        try { Update(); }
        finally { List?.CommitEdit(); }
    }

    private static bool SameFileRowIdentity(FileEntry Previous, FileEntry Entry) =>
        Previous.Name == Entry.Name && Previous.FullPath == Entry.FullPath && Previous.IsDirectory == Entry.IsDirectory
        && Previous.TypeKey == Entry.TypeKey && Previous.Extension == Entry.Extension
        && Previous.OriginalLocation == Entry.OriginalLocation && Previous.DateDeleted == Entry.DateDeleted;

    private void ResumePendingFolderSizes(ObservableCollection<FileEntry> Items)
    {
        if (this.Settings.CalculateFolderSizes && this.FolderSizeCancellation is null
            && Items.Any(Entry => Entry.IsDirectory && !Entry.FolderSizeComplete)) this.QueueFolderSizes();
    }

    private static void ReconcileItems<T>(ObservableCollection<T> Items, IReadOnlyList<T> Desired) where T : class
    {
        var Retained = Desired.ToHashSet();
        for (var Index = Items.Count - 1; Index >= 0; Index--)
            if (!Retained.Contains(Items[Index])) Items.RemoveAt(Index);
        var Existing = Items.ToHashSet();
        for (var Index = 0; Index < Desired.Count; Index++)
        {
            if (Index < Items.Count && ReferenceEquals(Items[Index], Desired[Index])) continue;
            var Previous = Existing.Contains(Desired[Index]) ? Items.IndexOf(Desired[Index]) : -1;
            if (Previous >= 0) Items.Move(Previous, Index);
            else Items.Insert(Index, Desired[Index]);
        }
    }
}
