using OneAudio.Mp3;

namespace OneAudio.Mp3
{
    /// <summary>
    /// MP3 (MPEG-1, MPEG-2 and MPEG-2.5 Layer III) as a codec over an <see cref="IPacketSource"/>: the audio of an MP4, Matroska or
    /// other container. A packet holds one or more whole frames. Registered by <see cref="OneAudio.Mp3RegistryExtensions.AddMp3"/>;
    /// raw MP3 files are read by <see cref="Mp3Decoder"/>.
    /// <para>
    /// The source's <see cref="IPacketSource.PrimingFrames"/> is all that is dropped from the start, so it has to include the
    /// decoder's own delay, as the edit lists and codec delays written for MP3 do. Seeking is sample-accurate.
    /// </para>
    /// </summary>
    public sealed class Mp3Codec : IAudioCodec
    {
        /// <summary>The shared instance.</summary>
        public static Mp3Codec Instance { get; } = new();

        private Mp3Codec() { }

        /// <inheritdoc />
        public CodecId Id => CodecId.Mp3;

        /// <inheritdoc />
        /// <remarks>The first packet must be available: its header gives the format.</remarks>
        public IAudioDecoder CreateDecoder(IPacketSource packets, AudioLimits limits)
        {
            ArgumentNullException.ThrowIfNull(packets);
            ArgumentNullException.ThrowIfNull(limits);
            try
            {
                return new Mp3PacketDecoder(packets, limits);
            }
            catch
            {
                packets.Dispose();
                throw;
            }
        }
    }

    internal sealed class Mp3PacketDecoder : IAudioDecoder
    {
        private const int PrerollFrames = 48; // as Mp3Decoder: enough to refill the bit reservoir and the filterbank memory

        private readonly IPacketSource _src;
        private readonly AudioLimits _limits;
        private readonly Mp3Layer3 _layer3 = new(Mp3FrameReader.MaxFrameBytes);
        private readonly Mp3Header _first;
        private readonly int _channels;
        private readonly int _spf;
        private readonly int _rate, _sourceRate;
        private readonly float[] _pcm, _native;
        private readonly long _prime;
        private readonly long _length;
        private byte[] _packet = [];
        private int _packetPos, _packetLen;
        private int _framesLeft;          // frames of the packet not yet decoded
        private int _discardEnd;
        private int _bufPos, _bufCount;   // in sample frames
        private long _skip;               // decoded sample frames still to drop
        private long _pos;
        private long _dropped, _tail;     // sample frames trimmed by DiscardEndFrames, before and at the end of the buffered frame
        private SourceSeek _landing;
        private bool _disposed;
        private const int FarPriming = 64; // frames

        /// <summary>Frames decoded: the measure of work tests hold reading to.</summary>
        internal long FramesDecoded { get; private set; }


        public Mp3PacketDecoder(IPacketSource packets, AudioLimits limits)
        {
            _src = packets;
            _limits = limits;
            if (!LoadPacket() || !Mp3Header.TryParse(_packet.AsSpan(0, _packetLen), out _first))
                throw new AudioFormatException("No MPEG audio frame at the start of the stream.");
            if (_first.Layer != 3)
                throw new UnsupportedAudioFormatException($"MPEG audio Layer {(_first.Layer == 1 ? "I" : "II")} is not supported; only Layer III (MP3) is.");
            _channels = _first.Channels;
            _spf = _first.SamplesPerFrame;
            _rate = _first.SampleRate;
            limits.CheckChannels(_channels);
            limits.CheckSampleRate(_rate);
            _sourceRate = packets.SampleRate > 0 ? packets.SampleRate : _rate;
            _framesLeft = CountFrames(); // the first load could not count: the format was not known yet
            Format = new AudioFormat(_rate, _channels, AudioFormat.DefaultMask(_channels));
            _pcm = new float[_spf * _channels];
            _native = new float[_spf * 2];
            _prime = ToOutput(Math.Max(0, packets.PrimingFrames));
            _skip = _prime;
            _length = packets.LengthFrames < 0 ? -1 : ToOutput(packets.LengthFrames);

            // As for AAC: an edit list that cuts away far more than it keeps is sought past, not decoded.
            if (_prime > FarPriming * (long)_spf && _length >= 0 && _length < _prime && _src.CanSeek) Seek(0);
        }

        public AudioFormat Format { get; }

        public long LengthFrames => _length;

        public long PositionFrames => _pos;

        public bool CanSeek => _src.CanSeek;

        public bool HasNativeIntegers => false;

        private long ToOutput(long sourceFrames) => (long)((Int128)sourceFrames * _rate / _sourceRate);

        private long ToSource(long frames) => (long)((Int128)frames * _sourceRate / _rate);

        private bool LoadPacket()
        {
            PacketView packet;
            do
            {
                if (!_src.TryReadPacket(out packet)) return false;
            }
            while (packet.IsHeader);

            _limits.CheckPacketBytes(packet.Data.Length);
            if (_packet.Length < packet.Data.Length) _packet = new byte[packet.Data.Length];
            packet.Data.CopyTo(_packet);
            _packetLen = packet.Data.Length;
            _packetPos = 0;
            _discardEnd = packet.DiscardEndFrames;
            _framesLeft = _spf == 0 ? 0 : CountFrames();
            return true;
        }

        // The frame at an offset of the packet: its header and length. False when there is no whole frame of this stream there.
        private bool FrameAt(int at, out Mp3Header header, out int length)
        {
            length = 0;
            if (!Mp3Header.TryParse(_packet.AsSpan(at, _packetLen - at), out header) || !header.IsCompatibleWith(_first)) return false;
            // A free-format frame does not state its length: it is the rest of the packet.
            length = header.IsFreeFormat ? _packetLen - at : header.FrameBytes;
            return length >= header.HeaderBytes + header.SideInfoBytes && length <= Math.Min(_packetLen - at, Mp3FrameReader.MaxFrameBytes);
        }

        // A packet without a whole frame stands for one frame, decoded as silence, so that positions after it stay right.
        private int CountFrames()
        {
            int frames = 0;
            for (int at = 0; at < _packetLen && FrameAt(at, out _, out int length); at += length) frames++;
            return Math.Max(1, frames);
        }

        // Decodes the next frame into the buffer. False when the source has no packet.
        private bool Fill()
        {
            while (_framesLeft == 0)
            {
                if (!LoadPacket()) return false;
            }

            if (!FrameAt(_packetPos, out var h, out int length))
            {
                _layer3.Reset();
                _pcm.AsSpan().Clear();
            }
            else
            {
                var frame = _packet.AsSpan(_packetPos, length);
                if (h.Channels == _channels) _layer3.DecodeFrame(h, frame, _pcm);
                else
                {
                    // A mono/stereo switch mid-stream: the output format is fixed.
                    _layer3.DecodeFrame(h, frame, _native);
                    if (_channels == 2) for (int i = 0; i < _spf; i++) _pcm[2 * i] = _pcm[2 * i + 1] = _native[i];
                    else for (int i = 0; i < _spf; i++) _pcm[i] = (_native[2 * i] + _native[2 * i + 1]) * 0.5f;
                }

                _packetPos += length;
            }

            _framesLeft--;
            FramesDecoded++;
            // DiscardEndFrames trims the end of the packet's audio, which may reach back over several frames.
            long after = (long)_framesLeft * _spf;
            int keep = (int)Math.Clamp(_spf - Math.Max(0, ToOutput(_discardEnd) - after), 0, _spf);
            int skip = (int)Math.Min(_skip, keep);
            _skip -= skip;
            _bufPos = skip;
            _bufCount = keep;
            _tail = _spf - keep;
            return true;
        }

        public int Read(Span<float> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int want = destination.Length / _channels;
            int got = 0;
            while (got < want)
            {
                if (_length >= 0 && _pos + _dropped >= _length) break;
                if (_bufPos >= _bufCount)
                {
                    _dropped += _tail;
                    _tail = 0;
                    if (!Fill()) break;
                    continue;
                }

                int n = Math.Min(want - got, _bufCount - _bufPos);
                if (_length >= 0) n = (int)Math.Min(n, _length - _pos - _dropped);
                _pcm.AsSpan(_bufPos * _channels, n * _channels).CopyTo(destination[(got * _channels)..]);
                _bufPos += n;
                got += n;
                _pos += n;
            }

            return got;
        }

        public int ReadInteger(Span<int> destination) => throw new NotSupportedException("MP3 is a lossy format; use Read for float samples.");

        public void Seek(long frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_src.CanSeek) throw new NotSupportedException("The source is not seekable.");
            ArgumentOutOfRangeException.ThrowIfNegative(frame);
            if (_length >= 0) ArgumentOutOfRangeException.ThrowIfGreaterThan(frame, _length);

            long lead = (long)PrerollFrames * _spf;
            long lowest = -(long)_src.PrimingFrames;
            long grid = Math.Max(1, ToSource(_spf));
            long want = Math.Max(frame - lead, -_prime);
            long wantSource = want <= -_prime ? lowest : Math.Max(lowest, ToSource(want));
            long start = -_prime;
            bool landed = false;
            // A few tries, stepping further back: a source need not land early enough.
            for (long step = grid; step <= 8 * grid; step *= 2)
            {
                if (!_landing.TryLand(_src, wantSource, lowest, grid, _sourceRate, out long at)) break;
                start = at <= lowest ? -_prime : ToOutput(at);
                landed = start <= -_prime || frame - start >= lead;
                if (landed || wantSource <= lowest) break;
                wantSource = Math.Max(lowest, wantSource - step);
            }

            _packetPos = _packetLen = 0;
            _framesLeft = 0;
            if (!landed)
            {
                // The source cannot say where it is: start from its first packet and count up to the pre-roll.
                _src.SeekToFrame(lowest, out _);
                start = -_prime;
                while (LoadPacket() && frame - start - lead >= (long)_framesLeft * _spf)
                {
                    start += (long)_framesLeft * _spf;
                    _framesLeft = 0;
                }
            }

            _layer3.Reset();
            _skip = Math.Max(0, frame - start);
            _bufPos = _bufCount = 0;
            _dropped = _tail = 0;
            _pos = frame;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _src.Dispose();
        }
    }
}
