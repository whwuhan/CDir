using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CDir.Models;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunMainPanelNavigationSmokeChecksAsync(List<string> Passed)
    {
        await this.RunFileListScrollTailSmokeChecksAsync(Passed);
        await this.RunSmoothScrollingSmokeChecksAsync(Passed);
        await this.RunFileThumbDragChecksAsync(Passed);
        await this.RunProgressiveDirectoryLoadingSmokeChecksAsync(Passed);
        var Initial = this.CurrentPath;
        var Fixture = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Main panel navigation " + Guid.NewGuid().ToString("N"))).FullName;
        var Child = Directory.CreateDirectory(Path.Combine(Fixture, "Child 中文")).FullName;
        var Nested = Directory.CreateDirectory(Path.Combine(Child, "Nested")).FullName;
        File.WriteAllText(Path.Combine(Nested, "Deep.txt"), "deep");
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Main-panel navigation UI check failed: " + Name);
            Passed.Add(Name);
        }
        try
        {
            Check(await this.NavigateAsync(Fixture), "Open the main-panel navigation fixture");
            var Entry = this.Entries.Single();
            var BeforeVersion = this.NavigationVersion;
            var BeforeHistory = this.History.Count;
            this.FileGrid.SelectedItem = Entry;
            this.FileGrid.UpdateLayout();
            var Row = (DataGridRow)this.FileGrid.ItemContainerGenerator.ContainerFromItem(Entry);
            Check(this.FileGrid.SelectedItem == Entry && SamePath(this.CurrentPath, Fixture)
                && this.NavigationVersion == BeforeVersion && this.History.Count == BeforeHistory && this.Entries.Count == 1,
                "Selecting a folder leaves the directory and history unchanged without showing descendants");
            Check(FindVisualChild<ToggleButton>(Row) is null, "Main-panel folder rows have no expansion arrows");
            var Click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent, Source = Row };
            this.FileGrid.RaiseEvent(Click);
            var Deadline = Environment.TickCount64 + 10000;
            while (this.Loading && Environment.TickCount64 < Deadline) await Task.Delay(20);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(Click.Handled && !this.Loading && SamePath(this.CurrentPath, Child) && SamePath(this.AddressBox.Text, Child)
                && this.NavigationVersion == BeforeVersion + 1 && this.History.Count == BeforeHistory + 1,
                "Double-clicking a main-panel folder enters it once and updates the address and history");
            Check(this.Entries.Count == 1 && SamePath(this.Entries[0].FullPath, Nested)
                && this.Watcher is { IncludeSubdirectories: false }, "The main panel only lists immediate children and watches the current directory");
            await this.BackAsync();
            Check(SamePath(this.CurrentPath, Fixture) && this.Entries.Count == 1 && SamePath(this.Entries[0].FullPath, Child),
                "Going back restores the flat parent-directory listing");
            var Obsolete = this.NavigateAsync(Child, SyncNavigationTree: false);
            var OldRead = this.NavigationReadCancellation?.Token;
            var AlreadyCompleted = Obsolete.IsCompleted;
            var Latest = this.NavigateAsync(Fixture, SyncNavigationTree: false);
            var ObsoleteResult = await Obsolete;
            Check((AlreadyCompleted || OldRead?.IsCancellationRequested == true && !ObsoleteResult) && await Latest
                && SamePath(this.CurrentPath, Fixture) && !this.Loading,
                "Rapid navigation cancels the superseded directory read and only presents the latest destination");
        }
        finally
        {
            await this.NavigateAsync(Initial);
            this.RefreshTimer.Stop();
            if (!AppMain.IsInsideSmokeScope(Fixture) || (File.GetAttributes(Fixture) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned main-panel navigation fixture.");
            Directory.Delete(Fixture, true);
        }
    }

    private async Task RunProgressiveDirectoryLoadingSmokeChecksAsync(List<string> Passed)
    {
        var Previous = this.CurrentPath;
        var Folder = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Progressive directory")).FullName;
        const int Directories = 192, Files = 512;
        await Task.Run(() =>
        {
            for (var Index = 0; Index < Directories; Index++) Directory.CreateDirectory(Path.Combine(Folder, $"Folder {Index:0000}"));
            for (var Index = 0; Index < Files; Index++) File.WriteAllText(Path.Combine(Folder, $"File {Index:0000}.txt"), "");
        });
        var SawFileFirstPage = false;
        var SawTreeFirstPage = false;
        var SameView = true;
        System.ComponentModel.ICollectionView? FirstView = null;
        TaskCompletionSource? PartialFrame = null;
        FolderNode? Branch = null;
        void ReadFrame(object? Sender, EventArgs E)
        {
            if (!SamePath(this.CurrentPath, Folder)) return;
            if (this.Entries.Count is > 0 and < Files + Directories && this.View is { } View)
            {
                SawFileFirstPage = true;
                FirstView ??= View;
                SameView &= ReferenceEquals(FirstView, View);
                PartialFrame?.TrySetResult();
            }
            Branch ??= this.AllVersionNodes().FirstOrDefault(Node => SamePath(Node.FullPath, Folder));
            SawTreeFirstPage |= Branch is { IsExpanded: true, IsLoaded: false }
                && Branch.Children.Count is > 0 and < Directories && !Branch.Children[0].IsPlaceholder;
        }
        CompositionTarget.Rendering += ReadFrame;
        try
        {
            var Opened = await this.NavigateAsync(Folder);
            if (!Opened || !SawFileFirstPage || !SawTreeFirstPage || !SameView || !ReferenceEquals(FirstView, this.View)
                || this.Entries.Count != Files + Directories || Branch?.Children.Count != Directories)
                throw new InvalidOperationException($"Progressive directory check failed (opened={Opened}, file frame={SawFileFirstPage}, tree frame={SawTreeFirstPage}, same view={SameView}, files={this.Entries.Count}, tree={Branch?.Children.Count}).");
            Passed.Add("A large directory paints a partial file view and expanded tree before filling both in place");
            var FirstChild = Branch.Children[0];
            Directory.CreateDirectory(Path.Combine(Folder, "New folder"));
            await this.RefreshAsync(RefreshTree: true);
            if (Branch.Children.Count != Directories + 1 || !ReferenceEquals(FirstChild, Branch.Children[0])
                || !ReferenceEquals(FirstView, this.View) || this.Entries.Count != Files + Directories + 1)
                throw new InvalidOperationException("Refreshing a progressively loaded directory replaced existing content or missed the new folder.");
            Passed.Add("Refresh retains the progressively loaded file view and tree nodes while applying a new child");

            var Other = FirstChild.FullPath;
            var Marker = Path.Combine(Other, "Current folder.txt");
            File.WriteAllText(Marker, "");
            PartialFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var Loading = this.NavigateAsync(Folder, SyncNavigationTree: false);
            if (await Task.WhenAny(Loading, PartialFrame.Task) == Loading)
                throw new InvalidOperationException("The directory completed before a partial frame could be observed.");
            var Switched = await this.NavigateAsync(Other, SyncNavigationTree: false);
            if (!Switched || await Loading || this.Entries.Count != 1 || !SamePath(this.Entries[0].FullPath, Marker)
                || this.FolderListingCompletion is not null)
                throw new InvalidOperationException("Switching folders during a batch load leaked older rows into the current view.");
            Passed.Add("Navigating away while a listing is loading rejects the old directory batches");
        }
        finally
        {
            CompositionTarget.Rendering -= ReadFrame;
            await this.NavigateAsync(Previous, RecordHistory: false);
        }
    }
}
