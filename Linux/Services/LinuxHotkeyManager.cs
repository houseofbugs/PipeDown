using System.Runtime.InteropServices;

namespace PipeDown.Services;

public enum HotkeyAction
{
    ToggleIsolation = 0,
    PresetFullMuzzle = 1,
    PresetSelectiveHearing = 2,
    PresetPoliteNod = 3,
    ToggleMicMute = 4,
    ToggleWhisperBoost = 5,
    ToggleVoiceMode = 6
}

/// <summary>
/// Linux global hotkey manager:
/// - On X11 sessions (and XWayland where permitted), binds non-blocking global keys via libX11.so.6
///   (XGrabKey / XNextEvent) with synthetic key-repeat filtering so Hold-to-Mute &amp; Hold-to-Talk work cleanly.
/// - On pure Wayland sessions (which block global key snooping by design), stays cleanly idle while
///   PipeDown's Unix-socket CLI (`pipedown --toggle-mute`, `--toggle-mode`, etc.) provides instant WM bindings.
/// </summary>
public sealed class LinuxHotkeyManager : IDisposable
{
    public const uint MOD_SHIFT = 0x0001;
    public const uint MOD_CONTROL = 0x0004;
    public const uint MOD_ALT = 0x0008;
    public const uint MOD_SUPER = 0x0040;
    private const uint LockMask = 0x0002;    // CapsLock
    private const uint Mod2Mask = 0x0010;    // NumLock
    private const uint RelevantModMask = MOD_SHIFT | MOD_CONTROL | MOD_ALT | MOD_SUPER;

    private const int KeyPressEvent = 2;
    private const int KeyReleaseEvent = 3;
    private const int GrabModeAsync = 1;
    private const int QueuedAfterReading = 1;

    private const string LibX11 = "libX11.so.6";

    [StructLayout(LayoutKind.Sequential)]
    private struct XKeyEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public IntPtr Display;
        public nuint Window;
        public nuint Root;
        public nuint Subwindow;
        public nuint Time;
        public int X;
        public int Y;
        public int XRoot;
        public int YRoot;
        public uint State;
        public uint Keycode;
        public int SameScreen;
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XEvent
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(0)] public XKeyEvent XKey;
    }

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(string? displayName);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern int XDefaultScreen(IntPtr display);
    [DllImport(LibX11)] private static extern nuint XRootWindow(IntPtr display, int screenNumber);
    [DllImport(LibX11)] private static extern nuint XStringToKeysym(string str);
    [DllImport(LibX11)] private static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(LibX11)] private static extern int XGrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow, int ownerEvents, int pointerMode, int keyboardMode);
    [DllImport(LibX11)] private static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, nuint grabWindow);
    [DllImport(LibX11)] private static extern int XSync(IntPtr display, int discard);
    [DllImport(LibX11)] private static extern int XPending(IntPtr display);
    [DllImport(LibX11)] private static extern int XNextEvent(IntPtr display, out XEvent ev);
    [DllImport(LibX11)] private static extern int XEventsQueued(IntPtr display, int mode);
    [DllImport(LibX11)] private static extern int XPeekEvent(IntPtr display, out XEvent ev);

    private sealed class HotkeyBinding
    {
        public HotkeyAction Action;
        public uint Modifiers;
        public string KeyName = "";
        public int VirtualKeyCode;
        public byte X11Keycode;
        public bool IsHeld;
        public long LastPressTick;
    }

    private readonly object _lock = new();
    private readonly List<HotkeyBinding> _bindings = [];
    private readonly bool _enableX11Backend;

    private IntPtr _display;
    private nuint _rootWindow;
    private Thread? _eventThread;
    private volatile bool _running;
    private bool _x11Active;
    private bool _disposed;

    public bool IsWaylandSession => LinuxDesktopServices.IsWaylandSession;
    public bool IsX11ListenerActive => _x11Active;
    public int ActiveBindingCount { get { lock (_lock) return _bindings.Count; } }

    public string BackendStatusLabel
    {
        get
        {
            if (IsWaylandSession)
                return "Wayland session — bind PipeDown CLI commands in your desktop/WM shortcuts";
            if (_x11Active)
                return $"X11 Global Hotkeys active ({ActiveBindingCount} bound)";
            if (!LinuxDesktopServices.HasX11Display)
                return "Headless session — use PipeDown CLI commands";
            return "X11 Global Hotkeys ready (bind a key below)";
        }
    }

    public event Action<HotkeyAction>? HotkeyPressed;
    public event Action<HotkeyAction>? HotkeyReleased;

    public LinuxHotkeyManager(bool enableX11Backend = true)
    {
        _enableX11Backend = enableX11Backend && OperatingSystem.IsLinux() && !IsWaylandSession && LinuxDesktopServices.HasX11Display;
    }

    public void ApplyBindings(
        string? toggleIsolation,
        string? presetFullMuzzle,
        string? presetSelective,
        string? presetPolite,
        string? toggleMicMute = null,
        string? toggleWhisperBoost = null,
        string? toggleVoiceMode = null)
    {
        lock (_lock)
        {
            StopX11LoopLocked();
            _bindings.Clear();

            TryAddBindingLocked(HotkeyAction.ToggleIsolation, toggleIsolation);
            TryAddBindingLocked(HotkeyAction.PresetFullMuzzle, presetFullMuzzle);
            TryAddBindingLocked(HotkeyAction.PresetSelectiveHearing, presetSelective);
            TryAddBindingLocked(HotkeyAction.PresetPoliteNod, presetPolite);
            TryAddBindingLocked(HotkeyAction.ToggleMicMute, toggleMicMute);
            TryAddBindingLocked(HotkeyAction.ToggleWhisperBoost, toggleWhisperBoost);
            TryAddBindingLocked(HotkeyAction.ToggleVoiceMode, toggleVoiceMode);

            if (_bindings.Count > 0 && _enableX11Backend)
                StartX11LoopLocked();
        }
    }

    private void TryAddBindingLocked(HotkeyAction action, string? combo)
    {
        if (!TryParseShortcut(combo, out uint mods, out string keyName, out int vk))
            return;

        _bindings.Add(new HotkeyBinding
        {
            Action = action,
            Modifiers = mods,
            KeyName = keyName,
            VirtualKeyCode = vk
        });
    }

    private void StartX11LoopLocked()
    {
        try
        {
            _display = XOpenDisplay(null);
            if (_display == IntPtr.Zero)
                return;

            int screen = XDefaultScreen(_display);
            _rootWindow = XRootWindow(_display, screen);

            uint[] ignoreMasks = [0, LockMask, Mod2Mask, LockMask | Mod2Mask];
            int grabbed = 0;

            foreach (var b in _bindings)
            {
                string xSymName = MapToX11KeysymName(b.KeyName);
                nuint sym = XStringToKeysym(xSymName);
                if (sym == 0)
                    continue;
                byte kc = XKeysymToKeycode(_display, sym);
                if (kc == 0)
                    continue;

                b.X11Keycode = kc;
                foreach (uint ig in ignoreMasks)
                    XGrabKey(_display, kc, b.Modifiers | ig, _rootWindow, 0, GrabModeAsync, GrabModeAsync);
                grabbed++;
            }

            if (grabbed == 0)
            {
                XCloseDisplay(_display);
                _display = IntPtr.Zero;
                return;
            }

            XSync(_display, 0);
            _running = true;
            _x11Active = true;
            _eventThread = new Thread(X11EventLoop)
            {
                Name = "PipeDown-X11-Hotkeys",
                IsBackground = true
            };
            _eventThread.Start();
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Warn($"X11 global hotkey init skipped: {ex.Message}");
            StopX11LoopLocked();
        }
    }

    private void StopX11LoopLocked()
    {
        _running = false;
        _x11Active = false;

        if (_eventThread != null)
        {
            try { _eventThread.Join(400); } catch { }
            _eventThread = null;
        }

        if (_display != IntPtr.Zero)
        {
            try
            {
                uint[] ignoreMasks = [0, LockMask, Mod2Mask, LockMask | Mod2Mask];
                foreach (var b in _bindings)
                {
                    if (b.X11Keycode == 0) continue;
                    foreach (uint ig in ignoreMasks)
                        XUngrabKey(_display, b.X11Keycode, b.Modifiers | ig, _rootWindow);
                }
                XSync(_display, 0);
                XCloseDisplay(_display);
            }
            catch { }
            _display = IntPtr.Zero;
        }
    }

    private void X11EventLoop()
    {
        while (_running && _display != IntPtr.Zero)
        {
            try
            {
                if (XPending(_display) <= 0)
                {
                    Thread.Sleep(12);
                    continue;
                }

                XNextEvent(_display, out XEvent ev);
                if (ev.Type == KeyPressEvent)
                {
                    uint mods = ev.XKey.State & RelevantModMask;
                    ProcessKeyTransition((int)ev.XKey.Keycode, isBreak: false, mods, Environment.TickCount64, useX11Code: true);
                }
                else if (ev.Type == KeyReleaseEvent)
                {
                    // Filter X11 synthetic auto-repeat pairs (KeyRelease immediately followed by identical-timestamp KeyPress)
                    if (XEventsQueued(_display, QueuedAfterReading) > 0)
                    {
                        XPeekEvent(_display, out XEvent next);
                        if (next.Type == KeyPressEvent &&
                            next.XKey.Time == ev.XKey.Time &&
                            next.XKey.Keycode == ev.XKey.Keycode)
                        {
                            continue;
                        }
                    }

                    uint mods = ev.XKey.State & RelevantModMask;
                    ProcessKeyTransition((int)ev.XKey.Keycode, isBreak: true, mods, Environment.TickCount64, useX11Code: true);
                }
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Deterministic state-machine hook used by `--check` self-verification.</summary>
    public void SimulateKeyTransitionForSelfCheck(int virtualKeyCode, bool isBreak, uint currentMods, long nowTickMs)
    {
        ProcessKeyTransition(virtualKeyCode, isBreak, currentMods, nowTickMs, useX11Code: false);
    }

    private void ProcessKeyTransition(int code, bool isBreak, uint currentMods, long nowTickMs, bool useX11Code)
    {
        List<HotkeyAction>? toFirePress = null;
        List<HotkeyAction>? toFireRelease = null;

        lock (_lock)
        {
            foreach (var b in _bindings)
            {
                bool codeMatch = useX11Code ? (b.X11Keycode == code) : (b.VirtualKeyCode == code);
                if (!codeMatch)
                    continue;

                if (isBreak)
                {
                    if (b.IsHeld)
                    {
                        b.IsHeld = false;
                        (toFireRelease ??= []).Add(b.Action);
                    }
                }
                else
                {
                    if ((currentMods & RelevantModMask) == b.Modifiers && !b.IsHeld)
                    {
                        if (nowTickMs - b.LastPressTick < 60)
                            continue;
                        b.IsHeld = true;
                        b.LastPressTick = nowTickMs;
                        (toFirePress ??= []).Add(b.Action);
                    }
                }
            }
        }

        if (toFirePress != null)
            foreach (var a in toFirePress)
                try { HotkeyPressed?.Invoke(a); } catch { }

        if (toFireRelease != null)
            foreach (var a in toFireRelease)
                try { HotkeyReleased?.Invoke(a); } catch { }
    }

    public static bool TryParseShortcut(string? shortcut, out uint modifiers, out string keyName, out int virtualKey)
    {
        modifiers = 0;
        keyName = "";
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(shortcut))
            return false;

        string[] parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            string mod = parts[i].ToUpperInvariant();
            if (mod is "CTRL" or "CONTROL") modifiers |= MOD_CONTROL;
            else if (mod == "ALT") modifiers |= MOD_ALT;
            else if (mod == "SHIFT") modifiers |= MOD_SHIFT;
            else if (mod is "SUPER" or "WIN" or "META") modifiers |= MOD_SUPER;
            else return false;
        }

        keyName = parts[^1];
        virtualKey = MapKeyNameToVirtualKey(keyName);
        return virtualKey != 0;
    }

    private static int MapKeyNameToVirtualKey(string key)
    {
        string k = key.Trim().ToUpperInvariant();
        if (k.Length == 1 && k[0] >= 'A' && k[0] <= 'Z') return k[0];
        if (k.Length == 1 && k[0] >= '0' && k[0] <= '9') return k[0];
        if (k.StartsWith('F') && int.TryParse(k[1..], out int fNum) && fNum is >= 1 and <= 24)
            return 0x70 + (fNum - 1);

        return k switch
        {
            "SPACE" => 0x20,
            "PRIOR" or "PAGEUP" => 0x21,
            "NEXT" or "PAGEDOWN" => 0x22,
            "END" => 0x23,
            "HOME" => 0x24,
            "INSERT" => 0x2D,
            "DELETE" => 0x2E,
            "PAUSE" => 0x13,
            "SCROLL" or "SCROLLLOCK" => 0x91,
            "OEM3" or "GRAVE" or "TILDE" => 0xC0,
            "SUBTRACT" or "MINUS" => 0xBD,
            "ADD" or "PLUS" or "EQUALS" => 0xBB,
            "NUMPAD0" => 0x60,
            "NUMPAD1" => 0x61,
            "NUMPAD2" => 0x62,
            "NUMPAD3" => 0x63,
            "NUMPAD4" => 0x64,
            "NUMPAD5" => 0x65,
            "NUMPAD6" => 0x66,
            "NUMPAD7" => 0x67,
            "NUMPAD8" => 0x68,
            "NUMPAD9" => 0x69,
            _ => 0
        };
    }

    private static string MapToX11KeysymName(string key)
    {
        string k = key.Trim();
        string up = k.ToUpperInvariant();
        if (up.Length == 1 && up[0] >= 'A' && up[0] <= 'Z') return up.ToLowerInvariant();
        if (up.Length == 1 && up[0] >= '0' && up[0] <= '9') return up;
        if (up.StartsWith('F') && int.TryParse(up[1..], out int fNum) && fNum is >= 1 and <= 24)
            return $"F{fNum}";

        return up switch
        {
            "SPACE" => "space",
            "PRIOR" or "PAGEUP" => "Prior",
            "NEXT" or "PAGEDOWN" => "Next",
            "END" => "End",
            "HOME" => "Home",
            "INSERT" => "Insert",
            "DELETE" => "Delete",
            "PAUSE" => "Pause",
            "SCROLL" or "SCROLLLOCK" => "Scroll_Lock",
            "OEM3" or "GRAVE" or "TILDE" => "grave",
            "SUBTRACT" or "MINUS" => "minus",
            "ADD" or "PLUS" or "EQUALS" => "equal",
            "NUMPAD0" => "KP_0",
            "NUMPAD1" => "KP_1",
            "NUMPAD2" => "KP_2",
            "NUMPAD3" => "KP_3",
            "NUMPAD4" => "KP_4",
            "NUMPAD5" => "KP_5",
            "NUMPAD6" => "KP_6",
            "NUMPAD7" => "KP_7",
            "NUMPAD8" => "KP_8",
            "NUMPAD9" => "KP_9",
            _ => k
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            StopX11LoopLocked();
            _bindings.Clear();
        }
    }
}
