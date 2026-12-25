using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using PipeDown.Audio;
using PipeDown.Dsp;

namespace PipeDown.Services;

/// <summary>
/// 100% local, zero-audio rolling diagnostic logger (%LOCALAPPDATA%\PipeDown\pipedown.log)
/// with PII-scrubbed report formatting and pre-filled GitHub Issue URL generation.
/// </summary>
public static class DiagnosticLogger
{
    public const int MaxLogBytes = 512 * 1024; // 512 KB active + 512 KB .old backup
    public const string NewIssueBaseUrl = "https://github.com/houseofbugs/PipeDown/issues/new";

    private static readonly object SyncLock = new();
    private static readonly Regex UsersPathRegex = new(
        @"(?i)([a-z]:[\\/]Users[\\/])[^\\/\r\n""']+",
        RegexOptions.Compiled);

    public static string LogFilePath => Path.Combine(AppStorage.GetAppDataDirectory(), "pipedown.log");
    public static string OldLogFilePath => Path.Combine(AppStorage.GetAppDataDirectory(), "pipedown.old.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null)
    {
        string full = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", full);
    }

    private static void Write(string level, string message)
    {
        try
        {
            WriteToPath(LogFilePath, OldLogFilePath, MaxLogBytes, level, message);
        }
        catch { }
    }

    internal static void WriteToPath(string logPath, string oldLogPath, int maxBytes, string level, string message)
    {
        string safeMsg = (message ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {safeMsg}{Environment.NewLine}";

        lock (SyncLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var info = new FileInfo(logPath);
                if (info.Exists && info.Length >= maxBytes)
                {
                    try { File.Move(logPath, oldLogPath, overwrite: true); } catch { }
                }

                File.AppendAllText(logPath, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch { }
        }
    }

    public static string[] ReadTailLines(int maxLines = 90, string? overrideLogPath = null)
    {
        try
        {
            string path = overrideLogPath ?? LogFilePath;
            if (!File.Exists(path))
                return [];

            string[] lines;
            lock (SyncLock)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var list = new List<string>();
                while (sr.ReadLine() is { } l)
                    list.Add(l);
                lines = list.ToArray();
            }

            if (lines.Length <= maxLines)
                return lines;

            return lines[(lines.Length - maxLines)..];
        }
        catch
        {
            return [];
        }
    }

    public static string ScrubPii(string input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        string output = UsersPathRegex.Replace(input, "$1<User>");

        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 2)
        {
            output = Regex.Replace(output, Regex.Escape(user), "<User>", RegexOptions.IgnoreCase);
        }

        string machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) && machine.Length >= 2)
        {
            output = Regex.Replace(output, Regex.Escape(machine), "<PC>", RegexOptions.IgnoreCase);
        }

        return output;
    }

    public static string BuildDiagnosticReport(
        AudioEngine engine,
        FilterSettings settings,
        IReadOnlyList<AudioDeviceInfo> captures,
        IReadOnlyList<AudioDeviceInfo> renders,
        int maxLogLines = 90)
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 3, 0, 0);
        var uptime = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64));
        var journal = CoreAudioCrashJournal.ReadJournalSafe();

        string defCapComm = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications) ?? "(none)";
        string defCapConsole = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eConsole) ?? "(none)";
        string defRenConsole = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eConsole) ?? "(none)";
        string defRenComm = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, ERole.eCommunications) ?? "(none)";

        var sb = new StringBuilder(4096);
        sb.AppendLine("### PipeDown Diagnostic Report");
        sb.AppendLine($"- **Version:** `v{ver.Major}.{ver.Minor}.{ver.Build}`");
        sb.AppendLine($"- **OS:** `{Environment.OSVersion}` (64-bit: {Environment.Is64BitOperatingSystem})");
        sb.AppendLine($"- **System Uptime:** `{uptime.Days}d {uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s`");
        sb.AppendLine($"- **CPU / SIMD:** `{Environment.ProcessorCount}` threads · `{SimdDsp.SimdCapabilityLabel}`");
        sb.AppendLine($"- **Engine:** Running=`{engine.IsRunning}`, WaitingForMic=`{engine.IsMicDisconnectedWaiting}`, PrivacyBlocked=`{engine.IsMicPrivacyBlocked}`, Error=`{engine.ActiveError ?? "none"}`");
        sb.AppendLine($"- **Models:** TSE=`{engine.Processor.TseEngine.IsModelLoaded}` (Enrolled=`{engine.Processor.TseEngine.IsEnrolled}`), DFN3=`{engine.Processor.DeepFilterNet.IsNativeLoaded}`, CAM++=`{engine.Processor.CamEncoder.IsLoaded}`, RNNoise=`{engine.Processor.RnNoise.IsNativeLoaded}`");
        sb.AppendLine($"- **Settings:** FilterEnabled=`{settings.FilterEnabled}`, Preset=`{settings.ActivePreset}`, Hybrid48k=`{settings.Hybrid48kStudioMode}`, AutoSwitchWindowsMic=`{settings.AutoSwitchWindowsMic}`, StartWithWindows=`{settings.StartWithWindows}`, GamingBuffer=`{settings.GamingBufferMode}`");
        sb.AppendLine($"- **Saved Mic:** Name=`{settings.PreferredInputDeviceName ?? "(none)"}`, Id=`{settings.PreferredInputDeviceId ?? "(none)"}`");
        sb.AppendLine($"- **Saved Virtual Out Id:** `{settings.PreferredOutputDeviceId ?? "(none)"}`");
        sb.AppendLine($"- **Crash Journal (`last_mic_state.json`):** Exists=`{journal != null}`, UncleanSwitchActive=`{journal?.UncleanSwitchActive ?? false}`");
        sb.AppendLine($"- **Windows Defaults:** CapComm=`{defCapComm}`, CapConsole=`{defCapConsole}`, RenConsole=`{defRenConsole}`, RenComm=`{defRenComm}`");
        sb.AppendLine();

        sb.AppendLine($"**Capture Devices ({captures.Count}):**");
        foreach (var d in captures)
            sb.AppendLine($"- {(d.IsDefault ? "[Default] " : "")}{(d.IsVirtualCable ? "[Virtual] " : "")}{d.Name} (`{d.Id}`)");
        sb.AppendLine();

        sb.AppendLine($"**Render Devices ({renders.Count}):**");
        foreach (var d in renders)
            sb.AppendLine($"- {(d.IsDefault ? "[Default] " : "")}{(d.IsVirtualCable ? "[Virtual] " : "")}{d.Name} (`{d.Id}`)");
        sb.AppendLine();

        var tail = ReadTailLines(maxLogLines);
        sb.AppendLine($"**Recent Log (`pipedown.log`, last {tail.Length} lines):**");
        sb.AppendLine("```text");
        if (tail.Length == 0)
        {
            sb.AppendLine("(no log entries recorded yet)");
        }
        else
        {
            foreach (string line in tail)
                sb.AppendLine(line);
        }
        sb.AppendLine("```");

        return ScrubPii(sb.ToString());
    }

    public static string BuildPreFilledGitHubIssueUrl(
        string scrubbedReport,
        string shortSummaryTitle = "Startup / Audio Diagnostic Report",
        bool copiedToClipboard = true)
    {
        const int maxBodyChars = 2800;
        string body = scrubbedReport ?? "";
        if (body.Length > maxBodyChars)
        {
            string truncNote = copiedToClipboard
                ? "\n...\n*(Full log copied to your clipboard — paste below if truncated)*\n```"
                : "\n...\n*(Clipboard was busy — open Settings -> System -> View Log to paste the full log below)*\n```";
            body = body[..maxBodyChars] + truncNote;
        }
        else if (copiedToClipboard)
        {
            body += "\n*(Full report was also copied to your clipboard.)*";
        }

        string title = $"[Bug]: {shortSummaryTitle}";
        string url = $"{NewIssueBaseUrl}?labels=bug&title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        return url;
    }
}
