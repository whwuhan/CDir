using System.IO;
using System.Windows.Input;
using CDir.Localization;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private static FileOperationHistory SharedFileHistory => HistoryInstance ??= new FileOperationHistory(
        AppMain.SmokeTest ? Path.Combine(AppMain.SmokeRoot!, "OperationHistory")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir", "OperationHistory"));
    private static FileOperationHistory? HistoryInstance;
    private Action<IntPtr, string, bool> ReplayShellOperation = ShellContextMenu.Replay;
    internal Task HandleHistoryCommandAsync(bool Redo) => this.ReplayFileOperationAsync(Redo);

    private async Task ReplayFileOperationAsync(bool Redo)
    {
        if (this.HostWindow.Tabs.Any(Tab => Tab.OperationBusy) || this.Loading) return;
        var Owner = new System.Windows.Interop.WindowInteropHelper(this.HostWindow).Handle;
        var Folder = this.IsVirtualLocation ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : this.CurrentPath;
        await this.RunOperationAsync(LanguageService.Text(Redo ? "Redoing" : "Undoing"),
            () => this.ReplayShellOperation(Owner, Folder, Redo), LanguageService.Text(Redo ? "RedoComplete" : "UndoComplete"), RequiresSta: true);
        foreach (var Tab in this.HostWindow.Tabs.Where(Tab => !ReferenceEquals(Tab, this))) Tab.ScheduleRefresh();
        this.FocusMainFilePanel();
    }

    // Windows' undo stack belongs to the process rather than a folder, so its Undo/Redo
    // captions are read from an empty owned folder, on a separate Shell thread, while
    // the visible menu is being built. Large folders are never enumerated for this.
    private async Task<IReadOnlyList<ShellContextMenu.HistoryCommand>> ReadExplorerHistoryAsync()
    {
        var Folder = Path.Combine(AppMain.SmokeTest ? AppMain.SmokeRoot!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir"), "HistoryView");
        try
        {
            Directory.CreateDirectory(Folder);
            return await CDir.Controls.NativeShellView.ReadHistoryCommandsAsync(Folder).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException) { return []; }
    }

    internal void FocusMainFilePanel()
    {
        if (this.WindowClosed || !this.IsTabSelected) return;
        var Target = this.ActiveFileControl;
        FocusManager.SetFocusedElement(this, Target);
        Target.Focus();
    }

    internal void SelectAllVisibleFiles()
    {
        if (this.WindowClosed || !this.IsTabSelected) return;
        if (this.AddressEditing) this.CancelAddressEdit();
        this.DismissSearchTips();
        if (this.MarqueeOrigin is not null) this.EndMarqueeSelection(Cancel: true);
        if (!this.ActiveFileControl.IsKeyboardFocusWithin) this.FocusMainFilePanel();
        if (this.FileGrid.SelectedItems.Count != this.FileGrid.Items.Count) this.FileGrid.SelectAll();
    }
}
