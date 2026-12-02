using System.IO;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunSidebarCategorySyncSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Sidebar category sync check failed: " + Name);
            Passed.Add(Name);
        }
        var Fixture = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "CategorySync-" + Guid.NewGuid().ToString("N"))).FullName;
        var First = Directory.CreateDirectory(Path.Combine(Fixture, "First 书签")).FullName;
        var Second = Directory.CreateDirectory(Path.Combine(Fixture, "Second")).FullName;
        ExplorerTab? Other = null;
        SidebarCategory? Category = null;
        try
        {
            Other = this.HostWindow.AddTab();
            await Other.WaitUntilReadyAsync();
            this.HostWindow.SelectTab(this);
            SidebarCategory? Mirror() => Other!.CustomCategories.SingleOrDefault(Item => Item.Id == Category!.Id);

            Check(this.TryAddSidebarCategory("Synced Bookmarks"), "A category can be added in the active tab");
            Category = this.CustomCategories[^1];
            Check(Mirror() is { Name: "Synced Bookmarks" } && Other.SidebarSections.Contains(Mirror()!),
                "A new category appears in the other tab's sidebar");

            this.AddFoldersToCategory(Category, [new FileEntry { FullPath = First, IsDirectory = true }]);
            var Kept = Mirror()?.Folders.SingleOrDefault(Folder => SamePath(Folder.FullPath, First));
            Check(Kept is not null, "A bookmark added in one tab appears in the other tab");

            this.AddFoldersToCategory(Category, [new FileEntry { FullPath = Second, IsDirectory = true }]);
            Check(Mirror()!.Folders.Count == 2 && ReferenceEquals(Mirror()!.Folders[0], Kept) && SamePath(Mirror()!.Folders[1].FullPath, Second),
                "Later bookmarks sync in order while the other tab keeps its existing bookmark trees");

            var Removed = Mirror()!.Folders[0];
            Mirror()!.Folders.Remove(Removed);
            Other.SaveSidebarCategories();
            Check(Category.Folders.Count == 1 && SamePath(Category.Folders[0].FullPath, Second),
                "Removing a bookmark in the other tab syncs back to the first tab");

            Check(Other.TryRenameSidebarCategory(Mirror()!, "Renamed Bookmarks") && Category.Name == "Renamed Bookmarks",
                "Renaming a category syncs to every tab");

            this.CustomCategories.Remove(Category);
            this.SidebarSections.Remove(Category);
            this.SaveSidebarCategories();
            Check(Mirror() is null && !Other.SidebarSections.OfType<SidebarCategory>().Any(Item => Item.Name == "Renamed Bookmarks"),
                "Deleting a category removes it from the other tab");
            Category = null;
        }
        finally
        {
            if (Category is not null && this.CustomCategories.Remove(Category))
            {
                this.SidebarSections.Remove(Category);
                this.SaveSidebarCategories();
            }
            if (Other is not null && this.HostWindow.Tabs.Contains(Other)) this.HostWindow.CloseTab(Other);
            this.HostWindow.SelectTab(this);
            if (!AppMain.IsInsideSmokeScope(Fixture) || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned category sync fixture.");
            Directory.Delete(Fixture, true);
        }
    }
}
