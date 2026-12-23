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

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
