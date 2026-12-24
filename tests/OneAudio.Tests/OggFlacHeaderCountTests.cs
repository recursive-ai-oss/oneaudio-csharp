using OneAudio.Flac;
using OneAudio.Ogg;

using Xunit;

namespace OneAudio.Tests;

/// <summary>Ogg FLAC whose header packet count is 0, meaning unknown (RFC 9639 section 10.1).</summary>
public class OggFlacHeaderCountTests
{
    private static byte[] Encode()
    {
        var samples = new int[20000 * 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = (i * 37 % 4001) - 2000;
        var ms = new MemoryStream();
        using (var e = new FlacEncoder(ms, new AudioFormat(44100, 2, ChannelMask.FrontLeft | ChannelMask.FrontRight, NativeSampleType.PcmSigned16, 16), leaveOpen: true))
            e.WriteInteger(samples);
        return ms.ToArray();
    }

    // Clears the count in every identification packet.
    private static byte[] UnknownCount(byte[] ogg) =>
        [.. OggTestFiles.Pages(ogg).SelectMany(page =>
        {
            int body = 27 + page[26];
            if (page.Length < body + 13 || !page.AsSpan(body, 5).SequenceEqual("\u007fFLAC"u8)) return page;
            page.AsSpan(body + 7, 2).Clear();
            page.AsSpan(22, 4).Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggBuilder.Crc(page));
            return page;
        })];

    // Adds a metadata block of the given type and size after the identification packet.
    private static byte[] WithBlock(byte[] ogg, uint serial, byte type, int size)
    {
        var packets = new List<byte[]>();
        var granules = new List<long>();
        using (var source = OggPacketSource.Open(new MemoryStream(ogg)))
            while (source.TryReadPacket(out var p))
            {
                packets.Add(p.Data.ToArray());
                granules.Add(p.EndFrame);
            }
        int headers = (packets[0][7] << 8) | packets[0][8];
        var block = new byte[4 + size];
        block[0] = (byte)(type | (headers == 0 ? 0x80 : 0));
        (block[1], block[2], block[3]) = ((byte)(size >> 16), (byte)(size >> 8), (byte)size);
        packets[0][8] = (byte)(headers + 1);
        packets[0][13] &= 0x7F;
        packets.Insert(1, block);
        granules.Insert(1, 0);
        var breaks = new HashSet<int> { 0 };
        for (int i = 1; i < packets.Count; i++)
            if (i == headers + 1 || granules[i] > 0) breaks.Add(i);
        return new OggBuilder().AddStream(serial, packets, granules, maxBody: 60_000, pageBreakAfter: breaks).ToArray();
    }

    [Theory]
    [InlineData(6, 1, true)]
    [InlineData(6, 1, false)]
    [InlineData(6, 2, true)]
    [InlineData(6, 2, false)]
    [InlineData(4, 1, true)]
    public void A_picture_or_comment_block_over_the_packet_limit_is_left_out(byte type, int links, bool seekable)
    {
        var registry = new AudioCodecRegistry().AddOgg().AddFlac();
        byte[][] plain = [.. Enumerable.Range(0, links).Select(i => FlacFixtures.ToOgg(Encode(), serial: (uint)(i + 1)))];
        using var expected = AudioDecoder.Open(new MemoryStream([.. plain.SelectMany(x => x)]), registry);
        byte[] large = [.. plain.SelectMany((x, i) => WithBlock(x, (uint)(i + 1), type, 5 << 20))];
        using var actual = AudioDecoder.Open(seekable ? new MemoryStream(large) : new ForwardOnly(large), registry);
        Assert.Equal(OggTestFiles.ReadToEnd(expected), OggTestFiles.ReadToEnd(actual));
    }

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Unknown_header_count_is_read(int links)
    {
        byte[] known = [.. Enumerable.Range(0, links).SelectMany(i => FlacFixtures.ToOgg(Encode(), serial: (uint)(i + 1)))];
        byte[] unknown = UnknownCount(known);
        Assert.NotEqual(known, unknown);
        var registry = new AudioCodecRegistry().AddOgg().AddFlac();
        using var a = AudioDecoder.Open(new MemoryStream(known), registry);
        using var b = AudioDecoder.Open(new MemoryStream(unknown), registry);
        Assert.Equal(a.LengthFrames, b.LengthFrames);
        float[] expected = OggTestFiles.ReadToEnd(a);
        Assert.Equal(expected, OggTestFiles.ReadToEnd(b));
        b.Seek(12345);
        var buf = new float[200];
        Assert.Equal(100, b.Read(buf));
        Assert.Equal(expected.AsSpan(12345 * 2, 200).ToArray(), buf);
    }
}
