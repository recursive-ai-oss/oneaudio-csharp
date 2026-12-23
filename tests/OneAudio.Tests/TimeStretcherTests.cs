using System.Runtime.Intrinsics;
using OneAudio.Kernels;
using OneAudio.TimeStretching;
using Xunit;

namespace OneAudio.Tests;

public class TimeStretcherTests
{
    private const int Rate = 48_000;

    private static float[] Noise(int samples, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new float[samples];
        for (int i = 0; i < x.Length; i++) x[i] = (float)(rng.NextDouble() - 0.5);
        return x;
    }

    /// <summary>
    /// Stretches a whole signal. <paramref name="changes"/> sets the rate when that many output frames exist;
    /// <paramref name="seed"/> draws random input and output block sizes (0: large fixed blocks).
    /// </summary>
    private static float[] Run(TimeStretcher s, float[] input, int seed = 0, (long At, double Rate)[]? changes = null)
    {
        int c = s.Channels, frames = input.Length / c, fed = 0, next = 0;
        var rng = new Random(seed);
        var tmp = new float[8192 * c];
        var output = new List<float>();
        bool flushing = false;
        while (true)
        {
            while (changes != null && next < changes.Length && changes[next].At <= s.OutputFrames) s.Rate = changes[next++].Rate;
            int room = seed == 0 ? 4096 : rng.Next(0, 1500);
            if (changes != null && next < changes.Length) room = (int)Math.Min(room, changes[next].At - s.OutputFrames);
            int written;
            if (!flushing)
            {
                int n = Math.Min(seed == 0 ? 4096 : rng.Next(0, 1500), frames - fed);
                s.Process(input.AsSpan(fed * c, n * c), tmp.AsSpan(0, room * c), out int used, out written);
                Assert.True(used == n || written == room, "unconsumed input with room left");
                fed += used;
                flushing = fed == frames;
            }
            else
            {
                if (room == 0) continue;
                written = s.Flush(tmp.AsSpan(0, room * c));
                if (written == 0) break;
            }
            output.AddRange(tmp.AsSpan(0, written * c));
        }
        return output.ToArray();
    }

    [Theory]
    [InlineData(48_000, 1)]
    [InlineData(48_000, 2)]
    [InlineData(44_100, 6)]
    [InlineData(8_000, 1)]
    [InlineData(192_000, 2)]
    [InlineData(48_000, 32)]
    [InlineData(1, 1)]
    public void RateOne_OutputIsInput(int sampleRate, int channels)
    {
        var x = Noise(20_011 * channels);
        x[1000] = float.NaN;
        x[1001] = float.PositiveInfinity;
        foreach (int seed in new[] { 0, 5 })
        {
            var s = new TimeStretcher(sampleRate, channels);
            var y = Run(s, x, seed);
            Assert.True(x.AsSpan().SequenceEqual(y));
            Assert.Equal(20_011, s.OutputFrames);
            Assert.True(s.TryGetSourcePosition(12_345, out double p));
            Assert.Equal(12_345, p);
        }
    }

    [Theory]
    [InlineData(0.0625)]
    [InlineData(0.25)]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    [InlineData(3.3)]
    [InlineData(4)]
    [InlineData(16)]
    public void Duration_IsInputOverRate_AndPositionsAreExact(double rate)
    {
        const int frames = 48_121;
        var s = new TimeStretcher(Rate, 2) { Rate = rate };
        var y = Run(s, Noise(frames * 2), seed: 3);
        long expected = (long)Math.Ceiling(frames / rate);
        Assert.Equal(expected, y.Length / 2);
        for (long n = 0; n <= expected; n += 97)
        {
            Assert.True(s.TryGetSourcePosition(n, out double p));
            Assert.Equal(n * rate, p, 9);
        }
        Assert.True(s.SourcePosition >= frames);
        Assert.False(s.TryGetSourcePosition(expected + 1, out _));
        Assert.False(s.TryGetSourcePosition(-1, out _));
    }

    [Fact]
    public void ShortStreams_Drain()
    {
        foreach (int frames in new[] { 0, 1, 7, 959, 960, 961, 1921 })
            foreach (double rate in new[] { 0.25, 1, 1.5, 4 })
            {
                var s = new TimeStretcher(Rate, 1) { Rate = rate };
                var y = Run(s, Noise(frames));
                Assert.Equal((int)Math.Ceiling(frames / rate), y.Length);
                Assert.Equal(0, s.Flush(new float[100]));
                Assert.Throws<InvalidOperationException>(() => s.Process(new float[1], new float[1], out _, out _));
            }
    }

    /// <summary>
    /// White noise identifies where in the source every stretch of output was taken from: it must be within the search
    /// range plus |rate - 1| half windows of the reported position.
    /// </summary>
    [Fact]
    public void ReportedPosition_IsWhereTheAudioComesFrom_AcrossRateChanges()
    {
        const int hop = 960, search = 576;
        var x = Noise(Rate * 4);
        (long, double)[] changes = [(0, 0.5), (9_000, 2), (25_000, 0.8), (31_000, 1), (40_000, 1.5), (60_000, 0.25), (80_000, 4)];
        var s = new TimeStretcher(Rate, 1);
        var y = Run(s, x, seed: 11, changes);

        double previous = -1;
        for (long n = 0; n <= s.OutputFrames; n++)
        {
            Assert.True(s.TryGetSourcePosition(n, out double p));
            double step = p - previous;
            if (n > 0) Assert.InRange(step, 0, 5.01);   // monotonic, no jump
            previous = p;
        }

        const int window = 64;
        for (int n = 0; n + window < y.Length; n += 331)
        {
            s.TryGetSourcePosition(n + window / 2, out double p);
            int centre = (int)p - window / 2;
            s.TryGetSourcePosition(Math.Max(0, n - hop), out double before);
            double rate = 0;
            foreach (var (at, r) in changes) if (at <= n + window) rate = Math.Max(Math.Abs(r - 1), at > n - 2 * hop ? rate : Math.Abs(r - 1));
            double bound = search + rate * hop + 2;
            double best = 0;
            int lag = int.MaxValue;
            for (int d = -(int)bound; d <= (int)bound; d++)
            {
                int q = centre + d;
                if (q < 0 || q + window > x.Length) continue;
                double xy = 0, xx = 0, yy = 0;
                for (int i = 0; i < window; i++) { xy += x[q + i] * y[n + i]; xx += x[q + i] * x[q + i]; yy += y[n + i] * y[n + i]; }
                double corr = xy / Math.Sqrt(xx * yy + 1e-30);
                if (corr > best) { best = corr; lag = d; }
            }
            Assert.True(best > 0.6, $"output frame {n}: no source within {bound:F0} frames of {p:F0} (best correlation {best:F2}, lag {lag})");
        }
    }

    [Theory]
    [InlineData(0.25, 440)]
    [InlineData(0.5, 110)]
    [InlineData(0.75, 440)]
    [InlineData(1.25, 440)]
    [InlineData(1.5, 110)]
    [InlineData(2, 997)]
    [InlineData(4, 440)]
    public void Tone_KeepsPitchAndLevel(double rate, double freq)
    {
        var x = Dsp.Tone(freq, Rate, Rate * 4, 0.5);
        var y = Run(new TimeStretcher(Rate, 1) { Rate = rate }, x);
        // Upward zero crossings, interpolated: their mean spacing is the period, and no gap may be irregular.
        var crossings = new List<double>();
        for (int i = 2000; i < y.Length - 2000; i++)
            if (y[i] < 0 && y[i + 1] >= 0) crossings.Add(i + y[i] / (double)(y[i] - y[i + 1]));
        double period = (crossings[^1] - crossings[0]) / (crossings.Count - 1);
        Assert.InRange(Rate / period, freq * 0.999, freq * 1.001);
        for (int i = 1; i < crossings.Count; i++) Assert.InRange(crossings[i] - crossings[i - 1], period - 1.5, period + 1.5);
        for (int at = 2000; at + 4096 < y.Length - 2000; at += 4096)
        {
            double peak = 0;
            for (int i = at; i < at + 4096; i++) peak = Math.Max(peak, Math.Abs(y[i]));
            Assert.InRange(peak, 0.48, 0.505);
        }
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.25)]
    [InlineData(2)]
    public void Sweep_PitchFollowsTheSourcePosition(double rate)
    {
        const int frames = Rate * 6;
        const double f0 = 150, f1 = 3000;
        double k = Math.Log(f1 / f0) / frames;
        var x = new float[frames];
        for (int i = 0; i < frames; i++) x[i] = (float)(0.5 * Math.Sin(2 * Math.PI * f0 / Rate * (Math.Exp(k * i) - 1) / k));
        var s = new TimeStretcher(Rate, 1) { Rate = rate };
        var y = Run(s, x);
        for (int at = 4800; at + 4800 < y.Length - 4800; at += 4800)
        {
            int first = -1, last = -1, count = 0;
            for (int i = at; i < at + 4800; i++)
                if (y[i] < 0 && y[i + 1] >= 0) { if (first < 0) first = i; last = i; count++; }
            double measured = (count - 1) * (double)Rate / (last - first);
            s.TryGetSourcePosition((first + last) / 2, out double p);
            double expected = f0 * Math.Exp(k * p);
            Assert.InRange(measured / expected, 0.98, 1.02);
        }
    }

    [Theory]
    [InlineData(0.6)]
    [InlineData(1.7)]
    public void Channels_StayInPhase(double rate)
    {
        float[] gains = [1, -1, 0.5f, 0, -0.25f, 2];
        var mono = Noise(Rate);
        var x = new float[mono.Length * gains.Length];
        for (int i = 0; i < mono.Length; i++)
            for (int c = 0; c < gains.Length; c++) x[i * gains.Length + c] = mono[i] * gains[c];
        var y = Run(new TimeStretcher(Rate, gains.Length) { Rate = rate }, x, seed: 9);
        for (int i = 0; i < y.Length; i += gains.Length)
            for (int c = 1; c < gains.Length; c++) Assert.Equal(y[i] * gains[c], y[i + c]);
    }

    [Fact]
    public void RateChanges_DoNotClick()
    {
        const double freq = 300, amp = 0.5;
        var x = Dsp.Tone(freq, Rate, Rate * 8, amp);
        var rng = new Random(2);
        double[] rates = [0.25, 0.5, 0.999, 1, 1, 1.001, 1.5, 2, 4];
        var changes = Enumerable.Range(0, 200).Select(i => ((long)(i * 977), rates[rng.Next(rates.Length)])).ToArray();
        var y = Run(new TimeStretcher(Rate, 1), x, seed: 4, changes);
        double smooth = amp * Math.Pow(2 * Math.PI * freq / Rate, 2), worst = 0;
        for (int i = 1; i < y.Length - 1500; i++) worst = Math.Max(worst, Math.Abs(y[i + 1] - 2 * y[i] + y[i - 1]));
        Assert.True(worst < 2.5 * smooth, $"second difference {worst / smooth:F1} times a clean tone's");
    }

    [Fact]
    public void Output_DoesNotDependOnBlockSizes()
    {
        var x = Noise(Rate * 2 * 2);
        (long, double)[] changes = [(0, 1.3), (5_001, 1), (7_777, 0.5), (20_000, 3), (30_000, 1)];
        var reference = Run(new TimeStretcher(Rate, 2), x, 0, changes);
        foreach (int seed in new[] { 1, 2, 3 })
            Assert.True(reference.AsSpan().SequenceEqual(Run(new TimeStretcher(Rate, 2), x, seed, changes)), $"seed {seed}");

        // One sample frame at a time.
        var s = new TimeStretcher(Rate, 2) { Rate = 1.3 };
        var whole = Run(new TimeStretcher(Rate, 2) { Rate = 1.3 }, x[..8000]);
        var one = new List<float>();
        var o = new float[2];
        for (int i = 0; i < 4000;)
        {
            s.Process(x.AsSpan(i * 2, 2), o, out int used, out int written);
            i += used;
            if (written > 0) one.AddRange(o);
        }
        while (s.Flush(o) > 0) one.AddRange(o);
        Assert.Equal(whole, one.ToArray());
    }

    [Fact]
    public void Reset_StartsAfresh_AtTheGivenSourcePosition()
    {
        var x = Noise(30_000 * 2);
        var fresh = Run(new TimeStretcher(Rate, 2) { Rate = 1.4 }, x);
        var s = new TimeStretcher(Rate, 2) { Rate = 1.4 };
        Run(s, Noise(20_000, seed: 8));
        s.Reset(1_000_000);
        Assert.Equal(0, s.OutputFrames);
        Assert.Equal(1_000_000, s.SourcePosition);
        Assert.True(fresh.AsSpan().SequenceEqual(Run(s, x)));
        Assert.True(s.TryGetSourcePosition(100, out double p));
        Assert.Equal(1_000_140, p, 9);

        // A reset in the middle of a stream, with output pending.
        s.Reset();
        s.Process(x, new float[200], out _, out _);
        s.Reset();
        Assert.True(fresh.AsSpan().SequenceEqual(Run(s, x)));
    }

    [Fact]
    public void Latency_IsEnoughInput()
    {
        foreach (double rate in new[] { 0.25, 1, 1.5, 4 })
        {
            var s = new TimeStretcher(Rate, 1) { Rate = rate };
            // Half a window times the rate (at least once), the search range and 4 ms to find attacks.
            int steady = rate == 1 ? 960 : (int)Math.Ceiling(960 * Math.Max(1, rate)) + 577 + 192;
            Assert.InRange(s.LatencyFrames, steady, Math.Max(steady, 1920));
            var x = Noise(Rate);
            var one = new float[1];
            int fed = 0;
            for (int n = 0; n < 5000; n++)
            {
                s.TryGetSourcePosition(n, out double p);
                int allowed = (int)p + s.LatencyFrames;
                s.Process(x.AsSpan(fed, Math.Max(0, allowed - fed)), one, out int used, out int written);
                fed += used;
                Assert.True(written == 1, $"rate {rate}: frame {n} needs more than {allowed} input frames");
            }
            Assert.Equal(steady, s.LatencyFrames);
        }
    }

    // A quiet tone with a 5 ms noise burst, like a consonant or a drum hit, every 0.37 s.
    private static float[] Bursts(out float[] burst, out int[] at)
    {
        var x = new float[Rate * 4];
        for (int i = 0; i < x.Length; i++) x[i] = 0.02f * MathF.Sin(i * 0.02f);
        burst = Noise(240, 7);
        at = Enumerable.Range(0, 10).Select(n => 9000 + n * 17_777).ToArray();
        foreach (int p in at)
            for (int i = 0; i < burst.Length; i++) x[p + i] += burst[i];
        return x;
    }

    // Where the burst appears in the output, at any level above a third of its own.
    private static List<int> Copies(float[] output, float[] burst)
    {
        double own = burst.Sum(v => (double)v * v);
        var found = new List<int>();
        for (int p = 0; p + burst.Length <= output.Length; p++)
        {
            double dot = 0, energy = 0;
            for (int i = 0; i < burst.Length; i++)
            {
                dot += output[p + i] * burst[i];
                energy += output[p + i] * (double)output[p + i];
            }

            if (dot > 0.9 * Math.Sqrt(own * energy) && energy > own / 9 && (found.Count == 0 || p - found[^1] > burst.Length)) found.Add(p);
        }

        return found;
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.75)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Attacks_ArePlayedOnceAndWhole(double rate)
    {
        var x = Bursts(out var burst, out var at);
        var y = Run(new TimeStretcher(Rate, 1) { Rate = rate }, x);
        var copies = Copies(y, burst);

        Assert.Equal(at.Length, copies.Count);
        for (int n = 0; n < at.Length; n++)
        {
            // Near its place on the timeline, and at full level.
            Assert.InRange(copies[n], at[n] / rate - 2400, at[n] / rate + 2400);
            double level = 0, own = 0;
            for (int i = 0; i < burst.Length; i++)
            {
                level += y[copies[n] + i] * (double)y[copies[n] + i];
                own += x[at[n] + i] * (double)x[at[n] + i];
            }

            Assert.InRange(level / own, 0.8, 1.25);
        }
    }

    [Fact]
    public void Attacks_DoNotMakeOutputDependOnTheSplit()
    {
        var x = Bursts(out _, out _);
        (long, double)[] changes = [(5000, 0.5), (30_000, 2), (60_000, 1), (70_000, 0.75), (90_000, 1.5)];
        var whole = Run(new TimeStretcher(Rate, 1), x, 0, changes);
        for (int seed = 1; seed <= 3; seed++) Assert.Equal(whole, Run(new TimeStretcher(Rate, 1), x, seed, changes));
    }

    [Fact]
    public void Processing_DoesNotAllocate_AndStaysWithinMaxOutput()
    {
        var s = new TimeStretcher(Rate, 2);
        var input = Noise(1000 * 2);
        var output = new float[20_000 * 2];
        double[] rates = [1, 0.5, 2, 1.25, 16, 0.0625];
        void Cycle(int i)
        {
            if (i % 40 == 0) s.Rate = rates[i / 40 % rates.Length];
            int bound = s.MaxOutputFrames(1000);
            s.Process(input, output, out int used, out int written);
            Assert.True(written <= bound);
            if (used < 1000) s.Process(input.AsSpan(used * 2), output, out _, out _);
            s.TryGetSourcePosition(s.OutputFrames, out _);
            _ = s.LatencyFrames;
            if (i % 200 == 199) { while (s.Flush(output) > 0) { } s.Reset(); }
        }
        for (int i = 0; i < 600; i++) Cycle(i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1200; i++) Cycle(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void History_KeepsTheLast1024RateChanges()
    {
        var s = new TimeStretcher(Rate, 1);
        var x = Noise(Rate * 40);
        var changes = Enumerable.Range(0, 1200).Select(i => ((long)(i * 960), i % 2 == 0 ? 1.5 : 1.25)).ToArray();
        Run(s, x, 0, changes);
        Assert.False(s.TryGetSourcePosition(0, out _));
        Assert.True(s.TryGetSourcePosition(s.OutputFrames - 960 * 100, out _));
    }

    [Fact]
    public void Arguments_AreChecked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(Rate, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(Rate, 33));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(1_000_000, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(Rate, 1, new() { WindowMilliseconds = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeStretcher(Rate, 1, new() { SearchMilliseconds = double.NaN }));
        var s = new TimeStretcher(Rate, 1);
        foreach (double bad in new[] { 0, -1, 0.05, 17, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => s.Rate = bad);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.MaxOutputFrames(-1));
        var y = Run(new TimeStretcher(Rate, 1, new() { SearchMilliseconds = 0 }) { Rate = 1.5 }, Noise(9000));
        Assert.Equal(6000, y.Length);
    }

    [Fact]
    public void DotKernels_MatchADoubleOracle()
    {
        var rng = new Random(7);
        foreach (int n in new[] { 0, 1, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 129, 1440 })
            for (int offset = 0; offset < 4; offset++)
            {
                var a = Noise(n + 8, rng.Next()).AsSpan(offset, n);
                var b = Noise(n + 8, rng.Next()).AsSpan(offset + 1, n);
                double oracle = 0, magnitude = 0;
                for (int i = 0; i < n; i++) { oracle += (double)a[i] * b[i]; magnitude += Math.Abs((double)a[i] * b[i]); }
                double tolerance = 2e-6 * magnitude + 1e-9;
                void Check(string name, float got) => Assert.True(Math.Abs(got - oracle) <= tolerance, $"{name} n={n}: {got} vs {oracle}");
                Check("scalar", StretchKernels.DotScalar(a, b));
                Check("dispatch", StretchKernels.Dot(a, b));
                if (Vector128.IsHardwareAccelerated) Check("v128", StretchKernels.DotV128(a, b));
                if (Vector256.IsHardwareAccelerated) Check("v256", StretchKernels.DotV256(a, b));
                if (Vector512.IsHardwareAccelerated) Check("v512", StretchKernels.DotV512(a, b));
            }
    }
}
