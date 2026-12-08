using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;
using CDir.Services;
using CDir.UI.Dialogs;

namespace CDir.UI;

public partial class MainWindow
{
    private const int PairedFolderBlinkIntervalMs = 500;
    private const int PairedFolderHighlightDurationMs = 2000;
    private DispatcherTimer? PairedFolderHighlightTimer;
    private ExplorerTab? HighlightedPairedTab;
    private long PairedFolderHighlightStartedAt;
    internal PairedFileIntegration.UndoBatch? LastPairedIntegration { get; private set; }

    internal void RememberPairedIntegration(PairedFileIntegration.UndoBatch? Batch)
    {
        var Previous = this.LastPairedIntegration;
        this.LastPairedIntegration = Batch;
        if (Previous is not null)
        {
            if (Batch is null) Previous.Dispose();
            else _ = Task.Run(Previous.Dispose);
        }
    }

    internal void ShowPairedFolderHighlight(ExplorerTab Page)
    {
        if (this.WorkspaceClosed || !this.Tabs.Contains(Page) || !ReferenceEquals(this.PaneFor(Page).Presented, Page)) return;
        this.HidePairedFolderHighlight();
        if (this.PairedFolderHighlightTimer is null)
        {
            this.PairedFolderHighlightTimer = new(DispatcherPriority.Normal, this.Dispatcher);
            this.PairedFolderHighlightTimer.Tick += this.UpdatePairedFolderHighlight;
        }
        this.HighlightedPairedTab = Page;
        Page.PairedFolderHighlight.Opacity = 1;
        Page.PairedFolderHighlight.Visibility = Visibility.Visible;
        this.PairedFolderHighlightStartedAt = Stopwatch.GetTimestamp();
        this.PairedFolderHighlightTimer.Interval = TimeSpan.FromMilliseconds(PairedFolderBlinkIntervalMs);
        this.PairedFolderHighlightTimer.Start();
    }

    private void UpdatePairedFolderHighlight(object? Sender, EventArgs Args)
    {
        if (Sender is not DispatcherTimer Timer || this.HighlightedPairedTab is not { } Page) return;
        var ElapsedMs = (long)Stopwatch.GetElapsedTime(this.PairedFolderHighlightStartedAt).TotalMilliseconds;
        if (ElapsedMs >= PairedFolderHighlightDurationMs)
        {
            this.HidePairedFolderHighlight();
            return;
        }
        var Phase = ElapsedMs / PairedFolderBlinkIntervalMs;
        Page.PairedFolderHighlight.Opacity = Phase % 2 == 0 ? 1 : 0;
        Timer.Interval = TimeSpan.FromMilliseconds(PairedFolderBlinkIntervalMs - ElapsedMs % PairedFolderBlinkIntervalMs);
    }

    private void HidePairedFolderHighlight()
    {
        this.PairedFolderHighlightTimer?.Stop();
        if (this.HighlightedPairedTab is not { } Page) return;
        Page.PairedFolderHighlight.Visibility = Visibility.Collapsed;
        this.HighlightedPairedTab = null;
    }
}

public partial class ExplorerTab
{
    private sealed record PairedBatch(string Label, PairedFileIntegration.Transfer[] Files);
    private sealed record PairedFolder(string Root, string Path, string? FileToSelect = null);

    private bool ChangeRepositoryPairs(IReadOnlyList<RepositoryPair> Pairs)
    {
        var Previous = this.Settings.RepositoryPairs;
        this.Settings.RepositoryPairs = Pairs.ToList();
        if (!this.SaveSettings())
        {
            this.Settings.RepositoryPairs = Previous;
            return false;
        }
        this.HostWindow.SynchronizeUIPreferences(this);
        return true;
    }

    private PairedBatch[] GetPairedBatches(FileEntry[] Entries, bool UseCurrentDirectory = false)
    {
        if (this.IsVirtualLocation || Entries.Length == 0 && !UseCurrentDirectory) return [];
        var Pairs = this.Settings.RepositoryPairs ?? [];
        (string FullPath, bool IsDirectory)[] Selection = Entries.Length == 0 ? [(this.CurrentPath, true)]
            : Entries.Select(Entry => (Entry.FullPath, Entry.IsDirectory))
                .DistinctBy(Entry => Entry.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
        var Options = new List<PairedBatch>();
        foreach (var Pair in Pairs)
        {
            if (Pair is not { First: not null, Second: not null } || !Pair.IsSeparate) continue;
            Add(Pair.First, Pair.Second);
            Add(Pair.Second, Pair.First);
        }
        if (Options.Count > 0) return Options.DistinctBy(Option => Option.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        var Destinations = Selection.Select(Entry => PairedFileIntegration.Destinations(Pairs, Entry.FullPath)).ToArray();
        if (Destinations.Any(Matches => Matches.Length != 1)) return [];
        var Files = Selection.Select((Entry, Index) => new PairedFileIntegration.Transfer(Entry.FullPath, Destinations[Index][0], Entry.IsDirectory)).ToArray();
        if (Files.Select(File => File.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Files.Length) return [];
        return [new("", Files)];

        void Add(string From, string To)
        {
            if (!Selection.All(Entry => RepositoryPair.Within(From, Entry.FullPath) && (Entry.IsDirectory || !SamePath(From, Entry.FullPath)))) return;
            var Files = Selection.Select(Entry => new PairedFileIntegration.Transfer(Entry.FullPath,
                SamePath(From, Entry.FullPath) ? To : Path.Combine(To, Path.GetRelativePath(From, Entry.FullPath)), Entry.IsDirectory)).ToArray();
            Options.Add(new(To, Files));
        }
    }

    private static PairedFolder[] GetPairedFolders(IEnumerable<PairedBatch> Batches)
    {
        var Folders = new List<PairedFolder>();
        foreach (var Batch in Batches)
        {
            if (Batch.Label.Length == 0) continue;
            var Paths = Batch.Files.Select(File => File.IsDirectory ? File.Target : Path.GetDirectoryName(File.Target))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (Paths is [string Folder]) Folders.Add(new(Batch.Label, Folder,
                Batch.Files is [{ IsDirectory: false } File] ? File.Target : null));
        }
        return Folders.DistinctBy(Folder => Folder.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task OpenPairedFolderAsync(PairedFolder Folder)
    {
        if (AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Folder.Path)) return;
        var Exists = await Task.Run(() => Directory.Exists(Folder.Path));
        if (this.WindowClosed) return;
        if (!Exists)
        {
            this.ShowNotice(LanguageService.Text("OpenLocationError", Folder.Path), true);
            return;
        }
        var Host = this.HostWindow;
        bool Matches(ExplorerTab Tab) => RepositoryPair.Within(Folder.Root, Tab.TabPath);
        var Page = Host.Panes.Select(Pane => Pane.Presented).FirstOrDefault(Tab => Tab is not null && Matches(Tab))
            ?? Host.Tabs.FirstOrDefault(Tab => Tab.IsTabPinned && Matches(Tab))
            ?? Host.Tabs.FirstOrDefault(Matches);
        var NewTab = Page is null;
        if (Page is null) Page = Host.AddTab(InitialPath: Folder.Path);
        else Host.SelectTab(Page);
        try
        {
            if (!Page.IsInitialLayoutReady) await Page.WaitUntilReadyAsync();
            if (Page.WindowClosed) return;
            var AtDestination = SamePath(Page.CurrentPath, Folder.Path)
                && (Page.NavigatingPath is not { } Pending || SamePath(Pending, Folder.Path));
            if (AtDestination || !NewTab && await Page.NavigateAsync(Folder.Path))
            {
                if (Folder.FileToSelect is { } File
                    && Page.FolderEntries.FirstOrDefault(Entry => SamePath(Entry.FullPath, File)) is { } Counterpart)
                {
                    if (Page.CurrentSearch.IsActive && Page.View?.Contains(Counterpart) != true) Page.SearchBox.Clear();
                    Page.SelectPath(File);
                }
                if (SamePath(Page.CurrentPath, Folder.Path))
                    Host.ShowPairedFolderHighlight(Page);
            }
        }
        catch (TimeoutException)
        {
            Page.ShowNotice(LanguageService.Text("OpenLocationError", Folder.Path), true);
        }
    }

    private async Task IntegratePairedFilesAsync(IReadOnlyList<PairedFileIntegration.Transfer> Files)
    {
        var Host = this.HostWindow;
        if (Files.Count == 0 || Host.OperationsBlockExit) return;
        if (new PairedIntegrationConfirmDialog(Host, Files).ShowDialog() != true)
        {
            this.ShowNotice(LanguageService.Text("OperationCancelled"));
            return;
        }
        var Integration = new PairedFileIntegration(AppMain.SmokeTest ? AppMain.SmokeRoot : null);
        PairedFileIntegration.BatchPlan? Plan = null;
        PairedFileIntegration.ConflictException? Unsafe = null;
        var Ready = await this.RunOperationAsync(LanguageService.Text("PairChecking"), () =>
        {
            try { Plan = Integration.PrepareAsync(Files).GetAwaiter().GetResult(); }
            catch (PairedFileIntegration.ConflictException Error) { Unsafe = Error; throw; }
        }, LanguageService.Text("PairChecking"), RefreshTabs: false);
        if (!Ready || Plan is null)
        {
            if (Unsafe is not null && Host.IsVisible)
                new PairedFileConflictDialog(Host, Files.Where(File => SamePath(File.Target, Unsafe.Message) || SamePath(File.Source, Unsafe.Message))
                    .DefaultIfEmpty(Files[0]).ToArray(), CanForce: false).ShowDialog();
            return;
        }
        if (!Host.IsVisible) return;
        var Force = Plan.Conflicts.Count > 0;
        if (Force && new PairedFileConflictDialog(Host, Plan.Conflicts, CanForce: true).ShowDialog() != true)
        {
            this.ShowNotice(LanguageService.Text("OperationCancelled"));
            return;
        }

        PairedFileIntegration.UndoBatch? Batch = null;
        var Changed = false;
        var Succeeded = await this.RunOperationAsync(LanguageService.Text("PairChecking"), () =>
        {
            try { Batch = Plan.ApplyAsync(Force, default).GetAwaiter().GetResult(); }
            catch (PairedFileIntegration.ConflictException) { Changed = true; throw; }
        }, LanguageService.Text("PairApplied"), RefreshTabs: false);
        if (Changed) this.ShowNotice(LanguageService.Text("PairConflictChanged"), true);
        if (!Succeeded || Batch is null) return;
        if (Batch.Count == 0)
        {
            Batch.Dispose();
            this.ShowNotice(LanguageService.Text(Files.Any(File => File.IsDirectory) ? "PairNoFolderChanges" : "PairSameContents"));
        }
        else
        {
            Host.RememberPairedIntegration(Batch);
            this.RefreshPairedDestinations(Batch);
        }
    }

    private async Task UndoPairedFilesAsync(PairedFileIntegration.UndoBatch Batch)
    {
        if (!ReferenceEquals(Batch, this.HostWindow.LastPairedIntegration) || this.HostWindow.OperationsBlockExit) return;
        var Blocked = false;
        var Success = await this.RunOperationAsync(LanguageService.Text("PairUndoing"), () =>
        {
            try { Batch.UndoAsync().GetAwaiter().GetResult(); }
            catch (PairedFileIntegration.ConflictException) { Blocked = true; throw; }
        }, LanguageService.Text("PairUndone"), RefreshTabs: false);
        if (Blocked)
        {
            this.ShowNotice(LanguageService.Text("PairUndoBlocked"), true);
            if (this.HostWindow.IsVisible && !AppMain.SmokeTest)
                MessageBox.Show(this.HostWindow, LanguageService.Text("PairUndoBlocked"), LanguageService.Text("PairUndo"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (!Success) return;
        this.RefreshPairedDestinations(Batch);
        if (ReferenceEquals(Batch, this.HostWindow.LastPairedIntegration)) this.HostWindow.RememberPairedIntegration(null);
    }

    private void RefreshPairedDestinations(PairedFileIntegration.UndoBatch Batch)
    {
        var Folders = Batch.Targets.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var Tab in this.HostWindow.Tabs.ToArray())
        {
            foreach (var Root in Batch.RepositoryRoots) Tab.InvalidateVersionStatuses(Root);
            if (Tab.CurrentPath.Length > 0 && !Tab.IsVirtualLocation && Folders.Any(Folder => RepositoryPair.Within(Tab.CurrentPath, Folder)))
                Tab.ScheduleRefresh();
        }
    }
}

