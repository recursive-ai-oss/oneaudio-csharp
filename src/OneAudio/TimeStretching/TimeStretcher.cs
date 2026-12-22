using OneAudio.Kernels;

namespace OneAudio.TimeStretching;

/// <summary>Analysis window and search range of a <see cref="TimeStretcher"/>. The defaults suit speech and music.</summary>
public sealed record TimeStretcherOptions
{
    /// <summary>
    /// Length of the overlapping segments in milliseconds, 5 to 200. Default 40. Output is built in steps of half this
    /// length. Longer windows hold sustained and polyphonic material together better; shorter ones keep transients
    /// and fast speech tighter and lower the latency.
    /// </summary>
    public double WindowMilliseconds { get; init; } = 40;

    /// <summary>
    /// How far, in milliseconds to each side of the nominal position, a segment may be taken from so that it lines up
    /// with the output so far, 0 to 100. Default 12. It should be at least half the period of the lowest pitch that
    /// matters (12 ms covers 42 Hz). Larger values cost more CPU. Zero turns alignment off.
    /// </summary>
    public double SearchMilliseconds { get; init; } = 12;
}

/// <summary>
/// Changes the playback speed of a stream of interleaved float audio without changing its pitch, using waveform
/// similarity overlap-add (W. Verhelst and M. Roelands, ICASSP 1993).
/// </summary>
/// <remarks>
/// <para>
/// Feed input with <see cref="Process"/> in blocks of any size, call <see cref="Flush"/> at the end of the stream and
/// <see cref="Reset"/> after a seek. All channels are cut at the same places, chosen from all of them together, so they
/// stay in phase with each other. At a rate of exactly 1 the output is the input, sample for sample.
/// </para>
/// <para>
/// Output frame numbers count from construction or the last <see cref="Reset"/>.
/// <see cref="TryGetSourcePosition"/> maps each of them to a source position: a continuous, piecewise linear timeline
/// that advances by the rate per output frame, so it can serve as a playback clock. The audio heard at an output frame
/// is taken from within <see cref="TimeStretcherOptions.SearchMilliseconds"/> plus
/// |rate - 1| windows/2 of that position.
/// </para>
/// <para>
/// Everything is allocated by the constructor; no other member allocates, locks or blocks (argument and misuse
/// exceptions aside). Instances are not thread safe: use one from one thread at a time, or synchronise. The same input,
/// rate changes at the same output frames and options give the same output on a given machine, however input and
/// output are split into calls; machines with different vector widths may differ.
/// </para>
/// <para>
/// Quality is best from 0.5 to 2 times. Beyond that the whole range down to <see cref="MinRate"/> and up to
/// <see cref="MaxRate"/> works, but slow rates audibly repeat (buzz, echo) and fast ones drop material (choppy speech).
/// </para>
/// </remarks>
public sealed class TimeStretcher
{
    /// <summary>Slowest supported rate, 1/16.</summary>
    public const double MinRate = 1.0 / 16;

    /// <summary>Fastest supported rate, 16.</summary>
    public const double MaxRate = 16;

    private const int HistoryLength = 1024;

    // A segment a full search range from the nominal position must correlate this much better (as a fraction) than one
    // at it. Without the preference, material with many equally good matches wanders over the whole range.
    private const double FarPenalty = 0.25;

    private readonly int _channels;
    private readonly int _hop;          // output frames per step; half the window
    private readonly int _search;       // frames to each side of the nominal position
    private readonly int _stride;       // lag step of the coarse search
    private readonly float[] _buf;      // interleaved input still needed
    private readonly int _cap;          // frames
    private readonly float[] _block;    // the output step being handed out
    private readonly float[] _fade;
    private readonly (long Output, double Source, double Rate)[] _history = new (long, double, double)[HistoryLength];

    private double _rate = 1;
    private long _origin;               // source frame of _buf[0]
    private int _count;                 // frames in _buf
    private long _totalIn;
    private long _previous;             // source frame where the previous segment started
    private long _computed;             // output frames built
    private long _emitted;              // output frames handed out
    private int _blockPos, _blockLength;
    private int _historyHead, _historyCount;
    private long _base;                 // source position given to Reset
    private bool _ending;

    /// <summary>Creates a stretcher for one stream, at rate 1.</summary>
    /// <param name="sampleRate">Frames per second, 1 to <c>AudioLimits.Default.MaxSampleRate</c>.</param>
    /// <param name="channels">Interleaved channels, 1 to <c>AudioLimits.Default.MaxChannels</c>.</param>
    /// <param name="options">Window and search range; null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">An argument is outside its range.</exception>
    public TimeStretcher(int sampleRate, int channels, TimeStretcherOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRate, AudioLimits.Default.MaxSampleRate);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, AudioLimits.Default.MaxChannels);
        options ??= new TimeStretcherOptions();
        if (!(options.WindowMilliseconds >= 5 && options.WindowMilliseconds <= 200))
            throw new ArgumentOutOfRangeException(nameof(options), "WindowMilliseconds must be within 5..200.");
        if (!(options.SearchMilliseconds >= 0 && options.SearchMilliseconds <= 100))
            throw new ArgumentOutOfRangeException(nameof(options), "SearchMilliseconds must be within 0..100.");

        SampleRate = sampleRate;
        _channels = channels;
        _hop = Math.Max(16, (int)Math.Round(sampleRate * options.WindowMilliseconds / 2000));
        _search = (int)Math.Round(sampleRate * options.SearchMilliseconds / 1000);
        _stride = Math.Max(1, sampleRate / 24_000);
        // The most a step can need at MaxRate, from the oldest frame kept to the newest frame read.
        _cap = (int)(MaxRate + 1) * _hop + 2 * _search + 16 + Math.Max(_hop, 1024);
        _buf = new float[_cap * channels];
        _block = new float[_hop * channels];
        _fade = new float[_hop];
        for (int i = 0; i < _hop; i++) _fade[i] = (float)(0.5 - 0.5 * Math.Cos(Math.PI * i / _hop));
        Reset();
    }

    /// <summary>Frames per second, as given to the constructor.</summary>
    public int SampleRate { get; }

    /// <summary>Channels per frame.</summary>
    public int Channels => _channels;

    /// <summary>
    /// Playback speed: source frames per output frame. 2 plays twice as fast (half as many frames out), 0.5 half as
    /// fast. Default 1. May be changed at any time without a click; a change applies from the next step of half a
    /// window, after any output already built.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not within <see cref="MinRate"/>..<see cref="MaxRate"/>.</exception>
    public double Rate
    {
        get => _rate;
        set
        {
            if (!(value >= MinRate && value <= MaxRate))
                throw new ArgumentOutOfRangeException(nameof(value), value, $"Rate must be within {MinRate}..{MaxRate}.");
            _rate = value;
        }
    }

    /// <summary>
    /// The most input, in source frames, that must have been fed beyond an output frame's source position before that
    /// frame can be produced, at the current rate. The output itself is not delayed: output frame 0 is source frame 0.
    /// Half a window at rate 1; otherwise about half a window times max(1, rate) plus the search range (up to a whole
    /// window over the first few steps of a slowed stream).
    /// </summary>
    public int LatencyFrames
    {
        get
        {
            double position = PositionOf(_computed);
            long continuation = _previous + _hop;
            if (_rate == 1 && continuation == (long)Math.Ceiling(position)) return _hop;
            // The second term matters only at the start of a slowed stream, where segments cannot begin before frame 0.
            return (int)Math.Max(Math.Ceiling(_hop * Math.Max(1, _rate)) + _search + 1, continuation + _hop - (long)position);
        }
    }

    /// <summary>Output frames written since construction or the last <see cref="Reset"/>.</summary>
    public long OutputFrames => _emitted;

    /// <summary>The source position, in frames, of the next output frame to be written.</summary>
    public double SourcePosition => _base + PositionOf(_emitted);

    /// <summary>
    /// The source position of an output frame. Valid for frames 0 to <see cref="OutputFrames"/> (the latter is the
    /// next one), as far back as the last 1024 rate changes.
    /// </summary>
    /// <param name="outputFrame">Output frame number, counted from construction or the last <see cref="Reset"/>.</param>
    /// <param name="sourceFrame">Position in source frames, fractional in general; 0 if the method returns false.</param>
    /// <returns>False if the frame has not been written yet or its history has been dropped.</returns>
    public bool TryGetSourcePosition(long outputFrame, out double sourceFrame)
    {
        sourceFrame = 0;
        if (outputFrame < 0 || outputFrame > _emitted) return false;
        for (int i = 0; i < _historyCount; i++)
        {
            var (output, source, rate) = _history[(_historyHead - i + HistoryLength) % HistoryLength];
            if (output > outputFrame) continue;
            sourceFrame = _base + source + (outputFrame - output) * rate;
            return true;
        }
        return false;
    }

    /// <summary>
    /// An upper bound on the output frames <see cref="Process"/> can write when given <paramref name="inputFrames"/>
    /// input frames at the current rate, for sizing buffers.
    /// </summary>
    /// <param name="inputFrames">Input frame count.</param>
    /// <exception cref="ArgumentOutOfRangeException">The count is negative.</exception>
    public int MaxOutputFrames(int inputFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputFrames);
        double ahead = Math.Max(0, _totalIn + (double)inputFrames - PositionOf(_computed));
        return (int)Math.Min(int.MaxValue / 2, _blockLength - _blockPos + Math.Ceiling(ahead / _rate) + _hop);
    }

    /// <summary>
    /// Stretches as much of <paramref name="input"/> as fits into <paramref name="output"/>. Both are interleaved and
    /// only whole frames are used. Input not consumed (the output filled up) must be offered again; if the output was
    /// not filled, all the input was consumed.
    /// </summary>
    /// <param name="input">Source samples.</param>
    /// <param name="output">Receives stretched samples.</param>
    /// <param name="inputFramesUsed">Frames consumed from <paramref name="input"/>.</param>
    /// <param name="outputFramesWritten">Frames written to <paramref name="output"/>.</param>
    /// <exception cref="InvalidOperationException">Input was given after <see cref="Flush"/> without a <see cref="Reset"/>.</exception>
    public void Process(ReadOnlySpan<float> input, Span<float> output, out int inputFramesUsed, out int outputFramesWritten)
    {
        int inFrames = input.Length / _channels, outFrames = output.Length / _channels;
        if (_ending && inFrames > 0) throw new InvalidOperationException("Call Reset before feeding input after Flush.");
        int used = 0, written = 0;
        while (true)
        {
            written += Emit(output, written, outFrames);
            if (written >= outFrames) break;
            long need = Build();
            if (need == 0)
            {
                if (_blockLength == 0) break;   // drained
                continue;
            }
            int n = (int)Math.Min(need - _totalIn, inFrames - used);
            if (n <= 0) break;
            Append(input.Slice(used * _channels, n * _channels), n);
            used += n;
        }
        inputFramesUsed = used;
        outputFramesWritten = written;
    }

    /// <summary>
    /// Ends the stream and writes the remaining output: everything up to the source position of the last input frame,
    /// so that at a constant rate the whole stream is about input / rate frames, rounded up. Call repeatedly until it
    /// returns 0, then <see cref="Reset"/> before feeding input again. <see cref="Rate"/> may still change between calls.
    /// </summary>
    /// <param name="output">Receives stretched samples.</param>
    /// <returns>Frames written.</returns>
    public int Flush(Span<float> output)
    {
        _ending = true;
        Process(default, output, out _, out int written);
        return written;
    }

    /// <summary>
    /// Discards all buffered audio and history, as for a seek. <see cref="Rate"/> is kept; <see cref="OutputFrames"/>
    /// restarts at 0.
    /// </summary>
    /// <param name="sourceFrame">The source position of the next input frame, which the mapping counts from.</param>
    public void Reset(long sourceFrame = 0)
    {
        _base = sourceFrame;
        _origin = 0;
        _count = 0;
        _totalIn = 0;
        _previous = -_hop;   // so that the first step continues from source frame 0
        _computed = 0;
        _emitted = 0;
        _blockPos = 0;
        _blockLength = 0;
        _ending = false;
        _historyHead = 0;
        _historyCount = 1;
        _history[0] = (0, 0, _rate);
    }

    private double PositionOf(long outputFrame)
    {
        // Frames at or after the newest entry are the common case; older ones are only asked for behind a rate change.
        for (int i = 0; i < _historyCount; i++)
        {
            var (output, source, rate) = _history[(_historyHead - i + HistoryLength) % HistoryLength];
            if (output <= outputFrame) return source + (outputFrame - output) * rate;
        }
        return 0;
    }

    private int Emit(Span<float> output, int at, int outFrames)
    {
        int n = Math.Min(_blockLength - _blockPos, outFrames - at);
        if (n <= 0) return 0;
        _block.AsSpan(_blockPos * _channels, n * _channels).CopyTo(output[(at * _channels)..]);
        _blockPos += n;
        _emitted += n;
        return n;
    }

    /// <summary>
    /// Builds the next step once the previous one has been handed out. Returns 0 when a step was built (or the stream
    /// is drained, leaving the block empty), else the number of source frames that must have arrived first.
    /// </summary>
    private long Build()
    {
        _blockPos = _blockLength = 0;
        double position = PositionOf(_computed);
        var (_, _, rate) = _history[_historyHead];
        double newRate = _rate;
        // At rate 1 the timeline is put on a whole frame (upwards, so it never runs backwards): output equals input.
        if (newRate == 1) position = Math.Ceiling(position);

        // The segment built now is centred half a window ahead, at the position of the next step.
        long nominal = (long)Math.Floor(position + _hop * newRate + 0.5) - _hop;
        long continuation = _previous + _hop;
        long low = nominal, high = nominal;
        if (newRate != 1)
        {
            low = Math.Max(0, nominal - _search);
            high = Math.Max(low, nominal + _search);
            if (_ending) high = Math.Max(low, Math.Min(high, _totalIn - _hop));
        }

        if (!_ending)
        {
            long need = Math.Max(continuation, high) + _hop;
            if (need > _totalIn) return need;
        }

        if (newRate != rate) AddHistory(_computed, position, newRate);

        int length = _hop;
        if (_ending)
        {
            double left = (_totalIn - position) / newRate;
            length = left <= 0 ? 0 : (int)Math.Min(_hop, Math.Ceiling(left));
            if (length == 0) return 0;
            PadTo(Math.Max(continuation, high) + _hop, position);
        }

        long start = high == low ? low : BestMatch(continuation, low, high, nominal);
        var from = _buf.AsSpan((int)(continuation - _origin) * _channels, length * _channels);
        var to = _buf.AsSpan((int)(start - _origin) * _channels, length * _channels);
        if (start == continuation)
        {
            from.CopyTo(_block);
        }
        else
        {
            for (int i = 0, k = 0; i < length; i++)
            {
                float w = _fade[i];
                for (int c = 0; c < _channels; c++, k++) _block[k] = from[k] + w * (to[k] - from[k]);
            }
        }

        _previous = start;
        _blockLength = length;
        _computed += length;
        return 0;
    }

    /// <summary>The start in [low, high] whose first half window is most like the natural continuation of the output.</summary>
    private long BestMatch(long continuation, long low, long high, long nominal)
    {
        // The continuation itself is a perfect match.
        if (continuation >= low && continuation <= high) return continuation;

        int length = _hop * _channels;
        var target = _buf.AsSpan((int)(continuation - _origin) * _channels, length);
        // Keeps rounding in the running energy from inflating the score of a nearly silent candidate.
        double floor = 1e-4 * StretchKernels.Dot(target, target) + 1e-12;
        long best = Math.Clamp(nominal, low, high);
        double bestScore = Score(target, best, Energy(best, _hop), floor, nominal);
        double energy = Energy(low, _hop);
        long stride = _stride;
        for (long p = low; p <= high; p += stride)
        {
            double score = Score(target, p, energy, floor, nominal);
            if (score > bestScore) { bestScore = score; best = p; }
            if (p + stride <= high) energy += Energy(p + _hop, _stride) - Energy(p, _stride);
        }

        if (_stride > 1)
        {
            long from = Math.Max(low, best - _stride + 1), to = Math.Min(high, best + _stride - 1);
            for (long p = from; p <= to; p++)
            {
                double score = Score(target, p, Energy(p, _hop), floor, nominal);
                if (score > bestScore) { bestScore = score; best = p; }
            }
        }
        return best;
    }

    /// <summary>
    /// Normalised cross-correlation (up to the constant factor of the target's energy), weighted down with the square
    /// of the distance from the nominal position.
    /// </summary>
    private double Score(ReadOnlySpan<float> target, long start, double energy, double floor, long nominal)
    {
        double match = StretchKernels.Dot(target, _buf.AsSpan((int)(start - _origin) * _channels, target.Length))
            / Math.Sqrt(Math.Max(0, energy) + floor);
        double distance = (start - nominal) / (double)Math.Max(1, _search);
        double weight = 1 - FarPenalty * distance * distance;
        return match > 0 ? match * weight : match / weight;
    }

    private double Energy(long start, int frames)
    {
        var x = _buf.AsSpan((int)(start - _origin) * _channels, frames * _channels);
        return StretchKernels.Dot(x, x);
    }

    private void AddHistory(long output, double source, double rate)
    {
        // Two changes at the same frame cannot both matter: the later one replaces the earlier.
        if (_history[_historyHead].Output != output)
        {
            _historyHead = (_historyHead + 1) % HistoryLength;
            if (_historyCount < HistoryLength) _historyCount++;
        }
        _history[_historyHead] = (output, source, rate);
    }

    private void Append(ReadOnlySpan<float> input, int frames)
    {
        if (_count + frames > _cap) Compact(PositionOf(_computed));
        input.CopyTo(_buf.AsSpan(_count * _channels));
        _count += frames;
        _totalIn += frames;
    }

    /// <summary>Zeros the buffer up to source frame <paramref name="end"/>, past the last input.</summary>
    private void PadTo(long end, double position)
    {
        if (end - _origin > _cap) Compact(position);
        int want = (int)(end - _origin);
        if (want <= _count) return;
        _buf.AsSpan(_count * _channels, (want - _count) * _channels).Clear();
        _count = want;
    }

    private void Compact(double position)
    {
        // No later step reads more than half a window plus the search range behind the current position.
        long keep = (long)position - _hop - _search - 4;
        int drop = (int)Math.Clamp(keep - _origin, 0, _count);
        _buf.AsSpan(drop * _channels, (_count - drop) * _channels).CopyTo(_buf);
        _origin += drop;
        _count -= drop;
    }
}
