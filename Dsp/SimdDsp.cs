using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace PipeDown.Dsp;

/// <summary>
/// Real x86-64 AVX2 + FMA hardware SIMD DSP kernels (with SSE2/scalar fallbacks)
/// and verified RBJ biquad filter primitives for PipeDown's 48 kHz / 16 kHz audio pipeline.
/// </summary>
public static unsafe class SimdDsp
{
    public static bool IsAvx2FmaSupported => Avx2.IsSupported && Fma.IsSupported;

    public static string SimdCapabilityLabel
    {
        get
        {
            if (Avx2.IsSupported && Fma.IsSupported) return "AVX2 + FMA";
            if (Avx2.IsSupported) return "AVX2";
            if (Avx.IsSupported) return "AVX";
            if (Sse2.IsSupported) return "SSE2";
            return "Scalar";
        }
    }

    /// <summary>
    /// Hardware-accelerated single-precision dot product using dual-accumulator AVX2 + FMA.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        if (len <= 0)
            return 0f;

        fixed (float* pA = &MemoryMarshal.GetReference(a))
        fixed (float* pB = &MemoryMarshal.GetReference(b))
        {
            int i = 0;
            float total = 0f;

            if (Avx.IsSupported && len >= 8)
            {
                Vector256<float> acc0 = Vector256<float>.Zero;
                Vector256<float> acc1 = Vector256<float>.Zero;

                if (Fma.IsSupported)
                {
                    int limit16 = len - 15;
                    for (; i < limit16; i += 16)
                    {
                        acc0 = Fma.MultiplyAdd(Avx.LoadVector256(pA + i), Avx.LoadVector256(pB + i), acc0);
                        acc1 = Fma.MultiplyAdd(Avx.LoadVector256(pA + i + 8), Avx.LoadVector256(pB + i + 8), acc1);
                    }
                    int limit8 = len - 7;
                    for (; i < limit8; i += 8)
                    {
                        acc0 = Fma.MultiplyAdd(Avx.LoadVector256(pA + i), Avx.LoadVector256(pB + i), acc0);
                    }
                }
                else
                {
                    int limit16 = len - 15;
                    for (; i < limit16; i += 16)
                    {
                        acc0 = Avx.Add(acc0, Avx.Multiply(Avx.LoadVector256(pA + i), Avx.LoadVector256(pB + i)));
                        acc1 = Avx.Add(acc1, Avx.Multiply(Avx.LoadVector256(pA + i + 8), Avx.LoadVector256(pB + i + 8)));
                    }
                    int limit8 = len - 7;
                    for (; i < limit8; i += 8)
                    {
                        acc0 = Avx.Add(acc0, Avx.Multiply(Avx.LoadVector256(pA + i), Avx.LoadVector256(pB + i)));
                    }
                }

                total = HorizontalSum256(Avx.Add(acc0, acc1));
            }
            else if (Sse.IsSupported && len >= 4)
            {
                Vector128<float> acc = Vector128<float>.Zero;
                int limit4 = len - 3;
                for (; i < limit4; i += 4)
                {
                    acc = Sse.Add(acc, Sse.Multiply(Sse.LoadVector128(pA + i), Sse.LoadVector128(pB + i)));
                }
                total = HorizontalSum128(acc);
            }

            for (; i < len; i++)
                total += pA[i] * pB[i];

            return total;
        }
    }

    /// <summary>
    /// Scalar reference dot product for automated SIMD numerical parity verification.
    /// </summary>
    internal static float DotProductScalar(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        double acc = 0.0;
        for (int i = 0; i < len; i++)
            acc += (double)a[i] * b[i];
        return (float)acc;
    }

    /// <summary>
    /// Hardware-accelerated sum of squares (energy) using dual-accumulator AVX2 + FMA.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SumSquares(ReadOnlySpan<float> x)
    {
        int len = x.Length;
        if (len <= 0)
            return 0f;

        fixed (float* pX = &MemoryMarshal.GetReference(x))
        {
            int i = 0;
            float total = 0f;

            if (Avx.IsSupported && len >= 8)
            {
                Vector256<float> acc0 = Vector256<float>.Zero;
                Vector256<float> acc1 = Vector256<float>.Zero;

                if (Fma.IsSupported)
                {
                    int limit16 = len - 15;
                    for (; i < limit16; i += 16)
                    {
                        Vector256<float> v0 = Avx.LoadVector256(pX + i);
                        Vector256<float> v1 = Avx.LoadVector256(pX + i + 8);
                        acc0 = Fma.MultiplyAdd(v0, v0, acc0);
                        acc1 = Fma.MultiplyAdd(v1, v1, acc1);
                    }
                    int limit8 = len - 7;
                    for (; i < limit8; i += 8)
                    {
                        Vector256<float> v0 = Avx.LoadVector256(pX + i);
                        acc0 = Fma.MultiplyAdd(v0, v0, acc0);
                    }
                }
                else
                {
                    int limit16 = len - 15;
                    for (; i < limit16; i += 16)
                    {
                        Vector256<float> v0 = Avx.LoadVector256(pX + i);
                        Vector256<float> v1 = Avx.LoadVector256(pX + i + 8);
                        acc0 = Avx.Add(acc0, Avx.Multiply(v0, v0));
                        acc1 = Avx.Add(acc1, Avx.Multiply(v1, v1));
                    }
                    int limit8 = len - 7;
                    for (; i < limit8; i += 8)
                    {
                        Vector256<float> v0 = Avx.LoadVector256(pX + i);
                        acc0 = Avx.Add(acc0, Avx.Multiply(v0, v0));
                    }
                }

                total = HorizontalSum256(Avx.Add(acc0, acc1));
            }
            else if (Sse.IsSupported && len >= 4)
            {
                Vector128<float> acc = Vector128<float>.Zero;
                int limit4 = len - 3;
                for (; i < limit4; i += 4)
                {
                    Vector128<float> v = Sse.LoadVector128(pX + i);
                    acc = Sse.Add(acc, Sse.Multiply(v, v));
                }
                total = HorizontalSum128(acc);
            }

            for (; i < len; i++)
                total += pX[i] * pX[i];

            return total;
        }
    }

    /// <summary>
    /// Vectorized weighted overlap-add accumulation: ola[i] += frame[i]; env[i] += win2[i].
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WolaAccumulate(
        Span<float> ola,
        Span<float> env,
        ReadOnlySpan<float> frame,
        ReadOnlySpan<float> win2,
        int count)
    {
        if (count <= 0)
            return;

        fixed (float* pOla = &MemoryMarshal.GetReference(ola))
        fixed (float* pEnv = &MemoryMarshal.GetReference(env))
        fixed (float* pFr = &MemoryMarshal.GetReference(frame))
        fixed (float* pWin = &MemoryMarshal.GetReference(win2))
        {
            int i = 0;
            if (Avx.IsSupported && count >= 8)
            {
                int limit8 = count - 7;
                for (; i < limit8; i += 8)
                {
                    Avx.Store(pOla + i, Avx.Add(Avx.LoadVector256(pOla + i), Avx.LoadVector256(pFr + i)));
                    Avx.Store(pEnv + i, Avx.Add(Avx.LoadVector256(pEnv + i), Avx.LoadVector256(pWin + i)));
                }
            }
            else if (Sse.IsSupported && count >= 4)
            {
                int limit4 = count - 3;
                for (; i < limit4; i += 4)
                {
                    Sse.Store(pOla + i, Sse.Add(Sse.LoadVector128(pOla + i), Sse.LoadVector128(pFr + i)));
                    Sse.Store(pEnv + i, Sse.Add(Sse.LoadVector128(pEnv + i), Sse.LoadVector128(pWin + i)));
                }
            }

            for (; i < count; i++)
            {
                pOla[i] += pFr[i];
                pEnv[i] += pWin[i];
            }
        }
    }

    /// <summary>
    /// Vectorized scale + clamp: dst[i] = clamp(src[i] * scale, minVal, maxVal).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ScaleAndClamp(ReadOnlySpan<float> src, Span<float> dst, float scale, float minVal, float maxVal)
    {
        int len = Math.Min(src.Length, dst.Length);
        if (len <= 0)
            return;

        fixed (float* pSrc = &MemoryMarshal.GetReference(src))
        fixed (float* pDst = &MemoryMarshal.GetReference(dst))
        {
            int i = 0;
            if (Avx.IsSupported && len >= 8)
            {
                Vector256<float> vScale = Vector256.Create(scale);
                Vector256<float> vMin = Vector256.Create(minVal);
                Vector256<float> vMax = Vector256.Create(maxVal);
                int limit8 = len - 7;
                for (; i < limit8; i += 8)
                {
                    Vector256<float> v = Avx.Multiply(Avx.LoadVector256(pSrc + i), vScale);
                    v = Avx.Max(vMin, Avx.Min(vMax, v));
                    Avx.Store(pDst + i, v);
                }
            }
            for (; i < len; i++)
            {
                pDst[i] = Math.Clamp(pSrc[i] * scale, minVal, maxVal);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalSum256(Vector256<float> v)
    {
        Vector128<float> lo = v.GetLower();
        Vector128<float> hi = v.GetUpper();
        return HorizontalSum128(Sse.Add(lo, hi));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalSum128(Vector128<float> v)
    {
        if (Sse3.IsSupported)
        {
            Vector128<float> h1 = Sse3.HorizontalAdd(v, v);
            Vector128<float> h2 = Sse3.HorizontalAdd(h1, h1);
            return h2.ToScalar();
        }
        Vector128<float> shuf = Sse.Shuffle(v, v, 0b_10_11_00_01);
        Vector128<float> sums = Sse.Add(v, shuf);
        shuf = Sse.MoveHighToLow(shuf, sums);
        sums = Sse.AddScalar(sums, shuf);
        return sums.ToScalar();
    }

    /// <summary>
    /// Direct Form I biquad coefficients using additive feedback convention:
    /// y[n] = B0*x[n] + B1*x[n-1] + B2*x[n-2] + A1*y[n-1] + A2*y[n-2].
    /// </summary>
    public readonly struct BiquadCoeffs
    {
        public readonly float B0, B1, B2, A1, A2;

        public BiquadCoeffs(float b0, float b1, float b2, float a1, float a2)
        {
            B0 = b0; B1 = b1; B2 = b2; A1 = a1; A2 = a2;
        }
    }

    /// <summary>
    /// Stateful 2nd-order RBJ biquad filter (Direct Form I, zero-allocation).
    /// </summary>
    public struct BiquadState
    {
        private float _x1, _x2, _y1, _y2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float x, in BiquadCoeffs c)
        {
            if (!float.IsFinite(x))
                x = 0f;

            float y = c.B0 * x + c.B1 * _x1 + c.B2 * _x2 + c.A1 * _y1 + c.A2 * _y2;
            if (!float.IsFinite(y))
            {
                _x1 = _x2 = _y1 = _y2 = 0f;
                return 0f;
            }

            if (MathF.Abs(y) < 1e-25f)
                y = 0f;

            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }

        public void Reset()
        {
            _x1 = _x2 = _y1 = _y2 = 0f;
        }
    }

    /// <summary>
    /// 2nd-order Butterworth High-Pass RBJ Biquad (Q = 1/sqrt(2), -3 dB at freqHz, 12 dB/oct rolloff).
    /// </summary>
    public static BiquadCoeffs CreateHighPassButterworth(double freqHz, double sampleRate)
    {
        double w0 = 2.0 * Math.PI * freqHz / sampleRate;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / (2.0 * (1.0 / Math.Sqrt(2.0))); // Q = 0.70710678

        double a0 = 1.0 + alpha;
        double b0 = (1.0 + cosW) * 0.5 / a0;
        double b1 = -(1.0 + cosW) / a0;
        double b2 = (1.0 + cosW) * 0.5 / a0;
        // Additive feedback convention: A1 = -a1_std/a0, A2 = -a2_std/a0
        double a1 = (2.0 * cosW) / a0;
        double a2 = -(1.0 - alpha) / a0;
        return new BiquadCoeffs((float)b0, (float)b1, (float)b2, (float)a1, (float)a2);
    }

    /// <summary>
    /// 2nd-order Constant 0 dB Peak-Gain Band-Pass RBJ Biquad (0 dB at freqHz, clean rolloff on both sides).
    /// </summary>
    public static BiquadCoeffs CreateBandPassConstantPeak(double freqHz, double q, double sampleRate)
    {
        double w0 = 2.0 * Math.PI * freqHz / sampleRate;
        double cosW = Math.Cos(w0);
        double sinW = Math.Sin(w0);
        double alpha = sinW / (2.0 * q);

        double a0 = 1.0 + alpha;
        double b0 = alpha / a0;
        double b1 = 0.0;
        double b2 = -alpha / a0;
        double a1 = (2.0 * cosW) / a0;
        double a2 = -(1.0 - alpha) / a0;
        return new BiquadCoeffs((float)b0, (float)b1, (float)b2, (float)a1, (float)a2);
    }
}
