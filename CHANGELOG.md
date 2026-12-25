# Changelog

All notable changes to `RecursiveAI.OneAudio` are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [Semantic Versioning](https://semver.org/) once 1.0.0 is released. Until then, every `0.x` release may change the API.

## [Unreleased]

### Added

- `DeviceStreamOptions.Purpose` (`AudioStreamPurpose`: `Game`, the default and the behaviour so far; `Music`; `Movie`). On
  Android, `Music` and `Movie` mark the stream as media and leave out the low-latency path; other systems ignore it.

### Fixed

- **A suspended device no longer wakes its thread every 5 ms.** While suspended, by the program or the system, the thread
  blocks until `Resume`, `SelectDevice`, `Dispose` or a notification from the backend. A backend that cannot notify a change
  of the default device (ALSA, AAudio) is asked when the device resumes. An input with no device to open wakes only to try
  again.
- **Android: opening sound off the main thread could stall the app for a minute or more.** .NET 10 for Android (seen with
  CoreCLR) resolves each imported system function first used on another thread by way of the main thread, and waits seconds for
  each when the main thread is blocked, for instance on the thread that is opening the stream (dotnet/android issue 12826).
  The AAudio backend no longer imports any function: it looks them up by name, so nothing waits on the main thread.
- **Android on arm64: the program ended at the first sound** when .NET ran it with CoreCLR (a segmentation fault in the system's
  audio library, at its first call into the library). The AAudio backend no longer gives AAudio any callback: a thread of its own
  writes and reads with AAudio's blocking calls, and a disconnect is learned from their results. The output buffer holds one block
  more than before, so latency is a few milliseconds higher.
- **Android: after `Discard` the position stood still, longer with every one** (about a tenth of a second more each time),
  where the device's timestamps leave out the frames thrown away.

## [1.11.1] - 2026-12-24

### Security

Small crafted files could keep the library busy for seconds or minutes. Please update if you open files you do not control.

- **Sound that a file cuts away was decoded in full**, in 1.11.0 and earlier, so that a small crafted file could cost
  much work and give out little or nothing: Opus links and tails cut by their positions, Vorbis packets that follow the
  end of their stream or lie beyond the position it ends at, AAC and MP3 cut by an edit list far longer than what it
  keeps, and FLAC frames a container cuts away whole.
- **A crafted MP4 file whose sample table points many samples at the same bytes** could cost far more reading and decoding
  than its size, in 1.11.0 and earlier. Such a file now fails with `AudioFormatException` once the samples read add up
  to more than twice the part of the file they reach into, plus 64 KiB.
- **Seeking in a FLAC file could take seconds for a small file**, in 1.11.0 and earlier: it decoded everything before
  the target when the file does not state its length (some live captures) or its seek table has points far apart, and
  tried every frame of a file full of damaged ones. A damaged frame now costs only the reading of it. Such seeks now
  search the file, give up a search that keeps failing, and in Ogg FLAC no longer decode the frames passed over.
- **A small Ogg Vorbis file could keep the decoder busy for a long time** (tens of seconds for a few kilobytes), in 1.11.0
  and earlier: it decoded in full the sound that the file's positions cut away, and worked out spectra that were empty.
  Both are now left out, and floor type 0 and channel coupling are faster. A file
  whose positions are right gives the same samples as before. In a seekable file whose positions stop advancing while its
  sound goes on, the sound past the last of them is no longer given out.

### Fixed

- **HE-AAC lost its high frequencies after a seek** in streams that do not begin with an SBR header, such as recordings
  cut out of a longer stream, and could keep the settings of another part of a stream that changes them. A seek now
  takes the header in force at the target from the access units before it.
- **Ogg Vorbis end trimming stopped at the last packet.** A final granule position that cuts several packets now ends
  the stream there, also before the next link of a chained file, and a non-seekable stream whose only position is on
  the last page is trimmed too. In 1.11.0 and earlier.
- **Opus and MP3 files written from input that had to be resampled** could be one sample longer than the input: 132,300 frames
  at 44.1 kHz made an Opus file of 144,001 samples. They now hold the input's length at the output rate, rounded.

## [1.11.0] - 2026-12-24

### Added

- **`AudioOutputDevice.Discard()`** throws away audio queued on the device and not yet heard, for an immediate seek. `FramesPlayed`
  moves over the discarded frames and `DeviceCounters.DiscardedFrames` counts them. It works with ALSA, WASAPI and AAudio; with
  CoreAudio it returns false and the queued audio plays out. `IOpenDevice.Discard` lets other backends support it, and
  `ManualBackend.CanDiscard` acts as one that cannot.

### Fixed

- **Ogg FLAC files with a picture or comment block larger than `MaxPacketBytes`** (4 MiB by default) were refused. They now play,
  without it.
- **Ogg Vorbis and Opus files with large embedded cover art** (a comment header over 1 MiB) were refused. They now play. Comments
  larger than `MaxMetadataBytes` are not read, so `VorbisDecoder.Comments` is empty for them, and a comment header larger than
  `MaxPacketBytes` is returned by `OggPacketSource` cut to that length.
- **Ogg Opus streams whose first audio page has an impossible position** (less than the samples on it, or a whole stream shorter
  than its pre-skip) were played. They are invalid (RFC 7845 section 4.5) and are now refused; such a later link of a chained
  file ends the audio before it.
- **Chained Ogg Opus: a link without a proper `OpusTags` header** was played beyond `LengthFrames`, or failed with "Invalid Opus
  packet". The audio now ends normally before it.

## [1.10.0] - 2026-12-23

### Security

- **A small crafted Ogg Vorbis file could take very long to open and use a lot of memory.** Affected: every earlier version (0.1.0-alpha.5 and
  1.0.0 to 1.9.1). The same was possible with Ogg FLAC read from a stream that cannot seek. The work is now limited by the size of the file.
  Please update if you open files you do not control.

### Added

- **`OpusDecoder(int sampleRate, int channels, AudioLimits limits)`**.
- **MP3 from a container** (`Mp3Codec`, registered by `AddMp3`): MP3 packets from an `IPacketSource`, such as the audio track of an
  MP4 or video file, decode and seek to the exact sample. `IPacketSource.PrimingFrames` is all that is trimmed from the start.
- **Pitch-preserving time stretch** (`OneAudio.TimeStretching.TimeStretcher`, `TimeStretcherOptions`): changes the playback speed of a stream of interleaved float audio from 1/16 to 16 times without changing its pitch (waveform similarity overlap-add; best from 0.5 to 2 times). The rate can change while running; at exactly 1 the output is the input; every output frame maps to a source position, for use as a playback clock; channels are cut together so they stay in phase; attacks such as consonant bursts and drum hits, where detected, are kept whole and not repeated; processing does not allocate.

### Changed

- Package validation compares against 1.9.1.

### Fixed

- **More limits apply:** `MaxPacketBytes` to Vorbis audio packets; `MaxMetadataBytes` to the Opus identification header and the
  AAC configuration; `MaxSetupBytes` to the Opus stream decoder's buffers. `AudioLimits` now says what each one counts.
- **Chained Vorbis files whose links have the same setup header** share what it decodes to, so opening and playing them allocates less.
- **Ogg page checksums are several times faster**, which matters for damaged files full of false page headers.
- **Limits now apply where documented:** `MaxPacketBytes` to AAC, AMR, MP3 files and FLAC frames and packets; `MaxMetadataBytes`
  to FLAC STREAMINFO and the Vorbis setup header; `MaxSetupBytes` to FLAC frame buffers.
- **A lost or damaged Ogg page leaves silence in its place** (Vorbis, Opus), so the audio that follows keeps its position and a file delivers its stated length. It was played early by the length of the loss.
- **Opus: a stream whose granule positions start late** (cut from a longer one, RFC 7845 section 4.5) no longer counts that offset in `LengthFrames`, and its end is trimmed and its seeks land correctly. Chained files are handled link by link.
- **Ogg FLAC with an unknown header packet count** (0, RFC 9639 section 10.1) is read; it was refused.
- **A Vorbis residue whose class book has too few entries** (Vorbis I, section 8.6.1) is refused when the stream is opened.
- **Decoder setup in chained streams is bounded** in proportion to the bytes read (see `AudioLimits.MaxSetupBytes`), and links of
  the same shape share their buffers.
- **Decoders carry on when a packet source that ran out has packets again.** A source that is still receiving data may return false from `IPacketSource.TryReadPacket` and deliver more later: the Opus, Vorbis and Ogg FLAC decoders stayed ended after the first false, and they now ask again on the next read. A seek that runs out of packets before reaching its target (Ogg FLAC, AMR, Vorbis over another packet source) is completed by later reads instead of being cut short. The output is the same as an uninterrupted decode. Creating a decoder still needs the header packets (and, for AAC, the access units it probes) to be there.
- **The first HE-AAC stream of a process could allocate during steady decoding**, about 1 KB, once, at the first header change that
  used a table not yet built.
- **A device `Start` that failed in a browser left `Dispose` throwing.** Where the runtime cannot start threads, `Start` now throws a
  `PlatformNotSupportedException` that says to use a manual backend, the device stays unstarted, and `Dispose` is safe.
- **MP3 with a damaged frame header** also lost the intact frame before it, and everything after came early. The intact frame
  is now kept and silence stands in for what is lost.
- **MP3 files that change sampling rate or MPEG version** (two files joined) lost the last frame of the first part and ended
  without an error. `Read` now returns all of the first part and then throws `UnsupportedAudioFormatException`.
- **MP3 with an APE tag that has only a footer** lost its last frame.
- **ADTS files with damage or tags between frames** ended reading with an error at open. ID3 and APE tags are now passed over
  wherever they stand; reading goes on after damage, with the lost frames kept as time: `AacDecoder` reports the damage, or with
  `ConcealErrors` conceals it.
- **ADTS frames with several raw data blocks** were refused.
- **A large ID3v2 tag in front** (more than the bytes used to recognise a file) left ADTS and FLAC files unrecognised by
  `AudioDecoder.Open`, and `FlacDecoder.Open` did not accept a FLAC stream behind a tag of any size.
- **A FLAC file with a missing frame** (or an Ogg FLAC file with a lost page) played the later audio early. Silence now stands in for the frames that are missing.
- **A FLAC file cut between two frames** ended without an error. Everything that is there is returned, then `Read` throws
  `AudioFormatException`, as for a file cut inside a frame.
- **FLAC channel masks** (`WAVEFORMATEXTENSIBLE_CHANNEL_MASK`) of 0, with side speakers or with fewer speakers than
  channels were ignored in favour of the default layout.
- **Ogg Opus: a packet of no bytes** replaced the sound that followed it. It is now passed over.
- **Ogg Opus end trimming** longer than the last packet was only partly applied; it now covers the whole last page.
- **AAC noise substitution** used related noise in neighbouring frames, which left some low bands up to 0.3 dB too quiet. AAC
  files that use it decode to different (equally valid) noise than before.
- **HE-AAC v2 after a seek** could have the wrong stereo image until the stream sent its parametric stereo settings again. A
  seek now decodes further back first.
- **AAC configs that declare `sbrPresentFlag` 0** were upsampled to twice the rate all the same when the stream carried SBR data.
- **HE-AAC: a nearly silent high band got the wrong gain**, which could carry into the loud sound that followed. All SBR and
  parametric stereo conformance streams are now within the accuracy limit.
- **An ID3v2 tag over `MaxMetadataBytes`** (large cover art) made MP3, ADTS and FLAC files fail to open. A tag that is only
  skipped is no longer held to the limit.

## [1.9.1] - 2026-12-21

Seek fixes for audio read through an `IPacketSource`, such as the audio track of a video file. No API changes. `RecursiveAI.OneAudio.Devices` changes only its version number.

### Fixed

- **`AacDecoder.Seek` could loop forever** on a valid file, for example a Matroska file (timestamps in whole milliseconds), or when the packet source did not know where it had landed. It now always returns: if the landing position cannot be used it reads from the first packet and counts.
- **Seeks landed in the wrong place** when the source's timeline starts late (an audio track that begins after the video) or does not count the encoder delay: AAC landed early, and Opus landed early in longer files. Packet timestamps relative to the first packet's are now used when the source has them. The same code now serves AMR, which failed such seeks with `AudioFormatException`, and Opus over a source reporting exact positions, which landed one packet late.
- **Vorbis could not seek over a packet source other than Ogg** (`CanSeek` was false). It now seeks to the exact sample. The cost grows with the target position, because the packets before it are read (not decoded).

## [1.9.0] - 2026-12-08

`RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Added

- **MP3 encoder** (`Mp3Encoder`, `Mp3FileWriter`, `Mp3EncoderSettings`, `Mp3RateControl`, `AudioFileFormat.Mp3`, `TranscodeOptions.Mp3`, `.mp3` in `Audio.Transcode`): Layer III for MPEG-1 at 32/44.1/48 kHz and MPEG-2 at 16/22.05/24 kHz, mono and stereo; CBR with a bit reservoir and VBR; per-frame left/right or mid/side; short blocks; Info/Xing header with encoder delay and padding, so FFmpeg and mpg123 decode back exactly the input length. Not included: MPEG-2.5 output, intensity stereo, scfsi, mixed blocks, preflag, scalefac_scale, CRC protection, ID3 tags. Other input rates are resampled to the next MP3 rate by the file writer. Against LAME 3.101 (ViSQOL v3 audio mode, files not used for tuning): speech at 48 and 64 kbit/s CBR scores 4.50 and 4.64 against LAME's 4.54 and 4.60, and VBR at 58 kbit/s scores 4.64 against LAME V6's 4.60 at 60 kbit/s; music is behind, at 128 kbit/s CBR 4.19 against 4.50 and at about 110 kbit/s VBR 4.12 against 4.35 for LAME V5 at 108 kbit/s.

### Fixed

- **`AudioMixer.Play` clamps the starting conversion ratio** to `ConverterMinRatio`..`ConverterMaxRatio` as `SetPitch` does, where it used to throw `ArgumentOutOfRangeException`.

## [1.8.0] - 2026-11-28

### Added

- **`PlayParams.StartOffsetFrame`** starts a clip voice partway in, in source frames and before any resampling, so beds can start at different positions without copying the clip. In a loop an offset at or past the loop end wraps into the loop body; on a one-shot an offset at or past the end plays nothing; a negative offset or a non-zero offset on a streaming source throws. `RecursiveAI.OneAudio.Devices` changes only its version number.

## [1.7.2] - 2026-11-02

FLAC now works on browser-wasm, plus documentation and default fixes. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Fixed

- **FLAC encoding and MD5 verification threw on browser-wasm**, where `System.Security.Cryptography` MD5 is not available. `FlacEncoder`, `FlacPacketEncoder` and `FlacDecoder.VerifyMd5` now use a small managed MD5 (RFC 1321) on every platform: one code path, the same bytes everywhere, no allocation per block. Output is byte-identical to before. The browser check (`tools/wasm-alloc-check`) now also encodes and verifies a FLAC file.
- **Documentation.** `AudioCodecRegistry.Add` no longer says earlier registrations are tried first: formats with a start-of-file signature are asked first, then weak-signature ones (raw MP3), and registration order only breaks ties. The open-probe cost for AAC now reads: HE-AAC about 0.1 to 0.6 ms (SBR shows in the first frames), AAC-LC without SBR about 8 ms per 100 kB (all 256 units are read). `TranscodeResult.Input.BitsPerSample` is documented as 0 for lossy sources (Ogg Vorbis, Opus, MP3, AAC).

### Changed

- **`Mp4AudioWriter.FastStart` now defaults to true**, matching `TranscodeOptions.FastStart`: a file that plays while it downloads is what nearly every caller wants, and the cost is one extra pass at `Finish`. Set it false to keep `moov` last as in 1.7.0 and 1.7.1. On a stream that cannot be read the default falls back to `moov` last without an exception; setting `FastStart = true` explicitly on such a stream still throws `ArgumentException`.

## [1.7.1] - 2026-11-02

Fixes to the AAC encoder, the MP4 writer and the transcode result. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Fixed

- **`AacRateControl.Abr` now differs from `Cbr`.** The ABR reservoir was capped at the same size as CBR's at 96 kbit/s and above, so both modes produced identical bytes. ABR now follows the material's perceptual entropy with a reservoir of about eight blocks that is not bounded by the per-block limit; block sizes vary much more than with CBR (on a test of easy and hard halves, the relative spread of unit sizes was 0.30 against 0.13) while the file still averages the target within 5 %. At 128 kbit/s stereo on five held-out SQAM excerpts the ViSQOL MOS-LQO was 4.673 at 127.2 kbit/s for ABR against 4.672 at 127.9 for CBR; CBR output is unchanged.
- **`TranscodeResult.Input`** described a lossy output (`NativeType` Lossy, `BitsPerSample` 0) for AAC. It now describes the source's own sample type and bit depth, with the sample rate and channels after any conversion.
- **Documentation.** The `AacEncoder` XML doc said the encoder has no PNS (it has: on by default, `NoiseSubstitution`) and cited TS 26.403 for the model (the floating-point reference encoder of TS 26.410 was the source). The README claimed our decode of the encoder's M4As gives the same samples as ffmpeg's; it does so to about 1e-7 outside noise-substituted bands, which match in energy but not sample by sample because each decoder generates its own noise. `NoiseSubstitution = false` turns noise substitution off, so no band depends on a decoder's own noise generator.

### Added

- **`Mp4AudioWriter.FastStart`** writes `moov` before the media data, so progressive playback can start before the download ends. The data is moved forward once inside the stream (one extra pass, 1 MiB of memory; the stream must be readable). **`TranscodeOptions.FastStart`** (default true) applies it to `.m4a`/`.mp4` output from `Audio.Transcode`; set it false for the old layout. Transcoding to a file now opens it for read and write.

## [1.7.0] - 2026-11-02

Packet-level encoders for building audio into other containers, and AAC-LC encoding. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Added

- **`AacEncoder`**: an AAC-LC encoder for mono and stereo at 8000 to 48000 Hz. PCM in, raw access units out (`AacPacket`: bytes, index, timestamp, duration), plus the two-byte `AudioSpecificConfig` for an MP4 `esds` box; optional ADTS framing. Constant (with a bit reservoir), average and variable bit rate; long and short blocks with start and stop windows, per-band mid/side, perceptual noise substitution for bands above 4 kHz that would decode as holes, a Bark-scale threshold model and an exact bit-counting rate loop. No TNS, intensity stereo, LTP or SBR. `PrimingFrames` (1024) and `EndPaddingFrames` give a container what it needs for an edit list or `iTunSMPB`. Encoding allocates nothing per block. Quality: scored with ViSQOL v3 (audio mode, MOS-LQO) on 10 SQAM excerpts (5 stereo, 5 mono) not used for tuning, it is on par with ffmpeg 8.0.1's native `aac` at the same nominal rates: mean 4.45 / 4.63 / 4.67 / 4.70 against 4.40 / 4.59 / 4.64 / 4.70 at 64 / 96 / 128 / 192 kbit/s stereo and 4.45 / 4.59 against 4.38 / 4.50 at 48 / 64 kbit/s mono; the only point behind is stereo 192 (by 0.007; worst file 0.015). The quantizer rounding constant was tuned on five other stereo excerpts.
- **`FlacPacketEncoder`**: the FLAC encoder's analysis with frames as output (`FlacPacket`: bytes, first sample, duration, index) and the STREAMINFO bytes (`GetStreamInfo`, `GetStreamInfoBlock` for an MP4 `dfLa` box, `GetOggIdentificationPacket`), with the MD5 complete after `Finish`. Its frames are those of a native file made with the same settings.
- **`Mp4AudioWriter`**: a single-track audio MP4 writer (`ftyp`, `mdat`, `moov` with `esds` or `dfLa`, `stts`/`stsz`/`stsc`/`stco`; for AAC an edit list and an `iTunSMPB` tag). The MP4 reader stays as it was.
- **Happy path:** `Audio.Transcode` and `AudioKit.Transcode` write `.m4a`/`.mp4` (`AudioFileFormat.Aac`) and `.aac` (`AudioFileFormat.AacAdts`); `TranscodeOptions.Aac` holds the encoder settings. A source that AAC cannot take (more than two channels, or a rate outside 8000 to 48000 Hz) gets an `ArgumentException` that names the option to set. FLAC output already existed.

### Changed

- **`Audio.Transcode` to `.mp4` now writes AAC** (`.m4a`, `.mp4` and `.m4b` all mean `AudioFileFormat.Aac`); `.mp4` used to be an unsupported output extension.
- `AacDecoder` documentation: noise-substituted bands match other decoders in energy, not sample by sample.

## [1.6.1] - 2026-11-01

Fixes and clarifications for HE-AAC decoding. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Fixed

- **Dual-mono SBR was decoded without its high band instead of being refused.** Two single channel elements that each carry SBR data (a stereo program config element of two SCEs) were accepted, and the SBR payload was dropped on every frame, so the output was the core with a silent high band. They now give `UnsupportedAudioFormatException`, as documented in 1.6.0: at open when the config announces SBR on such a layout or the access units read at open carry the data, otherwise at the first access unit that does. A decoder created without SBR (plain AAC-LC) still skips SBR data that first shows up later, as before.
- The other refusals the 1.6.0 notes name are covered by tests now: an SBR header with `bs_start_freq` other than 9 at an SBR output rate of 64, 88.2 or 96 kHz gives `UnsupportedAudioFormatException` (at open when the header is in the units read at open, else when it arrives), and the out-of-scope cores (object types, channel layouts, rates) give it from the config.

### Added

- `AacDecoder.SbrActive` and `AacDecoder.PsActive`: what the decoder runs, valid as soon as it is created. For implicit and backward-compatible streams `AacAudioConfig.SbrSignalled` / `PsSignalled` stay false when the config does not announce them even though the frames carry SBR or PS (parametric stereo is never announced by the backward-compatible form the conformance streams use), so callers no longer have to compare `Format` with `Config`.
- `AacDecoder(IPacketSource, AudioLimits?, bool probeAtOpen)` and `AacCodec.ProbeAtOpen`. With the probe off the decoder reads no access units at open and trusts the config: plain AAC-LC when the config announces nothing (SBR data that shows up is skipped and reported by `SbrDataIgnored`), SBR without parametric stereo when SBR is announced on a mono core. The default stays on. Measured cost of the probe at open (warm, 128 kbit/s stereo AAC-LC, x64): 8 ms and about 100 kB read, which is 256 access units, about 6 s of audio at 44.1 kHz; 3 to 4 ms and about 40 kB for a mono HE-AAC stream; a stereo stream whose config announces SBR reads none. On a live source that is the delay before the first sample, which is what the switch is for.
- `SbrDataIgnored` is documented as the counterpart of `SbrActive`: true only after reading, at the first access unit with SBR data in a decoder that runs as plain AAC-LC, and never while `SbrActive` is true.
- Tests: AMR files from ffmpeg that older detection took for MP3.

### Changed

- The `AacDecoder` documentation describes the real behaviour: supported rates and modes (cores of 8 to 48 kHz, output up to 96 kHz, the downsampled mode), the three signalling forms, the baseline PS profile, and every case that gives the typed error. The `docs/api.md` HE-AAC paragraph and the README say the same.
- Correction note for 1.6.0: unrestricted-profile parametric stereo (streams that carry IPD/OPD) decodes as baseline, with the phase parameters parsed and ignored, as other decoders do. It is not refused with a typed error; no part of the decoder or its documentation says otherwise now.
- The README's NativeAOT size table is re-measured on linux-x64, .NET 10, Release: `Audio.Load` 2 386 520 bytes (was 2 304 392), the WAV-only `AudioKit` 1 448 920 and low-level 1 436 504 bytes, unchanged.

## [1.6.0] - 2026-11-01

HE-AAC: spectral band replication (SBR) and parametric stereo (PS) decode. `RecursiveAI.OneAudio.Devices` changes only its version number.

### Changed

- **Implicit HE-AAC output changes from the half-rate core to full rate.** A stream whose AudioSpecificConfig is plain AAC-LC but whose frames carry SBR data (what many encoders write into MP4/M4A files and what ADTS streams do) used to decode as its core only, at the core sample rate, with `SbrDataIgnored` set. `AacDecoder` now finds the SBR data in the first 256 access units, expands the output to twice the core rate and, when it sees parametric stereo, to two channels. `AudioDecoder.Format.SampleRate` and `Format.Channels` therefore report the full-rate values for those files, and `LengthFrames` is counted at the output rate. `SbrDataIgnored` is now true only for SBR data that first appears after that 256-unit window (the decoder was already running as plain AAC-LC). Explicit and backward-compatible signalling gave a typed "not supported" error before and now decode. There is no switch to get the core-only output back.
- The trailing-extension handling of 1.5.1 stays: configurations without the final `extensionFlag` parse.

### Added

- SBR (ISO/IEC 14496-3 4.6.18, high-quality mode) for mono and stereo (including coupled channel pairs) at core rates 8 to 48 kHz and output rates up to 96 kHz, with the normal and the down-sampled SBR modes, and PS (8.6.4) with the baseline profile: inter-channel phase and overall phase parameters (IPD/OPD) are parsed and ignored. Verified against the ISO/IEC 14496-26 `al_sbr_*` streams: all 53 SBR streams, the seven parametric stereo streams and their seven `_new` variants reproduce the reference waveforms with exactly the reference frame counts, RMS at most 1.0e-6; the largest difference stays within 2^-14 of full scale except in one frame each of two stereo streams (1.3e-4 and 8.0e-5).
- The decoder allocates nothing per frame after the first ones, for SBR and for PS; seeking in HE-AAC rebuilds the filter bank and envelope history from three extra frames, so it is close to, not bit-identical with, a linear decode.
- A parametric-stereo configuration over a stereo core (a channel pair element, as some encoders write for "HE-AAC v2" files with channelConfiguration 2) decodes as SBR stereo with no parametric stereo applied; over a mono core it expands to stereo as before. The first access unit decides, and the output channel count follows the decoded result.
- The extension sample rate in an AudioSpecificConfig only selects the down-sampled mode when it equals the core rate; any other value means output at twice the core rate, and the container's sample entry only scales lengths. A config whose extension rate is neither the core rate nor twice it no longer gets `UnsupportedAudioFormatException`.
- `AacAudioConfig.CoreChannels`; `AacDecoder.SbrDataIgnored` documents the new meaning.
- `Audio.Open(Stream, AudioLimits, bool leaveOpen = false, CancellationToken = default)` (and the same on `AudioKit`), matching the path form.
- Stream forms with limits where only a path form existed: `Measure(string/Stream, AudioLimits, bool truePeak = true, CancellationToken = default)` on `Audio` and `AudioKit`, `AudioKit.Play(AudioMixer, Stream, ...)` and `AudioKit.PlayStream(AudioMixer, Stream, ...)` (the streaming voice owns the stream and closes it on dispose).
- `IContainerFormat.HasWeakSignature` (default interface member, false); `Mp3Format` sets it true.

### Not supported

- SBR CRC is skipped, not checked. Dual-mono SBR (two single-channel elements each with SBR data) gives `UnsupportedAudioFormatException`. At SBR output rates of 64, 88.2 and 96 kHz only `bs_start_freq` 9 is accepted; other values give `UnsupportedAudioFormatException` because the band offsets for those rates are not in the public 3GPP decoder specification.
- Multichannel and 960-sample-frame AAC, error-resilient object types and the `ssc_*` scalable streams still give typed errors.

### Fixed

- Format detection chooses by signature first. `Audio.Open`, `AudioDecoder.Open` and `AudioCodecRegistry.Detect` used to ask formats in registration order, and the MP3 check (which accepts a frame-header-shaped pattern anywhere in the first 512 bytes) ran before MP4 and AMR, so some 3GP and AMR files were opened as MP3 and failed with "No MPEG audio frame found". Formats with a signature at the start of the file (RIFF/WAVE, OggS, fLaC, ISO BMFF boxes, the AMR magic, ADTS with or without an ID3v2 tag) are now asked first; pattern-matching formats are asked afterwards. Registration order only breaks ties within each group. Detection still only returns registered formats.
- `docs/api.md` and the Devices package readme showed `using var mixer = Audio.CreateMixer();`, but `AudioMixer` holds only managed memory and starts no threads, so it is not `IDisposable` and needs no disposal. The samples no longer use `using`, and the `CreateMixer` documentation says so.

## [1.5.1] - 2026-11-01

Two fixes to how the AAC AudioSpecificConfig reports HE-AAC signalling. `RecursiveAI.OneAudio.Devices` changes only its version number.

### Fixed

- Explicit SBR and PS configurations (audio object type 5 or 29) written without the final GASpecificConfig `extensionFlag` bit, as MP4Box does (`2b 8a 08`, `eb 92 08`), were rejected as "truncated or invalid". A missing trailing `extensionFlag` is now read as 0 when everything before it is present, so these configurations parse and report their SBR/PS signalling, and opening them gives `UnsupportedAudioFormatException`. Truly truncated configurations still give `AudioFormatException`.
- The "not supported" message for HE-AAC called every SBR/PS configuration "explicit". It now says whether the signalling is explicit or backward-compatible, and whether parametric stereo is present. New property `AacAudioConfig.ExplicitSignalling`.

## [1.5.0] - 2026-10-31

An AAC frame-length probe, per-packet discard padding for packet sources, and a fix for 3GP files that store several AMR frames per sample. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Added

- `AacFrameProbe` and `AacProbeResult`: finds the byte length of the AAC raw_data_block at the start of some bytes by parsing its syntax up to the end element (no transform), for demuxers that must frame unframed AAC. Distinguishes a complete block, a block cut short (`Incomplete`) and bytes that are not AAC; it never throws on bad data and allocates nothing after construction.
- `PacketView.DiscardEndFrames` (and a `PacketView` constructor that sets it): output frames to drop from the end of one packet's decoded audio, for containers whose padding trim can fall on any packet. Honoured by the AAC, Opus, Vorbis, FLAC (Ogg) and AMR decoders; 0 by default, so existing packet sources behave as before.

### Fixed

- AMR and AMR-WB in 3GP: a sample holding several storage-format frames (3GPP TS 26.244 allows it; `damr` records the frames per sample) failed with "frame type 7 needs 31 payload bytes". The decoder now walks the table-of-contents bytes of each sample, decodes every frame and requires them to fill the sample exactly; a sample that does not gives a typed `AudioFormatException`. The time-to-sample fallback for files without durations also uses `damr`'s frames per sample.

### Changed

- The README says the MP4/3GP reader covers what the AAC and AMR decoders need and is maintained for bug fixes only.

## [1.4.0] - 2026-10-29

AAC-LC and AMR/AMR-WB decoding, with MP4/M4A/3GP, ADTS and AMR file containers. `RecursiveAI.OneAudio.Devices` changes only its version number. The API changes are additive.

### Added

- Containers for AAC and AMR (without an AAC codec registered, opening an AAC file throws `UnsupportedAudioFormatException` naming the missing codec):
  - `Mp4PacketSource` / `AddMp4()`: MP4, M4A, 3GP and 3G2 audio tracks (ISO/IEC 14496-12, 3GPP TS 26.244) with `mp4a` (the AudioSpecificConfig is passed on untouched), `samr` and `sawb` sample entries. Only the movie box is parsed, whether it comes before or after the media data; packets are read one sample at a time, with exact per-packet timestamps and durations, sample-exact seeking, track selection (`Tracks`, `SelectTrack`), priming and trimming from the edit list or the iTunes `iTunSMPB` tag (the tag wins when well formed), and `Title`/`Artist`/`Comments` from iTunes `ilst` and 3GPP `udta` boxes. A forward-only stream works when the movie box comes first. Fragmented files are rejected with a typed error.
  - `AdtsPacketSource` / `AddAdts()`: raw AAC in ADTS framing, with the AudioSpecificConfig built from the frame header, ID3v2 skipping and seeking by scanning.
  - `AmrPacketSource` / `AddAmr()` and `AmrFrameTable`: AMR and AMR-WB storage-format files (RFC 4867 section 5) with 20 ms frame seeking.
  - `Audio.Open` and friends now recognise these containers.
- AAC-LC decoder (`AacDecoder`, `AacCodec`, registered by `AddAac()`, and part of `Audio`'s default set), written from 3GPP TS 26.401/26.410 and checked against ISO/IEC 14496-26: mono and stereo at 8 to 48 kHz from M4A/MP4/3GP and ADTS, with every AAC-LC tool (single channel and channel pair elements, program config elements for one or two front channels, all window sequences and both window shapes, pulse data, TNS, PNS, M/S and intensity stereo, fill and data stream elements skipped). Priming and trimming from the container give the true length; seeking pre-rolls one frame and is bit-identical to a sequential decode. A damaged or empty access unit is concealed (`ConcealErrors`, `ConcealedFrames`; the last spectrum fades out) instead of ending the stream, when asked. No allocation per frame after the first.
  - `AacAudioConfig` (full AudioSpecificConfig parse), `AacTools` (tools seen so far, `AacDecoder.ToolsSeen`) and `AacDecoder.SbrDataIgnored`: a plain LC stream that carries SBR fill data decodes as its core at the core rate, and the flag says so.
  - Typed `UnsupportedAudioFormatException` for more than two channels, LFE or coupling elements, sample rates above 48 kHz (and 7350 Hz), 960-sample frames, AAC Main, LTP, SSR, scalable and error-resilient/low-delay object types, and explicit SBR/PS signalling.
- AMR (narrowband) and AMR-WB speech decoders, written from 3GPP TS 26.071/26.090/26.091/26.092/26.101 and TS 26.171/26.190/26.191/26.192/26.201 with the fixed-point arithmetic of the TS 26.073/26.173 reference code, so output is bit-exact against it. All eight AMR modes (4.75 to 12.2 kbit/s) and all nine AMR-WB modes (6.60 to 23.85 kbit/s), comfort noise (SID) with dithering, no-data bridging, bad and lost frame concealment, and decoder homing frames.
  - `AmrNbDecoder` (8 kHz) and `AmrWbDecoder` (16 kHz): decode one storage-format frame (RFC 4867 section 5.3) to 16-bit or float PCM, `DecodeLost`, `Reset`; no allocation per frame. `AddAmrNb()` / `AddAmrWb()` register the packet-stream decoders, and `AddAmr()` now registers the containers and both decoders, so `.amr`, `.awb` and 3GP `samr`/`sawb` files play through `Audio.Open`.
  - Seeking resets the decoder and decodes 200 ms (10 frames) of preroll before the target: the position is exact, the audio converges on, but is not bit-identical to, a sequential decode (seeks within the first 10 frames are identical).
- Additive container API: `IPacketSource.CodecConfig`, `SampleRate`, `Channels`, `TimeScale` and `PrimingFrames` (default interface members), `PacketView.Timestamp`/`Duration`, `CodecId.Aac`/`AmrNb`/`AmrWb`, `IContainerFormat.Extensions` with `AudioCodecRegistry.DetectByExtension` (used by `AudioDecoder.OpenFile` when the start of the file is not recognised), and `AudioLimits.MaxSamples`.

### Checked

- AMR and AMR-WB: all 573 TS 26.074 and all 221 TS 26.174 decoder test sequences decode bit-exact, both through the reference test-format adapter and through storage-format frames; real sequences wrapped in `.amr`/`.awb` and re-muxed to `.amr`/`.awb`/3GP by ffmpeg decode identically to the 3GPP reference decoder; streams with injected bad, degraded, onset, lost, no-data and bad-SID frames match the reference decoder (the conformance sequences themselves contain only good, SID-first, SID-update and no-data frames); 120 s of fuzzing per decoder found no crash.
- AAC-LC: 90 of the ISO/IEC 14496-26 AAC-LC mono/stereo streams (8 to 48 kHz) decode within the full-accuracy limits we apply (RMS error below 2^-15/√12 and maximum error at most 2^-14 of 16-bit full scale; 72 streams have RMS 3.5e-8 to 1.4e-7 and maximum 1.4e-6 or less against the 24-bit reference waveforms). The 18 perceptual-noise-substitution streams are informative in the suite, because the noise waveform is left to the decoder; they match the reference band energy within 0.09 dB. The out-of-scope streams (multichannel, above 48 kHz, Main, LTP, SSR, low delay, scalable, explicit SBR/PS, 960-sample frames) give the typed error. Against ffmpeg 8.0.1 decoding of 11 files it encoded itself (8 to 48 kHz, mono and stereo, CBR and VBR, M4A/MP4/3GP/ADTS) the maximum difference is 2.4e-7 (SNR 136 dB) with equal lengths; 120 s of fuzzing found no crash (310158 runs). faad and fdkaac were not available for cross-checks.
- Packet bytes, sizes, timestamps and durations equal `ffprobe -show_packets` (ffmpeg 8.0.1) for every packet of our generated M4A (moov first and last), MP4, 3GP (AAC, AMR-NB, AMR-WB), iTunes-style gapless M4A, two-track MP4, ADTS (through an `-c copy` remux, which strips the ADTS headers) and AMR/AWB files, and of 7 of 9 ISO/IEC 14496-26 conformance MP4s (the other two cannot be opened by ffprobe at all; they are checked against their own sample tables). Seeking to random times returns the packet containing the time; 120 s of fuzzing per reader found no crash.

- WASAPI playback on real hardware: a Windows 11 laptop (build 26200) with Realtek High Definition Audio speakers, as the default output in shared mode (32-bit float, 480-frame period, 1056-frame buffer, 22 ms reported latency), both from a service session and from the logged-in desktop session. Over five seconds of a -34 dBFS tone `FramesPlayed` advanced about 48,000 frames per second from the device clock, `PeakPlayed` was 0.0200, `Underruns`, `DeviceUnderruns`, `CallbackFaults` and `RenderAllocatedBytes` were 0, the longest render took under 1 ms, suspend held the position and resume continued, and an unknown device id was refused with a reason. Not yet checked on real hardware: WASAPI exclusive mode, capture from a real microphone, and default-device and hot-plug changes.

## [1.3.0] - 2026-10-27

Adds an Android backend to `RecursiveAI.OneAudio.Devices`; the core package changes only its version number. The API changes are additive.

### Added

- `AAudioBackend` (`DeviceBackendKind.AAudio`): playback and capture through AAudio (`libaaudio.so`, Android 8.0 / API 26 or later) over P/Invoke. Shared, low-latency, 32-bit float streams driven by AAudio's data callback, so the engine renders straight into the device buffer. `FramesPlayed` comes from the device's timestamp (clamped to the frames it has read), `QueuedFrames` from frames written minus read, and the device's xrun count feeds `DeviceCounters.DeviceUnderruns`. A disconnected stream is reported as a lost device and the engine reopens it. It is chosen automatically in an Android process, including a NativeAOT program built for `linux-bionic`, which runs on the Linux runtime.
- AAudio cannot enumerate devices: `List` returns one entry, `default`; a specific device is opened by its decimal Android audio device id. The device must give the rate and channel count asked for, otherwise the open fails with a reason. Exclusive mode is refused.
- `tools/android-smoke`: a NativeAOT console program and `run.sh` that build for `linux-bionic-arm64` or `-x64`, push over adb and play a -34 dBFS tone, printing the device counters.

### Fixed

- On the Mono runtime for browser-wasm, `AudioMixer`'s render callback allocated a few hundred bytes the first time each feature ran (the first voice, a resampled voice, a filter, ducking, a bus meter, the end of a voice), so `DeviceCounters.RenderAllocatedBytes` read above zero in the browser. The cause is the interpreter's first execution of a method, which creates runtime type and generic-instantiation objects on the managed heap; compiled runtimes (CoreCLR, NativeAOT) do not. The mixer now runs a short throwaway session through every render-path feature when it is first created on an interpreting runtime (about a quarter of a second once per process in Chrome; nothing on CoreCLR or NativeAOT), and the counter reads 0 from the first callback. `tools/wasm-alloc-check` publishes a browser-wasm program and runs the mixer through voices, loops, crossfades, stops, buses, filters, reverb, ducking, meters and the limiter in headless Chrome, failing on any allocated byte; the `ci` workflow runs it.

### Checked

- On an Android 14 x86_64 emulator (no real sound output; the emulator's audio was disabled): five seconds of tone through the NativeAOT smoke, with `FramesPlayed` advancing 48,005 frames per second from the device clock, `PeakPlayed` 0.0200, `Underruns` 0, `DeviceUnderruns` 0, `RenderAllocatedBytes` 0, suspend holds the position and resume continues, and capture opened and delivered frames.
- On a Pixel 8 Pro (Android 17, arm64), playback through the speaker with the NativeAOT `linux-bionic-arm64` smoke: the stream opened on AAudio's low-latency MMAP path with a 96-frame period and a 960-frame buffer (22 ms reported latency); over five seconds `FramesPlayed` advanced about 48,000 frames per second from the device clock, `PeakPlayed` was 0.0200, `Underruns`, `DeviceUnderruns` and `RenderAllocatedBytes` were 0, the longest render took 0.26 ms, and suspend held the position and resume continued.
- **Not yet checked on real hardware:** capture from a real microphone (and its permission flow), Bluetooth or headphone route changes, and a real disconnect. The disconnect-and-reopen path is covered by a unit test of the stream's error handling and by the engine's existing reopen tests. An unknown device id opened the default device on both the emulator and the phone, rather than failing.
- The build produces no trim or AOT warnings for `linux-bionic-x64` and `linux-bionic-arm64`.

## [1.2.1] - 2026-10-27

A patch release for `RecursiveAI.OneAudio.Devices`; the core package changes only its version number. The API changes are additive.

What has been checked on real hardware is unchanged from 1.2.0 (see below); the fixes here are covered by tests over the manual backend and a stream that cannot name its device.

### Fixed

- A stream whose backend cannot name its device (`IOpenDevice.Device` is `null`, as in a browser audio context) was taken for a change of the default device on every poll, so the stream was reopened about once a second and counted as a default switch. `null` now means "unknown": the package compares the stream's device with the default only when both are known. A backend that sees the default change itself still says so with `NotifyDefaultChanged`, and that is honoured. The meaning of `null` is documented on `IOpenDevice.Device`.
- `DeviceCounters.RenderAllocatedBytes` could read a few hundred bytes on a host that steps a manual device in short blocks. We could not reproduce it: the package's render path allocates nothing after warm-up (now tested with 480-frame blocks, with and without rate conversion), so the bytes most likely come from first-use work in the program's own source or the runtime after the eight callbacks the probe skips. The skipped count is now an option, below.

### Added

- `IOpenDevice.StateText` (a default interface member returning `null`, so existing backends are unaffected): a short state word such as `awaiting_gesture`. It is exposed as `AudioOutputDevice.StateText` and `AudioInputDevice.StateText` and appended to `Detail` after the route extras.
- `DeviceStreamOptions.AllocationWarmupBlocks` (default 8, the previous fixed value): how many callbacks `RenderAllocatedBytes` ignores at the start of a stream.

## [1.2.0] - 2026-10-27

Device playback and capture, in the new `RecursiveAI.OneAudio.Devices` package (same version as the core package).

What has been checked on real hardware so far: ALSA playback and capture on Linux (PipeWire); Core Audio playback on macOS, including following a
change of the default output; and playback on an iPad (iPadOS 17, NativeAOT) through the speaker, with the device clock, peaks and zero
underruns and allocations confirmed, and a simulated audio-session interruption suspending and resuming the stream. Not yet on real hardware:
WASAPI (checked by unit tests and on Windows CI runners, which have no audio device), capture from a real microphone on macOS and iOS, and a
real system interruption on iOS (a call or another app taking the audio session).

### Added

- `IAudioSource` (sample rate, channels, `Render`), implemented by `AudioMixer`: anything an output device can pull audio from.
- A new package, `RecursiveAI.OneAudio.Devices`, versioned in step with the core package: device playback and capture. This first part is the backend-independent
  layer: `AudioOutputDevice` and `AudioInputDevice` (callbacks on the device thread, a limiter, an optional BS.1770 meter, default-device following, reopen after a
  lost device, silent real-time pacing while no device is open, events), `DeviceCounters` (frames rendered, written and played from the device's own position,
  played peak, underruns, losses, reopens), `AudioDevices`, the `IAudioDeviceBackend` seam, and `ManualBackend` for tests and offline runs. The one-call
  layer is `Audio.Play(mixer)`, `Audio.CreateOutput` and `Audio.CreateInput`, as C# 14 extension members on `Audio`.
- `AlsaBackend` (Linux playback through ALSA, including PipeWire and PulseAudio through their ALSA plug-ins): enumeration, period and buffer negotiation, float or 16-bit,
  underrun recovery, device position from `snd_pcm_delay`, and capture (`Audio.CreateInput`, callback or `Read`).
- `CoreAudioBackend` (macOS and iOS): device enumeration with default and hot-plug notifications, playback and capture through audio units with rate and channel conversion, a device-clock `FramesPlayed`, follow-the-default and device-loss handling, microphone-permission refusal with a reason, and on iOS the audio-session category, interruptions and route changes. `tools/ios-smoke` runs it in the iOS simulator.
- `WasapiBackend` (Windows playback and capture through WASAPI): MMDevice enumeration, shared mode with automatic rate and channel conversion, exclusive mode with format negotiation and a stated refusal, device position from `IAudioClock`, endpoint notifications for default and hot-plug changes, lost-device handling, and the "Pro Audio" scheduler class on the device thread. All COM calls are v-table function pointers, so it is trim and NativeAOT clean. Verified so far by unit tests over hand-built COM objects and by CI on Windows; not yet on real hardware.
- Single-threaded hosts: `IManualDevice` (public; `Advance(frames)`, optional `WantedFrames`) lets any backend whose `IsManual` is true be stepped by the caller, with no thread started by the package. `AudioOutputDevice.Advance` now also does the supervisor's work (reopen after a loss, default change, retry, events), so `Pump()` is optional; `AudioOutputDevice.WantedFrames` reads the stream's request.
- `DeviceStreamOptions.AllowRateConversion` (default true): an output device running at another sample rate than the source gets the source converted with the polyphase resampler; `AudioOutputDevice.DeviceFormat` reports the device's format and `ManualBackend.DeviceSampleRate` acts out such a device.
- `AudioOutputDevice.IsSuspended` and `IsSystemSuspended` (also on `AudioInputDevice`): readable suspension state; `Suspend` is documented to stop the source's clock and, once the queue has played out, the device's.
- `AudioOutputDevice.Muted`: feeds silence without rendering the source (its clock stands still); `DeviceCounters.MutedFrames` counts it.
- `DeviceCounters.DeviceUnderruns` (the device API's own count, reported through the optional `IDeviceEngine.NotifyDeviceUnderruns`) next to `Underruns`.
- `RenderAllocatedBytes` is always kept (measured at the noise of a callback's time); `DeviceStreamOptions.MeasureRenderAllocations` is now a no-op.
- `BlockHook` on both devices: a per-block callback with the frames handed over so far.
- `ManualBackend.Sink`: every output block streamed to a callback with no capacity limit.
- `AudioOutputDevice.Loudness` returns the core's `LoudnessSnapshot` (with the maxima) instead of a type of its own; `LoudnessReading` is gone.

## [1.1.0] - 2026-10-26

### Added

- A one-call layer on top of the existing API, nothing in it changes: `Audio` (and `AudioKit`, the same calls over a registry of your choosing) with
  `Open`, `Load` (decode to an `AudioClip`, optionally converting rate and channels), `Transcode` to WAV, FLAC or Ogg Opus, `Resample`,
  `Measure`, `Normalize` (samples, clips or file to file, default -14 LUFS with a -1 dBTP true-peak ceiling) and `CreateMixer`.
- `mixer.Play(path)` and `mixer.PlayStream(path, loop: true)` extension methods (`AudioMixerPlayExtensions`), with `PlayOptions` and a `StreamingVoice` handle.
- Options records `LoadOptions`, `TranscodeOptions`, `NormalizeOptions`, `PlayOptions`; results `TranscodeResult` and `NormalizeResult`; enum `AudioFileFormat`.
- `AudioClip.Samples`: a read-only view of the decoded samples.
- `tests/OneAudio.AotSize`: three tiny NativeAOT apps that compare published size with the default registry, a WAV-only `AudioKit` and the low-level API.

## [1.0.0] - 2026-10-25

The first stable release. From here on the public API follows Semantic Versioning.

- Decode WAV / RF64, Ogg (chained), Vorbis, Opus, FLAC (native and Ogg) and MP3 (MPEG-1/2/2.5 Layer III), streaming with exact seeking.
- Encode WAV / RF64, FLAC (levels 0 to 8) and Opus (including Ogg Opus files).
- Polyphase and linear resampling; the real-time mixer with buses, effects (filters, reverb, limiter) and per-bus loudness meters;
  EBU R 128 / BS.1770 loudness with true peak and normalisation.
- No changes to the API since 0.1.0-alpha.5. Symbol packages (`.snupkg`) are published alongside the package.

## [0.1.0-alpha.5] - 2026-10-25

### Fixed

- Ogg Vorbis: a short stream that fits on a single page, such as a brief click followed by digital silence, decoded to silence or lost its
  first or last samples. The one granule position on that page marks where the stream ends, but the decoder also read it as the position of the
  stream's first sample and cut the difference from the start. It is now taken as the end trim only. Streams whose first audio page is not the
  last page are unchanged.

## [0.1.0-alpha.4] - 2026-10-25

### Added

- `AudioMixer.TryEnableBusMeter(bus)`: enables a bus meter without throwing when no meter is free (or the mixer has none); `FreeBusMeters`
  tells "no slot" from "queue full" after a false. `AudioMixer.IsBusMetered(bus)` reports whether a bus currently holds a meter.
- Results in the README: conformance, fuzzing and benchmarks against other libraries and native tools, losses included.

## [0.1.0-alpha.3] - 2026-10-24

### Added

- Per-bus loudness metering in the mixer. `MixerOptions.MaxBusMeters` (0 to 64, default 0) preallocates that many BS.1770 / EBU R 128
  meters at construction; `AudioMixer.EnableBusMeter`, `DisableBusMeter` and `ResetBusMeter` turn one on, off or back to zero for any bus or
  for the master output (`AudioMixer.MasterBus`) through the command queue; `AudioMixer.TryGetBusLoudness` reads it from any thread without
  locking. The reading is a `LoudnessSnapshot` (momentary, short-term and integrated LUFS, true peak in dBTP, the two maxima, frames
  measured) published once per render pass, never torn. A bus is measured after its effects and gain; the master output is measured after the
  limiter. A mixer without enabled meters does no metering work, and the render path still allocates nothing with meters enabled and toggling.
- `AudioMixer.FreeBusMeters` and `AudioMixer.FreeReverbSlots`, the number of meter and reverb slots not yet in use.

### Changed

- **Behaviour change:** `AudioMixer.SetBusReverb` throws `InvalidOperationException` (naming `MixerOptions.MaxReverbs`) when the bus has no reverb
  and every reverb slot is taken, or the mixer has none. It used to return `false`, the same value as for a full command queue, which
  was easy to miss. `false` now means only that the command queue was full (and is counted in `DroppedCommands`). Retuning a bus that already
  has a reverb never throws. The signature is unchanged.

## [0.1.0-alpha.2] - 2026-10-24

### Added

- Decoders: FLAC (native and Ogg FLAC, bit-exact against the reference decoder on the public test corpus, exact seeking) and MP3 (MPEG-1, 2 and
  2.5 Layer III with ID3v2, Xing/LAME and VBRI handling, gapless trimming and exact seeking, within the ISO/IEC 11172-4 accuracy limits).
- Chained Ogg streams: consecutive links of the same format play as one stream, with exact seeking and length across links.
- Loudness: `LoudnessMeter` (ITU-R BS.1770-5 and EBU R 128: momentary, short-term, integrated, loudness range, true peak), `LoudnessAnalyzer` and
  `LoudnessNormalization`; the EBU Tech 3341 and 3342 test signals are inside their tolerances.
- Mixer effects: low-pass and high-pass filters on voices, buses and the master output, a reverb insert (`MixerOptions.MaxReverbs`), and a
  lookahead limiter on the master output (`MixerOptions.LimiterLookaheadMilliseconds`). All state is preallocated; the render path allocates nothing.
- Streaming sources report position and length; ducking can be removed again (`DuckingSettings.None`, `ClearDucking`).
- Encoders: `WavEncoder` (RIFF and RF64, extensible), `FlacEncoder` (levels 0 to 8, seek table, MD5; output decodes bit-exact), and the Opus
  encoder (SILK, hybrid and CELT, byte-identical to the RFC 6716 reference encoder on the tested configurations) with the Ogg Opus file writer
  (RFC 7845).

## [0.1.0-alpha.1] - 2026-10-24

### Added

- Decoders for WAV (PCM 8/16/24/32-bit, float, extensible), the Ogg container, Vorbis and Opus (all RFC 8251 test vectors pass), behind an
  explicit codec registry so unused codecs trim away. Streaming reads into caller-provided spans, with seeking.
- Resampling: polyphase (two quality tiers) and linear.
- The real-time mixer: voices and buses, gain, pan, sample-accurate start and loop points, crossfades, ducking, voice caps with priority, per-voice
  rate conversion and pitch, multichannel layouts, and a decode-ahead pump for streaming sources. The render callback is lock-free and
  allocates nothing. Vectorised mixing kernels with scalar reference paths.
- NativeAOT and trim clean; fuzz targets for the parsers and decoders.
