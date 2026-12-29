using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CDir.Localization;
using CDir.Services;
using CDir.UI.Dialogs;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    // Isolated UI checks exercise command completion without launching an editor
    // or project generator against the user's files.
    private Func<ShellContextMenu, uint, bool>? InvokeShellCommandForTests;
    private Action<string[], bool> DeleteShellItems = ShellContextMenu.Delete;
    private bool ShellMenuOpen;
    private FileEntry[]? PendingFileContextEntries;
    private int PendingFileContextNavigation;

    private FileEntry[] FileContextEntries(DependencyObject? Source)
    {
        if (this.FileContextEntry(Source) is not { } Entry) return [];
        var Selection = this.SelectedEntries();
        return Selection.Contains(Entry) ? Selection : [Entry];
    }

    private FileEntry? FileContextEntry(DependencyObject? Source)
    {
        if (!this.IsDetailsView) return this.FileItemContainer(Source)?.DataContext as FileEntry;
        // The unused area beyond the actual cells is folder background even
        // when WPF stretches a DataGridRow across it.
        if (FindAncestor<DataGridCell>(Source) is null
            || FindAncestor<DataGridRow>(Source) is not { Item: FileEntry Entry } Row
            || !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(Row), this.FileGrid)) return null;
        return Entry;
    }

    private FileEntry[] TakeFileContextEntries(bool Keyboard, DependencyObject? MouseSource)
    {
        var Pending = this.PendingFileContextEntries;
        this.PendingFileContextEntries = null;
        if (Keyboard) return this.SelectedEntries();
        return Pending is not null && this.PendingFileContextNavigation == this.NavigationVersion
            ? Pending : this.FileContextEntries(MouseSource);
    }
    private async void FileContextOpening(object Sender, ContextMenuEventArgs E)
    {
        E.Handled = true;
        if (this.IsComputer || this.ShellMenuOpen || this.Loading || this.CurrentPath.Length == 0 || this.WindowClosed) return;
        this.ShellMenuOpen = true;
        var OwnsMenuGuard = true;
        try
        {
            var MenuNavigation = this.NavigationVersion;
            var InvokedByKeyboard = E.CursorLeft < 0 || E.CursorTop < 0;
            var Hit = this.ActiveFileControl.InputHitTest(Mouse.GetPosition(this.ActiveFileControl)) as DependencyObject;
            var Entries = this.TakeFileContextEntries(InvokedByKeyboard, Hit);
            var ContextEntry = InvokedByKeyboard ? this.FileGrid.CurrentItem as FileEntry : this.FileContextEntry(Hit);
            var Paths = Entries.Select(Entry => Entry.FullPath).ToArray();
            var Host = this.HostWindow;
            var Source = HwndSource.FromHwnd(new WindowInteropHelper(Host).Handle);
            if (Source is null) return;
            Point Position;
            if (E.CursorLeft >= 0 && E.CursorTop >= 0) Position = this.ActiveFileControl.PointToScreen(Mouse.GetPosition(this.ActiveFileControl));
            else if (this.ActiveFileItems.ItemContainerGenerator.ContainerFromItem(this.FileGrid.SelectedItem) is FrameworkElement Row)
                Position = Row.PointToScreen(new Point(Math.Min(80, Row.ActualWidth), Row.ActualHeight));
            else Position = this.ActiveFileControl.PointToScreen(new Point(16, 32));
            var Extended = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            // Let WPF finish the right-button release and pending focus work
            // before starting the native menu's own modal input loop.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            bool MenuTargetIsCurrent() => !this.WindowClosed && !this.Loading && this.IsVisible
                && ReferenceEquals(Host, this.HostWindow) && MenuNavigation == this.NavigationVersion;
            if (!MenuTargetIsCurrent()) return;
            var History = Paths.Length == 0 && !this.IsRecycleBin ? this.ReadExplorerHistoryAsync() : null;
            using var Menu = new ShellContextMenu(Source.Handle, this.IsRecycleBin ? this.RecycleBinViewTarget : this.CurrentPath, Paths,
                Extended: Extended,
                ShellItemIds: this.IsRecycleBin ? Entries.Select(Entry => Entry.ShellId!).ToArray() : null,
                ViewSettings: new(this.Settings.FileView, this.SortProperty, this.SortDirection == ListSortDirection.Descending, this.FileGroupProperty, this.FileGroupDescending, !this.IsComputer, this.CanPasteBackground(),
                    this.ExplorerGroupColumns()));
            if (History is not null) Menu.AddHistoryCommands(await History);
            if (!MenuTargetIsCurrent()) return;
            var PairedBatches = this.GetPairedBatches(Entries, UseCurrentDirectory: true);
            var PairedFolders = GetPairedFolders(ContextEntry is { IsDirectory: false } && Entries.Length > 1 && Entries.Contains(ContextEntry)
                ? this.GetPairedBatches([ContextEntry]) : PairedBatches);
            var UndoBatch = PairedBatches.Length > 0 && !this.HostWindow.OperationsBlockExit ? this.HostWindow.LastPairedIntegration : null;
            var PairedCommands = Menu.AddPairedFileCommands(PairedBatches.Select(Batch => Batch.Label).ToArray(),
                PairedFolders.Select(Folder => Folder.Path).ToArray(), CanUndo: UndoBatch is not null);
            if (Paths.Length > 0 && !this.IsRecycleBin)
                Menu.AddMarkRow(System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX);
            var Id = Menu.Show(Source, Position);
            if (Menu.IsMarkCommand(Id))
            {
                this.ToggleMark(Paths, Menu.ClickedMark());
                return;
            }
            if (Id == 0) this.FocusMainFilePanel();
            if (PairedCommands.TryGetValue(Id, out var PairedCommand))
            {
                Menu.Dispose();
                this.ShellMenuOpen = false;
                OwnsMenuGuard = false;
                switch (PairedCommand.Action)
                {
                    case ShellContextMenu.PairedAction.OpenFolder: await this.OpenPairedFolderAsync(PairedFolders[PairedCommand.Index]); break;
                    case ShellContextMenu.PairedAction.Integrate: await this.IntegratePairedFilesAsync(PairedBatches[PairedCommand.Index].Files); break;
                    case ShellContextMenu.PairedAction.Undo when UndoBatch is not null: await this.UndoPairedFilesAsync(UndoBatch); break;
                }
            }
            else await this.ExecuteShellCommandAsync(Menu, Id);
        }
        catch (Exception Error) when (Error is COMException or Win32Exception or InvalidOperationException or System.IO.IOException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            this.ShowNotice(LanguageService.Text("ShellMenuError", FriendlyError(Error)), true);
        }
        finally { if (OwnsMenuGuard) this.ShellMenuOpen = false; }
    }
    private async Task ExecuteShellCommandAsync(ShellContextMenu Menu, uint Id)
    {
        if (Id == 0 || Id == uint.MaxValue) return;
        var Verb = Menu.DescribeCommand(Id) ?? "ShellCommand";
        if (await this.ExecuteBackgroundCommandAsync(Verb)) return;
        if (this.IsRecycleBin)
        {
            if (Verb is "delete" or "undelete") await this.ExecuteRecycleSelectionAsync(Verb);
            else if (Menu.Invoke(Id)) { SharedFileHistory.Audit(Verb, Menu.SelectionPaths, "Invoked"); await this.RefreshRecycleBinAsync(); }
            return;
        }
        if (string.Equals(Verb, "copy", StringComparison.OrdinalIgnoreCase))
        {
            this.CopyFilePathsToClipboard((string[])Menu.SelectionPaths.Clone(), Cut: false);
            return;
        }
        if (string.Equals(Verb, "paste", StringComparison.OrdinalIgnoreCase)) { await this.PasteAsync(); return; }
        if (string.Equals(Verb, "NewFolder", StringComparison.OrdinalIgnoreCase))
        {
            await this.NewFolderAsync();
            return;
        }
        if (string.Equals(Menu.DescribeCommand(Id), "cut", StringComparison.OrdinalIgnoreCase))
        {
            // Keep the native menu's captured selection and share Ctrl+X's pending cut feedback.
            this.CopyFilePathsToClipboard((string[])Menu.SelectionPaths.Clone(), Cut: true);
            return;
        }
        if (string.Equals(Menu.DescribeCommand(Id), "delete", StringComparison.OrdinalIgnoreCase))
        {
            // Copy inputs before yielding. The menu and its COM objects stay on the UI thread.
            var Paths = (string[])Menu.SelectionPaths.Clone();
            var Permanently = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            await this.DeleteShellSelectionAsync(Paths, Permanently);
            return;
        }
        // Rename is a view operation: the Shell supplies the menu item and the host edits its name.
        if (string.Equals(Menu.DescribeCommand(Id), "rename", StringComparison.OrdinalIgnoreCase))
        {
            var Paths = Menu.SelectionPaths;
            if (Paths.Length == 0) return;
            if (Paths.Length == 1) { this.BeginFileRename(Paths[0]); return; }
            var InitialName = System.IO.Path.GetFileName(Paths[0]);
            var Dialog = new NameDialog(this.HostWindow, LanguageService.Text("Rename"), InitialName, !System.IO.Directory.Exists(Paths[0]));
            if (Dialog.ShowDialog() != true || Paths.Length == 1 && Dialog.EnteredName == InitialName) return;
            var NewName = Dialog.EnteredName;
            var Renamed = await this.RunOperationAsync(LanguageService.Text("Renaming"),
                () => ShellContextMenu.Rename(IntPtr.Zero, Paths, NewName, AppMain.SmokeTest), LanguageService.Text("RenameComplete"), RequiresSta: true);
            if (Renamed && Paths.Length == 1)
                this.SelectPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Paths[0])!, NewName));
            return;
        }
        SharedFileHistory.Audit(Verb, Menu.SelectionPaths, "Started");
        var Invoked = Menu.IsNewItemCommand(Id)
            ? await this.InvokeShellNewItemAsync(Menu, Id) : this.InvokeShellCommand(Menu, Id);
        if (Invoked)
        {
            SharedFileHistory.Audit(Verb, Menu.SelectionPaths, "Invoked");
            this.InvalidateVersionStatuses();
            this.ScheduleVersionRefresh();
            // Shell selection and "ensure visible" are independent operations.
            // A project generator completing is a content update, not a request
            // to reopen the folder and scroll back to its selected project.
            await this.RefreshCurrentFolderAsync(RefreshTree: true);
        }
    }

    private bool InvokeShellCommand(ShellContextMenu Menu, uint Id) =>
        AppMain.SmokeTest && this.InvokeShellCommandForTests is { } Invoke ? Invoke(Menu, Id) : Menu.Invoke(Id);

    private async Task<bool> InvokeShellNewItemAsync(ShellContextMenu Menu, uint Id)
    {
        var Parent = this.CurrentPath;
        var Navigation = this.NavigationVersion;
        var Host = this.HostWindow;
        bool IsCurrent() => !this.WindowClosed && Navigation == this.NavigationVersion && ReferenceEquals(Host, this.HostWindow);

        var CreatedPath = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var Invoking = 0;
        using var Subscription = await Task.Run(() =>
        {
            try
            {
                return new DirectoryChangeSubscription(Parent, Recursive: false, Change =>
                {
                    if (Volatile.Read(ref Invoking) != 0 && Change.ChangeType == WatcherChangeTypes.Created
                        && Path.GetDirectoryName(Change.FullPath) is { } Directory && SamePath(Directory, Parent))
                        CreatedPath.TrySetResult(Change.FullPath);
                }, () => CreatedPath.TrySetResult(null));
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException)
            { return null; }
        });
        if (!IsCurrent() || !this.IsVisible) return false;
        this.CancelInlineRename();
        Volatile.Write(ref Invoking, 1);
        if (!this.InvokeShellCommand(Menu, Id)) return false;
        if (Subscription is null) return true;

        // Shell New handlers may finish asynchronously after InvokeCommand returns.
        string? Created;
        try { Created = await CreatedPath.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { return true; }
        if (Created is null || !IsCurrent()) return true;
        FileEntry? Entry;
        try { Entry = await Task.Run(() => FileSystemService.ReadCreatedEntry(Created)); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException) { return true; }
        if (Entry is not null && IsCurrent() && this.IsVisible && ReferenceEquals(Host.ActiveTab, this)
            && this.InlineRenameTarget is null && (this.Settings.ShowHidden || !Entry.IsHidden))
            this.BeginCreatedItemRename(Entry);
        return true;
    }

    private async Task<bool> DeleteShellSelectionAsync(string[] Paths, bool Permanently)
    {
        this.CancelInlineRename();
        var Delete = this.DeleteShellItems;
        var Result = await this.RunOperationAsync(LanguageService.Text("Recycling"), () =>
        {
            var TopLevel = Paths.Where(Path => !Paths.Any(Other => !SamePath(Path, Other)
                && Path.StartsWith(Other.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var Path in TopLevel)
                if (System.IO.Directory.GetParent(Path) is null) throw new System.IO.IOException(LanguageService.Text("ServiceDeleteRootDenied"));
            Delete(TopLevel, Permanently);
        },
            LanguageService.Text("RecycleComplete"), RequiresSta: true);
        if (!Permanently) ShellIconService.InvalidatePath(ShellLocations.RecycleBin);
        return Result;
    }

}
