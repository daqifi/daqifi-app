using System.Diagnostics;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// A quit has a time limit, and it saves the recording first. The quit ran Core's disconnect on the
/// UI thread, one device after the other. That disconnect waits up to 10 s for an operation that is
/// in progress, and a serial port on Windows closes with no limit, so the window stayed open and
/// did not react. The devices here are real Core devices on a scripted link.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class QuitTimeLimitTests : IDisposable
{
    /// <summary>Only stops a hang. Longer than Core's own wait of 10 s, which the old quit had.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ManualResetEventSlim _release = new(false);
    private readonly DaqifiViewModel _viewModel;
    private readonly List<CoreBackedBenchDevice> _devices = [];

    public QuitTimeLimitTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _viewModel = new DaqifiViewModel(new NullDialogService(), firmwareDownloadService: new FakeFirmwareDownloadService())
        {
            QuitSessionSave = () => Task.CompletedTask,
            QuitHasUnsavedSamples = () => false,
            QuitStepWait = TimeSpan.FromMilliseconds(300),
        };
    }

    public void Dispose()
    {
        _release.Set();
        foreach (var device in _devices)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
            device.Dispose();
        }

        _viewModel.Dispose();
    }

    private CoreBackedBenchDevice AConnectedDevice(string serial, bool usb = true)
    {
        var device = new CoreBackedBenchDevice(usb: usb) { DeviceSerialNo = serial, Name = serial };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _viewModel.ConnectedDevices.Add(device);
        _devices.Add(device);
        return device;
    }

    private CoreBackedBenchDevice ADeviceWhosePortDoesNotClose(string serial)
    {
        var device = AConnectedDevice(serial);
        device.BeforeClose = () => _release.Wait(HangGuard);
        return device;
    }

    [Fact]
    public async Task Samples_that_are_not_written_yet_hold_the_quit_longer_than_the_sample_count()
    {
        var device = AConnectedDevice("Nq1-SAMPLES");
        var unsaved = true;
        _viewModel.QuitSessionSave = () => new TaskCompletionSource().Task;
        _viewModel.QuitHasUnsavedSamples = () => Volatile.Read(ref unsaved);

        var quit = Quit();
        await Task.Delay(_viewModel.QuitStepWait * 4);

        Assert.False(quit.IsCompleted);
        Assert.Contains(device, ConnectionManager.Instance.ConnectedDevices);

        Volatile.Write(ref unsaved, false);

        Assert.True(await quit.WaitAsync(HangGuard));
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task Samples_of_a_run_whose_last_device_left_hold_the_quit_with_no_question()
    {
        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
        Assert.False(_viewModel.HasWorkBeforeQuit);
        var unsaved = true;
        _viewModel.QuitHasUnsavedSamples = () => Volatile.Read(ref unsaved);

        // The main window closes at once when this is false.
        Assert.True(_viewModel.HasWorkBeforeQuit);

        var asked = false;
        var quit = _viewModel.PrepareToQuitAsync(_ =>
        {
            asked = true;
            return Task.FromResult(true);
        });
        await Task.Delay(_viewModel.QuitStepWait * 2);
        Assert.False(quit.IsCompleted);

        Volatile.Write(ref unsaved, false);

        Assert.True(await quit.WaitAsync(HangGuard));
        Assert.False(asked);
        Assert.False(_viewModel.HasWorkBeforeQuit);
    }

    [Fact]
    public async Task Samples_that_can_never_be_written_do_not_hold_the_quit_for_ever()
    {
        AConnectedDevice("Nq1-FULL");
        _viewModel.QuitHasUnsavedSamples = () => true;
        _viewModel.QuitSampleWait = TimeSpan.FromMilliseconds(500);

        Assert.True(await Quit().WaitAsync(HangGuard));
        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task A_shutdown_that_cannot_wait_has_the_same_limit()
    {
        ADeviceWhosePortDoesNotClose("Nq1-SHUTDOWN");

        // Its own thread: the old shutdown never returns from here.
        var shutdown = Task.Run(_viewModel.Shutdown);

        await shutdown.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(_release.IsSet);
    }

    [Fact]
    public async Task A_shutdown_that_cannot_wait_does_not_wait_for_ever_for_samples()
    {
        AConnectedDevice("Nq1-FULL-SHUTDOWN");
        _viewModel.QuitHasUnsavedSamples = () => true;

        await Task.Run(_viewModel.Shutdown).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task The_stop_reaches_the_device_before_its_port_closes()
    {
        // Not USB: over USB, Core starts a stream only after the board has answered that SD logging is
        // off (daqifi-core#1223), and this transport does not answer.
        var device = AConnectedDevice("Nq1-STOP", usb: false);
        device.Core.StartStreaming();
        device.IsStreaming = true;
        IReadOnlyList<string>? sentBeforeClose = null;
        device.BeforeClose = () => sentBeforeClose = device.Sent;
        _viewModel.QuitStepWait = TimeSpan.FromSeconds(30);

        Assert.True(await Quit().WaitAsync(HangGuard));

        Assert.NotNull(sentBeforeClose);
        Assert.Contains(sentBeforeClose, c => c.Contains("StopStreamData", StringComparison.OrdinalIgnoreCase));
    }

    private Task<bool> Quit() => _viewModel.PrepareToQuitAsync(_ => Task.FromResult(true));

    [Fact]
    public async Task Ports_that_do_not_close_hold_the_quit_for_one_limit_only()
    {
        ADeviceWhosePortDoesNotClose("Nq1-PORT-1");
        ADeviceWhosePortDoesNotClose("Nq1-PORT-2");

        // On the pool, so that the old quit, which blocks its thread, fails here and does not hang.
        var quit = Task.Run(Quit);

        Assert.True(await quit.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.False(_release.IsSet);
        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task An_operation_that_waits_for_the_device_does_not_hold_the_quit()
    {
        var device = AConnectedDevice("Nq1-BUSY");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.Core.RunExclusiveAsync(async _ =>
        {
            running.SetResult();
            await Task.Run(() => _release.Wait(HangGuard));
        });
        await running.Task;

        var took = Stopwatch.StartNew();
        Assert.True(await Task.Run(Quit).WaitAsync(HangGuard));

        // Core waits 10 s for the operation.
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(8), $"The quit took {took.Elapsed.TotalSeconds:0.0} s.");
        _release.Set();
        await operation;
    }
}
