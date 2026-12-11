# Repository layout and building

| Path | Contents |
|---|---|
| `src/OneAudio/` | the library; `Kernels/` is the only place unsafe code may live in it |
| `src/OneAudio.Devices/` | audio devices (playback and capture, `RecursiveAI.OneAudio.Devices`); `Interop/` is the only place unsafe code may live in it |
| `tests/OneAudio.Tests/` | xUnit v3 tests |
| `tests/OneAudio.Devices.Tests/` | xUnit v3 tests for the device layer |
| `tests/OneAudio.AotSmoke/` | NativeAOT console app: decode every format, encode, mix, meter, devices |
| `tests/OneAudio.AotSize/` | three tiny NativeAOT apps for comparing published size (`-p:Variant=` default, kit or wav) |
| `bench/OneAudio.Benchmarks/` | BenchmarkDotNet |
| `fuzz/` | SharpFuzz targets |
| `tools/` | corpus fetch script, test-data generators |

## Building

`dotnet build OneAudio.slnx` and `dotnet test --project tests/OneAudio.Tests/OneAudio.Tests.csproj`. Build output goes to `$ONEAUDIO_ARTIFACTS` (default: `.oneaudio-artifacts` beside the checkout), never into the tree. Third-party test material is downloaded by `tools/fetch-corpus.sh` and `tools/fetch-aac-conformance.sh` and never committed.

## Clean room

The codecs are written from the published specifications (RIFF/WAVE, RFC 3533, Vorbis I, RFC 6716/8251, RFC 9639, ISO/IEC 11172-3, ISO/IEC 14496-12, RFC 4867, the 3GPP AMR, AMR-WB and Enhanced aacPlus specifications with their reference code, ITU-R BS.1770). Other implementations are used only as black-box test oracles.
