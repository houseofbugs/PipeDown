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
    public bool IsRnNoiseActive;
    public float CpuUsagePercent;
    public float LatencyMs;
    public float InferenceMs;
    public bool IsAutoGpuFallbackActive;
    public bool IsEcoSleeping;
}

/// <summary>
/// PipeDown Real-Time Audio Isolation &amp; Background Speaker Suppression Pipeline (48 kHz):
/// 1) Capsule-Specific Biquad High-Pass Filter
/// 2) VoxLock v2 FP16 27M 128x6 TSE-BSRNN (DirectML Tensor Cores) + WeSpeaker CAM++ 512-dim Speaker Encoder
/// 3) Optional Stage 2 Xiph RNNoise v0.2 Post-Filter (Full Muzzle preset)
/// 4) Dual-Speaker Cosine Similarity Gate (16 ms lookahead, 5 ms attack -> -inf dB single-talk clamp, 80 ms release, double-talk preservation)
/// 5) Soft Silence Expander + StudioVoiceLeveler (Speech-Gated AGC, Capsule EQ, De-Esser, Soft Limiter)
/// </summary>
public sealed class VoiceIsolationProcessor : IDisposable
{
    private const int SampleRate = 48000;
    private const int HopSize = 256; // 5.33 ms chunking

    private readonly VoxLockTseEngine _tseEngine;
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

    private readonly float[] _delayedInputRmsRing = new float[16];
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
    private int _failoverInProgress;
    private long _autoFallbackActivatedStamp;
    private int _quietIdleHops;

    public RealtimeTelemetry Telemetry => _telemetry;
    public VoxLockTseEngine TseEngine => _tseEngine;
    public CamPlusPlusEncoder CamEncoder => _camEncoder;
    public DualSpeakerGate DualGate => _dualGate;
    public RnNoiseAiFilter RnNoise => _rnNoise;
    public bool IsRecordingEnrollment => _isRecordingEnrollment;
    public EnrollmentRole ActiveEnrollmentRole => _activeEnrollmentRole;
    public float EnrollmentElapsedSeconds => _enrollWritePos / (float)SampleRate;
    public float EnrollmentDurationSeconds => _enrollTargetSamples / (float)SampleRate;
    public float EnrollmentLiveInputDb => _enrollRecentDb;
    public float EnrollmentVoicedSeconds => _enrollVoicedSamples / (float)SampleRate;
    public bool IsAutoGpuFallbackActive { get; private set; }
    public event Action<string>? AutoFailoverTriggered;

    public float EnrollmentProgress
    {
        get
        {
            int target = _enrollTargetSamples;
            return target <= 0 ? 0f : Math.Clamp((float)_enrollWritePos / target, 0f, 1f);
        }
    }

    public VoiceIsolationProcessor(InferenceDeviceMode initialDeviceMode = InferenceDeviceMode.DirectMlGpu)
    {
        _tseEngine = new VoxLockTseEngine(initialDeviceMode);
        _camEncoder = new CamPlusPlusEncoder(initialDeviceMode);
        UpdateHighPassForMic(MicrophoneType.Headset);
        _telemetry.InputDb = -70f;
        _telemetry.OutputDb = -70f;
        _telemetry.SuppressedOtherDb = -65f;
        _telemetry.SuppressedPeakDb = -65f;
    }

    public void SwitchInferenceDevice(InferenceDeviceMode mode, bool isAutoFallback = false)
    {
        IsAutoGpuFallbackActive = isAutoFallback;
        if (isAutoFallback)
        {
            Interlocked.Exchange(ref _autoFallbackActivatedStamp, Stopwatch.GetTimestamp());
            _quietIdleHops = 0;
        }
        _tseEngine.ReloadSessions(mode, _targetTseEnrollment);
        _camEncoder.ReloadSession(mode);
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
            // Blocked voice enrollment (optimized for across-the-room desk distance via your mic)
            var (camOk, camMsg, blockedProf) = _camEncoder.CreateProfileFrom16kAudio(pcm16k, allowDistantRoomLevel: true);
            if (!camOk)
            {
                return (false, camMsg, role, _targetTseEnrollment.Clone(), _blockedEmbedding.Clone());
            }

            // Sanity-check that the user didn't accidentally record their own voice into the Blocked slot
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
            float raw = input[i];

            float hp = _hpB0 * raw + _hpB1 * _hpX1 + _hpB2 * _hpX2 + _hpA1 * _hpY1 + _hpA2 * _hpY2;
            _hpX2 = _hpX1; _hpX1 = raw;
            _hpY2 = _hpY1; _hpY1 = hp;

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

        float sumSqIn = 0f;
        for (int i = 0; i < HopSize; i++)
            sumSqIn += _inHop[i] * _inHop[i];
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
        bool tseRunning = active && _tseEngine.IsModelLoaded && _tseEngine.IsEnrolled && settings.NeuralVoiceIsolation > 0.01f;
        bool rnRunning = active && settings.AiRnNoiseEnabled && _rnNoise.IsNativeLoaded && settings.AiRnNoiseStrength > 0.01f;
        bool blockedGateActive = active && settings.BlockedVoiceEnabled && _camEncoder.HasBlockedProfile;

        // Align input RMS against 16ms TSE + 16ms Gate lookahead (+10ms RNNoise)
        int delayHops = 6 + (rnRunning ? 2 : 0);
        int readPos = (_rmsRingPos - delayHops) & (_delayedInputRmsRing.Length - 1);
        float alignedInRms = _delayedInputRmsRing[readPos];
        _delayedInputRmsRing[_rmsRingPos] = rmsIn;
        _rmsRingPos = (_rmsRingPos + 1) & (_delayedInputRmsRing.Length - 1);
        float alignedInDb = 20f * MathF.Log10(alignedInRms + 1e-7f);

        Span<float> cleanIn = stackalloc float[HopSize];
        _inHop.AsSpan().CopyTo(cleanIn);
        _clickShaver.ProcessInPlace(cleanIn, active && settings.KeyboardClickShaver);

        Span<float> stage1 = stackalloc float[HopSize];
        Span<float> stage2 = stackalloc float[HopSize];

        // Stage 1: VoxLock v2 FP16 Target-Speaker Extraction + CAM++ 16 kHz tap + >7.5 kHz air ducking + Zero-Watt Eco Sleep
        if (tseRunning)
        {
            _tseEngine.Process48k(
                cleanIn,
                stage1,
                settings.NeuralVoiceIsolation,
                settings.UseHardMaxMask,
                _dualGate.CurrentAirDuckFactor,
                _camEncoder,
                settings.EcoIdleGpuSleep,
                settings.WhisperBoostEnabled);

            if (settings.AutoGpuFailover &&
                _tseEngine.IsRunningOnDirectMl &&
                !IsAutoGpuFallbackActive &&
                _tseEngine.ConsecutiveOverruns >= 45)
            {
                if (Interlocked.CompareExchange(ref _failoverInProgress, 1, 0) == 0)
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            SwitchInferenceDevice(InferenceDeviceMode.Cpu, isAutoFallback: true);
                            AutoFailoverTriggered?.Invoke("GPU saturated by game — switched to CPU (AVX2) for smooth audio");
                        }
                        catch { }
                        finally
                        {
                            Interlocked.Exchange(ref _failoverInProgress, 0);
                        }
                    });
                }
            }
            else if (IsAutoGpuFallbackActive && settings.DeviceMode == InferenceDeviceMode.DirectMlGpu)
            {
                if (inputDb < -49f && !_isRecordingEnrollment && !_isRecordingAbTest)
                    _quietIdleHops++;
                else
                    _quietIdleHops = 0;

                double sinceFallbackSec = (Stopwatch.GetTimestamp() - Interlocked.Read(ref _autoFallbackActivatedStamp)) / (double)Stopwatch.Frequency;
                if (sinceFallbackSec >= 60.0 && _quietIdleHops >= 1500)
                {
                    _quietIdleHops = 0;
                    Interlocked.Exchange(ref _autoFallbackActivatedStamp, Stopwatch.GetTimestamp());
                    if (Interlocked.CompareExchange(ref _failoverInProgress, 1, 0) == 0)
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try
                            {
                                SwitchInferenceDevice(InferenceDeviceMode.DirectMlGpu, isAutoFallback: false);
                                if (_tseEngine.IsRunningOnDirectMl && (_tseEngine.WarmupAvgStepMs <= 0.1f || _tseEngine.WarmupAvgStepMs < 18.5f))
                                {
                                    AutoFailoverTriggered?.Invoke("GPU load cleared — returned to DirectML GPU");
                                }
                                else
                                {
                                    SwitchInferenceDevice(InferenceDeviceMode.Cpu, isAutoFallback: true);
                                }
                            }
                            catch { }
                            finally
                            {
                                Interlocked.Exchange(ref _failoverInProgress, 0);
                            }
                        });
                    }
                }
            }
        }
        else
        {
            _tseEngine.Process48k(cleanIn, stage1, 0f, false, 1f, _camEncoder, ecoIdleEnabled: false, whisperMode: settings.WhisperBoostEnabled);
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

        float sumSqPreGate = 0f;
        for (int i = 0; i < HopSize; i++)
            sumSqPreGate += stage2[i] * stage2[i];
        float rmsPreGate = MathF.Sqrt(sumSqPreGate / HopSize);
        float preGateDb = 20f * MathF.Log10(rmsPreGate + 1e-7f);

        // Stage 3: Dual-Speaker Cosine Similarity Gate (16 ms lookahead, 5 ms attack -> -inf dB clamp, 80 ms release)
        float sTarget = _camEncoder.LiveTargetSimilarity;
        float sBlocked = _camEncoder.LiveBlockedSimilarity;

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
            settings.WhisperBoostEnabled);

        float sumSqPostGate = 0f;
        for (int i = 0; i < HopSize; i++)
            sumSqPostGate += stage2[i] * stage2[i];
        float rmsPostGate = MathF.Sqrt(sumSqPostGate / HopSize);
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
            IsRnNoiseActive = rnRunning,
            CpuUsagePercent = cpuLoadPercent,
            LatencyMs = baseLatencyMs + (tseRunning ? 32f : 0f) + 19f + (rnRunning ? 10f : 0f),
            InferenceMs = _tseEngine.AvgStepInferenceMs,
            IsAutoGpuFallbackActive = IsAutoGpuFallbackActive,
            IsEcoSleeping = _tseEngine.IsEcoSleeping
        };
    }

    public void Dispose()
    {
        _camEncoder.Dispose();
        _tseEngine.Dispose();
        _rnNoise.Dispose();
    }
}
