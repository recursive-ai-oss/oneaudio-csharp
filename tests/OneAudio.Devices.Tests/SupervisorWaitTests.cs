using System.Diagnostics;
using OneAudio.Devices;
using Xunit;

namespace OneAudio.Devices.Tests;

/// <summary>The supervisor of a suspended device blocks, and everything that gives it work ends the wait.</summary>
public class SupervisorWaitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SuspendedWakesOnlyWhenTold(bool notifies)
    {
        var manual = new ManualBackend { NotifiesDeviceChanges = notifies };
        using var device = AudioOutputDevice.Open((Span<float> o, in RenderContext c) => o.Clear(), new DeviceStreamOptions(), new Threaded(manual));
        DeviceEngine engine = device.EngineForTests;
        device.Start();
        device.Suspend();
        AssertQuiet(engine);

        // Each of these ends the wait, and the supervisor blocks again afterwards.
        AssertWakes(engine, () => manual.SimulateLoss(), () => device.Counters.DeviceLosses == 1);
        AssertQuiet(engine);
        if (notifies)
        {
            manual.SetDevices([.. manual.List(DeviceDirection.Output), new AudioDeviceInfo("other", "Other", DeviceDirection.Output, false, 48000, 2, 0, DeviceBackendKind.Manual)]);
            AssertWakes(engine, () => manual.SetDefault("other"), () => device.Device?.Id == "other");
            AssertQuiet(engine);
        }

        AssertWakes(engine, () => manual.SimulateInterruption(true), () => device.IsSystemSuspended);
        AssertQuiet(engine);
        AssertWakes(engine, () => manual.SimulateInterruption(false), () => !device.IsSystemSuspended);
        AssertQuiet(engine);
        AssertWakes(engine, () => device.SelectDevice(null), () => true);
        AssertQuiet(engine);
        AssertWakes(engine, device.Resume, () => device.State == DeviceState.Running);

        // Running, it goes on looking.
        long running = engine.SupervisorRounds;
        Until(() => engine.SupervisorRounds > running + 3);
    }

    [Fact]
    public void DisposeEndsTheWait()
    {
        var device = AudioOutputDevice.Open((Span<float> o, in RenderContext c) => o.Clear(), new DeviceStreamOptions(), new Threaded(new ManualBackend()));
        device.Start();
        device.Suspend();
        AssertQuiet(device.EngineForTests);
        var disposing = new Thread(device.Dispose);
        disposing.Start();
        Assert.True(disposing.Join(TimeSpan.FromSeconds(10)));
    }

    private static void AssertQuiet(DeviceEngine engine)
    {
        var limit = Stopwatch.StartNew();
        long rounds;
        do
        {
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(10), "the supervisor goes on waking");
            rounds = engine.SupervisorRounds;
            Thread.Sleep(200);
        }
        while (engine.SupervisorRounds != rounds);
    }

    private static void AssertWakes(DeviceEngine engine, Action act, Func<bool> done)
    {
        long before = engine.SupervisorRounds;
        act();
        Until(() => engine.SupervisorRounds > before && done());
    }

    private static void Until(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)));

    /// <summary>The manual backend's devices, run by a supervisor thread as a real backend's are.</summary>
    private sealed class Threaded(ManualBackend inner) : IAudioDeviceBackend
    {
        public string Name => inner.Name;

        public DeviceBackendKind Kind => inner.Kind;

        public bool IsManual => false;

        public bool NotifiesDeviceChanges => inner.NotifiesDeviceChanges;

        public bool IsAvailable => true;

        public IReadOnlyList<AudioDeviceInfo> List(DeviceDirection direction) => inner.List(direction);

        public AudioDeviceInfo? GetDefault(DeviceDirection direction) => inner.GetDefault(direction);

        public bool TryOpen(DeviceDirection direction, DeviceStreamOptions options, IDeviceEngine engine, out IOpenDevice? stream, out string reason) =>
            inner.TryOpen(direction, options, engine, out stream, out reason);
    }
}
