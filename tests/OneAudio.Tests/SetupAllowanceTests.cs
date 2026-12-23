using OneAudio.Vorbis;
using Xunit;

namespace OneAudio.Tests;

public class SetupAllowanceTests
{
    // Internet radio recordings are chains of hundreds of short streams, each with its own setup headers.
    [Fact]
    public void ALongChainOfOrdinaryLinksOpensAndPlays()
    {
        var file = new List<byte>();
        for (int i = 0; i < 400; i++)
            file.AddRange(new VorbisStreamBuilder().BuildFile(count: 4, serial: (uint)(100 + i)));
        var registry = new AudioCodecRegistry().AddOgg().AddVorbis();
        using var decoder = AudioDecoder.Open(new MemoryStream([.. file]), registry);
        var buffer = new float[4096];
        long frames = 0;
        for (int n; (n = decoder.Read(buffer)) > 0;) frames += n;
        Assert.Equal(decoder.LengthFrames, frames);
        decoder.Seek(frames / 2);
        Assert.True(decoder.Read(buffer) > 0);
    }

    [Fact]
    public void SetupIsHeldInProportionToTheBytesRead()
    {
        var allowance = new SetupAllowance(AudioLimits.Default with { MaxSetupBytes = 1000 });
        allowance.Spend(2000);
        var refused = Assert.Throws<AudioLimitExceededException>(() => allowance.Spend(1));
        Assert.Equal(nameof(AudioLimits.MaxSetupBytes), refused.LimitName);
        allowance.Read(10);
        allowance.Spend(10 * SetupAllowance.PerByte);
        Assert.Throws<AudioLimitExceededException>(() => allowance.Spend(1));
    }
}
