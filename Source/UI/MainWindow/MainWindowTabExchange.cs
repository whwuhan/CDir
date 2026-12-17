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
    private IntPtr NativeTabPreviewSource;

    private IntPtr NativeTabPreviewMessage(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
    {
        if (!DetachedTabWindow.ReadPreviewMessage(Message, WParam, LParam, out var Screen, out var Pinned)) return IntPtr.Zero;
        if (Screen is { } Point && this.ActiveTabDrag is null)
        {
            this.NativeTabPreviewSource = LParam;
            var Position = this.PointFromScreen(Point);
            this.ShowIncomingTabFeedback(this.IncomingTabTargetAt(Position, AllowDuringTabMove: true), Pinned);
        }
        else if (this.NativeTabPreviewSource == LParam)
        {
            this.NativeTabPreviewSource = IntPtr.Zero;
            this.ClearIncomingTabFeedback();
        }
        Handled = true;
        return IntPtr.Zero;
    }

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

    internal sealed record IncomingTabTarget(WorkspacePaneView Pane, Point Position, PaneDock? Dock = null);

    internal IncomingTabTarget? IncomingTabTargetAt(Point Position, bool AllowDuringTabMove = false)
    {
        if (!this.AcceptsIncomingTab || this.TabWindowDragActive && !AllowDuringTabMove) return null;
        if (this.TabStripAt(Position) is { } Strip) return new(Strip, Position);
        if (this.SplitTargetAt(Position) is { } Pane && this.SplitDockAt(Pane, this.TranslatePoint(Position, Pane)) is { } Dock)
            return new(Pane, Position, Dock);
        return null;
    }

    internal void ShowIncomingTabFeedback(IncomingTabTarget? Target, bool Pinned)
    {
        this.ClearIncomingTabFeedback();
        if (Target is null) return;
        var Pane = Target.Pane;
        if (Target.Dock is { } Dock)
        {
            ShowSplitFeedback(Pane, Dock);
            return;
        }
        var Row = this.TabRowAt(Pane, Target.Position);
        var PinnedRow = ReferenceEquals(Row, Pane.PinnedTabRow);
        var Scroll = PinnedRow ? Pane.PinnedTabScroll : Pane.TabScroll;
        this.ScrollTabDropRow(Row, Scroll, this.TranslatePoint(Target.Position, Row).X);
        var (_, _, X) = this.IncomingTabPlacement(Pane, Target.Position, Pinned);
        ShowTabDropMarker(Row, PinnedRow ? Pane.PinnedTabDropMarker : Pane.NormalTabDropMarker, X);
    }

    private void ClearIncomingTabFeedback()
    {
        this.ClearTabDropFeedback();
        this.ClearSplitFeedback();
    }

    private bool RouteWindowTab(DragEventArgs E, bool Drop)
    {
        if (!this.TrackInstances || this.ActiveTabDrag is not null || !E.Data.GetDataPresent(TabExchange.Format, false)) return false;
        E.Handled = true;
        E.Effects = DragDropEffects.None;
        if ((E.AllowedEffects & DragDropEffects.Move) == 0 || !ReadTabTicket(E.Data, out var Ticket))
        {
            this.ClearIncomingTabFeedback();
            return true;
        }
        var Source = UserWindows().FirstOrDefault(Window => Window.ActiveTabDrag is { } Drag && MatchesLocalTabTicket(Drag, Ticket));
        var Page = Source?.ActiveTabDrag?.Page;
        var Target = Page is not null && !Source!.CanSendTab(Page) ? null : this.IncomingTabTargetAt(E.GetPosition(this));
        if (!Drop)
        {
            this.ShowIncomingTabFeedback(Target, Page?.IsTabPinned ?? E.Data.GetDataPresent(TabExchange.PinnedFormat, false));
            if (Target is not null) E.Effects = DragDropEffects.Move;
            return true;
        }
        this.ClearIncomingTabFeedback();
        if (Target is null) return true;
        if (Page is not null)
        {
            Source!.LocalTabDrop = true;
            var Move = new TabWindowMove(Page);
            var Attached = false;
            try { Attached = Move.DropAt(this, Target); }
            finally { Move.Finish(Commit: Attached); }
            if (!Attached) return true;
        }
        else this.ReceiveTab(Ticket, Target);
        E.Effects = DragDropEffects.Move;
        return true;
    }

    private bool AcceptsIncomingTab => !this.WorkspaceClosed && !this.RestoringWorkspace && !this.SessionIsEnding;

    private async void ReceiveTab(Guid Ticket, IncomingTabTarget Target)
    {
        try
        {
            using var Receipt = await TabExchange.ReceiveAsync(Ticket);
            if (this.IncomingTabTargetAt(Target.Position) != Target) return;
            if (await this.ImportTabAsync(Receipt.State.Tabs.Single(), Target)) await Receipt.ConfirmAsync();
        }
        catch (Exception Error) { this.ActiveTab?.ShowTabTransferError(Error); }
    }

    internal static Task<bool> ReceiveNativeTabAsync(long Handle, int X, int Y, WorkspaceTabState State)
    {
        foreach (var Window in UserWindows())
        {
            if (!Window.IsVisible || Window.ActiveTabDrag is not null || !Window.AcceptsIncomingTab) continue;
            if (Handle != 0 && new System.Windows.Interop.WindowInteropHelper(Window).Handle.ToInt64() != Handle) continue;
            var Position = Window.PointFromScreen(new Point(X, Y));
            if (Window.IncomingTabTargetAt(Position) is { } Target) return Window.ImportNativeTabAsync(Target, State);
            if (new Rect(Window.RenderSize).Contains(Position)) break;
        }
        return Task.FromResult(false);
    }

    private async Task<bool> ImportNativeTabAsync(IncomingTabTarget Target, WorkspaceTabState State)
    {
        this.ClearIncomingTabFeedback();
        try
        {
            if (!await this.ImportTabAsync(State, Target)) return false;
            this.Activate();
            return true;
        }
        catch (Exception Error)
        {
            this.ActiveTab?.ShowTabTransferError(Error);
            return false;
        }
    }

    internal async Task<bool> ImportTabAsync(WorkspaceTabState State, IncomingTabTarget? Target = null)
    {
        (int Index, bool Pinned, double MarkerX)? Placement = Target is { Dock: null }
            ? this.IncomingTabPlacement(Target.Pane, Target.Position, State.IsPinned) : null;
        var Page = new ExplorerTab(this, InitialPath: State.Settings.LastPath, InitialSettings: State.Settings,
            InitialRoots: this.ActiveTab?.CloneRootNodes());
        this.ApplyCurrentUIPreferences(Page);
        Page.SetTabAlias(State.Alias);
        Page.SetTabPinned(Placement?.Pinned ?? State.IsPinned);
        var Pane = Target?.Pane;
        if (Target is { Dock: { } Dock }) Pane = this.CreateSplitPane(Target.Pane, Dock);
        var Accepted = false;
        try
        {
            this.AttachTab(Page, InsertAt: Placement?.Index, Destination: Pane);
            if (Target?.Dock is not null) this.UpdatePaneMinimums();
            Accepted = await Page.RestoreWorkspaceTabAsync(State, PreserveColumnWidths: true)
                && this.Tabs.Contains(Page) && string.Equals(Page.TabPath, State.Settings.LastPath, StringComparison.OrdinalIgnoreCase);
            if (Accepted) this.PersistWorkspaceNow();
            return Accepted;
        }
        finally
        {
            if (!Accepted && !this.WorkspaceClosed && this.Tabs.Contains(Page)) this.CloseTab(Page);
        }
    }

    private bool CanSendTab(ExplorerTab Page) => this.TrackInstances && !this.RestoringWorkspace && this.Tabs.Contains(Page)
        && Page.CanCaptureWorkspaceTab && !Page.IsOperationBusy && !this.SendingTabs.Contains(Page);

    private WorkspaceState CaptureTabForTransfer(ExplorerTab Page) =>
        new() { Tabs = [Page.CaptureWorkspaceTab()], UiZoomPercent = this.UiZoomPercent,
            Width = this.ActualWidth, Height = this.ActualHeight };

    internal void DiscardIncomingTab()
    {
        if (this.WorkspaceClosed) return;
        this.SaveOnExit = false;
        this.RequestExit();
    }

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
