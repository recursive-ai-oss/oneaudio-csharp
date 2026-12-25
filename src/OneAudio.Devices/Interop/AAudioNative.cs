using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OneAudio.Devices.Interop;

/// <summary>
/// The AAudio calls the Android backend uses (Android NDK reference, "Audio" module; API level 26 or later). The library is loaded on first use, so
/// a system without it just has no devices. Calls added after level 26 (usage, content type, input preset, MMAP query) are optional.
/// </summary>
/// <remarks>
/// Every function is looked up by name and called through its address; none is imported. .NET for Android (seen with .NET 10 on CoreCLR)
/// resolves an import of a system library first used off the main thread by way of the main thread, and waits seconds for each function when
/// that thread is blocked, for instance on the thread that is opening the stream (dotnet/android issue 12826).
/// </remarks>
internal static unsafe class AAudioNative
{
    private const string Lib = "libaaudio.so";

    public const int Ok = 0;
    public const int ErrorDisconnected = -899;

    public const int DirectionOutput = 0;
    public const int DirectionInput = 1;
    public const int FormatPcmFloat = 2;
    public const int SharingShared = 1;
    public const int PerformanceNone = 10;
    public const int PerformanceLowLatency = 12;
    public const int UsageMedia = 1;
    public const int UsageGame = 14;
    public const int ContentMusic = 2;
    public const int ContentMovie = 3;
    public const int ContentSonification = 4;
    public const int InputPresetGeneric = 1;

    public const int StateStarting = 3;
    public const int StateStarted = 4;
    public const int StatePausing = 5;
    public const int StatePaused = 6;
    public const int StateFlushed = 8;
    public const int StateStopping = 9;
    public const int StateStopped = 10;
    public const int StateDisconnected = 13;

    /// <summary>CLOCK_MONOTONIC, the clock <c>AAudioStream_getTimestamp</c> reports against.</summary>
    public const int ClockMonotonic = 1;

    private static readonly nint Library = NativeLibrary.TryLoad(Lib, out nint library) ? library : 0; // kept for the life of the process

    private static readonly nint PCreateStreamBuilder = Find(Library, "AAudio_createStreamBuilder");
    private static readonly nint PBuilderDelete = Find(Library, "AAudioStreamBuilder_delete");
    private static readonly nint PSetDeviceId = Find(Library, "AAudioStreamBuilder_setDeviceId");
    private static readonly nint PSetDirection = Find(Library, "AAudioStreamBuilder_setDirection");
    private static readonly nint PSetFormat = Find(Library, "AAudioStreamBuilder_setFormat");
    private static readonly nint PSetChannelCount = Find(Library, "AAudioStreamBuilder_setChannelCount");
    private static readonly nint PSetSampleRate = Find(Library, "AAudioStreamBuilder_setSampleRate");
    private static readonly nint PSetSharingMode = Find(Library, "AAudioStreamBuilder_setSharingMode");
    private static readonly nint PSetPerformanceMode = Find(Library, "AAudioStreamBuilder_setPerformanceMode");
    private static readonly nint PSetBufferCapacity = Find(Library, "AAudioStreamBuilder_setBufferCapacityInFrames");
    private static readonly nint POpenStream = Find(Library, "AAudioStreamBuilder_openStream");
    private static readonly nint PClose = Find(Library, "AAudioStream_close");
    private static readonly nint PRequestStart = Find(Library, "AAudioStream_requestStart");
    private static readonly nint PRequestPause = Find(Library, "AAudioStream_requestPause");
    private static readonly nint PRequestFlush = Find(Library, "AAudioStream_requestFlush");
    private static readonly nint PRequestStop = Find(Library, "AAudioStream_requestStop");
    private static readonly nint PGetState = Find(Library, "AAudioStream_getState");
    private static readonly nint PWaitForStateChange = Find(Library, "AAudioStream_waitForStateChange");
    private static readonly nint PGetSampleRate = Find(Library, "AAudioStream_getSampleRate");
    private static readonly nint PGetChannelCount = Find(Library, "AAudioStream_getChannelCount");
    private static readonly nint PGetDeviceId = Find(Library, "AAudioStream_getDeviceId");
    private static readonly nint PGetFramesPerBurst = Find(Library, "AAudioStream_getFramesPerBurst");
    private static readonly nint PGetBufferSize = Find(Library, "AAudioStream_getBufferSizeInFrames");
    private static readonly nint PGetBufferCapacity = Find(Library, "AAudioStream_getBufferCapacityInFrames");
    private static readonly nint PSetBufferSize = Find(Library, "AAudioStream_setBufferSizeInFrames");
    private static readonly nint PGetFramesWritten = Find(Library, "AAudioStream_getFramesWritten");
    private static readonly nint PGetFramesRead = Find(Library, "AAudioStream_getFramesRead");
    private static readonly nint PGetXRunCount = Find(Library, "AAudioStream_getXRunCount");
    private static readonly nint PGetTimestamp = Find(Library, "AAudioStream_getTimestamp");
    private static readonly nint PNativeWrite = Find(Library, "AAudioStream_write");
    private static readonly nint PNativeRead = Find(Library, "AAudioStream_read");

    private static readonly nint PSetUsage = Find(Library, "AAudioStreamBuilder_setUsage"); // optional
    private static readonly nint PSetContentType = Find(Library, "AAudioStreamBuilder_setContentType"); // optional
    private static readonly nint PSetInputPreset = Find(Library, "AAudioStreamBuilder_setInputPreset"); // optional
    private static readonly nint PIsMMapUsed = Find(Library, "AAudioStream_isMMapUsed"); // optional

    private static readonly nint PSetPriority = Find(NativeLibrary.TryLoad("libc.so", out nint libc) ? libc : 0, "setpriority"); // optional

    /// <summary>Whether libaaudio can be loaded here and has the calls of API level 26. Checked once.</summary>
    public static bool IsPresent { get; } =
        PCreateStreamBuilder != 0 && PBuilderDelete != 0 && PSetDeviceId != 0 && PSetDirection != 0 &&
        PSetFormat != 0 && PSetChannelCount != 0 && PSetSampleRate != 0 && PSetSharingMode != 0 &&
        PSetPerformanceMode != 0 && PSetBufferCapacity != 0 && POpenStream != 0 && PClose != 0 &&
        PRequestStart != 0 && PRequestPause != 0 && PRequestFlush != 0 && PRequestStop != 0 &&
        PGetState != 0 && PWaitForStateChange != 0 && PGetSampleRate != 0 && PGetChannelCount != 0 &&
        PGetDeviceId != 0 && PGetFramesPerBurst != 0 && PGetBufferSize != 0 && PGetBufferCapacity != 0 &&
        PSetBufferSize != 0 && PGetFramesWritten != 0 && PGetFramesRead != 0 && PGetXRunCount != 0 &&
        PGetTimestamp != 0 && PNativeWrite != 0 && PNativeRead != 0;

    private static nint Find(nint library, string name) => library != 0 && NativeLibrary.TryGetExport(library, name, out nint address) ? address : 0;

    /// <summary>Usage and content type (API level 28). Older systems keep their default, which is fine.</summary>
    public static void TrySetUsage(nint builder, int usage, int contentType)
    {
        if (PSetUsage != 0)
        {
            ((delegate* unmanaged<nint, int, void>)PSetUsage)(builder, usage);
        }

        if (PSetContentType != 0)
        {
            ((delegate* unmanaged<nint, int, void>)PSetContentType)(builder, contentType);
        }
    }

    /// <summary>The capture preset (API level 28).</summary>
    public static void TrySetInputPreset(nint builder, int preset)
    {
        if (PSetInputPreset != 0)
        {
            ((delegate* unmanaged<nint, int, void>)PSetInputPreset)(builder, preset);
        }
    }

    /// <summary>Whether the stream runs on the low-latency MMAP path; false when the system cannot say.</summary>
    public static bool IsMMapUsed(nint stream) =>
        PIsMMapUsed != 0 && ((delegate* unmanaged<nint, byte>)PIsMMapUsed)(stream) != 0;

    /// <summary>The monotonic clock in nanoseconds, the same clock as <c>CLOCK_MONOTONIC</c> on Linux and Android.</summary>
    public static long MonotonicNanoseconds()
    {
        long ticks = Stopwatch.GetTimestamp();
        return Stopwatch.Frequency == 1_000_000_000 ? ticks : (long)(ticks * (1_000_000_000.0 / Stopwatch.Frequency));
    }

    public static int CreateStreamBuilder(out nint builder)
    {
        fixed (nint* builderAddress = &builder)
        {
            return ((delegate* unmanaged<nint*, int>)PCreateStreamBuilder)(builderAddress);
        }
    }

    public static int BuilderDelete(nint builder) =>
        ((delegate* unmanaged<nint, int>)PBuilderDelete)(builder);

    public static void SetDeviceId(nint builder, int id) =>
        ((delegate* unmanaged<nint, int, void>)PSetDeviceId)(builder, id);

    public static void SetDirection(nint builder, int direction) =>
        ((delegate* unmanaged<nint, int, void>)PSetDirection)(builder, direction);

    public static void SetFormat(nint builder, int format) =>
        ((delegate* unmanaged<nint, int, void>)PSetFormat)(builder, format);

    public static void SetChannelCount(nint builder, int channels) =>
        ((delegate* unmanaged<nint, int, void>)PSetChannelCount)(builder, channels);

    public static void SetSampleRate(nint builder, int rate) =>
        ((delegate* unmanaged<nint, int, void>)PSetSampleRate)(builder, rate);

    public static void SetSharingMode(nint builder, int mode) =>
        ((delegate* unmanaged<nint, int, void>)PSetSharingMode)(builder, mode);

    public static void SetPerformanceMode(nint builder, int mode) =>
        ((delegate* unmanaged<nint, int, void>)PSetPerformanceMode)(builder, mode);

    public static void SetBufferCapacity(nint builder, int frames) =>
        ((delegate* unmanaged<nint, int, void>)PSetBufferCapacity)(builder, frames);

    public static int OpenStream(nint builder, out nint stream)
    {
        fixed (nint* streamAddress = &stream)
        {
            return ((delegate* unmanaged<nint, nint*, int>)POpenStream)(builder, streamAddress);
        }
    }

    public static int Close(nint stream) =>
        ((delegate* unmanaged<nint, int>)PClose)(stream);

    public static int RequestStart(nint stream) =>
        ((delegate* unmanaged<nint, int>)PRequestStart)(stream);

    public static int RequestPause(nint stream) =>
        ((delegate* unmanaged<nint, int>)PRequestPause)(stream);

    public static int RequestFlush(nint stream) =>
        ((delegate* unmanaged<nint, int>)PRequestFlush)(stream);

    public static int RequestStop(nint stream) =>
        ((delegate* unmanaged<nint, int>)PRequestStop)(stream);

    public static int GetState(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetState)(stream);

    public static int WaitForStateChange(nint stream, int inputState, out int nextState, long timeoutNanoseconds)
    {
        fixed (int* nextStateAddress = &nextState)
        {
            return ((delegate* unmanaged<nint, int, int*, long, int>)PWaitForStateChange)(stream, inputState, nextStateAddress, timeoutNanoseconds);
        }
    }

    public static int GetSampleRate(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetSampleRate)(stream);

    public static int GetChannelCount(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetChannelCount)(stream);

    public static int GetDeviceId(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetDeviceId)(stream);

    public static int GetFramesPerBurst(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetFramesPerBurst)(stream);

    public static int GetBufferSize(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetBufferSize)(stream);

    public static int GetBufferCapacity(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetBufferCapacity)(stream);

    public static int SetBufferSize(nint stream, int frames) =>
        ((delegate* unmanaged<nint, int, int>)PSetBufferSize)(stream, frames);

    public static long GetFramesWritten(nint stream) =>
        ((delegate* unmanaged<nint, long>)PGetFramesWritten)(stream);

    public static long GetFramesRead(nint stream) =>
        ((delegate* unmanaged<nint, long>)PGetFramesRead)(stream);

    public static int GetXRunCount(nint stream) =>
        ((delegate* unmanaged<nint, int>)PGetXRunCount)(stream);

    public static int GetTimestamp(nint stream, int clockId, out long framePosition, out long timeNanoseconds)
    {
        fixed (long* framePositionAddress = &framePosition)
        fixed (long* timeNanosecondsAddress = &timeNanoseconds)
        {
            return ((delegate* unmanaged<nint, int, long*, long*, int>)PGetTimestamp)(stream, clockId, framePositionAddress, timeNanosecondsAddress);
        }
    }

    private static int NativeWrite(nint stream, float* buffer, int frames, long timeoutNanoseconds) =>
        ((delegate* unmanaged<nint, float*, int, long, int>)PNativeWrite)(stream, buffer, frames, timeoutNanoseconds);

    private static int NativeRead(nint stream, float* buffer, int frames, long timeoutNanoseconds) =>
        ((delegate* unmanaged<nint, float*, int, long, int>)PNativeRead)(stream, buffer, frames, timeoutNanoseconds);

    /// <summary>Writes the whole frames of <paramref name="samples"/>, or as many as fit in the time; returns the frames taken, or an error.</summary>
    public static int Write(nint stream, ReadOnlySpan<float> samples, int channels, long timeoutNanoseconds)
    {
        fixed (float* buffer = samples)
        {
            return NativeWrite(stream, buffer, samples.Length / channels, timeoutNanoseconds);
        }
    }

    /// <summary>Fills the whole frames of <paramref name="samples"/>, or as many as arrive in the time; returns the frames read, or an error.</summary>
    public static int Read(nint stream, Span<float> samples, int channels, long timeoutNanoseconds)
    {
        fixed (float* buffer = samples)
        {
            return NativeRead(stream, buffer, samples.Length / channels, timeoutNanoseconds);
        }
    }

    /// <summary>Gives the calling thread the priority of an audio thread, if the system allows it; .NET's thread priorities do nothing here.</summary>
    public static void RaiseThreadPriority()
    {
        // setpriority(PRIO_PROCESS, 0, ...) acts on the calling thread on Linux; -16 is Android's priority for audio threads.
        if (PSetPriority != 0)
        {
            _ = ((delegate* unmanaged<int, int, int, int>)PSetPriority)(0, 0, -16);
        }
    }
}
