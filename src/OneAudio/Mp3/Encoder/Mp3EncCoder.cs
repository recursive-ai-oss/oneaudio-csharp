namespace OneAudio.Mp3;

/// <summary>MSB-first bit sink over a fixed byte buffer.</summary>
internal sealed class Mp3EncBitWriter
{
    private readonly byte[] _buf;
    private int _bytes;
    private ulong _acc;
    private int _accBits;

    public Mp3EncBitWriter(int capacity) => _buf = new byte[capacity];

    public long BitLength => (long)_bytes * 8 + _accBits;

    public void Clear() { _bytes = 0; _acc = 0; _accBits = 0; }

    public void Write(uint value, int bits)
    {
        if (bits == 0) return;
        _acc = (_acc << bits) | (value & (uint)((1UL << bits) - 1));
        _accBits += bits;
        while (_accBits >= 8)
        {
            _accBits -= 8;
            _buf[_bytes++] = (byte)(_acc >> _accBits);
        }
    }

    /// <summary>Pads the last byte with zero bits and returns the bytes written so far.</summary>
    public ReadOnlySpan<byte> Finish()
    {
        if (_accBits > 0) Write(0, 8 - _accBits);
        return _buf.AsSpan(0, _bytes);
    }
}

/// <summary>Everything the bitstream needs to know about one coded granule of one channel.</summary>
internal sealed class Mp3EncGranule
{
    public int BlockType;
    public bool WindowSwitching => BlockType != 0;
    public int GlobalGain, ScalefacCompress, BigValues, Count1Table, Count1Quads, Region0Count, Region1Count;
    public readonly int[] TableSelect = new int[3];
    public int BigEnd, Boundary0, Boundary1;
    public readonly int[] Sf = new int[39];
    public readonly int[] Is = new int[576];
    public int Part2Bits, HuffBits;
    public int Part23 => Part2Bits + HuffBits;
    /// <summary>Weighted dB by which the noise exceeds the allowed noise (0 = fully masked by the model).</summary>
    public double Excess;
    public double Weight;
}

/// <summary>
/// Quantization, noise shaping and Huffman coding of one granule of one channel against a bit budget.
/// The search follows the classic two-loop structure of Layer III encoders (ISO/IEC 11172-3 Annex C describes it in prose):
/// an inner loop finds the finest global gain whose Huffman code fits the budget, an outer loop raises the scalefactors of the
/// bands whose noise exceeds the allowed noise and repeats, keeping the best result.
/// </summary>
internal sealed class Mp3EncCoder
{
    private const int Inf = 1 << 20;
    private const int MaxQ = 8206; // 15 + 2^13 - 1: the largest value any table can carry

    private readonly bool _mpeg1;
    private readonly float[] _ax = new float[576];
    private readonly float[] _a34 = new float[576];
    private readonly int[] _q = new int[576];
    private readonly bool[] _neg = new bool[576];
    private readonly int[] _sf = new int[39];
    private readonly int[] _bestSf = new int[39];
    private readonly int[] _bestQ = new int[576];
    private readonly float[] _ratioDb = new float[39];
    private readonly int[] _prefix = new int[289];
    private readonly int[][] _tabPrefix = new int[32][];
    private readonly int[] _zeroPrefix = new int[289];

    // Candidate counts per band kind come from the layout; MPEG-2 scalefactor partitions are tabulated once.
    private static readonly int[][] Mpeg2Slen = new int[500][];
    private static readonly int[][] Mpeg2NrLong = new int[500][];
    private static readonly int[][] Mpeg2NrShort = new int[500][];

    private static readonly byte[] Slen1Mpeg1 = [0, 0, 0, 0, 3, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4];
    private static readonly byte[] Slen2Mpeg1 = [0, 1, 2, 3, 0, 1, 2, 3, 1, 2, 3, 1, 2, 3, 2, 3];

    static Mp3EncCoder()
    {
        // ISO/IEC 13818-3 scalefactor partitions (scalefac_compress below 500; the preflag range is not used).
        for (int sc = 0; sc < 500; sc++)
        {
            int[] slen, nl, ns;
            if (sc < 400)
            {
                slen = [(sc >> 4) / 5, (sc >> 4) % 5, (sc & 15) >> 2, sc & 3];
                nl = [6, 5, 5, 5]; ns = [9, 9, 9, 9];
            }
            else
            {
                int s = sc - 400;
                slen = [(s >> 2) / 5, (s >> 2) % 5, s % 4, 0];
                nl = [6, 5, 7, 3]; ns = [9, 9, 12, 6];
            }
            Mpeg2Slen[sc] = slen; Mpeg2NrLong[sc] = nl; Mpeg2NrShort[sc] = ns;
        }
    }

    public Mp3EncCoder(bool mpeg1)
    {
        _mpeg1 = mpeg1;
        for (int i = 1; i < 32; i++) if (Mp3EncTables.Big[i] is not null) _tabPrefix[i] = new int[289];
    }

    // ---------------------------------------------------------------------------------------------- search

    /// <summary>Codes one granule into <paramref name="g"/> using at most <paramref name="budget"/> bits (scalefactors included).</summary>
    public void Code(Mp3EncGranule g, Mp3EncLayout lay, ReadOnlySpan<float> xr, ReadOnlySpan<float> thr, int budget)
    {
        int n = 576;
        double energy = 0;
        for (int i = 0; i < n; i++)
        {
            float a = Math.Abs(xr[i]);
            _ax[i] = a;
            _neg[i] = xr[i] < 0f;
            _a34[i] = a == 0f ? 0f : MathF.Pow(a, 0.75f);
            energy += a;
        }
        Array.Clear(_sf);
        g.BlockType = lay.IsShort ? 2 : g.BlockType;
        double bestScore = double.MaxValue;
        int bestGg = 0, stale = 0;
        bool haveBest = false;
        budget = Math.Min(budget, 4095);

        if (energy == 0)
        {
            Array.Clear(_q);
            bestGg = 0;
            g.Weight = 0; g.Excess = 0;
            Array.Clear(_bestSf);
            Array.Clear(_bestQ);
            haveBest = true;
        }
        else
        {
            for (int iter = 0; iter < 14; iter++)
            {
                int part2 = Part2Bits(lay, _sf, out _);
                int huffBudget = budget - part2;
                if (huffBudget < 0) break; // the scalefactors alone no longer fit: keep the best earlier result
                int gg = SearchGain(g, lay, huffBudget);
                Quantize(lay, gg);
                double score = Evaluate(lay, gg, thr, out double maxDb);
                if (score < bestScore - 1e-9)
                {
                    bestScore = score; bestGg = gg; stale = 0; haveBest = true;
                    Array.Copy(_sf, _bestSf, _sf.Length);
                    Array.Copy(_q, _bestQ, 576);
                }
                else if (++stale >= 3) break;
                if (score <= 0) break;

                // Raise the scalefactors of the worst bands: finer steps there, paid for by a coarser global gain.
                double cut = Math.Max(0.3, 0.6 * maxDb);
                int raised = 0;
                for (int b = 0; b < lay.Bands; b++)
                {
                    int si = lay.SfIndex[b];
                    if (si < 0 || _ratioDb[b] < cut) continue;
                    int cap = SfCap(lay, si);
                    if (_sf[si] >= cap) continue;
                    _sf[si]++;
                    raised++;
                }
                if (raised == 0) break;
            }
            g.Excess = bestScore;
        }

        if (!haveBest) throw new InvalidOperationException("no quantization candidate");
        Array.Copy(_bestSf, _sf, _sf.Length);
        Array.Copy(_bestQ, _q, 576);
        Commit(g, lay, bestGg);
    }

    private static int SfCap(Mp3EncLayout lay, int sfIndex)
    {
        int sfb = lay.IsShort ? sfIndex / 3 : sfIndex;
        return sfb < (lay.IsShort ? 6 : 11) ? 15 : 7;
    }

    private int SearchGain(Mp3EncGranule g, Mp3EncLayout lay, int huffBudget)
    {
        int lo = 0, hi = 255;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            bool ok = Quantize(lay, mid) && CountQuick(g, lay) <= huffBudget;
            if (ok) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>Quantizes with the current scalefactors at global gain <paramref name="gg"/>; false if a value exceeds what the tables carry.</summary>
    private bool Quantize(Mp3EncLayout lay, int gg)
    {
        float[] inv = Mp3EncTables.StepInv34;
        bool ok = true;
        for (int b = 0; b < lay.Bands; b++)
        {
            int si = lay.SfIndex[b];
            int q = gg - 210 - (si >= 0 ? 2 * _sf[si] : 0);
            float m = inv[q + Mp3EncTables.StepBias];
            int s = lay.Start[b], e = s + lay.Width[b];
            for (int i = s; i < e; i++)
            {
                float v = _a34[i] * m + 0.4054f;
                if (v >= MaxQ + 1) { ok = false; v = MaxQ; }
                _q[i] = (int)v;
            }
        }
        return ok;
    }

    private double Evaluate(Mp3EncLayout lay, int gg, ReadOnlySpan<float> thr, out double maxDb)
    {
        float[] gain = Mp3EncTables.StepGain;
        float[] pow43 = Mp3Constants.Pow43;
        double score = 0;
        maxDb = 0;
        for (int b = 0; b < lay.Bands; b++)
        {
            int si = lay.SfIndex[b];
            int q = gg - 210 - (si >= 0 ? 2 * _sf[si] : 0);
            float step = gain[q + Mp3EncTables.StepBias];
            int s = lay.Start[b], e = s + lay.Width[b];
            float err = 0;
            for (int i = s; i < e; i++)
            {
                float d = _ax[i] - pow43[_q[i]] * step;
                err += d * d;
            }
            float t = thr[b];
            float db = 0;
            if (err > t && t > 0f) db = 10f * MathF.Log10(err / t);
            else if (err > 0f && t <= 0f) db = 60f;
            _ratioDb[b] = db;
            if (db > maxDb) maxDb = db;
            score += lay.Width[b] * (double)db;
        }
        return score;
    }

    // ---------------------------------------------------------------------------------------------- Huffman counting

    private static void Candidates(int m, Span<int> list, out int count)
    {
        count = 0;
        if (m == 0) return;
        if (m <= 1) { list[0] = 1; list[1] = 2; list[2] = 3; count = 3; }
        else if (m <= 2) { list[0] = 2; list[1] = 3; count = 2; }
        else if (m <= 3) { list[0] = 5; list[1] = 6; count = 2; }
        else if (m <= 5) { list[0] = 7; list[1] = 8; list[2] = 9; count = 3; }
        else if (m <= 7) { list[0] = 10; list[1] = 11; list[2] = 12; count = 3; }
        else if (m <= 15) { list[0] = 13; list[1] = 15; list[2] = 16; list[3] = 24; count = 4; }
        else
        {
            for (int t = 16; t < 24; t++) if (Mp3EncTables.Big[t]!.Max >= m) { list[count++] = t; break; }
            for (int t = 24; t < 32; t++) if (Mp3EncTables.Big[t]!.Max >= m) { list[count++] = t; break; }
        }
    }

    private int RegionBits(int from, int to, out int table)
    {
        table = 0;
        if (from >= to) return 0;
        int m = 0;
        for (int i = from; i < to; i++) if (_q[i] > m) m = _q[i];
        if (m == 0) return 0;
        Span<int> cand = stackalloc int[4];
        Candidates(m, cand, out int nc);
        int best = Inf;
        for (int c = 0; c < nc; c++)
        {
            var t = Mp3EncTables.Big[cand[c]]!;
            int bits = 0;
            for (int i = from; i < to; i += 2) bits += t.PairBits(_q[i], _q[i + 1]);
            if (bits < best) { best = bits; table = cand[c]; }
        }
        return best;
    }

    /// <summary>Finds the big-values/count1 split of the current quantization.</summary>
    private void Split(out int bigEnd, out int quads, out int lastNz)
    {
        lastNz = -1;
        for (int i = 575; i >= 0; i--) if (_q[i] != 0) { lastNz = i; break; }
        int hi = -1;
        for (int i = lastNz; i >= 0; i--) if (_q[i] > 1) { hi = i; break; }
        bigEnd = (hi + 2) & ~1;
        quads = 0;
        while (true)
        {
            quads = lastNz >= bigEnd ? (lastNz + 1 - bigEnd + 3) / 4 : 0;
            if (bigEnd + 4 * quads <= 576) break;
            bigEnd += 2;
        }
    }

    private int Count1Bits(int bigEnd, int quads, out int table)
    {
        int a = 0, b = 0;
        for (int k = 0; k < quads; k++)
        {
            int i = bigEnd + 4 * k;
            int v = _q[i], w = _q[i + 1], x = _q[i + 2], y = _q[i + 3];
            int idx = (v << 3) | (w << 2) | (x << 1) | y;
            int nz = v + w + x + y;
            a += Mp3EncTables.QuadA.Len[idx] + nz;
            b += Mp3EncTables.QuadB.Len[idx] + nz;
        }
        table = b < a ? 1 : 0;
        return Math.Min(a, b);
    }

    private static (int b0, int b1) Boundaries(Mp3EncGranule g, Mp3EncLayout lay, int bigEnd, int r0, int r1)
    {
        if (g.WindowSwitching)
        {
            int[] ls = lay.LongStart;
            int b0 = lay.IsShort ? lay.ShortRegion0 : ls[8];
            b0 = Math.Min(b0, bigEnd);
            return (b0, bigEnd);
        }
        int[] l = lay.LongStart;
        int x0 = Math.Min(l[Math.Min(r0 + 1, 22)], bigEnd);
        int x1 = Math.Min(Math.Max(l[Math.Min(r0 + r1 + 2, 22)], x0), bigEnd);
        return (x0, x1);
    }

    /// <summary>Huffman bits with a quick region heuristic (an upper bound of the exact optimum); fills the granule's fields.</summary>
    private int CountQuick(Mp3EncGranule g, Mp3EncLayout lay)
    {
        Split(out int bigEnd, out int quads, out _);
        int r0 = 0, r1 = 0;
        if (!g.WindowSwitching)
        {
            int[] l = lay.LongStart;
            while (r0 < 15 && l[r0 + 1] < bigEnd * 0.30) r0++;
            while (r1 < 7 && l[Math.Min(r0 + r1 + 2, 22)] < bigEnd * 0.65) r1++;
        }
        var (b0, b1) = Boundaries(g, lay, bigEnd, r0, r1);
        int bits = RegionBits(0, b0, out int t0) + RegionBits(b0, b1, out int t1) + RegionBits(b1, bigEnd, out int t2);
        bits += Count1Bits(bigEnd, quads, out int c1t);
        g.BigEnd = bigEnd; g.BigValues = bigEnd / 2; g.Count1Quads = quads; g.Count1Table = c1t;
        g.Region0Count = r0; g.Region1Count = r1; g.Boundary0 = b0; g.Boundary1 = b1;
        g.TableSelect[0] = t0; g.TableSelect[1] = t1; g.TableSelect[2] = t2;
        return bits;
    }

    /// <summary>Picks the exact cheapest region split and tables for the current quantization.</summary>
    private int CountExact(Mp3EncGranule g, Mp3EncLayout lay)
    {
        Split(out int bigEnd, out int quads, out _);
        int pairs = bigEnd / 2;
        _zeroPrefix[0] = 0;
        for (int p = 0; p < pairs; p++) _zeroPrefix[p + 1] = _zeroPrefix[p] + _q[2 * p] + _q[2 * p + 1];
        for (int t = 1; t < 32; t++)
        {
            var tab = Mp3EncTables.Big[t];
            if (tab is null) continue;
            int[] pre = _tabPrefix[t];
            pre[0] = 0;
            for (int p = 0; p < pairs; p++)
            {
                int x = _q[2 * p], y = _q[2 * p + 1];
                pre[p + 1] = pre[p] + (x > tab.Max || y > tab.Max ? Inf : tab.PairBits(x, y));
            }
        }

        int bestBits = Inf, bestR0 = 0, bestR1 = 0, bestB0 = 0, bestB1 = 0;
        int bt0 = 0, bt1 = 0, bt2 = 0;
        int rMax0 = g.WindowSwitching ? 0 : 15, rMax1 = g.WindowSwitching ? 0 : 7;
        for (int r0 = 0; r0 <= rMax0; r0++)
            for (int r1 = 0; r1 <= rMax1; r1++)
            {
                var (b0, b1) = Boundaries(g, lay, bigEnd, r0, r1);
                int bits = RegionExact(0, b0, out int t0);
                if (bits >= bestBits) continue;
                bits += RegionExact(b0, b1, out int t1);
                if (bits >= bestBits) continue;
                bits += RegionExact(b1, bigEnd, out int t2);
                if (bits < bestBits)
                {
                    bestBits = bits; bestR0 = r0; bestR1 = r1; bestB0 = b0; bestB1 = b1; bt0 = t0; bt1 = t1; bt2 = t2;
                }
            }
        int c1 = Count1Bits(bigEnd, quads, out int c1t);
        g.BigEnd = bigEnd; g.BigValues = pairs; g.Count1Quads = quads; g.Count1Table = c1t;
        g.Region0Count = bestR0; g.Region1Count = bestR1; g.Boundary0 = bestB0; g.Boundary1 = bestB1;
        g.TableSelect[0] = bt0; g.TableSelect[1] = bt1; g.TableSelect[2] = bt2;
        return bestBits + c1;
    }

    private int RegionExact(int from, int to, out int table)
    {
        table = 0;
        if (from >= to) return 0;
        int p0 = from / 2, p1 = to / 2;
        if (_zeroPrefix[p1] - _zeroPrefix[p0] == 0) return 0;
        int best = Inf;
        for (int t = 1; t < 32; t++)
        {
            int[]? pre = _tabPrefix[t];
            if (pre is null) continue;
            int bits = pre[p1] - pre[p0];
            if (bits < best) { best = bits; table = t; }
        }
        return best;
    }

    // ---------------------------------------------------------------------------------------------- scalefactors

    /// <summary>Bits the scalefactors take with the cheapest legal scalefac_compress; <paramref name="sc"/> receives it.</summary>
    public int Part2Bits(Mp3EncLayout lay, ReadOnlySpan<int> sf, out int sc)
    {
        sc = 0;
        int count = lay.SfCount;
        if (_mpeg1)
        {
            int h = lay.IsShort ? 18 : 11;
            int m1 = 0, m2 = 0;
            for (int i = 0; i < count; i++)
            {
                if (i < h) m1 = Math.Max(m1, sf[i]); else m2 = Math.Max(m2, sf[i]);
            }
            int best = Inf;
            for (int c = 0; c < 16; c++)
            {
                int s1 = Slen1Mpeg1[c], s2 = Slen2Mpeg1[c];
                if (m1 > (1 << s1) - 1 || m2 > (1 << s2) - 1) continue;
                int bits = lay.IsShort ? 18 * (s1 + s2) : 11 * s1 + 10 * s2;
                if (bits < best) { best = bits; sc = c; }
            }
            if (best == Inf) throw new InvalidOperationException("scalefactors out of range");
            return best;
        }
        else
        {
                int bestBits = Inf;
            for (int c = 0; c < 500; c++)
            {
                int[] slen = Mpeg2Slen[c];
                int[] nr = lay.IsShort ? Mpeg2NrShort[c] : Mpeg2NrLong[c];
                int pos = 0;
                bool ok = true;
                int bits = 0;
                for (int p = 0; p < 4 && ok; p++)
                {
                    int lim = (1 << slen[p]) - 1;
                    for (int k = 0; k < nr[p]; k++, pos++)
                        if (sf[pos] > lim) { ok = false; break; }
                    bits += nr[p] * slen[p];
                }
                if (ok && bits < bestBits) { bestBits = bits; sc = c; }
            }
            if (bestBits == Inf) throw new InvalidOperationException("scalefactors out of range");
            return bestBits;
        }
    }

    // ---------------------------------------------------------------------------------------------- results

    private void Commit(Mp3EncGranule g, Mp3EncLayout lay, int gg)
    {
        g.GlobalGain = gg;
        Array.Copy(_sf, g.Sf, _sf.Length);
        g.Part2Bits = Part2Bits(lay, _sf, out int sc);
        g.ScalefacCompress = sc;
        g.HuffBits = CountExact(g, lay);
        for (int i = 0; i < 576; i++) g.Is[i] = _neg[i] ? -_q[i] : _q[i];
    }

    // ---------------------------------------------------------------------------------------------- bit output

    /// <summary>Writes the scalefactors and Huffman data of a coded granule: exactly <see cref="Mp3EncGranule.Part23"/> bits.</summary>
    public void Write(Mp3EncGranule g, Mp3EncLayout lay, Mp3EncBitWriter bw)
    {
        // Scalefactors.
        int sc = g.ScalefacCompress;
        int count = lay.SfCount;
        if (_mpeg1)
        {
            int s1 = Slen1Mpeg1[sc], s2 = Slen2Mpeg1[sc];
            int h = lay.IsShort ? 18 : 11;
            for (int i = 0; i < count; i++) bw.Write((uint)g.Sf[i], i < h ? s1 : s2);
        }
        else
        {
            int[] slen = Mpeg2Slen[sc];
            int[] nr = lay.IsShort ? Mpeg2NrShort[sc] : Mpeg2NrLong[sc];
            int pos = 0;
            for (int p = 0; p < 4; p++)
                for (int k = 0; k < nr[p]; k++, pos++) bw.Write((uint)g.Sf[pos], slen[p]);
        }

        // Big values.
        int line = 0;
        for (int region = 0; region < 3; region++)
        {
            int end = region == 0 ? g.Boundary0 : region == 1 ? g.Boundary1 : g.BigEnd;
            int t = g.TableSelect[region];
            if (t == 0) { line = end; continue; }
            var tab = Mp3EncTables.Big[t]!;
            for (; line < end; line += 2)
            {
                int x = g.Is[line], y = g.Is[line + 1];
                int ax = Math.Abs(x), ay = Math.Abs(y);
                int cx = ax > 15 ? 15 : ax, cy = ay > 15 ? 15 : ay;
                int idx = cx * tab.Dim + cy;
                bw.Write(tab.Code[idx], tab.Len[idx]);
                if (tab.LinBits > 0 && ax >= 15) bw.Write((uint)(ax - 15), tab.LinBits);
                if (ax != 0) bw.Write(x < 0 ? 1u : 0u, 1);
                if (tab.LinBits > 0 && ay >= 15) bw.Write((uint)(ay - 15), tab.LinBits);
                if (ay != 0) bw.Write(y < 0 ? 1u : 0u, 1);
            }
        }

        // Count1 quadruples.
        var quad = g.Count1Table == 0 ? Mp3EncTables.QuadA : Mp3EncTables.QuadB;
        for (int k = 0; k < g.Count1Quads; k++)
        {
            int i = g.BigEnd + 4 * k;
            int v = g.Is[i], w = g.Is[i + 1], x = g.Is[i + 2], y = g.Is[i + 3];
            int idx = (Math.Abs(v) << 3) | (Math.Abs(w) << 2) | (Math.Abs(x) << 1) | Math.Abs(y);
            bw.Write(quad.Code[idx], quad.Len[idx]);
            if (v != 0) bw.Write(v < 0 ? 1u : 0u, 1);
            if (w != 0) bw.Write(w < 0 ? 1u : 0u, 1);
            if (x != 0) bw.Write(x < 0 ? 1u : 0u, 1);
            if (y != 0) bw.Write(y < 0 ? 1u : 0u, 1);
        }
    }
}
