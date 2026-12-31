using System.Text;
using System.Text.Json;
using PipeDown.Services;

namespace PipeDown.Audio;

public sealed class LinuxMicStateRecord
{
    public bool UncleanSwitchActive { get; set; }
    public string? OriginalDefaultSourceId { get; set; }
    public string? OriginalPhysicalMicName { get; set; }
    public string? SwitchedVirtualSourceId { get; set; }
    public int? NullSinkModuleId { get; set; }
    public int? RemapSourceModuleId { get; set; }
    public int ProcessId { get; set; }
    public DateTime SwitchedAtUtc { get; set; }
}

/// <summary>
/// Crash-safe default microphone journal for Linux PipeWire / PulseAudio.
/// Atomically persists the user's real default microphone before switching default source to
/// PipeDown Microphone, and restores it cleanly on normal exit, SIGTERM/SIGINT, or next startup
/// if a previous process crashed unexpectedly.
/// </summary>
public static class LinuxMicCrashJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object SyncLock = new();

    public static void WriteJournalAtomic(LinuxMicStateRecord record, string? overridePath = null)
    {
        lock (SyncLock)
        {
            string path = overridePath ?? AppStorage.LastMicStatePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(record, JsonOptions);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                sw.Write(json);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
    }

    public static LinuxMicStateRecord? ReadJournalSafe(string? overridePath = null)
    {
        lock (SyncLock)
        {
            try
            {
                string path = overridePath ?? AppStorage.LastMicStatePath;
                if (!File.Exists(path))
                    return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<LinuxMicStateRecord>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public static void ClearJournal(string? overridePath = null)
    {
        lock (SyncLock)
        {
            try
            {
                string path = overridePath ?? AppStorage.LastMicStatePath;
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    public static bool SwitchDefaultToVirtualMicAndJournal(
        string virtualSourceId,
        VirtualMicHandle? handle,
        string? fallbackPhysicalSourceId,
        string? fallbackPhysicalName)
    {
        if (string.IsNullOrWhiteSpace(virtualSourceId))
            return false;

        string? currentDef = LinuxAudioDeviceManager.GetDefaultSourceName();
        var existing = ReadJournalSafe();

        string? realSourceId = !string.IsNullOrWhiteSpace(currentDef) && !LinuxAudioDeviceManager.IsVirtualDeviceName(currentDef)
            ? currentDef
            : (existing?.OriginalDefaultSourceId ?? fallbackPhysicalSourceId);

        string? realMicName = existing?.OriginalPhysicalMicName ?? fallbackPhysicalName;

        WriteJournalAtomic(new LinuxMicStateRecord
        {
            UncleanSwitchActive = true,
            OriginalDefaultSourceId = realSourceId,
            OriginalPhysicalMicName = realMicName,
            SwitchedVirtualSourceId = virtualSourceId,
            NullSinkModuleId = handle?.NullSinkModuleId,
            RemapSourceModuleId = handle?.RemapSourceModuleId,
            ProcessId = Environment.ProcessId,
            SwitchedAtUtc = DateTime.UtcNow
        });

        bool switched = LinuxAudioDeviceManager.SetDefaultSource(virtualSourceId);
        if (!switched)
        {
            ClearJournal();
            return false;
        }

        LinuxDiagnosticLogger.Info($"Switched Linux default source to '{virtualSourceId}' (journaled real mic='{realSourceId ?? "(none)"}').");
        return true;
    }

    public static void RestorePhysicalMicAndClearJournal(string? fallbackRealMicId)
    {
        var journal = ReadJournalSafe();
        string? targetRestore = journal?.OriginalDefaultSourceId;
        if (string.IsNullOrWhiteSpace(targetRestore) || LinuxAudioDeviceManager.IsVirtualDeviceName(targetRestore))
            targetRestore = fallbackRealMicId;

        string? currentDef = LinuxAudioDeviceManager.GetDefaultSourceName();
        bool needRestore = (journal?.UncleanSwitchActive ?? false) ||
                           LinuxAudioDeviceManager.IsVirtualDeviceName(currentDef);

        if (needRestore)
        {
            if (string.IsNullOrWhiteSpace(targetRestore) || LinuxAudioDeviceManager.IsVirtualDeviceName(targetRestore))
            {
                var physical = LinuxAudioDeviceManager.GetCaptureDevices()
                    .FirstOrDefault(d => !d.IsVirtualCable && !d.IsMonitor);
                targetRestore = physical?.Id;
            }

            if (!string.IsNullOrWhiteSpace(targetRestore))
            {
                LinuxAudioDeviceManager.SetDefaultSource(targetRestore);
                LinuxDiagnosticLogger.Info($"Restored Linux default microphone to '{targetRestore}'.");
            }
        }

        ClearJournal();
    }

    public static bool RecoverOnStartupIfStranded(
        string? fallbackRealMicId,
        out string? recoveredMicId,
        out string? summary)
    {
        recoveredMicId = null;
        summary = null;

        var journal = ReadJournalSafe();
        string? currentDef = LinuxAudioDeviceManager.GetDefaultSourceName();
        bool virtualStranded = LinuxAudioDeviceManager.IsVirtualDeviceName(currentDef);

        if (journal == null && !virtualStranded)
        {
            LinuxAudioDeviceManager.CleanupOrphanedPipeDownModules();
            return false;
        }

        string? restoreId = journal?.OriginalDefaultSourceId;
        if (string.IsNullOrWhiteSpace(restoreId) || LinuxAudioDeviceManager.IsVirtualDeviceName(restoreId))
            restoreId = fallbackRealMicId;

        if (string.IsNullOrWhiteSpace(restoreId) || LinuxAudioDeviceManager.IsVirtualDeviceName(restoreId))
        {
            var firstPhysical = LinuxAudioDeviceManager.GetCaptureDevices()
                .FirstOrDefault(d => !d.IsVirtualCable && !d.IsMonitor);
            restoreId = firstPhysical?.Id;
        }

        if (!string.IsNullOrWhiteSpace(restoreId))
        {
            LinuxAudioDeviceManager.SetDefaultSource(restoreId);
            recoveredMicId = restoreId;
        }

        LinuxAudioDeviceManager.CleanupOrphanedPipeDownModules();
        ClearJournal();

        summary = "Recovered your physical microphone after an unexpected previous exit.";
        LinuxDiagnosticLogger.Warn($"Startup crash recovery executed: restored='{recoveredMicId ?? "(none)"}', previousDef='{currentDef ?? "(none)"}'.");
        return true;
    }
}
