using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using CDir.Models;

namespace CDir.Controls;

public sealed class FileListGrid : DataGrid
{
    private bool TrackingAutomation;
    private int AutomationRevision;
    private const int MaximumDeferredRows = 256;
    private const int BulkCellNotificationThreshold = 4096;
    private readonly LinkedList<FileListRow> PendingCellDisconnects = [];
    private bool RecyclingViewport;
    private int RecycleRevision;
    private int DeferredThisPass;
    private int ReusedThisPass;

    protected override DependencyObject GetContainerForItemOverride() => new FileListRow(this);

    protected override void OnSelectedCellsChanged(SelectedCellsChangedEventArgs E)
    {
        // Full-row selection has its own UI Automation notifications. For bulk
        // updates, the duplicate per-cell events can block the dispatcher even
        // for cells whose row has never been realized.
        if (this.SelectionUnit == DataGridSelectionUnit.FullRow
            && (long)E.AddedCells.Count + E.RemovedCells.Count >= BulkCellNotificationThreshold) return;
        base.OnSelectedCellsChanged(E);
    }

    internal void BeginThumbRecycle() => this.RecycleRevision++;

    internal void BeginViewportRecycle()
    {
        this.RecyclingViewport = true;
        this.DeferredThisPass = this.ReusedThisPass = 0;
    }

    internal (int Deferred, int Reused) EndViewportRecycle(FileListRowsPresenter Rows)
    {
        this.RecyclingViewport = false;
        // Native recycling can park rows in its pool until the next jump.
        // Keep their cells intact only while those rows are off the visual tree.
        foreach (var Child in Rows.Children)
        {
            if (Child is FileListRow Row) Row.FinishCellDisconnect();
        }
        while (this.PendingCellDisconnects.Count > MaximumDeferredRows)
            this.PendingCellDisconnects.First!.Value.FinishCellDisconnect();
        return (this.DeferredThisPass, this.ReusedThisPass);
    }

    internal void EndThumbRecycle()
    {
        var Revision = ++this.RecycleRevision;
        if (this.PendingCellDisconnects.Count > 0)
            _ = this.Dispatcher.InvokeAsync(() => this.FinishDetachedRowsAsync(Revision), DispatcherPriority.ApplicationIdle);
    }

    private async Task FinishDetachedRowsAsync(int Revision)
    {
        while (Revision == this.RecycleRevision && this.PendingCellDisconnects.Count > 0)
        {
            for (var Count = 0; Count < 8 && this.PendingCellDisconnects.First is { } Node; Count++)
                Node.Value.FinishCellDisconnect();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    internal void BeginThumbAutomation(FileListRowsPresenter Rows)
    {
        this.AutomationRevision++;
        this.TrackingAutomation = !this.IsGrouping && !Rows.IsFolderCacheReady;
    }

    internal void EndThumbAutomation(FileListRowsPresenter Rows)
    {
        if (!this.TrackingAutomation) return;
        this.TrackingAutomation = false;
        var Revision = ++this.AutomationRevision;
        _ = this.Dispatcher.InvokeAsync(() => this.RefreshRowAutomationAsync(Rows, Revision), DispatcherPriority.Background);
    }

    private async Task RefreshRowAutomationAsync(FileListRowsPresenter Rows, int Revision)
    {
        // Restore the settled rows incrementally when UI Automation is connected.
        // DataGrid's native Grid/ItemContainer patterns can query any cell on demand.
        var Peers = Rows.Children.OfType<FileListRow>()
            .Select(Row => UIElementAutomationPeer.FromElement(Row) as FileListRowPeer)
            .Where(Peer => Peer?.ChildRefreshDeferred == true && Peer.EventsSource is DataGridItemAutomationPeer)
            .Select(Peer => (Row: (FileListRow)Peer!.Owner, Item: ((FileListRow)Peer.Owner).Item, Peer.EventsSource))
            .ToArray();
        foreach (var (Row, Item, Peer) in Peers)
        {
            if (Revision != this.AutomationRevision || !this.IsVisible) return;
            if (ReferenceEquals(Row.Item, Item)) Peer.ResetChildrenCache();
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private sealed class FileListRow(FileListGrid Grid) : DataGridRow
    {
        private object? PreviousCellItem;
        private LinkedListNode<FileListRow>? PendingDisconnect;

        internal bool DeferAutomationChildren => Grid.TrackingAutomation;
        protected override AutomationPeer OnCreateAutomationPeer() => new FileListRowPeer(this);

        protected override void OnItemChanged(object OldItem, object NewItem)
        {
            // DataGrid normally replaces every cell's item on disconnect and
            // again on reuse. Forward the final item once a recycled row returns.
            if (Grid.RecyclingViewport && OldItem is FileEntry && ReferenceEquals(NewItem, BindingOperations.DisconnectedSource))
            {
                this.PreviousCellItem = OldItem;
                this.PendingDisconnect ??= new(this);
                Grid.PendingCellDisconnects.AddLast(this.PendingDisconnect);
                Grid.DeferredThisPass++;
                return;
            }
            var Previous = this.PreviousCellItem ?? OldItem;
            if (this.PreviousCellItem is not null)
            {
                this.ForgetCellDisconnect();
                if (Grid.RecyclingViewport) Grid.ReusedThisPass++;
            }
            base.OnItemChanged(Previous, NewItem);
        }

        internal void FinishCellDisconnect()
        {
            if (this.PreviousCellItem is not { } Previous) return;
            this.ForgetCellDisconnect();
            base.OnItemChanged(Previous, this.Item);
        }

        private void ForgetCellDisconnect()
        {
            this.PreviousCellItem = null;
            Grid.PendingCellDisconnects.Remove(this.PendingDisconnect!);
        }
    }

    private sealed class FileListRowPeer(FileListRow Row) : FrameworkElementAutomationPeer(Row)
    {
        internal bool ChildRefreshDeferred { get; private set; }

        protected override string GetClassNameCore() => nameof(DataGridRow);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override string GetNameCore() => Row.Item is FileEntry Entry ? Entry.Name : base.GetNameCore();

        protected override List<AutomationPeer>? GetChildrenCore()
        {
            // Keep native row providers live. Publishing a new subtree for every
            // set of transient recycled cells blocks WPF's render callback.
            this.ChildRefreshDeferred = Row.DeferAutomationChildren;
            if (this.ChildRefreshDeferred) return null;
            var Native = new DataGridRowAutomationPeer(Row) { EventsSource = this.EventsSource };
            return Native.GetChildren();
        }
    }
}
