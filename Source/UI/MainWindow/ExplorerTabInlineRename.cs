using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Localization;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private object? InlineRenameTarget;
    private TextBox? InlineRenameBox;
    private Task InlineRenameTask = Task.CompletedTask;
    private int InlineRenameNavigation;

    private static string RenamePath(object Target) => Target is FileEntry Entry ? Entry.FullPath : ((FolderNode)Target).FullPath;
    private static string RenameName(object Target) => Target is FileEntry Entry ? Entry.Name : ((FolderNode)Target).Name;
    private static void SetRenaming(object Target, bool Value)
    {
        if (Target is FileEntry Entry) Entry.IsRenaming = Value;
        else ((FolderNode)Target).IsRenaming = Value;
    }

    private void BeginFileRename(string Path)
    {
        if (this.IsComputer) return;
        if (!this.Entries.Any(Entry => SamePath(Entry.FullPath, Path))) return;
        if (this.Entries.First(Entry => SamePath(Entry.FullPath, Path)) is { } Candidate && this.View?.Contains(Candidate) != true)
            this.SearchBox.Clear();
        if (this.Entries.FirstOrDefault(Entry => SamePath(Entry.FullPath, Path)) is not { } Target) return;
        this.SelectPath(Path, Reveal: false);
        if (this.IsDetailsView) this.RevealDetailsRename(Target);
        else this.RevealFile(Target);
        this.BeginInlineRename(Target);
    }

    private void RevealDetailsRename(FileEntry Target)
    {
        var Column = this.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name));
        var Viewer = FindVisualChild<ScrollViewer>(this.FileGrid);
        var Viewport = Viewer is null ? null : FindVisualChild<ScrollContentPresenter>(Viewer);
        var Content = Column.GetCellContent(Target);
        if (Content is null || Viewport is not null && NeedsVerticalReveal(Content, Viewport))
        {
            this.FileGrid.ScrollIntoView(Target);
            this.FileGrid.UpdateLayout();
            Content = Column.GetCellContent(Target);
        }
        if (Content is null || Viewer is null || Viewport is null)
        {
            this.FileGrid.ScrollIntoView(Target, Column);
            return;
        }
        var Label = (FrameworkElement?)FindVisualChild<TextBlock>(Content) ?? Content;
        var X = Label.TranslatePoint(new Point(), Viewport).X;
        // Reveal the filename when it is offscreen. Bringing the whole cell
        // into view can pan the list even when the filename is already visible.
        if (X < 0 || X >= Viewport.ActualWidth)
            Viewer.ScrollToHorizontalOffset(Viewer.HorizontalOffset + X);

        static bool NeedsVerticalReveal(FrameworkElement Content, ScrollContentPresenter Viewport)
        {
            var Top = Content.TranslatePoint(new Point(), Viewport).Y;
            return Top < 0 || Top + Content.ActualHeight > Viewport.ActualHeight;
        }
    }

    private void BeginCreatedEntryRename(FileEntry Created)
    {
        // The shell has already created the folder. Surface its row now so a
        // pending watcher read, search, or refresh in another tab cannot delay it.
        if (!this.FolderEntries.Any(Entry => SamePath(Entry.FullPath, Created.FullPath)))
        {
            if (this.FolderEntries is System.Collections.ObjectModel.ObservableCollection<FileEntry> Rows)
            {
                Created.Use12HourClock = this.Settings.Use12HourClock;
                this.AssignFileGroup(Created, DateTime.Today);
                Rows.Add(Created);
            }
            else this.FolderEntries = [.. this.FolderEntries, Created];
        }
        if (this.CurrentSearch.IsActive || this.CurrentSearch.ErrorKey is not null) this.SearchBox.Clear();
        else this.RefreshFileRows(this.FolderEntries);
        this.BeginFileRename(Created.FullPath);
    }

    private void BeginInlineRename(object Target)
    {
        this.CancelInlineRename();
        ++this.FolderRefreshVersion;
        this.RefreshTimer.Stop();
        this.InlineRenameTarget = Target;
        this.InlineRenameNavigation = this.NavigationVersion;
        SetRenaming(Target, true);
        this.UpdateLayout();
        this.FindInlineRenameBox();
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(this.InlineRenameTarget, Target)) return;
            this.UpdateLayout();
            this.FindInlineRenameBox();
        }, DispatcherPriority.Loaded);
    }

    private void FindInlineRenameBox()
    {
        if (this.InlineRenameBox is not null || this.InlineRenameTarget is null) return;
        var Pending = new Stack<DependencyObject>();
        Pending.Push(this);
        while (Pending.TryPop(out var Element))
        {
            if (Element is TextBox { IsVisible: true } Box && ReferenceEquals(Box.DataContext, this.InlineRenameTarget))
            {
                this.InlineRenameVisibleChanged(Box, new DependencyPropertyChangedEventArgs(UIElement.IsVisibleProperty, false, true));
                return;
            }
            for (var Index = 0; Index < VisualTreeHelper.GetChildrenCount(Element); Index++) Pending.Push(VisualTreeHelper.GetChild(Element, Index));
        }
    }

    private void InlineRenameVisibleChanged(object Sender, DependencyPropertyChangedEventArgs E)
    {
        if (this.InlineRenameTarget is not { } Target || Sender is not TextBox { IsVisible: true } Box
            || !ReferenceEquals(Box.DataContext, Target)) return;
        this.InlineRenameBox = Box;
        Box.Text = RenameName(Target);
        var Length = Box.Text.Length;
        if (this.InlineRenameTarget is FileEntry { IsDirectory: false })
        {
            var Extension = Path.GetExtension(Box.Text);
            if (Extension.Length < Length) Length -= Extension.Length;
        }
        if (!AppMain.SmokeTest)
        {
            if (Target is not FileEntry || !this.IsDetailsView) Box.BringIntoView();
            Box.Focus();
        }
        Box.Select(0, Length);
    }

    private void DetailsRenameRequestBringIntoView(object Sender, RequestBringIntoViewEventArgs E)
    {
        if (this.InlineRenameBox is { } Box && E.TargetObject is Visual Target
            && (ReferenceEquals(Box, Target) || Box.IsAncestorOf(Target)))
            E.Handled = true;
    }

    private void CancelInlineRename()
    {
        var Target = this.InlineRenameTarget;
        var Box = this.InlineRenameBox;
        this.InlineRenameTarget = null;
        this.InlineRenameBox = null;
        if (Target is null) return;
        if (Box is not null) Box.Text = RenameName(Target);
        SetRenaming(Target, false);
        if (this.FolderRefreshPending) this.ScheduleRefresh();
    }

    private async Task CommitInlineRenameAsync()
    {
        if (this.InlineRenameTarget is not { } Target || this.InlineRenameBox is not { } Box) return;
        var Name = Box.Text;
        var Navigation = this.InlineRenameNavigation;
        var Path = RenamePath(Target);
        this.CancelInlineRename();
        if (this.WindowClosed || Navigation != this.NavigationVersion
            || string.IsNullOrWhiteSpace(Name) || Name == RenameName(Target)) return;
        string? NewPath = null;
        var Success = await this.RunOperationAsync(LanguageService.Text("Renaming"),
            () => { CDir.Services.ShellContextMenu.Rename(IntPtr.Zero, [Path], Name, AppMain.SmokeTest);
                NewPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, Name); },
            LanguageService.Text("RenameComplete"), RequiresSta: true);
        if (this.WindowClosed || Navigation != this.NavigationVersion) return;
        if (Success && NewPath is not null && Target is FileEntry) this.SelectPath(NewPath);
        if (!Success && Target is FileEntry && this.Entries.Any(Entry => SamePath(Entry.FullPath, Path)))
        {
            this.BeginFileRename(Path);
            if (this.InlineRenameBox is { } Retry) { Retry.Text = Name; Retry.SelectAll(); }
        }
    }

    internal void InlineRenamePreviewMouseDown(MouseButtonEventArgs E)
    {
        if (this.InlineRenameTarget is null) return;
        if (this.InlineRenameBox is not { } Box) { this.CancelInlineRename(); return; }
        for (var Source = E.OriginalSource as DependencyObject; Source is not null;)
        {
            if (ReferenceEquals(Source, Box)) return;
            Source = Source is FrameworkContentElement Content ? Content.Parent : VisualTreeHelper.GetParent(Source);
        }
        this.InlineRenameTask = this.CommitInlineRenameAsync();
    }

    private async void InlineRenameLostFocus(object Sender, KeyboardFocusChangedEventArgs E)
    {
        if (!ReferenceEquals(Sender, this.InlineRenameBox)) return;
        await (this.InlineRenameTask = this.CommitInlineRenameAsync());
    }

    internal bool HandleInlineRenameKey(KeyEventArgs E)
    {
        if (this.InlineRenameTarget is null) return false;
        if (E.Key == Key.Escape)
        {
            E.Handled = true;
            this.CancelInlineRename();
            this.FocusMainFilePanel();
            return true;
        }
        if (E.OriginalSource is not DependencyObject Source
            || !ReferenceEquals(FindAncestor<TextBox>(Source), this.InlineRenameBox)) return false;
        if (E.Key is Key.Enter or Key.Tab)
        {
            E.Handled = true;
            this.InlineRenameTask = ConfirmAsync();
            async Task ConfirmAsync()
            {
                var Navigation = this.NavigationVersion;
                await this.CommitInlineRenameAsync();
                if (this.InlineRenameTarget is null && Navigation == this.NavigationVersion) this.FocusMainFilePanel();
            }
        }
        // Preserve text selection, clipboard, IME and undo inside the editor.
        return true;
    }

    private string CreateDefaultFolder(string Parent)
    {
        var Name = LanguageService.Text("NewFolder");
        for (var Index = 2; Directory.Exists(Path.Combine(Parent, Name)) || File.Exists(Path.Combine(Parent, Name)); Index++)
            Name = LanguageService.Text("NumberedNewFolder", Index);
        return CDir.Services.ShellContextMenu.CreateFolder(IntPtr.Zero, Parent, Name, AppMain.SmokeTest);
    }
}
