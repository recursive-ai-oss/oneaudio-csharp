using OneAudio.Opus;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Packets whose sound a link's positions cut away are not decoded.</summary>
public class OpusDiscardedWorkTests
{
    private const int Frame = 960, Packets = 200;

    private static readonly List<byte[]> Audio =
        [.. Enumerable.Range(0, Packets).Select(i => OpusDecoderTests.RandomPacket(0xF8, 90, 500 + i))];

    // One link with all its audio on the last page, or a page after every 50 packets before it.
    private static byte[] Link(uint serial, int preSkip, long end, bool onePage = true)
    {
        List<byte[]> packets = [ListPacketSource.Head(1, preSkip), ListPacketSource.Tags(), .. Audio];
        List<long> granules = [0, 0, .. Enumerable.Range(1, Packets).Select(i => (long)i * Frame)];
        granules[^1] = end;
        HashSet<int> breaks = onePage ? [1] : [1, 51, 101, 151];
        return new OggBuilder().AddStream(serial, packets, granules, maxBody: 1 << 20, pageBreakAfter: breaks).ToArray();
    }

    private static (float[] Sound, long Decoded) Read(byte[] file, bool seekable)
    {
        using var d = (OpusStreamDecoder)AudioDecoder.Open(
            seekable ? new MemoryStream(file) : new OggTestFiles.ForwardOnly(file), new AudioCodecRegistry().AddOgg().AddOpus());
        return (OggTestFiles.ReadToEnd(d), d.PacketsDecoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinksThatGiveOutNothingAreNotDecoded(bool seekable)
    {
        byte[] file = [.. Enumerable.Range(1, 10).SelectMany(i => Link((uint)i, 312, 312))];
        var (sound, decoded) = Read(file, seekable);
        Assert.Empty(sound);
        Assert.Equal(0, decoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PacketsPastTheEndOfALinkAreNotDecoded(bool seekable)
    {
        var (all, _) = Read(Link(1, 312, Packets * Frame), seekable);
        var (sound, decoded) = Read(Link(1, 312, 312 + 1000), seekable);
        Assert.Equal(all[..1000], sound);
        Assert.Equal(2, decoded);
    }

    // As Opus in MP4 gives it: every packet from the one that reaches the end on states that end.
    private sealed class Ending(long end) : IPacketSource
    {
        private readonly List<byte[]> _packets = [ListPacketSource.Head(1, 312), ListPacketSource.Tags(), .. Audio];
        private int _next;

        public CodecId Codec => CodecId.Opus;
        public long LengthFrames => -1;
        public bool CanSeek => false;

        public bool TryReadPacket(out PacketView packet)
        {
            packet = default;
            if (_next >= _packets.Count) return false;
            bool header = _next < 2;
            long at = (long)(_next - 1) * Frame;
            packet = new PacketView(_packets[_next++], !header && at > end ? end : -1, header);
            return true;
        }

        public void SeekToFrame(long frame, out long startFrame) => throw new NotSupportedException();

        public void Dispose() { }
    }

    [Fact]
    public void PacketsPastTheEndAnotherContainerStatesAreNotDecoded()
    {
        using var d = (OpusStreamDecoder)new AudioCodecRegistry().AddOpus().GetCodec(CodecId.Opus)
            .CreateDecoder(new Ending(312 + 1000), AudioLimits.Default);
        Assert.Equal(1000, OggTestFiles.ReadToEnd(d).Length);
        Assert.InRange(d.PacketsDecoded, 2, 3);
    }

    // The decoder's state takes far longer than the 80 ms run-up of a seek to be exact, so a long pre-skip is decoded.
    [Theory]
    [InlineData(20000, 9920)]
    [InlineData(65000, 100)]
    public void ALongPreSkipGivesTheSamplesOfAFullDecode(int preSkip, int length)
    {
        var (all, _) = Read(Link(1, 0, Packets * Frame, onePage: false), seekable: true);
        var (sound, _) = Read(Link(1, preSkip, preSkip + length), seekable: true);
        Assert.Equal(all[preSkip..(preSkip + length)], sound);
    }

    // A last position before an earlier page's is damage: the pages ahead of the last still sound.
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(20000)]
    public void ADamagedLastPositionDoesNotSilenceTheEarlierPages(int last)
    {
        var (all, _) = Read(Link(1, 312, Packets * Frame, onePage: false), seekable: true);
        var (sound, _) = Read(Link(1, 312, last, onePage: false), seekable: true);
        Assert.Equal(all[..(150 * Frame - 312)], sound);
    }
}
