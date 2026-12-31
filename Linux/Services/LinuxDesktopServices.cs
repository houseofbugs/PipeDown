using System.Diagnostics;
using System.Text;

namespace PipeDown.Services;

/// <summary>
/// Freedesktop / XDG Linux integration helpers:
/// - Wayland / X11 session detection
/// - ~/.config/autostart/pipedown.desktop management
/// - Native desktop notifications (notify-send)
/// - xdg-open for URLs &amp; local log files
/// - CLI clipboard fallbacks (wl-copy, xclip, xsel)
/// </summary>
public static class LinuxDesktopServices
{
    public static bool IsWaylandSession =>
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    public static bool HasX11Display =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));

    public static string SessionTypeLabel
    {
        get
        {
            if (IsWaylandSession) return HasX11Display ? "Wayland (XWayland available)" : "Wayland";
            if (HasX11Display) return "X11";
            return "Headless / TTY";
        }
    }

    public static string DesktopEnvironment =>
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")
        ?? Environment.GetEnvironmentVariable("DESKTOP_SESSION")
        ?? "Unknown";

    public static string AutostartDesktopFilePath
    {
        get
        {
            string? xdgCfg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(xdgCfg))
                xdgCfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(xdgCfg, "autostart", "pipedown.desktop");
        }
    }

    public static bool IsAutostartEnabled() => File.Exists(AutostartDesktopFilePath);

    public static bool SetAutostartEnabled(bool enabled)
    {
        try
        {
            string path = AutostartDesktopFilePath;
            if (!enabled)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return true;
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string execPath = File.Exists("/usr/bin/pipedown")
                ? "/usr/bin/pipedown"
                : (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PipeDown"));

            string desktop =
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=PipeDown\n" +
                "Comment=Local 48 kHz AI Voice Isolator and Room-Voice Blocker\n" +
                $"Exec=\"{execPath}\" --autostart\n" +
                "Icon=pipedown\n" +
                "Terminal=false\n" +
                "Categories=AudioVideo;Audio;\n" +
                "X-GNOME-Autostart-enabled=true\n";

            File.WriteAllText(path, desktop, new UTF8Encoding(false));
            LinuxDiagnosticLogger.Info($"Enabled Linux autostart at '{path}'.");
            return true;
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Warn($"Failed to update Linux autostart: {ex.Message}");
            return false;
        }
    }

    public static void ShowDesktopNotification(string title, string body, bool urgent = false)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("notify-send")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--app-name=PipeDown");
                psi.ArgumentList.Add("--icon=pipedown");
                psi.ArgumentList.Add("--expire-time=2200");
                if (urgent)
                {
                    psi.ArgumentList.Add("--urgency=normal");
                }
                psi.ArgumentList.Add(title);
                psi.ArgumentList.Add(body);

                using var proc = Process.Start(psi);
                proc?.WaitForExit(1500);
            }
            catch { }
        });
    }

    public static bool OpenUrlOrFile(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;

        try
        {
            var psi = new ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Warn($"xdg-open failed for '{target}': {ex.Message}");
            return false;
        }
    }

    public static bool TryCopyTextCliFallback(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        (string cmd, string[] args)[] candidates = IsWaylandSession
            ? [("wl-copy", []), ("xclip", ["-selection", "clipboard"]), ("xsel", ["--clipboard", "--input"])]
            : [("xclip", ["-selection", "clipboard"]), ("xsel", ["--clipboard", "--input"]), ("wl-copy", [])];

        foreach (var (cmd, args) in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo(cmd)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                foreach (string a in args) psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi);
                if (proc == null)
                    continue;
                proc.StandardInput.Write(text);
                proc.StandardInput.Close();
                if (proc.WaitForExit(1500) && proc.ExitCode == 0)
                    return true;
            }
            catch { }
        }

        return false;
    }
}
