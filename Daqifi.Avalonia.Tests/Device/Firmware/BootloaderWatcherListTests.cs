using Daqifi.Desktop.Device.Firmware;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>The list of held bootloaders that the user sees, <see cref="IBootloaderWatcher.Bootloaders"/>.</summary>
public sealed class BootloaderWatcherListTests
{
    private readonly TestUiThread _ui = new();
    private readonly FakeDiscovery _discovery = new();

    private BootloaderWatcher StartedWatcher()
    {
        var watcher = new BootloaderWatcher(_discovery, (path, name) => new FakeHold(path, name), new RecordingAppLogger())
        {
            UiThread = _ui,
        };
        watcher.Start();
        return watcher;
    }

    /// <summary>The fakes complete at once, so the watcher is done with the device on return, and it
    /// did not wait for the UI thread while it held its gate.</summary>
    [Fact]
    public void A_found_bootloader_is_listed_on_the_ui_thread_and_the_watcher_does_not_wait_for_it()
    {
        using var watcher = StartedWatcher();

        _discovery.Raise("path-a", "DAQiFi Bootloader");
        Assert.Empty(watcher.Bootloaders);
        Assert.Equal(1, _ui.PostedCount);

        _ui.RunPosted();
        Assert.Equal("path-a", Assert.Single(watcher.Bootloaders).DevicePath);
    }

    [Fact]
    public void A_row_that_waits_for_the_ui_thread_is_not_listed_after_the_watcher_is_disposed()
    {
        var watcher = StartedWatcher();
        _discovery.Raise("path-a", "DAQiFi Bootloader");

        _ui.Invoke(watcher.Dispose);
        _ui.RunPosted();

        Assert.Empty(watcher.Bootloaders);
    }

    private sealed class FakeDiscovery : IBootloaderDiscovery
    {
        public event EventHandler<BootloaderDiscoveredEventArgs>? BootloaderDiscovered;
        public event EventHandler<string>? BootloaderLost { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Raise(string path, string name) => BootloaderDiscovered?.Invoke(this, new(path, name));
    }

    private sealed class FakeHold(string path, string? name) : IBootloaderHoldService
    {
        public bool IsHolding { get; private set; }
        public string? DevicePath => path;
        public string? DeviceName => name;
        public event EventHandler? HoldDropped { add { } remove { } }
        public Task BeginHoldAsync(CancellationToken cancellationToken = default)
        {
            IsHolding = true;
            return Task.CompletedTask;
        }
        public Task ReleaseAsync() => Task.CompletedTask;
        public void Dispose() => IsHolding = false;
    }
}
