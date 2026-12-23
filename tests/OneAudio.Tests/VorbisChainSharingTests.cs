using Xunit;

namespace OneAudio.Tests;

public class VorbisChainSharingTests
{
    // Allocation of opening and reading a chain whose links all have the given setup, per link beyond the first.
    private static long PerLink(Func<int, int> channels)
    {
        const int links = 40;
        byte[] file = [.. Enumerable.Range(0, links).SelectMany(i => new VorbisStreamBuilder { Channels = channels(i) }.BuildFile(count: 4, serial: (uint)(i + 1)))];
        var buffer = new float[4096 * 2];
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var d = AudioDecoder.Open(new MemoryStream(file), VorbisTestEnv.Registry))
        {
            while (d.Read(buffer) > 0) { }
            Assert.Equal(d.LengthFrames, d.PositionFrames);
        }
        return (GC.GetAllocatedBytesForCurrentThread() - before) / links;
    }

    [Fact]
    public void Links_with_the_same_setup_share_it() => Assert.InRange(PerLink(_ => 2), 0, 10_000);
}
