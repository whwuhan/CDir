using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunWorkspaceRecoverySmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Workspace recovery UI check failed: " + Name);
            Passed.Add(Name);
        }
        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "Recovery-" + Guid.NewGuid().ToString("N"))).FullName;
        var First = Directory.CreateDirectory(Path.Combine(Root, "First 中文")).FullName;
        var Second = Directory.CreateDirectory(Path.Combine(Root, "Second Folder")).FullName;
        File.WriteAllText(Path.Combine(Second, "Selected.txt"), "Owned recovery fixture");
        var SettingsFile = Path.Combine(Root, "Settings.json");
        var WorkspaceFile = SettingsFile + ".workspace.json";
        DurableJsonStore.Write(SettingsFile, JsonSerializer.Serialize(new AppSettings { LastPath = First }));
        DurableJsonStore.Write(WorkspaceFile, JsonSerializer.Serialize(new
        {
            Tabs = new[] { new { Settings = new { LastPath = First, Shortcuts = new Dictionary<string, string> { ["QuickEditText"] = "F9" }, SeparatePinnedEditorTabs = true } } },
            EditorWindows = new[] { new { Tabs = new[] { new { Path = Path.Combine(Second, "Selected.txt"), Text = "Legacy draft" } } } }
        }));
        MainWindow? Probe = null;
        async Task Open()
        {
            Probe = new MainWindow(SettingsFile, RestoreWorkspace: true) { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
            Probe.Show();
            await Probe.ActiveTab!.WaitUntilReadyAsync();
            await Probe.WorkspaceRestored;
        }
        try
        {
            await Open();
            var A = Probe!.ActiveTab!;
            Check(SamePath(A.CurrentPath, First) && A.ShortcutBindings["OpenWithDefault"] == "F9"
                && !Probe.OwnedWindows.Cast<Window>().Any(Window => Window.GetType().Name.Contains("TextEditor")),
                "Legacy workspaces restore file tabs and migrate their custom open key without restoring the removed editor");
            var Original = WorkspaceDeltaStore.ReadText(WorkspaceFile);
            A.SetTabAlias("Kept first");
            var B = Probe.AddTab();
            await B.WaitUntilReadyAsync();
            await B.NavigateAsync(Second);
            B.SetTabAlias("Recovered 中文");
            B.ChangeGridLines(false);
            B.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name)).Width = new DataGridLength(333);
            B.SelectPath(Path.Combine(Second, "Selected.txt"));
            Probe.Width = 1100;
            Probe.Height = 720;
            await Task.Delay(2300);
            Check(WorkspaceDeltaStore.ReadText(WorkspaceFile) == Original && Probe.WorkspaceWriteCount == 0,
                "Folder, tab, selection and layout changes never write a workspace while CDir remains open");
            Probe.RequestExit(); Probe = null;
            var Saved = WorkspaceDeltaStore.Read(WorkspaceFile)!;
            Check(Saved is { Tabs.Count: 2, ActiveTab: 1 } && Saved.Tabs[1].Alias == "Recovered 中文"
                && SamePath(Saved.Tabs[1].Settings.LastPath!, Second) && !Saved.Tabs[1].Settings.ShowGridLines,
                "Normal exit saves ordered tabs, active directory, aliases and current configuration");
            Check(Math.Abs(Saved.Width - 1100) < 1 && Math.Abs(Saved.Height - 720) < 1
                && Saved.Tabs[1].ColumnWidths[nameof(FileEntry.Name)] == 333
                && Saved.Tabs[1].SelectedPaths.Contains(Path.Combine(Second, "Selected.txt")),
                "The exit snapshot captures window bounds, column widths and selection");
            // Model an interrupted write and an orphan temporary file. The valid
            // backup must restore the last complete state without running a close handler.
            var Complete = WorkspaceDeltaStore.ReadText(WorkspaceFile);
            DurableJsonStore.Write(WorkspaceFile, Complete);
            File.WriteAllText(WorkspaceFile, "{interrupted");
            File.WriteAllText(WorkspaceFile + ".interrupted.tmp", "{unfinished");
            await Open();
            var Restored = Probe!.ActiveTab!;
            Check(Probe.Tabs.Count == 2 && Probe.Tabs[0].TabAlias == "Kept first" && Restored.TabAlias == "Recovered 中文"
                && SamePath(Restored.CurrentPath, Second) && !Restored.Settings.ShowGridLines,
                "Reopening restores the last complete backup when the main workspace file is interrupted");
            Check(Restored.FileGrid.Columns.Single(Column => Column.SortMemberPath == nameof(FileEntry.Name)).Width.Value == 333
                && Restored.SelectedEntries().Any(Entry => Entry.Name == "Selected.txt")
                && Restored.History.Count >= 2 && Restored.HistoryIndex == Restored.History.Count - 1,
                "Workspace restoration retains columns, selection and navigation history");
            Restored.Settings.ShowHidden = true;
            Check(Restored.SaveSettings(SettingsFile), "Recovery settings use a durable atomic write");
            DurableJsonStore.Write(SettingsFile, File.ReadAllText(SettingsFile));
            File.WriteAllText(SettingsFile, "{partial");
            Check(ReadSettings(SettingsFile).ShowHidden, "A damaged settings file falls back to its complete backup");
            var Backup = File.ReadAllText(SettingsFile + ".bak");
            DurableJsonStore.Write(SettingsFile, JsonSerializer.Serialize(new AppSettings()));
            Check(File.ReadAllText(SettingsFile + ".bak") == Backup,
                "Replacing a corrupt primary preserves its known-good backup");
        }
        finally { Probe?.RequestExit(); }
    }

    private async Task RunWorkspaceScrollSaveSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Workspace exit-only UI check failed: " + Name);
            Passed.Add(Name);
        }

        var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, "ScrollSave")).FullName;
        var Folder = Directory.CreateDirectory(Path.Combine(Root, "Files")).FullName;
        for (var Index = 0; Index < 1200; Index++)
            File.WriteAllText(Path.Combine(Folder, $"File {Index:D4}.txt"), "");
        var Settings = Path.Combine(Root, "Settings.json");
        var Workspace = Settings + ".workspace.json";
        DurableJsonStore.Write(Settings, JsonSerializer.Serialize(new AppSettings { LastPath = Folder }));
        // Seed a legacy checkpoint whose next write must compact its oversized journal.
        WorkspaceDeltaStore.Write(Workspace, JsonSerializer.Serialize(new WorkspaceState
        {
            Tabs = [new WorkspaceTabState { Settings = new AppSettings { LastPath = Folder, FileView = FileViewMode.Details } }]
        }));
        var Journal = WorkspaceDeltaStore.JournalPath(Workspace);
        WorkspaceDeltaStore.Write(Workspace, JsonSerializer.Serialize(new WorkspaceState
        {
            Tabs = [new WorkspaceTabState { Settings = new AppSettings { LastPath = Folder, FileView = FileViewMode.Details }, ScrollOffset = 4 }]
        }));
        File.AppendAllText(Journal, "[" + new string(' ', 1024 * 1024) + "]\n");
        var BaseBefore = File.ReadAllText(Workspace);
        var JournalBytes = new FileInfo(Journal).Length;

        var Window = new MainWindow(Settings, RestoreWorkspace: true)
            { Owner = this.HostWindow, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            Window.Show();
            await Window.WorkspaceRestored;
            var Page = Window.ActiveTab!;
            await Page.WaitUntilReadyAsync();
            var Viewer = FindVisualChild<ScrollViewer>(Page.ActiveFileControl)!;
            var Clock = Stopwatch.StartNew();
            var Worst = 0d;
            var Jumps = 0;
            do
            {
                Window.Width = Window.Width == 1080 ? 1100 : 1080;
                var Jump = Stopwatch.StartNew();
                Viewer.ScrollToVerticalOffset(Viewer.ScrollableHeight * (Jumps++ % 2 == 0 ? .75 : .25));
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Worst = Math.Max(Worst, Jump.Elapsed.TotalMilliseconds);
                await Task.Delay(100);
            } while (Clock.Elapsed < TimeSpan.FromSeconds(3.2));
            var Offset = Viewer.VerticalOffset;
            var Width = Window.Width;
            Check(Offset > 0 && Window.WorkspaceWriteCount == 0 && Window.WorkspaceCaptureCount == 0
                && File.ReadAllText(Workspace) == BaseBefore && new FileInfo(Journal).Length == JournalBytes,
                $"No workspace write or compaction during {Jumps} scroll jumps and resizes in a 1,200-file folder (slowest dispatcher/layout turn: {Worst:F1} ms)");
            Window.RequestExit();
            Check(Page.WindowClosed && new FileInfo(Journal).Length == 0
                && WorkspaceDeltaStore.Read(Workspace) is { } Saved && Saved.Tabs[0].ScrollOffset == Offset && Math.Abs(Saved.Width - Width) < 1,
                "The final scroll position and width are saved, and the oversized journal is compacted on normal exit");
        }
        finally { if (Window.IsVisible) Window.RequestExit(); }
    }

    private async Task RunWorkspaceMonitorSmokeChecksAsync(List<string> Passed)
    {
        async Task Run(bool Normal)
        {
            var Root = Directory.CreateDirectory(Path.Combine(AppMain.SmokeRoot!, Normal ? "CleanWatch" : "ForcedWatch")).FullName;
            var Workspace = Path.Combine(Root, "Settings.json.workspace.json");
            var Name = "CDir.Recovery.Test." + Guid.NewGuid().ToString("N");
            using var Ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\" + Name);
            var Executable = Environment.ProcessPath!;
            var Start = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            Start.Environment["CDIR_WORKSPACE_RECOVERY_TEST_SCOPE"] = AppMain.SmokeRoot!;
            foreach (var Arg in new[] { WorkspaceRecoveryMonitor.TestParentArgument, Root, Name, Normal ? "normal" : "forced" })
                Start.ArgumentList.Add(Arg);
            using var Child = Process.Start(Start)!;
            var ErrorOutput = Child.StandardError.ReadToEndAsync();
            try
            {
                if (!await Task.Run(() => Ready.WaitOne(TimeSpan.FromSeconds(15))))
                {
                    var Detail = ErrorOutput.IsCompletedSuccessfully ? ErrorOutput.Result : "";
                    throw new InvalidOperationException("The owned recovery child did not confirm an in-memory snapshot. " + Detail);
                }
                if (Directory.Exists(Workspace + ".sessions"))
                    throw new InvalidOperationException("The helper wrote recovery data while its parent was running.");
                if (!Normal)
                {
                    if (!string.Equals(Child.MainModule?.FileName, Executable, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The owned recovery child executable could not be verified.");
                    Child.Kill();
                }
                await Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var Store = new SessionWorkspaceStore(Workspace);
                var Deadline = Stopwatch.StartNew();
                WorkspaceState? Saved = null;
                do
                {
                    Saved = Store.ReadLatest();
                    if (Saved is not null) break;
                    await Task.Delay(50);
                } while (Deadline.Elapsed < TimeSpan.FromSeconds(Normal ? 1 : 8));
                var Expected = Normal ? Saved is null && Child.ExitCode == 0
                    : Saved is { Tabs.Count: 1 } && Saved.Tabs[0].Alias == "Watched session" && Saved.Tabs[0].ScrollOffset == 735;
                if (!Expected) throw new InvalidOperationException("The recovery helper did not honor its parent's exit mode.");
                Passed.Add(Normal ? "The helper leaves no recovery file after a clean exit"
                    : "The helper saves the final delivered in-memory workspace after the owned parent process is forcibly ended");
            }
            finally
            {
                if (!Child.HasExited && string.Equals(Child.MainModule?.FileName, Executable, StringComparison.OrdinalIgnoreCase))
                {
                    Child.Kill();
                    await Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }

        await Run(Normal: false);
        await Run(Normal: true);
        var Helper = Path.Combine(AppContext.BaseDirectory, "CDirRecovery.exe");
        if (File.Exists(Helper))
        {
            using var Direct = Process.Start(new ProcessStartInfo(Helper) { UseShellExecute = false, CreateNoWindow = true })!;
            await Direct.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (Direct.ExitCode != 2) throw new InvalidOperationException("The recovery helper accepted a direct launch.");
            Passed.Add("The published helper exits immediately when launched directly without its private parent handshake");
        }
    }
}
