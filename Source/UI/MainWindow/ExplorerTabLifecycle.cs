using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using CDir.Localization;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    internal MainWindow HostWindow { get; private set; }
    private readonly string? InitialPath;
    private readonly bool RunStartupChecks;
    private readonly AppSettings? InheritedSettings;
    private readonly FolderNode[]? InitialRoots;
    private readonly bool RefreshInheritedRoots;
    private bool PageLoaded;
    private IInputElement? SavedFocus;
    private bool RestoringTabFocus;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void ClearLifecycleHandlers() => this.PropertyChanged = null;
    public string TabPath => this.CurrentPath.Length > 0 ? this.CurrentPath : this.InitialPath ?? "";
    public string TabAlias { get; private set; } = "";
    public string TabTitle => this.TabAlias.Length > 0 ? this.TabAlias : ShellLocations.IsComputer(this.TabPath) ? LanguageService.Text("DirectoryTree") : ShellLocations.IsRecycleBin(this.TabPath) ? LanguageService.Text("RecycleBin") : this.TabPath.Length == 0 ? LanguageService.Text("NewTab")
        : Path.GetFileName(Path.TrimEndingDirectorySeparator(this.TabPath)) is { Length: > 0 } Name ? Name : this.TabPath;
    public bool IsTabSelected { get; private set; }
    public bool IsTabPinned { get; private set; }

    internal void SetTabPinned(bool Pinned)
    {
        this.IsTabPinned = Pinned;
        this.PropertyChanged?.Invoke(this, new(nameof(IsTabPinned)));
    }
    internal bool IsOperationBusy => this.OperationBusy;
    internal AppSettings PageSettings => this.Settings;
    internal bool IsInitialLayoutReady => this.InitialLayoutReady.Task.IsCompletedSuccessfully && !this.HasDeferredWorkspace;
    internal bool IsInitialContentReady { get; private set; }
    private int InitialNavigationVersion;
    private bool StartupInteraction;
    internal FolderNode[] CloneRootNodes() => this.Roots.Select(Node => Node.CloneLoadedTree()).ToArray();
    internal FolderNode[] CloneRootEntries() => this.Roots.Select(Node => Node.CloneRootEntry()).ToArray();

    internal void SetTabAlias(string Alias)
    {
        this.TabAlias = Alias.Trim();
        this.NotifyTabHeader();
    }

    private void NotifyTabHeader()
    {
        this.PropertyChanged?.Invoke(this, new(nameof(TabPath)));
        this.PropertyChanged?.Invoke(this, new(nameof(TabTitle)));
    }

    internal void SetTabSelected(bool Selected)
    {
        if (this.IsTabSelected == Selected) return;
        if (!Selected) this.CancelInlineRename();
        if (!Selected) this.EndMarqueeSelection();
        if (!Selected) this.CancelSidebarFolderClick();
        if (!Selected) this.ClearFileTransferFeedback();
        if (!Selected && this.IsKeyboardFocusWithin) this.SavedFocus = Keyboard.FocusedElement;
        this.IsTabSelected = Selected;
        if (Selected) this.QueueFolderSizes();
        else this.CancelFolderSizes();
        if (Selected)
        {
            this.UpdateActions();
            this.ScheduleVersionRefresh();
        }
        this.PropertyChanged?.Invoke(this, new(nameof(IsTabSelected)));
    }

    internal void RestoreTabFocus()
    {
        if (!this.IsInitialContentReady || this.HasDeferredWorkspace) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!this.IsTabSelected || this.WindowClosed || !ReferenceEquals(this.HostWindow.ActiveTab, this)) return;
            this.RestoringTabFocus = true;
            try
            {
                if (this.SavedFocus is UIElement { IsVisible: true, IsEnabled: true } Element) Element.Focus();
                else this.ActiveFileControl.Focus();
            }
            finally { this.RestoringTabFocus = false; }
        });
    }

    internal Rect SplitDropBounds(UIElement RelativeTo)
        => new(this.ContentPanels.TranslatePoint(new Point(), RelativeTo), this.ContentPanels.RenderSize);
    internal void RefreshActiveActions() => this.UpdateActions();

    internal void DismissSearchTips() => this.SearchTips.Visibility = Visibility.Collapsed;
    internal void HandleWindowMouseDown(object Sender, MouseButtonEventArgs E) => this.WindowInputPreviewMouseDown(Sender, E);
    internal void ShowBusyCloseNotice() => this.ShowNotice(LanguageService.Text("BusyCloseNotice"), true);
    internal void ShowTrayUnavailableNotice() => this.ShowNotice(LanguageService.Text("TrayUnavailable"), true);
    internal void PersistPageSettings() => this.SaveSettings();
    internal AppSettings ClonePageSettings()
    {
        var Copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this.Settings))!;
        Copy.PinnedFilePaths = this.CapturePinnedFilePaths();
        return Copy;
    }
    internal Task WaitUntilReadyAsync() => (this.DeferredWorkspaceReady?.Task ?? this.InitialLayoutReady.Task).WaitAsync(TimeSpan.FromSeconds(30));
    internal void RefreshShellResources() { this.ApplyLanguageResources(); this.ApplyUIFonts(); }

    internal bool TryGetTabCommand(Key Key, ModifierKeys Modifiers, out string Command)
    {
        Command = KeyboardShortcut.Match(this.ShortcutBindings, Key, Modifiers)?.Id ?? "";
        return Command is "NewTab" or "CloseTab" or "NextTab" or "PreviousTab" or "ToggleTabPin";
    }

    internal AppSettings CaptureSharedUIPreferences() => new()
    {
        ShowGridLines = this.Settings.ShowGridLines,
        ShowBookmarkPaths = this.Settings.ShowBookmarkPaths,
        ShowSidebarDriveUsage = this.Settings.ShowSidebarDriveUsage,
        AutoFitColumnsOnNavigation = this.Settings.AutoFitColumnsOnNavigation,
        SeparatePinnedTabs = this.Settings.SeparatePinnedTabs,
        BoldAllFonts = this.Settings.BoldAllFonts,
        FontSizes = this.Settings.FontSizes is null ? null : new(this.Settings.FontSizes, StringComparer.Ordinal),
        EnabledColumns = this.Settings.EnabledColumns?.ToList(),
        ColumnOrder = this.Settings.ColumnOrder?.ToList(), HiddenColumns = this.Settings.HiddenColumns?.ToList(),
        RepositoryPairs = this.Settings.RepositoryPairs?.ToList() ?? []
    };

    internal void ApplySharedUIPreferences(AppSettings Source)
    {
        if (this.WindowClosed) return;
        this.Settings.RepositoryPairs = Source.RepositoryPairs?.ToList() ?? [];
        if (this.Settings.ShowGridLines != Source.ShowGridLines)
        {
            this.Settings.ShowGridLines = Source.ShowGridLines;
            this.ApplyGridLines();
        }
        if (this.Settings.ShowBookmarkPaths != Source.ShowBookmarkPaths)
        {
            this.Settings.ShowBookmarkPaths = Source.ShowBookmarkPaths;
            this.ShowBookmarkPaths = Source.ShowBookmarkPaths;
        }
        if (this.Settings.ShowSidebarDriveUsage != Source.ShowSidebarDriveUsage)
        {
            this.Settings.ShowSidebarDriveUsage = Source.ShowSidebarDriveUsage;
            this.ShowSidebarDriveUsage = Source.ShowSidebarDriveUsage;
            if (Source.ShowSidebarDriveUsage) this.QueueSidebarDriveUsageRefresh();
        }
        this.Settings.AutoFitColumnsOnNavigation = Source.AutoFitColumnsOnNavigation;
        this.Settings.SeparatePinnedTabs = Source.SeparatePinnedTabs;
        if (this.Settings.BoldAllFonts != Source.BoldAllFonts || !SamePreferenceMap(this.Settings.FontSizes, Source.FontSizes))
        {
            this.Settings.BoldAllFonts = Source.BoldAllFonts;
            this.Settings.FontSizes = Source.FontSizes is null ? null : new(Source.FontSizes, StringComparer.Ordinal);
            this.ApplyUIFonts();
        }
        if (!SamePreferenceList(this.Settings.ColumnOrder, Source.ColumnOrder) || !SamePreferenceList(this.Settings.HiddenColumns, Source.HiddenColumns)
            || !SamePreferenceList(this.Settings.EnabledColumns, Source.EnabledColumns))
            this.RestoreColumnLayout(Source.ColumnOrder, Source.HiddenColumns, Source.EnabledColumns);
    }

    private static bool SamePreferenceList(List<string>? Left, List<string>? Right) =>
        ReferenceEquals(Left, Right) || (Left is not null && Right is not null && Left.SequenceEqual(Right, StringComparer.Ordinal));

    private static bool SamePreferenceMap<T>(Dictionary<string, T>? Left, Dictionary<string, T>? Right) =>
        ReferenceEquals(Left, Right) || (Left is not null && Right is not null && Left.Count == Right.Count
            && Left.All(Pair => Right.TryGetValue(Pair.Key, out var Value) && EqualityComparer<T>.Default.Equals(Pair.Value, Value)));

    internal async Task ApplySharedPreferencesAsync(AppSettings Source)
    {
        if (this.WindowClosed) return;
        var RefreshHidden = this.Settings.ShowHidden != Source.ShowHidden;
        var RefreshFolderSizes = this.Settings.CalculateFolderSizes != Source.CalculateFolderSizes;
        var RefreshPinnedTabs = this.Settings.SeparatePinnedTabs != Source.SeparatePinnedTabs;
        var RefreshShortcuts = !SamePreferenceMap(this.Settings.Shortcuts, Source.Shortcuts);
        var RefreshTerminal = this.Settings.TerminalFontSize != Source.TerminalFontSize
            || this.Settings.TerminalBackgroundColor != Source.TerminalBackgroundColor
            || this.Settings.TerminalForegroundColor != Source.TerminalForegroundColor;
        this.Settings.ShowHidden = Source.ShowHidden;
        this.Settings.ExitOnClose = Source.ExitOnClose;
        this.Settings.CopyOnDrop = Source.CopyOnDrop;
        this.Settings.CalculateFolderSizes = Source.CalculateFolderSizes;
        this.ApplySharedUIPreferences(Source);
        if (RefreshPinnedTabs) this.HostWindow.UpdatePinnedTabLayout(Source.SeparatePinnedTabs);
        if (RefreshHidden) this.UpdateHiddenItemsMenu();
        if (RefreshFolderSizes && !RefreshHidden) this.QueueFolderSizes();
        if (this.Settings.Use12HourClock != Source.Use12HourClock)
        {
            this.Settings.Use12HourClock = Source.Use12HourClock;
            foreach (var Entry in this.Entries) Entry.Use12HourClock = Source.Use12HourClock;
        }
        this.Settings.ShortcutDefaultsRevision = Source.ShortcutDefaultsRevision;
        if (RefreshShortcuts)
        {
            this.Settings.Shortcuts = Source.Shortcuts is null ? null : new(Source.Shortcuts, StringComparer.Ordinal);
            this.ShortcutBindings = KeyboardShortcut.Resolve(this.Settings.Shortcuts);
            this.ApplyShortcutHints();
        }
        if (RefreshTerminal)
        {
            this.Settings.TerminalFontSize = Source.TerminalFontSize;
            this.Settings.TerminalBackgroundColor = Source.TerminalBackgroundColor;
            this.Settings.TerminalForegroundColor = Source.TerminalForegroundColor;
            this.ApplyTerminalTheme();
        }
        else if (RefreshShortcuts) this.UpdateTerminalStatus();
        var Language = Source.Language ?? LanguageService.CurrentLanguage;
        if (this.Settings.Language != Language || LanguageService.CurrentLanguage != Language)
            this.ChangeLanguage(Language, Persist: false);
        if (RefreshHidden && this.CurrentPath.Length > 0) await this.RefreshAsync(true);
    }
}
