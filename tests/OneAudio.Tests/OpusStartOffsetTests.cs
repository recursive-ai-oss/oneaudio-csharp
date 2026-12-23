using OneAudio.Opus;

using Xunit;

namespace OneAudio.Tests;

/// <summary>A granule position that starts late offsets the clock and adds no audio (RFC 7845 section 4.5).</summary>
public class OpusStartOffsetTests
{
    private static OpusStreamDecoder Open(byte[] file, bool seekable = true) => (OpusStreamDecoder)AudioDecoder.Open(
        seekable ? new MemoryStream(file) : new OggTestFiles.ForwardOnly(file), new AudioCodecRegistry().AddOgg().AddOpus());

    [Theory]
    [InlineData(480000L, 1, true)]
    [InlineData(480000L, 7, false)]
    [InlineData(1L << 50, 3, true)]
    public void Length_and_audio_ignore_the_offset(long start, int packetsPerPage, bool seekable)
    {
        using var plain = Open(OggTestFiles.Opus(packetsPerPage, 0));
        float[] expected = OggTestFiles.ReadToEnd(plain);

        using var d = Open(OggTestFiles.Opus(packetsPerPage, start), seekable);
        Assert.Equal(seekable ? plain.LengthFrames : -1, d.LengthFrames);
        Assert.Equal(expected, OggTestFiles.ReadToEnd(d));

        if (!seekable) return;
        // A seek converges rather than repeating a linear decode exactly, so the yardstick is the same seek without an offset.
        var buf = new float[960 * 2];
        var want = new float[960 * 2];
        for (long at = 0; at + 960 < d.LengthFrames; at += 7001)
        {
            d.Seek(at);
            plain.Seek(at);
            Fill(plain, want);
            Fill(d, buf);
            Assert.Equal(want, buf);
        }
    }

    private static void Fill(OpusStreamDecoder d, float[] buffer)
    {
        int done = 0, read;
        while (done < buffer.Length / 2 && (read = d.Read(buffer.AsSpan(done * 2))) > 0) done += read;
        Assert.Equal(buffer.Length / 2, done);
    }

    [Fact]
    public void Each_link_of_a_chain_has_its_own_offset()
    {
        byte[] plain = [.. OggTestFiles.Opus(4, 0, 1), .. OggTestFiles.Opus(4, 0, 2)];
        byte[] late = [.. OggTestFiles.Opus(4, 100000, 1), .. OggTestFiles.Opus(4, 777, 2)];
        using var a = Open(plain);
        using var b = Open(late);
        Assert.Equal(a.LengthFrames, b.LengthFrames);
        Assert.Equal(OggTestFiles.ReadToEnd(a), OggTestFiles.ReadToEnd(b));
    }
}
