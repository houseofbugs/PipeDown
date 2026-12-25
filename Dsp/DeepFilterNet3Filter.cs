using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PipeDown.Dsp;

/// <summary>
/// Zero-GC native 48 kHz DeepFilterNet3 wrapper (Rikorose/DeepFilterNet v0.5.6 libDF C-API, df.dll).
/// Runs full-bandwidth 48 kHz (24 kHz Nyquist) neural noise suppression in 10 ms (480-sample) hops
/// on normalized [-1.0, +1.0] IEEE float32 samples with ~0.3% total CPU load.
/// </summary>
public sealed unsafe class DeepFilterNet3Filter : IDisposable
{
    public const int SampleRate = 48000;
    public const int ExpectedFrameSize = 480;         // 10.0 ms @ 48,000 Hz
    public const int InternalAlgorithmicDelay = 1440; // 480 (STFT overlap) + 2*480 (lookahead) = 30.0 ms
    public const int RingPreSeedSamples = ExpectedFrameSize;
    public const int TotalStreamingLatencySamples48k = RingPreSeedSamples + InternalAlgorithmicDelay; // 1,920 samples (40 ms)

    private const int RingCapacity = 4096;
    private const int RingMask = RingCapacity - 1;

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr df_create(byte* pathUtf8, float attenLimDb);

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint df_get_frame_length(IntPtr st);

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern void df_set_atten_lim(IntPtr st, float limDb);

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern void df_set_post_filter_beta(IntPtr st, float beta);

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern float df_process_frame(IntPtr st, float* input, float* output);

    [DllImport("df", CallingConvention = CallingConvention.Cdecl)]
    private static extern void df_free(IntPtr st);

    private IntPtr _state;
    private readonly bool _isAvailable;
    private readonly int _frameSize = ExpectedFrameSize;
    private float _currentAttenLimDb = 26.0f;
    private float _currentPostFilterBeta;

    private readonly float[] _inFrameBuf = new float[ExpectedFrameSize];
    private readonly float[] _outFrameBuf = new float[ExpectedFrameSize];
    private readonly float[] _prevFramePreRoll = new float[ExpectedFrameSize];
    private int _inFill;
    private bool _isDfnSleeping;

    private readonly float[] _outCleanRing = new float[RingCapacity];
    private int _ringRead;
    private int _ringWrite;
    private int _ringCount;

    private readonly float[] _dryDelayRing = new float[RingCapacity];
    private int _dryWrite;

    public bool IsNativeLoaded => _isAvailable && _state != IntPtr.Zero;
    public int FrameSize => _frameSize;
    public float LastLocalSnrDb { get; private set; } = -15f;
    public string Diagnostics { get; private set; } = "Uninitialized";

    public DeepFilterNet3Filter(float attenLimDb = 26.0f)
    {
        try
        {
            string modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "DeepFilterNet3_onnx.tar.gz");
            if (!File.Exists(modelPath))
            {
                Diagnostics = $"Missing {modelPath}";
                _isAvailable = false;
            }
            else
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(modelPath + '\0');
                fixed (byte* pPath = utf8)
                {
                    _state = df_create(pPath, attenLimDb);
                }

                if (_state != IntPtr.Zero)
                {
                    int len = (int)df_get_frame_length(_state);
                    if (len == ExpectedFrameSize)
                    {
                        _frameSize = len;
                        _currentAttenLimDb = attenLimDb;
                        _currentPostFilterBeta = 0.0f;
                        df_set_post_filter_beta(_state, 0.0f);
                        _isAvailable = true;
                        Diagnostics = $"DeepFilterNet3 48 kHz Ready (hop={_frameSize}, atten={attenLimDb:F0} dB)";
                    }
                    else
                    {
                        df_free(_state);
                        _state = IntPtr.Zero;
                        Diagnostics = $"Unexpected DFN3 frame length {len} (expected {ExpectedFrameSize})";
                    }
                }
                else
                {
                    Diagnostics = "df_create returned null";
                }
            }
        }
        catch (Exception ex)
        {
            _state = IntPtr.Zero;
            _isAvailable = false;
            Diagnostics = $"DFN3 Init Error: {ex.Message}";
        }

        // Pre-seed 480 zeros so 256-sample host hops never underrun (_ringCount stays in [32, 480])
        _ringWrite = RingPreSeedSamples;
        _ringCount = RingPreSeedSamples;
    }

    public void SetAttenuationLimitDb(float limDb)
    {
        if (!IsNativeLoaded)
            return;
        float clamped = Math.Clamp(limDb, 6f, 100f);
        _currentAttenLimDb = clamped;
        try { df_set_atten_lim(_state, clamped); } catch { }
    }

    public void ConfigureDynamicProfile(float attenLimDb, float postFilterBeta)
    {
        if (!IsNativeLoaded)
            return;

        float lim = Math.Clamp(attenLimDb, 6f, 90f);
        if (MathF.Abs(lim - _currentAttenLimDb) > 0.25f)
        {
            _currentAttenLimDb = lim;
            try { df_set_atten_lim(_state, lim); } catch { }
        }

        float beta = Math.Clamp(postFilterBeta, 0f, 0.05f);
        if (MathF.Abs(beta - _currentPostFilterBeta) > 0.002f)
        {
            _currentPostFilterBeta = beta;
            try { df_set_post_filter_beta(_state, beta); } catch { }
        }
    }

    public void ResetStreamAlignment()
    {
        Array.Clear(_inFrameBuf, 0, _inFrameBuf.Length);
        Array.Clear(_outFrameBuf, 0, _outFrameBuf.Length);
        Array.Clear(_prevFramePreRoll, 0, _prevFramePreRoll.Length);
        _inFill = 0;
        _isDfnSleeping = false;
        Array.Clear(_outCleanRing, 0, _outCleanRing.Length);
        _ringRead = 0;
        _ringWrite = RingPreSeedSamples;
        _ringCount = RingPreSeedSamples;
        Array.Clear(_dryDelayRing, 0, _dryDelayRing.Length);
        _dryWrite = 0;
    }

    /// <summary>
    /// Processes 48 kHz normalized [-1, 1] mono samples through DeepFilterNet3.
    /// During Eco-Sleep, holds 0% CPU on quiet frames while monitoring 10 ms frame energy for instant pre-roll wake
    /// so the very first consonant on the 48 kHz solo path is never clipped while VoxLock collects its 48 ms step.
    /// </summary>
    public void Process(ReadOnlySpan<float> input48k, Span<float> output48k, float strength = 1.0f, bool ecoSleeping = false, bool whisperMode = false)
    {
        if (!IsNativeLoaded || strength <= 0.01f)
        {
            input48k.CopyTo(output48k);
            return;
        }

        float wet = Math.Clamp(strength, 0f, 1f);
        float dry = 1.0f - wet;

        for (int i = 0; i < input48k.Length; i++)
        {
            float s = Math.Clamp(input48k[i], -0.9995f, 0.9995f);

            // Delay dry path by total DFN3 streaming delay for coherent wet/dry blending
            _dryDelayRing[_dryWrite] = s;
            _dryWrite = (_dryWrite + 1) & RingMask;

            _inFrameBuf[_inFill++] = s;
            if (_inFill == _frameSize)
            {
                bool sleepThisFrame = false;
                if (ecoSleeping)
                {
                    float frameSq = SimdDsp.SumSquares(_inFrameBuf);
                    float frameDb = 10f * MathF.Log10(frameSq / _frameSize + 1e-12f);
                    float wakeThreshDb = whisperMode ? -58.5f : -53.0f;
                    sleepThisFrame = frameDb < wakeThreshDb;
                }

                if (sleepThisFrame)
                {
                    _isDfnSleeping = true;
                    _inFrameBuf.AsSpan().CopyTo(_prevFramePreRoll);
                    Array.Clear(_outFrameBuf, 0, _frameSize);
                    LastLocalSnrDb = -15f;
                }
                else
                {
                    if (_isDfnSleeping)
                    {
                        // Re-prime 10 ms preceding frame into libDF STFT overlap without shifting ring latency
                        fixed (float* pPre = _prevFramePreRoll)
                        fixed (float* pDiscard = _outFrameBuf)
                        {
                            _ = df_process_frame(_state, pPre, pDiscard);
                        }
                        _isDfnSleeping = false;
                    }

                    fixed (float* pIn = _inFrameBuf)
                    fixed (float* pOut = _outFrameBuf)
                    {
                        LastLocalSnrDb = df_process_frame(_state, pIn, pOut);
                    }
                    _inFrameBuf.AsSpan().CopyTo(_prevFramePreRoll);
                }

                for (int n = 0; n < _frameSize; n++)
                {
                    if (_ringCount < RingCapacity - 1)
                    {
                        _outCleanRing[_ringWrite] = _outFrameBuf[n];
                        _ringWrite = (_ringWrite + 1) & RingMask;
                        _ringCount++;
                    }
                }

                _inFill = 0;
            }
        }

        for (int i = 0; i < output48k.Length; i++)
        {
            if (_ringCount > 0)
            {
                float clean = _outCleanRing[_ringRead];
                _ringRead = (_ringRead + 1) & RingMask;
                _ringCount--;

                if (dry <= 0.001f)
                {
                    output48k[i] = clean;
                }
                else
                {
                    int dryIdx = (_dryWrite - TotalStreamingLatencySamples48k - (output48k.Length - 1 - i)) & RingMask;
                    output48k[i] = clean * wet + _dryDelayRing[dryIdx] * dry;
                }
            }
            else
            {
                output48k[i] = 0f;
            }
        }
    }

    public void Dispose()
    {
        if (_state != IntPtr.Zero)
        {
            try { df_free(_state); } catch { }
            _state = IntPtr.Zero;
        }
    }
}
