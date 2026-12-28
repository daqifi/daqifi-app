using System.Reflection;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins that the connection dialog's Manual WiFi and Manual USB tabs remember what the user typed,
/// but only once it has connected, and offer it again the next time the dialog opens.
///
/// <para>
/// These tests never open a port or a socket. The connect itself is replaced through the view
/// model's <c>_connectDevice</c> seam, the Manual USB port check through <c>_isPortAvailable</c>, and
/// the finders that a failed attempt restarts through <c>_createSerialFinder</c> and
/// <c>_createWifiFinder</c>. Each test has
/// its own memory file in its own temp directory.
/// </para>
/// </summary>
public sealed class ConnectionDialogManualEntryMemoryTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-manual-entry-tests", Guid.NewGuid().ToString("N"));

    private string MemoryPath => Path.Combine(_directory, "ManualConnection.xml");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void The_dialog_opens_with_the_last_address_and_port_that_connected()
    {
        var memory = new ManualConnectionMemory(MemoryPath);
        memory.RememberIpAddress("192.168.1.50");
        memory.RememberPortName("COM7");

        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));

        Assert.Equal("192.168.1.50", viewModel.Value.ManualIpAddress);
        Assert.Equal("COM7", viewModel.Value.ManualPortName);
    }

    [Fact]
    public void With_nothing_remembered_the_fields_open_empty()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));

        Assert.Null(viewModel.Value.ManualIpAddress);
        Assert.Null(viewModel.Value.ManualPortName);
    }

    [Theory]
    [InlineData("127.0.0.010")]
    [InlineData("127.1")]
    [InlineData("127.0.1")]
    [InlineData("127.0.0.00")]
    [InlineData("127.0.0.256")]
    [InlineData("127..0.1")]
    [InlineData("127.0.0.1.")]
    [InlineData("2130706433")]
    [InlineData("0x7f000001")]
    [InlineData("0x7f.0.0.1")]
    public async Task Ambiguous_or_invalid_ipv4_never_reaches_connect(string input)
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        var attempts = 0;
        SetPrivateField(viewModel.Value, "_connectDevice", (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
        {
            attempts++;
            return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error));
        }));
        viewModel.Value.ManualIpAddress = input;
        await viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);

        Assert.Equal(0, attempts);
        Assert.Contains("0 to 255", viewModel.Value.ManualWifiError);
        Assert.Contains("no leading zeros", viewModel.Value.ManualWifiError);
        Assert.Null(new ManualConnectionMemory(MemoryPath).IpAddress);
        viewModel.Value.ManualIpAddress = "127.0.0.1";
        Assert.Null(viewModel.Value.ManualWifiError);
        await viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task A_manual_wifi_connect_that_succeeds_remembers_the_address()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Connected);
        viewModel.Value.ManualIpAddress = "  127.0.0.1  ";

        await viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);

        Assert.True(closeRequested);
        Assert.Equal("127.0.0.1", new ManualConnectionMemory(MemoryPath).IpAddress);
    }

    [Theory]
    [InlineData(DAQiFiConnectionStatus.Error)]
    [InlineData(DAQiFiConnectionStatus.Disconnected)] // the user declined the duplicate-device prompt
    public async Task A_manual_wifi_connect_that_does_not_succeed_keeps_the_previous_address(
        DAQiFiConnectionStatus outcome)
    {
        new ManualConnectionMemory(MemoryPath).RememberIpAddress("10.0.0.9");
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        ReplaceConnect(viewModel.Value, outcome);
        viewModel.Value.ManualIpAddress = "127.0.0.1";

        await viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);

        Assert.Equal("10.0.0.9", new ManualConnectionMemory(MemoryPath).IpAddress);
    }

    [Fact]
    public async Task A_manual_usb_connect_that_succeeds_remembers_the_port_and_keeps_the_address()
    {
        new ManualConnectionMemory(MemoryPath).RememberIpAddress("10.0.0.9");
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Connected);
        viewModel.Value.ManualPortName = " COM-TEST-OK ";

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.True(closeRequested);
        var memory = new ManualConnectionMemory(MemoryPath);
        Assert.Equal("COM-TEST-OK", memory.PortName);
        Assert.Equal("10.0.0.9", memory.IpAddress);
    }

    [Fact]
    public async Task A_manual_usb_connect_that_fails_does_not_remember_the_port()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        viewModel.Value.ManualPortName = "COM-TEST-FAILS";

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.NotNull(viewModel.Value.ManualPortError);
        Assert.Null(new ManualConnectionMemory(MemoryPath).PortName);
    }

    /// <summary>#1317: the connect, the box and the memory all get the full name.</summary>
    [Fact]
    public async Task A_port_typed_without_dev_connects_by_its_full_name()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Connected);
        SetPrivateField(viewModel.Value, "_isPortAvailable", (Func<string, bool>)(name => name == "/dev/ttyTEST0"));
        viewModel.Value.ManualPortName = " ttyTEST0 ";

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.Equal("/dev/ttyTEST0", viewModel.Value.ManualSerialDevice.PortName);
        Assert.Equal("/dev/ttyTEST0", viewModel.Value.ManualPortName);
        Assert.Equal("/dev/ttyTEST0", new ManualConnectionMemory(MemoryPath).PortName);
    }

    [Fact]
    public async Task A_port_name_typed_during_the_search_stays_in_the_box()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        using var searchCanFinish = new ManualResetEventSlim();
        SetPrivateField(viewModel.Value, "_isPortAvailable", (Func<string, bool>)(name =>
        {
            searchCanFinish.Wait(TimeSpan.FromSeconds(30));
            return name == "/dev/ttyTEST0";
        }));
        viewModel.Value.ManualPortName = "ttyTEST0";

        var running = viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);
        viewModel.Value.ManualPortName = "ttyTEST1";
        searchCanFinish.Set();
        await running;

        Assert.Equal("/dev/ttyTEST0", viewModel.Value.ManualSerialDevice.PortName);
        Assert.Equal("ttyTEST1", viewModel.Value.ManualPortName);
    }

    [Fact]
    public async Task A_port_refused_by_the_port_check_is_not_remembered()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Connected);
        SetPrivateField(viewModel.Value, "_isPortAvailable", (Func<string, bool>)(_ => false));
        viewModel.Value.ManualPortName = "COM-TEST-ABSENT";

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.Null(new ManualConnectionMemory(MemoryPath).PortName);
    }

    /// <summary>The Escape key asks this: the dialog must not close under a running attempt.</summary>
    [Fact]
    public async Task A_running_manual_connect_is_reported_as_in_progress_until_it_ends()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        var release = new TaskCompletionSource<DAQiFiConnectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device =>
                new ConnectionAttemptResult(device, await release.Task)));
        viewModel.Value.ManualIpAddress = "127.0.0.1";

        Assert.False(viewModel.Value.IsCommandRunning);

        var running = viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);
        Assert.True(viewModel.Value.IsCommandRunning);

        release.SetResult(DAQiFiConnectionStatus.Error);
        await running;
        Assert.False(viewModel.Value.IsCommandRunning);
    }

    /// <summary>
    /// The interval PR #721's review found: Open Firmware has started but is still waiting for
    /// discovery to stop, so its firmware dialog is not shown yet. Escape must not close the window
    /// then, because once the drain ends the firmware dialog is shown over this window, and with
    /// the window gone there is no owner for it.
    /// </summary>
    [Fact]
    public async Task Open_firmware_waiting_for_discovery_to_stop_is_reported_as_running()
    {
        using var viewModel = CreateViewModel(new ManualConnectionMemory(MemoryPath));
        var passCanFinish = new TaskCompletionSource();
        var passStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(
            viewModel.Value,
            "_createWifiFinder",
            (Func<WifiDeviceFinder>)(() => new BlockingWiFiFinder(passCanFinish.Task, passStarted)));
        SetPrivateField(viewModel.Value, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        viewModel.Value.StartWiFiDiscovery();
        // A scan that is stopped before its first pass ends by itself, and then nothing blocks the stop.
        await passStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(viewModel.Value.IsCommandRunning);

        // Returns at the first real suspension, which is the WiFi drain: the pass cannot finish.
        var running = viewModel.Value.ConnectHidCommand.ExecuteAsync(
            new[] { new HeldBootloader("test-hid-path", "Test bootloader") });

        Assert.False(running.IsCompleted, "Open Firmware must be suspended on the discovery drain.");
        Assert.True(viewModel.Value.IsCommandRunning);

        passCanFinish.SetResult();
        // Past the drain the real command builds the firmware dialog's view model, which needs the
        // app's service container and so throws here; that part is not under test.
        await Record.ExceptionAsync(() => running);

        Assert.False(viewModel.Value.IsCommandRunning);
    }

    [Fact]
    public void A_damaged_memory_file_reads_as_nothing_remembered()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(MemoryPath, "<ManualConnection><IpAddress>");

        var memory = new ManualConnectionMemory(MemoryPath);

        Assert.Null(memory.IpAddress);
        Assert.Null(memory.PortName);

        // And it can still be written over.
        memory.RememberPortName("COM3");
        Assert.Equal("COM3", new ManualConnectionMemory(MemoryPath).PortName);
    }

    /// <summary>
    /// A write takes the writers' lock that the settings and profiles stores use (PR #721 review), so
    /// two copies of the app cannot each read the old file and drop the other's new entry. While
    /// another writer holds the lock, the write gives up after the short wait and changes nothing;
    /// once the lock is free, it goes through.
    /// </summary>
    [Fact]
    public void A_write_waits_for_the_writers_lock()
    {
        var memory = new ManualConnectionMemory(MemoryPath);
        memory.RememberIpAddress("10.0.0.9");

        using (new FileStream(MemoryPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            memory.RememberPortName("COM-WHILE-LOCKED");
        }

        Assert.Null(new ManualConnectionMemory(MemoryPath).PortName);

        memory.RememberPortName("COM-AFTER");
        var reread = new ManualConnectionMemory(MemoryPath);
        Assert.Equal("COM-AFTER", reread.PortName);
        Assert.Equal("10.0.0.9", reread.IpAddress);
    }

    #region Harness
    private static ClosingViewModel CreateViewModel(ManualConnectionMemory memory)
    {
        var viewModel = new ConnectionDialogViewModel(null!, null, memory, new ConnectionManager(() => [], _ => { }));
        SetPrivateField(viewModel, "_isPortAvailable", (Func<string, bool>)(_ => true));
        SetPrivateField(
            viewModel,
            "_createSerialFinder",
            (Func<SerialDeviceFinder>)(() => new SilentSerialDeviceFinder()));
        SetPrivateField(
            viewModel,
            "_createWifiFinder",
            (Func<WifiDeviceFinder>)(() => new BlockingWiFiFinder(Task.CompletedTask)));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        return new ClosingViewModel(viewModel);
    }

    private static void ReplaceConnect(ConnectionDialogViewModel viewModel, DAQiFiConnectionStatus outcome) =>
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
                Task.FromResult(new ConnectionAttemptResult(device, outcome))));

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>Closes the view model at the end of a test, which stops any discovery it restarted.</summary>
    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    /// <summary>A finder that reports nothing and opens no port.</summary>
    private sealed class SilentSerialDeviceFinder : SerialDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }
    /// <summary>
    /// A WiFi finder that binds no socket and whose pass does not return until the test says so —
    /// so stopping it waits, as stopping a scan on a wedged transport does.
    /// </summary>
    private sealed class BlockingWiFiFinder(Task passCanFinish, TaskCompletionSource? passStarted = null) : WifiDeviceFinder
    {
        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            passStarted?.TrySetResult();
            await passCanFinish.ConfigureAwait(false);
            return [];
        }
    }
    #endregion
}
