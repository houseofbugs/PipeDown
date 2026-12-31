using System.Runtime.InteropServices;
using System.Text.Json;
using PipeDown.Audio;
using PipeDown.Dsp;

namespace PipeDown.Services;

/// <summary>
/// Central Linux runtime orchestrator shared by both the Avalonia GUI and `--headless` daemon mode.
/// Hardened for exclusive per-user ownership, Push-to-Talk fail-closed startup, verified output
/// readiness before switching default mics, validated My Voice transitions, and serialized topology refreshes.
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
    public string? PushToTalkWarning { get; private set; }
    public string? ActiveInputSourceId { get; private set; }
    public string? ActiveInputSourceName { get; private set; }
    public string? ActiveInputHardwareId { get; private set; }
    public string? ActiveMonitorSinkId { get; private set; }
    public bool WaitingForPreferredMic { get; private set; }
    public bool IsHeadlessMode { get; set; }
    public bool OwnsPrimarySession => _ownsSession;
    public IpcStartStatus LastIpcStartStatus { get; private set; }

    private readonly string _ownerToken = Guid.NewGuid().ToString("N")[..12];
    private readonly object _refreshLock = new();
    private CancellationTokenSource? _refreshDebounceCts;
    private PosixSignalRegistration? _sigTermReg;
    private PosixSignalRegistration? _sigIntReg;
    private bool _ownsSession;
    private bool _disposed;
    private int _emergencyCleanupRan;

    public event Action? StateChanged;
    public event Action? DevicesRefreshed;
    public event Action? ShowWindowRequested;
    public event Action? QuitRequested;
    public event Action<string, string>? StatusToastRequested;

    public bool Initialize()
    {
        // 1. Acquire exclusive per-user lock + IPC ownership BEFORE touching ANY audio or journal state!
        LastIpcStartStatus = Ipc.TryStartServerDetailed(HandleIpcCommand);
        if (LastIpcStartStatus != IpcStartStatus.Started)
            return false;

        _ownsSession = true;

        // 2. Load persisted settings & validate voice profiles
        Settings = AppStorage.LoadSettings();
        TargetTse = AppStorage.LoadTargetTseEnrollment();
        TargetEmbedding = AppStorage.LoadTargetEmbedding();
        BlockedEmbedding = AppStorage.LoadBlockedEmbedding();

        // First-launch / migration / corrupt-profile guard: never enter My Voice without a usable voiceprint!
        if (!Settings.HasInitializedVoiceMode)
        {
            Settings.UniversalVoiceMode = !HasUsableTargetProfile();
            Settings.HasInitializedVoiceMode = true;
            AppStorage.SaveSettings(Settings);
        }
        else if (!Settings.UniversalVoiceMode && !HasUsableTargetProfile())
        {
            LinuxDiagnosticLogger.Warn("Saved mode was My Voice but no usable target voice profile/model is available; falling back to Any Voice mode.");
            Settings.UniversalVoiceMode = true;
            AppStorage.SaveSettings(Settings);
        }

        // 3. Arm Push-to-Talk mute BEFORE starting the audio engine so capture can NEVER open live!
        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
        {
            Engine.SetMicMuted(true);
        }

        // 4. Register POSIX termination & crash handlers ONLY for the owning primary instance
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

        // 5. Verified startup crash recovery (uses unified verified restore routine)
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

        // 6. Push loaded settings & voiceprints to shared DSP pipeline
        Engine.Processor.LoadSavedProfiles(TargetTse, TargetEmbedding, BlockedEmbedding);
        Engine.Processor.UpdateSettings(Settings);
        Engine.GamingBufferMode = Settings.GamingBufferMode;

        // 7. Wire hotkey & topology events (only AFTER ownership is acquired!)
        Hotkeys.HotkeyPressed += OnHotkeyPressed;
        Hotkeys.HotkeyReleased += OnHotkeyReleased;
        Hotkeys.ListenerLost += OnHotkeyListenerLost;
        ApplyHotkeyBindings();

        Engine.DeviceTopologyChanged += ScheduleCoalescedDeviceRefresh;
        Engine.StartTopologyWatcher();

        // 8. Create ownership-tagged PipeWire/PulseAudio virtual microphone ("PipeDown Microphone")
        EnsureVirtualMicReady();

        // 9. Enumerate devices and start streaming
        RefreshDevicesAndStartIfNeeded(restartEngine: true);
        return true;
    }

    public bool HasUsableTargetProfile()
        => Engine.Processor.TseEngine.IsModelLoaded &&
           TargetTse.IsEnrolled &&
           TargetTse.EnrollNData is { Length: > 0 } &&
           TargetTse.KData is { Length: > 0 } &&
           TargetTse.VData is { Length: > 0 };

    public bool CanUseMyVoiceMode(out string reason)
    {
        if (!Engine.Processor.TseEngine.IsModelLoaded)
        {
            reason = "My Voice model (VoxLock INT8) is not loaded.";
            return false;
        }
        if (!HasUsableTargetProfile())
        {
            reason = "Record My Voice first before switching to My Voice (Voice Lock) mode.";
            return false;
        }
        reason = "";
        return true;
    }

    private void ScheduleCoalescedDeviceRefresh()
    {
        if (_disposed || !_ownsSession)
            return;

        CancellationToken token;
        lock (_refreshLock)
        {
            if (_disposed) return;
            try { _refreshDebounceCts?.Cancel(); } catch { }
            try { _refreshDebounceCts?.Dispose(); } catch { }
            _refreshDebounceCts = new CancellationTokenSource();
            token = _refreshDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token);
                if (token.IsCancellationRequested || _disposed)
                    return;
                RefreshDevicesAndStartIfNeeded(restartEngine: false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LinuxDiagnosticLogger.Warn($"Coalesced device refresh error: {ex.Message}");
            }
        }, token);
    }

    public bool EnsureVirtualMicReady()
    {
        if (!_ownsSession)
            return false;

        ServerInfo = LinuxAudioDeviceManager.GetAudioServerInfo();
        if (!ServerInfo.IsAvailable)
        {
            VirtualMicError = ServerInfo.Error ?? "PipeWire / PulseAudio unavailable";
            return false;
        }

        VirtualMic = LinuxAudioDeviceManager.EnsureVirtualMicrophone(_ownerToken);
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
        if (_disposed || !_ownsSession)
            return;

        lock (_refreshLock)
        {
            if (_disposed) return;

            ServerInfo = LinuxAudioDeviceManager.GetAudioServerInfo();
            CaptureDevices = LinuxAudioDeviceManager.GetCaptureDevices();
            RenderDevices = LinuxAudioDeviceManager.GetRenderDevices();

            // Detect audio server restart or disappeared virtual sink/source -> recreate cleanly
            bool virtualRouteHealthy = VirtualMic is { Success: true } &&
                                       LinuxAudioDeviceManager.SinkExists(VirtualMic.SinkName) &&
                                       LinuxAudioDeviceManager.SourceExists(VirtualMic.SourceName, includeMonitors: VirtualMic.UsingMonitorFallback);
            if (!virtualRouteHealthy && ServerInfo.IsAvailable)
            {
                LinuxDiagnosticLogger.Warn("Virtual microphone route missing from audio server; recreating.");
                EnsureVirtualMicReady();
                CaptureDevices = LinuxAudioDeviceManager.GetCaptureDevices();
                RenderDevices = LinuxAudioDeviceManager.GetRenderDevices();
                restartEngine = true;
            }

            var resolvedMic = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(
                CaptureDevices,
                Settings.PreferredInputDeviceId,
                Settings.PreferredInputDeviceName,
                out bool waiting,
                ActiveInputHardwareId);

            WaitingForPreferredMic = waiting;

            if (resolvedMic != null)
            {
                bool changed = !string.Equals(ActiveInputSourceId, resolvedMic.Id, StringComparison.Ordinal);
                ActiveInputSourceId = resolvedMic.Id;
                ActiveInputSourceName = resolvedMic.Name;
                ActiveInputHardwareId = resolvedMic.StableHardwareId;

                if (string.IsNullOrWhiteSpace(Settings.PreferredInputDeviceId))
                {
                    Settings.PreferredInputDeviceId = resolvedMic.Id;
                    Settings.PreferredInputDeviceName = resolvedMic.Name;
                    Settings.LastRealMicDeviceId = resolvedMic.Id;
                    AppStorage.SaveSettings(Settings);
                }

                if (restartEngine || changed || !Engine.IsRunning)
                {
                    StartEngineForCurrentDevicesLocked();
                }
            }
            else if (waiting && !Engine.IsRunning)
            {
                LinuxDiagnosticLogger.Info($"Waiting for preferred mic '{Settings.PreferredInputDeviceName ?? Settings.PreferredInputDeviceId}' to appear.");
            }

            var physicalSinks = RenderDevices.Where(d => !d.IsVirtualCable).ToList();
            if (string.IsNullOrWhiteSpace(ActiveMonitorSinkId) ||
                !physicalSinks.Any(d => string.Equals(d.Id, ActiveMonitorSinkId, StringComparison.Ordinal)))
            {
                ActiveMonitorSinkId = physicalSinks.FirstOrDefault(d => d.IsDefault)?.Id ?? physicalSinks.FirstOrDefault()?.Id;
                Engine.UpdateMonitorDevice(ActiveMonitorSinkId);
            }
        }

        DevicesRefreshed?.Invoke();
        StateChanged?.Invoke();
    }

    public void SelectInputMicrophone(AudioDeviceInfo device)
    {
        if (device == null || device.IsVirtualCable || !_ownsSession)
            return;

        lock (_refreshLock)
        {
            if (_disposed) return;

            ActiveInputSourceId = device.Id;
            ActiveInputSourceName = device.Name;
            ActiveInputHardwareId = device.StableHardwareId;
            WaitingForPreferredMic = false;
            Settings.PreferredInputDeviceId = device.Id;
            Settings.PreferredInputDeviceName = device.Name;
            Settings.LastRealMicDeviceId = device.Id;
            AppStorage.SaveSettings(Settings);

            StartEngineForCurrentDevicesLocked();
        }

        StateChanged?.Invoke();
    }

    public void SelectMonitorSink(AudioDeviceInfo? device)
    {
        ActiveMonitorSinkId = (device != null && !device.IsVirtualCable) ? device.Id : null;
        Engine.UpdateMonitorDevice(ActiveMonitorSinkId);
        StateChanged?.Invoke();
    }

    private void StartEngineForCurrentDevicesLocked()
    {
        // Enforce Push-to-Talk fail-closed BEFORE launching engine threads
        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
            Engine.SetMicMuted(true);

        if (VirtualMic is not { Success: true } vm ||
            !LinuxAudioDeviceManager.SinkExists(vm.SinkName) ||
            !LinuxAudioDeviceManager.SourceExists(vm.SourceName, includeMonitors: vm.UsingMonitorFallback))
        {
            VirtualMicError = "Virtual microphone sink/source is not available in the audio server.";
            LinuxDiagnosticLogger.Warn(VirtualMicError);
            return;
        }

        Engine.Start(ActiveInputSourceId, ActiveInputSourceName, vm.SinkName, ActiveMonitorSinkId);

        // Require at least one confirmed write to the virtual sink before switching the system default mic!
        if (Settings.AutoSwitchWindowsMic && !vm.UsingMonitorFallback)
        {
            _ = Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && !_disposed && _ownsSession)
                {
                    if (Engine.HasConfirmedWriteForCurrentGeneration &&
                        LinuxAudioDeviceManager.SourceExists(vm.SourceName, includeMonitors: false))
                    {
                        LinuxMicCrashJournal.SwitchDefaultToVirtualMicAndJournal(
                            vm.SourceName,
                            vm,
                            ActiveInputSourceId ?? Settings.LastRealMicDeviceId,
                            ActiveInputSourceName ?? Settings.PreferredInputDeviceName);
                        StateChanged?.Invoke();
                        return;
                    }
                    if (Engine.State == AudioEngineState.Failed)
                        return;
                    Thread.Sleep(50);
                }

                LinuxDiagnosticLogger.Warn("Skipped switching system default mic because virtual sink did not confirm a healthy write within 2.5s.");
            });
        }
    }

    public void SetAutoSwitchDefaultMic(bool enabled)
    {
        Settings.AutoSwitchWindowsMic = enabled;
        SaveAndApplySettings();

        if (!_ownsSession)
            return;

        if (enabled && VirtualMic is { Success: true } vm && !vm.UsingMonitorFallback && Engine.HasConfirmedWriteForCurrentGeneration)
        {
            LinuxMicCrashJournal.SwitchDefaultToVirtualMicAndJournal(
                vm.SourceName,
                vm,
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
        if (!_ownsSession)
            return;

        var outcome = LinuxMicCrashJournal.RestoreVerifiedDefaultSource(
            ActiveInputSourceId ?? Settings.LastRealMicDeviceId,
            out string? restored);

        string msg = outcome switch
        {
            MicRestoreOutcome.RestoredVerified => $"Restored Linux default mic to '{restored}'",
            MicRestoreOutcome.UserSelectedDifferentSource => "Your Linux default mic is already set to another microphone",
            MicRestoreOutcome.PendingRecoveryRetained => "Could not confirm restoring previous mic (still unplugged?)",
            _ => "No active PipeDown default mic switch to restore"
        };
        NotifyToast("PipeDown", msg);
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
        Engine.SetMicMuted(muted);
        StateChanged?.Invoke();
        if (notify)
            NotifyToast("PipeDown Mic", muted ? "Microphone MUTED" : "Microphone LIVE");
    }

    public (bool Success, string? Error) TrySetUniversalMode(bool universal, bool notify = false)
    {
        if (!universal && !CanUseMyVoiceMode(out string reason))
        {
            if (notify)
                NotifyToast("PipeDown Mode", reason);
            StateChanged?.Invoke();
            return (false, reason);
        }

        Settings.UniversalVoiceMode = universal;
        Settings.HasInitializedVoiceMode = true;
        SaveAndApplySettings();
        if (notify)
            NotifyToast("PipeDown Mode", universal ? "Any Voice · Shared PC" : "My Voice · Voice Lock");
        return (true, null);
    }

    public void SetUniversalMode(bool universal, bool notify = false) => _ = TrySetUniversalMode(universal, notify);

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

        // Push-to-Talk ALWAYS arms mute on startup/rebind (including Wayland or blank binding!)
        // so capture can never accidentally open live without an active key press!
        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
        {
            Engine.SetMicMuted(true);

            if (Hotkeys.IsWaylandSession)
                PushToTalkWarning = "Push-to-Talk starts muted: Wayland blocks global key-hold detection. Switch to Toggle Mute or bind `pipedown --mute` / `--unmute` in your compositor.";
            else if (string.IsNullOrWhiteSpace(Settings.HotkeyToggleMicMute) || !Hotkeys.HasBindingFor(HotkeyAction.ToggleMicMute))
                PushToTalkWarning = "Push-to-Talk starts muted: assign a Mute My Mic shortcut or switch to Toggle Mute.";
            else
                PushToTalkWarning = null;
        }
        else
        {
            PushToTalkWarning = null;
        }

        StateChanged?.Invoke();
    }

    private void OnHotkeyListenerLost(string reason)
    {
        if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
        {
            Engine.SetMicMuted(true);
            PushToTalkWarning = $"Push-to-Talk muted safely ({reason}). Rebind or switch to Toggle Mute.";
        }
        else if (Settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute)
        {
            Engine.SetMicMuted(false);
        }
        StateChanged?.Invoke();
    }

    public void SaveCompletedEnrollment(EnrollmentRole role, NeuralVoiceEnrollment targetTse, SpeakerEmbeddingProfile emb)
    {
        if (role == EnrollmentRole.TargetKeep)
        {
            if (!targetTse.IsEnrolled || targetTse.EnrollNData is not { Length: > 0 })
                return;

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
            if (!emb.IsEnrolled || emb.Embedding is not { Length: > 0 })
                return;

            BlockedEmbedding = emb.Clone();
            AppStorage.SaveBlockedEmbedding(BlockedEmbedding);
            Settings.BlockedVoiceEnabled = true;
            SaveAndApplySettings();
        }
        StateChanged?.Invoke();
    }

    public void DeleteTargetVoice()
    {
        Engine.CancelPrivateEnrollment();
        Engine.Processor.ResetTargetEnrollment();
        TargetTse = new NeuralVoiceEnrollment();
        TargetEmbedding = new SpeakerEmbeddingProfile();
        AppStorage.DeleteTargetVoiceFiles();
        Settings.UniversalVoiceMode = true;
        SaveAndApplySettings();
    }

    public void DeleteBlockedVoice()
    {
        Engine.CancelPrivateEnrollment();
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

        if (!Settings.UniversalVoiceMode && !HasUsableTargetProfile())
            Settings.UniversalVoiceMode = true;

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
                _ = TrySetUniversalMode(!Settings.UniversalVoiceMode, notify: true);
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
                if (IsHeadlessMode)
                    return "ERROR:Running in headless mode (no GUI window). Run `pipedown --quit` to stop or launch without `--headless`.";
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
                var modeRes = TrySetUniversalMode(!Settings.UniversalVoiceMode, notify: true);
                if (!modeRes.Success)
                    return $"ERROR:{modeRes.Error}";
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
        var m = Engine.GetMetrics();
        var obj = new
        {
            version = LinuxUpdater.GetDisplayVersion(),
            state = Engine.State.ToString(),
            running = Engine.IsRunning,
            healthy = Engine.IsStreamingHealthy,
            headless = IsHeadlessMode,
            filterEnabled = Settings.FilterEnabled,
            micMuted = Engine.MicMuted,
            confirmedMuted = Engine.IsConfirmedMuted,
            enrolling = Engine.IsEnrollmentActive,
            mode = Settings.UniversalVoiceMode ? "AnyVoice" : "MyVoice",
            preset = Settings.ActivePreset.ToString(),
            whisperBoost = Settings.WhisperBoostEnabled,
            tonePreset = Settings.TonePreset.ToString(),
            inputMic = ActiveInputSourceName ?? ActiveInputSourceId ?? "(none)",
            virtualSink = VirtualMic is { Success: true } ? VirtualMic.SinkName : "(unavailable)",
            virtualMic = VirtualMic is { Success: true } ? VirtualMic.SourceName : "(unavailable)",
            usingMonitorFallback = VirtualMic?.UsingMonitorFallback ?? false,
            pendingMicRecovery = LinuxMicCrashJournal.HasPendingRecovery,
            audioServer = ServerInfo.DisplayLabel,
            activeError = Engine.ActiveError ?? VirtualMicError,
            speakerStatus = t.SpeakerStatus.ToString(),
            ecoSleeping = t.IsEcoSleeping,
            inputDb = Math.Round(t.InputDb, 1),
            outputDb = Math.Round(t.OutputDb, 1),
            latencyMs = Math.Round(t.LatencyMs, 1),
            cpuPercent = Math.Round(t.CpuUsagePercent, 1),
            droppedCaptureFrames = m.DroppedCaptureFrames,
            peakCaptureQueueFrames = m.PeakCaptureQueueFrames,
            lastSuccessfulWriteAgeMs = m.LastConfirmedWriteAgeMs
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

        lock (_refreshLock)
        {
            try { _refreshDebounceCts?.Cancel(); } catch { }
            try { _refreshDebounceCts?.Dispose(); } catch { }
            _refreshDebounceCts = null;
        }

        try { Engine.Stop(); } catch { }

        // NEVER disturb default mic routing or virtual modules if this process did NOT own the primary session!
        if (_ownsSession)
        {
            try { LinuxMicCrashJournal.RestorePhysicalMicAndClearJournal(ActiveInputSourceId ?? Settings.LastRealMicDeviceId); } catch { }
            try { LinuxAudioDeviceManager.DestroyVirtualMicrophone(VirtualMic); } catch { }
        }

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
