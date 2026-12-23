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
