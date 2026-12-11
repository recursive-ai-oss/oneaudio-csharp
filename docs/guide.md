# Using OneAudio

The one-call layer, the low-level API underneath it, and how to keep a trimmed or NativeAOT app small. Every type and option is listed in the [API overview](api.md).

## The one-call layer

```csharp
using OneAudio;

var clip = Audio.Load("hit.wav");                          // any supported format, decoded to float (WAV, Ogg, Vorbis, Opus, FLAC, MP3, AAC, AMR)
var mixer = Audio.CreateMixer();                           // 48 kHz stereo, 64 voices, limiter on the master
mixer.Play("hit.wav", new PlayOptions { Gain = 0.8f, Pan = -0.3f });   // short effect: loaded and played
using var music = mixer.PlayStream("music.ogg", loop: true);           // long sound: decoded ahead on a background thread

// On the audio device thread (no allocation, no locks):   mixer.Render(deviceBuffer);

Audio.Transcode("take.wav", "take.flac");                  // format from the extension: .wav, .flac, .opus, .m4a (AAC-LC), .aac, .mp3
var loudness = Audio.Measure("take.flac");                 // loudness.IntegratedLufs, .LoudnessRange, .TruePeakDbtp
Audio.Normalize("take.wav", "take-14.wav");                // -14 LUFS, true peak at most -1 dBTP
```

`Audio` is the one-call layer; it is built on the low-level API below and returns the same types. Every default is tunable through an options record (`LoadOptions`, `PlayOptions`, `TranscodeOptions`, `NormalizeOptions`).

### The same with the low-level API

```csharp
var registry = new AudioCodecRegistry().AddWav();          // opt in to formats; nothing is found by reflection
using var decoder = AudioDecoder.OpenFile("hit.wav", registry);
var clip = AudioClip.FromDecoder(decoder);

var mixer = new AudioMixer(new MixerOptions { SampleRate = 48000, Channels = 2 });
var voice = mixer.Play(new PlayParams(clip) { Gain = 0.8f, Pan = -0.3f });
mixer.Render(deviceBuffer);                                // interleaved float, frames = length / channels
```

## Low-level access in more detail

### Decode

```csharp
using OneAudio;

var registry = new AudioCodecRegistry().AddOgg().AddVorbis().AddOpus().AddFlac().AddMp3().AddWav();
using var decoder = AudioDecoder.OpenFile("music.ogg", registry);   // the container is detected from the bytes

var buffer = new float[4096 * decoder.Format.Channels];             // interleaved float in [-1, 1]
int frames;
while ((frames = decoder.Read(buffer)) > 0)
{
    // use buffer[..(frames * decoder.Format.Channels)]
}
decoder.Seek(decoder.Format.SampleRate * 30);                       // frame 30 s in
```

### Mix

```csharp
var clip = AudioClip.FromDecoder(AudioDecoder.OpenFile("hit.wav", registry));   // short effect: decode once, play many times

var mixer = new AudioMixer(new MixerOptions { SampleRate = 48000, Channels = 2 });
var voice = mixer.Play(new PlayParams(clip) { Gain = 0.8f, Pan = -0.3f });

// On the audio device thread (no allocation, no locks):
mixer.Render(deviceBuffer);                                          // interleaved float; frames = length / channels
// On any other thread:
mixer.Stop(voice, fadeOutFrames: 480);
```

Voices, buses with sub-mixes, ducking, gain, pan, pitch, loops, crossfades, sample-accurate start, a voice cap with priorities, low-pass/high-pass filters, a reverb and a limiter, and streaming sources for music are included. Control calls reach the render thread through a preallocated lock-free queue.

### Encode

```csharp
using var input = AudioDecoder.OpenFile("take.wav", registry);
using var output = File.Create("take.flac");
FlacEncoder.Encode(input, output, new FlacEncoderSettings { CompressionLevel = 5 });   // decodes back bit-exact
```

`WavEncoder` works the same way. `OpusFileWriter` writes an Ogg Opus file from float PCM and resamples input that is not 48 kHz. `AacEncoder` and `FlacPacketEncoder` produce packets for another container, and `Mp4AudioWriter` writes them as an `.m4a` (moov first by default).

### Loudness

```csharp
using var decoder = AudioDecoder.OpenFile("mix.flac", registry);
LoudnessResult r = LoudnessAnalyzer.Measure(decoder);                // ITU-R BS.1770-5 / EBU R 128
Console.WriteLine($"{r.IntegratedLufs:F1} LUFS, true peak {r.TruePeakDbtp:F1} dBTP");
float gain = (float)r.GainFor(targetLufs: -23).Linear;               // cut back if the true peak would pass -1 dBTP
```

`LoudnessMeter` gives momentary, short-term and integrated loudness, loudness range and true peak on a live stream without allocating.

### Resample

`AudioResampler.Create(inRate, outRate, channels, quality)` returns a polyphase (144 or 44 taps) or linear resampler for interleaved float; output does not depend on how the input is split into blocks.

## Trimming and NativeAOT

The one-call layer uses `Audio.Kit`, a registry with **every** codec, so an app that calls `Audio.Load`, `mixer.Play(path)` and friends carries all of them. To keep unused codecs out of a published app, use an `AudioKit` over your own registry (same methods, same defaults) or the low-level API:

```csharp
var kit = new AudioKit(new AudioCodecRegistry().AddWav().AddOgg().AddVorbis());
var clip = kit.Load("hit.wav");
kit.Play(mixer, "hit.wav");
```

`Audio.Resample`, `Audio.Measure(clip)`, `Audio.Normalize(samples, ...)` and `Audio.CreateMixer` never touch the default registry, so the codecs trim away around them. NativeAOT size of the tiny app in `tests/OneAudio.AotSize` (linux-x64, .NET 10, Release, zero trim or AOT warnings; WAV in, resample to 44.1 kHz, measure, play one voice):

| Variant | Size |
|---|---|
| `Audio.Load` (default registry, every decoder) | 2 386 520 bytes |
| `AudioKit` over a WAV-only registry | 1 448 920 bytes |
| low-level API with a WAV-only registry | 1 436 504 bytes |

The encoders are linked only by the apps that call `Transcode` or `Normalize` to a file.
