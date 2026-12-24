using OneAudio.Aac;
using OneAudio.Mp3;
using Xunit;

namespace OneAudio.Tests;

/// <summary>An edit list that cuts away nearly everything must not have all of it decoded.</summary>
public class PrimingDiscardedWorkTests
{
    private static float[] ReadAll<T>(T d) where T : IAudioDecoder
    {
        var all = new List<float>();
        var buffer = new float[777 * d.Format.Channels];
        int n;
        while ((n = d.Read(buffer)) > 0) all.AddRange(buffer.AsSpan(0, n * d.Format.Channels));
        return [.. all];
    }

    [Fact]
    public void AacPrimingThatDwarfsTheSoundIsSoughtPast()
    {
        var encoder = new AacEncoder(44100, 1);
        var random = new Random(1);
        var pcm = new float[AacEncoder.FrameLength];
        var units = new List<byte[]>();
        while (units.Count < 500)
        {
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (float)(random.NextDouble() - 0.5) * 0.3f;
            encoder.Write(pcm);
            while (units.Count < 500 && encoder.TryReadPacket(out var packet)) units.Add(packet.Data.ToArray());
        }
        byte[] config = encoder.AudioSpecificConfig.ToArray();
        const int Priming = 500 * 1024 - 3000;

        float[] linear;
        using (var d = new AacDecoder(new AacPacketList(units, config, 44100), null, probeAtOpen: false)) linear = ReadAll(d);
        using var cut = new AacDecoder(new AacPacketList(units, config, 44100, Priming), null, probeAtOpen: false);
        Assert.Equal(linear[Priming..], ReadAll(cut));
        Assert.InRange(cut.UnitsDecoded, 3, 6);
    }

    [Fact]
    public void Mp3PrimingThatDwarfsTheSoundIsSoughtPast()
    {
        byte[] file = Mp3CodecTests.Encode(44100, 2);
        const int Priming = 80_000, Length = 3000;
        var plain = new Mp3FrameSource(file) { PrimingFrames = 0 };
        float[] linear;
        using (var d = new Mp3PacketDecoder(plain, AudioLimits.Default)) linear = ReadAll(d);
        var source = new Mp3FrameSource(file) { PrimingFrames = Priming, LengthFrames = Length };
        using var cut = new Mp3PacketDecoder(source, AudioLimits.Default);
        float[] got = ReadAll(cut);
        Assert.Equal(Length * 2, got.Length);
        for (int i = 0; i < got.Length; i++) Assert.Equal(linear[Priming * 2 + i], got[i], 1e-6f);
        Assert.InRange(cut.FramesDecoded, 3, 56); // the pre-roll, against 73 and more before
    }
}
