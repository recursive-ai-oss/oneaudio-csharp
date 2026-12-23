using OneAudio.Aac;
using Xunit;

namespace OneAudio.Tests;

/// <summary>HE-AAC v2 seeking and the declaration that there is no SBR, on a generated tone in ADTS.</summary>
public class AacSignallingTests
{
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddAac().AddAdts();

    private static byte[] Tone() => File.ReadAllBytes(ContainerTestEnv.TestData("he2-tone.aac"));

    // RMS of interleaved stereo at 44100 Hz after a 4 kHz low-pass (Hann-windowed sinc).
    private static double LowBandRms(float[] x)
    {
        const int Half = 128;
        var taps = new double[2 * Half + 1];
        for (int i = -Half; i <= Half; i++)
            taps[i + Half] = (i == 0 ? 2 * 4000.0 / 44100 : Math.Sin(2 * Math.PI * 4000 / 44100 * i) / (Math.PI * i)) * (0.5 + 0.5 * Math.Cos(Math.PI * i / Half));
        double sum = 0;
        int count = 0;
        for (int at = 2 * Half; at + 2 * Half < x.Length; at++, count++)
        {
            double v = 0;
            for (int i = -Half; i <= Half; i++) v += taps[i + Half] * x[at + 2 * i];
            sum += v * v;
        }
        return Math.Sqrt(sum / count);
    }

    [Fact]
    public void ParametricStereoIsRightAfterASeek()
    {
        using var linear = AudioDecoder.Open(new MemoryStream(Tone()), Registry);
        var all = new float[(int)linear.LengthFrames * 2];
        int got = 0, n;
        while ((n = linear.Read(all.AsSpan(got))) > 0) got += n * 2;

        using var dec = AudioDecoder.Open(new MemoryStream(Tone()), Registry);
        var block = new float[2 * 8192];
        foreach (int target in new[] { 90_010, 180_020, 45_005 })
        {
            dec.Seek(target);
            int read = 0;
            while (read < 8192 && (n = dec.Read(block.AsSpan(read * 2))) > 0) read += n;
            var difference = new float[2 * 8192];
            for (int i = 0; i < difference.Length; i++) difference[i] = block[i] - all[2 * target + i];
            // Above the SBR start the noise differs after a seek; below 4 kHz the audio is that of the linear decode.
            double error = LowBandRms(difference);
            Assert.InRange(error, 0, 1e-4);
        }
    }

    [Fact]
    public void SbrPresentFlagZeroMeansNoSbr()
    {
        var packets = new List<byte[]>();
        using (var source = AdtsPacketSource.Open(new MemoryStream(Tone())))
            while (source.TryReadPacket(out var p)) packets.Add(p.Data.ToArray());
        // AAC-LC, 22050 Hz, mono; then sync extension 0x2b7, object type 5 and sbrPresentFlag 0.
        byte[] config = [0x13, 0x88, 0x56, 0xE5, 0x00];
        using var dec = new AacDecoder(new MemoryPacketSource(CodecId.Aac, packets, 0, config, 22050, 1));
        Assert.Equal(22050, dec.Format.SampleRate);
        Assert.Equal(1, dec.Format.Channels);
        Assert.False(dec.SbrActive);
        var pcm = new float[4096];
        Assert.Equal(4096, dec.Read(pcm));
    }
}
