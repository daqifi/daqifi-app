using System.Threading.Channels;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// What <see cref="DiscoveryScan"/> promises on its own: who owns the finder, when, and that a stop
/// ends. What the dialog makes of the events and the give-up is in
/// <c>ConnectionDialogDiscoveryFailureTests</c>.
/// </summary>
public class DiscoveryScanTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan PassTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Only_the_running_finder_is_current()
    {
        var scan = CreateScan();
        Assert.False(scan.IsRunning);
        Assert.False(scan.IsCurrent(null));

        scan.Start(new FakeFinder(NoDevices), Interval, PassTimeout);
        var first = scan.Finder;
        Assert.True(scan.IsRunning);
        Assert.True(scan.IsCurrent(first));

        await scan.StopAsync();
        Assert.False(scan.IsRunning);
        Assert.False(scan.IsCurrent(first));

        scan.Start(new FakeFinder(NoDevices), Interval, PassTimeout);
        Assert.False(scan.IsCurrent(first));
        await scan.StopAsync();
    }

    /// <summary>
    /// A wedged port can hold a pass for ever. The stop must end all the same, and the finder must be
    /// disposed when the pass lets go.
    /// </summary>
    [Fact]
    public async Task A_stop_ends_although_the_pass_does_not()
    {
        var passStarted = new TaskCompletionSource();
        var passCanEnd = new TaskCompletionSource<IReadOnlyList<IDeviceInfo>>();
        var finder = new FakeFinder(() =>
        {
            passStarted.TrySetResult();
            return passCanEnd.Task;
        });
        var scan = CreateScan();
        scan.Start(finder, Interval, PassTimeout);
        await passStarted.Task.WaitAsync(Patience);

        await scan.StopAsync().WaitAsync(Patience);
        Assert.Equal(0, finder.Disposals);

        passCanEnd.SetResult([]);
        await finder.Disposed.Task.WaitAsync(Patience);
    }

    /// <summary>
    /// The dialog stops its scans on the UI thread. When the wait for a wedged pass runs out, the
    /// dispose waits for the same pass once more, and that wait must not hold the thread.
    /// </summary>
    [Fact]
    public async Task A_stop_does_not_hold_its_thread_while_the_pass_is_wedged()
    {
        var passStarted = new TaskCompletionSource();
        var passCanEnd = new TaskCompletionSource<IReadOnlyList<IDeviceInfo>>();
        var scan = CreateScan();
        scan.Start(new FakeFinder(() =>
        {
            passStarted.TrySetResult();
            return passCanEnd.Task;
        }), Interval, TimeSpan.FromSeconds(1));
        await passStarted.Task.WaitAsync(Patience);

        var uiThread = new QueuedContext();
        var stop = Task.CompletedTask;
        uiThread.Run(() => stop = scan.StopAsync());

        // The wait ran out. What the stop does next on its thread must return before the stop is
        // done. A dispose that blocks returns only after it.
        await uiThread.RunNextAsync();
        Assert.False(stop.IsCompleted);

        await uiThread.RunNextAsync();
        await stop.WaitAsync(Patience);
        passCanEnd.SetResult([]);
    }

    /// <summary>The owner is told once the scan is stopped, and the scan can start again.</summary>
    [Fact]
    public async Task A_scan_that_gave_up_can_start_again()
    {
        var gaveUp = new TaskCompletionSource<int>();
        DiscoveryScan scan = null!;
        scan = CreateScan(gaveUp: () => gaveUp.TrySetResult(scan.ConsecutiveFaults));
        var broken = new FakeFinder(static () => Task.FromException<IReadOnlyList<IDeviceInfo>>(new IOException("broken")));

        scan.Start(broken, Interval, PassTimeout);

        Assert.Equal(DiscoveryScan.MaxConsecutiveFaults, await gaveUp.Task.WaitAsync(Patience));
        await broken.Disposed.Task.WaitAsync(Patience);
        Assert.False(scan.IsRunning);

        scan.Start(new FakeFinder(NoDevices), Interval, PassTimeout);
        Assert.True(scan.IsRunning);
        Assert.Equal(0, scan.ConsecutiveFaults);
        await scan.StopAsync();
    }

    private static Task<IReadOnlyList<IDeviceInfo>> NoDevices() => Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);

    private static DiscoveryScan CreateScan(Action? gaveUp = null) => new()
    {
        Name = "Test",
        IdentitySelector = static device => device.SerialNumber,
        DeviceDiscovered = static (_, _) => { },
        DeviceLost = static (_, _) => { },
        PassCompleted = static _ => { },
        GaveUp = gaveUp ?? (static () => { }),
    };

    /// <summary>A finder whose passes are the given ones. It does not answer cancellation.</summary>
    private sealed class FakeFinder(Func<Task<IReadOnlyList<IDeviceInfo>>> pass) : IDeviceFinder
    {
        private int _disposals;

        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered { add { } remove { } }
        public event EventHandler? DiscoveryCompleted { add { } remove { } }

        public int Disposals => Volatile.Read(ref _disposals);
        public TaskCompletionSource Disposed { get; } = new();

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(
            TimeSpan? timeout = null, CancellationToken cancellationToken = default) => pass();

        public void Dispose()
        {
            Interlocked.Increment(ref _disposals);
            Disposed.TrySetResult();
        }
    }

    /// <summary>A UI thread by hand: work that is posted to it waits until the test runs it.</summary>
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Channel<Action> _posted = Channel.CreateUnbounded<Action>();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Writer.TryWrite(() => d(state));

        public async Task RunNextAsync() => Run(await _posted.Reader.ReadAsync().AsTask().WaitAsync(Patience));

        public void Run(Action work)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { work(); }
            finally { SetSynchronizationContext(previous); }
        }
    }
}
