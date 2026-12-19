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
                string? curMultiId = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eMultimedia);

                bool commStuckOnVirtual = IsVirtualEndpoint(captures, curCommId);
                bool consoleStuckOnVirtual = IsVirtualEndpoint(captures, curConsoleId);
                bool multiStuckOnVirtual = IsVirtualEndpoint(captures, curMultiId);
                bool renderStuckOnVirtual = RepairPlaybackRolesOnlyIfStuckOnVirtual(renders, journal?.OriginalRenderDeviceId);

                bool journalIndicatesCrash = journal is { UncleanSwitchActive: true };

                if (!journalIndicatesCrash && !commStuckOnVirtual && !consoleStuckOnVirtual && !multiStuckOnVirtual)
                {
                    if (journal != null)
                        ClearJournal();
                    if (renderStuckOnVirtual)
                        DiagnosticLogger.Info("Startup recovery repaired Windows playback role stuck on virtual audio sink.");
                    return renderStuckOnVirtual;
                }

                // Resolve real physical microphone(s) to restore
                string? candidateId = FirstValidPhysicalMicId(
                    captures,
                    journal?.OriginalCommunicationsCaptureId,
                    journal?.OriginalConsoleCaptureId,
                    savedPreferredPhysicalMicId);

                if (string.IsNullOrWhiteSpace(candidateId))
                {
                    DiagnosticLogger.Warn($"Startup recovery saw stranded mic (journal={journalIndicatesCrash}, commVirtual={commStuckOnVirtual}, consoleVirtual={consoleStuckOnVirtual}, multiVirtual={multiStuckOnVirtual}) but no physical mic was active yet.");
                    ClearJournal();
                    return renderStuckOnVirtual;
                }

                string? consoleRestore = FirstValidPhysicalMicId(captures, journal?.OriginalConsoleCaptureId, candidateId) ?? candidateId;
                string? multiRestore = FirstValidPhysicalMicId(captures, journal?.OriginalMultimediaCaptureId, candidateId) ?? candidateId;
                string? commRestore = FirstValidPhysicalMicId(captures, journal?.OriginalCommunicationsCaptureId, candidateId) ?? candidateId;

                AudioDeviceManager.SetWindowsDefaultEndpointForRole(consoleRestore, ERole.eConsole);
                AudioDeviceManager.SetWindowsDefaultEndpointForRole(multiRestore, ERole.eMultimedia);
                AudioDeviceManager.SetWindowsDefaultEndpointForRole(commRestore, ERole.eCommunications);

                ClearJournal();

                recoveredMicId = commRestore;
                string micName = captures.FirstOrDefault(d => string.Equals(d.Id, commRestore, StringComparison.OrdinalIgnoreCase))?.Name
                                 ?? journal?.OriginalPhysicalMicName
                                 ?? "Physical Microphone";
                recoverySummary = journalIndicatesCrash
                    ? $"Switched your Windows mic back to '{micName}' after PipeDown closed unexpectedly."
                    : $"Switched your Windows mic back to '{micName}'.";
                DiagnosticLogger.Info($"Startup recovery restored physical mic '{micName}' (journalCrash={journalIndicatesCrash}, renderRepaired={renderStuckOnVirtual}).");
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("Startup CoreAudio recovery failed", ex);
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
                {
                    DiagnosticLogger.Warn("SwitchWindowsToVirtualCableWithJournal skipped: virtual cable capture endpoint not found.");
                    return false;
                }

                // Never hijack or journal an unrelated webcam/fallback mic while waiting for the user's saved microphone
                if (!string.IsNullOrWhiteSpace(selectedPhysicalMicId) &&
                    !captures.Any(d => !d.IsVirtualCable && string.Equals(d.Id, selectedPhysicalMicId, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                var bestPhysical = AudioDeviceManager.SelectBestInputMicrophone(captures, selectedPhysicalMicId);
                if (bestPhysical == null || bestPhysical.IsVirtualCable)
                {
                    DiagnosticLogger.Warn("SwitchWindowsToVirtualCableWithJournal skipped: no physical microphone active yet.");
                    return false;
                }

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

                // Never overwrite user's normal Speakers/Headset playback split — only repair if stuck on PipeDown Internal Audio
                var renders = AudioDeviceManager.GetRenderDevices();
                RepairPlaybackRolesOnlyIfStuckOnVirtual(renders, defaultHeadphonesId);

                bool switched = AudioDeviceManager.SetWindowsDefaultDevice(cableOutMic.Id);
                if (!switched)
                {
                    DiagnosticLogger.Warn($"Failed to switch Windows default recording device to '{cableOutMic.Name}' ({cableOutMic.Id}).");
                    ClearJournal();
                    return false;
                }

                DiagnosticLogger.Info($"Switched Windows default mic to '{cableOutMic.Name}' (origPhysical='{bestPhysical.Name}').");
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("SwitchWindowsToVirtualCableWithJournal failed", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Restores the physical microphone in Windows CoreAudio and deletes last_mic_state.json.
    /// Never overwrites normal physical playback devices (preserving split Speakers + Headset Chat setups),
    /// and leaves Windows microphone defaults untouched on exit if automatic Windows mic switching was OFF.
    /// </summary>
    public static bool RestorePhysicalMicAndClearJournal(string? fallbackPhysicalMicId = null, bool forceManualRestore = false)
    {
        lock (SyncLock)
        {
            try
            {
                var record = _activeRecordInMemory ?? ReadJournalSafe();
                var captures = AudioDeviceManager.GetCaptureDevices();
                var renders = AudioDeviceManager.GetRenderDevices();

                // Only repair playback roles if one was accidentally set to PipeDown Internal Audio (CABLE Input)
                RepairPlaybackRolesOnlyIfStuckOnVirtual(renders, record?.OriginalRenderDeviceId);

                string? curConsole = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eConsole);
                string? curMulti = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eMultimedia);
                string? curComm = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications);
                bool anyCapOnVirtual = IsVirtualEndpoint(captures, curConsole) ||
                                       IsVirtualEndpoint(captures, curMulti) ||
                                       IsVirtualEndpoint(captures, curComm);
                bool hasActiveJournal = record is { UncleanSwitchActive: true };

                if (!forceManualRestore && !hasActiveJournal && !anyCapOnVirtual)
                {
                    if (record != null)
                        ClearJournal();
                    return false;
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
                bool stillStuckOnVirtual = IsVirtualEndpoint(captures, postComm);

                if (restoredAny || !stillStuckOnVirtual)
                {
                    ClearJournal();
                }

                if (restoredAny)
                    DiagnosticLogger.Info($"Restored physical mic defaults (console='{consoleId}', comm='{commId}', manual={forceManualRestore}).");

                return restoredAny;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("RestorePhysicalMicAndClearJournal failed", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Restores individual Windows playback roles ONLY if a role was hijacked by a virtual cable endpoint
    /// (e.g. during VB-Cable driver installation), preserving split Speakers + Headset Chat role setups.
    /// </summary>
    public static bool RestorePlaybackRolesIfHijackedByVirtual(
        string? origConsoleId,
        string? origMultimediaId,
        string? origCommunicationsId,
        string? fallbackRenderId)
    {
        lock (SyncLock)
        {
            try
            {
                var renders = AudioDeviceManager.GetRenderDevices();
                string? fallback = (!string.IsNullOrWhiteSpace(fallbackRenderId) &&
                                    renders.Any(r => string.Equals(r.Id, fallbackRenderId, StringComparison.OrdinalIgnoreCase) && !r.IsVirtualCable))
                    ? fallbackRenderId
                    : AudioDeviceManager.GetDefaultHeadphones(renders)?.Id;

                if (!string.IsNullOrWhiteSpace(fallback) && IsVirtualEndpoint(renders, fallback))
                    fallback = null;

                string? ResolveValid(string? preferred) =>
                    !string.IsNullOrWhiteSpace(preferred) &&
                    renders.Any(r => string.Equals(r.Id, preferred, StringComparison.OrdinalIgnoreCase) && !r.IsVirtualCable)
                        ? preferred
                        : fallback;

                (ERole Role, string? Target)[] checks =
                [
                    (ERole.eConsole, ResolveValid(origConsoleId)),
                    (ERole.eMultimedia, ResolveValid(origMultimediaId)),
                    (ERole.eCommunications, ResolveValid(origCommunicationsId))
                ];

                bool repaired = false;
                foreach (var (role, targetId) in checks)
                {
                    if (string.IsNullOrWhiteSpace(targetId))
                        continue;

                    string? curId = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, role);
                    if (IsVirtualEndpoint(renders, curId))
                    {
                        repaired |= AudioDeviceManager.SetWindowsDefaultEndpointForRole(targetId, role);
                    }
                }

                return repaired;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.Error("RestorePlaybackRolesIfHijackedByVirtual failed", ex);
                return false;
            }
        }
    }

    private static bool IsVirtualEndpoint(IReadOnlyList<AudioDeviceInfo> devices, string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return false;
        return devices.Any(d => string.Equals(d.Id, endpointId, StringComparison.OrdinalIgnoreCase) && d.IsVirtualCable);
    }

    /// <summary>
    /// Repairs individual Windows playback roles ONLY if a role is currently pointing to a virtual cable sink
    /// (e.g. "PipeDown Internal Audio" / "CABLE Input"), leaving normal physical Speakers + Headset role splits untouched.
    /// </summary>
    private static bool RepairPlaybackRolesOnlyIfStuckOnVirtual(IReadOnlyList<AudioDeviceInfo> renders, string? preferredRenderId)
    {
        string? targetRenderId = null;
        if (!string.IsNullOrWhiteSpace(preferredRenderId) &&
            renders.Any(r => string.Equals(r.Id, preferredRenderId, StringComparison.OrdinalIgnoreCase) && !r.IsVirtualCable))
        {
            targetRenderId = preferredRenderId;
        }
        else
        {
            var realHp = AudioDeviceManager.GetDefaultHeadphones(renders);
            if (realHp is { IsVirtualCable: false })
                targetRenderId = realHp.Id;
        }

        if (string.IsNullOrWhiteSpace(targetRenderId))
            return false;

        bool repaired = false;
        ERole[] roles = [ERole.eConsole, ERole.eMultimedia, ERole.eCommunications];
        foreach (ERole role in roles)
        {
            string? curRenderId = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eRender, role);
            if (IsVirtualEndpoint(renders, curRenderId))
            {
                repaired |= AudioDeviceManager.SetWindowsDefaultEndpointForRole(targetRenderId, role);
            }
        }

        return repaired;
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
