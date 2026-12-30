using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #815: the Device Logs pane listed the SD card at every WiFi connect, with no user action.
/// Each listing sends <c>SD:ENAble</c>, and <c>SD:ENAble</c> while a WiFi reply is stalled is a
/// known trigger for the board's WiFi going mute (daqifi-core#977, daqifi-nyquist-firmware#881).
///
/// <para>
/// Over WiFi the card is now listed only when the user asks, and the pane shows a refresh prompt
/// until then. Over USB nothing changes: <see cref="DeviceLogsStaleListTests"/> and
/// <see cref="DeviceLogsSelectionTests"/> pin the automatic USB listings.
/// </para>
///
/// <para>
/// Both heads use this view model. The mobile Storage pane builds its own
/// <see cref="DeviceLogsViewModel"/>, so the gate below covers the phone too.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsWifiListingTests : IDisposable
{
    private static readonly SdCardFile Log = new() { FileName = "log_20261205_101500.bin" };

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

    #region No listing without a user action
    /// <summary>The issue's repro: connect over WiFi, and the pane sends no SD command.</summary>
    [Fact]
    public void Connecting_a_WiFi_device_sends_no_listing_and_asks_for_a_refresh()
    {
        var device = Wifi();
        var vm = OpenPane();

        Assert.Same(device, vm.SelectedDevice);
        Assert.Null(vm.InitialRefreshTask);
        Assert.Equal(0, device.SdCardListings);
        Assert.True(vm.CanAccessSdCard);
        Assert.True(vm.HasWifiRefreshPrompt);
        Assert.False(vm.HasSdCardError);
        Assert.Empty(vm.DeviceFiles);

        // While an operation runs, the busy overlay says what happens, not the prompt.
        vm.BeginBusy();
        Assert.False(vm.HasWifiRefreshPrompt);
        vm.EndBusy();
        Assert.True(vm.HasWifiRefreshPrompt);
    }

    /// <summary>The control: the same connect over USB still lists the card on its own.</summary>
    [Fact]
    public async Task Connecting_a_USB_device_still_lists_the_card()
    {
        var device = new RecordingStreamingDevice("AAAA0001", ConnectionType.Usb) { SdCardFiles = [Log] };
        Register(device);
        var vm = OpenPane();

        Assert.NotNull(vm.InitialRefreshTask);
        await vm.InitialRefreshTask!;

        // At least one, not exactly one: a pane another test class left on the process-wide
        // ConnectionManager lists a USB device too. Over WiFi none of them may, which is what makes
        // the zero in the WiFi test above a statement about every pane in the process.
        Assert.True(device.SdCardListings >= 1);
        Assert.Same(Log, Assert.Single(vm.DeviceFiles));

        // The prompt is for WiFi only: a USB card in the not-yet-read state does not ask for it.
        vm.SdCardState = SdCardState.Unknown;
        Assert.False(vm.HasWifiRefreshPrompt);
    }

    /// <summary>REFRESH still lists the card over WiFi, and the prompt goes away.</summary>
    [Fact]
    public async Task Refresh_lists_the_card_over_WiFi()
    {
        var device = Wifi();
        var vm = OpenPane();

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal(1, device.SdCardListings);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.Same(Log, Assert.Single(vm.DeviceFiles));
        Assert.False(vm.HasWifiRefreshPrompt);
    }

    /// <summary>
    /// The stale trigger (#780) does not list over WiFi either. A session stopping makes the list
    /// out of date, so the pane drops it and asks for a refresh instead of showing old files.
    /// </summary>
    [Fact]
    public async Task A_stale_list_over_WiFi_is_dropped_and_not_listed_again()
    {
        var device = Wifi();
        var vm = OpenPane();
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        vm.SetViewVisible(true);
        var before = device.SdCardListings;

        device.StartSdCardLogging();
        device.StopSdCardLogging();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
        Assert.Empty(vm.DeviceFiles);
        Assert.True(vm.HasWifiRefreshPrompt);
    }

    /// <summary>
    /// The other stale trigger: a listing the device refused while the app streamed. Over USB the
    /// stream stopping lists the card again; over WiFi the pane asks for a refresh.
    /// </summary>
    [Fact]
    public async Task A_stream_stopping_does_not_list_over_WiFi()
    {
        var device = Wifi();
        device.SdListingRefusal = new SdOperationBlockedException(SdOperationBlockedReason.Streaming);
        var vm = OpenPane();
        await vm.RefreshFilesCommand.ExecuteAsync(null);
        Assert.Equal(SdCardState.Busy, vm.SdCardState);
        vm.SetViewVisible(true);
        device.SdListingRefusal = null;
        var before = device.SdCardListings;

        vm.NotifyStreamingStopped();

        Assert.Null(vm.StaleRefreshTask);
        Assert.Equal(before, device.SdCardListings);
        Assert.True(vm.HasWifiRefreshPrompt);
    }
    #endregion

    #region The status line agrees with the SD state
    /// <summary>A card with a damaged entry: its files show, with a notice, and not as an error.</summary>
    [Fact]
    public async Task A_partial_list_shows_its_files_and_a_notice()
    {
        var device = Wifi();
        device.IsSdCardListPartial = true;
        var vm = OpenPane();

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasFiles);   // the rows, and IMPORT ALL
        Assert.True(vm.HasPartialListing);
        Assert.False(vm.HasSdCardError);
        Assert.Equal(" · SD card list incomplete · 1 file", vm.SdCardStatusLine);

        // Another card, or the same one after a format.
        device.IsSdCardListPartial = false;
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.False(vm.HasPartialListing);
        Assert.Equal(" · SD card OK · 1 file", vm.SdCardStatusLine);
    }

    /// <summary>
    /// #815's screen was "WiFi Connected - SD Card Access Available" beside an SD card error. #1119:
    /// the connection half names only the connection, in every SD state, and the status line says
    /// "SD card error" without the detail, which the error panel shows once.
    /// </summary>
    [Fact]
    public async Task The_status_line_says_each_fact_once_beside_an_error()
    {
        var device = Wifi();
        var vm = OpenPane();
        Assert.Equal("WiFi connected", vm.ConnectionTypeMessage);
        device.SdListingRefusal = new SdCardListIncompleteException([]);

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasSdCardError);
        Assert.Equal("WiFi connected", vm.ConnectionTypeMessage);
        Assert.Equal(" · SD card error", vm.SdCardStatusLine);
        Assert.NotEqual(string.Empty, vm.SdCardErrorMessage);   // the panel's detail line
        Assert.False(vm.HasFiles);   // IMPORT ALL binds this, so it is disabled
    }

    /// <summary>
    /// #1119: with a good card the line read "USB Connected - SD Card Access Available · SD card OK ·
    /// 0 files": the card is usable, said twice, with two separators and two cases. It is one fact
    /// per segment now.
    /// </summary>
    [Fact]
    public async Task The_status_line_says_each_fact_once_beside_a_good_card()
    {
        Wifi();
        var vm = OpenPane();

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal("WiFi connected · SD card OK · 1 file", vm.ConnectionTypeMessage + vm.SdCardStatusLine);
    }

    /// <summary>
    /// #1119: the DEVICE BUSY panel's button names what the user stops, the same reason as the
    /// guidance above it.
    /// </summary>
    [Theory]
    [InlineData(SdOperationBlockedReason.Streaming, "STOP STREAMING")]
    [InlineData(SdOperationBlockedReason.SdCardLogging, "STOP LOGGING")]
    public async Task The_busy_panel_button_names_what_to_stop(SdOperationBlockedReason reason, string label)
    {
        var device = Wifi();
        var vm = OpenPane();
        device.SdListingRefusal = new SdOperationBlockedException(reason);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasSdCardBusy);
        Assert.Equal(label, vm.BusyStopLabel);
        Assert.Contains(nameof(DeviceLogsViewModel.BusyStopLabel), raised);
    }

    /// <summary>
    /// #850, the same screen on the phone, which puts the status on its own line. It showed
    /// "· SD card error: …" under "WiFi Connected", with the same error again in the red card. The
    /// phone's caption is empty while the card shows; the desktop's inline line is unchanged.
    /// </summary>
    [Fact]
    public async Task The_phone_status_caption_is_empty_beside_the_error_card()
    {
        var device = Wifi();
        var vm = OpenPane();
        device.SdListingRefusal = new SdCardListIncompleteException([]);

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasSdCardError);
        Assert.Equal(string.Empty, vm.SdCardStatusCaption);
        Assert.StartsWith(" · SD card error", vm.SdCardStatusLine, StringComparison.Ordinal);

        // A later good listing brings the caption back, and the view is told.
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        device.SdListingRefusal = null;
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal("SD card OK · 1 file", vm.SdCardStatusCaption);
        Assert.Contains(nameof(DeviceLogsViewModel.SdCardStatusCaption), raised);
    }

    /// <summary>
    /// #850: the phone's caption has no leading " · ". That prefix is for the desktop, which puts
    /// the line inline after the connection message, and the FlaUI harness reads it there.
    /// </summary>
    [Fact]
    public async Task The_phone_status_caption_has_no_leading_bullet()
    {
        Wifi();
        var vm = OpenPane();

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal(" · SD card OK · 1 file", vm.SdCardStatusLine);
        Assert.Equal("SD card OK · 1 file", vm.SdCardStatusCaption);
    }

    /// <summary>
    /// #853: on the phone, each state that has its own card (error, no card, busy) shows its
    /// message once, in the card. The caption above it is empty. The desktop's inline line, which
    /// the FlaUI harness reads, still names the state.
    /// </summary>
    [Theory]
    [InlineData("error", SdCardState.Error, " · SD card error")]
    [InlineData("no card", SdCardState.NotPresent, " · No SD card installed")]
    [InlineData("busy", SdCardState.Busy, " · SD card unavailable while the device is busy")]
    public async Task The_phone_status_caption_is_empty_beside_each_state_card(
        string refusal, SdCardState state, string desktopLine)
    {
        var device = Wifi();
        var vm = OpenPane();
        device.SdListingRefusal = refusal switch
        {
            "error" => new SdCardListIncompleteException([]),
            "no card" => new SdCardNotPresentException(rawDeviceResponse: []),
            _ => new SdOperationBlockedException(SdOperationBlockedReason.Streaming),
        };

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal(state, vm.SdCardState);
        Assert.Equal(string.Empty, vm.SdCardStatusCaption);
        Assert.StartsWith(desktopLine, vm.SdCardStatusLine, StringComparison.Ordinal);
    }
    #endregion

    #region Diagnostics
    /// <summary>
    /// #853: Copy diagnostics wrote the enum name ("Wifi"). It writes the name the UI shows, because
    /// the text goes into support emails beside screenshots of the app.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "Connection Type: WiFi")]
    [InlineData(ConnectionType.Usb, "Connection Type: USB")]
    public void The_diagnostics_name_the_connection_as_the_app_writes_it(ConnectionType type, string expected)
    {
        Register(new RecordingStreamingDevice("DDDD0001", type));
        var vm = OpenPane();

        var lines = vm.DiagnosticInfo().Split(Environment.NewLine);

        Assert.Contains(expected, lines);
    }

    /// <summary>A tap on Copy diagnostics changed nothing on the phone, also when nothing was copied.</summary>
    [Fact]
    public async Task Copy_diagnostics_says_that_the_text_was_copied()
    {
        Wifi();
        var vm = OpenPane();
        string? copied = null;
        vm.CopyText = text => { copied = text; return Task.FromResult(true); };
        var clock = new ManualClock();
        vm.BusyClock = clock;

        await vm.CopyDiagnosticInfoCommand.ExecuteAsync(null);

        Assert.Equal(vm.DiagnosticInfo(), copied);
        Assert.True(vm.HasImportOutcome);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.Equal("Copied", vm.ImportOutcomeTitle);

        // The desktop shows no notice: its button says "Copied" for a short time.
        Assert.True(vm.DiagnosticsCopied);
        clock.FireTimers();
        await Eventually.True(() => !vm.DiagnosticsCopied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_diagnostics_that_fails_says_what_to_do_next(bool throws)
    {
        Wifi();
        var vm = OpenPane();
        vm.CopyText = _ => throws ? throw new InvalidOperationException("no clipboard") : Task.FromResult(false);

        await vm.CopyDiagnosticInfoCommand.ExecuteAsync(null);

        Assert.False(vm.DiagnosticsCopied);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.StartsWith("The diagnostics were not copied. Try again", vm.ImportOutcomeMessage, StringComparison.Ordinal);
    }
    #endregion

    #region Helpers
    private RecordingStreamingDevice Wifi()
    {
        var device = new RecordingStreamingDevice("WWWW0001", ConnectionType.Wifi)
        {
            // A firmware without the WiFi SD defect: DeviceLogsWifiFirmwareGateTests covers the others (#857).
            DeviceVersion = DeviceLogsWifiFirmwareGateTests.FixedFirmware,
            SupportsSdOverWifi = true,
            AnnouncesSdCardLogging = true,
            SdCardFiles = [Log],
        };
        Register(device);
        return device;
    }

    private DeviceLogsViewModel OpenPane()
    {
        // Run marshalled work inline on the calling thread.
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null);
        _panes.Add(vm);
        vm.SetViewVisible(true);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }
    #endregion
}
