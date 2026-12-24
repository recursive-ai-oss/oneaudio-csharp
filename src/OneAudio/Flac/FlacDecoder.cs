using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using OneAudio.Ogg;
using System.Text;

namespace OneAudio.Flac;

/// <summary>
/// Streaming FLAC decoder (RFC 9639) for native <c>.flac</c> files and for FLAC carried in Ogg, bit-exact on the
/// integer samples. Open it through <see cref="AudioDecoder"/> after <see cref="FlacRegistryExtensions.AddFlac"/>, or
/// directly with <see cref="Open"/>.
/// <para>
/// <b>Samples.</b> <see cref="IAudioDecoder.ReadInteger"/> returns the stream's exact integers, interleaved, left-shifted
/// to the whole-byte container width in <see cref="AudioFormat.BitsPerSample"/> (a 12-bit stream reads as 16-bit
/// values with the low four bits zero, a 20-bit stream as 24-bit); this is the layout a WAV writer would store.
/// 8-bit streams read as signed -128..127 and are reported as <see cref="NativeSampleType.PcmUnsigned8"/>, the closest
/// native type. <see cref="IAudioDecoder.Read"/> divides by 2^(bits-1) of the stream's own depth, so full scale is
/// +-1.0 whatever the container width. The true bit depth is <see cref="BitsPerSample"/>.
/// </para>
/// <para>
/// <b>Channels.</b> FLAC's channel order already matches ascending speaker bits for 1 to 8 channels, so no reordering
/// happens and <see cref="AudioFormat.ChannelMask"/> carries the layout RFC 9639 section 9.1.3 defines, or the one a
/// <c>WAVEFORMATEXTENSIBLE_CHANNEL_MASK</c> comment gives (section 8.6.2).
/// </para>
/// <para>
/// <b>Strictness.</b> Every frame is checked against its CRC-8 and CRC-16. A frame that changes the sample rate,
/// channel count or bit depth, exceeds the STREAMINFO block size or maximum frame size, or pushes the stream past the STREAMINFO sample
/// count is rejected with <see cref="AudioFormatException"/> after the frames before it have been delivered.
/// In a native or Ogg stream, frames missing from the numbering are replaced by silence (up to a minute for one gap and an hour
/// per stream or link; a larger jump gets none), and a stream that ends between frames before the STREAMINFO sample count is also an <see cref="AudioFormatException"/>.
/// A STREAMINFO sample count of 0 means "unknown": <see cref="LengthFrames"/> is then -1 (or the container's figure for
/// Ogg). Metadata the decoder does not use (pictures, cue sheets, padding, application blocks) is skipped without
/// being buffered; a SEEKTABLE or VORBIS_COMMENT block larger than <see cref="AudioLimits.MaxMetadataBytes"/> is skipped too.
/// </para>
/// <para>
/// <b>Chained Ogg FLAC.</b> Consecutive links with the same format play as one stream; a link with a different format ends
/// the stream at that point, because <see cref="Format"/> cannot change while reading. On a seekable stream
/// <see cref="LinkCount"/>, <see cref="GetLinkFormat"/> and <see cref="SelectRun"/> reach the other runs, <see cref="LengthFrames"/> is the
/// length of the current run (from the Ogg granule positions), and seeking is exact across its links.
/// </para>
/// <para>
/// <b>Seeking</b> is sample-accurate. With a SEEKTABLE the decoder jumps to the closest earlier point; without one (or
/// when the table does not match the file) it bisects the file for frame headers, validating each candidate with the
/// header CRC-8 and a full frame decode, which needs a known sample count. With an unknown count it decodes forward from
/// the current position, or from the start for a backward seek.
/// </para>
/// </summary>
public sealed class FlacDecoder : IAudioDecoder
{
    private FlacStreamInfo _si;
    private FlacFrameDecoder _fd;
    private AudioFormat _format;
    private float _scale;
    private int _shift;
    private readonly IPacketSource? _packets;
    private readonly OggPacketSource? _ogg;
    private readonly Stream? _stream;
    private readonly bool _leaveOpen;
    private readonly AudioLimits _limits;
    private readonly List<string> _comments = [];
    private string? _vendor;
    private bool _haveComments;

    // Chained Ogg FLAC (seekable source only): the STREAMINFO of every link (null when a link's headers are unusable) and the
    // run of consecutive same-format links being played. _linkBase is the run-relative frame at which the current link begins.
    private FlacStreamInfo?[]? _linkSi;
    private long[] _runStarts = [0];
    private int _runStart, _runEnd;
    private long _runLength = -1;
    private long _linkBase;

    // Stream mode state.
    private StreamReaderState? _io;
    private long _firstFrameOff;
    private long _fileLen = -1;
    private long[]? _seekSamples;
    private long[]? _seekOffsets;

    // Position state: the last decoded frame covers [_blockStart, _blockStart + _blockLen).
    private long _blockStart;
    private int _blockLen;
    private int _blockPos;
    private long _seekTarget = -1; // a seek still waiting for packets, else -1
    private FlacStreamInfo? _nextLink; // a later link of a chain whose headers have not all arrived
    private int _nextLinkHeaders;
    // PacketView.DiscardEndFrames of the current block: its last frames are decoded but not delivered. The block still spans
    // _blockLen frames on the timeline, so the next block starts where the container's frame numbering says.
    private int _blockDiscard;
    private bool _ended;
    // A native stream that lost frames: the block is silence for them, and the frame already decoded (its length) follows it.
    private bool _silent;
    private int _pendingLength;
    private const int SearchFailures = 64;    // blocks of the largest size that one search may decode in vain
    private long _searchAllowance;            // samples of failed frames a search may still spend

    /// <summary>Frames that searches decoded and found damaged: with <see cref="FramesDecoded"/>, the work of seeking.</summary>
    internal long FramesFailed { get; private set; }

    private const int SeekPointReach = 256;   // blocks past a seek table point that are decoded rather than searched
    private FlacFrameHeader _previous, _probed;   // the last frame read, when _hasPrevious; the last one a search found
    private bool _hasPrevious;
    private long _filled;                         // silence inserted since the link or seek began
    private bool _cutShort;                       // the stream ended before the STREAMINFO sample count
    private ChannelMask? _channelMask;            // from the Vorbis comment, RFC 9639 section 8.6.2
    private bool _positionFromHeader;
    private bool _disposed;

    private FlacDecoder(FlacStreamInfo si, AudioLimits limits, IPacketSource? packets, Stream? stream, bool leaveOpen)
    {
        _si = si;
        _limits = limits;
        _packets = packets;
        _ogg = packets as OggPacketSource;
        _stream = stream;
        _leaveOpen = leaveOpen;
        CheckBuffers(si, si.MaxBlockSize);
        _fd = new FlacFrameDecoder(si);
        ApplyStreamInfo(si);
    }

    // The frame decoder holds a block of samples per channel, and wider working buffers for streams above 24 bits.
    private static long BufferBytes(FlacStreamInfo si, int capacity) => (4L * si.Channels + (si.BitsPerSample > 24 ? 20 : 0)) * capacity;

    private void CheckBuffers(FlacStreamInfo si, int capacity) => _limits.CheckSetupBytes(BufferBytes(si, capacity));

    private void ApplyStreamInfo(FlacStreamInfo si)
    {
        _si = si;
        _format = FormatOf(si);
        if (_channelMask is { } mask) _format = _format with { ChannelMask = mask };
        _shift = _format.BitsPerSample - si.BitsPerSample;
        _scale = 1f / (1L << (si.BitsPerSample - 1));
    }

    private static AudioFormat FormatOf(FlacStreamInfo si)
    {
        int width = (si.BitsPerSample + 7) / 8 * 8;
        var type = width switch { 8 => NativeSampleType.PcmUnsigned8, 16 => NativeSampleType.PcmSigned16, 24 => NativeSampleType.PcmSigned24, _ => NativeSampleType.PcmSigned32 };
        return new AudioFormat(si.SampleRate, si.Channels, MaskFor(si.Channels), type, width);
    }

    /// <summary>Links play as one stream only when everything a reader sees (format, and the true bit depth behind the scaling) matches.</summary>
    private static bool SameFormat(FlacStreamInfo? a, FlacStreamInfo? b) =>
        a is not null && b is not null && a.BitsPerSample == b.BitsPerSample && FormatOf(a) == FormatOf(b);

    private static ChannelMask MaskFor(int channels) => channels switch
    {
        5 => ChannelMask.FrontLeft | ChannelMask.FrontRight | ChannelMask.FrontCenter | ChannelMask.BackLeft | ChannelMask.BackRight,
        7 => ChannelMask.FrontLeft | ChannelMask.FrontRight | ChannelMask.FrontCenter | ChannelMask.LowFrequency
             | ChannelMask.BackCenter | ChannelMask.SideLeft | ChannelMask.SideRight,
        _ => AudioFormat.DefaultMask(channels),
    };

    /// <inheritdoc />
    public AudioFormat Format => _format;

    /// <summary>The stream's true bit depth (4 to 32); <see cref="AudioFormat.BitsPerSample"/> is the byte-rounded container width.</summary>
    public int BitsPerSample => _si.BitsPerSample;

    /// <inheritdoc />
    public long LengthFrames => _runLength >= 0 ? _runLength : _si.TotalSamples > 0 ? _si.TotalSamples : Math.Max(_packets?.LengthFrames ?? -1, -1);

    /// <inheritdoc />
    public long PositionFrames => _seekTarget >= 0 ? _seekTarget : _blockStart + _blockPos;

    /// <summary>Frames decoded, searches included: the measure of work tests hold seeking to.</summary>
    internal long FramesDecoded => _fd.Decoded;

    /// <summary>Subframes whose prediction has been run, the dear part of decoding them.</summary>
    internal long SubframesPredicted => _fd.Predicted;

    /// <inheritdoc />
    public bool CanSeek => _packets is not null ? _packets.CanSeek : _stream!.CanSeek;

    /// <inheritdoc />
    public bool HasNativeIntegers => true;

    /// <summary>The vendor string of the VORBIS_COMMENT block, or null when the file has none or it was skipped.</summary>
    public string? Vendor => _vendor;

    /// <summary>The <c>NAME=value</c> comments of the first VORBIS_COMMENT block; empty when absent or skipped for size.</summary>
    public IReadOnlyList<string> Comments => _comments;

    /// <summary>
    /// The MD5 signature of the unencoded audio from STREAMINFO, or an empty span when the encoder did not store one
    /// (16 zero bytes).
    /// </summary>
    public ReadOnlySpan<byte> Md5 => _si.HasMd5 ? _si.Md5 : default;

    // ---- Opening ------------------------------------------------------------------------------------

    /// <summary>Opens a native FLAC stream (<c>fLaC</c>, possibly behind ID3v2 tags) positioned at its first byte.</summary>
    /// <param name="stream">Readable stream. Seekable streams get seeking; others decode forward only.</param>
    /// <param name="limits">Limits for untrusted input; <see cref="AudioLimits.Default"/> when null.</param>
    /// <param name="leaveOpen">Keep <paramref name="stream"/> open when the decoder is disposed. If this method throws the stream is never disposed.</param>
    /// <param name="cancellationToken">Observed while scanning metadata.</param>
    /// <returns>A decoder at frame 0.</returns>
    /// <exception cref="AudioFormatException">The data is not valid FLAC.</exception>
    /// <exception cref="AudioLimitExceededException">A header asks for more than <paramref name="limits"/> allow.</exception>
    public static FlacDecoder Open(Stream stream, AudioLimits? limits = null, bool leaveOpen = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable.", nameof(stream));
        limits ??= AudioLimits.Default;
        var io = new StreamReaderState(stream, limits);
        return OpenStream(io, limits, leaveOpen, cancellationToken);
    }

    /// <summary>Opens FLAC packets from a container (Ogg FLAC): the mapping header, then one frame per packet.</summary>
    internal static FlacDecoder Create(IPacketSource packets, AudioLimits limits)
    {
        if (!packets.TryReadPacket(out var first)) throw new AudioFormatException("Missing Ogg FLAC identification header.");
        var si = ParseIdentification(first.Data, limits, out int headerPackets);
        if (packets is OggPacketSource) headerPackets = HeaderPackets(first.Data, headerPackets);
        var dec = new FlacDecoder(si, limits, packets, null, false);
        headerPackets = dec.ReadMetadataPackets(headerPackets, readComments: true);
        if (dec._ogg is { CanSeek: true } ogg)
        {
            // Learn every link's format from its headers so runs of identical links can be played through and seeks can cross them.
            var table = new FlacStreamInfo?[ogg.LinkCount];
            table[0] = si;
            for (int i = 1; i < table.Length; i++)
            {
                ogg.SeekToLink(i);
                try
                {
                    if (!ogg.TryReadPacket(out var p) || !p.IsHeader) continue;
                    table[i] = ParseIdentification(p.Data, limits, out int n);
                }
                catch (AudioFormatException) { table[i] = null; }
            }
            // Back to the first link, past its headers.
            ogg.SeekToLink(0);
            if (!ogg.TryReadPacket(out _)) throw new AudioFormatException("Ogg FLAC stream is truncated.");
            for (int i = 0; i < headerPackets; i++)
                if (!ogg.TryReadPacket(out _)) throw new AudioFormatException("Ogg FLAC stream is truncated.");
            dec._linkSi = table;
            dec.SelectRunCore(0);
        }
        return dec;
    }

    /// <summary>Parses an Ogg FLAC identification packet (the mapping's first packet of a link).</summary>
    private static FlacStreamInfo ParseIdentification(ReadOnlySpan<byte> d, AudioLimits limits, out int headerPackets)
    {
        if (d.Length < 51) throw new AudioFormatException("Missing or truncated Ogg FLAC identification header.");
        // Ogg FLAC mapping: 0x7F "FLAC", major, minor, big-endian header packet count, then "fLaC" and STREAMINFO's block header.
        if (d[0] != 0x7F || !d.Slice(1, 4).SequenceEqual("FLAC"u8) || !d.Slice(9, 4).SequenceEqual("fLaC"u8))
            throw new AudioFormatException("Not an Ogg FLAC identification header.");
        if (d[5] != 1) throw new UnsupportedAudioFormatException("Unsupported Ogg FLAC mapping version.");
        headerPackets = (d[7] << 8) | d[8];
        if ((d[13] & 0x7F) != 0 || ((d[14] << 16) | (d[15] << 8) | d[16]) != FlacStreamInfo.Size)
            throw new AudioFormatException("Ogg FLAC header does not start with STREAMINFO.");
        limits.CheckContainerElements(headerPackets);
        return FlacStreamInfo.Parse(d.Slice(17, FlacStreamInfo.Size), limits);
    }

    // In Ogg a header count of 0 means "unknown" (RFC 9639 section 10.1), returned as -1: unless STREAMINFO is marked as the
    // last block, the headers run up to the block that is. Other containers pass STREAMINFO alone and count 0.
    private static int HeaderPackets(ReadOnlySpan<byte> identification, int count) =>
        count == 0 && (identification[13] & 0x80) == 0 ? -1 : count;

    /// <summary>
    /// Reads the metadata packets that follow an identification packet, <paramref name="count"/> of them or, when it is
    /// negative, up to the last block; the first link's comments are kept. Returns how many there were.
    /// </summary>
    private int ReadMetadataPackets(int count, bool readComments)
    {
        int read = 0;
        while (count < 0 || read < count)
        {
            if (!_packets!.TryReadPacket(out var p)) throw EndsInHeaders();
            bool cut = _packets is OggPacketSource { PacketTruncated: true };
            int type = CheckMetadataPacket(p.Data, cut);
            _limits.CheckContainerElements(++read);
            if (readComments && type == 4 && !cut && !_haveComments && p.Data.Length - 4 <= _limits.MaxMetadataBytes) ParseVorbisComment(p.Data[4..]);
            if (count < 0 && (p.Data[0] & 0x80) != 0) break;
        }
        return read;
    }

    private static AudioFormatException EndsInHeaders() => new("Ogg FLAC stream ends inside its headers.");

    /// <summary>Validates a metadata block packet and returns its block type.</summary>
    private static int CheckMetadataPacket(ReadOnlySpan<byte> d, bool cut = false)
    {
        if (d.Length < 4) throw new AudioFormatException("Truncated FLAC metadata packet.");
        if (((d[1] << 16) | (d[2] << 8) | d[3]) != d.Length - 4 && !cut) throw new AudioFormatException("FLAC metadata packet length mismatch.");
        return d[0] & 0x7F;
    }

    // ---- Chains (Ogg FLAC) ----------------------------------------------------------------------------

    /// <summary>The number of links (independent streams) in the file; 1 unless the file is a chained Ogg FLAC on a seekable stream.</summary>
    public int LinkCount => _linkSi?.Length ?? 1;

    /// <summary>Format of a link, or null when its headers are unusable.</summary>
    /// <param name="link">0 to <see cref="LinkCount"/> - 1.</param>
    public AudioFormat? GetLinkFormat(int link)
    {
        if (_linkSi is null)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(link, 0);
            return _format;
        }
        return _linkSi[link] is { } si ? FormatOf(si) : null;
    }

    /// <summary>
    /// Switches to the run of consecutive same-format links that contains <paramref name="link"/> and repositions at its start.
    /// <see cref="Format"/>, <see cref="LengthFrames"/> and <see cref="PositionFrames"/> then describe that run.
    /// </summary>
    /// <param name="link">0 to <see cref="LinkCount"/> - 1.</param>
    /// <exception cref="NotSupportedException">The source is not a seekable chained Ogg FLAC.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The link does not exist or its headers are unusable.</exception>
    public void SelectRun(int link)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_linkSi is null) throw new NotSupportedException("Runs exist only in seekable Ogg FLAC streams.");
        if ((uint)link >= (uint)_linkSi.Length || _linkSi[link] is null) throw new ArgumentOutOfRangeException(nameof(link));
        SelectRunCore(link);
        SeekCore(0);
    }

    private void SelectRunCore(int link)
    {
        var table = _linkSi!;
        var key = table[link];
        int s = link, e = link;
        while (s > 0 && SameFormat(table[s - 1], key)) s--;
        while (e + 1 < table.Length && SameFormat(table[e + 1], key)) e++;
        _runStart = s;
        _runEnd = e;
        _runStarts = new long[e - s + 1];
        long cum = 0;
        int capacity = 0;
        for (int i = s; i <= e; i++)
        {
            _runStarts[i - s] = cum;
            cum += Math.Max(0, _ogg!.GetLink(i).LengthFrames);
            capacity = Math.Max(capacity, table[i]!.MaxBlockSize);
        }
        _runLength = cum;
        UseLink(table[s]!, capacity);
    }

    /// <summary>Makes <paramref name="si"/> the stream being decoded, keeping the frame buffers when they fit.</summary>
    private void UseLink(FlacStreamInfo si, int capacity)
    {
        ApplyStreamInfo(si);
        if (_fd.Capacity >= Math.Max(capacity, si.MaxBlockSize) && _fd.Channels.Length == si.Channels) _fd.SetStreamInfo(si);
        else
        {
            // Buffers that grow at least double.
            int needed = Math.Max(capacity, si.MaxBlockSize);
            CheckBuffers(si, needed);
            int doubled = Math.Min(2 * _fd.Capacity, 65535);
            if (needed > _fd.Capacity && needed < doubled && _fd.Channels.Length == si.Channels && BufferBytes(si, doubled) <= _limits.MaxSetupBytes) needed = doubled;
            _fd = new FlacFrameDecoder(si, needed);
        }
    }

    /// <summary>
    /// A header packet in the middle of a stream starts the next link; this reads the rest of its headers and switches to it.
    /// False while the source has no packet, and when the link's format differs, which ends the stream
    /// (<see cref="Format"/> cannot change while reading; <see cref="SelectRun"/> reaches other runs).
    /// </summary>
    private bool ContinueLink(long runPosition)
    {
        while (_nextLinkHeaders != 0)
        {
            if (!_packets!.TryReadPacket(out var p))
            {
                // An Ogg file read directly has no later data: it is truncated.
                if (_ogg is null) return false;
                throw EndsInHeaders();
            }
            CheckMetadataPacket(p.Data, _ogg is { PacketTruncated: true });
            if (_nextLinkHeaders > 0) _nextLinkHeaders--;
            else if ((p.Data[0] & 0x80) != 0) _nextLinkHeaders = 0;
        }
        var si = _nextLink!;
        _nextLink = null;
        if (!SameFormat(si, _si)) { _ended = true; return false; }
        UseLink(si, _fd.Capacity);
        // Seekable sources know each link's place in the run; otherwise links follow each other without gaps.
        int link = _ogg?.CurrentLink ?? 0;
        _linkBase = _linkSi is not null && link >= _runStart && link <= _runEnd ? _runStarts[link - _runStart] : runPosition;
        _blockStart = _linkBase;
        return true;
    }

    internal static FlacDecoder OpenStream(StreamReaderState io, AudioLimits limits, bool leaveOpen, CancellationToken ct)
    {
        var stream = io.Stream;
        var tmp = io;
        // ID3v2 tags, which some taggers put in front, are not part of the stream.
        for (int tags = 0; tags < 8 && tmp.EnsureBytes(10) && Mp3.Mp3Decoder.IsId3v2Header(tmp.Peek(10), out long size); tags++)
        {
            if (!tmp.Skip(size)) throw new AudioFormatException("The file ends inside its ID3v2 tag.");
        }
        if (!tmp.EnsureBytes(4) || !tmp.Peek(4).SequenceEqual("fLaC"u8)) throw new AudioFormatException("Missing fLaC marker.");
        tmp.Consume(4);

        FlacStreamInfo? si = null;
        long[]? seekSamples = null, seekOffsets = null;
        string? vendor = null;
        List<string>? comments = null;
        int blocks = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!tmp.EnsureBytes(4)) throw new AudioFormatException("Stream ends inside the FLAC metadata.");
            var h = tmp.Peek(4);
            bool last = (h[0] & 0x80) != 0;
            int type = h[0] & 0x7F;
            int len = (h[1] << 16) | (h[2] << 8) | h[3];
            tmp.Consume(4);
            if (++blocks > limits.MaxContainerElements) throw new AudioLimitExceededException(nameof(AudioLimits.MaxContainerElements), limits.MaxContainerElements, blocks);
            if (type == 127) throw new AudioFormatException("Invalid FLAC metadata block type.");
            if (si is null)
            {
                // RFC 9639 section 8.1: STREAMINFO must be the first block.
                if (type != 0) throw new AudioFormatException("FLAC stream does not start with a STREAMINFO block.");
                if (len != FlacStreamInfo.Size) throw new AudioFormatException("FLAC STREAMINFO block has the wrong length.");
                if (!tmp.EnsureBytes(len)) throw new AudioFormatException("Truncated FLAC STREAMINFO block.");
                si = FlacStreamInfo.Parse(tmp.Peek(len), limits);
                tmp.Consume(len);
            }
            else if (type == 3 && seekSamples is null && len % 18 == 0 && len <= limits.MaxMetadataBytes)
            {
                // RFC 9639 section 8.5: 18-byte points, sample number then byte offset from the first frame.
                int count = len / 18;
                var ss = new long[count];
                var so = new long[count];
                int kept = 0;
                var rec = new byte[18];
                bool sorted = true;
                for (int i = 0; i < count; i++)
                {
                    if (!tmp.ReadExact(rec)) throw new AudioFormatException("Truncated FLAC SEEKTABLE block.");
                    ulong sample = BinaryPrimitives.ReadUInt64BigEndian(rec);
                    ulong off = BinaryPrimitives.ReadUInt64BigEndian(rec.AsSpan(8));
                    if (sample == ulong.MaxValue) continue; // placeholder point
                    if (sample > long.MaxValue / 2 || off > long.MaxValue / 2) { sorted = false; continue; }
                    if (kept > 0 && (long)sample <= ss[kept - 1]) { sorted = false; continue; }
                    ss[kept] = (long)sample;
                    so[kept] = (long)off;
                    kept++;
                }
                if (sorted && kept > 0)
                {
                    Array.Resize(ref ss, kept);
                    Array.Resize(ref so, kept);
                    seekSamples = ss;
                    seekOffsets = so;
                }
            }
            else if (type == 4 && comments is null && len <= limits.MaxMetadataBytes)
            {
                var body = new byte[len];
                if (!tmp.ReadExact(body)) throw new AudioFormatException("Truncated FLAC VORBIS_COMMENT block.");
                var probe = new List<string>();
                if (!TryParseVorbisComment(body, limits, probe, out vendor)) throw new AudioFormatException("Invalid FLAC VORBIS_COMMENT block.");
                comments = probe;
            }
            else
            {
                if (!tmp.Skip(len)) throw new AudioFormatException("Stream ends inside a FLAC metadata block.");
            }
            if (last) break;
        }
        if (si is null) throw new AudioFormatException("FLAC stream has no STREAMINFO block.");

        var dec = new FlacDecoder(si, limits, null, stream, leaveOpen);
        dec.AdoptStreamState(tmp, seekSamples, seekOffsets);
        if (comments is not null)
        {
            dec._vendor = vendor;
            dec._comments.AddRange(comments);
            dec._haveComments = true;
            dec.ApplyChannelMask();
        }
        return dec;
    }

    private void AdoptStreamState(StreamReaderState io, long[]? seekSamples, long[]? seekOffsets)
    {
        _io = io;
        _seekSamples = seekSamples;
        _seekOffsets = seekOffsets;
        _firstFrameOff = io.Offset;
        _fileLen = io.Stream.CanSeek ? io.Stream.Length : -1;
        // A frame is usually well under the STREAMINFO maximum; keep that much buffered ahead to avoid retries.
        io.SetHint(_si.MaxFrameSize);
    }

    /// <summary>Test hook: ignore the SEEKTABLE so seeking exercises the frame-sync search.</summary>
    internal void DisableSeekTable()
    {
        _seekSamples = null;
        _seekOffsets = null;
    }

    /// <summary>Test hook: use the scalar LPC reconstruction loop.</summary>
    internal bool ForceScalarLpc { set => _fd.ForceScalar = value; }

    // ---- Vorbis comments (RFC 9639 section 8.6) -------------------------------------------------------

    private void ParseVorbisComment(ReadOnlySpan<byte> body)
    {
        var list = new List<string>();
        if (!TryParseVorbisComment(body, _limits, list, out var vendor)) throw new AudioFormatException("Invalid FLAC VORBIS_COMMENT block.");
        _vendor = vendor;
        _comments.AddRange(list);
        _haveComments = true;
        ApplyChannelMask();
    }

    // RFC 9639 section 8.6.2: the comment overrides the layout the channel count implies. 0 means no speaker positions; with fewer
    // bits than channels the remaining channels have none; bits beyond the channel count are ignored.
    private void ApplyChannelMask()
    {
        const string Name = "WAVEFORMATEXTENSIBLE_CHANNEL_MASK=0x";
        foreach (string comment in _comments)
        {
            if (!comment.StartsWith(Name, StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(comment.AsSpan(Name.Length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint bits)) continue;
            bits &= 0x3FFFF; // the positions WAVEFORMATEXTENSIBLE defines
            while (BitOperations.PopCount(bits) > _si.Channels) bits &= ~(0x8000_0000u >> BitOperations.LeadingZeroCount(bits));
            _channelMask = (ChannelMask)bits;
            _format = _format with { ChannelMask = (ChannelMask)bits };
            return;
        }
    }

    private static bool TryParseVorbisComment(ReadOnlySpan<byte> b, AudioLimits limits, List<string> comments, out string? vendor)
    {
        vendor = null;
        if (b.Length < 4) return false;
        uint vlen = BinaryPrimitives.ReadUInt32LittleEndian(b);
        int pos = 4;
        if (vlen > (uint)(b.Length - pos)) return false;
        vendor = Encoding.UTF8.GetString(b.Slice(pos, (int)vlen));
        pos += (int)vlen;
        if (b.Length - pos < 4) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(b[pos..]);
        pos += 4;
        // Each comment needs at least its 4-byte length, which bounds the count by the block size.
        if (count > (uint)((b.Length - pos) / 4) || count > (uint)limits.MaxContainerElements) return false;
        for (uint i = 0; i < count; i++)
        {
            if (b.Length - pos < 4) return false;
            uint clen = BinaryPrimitives.ReadUInt32LittleEndian(b[pos..]);
            pos += 4;
            if (clen > (uint)(b.Length - pos)) return false;
            comments.Add(Encoding.UTF8.GetString(b.Slice(pos, (int)clen)));
            pos += (int)clen;
        }
        return true;
    }

    // ---- Frame fetching ------------------------------------------------------------------------------

    /// <summary>Decodes the next frame into the frame decoder's buffers and advances the block position. False at the end.</summary>
    private bool NextFrame(long discardBelow = 0)
    {
        long start = _blockStart + _blockLen;
        _blockStart = start;
        _blockLen = 0;
        _blockPos = 0;
        _blockDiscard = 0;
        _silent = false;
        if (_pendingLength > 0)
        {
            _blockLen = _pendingLength;
            _pendingLength = 0;
            return true;
        }
        if (_ended) return false;

        FlacFrameHeader h = default;
        int used = 0, discard = 0;
        bool lost = _packets is null; // whether frames can be missing before this one
        if (_packets is not null)
        {
            while (true)
            {
                if (_nextLink is not null)
                {
                    if (!ContinueLink(start)) return false;
                    start = _blockStart;
                }
                // Not latched: the source may only be waiting for more data.
                if (!_packets.TryReadPacket(out var pkt)) return false;
                if (pkt.IsHeader)
                {
                    _hasPrevious = false; // a new link numbers its frames from the start
                    _filled = 0;
                    _nextLink = ParseIdentification(pkt.Data, _limits, out _nextLinkHeaders);
                    if (_ogg is not null) _nextLinkHeaders = HeaderPackets(pkt.Data, _nextLinkHeaders);
                    continue;
                }
                // Audio past the declared sample count (possible only in a damaged stream) is not delivered.
                if (!_positionFromHeader && _si.TotalSamples > 0 && start - _linkBase >= _si.TotalSamples) { _ended = true; return false; }
                _limits.CheckPacketBytes(pkt.Data.Length);
                // A frame a seek passes over, or one the container cuts away whole, needs no decoding: its packet's header says how long it is, and frames
                // do not depend on each other. Not after lost pages, where the numbering still has to be followed.
                if ((discardBelow > 0 || pkt.DiscardEndFrames > 0) && _ogg is not { PacketFollowsGap: true }
                    && FlacFrameHeaderParser.Parse(pkt.Data, out h) == FlacHeaderStatus.Ok && h.BlockSize <= _si.MaxBlockSize)
                {
                    long at = _positionFromHeader ? _linkBase + HeaderSample(h) : start;
                    if (at + h.BlockSize <= discardBelow || pkt.DiscardEndFrames >= h.BlockSize)
                    {
                        _positionFromHeader = false;
                        _blockStart = at;
                        _blockLen = h.BlockSize;
                        _blockDiscard = Math.Min(pkt.DiscardEndFrames, h.BlockSize);
                        _previous = h;
                        _hasPrevious = true;
                        return true;
                    }
                }
                if (_fd.Decode(pkt.Data, out h, out used) == FlacFrameStatus.NeedMore)
                    throw new AudioFormatException("Truncated FLAC frame.");
                discard = pkt.DiscardEndFrames;
                lost = _ogg is { PacketFollowsGap: true };
                break;
            }
        }
        else
        {
            if (_si.TotalSamples > 0 && start >= _si.TotalSamples) { _ended = true; return false; }
            if (!DecodeStreamFrame(out h, out used))
            {
                _ended = true;
                _cutShort = _si.TotalSamples > 0;
                return false;
            }
        }

        if (_positionFromHeader)
        {
            // After a container seek the first frame's own number says where it sits; the container's figure marks the end of
            // the packet it chose, which is not the start of the frame.
            _positionFromHeader = false;
            start = _linkBase + HeaderSample(h);
            _blockStart = start;
        }
        // Frames that are missing show as a jump in the numbering; silence keeps what follows in its place. A native stream
        // is checked at every frame, Ogg where the page numbering says that something was lost.
        long gap = 0;
        // Frame numbers only say where a frame sits when STREAMINFO promises one block size (old encoders varied it).
        if (lost && _hasPrevious && h.Variable == _previous.Variable && (h.Variable || _si.MinBlockSize == _si.MaxBlockSize))
        {
            gap = h.Variable
                ? (long)h.Number - (long)_previous.Number - _previous.BlockSize
                : ((long)h.Number - (long)_previous.Number - 1) * _si.MaxBlockSize;
            gap = SilenceGap.Fill(gap, _si.SampleRate, ref _filled);
        }
        _previous = h;
        _hasPrevious = true;
        long total = _si.TotalSamples;
        long rel = start + gap - _linkBase;
        int n = h.BlockSize;
        if (_si.MaxFrameSize > 0 && used > _si.MaxFrameSize) throw new AudioFormatException("FLAC frame is larger than the STREAMINFO maximum frame size.");
        if (total > 0 && rel + n > total) throw new AudioFormatException("FLAC stream holds more samples than STREAMINFO declares.");
        // RFC 9639 section 8.2: only the last frame may be shorter than the minimum block size.
        if (n < _si.MinBlockSize && total > 0 && rel + n < total) throw new AudioFormatException("FLAC frame is shorter than the STREAMINFO minimum block size.");
        if (gap > 0)
        {
            _silent = true;
            _pendingLength = n;
            _blockLen = (int)gap;
            return true;
        }
        _blockLen = n;
        _blockDiscard = Math.Min(discard, n);
        return true;
    }

    private bool DecodeStreamFrame(out FlacFrameHeader h, out int used)
    {
        var io = _io!;
        while (true)
        {
            int avail = io.Available;
            while (avail < io.Hint && !io.Eof) { io.Fill(); avail = io.Available; }
            if (avail == 0) { h = default; used = 0; return false; }
            var st = _fd.Decode(io.Peek(avail), out h, out used);
            // A native frame has no declared length: it is as long as what was decoded, or longer than all that is buffered.
            _limits.CheckPacketBytes(st == FlacFrameStatus.Ok ? used : avail + 1);
            if (st == FlacFrameStatus.Ok) { io.Consume(used); io.NoteFrame(used); return true; }
            if (io.Eof) throw new AudioFormatException("Truncated FLAC frame.");
            // Ask for a good deal more before retrying, so a source that returns a few bytes per read does not cost a decode per read.
            int want = avail + Math.Max(avail / 2, 1024);
            while (io.Available < want && !io.Eof) io.Fill();
        }
    }

    // ---- Reading ------------------------------------------------------------------------------------

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int ch = _format.Channels;
        int frames = destination.Length / ch;
        if (_seekTarget >= 0 && !DiscardTo(_seekTarget)) return 0;
        int done = 0;
        float scale = _scale;
        while (done < frames)
        {
            if (_blockPos >= _blockLen - _blockDiscard && !NextFrame()) break;
            int take = Math.Min(frames - done, _blockLen - _blockDiscard - _blockPos);
            var dst = destination.Slice(done * ch, take * ch);
            int from = _blockPos;
            var chans = _fd.Channels;
            if (_silent)
            {
                dst.Clear();
            }
            else if (ch == 1)
            {
                var a = chans[0].AsSpan(from, take);
                for (int i = 0; i < a.Length; i++) dst[i] = a[i] * scale;
            }
            else if (ch == 2)
            {
                var a = chans[0].AsSpan(from, take);
                var b = chans[1].AsSpan(from, take);
                for (int i = 0; i < a.Length; i++)
                {
                    dst[2 * i] = a[i] * scale;
                    dst[2 * i + 1] = b[i] * scale;
                }
            }
            else
            {
                for (int c = 0; c < ch; c++)
                {
                    var a = chans[c].AsSpan(from, take);
                    for (int i = 0; i < a.Length; i++) dst[i * ch + c] = a[i] * scale;
                }
            }
            _blockPos += take;
            done += take;
        }
        if (done == 0 && frames > 0) ThrowIfCutShort();
        return done;
    }

    /// <inheritdoc />
    public int ReadInteger(Span<int> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int ch = _format.Channels;
        int frames = destination.Length / ch;
        if (_seekTarget >= 0 && !DiscardTo(_seekTarget)) return 0;
        int done = 0;
        int shift = _shift;
        while (done < frames)
        {
            if (_blockPos >= _blockLen - _blockDiscard && !NextFrame()) break;
            int take = Math.Min(frames - done, _blockLen - _blockDiscard - _blockPos);
            var dst = destination.Slice(done * ch, take * ch);
            int from = _blockPos;
            var chans = _fd.Channels;
            if (_silent)
            {
                dst.Clear();
            }
            else if (ch == 2)
            {
                var a = chans[0].AsSpan(from, take);
                var b = chans[1].AsSpan(from, take);
                for (int i = 0; i < a.Length; i++)
                {
                    dst[2 * i] = a[i] << shift;
                    dst[2 * i + 1] = b[i] << shift;
                }
            }
            else
            {
                for (int c = 0; c < ch; c++)
                {
                    var a = chans[c].AsSpan(from, take);
                    for (int i = 0; i < a.Length; i++) dst[i * ch + c] = a[i] << shift;
                }
            }
            _blockPos += take;
            done += take;
        }
        if (done == 0 && frames > 0) ThrowIfCutShort();
        return done;
    }

    // Reported once everything before the cut has been delivered.
    private void ThrowIfCutShort()
    {
        if (_cutShort) throw new AudioFormatException("FLAC stream ends before the STREAMINFO sample count.");
    }

    // The stream was moved: nothing read before says what comes next.
    private void Repositioned()
    {
        _silent = _hasPrevious = _cutShort = false;
        _filled = 0;
        _pendingLength = 0;
    }

    // ---- Seeking ------------------------------------------------------------------------------------

    /// <inheritdoc />
    public void Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanSeek) throw new NotSupportedException("The FLAC source is not seekable.");
        long length = LengthFrames;
        if (frame < 0 || (length >= 0 && frame > length)) throw new ArgumentOutOfRangeException(nameof(frame));
        if (_blockLen > 0 && frame >= _blockStart && frame < _blockStart + _blockLen)
        {
            _blockPos = (int)(frame - _blockStart);
            return;
        }
        SeekCore(frame);
    }

    private void SeekCore(long frame)
    {
        _seekTarget = -1;
        _nextLink = null;
        if (_packets is not null)
        {
            long fileFrame = frame;
            _linkBase = 0;
            if (_linkSi is not null)
            {
                if (frame >= _runLength)
                {
                    // The end of the run: nothing more to decode, and the container would carry on into the next run.
                    _ended = true;
                    _blockStart = _runLength;
                    _blockLen = 0;
                    _blockPos = 0;
                    return;
                }
                int link = _runStart;
                while (link < _runEnd && _runStarts[link + 1 - _runStart] <= frame) link++;
                _linkBase = _runStarts[link - _runStart];
                fileFrame = _ogg!.GetLink(link).StartFrame + (frame - _linkBase);
                UseLink(_linkSi[link]!, _fd.Capacity);
            }
            Repositioned();
            _packets.SeekToFrame(fileFrame, out long start);
            _ended = false;
            _positionFromHeader = true;
            _blockStart = start;
            _blockLen = 0;
            _blockPos = 0;
        }
        else if (!SeekStream(frame)) return;
        DiscardTo(frame);
    }

    /// <summary>
    /// Decodes forward until the frame holding <paramref name="target"/> and positions inside it. False when the source ran
    /// out of packets first; the target is then kept for the next read.
    /// </summary>
    private bool DiscardTo(long target)
    {
        while (true)
        {
            if (_blockLen > 0 && target < _blockStart + _blockLen)
            {
                if (target < _blockStart) throw new AudioFormatException("FLAC seek landed after its target.");
                _blockPos = (int)(target - _blockStart);
                _seekTarget = -1;
                return true;
            }
            if (!NextFrame(target))
            {
                // End of stream: position is the end.
                _seekTarget = _ended ? -1 : target;
                return _ended;
            }
        }
    }

    /// <summary>
    /// Positions the stream at or before <paramref name="frame"/>. Returns false when it already landed inside the right frame,
    /// true when the caller still has to decode forward to the target.
    /// </summary>
    private bool SeekStream(long frame)
    {
        var io = _io!;
        _ended = false;
        if (frame == 0)
        {
            Repositioned();
            io.SetOffset(_firstFrameOff);
            _blockStart = 0;
            _blockLen = 0;
            _blockPos = 0;
            return true;
        }
        // The stream always sits at the start of the frame after the current block, so a target past it can be reached by decoding on.
        long next = _blockStart + _blockLen;
        bool canContinue = frame >= next;
        // Best SEEKTABLE point at or before the target.
        if (_seekSamples is { } ss && _seekOffsets is { } so)
        {
            int idx = Array.BinarySearch(ss, frame);
            if (idx < 0) idx = ~idx - 1;
            // A table with points far apart would have the seek decode all between them; the search below is cheaper.
            if (idx >= 0 && (!canContinue || ss[idx] > next) && frame - ss[idx] <= SeekPointReach * (long)_si.MaxBlockSize)
            {
                if (TryEnterSeekPoint(ss[idx], _firstFrameOff + so[idx])) return true;
                _seekSamples = null;
                _seekOffsets = null;
                canContinue = false; // the failed probe moved the stream
            }
        }
        long total = _si.TotalSamples;
        if (canContinue && frame - next <= 16L * _si.MaxBlockSize) return true;
        if (_fileLen <= 0 || (total > 0 && frame >= total))
        {
            if (canContinue) return true;
            Repositioned();
            io.SetOffset(_firstFrameOff);
            _blockStart = 0;
            _blockLen = 0;
            _blockPos = 0;
            return true;
        }
        return Bisect(frame);
    }

    private bool TryEnterSeekPoint(long sample, long offset)
    {
        var io = _io!;
        if (offset < _firstFrameOff || (_fileLen >= 0 && offset >= _fileLen)) return false;
        Repositioned();
        io.SetOffset(offset);
        // The point is only trusted when a frame header with the promised sample number sits exactly there.
        io.EnsureBytes(16); // longest possible frame header; a shorter tail at end of file is fine
        if (FlacFrameHeaderParser.Parse(io.Peek(io.Available), out var h) != FlacHeaderStatus.Ok) return false;
        if (HeaderSample(h) != sample) return false;
        _blockStart = sample;
        _blockLen = 0;
        _blockPos = 0;
        return true;
    }

    private long HeaderSample(in FlacFrameHeader h) => h.Variable ? (long)h.Number : (long)h.Number * _si.MaxBlockSize;

    /// <summary>
    /// Binary search over byte offsets for the frame containing <paramref name="frame"/>. Every probe finds the first
    /// frame that starts at or after an offset and decodes it fully, so a stray sync pattern in audio data (which
    /// passes the CRC-8 once in 256 tries) is discarded by the frame's CRC-16.
    /// </summary>
    private bool Bisect(long frame)
    {
        var io = _io!;
        Repositioned();
        _searchAllowance = SearchFailures * (long)_si.MaxBlockSize;
        // Positions count from the first frame; a stream cut from a longer one need not number it zero.
        // A damaged first frame says nothing: the next one's number is not where the stream starts.
        if (!Probe(_firstFrameOff, _fileLen, out long at, out long first, out _) || at != _firstFrameOff) first = 0;
        frame += first;
        long loOff = _firstFrameOff, loSample = first, hiOff = _fileLen;
        while (hiOff - loOff > 1)
        {
            long mid = loOff + (hiOff - loOff) / 2;
            if (!Probe(mid, hiOff, out long fOff, out long fSample, out int fLen))
            {
                // So much that looks like frames and is not: stop searching and decode from the start, which says what is wrong.
                if (_searchAllowance < 0) { loOff = _firstFrameOff; loSample = first; break; }
                hiOff = mid;
                continue;
            }
            if (fSample > frame) { hiOff = fOff; continue; }
            if (frame < fSample + fLen)
            {
                _blockStart = fSample - first;
                _blockLen = fLen;
                _blockDiscard = 0;
                _blockPos = (int)(frame - fSample);
                _previous = _probed;
                _hasPrevious = true;
                return false;
            }
            loOff = fOff;
            loSample = fSample;
        }
        io.SetOffset(loOff);
        _blockStart = loSample - first;
        _blockLen = 0;
        _blockPos = 0;
        return true;
    }

    private bool ChargeFailure(int blockSize)
    {
        FramesFailed++;
        _searchAllowance -= blockSize;
        return _searchAllowance >= 0;
    }

    private bool Probe(long from, long limit, out long frameOffset, out long sample, out int length)
    {
        var io = _io!;
        frameOffset = 0;
        sample = 0;
        length = 0;
        io.SetOffset(from);
        while (true)
        {
            int avail = io.Available;
            if (avail < 2)
            {
                if (io.Eof) return false;
                io.Fill();
                continue;
            }
            int idx = io.Peek(avail - 1).IndexOf((byte)0xFF);
            if (idx < 0) { io.Consume(avail - 1); if (io.Offset >= limit) return false; continue; }
            io.Consume(idx);
            long cand = io.Offset;
            if (cand >= limit) return false;
            avail = io.Available;
            var span = io.Peek(avail);
            if ((span[1] & 0xFE) != 0xF8) { io.Consume(1); continue; }
            if (FlacFrameHeaderParser.Parse(span, out var seen) == FlacHeaderStatus.Invalid) { io.Consume(1); continue; }
            FlacFrameStatus st;
            FlacFrameHeader h;
            int used;
            try { st = _fd.Decode(span, out h, out used); }
            catch (AudioFormatException)
            {
                if (!ChargeFailure(seen.BlockSize)) return false;
                io.Consume(1);
                continue;
            }
            if (st == FlacFrameStatus.NeedMore)
            {
                if (io.Eof)
                {
                    if (!ChargeFailure(seen.BlockSize)) return false;
                    io.Consume(1);
                    continue;
                }
                io.Fill();
                continue;
            }
            io.Consume(used);
            frameOffset = cand;
            sample = HeaderSample(h);
            length = h.BlockSize;
            _probed = h;
            return true;
        }
    }

    // ---- MD5 -----------------------------------------------------------------------------------------

    /// <summary>
    /// Decodes the whole stream and compares the MD5 of the samples with the signature in STREAMINFO (RFC 9639
    /// section 8.2: the samples as signed little-endian integers of whole bytes, interleaved). The read position is
    /// restored afterwards. The decode cost is that of playing the file once.
    /// </summary>
    /// <param name="cancellationToken">Observed between frames.</param>
    /// <returns>True when the hash matches, false when it does not (or the sample count is wrong), null when the file stores no signature.</returns>
    /// <exception cref="NotSupportedException">The source is not seekable.</exception>
    /// <exception cref="AudioFormatException">A frame is invalid.</exception>
    public bool? VerifyMd5(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_si.HasMd5 || (_linkSi is not null && _runEnd > _runStart)) return null; // one signature per link: not checked across a run
        if (!CanSeek) throw new NotSupportedException("MD5 verification needs a seekable source.");
        long saved = PositionFrames;
        try
        {
            SeekCore(0);
            var md5 = new Md5();
            int bytes = (_si.BitsPerSample + 7) / 8;
            int ch = _si.Channels;
            var chunk = new byte[4096 * bytes * ch];
            long count = 0;
            while (_blockLen > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_silent) return false; // frames are missing
                int pos = 0;
                while (pos < _blockLen)
                {
                    int take = Math.Min(4096, _blockLen - pos);
                    int o = 0;
                    for (int i = 0; i < take; i++)
                        for (int c = 0; c < ch; c++)
                        {
                            int v = _fd.Channels[c][pos + i];
                            for (int b = 0; b < bytes; b++) chunk[o++] = (byte)(v >> (8 * b));
                        }
                    md5.Append(chunk.AsSpan(0, o));
                    pos += take;
                }
                count += _blockLen;
                if (!NextFrame()) break;
            }
            if (_si.TotalSamples > 0 && count != _si.TotalSamples) return false;
            Span<byte> digest = stackalloc byte[16];
            md5.GetCurrentHash(digest);
            return digest.SequenceEqual(_si.Md5);
        }
        finally
        {
            SeekCore(saved);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_packets is not null) _packets.Dispose();
        else if (!_leaveOpen) _stream!.Dispose();
    }
}
