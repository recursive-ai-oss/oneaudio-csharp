using System.Buffers.Binary;

using OneAudio.Ogg;
using OneAudio.Opus;

using Xunit;

namespace OneAudio.Tests;

/// <summary>A lost or damaged Ogg page leaves silence in its place, so what follows stays where it belongs.</summary>
public class OggLostPageTests
{
    private static readonly AudioCodecRegistry Registry = new AudioCodecRegistry().AddOgg().AddOpus().AddVorbis();

    private static (float[] Pcm, int Channels) Decode(byte[] file, bool seekable = true)
    {
        using Stream s = seekable ? new MemoryStream(file) : new OggTestFiles.ForwardOnly(file);
        using var d = AudioDecoder.Open(s, Registry);
        return (OggTestFiles.ReadToEnd(d), d.Format.Channels);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(5, true)]
    public void Opus_lost_page_is_silence(int packetsPerPage, bool seekable)
    {
        byte[] file = OggTestFiles.Opus(packetsPerPage, start: 0);
        var (intact, ch) = Decode(file, seekable);
        var pages = OggTestFiles.Pages(file);
        int lost = pages.Count / 2;
        long before = OggTestFiles.Granule(pages[lost - 1]) - 312, after = OggTestFiles.Granule(pages[lost]) - 312;

        foreach (byte[] damaged in new[] { OggTestFiles.Without(pages, lost), OggTestFiles.Corrupted(pages, lost) })
        {
            var (got, _) = Decode(damaged, seekable);
            Assert.Equal(intact.Length, got.Length);
            Assert.Equal(intact[..(int)(before * ch)], got[..(int)(before * ch)]);
            Assert.All(got[(int)(before * ch)..(int)(after * ch)], v => Assert.Equal(0f, v));
            // The decoder restarts after the hole and has converged well within 200 ms.
            int from = (int)(after + 9600) * ch;
            Assert.True(OggTestFiles.MaxDifference(intact.AsSpan(from), got.AsSpan(from)) < 0.01f);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(6, true)]
    public void Vorbis_lost_page_is_silence(int packetsPerPage, bool seekable)
    {
        byte[] file = new VorbisStreamBuilder().BuildFile(96, packetsPerPage: packetsPerPage);
        var (intact, ch) = Decode(file, seekable);
        var pages = OggTestFiles.Pages(file);
        int lost = pages.Count / 2;
        long before = OggTestFiles.Granule(pages[lost - 1]), after = OggTestFiles.Granule(pages[lost]);

        var (got, _) = Decode(OggTestFiles.Without(pages, lost), seekable);

        Assert.Equal(intact.Length, got.Length);
        Assert.Equal(intact[..(int)(before * ch)], got[..(int)(before * ch)]);
        Assert.All(got[(int)(before * ch)..(int)(after * ch)], v => Assert.Equal(0f, v));
        // The first packet after the hole only primes the overlap; one long block later the output is exact again.
        int from = (int)(after + 2048) * ch;
        Assert.Equal(intact[from..], got[from..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Seeking_around_a_lost_page_agrees_with_reading_through(bool opus)
    {
        byte[] file = opus ? OggTestFiles.Opus(3, start: 0) : new VorbisStreamBuilder().BuildFile(96, packetsPerPage: 3);
        var pages = OggTestFiles.Pages(file);
        byte[] damaged = OggTestFiles.Without(pages, pages.Count / 2);
        var (linear, ch) = Decode(damaged);
        using var d = AudioDecoder.Open(new MemoryStream(damaged), Registry);
        var buf = new float[500 * ch];
        for (long at = 0; at + 500 < linear.Length / ch; at += 1777)
        {
            d.Seek(at);
            int n = 0, r;
            while (n < 500 && (r = d.Read(buf.AsSpan(n * ch))) > 0) n += r;
            Assert.Equal(500, n);
            Assert.True(OggTestFiles.MaxDifference(linear.AsSpan((int)at * ch, buf.Length), buf) < (opus ? 0.05f : 1e-6f), $"seek to {at}");
        }
    }
}
