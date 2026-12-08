using System.Diagnostics;
using OneAudio.Mp3;
using Xunit;

namespace OneAudio.Tests;

/// <summary>MP3 encoder against the library's own decoder: exact lengths, alignment, and quality floors on generated signals.</summary>
public class Mp3EncoderTests
{
    internal static byte[] Encode(float[] pcm, int rate, int channels, Mp3EncoderSettings? settings = null, int outRate = 0)
    {
        var ms = new MemoryStream();
        using (var w = new Mp3FileWriter(ms, new Mp3FileWriterSettings { InputSampleRate = rate, Channels = channels, Encoder = settings ?? new(), OutputSampleRate = outRate }, leaveOpen: true))
        {
            // Odd-sized writes exercise the granule staging.
            int pos = 0, chunk = 1000 * channels + channels;
            while (pos < pcm.Length)
            {
                int n = Math.Min(chunk, pcm.Length - pos);
                w.Write(pcm.AsSpan(pos, n));
                pos += n;
            }
            w.Finish();
        }
        return ms.ToArray();
    }

    internal static float[] Decode(byte[] mp3, out AudioFormat fmt)
    {
        using var dec = AudioDecoder.Open(new MemoryStream(mp3), Mp3TestEnv.Registry);
        fmt = dec.Format;
        var all = new float[checked((int)dec.LengthFrames * fmt.Channels)];
        int got = 0, n;
        while (got < all.Length && (n = dec.Read(all.AsSpan(got))) > 0) got += n * fmt.Channels;
        Assert.Equal(all.Length, got);
        return all;
    }

    /// <summary>SNR in dB of <paramref name="dec"/> against <paramref name="src"/> at a sample shift, per channel interleaved.</summary>
    internal static double Snr(float[] src, float[] dec, int channels, int lag = 0)
    {
        double sig = 0, err = 0;
        for (int i = 0; i < src.Length; i++)
        {
            int j = i + lag * channels;
            if (j < 0 || j >= dec.Length) continue;
            double d = dec[j] - src[i];
            sig += (double)src[i] * src[i];
            err += d * d;
        }
        return 10 * Math.Log10(sig / Math.Max(err, 1e-30));
    }

    internal static float[] Sine(int rate, int channels, int frames, double hz, double amp)
    {
        var s = new float[frames * channels];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < channels; c++)
                s[i * channels + c] = (float)(amp * Math.Sin(2 * Math.PI * hz * (c + 1) * i / rate));
        return s;
    }

    [Theory]
    [InlineData(24000, 1, 48000)]
    [InlineData(24000, 1, 64000)]
    [InlineData(44100, 2, 128000)]
    [InlineData(48000, 1, 96000)]
    [InlineData(16000, 1, 32000)]
    [InlineData(22050, 2, 96000)]
    [InlineData(32000, 2, 128000)]
    public void Cbr_RoundTrip_ExactLengthAlignmentAndQuality(int rate, int channels, int bitrate)
    {
        int frames = rate * 2 + 123;
        var src = AacEncoderTests.Signal(rate, channels, frames);
        var mp3 = Encode(src, rate, channels, new Mp3EncoderSettings { Bitrate = bitrate });
        var dec = Decode(mp3, out var fmt);
        Assert.Equal(rate, fmt.SampleRate);
        Assert.Equal(channels, fmt.Channels);
        Assert.Equal(src.Length, dec.Length);
        double snr0 = Snr(src, dec, channels, 0);
        double best = double.MinValue; int bestLag = 0;
        for (int lag = -40; lag <= 40; lag++) { double s = Snr(src, dec, channels, lag); if (s > best) { best = s; bestLag = lag; } }
        double kbps = mp3.Length * 8.0 / (frames / (double)rate) / 1000;
        Console.WriteLine($"mp3enc {rate} Hz x{channels} {bitrate / 1000} kbit/s: {kbps:F1} kbit/s, SNR {snr0:F1} dB, best lag {bestLag}");
        Assert.Equal(0, bestLag);          // the Info frame's delay puts every input sample back at its own position
        Assert.True(snr0 > 24, $"SNR {snr0:F1} dB"); // measured 28 to 31 dB on this signal at these rates
        Assert.InRange(kbps, bitrate / 1000.0 * 0.97, bitrate / 1000.0 * 1.09); // frame data plus the Info frame (one frame of several hundred bytes in two seconds)
    }

    public static TheoryData<string> Signals() => new() { "sine", "sweep", "noise-bursts", "clicks", "silence", "loud-square" };

    private static float[] MakeSignal(string kind, int rate, int channels, int frames)
    {
        var s = new float[frames * channels];
        var rng = new Random(7);
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < channels; c++)
            {
                double t = i / (double)rate;
                double v = kind switch
                {
                    "sine" => 0.5 * Math.Sin(2 * Math.PI * 1000 * (c + 1) * t),
                    "sweep" => 0.5 * Math.Sin(2 * Math.PI * (100 + 0.5 * (rate * 0.4 - 100) * t / 2) * t),
                    "noise-bursts" => (i / (rate / 5)) % 2 == 0 ? 0.4 * (rng.NextDouble() * 2 - 1) : 0.0,
                    "clicks" => i % (rate / 4) == 0 ? 0.9 : 0.0,
                    "silence" => 0.0,
                    "loud-square" => (i / 40) % 2 == 0 ? 0.99 : -0.99,
                    _ => throw new ArgumentOutOfRangeException(nameof(kind)),
                };
                s[i * channels + c] = (float)v;
            }
        return s;
    }

    [Theory]
    [MemberData(nameof(Signals))]
    public void Signals_RoundTrip_Mono24k_Stereo44k(string kind)
    {
        foreach (var (rate, channels, bitrate) in new[] { (24000, 1, 48000), (44100, 2, 128000) })
        {
            int frames = rate + 1 + kind.Length; // never a multiple of a granule
            var src = MakeSignal(kind, rate, channels, frames);
            var mp3 = Encode(src, rate, channels, new Mp3EncoderSettings { Bitrate = bitrate });
            var dec = Decode(mp3, out _);
            Assert.Equal(src.Length, dec.Length);
            double peak = 0;
            foreach (float v in dec) peak = Math.Max(peak, Math.Abs(v));
            double snr = Snr(src, dec, channels);
            Console.WriteLine($"mp3enc {kind} {rate} Hz x{channels}: SNR {snr:F1} dB, peak {peak:F3}, {mp3.Length} B");
            switch (kind)
            {
                case "silence": Assert.True(peak < 1e-4, $"peak {peak}"); break;
                case "sine": Assert.True(snr > 40, $"SNR {snr:F1}"); break;
                case "sweep": Assert.True(snr > 20, $"SNR {snr:F1}"); break;
                case "loud-square": Assert.True(peak < 1.6, $"peak {peak}"); Assert.True(snr > 5, $"SNR {snr:F1}"); break;
                default: Assert.True(snr > 3, $"SNR {snr:F1}"); break; // white-noise bursts and single-sample clicks cost far more bits than 48 kbit/s mono gives them
            }
        }
    }

    [Fact]
    public void ShortBlocks_ReducePreEcho()
    {
        // A click train after silence: the noise a long block spreads in front of each click is what short blocks avoid.
        const int rate = 44100;
        int frames = rate * 2;
        var src = new float[frames * 2];
        var rng = new Random(3);
        for (int k = 1; k < 8; k++)
        {
            int at = k * 11025 + 100;
            for (int i = 0; i < 300; i++)
                for (int c = 0; c < 2; c++) src[(at + i) * 2 + c] = (float)(0.8 * (rng.NextDouble() * 2 - 1) * Math.Exp(-i / 60.0));
        }
        double Pre(bool shortBlocks)
        {
            var mp3 = Encode(src, rate, 2, new Mp3EncoderSettings { Bitrate = 128000, ShortBlocks = shortBlocks });
            var dec = Decode(mp3, out _);
            double e = 0;
            for (int k = 1; k < 8; k++)
            {
                int at = k * 11025 + 100;
                for (int i = at - 700; i < at - 20; i++) for (int c = 0; c < 2; c++) e += (double)dec[i * 2 + c] * dec[i * 2 + c];
            }
            return e;
        }
        double withShort = Pre(true), withoutShort = Pre(false);
        Console.WriteLine($"mp3enc pre-echo energy before clicks: short blocks {withShort:E2}, long only {withoutShort:E2} ({10 * Math.Log10(withoutShort / withShort):F1} dB)");
        Assert.True(withShort < withoutShort * 0.5, "short blocks should cut the energy in front of the attacks by at least 3 dB");
    }

    [Fact]
    public void InfoFrame_RecordsFramesDelayAndPadding_AndCrc()
    {
        int rate = 24000, frames = 24000 + 321;
        var src = AacEncoderTests.Signal(rate, 1, frames);
        foreach (bool vbr in new[] { false, true })
        {
            var mp3 = Encode(src, rate, 1, new Mp3EncoderSettings { RateControl = vbr ? Mp3RateControl.Vbr : Mp3RateControl.Cbr, Bitrate = 48000 });
            Assert.True(Mp3Header.TryParse(mp3, out var h));
            var tag = MpegTag.Parse(h, mp3);
            Assert.True(tag.IsInfoFrame && tag.HasGaplessInfo);
            long expectedFrames = (Mp3Encoder.EncoderDelay + Mp3Encoder.DecoderDelay + frames + 575) / 576;
            Assert.Equal(expectedFrames, tag.Frames);
            Assert.Equal(Mp3Encoder.EncoderDelay, tag.Delay);
            Assert.Equal(expectedFrames * 576 - Mp3Encoder.EncoderDelay - frames, tag.Padding);
            int x = 4 + h.SideInfoBytes;
            Assert.Equal(vbr ? "Xing" : "Info", System.Text.Encoding.ASCII.GetString(mp3, x, 4));
            // File size field, tag CRC and music CRC.
            Assert.Equal((uint)mp3.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mp3.AsSpan(x + 12)));
            int l = x + 120;
            Assert.Equal(Mp3Encoder.Crc16(0, mp3.AsSpan(0, l + 34)), System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(mp3.AsSpan(l + 34)));
            int infoBytes = h.FrameBytes;
            Assert.Equal(Mp3Encoder.Crc16(0, mp3.AsSpan(infoBytes)), System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(mp3.AsSpan(l + 32)));
            Assert.Equal((uint)mp3.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mp3.AsSpan(l + 28)));
            // Seek table: nondecreasing, ends near the end of the file.
            for (int i = 1; i < 100; i++) Assert.True(mp3[x + 16 + i] >= mp3[x + 16 + i - 1]);
            Assert.True(mp3[x + 16 + 99] > 200);
        }
    }

    [Fact]
    public void Vbr_QualityRaisesRate_AndKeepsLengthExact()
    {
        int rate = 44100, frames = rate * 2 + 5;
        var src = AacEncoderTests.Signal(rate, 2, frames);
        int last = 0;
        double lastSnr = 0;
        foreach (double q in new[] { 0.1, 0.5, 0.9 })
        {
            var mp3 = Encode(src, rate, 2, new Mp3EncoderSettings { RateControl = Mp3RateControl.Vbr, VbrQuality = q });
            var dec = Decode(mp3, out _);
            Assert.Equal(src.Length, dec.Length);
            double snr = Snr(src, dec, 2);
            Console.WriteLine($"mp3enc vbr q={q}: {mp3.Length * 8.0 / 2 / 1000:F0} kbit/s, SNR {snr:F1} dB");
            Assert.True(mp3.Length > last, "a higher quality should not shrink the file");
            Assert.True(snr > lastSnr, "a higher quality should not lower the SNR");
            last = mp3.Length; lastSnr = snr;
        }
    }

    [Fact]
    public void NonSeekableOutput_GivesIdenticalBytes()
    {
        var src = AacEncoderTests.Signal(24000, 1, 30000);
        var seekable = Encode(src, 24000, 1);
        var ms = new MemoryStream();
        using (var w = new Mp3FileWriter(new NonSeekable(ms), new Mp3FileWriterSettings { InputSampleRate = 24000, Channels = 1 }, leaveOpen: true))
        {
            w.Write(src);
            w.Finish();
        }
        Assert.Equal(seekable, ms.ToArray());
    }

    private sealed class NonSeekable(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    [Theory]
    [InlineData(8000, 16000)]
    [InlineData(11025, 16000)]
    [InlineData(12000, 16000)]
    [InlineData(44100, 44100)]
    [InlineData(44101, 48000)]
    [InlineData(96000, 48000)]
    public void UnsupportedInputRates_AreResampledToTheNextMp3Rate(int input, int expected)
    {
        Assert.Equal(expected, Mp3FileWriter.ChooseOutputRate(input));
        if (input > 16000) return;
        var src = AacEncoderTests.Signal(input, 1, input);
        var mp3 = Encode(src, input, 1);
        var dec = Decode(mp3, out var fmt);
        Assert.Equal(expected, fmt.SampleRate);
        // The resampler's output length is the input length times the ratio, to within a frame or two.
        Assert.InRange(dec.Length, (long)input * expected / input - 4, (long)input * expected / input + 4);
    }

    [Fact]
    public void EmptyAndTinyInputs_ProduceDecodableFiles()
    {
        foreach (int frames in new[] { 0, 1, 575, 576, 577, 1152, 1153 })
        {
            var src = new float[frames];
            for (int i = 0; i < frames; i++) src[i] = (float)(0.3 * Math.Sin(i * 0.1));
            var mp3 = Encode(src, 24000, 1);
            var dec = Decode(mp3, out _);
            Assert.Equal(frames, dec.Length);
        }
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        Assert.Throws<ArgumentException>(() => new Mp3Encoder(8000, 1));
        Assert.Throws<ArgumentException>(() => new Mp3Encoder(44100, 3));
        Assert.Throws<ArgumentException>(() => new Mp3Encoder(44100, 2, new Mp3EncoderSettings { Bitrate = 100000 }));
        Assert.Throws<ArgumentException>(() => new Mp3Encoder(24000, 1, new Mp3EncoderSettings { Bitrate = 192000 }));
        Assert.Throws<ArgumentException>(() => new Mp3Encoder(24000, 1, new Mp3EncoderSettings { VbrQuality = 2 }));
        var stereo = new Mp3Encoder(44100, 2);
        Assert.Throws<ArgumentException>(() => stereo.Write(new float[3]));
    }

    [Fact]
    public void Write_AfterFinish_Throws_And_InfoFrameNeedsFinish()
    {
        var enc = new Mp3Encoder(24000, 1);
        Assert.Throws<InvalidOperationException>(() => enc.CreateInfoFrame());
        enc.Write(new float[576]);
        enc.Finish();
        Assert.Throws<InvalidOperationException>(() => enc.Write(new float[10]));
    }

    [Fact]
    public void Transcode_WritesMp3_ThroughTheHappyPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "oneaudio-mp3enc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pcm = new float[44100 * 2];
            for (int i = 0; i < pcm.Length / 2; i++) { pcm[2 * i] = (float)(0.25 * Math.Sin(i * 0.05)); pcm[2 * i + 1] = (float)(0.18 * Math.Sin(i * 0.031)); }
            string wav = Path.Combine(dir, "in.wav"), mp3 = Path.Combine(dir, "out.mp3");
            using (var fs = File.Create(wav))
            using (var we = new WavEncoder(fs, new AudioFormat(44100, 2), new WavEncoderSettings { SampleType = NativeSampleType.PcmSigned16 }, leaveOpen: true))
            {
                we.Write(pcm);
                we.Finish();
            }
            var r = Audio.Transcode(wav, mp3);
            Assert.Equal(AudioFileFormat.Mp3, r.Format);
            Assert.Equal(44100, r.Frames);
            using (var d = Audio.Open(mp3)) { Assert.Equal(44100, d.Format.SampleRate); Assert.Equal(2, d.Format.Channels); Assert.Equal(44100, d.LengthFrames); }

            // Mono 24 kHz at 48 kbit/s, and a stream-to-stream call.
            var r2 = Audio.Transcode(wav, Path.Combine(dir, "mono.mp3"), new TranscodeOptions { SampleRate = 24000, Channels = 1, Mp3 = new Mp3EncoderSettings { Bitrate = 48000 } });
            using (var d = Audio.Open(Path.Combine(dir, "mono.mp3"))) { Assert.Equal(24000, d.Format.SampleRate); Assert.Equal(1, d.Format.Channels); Assert.InRange(d.LengthFrames, 24000 - 2, 24000 + 2); }
            Assert.Equal(AudioFileFormat.Mp3, r2.Format);
            var outMs = new MemoryStream();
            Audio.Transcode(new MemoryStream(File.ReadAllBytes(wav)), outMs, new TranscodeOptions { Format = AudioFileFormat.Mp3 });
            Assert.Equal(File.ReadAllBytes(mp3), outMs.ToArray());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Write_And_ReadFrame_AllocateNothingInSteadyState()
    {
        foreach (var (rate, ch, rc) in new[] { (24000, 1, Mp3RateControl.Cbr), (44100, 2, Mp3RateControl.Cbr), (44100, 2, Mp3RateControl.Vbr) })
        {
            var enc = new Mp3Encoder(rate, ch, new Mp3EncoderSettings { RateControl = rc });
            var src = AacEncoderTests.Signal(rate, ch, rate * 3);
            int pos = 0;
            int Step(int frameCount)
            {
                int frames = 0;
                while (frames < frameCount)
                {
                    int taken = enc.Write(src.AsSpan(pos * ch, Math.Min(576, src.Length / ch - pos) * ch));
                    pos += taken;
                    frames += taken;
                    while (enc.TryReadFrame(out _)) { }
                }
                return frames;
            }
            Step(rate); // warm up: JIT, first-use tables
            long before = GC.GetAllocatedBytesForCurrentThread();
            int done = Step(rate);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            int encFrames = done / enc.FrameLength;
            Console.WriteLine($"mp3enc allocation {rate} Hz x{ch} {rc}: {bytes} bytes over {encFrames} frames");
            Assert.True(bytes == 0, $"{bytes} bytes allocated over {encFrames} frames");
        }
    }
}
