using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PipeDown.Audio;
using PipeDown.Dsp;
using PipeDown.Services;
using Forms = System.Windows.Forms;

namespace PipeDown;

public partial class MainWindow : Window
{
    private const int VisualizerBarCount = 17;

    private static readonly System.Windows.Media.Color AppleGreen = System.Windows.Media.Color.FromRgb(48, 209, 88);
    private static readonly System.Windows.Media.Color AppleBlue = System.Windows.Media.Color.FromRgb(10, 132, 255);
    private static readonly System.Windows.Media.Color AppleRed = System.Windows.Media.Color.FromRgb(255, 69, 58);
    private static readonly System.Windows.Media.Color AppleAmber = System.Windows.Media.Color.FromRgb(255, 159, 10);
    private static readonly System.Windows.Media.Color AppleMuted = System.Windows.Media.Color.FromRgb(142, 142, 147);
    private static readonly System.Windows.Media.Color AppleSubtleGray = System.Windows.Media.Color.FromRgb(99, 99, 102);
    private static readonly System.Windows.Media.Color AppleIdleBar = System.Windows.Media.Color.FromRgb(58, 58, 60);
    private static readonly System.Windows.Media.Color AppleEcoCyan = System.Windows.Media.Color.FromRgb(100, 210, 255);

    // Pre-frozen brushes for zero-GC 30 FPS telemetry rendering
    private static readonly SolidColorBrush BrushGreen = FreezeBrush(AppleGreen);
    private static readonly SolidColorBrush BrushBlue = FreezeBrush(AppleBlue);
    private static readonly SolidColorBrush BrushRed = FreezeBrush(AppleRed);
    private static readonly SolidColorBrush BrushAmber = FreezeBrush(AppleAmber);
    private static readonly SolidColorBrush BrushMuted = FreezeBrush(AppleMuted);
    private static readonly SolidColorBrush BrushSubtleGray = FreezeBrush(AppleSubtleGray);
    private static readonly SolidColorBrush BrushIdleBar = FreezeBrush(AppleIdleBar);
    private static readonly SolidColorBrush BrushEcoCyan = FreezeBrush(AppleEcoCyan);

    private static readonly SolidColorBrush BadgeBgGreen = FreezeBrush(System.Windows.Media.Color.FromArgb(36, 48, 209, 88));
    private static readonly SolidColorBrush BadgeBorderGreen = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 48, 209, 88));
    private static readonly SolidColorBrush BadgeBgBlue = FreezeBrush(System.Windows.Media.Color.FromArgb(36, 10, 132, 255));
    private static readonly SolidColorBrush BadgeBorderBlue = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 10, 132, 255));
    private static readonly SolidColorBrush BadgeBgRed = FreezeBrush(System.Windows.Media.Color.FromArgb(36, 255, 69, 58));
    private static readonly SolidColorBrush BadgeBorderRed = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 255, 69, 58));
    private static readonly SolidColorBrush BadgeBgAmber = FreezeBrush(System.Windows.Media.Color.FromArgb(36, 255, 159, 10));
    private static readonly SolidColorBrush BadgeBorderAmber = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 255, 159, 10));
    private static readonly SolidColorBrush BadgeBgMuted = FreezeBrush(System.Windows.Media.Color.FromArgb(34, 142, 142, 147));
    private static readonly SolidColorBrush BadgeBorderMuted = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 142, 142, 147));
    private static readonly SolidColorBrush BadgeBgEco = FreezeBrush(System.Windows.Media.Color.FromArgb(30, 100, 210, 255));
    private static readonly SolidColorBrush BadgeBorderEco = FreezeBrush(System.Windows.Media.Color.FromArgb(72, 100, 210, 255));

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly AudioEngine _audioEngine = new();
    private readonly DispatcherTimer _uiTimer;

    private FilterSettings _settings = new();
    private NeuralVoiceEnrollment _targetTseEnrollment = new();
    private SpeakerEmbeddingProfile _targetEmbedding = new();
    private SpeakerEmbeddingProfile _blockedEmbedding = new();

    private List<AudioDeviceInfo> _captureDevices = [];
    private List<AudioDeviceInfo> _renderDevices = [];
    private AudioDeviceInfo? _defaultHeadphones;

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayOpenItem;
    private Forms.ToolStripMenuItem? _trayMicMuteItem;
    private Forms.ToolStripMenuItem? _trayToggleItem;
    private Forms.ToolStripMenuItem? _trayModeAnyVoiceItem;
    private Forms.ToolStripMenuItem? _trayModeMyVoiceItem;
    private Forms.ToolStripMenuItem? _trayMiniBarItem;
    private Forms.ToolStripMenuItem? _trayPresetPoliteItem;
    private Forms.ToolStripMenuItem? _trayPresetSelectiveItem;
    private Forms.ToolStripMenuItem? _trayPresetMuzzleItem;
    private Forms.ToolStripMenuItem? _trayBlockedClampItem;
    private Forms.ToolStripMenuItem? _trayWhisperItem;
    private Forms.ToolStripMenuItem? _trayMicMenu;
    private Forms.ToolStripMenuItem? _trayAboutItem;
    private Forms.ToolStripMenuItem? _trayViewLogItem;
    private Forms.ToolStripMenuItem? _trayUpdateItem;
    private Forms.ToolStripMenuItem? _trayExitItem;
    private System.Drawing.Icon? _iconActive;
    private System.Drawing.Icon? _iconBypassed;

    private bool _forceExit;
    private bool _suppressUiEvents;
    private bool _isInstallingVbCable;
    private Action? _darkDialogPrimaryAction;
    private readonly string? _startupRecoveryMessage;

    private readonly GlobalHotkeyManager _hotkeyManager = new();
    private OsdOverlayWindow? _osdWindow;
    private HotkeyAction? _recordingHotkeyTarget;
    private readonly DateTime _appLaunchUtc = DateTime.UtcNow;
    private const double BootSettleWindowSeconds = 45.0;
    private readonly DispatcherTimer _topologyCoalesceTimer;
    private readonly DispatcherTimer _bootSettleTimer;

    private readonly List<Border> _vizBars = new(VisualizerBarCount);
    private readonly double[] _vizHeights = new double[VisualizerBarCount];
    private readonly List<Border> _miniVizBars = new(9);
    private readonly double[] _miniVizHeights = new double[9];
    private double _vizPhase;
    private double _vizSmoothedDrive;

    private bool _isMiniBarMode;
    private Rect _savedNormalBounds = Rect.Empty;
    private bool _isMuteKeyHeld;
    private int _micHealthPollTicks;

    // Zero-GC mutable brushes for silky 30 FPS color crossfades (pill, visualizer, and Clean Voice bar)
    private readonly SolidColorBrush _pillAccentBrush = new(AppleMuted);
    private readonly SolidColorBrush _pillBgBrush = new(System.Windows.Media.Color.FromArgb(34, 142, 142, 147));
    private readonly SolidColorBrush _pillBorderBrush = new(System.Windows.Media.Color.FromArgb(72, 142, 142, 147));
    private readonly SolidColorBrush _vizSharedBarBrush = new(AppleIdleBar);
    private readonly SolidColorBrush _homeOutMeterBrush = new(AppleGreen);

    // Smooth VU meter ballistics & ~1.0s calm word hold state
    private double _smoothInFrac;
    private double _smoothOutFrac;
    private double _smoothInDb = -70.0;
    private double _smoothOutDb = -70.0;
    private double _smoothTargetSim;
    private double _smoothBlockedSim;
    private int _inPeakHoldTicks;
    private int _outPeakHoldTicks;
    private int _inActiveOnsetTicks;
    private int _outActiveOnsetTicks;
    private int _homeInputHoldTicks;
    private int _homeOutputHoldTicks;
    private bool _homeInputActive;
    private bool _homeOutputActive;
    private int _calTextThrottleTicks;

    // Top-left status pill conversation stabilizer (~1.2s hold) & ~250 ms text/color crossfade
    private LiveSpeakerStatus _stabilizedSpeakerStatus = LiveSpeakerStatus.Idle;
    private int _onsetTargetTicks;
    private int _onsetBothTicks;
    private int _onsetBlockedTicks;
    private int _speechHoldTicks;
    private int _bothHoldTicks;
    private int _blockedHoldTicks;

    private string _displayedPillText = "Quiet";
    private string _targetPillText = "Quiet";
    private double _pillTextOpacity = 1.0;
    private string _displayedGateCaption = "Filtering On";
    private string _targetGateCaption = "Filtering On";
    private double _gateCaptionOpacity = 1.0;
    private System.Windows.Media.Color _targetPillAccentColor = AppleMuted;
    private System.Windows.Media.Color _targetPillBgColor = System.Windows.Media.Color.FromArgb(34, 142, 142, 147);
    private System.Windows.Media.Color _targetPillBorderColor = System.Windows.Media.Color.FromArgb(72, 142, 142, 147);

    private int _wizardStep = 1;
    private int _targetPromptIndex;
    private int _blockedPromptIndex;
    private EnrollmentRole _modalEnrollRole = EnrollmentRole.TargetKeep;
    private UpdateCheckResult? _pendingUpdate;
    private bool _isCheckingUpdates;
    private bool _isUpdatingApp;
    private bool _userSelectedTestInAppOnly;
    private DateTime _monitorStartedUtc;

    private static readonly string[] TargetReadAloudPrompts =
    [
        "“Hey everyone, just doing a quick sound check before we hop into the match. Let me know if my voice is coming through crisp and clear — rotating over to the objective now and holding position until the next call.”",
        "“Yesterday afternoon I walked down to the coffee shop around the corner, picked up an iced latte, and talked on the phone the entire way back. My microphone should pick up every word clearly without grabbing noise from across the room.”",
        "“Testing one, two, three — quick sound check for PipeDown. Whether I'm speaking softly or calling out plays in the middle of a noisy game, my microphone should stay locked right onto my voice.”"
    ];

    private static readonly string[] BlockedReadAloudPrompts =
    [
        "“Yo, two pushing left staircase right now! One-shot on roof, watch out behind you — reloading, throw smokes on site, nice clutch let's go!”",
        "“Hey, did you see that play? Wait a second, let me grab my headset and hop in Discord with you guys — give me thirty seconds and I'm loading into the lobby right now!”",
        "“Watch out, there's another squad rotating from behind the building! Push up together on my mark — three, two, one, go, nice shot!”"
    ];

    public event Action<string?>? PreferredMicUpdated;

    public MainWindow(string? startupRecoveryMessage = null)
    {
        _startupRecoveryMessage = startupRecoveryMessage;
        InitializeComponent();
        InitializeVoiceVisualizer();
        InitializeSmoothDynamicBrushes();

        double workW = SystemParameters.WorkArea.Width;
        double workH = SystemParameters.WorkArea.Height;
        if (workW < 560 || workH < 720)
        {
            MinWidth = Math.Min(480, Math.Max(420, workW - 16));
            MinHeight = Math.Min(640, Math.Max(540, workH - 16));
            Width = Math.Min(520, workW - 12);
            Height = Math.Min(690, workH - 12);
        }

        try { Icon = TrayIconBuilder.CreateWindowIcon(); } catch { }

        var curVer = GitHubUpdater.GetCurrentVersion();
        string verStr = $"{curVer.Major}.{curVer.Minor}.{curVer.Build}";
        SystemVersionFooterText.Text = $"PipeDown v{verStr} · Safe Mic Recovery On";
        LblUpdateStatus.Text = $"PipeDown v{verStr} · Up to date";
        AboutVersionText.Text = $"Version {verStr}";

        _topologyCoalesceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _topologyCoalesceTimer.Tick += (_, _) =>
        {
            _topologyCoalesceTimer.Stop();
            ReconcileAudioTopologyAndRouting("topology-change");
        };

        _bootSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _bootSettleTimer.Tick += (_, _) =>
        {
            if ((DateTime.UtcNow - _appLaunchUtc).TotalSeconds > BootSettleWindowSeconds + 3.0)
            {
                _bootSettleTimer.Stop();
                return;
            }
            ReconcileAudioTopologyAndRouting("boot-settle");
        };

        LoadSavedConfiguration();
        SetupSystemTray();
        PopulateDevicesAndStartEngine();

        _audioEngine.DeviceTopologyChanged += OnHardwareTopologyChanged;
        _audioEngine.EndpointWatcher.DefaultDeviceChanged += OnDefaultDeviceChanged;
        _hotkeyManager.HotkeyPressed += OnGlobalHotkeyPressed;
        _hotkeyManager.HotkeyReleased += OnGlobalHotkeyReleased;
        ApplyConfiguredHotkeys();

        _bootSettleTimer.Start();

        _uiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();
    }

    private void InitializeSmoothDynamicBrushes()
    {
        LiveStateText.Foreground = _pillAccentBrush;
        LiveStateDot.Fill = _pillAccentBrush;
        LiveStateBadgeBorder.Background = _pillBgBrush;
        LiveStateBadgeBorder.BorderBrush = _pillBorderBrush;
        MiniStateText.Foreground = _pillAccentBrush;
        MiniStateDot.Fill = _pillAccentBrush;
        MiniStateBadgeBorder.Background = _pillBgBrush;
        MiniStateBadgeBorder.BorderBrush = _pillBorderBrush;
        CalLiveStateText.Foreground = _pillAccentBrush;
        HomeOutputMeterFill.Background = _homeOutMeterBrush;
    }

    private void InitializeVoiceVisualizer()
    {
        VisualizerPanel.Children.Clear();
        _vizBars.Clear();
        for (int i = 0; i < VisualizerBarCount; i++)
        {
            _vizHeights[i] = 6.0;
            var bar = new Border
            {
                Width = 4,
                Height = 6,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = _vizSharedBarBrush
            };
            _vizBars.Add(bar);
            VisualizerPanel.Children.Add(bar);
        }

        MiniVisualizerPanel.Children.Clear();
        _miniVizBars.Clear();
        for (int i = 0; i < 9; i++)
        {
            _miniVizHeights[i] = 4.0;
            var bar = new Border
            {
                Width = 3,
                Height = 4,
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = _vizSharedBarBrush
            };
            _miniVizBars.Add(bar);
            MiniVisualizerPanel.Children.Add(bar);
        }
    }

    private void UpdateVoiceVisualizer(LiveSpeakerStatus stabilizedStatus, bool isEcoSleeping)
    {
        _vizPhase += 0.22;
        int centerIdx = (VisualizerBarCount - 1) / 2;
        double inLevel = _smoothInFrac;
        double outLevel = _smoothOutFrac;

        System.Windows.Media.Color targetBarColor;
        double targetDrive;

        if (_audioEngine.MicMuted)
        {
            targetBarColor = AppleRed;
            targetDrive = 0.03;
        }
        else if (!_settings.FilterEnabled)
        {
            targetBarColor = AppleSubtleGray;
            targetDrive = inLevel * 0.65;
        }
        else if (_audioEngine.IsMicDisconnectedWaiting)
        {
            targetBarColor = AppleAmber;
            targetDrive = 0.10;
        }
        else
        {
            switch (stabilizedStatus)
            {
                case LiveSpeakerStatus.TargetSpeaking:
                    targetBarColor = AppleGreen;
                    targetDrive = Math.Max(0.14, Math.Max(outLevel, inLevel * 0.82));
                    break;
                case LiveSpeakerStatus.BothSpeaking:
                    targetBarColor = AppleBlue;
                    targetDrive = Math.Max(0.18, Math.Max(outLevel, inLevel));
                    break;
                case LiveSpeakerStatus.BlockedMuted:
                    targetBarColor = AppleRed;
                    targetDrive = 0.11 + inLevel * 0.14;
                    break;
                default:
                    targetBarColor = isEcoSleeping
                        ? System.Windows.Media.Color.FromArgb(145, 100, 210, 255)
                        : AppleIdleBar;
                    targetDrive = 0.03 + inLevel * 0.08;
                    break;
            }
        }

        _vizSharedBarBrush.Color = LerpColor(_vizSharedBarBrush.Color, targetBarColor, 0.22);
        _vizSmoothedDrive = targetDrive > _vizSmoothedDrive
            ? _vizSmoothedDrive + (targetDrive - _vizSmoothedDrive) * 0.28
            : _vizSmoothedDrive + (targetDrive - _vizSmoothedDrive) * 0.12;

        for (int i = 0; i < _vizBars.Count; i++)
        {
            double dist = Math.Abs(i - centerIdx) / (double)centerIdx;
            double envelope = Math.Max(0.18, 1.0 - dist * 0.78);
            double wave = 0.65 + 0.35 * Math.Sin(_vizPhase + i * 0.68);
            double targetH = 5.0 + _vizSmoothedDrive * 48.0 * envelope * wave;
            targetH = Math.Clamp(targetH, 5.0, 54.0);

            _vizHeights[i] = _vizHeights[i] * 0.72 + targetH * 0.28;
            _vizBars[i].Height = _vizHeights[i];
        }

        if (_isMiniBarMode && _miniVizBars.Count > 0)
        {
            int miniCenter = (_miniVizBars.Count - 1) / 2;
            for (int i = 0; i < _miniVizBars.Count; i++)
            {
                double dist = Math.Abs(i - miniCenter) / (double)miniCenter;
                double envelope = Math.Max(0.24, 1.0 - dist * 0.72);
                double wave = 0.65 + 0.35 * Math.Sin(_vizPhase + i * 0.85);
                double targetH = Math.Clamp(3.5 + _vizSmoothedDrive * 23.0 * envelope * wave, 3.5, 26.0);
                _miniVizHeights[i] = _miniVizHeights[i] * 0.72 + targetH * 0.28;
                _miniVizBars[i].Height = _miniVizHeights[i];
            }
        }
    }

    private void LoadSavedConfiguration()
    {
        _settings = AppStorage.LoadSettings();

        // Keep Settings -> System -> "Start When Windows Turns On" strictly synced with Windows Run registry
        // (e.g. when toggled via Inno Setup installer checkbox or Windows Task Manager Startup Apps)
        bool actualAutostart = WindowsStartupManager.IsRegistered();
        if (_settings.StartWithWindows != actualAutostart)
        {
            _settings.StartWithWindows = actualAutostart;
            AppStorage.SaveSettings(_settings);
        }
        else if (actualAutostart)
        {
            WindowsStartupManager.SetEnabled(true);
        }

        _targetTseEnrollment = AppStorage.LoadTargetTseEnrollment();
        _targetEmbedding = AppStorage.LoadTargetEmbedding();
        _blockedEmbedding = AppStorage.LoadBlockedEmbedding();

        // One-time migration: preserve strict My Voice mode for existing users who already enrolled;
        // default new / unenrolled installs directly into zero-training Universal ("Any Voice") mode.
        if (!_settings.HasInitializedVoiceMode)
        {
            _settings.UniversalVoiceMode = !_targetTseEnrollment.IsEnrolled;
            _settings.HasInitializedVoiceMode = true;
            AppStorage.SaveSettings(_settings);
        }

        if (_settings.ActivePreset != IsolationPreset.Custom)
        {
            _settings.ApplyPreset(_settings.ActivePreset);
        }

        if (_settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk &&
            GlobalHotkeyManager.TryParseCombo(_settings.HotkeyToggleMicMute, out _, out _, out _))
        {
            _audioEngine.MicMuted = true;
        }

        _audioEngine.GamingBufferMode = _settings.GamingBufferMode;
        _audioEngine.Processor.LoadSavedProfiles(_targetTseEnrollment, _targetEmbedding, _blockedEmbedding);
        _audioEngine.Processor.UpdateSettings(_settings);

        SyncUiFromSettings();
        RefreshEnrollmentSummaries();
    }

    public bool ShouldHideToTrayOnAutostart => _settings.MinimizeToTrayOnClose;

    public void StartHiddenInSystemTray()
    {
        _uiTimer.Stop();
        Hide();

        if (_settings.AutoCheckUpdates && (_settings.HasCompletedOnboarding || _targetTseEnrollment.IsEnrolled))
        {
            _ = CheckForUpdatesOnStartupAsync();
        }
    }

    private void SaveSettingsOnly()
    {
        AppStorage.SaveSettings(_settings);
    }

    private void OnHardwareTopologyChanged()
    {
        // Trailing-edge 250 ms coalescer: never drop the final device arrival in a USB enumeration burst
        Dispatcher.BeginInvoke(() =>
        {
            _topologyCoalesceTimer.Stop();
            _topologyCoalesceTimer.Start();
        });
    }

    private void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
    {
        if (flow == EDataFlow.eCapture && (DateTime.UtcNow - _appLaunchUtc).TotalSeconds <= BootSettleWindowSeconds)
        {
            OnHardwareTopologyChanged();
        }
        else if (flow == EDataFlow.eRender)
        {
            OnHardwareTopologyChanged();
        }
    }

    private void ReconcileAudioTopologyAndRouting(string reason)
    {
        bool micJustArrived = false;
        bool cableJustArrived = false;
        AudioDeviceInfo? resolvedCable = null;

        _suppressUiEvents = true;
        try
        {
            _captureDevices = AudioDeviceManager.GetCaptureDevices();
            _renderDevices = AudioDeviceManager.GetRenderDevices();
            _defaultHeadphones = AudioDeviceManager.GetDefaultHeadphones(_renderDevices);
            _audioEngine.UpdateMonitorDevice(_defaultHeadphones?.Id);

            var physCaptures = _captureDevices.Where(d => !d.IsVirtualCable).ToList();
            InputMicCombo.ItemsSource = physCaptures;
            HomeInputMicCombo.ItemsSource = physCaptures;
            WizardMicCombo.ItemsSource = physCaptures;

            // 1. Rebuild OutputCableCombo options and auto-attach virtual cable if it finished booting late
            var noneOption = new AudioDeviceInfo
            {
                Id = "",
                Name = "Test in App Only (Not Sent to Discord)",
                IsVirtualCable = false
            };
            var outputOptions = new List<AudioDeviceInfo> { noneOption };
            outputOptions.AddRange(_renderDevices.Where(d => d.IsVirtualCable));
            outputOptions.AddRange(_renderDevices.Where(d => !d.IsVirtualCable).Select(d => new AudioDeviceInfo
            {
                Id = d.Id,
                Name = $"{d.Name} [Speakers/Headphones]",
                IsDefault = false,
                IsVirtualCable = false
            }));

            var prevOutSel = OutputCableCombo.SelectedItem as AudioDeviceInfo;
            bool userPickedSpeakers = prevOutSel != null && !string.IsNullOrEmpty(prevOutSel.Id) && !prevOutSel.IsVirtualCable;
            OutputCableCombo.ItemsSource = outputOptions;

            resolvedCable = AudioDeviceManager.SelectBestVirtualCableOutput(_renderDevices, _settings.PreferredOutputDeviceId);
            if (userPickedSpeakers)
            {
                OutputCableCombo.SelectedItem = outputOptions.FirstOrDefault(o => string.Equals(o.Id, prevOutSel!.Id, StringComparison.OrdinalIgnoreCase)) ?? noneOption;
            }
            else if (_userSelectedTestInAppOnly)
            {
                OutputCableCombo.SelectedItem = noneOption;
            }
            else if (resolvedCable != null)
            {
                OutputCableCombo.SelectedItem = outputOptions.FirstOrDefault(o => string.Equals(o.Id, resolvedCable.Id, StringComparison.OrdinalIgnoreCase)) ?? noneOption;
                bool hadDifferentCable = !string.Equals(_audioEngine.ActiveOutputCableDeviceId, resolvedCable.Id, StringComparison.OrdinalIgnoreCase);
                if (hadDifferentCable)
                {
                    _settings.PreferredOutputDeviceId = resolvedCable.Id;
                    _audioEngine.UpdateOutputCableDevice(resolvedCable.Id);
                    SaveSettingsOnly();
                    cableJustArrived = true;
                    DiagnosticLogger.Info($"Virtual cable output '{resolvedCable.Name}' came online and auto-attached (reason={reason}).");
                }
            }
            else
            {
                OutputCableCombo.SelectedItem = noneOption;
            }

            UpdateCableBannerState(OutputCableCombo.SelectedItem as AudioDeviceInfo);

            // 2. Resolve saved microphone (or initial default on first launch) without hijacking unrelated mics
            var match = AudioDeviceManager.ResolveSavedOrInitialMicrophone(
                _captureDevices,
                _settings.PreferredInputDeviceId,
                _settings.PreferredInputDeviceName,
                out bool waitingForSavedMic);

            if (match != null)
            {
                InputMicCombo.SelectedItem = match;
                HomeInputMicCombo.SelectedItem = match;
                WizardMicCombo.SelectedItem = match;

                bool idChanged = !string.Equals(_settings.PreferredInputDeviceId, match.Id, StringComparison.OrdinalIgnoreCase);
                bool nameMissing = !string.Equals(_settings.PreferredInputDeviceName, match.Name, StringComparison.OrdinalIgnoreCase);
                bool needsEngineStartOrRebind = !_audioEngine.IsRunning ||
                                                !string.Equals(_audioEngine.ActiveInputDeviceId, match.Id, StringComparison.OrdinalIgnoreCase);

                if (idChanged || nameMissing)
                {
                    _settings.PreferredInputDeviceId = match.Id;
                    _settings.PreferredInputDeviceName = match.Name;
                    _settings.LastRealMicDeviceId = match.Id;
                    PreferredMicUpdated?.Invoke(match.Id);
                    SaveSettingsOnly();
                }

                if (needsEngineStartOrRebind || _audioEngine.IsMicDisconnectedWaiting)
                {
                    micJustArrived = true;
                    DiagnosticLogger.Info($"Saved microphone '{match.Name}' detected (reason={reason}, engineRunning={_audioEngine.IsRunning}, waiting={_audioEngine.IsMicDisconnectedWaiting}).");
                    RestartAudioStream();
                }
            }
            else if (waitingForSavedMic && !_audioEngine.IsRunning &&
                     (!string.IsNullOrWhiteSpace(_settings.PreferredInputDeviceId) || !string.IsNullOrWhiteSpace(_settings.PreferredInputDeviceName)))
            {
                RestartAudioStream();
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }

        // 3. Re-assert PipeDown Microphone as Windows Default Mic during 45s boot settle window or right after reconnect
        bool inBootWindow = (DateTime.UtcNow - _appLaunchUtc).TotalSeconds <= BootSettleWindowSeconds;
        bool hasSelectedMicOnline = InputMicCombo.SelectedItem is AudioDeviceInfo { IsVirtualCable: false };
        if (_settings.AutoSwitchWindowsMic && !_userSelectedTestInAppOnly && resolvedCable != null && hasSelectedMicOnline && (inBootWindow || micJustArrived || cableJustArrived))
        {
            var cableOutMic = AudioDeviceManager.FindVirtualCableCaptureEndpoint(_captureDevices);
            if (cableOutMic != null)
            {
                string? curComm = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eCommunications);
                string? curConsole = AudioDeviceManager.GetWindowsDefaultEndpointId(EDataFlow.eCapture, ERole.eConsole);
                bool commOk = string.Equals(curComm, cableOutMic.Id, StringComparison.OrdinalIgnoreCase);
                bool consoleOk = string.Equals(curConsole, cableOutMic.Id, StringComparison.OrdinalIgnoreCase);
                if (!commOk || !consoleOk)
                {
                    if (ActivateVirtualMicInWindowsSafe())
                    {
                        DiagnosticLogger.Info($"Re-asserted '{cableOutMic.Name}' as Windows default mic (reason={reason}, commWasOk={commOk}, consoleWasOk={consoleOk}).");
                    }
                }
            }
        }
    }

    // --- In-Window 6-Tab Settings & About View Navigation ---

    private void OpenSettingsBtn_Click(object sender, RoutedEventArgs e) => OpenSettingsView("calibration");

    private void OpenAboutBtn_Click(object sender, RoutedEventArgs e) => OpenSettingsView("about");

    private void OpenCalibrationLink_Click(object sender, RoutedEventArgs e) => OpenSettingsView("calibration");

    private void CloseSettingsViewBtn_Click(object sender, RoutedEventArgs e) => CloseSettingsView();

    private void SettingsTabRadio_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tab)
        {
            SwitchSettingsTab(tab);
        }
    }

    private void OpenSettingsView(string tab)
    {
        if (_isMiniBarMode)
            SetMiniBarMode(false);
        _recordingHotkeyTarget = null;
        _suppressUiEvents = true;
        SettingsGamingBufferCheck.IsChecked = _settings.GamingBufferMode;
        SettingsHybrid48kCheck.IsChecked = _settings.Hybrid48kStudioMode;
        SettingsEcoIdleCheck.IsChecked = _settings.EcoIdleGpuSleep;
        SettingsAutoUpdateCheck.IsChecked = _settings.AutoCheckUpdates;
        SettingsWhisperCheck.IsChecked = _settings.WhisperBoostEnabled;
        SettingsScreamTamerCheck.IsChecked = _settings.ClutchScreamTamer;
        SettingsClickShaverCheck.IsChecked = _settings.KeyboardClickShaver;
        SettingsAutostartCheck.IsChecked = _settings.StartWithWindows;
        SettingsAutoSwitchMicCheck.IsChecked = _settings.AutoSwitchWindowsMic;
        SettingsOsdOverlayCheck.IsChecked = _settings.ShowHotkeyOsdOverlay;
        _suppressUiEvents = false;

        RefreshProviderStatusText();
        RefreshHotkeyButtonsUi();
        SwitchSettingsTab(tab);

        HomeView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        HeaderHomeLeft.Visibility = Visibility.Collapsed;
        AboutHeaderBtn.Visibility = Visibility.Collapsed;
        SettingsBtn.Visibility = Visibility.Collapsed;
        HeaderSettingsLeft.Visibility = Visibility.Visible;
        HeaderSettingsTitle.Visibility = Visibility.Visible;
    }

    private void CloseSettingsView()
    {
        if (_recordingHotkeyTarget != null)
        {
            _recordingHotkeyTarget = null;
            ApplyConfiguredHotkeys();
            RefreshHotkeyButtonsUi();
        }

        SettingsView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Visible;
        HeaderSettingsLeft.Visibility = Visibility.Collapsed;
        HeaderSettingsTitle.Visibility = Visibility.Collapsed;
        HeaderHomeLeft.Visibility = Visibility.Visible;
        AboutHeaderBtn.Visibility = Visibility.Visible;
        SettingsBtn.Visibility = Visibility.Visible;
    }

    private void SwitchSettingsTab(string tab)
    {
        PaneCalibration.Visibility = tab == "calibration" ? Visibility.Visible : Visibility.Collapsed;
        PaneDsp.Visibility = tab == "dsp" ? Visibility.Visible : Visibility.Collapsed;
        PaneRouting.Visibility = tab == "routing" ? Visibility.Visible : Visibility.Collapsed;
        PaneHotkeys.Visibility = tab == "hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        PaneSystem.Visibility = tab == "system" ? Visibility.Visible : Visibility.Collapsed;
        PaneAbout.Visibility = tab == "about" ? Visibility.Visible : Visibility.Collapsed;

        TabCalibrationRadio.IsChecked = tab == "calibration";
        TabDspRadio.IsChecked = tab == "dsp";
        TabRoutingRadio.IsChecked = tab == "routing";
        TabHotkeysRadio.IsChecked = tab == "hotkeys";
        TabSystemRadio.IsChecked = tab == "system";
        TabAboutRadio.IsChecked = tab == "about";

        HeaderSettingsTitle.Text = tab == "about" ? "About PipeDown" : "Settings";
    }

    private void RefreshProviderStatusText()
    {
        bool ecoSleeping = _audioEngine.Processor.Telemetry.IsEcoSleeping;
        bool isFullMuzzleLock = _settings.ActivePreset == IsolationPreset.FullMuzzle || _settings.UseHardMaxMask;
        bool rnOn = _settings.AiRnNoiseEnabled && _audioEngine.Processor.RnNoise.IsNativeLoaded && _settings.AiRnNoiseStrength > 0.01f;
        bool universalOn = _settings.UniversalVoiceMode;
        bool hybridOn = !universalOn && !isFullMuzzleLock && _settings.Hybrid48kStudioMode && _audioEngine.Processor.DeepFilterNet.IsNativeLoaded;

        string modeDesc = universalOn
            ? (rnOn ? "48 kHz DeepFilterNet3 + RNNoise (Any Voice)" : "48 kHz DeepFilterNet3 (Any Voice)")
            : (isFullMuzzleLock
                ? (rnOn ? "INT8 VoxLock + RNNoise" : "INT8 VoxLock (Strict)")
                : (hybridOn ? "INT8 + 48 kHz Hybrid" : "INT8 VoxLock"));

        LblProviderActiveStatus.Text = ecoSleeping
            ? $"Processor ({SimdDsp.SimdCapabilityLabel}) · Sleeping (Power Saver)"
            : $"Processor ({SimdDsp.SimdCapabilityLabel}) · {modeDesc}";

        SettingsHybrid48kCheck.Opacity = (isFullMuzzleLock || universalOn) ? 0.55 : 1.0;
    }

    private void SettingsGamingBufferCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.GamingBufferMode = SettingsGamingBufferCheck.IsChecked == true;
        _audioEngine.GamingBufferMode = _settings.GamingBufferMode;
        SaveSettingsOnly();
    }

    private void SettingsHybrid48kCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.Hybrid48kStudioMode = SettingsHybrid48kCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        RefreshProviderStatusText();
        SaveSettingsOnly();
    }

    private void SettingsEcoIdleCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.EcoIdleGpuSleep = SettingsEcoIdleCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        RefreshProviderStatusText();
        SaveSettingsOnly();
    }

    private void WhisperToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetWhisperBoostState(!_settings.WhisperBoostEnabled);
    }

    private void SettingsWhisperCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SetWhisperBoostState(SettingsWhisperCheck.IsChecked == true);
    }

    private void SetWhisperBoostState(bool enabled)
    {
        _settings.WhisperBoostEnabled = enabled;
        _audioEngine.Processor.UpdateSettings(_settings);
        SyncUiFromSettings();
        SaveSettingsOnly();
    }

    private void SettingsScreamTamerCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.ClutchScreamTamer = SettingsScreamTamerCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void SettingsClickShaverCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.KeyboardClickShaver = SettingsClickShaverCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void SettingsAutoUpdateCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.AutoCheckUpdates = SettingsAutoUpdateCheck.IsChecked == true;
        SaveSettingsOnly();
    }

    private async void CheckUpdatesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingApp || _isCheckingUpdates)
            return;

        if (_pendingUpdate is { IsUpdateAvailable: true })
        {
            await StartDownloadAndApplyUpdateAsync();
            return;
        }

        _isCheckingUpdates = true;
        CheckUpdatesBtn.IsEnabled = false;
        CheckUpdatesBtn.Content = "Checking...";
        LblUpdateStatus.Text = "Checking for updates...";
        try
        {
            var res = await GitHubUpdater.CheckForUpdateAsync();
            ApplyUpdateCheckResult(res, userInitiated: true);
        }
        finally
        {
            _isCheckingUpdates = false;
            CheckUpdatesBtn.IsEnabled = true;
            if (_pendingUpdate is { IsUpdateAvailable: true })
                CheckUpdatesBtn.Content = $"Update to {_pendingUpdate.LatestTag}";
            else
                CheckUpdatesBtn.Content = "Check Now";
        }
    }

    private async void InstallUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        await StartDownloadAndApplyUpdateAsync();
    }

    private void DismissUpdateBannerBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateAvailableBanner.Visibility = Visibility.Collapsed;
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(3000);
            if (!_settings.AutoCheckUpdates || _isUpdatingApp || _isCheckingUpdates)
                return;

            var res = await GitHubUpdater.CheckForUpdateAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isUpdatingApp || _isCheckingUpdates)
                    return;
                ApplyUpdateCheckResult(res, userInitiated: false);
            });
        }
        catch { }
    }

    private void ApplyUpdateCheckResult(UpdateCheckResult res, bool userInitiated)
    {
        if (!res.Success)
        {
            if (userInitiated)
                LblUpdateStatus.Text = res.ErrorMessage ?? "Couldn't check for updates right now.";
            return;
        }

        if (res.IsUpdateAvailable)
        {
            _pendingUpdate = res;
            UpdateBannerText.Text = $"PipeDown {res.LatestTag} is ready";
            UpdateBannerSubText.Text = "Ready to download and install automatically";
            UpdateAvailableBanner.Visibility = Visibility.Visible;
            LblUpdateStatus.Text = $"New version {res.LatestTag} available (you have v{res.CurrentVersion.Major}.{res.CurrentVersion.Minor}.{res.CurrentVersion.Build})";
            if (!_isUpdatingApp)
                CheckUpdatesBtn.Content = $"Update to {res.LatestTag}";
        }
        else
        {
            _pendingUpdate = null;
            LblUpdateStatus.Text = $"PipeDown v{res.CurrentVersion.Major}.{res.CurrentVersion.Minor}.{res.CurrentVersion.Build} · Up to date";
            CheckUpdatesBtn.Content = "Check Now";
        }
    }

    private async Task StartDownloadAndApplyUpdateAsync()
    {
        if (_isUpdatingApp || _pendingUpdate is not { IsUpdateAvailable: true } update)
            return;

        _isUpdatingApp = true;
        UpdateNowBannerBtn.IsEnabled = false;
        DismissUpdateBannerBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;

        var progress = new Progress<string>(msg =>
        {
            UpdateBannerSubText.Text = msg;
            LblUpdateStatus.Text = msg;
        });

        var (ok, resultMsg) = await GitHubUpdater.DownloadVerifyAndLaunchUpdateAsync(
            update,
            progress,
            () =>
            {
                SaveSettingsOnly();
                _audioEngine.Stop();
                RestoreRealMicInWindowsSafe();
            });

        if (ok)
        {
            ExitApplication();
        }
        else
        {
            _isUpdatingApp = false;
            UpdateNowBannerBtn.IsEnabled = true;
            DismissUpdateBannerBtn.IsEnabled = true;
            CheckUpdatesBtn.IsEnabled = true;
            UpdateBannerSubText.Text = resultMsg;
            LblUpdateStatus.Text = resultMsg;
        }
    }

    private void ApplyConfiguredHotkeys()
    {
        _hotkeyManager.ApplyBindings(
            _settings.HotkeyToggleIsolation,
            _settings.HotkeyPresetFullMuzzle,
            _settings.HotkeyPresetSelectiveHearing,
            _settings.HotkeyPresetPoliteNod,
            _settings.HotkeyToggleMicMute,
            _settings.HotkeyToggleWhisperBoost,
            _settings.HotkeyToggleVoiceMode);
    }

    private void RefreshHotkeyButtonsUi()
    {
        StyleHotkeyButton(HkMicMuteBtn, _recordingHotkeyTarget == HotkeyAction.ToggleMicMute, _settings.HotkeyToggleMicMute);
        StyleHotkeyButton(HkVoiceModeBtn, _recordingHotkeyTarget == HotkeyAction.ToggleVoiceMode, _settings.HotkeyToggleVoiceMode);
        StyleHotkeyButton(HkToggleBtn, _recordingHotkeyTarget == HotkeyAction.ToggleIsolation, _settings.HotkeyToggleIsolation);
        StyleHotkeyButton(HkWhisperBtn, _recordingHotkeyTarget == HotkeyAction.ToggleWhisperBoost, _settings.HotkeyToggleWhisperBoost);
        StyleHotkeyButton(HkPoliteBtn, _recordingHotkeyTarget == HotkeyAction.PresetPoliteNod, _settings.HotkeyPresetPoliteNod);
        StyleHotkeyButton(HkSelectiveBtn, _recordingHotkeyTarget == HotkeyAction.PresetSelectiveHearing, _settings.HotkeyPresetSelectiveHearing);
        StyleHotkeyButton(HkMuzzleBtn, _recordingHotkeyTarget == HotkeyAction.PresetFullMuzzle, _settings.HotkeyPresetFullMuzzle);

        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        MuteModeToggleRadio.IsChecked = _settings.MicMuteBehavior == MicMuteShortcutBehavior.ToggleMute;
        MuteModeHoldMuteRadio.IsChecked = _settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute;
        MuteModeHoldTalkRadio.IsChecked = _settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk;
        _suppressUiEvents = prev;

        LblMuteBehaviorHint.Text = _settings.MicMuteBehavior switch
        {
            MicMuteShortcutBehavior.PushToMute => "Hold the shortcut to mute your mic while coughing or talking in the room; release to unmute.",
            MicMuteShortcutBehavior.PushToTalk => "Mic stays muted until you hold the shortcut down to speak.",
            _ => "Press once to mute, press again to unmute."
        };
    }

    private void MuteBehaviorRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tagStr)
            return;
        if (Enum.TryParse<MicMuteShortcutBehavior>(tagStr, out var behavior))
        {
            _isMuteKeyHeld = false;
            _settings.MicMuteBehavior = behavior;
            if (behavior == MicMuteShortcutBehavior.PushToTalk &&
                GlobalHotkeyManager.TryParseCombo(_settings.HotkeyToggleMicMute, out _, out _, out _))
            {
                _audioEngine.MicMuted = true;
            }
            else if (behavior == MicMuteShortcutBehavior.PushToMute)
            {
                _audioEngine.MicMuted = false;
            }
            SyncQuickMuteButtonVisual();
            UpdateMasterPowerVisuals();
            UpdateTrayVisualState();
            RefreshHotkeyButtonsUi();
            SaveSettingsOnly();
        }
    }

    private static void StyleHotkeyButton(System.Windows.Controls.Button btn, bool isRecording, string? boundSpec)
    {
        if (isRecording)
        {
            btn.Content = "Press keys...";
            btn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(46, 10, 132, 255));
            btn.BorderBrush = new SolidColorBrush(AppleBlue);
            btn.Foreground = new SolidColorBrush(AppleBlue);
            return;
        }

        bool hasBinding = GlobalHotkeyManager.TryParseCombo(boundSpec, out _, out _, out string pretty);
        btn.Content = hasBinding ? pretty : "None";
        btn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
        btn.BorderBrush = new SolidColorBrush(hasBinding
            ? System.Windows.Media.Color.FromArgb(140, 10, 132, 255)
            : System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
        btn.Foreground = new SolidColorBrush(hasBinding
            ? System.Windows.Media.Color.FromRgb(245, 245, 247)
            : AppleMuted);
    }

    private void HotkeyRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tagStr || !Enum.TryParse<HotkeyAction>(tagStr, out var action))
            return;

        if (_recordingHotkeyTarget == action)
        {
            _recordingHotkeyTarget = null;
            ApplyConfiguredHotkeys();
            RefreshHotkeyButtonsUi();
            return;
        }

        _recordingHotkeyTarget = action;
        _hotkeyManager.UnregisterAll();
        RefreshHotkeyButtonsUi();
    }

    private void HotkeyClearBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tagStr || !Enum.TryParse<HotkeyAction>(tagStr, out var action))
            return;

        _recordingHotkeyTarget = null;
        SetHotkeySlotValue(action, "");
        ApplyConfiguredHotkeys();
        RefreshHotkeyButtonsUi();
        SaveSettingsOnly();
    }

    private void SettingsOsdOverlayCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.ShowHotkeyOsdOverlay = SettingsOsdOverlayCheck.IsChecked == true;
        SaveSettingsOnly();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_recordingHotkeyTarget == null || SettingsView.Visibility != Visibility.Visible)
            return;

        e.Handled = true;
        if (!GlobalHotkeyManager.TryCaptureFromKeyEvent(e, out bool shouldClear, out string? combo))
            return;

        var target = _recordingHotkeyTarget.Value;
        _recordingHotkeyTarget = null;

        if (shouldClear || string.IsNullOrWhiteSpace(combo))
        {
            SetHotkeySlotValue(target, "");
        }
        else
        {
            if (string.Equals(_settings.HotkeyToggleIsolation, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyToggleIsolation = "";
            if (string.Equals(_settings.HotkeyToggleMicMute, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyToggleMicMute = "";
            if (string.Equals(_settings.HotkeyToggleVoiceMode, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyToggleVoiceMode = "";
            if (string.Equals(_settings.HotkeyToggleWhisperBoost, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyToggleWhisperBoost = "";
            if (string.Equals(_settings.HotkeyPresetFullMuzzle, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyPresetFullMuzzle = "";
            if (string.Equals(_settings.HotkeyPresetSelectiveHearing, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyPresetSelectiveHearing = "";
            if (string.Equals(_settings.HotkeyPresetPoliteNod, combo, StringComparison.OrdinalIgnoreCase)) _settings.HotkeyPresetPoliteNod = "";

            SetHotkeySlotValue(target, combo);
        }

        ApplyConfiguredHotkeys();
        RefreshHotkeyButtonsUi();
        SaveSettingsOnly();
    }

    private void SetHotkeySlotValue(HotkeyAction action, string val)
    {
        switch (action)
        {
            case HotkeyAction.ToggleIsolation: _settings.HotkeyToggleIsolation = val; break;
            case HotkeyAction.ToggleMicMute: _settings.HotkeyToggleMicMute = val; break;
            case HotkeyAction.ToggleVoiceMode: _settings.HotkeyToggleVoiceMode = val; break;
            case HotkeyAction.ToggleWhisperBoost: _settings.HotkeyToggleWhisperBoost = val; break;
            case HotkeyAction.PresetFullMuzzle: _settings.HotkeyPresetFullMuzzle = val; break;
            case HotkeyAction.PresetSelectiveHearing: _settings.HotkeyPresetSelectiveHearing = val; break;
            case HotkeyAction.PresetPoliteNod: _settings.HotkeyPresetPoliteNod = val; break;
        }
    }

    private void OnGlobalHotkeyPressed(HotkeyAction action)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_recordingHotkeyTarget != null)
                return;

            switch (action)
            {
                case HotkeyAction.ToggleMicMute:
                    if (_settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute)
                    {
                        _isMuteKeyHeld = true;
                        SetQuickMicMuteState(true);
                        ShowHotkeyOsdIfEnabled("", "Mic Muted (Holding)", AppleRed);
                    }
                    else if (_settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
                    {
                        _isMuteKeyHeld = true;
                        SetQuickMicMuteState(false);
                        ShowHotkeyOsdIfEnabled("", "Talking (Push-to-Talk)", AppleGreen);
                    }
                    else
                    {
                        ToggleQuickMicMute();
                        ShowHotkeyOsdIfEnabled(
                            "",
                            _audioEngine.MicMuted ? "Mic Muted" : "Mic Unmuted",
                            _audioEngine.MicMuted ? AppleRed : AppleGreen);
                    }
                    break;

                case HotkeyAction.ToggleVoiceMode:
                    SetUniversalVoiceMode(!_settings.UniversalVoiceMode);
                    ShowHotkeyOsdIfEnabled(
                        "",
                        _settings.UniversalVoiceMode ? "Mode: Any Voice (Shared PC)" : "Mode: My Voice (Voice Lock)",
                        _settings.UniversalVoiceMode ? AppleBlue : AppleGreen);
                    break;

                case HotkeyAction.ToggleIsolation:
                    ToggleMasterFilter();
                    ShowHotkeyOsdIfEnabled(
                        "",
                        _settings.FilterEnabled ? "PipeDown — Filtering On" : "PipeDown — Paused",
                        _settings.FilterEnabled ? AppleGreen : AppleRed);
                    break;

                case HotkeyAction.ToggleWhisperBoost:
                    SetWhisperBoostState(!_settings.WhisperBoostEnabled);
                    ShowHotkeyOsdIfEnabled(
                        "",
                        _settings.WhisperBoostEnabled ? "Whisper Mode — On" : "Whisper Mode — Off",
                        _settings.WhisperBoostEnabled ? AppleBlue : AppleMuted);
                    break;

                case HotkeyAction.PresetFullMuzzle:
                    ApplyPresetViaHotkey(IsolationPreset.FullMuzzle, "", "Mode: Full Muzzle", AppleRed);
                    break;

                case HotkeyAction.PresetSelectiveHearing:
                    ApplyPresetViaHotkey(IsolationPreset.SelectiveHearing, "", "Mode: Selective Hearing", AppleBlue);
                    break;

                case HotkeyAction.PresetPoliteNod:
                    ApplyPresetViaHotkey(IsolationPreset.PoliteNod, "", "Mode: Polite Nod", AppleGreen);
                    break;
            }
        });
    }

    private void OnGlobalHotkeyReleased(HotkeyAction action)
    {
        if (action != HotkeyAction.ToggleMicMute)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isMuteKeyHeld)
                HandleMuteHotkeyUp();
        });
    }

    private void HandleMuteHotkeyUp()
    {
        _isMuteKeyHeld = false;
        if (_settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToMute)
        {
            SetQuickMicMuteState(false);
            ShowHotkeyOsdIfEnabled("", "Mic Unmuted", AppleGreen);
        }
        else if (_settings.MicMuteBehavior == MicMuteShortcutBehavior.PushToTalk)
        {
            SetQuickMicMuteState(true);
            ShowHotkeyOsdIfEnabled("", "Mic Muted", AppleMuted);
        }
    }

    private void ApplyPresetViaHotkey(IsolationPreset preset, string icon, string label, System.Windows.Media.Color accent)
    {
        _settings.FilterEnabled = true;
        _settings.ApplyPreset(preset);
        _audioEngine.Processor.UpdateSettings(_settings);
        SyncUiFromSettings();
        SaveSettingsOnly();
        ShowHotkeyOsdIfEnabled(icon, label, accent);
    }

    private void ShowHotkeyOsdIfEnabled(string icon, string statusText, System.Windows.Media.Color accentColor)
    {
        if (!_settings.ShowHotkeyOsdOverlay)
            return;

        _osdWindow ??= new OsdOverlayWindow();
        _osdWindow.ShowToast(icon, statusText, accentColor);
    }

    private void SettingsAutostartCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool val = SettingsAutostartCheck.IsChecked == true;
        _settings.StartWithWindows = val;
        WindowsStartupManager.SetEnabled(val);
        SaveSettingsOnly();
    }

    private void SettingsAutoSwitchMicCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.AutoSwitchWindowsMic = SettingsAutoSwitchMicCheck.IsChecked == true;
        if (_settings.AutoSwitchWindowsMic)
        {
            ActivateVirtualMicInWindowsSafe();
        }
        else
        {
            RestoreRealMicInWindowsSafe();
        }
        SaveSettingsOnly();
    }

    // --- Dark System Tray ("PipeDown - Filtering On" / "PipeDown - Paused") ---

    private sealed class DarkTrayColorTable : Forms.ProfessionalColorTable
    {
        public override System.Drawing.Color ToolStripDropDownBackground => System.Drawing.Color.FromArgb(28, 28, 30);
        public override System.Drawing.Color MenuBorder => System.Drawing.Color.FromArgb(56, 56, 58);
        public override System.Drawing.Color MenuItemSelected => System.Drawing.Color.FromArgb(44, 44, 46);
        public override System.Drawing.Color MenuItemSelectedGradientBegin => System.Drawing.Color.FromArgb(44, 44, 46);
        public override System.Drawing.Color MenuItemSelectedGradientEnd => System.Drawing.Color.FromArgb(44, 44, 46);
        public override System.Drawing.Color MenuItemBorder => System.Drawing.Color.FromArgb(72, 72, 74);
        public override System.Drawing.Color ImageMarginGradientBegin => System.Drawing.Color.FromArgb(28, 28, 30);
        public override System.Drawing.Color ImageMarginGradientMiddle => System.Drawing.Color.FromArgb(28, 28, 30);
        public override System.Drawing.Color ImageMarginGradientEnd => System.Drawing.Color.FromArgb(28, 28, 30);
        public override System.Drawing.Color SeparatorDark => System.Drawing.Color.FromArgb(56, 56, 58);
        public override System.Drawing.Color SeparatorLight => System.Drawing.Color.FromArgb(56, 56, 58);
    }

    private sealed class DarkTrayMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        public DarkTrayMenuRenderer() : base(new DarkTrayColorTable()) => RoundedEdges = false;

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = System.Drawing.Color.FromArgb(245, 245, 247);
            base.OnRenderItemText(e);
        }
    }

    private void SetupSystemTray()
    {
        _iconActive = TrayIconBuilder.CreateTrayIcon(active: true);
        _iconBypassed = TrayIconBuilder.CreateTrayIcon(active: false);

        var menu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = true,
            ShowCheckMargin = true,
            BackColor = System.Drawing.Color.FromArgb(28, 28, 30),
            ForeColor = System.Drawing.Color.FromArgb(245, 245, 247),
            Font = new System.Drawing.Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Regular),
            Renderer = new DarkTrayMenuRenderer(),
            Padding = new Forms.Padding(4)
        };

        _trayOpenItem = new Forms.ToolStripMenuItem("Open PipeDown")
        {
            ForeColor = System.Drawing.Color.White,
            Font = new System.Drawing.Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold),
            Padding = new Forms.Padding(6, 4, 8, 4)
        };
        _trayOpenItem.Click += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        _trayMicMuteItem = new Forms.ToolStripMenuItem("Mute My Mic") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayMicMuteItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            ToggleQuickMicMute();
            ShowHotkeyOsdIfEnabled(
                "",
                _audioEngine.MicMuted ? "Mic Muted" : "Mic Unmuted",
                _audioEngine.MicMuted ? AppleRed : AppleGreen);
        });

        _trayToggleItem = new Forms.ToolStripMenuItem("Pause / Resume Filtering") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayToggleItem.Click += (_, _) => Dispatcher.Invoke(ToggleMasterFilter);

        _trayModeAnyVoiceItem = new Forms.ToolStripMenuItem("Voice Mode: Any Voice (Shared PC)") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 3, 8, 3) };
        _trayModeAnyVoiceItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            SetUniversalVoiceMode(true);
            ShowHotkeyOsdIfEnabled("", "Mode: Any Voice (Shared PC)", AppleBlue);
        });

        _trayModeMyVoiceItem = new Forms.ToolStripMenuItem("Voice Mode: My Voice (Voice Lock)") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 3, 8, 3) };
        _trayModeMyVoiceItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            SetUniversalVoiceMode(false);
            ShowHotkeyOsdIfEnabled("", "Mode: My Voice (Voice Lock)", AppleGreen);
        });

        _trayMiniBarItem = new Forms.ToolStripMenuItem("Mini Bar Mode (Always on Top)") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayMiniBarItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            _uiTimer.Start();
            SetMiniBarMode(!_isMiniBarMode);
        });

        _trayPresetPoliteItem = new Forms.ToolStripMenuItem("Mode: Polite Nod") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 3, 8, 3) };
        _trayPresetPoliteItem.Click += (_, _) => Dispatcher.Invoke(() => ApplyPresetViaHotkey(IsolationPreset.PoliteNod, "", "Mode: Polite Nod", AppleGreen));

        _trayPresetSelectiveItem = new Forms.ToolStripMenuItem("Mode: Selective Hearing") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 3, 8, 3) };
        _trayPresetSelectiveItem.Click += (_, _) => Dispatcher.Invoke(() => ApplyPresetViaHotkey(IsolationPreset.SelectiveHearing, "", "Mode: Selective Hearing", AppleBlue));

        _trayPresetMuzzleItem = new Forms.ToolStripMenuItem("Mode: Full Muzzle") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 3, 8, 3) };
        _trayPresetMuzzleItem.Click += (_, _) => Dispatcher.Invoke(() => ApplyPresetViaHotkey(IsolationPreset.FullMuzzle, "", "Mode: Full Muzzle", AppleRed));

        _trayBlockedClampItem = new Forms.ToolStripMenuItem("Mute Blocked Voice") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayBlockedClampItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.BlockedVoiceEnabled = !_settings.BlockedVoiceEnabled;
            _audioEngine.Processor.UpdateSettings(_settings);
            SyncUiFromSettings();
            RefreshEnrollmentSummaries();
            SaveSettingsOnly();
        });

        _trayWhisperItem = new Forms.ToolStripMenuItem("Late-Night Whisper Boost") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayWhisperItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            SetWhisperBoostState(!_settings.WhisperBoostEnabled);
            ShowHotkeyOsdIfEnabled(
                "",
                _settings.WhisperBoostEnabled ? "Whisper Boost — Active" : "Whisper Boost — Off",
                _settings.WhisperBoostEnabled ? AppleBlue : AppleMuted);
        });

        _trayMicMenu = new Forms.ToolStripMenuItem("Microphone") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        if (_trayMicMenu.DropDown is Forms.ToolStripDropDownMenu subDrop)
        {
            subDrop.BackColor = System.Drawing.Color.FromArgb(28, 28, 30);
            subDrop.ForeColor = System.Drawing.Color.FromArgb(245, 245, 247);
            subDrop.Renderer = new DarkTrayMenuRenderer();
            subDrop.ShowImageMargin = true;
            subDrop.ShowCheckMargin = true;
        }

        _trayAboutItem = new Forms.ToolStripMenuItem("About PipeDown") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayAboutItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            RestoreFromTray();
            OpenSettingsView("about");
        });

        _trayViewLogItem = new Forms.ToolStripMenuItem("View Diagnostic Log") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayViewLogItem.Click += (_, _) => Dispatcher.Invoke(() => ViewDiagnosticLogBtn_Click(this, new RoutedEventArgs()));

        _trayUpdateItem = new Forms.ToolStripMenuItem("Check for Updates...") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayUpdateItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            RestoreFromTray();
            OpenSettingsView("system");
            CheckUpdatesBtn_Click(this, new RoutedEventArgs());
        });

        _trayExitItem = new Forms.ToolStripMenuItem("Quit PipeDown") { ForeColor = System.Drawing.Color.White, Padding = new Forms.Padding(6, 4, 8, 4) };
        _trayExitItem.Click += (_, _) => Dispatcher.Invoke(ExitApplication);

        menu.Opening += (_, _) => Dispatcher.Invoke(PopulateTrayMenuDynamicState);

        menu.Items.Add(_trayOpenItem);
        menu.Items.Add(_trayMiniBarItem);
        menu.Items.Add(_trayMicMuteItem);
        menu.Items.Add(_trayToggleItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayModeAnyVoiceItem);
        menu.Items.Add(_trayModeMyVoiceItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayPresetPoliteItem);
        menu.Items.Add(_trayPresetSelectiveItem);
        menu.Items.Add(_trayPresetMuzzleItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayBlockedClampItem);
        menu.Items.Add(_trayWhisperItem);
        menu.Items.Add(_trayMicMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayAboutItem);
        menu.Items.Add(_trayViewLogItem);
        menu.Items.Add(_trayUpdateItem);
        menu.Items.Add(_trayExitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _settings.FilterEnabled ? _iconActive : _iconBypassed,
            Text = _settings.FilterEnabled ? "PipeDown - Filtering On" : "PipeDown - Paused",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        UpdateTrayVisualState();
    }

    private void PopulateTrayMenuDynamicState()
    {
        UpdateTrayVisualState();
        if (_trayMicMenu == null) return;

        _trayMicMenu.DropDownItems.Clear();
        var physCaptures = _captureDevices.Where(d => !d.IsVirtualCable).ToList();
        string? curId = _audioEngine.ActiveInputDeviceId ?? _settings.PreferredInputDeviceId ?? _settings.LastRealMicDeviceId;

        foreach (var dev in physCaptures)
        {
            var capturedDev = dev;
            var item = new Forms.ToolStripMenuItem(capturedDev.Name)
            {
                ForeColor = System.Drawing.Color.White,
                Checked = string.Equals(capturedDev.Id, curId, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => Dispatcher.Invoke(() => ApplySelectedPhysicalMic(capturedDev));
            _trayMicMenu.DropDownItems.Add(item);
        }
        _trayMicMenu.Enabled = physCaptures.Count > 0;
    }

    private void UpdateTrayVisualState()
    {
        if (_trayIcon == null) return;
        bool activeIcon = _settings.FilterEnabled && !_audioEngine.MicMuted;
        _trayIcon.Icon = activeIcon ? _iconActive : _iconBypassed;
        _trayIcon.Text = _audioEngine.MicMuted
            ? "PipeDown - Mic Muted"
            : (_settings.FilterEnabled ? "PipeDown - Filtering On" : "PipeDown - Paused");
        if (_trayMicMuteItem != null)
        {
            _trayMicMuteItem.Checked = _audioEngine.MicMuted;
            _trayMicMuteItem.Text = _audioEngine.MicMuted ? "Unmute My Mic" : "Mute My Mic";
        }
        if (_trayToggleItem != null)
        {
            _trayToggleItem.Text = _settings.FilterEnabled
                ? "Pause Filtering (Use Normal Mic)"
                : "Turn On Filtering";
        }
        if (_trayModeAnyVoiceItem != null)
            _trayModeAnyVoiceItem.Checked = _settings.UniversalVoiceMode;
        if (_trayModeMyVoiceItem != null)
            _trayModeMyVoiceItem.Checked = !_settings.UniversalVoiceMode;
        if (_trayMiniBarItem != null)
            _trayMiniBarItem.Checked = _isMiniBarMode;
        if (_trayPresetPoliteItem != null)
            _trayPresetPoliteItem.Checked = _settings.FilterEnabled && _settings.ActivePreset == IsolationPreset.PoliteNod;
        if (_trayPresetSelectiveItem != null)
            _trayPresetSelectiveItem.Checked = _settings.FilterEnabled && _settings.ActivePreset == IsolationPreset.SelectiveHearing;
        if (_trayPresetMuzzleItem != null)
            _trayPresetMuzzleItem.Checked = _settings.FilterEnabled && _settings.ActivePreset == IsolationPreset.FullMuzzle;
        if (_trayBlockedClampItem != null)
        {
            _trayBlockedClampItem.Enabled = _blockedEmbedding.IsEnrolled;
            _trayBlockedClampItem.Checked = _blockedEmbedding.IsEnrolled && _settings.BlockedVoiceEnabled;
        }
        if (_trayWhisperItem != null)
        {
            _trayWhisperItem.Checked = _settings.WhisperBoostEnabled;
        }
    }

    // --- Device Routing & Non-Intrusive VB-Cable Status ---

    private void PopulateDevicesAndStartEngine()
    {
        _suppressUiEvents = true;
        try
        {
            _captureDevices = AudioDeviceManager.GetCaptureDevices();
            _renderDevices = AudioDeviceManager.GetRenderDevices();
            _defaultHeadphones = AudioDeviceManager.GetDefaultHeadphones(_renderDevices);
            _audioEngine.UpdateMonitorDevice(_defaultHeadphones?.Id);

            var physCaptures = _captureDevices.Where(d => !d.IsVirtualCable).ToList();
            InputMicCombo.ItemsSource = physCaptures;
            HomeInputMicCombo.ItemsSource = physCaptures;
            WizardMicCombo.ItemsSource = physCaptures;

            var selectedMic = AudioDeviceManager.ResolveSavedOrInitialMicrophone(
                _captureDevices,
                _settings.PreferredInputDeviceId ?? _settings.LastRealMicDeviceId,
                _settings.PreferredInputDeviceName,
                out bool waitingForSavedMic);
            InputMicCombo.SelectedItem = selectedMic;
            HomeInputMicCombo.SelectedItem = selectedMic;
            WizardMicCombo.SelectedItem = selectedMic;

            if (selectedMic is { IsVirtualCable: false })
            {
                _settings.PreferredInputDeviceId = selectedMic.Id;
                _settings.PreferredInputDeviceName = selectedMic.Name;
                _settings.LastRealMicDeviceId = selectedMic.Id;
                PreferredMicUpdated?.Invoke(selectedMic.Id);
                SaveSettingsOnly();
            }
            else if (waitingForSavedMic)
            {
                DiagnosticLogger.Info($"Startup: saved mic '{_settings.PreferredInputDeviceName ?? _settings.PreferredInputDeviceId}' not enumerated yet; waiting silently without overwriting preferences.");
            }

            var noneOption = new AudioDeviceInfo
            {
                Id = "",
                Name = "Test in App Only (Not Sent to Discord)",
                IsVirtualCable = false
            };

            var outputOptions = new List<AudioDeviceInfo> { noneOption };
            outputOptions.AddRange(_renderDevices.Where(d => d.IsVirtualCable));
            outputOptions.AddRange(_renderDevices.Where(d => !d.IsVirtualCable).Select(d => new AudioDeviceInfo
            {
                Id = d.Id,
                Name = $"{d.Name} [Speakers/Headphones]",
                IsDefault = false,
                IsVirtualCable = false
            }));

            OutputCableCombo.ItemsSource = outputOptions;
            var bestCable = AudioDeviceManager.SelectBestVirtualCableOutput(_renderDevices, _settings.PreferredOutputDeviceId);
            OutputCableCombo.SelectedItem = !_userSelectedTestInAppOnly && bestCable != null
                ? outputOptions.FirstOrDefault(o => o.Id == bestCable.Id) ?? noneOption
                : noneOption;

            DiagnosticLogger.Info($"PopulateDevices: captures={_captureDevices.Count}, renders={_renderDevices.Count}, selectedMic='{selectedMic?.Name ?? (waitingForSavedMic ? "(waiting)" : "(none)")}', cable='{bestCable?.Name ?? "(none)"}'.");

            RestartAudioStream();
            UpdateCableBannerState(OutputCableCombo.SelectedItem as AudioDeviceInfo);

            if (_settings.AutoSwitchWindowsMic && !_userSelectedTestInAppOnly && bestCable != null && selectedMic != null)
            {
                ActivateVirtualMicInWindowsSafe();
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateCableBannerState(AudioDeviceInfo? selectedOut)
    {
        bool hasAnyVirtual = _renderDevices.Any(d => d.IsVirtualCable);
        bool clearlyNamed = AudioDeviceManager.AreVbCableEndpointsNamedClearly();
        RenameCableDevicesBtn.Visibility = hasAnyVirtual && !clearlyNamed ? Visibility.Visible : Visibility.Collapsed;

        if (selectedOut is { IsVirtualCable: true } && !string.IsNullOrEmpty(selectedOut.Id))
        {
            MissingCableBanner.Visibility = Visibility.Collapsed;
            CableStatusText.Text = clearlyNamed
                ? $"Ready · Sending your clean voice to {AudioDeviceManager.PipeDownMicName}"
                : "Connected · Click 'Rename' so it shows up as PipeDown Microphone";
            CableStatusText.Foreground = new SolidColorBrush(AppleGreen);
            OpenCableWizardBtn.Content = "Setup";
        }
        else if (!string.IsNullOrEmpty(selectedOut?.Id) && selectedOut is { IsVirtualCable: false })
        {
            MissingCableBanner.Visibility = Visibility.Visible;
            CableBannerShortText.Text = "Output is going to speakers instead of PipeDown Mic";
            CableStatusText.Text = "Heads up: Output is set to your speakers/headphones instead of PipeDown Microphone.";
            CableStatusText.Foreground = new SolidColorBrush(AppleRed);
            OpenCableWizardBtn.Content = "Fix Setup";
        }
        else if (hasAnyVirtual)
        {
            MissingCableBanner.Visibility = Visibility.Visible;
            CableBannerShortText.Text = "Select PipeDown Microphone in Settings → Devices";
            CableStatusText.Text = "Virtual mic is installed — pick PipeDown above so Discord and games hear your clean voice.";
            CableStatusText.Foreground = new SolidColorBrush(AppleAmber);
            OpenCableWizardBtn.Content = "Setup Help";
        }
        else
        {
            MissingCableBanner.Visibility = Visibility.Visible;
            CableBannerShortText.Text = "Virtual mic setup needed for Discord & games";
            CableStatusText.Text = "PipeDown Microphone isn't installed yet. Click 'Install' for quick 1-click setup.";
            CableStatusText.Foreground = new SolidColorBrush(AppleAmber);
            OpenCableWizardBtn.Content = "Install";
        }

        if (OnboardingView.Visibility == Visibility.Visible)
            RefreshWizardDriverCard();
    }

    private void RestartAudioStream()
    {
        var mic = InputMicCombo.SelectedItem as AudioDeviceInfo ?? HomeInputMicCombo.SelectedItem as AudioDeviceInfo;
        var outDev = OutputCableCombo.SelectedItem as AudioDeviceInfo;

        string? startMicId = mic?.Id ?? _settings.PreferredInputDeviceId ?? _settings.LastRealMicDeviceId;
        string? startMicName = mic?.Name ?? _settings.PreferredInputDeviceName;
        if (mic is { IsVirtualCable: false })
        {
            _settings.PreferredInputDeviceId = mic.Id;
            _settings.PreferredInputDeviceName = mic.Name;
        }

        string? outId = outDev?.Id;
        if (outDev is { IsVirtualCable: true })
            _settings.PreferredOutputDeviceId = outDev.Id;
        else if (outDev != null && !string.IsNullOrEmpty(outDev.Id))
            _settings.PreferredOutputDeviceId = null;

        _audioEngine.Start(startMicId, startMicName, outId, _defaultHeadphones?.Id);
    }

    // --- UI Synchronization & 30 FPS Telemetry Loop ---

    private void SyncUiFromSettings()
    {
        _suppressUiEvents = true;
        try
        {
            SliderNeuralIso.Value = Math.Round(_settings.NeuralVoiceIsolation * 100f);
            SliderSmoothing.Value = Math.Round(_settings.VoiceSmoothingAgc * 100f);
            SliderSilence.Value = Math.Round(_settings.SilenceCleanup * 100f);
            SliderGain.Value = Math.Round(_settings.OutputGainDb, 1);

            SliderTargetSens.Value = Math.Round(_settings.TargetVoiceSensitivity * 100f);
            SliderBlockedThresh.Value = Math.Round(_settings.BlockedVoiceThreshold * 100f);
            SliderDistanceGate.Value = Math.Round(_settings.CloseMicDistanceGate * 100f);
            ValDistanceGateText.Text = $"{_settings.CloseMicDistanceGate * 100f:F0}%";
            BlockedVoiceEnableCheck.IsChecked = _settings.BlockedVoiceEnabled;

            ModeAnyVoiceRadio.IsChecked = _settings.UniversalVoiceMode;
            ModeMyVoiceRadio.IsChecked = !_settings.UniversalVoiceMode;
            HomeAnyVoiceSection.Visibility = _settings.UniversalVoiceMode ? Visibility.Visible : Visibility.Collapsed;
            HomeMyVoiceSection.Visibility = _settings.UniversalVoiceMode ? Visibility.Collapsed : Visibility.Visible;
            HomeMiddleCardHeader.Text = _settings.UniversalVoiceMode ? "SHARED PC SOUND" : "VOICES";
            HomeMiddleCardLinkBtn.Content = _settings.UniversalVoiceMode ? "Sound & EQ" : "Fine-Tune";
            TargetPickupCalibrationPanel.Opacity = _settings.UniversalVoiceMode ? 0.48 : 1.0;
            DistanceGateCalibrationPanel.Opacity = _settings.UniversalVoiceMode ? 1.0 : 0.48;
            MiniModeBtn.Content = _settings.UniversalVoiceMode ? "Any Voice" : "My Voice";

            StudioToneCheck.IsChecked = _settings.StudioTonePolish;
            CloseToTrayCheck.IsChecked = _settings.MinimizeToTrayOnClose;
            SettingsAutostartCheck.IsChecked = _settings.StartWithWindows;
            SettingsAutoSwitchMicCheck.IsChecked = _settings.AutoSwitchWindowsMic;
            SettingsOsdOverlayCheck.IsChecked = _settings.ShowHotkeyOsdOverlay;
            SettingsGamingBufferCheck.IsChecked = _settings.GamingBufferMode;
            SettingsHybrid48kCheck.IsChecked = _settings.Hybrid48kStudioMode;
            SettingsEcoIdleCheck.IsChecked = _settings.EcoIdleGpuSleep;
            SettingsAutoUpdateCheck.IsChecked = _settings.AutoCheckUpdates;
            SettingsWhisperCheck.IsChecked = _settings.WhisperBoostEnabled;
            SettingsScreamTamerCheck.IsChecked = _settings.ClutchScreamTamer;
            SettingsClickShaverCheck.IsChecked = _settings.KeyboardClickShaver;

            PresetMuzzleRadio.IsChecked = _settings.ActivePreset == IsolationPreset.FullMuzzle;
            PresetSelectiveRadio.IsChecked = _settings.ActivePreset == IsolationPreset.SelectiveHearing;
            PresetPoliteRadio.IsChecked = _settings.ActivePreset == IsolationPreset.PoliteNod;

            MicHeadsetRadio.IsChecked = _settings.MicType == MicrophoneType.Headset;
            MicCondenserRadio.IsChecked = _settings.MicType == MicrophoneType.Condenser;
            MicDynamicRadio.IsChecked = _settings.MicType == MicrophoneType.Dynamic;
            MicLaptopRadio.IsChecked = _settings.MicType == MicrophoneType.LaptopWebcam;

            SyncCustomEqControlsFromSettings();
            UpdateSliderLabels();
            UpdatePresetExplanation();
            RefreshProviderStatusText();
            UpdateMasterPowerVisuals();
            SyncQuickMuteButtonVisual();
            SyncWhisperButtonVisual();
            SyncMonitorButtonsVisual();
            UpdateTrayVisualState();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdatePresetExplanation()
    {
        LblPresetExplain.Text = _settings.ActivePreset switch
        {
            IsolationPreset.FullMuzzle => "Strongest blocking for loud rooms — cuts background talkers, fans, and noise.",
            IsolationPreset.SelectiveHearing => "Best for everyday calls — keeps your voice clear while tuning out nearby voices.",
            IsolationPreset.PoliteNod => "Gentle filtering — keeps your voice warm while muting a blocked speaker when you're quiet.",
            _ => "Custom sound settings active."
        };
    }

    private void UpdateSliderLabels()
    {
        ValNeuralIsoText.Text = $"{SliderNeuralIso.Value:F0}%";
        ValSmoothingText.Text = $"{SliderSmoothing.Value:F0}%";
        ValSilenceText.Text = $"{SliderSilence.Value:F0}%";
        double g = SliderGain.Value;
        ValGainText.Text = g >= 0 ? $"+{g:F1} dB" : $"{g:F1} dB";
    }

    private void RefreshEnrollmentSummaries()
    {
        if (!_audioEngine.Processor.TseEngine.IsModelLoaded)
        {
            TargetProfilePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 69, 58));
            TargetProfilePillText.Text = "Error";
            TargetProfilePillText.Foreground = new SolidColorBrush(AppleRed);
            TargetEnrollmentStatusText.Text = "Voice filtering files missing — please reinstall PipeDown";
        }
        else if (_targetTseEnrollment.IsEnrolled)
        {
            TargetProfilePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(34, 48, 209, 88));
            TargetProfilePillText.Text = "Ready";
            TargetProfilePillText.Foreground = new SolidColorBrush(AppleGreen);
            TargetEnrollmentStatusText.Text = "Only your voice comes through in calls";
            EnrollTargetBtn.Content = "Redo";
        }
        else
        {
            TargetProfilePill.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, 255, 159, 10));
            TargetProfilePillText.Text = "Needed";
            TargetProfilePillText.Foreground = new SolidColorBrush(AppleAmber);
            TargetEnrollmentStatusText.Text = "Read out loud for a few seconds so PipeDown learns your voice";
            EnrollTargetBtn.Content = "Record";
        }

        ResetTargetProfileBtn.IsEnabled = _targetTseEnrollment.IsEnrolled;
        ResetTargetProfileBtn.Opacity = _targetTseEnrollment.IsEnrolled ? 1.0 : 0.35;

        if (_blockedEmbedding.IsEnrolled)
        {
            int slots = _blockedEmbedding.VoiceSlotCount;
            string slotSuffix = slots > 1 ? $" · {slots} samples saved" : "";
            BlockedProfilePill.Background = _settings.BlockedVoiceEnabled ? BadgeBgRed : BadgeBgMuted;
            BlockedProfilePillText.Text = _settings.BlockedVoiceEnabled ? (slots > 1 ? $"Active ({slots})" : "Active") : "Paused";
            BlockedProfilePillText.Foreground = _settings.BlockedVoiceEnabled ? BrushRed : BrushMuted;
            BlockedEnrollmentStatusText.Text = _settings.BlockedVoiceEnabled
                ? $"Completely muted when you aren't talking{slotSuffix}"
                : "Automatic muting for this person is paused";
            EnrollBlockedBtn.Content = "Redo";
            AddBlockedVoiceBtn.Visibility = slots < CamPlusPlusEncoder.MaxBlockedVoiceSlots ? Visibility.Visible : Visibility.Collapsed;
            BlockedAvatarBadge.Opacity = _settings.BlockedVoiceEnabled ? 1.0 : 0.45;
        }
        else
        {
            BlockedProfilePill.Background = BadgeBgMuted;
            BlockedProfilePillText.Text = "Optional";
            BlockedProfilePillText.Foreground = BrushMuted;
            BlockedEnrollmentStatusText.Text = "Record someone nearby to mute them when you're quiet";
            EnrollBlockedBtn.Content = "Record";
            AddBlockedVoiceBtn.Visibility = Visibility.Collapsed;
            BlockedAvatarBadge.Opacity = 0.55;
        }

        ResetBlockedProfileBtn.IsEnabled = _blockedEmbedding.IsEnrolled;
        ResetBlockedProfileBtn.Opacity = _blockedEmbedding.IsEnrolled ? 1.0 : 0.35;
        UpdateTrayVisualState();
    }

    private void UpdateMasterPowerVisuals()
    {
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        MasterToggleSwitch.IsChecked = _settings.FilterEnabled;
        _suppressUiEvents = prev;

        HeaderActiveDot.Fill = _audioEngine.MicMuted
            ? BrushRed
            : (_settings.FilterEnabled ? BrushGreen : BrushSubtleGray);
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_audioEngine.MonitorEnabled && (DateTime.UtcNow - _monitorStartedUtc).TotalSeconds >= 120.0)
        {
            DisableSelfMonitoringSafe();
        }

        // Fail-safe watchdog: never leave Push-to-Mute / Push-to-Talk stuck if key-up happened during UAC or elevation
        if (_isMuteKeyHeld && !_hotkeyManager.VerifyHeldActionStillDown(HotkeyAction.ToggleMicMute))
        {
            HandleMuteHotkeyUp();
        }

        if (WindowState == WindowState.Minimized || !IsVisible)
            return;

        MicPrivacyBanner.Visibility = _audioEngine.IsMicPrivacyBlocked ? Visibility.Visible : Visibility.Collapsed;

        // Poll Windows physical + virtual mic volume/mute health every ~2.5s
        if (_micHealthPollTicks == 0)
            PollWindowsMicHealth();
        _micHealthPollTicks = (_micHealthPollTicks + 1) % 75;

        var tel = _audioEngine.Processor.Telemetry;
        if (SettingsView.Visibility == Visibility.Visible && PaneSystem.Visibility == Visibility.Visible)
        {
            if (_calTextThrottleTicks == 0)
                PerfBadgeText.Text = $"{tel.CpuUsagePercent:F1}% CPU";
            RefreshProviderStatusText();
        }

        static double DbToFraction(float db) => Math.Clamp((db + 65.0) / 65.0, 0.0, 1.0);
        double rawInFrac = DbToFraction(tel.InputDb);
        double rawOutFrac = (_audioEngine.MicMuted || tel.OutputDb <= -68f) ? 0.0 : DbToFraction(tel.OutputDb);

        // Smooth VU-style attack/release ballistics on bar widths and dB envelopes
        _smoothInFrac = SmoothVuFraction(_smoothInFrac, rawInFrac, ref _inPeakHoldTicks);
        _smoothOutFrac = _audioEngine.MicMuted
            ? _smoothOutFrac * 0.55
            : SmoothVuFraction(_smoothOutFrac, rawOutFrac, ref _outPeakHoldTicks);
        if (_smoothOutFrac < 0.004) _smoothOutFrac = 0.0;

        double targetInDb = Math.Clamp((double)tel.InputDb, -70.0, 0.0);
        double targetOutDb = (_audioEngine.MicMuted || tel.OutputDb <= -68f) ? -70.0 : Math.Clamp((double)tel.OutputDb, -70.0, 0.0);
        _smoothInDb = targetInDb > _smoothInDb
            ? _smoothInDb + (targetInDb - _smoothInDb) * 0.25
            : _smoothInDb + (targetInDb - _smoothInDb) * 0.09;
        _smoothOutDb = targetOutDb > _smoothOutDb
            ? _smoothOutDb + (targetOutDb - _smoothOutDb) * 0.25
            : _smoothOutDb + (targetOutDb - _smoothOutDb) * 0.09;

        _smoothTargetSim = tel.TargetSimilarity > _smoothTargetSim
            ? _smoothTargetSim + (tel.TargetSimilarity - _smoothTargetSim) * 0.28
            : _smoothTargetSim + (tel.TargetSimilarity - _smoothTargetSim) * 0.12;
        _smoothBlockedSim = tel.BlockedSimilarity > _smoothBlockedSim
            ? _smoothBlockedSim + (tel.BlockedSimilarity - _smoothBlockedSim) * 0.28
            : _smoothBlockedSim + (tel.BlockedSimilarity - _smoothBlockedSim) * 0.12;

        _calTextThrottleTicks = (_calTextThrottleTicks + 1) % 5;

        // Stabilize live speaker status (~1.2s hold across natural conversation pauses)
        LiveSpeakerStatus stabilizedStatus = UpdateStabilizedSpeakerStatus(tel);

        // Update Calm ~1.0s Hold Flags for "Your Mic" and "Clean Voice"
        UpdateCalmMeterWordStates(tel, stabilizedStatus);

        // Update Home View Live Voice Visualizer & Smooth VU Meter Strip
        if (HomeView.Visibility == Visibility.Visible)
        {
            UpdateVoiceVisualizer(stabilizedStatus, tel.IsEcoSleeping);

            double hInW = HomeInputMeterTrack.ActualWidth;
            if (hInW > 10) HomeInputMeterFill.Width = hInW * _smoothInFrac;

            double hOutW = HomeOutputMeterTrack.ActualWidth;
            if (hOutW > 10)
            {
                HomeOutputMeterFill.Width = hOutW * _smoothOutFrac;
                System.Windows.Media.Color targetMeterColor = (_audioEngine.MicMuted || stabilizedStatus == LiveSpeakerStatus.BlockedMuted)
                    ? AppleRed
                    : (stabilizedStatus == LiveSpeakerStatus.BothSpeaking ? AppleBlue : AppleGreen);
                _homeOutMeterBrush.Color = LerpColor(_homeOutMeterBrush.Color, targetMeterColor, 0.24);
            }

            HomeInputDbText.Text = _homeInputActive ? "Picking Up" : "Quiet";
            HomeInputDbText.Foreground = _homeInputActive ? BrushGreen : BrushMuted;

            if (_audioEngine.MicMuted)
            {
                HomeOutputDbText.Text = "Muted";
                HomeOutputDbText.Foreground = BrushRed;
            }
            else if (!_settings.FilterEnabled)
            {
                HomeOutputDbText.Text = _homeInputActive ? "Normal Mic" : "Quiet";
                HomeOutputDbText.Foreground = BrushMuted;
            }
            else if (stabilizedStatus == LiveSpeakerStatus.BlockedMuted)
            {
                HomeOutputDbText.Text = "Muted";
                HomeOutputDbText.Foreground = BrushRed;
            }
            else if (_homeOutputActive)
            {
                HomeOutputDbText.Text = "Sending";
                HomeOutputDbText.Foreground = BrushGreen;
            }
            else
            {
                HomeOutputDbText.Text = "Silent";
                HomeOutputDbText.Foreground = BrushMuted;
            }
        }

        // Update Settings -> Fine-Tune Detailed Meters & Voice Match Bars
        if (SettingsView.Visibility == Visibility.Visible && PaneCalibration.Visibility == Visibility.Visible)
        {
            double inW = InputMeterTrack.ActualWidth;
            if (inW > 10) InputMeterFill.Width = inW * _smoothInFrac;

            double supW = SuppressedMeterTrack.ActualWidth;
            if (supW > 10)
            {
                SuppressedMeterFill.Width = supW * DbToFraction(tel.SuppressedOtherDb);
                SuppressedPeakMarker.Margin = new Thickness(Math.Clamp(supW * DbToFraction(tel.SuppressedPeakDb) - 1.0, 0, supW - 2), 0, 0, 0);
            }

            double outW = OutputMeterTrack.ActualWidth;
            if (outW > 10) OutputMeterFill.Width = outW * _smoothOutFrac;

            if (_calTextThrottleTicks == 0)
            {
                InputDbText.Text = $"{_smoothInDb:F0} dB";
                OutputDbText.Text = (_audioEngine.MicMuted || _smoothOutDb <= -64.0) ? "Silent" : $"{_smoothOutDb:F0} dB";

                if (tel.IsUniversalModeActive && _settings.FilterEnabled)
                {
                    string sign = tel.AgcGainDb >= 0 ? "+" : "";
                    AiAgcBadgeText.Text = $"Any Voice 48 kHz Active · Auto Volume {sign}{tel.AgcGainDb:F1} dB";
                }
                else if (!tel.IsNeuralTseActive)
                {
                    AiAgcBadgeText.Text = _targetTseEnrollment.IsEnrolled ? "Filtering Paused" : "Record My Voice First";
                }
                else
                {
                    string sign = tel.AgcGainDb >= 0 ? "+" : "";
                    AiAgcBadgeText.Text = $"Filtering Active · Auto Volume {sign}{tel.AgcGainDb:F1} dB";
                }

                if (stabilizedStatus == LiveSpeakerStatus.BlockedMuted || tel.IsBlockedVoiceClamped)
                {
                    SuppressedStatusText.Text = "Muted";
                    SuppressedStatusText.Foreground = BrushRed;
                }
                else if (tel.IsOtherVoiceSuppressed)
                {
                    SuppressedStatusText.Text = $"-{tel.SuppressionReductionDb:F0} dB";
                    SuppressedStatusText.Foreground = BrushAmber;
                }
                else
                {
                    SuppressedStatusText.Text = "Quiet";
                    SuppressedStatusText.Foreground = BrushMuted;
                }

                ValTargetSensText.Text = $"Match {_smoothTargetSim * 100:F0}%  ·  Goal {_settings.TargetVoiceSensitivity * 100:F0}%";
                ValBlockedThreshText.Text = $"Match {_smoothBlockedSim * 100:F0}%  ·  Cut-Off {_settings.BlockedVoiceThreshold * 100:F0}%";
            }

            double tSimW = TargetSimTrack.ActualWidth;
            if (tSimW > 10)
            {
                TargetSimFill.Width = tSimW * Math.Clamp(_smoothTargetSim, 0f, 1f);
                TargetThreshTick.Margin = new Thickness(Math.Clamp(tSimW * _settings.TargetVoiceSensitivity - 1.25, 0, tSimW - 3), 0, 0, 0);
            }

            double bSimW = BlockedSimTrack.ActualWidth;
            if (bSimW > 10)
            {
                BlockedSimFill.Width = bSimW * Math.Clamp(_smoothBlockedSim, 0f, 1f);
                BlockedThreshTick.Margin = new Thickness(Math.Clamp(bSimW * _settings.BlockedVoiceThreshold - 1.25, 0, bSimW - 3), 0, 0, 0);
            }
        }

        // Plain-English status caption next to the Hero pill (synchronized with stabilized pill state)
        string desiredCaption;
        if (_audioEngine.MicMuted)
        {
            desiredCaption = "Everyone Hears Silence";
        }
        else if (_audioEngine.IsMicDisconnectedWaiting)
        {
            desiredCaption = "Waiting for Mic";
        }
        else if (!string.IsNullOrEmpty(_audioEngine.ActiveError))
        {
            desiredCaption = "Check Mic Settings";
        }
        else if (!_settings.FilterEnabled)
        {
            desiredCaption = "Filtering Off";
        }
        else if (!_settings.UniversalVoiceMode && !_targetTseEnrollment.IsEnrolled)
        {
            desiredCaption = "Setup Needed";
        }
        else if (stabilizedStatus == LiveSpeakerStatus.BlockedMuted)
        {
            desiredCaption = "Room Muted";
        }
        else if (_settings.WhisperBoostEnabled)
        {
            desiredCaption = "Whisper Boost On";
        }
        else if (_settings.UniversalVoiceMode)
        {
            desiredCaption = "Any Voice · On";
        }
        else
        {
            desiredCaption = "Filtering On";
        }

        // Hero + Fine-Tune Status Pill Target Selection
        if (_audioEngine.MicMuted)
        {
            SetLiveBadgeTarget("Mic Muted", AppleRed,
                System.Windows.Media.Color.FromArgb(36, 255, 69, 58),
                System.Windows.Media.Color.FromArgb(72, 255, 69, 58));
        }
        else if (_audioEngine.IsMicDisconnectedWaiting)
        {
            SetLiveBadgeTarget("Mic Unplugged", AppleAmber,
                System.Windows.Media.Color.FromArgb(36, 255, 159, 10),
                System.Windows.Media.Color.FromArgb(72, 255, 159, 10));
        }
        else if (!string.IsNullOrEmpty(_audioEngine.ActiveError))
        {
            SetLiveBadgeTarget(_audioEngine.ActiveError, AppleRed,
                System.Windows.Media.Color.FromArgb(36, 255, 69, 58),
                System.Windows.Media.Color.FromArgb(72, 255, 69, 58));
        }
        else if (!_settings.FilterEnabled)
        {
            SetLiveBadgeTarget("Paused", AppleMuted,
                System.Windows.Media.Color.FromArgb(34, 142, 142, 147),
                System.Windows.Media.Color.FromArgb(72, 142, 142, 147));
        }
        else if (!_settings.UniversalVoiceMode && !_targetTseEnrollment.IsEnrolled)
        {
            SetLiveBadgeTarget("Record Voice to Start", AppleAmber,
                System.Windows.Media.Color.FromArgb(36, 255, 159, 10),
                System.Windows.Media.Color.FromArgb(72, 255, 159, 10));
        }
        else
        {
            switch (stabilizedStatus)
            {
                case LiveSpeakerStatus.BlockedMuted:
                    SetLiveBadgeTarget("Other Voice Muted", AppleRed,
                        System.Windows.Media.Color.FromArgb(36, 255, 69, 58),
                        System.Windows.Media.Color.FromArgb(72, 255, 69, 58));
                    break;
                case LiveSpeakerStatus.BothSpeaking:
                    SetLiveBadgeTarget("Keeping Only My Voice", AppleBlue,
                        System.Windows.Media.Color.FromArgb(36, 10, 132, 255),
                        System.Windows.Media.Color.FromArgb(72, 10, 132, 255));
                    break;
                case LiveSpeakerStatus.TargetSpeaking:
                    SetLiveBadgeTarget(_settings.UniversalVoiceMode ? "Voice Active" : "My Voice", AppleGreen,
                        System.Windows.Media.Color.FromArgb(36, 48, 209, 88),
                        System.Windows.Media.Color.FromArgb(72, 48, 209, 88));
                    break;
                default:
                    if (tel.IsEcoSleeping)
                    {
                        SetLiveBadgeTarget("Sleeping · Power Saver", AppleEcoCyan,
                            System.Windows.Media.Color.FromArgb(30, 100, 210, 255),
                            System.Windows.Media.Color.FromArgb(72, 100, 210, 255));
                    }
                    else
                    {
                        SetLiveBadgeTarget("Quiet", AppleMuted,
                            System.Windows.Media.Color.FromArgb(34, 142, 142, 147),
                            System.Windows.Media.Color.FromArgb(72, 142, 142, 147));
                    }
                    break;
            }
        }

        // Advance smooth ~250 ms color & text crossfade on the top-left Hero pill and caption
        StepLiveBadgeAnimation(desiredCaption);

        // Onboarding Step 2 Live Mic Check
        if (OnboardingView.Visibility == Visibility.Visible && _wizardStep == 2)
        {
            double wMicW = WizMicMeterTrack.ActualWidth;
            if (wMicW > 10) WizMicMeterFill.Width = wMicW * _smoothInFrac;
            WizMicDbText.Text = !_homeInputActive
                ? "Quiet"
                : (_smoothInDb > -6.0 ? "A Bit Loud" : "Sounds Good!");
        }

        // Voice Recording Progress + Friendly Live Coach
        if (_audioEngine.Processor.IsRecordingEnrollment)
        {
            if (_audioEngine.IsMicDisconnectedWaiting || _audioEngine.IsMicPrivacyBlocked)
            {
                var abortedRole = _audioEngine.Processor.ActiveEnrollmentRole;
                _audioEngine.Processor.CancelEnrollmentRecording();
                EnrollmentModal.Visibility = Visibility.Collapsed;
                if (OnboardingView.Visibility == Visibility.Visible)
                {
                    if (abortedRole == EnrollmentRole.TargetKeep)
                    {
                        WizTargetStatusLabel.Text = "Click Start Recording and read out loud";
                        WizTargetTimeText.Text = "0.0s / 15s";
                        WizTargetProgressBar.Value = 0;
                        WizRecordTargetBtn.Content = "Start Recording";
                        WizFinishTargetEarlyBtn.IsEnabled = false;
                    }
                    else
                    {
                        WizBlockedStatusLabel.Text = "Stay quiet while they read out loud";
                        WizBlockedTimeText.Text = "0.0s / 15s";
                        WizBlockedProgressBar.Value = 0;
                        WizRecordBlockedBtn.Content = "Record Other Voice";
                        WizFinishBlockedEarlyBtn.IsEnabled = false;
                    }
                }
                ShowDarkDialog(
                    "Recording Stopped",
                    _audioEngine.IsMicPrivacyBlocked
                        ? "Windows blocked access to your microphone during recording. Allow microphone access in Windows Privacy settings, then try again."
                        : "Your microphone disconnected during recording. Reconnect it and try again.",
                    "OK");
                return;
            }

            float p = _audioEngine.Processor.EnrollmentProgress * 100f;
            float elapsedSec = _audioEngine.Processor.EnrollmentElapsedSeconds;
            float totalSec = Math.Max(1f, _audioEngine.Processor.EnrollmentDurationSeconds);
            float liveDb = _audioEngine.Processor.EnrollmentLiveInputDb;
            float voicedSec = _audioEngine.Processor.EnrollmentVoicedSeconds;
            bool isTargetRole = _audioEngine.Processor.ActiveEnrollmentRole == EnrollmentRole.TargetKeep;
            bool canFinishEarly = elapsedSec >= 6.0f && voicedSec >= 2.5f;

            string coachMsg;
            SolidColorBrush coachBrush;
            if (elapsedSec >= 1.8f && voicedSec < 0.25f && liveDb < -52f)
            {
                coachMsg = "No sound yet — check if your mic is muted!";
                coachBrush = BrushAmber;
            }
            else if (liveDb > -4.5f)
            {
                coachMsg = "A little loud — move slightly back from the mic";
                coachBrush = BrushAmber;
            }
            else if (canFinishEarly)
            {
                coachMsg = "Sounds great! Keep reading or click Done";
                coachBrush = BrushGreen;
            }
            else if (liveDb > -48f)
            {
                coachMsg = isTargetRole ? "Sounds good — keep reading out loud..." : "Hearing them clearly — keep talking...";
                coachBrush = isTargetRole ? BrushBlue : BrushRed;
            }
            else
            {
                coachMsg = isTargetRole ? "Listening — start reading out loud..." : "Stay quiet while the other person talks...";
                coachBrush = BrushMuted;
            }

            if (OnboardingView.Visibility == Visibility.Visible)
            {
                if (isTargetRole)
                {
                    WizTargetProgressBar.Value = p;
                    WizTargetTimeText.Text = $"{elapsedSec:F1}s / {totalSec:F0}s";
                    WizTargetStatusLabel.Text = coachMsg;
                    WizTargetStatusLabel.Foreground = coachBrush;
                    WizFinishTargetEarlyBtn.IsEnabled = canFinishEarly;
                }
                else
                {
                    WizBlockedProgressBar.Value = p;
                    WizBlockedTimeText.Text = $"{elapsedSec:F1}s / {totalSec:F0}s";
                    WizBlockedStatusLabel.Text = coachMsg;
                    WizBlockedStatusLabel.Foreground = coachBrush;
                    WizFinishBlockedEarlyBtn.IsEnabled = canFinishEarly;
                }
            }
            else
            {
                EnrollProgressBar.Value = p;
                EnrollPercentLabel.Text = $"{elapsedSec:F1}s / {totalSec:F0}s";
                EnrollProgressStatus.Text = coachMsg;
                EnrollProgressStatus.Foreground = coachBrush;
                FinishEnrollEarlyBtn.IsEnabled = canFinishEarly;
            }

            if (p >= 100f)
                CompleteVoiceEnrollment();
        }

        // 10s Voice Check Sheet Progress
        if (_audioEngine.Processor.IsRecordingAbTest)
        {
            if (_audioEngine.IsMicDisconnectedWaiting || _audioEngine.IsMicPrivacyBlocked)
            {
                _audioEngine.Processor.CancelAbTestRecording();
                RecordAbBtn.Content = "Record 10-Second Test";
                AbProgressBar.Value = 0;
                AbTimeText.Text = "0.0s / 10s";
                AbStatusText.Text = "Microphone disconnected — reconnect and try again.";
                return;
            }

            float progress = _audioEngine.Processor.AbTestProgress;
            int remSec = Math.Max(1, (int)Math.Ceiling((1f - progress) * 10f));
            double elapsedSec = Math.Clamp(progress * 10.0, 0.0, 10.0);
            AbProgressBar.Value = progress * 100.0;
            AbTimeText.Text = $"{elapsedSec:F1}s / 10s";
            RecordAbBtn.Content = $"Recording ({remSec}s)...";
            AbStatusText.Text = "Speak together now...";
        }
        else if (RecordAbBtn.Content is string rs && rs.StartsWith("Recording"))
        {
            RecordAbBtn.Content = "Record Again";
            AbProgressBar.Value = 100;
            AbTimeText.Text = "10.0s / 10s";
            var (raw, clean) = _audioEngine.Processor.GetAbTestBuffers();
            bool has = raw != null && clean != null;
            PlayRawBtn.IsEnabled = has;
            PlayCleanBtn.IsEnabled = has;
            AbStatusText.Text = has ? "Sample ready — compare below" : "Ready to record";
        }
        else if (!_audioEngine.IsPlayingClip && AbStatusText.Text.StartsWith("Playing ", StringComparison.Ordinal))
        {
            AbStatusText.Text = "Switch back and forth to hear the difference.";
            ResetPlaybackButtonHighlights();
        }
    }

    private static double SmoothVuFraction(double current, double target, ref int peakHoldTicks)
    {
        if (target >= current)
        {
            peakHoldTicks = 4; // ~130 ms micro-hold bridges syllable consonant dips smoothly
            return current + (target - current) * 0.24; // ~110 ms silky rise
        }

        if (peakHoldTicks > 0)
        {
            peakHoldTicks--;
            return current + (target - current) * 0.025;
        }

        double next = current + (target - current) * 0.085; // ~420 ms smooth VU release glide
        return next < 0.004 ? 0.0 : next;
    }

    private static System.Windows.Media.Color LerpColor(System.Windows.Media.Color a, System.Windows.Media.Color b, double t)
    {
        static byte LerpByte(byte c1, byte c2, double factor)
        {
            double diff = c2 - c1;
            if (Math.Abs(diff) <= 1.2) return c2;
            return (byte)Math.Clamp((int)Math.Round(c1 + diff * factor), 0, 255);
        }

        return System.Windows.Media.Color.FromArgb(
            LerpByte(a.A, b.A, t),
            LerpByte(a.R, b.R, t),
            LerpByte(a.G, b.G, t),
            LerpByte(a.B, b.B, t));
    }

    private LiveSpeakerStatus UpdateStabilizedSpeakerStatus(in RealtimeTelemetry tel)
    {
        if (_audioEngine.MicMuted || !_settings.FilterEnabled || (!_settings.UniversalVoiceMode && !_targetTseEnrollment.IsEnrolled) || _audioEngine.IsMicDisconnectedWaiting)
        {
            _onsetTargetTicks = 0;
            _onsetBothTicks = 0;
            _onsetBlockedTicks = 0;
            _speechHoldTicks = 0;
            _bothHoldTicks = 0;
            _blockedHoldTicks = 0;
            _stabilizedSpeakerStatus = LiveSpeakerStatus.Idle;
            return _stabilizedSpeakerStatus;
        }

        switch (tel.SpeakerStatus)
        {
            case LiveSpeakerStatus.BothSpeaking:
                _onsetBothTicks++;
                _onsetTargetTicks++;
                _onsetBlockedTicks = 0;
                if (_onsetBothTicks >= 2)
                {
                    _bothHoldTicks = 28;   // ~0.92s calm hold in "Keeping Only My Voice"
                    _speechHoldTicks = 38; // ~1.25s calm hold before returning to "Quiet"
                    _blockedHoldTicks = 0;
                    _stabilizedSpeakerStatus = LiveSpeakerStatus.BothSpeaking;
                }
                break;

            case LiveSpeakerStatus.TargetSpeaking:
                _onsetTargetTicks++;
                _onsetBothTicks = 0;
                _onsetBlockedTicks = 0;
                if (_onsetTargetTicks >= 2)
                {
                    _speechHoldTicks = 38; // ~1.25s hold bridges natural pauses between words/sentences
                    _blockedHoldTicks = 0;
                    if (_bothHoldTicks > 0)
                    {
                        _bothHoldTicks--;
                        _stabilizedSpeakerStatus = LiveSpeakerStatus.BothSpeaking;
                    }
                    else
                    {
                        _stabilizedSpeakerStatus = LiveSpeakerStatus.TargetSpeaking;
                    }
                }
                break;

            case LiveSpeakerStatus.BlockedMuted:
                _onsetBlockedTicks++;
                _onsetTargetTicks = 0;
                _onsetBothTicks = 0;
                int requiredBlockedTicks = _speechHoldTicks > 0 ? 4 : 2;
                if (_onsetBlockedTicks >= requiredBlockedTicks)
                {
                    _blockedHoldTicks = 36; // ~1.20s hold keeps "Other Voice Muted" steady across their sentence
                    _speechHoldTicks = 0;
                    _bothHoldTicks = 0;
                    _stabilizedSpeakerStatus = LiveSpeakerStatus.BlockedMuted;
                }
                else if (_speechHoldTicks > 0)
                {
                    _speechHoldTicks--;
                }
                break;

            default:
                _onsetTargetTicks = 0;
                _onsetBothTicks = 0;
                _onsetBlockedTicks = 0;

                if (_bothHoldTicks > 0)
                {
                    _bothHoldTicks--;
                    if (_speechHoldTicks > 0) _speechHoldTicks--;
                    _stabilizedSpeakerStatus = _bothHoldTicks > 0
                        ? LiveSpeakerStatus.BothSpeaking
                        : LiveSpeakerStatus.TargetSpeaking;
                }
                else if (_speechHoldTicks > 0)
                {
                    _speechHoldTicks--;
                    _stabilizedSpeakerStatus = _speechHoldTicks > 0
                        ? LiveSpeakerStatus.TargetSpeaking
                        : LiveSpeakerStatus.Idle;
                }
                else if (_blockedHoldTicks > 0)
                {
                    _blockedHoldTicks--;
                    _stabilizedSpeakerStatus = _blockedHoldTicks > 0
                        ? LiveSpeakerStatus.BlockedMuted
                        : LiveSpeakerStatus.Idle;
                }
                else
                {
                    _stabilizedSpeakerStatus = LiveSpeakerStatus.Idle;
                }
                break;
        }

        return _stabilizedSpeakerStatus;
    }

    private void UpdateCalmMeterWordStates(in RealtimeTelemetry tel, LiveSpeakerStatus stabilizedStatus)
    {
        float inOnsetFloor = _settings.WhisperBoostEnabled ? -53f : -47f;
        float inHoldFloor = _settings.WhisperBoostEnabled ? -56f : -50f;

        if (tel.InputDb > inOnsetFloor)
        {
            _inActiveOnsetTicks++;
            if (_inActiveOnsetTicks >= 2)
            {
                _homeInputActive = true;
                _homeInputHoldTicks = 32; // ~1.06s calm hold
            }
        }
        else
        {
            _inActiveOnsetTicks = 0;
            if (_homeInputActive)
            {
                if (tel.InputDb > inHoldFloor)
                {
                    _homeInputHoldTicks = 32;
                }
                else if (_homeInputHoldTicks > 0)
                {
                    _homeInputHoldTicks--;
                }
                else if (_smoothInDb < inHoldFloor)
                {
                    _homeInputActive = false;
                }
            }
        }

        if (_audioEngine.MicMuted || stabilizedStatus == LiveSpeakerStatus.BlockedMuted)
        {
            _outActiveOnsetTicks = 0;
            _homeOutputHoldTicks = 0;
            _homeOutputActive = false;
            return;
        }

        bool speechActiveOut = tel.OutputDb > -50f ||
                               (stabilizedStatus is LiveSpeakerStatus.TargetSpeaking or LiveSpeakerStatus.BothSpeaking && tel.OutputDb > -56f);
        if (speechActiveOut)
        {
            _outActiveOnsetTicks++;
            if (_outActiveOnsetTicks >= 2)
            {
                _homeOutputActive = true;
                _homeOutputHoldTicks = 32; // ~1.06s calm hold
            }
        }
        else
        {
            _outActiveOnsetTicks = 0;
            if (_homeOutputActive)
            {
                if (_homeOutputHoldTicks > 0)
                {
                    _homeOutputHoldTicks--;
                }
                else if (_smoothOutDb < -53.0)
                {
                    _homeOutputActive = false;
                }
            }
        }
    }

    private void SetLiveBadgeTarget(
        string text,
        System.Windows.Media.Color accentColor,
        System.Windows.Media.Color bgColor,
        System.Windows.Media.Color borderColor)
    {
        _targetPillText = text;
        _targetPillAccentColor = accentColor;
        _targetPillBgColor = bgColor;
        _targetPillBorderColor = borderColor;
    }

    private void StepLiveBadgeAnimation(string desiredCaption)
    {
        // ~250 ms exponential ease-out color crossfade on pill dot, text, background, and border
        _pillAccentBrush.Color = LerpColor(_pillAccentBrush.Color, _targetPillAccentColor, 0.25);
        _pillBgBrush.Color = LerpColor(_pillBgBrush.Color, _targetPillBgColor, 0.25);
        _pillBorderBrush.Color = LerpColor(_pillBorderBrush.Color, _targetPillBorderColor, 0.25);

        // ~250 ms soft opacity crossfade when pill label text changes
        if (!string.Equals(_displayedPillText, _targetPillText, StringComparison.Ordinal))
        {
            _pillTextOpacity -= 0.34;
            if (_pillTextOpacity <= 0.30)
            {
                _pillTextOpacity = 0.30;
                _displayedPillText = _targetPillText;
                LiveStateText.Text = _displayedPillText;
                MiniStateText.Text = _displayedPillText;
                CalLiveStateText.Text = _displayedPillText;
            }
            LiveStateText.Opacity = _pillTextOpacity;
        }
        else if (_pillTextOpacity < 1.0)
        {
            _pillTextOpacity = Math.Min(1.0, _pillTextOpacity + 0.20);
            LiveStateText.Opacity = _pillTextOpacity;
        }

        // Synchronized soft crossfade on the secondary caption next to the pill
        _targetGateCaption = desiredCaption;
        if (!string.Equals(_displayedGateCaption, _targetGateCaption, StringComparison.Ordinal))
        {
            _gateCaptionOpacity -= 0.34;
            if (_gateCaptionOpacity <= 0.30)
            {
                _gateCaptionOpacity = 0.30;
                _displayedGateCaption = _targetGateCaption;
                LiveGateBadgeText.Text = _displayedGateCaption;
            }
            LiveGateBadgeText.Opacity = _gateCaptionOpacity;
        }
        else if (_gateCaptionOpacity < 1.0)
        {
            _gateCaptionOpacity = Math.Min(1.0, _gateCaptionOpacity + 0.20);
            LiveGateBadgeText.Opacity = _gateCaptionOpacity;
        }
    }

    // --- Window Lifecycle & CoreAudio Journal Integration ---

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_startupRecoveryMessage))
        {
            FooterRecoveryNotice.Text = _startupRecoveryMessage;
            FooterRecoveryNotice.Visibility = Visibility.Visible;
        }

        // Launch the clean 5-step Apple Onboarding Wizard on first run when no voice is enrolled yet
        if (!_settings.HasCompletedOnboarding && !_targetTseEnrollment.IsEnrolled)
        {
            OpenOnboardingWizard(1);
            return;
        }

        // Never auto-download or silently run elevated installers on startup outside guided onboarding
        bool hasVirtualCable = _renderDevices.Any(d => d.IsVirtualCable);
        if (!hasVirtualCable && !_settings.HasCompletedSetupGuide)
        {
            OpenCableModalAndRefreshStatus();
        }

        if (_settings.AutoCheckUpdates)
        {
            _ = CheckForUpdatesOnStartupAsync();
        }
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            DisableSelfMonitoringSafe();
        }

        bool isMax = WindowState == WindowState.Maximized;
        RootWindowBorder.Margin = isMax ? new Thickness(7) : new Thickness(0);
        RootWindowBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);

        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (chrome != null)
        {
            chrome.ResizeBorderThickness = _isMiniBarMode ? new Thickness(0) : (isMax ? new Thickness(0) : new Thickness(6));
            chrome.CaptionHeight = _isMiniBarMode ? 62 : (isMax ? 54 : 48);
            chrome.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(14);
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void FullExitButton_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.MinimizeToTrayOnClose)
            HideToSystemTray();
        else
            ExitApplication();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            HideToSystemTray();
            return;
        }
        RestoreRealMicInWindowsSafe();
        base.OnClosing(e);
    }

    private bool ActivateVirtualMicInWindowsSafe()
    {
        string? physMicId = _settings.LastRealMicDeviceId ?? _settings.PreferredInputDeviceId;
        return CoreAudioCrashJournal.SwitchWindowsToVirtualCableWithJournal(physMicId, _defaultHeadphones?.Id);
    }

    public void RestoreRealMicInWindowsSafe()
    {
        string? physMicId = _settings.LastRealMicDeviceId ?? _settings.PreferredInputDeviceId;
        CoreAudioCrashJournal.RestorePhysicalMicAndClearJournal(physMicId);
    }

    private void HideToSystemTray()
    {
        DisableSelfMonitoringSafe();
        _uiTimer.Stop();
        Hide();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public void BringToForegroundFromTray()
    {
        RestoreFromTray();
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetForegroundWindow(hwnd);
            Topmost = true;
            Topmost = false;
            Focus();
        }
        catch { }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        _uiTimer.Start();
    }

    private void ExitApplication()
    {
        _forceExit = true;
        _uiTimer.Stop();
        _topologyCoalesceTimer.Stop();
        _bootSettleTimer.Stop();
        SaveSettingsOnly();
        _hotkeyManager.Dispose();
        _osdWindow?.DisposeClose();
        _audioEngine.Dispose();
        RestoreRealMicInWindowsSafe();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _iconActive?.Dispose();
        _iconBypassed?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    // --- Controls, Presets, Calibration & Sliders ---

    private void MasterToggleSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.FilterEnabled = MasterToggleSwitch.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        UpdateMasterPowerVisuals();
        UpdateTrayVisualState();
        SaveSettingsOnly();
    }

    private void ToggleMasterFilter()
    {
        _settings.FilterEnabled = !_settings.FilterEnabled;
        _audioEngine.Processor.UpdateSettings(_settings);
        UpdateMasterPowerVisuals();
        UpdateTrayVisualState();
        SaveSettingsOnly();
    }

    private void VoiceModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        SetUniversalVoiceMode(ModeAnyVoiceRadio.IsChecked == true);
    }

    private void MiniModeBtn_Click(object sender, RoutedEventArgs e)
    {
        SetUniversalVoiceMode(!_settings.UniversalVoiceMode);
    }

    private void HomeMiddleCardLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsView(_settings.UniversalVoiceMode ? "dsp" : "calibration");
    }

    private void SetUniversalVoiceMode(bool universal)
    {
        _settings.UniversalVoiceMode = universal;
        _settings.HasInitializedVoiceMode = true;
        _audioEngine.Processor.UpdateSettings(_settings);
        SyncUiFromSettings();
        RefreshEnrollmentSummaries();
        SaveSettingsOnly();
    }

    private void ToggleMiniBarBtn_Click(object sender, RoutedEventArgs e)
    {
        SetMiniBarMode(!_isMiniBarMode);
    }

    private void SetMiniBarMode(bool enable)
    {
        if (_isMiniBarMode == enable)
            return;

        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (enable)
        {
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            _savedNormalBounds = new Rect(Left, Top, Width, Height);
            _isMiniBarMode = true;
            FullAppShellGrid.Visibility = Visibility.Collapsed;
            MiniBarShell.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.NoResize;
            MinWidth = 380;
            MaxWidth = 540;
            MinHeight = 62;
            MaxHeight = 62;
            Width = 448;
            Height = 62;
            Topmost = true;
            if (chrome != null)
            {
                chrome.ResizeBorderThickness = new Thickness(0);
                chrome.CaptionHeight = 62;
            }
            SyncQuickMuteButtonVisual();
            SyncWhisperButtonVisual();
            UpdateTrayVisualState();
        }
        else
        {
            _isMiniBarMode = false;
            Topmost = false;
            MiniBarShell.Visibility = Visibility.Collapsed;
            FullAppShellGrid.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.CanResize;
            MinWidth = 480;
            MaxWidth = 620;
            MinHeight = 640;
            MaxHeight = 850;
            if (chrome != null)
            {
                chrome.ResizeBorderThickness = new Thickness(6);
                chrome.CaptionHeight = 48;
            }
            if (!_savedNormalBounds.IsEmpty)
            {
                Rect work = SystemParameters.WorkArea;
                Width = Math.Clamp(_savedNormalBounds.Width, MinWidth, Math.Min(MaxWidth, work.Width));
                Height = Math.Clamp(_savedNormalBounds.Height, MinHeight, Math.Min(MaxHeight, work.Height));
                Left = Math.Clamp(_savedNormalBounds.Left, work.Left, Math.Max(work.Left, work.Right - Width));
                Top = Math.Clamp(_savedNormalBounds.Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
            }
            UpdateTrayVisualState();
        }
    }

    private void PollWindowsMicHealth()
    {
        try
        {
            string? physId = _audioEngine.ActiveInputDeviceId ?? _settings.PreferredInputDeviceId ?? _settings.LastRealMicDeviceId;
            string? virtCapId = AudioDeviceManager.FindVirtualCableCaptureEndpoint(_captureDevices)?.Id;
            var health = AudioDeviceManager.GetMicEndpointHealth(physId, virtCapId);

            if (!health.IsAvailable)
            {
                WinMicHealthBanner.Visibility = Visibility.Collapsed;
                MicHealthStatusText.Text = "Connect a microphone to check Windows input level.";
                MicHealthStatusText.Foreground = BrushMuted;
                FixMicHealthBtn.IsEnabled = false;
                return;
            }

            if (health.NeedsAttention)
            {
                string issue;
                if (health.PhysicalMuted)
                    issue = "Your real microphone is muted in Windows Sound";
                else if (health.VirtualMicMuted)
                    issue = "PipeDown Microphone is muted in Windows Sound";
                else if (health.PhysicalVolumeScalar < 0.45f)
                    issue = $"Windows mic volume is very low ({health.PhysicalVolumeScalar * 100:F0}%)";
                else
                    issue = $"PipeDown Microphone volume is low ({health.VirtualMicVolumeScalar * 100:F0}%)";

                WinMicHealthBannerText.Text = issue;
                WinMicHealthBanner.Visibility = Visibility.Visible;
                MicHealthStatusText.Text = $"{issue} — click to fix automatically.";
                MicHealthStatusText.Foreground = BrushAmber;
                FixMicHealthBtn.IsEnabled = true;
            }
            else
            {
                WinMicHealthBanner.Visibility = Visibility.Collapsed;
                MicHealthStatusText.Text = $"Healthy · Mic {health.PhysicalVolumeScalar * 100:F0}% · Unmuted";
                MicHealthStatusText.Foreground = BrushGreen;
                FixMicHealthBtn.IsEnabled = false;
            }
        }
        catch { }
    }

    private void FixWindowsMicHealthBtn_Click(object sender, RoutedEventArgs e)
    {
        string? physId = _audioEngine.ActiveInputDeviceId ?? _settings.PreferredInputDeviceId ?? _settings.LastRealMicDeviceId;
        string? virtCapId = AudioDeviceManager.FindVirtualCableCaptureEndpoint(_captureDevices)?.Id;
        bool fixedAny = AudioDeviceManager.RepairMicVolumeAndMute(physId, virtCapId);
        DiagnosticLogger.Info($"FixWindowsMicHealth clicked (repaired={fixedAny}).");
        PollWindowsMicHealth();
    }

    private void DistanceGateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;
        _settings.CloseMicDistanceGate = (float)(SliderDistanceGate.Value / 100.0);
        ValDistanceGateText.Text = $"{SliderDistanceGate.Value:F0}%";
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void CalibrationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;

        _settings.TargetVoiceSensitivity = (float)(SliderTargetSens.Value / 100.0);
        _settings.BlockedVoiceThreshold = (float)(SliderBlockedThresh.Value / 100.0);
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void BlockedVoiceEnableCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.BlockedVoiceEnabled = BlockedVoiceEnableCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        RefreshEnrollmentSummaries();
        UpdateMasterPowerVisuals();
        SaveSettingsOnly();
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e) => PopulateDevicesAndStartEngine();

    private void HomeInputMicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ApplySelectedPhysicalMic(HomeInputMicCombo.SelectedItem as AudioDeviceInfo);
    }

    private void WizardMicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ApplySelectedPhysicalMic(WizardMicCombo.SelectedItem as AudioDeviceInfo);
    }

    private void InputMicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ApplySelectedPhysicalMic(InputMicCombo.SelectedItem as AudioDeviceInfo);
    }

    private void ApplySelectedPhysicalMic(AudioDeviceInfo? mic)
    {
        _suppressUiEvents = true;
        try
        {
            InputMicCombo.SelectedItem = mic;
            HomeInputMicCombo.SelectedItem = mic;
            WizardMicCombo.SelectedItem = mic;
        }
        finally
        {
            _suppressUiEvents = false;
        }

        if (mic is { IsVirtualCable: false })
        {
            _settings.PreferredInputDeviceId = mic.Id;
            _settings.PreferredInputDeviceName = mic.Name;
            _settings.LastRealMicDeviceId = mic.Id;
            PreferredMicUpdated?.Invoke(mic.Id);
            if (_settings.AutoSwitchWindowsMic)
            {
                ActivateVirtualMicInWindowsSafe();
            }
        }
        RestartAudioStream();
        SaveSettingsOnly();
    }

    private void OutputCableCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        var selectedOut = OutputCableCombo.SelectedItem as AudioDeviceInfo;
        _userSelectedTestInAppOnly = selectedOut != null && string.IsNullOrEmpty(selectedOut.Id);
        UpdateCableBannerState(selectedOut);
        RestartAudioStream();
        SaveSettingsOnly();
    }

    private void PresetRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (PresetMuzzleRadio.IsChecked == true)
            _settings.ApplyPreset(IsolationPreset.FullMuzzle);
        else if (PresetSelectiveRadio.IsChecked == true)
            _settings.ApplyPreset(IsolationPreset.SelectiveHearing);
        else if (PresetPoliteRadio.IsChecked == true)
            _settings.ApplyPreset(IsolationPreset.PoliteNod);

        _audioEngine.Processor.UpdateSettings(_settings);
        SyncUiFromSettings();
        SaveSettingsOnly();
    }

    private void MicTypeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tagStr)
            return;
        if (Enum.TryParse<MicrophoneType>(tagStr, out var micType))
        {
            _settings.MicType = micType;
            _audioEngine.Processor.UpdateSettings(_settings);
            SaveSettingsOnly();
        }
    }

    private void TonePresetRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tagStr)
            return;
        if (Enum.TryParse<VoiceTonePreset>(tagStr, out var tonePreset))
        {
            _settings.ApplyTonePreset(tonePreset);
            _audioEngine.Processor.UpdateSettings(_settings);
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            SyncCustomEqControlsFromSettings();
            _suppressUiEvents = prev;
            SaveSettingsOnly();
        }
    }

    private void ToggleCustomEqDrawerBtn_Click(object sender, RoutedEventArgs e)
    {
        bool open = CustomEqDrawerPanel.Visibility != Visibility.Visible;
        CustomEqDrawerPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ToggleCustomEqDrawerBtn.Content = open ? "Hide Sliders ▴" : "Tune Manually ▾";
        UpdateResetEqButtonVisibility();
    }

    private void ResetCustomEqBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ApplyTonePreset(VoiceTonePreset.Natural);
        _audioEngine.Processor.UpdateSettings(_settings);
        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        SyncCustomEqControlsFromSettings();
        _suppressUiEvents = prev;
        SaveSettingsOnly();
    }

    private void CustomEqSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;

        _settings.TonePreset = VoiceTonePreset.Custom;
        _settings.EqWarmthDb = (float)Math.Round(SliderEqWarmth.Value, 1);
        _settings.EqBodyMudDb = (float)Math.Round(SliderEqMud.Value, 1);
        _settings.EqClarityDb = (float)Math.Round(SliderEqClarity.Value, 1);
        _settings.EqAirDb = (float)Math.Round(SliderEqAir.Value, 1);
        _settings.EqDeEsserAmount = (float)Math.Clamp(SliderEqDeEss.Value / 100.0, 0.0, 1.0);

        bool prev = _suppressUiEvents;
        _suppressUiEvents = true;
        ToneNaturalRadio.IsChecked = false;
        ToneWarmRadio.IsChecked = false;
        ToneCrispRadio.IsChecked = false;
        ToneSmoothRadio.IsChecked = false;
        _suppressUiEvents = false;
        _suppressUiEvents = prev;

        UpdateCustomEqValueLabels();
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void SyncCustomEqControlsFromSettings()
    {
        ToneNaturalRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.Natural;
        ToneWarmRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.WarmPodcast;
        ToneCrispRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.CrispCallouts;
        ToneSmoothRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.SmoothDeep;

        HomeToneNaturalRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.Natural;
        HomeToneWarmRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.WarmPodcast;
        HomeToneCrispRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.CrispCallouts;
        HomeToneSmoothRadio.IsChecked = _settings.TonePreset == VoiceTonePreset.SmoothDeep;

        SliderEqWarmth.Value = Math.Round(_settings.EqWarmthDb, 1);
        SliderEqMud.Value = Math.Round(_settings.EqBodyMudDb, 1);
        SliderEqClarity.Value = Math.Round(_settings.EqClarityDb, 1);
        SliderEqAir.Value = Math.Round(_settings.EqAirDb, 1);
        SliderEqDeEss.Value = Math.Round(_settings.EqDeEsserAmount * 100.0);

        UpdateCustomEqValueLabels();
    }

    private void UpdateCustomEqValueLabels()
    {
        static string FormatSignedDb(double v) => Math.Abs(v) < 0.05 ? "0.0 dB" : (v > 0 ? $"+{v:F1} dB" : $"{v:F1} dB");

        ValEqWarmthText.Text = FormatSignedDb(SliderEqWarmth.Value);
        ValEqMudText.Text = FormatSignedDb(SliderEqMud.Value);
        ValEqClarityText.Text = FormatSignedDb(SliderEqClarity.Value);
        ValEqAirText.Text = FormatSignedDb(SliderEqAir.Value);
        ValEqDeEssText.Text = $"{SliderEqDeEss.Value:F0}%";

        string toneSummary = _settings.TonePreset switch
        {
            VoiceTonePreset.Natural => "·  Natural",
            VoiceTonePreset.WarmPodcast => "·  Warm Podcast",
            VoiceTonePreset.CrispCallouts => "·  Crisp Callouts",
            VoiceTonePreset.SmoothDeep => "·  Smooth & Deep",
            _ => "·  Custom"
        };
        CustomEqSummaryText.Text = toneSummary;
        HomeToneBadgeText.Text = toneSummary;
        CustomEqSummaryText.Foreground = _settings.TonePreset == VoiceTonePreset.Custom ? BrushBlue : BrushMuted;
        HomeToneBadgeText.Foreground = _settings.TonePreset == VoiceTonePreset.Custom ? BrushBlue : BrushMuted;
        UpdateResetEqButtonVisibility();
    }

    private void UpdateResetEqButtonVisibility()
    {
        bool isNonFlat = _settings.TonePreset != VoiceTonePreset.Natural ||
                         Math.Abs(_settings.EqWarmthDb) >= 0.1f ||
                         Math.Abs(_settings.EqBodyMudDb) >= 0.1f ||
                         Math.Abs(_settings.EqClarityDb) >= 0.1f ||
                         Math.Abs(_settings.EqAirDb) >= 0.1f ||
                         Math.Abs(_settings.EqDeEsserAmount - 0.45f) >= 0.02f;
        bool drawerOpen = CustomEqDrawerPanel.Visibility == Visibility.Visible;
        ResetCustomEqBtn.Visibility = (isNonFlat && drawerOpen) || _settings.TonePreset == VoiceTonePreset.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void AnySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || !IsLoaded) return;

        _settings.ActivePreset = IsolationPreset.Custom;
        _settings.NeuralVoiceIsolation = (float)(SliderNeuralIso.Value / 100.0);
        _settings.VoiceSmoothingAgc = (float)(SliderSmoothing.Value / 100.0);
        _settings.SilenceCleanup = (float)(SliderSilence.Value / 100.0);
        _settings.OutputGainDb = (float)SliderGain.Value;

        if (_settings.NeuralVoiceIsolation < 0.96f)
        {
            _settings.AiRnNoiseEnabled = false;
            _settings.AiRnNoiseStrength = 0f;
            _settings.UseHardMaxMask = false;
        }

        _suppressUiEvents = true;
        PresetMuzzleRadio.IsChecked = false;
        PresetSelectiveRadio.IsChecked = false;
        PresetPoliteRadio.IsChecked = false;
        _suppressUiEvents = false;

        UpdateSliderLabels();
        UpdatePresetExplanation();
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void AnyToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.StudioTonePolish = StudioToneCheck.IsChecked == true;
        _audioEngine.Processor.UpdateSettings(_settings);
        SaveSettingsOnly();
    }

    private void CloseToTrayCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.MinimizeToTrayOnClose = CloseToTrayCheck.IsChecked == true;
        SaveSettingsOnly();
    }

    // --- Dual Voice Enrollment (My Voice & Blocked Voice) ---

    private void ShowDarkDialog(string title, string body, string primaryText, Action? onPrimary = null, string? secondaryText = null)
    {
        if (_isMiniBarMode)
            SetMiniBarMode(false);
        DarkDialogTitle.Text = title;
        DarkDialogBody.Text = body;
        DarkDialogPrimaryBtn.Content = primaryText;
        _darkDialogPrimaryAction = onPrimary;

        if (!string.IsNullOrEmpty(secondaryText))
        {
            DarkDialogSecondaryBtn.Content = secondaryText;
            DarkDialogSecondaryBtn.Visibility = Visibility.Visible;
        }
        else
        {
            DarkDialogSecondaryBtn.Visibility = Visibility.Collapsed;
        }

        DarkDialogModal.Visibility = Visibility.Visible;
    }

    private void DarkDialogPrimaryBtn_Click(object sender, RoutedEventArgs e)
    {
        DarkDialogModal.Visibility = Visibility.Collapsed;
        var act = _darkDialogPrimaryAction;
        _darkDialogPrimaryAction = null;
        act?.Invoke();
    }

    private void DarkDialogSecondaryBtn_Click(object sender, RoutedEventArgs e)
    {
        DarkDialogModal.Visibility = Visibility.Collapsed;
        _darkDialogPrimaryAction = null;
    }

    private bool EnsureMicReadyForRecording()
    {
        if (_audioEngine.IsMicPrivacyBlocked)
        {
            ShowDarkDialog(
                "Microphone Blocked by Windows",
                "Allow desktop apps to access your microphone in Windows Privacy settings, then try again.",
                "Open Privacy Settings",
                onPrimary: VbCableInstaller.OpenWindowsMicPrivacySettings,
                secondaryText: "Cancel");
            return false;
        }

        if (!_audioEngine.IsRunning || _audioEngine.IsMicDisconnectedWaiting || !string.IsNullOrEmpty(_audioEngine.ActiveError))
        {
            ShowDarkDialog(
                "Microphone Not Ready",
                "Make sure your microphone is plugged in, switched on, and selected before recording.",
                "OK");
            return false;
        }

        return true;
    }

    private void StartTargetEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureMicReadyForRecording()) return;
        _modalEnrollRole = EnrollmentRole.TargetKeep;
        EnrollModalTitle.Text = "Record My Voice";
        EnrollModalInstruction.Text = "Read the paragraph below out loud in your normal voice while others nearby stay quiet:";
        EnrollSamplePassage.Text = TargetReadAloudPrompts[_targetPromptIndex % TargetReadAloudPrompts.Length];
        EnrollProgressStatus.Text = "Listening — start reading out loud...";
        EnrollProgressStatus.Foreground = new SolidColorBrush(AppleBlue);
        EnrollProgressBar.Foreground = new SolidColorBrush(AppleBlue);
        EnrollProgressBar.Value = 0;
        EnrollPercentLabel.Text = "0.0s / 15s";
        FinishEnrollEarlyBtn.IsEnabled = false;
        EnrollmentModal.Visibility = Visibility.Visible;
        _audioEngine.Processor.StartVoiceEnrollmentRecording(EnrollmentRole.TargetKeep, 15f);
    }

    private void StartBlockedEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        BeginBlockedModalEnrollment(appendSlot: false);
    }

    private void AddBlockedEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        BeginBlockedModalEnrollment(appendSlot: true);
    }

    private void BeginBlockedModalEnrollment(bool appendSlot)
    {
        if (!EnsureMicReadyForRecording()) return;
        _modalEnrollRole = EnrollmentRole.BlockedMute;
        EnrollModalTitle.Text = appendSlot
            ? $"Add Another Voice or Tone (#{Math.Min(CamPlusPlusEncoder.MaxBlockedVoiceSlots, _blockedEmbedding.VoiceSlotCount + 1)})"
            : "Record Blocked Voice";
        EnrollModalInstruction.Text = appendSlot
            ? "Stay quiet while another person in the room (or their louder gaming voice) speaks from their desk:"
            : "Stay quiet at your PC while the other person sits at their desk and reads out loud:";
        EnrollSamplePassage.Text = BlockedReadAloudPrompts[_blockedPromptIndex % BlockedReadAloudPrompts.Length];
        EnrollProgressStatus.Text = "Stay quiet while the other person talks...";
        EnrollProgressStatus.Foreground = BrushRed;
        EnrollProgressBar.Foreground = BrushRed;
        EnrollProgressBar.Value = 0;
        EnrollPercentLabel.Text = "0.0s / 15s";
        FinishEnrollEarlyBtn.IsEnabled = false;
        EnrollmentModal.Visibility = Visibility.Visible;
        _audioEngine.Processor.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 15f, appendBlockedSlot: appendSlot);
    }

    private void ShuffleModalPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_modalEnrollRole == EnrollmentRole.TargetKeep)
        {
            _targetPromptIndex = (_targetPromptIndex + 1) % TargetReadAloudPrompts.Length;
            EnrollSamplePassage.Text = TargetReadAloudPrompts[_targetPromptIndex];
        }
        else
        {
            _blockedPromptIndex = (_blockedPromptIndex + 1) % BlockedReadAloudPrompts.Length;
            EnrollSamplePassage.Text = BlockedReadAloudPrompts[_blockedPromptIndex];
        }
    }

    private void FinishEnrollEarlyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_audioEngine.Processor.IsRecordingEnrollment && _audioEngine.Processor.EnrollmentElapsedSeconds >= 6.0f)
        {
            CompleteVoiceEnrollment();
        }
    }

    private void CancelEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        _audioEngine.Processor.CancelEnrollmentRecording();
        EnrollmentModal.Visibility = Visibility.Collapsed;
    }

    private void CompleteVoiceEnrollment()
    {
        bool inWizard = OnboardingView.Visibility == Visibility.Visible;
        var (ok, msg, role, updatedTse, updatedEmb) = _audioEngine.Processor.FinishVoiceEnrollment();
        EnrollmentModal.Visibility = Visibility.Collapsed;

        if (ok)
        {
            if (role == EnrollmentRole.TargetKeep)
            {
                _targetTseEnrollment = updatedTse;
                _targetEmbedding = updatedEmb;
                _settings.UniversalVoiceMode = false;
                _settings.HasInitializedVoiceMode = true;
                _audioEngine.Processor.UpdateSettings(_settings);
                AppStorage.SaveTargetTseEnrollment(_targetTseEnrollment);
                AppStorage.SaveTargetEmbedding(_targetEmbedding);
                SyncUiFromSettings();
                SaveSettingsOnly();

                if (inWizard)
                {
                    WizTargetProgressBar.Value = 100;
                    WizTargetTimeText.Text = "Saved";
                    WizTargetStatusLabel.Text = "Voice saved!";
                    WizRecordTargetBtn.Content = "Record Again";
                    WizFinishTargetEarlyBtn.IsEnabled = false;
                    WizTargetDoneText.Text = "Got it — your voice is saved! Click Continue whenever you're ready.";
                    WizTargetDoneBanner.Visibility = Visibility.Visible;
                }
            }
            else
            {
                _blockedEmbedding = updatedEmb;
                _settings.BlockedVoiceEnabled = true;
                BlockedVoiceEnableCheck.IsChecked = true;
                _audioEngine.Processor.UpdateSettings(_settings);
                AppStorage.SaveBlockedEmbedding(_blockedEmbedding);
                SaveSettingsOnly();

                if (inWizard)
                {
                    WizBlockedProgressBar.Value = 100;
                    WizBlockedTimeText.Text = "Saved";
                    WizBlockedStatusLabel.Text = "Blocked voice saved!";
                    WizRecordBlockedBtn.Content = "Record Again";
                    WizFinishBlockedEarlyBtn.IsEnabled = false;
                    WizBlockedDoneText.Text = "Blocked voice saved! They'll be muted whenever you aren't talking.";
                    WizBlockedDoneBanner.Visibility = Visibility.Visible;
                }
            }

            if (_targetEmbedding.IsEnrolled && (role == EnrollmentRole.BlockedMute || _blockedEmbedding.IsEnrolled))
            {
                var (calOk, recTarget, recBlocked, _) = _audioEngine.Processor.ComputeRecommendedThresholds();
                if (calOk)
                {
                    _settings.TargetVoiceSensitivity = recTarget;
                    _settings.BlockedVoiceThreshold = recBlocked;
                    _audioEngine.Processor.UpdateSettings(_settings);
                    SyncUiFromSettings();
                    SaveSettingsOnly();
                }
            }

            RefreshEnrollmentSummaries();
            UpdateMasterPowerVisuals();
        }
        else if (inWizard)
        {
            if (role == EnrollmentRole.TargetKeep)
            {
                WizTargetStatusLabel.Text = "Click Start Recording and read out loud";
                WizTargetTimeText.Text = "0.0s / 15s";
                WizTargetProgressBar.Value = 0;
                WizRecordTargetBtn.Content = "Start Recording";
                WizFinishTargetEarlyBtn.IsEnabled = false;
            }
            else
            {
                WizBlockedStatusLabel.Text = "Stay quiet while they read out loud";
                WizBlockedTimeText.Text = "0.0s / 15s";
                WizBlockedProgressBar.Value = 0;
                WizRecordBlockedBtn.Content = "Record Other Voice";
                WizFinishBlockedEarlyBtn.IsEnabled = false;
            }
        }

        if (!inWizard || !ok)
        {
            ShowDarkDialog(
                ok
                    ? (role == EnrollmentRole.TargetKeep ? "My Voice Saved" : "Blocked Voice Saved")
                    : "Let's Try That Again",
                msg,
                "OK");
        }
    }

    // --- 5-Step Apple-Style First-Run Onboarding Wizard ---

    private void LaunchOnboardingWizardBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseSettingsView();
        OpenOnboardingWizard(1);
    }

    private void OpenOnboardingWizard(int startStep)
    {
        if (_isMiniBarMode)
            SetMiniBarMode(false);
        WizTargetPromptText.Text = TargetReadAloudPrompts[_targetPromptIndex % TargetReadAloudPrompts.Length];
        WizBlockedPromptText.Text = BlockedReadAloudPrompts[_blockedPromptIndex % BlockedReadAloudPrompts.Length];

        WizTargetDoneBanner.Visibility = _targetTseEnrollment.IsEnrolled ? Visibility.Visible : Visibility.Collapsed;
        WizBlockedDoneBanner.Visibility = _blockedEmbedding.IsEnrolled ? Visibility.Visible : Visibility.Collapsed;
        WizRecordTargetBtn.Content = _targetTseEnrollment.IsEnrolled ? "Record Again" : "Start Recording";
        WizRecordBlockedBtn.Content = _blockedEmbedding.IsEnrolled ? "Record Again" : "Record Other Voice";
        WizFinishTargetEarlyBtn.IsEnabled = false;
        WizFinishBlockedEarlyBtn.IsEnabled = false;

        RefreshWizardDriverCard();

        HomeView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        HeaderHomeLeft.Visibility = Visibility.Collapsed;
        HeaderSettingsLeft.Visibility = Visibility.Collapsed;
        HeaderSettingsTitle.Visibility = Visibility.Collapsed;
        AboutHeaderBtn.Visibility = Visibility.Collapsed;
        SettingsBtn.Visibility = Visibility.Collapsed;

        HeaderOnboardingLeft.Visibility = Visibility.Visible;
        HeaderOnboardingDots.Visibility = Visibility.Visible;
        OnboardingView.Visibility = Visibility.Visible;

        ShowWizardStep(startStep);
    }

    private void CloseOnboardingWizard(bool markCompleted)
    {
        if (_audioEngine.Processor.IsRecordingEnrollment)
            _audioEngine.Processor.CancelEnrollmentRecording();

        if (markCompleted)
        {
            _settings.HasCompletedOnboarding = true;
            _settings.HasCompletedSetupGuide = true;
            SaveSettingsOnly();
        }

        OnboardingView.Visibility = Visibility.Collapsed;
        HeaderOnboardingLeft.Visibility = Visibility.Collapsed;
        HeaderOnboardingDots.Visibility = Visibility.Collapsed;
        HeaderHomeLeft.Visibility = Visibility.Visible;
        AboutHeaderBtn.Visibility = Visibility.Visible;
        SettingsBtn.Visibility = Visibility.Visible;
        HomeView.Visibility = Visibility.Visible;

        if (_settings.AutoCheckUpdates && _pendingUpdate == null && !_isCheckingUpdates)
        {
            _ = CheckForUpdatesOnStartupAsync();
        }
    }

    private void ShowWizardStep(int step)
    {
        if (_audioEngine.Processor.IsRecordingEnrollment)
            _audioEngine.Processor.CancelEnrollmentRecording();

        _wizardStep = Math.Clamp(step, 1, 5);
        WizStep1Driver.Visibility = _wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        WizStep2Mic.Visibility = _wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        WizStep3MyVoice.Visibility = _wizardStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        WizStep4BlockedVoice.Visibility = _wizardStep == 4 ? Visibility.Visible : Visibility.Collapsed;
        WizStep5Ready.Visibility = _wizardStep == 5 ? Visibility.Visible : Visibility.Collapsed;

        System.Windows.Shapes.Ellipse[] dots = [WizDot1, WizDot2, WizDot3, WizDot4, WizDot5];
        for (int i = 0; i < dots.Length; i++)
        {
            bool active = (i + 1) == _wizardStep;
            bool past = (i + 1) < _wizardStep;
            dots[i].Width = active ? 8 : 6;
            dots[i].Height = active ? 8 : 6;
            dots[i].Fill = new SolidColorBrush(active ? AppleBlue : (past ? AppleGreen : AppleIdleBar));
        }

        if (_wizardStep == 5)
        {
            bool hasPipeMic = AudioDeviceManager.AreVbCableEndpointsNamedClearly() || _renderDevices.Any(d => d.IsVirtualCable);
            WizReadySubText.Text = _targetTseEnrollment.IsEnrolled
                ? (hasPipeMic ? "Your voice is saved and PipeDown Microphone is ready for Discord and games." : "Your voice is saved and ready to test.")
                : "Setup finished. You can record your voice on the main screen anytime.";

            if (hasPipeMic)
            {
                WizStep5Card1Title.Text = "1. PipeDown Microphone Is Ready";
                WizStep5Card1Body.Text = _settings.AutoSwitchWindowsMic
                    ? "Windows automatically uses PipeDown while the app is open, and switches right back to your normal mic when you quit."
                    : "Select 'PipeDown Microphone' in Discord or enable automatic Windows mic switching anytime in Settings → Devices.";
            }
            else
            {
                WizStep5Card1Title.Text = "1. Install PipeDown Microphone Anytime";
                WizStep5Card1Body.Text = "You skipped virtual mic setup for now. Open Settings → Devices → Install whenever you're ready to connect PipeDown to Discord and games.";
            }
        }
    }

    private void RefreshWizardDriverCard()
    {
        bool hasCable = _renderDevices.Any(d => d.IsVirtualCable);
        bool clearlyNamed = AudioDeviceManager.AreVbCableEndpointsNamedClearly();

        if (hasCable && clearlyNamed)
        {
            WizDriverStatusTitle.Text = "PipeDown Microphone Ready";
            WizDriverStatusSub.Text = $"Installed and ready as '{AudioDeviceManager.PipeDownMicName}' in Windows and Discord.";
            WizInstallDriverBtn.Content = "Installed & Ready ✔";
            WizInstallDriverBtn.IsEnabled = false;
            WizStep1NextBtn.Content = "Continue";
        }
        else if (hasCable)
        {
            WizDriverStatusTitle.Text = "Label as PipeDown Microphone";
            WizDriverStatusSub.Text = "Virtual audio cable is already installed! Click below once so it shows up clearly as 'PipeDown Microphone' in Discord and games.";
            WizInstallDriverBtn.Content = "Label as PipeDown Microphone";
            WizInstallDriverBtn.IsEnabled = true;
            WizStep1NextBtn.Content = "Continue";
        }
        else
        {
            WizDriverStatusTitle.Text = "Install PipeDown Microphone";
            WizDriverStatusSub.Text = VbCableInstaller.HasBundledDriverZip
                ? "Includes the free VB-Audio virtual microphone ready to install. Click below (Windows will ask permission once) to add 'PipeDown Microphone'."
                : "Downloads the free virtual microphone from vb-audio.com and sets it up as 'PipeDown Microphone' so Discord and games hear your clean voice.";
            WizInstallDriverBtn.Content = "Install PipeDown Microphone";
            WizInstallDriverBtn.IsEnabled = true;
            WizStep1NextBtn.Content = "Skip for Now";
        }
    }

    private async void WizInstallDriverBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstallingVbCable) return;
        _isInstallingVbCable = true;
        WizInstallDriverBtn.IsEnabled = false;
        WizDriverProgress.Visibility = Visibility.Visible;
        try
        {
            bool hasCable = _renderDevices.Any(d => d.IsVirtualCable);
            if (hasCable && !AudioDeviceManager.AreVbCableEndpointsNamedClearly())
            {
                WizDriverStatusSub.Text = "Waiting for Administrator permission to rename devices...";
                var (_, msg) = await VbCableInstaller.RenameExistingVirtualDevicesElevatedAsync();
                _userSelectedTestInAppOnly = false;
                PopulateDevicesAndStartEngine();
                WizDriverStatusSub.Text = msg;
            }
            else
            {
                var progress = new Progress<string>(msg => WizDriverStatusSub.Text = msg);
                var (_, resultMsg) = await VbCableInstaller.DownloadAndInstallConfirmedAsync(progress);
                if (AudioDeviceManager.GetRenderDevices().Any(d => d.IsVirtualCable))
                    _userSelectedTestInAppOnly = false;
                PopulateDevicesAndStartEngine();
                WizDriverStatusSub.Text = resultMsg;
            }
            RefreshWizardDriverCard();
        }
        finally
        {
            WizDriverProgress.Visibility = Visibility.Collapsed;
            _isInstallingVbCable = false;
        }
    }

    private void WizStep1NextBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(2);
    private void WizStep2NextBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(3);
    private void WizStep3NextBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(4);
    private void WizStep4NextBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(5);
    private void WizSkipBlockedBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(5);
    private void WizBackBtn_Click(object sender, RoutedEventArgs e) => ShowWizardStep(_wizardStep - 1);
    private void SkipOnboardingBtn_Click(object sender, RoutedEventArgs e) => CloseOnboardingWizard(markCompleted: true);
    private void WizFinishBtn_Click(object sender, RoutedEventArgs e) => CloseOnboardingWizard(markCompleted: true);

    private void WizFinishAndTestBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseOnboardingWizard(markCompleted: true);
        TestVoiceSheet.Visibility = Visibility.Visible;
    }

    private void ShuffleTargetPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        _targetPromptIndex = (_targetPromptIndex + 1) % TargetReadAloudPrompts.Length;
        WizTargetPromptText.Text = TargetReadAloudPrompts[_targetPromptIndex];
    }

    private void ShuffleBlockedPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        _blockedPromptIndex = (_blockedPromptIndex + 1) % BlockedReadAloudPrompts.Length;
        WizBlockedPromptText.Text = BlockedReadAloudPrompts[_blockedPromptIndex];
    }

    private void WizUseAnyVoiceModeBtn_Click(object sender, RoutedEventArgs e)
    {
        SetUniversalVoiceMode(true);
        ShowWizardStep(4);
    }

    private void WizRecordTargetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureMicReadyForRecording()) return;
        WizTargetDoneBanner.Visibility = Visibility.Collapsed;
        WizTargetProgressBar.Value = 0;
        WizTargetTimeText.Text = "0.0s / 15s";
        WizTargetStatusLabel.Text = "Listening to your voice...";
        WizRecordTargetBtn.Content = "Restart Recording";
        WizFinishTargetEarlyBtn.IsEnabled = false;
        _audioEngine.Processor.StartVoiceEnrollmentRecording(EnrollmentRole.TargetKeep, 15f);
    }

    private void WizFinishTargetEarlyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_audioEngine.Processor.IsRecordingEnrollment && _audioEngine.Processor.EnrollmentElapsedSeconds >= 6.0f)
        {
            CompleteVoiceEnrollment();
        }
    }

    private void WizRecordBlockedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureMicReadyForRecording()) return;
        WizBlockedDoneBanner.Visibility = Visibility.Collapsed;
        WizBlockedProgressBar.Value = 0;
        WizBlockedTimeText.Text = "0.0s / 15s";
        WizBlockedStatusLabel.Text = "Capturing room voice...";
        WizRecordBlockedBtn.Content = "Restart Recording";
        WizFinishBlockedEarlyBtn.IsEnabled = false;
        _audioEngine.Processor.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 15f);
    }

    private void WizFinishBlockedEarlyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_audioEngine.Processor.IsRecordingEnrollment && _audioEngine.Processor.EnrollmentElapsedSeconds >= 6.0f)
        {
            CompleteVoiceEnrollment();
        }
    }

    private async void RenameCableDevicesBtn_Click(object sender, RoutedEventArgs e)
    {
        RenameCableDevicesBtn.IsEnabled = false;
        try
        {
            var (_, msg) = await VbCableInstaller.RenameExistingVirtualDevicesElevatedAsync();
            PopulateDevicesAndStartEngine();
            ShowDarkDialog("Virtual Audio Device Names", msg, "OK");
        }
        finally
        {
            RenameCableDevicesBtn.IsEnabled = true;
        }
    }

    private void ResetTargetEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_targetTseEnrollment.IsEnrolled) return;

        ShowDarkDialog(
            "Delete Your Voice Sample?",
            "PipeDown won't know which voice is yours until you record a new quick sample.",
            "Delete",
            onPrimary: () =>
            {
                _audioEngine.Processor.ResetTargetEnrollment();
                _targetTseEnrollment = new NeuralVoiceEnrollment();
                _targetEmbedding = new SpeakerEmbeddingProfile();
                AppStorage.DeleteTargetVoiceFiles();
                RefreshEnrollmentSummaries();
                UpdateMasterPowerVisuals();
            },
            secondaryText: "Cancel");
    }

    private void ResetBlockedEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_blockedEmbedding.IsEnrolled) return;

        ShowDarkDialog(
            "Delete Blocked Voice?",
            "This removes your saved blocked voice samples. You can record someone again anytime.",
            "Delete",
            onPrimary: () =>
            {
                _audioEngine.Processor.ResetBlockedVoiceEnrollment();
                _blockedEmbedding = new SpeakerEmbeddingProfile();
                AppStorage.DeleteBlockedVoiceFile();
                RefreshEnrollmentSummaries();
                UpdateMasterPowerVisuals();
            },
            secondaryText: "Cancel");
    }

    // --- Self-Monitoring & 10-Second Voice Check Sheet ---

    private void OpenTestSheetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isMiniBarMode)
            SetMiniBarMode(false);
        TestVoiceSheet.Visibility = Visibility.Visible;
    }

    private void CloseTestSheetBtn_Click(object sender, RoutedEventArgs e)
    {
        _audioEngine.StopClipPlayback();
        TestVoiceSheet.Visibility = Visibility.Collapsed;
    }

    private void QuickMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleQuickMicMute();
    }

    private void ToggleQuickMicMute()
    {
        SetQuickMicMuteState(!_audioEngine.MicMuted);
    }

    private void SetQuickMicMuteState(bool muted)
    {
        _audioEngine.MicMuted = muted;
        SyncQuickMuteButtonVisual();
        UpdateMasterPowerVisuals();
        UpdateTrayVisualState();
    }

    private void SyncQuickMuteButtonVisual()
    {
        if (_audioEngine.MicMuted)
        {
            QuickMuteBtnLabel.Text = "Muted";
            QuickMuteBtn.Background = BadgeBgRed;
            QuickMuteBtn.Foreground = BrushRed;
            QuickMuteBtn.BorderBrush = BadgeBorderRed;
            MiniMuteBtn.Content = "Muted";
            MiniMuteBtn.Background = BadgeBgRed;
            MiniMuteBtn.Foreground = BrushRed;
            MiniMuteBtn.BorderBrush = BadgeBorderRed;
        }
        else
        {
            QuickMuteBtnLabel.Text = "Mute Mic";
            QuickMuteBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
            QuickMuteBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247));
            QuickMuteBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
            MiniMuteBtn.Content = "Mute";
            MiniMuteBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
            MiniMuteBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247));
            MiniMuteBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
        }
    }

    private void MonitorToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _audioEngine.StopClipPlayback();
        bool next = !_audioEngine.MonitorEnabled;
        _audioEngine.MonitorEnabled = next;
        if (next)
            _monitorStartedUtc = DateTime.UtcNow;
        SyncMonitorButtonsVisual();
    }

    private void DisableSelfMonitoringSafe()
    {
        if (!_audioEngine.MonitorEnabled && !_audioEngine.IsPlayingClip)
            return;

        _audioEngine.StopClipPlayback();
        _audioEngine.MonitorEnabled = false;
        SyncMonitorButtonsVisual();
    }

    private void SyncWhisperButtonVisual()
    {
        if (_settings.WhisperBoostEnabled)
        {
            WhisperToggleBtn.Background = BadgeBgBlue;
            WhisperToggleBtn.Foreground = BrushBlue;
            WhisperToggleBtn.BorderBrush = BadgeBorderBlue;
            MiniWhisperBtn.Background = BadgeBgBlue;
            MiniWhisperBtn.Foreground = BrushBlue;
            MiniWhisperBtn.BorderBrush = BadgeBorderBlue;
        }
        else
        {
            WhisperToggleBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
            WhisperToggleBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247));
            WhisperToggleBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
            MiniWhisperBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
            MiniWhisperBtn.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247));
            MiniWhisperBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
        }
    }

    private void SyncMonitorButtonsVisual()
    {
        if (_audioEngine.MonitorEnabled)
        {
            MonitorToggleLabel.Text = "Listening";
            MonitorToggleBtn.Background = BadgeBgGreen;
            MonitorToggleBtn.Foreground = BrushGreen;
            MonitorToggleBtn.BorderBrush = BadgeBorderGreen;

            SoundEqListenLabel.Text = "Listening";
            SoundEqListenBtn.Background = BadgeBgGreen;
            SoundEqListenBtn.Foreground = BrushGreen;
            SoundEqListenBtn.BorderBrush = BadgeBorderGreen;
        }
        else
        {
            var idleBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
            var idleFg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 247));
            var idleBorder = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));

            MonitorToggleLabel.Text = "Listen";
            MonitorToggleBtn.Background = idleBg;
            MonitorToggleBtn.Foreground = idleFg;
            MonitorToggleBtn.BorderBrush = idleBorder;

            SoundEqListenLabel.Text = "Listen";
            SoundEqListenBtn.Background = idleBg;
            SoundEqListenBtn.Foreground = idleFg;
            SoundEqListenBtn.BorderBrush = idleBorder;
        }
    }

    private void RecordAbBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_audioEngine.Processor.IsRecordingAbTest) return;
        if (!EnsureMicReadyForRecording()) return;
        _audioEngine.MonitorEnabled = false;
        SyncMonitorButtonsVisual();
        _audioEngine.StopClipPlayback();
        PlayRawBtn.IsEnabled = false;
        PlayCleanBtn.IsEnabled = false;
        ResetPlaybackButtonHighlights();

        AbProgressBar.Value = 0;
        AbTimeText.Text = "0.0s / 10s";
        _audioEngine.Processor.StartAbTestRecording(10f);
        RecordAbBtn.Content = "Recording (10s)...";
    }

    private void PlayRawBtn_Click(object sender, RoutedEventArgs e)
    {
        var (raw, _) = _audioEngine.Processor.GetAbTestBuffers();
        if (raw == null) return;
        _audioEngine.MonitorEnabled = false;
        SyncMonitorButtonsVisual();
        HighlightPlaybackButton(isRaw: true);
        AbStatusText.Text = "Playing Normal Mic...";
        _audioEngine.PlayClipToMonitor(raw);
    }

    private void PlayCleanBtn_Click(object sender, RoutedEventArgs e)
    {
        var (_, clean) = _audioEngine.Processor.GetAbTestBuffers();
        if (clean == null) return;
        _audioEngine.MonitorEnabled = false;
        SyncMonitorButtonsVisual();
        HighlightPlaybackButton(isRaw: false);
        AbStatusText.Text = "Playing With PipeDown...";
        _audioEngine.PlayClipToMonitor(clean);
    }

    private void ResetPlaybackButtonHighlights()
    {
        var defBg = new SolidColorBrush(System.Windows.Media.Color.FromRgb(44, 44, 46));
        PlayRawBtn.Background = defBg;
        PlayCleanBtn.Background = defBg;
    }

    private void HighlightPlaybackButton(bool isRaw)
    {
        ResetPlaybackButtonHighlights();
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 10, 132, 255));
        if (isRaw) PlayRawBtn.Background = activeBg;
        else PlayCleanBtn.Background = activeBg;
    }

    // --- Non-Intrusive VB-Cable Setup Sheet ---

    private void OpenCableWizardBtn_Click(object sender, RoutedEventArgs e) => OpenCableModalAndRefreshStatus();

    private void OpenCableModalAndRefreshStatus()
    {
        if (_isMiniBarMode)
            SetMiniBarMode(false);
        bool hasCable = _renderDevices.Any(d => d.IsVirtualCable);
        bool clearlyNamed = AudioDeviceManager.AreVbCableEndpointsNamedClearly();
        VbInstallBox.BorderBrush = new SolidColorBrush(hasCable
            ? System.Windows.Media.Color.FromArgb(100, 48, 209, 88)
            : System.Windows.Media.Color.FromArgb(30, 255, 255, 255));
        VbStepHeaderText.Text = hasCable
            ? (clearlyNamed ? "Step 1: PipeDown Microphone Ready" : "Step 1: Virtual Microphone Found")
            : "Step 1: Install PipeDown Microphone";
        VbInstallStatusText.Text = hasCable
            ? (clearlyNamed ? $"Installed and active as '{AudioDeviceManager.PipeDownMicName}'." : "Virtual mic is installed. Click 'Rename' in Settings → Devices to label it 'PipeDown Microphone'.")
            : (VbCableInstaller.HasBundledDriverZip
                ? "Includes the free VB-Audio virtual microphone ready to install and label as 'PipeDown Microphone'."
                : "Click below to download the free virtual microphone from vb-audio.com and label it 'PipeDown Microphone'.");
        CableModal.Visibility = Visibility.Visible;
    }

    private void CloseCableModalBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.HasCompletedSetupGuide = true;
        SaveSettingsOnly();
        CableModal.Visibility = Visibility.Collapsed;
    }

    private void AutoInstallVbBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstallingVbCable) return;

        string sourceNote = VbCableInstaller.HasBundledDriverZip
            ? "install the included VB-Audio virtual microphone"
            : "download the free virtual microphone directly from vb-audio.com";

        ShowDarkDialog(
            "Install PipeDown Microphone?",
            $"PipeDown will {sourceNote} and label it 'PipeDown Microphone' for Discord and games. Windows will ask permission once. Continue?",
            "Install",
            onPrimary: () => _ = RunConfirmedVbCableInstallAsync(),
            secondaryText: "Cancel");
    }

    private async Task RunConfirmedVbCableInstallAsync()
    {
        if (_isInstallingVbCable) return;
        _isInstallingVbCable = true;
        AutoInstallVbBtn.IsEnabled = false;
        VbInstallProgressBar.Visibility = Visibility.Visible;
        try
        {
            var progress = new Progress<string>(msg => VbInstallStatusText.Text = msg);
            var (_, resultMsg) = await VbCableInstaller.DownloadAndInstallConfirmedAsync(progress);
            VbInstallStatusText.Text = resultMsg;
            if (AudioDeviceManager.GetRenderDevices().Any(d => d.IsVirtualCable))
                _userSelectedTestInAppOnly = false;
            PopulateDevicesAndStartEngine();
            if (_renderDevices.Any(d => d.IsVirtualCable))
            {
                _settings.HasCompletedSetupGuide = true;
                SaveSettingsOnly();
            }
        }
        finally
        {
            VbInstallProgressBar.Visibility = Visibility.Collapsed;
            AutoInstallVbBtn.IsEnabled = true;
            _isInstallingVbCable = false;
        }
    }

    private void ApplyWindowsDefaultsBtn_Click(object sender, RoutedEventArgs e)
    {
        _userSelectedTestInAppOnly = false;
        PopulateDevicesAndStartEngine();
        ActivateVirtualMicInWindowsSafe();
        VbInstallStatusText.Text = $"Windows is now using {AudioDeviceManager.PipeDownMicName} (your real mic will be restored automatically when you quit).";
    }

    private void RestoreRealMicDefaultBtn_Click(object sender, RoutedEventArgs e)
    {
        string? physMicId = _settings.LastRealMicDeviceId ?? _settings.PreferredInputDeviceId;
        CoreAudioCrashJournal.RestorePhysicalMicAndClearJournal(physMicId, forceManualRestore: true);
        VbInstallStatusText.Text = "Switched Windows back to your normal physical microphone.";
    }

    private void AutoTuneThresholdsBtn_Click(object sender, RoutedEventArgs e)
    {
        var (calOk, recTarget, recBlocked, _) = _audioEngine.Processor.ComputeRecommendedThresholds();
        if (!calOk)
        {
            ShowDarkDialog(
                "Record Your Voice First",
                "Please record 'My Voice' on the main screen first so PipeDown can pick the best settings for your voice.",
                "OK");
            return;
        }

        _settings.TargetVoiceSensitivity = recTarget;
        _settings.BlockedVoiceThreshold = recBlocked;
        _audioEngine.Processor.UpdateSettings(_settings);
        SyncUiFromSettings();
        SaveSettingsOnly();

        ShowDarkDialog(
            "Auto-Tune Complete",
            $"Adjusted My Voice Pickup to {recTarget * 100:F0}% and Blocked Voice Cut-Off to {recBlocked * 100:F0}% based on your saved voice samples.",
            "OK");
    }

    private void ExportProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveSettingsOnly();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save PipeDown Voice & Settings Backup",
            Filter = "PipeDown Backup (*.pipedown)|*.pipedown",
            DefaultExt = ".pipedown",
            FileName = $"PipeDown_Backup_{DateTime.Now:yyyyMMdd}.pipedown"
        };

        if (dlg.ShowDialog(this) == true)
        {
            var (ok, msg) = AppStorage.ExportProfileBackup(dlg.FileName);
            ShowDarkDialog(ok ? "Backup Saved" : "Couldn't Save Backup", msg, "OK");
        }
    }

    private void ImportProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load PipeDown Voice & Settings Backup",
            Filter = "PipeDown Backup (*.pipedown)|*.pipedown|All Files (*.*)|*.*",
            DefaultExt = ".pipedown"
        };

        if (dlg.ShowDialog(this) == true)
        {
            var (ok, msg) = AppStorage.ImportProfileBackup(dlg.FileName);
            if (ok)
            {
                var importedSettings = AppStorage.LoadSettings();
                WindowsStartupManager.SetEnabled(importedSettings.StartWithWindows);
                LoadSavedConfiguration();
                PopulateDevicesAndStartEngine();
            }
            ShowDarkDialog(ok ? "Backup Loaded" : "Couldn't Load Backup", msg, "OK");
        }
    }

    private void OpenWinSoundBtn_Click(object sender, RoutedEventArgs e) => VbCableInstaller.OpenWindowsSoundSettings();
    private void OpenMicPrivacyBtn_Click(object sender, RoutedEventArgs e) => VbCableInstaller.OpenWindowsMicPrivacySettings();
    private void OpenVbWebsiteBtn_Click(object sender, RoutedEventArgs e) => VbCableInstaller.OpenOfficialWebsite();

    private void OpenPersonalWebsiteBtn_Click(object sender, RoutedEventArgs e) => OpenHttpsUrlSafe("https://timothyhoogland.com");

    private void OpenGitHubRepoBtn_Click(object sender, RoutedEventArgs e) => OpenHttpsUrlSafe("https://github.com/houseofbugs/PipeDown");

    private void OpenThirdPartyNoticesBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string localNotices = System.IO.Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.txt");
            if (System.IO.File.Exists(localNotices))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = localNotices,
                    UseShellExecute = true
                });
                return;
            }
        }
        catch { }

        OpenHttpsUrlSafe("https://github.com/houseofbugs/PipeDown/blob/main/THIRD_PARTY_NOTICES.txt");
    }

    private void ViewDiagnosticLogBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string logPath = DiagnosticLogger.LogFilePath;
            if (!System.IO.File.Exists(logPath))
                DiagnosticLogger.Info("Diagnostic log opened by user.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = logPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowDarkDialog("Couldn't Open Log", $"Log location: {DiagnosticLogger.LogFilePath}\n\n{ex.Message}", "OK");
        }
    }

    private void CopyDiagnosticReportBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var caps = AudioDeviceManager.GetCaptureDevices();
            var rens = AudioDeviceManager.GetRenderDevices();
            string report = DiagnosticLogger.BuildDiagnosticReport(_audioEngine, _settings, caps, rens);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;

            if (ClipboardHelper.TrySetText(report, hwnd, out string? clipErr))
            {
                ShowDarkDialog(
                    "Diagnostic Report Copied",
                    "A clean troubleshooting summary and recent startup logs (with Windows usernames and PC names removed) were copied to your clipboard.",
                    "OK");
                return;
            }

            DiagnosticLogger.Warn($"Clipboard copy failed after retries ({clipErr}); falling back to temp report file.");
            if (ClipboardHelper.TryWriteFallbackReportFile(report, out string fallbackPath, out string? fileErr))
            {
                ShowDarkDialog(
                    "Report Opened in Notepad",
                    $"Another app was holding the Windows clipboard open, so PipeDown saved and opened the scrubbed report here:\n\n{fallbackPath}",
                    "OK");
                return;
            }

            ShowDarkDialog("Couldn't Copy Report", $"{clipErr}\n\nFallback file error: {fileErr}", "OK");
        }
        catch (Exception ex)
        {
            ShowDarkDialog("Couldn't Copy Report", ex.Message, "OK");
        }
    }

    private void SendDiagnosticToGitHubBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var caps = AudioDeviceManager.GetCaptureDevices();
            var rens = AudioDeviceManager.GetRenderDevices();
            string report = DiagnosticLogger.BuildDiagnosticReport(_audioEngine, _settings, caps, rens);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            bool copied = ClipboardHelper.TrySetText(report, hwnd, out string? clipErr);
            if (!copied)
                DiagnosticLogger.Warn($"Send-to-GitHub clipboard copy skipped after retries ({clipErr}).");
            string url = DiagnosticLogger.BuildPreFilledGitHubIssueUrl(report, copiedToClipboard: copied);
            OpenHttpsUrlSafe(url);
        }
        catch (Exception ex)
        {
            ShowDarkDialog("Couldn't Open GitHub", ex.Message, "OK");
        }
    }

    private static void OpenHttpsUrlSafe(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = uri.ToString(),
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }
}
