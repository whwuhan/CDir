using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;
using CDir.Localization;

namespace CDir.UI;

public partial class ExplorerTab
{
    private WorkspaceTabState? DeferredWorkspace;
    private readonly TaskCompletionSource? DeferredWorkspaceReady;
    private bool DeferredLoadQueued;
    private bool DeferredFileViewReady;
    private Func<Task>? DeferredSidebarLoad;
    private sealed record PreloadedDirectory(string Path, bool ShowHidden, IReadOnlyList<FileEntry> Entries);
    internal bool HasDeferredWorkspace => this.DeferredWorkspace is not null;
    internal bool IsDeferredWorkspaceUnopened => this.HasDeferredWorkspace && !this.PageLoaded;
    internal bool CanCaptureWorkspaceTab => this.HasDeferredWorkspace || this.IsInitialLayoutReady;
    internal bool CanPresentTabContent => this.IsInitialContentReady && (!this.HasDeferredWorkspace || this.DeferredFileViewReady);
    internal bool CanIdlePreload => this.IsDeferredWorkspaceUnopened && !this.DeferredLoadQueued && !this.IsTabSelected
        && this.DeferredWorkspace is { } State && string.IsNullOrEmpty(State.Search) && !State.TerminalVisible
        && (State.SelectedPaths?.Count ?? 0) <= 16 && !this.Settings.AutoFitColumnsOnNavigation
        && this.InitialPath is { Length: >= 3 } Path && Path[1] == ':' && Path[2] is '\\' or '/';

    internal async Task PreloadDeferredWorkspaceAsync(CancellationToken Cancellation)
    {
        if (!this.CanIdlePreload || this.InitialPath is not { } Path || this.DeferredWorkspace is not { } State) return;
        if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Path)) return;
        var ShowHidden = this.Settings.ShowHidden;
        var Listed = await Task.Run(() =>
        {
            var FullPath = this.Files.NormalizePath(Path);
            if (new DriveInfo(System.IO.Path.GetPathRoot(FullPath)!).DriveType != DriveType.Fixed) return null;
            var Entries = this.Files.TryReadTabPreload(FullPath, ShowHidden, Limit: 1024, Cancellation);
            return Entries is null ? null : new PreloadedDirectory(FullPath, ShowHidden, Entries);
        }, Cancellation);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Cancellation.ThrowIfCancellationRequested();
        if (Listed is null || this.WindowClosed || !this.CanIdlePreload || this.Settings.ShowHidden != ShowHidden) return;
        // Hidden content participates in layout without painting or accepting input.
        this.Visibility = Visibility.Hidden;
        await this.LoadDeferredWorkspaceAsync(State, Listed);
    }

    internal async void StartDeferredWorkspaceLoad()
    {
        if (!this.HasDeferredWorkspace || this.PageLoaded && this.DeferredSidebarLoad is null || this.DeferredLoadQueued) return;
        this.DeferredLoadQueued = true;
        // Paint the selected header and process input before starting the cold load.
        await Dispatcher.Yield(DispatcherPriority.Background);
        this.DeferredLoadQueued = false;
        if (this.DeferredWorkspace is not { } State || this.PageLoaded && this.DeferredSidebarLoad is null || !this.IsLoaded
            || !this.IsTabSelected || this.Visibility != Visibility.Visible || this.WindowClosed) return;
        await this.LoadDeferredWorkspaceAsync(State);
    }

    private async Task LoadDeferredWorkspaceAsync(WorkspaceTabState State, PreloadedDirectory? Preloaded = null)
    {
        var Sidebar = this.DeferredSidebarLoad;
        this.DeferredSidebarLoad = null;
        try
        {
            if (Sidebar is null) await this.LoadInitialPageAsync(State, Preloaded);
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
                    this.HostWindow.QueueWorkspaceSave();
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

    private async Task<bool> RestoreInitialFileViewAsync(WorkspaceTabState State, bool PreserveColumnWidths = false)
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
        this.RestoreFileSelection(State.SelectedPaths ?? [], Reveal: true);
        await Dispatcher.InvokeAsync(() => { }, this.HasDeferredWorkspace ? DispatcherPriority.Loaded : DispatcherPriority.ContextIdle);
        if (!this.CanApplyInitialWorkspaceState()) return false;
        if (double.IsFinite(State.ScrollOffset) && State.ScrollOffset >= 0)
            FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.ScrollToVerticalOffset(State.ScrollOffset);
        if (double.IsFinite(State.HorizontalScrollOffset) && State.HorizontalScrollOffset >= 0)
            FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.ScrollToHorizontalOffset(State.HorizontalScrollOffset);
        this.SavedTerminalHeight = double.IsFinite(State.TerminalHeight) ? Math.Clamp(State.TerminalHeight, 96, 2000) : 240;
        return true;
    }

    // Use a new key so workspaces saved with the old sort gutter use content sizing on their next open.
    private static string ColumnWidthKey(DataGridColumn Column) =>
        Column.SortMemberPath == RowNumberColumnKey ? ColumnResourceKey(RowNumberColumnKey) : Column.SortMemberPath;
}
