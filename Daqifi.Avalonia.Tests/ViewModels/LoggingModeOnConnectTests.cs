using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using DeviceLabels = Daqifi.Desktop.Device.DeviceLabels;
using DeviceMode = Daqifi.Desktop.Device.DeviceMode;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using LoggingMode = Daqifi.Desktop.Models.LoggingMode;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1352: in LOG TO DEVICE mode, a device that connected again started in Stream to App. The
/// app still showed LOG TO DEVICE, and the next recording went neither to the SD card nor to the
/// computer, with REC on and no message.
/// </summary>
/// <remarks>
/// Each connect, by hand, by the replug reconnect or of a second board, reaches the shell as a new
/// device object in <c>ConnectionManager.ConnectedDevices</c> and one "ConnectedDevices"
/// notification, which is what <see cref="Connect"/> does.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class LoggingModeOnConnectTests : IDisposable
{
    private const string LogToDevice = "Log to Device";
    private const string StreamToApp = "Stream to App";

    private readonly DaqifiViewModel _viewModel;
    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<AnalogChannel> _subscribed = [];

    public LoggingModeOnConnectTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(
            new NullDialogService(),
            firmwareDownloadService: new FakeFirmwareDownloadService());
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        foreach (var channel in _subscribed)
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
        }
        _viewModel.Dispose();
    }

    private T Connect<T>(T device) where T : IStreamingDevice
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        RaiseConnectedDevicesChanged();
        return device;
    }

    private void Disconnect(IStreamingDevice device)
    {
        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        _registered.Remove(device);
        RaiseConnectedDevicesChanged();
    }

    /// <summary>Direct, because the view model subscribes to the manager only in the desktop app.</summary>
    private void RaiseConnectedDevicesChanged() =>
        _viewModel.UpdateUi(
            ConnectionManager.Instance,
            new PropertyChangedEventArgs(nameof(ConnectionManager.ConnectedDevices)));

    /// <summary>A board with analog inputs on, as the connection manager gives it back after a replug.</summary>
    private RecordingStreamingDevice ConnectWithInputs(string serial, params string[] names)
    {
        var device = Connect(Usb(serial));
        for (var i = 0; i < names.Length; i++)
        {
            var channel = new AnalogChannel(device, new CoreAnalogChannel(i, 4096)) { Name = names[i] };
            device.DataChannels.Add(channel);
            LoggingManager.Instance.Subscribe(channel);
            _subscribed.Add(channel);
        }

        return device;
    }

    private static RecordingStreamingDevice Usb(string serial) => new(serial);

    /// <summary>A real device wrapper, so its refusal of SD logging over WiFi is the real one.</summary>
    private static DroppableTestDevice Wifi(string serial) => new(serial, ConnectionType.Wifi) { FriendlyName = serial };

    private void AssertAppMode(string mode)
    {
        Assert.Equal(mode, _viewModel.SelectedLoggingMode);
        Assert.Equal(mode == LogToDevice, _viewModel.IsLogToDeviceMode);
        Assert.Equal(mode == LogToDevice ? LoggingMode.SdCard : LoggingMode.Stream, LoggingManager.Instance.CurrentMode);
    }

    [Fact]
    public void A_board_that_connects_again_records_to_its_SD_card_in_log_to_device_mode()
    {
        var first = Connect(Usb("Nq1-A"));
        _viewModel.SelectedLoggingMode = LogToDevice;
        Disconnect(first);

        var again = Connect(Usb("Nq1-A"));

        Assert.Equal(DeviceMode.LogToDevice, again.Mode);
        AssertAppMode(LogToDevice);
        Assert.Empty(_viewModel.NotificationList);

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.True(again.IsLoggingToSdCard);
        Assert.DoesNotContain("InitializeStreaming", again.Commands);
    }

    [Fact]
    public void A_second_board_that_connects_records_to_its_SD_card_too()
    {
        var first = Connect(Usb("Nq1-A"));
        _viewModel.SelectedLoggingMode = LogToDevice;

        var second = Connect(Usb("Nq1-B"));
        Assert.Equal(DeviceMode.LogToDevice, second.Mode);

        _viewModel.IsRecording = true;

        Assert.True(first.IsLoggingToSdCard);
        Assert.True(second.IsLoggingToSdCard);
        // One switch each: a later pass over the list leaves a device in the correct mode alone.
        Assert.Single(first.Commands, "SwitchMode(LogToDevice)");
        Assert.Single(second.Commands, "SwitchMode(LogToDevice)");
    }

    [Fact]
    public void A_connect_in_stream_to_app_mode_sends_no_mode_command()
    {
        var device = Connect(Usb("Nq1-A"));

        Assert.Empty(device.Commands);
        AssertAppMode(StreamToApp);
    }

    /// <summary>A WiFi device cannot log to its SD card, so the app shows the mode that is true and says why.</summary>
    [Fact]
    public void A_WiFi_device_that_connects_moves_the_app_to_stream_to_app_and_says_so()
    {
        var usb = Connect(Usb("Nq1-USB"));
        _viewModel.SelectedLoggingMode = LogToDevice;

        Connect(Wifi("Nq1-WIFI"));

        AssertAppMode(StreamToApp);
        Assert.Equal(DeviceMode.StreamToApp, usb.Mode);
        var message = Assert.Single(_viewModel.NotificationList).Message;
        Assert.Contains("The logging mode is now \"Stream to App\"", message, StringComparison.Ordinal);
        Assert.Contains("Nq1-WIFI", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Nq1-USB", message, StringComparison.Ordinal);
    }

    /// <summary>A run to the SD card is not disturbed; the mode changes when it ends.</summary>
    [Fact]
    public void A_WiFi_device_that_connects_during_an_SD_run_changes_the_mode_only_after_the_run()
    {
        var usb = Connect(Usb("Nq1-USB"));
        _viewModel.SelectedLoggingMode = LogToDevice;
        _viewModel.IsRecording = true;

        Connect(Wifi("Nq1-WIFI"));

        AssertAppMode(LogToDevice);
        Assert.True(_viewModel.IsRecording);
        Assert.True(usb.IsLoggingToSdCard);
        Assert.Empty(_viewModel.NotificationList);

        _viewModel.IsRecording = false;

        AssertAppMode(StreamToApp);
        Assert.False(usb.IsLoggingToSdCard);
        Assert.Contains(_viewModel.NotificationList, n => n.Message.Contains("Nq1-WIFI", StringComparison.Ordinal));
    }

    /// <summary>
    /// A device the shell could not put in the mode of the app is moved at the start. A mode change
    /// whose rollback failed leaves such a device.
    /// </summary>
    [Fact]
    public void A_start_moves_a_device_that_is_in_the_other_mode()
    {
        var device = Connect(Usb("Nq1-A"));
        device.SwitchMode(DeviceMode.LogToDevice);

        _viewModel.IsRecording = true;

        Assert.Equal(DeviceMode.StreamToApp, device.Mode);
        Assert.Contains("InitializeStreaming", device.Commands);
        Assert.False(device.IsLoggingToSdCard);
        Assert.True(LoggingManager.Instance.IsRecording);
    }

    /// <summary>The guard: a device that cannot record where the app says does not start, and REC is off.</summary>
    [Fact]
    public void A_start_with_no_device_in_the_mode_of_the_app_does_not_show_REC_on()
    {
        var device = Connect(Usb("Nq1-A"));
        device.SwitchMode(DeviceMode.LogToDevice);
        device.Refusals["SwitchMode(StreamToApp)"] = new InvalidOperationException("The mode did not change.");

        _viewModel.IsRecording = true;

        Assert.False(_viewModel.IsRecording);
        Assert.False(LoggingManager.Instance.Active);
        Assert.DoesNotContain("StartSdCardLogging", device.Commands);
        Assert.Contains(
            _viewModel.NotificationList,
            n => n.Message.Contains("Logging could not be started on any connected device.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The board that records goes, and a board that connected after the start stays. It was never
    /// told to start, so REC must not stay on.
    /// </summary>
    [Theory]
    [InlineData(StreamToApp)]
    [InlineData(LogToDevice)]
    public void A_run_ends_when_only_a_board_that_connected_after_the_start_is_left(string mode)
    {
        var recording = Connect(Usb("Nq1-A"));
        _viewModel.SelectedLoggingMode = mode;
        _viewModel.IsRecording = true;
        var late = Connect(Usb("Nq1-B"));
        Assert.True(_viewModel.IsRecording);

        Disconnect(recording);

        Assert.False(_viewModel.IsRecording);
        Assert.False(LoggingManager.Instance.Active);
        Assert.False(late.IsLoggingToSdCard);
        AssertAppMode(mode);
    }

    /// <summary>
    /// Runs the devices' start, then <paramref name="meanwhile"/>, before the shell gets the
    /// answers: the list of devices changes while the start runs on another thread.
    /// </summary>
    private void StartRecordingWhile(Action meanwhile)
    {
        _viewModel.Run.RunDeviceStart = work =>
        {
            var result = work();
            meanwhile();
            return Task.FromResult(result);
        };
        _viewModel.IsRecording = true;
    }

    /// <summary>Review of #1354: the same, when the board that started goes before the start ends.</summary>
    [Theory]
    [InlineData(StreamToApp, true)]
    [InlineData(StreamToApp, false)]
    [InlineData(LogToDevice, true)]
    [InlineData(LogToDevice, false)]
    public void A_run_ends_when_the_board_that_started_goes_during_the_start(string mode, bool lateConnectsFirst)
    {
        var started = Connect(Usb("Nq1-A"));
        _viewModel.SelectedLoggingMode = mode;

        StartRecordingWhile(() =>
        {
            if (lateConnectsFirst) { Connect(Usb("Nq1-B")); }
            Disconnect(started);
            if (!lateConnectsFirst) { Connect(Usb("Nq1-B")); }
        });

        Assert.False(_viewModel.IsRecording);
        Assert.False(LoggingManager.Instance.Active);
        AssertAppMode(mode);
    }

    /// <summary>The board that stays was there at the start but refused it. The message names it.</summary>
    [Fact]
    public void A_run_ends_when_only_a_board_that_refused_the_start_is_left()
    {
        var started = Connect(Usb("Nq1-A"));
        var refused = Connect(Usb("Nq1-B"));
        refused.Refusals["InitializeStreaming"] = new InvalidOperationException("The device is busy.");

        StartRecordingWhile(() => Disconnect(started));

        Assert.False(_viewModel.IsRecording);
        Assert.False(LoggingManager.Instance.Active);
        var message = Assert.Single(_viewModel.NotificationList).Message;
        Assert.Contains("each device that started is now disconnected", message, StringComparison.Ordinal);
        Assert.Contains("The device is busy.", message, StringComparison.Ordinal);
    }

    /// <summary>The guard on the two above: a device that records is still there, so the run stays on.</summary>
    [Fact]
    public void A_run_stays_on_when_one_board_that_started_is_left_after_the_start()
    {
        var leaves = Connect(Usb("Nq1-A"));
        Connect(Usb("Nq1-B"));

        StartRecordingWhile(() => Disconnect(leaves));

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Empty(_viewModel.NotificationList);
    }

    /// <summary>
    /// Review of #1354: a WiFi device connects while a start runs that every device then refuses.
    /// The run is over, so the app takes the mode that is true.
    /// </summary>
    [Fact]
    public void A_WiFi_device_that_connects_during_a_refused_start_changes_the_mode()
    {
        var usb = Connect(Usb("Nq1-USB"));
        _viewModel.SelectedLoggingMode = LogToDevice;
        usb.Refusals["StartSdCardLogging"] = new InvalidOperationException("No SD card is installed in the device.");

        StartRecordingWhile(() => Connect(Wifi("Nq1-WIFI")));

        Assert.False(_viewModel.IsRecording);
        AssertAppMode(StreamToApp);
        Assert.Equal(DeviceMode.StreamToApp, usb.Mode);
        Assert.Contains(_viewModel.NotificationList, n =>
            n.Message.Contains("The logging mode is now", StringComparison.Ordinal)
            && n.Message.Contains("Nq1-WIFI", StringComparison.Ordinal));
    }

    /// <summary>
    /// A board that came back during a live preview is not in the preview, but the session of a REC
    /// lists its channels. REC did not start it, and nothing said so.
    /// </summary>
    [Fact]
    public void REC_during_a_preview_starts_a_board_that_came_back_during_the_preview()
    {
        var first = ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = ConnectWithInputs("Nq1-B", "AI0");
        Assert.True(_viewModel.IsPreviewing);
        Assert.Empty(late.Commands);

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.Contains(LoggingManager.Instance.Session.DeviceMetadata, row => row.DeviceSerialNo == "Nq1-B");
        Assert.Equal(["InitializeStreaming"], late.Commands);
        // The board that streams is not started again.
        Assert.Equal(["InitializeStreaming"], first.Commands);
        Assert.Empty(_viewModel.NotificationList);
    }

    /// <summary>The recording of the other board goes on, and the message names the one that is not in it.</summary>
    [Fact]
    public void REC_during_a_preview_names_a_late_board_that_does_not_start()
    {
        var first = ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = ConnectWithInputs("Nq1-B", "AI0");
        late.Refusals["InitializeStreaming"] = new InvalidOperationException("The device is busy.");

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Equal(["InitializeStreaming"], first.Commands);
        var message = Assert.Single(_viewModel.NotificationList).Message;
        Assert.Contains("these devices are not part of it", message, StringComparison.Ordinal);
        Assert.Contains($"{DeviceLabels.For(late)}: ", message, StringComparison.Ordinal);
        Assert.DoesNotContain($"{DeviceLabels.For(first)}: ", message, StringComparison.Ordinal);

        // It records nothing, so it does not keep the run on.
        Disconnect(first);
        Assert.False(_viewModel.IsLogging);
    }

    /// <summary>A board with no channel on has nothing to record, and the session does not list it.</summary>
    [Fact]
    public void REC_during_a_preview_leaves_a_late_board_with_no_channel_alone()
    {
        ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = Connect(Usb("Nq1-B"));

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.Empty(late.Commands);
    }

    /// <summary>Two boards that report no serial number are two boards: the channel is on the first one only.</summary>
    [Fact]
    public void REC_during_a_preview_does_not_take_a_channel_of_another_board_with_no_serial_number()
    {
        ConnectWithInputs("", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = Connect(Usb(""));

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.Empty(late.Commands);
    }

    /// <summary>
    /// Two boards with no serial number share the stored one, so their names must differ from each
    /// other too (#670). A name of the board that streams changes only when the late board has the same one.
    /// </summary>
    [Fact]
    public void REC_during_a_preview_keeps_the_names_of_two_boards_with_no_serial_number_apart()
    {
        ConnectWithInputs("", "Flow", "Temp");
        _viewModel.ToggleStreamCommand.Execute(null);
        _subscribed[0].Name = "Renamed";
        var late = ConnectWithInputs("", "Temp");

        _viewModel.IsRecording = true;

        Assert.Equal(["InitializeStreaming"], late.Commands);
        Assert.Equal(["Flow", "Temp (AI1)", "Temp"], _subscribed.Select(channel => channel.RecordedName));
    }

    /// <summary>
    /// The start of a run makes the names of a board's channels unique, because the samples are
    /// stored by name (#670). A late board missed that.
    /// </summary>
    [Fact]
    public void REC_during_a_preview_gives_the_channels_of_a_late_board_unique_names()
    {
        ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        ConnectWithInputs("Nq1-B", "Temp", "Temp");
        // A new name of a channel that streams waits for the next run (#668).
        _subscribed[0].Name = "Renamed";

        _viewModel.IsRecording = true;

        Assert.Equal(["AI0", "Temp", "Temp (AI1)"], _subscribed.Select(channel => channel.RecordedName));
        var row = Assert.Single(LoggingManager.Instance.Session.DeviceMetadata, r => r.DeviceSerialNo == "Nq1-B");
        Assert.Equal(["Temp", "Temp (AI1)"], row.ReadChannels().Select(channel => channel.Name));
    }

    /// <summary>The board that streamed goes while the late one starts: the late one records on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recording_goes_on_with_a_late_board_that_took_the_start(bool lateRefuses)
    {
        var first = ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = ConnectWithInputs("Nq1-B", "AI0");
        if (lateRefuses) { late.Refusals["InitializeStreaming"] = new InvalidOperationException("The device is busy."); }

        StartRecordingWhile(() => Disconnect(first));

        Assert.Equal(!lateRefuses, late.Commands.Contains("InitializeStreaming"));
        Assert.Equal(!lateRefuses, _viewModel.IsRecording);
        Assert.Equal(!lateRefuses, LoggingManager.Instance.Active);
        Assert.Equal(lateRefuses ? 1 : 0, _viewModel.NotificationList.Count);
    }

    /// <summary>A STOP while the late board starts waits for its start, so that no board streams on.</summary>
    [Fact]
    public void A_stop_while_a_late_board_starts_stops_every_board()
    {
        var first = ConnectWithInputs("Nq1-A", "AI0");
        _viewModel.ToggleStreamCommand.Execute(null);
        var late = ConnectWithInputs("Nq1-B", "AI0");

        StartRecordingWhile(() =>
        {
            Assert.True(_viewModel.IsStartingRun);
            Assert.True(_viewModel.IsRecording);
            _viewModel.IsLogging = false;
            Assert.DoesNotContain("StopStreaming", first.Commands);
        });

        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Equal(["InitializeStreaming", "StopStreaming"], first.Commands);
        Assert.Equal(["InitializeStreaming", "StopStreaming"], late.Commands);
    }
}
