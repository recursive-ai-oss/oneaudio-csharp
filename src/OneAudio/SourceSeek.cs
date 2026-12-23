// Copyright (c) Recursive AI, LLC. MIT OR Apache-2.0.
namespace OneAudio;

/// <summary>
/// Positions a packet source for a codec whose packets all start on a multiple of a fixed number of frames, and
/// checks where the source landed before believing it. Containers can report positions on a timeline that starts
/// late (a delayed audio track), round them to their timestamp unit, or not know them at all. Packet timestamps,
/// taken relative to the first packet's, are trusted before the position the source reports.
/// All positions are in the source's frames.
/// </summary>
internal struct SourceSeek
{
    private long _shift;     // added to a target to get the position to ask the source for
    private long _firstTime; // timestamp of the first packet
    private bool _asked;

    /// <summary>
    /// Seeks <paramref name="source"/> to <paramref name="want"/>. False when the landing position cannot be
    /// used: the source must then be rewound to <paramref name="lowest"/> and the packets counted from there.
    /// </summary>
    /// <param name="source">The packet source.</param>
    /// <param name="want">Target position.</param>
    /// <param name="lowest">Position of the first packet of the media (minus the priming).</param>
    /// <param name="grid">Every packet starts a whole number of these after <paramref name="lowest"/>.</param>
    /// <param name="rate">Source frames per second.</param>
    /// <param name="start">Position at which the next packet read begins.</param>
    public bool TryLand(IPacketSource source, long want, long lowest, long grid, long rate, out long start)
    {
        // A request for the start needs no report: the next packet is the first one by definition.
        if (want <= lowest)
        {
            source.SeekToFrame(lowest, out _);
            start = lowest;
            return true;
        }

        long tolerance = rate / 1000 + 1; // containers round timestamps to as much as a millisecond
        long length = source.LengthFrames;
        int scale = source.TimeScale;
        bool haveOrigin = _asked;
        if (!_asked)
        {
            // Where the source puts the first packet shows whether its timeline starts late.
            source.SeekToFrame(lowest, out long origin);
            bool peeked = scale > 0 && TryPeekTime(source, out _firstTime);
            if (peeked)
                _shift = Math.Max(0, Frames(_firstTime, rate, scale));
            else if (Known(origin, lowest - tolerance, length) && origin - lowest > tolerance)
                _shift = origin - lowest;
            // A source still waiting for its first packet is asked again at the next seek.
            _asked = haveOrigin = peeked || scale <= 0;
        }

        start = lowest;
        if (want > long.MaxValue - _shift) return false;
        long ask = want + _shift;
        if (length >= 0) ask = Math.Min(ask, Math.Max(lowest, length - 1));
        source.SeekToFrame(ask, out long reported);

        long at;
        long time = 0;
        bool timed = haveOrigin && scale > 0 && TryPeekTime(source, out time) && (time != 0 || _firstTime != 0);
        if (scale > 0) source.SeekToFrame(ask, out _); // give back the packet just looked at
        if (timed)
        {
            Int128 position = (Int128)lowest + Frames(time, rate, scale) - Frames(_firstTime, rate, scale);
            if (position < lowest - tolerance || position > (Int128)want + tolerance) return false;
            at = (long)position;
        }
        else
        {
            if (!Known(reported, lowest - tolerance, length)) return false;
            at = reported - _shift;
            if (at < lowest - tolerance || at - tolerance > want) return false;
        }

        long whole = lowest + (Math.Max(0, at - lowest) + grid / 2) / grid * grid;
        start = Math.Abs(whole - at) <= tolerance ? whole : at;
        return true;
    }

    private static bool TryPeekTime(IPacketSource source, out long time)
    {
        while (source.TryReadPacket(out var packet))
        {
            if (packet.IsHeader) continue;
            time = packet.Timestamp;
            return true;
        }
        time = 0;
        return false;
    }

    private static long Frames(long time, long rate, int scale) =>
        (long)Int128.Clamp((Int128)time * rate / scale, long.MinValue / 4, long.MaxValue / 4);

    // Sources report the track length (or -1 when that is unknown too) for a landing whose time they do not know.
    private static bool Known(long position, long min, long length) =>
        position >= min && position < 1L << 62 && (length >= 0 ? position < length : position != -1);
}
