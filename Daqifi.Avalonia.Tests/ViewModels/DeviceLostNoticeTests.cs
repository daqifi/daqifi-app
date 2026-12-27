using System.ComponentModel;
using Avalonia.Controls;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;
using RunOutcome = Daqifi.Desktop.DeviceLostNotice.RunOutcome;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #888: the words of the connection-lost notice.
/// </summary>
public sealed class DeviceLostNoticeTextTests
{
    private const string Reason = "Nyquist 1 0441 disconnected (connection lost).";
    private static readonly string Gap = Environment.NewLine + Environment.NewLine;

    [Theory]
    [InlineData(RunOutcome.PreviewStopped, "The live view stopped. Nothing was recorded.")]
    [InlineData(RunOutcome.RecordingSaving, "The app is saving the recording \"Session 7\".")]
    [InlineData(RunOutcome.RecordingSaved, "The recording \"Session 7\" was saved with 497 samples. Open it in Logged Data.")]
    [InlineData(RunOutcome.RecordingSaveNotConfirmed, "The app could not confirm that all samples of the recording \"Session 7\" were saved. Look for it in Logged Data.")]
    [InlineData(RunOutcome.RecordingNotSaved, "The recording stopped before it got samples. Nothing was saved.")]
    [InlineData(RunOutcome.PreviewContinues, "The live view continues on the other connected devices.")]
    [InlineData(RunOutcome.RecordingContinues, "The recording continues on the other connected devices.")]
    public void The_notice_says_what_happened_to_the_run(RunOutcome outcome, string line)
    {
        var state = new DeviceLostNotice.State(Reason, outcome, "Session 7", 497, ReconnectsOnReplug: true);

        Assert.Equal(DeviceLostNotice.Title, DeviceLostNotice.TitleOf(state));
        Assert.Equal(
            string.Join(Gap, Reason, line, "Plug the cable in again. The app then connects the device again."),
            DeviceLostNotice.Compose(state));
    }

    [Fact]
    public void Nothing_running_gives_no_run_line_and_a_device_that_is_not_watched_is_connected_by_hand() =>
        Assert.Equal(
            Reason + Gap + "To use the device again, connect it from the Devices tab.",
            DeviceLostNotice.Compose(new DeviceLostNotice.State(Reason, RunOutcome.None, null, null, false)));

    [Fact]
    public void An_empty_reason_falls_back_to_the_generic_sentence() =>
        Assert.StartsWith(
            "Device disconnected unexpectedly.",
            DeviceLostNotice.Compose(new DeviceLostNotice.State(string.Empty, RunOutcome.None, null, null, false)));

    /// <summary>A reconnect keeps what the notice says about the recording.</summary>
    [Fact]
    public void A_reconnected_board_keeps_the_run_line()
    {
        var state = new DeviceLostNotice.State(
            Reason, RunOutcome.RecordingSaved, "Session 7", 497, true, ReconnectedLabel: "Nyquist 1 0441");

        Assert.Equal(DeviceLostNotice.ReconnectedTitle, DeviceLostNotice.TitleOf(state));
        Assert.Equal(
            string.Join(Gap,
                "Nyquist 1 0441 is connected again.",
                "The recording \"Session 7\" was saved with 497 samples. Open it in Logged Data.",
                "The app does not start a stream. Push START when you are ready."),
            DeviceLostNotice.Compose(state));
    }

    /// <summary>
    /// #1439: a board with its own power goes on with its log when the cable is pulled, and the notice
    /// said nothing about it, so the log seemed lost. It must not promise a complete log: a board with
    /// only USB power goes off with the cable.
    /// </summary>
    [Theory]
    [InlineData(RunOutcome.SdCardLog, "", "The app does not start a new log.")]
    [InlineData(RunOutcome.SdCardLogOthersContinue, " The other connected devices continue to log.",
        "It does not log again now. It logs in the next run that you start.")]
    public void A_board_that_logged_to_its_card_can_still_log_and_the_notice_says_where_the_log_is(
        RunOutcome outcome, string others, string lastLine)
    {
        var state = new DeviceLostNotice.State(Reason, outcome, null, null, ReconnectsOnReplug: true);

        Assert.Equal(
            string.Join(Gap, Reason, DeviceLostNotice.SdCardLogText + others,
                "Plug the cable in again. The app then connects the device again."),
            DeviceLostNotice.Compose(state));
        Assert.Equal(
            string.Join(Gap, "Nyquist 1 0441 is connected again.", DeviceLostNotice.SdCardLogEndedText + others, lastLine),
            DeviceLostNotice.Compose(state with { ReconnectedLabel = "Nyquist 1 0441" }));
    }

    /// <summary>
    /// Review of PR #894: a run that continues on the other devices is still running, so the
    /// notice does not tell the user to push START. It says that the board that is back does not
    /// join that run.
    /// </summary>
    [Theory]
    [InlineData(RunOutcome.PreviewContinues,
        "The live view continues on the other connected devices.",
        "It does not join the live view that continues. It streams in the next run that you start.")]
    [InlineData(RunOutcome.RecordingContinues,
        "The recording continues on the other connected devices.",
        "It does not join the recording that continues. It streams in the next run that you start.")]
    public void A_reconnected_board_during_a_run_that_continues_is_not_told_to_push_start(
        RunOutcome outcome, string runLine, string lastLine)
    {
        var state = new DeviceLostNotice.State(
            Reason, outcome, null, null, true, ReconnectedLabel: "Nyquist 1 0441");

        var text = DeviceLostNotice.Compose(state);

        Assert.Equal(string.Join(Gap, "Nyquist 1 0441 is connected again.", runLine, lastLine), text);
        Assert.DoesNotContain("START", text);
    }
}

/// <summary>
/// Issue #888: the shell's connection-lost notice names the device by its label, says what
/// happened to the run, and says what to do next; and a USB board that comes back is connected
/// again and the open notice says so.
/// </summary>
/// <remarks>
/// Same singletons and same collection as <see cref="DroppedDeviceSessionStopTests"/>, and the same
/// shape of drop: the device leaves the manager's list, then the notification is raised and the
/// handler is called directly, because the view model subscribes to the manager only when the
/// desktop app has started.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLostNoticeShellTests : IDisposable
{
    private readonly CapturingDialogService _dialogs = new();
    private readonly DaqifiViewModel _viewModel;
    private readonly List<IStreamingDevice> _registered = [];

    public DeviceLostNoticeShellTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _viewModel = new DaqifiViewModel(_dialogs, firmwareDownloadService: new FakeFirmwareDownloadService());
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
        ConnectionManager.Instance.NotifyConnection = false;
        ConnectionManager.Instance.LastDisconnectReason = string.Empty;
        ConnectionManager.Instance.LastDroppedDevice = null;
    }

    private RecordingStreamingDevice AConnectedDevice(string serial)
    {
        var device = new RecordingStreamingDevice(serial);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);
        return device;
    }

    /// <summary>
    /// What <c>ConnectionManager.TearDownDroppedDevice</c> leaves: the device out of the lists, then
    /// the reason, the dropped device and the flag. With <paramref name="listPassFirst"/> the
    /// <c>"ConnectedDevices"</c> pass the removal raises runs first, as it does in the app, and
    /// closes the run before the notification is handled.
    /// </summary>
    private ErrorDialogViewModel DropDevice(IStreamingDevice device, bool listPassFirst = false)
    {
        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        _registered.Remove(device);
        _viewModel.ConnectedDevices.Remove(device);

        if (listPassFirst)
        {
            _viewModel.UpdateUi(
                ConnectionManager.Instance,
                new PropertyChangedEventArgs(nameof(ConnectionManager.ConnectedDevices)));
        }

        ConnectionManager.Instance.LastDisconnectReason = $"{DeviceLabels.For(device)} disconnected (connection lost).";
        ConnectionManager.Instance.LastDroppedDevice = device;
        ConnectionManager.Instance.NotifyConnection = true;
        _viewModel.UpdateUi(
            ConnectionManager.Instance,
            new PropertyChangedEventArgs(nameof(ConnectionManager.NotifyConnection)));

        return Assert.IsType<ErrorDialogViewModel>(Assert.Single(_dialogs.Shown));
    }

    [Fact]
    public void The_notice_has_a_title_that_names_the_event_and_is_consumed()
    {
        var device = AConnectedDevice("Nq1-IDLE");

        var notice = DropDevice(device);

        Assert.Equal(DeviceLostNotice.Title, notice.Title);
        Assert.StartsWith(DeviceLabels.For(device), notice.ErrorMessage);
        Assert.False(ConnectionManager.Instance.NotifyConnection);
        Assert.Equal(string.Empty, ConnectionManager.Instance.LastDisconnectReason);
        Assert.Null(ConnectionManager.Instance.LastDroppedDevice);
    }

    /// <summary>
    /// A restart ends the stream of the other program or the recording, so the notice must not ask for
    /// it as it does for another WiFi board.
    /// </summary>
    [Theory]
    [InlineData(OtherProgramUse.Known,
        "Another program gets data from the device, so the app did not connect it again. " +
        "When that program has finished, connect the device from the Devices tab.")]
    [InlineData(OtherProgramUse.SdCard,
        "The device is recording to its SD card, so the app did not connect it again. " +
        "When that recording has ended, connect the device from the Devices tab.")]
    public void A_board_in_use_is_to_be_connected_later(OtherProgramUse use, string advice)
    {
        var notice = DropWifiDevice(use);

        Assert.EndsWith(
            Environment.NewLine + Environment.NewLine +
            advice,
            notice.ErrorMessage);
        Assert.DoesNotContain("switch the device off", notice.ErrorMessage);
    }

    /// <summary>
    /// The board gave no clear answer. The notice must warn about the other program first, and must
    /// keep the step that brings back a board whose console stopped answering (#1262).
    /// </summary>
    [Fact]
    public void A_board_with_no_clear_answer_gets_a_warning_and_then_the_way_out()
    {
        var notice = DropWifiDevice(OtherProgramUse.Possible);

        Assert.EndsWith(
            Environment.NewLine + Environment.NewLine +
            "Another program can be using the device. If you restart it now, that program gets no more " +
            "data. Connect it from the Devices tab. If it does not connect and no other program uses it, " +
            "switch the device off and then on, wait 30 s, and connect again.",
            notice.ErrorMessage);
    }

    private ErrorDialogViewModel DropWifiDevice(OtherProgramUse use)
    {
        var device = new Daqifi.Desktop.Device.WiFiDevice.DaqifiStreamingDevice(
            System.Net.IPAddress.Loopback, 9760, "Nq1-BUSY") { LostToOtherProgram = use };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);

        return DropDevice(device);
    }

    /// <summary>
    /// #1262: a WiFi board whose console stopped answering accepts the next connect and does not
    /// answer it either. The notice must name the step that brings it back. A USB board does not
    /// get that step.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, true)]
    [InlineData(ConnectionType.Usb, false)]
    public void A_dropped_wifi_device_is_told_to_switch_off_and_on_if_it_does_not_connect(
        ConnectionType connectionType, bool expectsOffAndOn)
    {
        var device = new RecordingStreamingDevice("Nq1-LOST-1262", connectionType);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        _viewModel.ConnectedDevices.Add(device);

        var notice = DropDevice(device);

        const string offAndOn = "To use the device again, connect it from the Devices tab. If it does not " +
                                "connect, switch the device off and then on, wait 30 s, and connect again.";
        if (expectsOffAndOn)
        {
            Assert.EndsWith(offAndOn, notice.ErrorMessage);
        }
        else
        {
            Assert.EndsWith("To use the device again, connect it from the Devices tab.", notice.ErrorMessage);
            Assert.DoesNotContain("off and then on", notice.ErrorMessage);
        }
    }

    [Fact]
    public void A_drop_during_a_preview_says_nothing_was_recorded()
    {
        var device = AConnectedDevice("Nq1-PREVIEW-888");
        _viewModel.ToggleStreamCommand.Execute(null);
        Assert.True(_viewModel.IsPreviewing);

        var notice = DropDevice(device, listPassFirst: true);

        Assert.Contains("The live view stopped. Nothing was recorded.", notice.ErrorMessage);
        Assert.False(_viewModel.IsLogging);
    }

    /// <summary>
    /// A recording with no samples is deleted when it closes, so the notice must not say it was
    /// saved. This is also the test that tells the session lookup apart: a recording WITH samples
    /// is listed, and the notice names it, but closing one in this process-wide logger starts a
    /// background count that marshals with <c>Dispatcher.UIThread.Invoke</c>, which never returns
    /// without an app lifetime and leaves the logger "saving" for every later test. The saved case
    /// is checked in the HeadlessBench <c>drop-mid-stream</c> row instead, through the log line the
    /// notice writes.
    /// </summary>
    [Fact]
    public void A_drop_during_a_recording_with_no_samples_says_nothing_was_saved()
    {
        var device = AConnectedDevice("Nq1-REC-EMPTY-888");
        _viewModel.IsLogging = true;

        var notice = DropDevice(device);

        Assert.Contains("Nothing was saved.", notice.ErrorMessage);
    }

    /// <summary>#1439: the notice said nothing about a log that the board itself writes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_drop_during_a_log_to_the_SD_card_says_where_the_log_is(bool anotherLogs)
    {
        var dropping = AConnectedDevice("Nq1-SD-DROP");
        dropping.StartSdCardLogging();
        if (anotherLogs) { AConnectedDevice("Nq1-SD-STAYS").StartSdCardLogging(); }

        var notice = DropDevice(dropping);

        Assert.Contains(DeviceLostNotice.SdCardLogText, notice.ErrorMessage);
        Assert.Equal(anotherLogs, notice.ErrorMessage.Contains("The other connected devices continue to log."));
    }

    [Fact]
    public void A_drop_from_a_fleet_says_the_recording_continues()
    {
        var dropping = AConnectedDevice("Nq1-FLEET-A");
        AConnectedDevice("Nq1-FLEET-B");
        _viewModel.IsLogging = true;

        var notice = DropDevice(dropping);

        Assert.Contains("The recording continues on the other connected devices.", notice.ErrorMessage);
        Assert.True(_viewModel.IsRecording);
    }

    /// <summary>
    /// A user's own DISCONNECT closes a run through the same list pass. A later drop with nothing
    /// running must not report that run.
    /// </summary>
    [Fact]
    public void A_run_the_user_closed_is_not_reported_by_a_later_drop()
    {
        var first = AConnectedDevice("Nq1-USER-888");
        _viewModel.ToggleStreamCommand.Execute(null);
        ConnectionManager.Instance.UnregisterConnectedDevice(first);
        _registered.Remove(first);
        _viewModel.ConnectedDevices.Remove(first);
        _viewModel.UpdateUi(
            ConnectionManager.Instance,
            new PropertyChangedEventArgs(nameof(ConnectionManager.ConnectedDevices)));
        Assert.False(_viewModel.IsLogging);

        var second = AConnectedDevice("Nq1-LATER-888");
        var notice = DropDevice(second, listPassFirst: true);

        Assert.DoesNotContain("live view", notice.ErrorMessage);
        Assert.DoesNotContain("recording", notice.ErrorMessage);
    }

    /// <summary>
    /// A USB board: the notice says to plug the cable in again, and when the same board comes back
    /// the open notice changes to say it is connected again.
    /// </summary>
    [Fact]
    public async Task A_USB_board_that_comes_back_is_connected_again_and_the_notice_says_so()
    {
        const string port = "/dev/cu.usbmodem-test-888";
        const string serial = "SN-USB-888-VM";
        var ports = new List<string>();
        var reconnector = new UsbReplugReconnector(
            () => ports.ToList(),
            p => Task.FromResult<IStreamingDevice?>(new SerialStreamingDevice(p) { DeviceSerialNo = serial }),
            d => Task.FromResult(new ConnectionAttemptResult(d, DAQiFiConnectionStatus.Connected)),
            _ => { },
            () => ConnectionManager.Instance.ConnectedDevices,
            () => DateTime.UtcNow,
            _ => new TaskCompletionSource().Task);
        _viewModel.ReplugReconnector = reconnector;
        var dropped = new SerialStreamingDevice(port) { DeviceSerialNo = serial };

        var notice = DropDevice(dropped);

        Assert.Equal(DeviceLostNotice.Title, notice.Title);
        Assert.EndsWith("Plug the cable in again. The app then connects the device again.", notice.ErrorMessage);
        Assert.False(notice.IsGoodNews);
        // A pulled cable is not a failure of the app, so the icon is amber, not red.
        Assert.True(notice.IsWarning);
        Assert.False(new ErrorDialogViewModel("A real error").IsWarning);
        Assert.True(reconnector.IsWatching);

        await reconnector.PollOnceAsync();
        ports.Add(port);
        await reconnector.PollOnceAsync();

        Assert.Equal(DeviceLostNotice.ReconnectedTitle, notice.Title);
        Assert.StartsWith($"{DeviceLabels.For(dropped)} is connected again.", notice.ErrorMessage);
        Assert.True(notice.IsGoodNews);
        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// Issue #903: the user connects the board by hand, and it drops again before the reconnector's
    /// next pass ends the first watch. When the board comes back, both open notices say so.
    /// </summary>
    [Fact]
    public async Task A_board_that_drops_again_before_the_first_watch_ended_updates_both_notices()
    {
        const string port = "/dev/cu.usbmodem-test-903";
        const string serial = "SN-USB-903-VM";
        var ports = new List<string>();
        var reconnector = new UsbReplugReconnector(
            () => ports.ToList(),
            p => Task.FromResult<IStreamingDevice?>(new SerialStreamingDevice(p) { DeviceSerialNo = serial }),
            d => Task.FromResult(new ConnectionAttemptResult(d, DAQiFiConnectionStatus.Connected)),
            _ => { },
            () => ConnectionManager.Instance.ConnectedDevices,
            () => DateTime.UtcNow,
            _ => new TaskCompletionSource().Task);
        _viewModel.ReplugReconnector = reconnector;

        var first = DropDevice(new SerialStreamingDevice(port) { DeviceSerialNo = serial });
        _dialogs.Shown.Clear();

        // Connected by hand from the connect dialog, then dropped again before the next pass.
        var byHand = new SerialStreamingDevice(port) { DeviceSerialNo = serial };
        ConnectionManager.Instance.RegisterConnectedDevice(byHand);
        _registered.Add(byHand);
        _viewModel.ConnectedDevices.Add(byHand);
        var second = DropDevice(byHand);
        Assert.NotSame(first, second);

        ports.Add(port);
        await reconnector.PollOnceAsync();

        foreach (var notice in new[] { first, second })
        {
            Assert.Equal(DeviceLostNotice.ReconnectedTitle, notice.Title);
            Assert.StartsWith($"{DeviceLabels.For(byHand)} is connected again.", notice.ErrorMessage);
            Assert.DoesNotContain("Plug the cable in again", notice.ErrorMessage);
            Assert.True(notice.IsGoodNews);
        }

        Assert.False(reconnector.IsWatching);
    }

    /// <summary>
    /// Real-board check of PR #894: when the 2-minute window ends, the open notice stops promising
    /// a reconnect and says to connect the device from the Devices tab.
    /// </summary>
    [Fact]
    public async Task When_the_window_ends_the_notice_stops_promising_a_reconnect()
    {
        const string port = "/dev/cu.usbmodem-test-888";
        var now = DateTime.UtcNow;
        var reconnector = new UsbReplugReconnector(
            () => [],
            _ => Task.FromResult<IStreamingDevice?>(null),
            d => Task.FromResult(new ConnectionAttemptResult(d, DAQiFiConnectionStatus.Connected)),
            _ => { },
            () => ConnectionManager.Instance.ConnectedDevices,
            () => now,
            _ => new TaskCompletionSource().Task);
        _viewModel.ReplugReconnector = reconnector;

        var notice = DropDevice(new SerialStreamingDevice(port) { DeviceSerialNo = "SN-USB-888-VM" });
        Assert.EndsWith("Plug the cable in again. The app then connects the device again.", notice.ErrorMessage);

        now += UsbReplugReconnector.Window + TimeSpan.FromSeconds(1);
        await reconnector.PollOnceAsync();

        Assert.Equal(DeviceLostNotice.Title, notice.Title);
        Assert.EndsWith("To use the device again, connect it from the Devices tab.", notice.ErrorMessage);
        Assert.DoesNotContain("Plug the cable in again", notice.ErrorMessage);
        Assert.False(notice.IsGoodNews);
    }

    /// <summary>
    /// Review of PR #894: a recording is not reported as saved until its save is confirmed. The
    /// notice says "saving" while the writer is still busy (here: a save that has not completed),
    /// then the committed count.
    /// </summary>
    [Fact]
    public void A_recording_is_reported_saved_only_with_its_committed_count()
    {
        var save = new TaskCompletionSource<long?>();

        var notice = _viewModel.ShowDeviceLostNotice(
            "Nyquist 1 0441 disconnected (connection lost).", null, RunOutcome.RecordingSaving, "Session 9", save.Task);

        Assert.Contains("The app is saving the recording \"Session 9\".", notice.ErrorMessage);
        Assert.DoesNotContain("was saved", notice.ErrorMessage);

        save.SetResult(497);

        Assert.Contains("The recording \"Session 9\" was saved with 497 samples.", notice.ErrorMessage);
        Assert.Equal(DeviceLostNotice.Title, notice.Title);
    }

    /// <summary>
    /// A save that cannot be confirmed (the writer still held samples, or the count failed) and a
    /// save that throws both say so, and never say "saved".
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_save_that_is_not_confirmed_is_reported_as_not_confirmed(bool throws)
    {
        var save = new TaskCompletionSource<long?>();
        var notice = _viewModel.ShowDeviceLostNotice(
            "Nyquist 1 0441 disconnected (connection lost).", null, RunOutcome.RecordingSaving, "Session 9", save.Task);

        if (throws) { save.SetException(new IOException("disk full")); } else { save.SetResult(null); }

        Assert.Contains("could not confirm that all samples of the recording \"Session 9\" were saved", notice.ErrorMessage);
        Assert.DoesNotContain("was saved", notice.ErrorMessage);
    }

    /// <summary>
    /// The notice always shows for a drop (#893 relies on it), and a quick reconnect and a late save
    /// do not hide each other: the open notice ends with both.
    /// </summary>
    [Fact]
    public async Task A_quick_reconnect_and_a_late_save_both_reach_the_open_notice()
    {
        const string port = "/dev/cu.usbmodem-test-888b";
        const string serial = "SN-USB-888-SAVE";
        var ports = new List<string>();
        var reconnector = new UsbReplugReconnector(
            () => ports.ToList(),
            p => Task.FromResult<IStreamingDevice?>(new SerialStreamingDevice(p) { DeviceSerialNo = serial }),
            d => Task.FromResult(new ConnectionAttemptResult(d, DAQiFiConnectionStatus.Connected)),
            _ => { },
            () => ConnectionManager.Instance.ConnectedDevices,
            () => DateTime.UtcNow,
            _ => new TaskCompletionSource().Task);
        _viewModel.ReplugReconnector = reconnector;
        var dropped = new SerialStreamingDevice(port) { DeviceSerialNo = serial };
        var save = new TaskCompletionSource<long?>();

        var notice = _viewModel.ShowDeviceLostNotice(
            "Device -AVE disconnected (connection lost).", dropped, RunOutcome.RecordingSaving, "Session 9", save.Task);
        Assert.IsType<ErrorDialogViewModel>(Assert.Single(_dialogs.Shown));

        ports.Add(port);
        await reconnector.PollOnceAsync();
        save.SetResult(12);

        Assert.Equal(DeviceLostNotice.ReconnectedTitle, notice.Title);
        Assert.Contains("is connected again.", notice.ErrorMessage);
        Assert.Contains("was saved with 12 samples.", notice.ErrorMessage);
    }

    /// <summary>Records each dialog view model the shell shows, and shows nothing.</summary>
    private sealed class CapturingDialogService : IDialogService
    {
        public List<object> Shown { get; } = [];

        public void Register(Control view) { }

        public void Unregister(Control view) { }

        public Task<bool?> ShowDialogAsync<T>(object ownerViewModel, object viewModel) where T : Window
        {
            Shown.Add(viewModel);
            return Task.FromResult<bool?>(true);
        }
    }
}
