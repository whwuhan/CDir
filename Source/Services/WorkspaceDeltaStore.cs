using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CDir.Models;

namespace CDir.Services;

internal static class WorkspaceDeltaStore
{
    private const int MinimumCheckpointBytes = 1024 * 1024;
    internal static string JournalPath(string Path) => Path + ".changes";

    internal static DateTime LastWriteTimeUtc(string Path)
    {
        var Journal = JournalPath(Path);
        DurableJsonStore.CheckTestPath(Path);
        DurableJsonStore.CheckTestPath(Journal);
        var BaseTime = File.GetLastWriteTimeUtc(Path);
        var JournalInfo = new FileInfo(Journal);
        var JournalTime = JournalInfo.Exists && JournalInfo.Length > 0 ? JournalInfo.LastWriteTimeUtc : DateTime.MinValue;
        return JournalTime > BaseTime ? JournalTime : BaseTime;
    }

    internal static WorkspaceState? Read(string Path)
    {
        try { return JsonSerializer.Deserialize<WorkspaceState>(ReadText(Path)); }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException) { return null; }
    }

    internal static string ReadText(string Path)
    {
        var Base = DurableJsonStore.ReadText(Path);
        var Journal = JournalPath(Path);
        DurableJsonStore.CheckTestPath(Journal);
        if (!File.Exists(Journal)) return Base;
        using var Stream = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var State = Replay(Base, Stream, out var ValidLength);
        return ValidLength == 0 ? Base : State.ToJsonString();
    }

    // Callers retain their existing shared-workspace conflict policy. The file
    // handle also serializes a replay and append against another new writer.
    internal static bool Write(string Path, string Json)
    {
        DurableJsonStore.CheckTestPath(Path);
        var Journal = JournalPath(Path);
        DurableJsonStore.CheckTestPath(Journal);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        using var Stream = new FileStream(Journal, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
        if (!File.Exists(Path) && !File.Exists(Path + ".bak"))
        {
            DurableJsonStore.Write(Path, Json);
            Stream.SetLength(0);
            return true;
        }

        string Base;
        try { Base = DurableJsonStore.ReadText(Path); }
        catch (IOException)
        {
            DurableJsonStore.Write(Path, Json);
            Stream.SetLength(0);
            return true;
        }

        var Previous = Replay(Base, Stream, out var ValidLength);
        var Changes = new List<Change>();
        var Next = JsonNode.Parse(Json)!.AsObject();
        Diff(Previous, Next, [], Changes);
        if (Changes.Count == 0) return false;
        Stream.SetLength(ValidLength);
        Stream.Position = ValidLength;
        if (ValidLength == 0) Stream.Write(Encoding.ASCII.GetBytes(BaseId(Base) + "\n"));
        Stream.Write(JsonSerializer.SerializeToUtf8Bytes(Changes));
        Stream.WriteByte((byte)'\n');
        Stream.Flush(flushToDisk: true);

        // Checkpoint only while processing a shutdown save. The appended state
        // is already complete if the process exits during checkpointing.
        if (Stream.Length > Math.Max(MinimumCheckpointBytes, (long)Encoding.UTF8.GetByteCount(Json) * 4))
        {
            try
            {
                DurableJsonStore.Write(Path, Json);
                Stream.SetLength(0);
                Stream.Flush(flushToDisk: true);
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return true;
    }

    private static string BaseId(string Json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json)));

    private static JsonObject Replay(string Base, FileStream Stream, out int ValidLength)
    {
        var State = JsonNode.Parse(Base)!.AsObject();
        ValidLength = 0;
        if (Stream.Length == 0) return State;
        using var Contents = new MemoryStream();
        Stream.CopyTo(Contents);
        var Bytes = Contents.GetBuffer();
        var Length = (int)Contents.Length;
        var Header = Array.IndexOf(Bytes, (byte)'\n', 0, Length);
        if (Header != 64 || Encoding.ASCII.GetString(Bytes, 0, Header) != BaseId(Base)) return State;
        ValidLength = Header + 1;
        while (ValidLength < Length)
        {
            var End = Array.IndexOf(Bytes, (byte)'\n', ValidLength, Length - ValidLength);
            if (End < 0) break;
            try
            {
                var Changes = JsonSerializer.Deserialize<Change[]>(Bytes.AsSpan(ValidLength, End - ValidLength)) ?? throw new JsonException();
                foreach (var Change in Changes) Apply(State, Change ?? throw new JsonException());
            }
            catch (Exception Error) when (Error is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
            {
                // Rebuild the valid prefix if a malformed transaction was only
                // partially applied. An uncommitted trailing line is ignored.
                State = JsonNode.Parse(Base)!.AsObject();
                var Start = Header + 1;
                while (Start < ValidLength)
                {
                    End = Array.IndexOf(Bytes, (byte)'\n', Start, ValidLength - Start);
                    foreach (var Change in JsonSerializer.Deserialize<Change[]>(Bytes.AsSpan(Start, End - Start))!)
                        Apply(State, Change);
                    Start = End + 1;
                }
                break;
            }
            ValidLength = End + 1;
        }
        return State;
    }

    private sealed record Change(string[] Path, JsonNode? Value = null, bool Remove = false);

    private static void Diff(JsonNode? Previous, JsonNode? Next, string[] Path, List<Change> Changes)
    {
        if (Previous is JsonObject OldObject && Next is JsonObject NewObject)
        {
            foreach (var (Name, OldValue) in OldObject)
                if (NewObject.TryGetPropertyValue(Name, out var NewValue)) Diff(OldValue, NewValue, [.. Path, Name], Changes);
                else Changes.Add(new([.. Path, Name], Remove: true));
            foreach (var (Name, NewValue) in NewObject)
                if (!OldObject.ContainsKey(Name)) Changes.Add(new([.. Path, Name], NewValue));
        }
        else if (Previous is JsonArray OldArray && Next is JsonArray NewArray)
        {
            string Index(int Value) => Value.ToString(CultureInfo.InvariantCulture);
            for (var Item = 0; Item < Math.Min(OldArray.Count, NewArray.Count); Item++)
                Diff(OldArray[Item], NewArray[Item], [.. Path, Index(Item)], Changes);
            for (var Item = OldArray.Count - 1; Item >= NewArray.Count; Item--)
                Changes.Add(new([.. Path, Index(Item)], Remove: true));
            for (var Item = OldArray.Count; Item < NewArray.Count; Item++)
                Changes.Add(new([.. Path, Index(Item)], NewArray[Item]));
        }
        else if (!JsonNode.DeepEquals(Previous, Next)) Changes.Add(new(Path, Next));
    }

    private static void Apply(JsonObject Root, Change Change)
    {
        if (Change.Path is not { Length: > 0 }) throw new JsonException();
        static int Index(string Part) => int.Parse(Part, CultureInfo.InvariantCulture);
        JsonNode Parent = Root;
        foreach (var Part in Change.Path.AsSpan(0, Change.Path.Length - 1))
            Parent = (Parent is JsonArray Items ? Items[Index(Part)] : Parent[Part]) ?? throw new JsonException();
        var Key = Change.Path[^1];
        if (Parent is JsonArray Array)
        {
            var Position = Index(Key);
            if (Change.Remove) Array.RemoveAt(Position);
            else if (Position == Array.Count) Array.Add(Change.Value);
            else Array[Position] = Change.Value;
        }
        else if (Change.Remove) Parent.AsObject().Remove(Key);
        else Parent[Key] = Change.Value;
    }
}
