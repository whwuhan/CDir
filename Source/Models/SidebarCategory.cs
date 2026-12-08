using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;

namespace CDir.Models;

public sealed class SidebarCategory : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string CategoryName = "";
    public string Name
    {
        get => this.CategoryName;
        set
        {
            if (this.CategoryName == value) return;
            this.CategoryName = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }
    public bool IsExpanded { get; set; } = true;
    public ObservableCollection<CategoryFolder> Folders { get; set; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public SidebarCategory Clone()
    {
        var Copy = new SidebarCategory { Id = this.Id, Name = this.Name.Trim(), IsExpanded = this.IsExpanded };
        var Ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var Folder in this.Folders ?? [])
        {
            try
            {
                if (Folder is null || string.IsNullOrWhiteSpace(Folder.FullPath) || !Path.IsPathFullyQualified(Folder.FullPath)) continue;
                var FullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder.FullPath));
                // Older settings only stored paths. The category and saved order give
                // those shortcuts the same identity when opened by different tabs.
                var Id = string.IsNullOrWhiteSpace(Folder.Id) ? $"legacy:{this.Id}:{Copy.Folders.Count}" : Folder.Id;
                if (!Ids.Add(Id))
                {
                    Id = Guid.NewGuid().ToString("N");
                    Ids.Add(Id);
                }
                Copy.Folders.Add(new CategoryFolder { Id = Id, FullPath = FullPath });
            }
            catch (Exception Error) when (Error is ArgumentException or NotSupportedException or IOException) { }
        }
        return Copy;
    }
}
