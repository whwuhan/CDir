using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CDir.Localization;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private string FileGroupProperty = "";
    private bool FileGroupDescending;
    private bool RefreshingFileLayout;
    private Action<string>? FileLayoutStage;
    private readonly FolderGrouping? IncomingFolderGrouping;
    internal FolderGrouping CurrentFolderGrouping => new(this.FileGroupProperty, this.FileGroupDescending);

    private FolderGrouping FolderGroupingForPath(string Destination)
    {
        var Grouping = this.HostWindow.FolderGroupingFor(Destination);
        if (Grouping is null && !this.IsInitialContentReady && this.InitialPath is { } Path && SamePath(Path, Destination))
            Grouping = this.IncomingFolderGrouping;
        return Grouping ?? default;
    }

    private void RestoreFolderGrouping() => this.ApplyFolderGrouping(this.FolderGroupingForPath(this.CurrentPath), Refresh: false);

    internal void ApplyFolderGrouping(FolderGrouping Grouping, bool Refresh, bool UserAction = false)
    {
        var Property = Grouping.Property is { Length: > 0 } Key && this.IsColumnKey(Key) ? Key : "";
        var Descending = Grouping.Descending;
        if (Property == this.FileGroupProperty && Descending == this.FileGroupDescending) return;
        this.FileGroupProperty = Property;
        this.FileGroupDescending = Descending;
        if (Refresh && this.View is not null)
        {
            this.RefreshBackgroundLayout(Reveal: UserAction);
            this.LoadHiddenColumnValues(Property);
        }
        else
        {
            this.FileTiles.Resources["FileViewGrouped"] = !this.IsComputer && Property.Length > 0;
            this.UpdateGroupingMenu();
        }
    }

    private MenuItem CreateGroupingMenu()
    {
        var Style = (Style)this.FindResource("ColumnToggleMenuItem");
        var Menu = new MenuItem { Tag = "GroupBy", IsEnabled = !this.IsComputer, Style = Style };
        Menu.SetResourceReference(HeaderedItemsControl.HeaderProperty, "TextGroupByDropdown");
        void Add(string Key, string Caption)
        {
            var Item = new MenuItem { Tag = "CDir.Group." + Key, IsCheckable = true, StaysOpenOnClick = true, Style = Style };
            Item.SetResourceReference(HeaderedItemsControl.HeaderProperty, "Text" + Caption);
            Item.Click += async (_, Args) => { Args.Handled = true; await this.ExecuteBackgroundCommandAsync((string)Item.Tag); };
            Menu.Items.Add(Item);
        }
        foreach (var Key in BackgroundSortKeys) Add(Key, ColumnResourceKey(Key));
        Menu.Items.Add(new Separator());
        Add("Ascending", "Ascending"); Add("Descending", "Descending");
        Menu.Items.Add(new Separator());
        Add("None", "GroupNone");
        return Menu;
    }

    private void UpdateGroupingMenu()
    {
        if (this.ColumnMenuButton.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(Item => Equals(Item.Tag, "GroupBy")) is not { } Menu) return;
        Menu.IsEnabled = !this.IsComputer;
        foreach (var Item in Menu.Items.OfType<MenuItem>())
        {
            var Key = ((string)Item.Tag)["CDir.Group.".Length..];
            Item.IsChecked = Key switch
            {
                "None" => this.FileGroupProperty.Length == 0,
                "Ascending" => !this.FileGroupDescending,
                "Descending" => this.FileGroupDescending,
                _ => Key == this.FileGroupProperty
            };
            Item.IsEnabled = Key is not ("Ascending" or "Descending") || this.FileGroupProperty.Length > 0;
        }
    }
    private bool CanPasteBackground()
    {
        try { return !this.IsVirtualLocation && this.ReadClipboardFiles()?.GetDataPresent(System.Windows.DataFormats.FileDrop, true) == true; }
        catch (Exception Error) when (Error is System.Runtime.InteropServices.ExternalException or System.Threading.ThreadStateException) { return false; }
    }
    private static readonly string[] BackgroundSortKeys = [nameof(FileEntry.Name), nameof(FileEntry.Modified), nameof(FileEntry.TypeName), nameof(FileEntry.Size)];
    private const long UnspecifiedGroupOrder = long.MaxValue;

    // Sort By and Group By list file properties in the column menu, shown or hidden, in
    // display order, using Windows' own column names rather than this application's UI
    // language. Hiding a column must not remove it as a way to sort or group the folder.
    private IReadOnlyList<(string Key, string Header)> ExplorerGroupColumns()
    {
        var Catalog = this.IsRecycleBin ? RecycleColumnsByKey.Value : WindowsColumnsByKey.Value;
        var EnabledSet = this.Settings.EnabledColumns is { Count: > 0 } List ? new HashSet<string>(List, StringComparer.Ordinal) : null;
        return this.FileGrid.Columns
            .Where(Column => Column.SortMemberPath != RowNumberColumnKey
                && (Column.Visibility == Visibility.Visible || Column.SortMemberPath != nameof(FileEntry.FullPath)
                    && this.ColumnAvailable(Column.SortMemberPath) && EnabledSet?.Contains(Column.SortMemberPath) == true))
            .OrderBy(Column => Column.DisplayIndex)
            .Select(Column => (Column.SortMemberPath, Catalog.TryGetValue(Column.SortMemberPath, out var Definition)
                ? Definition.Header : Convert.ToString(Column.Header, LanguageService.Culture) ?? Column.SortMemberPath))
            .ToArray();
    }

    private bool IsColumnKey(string Key) => Key != RowNumberColumnKey && this.ColumnsByKey.ContainsKey(Key);

    // Visible Windows property columns already have their values; a hidden one is read
    // only once it orders or groups the view, and the view refreshes when they arrive.
    private void LoadHiddenColumnValues(string Key)
    {
        if (Key.Length > 0 && !BasicColumnKeySet.Contains(Key) && !IsRecycleColumn(Key)
            && (!this.ColumnsByKey.TryGetValue(Key, out var Column) || Column.Visibility != Visibility.Visible))
            this.QueueShellColumnValues();
    }

    private static string DateGroupLabel(DateTime Value, DateTime Today) => Value.Date == Today ? LanguageService.Text("GroupToday")
        : Value.Date == Today.AddDays(-1) ? LanguageService.Text("GroupYesterday") : Value.ToString("yyyy/MM");
    private static long DateGroupOrder(DateTime Value, DateTime Today) => Value.Date == Today || Value.Date == Today.AddDays(-1)
        ? Value.Date.Ticks : new DateTime(Value.Year, Value.Month, 1).Ticks;

    // Values for columns without a dedicated grouping rule: dates use the same
    // ranges as Date Modified, other values group by their displayed text.
    private (string Label, long Order) ColumnGroup(FileEntry Entry, DateTime Today)
    {
        object? Value = this.FileGroupProperty switch
        {
            nameof(FileEntry.FullPath) => System.IO.Path.GetDirectoryName(Entry.FullPath),
            nameof(FileEntry.OriginalLocation) => Entry.OriginalLocation,
            nameof(FileEntry.DateDeleted) => Entry.DateDeleted,
            _ => Entry.ShellSortValue(this.FileGroupProperty) is DateTime Date ? Date : Entry[this.FileGroupProperty]
        };
        return Value switch
        {
            DateTime Date => (DateGroupLabel(Date, Today), DateGroupOrder(Date, Today)),
            string { Length: > 0 } Text => (Text, 0),
            _ => (LanguageService.Text("GroupUnspecified"), UnspecifiedGroupOrder)
        };
    }

    private static string TypeGroupLabel(FileEntry Entry)
    {
        if (Entry.IsDirectory) return Entry.TypeName;
        var Extension = Entry.Extension.Length > 0 ? Entry.Extension : System.IO.Path.GetExtension(Entry.Name);
        return Extension.Length == 0 ? LanguageService.Text("GroupNoExtension") : Extension.ToLowerInvariant();
    }

    private string GroupLabel(FileEntry Entry, DateTime Today) => this.FileGroupProperty switch
    {
        "" => "",
        nameof(FileEntry.Name) => Entry.Name.Length == 0 ? "#" : char.IsLetterOrDigit(Entry.Name[0]) ? Entry.Name[..1].ToUpper(LanguageService.Culture) : "#",
        nameof(FileEntry.TypeName) => TypeGroupLabel(Entry),
        nameof(FileEntry.Modified) => DateGroupLabel(Entry.Modified, Today),
        nameof(FileEntry.Size) => LanguageService.Text(Entry.IsDirectory ? "FolderType" : Entry.Size is null or 0 ? "GroupEmpty"
            : Entry.Size < 16 * 1024 ? "GroupTiny" : Entry.Size < 1024 * 1024 ? "GroupSmall" : Entry.Size < 16 * 1024 * 1024 ? "GroupMedium" : "GroupLarge"),
        _ => this.ColumnGroup(Entry, Today).Label
    };
    private sealed class FileViewComparer : IComparer
    {
        private enum SortField { Name, Modified, Size, TypeName, FullPath, OriginalLocation, DateDeleted, ShellProperty }
        private readonly System.Globalization.CompareInfo Comparison = LanguageService.Culture.CompareInfo;
        private readonly System.Globalization.CompareInfo ShellComparison = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
        private readonly SortField Field;
        private readonly string Property;
        private readonly bool Grouped;
        private readonly bool GroupDescending;
        private readonly bool Descending;
        private readonly bool DirectoriesFirst;
        private readonly bool PrioritizePins;

        internal FileViewComparer(ExplorerTab Tab) : this(Tab.SortProperty, Tab.SortDirection, Tab.IsDetailsView,
            Tab.FileGroupProperty.Length > 0, Tab.FileGroupDescending) { }

        internal FileViewComparer(string Property, ListSortDirection Direction, bool Details, bool Grouped = false, bool GroupDescending = false)
        {
            this.Property = Property;
            this.PrioritizePins = Details;
            this.Grouped = Grouped;
            this.GroupDescending = GroupDescending;
            this.Descending = Direction == ListSortDirection.Descending;
            this.Field = this.Property switch
            {
                nameof(FileEntry.Name) => SortField.Name,
                nameof(FileEntry.Modified) => SortField.Modified,
                nameof(FileEntry.Size) => SortField.Size,
                nameof(FileEntry.TypeName) => SortField.TypeName,
                nameof(FileEntry.FullPath) => SortField.FullPath,
                nameof(FileEntry.OriginalLocation) => SortField.OriginalLocation,
                nameof(FileEntry.DateDeleted) => SortField.DateDeleted,
                _ => BasicColumnKeySet.Contains(this.Property) ? SortField.Name : SortField.ShellProperty
            };
            // Date sorting must compare folders and files on the same timeline.
            this.DirectoriesFirst = this.Field != SortField.Modified;
        }

        private int CompareShellValues(object? A, object? B, string TextA, string TextB)
        {
            if (A is null) return B is null ? 0 : -1;
            if (B is null) return 1;
            if (A.GetType() == B.GetType() && A is IComparable Comparable) return Comparable.CompareTo(B);
            return this.ShellComparison.Compare(TextA, TextB);
        }

        public int Compare(object? Left, object? Right)
        {
            if (Left is not FileEntry A || Right is not FileEntry B) return 0;
            if (this.PrioritizePins && A.IsPinned != B.IsPinned) return A.IsPinned ? -1 : 1;
            if (this.Grouped && !(this.PrioritizePins && A.IsPinned))
            {
                var Group = A.ViewGroupOrder.CompareTo(B.ViewGroupOrder);
                if (Group == 0) Group = this.Comparison.Compare(A.ViewGroup, B.ViewGroup, System.Globalization.CompareOptions.StringSort);
                if (Group == 0) Group = string.CompareOrdinal(A.ViewGroup, B.ViewGroup);
                if (Group != 0) return this.GroupDescending ? -Group : Group;
            }
            if (this.DirectoriesFirst && A.IsDirectory != B.IsDirectory) return A.IsDirectory ? -1 : 1;
            var Order = this.Field switch
            {
                SortField.Modified => A.Modified.CompareTo(B.Modified),
                SortField.Size => Nullable.Compare(A.Size, B.Size),
                SortField.TypeName => this.Comparison.Compare(A.TypeName, B.TypeName),
                SortField.FullPath => this.Comparison.Compare(A.FullPath, B.FullPath),
                SortField.OriginalLocation => this.Comparison.Compare(A.OriginalLocation, B.OriginalLocation),
                SortField.DateDeleted => Nullable.Compare(A.DateDeleted, B.DateDeleted),
                SortField.ShellProperty => this.CompareShellValues(A.ShellSortValue(this.Property), B.ShellSortValue(this.Property), A[this.Property], B[this.Property]),
                _ => FileNameComparer.Instance.Compare(A.Name, B.Name)
            };
            // Keep the existing ascending name tie-break for ordinary column
            // sorts and the selected direction within groups.
            if (Order == 0)
            {
                Order = FileNameComparer.Instance.Compare(A.Name, B.Name);
                if (!this.Grouped) return Order;
            }
            return this.Descending ? -Order : Order;
        }
    }
    private void ApplyFileGroups()
    {
        if (this.View is not ListCollectionView List) return;
        List.GroupDescriptions.Clear();
        // The comparer places equal group labels next to one another. Let WPF
        // build groups in that order instead of searching every prior group.
        List.IsDataInGroupOrder = !this.IsComputer && this.FileGroupProperty.Length > 0;
        var Today = DateTime.Today;
        foreach (var Entry in this.Entries) this.AssignFileGroup(Entry, Today);
        if (this.IsComputer) return;
        List.CustomSort = new FileViewComparer(this);
        if (this.FileGroupProperty.Length == 0) return;
        if (this.IsDetailsView) List.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FileEntry.DetailsViewGroup)));
    }
    private void AssignFileGroup(FileEntry Entry, DateTime Today)
    {
        Entry.CanPin = !this.IsVirtualLocation;
        Entry.IsPinned = Entry.CanPin && this.PinnedFilePaths.Contains(Entry.FullPath);
        Entry.ViewGroup = this.IsComputer ? "" : this.GroupLabel(Entry, Today);
        // Group order follows the underlying dates and sizes, independently
        // of translated labels such as Small, Medium, Today and Yesterday.
        Entry.ViewGroupOrder = this.FileGroupProperty switch
        {
            "" or nameof(FileEntry.Name) or nameof(FileEntry.TypeName) => 0,
            nameof(FileEntry.Modified) => DateGroupOrder(Entry.Modified, Today),
            nameof(FileEntry.Size) => Entry.IsDirectory ? -1 : Entry.Size is null or 0 ? 0 : Entry.Size < 16 * 1024 ? 1
                : Entry.Size < 1024 * 1024 ? 2 : Entry.Size < 16 * 1024 * 1024 ? 3 : 4,
            _ => this.ColumnGroup(Entry, Today).Order
        };
    }
    private void RefreshBackgroundLayout(bool Reveal = true)
    {
        this.CancelInlineRename();
        this.EndMarqueeSelection();
        var Selection = this.SelectedEntries();
        var Anchor = this.FileGrid.CurrentItem as FileEntry ?? Selection.FirstOrDefault();
        this.RefreshingFileLayout = true;
        try
        {
            this.ApplySort();
            this.FileLayoutStage?.Invoke("Sort");
            this.UpdateComputerSorting();
            // Grouping changes geometry, but the current view mode is unchanged.
            // Invalidating AppliedFileView would sort the same collection twice.
            this.ApplyFileView();
            this.FileLayoutStage?.Invoke("View");
            var Retained = this.SelectedEntries().ToHashSet();
            foreach (var Entry in Selection)
                if (!Retained.Contains(Entry)) this.FileGrid.SelectedItems.Add(Entry);
        }
        finally { this.RefreshingFileLayout = false; }
        this.SyncTileSelection();
        this.FileLayoutStage?.Invoke("Selection");
        this.UpdateActions(); this.UpdateCounts();
        this.FileLayoutStage?.Invoke("Counts");
        if (Anchor is not null) this.FileGrid.CurrentItem = Anchor;
        this.FileLayoutStage?.Invoke("Current");
        // Do not force layout/ScrollIntoView from the menu callback: that first
        // realizes the old viewport and then builds it again for the selection.
        // Details starts at the first group; tiles position the anchor during
        // their next normal measure, before generating visible containers.
        if (Reveal)
        {
            if (!this.IsDetailsView && Anchor is not null && FindVisualChild<CDir.Controls.FileTilePanel>(this.FileTiles) is { } Panel)
                Panel.RevealAfterResize(this.FileTiles.Items.IndexOf(Anchor));
            else FindVisualChild<ScrollViewer>(this.FileGrid)?.ScrollToTop();
        }
        this.FileLayoutStage?.Invoke("Reveal");
        this.FileLayoutStage?.Invoke("Persist");
    }
    private async Task PasteShortcutAsync()
    {
        if (this.Loading || this.IsVirtualLocation || this.CurrentPath.Length == 0) return;
        string[] Paths;
        try { Paths = this.ReadClipboardFiles()?.GetData(DataFormats.FileDrop) as string[] ?? []; }
        catch (Exception Error) when (Error is COMException or System.Threading.ThreadStateException) { Paths = []; }
        if (Paths.Length == 0) { this.ShowNotice(LanguageService.Text("ClipboardEmpty")); return; }
        var Folder = this.CurrentPath;
        await this.RunOperationAsync(LanguageService.Text("PasteShortcut"), () =>
        {
            var Created = ShellContextMenu.PasteShortcut(Folder, Paths);
            SharedFileHistory.Audit("PasteShortcut", Created, "Invoked");
        }, LanguageService.Text("PasteShortcutComplete", Paths.Length), RequiresSta: true);
    }
    private async Task<bool> ExecuteBackgroundCommandAsync(string Verb)
    {
        if (Verb == "refresh" || Verb == "CDir.Refresh") { await this.RefreshAndFitColumnsAsync(); return true; }
        if (Verb == "CDir.Paste") { await this.PasteAsync(); return true; }
        if (Verb == "CDir.PasteShortcut") { await this.PasteShortcutAsync(); return true; }
        if (Verb is "CDir.Undo" or "CDir.Redo") { await this.ReplayFileOperationAsync(Verb == "CDir.Redo"); return true; }
        if (!Verb.StartsWith("CDir.", StringComparison.Ordinal)) return false;
        var Parts = Verb.Split('.');
        if (Parts.Length == 3 && Parts[1] == "View" && Enum.TryParse<FileViewMode>(Parts[2], out var Mode)) this.ChangeFileView(Mode);
        else if (Verb.StartsWith("CDir.Sort.", StringComparison.Ordinal) && !this.IsComputer)
        {
            // Windows property keys such as System.Author contain dots.
            var Key = Verb["CDir.Sort.".Length..];
            if (Key is "Ascending" or "Descending") this.SortDirection = Key == "Ascending" ? ListSortDirection.Ascending : ListSortDirection.Descending;
            else if (this.IsColumnKey(Key)) this.SortProperty = Key;
            this.RefreshBackgroundLayout();
            this.LoadHiddenColumnValues(this.SortProperty);
        }
        else if (Verb == "CDir.Group.More")
        {
            // Explorer's "More..." opens its column chooser; CDir's is the view options menu.
            this.ColumnMenuClick(this.ColumnMenuButton, new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        else if (Verb.StartsWith("CDir.Group.", StringComparison.Ordinal) && !this.IsComputer)
        {
            // Windows property keys such as System.Author contain dots.
            var Key = Verb["CDir.Group.".Length..];
            var Property = Key == "None" ? "" : this.IsColumnKey(Key) ? Key : this.FileGroupProperty;
            var Descending = Key is "Ascending" or "Descending" ? Key == "Descending" : this.FileGroupDescending;
            if (Property == this.FileGroupProperty && Descending == this.FileGroupDescending) { this.UpdateGroupingMenu(); return true; }
            this.HostWindow.RememberFolderGrouping(this, new(Property, Descending));
        }
        else if (Verb == "CDir.Customize")
        {
            if (!this.IsVirtualLocation)
            {
                SHObjectProperties(new System.Windows.Interop.WindowInteropHelper(this.HostWindow).Handle, 2, this.CurrentPath, "Customize");
                ShellIconService.InvalidateCache();
                await this.RefreshAsync(true);
            }
        }
        return true;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SHObjectProperties(IntPtr Owner, uint Type, string Path, string? Page);
}
