namespace OneAudio;

/// <summary>Bounds on the silence that stands in for lost pages, so that a granule position cannot ask for endless output.</summary>
internal static class SilenceGap
{
    /// <summary>The frames of silence to insert for a gap of <paramref name="missing"/> frames; 0 when it is not a plausible loss.</summary>
    /// <param name="missing">Where the next audio belongs, less where the decoder is.</param>
    /// <param name="rate">The sample rate.</param>
    /// <param name="filled">Silence inserted so far in this stream or link; updated.</param>
    public static long Fill(long missing, int rate, ref long filled)
    {
        // A minute in one gap and an hour in one stream are far beyond what losses of a real file amount to.
        if (missing <= 0 || missing > 60L * rate || filled > 3600L * rate - missing) return 0;
        filled += missing;
        return missing;
    }
}
