using OneAudio.Aac;
using OneAudio.Amr;
using OneAudio.Flac;
using OneAudio.Mp3;
using OneAudio.Ogg;
using OneAudio.Opus;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Each limit holds on the paths it is documented for.</summary>
public class AppliedLimitTests
{
    private static readonly AudioLimits SmallPackets = new() { MaxPacketBytes = 8 };

    private static string Data(string relative) => ContainerTestEnv.TestData("../" + relative);

    private static void Refused(string limit, Action action) =>
        Assert.Equal(limit, Assert.Throws<AudioLimitExceededException>(action).LimitName);

    private static void ReadAll(IAudioDecoder decoder)
    {
        using (decoder)
        {
            var buffer = new float[4096 * decoder.Format.Channels];
            while (decoder.Read(buffer) > 0) { }
        }
    }

    [Fact]
    public void PacketLimitHoldsForAac()
    {
        Refused("MaxPacketBytes", () => ReadAll(new AacDecoder(AdtsPacketSource.Open(File.OpenRead(Data("containers/aac.aac"))), SmallPackets)));
        Refused("MaxPacketBytes", () =>
        {
            using var source = AdtsPacketSource.Open(File.OpenRead(Data("containers/aac.aac")), SmallPackets);
            source.TryReadPacket(out _);
        });
    }

    [Fact]
    public void PacketLimitHoldsForMp3Files() =>
        Refused("MaxPacketBytes", () => ReadAll(Mp3Decoder.Open(new MemoryStream(Mp3CodecTests.Encode()), SmallPackets)));

    [Fact]
    public void PacketLimitHoldsForAmr() => Refused("MaxPacketBytes", () =>
    {
        using var source = AmrPacketSource.Open(File.OpenRead(Data("containers/synthetic-nb.amr")), SmallPackets);
        while (source.TryReadPacket(out _)) { }
    });

    [Theory]
    [InlineData("flac/ogg_stereo16.oga")]
    [InlineData(null)]
    public void PacketLimitHoldsForFlacFramesAndPackets(string? file)
    {
        Refused("MaxPacketBytes", () => ReadAll(file is null
            ? FlacDecoder.Open(new MemoryStream(NativeFlac()), SmallPackets)
            : FlacCodec.Instance.CreateDecoder(OggPacketSource.Open(File.OpenRead(Data(file))), new AudioLimits { MaxPacketBytes = 100 })));
    }

    [Fact]
    public void MetadataAndSetupLimitsHoldForFlac()
    {
        byte[] file = NativeFlac();
        Refused("MaxMetadataBytes", () => FlacDecoder.Open(new MemoryStream(file), new AudioLimits { MaxMetadataBytes = 16 }).Dispose());
        Refused("MaxSetupBytes", () => FlacDecoder.Open(new MemoryStream(file), new AudioLimits { MaxSetupBytes = 1000 }).Dispose());
    }

    [Fact]
    public void MetadataLimitHoldsForTheVorbisSetupHeader()
    {
        byte[] file = new VorbisStreamBuilder().BuildFile(count: 4);
        var registry = new AudioCodecRegistry().AddOgg().AddVorbis();
        Refused("MaxMetadataBytes", () => AudioDecoder.Open(new MemoryStream(file), registry, new AudioLimits { MaxMetadataBytes = 64 }).Dispose());
    }

    [Fact]
    public void OpusPacketDecoderTakesLimits()
    {
        var decoder = new OpusDecoder(48000, 2, new AudioLimits { MaxPacketBytes = 2 });
        var pcm = new float[960 * 2];
        Assert.Equal(960, decoder.Decode([0xF8, 0], pcm));
        Refused("MaxPacketBytes", () => decoder.Decode([0xF8, 0, 0], new float[960 * 2]));
        Refused("MaxChannels", () => _ = new OpusDecoder(48000, 2, new AudioLimits { MaxChannels = 1 }));
    }

    [Fact]
    public void PacketLimitHoldsForVorbisAudioPackets()
    {
        byte[] file = new VorbisStreamBuilder().BuildFile(count: 4);
        var registry = new AudioCodecRegistry().AddOgg().AddVorbis();
        Refused("MaxPacketBytes", () => ReadAll(AudioDecoder.Open(new MemoryStream(file), registry, new AudioLimits { MaxPacketBytes = 1 })));
    }

    [Theory]
    [InlineData("MaxMetadataBytes")]
    [InlineData("MaxSetupBytes")]
    public void LimitsHoldForTheOpusStreamDecoder(string limit)
    {
        byte[] head = [.. "OpusHead"u8, 1, 2, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0];
        byte[] tags = [.. "OpusTags"u8, 0, 0, 0, 0, 0, 0, 0, 0];
        var limits = limit == "MaxSetupBytes" ? new AudioLimits { MaxSetupBytes = 1000 } : new AudioLimits { MaxMetadataBytes = 18 };
        Refused(limit, () => OpusCodec.Instance.CreateDecoder(new ListPacketSource(head, tags, [[0xF8, 0]], 960), limits).Dispose());
    }

    [Fact]
    public void MetadataLimitHoldsForTheAacConfiguration() => Refused("MaxMetadataBytes", () =>
        new AacDecoder(new AacPacketList([], [0x12, 0x10]), new AudioLimits { MaxMetadataBytes = 1 }).Dispose());

    private static byte[] NativeFlac()
    {
        var output = new MemoryStream();
        var pcm = new float[8192 * 2];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = MathF.Sin(i * 0.01f) * 0.5f;
        using (var encoder = new FlacEncoder(output, new AudioFormat(48000, 2, AudioFormat.DefaultMask(2), NativeSampleType.PcmSigned16, 16), leaveOpen: true))
            encoder.Write(pcm);
        return output.ToArray();
    }
}
