using System.IO;
using System.Windows;
using System.Windows.Input;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    private readonly HashSet<ExplorerTab> SendingTabs = [];
    private bool LocalTabDrop;

    internal static bool ReadTabTicket(IDataObject Data, out Guid Ticket)
    {
        Ticket = default;
        try
        {
            if (Data.GetData(TabExchange.Format, false) is not MemoryStream { Length: 16 } Bytes) return false;
            Ticket = new Guid(Bytes.ToArray());
            return Ticket != Guid.Empty;
        }
        catch (Exception Error) when (Error is IOException or System.Runtime.InteropServices.COMException or NotSupportedException) { return false; }
    }

    internal static bool MatchesLocalTabTicket(TabDragPayload Drag, Guid Ticket) =>
        Drag.Ticket != Guid.Empty && Drag.Ticket == Ticket;

    private bool RouteLocalWindowTab(DragEventArgs E, bool Drop)
    {
        if (!this.TrackInstances || this.ActiveTabDrag is not null || !ReadTabTicket(E.Data, out var Ticket)) return false;
        var Source = UserWindows().FirstOrDefault(Window => Window.ActiveTabDrag is { } Active && MatchesLocalTabTicket(Active, Ticket));
        if (Source?.ActiveTabDrag is not { } Drag) return false;
        E.Handled = true;
        E.Effects = DragDropEffects.None;
        if ((E.AllowedEffects & DragDropEffects.Move) == 0 || !Source.CanSendTab(Drag.Page) || this.RestoringWorkspace) return true;
        if (Drop)
        {
            Source.LocalTabDrop = true;
            var Move = new TabWindowMove(Drag.Page);
            var Attached = false;
            try
            {
                Move.AttachAt(this, E.GetPosition(this));
                Attached = true;
            }
            finally { Move.Finish(Commit: Attached); }
        }
        E.Effects = DragDropEffects.Move;
        return true;
    }

    private bool RouteIncomingTab(DragEventArgs E, bool Drop)
    {
        if (!this.TrackInstances || this.ActiveTabDrag is not null || !E.Data.GetDataPresent(TabExchange.Format, false)) return false;
        E.Handled = true;
        E.Effects = DragDropEffects.None;
        if ((E.AllowedEffects & DragDropEffects.Move) == 0) return true;
        if (Drop)
        {
            if (!ReadTabTicket(E.Data, out var Ticket)) return true;
            this.ReceiveTab(Ticket, this.SplitTargetAt(E.GetPosition(this)) ?? this.ActivePane);
        }
        E.Effects = DragDropEffects.Move;
        return true;
    }

    private async void ReceiveTab(Guid Ticket, WorkspacePaneView Pane)
    {
        try
        {
            using var Receipt = await TabExchange.ReceiveAsync(Ticket);
            if (this.WorkspaceClosed || !Pane.IsLoaded) return;
            this.ActivatePane(Pane);
            if (await this.ImportTabAsync(Receipt.State.Tabs.Single())) await Receipt.ConfirmAsync();
        }
        catch (Exception Error) { this.ActiveTab?.ShowTabTransferError(Error); }
    }

    internal static Task<bool> ReceiveNativeTabAsync(int X, int Y, WorkspaceTabState State)
    {
        foreach (var Window in UserWindows())
        {
            if (!Window.IsVisible || Window.TabWindowDragActive || Window.ActiveTabDrag is not null) continue;
            var Position = Window.PointFromScreen(new Point(X, Y));
            if (new Rect(Window.RenderSize).Contains(Position)) return Window.ImportNativeTabAsync(Position, State);
        }
        return Task.FromResult(false);
    }

    private async Task<bool> ImportNativeTabAsync(Point Position, WorkspaceTabState State)
    {
        this.ActivatePane(this.SplitTargetAt(Position) ?? this.ActivePane);
        try
        {
            if (!await this.ImportTabAsync(State)) return false;
            this.Activate();
            return true;
        }
        catch (Exception Error)
        {
            this.ActiveTab?.ShowTabTransferError(Error);
            return false;
        }
    }

    internal async Task<bool> ImportTabAsync(WorkspaceTabState State)
    {
        var Page = new ExplorerTab(this, InitialPath: State.Settings.LastPath, InitialSettings: State.Settings,
            InitialRoots: this.ActiveTab?.CloneRootNodes());
        this.ApplyCurrentUIPreferences(Page);
        Page.SetTabAlias(State.Alias);
        Page.SetTabPinned(State.IsPinned);
        this.AttachTab(Page);
        await Page.RestoreWorkspaceTabAsync(State);
        this.PersistWorkspaceNow();
        return this.Tabs.Contains(Page) && string.Equals(Page.TabPath, State.Settings.LastPath, StringComparison.OrdinalIgnoreCase);
    }

    private bool CanSendTab(ExplorerTab Page) => this.TrackInstances && !this.RestoringWorkspace && this.Tabs.Contains(Page)
        && Page.CanCaptureWorkspaceTab && !Page.IsOperationBusy && !this.SendingTabs.Contains(Page);

    private WorkspaceState CaptureTabForTransfer(ExplorerTab Page) =>
        new() { Tabs = [Page.CaptureWorkspaceTab()], UiZoomPercent = this.UiZoomPercent,
            Width = this.ActualWidth, Height = this.ActualHeight };

    private async void SendTab(ExplorerTab Page, Guid Ticket)
    {
        if (!this.CanSendTab(Page)) return;
        this.SendingTabs.Add(Page);
        try
        {
            var State = this.CaptureTabForTransfer(Page);
            if (await TabExchange.SendAsync(Ticket, State)) this.RemoveSentTab(Page, State.Tabs[0].Settings.LastPath);
        }
        catch (Exception Error) { Page.ShowTabTransferError(Error); }
        finally { this.SendingTabs.Remove(Page); }
    }

    private void RemoveSentTab(ExplorerTab Page, string? Path)
    {
        if (this.WorkspaceClosed || !this.Tabs.Contains(Page) || Page.IsOperationBusy
            || !string.Equals(Page.TabPath, Path, StringComparison.OrdinalIgnoreCase)) return;
        if (this.Tabs.Count == 1) { this.RemoveTab(Page, Dispose: true); this.Close(); }
        else this.CloseTab(Page);
    }
}

public partial class ExplorerTab
{
    internal void ShowTabTransferError(Exception Error) =>
        this.ShowNotice(Localization.LanguageService.Text("TabTransferError", FriendlyError(Error)), true);
}
