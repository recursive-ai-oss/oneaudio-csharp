using OneAudio.Mp3;
using OneAudio.Ogg;
using OneAudio.Opus;
using Xunit;

namespace OneAudio.Tests;

public class ResampledWriterLengthTests
{
    private static float[] Tone(int frames) => [.. Enumerable.Range(0, frames).Select(i => 0.25f * MathF.Sin(i * 0.05f))];

    private static long Length(MemoryStream file, AudioCodecRegistry registry)
    {
        using var decoder = AudioDecoder.Open(new MemoryStream(file.ToArray()), registry);
        var buffer = new float[4096];
        long frames = 0;
        int n;
        while ((n = decoder.Read(buffer)) > 0) frames += n;
        return frames;
    }

    [Theory]
    [InlineData(44100, 132300, 144000)]
    [InlineData(44100, 44100, 48000)]
    [InlineData(44100, 100000, 108844)]
    [InlineData(44100, 1, 1)]
    [InlineData(22050, 22050, 48000)]
    [InlineData(32000, 32001, 48002)]
    [InlineData(88200, 88200, 48000)]
    [InlineData(96000, 96001, 48001)]
    [InlineData(8000, 8000, 48000)]
    public void Opus_holds_the_input_length(int rate, int frames, long expected)
    {
        var file = new MemoryStream();
        using (var writer = new OpusFileWriter(file, new OpusFileWriterSettings { InputSampleRate = rate, Channels = 1 }, leaveOpen: true))
            writer.Write(Tone(frames));
        Assert.Equal(expected, Length(file, new AudioCodecRegistry().AddOgg().AddOpus()));
    }

    [Theory]
    [InlineData(11025, 11025, 16000)]
    [InlineData(8000, 8000, 16000)]
    [InlineData(88200, 88200, 48000)]
    [InlineData(96000, 96001, 48001)]
    [InlineData(64000, 64000, 48000)]
    public void Mp3_holds_the_input_length(int rate, int frames, long expected)
    {
        var file = new MemoryStream();
        using (var writer = new Mp3FileWriter(file, new Mp3FileWriterSettings { InputSampleRate = rate, Channels = 1 }, leaveOpen: true))
            writer.Write(Tone(frames));
        Assert.Equal(expected, Length(file, new AudioCodecRegistry().AddMp3()));
    }
}
