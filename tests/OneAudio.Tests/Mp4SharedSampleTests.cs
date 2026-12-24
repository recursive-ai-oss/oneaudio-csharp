using System.Buffers.Binary;
using OneAudio.Mp4;
using Xunit;

namespace OneAudio.Tests;

/// <summary>A sample table must not have a small file read many times over.</summary>
public class Mp4SharedSampleTests
{
    private const int Samples = 300, Size = 64 * 1024;

    // A written file whose table is then changed to one sample a chunk, every chunk where the first sample is.
    private static byte[] Build()
    {
        var stream = new MemoryStream();
        using (var writer = Mp4AudioWriter.CreateAac(stream, 44100, 1, new byte[] { 0x12, 0x08 }, 0, leaveOpen: true))
        {
            var sample = new byte[Size];
            for (int i = 0; i < Samples; i++) writer.AddSample(sample, 1024);
            writer.Finish(Samples * 1024L);
        }
        byte[] file = stream.ToArray();
        int stco = file.AsSpan().IndexOf("stco"u8) - 4;
        uint first = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stco + 16));
        int grown = (Samples - 1) * 4;
        var result = new byte[file.Length + grown];
        file.AsSpan(0, stco + 20).CopyTo(result);
        file.AsSpan(stco + 20).CopyTo(result.AsSpan(stco + 20 + grown));
        for (int i = 0; i < Samples; i++) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(stco + 16 + 4 * i), first);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(stco + 12), Samples);
        // The table and every box around it grew.
        foreach (var type in new[] { "moov", "trak", "mdia", "minf", "stbl", "stco" })
        {
            int at = result.AsSpan().LastIndexOf(System.Text.Encoding.ASCII.GetBytes(type)) - 4;
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(at), BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(at)) + (uint)grown);
        }
        int stsc = result.AsSpan().LastIndexOf("stsc"u8);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(stsc + 16), 1); // samples per chunk
        return result;
    }

    [Fact]
    public void SamplesThatShareTheirBytesAreRefusedBeforeTheFileHasBeenReadManyTimes()
    {
        using var source = Mp4PacketSource.Open(new MemoryStream(Build()));
        for (int pass = 0; pass < 2; pass++)
        {
            int read = 0;
            Assert.Throws<AudioFormatException>(() =>
            {
                while (source.TryReadPacket(out _)) read++;
            });
            Assert.InRange(read, 60, 80); // four megabytes beyond twice the bytes used
            source.SeekToFrame(0, out _);
        }
    }
}
