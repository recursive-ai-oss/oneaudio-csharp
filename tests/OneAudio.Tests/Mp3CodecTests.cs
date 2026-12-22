using OneAudio.Mp3;
using OneAudio.Mp4;
using Xunit;

namespace OneAudio.Tests;

/// <summary>The frames of an MP3 file as a container would give them: one a packet, the encoder delay as priming.</summary>
internal sealed class Mp3FrameSource : IPacketSource
{
    private readonly List<byte[]> _frames = [];
    private readonly int _spf;
    private int _next;

    /// <summary>Whether a seek says where it landed. A source that does not can only be trusted at its first packet.</summary>
    public bool KnowsPositions = true;

    public Mp3FrameSource(byte[] file)
    {
        for (int at = 0; at + 4 <= file.Length && Mp3Header.TryParse(file.AsSpan(at), out var h) && at + h.FrameBytes <= file.Length; at += h.FrameBytes)
        {
            var frame = file.AsSpan(at, h.FrameBytes);
            var tag = MpegTag.Parse(h, frame);
            if (tag.IsInfoFrame)
            {
                PrimingFrames = tag.Delay + 529;
                LengthFrames = tag.Frames * h.SamplesPerFrame - tag.Delay - tag.Padding;
                continue;
            }
            _frames.Add(frame.ToArray());
            SampleRate = h.SampleRate;
            _spf = h.SamplesPerFrame;
        }
    }

    public CodecId Codec => CodecId.Mp3;
    public long LengthFrames { get; private set; }
    public int PrimingFrames { get; private set; }
    public int SampleRate { get; private set; }
    public bool CanSeek => true;

    public bool TryReadPacket(out PacketView packet)
    {
        packet = default;
        if (_next >= _frames.Count) return false;
        packet = new PacketView(_frames[_next++], -1, false);
        return true;
    }

    public void SeekToFrame(long frame, out long startFrame)
    {
        _next = (int)Math.Clamp((frame + PrimingFrames) / _spf, 0, _frames.Count);
        startFrame = (long)_next * _spf - PrimingFrames;
        if (!KnowsPositions && frame > -PrimingFrames) startFrame = LengthFrames;
    }

    public void Dispose() { }
}

public class Mp3CodecTests
{
    /// <summary>Two seconds or so of tones with clicks, so long and short blocks and the bit reservoir are all in use.</summary>
    internal static byte[] Encode(int rate = 44100, int channels = 2)
    {
        var pcm = new float[rate * 5 / 2 * channels];
        var random = new Random(3);
        for (int i = 0; i < pcm.Length; i++)
        {
            int t = i / channels;
            pcm[i] = 0.3f * MathF.Sin(t * 0.05f * (1 + i % channels)) + (t % 7000 < 200 ? (float)random.NextDouble() - 0.5f : 0);
        }
        var output = new MemoryStream();
        using (var writer = new Mp3FileWriter(output, new Mp3FileWriterSettings { InputSampleRate = rate, Channels = channels }, leaveOpen: true))
            writer.Write(pcm);
        return output.ToArray();
    }

    private static float[] ReadAll(IAudioDecoder d)
    {
        var all = new List<float>();
        var buffer = new float[997 * d.Format.Channels];
        for (int n; (n = d.Read(buffer)) > 0;) all.AddRange(buffer.AsSpan(0, n * d.Format.Channels));
        return [.. all];
    }

    private static IAudioDecoder Create(IPacketSource source) =>
        new AudioCodecRegistry().AddMp3().GetCodec(CodecId.Mp3).CreateDecoder(source, AudioLimits.Default);

    [Theory]
    [InlineData(44100, 2)]
    [InlineData(22050, 1)]
    public void DecodesPacketsAsTheFileDecoderDoesAndSeeksExactly(int rate, int channels)
    {
        byte[] file = Encode(rate, channels);
        float[] expected;
        using (var whole = Mp3Decoder.Open(new MemoryStream(file))) expected = ReadAll(whole);

        foreach (bool knows in new[] { true, false })
        {
            using var d = Create(new Mp3FrameSource(file) { KnowsPositions = knows });
            Assert.True(d.CanSeek);
            long length = d.LengthFrames;
            Assert.Equal(expected.Length / channels, length);
            Assert.Equal(expected, ReadAll(d));
            foreach (long target in new[] { length / 2 + 5, 1, 0, Math.Min(length, 1152 * 49), length - 3, length / 3, length })
            {
                d.Seek(target);
                Assert.Equal(target, d.PositionFrames);
                Assert.True(expected.AsSpan((int)target * channels).SequenceEqual(ReadAll(d)), $"seek to {target}, positions {knows}");
                Assert.Equal(length, d.PositionFrames);
            }
        }
    }

    [Fact]
    public void Mp3InMp4DecodesAsTheFileAndSeeksExactly()
    {
        Assert.SkipUnless(ContainerTestEnv.Ffmpeg is { } tool && File.Exists(tool), "ffmpeg not found.");
        string dir = Directory.CreateTempSubdirectory("oneaudio-mp3").FullName;
        try
        {
            string mp3 = Path.Combine(dir, "a.mp3"), mp4 = Path.Combine(dir, "a.mp4");
            File.WriteAllBytes(mp3, Encode());
            ContainerTestEnv.Run(ContainerTestEnv.Ffmpeg!, "-v", "error", "-i", mp3, "-c", "copy", mp4);
            float[] expected;
            using (var whole = Mp3Decoder.Open(File.OpenRead(mp3))) expected = ReadAll(whole);

            using var d = Create(Mp4PacketSource.Open(File.OpenRead(mp4)));
            float[] got = ReadAll(d);
            // A stream copy into MP4 loses the end padding, so the MP4 runs on to the end of the last frame or so.
            int common = Math.Min(got.Length, expected.Length);
            Assert.InRange(got.Length, expected.Length, expected.Length + 2 * (1152 + 529));
            Assert.True(expected.AsSpan(0, common).SequenceEqual(got.AsSpan(0, common)));
            foreach (long target in new long[] { 60000, 7, 100001 })
            {
                d.Seek(target);
                Assert.True(got.AsSpan((int)target * 2).SequenceEqual(ReadAll(d)), $"seek to {target}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DamagedPacketsKeepTheirPlaceAndOtherDataIsRefused()
    {
        var source = new Mp3FrameSource(Encode());
        using var d = Create(new Damaged(source));
        Assert.Equal(source.LengthFrames * 2, ReadAll(d).Length);
        Assert.Throws<AudioFormatException>(() => Create(new Mp3FrameSource([])));
    }

    // Every third packet after the first is cut short or overwritten.
    private sealed class Damaged(IPacketSource inner) : IPacketSource
    {
        private int _index;
        public CodecId Codec => inner.Codec;
        public long LengthFrames => inner.LengthFrames;
        public int PrimingFrames => inner.PrimingFrames;
        public int SampleRate => inner.SampleRate;
        public bool CanSeek => inner.CanSeek;
        public void SeekToFrame(long frame, out long startFrame) => inner.SeekToFrame(frame, out startFrame);
        public void Dispose() => inner.Dispose();

        public bool TryReadPacket(out PacketView packet)
        {
            if (!inner.TryReadPacket(out packet)) return false;
            if (++_index % 3 == 0)
            {
                byte[] data = packet.Data.ToArray();
                if (_index % 2 == 0) data.AsSpan(4).Fill(0xFF);
                else data = data[..(_index % 40)];
                packet = new PacketView(data, -1, false);
            }
            return true;
        }
    }
}
