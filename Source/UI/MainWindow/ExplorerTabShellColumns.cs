using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private static readonly string[] BasicColumnKeys = [RowNumberColumnKey, nameof(FileEntry.Name), nameof(FileEntry.Modified), nameof(FileEntry.TypeName), nameof(FileEntry.Size), nameof(FileEntry.FullPath)];
    private static readonly HashSet<string> BasicColumnKeySet = new(BasicColumnKeys, StringComparer.Ordinal);
    private static readonly Lazy<IReadOnlyList<ShellDetailColumns.Column>> RecycleColumns = new(() => ShellDetailColumns.ReadCatalog(AppMain.SmokeRoot ?? AppContext.BaseDirectory, true));
    private static readonly Lazy<IReadOnlyList<ShellDetailColumns.Column>> WindowsColumns = new(() =>
        ShellDetailColumns.ReadCatalog(AppMain.SmokeRoot ?? AppContext.BaseDirectory)
            .Concat(RecycleColumns.Value)
            .DistinctBy(Column => Column.Key).ToArray());
    private static readonly Lazy<Dictionary<string, ShellDetailColumns.Column>> WindowsColumnsByKey = new(() =>
        WindowsColumns.Value.ToDictionary(Column => Column.Key, StringComparer.Ordinal));
    private static readonly Lazy<Dictionary<string, ShellDetailColumns.Column>> RecycleColumnsByKey = new(() =>
        RecycleColumns.Value.ToDictionary(Column => Column.Key, StringComparer.Ordinal));
    private static readonly Lazy<string[]> AllColumnKeys = new(() => BasicColumnKeys.Concat(WindowsColumns.Value.Select(Column => Column.Key)).Distinct().ToArray());
    private static readonly Lazy<HashSet<string>> AllColumnKeySet = new(() => new(AllColumnKeys.Value, StringComparer.Ordinal));
    private string[] ColumnKeys => AllColumnKeys.Value;
    private readonly Dictionary<string, DataGridColumn> ColumnsByKey = new(StringComparer.Ordinal);
    private bool ShellColumnsInitialized;
    private bool ColumnAvailable(string Key) => this.IsRecycleBin
        || !IsRecycleColumn(Key) && !(WindowsColumnsByKey.Value.TryGetValue(Key, out var Definition) && Definition.RecycleOnly);

    private void InitializeShellColumns()
    {
        if (this.ShellColumnsInitialized) return;
        this.ShellColumnsInitialized = true;
        foreach (var Column in this.FileGrid.Columns)
        {
            Column.MinWidth = 0;
            this.ColumnsByKey[Column.SortMemberPath] = Column;
        }
        var Texts = CDir.Localization.LanguageService.GetTexts();
        var MetadataStyle = (Style)this.FindResource("FileMetadataText");
        foreach (var Definition in WindowsColumns.Value)
        {
            if (this.ColumnsByKey.ContainsKey(Definition.Key)) continue;
            var Binding = Definition.Key switch
            {
                nameof(FileEntry.OriginalLocation) => new Binding(nameof(FileEntry.OriginalLocation)),
                nameof(FileEntry.DateDeleted) => new Binding(nameof(FileEntry.DisplayDateDeleted)),
                _ => new Binding("[" + Definition.Key + "]")
            };
            var ResourceKey = ColumnResourceKey(Definition.Key);
            var Column = new DataGridTextColumn
            {
                Header = Texts.ContainsKey(ResourceKey) ? CDir.Localization.LanguageService.Text(ResourceKey) : Definition.Header,
                SortMemberPath = Definition.Key,
                Binding = Binding, Width = 180, MinWidth = 0, Visibility = Visibility.Collapsed,
                ElementStyle = MetadataStyle
            };
            this.FileGrid.Columns.Add(Column);
            this.ColumnsByKey[Definition.Key] = Column;
        }
    }

    private CancellationTokenSource? ShellColumnsCancellation;
    private Task ShellColumnsTask = Task.CompletedTask;

    private Task<IReadOnlyList<FileEntry>?> PrepareShellOrderAsync(IReadOnlyList<FileEntry> First, IEnumerator<FileEntry>? Reader,
        string Sort, string? Group, CancellationToken Token)
    {
        if (BasicColumnKeySet.Contains(Sort) && (string.IsNullOrEmpty(Group) || BasicColumnKeySet.Contains(Group)))
            return Task.FromResult<IReadOnlyList<FileEntry>?>(null);
        var Definitions = new[] { Sort, Group }.OfType<string>().Distinct(StringComparer.Ordinal)
            .Where(Key => !BasicColumnKeySet.Contains(Key) && WindowsColumnsByKey.Value.ContainsKey(Key))
            .Select(Key => WindowsColumnsByKey.Value[Key]).ToArray();
        if (Definitions.Length == 0) return Task.FromResult<IReadOnlyList<FileEntry>?>(null);

        var Result = new TaskCompletionSource<IReadOnlyList<FileEntry>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var Worker = new Thread(() =>
        {
            try
            {
                var Rows = Reader is null ? First : ReadCompleteFolder(First, Reader, Token);
                try
                {
                    using var Session = ShellDetailColumns.OpenSession();
                    foreach (var Entry in Rows)
                    {
                        Token.ThrowIfCancellationRequested();
                        if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Entry.FullPath)) continue;
                        try { Entry.SetShellDetails(Session.ReadValues(Entry, Definitions)); }
                        catch (Exception Error) when (Error is COMException or System.IO.IOException or UnauthorizedAccessException) { }
                    }
                }
                catch (COMException) { }
                Result.SetResult(Rows);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { Result.SetCanceled(Token); }
            catch (Exception Error) { Result.SetException(Error); }
        }) { IsBackground = true, Name = "CDir initial detail order" };
        Worker.SetApartmentState(ApartmentState.STA);
        Worker.Start();
        return Result.Task;
    }

    private void QueueShellColumnValues()
    {
        this.ShellColumnsCancellation?.Cancel();
        if (this.FolderListingCompletion is not null) return;
        var Keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Column in this.FileGrid.Columns)
        {
            var Key = Column.SortMemberPath;
            if (Column.Visibility == Visibility.Visible && !BasicColumnKeySet.Contains(Key) && !IsRecycleColumn(Key))
                Keys.Add(Key);
        }
        // A hidden column can still order or group the view; load the values it compares.
        if (this.SortProperty.Length > 0 && !BasicColumnKeySet.Contains(this.SortProperty) && !IsRecycleColumn(this.SortProperty))
            Keys.Add(this.SortProperty);
        if (this.FileGroupProperty.Length > 0 && !BasicColumnKeySet.Contains(this.FileGroupProperty) && !IsRecycleColumn(this.FileGroupProperty))
            Keys.Add(this.FileGroupProperty);
        if (Keys.Count == 0 || this.Entries is null || this.WindowClosed) return;
        var Catalog = this.IsRecycleBin ? RecycleColumnsByKey.Value : WindowsColumnsByKey.Value;
        var Definitions = Keys.Where(Catalog.ContainsKey).Select(Key => Catalog[Key]).ToArray();
        if (Definitions.Length == 0) return;
        // Read the arranged viewport first, then visit the rest in view order.
        var Visible = this.VisibleFileRows();
        var Items = Visible.Concat(this.View?.Cast<FileEntry>() ?? this.Entries)
            .Concat(this.Entries).Distinct().ToArray();
        var Cancellation = new CancellationTokenSource();
        this.ShellColumnsCancellation = Cancellation;
        var Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var Previous = this.ShellColumnsTask;
        var Version = this.NavigationVersion;
        var Worker = new Thread(() =>
        {
            try
            {
                using var Session = ShellDetailColumns.OpenSession();
                var Batch = new List<(FileEntry Entry, IReadOnlyDictionary<string, (string Text, object? Value)> Values)>(32);
                var BatchTimer = System.Diagnostics.Stopwatch.StartNew();
                var FirstFlush = true;
                void Flush()
                {
                    if (Batch.Count == 0 || Cancellation.IsCancellationRequested) return;
                    var Snapshot = Batch.ToArray();
                    Batch.Clear();
                    BatchTimer.Restart();
                    FirstFlush = false;
                    Dispatcher.Invoke(() =>
                    {
                        if (Cancellation.IsCancellationRequested || this.WindowClosed || this.NavigationVersion != Version) return;
                        var RestoreAnchor = this.CaptureLoadingAnchor();
                        var Today = DateTime.Today;
                        foreach (var (Entry, Values) in Snapshot)
                        {
                            bool Changed(string Key) => Values.TryGetValue(Key, out var Value)
                                && (Value.Text != Entry[Key] || !Equals(Value.Value, Entry.ShellSortValue(Key)));
                            var Regroup = Changed(this.FileGroupProperty);
                            this.UpdateFileRowOrder(Entry, Regroup || Changed(this.SortProperty), () =>
                            {
                                Entry.SetShellDetails(Values);
                                if (Regroup) this.AssignFileGroup(Entry, Today);
                            });
                        }
                        RestoreAnchor?.Invoke();
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
                foreach (var Entry in Items)
                {
                    if (Cancellation.IsCancellationRequested) break;
                    if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Entry.FullPath)) continue;
                    IReadOnlyDictionary<string, (string Text, object? Value)> Values;
                    try { Values = Session.ReadValues(Entry, Definitions); }
                    catch (Exception Error) when (Error is COMException or System.IO.IOException or UnauthorizedAccessException) { continue; }
                    Batch.Add((Entry, Values));
                    if (Batch.Count >= (FirstFlush ? 8 : 32) || BatchTimer.ElapsedMilliseconds >= 40) Flush();
                }
                Flush();
            }
            catch (Exception Error) when (Error is TaskCanceledException or OperationCanceledException or InvalidOperationException)
            { /* Closing the tab can shut down its dispatcher while a property handler completes. */ }
            finally { Completion.TrySetResult(); }
        }) { IsBackground = true, Name = "CDir detail properties" };
        Worker.SetApartmentState(ApartmentState.STA);
        this.ShellColumnsTask = StartWorkerAsync();
        async Task StartWorkerAsync()
        {
            await Previous;
            if (Cancellation.IsCancellationRequested) return;
            Worker.Start();
            await Completion.Task;
        }
    }

    private IEnumerable<FileEntry> VisibleFileRows()
    {
        if (!this.IsDetailsView && FindVisualChild<CDir.Controls.FileTilePanel>(this.FileTiles) is { } Panel)
        {
            var (First, End) = Panel.ViewportItems();
            return this.FileTiles.Items.Cast<FileEntry>().Skip(First).Take(End - First);
        }
        if (FindVisualChild<ScrollViewer>(this.FileGrid) is not { } Viewer) return [];
        var Index = Math.Max(0, (int)Viewer.VerticalOffset);
        return this.FileGrid.Items.Cast<FileEntry>().Skip(Index)
            .Take(Math.Max(1, (int)Math.Ceiling(Viewer.ActualHeight / Math.Max(1, this.FileGrid.RowHeight))));
    }
}
