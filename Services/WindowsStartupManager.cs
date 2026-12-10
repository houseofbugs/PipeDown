using System.IO;
using Microsoft.Win32;

namespace PipeDown.Services;

/// <summary>
/// Manages per-user Windows login autostart registration under HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public static class WindowsStartupManager
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "PipeDown";

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: false);
            string? val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true);
            if (key == null)
                return;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || exePath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                    exePath = Path.Combine(AppContext.BaseDirectory, "PipeDown.exe");

                if (File.Exists(exePath))
                {
                    key.SetValue(ValueName, $"\"{exePath}\" --autostart");
                }
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
