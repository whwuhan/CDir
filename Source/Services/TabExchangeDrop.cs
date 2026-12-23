using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using CDir.Models;

namespace CDir.Services;

internal static partial class TabExchange
{
    private static string DropName(int ProcessId) => AppMain.SmokeTest
        ? $"CDir.TestTabDrop.{ProcessId}" : $"CDir.TabDrop.{ProcessId}";
    private sealed record NativeDrop(int X, int Y, WorkspaceTabState Tab, long Handle = 0);

    internal static Task<bool> TrySendDetachedTabAsync(int Target, int X, int Y, WorkspaceTabState Tab, long Handle = 0) =>
        Task.Run(() => SendDetachedTabAsync(Target, X, Y, Tab, Handle));

    private static async Task<bool> SendDetachedTabAsync(int Target, int X, int Y, WorkspaceTabState Tab, long Handle)
    {
        if (AppMain.SmokeTest ? Target != Environment.ProcessId : !InstanceWorkspaceService.IsUserInstance(Target)) return false;
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var Pipe = new NamedPipeClientStream(".", DropName(Target), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await Pipe.ConnectAsync(750, Timeout.Token).ConfigureAwait(false);
            Verify(Pipe, false, Target);
            var Bytes = JsonSerializer.SerializeToUtf8Bytes(new NativeDrop(X, Y, Tab, Handle));
            await Pipe.WriteAsync(BitConverter.GetBytes(Bytes.Length), Timeout.Token).ConfigureAwait(false);
            await Pipe.WriteAsync(Bytes, Timeout.Token).ConfigureAwait(false);
            var Reply = new byte[1];
            if (await Pipe.ReadAsync(Reply, Timeout.Token).ConfigureAwait(false) != 1 || Reply[0] != 1) return false;
            await Pipe.WriteAsync(Reply, Timeout.Token).ConfigureAwait(false);
            return await Pipe.ReadAsync(Reply, Timeout.Token).ConfigureAwait(false) == 1 && Reply[0] == 1;
        }
        catch (Exception Error) when (Error is IOException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("Could not transfer the detached tab into the target window: {0}", Error.Message);
            return false;
        }
    }

    internal static async Task ListenForDetachedDropsAsync(Func<long, int, int, WorkspaceTabState, Task<Action<bool>?>> Import, CancellationToken Stop)
    {
        while (!Stop.IsCancellationRequested)
        {
            try
            {
                using var Pipe = new NamedPipeServerStream(DropName(Environment.ProcessId), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await Pipe.WaitForConnectionAsync(Stop).ConfigureAwait(false);
                Verify(Pipe, true);
                using var Request = CancellationTokenSource.CreateLinkedTokenSource(Stop);
                Request.CancelAfter(TimeSpan.FromSeconds(5));
                var Header = new byte[4];
                await Pipe.ReadExactlyAsync(Header, Request.Token).ConfigureAwait(false);
                var Size = BitConverter.ToInt32(Header);
                if (Size is <= 0 or > 16777216) continue;
                var Bytes = new byte[Size];
                await Pipe.ReadExactlyAsync(Bytes, Request.Token).ConfigureAwait(false);
                var Drop = JsonSerializer.Deserialize<NativeDrop>(Bytes);
                var Complete = Drop?.Tab?.Settings is not null ? await Import(Drop.Handle, Drop.X, Drop.Y, Drop.Tab).ConfigureAwait(false) : null;
                var Committed = false;
                try
                {
                    using var Decision = CancellationTokenSource.CreateLinkedTokenSource(Stop);
                    Decision.CancelAfter(TimeSpan.FromSeconds(5));
                    var Reply = new byte[] { Complete is not null ? (byte)1 : (byte)0 };
                    await Pipe.WriteAsync(Reply, Decision.Token).ConfigureAwait(false);
                    // Keep the recipient hidden until the source agrees to transfer ownership.
                    if (Complete is not null && await Pipe.ReadAsync(Reply, Decision.Token).ConfigureAwait(false) == 1 && Reply[0] == 1)
                    {
                        await Pipe.WriteAsync(Reply, Decision.Token).ConfigureAwait(false);
                        Committed = true;
                    }
                }
                finally { Complete?.Invoke(Committed); }
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or JsonException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                if (!Stop.IsCancellationRequested) await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }
}
