using Xunit;

namespace OneAudio.Devices.Tests;

/// <summary>Discards over and over under a render callback that reads the counters, which must never leave the two waiting.</summary>
internal static class DiscardWhileReadingCounters
{
    public static void Run(string? deviceId, IAudioDeviceBackend backend)
    {
        AudioOutputDevice? device = null;
        RenderCallback reading = (output, in context) =>
        {
            output.Clear();
            Thread.SpinWait(2000); // leaves time for a discard to begin during the callback
            _ = Volatile.Read(ref device)?.Counters;
        };
        var opened = AudioOutputDevice.Open(reading, new DeviceStreamOptions { DeviceId = deviceId }, backend);
        Volatile.Write(ref device, opened);
        opened.Start();

        var discards = new Thread(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                Assert.True(opened.Discard());
                Thread.Sleep(1);
            }
        })
        { IsBackground = true };
        discards.Start();

        // Disposing a hung device would hang too, so it is left behind when this fails.
        Assert.True(discards.Join(TimeSpan.FromSeconds(20)), "Discard did not return");
        opened.Dispose();
    }
}
