using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using CDir.Models;
using Microsoft.Win32.SafeHandles;

namespace CDir.Services;

// Only a one-use random rendezvous name travels through OLE. The workspace
// stays on a current-user pipe, with both executable paths verified.
internal static partial class TabExchange
{
    internal const string Format = "CDir.WorkspaceTab.v1";
    internal const string PinnedFormat = "CDir.WorkspaceTab.Pinned.v1";
    private static string Name(Guid Ticket) => (AppMain.SmokeTest ? "CDir.TestTab." : "CDir.Tab.") + Ticket.ToString("N");

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle Pipe, out int Id);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle Pipe, out int Id);

    private static void Verify(PipeStream Pipe, bool Server, int? Child = null)
    {
        int Id;
        if (!(Server ? GetNamedPipeClientProcessId(Pipe.SafePipeHandle, out Id)
            : GetNamedPipeServerProcessId(Pipe.SafePipeHandle, out Id))) throw new UnauthorizedAccessException();
        using var Peer = Process.GetProcessById(Id);
        if (AppMain.SmokeTest ? Id != (Child ?? Environment.ProcessId) :
            Id == Environment.ProcessId || (Child.HasValue ? Id != Child : !InstanceWorkspaceService.IsUserInstance(Id))
            || !string.Equals(Peer.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
    }

    // Only the snapshot needs WPF affinity. Pipe setup, process creation,
    // executable verification and serialization must not stall the drag source.
    internal static Task<bool> SendAsync(Guid Ticket, WorkspaceState State, Func<int>? Launch = null) =>
        Task.Run(() => SendCoreAsync(Ticket, State, Launch));

    internal static Task<bool> OpenWindowAsync(WorkspaceState State)
    {
        var Ticket = Guid.NewGuid();
        return SendAsync(Ticket, State, () =>
        {
            var Start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("The application path is unavailable."))
                { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
            Start.ArgumentList.Add("--take-tab");
            Start.ArgumentList.Add(Ticket.ToString("N"));
            using var Child = Process.Start(Start) ?? throw new InvalidOperationException("The new window could not be started.");
            return Child.Id;
        });
    }

    private static async Task<bool> SendCoreAsync(Guid Ticket, WorkspaceState State, Func<int>? Launch)
    {
        using var Stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var Pipe = new NamedPipeServerStream(Name(Ticket), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var Child = Launch?.Invoke();
        // Serialize while the child loads its runtime, before the connection arrives.
        var Bytes = JsonSerializer.SerializeToUtf8Bytes(State);
        await Pipe.WaitForConnectionAsync(Stop.Token);
        Verify(Pipe, true, Child);
        await Pipe.WriteAsync(BitConverter.GetBytes(Bytes.Length), Stop.Token);
        await Pipe.WriteAsync(Bytes, Stop.Token);
        var Ack = new byte[1];
        return await Pipe.ReadAsync(Ack, Stop.Token) == 1 && Ack[0] == 1;
    }

    internal sealed record Receipt(NamedPipeClientStream Pipe, WorkspaceState State) : IDisposable
    {
        internal Task ConfirmAsync() => Pipe.WriteAsync(new byte[] { 1 }, 0, 1);
        public void Dispose() => Pipe.Dispose();
    }

    internal static async Task<Receipt> ReceiveAsync(Guid Ticket, int? TestParent = null)
    {
        using var Stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var Pipe = new NamedPipeClientStream(".", Name(Ticket), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await Pipe.ConnectAsync(Stop.Token).ConfigureAwait(false);
            Verify(Pipe, false, AppMain.SmokeTest ? TestParent : null);
            var Header = new byte[4];
            await Pipe.ReadExactlyAsync(Header, Stop.Token).ConfigureAwait(false);
            var Length = BitConverter.ToInt32(Header);
            if (Length is <= 0 or > 16777216) throw new InvalidDataException();
            var Data = new byte[Length];
            await Pipe.ReadExactlyAsync(Data, Stop.Token).ConfigureAwait(false);
            var State = JsonSerializer.Deserialize<WorkspaceState>(Data);
            if (State is not { Version: 1, Tabs.Count: 1 } || State.Tabs[0]?.Settings is null) throw new InvalidDataException();
            return new(Pipe, State);
        }
        catch { Pipe.Dispose(); throw; }
    }
}
