using Xunit;

namespace OneAudio.Tests;

/// <summary>Perceptual noise substitution (ISO/IEC 14496-3 4.6.13) built bit by bit.</summary>
public class AacNoiseTests
{
    // A mono access unit whose first <paramref name="bands"/> scalefactor bands are noise of one level; 0 bands is silence.
    private static byte[] Unit(int bands)
    {
        var bytes = new List<byte>();
        int used = 0;
        void Put(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--, used++)
            {
                if (used % 8 == 0) bytes.Add(0);
                bytes[^1] |= (byte)(((value >> i) & 1) << (7 - used % 8));
            }
        }
        Put(0, 3); Put(0, 4);           // single_channel_element, tag
        Put(100, 8);                    // global_gain
        Put(0, 1); Put(0, 2); Put(0, 1); Put(bands, 6); Put(0, 1); // ics_info: one long window
        if (bands > 0)
        {
            Put(13, 4); Put(bands, 5);  // one section of the noise book
            Put(256 + 40, 9);           // the first noise energy
            Put(0, bands - 1);          // and no change after it
        }
        Put(0, 3);                      // no pulse, TNS or gain control
        Put(7, 3);                      // END
        return [.. bytes];
    }

    private static float[] Decode(List<byte[]> units)
    {
        using var dec = new Aac.AacDecoder(new MemoryPacketSource(CodecId.Aac, units, 0, new byte[] { 0x13, 0x88 }, 22050, 1), null, probeAtOpen: false);
        var pcm = new float[units.Count * 1024];
        int got = 0, n;
        while ((n = dec.Read(pcm.AsSpan(got))) > 0) got += n;
        return pcm;
    }

    // Energy of each of the first 32 DFT bins of Hann-windowed blocks of 1024.
    private static double[] Energy(float[] pcm)
    {
        var cos = Enumerable.Range(0, 1024).Select(i => Math.Cos(2 * Math.PI * i / 1024)).ToArray();
        var sin = Enumerable.Range(0, 1024).Select(i => Math.Sin(2 * Math.PI * i / 1024)).ToArray();
        var sum = new double[32];
        for (int at = 0; at + 1024 <= pcm.Length; at += 1024)
            for (int k = 0; k < sum.Length; k++)
            {
                double re = 0, im = 0;
                for (int i = 0; i < 1024; i++)
                {
                    double v = pcm[at + i] * (0.5 - 0.5 * cos[i]);
                    re += v * cos[k * i % 1024];
                    im -= v * sin[k * i % 1024];
                }
                sum[k] += re * re + im * im;
            }
        return sum;
    }

    [Fact]
    public void NoiseOfNeighbouringFramesIsUnrelated()
    {
        const int Frames = 1200;
        // Overlapped noise frames against the same frames with silence between: independent noise adds in energy.
        var together = Decode([.. Enumerable.Range(0, Frames).Select(_ => Unit(24))]);
        var apart = Decode([.. Enumerable.Range(0, 2 * Frames).Select(i => Unit(i % 2 == 0 ? 24 : 0))]);
        double[] a = Energy(together), b = Energy(apart);
        var db = a.Select((e, k) => 10 * Math.Log10(e / b[k])).ToArray();
        Console.WriteLine(string.Join(' ', db.Select(d => d.ToString("F2"))));
        Assert.All(db, d => Assert.InRange(d, -0.6, 0.6));
    }
}
