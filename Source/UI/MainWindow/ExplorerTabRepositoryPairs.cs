using System.IO;
using System.Windows;
using CDir.Localization;
using CDir.Models;
using CDir.Services;
using CDir.UI.Dialogs;

namespace CDir.UI;

public partial class MainWindow
{
    internal PairedFileIntegration.UndoBatch? LastPairedIntegration { get; private set; }

    internal void RememberPairedIntegration(PairedFileIntegration.UndoBatch? Batch)
    {
        this.LastPairedIntegration?.Dispose();
        this.LastPairedIntegration = Batch;
    }

}

public partial class ExplorerTab
{
    private sealed record PairedBatch(string Label, PairedFileIntegration.Transfer[] Files);
    private sealed record PairedFolder(string Root, string Path);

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

    private PairedBatch[] GetPairedBatches(FileEntry[] Entries)
    {
        if (this.IsVirtualLocation || Entries.Length == 0) return [];
        var Pairs = this.Settings.RepositoryPairs ?? [];
        var Selection = Entries.DistinctBy(Entry => Entry.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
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
            if (Paths is [string Folder]) Folders.Add(new(Batch.Label, Folder));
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
        if (Page is null)
        {
            Host.AddTab(InitialPath: Folder.Path);
            return;
        }
        Host.SelectTab(Page);
        try
        {
            if (!Page.IsInitialLayoutReady) await Page.WaitUntilReadyAsync();
            if (!Page.WindowClosed && (!SamePath(Page.TabPath, Folder.Path)
                || Page.NavigatingPath is { } Pending && !SamePath(Pending, Folder.Path)))
                await Page.NavigateAsync(Folder.Path);
        }
        catch (TimeoutException)
        {
            Page.ShowNotice(LanguageService.Text("OpenLocationError", Folder.Path), true);
        }
    }

    private async Task IntegratePairedFilesAsync(IReadOnlyList<PairedFileIntegration.Transfer> Files)
    {
        var Host = this.HostWindow;
        if (Host.OperationsBlockExit) return;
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
            this.RefreshPairedDestinations(Batch.Targets);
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
        this.RefreshPairedDestinations(Batch.Targets);
        if (ReferenceEquals(Batch, this.HostWindow.LastPairedIntegration)) this.HostWindow.RememberPairedIntegration(null);
    }

    private void RefreshPairedDestinations(IReadOnlyList<string> Destinations)
    {
        foreach (var Tab in this.HostWindow.Tabs.ToArray())
        {
            foreach (var Destination in Destinations) Tab.InvalidateVersionStatuses(Destination);
            if (Destinations.Any(PathName => SamePath(Path.GetDirectoryName(PathName)!, Tab.CurrentPath))) Tab.ScheduleRefresh();
        }
    }
}

