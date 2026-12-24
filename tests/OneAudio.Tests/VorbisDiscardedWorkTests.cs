using OneAudio.Vorbis;
using Xunit;

namespace OneAudio.Tests;

/// <summary>A small file must not cost much for sound it never gives out.</summary>
public class VorbisDiscardedWorkTests
{
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddOgg().AddVorbis();

    private static VorbisDecoder Open(byte[] file) =>
        Assert.IsType<VorbisDecoder>(AudioDecoder.Open(new MemoryStream(file), Registry));

    private static float[] ReadAll(VorbisDecoder d)
    {
        var all = new List<float>();
        var buffer = new float[1000 * d.Format.Channels];
        int n;
        while ((n = d.Read(buffer)) > 0) all.AddRange(buffer.AsSpan(0, n * d.Format.Channels));
        return [.. all];
    }

    // One link: its headers, then the audio with a page after every few packets, each page saying its last position.
    private static void AddLink(OggBuilder ogg, VorbisStreamBuilder b, uint serial, List<byte[]> audio, long[] granules,
        int packetsPerPage = 5, bool eos = true)
    {
        List<byte[]> packets = [b.Identification(), VorbisStreamBuilder.Comment(), b.Setup(), .. audio];
        var breaks = new HashSet<int>(Enumerable.Range(0, audio.Count / packetsPerPage + 1).Select(i => 2 + packetsPerPage * i));
        ogg.AddStream(serial, packets, [0, 0, 0, .. granules], maxBody: 1 << 30, pageBreakAfter: breaks, eos: eos);
    }

    // Links of one audio page whose position is 0, so all their frames lie before their start, then one with sound.
    [Fact]
    public void PacketsBeforeTheStartOfALinkAreNotSynthesised()
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var pattern = b.BlockPattern(10);
        var audio = b.AudioPackets(pattern);
        var ogg = new OggBuilder();
        for (uint link = 1; link <= 20; link++) AddLink(ogg, b, link, audio, new long[audio.Count], audio.Count, eos: false);
        AddLink(ogg, b, 21, audio, b.Granules(pattern));

        using var d = Open(ogg.ToArray());
        float[] got = ReadAll(d);
        Assert.Equal(b.Granules(pattern)[^1] * 2, got.Length);
        // The last link alone: two channels, one transform each per packet.
        Assert.Equal(2 * audio.Count, d.Transforms);
    }

    // Positions that stay behind the sound, or stop being given, after the first audio page: a link that says it ends at
    // frame 0 has nothing past it to hear.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void PagesBehindTheEndOfALinkAreNotSynthesised(long position)
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var pattern = b.BlockPattern(10);
        var audio = b.AudioPackets(pattern);
        List<byte[]> many = [.. Enumerable.Range(0, 30).SelectMany(_ => audio)];
        long[] positions = [.. many.Select((_, i) => i < 5 ? 0 : position)];
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, many, positions, eos: false);
        AddLink(ogg, b, 2, audio, b.Granules(pattern));

        using var d = Open(ogg.ToArray());
        float[] got = ReadAll(d);
        Assert.Equal(b.Granules(pattern)[^1] * 2, got.Length);
        Assert.Equal(d.LengthFrames * 2, got.Length);
        Assert.Equal(2 * audio.Count, d.Transforms);
    }

    // A file whose writer never filled in the positions still sounds: all but the first page, which its 0 places
    // before the start.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ALoneLinkWithoutPositionsIsStillHeard(long position)
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var pattern = b.BlockPattern(40);
        var audio = b.AudioPackets(pattern);
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, audio, [.. audio.Select(_ => position)], eos: false);

        using var d = Open(ogg.ToArray());
        long all = b.Granules(pattern)[^1], firstPage = position == 0 ? b.Granules(pattern)[4] : 0;
        Assert.Equal((all - firstPage) * 2, ReadAll(d).Length);
    }

    // RFC 3533 section 4: the page marked end-of-stream is the last of its stream.
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void PacketsAfterTheEndOfTheStreamAreNotSynthesised(long position)
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var audio = b.AudioPackets(b.BlockPattern(100));
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, [.. audio.Take(2)], [1, 1], packetsPerPage: 2);
        uint sequence = 3; // after the identification page, the other headers' and the first of audio
        byte[] file =
        [
            .. ogg.ToArray(),
            .. audio.Skip(2).SelectMany(p => PageOf(p, sequence++, position)),
            .. OggBuilder.Page(1, sequence, 0, 1 << 30, [], []),
        ];

        using var d = Open(file);
        Assert.Equal(2, ReadAll(d).Length); // one frame, two channels
        Assert.InRange(d.Transforms, 0, 4);
    }

    // A mark that the positions show to be wrong does not cut the stream short.
    [Fact]
    public void AStrayEndOfStreamMarkDoesNotEndTheSound()
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var pattern = b.BlockPattern(100);
        var audio = b.AudioPackets(pattern);
        long[] granules = b.Granules(pattern);
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, [.. audio.Take(2)], [.. granules.Take(2)], packetsPerPage: 2);
        uint sequence = 3;
        byte[] file = [.. ogg.ToArray(), .. audio.Skip(2).SelectMany((p, i) => PageOf(p, sequence++, granules[i + 2]))];

        using var d = Open(file);
        Assert.Equal(granules[^1] * 2, ReadAll(d).Length);
    }

    private static byte[] PageOf(byte[] packet, uint sequence, long position)
    {
        byte[] lacing = [.. Enumerable.Repeat((byte)255, packet.Length / 255), (byte)(packet.Length % 255)];
        return OggBuilder.Page(1, sequence, 0, position, lacing, packet);
    }

    // The packets whose output is dropped are left undecoded, all but the one the first wanted packet overlaps.
    [Theory]
    [InlineData(1)]
    [InlineData(700)]
    [InlineData(5000)]
    public void TheStartTrimGivesTheSameSamplesAsAFullDecode(int trim)
    {
        var b = new VorbisStreamBuilder { Channels = 2 };
        var pattern = b.BlockPattern(40);
        var audio = b.AudioPackets(pattern);
        long[] granules = b.Granules(pattern);
        var plain = new OggBuilder();
        AddLink(plain, b, 1, audio, granules);
        var trimmed = new OggBuilder();
        AddLink(trimmed, b, 1, audio, [.. granules.Select(g => g - trim)]);

        using var whole = Open(plain.ToArray());
        float[] all = ReadAll(whole);
        using var d = Open(trimmed.ToArray());
        Assert.Equal(all[(trim * 2)..], ReadAll(d));
        Assert.True(trim < 1000 || d.Transforms < whole.Transforms);

        d.Seek(3000);
        var some = new float[2000];
        Assert.Equal(1000, d.Read(some));
        Assert.Equal(all[((trim + 3000) * 2)..((trim + 4000) * 2)], some);
    }

    // A packet that ends after its floors has no residue: every channel is silent, and nothing needs to be transformed.
    [Fact]
    public void ChannelsWithoutResidueAreNotTransformed()
    {
        var b = new VorbisStreamBuilder { Channels = 8 };
        var pattern = b.BlockPattern(50);
        // Packet type, block flag (and both window flags), then per channel: floor used and its two 7-bit points.
        List<byte[]> audio = [.. pattern.Select(isLong =>
        {
            var w = new VorbisBitWriter();
            w.Write(0, 1);
            w.Write(isLong ? 1 : 0, 1);
            if (isLong) w.Write(3, 2);
            for (int c = 0; c < 8; c++) { w.Write(1, 1); w.Write(100, 7); w.Write(100, 7); }
            return w.ToArray();
        })];
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, audio, b.Granules(pattern));

        using var d = Open(ogg.ToArray());
        float[] got = ReadAll(d);
        Assert.Equal(b.Granules(pattern)[^1] * 8, got.Length);
        Assert.All(got, v => Assert.Equal(0f, v));
        Assert.Equal(0, d.Transforms);
    }

    // A class book may have more words than the classifications can spell; the excess digits are ignored (section 8.6.2).
    [Fact]
    public void AClassWordBeyondTheLastCombinationIsNotAnError()
    {
        var b = new VorbisStreamBuilder { Channels = 1, Coupling = false, ClassBook = 1 };
        var w = new VorbisBitWriter();
        w.Write(0, 1);
        w.Write(0, 1);                        // short block
        w.Write(1, 1); w.Write(100, 7); w.Write(100, 7);
        w.WriteCodeword(15, 4);               // two classes and two partitions spell only 0 to 3
        List<byte[]> audio = [w.ToArray(), w.ToArray(), w.ToArray()];
        var ogg = new OggBuilder();
        AddLink(ogg, b, 1, audio, b.Granules([false, false, false]));

        using var d = Open(ogg.ToArray());
        Assert.Equal(b.Granules([false, false, false])[^1], ReadAll(d).Length);
    }

    // A last position before an earlier page's is damage: it cuts the last packet and nothing ahead of it.
    [Theory]
    [InlineData(0, true, true)]
    [InlineData(100, false, true)]
    [InlineData(5000, true, true)]
    [InlineData(0, true, false)]
    [InlineData(5000, true, false)]
    public void ADamagedLastPositionCutsOnlyTheLastPacket(int last, bool seekable, bool eos)
    {
        var b = new VorbisStreamBuilder { Channels = 1, Coupling = false };
        var pattern = b.BlockPattern(40);
        var audio = b.AudioPackets(pattern);
        long[] granules = b.Granules(pattern);
        var plain = new OggBuilder();
        AddLink(plain, b, 1, audio, granules);
        var damaged = new OggBuilder();
        AddLink(damaged, b, 1, audio, [.. granules[..^1], last], eos: eos);

        using var whole = Open(plain.ToArray());
        float[] all = ReadAll(whole);
        byte[] file = damaged.ToArray();
        using var d = seekable ? Open(file)
            : Assert.IsType<VorbisDecoder>(AudioDecoder.Open(new OggTestFiles.ForwardOnly(file), Registry));
        // Only the end-of-stream page may trim: without one the last packet stays too.
        Assert.Equal(all[..(int)granules[eos ? ^2 : ^1]], ReadAll(d));
    }
}
