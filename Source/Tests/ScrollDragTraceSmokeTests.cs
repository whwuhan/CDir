using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;

namespace CDir.UI;

internal sealed class ScrollDragTrace : IDisposable
{
    internal sealed record Slice(string Stage, double StartMs, double WallMs, double? CpuMs);
    internal sealed record Position(double TimeMs, double Offset);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(nint Thread, out long Creation, out long Exit, out long Kernel, out long User);

    private static readonly FieldInfo? Callback = typeof(DispatcherOperation)
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(Field => Field.FieldType == typeof(Delegate));
    private readonly DispatcherHooks Hooks;
    private readonly Func<double?> ReadDrawnPosition;
    private readonly long Start = Stopwatch.GetTimestamp();
    private readonly Dictionary<DispatcherOperation, (long Time, long Cpu)> Running = [];
    private TimeSpan LastRendering = TimeSpan.MinValue;
    internal readonly List<Slice> Slices = [];
    internal readonly List<Position> Commands = [];
    internal readonly List<Position> Frames = [];

    internal ScrollDragTrace(Dispatcher Dispatcher, Func<double?> ReadDrawnPosition)
    {
        this.ReadDrawnPosition = ReadDrawnPosition;
        this.Hooks = Dispatcher.Hooks;
        this.Hooks.OperationStarted += this.StartOperation;
        this.Hooks.OperationCompleted += this.EndOperation;
        CompositionTarget.Rendering += this.Frame;
    }

    private static long CpuTime() => GetThreadTimes(-2, out _, out _, out var Kernel, out var User) ? Kernel + User : -1;
    private double Timestamp(long Time) => Stopwatch.GetElapsedTime(this.Start, Time).TotalMilliseconds;

    internal void Command(double Offset) => this.Commands.Add(new(this.Timestamp(Stopwatch.GetTimestamp()), Offset));

    internal void Layout(string Stage, long Start) =>
        this.Slices.Add(new(Stage, this.Timestamp(Start), Stopwatch.GetElapsedTime(Start).TotalMilliseconds, null));

    private void StartOperation(object? Sender, DispatcherHookEventArgs E) =>
        this.Running[E.Operation] = (Stopwatch.GetTimestamp(), CpuTime());

    private void EndOperation(object? Sender, DispatcherHookEventArgs E)
    {
        if (!this.Running.Remove(E.Operation, out var Start)) return;
        var Wall = Stopwatch.GetElapsedTime(Start.Time).TotalMilliseconds;
        if (Wall < 1) return;
        var Cpu = CpuTime();
        var Method = (Callback?.GetValue(E.Operation) as Delegate)?.Method;
        var Name = Method is null ? "" : $" {Method.DeclaringType?.Name}.{Method.Name}";
        this.Slices.Add(new($"{E.Operation.Priority}{Name}", this.Timestamp(Start.Time), Wall,
            Start.Cpu < 0 || Cpu < 0 ? null : (Cpu - Start.Cpu) / (double)TimeSpan.TicksPerMillisecond));
    }

    private void Frame(object? Sender, EventArgs E)
    {
        if (E is not RenderingEventArgs Frame || Frame.RenderingTime == this.LastRendering) return;
        this.LastRendering = Frame.RenderingTime;
        if (this.ReadDrawnPosition() is double Offset)
            this.Frames.Add(new(this.Timestamp(Stopwatch.GetTimestamp()), Offset));
    }

    public void Dispose()
    {
        CompositionTarget.Rendering -= this.Frame;
        this.Hooks.OperationStarted -= this.StartOperation;
        this.Hooks.OperationCompleted -= this.EndOperation;
        this.Running.Clear();
    }
}
