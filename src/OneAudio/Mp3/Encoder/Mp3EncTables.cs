namespace OneAudio.Mp3;

/// <summary>A Layer III Huffman code table seen from the encoder: code length and value per symbol, indexed <c>x * dimension + y</c>.</summary>
internal sealed class Mp3HuffEnc
{
    public readonly byte[] Len;
    public readonly uint[] Code;
    public readonly int Dim;
    public readonly int LinBits;
    /// <summary>Largest magnitude the table can carry: <c>dimension - 1</c>, or <c>15 + 2^linbits - 1</c> for the escape tables.</summary>
    public readonly int Max;
    public readonly int Number;

    public Mp3HuffEnc(int number, uint[] entries, int dim, int linBits)
    {
        Number = number;
        Dim = dim;
        LinBits = linBits;
        Len = new byte[entries.Length];
        Code = new uint[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            Len[i] = (byte)(entries[i] >> 20);
            Code[i] = entries[i] & 0xFFFFF;
        }
        Max = dim == 16 ? (linBits > 0 ? 15 + (1 << linBits) - 1 : 15) : dim - 1;
    }

    /// <summary>Bits for one (x, y) pair of magnitudes including sign bits and escape bits; callers have checked both against <see cref="Max"/>.</summary>
    public int PairBits(int x, int y)
    {
        int ax = x > 15 ? 15 : x, ay = y > 15 ? 15 : y;
        int bits = Len[ax * Dim + ay];
        if (x != 0) bits++;
        if (y != 0) bits++;
        if (LinBits > 0)
        {
            if (x >= 15) bits += LinBits;
            if (y >= 15) bits += LinBits;
        }
        return bits;
    }
}

/// <summary>Constant tables of the encoder: filterbank windows and bases, Huffman code books, rate tables.</summary>
internal static class Mp3EncTables
{
    /// <summary>Analysis window C[i] = D[i] / 32 (ISO/IEC 11172-3 Annex C, relation between the analysis and synthesis windows).</summary>
    public static readonly float[] AnalysisWindow = BuildAnalysisWindow();

    /// <summary>Analysis matrixing, row per input index i (0..63), column per subband k: cos((2k+1)(i-16)pi/64).</summary>
    public static readonly float[] AnalysisMatrix = BuildAnalysisMatrix();

    /// <summary>Forward long-block MDCT basis, row per input n (0..35) of 18 coefficients, scaled by 2/18 so that the decoder's unscaled IMDCT with windowed overlap-add restores unit gain.</summary>
    public static readonly float[] Mdct36 = BuildMdct(36, 18);

    /// <summary>Forward short-block MDCT basis, row per input n (0..11) of 6 coefficients, scaled by 2/6.</summary>
    public static readonly float[] Mdct12 = BuildMdct(12, 6);

    /// <summary>The four window shapes: normal, start, short, stop (same order as the decoder).</summary>
    public static readonly float[][] Windows = Mp3Constants.Windows;

    /// <summary>Encoder alias-reduction butterflies: the transpose of the decoder's rotation.</summary>
    public static readonly float[] AliasCs = Mp3Constants.AliasCs;
    public static readonly float[] AliasCa = Mp3Constants.AliasCa;

    /// <summary>2^(-3q/16) for quantizer step exponent q in quarter steps, at index q + <see cref="StepBias"/>.</summary>
    public static readonly float[] StepInv34 = BuildStepInv34();
    public const int StepBias = 400;

    /// <summary>2^(q/4) at index q + <see cref="StepBias"/>.</summary>
    public static readonly float[] StepGain = BuildStepGain();

    public static readonly Mp3HuffEnc?[] Big = BuildBig();
    public static readonly Mp3HuffEnc QuadA = new(100, Mp3Tables.HuffA, 0, 0);
    public static readonly Mp3HuffEnc QuadB = new(101, Mp3Tables.HuffB, 0, 0);

    public static readonly int[] Mpeg1Bitrates = [32000, 40000, 48000, 56000, 64000, 80000, 96000, 112000, 128000, 160000, 192000, 224000, 256000, 320000];
    public static readonly int[] Mpeg2Bitrates = [8000, 16000, 24000, 32000, 40000, 48000, 56000, 64000, 80000, 96000, 112000, 128000, 144000, 160000];

    /// <summary>Index into <c>Mp3Tables.LongBands</c> and <c>ShortBands</c> for a supported sampling rate.</summary>
    public static int BandIndex(int rate) => rate switch
    {
        16000 => 3, 22050 => 4, 24000 => 5, 32000 => 6, 44100 => 7, 48000 => 8, _ => -1,
    };

    /// <summary>The two-bit sampling-rate field of the frame header.</summary>
    public static int RateField(int rate) => rate switch
    {
        44100 or 22050 => 0, 48000 or 24000 => 1, 32000 or 16000 => 2, _ => -1,
    };

    private static float[] BuildAnalysisWindow()
    {
        var t = new float[512];
        for (int i = 0; i < 512; i++) t[i] = Mp3Tables.SynthesisWindow65536[i] / 65536f / 32f;
        return t;
    }

    private static float[] BuildAnalysisMatrix()
    {
        var t = new float[64 * 32];
        for (int i = 0; i < 64; i++)
            for (int k = 0; k < 32; k++)
                t[i * 32 + k] = (float)Math.Cos((2 * k + 1) * (i - 16) * Math.PI / 64);
        return t;
    }

    private static float[] BuildMdct(int n, int m)
    {
        var t = new float[n * m];
        double scale = 2.0 / m;
        for (int i = 0; i < n; i++)
            for (int k = 0; k < m; k++)
                t[i * m + k] = (float)(scale * Math.Cos(Math.PI / (2 * n) * (2 * i + 1 + m) * (2 * k + 1)));
        return t;
    }

    private static float[] BuildStepInv34()
    {
        var t = new float[StepBias + 128];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, -3.0 * (i - StepBias) / 16.0);
        return t;
    }

    private static float[] BuildStepGain()
    {
        var t = new float[StepBias + 128];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, (i - StepBias) / 4.0);
        return t;
    }

    private static Mp3HuffEnc?[] BuildBig()
    {
        var t = new Mp3HuffEnc?[32];
        t[1] = new(1, Mp3Tables.Huff1, 2, 0);
        t[2] = new(2, Mp3Tables.Huff2, 3, 0);
        t[3] = new(3, Mp3Tables.Huff3, 3, 0);
        t[5] = new(5, Mp3Tables.Huff5, 4, 0);
        t[6] = new(6, Mp3Tables.Huff6, 4, 0);
        t[7] = new(7, Mp3Tables.Huff7, 6, 0);
        t[8] = new(8, Mp3Tables.Huff8, 6, 0);
        t[9] = new(9, Mp3Tables.Huff9, 6, 0);
        t[10] = new(10, Mp3Tables.Huff10, 8, 0);
        t[11] = new(11, Mp3Tables.Huff11, 8, 0);
        t[12] = new(12, Mp3Tables.Huff12, 8, 0);
        t[13] = new(13, Mp3Tables.Huff13, 16, 0);
        t[15] = new(15, Mp3Tables.Huff15, 16, 0);
        int[] lin16 = [1, 2, 3, 4, 6, 8, 10, 13];
        int[] lin24 = [4, 5, 6, 7, 8, 9, 11, 13];
        for (int i = 0; i < 8; i++)
        {
            t[16 + i] = new(16 + i, Mp3Tables.Huff16, 16, lin16[i]);
            t[24 + i] = new(24 + i, Mp3Tables.Huff24, 16, lin24[i]);
        }
        return t;
    }
}
