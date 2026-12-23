using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Data;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private string RecycleBinViewTarget = ShellLocations.RecycleBin;
    private Func<string, CancellationToken, Action<IReadOnlyList<FileEntry>>?, IReadOnlyList<FileEntry>> ReadRecycleEntries = RecycleBinService.ReadEntries;
    private Action<FileEntry[], string>? RecycleCommandOverride;
    private ShellFolderWatcher? RecycleWatcher;
    private CancellationTokenSource? RecycleReadCancellation;
    private long RecycleReadVersion;
    private bool RecycleBinLoaded;
    private bool IsRecycleBin => ShellLocations.IsRecycleBin(this.CurrentPath);
    private bool IsComputer => ShellLocations.IsComputer(this.CurrentPath);
    private bool IsVirtualLocation => ShellLocations.IsVirtual(this.CurrentPath);
    private string FileSystemWorkingDirectory => this.IsVirtualLocation
        ? this.History.Take(Math.Max(0, this.HistoryIndex + 1)).LastOrDefault(Path.IsPathFullyQualified)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : this.CurrentPath;

    private Task<IReadOnlyList<FileEntry>> ReadRecycleEntriesAsync(Action<IReadOnlyList<FileEntry>>? BatchReady = null)
    {
        this.RecycleReadCancellation?.Cancel();
        this.RecycleReadCancellation?.Dispose();
        var Cancellation = new CancellationTokenSource();
        this.RecycleReadCancellation = Cancellation;
        var Token = Cancellation.Token;
        var Reader = this.ReadRecycleEntries;
        var Location = this.RecycleBinViewTarget;
        if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Location))
            throw new UnauthorizedAccessException("Recycle Bin checks require an owned folder.");
        var Completion = new TaskCompletionSource<IReadOnlyList<FileEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var Worker = new Thread(() =>
        {
            try { Completion.SetResult(Reader(Location, Token, BatchReady)); }
            catch (Exception Error) { Completion.SetException(Error); }
        }) { IsBackground = true };
        Worker.SetApartmentState(ApartmentState.STA);
        Worker.Start();
        return Completion.Task;
    }

    private async Task<bool> NavigateRecycleBinAsync(int? HistoryIndex, bool RecordHistory)
    {
        if (this.WindowClosed) return false;
        if (this.IsRecycleBin && this.Loading) return false;
        if (this.IsRecycleBin && this.RecycleBinLoaded) { await this.RefreshRecycleBinAsync(); return true; }
        var Version = ++this.NavigationVersion;
        this.CancelFolderSizes();
        this.CancelAddressNavigation();
        this.CancelSidebarFolderClick();
        this.CancelSearch();
        this.EndMarqueeSelection();
        this.Loading = true;
        this.UpdateActions();
        string? FailureNotice = null;
        try
        {
            this.StopWatchingFolder();
            this.RefreshTimer.Stop();
            this.VersionCancellation?.Cancel();
            this.CurrentPath = ShellLocations.RecycleBin;
            this.RestoreFolderGrouping();
            this.ApplyRememberedFolderView(this.HostWindow.FolderViewFor(this.CurrentPath));
            this.RecycleBinLoaded = false;
            if (HistoryIndex.HasValue) this.HistoryIndex = HistoryIndex.Value;
            else if (RecordHistory)
            {
                this.History.RemoveRange(this.HistoryIndex + 1, this.History.Count - this.HistoryIndex - 1);
                this.HistoryTreeKeys.RemoveRange(this.HistoryIndex + 1, this.HistoryTreeKeys.Count - this.HistoryIndex - 1);
                foreach (var Key in this.BrowseStates.Keys.Where(Key => Key > this.HistoryIndex).ToArray()) this.BrowseStates.Remove(Key);
                this.History.Add(this.CurrentPath);
                this.HistoryTreeKeys.Add("quick-access");
                this.HistoryIndex = this.History.Count - 1;
            }
            this.UseNavigationTree("quick-access");
            this.SearchBox.Clear();
            this.SearchContainer.IsEnabled = true;
            this.CurrentSearch = SearchQuery.Parse("");
            this.ApplyRecycleBinColumns();
            var Rows = new ObservableCollection<FileEntry>();
            this.FolderEntries = Rows;
            this.FolderRefreshPending = false;
            this.ShowEntries(Rows);
            this.AddressIcon.Path = ShellLocations.RecycleBin;
            this.AddressIcon.IsDrive = false;
            this.AddressIcon.VersionStatus = VersionStatus.None;
            this.UpdateAddressPath();
            this.NotifyTabHeader();
            this.QueueDriveUsageRefresh(this.CurrentPath);
            this.RecycleWatcher?.Dispose();
            try { this.RecycleWatcher = new ShellFolderWatcher(this.HostWindow, this.RecycleBinViewTarget, this.ScheduleRefresh); }
            catch (System.ComponentModel.Win32Exception) { this.RecycleWatcher = null; }
            this.UpdateActions();
            var Entries = await this.ReadRecycleEntriesAsync(Batch =>
            {
                // Keep only one batch in flight and yield to input/render work.
                // A completed navigation must never receive an old batch.
                this.Dispatcher.Invoke(() =>
                {
                    if (this.WindowClosed || Version != this.NavigationVersion || !this.IsRecycleBin) return;
                    var Today = DateTime.Today;
                    foreach (var Entry in Batch)
                    {
                        Entry.Use12HourClock = this.Settings.Use12HourClock;
                        this.AssignFileGroup(Entry, Today);
                        Rows.Add(Entry);
                    }
                    this.UpdateCounts();
                }, DispatcherPriority.Background);
            });
            if (this.WindowClosed || Version != this.NavigationVersion) return false;
            this.FolderEntries = Entries;
            this.RefreshFileRows(Entries);
            this.RecycleBinLoaded = true;
            this.UpdateCounts();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception Error)
        {
            if (Version == this.NavigationVersion && !this.WindowClosed)
            {
                FailureNotice = LanguageService.Text("OpenLocationError", FriendlyError(Error));
                if (AppMain.SmokeTest) AppMain.RecordSmokeProgress("Recycle Bin read failed: " + Error);
            }
            return false;
        }
        finally
        {
            if (Version == this.NavigationVersion)
            {
                this.Loading = false;
                this.View?.Refresh();
                this.UpdateActions();
                this.UpdateCounts();
                if (FailureNotice is not null) this.ShowNotice(FailureNotice, true);
            }
        }
    }

    private async Task RefreshRecycleBinAsync(bool RebuildRows = false)
    {
        if (!this.IsRecycleBin || this.WindowClosed) return;
        if (this.Loading) { this.FolderRefreshPending = true; this.ScheduleRefresh(); return; }
        var Navigation = this.NavigationVersion;
        var Request = ++this.RecycleReadVersion;
        this.RefreshTimer.Stop();
        try
        {
            var Entries = await this.ReadRecycleEntriesAsync();
            if (this.WindowClosed || !this.IsRecycleBin || Navigation != this.NavigationVersion || Request != this.RecycleReadVersion) return;
            this.FolderEntries = Entries;
            this.FolderRefreshPending = false;
            if (RebuildRows) await this.RebuildFileViewAsync(() => !this.WindowClosed && this.IsRecycleBin
                && Navigation == this.NavigationVersion && Request == this.RecycleReadVersion);
            else
            {
                this.RefreshFileRows(Entries);
                ShellIconService.InvalidatePath(ShellLocations.RecycleBin);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception Error) when (Error is COMException or IOException or UnauthorizedAccessException)
        { if (!this.WindowClosed && Navigation == this.NavigationVersion) this.ShowNotice(LanguageService.Text("OpenLocationError", FriendlyError(Error)), true); }
    }

    private void CloseRecycleBinView()
    {
        this.RecycleReadCancellation?.Cancel();
        this.RecycleReadCancellation?.Dispose();
        this.RecycleReadCancellation = null;
        ++this.RecycleReadVersion;
        this.RecycleWatcher?.Dispose();
        this.RecycleWatcher = null;
        this.RecycleBinLoaded = false;
        this.ApplyRecycleBinColumns();
    }

    private void ApplyRecycleBinColumns()
    {
        this.InitializeShellColumns();
        if (!this.IsRecycleBin && IsRecycleColumn(this.SortProperty))
        {
            this.SortProperty = nameof(FileEntry.Name);
            this.SortDirection = System.ComponentModel.ListSortDirection.Ascending;
        }
        this.ApplyColumnVisibility();
        this.ApplyGridLines();
    }

    private static bool IsRecycleColumn(string Key) => Key is nameof(FileEntry.OriginalLocation) or nameof(FileEntry.DateDeleted);

    private async Task ExecuteRecycleSelectionAsync(string Verb)
    {
        if (!this.IsRecycleBin || this.Loading) return;
        var Entries = this.SelectedEntries();
        if (Entries.Length == 0) return;
        var Location = this.RecycleBinViewTarget;
        var Owner = new WindowInteropHelper(this.HostWindow).Handle;
        var Override = this.RecycleCommandOverride;
        await this.RunOperationAsync(LanguageService.Text(Verb == "undelete" ? "RestoringFiles" : Verb == "delete" ? "DeletingFiles" : "Opening"), () =>
        {
            if (Override is not null) { Override(Entries, Verb); return; }
            using var Menu = new ShellContextMenu(Owner, Location, Entries.Select(Entry => Entry.FullPath).ToArray(),
                ShellItemIds: Entries.Select(Entry => Entry.ShellId ?? throw new InvalidOperationException("Missing Shell item identity.")).ToArray());
            var Id = Menu.ReadEntries().FirstOrDefault(Item => string.Equals(Menu.DescribeCommand(Item.Id), Verb, StringComparison.OrdinalIgnoreCase))?.Id ?? 0;
            SharedFileHistory.Audit(Verb, Entries.Select(Entry => Entry.FullPath).ToArray(), "Invoked");
            if (Id != 0) Menu.Invoke(Id);
        }, LanguageService.Text(Verb == "undelete" ? "RestoreComplete" : Verb == "delete" ? "DeleteComplete" : "RecycleBin"), RequiresSta: true);
    }
}
