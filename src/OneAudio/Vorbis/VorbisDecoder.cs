using OneAudio.Ogg;

namespace OneAudio.Vorbis;

/// <summary>Turns Vorbis packet streams into decoders. Register with <see cref="OneAudio.VorbisRegistryExtensions.AddVorbis"/>.</summary>
public sealed class VorbisCodec : IAudioCodec
{
    /// <summary>The shared instance.</summary>
    public static VorbisCodec Instance { get; } = new();

    private VorbisCodec() { }

    /// <inheritdoc />
    public CodecId Id => CodecId.Vorbis;

    /// <inheritdoc />
    public IAudioDecoder CreateDecoder(IPacketSource packets, AudioLimits limits) => VorbisDecoder.Create(packets, limits);
}


/// <summary>
/// Streaming Vorbis I decoder (floor types 0 and 1, residue types 0, 1 and 2, any channel count up to the limit),
/// written from the Vorbis I specification. It reads packets from an <see cref="IPacketSource"/> (normally Ogg) and
/// writes interleaved <see cref="float"/> frames; nothing is allocated per read once the headers are parsed.
/// <para>
/// <b>Output.</b> Samples are the decoder's float values with no clipping or dither, nominally in [-1, 1].
/// Channels are reordered from Vorbis order to the library's ascending speaker-bit order (for example 5.1 comes out
/// as front left, front right, centre, LFE, back left, back right) and <see cref="AudioFormat.ChannelMask"/> says so;
/// layouts without a standard mask (5 and 7 channels get one; more than 8 do not) keep stream order.
/// </para>
/// <para>
/// <b>Length and trimming.</b> The end of a link is trimmed to the granule position of its last page, as the Ogg
/// Vorbis mapping requires. <see cref="LengthFrames"/> is the sum of those granule positions, the same figure
/// libvorbis reports as the total; a damaged or truncated final packet can make the audio actually delivered shorter
/// than that figure, and reading simply ends early. A stream that starts at a non-zero granule position (a cut from
/// a longer programme) is treated as starting at zero.
/// </para>
/// <para>
/// <b>Chained files.</b> A chain is a series of independent Vorbis streams ("links"). Consecutive links with the
/// same sample rate and channel count are played as one continuous stream. A link with a different format ends
/// the stream at that point, because <see cref="Format"/> cannot change while reading; use <see cref="LinkCount"/>,
/// <see cref="GetLinkFormat"/> and <see cref="SelectRun"/> to reach the others. <see cref="LengthFrames"/> is the
/// length of the run being played. <see cref="OneAudio.Opus.OpusStreamDecoder"/> follows the same rules.
/// </para>
/// <para>
/// <b>Seeking</b> is sample-accurate: the decoder finds a page at or before the target through the container, decodes
/// from there to prime the overlap, and discards up to the target, so the result equals a linear decode. Over any
/// other seekable packet source the timestamps are too coarse for that, so a seek reads from the first packet and
/// adds up block sizes without decoding: just as exact, at a cost that grows with the target position.
/// </para>
/// </summary>
public sealed class VorbisDecoder : IAudioDecoder
{
    private static readonly int[][] ChannelOrders =
    [
        [], [0], [0, 1], [0, 2, 1], [0, 1, 2, 3], [0, 2, 1, 3, 4], [0, 2, 1, 5, 3, 4], [0, 2, 1, 6, 5, 3, 4], [0, 2, 1, 7, 5, 6, 3, 4],
    ];

    private const ChannelMask FL = ChannelMask.FrontLeft, FR = ChannelMask.FrontRight, FC = ChannelMask.FrontCenter,
        LFE = ChannelMask.LowFrequency, BL = ChannelMask.BackLeft, BR = ChannelMask.BackRight, BC = ChannelMask.BackCenter,
        SL = ChannelMask.SideLeft, SR = ChannelMask.SideRight;

    private static readonly ChannelMask[] Masks =
    [
        ChannelMask.None, FC, FL | FR, FL | FR | FC, FL | FR | BL | BR, FL | FR | FC | BL | BR,
        FL | FR | FC | LFE | BL | BR, FL | FR | FC | LFE | BC | SL | SR, FL | FR | FC | LFE | BL | BR | SL | SR,
    ];

    private readonly IPacketSource _packets;
    private readonly OggPacketSource? _ogg;
    private readonly AudioLimits _limits;
    private readonly SetupAllowance _allowance; // setup work of all links together
    private readonly bool _canSeek;
    private bool _disposed;

    // Active link.
    private VorbisSetup _setup;
    private VorbisSynthesizer _synth;
    private int[] _channelMap;
    private int _activeLink;

    // Format of every link (null when a link's identification header is unusable) and the run being played.
    private readonly AudioFormat?[] _linkFormats;
    private readonly long[] _linkOffset;      // granule position of the first decoded frame of each link (see ScanOffset); usually 0
    private long[] _runStarts = [0];         // run-relative start frame of each link in the run
    private int _runStart;
    private int _runEnd;
    private AudioFormat _format;
    private long _length;

    // Output state.
    private int _outPos;
    private int _outLen;
    private long _skipFrames;
    private long _statedEnd = long.MinValue; // the last position the link has stated so far
    private long _gpos;
    private long _pos;
    private long _silence;             // frames of silence still to deliver in place of lost pages
    private long _filled;              // silence inserted since the link or seek began
    private bool _ended;
    private bool _anchored;

    // A counting seek (SeekByCounting) that has not reached its target, -1 when none is under way. It carries on over
    // later reads when the source has no packet for the moment.
    private long _countTarget = -1;
    private long _countPosition;
    private int _countBlock;          // block size of the last packet counted, 0 before the first
    private byte[] _previous = [];    // that packet, decoded to prime the overlap once the target's packet arrives
    private int _previousLength;

    // A later link of a chain whose comment and setup headers have not all arrived.
    private VorbisSetup? _nextSetup;
    private bool _nextCommentsRead;

    private VorbisDecoder(IPacketSource packets, AudioLimits limits, VorbisSetup setup, SetupAllowance allowance)
    {
        _allowance = allowance;
        _packets = packets;
        _ogg = packets as OggPacketSource;
        _limits = limits;
        _canSeek = packets.CanSeek && _ogg is not null;
        _setup = setup;
        _synth = new VorbisSynthesizer(setup);
        _channelMap = MapFor(setup.Channels);
        _linkFormats = new AudioFormat?[_ogg?.LinkCount ?? 1];
        _linkOffset = new long[_linkFormats.Length];
    }

    internal static VorbisDecoder Create(IPacketSource packets, AudioLimits limits)
    {
        ArgumentNullException.ThrowIfNull(packets);
        ArgumentNullException.ThrowIfNull(limits);
        if (!packets.TryReadPacket(out var first) || !first.IsHeader)
            throw new AudioFormatException("The Vorbis stream does not start with a header packet.");
        var setup = VorbisSetup.ParseIdentification(first.Data, limits);
        var allowance = new SetupAllowance(limits);
        allowance.Read(first.Data.Length);
        ReadRemainingHeaders(packets, setup, limits, allowance);

        var dec = new VorbisDecoder(packets, limits, setup, allowance);
        dec._format = FormatOf(setup);
        dec._linkFormats[0] = dec._format;
        if (dec._ogg is { CanSeek: true } ogg)
        {
            // Learn each link's format and start trim from its headers, so runs of identical links can be played through.
            dec._linkOffset[0] = ScanOffset(ogg, setup);
            var previous = setup;
            for (int i = 1; i < ogg.LinkCount; i++)
            {
                ogg.SeekToLink(i);
                if (!ogg.TryReadPacket(out var p) || !p.IsHeader) continue;
                try
                {
                    var other = VorbisSetup.ParseIdentification(p.Data, limits);
                    allowance.Read(p.Data.Length);
                    ReadRemainingHeaders(packets, other, limits, allowance, previous);
                    previous = other;
                    dec._linkFormats[i] = FormatOf(other);
                    dec._linkOffset[i] = ScanOffset(ogg, other);
                }
                catch (AudioFormatException) { dec._linkFormats[i] = null; }
            }
            // Back to the first link, past its three headers (already parsed above).
            ogg.SeekToLink(0);
            for (int i = 0; i < 3; i++)
                if (!ogg.TryReadPacket(out _)) throw new AudioFormatException("The Vorbis stream is truncated.");
            dec.SelectRunCore(0);
            dec.StartLinkAt(0);
        }
        else
        {
            dec._runEnd = 0;
            dec._length = -1;
        }
        dec._activeLink = 0;
        dec._synth.Reset();
        return dec;
    }

    /// <summary>
    /// The granule position of the first frame the decoder produces for a link. Normally 0. An encoder may give the
    /// first audio page a granule position different from the audio decoded up to it (Ogg Vorbis mapping, appendix
    /// A.2): smaller means "the first samples lie before time zero, drop them" (sample-accurate cutting), larger
    /// means the stream starts at a later time. The block sizes of the packets up to that page give the decoded count
    /// without decoding anything. A position found on the page that ends the stream is the end trim of appendix A.2 and
    /// gives 0. The scan gives up after 10000 packets without a position and returns 0.
    /// </summary>
    private static long ScanOffset(OggPacketSource ogg, VorbisSetup setup)
    {
        long decoded = 0;
        int prev = 0;
        for (int count = 0; count < 10_000 && ogg.TryReadPacket(out var p); count++)
        {
            if (p.IsHeader) break;
            int n = setup.PeekBlockSize(p.Data);
            if (n == 0) continue;
            if (prev != 0) decoded += prev / 4 + n / 4;
            prev = n;
            if (p.EndFrame >= 0)
            {
                // A position on the page that ends the stream is the end trim, not a start offset: a short stream
                // that fits on one page has it as its only position, and its packets decode to more than that.
                return ogg.PacketEndsStream ? 0 : p.EndFrame - decoded;
            }
        }
        return 0;
    }

    /// <summary>Sets the position bookkeeping for decoding a link from its first audio packet.</summary>
    private void StartLinkAt(int link)
    {
        long off = _canSeek && link < _linkOffset.Length ? _linkOffset[link] : 0;
        _gpos = off;
        _statedEnd = long.MinValue;
        _anchored = _canSeek;
        _skipFrames = Math.Max(0, -off);
        _filled = 0;
    }

    private static void ReadRemainingHeaders(IPacketSource packets, VorbisSetup setup, AudioLimits limits, SetupAllowance? allowance, VorbisSetup? twin = null)
    {
        if (!packets.TryReadPacket(out var comment) || !comment.IsHeader)
            throw MissingHeader(false);
        setup.ParseComments(comment.Data, limits, allowance, packets is OggPacketSource { PacketTruncated: true });
        if (!packets.TryReadPacket(out var setupPacket) || !setupPacket.IsHeader)
            throw MissingHeader(true);
        setup.ParseSetup(setupPacket.Data, limits, allowance, twin);
    }

    private static AudioFormat FormatOf(VorbisSetup s) =>
        new(s.SampleRate, s.Channels, s.Channels < Masks.Length ? Masks[s.Channels] : ChannelMask.None);

    private static int[] MapFor(int channels)
    {
        if (channels < ChannelOrders.Length) return ChannelOrders[channels];
        var m = new int[channels];
        for (int i = 0; i < m.Length; i++) m[i] = i;
        return m;
    }

    /// <inheritdoc />
    public AudioFormat Format => _format;

    internal long Transforms => _synth.Transforms;

    /// <inheritdoc />
    public long LengthFrames => _length;

    /// <inheritdoc />
    public long PositionFrames => _pos;

    /// <inheritdoc />
    public bool CanSeek => _canSeek || (_ogg is null && _packets.CanSeek);

    /// <inheritdoc />
    public bool HasNativeIntegers => false;

    /// <summary>The encoder's vendor string from the comment header of the link being decoded.</summary>
    public string Vendor => _setup.Vendor;

    /// <summary>The user comments (<c>NAME=value</c> strings) from the comment header of the link being decoded.</summary>
    public IReadOnlyList<string> Comments => _setup.Comments;

    /// <summary>The number of links (independent streams) in the file; 1 unless the file is chained and seekable.</summary>
    public int LinkCount => _linkFormats.Length;

    /// <summary>Format of a link, or null when its identification header is unusable.</summary>
    /// <param name="link">0 to <see cref="LinkCount"/> - 1.</param>
    public AudioFormat? GetLinkFormat(int link) => _linkFormats[link];

    /// <summary>
    /// Switches to the run of consecutive same-format links that contains <paramref name="link"/> and repositions at
    /// its start. <see cref="Format"/>, <see cref="LengthFrames"/> and <see cref="PositionFrames"/> then describe that run.
    /// </summary>
    /// <param name="link">0 to <see cref="LinkCount"/> - 1.</param>
    /// <exception cref="NotSupportedException">The decoder cannot seek.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The link does not exist or its headers are unusable.</exception>
    public void SelectRun(int link)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_canSeek) throw new NotSupportedException("The stream is not seekable.");
        if ((uint)link >= (uint)_linkFormats.Length || _linkFormats[link] is null) throw new ArgumentOutOfRangeException(nameof(link));
        SelectRunCore(link);
        SeekCore(0);
    }

    private void SelectRunCore(int link)
    {
        var fmt = _linkFormats[link]!.Value;
        int s = link, e = link;
        while (s > 0 && _linkFormats[s - 1] == fmt) s--;
        while (e + 1 < _linkFormats.Length && _linkFormats[e + 1] == fmt) e++;
        _runStart = s;
        _runEnd = e;
        _format = fmt;
        var ogg = _ogg!;
        _runStarts = new long[e - s + 1];
        long cum = 0;
        for (int i = s; i <= e; i++)
        {
            _runStarts[i - s] = cum;
            cum += Math.Max(0, ogg.GetLink(i).LengthFrames - Math.Max(0, _linkOffset[i]));
        }
        _length = cum;
    }

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int ch = _format.Channels;
        int frames = destination.Length / ch;
        int written = 0;
        while (written < frames)
        {
            if (_silence > 0)
            {
                int quiet = (int)Math.Min(frames - written, _silence);
                destination.Slice(written * ch, quiet * ch).Clear();
                _silence -= quiet;
                written += quiet;
                continue;
            }
            if (_outPos >= _outLen)
            {
                if (!DecodeNext()) break;
                continue;
            }
            int n = Math.Min(frames - written, _outLen - _outPos);
            Interleave(destination.Slice(written * ch, n * ch), n, ch);
            _outPos += n;
            written += n;
        }
        _pos += written;
        return written;
    }

    private void Interleave(Span<float> dest, int n, int ch)
    {
        var pcm = _synth.Pcm;
        int pos = _outPos;
        if (ch == 1)
        {
            pcm[0].AsSpan(pos, n).CopyTo(dest);
            return;
        }
        for (int o = 0; o < ch; o++)
        {
            var src = pcm[_channelMap[o]].AsSpan(pos, n);
            int d = o;
            for (int i = 0; i < src.Length; i++, d += ch) dest[d] = src[i];
        }
    }

    /// <inheritdoc />
    public int ReadInteger(Span<int> destination) =>
        throw new NotSupportedException("Vorbis is a lossy codec and has no native integer samples.");

    /// <summary>Decodes packets until one yields audio. False at the end of the stream (or run).</summary>
    private bool DecodeNext()
    {
        _outPos = _outLen = 0;
        if (_ended) return false;
        if (_countTarget >= 0)
        {
            if (!CountToTarget()) return false;
            if (_outLen > 0) return true;
        }
        while (true)
        {
            if (_nextSetup is not null && !ContinueLink()) return false;
            // Not latched: the source may only be waiting for more data. End trimming comes from the packets themselves.
            if (!_packets.TryReadPacket(out var p)) return false;
            if (p.IsHeader)
            {
                if (!BeginLinkFromHeaders(p)) { _ended = true; return false; }
                continue;
            }
            _limits.CheckPacketBytes(p.Data.Length);
            if (!_canSeek) _allowance.Read(p.Data.Length);
            if (_ogg is { PacketFollowsEndOfStream: true }) continue;
            if (_ogg is { PacketFollowsGap: true } && _anchored && BridgeGap(p.Data))
            {
                if (_silence > 0) return true;
                continue;
            }
            if (!_synth.TryGetOutputLength(p.Data, out int frames)) continue;
            if (Emit(p, frames))
            {
                _synth.Decode(p.Data);
                return true;
            }
            _synth.Skip(p.Data);
        }
    }

    /// <summary>
    /// Handles the first packet after lost pages. The page's position and the block sizes of the packets on it say where
    /// this one ends; silence covers everything up to there, and the packet only primes the overlap. False when the
    /// positions show nothing missing.
    /// </summary>
    private bool BridgeGap(ReadOnlySpan<byte> packet)
    {
        var ogg = _ogg!;
        int prev = _setup.PeekBlockSize(packet);
        long end = ogg.PageGranule;
        if (prev == 0 || end < 0) return false;
        var at = ogg.RestOfPage;
        while (ogg.TryPeekPacket(ref at, out var next))
        {
            int n = _setup.PeekBlockSize(next);
            if (n == 0) continue;
            end -= prev / 4 + n / 4;
            prev = n;
        }
        long missing = SilenceGap.Fill(end - _gpos, _format.SampleRate, ref _filled);
        if (missing == 0) return false;
        _gpos = end;
        long skip = Math.Min(_skipFrames, missing);
        _skipFrames -= skip;
        _silence = missing - skip;
        _synth.Reset();
        _synth.Skip(packet);
        return true;
    }

    /// <summary>Applies the stream clock and the trims to the block just synthesised. False when nothing is left of it.</summary>
    private bool Emit(PacketView p, int outLen)
    {
        int front = 0;
        _gpos += outLen;
        long end = p.EndFrame;
        if (!_anchored && end >= 0 && !(_ogg?.PacketEndsStream ?? false))
        {
            // Unseekable stream: adopt the first position the container reports as the granule clock. A position
            // on the page that ends the stream is the end trim instead, as ScanOffset has it.
            _gpos = end;
            _anchored = true;
        }
        // Sound beyond both its page's position and the link's last one is not part of the stream: it is neither given out
        // nor computed. The page that ends the stream is trimmed below. Positions that fall behind one already stated are
        // damage and say nothing about where the stream ends. Nor does a lone link that states no position above 0: it is
        // badly written, and its sound is all there is to go by.
        if (_canSeek && _ogg!.StreamEndGranule < 0 && (_ogg.LinkEndGranule > 0 || _ogg.LinkCount > 1))
        {
            long last = Math.Max(_ogg.PageGranule, _ogg.LinkEndGranule);
            if (_gpos > last && last >= _statedEnd) outLen -= (int)Math.Min(_gpos - last, outLen);
        }
        if (end >= 0)
        {
            // Follow the container's clock. Ahead of us (packets were lost): just adopt it. Behind us at the last
            // page of the stream: the stream ends inside this packet's output (Ogg Vorbis mapping, appendix A.2).
            if (end < _gpos && (_ogg?.PacketEndsStream ?? true))
            {
                long trim = Math.Min(_gpos - end, outLen);
                outLen -= (int)trim;
            }
            _gpos = end;
            _statedEnd = end;
        }
        else if (_ogg?.StreamEndGranule is >= 0 and long stop && stop < _gpos && stop >= _statedEnd)
        {
            // The end trim may cover whole packets before the last one. They finish on the last page without a
            // position of their own; the clock runs on so that the last packet is cut too. A final position before one
            // already stated is damage, and takes nothing from the packets ahead of the last.
            outLen -= (int)Math.Min(_gpos - stop, outLen);
        }
        if (_skipFrames > 0)
        {
            int avail = outLen - front;
            int skip = (int)Math.Min(_skipFrames, avail);
            front += skip;
            _skipFrames -= skip;
        }
        // PacketView.DiscardEndFrames: a container-declared trim of this packet's tail, after the priming skip above.
        outLen = (int)Math.Max(0, outLen - (long)p.DiscardEndFrames);
        if (outLen - front <= 0) return false;
        _outPos = front;
        _outLen = outLen;
        return true;
    }

    /// <summary>Handles an in-band header packet: the start of the next link of a chain. False ends the run.</summary>
    private bool BeginLinkFromHeaders(PacketView first)
    {
        var d = first.Data;
        if (d.Length < 7 || d[0] != 1) return true; // a stray comment or setup header: nothing to do
        // The container numbers links from its own table. A second identification header that arrives while the
        // link is unchanged belongs to a damaged file, not to a chain: ignore it rather than restart the decoder.
        if (_ogg is not null && _ogg.CurrentLink == _activeLink) return true;
        VorbisSetup setup;
        try { setup = VorbisSetup.ParseIdentification(d, _limits); }
        catch (UnsupportedAudioFormatException) { return false; }
        // A different format ends the stream: Format cannot change while reading (see SelectRun).
        if (FormatOf(setup) != _format) return false;
        _nextSetup = setup;
        _nextCommentsRead = false;
        return true;
    }

    /// <summary>Reads the rest of a new link's headers and switches to it. False while the source has no packet.</summary>
    private bool ContinueLink()
    {
        var setup = _nextSetup!;
        while (true)
        {
            if (!_packets.TryReadPacket(out var p))
            {
                // An Ogg file read directly has no later data: it is truncated.
                if (_ogg is null) return false;
                throw MissingHeader(_nextCommentsRead);
            }
            if (!p.IsHeader) throw MissingHeader(_nextCommentsRead);
            if (_nextCommentsRead)
            {
                setup.ParseSetup(p.Data, _limits, _canSeek ? null : _allowance, _setup);
                break;
            }
            setup.ParseComments(p.Data, _limits, _canSeek ? null : _allowance, _packets is OggPacketSource { PacketTruncated: true });
            _nextCommentsRead = true;
        }
        _nextSetup = null;
        _setup = setup;
        _synth = _synth.For(setup);
        _channelMap = MapFor(setup.Channels);
        if (_ogg is not null) _activeLink = _ogg.CurrentLink;
        StartLinkAt(_activeLink);
        return true;
    }

    private static AudioFormatException MissingHeader(bool commentsRead) =>
        new(commentsRead ? "The Vorbis setup header is missing." : "The Vorbis comment header is missing.");

    /// <inheritdoc />
    public void Seek(long frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanSeek) throw new NotSupportedException("The stream is not seekable.");
        if (frame < 0 || (_length >= 0 && frame > _length)) throw new ArgumentOutOfRangeException(nameof(frame));
        if (_ogg is null) SeekByCounting(frame);
        else SeekCore(frame);
    }

    /// <summary>
    /// Seeking over a packet source other than Ogg. Its timestamps are too coarse to place Vorbis blocks to the
    /// sample, so this reads from the first packet, adding up block sizes without decoding, and starts synthesis one
    /// packet before the target. The cost grows with the target position.
    /// </summary>
    private void SeekByCounting(long frame)
    {
        _packets.SeekToFrame(-(long)_packets.PrimingFrames, out _);
        _synth.Reset();
        _outPos = _outLen = 0;
        _silence = _filled = 0;
        _pos = frame;
        _gpos = 0;
        _statedEnd = long.MinValue;
        _anchored = false;
        _skipFrames = 0;
        _ended = false;
        _nextSetup = null;
        _countTarget = frame;
        _countPosition = 0;
        _countBlock = _previousLength = 0;
        CountToTarget();
    }

    /// <summary>
    /// Counts packets up to the target of a counting seek, then decodes the block that holds it. False while the source
    /// has no packet; a later call carries on.
    /// </summary>
    private bool CountToTarget()
    {
        while (_packets.TryReadPacket(out var p))
        {
            if (p.IsHeader) continue;
            _limits.CheckPacketBytes(p.Data.Length);
            int n = _setup.PeekBlockSize(p.Data);
            if (n == 0) continue;
            long next = p.EndFrame >= 0 ? p.EndFrame : _countPosition + (_countBlock == 0 ? 0 : _countBlock / 4 + n / 4);
            if (next > _countTarget)
            {
                if (_previousLength > 0) _synth.Skip(_previous.AsSpan(0, _previousLength));
                _gpos = _countPosition;
                _anchored = _countPosition > 0;
                _skipFrames = _countTarget - _countPosition;
                _countTarget = -1;
                if (_synth.TryGetOutputLength(p.Data, out int frames))
                {
                    if (Emit(p, frames)) _synth.Decode(p.Data);
                    else _synth.Skip(p.Data);
                }
                return true;
            }
            _countPosition = next;
            if (p.EndFrame >= 0) _statedEnd = p.EndFrame;
            _countBlock = n;
            if (_previous.Length < p.Data.Length) _previous = new byte[p.Data.Length]; // bounded by the source's packet limit
            p.Data.CopyTo(_previous);
            _previousLength = p.Data.Length;
        }
        return false;
    }

    private void SeekCore(long frame)
    {
        var ogg = _ogg!;
        _outPos = _outLen = 0;
        _silence = _filled = 0;
        _pos = frame;
        _skipFrames = 0;
        _nextSetup = null;
        if (frame >= _length)
        {
            _ended = true;
            return;
        }
        _ended = false;

        // Which link of the run holds the frame? Positions inside a link count from the first frame delivered; the
        // container works in granule positions, so a link that starts at a positive granule is shifted by that much.
        int link = _runStart;
        while (link < _runEnd && _runStarts[link + 1 - _runStart] <= frame) link++;
        var info = ogg.GetLink(link);
        long t = frame - _runStarts[link - _runStart] + Math.Max(0, _linkOffset[link]);
        if (t > info.LengthFrames) t = info.LengthFrames;

        if (link != _activeLink)
        {
            ogg.SeekToLink(link);
            if (!ogg.TryReadPacket(out var first) || !first.IsHeader) throw new AudioFormatException("Vorbis headers missing in link.");
            var setup = VorbisSetup.ParseIdentification(first.Data, _limits);
            ReadRemainingHeaders(_packets, setup, _limits, null, _setup); // admitted at open
            _setup = setup;
            _synth = _synth.For(setup);
            _channelMap = MapFor(setup.Channels);
            _activeLink = link;
        }
        ogg.SeekToFrame(info.StartFrame + t, out long start);
        long startInLink = start - info.StartFrame;
        _synth.Reset();
        // No usable page (start of the link): the first packet ends at the link's first granule position.
        _gpos = startInLink == 0 ? _linkOffset[link] : startInLink;
        _statedEnd = startInLink == 0 ? long.MinValue : startInLink;
        _anchored = true;
        _skipFrames = Math.Max(0, t - _gpos);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _packets.Dispose();
    }
}
