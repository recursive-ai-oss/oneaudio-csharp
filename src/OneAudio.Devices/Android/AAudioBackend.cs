using OneAudio.Devices.Interop;

namespace OneAudio.Devices;

/// <summary>
/// Android audio through AAudio (the NDK's native audio API, Android 8.0 / API level 26 or later). Streams are shared, 32-bit float, low-latency
/// and fed by a thread of the stream's own with blocking writes (AAudio gets no callback to call).
/// <para>
/// AAudio cannot enumerate devices, so <see cref="List"/> shows one entry, the system default (id <c>default</c>); a specific device is opened by
/// the decimal Android audio device id passed as <see cref="DeviceStreamOptions.DeviceId"/>. When the system changes the route of a default
/// stream (headphones pulled, a Bluetooth device connected) it disconnects the stream; the stream reports that as a lost device and the
/// engine opens a new one on the new route. The rate and channel count must be the ones asked for: a system that gives a different rate
/// fails the open with a reason. Exclusive mode does not exist here. Capture needs the app to hold the microphone permission; without it
/// the open fails with the system's code.
/// </para>
/// <para>
/// A NativeAOT app built for <c>linux-bionic</c> runs on the Linux runtime, so this backend is chosen on Linux too when the process is an
/// Android one (the <c>ANDROID_ROOT</c> variable every Android process has is set).
/// </para>
/// </summary>
public sealed class AAudioBackend : IAudioDeviceBackend
{
    internal const string DefaultId = "default";

    /// <inheritdoc/>
    public string Name => "aaudio";

    /// <inheritdoc/>
    public DeviceBackendKind Kind => DeviceBackendKind.AAudio;

    /// <inheritdoc/>
    public bool IsManual => false;

    /// <inheritdoc/>
    public bool NotifiesDeviceChanges => false;

    /// <inheritdoc/>
    public bool IsAvailable => IsAndroidProcess() && AAudioNative.IsPresent;

    /// <summary>True in an Android process, whether it runs on the Android runtime or as a NativeAOT program on the Linux runtime.</summary>
    internal static bool IsAndroidProcess() =>
        OperatingSystem.IsAndroid() || (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ROOT")));

    /// <inheritdoc/>
    public IReadOnlyList<AudioDeviceInfo> List(DeviceDirection direction) =>
        IsAvailable ? [DefaultInfo(direction)] : [];

    /// <inheritdoc/>
    public AudioDeviceInfo? GetDefault(DeviceDirection direction) => IsAvailable ? DefaultInfo(direction) : null;

    private static AudioDeviceInfo DefaultInfo(DeviceDirection direction) =>
        new(DefaultId, "System default", direction, true, 0, 0, 0, DeviceBackendKind.AAudio);

    /// <inheritdoc/>
    public bool TryOpen(DeviceDirection direction, DeviceStreamOptions options, IDeviceEngine engine, out IOpenDevice? stream, out string reason)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(engine);
        stream = null;
        if (!IsAvailable)
        {
            reason = "AAudio is not available (Android 8.0 or later has it)";
            return false;
        }

        if (options.Mode == ShareMode.Exclusive)
        {
            reason = "AAudio streams here are shared; exclusive mode is not offered on Android";
            return false;
        }

        if (!AAudioLogic.TryParseDeviceId(options.DeviceId, out int deviceId))
        {
            reason = $"'{options.DeviceId}' is not an AAudio device id (use 'default' or the decimal Android audio device id)";
            return false;
        }

        try
        {
            return Open(direction, options, engine, deviceId, out stream, out reason);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            reason = "AAudio is not available: " + e.Message;
            return false;
        }
    }

    private static bool Open(DeviceDirection direction, DeviceStreamOptions o, IDeviceEngine engine, int deviceId, out IOpenDevice? stream, out string reason)
    {
        stream = null;
        int result = AAudioNative.CreateStreamBuilder(out nint builder);
        if (result != AAudioNative.Ok || builder == 0)
        {
            reason = $"AAudio could not create a stream builder (code {result})";
            return false;
        }

        var client = new AAudioStream(direction, engine, new AudioDeviceFormat(o.SampleRate, o.Channels));
        nint native = 0;
        try
        {
            bool output = direction == DeviceDirection.Output;
            AAudioNative.SetDirection(builder, output ? AAudioNative.DirectionOutput : AAudioNative.DirectionInput);
            AAudioNative.SetFormat(builder, AAudioNative.FormatPcmFloat);
            AAudioNative.SetChannelCount(builder, o.Channels);
            AAudioNative.SetSampleRate(builder, o.SampleRate);
            AAudioNative.SetSharingMode(builder, AAudioNative.SharingShared);
            bool game = !output || o.Purpose == AudioStreamPurpose.Game;
            AAudioNative.SetPerformanceMode(builder, game ? AAudioNative.PerformanceLowLatency : AAudioNative.PerformanceNone);
            if (deviceId != 0)
            {
                AAudioNative.SetDeviceId(builder, deviceId);
            }

            if (output)
            {
                // The system applies its volume, ducking and power policy by these.
                (int usage, int content) = o.Purpose switch
                {
                    AudioStreamPurpose.Music => (AAudioNative.UsageMedia, AAudioNative.ContentMusic),
                    AudioStreamPurpose.Movie => (AAudioNative.UsageMedia, AAudioNative.ContentMovie),
                    _ => (AAudioNative.UsageGame, AAudioNative.ContentSonification),
                };
                AAudioNative.TrySetUsage(builder, usage, content);
            }
            else
            {
                AAudioNative.TrySetInputPreset(builder, AAudioNative.InputPresetGeneric);
                int capacity = o.CaptureBufferMilliseconds * o.SampleRate / 1000;
                if (capacity > 0)
                {
                    AAudioNative.SetBufferCapacity(builder, capacity);
                }
            }

            result = AAudioNative.OpenStream(builder, out native);
            if (result != AAudioNative.Ok || native == 0)
            {
                reason = $"AAudio could not open the {(output ? "output" : "input")} stream (code {result})";
                return false;
            }

            int rate = AAudioNative.GetSampleRate(native);
            int channels = AAudioNative.GetChannelCount(native);
            if (rate != o.SampleRate || channels != o.Channels)
            {
                reason = $"AAudio opened {rate} Hz x {channels} instead of the {o.SampleRate} Hz x {o.Channels} asked for";
                _ = AAudioNative.Close(native);
                return false;
            }

            int burst = Math.Max(AAudioNative.GetFramesPerBurst(native), 16);
            int capacityFrames = AAudioNative.GetBufferCapacity(native);
            // The frames moved at a time: what was asked for, or whole bursts of at least 5 ms, so that the thread does not wake needlessly
            // often. The buffer holds at least two such blocks, so that one is being heard while the next is made.
            int block = o.PeriodFrames > 0 ? o.PeriodFrames : (rate / 200 + burst - 1) / burst * burst;
            if (capacityFrames > 0)
            {
                block = Math.Min(block, Math.Max(capacityFrames / 2, 1));
            }

            int target = AAudioLogic.BufferTarget(burst, capacityFrames, o.BufferFrames, o.LatencyMilliseconds, rate);
            if (output && o.BufferFrames <= 0)
            {
                target = AAudioLogic.BufferTarget(burst, capacityFrames, Math.Max(target, 2 * block) + block, o.LatencyMilliseconds, rate);
            }
            int actual = AAudioNative.SetBufferSize(native, target);
            int buffer = actual > 0 ? actual : AAudioNative.GetBufferSize(native);

            int actualId = AAudioNative.GetDeviceId(native);
            string detail = $"aaudio {(AAudioNative.IsMMapUsed(native) ? "mmap" : "legacy path")}, device {actualId}";
            var info = DefaultInfo(direction);
            if (deviceId != 0)
            {
                info = new AudioDeviceInfo(deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture), "Android audio device " + deviceId, direction, false, 0, 0, 0, DeviceBackendKind.AAudio);
            }

            client.Attach(native, info, block, Math.Max(buffer, burst), detail);
            stream = client;
            reason = string.Empty;
            return true;
        }
        catch
        {
            // Not a catch-all in effect: it only releases what was opened and rethrows.
            if (native != 0)
            {
                _ = AAudioNative.Close(native);
            }

            throw;
        }
        finally
        {
            _ = AAudioNative.BuilderDelete(builder);
        }
    }
}
