using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device.Firmware;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>A bootloader that could not be opened at first, over Core's real scan loop.</summary>
public sealed class BootloaderRetryTests
{
    private const string BoardPath = "path-a";

    [Fact]
    public async Task A_board_that_did_not_open_the_first_time_is_listed_when_it_opens()
    {
        var opens = 0;
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var discovery = new HidBootloaderDiscovery(new RecordingAppLogger())
        {
            CreateFinder = () => new OneBoardFinder(() => true),
            PollInterval = TimeSpan.FromMilliseconds(5),
        };
        using var watcher = new BootloaderWatcher(discovery,
            (path, name) => new Hold(path, name, opens: Interlocked.Increment(ref opens) > 1), new RecordingAppLogger())
        {
            UiThread = new TestUiThread { PostTo = add => { add(); listed.TrySetResult(); } },
        };

        watcher.Start();

        await listed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BoardPath, Assert.Single(watcher.Bootloaders).DevicePath);
    }

    /// <summary>
    /// A board that was refused for a long time is unplugged and plugged in again. It is opened at once:
    /// the pause between two attempts starts again.
    /// </summary>
    [Fact]
    public async Task A_board_that_comes_back_after_a_long_refusal_is_opened_at_once()
    {
        const int refused = 30, absent = 10, back = 5;
        var pass = 0;
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var discovery = new HidBootloaderDiscovery(new RecordingAppLogger())
        {
            CreateFinder = () => new OneBoardFinder(() => ++pass is <= refused or (> refused + absent and <= refused + absent + back)),
            PollInterval = TimeSpan.FromMilliseconds(1),
        };
        using var watcher = new BootloaderWatcher(discovery,
            (path, name) => new Hold(path, name, opens: pass > refused + absent), new RecordingAppLogger())
        {
            UiThread = new TestUiThread { PostTo = add => { add(); listed.TrySetResult(); } },
        };

        watcher.Start();

        await listed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BoardPath, Assert.Single(watcher.Bootloaders).DevicePath);
    }

    /// <summary>
    /// Another program can keep the board for hours, and each refused open is a warning in the log.
    /// </summary>
    [Fact]
    public void A_board_that_never_opens_is_tried_less_and_less_often()
    {
        var opens = 0;
        var discovery = new RaisedDiscovery();
        using var watcher = new BootloaderWatcher(discovery,
            (path, name) => { opens++; return new Hold(path, name, opens: false); }, new RecordingAppLogger())
        {
            UiThread = new TestUiThread(),
        };
        watcher.Start();

        for (var pass = 0; pass < 300; pass++) { discovery.Raise(); }

        // Passes 1, 2, 4, 8, 16 and then each 30th.
        Assert.InRange(opens, 10, 20);
    }

    /// <summary>Finds the same board on each pass while it is plugged in, as the HID finder does.</summary>
    private sealed class OneBoardFinder(Func<bool> isPluggedIn) : IDeviceFinder
    {
        public event EventHandler<DeviceDiscoveredEventArgs>? DeviceDiscovered;
        public event EventHandler? DiscoveryCompleted;

        public Task<IReadOnlyList<IDeviceInfo>> DiscoverAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (!isPluggedIn())
            {
                DiscoveryCompleted?.Invoke(this, EventArgs.Empty);
                return Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
            }

            var board = new DeviceInfo { Name = "DAQiFi Bootloader", ConnectionType = ConnectionType.Hid, DevicePath = BoardPath };
            DeviceDiscovered?.Invoke(this, new DeviceDiscoveredEventArgs(board));
            DiscoveryCompleted?.Invoke(this, EventArgs.Empty);
            return Task.FromResult<IReadOnlyList<IDeviceInfo>>([board]);
        }

        public void Dispose() { }
    }

    private sealed class RaisedDiscovery : IBootloaderDiscovery
    {
        public event EventHandler<BootloaderDiscoveredEventArgs>? BootloaderDiscovered;
        public event EventHandler<string>? BootloaderLost { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Raise() => BootloaderDiscovered?.Invoke(this, new(BoardPath, "DAQiFi Bootloader"));
    }

    private sealed class Hold(string path, string? name, bool opens) : IBootloaderHoldService
    {
        public bool IsHolding { get; private set; }
        public string? DevicePath => path;
        public string? DeviceName => name;
        public event EventHandler? HoldDropped { add { } remove { } }
        public Task BeginHoldAsync(CancellationToken cancellationToken = default)
        {
            IsHolding = opens;
            return Task.CompletedTask;
        }
        public Task ReleaseAsync() => Task.CompletedTask;
        public void Dispose() => IsHolding = false;
    }
}
