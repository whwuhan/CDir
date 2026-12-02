using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunSelectAllSmokeChecksAsync(List<string> Passed)
    {
        const int FileCount = 5000;
        var InitialPath = this.CurrentPath;
        var InitialView = this.Settings.FileView;
        var InitialSize = this.Settings.FileViewIconSize;
        var Fixture = Path.Combine(AppMain.SmokeRoot!, "SelectAll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Fixture);
        for (var Index = 0; Index < FileCount; Index++) File.WriteAllBytes(Path.Combine(Fixture, $"File {Index:D5}.txt"), []);
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Select all UI smoke test failed: " + Name);
            Passed.Add(Name);
        }
        async Task Settle() => await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        try
        {
            this.ChangeFileView(FileViewMode.Details, FocusPanel: false, SaveImmediately: false);
            Check(await this.NavigateAsync(Fixture, RecordHistory: false), "Select all fixture opens");
            await Settle();
            Check(this.FileGrid.Items.Count == FileCount, "Select all fixture lists every file");

            var Timer = Stopwatch.StartNew();
            this.SelectAllVisibleFiles();
            Timer.Stop();
            Check(this.FileGrid.SelectedItems.Count == FileCount && this.FileTiles.SelectedItems.Count == 0,
                "Details select all does not mirror every item into the hidden tile view");
            Check(Timer.ElapsedMilliseconds < 2000, $"Details select all of {FileCount} files is fast ({Timer.ElapsedMilliseconds} ms)");

            this.ChangeFileView(FileViewMode.MediumIcons, FocusPanel: false, SaveImmediately: false);
            await Settle();
            Check(this.FileTiles.SelectedItems.Count == FileCount, "Switching to icons keeps the full selection");
            this.ClearFileSelection();
            await Settle();
            Check(this.FileGrid.SelectedItems.Count == 0 && this.FileTiles.SelectedItems.Count == 0, "Icon selection clears in both views");

            Timer.Restart();
            this.SelectAllVisibleFiles();
            Timer.Stop();
            Check(this.FileGrid.SelectedItems.Count == FileCount && this.FileTiles.SelectedItems.Count == FileCount,
                "Icon select all selects every tile");
            Check(Timer.ElapsedMilliseconds < 2000, $"Icon select all of {FileCount} files is fast ({Timer.ElapsedMilliseconds} ms)");

            var Last = this.FileGrid.Items.Cast<FileEntry>().Last();
            this.FileGrid.SelectedItems.Remove(Last);
            Check(this.FileTiles.SelectedItems.Count == FileCount - 1 && !this.FileTiles.SelectedItems.Contains(Last),
                "Deselecting one item after select all updates the tile selection");

            this.ChangeFileView(FileViewMode.Details, FocusPanel: false, SaveImmediately: false);
            await Settle();
            Check(this.FileGrid.SelectedItems.Count == FileCount - 1, "Returning to details keeps the selection");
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
