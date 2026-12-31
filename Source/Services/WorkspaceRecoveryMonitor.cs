using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using CDir.Models;

namespace CDir.Services;

internal sealed class WorkspaceRecoveryMonitor : IDisposable
{
    private const int MaxSnapshotBytes = 32 * 1024 * 1024;
    internal const string WatchArgument = "--workspace-recovery-watch";
    internal const string TestParentArgument = "--workspace-recovery-test-parent";
    private readonly Channel<(WorkspaceState State, DateTime Captured)> Snapshots =
        Channel.CreateBounded<(WorkspaceState, DateTime)>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly TaskCompletionSource FirstDelivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource Stop = new();
    private readonly EventWaitHandle CleanExit;

    private WorkspaceRecoveryMonitor(EventWaitHandle CleanExit) => this.CleanExit = CleanExit;

    private static string EventName(string Name) => @"Local\" + Name;

    internal static WorkspaceRecoveryMonitor? Start(string? TestRoot = null)
    {
        var Executable = Environment.ProcessPath;
        if (Executable is null) return null;
        var Helper = Path.Combine(AppContext.BaseDirectory, "CDirRecovery.exe");
        if (!File.Exists(Helper)) Helper = Executable;
        var Name = "CDir.Recovery." + Guid.NewGuid().ToString("N");
        var Clean = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(Name));
        try
        {
            using var Current = Process.GetCurrentProcess();
            var StartInfo = new ProcessStartInfo(Helper) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var Argument in new[] { WatchArgument, Name, Environment.ProcessId.ToString(),
                Current.StartTime.ToUniversalTime().Ticks.ToString(), TestRoot ?? "" })
                StartInfo.ArgumentList.Add(Argument);
            using var HelperProcess = Process.Start(StartInfo);
            if (HelperProcess is null) { Clean.Dispose(); return null; }
            var Monitor = new WorkspaceRecoveryMonitor(Clean);
            _ = Task.Run(() => Monitor.SendAsync(Name));
            return Monitor;
        }
        catch (Exception Error) when (Error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Clean.Dispose();
            return null;
        }
    }

    internal void Offer(WorkspaceState State) => this.Snapshots.Writer.TryWrite((State, DateTime.UtcNow));

    private async Task SendAsync(string Name)
    {
        try
        {
            using var Pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var Connect = CancellationTokenSource.CreateLinkedTokenSource(this.Stop.Token);
            Connect.CancelAfter(TimeSpan.FromSeconds(10));
            await Pipe.WaitForConnectionAsync(Connect.Token).ConfigureAwait(false);
            var Header = new byte[12];
            var Ack = new byte[1];
            byte[]? Last = null;
            await foreach (var Snapshot in this.Snapshots.Reader.ReadAllAsync(this.Stop.Token).ConfigureAwait(false))
            {
                var Payload = JsonSerializer.SerializeToUtf8Bytes(Snapshot.State);
                if (Payload.Length > MaxSnapshotBytes || Last is not null && Payload.AsSpan().SequenceEqual(Last)) continue;
                BinaryPrimitives.WriteInt32LittleEndian(Header, Payload.Length);
                BinaryPrimitives.WriteInt64LittleEndian(Header.AsSpan(4), Snapshot.Captured.Ticks);
                await Pipe.WriteAsync(Header, this.Stop.Token).ConfigureAwait(false);
                await Pipe.WriteAsync(Payload, this.Stop.Token).ConfigureAwait(false);
                await Pipe.ReadExactlyAsync(Ack, this.Stop.Token).ConfigureAwait(false);
                Last = Payload;
                this.FirstDelivery.TrySetResult();
            }
        }
        catch (Exception Error) when (Error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            this.FirstDelivery.TrySetCanceled();
        }
    }

    internal static async Task WatchAsync(string Name, int ParentId, long StartedUtcTicks, string WorkspacePath)
    {
        if (!Name.StartsWith("CDir.Recovery.", StringComparison.Ordinal) || !Guid.TryParseExact(Name[14..], "N", out _)) return;
        try
        {
            using var Parent = Process.GetProcessById(ParentId);
            if (Parent.StartTime.ToUniversalTime().Ticks != StartedUtcTicks) return;
            using var Clean = EventWaitHandle.OpenExisting(EventName(Name));
            using var Pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var Connect = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Pipe.ConnectAsync(Connect.Token).ConfigureAwait(false);
            var Header = new byte[12];
            byte[]? Latest = null;
            var Captured = default(DateTime);
            try
            {
                while (true)
                {
                    await Pipe.ReadExactlyAsync(Header).ConfigureAwait(false);
                    var Length = BinaryPrimitives.ReadInt32LittleEndian(Header);
                    var Ticks = BinaryPrimitives.ReadInt64LittleEndian(Header.AsSpan(4));
                    if (Length <= 0 || Length > MaxSnapshotBytes || Ticks <= 0 || Ticks > DateTime.MaxValue.Ticks) break;
                    var Payload = new byte[Length];
                    await Pipe.ReadExactlyAsync(Payload).ConfigureAwait(false);
                    Latest = Payload;
                    Captured = new DateTime(Ticks, DateTimeKind.Utc);
                    await Pipe.WriteAsync(new byte[] { 1 }).ConfigureAwait(false);
                }
            }
            catch (IOException) { }
            if (Latest is null || Clean.WaitOne(0)) return;
            await Parent.WaitForExitAsync().ConfigureAwait(false);
            if (Clean.WaitOne(0) || Captured <= WorkspaceDeltaStore.LastWriteTimeUtc(WorkspacePath)) return;
            if (JsonSerializer.Deserialize<WorkspaceState>(Latest) is { Version: 1, Tabs.Count: > 0 } State)
                new SessionWorkspaceStore(WorkspacePath).Save(State, Captured);
        }
        catch (Exception Error) when (Error is ArgumentException or InvalidOperationException or IOException or OperationCanceledException
            or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or System.ComponentModel.Win32Exception or JsonException)
        {
            if (AppMain.SmokeTest) Console.Error.WriteLine(Error);
        }
    }

    internal static async Task RunTestParentAsync(string Root, string ReadyName, bool NormalExit)
    {
        using var Monitor = Start(Root) ?? throw new InvalidOperationException("Could not start the recovery monitor.");
        Monitor.Offer(new WorkspaceState { Tabs = [new WorkspaceTabState { Alias = "Watched session", ScrollOffset = 735 }] });
        await Monitor.FirstDelivery.Task.WaitAsync(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
        using var Ready = EventWaitHandle.OpenExisting(EventName(ReadyName));
        Ready.Set();
        if (!NormalExit) await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        this.CleanExit.Set();
        this.Stop.Cancel();
        this.CleanExit.Dispose();
    }
}
