using System.IO;
using System.Windows;
using System.Windows.Input;
using CDir.Models;
using CDir.Services;

namespace CDir.UI;

public partial class MainWindow
{
    private IntPtr NativeTabPreviewSource;
    private (IntPtr Source, DetachedTabWindow.PreviewTransfer Transfer)? IncomingPreviewHeader;
    private ExplorerTab? PendingNativeTab;

    private IntPtr NativeTabPreviewMessage(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
    {
        if (DetachedTabWindow.ReadPreviewHeader(Message, WParam, LParam) is { } Transfer)
        {
            this.IncomingPreviewHeader = (WParam, Transfer);
            Handled = true;
            return new IntPtr(1);
        }
        if (!DetachedTabWindow.ReadPreviewMessage(Message, WParam, LParam, out var Screen, out var Pinned)) return IntPtr.Zero;
        if (Screen is { } Point)
        {
            var Header = this.IncomingPreviewHeader is { } Preview && Preview.Source == LParam && Preview.Transfer.Ticket == Guid.Empty
                ? Preview.Transfer.Header : null;
            var RevealTarget = this.ShowNativeIncomingTabFeedback(this.PointFromScreen(Point), Pinned, Header);
            if (RevealTarget) this.NativeTabPreviewSource = LParam;
            else this.ClearNativeTabPreview(LParam);
            DetachedTabWindow.ReplyToPreview(LParam, Window, RevealTarget);
        }
        else this.ClearNativeTabPreview(LParam);
        Handled = true;
        return IntPtr.Zero;
    }

    private void ClearNativeTabPreview(IntPtr Source)
    {
        if (this.NativeTabPreviewSource != Source) return;
        this.NativeTabPreviewSource = IntPtr.Zero;
        this.ClearIncomingTabFeedback();
    }

    internal bool ShowNativeIncomingTabFeedback(Point Position, bool Pinned, DetachedTabWindow.PreviewHeader? Header = null)
    {
        if (this.ActiveTabDrag is not null || !this.AcceptsIncomingTab || !new Rect(this.RenderSize).Contains(Position)) return false;
        var Target = this.IncomingTabTargetAt(Position, AllowDuringTabMove: true);
        this.ShowIncomingTabFeedback(Target, Pinned, Header);
        return Target is not null;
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

    internal void ShowIncomingTabFeedback(IncomingTabTarget? Target, bool Pinned, DetachedTabWindow.PreviewHeader? Header = null)
    {
        if (Target is null)
        {
            this.ClearIncomingTabFeedback();
            return;
        }
        var Pane = Target.Pane;
        if (Target.Dock is { } Dock)
        {
            this.ClearTabDropFeedback();
            this.ShowSplitFeedback(Pane, Dock);
            return;
        }
        this.ClearSplitFeedback();
        var Row = this.TabRowAt(Pane, Target.Position);
        var PinnedRow = ReferenceEquals(Row, Pane.PinnedTabRow);
        var Scroll = PinnedRow ? Pane.PinnedTabScroll : Pane.TabScroll;
        this.ScrollTabDropRow(Row, Scroll, this.TranslatePoint(Target.Position, Row).X);
        var (_, DestinationPinned, X) = this.IncomingTabPlacement(Pane, Target.Position, Pinned, EnsureLayout: false);
        Header ??= new(Localization.LanguageService.Text("NewTab"), "", DestinationPinned);
        this.ShowTabDropMarker(Pane, PinnedRow, X, Header with { IsTabPinned = DestinationPinned, IsTabSelected = true });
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
            var Header = Page is not null ? DetachedTabWindow.PreviewHeader.FromTab(Page)
                : this.IncomingPreviewHeader is { } Preview && Preview.Transfer.Ticket == Ticket ? Preview.Transfer.Header : null;
            this.ShowIncomingTabFeedback(Target, Header?.IsTabPinned ?? E.Data.GetDataPresent(TabExchange.PinnedFormat, false), Header);
            if (Target is not null) E.Effects = DragDropEffects.Move;
            return true;
        }
        this.ClearIncomingTabFeedback();
        if (Target is null) return true;
        if (Page is not null)
        {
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

    private bool AcceptsIncomingTab => !this.WorkspaceClosed && !this.RestoringWorkspace && !this.SessionIsEnding
        && this.PendingNativeTab is null && this.Tabs.Count > 0;
    private bool CanPreviewIncomingTab => this.ActiveTabDrag is null && this.AcceptsIncomingTab;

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

    internal static Task<Action<bool>?> ReceiveNativeTabAsync(long Handle, int X, int Y, WorkspaceTabState State)
    {
        foreach (var Window in UserWindows())
        {
            if (!Window.IsVisible || Window.ActiveTabDrag is not null || !Window.AcceptsIncomingTab) continue;
            if (Handle != 0 && new System.Windows.Interop.WindowInteropHelper(Window).Handle.ToInt64() != Handle) continue;
            var Position = Window.PointFromScreen(new Point(X, Y));
            if (Window.IncomingTabTargetAt(Position) is { } Target) return Window.ImportNativeTabAsync(Target, State);
            if (new Rect(Window.RenderSize).Contains(Position)) break;
        }
        return Task.FromResult<Action<bool>?>(null);
    }

    internal async Task<Action<bool>?> ImportNativeTabAsync(IncomingTabTarget Target, WorkspaceTabState State)
    {
        this.ClearIncomingTabFeedback();
        try
        {
            if (!await this.ImportTabAsync(State, Target, StageNativeDrop: true) || this.PendingNativeTab is not { } Page) return null;
            return Committed => this.Dispatcher.BeginInvoke(() => this.CompleteNativeDrop(Page, Target, Committed),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception Error)
        {
            this.ActiveTab?.ShowTabTransferError(Error);
            return null;
        }
    }

    internal async Task<bool> ImportTabAsync(WorkspaceTabState State, IncomingTabTarget? Target = null, bool StageNativeDrop = false)
    {
        if (StageNativeDrop && (Target is null || this.PendingNativeTab is not null)) return false;
        (int Index, bool Pinned, double MarkerX)? Placement = Target is { Dock: null }
            ? this.IncomingTabPlacement(Target.Pane, Target.Position, State.IsPinned) : null;
        var Roots = StageNativeDrop ? this.ActiveTab?.CloneRootEntries() : this.ActiveTab?.CloneRootNodes();
        var Page = new ExplorerTab(this, InitialRoots: Roots, InitialWorkspace: State,
            IncomingGrouping: new FolderGrouping(State.Group, State.GroupDescending));
        this.ApplyCurrentUIPreferences(Page);
        Page.SetTabAlias(State.Alias);
        Page.SetTabPinned(Placement?.Pinned ?? State.IsPinned);
        var Pane = Target?.Pane;
        if (!StageNativeDrop && Target is { Dock: { } Dock }) Pane = this.CreateSplitPane(Target.Pane, Dock);
        var Accepted = false;
        try
        {
            if (StageNativeDrop) this.PendingNativeTab = Page;
            this.AttachTab(Page, Activate: !StageNativeDrop, InsertAt: Placement?.Index, Destination: Pane, UpdateHeaders: !StageNativeDrop);
            if (!StageNativeDrop && Target?.Dock is not null) this.UpdatePaneMinimums();
            Accepted = await Page.RestoreWorkspaceTabAsync(State, PreserveColumnWidths: true)
                && this.Tabs.Contains(Page) && string.Equals(Page.TabPath, State.Settings.LastPath, StringComparison.OrdinalIgnoreCase);
            if (Accepted && !StageNativeDrop)
            {
                this.RememberTransferredFolderGrouping(Page);
                this.PersistWorkspaceNow();
            }
            return Accepted;
        }
        finally
        {
            if (!Accepted)
            {
                if (StageNativeDrop) this.PendingNativeTab = null;
                if (!this.WorkspaceClosed && this.Tabs.Contains(Page)) this.CloseTab(Page);
            }
        }
    }

    private void CompleteNativeDrop(ExplorerTab Page, IncomingTabTarget Target, bool Committed)
    {
        if (!ReferenceEquals(this.PendingNativeTab, Page)) return;
        this.PendingNativeTab = null;
        if (this.WorkspaceClosed || !this.Tabs.Contains(Page)) return;
        if (!Committed) { this.CloseTab(Page); return; }
        this.RememberTransferredFolderGrouping(Page);
        if (Target.Dock is { } Dock)
        {
            var Pane = this.CreateSplitPane(Target.Pane, Dock);
            this.TransferTab(Page, Target.Pane, Pane);
            this.UpdatePaneMinimums();
        }
        else this.RefreshTabHeaders();
        this.SelectTab(Page);
        if (!AppMain.SmokeTest) this.Activate();
    }

    private bool CanMoveTab(ExplorerTab Page) => this.TrackInstances && !this.RestoringWorkspace && this.Tabs.Contains(Page)
        && (Page.IsInitialContentReady || Page.CanCaptureWorkspaceTab) && !Page.IsOperationBusy;

    private bool CanSendTab(ExplorerTab Page) => this.TrackInstances && !this.RestoringWorkspace && this.Tabs.Contains(Page)
        && Page.CanCaptureWorkspaceTab && !Page.IsOperationBusy;

    internal void DiscardIncomingTab()
    {
        if (this.WorkspaceClosed) return;
        this.SaveOnExit = false;
        this.RequestExit();
    }

}

public partial class ExplorerTab
{
    internal void ShowTabTransferError(Exception Error) =>
        this.ShowNotice(Localization.LanguageService.Text("TabTransferError", FriendlyError(Error)), true);
}
