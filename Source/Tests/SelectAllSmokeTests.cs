using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;
using CDir.Controls;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunSelectAllSmokeChecksAsync(List<string> Passed)
    {
        const int FileCount = 15000;
        const int FolderCount = SidebarTreeViewport.FullPreparationRowLimit + 128;
        const int ItemCount = FileCount + FolderCount;
        var InitialPath = this.CurrentPath;
        var InitialView = this.Settings.FileView;
        var InitialSize = this.Settings.FileViewIconSize;
        var Fixture = Path.Combine(AppMain.SmokeRoot!, "SelectAll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Fixture);
        await Task.Run(() =>
        {
            for (var Index = 0; Index < FileCount; Index++) File.WriteAllBytes(Path.Combine(Fixture, $"File {Index:D5}.txt"), []);
            for (var Index = 0; Index < FolderCount; Index++) Directory.CreateDirectory(Path.Combine(Fixture, $"Folder {Index:D5}"));
        });
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Select all UI smoke test failed: " + Name);
            Passed.Add(Name);
        }
        async Task Settle() => await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        try
        {
            this.ChangeFileView(FileViewMode.Details, FocusPanel: false, SaveImmediately: false);
            var Timer = Stopwatch.StartNew();
            Check(await this.NavigateAsync(Fixture), "Select all fixture opens");
            await Settle();
            Passed.Add($"Large folder navigation and layout took {Timer.ElapsedMilliseconds} ms");
            Check(this.FileGrid.Items.Count == ItemCount && this.VisibleDirectoryCount == FolderCount
                && this.FileGrid.Items[0] is FileEntry { IsDirectory: true, Name: "Folder 00000" },
                "Large folder navigation lists every file and folder in natural folders-first order");
            var Node = this.FolderTree.SelectedItem as FolderNode;
            Check(Node is { IsLoaded: true, IsExpanded: true } && SamePath(Node.FullPath, Fixture) && Node.Children.Count == FolderCount,
                "Large folder navigation automatically expands the sidebar branch and loads all children");
            var RootItem = (TreeViewItem)this.FolderTree.ItemContainerGenerator.ContainerFromItem(this.Roots[0]);
            var FolderItem = (TreeViewItem)RootItem.ItemContainerGenerator.ContainerFromItem(Node!);
            // The automatic reveal can leave the folder header at the bottom of
            // the viewport. Place it above the fold to exercise its child rows.
            var HeaderY = FolderItem.TranslatePoint(new System.Windows.Point(), this.SidebarScroll).Y;
            this.SidebarScroll.ScrollToVerticalOffset(this.SidebarScroll.VerticalOffset + HeaderY - this.SidebarScroll.ViewportHeight / 3);
            await Settle();
            int Realized() => Enumerable.Range(0, FolderCount)
                .Count(Index => FolderItem.ItemContainerGenerator.ContainerFromIndex(Index) is TreeViewItem);
            var InitialRealized = Realized();
            var FolderPanel = SidebarTreeItemsPanel.For(FolderItem);
            Check(InitialRealized > 0 && InitialRealized < 160
                && FolderItem.ItemContainerGenerator.ContainerFromIndex(FolderCount - 1) is null,
                $"Only sidebar rows near the viewport are realized after automatic expansion ({InitialRealized} realized, "
                + $"{FolderPanel?.RowCount} model rows, expanded={FolderItem.IsExpanded}, height={FolderItem.ActualHeight:F0}, "
                + $"top={FolderItem.TranslatePoint(new System.Windows.Point(), this.SidebarScroll).Y:F0}, viewport={this.SidebarScroll.ViewportHeight:F0})");
            this.SidebarScroll.ScrollToEnd();
            await Settle(); await Settle();
            Check(FolderItem.ItemContainerGenerator.ContainerFromIndex(FolderCount - 1) is TreeViewItem
                && FolderItem.ItemContainerGenerator.ContainerFromIndex(0) is null && Realized() < 160,
                "Scrolling to the end realizes the last folder and releases the first rows");
            this.SidebarScroll.ScrollToTop();
            await Settle(); await Settle();
            var Toggle = (System.Windows.Controls.Primitives.ToggleButton)FolderItem.Template.FindName("Expander", FolderItem);
            Toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
            await Settle();
            Toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
            await Settle(); await Settle();
            Check(Node!.IsExpanded && Realized() is > 0 and < 160, "Manually reopening a wide branch keeps sidebar realization bounded");
            var LastFolder = Node.Children[^1];
            Check(await this.NavigateAsync(LastFolder.FullPath), "Navigation can open an unrealized sidebar folder");
            await Settle();
            Check(ReferenceEquals(this.FolderTree.SelectedItem, LastFolder)
                && FolderItem.ItemContainerGenerator.ContainerFromItem(LastFolder) is TreeViewItem LastItem
                && LastItem.TranslatePoint(new System.Windows.Point(), this.SidebarScroll).Y is var Top
                && Top >= 0 && Top < this.SidebarScroll.ViewportHeight,
                "Navigation realizes and reveals a selected folder outside the previous viewport");
            await this.BackAsync();

            Timer.Restart();
            this.SelectAllVisibleFiles();
            Timer.Stop();
            Check(this.FileGrid.SelectedItems.Count == ItemCount && this.FileTiles.SelectedItems.Count == 0,
                "Details select all does not mirror every item into the hidden tile view");
            AppMain.RecordSmokeProgress($"Details select all of {ItemCount} items took {Timer.ElapsedMilliseconds} ms");
            Check(Timer.ElapsedMilliseconds < 2000, $"Details select all of {ItemCount} items is fast ({Timer.ElapsedMilliseconds} ms)");

            Check(await this.NavigateAsync(Path.Combine(Fixture, "Folder 00000"), RevealTree: false, SyncNavigationTree: false),
                "Leaving the large folder captures its complete selection");
            Timer.Restart();
            await this.BackAsync();
            Timer.Stop();
            Check(SamePath(this.CurrentPath, Fixture) && this.FileGrid.SelectedItems.Count == ItemCount,
                $"Back restores every selected item in the large folder ({Timer.ElapsedMilliseconds} ms)");

            this.ChangeFileView(FileViewMode.MediumIcons, FocusPanel: false, SaveImmediately: false);
            await Settle();
            Check(this.FileTiles.SelectedItems.Count == ItemCount, "Switching to icons keeps the full selection");
            this.ClearFileSelection();
            await Settle();
            Check(this.FileGrid.SelectedItems.Count == 0 && this.FileTiles.SelectedItems.Count == 0, "Icon selection clears in both views");

            Timer.Restart();
            this.SelectAllVisibleFiles();
            Timer.Stop();
            Check(this.FileGrid.SelectedItems.Count == ItemCount && this.FileTiles.SelectedItems.Count == ItemCount,
                "Icon select all selects every tile");
            AppMain.RecordSmokeProgress($"Icon select all of {ItemCount} items took {Timer.ElapsedMilliseconds} ms");
            Check(Timer.ElapsedMilliseconds < 2000, $"Icon select all of {ItemCount} items is fast ({Timer.ElapsedMilliseconds} ms)");

            var Allocated = GC.GetAllocatedBytesForCurrentThread();
            this.SelectAllVisibleFiles();
            Check(GC.GetAllocatedBytesForCurrentThread() - Allocated < 64 * 1024 && this.FileGrid.SelectedItems.Count == ItemCount,
                "Repeated select all keeps the selection without allocating another selection batch");

            var Last = this.FileGrid.Items.Cast<FileEntry>().Last();
            this.FileGrid.SelectedItems.Remove(Last);
            Check(this.FileTiles.SelectedItems.Count == ItemCount - 1 && !this.FileTiles.SelectedItems.Contains(Last),
                "Deselecting one item after select all updates the tile selection");

            this.ChangeFileView(FileViewMode.Details, FocusPanel: false, SaveImmediately: false);
            await Settle();
            Check(this.FileGrid.SelectedItems.Count == ItemCount - 1, "Returning to details keeps the selection");

            var Categories = this.CustomCategories.ToArray();
            var SidebarOrder = this.SidebarSections.Select(this.SidebarSectionKey).ToArray();
            try
            {
                this.TryAddSidebarCategory("Wide folder viewport");
                var Category = this.CustomCategories.Last();
                this.TryMoveSidebarSection(Category, 0);
                this.AddFoldersToCategory(Category, [new FileEntry { FullPath = Fixture, IsDirectory = true }]);
                await Settle();
                var Section = this.SidebarSectionElement(Category)!;
                Check(await this.NavigateAsync(Fixture, TreeKey: this.TreeKeyForSection(Section)),
                    "A bookmark can open the large folder with automatic expansion");
                this.SidebarScroll.ScrollToTop();
                await Settle(); await Settle();
                var Bookmark = Category.Folders.Single().Node;
                var BookmarkedTree = FindVisualChild<SidebarVirtualizedTree>(this.SidebarRootHeader(Section, Bookmark)!);
                Check(Bookmark.IsExpanded && Bookmark.Children.Count == FolderCount
                    && BookmarkedTree is { UseVirtualization: true } && SidebarTreeItemsPanel.For(BookmarkedTree)?.Children.Count is > 0 and < 160,
                    "A wide bookmark also uses the shared sidebar viewport");
            }
            finally { this.RestoreSidebarCategories(Categories, SidebarOrder); }
        }
        finally
        {
            this.FileGrid.SelectedItems.Clear();
            this.ChangeFileView(InitialView, InitialSize, FocusPanel: false, SaveImmediately: false);
            await this.NavigateAsync(InitialPath, RecordHistory: false);
            if (!AppMain.IsInsideSmokeScope(Fixture) || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned select all fixture.");
            Directory.Delete(Fixture, true);
        }
    }
}
