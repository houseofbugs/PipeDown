using System.Diagnostics;

namespace PipeDown.Dsp;

public enum EnrollmentRole
{
    TargetKeep = 0,
    BlockedMute = 1
}

public struct RealtimeTelemetry
{
    public float InputDb;
    public float OutputDb;
    public float SuppressedOtherDb;
    public float SuppressedPeakDb;
    public float SuppressionReductionDb;
    public float TargetSimilarity;
    public float BlockedSimilarity;
    public float GateGainLinear;
    public float AgcGainDb;
    public LiveSpeakerStatus SpeakerStatus;
    public bool IsUserSpeaking;
    public bool IsBlockedVoiceClamped;
    public bool IsOtherVoiceSuppressed;
    public bool IsNeuralTseActive;
    public bool IsDeepFilterNetActive;
    public bool IsRnNoiseActive;
    public float Hybrid48kMixPercent;
    public float CpuUsagePercent;
    public float LatencyMs;
    public float InferenceMs;
    public bool IsEcoSleeping;
    public bool IsUniversalModeActive;
    public float DistanceGateGainLinear;
}

/// <summary>
/// PipeDown Real-Time 48 kHz Hybrid Audio Isolation &amp; Background Speaker Suppression Pipeline:
/// 1) Capsule-Specific Biquad High-Pass Filter + Butterworth Mechanical Keyboard Click Shaver
/// 2) Hybrid Neural Stage:
///    - Single-Talk (Clean Room / Fans / Keyboard): Native 48 kHz DeepFilterNet3 (full 24 kHz Nyquist studio voice)
///    - Double-Talk / Room Crosstalk / Full Muzzle: Sample-aligned smooth crossfade into 91-tap Kaiser-resampled
///      VoxLock v2 INT8 (27M 128x6 TSE-BSRNN on ONNX Runtime CPU MLAS AVX2/VNNI)
///    - Parallel WeSpeaker CAM++ 512-dim Speaker Verification (AVX2/FMA FFT + Mel + Cosine)
/// 3) Optional Stage 2 Xiph RNNoise v0.2 Post-Filter (Full Muzzle preset)
/// 4) Dual-Speaker Cosine Similarity Gate (16 ms lookahead, 5 ms attack -> exact 0.0f / -inf dB clamp, 80 ms release)
/// 5) Soft Silence Expander + StudioVoiceLeveler (Speech-Gated AGC, Capsule EQ, Biquad De-Esser, Scream Tamer)
/// </summary>
public sealed class VoiceIsolationProcessor : IDisposable
{
    private const int SampleRate = 48000;
    private const int HopSize = 256; // 5.33 ms chunking

    // Differential sample delay matching DeepFilterNet3Filter (1,920 samples) to VoxLockTseEngine (3,544 samples;
    // _downPhase fires on input index i=2, 2 samples after i=0). Verified via cross-correlation in App.RunSelfCheck().
    public const int DfnExtraAlignDelaySamples =
        VoxLockTseEngine.TotalStreamingLatencySamples48k - 2 - DeepFilterNet3Filter.TotalStreamingLatencySamples48k; // 1,624 samples

    private const int AlignRingSize = 4096;
    private const int AlignRingMask = AlignRingSize - 1;

    private readonly VoxLockTseEngine _tseEngine;
    private readonly DeepFilterNet3Filter _dfn3;
    private readonly CamPlusPlusEncoder _camEncoder;
    private readonly DualSpeakerGate _dualGate = new();
    private readonly RnNoiseAiFilter _rnNoise = new();
    private readonly StudioVoiceLeveler _voiceLeveler = new();
    private readonly KeyboardClickShaver _clickShaver = new();

    private MicrophoneType _cachedHpMicType = (MicrophoneType)(-1);
    private float _hpB0, _hpB1, _hpB2, _hpA1, _hpA2;
    private float _hpX1, _hpX2, _hpY1, _hpY2;

    private readonly float[] _inHop = new float[HopSize];
    private readonly float[] _rawHop = new float[HopSize];
    private int _hopFill;
    private float _softSilenceGain = 1.0f;

    // Sample-accurate delay line aligning 48 kHz DeepFilterNet3 output with VoxLockTseEngine output
    private readonly float[] _dfnAlignRing = new float[AlignRingSize];
    private int _dfnAlignWrite;
    private float _hybridVoxMix; // 0.0f = 100% 48 kHz DeepFilterNet3, 1.0f = 100% VoxLock v2 INT8
    private int _voxHoldHops;
    private bool _wasTseRunning;
    private bool _wasDfnAvailable;
    private bool _wasRnRunning;
    private bool _wasUniversalMode;

    // Universal ("Any Voice") 10s Eco-Sleep & Smart Close-Mic Distance Gate
    private const int UniEcoSleepThresholdHops = 1875; // ~10.0 s at 256 samples / 48 kHz
    private int _uniSilentHops;
    private bool _uniEcoSleeping;
    private float _nearFieldVoiceRefDb = -25.0f;
    private int _nearFieldHoldHops;
    private float _distanceGateGain = 1.0f;

    private readonly float[] _delayedInputRmsRing = new float[32];
    private int _rmsRingPos;
    private float _smoothedSuppressedDb = -65f;
    private float _suppressedPeakDb = -65f;
    private int _suppressedPeakHoldHops;

    private readonly float[] _outputRing = new float[SampleRate];
    private int _outRead;
    private int _outWrite;
    private int _outAvail;

    private volatile FilterSettings _settings = new();
    private volatile NeuralVoiceEnrollment _targetTseEnrollment = new();
    private volatile SpeakerEmbeddingProfile _targetEmbedding = new();
    private volatile SpeakerEmbeddingProfile _blockedEmbedding = new();

    // Dual-Role Voice Enrollment Recorder (15 seconds)
    private readonly object _enrollLock = new();
    private volatile bool _isRecordingEnrollment;
    private volatile EnrollmentRole _activeEnrollmentRole;
    private volatile bool _appendBlockedSlot;
    private float[]? _enrollCaptureBuf;
    private int _enrollWritePos;
    private int _enrollTargetSamples;
    private volatile float _enrollRecentDb = -70f;
    private volatile int _enrollVoicedSamples;

    // 10-second A/B Test Recorder
    private volatile bool _isRecordingAbTest;
    private float[]? _abRawBuffer;
    private float[]? _abProcessedBuffer;
    private int _abWritePos;
    private int _abMaxSamples;

    private RealtimeTelemetry _telemetry;

    public RealtimeTelemetry Telemetry => _telemetry;
    public VoxLockTseEngine TseEngine => _tseEngine;
    public DeepFilterNet3Filter DeepFilterNet => _dfn3;
    public CamPlusPlusEncoder CamEncoder => _camEncoder;
    public DualSpeakerGate DualGate => _dualGate;
    public RnNoiseAiFilter RnNoise => _rnNoise;
    public bool IsRecordingEnrollment => _isRecordingEnrollment;
    public EnrollmentRole ActiveEnrollmentRole => _activeEnrollmentRole;
    public float EnrollmentElapsedSeconds => _enrollWritePos / (float)SampleRate;
    public float EnrollmentDurationSeconds => _enrollTargetSamples / (float)SampleRate;
    public float EnrollmentLiveInputDb => _enrollRecentDb;
    public float EnrollmentVoicedSeconds => _enrollVoicedSamples / (float)SampleRate;

    public float EnrollmentProgress
    {
        get
        {
            int target = _enrollTargetSamples;
            return target <= 0 ? 0f : Math.Clamp((float)_enrollWritePos / target, 0f, 1f);
        }
    }

    public VoiceIsolationProcessor()
    {
        _tseEngine = new VoxLockTseEngine();
        _dfn3 = new DeepFilterNet3Filter(attenLimDb: 26.0f);
        _camEncoder = new CamPlusPlusEncoder();
        UpdateHighPassForMic(MicrophoneType.Headset);
        _telemetry.InputDb = -70f;
        _telemetry.OutputDb = -70f;
        _telemetry.SuppressedOtherDb = -65f;
        _telemetry.SuppressedPeakDb = -65f;
    }

    public (bool Calibrated, float TargetSens, float BlockedThresh, float MaxCrossSim) ComputeRecommendedThresholds()
    {
        if (!_targetEmbedding.IsEnrolled || _targetEmbedding.Embedding.Length != CamPlusPlusEncoder.EmbeddingDim)
            return (false, 0.32f, 0.36f, 0f);

        float maxCross = 0.25f;
        if (_blockedEmbedding.IsEnrolled)
        {
            float best = 0f;
            foreach (var bVec in _blockedEmbedding.GetAllValidEmbeddings())
            {
                float sim = Math.Max(0f, CamPlusPlusEncoder.CosineSimilarityUnit(_targetEmbedding.Embedding, bVec));
                if (sim > best) best = sim;
            }
            maxCross = best;
        }

        float recTarget = (float)Math.Round(Math.Clamp(Math.Max(0.26f, maxCross * 0.78f + 0.06f), 0.24f, 0.46f), 2);
        float recBlocked = (float)Math.Round(Math.Clamp(Math.Max(0.30f, maxCross + 0.09f), 0.28f, 0.52f), 2);
        return (true, recTarget, recBlocked, maxCross);
    }

    /// <summary>
    /// Measures exact cross-correlation peak lag (in 48 kHz samples) between the aligned DeepFilterNet3 path
    /// and the Kaiser-resampled VoxLockTseEngine path on a deterministic voiced signal.
    /// Returns lag near 0 (within &lt;= 1 sample) when both paths are phase-aligned for zero-comb crossfading.
    /// </summary>
    public static int MeasureDifferentialLagSamples(NeuralVoiceEnrollment targetEnrollment, ReadOnlySpan<float> voiced48k)
    {
        int totalSamples = Math.Min(voiced48k.Length, (int)(1.4 * SampleRate));
        totalSamples = (totalSamples / HopSize) * HopSize;
        if (totalSamples < SampleRate)
            return int.MaxValue;

        using var vox = new VoxLockTseEngine();
        using var dfn = new DeepFilterNet3Filter(26.0f);
        vox.ApplyEnrollment(targetEnrollment);

        float[] voxOut = new float[totalSamples];
        float[] dfnOut = new float[totalSamples];
        float[] dfnAligned = new float[totalSamples];

        float[] alignRing = new float[AlignRingSize];
        int alignWrite = 0;

        Span<float> hopVox = stackalloc float[HopSize];
        Span<float> hopDfn = stackalloc float[HopSize];

        // Modulate voiced signal with an aperiodic burst envelope so cross-correlation has a unique peak (no 225 Hz cycle ambiguity)
        float[] testSig = new float[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = i / (double)SampleRate;
            bool burst = (t >= 0.48 && t < 0.56) || (t >= 0.67 && t < 0.72) || (t >= 0.81 && t < 0.90);
            testSig[i] = burst ? voiced48k[i] : voiced48k[i] * 0.15f;
        }

        for (int pos = 0; pos < totalSamples; pos += HopSize)
        {
            ReadOnlySpan<float> hopIn = testSig.AsSpan(pos, HopSize);
            vox.Process48k(hopIn, hopVox, isolationStrength: 1.0f, hardMaxMode: true, camEncoder: null, ecoIdleEnabled: false, whisperMode: false);
            dfn.Process(hopIn, hopDfn, strength: 1.0f, ecoSleeping: false);

            hopVox.CopyTo(voxOut.AsSpan(pos, HopSize));
            for (int i = 0; i < HopSize; i++)
            {
                alignRing[alignWrite] = hopDfn[i];
                int readIdx = (alignWrite - DfnExtraAlignDelaySamples) & AlignRingMask;
                dfnAligned[pos + i] = alignRing[readIdx];
                alignWrite = (alignWrite + 1) & AlignRingMask;
            }
        }

        // Cross-correlate over steady-state region [0.45s .. 0.95s] across lag window [-1800 .. +1800]
        int start = (int)(0.45 * SampleRate);
        int len = (int)(0.50 * SampleRate);
        int maxLag = 1800;
        int bestLag = 0;
        double bestCorr = double.NegativeInfinity;

        for (int lag = -maxLag; lag <= maxLag; lag++)
        {
            ReadOnlySpan<float> a = voxOut.AsSpan(start, len);
            ReadOnlySpan<float> b = dfnAligned.AsSpan(start + lag, len);
            double corr = SimdDsp.DotProduct(a, b);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        return bestLag;
    }

    private void UpdateHighPassForMic(MicrophoneType micType)
    {
        _cachedHpMicType = micType;
        double cutoffHz = micType switch
        {
            MicrophoneType.Dynamic => 75.0,
            MicrophoneType.Headset => 105.0,
            MicrophoneType.LaptopWebcam => 120.0,
            _ => 85.0
        };
        double fc = cutoffHz / SampleRate;
        double ita = 1.0 / Math.Tan(Math.PI * fc);
        double q = Math.Sqrt(2.0);
        double b0 = ita * ita / (1.0 + q * ita + ita * ita);
        _hpB0 = (float)b0;
        _hpB1 = (float)(-2.0 * b0);
        _hpB2 = (float)b0;
        _hpA1 = (float)(2.0 * (ita * ita - 1.0) / (1.0 + q * ita + ita * ita));
        _hpA2 = (float)(-(1.0 - q * ita + ita * ita) / (1.0 + q * ita + ita * ita));
    }

    public void UpdateSettings(FilterSettings settings) => _settings = settings.Clone();

    public void LoadSavedProfiles(
        NeuralVoiceEnrollment targetTse,
        SpeakerEmbeddingProfile targetEmb,
        SpeakerEmbeddingProfile blockedEmb)
    {
        _targetTseEnrollment = targetTse.Clone();
        _targetEmbedding = targetEmb.Clone();
        _blockedEmbedding = blockedEmb.Clone();

        _tseEngine.ApplyEnrollment(_targetTseEnrollment);
        _camEncoder.SetTargetProfile(_targetEmbedding);
        _camEncoder.SetBlockedProfile(_blockedEmbedding);
    }

    public void StartVoiceEnrollmentRecording(EnrollmentRole role, float durationSeconds = 15f, bool appendBlockedSlot = false)
    {
        lock (_enrollLock)
        {
            int totalSamples = Math.Max(SampleRate * 4, (int)(durationSeconds * SampleRate));
            _enrollCaptureBuf = new float[totalSamples];
            _enrollWritePos = 0;
            _enrollTargetSamples = totalSamples;
            _activeEnrollmentRole = role;
            _appendBlockedSlot = appendBlockedSlot && role == EnrollmentRole.BlockedMute;
            _enrollRecentDb = -70f;
            _enrollVoicedSamples = 0;
            _isRecordingEnrollment = true;
        }
    }

    public void CancelEnrollmentRecording()
    {
        lock (_enrollLock)
        {
            _isRecordingEnrollment = false;
            _enrollCaptureBuf = null;
        }
    }

    public (bool Success, string Message, EnrollmentRole Role, NeuralVoiceEnrollment TargetTse, SpeakerEmbeddingProfile Embedding) FinishVoiceEnrollment()
    {
        float[]? captured;
        int written;
        EnrollmentRole role;
        bool appendSlot;
        lock (_enrollLock)
        {
            _isRecordingEnrollment = false;
            captured = _enrollCaptureBuf;
            written = _enrollWritePos;
            role = _activeEnrollmentRole;
            appendSlot = _appendBlockedSlot;
            _appendBlockedSlot = false;
            _enrollCaptureBuf = null;
        }

        if (captured == null || written < SampleRate * 3)
        {
            return (false, "Recording was too short (speak for at least 3 seconds).", role, _targetTseEnrollment.Clone(), new SpeakerEmbeddingProfile());
        }

        float[] pcm16k = _tseEngine.Downsample48kTo16k(captured.AsSpan(0, written));

        if (role == EnrollmentRole.TargetKeep)
        {
            var (tseOk, tseMsg, tseProf) = _tseEngine.CreateEnrollmentFrom16kAudio(pcm16k);
            if (!tseOk)
            {
                return (false, tseMsg, role, _targetTseEnrollment.Clone(), _targetEmbedding.Clone());
            }

            var (camOk, _, camProf) = _camEncoder.CreateProfileFrom16kAudio(pcm16k, allowDistantRoomLevel: false);
            _targetTseEnrollment = tseProf.Clone();
            if (camOk)
            {
                _targetEmbedding = camProf.Clone();
                _camEncoder.SetTargetProfile(_targetEmbedding);
            }

            return (true,
                "Got it! PipeDown now knows your voice and will keep it clear in your calls.",
                role,
                _targetTseEnrollment.Clone(),
                _targetEmbedding.Clone());
        }
        else
        {
            var (camOk, camMsg, blockedProf) = _camEncoder.CreateProfileFrom16kAudio(pcm16k, allowDistantRoomLevel: true);
            if (!camOk)
            {
                return (false, camMsg, role, _targetTseEnrollment.Clone(), _blockedEmbedding.Clone());
            }

            if (_targetEmbedding.IsEnrolled && _targetEmbedding.Embedding.Length == CamPlusPlusEncoder.EmbeddingDim)
            {
                float crossSim = CamPlusPlusEncoder.CosineSimilarityUnit(blockedProf.Embedding, _targetEmbedding.Embedding);
                if (crossSim > 0.78f)
                {
                    return (false,
                        "Hold on — that sounded like YOUR voice! Stay quiet at your PC while only the other person talks.",
                        role,
                        _targetTseEnrollment.Clone(),
                        _blockedEmbedding.Clone());
                }
            }

            if (appendSlot && _blockedEmbedding.IsEnrolled && _blockedEmbedding.Embedding.Length == CamPlusPlusEncoder.EmbeddingDim)
            {
                var merged = _blockedEmbedding.Clone();
                int maxExtras = CamPlusPlusEncoder.MaxBlockedVoiceSlots - 1;
                while (merged.AdditionalEmbeddings.Count >= maxExtras && merged.AdditionalEmbeddings.Count > 0)
                {
                    merged.AdditionalEmbeddings.RemoveAt(0);
                }
                merged.AdditionalEmbeddings.Add((float[])blockedProf.Embedding.Clone());
                merged.WindowCount += blockedProf.WindowCount;
                merged.EnrolledAt = DateTime.Now;

                _blockedEmbedding = merged;
                _camEncoder.SetBlockedProfile(_blockedEmbedding);
                return (true,
                    $"Added voice sample #{_blockedEmbedding.VoiceSlotCount} to Blocked Voice ({_blockedEmbedding.VoiceSlotCount} of {CamPlusPlusEncoder.MaxBlockedVoiceSlots} saved).",
                    role,
                    _targetTseEnrollment.Clone(),
                    _blockedEmbedding.Clone());
            }

            _blockedEmbedding = blockedProf.Clone();
            _camEncoder.SetBlockedProfile(_blockedEmbedding);
            return (true,
                "Blocked voice saved! PipeDown will mute them whenever you aren't talking.",
                role,
                _targetTseEnrollment.Clone(),
                _blockedEmbedding.Clone());
        }
    }

    public void ResetTargetEnrollment()
    {
        lock (_enrollLock)
        {
            if (_activeEnrollmentRole == EnrollmentRole.TargetKeep)
            {
                _isRecordingEnrollment = false;
                _enrollCaptureBuf = null;
            }
        }
        _targetTseEnrollment = new NeuralVoiceEnrollment();
        _targetEmbedding = new SpeakerEmbeddingProfile();
        _tseEngine.ApplyEnrollment(null);
        _camEncoder.SetTargetProfile(null);
    }

    public void ResetBlockedVoiceEnrollment()
    {
        lock (_enrollLock)
        {
            if (_activeEnrollmentRole == EnrollmentRole.BlockedMute)
            {
                _isRecordingEnrollment = false;
                _enrollCaptureBuf = null;
            }
        }
        _blockedEmbedding = new SpeakerEmbeddingProfile();
        _camEncoder.SetBlockedProfile(null);
        _dualGate.Reset();
    }

    public void ReportDisconnectedSilenceState()
    {
        _camEncoder.ResetLiveScores();
        _dualGate.Reset();
        _telemetry = new RealtimeTelemetry
        {
            InputDb = -70f,
            OutputDb = -70f,
            SuppressedOtherDb = -65f,
            SuppressedPeakDb = -65f,
            GateGainLinear = 0f,
            SpeakerStatus = LiveSpeakerStatus.MicDisconnected
        };
    }

    public void StartAbTestRecording(float seconds = 10f)
    {
        int samples = (int)(seconds * SampleRate);
        _abRawBuffer = new float[samples];
        _abProcessedBuffer = new float[samples];
        _abWritePos = 0;
        _abMaxSamples = samples;
        _isRecordingAbTest = true;
    }

    public void CancelAbTestRecording()
    {
        _isRecordingAbTest = false;
        _abRawBuffer = null;
        _abProcessedBuffer = null;
        _abWritePos = 0;
        _abMaxSamples = 0;
    }

    public bool IsRecordingAbTest => _isRecordingAbTest;
    public float AbTestProgress => _abMaxSamples <= 0 ? 0f : Math.Clamp((float)_abWritePos / _abMaxSamples, 0f, 1f);
    public (float[]? Raw, float[]? Processed) GetAbTestBuffers() => (_abRawBuffer, _abProcessedBuffer);

    public void Process(ReadOnlySpan<float> input, Span<float> output, float cpuLoadPercent, float baseLatencyMs)
    {
        var curMic = _settings.MicType;
        if (curMic != _cachedHpMicType)
            UpdateHighPassForMic(curMic);

        for (int i = 0; i < input.Length; i++)
        {
            float raw = float.IsFinite(input[i]) ? input[i] : 0f;

            float hp = _hpB0 * raw + _hpB1 * _hpX1 + _hpB2 * _hpX2 + _hpA1 * _hpY1 + _hpA2 * _hpY2;
            if (!float.IsFinite(hp))
            {
                _hpX1 = _hpX2 = _hpY1 = _hpY2 = 0f;
                hp = 0f;
            }
            else
            {
                _hpX2 = _hpX1; _hpX1 = raw;
                _hpY2 = _hpY1; _hpY1 = hp;
            }

            _rawHop[_hopFill] = raw;
            _inHop[_hopFill] = hp;
            _hopFill++;

            if (_isRecordingEnrollment && _enrollCaptureBuf != null)
            {
                int pos = _enrollWritePos;
                if (pos < _enrollCaptureBuf.Length)
                {
                    _enrollCaptureBuf[pos] = hp;
                    _enrollWritePos = pos + 1;
                }
            }

            if (_hopFill == HopSize)
            {
                ProcessHop(cpuLoadPercent, baseLatencyMs);
                _hopFill = 0;
            }
        }

        int toCopy = Math.Min(output.Length, _outAvail);
        int pad = output.Length - toCopy;
        if (pad > 0)
            output.Slice(0, pad).Clear();

        Span<float> dst = output.Slice(pad, toCopy);
        for (int i = 0; i < toCopy; i++)
        {
            dst[i] = _outputRing[_outRead];
            _outRead++;
            if (_outRead == _outputRing.Length)
                _outRead = 0;
        }
        _outAvail -= toCopy;
    }

    private void ProcessHop(float cpuLoadPercent, float baseLatencyMs)
    {
        var settings = _settings;

        float sumSqIn = SimdDsp.SumSquares(_inHop);
        float rmsIn = MathF.Sqrt(sumSqIn / HopSize);
        float inputDb = 20f * MathF.Log10(rmsIn + 1e-7f);

        if (_isRecordingEnrollment)
        {
            float clampedIn = Math.Clamp(inputDb, -70f, 0f);
            _enrollRecentDb = _enrollRecentDb <= -69f ? clampedIn : (0.72f * _enrollRecentDb + 0.28f * clampedIn);
            if (inputDb > -48f)
                _enrollVoicedSamples += HopSize;
        }

        bool active = settings.FilterEnabled && !_isRecordingEnrollment;
        bool universalMode = settings.UniversalVoiceMode;
        bool tseRunning = active && !universalMode && _tseEngine.IsModelLoaded && _tseEngine.IsEnrolled && settings.NeuralVoiceIsolation > 0.01f;
        bool isFullMuzzleLock = settings.ActivePreset == IsolationPreset.FullMuzzle || settings.UseHardMaxMask;
        bool dfnAvailable = active && _dfn3.IsNativeLoaded && (universalMode || (settings.Hybrid48kStudioMode && !isFullMuzzleLock));
        bool rnRunning = active && settings.AiRnNoiseEnabled && _rnNoise.IsNativeLoaded && settings.AiRnNoiseStrength > 0.01f;
        bool blockedGateActive = active && settings.BlockedVoiceEnabled && _camEncoder.HasBlockedProfile;

        if (universalMode != _wasUniversalMode)
        {
            _uniSilentHops = 0;
            _uniEcoSleeping = false;
            _distanceGateGain = 1.0f;
            _nearFieldHoldHops = 0;
            _wasUniversalMode = universalMode;
            _dualGate.Reset();
            _tseEngine.ResetStreamAlignment();
            _dfn3.ResetStreamAlignment();
            Array.Clear(_dfnAlignRing, 0, _dfnAlignRing.Length);
            _dfnAlignWrite = 0;
        }

        // Universal 10s 0% CPU Eco-Sleep when VoxLock is not active (Any Voice mode or unenrolled)
        if (active && !tseRunning && settings.EcoIdleGpuSleep)
        {
            float wakeDb = settings.WhisperBoostEnabled ? -58.5f : -53.0f;
            if (inputDb < wakeDb - 1.5f)
            {
                _uniSilentHops++;
                if (_uniSilentHops >= UniEcoSleepThresholdHops)
                    _uniEcoSleeping = true;
            }
            else if (inputDb >= wakeDb)
            {
                _uniSilentHops = 0;
                _uniEcoSleeping = false;
            }
        }
        else
        {
            _uniSilentHops = 0;
            _uniEcoSleeping = false;
        }

        bool effectiveEcoSleeping = tseRunning ? _tseEngine.IsEcoSleeping : _uniEcoSleeping;

        // Dynamically tune DeepFilterNet3 attenuation limit & perceptual post-filter for Universal Mode
        if (universalMode || !tseRunning)
        {
            float uniAttenDb = isFullMuzzleLock ? 65.0f : (14.0f + 38.0f * settings.NeuralVoiceIsolation);
            float uniBeta = isFullMuzzleLock ? 0.025f : (settings.NeuralVoiceIsolation > 0.75f ? 0.010f : 0.0f);
            _dfn3.ConfigureDynamicProfile(uniAttenDb, uniBeta);
        }
        else
        {
            _dfn3.ConfigureDynamicProfile(26.0f, 0.0f);
        }

        // Keep multirate / frame rings strictly phase-locked across enrollment, pause, or Full Muzzle transitions
        bool enteringHybridPair = (tseRunning && dfnAvailable) && !(_wasTseRunning && _wasDfnAvailable);
        if (enteringHybridPair)
        {
            _tseEngine.ResetStreamAlignment();
            _dfn3.ResetStreamAlignment();
            Array.Clear(_dfnAlignRing, 0, _dfnAlignRing.Length);
            _dfnAlignWrite = 0;
        }
        else
        {
            if (tseRunning && !_wasTseRunning)
                _tseEngine.ResetStreamAlignment();
            if (dfnAvailable && !_wasDfnAvailable)
            {
                _dfn3.ResetStreamAlignment();
                Array.Clear(_dfnAlignRing, 0, _dfnAlignRing.Length);
                _dfnAlignWrite = 0;
            }
        }
        if (rnRunning && !_wasRnRunning)
            _rnNoise.ResetStreamAlignment();

        _wasTseRunning = tseRunning;
        _wasDfnAvailable = dfnAvailable;
        _wasRnRunning = rnRunning;

        // Align input RMS against ~74 ms (3,544 samples = 13.84 hops) hybrid neural path (+10 ms RNNoise)
        int delayHops = (tseRunning ? 14 : (dfnAvailable ? 8 : 1)) + (rnRunning ? 2 : 0);
        int readPos = (_rmsRingPos - delayHops) & (_delayedInputRmsRing.Length - 1);
        float alignedInRms = _delayedInputRmsRing[readPos];
        _delayedInputRmsRing[_rmsRingPos] = rmsIn;
        _rmsRingPos = (_rmsRingPos + 1) & (_delayedInputRmsRing.Length - 1);
        float alignedInDb = 20f * MathF.Log10(alignedInRms + 1e-7f);

        Span<float> cleanIn = stackalloc float[HopSize];
        _inHop.AsSpan().CopyTo(cleanIn);
        _clickShaver.ProcessInPlace(cleanIn, active && settings.KeyboardClickShaver);

        Span<float> voxStage = stackalloc float[HopSize];
        Span<float> dfnStage = stackalloc float[HopSize];
        Span<float> stage1 = stackalloc float[HopSize];
        Span<float> stage2 = stackalloc float[HopSize];

        // Stage 1A: VoxLock v2 INT8 Target-Speaker Extraction + CAM++ 16 kHz tap + Eco Idle CPU Sleep
        if (tseRunning)
        {
            _tseEngine.Process48k(
                cleanIn,
                voxStage,
                settings.NeuralVoiceIsolation,
                settings.UseHardMaxMask,
                _camEncoder,
                settings.EcoIdleGpuSleep,
                settings.WhisperBoostEnabled);
        }
        else
        {
            // Skip 16 kHz decimation entirely in Any Voice mode when no Blocked Voice profile is active
            CamPlusPlusEncoder? camTap = (universalMode && !blockedGateActive) ? null : _camEncoder;
            _tseEngine.Process48k(cleanIn, voxStage, 0f, false, camTap, ecoIdleEnabled: false, whisperMode: settings.WhisperBoostEnabled);
        }

        // Stage 1B: Native 48 kHz DeepFilterNet3 (full 24 kHz Nyquist single-talk / Universal path) + sample-accurate alignment
        if (dfnAvailable)
        {
            float dfnStrength = universalMode
                ? (settings.NeuralVoiceIsolation <= 0.01f ? 0f : Math.Clamp(0.35f + 0.65f * settings.NeuralVoiceIsolation, 0f, 1f))
                : 1.0f;
            _dfn3.Process(cleanIn, dfnStage, strength: dfnStrength, ecoSleeping: effectiveEcoSleeping, whisperMode: settings.WhisperBoostEnabled);

            if (tseRunning)
            {
                // Time-align DFN3 (1,920 samples) to VoxLockTseEngine (3,544 samples) via fixed 1,624-sample ring buffer
                float sTargetLive = _camEncoder.LiveTargetSimilarity;
                float sBlockedLive = _camEncoder.LiveBlockedSimilarity;

                bool blockedCrosstalk = blockedGateActive &&
                                        (sBlockedLive >= settings.BlockedVoiceThreshold * 0.72f ||
                                         _dualGate.CurrentStatus == LiveSpeakerStatus.BothSpeaking);

                bool unenrolledCrosstalk = alignedInDb > -45f &&
                                           (_tseEngine.LastTargetSpeechRatio < 0.64f ||
                                            (_camEncoder.HasTargetProfile && sTargetLive > 0.01f && sTargetLive < settings.TargetVoiceSensitivity * 0.85f));

                float targetVoxMix;
                if (blockedCrosstalk || unenrolledCrosstalk)
                {
                    _voxHoldHops = 42; // ~224 ms hangover hold on VoxLock INT8 before smoothly returning to 48 kHz DFN3
                    targetVoxMix = 1.0f;
                }
                else if (_voxHoldHops > 0)
                {
                    _voxHoldHops--;
                    targetVoxMix = 1.0f;
                }
                else
                {
                    targetVoxMix = 0.0f;
                }

                for (int i = 0; i < HopSize; i++)
                {
                    _dfnAlignRing[_dfnAlignWrite] = dfnStage[i];
                    int alignRead = (_dfnAlignWrite - DfnExtraAlignDelaySamples) & AlignRingMask;
                    float alignedDfnSample = _dfnAlignRing[alignRead];
                    _dfnAlignWrite = (_dfnAlignWrite + 1) & AlignRingMask;

                    // Clickless per-sample exponential crossfade (~18 ms attack into VoxLock, ~95 ms release back to 48 kHz DFN3)
                    float rate = targetVoxMix > _hybridVoxMix ? 0.0032f : 0.00055f;
                    _hybridVoxMix += (targetVoxMix - _hybridVoxMix) * rate;
                    stage1[i] = alignedDfnSample * (1.0f - _hybridVoxMix) + voxStage[i] * _hybridVoxMix;
                }
            }
            else
            {
                _hybridVoxMix = 0f;
                dfnStage.CopyTo(stage1);
            }
        }
        else
        {
            _hybridVoxMix = tseRunning ? 1.0f : 0.0f;
            voxStage.CopyTo(stage1);
        }

        // Stage 2: Optional Secondary Xiph RNNoise v0.2 Post-Filter (Full Muzzle mode)
        if (rnRunning)
        {
            _rnNoise.Process(stage1, stage2, settings.AiRnNoiseStrength);
        }
        else
        {
            stage1.CopyTo(stage2);
        }

        float rmsPreGate = MathF.Sqrt(SimdDsp.SumSquares(stage2) / HopSize);
        float preGateDb = 20f * MathF.Log10(rmsPreGate + 1e-7f);

        // Smart Close-Mic Distance Gate (Any Voice / Universal mode)
        float sTarget = _camEncoder.LiveTargetSimilarity;
        float sBlocked = _camEncoder.LiveBlockedSimilarity;
        float dfnSnr = _dfn3.LastLocalSnrDb;
        bool universalNearFieldSpeech = false;

        if (universalMode && active)
        {
            bool blockedDominating = blockedGateActive && sBlocked >= settings.BlockedVoiceThreshold;
            if (preGateDb > -36.0f && dfnSnr >= 5.0f && !blockedDominating)
            {
                float refAlpha = preGateDb > _nearFieldVoiceRefDb ? 0.06f : 0.0025f;
                _nearFieldVoiceRefDb = Math.Clamp(_nearFieldVoiceRefDb + (preGateDb - _nearFieldVoiceRefDb) * refAlpha, -35.0f, -10.0f);
            }

            float distStrength = Math.Clamp(settings.CloseMicDistanceGate, 0f, 1f);
            float relMarginDb = 24.5f - 12.5f * distStrength;
            float closeCutDb = settings.WhisperBoostEnabled
                ? Math.Clamp(_nearFieldVoiceRefDb - relMarginDb - 9.0f, -59f, -43f)
                : Math.Clamp(_nearFieldVoiceRefDb - relMarginDb, -53f, -29f);
            float minSnrDb = settings.WhisperBoostEnabled ? -4.5f : (0.5f + 2.5f * distStrength);

            bool closeSpeechNow = preGateDb >= closeCutDb &&
                                  (dfnSnr >= minSnrDb || preGateDb >= _nearFieldVoiceRefDb - 7.0f || !_dfn3.IsNativeLoaded);
            if (closeSpeechNow)
                _nearFieldHoldHops = 36; // ~192 ms syllable-tail hangover
            else if (_nearFieldHoldHops > 0)
                _nearFieldHoldHops--;

            universalNearFieldSpeech = closeSpeechNow || (_nearFieldHoldHops > 0 && preGateDb > (settings.WhisperBoostEnabled ? -61f : -53f));

            if (distStrength > 0.02f)
            {
                float targetDistGain = 1.0f;
                if (!universalNearFieldSpeech && preGateDb < closeCutDb)
                {
                    float depth = Math.Clamp((closeCutDb - preGateDb) / 9.5f, 0f, 1f);
                    targetDistGain = 1.0f - depth * (0.94f * distStrength);
                }

                for (int i = 0; i < HopSize; i++)
                {
                    float rate = targetDistGain > _distanceGateGain ? 0.020f : 0.00075f;
                    _distanceGateGain += (targetDistGain - _distanceGateGain) * rate;
                    stage2[i] *= _distanceGateGain;
                }
            }
            else
            {
                _distanceGateGain = 1.0f;
            }
        }
        else
        {
            _distanceGateGain = 1.0f;
        }

        // Stage 3: Dual-Speaker Cosine Similarity Gate (16 ms lookahead, 5 ms attack -> exact 0.0f / -inf dB clamp, 80 ms release)
        bool hasTargetVoiceLock = !universalMode && (_tseEngine.IsEnrolled || _camEncoder.HasTargetProfile);
        _dualGate.ProcessHop48k(
            stage2,
            active,
            blockedGateActive,
            sTarget,
            sBlocked,
            settings.TargetVoiceSensitivity,
            settings.BlockedVoiceThreshold,
            preGateDb,
            _tseEngine.LastTargetSpeechRatio,
            settings.WhisperBoostEnabled,
            hasTargetVoiceLock,
            universalNearFieldSpeech);

        float rmsPostGate = MathF.Sqrt(SimdDsp.SumSquares(stage2) / HopSize);
        float postGateDb = 20f * MathF.Log10(rmsPostGate + 1e-7f);

        // Stage 4: Soft Silence Expander + Makeup Gain (only when not already clamped to pure 0.0f by the gate)
        float makeupLinear = MathF.Pow(10f, settings.OutputGainDb / 20f);
        if (_dualGate.CurrentGainLinear <= 0f)
        {
            stage2.Clear(); // Preserve exact -inf dB IEEE float 0.0f silence!
        }
        else
        {
            float silenceGateDb = settings.WhisperBoostEnabled ? -56f : -45f;
            float targetSilenceGain = 1.0f;
            if (active && settings.SilenceCleanup > 0.02f && postGateDb < silenceGateDb)
            {
                float below = Math.Clamp((silenceGateDb - postGateDb) / 11f, 0f, 1f);
                targetSilenceGain = 1.0f - below * 0.96f * settings.SilenceCleanup;
            }

            for (int i = 0; i < HopSize; i++)
            {
                float rate = targetSilenceGain > _softSilenceGain ? 0.015f : 0.0006f;
                _softSilenceGain += (targetSilenceGain - _softSilenceGain) * rate;
                stage2[i] *= _softSilenceGain * makeupLinear;
            }

            // Stage 5: Studio Broadcast Voice Leveler + Whisper Boost + Clutch Scream Ear-Saver
            float activeSpeechFloorDb = settings.WhisperBoostEnabled ? -57f : -46f;
            bool userSpeakingNow = postGateDb > activeSpeechFloorDb &&
                                   (_dualGate.CurrentStatus is LiveSpeakerStatus.TargetSpeaking or LiveSpeakerStatus.BothSpeaking);
            if (active)
            {
                _voiceLeveler.ProcessHop(
                    stage2,
                    userSpeakingNow,
                    settings.VoiceSmoothingAgc,
                    settings.StudioTonePolish,
                    settings.MicType,
                    settings.WhisperBoostEnabled,
                    settings.ClutchScreamTamer,
                    settings.EqWarmthDb,
                    settings.EqBodyMudDb,
                    settings.EqClarityDb,
                    settings.EqAirDb,
                    settings.EqDeEsserAmount);
            }
        }

        float sumSqOut = 0f;
        for (int i = 0; i < HopSize; i++)
        {
            float s = stage2[i];
            if (MathF.Abs(s) > 0.65f)
                s = 0.89f * MathF.Tanh(s / 0.89f);

            sumSqOut += s * s;

            if (_outAvail < _outputRing.Length)
            {
                _outputRing[_outWrite] = s;
                _outWrite++;
                if (_outWrite == _outputRing.Length)
                    _outWrite = 0;
                _outAvail++;
            }

            if (_isRecordingAbTest && _abRawBuffer != null && _abProcessedBuffer != null)
            {
                if (_abWritePos < _abMaxSamples)
                {
                    _abRawBuffer[_abWritePos] = _rawHop[i];
                    _abProcessedBuffer[_abWritePos] = s;
                    _abWritePos++;
                }
                else
                {
                    _isRecordingAbTest = false;
                }
            }
        }

        float rmsOut = MathF.Sqrt(sumSqOut / HopSize);
        float outputDb = rmsOut <= 1e-8f ? -99f : 20f * MathF.Log10(rmsOut);

        float rejectedPower = Math.Max(0f, alignedInRms * alignedInRms - rmsPostGate * rmsPostGate * 1.1f);
        float rejectedRms = MathF.Sqrt(rejectedPower);
        float instantRejectedDb = 20f * MathF.Log10(rejectedRms + 1e-7f);
        float suppressionReductionDb = Math.Max(0f, alignedInDb - Math.Max(postGateDb, -70f));

        if (instantRejectedDb > _smoothedSuppressedDb)
            _smoothedSuppressedDb = 0.40f * _smoothedSuppressedDb + 0.60f * instantRejectedDb;
        else
            _smoothedSuppressedDb = 0.92f * _smoothedSuppressedDb + 0.08f * instantRejectedDb;

        float clampedSuppressedDb = Math.Clamp(_smoothedSuppressedDb, -65f, 0f);
        if (clampedSuppressedDb >= _suppressedPeakDb)
        {
            _suppressedPeakDb = clampedSuppressedDb;
            _suppressedPeakHoldHops = 260;
        }
        else if (_suppressedPeakHoldHops > 0)
        {
            _suppressedPeakHoldHops--;
        }
        else
        {
            _suppressedPeakDb = Math.Max(clampedSuppressedDb, _suppressedPeakDb - 0.35f);
        }

        bool otherVoiceSuppressed = active && alignedInDb > -46f && (suppressionReductionDb > 8.5f || _dualGate.IsHardClamping);

        _telemetry = new RealtimeTelemetry
        {
            InputDb = Math.Clamp(inputDb, -70f, 0f),
            OutputDb = outputDb <= -70f ? -99f : Math.Clamp(outputDb, -70f, 0f),
            SuppressedOtherDb = clampedSuppressedDb,
            SuppressedPeakDb = Math.Clamp(_suppressedPeakDb, -65f, 0f),
            SuppressionReductionDb = suppressionReductionDb,
            TargetSimilarity = sTarget,
            BlockedSimilarity = sBlocked,
            GateGainLinear = _dualGate.CurrentGainLinear,
            AgcGainDb = _voiceLeveler.CurrentAgcGainDb,
            SpeakerStatus = _dualGate.CurrentStatus,
            IsUserSpeaking = _dualGate.CurrentStatus is LiveSpeakerStatus.TargetSpeaking or LiveSpeakerStatus.BothSpeaking,
            IsBlockedVoiceClamped = _dualGate.IsHardClamping,
            IsOtherVoiceSuppressed = otherVoiceSuppressed,
            IsNeuralTseActive = tseRunning,
            IsDeepFilterNetActive = dfnAvailable,
            IsRnNoiseActive = rnRunning,
            Hybrid48kMixPercent = dfnAvailable ? (1.0f - _hybridVoxMix) * 100f : 0f,
            CpuUsagePercent = cpuLoadPercent,
            LatencyMs = baseLatencyMs + (tseRunning ? 74f : (dfnAvailable ? 40f : 0f)) + 19f + (rnRunning ? 10f : 0f),
            InferenceMs = _tseEngine.AvgStepInferenceMs,
            IsEcoSleeping = effectiveEcoSleeping,
            IsUniversalModeActive = universalMode,
            DistanceGateGainLinear = _distanceGateGain
        };
    }

    public void Dispose()
    {
        _camEncoder.Dispose();
        _tseEngine.Dispose();
        _dfn3.Dispose();
        _rnNoise.Dispose();
    }
}
