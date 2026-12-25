namespace OneAudio.Devices;

/// <summary>
/// An operating-system audio API, or a stand-in for one. Backends are written against this seam; applications rarely touch it
/// except to plug in their own (for example a browser backend) with <see cref="AudioDevices.UseBackend"/>.
/// </summary>
public interface IAudioDeviceBackend
{
    /// <summary>A short name for diagnostics, such as <c>alsa</c>.</summary>
    string Name { get; }

    /// <summary>The API behind the backend.</summary>
    DeviceBackendKind Kind { get; }

    /// <summary>
    /// When true nothing paces the backend's streams and the package starts no thread of its own: the caller advances the device with
    /// <see cref="AudioOutputDevice.Advance"/> (whose streams implement <see cref="IManualDevice"/>), and that call also does the supervisor's work.
    /// <see cref="ManualBackend"/> is manual; a single-threaded host can write its own.
    /// </summary>
    bool IsManual { get; }

    /// <summary>
    /// True when the backend itself calls <see cref="IDeviceEngine.NotifyDefaultChanged"/> and <see cref="IDeviceEngine.NotifyDevicesChanged"/>;
    /// otherwise a stream following the default polls <see cref="GetDefault"/> about once a second while it runs, and when it
    /// is resumed: a suspended device wakes nothing.
    /// </summary>
    bool NotifiesDeviceChanges { get; }

    /// <summary>Whether the operating-system audio library could be loaded here. Never throws.</summary>
    bool IsAvailable { get; }

    /// <summary>Lists devices of one direction. Allocates; call from a control thread. Returns an empty list when the audio system is unavailable.</summary>
    /// <param name="direction">Playback or capture devices.</param>
    IReadOnlyList<AudioDeviceInfo> List(DeviceDirection direction);

    /// <summary>The device the system currently uses by default, or <see langword="null"/> when there is none. Cheap enough to call once a second.</summary>
    /// <param name="direction">Playback or capture.</param>
    AudioDeviceInfo? GetDefault(DeviceDirection direction);

    /// <summary>
    /// Opens a stream without starting it. The caller owns the stream and must dispose it (the output and input devices do, on every path);
    /// disposing releases the device and guarantees no callback is running. Never throws for an unavailable device: failure returns false with a reason. The stream must
    /// honour <see cref="DeviceStreamOptions.SampleRate"/> and <see cref="DeviceStreamOptions.Channels"/> (converting in the operating
    /// system or itself) and run in 32-bit float. After <see cref="IOpenDevice.Start"/> it calls <paramref name="engine"/>
    /// from the device thread.
    /// </summary>
    /// <param name="direction">Playback or capture.</param>
    /// <param name="options">What to open; <see cref="DeviceStreamOptions.DeviceId"/> null means the system default.</param>
    /// <param name="engine">Where the stream sends audio and notifications.</param>
    /// <param name="stream">The unstarted stream on success.</param>
    /// <param name="reason">Why the open failed; empty on success.</param>
    bool TryOpen(DeviceDirection direction, DeviceStreamOptions options, IDeviceEngine engine, out IOpenDevice? stream, out string reason);
}

/// <summary>
/// Implemented, besides <see cref="IOpenDevice"/>, by streams that need no thread of their own: the program moves their clock by calling
/// <see cref="AudioOutputDevice.Advance"/>. This is how a single-threaded host (a browser, a game loop that owns the audio pump) drives a device,
/// with a backend whose <see cref="IAudioDeviceBackend.IsManual"/> is true. In manual mode the package starts no thread at all.
/// </summary>
public interface IManualDevice
{
    /// <summary>
    /// Runs the stream for <paramref name="frames"/> device frames on the calling thread: asks the engine for audio (<see cref="IDeviceEngine.Render"/>) or
    /// hands it the captured audio (<see cref="IDeviceEngine.Capture"/>) in whatever block sizes suit the device, and moves its position.
    /// </summary>
    /// <param name="frames">How many frames to run.</param>
    /// <returns>The frames actually run; 0 when the stream is paused or lost.</returns>
    int Advance(int frames);

    /// <summary>
    /// How many frames the device would like next, for hosts that fill a device-side buffer (for example the free space in a worklet's ring);
    /// 0 (the default) means it does not say and the host chooses.
    /// </summary>
    int WantedFrames => 0;
}

/// <summary>An open, negotiated device stream. The program that opened it (the engine, through <see cref="IAudioDeviceBackend.TryOpen"/>) disposes it: after <see cref="IDisposable.Dispose"/> no callback is running and the device is released. Its members may be called from any thread unless stated.</summary>
public interface IOpenDevice : IDisposable
{
    /// <summary>The format the stream runs at (equal to the one asked for).</summary>
    AudioDeviceFormat Format { get; }

    /// <summary>
    /// The device this stream really opened, or <see langword="null"/> when the backend cannot name it (a browser's audio context, say).
    /// Null means "unknown", not "different": the package never reads it as a change of the default device, so it neither reopens the
    /// stream nor counts a default switch because of it. Polling compares the stream's device with <see cref="IAudioDeviceBackend.GetDefault"/>
    /// only when both are known; a backend that can see the default change says so with <see cref="IDeviceEngine.NotifyDefaultChanged"/>.
    /// </summary>
    AudioDeviceInfo? Device { get; }

    /// <summary>The negotiated period in frames.</summary>
    int PeriodFrames { get; }

    /// <summary>The negotiated total buffer in frames.</summary>
    int BufferFrames { get; }

    /// <summary>
    /// Frames the device has consumed (output) or captured (input) since this stream started, read from the device's own clock or
    /// position. Monotonic, thread-safe, cheap.
    /// </summary>
    long FramesPlayed { get; }

    /// <summary>Audio queued ahead of the speaker (output) or waiting to be read (input), in frames, as last measured; may be 0 when the backend cannot tell.</summary>
    int QueuedFrames { get; }

    /// <summary>Route and session extras for diagnostics, or <see langword="null"/>.</summary>
    string? Detail { get; }

    /// <summary>
    /// A short, backend-defined state word for diagnostics, such as <c>awaiting_gesture</c> for a browser context that is waiting for a user
    /// gesture before it may play; <see langword="null"/> (the default) when the backend has nothing to say. It is shown after the route
    /// extras in <see cref="AudioOutputDevice.Detail"/> and on its own as <see cref="AudioOutputDevice.StateText"/>. Read from control threads; it may allocate.
    /// </summary>
    string? StateText => null;

    /// <summary>Starts the device's callbacks. Returns false with a reason when the device refuses.</summary>
    bool Start(out string reason);

    /// <summary>Stops the callbacks but keeps the device open. When it returns no callback is running. May be started again.</summary>
    void Pause();

    /// <summary>
    /// Throws away the frames queued on the device and not yet played, and goes on running if it was running. On success
    /// <see cref="FramesPlayed"/> has moved past them, so it stays comparable with the frames rendered for this stream.
    /// The default does nothing and returns false, for a device that cannot take back what it was given.
    /// </summary>
    /// <param name="playedFrames">The stream's position when the queue was dropped, before moving past it.</param>
    /// <param name="discardedFrames">The number of frames thrown away.</param>
    /// <returns>False when the queued audio is still going to play.</returns>
    bool Discard(out long playedFrames, out long discardedFrames)
    {
        playedFrames = 0;
        discardedFrames = 0;
        return false;
    }
}

/// <summary>
/// What a device stream talks to: the engine owned by <see cref="AudioOutputDevice"/> or <see cref="AudioInputDevice"/>. The first two
/// members are called from the stream's real-time thread; the notifications from any thread. All of them are allocation-free,
/// lock-free and never throw.
/// </summary>
public interface IDeviceEngine
{
    /// <summary>
    /// Output: the stream asks for the next block. <paramref name="interleaved"/> is the device buffer (or a scratch the stream copies
    /// from); the engine overwrites it with limited samples. A stream calls it with any block size.
    /// </summary>
    /// <param name="interleaved">A whole number of frames at the stream's format.</param>
    void Render(Span<float> interleaved);

    /// <summary>Input: the stream delivers a captured block.</summary>
    /// <param name="interleaved">A whole number of frames at the stream's format.</param>
    void Capture(ReadOnlySpan<float> interleaved);

    /// <summary>The device went away; the engine reopens (or falls back to silence). The stream stays valid for disposal.</summary>
    /// <param name="reason">A short constant text, or <see langword="null"/>.</param>
    void NotifyLost(string? reason);

    /// <summary>The device ran dry (output) or overflowed (input) by about this many frames.</summary>
    /// <param name="frames">The size of the gap, or 0 when unknown.</param>
    void NotifyXrun(int frames);

    /// <summary>
    /// Reports the device's own cumulative underrun count for this stream, for backends whose audio API counts them (an xrun counter);
    /// it becomes <see cref="DeviceCounters.DeviceUnderruns"/>, summed over reopens. Only increases are taken. Optional: a backend with no such
    /// counter never calls it. Implementations of <see cref="IDeviceEngine"/> outside this package need not provide it.
    /// </summary>
    /// <param name="total">The device's count since this stream opened.</param>
    void NotifyDeviceUnderruns(long total)
    {
    }

    /// <summary>The system changed its default device for this direction. Only the engine's own follow-default policy decides what happens next.</summary>
    void NotifyDefaultChanged();

    /// <summary>The set of devices changed (hot-plug); raises <see cref="AudioDevices.DevicesChanged"/>.</summary>
    void NotifyDevicesChanged();

    /// <summary>The system took the device away (<paramref name="began"/> true) or gave it back (false).</summary>
    /// <param name="began">True when the interruption started.</param>
    void NotifyInterruption(bool began);
}
