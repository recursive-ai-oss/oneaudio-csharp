using System.Threading;
using OneAudio.Devices.Interop;

namespace OneAudio.Devices;

/// <summary>
/// One open AAudio stream, fed by a thread of its own with AAudio's blocking write (or read). No callback is given to AAudio: on arm64, the
/// system checks where its libraries' indirect calls go, and a call from them into code a .NET runtime made while running ends the process.
/// The thread allocates nothing once it runs. The device's own counters supply the position (timestamp, frames read) and the xrun count.
/// </summary>
internal sealed class AAudioStream : IOpenDevice
{
    private static readonly long s_waitNanoseconds = 2_000_000_000;

    private const long TransferNanoseconds = 100_000_000; // how long one write or read may block before the stream is looked at again

    private readonly DeviceDirection _direction;
    private readonly IDeviceEngine _engine;
    private nint _stream;
    private string? _detail;
    private int _burst;
    private int _buffer;
    private AudioDeviceInfo _info;
    private int _closing;
    private readonly object _gate = new();
    private Thread? _thread;
    private float[] _block = [];
    private bool _wanted; // under _gate: the thread is to move sound
    private bool _busy; // under _gate: the thread is moving a block
    private bool _done; // under _gate: the thread has ended
    private bool _closeWanted; // under _gate: the thread is to close the stream as it ends
    private int _lost;
    private int _seenXruns;
    private long _played;
    private long _flushed; // frames thrown away that the device's counter of frames read does not include
    private long _skew; // frames thrown away that the device's timestamps do not include
    private long _flushMark; // frames written at a flush after which no timestamp has been looked at yet; 0 for none
    private long _flushPosition; // the timestamps' position at that flush
    private long _startTime; // when the stream was last started
    private bool _running;

    public AAudioStream(DeviceDirection direction, IDeviceEngine engine, AudioDeviceFormat format)
    {
        _direction = direction;
        _engine = engine;
        Format = format;
    }

    /// <summary>Completes construction once the system has opened the stream.</summary>
    /// <param name="stream">The open AAudio stream.</param>
    /// <param name="info">The device it is on.</param>
    /// <param name="block">Frames moved at a time.</param>
    /// <param name="buffer">Frames the stream's buffer holds.</param>
    /// <param name="detail">What to say about the stream.</param>
    internal void Attach(nint stream, AudioDeviceInfo info, int block, int buffer, string detail)
    {
        _stream = stream;
        _info = info;
        _burst = block;
        _buffer = buffer;
        _detail = detail;
        _block = GC.AllocateArray<float>(block * Format.Channels, pinned: true);
    }

    public AudioDeviceFormat Format { get; }

    public AudioDeviceInfo? Device => _info;

    public int PeriodFrames => _burst;

    public int BufferFrames => _buffer;

    public string? Detail => _detail;

    public int QueuedFrames
    {
        get
        {
            if (Volatile.Read(ref _closing) != 0 || _stream == 0)
            {
                return 0;
            }

            long written = AAudioNative.GetFramesWritten(_stream);
            long read = AAudioNative.GetFramesRead(_stream);
            read += Flushed(written, read);
            // Output: written by the program, not yet read by the device. Input: written by the device, not yet read by the program.
            return (int)Math.Clamp(written - read, 0, int.MaxValue);
        }
    }

    public long FramesPlayed
    {
        get
        {
            if (Volatile.Read(ref _closing) != 0 || _stream == 0)
            {
                return Volatile.Read(ref _played);
            }

            long previous = Volatile.Read(ref _played);
            long now;
            if (_direction == DeviceDirection.Output)
            {
                long read = AAudioNative.GetFramesRead(_stream);
                long flushed = Flushed(AAudioNative.GetFramesWritten(_stream), read);
                read += flushed;
                if (AAudioNative.GetTimestamp(_stream, AAudioNative.ClockMonotonic, out long position, out long time) != AAudioNative.Ok)
                {
                    now = Math.Max(read, previous);
                }
                else
                {
                    long mark = Volatile.Read(ref _flushMark);
                    if (mark != 0 && time <= Volatile.Read(ref _startTime))
                    {
                        now = previous; // the timestamp is from before the flush
                    }
                    else
                    {
                        if (mark != 0)
                        {
                            long age = AAudioNative.MonotonicNanoseconds() - time;
                            Volatile.Write(ref _skew, AAudioLogic.FlushSkew(position, age, mark, _flushPosition, read, Format.SampleRate));
                            Volatile.Write(ref _flushMark, 0);
                        }

                        now = AAudioLogic.PlayedFrames(position + Volatile.Read(ref _skew), time, AAudioNative.MonotonicNanoseconds(), Format.SampleRate, read, previous);
                    }
                }
            }
            else
            {
                // Captured frames are the ones the device has written into its buffer.
                now = Math.Max(AAudioNative.GetFramesWritten(_stream), previous);
            }

            // Monotonic across threads: only ever move forward.
            while (now > previous)
            {
                long seen = Interlocked.CompareExchange(ref _played, now, previous);
                if (seen == previous)
                {
                    break;
                }

                previous = seen;
            }

            return Math.Max(now, previous);
        }
    }

    public bool Start(out string reason)
    {
        reason = string.Empty;
        if (Volatile.Read(ref _lost) != 0)
        {
            reason = "the device was lost";
            return false;
        }

        Volatile.Write(ref _startTime, AAudioNative.MonotonicNanoseconds());
        int rc = AAudioNative.RequestStart(_stream);
        if (rc != AAudioNative.Ok)
        {
            reason = $"AAudio could not start the stream (code {rc})";
            if (rc == AAudioNative.ErrorDisconnected)
            {
                Lose("AAudio device disconnected");
            }

            return false;
        }

        _running = true;
        lock (_gate)
        {
            _wanted = true;
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "AAudio " + _direction, Priority = ThreadPriority.Highest };
                _thread.Start();
            }

            Monitor.PulseAll(_gate);
        }

        return true;
    }

    // Flushing may or may not advance the counter of frames read. Should it do so late, the sum would pass what was written.
    private long Flushed(long written, long read)
    {
        long flushed = Volatile.Read(ref _flushed);
        if (flushed > 0 && read + flushed > written)
        {
            Volatile.Write(ref _flushed, 0);
            return 0;
        }

        return flushed;
    }

    public bool Discard(out long playedFrames, out long discardedFrames)
    {
        playedFrames = 0;
        discardedFrames = 0;
        if (_direction != DeviceDirection.Output || Volatile.Read(ref _lost) != 0 || Volatile.Read(ref _closing) != 0)
        {
            return false;
        }

        // AAudio flushes only a paused or stopped stream.
        bool running = _running;
        if (running)
        {
            Pause();
        }

        long played = FramesPlayed;
        long presented = AAudioNative.GetTimestamp(_stream, AAudioNative.ClockMonotonic, out long at, out _) == AAudioNative.Ok
            ? at
            : played - _skew;
        bool flushed = AAudioNative.RequestFlush(_stream) == AAudioNative.Ok;
        if (flushed)
        {
            WaitUntilSettled(AAudioNative.StateFlushed);
            long written = AAudioNative.GetFramesWritten(_stream);
            Volatile.Write(ref _flushed, Math.Max(0, written - AAudioNative.GetFramesRead(_stream)));
            playedFrames = Math.Min(played, written);
            discardedFrames = written - playedFrames;
            Volatile.Write(ref _played, Math.Max(written, played));
            _flushPosition = presented;
            Volatile.Write(ref _flushMark, written);
        }

        if (running && !Start(out string reason))
        {
            Lose(reason);
        }

        return flushed;
    }

    public void Pause()
    {
        // The thread finishes its block while the stream still runs, so that none of it is left over.
        Park();
        _running = false;
        if (Volatile.Read(ref _lost) != 0 || Volatile.Read(ref _closing) != 0)
        {
            return;
        }

        // An input stream cannot be paused in AAudio; stopping it keeps the stream open and it starts again the same way.
        bool input = _direction == DeviceDirection.Input;
        _ = input ? AAudioNative.RequestStop(_stream) : AAudioNative.RequestPause(_stream);
        WaitUntilSettled(input ? AAudioNative.StateStopped : AAudioNative.StatePaused);
            }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0 || _stream == 0)
        {
            return;
        }

        Thread? thread;
        lock (_gate)
        {
            _wanted = false;
            Monitor.PulseAll(_gate);
            thread = _thread;
        }

        // Whoever is last to use the stream closes it: a thread held up in the program's own render code must not find it gone.
        if (thread is not null && thread != Thread.CurrentThread)
        {
            _ = thread.Join(TimeSpan.FromSeconds(2));
        }

        lock (_gate)
        {
            if (thread is not null && !_done)
            {
                _closeWanted = true;
                return;
            }
        }

        Close();
    }

    private void Close()
    {
        _ = AAudioNative.RequestStop(_stream);
        WaitUntilSettled(AAudioNative.StateStopped);
        _ = AAudioNative.Close(_stream);
        _stream = 0;
    }

    // Stops the thread moving sound and waits (bounded) for the block it is on.
    private void Park()
    {
        lock (_gate)
        {
            _wanted = false;
            if (_thread == Thread.CurrentThread)
            {
                return;
            }

            long deadline = AAudioNative.MonotonicNanoseconds() + s_waitNanoseconds;
            while (_busy)
            {
                long remaining = deadline - AAudioNative.MonotonicNanoseconds();
                if (remaining <= 0 || !Monitor.Wait(_gate, TimeSpan.FromTicks(remaining / 100)))
                {
                    return;
                }
            }
        }
    }

    private void Run()
    {
        AAudioNative.RaiseThreadPriority();
        while (true)
        {
            lock (_gate)
            {
                while (!_wanted && Volatile.Read(ref _closing) == 0)
                {
                    _ = Monitor.Wait(_gate);
                }

                if (Volatile.Read(ref _closing) != 0)
                {
                    break;
                }

                _busy = true;
            }

            if (_direction == DeviceDirection.Output)
            {
                WriteBlock();
            }
            else
            {
                ReadBlock();
            }

            ReportXruns();
            lock (_gate)
            {
                _busy = false;
                Monitor.PulseAll(_gate);
            }
        }

        bool close;
        lock (_gate)
        {
            _done = true;
            close = _closeWanted;
        }

        if (close)
        {
            Close();
        }
    }

    private void WriteBlock()
    {
        _engine.Render(_block);
        for (int done = 0; done < _burst && Volatile.Read(ref _closing) == 0;)
        {
            int count = AAudioNative.Write(_stream, _block.AsSpan(done * Format.Channels), Format.Channels, TransferNanoseconds);
            if (!Check(count))
            {
                return;
            }

            done += count;
            if (count == 0 && !Volatile.Read(ref _wanted))
            {
                return; // a device that takes nothing must not hold up a pause
            }
        }
    }

    private void ReadBlock()
    {
        int count = AAudioNative.Read(_stream, _block, Format.Channels, TransferNanoseconds);
        if (Check(count) && count > 0)
        {
            _engine.Capture(_block.AsSpan(0, count * Format.Channels));
        }
    }

    // Looks at what a write or read returned: an error, or nothing moved from a disconnected stream, means the device is lost.
    private bool Check(int result)
    {
        if (result > 0 || (result == 0 && AAudioNative.GetState(_stream) != AAudioNative.StateDisconnected))
        {
            return true;
        }

        OnError(result < 0 ? result : AAudioNative.ErrorDisconnected);
        return false;
    }

    /// <summary>Reports the stream lost and stops the thread; the stream is not closed here. The engine disposes it.</summary>
    internal void OnError(int error)
    {
        lock (_gate)
        {
            _wanted = false;
        }

        if (Volatile.Read(ref _closing) == 0)
        {
            Lose(error == AAudioNative.ErrorDisconnected ? "AAudio device disconnected" : "AAudio stream error");
        }
    }

    private void ReportXruns()
    {
        // The device's own count of buffers it had to fill with silence (output) or drop (input).
        int xruns = AAudioNative.GetXRunCount(_stream);
        if (xruns > _seenXruns)
        {
            _seenXruns = xruns;
            _engine.NotifyDeviceUnderruns(xruns);
        }
    }

    private void Lose(string reason)
    {
        if (Interlocked.Exchange(ref _lost, 1) == 0)
        {
            _engine.NotifyLost(reason);
        }
    }

    /// <summary>Waits (bounded) until the stream reaches <paramref name="target"/> or ends up disconnected.</summary>
    private void WaitUntilSettled(int target)
    {
        int state = AAudioNative.GetState(_stream);
        long deadline = AAudioNative.MonotonicNanoseconds() + s_waitNanoseconds;
        while (state != target && state != AAudioNative.StateDisconnected && state != AAudioNative.StateStopped)
        {
            long remaining = deadline - AAudioNative.MonotonicNanoseconds();
            if (remaining <= 0)
            {
                return;
            }

            if (AAudioNative.WaitForStateChange(_stream, state, out int next, remaining) != AAudioNative.Ok)
            {
                return;
            }

            state = next;
        }
    }
}
