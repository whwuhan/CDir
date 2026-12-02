using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CDir.Services;

// Child processes (files, scripts, the terminal) inherit CDir's environment. A
// launcher such as a build script or IDE agent can leave variables like
// NoDefaultCurrentDirectoryInExePath, TERM=dumb or a modified PATH that break
// .bat files, so CDir uses the user's registry environment, as Explorer does.
internal static class UserEnvironmentService
{
    // TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_IMPERSONATE, as CreateEnvironmentBlock requires.
    private const uint TokenAccess = 0x0008 | 0x0002 | 0x0004;
    private const int SettingChangeMessage = 0x001A;

    internal static bool IsEnvironmentChange(int Message, IntPtr LParam)
        => Message == SettingChangeMessage && LParam != IntPtr.Zero
            && string.Equals(Marshal.PtrToStringUni(LParam), "Environment", StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, string>? ReadUserEnvironment()
    {
        using var Self = Process.GetCurrentProcess();
        if (!OpenProcessToken(Self.Handle, TokenAccess, out var Token)) return null;
        try
        {
            if (!CreateEnvironmentBlock(out var Block, Token, false)) return null;
            try { return ParseBlock(Block); }
            finally { DestroyEnvironmentBlock(Block); }
        }
        finally { CloseHandle(Token); }
    }

    internal static Dictionary<string, string> ParseBlock(IntPtr Block)
    {
        var Result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var Offset = 0;
        while (true)
        {
            var Entry = Marshal.PtrToStringUni(Block + Offset);
            if (string.IsNullOrEmpty(Entry)) break;
            Offset += (Entry.Length + 1) * sizeof(char);
            // Names starting with '=' are per-drive working directories, not variables.
            var Split = Entry.IndexOf('=', 1);
            if (Split > 0) Result[Entry[..Split]] = Entry[(Split + 1)..];
        }
        return Result;
    }

    // Returns the variables to set (null value = remove) so the current
    // environment matches Target while keeping the names in Preserve.
    internal static Dictionary<string, string?> PlanChanges(IDictionary Current, IReadOnlyDictionary<string, string> Target, IReadOnlyCollection<string> Preserve)
    {
        var Changes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry Entry in Current)
        {
            var Name = (string)Entry.Key;
            if (Name.Length == 0 || Name[0] == '=' || Preserve.Contains(Name, StringComparer.OrdinalIgnoreCase)) continue;
            if (!Target.ContainsKey(Name)) Changes[Name] = null;
        }
        foreach (var (Name, Value) in Target)
        {
            if (Preserve.Contains(Name, StringComparer.OrdinalIgnoreCase)) continue;
            if (!string.Equals(Current[Name] as string, Value, StringComparison.Ordinal)) Changes[Name] = Value;
        }
        return Changes;
    }

    internal static bool Apply(IReadOnlyCollection<string>? Preserve = null)
    {
        var Target = ReadUserEnvironment();
        if (Target is null || Target.Count == 0 || !Target.ContainsKey("SystemRoot")) return false;
        foreach (var (Name, Value) in PlanChanges(Environment.GetEnvironmentVariables(), Target, Preserve ?? []))
            Environment.SetEnvironmentVariable(Name, Value);
        return true;
    }

    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr Process, uint Access, out IntPtr Token);
    [DllImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr Environment, IntPtr Token, [MarshalAs(UnmanagedType.Bool)] bool Inherit);
    [DllImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr Environment);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr Handle);
}
