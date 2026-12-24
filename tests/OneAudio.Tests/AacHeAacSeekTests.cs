using OneAudio.Aac;
using OneAudio.Mp4;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Seeking in HE-AAC streams that begin between two SBR headers, as a cut from a longer stream does.</summary>
public class AacHeAacSeekTests
{
    private static (List<byte[]> Units, byte[] Config, int Rate) Cut(IPacketSource source, int drop)
    {
        using (source)
        {
            var units = new List<byte[]>();
            while (source.TryReadPacket(out var p)) units.Add(p.Data.ToArray());
            return (units[drop..], source.CodecConfig.ToArray(), source.SampleRate);
        }
    }

    private static float[] ReadAt(AacDecoder d, long target, int frames)
    {
        d.Seek(target);
        var buf = new float[frames * d.Format.Channels];
        Assert.Equal(frames, d.Read(buf));
        return buf;
    }

    // Level of the range above the core's Nyquist frequency, which only SBR fills, over one SBR frame. The noise SBR
    // adds does not repeat after a seek, so levels are compared, not samples.
    private static double HighBandLevel(ReadOnlySpan<float> samples, int channels)
    {
        const int N = 2048;
        Span<double> cos = stackalloc double[N];
        for (int i = 0; i < N; i++) cos[i] = Math.Cos(2 * Math.PI * i / N);
        double energy = 1e-12;
        for (int c = 0; c < channels; c++)
            for (int bin = N / 4 + 16; bin < N / 2; bin++)
            {
                double re = 0, im = 0;
                for (int i = 0; i < N; i++)
                {
                    double v = samples[i * channels + c] * (0.5 - 0.5 * cos[i]);
                    int phase = bin * i % N;
                    re += v * cos[phase];
                    im -= v * cos[(phase + 3 * N / 4) % N];
                }
                energy += re * re + im * im;
            }
        return 10 * Math.Log10(energy);
    }

    // The largest level difference from a linear decode, in dB. The first SBR frame after the seek is left out: its
    // filter bank history is rebuilt, not identical.
    private static double LevelErrorDb(float[] got, float[] linear, long target, int channels)
    {
        double worst = 0;
        for (int at = 2048; at + 2048 <= got.Length / channels; at += 2048)
        {
            var want = linear.AsSpan((int)(target + at) * channels, 2048 * channels);
            double diff = HighBandLevel(got.AsSpan(at * channels), channels) - HighBandLevel(want, channels);
            worst = Math.Max(worst, Math.Abs(diff));
        }
        return worst;
    }

    private static float[] Linear(AacDecoder d)
    {
        var all = new float[d.LengthFrames * d.Format.Channels];
        Assert.Equal(d.LengthFrames, d.Read(all));
        return all;
    }

    // Seeks forwards, backwards and, with a fresh decoder, straight to each target.
    private static double Worst(Func<AacDecoder> open, long[] targets)
    {
        float[] linear;
        using (var d = open()) linear = Linear(d);
        double worst = 0;
        using var reused = open();
        foreach (long target in targets.Concat(targets.Reverse()))
        {
            using var fresh = open();
            foreach (var d in new[] { fresh, reused })
                worst = Math.Max(worst, LevelErrorDb(ReadAt(d, target, 8192), linear, target, d.Format.Channels));
        }
        return worst;
    }

    // Mono HE-AAC built here: white noise from the AAC-LC encoder with a hand-written SBR payload in each access unit.
    // Every HeaderEvery-th unit carries the header and envelopes coded on their own; the units between code theirs as
    // "unchanged since the last unit". From unit Change on, the header has a higher start frequency.
    private const int Units = 240, HeaderEvery = 40, Change = 120;
    private static readonly byte[] ExplicitSbr = [0x2b, 0x8a, 0x08]; // SBR over a mono 22.05 kHz core

    private static List<byte[]> Synthetic(int drop)
    {
        var encoder = new AacEncoder(22050, 1);
        var random = new Random(1);
        var pcm = new float[AacEncoder.FrameLength];
        var units = new List<byte[]>();
        while (units.Count < Units)
        {
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (float)(random.NextDouble() - 0.5) * 0.3f;
            encoder.Write(pcm);
            while (units.Count < Units && encoder.TryReadPacket(out var packet)) units.Add(WithSbr(packet.Data.Span, units.Count));
        }
        return units[drop..];
    }

    private static (int Bands, int NoiseBands) Bands(int startFrequency)
    {
        var bands = new SbrBands();
        Assert.True(bands.Reset(new SbrHeader { AmpResolution = 1, StartFreq = startFrequency, StopFreq = 9 }, 44100));
        return (bands.NSfb[1], bands.NNoise);
    }

    // Puts a fill element with sbr_extension_data (ISO/IEC 14496-3, 4.4.2.8) before the END element of an access unit.
    private static byte[] WithSbr(ReadOnlySpan<byte> unit, int index)
    {
        var bits = new List<bool>();
        foreach (byte b in unit)
            for (int i = 7; i >= 0; i--) bits.Add((b >> i & 1) != 0);
        int end = bits.LastIndexOf(true) - 2; // END is 111, followed only by zero padding
        bits.RemoveRange(end, bits.Count - end);

        void Put(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i & 1) != 0);
        }

        const int Bytes = 24;
        Put(6, 3); Put(15, 4); Put(Bytes - 14, 8); // FIL with an escaped count
        int stop = bits.Count + Bytes * 8;
        Put(13, 4); // EXT_SBR_DATA
        bool header = index % HeaderEvery == 0;
        int startFrequency = index < Change ? 5 : 9;
        Put(header ? 1 : 0, 1);
        if (header)
        {
            Put(1, 1); Put(startFrequency, 4); Put(9, 4); Put(0, 3); // amp_res, start_freq, stop_freq, xover_band
            Put(0, 4); // reserved, no extra fields
        }
        Put(0, 1); // no extra data
        Put(0, 2); Put(0, 2); Put(1, 1); // FIXFIX, one envelope, high frequency resolution
        Put(header ? 0 : 3, 2); // envelope and noise floor coded along frequency, or along time
        if (header)
        {
            var (bands, noiseBands) = Bands(startFrequency);
            Put(0, 2 * noiseBands); // no inverse filtering
            Put(24 + index / HeaderEvery, 7); // envelope start value
            Put(0, 2 * (bands - 1)); // the same in every band
            Put(30, 5); // noise floor far down
        }
        // Everything left is zero: differences of nothing, no sinusoids, no extension.
        while (bits.Count < stop) bits.Add(false);
        Put(7, 3);

        var result = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) result[i >> 3] |= (byte)(0x80 >> (i & 7));
        return result;
    }

    // Cut between two headers. Targets lie before the first header, just after one, just before the next, on both sides
    // of the header change, and far into the stream for a decoder that has read nothing yet.
    [Fact]
    public void SeekingInAStreamThatStartsBetweenTwoSbrHeadersMatchesALinearDecode()
    {
        const int Drop = 7;
        var units = Synthetic(Drop);
        AacDecoder Open() => new(new AacPacketList(units, ExplicitSbr, 22050), null, probeAtOpen: false);
        var targets = new[] { 10, 42, 70, 100, 115, 125, 150, 170, 215 }.Select(u => (u - Drop) * 2048L + 333).ToArray();
        double worst = Worst(Open, targets);
        Assert.True(worst < 2, $"worst high band level error after a seek: {worst:F1} dB");
    }

    // ISO/IEC 14496-26 stereo SBR with a header every 23 access units from unit 377 on (skipped when not fetched).
    [Fact]
    public void SeekingFindsTheSbrHeaderInACutConformanceStream()
    {
        var (units, config, rate) = Cut(Mp4PacketSource.Open(File.OpenRead(AacTestEnv.Mp4("al_sbr_cm_48_2"))), 380);
        AacDecoder Open() => new(new AacPacketList(units, config, rate), null);
        var targets = new List<long>();
        for (long unit = 30; unit < units.Count - 8; unit += 29) targets.Add(unit * 2048 + 333);
        double worst = Worst(Open, [.. targets]);
        Assert.True(worst < 2, $"worst high band level error after a seek: {worst:F1} dB");
    }
}
