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
    DirectMlGpu = 0, // Legacy setting value retained for settings.json backwards compatibility
    Cpu = 1          // Native AVX2 / AVX-VNNI CPU execution (default)
}

public enum VoiceTonePreset
{
    Natural = 0,
    WarmPodcast = 1,
    CrispCallouts = 2,
    SmoothDeep = 3,
    Custom = 4
}

public enum MicMuteShortcutBehavior
{
    ToggleMute = 0, // Press once to mute, press again to unmute (default)
    PushToMute = 1, // Hold key to mute while coughing / talking in room; release to unmute
    PushToTalk = 2  // Muted until key is held down to talk
}

public sealed class FilterSettings
{
    public bool FilterEnabled { get; set; } = true;
    public bool UniversalVoiceMode { get; set; } = true;
    public bool HasInitializedVoiceMode { get; set; } = false;
    public float CloseMicDistanceGate { get; set; } = 0.55f;
    public IsolationPreset ActivePreset { get; set; } = IsolationPreset.SelectiveHearing;
    public MicrophoneType MicType { get; set; } = MicrophoneType.Headset;
    public InferenceDeviceMode DeviceMode { get; set; } = InferenceDeviceMode.Cpu;

    /// <summary>0..1: Strength of VoxLock v2 INT8 TSE-BSRNN neural target-speaker extraction.</summary>
    public float NeuralVoiceIsolation { get; set; } = 0.88f;

    /// <summary>Native 48 kHz DeepFilterNet3 hybrid studio clarity mode (crossfades to VoxLock INT8 on double-talk/crosstalk).</summary>
    public bool Hybrid48kStudioMode { get; set; } = true;

    /// <summary>Secondary Xiph RNNoise neural post-filter — enabled in Full Muzzle mode.</summary>
    public bool AiRnNoiseEnabled { get; set; } = false;
    public float AiRnNoiseStrength { get; set; } = 0.0f;
    public bool UseHardMaxMask { get; set; } = false;

    /// <summary>0..1: Smooth broadcast AGC + gentle optical compression.</summary>
    public float VoiceSmoothingAgc { get; set; } = 0.58f;

    /// <summary>Capsule-tailored presence clarity + subtle warmth + de-esser.</summary>
    public bool StudioTonePolish { get; set; } = true;

    // --- Voice Tone Style Presets & 4-Band Custom Vocal EQ (-6 .. +6 dB) + De-Esser ---
    public VoiceTonePreset TonePreset { get; set; } = VoiceTonePreset.Natural;
    public float EqWarmthDb { get; set; } = 0.0f;       // ~135 Hz low chest warmth
    public float EqBodyMudDb { get; set; } = 0.0f;      // ~360 Hz desk boom / boxiness
    public float EqClarityDb { get; set; } = 0.0f;      // ~3.1 kHz vocal articulation & presence
    public float EqAirDb { get; set; } = 0.0f;          // ~8.2 kHz high-shelf studio air
    public float EqDeEsserAmount { get; set; } = 0.45f; // 0..1 sibilance smoother ("S" / "T")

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
    /// (and crossfades from 48 kHz DeepFilterNet3 into VoxLock INT8 during double-talk).
    /// </summary>
    public float BlockedVoiceThreshold { get; set; } = 0.36f;

    // --- Routing & Lifecycle ---
    public string? PreferredInputDeviceId { get; set; }
    public string? PreferredInputDeviceName { get; set; }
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
    public MicMuteShortcutBehavior MicMuteBehavior { get; set; } = MicMuteShortcutBehavior.ToggleMute;
    public string HotkeyToggleVoiceMode { get; set; } = "";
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
                CloseMicDistanceGate = 0.85f;
                AiRnNoiseEnabled = true;
                AiRnNoiseStrength = 0.88f;
                UseHardMaxMask = true;
                VoiceSmoothingAgc = 0.72f;
                SilenceCleanup = 0.72f;
                StudioTonePolish = true;
                break;

            case IsolationPreset.SelectiveHearing:
                NeuralVoiceIsolation = 0.88f;
                CloseMicDistanceGate = 0.55f;
                AiRnNoiseEnabled = false;
                AiRnNoiseStrength = 0.0f;
                UseHardMaxMask = false;
                VoiceSmoothingAgc = 0.58f;
                SilenceCleanup = 0.38f;
                StudioTonePolish = true;
                break;

            case IsolationPreset.PoliteNod:
                NeuralVoiceIsolation = 0.68f;
                CloseMicDistanceGate = 0.25f;
                AiRnNoiseEnabled = false;
                AiRnNoiseStrength = 0.0f;
                UseHardMaxMask = false;
                VoiceSmoothingAgc = 0.45f;
                SilenceCleanup = 0.18f;
                StudioTonePolish = true;
                break;
        }
    }

    public void ApplyTonePreset(VoiceTonePreset tone)
    {
        TonePreset = tone;
        switch (tone)
        {
            case VoiceTonePreset.Natural:
                EqWarmthDb = 0.0f;
                EqBodyMudDb = 0.0f;
                EqClarityDb = 0.0f;
                EqAirDb = 0.0f;
                EqDeEsserAmount = 0.45f;
                break;

            case VoiceTonePreset.WarmPodcast:
                EqWarmthDb = +3.2f;
                EqBodyMudDb = -2.0f;
                EqClarityDb = +1.6f;
                EqAirDb = +1.8f;
                EqDeEsserAmount = 0.60f;
                break;

            case VoiceTonePreset.CrispCallouts:
                EqWarmthDb = -1.0f;
                EqBodyMudDb = -2.5f;
                EqClarityDb = +3.5f;
                EqAirDb = +2.2f;
                EqDeEsserAmount = 0.65f;
                break;

            case VoiceTonePreset.SmoothDeep:
                EqWarmthDb = +3.8f;
                EqBodyMudDb = -1.0f;
                EqClarityDb = -1.4f;
                EqAirDb = -0.8f;
                EqDeEsserAmount = 0.75f;
                break;
        }
    }

    public FilterSettings Clone() => (FilterSettings)MemberwiseClone();
}
