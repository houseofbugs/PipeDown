using System.Runtime.InteropServices;

namespace PipeDown.Dsp;

/// <summary>
/// Zero-GC native wrapper around our locally compiled Xiph RNNoise v0.2 library (rnnoise.dll) at 48 kHz.
/// Activated in Full Muzzle mode as the secondary neural post-filter.
/// </summary>
public sealed unsafe class RnNoiseAiFilter : IDisposable
{
    public const int FrameSize = 480; // 10 ms at 48,000 Hz
    private const float ScaleToPcm16 = 32768.0f;
    private const float ScaleFromPcm16 = 1.0f / 32768.0f;
    private const int RingCapacity = 4096;
    private const int RingMask = RingCapacity - 1;

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(IntPtr st);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern float rnnoise_process_frame(IntPtr st, float* outFrame, float* inFrame);

    private IntPtr _state;
    private readonly bool _isAvailable;

    private readonly float[] _inFrameBuf = new float[FrameSize];
    private readonly float[] _prevInFrameBuf = new float[FrameSize];
    private readonly float[] _prevInFrameBuf2 = new float[FrameSize];
    private readonly float[] _scaledIn = new float[FrameSize];
    private readonly float[] _scaledOut = new float[FrameSize];
    private int _inFill;

    private readonly float[] _outCleanRing = new float[RingCapacity];
    private readonly float[] _outDryRing = new float[RingCapacity];
    private int _ringRead;
    private int _ringWrite;
    private int _ringCount;

    public bool IsNativeLoaded => _isAvailable && _state != IntPtr.Zero;
    public float LastSpeechProbability { get; private set; }

    public RnNoiseAiFilter()
    {
        try
        {
            _state = rnnoise_create(IntPtr.Zero);
            _isAvailable = _state != IntPtr.Zero;
        }
        catch
        {
            _state = IntPtr.Zero;
            _isAvailable = false;
        }

        _ringWrite = FrameSize;
        _ringCount = FrameSize;
    }

    public void ResetStreamAlignment()
    {
        Array.Clear(_inFrameBuf, 0, _inFrameBuf.Length);
        Array.Clear(_prevInFrameBuf, 0, _prevInFrameBuf.Length);
        Array.Clear(_prevInFrameBuf2, 0, _prevInFrameBuf2.Length);
        Array.Clear(_outCleanRing, 0, _outCleanRing.Length);
        Array.Clear(_outDryRing, 0, _outDryRing.Length);
        _inFill = 0;
        _ringRead = 0;
        _ringWrite = FrameSize;
        _ringCount = FrameSize;
    }

    public void Process(ReadOnlySpan<float> input, Span<float> output, float aiStrength)
    {
        if (!IsNativeLoaded || aiStrength <= 0.01f)
        {
            input.CopyTo(output);
            return;
        }

        float wet = Math.Clamp(aiStrength, 0f, 1f);
        float dry = 1.0f - wet;

        for (int i = 0; i < input.Length; i++)
        {
            _inFrameBuf[_inFill++] = input[i];
            if (_inFill == FrameSize)
            {
                RunNeuralFrame();
                _inFill = 0;
            }
        }

        for (int i = 0; i < output.Length; i++)
        {
            if (_ringCount > 0)
            {
                float cleanSample = _outCleanRing[_ringRead];
                float drySample = _outDryRing[_ringRead];
                _ringRead = (_ringRead + 1) & RingMask;
                _ringCount--;
                output[i] = cleanSample * wet + drySample * dry;
            }
            else
            {
                output[i] = input[i];
            }
        }
    }

    private void RunNeuralFrame()
    {
        for (int n = 0; n < FrameSize; n++)
        {
            _scaledIn[n] = Math.Clamp(_inFrameBuf[n] * ScaleToPcm16, -32767f, 32767f);
        }

        fixed (float* pIn = _scaledIn)
        fixed (float* pOut = _scaledOut)
        {
            LastSpeechProbability = rnnoise_process_frame(_state, pOut, pIn);
        }

        for (int n = 0; n < FrameSize; n++)
        {
            if (_ringCount < RingCapacity - 1)
            {
                _outCleanRing[_ringWrite] = _scaledOut[n] * ScaleFromPcm16;
                // Delay dry reference by 2 frames (960 samples = 20 ms) to match rnnoise_process_frame analysis+synthesis overlap delay
                _outDryRing[_ringWrite] = _prevInFrameBuf2[n];
                _ringWrite = (_ringWrite + 1) & RingMask;
                _ringCount++;
            }
        }
        _prevInFrameBuf.AsSpan().CopyTo(_prevInFrameBuf2);
        _inFrameBuf.AsSpan().CopyTo(_prevInFrameBuf);
    }

    public void Dispose()
    {
        if (_state != IntPtr.Zero)
        {
            try { rnnoise_destroy(_state); } catch { }
            _state = IntPtr.Zero;
        }
    }
}
