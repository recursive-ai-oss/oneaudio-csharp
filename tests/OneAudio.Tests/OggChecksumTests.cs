using OneAudio.Ogg;
using Xunit;

namespace OneAudio.Tests;

public class OggChecksumTests
{
    [Fact]
    public void Any_length_matches_the_bitwise_definition()
    {
        var data = new byte[70_000];
        new Random(5).NextBytes(data);
        foreach (int length in new[] { 0, 1, 7, 8, 9, 15, 16, 17, 255, 65_307, 70_000 })
        {
            var part = data.AsSpan(0, length);
            Assert.Equal(OggBuilder.Crc(part), OggCrc.Update(0, part));
            Assert.Equal(OggBuilder.Crc(part), OggCrc.Update(OggCrc.Update(0, part[..(length / 3)]), part[(length / 3)..]));
        }
    }
}
