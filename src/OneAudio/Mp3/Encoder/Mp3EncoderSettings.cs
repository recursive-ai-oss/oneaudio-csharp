namespace OneAudio.Mp3;

/// <summary>How <see cref="Mp3Encoder"/> spends bits.</summary>
public enum Mp3RateControl
{
    /// <summary>
    /// Constant bit rate: every frame has the size of <see cref="Mp3EncoderSettings.Bitrate"/> (the frame padding bit is used at
    /// 22.05 and 44.1 kHz so the average is exact). A bit reservoir lets demanding frames borrow from earlier ones.
    /// </summary>
    Cbr = 0,

    /// <summary>
    /// Variable bit rate: each frame uses the smallest standard bit rate (between <see cref="Mp3EncoderSettings.MinBitrate"/> and
    /// <see cref="Mp3EncoderSettings.MaxBitrate"/>) at which the encoder's noise model is satisfied to the degree
    /// <see cref="Mp3EncoderSettings.VbrQuality"/> asks for. The file carries a Xing header with a seek table.
    /// </summary>
    Vbr = 1,
}

/// <summary>Settings of an <see cref="Mp3Encoder"/>. All properties are init-only; the defaults give constant bit rate at 64 kbit/s per channel (at most the format's largest rate) with an automatic bandwidth and joint stereo.</summary>
public sealed record Mp3EncoderSettings
{
    /// <summary>
    /// Bits per second for the whole stream, one of the standard Layer III rates: 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192,
    /// 224, 256 or 320 kbit/s at 32, 44.1 and 48 kHz; 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144 or 160 kbit/s at 16,
    /// 22.05 and 24 kHz. Default 0: 64 kbit/s per channel, limited to the largest rate of the format (mono 24 kHz: 64 kbit/s;
    /// stereo 44.1 kHz: 128 kbit/s; stereo 24 kHz: 128 kbit/s). Ignored by <see cref="Mp3RateControl.Vbr"/>.
    /// </summary>
    public int Bitrate { get; init; }

    /// <summary>Rate control. Default <see cref="Mp3RateControl.Cbr"/>.</summary>
    public Mp3RateControl RateControl { get; init; } = Mp3RateControl.Cbr;

    /// <summary>
    /// For <see cref="Mp3RateControl.Vbr"/>: quality from 0 (smallest files) to 1 (largest). The encoder measures, per frame, how far
    /// its own quantization noise exceeds what its psychoacoustic model allows and takes the smallest bit rate that keeps the
    /// average excess within a tolerance that shrinks from 6 dB at 0 to 0 dB at 1. Default 0.5.
    /// </summary>
    public double VbrQuality { get; init; } = 0.5;

    /// <summary>For <see cref="Mp3RateControl.Vbr"/>: smallest bit rate a frame may use. Default 0: the format's smallest (32 kbit/s at 32 to 48 kHz, 8 kbit/s at 16 to 24 kHz).</summary>
    public int MinBitrate { get; init; }

    /// <summary>For <see cref="Mp3RateControl.Vbr"/>: largest bit rate a frame may use. Default 0: the format's largest (320 or 160 kbit/s).</summary>
    public int MaxBitrate { get; init; }

    /// <summary>
    /// Low-pass frequency in Hz; lines above it are not coded. Default 0: chosen from the bit rate per channel (about 7.5 kHz at
    /// 24 kbit/s, 10 kHz at 32, 14 kHz at 48, 16 kHz at 64, 19 kHz at 96), never above 97 % of the Nyquist frequency.
    /// </summary>
    public int Bandwidth { get; init; }

    /// <summary>Stereo only: let each frame choose between left/right and mid/side coding (joint stereo, default true). False always codes left and right.</summary>
    public bool JointStereo { get; init; } = true;

    /// <summary>Allow short blocks at transients (default true). Off, attacks smear (pre-echo) but every block is long.</summary>
    public bool ShortBlocks { get; init; } = true;
}

/// <summary>One MPEG audio frame of an <see cref="Mp3Encoder"/>.</summary>
/// <param name="Data">The frame bytes, header included. Valid until the next call that writes to or finishes the encoder.</param>
/// <param name="Index">Zero-based frame number (the Info/Xing frame is not counted).</param>
/// <param name="Duration">Samples per channel the frame decodes to: 1152 (MPEG-1) or 576 (MPEG-2).</param>
public readonly record struct Mp3Packet(ReadOnlyMemory<byte> Data, long Index, int Duration);
