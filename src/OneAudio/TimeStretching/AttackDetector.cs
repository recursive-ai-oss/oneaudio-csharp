namespace OneAudio.TimeStretching;

/// <summary>
/// Finds attacks as input arrives: a 2 ms block whose first difference (which favours what is sudden and high) is more
/// than twice as strong as any in the 30 ms before it. Pitch pulses, which have their like a period earlier, do not count.
/// </summary>
internal sealed class AttackDetector
{
    private const int Past = 15;    // blocks compared against
    private const int Apart = 10;   // blocks within which a second attack is part of the first

    private readonly int _channels;
    private readonly float _floor;
    private readonly float[] _levels = new float[Past + 1];
    private readonly long[] _found;   // source frames, a ring
    private long _count;              // attacks found
    private long _blocks;
    private long _lastBlock;
    private double _sum;
    private int _fill;
    private float _last;

    // capacity: source frames the owner holds. Every attack within them is remembered.
    public AttackDetector(int sampleRate, int channels, int capacity)
    {
        _channels = channels;
        BlockFrames = Math.Max(1, (int)Math.Round(sampleRate * 0.002));
        // Differences of neighbouring samples shrink as the rate rises.
        _floor = 0.002f * 48_000 / sampleRate;
        _found = new long[capacity / ((Apart + 1) * BlockFrames) + 4];
        Reset();
    }

    public int BlockFrames { get; }

    public void Reset()
    {
        Array.Clear(_levels);
        _count = _blocks = 0;
        _lastBlock = -Apart - 1;
        _sum = 0;
        _fill = 0;
        _last = 0;
    }

    public void Add(ReadOnlySpan<float> interleaved)
    {
        for (int k = 0; k < interleaved.Length; k += _channels)
        {
            float mono = 0;
            for (int c = 0; c < _channels; c++) mono += interleaved[k + c];
            mono /= _channels;
            float difference = mono - _last;
            _last = mono;
            _sum += (double)difference * difference;
            if (++_fill == BlockFrames) EndBlock();
        }
    }

    /// <summary>The first remembered attack at or after a source frame.</summary>
    public bool TryNext(long from, out long frame)
    {
        for (long i = Math.Max(0, _count - _found.Length); i < _count; i++)
        {
            frame = _found[i % _found.Length];
            if (frame >= from) return true;
        }

        frame = 0;
        return false;
    }

    private void EndBlock()
    {
        float level = (float)Math.Sqrt(_sum / BlockFrames);
        _sum = 0;
        _fill = 0;
        // The block just before is left out: an attack may begin in it.
        float before = 0;
        for (long i = Math.Max(0, _blocks - Past); i < _blocks - 1; i++) before = Math.Max(before, _levels[i % _levels.Length]);
        if (_blocks >= 2 && level > _floor && level > 2 * before && _blocks - _lastBlock > Apart)
        {
            _found[_count++ % _found.Length] = _blocks * BlockFrames;
            _lastBlock = _blocks;
        }

        _levels[_blocks++ % _levels.Length] = level;
    }
}
