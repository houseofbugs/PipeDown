namespace PipeDown.Dsp;

/// <summary>
/// Zero-allocation 48 kHz Mechanical Keyboard &amp; Mouse Click Transient Shaver:
/// - Uses a 3.0 ms (144-sample) lookahead ring buffer to inspect full impulse symmetry.
/// - Detects sub-4 ms broadband switch transients (&gt;3.5 kHz 2nd-difference crest &gt; 4.2x ongoing vocal consonant floor).
/// - Surgically attenuates only the excess high-frequency click impulse while leaving underlying 0-2.5 kHz vocal formants untouched.
/// </summary>
public sealed class KeyboardClickShaver
{
    public const int LookaheadSamples = 144; // 3.0 ms @ 48 kHz

    private readonly float[] _delayBuf = new float[LookaheadSamples];
    private readonly float[] _hfBuf = new float[LookaheadSamples];
    private readonly float[] _shaveGainBuf = new float[LookaheadSamples];
    private int _pos;

    private float _prev1;
    private float _prev2;
    private float _lpVocal1;
    private float _lpVocal2;
    private float _fastHfEnv;
    private float _slowHfEnv = 0.001f;
    private float _smoothedShaveAmount;

    public void Reset()
    {
        Array.Clear(_delayBuf, 0, _delayBuf.Length);
        Array.Clear(_hfBuf, 0, _hfBuf.Length);
        Array.Clear(_shaveGainBuf, 0, _shaveGainBuf.Length);
        _pos = 0;
        _prev1 = 0f;
        _prev2 = 0f;
        _lpVocal1 = 0f;
        _lpVocal2 = 0f;
        _fastHfEnv = 0f;
        _slowHfEnv = 0.001f;
        _smoothedShaveAmount = 0f;
    }

    public void ProcessInPlace(Span<float> samples, bool enabled)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i];

            // 2-pole ~2.4 kHz low-pass split so fundamental vocal energy stays 100% untouched during click shaving
            _lpVocal1 += 0.26f * (x - _lpVocal1);
            _lpVocal2 += 0.26f * (_lpVocal1 - _lpVocal2);
            float highTransientBand = x - _lpVocal2;

            // 2nd-difference impulse detector (strongly isolates <3 ms mechanical switch snap vs 40 ms vocal sibilants)
            float d2 = MathF.Abs(x - 2.0f * _prev1 + _prev2);
            _prev2 = _prev1;
            _prev1 = x;

            // Fast (~0.45 ms) vs slow syllabic (~24 ms) high-frequency envelopes
            float fastAlpha = d2 > _fastHfEnv ? 0.35f : 0.06f;
            _fastHfEnv += fastAlpha * (d2 - _fastHfEnv);

            // Only let slow consonant floor rise slowly so a 2 ms click cannot inflate its own baseline
            float cappedForSlow = MathF.Min(d2, _slowHfEnv * 2.5f + 0.002f);
            float slowAlpha = cappedForSlow > _slowHfEnv ? 0.0045f : 0.0015f;
            _slowHfEnv = MathF.Max(0.0006f, _slowHfEnv + slowAlpha * (cappedForSlow - _slowHfEnv));

            float targetShave = 0f;
            if (enabled)
            {
                float threshold = MathF.Max(0.0042f, _slowHfEnv * 4.0f);
                if (_fastHfEnv > threshold)
                {
                    float ratio = _fastHfEnv / threshold;
                    targetShave = Math.Clamp((ratio - 1.0f) * 0.55f, 0f, 0.92f);

                    // Back-propagate shave envelope across the last ~1.0 ms (48 samples) in the lookahead ring to catch click leading edge!
                    if (targetShave > 0.15f)
                    {
                        for (int b = 1; b <= 48; b++)
                        {
                            int backIdx = _pos - b;
                            if (backIdx < 0) backIdx += LookaheadSamples;
                            float taper = targetShave * (1.0f - b / 52.0f);
                            if (taper > _shaveGainBuf[backIdx])
                                _shaveGainBuf[backIdx] = taper;
                        }
                    }
                }
            }

            // Output delayed sample from 3.0 ms ago with smoothed transient shave applied only to the >2.4 kHz band
            float delayedSample = _delayBuf[_pos];
            float delayedHf = _hfBuf[_pos];
            float queuedShave = _shaveGainBuf[_pos];

            _delayBuf[_pos] = x;
            _hfBuf[_pos] = highTransientBand;
            _shaveGainBuf[_pos] = targetShave;

            _pos++;
            if (_pos == LookaheadSamples)
                _pos = 0;

            float smoothRate = queuedShave > _smoothedShaveAmount ? 0.45f : 0.055f;
            _smoothedShaveAmount += smoothRate * (queuedShave - _smoothedShaveAmount);

            samples[i] = enabled && _smoothedShaveAmount > 0.005f
                ? delayedSample - delayedHf * _smoothedShaveAmount
                : delayedSample;
        }
    }
}
