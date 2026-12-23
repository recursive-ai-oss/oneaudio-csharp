using Xunit;

namespace OneAudio.Tests;

/// <summary>End trimming over the whole last page, and packets of no bytes (RFC 7845 sections 3 and 4).</summary>
public class OpusTrimTests
{
    private const int Frame = 960, PreSkip = 312;

    private static List<byte[]> Packets(int count) =>
        [.. Enumerable.Range(0, count).Select(i => OpusDecoderTests.RandomPacket(0xF8, 90, 500 + i))];

    // Four packets to a page; positions start at <paramref name="start"/>, and <paramref name="trim"/> is cut from the end.
    private static float[] Decode(List<byte[]> audio, int trim, long start = 0)
    {
        List<byte[]> packets = [ListPacketSource.Head(1, PreSkip), ListPacketSource.Tags(), .. audio];
        var granules = new List<long> { 0, 0 };
        long at = start;
        var breaks = new HashSet<int> { 1 };
        for (int i = 0; i < audio.Count; i++)
        {
            at += audio[i].Length == 0 ? 0 : Frame;
            granules.Add(i == audio.Count - 1 ? at - trim : at);
            if (i % 4 == 3 && i < audio.Count - 1) breaks.Add(i + 2);
        }
        var file = new OggBuilder().AddStream(1, packets, granules, pageBreakAfter: breaks).ToArray();
        using var dec = AudioDecoder.Open(new MemoryStream(file), new AudioCodecRegistry().AddOgg().AddOpus());
        var pcm = new float[(audio.Count + 1) * Frame];
        int got = 0, n;
        while ((n = dec.Read(pcm.AsSpan(got))) > 0) got += n;
        return pcm[..got];
    }

    [Theory]
    [InlineData(1500, 0)]
    [InlineData(1500, 480_000)]
    [InlineData(3000, 0)]
    public void EndTrimCoversTheWholeLastPage(int trim, long start)
    {
        var packets = Packets(12);
        var whole = Decode(packets, 0);
        Assert.Equal(12 * Frame - PreSkip, whole.Length);
        Assert.Equal(whole[..^trim], Decode(packets, trim, start));
    }

    [Fact]
    public void OneAudioPageTrimmed()
    {
        var packets = Packets(2);
        Assert.Equal(Decode(packets, 0)[..(920 - PreSkip)], Decode(packets, 1000));
    }

    [Fact]
    public void PacketOfNoBytesCountsNothing()
    {
        var packets = Packets(12);
        var whole = Decode(packets, 0);
        packets.Insert(6, []);
        Assert.Equal(whole, Decode(packets, 0));
    }
}
