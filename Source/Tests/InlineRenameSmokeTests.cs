using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task AcceptSmokeInlineRenameAsync(Func<Task> Action, string Value, bool Confirm = true)
    {
        AppMain.RecordSmokeProgress("Editing inline name: " + Value);
        await Action();
        var ImmediateTarget = this.InlineRenameTarget is { } Immediate ? RenamePath(Immediate) : "none";
        var ImmediateNavigation = this.NavigationVersion;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        this.UpdateLayout();
        if (this.InlineRenameBox is not { IsVisible: true } Box || this.InlineRenameTarget is null
            || Application.Current.Windows.OfType<Dialogs.NameDialog>().Any())
            throw new InvalidOperationException("An inline filename editor must appear without a modal dialog: " + Value
                + "; target=" + (this.InlineRenameTarget is { } Target ? RenamePath(Target) : "none")
                + "; box=" + this.InlineRenameBox?.IsVisible + "; path=" + this.CurrentPath + "; status=" + this.StatusText.Text
                + "; immediateTarget=" + ImmediateTarget + "; navigation=" + ImmediateNavigation + "->" + this.NavigationVersion
                + "; entries=" + string.Join(",", this.Entries.Select(Entry => Entry.Name)));
        Box.Text = Value;
        var Input = new KeyEventArgs(this.UnmodifiedSmokeKeyboard, PresentationSource.FromVisual(Box), 0, Confirm ? Key.Enter : Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        Box.RaiseEvent(Input);
        if (!Input.Handled) throw new InvalidOperationException("The inline editor must handle confirmation and cancellation.");
        await this.InlineRenameTask;
    }

    private async Task RunInlineRenameSmokeChecksAsync(List<string> Passed)
    {
        var Initial = this.CurrentPath;
        var InitialView = this.Settings.FileView;
        var InitialIconSize = this.Settings.FileViewIconSize;
        var Fixture = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Rename-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Inline rename check failed: " + Name);
            Passed.Add(Name);
        }
        try
        {
            var Original = Path.Combine(Fixture, "报告.txt");
            File.WriteAllText(Original, "Owned rename contents");
            File.WriteAllText(Path.Combine(Fixture, "Taken.txt"), "Keep this file");
            await this.NavigateAsync(Fixture, RecordHistory: false);
            this.SelectPath(Original);
            var NameColumn = this.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name));
            var OriginalWidth = NameColumn.Width;
            var Viewer = FindVisualChild<ScrollViewer>(this.FileGrid)!;
            var OriginalOffset = Viewer.HorizontalOffset;
            try
            {
                NameColumn.Width = this.FileGrid.ActualWidth + 160;
                Viewer.ScrollToHorizontalOffset(20);
                this.UpdateLayout();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var Offset = Viewer.HorizontalOffset;
                Check(Offset > 0, "The rename fixture has a wide name column and a horizontal scroll offset");
                var HorizontalChanges = 0;
                void Scrolled(object Sender, ScrollChangedEventArgs E)
                {
                    if (ReferenceEquals(E.OriginalSource, Viewer) && E.HorizontalChange != 0) HorizontalChanges++;
                }
                Viewer.ScrollChanged += Scrolled;
                try
                {
                    var Input = new KeyEventArgs(this.UnmodifiedSmokeKeyboard, PresentationSource.FromVisual(this.FileGrid), 0, Key.F2)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    this.FileGrid.RaiseEvent(Input);
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                    Check(Input.Handled && this.InlineRenameBox is { IsVisible: true }, "F2 opens the editor in a wide name column");
                    this.InlineRenameBox!.BringIntoView();
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                    Check(Viewer.HorizontalOffset == Offset && HorizontalChanges == 0,
                        "F2 and the visible editor's bring-into-view request preserve the horizontal offset without a jump");
                }
                finally { Viewer.ScrollChanged -= Scrolled; }

                this.CancelInlineRename();
                Viewer.ScrollToRightEnd();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var OffscreenOffset = Viewer.HorizontalOffset;
                await this.RenameAsync();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var Viewport = FindVisualChild<ScrollContentPresenter>(Viewer)!;
                Check(this.InlineRenameBox is { IsVisible: true } Revealed && Viewer.HorizontalOffset < OffscreenOffset
                    && Revealed.TranslatePoint(new Point(), Viewport).X >= -1,
                    "Renaming still reveals the filename when its start is outside the horizontal viewport");
            }
            finally
            {
                this.CancelInlineRename();
                NameColumn.Width = OriginalWidth;
                Viewer.ScrollToHorizontalOffset(OriginalOffset);
                this.UpdateLayout();
            }
            var RenameKey = new KeyEventArgs(this.UnmodifiedSmokeKeyboard, PresentationSource.FromVisual(this.FileGrid), 0, Key.F2)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            this.FileGrid.RaiseEvent(RenameKey);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(RenameKey.Handled && this.InlineRenameBox is { IsVisible: true, SelectedText: "报告" },
                "F2 edits the filename in its row and selects the stem while preserving the extension");
            var Box = this.InlineRenameBox!;
            var SelectAll = new KeyEventArgs(new SmokeKeyboardDevice(ModifierKeys.Control), PresentationSource.FromVisual(Box), 0, Key.A)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Box.RaiseEvent(SelectAll);
            Check(this.FileGrid.SelectedItems.Count == 1 && ReferenceEquals(this.InlineRenameBox, Box),
                "Ctrl+A inside the rename editor preserves file selection and native text editing");
            Box.Text = "Typed before refresh.txt";
            await this.RefreshAsync();
            Check(ReferenceEquals(this.InlineRenameBox, Box) && Box.Text == "Typed before refresh.txt",
                "A background refresh preserves the active inline editor and typed filename");
            this.CaptureAddressBreadcrumbPreview("InlineRename.png");
            await this.AcceptSmokeInlineRenameAsync(() => Task.CompletedTask, "Renamed 中文.txt");
            var Renamed = Path.Combine(Fixture, "Renamed 中文.txt");
            Check(!File.Exists(Original) && File.ReadAllText(Renamed) == "Owned rename contents"
                && this.FileGrid.SelectedItem is FileEntry Entry && SamePath(Entry.FullPath, Renamed),
                "Enter commits Unicode file renaming and immediately selects the refreshed row");
            await this.AcceptSmokeInlineRenameAsync(this.RenameAsync, "Taken.txt");
            Check(File.Exists(Renamed) && File.ReadAllText(Path.Combine(Fixture, "Taken.txt")) == "Keep this file"
                && this.InlineRenameBox is { IsVisible: true, Text: "Taken.txt" },
                "A conflicting filename preserves both files and reopens inline editing for correction");
            await this.AcceptSmokeInlineRenameAsync(() => Task.CompletedTask, "Cancelled.txt", Confirm: false);
            Check(File.Exists(Renamed) && !File.Exists(Path.Combine(Fixture, "Cancelled.txt")), "Escape cancels inline renaming without modifying the file");

            // Clearing the name and clicking outside blank space (or pressing Escape / Enter)
            // must cancel inline renaming and restore the default/original name instead of reopening.
            this.BeginFileRename(Renamed);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            this.UpdateLayout();
            var EmptyFileBox = this.InlineRenameBox!;
            EmptyFileBox.Text = "";
            var BlankClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = this.StatusBarPanel };
            this.WindowInputPreviewMouseDown(this.HostWindow, BlankClick);
            await this.InlineRenameTask;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(this.InlineRenameTarget is null && this.InlineRenameBox is null && !EmptyFileBox.IsVisible
                && EmptyFileBox.Text == Path.GetFileName(Renamed) && File.Exists(Renamed),
                "Clicking blank space with an empty filename restores the original name and cancels renaming");

            this.BeginFileRename(Renamed);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            this.UpdateLayout();
            var WhitespaceBox = this.InlineRenameBox!;
            WhitespaceBox.Text = "   ";
            this.InlineRenameLostFocus(WhitespaceBox, new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, WhitespaceBox, this.FileGrid));
            await this.InlineRenameTask;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(this.InlineRenameTarget is null && this.InlineRenameBox is null && !WhitespaceBox.IsVisible
                && WhitespaceBox.Text == Path.GetFileName(Renamed) && File.Exists(Renamed),
                "Losing focus with a whitespace-only filename restores the original name instead of reopening the editor");

            await this.AcceptSmokeInlineRenameAsync(this.RenameAsync, "", Confirm: false);
            Check(this.InlineRenameTarget is null && this.InlineRenameBox is null && File.Exists(Renamed),
                "Pressing Escape with an empty filename restores the original name and cancels renaming");

            await this.AcceptSmokeInlineRenameAsync(this.RenameAsync, "   ", Confirm: true);
            Check(this.InlineRenameTarget is null && this.InlineRenameBox is null && File.Exists(Renamed),
                "Pressing Enter with an empty or whitespace filename restores the original name and cancels renaming");

            this.SearchBox.Text = "No match";
            await this.SearchTask;
            await this.AcceptSmokeInlineRenameAsync(this.NewFolderAsync, "Created While Filtered");
            Check(Directory.Exists(Path.Combine(Fixture, "Created While Filtered")) && this.Entries.Any(Entry => Entry.Name == "Created While Filtered"),
                "Creating a folder while filtering reveals its row for inline editing");
            Task Creation;
            await this.FolderRefreshGate.WaitAsync();
            try
            {
                Creation = this.NewFolderAsync();
                var Deadline = Environment.TickCount64 + 10000;
                while (this.InlineRenameBox is null && !Creation.IsCompleted && Environment.TickCount64 < Deadline)
                    await Task.Delay(20);
                Check(this.InlineRenameTarget is FileEntry { IsDirectory: true } Created
                    && this.InlineRenameBox is { IsVisible: true } Editor && Editor.SelectedText == Created.Name
                    && this.SelectedEntries().Contains(Created),
                    "New Folder selects the new row and its editable name before a blocked folder refresh can finish");
            }
            finally { this.FolderRefreshGate.Release(); }
            await Creation;
            var DefaultPath = RenamePath(this.InlineRenameTarget!);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            this.UpdateLayout();
            var EmptyFolderBox = this.InlineRenameBox!;
            EmptyFolderBox.Text = "";
            var FolderBlankClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = this.SidebarPanel };
            this.WindowInputPreviewMouseDown(this.HostWindow, FolderBlankClick);
            await this.InlineRenameTask;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(this.InlineRenameTarget is null && this.InlineRenameBox is null && !EmptyFolderBox.IsVisible
                && EmptyFolderBox.Text == Path.GetFileName(DefaultPath) && Directory.Exists(DefaultPath),
                "Clicking blank space with an empty folder name after creation keeps the default name and cancels renaming");
            this.BeginFileRename(DefaultPath);
            await this.AcceptSmokeInlineRenameAsync(() => Task.CompletedTask, "", Confirm: false);
            Check(this.InlineRenameTarget is null && Directory.Exists(DefaultPath),
                "Pressing Escape with an empty folder name restores the default folder name and cancels renaming");
            foreach (var Mode in Enum.GetValues<FileViewMode>())
            {
                this.ChangeFileView(Mode);
                var ExpectedAlignment = Mode is FileViewMode.ExtraLargeIcons or FileViewMode.LargeIcons or FileViewMode.MediumIcons
                    ? TextAlignment.Center : TextAlignment.Left;
                foreach (var TargetPath in new[] { Renamed, DefaultPath })
                {
                    this.BeginFileRename(TargetPath);
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                    this.UpdateLayout();
                    Check(this.InlineRenameBox is { IsVisible: true } Editor && Editor.TextAlignment == ExpectedAlignment
                        && Editor.SelectedText == (File.Exists(TargetPath) ? "Renamed 中文" : Path.GetFileName(TargetPath)),
                        $"{Mode} {(File.Exists(TargetPath) ? "file" : "folder")} renaming uses {ExpectedAlignment} alignment and preserves name selection");
                    if (File.Exists(TargetPath)) this.CaptureAddressBreadcrumbPreview($"InlineRename-{Mode}.png");
                    this.CancelInlineRename();
                }
            }
        }
        finally
        {
            this.CancelInlineRename();
            this.ChangeFileView(InitialView, InitialIconSize);
            await this.NavigateAsync(Initial, RecordHistory: false);
            if (!AppMain.IsInsideSmokeScope(Fixture) || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Unowned inline rename fixture.");
            Directory.Delete(Fixture, true);
        }
    }
}
