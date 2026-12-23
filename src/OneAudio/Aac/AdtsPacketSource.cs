using System.Buffers.Binary;
using OneAudio.Mp3;
using OneAudio.Mp4;

namespace OneAudio.Aac;

/// <summary>
/// Raw AAC streams in ADTS framing (ISO/IEC 14496-3 1.A.2, ISO/IEC 13818-7 6.2): files such as <c>.aac</c>, and HTTP radio
/// captures. Each frame is one packet, delivered without its ADTS header, and the container synthesises the two-byte
/// AudioSpecificConfig from the header fields so the codec sees the same inputs as for AAC in MP4.
/// </summary>
/// <remarks>
/// <para>ID3v2, ID3v1 and APE tags are passed over wherever they stand between frames. The first frame fixes the profile, sampling
/// rate and channel configuration; a later frame that changes any of them ends the stream (as a format change ends a chained
/// Ogg stream). A frame with several raw data blocks gives one packet per block. Channel configuration 0 (a layout carried in the
/// stream itself) is rejected with <see cref="UnsupportedAudioFormatException"/>.</para>
/// <para>Bytes that are neither a frame nor a tag are damage: reading goes on at the next frame, and each frame that was probably
/// lost is delivered as an empty packet, so that what follows keeps its place. <see cref="AacDecoder"/> reports damage as an
/// <see cref="AudioFormatException"/> unless <see cref="AacDecoder.ConcealErrors"/> is set. Up to 8192 such bytes at the end of the
/// stream (a cut-off frame or an unknown tag) are ignored. On a seekable stream the file is scanned once at open, jumping from
/// header to header, which gives <see cref="LengthFrames"/> and a sparse index for seeking; a forward-only stream reports -1 and
/// cannot seek.</para>
/// <para>Frames are 1024 samples at <see cref="SampleRate"/> (the core rate: implicit SBR is not visible to the container).
/// <see cref="PacketView.Timestamp"/> counts those samples.</para>
/// </remarks>
public sealed class AdtsPacketSource : IPacketSource
{
    private const int FrameSamples = 1024;
    private const int IndexStride = 64;
    private const int TailBytes = 8192;

    private readonly Stream _stream;
    private readonly AudioLimits _limits;
    private bool _leaveOpen;
    private bool _disposed;
    private readonly bool _seekable;
    private readonly long _firstFrame;
    private readonly List<(long Offset, long Unit, long Lost)> _index = [];
    private readonly byte[] _config = new byte[2];
    private readonly int _key;
    private readonly byte[] _buffer = new byte[32 * 1024]; // holds a frame (aac_frame_length has 13 bits) and the header after it
    private int _start, _end;
    private long _bufferOffset;
    private bool _eof;

    private long _frames = -1;
    private long _next;                 // number of the next access unit
    private bool _ended;
    private long _lost;                 // empty packets to deliver before the current frame
    private AdtsHeader _frame;          // the current frame, which starts at _start while blocks of it remain
    private int _block, _blocks;        // next block of the current frame, and how many it has
    private int _blockAt;               // where that block starts, from the start of the frame
    private int _previousLength;
    private bool _damaged;              // damage was passed since the last packet
    private AacFrameProbe? _probe;

    /// <summary>Whether damage came right before what <see cref="TryReadPacket"/> last returned (a packet or the end).</summary>
    internal bool LastReadFollowedDamage { get; private set; }

    private AdtsPacketSource(Stream stream, AudioLimits limits, bool leaveOpen, CancellationToken ct)
    {
        _stream = stream;
        _limits = limits;
        _leaveOpen = leaveOpen;
        _seekable = stream.CanSeek;
        _bufferOffset = _seekable ? stream.Position : 0;

        while (TrySkipTag()) ct.ThrowIfCancellationRequested();
        _firstFrame = Position;
        if (Ensure(7) < 7) throw new AudioFormatException("The stream is too short to hold an ADTS header.");
        if (!AdtsHeader.TryParse(_buffer.AsSpan(_start, 7), out var first))
            throw new AudioFormatException("Expected an ADTS frame header and found something else.");
        if (first.ChannelConfig == 0) throw new UnsupportedAudioFormatException("ADTS streams that carry their channel layout in-band (channel configuration 0) are not supported.");
        SampleRate = first.SampleRate;
        Channels = first.ChannelConfig == 7 ? 8 : first.ChannelConfig;
        limits.CheckSampleRate(SampleRate);
        limits.CheckChannels(Channels);
        // AudioSpecificConfig: audioObjectType(5) samplingFrequencyIndex(4) channelConfiguration(4) GASpecificConfig(3 zero bits).
        int aot = first.Profile + 1;
        int bits = (aot << 11) | (first.RateIndex << 7) | (first.ChannelConfig << 3);
        _config[0] = (byte)(bits >> 8);
        _config[1] = (byte)bits;
        AudioObjectType = aot;
        _key = first.Key;

        if (_seekable)
        {
            Scan(ct);
            Restart(_firstFrame);
        }
    }

    /// <summary>
    /// Opens a raw ADTS stream.
    /// </summary>
    /// <param name="stream">The stream, positioned at the start (an ID3v2 tag may come first).</param>
    /// <param name="limits">Limits for untrusted input; <see cref="AudioLimits.Default"/> when null.</param>
    /// <param name="leaveOpen">Keep the stream open when the source is disposed.</param>
    /// <param name="cancellationToken">Observed while scanning a seekable file.</param>
    /// <returns>A source positioned at the first frame.</returns>
    /// <exception cref="AudioFormatException">No valid ADTS header where one is expected.</exception>
    /// <exception cref="UnsupportedAudioFormatException">A feature of ADTS this library does not read.</exception>
    public static AdtsPacketSource Open(Stream stream, AudioLimits? limits = null, bool leaveOpen = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable.", nameof(stream));
        AdtsPacketSource? src = null;
        try
        {
            return src = new AdtsPacketSource(stream, limits ?? AudioLimits.Default, leaveOpen, cancellationToken);
        }
        catch
        {
            // The caller keeps the stream when opening fails.
            src?.Abandon();
            throw;
        }
    }

    /// <inheritdoc />
    public CodecId Codec => CodecId.Aac;

    /// <inheritdoc />
    public long LengthFrames => _frames < 0 ? -1 : _frames * FrameSamples;

    /// <inheritdoc />
    public bool CanSeek => _seekable;

    /// <summary>The two-byte AudioSpecificConfig built from the ADTS header.</summary>
    public ReadOnlyMemory<byte> CodecConfig => _config;

    /// <inheritdoc />
    public int SampleRate { get; }

    /// <inheritdoc />
    public int Channels { get; }

    /// <inheritdoc />
    public int TimeScale => SampleRate;

    /// <summary>The audio object type: the ADTS profile plus one (2 = AAC-LC).</summary>
    public int AudioObjectType { get; }

    /// <summary>Number of frames in the stream, or -1 on a forward-only stream.</summary>
    public long FrameCount => _frames;

    /// <inheritdoc />
    public bool TryReadPacket(out PacketView packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packet = default;
        LastReadFollowedDamage = false;
        while (_lost == 0 && _block >= _blocks)
        {
            if (_ended || !LoadFrame())
            {
                _ended = true;
                LastReadFollowedDamage = _damaged;
                _damaged = false;
                return false;
            }
        }
        ReadOnlySpan<byte> data = default;
        if (_lost > 0) _lost--;
        else data = NextBlock();
        LastReadFollowedDamage = _damaged;
        _damaged = false;
        _limits.CheckPacketBytes(data.Length);
        long index = _next++;
        packet = new PacketView(data, (index + 1) * FrameSamples, false, index * FrameSamples, FrameSamples);
        return true;
    }

    /// <inheritdoc />
    public void SeekToFrame(long frame, out long startFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_seekable) throw new NotSupportedException("The stream is not seekable.");
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        long target = Math.Min(frame / FrameSamples, _frames);
        int low = 0, high = _index.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (_index[middle].Unit <= target) low = middle;
            else high = middle - 1;
        }
        var entry = _index[low];
        Restart(entry.Offset);
        LoadFrame();
        _lost = entry.Lost;
        for (long left = target - entry.Unit; left > 0;)
        {
            if (_lost > 0)
            {
                long n = Math.Min(left, _lost);
                _lost -= n;
                left -= n;
            }
            else if (_block < _blocks)
            {
                NextBlock();
                left--;
            }
            else if (!LoadFrame()) break;
        }
        _damaged = false;
        _next = target;
        startFrame = target * FrameSamples;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_leaveOpen) _stream.Dispose();
    }

    internal void Abandon()
    {
        _leaveOpen = true;
        Dispose();
    }

    // --- framing --------------------------------------------------------------------------------------------------

    private long Position => _bufferOffset + _start;

    private void Restart(long offset)
    {
        _stream.Position = offset;
        _bufferOffset = offset;
        _start = _end = 0;
        _eof = _ended = _damaged = false;
        _next = _lost = 0;
        _block = _blocks = _previousLength = 0;
        _frame = default;
    }

    private void Scan(CancellationToken ct)
    {
        Restart(_firstFrame);
        long units = 0, frames = 0;
        while (true)
        {
            if ((frames & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!LoadFrame()) break;
            if (frames++ % IndexStride == 0) _index.Add((Position, units, _lost));
            units += _lost + _blocks;
            _limits.CheckSamples(units);
            _lost = 0;
            _block = _blocks;
        }
        _frames = units;
        if (units == 0) throw new AudioFormatException("The stream holds no complete ADTS frame.");
    }

    private int Ensure(int n)
    {
        if (_end - _start >= n || _eof) return _end - _start;
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _bufferOffset += _start;
            _end -= _start;
            _start = 0;
        }
        while (_end < n && !_eof)
        {
            int got = _stream.Read(_buffer, _end, _buffer.Length - _end);
            if (got <= 0) _eof = true;
            else _end += got;
        }
        return _end - _start;
    }

    private void Skip(long count)
    {
        int buffered = _end - _start;
        if (count <= buffered)
        {
            _start += (int)count;
            return;
        }
        count -= buffered;
        _bufferOffset += _end;
        _start = _end = 0;
        if (_seekable)
        {
            _bufferOffset += Math.Min(count, Math.Max(0, _stream.Length - _bufferOffset)); // a tag may claim more than the file holds
            _stream.Position = _bufferOffset;
            return;
        }
        while (count > 0 && !_eof)
        {
            int got = _stream.Read(_buffer, 0, (int)Math.Min(count, _buffer.Length));
            if (got <= 0) _eof = true;
            else
            {
                count -= got;
                _bufferOffset += got;
            }
        }
    }

    // ID3v2, ID3v1 and APE tags are no part of the audio.
    private bool TrySkipTag()
    {
        int have = Ensure(32);
        var b = _buffer.AsSpan(_start, have);
        if (Mp3Decoder.IsId3v2Header(b, out long size)) Skip(size);
        else if (have >= 32 && b.StartsWith("APETAGEX"u8))
        {
            // The size field counts the items and the footer, so it is what follows a header.
            bool isHeader = (BinaryPrimitives.ReadUInt32LittleEndian(b[20..]) & 0x2000_0000) != 0;
            Skip(32 + (isHeader ? BinaryPrimitives.ReadUInt32LittleEndian(b[12..]) : 0L));
        }
        else if (b.StartsWith("TAG+"u8)) Skip(227);
        else if (b.StartsWith("TAG"u8)) Skip(128);
        else return false;
        return true;
    }

    // Whether the frame announced at the read position is followed by one like it, a tag or the end of the data.
    private bool Confirmed(AdtsHeader h)
    {
        int have = Ensure(h.FrameLength + 8);
        if (have < h.FrameLength) return false;
        if (have < h.FrameLength + 7) return true;
        var next = _buffer.AsSpan(_start + h.FrameLength, have - h.FrameLength);
        return (AdtsHeader.TryParse(next, out var n) && n.Key == h.Key)
            || next.StartsWith("ID3"u8) || next.StartsWith("TAG"u8) || next.StartsWith("APETAGEX"u8);
    }

    // Finds the next frame and leaves the read position at its start. False at the end of the stream.
    private bool LoadFrame()
    {
        if (_blocks > 0)
        {
            Skip(_frame.FrameLength);
            _blocks = _block = 0;
        }
        long skipped = 0;
        while (true)
        {
            int have = Ensure(7);
            if (have < 7) break;
            if (AdtsHeader.TryParse(_buffer.AsSpan(_start, 7), out var h))
            {
                if (h.Key == _key)
                {
                    // In step with the frame before, a header is believed; found by searching, it has to be confirmed.
                    if (skipped == 0 || Confirmed(h))
                    {
                        if (Ensure(h.FrameLength) < h.FrameLength) return false; // cut-off last frame
                        Accept(h, skipped);
                        return true;
                    }
                }
                else if (skipped == 0) return false; // another format follows
            }
            if (skipped == 0 && TrySkipTag()) continue;
            Skip(1);
            skipped++;
        }
        if (skipped + (_end - _start) > TailBytes) _damaged = true;
        return false;
    }

    private void Accept(AdtsHeader h, long skipped)
    {
        _frame = h;
        _block = 0;
        _blocks = h.Blocks + 1;
        // adts_error_check: a CRC, preceded in a frame of several blocks by their positions.
        _blockAt = 7 + (h.Crc ? 2 * _blocks : 0);
        if (skipped > 0 && _previousLength > 0)
        {
            _damaged = true;
            int typical = (_previousLength + h.FrameLength) / 2;
            _lost = (skipped + typical / 2) / typical * _blocks;
        }
        _previousLength = h.FrameLength;
    }

    private ReadOnlySpan<byte> NextBlock()
    {
        var frame = _buffer.AsSpan(_start, _frame.FrameLength);
        // With CRCs, each block of several is followed by its own.
        int crc = _frame.Crc && _blocks > 1 ? 2 : 0;
        int at = Math.Min(_blockAt, frame.Length);
        var rest = frame[at..];
        bool last = ++_block == _blocks;
        if (last) return rest[..Math.Max(0, rest.Length - crc)];
        _probe ??= new AacFrameProbe(_config);
        if (_probe.Probe(rest, out int length) != AacProbeResult.Frame)
        {
            // Where the other blocks start cannot be known: this one takes the rest, and they are empty.
            _blockAt = frame.Length;
            return rest;
        }
        _blockAt = at + length + crc;
        return rest[..length];
    }

    internal readonly struct AdtsHeader
    {
        public bool Valid { get; init; }
        public int Profile { get; init; }
        public int RateIndex { get; init; }
        public int SampleRate { get; init; }
        public int ChannelConfig { get; init; }
        public int FrameLength { get; init; }
        public int Blocks { get; init; }
        public bool Crc { get; init; }

        /// <summary>Profile, rate and channel configuration packed together; frames of one stream share it.</summary>
        public int Key => (Profile << 8) | (RateIndex << 4) | ChannelConfig;

        // adts_fixed_header: syncword(12) ID(1) layer(2) protection_absent(1) profile(2) sampling_frequency_index(4) private_bit(1)
        // channel_configuration(3) original/copy(1) home(1); adts_variable_header: copyright id bit(1) start(1)
        // aac_frame_length(13) adts_buffer_fullness(11) number_of_raw_data_blocks_in_frame(2).
        public static bool TryParse(ReadOnlySpan<byte> b, out AdtsHeader h)
        {
            h = default;
            if (b.Length < 7 || b[0] != 0xFF || (b[1] & 0xF6) != 0xF0) return false; // sync 0xFFF and layer 00
            int rateIndex = (b[2] >> 2) & 0xF;
            if (rateIndex >= 13) return false;
            bool crc = (b[1] & 1) == 0;
            int length = ((b[3] & 3) << 11) | (b[4] << 3) | (b[5] >> 5);
            if (length < (crc ? 9 : 7)) return false;
            h = new AdtsHeader
            {
                Valid = true,
                Profile = b[2] >> 6,
                RateIndex = rateIndex,
                SampleRate = AacConfigInfo.RateFromIndex(rateIndex),
                ChannelConfig = ((b[2] & 1) << 2) | (b[3] >> 6),
                FrameLength = length,
                Blocks = b[6] & 3,
                Crc = crc,
            };
            return true;
        }
    }
}
