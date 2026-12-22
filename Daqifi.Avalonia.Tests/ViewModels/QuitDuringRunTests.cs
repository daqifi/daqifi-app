using Avalonia.Controls;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;
using DeviceMode = Daqifi.Desktop.Device.DeviceMode;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1218: a quit of the desktop app while REC was on asked nothing, left the board streaming
/// and left the session with no sample count. The main window now calls
/// <see cref="DaqifiViewModel.PrepareToQuitAsync"/> before it closes. These tests pin what that
/// does and in which order: the question only while a recording runs, then the stop to each device,
/// then the wait for the session save, then the disconnect of each device.
/// </summary>
/// <remarks>
/// The real session save sets the count through the Avalonia dispatcher, which these tests do not
/// run, so <see cref="DaqifiViewModel.QuitSessionSave"/> stands in for it. The count itself on the
/// real board is a HeadlessBench check.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class QuitDuringRunTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<string> _questions = [];

    public QuitDuringRunTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService(), firmwareDownloadService: new FakeFirmwareDownloadService())
        {
            QuitSessionSave = () => Task.CompletedTask,
        };
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
        _viewModel.Dispose();
    }

    private RecordingStreamingDevice AConnectedDevice(string serial)
    {
        var device = new RecordingStreamingDevice(serial);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);
        return device;
    }

    private Func<string, Task<bool>> Answer(bool stopAndQuit) => question =>
    {
        _questions.Add(question);
        return Task.FromResult(stopAndQuit);
    };

    [Fact]
    public async Task Stop_and_quit_during_a_recording_stops_the_device_closes_the_session_and_disconnects()
    {
        var device = AConnectedDevice("Nq1-QUIT");
        _viewModel.IsLogging = true;
        Assert.True(_viewModel.IsRecording);
        Assert.True(_viewModel.HasWorkBeforeQuit);

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true));

        Assert.True(quit);
        Assert.Equal(["A recording is in progress. Stop the recording and quit?"], _questions);
        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        // The stop went to the device before its disconnect.
        Assert.NotNull(device.CommandsBeforeDisconnect);
        Assert.Contains("StopStreaming", device.CommandsBeforeDisconnect);
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task Cancel_keeps_the_recording_and_the_device()
    {
        var device = AConnectedDevice("Nq1-KEEP");
        _viewModel.IsLogging = true;
        device.Commands.Clear();

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false));

        Assert.False(quit);
        Assert.Single(_questions);
        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.Active);
        Assert.Empty(device.Commands);
        Assert.Null(device.CommandsBeforeDisconnect);
        Assert.Contains(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task A_preview_stops_with_no_question()
    {
        var device = AConnectedDevice("Nq1-PREVIEW");
        _viewModel.ToggleStreamCommand.Execute(null);
        Assert.True(_viewModel.IsPreviewing);

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false));

        Assert.True(quit);
        Assert.Empty(_questions);
        Assert.False(_viewModel.IsLogging);
        Assert.Contains("StopStreaming", device.CommandsBeforeDisconnect!);
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task An_idle_device_is_disconnected_with_no_question_and_no_stop()
    {
        var device = AConnectedDevice("Nq1-IDLE");
        Assert.True(_viewModel.HasWorkBeforeQuit);

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false));

        Assert.True(quit);
        Assert.Empty(_questions);
        Assert.Empty(device.CommandsBeforeDisconnect!);
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public void With_no_device_and_no_run_the_window_closes_at_once()
    {
        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
        Assert.False(_viewModel.HasWorkBeforeQuit);
    }

    [Fact]
    public async Task A_device_logging_to_its_SD_card_is_asked_about_and_stopped()
    {
        var device = new RecordingStreamingDevice("Nq1-SD-QUIT");
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();
        device.Commands.Clear();
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);
        Assert.True(_viewModel.IsRecording);

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true));

        Assert.True(quit);
        Assert.Equal(["A device is logging to its SD card. Stop the logging and quit?"], _questions);
        Assert.Contains("StopSdCardLogging", device.CommandsBeforeDisconnect!);
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task The_devices_are_disconnected_only_after_the_session_save_ends()
    {
        var device = AConnectedDevice("Nq1-SAVE");
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _viewModel.QuitSessionSave = () => save.Task;
        _viewModel.QuitStepWait = TimeSpan.FromSeconds(30);
        _viewModel.IsLogging = true;

        var quit = _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true));

        Assert.False(quit.IsCompleted);
        Assert.Contains("StopStreaming", device.Commands);
        Assert.Null(device.CommandsBeforeDisconnect);

        save.SetResult();

        Assert.True(await quit.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotNull(device.CommandsBeforeDisconnect);
    }

    [Fact]
    public async Task A_save_that_does_not_end_cannot_block_the_quit()
    {
        var device = AConnectedDevice("Nq1-STUCK");
        _viewModel.QuitSessionSave = () => new TaskCompletionSource().Task;
        _viewModel.QuitStepWait = TimeSpan.FromMilliseconds(100);
        _viewModel.IsLogging = true;

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(quit);
        Assert.NotNull(device.CommandsBeforeDisconnect);
    }

    [Fact]
    public void Shutdown_stops_the_run_and_disconnects_with_no_wait()
    {
        var device = AConnectedDevice("Nq1-NOW");
        _viewModel.QuitSessionSave = () => new TaskCompletionSource().Task;
        _viewModel.IsLogging = true;

        _viewModel.Shutdown();

        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Contains("StopStreaming", device.CommandsBeforeDisconnect!);
        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
    }

    /// <summary>
    /// Which closes can wait for the question and the save. The close button, and an app shutdown
    /// that raised <c>ShutdownRequested</c> first (<c>TryShutdown()</c>: the macOS Quit item and
    /// Cmd+Q, review of #1231), can. The forced <c>Shutdown()</c> raises no <c>ShutdownRequested</c>
    /// and closes the window whatever its Closing handler says, and the operating system's shutdown
    /// gives a few seconds only, so those two cannot.
    /// </summary>
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, true, false)]
    [InlineData(WindowCloseReason.ApplicationShutdown, true, false)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false, true)]
    [InlineData(WindowCloseReason.OSShutdown, false, true)]
    [InlineData(WindowCloseReason.OSShutdown, true, true)]
    [InlineData(WindowCloseReason.Undefined, false, false)]
    public void Only_a_close_that_cannot_be_cancelled_skips_the_question(
        WindowCloseReason reason, bool isCancellableShutdown, bool closesWithoutWaiting)
    {
        Assert.Equal(closesWithoutWaiting, MainWindow.MustCloseWithoutWaiting(reason, isCancellableShutdown));
    }
}
