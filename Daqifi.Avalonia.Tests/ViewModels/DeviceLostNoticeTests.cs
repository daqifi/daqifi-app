using System.ComponentModel;
using Avalonia.Controls;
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

    [Theory]
    [InlineData(RunOutcome.PreviewStopped, "The live view stopped. Nothing was recorded.")]
    [InlineData(RunOutcome.RecordingSaved, "The recording \"Session 7\" was saved. Open it in Logged Data.")]
    [InlineData(RunOutcome.RecordingNotSaved, "The recording stopped before it got samples. Nothing was saved.")]
    [InlineData(RunOutcome.PreviewContinues, "The live view continues on the other connected devices.")]
    [InlineData(RunOutcome.RecordingContinues, "The recording continues on the other connected devices.")]
    public void The_notice_says_what_happened_to_the_run(RunOutcome outcome, string line)
    {
        var text = DeviceLostNotice.Compose(Reason, outcome, "Session 7", reconnectsOnReplug: true);

        Assert.Equal(
            string.Join(Environment.NewLine + Environment.NewLine,
                Reason, line, "Plug the cable in again. The app then connects the device again."),
            text);
    }

    [Fact]
    public void Nothing_running_gives_no_run_line_and_a_device_that_is_not_watched_is_connected_by_hand()
    {
        var text = DeviceLostNotice.Compose(Reason, RunOutcome.None, null, reconnectsOnReplug: false);

        Assert.Equal(
            Reason + Environment.NewLine + Environment.NewLine
                   + "To use the device again, connect it from the Devices tab.",
            text);
    }

    [Fact]
    public void An_empty_reason_falls_back_to_the_generic_sentence() =>
        Assert.StartsWith(
            "Device disconnected unexpectedly.",
            DeviceLostNotice.Compose(string.Empty, RunOutcome.None, null, reconnectsOnReplug: false));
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
        _viewModel = new DaqifiViewModel(_dialogs, firmwareDownloadService: new DroppedDeviceSessionStopTests.OfflineDownloadService());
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
            p => new SerialStreamingDevice(p),
            d =>
            {
                ((SerialStreamingDevice)d).DeviceSerialNo = serial;
                return Task.FromResult(new ConnectionAttemptResult(d, DAQiFiConnectionStatus.Connected));
            },
            _ => { },
            () => ConnectionManager.Instance.ConnectedDevices,
            () => DateTime.UtcNow,
            _ => new TaskCompletionSource().Task);
        _viewModel.ReplugReconnector = reconnector;
        var dropped = new SerialStreamingDevice(port) { DeviceSerialNo = serial };

        var notice = DropDevice(dropped);

        Assert.Equal(DeviceLostNotice.Title, notice.Title);
        Assert.EndsWith("Plug the cable in again. The app then connects the device again.", notice.ErrorMessage);
        Assert.True(reconnector.IsWatching);

        await reconnector.PollOnceAsync();
        ports.Add(port);
        await reconnector.PollOnceAsync();

        Assert.Equal(DeviceLostNotice.ReconnectedTitle, notice.Title);
        Assert.StartsWith($"{DeviceLabels.For(dropped)} is connected again.", notice.ErrorMessage);
        Assert.False(reconnector.IsWatching);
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
