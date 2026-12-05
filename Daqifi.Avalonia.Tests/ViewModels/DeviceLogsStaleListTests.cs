using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #780: after a Log to Device session, Logged Data → DEVICE LOGS still showed the list from
/// before the session until the user clicked REFRESH, and then the new file was the last row of 42,
/// because the list kept the device's own order.
///
/// <para>
/// The fix has two halves, and these tests pin both. An SD session starting or stopping (or the mode
/// changing) marks the list stale, and a stale list is listed again as soon as a view shows it and
/// the device is idle. And every listing is ordered newest first, with undated files last.
/// </para>
///
/// <para>
/// The views report visibility through <c>DeviceLogsVisibility</c>, which calls
/// <see cref="DeviceLogsViewModel.SetViewVisible"/>; this project builds no Avalonia controls, so
/// the tests call it directly.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsStaleListTests : IDisposable
{
    private static readonly SdCardFile Old = File("log_20260101_090000.bin", new DateTime(2026, 1, 1, 9, 0, 0));
    private static readonly SdCardFile New = File("log_20261205_101500.bin", new DateTime(2026, 12, 5, 10, 15, 0));

    private readonly List<IStreamingDevice> _registered = [];

    /// <summary>Set on teardown, so a view-model from this test ignores later tests' devices.</summary>
    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    #region A stopped SD session refreshes the list
    /// <summary>The issue's repro with the list on screen: logging stops, the new file appears.</summary>
    [Fact]
    public async Task Stopping_an_SD_session_while_the_list_is_visible_lists_the_card_again()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);
        device.StartSdCardLogging();
        var before = device.SdCardListings;

        device.SdCardFiles = [Old, New];
        device.StopSdCardLogging();
        await vm.StaleRefreshTask!;

        Assert.Equal(before + 1, device.SdCardListings);
        Assert.Same(New, vm.DeviceFiles[0]);
    }

    /// <summary>
    /// The SD card and the stream share the device's SPI bus: nothing may list the card while a
    /// session writes to it, even with the list on screen.
    /// </summary>
    [Fact]
    public async Task Starting_an_SD_session_sends_no_listing()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);
        var before = device.SdCardListings;

        device.StartSdCardLogging();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>The issue's repro as reported: the tab is opened only after logging stopped.</summary>
    [Fact]
    public async Task A_list_that_went_stale_while_hidden_is_listed_when_it_becomes_visible()
    {
        var (vm, device) = await PaneOnDevice();
        device.StartSdCardLogging();
        device.SdCardFiles = [Old, New];
        device.StopSdCardLogging();
        var before = device.SdCardListings;

        Assert.Null(vm.StaleRefreshTask);   // hidden: nothing is listed yet

        vm.SetViewVisible(true);
        await vm.StaleRefreshTask!;

        Assert.Equal(before + 1, device.SdCardListings);
        Assert.Same(New, vm.DeviceFiles[0]);
    }

    /// <summary>A list that is current is not listed again only because the user looks at it.</summary>
    [Fact]
    public async Task Showing_a_current_list_sends_no_listing()
    {
        var (vm, device) = await PaneOnDevice();
        var before = device.SdCardListings;

        vm.SetViewVisible(true);

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>One stale mark buys one listing: hiding and showing the list again sends no more.</summary>
    [Fact]
    public async Task A_listing_clears_the_stale_mark()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);
        device.StartSdCardLogging();
        device.StopSdCardLogging();
        await vm.StaleRefreshTask!;
        var refresh = vm.StaleRefreshTask;
        var before = device.SdCardListings;

        vm.SetViewVisible(false);
        vm.SetViewVisible(true);

        Assert.Same(refresh, vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>The issue's other trigger: the logging mode changes away from Log to Device.</summary>
    [Fact]
    public async Task A_mode_change_marks_the_list_stale()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);
        var before = device.SdCardListings;

        device.Announce(nameof(IStreamingDevice.Mode));
        await vm.StaleRefreshTask!;

        Assert.Equal(before + 1, device.SdCardListings);
    }

    /// <summary>Only SD activity marks the list stale, not any change the device announces.</summary>
    [Fact]
    public async Task An_unrelated_device_change_does_not_mark_the_list_stale()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);

        device.Announce(nameof(IStreamingDevice.StreamingFrequency));

        Assert.Null(vm.StaleRefreshTask);
    }

    /// <summary>
    /// An import is a transfer on the same card. A list that goes stale during one waits for it to
    /// end and is then listed.
    /// </summary>
    [Fact]
    public async Task A_list_that_goes_stale_during_another_operation_is_listed_when_it_ends()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(true);
        vm.BeginBusy();   // an import runs
        device.StartSdCardLogging();
        device.StopSdCardLogging();
        var before = device.SdCardListings;

        Assert.Null(vm.StaleRefreshTask);

        vm.EndBusy();
        await vm.StaleRefreshTask!;

        Assert.Equal(before + 1, device.SdCardListings);
    }

    /// <summary>
    /// A device that streams to the app must not be sent a listing either. <c>IsStreaming</c> is
    /// not on <see cref="IStreamingDevice"/>, so this needs a real <see cref="AbstractStreamingDevice"/>.
    /// The second half is the control: the same event on the same device, idle, does refresh.
    /// </summary>
    [Fact]
    public async Task A_streaming_device_is_not_sent_a_listing_until_it_is_idle()
    {
        var device = new DroppableTestDevice("DDDD0004", ConnectionType.Usb) { PretendConnectSucceeds = true };
        device.Connect();
        Register(device);
        var vm = OpenPane();
        Assert.Same(device, vm.SelectedDevice);
        await vm.InitialRefreshTask!;
        vm.SetViewVisible(true);

        device.IsStreaming = true;
        device.Announce(nameof(IStreamingDevice.Mode));
        Assert.Null(vm.StaleRefreshTask);

        device.IsStreaming = false;
        device.Announce(nameof(IStreamingDevice.Mode));
        Assert.NotNull(vm.StaleRefreshTask);
        await vm.StaleRefreshTask!;
    }

    /// <summary>A session on a device the pane does not show leaves this list alone.</summary>
    [Fact]
    public async Task An_SD_session_on_a_device_that_is_not_selected_sends_no_listing()
    {
        var (vm, selected) = await PaneOnDevice();
        var other = new RecordingStreamingDevice("BBBB0002") { AnnouncesSdCardLogging = true };
        Register(other);
        Assert.Same(selected, vm.SelectedDevice);
        vm.SetViewVisible(true);

        other.StartSdCardLogging();
        other.StopSdCardLogging();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(0, other.SdCardListings);
    }
    #endregion

    #region The list is newest first
    /// <summary>
    /// The device's order puts the newest file wherever the card's directory has it — on the bench
    /// board, the last of 42. The list puts it first, undated files last, ties in device order.
    /// </summary>
    [Fact]
    public async Task The_list_is_newest_first_with_undated_files_last()
    {
        var undated = File("TEST.BIN", DateTime.MinValue);
        var tieFirst = File("log_20260601_120000.bin", new DateTime(2026, 6, 1, 12, 0, 0));
        var tieSecond = File("log_20260601_120000.json", new DateTime(2026, 6, 1, 12, 0, 0));
        var device = new RecordingStreamingDevice("AAAA0001")
        {
            SdCardFiles = [undated, Old, tieFirst, New, tieSecond],
        };
        Register(device);

        var vm = OpenPane();
        await vm.InitialRefreshTask!;

        Assert.Equal(new[] { New, tieFirst, tieSecond, Old, undated }, vm.DeviceFiles);
    }
    #endregion

    #region Helpers
    private async Task<(DeviceLogsViewModel Vm, RecordingStreamingDevice Device)> PaneOnDevice()
    {
        var device = new RecordingStreamingDevice("AAAA0001") { AnnouncesSdCardLogging = true, SdCardFiles = [Old] };
        Register(device);
        var vm = OpenPane();
        Assert.Same(device, vm.SelectedDevice);
        await vm.InitialRefreshTask!;
        return (vm, device);
    }

    private DeviceLogsViewModel OpenPane() =>
        // Run marshalled work inline on the calling thread, unless this test has finished.
        new(new RecordingAppLogger(), null, update =>
        {
            if (!_disposed)
            {
                update();
            }
        });

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    private static SdCardFile File(string name, DateTime created) =>
        new() { FileName = name, CreatedDate = created };
    #endregion
}
