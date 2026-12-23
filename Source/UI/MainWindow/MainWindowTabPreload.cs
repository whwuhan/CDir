using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace CDir.UI;

public partial class MainWindow
{
    private const int TabPreloadQuietMilliseconds = 2000;
    private DispatcherTimer? TabPreloadTimer;
    private long LastTabPreloadActivity;
    private CancellationTokenSource? TabPreloadRead;
    private readonly HashSet<ExplorerTab> AttemptedTabPreloads = [];
    internal Func<bool>? TabPreloadWindowActiveForTests;

    private void StartIdleTabPreloading()
    {
        if (this.WorkspaceClosed || this.TabPreloadTimer is not null || !this.Tabs.Any(Page => Page.CanIdlePreload)) return;
        this.NoteTabPreloadActivity();
        this.PreviewMouseMove += (_, _) => this.NoteTabPreloadActivity();
        this.PreviewMouseDown += (_, _) => this.NoteTabPreloadActivity();
        this.PreviewMouseWheel += (_, _) => this.NoteTabPreloadActivity();
        this.PreviewKeyDown += (_, _) => this.NoteTabPreloadActivity();
        this.Activated += (_, _) => this.NoteTabPreloadActivity();
        this.Deactivated += (_, _) => this.NoteTabPreloadActivity();
        this.Closed += (_, _) => this.StopIdleTabPreloading();
        this.TabPreloadTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, this.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        this.TabPreloadTimer.Tick += this.OnIdleTabPreload;
        this.TabPreloadTimer.Start();
    }

    private void NoteTabPreloadActivity()
    {
        this.LastTabPreloadActivity = Environment.TickCount64;
        if (this.TabPreloadRead is { IsCancellationRequested: false } Read) Read.Cancel();
    }

    private void StopIdleTabPreloading()
    {
        this.TabPreloadTimer?.Stop();
        this.NoteTabPreloadActivity();
        this.AttemptedTabPreloads.Clear();
    }

    private async void OnIdleTabPreload(object? Sender, EventArgs E)
    {
        var Active = AppMain.SmokeTest && this.TabPreloadWindowActiveForTests is { } TestActive
            ? TestActive() : this.IsActive;
        if (!Active || this.WindowState == WindowState.Minimized || this.TabPreloadRead is not null || this.TabWindowDragActive
            || this.PendingNativeTab is not null || this.ActiveTab is not { CanPresentTabContent: true }
            || this.InitialPageReadGate.CurrentCount < 2 || Environment.TickCount64 - this.LastTabPreloadActivity < TabPreloadQuietMilliseconds)
            return;
        var Page = this.Tabs.FirstOrDefault(Tab => Tab.CanIdlePreload && !this.AttemptedTabPreloads.Contains(Tab));
        if (Page is null) { this.StopIdleTabPreloading(); return; }
        using var Read = new CancellationTokenSource();
        this.TabPreloadRead = Read;
        try
        {
            await Page.PreloadDeferredWorkspaceAsync(Read.Token);
            if (!this.WorkspaceClosed) this.AttemptedTabPreloads.Add(Page);
        }
        catch (OperationCanceledException) when (Read.IsCancellationRequested) { }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A speculative read can fail without changing the saved tab.
            if (!this.WorkspaceClosed) this.AttemptedTabPreloads.Add(Page);
        }
        finally
        {
            this.TabPreloadRead = null;
            this.LastTabPreloadActivity = Environment.TickCount64;
        }
    }
}
