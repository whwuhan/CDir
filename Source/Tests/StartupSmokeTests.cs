using CDir.Services;
using CDir.Models;
using System.IO;
using Microsoft.Win32;

namespace CDir.UI;

public partial class ExplorerTab
{
    private async Task RunStartupSmokeChecksAsync(List<string> Passed)
    {
        void Check(bool Condition, string Name)
        {
            if (!Condition) throw new InvalidOperationException("Startup UI check failed: " + Name);
            Passed.Add(Name);
        }
        Check(StartupService.RegistryPath.StartsWith(@"Software\CDir\StartupTests\", StringComparison.Ordinal)
            && !StartupService.IsEnabled(), "Windows startup is initially unchecked in an isolated owned registry key");
        try
        {
            var SettingsFile = Path.Combine(AppMain.SmokeRoot!, "FreshStartupSettings.json");
            var Existing = Path.Combine(AppMain.SmokeRoot!, "ExistingStartupSettings.json");
            File.WriteAllText(Existing, "{}");
            StartupService.ApplyDefaultForNewProfile(Existing);
            Check(!StartupService.IsEnabled(), "An existing profile keeps its explicit startup choice");
            StartupService.ApplyDefaultForNewProfile(SettingsFile);
            Check(StartupService.IsEnabled() == DefaultSettings.Current.StartOnLogin,
                "A new profile adopts the bundled Windows sign-in preference");
            StartupService.SetEnabled(false);
            StartupService.ApplyDefaultForNewProfile(SettingsFile);
            Check(!StartupService.IsEnabled(), "An explicit opt-out survives another startup before the first settings save");
            await this.RunPreferencesSmokeChecksAsync(Passed, InspectShortcuts: Dialog =>
            {
                Dialog.Categories.SelectedItem = Dialog.GeneralCategory;
                Check(Dialog.StartOnLoginCheck.IsVisible && Dialog.StartOnLoginCheck.IsChecked == false,
                    "General initially shows an unchecked Windows startup checkbox");
                Dialog.StartOnLoginCheck.IsChecked = true;
                using var Key = Registry.CurrentUser.OpenSubKey(StartupService.RegistryPath);
                Check(StartupService.IsEnabled() && Key?.GetValue(StartupService.ValueName) as string == StartupService.Command
                    && StartupService.Command.StartsWith('"') && StartupService.Command.EndsWith('"'),
                    "Checking startup immediately registers the quoted current executable without launching it");
                return Task.CompletedTask;
            });
            await this.RunPreferencesSmokeChecksAsync(Passed, InspectShortcuts: Dialog =>
            {
                Check(Dialog.StartOnLoginCheck.IsChecked == true, "Reopening Preferences reads the enabled Windows registration");
                Dialog.StartOnLoginCheck.IsChecked = false;
                using var Key = Registry.CurrentUser.OpenSubKey(StartupService.RegistryPath);
                Check(!StartupService.IsEnabled() && Key?.GetValue(StartupService.ValueName) is null,
                    "Unchecking startup immediately removes its registration");
                return Task.CompletedTask;
            });
            using var Owned = Registry.CurrentUser.OpenSubKey(StartupService.RegistryPath);
            Check(Equals(Owned?.GetValue("TestOwner"), AppMain.SmokeRoot),
                "Startup UI checks use only the registry key owned by this run");
        }
        finally { StartupService.SetEnabled(false); }
    }
}
