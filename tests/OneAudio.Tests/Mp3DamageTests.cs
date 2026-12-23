using System.Buffers.Binary;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Damaged, joined and tagged MP3 files built from the small committed encodes.</summary>
public class Mp3DamageTests
{
    private const int Spf = 1152, Channels = 2;

    // The audio frames of an MPEG-1 file, without its Info frame.
    private static List<byte[]> Frames(string name)
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "mp3", name));
        int[] kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        var frames = new List<byte[]>();
        int at = 0;
        while (at + 4 <= data.Length && data[at] == 0xFF)
        {
            int rate = ((data[at + 2] >> 2) & 3) switch { 0 => 44100, 1 => 48000, _ => 32000 };
            int length = 144000 * kbps[data[at + 2] >> 4] / rate + ((data[at + 2] >> 1) & 1);
            frames.Add(data[at..Math.Min(data.Length, at + length)]);
            at += length;
        }
        frames.RemoveAt(0);
        return frames;
    }

    private static byte[] Join(IEnumerable<byte[]> parts) => parts.SelectMany(p => p).ToArray();

    private static float[] Decode(byte[] file) => Mp3TestEnv.DecodeAll(new MemoryStream(file), out _);

    [Theory]
    [InlineData(6, false)]
    [InlineData(6, true)]
    [InlineData(-6, false)]
    public void DamagedFrameLeavesSilenceInItsPlace(int which, bool onlyTheRate)
    {
        var frames = Frames("small_44100_2_joint.mp3");
        var whole = Decode(Join(frames));
        int k = which < 0 ? frames.Count + which : which;
        var damaged = frames.ToList();
        damaged[k] = onlyTheRate ? (byte[])frames[k].Clone() : new byte[frames[k].Length];
        if (onlyTheRate) damaged[k][2] ^= 0x04; // 44100 becomes 48000
        var file = Join(damaged);
        var pcm = Decode(file);

        int n = Spf * Channels;
        Assert.Equal(whole.Length, pcm.Length);
        Assert.Equal(whole[..(k * n)], pcm[..(k * n)]);
        Assert.All(pcm[(k * n)..((k + 1) * n)], s => Assert.Equal(0f, s));
        Assert.Equal(whole[((k + 4) * n)..], pcm[((k + 4) * n)..]);

        using var dec = AudioDecoder.Open(new MemoryStream(file), Mp3TestEnv.Registry);
        Assert.Equal(whole.Length / Channels, dec.LengthFrames);
        var buffer = new float[500 * Channels];
        foreach (int target in new[] { (k + 4) * Spf, k * Spf + 100, (k - 1) * Spf, 0 })
        {
            dec.Seek(target);
            int read = dec.Read(buffer);
            Assert.Equal(pcm.AsSpan(target * Channels, read * Channels).ToArray(), buffer[..(read * Channels)]);
        }
    }

    [Fact]
    public void ApeTagWithOnlyAFooterKeepsTheLastFrame()
    {
        var frames = Frames("small_44100_2_joint.mp3");
        var tag = new byte[100];
        "ARTIST"u8.CopyTo(tag.AsSpan(8));
        "APETAGEX"u8.CopyTo(tag.AsSpan(68));
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(80), 100);
        Assert.Equal(Decode(Join(frames)), Decode(Join([.. frames, tag])));
    }

    [Fact]
    public void TagBetweenTwoStreamsAddsNoSilence()
    {
        var frames = Frames("small_44100_2_joint.mp3");
        var id3 = new byte[310];
        "ID3\u0004\0\0\0\0\u0002\u002c"u8.CopyTo(id3);
        var pcm = Decode(Join([.. frames, id3, .. frames]));
        Assert.Equal(2 * frames.Count * Spf * Channels, pcm.Length);
    }

    [Fact]
    public void ChangeOfSampleRateEndsAsUnsupported()
    {
        var first = Frames("small_44100_2_joint.mp3");
        var whole = Decode(Join(first));
        using var dec = AudioDecoder.Open(new MemoryStream(Join([.. first, .. Frames("small_48000_2_stereo.mp3")])), Mp3TestEnv.Registry);
        var pcm = new float[whole.Length + 4096];
        int got = 0, n;
        var error = Assert.Throws<UnsupportedAudioFormatException>(() =>
        {
            while ((n = dec.Read(pcm.AsSpan(got))) > 0) got += n * Channels;
        });
        Assert.Contains("sampling rate", error.Message);
        Assert.Equal(whole, pcm[..got]);
    }
}
