using OneAudio.TimeStretching;

/// <summary>NativeAOT check for the time stretcher: half the frames at twice the speed, and the position mapping.</summary>
internal static class TimeStretchSmoke
{
    public static int Run()
    {
        var tone = new float[2 * 48_000];
        for (int i = 0; i < tone.Length; i++) tone[i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (i / 2) / 48_000);

        var stretcher = new TimeStretcher(48_000, 2) { Rate = 2 };
        var block = new float[2 * 1024];
        long frames = 0;
        for (int fed = 0; fed < 48_000;)
        {
            stretcher.Process(tone.AsSpan(2 * fed), block, out int used, out int written);
            fed += used;
            frames += written;
        }
        for (int n; (n = stretcher.Flush(block)) > 0;) frames += n;

        if (frames != 24_000 || !stretcher.TryGetSourcePosition(12_000, out double position) || position != 24_000)
        {
            Console.Error.WriteLine($"time stretch: {frames} frames");
            return 1;
        }
        Console.WriteLine($"time stretch: 48000 frames at rate 2 -> {frames}");
        return 0;
    }
}
