using System.IO;

namespace CDir.Services;

// An open directory handle can prevent Windows from renaming any of its
// ancestors. Watch the volume or share root and filter events in memory.
internal sealed class DirectoryChangeSubscription : IDisposable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, RootWatch> Roots = new(StringComparer.OrdinalIgnoreCase);

    private readonly RootWatch Root;
    private readonly Action<FileSystemEventArgs> Changed;
    private readonly Action Overflow;
    private readonly string Prefix;
    private int Disposed;

    public string Path { get; }
    public bool IncludeSubdirectories { get; }
    public volatile bool EnableRaisingEvents = true;

    public DirectoryChangeSubscription(string Path, bool Recursive, Action<FileSystemEventArgs> Changed, Action Overflow)
    {
        this.Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Path));
        this.Prefix = System.IO.Path.EndsInDirectorySeparator(this.Path) ? this.Path : this.Path + "\\";
        this.IncludeSubdirectories = Recursive;
        this.Changed = Changed;
        this.Overflow = Overflow;
        var RootPath = System.IO.Path.GetPathRoot(this.Path)!;
        lock (Gate)
        {
            if (!Roots.TryGetValue(RootPath, out var Watch))
            {
                Watch = new RootWatch(RootPath);
                Roots.Add(RootPath, Watch);
            }
            this.Root = Watch;
            Watch.Attach(this);
        }
    }

    private bool Includes(string Name)
    {
        if (string.Equals(Name, this.Path, StringComparison.OrdinalIgnoreCase)) return true;
        if (!Name.StartsWith(this.Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return this.IncludeSubdirectories || Name.AsSpan(this.Prefix.Length).IndexOf('\\') < 0;
    }

    private bool IsAncestor(string Name) =>
        this.Path.Length > Name.Length && this.Path[Name.Length] == '\\' &&
        this.Path.StartsWith(Name, StringComparison.OrdinalIgnoreCase);

    private void OnChanged(object Sender, FileSystemEventArgs Event)
    {
        if (!this.EnableRaisingEvents || Volatile.Read(ref this.Disposed) != 0) return;
        if (!this.IncludeSubdirectories && Event.ChangeType == WatcherChangeTypes.Changed
            && string.Equals(Event.FullPath, this.Path, StringComparison.OrdinalIgnoreCase)) return;
        if (this.Includes(Event.FullPath) || Event is RenamedEventArgs Rename && this.Includes(Rename.OldFullPath))
            this.Changed(Event);
        else if (Event.ChangeType is WatcherChangeTypes.Deleted or WatcherChangeTypes.Renamed
            && (this.IsAncestor(Event.FullPath) || Event is RenamedEventArgs Moved && this.IsAncestor(Moved.OldFullPath)))
            this.Overflow(); // A whole ancestor moved; every path under it may be stale.
    }

    private void OnError(object Sender, ErrorEventArgs Event)
    {
        if (this.EnableRaisingEvents && Volatile.Read(ref this.Disposed) == 0) this.Overflow();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.Disposed, 1) != 0) return;
        lock (Gate)
        {
            if (!this.Root.Detach(this)) return;
            Roots.Remove(this.Root.Watcher.Path);
            this.Root.Watcher.Dispose();
        }
    }

    private sealed class RootWatch
    {
        public FileSystemWatcher Watcher { get; }
        private int Subscribers;

        public RootWatch(string Path)
        {
            this.Watcher = new FileSystemWatcher(Path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    | NotifyFilters.Size | NotifyFilters.Attributes
            };
            try { this.Watcher.EnableRaisingEvents = true; }
            catch { this.Watcher.Dispose(); throw; }
        }

        public void Attach(DirectoryChangeSubscription Subscription)
        {
            this.Watcher.Changed += Subscription.OnChanged;
            this.Watcher.Created += Subscription.OnChanged;
            this.Watcher.Deleted += Subscription.OnChanged;
            this.Watcher.Renamed += Subscription.OnChanged;
            this.Watcher.Error += Subscription.OnError;
            this.Subscribers++;
        }

        public bool Detach(DirectoryChangeSubscription Subscription)
        {
            this.Watcher.Changed -= Subscription.OnChanged;
            this.Watcher.Created -= Subscription.OnChanged;
            this.Watcher.Deleted -= Subscription.OnChanged;
            this.Watcher.Renamed -= Subscription.OnChanged;
            this.Watcher.Error -= Subscription.OnError;
            return --this.Subscribers == 0;
        }
    }
}
