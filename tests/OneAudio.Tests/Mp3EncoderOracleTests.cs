using System.Diagnostics;
using OneAudio.Mp3;
using Xunit;

namespace OneAudio.Tests;

/// <summary>
/// Encoder output decoded by two independent players run as black boxes (ffmpeg, mpg123), when they are on the machine:
/// no warnings or errors on stderr, the right rate, channel count and, through the Info frame's delay and padding, exactly the
/// input length, and the same samples as our decoder. Set ONEAUDIO_MP3_DUMP to a directory to keep the encoded files.
/// </summary>
public class Mp3EncoderOracleTests
{
    private const int Seconds = 3;

    public static TheoryData<string> Cases()
    {
        var d = new TheoryData<string>();
        foreach (int rate in new[] { 16000, 22050, 24000, 32000, 44100, 48000 })
            foreach (int ch in new[] { 1, 2 })
                foreach (var mode in new[] { "cbr-lo", "cbr-hi", "vbr-q3", "vbr-q8" })
                    d.Add($"{rate}-{ch}-{mode}");
        return d;
    }

    internal static Mp3EncoderSettings SettingsFor(int rate, int ch, string mode)
    {
        bool mpeg1 = rate >= 32000;
        return mode switch
        {
            "cbr-lo" => new() { Bitrate = (mpeg1 ? 48000 : 24000) * ch },
            "cbr-hi" => new() { Bitrate = Math.Min(mpeg1 ? 128000 * ch : 64000 * ch, mpeg1 ? 320000 : 160000) },
            "vbr-q3" => new() { RateControl = Mp3RateControl.Vbr, VbrQuality = 0.3 },
            "vbr-q8" => new() { RateControl = Mp3RateControl.Vbr, VbrQuality = 0.8 },
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    private static string? Tool(string name) => PathLookup.Find(name);

    private static (byte[] stdout, string stderr, int exit) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        return (ms.ToArray(), err.Result, p.ExitCode);
    }

    private static float[] AsFloats(byte[] b)
    {
        var f = new float[b.Length / 4];
        Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
        return f;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void IndependentDecodersAgree(string label)
    {
        var parts = label.Split('-');
        int rate = int.Parse(parts[0]), ch = int.Parse(parts[1]);
        string mode = parts[2] + (parts.Length > 3 ? "-" + parts[3] : "");
        string? ffmpeg = Tool("ffmpeg"), ffprobe = Tool("ffprobe");
        string? mpg123 = Tool("mpg123");
        string? dump = Environment.GetEnvironmentVariable("ONEAUDIO_MP3_DUMP");
        Assert.SkipUnless(dump is not null || ffmpeg is not null || mpg123 is not null, "Neither ffmpeg nor mpg123 is on PATH.");

        int frames = rate * Seconds + 77;
        var src = AacEncoderTests.Signal(rate, ch, frames);
        var mp3 = Mp3EncoderTests.Encode(src, rate, ch, SettingsFor(rate, ch, mode));
        var ours = Mp3EncoderTests.Decode(mp3, out var fmt);
        Assert.Equal(rate, fmt.SampleRate);
        Assert.Equal(ch, fmt.Channels);
        Assert.Equal(frames * ch, ours.Length);

        string dir = dump ?? Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") is { Length: > 0 } t ? t : Path.GetTempPath(), "oneaudio-mp3enc");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, label + ".mp3");
        File.WriteAllBytes(path, mp3);
        if (dump is not null)
        {
            var raw = new byte[ours.Length * 4];
            Buffer.BlockCopy(ours, 0, raw, 0, raw.Length);
            File.WriteAllBytes(path + ".ours.f32", raw);
        }
        string line = $"{label}: {mp3.Length} B, {mp3.Length * 8.0 / Seconds / 1000:F1} kbit/s";

        if (ffmpeg is not null)
        {
            var (pcm, err, exit) = Run(ffmpeg, "-v", "warning", "-nostdin", "-i", path, "-f", "f32le", "-");
            Assert.True(exit == 0 && err.Trim().Length == 0, $"ffmpeg stderr for {label}: {err}");
            var theirs = AsFloats(pcm);
            Assert.True(theirs.Length == ours.Length, $"ffmpeg length {theirs.Length / ch} vs {frames} frames for {label}");
            double max = 0;
            for (int i = 0; i < ours.Length; i++) max = Math.Max(max, Math.Abs(ours[i] - theirs[i]));
            line += $", ffmpeg max diff {max:E1}";
            Assert.True(max < 2e-5, $"ffmpeg differs from our decoder by {max:E2} for {label}");
            if (ffprobe is not null)
            {
                var (probe, perr, pexit) = Run(ffprobe, "-v", "error", "-show_entries", "stream=sample_rate,channels", "-of", "csv=p=0", path);
                Assert.True(pexit == 0 && perr.Trim().Length == 0, $"ffprobe stderr for {label}: {perr}");
                Assert.Equal($"{rate},{ch}", System.Text.Encoding.ASCII.GetString(probe).Trim());
            }
        }
        if (mpg123 is not null)
        {
            var (pcm, err, exit) = Run(mpg123, "-q", "-e", "f32", "-s", path);
            Assert.True(exit == 0 && err.Trim().Length == 0, $"mpg123 stderr for {label}: {err}");
            var theirs = AsFloats(pcm);
            Assert.True(theirs.Length == ours.Length, $"mpg123 length {theirs.Length / ch} vs {frames} frames for {label}");
            double max = 0;
            for (int i = 0; i < ours.Length; i++) max = Math.Max(max, Math.Abs(ours[i] - theirs[i]));
            line += $", mpg123 max diff {max:E1}";
            Assert.True(max < 2e-5, $"mpg123 differs from our decoder by {max:E2} for {label}");
        }
        Console.WriteLine("mp3enc oracle " + line);
        if (dump is null) File.Delete(path);
    }
}

internal static class PathLookup
{
    public static string? Find(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
