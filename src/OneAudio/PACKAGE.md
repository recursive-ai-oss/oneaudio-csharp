# RecursiveAI.OneAudio

**Audio for .NET in pure managed code: decode WAV, FLAC, Opus, Vorbis, MP3, AAC and AMR, encode to WAV, FLAC, Opus, AAC and MP3, resample, mix in real time without allocating, and measure loudness.** No native codec libraries and no dependencies beyond the .NET base class library, so the same code runs everywhere .NET 10 does, NativeAOT and trimmed apps included. Its decoders are faster than NVorbis, Concentus, NLayer and PureFlac, and allocate a fixed few hundred KB where most of those allocate tens of megabytes. Playback and capture are in [`RecursiveAI.OneAudio.Devices`](https://www.nuget.org/packages/RecursiveAI.OneAudio.Devices).

```
dotnet add package RecursiveAI.OneAudio
```

```csharp
using OneAudio;

Audio.Transcode("take.wav", "take.mp3");                   // or .flac, .opus, .m4a, .wav
var loudness = Audio.Measure("take.mp3");
Console.WriteLine($"{loudness.IntegratedLufs:F1} LUFS, true peak {loudness.TruePeakDbtp:F1} dBTP");
Audio.Normalize("take.wav", "take-14.wav");                // to -14 LUFS, the level streaming services play at
```

- **Checked against the references:** the Opus encoder matches the RFC 6716 reference byte for byte, the decoders pass their official conformance tests, and FLAC decodes bit-exact.
- **Built for games:** the mixer's render callback allocates nothing and takes no locks, with voices, buses, ducking, pitch, loops, crossfades, streamed music, filters, reverb and a limiter.
- **One call or full control:** `Audio.Load`, `Transcode`, `Measure` and `Normalize` for the common jobs; streaming decoders with sample-accurate seeking, encoders, resamplers and the mixer underneath.

See the [README](https://github.com/recursive-ai-oss/oneaudio-csharp#readme) for benchmarks against the alternatives, the [guide](https://github.com/recursive-ai-oss/oneaudio-csharp/blob/main/docs/guide.md) and the [API overview](https://github.com/recursive-ai-oss/oneaudio-csharp/blob/main/docs/api.md).

Licensed under MIT OR Apache-2.0, © Recursive AI, LLC.
