using Avalonia.Controls;
using Daqifi.Avalonia.Tests.Assistant;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Loggers;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
    private readonly FakeFirmwareUpdateService _firmwareUpdates = new();
    private readonly List<IDisposable> _resources = [];
    private readonly string _firmwareFile = Path.Combine(Path.GetTempPath(), $"daqifi-quit-{Guid.NewGuid():N}.hex");

    public QuitDuringRunTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService(), firmwareDownloadService: new FakeFirmwareDownloadService(), firmwareUpdateService: _firmwareUpdates)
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
        foreach (var resource in _resources) { resource.Dispose(); }
        File.Delete(_firmwareFile);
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

    /// <summary>INV-AI-4: the output of an assistant gets its level while the device still takes commands.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_quit_ends_what_an_assistant_switched_before_it_stops_the_device(bool canAsk)
    {
        using var board = new TalkingBoard { DeviceSerialNo = "SN-AI" };
        var pin = board.AddDigitalChannel(0, "DIO0");
        pin.IsOutput = true;
        var device = AConnectedDevice("Nq1-QUIT");
        bool? wasOnAtTheStop = null;
        device.OnCommand = command => { if (command == "StopStreaming") { wasOnAtTheStop ??= pin.IsDigitalOn; } };
        _viewModel.IsLogging = true;
        _viewModel.Assistant.IsAllowed = true;
        try
        {
            Assert.True(_viewModel.Assistant.Outputs.Set(pin, isHigh: true, after: false));

            if (canAsk) { Assert.True(await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true))); }
            else { _viewModel.Shutdown(); }

            Assert.False(Assert.NotNull(wasOnAtTheStop));
        }
        finally
        {
            File.Delete(Path.Combine(Daqifi.Desktop.Common.AppDataPaths.DataDirectory, "Assistant.json"));
        }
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

    /// <summary>INV-IMP-7.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_quit_asks_while_an_import_runs(bool stopAndQuit)
    {
        _viewModel.SelectedLoggingMode = "Log to Device";
        using (((ILoggingSessionListHost)_viewModel.LoggedData).SessionStore.TryBeginImport())
        {
            Assert.True(_viewModel.HasWorkBeforeQuit);
            Assert.Equal(stopAndQuit, await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit)));
            Assert.StartsWith("An import is in progress.", Assert.Single(_questions), StringComparison.Ordinal);
        }

        Assert.False(_viewModel.QuitNeedsConfirmation);
    }

    [Fact]
    public async Task A_quit_names_the_recording_and_the_import_and_cancel_keeps_both()
    {
        AConnectedDevice("Nq1-BOTH");
        _viewModel.IsLogging = true;
        var store = ((ILoggingSessionListHost)_viewModel.LoggedData).SessionStore;
        using var import = store.TryBeginImport();

        Assert.False(await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false)));

        Assert.Equal(["A recording is in progress. An import is in progress. If you quit now, it does not finish, and you must "
            + "import again. Stop the recording and the import and quit?"], _questions);
        Assert.True(_viewModel.IsRecording);
        Assert.True(store.HasUnfinishedImport);
    }

    /// <summary>It holds the same claim as an import, but the user has nothing to import again.</summary>
    [Fact]
    public async Task A_late_save_of_a_sample_count_asks_nothing()
    {
        using var save = ((ILoggingSessionListHost)_viewModel.LoggedData).SessionStore.TryBeginLateSave();

        Assert.True(await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false)));
        Assert.Empty(_questions);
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

    /// <summary>A refused start of an SD card log gets no second one after a quit (review of PR #1646).</summary>
    [Fact]
    public async Task A_quit_prevents_the_second_start_of_a_log()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        _viewModel.ConnectedDevices.Add(device);
        Assert.True(device.MayRetrySdCardLog);

        Assert.True(await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true)));

        Assert.False(device.MayRetrySdCardLog);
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
    /// The operating system ends the process when the window has closed, and the writer still has the
    /// last samples in memory then. The writer, the manager and the database are real.
    /// </summary>
    [Fact]
    public void Shutdown_waits_for_the_samples_of_the_recording_that_it_ends()
    {
        const int samples = 5_000;
        var contexts = Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        using var writer = new DatabaseLogger(contexts);
        var manager = LoggingManager.Instance;
        var device = AConnectedDevice("Nq1-LAST-SAMPLES");
        var channel = new AnalogChannel(device, new Daqifi.Core.Channel.AnalogChannel(0));
        manager.AddLogger(writer);
        manager.Subscribe(channel);
        try
        {
            _viewModel.IsLogging = true;
            var session = manager.Session.ID;
            var start = DateTime.UtcNow;
            for (var i = 0; i < samples; i++)
            {
                manager.HandleChannelUpdate(channel, new DataSample(device, channel, start.AddMilliseconds(i), i));
                manager.HandleDeviceMessage(channel, new DeviceMessage { DeviceName = device.Name, DeviceSerialNo = device.DeviceSerialNo });
            }

            _viewModel.Shutdown();

            using var context = contexts.CreateDbContext();
            Assert.Equal(samples, context.SamplesOf(session).Count);
        }
        finally
        {
            manager.Unsubscribe(channel);
            manager.Loggers.Remove(writer);
        }
    }

    /// <summary>
    /// The drawer's firmware update runs in the main window with no modal dialog, so the window could
    /// close at any moment of it. The quit asked nothing, and the process ended in the middle of the
    /// write.
    /// </summary>
    [Fact]
    public async Task Cancel_keeps_a_firmware_update_running()
    {
        var update = await AFirmwareUpdateIsWriting("Nq1-FLASH-KEEP");
        Assert.True(_viewModel.HasWorkBeforeQuit);

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: false));

        Assert.False(quit);
        Assert.Contains("firmware update is in progress", Assert.Single(_questions), StringComparison.Ordinal);
        Assert.True(_viewModel.Firmware.IsFirmwareUploading);
        Assert.False(update.IsCompleted);
        _viewModel.Firmware.CancelFirmwareUploadCommand.Execute(null);
        await update.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// "Stop and Quit" cancels the update and waits for its end. Core erases a part-written image
    /// before it ends, which it cannot do in a process that has gone.
    /// </summary>
    [Fact]
    public async Task Stop_and_quit_ends_a_firmware_update_first_and_then_disconnects_its_device()
    {
        var update = await AFirmwareUpdateIsWriting("Nq1-FLASH-STOP");

        var quit = await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(quit);
        Assert.Single(_questions);
        Assert.False(_viewModel.Firmware.IsFirmwareUploading);
        await update.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(ConnectionManager.Instance.ConnectedDevices);
    }

    [Fact]
    public async Task An_update_that_does_not_end_cannot_block_the_quit()
    {
        _viewModel.Firmware.IsFirmwareUploading = true;
        _viewModel.QuitFirmwareWait = TimeSpan.FromMilliseconds(100);

        // The main window closes at once when this is false.
        Assert.True(_viewModel.HasWorkBeforeQuit);
        Assert.True(await _viewModel.PrepareToQuitAsync(Answer(stopAndQuit: true)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>
    /// The operating system's shutdown cannot wait for a question. It cancels the update and gives Core
    /// the time of <see cref="DaqifiViewModel.QuitStepWait"/> to end it, and no more.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_cancels_a_firmware_update_and_waits_for_Core_up_to_its_limit(bool coreEnds)
    {
        _viewModel.QuitStepWait = coreEnds ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(300);
        _firmwareUpdates.CurrentState = Daqifi.Core.Firmware.FirmwareUpdateState.Programming;
        var update = await AFirmwareUpdateIsWriting("Nq1-FLASH-SHUTDOWN");

        var shutdown = Task.Run(_viewModel.Shutdown);
        await update.WaitAsync(TimeSpan.FromSeconds(10));

        if (coreEnds)
        {
            await Task.Delay(200);
            Assert.False(shutdown.IsCompleted);
            _firmwareUpdates.CurrentState = Daqifi.Core.Firmware.FirmwareUpdateState.Recovered;
        }

        await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(_questions);
    }

    /// <summary>
    /// Starts an update from the drawer's own command, with a flash that runs until it is cancelled.
    /// </summary>
    private async Task<Task> AFirmwareUpdateIsWriting(string serial)
    {
        // It answers that it does not stream, which the update asks before it writes.
        var transport = ScriptedReplyTransport.Board(null);
        var core = new TestCoreDevice("core", transport, NullLogger.Instance);
        core.Connect();
        var device = new SerialStreamingDevice("COM-TEST-QUIT", core)
        {
            DeviceSerialNo = serial, DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1
        };
        _resources.Add(core);
        _resources.Add(transport);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);
        _viewModel.SelectedDevice = device;
        File.WriteAllText(_firmwareFile, ":00000001FF\n");
        _viewModel.Firmware.FirmwareFilePath = _firmwareFile;
        _firmwareUpdates.ParkUntilCancelled = true;

        var update = _viewModel.Firmware.UploadFirmwareCommand.ExecuteAsync(null);
        _viewModel.Firmware.FirmwareUpdateConfirm.AffirmativeCommand.Execute(null);
        await _firmwareUpdates.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return update;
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
