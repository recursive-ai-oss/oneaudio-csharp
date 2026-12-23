namespace OneAudio;

/// <summary>
/// Bounds what a stream may spend on decoder setup, over all the links of a chain together, in proportion to the bytes
/// read from it: twice <see cref="AudioLimits.MaxSetupBytes"/> to begin with, and <see cref="PerByte"/> more for every
/// header or packet byte. The cost of a setup is the memory its tables and buffers take, which also follows the time to build them.
/// </summary>
internal sealed class SetupAllowance(AudioLimits limits)
{
    internal const int PerByte = 256;

    private long _granted = 2L * limits.MaxSetupBytes;
    private long _spent;

    /// <summary>Counts bytes read from the stream.</summary>
    public void Read(long bytes) => _granted += bytes * PerByte;

    /// <summary>Accounts for setup about to be built.</summary>
    /// <exception cref="AudioLimitExceededException">The stream asks for more than its bytes allow.</exception>
    public void Spend(long cost)
    {
        if (cost > _granted - _spent) throw new AudioLimitExceededException(nameof(AudioLimits.MaxSetupBytes), _granted, _spent + cost);
        _spent += cost;
    }

    private (int, int, int) _shape;

    /// <summary>Accounts for a synthesizer, which consecutive links of one shape share.</summary>
    public void SpendSynthesizer(int channels, int shortBlock, int longBlock)
    {
        if (_shape == (channels, shortBlock, longBlock)) return;
        Spend((channels * 12L + 40) * longBlock); // transforms, windows and a few planes per channel
        _shape = (channels, shortBlock, longBlock);
    }

    public long Spent => _spent;
}
