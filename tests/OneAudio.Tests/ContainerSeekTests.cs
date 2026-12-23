using OneAudio.Aac;
using OneAudio.Amr;
using OneAudio.Ogg;
using OneAudio.Opus;
using OneAudio.Vorbis;
using Xunit;

namespace OneAudio.Tests;

/// <summary>Seeking over packet sources that behave like a video container's audio track.</summary>
public class ContainerSeekTests
{
    public enum Timeline
    {
        /// <summary>Audio starting at zero, exact positions and timestamps.</summary>
        Exact,
        /// <summary>Positions rounded to whole milliseconds, audio starting at zero.</summary>
        Milliseconds,
        /// <summary>Audio starting about half a second late, positions reported on the container's clock.</summary>
        Late,
        /// <summary>As <see cref="Late"/> with exact positions, as an MP4 with an empty edit gives.</summary>
        LateExact,
        /// <summary>No landing time is ever known: every seek reports the track length (-1 when that is unknown).</summary>
        Unknown,
        /// <summary>Landing times are unknown from the middle of the stream on.</summary>
        UnknownTail,
        /// <summary>Every seek claims to have landed after its target.</summary>
        Overshoot,
        /// <summary>
        /// Audio starting late, where a landing on the first packet reports zero (the start of the cluster that holds
        /// it) and any other reports the packet's own time.
        /// </summary>
        LateClustered,
        /// <summary><see cref="LateClustered"/> over an audio-only file whose first landing is honest, with no packet timestamps.</summary>
        Untimed,
    }

    private sealed record Track(CodecId Codec, byte[][] Headers, byte[][] Packets, int[] Starts, int End, int Rate, int Channels, int Priming, byte[] Config);

    private sealed class ContainerSource(Track track, Timeline timeline, bool withLength) : IPacketSource
    {
        private const double Delay = 0.4995; // seconds
        private int _header, _next;

        public int Seeks { get; private set; }
        public CodecId Codec => track.Codec;
        public long LengthFrames => withLength ? track.End - track.Priming : -1;
        public bool CanSeek => true;
        public ReadOnlyMemory<byte> CodecConfig => track.Config;
        public int SampleRate => track.Config.Length > 0 || track.Codec == CodecId.AmrNb ? track.Rate : 0;
        public int Channels => track.Channels;
        public int PrimingFrames => track.Priming;
        public int TimeScale => timeline switch { Timeline.Untimed => 0, Timeline.Exact or Timeline.LateExact => track.Rate, _ => 1000 };

        public bool TryReadPacket(out PacketView packet)
        {
            if (_header < track.Headers.Length) { packet = new PacketView(track.Headers[_header++], -1, true); return true; }
            if (_next >= track.Packets.Length) { packet = default; return false; }
            // Timestamps sit on the same clock as positions, before the priming is taken off.
            long time = TimeScale == 0 ? 0 : (long)Math.Round((double)(TimeOf(_next) + (timeline == Timeline.LateExact ? track.Priming : 0)) * TimeScale / track.Rate);
            if (timeline == Timeline.Exact) time = track.Starts[_next];
            packet = new PacketView(track.Packets[_next++], -1, false, time, 0);
            return true;
        }

        // Where the container says packet i starts, in frames after the priming.
        private long TimeOf(int i)
        {
            double at = track.Starts[i] - track.Priming;
            if (timeline == Timeline.Exact) return (long)at;
            if (timeline is Timeline.Late or Timeline.LateExact or Timeline.LateClustered or Timeline.Untimed) at += Delay * track.Rate;
            if (timeline == Timeline.LateExact) return (long)at;
            long ms = (long)Math.Round(at * 1000 / track.Rate);
            return (long)Math.Floor(ms * (double)track.Rate / 1000);
        }

        public void SeekToFrame(long frame, out long startFrame)
        {
            Assert.True(++Seeks < 1000, "the decoder keeps seeking");
            _header = track.Headers.Length;
            if (LengthFrames >= 0 && frame >= LengthFrames) { _next = track.Packets.Length; startFrame = LengthFrames; return; }
            int i = 0;
            while (i + 1 < track.Packets.Length && TimeOf(i + 1) <= frame) i++;
            _next = i;
            bool unknown = timeline == Timeline.Unknown || (timeline == Timeline.UnknownTail && i > track.Packets.Length / 2);
            startFrame = unknown ? LengthFrames
                : timeline == Timeline.Overshoot ? frame + 5000
                : timeline == Timeline.LateClustered && i == 0 ? 0
                : TimeOf(i);
        }

        public void Dispose() { }
    }

    private static float[] Noise(int frames, int channels)
    {
        var rng = new Random(7);
        var pcm = new float[frames * channels];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (float)(rng.NextDouble() - 0.5) * (i / 9000 % 2 == 0 ? 0.6f : 0.05f);
        return pcm;
    }

    private static Track Aac()
    {
        var enc = new AacEncoder(48000, 1);
        var pcm = Noise(48000 * 3, 1);
        var packets = new List<byte[]>();
        void Drain() { while (enc.TryReadPacket(out var p)) packets.Add(p.Data.ToArray()); }
        for (int at = 0; at < pcm.Length; Drain()) at += enc.Write(pcm.AsSpan(at));
        enc.Finish();
        Drain();
        var starts = Enumerable.Range(0, packets.Count).Select(i => i * 1024).ToArray();
        return new Track(CodecId.Aac, [], [.. packets], starts, packets.Count * 1024, 48000, 1, 1024, enc.AudioSpecificConfig.ToArray());
    }

    private static Track Opus()
    {
        var enc = new OpusEncoder(new OpusEncoderSettings { SampleRate = 48000, Channels = 1 });
        // A rising tone: Opus converges to it after a seek, and a position error still shows.
        var pcm = new float[48000 * 3];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (float)(0.4 * Math.Sin(2 * Math.PI * i / 48000 * (200 + 100.0 * i / 48000)));
        var packets = new List<byte[]>();
        var buf = new byte[4000];
        for (int at = 0; at + 960 <= pcm.Length; at += 960)
            packets.Add(buf.AsSpan(0, enc.Encode(pcm.AsSpan(at, 960), 960, buf)).ToArray());
        byte[] head = [.. "OpusHead"u8, 1, 1, 0x38, 0x01, 0x80, 0xBB, 0, 0, 0, 0, 0]; // pre-skip 312
        byte[] tags = [.. "OpusTags"u8, 0, 0, 0, 0, 0, 0, 0, 0];
        var starts = Enumerable.Range(0, packets.Count).Select(i => i * 960).ToArray();
        return new Track(CodecId.Opus, [head, tags], [.. packets], starts, packets.Count * 960, 48000, 0, 0, []);
    }

    private static Track Vorbis()
    {
        var file = new VorbisStreamBuilder { Channels = 2 }.BuildFile(count: 300);
        using var ogg = OggPacketSource.Open(new MemoryStream(file));
        var headers = new List<byte[]>();
        var packets = new List<byte[]>();
        while (ogg.TryReadPacket(out var p)) (p.IsHeader ? headers : packets).Add(p.Data.ToArray());
        // Block starts only place the source's seeks; short and long blocks alternate, so an average is enough.
        using var d = Open(new Track(CodecId.Vorbis, [.. headers], [.. packets], new int[packets.Count], 0, 44100, 0, 0, []), Timeline.Milliseconds, false);
        int frames = ReadAll(d).Length / 2;
        var starts = Enumerable.Range(0, packets.Count).Select(i => (int)((long)frames * i / packets.Count)).ToArray();
        return new Track(CodecId.Vorbis, [.. headers], [.. packets], starts, frames, 44100, 0, 0, []);
    }

    private static string AmrFile => Path.Combine(AppContext.BaseDirectory, "testdata", "containers", "synthetic-nb.amr");

    private static Track Amr()
    {
        using var amr = AmrPacketSource.Open(File.OpenRead(AmrFile));
        var packets = new List<byte[]>();
        while (amr.TryReadPacket(out var p)) packets.Add(p.Data.ToArray());
        var starts = Enumerable.Range(0, packets.Count).Select(i => i * 160).ToArray();
        return new Track(CodecId.AmrNb, [], [.. packets], starts, packets.Count * 160, 8000, 1, 0, []);
    }

    private static IAudioDecoder Open(Track track, Timeline timeline, bool withLength)
    {
        var source = new ContainerSource(track, timeline, withLength);
        var codecs = new AudioCodecRegistry().AddAac().AddOpus().AddVorbis().AddAmrNb();
        return codecs.GetCodec(track.Codec).CreateDecoder(source, AudioLimits.Default);
    }

    private static float[] ReadAll(IAudioDecoder d)
    {
        var all = new List<float>();
        var buf = new float[4096];
        int n;
        while ((n = d.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n * d.Format.Channels));
        return [.. all];
    }

    // AAC and Vorbis rebuild their whole state from the previous block, so they must equal the linear decode. Opus and
    // AMR only converge after their pre-roll, so they are held to a seek that is known to be good.
    private static void CheckSeeks(Func<Track> make, Timeline timeline, bool withLength, float tolerance = 0, Func<IAudioDecoder>? reference = null)
    {
        var track = make();
        float[] linear;
        using (var d = Open(track, Timeline.Exact, withLength)) linear = ReadAll(d);

        // A seek that never returns must fail the test rather than hang the run.
        var run = Task.Run(() =>
        {
            using var d = Open(track, timeline, withLength);
            using var exact = reference?.Invoke();
            Assert.True(d.CanSeek);
            int ch = d.Format.Channels;
            long length = linear.Length / ch;
            var rng = new Random(3);
            var frames = new List<long> { 0, 1, 959, 960, 1023, 1024, 1025, 5000, length / 2, length - 1500, length - 1, length, 0 };
            for (int i = 0; i < 40; i++) frames.Add(rng.NextInt64(length));
            var buf = new float[1500 * ch];
            foreach (long f in frames)
            {
                d.Seek(f);
                Assert.Equal(f, d.PositionFrames);
                int got = 0, n;
                while (got < buf.Length && (n = d.Read(buf.AsSpan(got))) > 0) got += n * ch;
                Assert.True(got == Math.Min(buf.Length, linear.Length - f * ch), $"{got / ch} frames after seeking to {f} of {length}");
                var expected = linear.AsSpan((int)f * ch, got);
                if (exact is null)
                {
                    Assert.True(buf.AsSpan(0, got).SequenceEqual(expected), $"samples differ after seeking to {f} of {length}");
                    continue;
                }
                // With pre-roll: the same samples as a seek over a source with exact positions. Where the decoder could
                // not use the landing position it decodes from the start, which gives the linear samples themselves.
                exact.Seek(f);
                var other = new float[got];
                for (int at = 0; at < got && (n = exact.Read(other.AsSpan(at))) > 0; at += n * ch) { }
                // Landing further back than the reference did is as good: more pre-roll, at least as close to the linear decode.
                double mine = 0, theirs = 0;
                for (int i = 0; i < got; i++)
                {
                    mine += (buf[i] - expected[i]) * (double)(buf[i] - expected[i]);
                    theirs += (other[i] - expected[i]) * (double)(other[i] - expected[i]);
                }
                Assert.True(buf.AsSpan(0, got).SequenceEqual(other) || mine <= theirs * 1.3 + got * 1e-8, $"samples differ after seeking to {f} of {length}: error {mine}, reference {theirs}");
                // And the reference itself is in the right place.
                Assert.True(theirs <= got * tolerance * tolerance, $"seek to {f} does not converge: rms {Math.Sqrt(theirs / got)}");
            }
        });
        Assert.True(run.Wait(TimeSpan.FromSeconds(60)), "seek did not return");
    }

    public static TheoryData<Timeline, bool> Cases()
    {
        var data = new TheoryData<Timeline, bool>();
        foreach (var t in Enum.GetValues<Timeline>())
        {
            data.Add(t, true);
            data.Add(t, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AacSeekEqualsLinearDecode(Timeline timeline, bool withLength) => CheckSeeks(Aac, timeline, withLength);

    [Theory]
    [MemberData(nameof(Cases))]
    public void VorbisSeekEqualsLinearDecode(Timeline timeline, bool withLength) => CheckSeeks(Vorbis, timeline, withLength);

    [Theory]
    [MemberData(nameof(Cases))]
    public void OpusSeekMatchesLinearDecode(Timeline timeline, bool withLength) => CheckSeeks(Opus, timeline, withLength, 0.05f, () => Open(Opus(), Timeline.Exact, withLength));

    [Theory]
    [MemberData(nameof(Cases))]
    public void AmrSeekMatchesLinearDecode(Timeline timeline, bool withLength) => CheckSeeks(Amr, timeline, withLength, 0.2f,
        () => new AudioCodecRegistry().AddAmrNb().GetCodec(CodecId.AmrNb).CreateDecoder(AmrPacketSource.Open(File.OpenRead(AmrFile)), AudioLimits.Default));
}
