using System.Reflection;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins what happens to the USB tab's device list when the serial finder is torn down and
/// recreated (issue #212, part 2).
///
/// <para>
/// The WiFi side has cleared its list on finder recreate since issue #621, with a comment
/// explaining that the bound list otherwise outlives the finder that populated it and keeps
/// devices that are no longer answering. The serial side never did, so the USB tab accumulated.
/// The case that bites is the firmware-flash resume: a flashed board re-enumerates its USB-CDC
/// port, can come back under a different port name, and the pre-flash row stays in the list
/// advertising a port that no longer exists and a firmware version it no longer runs.
/// </para>
///
/// <para>
/// The split these pin is deliberate. Clearing is right where discovery was torn down and is being
/// started afresh; it is wrong immediately after a failed connect, where the device that just
/// failed is the one the user is about to press Connect on again and a sweep only runs every two
/// seconds.
/// </para>
///
/// <para>
/// In the <c>ConnectionManager</c> singleton collection because <c>StartSerialDiscovery</c> reads
/// <c>ConnectionManager.Instance.IsFirmwareUpdateInProgress</c> and refuses to start while it is
/// set — a sibling class flipping that flag in parallel would silently skip the code under test.
/// No SQLite, no app host, and nothing here opens a serial port: the finder is replaced through
/// the view model's own factory seam by one that never probes.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class ConnectionDialogSerialListTests
{
    /// <summary>
    /// The firmware-resume path: discovery was stopped for the flash and is started again
    /// afterwards. What the old finder found must not survive into the new session.
    /// </summary>
    [Fact]
    public void Starting_serial_discovery_afresh_drops_what_the_previous_finder_found()
    {
        using var viewModel = CreateViewModel();
        SeedDiscoveredDevice(viewModel.Value, "COM-STALE");

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");

        Assert.Empty(viewModel.Value.AvailableSerialDevices);
        Assert.True(
            viewModel.Value.IsSerialDiscoveryScanning,
            "The 'Scanning for USB devices…' overlay is bound to this, so it has to follow the list.");
    }

    /// <summary>
    /// The other half of the decision. Recovering from a failed connect restarts discovery too, but
    /// blanking the list back to "Scanning…" would take away the exact device the user is most
    /// likely to retry and make them wait for it to be rediscovered. Upstream does not clear here
    /// either.
    /// </summary>
    [Fact]
    public void Resuming_after_a_failed_connect_keeps_the_device_the_user_is_about_to_retry()
    {
        using var viewModel = CreateViewModel();
        var stillListed = SeedDiscoveredDevice(viewModel.Value, "COM-RETRY");

        InvokePrivate(viewModel.Value, "ResumeSerialDiscoveryKeepingDiscoveredDevices");

        Assert.Same(stillListed, Assert.Single(viewModel.Value.AvailableSerialDevices));
        Assert.False(viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// Both entry points really do recreate the finder — otherwise the first test above would pass
    /// by taking an early return rather than by clearing, and the second would be asserting that
    /// nothing happened.
    /// </summary>
    [Fact]
    public void Both_entry_points_recreate_the_finder()
    {
        using var fresh = CreateViewModel();
        InvokePrivate(fresh.Value, "StartSerialDiscovery");
        Assert.NotNull(GetPrivateField(fresh.Value, "_serialFinder"));

        using var resumed = CreateViewModel();
        InvokePrivate(resumed.Value, "ResumeSerialDiscoveryKeepingDiscoveredDevices");
        Assert.NotNull(GetPrivateField(resumed.Value, "_serialFinder"));
    }

    /// <summary>
    /// The clear is only worth anything if the finder it retired cannot undo it. Unsubscribing
    /// <c>DeviceDiscovered</c> does not revoke a raise already in flight, and the mutation it
    /// queues onto the UI thread can land after the clear — so a retired finder could otherwise
    /// put the pre-flash port straight back. The watchdog makes this concrete by deliberately
    /// abandoning timed-out sweeps.
    /// </summary>
    [Fact]
    public async Task A_retired_finders_late_discovery_cannot_put_a_ghost_back()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var retiredFinder = GetPrivateField(viewModel.Value, "_serialFinder");
        Assert.NotNull(retiredFinder);

        // Stop and start again, exactly as the firmware-flash resume does. Awaited rather than faked,
        // because the stop is what retires the finder whose late callback this test is about.
        await StopSerialDiscoveryAsync(viewModel.Value);
        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        Assert.NotSame(retiredFinder, GetPrivateField(viewModel.Value, "_serialFinder"));

        RaiseDiscovery(viewModel.Value, retiredFinder, "COM-GHOST");

        Assert.Empty(viewModel.Value.AvailableSerialDevices);
        Assert.True(viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// The other direction, so the guard is pinned as a filter rather than as a blanket refusal:
    /// the finder that is actually current still populates the list.
    /// </summary>
    [Fact]
    public void The_current_finders_discovery_still_reaches_the_list()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-REAL");

        var listed = Assert.Single(viewModel.Value.AvailableSerialDevices);
        Assert.Equal("COM-REAL", listed.Port?.PortName);
        Assert.False(viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// A sweep runs every couple of seconds and reports the same port each time, so the list is
    /// only stable because the second report is matched to the device the first one added and
    /// refreshes it in place.
    /// </summary>
    /// <remarks>
    /// This is the lookup's only caller, and the lookup is what the tile's identity hangs on: a
    /// miss appends a second row for a port that is already listed. Pinned here because the
    /// lookup matches on the device's own <c>PortName</c> projection rather than on the
    /// <c>SerialPort</c> the device holds — the same substitution the tile's binding made.
    /// </remarks>
    [Fact]
    public void The_same_port_rediscovered_refreshes_its_row_instead_of_adding_another()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-REPEAT");
        var first = Assert.Single(viewModel.Value.AvailableSerialDevices);

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-REPEAT");

        var still = Assert.Single(viewModel.Value.AvailableSerialDevices);
        Assert.Same(first, still);
        Assert.Equal("COM-REPEAT", still.PortName);
    }

    /// <summary>
    /// A row is titled with the label the device keeps after it connects ("Nyquist 1 E898"), not
    /// the part number ("Nq1"), once discovery has given a type and a serial (issue #816). The port
    /// stays the grey line under it. The first report has no recognized type, so it also pins that a
    /// later report refreshes the title of the row it already added.
    /// </summary>
    [Fact]
    public void A_discovered_board_is_titled_by_its_label_once_its_type_is_known()
    {
        using var viewModel = CreateViewModel();
        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, Nq1OnPort("COM-NQ1", Daqifi.Core.Device.DeviceType.Unknown));
        var row = Assert.Single(viewModel.Value.AvailableSerialDevices);
        Assert.Equal("Nq1", row.DiscoveryLabel);

        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        RaiseDiscovery(viewModel.Value, currentFinder, Nq1OnPort("COM-NQ1", Daqifi.Core.Device.DeviceType.Nyquist1));

        Assert.Same(row, Assert.Single(viewModel.Value.AvailableSerialDevices));
        Assert.Equal("Nyquist 1 E898", row.DiscoveryLabel);
        Assert.Contains(nameof(SerialStreamingDevice.DiscoveryLabel), raised);
        Assert.Equal("COM-NQ1", row.PortName);
    }

    /// <summary>
    /// daqifi-core#1092: a USB row shows the friendly name the discovery result gives, as the mobile
    /// card does, and a later report refreshes it (a rename, then a cleared name).
    /// </summary>
    [Fact]
    public void A_discovered_board_is_titled_by_its_friendly_name_and_a_refresh_updates_it()
    {
        using var viewModel = CreateViewModel();
        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, Nq1OnPort("COM-NAMED", Daqifi.Core.Device.DeviceType.Nyquist1, "Bench Nq1"));
        var row = Assert.Single(viewModel.Value.AvailableSerialDevices);
        Assert.Equal("Bench Nq1", row.DiscoveryLabel);

        RaiseDiscovery(viewModel.Value, currentFinder, Nq1OnPort("COM-NAMED", Daqifi.Core.Device.DeviceType.Nyquist1, "Kiln"));
        Assert.Equal("Kiln", row.DiscoveryLabel);

        RaiseDiscovery(viewModel.Value, currentFinder, Nq1OnPort("COM-NAMED", Daqifi.Core.Device.DeviceType.Nyquist1));
        Assert.Same(row, Assert.Single(viewModel.Value.AvailableSerialDevices));
        Assert.Equal("Nyquist 1 E898", row.DiscoveryLabel);
    }

    /// <summary>What the serial finder reports for the bench Nq1 (serial display form ends E898).</summary>
    private static DeviceInfo Nq1OnPort(string portName, Daqifi.Core.Device.DeviceType type, string? friendlyName = null) => new()
    {
        Name = "Nq1",
        SerialNumber = "9090539562006014104",
        FirmwareVersion = "3.9.1",
        PortName = portName,
        Type = type,
        ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Serial,
        FriendlyName = friendlyName,
    };

    /// <summary>
    /// A board that stops answering leaves the list. New behaviour: the hand-rolled loop never
    /// removed anything, so a board unplugged with the dialog open kept its tile until the dialog was
    /// closed and reopened, and pressing Connect on it failed against a port that was no longer there.
    /// </summary>
    /// <remarks>
    /// This is why the scan's live set is keyed by port name rather than by Core's default (serial
    /// number first). Core refreshes a tracked device's metadata silently, raising no event, so with
    /// the default key a board that moved to another port would keep its old row and the row would go
    /// on advertising a port that no longer exists. Keying on the port makes that a loss and a fresh
    /// discovery — which is what the tile has to show.
    /// </remarks>
    [Fact]
    public void A_device_that_stops_answering_loses_its_row()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-GONE");
        RaiseDiscovery(viewModel.Value, currentFinder, "COM-STAYS");
        Assert.Equal(2, viewModel.Value.AvailableSerialDevices.Count);

        RaiseLoss(viewModel.Value, currentFinder, "COM-GONE");

        Assert.Equal("COM-STAYS", Assert.Single(viewModel.Value.AvailableSerialDevices).PortName);
        Assert.False(
            viewModel.Value.IsSerialDiscoveryScanning,
            "One device went away, not both, so the 'Scanning…' overlay must stay away.");
    }

    /// <summary>
    /// Losing the last device puts the tab back to "Scanning for USB devices…", because that is again
    /// a true description of what the dialog is doing.
    /// </summary>
    [Fact]
    public void Losing_the_last_device_restores_the_scanning_overlay()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-ONLY");
        Assert.False(viewModel.Value.IsSerialDiscoveryScanning);

        RaiseLoss(viewModel.Value, currentFinder, "COM-ONLY");

        Assert.Empty(viewModel.Value.AvailableSerialDevices);
        Assert.True(viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// The loss path carries the same retired-scan guard as the discovery path, and for the same
    /// reason: a retired scan's late callback must not reach into the current session's list, where it
    /// would delete a row the current scan had just legitimately added for that port.
    /// </summary>
    [Fact]
    public async Task A_retired_scans_late_loss_cannot_delete_a_current_row()
    {
        using var viewModel = CreateViewModel();

        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var retiredFinder = GetPrivateField(viewModel.Value, "_serialFinder");

        await StopSerialDiscoveryAsync(viewModel.Value);
        InvokePrivate(viewModel.Value, "StartSerialDiscovery");
        var currentFinder = GetPrivateField(viewModel.Value, "_serialFinder");
        Assert.NotSame(retiredFinder, currentFinder);

        RaiseDiscovery(viewModel.Value, currentFinder, "COM-KEEP");
        RaiseLoss(viewModel.Value, retiredFinder, "COM-KEEP");

        Assert.Equal("COM-KEEP", Assert.Single(viewModel.Value.AvailableSerialDevices).PortName);
    }

    #region Harness
    /// <summary>
    /// Raises <c>DeviceLost</c> at the view model the way the scan does, with
    /// <paramref name="finder"/> as the sender.
    /// </summary>
    private static void RaiseLoss(
        ConnectionDialogViewModel viewModel,
        object? finder,
        string portName)
    {
        var handler = typeof(ConnectionDialogViewModel).GetMethod(
            "HandleCoreSerialDeviceLost", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handler);

        var deviceInfo = new DeviceInfo
        {
            Name = portName,
            SerialNumber = "SN-" + portName,
            PortName = portName,
            ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Serial,
        };

        handler.Invoke(viewModel, [finder, new DeviceLostEventArgs(deviceInfo)]);
    }

    /// <summary>
    /// Raises <c>DeviceDiscovered</c> at the view model the way a finder does, with
    /// <paramref name="finder"/> as the sender.
    /// </summary>
    private static void RaiseDiscovery(
        ConnectionDialogViewModel viewModel,
        object? finder,
        string portName) =>
        RaiseDiscovery(viewModel, finder, new DeviceInfo
        {
            Name = portName,
            SerialNumber = "SN-" + portName,
            FirmwareVersion = "1.0.1.24",
            PortName = portName,
            ConnectionType = Daqifi.Core.Device.Discovery.ConnectionType.Serial
        });

    private static void RaiseDiscovery(ConnectionDialogViewModel viewModel, object? finder, DeviceInfo deviceInfo)
    {
        var handler = typeof(ConnectionDialogViewModel).GetMethod(
            "HandleCoreSerialDeviceDiscovered", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handler);

        handler.Invoke(viewModel, [finder, new DeviceDiscoveredEventArgs(deviceInfo)]);
    }

    private static SerialStreamingDevice SeedDiscoveredDevice(
        ConnectionDialogViewModel viewModel,
        string portName)
    {
        var device = new SerialStreamingDevice(portName);
        viewModel.AvailableSerialDevices.Add(device);
        return device;
    }

    /// <summary>
    /// A view model with no bootloader watcher, its UI marshal replaced by a direct call (outside a
    /// running Avalonia app <c>Dispatcher.UIThread</c> is never pumped) and its serial finder
    /// replaced by one that never touches a port.
    /// </summary>
    private static ClosingViewModel CreateViewModel()
    {
        var viewModel = new ConnectionDialogViewModel(null!, null);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => action()));
        SetPrivateField(
            viewModel,
            "_createSerialFinder",
            (Func<SerialDeviceFinder>)(() => new SilentSerialDeviceFinder()));
        return new ClosingViewModel(viewModel);
    }

    /// <summary>
    /// Closes the view model at the end of a test, which cancels the discovery loop these tests
    /// start. Without it the loop would keep waking every two seconds for the rest of the run.
    /// </summary>
    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    /// <summary>
    /// A finder that reports nothing and opens nothing. The real one <c>SerialPort.Open</c>s every
    /// DAQiFi VID/PID port on the machine as soon as discovery starts, which a unit test must never
    /// do — a developer's attached board, or one another process on the CI/loop machine is
    /// mid-connect on, is not this test's to probe.
    /// </summary>
    private sealed class SilentSerialDeviceFinder : SerialDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }

    /// <summary>Awaits the dialog's own serial stop, so the finder is really retired.</summary>
    private static async Task StopSerialDiscoveryAsync(ConnectionDialogViewModel viewModel)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(
            "StopSerialDiscoveryAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await Assert.IsAssignableFrom<Task>(method.Invoke(viewModel, null));
    }

    private static void InvokePrivate(ConnectionDialogViewModel viewModel, string methodName)
    {
        var method = typeof(ConnectionDialogViewModel).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, null);
    }

    private static object? GetPrivateField(ConnectionDialogViewModel viewModel, string fieldName)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(viewModel);
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }
    #endregion
}
