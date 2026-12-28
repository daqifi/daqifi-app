using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #699: during a run, APPLY NETWORK SETTINGS and the firmware UPDATE were enabled. Each one
/// stops the device's stream first and nothing starts it again, so the toggle kept reading
/// LOGGING ON over a session that recorded nothing more.
/// </summary>
/// <remarks>
/// <para>
/// The fix disables those commands (and FLASH WIFI) while a run is ON or starting, as the logging
/// mode is (#536), and refuses them in the command body with a message for any other route. These
/// tests pin both halves, the announcements that keep a button's state current, and the direction
/// that must still work: with no run, APPLY reaches the device as before.
/// </para>
/// <para>
/// In <see cref="AppHostCollection"/> because the <see cref="DaqifiViewModel.IsLogging"/> setter
/// writes the <see cref="LoggingManager"/> singleton, as in <see cref="LoggingModeMidSessionTests"/>.
/// The collection does not run in parallel with the classes that write
/// <c>ConnectionManager.Instance.DeviceBeingUpdated</c>, which the APPLY condition also reads.
/// </para>
/// </remarks>
[Collection(AppHostCollection.Name)]
public class DeviceSetupDuringRunTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-699", ConnectionType.Usb);

    public DeviceSetupDuringRunTests()
    {
        // Gives LoggingManager.Instance its context factory, against the throwaway data directory
        // the assembly's module initializer already points DAQIFI_DATA_DIR at. Idempotent.
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;

        _viewModel = new DaqifiViewModel(new NullDialogService());
        _viewModel.ConnectedDevices.Add(_device);
        _viewModel.SelectedDevice = _device;
    }

    public void Dispose()
    {
        try
        {
            _viewModel.IsLogging = false;
            LoggingManager.Instance.Active = false;
            LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        }
        catch
        {
            // best-effort cleanup of the singleton
        }

        _viewModel.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The issue's first check: during a recording, APPLY is disabled and does nothing.</summary>
    [Fact]
    public async Task Apply_network_settings_is_disabled_and_refused_during_a_recording()
    {
        _viewModel.IsLogging = true;
        Assert.True(LoggingManager.Instance.Active);
        _device.Commands.Clear();

        Assert.False(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));

        // Executed anyway, as a route that does not read CanExecute would.
        await _viewModel.NetworkSettings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(0, _device.UpdateNetworkConfigurationCalls);
        Assert.Empty(_device.Commands);
        Assert.False(_viewModel.NetworkSettings.Applied);
        Assert.Equal(NetworkSettingsEditor.LockedByRunMessage, _viewModel.NetworkSettings.Error);

        // The run is untouched, and the app still says so.
        Assert.True(_viewModel.IsLogging);
        Assert.True(LoggingManager.Instance.Active);
    }

    /// <summary>
    /// A live preview streams too, and APPLY's stop would freeze it with no message. The preview
    /// reads <see cref="DaqifiViewModel.IsLogging"/> true, so it is locked as a recording is.
    /// </summary>
    [Fact]
    public void Apply_network_settings_is_disabled_during_a_live_preview()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        Assert.True(_viewModel.IsPreviewing);

        Assert.False(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.True(_viewModel.IsDeviceSetupLockedByRun);
    }

    /// <summary>
    /// A session the toggle did not start: a device that kept logging to its SD card across a
    /// reconnect. The toggle shows ON, so APPLY must be locked too.
    /// </summary>
    [Fact]
    public async Task Apply_network_settings_is_refused_while_a_device_logs_to_its_sd_card()
    {
        _device.StartSdCardLogging();
        Assert.True(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);

        Assert.False(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));
        await _viewModel.NetworkSettings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(0, _device.UpdateNetworkConfigurationCalls);
        Assert.True(_device.IsLoggingToSdCard);
    }

    /// <summary>
    /// The issue's third check: with no run, APPLY is enabled and reaches the device, and an
    /// earlier refusal does not stay on the status line.
    /// </summary>
    [Fact]
    public async Task Apply_network_settings_works_again_when_the_run_ends()
    {
        _viewModel.IsLogging = true;
        await _viewModel.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(NetworkSettingsEditor.LockedByRunMessage, _viewModel.NetworkSettings.Error);

        _viewModel.IsLogging = false;

        Assert.True(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.False(_viewModel.IsDeviceSetupLockedByRun);
        await _viewModel.NetworkSettings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(1, _device.UpdateNetworkConfigurationCalls);
        Assert.Null(_viewModel.NetworkSettings.Error);
        Assert.Equal(NetworkSettingsEditor.OwnPasswordNotConfirmedText, _viewModel.NetworkSettings.Note);
    }

    /// <summary>
    /// Firmware 3.10.0 refuses a new name while the device streams, and the app does not read that
    /// answer, so SAVE NAME said "Name saved" for a name that the device did not take.
    /// </summary>
    [Fact]
    public async Task Save_name_is_disabled_and_refused_during_a_run()
    {
        _viewModel.PendingFriendlyName = "Rig A";
        Assert.True(_viewModel.SetFriendlyNameCommand.CanExecute(null)); // Arrangement: no run.
        _viewModel.IsLogging = true;

        Assert.False(_viewModel.SetFriendlyNameCommand.CanExecute(null));
        await _viewModel.SetFriendlyNameCommand.ExecuteAsync(null);

        Assert.False(_viewModel.FriendlyNameApplied);
        Assert.Equal("Stop streaming before you save the name.", _viewModel.FriendlyNameError);
        Assert.NotEqual("Rig A", _device.FriendlyName);

        _viewModel.IsLogging = false;

        Assert.True(_viewModel.SetFriendlyNameCommand.CanExecute(null));
        await _viewModel.SetFriendlyNameCommand.ExecuteAsync(null);
        Assert.True(_viewModel.FriendlyNameApplied);
        Assert.Null(_viewModel.FriendlyNameError);
    }

    /// <summary>
    /// The issue's second check, at the shell: UPDATE is disabled during a run, and executed anyway
    /// it says why. (The prompt that must not open is pinned on a real USB device in
    /// <c>FirmwareUpdateConfirmationTests</c>.)
    /// </summary>
    [Fact]
    public async Task Update_firmware_is_disabled_and_refused_during_a_recording()
    {
        Assert.True(_viewModel.Firmware.UploadFirmwareCommand.CanExecute(null)); // Arrangement: no run.
        _viewModel.IsLogging = true;

        Assert.False(_viewModel.Firmware.UploadFirmwareCommand.CanExecute(null));
        await _viewModel.Firmware.UploadFirmwareCommand.ExecuteAsync(null);

        Assert.Contains(_viewModel.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedByRunMessage);
        Assert.False(_viewModel.Firmware.FirmwareUpdateConfirm.IsOpen);
        Assert.False(_viewModel.Firmware.IsFirmwareUploading);
        Assert.True(_viewModel.IsLogging);
    }

    /// <summary>
    /// FLASH WIFI (Windows only) also restarts the device's WiFi module over the connection the run
    /// uses. Its button is greyed here by the platform gate already, so the body is what is pinned.
    /// </summary>
    [Fact]
    public async Task Flash_wifi_is_refused_during_a_recording()
    {
        _viewModel.IsLogging = true;

        Assert.False(_viewModel.Firmware.UpdateWifiFirmwareOnlyCommand.CanExecute(null));
        await _viewModel.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Contains(_viewModel.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedByRunMessage);
        Assert.False(_viewModel.Firmware.IsFirmwareUploading);
    }

    /// <summary>FLASH WIFI restarts the device too, so it is refused during an import from the SD card.</summary>
    [Fact]
    public async Task Flash_wifi_is_refused_during_an_sd_card_import()
    {
        using var deviceLogs = new DeviceLogsViewModel(new RecordingAppLogger(), importer: null);
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.DeviceLogsViewModel))!.SetValue(_viewModel, deviceLogs);
        deviceLogs.BeginCancellableBusy();

        await _viewModel.Firmware.UpdateWifiFirmwareOnlyCommand.ExecuteAsync(null);

        Assert.Contains(_viewModel.NotificationList, n => n.Message == FirmwareUpdateViewModel.FirmwareLockedBySdCardTransferMessage);
    }

    /// <summary>
    /// A button reads CanExecute again only when its command says that it changed, and the drawer's
    /// hint only when the lock is announced. Without these, a button drawn before the run keeps its
    /// enabled state through it, and one drawn during the run stays disabled after it.
    /// </summary>
    [Fact]
    public void The_lock_is_announced_when_a_run_starts_and_ends()
    {
        var raised = new Dictionary<string, int> { ["apply"] = 0, ["update"] = 0, ["wifi"] = 0, ["name"] = 0 };
        _viewModel.NetworkSettings.ApplyCommand.CanExecuteChanged += (_, _) => raised["apply"]++;
        _viewModel.Firmware.UploadFirmwareCommand.CanExecuteChanged += (_, _) => raised["update"]++;
        _viewModel.Firmware.UpdateWifiFirmwareOnlyCommand.CanExecuteChanged += (_, _) => raised["wifi"]++;
        _viewModel.SetFriendlyNameCommand.CanExecuteChanged += (_, _) => raised["name"]++;
        var announced = new List<string?>();
        _viewModel.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        _viewModel.IsLogging = true;
        Assert.All(raised, r => Assert.True(r.Value >= 1, $"{r.Key} not raised at start"));
        Assert.Contains(nameof(DaqifiViewModel.IsDeviceSetupLockedByRun), announced);

        foreach (var key in raised.Keys.ToList()) raised[key] = 0;
        announced.Clear();

        _viewModel.IsLogging = false;
        Assert.All(raised, r => Assert.True(r.Value >= 1, $"{r.Key} not raised at end"));
        Assert.Contains(nameof(DaqifiViewModel.IsDeviceSetupLockedByRun), announced);
    }

    /// <summary>
    /// While a start waits for the devices (STARTING, #871), the devices are being commanded on
    /// another thread. An APPLY then would race that start, so the lock covers it too.
    /// </summary>
    [Fact]
    public void The_lock_covers_a_start_that_waits_for_the_devices()
    {
        var announced = new List<string?>();
        _viewModel.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        _viewModel.Run.IsStartingRun = true;

        Assert.True(_viewModel.IsDeviceSetupLockedByRun);
        Assert.False(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));
        Assert.False(_viewModel.Firmware.UploadFirmwareCommand.CanExecute(null));
        Assert.Contains(nameof(DaqifiViewModel.IsDeviceSetupLockedByRun), announced);

        _viewModel.Run.IsStartingRun = false;

        Assert.True(_viewModel.NetworkSettings.ApplyCommand.CanExecute(null));
    }
}
