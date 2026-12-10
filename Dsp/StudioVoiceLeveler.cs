namespace PipeDown.Dsp;

/// <summary>
/// Studio Broadcast Voice Leveler & Microphone-Aware Tone Polish at 48 kHz:
/// 1) Speech-Gated AGC: smoothly lifts quiet phrases and tames loud shouts to -16.5 dBFS while freezing gain during silence.
/// 2) Capsule-Specific Acoustic EQ + De-Esser tailored to Condenser, Dynamic, Headset, or Laptop/Webcam microphones.
/// 3) Soft-Knee Optical Vocal Compressor + True-Peak Limiter.
/// </summary>
public sealed class StudioVoiceLeveler
{
    private const int SampleRate = 48000;
    private const float TargetSpeechDb = -16.5f;

    private float _speechEnvSq = 0.002f;
    private float _agcGainDb = 0f;
    private float _compEnvDb = -60f;

    private float _deEssHpState;
    private float _deEssEnv;

    private MicrophoneType _cachedMicType = (MicrophoneType)(-1);
    private float _bodyB0, _bodyB1, _bodyB2, _bodyA1, _bodyA2;
    private float _bx1, _bx2, _by1, _by2;

    private float _airB0, _airB1, _airB2, _airA1, _airA2;
    private float _ax1, _ax2, _ay1, _ay2;
    private float _deEssThresh = 0.14f;

    public float CurrentAgcGainDb => _agcGainDb;

    public StudioVoiceLeveler()
    {
        UpdateMicProfile(MicrophoneType.Headset);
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

    public void ProcessHop(Span<float> samples, bool isUserSpeakingActively, float smoothingStrength, bool studioTonePolish, MicrophoneType micType)
    {
        if (samples.IsEmpty)
            return;

        if (micType != _cachedMicType)
            UpdateMicProfile(micType);

        if (smoothingStrength > 0.02f)
        {
            float sumSq = 0f;
            for (int i = 0; i < samples.Length; i++)
                sumSq += samples[i] * samples[i];
            float hopMeanSq = sumSq / samples.Length;
            float hopDb = 10f * MathF.Log10(hopMeanSq + 1e-10f);

            float gateDb = micType == MicrophoneType.LaptopWebcam ? -49f : -46f;
            if (isUserSpeakingActively && hopDb > gateDb)
            {
                float envAlpha = hopMeanSq > _speechEnvSq ? 0.14f : 0.045f;
                _speechEnvSq = (1.0f - envAlpha) * _speechEnvSq + envAlpha * hopMeanSq;

                float measuredSpeechDb = 10f * MathF.Log10(_speechEnvSq + 1e-10f);
                float desiredGainDb = TargetSpeechDb - measuredSpeechDb;

                float maxBoostBase = micType == MicrophoneType.LaptopWebcam ? 13.5f : 11.5f;
                float maxBoost = maxBoostBase * smoothingStrength;
                float maxCut = -12.5f * smoothingStrength;
                desiredGainDb = Math.Clamp(desiredGainDb, maxCut, maxBoost);

                float gainRate = desiredGainDb < _agcGainDb ? 0.16f : 0.035f;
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

        float compRatio = 1.0f + 1.4f * smoothingStrength;
        const float compThreshDb = -17.5f;
        float makeupDb = 1.3f * smoothingStrength;
        float makeupLinear = MathF.Pow(10f, makeupDb / 20f);

        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i] * agcLinear;

            if (studioTonePolish)
            {
                float b = _bodyB0 * s + _bodyB1 * _bx1 + _bodyB2 * _bx2 + _bodyA1 * _by1 + _bodyA2 * _by2;
                _bx2 = _bx1; _bx1 = s;
                _by2 = _by1; _by1 = b;

                float a = _airB0 * b + _airB1 * _ax1 + _airB2 * _ax2 + _airA1 * _ay1 + _airA2 * _ay2;
                _ax2 = _ax1; _ax1 = b;
                _ay2 = _ay1; _ay1 = a;
                s = a;

                float sib = s - _deEssHpState;
                _deEssHpState += 0.48f * sib;
                float absSib = MathF.Abs(sib);
                _deEssEnv = absSib > _deEssEnv
                    ? 0.85f * _deEssEnv + 0.15f * absSib
                    : 0.992f * _deEssEnv + 0.008f * absSib;

                if (_deEssEnv > _deEssThresh)
                {
                    float sibReduce = Math.Clamp(_deEssThresh / _deEssEnv, 0.45f, 1.0f);
                    s -= sib * (1.0f - sibReduce) * 0.65f;
                }
            }

            if (smoothingStrength > 0.02f)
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

            if (MathF.Abs(s) > 0.55f)
            {
                s = 0.88f * MathF.Tanh(s / 0.88f);
            }

            samples[i] = s;
        }
    }
}
