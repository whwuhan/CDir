using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private WorkspaceTabState? DeferredWorkspace;
    private readonly TaskCompletionSource? DeferredWorkspaceReady;
    private bool DeferredLoadQueued;
    private bool DeferredFileViewReady;
    private Func<Task>? DeferredSidebarLoad;
    private Task<PreloadedDirectory?>? WorkspaceDirectoryRead;
    private bool WorkspacePreloadFinished;
    private (double Vertical, double Horizontal)? PreloadedScrollOffsets;
    internal Func<Task>? BeforeTabPreloadReadForTests;
    private sealed record PreloadedDirectory(string Path, bool ShowHidden, IReadOnlyList<FileEntry> Entries);
    internal bool HasDeferredWorkspace => this.DeferredWorkspace is not null;
    internal bool IsDeferredWorkspaceUnopened => this.HasDeferredWorkspace && !this.PageLoaded;
    internal bool CanCaptureWorkspaceTab => this.HasDeferredWorkspace || this.IsInitialLayoutReady;
    internal bool CanPresentTabContent => this.IsInitialContentReady && (!this.HasDeferredWorkspace || this.DeferredFileViewReady);
    internal bool HasWorkspaceDirectoryRead => this.WorkspaceDirectoryRead is not null;
    internal bool CanPreloadWorkspace => !this.WindowClosed && !this.WorkspacePreloadFinished
        && this.IsDeferredWorkspaceUnopened && !this.DeferredLoadQueued && !this.IsTabSelected
        && this.InitialPath is { Length: >= 3 } Path && Path[1] == ':' && Path[2] is '\\' or '/';

    internal async Task PreloadDeferredWorkspaceAsync(CancellationToken Cancellation)
    {
        if (!this.CanPreloadWorkspace || this.InitialPath is not { } Path || this.DeferredWorkspace is not { } State) return;
        var Read = this.WorkspaceDirectoryRead ??= this.ReadWorkspaceDirectoryAsync(Path, Cancellation);
        var Listed = await Read;
        Cancellation.ThrowIfCancellationRequested();
        if (!this.CanPreloadWorkspace || !ReferenceEquals(this.WorkspaceDirectoryRead, Read)) return;
        // Keep the directory listing ready for saved searches. A recursive search
        // can be much larger than the directory and would delay the remaining tabs.
        if (!string.IsNullOrEmpty(State.Search))
        {
            this.WorkspacePreloadFinished = true;
            return;
        }
        if (Listed is null || this.Settings.ShowHidden != Listed.ShowHidden)
        {
            this.WorkspacePreloadFinished = true;
            this.WorkspaceDirectoryRead = null;
            return;
        }
        // Disk enumeration can run in parallel. Binding a hidden tab can still
        // invalidate WPF layout and automation, so share a turn with row caching.
        if (!this.HostWindow.CanApplyTabPreload) return;
        await FileViewIdleWork.For(this.Dispatcher).WaitForTurnAsync(Cancellation);
        if (!this.CanPreloadWorkspace || !ReferenceEquals(this.WorkspaceDirectoryRead, Read) || !this.HostWindow.CanApplyTabPreload) return;
        this.WorkspacePreloadFinished = true;
        this.WorkspaceDirectoryRead = null;
        await this.LoadDeferredWorkspaceAsync(State, Listed, Cancellation);
    }

    private Task<PreloadedDirectory?> ReadWorkspaceDirectoryAsync(string Path, CancellationToken Cancellation)
    {
        if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Path)) return Task.FromResult<PreloadedDirectory?>(null);
        var ShowHidden = this.Settings.ShowHidden;
        var BeforeRead = AppMain.SmokeTest ? this.BeforeTabPreloadReadForTests : null;
        return Task.Run<PreloadedDirectory?>(async () =>
        {
            try
            {
                if (BeforeRead is not null) await BeforeRead().WaitAsync(Cancellation).ConfigureAwait(false);
                var FullPath = this.Files.NormalizePath(Path);
                if (new DriveInfo(System.IO.Path.GetPathRoot(FullPath)!).DriveType != DriveType.Fixed) return null;
                var Entries = this.Files.TryReadTabPreload(FullPath, ShowHidden, Limit: 1024, Cancellation);
                return Entries is null ? null : new PreloadedDirectory(FullPath, ShowHidden, Entries);
            }
            catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { return null; }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException) { return null; }
        });
    }

    internal async void StartDeferredWorkspaceLoad()
    {
        if (!this.HasDeferredWorkspace || this.PageLoaded && this.DeferredSidebarLoad is null || this.DeferredLoadQueued) return;
        this.DeferredLoadQueued = true;
        // Paint the selected header and process input before starting the cold load.
        await Dispatcher.Yield(DispatcherPriority.Background);
        var Read = this.WorkspaceDirectoryRead;
        var Listed = Read is null ? null : await Read;
        this.DeferredLoadQueued = false;
        if (this.DeferredWorkspace is not { } State || this.PageLoaded && this.DeferredSidebarLoad is null || !this.IsLoaded
            || !this.IsTabSelected || this.Visibility != Visibility.Visible || this.WindowClosed) return;
        this.WorkspaceDirectoryRead = null;
        if (this.PreloadedScrollOffsets is { } Offsets)
        {
            this.PreloadedScrollOffsets = null;
            if (this.CanApplyInitialWorkspaceState()) this.ApplyWorkspaceScrollOffsets(Offsets.Vertical, Offsets.Horizontal);
        }
        await this.LoadDeferredWorkspaceAsync(State, Listed);
    }

    private async Task LoadDeferredWorkspaceAsync(WorkspaceTabState State, PreloadedDirectory? Preloaded = null,
        CancellationToken PreloadCancellation = default)
    {
        var Sidebar = this.DeferredSidebarLoad;
        this.DeferredSidebarLoad = null;
        try
        {
            if (Sidebar is null) await this.LoadInitialPageAsync(State, Preloaded, PreloadCancellation);
            else await Sidebar();
            if (this.DeferredSidebarLoad is not null) return;
            if (State.TerminalVisible && this.CanApplyInitialWorkspaceState() && this.TerminalPanel.Visibility != Visibility.Visible)
                await this.ToggleTerminalAsync(RestoreFocus: false);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            if (!this.WindowClosed) this.ShowRecoveryError();
        }
        finally
        {
            if (this.DeferredSidebarLoad is null)
            {
                this.DeferredWorkspace = null;
                if (!this.WindowClosed)
                {
                    this.HostWindow.TabReady(this);
                    if (!this.StartupInteraction) this.RestoreTabFocus();
                }
                this.DeferredWorkspaceReady!.TrySetResult();
            }
        }
    }

    internal void ShowRecoveryError() => this.ShowNotice(LanguageService.Text("SettingsSaveError"), true);

    internal void ActivateRecoveredPreferences()
    {
        var Language = this.Settings.Language ?? DefaultSettings.Current.Language;
        if (LanguageService.CurrentLanguage != Language) this.ChangeLanguage(Language, Persist: false);
        else this.ApplyLanguageResources();
        this.ApplyUIFonts();
        this.HostWindow.UpdatePinnedTabLayout(this.Settings.SeparatePinnedTabs);
    }
    internal WorkspaceTabState CaptureWorkspaceTab(MainWindow? SettingsWindow = null)
    {
        var Settings = this.CaptureSaveSettings(SettingsWindow);
        if (this.DeferredWorkspace is { } Saved && (!this.DeferredFileViewReady || this.DeferredSidebarLoad is not null))
        {
            var Snapshot = Saved.WithCurrentHeader(Settings, this.TabAlias, this.IsTabPinned);
            var Grouping = (SettingsWindow ?? this.HostWindow).FolderGroupingFor(Settings.LastPath) ?? default;
            Snapshot.Group = Grouping.Property ?? "";
            Snapshot.GroupDescending = Grouping.Descending;
            return Snapshot;
        }
        Settings.LastPath = this.CurrentPath;
        // CaptureSaveSettings already snapshots the sidebar tree, categories,
        // column order and section expansion. Do not walk the loaded tree twice.
        var ColumnWidths = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var Column in this.FileGrid.Columns)
            if (Column.Visibility == Visibility.Visible && (Column != this.RowNumberColumn || Column.Width.IsAbsolute)
                && double.IsFinite(Column.ActualWidth) && Column.ActualWidth >= 24)
                ColumnWidths[ColumnWidthKey(Column)] = Column.ActualWidth;
        return new WorkspaceTabState
        {
            Settings = Settings, Alias = this.TabAlias, IsPinned = this.IsTabPinned, Search = this.SearchBox.Text,
            Group = this.FileGroupProperty, GroupDescending = this.FileGroupDescending,
            Sort = this.SortProperty, Descending = this.SortDirection == ListSortDirection.Descending,
            History = this.History.ToList(), HistoryTreeKeys = this.HistoryTreeKeys.ToList(), HistoryIndex = this.HistoryIndex,
            ColumnWidths = ColumnWidths,
            SelectedPaths = this.SelectedEntries().Select(Entry => Entry.FullPath).ToList(),
            HorizontalScrollOffset = FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.HorizontalOffset ?? 0,
            ScrollOffset = FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.VerticalOffset ?? 0,
            TerminalVisible = this.TerminalPanel.Visibility == Visibility.Visible
                || this.DeferredWorkspace is { TerminalVisible: true } && this.CanApplyInitialWorkspaceState(),
            TerminalHeight = this.TerminalPanel.Visibility == Visibility.Visible ? this.TerminalRow.ActualHeight : this.SavedTerminalHeight
        };
    }

    internal async Task<bool> RestoreWorkspaceTabAsync(WorkspaceTabState State, bool PreserveColumnWidths = false)
    {
        await this.InitialLayoutReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (!await this.RestoreInitialFileViewAsync(State, PreserveColumnWidths)) return false;
        if (State.TerminalVisible) await this.ToggleTerminalAsync(RestoreFocus: false);
        return !this.WindowClosed && this.NavigationVersion == this.InitialNavigationVersion;
    }

    private bool CanApplyInitialWorkspaceState() =>
        !this.WindowClosed && !this.StartupInteraction && this.NavigationVersion == this.InitialNavigationVersion;

    private async Task<bool> RestoreInitialFileViewAsync(WorkspaceTabState State, bool PreserveColumnWidths = false,
        bool Preloading = false)
    {
        // Early interaction may already have navigated away from the saved view.
        if (!this.CanApplyInitialWorkspaceState()) return false;
        if (State.History is { Count: > 0 } History && State.HistoryTreeKeys?.Count == History.Count
            && State.HistoryIndex >= 0 && State.HistoryIndex < History.Count
            && string.Equals(History[State.HistoryIndex], this.CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            this.History.Clear(); this.History.AddRange(History);
            this.HistoryTreeKeys.Clear(); this.HistoryTreeKeys.AddRange(State.HistoryTreeKeys);
            this.HistoryIndex = State.HistoryIndex;
            this.UpdateActions();
        }
        if (!string.IsNullOrEmpty(State.Search)) { this.SearchBox.Text = State.Search; await this.SearchTask; }
        if (!this.CanApplyInitialWorkspaceState()) return false;
        foreach (var Column in this.FileGrid.Columns)
            if (State.ColumnWidths?.TryGetValue(ColumnWidthKey(Column), out var Width) == true && double.IsFinite(Width) && Width >= 24 && Width <= 10000)
            {
                if (Width < Column.MinWidth) Column.MinWidth = 0;
                Column.Width = new DataGridLength(Width);
            }
        // An enabled automatic fit takes precedence over saved widths when reopening a folder.
        if (!PreserveColumnWidths && this.Settings.AutoFitColumnsOnNavigation && !this.IsVirtualLocation)
            await this.FitVisibleColumnsAsync(this.InitialNavigationVersion);
        if (!this.CanApplyInitialWorkspaceState()) return false;
        var RestoreOffscreen = Preloading && !this.IsTabSelected;
        this.RestoreFileSelection(State.SelectedPaths ?? [], Reveal: !RestoreOffscreen);
        if (RestoreOffscreen)
        {
            // Keep the prepared listing and selection while the pane stays
            // collapsed. Apply layout-dependent offsets when it is presented.
            this.PreloadedScrollOffsets = (State.ScrollOffset, State.HorizontalScrollOffset);
        }
        else
        {
            await Dispatcher.InvokeAsync(() => { }, this.HasDeferredWorkspace ? DispatcherPriority.Loaded : DispatcherPriority.ContextIdle);
            if (!this.CanApplyInitialWorkspaceState()) return false;
            this.ApplyWorkspaceScrollOffsets(State.ScrollOffset, State.HorizontalScrollOffset);
        }
        this.SavedTerminalHeight = double.IsFinite(State.TerminalHeight) ? Math.Clamp(State.TerminalHeight, 96, 2000) : 240;
        return true;
    }

    private void ApplyWorkspaceScrollOffsets(double Vertical, double Horizontal)
    {
        if (FindVisualChild<ScrollViewer>(this.ActiveFileControl) is not { } Viewer) return;
        if (double.IsFinite(Vertical) && Vertical >= 0) Viewer.ScrollToVerticalOffset(Vertical);
        if (double.IsFinite(Horizontal) && Horizontal >= 0) Viewer.ScrollToHorizontalOffset(Horizontal);
    }

    // Use a new key so workspaces saved with the old sort gutter use content sizing on their next open.
    private static string ColumnWidthKey(DataGridColumn Column) =>
        Column.SortMemberPath == RowNumberColumnKey ? ColumnResourceKey(RowNumberColumnKey) : Column.SortMemberPath;
}
