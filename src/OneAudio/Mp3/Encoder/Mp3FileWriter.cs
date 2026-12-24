using OneAudio.Mp3;

namespace OneAudio.Mp3;

/// <summary>Settings of an <see cref="Mp3FileWriter"/>.</summary>
public sealed record Mp3FileWriterSettings
{
    /// <summary>Sample rate in Hz of the PCM passed to the writer, 3000 to 768000. Default 44100. Rates MP3 cannot carry are converted (see <see cref="OutputSampleRate"/>).</summary>
    public int InputSampleRate { get; init; } = 44100;

    /// <summary>Channels, 1 or 2. Default 2.</summary>
    public int Channels { get; init; } = 2;

    /// <summary>Encoder settings (bit rate, rate control, bandwidth).</summary>
    public Mp3EncoderSettings Encoder { get; init; } = new();

    /// <summary>
    /// Sample rate of the MP3 stream: 16000, 22050, 24000, 32000, 44100 or 48000. Default 0: the input rate when MP3 carries it,
    /// otherwise the next higher one (8000, 11025 and 12000 Hz become 16000; 44101 to 47999 become 48000), or 48000 above that.
    /// Input at another rate goes through the library's polyphase resampler.
    /// </summary>
    public int OutputSampleRate { get; init; }

    /// <summary>Quality of the resampler used when the rates differ. Default <see cref="ResamplerQuality.Polyphase"/>.</summary>
    public ResamplerQuality ResamplerQuality { get; init; } = ResamplerQuality.Polyphase;
}

/// <summary>
/// Writes an MP3 file: an Info or Xing header frame (frame count, seek table, encoder delay and padding for gapless decoders)
/// followed by the Layer III frames of an <see cref="Mp3Encoder"/>. No ID3 tag is written.
/// <para>
/// On a seekable stream the header frame is written first as a placeholder and rewritten by <see cref="Finish"/>, so memory use
/// does not grow. On a stream that cannot seek the frames are held in memory until <see cref="Finish"/>.
/// Input that is not at one of the six MP3 sampling rates goes through the library's resampler first.
/// </para>
/// </summary>
/// <remarks>After construction <see cref="Write"/> allocates nothing per frame (apart from the encoder's seek-table list). Not thread safe.</remarks>
public sealed class Mp3FileWriter : IDisposable
{
    private readonly Stream _out;
    private readonly bool _leaveOpen;
    private readonly Mp3Encoder _enc;
    private readonly int _channels;
    private readonly IResampler? _resampler;
    private readonly int _inputRate;
    private long _resampledFrames; // given to the encoder before the resampler is flushed
    private readonly float[] _resampled;
    private readonly MemoryStream? _held;
    private readonly long _startPosition;
    private long _inputFrames;
    private bool _finished, _disposed;

    /// <summary>Creates a writer; with a seekable stream the header frame is written immediately.</summary>
    /// <param name="output">A writable stream; it is positioned where the file starts.</param>
    /// <param name="settings">Writer settings.</param>
    /// <param name="leaveOpen">Leave <paramref name="output"/> open when the writer is disposed.</param>
    /// <exception cref="ArgumentException">The stream is not writable, or the rate or channel count is not supported.</exception>
    public Mp3FileWriter(Stream output, Mp3FileWriterSettings settings, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(settings);
        if (!output.CanWrite) throw new ArgumentException("The stream is not writable.", nameof(output));
        if (settings.Channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(settings), settings.Channels, "Channels must be 1 or 2.");
        if (settings.InputSampleRate is < 3000 or > 768000) throw new ArgumentOutOfRangeException(nameof(settings), settings.InputSampleRate, "InputSampleRate must be 3000 to 768000.");
        ArgumentNullException.ThrowIfNull(settings.Encoder);
        int outRate = settings.OutputSampleRate != 0 ? settings.OutputSampleRate : ChooseOutputRate(settings.InputSampleRate);
        _enc = new Mp3Encoder(outRate, settings.Channels, settings.Encoder);
        _out = output;
        _leaveOpen = leaveOpen;
        _channels = settings.Channels;
        OutputSampleRate = outRate;
        _inputRate = settings.InputSampleRate;
        if (outRate != settings.InputSampleRate)
        {
            _resampler = AudioResampler.Create(settings.InputSampleRate, outRate, _channels, settings.ResamplerQuality);
            _resampled = new float[_resampler.MaxOutputFrames(4096) * _channels + 64 * _channels];
        }
        else _resampled = [];

        if (output.CanSeek)
        {
            _startPosition = output.Position;
            output.Write(new byte[_enc.InfoFrameBytes]); // placeholder, rewritten by Finish
        }
        else _held = new MemoryStream();
    }

    /// <summary>The sample rate of the MP3 stream.</summary>
    public int OutputSampleRate { get; }

    /// <summary>The encoder, for its delay, padding and bandwidth properties.</summary>
    public Mp3Encoder Encoder => _enc;

    /// <summary>Input frames accepted so far, at the input rate.</summary>
    public long FramesWritten => _inputFrames;

    /// <summary>The MP3 sampling rate used for a given input rate (see <see cref="Mp3FileWriterSettings.OutputSampleRate"/>).</summary>
    public static int ChooseOutputRate(int inputRate)
    {
        ReadOnlySpan<int> rates = [16000, 22050, 24000, 32000, 44100, 48000];
        foreach (int r in rates) if (inputRate <= r) return r;
        return 48000;
    }

    /// <summary>Appends audio.</summary>
    /// <param name="pcm">Interleaved samples at the input rate, full scale ±1.0; a multiple of the channel count.</param>
    /// <exception cref="ArgumentException">The length is not a multiple of the channel count.</exception>
    /// <exception cref="InvalidOperationException">The writer is finished.</exception>
    /// <exception cref="IOException">The stream failed.</exception>
    public void Write(ReadOnlySpan<float> pcm)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished) throw new InvalidOperationException("The file is already finished.");
        if (pcm.Length % _channels != 0) throw new ArgumentException("pcm must hold whole frames.", nameof(pcm));
        _inputFrames += pcm.Length / _channels;
        if (_resampler is null) Push(pcm);
        else
        {
            while (!pcm.IsEmpty)
            {
                int frames = Math.Min(4096, pcm.Length / _channels);
                var block = pcm.Slice(0, frames * _channels);
                pcm = pcm.Slice(frames * _channels);
                while (!block.IsEmpty)
                {
                    _resampler.Process(block, _resampled, out int used, out int produced);
                    if (produced > 0) Push(_resampled.AsSpan(0, produced * _channels));
                    _resampledFrames += produced;
                    block = block.Slice(used * _channels);
                    if (used == 0 && produced == 0) break;
                }
            }
        }
    }

    private void Push(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            int taken = _enc.Write(samples);
            samples = samples.Slice(taken * _channels);
            Drain();
        }
    }

    private void Drain()
    {
        var sink = _held ?? _out;
        while (_enc.TryReadFrame(out var f)) sink.Write(f.Data.Span);
    }

    /// <summary>Flushes the encoder and completes the header frame. Further writes throw. Called by <see cref="Dispose"/>.</summary>
    /// <exception cref="IOException">The stream failed.</exception>
    public void Finish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished) return;
        _finished = true;
        if (_resampler is not null)
        {
            // As many samples as the input lasts, rounded: the resampler's tail can run one past that.
            long left = (long)Math.Round(_inputFrames * ((double)OutputSampleRate / _inputRate), MidpointRounding.AwayFromZero) - _resampledFrames;
            int n;
            while ((n = _resampler.Flush(_resampled)) > 0)
            {
                int take = (int)Math.Clamp(left, 0, n);
                Push(_resampled.AsSpan(0, take * _channels));
                left -= take;
            }
            // Rounding in the resampler's position can also leave a very long input a sample short.
            Array.Clear(_resampled);
            for (; left > 0; left--) Push(_resampled.AsSpan(0, _channels));
        }
        _enc.Finish();
        Drain();
        byte[] info = _enc.CreateInfoFrame();
        if (_held is null)
        {
            long end = _out.Position;
            _out.Position = _startPosition;
            _out.Write(info);
            _out.Position = end;
        }
        else
        {
            _out.Write(info);
            _held.Position = 0;
            _held.CopyTo(_out);
        }
    }

    /// <summary>Finishes the file (if not already) and closes the stream unless it was left open.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        try { if (!_finished) Finish(); }
        finally
        {
            _disposed = true;
            if (!_leaveOpen) _out.Dispose();
        }
    }
}
