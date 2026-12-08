using System.Buffers.Binary;

namespace OneAudio.Mp3;

/// <summary>
/// MPEG audio Layer III encoder: MPEG-1 at 32, 44.1 and 48 kHz and MPEG-2 (low sampling frequencies) at 16, 22.05 and 24 kHz,
/// mono or stereo. PCM in, MPEG audio frames out, plus the Xing/Info header frame that records the frame count, a seek table
/// and the encoder delay and padding for gapless playback.
/// <para>
/// Usage mirrors the other packet-level encoders: <see cref="Write"/> takes input until one granule of 576 frames is complete
/// and returns how much it took; collect frames with <see cref="TryReadFrame"/>; offer the rest. <see cref="Finish"/> flushes
/// the tail. Finished frames can be held back for a few frames while the bit reservoir fills them, so collect after every write.
/// </para>
/// <code>
/// var enc = new Mp3Encoder(24000, 1, new Mp3EncoderSettings { Bitrate = 48000 });
/// while (input.Length > 0)
/// {
///     int taken = enc.Write(input);
///     input = input.Slice(taken);
///     while (enc.TryReadFrame(out var f)) file.Write(f.Data.Span);
/// }
/// enc.Finish();
/// while (enc.TryReadFrame(out var f)) file.Write(f.Data.Span);
/// // The Info frame goes first in the file: enc.CreateInfoFrame() after Finish (or use Mp3FileWriter, which does it).
/// </code>
/// <para>
/// <b>Timing.</b> Decoded sample <i>EncoderDelay + 529</i> is the first input sample (529 is the decoder's own filterbank delay).
/// After <see cref="Finish"/> the frames decode to <c>FrameCount * FrameLength</c> samples, of which the last
/// <see cref="EndPaddingFrames"/> (counted from the end of the input, before the decoder's delay) are padding; the Info frame
/// records both numbers, which gapless decoders use to cut the decoded output to exactly the input length.
/// </para>
/// <para>
/// <b>Method.</b> The 32-band polyphase filterbank, hybrid MDCT with the four window shapes and alias reduction of ISO/IEC
/// 11172-3; a Johnston-style noise model (Bark spreading, tonality from spectral flatness, threshold in quiet); the usual
/// two-loop quantization with scalefactor noise shaping and a bit reservoir; per-frame left/right or mid/side choice by
/// perceptual entropy; short blocks chosen by a high-band attack detector with one granule of look-ahead. Not used: intensity
/// stereo, scalefactor sharing between granules (scfsi), mixed blocks, subblock gain, preflag, scalefac_scale, CRC.
/// </para>
/// After construction no allocation happens per frame except the growth of the frame-size list behind the seek table. Output
/// is deterministic for identical input and settings on a platform. Channels and rate are fixed at construction; feed one encoder
/// one stream. Instances are not thread-safe.
/// </summary>
public sealed partial class Mp3Encoder
{
    /// <summary>The decoder's own filterbank delay in samples (528 + 1); not part of <see cref="EncoderDelay"/>.</summary>
    public const int DecoderDelay = 529;

    private const int Granule = 576;
    private const int HeaderBytes = 4;

    private readonly int _rate, _channels;
    private readonly bool _mpeg1, _vbr, _joint, _shortBlocks;
    private readonly int _gpf;           // granules per frame
    private readonly int _sideBytes;
    private readonly int _maxRes;        // largest main_data_begin
    private readonly int _bandIdx;
    private readonly int _rateField;
    private readonly int[] _rates;       // standard bit rates of this version
    private readonly int _cbrIndex;      // index into _rates
    private readonly int _vbrMin, _vbrMax; // index range for VBR
    private readonly double _vbrTol;
    private readonly int _cutLong, _cutShort;
    private readonly int _hbSubband;

    private readonly Mp3EncFilterbank[] _fb;
    private readonly float[][] _pcm;      // planar staging, one granule per channel
    private int _fill;
    private readonly float[][][] _sb;     // [channel][3][576] subband samples (t * 32 + k)
    private int _a0, _a1 = 1, _a2 = 2;
    private readonly float[] _e0 = new float[18], _e1 = new float[18], _e36 = new float[36];
    private bool _sCur, _sNext;
    private int _lastType;
    private long _arrived;               // granules analysed
    private readonly float[] _spec = new float[576];
    private readonly float[] _acc18 = new float[18], _acc6 = new float[6];

    // One frame's worth of spectra and results.
    private readonly float[][][] _xr;     // [gr][ch][576]
    private readonly float[][][] _thr;    // [gr][ch][39]
    private readonly float[] _rho = new float[39];
    private readonly float[][][] _msXr;
    private readonly float[][][] _msThr;
    private readonly double[][] _pe;
    private readonly int[] _types;
    private int _gr;
    private readonly Mp3EncGranule[][] _gc;
    private readonly Mp3EncCoder _coder;
    private readonly Mp3EncLayout _long, _short;
    private readonly Mp3EncBitWriter _main;
    private readonly byte[] _zeros = new byte[1024];

    // Pending frames: a frame stays queued until the reservoir has filled all of its data bytes.
    private readonly Slot[] _slots;
    private int _head, _count;
    private int _unfilled;               // data bytes still free in queued frames (the reservoir, as main_data_begin sees it)
    private int _padAcc;                 // fractional slot accumulator for the padding bit
    private long _framesProduced;
    private long _framesReleased;
    private long _inputFrames;
    private bool _finished;

    // Statistics for the Info frame.
    private int[] _sizes = new int[256];
    private long _bytesProduced;
    private ushort _musicCrc;
    private readonly int _infoBitrateIndex;
    private int _endPadding;

    private sealed class Slot
    {
        public readonly byte[] Buf;
        public int Length, DataStart, Filled;
        public Slot(int capacity) => Buf = new byte[capacity];
        public int Cap => Length - DataStart;
        public bool Complete => Filled >= Cap;
    }

    /// <summary>Creates an encoder.</summary>
    /// <param name="sampleRate">16000, 22050, 24000, 32000, 44100 or 48000 Hz.</param>
    /// <param name="channels">1 or 2.</param>
    /// <param name="settings">Encoder options; defaults when null.</param>
    /// <exception cref="ArgumentException">The rate, channel count or a setting is not supported or out of range.</exception>
    public Mp3Encoder(int sampleRate, int channels, Mp3EncoderSettings? settings = null)
    {
        settings ??= new Mp3EncoderSettings();
        _bandIdx = Mp3EncTables.BandIndex(sampleRate);
        if (_bandIdx < 0)
            throw new ArgumentException($"MP3 encoding needs a sampling rate of 16000, 22050, 24000, 32000, 44100 or 48000 Hz, not {sampleRate}.", nameof(sampleRate));
        if (channels is < 1 or > 2) throw new ArgumentException($"MP3 encoding takes one or two channels, not {channels}.", nameof(channels));
        _rate = sampleRate;
        _channels = channels;
        _mpeg1 = sampleRate >= 32000;
        _rates = _mpeg1 ? Mp3EncTables.Mpeg1Bitrates : Mp3EncTables.Mpeg2Bitrates;
        _gpf = _mpeg1 ? 2 : 1;
        _sideBytes = _mpeg1 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17);
        _maxRes = _mpeg1 ? 511 : 255;
        _rateField = Mp3EncTables.RateField(sampleRate);
        _vbr = settings.RateControl == Mp3RateControl.Vbr;
        _joint = settings.JointStereo && channels == 2;
        _shortBlocks = settings.ShortBlocks;
        if (!Enum.IsDefined(settings.RateControl)) throw new ArgumentException("Unknown rate control mode.", nameof(settings));
        if (!(settings.VbrQuality >= 0 && settings.VbrQuality <= 1)) throw new ArgumentException("VbrQuality must be between 0 and 1.", nameof(settings));
        _vbrTol = 0.5;
        _quality = settings.VbrQuality;

        int defaultRate = Math.Min(64000 * channels, _rates[^1]);
        int bitrate = settings.Bitrate == 0 ? defaultRate : settings.Bitrate;
        _cbrIndex = Array.IndexOf(_rates, bitrate);
        if (_cbrIndex < 0)
            throw new ArgumentException($"{bitrate} bit/s is not a Layer III rate at {sampleRate} Hz; use one of {string.Join(", ", _rates)}.", nameof(settings));
        _vbrMin = 0; _vbrMax = _rates.Length - 1;
        if (settings.MinBitrate != 0)
        {
            _vbrMin = Array.IndexOf(_rates, settings.MinBitrate);
            if (_vbrMin < 0) throw new ArgumentException($"MinBitrate {settings.MinBitrate} is not a Layer III rate at {sampleRate} Hz.", nameof(settings));
        }
        if (settings.MaxBitrate != 0)
        {
            _vbrMax = Array.IndexOf(_rates, settings.MaxBitrate);
            if (_vbrMax < 0) throw new ArgumentException($"MaxBitrate {settings.MaxBitrate} is not a Layer III rate at {sampleRate} Hz.", nameof(settings));
        }
        if (_vbrMin > _vbrMax) throw new ArgumentException("MinBitrate is above MaxBitrate.", nameof(settings));
        // Drop rates whose frames cannot hold the side information plus a few data bytes.
        while (_vbrMin < _vbrMax && FrameBytes(_vbrMin) - HeaderBytes - _sideBytes < 8) _vbrMin++;
        int lowest = _vbr ? _vbrMin : _cbrIndex;
        if (FrameBytes(lowest) - HeaderBytes - _sideBytes < 1)
            throw new ArgumentException($"{_rates[lowest]} bit/s leaves no room for audio at {sampleRate} Hz with {channels} channel(s).", nameof(settings));

        int bw = settings.Bandwidth;
        if (bw < 0) throw new ArgumentException("Bandwidth must not be negative.", nameof(settings));
        if (bw == 0) bw = AutoBandwidth((_vbr ? Math.Min(_rates[_vbrMax], 64000 * channels) : _rates[_cbrIndex]) / channels);
        bw = Math.Min(bw, (int)(_rate / 2 * 0.97));
        Bandwidth = bw;
        _cutLong = Math.Min(576, (int)Math.Ceiling(bw / (_rate / 2.0) * 576));
        _cutShort = Math.Min(192, (int)Math.Ceiling(bw / (_rate / 2.0) * 192));
        _hbSubband = Math.Clamp((int)Math.Ceiling(3000.0 / (_rate / 64.0)), 1, 31);

        _fb = new Mp3EncFilterbank[channels];
        _pcm = new float[channels][];
        _sb = new float[channels][][];
        for (int c = 0; c < channels; c++)
        {
            _fb[c] = new Mp3EncFilterbank();
            _pcm[c] = new float[Granule];
            _sb[c] = [new float[Granule], new float[Granule], new float[Granule]];
        }
        _xr = NewCube(_gpf, channels, 576); _thr = NewCube(_gpf, channels, 39);
        _msXr = NewCube(_gpf, 2, 576); _msThr = NewCube(_gpf, 2, 39);
        _pe = new double[_gpf][];
        _gc = new Mp3EncGranule[_gpf][];
        for (int g = 0; g < _gpf; g++)
        {
            _pe[g] = new double[channels];
            _gc[g] = new Mp3EncGranule[channels];
            for (int c = 0; c < channels; c++) _gc[g][c] = new Mp3EncGranule();
        }
        _types = new int[_gpf];
        _coder = new Mp3EncCoder(_mpeg1);
        _long = new Mp3EncLayout(false, _bandIdx, _rate);
        _short = new Mp3EncLayout(true, _bandIdx, _rate);
        _main = new Mp3EncBitWriter(8192);

        int maxFrame = FrameBytes(_vbr ? _vbrMax : _cbrIndex) + 1;
        int minCap = FrameBytes(lowest) - HeaderBytes - _sideBytes;
        int slotCount = (_maxRes + minCap - 1) / minCap + 10;
        _slots = new Slot[slotCount];
        for (int i = 0; i < slotCount; i++) _slots[i] = new Slot(maxFrame);

        // The Info frame uses this encoder's own rate if it fits, else the smallest rate that holds the tag.
        int need = HeaderBytes + _sideBytes + 120 + 36;
        _infoBitrateIndex = _vbr ? 0 : _cbrIndex;
        while (FrameBytes(_infoBitrateIndex) < need) _infoBitrateIndex++;
        InfoFrameBytes = FrameBytes(_infoBitrateIndex);

        _arrived = 0;
        _musicCrc = 0;
    }

    private static float[][][] NewCube(int a, int b, int c)
    {
        var r = new float[a][][];
        for (int i = 0; i < a; i++)
        {
            r[i] = new float[b][];
            for (int j = 0; j < b; j++) r[i][j] = new float[c];
        }
        return r;
    }

    private static int AutoBandwidth(int bitsPerChannel)
    {
        // Kilobits per channel to cut-off, interpolated; chosen for the low-pass to sit where a band-limited signal costs the
        // fewest bits without audible loss for the material these rates are used for.
        ReadOnlySpan<int> kbps = [8, 16, 24, 32, 48, 64, 96, 128, 160, 256];
        ReadOnlySpan<int> hz = [3000, 5000, 7500, 10000, 14000, 16000, 19000, 20000, 20500, 22000];
        double k = bitsPerChannel / 1000.0;
        if (k <= kbps[0]) return hz[0];
        for (int i = 1; i < kbps.Length; i++)
            if (k <= kbps[i]) return (int)(hz[i - 1] + (hz[i] - hz[i - 1]) * (k - kbps[i - 1]) / (kbps[i] - kbps[i - 1]));
        return hz[^1];
    }

    private int FrameBytes(int rateIndex) => (_mpeg1 ? 144 : 72) * _rates[rateIndex] / _rate;

    /// <summary>Sampling rate in Hz.</summary>
    public int SampleRate => _rate;

    /// <summary>Channel count (1 or 2).</summary>
    public int Channels => _channels;

    /// <summary>Samples per channel in every frame: 1152 (MPEG-1) or 576 (MPEG-2).</summary>
    public int FrameLength => _gpf * Granule;

    /// <summary>The low-pass frequency in Hz in effect.</summary>
    public int Bandwidth { get; }

    /// <summary>
    /// Samples at the start of the decoded stream that precede the first input sample, not counting the decoder's own
    /// <see cref="DecoderDelay"/>: the value the Info frame records and gapless decoders skip (together with <see cref="DecoderDelay"/>).
    /// </summary>
    public const int EncoderDelay = 528;

    /// <summary>Largest frame this encoder emits, in bytes.</summary>
    public int MaxFrameBytes => _slots[0].Buf.Length;

    /// <summary>Size in bytes of the Info/Xing frame <see cref="CreateInfoFrame"/> returns.</summary>
    public int InfoFrameBytes { get; }

    /// <summary>Input frames (samples per channel) accepted so far.</summary>
    public long FramesWritten => _inputFrames;

    /// <summary>Frames produced so far (ready or still waiting for the reservoir), the Info frame not counted.</summary>
    public long FramesProduced => _framesProduced;

    /// <summary>Zero samples per channel appended after the last input sample in the final frame, counted as in the Info frame (decoded length minus <see cref="EncoderDelay"/> minus the input length); valid after <see cref="Finish"/>.</summary>
    public int EndPaddingFrames => _endPadding;

    /// <summary>
    /// Encodes interleaved <see cref="float"/> frames in [-1, 1] (full scale is 1.0; larger values are clipped, NaN counts as 0).
    /// Takes input only until the current granule of 576 frames is complete.
    /// </summary>
    /// <param name="samples">Interleaved samples; the length must be a multiple of the channel count.</param>
    /// <returns>Frames (samples per channel) consumed.</returns>
    /// <exception cref="ArgumentException">The length is not a multiple of the channel count.</exception>
    /// <exception cref="InvalidOperationException">The encoder is finished, or finished frames were not collected with <see cref="TryReadFrame"/>.</exception>
    public int Write(ReadOnlySpan<float> samples)
    {
        if (_finished) throw new InvalidOperationException("The encoder is finished.");
        if (samples.Length % _channels != 0) throw new ArgumentException("The sample count must be a multiple of the channel count.", nameof(samples));
        if (_count > _slots.Length - 4) throw new InvalidOperationException("Collect the finished frames with TryReadFrame before writing more.");
        int frames = samples.Length / _channels;
        int take = Math.Min(Granule - _fill, frames);
        for (int c = 0; c < _channels; c++)
        {
            var dst = _pcm[c].AsSpan(_fill, take);
            for (int i = 0; i < take; i++)
            {
                float v = samples[i * _channels + c];
                dst[i] = float.IsNaN(v) ? 0f : v > 1f ? 1f : v < -1f ? -1f : v;
            }
        }
        _fill += take;
        _inputFrames += take;
        if (_fill == Granule) Analyze();
        return take;
    }

    /// <summary>Takes the oldest finished frame.</summary>
    /// <param name="frame">The frame; its data stays valid until the next <see cref="Write"/> or <see cref="Finish"/>.</param>
    /// <returns>False when none is waiting.</returns>
    public bool TryReadFrame(out Mp3Packet frame)
    {
        frame = default;
        if (_count == 0 || !_slots[_head].Complete) return false;
        var s = _slots[_head];
        if (_framesReleased >= _sizes.Length) Array.Resize(ref _sizes, _sizes.Length * 2);
        _sizes[_framesReleased] = s.Length;
        _bytesProduced += s.Length;
        _musicCrc = Crc16(_musicCrc, s.Buf.AsSpan(0, s.Length));
        frame = new Mp3Packet(s.Buf.AsMemory(0, s.Length), _framesReleased, FrameLength);
        _framesReleased++;
        _head = (_head + 1) % _slots.Length;
        _count--;
        return true;
    }

    /// <summary>
    /// Ends the stream: pads the last granule with silence and flushes the frames that cover it. Collect them with
    /// <see cref="TryReadFrame"/>. Does nothing when called again. With no input written there are no frames.
    /// </summary>
    public void Finish()
    {
        if (_finished) return;
        if (_inputFrames == 0) { _finished = true; return; }
        long spf = FrameLength;
        long total = EncoderDelay + DecoderDelay + _inputFrames;
        long frames = (total + spf - 1) / spf;
        _endPadding = (int)(frames * spf - EncoderDelay - _inputFrames);
        // The held tail of a frame whose data was already queued must not be released early: zero-fill instead.
        if (_fill > 0)
        {
            for (int c = 0; c < _channels; c++) _pcm[c].AsSpan(_fill).Clear();
            _fill = Granule;
            Analyze();
        }
        while (_framesProduced < frames)
        {
            for (int c = 0; c < _channels; c++) _pcm[c].AsSpan().Clear();
            _fill = Granule;
            Analyze();
        }
        _finished = true;
        // Whatever the reservoir left unfilled in the last frames is padding.
        for (int i = 0; i < _count; i++)
        {
            var s = _slots[(_head + i) % _slots.Length];
            if (!s.Complete)
            {
                s.Buf.AsSpan(s.DataStart + s.Filled, s.Cap - s.Filled).Clear();
                _unfilled -= s.Cap - s.Filled;
                s.Filled = s.Cap;
            }
        }
    }

    // ------------------------------------------------------------------------------------------ analysis

    private void Analyze()
    {
        _fill = 0;
        int idx = _a2;
        _a2 = _a1; _a1 = _a0; _a0 = idx;
        for (int c = 0; c < _channels; c++) _fb[c].Analyze(_pcm[c], _sb[c][_a0]);
        _arrived++;

        // High-band slot energies of the new granule, and the attack flag of the block it completes.
        Array.Copy(_e0, _e1, 18);
        for (int t = 0; t < 18; t++)
        {
            float e = 0;
            for (int c = 0; c < _channels; c++)
            {
                var row = _sb[c][_a0].AsSpan(t * 32 + _hbSubband, 32 - _hbSubband);
                foreach (float v in row) e += v * v;
            }
            _e0[t] = e;
        }
        _sCur = _sNext;
        _sNext = _shortBlocks && DetectAttack();
        // The block that ends at the previous granule needs this granule only to know whether a short block follows.
        if (_arrived >= 2) CodeBlock();
    }

    private bool DetectAttack()
    {
        var e = _e36;
        _e1.CopyTo(e, 0);
        _e0.CopyTo(e, 18);
        for (int p = 12; p < 36; p++)
        {
            float v = e[p];
            if (v < 1e-4f) continue;
            float avg = 0;
            int from = p - 8;
            for (int i = from; i < p; i++) avg += e[i];
            avg /= 8f;
            if (v > 10f * avg + 1e-9f) return true;
        }
        return false;
    }
}
