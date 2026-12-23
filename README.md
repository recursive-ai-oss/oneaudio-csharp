# OneAudio

[Website](https://recursiveai.org/oneaudio/) · [Docs](https://recursiveai.org/oneaudio/docs/) · [Cookbook](https://recursiveai.org/oneaudio/cookbook/)

**Audio for .NET in pure managed code: decode WAV, FLAC, Opus, Vorbis, MP3, AAC and AMR, encode to WAV, FLAC, Opus, AAC and MP3, resample, change playback speed without changing pitch, mix in real time without allocating, measure loudness, and play or record on Windows, macOS, Linux, iOS and Android.** No native codec libraries and no dependencies beyond the .NET base class library, so the same code runs everywhere .NET 10 does, NativeAOT and trimmed apps included. Its decoders are faster than NVorbis, Concentus, NLayer and PureFlac and allocate a fixed few hundred KB where most of those allocate tens of megabytes.

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OneAudio.svg)](https://www.nuget.org/packages/RecursiveAI.OneAudio)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

```csharp
using OneAudio;

// Play a sound on the default output device.
var mixer = Audio.CreateMixer();                           // 48 kHz stereo, limiter on the master
using var output = Audio.Play(mixer);                      // Audio.Play comes with the RecursiveAI.OneAudio.Devices package
mixer.Play("take.wav", new PlayOptions { Gain = 0.8f, Pan = -0.3f });   // linear gain; pan -1 (left) to 1 (right)
Thread.Sleep(1000);

// Convert, measure and normalize: the format comes from the extension.
Audio.Transcode("take.wav", "take.mp3");                   // or .flac, .opus, .m4a, .wav
var loudness = Audio.Measure("take.mp3");
Console.WriteLine($"{loudness.IntegratedLufs:F1} LUFS, true peak {loudness.TruePeakDbtp:F1} dBTP");
Audio.Normalize("take.wav", "take-14.wav");                // to -14 LUFS, the level streaming services play at
```

## Decode speed against the managed alternatives

| Format | Against | OneAudio is | Allocated (OneAudio / other) |
|---|---|---:|---|
| MP3, 128 kbit/s stereo | NLayer 1.16.0 | 2.89× faster | 132 KB / 36 MB |
| FLAC, 24-bit 96 kHz | PureFlac 1.0.0 | 1.57× faster | 98 KB / 121 KB |
| FLAC, 24-bit 96 kHz | NAudio.Flac 2.0.1 | 2.07× faster | 98 KB / 69 MB |
| Vorbis, 186 s stereo | NVorbis 0.10.5 | 1.22× faster | 686 KB / 77.9 MB |
| Opus, SILK | Concentus 2.2.2 | 1.20× faster | 0 / 24 MB |
| Opus, CELT | Concentus 2.2.2 | 1.07× faster | 0 / 50 MB |

BenchmarkDotNet on an AMD Ryzen 9 7950X3D, .NET 10. Where it loses: the native `mpg123` decodes MP3 1.8 to 2.6 times faster, the native `flac` encodes 1.2 to 2.7 times faster, and loudness with true peak on is 4 times slower than R128Net. [Every benchmark, with the method →](docs/results.md#benchmarks)

## Why OneAudio

- **Checked against the references.** The Opus encoder writes the same bytes as the RFC 6716 reference encoder on 269 of 269 configurations. The Opus, MP3, AAC-LC and AMR decoders pass their official conformance tests, HE-AAC matches its reference waveforms, FLAC is bit-exact on the IETF test files, and the loudness meter is within the EBU Tech 3341 and 3342 tolerances. Every parser is fuzzed. [Conformance results](docs/results.md#conformance).
- **Built for games.** The mixer's render callback allocates nothing and takes no locks: voices, buses, ducking, pitch, loops, crossfades, voice caps with priority, streamed music, filters, reverb and a limiter. 256 stereo voices render in 71 µs per 1024-frame block.
- **One package, every platform.** Decoding, encoding, resampling, time stretching, mixing and loudness live in one assembly with no native code; `RecursiveAI.OneAudio.Devices` adds playback and capture over WASAPI, Core Audio, ALSA and AAudio. Formats are registered explicitly, so a trimmed app carries only the codecs it uses.
- **One call or full control.** `Audio.Load`, `Play`, `Transcode`, `Measure` and `Normalize` cover the common jobs; underneath are streaming decoders with sample-accurate seeking, encoders, resamplers and the mixer, returning the same types.
- **Broadcast loudness.** ITU-R BS.1770-5 / EBU R 128 momentary, short-term and integrated loudness, loudness range and true peak, live or on a file, plus normalisation to a target.

Not included: spatial audio, MIDI, multichannel AAC, MP3 Layers I and II, and Vorbis or AMR encoding.

## Install

```
dotnet add package RecursiveAI.OneAudio
dotnet add package RecursiveAI.OneAudio.Devices    # playback and capture
```

Targets .NET 10. The namespace is `OneAudio`.

## Where to go

- **Using it:** [the guide](docs/guide.md) (the one-call layer, the low-level API, trimming and NativeAOT sizes) and the [API overview](docs/api.md) (every format, option and device backend).
- **Evidence:** [conformance, fuzzing and benchmarks](docs/results.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).
- **Building from source:** [docs/building.md](docs/building.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE), at your option. Copyright (c) Recursive AI, LLC. Third-party material is listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
