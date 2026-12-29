using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Localization;
using CDir.Models;
using CDir.Services;
using CDir.UI.Dialogs;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunVersionControlSmokeChecksAsync(List<string> Passed)
    {
        var GitTool = VersionControlService.FindExecutable("git");
        var SvnTool = VersionControlService.FindExecutable("svn");
        var SvnAdmin = VersionControlService.FindExecutable("svnadmin");
        if (GitTool is null || SvnTool is null || SvnAdmin is null) return;
        await this.RunSearchVersionBadgesSmokeAsync(Passed, GitTool, SvnTool, SvnAdmin);
        var InitialPath = this.CurrentPath;
        var InitialSearch = this.SearchBox.Text;
        var InitialCategories = this.CustomCategories.ToArray();
        var InitialOrder = this.SidebarSections.Select(this.SidebarSectionKey).ToArray();
        var InitialFavoritesExpanded = this.FavoritesSection.IsExpanded;
        var InitialTreeExpanded = this.DirectoryTreeSection.IsExpanded;
        var InitialScroll = this.SidebarScroll.VerticalOffset;
        var FixtureId = Guid.NewGuid().ToString("N");
        var Fixture = System.IO.Path.Combine(AppMain.SmokeRoot!, "CDirVcsUI" + FixtureId);
        Directory.CreateDirectory(Fixture);
        var Marker = System.IO.Path.Combine(Fixture, ".CDirVcsOwner");
        File.WriteAllText(Marker, FixtureId);
        var Hooks = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "EmptyHooks")).FullName;
        // Fixture commands and refreshes run at idle priority on the shared desktop.
        var FixtureTimeout = TimeSpan.FromMinutes(2);

        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Version-control UI smoke test failed: " + Name);
            Passed.Add(Name);
        }
        async Task Command(string Tool, string Path, params string[] Arguments)
        {
            var Info = new ProcessStartInfo(Tool) { WorkingDirectory = Path, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (var Key in Info.Environment.Keys.Where(Key => Key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) Info.Environment.Remove(Key);
            foreach (var Argument in Arguments) Info.ArgumentList.Add(Argument);
            using var Process = System.Diagnostics.Process.Start(Info) ?? throw new InvalidOperationException("Cannot launch VCS fixture command");
            var Output = Process.StandardOutput.ReadToEndAsync(); var Errors = Process.StandardError.ReadToEndAsync();
            using var Timeout = new CancellationTokenSource(FixtureTimeout);
            try { await Process.WaitForExitAsync(Timeout.Token); }
            catch (OperationCanceledException)
            {
                Process.Kill(true);
                await Process.WaitForExitAsync();
                throw new TimeoutException($"VCS fixture command timed out: {Tool} {string.Join(' ', Arguments)}");
            }
            await Task.WhenAll(Output, Errors);
            if (Process.ExitCode != 0) throw new InvalidOperationException("VCS fixture command failed: " + Errors.Result + Output.Result);
        }
        Task Git(string Path, params string[] Arguments) => Command(GitTool, Path,
            ["-c", "user.name=CDirTests", "-c", "user.email=cdir@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=" + Hooks, .. Arguments]);
        Task Svn(string Path, params string[] Arguments) => Command(SvnTool, Path,
            [.. Arguments, "--non-interactive", "--no-auth-cache", "--config-dir", System.IO.Path.Combine(Fixture, "SvnConfig")]);
        FileEntry Entry(string Name) => this.Entries.Single(Entry => Entry.Name == Name);
        FolderNode TreeNode(string Path) => this.AllVersionNodes().First(Node => SamePath(Node.FullPath, Path));
        async Task WaitUntil(Func<bool> Condition)
        {
            var End = Environment.TickCount64 + (long)FixtureTimeout.TotalMilliseconds;
            while (!Condition())
            {
                if (Environment.TickCount64 > End) throw new TimeoutException("VCS UI refresh timed out: " + string.Join("; ", this.Entries.Select(Entry => Entry.Name + "=" + Entry.VersionStatus.Description)));
                await Task.Delay(50);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            }
        }
        async Task CheckBadgesAfterFiltering(string Provider, string FileName)
        {
            var PreviousMode = this.Settings.FileView;
            var PreviousSize = this.Settings.FileViewIconSize;
            async Task Settle()
            {
                this.UpdateLayout();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                this.UpdateLayout();
            }
            try
            {
                foreach (var Mode in new[] { FileViewMode.Details, FileViewMode.LargeIcons, FileViewMode.List, FileViewMode.Tiles })
                {
                    this.ApplyRememberedFolderView(Mode, 48);
                    await this.RefreshCurrentFolderAsync(false);
                    await WaitUntil(() => this.VersionCancellation is null && !this.VersionDebounce.IsEnabled && !this.VersionRefreshPending);
                    var Expected = this.Entries.ToDictionary(Item => Item.FullPath, Item => Item.VersionStatus, StringComparer.OrdinalIgnoreCase);
                    Check(Expected.Values.All(Status => Status.Provider == Provider && Status.State != VersionState.None),
                        $"{Provider} {Mode} starts with verified file and folder badges after a passive refresh");
                    var Commands = this.VersionControl.NativeCommandCount;
                    // A cancelled search replaces the visible rows with FolderEntries,
                    // which were freshly read by the preceding filesystem refresh.
                    this.SearchBox.Text = "__owned_no_matching_badge_fixture__";
                    this.SearchBox.Clear();
                    Check(this.Entries.All(Item => Expected[Item.FullPath] == Item.VersionStatus),
                        $"{Provider} {Mode} preserves every verified badge immediately when a filter is cleared");
                    await Settle();
                    foreach (var Name in new[] { FileName, "Child" })
                    {
                        var Item = Entry(Name);
                        this.RevealFile(Item);
                        await Settle();
                        var Container = this.ActiveFileItems.ItemContainerGenerator.ContainerFromItem(Item);
                        var Badge = Container is null ? null : FindVisualChild<ShellIcon>(Container);
                        Check(Badge?.VersionStatus == Expected[Item.FullPath]
                            && Badge.ToolTip?.ToString()?.Contains(Item.VersionStatus.Description, StringComparison.Ordinal) == true,
                            $"{Provider} {Mode} binds the restored status and tooltip to the realized main-panel icon: {Name}");
                    }
                    Check(this.VersionControl.NativeCommandCount == Commands,
                        $"{Provider} {Mode} restores cached badges without additional native status commands");
                    this.CaptureVersionControlPreview($"VersionControlFilter-{Provider}-{Mode}.png");
                }
            }
            finally { this.ApplyRememberedFolderView(PreviousMode, PreviousSize); }
        }
        try
        {
            var GitPath = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "GitWorkingCopy")).FullName;
            var ChildPath = Directory.CreateDirectory(System.IO.Path.Combine(GitPath, "Child")).FullName;
            File.WriteAllText(System.IO.Path.Combine(GitPath, "Clean.txt"), "clean\n");
            File.WriteAllText(System.IO.Path.Combine(GitPath, "Modified.txt"), "initial\n");
            File.WriteAllText(System.IO.Path.Combine(ChildPath, "Deep.txt"), "initial\n");
            await Git(GitPath, "-c", "init.templateDir=", "init", "-q"); await Git(GitPath, "add", "."); await Git(GitPath, "commit", "-qm", "Initial fixture");
            File.AppendAllText(System.IO.Path.Combine(GitPath, "Modified.txt"), "change\n");
            if (!await this.NavigateAsync(GitPath)) throw new InvalidOperationException("Cannot open Git UI fixture");
            Check(this.FavoritesList.Items.Cast<FavoriteLocation>().Any(Favorite => Favorite.IsVirtual)
                && this.VisibleVersionNodes().All(Node => !ShellLocations.IsVirtual(Node.FullPath) && AppMain.IsInsideSmokeScope(Node.FullPath)),
                "Virtual quick-access locations stay visible without entering filesystem version-control queries");
            await WaitUntil(() => Entry("Clean.txt").VersionStatus.State == VersionState.Clean && Entry("Modified.txt").VersionStatus.State == VersionState.Modified);
            Check(TreeNode(GitPath).VersionStatus is { State: VersionState.Modified, ContainsChanges: true }
                && Entry("Child").VersionStatus.State == VersionState.Clean,
                "Git list and directory tree distinguish changed files clean siblings and aggregate directory changes");
            await CheckBadgesAfterFiltering("Git", "Modified.txt");

            // Start measuring once pending fixture-creation refreshes have completed.
            await WaitUntil(() => this.VersionCancellation is null && !this.VersionDebounce.IsEnabled && !this.VersionRefreshPending
                && Volatile.Read(ref this.VersionInvalidationQueued) == 0);
            var IdleCommands = this.VersionControl.NativeCommandCount;
            var IdleReads = this.VersionReadCount;
            var LockNoise = System.IO.Path.Combine(GitPath, ".git", "index.lock");
            File.WriteAllText(LockNoise, "owned transient lock noise");
            File.Delete(LockNoise);
            await Task.Delay(3300);
            await this.RefreshVersionStatusesAsync();
            Check(this.VersionReadCount == IdleReads,
                "Unchanged viewport refreshes reuse displayed snapshots without repository discovery or SVN merging");
            Check(this.VersionControl.NativeCommandCount == IdleCommands,
                $"unchanged repositories and transient Git locks do not poll and display refreshes reuse the verified snapshot (commands: {IdleCommands} -> {this.VersionControl.NativeCommandCount})");
            var BadgeChanges = 0;
            var Observed = Entry("Modified.txt");
            System.ComponentModel.PropertyChangedEventHandler BadgeChanged = (_, E) => { if (E.PropertyName == nameof(FileEntry.VersionStatus)) BadgeChanges++; };
            Observed.PropertyChanged += BadgeChanged;
            try
            {
                await Git(GitPath, "status", "--porcelain");
                await Git(GitPath, "log", "-1", "--oneline");
                await Git(GitPath, "diff", "--name-only");
                await Task.Delay(500);
                await WaitUntil(() => this.VersionCancellation is null && !this.VersionDebounce.IsEnabled);
                Check(BadgeChanges == 0, "Read-only Git status log and diff preserve verified badges without pending flashes");
                var BeforeTouch = this.VersionControl.NativeCommandCount;
                File.SetLastWriteTimeUtc(System.IO.Path.Combine(GitPath, ".git", "index"), DateTime.UtcNow.AddSeconds(1));
                await Task.Delay(500);
                Check(this.VersionControl.NativeCommandCount == BeforeTouch && BadgeChanges == 0,
                    "Metadata timestamp notifications with identical content do not query Git or redraw badges");
                IdleCommands = this.VersionControl.NativeCommandCount;
            }
            finally { Observed.PropertyChanged -= BadgeChanged; }
            await this.NavigateAsync(ChildPath);
            await this.RefreshVersionStatusesAsync();
            await this.NavigateAsync(GitPath);
            await this.RefreshVersionStatusesAsync();
            await WaitUntil(() => this.VersionCancellation is null && Entry("Clean.txt").VersionStatus.State == VersionState.Clean);
            Check(this.VersionControl.NativeCommandCount == IdleCommands,
                "navigation inside the same repository does not start additional Git commands");

            var Modified = Entry("Modified.txt");
            this.FileGrid.ScrollIntoView(Modified); this.FileGrid.UpdateLayout();
            var Row = this.FileGrid.ItemContainerGenerator.ContainerFromItem(Modified) as DataGridRow;
            var Icon = Row is null ? null : FindVisualChild<ShellIcon>(Row);
            Check(Icon?.VersionStatus.State == VersionState.Modified && Icon.ToolTip?.ToString()?.Contains(Modified.VersionStatus.Description, StringComparison.Ordinal) == true,
                "file icon badges bind to verified status and expose a localized status tooltip");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            RenderTargetBitmap CaptureBadge()
            {
                // RenderTargetBitmap includes the layout offset reserved for the color mark.
                var Offset = VisualTreeHelper.GetOffset(Icon!);
                var Bitmap = new RenderTargetBitmap((int)Math.Ceiling(Offset.X + Icon!.ActualWidth),
                    (int)Math.Ceiling(Offset.Y + Icon.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                Bitmap.Render(Icon);
                return Bitmap;
            }
            var Decorated = CaptureBadge();
            var Status = Icon!.VersionStatus;
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, VersionStatus.None);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var Plain = CaptureBadge();
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, Status);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(!IconPixelsEqual(Plain, Decorated), "verified status badges render separately from the base Shell bitmap");
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, new VersionStatus(VersionState.Unknown, "Git"));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var PendingGit = CaptureBadge();
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, new VersionStatus(VersionState.Unknown, "SVN"));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var PendingSvn = CaptureBadge();
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, new VersionStatus(VersionState.Unknown, "Git", Error: "Owned query failure"));
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var FailedIcon = CaptureBadge();
            Check(IconPixelsEqual(PendingGit, PendingSvn) && !IconPixelsEqual(PendingGit, FailedIcon) && !IconPixelsEqual(PendingGit, Plain),
                "Git and SVN pending badges draw the same lower-right three dots and remain distinct from query failures and undecorated icons");
            Icon.SetCurrentValue(ShellIcon.VersionStatusProperty, Status);

            File.AppendAllText(System.IO.Path.Combine(ChildPath, "Deep.txt"), "deep change\n");
            await WaitUntil(() => Entry("Child").VersionStatus.State == VersionState.Modified);
            Check(Entry("Clean.txt").VersionStatus.State == VersionState.Clean, "repository watcher refreshes deep changes without marking clean siblings dirty");
            this.CaptureVersionControlPreview("VersionControlGit.png");
            await Git(GitPath, "restore", "--", ".");
            await WaitUntil(() => Entry("Modified.txt").VersionStatus.State == VersionState.Clean && Entry("Child").VersionStatus.State == VersionState.Clean);
            Check(TreeNode(GitPath).VersionStatus.State == VersionState.Clean, "Git restore automatically clears list and directory tree dirty badges");
            File.AppendAllText(System.IO.Path.Combine(GitPath, "Modified.txt"), "to commit\n");
            await WaitUntil(() => Entry("Modified.txt").VersionStatus.State == VersionState.Modified);
            await Git(GitPath, "add", "."); await Git(GitPath, "commit", "-qm", "Commit fixture change");
            await WaitUntil(() => Entry("Modified.txt").VersionStatus.State == VersionState.Clean && TreeNode(GitPath).VersionStatus.State == VersionState.Clean);
            Check(true, "Git metadata changes after staging and commit trigger a fresh clean snapshot");

            var PairedTrunk = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "PairedTrunk")).FullName;
            var OtherPair = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "OtherPair")).FullName;
            var OtherPartner = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "OtherPartner")).FullName;
            await Git(GitPath, "config", "core.autocrlf", "true");
            await Git(PairedTrunk, "clone", "-q", "-c", "core.autocrlf=true", "--", GitPath, ".");
            var SourceFile = System.IO.Path.Combine(GitPath, "Modified.txt");
            var TargetFile = System.IO.Path.Combine(PairedTrunk, "Modified.txt");
            var SelectedFile = Entry("Modified.txt");
            Check(this.GetPairedBatches([SelectedFile]).Length == 0, "A file outside any pair has no integration command");
            Check(this.GetPairedBatches([], UseCurrentDirectory: true).Length == 0, "An unpaired folder background has no paired commands");
            await this.RunPreferencesSmokeChecksAsync(Passed, InspectShortcuts: Dialog =>
            {
                Dialog.Categories.SelectedItem = Dialog.RepositoryPairsCategory;
                Check(Dialog.RepositoryPairList.IsVisible && Dialog.RepositoryPairsCategory.Content?.ToString() == LanguageService.Text("RepositoryPairsCategory"),
                    "Preferences exposes a standalone localized repository pairs category");
                void EnterPair(string First, string Second)
                {
                    Dialog.NewRepositoryPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dialog.FirstPairFolder.Text = First;
                    Dialog.SecondPairFolder.Text = Second;
                }
                void AddPair(string First, string Second)
                {
                    EnterPair(First, Second);
                    Dialog.SaveRepositoryPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                AddPair(GitPath, PairedTrunk);
                foreach (var (First, Second) in new[] { (GitPath, OtherPair), (OtherPair, PairedTrunk + "\\") })
                {
                    EnterPair(First, Second);
                    var ListedExisting = false;
                    var Observe = Dispatcher.InvokeAsync(() =>
                    {
                        var Conflict = Dialog.OwnedWindows.OfType<RepositoryPairConflictDialog>().SingleOrDefault();
                        if (Conflict is null) return;
                        var Existing = FindVisualChild<TextBox>(Conflict)?.Text ?? "";
                        ListedExisting = Existing.Contains(GitPath) && Existing.Contains(PairedTrunk);
                        Conflict.CloseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }, DispatcherPriority.ContextIdle);
                    Dialog.SaveRepositoryPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(Observe.Task.IsCompletedSuccessfully && ListedExisting && Dialog.RepositoryPairList.Items.Count == 1,
                        "Reusing either directory in a different pair displays the existing pair and leaves configuration intact");
                }
                AddPair(OtherPair, OtherPartner);
                var Saved = this.CaptureSaveSettings().RepositoryPairs;
                var Cloned = this.ClonePageSettings().RepositoryPairs;
                Check(Saved is { Count: 2 } && Cloned is { Count: 2 }
                    && Saved.SequenceEqual(Cloned) && this.GetPairedBatches([SelectedFile]).Length == 1,
                    "Saving two independent pairs persists them through settings capture and cloning");
                Dialog.RemoveRepositoryPair.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Dialog.RepositoryPairList.Items.Count == 1 && this.GetPairedBatches([SelectedFile]).Single().Files.Single().Target == TargetFile,
                    "Removing a pair leaves the other destination available");
                return Task.CompletedTask;
            });
            try
            {
                var OtherSource = System.IO.Path.Combine(GitPath, "Clean.txt");
                var OtherTarget = System.IO.Path.Combine(PairedTrunk, "Clean.txt");
                var OriginalOther = File.ReadAllText(OtherTarget);
                var Batches = this.GetPairedBatches([SelectedFile, Entry("Clean.txt")]);
                var Batch = Batches.Single().Files;
                using var Menu = new ShellContextMenu(new WindowInteropHelper(this.HostWindow).Handle, GitPath, [SourceFile, OtherSource]);
                var Commands = Menu.AddPairedFileCommands(Batches.Select(Option => Option.Label).ToArray(), GetPairedFolders(Batches).Select(Folder => Folder.Path).ToArray());
                var MenuEntries = Menu.ReadEntries();
                Check(Batch.Select(File => File.Target).SequenceEqual([TargetFile, OtherTarget])
                    && MenuEntries.Take(2).Select(Entry => Entry.Text).SequenceEqual(
                        [LanguageService.Text("PairOpenFolder"), LanguageService.Text("PairIntegrate")])
                    && Commands.GetValueOrDefault(MenuEntries[0].Id) == (0, ShellContextMenu.PairedAction.OpenFolder)
                    && Commands.GetValueOrDefault(MenuEntries[1].Id) == (0, ShellContextMenu.PairedAction.Integrate),
                    "The native multi-file menu starts with paired navigation, then integration for the selected files");
                var NestedFile = new FileEntry { Name = "Deep.txt", FullPath = System.IO.Path.Combine(ChildPath, "Deep.txt") };
                var Destination = GetPairedFolders(this.GetPairedBatches([NestedFile])).Single();
                var ExpectedChild = System.IO.Path.Combine(PairedTrunk, "Child");
                var BackgroundBatches = this.GetPairedBatches([], UseCurrentDirectory: true);
                var BackgroundFolder = GetPairedFolders(BackgroundBatches).Single();
                var BackgroundTransfer = BackgroundBatches.Single().Files.Single();
                using var BackgroundMenu = new ShellContextMenu(new WindowInteropHelper(this.HostWindow).Handle, GitPath, []);
                var BackgroundCommands = BackgroundMenu.AddPairedFileCommands([BackgroundBatches.Single().Label], [BackgroundFolder.Path]);
                var BackgroundEntries = BackgroundMenu.ReadEntries();
                Check(SamePath(BackgroundFolder.Path, PairedTrunk) && SamePath(BackgroundTransfer.Source, GitPath)
                    && SamePath(BackgroundTransfer.Target, PairedTrunk) && BackgroundTransfer.IsDirectory
                    && BackgroundEntries.Take(2).Select(Item => Item.Text).SequenceEqual(
                        [LanguageService.Text("PairOpenFolder"), LanguageService.Text("PairIntegrate")])
                    && BackgroundCommands.GetValueOrDefault(BackgroundEntries[0].Id).Action == ShellContextMenu.PairedAction.OpenFolder
                    && BackgroundCommands.GetValueOrDefault(BackgroundEntries[1].Id).Action == ShellContextMenu.PairedAction.Integrate,
                    "The paired root background menu starts with navigation, then recursive integration");
                var FolderBatches = this.GetPairedBatches([Entry("Child")]);
                var FolderDestination = GetPairedFolders(FolderBatches).Single();
                Check(FolderDestination == (Destination with { FileToSelect = null }) && FolderBatches.Single().Files.Single().IsDirectory,
                    "A selected folder opens its counterpart directly and offers recursive integration");
                for (var Index = 0; Index < 120; Index++)
                    File.WriteAllText(System.IO.Path.Combine(ExpectedChild, $"{Index:D3} Scroll fixture.txt"), "");
                var TabCount = this.HostWindow.Tabs.Count;
                ExplorerTab? DestinationTab = null;
                ExplorerTab? RootTab = null;
                try
                {
                    await this.NavigateAsync(ChildPath);
                    var NestedBackground = GetPairedFolders(this.GetPairedBatches([], UseCurrentDirectory: true)).Single();
                    Check(NestedBackground == FolderDestination, "A paired subfolder background maps to the corresponding subfolder");
                    await this.OpenPairedFolderAsync(Destination);
                    DestinationTab = this.HostWindow.ActiveTab!;
                    await DestinationTab.WaitUntilReadyAsync();
                    Check(this.HostWindow.Tabs.Count == TabCount + 1 && SamePath(DestinationTab.TabPath, ExpectedChild),
                        "The first navigation opens the corresponding relative folder in a new tab");
                    DestinationTab.UpdateLayout();
                    Check(DestinationTab.SelectedEntries().SingleOrDefault()?.FullPath == Destination.FileToSelect
                        && FindVisualChild<ScrollViewer>(DestinationTab.ActiveFileControl)?.VerticalOffset > 0,
                        "File navigation selects the counterpart and scrolls an off-screen row into view");
                    var Highlight = DestinationTab.PairedFolderHighlight;
                    this.CheckPairedFolderHighlight(DestinationTab, Check);
                    Check(await DestinationTab.NavigateAsync(PairedTrunk), "The paired tab can browse within the configured root");
                    this.HostWindow.SelectTab(this);
                    await this.OpenPairedFolderAsync(Destination);
                    Check(this.HostWindow.Tabs.Count == TabCount + 1 && ReferenceEquals(this.HostWindow.ActiveTab, DestinationTab)
                        && SamePath(DestinationTab.TabPath, ExpectedChild), "A tab already at the paired root is reused for navigation into the corresponding child");
                    Check(Highlight.IsVisible, "Paired navigation also highlights the folder view when it reuses a tab");
                    RootTab = this.HostWindow.AddTab(InitialPath: PairedTrunk);
                    await RootTab.WaitUntilReadyAsync();
                    DestinationTab.SetTabPinned(true);
                    await this.OpenPairedFolderAsync(Destination);
                    Check(this.HostWindow.Tabs.Count == TabCount + 2 && ReferenceEquals(this.HostWindow.ActiveTab, RootTab)
                        && SamePath(RootTab.TabPath, ExpectedChild),
                        "The displayed ordinary tab wins over a pinned tab already at the exact destination");
                    this.HostWindow.SelectTab(DestinationTab);
                    Check(await DestinationTab.NavigateAsync(PairedTrunk), "The pinned tab can browse back to the paired root");
                    this.HostWindow.SelectTab(this);
                    await this.OpenPairedFolderAsync(Destination);
                    Check(ReferenceEquals(this.HostWindow.ActiveTab, DestinationTab) && SamePath(DestinationTab.TabPath, ExpectedChild),
                        "A background pinned tab wins over an ordinary exact match when no matching tab is displayed");

                    var Host = this.HostWindow;
                    var Pane = Host.ActivePane;
                    var Body = Pane.Selected!.SplitDropBounds(Pane);
                    var Payload = new MainWindow.TabDragPayload(Host, RootTab);
                    var Drag = new DataObject();
                    Drag.SetData(MainWindow.TabDragFormat, Payload);
                    Host.ActiveTabDrag = Payload;
                    try
                    {
                        Check(Host.CompleteSplitDrop(Drag, Pane, new Point(Pane.ActualWidth / 2, Body.Bottom - 2)),
                            "The ordinary paired tab can be displayed in a separate pane");
                    }
                    finally { Host.ActiveTabDrag = null; }
                    Host.SelectTab(this);
                    await this.OpenPairedFolderAsync(new(PairedTrunk, PairedTrunk));
                    Check(ReferenceEquals(Host.ActiveTab, RootTab) && SamePath(RootTab.TabPath, PairedTrunk),
                        "The displayed tab in another pane wins over a background pinned tab");
                    this.CheckPairedFolderHighlight(RootTab, Check, Capture: true);
                    Check(this.IsVisible && this.PairedFolderHighlight.Visibility == Visibility.Collapsed
                        && Highlight.Visibility == Visibility.Collapsed,
                        "Opening a paired folder in a split view highlights only the destination tab");

                    this.HostWindow.CloseTab(RootTab);
                    RootTab = null;
                    DestinationTab.SetTabPinned(false);
                    this.HostWindow.SelectTab(this);
                    await this.OpenPairedFolderAsync(new(PairedTrunk, PairedTrunk));
                    Check(ReferenceEquals(this.HostWindow.ActiveTab, DestinationTab) && SamePath(DestinationTab.TabPath, PairedTrunk),
                        "A tab already inside the pair is reused when opening the paired root");
                    var Blink = Stopwatch.StartNew();
                    Check(Highlight.IsVisible && Highlight.Opacity == 1, "The folder view highlight starts at full opacity");
                    await WaitUntil(() => Highlight.Opacity == 0);
                    Check(Blink.ElapsedMilliseconds >= 400, "The first pulse turns off after about half a second");
                    await WaitUntil(() => Highlight.Opacity == 1);
                    Check(Blink.ElapsedMilliseconds >= 900, "The second pulse appears after about one second");
                    await WaitUntil(() => Highlight.Opacity == 0);
                    Check(Blink.ElapsedMilliseconds >= 1400, "The second pulse turns off after about one and a half seconds");
                    await WaitUntil(() => Highlight.Visibility == Visibility.Collapsed);
                    Check(Blink.ElapsedMilliseconds is >= 1900 and < 3000, "The folder view highlight ends after about two seconds");
                    await this.OpenPairedFolderAsync(new(PairedTrunk, System.IO.Path.Combine(PairedTrunk, "Missing")));
                    Check(this.HostWindow.Tabs.Count == TabCount + 1 && SamePath(DestinationTab.TabPath, PairedTrunk) && !Highlight.IsVisible,
                        "The highlight clears automatically and an absent counterpart does not activate it");
                }
                finally
                {
                    if (RootTab is not null) this.HostWindow.CloseTab(RootTab);
                    if (DestinationTab is not null && !ReferenceEquals(DestinationTab, this)) this.HostWindow.CloseTab(DestinationTab);
                    this.HostWindow.SelectTab(this);
                    await this.NavigateAsync(GitPath);
                }
                File.AppendAllText(SourceFile, "from branch\n");
                File.AppendAllText(OtherSource, "second file from branch\n");
                File.AppendAllText(TargetFile, "target edit\n");
                var OriginalTarget = File.ReadAllText(TargetFile);

                async Task RunPairedAsync(IReadOnlyList<PairedFileIntegration.Transfer> Files, bool Confirm, bool? Force = null,
                    bool CheckLongPaths = false)
                {
                    var ConfirmedDialog = false;
                    var PairedRows = false;
                    var LongPathsScroll = false;
                    var CanResize = false;
                    var Answer = Dispatcher.InvokeAsync(() =>
                    {
                        var Dialog = this.HostWindow.OwnedWindows.OfType<PairedIntegrationConfirmDialog>().SingleOrDefault();
                        if (Dialog is null) return;
                        ConfirmedDialog = Dialog.IsVisible && Dialog.CancelButton.IsDefault;
                        var Paths = FindVisualChild<DataGrid>(Dialog);
                        PairedRows = Paths is { IsReadOnly: true } && Paths.Columns.Count == 3
                            && Equals(Paths.Columns[0].Header, LanguageService.Text("PairSourcePath"))
                            && Equals(Paths.Columns[2].Header, LanguageService.Text("PairDestinationPath"))
                            && Paths.Items.Cast<PairedFileIntegration.Transfer>().SequenceEqual(Files)
                            && Files.All(File =>
                                Paths.Columns[0].GetCellContent(File) is ScrollViewer { Content: TextBlock { TextWrapping: TextWrapping.NoWrap } Source }
                                && Source.Text == File.Source
                                && Paths.Columns[1].GetCellContent(File) is TextBlock { Text: "=>" }
                                && Paths.Columns[2].GetCellContent(File) is ScrollViewer { Content: TextBlock { TextWrapping: TextWrapping.NoWrap } Target }
                                && Target.Text == File.Target);
                        if (CheckLongPaths && Paths is not null && FindVisualChild<ScrollViewer>(Paths) is { } TableScroll)
                        {
                            var Source = Paths.Columns[0].GetCellContent(Files[0]) as ScrollViewer;
                            var Destination = Paths.Columns[2].GetCellContent(Files[0]) as ScrollViewer;
                            Source?.ScrollToRightEnd();
                            Destination?.ScrollToRightEnd();
                            Paths.UpdateLayout();
                            LongPathsScroll = TableScroll.ScrollableWidth == 0
                                && AtRightEnd(Source) && AtRightEnd(Destination);
                            Source?.ScrollToLeftEnd();
                            Destination?.ScrollToLeftEnd();
                            var OriginalWidth = Paths.ActualWidth;
                            var OriginalHeight = Paths.ActualHeight;
                            var OriginalSourceWidth = Paths.Columns[0].ActualWidth;
                            var OriginalTargetWidth = Paths.Columns[2].ActualWidth;
                            Dialog.Width = Dialog.MinWidth;
                            Dialog.Height = Math.Min(Dialog.MaxHeight, Dialog.ActualHeight + 160);
                            // The DataGrid redistributes star column widths in a queued layout pass.
                            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                            CanResize = Dialog.ResizeMode == ResizeMode.CanResize && Dialog.SizeToContent == SizeToContent.Manual
                                && Paths.ActualWidth < OriginalWidth && Paths.ActualHeight > OriginalHeight
                                && Paths.Columns[0].ActualWidth < OriginalSourceWidth && Paths.Columns[2].ActualWidth < OriginalTargetWidth;
                            Dialog.Width = Math.Min(Dialog.MaxWidth, 1040);
                            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                            this.CaptureVersionControlPreview("PairedIntegrationConfirm.png", Dialog);
                        }
                        (Confirm ? Dialog.ConfirmButton : Dialog.CancelButton).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }, DispatcherPriority.ContextIdle);
                    var Operation = this.IntegratePairedFilesAsync(Files);
                    await Answer.Task;
                    Check(PairedRows, "Each integration row displays its source, => and destination in separate columns");
                    if (CheckLongPaths)
                    {
                        Check(LongPathsScroll, "Long integration paths can scroll horizontally to the end");
                        Check(CanResize, "The integration dialog can resize in both directions and its table follows the window");
                    }
                    Check(ConfirmedDialog, "Paired integration asks for confirmation with cancel as the default");
                    if (Force is { } Choice)
                    {
                        await WaitUntil(() => this.HostWindow.OwnedWindows.OfType<PairedFileConflictDialog>().Any() || Operation.IsCompleted);
                        var Conflict = this.HostWindow.OwnedWindows.OfType<PairedFileConflictDialog>().SingleOrDefault();
                        Check(Conflict is { IsVisible: true } && Conflict.ForceButton.IsVisible && Conflict.CancelButton.IsVisible,
                            "An owned conflict dialog offers force copy and cancel");
                        (Choice ? Conflict!.ForceButton : Conflict!.CancelButton).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    await Operation;
                }
                static bool AtRightEnd(ScrollViewer? Scroll) =>
                    Scroll is { ScrollableWidth: > 0 } && Scroll.HorizontalOffset == Scroll.ScrollableWidth;

                var LongFolder = @"UnrealEngineProject\Engine\Source\Runtime\Renderer\Private\PostProcess";
                await RunPairedAsync(Batch.Select(File => new PairedFileIntegration.Transfer(
                    System.IO.Path.Combine(System.IO.Path.GetDirectoryName(File.Source)!, LongFolder, System.IO.Path.GetFileName(File.Source)),
                    System.IO.Path.Combine(System.IO.Path.GetDirectoryName(File.Target)!, LongFolder, System.IO.Path.GetFileName(File.Target))))
                    .ToArray(), Confirm: false, CheckLongPaths: true);
                await RunPairedAsync(Batch, Confirm: false);
                Check(File.ReadAllText(TargetFile) == OriginalTarget && File.ReadAllText(OtherTarget) == OriginalOther
                    && this.HostWindow.LastPairedIntegration is null, "Cancelling confirmation does not modify either target");
                await RunPairedAsync(Batch, Confirm: true, Force: false);
                Check(File.ReadAllText(TargetFile) == OriginalTarget && File.ReadAllText(OtherTarget) == OriginalOther,
                    "Cancelling a conflict leaves the entire selection unchanged");
                await RunPairedAsync(Batch, Confirm: true, Force: true);
                Check(File.ReadAllBytes(TargetFile).SequenceEqual(File.ReadAllBytes(SourceFile))
                    && File.ReadAllBytes(OtherTarget).SequenceEqual(File.ReadAllBytes(OtherSource)),
                    "The force button applies all selected files, including the conflicting file");
                Check(this.HostWindow.LastPairedIntegration?.Count == 2, "Both files are recorded as one undoable integration");
                using var UndoMenu = new ShellContextMenu(new WindowInteropHelper(this.HostWindow).Handle, GitPath, [ChildPath]);
                var UndoCommands = UndoMenu.AddPairedFileCommands([PairedTrunk], [ExpectedChild], CanUndo: true);
                var FolderEntries = UndoMenu.ReadEntries().Take(3).ToArray();
                Check(FolderEntries.Select(Entry => Entry.Text).SequenceEqual(
                        [LanguageService.Text("PairOpenFolder"), LanguageService.Text("PairIntegrate"), LanguageService.Text("PairUndo")])
                    && UndoCommands.GetValueOrDefault(FolderEntries[2].Id).Action == ShellContextMenu.PairedAction.Undo,
                    "The paired folder context menu starts with navigation, integration, and batch undo in that order");
                await this.UndoPairedFilesAsync(this.HostWindow.LastPairedIntegration!);
                Check(File.ReadAllText(TargetFile) == OriginalTarget && File.ReadAllText(OtherTarget) == OriginalOther,
                    "Paired context undo restores both destination files together");

                var DeepTarget = System.IO.Path.Combine(ExpectedChild, "Deep.txt");
                var DeepOriginal = File.ReadAllBytes(DeepTarget);
                var NewSourceDirectory = Directory.CreateDirectory(System.IO.Path.Combine(ChildPath, "NewFolder"));
                var NewSourceFile = System.IO.Path.Combine(NewSourceDirectory.FullName, "New.txt");
                var NewTargetFile = System.IO.Path.Combine(ExpectedChild, "NewFolder", "New.txt");
                var IgnoredFile = System.IO.Path.Combine(ChildPath, "Excluded.tmp");
                var GitInfo = Directory.CreateDirectory(System.IO.Path.Combine(GitPath, ".git", "info"));
                File.AppendAllText(System.IO.Path.Combine(GitInfo.FullName, "exclude"), "\n/Child/Excluded.tmp\n");
                File.WriteAllText(IgnoredFile, "ignored");
                var IgnoredCounterpart = Directory.CreateDirectory(System.IO.Path.Combine(ExpectedChild, "Excluded.tmp")).FullName;
                File.WriteAllText(NewSourceFile, "nested addition");
                File.AppendAllText(DeepTarget, "destination only edit");
                try
                {
                    await this.NavigateAsync(ChildPath);
                    var BackgroundSelection = this.GetPairedBatches([], UseCurrentDirectory: true).Single().Files;
                    await RunPairedAsync(BackgroundSelection, Confirm: false);
                    Check(!File.Exists(NewTargetFile), "Cancelling background integration confirmation leaves the target untouched");
                    await RunPairedAsync(BackgroundSelection, Confirm: true);
                    Check(File.ReadAllText(NewTargetFile) == "nested addition"
                        && File.ReadAllText(DeepTarget).Contains("destination only edit")
                        && Directory.Exists(IgnoredCounterpart),
                        "An ignored source with a differently typed counterpart cannot block background integration");
                    await this.UndoPairedFilesAsync(this.HostWindow.LastPairedIntegration!);
                    Check(!File.Exists(NewTargetFile),
                        "Undo removes the nested file added by folder integration");
                }
                finally
                {
                    File.WriteAllBytes(DeepTarget, DeepOriginal);
                    File.Delete(IgnoredFile);
                    File.Delete(NewSourceFile);
                    NewSourceDirectory.Delete();
                }
            }
            finally
            {
                this.ChangeRepositoryPairs([]);
                await Git(GitPath, "restore", "--", "Modified.txt", "Clean.txt");
            }

            var SvnRepository = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "SvnRepository")).FullName;
            await Command(SvnAdmin, Fixture, "create", SvnRepository);
            var SvnPath = System.IO.Path.Combine(Fixture, "SvnWorkingCopy");
            await Svn(Fixture, "checkout", "-q", new Uri(SvnRepository + System.IO.Path.DirectorySeparatorChar).AbsoluteUri, SvnPath);
            File.WriteAllText(System.IO.Path.Combine(SvnPath, "Clean.txt"), "clean\n");
            File.WriteAllText(System.IO.Path.Combine(SvnPath, "Property.txt"), "unchanged content\n");
            var SvnChild = Directory.CreateDirectory(System.IO.Path.Combine(SvnPath, "Child")).FullName;
            File.WriteAllText(System.IO.Path.Combine(SvnChild, "深层 文件.txt"), "initial\n");
            var SvnDeep = Directory.CreateDirectory(System.IO.Path.Combine(SvnChild, "Nested", "Deeper")).FullName;
            var SvnDeepFile = System.IO.Path.Combine(SvnDeep, "Hidden From The Current View.txt");
            File.WriteAllText(SvnDeepFile, "initial\n");
            await Svn(SvnPath, "add", "Clean.txt", "Property.txt", "Child"); await Svn(SvnPath, "commit", "-qm", "Initial fixture");
            await Svn(SvnPath, "propset", "custom:property", "value", "Property.txt");
            if (!await this.NavigateAsync(SvnPath)) throw new InvalidOperationException("Cannot open SVN UI fixture");
            await WaitUntil(() => Entry("Property.txt").VersionStatus.State == VersionState.Modified && Entry("Clean.txt").VersionStatus.State == VersionState.Clean
                && TreeNode(SvnPath).VersionStatus.State == VersionState.Modified);
            Check(TreeNode(SvnPath).VersionStatus.State == VersionState.Modified, "SVN property-only changes get verified badges while unchanged files remain clean");
            await CheckBadgesAfterFiltering("SVN", "Property.txt");
            File.AppendAllText(SvnDeepFile, "deep recursive change\n");
            await WaitUntil(() => Entry("Child").VersionStatus is { State: VersionState.Modified, ContainsChanges: true });
            Check(Entry("Clean.txt").VersionStatus.State == VersionState.Clean,
                "SVN aggregates changes several levels below an unopened folder without decorating clean sibling files as modified");
            File.AppendAllText(System.IO.Path.Combine(SvnPath, "Clean.txt"), "content change\n");
            await WaitUntil(() => Entry("Clean.txt").VersionStatus.State == VersionState.Modified);
            Check(true, "SVN watcher events invalidate cached XML paths after content changes");
            File.AppendAllText(System.IO.Path.Combine(SvnChild, "深层 文件.txt"), "deep change\n");
            await WaitUntil(() => Entry("Child").VersionStatus.State == VersionState.Modified);
            if (!await this.NavigateAsync(SvnChild)) throw new InvalidOperationException("Cannot open SVN child fixture");
            await WaitUntil(() => Entry("深层 文件.txt").VersionStatus is { State: VersionState.Modified, Provider: "SVN" }
                && this.AddressIcon.VersionStatus.Provider == "SVN");
            Check(true, "entering SVN subdirectories automatically reads visible Unicode files from the owning working copy");
            await this.NavigateAsync(SvnPath);
            await WaitUntil(() => Entry("Child").VersionStatus.State == VersionState.Modified);
            this.CaptureVersionControlPreview("VersionControlSvn.png");
            await Svn(SvnPath, "revert", "-R", ".");
            await WaitUntil(() => Entry("Property.txt").VersionStatus.State == VersionState.Clean && TreeNode(SvnPath).VersionStatus.State == VersionState.Clean);
            Check(true, "SVN revert refreshes working-copy metadata and clears obsolete dirty badges");
            await WaitUntil(() => this.VersionCancellation is null && !this.VersionDebounce.IsEnabled);
            var SvnBadgeChanges = 0;
            var SvnObserved = Entry("Property.txt");
            System.ComponentModel.PropertyChangedEventHandler SvnBadgeChanged = (_, E) => { if (E.PropertyName == nameof(FileEntry.VersionStatus)) SvnBadgeChanges++; };
            SvnObserved.PropertyChanged += SvnBadgeChanged;
            try
            {
                await Svn(SvnPath, "status");
                await Svn(SvnPath, "info", ".");
                var Noise = System.IO.Path.Combine(SvnPath, ".svn", "tmp", "CDirOwnedNoise");
                File.WriteAllText(Noise, "temporary notification fixture");
                File.Delete(Noise);
                await Task.Delay(500);
                await WaitUntil(() => this.VersionCancellation is null && !this.VersionDebounce.IsEnabled);
                Check(SvnBadgeChanges == 0, "Read-only SVN commands and administrative temporary files preserve verified badges");
                var BeforeTouch = this.VersionControl.NativeCommandCount;
                File.SetLastWriteTimeUtc(System.IO.Path.Combine(SvnPath, ".svn", "wc.db"), DateTime.UtcNow.AddSeconds(1));
                await Task.Delay(500);
                Check(this.VersionControl.NativeCommandCount == BeforeTouch && SvnBadgeChanges == 0,
                    "Unchanged SVN metadata content does not launch status queries or redraw badges");
            }
            finally { SvnObserved.PropertyChanged -= SvnBadgeChanged; }
            await Svn(SvnPath, "propset", "custom:property", "notification", "Property.txt");
            await WaitUntil(() => Entry("Property.txt").VersionStatus.State == VersionState.Modified);
            Check(Entry("Clean.txt").VersionStatus.State == VersionState.Clean,
                "A committed SQLite working-copy change refreshes property badges without requiring a file content change");
            await Svn(SvnPath, "revert", "Property.txt");
            await WaitUntil(() => Entry("Property.txt").VersionStatus.State == VersionState.Clean);

            var UntrackedLog = System.IO.Path.Combine(SvnPath, "Active.log");
            File.WriteAllText(UntrackedLog, "initial");
            await WaitUntil(() => this.Entries.Any(Item => Item.Name == "Active.log" && Item.VersionStatus.State == VersionState.Untracked));
            await Task.Delay(350);
            var BeforeLogWrites = this.VersionControl.NativeCommandCount;
            for (var Index = 0; Index < 3; Index++)
            {
                File.AppendAllText(UntrackedLog, "more output");
                await Task.Delay(180);
            }
            Check(this.VersionControl.NativeCommandCount == BeforeLogWrites
                && Entry("Active.log").VersionStatus.State == VersionState.Untracked,
                "Appending to an already untracked SVN log leaves cached version badges and launches no status scan.");
            File.Delete(UntrackedLog);
            await WaitUntil(() => this.Entries.All(Item => Item.Name != "Active.log")
                && TreeNode(SvnPath).VersionStatus.State == VersionState.Clean);

            var OldQuery = this.RefreshVersionStatusesAsync();
            if (!await this.NavigateAsync(GitPath)) throw new InvalidOperationException("Cannot switch back to Git fixture");
            await OldQuery;
            await WaitUntil(() => Entry("Clean.txt").VersionStatus is { State: VersionState.Clean, Provider: "Git" } && this.VersionCancellation is null);
            Check(this.Entries.All(Entry => Entry.VersionStatus.Provider == "Git"), "cancelled queries cannot overwrite the status of a newly navigated working copy");

            var OrdinaryPath = Directory.CreateDirectory(System.IO.Path.Combine(Fixture, "Ordinary")).FullName;
            Directory.CreateDirectory(System.IO.Path.Combine(OrdinaryPath, "Child"));
            File.WriteAllText(System.IO.Path.Combine(OrdinaryPath, "Plain.txt"), "no repository\n");
            if (!await this.NavigateAsync(OrdinaryPath)) throw new InvalidOperationException("Cannot open ordinary fixture");
            await this.RefreshVersionStatusesAsync();
            await WaitUntil(() => this.VersionCancellation is null && this.Entries.All(Entry => Entry.VersionStatus == VersionStatus.None)
                && this.AddressIcon.VersionStatus == VersionStatus.None && TreeNode(OrdinaryPath).VersionStatus == VersionStatus.None);
            Check(this.AddressIcon.ToolTip is null, "ordinary directories show no extra badges or version-control tooltips after leaving Git and SVN");

            // Keep the main pane outside either repository and hide the drive tree. Status must be
            // discovered from category headers and their independent descendants, including duplicates.
            this.RestoreSidebarCategories([]);
            this.TryAddSidebarCategory("VCS fixture");
            var Category = this.CustomCategories.Single();
            Category.Folders.Add(new CategoryFolder { FullPath = GitPath });
            Category.Folders.Add(new CategoryFolder { FullPath = SvnPath });
            this.TryAddSidebarCategory("Duplicate fixture");
            var DuplicateCategory = this.CustomCategories[^1];
            DuplicateCategory.Folders.Add(new CategoryFolder { FullPath = GitPath });
            this.FavoritesSection.IsExpanded = false;
            this.DirectoryTreeSection.IsExpanded = false;
            var GitBookmark = Category.Folders[0].Node;
            var SvnBookmark = Category.Folders[1].Node;
            var DuplicateBookmark = DuplicateCategory.Folders[0].Node;
            foreach (var Node in new[] { GitBookmark, SvnBookmark })
            {
                Node.IsExpanded = true;
                await this.EnsureChildrenAsync(Node);
            }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            this.UpdateLayout();
            this.SidebarScroll.ScrollToTop();
            this.UpdateLayout();
            var GitChild = GitBookmark.Children.Single(Node => SamePath(Node.FullPath, ChildPath));
            var SvnChildNode = SvnBookmark.Children.Single(Node => SamePath(Node.FullPath, SvnChild));
            var BookmarkNodes = new[] { GitBookmark, SvnBookmark, DuplicateBookmark, GitChild, SvnChildNode };
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean));
            Check(BookmarkNodes.All(Node => this.VisibleVersionNodes().Contains(Node))
                && GitBookmark.VersionStatus.Provider == "Git" && SvnBookmark.VersionStatus.Provider == "SVN",
                "visible custom category roots and children discover Git and SVN while the main pane is outside repositories");

            IEnumerable<ShellIcon> CategoryIcons(DependencyObject Parent)
            {
                for (var Index = 0; Index < VisualTreeHelper.GetChildrenCount(Parent); Index++)
                {
                    var Child = VisualTreeHelper.GetChild(Parent, Index);
                    if (Child is ShellIcon Icon) yield return Icon;
                    else foreach (var Descendant in CategoryIcons(Child)) yield return Descendant;
                }
            }
            var Icons = CategoryIcons(this.SidebarSectionElement(Category)!).ToArray();
            Check(BookmarkNodes.Where(Node => !ReferenceEquals(Node, DuplicateBookmark)).All(Node => Icons.Any(Icon => SamePath(Icon.Path ?? "", Node.FullPath)
                    && Icon.VersionStatus == Node.VersionStatus && Icon.ToolTip?.ToString()?.Contains(Node.VersionStatus.Description, StringComparison.Ordinal) == true)),
                "custom category root and child icons bind verified status and localized tooltips");

            this.TryAddSidebarCategory("Scroll past repositories");
            var Spacer = new CategoryFolder { FullPath = OrdinaryPath };
            this.CustomCategories[^1].Folders.Add(Spacer);
            Spacer.Node.Children.Clear();
            for (var Index = 0; Index < 90; Index++)
            {
                var Name = $"Ordinary folder {Index:00}";
                Spacer.Node.Children.Add(new FolderNode(Name, System.IO.Path.Combine(OrdinaryPath, Name), HasChildren: false));
            }
            Spacer.Node.IsLoaded = true;
            Spacer.Node.IsExpanded = true;
            this.UpdateLayout();
            await WaitUntil(() => !this.VersionDebounce.IsEnabled && this.VersionCancellation is null);
            var ReadsBeforeScroll = this.VersionReadCount;
            var Scrollable = this.SidebarScroll.ScrollableHeight;
            for (var Index = 0; Index < 8; Index++)
            {
                this.SidebarScroll.ScrollToVerticalOffset(Scrollable * (.60 + Index * .04));
                this.UpdateLayout();
                await Task.Delay(40);
            }
            Check(Scrollable > 0 && this.VersionReadCount == ReadsBeforeScroll,
                "Continuous sidebar scrolling postpones repository queries until the viewport settles");
            await WaitUntil(() => !this.VersionDebounce.IsEnabled && this.VersionCancellation is null);
            var RepositoriesStillVisible = this.VisibleVersionNodes().Any(BookmarkNodes.Contains);
            Check(!RepositoriesStillVisible && BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean),
                $"Scrolling past a repository preserves its verified sidebar badges (visible={RepositoriesStillVisible}, "
                + $"offset={this.SidebarScroll.VerticalOffset:F0}/{this.SidebarScroll.ScrollableHeight:F0}, "
                + $"badges={string.Join(",", BookmarkNodes.Select(Node => Node.VersionStatus.State))})");
            this.SidebarScroll.ScrollToTop();
            this.UpdateLayout();
            Check(BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean),
                "Returning to a repository immediately shows its verified badge without a reset");
            await WaitUntil(() => !this.VersionDebounce.IsEnabled && this.VersionCancellation is null);

            File.AppendAllText(System.IO.Path.Combine(ChildPath, "Deep.txt"), "category Git change\n");
            File.AppendAllText(System.IO.Path.Combine(SvnChild, "深层 文件.txt"), "category SVN change\n");
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Modified));
            Check(Icons.Where(Icon => Icon.IsVisible).All(Icon => Icon.VersionStatus.State == VersionState.Modified)
                && this.AddressIcon.VersionStatus == VersionStatus.None,
                "Git and SVN watcher changes update category root and child badges including duplicate bookmarks");
            this.CaptureVersionControlPreview("VersionControlCategories.png");

            await Git(GitPath, "restore", "--", ".");
            await Svn(SvnPath, "revert", "-R", ".");
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean));
            Check(Icons.Where(Icon => Icon.IsVisible).All(Icon => Icon.VersionStatus.State == VersionState.Clean),
                "restoring Git and SVN files clears category dirty badges without navigating into the repositories");

            this.InvalidateVersionStatuses();
            Check(BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean),
                "Background invalidation keeps verified badges on every independent bookmark tree");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            this.CaptureVersionControlPreview("VersionControlCached.png");
            this.ScheduleVersionRefresh();
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean));
            var Section = (Expander)this.SidebarSectionElement(Category)!;
            var DuplicateSection = (Expander)this.SidebarSectionElement(DuplicateCategory)!;
            Section.IsExpanded = false;
            DuplicateSection.IsExpanded = false;
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus == VersionStatus.None));
            Check(!this.VisibleVersionNodes().Any(BookmarkNodes.Contains)
                && !this.VersionWatchers.Keys.Any(Path => SamePath(Path, GitPath) || SamePath(Path, SvnPath)),
                "collapsed custom categories stop querying and watching repositories outside the current folder");
            Section.IsExpanded = true;
            DuplicateSection.IsExpanded = true;
            await WaitUntil(() => BookmarkNodes.All(Node => Node.VersionStatus.State == VersionState.Clean));
            Check(true, "expanding custom categories refreshes previously loaded roots and children without navigation");
        }
        finally
        {
            this.RestoreSidebarCategories(InitialCategories, InitialOrder);
            this.FavoritesSection.IsExpanded = InitialFavoritesExpanded;
            this.DirectoryTreeSection.IsExpanded = InitialTreeExpanded;
            this.SidebarScroll.ScrollToVerticalOffset(InitialScroll);
            if (!this.WindowClosed) await this.NavigateAsync(InitialPath, RecordHistory: false);
            this.SearchBox.Text = InitialSearch;
            // Leave this fixture before disposing its recursive watcher and deleting readonly VCS objects.
            foreach (var Path in this.VersionWatchers.Keys.Where(Path => Path.StartsWith(Fixture, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                this.VersionWatchers[Path].Dispose(); this.VersionWatchers.Remove(Path);
            }
            var TempRoot = System.IO.Path.GetFullPath(AppMain.SmokeRoot!).TrimEnd('\\') + "\\";
            if (!System.IO.Path.GetFullPath(Fixture).StartsWith(TempRoot, StringComparison.OrdinalIgnoreCase)
                || System.IO.Path.GetFileName(Fixture) != "CDirVcsUI" + FixtureId || File.ReadAllText(Marker) != FixtureId
                || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Unsafe VCS test cleanup path");
            foreach (var Path in Directory.EnumerateFiles(Fixture, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetAttributes(Path, File.GetAttributes(Path) & ~FileAttributes.ReadOnly);
            for (var Attempt = 0; ; Attempt++)
            {
                try { Directory.Delete(Fixture, true); break; }
                catch (IOException) when (Attempt < 4) { await Task.Delay(125); }
            }
        }
    }

    private void CheckPairedFolderHighlight(ExplorerTab Destination, Action<bool, string> Check, bool Capture = false)
    {
        this.HostWindow.UpdateLayout();
        var Surface = (FrameworkElement)this.HostWindow.Content;
        var Highlight = Destination.PairedFolderHighlight;
        var Width = (int)Surface.ActualWidth;
        var Height = (int)Surface.ActualHeight;
        var Bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        Bitmap.Render(Surface);
        var Color = ((SolidColorBrush)this.FindResource("TreeSelected")).Color;
        byte[] Expected = [Color.B, Color.G, Color.R, Color.A];
        var Pixel = new byte[4];
        var Origin = Destination.TranslatePoint(new Point(), Surface);
        var Left = (int)Math.Round(Origin.X);
        var Top = (int)Math.Round(Origin.Y);
        var Right = (int)Math.Round(Origin.X + Destination.ActualWidth);
        var Bottom = (int)Math.Round(Origin.Y + Destination.ActualHeight);
        var CenterX = (Left + Right) / 2;
        var CenterY = (Top + Bottom) / 2;
        Check(Highlight.IsVisible && !Highlight.IsHitTestVisible
            && Highlight.TranslatePoint(new Point(), Destination) == new Point()
            && Highlight.RenderSize == Destination.RenderSize
            && Matches(Left + 1, CenterY) && Matches(Right - 2, CenterY)
            && Matches(CenterX, Top + 1) && Matches(CenterX, Bottom - 2)
            && !Matches(CenterX, Top - 2),
            "The highlight follows all four edges of the destination folder view and stays below the tab strip");
        if (Capture && AppMain.ScreenshotPath is { } ScreenshotPath)
        {
            var Encoder = new PngBitmapEncoder();
            Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
            using var Stream = File.Create(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ScreenshotPath)!, "PairedFolderHighlight.png"));
            Encoder.Save(Stream);
        }

        bool Matches(int X, int Y)
        {
            Bitmap.CopyPixels(new Int32Rect(X, Y, 1, 1), Pixel, 4, 0);
            return Pixel.AsSpan().SequenceEqual(Expected);
        }
    }

    private void CaptureVersionControlPreview(string Name, FrameworkElement? Target = null)
    {
        if (AppMain.ScreenshotPath is null) return;
        Target ??= this;
        Target.UpdateLayout();
        var Bitmap = new RenderTargetBitmap((int)Target.ActualWidth, (int)Target.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        Bitmap.Render(Target);
        var Encoder = new PngBitmapEncoder(); Encoder.Frames.Add(BitmapFrame.Create(Bitmap));
        using var Stream = File.Create(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(AppMain.ScreenshotPath)!, Name));
        Encoder.Save(Stream);
    }
}
