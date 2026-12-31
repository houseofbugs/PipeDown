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
/// Hardened Linux global hotkey manager:
/// - On X11 sessions, owns the X11 Display connection strictly on the event thread (zero cross-thread XCloseDisplay)
/// - Never joins worker threads while holding _lock (zero shutdown/rebind deadlock)
/// - Releases any held keys and emits ListenerLost on rebind, stop, or X11 disconnect so Push-to-Talk stays safe
/// - Suppresses stale callbacks via a monotonic binding generation counter
/// - On pure Wayland sessions, stays cleanly idle while PipeDown CLI IPC provides instant compositor shortcuts
/// </summary>
public sealed class LinuxHotkeyManager : IDisposable
{
    public const uint MOD_SHIFT = 0x0001;
    public const uint MOD_CONTROL = 0x0004;
    public const uint MOD_ALT = 0x0008;
    public const uint MOD_SUPER = 0x0040;
    private const uint LockMask = 0x0002;
    private const uint Mod2Mask = 0x0010;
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

    private long _bindingGeneration;
    private CancellationTokenSource? _loopCts;
    private Thread? _eventThread;
    private volatile bool _x11Active;
    private volatile string? _lastBackendError;
    private bool _disposed;

    public bool IsWaylandSession => LinuxDesktopServices.IsWaylandSession;
    public bool IsX11ListenerActive => _x11Active;
    public string? LastBackendError => _lastBackendError;
    public int ActiveBindingCount { get { lock (_lock) return _bindings.Count; } }

    public string BackendStatusLabel
    {
        get
        {
            if (IsWaylandSession)
                return "Wayland session — bind PipeDown CLI commands in your desktop/WM shortcuts";
            if (!string.IsNullOrWhiteSpace(_lastBackendError))
                return $"X11 Global Hotkeys unavailable ({_lastBackendError})";
            if (_x11Active)
                return $"X11 Global Hotkeys active ({ActiveBindingCount} bound)";
            if (!LinuxDesktopServices.HasX11Display)
                return "Headless session — use PipeDown CLI commands";
            return "X11 Global Hotkeys ready (bind a key below)";
        }
    }

    public event Action<HotkeyAction>? HotkeyPressed;
    public event Action<HotkeyAction>? HotkeyReleased;
    public event Action<string>? ListenerLost;

    public LinuxHotkeyManager(bool enableX11Backend = true)
    {
        _enableX11Backend = enableX11Backend && OperatingSystem.IsLinux() && !IsWaylandSession && LinuxDesktopServices.HasX11Display;
    }

    public bool HasBindingFor(HotkeyAction action)
    {
        lock (_lock)
            return _bindings.Any(b => b.Action == action);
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
        // Step 1: Stop old X11 loop cleanly WITHOUT holding _lock during Thread.Join!
        var releasedOnStop = StopX11LoopAndReleaseHeldKeys();

        foreach (var act in releasedOnStop)
            try { HotkeyReleased?.Invoke(act); } catch { }

        List<HotkeyBinding> snapshot;
        long gen;
        CancellationTokenSource? newCts = null;

        lock (_lock)
        {
            if (_disposed)
                return;

            _bindings.Clear();
            _lastBackendError = null;
            _bindingGeneration++;
            gen = _bindingGeneration;

            TryAddBindingLocked(HotkeyAction.ToggleIsolation, toggleIsolation);
            TryAddBindingLocked(HotkeyAction.PresetFullMuzzle, presetFullMuzzle);
            TryAddBindingLocked(HotkeyAction.PresetSelectiveHearing, presetSelective);
            TryAddBindingLocked(HotkeyAction.PresetPoliteNod, presetPolite);
            TryAddBindingLocked(HotkeyAction.ToggleMicMute, toggleMicMute);
            TryAddBindingLocked(HotkeyAction.ToggleWhisperBoost, toggleWhisperBoost);
            TryAddBindingLocked(HotkeyAction.ToggleVoiceMode, toggleVoiceMode);

            if (_bindings.Count == 0 || !_enableX11Backend)
                return;

            snapshot = _bindings.ToList();
            newCts = new CancellationTokenSource();
            _loopCts = newCts;
            _eventThread = new Thread(() => RunX11ThreadOwned(snapshot, gen, newCts.Token))
            {
                Name = "PipeDown-X11-Hotkeys",
                IsBackground = true
            };
            _eventThread.Start();
        }
    }

    private List<HotkeyAction> StopX11LoopAndReleaseHeldKeys()
    {
        Thread? threadToJoin;
        CancellationTokenSource? ctsToCancel;
        var heldToRelease = new List<HotkeyAction>();

        lock (_lock)
        {
            _bindingGeneration++;
            _x11Active = false;
            foreach (var b in _bindings)
            {
                if (b.IsHeld)
                {
                    b.IsHeld = false;
                    heldToRelease.Add(b.Action);
                }
            }

            ctsToCancel = _loopCts;
            threadToJoin = _eventThread;
            _loopCts = null;
            _eventThread = null;
        }

        // Cancel & join strictly OUTSIDE _lock so event callbacks can never deadlock!
        try { ctsToCancel?.Cancel(); } catch { }
        try { threadToJoin?.Join(800); } catch { }
        try { ctsToCancel?.Dispose(); } catch { }

        return heldToRelease;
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

    /// <summary>
    /// Sole owner of the X11 Display handle: opens, grabs keys, pumps events, ungrabs, and closes
    /// on the exact same thread so XCloseDisplay is never called concurrently with XNextEvent.
    /// </summary>
    private void RunX11ThreadOwned(List<HotkeyBinding> snapshot, long expectedGen, CancellationToken ct)
    {
        IntPtr display = IntPtr.Zero;
        nuint rootWindow = 0;
        uint[] ignoreMasks = [0, LockMask, Mod2Mask, LockMask | Mod2Mask];
        var grabbed = new List<HotkeyBinding>();

        try
        {
            display = XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                _lastBackendError = "XOpenDisplay failed";
                NotifyListenerLostIfCurrent(expectedGen, "Unable to open X11 display for global shortcuts");
                return;
            }

            int screen = XDefaultScreen(display);
            rootWindow = XRootWindow(display, screen);

            foreach (var b in snapshot)
            {
                string xSymName = MapToX11KeysymName(b.KeyName);
                nuint sym = XStringToKeysym(xSymName);
                if (sym == 0)
                    continue;
                byte kc = XKeysymToKeycode(display, sym);
                if (kc == 0)
                    continue;

                b.X11Keycode = kc;
                foreach (uint ig in ignoreMasks)
                    XGrabKey(display, kc, b.Modifiers | ig, rootWindow, 0, GrabModeAsync, GrabModeAsync);
                grabbed.Add(b);
            }

            if (grabbed.Count == 0)
            {
                _lastBackendError = "No valid X11 keycodes resolved";
                NotifyListenerLostIfCurrent(expectedGen, "Configured hotkeys could not be bound on X11");
                return;
            }

            XSync(display, 0);
            if (IsGenerationCurrent(expectedGen) && !ct.IsCancellationRequested)
                _x11Active = true;

            while (!ct.IsCancellationRequested && IsGenerationCurrent(expectedGen))
            {
                if (XPending(display) <= 0)
                {
                    if (ct.WaitHandle.WaitOne(12))
                        break;
                    continue;
                }

                XNextEvent(display, out XEvent ev);
                if (ev.Type == KeyPressEvent)
                {
                    uint mods = ev.XKey.State & RelevantModMask;
                    ProcessKeyTransition((int)ev.XKey.Keycode, isBreak: false, mods, Environment.TickCount64, useX11Code: true, expectedGen);
                }
                else if (ev.Type == KeyReleaseEvent)
                {
                    // Filter X11 synthetic auto-repeat pairs (KeyRelease immediately followed by identical-timestamp KeyPress)
                    if (XEventsQueued(display, QueuedAfterReading) > 0)
                    {
                        XPeekEvent(display, out XEvent next);
                        if (next.Type == KeyPressEvent &&
                            next.XKey.Time == ev.XKey.Time &&
                            next.XKey.Keycode == ev.XKey.Keycode)
                        {
                            continue;
                        }
                    }

                    uint mods = ev.XKey.State & RelevantModMask;
                    ProcessKeyTransition((int)ev.XKey.Keycode, isBreak: true, mods, Environment.TickCount64, useX11Code: true, expectedGen);
                }
            }
        }
        catch (Exception ex)
        {
            _lastBackendError = ex.Message;
            LinuxDiagnosticLogger.Warn($"X11 global hotkey loop exited: {ex.Message}");
            NotifyListenerLostIfCurrent(expectedGen, $"X11 shortcut listener stopped: {ex.Message}");
        }
        finally
        {
            if (IsGenerationCurrent(expectedGen))
                _x11Active = false;

            if (display != IntPtr.Zero)
            {
                try
                {
                    foreach (var b in grabbed)
                    {
                        if (b.X11Keycode == 0) continue;
                        foreach (uint ig in ignoreMasks)
                            XUngrabKey(display, b.X11Keycode, b.Modifiers | ig, rootWindow);
                    }
                    XSync(display, 0);
                    XCloseDisplay(display);
                }
                catch { }
            }
        }
    }

    private bool IsGenerationCurrent(long gen)
    {
        lock (_lock)
            return !_disposed && _bindingGeneration == gen;
    }

    private void NotifyListenerLostIfCurrent(long expectedGen, string reason)
    {
        List<HotkeyAction> held = [];
        lock (_lock)
        {
            if (_disposed || _bindingGeneration != expectedGen)
                return;
            _x11Active = false;
            foreach (var b in _bindings)
            {
                if (b.IsHeld)
                {
                    b.IsHeld = false;
                    held.Add(b.Action);
                }
            }
        }

        foreach (var a in held)
            try { HotkeyReleased?.Invoke(a); } catch { }
        try { ListenerLost?.Invoke(reason); } catch { }
    }

    /// <summary>Deterministic state-machine hook used by `--check` self-verification.</summary>
    public void SimulateKeyTransitionForSelfCheck(int virtualKeyCode, bool isBreak, uint currentMods, long nowTickMs)
    {
        long gen;
        lock (_lock) gen = _bindingGeneration;
        ProcessKeyTransition(virtualKeyCode, isBreak, currentMods, nowTickMs, useX11Code: false, gen);
    }

    private void ProcessKeyTransition(int code, bool isBreak, uint currentMods, long nowTickMs, bool useX11Code, long expectedGen)
    {
        List<HotkeyAction>? toFirePress = null;
        List<HotkeyAction>? toFireRelease = null;

        lock (_lock)
        {
            if (_disposed || _bindingGeneration != expectedGen)
                return;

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
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        var released = StopX11LoopAndReleaseHeldKeys();
        foreach (var act in released)
            try { HotkeyReleased?.Invoke(act); } catch { }

        lock (_lock)
        {
            _bindings.Clear();
        }
    }
}
