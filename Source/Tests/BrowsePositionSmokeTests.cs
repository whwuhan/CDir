using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunBrowsePositionSmokeAsync(List<string> Passed)
    {
        var Initial = this.CurrentPath;
        var Mode = this.Settings.FileView;
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Browse positions")).FullName;
        for (var Index = 0; Index < 180; Index++) Directory.CreateDirectory(Path.Combine(Root, "Folder " + Index.ToString("D3")));
        var Target = Path.Combine(Root, "Folder 140");
        File.WriteAllText(Path.Combine(Target, "Child.txt"), "Owned navigation fixture");
        var NameColumn = this.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name));
        var NameWidth = NameColumn.Width;
        var AutoFit = this.Settings.AutoFitColumnsOnNavigation;
        async Task Settle() { this.UpdateLayout(); await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle); }
        void Check(bool Value, string Message)
        {
            if (!Value) throw new InvalidOperationException("Browse position: " + Message);
            Passed.Add(Message);
        }
        try
        {
            this.Settings.AutoFitColumnsOnNavigation = false;
            foreach (var View in new[] { FileViewMode.Details, FileViewMode.LargeIcons, FileViewMode.List, FileViewMode.Tiles })
            {
                await this.NavigateAsync(Root);
                this.ChangeFileView(View);
                this.SelectPath(Target);
                await Settle();
                var Viewer = FindVisualChild<ScrollViewer>(this.ActiveFileControl)!;
                if (View == FileViewMode.Details)
                {
                    NameColumn.Width = 4000;
                    Viewer.ScrollToHorizontalOffset(160);
                    await Settle();
                    Check(Viewer.HorizontalOffset > 0, "The parent folder has a horizontally scrolled details view");
                }
                var Offset = Viewer.VerticalOffset;
                var Horizontal = Viewer.HorizontalOffset;
                Check(Offset > 0 || Horizontal > 0, View + " history fixture is scrolled away from the start");
                await this.OpenSelectedAsync();
                if (View == FileViewMode.Details)
                {
                    await Settle();
                    Check(SamePath(this.CurrentPath, Target) && Viewer.ScrollableWidth > 0 && Viewer.HorizontalOffset < 0.5,
                        "Opening a different folder starts the details view at the left edge even when its columns overflow");
                }
                await this.BackAsync();
                await Settle();
                Viewer = FindVisualChild<ScrollViewer>(this.ActiveFileControl)!;
                Check(SamePath(this.CurrentPath, Root) && this.SelectedEntries().SingleOrDefault()?.FullPath == Target
                    && Math.Abs(Viewer.VerticalOffset - Offset) < 1 && Math.Abs(Viewer.HorizontalOffset - Horizontal) < 1,
                    View + " Back restores the entered folder's selection and exact viewport");
                await this.ForwardAsync();
                Check(SamePath(this.CurrentPath, Target), View + " Forward retains the child history entry");
                if (View == FileViewMode.Details) NameColumn.Width = NameWidth;
            }
            this.ChangeFileView(FileViewMode.Details);
            await this.NavigateAsync(Root);
            this.SearchBox.Text = "Folder 1";
            await this.SearchTask;
            this.SelectPath(Target);
            await Settle();
            var SearchOffset = FindVisualChild<ScrollViewer>(this.ActiveFileControl)!.VerticalOffset;
            await this.OpenSelectedAsync();
            await this.BackAsync();
            Check(this.SearchBox.Text == "Folder 1" && this.SelectedEntries().SingleOrDefault()?.FullPath == Target
                && Math.Abs(FindVisualChild<ScrollViewer>(this.ActiveFileControl)!.VerticalOffset - SearchOffset) < 1,
                "Back restores filtered results and their previous viewport");
            await this.NavigateAsync(Path.Combine(Root, "Folder 010"));
            Check(!this.ForwardButton.IsEnabled, "A new navigation discards the old forward branch");
        }
        finally
        {
            NameColumn.Width = NameWidth;
            this.Settings.AutoFitColumnsOnNavigation = AutoFit;
            this.SearchBox.Clear();
            await this.NavigateAsync(Initial);
            this.ChangeFileView(Mode);
        }
    }
}
