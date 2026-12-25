using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace PipeDown.Services;

public enum HotkeyAction
{
    ToggleIsolation = 1,
    PresetFullMuzzle = 2,
    PresetSelectiveHearing = 3,
    PresetPoliteNod = 4,
    ToggleMicMute = 5,
    ToggleWhisperBoost = 6,
    ToggleVoiceMode = 7
}

/// <summary>
/// Non-blocking (pass-through) system-wide hotkey listener using Win32 Raw Input (RIDEV_INPUTSINK / WM_INPUT).
/// Lazily registers Raw Input ONLY when at least one hotkey is bound, and unregisters immediately when cleared.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const ushort HID_USAGE_PAGE_GENERIC = 0x0001;
    private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x0006;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const ushort RI_KEY_BREAK = 0x0001;

    private const int WS_EX_TOPMOST_NOACTIVATE_TOOL = 0x08000080;

    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    private readonly record struct HotkeyBinding(HotkeyAction Action, uint Mods, uint Vk);

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
    private static readonly uint KeyboardSize = (uint)Marshal.SizeOf<RAWKEYBOARD>();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        [In] ref RAWINPUTDEVICE pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput,
        uint uiCommand,
        IntPtr pData,
        ref uint pcbSize,
        uint cbSizeHeader);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private HwndSource? _hwndSource;
    private IntPtr _rawBufferPtr;
    private const uint RawBufferCapacity = 128;

    private readonly List<HotkeyBinding> _bindings = new(7);
    private readonly bool[] _vkDown = new bool[256];
    private readonly long[] _lastMakeTick = new long[256];
    private readonly uint[] _heldActionVk = new uint[16];
    private bool _disposed;

    public bool IsRawInputRegistered { get; private set; }
    public int ActiveBindingCount => _bindings.Count;

    public event Action<HotkeyAction>? HotkeyPressed;
    public event Action<HotkeyAction>? HotkeyReleased;

    public void ApplyBindings(
        string? toggleIso,
        string? presetFullMuzzle,
        string? presetSelectiveHearing,
        string? presetPoliteNod,
        string? toggleMicMute = null,
        string? toggleWhisperBoost = null,
        string? toggleVoiceMode = null)
    {
        if (_disposed) return;

        _bindings.Clear();
        Array.Clear(_heldActionVk, 0, _heldActionVk.Length);
        TryAddBinding(HotkeyAction.ToggleIsolation, toggleIso);
        TryAddBinding(HotkeyAction.ToggleMicMute, toggleMicMute);
        TryAddBinding(HotkeyAction.ToggleVoiceMode, toggleVoiceMode);
        TryAddBinding(HotkeyAction.ToggleWhisperBoost, toggleWhisperBoost);
        TryAddBinding(HotkeyAction.PresetFullMuzzle, presetFullMuzzle);
        TryAddBinding(HotkeyAction.PresetSelectiveHearing, presetSelectiveHearing);
        TryAddBinding(HotkeyAction.PresetPoliteNod, presetPoliteNod);

        if (_bindings.Count > 0)
            EnsureSinkRegistered();
        else
            UnregisterRawInputSink();
    }

    private void EnsureSinkRegistered()
    {
        if (IsRawInputRegistered || _disposed)
            return;

        try
        {
            if (_rawBufferPtr == IntPtr.Zero)
                _rawBufferPtr = Marshal.AllocHGlobal((int)RawBufferCapacity);

            if (_hwndSource == null)
            {
                var parameters = new HwndSourceParameters("PipeDownGlobalHotkeySink")
                {
                    Width = 0,
                    Height = 0,
                    PositionX = 0,
                    PositionY = 0,
                    WindowStyle = 0,
                    ExtendedWindowStyle = WS_EX_TOPMOST_NOACTIVATE_TOOL
                };
                _hwndSource = new HwndSource(parameters);
                _hwndSource.AddHook(WndProc);
            }

            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = HID_USAGE_PAGE_GENERIC,
                usUsage = HID_USAGE_GENERIC_KEYBOARD,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = _hwndSource.Handle
            };
            IsRawInputRegistered = RegisterRawInputDevices(
                ref rid,
                1,
                (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }
        catch
        {
            IsRawInputRegistered = false;
        }
    }

    private void UnregisterRawInputSink()
    {
        if (!IsRawInputRegistered)
            return;

        try
        {
            var removeRid = new RAWINPUTDEVICE
            {
                usUsagePage = HID_USAGE_PAGE_GENERIC,
                usUsage = HID_USAGE_GENERIC_KEYBOARD,
                dwFlags = RIDEV_REMOVE,
                hwndTarget = IntPtr.Zero
            };
            RegisterRawInputDevices(ref removeRid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }
        catch { }

        IsRawInputRegistered = false;
        Array.Clear(_vkDown, 0, _vkDown.Length);
        Array.Clear(_heldActionVk, 0, _heldActionVk.Length);
    }

    private void TryAddBinding(HotkeyAction action, string? comboSpec)
    {
        if (string.IsNullOrWhiteSpace(comboSpec))
            return;

        if (!TryParseCombo(comboSpec, out uint mods, out uint vk, out _))
            return;

        _bindings.Add(new HotkeyBinding(action, mods, NormalizeVirtualKey(vk)));
    }

    public void UnregisterAll()
    {
        _bindings.Clear();
        UnregisterRawInputSink();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUT && _rawBufferPtr != IntPtr.Zero && _bindings.Count > 0)
        {
            uint size = RawBufferCapacity;
            uint copied = GetRawInputData(lParam, RID_INPUT, _rawBufferPtr, ref size, HeaderSize);
            if (copied != unchecked((uint)-1) && copied >= HeaderSize + KeyboardSize)
            {
                uint dwType = (uint)Marshal.ReadInt32(_rawBufferPtr, 0);
                if (dwType == RIM_TYPEKEYBOARD)
                {
                    IntPtr kbPtr = IntPtr.Add(_rawBufferPtr, (int)HeaderSize);
                    RAWKEYBOARD kb = Marshal.PtrToStructure<RAWKEYBOARD>(kbPtr);
                    if (kb.VKey > 0 && kb.VKey < 0xFF)
                    {
                        uint vk = NormalizeVirtualKey(kb.VKey);
                        bool isBreak = (kb.Flags & RI_KEY_BREAK) != 0
                                       || kb.Message == WM_KEYUP
                                       || kb.Message == WM_SYSKEYUP;
                        bool isMake = !isBreak && (kb.Message == WM_KEYDOWN || kb.Message == WM_SYSKEYDOWN || kb.Message == 0);

                        if (isBreak)
                            ProcessKeyTransition(vk, isBreak: true);
                        else if (isMake)
                            ProcessKeyTransition(vk, isBreak: false);
                    }
                }
            }
        }
        return IntPtr.Zero;
    }

    internal void SimulateKeyTransitionForSelfCheck(uint vk, bool isBreak, uint activeModifiers, long simulatedTickMs)
    {
        ProcessKeyTransitionCore(NormalizeVirtualKey(vk), isBreak, activeModifiers, simulatedTickMs);
    }

    private void ProcessKeyTransition(uint vk, bool isBreak)
    {
        long now = Environment.TickCount64;
        uint mods = QueryActiveModifiers(now);
        ProcessKeyTransitionCore(vk, isBreak, mods, now);
    }

    public bool VerifyHeldActionStillDown(HotkeyAction action)
    {
        int idx = (int)action;
        if (idx <= 0 || idx >= _heldActionVk.Length)
            return false;

        uint vk = _heldActionVk[idx];
        if (vk == 0)
            return false;

        bool down = (GetAsyncKeyState((int)vk) & 0x8000) != 0;
        if (!down)
        {
            _heldActionVk[idx] = 0;
            if (vk < _vkDown.Length)
                _vkDown[vk] = false;
        }
        return down;
    }

    private void ProcessKeyTransitionCore(uint vk, bool isBreak, uint currentMods, long now)
    {
        if (vk == 0 || vk >= 256)
            return;

        if (isBreak)
        {
            _vkDown[vk] = false;
            for (int a = 1; a < _heldActionVk.Length; a++)
            {
                if (_heldActionVk[a] == vk)
                {
                    _heldActionVk[a] = 0;
                    HotkeyReleased?.Invoke((HotkeyAction)a);
                }
            }
            return;
        }

        bool wasAlreadyDown = _vkDown[vk];
        _vkDown[vk] = true;
        _lastMakeTick[vk] = now;

        if (wasAlreadyDown)
            return;

        if (vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN)
            return;

        for (int i = 0; i < _bindings.Count; i++)
        {
            var b = _bindings[i];
            if (b.Vk == vk && b.Mods == currentMods)
            {
                int idx = (int)b.Action;
                if (idx > 0 && idx < _heldActionVk.Length)
                    _heldActionVk[idx] = vk;
                HotkeyPressed?.Invoke(b.Action);
                break;
            }
        }
    }

    private uint QueryActiveModifiers(long now)
    {
        uint mods = 0;
        if (IsModifierActive(VK_CONTROL, now)) mods |= MOD_CONTROL;
        if (IsModifierActive(VK_MENU, now)) mods |= MOD_ALT;
        if (IsModifierActive(VK_SHIFT, now)) mods |= MOD_SHIFT;
        if (IsModifierActive(VK_LWIN, now) || IsModifierActive(VK_RWIN, now)) mods |= MOD_WIN;
        return mods;
    }

    private bool IsModifierActive(int modVk, long now)
    {
        if ((GetAsyncKeyState(modVk) & 0x8000) != 0)
            return true;

        if (_vkDown[modVk] && (now - _lastMakeTick[modVk] <= 45))
            return true;

        _vkDown[modVk] = false;
        return false;
    }

    private static uint NormalizeVirtualKey(uint vk) => vk switch
    {
        VK_LSHIFT or VK_RSHIFT => VK_SHIFT,
        VK_LCONTROL or VK_RCONTROL => VK_CONTROL,
        VK_LMENU or VK_RMENU => VK_MENU,
        _ => vk
    };

    public static bool TryCaptureFromKeyEvent(System.Windows.Input.KeyEventArgs e, out bool shouldClear, out string? serializedCombo)
    {
        shouldClear = false;
        serializedCombo = null;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.DeadCharProcessed or Key.ImeProcessed)
            return false;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return false;
        }

        ModifierKeys mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None && key is Key.Escape or Key.Back or Key.Delete)
        {
            shouldClear = true;
            return true;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
            return false;

        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(key.ToString());

        serializedCombo = string.Join("+", parts);
        return true;
    }

    public static bool TryParseCombo(string? spec, out uint win32Mods, out uint vk, out string prettyDisplay)
    {
        win32Mods = 0;
        vk = 0;
        prettyDisplay = "";

        if (string.IsNullOrWhiteSpace(spec))
            return false;

        string[] tokens = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        Key parsedKey = Key.None;
        var displayParts = new List<string>();

        foreach (string tok in tokens)
        {
            if (tok.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || tok.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                win32Mods |= MOD_CONTROL;
                if (!displayParts.Contains("Ctrl")) displayParts.Add("Ctrl");
            }
            else if (tok.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                win32Mods |= MOD_ALT;
                if (!displayParts.Contains("Alt")) displayParts.Add("Alt");
            }
            else if (tok.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                win32Mods |= MOD_SHIFT;
                if (!displayParts.Contains("Shift")) displayParts.Add("Shift");
            }
            else if (tok.Equals("Win", StringComparison.OrdinalIgnoreCase) || tok.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                win32Mods |= MOD_WIN;
                if (!displayParts.Contains("Win")) displayParts.Add("Win");
            }
            else if (Enum.TryParse<Key>(tok, ignoreCase: true, out var k) && k != Key.None)
            {
                parsedKey = k;
            }
        }

        if (parsedKey == Key.None)
            return false;

        int rawVk = KeyInterop.VirtualKeyFromKey(parsedKey);
        if (rawVk <= 0)
            return false;

        vk = NormalizeVirtualKey((uint)rawVk);
        displayParts.Add(FormatKeyFriendlyName(parsedKey));
        prettyDisplay = string.Join(" + ", displayParts);
        return true;
    }

    private static string FormatKeyFriendlyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => $"Num {(int)(key - Key.NumPad0)}",
        Key.OemPlus => "+",
        Key.OemMinus => "-",
        Key.OemTilde => "~",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        Key.Multiply => "Num *",
        Key.Add => "Num +",
        Key.Subtract => "Num -",
        Key.Divide => "Num /",
        Key.Decimal => "Num .",
        _ => key.ToString()
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();

        if (_hwndSource != null)
        {
            try { _hwndSource.RemoveHook(WndProc); } catch { }
            try { _hwndSource.Dispose(); } catch { }
            _hwndSource = null;
        }

        if (_rawBufferPtr != IntPtr.Zero)
        {
            try { Marshal.FreeHGlobal(_rawBufferPtr); } catch { }
            _rawBufferPtr = IntPtr.Zero;
        }
    }
}
