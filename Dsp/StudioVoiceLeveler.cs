namespace PipeDown.Dsp;

/// <summary>
/// Studio Broadcast Voice Leveler, Late-Night Whisper Boost &amp; Clutch Scream Ear-Saver at 48 kHz:
/// 1) Speech-Gated AGC + Late-Night Whisper Boost (+20.5 dB smooth whisper lift with articulation presence bell).
/// 2) Capsule-Specific Acoustic EQ + De-Esser tailored to Condenser, Dynamic, Headset, or Boom microphones.
/// 3) Clutch Scream Ear-Saver: fast 1.5 ms shout compressor + dynamic 3.1 kHz harshness ducking + -1.15 dBFS true-peak ceiling.
/// </summary>
public sealed class StudioVoiceLeveler
{
    private const int SampleRate = 48000;
    private const float TargetSpeechDb = -16.5f;

    private float _speechEnvSq = 0.002f;
    private float _agcGainDb = 0f;
    private float _compEnvDb = -60f;
    private float _shoutEnvDb = -60f;

    private readonly SimdDsp.BiquadCoeffs _deEssHpCoeffs = SimdDsp.CreateHighPassButterworth(5200.0, SampleRate);
    private SimdDsp.BiquadState _deEssHpState;
    private float _deEssEnv;

    // Whisper articulation bell (+2.8 dB @ 2,650 Hz, Q = 0.9)
    private readonly float _whispB0, _whispB1, _whispB2, _whispA1, _whispA2;
    private float _wx1, _wx2, _wy1, _wy2;

    // True 2nd-order constant-peak bandpass biquad (3.35 kHz, Q=1.05) for Clutch Scream Ear-Saver harshness ducking
    private readonly SimdDsp.BiquadCoeffs _harshBpCoeffs = SimdDsp.CreateBandPassConstantPeak(3350.0, 1.05, SampleRate);
    private SimdDsp.BiquadState _harshBpState;

    private MicrophoneType _cachedMicType = (MicrophoneType)(-1);
    private float _bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2;
    private float _bx1, _bx2, _by1, _by2;

    private float _airB0, _airB1, _airB2, _airA1, _airA2;
    private float _ax1, _ax2, _ay1, _ay2;
    private float _deEssThresh = 0.14f;

    // 4-Band User Vocal EQ Cascade (135 Hz Warmth, 360 Hz Body/Mud, 3.1 kHz Clarity, 8.2 kHz High-Shelf Air)
    private float _cachedWarmthDb = float.NaN;
    private float _cachedMudDb = float.NaN;
    private float _cachedClarityDb = float.NaN;
    private float _cachedAirDb = float.NaN;
    private bool _userEqActive;

    private float _uWarmB0 = 1f, _uWarmB1, _uWarmB2, _uWarmA1, _uWarmA2;
    private float _uwx1, _uwx2, _uwy1, _uwy2;

    private float _uMudB0 = 1f, _uMudB1, _uMudB2, _uMudA1, _uMudA2;
    private float _umx1, _umx2, _umy1, _umy2;

    private float _uClarB0 = 1f, _uClarB1, _uClarB2, _uClarA1, _uClarA2;
    private float _ucx1, _ucx2, _ucy1, _ucy2;

    private float _uAirB0 = 1f, _uAirB1, _uAirB2, _uAirA1, _uAirA2;
    private float _uax1, _uax2, _uay1, _uay2;

    public float CurrentAgcGainDb => _agcGainDb;

    public StudioVoiceLeveler()
    {
        (_whispB0, _whispB1, _whispB2, _whispA1, _whispA2) = ComputePeakingEq(2650.0, 0.90, +2.8);
        UpdateMicProfile(MicrophoneType.Headset);
        UpdateUserEqCoefficients(0f, 0f, 0f, 0f);
    }

    private void UpdateMicProfile(MicrophoneType micType)
    {
        _cachedMicType = micType;
        switch (micType)
        {
            case MicrophoneType.Headset:
                (_bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2) = ComputePeakingEq(150.0, 0.85, +2.2);
                (_airB0, _airB1, _airB2, _airA1, _airA2) = ComputePeakingEq(2850.0, 1.00, -1.5);
                _deEssThresh = 0.135f;
                break;

            case MicrophoneType.Dynamic:
                (_bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2) = ComputePeakingEq(140.0, 0.90, -1.0);
                (_airB0, _airB1, _airB2, _airA1, _airA2) = ComputePeakingEq(4200.0, 0.80, +2.2);
                _deEssThresh = 0.150f;
                break;

            case MicrophoneType.LaptopWebcam:
                (_bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2) = ComputePeakingEq(380.0, 1.05, -2.2);
                (_airB0, _airB1, _airB2, _airA1, _airA2) = ComputePeakingEq(2700.0, 0.85, +2.5);
                _deEssThresh = 0.140f;
                break;

            case MicrophoneType.Condenser:
            default:
                (_bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2) = ComputePeakingEq(240.0, 0.95, -1.0);
                (_airB0, _airB1, _airB2, _airA1, _airA2) = ComputePeakingEq(4000.0, 0.85, +1.0);
                _deEssThresh = 0.115f;
                break;
        }
    }

    private static (float b0, float b1, float b2, float a1, float a2) ComputePeakingEq(double freqHz, double q, double gainDb)
    {
        if (Math.Abs(gainDb) < 0.03)
            return (1f, 0f, 0f, 0f, 0f);

        double A = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * freqHz / SampleRate;
        double cosW = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);

        double a0 = 1.0 + alpha / A;
        return (
            (float)((1.0 + alpha * A) / a0),
            (float)((-2.0 * cosW) / a0),
            (float)((1.0 - alpha * A) / a0),
            (float)((2.0 * cosW) / a0),
            (float)(-(1.0 - alpha / A) / a0)
        );
    }

    private static (float b0, float b1, float b2, float a1, float a2) ComputeHighShelfEq(double freqHz, double slope, double gainDb)
    {
        if (Math.Abs(gainDb) < 0.03)
            return (1f, 0f, 0f, 0f, 0f);

        double A = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * freqHz / SampleRate;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / 2.0 * Math.Sqrt((A + 1.0 / A) * (1.0 / slope - 1.0) + 2.0);
        double twoSqrtAAlpha = 2.0 * Math.Sqrt(A) * alpha;

        double a0 = (A + 1.0) - (A - 1.0) * cosW + twoSqrtAAlpha;
        return (
            (float)(A * ((A + 1.0) + (A - 1.0) * cosW + twoSqrtAAlpha) / a0),
            (float)(-2.0 * A * ((A - 1.0) + (A + 1.0) * cosW) / a0),
            (float)(A * ((A + 1.0) + (A - 1.0) * cosW - twoSqrtAAlpha) / a0),
            (float)(-2.0 * ((A - 1.0) - (A + 1.0) * cosW) / a0),
            (float)(-(((A + 1.0) - (A - 1.0) * cosW - twoSqrtAAlpha) / a0))
        );
    }

    private void UpdateUserEqCoefficients(float warmthDb, float mudDb, float clarityDb, float airDb)
    {
        _cachedWarmthDb = warmthDb;
        _cachedMudDb = mudDb;
        _cachedClarityDb = clarityDb;
        _cachedAirDb = airDb;

        _userEqActive = MathF.Abs(warmthDb) >= 0.05f ||
                        MathF.Abs(mudDb) >= 0.05f ||
                        MathF.Abs(clarityDb) >= 0.05f ||
                        MathF.Abs(airDb) >= 0.05f;

        (_uWarmB0, _uWarmB1, _uWarmB2, _uWarmA1, _uWarmA2) = ComputePeakingEq(135.0, 0.80, warmthDb);
        (_uMudB0, _uMudB1, _uMudB2, _uMudA1, _uMudA2) = ComputePeakingEq(360.0, 1.05, mudDb);
        (_uClarB0, _uClarB1, _uClarB2, _uClarA1, _uClarA2) = ComputePeakingEq(3100.0, 0.88, clarityDb);
        (_uAirB0, _uAirB1, _uAirB2, _uAirA1, _uAirA2) = ComputeHighShelfEq(8200.0, 0.85, airDb);
    }

    public void ProcessHop(
        Span<float> samples,
        bool isUserSpeakingActively,
        float smoothingStrength,
        bool studioTonePolish,
        MicrophoneType micType,
        bool whisperBoost = false,
        bool clutchScreamTamer = true,
        float eqWarmthDb = 0f,
        float eqBodyMudDb = 0f,
        float eqClarityDb = 0f,
        float eqAirDb = 0f,
        float eqDeEsserAmount = 0.45f)
    {
        if (samples.IsEmpty)
            return;

        if (micType != _cachedMicType)
            UpdateMicProfile(micType);

        float clampedWarmth = Math.Clamp(eqWarmthDb, -8f, 8f);
        float clampedMud = Math.Clamp(eqBodyMudDb, -8f, 8f);
        float clampedClarity = Math.Clamp(eqClarityDb, -8f, 8f);
        float clampedAir = Math.Clamp(eqAirDb, -8f, 8f);
        float deEssAmt = Math.Clamp(eqDeEsserAmount, 0f, 1f);

        if (MathF.Abs(clampedWarmth - _cachedWarmthDb) > 0.02f ||
            MathF.Abs(clampedMud - _cachedMudDb) > 0.02f ||
            MathF.Abs(clampedClarity - _cachedClarityDb) > 0.02f ||
            MathF.Abs(clampedAir - _cachedAirDb) > 0.02f)
        {
            UpdateUserEqCoefficients(clampedWarmth, clampedMud, clampedClarity, clampedAir);
        }

        float sumSq = SimdDsp.SumSquares(samples);
        float hopMeanSq = sumSq / samples.Length;
        float hopDb = 10f * MathF.Log10(hopMeanSq + 1e-10f);

        float effSmooth = whisperBoost ? Math.Max(smoothingStrength, 0.78f) : smoothingStrength;
        if (effSmooth > 0.02f)
        {
            float gateDb = whisperBoost
                ? -57.5f
                : (micType == MicrophoneType.LaptopWebcam ? -49f : -46f);

            if (isUserSpeakingActively && hopDb > gateDb)
            {
                float envAlpha = hopMeanSq > _speechEnvSq ? 0.16f : (whisperBoost ? 0.075f : 0.045f);
                _speechEnvSq = (1.0f - envAlpha) * _speechEnvSq + envAlpha * hopMeanSq;

                float measuredSpeechDb = 10f * MathF.Log10(_speechEnvSq + 1e-10f);
                float targetDb = whisperBoost ? -17.0f : TargetSpeechDb;
                float desiredGainDb = targetDb - measuredSpeechDb;

                float maxBoost = whisperBoost
                    ? 20.5f
                    : (micType == MicrophoneType.LaptopWebcam ? 13.5f : 11.5f) * effSmooth;
                float maxCut = -13.0f * effSmooth;
                desiredGainDb = Math.Clamp(desiredGainDb, maxCut, maxBoost);

                float gainRate = desiredGainDb < _agcGainDb ? 0.18f : (whisperBoost ? 0.065f : 0.035f);
                _agcGainDb += (desiredGainDb - _agcGainDb) * gainRate;
            }
            else
            {
                _agcGainDb *= 0.9985f;
            }
        }
        else
        {
            _agcGainDb = 0f;
        }

        float agcLinear = MathF.Pow(10f, _agcGainDb / 20f);
        bool applyWhisperClarity = whisperBoost && hopDb < -26f;

        float compRatio = 1.0f + 1.4f * effSmooth;
        const float compThreshDb = -17.5f;
        float makeupDb = 1.3f * effSmooth;
        float makeupLinear = MathF.Pow(10f, makeupDb / 20f);

        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i] * agcLinear;

            if (applyWhisperClarity)
            {
                float w = _whispB0 * s + _whispB1 * _wx1 + _whispB2 * _wx2 + _whispA1 * _wy1 + _whispA2 * _wy2;
                _wx2 = _wx1; _wx1 = s;
                _wy2 = _wy1; _wy1 = w;
                s = w;
            }

            if (studioTonePolish)
            {
                float b = _bodyB0 * s + _bodyB1 * _bx1 + _bodyB2 * _bx2 + _bodyA1 * _by1 + _bodyA2 * _by2;
                _bx2 = _bx1; _bx1 = s;
                _by2 = _by1; _by1 = b;

                float a = _airB0 * b + _airB1 * _ax1 + _airB2 * _ax2 + _airA1 * _ay1 + _airA2 * _ay2;
                _ax2 = _ax1; _ax1 = b;
                _ay2 = _ay1; _ay1 = a;
                s = a;
            }

            if (_userEqActive)
            {
                float u1 = _uWarmB0 * s + _uWarmB1 * _uwx1 + _uWarmB2 * _uwx2 + _uWarmA1 * _uwy1 + _uWarmA2 * _uwy2;
                _uwx2 = _uwx1; _uwx1 = s;
                _uwy2 = _uwy1; _uwy1 = u1;

                float u2 = _uMudB0 * u1 + _uMudB1 * _umx1 + _uMudB2 * _umx2 + _uMudA1 * _umy1 + _uMudA2 * _umy2;
                _umx2 = _umx1; _umx1 = u1;
                _umy2 = _umy1; _umy1 = u2;

                float u3 = _uClarB0 * u2 + _uClarB1 * _ucx1 + _uClarB2 * _ucx2 + _uClarA1 * _ucy1 + _uClarA2 * _ucy2;
                _ucx2 = _ucx1; _ucx1 = u2;
                _ucy2 = _ucy1; _ucy1 = u3;

                float u4 = _uAirB0 * u3 + _uAirB1 * _uax1 + _uAirB2 * _uax2 + _uAirA1 * _uay1 + _uAirA2 * _uay2;
                _uax2 = _uax1; _uax1 = u3;
                _uay2 = _uay1; _uay1 = u4;
                s = u4;
            }

            if ((studioTonePolish || _userEqActive) && deEssAmt > 0.02f)
            {
                float sib = _deEssHpState.Process(s, _deEssHpCoeffs);
                float absSib = MathF.Abs(sib);
                _deEssEnv = absSib > _deEssEnv
                    ? 0.85f * _deEssEnv + 0.15f * absSib
                    : 0.992f * _deEssEnv + 0.008f * absSib;

                float effDeEssThresh = _deEssThresh * (1.35f - 0.72f * deEssAmt);
                if (_deEssEnv > effDeEssThresh)
                {
                    float minFloor = 0.65f - 0.35f * deEssAmt;
                    float sibReduce = Math.Clamp(effDeEssThresh / _deEssEnv, minFloor, 1.0f);
                    float depth = 0.30f + 0.55f * deEssAmt;
                    s -= sib * (1.0f - sibReduce) * depth;
                }
            }

            if (effSmooth > 0.02f)
            {
                float abs = MathF.Abs(s) + 1e-7f;
                float instDb = 20f * MathF.Log10(abs);

                float coeff = instDb > _compEnvDb ? 0.0052f : 0.00025f;
                _compEnvDb += (instDb - _compEnvDb) * coeff;

                float gainReduceDb = 0f;
                float over = _compEnvDb - compThreshDb;
                if (over > -3f)
                {
                    float kneeOver = over < 3f
                        ? (over + 3f) * (over + 3f) / 12f
                        : over;
                    gainReduceDb = -kneeOver * (1.0f - 1.0f / compRatio);
                }

                float compGain = MathF.Pow(10f, gainReduceDb / 20f) * makeupLinear;
                s *= compGain;
            }

            if (clutchScreamTamer)
            {
                // Track upper-mid harshness band (~2.3 kHz .. 4.8 kHz) via true constant-peak bandpass biquad
                float upperMidBite = _harshBpState.Process(s, _harshBpCoeffs);

                float absPost = MathF.Abs(s) + 1e-7f;
                float postDb = 20f * MathF.Log10(absPost);

                // Fast 1.4 ms attack, smooth 85 ms release shout envelope
                float shoutAlpha = postDb > _shoutEnvDb ? 0.015f : 0.00024f;
                _shoutEnvDb += (postDb - _shoutEnvDb) * shoutAlpha;

                const float shoutThreshDb = -9.5f;
                if (_shoutEnvDb > shoutThreshDb)
                {
                    float shoutOver = _shoutEnvDb - shoutThreshDb;
                    float shoutReduceDb = -shoutOver * 0.78f; // ~4.5:1 scream compression
                    float shoutGain = MathF.Pow(10f, shoutReduceDb / 20f);

                    // Dynamically shave piercing 2.5-4.5 kHz scream bite proportional to shout intensity
                    float harshDuck = Math.Clamp(shoutOver / 10.0f, 0f, 0.55f);
                    s = (s - upperMidBite * harshDuck) * shoutGain;
                }

                // Brickwall -1.15 dBFS (0.876f) soft-knee ceiling so yelled callouts never clip 0 dBFS
                if (MathF.Abs(s) > 0.52f)
                {
                    s = 0.875f * MathF.Tanh(s / 0.875f);
                }
            }
            else if (MathF.Abs(s) > 0.55f)
            {
                s = 0.88f * MathF.Tanh(s / 0.88f);
            }

            samples[i] = s;
        }
    }
}
