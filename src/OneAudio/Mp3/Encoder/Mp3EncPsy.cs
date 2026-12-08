namespace OneAudio.Mp3;

/// <summary>
/// Scalefactor-band layout of one block kind (long or short) at one sampling rate, in the order the coefficients are coded
/// (short blocks: band, then window, then line). Also carries the per-band psychoacoustic constants.
/// </summary>
internal sealed class Mp3EncLayout
{
    public readonly bool IsShort;
    public readonly int Bands;
    public readonly int[] Start;
    public readonly int[] Width;
    /// <summary>Index into the scalefactor array, or -1 for the top band that has no scalefactor.</summary>
    public readonly int[] SfIndex;
    public readonly int[] Window;
    public readonly int SfCount;
    /// <summary>Region boundaries of long blocks: the long band starts (22 bands plus the end).</summary>
    public readonly int[] LongStart;
    /// <summary>Mid-band Bark value and Bark width of each band.</summary>
    public readonly float[] Bark;
    public readonly float[] BarkWidth;
    /// <summary>Energy a sine of the absolute threshold of hearing produces per line, at the band centre.</summary>
    public readonly float[] AthLine;
    /// <summary>Spreading of masking from band j onto band b, in the same group (window), weighted by the masker's Bark width.</summary>
    public readonly float[] Spread;
    /// <summary>Line range [first, end) of each band in per-window frequency units (0..576 long, 0..192 short), for the low-pass.</summary>
    public readonly int[] FreqStart;
    /// <summary>Short blocks: where the first of the two Huffman regions ends (three windows of the first three bands).</summary>
    public readonly int ShortRegion0;

    public Mp3EncLayout(bool isShort, int bandIdx, int rate)
    {
        IsShort = isShort;
        int[] longB = Mp3Tables.LongBands[bandIdx];
        LongStart = longB;
        if (!isShort)
        {
            Bands = 22;
            Start = new int[Bands]; Width = new int[Bands]; SfIndex = new int[Bands]; Window = new int[Bands]; FreqStart = new int[Bands];
            for (int b = 0; b < Bands; b++)
            {
                Start[b] = longB[b]; Width[b] = longB[b + 1] - longB[b]; SfIndex[b] = b < 21 ? b : -1; Window[b] = 0; FreqStart[b] = longB[b];
            }
            SfCount = 21;
        }
        else
        {
            int[] shortB = Mp3Tables.ShortBands[bandIdx];
            Bands = 39;
            Start = new int[Bands]; Width = new int[Bands]; SfIndex = new int[Bands]; Window = new int[Bands]; FreqStart = new int[Bands];
            for (int sfb = 0; sfb < 13; sfb++)
            {
                int w = shortB[sfb + 1] - shortB[sfb];
                for (int win = 0; win < 3; win++)
                {
                    int b = sfb * 3 + win;
                    Start[b] = 3 * shortB[sfb] + win * w; Width[b] = w; SfIndex[b] = sfb < 12 ? b : -1; Window[b] = win; FreqStart[b] = shortB[sfb];
                }
            }
            SfCount = 36;
            ShortRegion0 = 3 * shortB[3];
        }

        Bark = new float[Bands]; BarkWidth = new float[Bands]; AthLine = new float[Bands];
        double lineHz = rate / 2.0 / (isShort ? 192 : 576);
        for (int b = 0; b < Bands; b++)
        {
            int f0 = FreqStart[b], f1 = f0 + Width[b];
            double lo = f0 * lineHz, hi = f1 * lineHz, mid = 0.5 * (lo + hi);
            Bark[b] = (float)BarkOf(mid);
            BarkWidth[b] = (float)Math.Max(0.05, BarkOf(hi) - BarkOf(lo));
            double ath = Math.Min(AthDb(Math.Max(mid, 20.0)), 40.0);
            AthLine[b] = (float)Math.Pow(10.0, (ath - 96.0) / 10.0);
        }
        Spread = new float[Bands * Bands];
        for (int b = 0; b < Bands; b++)
            for (int j = 0; j < Bands; j++)
            {
                if (Window[b] != Window[j]) continue;
                double dz = Bark[b] - Bark[j];
                Spread[b * Bands + j] = (float)(BarkWidth[j] * Math.Pow(10.0, SpreadDb(dz) / 10.0));
            }
    }

    /// <summary>Bark scale (Zwicker and Terhardt's analytic approximation).</summary>
    public static double BarkOf(double hz) => 13.0 * Math.Atan(0.00076 * hz) + 3.5 * Math.Atan((hz / 7500.0) * (hz / 7500.0));

    /// <summary>Schroeder, Atal and Hall's spreading function in dB for a Bark distance from masker to maskee.</summary>
    public static double SpreadDb(double dz)
    {
        double x = dz + 0.474;
        return 15.81 + 7.5 * x - 17.5 * Math.Sqrt(1.0 + x * x);
    }

    /// <summary>Terhardt's approximation of the threshold in quiet in dB SPL.</summary>
    public static double AthDb(double hz)
    {
        double k = hz / 1000.0;
        return 3.64 * Math.Pow(k, -0.8) - 6.5 * Math.Exp(-0.6 * (k - 3.3) * (k - 3.3)) + 0.001 * Math.Pow(k, 4);
    }
}

/// <summary>
/// Allowed-noise model: a Johnston-style estimate (spreading across the Bark scale, a tonality-dependent offset from the
/// spectral flatness of the band, a floor at the threshold in quiet), computed from the MDCT spectrum itself.
/// </summary>
internal static class Mp3EncPsy
{
    /// <summary>
    /// Fills <paramref name="thr"/> with the noise energy each band may carry. <paramref name="pe"/> is a perceptual-entropy
    /// estimate of the bits the granule needs to stay under that threshold.
    /// </summary>
    public static void Thresholds(Mp3EncLayout lay, ReadOnlySpan<float> xr, Span<float> thr, Span<float> rho, out double pe)
    {
        int nb = lay.Bands;
        for (int b = 0; b < nb; b++)
        {
            int s = lay.Start[b], w = lay.Width[b];
            float e = 0;
            for (int i = s; i < s + w; i++) e += xr[i] * xr[i];
            rho[b] = e / w;
        }
        pe = 0;
        for (int b = 0; b < nb; b++)
        {
            int s = lay.Start[b], w = lay.Width[b];
            if (rho[b] <= 0f) { thr[b] = lay.AthLine[b] * w; continue; }

            // Masking energy density spread onto this band from every band of the same window.
            float dens = 0;
            int row = b * nb;
            for (int j = 0; j < nb; j++) dens += rho[j] * lay.Spread[row + j];

            // Tonality from the flatness of the band's own lines (extended by two lines each side for narrow long bands).
            int lo = s, hi = s + w;
            if (!lay.IsShort && w < 8) { lo = Math.Max(0, lo - 2); hi = Math.Min(576, hi + 2); }
            double sumE = 0, sumLog = 0;
            for (int i = lo; i < hi; i++)
            {
                double e = (double)xr[i] * xr[i] + 1e-12;
                sumE += e; sumLog += Math.Log(e);
            }
            int n = hi - lo;
            double sfmDb = 10.0 * (sumLog / n - Math.Log(sumE / n)) / Math.Log(10.0);
            double alpha = Math.Clamp(sfmDb / -60.0, 0.0, 1.0);
            double offsetDb = alpha * (14.5 + lay.Bark[b]) + (1.0 - alpha) * 5.5;
            double t = dens * Math.Pow(10.0, -offsetDb / 10.0) * w;
            double floor = lay.AthLine[b] * w;
            if (t < floor) t = floor;
            thr[b] = (float)t;
            double ratio = Math.Sqrt(rho[b] / (t / w));
            pe += w * Math.Log2(1.0 + ratio);
        }
    }

    /// <summary>Perceptual entropy of a spectrum against a given threshold (bits to code it under that noise).</summary>
    public static double Entropy(Mp3EncLayout lay, ReadOnlySpan<float> xr, ReadOnlySpan<float> thr)
    {
        double pe = 0;
        for (int b = 0; b < lay.Bands; b++)
        {
            int s = lay.Start[b], w = lay.Width[b];
            float e = 0;
            for (int i = s; i < s + w; i++) e += xr[i] * xr[i];
            if (e <= 0f || thr[b] <= 0f) continue;
            pe += w * Math.Log2(1.0 + Math.Sqrt(e / thr[b]));
        }
        return pe;
    }
}
