using OneAudio.Aac;
using OneAudio.Amr;
using OneAudio.Flac;
using OneAudio.Mp4;
using OneAudio.Ogg;
using OneAudio.Opus;
using OneAudio.Vorbis;
using OneAudio.Mp3;
using Xunit;

namespace OneAudio.Tests;

/// <summary>
/// A packet source that has nothing for the moment (returns false) and has packets again later, as a source fed from a
/// network does. Decoding across the pauses must give exactly the uninterrupted output.
/// </summary>
public class SourceResumeTests
{
    /// <summary>Returns false <see cref="Stalls"/> times before each chosen packet; packets are numbered from <see cref="Arm"/>.</summary>
    private sealed class DrySource(IPacketSource inner) : IPacketSource
    {
        private HashSet<int>? _dryAt;
        private int _index, _stalled;
        private bool _wasDry;
        public int Stalls = 2;
        public bool Hold; // dry until cleared
        public int Delivered { get; private set; } // since Arm
        public int PointsHit { get; private set; }

        public CodecId Codec => inner.Codec;
        public long LengthFrames => inner.LengthFrames;
        public bool CanSeek => inner.CanSeek;
        public ReadOnlyMemory<byte> CodecConfig => inner.CodecConfig;
        public int SampleRate => inner.SampleRate;
        public int Channels => inner.Channels;
        public int TimeScale => inner.TimeScale;
        public int PrimingFrames => inner.PrimingFrames;

        /// <summary>Restarts numbering; null means dry before every packet and before the end.</summary>
        public void Arm(HashSet<int>? dryAt)
        {
            _dryAt = dryAt;
            _index = _stalled = PointsHit = Delivered = 0;
            _wasDry = false;
        }

        public bool TakeStall()
        {
            bool was = _wasDry;
            _wasDry = false;
            return was;
        }

        public bool TryReadPacket(out PacketView packet)
        {
            if (Hold || ((_dryAt is null || _dryAt.Contains(_index)) && _stalled < Stalls))
            {
                if (!Hold && _stalled++ == 0) PointsHit++;
                _wasDry = true;
                packet = default;
                return false;
            }
            if (!inner.TryReadPacket(out packet)) return false;
            _index++;
            Delivered++;
            _stalled = 0;
            return true;
        }

        public void SeekToFrame(long frame, out long startFrame) => inner.SeekToFrame(frame, out startFrame);
        public void Dispose() => inner.Dispose();
    }

    private delegate IAudioDecoder Factory(IPacketSource source);

    private static (float[] Samples, long Position) Drain(IAudioDecoder d, DrySource src)
    {
        var all = new List<float>();
        int ch = d.Format.Channels;
        var buffer = new float[997 * ch];
        while (true)
        {
            int n = d.Read(buffer);
            if (n > 0) all.AddRange(buffer.AsSpan(0, n * ch));
            else if (!src.TakeStall()) return (all.ToArray(), d.PositionFrames);
        }
    }

    // Uninterrupted decode, then the same with pauses at the first packets, mid-stream, around the end, and everywhere.
    private static void CheckResume(Func<IPacketSource> open, Factory create)
    {
        var src = new DrySource(open());
        (float[] Samples, long Position) expected;
        int packets;
        src.Arm([]);
        using (var d = create(src))
        {
            src.Arm([]);
            expected = Drain(d, src);
            packets = src.Delivered;
        }
        Assert.NotEmpty(expected.Samples);
        Assert.True(packets > 4, $"only {packets} packets after open");

        int[] points = [0, 1, 2, packets / 2, packets - 2, packets - 1, packets];
        var runs = points.Select(p => (HashSet<int>?)[p]).Append([.. points]).Append(null);
        foreach (var dryAt in runs)
        {
            var s = new DrySource(open());
            s.Arm([]);
            using var d = create(s);
            s.Arm(dryAt);
            var got = Drain(d, s);
            string label = dryAt is null ? "every packet" : string.Join(",", dryAt);
            // A decoder that stops at the container's declared length never asks past the last packet.
            int planned = dryAt?.Count ?? packets + 1;
            int beyond = dryAt is null || dryAt.Contains(packets) ? 1 : 0;
            Assert.True(s.PointsHit >= planned - beyond && s.PointsHit <= planned, $"dry at {label}: {s.PointsHit} pauses happened");
            Assert.True(expected.Samples.Length == got.Samples.Length, $"dry at {label}: {got.Samples.Length} samples, expected {expected.Samples.Length}");
            Assert.True(expected.Samples.AsSpan().SequenceEqual(got.Samples), $"dry at {label}: samples differ");
            Assert.Equal(expected.Position, got.Position);
        }
    }

    // Seek while the data around the target has not arrived: the pre-roll must carry on where it stopped.
    private static void CheckSeekResume(Func<IPacketSource> open, Factory create)
    {
        long total;
        var probe = new DrySource(open());
        probe.Arm([]);
        using (var d = create(probe)) total = Drain(d, probe).Position;

        foreach (long target in new[] { 0, 1, total / 3, total / 2 + 1, total - 100, total })
        {
            var a = new DrySource(open());
            a.Arm([]);
            using var plain = create(a);
            plain.Seek(target);
            var expected = Drain(plain, a);

            var b = new DrySource(open());
            b.Arm([]);
            using var d = create(b);
            b.Arm(null);
            d.Seek(target);
            Assert.Equal(target, d.PositionFrames);
            var got = Drain(d, b);
            Assert.True(expected.Samples.AsSpan().SequenceEqual(got.Samples), $"seek {target}: {got.Samples.Length} samples, expected {expected.Samples.Length}");
            Assert.Equal(expected.Position, got.Position);
        }
    }

    private static void CheckDryPollingAllocatesNothing(Func<IPacketSource> open, Factory create)
    {
        var src = new DrySource(open());
        src.Arm([]);
        using var d = create(src);
        var buffer = new float[256 * d.Format.Channels];
        for (int i = 0; i < 8; i++) d.Read(buffer);
        src.Hold = true;
        while (d.Read(buffer) > 0) { }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int frames = 0;
        for (int i = 0; i < 1000; i++) frames += d.Read(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, frames);
        Assert.Equal(0, allocated);
        src.Hold = false;
        Assert.True(d.Read(buffer) > 0);
    }

    private static string Data(string relative) => ContainerTestEnv.TestData("../" + relative);

    private static Func<IPacketSource> Ogg(params string[] links) => () =>
        OggPacketSource.Open(new MemoryStream(links.SelectMany(l => File.ReadAllBytes(Data(l))).ToArray()));

    private static IAudioDecoder Opus(IPacketSource s) => OpusCodec.Instance.CreateDecoder(s, AudioLimits.Default);
    private static IAudioDecoder Vorbis(IPacketSource s) => VorbisCodec.Instance.CreateDecoder(s, AudioLimits.Default);
    private static IAudioDecoder Flac(IPacketSource s) => FlacCodec.Instance.CreateDecoder(s, AudioLimits.Default);
    private static IAudioDecoder Aac(IPacketSource s) => new AacDecoder(s, null, probeAtOpen: false);
    private static IAudioDecoder AmrNb(IPacketSource s) => AmrNbCodec.Instance.CreateDecoder(s, AudioLimits.Default);
    private static IAudioDecoder AmrWb(IPacketSource s) => AmrWbCodec.Instance.CreateDecoder(s, AudioLimits.Default);

    private static Func<IPacketSource> VorbisFile(int links, int trimEnd) => () =>
    {
        var file = new List<byte>();
        for (int i = 0; i < links; i++)
            file.AddRange(new VorbisStreamBuilder { Seed = 7 + i }.BuildFile(count: 40, trimEnd: trimEnd, packetsPerPage: 5, serial: (uint)(100 + i)));
        return OggPacketSource.Open(new MemoryStream(file.ToArray()));
    };

    [Theory]
    [InlineData("opus/celt-stereo.opus")]
    [InlineData("opus/silk-mono.opus")]
    [InlineData("opus/hybrid-mono.opus")]
    public void OpusResumes(string name) => CheckResume(Ogg(name), Opus);

    [Fact]
    public void ChainedOpusResumes() => CheckResume(Ogg("opus/silk-mono.opus", "opus/hybrid-mono.opus"), Opus);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 300)]
    [InlineData(3, 300)] // chained: pauses fall between a later link's three headers too
    public void VorbisResumes(int links, int trimEnd) => CheckResume(VorbisFile(links, trimEnd), Vorbis);

    [Theory]
    [InlineData("flac/ogg_stereo16.oga", 1)]
    [InlineData("flac/ogg_mono24.oga", 1)]
    [InlineData("flac/ogg_stereo16.oga", 3)]
    public void OggFlacResumes(string name, int links) => CheckResume(Ogg(Enumerable.Repeat(name, links).ToArray()), Flac);

    [Theory]
    [InlineData("containers/aac-stereo.mp4")]
    [InlineData("containers/aac-itunes-gapless.m4a")]
    [InlineData("heaac/sbr-explicit.m4a")]
    [InlineData("heaac/sbr-compatible.m4a")]
    [InlineData("heaac/sbrps-explicit.m4a")]
    public void AacFromMp4Resumes(string name) => CheckResume(() => Mp4PacketSource.Open(File.OpenRead(Data(name))), Aac);

    [Fact]
    public void Mp3Resumes() => CheckResume(Mp3Frames(), Mp3);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mp3SeekResumes(bool knowsPositions) => CheckSeekResume(Mp3Frames(knowsPositions), Mp3);

    private static Func<IPacketSource> Mp3Frames(bool knowsPositions = true)
    {
        byte[] file = Mp3CodecTests.Encode();
        return () => new Mp3FrameSource(file) { KnowsPositions = knowsPositions };
    }

    private static IAudioDecoder Mp3(IPacketSource s) => Mp3Codec.Instance.CreateDecoder(s, AudioLimits.Default);

    [Fact]
    public void AacFromAdtsResumes() => CheckResume(() => AdtsPacketSource.Open(File.OpenRead(Data("containers/aac.aac"))), Aac);

    // The open probe holds the units it read and replays them; a source dry from the start leaves a plain LC stream unchanged.
    [Fact]
    public void AacLcDryDuringTheOpenProbeResumes()
    {
        Func<IPacketSource> open = () => Mp4PacketSource.Open(File.OpenRead(Data("containers/aac-stereo.mp4")));
        var s = new DrySource(open());
        s.Arm([]);
        using var plain = new AacDecoder(s);
        var expected = Drain(plain, s);
        foreach (int at in new[] { 0, 3 })
        {
            var b = new DrySource(open()) { Stalls = 1 };
            b.Arm([at]);
            using var d = new AacDecoder(b);
            Assert.True(expected.Samples.AsSpan().SequenceEqual(Drain(d, b).Samples), $"dry at {at}");
        }
    }

    [Fact]
    public void AmrNbResumes() => CheckResume(() => AmrPacketSource.Open(File.OpenRead(Data("containers/synthetic-nb.amr"))), AmrNb);

    [Fact]
    public void AmrWbResumes() => CheckResume(() => AmrPacketSource.Open(File.OpenRead(Data("containers/synthetic-wb.awb"))), AmrWb);

    [Fact]
    public void OpusSeekResumes() => CheckSeekResume(Ogg("opus/celt-stereo.opus"), Opus);

    [Fact]
    public void OggFlacSeekResumes() => CheckSeekResume(Ogg("flac/ogg_stereo16.oga"), Flac);

    [Theory]
    [InlineData("containers/aac-stereo.mp4")]
    [InlineData("heaac/sbr-explicit.m4a")]
    public void AacSeekResumes(string name) => CheckSeekResume(() => Mp4PacketSource.Open(File.OpenRead(Data(name))), Aac);

    [Fact]
    public void AmrSeekResumes() => CheckSeekResume(() => AmrPacketSource.Open(File.OpenRead(Data("containers/synthetic-nb.amr"))), AmrNb);

    // Vorbis over a source other than Ogg seeks by counting packets; the count stops and carries on with the source.
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void VorbisSeekResumes(int trimEnd) => CheckSeekResume(VorbisFile(1, trimEnd), Vorbis);

    [Fact]
    public void DryPollingAllocatesNothing()
    {
        CheckDryPollingAllocatesNothing(Ogg("opus/celt-stereo.opus"), Opus);
        CheckDryPollingAllocatesNothing(VorbisFile(1, 0), Vorbis);
        CheckDryPollingAllocatesNothing(Ogg("flac/ogg_stereo16.oga"), Flac);
        CheckDryPollingAllocatesNothing(() => Mp4PacketSource.Open(File.OpenRead(Data("containers/aac-stereo.mp4"))), Aac);
        CheckDryPollingAllocatesNothing(() => AmrPacketSource.Open(File.OpenRead(Data("containers/synthetic-nb.amr"))), AmrNb);
    }
}
