# RecursiveAI.OneAudio.Devices

**Audio playback and capture for [RecursiveAI.OneAudio](https://www.nuget.org/packages/RecursiveAI.OneAudio) on Windows, macOS, Linux, iOS and Android**, over WASAPI, Core Audio, ALSA and AAudio, through the operating system's own libraries and with no dependencies beyond the .NET base class library. Streams follow the default device, reopen after a lost device and report counters read from the device's own clock. NativeAOT and trimming work.

```
dotnet add package RecursiveAI.OneAudio.Devices
```

```csharp
using OneAudio;

var mixer = Audio.CreateMixer();                           // 48 kHz stereo, limiter on the master
using var output = Audio.Play(mixer);                      // the default output device
mixer.Play("take.wav", new PlayOptions { Gain = 0.8f, Pan = -0.3f });   // linear gain; pan -1 (left) to 1 (right)
Thread.Sleep(1000);
Console.WriteLine(output.Counters);                        // frames written and played, peak, underruns, losses, reopens
```

`Audio.CreateInput()` records from the default input. Device listing, exclusive mode on Windows, iOS audio sessions and each backend's behaviour are described in the [API overview](https://github.com/recursive-ai-oss/oneaudio-csharp/blob/main/docs/api.md#devices-recursiveaioneaudiodevices). See the [README](https://github.com/recursive-ai-oss/oneaudio-csharp#readme) for the library as a whole.

On Android, a stream may be opened on any thread, also while the main thread is blocked: the backend imports no native function, so none is resolved by way of the main thread ([dotnet/android#12826](https://github.com/dotnet/android/issues/12826)). No preparation call is needed.

Licensed under MIT OR Apache-2.0, © Recursive AI, LLC.
