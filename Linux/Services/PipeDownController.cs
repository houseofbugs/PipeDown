using System.Runtime.InteropServices;
using System.Text.Json;
using PipeDown.Audio;
using PipeDown.Dsp;

namespace PipeDown.Services;

/// <summary>
/// Central Linux runtime orchestrator shared by both the Avalonia GUI and `--headless` daemon mode.
/// Owns virtual microphone lifecycle, real-time audio engine, crash journal, X11 global hotkeys,
/// Unix-socket CLI/IPC commands, and POSIX signal cleanup (SIGTERM/SIGINT).
/// </summary>
public sealed class PipeDownController : IDisposable
{
    public LinuxAudioEngine Engine { get; } = new();
    public LinuxHotkeyManager Hotkeys { get; } = new();
    public LinuxIpcService Ipc { get; } = new();

    public FilterSettings Settings { get; private set; } = new();
    public NeuralVoiceEnrollment TargetTse { get; private set; } = new();
    public SpeakerEmbeddingProfile TargetEmbedding { get; private set; } = new();
    public SpeakerEmbeddingProfile BlockedEmbedding { get; private set; } = new();

    public VirtualMicHandle? VirtualMic { get; private set; }
    public AudioServerInfo ServerInfo { get; private set; } = new();
    public List<AudioDeviceInfo> CaptureDevices { get; private set; } = [];
    public List<AudioDeviceInfo> RenderDevices { get; private set; } = [];

    public string? StartupRecoveryBanner { get; private set; }
    public string? VirtualMicError { get; private set; }
    public string? ActiveInputSourceId { get; private set; }
    public string? ActiveInputSourceName { get; private set; }
    public string? ActiveMonitorSinkId { get; private set; }
    public bool WaitingForPreferredMic { get; private set; }

    private PosixSignalRegistration? _sigTermReg;
    private PosixSignalRegistration? _sigIntReg;
    private bool _disposed;
    private int _emergencyCleanupRan;

    public event Action? StateChanged;
    public event Action? DevicesRefreshed;
    public event Action? ShowWindowRequested;
    public event Action? QuitRequested;
    public event Action<string, string>? StatusToastRequested;

    public bool Initialize()
    {
        // Load persisted settings & voice profiles
        Settings = AppStorage.LoadSettings();
        TargetTse = AppStorage.LoadTargetTseEnrollment();
        TargetEmbedding = AppStorage.LoadTargetEmbedding();
        BlockedEmbedding = AppStorage.LoadBlockedEmbedding();

        // First-launch / migration voice mode initialization (matches Windows v1.3.0 semantics)
        if (!Settings.HasInitializedVoiceMode)
        {
            Settings.UniversalVoiceMode = !TargetTse.IsEnrolled;
            Settings.HasInitializedVoiceMode = true;
            AppStorage.SaveSettings(Settings);
        }

        // Start Unix Domain Socket IPC server (enforces single-instance)
        if (!Ipc.TryStartServer(HandleIpcCommand))
            return false;

        // Register POSIX termination & crash handlers so default mic + virtual modules always clean up
        try
        {
            if (OperatingSystem.IsLinux())
            {
                _sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    LinuxDiagnosticLogger.Info("Received SIGTERM; cleaning up Linux audio routing and exiting.");
                    EmergencyCleanup();
                    QuitRequested?.Invoke();
                });
                _sigIntReg = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    LinuxDiagnosticLogger.Info("Received SIGINT; cleaning up Linux audio routing and exiting.");
                    EmergencyCleanup();
                    QuitRequested?.Invoke();
                });
            }
        }
        catch { }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => EmergencyCleanup();
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            if (ev.ExceptionObject is Exception ex)
                LinuxDiagnosticLogger.Error("Unhandled AppDomain exception", ex);
            EmergencyCleanup();
        };

        // Recover physical mic if prior run crashed leaving PipeDown Microphone stranded as default
        string? fallbackMic = Settings.LastRealMicDeviceId ?? Settings.PreferredInputDeviceId;
        if (LinuxMicCrashJournal.RecoverOnStartupIfStranded(fallbackMic, out string? recoveredId, out string? summary))
        {
            if (!string.IsNullOrWhiteSpace(recoveredId))
            {
                Settings.LastRealMicDeviceId = recoveredId;
                AppStorage.SaveSettings(Settings);
            }
            StartupRecoveryBanner = summary;
        }

        // Push loaded settings & voiceprints to the shared DSP pipeline
        Engine.Processor.LoadSavedProfiles(TargetTse, TargetEmbedding, BlockedEmbedding);
        Engine.Processor.UpdateSettings(Settings);
        Engine.GamingBufferMode = Settings.GamingBufferMode;

        // Wire hotkey & topology events
        Hotkeys.HotkeyPressed += OnHotkeyPressed;
        Hotkeys.HotkeyReleased += OnHotkeyReleased;
        ApplyHotkeyBindings();

        Engine.DeviceTopologyChanged += () =>
        {
            _ = Task.Run(() =>
            {
                Thread.Sleep(250);
                RefreshDevicesAndStartIfNeeded(restartEngine: false);
            });
        };

        // Create user-space PipeWire/PulseAudio virtual microphone ("PipeDown Microphone")
        EnsureVirtualMicReady();

        // Enumerate devices and start streaming
        RefreshDevicesAndStartIfNeeded(restartEngine: true);
        return true;
    }

    public bool EnsureVirtualMicReady()
    {
        ServerInfo = LinuxAudioDeviceManager.GetAudioServerInfo();
        if (!ServerInfo.IsAvailable)
        {
            VirtualMicError = ServerInfo.Error ?? "PipeWire / PulseAudio unavailable";
            return false;
        }

        VirtualMic = LinuxAudioDeviceManager.EnsureVirtualMicrophone();
        if (!VirtualMic.Success)
        {
            VirtualMicError = VirtualMic.Error ?? "Failed to create virtual microphone";
            return false;
        }

        VirtualMicError = null;
        Settings.PreferredOutputDeviceId = VirtualMic.SinkName;
        return true;
    }

    public void RefreshDevicesAndStartIfNeeded(bool restartEngine)
    {
        ServerInfo = LinuxAudioDeviceManager.GetAudioServerInfo();
        CaptureDevices = LinuxAudioDeviceManager.GetCaptureDevices();
        RenderDevices = LinuxAudioDeviceManager.GetRenderDevices();

        var resolvedMic = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(
            CaptureDevices,
            Settings.PreferredInputDeviceId,
            Settings.PreferredInputDeviceName,
            out bool waiting);

        WaitingForPreferredMic = waiting;

        if (resolvedMic != null)
        {
            bool changed = !string.Equals(ActiveInputSourceId, resolvedMic.Id, StringComparison.OrdinalIgnoreCase);
            ActiveInputSourceId = resolvedMic.Id;
            ActiveInputSourceName = resolvedMic.Name;

            if (string.IsNullOrWhiteSpace(Settings.PreferredInputDeviceId))
            {
                Settings.PreferredInputDeviceId = resolvedMic.Id;
                Settings.PreferredInputDeviceName = resolvedMic.Name;
                Settings.LastRealMicDeviceId = resolvedMic.Id;
                AppStorage.SaveSettings(Settings);
            }

            if (restartEngine || changed || !Engine.IsRunning)
            {
                StartEngineForCurrentDevices();
            }
        }
        else if (waiting && !Engine.IsRunning)
        {
            // Keep waiting gracefully for saved USB/wireless headset
            LinuxDiagnosticLogger.Info($"Waiting for preferred mic '{Settings.PreferredInputDeviceName ?? Settings.PreferredInputDeviceId}' to appear.");
        }

        // Resolve default physical playback sink for headphone monitoring / A-B playback
        var physicalSinks = RenderDevices.Where(d => !d.IsVirtualCable).ToList();
        if (string.IsNullOrWhiteSpace(ActiveMonitorSinkId) ||
            !physicalSinks.Any(d => string.Equals(d.Id, ActiveMonitorSinkId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveMonitorSinkId = physicalSinks.FirstOrDefault(d => d.IsDefault)?.Id ?? physicalSinks.FirstOrDefault()?.Id;
            Engine.UpdateMonitorDevice(ActiveMonitorSinkId);
        }

        DevicesRefreshed?.Invoke();
        StateChanged?.Invoke();
    }

    public void SelectInputMicrophone(AudioDeviceInfo device)
    {
        if (device == null || device.IsVirtualCable)
            return;

        ActiveInputSourceId = device.Id;
        ActiveInputSourceName = device.Name;
        WaitingForPreferredMic = false;
        Settings.PreferredInputDeviceId = device.Id;
        Settings.PreferredInputDeviceName = device.Name;
        Settings.LastRealMicDeviceId = device.Id;
        AppStorage.SaveSettings(Settings);

        StartEngineForCurrentDevices();
        StateChanged?.Invoke();
    }

    public void SelectMonitorSink(AudioDeviceInfo? device)
    {
        ActiveMonitorSinkId = (device != null && !device.IsVirtualCable) ? device.Id : null;
        Engine.UpdateMonitorDevice(ActiveMonitorSinkId);
        StateChanged?.Invoke();
    }

    private void StartEngineForCurrentDevices()
    {
        string? sinkName = VirtualMic is { Success: true } ? VirtualMic.SinkName : null;
        Engine.Start(ActiveInputSourceId, ActiveInputSourceName, sinkName, ActiveMonitorSinkId);

        if (Settings.AutoSwitchWindowsMic && VirtualMic is { Success: true })
        {
            LinuxMicCrashJournal.SwitchDefaultToVirtualMicAndJournal(
                VirtualMic.SourceName,
                VirtualMic,
                ActiveInputSourceId ?? Settings.LastRealMicDeviceId,
                ActiveInputSourceName ?? Settings.PreferredInputDeviceName);
        }
    }

    public void SetAutoSwitchDefaultMic(bool enabled)
    {
        Settings.AutoSwitchWindowsMic = enabled;
        SaveAndApplySettings();

        if (enabled && VirtualMic is { Success: true })
        {
            LinuxMicCrashJournal.SwitchDefaultToVirtualMicAndJournal(
                VirtualMic.SourceName,
                VirtualMic,
                ActiveInputSourceId ?? Settings.LastRealMicDeviceId,
                ActiveInputSourceName ?? Settings.PreferredInputDeviceName);
        }
        else if (!enabled)
        {
            LinuxMicCrashJournal.RestorePhysicalMicAndClearJournal(ActiveInputSourceId ?? Settings.LastRealMicDeviceId);
        }
        StateChanged?.Invoke();
    }

    public void RestoreRealMicNow()
    {
        LinuxMicCrashJournal.RestorePhysicalMicAndClearJournal(ActiveInputSourceId ?? Settings.LastRealMicDeviceId);
        NotifyToast("PipeDown", "Switched Linux default mic back to your real microphone");
        StateChanged?.Invoke();
    }

    public void SaveAndApplySettings()
    {
        Engine.Processor.UpdateSettings(Settings);
        Engine.GamingBufferMode = Settings.GamingBufferMode;
        AppStorage.SaveSettings(Settings);
        StateChanged?.Invoke();
    }

    public void SetFilterEnabled(bool enabled, bool notify = false)
    {
        Settings.FilterEnabled = enabled;
        SaveAndApplySettings();
        if (notify)
            NotifyToast("PipeDown Filter", enabled ? "Voice filtering ON" : "Voice filtering PAUSED");
    }

    public void SetMicMuted(bool muted, bool notify = false)
    {
        Engine.MicMuted = muted;
        StateChanged?.Invoke();
        if (notify)
            NotifyToast("PipeDown Mic", muted ? "Microphone MUTED" : "Microphone LIVE");
    }

    public void SetUniversalMode(bool universal, bool notify = false)
    {
        Settings.UniversalVoiceMode = universal;
        Settings.HasInitializedVoiceMode = true;
        SaveAndApplySettings();
        if (notify)
            NotifyToast("PipeDown Mode", universal ? "Any Voice · Shared PC" : "My Voice · Voice Lock");
    }

    public void SetWhisperBoost(bool enabled, bool notify = false)
    {
        Settings.WhisperBoostEnabled = enabled;
        SaveAndApplySettings();
        if (notify)
            NotifyToast("PipeDown Whisper", enabled ? "Late-Night Whisper Boost ON" : "Whisper Boost OFF");
    }

    public void ApplyPreset(IsolationPreset preset, bool notify = false)
    {
        Settings.ApplyPreset(preset);
        SaveAndApplySettings();
        if (notify)
        {
            string label = preset switch
            {
                IsolationPreset.PoliteNod => "Polite Nod",
                IsolationPreset.FullMuzzle => "Full Muzzle",
                _ => "Selective Hearing"
            };
            NotifyToast("PipeDown Preset", label);
        }
    }

    public void ApplyTonePreset(VoiceTonePreset tone)
    {
        Settings.ApplyTonePreset(tone);
        SaveAndApplySettings();
    }

    public void ApplyHotkeyBindings()
    {
        Hotkeys.ApplyBindings(
            Settings.HotkeyToggleIsolation,
            Settings.HotkeyPresetFullMuzzle,
            Settings.HotkeyPresetSelectiveHearing,
            Settings.HotkeyPresetPoliteNod,
            Settings.HotkeyToggleMicMute,
            Settings.HotkeyToggleWhisperBoost,
            Settings.HotkeyToggleVoiceMode);

        // Push-to-Talk starts muted until key is held
        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk &&
            !string.IsNullOrWhiteSpace(Settings.HotkeyToggleMicMute) &&
            Hotkeys.IsX11ListenerActive)
        {
            Engine.MicMuted = true;
        }
    }

    public void SaveCompletedEnrollment(EnrollmentRole role, NeuralVoiceEnrollment targetTse, SpeakerEmbeddingProfile emb)
    {
        if (role == EnrollmentRole.TargetKeep)
        {
            TargetTse = targetTse.Clone();
            TargetEmbedding = emb.Clone();
            AppStorage.SaveTargetTseEnrollment(TargetTse);
            AppStorage.SaveTargetEmbedding(TargetEmbedding);
            Settings.UniversalVoiceMode = false;
            Settings.HasInitializedVoiceMode = true;
            SaveAndApplySettings();
        }
        else
        {
            BlockedEmbedding = emb.Clone();
            AppStorage.SaveBlockedEmbedding(BlockedEmbedding);
            Settings.BlockedVoiceEnabled = true;
            SaveAndApplySettings();
        }
        StateChanged?.Invoke();
    }

    public void DeleteTargetVoice()
    {
        Engine.Processor.ResetTargetEnrollment();
        TargetTse = new NeuralVoiceEnrollment();
        TargetEmbedding = new SpeakerEmbeddingProfile();
        AppStorage.DeleteTargetVoiceFiles();
        Settings.UniversalVoiceMode = true;
        SaveAndApplySettings();
    }

    public void DeleteBlockedVoice()
    {
        Engine.Processor.ResetBlockedVoiceEnrollment();
        BlockedEmbedding = new SpeakerEmbeddingProfile();
        AppStorage.DeleteBlockedVoiceFile();
        StateChanged?.Invoke();
    }

    public void ReloadAllFromStorage()
    {
        Settings = AppStorage.LoadSettings();
        TargetTse = AppStorage.LoadTargetTseEnrollment();
        TargetEmbedding = AppStorage.LoadTargetEmbedding();
        BlockedEmbedding = AppStorage.LoadBlockedEmbedding();
        Engine.Processor.LoadSavedProfiles(TargetTse, TargetEmbedding, BlockedEmbedding);
        Engine.Processor.UpdateSettings(Settings);
        Engine.GamingBufferMode = Settings.GamingBufferMode;
        ApplyHotkeyBindings();
        RefreshDevicesAndStartIfNeeded(restartEngine: true);
    }

    public (MicEndpointHealth Physical, MicEndpointHealth Virtual) CheckMicHealth()
    {
        var phys = LinuxAudioDeviceManager.GetMicEndpointHealth(ActiveInputSourceId, ActiveInputSourceName ?? "Real Microphone");
        var virt = VirtualMic is { Success: true }
            ? LinuxAudioDeviceManager.GetMicEndpointHealth(VirtualMic.SourceName, LinuxAudioDeviceManager.PipeDownMicName)
            : new MicEndpointHealth { IsAvailable = false, Label = LinuxAudioDeviceManager.PipeDownMicName };
        return (phys, virt);
    }

    public bool FixMicHealth()
    {
        bool ok = true;
        if (!string.IsNullOrWhiteSpace(ActiveInputSourceId))
            ok &= LinuxAudioDeviceManager.FixMicEndpointHealth(ActiveInputSourceId, 0.90f);
        if (VirtualMic is { Success: true })
        {
            LinuxAudioDeviceManager.RunPactl(["set-sink-mute", VirtualMic.SinkName, "0"]);
            LinuxAudioDeviceManager.RunPactl(["set-sink-volume", VirtualMic.SinkName, "100%"]);
            ok &= LinuxAudioDeviceManager.FixMicEndpointHealth(VirtualMic.SourceName, 1.0f);
        }
        StateChanged?.Invoke();
        return ok;
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleIsolation:
                SetFilterEnabled(!Settings.FilterEnabled, notify: true);
                break;
            case HotkeyAction.ToggleMicMute:
                if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.ToggleMute)
                    SetMicMuted(!Engine.MicMuted, notify: true);
                else if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute)
                    SetMicMuted(true, notify: true);
                else if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
                    SetMicMuted(false, notify: false);
                break;
            case HotkeyAction.ToggleVoiceMode:
                SetUniversalMode(!Settings.UniversalVoiceMode, notify: true);
                break;
            case HotkeyAction.ToggleWhisperBoost:
                SetWhisperBoost(!Settings.WhisperBoostEnabled, notify: true);
                break;
            case HotkeyAction.PresetPoliteNod:
                ApplyPreset(IsolationPreset.PoliteNod, notify: true);
                break;
            case HotkeyAction.PresetSelectiveHearing:
                ApplyPreset(IsolationPreset.SelectiveHearing, notify: true);
                break;
            case HotkeyAction.PresetFullMuzzle:
                ApplyPreset(IsolationPreset.FullMuzzle, notify: true);
                break;
        }
    }

    private void OnHotkeyReleased(HotkeyAction action)
    {
        if (action != HotkeyAction.ToggleMicMute)
            return;

        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute)
            SetMicMuted(false, notify: false);
        else if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
            SetMicMuted(true, notify: false);
    }

    private string HandleIpcCommand(string rawCmd)
    {
        string cmd = (rawCmd ?? "").Trim();
        string up = cmd.ToUpperInvariant();

        switch (up)
        {
            case "SHOW":
                ShowWindowRequested?.Invoke();
                return "OK:SHOW";
            case "QUIT":
                QuitRequested?.Invoke();
                return "OK:QUIT";
            case "TOGGLE_MUTE":
                SetMicMuted(!Engine.MicMuted, notify: true);
                return $"OK:MUTED={Engine.MicMuted}";
            case "MUTE":
                SetMicMuted(true, notify: true);
                return "OK:MUTED=True";
            case "UNMUTE":
                SetMicMuted(false, notify: true);
                return "OK:MUTED=False";
            case "TOGGLE_FILTER":
                SetFilterEnabled(!Settings.FilterEnabled, notify: true);
                return $"OK:FILTER={Settings.FilterEnabled}";
            case "TOGGLE_MODE":
                SetUniversalMode(!Settings.UniversalVoiceMode, notify: true);
                return $"OK:MODE={(Settings.UniversalVoiceMode ? "AnyVoice" : "MyVoice")}";
            case "TOGGLE_WHISPER":
                SetWhisperBoost(!Settings.WhisperBoostEnabled, notify: true);
                return $"OK:WHISPER={Settings.WhisperBoostEnabled}";
            case "STATUS":
                return BuildStatusJson();
            default:
                if (up.StartsWith("PRESET:", StringComparison.Ordinal))
                {
                    string p = up["PRESET:".Length..].Trim();
                    if (p is "POLITE" or "POLITENOD") { ApplyPreset(IsolationPreset.PoliteNod, notify: true); return "OK:PRESET=PoliteNod"; }
                    if (p is "SELECTIVE" or "SELECTIVEHEARING") { ApplyPreset(IsolationPreset.SelectiveHearing, notify: true); return "OK:PRESET=SelectiveHearing"; }
                    if (p is "MUZZLE" or "FULLMUZZLE") { ApplyPreset(IsolationPreset.FullMuzzle, notify: true); return "OK:PRESET=FullMuzzle"; }
                    return $"ERROR:Unknown preset '{p}'";
                }
                return $"ERROR:Unknown command '{cmd}'";
        }
    }

    public string BuildStatusJson()
    {
        var t = Engine.Telemetry;
        var obj = new
        {
            version = LinuxUpdater.GetDisplayVersion(),
            running = Engine.IsRunning,
            filterEnabled = Settings.FilterEnabled,
            micMuted = Engine.MicMuted,
            mode = Settings.UniversalVoiceMode ? "AnyVoice" : "MyVoice",
            preset = Settings.ActivePreset.ToString(),
            whisperBoost = Settings.WhisperBoostEnabled,
            tonePreset = Settings.TonePreset.ToString(),
            inputMic = ActiveInputSourceName ?? ActiveInputSourceId ?? "(none)",
            virtualMic = VirtualMic is { Success: true } ? VirtualMic.SourceName : "(unavailable)",
            audioServer = ServerInfo.DisplayLabel,
            speakerStatus = t.SpeakerStatus.ToString(),
            ecoSleeping = t.IsEcoSleeping,
            inputDb = Math.Round(t.InputDb, 1),
            outputDb = Math.Round(t.OutputDb, 1),
            latencyMs = Math.Round(t.LatencyMs, 1),
            cpuPercent = Math.Round(t.CpuUsagePercent, 1)
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
    }

    private void NotifyToast(string title, string body)
    {
        if (Settings.ShowHotkeyOsdOverlay)
            LinuxDesktopServices.ShowDesktopNotification(title, body);
        StatusToastRequested?.Invoke(title, body);
    }

    public void EmergencyCleanup()
    {
        if (Interlocked.Exchange(ref _emergencyCleanupRan, 1) != 0)
            return;

        try { Engine.Stop(); } catch { }
        try { LinuxMicCrashJournal.RestorePhysicalMicAndClearJournal(ActiveInputSourceId ?? Settings.LastRealMicDeviceId); } catch { }
        try { LinuxAudioDeviceManager.DestroyVirtualMicrophone(VirtualMic); } catch { }
        try { Hotkeys.Dispose(); } catch { }
        try { Ipc.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyCleanup();
        try { _sigTermReg?.Dispose(); } catch { }
        try { _sigIntReg?.Dispose(); } catch { }
        try { Engine.Dispose(); } catch { }
    }
}
