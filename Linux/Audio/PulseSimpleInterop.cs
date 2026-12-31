using System.Runtime.InteropServices;

namespace PipeDown.Audio;

/// <summary>
/// Minimal, zero-dependency P/Invoke bindings to libpulse-simple.so.0 / libpulse.so.0.
/// Works natively on both PipeWire (via pipewire-pulse) and legacy PulseAudio servers across
/// Ubuntu, Debian, Mint, Pop!_OS, Fedora, and Arch without requiring -dev packages.
/// </summary>
internal static unsafe class PulseSimpleInterop
{
    private const string LibPulseSimple = "libpulse-simple.so.0";
    private const string LibPulse = "libpulse.so.0";

    public const int PA_STREAM_PLAYBACK = 1;
    public const int PA_STREAM_RECORD = 2;
    public const uint PA_SAMPLE_FLOAT32LE = 5;
    public const uint PA_BUFFER_ATTR_AUTO = uint.MaxValue;

    [StructLayout(LayoutKind.Sequential)]
    public struct PaSampleSpec
    {
        public uint Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PaBufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern IntPtr pa_simple_new(
        string? server,
        string name,
        int dir,
        string? dev,
        string streamName,
        ref PaSampleSpec ss,
        IntPtr map,
        ref PaBufferAttr attr,
        out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_simple_read(
        IntPtr s,
        float* data,
        nuint bytes,
        out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_simple_write(
        IntPtr s,
        float* data,
        nuint bytes,
        out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_simple_drain(IntPtr s, out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pa_simple_flush(IntPtr s, out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong pa_simple_get_latency(IntPtr s, out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    public static extern void pa_simple_free(IntPtr s);

    [DllImport(LibPulse, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pa_strerror(int error);

    public static string GetErrorString(int error)
    {
        try
        {
            IntPtr ptr = pa_strerror(error);
            if (ptr != IntPtr.Zero)
                return Marshal.PtrToStringUTF8(ptr) ?? $"PulseAudio error {error}";
        }
        catch { }
        return $"PulseAudio error {error}";
    }
}
