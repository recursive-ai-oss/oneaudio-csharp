using System.Buffers.Binary;

using Xunit;

using OneAudio.Ogg;

namespace OneAudio.Tests;

/// <summary>Small Ogg files for tests, and page-level edits of them.</summary>
internal static class OggTestFiles
{
    /// <summary>The packets of a test Opus file, repacked; <paramref name="start"/> is added to every granule position.</summary>
    public static byte[] Opus(int packetsPerPage, long start, uint serial = 7)
    {
        var packets = new List<byte[]>();
        using (var src = OggPacketSource.Open(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "testdata", "opus", "celt-stereo.opus"))))
            while (src.TryReadPacket(out var p)) packets.Add(p.Data.ToArray());

        var granules = new List<long> { 0, 0 };
        var breaks = new HashSet<int> { 1 };
        long total = start;
        for (int i = 2; i < packets.Count; i++)
        {
            total += OneAudio.Opus.OpusPacket.GetSampleCount(packets[i], 48000);
            bool last = (i - 1) % packetsPerPage == 0 || i == packets.Count - 1;
            granules.Add(last ? total : -1);
            if (last) breaks.Add(i);
        }
        return new OggBuilder().AddStream(serial, packets, granules, 1 << 30, breaks).ToArray();
    }

    public static List<byte[]> Pages(byte[] file)
    {
        var pages = new List<byte[]>();
        for (int at = 0; at < file.Length;)
        {
            int length = 27 + file[at + 26];
            for (int i = 0; i < file[at + 26]; i++) length += file[at + 27 + i];
            pages.Add(file.AsSpan(at, length).ToArray());
            at += length;
        }
        return pages;
    }

    public static long Granule(byte[] page) => BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(6));

    public static byte[] Without(List<byte[]> pages, int index) => [.. pages.Where((_, i) => i != index).SelectMany(p => p)];

    public static byte[] Corrupted(List<byte[]> pages, int index) =>
        [.. pages.SelectMany((p, i) => i == index ? [.. p[..^1], (byte)(p[^1] ^ 1)] : p)];

    public static float[] ReadToEnd(IAudioDecoder d)
    {
        var all = new List<float>();
        var buf = new float[d.Format.Channels * 1000];
        int n;
        while ((n = d.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n * d.Format.Channels));
        return [.. all];
    }

    public static float MaxDifference(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Assert.Equal(a.Length, b.Length);
        float max = 0;
        for (int i = 0; i < a.Length; i++) max = Math.Max(max, Math.Abs(a[i] - b[i]));
        return max;
    }

    public sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
