namespace PipeDown.Dsp;

public enum LiveSpeakerStatus
{
    Idle = 0,
    TargetSpeaking = 1,
    BlockedMuted = 2,
    BothSpeaking = 3,
    MicDisconnected = 4,
    Bypassed = 5
}

/// <summary>
/// Real-Time Dual-Speaker Cosine Similarity Gate:
/// - Evaluates Target voice similarity (S_target) vs Blocked voice similarity (S_blocked) continuously.
/// - 16 ms Lookahead Delay Buffer (768 samples @ 48 kHz) so sudden shout transients from nearby desks are caught BEFORE reaching Discord.
/// - Single-Talk Clamp: when S_blocked >= BlockedThreshold AND S_target < TargetThreshold, applies a click-free
///   half-cosine phase envelope (5.0 ms attack -> exact 0.0f / -inf dB pure digital silence; 80.0 ms smooth release).
/// - Double-Talk Preservation: when S_target >= TargetThreshold alongside S_blocked, keeps gate open (1.0f) while
///   VoiceIsolationProcessor crossfades cleanly into Kaiser-resampled VoxLock v2 INT8.
/// </summary>
public sealed class DualSpeakerGate
{
    public const int SampleRate = 48000;
    public const int LookaheadSamples = 768; // 16.0 ms @ 48,000 Hz
    private const int AttackSamples = 240;   // 5.0 ms @ 48,000 Hz
    private const int ReleaseSamples = 3840; // 80.0 ms @ 48,000 Hz

    private const float AttackPhaseStep = 1.0f / AttackSamples;
    private const float ReleasePhaseStep = 1.0f / ReleaseSamples;

    // Hangover holds (in 256-sample = 5.33 ms hops) prevent word-tail clipping or mid-sentence gate pumping
    private const int TargetHoldHops = 28;  // ~150 ms hangover for trailing syllables
    private const int BlockedHoldHops = 34; // ~180 ms hangover for consonant gaps

    private readonly float[] _lookaheadBuf = new float[LookaheadSamples];
    private int _lookPos;

    private float _openPhase = 1.0f; // 1.0 = fully open (0 dB), 0.0 = hard muted (-inf dB)
    private int _targetHoldCounter;
    private int _blockedHoldCounter;

    public float CurrentGainLinear { get; private set; } = 1.0f;
    public LiveSpeakerStatus CurrentStatus { get; private set; } = LiveSpeakerStatus.Idle;
    public bool IsHardClamping { get; private set; }

    public void Reset()
    {
        Array.Clear(_lookaheadBuf, 0, _lookaheadBuf.Length);
        _lookPos = 0;
        _openPhase = 1.0f;
        _targetHoldCounter = 0;
        _blockedHoldCounter = 0;
        CurrentGainLinear = 1.0f;
        CurrentStatus = LiveSpeakerStatus.Idle;
        IsHardClamping = false;
    }

    public void ProcessHop48k(
        Span<float> hop48k,
        bool filterActive,
        bool blockedVoiceEnabled,
        float sTarget,
        float sBlocked,
        float targetSensitivityThresh,
        float blockedRejectThresh,
        float postTseDb,
        float targetTsePresenceRatio,
        bool whisperMode = false,
        bool hasTargetVoiceLock = true,
        bool universalNearFieldSpeech = false)
    {
        if (!filterActive)
        {
            // Still maintain lookahead delay line continuity so toggling never pops
            for (int i = 0; i < hop48k.Length; i++)
            {
                float delayed = _lookaheadBuf[_lookPos];
                _lookaheadBuf[_lookPos] = hop48k[i];
                _lookPos++;
                if (_lookPos == LookaheadSamples) _lookPos = 0;
                hop48k[i] = delayed;
            }
            _openPhase = 1.0f;
            CurrentGainLinear = 1.0f;
            IsHardClamping = false;
            CurrentStatus = LiveSpeakerStatus.Bypassed;
            return;
        }

        // Determine active speech flags combining CAM++ cosine similarity + TSE vocal energy presence
        float effTargetThresh = whisperMode ? targetSensitivityThresh * 0.86f : targetSensitivityThresh;
        float tseFallbackDb = whisperMode ? -55f : -44f;
        float holdFloorDb = whisperMode ? -61f : -52f;

        bool blockedMatchNow = blockedVoiceEnabled && (sBlocked >= blockedRejectThresh);
        if (blockedMatchNow)
        {
            _blockedHoldCounter = BlockedHoldHops;
        }
        else if (_blockedHoldCounter > 0)
        {
            _blockedHoldCounter--;
        }

        bool blockedActive = blockedVoiceEnabled && (blockedMatchNow || _blockedHoldCounter > 0);
        bool targetActive;

        if (hasTargetVoiceLock)
        {
            bool camTargetMatch = sTarget >= effTargetThresh;
            bool tseTargetFallback = sTarget <= 0.001f && postTseDb > tseFallbackDb && targetTsePresenceRatio > (whisperMode ? 0.26f : 0.34f);
            if (camTargetMatch || tseTargetFallback)
            {
                _targetHoldCounter = TargetHoldHops;
            }
            else if (_targetHoldCounter > 0)
            {
                _targetHoldCounter--;
            }

            targetActive = camTargetMatch || tseTargetFallback || (_targetHoldCounter > 0 && postTseDb > holdFloorDb);
        }
        else
        {
            // Universal ("Any Voice") mode or unenrolled target: never let bypass presence ratio=1.0 mask a Blocked Speaker!
            bool nearFieldSignal = blockedActive
                ? (universalNearFieldSpeech && sBlocked < blockedRejectThresh + 0.10f && postTseDb > -24f)
                : universalNearFieldSpeech;

            if (nearFieldSignal)
            {
                _targetHoldCounter = TargetHoldHops;
            }
            else if (_targetHoldCounter > 0)
            {
                _targetHoldCounter--;
            }

            targetActive = nearFieldSignal || (!blockedActive && _targetHoldCounter > 0 && postTseDb > holdFloorDb);
        }

        // Decide single-talk clamp vs double-talk preservation
        bool clampToSilence = false;
        if (targetActive && blockedActive)
        {
            // Double-Talk Preservation: keep gate open while VoiceIsolationProcessor crossfades into VoxLock v2 INT8.
            CurrentStatus = LiveSpeakerStatus.BothSpeaking;
            clampToSilence = false;
        }
        else if (blockedActive && !targetActive)
        {
            // Single-Talk Clamp: obliterate output to exact 0.0f (-inf dB)!
            CurrentStatus = LiveSpeakerStatus.BlockedMuted;
            clampToSilence = true;
        }
        else if (targetActive)
        {
            CurrentStatus = LiveSpeakerStatus.TargetSpeaking;
            clampToSilence = false;
        }
        else
        {
            CurrentStatus = LiveSpeakerStatus.Idle;
            clampToSilence = false;
        }

        IsHardClamping = clampToSilence;

        // Apply 16 ms lookahead delay + click-free half-cosine 5 ms attack / 80 ms release envelope
        float lastGain = CurrentGainLinear;
        for (int i = 0; i < hop48k.Length; i++)
        {
            float delayed = _lookaheadBuf[_lookPos];
            _lookaheadBuf[_lookPos] = hop48k[i];
            _lookPos++;
            if (_lookPos == LookaheadSamples) _lookPos = 0;

            if (clampToSilence)
            {
                _openPhase -= AttackPhaseStep;
                if (_openPhase <= 0f)
                {
                    _openPhase = 0f;
                    lastGain = 0f; // Exact -inf dB digital zero
                }
                else
                {
                    lastGain = 0.5f * (1.0f - MathF.Cos(MathF.PI * _openPhase));
                }
            }
            else
            {
                if (_openPhase >= 1.0f)
                {
                    _openPhase = 1.0f;
                    lastGain = 1.0f;
                }
                else
                {
                    _openPhase += ReleasePhaseStep;
                    if (_openPhase >= 1.0f)
                    {
                        _openPhase = 1.0f;
                        lastGain = 1.0f;
                    }
                    else
                    {
                        lastGain = 0.5f * (1.0f - MathF.Cos(MathF.PI * _openPhase));
                    }
                }
            }

            hop48k[i] = delayed * lastGain;
        }

        CurrentGainLinear = lastGain;
    }
}
