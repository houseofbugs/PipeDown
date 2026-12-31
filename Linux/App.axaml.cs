using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using PipeDown.Dsp;
using PipeDown.Services;
using PipeDown.Views;

namespace PipeDown;

public sealed partial class App : Application
{
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayFilterItem;
    private NativeMenuItem? _trayMuteItem;
    private NativeMenuItem? _trayModeItem;
    private NativeMenuItem? _trayWhisperItem;
    private NativeMenuItem? _trayMiniBarItem;
    private MainWindow? _mainWindow;
    private int _quitInitiated;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var controller = Program.SharedController ?? throw new InvalidOperationException("PipeDownController was not initialized.");
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _mainWindow = new MainWindow(controller);
            desktop.MainWindow = _mainWindow;

            SetupSystemTrayIcon(controller, desktop);

            controller.ShowWindowRequested += () =>
                Dispatcher.UIThread.Post(() => _mainWindow?.BringToForegroundFromTray());

            controller.QuitRequested += () =>
                Dispatcher.UIThread.Post(() => QuitApplication(controller, desktop));

            controller.StateChanged += () =>
                Dispatcher.UIThread.Post(() => RefreshTrayMenuState(controller));

            desktop.ShutdownRequested += (_, _) =>
            {
                try { _trayIcon?.Dispose(); } catch { }
                controller.EmergencyCleanup();
            };

            if (Program.StartMinimizedToTray && controller.Settings.HasCompletedOnboarding)
            {
                LinuxDiagnosticLogger.Info("Starting minimized to Linux system tray (--autostart).");
                _mainWindow.Hide();
            }
            else
            {
                _mainWindow.Show();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void SetupSystemTrayIcon(PipeDownController controller, IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            WindowIcon? icon = null;
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://PipeDown/Assets/PipeDown_Logo.png"));
                icon = new WindowIcon(stream);
            }
            catch { }

            var menu = new NativeMenu();

            var openItem = new NativeMenuItem("Show PipeDown");
            openItem.Click += (_, _) => _mainWindow?.BringToForegroundFromTray();
            menu.Items.Add(openItem);

            _trayMiniBarItem = new NativeMenuItem("Mini Bar Mode");
            _trayMiniBarItem.Click += (_, _) => _mainWindow?.ToggleMiniBarFromExternal();
            menu.Items.Add(_trayMiniBarItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            _trayFilterItem = new NativeMenuItem("Voice Filtering: ON");
            _trayFilterItem.Click += (_, _) => controller.SetFilterEnabled(!controller.Settings.FilterEnabled, notify: true);
            menu.Items.Add(_trayFilterItem);

            _trayMuteItem = new NativeMenuItem("Mute Microphone");
            _trayMuteItem.Click += (_, _) => controller.SetMicMuted(!controller.Engine.MicMuted, notify: true);
            menu.Items.Add(_trayMuteItem);

            _trayModeItem = new NativeMenuItem("Mode: Any Voice (Shared PC)");
            _trayModeItem.Click += (_, _) => _ = controller.TrySetUniversalMode(!controller.Settings.UniversalVoiceMode, notify: true);
            menu.Items.Add(_trayModeItem);

            _trayWhisperItem = new NativeMenuItem("Whisper Boost: OFF");
            _trayWhisperItem.Click += (_, _) => controller.SetWhisperBoost(!controller.Settings.WhisperBoostEnabled, notify: true);
            menu.Items.Add(_trayWhisperItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            var presetsMenu = new NativeMenu();
            var pPolite = new NativeMenuItem("Polite Nod");
            pPolite.Click += (_, _) => controller.ApplyPreset(IsolationPreset.PoliteNod, notify: true);
            var pSel = new NativeMenuItem("Selective Hearing");
            pSel.Click += (_, _) => controller.ApplyPreset(IsolationPreset.SelectiveHearing, notify: true);
            var pMuzzle = new NativeMenuItem("Full Muzzle");
            pMuzzle.Click += (_, _) => controller.ApplyPreset(IsolationPreset.FullMuzzle, notify: true);
            presetsMenu.Items.Add(pPolite);
            presetsMenu.Items.Add(pSel);
            presetsMenu.Items.Add(pMuzzle);
            menu.Items.Add(new NativeMenuItem("Preset") { Menu = presetsMenu });

            menu.Items.Add(new NativeMenuItemSeparator());

            var quitItem = new NativeMenuItem("Quit PipeDown");
            quitItem.Click += (_, _) => QuitApplication(controller, desktop);
            menu.Items.Add(quitItem);

            _trayIcon = new TrayIcon
            {
                ToolTipText = "PipeDown — 48 kHz AI Voice Filter",
                Menu = menu,
                IsVisible = true
            };
            if (icon != null)
                _trayIcon.Icon = icon;

            _trayIcon.Clicked += (_, _) => _mainWindow?.BringToForegroundFromTray();

            var icons = new TrayIcons { _trayIcon };
            TrayIcon.SetIcons(this, icons);
            RefreshTrayMenuState(controller);
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Warn($"System tray icon initialization skipped: {ex.Message}");
        }
    }

    private void RefreshTrayMenuState(PipeDownController controller)
    {
        if (_trayIcon == null)
            return;

        string modeLabel = controller.Settings.UniversalVoiceMode ? "Any Voice" : "My Voice";
        string state = controller.Engine.MicMuted
            ? "MUTED"
            : controller.Settings.FilterEnabled ? $"Active ({modeLabel})" : "Paused";

        _trayIcon.ToolTipText = $"PipeDown — {state}";
        if (_trayFilterItem != null)
            _trayFilterItem.Header = controller.Settings.FilterEnabled ? "Voice Filtering: ON ✓" : "Voice Filtering: PAUSED";
        if (_trayMuteItem != null)
            _trayMuteItem.Header = controller.Engine.MicMuted ? "Unmute Microphone (MUTED)" : "Mute Microphone";
        if (_trayModeItem != null)
        {
            _trayModeItem.Header = controller.Settings.UniversalVoiceMode
                ? (controller.HasUsableTargetProfile() ? "Switch to My Voice (Voice Lock)" : "My Voice (Record Voice First)")
                : "Switch to Any Voice (Shared PC)";
        }
        if (_trayWhisperItem != null)
            _trayWhisperItem.Header = controller.Settings.WhisperBoostEnabled ? "Whisper Boost: ON ✓" : "Whisper Boost: OFF";
    }

    public void QuitApplication(PipeDownController controller, IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (Interlocked.Exchange(ref _quitInitiated, 1) != 0)
            return;

        _mainWindow?.AllowRealClose();
        try { _trayIcon?.Dispose(); } catch { }
        controller.EmergencyCleanup();
        desktop.Shutdown();
    }
}
