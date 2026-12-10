namespace PipeDown.Dsp;

public enum IsolationPreset
{
    FullMuzzle = 0,       // Maximum isolation + RNNoise + hard background silence clamping
    SelectiveHearing = 1, // Balanced voice clarity and background speaker rejection (Default)
    PoliteNod = 2,        // Light suppression, natural vocal tone
    Custom = 3
}

public enum MicrophoneType
{
    Condenser = 0,
    Dynamic = 1,
    Headset = 2,
    LaptopWebcam = 3
}

public enum InferenceDeviceMode
{
    DirectMlGpu = 0, // NVIDIA RTX Tensor Cores via Windows DX12 DirectML
    Cpu = 1          // Multi-core AVX2 CPU fallback
}

public sealed class FilterSettings
{
    public bool FilterEnabled { get; set; } = true;
    public IsolationPreset ActivePreset { get; set; } = IsolationPreset.SelectiveHearing;
    public MicrophoneType MicType { get; set; } = MicrophoneType.Headset;
    public InferenceDeviceMode DeviceMode { get; set; } = InferenceDeviceMode.DirectMlGpu;

    /// <summary>0..1: Strength of VoxLock v2 FP16 TSE-BSRNN neural target-speaker extraction.</summary>
    public float NeuralVoiceIsolation { get; set; } = 0.88f;

    /// <summary>Secondary Xiph RNNoise neural post-filter — enabled in Full Muzzle mode.</summary>
    public bool AiRnNoiseEnabled { get; set; } = false;
    public float AiRnNoiseStrength { get; set; } = 0.0f;
    public bool UseHardMaxMask { get; set; } = false;

    /// <summary>0..1: Smooth broadcast AGC + gentle optical compression.</summary>
    public float VoiceSmoothingAgc { get; set; } = 0.58f;

    /// <summary>Capsule-tailored presence clarity + subtle warmth + de-esser.</summary>
    public bool StudioTonePolish { get; set; } = true;

    /// <summary>Gentle silence floor attenuation when nobody is talking (0..1).</summary>
    public float SilenceCleanup { get; set; } = 0.38f;

    /// <summary>Makeup output gain in dB (-10 .. +15 dB).</summary>
    public float OutputGainDb { get; set; } = 1.5f;

    // --- Dual-Speaker Cosine Similarity Gate ("Blocked Voice") ---
    public bool BlockedVoiceEnabled { get; set; } = true;

    /// <summary>
    /// Cosine similarity threshold (0.15 .. 0.75) required on CAM++ embedding to classify your target voice as actively speaking.
    /// Lower = more sensitive to quiet speech / double-talk preservation.
    /// </summary>
    public float TargetVoiceSensitivity { get; set; } = 0.32f;

    /// <summary>
    /// Cosine similarity threshold (0.15 .. 0.75) on CAM++ embedding above which the blocked speaker triggers the -inf dB single-talk clamp
    /// (and ducks >7.5 kHz raw air bleed during double-talk).
    /// </summary>
    public float BlockedVoiceThreshold { get; set; } = 0.36f;

    // --- Routing & Lifecycle ---
    public string? PreferredInputDeviceId { get; set; }
    public string? PreferredOutputDeviceId { get; set; }
    public string? LastRealMicDeviceId { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool AutoSwitchWindowsMic { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool HasCompletedSetupGuide { get; set; } = false;
    public bool HasCompletedOnboarding { get; set; } = false;

    // --- Global Pass-Through Hotkeys & Bottom Gaming HUD ---
    public string HotkeyToggleIsolation { get; set; } = "";
    public string HotkeyToggleMicMute { get; set; } = "";
    public string HotkeyToggleWhisperBoost { get; set; } = "";
    public string HotkeyPresetFullMuzzle { get; set; } = "";
    public string HotkeyPresetSelectiveHearing { get; set; } = "";
    public string HotkeyPresetPoliteNod { get; set; } = "";
    public bool ShowHotkeyOsdOverlay { get; set; } = true;

    // --- Gaming Anti-Stutter, Eco Idle & Auto-Updates ---
    public bool GamingBufferMode { get; set; } = true;
    public bool AutoGpuFailover { get; set; } = true;
    public bool EcoIdleGpuSleep { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;

    // --- Gamer Voice Guards (Whisper Boost, Scream Tamer, Click Shaver) ---
    public bool WhisperBoostEnabled { get; set; } = false;
    public bool ClutchScreamTamer { get; set; } = true;
    public bool KeyboardClickShaver { get; set; } = true;

    public void ApplyPreset(IsolationPreset preset)
    {
        ActivePreset = preset;
        switch (preset)
        {
            case IsolationPreset.FullMuzzle:
                NeuralVoiceIsolation = 1.00f;
                AiRnNoiseEnabled = true;
                AiRnNoiseStrength = 0.88f;
                UseHardMaxMask = true;
                VoiceSmoothingAgc = 0.72f;
                SilenceCleanup = 0.72f;
                StudioTonePolish = true;
                break;

            case IsolationPreset.SelectiveHearing:
                NeuralVoiceIsolation = 0.88f;
                AiRnNoiseEnabled = false;
                AiRnNoiseStrength = 0.0f;
                UseHardMaxMask = false;
                VoiceSmoothingAgc = 0.58f;
                SilenceCleanup = 0.38f;
                StudioTonePolish = true;
                break;

            case IsolationPreset.PoliteNod:
                NeuralVoiceIsolation = 0.68f;
                AiRnNoiseEnabled = false;
                AiRnNoiseStrength = 0.0f;
                UseHardMaxMask = false;
                VoiceSmoothingAgc = 0.45f;
                SilenceCleanup = 0.18f;
                StudioTonePolish = true;
                break;
        }
    }

    public FilterSettings Clone() => (FilterSettings)MemberwiseClone();
}
