using Microsoft.Win32;
using System.Diagnostics;
using System.IO;

namespace AudioTray;

internal static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsKeyPath = @"Software\AudioTray";
    private const string AppValueName = "AudioTray";
    private const string DisabledValueName = "StartupDisabled";

    /// <summary>Keep the current executable registered for this Windows user unless startup was explicitly disabled.</summary>
    public static void EnsureRegistered()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            // Remove shortcuts created by older installer versions so they cannot bypass the opt-out.
            var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            foreach (var legacyName in new[] { "AudioTray.lnk", "SpotifyTray.lnk" })
            {
                var legacyShortcut = Path.Combine(startupFolder, legacyName);
                if (File.Exists(legacyShortcut)) File.Delete(legacyShortcut);
            }

            using var settings = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: false);
            if (string.Equals(settings?.GetValue(DisabledValueName)?.ToString(), "1", StringComparison.Ordinal))
                return;

            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                return;

            using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            runKey.SetValue(AppValueName, $"\"{executablePath}\"", RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupRegistration] Could not configure Windows startup: {ex.Message}");
        }
    }
}
