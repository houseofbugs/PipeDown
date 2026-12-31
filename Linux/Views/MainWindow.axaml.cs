using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PipeDown.Audio;
using PipeDown.Dsp;
using PipeDown.Services;

namespace PipeDown.Views;

public sealed partial class MainWindow : Window
{
    private readonly PipeDownController _controller;
    private readonly DispatcherTimer _uiTimer;
    private readonly CancellationTokenSource _windowCloseCts = new();
    private readonly Border[] _visBars = new Border[17];
    private readonly Border[] _miniBars = new Border[9];
    private readonly float[] _visSmooth = new float[17];
    private readonly Random _visRng = new();

    private static readonly string[] TargetPrompts =
    [
        "The quick brown fox jumps over the lazy dog while clear radio callouts keep the entire squad coordinated across every match.",
        "Checking my microphone level one two three. Tonight we are running crisp voice chat with zero background chatter leaking into Discord.",
        "Good morning everyone, testing my natural speaking voice at normal desk distance so PipeDown can learn my exact vocal tone."
    ];

    private static readonly string[] BlockedPrompts =
    [
        "Hey, I am sitting across the room talking at my normal volume while you stay completely quiet so PipeDown learns to mute my voice.",
        "Testing from the other desk in the room. Keep talking naturally for ten seconds so PipeDown can lock onto this background speaker."
    ];

    private bool _isUpdatingUi;
    private bool _allowRealClose;
    private bool _isMiniBarMode;
    private int _wizardStep = 1;
    private int _promptIndex;
    private int _healthTickCounter;

    // Serialized enrollment UI state (prevents repeated timer completion & rejects stale async saves)
    private EnrollmentRole _modalEnrollRole = EnrollmentRole.TargetKeep;
    private bool _modalAppendBlockedSlot;
    private long _activeEnrollSessionId;
    private bool _enrollFinishInFlight;
    private bool _wasRecordingEnrollment;
    private bool _wasRecordingAb;

    // Single-flight & device-generation-guarded mic health refresh
    private int _micHealthInFlight;
    private long _deviceGeneration;

    private HotkeyAction? _recordingHotkeyAction;
    private string? _pendingBannerUrl;

    private static readonly IBrush BrushGreen = new SolidColorBrush(Color.Parse("#30D158"));
    private static readonly IBrush BrushBlue = new SolidColorBrush(Color.Parse("#0A84FF"));
    private static readonly IBrush BrushRed = new SolidColorBrush(Color.Parse("#FF453A"));
    private static readonly IBrush BrushAmber = new SolidColorBrush(Color.Parse("#FF9F0A"));
    private static readonly IBrush BrushMuted = new SolidColorBrush(Color.Parse("#8E8E93"));
    private static readonly IBrush BrushBarIdle = new SolidColorBrush(Color.Parse("#3A3A3C"));

    private static readonly IBrush BadgeGreenBg = new SolidColorBrush(Color.Parse("#2430D158"));
    private static readonly IBrush BadgeGreenBd = new SolidColorBrush(Color.Parse("#4030D158"));
    private static readonly IBrush BadgeRedBg = new SolidColorBrush(Color.Parse("#28FF453A"));
    private static readonly IBrush BadgeRedBd = new SolidColorBrush(Color.Parse("#55FF453A"));
    private static readonly IBrush BadgeAmberBg = new SolidColorBrush(Color.Parse("#26FF9F0A"));
    private static readonly IBrush BadgeAmberBd = new SolidColorBrush(Color.Parse("#4DFF9F0A"));
    private static readonly IBrush BadgeBlueBg = new SolidColorBrush(Color.Parse("#240A84FF"));
    private static readonly IBrush BadgeBlueBd = new SolidColorBrush(Color.Parse("#480A84FF"));
    private static readonly IBrush BadgeMutedBg = new SolidColorBrush(Color.Parse("#248E8E93"));
    private static readonly IBrush BadgeMutedBd = new SolidColorBrush(Color.Parse("#408E8E93"));

    public MainWindow() : this(Program.SharedController ?? new PipeDownController())
    {
    }

    public MainWindow(PipeDownController controller)
    {
        _controller = controller;
        InitializeComponent();

        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://PipeDown/Assets/PipeDown_Logo.png"));
            Icon = new WindowIcon(stream);
        }
        catch { }

        BuildVisualizerBars();

        _controller.StateChanged += () => Dispatcher.UIThread.Post(SyncAllUiFromState);
        _controller.DevicesRefreshed += () => Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Increment(ref _deviceGeneration);
            PopulateDeviceDropdowns();
        });

        PopulateDeviceDropdowns();
        SyncAllUiFromState();

        if (!string.IsNullOrWhiteSpace(_controller.StartupRecoveryBanner))
        {
            ShowInfoBanner("Microphone Recovery", _controller.StartupRecoveryBanner!, null, null);
        }
        else if (!string.IsNullOrWhiteSpace(_controller.PushToTalkWarning))
        {
            ShowInfoBanner("Push-to-Talk Muted Safely", _controller.PushToTalkWarning!, null, null);
        }

        if (!_controller.Settings.HasCompletedOnboarding)
        {
            ShowOnboardingView(1);
        }

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        if (_controller.Settings.AutoCheckUpdates)
        {
            _ = CheckUpdatesAsync(userInitiated: false);
        }
    }

    public void AllowRealClose() => _allowRealClose = true;

    public void BringToForegroundFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void ToggleMiniBarFromExternal()
    {
        BringToForegroundFromTray();
        SetMiniBarMode(!_isMiniBarMode);
    }

    private void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowRealClose && _controller.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _uiTimer.Stop();
        try { _windowCloseCts.Cancel(); } catch { }

        // If MinimizeToTrayOnClose is OFF, route the window close through the normal single QuitApplication path
        // so Avalonia's OnExplicitShutdown lifetime never leaves a windowless background process running!
        if (!_allowRealClose)
        {
            _allowRealClose = true;
            if (Application.Current is App app && Application.Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                app.QuitApplication(_controller, desktop);
            }
            else
            {
                _controller.EmergencyCleanup();
            }
        }
    }

    private void BuildVisualizerBars()
    {
        VisualizerPanel.Children.Clear();
        for (int i = 0; i < _visBars.Length; i++)
        {
            var bar = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = BrushBarIdle,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            _visBars[i] = bar;
            VisualizerPanel.Children.Add(bar);
        }

        MiniVisualizerPanel.Children.Clear();
        for (int i = 0; i < _miniBars.Length; i++)
        {
            var bar = new Border
            {
                Width = 4,
                Height = 5,
                CornerRadius = new CornerRadius(2),
                Background = BrushBarIdle,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            _miniBars[i] = bar;
            MiniVisualizerPanel.Children.Add(bar);
        }
    }

    // =========================================================================
    // LIVE 20 Hz TELEMETRY, VISUALIZER & RECORDING PROGRESS TICK
    // =========================================================================
    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        var t = _controller.Engine.Telemetry;
        var s = _controller.Settings;
        bool muted = _controller.Engine.MicMuted;
        bool enrolling = _controller.Engine.IsEnrollmentActive;
        var engineState = _controller.Engine.State;

        // 1. Live Status Pill
        string stateText;
        IBrush dotBrush, bgBrush, bdBrush;
        if (enrolling)
        {
            stateText = "Recording (Private)";
            dotBrush = BrushBlue; bgBrush = BadgeBlueBg; bdBrush = BadgeBlueBd;
        }
        else if (muted)
        {
            stateText = _controller.Engine.IsConfirmedMuted ? "Mic Muted" : "Muting...";
            dotBrush = BrushRed; bgBrush = BadgeRedBg; bdBrush = BadgeRedBd;
        }
        else if (engineState == AudioEngineState.Failed)
        {
            stateText = "Audio Error";
            dotBrush = BrushRed; bgBrush = BadgeRedBg; bdBrush = BadgeRedBd;
        }
        else if (engineState == AudioEngineState.Degraded)
        {
            stateText = "Degraded";
            dotBrush = BrushAmber; bgBrush = BadgeAmberBg; bdBrush = BadgeAmberBd;
        }
        else if (_controller.WaitingForPreferredMic || _controller.Engine.IsMicDisconnectedWaiting || engineState == AudioEngineState.WaitingForMic)
        {
            stateText = "Waiting for Mic";
            dotBrush = BrushAmber; bgBrush = BadgeAmberBg; bdBrush = BadgeAmberBd;
        }
        else if (!s.FilterEnabled)
        {
            stateText = "Paused";
            dotBrush = BrushMuted; bgBrush = BadgeMutedBg; bdBrush = BadgeMutedBd;
        }
        else if (t.IsBlockedVoiceClamped || t.SpeakerStatus == LiveSpeakerStatus.BlockedMuted)
        {
            stateText = "Blocked Muted";
            dotBrush = BrushRed; bgBrush = BadgeRedBg; bdBrush = BadgeRedBd;
        }
        else if (t.IsEcoSleeping)
        {
            stateText = "Eco Sleep (0%)";
            dotBrush = BrushBlue; bgBrush = BadgeBlueBg; bdBrush = BadgeBlueBd;
        }
        else if (t.IsUserSpeaking)
        {
            stateText = s.UniversalVoiceMode ? "Clean Voice" : "Your Voice";
            dotBrush = BrushGreen; bgBrush = BadgeGreenBg; bdBrush = BadgeGreenBd;
        }
        else
        {
            stateText = "Quiet";
            dotBrush = BrushGreen; bgBrush = BadgeGreenBg; bdBrush = BadgeGreenBd;
        }

        LiveStateText.Text = stateText;
        LiveStateText.Foreground = dotBrush;
        LiveStateDot.Fill = dotBrush;
        HeaderActiveDot.Fill = dotBrush;
        LiveStateBadgeBorder.Background = bgBrush;
        LiveStateBadgeBorder.BorderBrush = bdBrush;

        MiniStateText.Text = stateText;
        MiniStateText.Foreground = dotBrush;
        MiniStateDot.Fill = dotBrush;
        MiniStateBadgeBorder.Background = bgBrush;
        MiniStateBadgeBorder.BorderBrush = bdBrush;

        string gateLabel = enrolling
            ? "Virtual Mic Silenced"
            : muted
                ? "Silenced"
                : engineState == AudioEngineState.Failed
                    ? (_controller.Engine.ActiveError ?? "Stream Failed")
                    : !s.FilterEnabled
                        ? "Bypass"
                        : s.UniversalVoiceMode
                            ? "Any Voice · 48 kHz"
                            : t.IsNeuralTseActive
                                ? (t.Hybrid48kMixPercent > 50f ? "Hybrid 48 kHz" : "Voice Lock INT8")
                                : "Voice Lock";
        LiveGateBadgeText.Text = gateLabel;

        // 2. Live Visualizer Bars
        float outNorm = (muted || enrolling) ? 0f : DbToNorm(t.OutputDb);
        float inNorm = DbToNorm(t.InputDb);
        float energy = (s.FilterEnabled && !enrolling) ? outNorm : inNorm;
        IBrush barBrush = muted
            ? BrushRed
            : enrolling
                ? BrushBlue
                : t.IsBlockedVoiceClamped
                    ? BrushRed
                    : energy > 0.05f ? BrushGreen : BrushBarIdle;

        for (int i = 0; i < _visBars.Length; i++)
        {
            float centerWeight = 1.0f - MathF.Abs(i - 8f) / 9.2f;
            float jitter = energy > 0.04f ? (0.72f + (float)_visRng.NextDouble() * 0.48f) : 0f;
            float target = Math.Clamp(energy * centerWeight * jitter, 0f, 1f);
            _visSmooth[i] = target > _visSmooth[i]
                ? 0.45f * _visSmooth[i] + 0.55f * target
                : 0.78f * _visSmooth[i] + 0.22f * target;

            _visBars[i].Height = 6.0 + _visSmooth[i] * 46.0;
            _visBars[i].Background = _visSmooth[i] > 0.06f ? barBrush : BrushBarIdle;
        }

        for (int i = 0; i < _miniBars.Length; i++)
        {
            float v = _visSmooth[Math.Clamp(i * 2, 0, _visSmooth.Length - 1)];
            _miniBars[i].Height = 5.0 + v * 21.0;
            _miniBars[i].Background = v > 0.06f ? barBrush : BrushBarIdle;
        }

        // 3. Home & Settings Level Meters
        HomeInputDbText.Text = t.InputDb <= -62f ? "Quiet" : $"{t.InputDb:F0} dB";
        HomeOutputDbText.Text = (muted || enrolling || t.OutputDb <= -68f) ? "Silent" : $"{t.OutputDb:F0} dB";
        SetMeterFill(HomeInputMeterTrack, HomeInputMeterFill, inNorm);
        SetMeterFill(HomeOutputMeterTrack, HomeOutputMeterFill, outNorm);

        if (OnboardingView.IsVisible && WizStep2.IsVisible)
        {
            WizMicDbText.Text = t.InputDb <= -62f ? "Quiet" : $"{t.InputDb:F0} dB";
            SetMeterFill(WizMicMeterTrack, WizMicMeterFill, inNorm);
        }

        if (SettingsView.IsVisible && PaneCalibration.IsVisible)
        {
            var m = _controller.Engine.GetMetrics();
            CalLiveStateText.Text = stateText;
            CalLiveStateText.Foreground = dotBrush;
            ValTargetSensText.Text = $"Match {t.TargetSimilarity * 100f:F0}% · Goal {s.TargetVoiceSensitivity * 100f:F0}%";
            ValBlockedThreshText.Text = $"Match {t.BlockedSimilarity * 100f:F0}% · Cut-Off {s.BlockedVoiceThreshold * 100f:F0}%";
            SetMeterFill(TargetSimTrack, TargetSimFill, Math.Clamp(t.TargetSimilarity, 0f, 1f));
            SetMeterFill(BlockedSimTrack, BlockedSimFill, Math.Clamp(t.BlockedSimilarity, 0f, 1f));

            InputDbText.Text = $"{t.InputDb:F0} dB";
            OutputDbText.Text = (muted || enrolling || t.OutputDb <= -68f) ? "Silent" : $"{t.OutputDb:F0} dB";
            SuppressedStatusText.Text = t.IsOtherVoiceSuppressed ? $"-{t.SuppressionReductionDb:F0} dB" : "Quiet";
            AiAgcBadgeText.Text = $"Auto Volume {(t.AgcGainDb >= 0 ? "+" : "")}{t.AgcGainDb:F1} dB";
            EnginePerfFooterText.Text = $"Latency: ~{t.LatencyMs:F0} ms · CPU: {t.CpuUsagePercent:F1}% · Drops: {m.DroppedCaptureFrames} · SIMD: {SimdDsp.SimdCapabilityLabel}";

            SetMeterFill(InputMeterTrack, InputMeterFill, inNorm);
            SetMeterFill(OutputMeterTrack, OutputMeterFill, outNorm);
            SetMeterFill(SuppressedMeterTrack, SuppressedMeterFill, DbToNorm(t.SuppressedOtherDb));
        }

        // 4. Guided Voice Enrollment Progress (single-shot completion guard prevents duplicate async Finish calls!)
        var proc = _controller.Engine.Processor;
        if (proc.IsRecordingEnrollment && !_enrollFinishInFlight)
        {
            _wasRecordingEnrollment = true;
            float elapsed = proc.EnrollmentElapsedSeconds;
            float total = Math.Max(1f, proc.EnrollmentDurationSeconds);
            EnrollProgressBar.Value = proc.EnrollmentProgress * 100.0;
            EnrollTimeText.Text = $"{elapsed:F1}s / {total:F0}s";
            EnrollFinishBtn.IsEnabled = proc.EnrollmentVoicedSeconds >= 3.5f || elapsed >= 6.0f;
            EnrollStatusText.Text = proc.EnrollmentLiveInputDb > -48f
                ? $"Listening privately ({proc.EnrollmentLiveInputDb:F0} dB) · Virtual mic muted..."
                : "Speak clearly into your mic (virtual mic is muted)...";

            if (proc.EnrollmentProgress >= 0.999f)
            {
                CompleteEnrollmentRecording();
            }
        }
        else if (_wasRecordingEnrollment && !proc.IsRecordingEnrollment)
        {
            _wasRecordingEnrollment = false;
        }

        // 5. 10-Second A/B Voice Check Progress
        if (proc.IsRecordingAbTest)
        {
            _wasRecordingAb = true;
            AbProgressBar.Value = proc.AbTestProgress * 100.0;
            AbTimeText.Text = $"{proc.AbTestProgress * 10.0f:F1}s / 10s";
            AbStatusText.Text = "Recording both Normal Mic & PipeDown...";
        }
        else if (_wasRecordingAb)
        {
            _wasRecordingAb = false;
            AbProgressBar.Value = 100;
            AbTimeText.Text = "10.0s / 10s";
            AbStatusText.Text = "Ready! Compare Normal Mic vs With PipeDown below.";
            RecordAbBtn.IsEnabled = true;
            RecordAbBtn.Content = "Record Another 10-Second Test";
            PlayRawBtn.IsEnabled = true;
            PlayCleanBtn.IsEnabled = true;
        }

        // 6. Periodic Linux Mic Health Check (~every 4 seconds, strictly single-flight)
        if (++_healthTickCounter >= 80)
        {
            _healthTickCounter = 0;
            _ = RefreshMicHealthAsync();
        }
    }

    private static float DbToNorm(float db) => Math.Clamp((db + 65f) / 57f, 0f, 1f);

    private static void SetMeterFill(Grid track, Border fill, float norm)
    {
        double w = track.Bounds.Width;
        if (w > 1.0)
            fill.Width = Math.Clamp(norm, 0f, 1f) * w;
    }

    // =========================================================================
    // STATE <-> UI SYNCHRONIZATION
    // =========================================================================
    private void PopulateDeviceDropdowns()
    {
        _isUpdatingUi = true;
        try
        {
            var physicalMics = _controller.CaptureDevices.Where(d => !d.IsVirtualCable && !d.IsMonitor).ToList();
            HomeInputMicCombo.ItemsSource = physicalMics;
            SettingsInputMicCombo.ItemsSource = physicalMics;
            WizardMicCombo.ItemsSource = physicalMics;

            var selectedMic = physicalMics.FirstOrDefault(d =>
                string.Equals(d.Id, _controller.ActiveInputSourceId, StringComparison.Ordinal));
            HomeInputMicCombo.SelectedItem = selectedMic;
            SettingsInputMicCombo.SelectedItem = selectedMic;
            WizardMicCombo.SelectedItem = selectedMic;

            var physicalSinks = _controller.RenderDevices.Where(d => !d.IsVirtualCable).ToList();
            SettingsMonitorSinkCombo.ItemsSource = physicalSinks;
            SettingsMonitorSinkCombo.SelectedItem = physicalSinks.FirstOrDefault(d =>
                string.Equals(d.Id, _controller.ActiveMonitorSinkId, StringComparison.Ordinal));
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SyncAllUiFromState()
    {
        _isUpdatingUi = true;
        try
        {
            var s = _controller.Settings;
            bool muted = _controller.Engine.MicMuted;

            MasterToggleSwitch.IsChecked = s.FilterEnabled;
            BlockedVoiceEnableSwitch.IsChecked = s.BlockedVoiceEnabled;

            QuickMuteBtn.Content = muted ? "Unmute Mic" : "Mute Mic";
            SetButtonClass(QuickMuteBtn, "danger-pill", muted);
            SetButtonClass(QuickMuteBtn, "secondary", !muted);

            MiniMuteBtn.Content = muted ? "Unmute" : "Mute";
            SetButtonClass(MiniMuteBtn, "danger-pill", muted);
            SetButtonClass(MiniMuteBtn, "secondary", !muted);

            MiniModeBtn.Content = s.UniversalVoiceMode ? "Any Voice" : "My Voice";

            WhisperToggleBtn.Content = s.WhisperBoostEnabled ? "Whisper On" : "Whisper";
            SetButtonClass(WhisperToggleBtn, "primary", s.WhisperBoostEnabled);
            SetButtonClass(WhisperToggleBtn, "secondary", !s.WhisperBoostEnabled);

            MiniWhisperBtn.Content = s.WhisperBoostEnabled ? "Whisper On" : "Whisper";
            SetButtonClass(MiniWhisperBtn, "primary", s.WhisperBoostEnabled);
            SetButtonClass(MiniWhisperBtn, "secondary", !s.WhisperBoostEnabled);

            bool monOn = _controller.Engine.MonitorEnabled;
            MonitorToggleBtn.Content = monOn ? "Listening" : "Listen";
            SoundEqListenBtn.Content = monOn ? "Listening" : "Listen";
            SetButtonClass(MonitorToggleBtn, "primary", monOn);
            SetButtonClass(MonitorToggleBtn, "secondary", !monOn);

            SetButtonClass(ModeAnyVoiceBtn, "active", s.UniversalVoiceMode);
            SetButtonClass(ModeMyVoiceBtn, "active", !s.UniversalVoiceMode);
            HomeAnyVoiceSection.IsVisible = s.UniversalVoiceMode;
            HomeMyVoiceSection.IsVisible = !s.UniversalVoiceMode;
            HomeMiddleCardHeader.Text = s.UniversalVoiceMode ? "SHARED PC SOUND" : "VOICE PROFILES";
            HomeMiddleCardLinkBtn.Content = s.UniversalVoiceMode ? "Sound & EQ" : "Voice Match";

            SetButtonClass(PresetPoliteBtn, "active", s.ActivePreset == IsolationPreset.PoliteNod);
            SetButtonClass(PresetSelectiveBtn, "active", s.ActivePreset == IsolationPreset.SelectiveHearing);
            SetButtonClass(PresetMuzzleBtn, "active", s.ActivePreset == IsolationPreset.FullMuzzle);
            LblPresetExplain.Text = s.ActivePreset switch
            {
                IsolationPreset.PoliteNod => s.UniversalVoiceMode
                    ? "Gentle 48 kHz filtering + light Close-Mic Distance Gate (25%)."
                    : "48 kHz DeepFilterNet3 Hybrid + 68% VoxLock INT8 — extra warm and natural.",
                IsolationPreset.FullMuzzle => s.UniversalVoiceMode
                    ? "Maximum 48 kHz DeepFilterNet3 + RNNoise + tight Distance Gate (85%)."
                    : "Strict 100% VoxLock INT8 + RNNoise + Hard Background Clamp.",
                _ => s.UniversalVoiceMode
                    ? "Balanced 48 kHz filtering + Smart Close-Mic Distance Gate (55%)."
                    : "48 kHz DeepFilterNet3 Hybrid + 88% VoxLock INT8 for everyday calls."
            };

            string toneName = s.TonePreset switch
            {
                VoiceTonePreset.WarmPodcast => "Warm Podcast",
                VoiceTonePreset.CrispCallouts => "Crisp Callouts",
                VoiceTonePreset.SmoothDeep => "Smooth & Deep",
                VoiceTonePreset.Custom => "Custom",
                _ => "Natural"
            };
            HomeToneBadgeText.Text = $"· {toneName}";
            CustomEqSummaryText.Text = $"· {toneName}";
            SetToneButtonsActive(s.TonePreset);

            bool hasTarget = _controller.HasUsableTargetProfile();
            TargetProfilePillText.Text = hasTarget ? "Saved" : "Needed";
            TargetProfilePillText.Foreground = hasTarget ? BrushGreen : BrushAmber;
            TargetProfilePill.Background = hasTarget ? BadgeGreenBg : BadgeAmberBg;
            TargetEnrollmentStatusText.Text = hasTarget
                ? $"Recorded {_controller.TargetTse.EnrolledAt:MMM d, h:mm tt} · Voice Lock ready"
                : "Record 6–15s so PipeDown locks onto your voice";
            EnrollTargetBtn.Content = hasTarget ? "Re-record" : "Record";
            ResetTargetProfileBtn.IsVisible = hasTarget;

            bool hasBlocked = _controller.BlockedEmbedding.IsEnrolled;
            int slots = _controller.BlockedEmbedding.VoiceSlotCount;
            BlockedProfilePillText.Text = hasBlocked ? (slots > 1 ? $"{slots} Voices" : "Active") : "Optional";
            BlockedProfilePillText.Foreground = hasBlocked ? BrushRed : BrushMuted;
            BlockedProfilePill.Background = hasBlocked ? BadgeRedBg : BadgeMutedBg;
            BlockedEnrollmentStatusText.Text = hasBlocked
                ? (s.BlockedVoiceEnabled ? "Muted to -∞ dB whenever you aren't talking" : "Saved (currently toggled off)")
                : "Have a nearby speaker talk so PipeDown mutes them";
            EnrollBlockedBtn.Content = hasBlocked ? "Replace" : "Record";
            ResetBlockedProfileBtn.IsVisible = hasBlocked;
            AddBlockedVoiceBtn.IsVisible = hasBlocked && slots < CamPlusPlusEncoder.MaxBlockedVoiceSlots;

            SliderDistanceGate.Value = Math.Round(s.CloseMicDistanceGate * 100f);
            ValDistanceGateText.Text = $"{s.CloseMicDistanceGate * 100f:F0}%";
            SliderTargetSens.Value = Math.Round(s.TargetVoiceSensitivity * 100f);
            SliderBlockedThresh.Value = Math.Round(s.BlockedVoiceThreshold * 100f);

            SetMicTypeButtonsActive(s.MicType);
            SliderEqWarmth.Value = s.EqWarmthDb;
            SliderEqMud.Value = s.EqBodyMudDb;
            SliderEqClarity.Value = s.EqClarityDb;
            SliderEqAir.Value = s.EqAirDb;
            SliderEqDeEss.Value = Math.Round(s.EqDeEsserAmount * 100f);
            UpdateEqLabels(s);

            SliderNeuralIso.Value = Math.Round(s.NeuralVoiceIsolation * 100f);
            ValNeuralIsoText.Text = $"{s.NeuralVoiceIsolation * 100f:F0}%";
            SliderSmoothing.Value = Math.Round(s.VoiceSmoothingAgc * 100f);
            ValSmoothingText.Text = $"{s.VoiceSmoothingAgc * 100f:F0}%";
            SliderSilence.Value = Math.Round(s.SilenceCleanup * 100f);
            ValSilenceText.Text = $"{s.SilenceCleanup * 100f:F0}%";
            SliderGain.Value = s.OutputGainDb;
            ValGainText.Text = $"{(s.OutputGainDb >= 0 ? "+" : "")}{s.OutputGainDb:F1} dB";

            StudioToneSwitch.IsChecked = s.StudioTonePolish;
            SettingsWhisperSwitch.IsChecked = s.WhisperBoostEnabled;
            SettingsScreamTamerSwitch.IsChecked = s.ClutchScreamTamer;
            SettingsClickShaverSwitch.IsChecked = s.KeyboardClickShaver;
            AutoSwitchMicSwitch.IsChecked = s.AutoSwitchWindowsMic;
            GamingBufferSwitch.IsChecked = s.GamingBufferMode;
            EcoIdleSwitch.IsChecked = s.EcoIdleGpuSleep;
            AutostartSwitch.IsChecked = LinuxDesktopServices.IsAutostartEnabled();
            CloseToTraySwitch.IsChecked = s.MinimizeToTrayOnClose;
            ShowOsdSwitch.IsChecked = s.ShowHotkeyOsdOverlay;

            bool virtOk = _controller.VirtualMic is { Success: true };
            bool monFallback = _controller.VirtualMic?.UsingMonitorFallback ?? false;
            VirtualMicAlertBanner.IsVisible = !virtOk || monFallback;
            if (!virtOk)
                VirtualMicAlertText.Text = _controller.VirtualMicError ?? "Virtual mic unavailable (is PipeWire / PulseAudio running?)";
            else if (monFallback)
                VirtualMicAlertText.Text = $"Fallback monitor mode ({_controller.VirtualMic!.SourceName}): module-remap-source unavailable.";

            VirtualMicStatusDetailText.Text = virtOk
                ? (monFallback
                    ? $"Monitor Fallback: {_controller.VirtualMic!.SourceName}"
                    : $"Active: '{LinuxAudioDeviceManager.PipeDownMicName}' ({_controller.VirtualMic!.SourceName})")
                : $"Unavailable: {_controller.VirtualMicError ?? "check pactl"}";
            VirtualMicStatusDetailText.Foreground = (virtOk && !monFallback) ? BrushGreen : BrushAmber;
            AudioServerInfoText.Text = $"Audio server: {_controller.ServerInfo.DisplayLabel}";
            WizVirtualMicTitle.Text = virtOk ? "PipeDown Microphone Ready ✓" : "PipeWire / PulseAudio Not Detected";
            WizVirtualMicSub.Text = virtOk
                ? $"Running on {_controller.ServerInfo.DisplayLabel}. '{LinuxAudioDeviceManager.PipeDownMicName}' is live with zero driver installation."
                : (_controller.VirtualMicError ?? "Make sure pipewire-pulse or pulseaudio and pactl are installed.");

            HotkeyBackendStatusText.Text = !string.IsNullOrWhiteSpace(_controller.PushToTalkWarning)
                ? _controller.PushToTalkWarning!
                : _controller.Hotkeys.BackendStatusLabel;
            HkMicMuteBtn.Content = string.IsNullOrWhiteSpace(s.HotkeyToggleMicMute) ? "None" : s.HotkeyToggleMicMute;
            HkVoiceModeBtn.Content = string.IsNullOrWhiteSpace(s.HotkeyToggleVoiceMode) ? "None" : s.HotkeyToggleVoiceMode;
            HkFilterToggleBtn.Content = string.IsNullOrWhiteSpace(s.HotkeyToggleIsolation) ? "None" : s.HotkeyToggleIsolation;
            HkWhisperBtn.Content = string.IsNullOrWhiteSpace(s.HotkeyToggleWhisperBoost) ? "None" : s.HotkeyToggleWhisperBoost;
            SetButtonClass(MuteBehaviorToggleBtn, "active", s.MicMuteBehavior == MicMuteShortcutBehavior.ToggleMute);
            SetButtonClass(MuteBehaviorHoldMuteBtn, "active", s.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute);
            SetButtonClass(MuteBehaviorHoldTalkBtn, "active", s.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk);

            string ver = LinuxUpdater.GetDisplayVersion();
            AboutVersionText.Text = ver;
            SystemVersionFooterText.Text = $"PipeDown {ver} · Safe Mic Recovery On";
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SetToneButtonsActive(VoiceTonePreset tone)
    {
        SetButtonClass(HomeToneNaturalBtn, "active", tone == VoiceTonePreset.Natural);
        SetButtonClass(HomeToneWarmBtn, "active", tone == VoiceTonePreset.WarmPodcast);
        SetButtonClass(HomeToneCrispBtn, "active", tone == VoiceTonePreset.CrispCallouts);
        SetButtonClass(HomeToneSmoothBtn, "active", tone == VoiceTonePreset.SmoothDeep);

        SetButtonClass(ToneNaturalBtn, "active", tone == VoiceTonePreset.Natural);
        SetButtonClass(ToneWarmBtn, "active", tone == VoiceTonePreset.WarmPodcast);
        SetButtonClass(ToneCrispBtn, "active", tone == VoiceTonePreset.CrispCallouts);
        SetButtonClass(ToneSmoothBtn, "active", tone == VoiceTonePreset.SmoothDeep);
    }

    private void SetMicTypeButtonsActive(MicrophoneType type)
    {
        SetButtonClass(MicHeadsetBtn, "active", type == MicrophoneType.Headset);
        SetButtonClass(MicCondenserBtn, "active", type == MicrophoneType.Condenser);
        SetButtonClass(MicDynamicBtn, "active", type == MicrophoneType.Dynamic);
        SetButtonClass(MicLaptopBtn, "active", type == MicrophoneType.LaptopWebcam);
    }

    private void UpdateEqLabels(FilterSettings s)
    {
        ValEqWarmthText.Text = $"{(s.EqWarmthDb >= 0 ? "+" : "")}{s.EqWarmthDb:F1} dB";
        ValEqMudText.Text = $"{(s.EqBodyMudDb >= 0 ? "+" : "")}{s.EqBodyMudDb:F1} dB";
        ValEqClarityText.Text = $"{(s.EqClarityDb >= 0 ? "+" : "")}{s.EqClarityDb:F1} dB";
        ValEqAirText.Text = $"{(s.EqAirDb >= 0 ? "+" : "")}{s.EqAirDb:F1} dB";
        ValEqDeEssText.Text = $"{s.EqDeEsserAmount * 100f:F0}%";
    }

    private static void SetButtonClass(Control ctrl, string className, bool present)
    {
        if (present)
        {
            if (!ctrl.Classes.Contains(className))
                ctrl.Classes.Add(className);
        }
        else
        {
            ctrl.Classes.Remove(className);
        }
    }

    // =========================================================================
    // NAVIGATION, MINI BAR & ONBOARDING
    // =========================================================================
    private void SetMiniBarMode(bool enable)
    {
        _isMiniBarMode = enable;
        MiniBarShell.IsVisible = enable;
        FullAppShellGrid.IsVisible = !enable;
        Topmost = enable;

        if (enable)
        {
            MinHeight = 64;
            MinWidth = 420;
            Height = 68;
            Width = 460;
        }
        else
        {
            MinHeight = 600;
            MinWidth = 460;
            Width = 520;
            Height = 730;
        }
    }

    private void ToggleMiniBarBtn_Click(object? sender, RoutedEventArgs e) => SetMiniBarMode(!_isMiniBarMode);
    private void OpenSettingsBtn_Click(object? sender, RoutedEventArgs e) => ShowSettingsTab(0);
    private void OpenAboutBtn_Click(object? sender, RoutedEventArgs e) => ShowSettingsTab(5);

    private void HomeMiddleCardLinkBtn_Click(object? sender, RoutedEventArgs e)
        => ShowSettingsTab(_controller.Settings.UniversalVoiceMode ? 1 : 0);

    private void CloseSettingsViewBtn_Click(object? sender, RoutedEventArgs e)
    {
        SettingsView.IsVisible = false;
        OnboardingView.IsVisible = false;
        HomeView.IsVisible = true;
        HeaderHomeLeft.IsVisible = true;
        HeaderSettingsLeft.IsVisible = false;
        HeaderSettingsTitle.IsVisible = false;
        HeaderOnboardingLeft.IsVisible = false;
        HeaderOnboardingDots.IsVisible = false;
        _recordingHotkeyAction = null;
    }

    private void ShowSettingsTab(int idx)
    {
        HomeView.IsVisible = false;
        OnboardingView.IsVisible = false;
        SettingsView.IsVisible = true;
        HeaderHomeLeft.IsVisible = false;
        HeaderSettingsLeft.IsVisible = true;
        HeaderSettingsTitle.IsVisible = true;
        HeaderOnboardingLeft.IsVisible = false;
        HeaderOnboardingDots.IsVisible = false;

        PaneCalibration.IsVisible = idx == 0;
        PaneSound.IsVisible = idx == 1;
        PaneDevices.IsVisible = idx == 2;
        PaneShortcuts.IsVisible = idx == 3;
        PaneSystem.IsVisible = idx == 4;
        PaneAbout.IsVisible = idx == 5;

        SetButtonClass(TabVoiceBtn, "active", idx == 0);
        SetButtonClass(TabSoundBtn, "active", idx == 1);
        SetButtonClass(TabDevicesBtn, "active", idx == 2);
        SetButtonClass(TabShortcutsBtn, "active", idx == 3);
        SetButtonClass(TabSystemBtn, "active", idx == 4);
        SetButtonClass(TabAboutBtn, "active", idx == 5);
    }

    private void SettingsTabBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tagStr } && int.TryParse(tagStr, out int idx))
            ShowSettingsTab(idx);
    }

    private void ShowOnboardingView(int step)
    {
        _wizardStep = Math.Clamp(step, 1, 4);
        HomeView.IsVisible = false;
        SettingsView.IsVisible = false;
        OnboardingView.IsVisible = true;
        HeaderHomeLeft.IsVisible = false;
        HeaderSettingsLeft.IsVisible = false;
        HeaderSettingsTitle.IsVisible = false;
        HeaderOnboardingLeft.IsVisible = true;
        HeaderOnboardingDots.IsVisible = true;

        WizStep1.IsVisible = _wizardStep == 1;
        WizStep2.IsVisible = _wizardStep == 2;
        WizStep3.IsVisible = _wizardStep == 3;
        WizStep4.IsVisible = _wizardStep == 4;

        WizDot1.Fill = _wizardStep == 1 ? BrushBlue : BrushBarIdle;
        WizDot2.Fill = _wizardStep == 2 ? BrushBlue : BrushBarIdle;
        WizDot3.Fill = _wizardStep == 3 ? BrushBlue : BrushBarIdle;
        WizDot4.Fill = _wizardStep == 4 ? BrushBlue : BrushBarIdle;
    }

    private void LaunchOnboardingWizardBtn_Click(object? sender, RoutedEventArgs e) => ShowOnboardingView(1);
    private void WizStep1NextBtn_Click(object? sender, RoutedEventArgs e) => ShowOnboardingView(2);
    private void WizStep2NextBtn_Click(object? sender, RoutedEventArgs e) => ShowOnboardingView(3);
    private void WizStep3NextBtn_Click(object? sender, RoutedEventArgs e) => ShowOnboardingView(4);
    private void WizBackBtn_Click(object? sender, RoutedEventArgs e) => ShowOnboardingView(_wizardStep - 1);

    private void WizUseAnyVoiceBtn_Click(object? sender, RoutedEventArgs e)
    {
        _controller.SetUniversalMode(true);
        ShowOnboardingView(4);
    }

    private void SkipOnboardingBtn_Click(object? sender, RoutedEventArgs e) => FinishOnboarding(openTest: false);
    private void WizFinishBtn_Click(object? sender, RoutedEventArgs e) => FinishOnboarding(openTest: false);
    private void WizFinishAndTestBtn_Click(object? sender, RoutedEventArgs e) => FinishOnboarding(openTest: true);

    private void FinishOnboarding(bool openTest)
    {
        _controller.Settings.HasCompletedOnboarding = true;
        _controller.Settings.HasCompletedSetupGuide = true;
        _controller.SaveAndApplySettings();
        CloseSettingsViewBtn_Click(null, new RoutedEventArgs());
        if (openTest)
            TestVoiceSheet.IsVisible = true;
    }

    // =========================================================================
    // HOME & PRESET CONTROLS
    // =========================================================================
    private void MasterToggleSwitch_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.SetFilterEnabled(MasterToggleSwitch.IsChecked ?? true);
    }

    private void QuickMuteBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.SetMicMuted(!_controller.Engine.MicMuted);

    private void MiniModeBtn_Click(object? sender, RoutedEventArgs e)
    {
        var res = _controller.TrySetUniversalMode(!_controller.Settings.UniversalVoiceMode);
        if (!res.Success && !string.IsNullOrWhiteSpace(res.Error))
            ShowInfoBanner("My Voice Unavailable", res.Error!, null, null);
    }

    private void ModeAnyVoiceBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.SetUniversalMode(true);

    private void ModeMyVoiceBtn_Click(object? sender, RoutedEventArgs e)
    {
        var res = _controller.TrySetUniversalMode(false);
        if (!res.Success)
        {
            ShowInfoBanner("Record My Voice First", res.Error ?? "Record a 6–15s voice sample to unlock My Voice mode.", null, null);
            OpenEnrollmentModal(EnrollmentRole.TargetKeep, appendSlot: false);
        }
    }

    private void PresetPoliteBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.ApplyPreset(IsolationPreset.PoliteNod);

    private void PresetSelectiveBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.ApplyPreset(IsolationPreset.SelectiveHearing);

    private void PresetMuzzleBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.ApplyPreset(IsolationPreset.FullMuzzle);

    private void TonePresetBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<VoiceTonePreset>(tag, out var tone))
            _controller.ApplyTonePreset(tone);
    }

    private void WhisperToggleBtn_Click(object? sender, RoutedEventArgs e)
        => _controller.SetWhisperBoost(!_controller.Settings.WhisperBoostEnabled);

    private void MonitorToggleBtn_Click(object? sender, RoutedEventArgs e)
    {
        _controller.Engine.MonitorEnabled = !_controller.Engine.MonitorEnabled;
        SyncAllUiFromState();
    }

    private void BlockedVoiceEnableSwitch_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.Settings.BlockedVoiceEnabled = BlockedVoiceEnableSwitch.IsChecked ?? true;
        _controller.SaveAndApplySettings();
    }

    // =========================================================================
    // PRIVATE ENROLLMENT MODAL (MY VOICE & BLOCKED VOICE)
    // =========================================================================
    private void StartTargetEnrollmentBtn_Click(object? sender, RoutedEventArgs e)
        => OpenEnrollmentModal(EnrollmentRole.TargetKeep, appendSlot: false);

    private void StartBlockedEnrollmentBtn_Click(object? sender, RoutedEventArgs e)
        => OpenEnrollmentModal(EnrollmentRole.BlockedMute, appendSlot: false);

    private void AddBlockedEnrollmentBtn_Click(object? sender, RoutedEventArgs e)
        => OpenEnrollmentModal(EnrollmentRole.BlockedMute, appendSlot: true);

    private void OpenEnrollmentModal(EnrollmentRole role, bool appendSlot)
    {
        _modalEnrollRole = role;
        _modalAppendBlockedSlot = appendSlot;
        _enrollFinishInFlight = false;
        _activeEnrollSessionId = 0;

        EnrollModalTitle.Text = role == EnrollmentRole.TargetKeep
            ? "Record My Voice"
            : (appendSlot ? "Add Another Blocked Voice" : "Record Blocked Voice");
        EnrollModalSubtitle.Text = role == EnrollmentRole.TargetKeep
            ? "Read the paragraph below at your normal desk distance for 6–15 seconds. Your virtual mic stays completely muted while recording."
            : "Stay quiet at your PC while the nearby person speaks from their own desk for 6–15 seconds. Your virtual mic stays muted.";
        EnrollPromptText.Text = role == EnrollmentRole.TargetKeep
            ? TargetPrompts[_promptIndex % TargetPrompts.Length]
            : BlockedPrompts[_promptIndex % BlockedPrompts.Length];
        EnrollProgressBar.Value = 0;
        EnrollTimeText.Text = "0.0s / 15s";
        EnrollStatusText.Text = "Click Start Recording when ready";
        EnrollStartBtn.IsEnabled = true;
        EnrollFinishBtn.IsEnabled = false;
        EnrollmentModal.IsVisible = true;
    }

    private void ShuffleEnrollPromptBtn_Click(object? sender, RoutedEventArgs e)
    {
        _promptIndex++;
        EnrollPromptText.Text = _modalEnrollRole == EnrollmentRole.TargetKeep
            ? TargetPrompts[_promptIndex % TargetPrompts.Length]
            : BlockedPrompts[_promptIndex % BlockedPrompts.Length];
    }

    private void EnrollStartBtn_Click(object? sender, RoutedEventArgs e)
    {
        var (started, sessionId, err) = _controller.Engine.StartPrivateEnrollment(_modalEnrollRole, 15.0f, _modalAppendBlockedSlot);
        if (!started)
        {
            EnrollStatusText.Text = err ?? "Could not start private voice recording.";
            return;
        }

        _activeEnrollSessionId = sessionId;
        _enrollFinishInFlight = false;
        EnrollStartBtn.IsEnabled = false;
        EnrollFinishBtn.IsEnabled = false;
        EnrollStatusText.Text = "Listening privately (virtual mic muted)...";
    }

    private void EnrollFinishBtn_Click(object? sender, RoutedEventArgs e) => CompleteEnrollmentRecording();

    private void CompleteEnrollmentRecording()
    {
        if (_enrollFinishInFlight || _activeEnrollSessionId <= 0)
            return;

        _enrollFinishInFlight = true;
        long sessionId = _activeEnrollSessionId;
        EnrollStartBtn.IsEnabled = false;
        EnrollFinishBtn.IsEnabled = false;
        EnrollStatusText.Text = "Analyzing voiceprint privately on CPU...";

        _ = Task.Run(() =>
        {
            var res = _controller.Engine.FinishPrivateEnrollment(sessionId);
            Dispatcher.UIThread.Post(() =>
            {
                _enrollFinishInFlight = false;
                // Strictly reject stale async completions if user canceled mid-analysis!
                if (res.WasStale || sessionId != _activeEnrollSessionId)
                    return;

                _activeEnrollSessionId = 0;
                if (res.Success)
                {
                    _controller.SaveCompletedEnrollment(res.Role, res.TargetTse, res.Embedding);
                    EnrollmentModal.IsVisible = false;
                    ShowInfoBanner("Voice Saved", res.Message, null, null);
                }
                else
                {
                    EnrollStatusText.Text = res.Message;
                    EnrollStartBtn.IsEnabled = true;
                }
            });
        });
    }

    private void CancelEnrollBtn_Click(object? sender, RoutedEventArgs e)
    {
        _activeEnrollSessionId = 0;
        _enrollFinishInFlight = false;
        _controller.Engine.CancelPrivateEnrollment();
        EnrollmentModal.IsVisible = false;
    }

    private void ResetTargetEnrollmentBtn_Click(object? sender, RoutedEventArgs e) => _controller.DeleteTargetVoice();
    private void ResetBlockedEnrollmentBtn_Click(object? sender, RoutedEventArgs e) => _controller.DeleteBlockedVoice();

    // =========================================================================
    // 10-SECOND A/B TEST SHEET
    // =========================================================================
    private void OpenTestSheetBtn_Click(object? sender, RoutedEventArgs e) => TestVoiceSheet.IsVisible = true;

    private void CloseTestSheetBtn_Click(object? sender, RoutedEventArgs e)
    {
        _controller.Engine.Processor.CancelAbTestRecording();
        _controller.Engine.StopAudioClip();
        TestVoiceSheet.IsVisible = false;
    }

    private void RecordAbBtn_Click(object? sender, RoutedEventArgs e)
    {
        _controller.Engine.StopAudioClip();
        RecordAbBtn.IsEnabled = false;
        PlayRawBtn.IsEnabled = false;
        PlayCleanBtn.IsEnabled = false;
        AbProgressBar.Value = 0;
        _controller.Engine.Processor.StartAbTestRecording(10.0f);
    }

    private void PlayRawBtn_Click(object? sender, RoutedEventArgs e)
    {
        var (raw, _) = _controller.Engine.Processor.GetAbTestBuffers();
        if (raw != null)
            _controller.Engine.PlayAudioClip(raw);
    }

    private void PlayCleanBtn_Click(object? sender, RoutedEventArgs e)
    {
        var (_, clean) = _controller.Engine.Processor.GetAbTestBuffers();
        if (clean != null)
            _controller.Engine.PlayAudioClip(clean);
    }

    // =========================================================================
    // SETTINGS: CALIBRATION, SOUND, EQ, DEVICES, SHORTCUTS, SYSTEM
    // =========================================================================
    private void DistanceGateSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.Settings.CloseMicDistanceGate = (float)(SliderDistanceGate.Value / 100.0);
        ValDistanceGateText.Text = $"{SliderDistanceGate.Value:F0}%";
        _controller.SaveAndApplySettings();
    }

    private void CalibrationSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.Settings.TargetVoiceSensitivity = (float)(SliderTargetSens.Value / 100.0);
        _controller.Settings.BlockedVoiceThreshold = (float)(SliderBlockedThresh.Value / 100.0);
        _controller.SaveAndApplySettings();
    }

    private void AutoTuneThresholdsBtn_Click(object? sender, RoutedEventArgs e)
    {
        var cal = _controller.Engine.Processor.ComputeRecommendedThresholds();
        if (!cal.Calibrated)
        {
            ShowInfoBanner("Auto-Tune", "Record My Voice first so PipeDown can calibrate your voice matching thresholds.", null, null);
            return;
        }
        _controller.Settings.TargetVoiceSensitivity = cal.TargetSens;
        _controller.Settings.BlockedVoiceThreshold = cal.BlockedThresh;
        _controller.SaveAndApplySettings();
        ShowInfoBanner("Auto-Tune Complete", $"Set My Voice Pickup to {cal.TargetSens * 100f:F0}% and Blocked Cut-Off to {cal.BlockedThresh * 100f:F0}%.", null, null);
    }

    private void MicTypeBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<MicrophoneType>(tag, out var micType))
        {
            _controller.Settings.MicType = micType;
            _controller.SaveAndApplySettings();
        }
    }

    private void ToggleCustomEqDrawerBtn_Click(object? sender, RoutedEventArgs e)
    {
        CustomEqDrawerPanel.IsVisible = !CustomEqDrawerPanel.IsVisible;
        ToggleCustomEqDrawerBtn.Content = CustomEqDrawerPanel.IsVisible ? "Hide Manual EQ ▴" : "Tune Manually ▾";
    }

    private void ResetCustomEqBtn_Click(object? sender, RoutedEventArgs e) => _controller.ApplyTonePreset(VoiceTonePreset.Natural);

    private void CustomEqSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        var s = _controller.Settings;
        s.TonePreset = VoiceTonePreset.Custom;
        s.EqWarmthDb = (float)Math.Round(SliderEqWarmth.Value, 1);
        s.EqBodyMudDb = (float)Math.Round(SliderEqMud.Value, 1);
        s.EqClarityDb = (float)Math.Round(SliderEqClarity.Value, 1);
        s.EqAirDb = (float)Math.Round(SliderEqAir.Value, 1);
        s.EqDeEsserAmount = (float)(SliderEqDeEss.Value / 100.0);
        UpdateEqLabels(s);
        _controller.SaveAndApplySettings();
    }

    private void DspSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        var s = _controller.Settings;
        s.ActivePreset = IsolationPreset.Custom;
        s.NeuralVoiceIsolation = (float)(SliderNeuralIso.Value / 100.0);
        s.VoiceSmoothingAgc = (float)(SliderSmoothing.Value / 100.0);
        s.SilenceCleanup = (float)(SliderSilence.Value / 100.0);
        s.OutputGainDb = (float)Math.Round(SliderGain.Value, 1);
        _controller.SaveAndApplySettings();
    }

    private void DspToggle_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        var s = _controller.Settings;
        s.StudioTonePolish = StudioToneSwitch.IsChecked ?? true;
        s.ClutchScreamTamer = SettingsScreamTamerSwitch.IsChecked ?? true;
        s.KeyboardClickShaver = SettingsClickShaverSwitch.IsChecked ?? true;
        s.GamingBufferMode = GamingBufferSwitch.IsChecked ?? true;
        s.EcoIdleGpuSleep = EcoIdleSwitch.IsChecked ?? true;
        s.MinimizeToTrayOnClose = CloseToTraySwitch.IsChecked ?? true;
        s.ShowHotkeyOsdOverlay = ShowOsdSwitch.IsChecked ?? true;
        _controller.SaveAndApplySettings();
    }

    private void SettingsWhisperSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.SetWhisperBoost(SettingsWhisperSwitch.IsChecked ?? false);
    }

    private void HomeInputMicCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (HomeInputMicCombo.SelectedItem is AudioDeviceInfo dev)
        {
            Interlocked.Increment(ref _deviceGeneration);
            _controller.SelectInputMicrophone(dev);
        }
    }

    private void SettingsInputMicCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (SettingsInputMicCombo.SelectedItem is AudioDeviceInfo dev)
        {
            Interlocked.Increment(ref _deviceGeneration);
            _controller.SelectInputMicrophone(dev);
        }
    }

    private void WizardMicCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (WizardMicCombo.SelectedItem is AudioDeviceInfo dev)
        {
            Interlocked.Increment(ref _deviceGeneration);
            _controller.SelectInputMicrophone(dev);
        }
    }

    private void SettingsMonitorSinkCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.SelectMonitorSink(SettingsMonitorSinkCombo.SelectedItem as AudioDeviceInfo);
    }

    private void RefreshDevicesBtn_Click(object? sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _deviceGeneration);
        _controller.RefreshDevicesAndStartIfNeeded(restartEngine: false);
    }

    private void RecreateVirtualMicBtn_Click(object? sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _deviceGeneration);
        _controller.EnsureVirtualMicReady();
        _controller.RefreshDevicesAndStartIfNeeded(restartEngine: true);
    }

    private void AutoSwitchMicSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _controller.SetAutoSwitchDefaultMic(AutoSwitchMicSwitch.IsChecked ?? true);
    }

    private void RestoreRealMicBtn_Click(object? sender, RoutedEventArgs e) => _controller.RestoreRealMicNow();

    /// <summary>
    /// Single-flight, cancellation-aware, device-generation-validated mic health refresh.
    /// Never overlaps concurrent `pactl` probes and never publishes stale results after a device switch.
    /// </summary>
    private async Task RefreshMicHealthAsync()
    {
        if (_windowCloseCts.IsCancellationRequested)
            return;
        if (Interlocked.CompareExchange(ref _micHealthInFlight, 1, 0) != 0)
            return;

        long capturedGen = Volatile.Read(ref _deviceGeneration);
        var ct = _windowCloseCts.Token;

        try
        {
            var (phys, virt) = await Task.Run(() => _controller.CheckMicHealth(), ct);
            if (ct.IsCancellationRequested || capturedGen != Volatile.Read(ref _deviceGeneration))
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || capturedGen != Volatile.Read(ref _deviceGeneration))
                    return;

                bool needsFix = phys.NeedsFix || virt.NeedsFix;
                MicHealthBanner.IsVisible = needsFix;
                if (needsFix)
                    MicHealthBannerText.Text = phys.NeedsFix ? phys.Summary : virt.Summary;
                MicHealthDetailText.Text = $"{phys.Summary}  ·  {virt.Summary}";
            });
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            Volatile.Write(ref _micHealthInFlight, 0);
        }
    }

    private void FixMicHealthBtn_Click(object? sender, RoutedEventArgs e)
    {
        _controller.FixMicHealth();
        _ = RefreshMicHealthAsync();
    }

    // Shortcuts (Wayland CLI copy + X11 live key recorder)
    private async void CopyCliCmdBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd })
        {
            await CopyTextReliableAsync(cmd);
            ShowInfoBanner("Copied Shortcut Command", $"`{cmd}` copied to clipboard — paste into your desktop/WM shortcut settings.", null, null);
        }
    }

    private void HotkeyRecordBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } btn && Enum.TryParse<HotkeyAction>(tag, out var action))
        {
            _recordingHotkeyAction = action;
            btn.Content = "Press keys...";
        }
    }

    private void HotkeyClearBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<HotkeyAction>(tag, out var action))
        {
            SetHotkeyString(action, "");
            _recordingHotkeyAction = null;
        }
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_recordingHotkeyAction == null)
            return;

        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            _recordingHotkeyAction = null;
            SyncAllUiFromState();
            return;
        }

        var parts = new List<string>();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Super");
        parts.Add(e.Key.ToString());

        string combo = string.Join('+', parts);
        var act = _recordingHotkeyAction.Value;
        _recordingHotkeyAction = null;
        SetHotkeyString(act, combo);
    }

    private void SetHotkeyString(HotkeyAction action, string combo)
    {
        var s = _controller.Settings;
        switch (action)
        {
            case HotkeyAction.ToggleMicMute: s.HotkeyToggleMicMute = combo; break;
            case HotkeyAction.ToggleVoiceMode: s.HotkeyToggleVoiceMode = combo; break;
            case HotkeyAction.ToggleIsolation: s.HotkeyToggleIsolation = combo; break;
            case HotkeyAction.ToggleWhisperBoost: s.HotkeyToggleWhisperBoost = combo; break;
        }
        _controller.ApplyHotkeyBindings();
        _controller.SaveAndApplySettings();
    }

    private void MuteBehaviorBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<MicMuteShortcutBehavior>(tag, out var beh))
        {
            _controller.Settings.MicMuteBehavior = beh;
            _controller.ApplyHotkeyBindings();
            _controller.SaveAndApplySettings();
            if (!string.IsNullOrWhiteSpace(_controller.PushToTalkWarning))
                ShowInfoBanner("Push-to-Talk Muted Safely", _controller.PushToTalkWarning!, null, null);
        }
    }

    // System, Autostart, Backup, Logs, Updates, Quit
    private void AutostartSwitch_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        bool on = AutostartSwitch.IsChecked ?? false;
        _controller.Settings.StartWithWindows = on;
        LinuxDesktopServices.SetAutostartEnabled(on);
        _controller.SaveAndApplySettings();
    }

    private async void ExportProfileBtn_Click(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null) return;

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save PipeDown Backup",
            SuggestedFileName = $"PipeDown-Backup-{DateTime.Now:yyyyMMdd}.pipedown",
            DefaultExtension = "pipedown"
        });
        if (file == null) return;

        string? localPath = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath)) return;

        var res = AppStorage.ExportProfileBackup(localPath);
        ShowInfoBanner(res.Success ? "Backup Saved" : "Backup Error", res.Message, null, null);
    }

    private async void ImportProfileBtn_Click(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null) return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load PipeDown Backup",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("PipeDown Backup") { Patterns = ["*.pipedown", "*.zip"] }]
        });
        if (files.Count == 0) return;

        string? localPath = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath)) return;

        var res = AppStorage.ImportProfileBackup(localPath);
        if (res.Success)
            _controller.ReloadAllFromStorage();
        ShowInfoBanner(res.Success ? "Backup Restored" : "Import Error", res.Message, null, null);
    }

    private void ViewLogBtn_Click(object? sender, RoutedEventArgs e)
    {
        string path = LinuxDiagnosticLogger.LogFilePath;
        if (!File.Exists(path))
            LinuxDiagnosticLogger.Info("Diagnostic log opened by user.");
        LinuxDesktopServices.OpenUrlOrFile(path);
    }

    private async void CopyDiagReportBtn_Click(object? sender, RoutedEventArgs e)
    {
        string report = LinuxDiagnosticLogger.BuildDiagnosticReport(
            _controller.Engine, _controller.Settings, _controller.CaptureDevices, _controller.RenderDevices);
        bool ok = await CopyTextReliableAsync(report);
        ShowInfoBanner(ok ? "Diagnostic Report Copied" : "Clipboard Unavailable",
            ok ? "PII-scrubbed Linux diagnostic report copied to clipboard." : "Open View Log to inspect pipedown.log directly.",
            null, null);
    }

    private async void SendDiagGitHubBtn_Click(object? sender, RoutedEventArgs e)
    {
        string report = LinuxDiagnosticLogger.BuildDiagnosticReport(
            _controller.Engine, _controller.Settings, _controller.CaptureDevices, _controller.RenderDevices);
        bool copied = await CopyTextReliableAsync(report);
        string url = LinuxDiagnosticLogger.BuildPreFilledGitHubIssueUrl(report, copiedToClipboard: copied);
        LinuxDesktopServices.OpenUrlOrFile(url);
    }

    private async void CheckUpdatesBtn_Click(object? sender, RoutedEventArgs e) => await CheckUpdatesAsync(userInitiated: true);

    private async Task CheckUpdatesAsync(bool userInitiated)
    {
        if (userInitiated)
        {
            CheckUpdatesBtn.IsEnabled = false;
            LblUpdateStatus.Text = "Checking GitHub Releases...";
        }

        var res = await LinuxUpdater.CheckForUpdateAsync(_windowCloseCts.Token);
        if (_windowCloseCts.IsCancellationRequested)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            CheckUpdatesBtn.IsEnabled = true;
            if (!res.Success)
            {
                LblUpdateStatus.Text = $"Check failed: {res.ErrorMessage}";
                return;
            }

            if (res.IsUpdateAvailable)
            {
                LblUpdateStatus.Text = $"New Linux release {res.LatestTag} available!";
                ShowInfoBanner($"PipeDown {res.LatestTag} Available",
                    "Download the latest .deb package from GitHub Releases.",
                    "Download", res.ReleaseUrl);
            }
            else
            {
                LblUpdateStatus.Text = $"PipeDown {res.CurrentDisplayVersion} · Up to date";
            }
        });
    }

    private void ShowInfoBanner(string title, string sub, string? actionLabel, string? actionUrl)
    {
        InfoBannerTitle.Text = title;
        InfoBannerSub.Text = sub;
        _pendingBannerUrl = actionUrl;
        InfoBannerActionBtn.IsVisible = !string.IsNullOrWhiteSpace(actionLabel) && !string.IsNullOrWhiteSpace(actionUrl);
        if (!string.IsNullOrWhiteSpace(actionLabel))
            InfoBannerActionBtn.Content = actionLabel;
        InfoToastBanner.IsVisible = true;
    }

    private void InfoBannerActionBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_pendingBannerUrl))
            LinuxDesktopServices.OpenUrlOrFile(_pendingBannerUrl);
    }

    private void DismissInfoBannerBtn_Click(object? sender, RoutedEventArgs e) => InfoToastBanner.IsVisible = false;

    private async Task<bool> CopyTextReliableAsync(string text)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null)
            {
                await clip.SetTextAsync(text);
                return true;
            }
        }
        catch { }

        return LinuxDesktopServices.TryCopyTextCliFallback(text);
    }

    private void OpenWebsiteBtn_Click(object? sender, RoutedEventArgs e) => LinuxDesktopServices.OpenUrlOrFile("https://timothyhoogland.com");
    private void OpenGitHubBtn_Click(object? sender, RoutedEventArgs e) => LinuxDesktopServices.OpenUrlOrFile("https://github.com/houseofbugs/PipeDown");
    private void OpenLicensesBtn_Click(object? sender, RoutedEventArgs e)
    {
        string noticePath = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.txt");
        if (File.Exists(noticePath))
            LinuxDesktopServices.OpenUrlOrFile(noticePath);
        else
            LinuxDesktopServices.OpenUrlOrFile("https://github.com/houseofbugs/PipeDown/blob/main/THIRD_PARTY_NOTICES.txt");
    }

    private void FullExitBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is App app && Application.Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            app.QuitApplication(_controller, desktop);
        }
        else
        {
            AllowRealClose();
            _controller.EmergencyCleanup();
            Close();
        }
    }
}
