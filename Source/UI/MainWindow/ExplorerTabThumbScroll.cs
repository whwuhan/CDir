using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CDir.Controls;
using CDir.Services;

namespace CDir.UI;

public partial class ExplorerTab
{
    private ThumbScrollSession? FileThumbScroll;

    private sealed record ThumbScrollSession(Thumb Thumb, FileListRowsPresenter Rows)
    {
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void InitializeFileThumbScroll()
    {
        this.FileGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(this.FileThumbStarted), handledEventsToo: true);
        this.FileGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(this.FileThumbCompleted), handledEventsToo: true);
        this.FileGrid.IsVisibleChanged += (_, _) => { if (!this.FileGrid.IsVisible) this.ClearFileThumbScroll(); };
        this.FileGrid.Unloaded += (_, _) => this.ClearFileThumbScroll();
    }

    private void FileThumbStarted(object Sender, DragStartedEventArgs E)
    {
        if (E.OriginalSource is not Thumb Thumb || FindAncestor<ScrollBar>(Thumb) is not { Orientation: Orientation.Vertical } Bar
            || FindVisualChild<ScrollViewer>(this.FileGrid) is not { } Viewer
            || !ReferenceEquals(Viewer.Template?.FindName("PART_VerticalScrollBar", Viewer), Bar)
            || FindVisualChild<FileListRowsPresenter>(this.FileGrid) is not { } Rows) return;
        this.ClearFileThumbScroll();
        SmoothWheelScroll.Cancel(Viewer);
        Rows.BeginThumbTracking();
        this.FileGrid.BeginThumbAutomation(Rows);
        if (!this.FileGrid.IsGrouping && !Rows.IsFolderCacheReady)
            this.FileGrid.SetValue(ShellIcon.DeferPathRequestsProperty, true);
        this.FileThumbScroll = new(Thumb, Rows);
    }

    private void FileThumbCompleted(object Sender, DragCompletedEventArgs E)
    {
        if (this.FileThumbScroll is not { } Session || !ReferenceEquals(E.OriginalSource, Session.Thumb)) return;
        // Let the native viewer apply its final thumb command before queued
        // directory additions start preserving the visible row as their anchor.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(this.FileThumbScroll, Session)) this.ClearFileThumbScroll();
        }, DispatcherPriority.ContextIdle);
    }

    private async Task<bool> WaitForFileThumbAsync(CancellationToken Token = default)
    {
        var WasDragging = false;
        while (this.FileThumbScroll is { } Session)
        {
            WasDragging = true;
            await Session.Completion.Task.WaitAsync(Token);
        }
        return WasDragging;
    }

    private void ClearFileThumbScroll()
    {
        if (this.FileThumbScroll is not { } Session) return;
        this.FileThumbScroll = null;
        Session.Rows.EndThumbTracking();
        this.FileGrid.EndThumbAutomation(Session.Rows);
        this.FileGrid.ClearValue(ShellIcon.DeferPathRequestsProperty);
        Session.Completion.TrySetResult();
    }
}
