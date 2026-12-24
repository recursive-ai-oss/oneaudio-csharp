using OneAudio.Flac;
using Xunit;

namespace OneAudio.Tests;

/// <summary>A seek must not decode all that lies before its target.</summary>
public class FlacSeekWorkTests
{
    private const int Block = 192, Frames = 2000;

    // A stream that does not state its length, from frame <paramref name="first"/> on, as a live capture may be cut.
    private static byte[] Stream(int first)
    {
        using var encoder = new FlacPacketEncoder(new AudioFormat(8000, 1), new FlacEncoderSettings { BlockSize = Block });
        var random = new Random(1);
        var samples = new int[Block];
        var file = new MemoryStream();
        file.Write("fLaC"u8);
        byte[] info = encoder.GetStreamInfoBlock();
        info[0] = 0; // not the last block
        file.Write(info);
        file.Write([0x81, 0, 0, 4, 0, 0, 0, 0]); // padding, as the last one
        for (int i = 0; i < Frames; i++)
        {
            for (int s = 0; s < Block; s++) samples[s] = random.Next(-30000, 30000);
            encoder.WriteInteger(samples);
            while (encoder.TryReadPacket(out var packet))
                if (packet.Index >= first) file.Write(packet.Data.Span);
        }
        return file.ToArray();
    }

    private static void CheckSeek(FlacDecoder d, int[] all, long target, int most)
    {
        long before = d.FramesDecoded;
        d.Seek(target);
        Assert.InRange(d.FramesDecoded - before, 0, most);
        var got = new int[500];
        int n = d.ReadInteger(got);
        Assert.Equal((int)Math.Min(500, all.Length - target), n);
        Assert.Equal(all.AsSpan((int)target, n), got.AsSpan(0, n));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(700, false)]
    [InlineData(0, true)]
    public void SeekingDecodesFewFrames(int first, bool ogg)
    {
        byte[] file = Stream(first);
        if (ogg) file = FlacFixtures.ToOgg(file);
        int[] all;
        using (var linear = FlacFixtures.Open(file)) all = FlacFixtures.DecodeAll(linear);
        using var d = FlacFixtures.Open(file);
        foreach (long target in new long[] { all.Length - 700, 100, all.Length / 2 + 5, all.Length / 3, all.Length - 1 })
            CheckSeek(d, all, target, 60);
    }
}
