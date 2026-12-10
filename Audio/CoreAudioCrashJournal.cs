using System.IO;
using System.Text.Json;
using PipeDown.Services;

namespace PipeDown.Audio;

public sealed class LastMicStateRecord
{
    public bool UncleanSwitchActive { get; set; }
    public string? OriginalConsoleCaptureId { get; set; }
    public string? OriginalMultimediaCaptureId { get; set; }
    public string? OriginalCommunicationsCaptureId { get; set; }
    public string? OriginalPhysicalMicName { get; set; }
    public string? OriginalRenderDeviceId { get; set; }
    public string? SwitchedVirtualCaptureId { get; set; }
    public int ProcessId { get; set; }
    public DateTime SwitchedAtUtc { get; set; }
}

/// <summary>
/// Phase 3 Fail-Safe CoreAudio Journal:
/// - Persists %LOCALAPPDATA%\PipeDown\last_mic_state.json atomically BEFORE switching Windows default recording device to CABLE Output.
/// - Restores the physical microphone immediately on clean exit, unhandled exception, or process termination, then clears the journal.
/// - Automatically detects and recovers stranded CABLE Output states on startup after crashes, Task Manager kills, or power loss.
/// </summary>
public static class CoreAudioCrashJournal
{
    private static readonly object SyncLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static LastMicStateRecord? _activeRecordInMemory;

    public static LastMicStateRecord? ReadJournalSafe(string? overridePath = null)
    {
        try
        {
            string path = overridePath ?? AppStorage.LastMicStatePath;
            if (!File.Exists(path))
                return null;

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<LastMicStateRecord>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void WriteJournalAtomic(LastMicStateRecord record, string? overridePath = null)
    {
        string path = overridePath ?? AppStorage.LastMicStatePath;
        string json = JsonSerializer.Serialize(record, JsonOpts);
        AppStorage.WriteTextAtomic(path, json);
    }

    public static void ClearJournal(string? overridePath = null)
    {
        lock (SyncLock)
        {
            _activeRecordInMemory = null;
            AppStorage.DeleteFileSafe(overridePath ?? AppStorage.LastMicStatePath);
        }
    }

    /// <summary>
    /// Runs at process startup BEFORE MainWindow touches audio routing.
    /// Recovers the physical microphone if last_mic_state.json exists OR if Windows is currently stranded on a virtual cable endpoint.
    /// </summary>
    public static bool RecoverOnStartupIfStranded(
        string? savedPreferredPhysicalMicId,
        out string? recoveredMicId,
        out string? recoverySummary)
    {
        recoveredMicId = null;
        recoverySummary = null;

        lock (SyncLock)
        {
            try
            {
                var captures = AudioDeviceManager.GetCaptureDevices();
                var renders = AudioDeviceManager.GetRenderDevices();
                var journal = ReadJournalSafe();

                string? curCommId = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications);
                string? curConsoleId = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eConsole);

                bool commStuckOnVirtual = !string.IsNullOrEmpty(curCommId) &&
                                          captures.Any(d => string.Equals(d.Id, curCommId, StringComparison.OrdinalIgnoreCase) && d.IsVirtualCable);
                bool consoleStuckOnVirtual = !string.IsNullOrEmpty(curConsoleId) &&
                                             captures.Any(d => string.Equals(d.Id, curConsoleId, StringComparison.OrdinalIgnoreCase) && d.IsVirtualCable);

                bool journalIndicatesCrash = journal is { UncleanSwitchActive: true };

                if (!journalIndicatesCrash && !commStuckOnVirtual && !consoleStuckOnVirtual)
                {
                    if (journal != null)
                        ClearJournal();
                    return false;
                }

                // Resolve real physical microphone(s) to restore
                string? candidateId = FirstValidPhysicalMicId(
                    captures,
                    journal?.OriginalCommunicationsCaptureId,
                    journal?.OriginalConsoleCaptureId,
                    savedPreferredPhysicalMicId);

                if (string.IsNullOrWhiteSpace(candidateId))
                {
                    ClearJournal();
                    return false;
                }

                string? consoleRestore = FirstValidPhysicalMicId(captures, journal?.OriginalConsoleCaptureId, candidateId) ?? candidateId;
                string? multiRestore = FirstValidPhysicalMicId(captures, journal?.OriginalMultimediaCaptureId, candidateId) ?? candidateId;
                string? commRestore = FirstValidPhysicalMicId(captures, journal?.OriginalCommunicationsCaptureId, candidateId) ?? candidateId;

                AudioDeviceManager.SetWindowsDefaultEndpointForRole(consoleRestore, ERole.eConsole);
                AudioDeviceManager.SetWindowsDefaultEndpointForRole(multiRestore, ERole.eMultimedia);
                AudioDeviceManager.SetWindowsDefaultEndpointForRole(commRestore, ERole.eCommunications);

                if (!string.IsNullOrWhiteSpace(journal?.OriginalRenderDeviceId) &&
                    renders.Any(r => string.Equals(r.Id, journal.OriginalRenderDeviceId, StringComparison.OrdinalIgnoreCase) && !r.IsVirtualCable))
                {
                    AudioDeviceManager.SetWindowsDefaultDevice(journal.OriginalRenderDeviceId);
                }

                ClearJournal();

                recoveredMicId = commRestore;
                string micName = captures.FirstOrDefault(d => string.Equals(d.Id, commRestore, StringComparison.OrdinalIgnoreCase))?.Name
                                 ?? journal?.OriginalPhysicalMicName
                                 ?? "Physical Microphone";
                recoverySummary = journalIndicatesCrash
                    ? $"Switched your Windows mic back to '{micName}' after PipeDown closed unexpectedly."
                    : $"Switched your Windows mic back to '{micName}'.";
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Atomically journals the current physical microphone IDs to last_mic_state.json BEFORE switching Windows default recording device to CABLE Output.
    /// </summary>
    public static bool SwitchWindowsToVirtualCableWithJournal(
        string? selectedPhysicalMicId,
        string? defaultHeadphonesId)
    {
        lock (SyncLock)
        {
            try
            {
                var captures = AudioDeviceManager.GetCaptureDevices();
                var cableOutMic = AudioDeviceManager.FindVirtualCableCaptureEndpoint(captures);
                if (cableOutMic == null)
                    return false;

                var bestPhysical = AudioDeviceManager.SelectBestInputMicrophone(captures, selectedPhysicalMicId);
                if (bestPhysical == null || bestPhysical.IsVirtualCable)
                    return false;

                // Preserve any already-captured physical IDs if we are already switched during this session
                var existing = _activeRecordInMemory ?? ReadJournalSafe();

                string consoleOrig = FirstValidPhysicalMicId(
                    captures,
                    existing?.OriginalConsoleCaptureId,
                    AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eConsole),
                    bestPhysical.Id) ?? bestPhysical.Id;

                string multiOrig = FirstValidPhysicalMicId(
                    captures,
                    existing?.OriginalMultimediaCaptureId,
                    AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eMultimedia),
                    bestPhysical.Id) ?? bestPhysical.Id;

                string commOrig = FirstValidPhysicalMicId(
                    captures,
                    existing?.OriginalCommunicationsCaptureId,
                    AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications),
                    bestPhysical.Id) ?? bestPhysical.Id;

                var record = new LastMicStateRecord
                {
                    UncleanSwitchActive = true,
                    OriginalConsoleCaptureId = consoleOrig,
                    OriginalMultimediaCaptureId = multiOrig,
                    OriginalCommunicationsCaptureId = commOrig,
                    OriginalPhysicalMicName = bestPhysical.Name,
                    OriginalRenderDeviceId = defaultHeadphonesId,
                    SwitchedVirtualCaptureId = cableOutMic.Id,
                    ProcessId = Environment.ProcessId,
                    SwitchedAtUtc = DateTime.UtcNow
                };

                // CRITICAL: Persist journal to disk BEFORE modifying CoreAudio default endpoints!
                WriteJournalAtomic(record);
                _activeRecordInMemory = record;

                if (!string.IsNullOrWhiteSpace(defaultHeadphonesId))
                    AudioDeviceManager.SetWindowsDefaultDevice(defaultHeadphonesId);

                bool switched = AudioDeviceManager.SetWindowsDefaultDevice(cableOutMic.Id);
                if (!switched)
                {
                    ClearJournal();
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Restores the physical microphone in Windows CoreAudio and deletes last_mic_state.json.
    /// Safe to invoke from UnhandledException, DispatcherUnhandledException, ProcessExit, or normal UI close.
    /// </summary>
    public static bool RestorePhysicalMicAndClearJournal(string? fallbackPhysicalMicId = null)
    {
        lock (SyncLock)
        {
            try
            {
                var record = _activeRecordInMemory ?? ReadJournalSafe();
                var captures = AudioDeviceManager.GetCaptureDevices();
                var renders = AudioDeviceManager.GetRenderDevices();

                if (!string.IsNullOrWhiteSpace(record?.OriginalRenderDeviceId) &&
                    renders.Any(r => string.Equals(r.Id, record.OriginalRenderDeviceId, StringComparison.OrdinalIgnoreCase) && !r.IsVirtualCable))
                {
                    AudioDeviceManager.SetWindowsDefaultDevice(record.OriginalRenderDeviceId);
                }
                else
                {
                    var realHp = AudioDeviceManager.GetDefaultHeadphones(renders);
                    if (realHp is { IsVirtualCable: false })
                        AudioDeviceManager.SetWindowsDefaultDevice(realHp.Id);
                }

                string? fallback = FirstValidPhysicalMicId(captures, fallbackPhysicalMicId);
                string? consoleId = FirstValidPhysicalMicId(captures, record?.OriginalConsoleCaptureId, fallback);
                string? multiId = FirstValidPhysicalMicId(captures, record?.OriginalMultimediaCaptureId, fallback);
                string? commId = FirstValidPhysicalMicId(captures, record?.OriginalCommunicationsCaptureId, fallback);

                bool restoredAny = false;
                if (!string.IsNullOrWhiteSpace(consoleId))
                    restoredAny |= AudioDeviceManager.SetWindowsDefaultEndpointForRole(consoleId, ERole.eConsole);
                if (!string.IsNullOrWhiteSpace(multiId))
                    restoredAny |= AudioDeviceManager.SetWindowsDefaultEndpointForRole(multiId, ERole.eMultimedia);
                if (!string.IsNullOrWhiteSpace(commId))
                    restoredAny |= AudioDeviceManager.SetWindowsDefaultEndpointForRole(commId, ERole.eCommunications);

                // Only clear journal if we restored a physical mic OR no virtual cable is currently default
                string? postComm = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications);
                bool stillStuckOnVirtual = !string.IsNullOrEmpty(postComm) &&
                                           captures.Any(d => string.Equals(d.Id, postComm, StringComparison.OrdinalIgnoreCase) && d.IsVirtualCable);

                if (restoredAny || !stillStuckOnVirtual)
                {
                    ClearJournal();
                }

                return restoredAny;
            }
            catch
            {
                return false;
            }
        }
    }

    private static string? FirstValidPhysicalMicId(IReadOnlyList<AudioDeviceInfo> captures, params string?[] candidates)
    {
        foreach (string? id in candidates)
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;

            var match = captures.FirstOrDefault(d =>
                string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase) && !d.IsVirtualCable);
            if (match != null)
                return match.Id;
        }

        return AudioDeviceManager.SelectBestInputMicrophone(captures, null)?.Id;
    }
}
