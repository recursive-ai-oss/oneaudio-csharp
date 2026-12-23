namespace OneAudio.Aac;

/// <summary>
/// Decodes AAC-LC raw_data_blocks (ISO/IEC 14496-3 subpart 4, with 3GPP TS 26.410 as the reference for the behaviour of
/// each tool) to float PCM at the core rate. One instance holds the state of one stream (overlap buffers, previous window
/// shape) and allocates nothing after construction. Not thread-safe.
/// </summary>
internal sealed partial class AacFrameDecoder
{
    internal const int FrameSize = 1024;
    internal const int ShortSize = 128;
    internal const int OnlyLong = 0, LongStart = 1, EightShort = 2, LongStop = 3;
    private const int ZeroBook = 0, EscBook = 11, ReservedBook = 12, NoiseBook = 13, IntensityBook2 = 14, IntensityBook = 15;

    private static readonly float[] Pow43 = BuildPow43();
    private static readonly float[] QuarterSteps = [1f, 1.18920711500272f, 1.4142135623731f, 1.68179283050743f];

    private readonly int _channels;
    private readonly int[]? _frontTags;
    private readonly bool[]? _frontIsCpe;
    private readonly bool[] _filled;
    private readonly short[] _longBands;
    private readonly short[] _shortBands;
    private readonly int _longBandCount;
    private readonly int _shortBandCount;
    private readonly int _tnsMaxLong;
    private readonly AacChannelState[] _ch;
    private readonly AacImdct _imdctLong = new(FrameSize);
    private readonly AacImdct _imdctShort = new(ShortSize);
    private readonly float[] _imdctOut = new float[2 * FrameSize];
    private readonly float[] _windowed = new float[2 * FrameSize];
    private readonly byte[] _msUsed = new byte[AacChannelState.MaxBands];
    private readonly bool[] _correlated = new bool[AacChannelState.MaxBands];
    private readonly uint[] _noiseSeed = new uint[AacChannelState.MaxBands * 8];
    private uint _noiseState;
    private bool _parseOnly;
    private bool _ranOut;

    /// <summary>True once any frame carried an SBR fill extension (HE-AAC data riding on the core stream), which is skipped.</summary>
    internal bool SbrDataSeen { get; private set; }

    /// <summary>The SBR payload of the access unit last parsed: the bits after the extension type of a fill element, byte aligned.</summary>
    internal readonly byte[] SbrPayload = new byte[272];

    /// <summary>Length of <see cref="SbrPayload"/> in bits, valid when <see cref="SbrPresent"/>.</summary>
    internal int SbrBits { get; private set; }

    /// <summary>True when the last parsed unit had an SBR fill element.</summary>
    internal bool SbrPresent { get; private set; }

    /// <summary>True when the SBR payload starts with a CRC (extension type 0xE).</summary>
    internal bool SbrCrc { get; private set; }

    /// <summary>True when the SBR payload followed a channel pair element, false after a single channel element.</summary>
    internal bool SbrPair { get; private set; }

    internal const string DualMonoMessage = "HE-AAC with two single channel elements that each carry SBR data (dual mono) is not supported.";

    private bool _lastPair;
    private int _elements;   // channel elements read so far in the unit being parsed

    /// <summary>
    /// True when the last parsed unit carried SBR data after a single channel element of a two-channel core: two mono elements
    /// each with their own SBR data ("dual mono"), which SBR decoding here does not cover.
    /// </summary>
    internal bool SbrDualMono { get; private set; }

    /// <summary>Tools seen in the frames decoded so far.</summary>
    internal AacTools Tools { get; private set; }

    /// <param name="config">The stream configuration.</param>
    /// <param name="channels">Core channels when the access units are known to differ from what the config implies; 0 takes them from the config.</param>
    internal AacFrameDecoder(AacAudioConfig config, int channels = 0)
    {
        _channels = channels > 0 ? channels : config.CoreChannels;
        _frontTags = config.FrontTags;
        _frontIsCpe = config.FrontIsCpe;
        _filled = new bool[_channels];
        switch (AacAudioConfig.RateIndexToSupportedTable(config.SampleRateIndex))
        {
            case 0: case 1: // 48000, 44100
                _longBands = AacTables.SfbLong48.ToArray(); _shortBands = AacTables.SfbShort48.ToArray(); _tnsMaxLong = config.SampleRateIndex == 3 ? 40 : 42; break;
            case 2:
                _longBands = AacTables.SfbLong32.ToArray(); _shortBands = AacTables.SfbShort48.ToArray(); _tnsMaxLong = 51; break;
            case 3: case 4:
                _longBands = AacTables.SfbLong24.ToArray(); _shortBands = AacTables.SfbShort24.ToArray(); _tnsMaxLong = 46; break;
            case 5: case 6: case 7:
                _longBands = AacTables.SfbLong16.ToArray(); _shortBands = AacTables.SfbShort16.ToArray(); _tnsMaxLong = 42; break;
            case 8:
                _longBands = AacTables.SfbLong8.ToArray(); _shortBands = AacTables.SfbShort8.ToArray(); _tnsMaxLong = 39; break;
            default:
                throw new UnsupportedAudioFormatException($"AAC at {config.SampleRate} Hz is not supported.");
        }
        _longBandCount = _longBands.Length - 1;
        _shortBandCount = _shortBands.Length - 1;
        _ch = new AacChannelState[_channels];
        for (int i = 0; i < _channels; i++) _ch[i] = new AacChannelState();
        _ = AacHuffman.Books; // build the codebooks now, not on the first frame
    }

    internal int Channels => _channels;

    /// <summary>Forgets all history (overlap, previous window shape, concealment state), as at the start of a stream.</summary>
    internal void Reset()
    {
        foreach (var c in _ch)
        {
            Array.Clear(c.Overlap);
            c.PrevShape = 0;
            c.LastSequence = OnlyLong;
            c.LastSpecUsable = false;
            c.ConcealRun = 0;
        }
    }

    // --- one access unit ---------------------------------------------------------------------------------------------

    // The generator is linear, so seeds a fixed step apart would give neighbouring frames related noise, which the overlap-add
    // turns into a level error. The frame number is mixed first (the finaliser of MurmurHash3).
    private static uint NoiseSeed(long frameIndex)
    {
        uint x = (uint)frameIndex + 0x9E3779B9u;
        x = (x ^ (x >> 16)) * 0x85EBCA6Bu;
        x = (x ^ (x >> 13)) * 0xC2B2AE35u;
        return x ^ (x >> 16);
    }

    /// <summary>
    /// Decodes one access unit into interleaved PCM (1024 frames of <see cref="Channels"/> samples).
    /// <paramref name="frameIndex"/> seeds the noise generator so that decoding from a seek lands on the same noise as a linear decode.
    /// </summary>
    /// <exception cref="AudioFormatException">The unit is malformed.</exception>
    /// <exception cref="UnsupportedAudioFormatException">The unit uses a coupling channel, LFE, program config or gain control element.</exception>
    internal void Decode(ReadOnlySpan<byte> unit, Span<float> pcm, long frameIndex)
    {
        _noiseState = NoiseSeed(frameIndex);
        var br = new AacBitReader(unit);
        if (!ParseUnit(ref br)) throw TakeError();
        for (int c = 0; c < _channels; c++)
        {
            Synthesize(_ch[c]);
            var t = _ch[c].Time;
            for (int i = 0; i < FrameSize; i++) pcm[i * _channels + c] = t[i];
        }
    }

    /// <summary>
    /// Parses one access unit up to and including its end element, without dequantizing or transforming, and reports how many bytes
    /// it occupies (the end element is followed by padding to a byte boundary, 14496-3 4.4.2.1). The instance must not also be used
    /// to decode: parsing overwrites the per-channel spectra.
    /// </summary>
    /// <param name="data">Bytes that start at the unit; may be longer than the unit.</param>
    /// <param name="length">The unit's byte length when the result is <see cref="AacProbeResult.Frame"/>.</param>
    internal AacProbeResult Probe(ReadOnlySpan<byte> data, out int length)
    {
        length = 0;
        var br = new AacBitReader(data);
        _parseOnly = true;
        _ranOut = false;
        bool ok = ParseUnit(ref br);
        _parseOnly = false;
        // Bad data is reported through return values, not exceptions, so probing garbage allocates nothing. Running off the end of
        // the data means the unit may simply be cut short; a bad field before the end means these bytes are not a unit of this stream.
        if (!ok || br.Overrun) return br.Overrun || _ranOut ? AacProbeResult.Incomplete : AacProbeResult.NotAac;
        length = (br.Position + 7) >> 3;
        return AacProbeResult.Frame;
    }

    // Parse failures are recorded here rather than thrown from the middle of the syntax, so the probe can run them without
    // allocating; Decode turns the record into the same exception as before.
    private string? _failMessage;
    private bool _failUnsupported;

    private bool Fail(string message)
    {
        _failMessage = message;
        _failUnsupported = false;
        return false;
    }

    private bool FailUnsupported(string message)
    {
        _failMessage = message;
        _failUnsupported = true;
        return false;
    }

    private Exception TakeError() =>
        _failUnsupported ? new UnsupportedAudioFormatException(_failMessage!) : new AudioFormatException(_failMessage ?? "An AAC access unit is malformed.");

    private bool Truncated(in AacBitReader br)
    {
        if (!br.Overrun) return false;
        Fail("An AAC access unit is truncated.");
        return true;
    }

    // Reads the elements of one access unit into the channel states, up to the end element. False records the reason in the fail fields.
    private bool ParseUnit(ref AacBitReader br)
    {
        int done = 0;
        bool end = false;
        Array.Clear(_filled);
        SbrPresent = false;
        SbrDualMono = false;
        _elements = 0;
        while (!end)
        {
            if (br.BitsLeft < 3)
            {
                _ranOut = true;
                return Fail("An AAC access unit ends before its end element.");
            }
            int id = (int)br.Read(3);
            switch (id)
            {
                case 0: // SCE
                {
                    int slot = Slot((int)br.Read(4), false, done, 1);
                    if (slot < 0) return false;
                    if (!ReadChannelStream(ref br, _ch[slot], commonWindow: false)) return false;
                    if (Truncated(in br)) return false;
                    if (!_parseOnly)
                    {
                        ApplyPns(_ch[slot], null, 0);
                        ApplyTns(_ch[slot]);
                    }
                    done += 1;
                    _elements++;
                    _lastPair = false;
                    break;
                }
                case 1: // CPE
                {
                    int slot = Slot((int)br.Read(4), true, done, 2);
                    if (slot < 0) return false;
                    if (!ReadPair(ref br, _ch[slot], _ch[slot + 1])) return false;
                    done += 2;
                    _elements++;
                    _lastPair = true;
                    break;
                }
                case 2:
                    return FailUnsupported("AAC coupling channel elements are not supported.");
                case 3:
                    return FailUnsupported("AAC LFE elements are not supported.");
                case 4: // DSE
                    SkipDataStream(ref br);
                    break;
                case 5: // in-band program config element: tolerated when it describes at most front elements, as the config did
                    SkipProgramConfig(ref br);
                    break;
                case 6: // FIL
                    SkipFill(ref br);
                    break;
                default: // 7 = END
                    end = true;
                    break;
            }
            if (Truncated(in br)) return false;
        }
        if (done != _channels) return Fail("An AAC access unit has fewer channels than the stream configuration.");
        return true;
    }

    private void Note(AacChannelState c)
    {
        if (c.PulsePresent) Tools |= AacTools.Pulse;
        if (c.TnsPresent) Tools |= AacTools.Tns;
        if (c.WindowShape == 1) Tools |= AacTools.KbdWindow;
        if (c.IsShort) { Tools |= AacTools.ShortBlocks; if (c.NumGroups < 8) Tools |= AacTools.WindowGrouping; }
        for (int g = 0; g < c.NumGroups; g++)
            for (int b = 0; b < c.MaxSfb; b++)
                switch (c.Codebook[g * 16 + b])
                {
                    case NoiseBook: Tools |= AacTools.Pns; break;
                    case IntensityBook: case IntensityBook2: Tools |= AacTools.Intensity; break;
                }
    }

    // Finds the output channel of an element: by its instance tag when the config listed the front elements, otherwise in order.
    // Returns -1 (after recording the reason) when the element does not fit.
    private int Slot(int tag, bool pair, int done, int width)
    {
        int slot = done;
        if (_frontTags is { } tags)
        {
            slot = -1;
            int at = 0;
            for (int i = 0; i < tags.Length; i++)
            {
                int w = _frontIsCpe![i] ? 2 : 1;
                if (tags[i] == tag && _frontIsCpe[i] == pair) { slot = at; break; }
                at += w;
            }
            if (slot < 0) { Fail("An AAC element has an instance tag that the program config element does not list."); return -1; }
        }
        if (slot + width > _channels) { Fail("An AAC access unit has more channels than the stream configuration."); return -1; }
        for (int i = 0; i < width; i++)
        {
            if (_filled[slot + i]) { Fail("An AAC access unit has two elements for the same channel."); return -1; }
            _filled[slot + i] = true;
        }
        return slot;
    }

    private static void SkipProgramConfig(ref AacBitReader br)
    {
        br.Skip(4 + 2 + 4);
        int front = (int)br.Read(4), side = (int)br.Read(4), back = (int)br.Read(4), lfe = (int)br.Read(2), assoc = (int)br.Read(3), cc = (int)br.Read(4);
        if (br.ReadBit()) br.Skip(4);
        if (br.ReadBit()) br.Skip(4);
        if (br.ReadBit()) br.Skip(3);
        br.Skip(front * 5 + side * 5 + back * 5 + lfe * 4 + assoc * 4 + cc * 5);
        br.ByteAlign();
        br.Skip((int)br.Read(8) * 8);
    }

    // 14496-3 4.4.2.6 data_stream_element
    private static void SkipDataStream(ref AacBitReader br)
    {
        br.Skip(4);
        bool align = br.ReadBit();
        int count = (int)br.Read(8);
        if (count == 255) count += (int)br.Read(8);
        if (align) br.ByteAlign();
        br.Skip(count * 8);
    }

    // 14496-3 4.4.2.7 fill_element; an extension_type of 0xD / 0xE is SBR data (4.5.2.8): it is kept for the SBR decoder.
    private void SkipFill(ref AacBitReader br)
    {
        int count = (int)br.Read(4);
        if (count == 15) count += (int)br.Read(8) - 1;
        if (count > 0 && br.BitsLeft >= count * 8)
        {
            uint ext = br.Peek(4);
            if (ext is 0xD or 0xE)
            {
                SbrDataSeen = true;
                Tools |= AacTools.SbrFill;
                br.Skip(4);
                int bits = count * 8 - 4;
                int bytes = (bits + 7) >> 3;
                for (int i = 0; i < bytes; i++)
                {
                    int take = Math.Min(8, bits - i * 8);
                    SbrPayload[i] = (byte)(br.Read(take) << (8 - take));
                }
                SbrBits = bits;
                SbrCrc = ext == 0xE;
                SbrPair = _lastPair;
                // 14496-3 4.5.2.8 allows sbr_single_channel_element data per SCE; two of them make a stereo output that
                // is not the pair syntax the SBR decoder implements.
                if (_channels == 2 && _elements > 0 && !_lastPair) SbrDualMono = true;
                SbrPresent = true;
                return;
            }
        }
        br.Skip(count * 8);
    }

    // --- channel elements --------------------------------------------------------------------------------------------

    private bool ReadPair(ref AacBitReader br, AacChannelState l, AacChannelState r)
    {
        bool common = br.ReadBit();
        Array.Clear(_msUsed);
        Array.Clear(_correlated);
        bool msPresent = false;
        if (common)
        {
            if (!ReadIcsInfo(ref br, l)) return false;
            r.CopyIcsFrom(l);
            int mask = (int)br.Read(2);
            if (mask == 3) return Fail("An AAC channel pair has a reserved ms_mask_present value.");
            if (mask == 1)
            {
                for (int g = 0; g < l.NumGroups; g++)
                    for (int b = 0; b < l.MaxSfb; b++)
                        _msUsed[g * 16 + b] = br.ReadBit() ? (byte)1 : (byte)0;
                msPresent = true;
            }
            else if (mask == 2)
            {
                for (int g = 0; g < l.NumGroups; g++)
                    for (int b = 0; b < l.MaxSfb; b++)
                        _msUsed[g * 16 + b] = 1;
                msPresent = true;
            }
        }
        if (!ReadChannelStream(ref br, l, common) || Truncated(in br)) return false;
        if (!ReadChannelStream(ref br, r, common) || Truncated(in br)) return false;

        if (_parseOnly) return true;
        if (common && msPresent)
        {
            // 14496-3 4.6.13: a band that is noise in both channels with ms_used set shares one noise vector and is not
            // mid/side transformed.
            for (int g = 0; g < l.NumGroups; g++)
                for (int b = 0; b < l.MaxSfb; b++)
                {
                    int i = g * 16 + b;
                    if (_msUsed[i] != 0)
                    {
                        _correlated[i] = true;
                        if (l.Codebook[i] == NoiseBook && r.Codebook[i] == NoiseBook) _msUsed[i] = 0;
                    }
                }
            for (int i = 0; i < _msUsed.Length; i++) if (_msUsed[i] != 0) { Tools |= AacTools.MidSide; break; }
            ApplyMidSide(l, r);
        }
        ApplyIntensity(l, r, common);
        ApplyPns(l, _correlated, 0);
        ApplyPns(r, _correlated, 1);
        ApplyTns(l);
        ApplyTns(r);
        return true;
    }

    // 14496-3 4.4.2.1 individual_channel_stream
    private bool ReadChannelStream(ref AacBitReader br, AacChannelState c, bool commonWindow)
    {
        int globalGain = (int)br.Read(8);
        if (!commonWindow && !ReadIcsInfo(ref br, c)) return false;
        if (!ReadSectionData(ref br, c)) return false;
        if (!ReadScaleFactors(ref br, c, globalGain)) return false;
        c.PulsePresent = br.ReadBit();
        if (c.PulsePresent)
        {
            if (c.IsShort) return Fail("An AAC short-block channel carries pulse data.");
            c.PulseCount = (int)br.Read(2) + 1;
            c.PulseStartBand = (int)br.Read(6);
            for (int i = 0; i < c.PulseCount; i++)
            {
                c.PulseOffset[i] = (int)br.Read(5);
                c.PulseAmp[i] = (int)br.Read(4);
            }
        }
        c.TnsPresent = br.ReadBit();
        if (c.TnsPresent) ReadTns(ref br, c);
        if (br.ReadBit()) return FailUnsupported("AAC gain control (SSR) data is not supported.");
        if (Truncated(in br)) return false;
        if (!ReadSpectralData(ref br, c)) return false;
        if (_parseOnly) return true;
        Dequantize(c);
        Note(c);
        return true;
    }

    // 14496-3 4.4.2.1 ics_info
    private bool ReadIcsInfo(ref AacBitReader br, AacChannelState c)
    {
        br.Skip(1); // ics_reserved_bit
        c.WindowSequence = (int)br.Read(2);
        c.WindowShape = (int)br.Read(1);
        if (c.WindowSequence != EightShort)
        {
            c.TotalSfb = _longBandCount;
            c.MaxSfb = (int)br.Read(6);
            if (br.ReadBit()) return Fail("An AAC-LC channel carries prediction data (predictor_data_present).");
            c.NumGroups = 1;
            c.GroupLength[0] = 1;
        }
        else
        {
            c.TotalSfb = _shortBandCount;
            c.MaxSfb = (int)br.Read(4);
            int grouping = (int)br.Read(7);
            c.NumGroups = 1;
            c.GroupLength[0] = 1;
            for (int i = 0; i < 7; i++)
            {
                if ((grouping & (1 << (6 - i))) != 0) c.GroupLength[c.NumGroups - 1]++;
                else c.GroupLength[c.NumGroups++] = 1;
            }
        }
        if (c.MaxSfb > c.TotalSfb) return Fail("An AAC channel has max_sfb beyond the scalefactor bands of its sampling rate.");
        return true;
    }

    // 14496-3 4.4.2.1 section_data
    private bool ReadSectionData(ref AacBitReader br, AacChannelState c)
    {
        int lenBits = c.IsShort ? 3 : 5;
        int escape = (1 << lenBits) - 1;
        Array.Clear(c.Codebook);
        for (int g = 0; g < c.NumGroups; g++)
        {
            int band = 0;
            while (band < c.MaxSfb)
            {
                int cb = (int)br.Read(4);
                int len = 0;
                int incr = (int)br.Read(lenBits);
                while (incr == escape)
                {
                    len += escape;
                    if (Truncated(in br)) return false;
                    incr = (int)br.Read(lenBits);
                }
                len += incr;
                if (cb == ReservedBook) return Fail("An AAC section uses the reserved codebook 12.");
                if (len == 0 || band + len > c.MaxSfb) return Fail("An AAC section runs past max_sfb.");
                for (int i = 0; i < len; i++) c.Codebook[g * 16 + band + i] = (byte)cb;
                band += len;
            }
        }
        return true;
    }

    // 14496-3 4.4.2.5 scale_factor_data and 4.6.2.3 decoding of scalefactors
    private bool ReadScaleFactors(ref AacBitReader br, AacChannelState c, int globalGain)
    {
        var huff = AacHuffman.Books[12]!;
        int factor = globalGain;
        int position = 0;
        int noise = 0;
        bool noiseStarted = false;
        Array.Clear(c.Scale);
        for (int g = 0; g < c.NumGroups; g++)
        {
            for (int b = 0; b < c.MaxSfb; b++)
            {
                int i = g * 16 + b;
                switch (c.Codebook[i])
                {
                    case ZeroBook:
                        break;
                    case NoiseBook:
                        if (!noiseStarted)
                        {
                            // 4.6.13.2: the first noise energy is a 9-bit value relative to global_gain - 90.
                            noise = globalGain - 90 + (int)br.Read(9) - 256;
                            noiseStarted = true;
                        }
                        else
                        {
                            noise += huff.Decode(ref br) - 60;
                        }
                        c.Scale[i] = (short)noise;
                        break;
                    case IntensityBook:
                    case IntensityBook2:
                        position += huff.Decode(ref br) - 60;
                        if (position is < -1000 or > 1000) return Fail("An AAC intensity position is out of range.");
                        c.Scale[i] = (short)position;
                        break;
                    default:
                        factor += huff.Decode(ref br) - 60;
                        if (factor is < 0 or > 255) return Fail("An AAC scalefactor is out of range.");
                        c.Scale[i] = (short)factor;
                        break;
                }
            }
            if (Truncated(in br)) return false;
        }
        return true;
    }

    // 14496-3 4.4.2.2 / 4.6.9 tns_data
    private static void ReadTns(ref AacBitReader br, AacChannelState c)
    {
        bool isShort = c.IsShort;
        int windows = c.NumWindows;
        for (int w = 0; w < windows; w++)
        {
            int filters = (int)br.Read(isShort ? 1 : 2);
            c.TnsFilterCount[w] = filters;
            if (filters == 0) continue;
            int coefRes = (int)br.Read(1);
            int next = c.TotalSfb;
            for (int f = 0; f < filters; f++)
            {
                int slot = w * 3 + f;
                int length = (int)br.Read(isShort ? 4 : 6);
                int order = (int)br.Read(isShort ? 3 : 5);
                c.TnsStop[slot] = next;
                c.TnsStart[slot] = Math.Max(0, next - length);
                next = c.TnsStart[slot];
                c.TnsOrder[slot] = order;
                c.TnsDirection[slot] = 1;
                if (order == 0) continue;
                c.TnsDirection[slot] = br.ReadBit() ? -1 : 1;
                int compress = (int)br.Read(1);
                int bits = coefRes + 3;
                int stored = bits - compress;
                // 4.6.9.2: the index q is a signed stored-width value; q >= 0 maps with the half step above, q < 0 with the half step below.
                double posScale = (Math.PI / 2) / ((1 << (bits - 1)) - 0.5);
                double negScale = (Math.PI / 2) / ((1 << (bits - 1)) + 0.5);
                for (int i = 0; i < order; i++)
                {
                    int q = (int)br.Read(stored);
                    if ((q & (1 << (stored - 1))) != 0) q -= 1 << stored;
                    c.TnsCoef[slot * 32 + i] = (float)Math.Sin(q * (q >= 0 ? posScale : negScale));
                }
            }
        }
    }

    private static float[] BuildPow43()
    {
        var t = new float[8192 + 32];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(i, 4.0 / 3.0);
        return t;
    }

    private static float PowQuarter(int e) => MathF.ScaleB(QuarterSteps[e & 3], e >> 2);
}
