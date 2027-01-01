using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunShellContextMenuSmokeChecksAsync(List<string> Passed)
    {
        var InitialPath = this.CurrentPath;
        var FixtureId = Guid.NewGuid().ToString("N");
        var Fixture = Path.Combine(Path.GetTempPath(), "Menu-" + FixtureId[..8]);
        var Folder = Directory.CreateDirectory(Path.Combine(Fixture, "Folder 中文 With Spaces")).FullName;
        var FilePath = Path.Combine(Folder, "Document 中文.txt");
        var SecondFile = Path.Combine(Folder, "Second.txt");
        var Subfolder = Directory.CreateDirectory(Path.Combine(Folder, "Subfolder")).FullName;
        var OtherFolder = Directory.CreateDirectory(Path.Combine(Fixture, "Other")).FullName;
        var OtherFile = Path.Combine(OtherFolder, "Another.txt");
        File.WriteAllText(FilePath, "unchanged");
        File.WriteAllText(SecondFile, "second unchanged file");
        File.WriteAllText(OtherFile, "another unchanged file");
        var Marker = Path.Combine(Fixture, ".CDirShellMenuOwner");
        File.WriteAllText(Marker, FixtureId);
        var Reports = new List<object>();
        var Source = HwndSource.FromHwnd(new WindowInteropHelper(this.HostWindow).Handle)!;
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Windows Shell context menu UI smoke test failed: " + Name);
            Passed.Add(Name);
        }
        static IEnumerable<ShellContextMenu.MenuEntry> Flatten(IEnumerable<ShellContextMenu.MenuEntry> Entries) =>
            Entries.SelectMany(Entry => new[] { Entry }.Concat(Flatten(Entry.Children)));
        bool DismissMenu(Func<uint> Show, bool RequireOpenAtTick = false) =>
            DismissMenuAsync(() => Task.FromResult(Show()), RequireOpenAtTick: RequireOpenAtTick).GetAwaiter().GetResult();

        async Task<bool> DismissMenuAsync(Func<Task<uint>> Show, Func<bool>? OpeningReturned = null, bool RequireOpenAtTick = false)
        {
            var WasNativeMenuVisible = false;
            var StillOpenAtTick = false;
            var EnteredAfterOpeningReturned = false;
            var ExitedNativeMenu = false;
            var Ticks = 0;
            IntPtr ObserveMenuLoop(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
            {
                // WM_ENTERMENULOOP with a nonzero wParam identifies TrackPopupMenu.
                // Observe entry synchronously: an unrelated desktop click can dismiss
                // the inactive owned popup before the first polling timer fires.
                if (Message == 0x211 && WParam != IntPtr.Zero)
                {
                    WasNativeMenuVisible = true;
                    EnteredAfterOpeningReturned |= OpeningReturned?.Invoke() == true;
                }
                if (Message == 0x212 && WParam != IntPtr.Zero && EnteredAfterOpeningReturned)
                    ExitedNativeMenu = true;
                return IntPtr.Zero;
            }
            NativeMenuTimerCallback Cancel = (_, _, _, _) =>
            {
                var State = new ShellSmokeGuiInfo { Size = (uint)Marshal.SizeOf<ShellSmokeGuiInfo>() };
                var Visible = GetShellSmokeGuiInfo(GetShellSmokeThreadId(), ref State)
                    && State.MenuOwner == Source.Handle && (State.Flags & 4) != 0;
                WasNativeMenuVisible |= Visible;
                StillOpenAtTick |= Visible;
                // Shell extensions may initialize before TrackPopupMenu begins. Only
                // dismiss the owned menu after observing it, with a bounded fallback.
                if (Visible || ++Ticks >= 40) EndShellSmokeMenu();
            };
            var Timer = SetShellSmokeTimer(Source.Handle, 0xCD17, 250, Cancel);
            if (Timer == 0) throw new System.ComponentModel.Win32Exception();
            Source.AddHook(ObserveMenuLoop);
            try { Check(await Show() == 0, "Dismissing an owned native popup returns no command"); }
            finally { Source.RemoveHook(ObserveMenuLoop); KillShellSmokeTimer(Source.Handle, Timer); GC.KeepAlive(Cancel); }
            if (OpeningReturned is null) return RequireOpenAtTick ? StillOpenAtTick : WasNativeMenuVisible;
            AppMain.RecordSmokeProgress($"Shell menu loop: opened after event return={EnteredAfterOpeningReturned}, exited={ExitedNativeMenu}");
            return EnteredAfterOpeningReturned && ExitedNativeMenu;
        }
        try
        {
            Check(this.FileGrid.ContextMenu.Items.Count == 0, "The file list keeps the native menu host without a separate WPF fallback menu");
            var Original = Directory.CreateDirectory(Path.Combine(Fixture, "Marked")).FullName;
            var Document = Path.Combine(Original, "Marked.txt");
            File.WriteAllText(Document, "keep");
            PathMarks.Toggle([Original, Document], 2);
            var RenamedMarkFolder = Path.Combine(Fixture, "RenamedMarkFolder");
            Directory.Move(Original, RenamedMarkFolder);
            Directory.CreateDirectory(Original);
            File.WriteAllText(Document, "new");
            var Moved = Path.Combine(OtherFolder, "Moved.txt");
            File.Move(Path.Combine(RenamedMarkFolder, "Marked.txt"), Moved);
            PathMarks.Reload();
            Check(PathMarks.Common([RenamedMarkFolder, Moved]) == 2 && PathMarks.Get(Original) == -1 && PathMarks.Get(Document) == -1,
                "RenamedMarkFolder folders and moved files retain identity after reload while replacements stay unmarked");
            PathMarks.Toggle([RenamedMarkFolder, Moved], 2);
            File.Delete(Moved);
            var Cases = new (string Name, string Current, string[] Paths)[]
            {
                ("File", Folder, [FilePath]), ("Folder", Fixture, [Folder]),
                ("Multiple files", Folder, [FilePath, SecondFile]),
                ("Mixed files and folders", Folder, [FilePath, Subfolder]),
                ("Search results in different directories", Fixture, [FilePath, OtherFile]),
                ("Folder background", Folder, [])
            };
            foreach (var Case in Cases)
            {
                foreach (var Extended in new[] { false, true })
                {
                    using var Menu = new ShellContextMenu(Source.Handle, Case.Current, Case.Paths, Extended);
                    // Exercise a cold first popup before any inspection initializes a dynamic submenu.
                    Check(DismissMenu(() => Menu.Show(Source, this.FileGrid.PointToScreen(new Point(24, 32)))),
                        Case.Name + ": the first native popup opens without a warm-up click or submenu inspection");
                    var MenuEntries = Menu.ReadEntries(InitializeSubmenus: Case.Paths.Length == 0);
                    var Entries = Flatten(MenuEntries).ToArray();
                    var Verbs = Entries.Select(Entry => Menu.DescribeCommand(Entry.Id)).Where(Verb => !string.IsNullOrEmpty(Verb)).ToArray();
                    Reports.Add(new { Case.Name, Extended, Case.Paths, Entries = MenuEntries, Verbs });
                    Check(Entries.Any(Entry => !Entry.IsSeparator && Entry.Text.Length > 0), Case.Name + ": Windows supplies the complete " + (Extended ? "Shift " : "") + "menu");
                    if (Case.Paths.Length > 0)
                        Check(new[] { "cut", "copy", "delete", "properties" }.All(Verb => Verbs.Contains(Verb, StringComparer.OrdinalIgnoreCase)),
                            Case.Name + ": standard file operations come from the Shell with canonical command IDs");
                    else
                        Check(Verbs.Contains("NewFolder", StringComparer.OrdinalIgnoreCase)
                            && !Verbs.Contains("delete", StringComparer.OrdinalIgnoreCase),
                            Case.Name + ": the background menu includes New Folder and does not target the current folder for deletion");
                    Check(!Menu.Invoke(0) && !Menu.Invoke(uint.MaxValue) && Menu.DescribeCommand(0) is null,
                        Case.Name + ": cancelled and invalid command IDs cannot execute a Shell command");
                    Check(DismissMenu(() => Menu.Show(Source, this.FileGrid.PointToScreen(new Point(24, 32)))),
                        Case.Name + ": the real native popup is owned by CDir and can be dismissed without input injection");
                }
            }
            await this.NavigateAsync(Folder);
            this.SelectPath(FilePath);
            this.FileGrid.UpdateLayout();
            var SelectedRow = (DataGridRow)this.FileGrid.ItemContainerGenerator.ContainerFromItem(this.FileGrid.SelectedItem);
            Check(this.FileContextEntries(FindVisualChild<DataGridCell>(SelectedRow)).Select(Entry => Entry.FullPath).SequenceEqual([FilePath])
                && this.FileContextEntries(SelectedRow).Length == 0,
                "A file cell targets the selected file while unused row space targets the folder background");
            this.FileGridRightClick(this.FileGrid, new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Right)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent, Source = this.FileGrid });
            // Model a queued search/selection restoration between right-down and
            // ContextMenuOpening. The background target must remain background.
            this.FileGrid.SelectedItem = this.Entries.Single(Entry => Entry.FullPath == FilePath);
            var BackgroundEntries = this.TakeFileContextEntries(Keyboard: false, MouseSource: this.FileGrid);
            Check(BackgroundEntries.Length == 0, "A blank right-click keeps its native folder-background target even if selection is restored before the menu opens");
            using (var Background = new ShellContextMenu(Source.Handle, Folder, BackgroundEntries.Select(Entry => Entry.FullPath).ToArray()))
            {
                var Verbs = Flatten(Background.ReadEntries(InitializeSubmenus: true)).Select(Entry => Background.DescribeCommand(Entry.Id)).ToArray();
                Check(Verbs.Contains("NewFolder") && !Verbs.Contains("cut") && !Verbs.Contains("CDir.OpenTerminalHere"),
                    "Blank-space routing requests the original native background menu without adding a CDir Terminal entry");
                using var Reference = new ShellContextMenu(Source.Handle, Folder, []);
                var NativeTerminal = Flatten(Reference.ReadEntries()).Where(Entry => Entry.Text.Contains("终端")
                    || Entry.Text.Contains("Terminal", StringComparison.OrdinalIgnoreCase)).Select(Entry => Reference.DescribeCommand(Entry.Id)).ToArray();
                Check(NativeTerminal.All(Verb => Verbs.Contains(Verb)),
                    "Blank-space routing retains every Terminal command supplied by the native background menu");
            }
            Check(this.TakeFileContextEntries(Keyboard: true, MouseSource: this.FileGrid).Select(Entry => Entry.FullPath).SequenceEqual([FilePath]),
                "Keyboard context menus retain the actual selected file target");
            await this.RunShellCutClipboardSmokeChecksAsync(Passed, Folder, [FilePath, SecondFile], Subfolder);
            this.FileGrid.SelectedItems.Clear();
            // Shell menu COM calls pump messages. A watcher tick queued by the cut
            // fixture can otherwise start loading between readiness and invocation.
            var Watcher = this.Watcher;
            var WatcherEnabled = Watcher?.EnableRaisingEvents == true;
            if (Watcher is not null) Watcher.EnableRaisingEvents = false;
            this.RefreshTimer.Stop();
            try
            {
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                var NewFolderReady = Environment.TickCount64 + 10000;
                while ((this.Loading || this.OperationBusy) && Environment.TickCount64 < NewFolderReady) await Task.Delay(20);
                this.RefreshTimer.Stop();
                // The fixture's earlier return navigation can lose a race with the
                // cut destination refresh. Establish the test target explicitly.
                await this.NavigateAsync(Folder, RecordHistory: false);
                while (this.Loading && Environment.TickCount64 < NewFolderReady) await Task.Delay(20);
                this.RefreshTimer.Stop();
                Check(!this.Loading && !this.OperationBusy && SamePath(this.CurrentPath, Folder),
                    $"The owned New Folder fixture is ready after cut cleanup (loading={this.Loading}, busy={this.OperationBusy}, path={this.CurrentPath})");
                using var Menu = new ShellContextMenu(Source.Handle, Folder, []);
                var NewFolder = Flatten(Menu.ReadEntries(InitializeSubmenus: true)).Single(Entry => string.Equals(Menu.DescribeCommand(Entry.Id), "NewFolder", StringComparison.OrdinalIgnoreCase));
                var Existing = Directory.GetDirectories(Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await this.ExecuteShellCommandAsync(Menu, NewFolder.Id);
                var Deadline = Environment.TickCount64 + 10000;
                while (Directory.GetDirectories(Folder).All(Existing.Contains) && Environment.TickCount64 < Deadline) await Task.Delay(20);
                var Created = Directory.GetDirectories(Folder).Where(Path => !Existing.Contains(Path)).ToArray();
                Check(Created.Length == 1 && SamePath(Path.GetDirectoryName(Created[0])!, Folder),
                    "The native New Folder command creates a folder inside the current directory");
                this.CancelInlineRename();
                await this.RefreshAsync();
                Check(this.Entries.Any(Entry => SamePath(Entry.FullPath, Created[0])) && SamePath(this.CurrentPath, Folder),
                    "The new folder appears in the main panel without changing the current location");

                using var FileMenu = new ShellContextMenu(Source.Handle, Folder, []);
                var FileCommand = Flatten(FileMenu.ReadEntries(InitializeSubmenus: true)).FirstOrDefault(Entry => Entry.Enabled
                    && FileMenu.IsNewFileCommand(Entry.Id) && (Entry.Text.Contains("Text Document", StringComparison.OrdinalIgnoreCase)
                        || Entry.Text.Contains("文本文档", StringComparison.Ordinal)));
                Check(FileCommand is not null, "Windows exposes New Text Document in the New submenu");
                var ExistingFiles = Directory.GetFiles(Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var BoundView = this.View;
                await this.ExecuteShellCommandAsync(FileMenu, FileCommand!.Id);
                var NewFile = Directory.GetFiles(Folder).Single(Path => !ExistingFiles.Contains(Path));
                Check(ReferenceEquals(BoundView, this.View) && this.InlineRenameTarget is Models.FileEntry { IsRenaming: true } File
                    && SamePath(File.FullPath, NewFile) && this.InlineRenameBox?.SelectedText == Path.GetFileNameWithoutExtension(NewFile),
                    "Creating a text file retains the bound view and selects its basename for inline rename");
                this.CancelInlineRename();
            }
            finally { if (WatcherEnabled && ReferenceEquals(Watcher, this.Watcher)) Watcher!.EnableRaisingEvents = true; }
            this.SelectPath(FilePath);
            using (var Colors = new ShellContextMenu(Source.Handle, Folder, [FilePath, Subfolder]))
            {
                const int Cell = 36;
                var Pixels = ShellContextMenu.RenderMarkRow(Cell, 0);
                Check(Pixels.Chunk(4).Select(Pixel => BitConverter.ToUInt32(Pixel)).Distinct().Count() > 20,
                    "The selected ring and dots use blended edge pixels at 150 percent DPI");
                if (AppMain.ScreenshotPath is { } Output)
                {
                    var Width = Cell * PathMarks.Palette.Length;
                    var Image = System.Windows.Media.Imaging.BitmapSource.Create(Width, Cell, 96, 96,
                        System.Windows.Media.PixelFormats.Pbgra32, null, Pixels, Width * 4);
                    var Encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    Encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Image));
                    using var Stream = File.Create(Path.Combine(Path.GetDirectoryName(Output)!, "NativeMarks.png"));
                    Encoder.Save(Stream);
                }
                Check(Pixels[3] == 0, "The color layer leaves the native menu background transparent");
                Colors.AddMarkRow(1);
                Check(Colors.NativeMarkRow, "The mark command preserves system menu styling without owner draw");
                var Anchor = this.FileGrid.PointToScreen(new Point(24, 32));
                Check(DismissMenu(() => Colors.Show(Source, Anchor), RequireOpenAtTick: true),
                    "The native popup stays open after showing its color overlay");
                var (X, Y) = Colors.FirstMarkCenter;
                Check(Colors.MarkDraws > 0 && X >= Anchor.X && Math.Abs(Y - Anchor.Y - 12) < 10
                    && Enumerable.Range(0, 7).All(I => Colors.MarkAt(X + I * 24, Y) == I)
                    && Colors.MarkAt(X - 24, Y) == -1, $"Native menu draws seven distinct color targets ({X},{Y}, anchor={Anchor}, drawn={Colors.MarkDraws})");
                PathMarks.Toggle([FilePath, Subfolder], 3);
                Check(PathMarks.Common([FilePath.ToUpperInvariant(), Subfolder + Path.DirectorySeparatorChar]) == 3,
                    "Files and folders share normalized marks");
                PathMarks.Toggle([FilePath, Subfolder], 3);
            }
            using (var Menu = new ShellContextMenu(Source.Handle, Folder, [FilePath]))
            {
                var Rename = Flatten(Menu.ReadEntries()).Single(Entry => string.Equals(Menu.DescribeCommand(Entry.Id), "rename", StringComparison.OrdinalIgnoreCase));
                await this.AcceptSmokeInlineRenameAsync(() => this.ExecuteShellCommandAsync(Menu, Rename.Id), "Cancelled.txt", Confirm: false);
                Check(File.Exists(FilePath) && !File.Exists(Path.Combine(Folder, "Cancelled.txt")), "The native Rename item cancels without modifying the original file");
                await this.AcceptSmokeInlineRenameAsync(() => this.ExecuteShellCommandAsync(Menu, Rename.Id), "Renamed 中文.txt");
                var Renamed = Path.Combine(Folder, "Renamed 中文.txt");
                Check(!File.Exists(FilePath) && File.ReadAllText(Renamed) == "unchanged", "The native Rename item dispatches correctly for Unicode filenames");
                File.Move(Renamed, FilePath);
                await this.RefreshAsync();
            }
            var BatchFolder = Directory.CreateDirectory(Path.Combine(Fixture, "Batch")).FullName;
            var BatchPaths = new[] { Path.Combine(BatchFolder, "One.txt"), Path.Combine(BatchFolder, "Two.txt") };
            foreach (var Path in BatchPaths) File.WriteAllText(Path, "owned batch rename");
            Check(await this.RunOperationAsync(LanguageService.Text("Renaming"),
                () => ShellContextMenu.Rename(Source.Handle, BatchPaths, "Batch 中文.txt"),
                LanguageService.Text("RenameComplete"), RequiresSta: true), "The native batch rename operation completes");
            var BatchNames = Directory.GetFiles(BatchFolder);
            Check(BatchPaths.All(Path => !File.Exists(Path)) && BatchNames.Length == 2
                && BatchNames.All(Path => System.IO.Path.GetFileName(Path).StartsWith("Batch 中文", StringComparison.Ordinal)
                    && File.ReadAllText(Path) == "owned batch rename"),
                "Windows Shell batch rename assigns distinct numbered names and preserves file contents");
            // Let the refreshed rows and native modal-operation cleanup settle
            // before asking the view to position a keyboard context menu.
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            this.UpdateLayout();
            this.SelectPath(FilePath);
            this.FileGrid.SelectedItems.Add(this.Entries.Single(Entry => SamePath(Entry.FullPath, SecondFile)));
            var ReadyDeadline = Environment.TickCount64 + 10000;
            while ((this.Loading || this.OperationBusy) && Environment.TickCount64 < ReadyDeadline) await Task.Delay(20);
            Check(!this.Loading && !this.OperationBusy && !this.ShellMenuOpen,
                "The refreshed file panel is ready before requesting its keyboard context menu");
            var Selected = this.SelectedEntries().Select(Entry => Entry.FullPath).ToArray();
            var BeforeHistory = this.History.ToArray();
            var BeforeVersion = this.NavigationVersion;
            var Opening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [this.FileGrid, true, -1d, -1d], null)!;
            var DeferredUntilAfterInput = false;
            var NativeMenuShown = await DismissMenuAsync(async () =>
            {
                this.FileGrid.RaiseEvent(Opening);
                DeferredUntilAfterInput = this.ShellMenuOpen && Opening.Handled;
                var PopupDeadline = Environment.TickCount64 + 15000;
                while (this.ShellMenuOpen && Environment.TickCount64 < PopupDeadline) await Task.Delay(20);
                return 0u;
            }, () => DeferredUntilAfterInput && this.ShellMenuOpen);
            Check(NativeMenuShown && DeferredUntilAfterInput && !this.ShellMenuOpen && !this.FileGrid.ContextMenu.IsOpen,
                "The file-list context-menu event returns before the native popup opens and waits for dismissal"
                + $" (native={NativeMenuShown}, handled={Opening.Handled}, fallback={this.FileGrid.ContextMenu.IsOpen}, loading={this.Loading}, busy={this.OperationBusy}, menuOpen={this.ShellMenuOpen}, status={this.StatusText.Text})");
            Check(this.NavigationVersion == BeforeVersion && this.History.SequenceEqual(BeforeHistory)
                && this.SelectedEntries().Select(Entry => Entry.FullPath).SequenceEqual(Selected) && SamePath(this.CurrentPath, Folder)
                && File.ReadAllText(FilePath) == "unchanged" && File.ReadAllText(OtherFile) == "another unchanged file",
                "Cancelling the native multi-selection menu preserves files selection and navigation");
        }
        finally
        {
            if (AppMain.ScreenshotPath is { } Output)
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Output)!, "WindowsShellMenus.json"), JsonSerializer.Serialize(Reports, new JsonSerializerOptions { WriteIndented = true }));
            await this.NavigateAsync(InitialPath, RecordHistory: false);
            if (!AppMain.IsInsideSmokeScope(Fixture) || !File.Exists(Marker) || File.ReadAllText(Marker) != FixtureId
                || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned Shell menu fixture.");
            var CleanupTimer = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try { Directory.Delete(Fixture, true); break; }
                catch (IOException Error) when ((Error.HResult & 0xFFFF) is 32 or 33 && CleanupTimer.Elapsed < TimeSpan.FromSeconds(5))
                { await Task.Delay(100); }
            }
        }
    }

    private delegate void NativeMenuTimerCallback(IntPtr Window, uint Message, nuint Id, uint Time);
    [StructLayout(LayoutKind.Sequential)]
    private struct ShellSmokeGuiInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll", EntryPoint = "GetGUIThreadInfo")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetShellSmokeGuiInfo(uint ThreadId, ref ShellSmokeGuiInfo Info);
    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")] private static extern uint GetShellSmokeThreadId();
    [DllImport("user32.dll", EntryPoint = "SetTimer", SetLastError = true)] private static extern nuint SetShellSmokeTimer(IntPtr Window, nuint Id, uint Delay, NativeMenuTimerCallback Callback);
    [DllImport("user32.dll", EntryPoint = "KillTimer")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool KillShellSmokeTimer(IntPtr Window, nuint Id);
    [DllImport("user32.dll", EntryPoint = "EndMenu")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EndShellSmokeMenu();
}
