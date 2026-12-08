namespace OneAudio.Mp3;

/// <summary>Polyphase analysis filterbank of one channel (ISO/IEC 11172-3 Annex C): 32 subbands, 32 new input samples per slot.</summary>
internal sealed class Mp3EncFilterbank
{
    private readonly float[] _x = new float[512];
    private readonly float[] _y = new float[64];
    private readonly float[] _s = new float[32];

    /// <summary>
    /// Analyses one granule (576 samples) into 18 slots of 32 subband samples, written at <c>slot * 32 + band</c>. Odd bands of odd
    /// slots are negated: the frequency inversion that undoes the decoder's (ISO/IEC 11172-3 2.4.3.4.9.3, "frequency inversion").
    /// </summary>
    public void Analyze(ReadOnlySpan<float> granule, Span<float> sb)
    {
        float[] c = Mp3EncTables.AnalysisWindow;
        float[] m = Mp3EncTables.AnalysisMatrix;
        for (int t = 0; t < 18; t++)
        {
            _x.AsSpan(0, 480).CopyTo(_x.AsSpan(32));
            var src = granule.Slice(t * 32, 32);
            for (int j = 0; j < 32; j++) _x[31 - j] = src[j];
            for (int i = 0; i < 64; i++)
            {
                float sum = 0;
                for (int j = 0; j < 8; j++) sum += c[i + 64 * j] * _x[i + 64 * j];
                _y[i] = sum;
            }
            Array.Clear(_s);
            for (int i = 0; i < 64; i++) OneAudio.Kernels.Mp3Kernels.MulAdd(_s, m.AsSpan(i * 32, 32), _y[i]);
            var dst = sb.Slice(t * 32, 32);
            if ((t & 1) == 0) _s.CopyTo(dst);
            else
                for (int k = 0; k < 32; k++) dst[k] = (k & 1) == 1 ? -_s[k] : _s[k];
        }
    }
}

/// <summary>The hybrid stage: windowed MDCT of each subband over two granules, then the encoder side of alias reduction.</summary>
internal static class Mp3EncHybrid
{
    /// <summary>
    /// Transforms one block (the previous and the current granule of subband samples) into 576 coefficients at <c>band * 18 + k</c>.
    /// Short blocks leave the three windows at <c>band * 18 + window * 6 + k</c>.
    /// </summary>
    public static void Transform(ReadOnlySpan<float> prev, ReadOnlySpan<float> cur, int blockType, Span<float> spec, Span<float> acc18, Span<float> acc6)
    {
        float[] t36 = Mp3EncTables.Mdct36, t12 = Mp3EncTables.Mdct12;
        float[][] windows = Mp3EncTables.Windows;
        Span<float> z = stackalloc float[36];
        for (int sb = 0; sb < 32; sb++)
        {
            for (int t = 0; t < 18; t++)
            {
                z[t] = prev[t * 32 + sb];
                z[18 + t] = cur[t * 32 + sb];
            }
            var outSpan = spec.Slice(sb * 18, 18);
            if (blockType == 2)
            {
                float[] w12 = windows[2];
                for (int w = 0; w < 3; w++)
                {
                    acc6.Clear();
                    for (int n = 0; n < 12; n++)
                    {
                        float v = z[6 + 6 * w + n] * w12[n];
                        if (v != 0f) OneAudio.Kernels.Mp3Kernels.MulAdd(acc6, t12.AsSpan(n * 6, 6), v);
                    }
                    acc6.CopyTo(outSpan.Slice(w * 6, 6));
                }
            }
            else
            {
                float[] win = windows[blockType == 1 ? 1 : blockType == 3 ? 3 : 0];
                acc18.Clear();
                for (int n = 0; n < 36; n++)
                {
                    float v = z[n] * win[n];
                    if (v != 0f) OneAudio.Kernels.Mp3Kernels.MulAdd(acc18, t36.AsSpan(n * 18, 18), v);
                }
                acc18.CopyTo(outSpan);
            }
        }
        if (blockType != 2)
        {
            float[] cs = Mp3EncTables.AliasCs, ca = Mp3EncTables.AliasCa;
            for (int sb = 1; sb < 32; sb++)
                for (int i = 0; i < 8; i++)
                {
                    int lo = 18 * sb - 1 - i, hi = 18 * sb + i;
                    float a = spec[lo], b = spec[hi];
                    spec[lo] = a * cs[i] + b * ca[i];
                    spec[hi] = b * cs[i] - a * ca[i];
                }
        }
    }
}
