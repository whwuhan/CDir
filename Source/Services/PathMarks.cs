using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Win32.SafeHandles;

namespace CDir.Services;

internal static class PathMarks
{
    internal static readonly SolidColorBrush[] Palette =
        [Brushes.Tomato, Brushes.DarkOrange, Brushes.Gold, Brushes.MediumSeaGreen,
         Brushes.DodgerBlue, Brushes.MediumPurple, Brushes.SlateGray];

    internal static readonly string FileName = Path.Combine(AppMain.SmokeTest ? AppMain.SmokeRoot!
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDir"), "PathMarks.json");
    private static readonly object Gate = new();
    private static volatile Dictionary<string, int>? Marks;
    internal static bool IsLoadedAndEmpty => Marks is { Count: 0 };
    internal static event Action? Changed;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string Path, uint Access, FileShare Share, IntPtr Security,
        uint Creation, uint Flags, IntPtr Template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle Handle, int Class, out FileId Info, int Size);
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { internal ulong Volume, Low, High; }

    // FILE_ID_INFO survives renames and same-volume moves. Open the link itself,
    // including directories, without requesting data access or blocking deletion.
    private static string? Identity(string Name)
    {
        if (!Path.IsPathFullyQualified(Name) || AppMain.SmokeTest && !AppMain.IsInsideSmokeScope(Name)) return null;
        using var Handle = CreateFile(Path.TrimEndingDirectorySeparator(Name), 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        return !Handle.IsInvalid && GetFileInformationByHandleEx(Handle, 18, out var Id, Marshal.SizeOf<FileId>())
            && (Id.Low | Id.High) != 0 ? $"{Id.Volume:X16}{Id.High:X16}{Id.Low:X16}" : null;
    }

    // Persist identity and last known path together. A path alone never matches
    // another file after migration from the original path-only settings.
    private static Dictionary<string, int> Read()
    {
        if (!File.Exists(FileName)) return [];
        return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(FileName)) ?? [];
    }

    private static Dictionary<string, int> Index(Dictionary<string, int> Rows)
    {
        var Result = new Dictionary<string, int>();
        foreach (var (Key, Color) in Rows)
            if (Key.IndexOf('|') == 48 && (uint)Color < Palette.Length) Result[Key[..48]] = Color;
        return Result;
    }

    private static void Update(Action<Dictionary<string, int>> Edit)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            using var Guard = File.Open(FileName + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var Rows = Read();
            var Legacy = Rows.Where(P => !P.Key.Contains('|')).ToArray();
            if (Legacy.Length > 0 && !File.Exists(FileName + ".legacy.bak"))
                File.Copy(FileName, FileName + ".legacy.bak");
            foreach (var (Name, Color) in Legacy)
            {
                Rows.Remove(Name);
                if (Identity(Name) is { } Id) Rows[Id + "|" + Name] = Color;
            }
            Edit(Rows);
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(Rows));
            File.Move(FileName + ".tmp", FileName, true);
            Marks = Index(Rows);
        }
        ApplicationChanged();
    }

    private static void ApplicationChanged() =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => Changed?.Invoke());

    internal static void Reload()
    {
        try
        {
            lock (Gate)
            {
                var Rows = Read();
                if (Rows.Keys.Any(Name => !Name.Contains('|'))) { Update(_ => { }); return; }
                var Current = Index(Rows);
                if (Marks is { } Previous && Previous.Count == Current.Count
                    && Current.All(Pair => Previous.TryGetValue(Pair.Key, out var Color) && Color == Pair.Value))
                    return;
                Marks = Current;
            }
            ApplicationChanged();
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
        { Marks ??= []; }
    }

    internal static int Get(string? PathName, bool IncludeAncestors = false)
    {
        if (string.IsNullOrEmpty(PathName) || !Path.IsPathFullyQualified(PathName)) return -1;
        if (Marks is null) Reload();
        if (Marks is not { Count: > 0 } Current) return -1;
        for (var Candidate = Path.TrimEndingDirectorySeparator(PathName); Candidate is not null;
            Candidate = IncludeAncestors ? Path.GetDirectoryName(Candidate) : null)
        {
            if (Identity(Candidate) is { } Id && Current.TryGetValue(Id, out var Index)) return Index;
        }
        return -1;
    }

    internal static int Common(string[] Paths)
    {
        var Index = Get(Paths[0]);
        return Index >= 0 && Paths.All(PathName => Get(PathName) == Index) ? Index : -1;
    }

    internal static void Toggle(string[] Paths, int Color)
    {
        if ((uint)Color >= Palette.Length || Paths.Length == 0) return;
        var Entries = Paths.Select(Name => (Name: Path.TrimEndingDirectorySeparator(Name),
            Id: Identity(Name) ?? throw new IOException(Name))).DistinctBy(P => P.Id).ToArray();
        Update(Rows =>
        {
            var Current = Index(Rows);
            var Clear = Entries.All(P => Current.GetValueOrDefault(P.Id, -1) == Color);
            var Ids = Entries.Select(P => P.Id).ToHashSet();
            foreach (var Key in Rows.Keys.Where(K => K.Length > 48 && Ids.Contains(K[..48])).ToArray()) Rows.Remove(Key);
            if (!Clear) foreach (var P in Entries) Rows[P.Id + "|" + P.Name] = Color;
        });
    }

    internal static Action<string, string> PrepareMove(IEnumerable<string> Sources)
    {
        var Pending = new List<(string Key, string Name)>();
        try
        {
            var Roots = Sources.Select(Path.TrimEndingDirectorySeparator).ToArray();
            var Rows = Read();
            if (Rows.Count == 0) return (_, _) => { };
            var Known = Rows.Keys.Where(K => K.IndexOf('|') == 48).DistinctBy(K => K[..48]).ToDictionary(K => K[..48], StringComparer.Ordinal);
            // A root may already have been renamed outside CDir.
            foreach (var Root in Roots)
                if (Identity(Root) is { } Id && Known.TryGetValue(Id, out var Key)) Pending.Add((Key, Root));
            foreach (var Key in Rows.Keys)
            {
                if (Key.IndexOf('|') != 48) continue;
                var Name = Key[49..];
                if (Roots.Any(Root => Name.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) && Identity(Name) == Key[..48]) Pending.Add((Key, Name));
            }
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException) { }
        return (Source, Target) =>
        {
            var Matches = Pending.Where(P => Within(P.Name, Source)).ToArray();
            if (Matches.Length == 0) return;
            try
            {
                Update(Rows =>
                {
                    foreach (var P in Matches)
                    {
                        var NewName = Target + P.Name[Source.Length..];
                        if (Identity(NewName) is not { } Id || !Rows.Remove(P.Key, out var Color)) continue;
                        foreach (var Old in Rows.Keys.Where(K => K.StartsWith(Id + "|", StringComparison.Ordinal)).ToArray())
                            Rows.Remove(Old);
                        Rows[Id + "|" + NewName] = Color;
                    }
                });
            }
            catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException)
            { System.Diagnostics.Trace.TraceWarning(Error.Message); }
        };
        static bool Within(string Name, string Root) => Name.Equals(Root, StringComparison.OrdinalIgnoreCase)
            || Name.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
