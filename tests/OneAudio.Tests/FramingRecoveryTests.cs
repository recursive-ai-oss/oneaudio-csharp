using OneAudio.Aac;
using Xunit;

namespace OneAudio.Tests;

/// <summary>ADTS framing damage, tags and multi-block frames, and FLAC or ADTS behind ID3v2 tags.</summary>
public class FramingRecoveryTests
{
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddFlac().AddMp3().AddAac().AddAdts();

    private static byte[] Aac() => File.ReadAllBytes(ContainerTestEnv.TestData("aac.aac"));

    // The ADTS frames of a file written without CRCs.
    private static List<byte[]> Frames(byte[] data)
    {
        var frames = new List<byte[]>();
        for (int at = 0; at + 7 <= data.Length && data[at] == 0xFF;)
        {
            int length = ((data[at + 3] & 3) << 11) | (data[at + 4] << 3) | (data[at + 5] >> 5);
            frames.Add(data[at..(at + length)]);
            at += length;
        }
        return frames;
    }

    private static byte[] Join(IEnumerable<byte[]> parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Id3(int size)
    {
        var tag = new byte[10 + size];
        "ID3\u0004"u8.CopyTo(tag);
        for (int i = 0; i < 4; i++) tag[6 + i] = (byte)((size >> (7 * (3 - i))) & 0x7F);
        return tag;
    }

    private static float[] Decode(byte[] file, bool conceal = false, bool seekable = true)
    {
        Stream stream = seekable ? new MemoryStream(file) : new ForwardOnly(file);
        using var dec = AudioDecoder.Open(stream, Registry);
        if (dec is AacDecoder aac) aac.ConcealErrors = conceal;
        var all = new List<float>();
        var buffer = new float[4096];
        int n;
        while ((n = dec.Read(buffer)) > 0) all.AddRange(buffer.AsSpan(0, n * dec.Format.Channels));
        return [.. all];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TagsBetweenFramesAndInFrontChangeNothing(bool seekable)
    {
        var frames = Frames(Aac());
        var whole = Decode(Join(frames));
        var tagged = Join([Id3(100_000), .. frames[..5], Id3(300), .. frames[5..]]);
        Assert.Equal(whole, Decode(tagged, seekable: seekable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DamageKeepsTheTimelineAndIsReportedUnlessConcealing(bool seekable)
    {
        var frames = Frames(Aac());
        int channels = 0;
        using (var d = AudioDecoder.Open(new MemoryStream(Join(frames)), Registry)) channels = d.Format.Channels;
        var whole = Decode(Join(frames));
        int k = frames.Count / 2;

        var junk = Join([.. frames[..k], new byte[20], .. frames[k..]]);
        Assert.Equal(whole, Decode(junk, conceal: true, seekable));
        Assert.Throws<AudioFormatException>(() => Decode(junk, conceal: false, seekable));

        var damaged = frames.ToList();
        damaged[k] = (byte[])frames[k].Clone();
        damaged[k][0] = 0;
        var pcm = Decode(Join(damaged), conceal: true, seekable);
        Assert.Equal(whole.Length, pcm.Length);
        int n = 1024 * channels, priming = whole.Length - (frames.Count * n);
        Assert.Equal(whole[..(k * n + priming)], pcm[..(k * n + priming)]);
        Assert.Equal(whole[((k + 2) * n + priming)..], pcm[((k + 2) * n + priming)..]);
        if (!seekable) return;

        using var dec = (AacDecoder)AudioDecoder.Open(new MemoryStream(Join(damaged)), Registry);
        dec.ConcealErrors = true;
        var buffer = new float[600 * channels];
        foreach (int target in new[] { (k + 3) * 1024, (k - 2) * 1024 })
        {
            dec.Seek(target);
            int read = dec.Read(buffer);
            Assert.Equal(pcm.AsSpan(target * channels, read * channels).ToArray(), buffer[..(read * channels)]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SeveralRawDataBlocksInAFrame(bool crc)
    {
        var frames = Frames(Aac());
        var joined = new List<byte[]>();
        for (int i = 0; i < frames.Count; i += 3)
        {
            var blocks = frames.Skip(i).Take(3).Select(f => f[7..]).ToList();
            var body = new List<byte>();
            if (crc) body.AddRange(new byte[2 * blocks.Count]); // block positions and header CRC, which are not checked
            foreach (var b in blocks)
            {
                body.AddRange(b);
                if (crc && blocks.Count > 1) body.AddRange(new byte[2]);
            }
            var frame = new byte[7 + body.Count];
            frames[i].AsSpan(0, 7).CopyTo(frame);
            if (crc) frame[1] &= 0xFE;
            frame[3] = (byte)((frame[3] & 0xFC) | (frame.Length >> 11));
            frame[4] = (byte)(frame.Length >> 3);
            frame[5] = (byte)((frame[5] & 0x1F) | (frame.Length << 5));
            frame[6] = (byte)((frame[6] & 0xFC) | (blocks.Count - 1));
            body.CopyTo(frame, 7);
            joined.Add(frame);
        }
        Assert.Equal(Decode(Join(frames)), Decode(Join(joined)));
        Assert.Equal(Decode(Join(frames)), Decode(Join(joined), seekable: false));
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(true, 5000)]
    [InlineData(false, 5000)]
    public void FlacBehindAnId3Tag(bool seekable, int size)
    {
        var ms = new MemoryStream();
        using (var encoder = new Flac.FlacEncoder(ms, new AudioFormat(8000, 1, AudioFormat.DefaultMask(1)), leaveOpen: true))
            encoder.Write(Enumerable.Range(0, 4000).Select(i => MathF.Sin(i * 0.1f) * 0.5f).ToArray());
        var tagged = Join([Id3(size), ms.ToArray()]);
        Assert.Equal(Decode(ms.ToArray()), Decode(tagged, seekable: seekable));
        using var direct = Flac.FlacDecoder.Open(new MemoryStream(tagged));
        Assert.Equal(4000, direct.LengthFrames);
    }

    // A stereo FLAC stream of six blocks of 1024 samples, and where each frame starts.
    private static (byte[] File, List<int> Frames) SixFrames(ChannelMask mask = ChannelMask.FrontLeft | ChannelMask.FrontRight)
    {
        var ms = new MemoryStream();
        using (var encoder = new Flac.FlacEncoder(ms, new AudioFormat(8000, 2, mask), new Flac.FlacEncoderSettings { BlockSize = 1024 }, leaveOpen: true))
            encoder.Write(Enumerable.Range(0, 2 * 6144).Select(i => MathF.Sin(i * 0.01f) * 0.5f).ToArray());
        var file = ms.ToArray();
        var frames = new List<int>();
        for (int at = 4; at + 4 < file.Length; at++)
            if (file[at] == 0xFF && file[at + 1] == 0xF8 && (file[at + 2] >> 4) == 10 && file[at + 4] == frames.Count) frames.Add(at);
        Assert.Equal(6, frames.Count);
        return (file, frames);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingFlacFrameBecomesSilence(bool seekable)
    {
        var (file, frames) = SixFrames();
        var whole = Decode(file);
        byte[] damaged = [.. file[..frames[2]], .. file[frames[3]..]];
        var expected = (float[])whole.Clone();
        Array.Clear(expected, 2 * 2048, 2 * 1024);
        Assert.Equal(expected, Decode(damaged, seekable: seekable));
        if (!seekable) return;

        using var dec = AudioDecoder.Open(new MemoryStream(damaged), Registry);
        var buffer = new float[2 * 1500];
        foreach (int target in new[] { 2500, 100, 3000, 5000, 2048, 0 })
        {
            dec.Seek(target);
            int read = dec.Read(buffer);
            Assert.True(read > 0);
            Assert.Equal(expected.AsSpan(2 * target, 2 * read).ToArray(), buffer[..(2 * read)]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FlacCutBetweenFramesIsReportedAfterWhatIsThere(bool seekable)
    {
        var (file, frames) = SixFrames();
        var cut = file[..frames[5]];
        using var dec = AudioDecoder.Open(seekable ? new MemoryStream(cut) : new ForwardOnly(cut), Registry);
        var buffer = new float[2 * 4096];
        long total = 0;
        Assert.Throws<AudioFormatException>(() =>
        {
            int n;
            while ((n = dec.Read(buffer)) > 0) total += n;
        });
        Assert.Equal(5120, total);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostOggFlacPageBecomesSilence(bool seekable)
    {
        var (file, frames) = SixFrames();
        var id = new byte[13 + 38];
        "\u007fFLAC\u0001\0\0\u0001fLaC"u8.CopyTo(id);
        file.AsSpan(4, 38).CopyTo(id.AsSpan(13)); // the STREAMINFO block and its header
        id[13] &= 0x7F;
        List<byte[]> packets = [id, [0x84, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0]];
        List<long> granules = [0, 0];
        for (int i = 0; i < 6; i++)
        {
            packets.Add(file[frames[i]..(i == 5 ? file.Length : frames[i + 1])]);
            granules.Add((i + 1) * 1024);
        }
        var ogg = new OggBuilder().AddStream(1, packets, granules, maxBody: 100_000, pageBreakAfter: new HashSet<int> { 1, 2, 3, 4, 5, 6 }).ToArray();
        var pages = OggTestFiles.Pages(ogg);
        Assert.Equal(8, pages.Count);
        pages.RemoveAt(4); // the third frame
        var damaged = Join(pages);

        var registry = new AudioCodecRegistry().AddOgg().AddFlac();
        var expected = Decode(file);
        using (var whole = AudioDecoder.Open(new MemoryStream(ogg), registry))
            Assert.Equal(expected, OggTestFiles.ReadToEnd(whole));
        Array.Clear(expected, 2 * 2048, 2 * 1024);
        using var dec = AudioDecoder.Open(seekable ? new MemoryStream(damaged) : new ForwardOnly(damaged), registry);
        Assert.Equal(expected, OggTestFiles.ReadToEnd(dec));
        if (!seekable) return;
        var buffer = new float[2 * 1500];
        foreach (int target in new[] { 2500, 100, 3000, 5000, 2048, 0 })
        {
            dec.Seek(target);
            int read = dec.Read(buffer);
            Assert.True(read > 0);
            Assert.Equal(expected.AsSpan(2 * target, 2 * read).ToArray(), buffer[..(2 * read)]);
        }
    }

    [Theory]
    [InlineData("0", 0u)]
    [InlineData("600", 0x600u)]
    [InlineData("7", 3u)]
    [InlineData("4", 4u)]
    public void FlacChannelMaskComment(string comment, uint expected)
    {
        // Side speakers make the encoder write the comment; its value is then replaced.
        var (file, _) = SixFrames(ChannelMask.SideLeft | ChannelMask.SideRight);
        int at = file.AsSpan().IndexOf("MASK=0x600"u8);
        Assert.True(at > 0);
        System.Text.Encoding.ASCII.GetBytes(comment.PadLeft(3, '0'), file.AsSpan(at + 7));
        using var dec = AudioDecoder.Open(new MemoryStream(file), Registry);
        Assert.Equal((ChannelMask)expected, dec.Format.ChannelMask);
    }

    // A mono 8 kHz FLAC stream of constant 4096-sample frames with the given frame numbers and no declared length.
    private static byte[] Numbered(IEnumerable<int> numbers)
    {
        var file = new List<byte>("fLaC"u8.ToArray()) { 0x80, 0, 0, 34, 0x10, 0, 0x10, 0, 0, 0, 0, 0, 0, 0, 0x01, 0xF4, 0x00, 0xF0 };
        file.AddRange(new byte[4 + 16]); // sample count and MD5 unknown
        foreach (int number in numbers)
        {
            var frame = new List<byte> { 0xFF, 0xF8, 0xC4, 0x08 };
            frame.AddRange(System.Text.Encoding.UTF8.GetBytes(char.ConvertFromUtf32(number)));
            frame.Add(Flac.FlacCrc.Crc8(frame.ToArray()));
            frame.AddRange(new byte[] { 0, 0x10, 0 });
            ushort crc = Flac.FlacCrc.Crc16(frame.ToArray());
            frame.Add((byte)(crc >> 8));
            frame.Add((byte)crc);
            file.AddRange(frame);
        }
        return [.. file];
    }

    [Fact]
    public void SilenceForMissingFlacFramesIsBounded()
    {
        // Jumps of 99 frames (50.7 s) each: silence stops at an hour. A jump of over a minute gets none.
        Assert.Equal(101 * 4096 + 71 * 99 * 4096L, Length(Numbered(Enumerable.Range(0, 101).Select(i => i * 100))));
        Assert.Equal(3 * 4096, Length(Numbered([0, 1000, 1001])));

        static long Length(byte[] file)
        {
            using var dec = AudioDecoder.Open(new MemoryStream(file), Registry);
            var buffer = new float[65536];
            long total = 0;
            int n;
            while ((n = dec.Read(buffer)) > 0) total += n;
            return total;
        }
    }

    [Theory]
    [InlineData("mp3", true)]
    [InlineData("mp3", false)]
    [InlineData("aac", true)]
    [InlineData("aac", false)]
    [InlineData("flac", true)]
    [InlineData("flac", false)]
    public void ATagOverTheMetadataLimitIsSkipped(string kind, bool seekable)
    {
        byte[] file = kind switch
        {
            "mp3" => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "mp3", "small_44100_2_joint.mp3")),
            "aac" => Aac(),
            _ => SixFrames().File,
        };
        Assert.Equal(Decode(file), Decode(Join([Id3(2 << 20), file]), seekable: seekable));

        // A tag that claims more than the file holds.
        var truncated = Join([Id3(2 << 20)[..1000], file]);
        Assert.Throws<AudioFormatException>(() => Decode(truncated, seekable: seekable));
    }

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
