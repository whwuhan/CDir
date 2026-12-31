using System.IO;
using System.Text.Json;
using CDir.Models;

namespace CDir.Services;

// Each process owns a file: shutdown never waits for another process or a save decision.
internal sealed class SessionWorkspaceStore(string WorkspacePath)
{
    private readonly string DirectoryPath = WorkspacePath + ".sessions";
    private readonly string Id = Guid.NewGuid().ToString("N");
    private string? LastJson;
    private string SnapshotPath => Path.Combine(this.DirectoryPath, this.Id + ".json");

    internal bool Save(WorkspaceState State, DateTime? CapturedUtc = null)
    {
        try
        {
            var Json = JsonSerializer.Serialize(State);
            var IsOlder = WorkspaceDeltaStore.LastWriteTimeUtc(this.SnapshotPath) <= WorkspaceDeltaStore.LastWriteTimeUtc(WorkspacePath);
            if (Json != this.LastJson || IsOlder)
            {
                // Renew an unchanged private checkpoint if a newer shared save
                // would otherwise make the checkpoint invisible during recovery.
                if (!WorkspaceDeltaStore.Write(this.SnapshotPath, Json) && IsOlder)
                    File.SetLastWriteTimeUtc(this.SnapshotPath, DateTime.UtcNow);
                if (CapturedUtc is { } Captured) File.SetLastWriteTimeUtc(this.SnapshotPath, Captured);
                this.LastJson = Json;
            }
            return true;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    internal WorkspaceState? ReadLatest()
    {
        try
        {
            DurableJsonStore.CheckTestPath(this.DirectoryPath);
            if (!Directory.Exists(this.DirectoryPath)) return null;
            var Cutoff = WorkspaceDeltaStore.LastWriteTimeUtc(WorkspacePath);
            WorkspaceState? Latest = null;
            DateTime LatestWrite = default;
            foreach (var FilePath in Directory.EnumerateFiles(this.DirectoryPath, "*.json"))
            {
                DurableJsonStore.CheckTestPath(FilePath);
                var Written = WorkspaceDeltaStore.LastWriteTimeUtc(FilePath);
                if (Written <= Cutoff) continue;
                var State = WorkspaceDeltaStore.Read(FilePath);
                if (State is not { Version: 1, Tabs.Count: > 0 } || State.Tabs.Any(Tab => Tab is null || Tab.Settings is null)) continue;
                if (Latest is null || State.LastActivatedUtc > Latest.LastActivatedUtc
                    || State.LastActivatedUtc == Latest.LastActivatedUtc && Written > LatestWrite)
                { Latest = State; LatestWrite = Written; }
            }
            return Latest;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    internal void Discard()
    {
        try
        {
            foreach (var FilePath in new[] { this.SnapshotPath, this.SnapshotPath + ".bak", WorkspaceDeltaStore.JournalPath(this.SnapshotPath) })
            {
                DurableJsonStore.CheckTestPath(FilePath);
                File.Delete(FilePath);
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
