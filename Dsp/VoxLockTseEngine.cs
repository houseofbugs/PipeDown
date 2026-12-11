using System.Diagnostics;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace PipeDown.Dsp;

/// <summary>
/// Serializable neural voiceprint produced by VoxLock v2 enroll.onnx (TSE-BSRNN cross-attention tensors).
/// </summary>
public sealed class NeuralVoiceEnrollment
{
    public bool IsEnrolled { get; set; }
    public DateTime EnrolledAt { get; set; }
    public int PhraseCount { get; set; }

    public int[] EnrollNShape { get; set; } = [];
    public float[] EnrollNData { get; set; } = [];

    public int[] KShape { get; set; } = [];
    public float[] KData { get; set; } = [];

    public int[] VShape { get; set; } = [];
    public float[] VData { get; set; } = [];

    // 2 seconds of enrolled 16 kHz voice used to warm-start the 6-layer BSRNN LSTM state on load
    public float[] WarmupVoice16k { get; set; } = [];

    public NeuralVoiceEnrollment Clone() => new()
    {
        IsEnrolled = IsEnrolled,
        EnrolledAt = EnrolledAt,
        PhraseCount = PhraseCount,
        EnrollNShape = (int[])EnrollNShape.Clone(),
        EnrollNData = (float[])EnrollNData.Clone(),
        KShape = (int[])KShape.Clone(),
        KData = (float[])KData.Clone(),
        VShape = (int[])VShape.Clone(),
        VData = (float[])VData.Clone(),
        WarmupVoice16k = (float[])WarmupVoice16k.Clone()
    };
}

/// <summary>
/// Real-time streaming Target-Speaker Extraction engine powered by upstream VoxLock v2 INT8
/// (Models/enroll.onnx + Models/chunk_int8.onnx — mixed INT8 LSTMs with FP32 STFT mask ops,
/// 27M 128x6 BSRNN, HOP=128 [8 ms stride], 0.12 leaked words/min) executing on ONNX Runtime CPU EP
/// (native MLAS AVX2 / AVX-VNNI kernels, zero GPU overhead).
/// Uses an AVX2/FMA-vectorized 91-tap Kaiser-windowed sinc polyphase resampler (48 kHz &lt;-&gt; 16 kHz,
/// &gt;70 dB stopband rejection above 8 kHz Nyquist) with double-mirrored circular ring buffers and zero high-band bleed.
/// </summary>
public sealed class VoxLockTseEngine : IDisposable
{
    public const int ModelSampleRate = 16000;
    public const int HostSampleRate = 48000;
    public const int Nfft = 512;
    public const int Hop16k = 128;                          // 8 ms STFT stride at 16 kHz (VoxLock v2 full resolution)
    public const int FramesPerInference = 6;                // 6 frames (48 ms) per step -> optimal AVX2/VNNI RTF
    public const int Step16k = Hop16k * FramesPerInference; // 768 samples = 48 ms at 16 kHz
    public const int Overlap16k = Nfft - Hop16k;            // 384 samples = 24 ms algorithmic overlap
    public const int WavInputLen16k = Overlap16k + Step16k; // 1,152 samples -> exact K=6 output frames
    public const int Step48k = Step16k * 3;                 // 2,304 samples = 48 ms at 48 kHz (exact 9x256 hops)
    public const int Hop48k = Hop16k * 3;                   // 384 samples at 48 kHz
    public const int PhraseSamples16k = 3 * ModelSampleRate; // 48,000 samples = 3.0 s
    public const int EcoIdleSleepSteps = 208;               // 208 * 48 ms = 9.98 s silence -> 0% CPU Eco Sleep
    private const float NetworkScaleGain = -0.5f;            // Verified in voxlock/core.py: GAIN = -0.5

    // 91-tap Kaiser-windowed sinc FIR (fc = 6,850 Hz @ 48 kHz, beta = 6.5)
    // Group delay = (91 - 1) / 2 = 45 samples @ 48 kHz (exact integer 15 samples @ 16 kHz)
    public const int FirTaps = 91;
    public const int FirGroupDelay48k = (FirTaps - 1) / 2; // 45 samples
    private const int DownRingCap = 96;                     // Multiple of 8 for Vector256<float> AVX2/FMA
    private const int UpRingCap = 32;                       // 31 polyphase taps padded to 32 (4x Vector256<float>)

    // Total steady-state streaming latency of Process48k (samples @ 48 kHz):
    // 2,304 (ring pre-seed) + 45 (decimator) + 1,152 (384*3 STFT overlap) + 45 (interpolator) = 3,546 samples
    public const int TotalStreamingLatencySamples48k = Step48k + FirGroupDelay48k + Overlap16k * 3 + FirGroupDelay48k;

    private readonly object _streamLock = new();
    private InferenceSession? _enrollSession;
    private InferenceSession? _chunkSession;
    private int[] _lstmStateShape = [6, 32, 256];
    private int _lstmStateLen = 6 * 32 * 256;
    private string _activeProvider = "Uninitialized";

    private readonly float[] _win2 = new float[Nfft];

    // Contiguous AVX2-aligned Kaiser FIR tables & double-mirrored circular ring buffers (zero sample shifting)
    private readonly float[] _firCoeffsPadded96 = new float[DownRingCap];
    private readonly float[] _upPhaseCoeffs0 = new float[UpRingCap];
    private readonly float[] _upPhaseCoeffs1 = new float[UpRingCap];
    private readonly float[] _upPhaseCoeffs2 = new float[UpRingCap];

    private readonly float[] _downRing = new float[DownRingCap * 2];
    private int _downCursor;
    private int _downPhase;

    // Separate decimation ring for bypass/enrollment CAM++ feed so streaming phase is never disturbed
    private readonly float[] _camBypassDownRing = new float[DownRingCap * 2];
    private int _camBypassCursor;
    private int _camBypassPhase;

    private readonly float[] _upRing16k = new float[UpRingCap * 2];
    private int _upCursor;

    private float _smoothedPresenceRatio;

    private DenseTensor<float>? _enrollNTensor;
    private DenseTensor<float>? _kTensor;
    private DenseTensor<float>? _vTensor;
    private NamedOnnxValue? _enrollNValue;
    private NamedOnnxValue? _kValue;
    private NamedOnnxValue? _vValue;
    private readonly List<NamedOnnxValue> _stepInputs = new(6);
    private float[] _hState = [];
    private float[] _cState = [];

    private readonly float[] _stftHistory16k = new float[WavInputLen16k];
    private readonly float[] _olaBuf16k = new float[Nfft + Step16k];
    private readonly float[] _envBuf16k = new float[Nfft + Step16k];
    private readonly float[] _frameScratch = new float[Nfft];
    private bool _hasEnrollment;

    private readonly float[] _in16kStage = new float[Step16k];
    private readonly float[] _prevStep16kPreRoll = new float[Step16k];
    private int _in16kFill;
    private int _silentSteps16k;

    private readonly float[] _out48kRing = new float[HostSampleRate];
    private int _outRead;
    private int _outWrite;
    private int _outCount;

    public bool IsModelLoaded => _enrollSession != null && _chunkSession != null;
    public bool IsEnrolled => _hasEnrollment;
    public float LastTargetSpeechRatio => _smoothedPresenceRatio;
    public string ActiveProvider => _activeProvider;
    public string ModelDiagnostics { get; private set; } = "";
    public float LastStepInferenceMs { get; private set; }
    public float AvgStepInferenceMs { get; private set; }
    public bool IsEcoSleeping { get; private set; }
    public ReadOnlySpan<float> FirCoefficients => _firCoeffsPadded96.AsSpan(0, FirTaps);

    public VoxLockTseEngine()
    {
        for (int n = 0; n < Nfft; n++)
        {
            float w = 0.5f - 0.5f * MathF.Cos(2.0f * MathF.PI * n / Nfft);
            _win2[n] = w * w;
        }

        InitPolyphaseFir();

        // Pre-seed 48k output ring with 1 step (2,304 zeros = 48 ms) so 256-sample hops never underrun
        _outWrite = Step48k;
        _outCount = Step48k;

        ReloadSessions(currentEnrollment: null);
    }

    public void ReloadSessions(NeuralVoiceEnrollment? currentEnrollment = null)
    {
        lock (_streamLock)
        {
            _hasEnrollment = false;
            _enrollNValue = null;
            _kValue = null;
            _vValue = null;
            LastStepInferenceMs = 0f;
            AvgStepInferenceMs = 0f;
            _enrollSession?.Dispose();
            _chunkSession?.Dispose();
            _enrollSession = null;
            _chunkSession = null;

            string modelsDir = Path.Combine(AppContext.BaseDirectory, "Models");
            string enrollPath = Path.Combine(modelsDir, "enroll.onnx");
            string chunkPath = Path.Combine(modelsDir, "chunk_int8.onnx");

            if (!File.Exists(enrollPath) || !File.Exists(chunkPath))
            {
                ModelDiagnostics = $"Missing VoxLock v2 INT8 models in {modelsDir}";
                _activeProvider = "Missing";
                return;
            }

            try
            {
                using var soEnroll = CreateSessionOptions(lockChunkDims: false, out _);
                using var soChunk = CreateSessionOptions(lockChunkDims: true, out string cpuLabel);
                _enrollSession = new InferenceSession(enrollPath, soEnroll);
                _chunkSession = new InferenceSession(chunkPath, soChunk);
                _activeProvider = cpuLabel;
            }
            catch (Exception ex)
            {
                ModelDiagnostics = $"ORT Init Error: {ex.Message}";
                _activeProvider = "Error";
                return;
            }

            var hMeta = _chunkSession.InputMetadata["h"];
            _lstmStateShape = hMeta.Dimensions.Select(d => d <= 0 ? 1 : d).ToArray();
            _lstmStateLen = 1;
            foreach (int d in _lstmStateShape)
                _lstmStateLen *= d;

            _hState = new float[_lstmStateLen];
            _cState = new float[_lstmStateLen];

            ModelDiagnostics = $"VoxLock v2 INT8 (27M 128x6) | {_activeProvider} | hop=128 (8ms) | 91-tap Kaiser | h=[{string.Join(",", _lstmStateShape)}]";

            if (currentEnrollment is { IsEnrolled: true })
            {
                ApplyEnrollmentLocked(currentEnrollment);
            }
        }
    }

    private static SessionOptions CreateSessionOptions(bool lockChunkDims, out string providerLabel)
    {
        var so = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
            InterOpNumThreads = 1
        };

        // Idle worker threads sleep immediately on OS futex between 48 ms chunks (zero busy-spin)
        so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");

        if (lockChunkDims)
        {
            so.AddFreeDimensionOverrideByName("S", WavInputLen16k);
            so.AddFreeDimensionOverrideByName("K", FramesPerInference);
        }

        providerLabel = $"CPU ({SimdDsp.SimdCapabilityLabel} · INT8)";
        return so;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double half = 0.5 * x;
        for (int k = 1; k <= 25; k++)
        {
            term *= (half * half) / (k * k);
            sum += term;
        }
        return sum;
    }

    private void InitPolyphaseFir()
    {
        Array.Clear(_firCoeffsPadded96);
        Array.Clear(_upPhaseCoeffs0);
        Array.Clear(_upPhaseCoeffs1);
        Array.Clear(_upPhaseCoeffs2);

        const int mid = FirGroupDelay48k; // 45
        const double fc = 6850.0 / HostSampleRate;
        const double beta = 6.5;
        double denom = BesselI0(beta);

        double sum = 0.0;
        Span<double> tmp = stackalloc double[FirTaps];
        for (int i = 0; i < FirTaps; i++)
        {
            int m = i - mid;
            double sinc = m == 0 ? 2.0 * fc : Math.Sin(2.0 * Math.PI * fc * m) / (Math.PI * m);
            double r = (double)m / mid;
            double win = BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / denom;
            tmp[i] = sinc * win;
            sum += tmp[i];
        }

        for (int i = 0; i < FirTaps; i++)
            _firCoeffsPadded96[i] = (float)(tmp[i] / sum);

        // Pre-transpose 3x polyphase interpolation branches (with 3.0x zero-stuffing gain baked in)
        for (int histIdx = 0; histIdx < UpRingCap; histIdx++)
        {
            int t0 = histIdx * 3;
            int t1 = t0 + 1;
            int t2 = t0 + 2;
            _upPhaseCoeffs0[histIdx] = t0 < FirTaps ? _firCoeffsPadded96[t0] * 3.0f : 0f;
            _upPhaseCoeffs1[histIdx] = t1 < FirTaps ? _firCoeffsPadded96[t1] * 3.0f : 0f;
            _upPhaseCoeffs2[histIdx] = t2 < FirTaps ? _firCoeffsPadded96[t2] * 3.0f : 0f;
        }
    }

    public float[] Downsample48kTo16k(ReadOnlySpan<float> audio48k)
    {
        int len16k = audio48k.Length / 3;
        float[] pcm16k = new float[len16k];
        Span<float> tmpRing = stackalloc float[DownRingCap * 2];
        tmpRing.Clear();
        int cursor = 0;

        for (int i = 0; i < len16k; i++)
        {
            int baseIdx = i * 3;
            for (int r = 0; r < 3; r++)
            {
                cursor = cursor == 0 ? DownRingCap - 1 : cursor - 1;
                float s = audio48k[baseIdx + r];
                tmpRing[cursor] = s;
                tmpRing[cursor + DownRingCap] = s;
            }
            pcm16k[i] = SimdDsp.DotProduct(tmpRing.Slice(cursor, DownRingCap), _firCoeffsPadded96);
        }

        return pcm16k;
    }

    /// <summary>
    /// Enrolls your target voice from a 16 kHz mono recording into VoxLock v2 cross-attention tensors.
    /// Compacts voiced active speech frames across the recording and builds a Dynamic Vocal Range Mosaic.
    /// </summary>
    public (bool Success, string Message, NeuralVoiceEnrollment Enrollment) CreateEnrollmentFrom16kAudio(ReadOnlySpan<float> pcm16k)
    {
        var empty = new NeuralVoiceEnrollment();
        if (!IsModelLoaded || _enrollSession == null)
            return (false, "Voice filtering files are missing — please reinstall PipeDown.", empty);

        if (pcm16k.Length < PhraseSamples16k)
            return (false, "That recording was a little too short. Please talk for at least a few seconds.", empty);

        float peak = 0f;
        for (int i = 0; i < pcm16k.Length; i++)
        {
            float a = MathF.Abs(pcm16k[i]);
            if (a > peak) peak = a;
        }
        float sumSq = SimdDsp.SumSquares(pcm16k);
        float rms = MathF.Sqrt(sumSq / pcm16k.Length);
        float rmsDb = 20f * MathF.Log10(rms + 1e-7f);
        if (rmsDb < -48f || peak < 0.01f)
        {
            return (false, "Your voice was too quiet to hear clearly. Check that your mic isn't muted and speak in your normal voice.", empty);
        }

        float[] norm16k = pcm16k.ToArray();
        float gain = Math.Clamp(0.158f / Math.Max(rms, 1e-5f), 0.5f, 12.0f);
        if (peak * gain > 0.85f) gain = 0.85f / peak;
        for (int i = 0; i < norm16k.Length; i++)
            norm16k[i] *= gain;

        float[] voicedCompact = CompactVoicedFrames16k(norm16k);
        if (voicedCompact.Length < PhraseSamples16k)
            voicedCompact = norm16k;

        List<float[]> phrases = ExtractActive3SecPhrases(voicedCompact, maxPhrases: Math.Clamp(voicedCompact.Length / PhraseSamples16k, 1, 3));
        float[]? mosaic = BuildDynamicVocalRangeMosaic16k(voicedCompact);
        if (mosaic != null)
        {
            phrases.Insert(0, mosaic);
            if (phrases.Count > 3)
                phrases.RemoveAt(phrases.Count - 1);
        }

        float[]? primaryEnrN = null;
        int[] enrShape = [];
        float[]? primaryK = null;
        int[] kShape = [];
        float[]? primaryV = null;
        int[] vShape = [];
        int accumulatedPhrases = 0;

        lock (_streamLock)
        {
            for (int p = 0; p < phrases.Count; p++)
            {
                var inputTensor = new DenseTensor<float>(phrases[p], [1, PhraseSamples16k]);
                var inputs = new List<NamedOnnxValue>(1) { NamedOnnxValue.CreateFromTensor("enroll", inputTensor) };
                using var results = _enrollSession.Run(inputs);

                var tEnr = results.First(r => r.Name == "enroll_n").AsTensor<float>();
                var tK = results.First(r => r.Name == "k").AsTensor<float>();
                var tV = results.First(r => r.Name == "v").AsTensor<float>();

                if (p == 0)
                {
                    primaryEnrN = tEnr.ToArray();
                    enrShape = tEnr.Dimensions.ToArray();
                    primaryK = tK.ToArray();
                    kShape = tK.Dimensions.ToArray();
                    primaryV = tV.ToArray();
                    vShape = tV.Dimensions.ToArray();
                    accumulatedPhrases = 1;
                }
                else if (primaryEnrN != null)
                {
                    float[] curEnr = tEnr.ToArray();
                    if (curEnr.Length == primaryEnrN.Length)
                    {
                        for (int i = 0; i < primaryEnrN.Length; i++)
                            primaryEnrN[i] += curEnr[i];
                        accumulatedPhrases++;
                    }
                }
            }
        }

        if (primaryEnrN == null || primaryK == null || primaryV == null)
            return (false, "Couldn't save that voice sample — please try recording once more.", empty);

        if (accumulatedPhrases > 1)
        {
            float invCount = 1.0f / accumulatedPhrases;
            for (int i = 0; i < primaryEnrN.Length; i++)
                primaryEnrN[i] *= invCount;
        }

        int warmupLen = Math.Min(2 * ModelSampleRate, phrases[0].Length);
        float[] warmupClip = new float[warmupLen];
        Array.Copy(phrases[0], 0, warmupClip, 0, warmupLen);

        var enrollment = new NeuralVoiceEnrollment
        {
            IsEnrolled = true,
            EnrolledAt = DateTime.Now,
            PhraseCount = phrases.Count,
            EnrollNShape = enrShape,
            EnrollNData = primaryEnrN,
            KShape = kShape,
            KData = primaryK,
            VShape = vShape,
            VData = primaryV,
            WarmupVoice16k = warmupClip
        };

        ApplyEnrollment(enrollment);
        return (true, "Your voice is saved!", enrollment);
    }

    public void ApplyEnrollment(NeuralVoiceEnrollment? enrollment)
    {
        lock (_streamLock)
        {
            ApplyEnrollmentLocked(enrollment);
        }
    }

    private void ApplyEnrollmentLocked(NeuralVoiceEnrollment? enrollment)
    {
        if (enrollment == null || !enrollment.IsEnrolled || !IsModelLoaded ||
            enrollment.EnrollNData.Length == 0 || enrollment.KData.Length == 0 || enrollment.VData.Length == 0)
        {
            _hasEnrollment = false;
            _silentSteps16k = 0;
            IsEcoSleeping = false;
            _enrollNTensor = null;
            _kTensor = null;
            _vTensor = null;
            _enrollNValue = null;
            _kValue = null;
            _vValue = null;
            return;
        }

        if (_chunkSession != null)
        {
            var expectedK = _chunkSession.InputMetadata["k"].Dimensions;
            if (enrollment.KShape.Length != expectedK.Length || enrollment.KShape[2] != expectedK[2])
            {
                _hasEnrollment = false;
                return;
            }
        }

        _enrollNTensor = new DenseTensor<float>((float[])enrollment.EnrollNData.Clone(), enrollment.EnrollNShape);
        _kTensor = new DenseTensor<float>((float[])enrollment.KData.Clone(), enrollment.KShape);
        _vTensor = new DenseTensor<float>((float[])enrollment.VData.Clone(), enrollment.VShape);
        _enrollNValue = NamedOnnxValue.CreateFromTensor("enroll_n", _enrollNTensor);
        _kValue = NamedOnnxValue.CreateFromTensor("k", _kTensor);
        _vValue = NamedOnnxValue.CreateFromTensor("v", _vTensor);

        Array.Clear(_hState, 0, _hState.Length);
        Array.Clear(_cState, 0, _cState.Length);
        ResetOverlapAddBuffers();
        _hasEnrollment = true;

        WarmStartLstmLocked(enrollment.WarmupVoice16k);
        ResetOverlapAddBuffers();
        AvgStepInferenceMs = 0f;
        LastStepInferenceMs = 0f;
    }

    private void ResetOverlapAddBuffers()
    {
        Array.Clear(_stftHistory16k, 0, _stftHistory16k.Length);
        Array.Clear(_olaBuf16k, 0, _olaBuf16k.Length);
        Array.Clear(_envBuf16k, 0, _envBuf16k.Length);

        // Pre-seed WOLA denominator with the 3 prior overlapping Hop=128 Hann^2 tails
        for (int prev = 1; prev <= 3; prev++)
        {
            int srcOff = prev * Hop16k;
            int len = Nfft - srcOff;
            for (int n = 0; n < len; n++)
            {
                _envBuf16k[n] += _win2[srcOff + n];
            }
        }
    }

    private void WarmStartLstmLocked(float[] warmupVoice16k)
    {
        if (_chunkSession == null || _enrollNTensor == null || _kTensor == null || _vTensor == null)
            return;

        ResetOverlapAddBuffers();
        Span<float> step = stackalloc float[Step16k];
        Span<float> discard = stackalloc float[Step16k];

        // 8 steps (384 ms) quiet ambient floor
        step.Clear();
        for (int i = 0; i < 8; i++)
            RunStep16kLocked(step, discard);

        // Enrolled target voice steps
        if (warmupVoice16k is { Length: >= Step16k })
        {
            int steps = warmupVoice16k.Length / Step16k;
            for (int i = 0; i < steps; i++)
                RunStep16kLocked(warmupVoice16k.AsSpan(i * Step16k, Step16k), discard);
        }

        // 5 steps (240 ms) trailing silence so 6-layer BSRNN LSTM settles cleanly
        step.Clear();
        for (int i = 0; i < 5; i++)
            RunStep16kLocked(step, discard);
    }

    private static float[]? BuildDynamicVocalRangeMosaic16k(float[] voicedCompact)
    {
        const int segLen = ModelSampleRate; // 1.0 s = 16,000 samples
        const int fadeLen = 160;            // 10 ms crossfade
        if (voicedCompact.Length < segLen * 4)
            return null;

        int numSegs = voicedCompact.Length / segLen;
        var ranked = new List<(int Index, float Rms)>(numSegs);
        for (int s = 0; s < numSegs; s++)
        {
            float sq = SimdDsp.SumSquares(voicedCompact.AsSpan(s * segLen, segLen));
            ranked.Add((s, MathF.Sqrt(sq / segLen)));
        }

        ranked.Sort((a, b) => a.Rms.CompareTo(b.Rms));
        int idxLoud = ranked[^1].Index;
        int idxMid = ranked[ranked.Count / 2].Index;
        int idxSoft = ranked[Math.Max(0, ranked.Count / 4)].Index;

        if (idxLoud == idxMid || idxMid == idxSoft || idxLoud == idxSoft)
            return null;

        int[] chosen = [idxLoud, idxMid, idxSoft];
        float[] mosaic = new float[PhraseSamples16k];
        for (int c = 0; c < 3; c++)
        {
            Array.Copy(voicedCompact, chosen[c] * segLen, mosaic, c * segLen, segLen);
        }

        for (int seam = 1; seam <= 2; seam++)
        {
            int seamPos = seam * segLen;
            int prevSegEnd = (chosen[seam - 1] + 1) * segLen;
            int nextSegStart = chosen[seam] * segLen;
            for (int k = 0; k < fadeLen; k++)
            {
                float alpha = 0.5f * (1.0f - MathF.Cos(MathF.PI * (k + 1) / (fadeLen + 1)));
                int prevTailIdx = Math.Clamp(prevSegEnd - fadeLen + k, 0, voicedCompact.Length - 1);
                int nextHeadIdx = Math.Clamp(nextSegStart + k, 0, voicedCompact.Length - 1);
                mosaic[seamPos - fadeLen / 2 + k] = voicedCompact[prevTailIdx] * (1.0f - alpha) + voicedCompact[nextHeadIdx] * alpha;
            }
        }

        return mosaic;
    }

    /// <summary>
    /// Processes 48 kHz mono samples through AVX2/FMA 91-tap Kaiser polyphase decimation,
    /// streaming VoxLock v2 INT8 target-speaker extraction, and 91-tap Kaiser polyphase upsampling.
    /// Zero raw high-band bypass — 48 kHz studio crispness is supplied cleanly by the aligned DeepFilterNet3 hybrid path.
    /// </summary>
    public void Process48k(
        ReadOnlySpan<float> input48k,
        Span<float> output48k,
        float isolationStrength,
        bool hardMaxMode,
        CamPlusPlusEncoder? camEncoder,
        bool ecoIdleEnabled = true,
        bool whisperMode = false)
    {
        if (!IsModelLoaded || !_hasEnrollment || isolationStrength <= 0.01f)
        {
            IsEcoSleeping = false;
            _silentSteps16k = 0;
            if (camEncoder != null)
            {
                FeedCamOnlyDecimation(input48k, camEncoder);
            }
            input48k.CopyTo(output48k);
            _smoothedPresenceRatio = 1.0f;
            return;
        }

        float wet = Math.Clamp(isolationStrength, 0f, 1f);
        float dry = 1.0f - wet;

        for (int i = 0; i < input48k.Length; i++)
        {
            float x = input48k[i];

            // Double-mirrored circular ring write (O(1), contiguous AVX2/FMA load)
            _downCursor = _downCursor == 0 ? DownRingCap - 1 : _downCursor - 1;
            _downRing[_downCursor] = x;
            _downRing[_downCursor + DownRingCap] = x;

            _downPhase++;
            if (_downPhase == 3)
            {
                _downPhase = 0;
                float dec = SimdDsp.DotProduct(_downRing.AsSpan(_downCursor, DownRingCap), _firCoeffsPadded96);
                _in16kStage[_in16kFill++] = dec;
                if (_in16kFill == Step16k)
                {
                    camEncoder?.PushLive16kSamples(_in16kStage);
                    ProcessFull16kStepAndUpsample(wet, dry, hardMaxMode, ecoIdleEnabled, whisperMode);
                    _in16kFill = 0;
                }
            }
        }

        for (int i = 0; i < output48k.Length; i++)
        {
            if (_outCount > 0)
            {
                output48k[i] = _out48kRing[_outRead];
                _outRead++;
                if (_outRead == _out48kRing.Length)
                    _outRead = 0;
                _outCount--;
            }
            else
            {
                output48k[i] = 0f;
            }
        }
    }

    /// <summary>
    /// Resets multirate framing rings and WOLA buffers back to exact initial phase (_downPhase = 0, _in16kFill = 0,
    /// _outCount = Step48k) without wiping warm-started BSRNN LSTM states, keeping hybrid crossfades sample-accurate.
    /// </summary>
    public void ResetStreamAlignment()
    {
        lock (_streamLock)
        {
            Array.Clear(_downRing, 0, _downRing.Length);
            _downCursor = 0;
            _downPhase = 0;
            Array.Clear(_upRing16k, 0, _upRing16k.Length);
            _upCursor = 0;
            Array.Clear(_in16kStage, 0, _in16kStage.Length);
            Array.Clear(_prevStep16kPreRoll, 0, _prevStep16kPreRoll.Length);
            _in16kFill = 0;
            _silentSteps16k = 0;
            IsEcoSleeping = false;
            Array.Clear(_out48kRing, 0, _out48kRing.Length);
            _outRead = 0;
            _outWrite = Step48k;
            _outCount = Step48k;
            ResetOverlapAddBuffers();
        }
    }

    private void FeedCamOnlyDecimation(ReadOnlySpan<float> input48k, CamPlusPlusEncoder camEncoder)
    {
        Span<float> dec16 = stackalloc float[input48k.Length / 3 + 2];
        int count = 0;
        for (int i = 0; i < input48k.Length; i++)
        {
            float x = input48k[i];
            _camBypassCursor = _camBypassCursor == 0 ? DownRingCap - 1 : _camBypassCursor - 1;
            _camBypassDownRing[_camBypassCursor] = x;
            _camBypassDownRing[_camBypassCursor + DownRingCap] = x;

            _camBypassPhase++;
            if (_camBypassPhase == 3)
            {
                _camBypassPhase = 0;
                dec16[count++] = SimdDsp.DotProduct(_camBypassDownRing.AsSpan(_camBypassCursor, DownRingCap), _firCoeffsPadded96);
            }
        }
        if (count > 0)
            camEncoder.PushLive16kSamples(dec16.Slice(0, count));
    }

    private void ProcessFull16kStepAndUpsample(
        float wet,
        float dry,
        bool hardMaxMode,
        bool ecoIdleEnabled,
        bool whisperMode)
    {
        if (ecoIdleEnabled)
        {
            float stepSq = SimdDsp.SumSquares(_in16kStage);
            float stepDb = 10f * MathF.Log10(stepSq / Step16k + 1e-12f);
            float wakeThreshDb = whisperMode ? -58.5f : -53.0f;

            if (stepDb < wakeThreshDb - 1.5f)
            {
                _silentSteps16k++;
                if (_silentSteps16k >= EcoIdleSleepSteps)
                {
                    IsEcoSleeping = true;
                    _in16kStage.AsSpan().CopyTo(_prevStep16kPreRoll);
                    _smoothedPresenceRatio *= 0.75f;
                    Array.Clear(_upRing16k, 0, _upRing16k.Length);

                    for (int s = 0; s < Step48k; s++)
                    {
                        if (_outCount < _out48kRing.Length - 1)
                        {
                            _out48kRing[_outWrite] = 0f;
                            _outWrite++;
                            if (_outWrite == _out48kRing.Length)
                                _outWrite = 0;
                            _outCount++;
                        }
                    }
                    return;
                }
            }
            else if (stepDb >= wakeThreshDb)
            {
                if (IsEcoSleeping)
                {
                    // Seamless 48 ms pre-roll wake: re-prime STFT overlap & 6-layer BSRNN LSTM from preceding step
                    Span<float> preRollDiscard = stackalloc float[Step16k];
                    lock (_streamLock)
                    {
                        if (_hasEnrollment)
                            RunStep16kLocked(_prevStep16kPreRoll, preRollDiscard);
                    }
                    IsEcoSleeping = false;
                }
                _silentSteps16k = 0;
            }
        }
        else
        {
            IsEcoSleeping = false;
            _silentSteps16k = 0;
        }

        Span<float> out16k = stackalloc float[Step16k];

        lock (_streamLock)
        {
            if (_hasEnrollment)
                RunStep16kLocked(_in16kStage, out16k);
            else
                _in16kStage.AsSpan().CopyTo(out16k);
        }

        _in16kStage.AsSpan().CopyTo(_prevStep16kPreRoll);

        float outSq = SimdDsp.SumSquares(out16k) + 1e-9f;

        // Verified against upstream voxlock/core.py: emitted _olaBuf16k[0..767] aligns exactly with _stftHistory16k[0..767] (offset 0!)
        const int alignOffset16k = 0;
        float alignedInSq = SimdDsp.SumSquares(_stftHistory16k.AsSpan(alignOffset16k, Step16k)) + 1e-9f;

        float energyRatio = Math.Clamp(MathF.Sqrt(outSq / alignedInSq), 0f, 1.2f);
        _smoothedPresenceRatio = 0.55f * _smoothedPresenceRatio + 0.45f * Math.Min(1f, energyRatio);

        float effectiveWet, effectiveDry;
        if (hardMaxMode)
        {
            effectiveWet = wet;
            effectiveDry = dry;
        }
        else
        {
            float naturalVoiceRelief = Math.Clamp((_smoothedPresenceRatio - 0.56f) / 0.36f, 0f, 1f) * 0.08f;
            effectiveWet = Math.Clamp(wet - naturalVoiceRelief * wet, 0f, 1.0f);
            effectiveDry = 1.0f - effectiveWet;
        }

        for (int i = 0; i < Step16k; i++)
        {
            float alignedDry16k = _stftHistory16k[alignOffset16k + i];
            float blended16k = out16k[i] * effectiveWet + alignedDry16k * effectiveDry;

            // Double-mirrored circular ring write for 3x polyphase upsampler (O(1))
            _upCursor = _upCursor == 0 ? UpRingCap - 1 : _upCursor - 1;
            _upRing16k[_upCursor] = blended16k;
            _upRing16k[_upCursor + UpRingCap] = blended16k;

            ReadOnlySpan<float> hist = _upRing16k.AsSpan(_upCursor, UpRingCap);
            float y0 = SimdDsp.DotProduct(hist, _upPhaseCoeffs0);
            float y1 = SimdDsp.DotProduct(hist, _upPhaseCoeffs1);
            float y2 = SimdDsp.DotProduct(hist, _upPhaseCoeffs2);

            PushOut48kSample(y0);
            PushOut48kSample(y1);
            PushOut48kSample(y2);
        }
    }

    private void PushOut48kSample(float sample)
    {
        if (_outCount < _out48kRing.Length - 1)
        {
            _out48kRing[_outWrite] = sample;
            _outWrite++;
            if (_outWrite == _out48kRing.Length)
                _outWrite = 0;
            _outCount++;
        }
    }

    private void RunStep16kLocked(ReadOnlySpan<float> newStep16k, Span<float> isolatedStep16k)
    {
        if (_chunkSession == null || _enrollNValue == null || _kValue == null || _vValue == null)
        {
            newStep16k.CopyTo(isolatedStep16k);
            return;
        }

        // Shift last Overlap16k (384) samples to index 0, append Step16k (768) new samples = 1,152 samples
        Array.Copy(_stftHistory16k, Step16k, _stftHistory16k, 0, Overlap16k);
        newStep16k.CopyTo(_stftHistory16k.AsSpan(Overlap16k, Step16k));

        var wavTensor = new DenseTensor<float>(_stftHistory16k, [1, WavInputLen16k]);
        var hTensor = new DenseTensor<float>(_hState, _lstmStateShape);
        var cTensor = new DenseTensor<float>(_cState, _lstmStateShape);

        _stepInputs.Clear();
        _stepInputs.Add(NamedOnnxValue.CreateFromTensor("wav", wavTensor));
        _stepInputs.Add(_enrollNValue);
        _stepInputs.Add(_kValue);
        _stepInputs.Add(_vValue);
        _stepInputs.Add(NamedOnnxValue.CreateFromTensor("h", hTensor));
        _stepInputs.Add(NamedOnnxValue.CreateFromTensor("c", cTensor));

        long t0 = Stopwatch.GetTimestamp();
        using var outputs = _chunkSession.Run(_stepInputs);

        Tensor<float>? framesTensor = null;
        Tensor<float>? hOutTensor = null;
        Tensor<float>? cOutTensor = null;
        foreach (var o in outputs)
        {
            switch (o.Name)
            {
                case "frames": framesTensor = o.AsTensor<float>(); break;
                case "h_out": hOutTensor = o.AsTensor<float>(); break;
                case "c_out": cOutTensor = o.AsTensor<float>(); break;
            }
        }

        if (hOutTensor is DenseTensor<float> hDense && hDense.Length == _hState.Length)
            hDense.Buffer.Span.CopyTo(_hState);
        else if (hOutTensor != null)
        {
            int idx = 0;
            foreach (float v in hOutTensor) _hState[idx++] = v;
        }

        if (cOutTensor is DenseTensor<float> cDense && cDense.Length == _cState.Length)
            cDense.Buffer.Span.CopyTo(_cState);
        else if (cOutTensor != null)
        {
            int idx = 0;
            foreach (float v in cOutTensor) _cState[idx++] = v;
        }

        double stepMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        LastStepInferenceMs = (float)stepMs;
        AvgStepInferenceMs = AvgStepInferenceMs <= 0f ? (float)stepMs : AvgStepInferenceMs * 0.85f + (float)stepMs * 0.15f;

        if (framesTensor is DenseTensor<float> fDense && fDense.Length >= FramesPerInference * Nfft)
        {
            ReadOnlySpan<float> fSpan = fDense.Buffer.Span;
            for (int j = 0; j < FramesPerInference; j++)
            {
                int olaOffset = j * Hop16k;
                SimdDsp.WolaAccumulate(
                    _olaBuf16k.AsSpan(olaOffset, Nfft),
                    _envBuf16k.AsSpan(olaOffset, Nfft),
                    fSpan.Slice(j * Nfft, Nfft),
                    _win2,
                    Nfft);
            }
        }
        else if (framesTensor != null)
        {
            for (int j = 0; j < FramesPerInference; j++)
            {
                for (int n = 0; n < Nfft; n++)
                    _frameScratch[n] = framesTensor[0, j, n];
                int olaOffset = j * Hop16k;
                SimdDsp.WolaAccumulate(
                    _olaBuf16k.AsSpan(olaOffset, Nfft),
                    _envBuf16k.AsSpan(olaOffset, Nfft),
                    _frameScratch,
                    _win2,
                    Nfft);
            }
        }

        // Emit Step16k = 768 completed samples
        for (int n = 0; n < Step16k; n++)
        {
            float denom = _envBuf16k[n] > 1e-11f ? _envBuf16k[n] : 1.0f;
            isolatedStep16k[n] = (_olaBuf16k[n] / denom) * NetworkScaleGain;
        }

        int tailLen = _olaBuf16k.Length - Step16k;
        Array.Copy(_olaBuf16k, Step16k, _olaBuf16k, 0, tailLen);
        Array.Clear(_olaBuf16k, tailLen, Step16k);

        Array.Copy(_envBuf16k, Step16k, _envBuf16k, 0, tailLen);
        Array.Clear(_envBuf16k, tailLen, Step16k);
    }

    private static float[] CompactVoicedFrames16k(float[] pcm16k)
    {
        const int frameLen = 160; // 10 ms
        int n = pcm16k.Length / frameLen;
        if (n < 40) return pcm16k;

        float[] db = new float[n];
        for (int i = 0; i < n; i++)
        {
            float sq = SimdDsp.SumSquares(pcm16k.AsSpan(i * frameLen, frameLen));
            db[i] = 10f * MathF.Log10(sq / frameLen + 1e-10f);
        }

        float[] sorted = (float[])db.Clone();
        Array.Sort(sorted);
        float floorDb = sorted[Math.Max(0, n / 6)];
        float threshDb = Math.Min(sorted[^1] - 6f, floorDb + 7.5f);

        var voiced = new List<float>(pcm16k.Length);
        for (int i = 0; i < n; i++)
        {
            if (db[i] >= threshDb)
            {
                int off = i * frameLen;
                for (int k = 0; k < frameLen; k++)
                    voiced.Add(pcm16k[off + k]);
            }
        }

        return voiced.Count >= PhraseSamples16k ? voiced.ToArray() : pcm16k;
    }

    private static List<float[]> ExtractActive3SecPhrases(float[] pcm16k, int maxPhrases)
    {
        var result = new List<float[]>(maxPhrases);
        if (pcm16k.Length <= PhraseSamples16k)
        {
            float[] padded = new float[PhraseSamples16k];
            Array.Copy(pcm16k, padded, pcm16k.Length);
            result.Add(padded);
            return result;
        }

        int blockSize = 1600;
        int numBlocks = pcm16k.Length / blockSize;
        int winBlocks = PhraseSamples16k / blockSize;
        float[] blockEnergy = new float[numBlocks];

        for (int b = 0; b < numBlocks; b++)
        {
            blockEnergy[b] = SimdDsp.SumSquares(pcm16k.AsSpan(b * blockSize, blockSize)) / blockSize;
        }

        bool[] used = new bool[numBlocks];
        for (int p = 0; p < maxPhrases; p++)
        {
            float bestSum = -1f;
            int bestStart = 0;

            for (int start = 0; start <= numBlocks - winBlocks; start++)
            {
                int overlapCount = 0;
                float sum = 0f;
                for (int w = 0; w < winBlocks; w++)
                {
                    if (used[start + w]) overlapCount++;
                    sum += blockEnergy[start + w];
                }
                if (overlapCount > winBlocks / 3)
                    continue;

                if (sum > bestSum)
                {
                    bestSum = sum;
                    bestStart = start;
                }
            }

            if (bestSum <= 0f)
                break;

            for (int w = 0; w < winBlocks; w++)
                used[bestStart + w] = true;

            float[] slice = new float[PhraseSamples16k];
            Array.Copy(pcm16k, bestStart * blockSize, slice, 0, PhraseSamples16k);
            result.Add(slice);
        }

        if (result.Count == 0)
        {
            float[] first = new float[PhraseSamples16k];
            Array.Copy(pcm16k, 0, first, 0, PhraseSamples16k);
            result.Add(first);
        }

        return result;
    }

    public void Dispose()
    {
        lock (_streamLock)
        {
            _hasEnrollment = false;
            _enrollSession?.Dispose();
            _chunkSession?.Dispose();
            _enrollSession = null;
            _chunkSession = null;
        }
    }
}
