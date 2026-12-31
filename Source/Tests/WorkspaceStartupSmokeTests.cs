using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunWorkspaceStartupSmokeChecksAsync(List<string> Passed)
    {
        const bool RequireActiveFirst = true;
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Workspace startup check failed: " + Name);
            Passed.Add(Name);
        }
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Startup workspace")).FullName;
        var SettingsFile = Path.Combine(Root, "Settings.json");
        // Hold a sidebar read open indefinitely, rather than relying on a slow disk.
        // The content must remain selectable and navigation must supersede recovery.
        var SlowFolder = Directory.CreateDirectory(Path.Combine(Root, "Slow sidebar")).FullName;
        var NextFolder = Directory.CreateDirectory(Path.Combine(Root, "User navigation")).FullName;
        File.WriteAllText(Path.Combine(SlowFolder, "Ready.txt"), "Owned interactive startup fixture");
        var SlowState = new WorkspaceState { Tabs = [new WorkspaceTabState { Settings = new AppSettings
        {
            LastPath = SlowFolder, ExitOnClose = true,
            SidebarTreeLayouts = new() { ["folder-tree"] = new() { ExpandedPaths = [SlowFolder], SelectedPaths = [SlowFolder] } }
        } }] };
        DurableJsonStore.Write(SettingsFile, JsonSerializer.Serialize(SlowState.Tabs[0].Settings));
        var SidebarRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var SlowProbe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: SlowState)
            { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
        var SlowPage = SlowProbe.ActiveTab!;
        var FavoritesReads = 0;
        SlowPage.ReadFavoritesForTests = () =>
        {
            if (SlowPage.Dispatcher.CheckAccess()) throw new InvalidOperationException("Known folders must never be probed on the UI thread.");
            Interlocked.Increment(ref FavoritesReads);
            return CreateQuickAccess(SlowFolder, "", "", "", "");
        };
        SlowPage.Roots.Add(new FolderNode("Slow sidebar", SlowFolder) { LoadTask = SidebarRead.Task });
        try
        {
            var ReadRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var Reads = 0;
            IReadOnlyList<DirectoryEntry> ReadChildren()
            {
                Interlocked.Increment(ref Reads);
                ReadRelease.Task.GetAwaiter().GetResult();
                return [new("Ready", SlowFolder)];
            }
            var FirstRead = SlowProbe.ReadStartupTreeChildrenAsync(SlowFolder, false, ReadChildren);
            var OtherTabRead = SlowProbe.ReadStartupTreeChildrenAsync(SlowFolder, false, ReadChildren);
            var HiddenRead = SlowProbe.ReadStartupTreeChildrenAsync(SlowFolder, true, ReadChildren);
            ReadRelease.SetResult();
            await Task.WhenAll(FirstRead, OtherTabRead, HiddenRead);
            Check(Reads == 2 && ReferenceEquals(FirstRead.Result, OtherTabRead.Result),
                "Concurrent workspace tree restores share one read and keep hidden-file policies independent");
            await SlowProbe.ReadStartupTreeChildrenAsync(SlowFolder, false, ReadChildren);
            Check(Reads == 3, "A completed startup tree read is not used as a stale directory listing");
            SlowProbe.Show();
            var Deadline = Environment.TickCount64 + 10000;
            while (!SlowPage.IsInitialContentReady && Environment.TickCount64 < Deadline) await Task.Delay(10);
            Check(SlowPage.IsInitialContentReady && SlowPage.IsVisible && SlowPage.IsHitTestVisible
                && !SlowPage.IsInitialLayoutReady && !SlowProbe.WorkspaceRestored.IsCompleted,
                "The loaded file panel is visible and interactive while a sidebar read is still pending");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            SlowPage.FileGrid.SelectedItem = SlowPage.Entries.Single(Entry => Entry.Name == "Ready.txt");
            Check(SlowPage.SelectedEntries().Single().Name == "Ready.txt" && !SlowPage.Loading,
                "Files can be selected without waiting for startup sidebar restoration");
            Check(!SlowPage.SyncingTree, "Pending startup reads do not suppress user sidebar navigation events");
            Check(!SlowProbe.PersistWorkspaceNow(), "A partially restored startup is never persisted");
            Check(await SlowPage.NavigateAsync(NextFolder, SyncNavigationTree: false),
                "The user can navigate while startup sidebar reads are pending");
            SidebarRead.TrySetResult();
            await SlowProbe.WorkspaceRestored.WaitAsync(TimeSpan.FromSeconds(10));
            Check(SlowPage.CurrentPath == NextFolder && SlowPage.SelectedEntries().Length == 0
                && SlowProbe.CaptureWorkspace()!.Tabs[0].Settings.LastPath == NextFolder,
                "Late startup completion preserves the user's new folder instead of restoring stale selection or history");
            var Favorite = SlowPage.FavoritesList.Items.OfType<FavoriteLocation>().First();
            await SlowPage.EnsureChildrenAsync(Favorite.Node);
            Favorite.Node.IsExpanded = true;
            var Children = Favorite.Node.Children.ToArray();
            var OriginalLanguage = CDir.Localization.LanguageService.CurrentLanguage;
            try
            {
                SlowPage.ChangeLanguage("ja-JP", Persist: false);
                var Relabeled = SlowPage.FavoritesList.Items.OfType<FavoriteLocation>().First();
                Check(FavoritesReads == 1 && Relabeled.Name == CDir.Localization.LanguageService.Text("FavoriteHome")
                    && Relabeled.Node.Name == Relabeled.Name && ReferenceEquals(Relabeled.Node, Favorite.Node)
                    && Relabeled.Node.IsExpanded && Relabeled.Node.Children.SequenceEqual(Children),
                    "Startup recovery and relabeling reuse one background known-folder read and preserve the loaded shortcut tree");
            }
            finally { SlowPage.ChangeLanguage(OriginalLanguage, Persist: false); }
        }
        finally { SidebarRead.TrySetResult(); SlowProbe.RequestExit(); }
        File.WriteAllText(Path.Combine(SlowFolder, "Previously selected.txt"), "Owned saved selection fixture");
        SlowState.Tabs[0].SelectedPaths = [Path.Combine(SlowFolder, "Previously selected.txt")];
        SidebarRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SlowProbe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: SlowState)
            { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
        SlowPage = SlowProbe.ActiveTab!;
        SlowPage.Roots.Add(new FolderNode("Slow sidebar", SlowFolder) { LoadTask = SidebarRead.Task });
        try
        {
            SlowProbe.Show();
            var Deadline = Environment.TickCount64 + 10000;
            while (!SlowPage.IsInitialContentReady && Environment.TickCount64 < Deadline) await Task.Delay(10);
            Check(SlowPage.IsInitialContentReady, "The second slow-sidebar fixture loads its content");
            SlowPage.RaiseEvent(new System.Windows.Input.KeyEventArgs(this.UnmodifiedSmokeKeyboard,
                PresentationSource.FromVisual(SlowProbe), 0, System.Windows.Input.Key.Down)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
            SlowPage.FileGrid.SelectedItem = SlowPage.Entries.Single(Entry => Entry.Name == "Ready.txt");
            SidebarRead.TrySetResult();
            await SlowProbe.WorkspaceRestored.WaitAsync(TimeSpan.FromSeconds(10));
            Check(SlowPage.SelectedEntries().Select(Entry => Entry.Name).SequenceEqual(["Ready.txt"]),
                "A user's selection in the loaded page survives late saved-workspace restoration");
            SlowPage.ShowEntries(Enumerable.Range(0, 2500).Select(Index => new FileEntry
            {
                Name = "Unique startup measurement " + Index + ".txt",
                FullPath = Path.Combine(SlowFolder, "Measurement " + Index + ".txt"), Size = Index
            }).ToArray());
            var InputServiced = false;
            var Input = Dispatcher.InvokeAsync(() => InputServiced = true, DispatcherPriority.Input);
            await SlowPage.FitVisibleColumnsAsync(SlowPage.NavigationVersion);
            Check(InputServiced, "Automatic width measurement services input before all 2500 rows finish measuring");
            await Input;
        }
        finally { SidebarRead.TrySetResult(); SlowProbe.RequestExit(); }
        var State = new WorkspaceState { Width = 1400, Height = 850, ActiveTab = 11 };
        for (var Index = 0; Index < 12; Index++)
        {
            var Folder = Directory.CreateDirectory(Path.Combine(Root, "Folder " + Index.ToString("00"))).FullName;
            for (var FileIndex = 0; FileIndex < 30; FileIndex++) File.WriteAllText(Path.Combine(Folder, "File " + FileIndex.ToString("00") + ".txt"), "Owned startup fixture");
            State.Tabs.Add(new WorkspaceTabState
            {
                Alias = "Startup " + Index, IsPinned = Index % 4 == 0,
                Settings = new AppSettings { LastPath = Folder, ExitOnClose = true, SidebarTreeLayouts = [] },
                History = [Folder], HistoryTreeKeys = ["folder-tree"], HistoryIndex = 0,
                ColumnWidths = new() { [nameof(FileEntry.Name)] = 270 + Index },
                SelectedPaths = [Path.Combine(Folder, "File 00.txt")]
            });
        }
        State.Tabs[0].Search = "File";
        State.Tabs[0].Descending = true;
        State.Tabs[0].ScrollOffset = 4;
        WorkspacePaneState Leaf(int Start) => new() { Tabs = Enumerable.Range(Start, 4).ToList(), ActiveTab = Start + 3 };
        State.Layout = new WorkspacePaneState { Split = "Horizontal", Ratio = .5, First = Leaf(0),
            Second = new WorkspacePaneState { Split = "Vertical", Ratio = .5, First = Leaf(4), Second = Leaf(8) } };
        DurableJsonStore.Write(SettingsFile, JsonSerializer.Serialize(State.Tabs[0].Settings));
        var Samples = new List<object>();
        MainWindow? Probe = null;
        try
        {
            for (var Trial = 0; Trial < 3; Trial++)
            {
                var Timer = Stopwatch.StartNew();
                double ActiveReady = -1, VisibleReady = -1, LastTick = 0, MaxGap = 0;
                var TabsAtVisibleReady = -1;
                var Ticks = 0;
                var Heartbeat = new DispatcherTimer(DispatcherPriority.Input, this.Dispatcher) { Interval = TimeSpan.FromMilliseconds(5) };
                Heartbeat.Tick += (_, _) =>
                {
                    var Now = Timer.Elapsed.TotalMilliseconds;
                    MaxGap = Math.Max(MaxGap, Now - LastTick); LastTick = Now; Ticks++;
                    if (ActiveReady < 0 && Probe?.ActiveTab is { IsInitialLayoutReady: true } Active
                        && Active.TabPath == State.Tabs[11].Settings.LastPath) ActiveReady = Now;
                    if (VisibleReady < 0 && Probe is { Panes.Count: 3 }
                        && Probe.Panes.All(Pane => Pane.Selected is { IsInitialLayoutReady: true, IsVisible: true }))
                    { VisibleReady = Now; TabsAtVisibleReady = Probe.Tabs.Count; }
                };
                Probe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: State)
                    { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
                var Constructor = Timer.Elapsed.TotalMilliseconds;
                var First = Probe.ActiveTab!;
                Heartbeat.Start();
                try
                {
                    Probe.Show();
                    await First.WaitUntilReadyAsync();
                    var FirstReady = Timer.Elapsed.TotalMilliseconds;
                    if (RequireActiveFirst) Check(First.TabPath == State.Tabs[11].Settings.LastPath,
                        "The first restored content is the last active folder, before other tabs finish loading");
                    await Probe.WorkspaceRestored;
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                    Probe.UpdateLayout();
                    var Complete = Timer.Elapsed.TotalMilliseconds;
                    if (ActiveReady < 0) ActiveReady = Complete;
                    Check(Probe.Tabs.Count == 12 && Probe.Panes.Count == 3 && Probe.ActiveTab == Probe.Tabs[11]
                        && Probe.Tabs.Select(Page => Page.TabAlias).SequenceEqual(State.Tabs.Select(Tab => Tab.Alias)),
                        "Startup restores all twelve tabs in order, three panes and the correct active tab: " + Trial);
                    var VisiblePages = Probe.Panes.Select(Pane => Pane.Selected!).ToArray();
                    Check(VisiblePages.All(Page => Page.IsVisible && Page.IsInitialLayoutReady
                            && Page.SelectedEntries().Any(Entry => Entry.Name == "File 00.txt"))
                        && Probe.Tabs.All(Page => Page.IsTabPinned == State.Tabs[Probe.Tabs.IndexOf(Page)].IsPinned),
                        "Startup preserves split-pane and file selections and all tab pin flags: " + Trial);
                    Check(Probe.Tabs.Except(VisiblePages).All(Page => Page.IsDeferredWorkspaceUnopened && !Page.IsVisible && Page.Entries.Count == 0),
                        "Only the selected tabs in the three panes load their file lists at startup: " + Trial);
                    Check(Probe.PersistWorkspaceNow() && WorkspaceDeltaStore.Read(SettingsFile + ".workspace.json")
                        is { Tabs.Count: 12, ActiveTab: 11 } Checkpoint && Checkpoint.Tabs[0].Search == "File"
                            && Checkpoint.Tabs[0].ScrollOffset == 4 && Checkpoint.Tabs[0].Descending
                            && Checkpoint.Tabs[0].SelectedPaths.SequenceEqual(State.Tabs[0].SelectedPaths),
                        "Saving the workspace preserves unopened tabs and their saved search, sort, scroll and selection: " + Trial);
                    Check(Ticks > 0, "The input dispatcher remains serviced during workspace startup: " + Trial);
                    Check(VisibleReady >= 0 && TabsAtVisibleReady < 12,
                        "All selected panes become visible before the background tab headers finish attaching: " + Trial
                        + $"; visible at {VisibleReady} ms with {TabsAtVisibleReady} tabs");
                    Samples.Add(new { trial = Trial, constructor_ms = Constructor, first_ready_ms = FirstReady,
                        active_ready_ms = ActiveReady, visible_ready_ms = VisibleReady, tabs_at_visible_ready = TabsAtVisibleReady,
                        complete_ms = Complete, input_ticks = Ticks, max_input_gap_ms = MaxGap });
                    if (Trial == 0)
                    {
                        var Deferred = Probe.Tabs[0];
                        Deferred.SetTabAlias("Renamed before opening");
                        Probe.SetTabPinned(Deferred, false);
                        var DeferredFolder = State.Tabs[0].Settings.LastPath!;
                        var PendingSidebar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        Deferred.PageSettings.SidebarTreeLayouts = new()
                        {
                            ["folder-tree"] = new() { ExpandedPaths = [DeferredFolder] }
                        };
                        Deferred.Roots.Add(new FolderNode("Deferred sidebar", DeferredFolder) { LoadTask = PendingSidebar.Task });
                        try
                        {
                            var Captures = Probe.WorkspaceCaptureCount;
                            Probe.SelectTab(Deferred);
                            Check(Probe.ActiveTab == Deferred && Deferred.IsDeferredWorkspaceUnopened
                                && Probe.WorkspaceCaptureCount == Captures,
                                "Selecting an unopened tab updates the active header before loading or capturing a workspace");
                            var FirstSwitch = Stopwatch.StartNew();
                            while (!Deferred.IsHitTestVisible && FirstSwitch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
                            Check(Probe.PresentedTab == Deferred && Deferred.IsVisible && Deferred.IsHitTestVisible
                                && Deferred.HasDeferredWorkspace && !Deferred.IsInitialLayoutReady
                                && Deferred.SearchBox.Text == "File" && Deferred.SortDirection == System.ComponentModel.ListSortDirection.Descending
                                && Deferred.SelectedEntries().SingleOrDefault()?.Name == "File 00.txt",
                                $"The first tab switch shows the restored file view while a sidebar read is blocked ({FirstSwitch.Elapsed.TotalMilliseconds:F0} ms from selection)");
                            var Warm = VisiblePages.Single(Page => ReferenceEquals(Page.Parent, Deferred.Parent));
                            Captures = Probe.WorkspaceCaptureCount;
                            Probe.SelectTab(Warm);
                            Probe.SelectTab(Deferred);
                            Check(Probe.PresentedTab == Deferred && Probe.WorkspaceCaptureCount == Captures,
                                "Switching back to a displayed tab presents it immediately and queues workspace capture");
                            Deferred.FileGrid.SelectedItem = Deferred.Entries.Single(Entry => Entry.Name == "File 01.txt");
                            Check(Probe.CaptureWorkspace()!.Tabs[0].SelectedPaths.Single() == Path.Combine(DeferredFolder, "File 01.txt"),
                                "Workspace capture preserves a new file selection while the deferred sidebar is still restoring");
                            Deferred.FileGrid.SelectedItem = Deferred.Entries.Single(Entry => Entry.Name == "File 00.txt");
                        }
                        finally { PendingSidebar.TrySetResult(); }
                        await Deferred.WaitUntilReadyAsync();
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                        Check(Deferred.IsInitialLayoutReady && !Deferred.HasDeferredWorkspace && Deferred.IsHitTestVisible
                            && Deferred.SearchBox.Text == "File" && Deferred.SortDirection == System.ComponentModel.ListSortDirection.Descending
                            && Deferred.SelectedEntries().Single().Name == "File 00.txt"
                            && Deferred.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name)).Width.Value == 270
                            && Deferred.History.Count == 1 && SamePath(Deferred.History[0], State.Tabs[0].Settings.LastPath!),
                            "Opening a deferred tab restores its file selection, search, history, sort and column width");
                        Check(FindVisualChild<ScrollViewer>(Deferred.ActiveFileControl) is { VerticalOffset: > 0 }
                            && Deferred.TabAlias == "Renamed before opening" && !Deferred.IsTabPinned,
                            "First selection restores the scroll position and preserves header edits made while the tab was unopened");
                    }
                }
                finally { Heartbeat.Stop(); Probe.RequestExit(); Probe = null; }
            }
            var PreloadState = new WorkspaceState
            {
                ActiveTab = 2,
                Tabs = State.Tabs.Skip(4).Take(4)
                    .Select(Tab => JsonSerializer.Deserialize<WorkspaceTabState>(JsonSerializer.Serialize(Tab))!).ToList()
            };
            PreloadState.Tabs[1].ScrollOffset = 6;
            PreloadState.Tabs[3].Search = "File";
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: PreloadState)
                { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            var AllowPreloading = false;
            Probe.TabPreloadWindowActiveForTests = () => AllowPreloading;
            Probe.Show();
            await Probe.WorkspaceRestored;
            var Original = Probe.ActiveTab!;
            var Preloaded = Probe.Tabs[1];
            var Next = Probe.Tabs[3];
            var Far = Probe.Tabs[0];
            var NextReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var AllowNextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Next.BeforeTabPreloadReadForTests = () =>
            {
                NextReadStarted.TrySetResult();
                return AllowNextRead.Task;
            };
            var PreloadFavoritesReads = 0;
            Preloaded.ReadFavoritesForTests = () =>
            {
                Interlocked.Increment(ref PreloadFavoritesReads);
                return CreateQuickAccess(PreloadState.Tabs[1].Settings.LastPath!, "", "", "", "");
            };
            var ReadDeadline = Environment.TickCount64 + 5000;
            while (!Preloaded.HasWorkspaceDirectoryRead && Environment.TickCount64 < ReadDeadline) await Task.Delay(20);
            Check(Preloaded.HasWorkspaceDirectoryRead && Preloaded.IsDeferredWorkspaceUnopened && Next.IsDeferredWorkspaceUnopened,
                "The nearest tab reads its directory in the background without binding a hidden file view");
            var PreloadTime = Stopwatch.StartNew();
            AllowPreloading = true;
            await NextReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(Preloaded.CanPresentTabContent && Preloaded.Visibility == Visibility.Collapsed && Next.IsDeferredWorkspaceUnopened && Far.IsDeferredWorkspaceUnopened
                && Probe.ActiveTab == Original && Probe.PresentedTab == Original && PreloadFavoritesReads == 0,
                $"Neighboring tabs preload before distant tabs, with the first file view ready in {PreloadTime.ElapsedMilliseconds} ms");
            var PreloadedEntries = Preloaded.Entries;
            Probe.SelectTab(Preloaded);
            Check(Probe.PresentedTab == Preloaded && Preloaded.IsHitTestVisible
                && ReferenceEquals(Preloaded.Entries, PreloadedEntries)
                && Preloaded.SelectedEntries().SingleOrDefault()?.Name == "File 00.txt",
                "First selection presents the preloaded listing and saved selection immediately");
            await Preloaded.WaitUntilReadyAsync();
            Check(PreloadFavoritesReads == 1 && Preloaded.IsInitialLayoutReady,
                "Selecting the preloaded tab then restores its sidebar once");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(FindVisualChild<ScrollViewer>(Preloaded.ActiveFileControl) is { VerticalOffset: 6 },
                "A collapsed preloaded tab restores its saved scroll position after presentation");
            Probe.SelectTab(Next);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(Next.IsDeferredWorkspaceUnopened && Probe.PresentedTab == Preloaded,
                "Selecting a tab during its directory pre-read joins that read");
            AllowNextRead.TrySetResult();
            await Next.WaitUntilReadyAsync();
            Check(Probe.PresentedTab == Next && Next.SearchBox.Text == "File"
                && Next.SelectedEntries().SingleOrDefault()?.Name == "File 00.txt",
                "The selected tab presents its saved search and selection after the shared read");
            var PreloadDeadline = Environment.TickCount64 + 10000;
            while (!Far.CanPresentTabContent && Environment.TickCount64 < PreloadDeadline) await Task.Delay(20);
            Check(Far.CanPresentTabContent && !Far.IsVisible && Probe.PresentedTab == Next,
                "Background preparation resumes for remaining tabs after the selected file view is ready");
            Probe.RequestExit(); Probe = null;
            var TerminalState = new WorkspaceState { Width = 1400, Height = 850, ActiveTab = 2,
                Tabs = new[] { State.Tabs[0], State.Tabs[4], State.Tabs[11] }
                    .Select(Tab => JsonSerializer.Deserialize<WorkspaceTabState>(JsonSerializer.Serialize(Tab))!).ToList(),
                Layout = new WorkspacePaneState { Split = "Horizontal", Ratio = .5,
                    First = new WorkspacePaneState { Tabs = [0], ActiveTab = 0 },
                    Second = new WorkspacePaneState { Split = "Vertical", Ratio = .5,
                        First = new WorkspacePaneState { Tabs = [1], ActiveTab = 1 },
                        Second = new WorkspacePaneState { Tabs = [2], ActiveTab = 2 } } } };
            TerminalState.Tabs[0].TerminalVisible = true;
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: TerminalState)
                { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show(); await Probe.WorkspaceRestored;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(Probe.ActiveTab == Probe.Tabs[2] && Probe.Tabs[0].TerminalPanel.Visibility == Visibility.Visible
                && Probe.Tabs[0].TerminalSession is not null,
                "Restoring a terminal in another visible pane does not steal the saved active pane");
            Check(Probe.CaptureWorkspace() is { ActiveTab: 2 } TerminalSaved && TerminalSaved.Tabs[0].TerminalVisible,
                "The restored terminal and active pane are preserved in the next complete snapshot");
            Probe.RequestExit(); Probe = null;
            var BeforeClose = WorkspaceDeltaStore.ReadText(SettingsFile + ".workspace.json");
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true, InitialWorkspace: State)
                { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show(); await Probe.ActiveTab!.WaitUntilReadyAsync();
            Probe.RequestExit(); await Probe.WorkspaceRestored.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!Probe.IsVisible && WorkspaceDeltaStore.ReadText(SettingsFile + ".workspace.json") == BeforeClose,
                "Closing during startup preserves the previous complete workspace instead of saving a partial restoration");
            Probe = null;
            if (AppMain.ScreenshotPath is { } Output)
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Output)!, "WorkspaceStartup.json"), JsonSerializer.Serialize(new
                { release_version = typeof(AppMain).Assembly.GetName().Version?.ToString(3), tabs = 12, panes = 3,
                    active_first = RequireActiveFirst, samples = Samples }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { Probe?.RequestExit(); }
    }
}
