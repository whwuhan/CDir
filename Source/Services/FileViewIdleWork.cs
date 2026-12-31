using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace CDir.Services;

// WPF realizes each cache batch and reports its automation changes on the UI
// thread. Use one queue across panes and windows so those layout passes do not
// arrive together with the work of presenting a preloaded tab.
internal sealed class FileViewIdleWork
{
    private const int ActivationDelayMilliseconds = 350;
    private const int BatchSpacingMilliseconds = 64;
    private static readonly ConditionalWeakTable<Dispatcher, FileViewIdleWork> Queues = new();
    private readonly LinkedList<Action> Pending = new();
    private readonly DispatcherTimer Timer;
    private long NextBatchAt;

    internal static FileViewIdleWork For(Dispatcher Dispatcher) => Queues.GetValue(Dispatcher, Owner => new(Owner));

    private FileViewIdleWork(Dispatcher Dispatcher)
    {
        this.Timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher);
        this.Timer.Tick += (_, _) => this.RunNext();
    }

    internal void DeferForActivation() => this.Defer(ActivationDelayMilliseconds);

    internal void DeferForTabSwitch() => this.Defer(120);

    private void Defer(int Milliseconds)
    {
        this.NextBatchAt = Math.Max(this.NextBatchAt, Environment.TickCount64 + Milliseconds);
        this.Timer.Stop();
        this.Schedule();
    }

    internal LinkedListNode<Action> Enqueue(Action Work)
    {
        var Entry = this.Pending.AddLast(Work);
        this.Schedule();
        return Entry;
    }

    internal void Cancel(LinkedListNode<Action>? Entry)
    {
        if (Entry?.List == this.Pending) this.Pending.Remove(Entry);
        if (this.Pending.Count == 0) this.Timer.Stop();
    }

    internal async Task WaitForTurnAsync(CancellationToken Cancellation)
    {
        Cancellation.ThrowIfCancellationRequested();
        var Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var Entry = this.Enqueue(() => Ready.TrySetResult());
        try { await Ready.Task.WaitAsync(Cancellation); }
        finally { this.Cancel(Entry); }
    }

    private void Schedule()
    {
        if (this.Pending.Count == 0 || this.Timer.IsEnabled) return;
        this.Timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, this.NextBatchAt - Environment.TickCount64));
        this.Timer.Start();
    }

    private void RunNext()
    {
        this.Timer.Stop();
        if (this.Pending.First is not { } Entry) return;
        if (Environment.TickCount64 < this.NextBatchAt) { this.Schedule(); return; }
        this.Pending.RemoveFirst();
        try { Entry.Value(); }
        finally
        {
            this.NextBatchAt = Math.Max(this.NextBatchAt, Environment.TickCount64 + BatchSpacingMilliseconds);
            this.Timer.Stop();
            this.Schedule();
        }
    }
}
