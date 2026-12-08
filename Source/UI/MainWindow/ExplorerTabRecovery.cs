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
    internal bool HasDeferredWorkspace => this.DeferredWorkspace is not null;
    internal bool IsDeferredWorkspaceUnopened => this.HasDeferredWorkspace && !this.PageLoaded;
    internal bool CanCaptureWorkspaceTab => this.HasDeferredWorkspace || this.IsInitialLayoutReady;

    internal async void StartDeferredWorkspaceLoad()
    {
        if (this.DeferredWorkspace is not { } State || this.PageLoaded || !this.IsLoaded
            || !this.IsTabSelected || this.Visibility != Visibility.Visible || this.WindowClosed) return;
        try
        {
            await this.LoadInitialPageAsync();
            if (!this.WindowClosed) await this.RestoreWorkspaceTabAsync(State);
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            if (!this.WindowClosed) this.ShowRecoveryError();
        }
        finally
        {
            this.DeferredWorkspace = null;
            if (!this.WindowClosed)
            {
                this.HostWindow.TabReady(this);
                this.RestoreTabFocus();
                this.HostWindow.PersistWorkspaceNow();
            }
            this.DeferredWorkspaceReady!.TrySetResult();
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
    internal WorkspaceTabState CaptureWorkspaceTab()
    {
        var Settings = this.CaptureSaveSettings();
        if (this.DeferredWorkspace is { } Saved)
            return Saved.WithCurrentHeader(Settings, this.TabAlias, this.IsTabPinned);
        Settings.LastPath = this.CurrentPath;
        Settings.ShowSidebar = this.Settings.ShowSidebar;
        Settings.SidebarWidth = this.Settings.ShowSidebar ? this.SidebarColumn.Width.Value : this.ExpandedSidebarWidth.Value;
        Settings.SidebarScrollOffset = this.SidebarScroll.VerticalOffset;
        Settings.NavigationTreeKey = this.NavigationTreeKey;
        Settings.SidebarTreeLayouts = this.CaptureSidebarTreeLayouts();
        Settings.CustomCategories = this.CustomCategories.Select(Category => Category.Clone()).ToList();
        Settings.SidebarOrder = this.SidebarSections.Select(this.SidebarSectionKey).ToList();
        Settings.ColumnOrder = this.Settings.ColumnOrder is { Count: > 0 } Order ? [.. Order]
            : this.FileGrid.Columns.OrderBy(Column => Column.DisplayIndex).Select(Column => Column.SortMemberPath).ToList();
        Settings.FavoritesExpanded = this.FavoritesSection.IsExpanded;
        Settings.DirectoryTreeExpanded = this.DirectoryTreeSection.IsExpanded;
        var ColumnWidths = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var Column in this.FileGrid.Columns)
            if (Column.Visibility == Visibility.Visible && double.IsFinite(Column.ActualWidth) && Column.ActualWidth >= 24)
                ColumnWidths[Column.SortMemberPath] = Column.ActualWidth;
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
            TerminalVisible = this.TerminalPanel.Visibility == Visibility.Visible,
            TerminalHeight = this.TerminalPanel.Visibility == Visibility.Visible ? this.TerminalRow.ActualHeight : this.SavedTerminalHeight
        };
    }

    internal async Task RestoreWorkspaceTabAsync(WorkspaceTabState State)
    {
        await this.InitialLayoutReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Early interaction may already have navigated away from the saved view.
        if (this.WindowClosed || this.StartupInteraction || this.NavigationVersion != this.InitialNavigationVersion) return;
        if (State.History is { Count: > 0 } History && State.HistoryTreeKeys?.Count == History.Count
            && State.HistoryIndex >= 0 && State.HistoryIndex < History.Count
            && string.Equals(History[State.HistoryIndex], this.CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            this.History.Clear(); this.History.AddRange(History);
            this.HistoryTreeKeys.Clear(); this.HistoryTreeKeys.AddRange(State.HistoryTreeKeys);
            this.HistoryIndex = State.HistoryIndex;
            this.UpdateActions();
        }
        foreach (var Column in this.FileGrid.Columns)
            if (State.ColumnWidths?.TryGetValue(Column.SortMemberPath, out var Width) == true && double.IsFinite(Width) && Width >= 24 && Width <= 10000)
            {
                if (Width < Column.MinWidth) Column.MinWidth = 0;
                Column.Width = new DataGridLength(Width);
            }
        if (!string.IsNullOrEmpty(State.Search)) { this.SearchBox.Text = State.Search; await this.SearchTask; }
        // An enabled automatic fit takes precedence over saved widths when reopening a folder.
        if (this.Settings.AutoFitColumnsOnNavigation && !this.IsVirtualLocation)
            await this.FitVisibleColumnsAsync(this.InitialNavigationVersion);
        if (this.WindowClosed || this.StartupInteraction || this.NavigationVersion != this.InitialNavigationVersion) return;
        this.FileGroupProperty = State.Group is { } Group && this.IsColumnKey(Group) ? Group : "";
        this.FileGroupDescending = State.GroupDescending;
        this.AppliedFileView = null; this.ApplyFileView();
        if (ColumnKeys.Contains(State.Sort)) this.SortProperty = State.Sort;
        this.SortDirection = State.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        this.ApplySort();
        this.UpdateComputerSorting();
        foreach (var Path in State.SelectedPaths ?? []) this.SelectPath(Path, Append: true);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        if (this.WindowClosed || this.StartupInteraction || this.NavigationVersion != this.InitialNavigationVersion) return;
        if (double.IsFinite(State.ScrollOffset) && State.ScrollOffset >= 0)
            FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.ScrollToVerticalOffset(State.ScrollOffset);
        if (double.IsFinite(State.HorizontalScrollOffset) && State.HorizontalScrollOffset >= 0)
            FindVisualChild<ScrollViewer>(this.ActiveFileControl)?.ScrollToHorizontalOffset(State.HorizontalScrollOffset);
        this.SavedTerminalHeight = double.IsFinite(State.TerminalHeight) ? Math.Clamp(State.TerminalHeight, 96, 2000) : 240;
        if (State.TerminalVisible) await this.ToggleTerminalAsync(RestoreFocus: false);
    }
}
