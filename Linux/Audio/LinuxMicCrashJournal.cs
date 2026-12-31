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
    public string? OwnerId { get; set; }
    public string? ServerIdentity { get; set; }
    public int? NullSinkModuleId { get; set; }
    public int? RemapSourceModuleId { get; set; }
    public int ProcessId { get; set; }
    public DateTime SwitchedAtUtc { get; set; }
}

public enum MicRestoreOutcome
{
    NoActionNeeded = 0,
    RestoredVerified = 1,
    UserSelectedDifferentSource = 2,
    PendingRecoveryRetained = 3
}

/// <summary>
/// Unified, verified crash-safe default microphone journal for Linux PipeWire / PulseAudio.
/// - Confirms journal write to disk BEFORE switching default source
/// - Uses one verified restoration routine across startup recovery, normal exit, and emergency cleanup
/// - Never overwrites a later manual user default mic selection
/// - Never falls back blindly to an unrelated physical microphone after a crash
/// - Retains the journal and flags PendingRecovery whenever readback verification cannot confirm restoration
/// </summary>
public static class LinuxMicCrashJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object SyncLock = new();

    public static bool HasPendingRecovery => ReadJournalSafe() is { UncleanSwitchActive: true };

    public static bool TryWriteJournalAtomic(LinuxMicStateRecord record, string? overridePath = null)
    {
        lock (SyncLock)
        {
            try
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
                return true;
            }
            catch (Exception ex)
            {
                LinuxDiagnosticLogger.Error("Failed to atomically write microphone crash journal", ex);
                return false;
            }
        }
    }

    public static void WriteJournalAtomic(LinuxMicStateRecord record, string? overridePath = null)
    {
        if (!TryWriteJournalAtomic(record, overridePath))
            throw new IOException("Unable to persist microphone crash journal.");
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

        if (string.IsNullOrWhiteSpace(realSourceId) || LinuxAudioDeviceManager.IsVirtualDeviceName(realSourceId))
        {
            LinuxDiagnosticLogger.Warn("Refusing to switch default mic because no non-virtual original source could be recorded.");
            return false;
        }

        string? realMicName = existing?.OriginalPhysicalMicName ?? fallbackPhysicalName;

        bool journaled = TryWriteJournalAtomic(new LinuxMicStateRecord
        {
            UncleanSwitchActive = true,
            OriginalDefaultSourceId = realSourceId,
            OriginalPhysicalMicName = realMicName,
            SwitchedVirtualSourceId = virtualSourceId,
            OwnerId = handle?.OwnerId,
            ServerIdentity = handle?.ServerIdentity,
            NullSinkModuleId = handle?.NullSinkModuleId,
            RemapSourceModuleId = handle?.RemapSourceModuleId,
            ProcessId = Environment.ProcessId,
            SwitchedAtUtc = DateTime.UtcNow
        });

        if (!journaled)
            return false;

        if (!LinuxAudioDeviceManager.SetDefaultSource(virtualSourceId))
        {
            ClearJournal();
            return false;
        }

        // Verify readback actually switched to our virtual source
        string? verifiedNow = LinuxAudioDeviceManager.GetDefaultSourceName();
        if (!string.Equals(verifiedNow, virtualSourceId, StringComparison.Ordinal))
        {
            LinuxDiagnosticLogger.Warn($"Default source switch to '{virtualSourceId}' did not verify (current='{verifiedNow ?? "(none)"}'); clearing journal.");
            ClearJournal();
            return false;
        }

        LinuxDiagnosticLogger.Info($"Switched Linux default source to '{virtualSourceId}' (journaled real mic='{realSourceId}').");
        return true;
    }

    /// <summary>
    /// Single unified, readback-verified restoration routine used by both normal/emergency exit AND startup recovery.
    /// </summary>
    public static MicRestoreOutcome RestoreVerifiedDefaultSource(
        string? fallbackRealMicId,
        out string? restoredSourceId,
        string? overridePath = null)
    {
        restoredSourceId = null;

        var journal = ReadJournalSafe(overridePath);
        if (journal?.UncleanSwitchActive != true || string.IsNullOrWhiteSpace(journal.SwitchedVirtualSourceId))
            return MicRestoreOutcome.NoActionNeeded;

        string? currentDef = LinuxAudioDeviceManager.GetDefaultSourceName();
        if (string.IsNullOrWhiteSpace(currentDef))
        {
            LinuxDiagnosticLogger.Warn("Current default source could not be queried; retaining crash journal for later recovery.");
            return MicRestoreOutcome.PendingRecoveryRetained;
        }

        // If the user or desktop switched away from PipeDown's virtual mic, respect their choice!
        if (!string.Equals(currentDef, journal.SwitchedVirtualSourceId, StringComparison.Ordinal))
        {
            LinuxDiagnosticLogger.Info($"Default source is already '{currentDef}' (not '{journal.SwitchedVirtualSourceId}'); respecting user selection and clearing journal.");
            ClearJournal(overridePath);
            return MicRestoreOutcome.UserSelectedDifferentSource;
        }

        string? targetRestore = journal.OriginalDefaultSourceId;
        if (string.IsNullOrWhiteSpace(targetRestore) || LinuxAudioDeviceManager.IsVirtualDeviceName(targetRestore))
            targetRestore = fallbackRealMicId;

        if (string.IsNullOrWhiteSpace(targetRestore) || LinuxAudioDeviceManager.IsVirtualDeviceName(targetRestore))
        {
            LinuxDiagnosticLogger.Warn("No valid non-virtual original source recorded; retaining crash journal rather than picking an unrelated mic.");
            return MicRestoreOutcome.PendingRecoveryRetained;
        }

        if (!LinuxAudioDeviceManager.SetDefaultSource(targetRestore))
        {
            LinuxDiagnosticLogger.Warn($"Failed to restore default source to '{targetRestore}'; retaining crash journal.");
            return MicRestoreOutcome.PendingRecoveryRetained;
        }

        string? verifiedAfter = LinuxAudioDeviceManager.GetDefaultSourceName();
        if (!string.Equals(verifiedAfter, targetRestore, StringComparison.Ordinal))
        {
            LinuxDiagnosticLogger.Warn($"Default source readback mismatch after restore (expected='{targetRestore}', actual='{verifiedAfter ?? "(none)"}'); retaining journal.");
            return MicRestoreOutcome.PendingRecoveryRetained;
        }

        ClearJournal(overridePath);
        restoredSourceId = targetRestore;
        LinuxDiagnosticLogger.Info($"Verified restoration of Linux default microphone to '{targetRestore}'.");
        return MicRestoreOutcome.RestoredVerified;
    }

    public static void RestorePhysicalMicAndClearJournal(string? fallbackRealMicId)
    {
        _ = RestoreVerifiedDefaultSource(fallbackRealMicId, out _);
    }

    public static bool RecoverOnStartupIfStranded(
        string? fallbackRealMicId,
        out string? recoveredMicId,
        out string? summary)
    {
        recoveredMicId = null;
        summary = null;

        var journal = ReadJournalSafe();
        if (journal == null)
        {
            LinuxAudioDeviceManager.CleanupOrphanedPipeDownModules();
            return false;
        }

        var outcome = RestoreVerifiedDefaultSource(fallbackRealMicId, out string? restoredId);
        if (outcome == MicRestoreOutcome.RestoredVerified)
        {
            LinuxAudioDeviceManager.CleanupOrphanedPipeDownModules(expectedOwnerId: journal.OwnerId);
            recoveredMicId = restoredId;
            summary = "Recovered your physical microphone after an unexpected previous exit.";
            return true;
        }

        if (outcome == MicRestoreOutcome.UserSelectedDifferentSource)
        {
            LinuxAudioDeviceManager.CleanupOrphanedPipeDownModules(expectedOwnerId: journal.OwnerId);
            return false;
        }

        if (outcome == MicRestoreOutcome.PendingRecoveryRetained)
        {
            // Do NOT destroy the only working virtual route mid-recovery if restoration failed!
            summary = "Previous microphone could not be restored yet (still unplugged or unavailable). Select your mic in Settings -> Devices.";
            return true;
        }

        return false;
    }
}
