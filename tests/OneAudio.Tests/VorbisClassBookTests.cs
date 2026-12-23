using Xunit;

namespace OneAudio.Tests;

/// <summary>A residue class book must cover every combination of classes (Vorbis I, section 8.6.1).</summary>
public class VorbisClassBookTests
{
    [Fact]
    public void A_class_book_with_too_few_entries_is_refused()
    {
        static void Open(int classifications) => AudioDecoder.Open(
            new MemoryStream(new VorbisStreamBuilder { Classifications = classifications }.BuildFile(4)),
            VorbisTestEnv.Registry).Dispose();

        Open(2);
        Assert.Throws<AudioFormatException>(() => Open(3));
    }
}
