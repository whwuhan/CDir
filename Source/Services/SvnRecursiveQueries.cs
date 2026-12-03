namespace CDir.Services;

/// <summary>Shares recursive SVN change scans between tabs in one application process.</summary>
internal sealed class SvnRecursiveQueries
{
    private readonly object Sync = new();
    private readonly CancellationTokenSource Shutdown = new();
    private readonly Dictionary<string, Scan> Scans = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<VersionSnapshot> ReadAsync(string Root, string? Scope, Func<CancellationToken, Task<VersionSnapshot>> Read,
        CancellationToken Cancellation)
    {
        var Key = Root + "\0" + Scope;
        while (true)
        {
            Cancellation.ThrowIfCancellationRequested();
            this.Shutdown.Token.ThrowIfCancellationRequested();
            Task<VersionSnapshot> Work;
            bool CanUseResult;
            lock (this.Sync)
            {
                var Now = Environment.TickCount64;
                foreach (var Old in this.Scans.Where(Entry => Entry.Value.Work.IsCompleted && Now - Entry.Value.FinishedAt > 60_000).ToArray())
                    this.Scans.Remove(Old.Key);
                if (!this.Scans.TryGetValue(Key, out var Scan))
                {
                    Scan = new(Root);
                    this.Scans.Add(Key, Scan);
                    this.Start(Scan, Read);
                }
                else if (Scan.Work.IsCompleted && (Scan.Dirty || !Scan.Work.IsCompletedSuccessfully))
                    this.Start(Scan, Read);
                Work = Scan.Work;
                // A request arriving during a dirty scan needs the next result.
                // A delayed scan already incorporates changes made before it starts.
                CanUseResult = !Scan.Dirty || Scan.WaitingToStart;
            }

            var Snapshot = await Work.WaitAsync(Cancellation).ConfigureAwait(false);
            if (CanUseResult) return Snapshot;
        }
    }

    internal void Stop() => this.Shutdown.Cancel();

    internal void Invalidate(string? Path)
    {
        lock (this.Sync)
            foreach (var Scan in this.Scans.Values)
                if (Path is null || string.Equals(Path, Scan.Root, StringComparison.OrdinalIgnoreCase)
                    || Path.StartsWith(Scan.RootPrefix, StringComparison.OrdinalIgnoreCase)
                    || Scan.Root.StartsWith(Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    Scan.Dirty = true;
    }

    private void Start(Scan Scan, Func<CancellationToken, Task<VersionSnapshot>> Read)
    {
        Scan.WaitingToStart = true;
        Scan.Work = Task.Run(async () =>
        {
            var Delay = Scan.NextScanAt - Environment.TickCount64;
            if (Delay > 0) await Task.Delay((int)Delay, this.Shutdown.Token).ConfigureAwait(false);

            lock (this.Sync)
            {
                Scan.WaitingToStart = false;
                Scan.Dirty = false;
            }

            var Started = Environment.TickCount64;
            try { return await Read(this.Shutdown.Token).ConfigureAwait(false); }
            finally
            {
                lock (this.Sync)
                {
                    Scan.FinishedAt = Environment.TickCount64;
                    var Duration = Scan.FinishedAt - Started;
                    // Give expensive scans a breather when writes keep invalidating the working copy.
                    // Short scans still refresh at the normal file-watcher cadence.
                    Scan.NextScanAt = Scan.FinishedAt + (Duration >= 2_000 ? Math.Min(Duration, 10_000) : 0);
                }
            }
        });
    }

    private sealed class Scan(string RootPath)
    {
        internal readonly string Root = RootPath;
        internal readonly string RootPrefix = RootPath.TrimEnd('\\') + "\\";
        internal Task<VersionSnapshot> Work = null!;
        internal bool Dirty;
        internal bool WaitingToStart;
        internal long FinishedAt;
        internal long NextScanAt;
    }
}
