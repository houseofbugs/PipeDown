using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace PipeDown.Dsp;

public sealed class SpeakerEmbeddingProfile
{
    public bool IsEnrolled { get; set; }
    public DateTime EnrolledAt { get; set; }
    public int WindowCount { get; set; }
    public float[] Embedding { get; set; } = [];
    public List<float[]> AdditionalEmbeddings { get; set; } = [];

    public int VoiceSlotCount =>
        !IsEnrolled || Embedding.Length != CamPlusPlusEncoder.EmbeddingDim
            ? 0
            : 1 + AdditionalEmbeddings.Count(e => e is { Length: CamPlusPlusEncoder.EmbeddingDim });

    public IEnumerable<float[]> GetAllValidEmbeddings()
    {
        if (IsEnrolled && Embedding.Length == CamPlusPlusEncoder.EmbeddingDim)
        {
            yield return Embedding;
            foreach (var extra in AdditionalEmbeddings)
            {
                if (extra is { Length: CamPlusPlusEncoder.EmbeddingDim })
                    yield return extra;
            }
        }
    }

    public SpeakerEmbeddingProfile Clone() => new()
    {
        IsEnrolled = IsEnrolled,
        EnrolledAt = EnrolledAt,
        WindowCount = WindowCount,
        Embedding = (float[])Embedding.Clone(),
        AdditionalEmbeddings = AdditionalEmbeddings.Select(a => (float[])a.Clone()).ToList()
    };
}

/// <summary>
/// Dedicated Apache-2.0 WeSpeaker CAM++ 16 kHz Speaker Verification Engine (wespeaker_campp.onnx, 512-dim AAM-Softmax).
/// - Computes exact Kaldi 80-bin log-mel filterbanks (25 ms Povey window, 10 ms shift, x32768 PCM scale, 0.97 pre-emphasis, per-bin CMN).
/// - Runs asynchronously on a background CPU worker (with AVX2/FMA-vectorized FFT, Mel filterbank, and cosine similarity)
///   every 64 ms over a 640 ms sliding window so the WASAPI real-time audio callback experiences zero inference blocking!
/// - Auto-normalizes room-distance speech (e.g. another person sitting nearby at their desk) for consistent cosine similarity.
/// </summary>
public sealed class CamPlusPlusEncoder : IDisposable
{
    public const int SampleRate = 16000;
    public const int EmbeddingDim = 512;
    public const int MaxBlockedVoiceSlots = 4;

    private const int FrameLen = 400;   // 25 ms @ 16 kHz
    private const int FrameShift = 160; // 10 ms @ 16 kHz
    private const int FftSize = 512;
    private const int NumFreqBins = FftSize / 2 + 1; // 257
    private const int NumMelBins = 80;

    // Live sliding window: 640 ms (10,240 samples @ 16 kHz) evaluated every 64 ms (1,024 new samples)
    public const int LiveWindowSamples16k = 10240;
    public const int LiveHopSamples16k = 1024;
    private const int RingSize16k = 32768;
    private const int RingMask16k = RingSize16k - 1;

    private readonly object _sessionLock = new();
    private InferenceSession? _session;
    private string _activeProvider = "Uninitialized";

    private readonly float[] _poveyWindow = new float[FrameLen];
    private readonly float[][] _melWeights = new float[NumMelBins][];
    private readonly int[] _melStartBin = new int[NumMelBins];
    private readonly int[] _melEndBin = new int[NumMelBins];
    private readonly int[] _bitRev = new int[FftSize];
    private readonly float[] _twiddleCos = new float[FftSize / 2];
    private readonly float[] _twiddleSin = new float[FftSize / 2];
    private readonly float[][] _stageTwCos = new float[6][];
    private readonly float[][] _stageTwSin = new float[6][];

    // Lock-free 16 kHz ring buffer fed by the audio thread and consumed by the background CAM++ similarity thread
    private readonly float[] _liveRing16k = new float[RingSize16k];
    private volatile int _liveWritePos;
    private int _samplesSinceTrigger;
    private readonly AutoResetEvent _workerSignal = new(false);
    private Thread? _workerThread;
    private volatile bool _disposed;

    // Enrolled unit-norm 512-dim reference profiles (Blocked supports up to 4 voice/tone slots!)
    private volatile float[]? _targetEmbedding;
    private volatile float[][]? _blockedEmbeddings;

    private volatile float _liveTargetSimilarity;
    private volatile float _liveBlockedSimilarity;

    public bool IsLoaded => _session != null;
    public string ActiveProvider => _activeProvider;
    public string Diagnostics { get; private set; } = "";
    public bool HasTargetProfile => _targetEmbedding is { Length: EmbeddingDim };
    public bool HasBlockedProfile => _blockedEmbeddings is { Length: > 0 };

    public float LiveTargetSimilarity => _liveTargetSimilarity;
    public float LiveBlockedSimilarity => _liveBlockedSimilarity;

    public CamPlusPlusEncoder()
    {
        InitDspTables();
        ReloadSession();

        _workerThread = new Thread(BackgroundSimilarityLoop)
        {
            Name = "PipeDown-CAMPP-SimilarityWorker",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    public void ReloadSession()
    {
        lock (_sessionLock)
        {
            if (_session != null)
                return;

            string modelPath = Path.Combine(AppContext.BaseDirectory, "Models", "wespeaker_campp.onnx");
            if (!File.Exists(modelPath))
            {
                Diagnostics = $"Missing {modelPath}";
                _activeProvider = "Missing";
                return;
            }

            try
            {
                using var cpuOpts = CreateSessionOptions();
                _session = new InferenceSession(modelPath, cpuOpts);
                _activeProvider = $"CPU ({SimdDsp.SimdCapabilityLabel} · Async Worker)";
                Diagnostics = $"CAM++ 512-dim Ready ({_activeProvider})";
            }
            catch (Exception ex)
            {
                Diagnostics = $"CAM++ Init Error: {ex.Message}";
                _activeProvider = "Error";
            }
        }
    }

    private static SessionOptions CreateSessionOptions()
    {
        var so = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = 2,
            InterOpNumThreads = 1
        };
        so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return so;
    }

    public void SetTargetProfile(SpeakerEmbeddingProfile? profile)
    {
        if (profile is { IsEnrolled: true, Embedding.Length: EmbeddingDim })
            _targetEmbedding = NormalizeCopy(profile.Embedding);
        else
            _targetEmbedding = null;
        _liveTargetSimilarity = 0f;
    }

    public void SetBlockedProfile(SpeakerEmbeddingProfile? profile)
    {
        if (profile is { IsEnrolled: true })
        {
            var slots = profile.GetAllValidEmbeddings()
                .Take(MaxBlockedVoiceSlots)
                .Select(NormalizeCopy)
                .ToArray();
            _blockedEmbeddings = slots.Length > 0 ? slots : null;
        }
        else
        {
            _blockedEmbeddings = null;
        }
        _liveBlockedSimilarity = 0f;
    }

    private static float MaxCosineSimilarity(ReadOnlySpan<float> unitEmb, float[][]? refs)
    {
        if (refs == null || refs.Length == 0)
            return 0f;

        float best = 0f;
        for (int i = 0; i < refs.Length; i++)
        {
            float sim = CosineSimilarityUnit(unitEmb, refs[i]);
            if (sim > best) best = sim;
        }
        return best;
    }

    /// <summary>
    /// Zero-allocation push of 16 kHz mono samples from the real-time audio thread.
    /// Signals the background CAM++ worker every 64 ms (1,024 samples).
    /// </summary>
    public void PushLive16kSamples(ReadOnlySpan<float> samples16k)
    {
        int w = _liveWritePos;
        for (int i = 0; i < samples16k.Length; i++)
        {
            _liveRing16k[w & RingMask16k] = samples16k[i];
            w++;
        }
        _liveWritePos = w;

        _samplesSinceTrigger += samples16k.Length;
        if (_samplesSinceTrigger >= LiveHopSamples16k)
        {
            _samplesSinceTrigger = 0;
            _workerSignal.Set();
        }
    }

    public void ResetLiveScores()
    {
        _liveTargetSimilarity = 0f;
        _liveBlockedSimilarity = 0f;
    }

    private void BackgroundSimilarityLoop()
    {
        float[] windowBuf = new float[LiveWindowSamples16k];
        float[] embBuf = new float[EmbeddingDim];

        while (!_disposed)
        {
            _workerSignal.WaitOne(80);
            if (_disposed) break;

            var targetRef = _targetEmbedding;
            var blockedRefs = _blockedEmbeddings;
            if ((targetRef == null && blockedRefs == null) || !IsLoaded)
            {
                _liveTargetSimilarity = 0f;
                _liveBlockedSimilarity = 0f;
                continue;
            }

            int w = _liveWritePos;
            if (w < LiveWindowSamples16k)
                continue;

            int start = w - LiveWindowSamples16k;
            double sumSq = 0;
            float peak = 0f;
            for (int i = 0; i < LiveWindowSamples16k; i++)
            {
                float s = _liveRing16k[(start + i) & RingMask16k];
                windowBuf[i] = s;
                sumSq += s * s;
                float a = MathF.Abs(s);
                if (a > peak) peak = a;
            }

            float rms = MathF.Sqrt((float)(sumSq / LiveWindowSamples16k));
            float rmsDb = 20f * MathF.Log10(rms + 1e-7f);

            // Below -57 dBFS is quiet room ambient floor (lowered from -51 dBFS so late-night whispers still score cleanly)
            if (rmsDb < -57f || peak < 0.0018f)
            {
                _liveTargetSimilarity *= 0.60f;
                _liveBlockedSimilarity *= 0.60f;
                if (_liveTargetSimilarity < 0.01f) _liveTargetSimilarity = 0f;
                if (_liveBlockedSimilarity < 0.01f) _liveBlockedSimilarity = 0f;
                continue;
            }

            // Distance-invariant RMS normalization to -18 dBFS so across-the-room speech scores accurately
            NormalizeWindowInPlace(windowBuf, rms, peak);

            if (!TryComputeEmbedding16k(windowBuf, embBuf))
                continue;

            if (targetRef != null)
            {
                float rawT = Math.Max(0f, CosineSimilarityUnit(embBuf, targetRef));
                _liveTargetSimilarity = rawT > _liveTargetSimilarity
                    ? 0.30f * _liveTargetSimilarity + 0.70f * rawT
                    : 0.50f * _liveTargetSimilarity + 0.50f * rawT;
            }
            else
            {
                _liveTargetSimilarity = 0f;
            }

            if (blockedRefs != null)
            {
                float rawB = MaxCosineSimilarity(embBuf, blockedRefs);
                // Fast rise (0.78 weight) when blocked speaker starts talking so single-talk clamp triggers immediately!
                _liveBlockedSimilarity = rawB > _liveBlockedSimilarity
                    ? 0.22f * _liveBlockedSimilarity + 0.78f * rawB
                    : 0.52f * _liveBlockedSimilarity + 0.48f * rawB;
            }
            else
            {
                _liveBlockedSimilarity = 0f;
            }
        }
    }

    /// <summary>
    /// Synchronous evaluation helper for deterministic unit/self-check verification and instant benchmarking.
    /// </summary>
    public (float TargetSim, float BlockedSim) Evaluate16kWindowImmediate(ReadOnlySpan<float> pcm16k)
    {
        if (pcm16k.Length < FrameLen + FrameShift * 8 || !IsLoaded)
            return (0f, 0f);

        float[] copy = pcm16k.ToArray();
        double sumSq = 0;
        float peak = 0f;
        for (int i = 0; i < copy.Length; i++)
        {
            sumSq += copy[i] * copy[i];
            float a = MathF.Abs(copy[i]);
            if (a > peak) peak = a;
        }

        float rms = MathF.Sqrt((float)(sumSq / copy.Length));
        if (20f * MathF.Log10(rms + 1e-7f) < -53f)
            return (0f, 0f);

        NormalizeWindowInPlace(copy, rms, peak);
        float[] emb = new float[EmbeddingDim];
        if (!TryComputeEmbedding16k(copy, emb))
            return (0f, 0f);

        float tSim = _targetEmbedding != null ? Math.Max(0f, CosineSimilarityUnit(emb, _targetEmbedding)) : 0f;
        float bSim = MaxCosineSimilarity(emb, _blockedEmbeddings);
        return (tSim, bSim);
    }

    /// <summary>
    /// Creates an L2-normalized multi-window ensemble speaker profile from a 12-15s 16 kHz mono recording.
    /// Auto-normalizes quieter across-the-room speech (down to -52 dBFS) so room-distance enrollment is crisp.
    /// </summary>
    public (bool Success, string Message, SpeakerEmbeddingProfile Profile) CreateProfileFrom16kAudio(
        ReadOnlySpan<float> pcm16k,
        bool allowDistantRoomLevel)
    {
        var empty = new SpeakerEmbeddingProfile();
        if (!IsLoaded)
            return (false, "Voice matching files are missing — please reinstall PipeDown.", empty);

        if (pcm16k.Length < SampleRate * 3)
            return (false, "That recording was a little too short. Please talk for at least a few seconds.", empty);

        // Segment into 100 ms blocks (1,600 samples) to find active voiced frames above noise floor
        const int blockLen = 1600;
        int numBlocks = pcm16k.Length / blockLen;
        float[] blockDb = new float[numBlocks];
        for (int b = 0; b < numBlocks; b++)
        {
            double sq = 0;
            int off = b * blockLen;
            for (int i = 0; i < blockLen; i++)
            {
                float s = pcm16k[off + i];
                sq += s * s;
            }
            blockDb[b] = 10f * MathF.Log10((float)(sq / blockLen) + 1e-10f);
        }

        float[] sortedDb = (float[])blockDb.Clone();
        Array.Sort(sortedDb);
        float noiseFloorDb = sortedDb[Math.Max(0, numBlocks / 5)]; // 20th percentile ambient floor
        float peakBlockDb = sortedDb[^1];

        float minRequiredDb = allowDistantRoomLevel ? -52f : -46f;
        if (peakBlockDb < minRequiredDb)
        {
            return (false,
                allowDistantRoomLevel
                    ? "Couldn't hear the other person clearly on your mic. Have them speak a little louder from their desk."
                    : "Your voice was too quiet. Make sure the right microphone is selected and unmuted.",
                empty);
        }

        float voicedThreshDb = Math.Max(minRequiredDb - 3f, Math.Min(peakBlockDb - 5f, noiseFloorDb + 5.5f));

        // Collect voiced 1.5-second windows (24,000 samples) spaced every 0.5 seconds (8,000 samples)
        const int winSamples = 24000;
        const int stepSamples = 8000;
        var windowEmbeddings = new List<float[]>();
        float[] winBuf = new float[winSamples];

        for (int start = 0; start + winSamples <= pcm16k.Length; start += stepSamples)
        {
            int bStart = start / blockLen;
            int bEnd = Math.Min(numBlocks, (start + winSamples) / blockLen);
            int voicedBlocks = 0;
            for (int b = bStart; b < bEnd; b++)
            {
                if (blockDb[b] >= voicedThreshDb)
                    voicedBlocks++;
            }

            if (voicedBlocks < (bEnd - bStart) / 2)
                continue;

            pcm16k.Slice(start, winSamples).CopyTo(winBuf);
            double sq = 0;
            float pk = 0f;
            for (int i = 0; i < winSamples; i++)
            {
                sq += winBuf[i] * winBuf[i];
                float a = MathF.Abs(winBuf[i]);
                if (a > pk) pk = a;
            }

            NormalizeWindowInPlace(winBuf, MathF.Sqrt((float)(sq / winSamples)), pk);
            float[] emb = new float[EmbeddingDim];
            if (TryComputeEmbedding16k(winBuf, emb))
            {
                windowEmbeddings.Add(emb);
            }
        }

        // Fallback: take loudest 2.5-second span if speech was sparse
        if (windowEmbeddings.Count == 0)
        {
            int fallbackLen = Math.Min(pcm16k.Length, 40000);
            int bestOff = FindLoudestSpanOffset(pcm16k, fallbackLen);
            float[] fb = pcm16k.Slice(bestOff, fallbackLen).ToArray();
            double sq = 0;
            float pk = 0f;
            for (int i = 0; i < fb.Length; i++)
            {
                sq += fb[i] * fb[i];
                float a = MathF.Abs(fb[i]);
                if (a > pk) pk = a;
            }
            NormalizeWindowInPlace(fb, MathF.Sqrt((float)(sq / fb.Length)), pk);
            float[] emb = new float[EmbeddingDim];
            if (TryComputeEmbedding16k(fb, emb))
                windowEmbeddings.Add(emb);
        }

        if (windowEmbeddings.Count == 0)
            return (false, "Couldn't get a clear voice sample. Please try recording once more.", empty);

        // Compute initial L2-normalized centroid
        float[] centroid = new float[EmbeddingDim];
        foreach (var e in windowEmbeddings)
        {
            for (int d = 0; d < EmbeddingDim; d++)
                centroid[d] += e[d];
        }
        NormalizeInPlace(centroid);

        // Reject outlier windows (coughs, mic bumps, silence) < 0.45 cosine similarity to centroid when >= 3 windows exist
        if (windowEmbeddings.Count >= 3)
        {
            float[] refined = new float[EmbeddingDim];
            int kept = 0;
            foreach (var e in windowEmbeddings)
            {
                if (CosineSimilarityUnit(e, centroid) >= 0.45f)
                {
                    for (int d = 0; d < EmbeddingDim; d++)
                        refined[d] += e[d];
                    kept++;
                }
            }
            if (kept >= 2)
            {
                NormalizeInPlace(refined);
                centroid = refined;
            }
        }

        var profile = new SpeakerEmbeddingProfile
        {
            IsEnrolled = true,
            EnrolledAt = DateTime.Now,
            WindowCount = windowEmbeddings.Count,
            Embedding = centroid
        };

        return (true, $"Voiceprint locked ({windowEmbeddings.Count} voiced segments analyzed).", profile);
    }

    private static int FindLoudestSpanOffset(ReadOnlySpan<float> pcm, int spanLen)
    {
        if (pcm.Length <= spanLen) return 0;
        const int hop = 1600;
        double bestE = -1;
        int bestOff = 0;
        for (int off = 0; off + spanLen <= pcm.Length; off += hop)
        {
            double e = 0;
            for (int i = 0; i < spanLen; i += 4)
            {
                float s = pcm[off + i];
                e += s * s;
            }
            if (e > bestE)
            {
                bestE = e;
                bestOff = off;
            }
        }
        return bestOff;
    }

    private static void NormalizeWindowInPlace(Span<float> samples, float currentRms, float currentPeak)
    {
        // Target -18 dBFS RMS (0.1259 linear), capped at +28 dB boost so quiet distant desk speech is lifted cleanly without clipping
        const float targetRms = 0.1259f;
        float gain = Math.Clamp(targetRms / Math.Max(currentRms, 1e-5f), 0.25f, 25.0f);
        if (currentPeak * gain > 0.92f && currentPeak > 1e-5f)
        {
            gain = 0.92f / currentPeak;
        }

        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] *= gain;
        }
    }

    public bool TryComputeEmbedding16k(ReadOnlySpan<float> pcm16k, Span<float> outUnitEmbedding512)
    {
        if (pcm16k.Length < FrameLen || outUnitEmbedding512.Length < EmbeddingDim)
            return false;

        int numFrames = 1 + (pcm16k.Length - FrameLen) / FrameShift;
        if (numFrames < 5)
            return false;

        float[] feats = new float[numFrames * NumMelBins];
        Span<float> frame = stackalloc float[FrameLen];
        Span<float> fftRe = stackalloc float[FftSize];
        Span<float> fftIm = stackalloc float[FftSize];
        Span<float> power = stackalloc float[NumFreqBins];

        for (int t = 0; t < numFrames; t++)
        {
            int baseIdx = t * FrameShift;

            // 1. Scale to PCM16 range (normalize_samples = 0 in WeSpeaker CAM++) and remove DC mean
            float mean = 0f;
            for (int n = 0; n < FrameLen; n++)
            {
                float v = pcm16k[baseIdx + n] * 32768.0f;
                frame[n] = v;
                mean += v;
            }
            mean /= FrameLen;
            for (int n = 0; n < FrameLen; n++)
                frame[n] -= mean;

            // 2. Pre-emphasis (0.97) + Povey window
            fftRe.Clear();
            fftIm.Clear();
            float prev = frame[0];
            fftRe[0] = (frame[0] - 0.97f * prev) * _poveyWindow[0];
            for (int n = 1; n < FrameLen; n++)
            {
                float cur = frame[n];
                fftRe[n] = (cur - 0.97f * prev) * _poveyWindow[n];
                prev = cur;
            }

            // 3. In-place 512-point FFT -> Power spectrum
            RunInPlaceFft512(fftRe, fftIm);
            for (int k = 0; k < NumFreqBins; k++)
            {
                power[k] = fftRe[k] * fftRe[k] + fftIm[k] * fftIm[k];
            }

            // 4. 80-bin triangular Mel filterbank + natural log (AVX2/FMA dot product)
            int rowOff = t * NumMelBins;
            for (int m = 0; m < NumMelBins; m++)
            {
                float[] w = _melWeights[m];
                int kStart = _melStartBin[m];
                float energy = SimdDsp.DotProduct(power.Slice(kStart, w.Length), w);
                feats[rowOff + m] = MathF.Log(MathF.Max(energy, 1.1920929e-7f));
            }
        }

        // 5. Utterance-level Cepstral Mean Normalization (feature_normalize_type = global-mean)
        float invT = 1.0f / numFrames;
        for (int m = 0; m < NumMelBins; m++)
        {
            float sum = 0f;
            for (int t = 0; t < numFrames; t++)
                sum += feats[t * NumMelBins + m];
            float binMean = sum * invT;
            for (int t = 0; t < numFrames; t++)
                feats[t * NumMelBins + m] -= binMean;
        }

        lock (_sessionLock)
        {
            if (_session == null)
                return false;

            var tensor = new DenseTensor<float>(feats, [1, numFrames, NumMelBins]);
            var inputs = new List<NamedOnnxValue>(1) { NamedOnnxValue.CreateFromTensor("feats", tensor) };
            using var results = _session.Run(inputs);
            var embTensor = results[0].AsTensor<float>();

            int d = 0;
            foreach (float v in embTensor)
            {
                if (d < EmbeddingDim)
                    outUnitEmbedding512[d++] = v;
            }
            if (d < EmbeddingDim)
                return false;
        }

        NormalizeInPlace(outUnitEmbedding512.Slice(0, EmbeddingDim));
        return true;
    }

    public static float CosineSimilarityUnit(ReadOnlySpan<float> unitA, ReadOnlySpan<float> unitB)
    {
        int len = Math.Min(unitA.Length, unitB.Length);
        if (len <= 0)
            return 0f;
        return Math.Clamp(SimdDsp.DotProduct(unitA[..len], unitB[..len]), -1f, 1f);
    }

    private static float[] NormalizeCopy(float[] src)
    {
        float[] copy = (float[])src.Clone();
        NormalizeInPlace(copy);
        return copy;
    }

    private static void NormalizeInPlace(Span<float> vec)
    {
        float sq = SimdDsp.SumSquares(vec);
        float invNorm = 1.0f / MathF.Sqrt(sq + 1e-12f);
        for (int i = 0; i < vec.Length; i++)
            vec[i] *= invNorm;
    }

    private void InitDspTables()
    {
        // Kaldi Povey window: pow(0.5 - 0.5 * cos(2*pi*n / (FrameLen - 1)), 0.85)
        for (int n = 0; n < FrameLen; n++)
        {
            double a = 2.0 * Math.PI * n / (FrameLen - 1);
            _poveyWindow[n] = (float)Math.Pow(0.5 - 0.5 * Math.Cos(a), 0.85);
        }

        // Bit-reversal & twiddle tables for 512-pt radix-2 FFT
        const int bits = 9; // 2^9 = 512
        for (int i = 0; i < FftSize; i++)
        {
            int rev = 0;
            int val = i;
            for (int b = 0; b < bits; b++)
            {
                rev = (rev << 1) | (val & 1);
                val >>= 1;
            }
            _bitRev[i] = rev;
        }
        for (int k = 0; k < FftSize / 2; k++)
        {
            double ang = -2.0 * Math.PI * k / FftSize;
            _twiddleCos[k] = (float)Math.Cos(ang);
            _twiddleSin[k] = (float)Math.Sin(ang);
        }

        // Precompute contiguous per-stage twiddle tables for AVX2/FMA butterfly stages (len = 16, 32, 64, 128, 256, 512)
        for (int s = 0; s < 6; s++)
        {
            int len = 16 << s;
            int half = len >> 1;
            int step = FftSize / len;
            _stageTwCos[s] = new float[half];
            _stageTwSin[s] = new float[half];
            for (int k = 0; k < half; k++)
            {
                _stageTwCos[s][k] = _twiddleCos[k * step];
                _stageTwSin[s][k] = _twiddleSin[k * step];
            }
        }

        // Kaldi 80-bin Mel filterbank (20 Hz .. 8000 Hz)
        static double HzToMel(double hz) => 1127.0 * Math.Log(1.0 + hz / 700.0);
        double melLow = HzToMel(20.0);
        double melHigh = HzToMel(SampleRate * 0.5);
        double melDelta = (melHigh - melLow) / (NumMelBins + 1);
        double fftBinWidth = (double)SampleRate / FftSize;

        for (int m = 0; m < NumMelBins; m++)
        {
            double leftMel = melLow + m * melDelta;
            double centerMel = melLow + (m + 1) * melDelta;
            double rightMel = melLow + (m + 2) * melDelta;

            var weights = new List<float>();
            int firstBin = -1;
            int lastBin = -1;

            for (int k = 0; k < NumFreqBins; k++)
            {
                double freq = k * fftBinWidth;
                double mel = HzToMel(freq);
                if (mel > leftMel && mel < rightMel)
                {
                    double w = mel <= centerMel
                        ? (mel - leftMel) / (centerMel - leftMel)
                        : (rightMel - mel) / (rightMel - centerMel);
                    if (w > 0.0)
                    {
                        if (firstBin < 0) firstBin = k;
                        lastBin = k;
                        weights.Add((float)w);
                    }
                }
            }

            if (firstBin < 0)
            {
                firstBin = 0;
                lastBin = 0;
                weights.Add(0f);
            }

            _melStartBin[m] = firstBin;
            _melEndBin[m] = lastBin;
            _melWeights[m] = weights.ToArray();
        }
    }

    private unsafe void RunInPlaceFft512(Span<float> re, Span<float> im)
    {
        for (int i = 0; i < FftSize; i++)
        {
            int j = _bitRev[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        // Scalar stages for len = 2, 4, 8 (half < 8)
        for (int len = 2; len <= 8; len <<= 1)
        {
            int half = len >> 1;
            int step = FftSize / len;
            for (int i = 0; i < FftSize; i += len)
            {
                int twIdx = 0;
                for (int k = 0; k < half; k++)
                {
                    float wr = _twiddleCos[twIdx];
                    float wi = _twiddleSin[twIdx];
                    twIdx += step;

                    int u = i + k;
                    int v = u + half;
                    float tr = wr * re[v] - wi * im[v];
                    float ti = wr * im[v] + wi * re[v];

                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }

        // Vectorized AVX2 + FMA stages for len = 16, 32, 64, 128, 256, 512 (half is an exact multiple of 8)
        if (SimdDsp.IsAvx2FmaSupported)
        {
            fixed (float* pRe = &MemoryMarshal.GetReference(re))
            fixed (float* pIm = &MemoryMarshal.GetReference(im))
            {
                for (int s = 0; s < 6; s++)
                {
                    int len = 16 << s;
                    int half = len >> 1;
                    fixed (float* pTwCos = _stageTwCos[s])
                    fixed (float* pTwSin = _stageTwSin[s])
                    {
                        for (int i = 0; i < FftSize; i += len)
                        {
                            for (int k = 0; k < half; k += 8)
                            {
                                Vector256<float> wr = Avx.LoadVector256(pTwCos + k);
                                Vector256<float> wi = Avx.LoadVector256(pTwSin + k);
                                Vector256<float> ur = Avx.LoadVector256(pRe + i + k);
                                Vector256<float> ui = Avx.LoadVector256(pIm + i + k);
                                Vector256<float> vr = Avx.LoadVector256(pRe + i + k + half);
                                Vector256<float> vi = Avx.LoadVector256(pIm + i + k + half);

                                Vector256<float> tr = Fma.MultiplySubtract(wr, vr, Avx.Multiply(wi, vi));
                                Vector256<float> ti = Fma.MultiplyAdd(wr, vi, Avx.Multiply(wi, vr));

                                Avx.Store(pRe + i + k, Avx.Add(ur, tr));
                                Avx.Store(pIm + i + k, Avx.Add(ui, ti));
                                Avx.Store(pRe + i + k + half, Avx.Subtract(ur, tr));
                                Avx.Store(pIm + i + k + half, Avx.Subtract(ui, ti));
                            }
                        }
                    }
                }
            }
            return;
        }

        for (int len = 16; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            int step = FftSize / len;
            for (int i = 0; i < FftSize; i += len)
            {
                int twIdx = 0;
                for (int k = 0; k < half; k++)
                {
                    float wr = _twiddleCos[twIdx];
                    float wi = _twiddleSin[twIdx];
                    twIdx += step;

                    int u = i + k;
                    int v = u + half;
                    float tr = wr * re[v] - wi * im[v];
                    float ti = wr * im[v] + wi * re[v];

                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workerSignal.Set();
        if (_workerThread is { IsAlive: true })
        {
            _workerThread.Join(600);
        }
        _workerSignal.Dispose();

        lock (_sessionLock)
        {
            _session?.Dispose();
            _session = null;
        }
    }
}
