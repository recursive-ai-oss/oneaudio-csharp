using OneAudio.Ogg;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Large Ogg comment headers, and Opus links that are not valid (RFC 7845).</summary>
public class OggHeaderTests
{
    private const int Frame = 960, PreSkip = 312;
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddOgg().AddOpus().AddVorbis();

    private static List<byte[]> Audio(int count) =>
        [.. Enumerable.Range(0, count).Select(i => OpusDecoderTests.RandomPacket(0xF8, 90, 900 + i))];

    // Four packets to a page. <paramref name="cut"/> is taken off every audio page position.
    private static byte[] Opus(byte[]? tags, uint serial = 1, int packets = 8, long cut = 0)
    {
        var audio = Audio(packets);
        List<byte[]> all = [ListPacketSource.Head(1, PreSkip)];
        List<long> granules = [0];
        if (tags is not null)
        {
            all.Add(tags);
            granules.Add(0);
        }
        int headers = all.Count;
        var breaks = new HashSet<int> { headers - 1 };
        for (int i = 0; i < audio.Count; i++)
        {
            all.Add(audio[i]);
            granules.Add((i + 1) * Frame - cut);
            if (i % 4 == 3) breaks.Add(headers + i);
        }
        return new OggBuilder().AddStream(serial, all, granules, pageBreakAfter: breaks).ToArray();
    }

    private static float[] Decode(byte[] file, bool seekable = true, AudioLimits? limits = null)
    {
        Stream stream = seekable ? new MemoryStream(file) : new ForwardOnly(file);
        using var dec = AudioDecoder.Open(stream, Registry, limits);
        var all = new List<float>();
        var buffer = new float[4096];
        int n;
        while ((n = dec.Read(buffer)) > 0) all.AddRange(buffer.AsSpan(0, n * dec.Format.Channels));
        if (seekable) Assert.Equal(dec.LengthFrames, all.Count / dec.Format.Channels);
        return [.. all];
    }

    // A comment header whose one comment is <paramref name="size"/> bytes long.
    private static byte[] Comments(ReadOnlySpan<byte> magic, int size)
    {
        var packet = new List<byte>(magic.ToArray()) { 0, 0, 0, 0, 1, 0, 0, 0 };
        packet.AddRange(BitConverter.GetBytes(size));
        packet.AddRange(Enumerable.Repeat((byte)'x', size));
        packet.Add(1); // the Vorbis framing bit
        return [.. packet];
    }

    [Theory]
    [InlineData(2 << 20, true)]
    [InlineData(2 << 20, false)]
    [InlineData(9 << 20, true)]
    [InlineData(9 << 20, false)]
    public void OpusWithLargeCoverArtPlays(int size, bool seekable)
    {
        var expected = Decode(Opus(ListPacketSource.Tags()));
        var tags = Comments("OpusTags"u8, size);
        Assert.Equal(expected, Decode(Opus(tags), seekable));
        // Also as the second link of a chain.
        Assert.Equal(2 * expected.Length, Decode([.. Opus(ListPacketSource.Tags()), .. Opus(tags, serial: 2)], seekable).Length);
    }

    [Theory]
    [InlineData(2 << 20, true)]
    [InlineData(2 << 20, false)]
    [InlineData(9 << 20, true)]
    [InlineData(9 << 20, false)]
    public void VorbisWithLargeCoverArtPlays(int size, bool seekable)
    {
        var builder = new VorbisStreamBuilder();
        byte[] plain = builder.BuildFile(count: 40);
        var expected = Decode(plain);
        byte[] large = WithComments(plain, Comments("\u0003vorbis"u8, size));
        Assert.Equal(expected, Decode(large, seekable));
        Stream stream = seekable ? new MemoryStream(large) : new ForwardOnly(large);
        using var dec = (Vorbis.VorbisDecoder)AudioDecoder.Open(stream, Registry);
        Assert.Empty(dec.Comments);
    }

    // The same file with another comment header.
    private static byte[] WithComments(byte[] file, byte[] comments)
    {
        var packets = new List<byte[]>();
        var granules = new List<long>();
        using (var source = OggPacketSource.Open(new MemoryStream(file)))
            while (source.TryReadPacket(out var p))
            {
                packets.Add(p.Data.ToArray());
                granules.Add(p.EndFrame);
            }
        packets[1] = comments;
        var breaks = new HashSet<int> { 2 };
        for (int i = 3; i < packets.Count; i++)
            if (granules[i] >= 0) breaks.Add(i);
        return new OggBuilder().AddStream(1, packets, granules, maxBody: 60_000, pageBreakAfter: breaks).ToArray();
    }

    [Fact]
    public void ACommentHeaderOverThePacketLimitIsCutNotBuffered()
    {
        using var source = OggPacketSource.Open(new MemoryStream(Opus(Comments("OpusTags"u8, 1 << 20))), new AudioLimits { MaxPacketBytes = 4096 });
        Assert.True(source.TryReadPacket(out _));
        Assert.True(source.TryReadPacket(out var tags));
        Assert.Equal(4096, tags.Data.Length);
        Assert.True(source.TryReadPacket(out var audio));
        Assert.False(audio.IsHeader);
    }

    [Theory]
    [InlineData(true, 8, 100)]
    [InlineData(false, 8, 100)]
    [InlineData(true, 1, 700)] // the only audio page ends before the pre-skip
    [InlineData(false, 1, 700)]
    public void AnImpossibleFirstPositionIsRefused(bool seekable, int packets, int cut)
    {
        var bad = Opus(ListPacketSource.Tags(), serial: 2, packets, cut);
        Assert.Throws<AudioFormatException>(() => Decode(bad, seekable));
        var good = Opus(ListPacketSource.Tags());
        var chained = Decode([.. good, .. bad], seekable);
        // A forward-only read learns of it from the page position, after the packets before it on that page.
        int extra = chained.Length - Decode(good).Length;
        Assert.InRange(extra, 0, seekable ? 0 : 3 * Frame);
    }

    [Theory]
    [InlineData(true, "missing")]
    [InlineData(false, "missing")]
    [InlineData(true, "damaged")]
    [InlineData(false, "damaged")]
    [InlineData(true, "other")]
    [InlineData(false, "other")]
    public void ALinkWithoutOpusTagsEndsTheAudioBeforeIt(bool seekable, string kind)
    {
        byte[]? tags = kind switch { "missing" => null, "damaged" => [.. "OpusTagz"u8, 0, 0, 0, 0, 0, 0, 0, 0], _ => [1, 2, 3] };
        var good = Opus(ListPacketSource.Tags());
        Assert.Equal(Decode(good), Decode([.. good, .. Opus(tags, serial: 2)], seekable));
    }

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
