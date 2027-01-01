using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private IReadOnlyList<FileEntry> FolderEntries = [];
    private SearchQuery CurrentSearch = SearchQuery.Parse("");
    private CancellationTokenSource? SearchCancellation;
    private Task SearchTask = Task.CompletedTask;
    private long SearchVersion;
    private bool Searching;
    private readonly HashSet<string> PendingSearchSelection = new(StringComparer.OrdinalIgnoreCase);
    private bool ApplyingSearchSelection;

    private (int Start, int Length, string Prefix) SearchTipToken()
    {
        var Text = this.SearchBox.Text;
        var Start = this.SearchBox.CaretIndex;
        var End = Start;
        while (Start > 0 && !char.IsWhiteSpace(Text[Start - 1])) Start--;
        while (End < Text.Length && !char.IsWhiteSpace(Text[End])) End++;
        return (Start, End - Start, Text[Start..End]);
    }

    private void UpdateSearchTips()
    {
        if (this.SearchTips is null) return;
        var Prefix = this.SearchTipToken().Prefix;
        var Empty = string.IsNullOrWhiteSpace(this.SearchBox.Text);
        bool Matches(string Command) => Empty || (Prefix.StartsWith('/') && Command.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
        this.SearchFileTip.Visibility = Matches("/file") ? Visibility.Visible : Visibility.Collapsed;
        this.SearchDirectoryTip.Visibility = Matches("/dir") ? Visibility.Visible : Visibility.Collapsed;
        this.SearchRegexTip.Visibility = Matches("/regex") || Matches("/r") ? Visibility.Visible : Visibility.Collapsed;
        this.SearchWildcardTip.Visibility = Matches("/wildcard") || Matches("/w") ? Visibility.Visible : Visibility.Collapsed;
        this.SearchTips.Visibility = this.SearchBox.IsFocused
            && (this.SearchFileTip.Visibility == Visibility.Visible || this.SearchDirectoryTip.Visibility == Visibility.Visible
                || this.SearchRegexTip.Visibility == Visibility.Visible || this.SearchWildcardTip.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBoxGotFocus(object Sender, RoutedEventArgs E)
    {
        this.CancelSidebarFolderClick();
        this.UpdateSearchTips();
    }
    private void SearchBoxLostFocus(object Sender, RoutedEventArgs E) => this.SearchTips.Visibility = Visibility.Collapsed;
    private void SearchBoxSelectionChanged(object Sender, RoutedEventArgs E) => this.UpdateSearchTips();

    private void WindowInputPreviewMouseDown(object Sender, MouseButtonEventArgs E)
    {
        this.DismissFileDragFeedback();
        if (E.ChangedButton != MouseButton.Left || E.OriginalSource is DependencyObject PressSource && !this.SidebarPanel.IsAncestorOf(PressSource))
            this.CancelSidebarFolderClick();
        this.InlineRenamePreviewMouseDown(E);
        this.ClearSelectionOnBlankMouseDown(E);
        this.AddressEditPreviewMouseDown(E);
        if (E.Handled) return;
        if (!this.SearchBox.IsKeyboardFocusWithin && !this.SearchBox.IsFocused) return;
        for (var Source = E.OriginalSource as DependencyObject; Source is not null;)
        {
            if (ReferenceEquals(Source, this.SearchContainer) || ReferenceEquals(Source, this.SearchTips)) return;
            Source = Source is FrameworkContentElement Content ? Content.Parent : VisualTreeHelper.GetParent(Source);
        }
        // Empty panels do not take focus themselves. Move it before the click continues,
        // allowing buttons, text fields and other controls to perform their usual actions.
        FocusManager.SetFocusedElement(this, this.ActiveFileControl);
        this.SearchTips.Visibility = Visibility.Collapsed;
    }

    private void SearchTipClick(object Sender, RoutedEventArgs E)
    {
        if (Sender is not Button { Tag: string Command }) return;
        var Token = this.SearchTipToken();
        var HasSeparator = Token.Start + Token.Length < this.SearchBox.Text.Length
            && char.IsWhiteSpace(this.SearchBox.Text[Token.Start + Token.Length]);
        this.SearchBox.Select(Token.Start, Token.Length);
        this.SearchBox.SelectedText = Command + (HasSeparator ? "" : " ");
        this.SearchBox.CaretIndex = Token.Start + Command.Length + 1;
        this.SearchTips.Visibility = Visibility.Collapsed;
    }

    private void CancelSearch()
    {
        this.SearchVersion++;
        this.SearchCancellation?.Cancel();
        this.SearchCancellation = null;
        this.Searching = false;
        this.PendingSearchSelection.Clear();
    }

    private void ShowEntries(IReadOnlyList<FileEntry> Entries, IEnumerable<string>? Selection = null, bool RevealSelection = true)
    {
        this.ClearFileThumbScroll();
        CDir.Services.SmoothWheelScroll.Cancel(FindVisualChild<ScrollViewer>(this.ActiveFileControl));
        this.EndMarqueeSelection();
        this.Entries = Entries as ObservableCollection<FileEntry> ?? new ObservableCollection<FileEntry>(Entries);
        this.RefreshCutFeedback();
        foreach (var Entry in Entries) Entry.Use12HourClock = this.Settings.Use12HourClock;
        // A passive refresh can replace FolderEntries while retaining visible rows.
        // Filtering later binds those fresh objects; restore their cached badges
        // before exposing the view, without issuing another repository query.
        if (!this.IsVirtualLocation) this.ApplyVersionSnapshots();
        this.View = CollectionViewSource.GetDefaultView(this.Entries);
        // Ordinary folders use a custom comparer and can bind pre-sorted.
        using (this.View.DeferRefresh())
        {
            this.View.Filter = this.MatchesFilter;
            if (!this.IsComputer) this.ApplySort();
        }
        this.SyncingFileViews = true;
        try { this.FileTiles.ItemsSource = this.View; this.FileGrid.ItemsSource = this.View; }
        finally { this.SyncingFileViews = false; }
        // DataGrid can clear sort descriptions as it replaces its source.
        if (this.IsComputer) this.ApplySort();
        this.SyncTileSelection();
        this.UpdateComputerSorting();
        if (Selection is not null) this.RestoreFileSelection(Selection, RevealSelection);
        this.UpdateCounts();
        this.QueueFolderSizes();
        this.QueueShellColumnValues();
    }

    private void SearchBoxTextChanged(object Sender, TextChangedEventArgs E)
    {
        if (this.SearchPlaceholder is null) return;
        this.SearchPlaceholder.Visibility = string.IsNullOrEmpty(this.SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        this.UpdateSearchTips();
        this.CurrentSearch = SearchQuery.Parse(this.SearchBox.Text);
        if (this.CurrentPath.Length == 0) return;
        if (this.IsVirtualLocation)
        {
            this.CancelSearch();
            this.SearchTask = this.Settings.AutoFitColumnsOnNavigation ? this.FitVisibleColumnsAsync(this.NavigationVersion) : Task.CompletedTask;
            this.ApplyColumnVisibility();
            this.View?.Refresh();
            this.UpdateCounts();
            if (!this.CurrentSearch.IsActive && this.FolderRefreshPending) this.ScheduleRefresh();
            return;
        }
        // Restoring a saved filter supplies the whole query at once.
        if (!this.Loading) this.QueueSearch(Debounce: !this.HasDeferredWorkspace || this.CanPresentTabContent, FitColumns: true);
    }

    private bool MatchesFilter(object Entry) => Entry is FileEntry File && this.CurrentSearch.Matches(File);

    private void QueueSearch(bool Debounce = true, IEnumerable<string>? Selection = null, bool RevealSelection = true, bool FitColumns = false)
    {
        if (this.IsVirtualLocation)
        {
            this.CancelSearch();
            this.CurrentSearch = SearchQuery.Parse(this.SearchBox.Text);
            this.View?.Refresh();
            this.ApplyColumnVisibility();
            this.UpdateCounts();
            return;
        }
        var Selected = (Selection ?? this.SelectedEntries().Select(Entry => Entry.FullPath)).ToArray();
        this.CancelSearch();
        this.CurrentSearch = SearchQuery.Parse(this.SearchBox.Text);
        this.UpdateThumbnailCacheFolder();
        if (this.RefreshTimer.IsEnabled) this.FolderRefreshPending = true;
        this.RefreshTimer.Stop();
        this.ApplyColumnVisibility();
        // The saved search can arrive after the first folder listing.
        if (this.IsInitialContentReady && !this.CurrentSearch.IsActive && this.SortProperty == nameof(FileEntry.FullPath))
        {
            this.SortProperty = nameof(FileEntry.Name);
            this.SortDirection = System.ComponentModel.ListSortDirection.Ascending;
        }
        if (!this.CurrentSearch.IsActive || this.CurrentSearch.ErrorKey is not null)
        {
            this.ShowEntries(this.CurrentSearch.ErrorKey is null ? this.FolderEntries : [], Selected, RevealSelection);
            this.SearchTask = FitColumns && this.Settings.AutoFitColumnsOnNavigation
                ? this.FitVisibleColumnsAsync(this.NavigationVersion) : Task.CompletedTask;
        }
        else
        {
            this.Searching = true;
            var Items = new ObservableCollection<FileEntry>(this.FolderEntries);
            this.ShowEntries(Items, Selected, RevealSelection);
            var Cancellation = new CancellationTokenSource();
            this.SearchCancellation = Cancellation;
            this.SearchTask = this.RunSearchAsync(this.CurrentPath, this.CurrentSearch, this.SearchVersion,
                this.Settings.ShowHidden, Items, Cancellation, Debounce, RevealSelection);
        }
        if (!this.CurrentSearch.IsActive && this.FolderRefreshPending)
        {
            this.FolderRefreshPending = false;
            this.ScheduleRefresh();
        }
        this.UpdateActions();
        this.UpdateCounts();
    }

    private async Task RunSearchAsync(string Root, SearchQuery Query, long Version, bool ShowHidden,
        ObservableCollection<FileEntry> Items, CancellationTokenSource Cancellation, bool Debounce, bool RevealSelection)
    {
        var Token = Cancellation.Token;
        var Known = this.FolderEntries.Select(Entry => Entry.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? Failure = null;
        bool IsCurrent() => !Token.IsCancellationRequested && !this.WindowClosed && Version == this.SearchVersion;
        void Append(IReadOnlyList<FileEntry> Batch)
        {
            var Index = 0;
            while (Index < Batch.Count && !Token.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
            {
                Dispatcher.Invoke(() =>
                {
                    if (!IsCurrent()) { Index = Batch.Count; return; }
                    var Today = DateTime.Today;
                    var Started = Stopwatch.GetTimestamp();
                    var RestoreAnchor = this.CaptureLoadingAnchor();
                    // Sorted and grouped WPF views process each insertion synchronously.
                    // Let pending input and rendering run before continuing a costly batch.
                    do
                    {
                        var Entry = Batch[Index++];
                        if (!Known.Add(Entry.FullPath)) continue;
                        Entry.Use12HourClock = this.Settings.Use12HourClock;
                        Entry.VersionStatus = this.CachedVersionStatus(Entry.FullPath);
                        this.AssignFileGroup(Entry, Today);
                        Items.Add(Entry);
                        if (this.PendingSearchSelection.Contains(Entry.FullPath))
                            this.SelectPath(Entry.FullPath, Append: true, Reveal: RevealSelection);
                    } while (Index < Batch.Count && Stopwatch.GetElapsedTime(Started) < TimeSpan.FromMilliseconds(8));
                    if (this.PendingSearchSelection.Count == 0) RestoreAnchor?.Invoke();
                    this.UpdateCounts();
                }, DispatcherPriority.Background, Token);
            }
        }
        try
        {
            if (Debounce) await Task.Delay(250, Token);
            await Task.Run(() => this.Files.SearchEntries(Root, Query, ShowHidden, Token, Append), Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (IsCurrent()) Failure = LanguageService.Text("SearchError", FriendlyError(Error));
        }
        finally
        {
            if (IsCurrent())
            {
                this.Searching = false;
                this.PendingSearchSelection.Clear();
                if (Query.ErrorKey is not null) this.ShowEntries([]);
                this.ScheduleVersionRefresh();
                this.QueueShellColumnValues();
                this.UpdateActions();
                this.UpdateCounts();
                if (Failure is not null) this.ShowNotice(Failure, true);
                if (this.Settings.AutoFitColumnsOnNavigation && this.IsDetailsView)
                {
                    // Include late recursive matches and enabled Shell values.
                    // Never rebuild the result collection just to measure it.
                    try
                    {
                        await this.ShellColumnsTask.WaitAsync(Token);
                        if (IsCurrent()) await this.FitVisibleColumnsAsync(this.NavigationVersion);
                    }
                    catch (OperationCanceledException) when (!IsCurrent()) { }
                }
            }
            if (ReferenceEquals(this.SearchCancellation, Cancellation)) this.SearchCancellation = null;
            Cancellation.Dispose();
        }
    }
}
