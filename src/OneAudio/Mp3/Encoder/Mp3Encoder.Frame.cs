using System.Buffers.Binary;

namespace OneAudio.Mp3;

public sealed partial class Mp3Encoder
{
    private const float InvSqrt2 = 0.70710678118654752f;

    /// <summary>
    /// The nine-byte encoder field of the Info frame. Players such as ffmpeg only read the delay and padding that follow when the
    /// field starts with the format's own marker, <c>LAME</c> (the Info frame layout is the LAME tag's); the rest names this encoder.
    /// </summary>
    internal static readonly byte[] EncoderTag = "LAMEOA1.9"u8.ToArray();

    private Mp3EncLayout Lay(int type) => type == 2 ? _short : _long;

    // ------------------------------------------------------------------------------------------ blocks

    private void CodeBlock()
    {
        bool prevShort = _lastType == 2;
        int type = _sCur ? 2 : _sNext ? (prevShort ? 2 : 1) : (prevShort ? 3 : 0);
        _lastType = type;
        _types[_gr] = type;
        for (int c = 0; c < _channels; c++)
        {
            Mp3EncHybrid.Transform(_sb[c][_a2], _sb[c][_a1], type, _spec, _acc18, _acc6);
            ToCodingOrder(type, _spec, _xr[_gr][c]);
        }
        if (++_gr == _gpf)
        {
            _gr = 0;
            EncodeFrame();
        }
    }

    /// <summary>Puts the coefficients in the order the bitstream codes them and drops everything above the low-pass.</summary>
    private void ToCodingOrder(int type, ReadOnlySpan<float> spec, Span<float> xr)
    {
        if (type != 2)
        {
            spec.Slice(0, _cutLong).CopyTo(xr);
            xr.Slice(_cutLong).Clear();
            return;
        }
        xr.Clear();
        int[] shortB = Mp3Tables.ShortBands[_bandIdx];
        int line = 0;
        for (int sfb = 0; sfb < 13; sfb++)
        {
            int width = shortB[sfb + 1] - shortB[sfb];
            for (int w = 0; w < 3; w++)
                for (int i = 0; i < width; i++)
                {
                    int f = shortB[sfb] + i;
                    if (f < _cutShort) xr[line] = spec[(f / 6) * 18 + w * 6 + f % 6];
                    line++;
                }
        }
    }

    // ------------------------------------------------------------------------------------------ frames

    private void EncodeFrame()
    {
        int ch = _channels;
        double peLr = 0;
        for (int g = 0; g < _gpf; g++)
            for (int c = 0; c < ch; c++)
            {
                Mp3EncPsy.Thresholds(Lay(_types[g]), _xr[g][c], _thr[g][c], _rho, out double pe);
                _pe[g][c] = pe;
                peLr += pe;
            }

        if (_joint)
        {
            double peMs = 0;
            for (int g = 0; g < _gpf; g++)
            {
                var lay = Lay(_types[g]);
                var l = _xr[g][0]; var r = _xr[g][1];
                var m = _msXr[g][0]; var s = _msXr[g][1];
                for (int i = 0; i < 576; i++)
                {
                    m[i] = (l[i] + r[i]) * InvSqrt2;
                    s[i] = (l[i] - r[i]) * InvSqrt2;
                }
                // Noise in mid and side spreads to both outputs, so each must stay under the stricter of the two thresholds.
                for (int b = 0; b < lay.Bands; b++)
                {
                    float t = Math.Min(_thr[g][0][b], _thr[g][1][b]);
                    _msThr[g][0][b] = t; _msThr[g][1][b] = t;
                }
                peMs += Mp3EncPsy.Entropy(lay, m, _msThr[g][0]) + Mp3EncPsy.Entropy(lay, s, _msThr[g][1]);
            }
            _ms = peMs < 0.95 * peLr;
            if (_ms)
            {
                for (int g = 0; g < _gpf; g++)
                    for (int c = 0; c < 2; c++)
                    {
                        _msXr[g][c].CopyTo(_xr[g][c], 0);
                        _msThr[g][c].CopyTo(_thr[g][c], 0);
                        _pe[g][c] = Mp3EncPsy.Entropy(Lay(_types[g]), _xr[g][c], _thr[g][c]);
                    }
            }
        }
        else _ms = false;

        if (_vbr)
        {
            // Quality sets how far under the model's threshold the noise must stay; the frame then takes the smallest rate that gets there.
            float scale = (float)Math.Pow(10.0, -(VbrStrictnessDb * _quality - VbrLooseDb) / 10.0);
            for (int g = 0; g < _gpf; g++)
                for (int c = 0; c < ch; c++)
                    for (int b = 0; b < Lay(_types[g]).Bands; b++) _thr[g][c][b] *= scale;
        }

        int rateIndex, cap, pad;
        int reservoir = _unfilled;
        if (!_vbr)
        {
            rateIndex = _cbrIndex;
            (cap, pad) = NextSize(rateIndex, true);
            CodeAll(cap, reservoir, out _);
        }
        else
        {
            int lo = _vbrMin, hi = _vbrMax;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                CodeAll(FrameBytes(mid) - HeaderBytes - _sideBytes, reservoir, out double excess);
                if (excess <= _vbrTol) hi = mid; else lo = mid + 1;
            }
            rateIndex = lo;
            (cap, pad) = NextSize(rateIndex, false);
            CodeAll(cap, reservoir, out _);
        }
        Emit(rateIndex, pad, cap, reservoir);
    }

    private bool _ms;
    private const double VbrStrictnessDb = 24.0, VbrLooseDb = 8.0;

    /// <summary>Frame data capacity in bytes and padding bit of the next frame at a rate; the padding accumulator advances.</summary>
    private (int cap, int pad) NextSize(int rateIndex, bool usePadding)
    {
        int num = (_mpeg1 ? 144 : 72) * _rates[rateIndex];
        int bytes = num / _rate;
        int pad = 0;
        if (usePadding)
        {
            _padAcc += num % _rate;
            if (_padAcc >= _rate) { _padAcc -= _rate; pad = 1; }
        }
        return (bytes + pad - HeaderBytes - _sideBytes, pad);
    }

    /// <summary>Codes every granule of the frame within the bytes the frame plus the reservoir can hold.</summary>
    private void CodeAll(int cap, int reservoirBytes, out double avgExcess)
    {
        int n = _gpf * _channels;
        double mean = cap * 8.0, total = (cap + reservoirBytes) * 8.0;
        double want = 0;
        for (int g = 0; g < _gpf; g++) for (int c = 0; c < _channels; c++) want += _pe[g][c];
        double target;
        if (_vbr) target = total;
        else
        {
            double rBits = reservoirBytes * 8.0;
            // Never code below the frame size (bits left over would only be stuffed); borrow from the reservoir when the model wants more.
            target = want > mean ? Math.Min(want, mean + 0.7 * rBits) : mean;
            target = Math.Min(target, total);
        }
        double carry = 0, excess = 0;
        double sumPe = 0;
        for (int g = 0; g < _gpf; g++) for (int c = 0; c < _channels; c++) sumPe += _pe[g][c] + 1.0;
        for (int g = 0; g < _gpf; g++)
            for (int c = 0; c < _channels; c++)
            {
                double share = target * (0.2 / n + 0.8 * (_pe[g][c] + 1.0) / sumPe) + carry;
                int budget = (int)Math.Min(4095, Math.Floor(share));
                var gr = _gc[g][c];
                gr.BlockType = _types[g] == 2 ? 2 : _types[g];
                _coder.Code(gr, Lay(_types[g]), _xr[g][c], _thr[g][c], budget);
                carry = Math.Max(0, share - gr.Part23);
                excess += gr.Excess;
            }
        avgExcess = excess / (n * 576.0);
    }

    private void Emit(int rateIndex, int pad, int cap, int reservoir)
    {
        _main.Clear();
        for (int g = 0; g < _gpf; g++)
            for (int c = 0; c < _channels; c++) _coder.Write(_gc[g][c], Lay(_types[g]), _main);
        ReadOnlySpan<byte> data = _main.Finish();
        int free = reservoir + cap - data.Length;
        if (free < 0) throw new InvalidOperationException("frame overflow"); // cannot happen: budgets are capped to the frame plus the reservoir
        int stuff = free > _maxRes ? free - _maxRes : 0;

        var slot = _slots[(_head + _count) % _slots.Length];
        _count++;
        slot.Length = cap + HeaderBytes + _sideBytes;
        slot.DataStart = HeaderBytes + _sideBytes;
        slot.Filled = 0;
        WriteHeader(slot.Buf, rateIndex, pad);
        WriteSideInfo(slot.Buf.AsSpan(HeaderBytes, _sideBytes), reservoir);
        _unfilled += cap;
        Append(data);
        while (stuff > 0)
        {
            int take = Math.Min(stuff, _zeros.Length);
            Append(_zeros.AsSpan(0, take));
            stuff -= take;
        }
        _framesProduced++;
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        int off = 0;
        for (int k = 0; k < _count && off < data.Length; k++)
        {
            var s = _slots[(_head + k) % _slots.Length];
            int room = s.Cap - s.Filled;
            if (room <= 0) continue;
            int take = Math.Min(room, data.Length - off);
            data.Slice(off, take).CopyTo(s.Buf.AsSpan(s.DataStart + s.Filled));
            s.Filled += take;
            off += take;
            _unfilled -= take;
        }
        if (off < data.Length) throw new InvalidOperationException("reservoir overflow");
    }

    private void WriteHeader(Span<byte> b, int rateIndex, int pad)
    {
        WriteHeaderBytes(b, rateIndex + 1, pad, _channels == 1 ? 3 : _joint ? 1 : 0, _ms ? 2 : 0);
    }

    /// <summary>Header of ISO/IEC 11172-3 2.4.1.3: sync, ID, layer III, no CRC, bit rate, rate, padding, mode and mode extension.</summary>
    private void WriteHeaderBytes(Span<byte> b, int bitrateField, int pad, int mode, int modeExt)
    {
        b[0] = 0xFF;
        b[1] = (byte)(_mpeg1 ? 0xFB : 0xF3);
        b[2] = (byte)((bitrateField << 4) | (_rateField << 2) | (pad << 1));
        b[3] = (byte)((mode << 6) | (modeExt << 4) | 0x04); // original-media bit set
    }

    private void WriteSideInfo(Span<byte> dst, int mainDataBegin)
    {
        dst.Clear();
        var bw = new BitSpan(dst);
        bw.Put((uint)mainDataBegin, _mpeg1 ? 9 : 8);
        bw.Put(0, _mpeg1 ? (_channels == 1 ? 5 : 3) : (_channels == 1 ? 1 : 2)); // private bits
        if (_mpeg1) bw.Put(0, 4 * _channels); // scfsi: scalefactors are never shared between granules
        for (int g = 0; g < _gpf; g++)
            for (int c = 0; c < _channels; c++)
            {
                var gr = _gc[g][c];
                bw.Put((uint)gr.Part23, 12);
                bw.Put((uint)gr.BigValues, 9);
                bw.Put((uint)gr.GlobalGain, 8);
                bw.Put((uint)gr.ScalefacCompress, _mpeg1 ? 4 : 9);
                if (gr.WindowSwitching)
                {
                    bw.Put(1, 1);
                    bw.Put((uint)gr.BlockType, 2);
                    bw.Put(0, 1); // mixed_block_flag
                    bw.Put((uint)gr.TableSelect[0], 5);
                    bw.Put((uint)gr.TableSelect[1], 5);
                    bw.Put(0, 9); // subblock_gain
                }
                else
                {
                    bw.Put(0, 1);
                    bw.Put((uint)gr.TableSelect[0], 5);
                    bw.Put((uint)gr.TableSelect[1], 5);
                    bw.Put((uint)gr.TableSelect[2], 5);
                    bw.Put((uint)gr.Region0Count, 4);
                    bw.Put((uint)gr.Region1Count, 3);
                }
                if (_mpeg1) bw.Put(0, 1); // preflag
                bw.Put(0, 1);             // scalefac_scale
                bw.Put((uint)gr.Count1Table, 1);
            }
    }

    private ref struct BitSpan
    {
        private readonly Span<byte> _b;
        private int _pos;
        public BitSpan(Span<byte> b) { _b = b; _pos = 0; }
        public void Put(uint value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0) _b[_pos >> 3] |= (byte)(0x80 >> (_pos & 7));
                _pos++;
            }
        }
    }

    // ------------------------------------------------------------------------------------------ Info frame

    /// <summary>
    /// Builds the Xing/Info header frame that belongs first in the file: <c>Info</c> for constant, <c>Xing</c> for variable bit
    /// rate, with frame count, byte count, a 100-entry seek table, and the LAME-style extension recording the low-pass,
    /// <see cref="EncoderDelay"/> and padding, music length and CRCs. Decoders skip the frame; it decodes as silence otherwise.
    /// Call after <see cref="Finish"/> and after every frame has been read with <see cref="TryReadFrame"/>.
    /// </summary>
    /// <returns>A new array of <see cref="InfoFrameBytes"/> bytes.</returns>
    /// <exception cref="InvalidOperationException">The stream is not finished, or frames are still waiting to be read.</exception>
    public byte[] CreateInfoFrame()
    {
        if (!_finished) throw new InvalidOperationException("Call Finish first.");
        if (_framesReleased != _framesProduced) throw new InvalidOperationException("Read every frame with TryReadFrame first.");
        var f = new byte[InfoFrameBytes];
        WriteHeaderBytes(f, _infoBitrateIndex + 1, 0, _channels == 1 ? 3 : _joint ? 1 : 0, 0);
        int x = HeaderBytes + _sideBytes;
        (_vbr ? "Xing"u8 : "Info"u8).CopyTo(f.AsSpan(x));
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(x + 4), 0xF);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(x + 8), (uint)_framesProduced);
        long total = InfoFrameBytes + _bytesProduced;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(x + 12), (uint)Math.Min(total, uint.MaxValue));
        // Seek table: byte offset of the frame at each percent of the duration, in 1/256ths of the file.
        long cum = 0;
        int next = 0;
        long frames = _framesProduced;
        for (long i = 0; i < frames && next < 100; i++)
        {
            while (next < 100 && next * frames <= i * 100)
            {
                f[x + 16 + next] = (byte)Math.Min(255, 256 * (InfoFrameBytes + cum) / Math.Max(1, total));
                next++;
            }
            cum += _sizes[i];
        }
        while (next < 100) f[x + 16 + next++] = 255;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(x + 116), _vbr ? (uint)Math.Round((1.0 - _quality) * 100) : 0u);

        int l = x + 120;
        EncoderTag.CopyTo(f.AsSpan(l));
        f[l + 9] = (byte)(_vbr ? 3 : 1);
        f[l + 10] = (byte)Math.Min(255, Bandwidth / 100);
        f[l + 20] = (byte)Math.Min(255, (_vbr ? _rates[_vbrMin] : _rates[_cbrIndex]) / 1000);
        int delay = _framesProduced == 0 ? 0 : EncoderDelay, pad = _endPadding;
        f[l + 21] = (byte)(delay >> 4);
        f[l + 22] = (byte)(((delay & 15) << 4) | (pad >> 8));
        f[l + 23] = (byte)pad;
        int stereoMode = _channels == 1 ? 0 : _joint ? 3 : 1;
        int srcRate = _rate <= 32000 ? 0 : _rate == 44100 ? 1 : 2;
        f[l + 24] = (byte)((srcRate << 6) | (stereoMode << 2));
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(l + 28), (uint)Math.Min(total, uint.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(l + 32), _musicCrc);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(l + 34), Crc16(0, f.AsSpan(0, l + 34)));
        return f;
    }

    private double _quality;

    /// <summary>CRC-16 (polynomial 0x8005, reflected, initial value given) as used by the Info frame's two check fields.</summary>
    internal static ushort Crc16(ushort crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}
