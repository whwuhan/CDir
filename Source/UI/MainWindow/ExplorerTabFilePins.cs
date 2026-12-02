using System.Windows;
using System.Windows.Controls;
using CDir.Localization;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    public const double FilePinButtonWidth = 24;
    private HashSet<string> PinnedFilePaths = new(StringComparer.OrdinalIgnoreCase);

    private List<string>? CapturePinnedFilePaths() => this.PinnedFilePaths.Count == 0
        ? null : this.PinnedFilePaths.Order(StringComparer.OrdinalIgnoreCase).ToList();

    private void FilePinClick(object Sender, RoutedEventArgs E)
    {
        E.Handled = true;
        if (this.Loading || !this.IsDetailsView || this.IsVirtualLocation
            || Sender is not Button { DataContext: FileEntry { CanPin: true, IsRenaming: false } Entry }) return;

        var Paths = new HashSet<string>(this.PinnedFilePaths, StringComparer.OrdinalIgnoreCase);
        var Pin = Paths.Add(Entry.FullPath);
        if (!Pin) Paths.Remove(Entry.FullPath);
        this.PinnedFilePaths = Paths;
        this.RefreshBackgroundLayout(Reveal: Pin);
        if (!this.SaveSettings()) this.ShowNotice(LanguageService.Text("SettingsSaveError"), true);

        foreach (var Window in Application.Current.Windows.OfType<MainWindow>().ToArray())
            foreach (var Page in Window.Tabs.ToArray())
            {
                if (ReferenceEquals(Page, this) || Page.WindowClosed
                    || !string.Equals(Page.SidebarSettingsScope, this.SidebarSettingsScope, StringComparison.OrdinalIgnoreCase)) continue;
                Page.PinnedFilePaths = Paths;
                if (!Page.IsVirtualLocation && Page.Entries.Any(Item => string.Equals(Item.FullPath, Entry.FullPath, StringComparison.OrdinalIgnoreCase)))
                    Page.RefreshBackgroundLayout(Reveal: false);
            }
    }
}
