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

    // Every frame after the first fails its checksum: reading stops there, and each search tries a number of them.
    [Fact]
    public void DamagedFramesAreNotPredicted()
    {
        using var encoder = new FlacPacketEncoder(new AudioFormat(8000, 1), new FlacEncoderSettings { BlockSize = Block });
        var samples = new int[Block];
        var file = new MemoryStream();
        file.Write("fLaC"u8);
        file.Write(encoder.GetStreamInfoBlock());
        for (int i = 0; i < 200; i++)
        {
            for (int s = 0; s < Block; s++) samples[s] = (int)(20000 * Math.Sin(0.07 * (i * Block + s)));
            encoder.WriteInteger(samples);
            while (encoder.TryReadPacket(out var packet))
            {
                byte[] frame = packet.Data.ToArray();
                if (packet.Index > 0) frame[^1] ^= 1;
                file.Write(frame);
            }
        }

        using var d = FlacFixtures.Open(file.ToArray());
        var buffer = new int[500];
        Assert.Throws<AudioFormatException>(() => { while (d.ReadInteger(buffer) > 0) { } });
        foreach (long target in new long[] { 50 * Block, 190 * Block, 10 })
        {
            try
            {
                d.Seek(target);
                d.ReadInteger(buffer);
            }
            catch (AudioFormatException) { }
        }

        Assert.True(d.FramesFailed > 20);
        // One subframe a frame, and only for the good one, each time it is read.
        Assert.InRange(d.SubframesPredicted, 1, d.FramesDecoded);
    }

    // The identification header, then one packet a frame; all after the first <paramref name="kept"/> are cut away whole.
    private sealed class CutAway(List<byte[]> packets, int kept, int cut = Block) : IPacketSource
    {
        private int _next = -1;

        public CodecId Codec => CodecId.Flac;
        public long LengthFrames => -1;
        public bool CanSeek => false;

        public bool TryReadPacket(out PacketView packet)
        {
            packet = default;
            if (++_next >= packets.Count) return false;
            packet = new PacketView(packets[_next], -1, _next == 0, 0, Block, _next <= kept ? 0 : cut);
            return true;
        }

        public void SeekToFrame(long frame, out long startFrame) => throw new NotSupportedException();

        public void Dispose() { }
    }

    // A container may state a trim longer than the frame it comes with.
    [Theory]
    [InlineData(Block)]
    [InlineData(Block + 100)]
    public void FramesTheContainerCutsAwayAreNotDecoded(int cut)
    {
        using var encoder = new FlacPacketEncoder(new AudioFormat(8000, 1), new FlacEncoderSettings { BlockSize = Block });
        List<byte[]> packets = [encoder.GetOggIdentificationPacket()];
        for (int i = 0; i < 100; i++)
        {
            encoder.WriteInteger(new int[Block]);
            while (encoder.TryReadPacket(out var packet)) packets.Add(packet.Data.ToArray());
        }
        using var d = (FlacDecoder)new AudioCodecRegistry().AddFlac().GetCodec(CodecId.Flac)
            .CreateDecoder(new CutAway(packets, kept: 3, cut), AudioLimits.Default);
        Assert.Equal(3 * Block, FlacFixtures.DecodeAll(d).Length);
        Assert.InRange(d.FramesDecoded, 3, 4);
    }

    // Whole frames with a wrong checksum: each costs a decode to find out, and a search must not try them all.
    [Fact]
    public void ASearchGivesUpOnAStreamFullOfDamagedFrames()
    {
        using var encoder = new FlacPacketEncoder(new AudioFormat(8000, 1), new FlacEncoderSettings { BlockSize = Block });
        var file = new MemoryStream();
        file.Write("fLaC"u8);
        file.Write(encoder.GetStreamInfoBlock());
        var samples = new int[Block];
        encoder.WriteInteger(samples);
        encoder.WriteInteger(samples);
        Assert.True(encoder.TryReadPacket(out var good));
        byte[] damaged = good.Data.ToArray();
        file.Write(damaged);
        damaged[^1] ^= 1;
        for (int i = 0; i < 5000; i++) file.Write(damaged);

        using var d = FlacFixtures.Open(file.ToArray());
        Assert.Throws<AudioFormatException>(() => d.Seek(500_000));
        Assert.InRange(d.FramesFailed, 1, 70);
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

    // A search counts positions from the first frame's number, and must not take another frame for the first.
    [Fact]
    public void ADamagedFirstFrameDoesNotShiftSeeks()
    {
        byte[] file = Stream(0);
        int[] all;
        using (var linear = FlacFixtures.Open(file)) all = FlacFixtures.DecodeAll(linear);
        int second = 4 + 38 + 8; // "fLaC", STREAMINFO, padding
        file[second + 100] ^= 1;
        using var d = FlacFixtures.Open(file);
        d.Seek(all.Length / 2);
        var got = new int[500];
        Assert.Equal(500, d.ReadInteger(got));
        Assert.Equal(all.AsSpan(all.Length / 2, 500), got.AsSpan());
    }
}
