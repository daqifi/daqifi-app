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

    /// <summary>Every pane this test opened, disposed on teardown so it ignores later tests' devices (#833).</summary>
    private readonly List<DeviceLogsViewModel> _panes = [];

    public void Dispose()
    {
        foreach (var pane in _panes)
        {
            pane.Dispose();
        }

        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    // #1077: the desktop shell creates this pane at startup, even if the user only records.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connecting_with_the_pane_hidden_sends_no_listing_until_the_first_visit(bool connectedFirst)
    {
        var device = new RecordingStreamingDevice("AAAA0001") { SdCardFiles = [Old] };
        if (connectedFirst) { Register(device); }
        var vm = OpenPane(visible: false);
        if (!connectedFirst) { Register(device); }

        Assert.Same(device, vm.SelectedDevice);
        Assert.Null(vm.InitialRefreshTask);
        Assert.Null(vm.StaleRefreshTask);
        Assert.False(vm.IsBusy);
        Assert.Equal(0, device.SdCardListings);

        vm.SetViewVisible(true);
        await vm.InitialRefreshTask!;
        Assert.Same(Old, Assert.Single(vm.DeviceFiles));
        Assert.Equal(1, device.SdCardListings);
    }

    [Fact]
    public async Task Opening_during_capture_defers_the_first_listing_until_the_stream_stops()
    {
        var device = new DroppableTestDevice("DDDD0004", ConnectionType.Usb) { PretendConnectSucceeds = true };
        device.Connect();
        Register(device);
        var vm = OpenPane(visible: false);

        device.IsStreaming = true;
        vm.SetViewVisible(true);
        Assert.True(vm.HasSdCardBusy);
        Assert.Null(vm.InitialRefreshTask);
        Assert.Null(vm.StaleRefreshTask);
        device.IsStreaming = false;
        vm.NotifyStreamingStopped();
        await vm.StaleRefreshTask!;
    }

    [Fact]
    public async Task A_hidden_selection_change_clears_the_old_card_and_waits_to_list_the_new_one()
    {
        var (vm, _) = await PaneOnDevice();
        var next = new RecordingStreamingDevice("BBBB0002") { SdCardFiles = [New] };
        vm.SetViewVisible(false);
        Register(next);
        vm.SelectedDevice = next;

        Assert.Empty(vm.DeviceFiles);
        Assert.Null(vm.InitialRefreshTask);
        Assert.Equal(0, next.SdCardListings);
        vm.SetViewVisible(true);
        await vm.InitialRefreshTask!;
        Assert.Same(New, Assert.Single(vm.DeviceFiles));
        Assert.Equal(1, next.SdCardListings);
    }

    [Fact]
    public async Task Refresh_cannot_start_a_second_listing_while_the_pane_is_busy()
    {
        var (vm, device) = await PaneOnDevice();
        var changes = 0;
        vm.RefreshFilesCommand.CanExecuteChanged += (_, _) => changes++;
        vm.BeginBusy();
        Assert.False(vm.RefreshFilesCommand.CanExecute(null));
        Assert.True(changes > 0);

        // AsyncRelayCommand.ExecuteAsync itself need not check CanExecute.
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.Equal(1, device.SdCardListings);
        Assert.Same(Old, Assert.Single(vm.DeviceFiles));

        changes = 0;
        vm.EndBusy();
        Assert.True(changes > 0);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.Equal(2, device.SdCardListings);
        Assert.Same(Old, Assert.Single(vm.DeviceFiles));
    }

    #region A stopped SD session refreshes the list
    /// <summary>The issue's repro with the list on screen: logging stops, the new file appears.</summary>
    [Fact]
    public async Task Stopping_an_SD_session_while_the_list_is_visible_lists_the_card_again()
    {
        var (vm, device) = await PaneOnDevice();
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
        var before = device.SdCardListings;

        device.StartSdCardLogging();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>
    /// #1307: during a recording to the card no row can be imported, so the busy page replaces the
    /// list at once, with no click on IMPORT. The stop brings the list back.
    /// </summary>
    [Fact]
    public async Task A_recording_to_the_card_shows_the_busy_page_until_it_stops()
    {
        var (vm, device) = await PaneOnDevice();
        var refreshChanges = 0;
        vm.RefreshFilesCommand.CanExecuteChanged += (_, _) => refreshChanges++;

        device.StartSdCardLogging();

        Assert.True(vm.HasSdCardBusy);
        Assert.False(vm.HasFiles);
        Assert.Contains("logging", vm.SdCardErrorGuidance, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.RefreshFilesCommand.CanExecute(null));
        Assert.True(refreshChanges > 0);

        device.StopSdCardLogging();
        await vm.StaleRefreshTask!;

        Assert.False(vm.HasSdCardBusy);
        Assert.True(vm.HasFiles);
        Assert.True(vm.RefreshFilesCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_recording_that_started_while_the_list_was_hidden_shows_the_busy_page_on_the_next_visit()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(false);
        device.StartSdCardLogging();
        var before = device.SdCardListings;

        vm.SetViewVisible(true);

        Assert.True(vm.HasSdCardBusy);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>
    /// Over WiFi the app does not list the card on its own (#815). The busy page shows there too,
    /// not the prompt to refresh, and the prompt comes back at the stop.
    /// </summary>
    [Fact]
    public void Over_WiFi_the_busy_page_replaces_the_refresh_prompt()
    {
        var device = new RecordingStreamingDevice("AAAA0001", ConnectionType.Wifi)
        {
            AnnouncesSdCardLogging = true, SupportsSdOverWifi = true,
        };
        Register(device);
        var vm = OpenPane();
        Assert.True(vm.HasWifiRefreshPrompt);

        device.StartSdCardLogging();
        Assert.True(vm.HasSdCardBusy);
        Assert.False(vm.HasWifiRefreshPrompt);

        device.StopSdCardLogging();
        Assert.False(vm.HasSdCardBusy);
        Assert.True(vm.HasWifiRefreshPrompt);
        Assert.Equal(0, device.SdCardListings);
    }

    /// <summary>The issue's repro as reported: the tab is opened only after logging stopped.</summary>
    [Fact]
    public async Task A_list_that_went_stale_while_hidden_is_listed_when_it_becomes_visible()
    {
        var (vm, device) = await PaneOnDevice();
        vm.SetViewVisible(false);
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

        vm.SetViewVisible(false);
        vm.SetViewVisible(true);
        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>One stale mark buys one listing: hiding and showing the list again sends no more.</summary>
    [Fact]
    public async Task A_listing_clears_the_stale_mark()
    {
        var (vm, device) = await PaneOnDevice();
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
    /// </summary>
    /// <remarks>
    /// The review case on PR #789: the list went stale (here, a mode change), then the app started
    /// streaming, so the listing waited. A stream stopping changes neither <c>Mode</c> nor
    /// <c>IsLoggingToSdCard</c>, so the device says nothing. The app's own stop is the signal, and
    /// the waiting listing goes out then — without any device event.
    /// </remarks>
    [Fact]
    public async Task A_listing_that_waited_for_the_apps_stream_goes_out_when_the_stream_stops()
    {
        var device = new DroppableTestDevice("DDDD0004", ConnectionType.Usb) { PretendConnectSucceeds = true };
        device.Connect();
        Register(device);
        var vm = OpenPane();
        Assert.Same(device, vm.SelectedDevice);
        await vm.InitialRefreshTask!;

        device.IsStreaming = true;
        device.Announce(nameof(IStreamingDevice.Mode));
        Assert.Null(vm.StaleRefreshTask);

        device.IsStreaming = false;   // the app stopped its stream; the device announces nothing
        vm.NotifyStreamingStopped();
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

        other.StartSdCardLogging();
        other.StopSdCardLogging();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(0, other.SdCardListings);
    }
    #endregion

    #region The app's own stream stopping reloads a "device busy" list
    /// <summary>
    /// The device refused the listing because the app was streaming, so the pane shows the "device
    /// busy" panel. The device announces no change when the stream stops; the app does, and the
    /// list is then listed again with no REFRESH click.
    /// </summary>
    [Fact]
    public async Task A_list_refused_while_streaming_is_listed_again_when_the_app_stops_streaming()
    {
        var device = new RecordingStreamingDevice("AAAA0001")
        {
            SdCardFiles = [Old, New],
            SdListingRefusal = new SdOperationBlockedException(SdOperationBlockedReason.Streaming),
        };
        Register(device);
        var vm = OpenPane();
        await vm.InitialRefreshTask!;
        Assert.Equal(SdCardState.Busy, vm.SdCardState);
        var before = device.SdCardListings;

        device.SdListingRefusal = null;   // the stream stopped
        vm.NotifyStreamingStopped();
        await vm.StaleRefreshTask!;

        Assert.Equal(before + 1, device.SdCardListings);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.Same(New, vm.DeviceFiles[0]);
    }

    /// <summary>A list the device did serve is current; a stream stopping does not list it again.</summary>
    [Fact]
    public async Task A_stream_stopping_does_not_relist_a_list_that_loaded()
    {
        var (vm, device) = await PaneOnDevice();
        var before = device.SdCardListings;

        vm.NotifyStreamingStopped();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
    }

    /// <summary>
    /// The production half of the wiring: each head tells the pane when its own stream stops. Read
    /// off the source, because this project constructs neither the desktop shell nor the Storage
    /// pane. <c>MobileShellRecordTests</c> pins that the mobile shell raises the event.
    /// </summary>
    [Fact]
    public void Both_heads_tell_the_pane_when_their_stream_stops()
    {
        var run = BindingFacts.CodeOnly(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/ViewModels/LoggingRun.cs"));
        var desktop = BindingFacts.CodeOnly(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/ViewModels/DaqifiViewModel.LoggingRun.cs"));
        var storage = BindingFacts.CodeOnly(BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/StorageMobileView.axaml.cs"));

        Assert.Contains("host.NotifyStreamingStopped();", run, StringComparison.Ordinal);
        Assert.Contains("DeviceLogsViewModel?.NotifyStreamingStopped();", desktop, StringComparison.Ordinal);
        Assert.Contains("MobileShellViewModel.StreamingStopped += OnStreamingStopped;", storage, StringComparison.Ordinal);
        Assert.Contains("MobileShellViewModel.StreamingStopped -= OnStreamingStopped;", storage, StringComparison.Ordinal);
        Assert.Contains("vm.NotifyStreamingStopped();", storage, StringComparison.Ordinal);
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

    private DeviceLogsViewModel OpenPane(bool visible = true)
    {
        // Run marshalled work inline on the calling thread.
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null);
        _panes.Add(vm);
        vm.SetViewVisible(visible);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    private static SdCardFile File(string name, DateTime created) =>
        new() { FileName = name, CreatedDate = created };
    #endregion
}
