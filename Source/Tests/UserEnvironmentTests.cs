using System.Collections;
using System.Diagnostics;
using Microsoft.Win32;
using CDir.Services;

internal sealed partial class RegressionRunner
{
    private void RunUserEnvironmentChecks()
    {
        this.Test("User environment is read from Windows without launcher-only variables", () =>
        {
            var Target = UserEnvironmentService.ReadUserEnvironment();
            Check(Target is not null && Target.ContainsKey("SystemRoot") && Target.ContainsKey("Path") && Target.ContainsKey("USERPROFILE"),
                "CreateEnvironmentBlock did not return the user's environment.");
            foreach (var Name in new[] { "NoDefaultCurrentDirectoryInExePath", "TERM", "NO_COLOR", "FORCE_COLOR", "CURSOR_AGENT", "GIT_CONFIG_COUNT" })
                if (!InRegistry(Name)) Check(!Target!.ContainsKey(Name), $"Launcher-only variable '{Name}' leaked into the user environment.");
        });
        this.Test("Environment plan removes launcher variables and restores registry values", () =>
        {
            var Current = new Hashtable(StringComparer.OrdinalIgnoreCase)
            {
                ["NoDefaultCurrentDirectoryInExePath"] = "1", ["TERM"] = "dumb", ["Path"] = @"C:\Agent\bin;C:\Windows",
                ["TEMP"] = @"C:\Owned", ["SystemRoot"] = @"C:\Windows", ["=C:"] = @"C:\Work"
            };
            var Target = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Path"] = @"C:\Windows", ["TEMP"] = @"C:\Users\Temp", ["SystemRoot"] = @"C:\Windows", ["OS"] = "Windows_NT"
            };
            var Plan = UserEnvironmentService.PlanChanges(Current, Target, ["TEMP"]);
            Check(Plan.TryGetValue("NoDefaultCurrentDirectoryInExePath", out var A) && A is null
                && Plan.TryGetValue("TERM", out var B) && B is null
                && Plan["Path"] == @"C:\Windows" && Plan["OS"] == "Windows_NT"
                && !Plan.ContainsKey("TEMP") && !Plan.ContainsKey("SystemRoot") && !Plan.ContainsKey("=C:") && Plan.Count == 4,
                "Unexpected environment plan: " + string.Join("; ", Plan.Select(Pair => Pair.Key + "=" + (Pair.Value ?? "<remove>"))));
        });
        this.Test("Batch files call sibling scripts under the restored user environment", () =>
        {
            var Directory = this.MakeDirectory("batch 环境");
            System.IO.File.WriteAllText(System.IO.Path.Combine(Directory, "helper.bat"), "@echo helper-ran\r\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(Directory, "run.bat"), "@call helper\r\n");
            string RunBatch(IReadOnlyDictionary<string, string> Environment)
            {
                var Start = new ProcessStartInfo(System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "cmd.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = Directory
                };
                Start.Environment.Clear();
                foreach (var (Name, Value) in Environment) Start.Environment[Name] = Value;
                Start.ArgumentList.Add("/d");
                Start.ArgumentList.Add("/c");
                Start.ArgumentList.Add("run.bat");
                using var Process = System.Diagnostics.Process.Start(Start)!;
                var Output = Process.StandardOutput.ReadToEnd() + Process.StandardError.ReadToEnd();
                Process.WaitForExit();
                return Output;
            }
            var User = UserEnvironmentService.ReadUserEnvironment()!;
            var Leaked = new Dictionary<string, string>(User, StringComparer.OrdinalIgnoreCase) { ["NoDefaultCurrentDirectoryInExePath"] = "1" };
            Check(!RunBatch(Leaked).Contains("helper-ran", StringComparison.Ordinal),
                "The fixture does not reproduce the NoDefaultCurrentDirectoryInExePath failure.");
            var Restored = new Dictionary<string, string>(Leaked, StringComparer.OrdinalIgnoreCase);
            foreach (var (Name, Value) in UserEnvironmentService.PlanChanges(new Hashtable(Leaked, StringComparer.OrdinalIgnoreCase), User, []))
                if (Value is null) Restored.Remove(Name); else Restored[Name] = Value;
            var Output = RunBatch(Restored);
            Check(Output.Contains("helper-ran", StringComparison.Ordinal), "The restored environment cannot run a sibling batch file: " + Output);
        });
    }

    private static bool InRegistry(string Name)
        => Registry.CurrentUser.OpenSubKey("Environment")?.GetValue(Name) is not null
            || Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment")?.GetValue(Name) is not null;
}
