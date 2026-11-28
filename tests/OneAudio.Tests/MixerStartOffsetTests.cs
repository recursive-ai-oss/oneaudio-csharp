using Xunit;

namespace OneAudio.Tests;

public class MixerStartOffsetTests
{
    private const int Rate = 48000;

    private static AudioClip Ramp(int frames, int rate = Rate)
    {
        var s = new float[frames];
        for (int i = 0; i < frames; i++) s[i] = (i + 1) / 1000f;
        return new AudioClip(new AudioFormat(rate, 1), s);
    }

    private static AudioMixer Mixer() =>
        new(new MixerOptions { SampleRate = Rate, Channels = 1, MaxVoices = 8, MaxBlockFrames = 64 });

    private static float[] Render(AudioMixer m, int frames)
    {
        var o = new float[frames];
        m.Render(o);
        return o;
    }

    [Fact]
    public void FirstFramesAreTheClipAtTheOffset()
    {
        var m = Mixer();
        m.Play(new PlayParams(Ramp(100)) { StartOffsetFrame = 30 });
        var o = Render(m, 80);
        for (int i = 0; i < 70; i++) Assert.Equal((31 + i) / 1000f, o[i]);
        for (int i = 70; i < 80; i++) Assert.Equal(0f, o[i]);
    }

    [Fact]
    public void WithStartAtFrame_SilentThenOffsetSample()
    {
        var m = Mixer();
        m.Play(new PlayParams(Ramp(100)) { StartOffsetFrame = 30, StartAtFrame = 150 });
        var o = Render(m, 250);
        for (int i = 0; i < 150; i++) Assert.Equal(0f, o[i]);
        for (int i = 0; i < 70; i++) Assert.Equal((31 + i) / 1000f, o[150 + i]);
    }

    [Fact]
    public void Loop_OffsetPastEnd_WrapsIntoBody_ThenReturnsToLoopStart()
    {
        var m = Mixer();
        // Body is frames 2..5 (length 4). Offset 11 -> 2 + (11 - 2) mod 4 = 3.
        m.Play(new PlayParams(Ramp(10)) { Loop = true, LoopStartFrame = 2, LoopEndFrame = 6, StartOffsetFrame = 11 });
        var o = Render(m, 8);
        int[] expected = [3, 4, 5, 2, 3, 4, 5, 2];
        for (int i = 0; i < 8; i++) Assert.Equal((expected[i] + 1) / 1000f, o[i]);
    }

    [Fact]
    public void Loop_OffsetInsideBody_AndBeforeLoopStart()
    {
        var m = Mixer();
        m.Play(new PlayParams(Ramp(10)) { Loop = true, LoopStartFrame = 2, LoopEndFrame = 6, StartOffsetFrame = 4 });
        var o = Render(m, 6);
        int[] expected = [4, 5, 2, 3, 4, 5];
        for (int i = 0; i < 6; i++) Assert.Equal((expected[i] + 1) / 1000f, o[i]);

        var m2 = Mixer();
        m2.Play(new PlayParams(Ramp(10)) { Loop = true, LoopStartFrame = 4, LoopEndFrame = 6, StartOffsetFrame = 1 });
        o = Render(m2, 7);
        int[] expected2 = [1, 2, 3, 4, 5, 4, 5];
        for (int i = 0; i < 7; i++) Assert.Equal((expected2[i] + 1) / 1000f, o[i]);
    }

    [Fact]
    public void OneShot_OffsetAtOrPastEnd_PlaysNothing()
    {
        var m = Mixer();
        m.Play(new PlayParams(Ramp(10)) { StartOffsetFrame = 10 });
        m.Play(new PlayParams(Ramp(10)) { StartOffsetFrame = 1_000_000 });
        var o = Render(m, 64);
        foreach (var x in o) Assert.Equal(0f, x);
        Assert.Equal(0, m.ActiveVoices);
    }

    [Fact]
    public void NegativeOffset_Throws_StreamingNonZero_Throws()
    {
        var m = Mixer();
        Assert.Throws<ArgumentOutOfRangeException>(() => m.Play(new PlayParams(Ramp(10)) { StartOffsetFrame = -1 }));
        var stream = new StreamingSource(new RampDecoder(Rate, 10_000), capacityFrames: 1024);
        Assert.Throws<ArgumentException>(() => m.Play(new PlayParams(stream) { StartOffsetFrame = 5 }));
        Assert.True(m.Play(new PlayParams(stream) { StartOffsetFrame = 0 }).IsValid);
    }

    [Fact]
    public void OtherRate_MatchesRenderingACopiedTail()
    {
        const int offset = 5000;
        var full = new float[44100];
        for (int i = 0; i < full.Length; i++) full[i] = MathF.Sin(i * 0.05f) * 0.5f;
        var fmt = new AudioFormat(44100, 1);
        var tail = new AudioClip(fmt, full.AsSpan(offset).ToArray());

        var a = Mixer();
        a.Play(new PlayParams(new AudioClip(fmt, full)) { StartOffsetFrame = offset });
        var b = Mixer();
        b.Play(new PlayParams(tail));
        var oa = Render(a, 20000);
        var ob = Render(b, 20000);
        double max = 0;
        for (int i = 0; i < oa.Length; i++) max = Math.Max(max, Math.Abs(oa[i] - ob[i]));
        Console.WriteLine($"offset vs copied tail at 44.1k->48k: max abs diff {max}");
        Assert.True(max < 1e-6, $"max diff {max}");
        Assert.True(Math.Abs(oa[1000]) > 0 || Math.Abs(oa[1001]) > 0);
    }

    [Fact]
    public void OffsetZero_IsIdenticalToDefault()
    {
        static float[] Run(bool setField)
        {
            var m = Mixer();
            var p = new PlayParams(Ramp(300)) { Loop = true, LoopStartFrame = 20, LoopEndFrame = 200, FadeInFrames = 30, Pan = 0.3f };
            if (setField) p = p with { StartOffsetFrame = 0 };
            m.Play(p);
            return Render(m, 700);
        }
        Assert.Equal(Run(false), Run(true));
    }

    [Fact]
    public void FadeIn_StartsAtOffset()
    {
        var m = Mixer();
        m.Play(new PlayParams(Ramp(100)) { StartOffsetFrame = 50, FadeInFrames = 20 });
        var o = Render(m, 10);
        Assert.True(o[0] < o[9] && o[9] < 0.051f);
    }

    [Fact]
    public void RenderWithOffset_AllocatesNothing()
    {
        var m = Mixer();
        var clip = Ramp(5000);
        var o = new float[256];
        for (int i = 0; i < 200; i++) { m.Play(new PlayParams(clip) { StartOffsetFrame = i * 7, Loop = i % 2 == 0 }); m.Render(o); }
        long allocated = 0;
        for (int i = 0; i < 500; i++)
        {
            m.Play(new PlayParams(clip) { StartOffsetFrame = i * 13, Loop = i % 2 == 0, LoopStartFrame = 10 });
            long b = GC.GetAllocatedBytesForCurrentThread();
            m.Render(o);
            allocated += GC.GetAllocatedBytesForCurrentThread() - b;
        }
        Console.WriteLine($"render with offsets: {allocated} bytes over 500 callbacks");
        Assert.Equal(0, allocated);
    }
}
