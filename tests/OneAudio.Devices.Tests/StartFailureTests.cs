using OneAudio.Devices;
using Xunit;

namespace OneAudio.Devices.Tests;

/// <summary>A runtime that cannot start threads (a browser): Start says so, and the device can still be disposed.</summary>
public class StartFailureTests
{
    [Fact]
    public void StartWithoutThreadsThrowsAndLeavesADisposableDevice()
    {
        var output = AudioOutputDevice.Open(static (Span<float> _, in RenderContext _) => { }, backend: UnavailableBackend.Instance);
        output.EngineForTests.StartThread = static _ => throw new PlatformNotSupportedException();

        var error = Assert.Throws<PlatformNotSupportedException>(output.Start);
        Assert.Contains("IsManual", error.Message);
        Assert.False(output.EngineForTests.HasSupervisorThread);
        Assert.Throws<PlatformNotSupportedException>(output.Start); // still unstarted, so it says so again

        output.Dispose();
        output.Dispose();
        Assert.Throws<ObjectDisposedException>(output.Start);
    }
}
