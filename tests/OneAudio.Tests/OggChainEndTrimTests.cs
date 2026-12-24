using System.Buffers.Binary;
using Xunit;

namespace OneAudio.Tests;

/// <summary>
/// Chained Ogg files whose earlier link ends with a granule position that trims several whole packets of its last page.
/// The link must stop at that position and the next link must follow whole (RFC 3533 section 4, RFC 7845 section 4.4).
/// </summary>
public class OggChainEndTrimTests
{
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddOgg().AddOpus().AddVorbis().AddFlac();

    private static byte[] Load(string folder, string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", folder, name));

    [Theory]
    [InlineData(4900, 1000)]       // about five packets past the end
    [InlineData(1500, 4)]          // past the last packet of the last of several pages
    [InlineData(47999, 1000)]      // one frame of the link is left
    [InlineData(48000, 1000)]      // nothing is left
    public void Opus(int trim, int packetsPerPage)
    {
        byte[] plain = Load("opus", "celt-stereo.opus");
        byte[] next = plain;
        var packets = Packets(plain);
        long total = LastGranule(plain);
        // Every packet is 20 ms, so the granule positions of the full link follow from the packet count.
        byte[] cut = Rebuild(packets, 2, i => Math.Min((i + 1) * 960L, total), total - trim, packetsPerPage);
        int kept = (int)Math.Max(0, total - trim - 312);
        Check(cut, Decode(plain).AsSpan(0, kept * 2).ToArray(), next, 2);
    }

    [Theory]
    [InlineData(40, 40, 5000)]     // several packets past the end
    [InlineData(40, 40, -1)]       // the granule position is 0
    [InlineData(100, 40, 5000)]    // several pages
    [InlineData(48, 8, 3000)]      // most of a short last page
    public void Vorbis(int count, int packetsPerPage, int trim)
    {
        var a = new VorbisStreamBuilder { Seed = 3 };
        long total = a.Granules(a.BlockPattern(count))[^1];
        if (trim < 0) trim = (int)total;
        byte[] plain = a.BuildFile(count, serial: 1, packetsPerPage: packetsPerPage);
        byte[] cut = a.BuildFile(count, serial: 1, trimEnd: trim, packetsPerPage: packetsPerPage);
        byte[] next = new VorbisStreamBuilder { Seed = 4 }.BuildFile(40, serial: 2, packetsPerPage: packetsPerPage);
        var expected = Decode(plain);
        Assert.Equal(total * 2, expected.Length);
        var kept = expected.AsSpan(0, (int)(total - trim) * 2).ToArray();
        foreach (bool seekable in new[] { true, false })
            Assert.True(Decode(cut, seekable).AsSpan().SequenceEqual(kept), $"the trimmed link alone differs (seekable: {seekable})");
        Check(cut, kept, next, 2);
    }

    // The Ogg FLAC mapping has no end trimming: FLAC frames state their own length. Whatever a short final granule
    // position does to the first link, the second must come out whole.
    [Theory]
    [InlineData(1000)]
    [InlineData(20000)]
    [InlineData(-1)]
    public void Flac(int trim)
    {
        byte[] plain = FlacFixtures.ToOgg(FlacFixtures.Bytes("stereo16_midside_small"), 3000, 7);
        var packets = Packets(plain);
        int headers = 1 + BinaryPrimitives.ReadUInt16BigEndian(packets[0].AsSpan(7));
        long total = LastGranule(plain);
        long block = BinaryPrimitives.ReadUInt16BigEndian(packets[0].AsSpan(19)); // STREAMINFO maximum block size
        byte[] cut = Rebuild(packets, headers, i => Math.Min((i + 1) * block, total), trim < 0 ? 0 : total - trim, 1000);
        var whole = Decode(plain);
        var first = Decode(cut);
        byte[] chain = [.. cut, .. WithSerial(plain, 0x5eed)];
        foreach (bool seekable in new[] { true, false })
        {
            var got = Decode(chain, seekable);
            Assert.Equal(first.Length + whole.Length, got.Length);
            Assert.True(got.AsSpan(first.Length).SequenceEqual(whole), "the second link differs");
        }
        // The reported length follows the granule positions; a seek to where the second link starts on that axis finds its start.
        using var d = AudioDecoder.Open(new MemoryStream(chain), Registry);
        d.Seek(d.LengthFrames - whole.Length / 2);
        var buf = new float[2 * 500];
        Assert.Equal(500, d.Read(buf));
        Assert.Equal(whole.AsSpan(0, buf.Length), buf.AsSpan());
    }

    private static void Check(byte[] cut, float[] expectedFirst, byte[] next, int channels)
    {
        var whole = Decode(next);
        float[] expected = [.. expectedFirst, .. whole];
        byte[] chain = [.. cut, .. WithSerial(next, 0x5eed)];

        foreach (bool seekable in new[] { true, false })
        {
            var got = Decode(chain, seekable);
            Assert.Equal(expected.Length, got.Length);
            Assert.True(expected.AsSpan().SequenceEqual(got), seekable ? "decode differs" : "unseekable decode differs");
        }

        using var d = AudioDecoder.Open(new MemoryStream(chain), Registry);
        long boundary = expectedFirst.Length / channels, length = expected.Length / channels;
        Assert.Equal(length, d.LengthFrames);
        var buf = new float[3000 * channels];
        foreach (long at in new[] { boundary + 4000, boundary - 2000, boundary - 1, boundary, boundary + 1, 0, boundary + 20000, boundary - 500 })
        {
            long f = Math.Clamp(at, 0, length);
            d.Seek(f);
            Assert.Equal(f, d.PositionFrames);
            int want = (int)Math.Min(3000, length - f), total = 0, n;
            while (total < want && (n = d.Read(buf.AsSpan(total * channels, (want - total) * channels))) > 0) total += n;
            Assert.Equal(want, total);
            // Lossy codecs may differ slightly after the pre-roll of a seek; the positions and the linear decode are exact.
            for (int i = 0; i < want * channels; i++)
                if (Math.Abs(buf[i] - expected[(int)f * channels + i]) >= 3e-2)
                    Assert.Fail($"seek to {f}, boundary {boundary}, sample {i}: {buf[i]} vs {expected[(int)f * channels + i]}");
        }
    }

    private static float[] Decode(byte[] file, bool seekable = true)
    {
        Stream s = seekable ? new MemoryStream(file) : new ForwardOnly(file);
        using var d = AudioDecoder.Open(s, Registry);
        var all = new List<float>();
        var buf = new float[4096 * d.Format.Channels];
        int n;
        while ((n = d.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n * d.Format.Channels));
        return all.ToArray();
    }

    /// <summary>The same packets with all audio after the headers laid out in pages of the given size, ending at <paramref name="end"/>.</summary>
    private static byte[] Rebuild(List<byte[]> packets, int headers, Func<int, long> granuleOf, long end, int packetsPerPage)
    {
        var granules = new long[packets.Count];
        var breaks = new HashSet<int> { headers - 1 };
        for (int i = headers; i < packets.Count; i++)
        {
            int k = i - headers;
            bool lastOnPage = (k + 1) % packetsPerPage == 0 || i == packets.Count - 1;
            if (lastOnPage) breaks.Add(i);
            granules[i] = i == packets.Count - 1 ? end : lastOnPage ? granuleOf(k) : -1;
        }
        var b = new OggBuilder();
        b.AddStream(7, packets, granules, maxBody: 1 << 30, pageBreakAfter: breaks);
        return b.ToArray();
    }

    private static List<byte[]> Pages(byte[] file)
    {
        var pages = new List<byte[]>();
        for (int pos = 0; pos < file.Length;)
        {
            int n = file[pos + 26], size = 27 + n;
            for (int i = 0; i < n; i++) size += file[pos + 27 + i];
            pages.Add(file.AsSpan(pos, size).ToArray());
            pos += size;
        }
        return pages;
    }

    private static List<byte[]> Packets(byte[] file)
    {
        var packets = new List<byte[]>();
        var current = new List<byte>();
        foreach (var page in Pages(file))
        {
            int off = 27 + page[26];
            for (int i = 0; i < page[26]; i++)
            {
                int seg = page[27 + i];
                current.AddRange(page.AsSpan(off, seg));
                off += seg;
                if (seg < 255) { packets.Add([.. current]); current.Clear(); }
            }
        }
        return packets;
    }

    private static long LastGranule(byte[] file) => BinaryPrimitives.ReadInt64LittleEndian(Pages(file)[^1].AsSpan(6));

    private static byte[] WithSerial(byte[] file, uint serial) => Pages(file).SelectMany(p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(22), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(22), OggBuilder.Crc(p));
        return p;
    }).ToArray();

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position { get => base.Position; set => throw new NotSupportedException(); }
        public override long Length => throw new NotSupportedException();
    }
}
