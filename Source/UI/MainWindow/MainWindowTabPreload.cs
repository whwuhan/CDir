using System.Windows;
using System.Windows.Threading;

namespace CDir.UI;

public partial class MainWindow
{
    private DispatcherTimer? TabPreloadTimer;
    private CancellationTokenSource? TabPreloadRead;
    internal Func<bool>? TabPreloadWindowActiveForTests;

    internal bool VisibleTabFilesReady => this.Panes.All(Pane => Pane.Selected is { CanPresentTabContent: true });
    internal bool CanWarmFileRows => !this.WorkspaceClosed && this.WindowState != WindowState.Minimized
        && (AppMain.SmokeTest && this.TabPreloadWindowActiveForTests is { } TestActive
            ? TestActive() : !this.TrackInstances || this.IsActive);
    private bool CanReadTabPreload => !this.WorkspaceClosed && this.WindowState != WindowState.Minimized
        && !this.TabWindowDragActive && this.PendingNativeTab is null && this.VisibleTabFilesReady
        && this.InitialPageReadGate.CurrentCount >= 2;
    internal bool CanApplyTabPreload => this.CanReadTabPreload
        && (AppMain.SmokeTest && this.TabPreloadWindowActiveForTests is { } TestActive ? TestActive() : this.IsActive);

    private void StartTabPreloading()
    {
        if (this.WorkspaceClosed || !this.Tabs.Any(Page => Page.CanPreloadWorkspace)) return;
        this.TabPreloadTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, this.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        this.TabPreloadTimer.Tick += this.OnTabPreload;
        this.Closed += (_, _) =>
        {
            this.TabPreloadTimer.Stop();
            this.TabPreloadRead?.Cancel();
        };
        this.TabPreloadTimer.Start();
    }

    private async void OnTabPreload(object? Sender, EventArgs E)
    {
        if (this.TabPreloadRead is not null || !this.CanReadTabPreload) return;
        var Page = this.Panes
            .OrderBy(Pane => !ReferenceEquals(Pane, this.ActivePane))
            .SelectMany(Pane =>
            {
                var Tabs = this.PaneTabs(Pane);
                var Selected = Array.IndexOf(Tabs, Pane.Selected);
                return Tabs.Select((Tab, Index) => (Tab, Distance: Math.Abs(Index - Selected)))
                    .OrderBy(Item => Item.Distance).Select(Item => Item.Tab);
            })
            .FirstOrDefault(Tab => Tab.CanPreloadWorkspace);
        if (Page is null) { this.TabPreloadTimer?.Stop(); return; }
        if (Page.HasWorkspaceDirectoryRead && !this.CanApplyTabPreload) return;
        using var Read = new CancellationTokenSource();
        this.TabPreloadRead = Read;
        try { await Page.PreloadDeferredWorkspaceAsync(Read.Token); }
        catch (OperationCanceledException) when (Read.IsCancellationRequested) { }
        finally { this.TabPreloadRead = null; }
    }
}
