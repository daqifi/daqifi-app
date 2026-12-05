using Avalonia.Controls;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using DeviceMode = Daqifi.Desktop.Device.DeviceMode;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #773: the device drawer's FREQUENCY control.
/// <list type="number">
/// <item>During logging the slider still moved, and the release opened a modal error, "Cannot
/// change sampling frequency while logging." The control is now disabled while logging, a short
/// hint says why, and no dialog opens.</item>
/// <item>The slider was linear from 1 Hz to the device maximum (22000 Hz on a Nyquist 1), about
/// 77 Hz a pixel, so 10, 100 and 1000 Hz could not be selected by drag. It now moves through stops:
/// 1, 2, 5, 10, 20, 50, 100, 200, 500, 1k, 2k, 5k, 10k Hz, then the device maximum.</item>
/// </list>
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/> because the drawer reads
/// <c>ConnectionManager.Instance</c> (a firmware update also disables the control). Logging is
/// started by a connected device that reports SD-card logging, the path the shell's
/// <see cref="DaqifiViewModel.IsLogging"/> getter reads, so no <c>LoggingManager</c> session runs.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class FrequencyControlTests : IDisposable
{
    /// <summary>The ceiling the bench Nyquist 1 advertises.</summary>
    private const int Nq1MaxHz = 22000;

    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<IDisposable> _disposables = [];

    public FrequencyControlTests()
    {
        // The shell's elapsed-time clock starts a DispatcherTimer when IsLogging turns true.
        Daqifi.Desktop.App.InitializeMobile();
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables) disposable.Dispose();
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
    }

    #region The slider stops
    [Fact]
    public void The_stops_for_a_Nyquist_1_are_the_standard_rates_then_its_maximum()
    {
        Assert.Equal(
            [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 22000],
            FrequencySliderStops.For(Nq1MaxHz));
    }

    /// <summary>A lower ceiling drops the stops above it and ends on the ceiling itself.</summary>
    [Theory]
    [InlineData(1000, new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000 })]
    [InlineData(7746, new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 7746 })]
    [InlineData(10000, new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000 })]
    [InlineData(1, new[] { 1 })]
    [InlineData(0, new[] { 1 })]
    public void The_stops_end_on_the_device_maximum(int maxHz, int[] expected)
    {
        Assert.Equal(expected, FrequencySliderStops.For(maxHz));
    }

    /// <summary>The issue's second check: slider positions map to the stop values and back.</summary>
    [Fact]
    public void Each_slider_position_maps_to_its_stop_and_back()
    {
        var stops = FrequencySliderStops.For(Nq1MaxHz);

        for (var position = 0; position < stops.Length; position++)
        {
            var rate = FrequencySliderStops.RateAt(position, stops);
            Assert.Equal(stops[position], rate);
            Assert.Equal(position, FrequencySliderStops.PositionOf(rate, stops));
        }
    }

    /// <summary>The rates the issue names are each exactly one slider position.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public void The_common_rates_are_slider_stops(int rateHz)
    {
        var stops = FrequencySliderStops.For(Nq1MaxHz);

        Assert.Equal(rateHz, FrequencySliderStops.RateAt(FrequencySliderStops.PositionOf(rateHz, stops), stops));
    }

    /// <summary>A rate between two stops shows at the nearer one on a log scale.</summary>
    [Theory]
    [InlineData(120, 100)]
    [InlineData(150, 200)]
    [InlineData(3000, 2000)]
    [InlineData(15000, 22000)]
    [InlineData(0, 1)]
    public void A_rate_between_stops_shows_at_the_nearest_stop(int rateHz, int shownAt)
    {
        var stops = FrequencySliderStops.For(Nq1MaxHz);

        Assert.Equal(shownAt, FrequencySliderStops.RateAt(FrequencySliderStops.PositionOf(rateHz, stops), stops));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(99, Nq1MaxHz)]
    public void A_position_past_either_end_is_held_to_that_end(int position, int expected)
    {
        Assert.Equal(expected, FrequencySliderStops.RateAt(position, FrequencySliderStops.For(Nq1MaxHz)));
    }
    #endregion

    #region The drawer's slider writes and reads stops
    [Fact]
    public void The_slider_has_one_position_per_stop()
    {
        var (_, pane, _) = DrawerOpen("COM-773-A");

        Assert.Equal(13, pane.FrequencySliderMaximum);
    }

    [Fact]
    public void Moving_the_slider_sets_the_stop_rate_on_the_device()
    {
        var (_, pane, device) = DrawerOpen("COM-773-B");

        pane.FrequencySliderPosition = 6;

        Assert.Equal(100, device.StreamingFrequency);
        Assert.Equal(100, pane.FrequencyHz);
        Assert.Equal(6, pane.FrequencySliderPosition);
    }

    /// <summary>
    /// The box keeps exact values. A typed 150 Hz shows the thumb at 200 Hz, and the slider writing
    /// that position back must not replace the typed rate with the stop.
    /// </summary>
    [Fact]
    public void A_typed_rate_survives_the_slider_writing_back_its_nearest_stop()
    {
        var (_, pane, device) = DrawerOpen("COM-773-C");

        pane.FrequencyHz = 150;
        pane.FrequencySliderPosition = pane.FrequencySliderPosition;

        Assert.Equal(150, device.StreamingFrequency);
        Assert.Equal(7, pane.FrequencySliderPosition);
    }

    [Fact]
    public void A_rate_change_on_the_device_moves_the_slider()
    {
        var (_, pane, device) = DrawerOpen("COM-773-D");
        var announced = Announcements(pane);

        device.StreamingFrequency = 1000;

        Assert.Contains(nameof(DevicesPaneViewModel.FrequencySliderPosition), announced);
        Assert.Equal(9, pane.FrequencySliderPosition);
    }
    #endregion

    #region The control is disabled while logging
    [Fact]
    public void The_control_is_enabled_when_no_session_runs()
    {
        var (_, pane, _) = DrawerOpen("COM-773-E");

        Assert.True(pane.CanChangeFrequency);
        Assert.False(pane.IsFrequencyLockedByLogging);
    }

    /// <summary>The issue's first check: logging makes the rate control disabled, with the hint shown.</summary>
    [Fact]
    public void Logging_disables_the_control_and_shows_the_hint()
    {
        var (shell, pane, _) = DrawerOpen("COM-773-F");
        var announced = Announcements(pane);

        StartLogging(shell);

        Assert.True(shell.IsLogging);
        Assert.False(pane.CanChangeFrequency);
        Assert.True(pane.IsFrequencyLockedByLogging);
        Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);
        Assert.Contains(nameof(DevicesPaneViewModel.IsFrequencyLockedByLogging), announced);
    }

    [Fact]
    public void The_control_is_enabled_again_when_logging_stops()
    {
        var (shell, pane, _) = DrawerOpen("COM-773-G");
        var logger = StartLogging(shell);
        var announced = Announcements(pane);

        logger.StopSdCardLogging();

        Assert.False(shell.IsLogging);
        Assert.True(pane.CanChangeFrequency);
        Assert.False(pane.IsFrequencyLockedByLogging);
        Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);
    }

    /// <summary>
    /// A write that reaches the drawer anyway (a delayed binding update queued just before logging
    /// started) does not reach the device, opens no dialog, and moves the control back.
    /// </summary>
    [Fact]
    public void A_drawer_write_during_logging_does_not_reach_the_device_and_opens_no_dialog()
    {
        var dialogs = new RecordingDialogService();
        var (shell, pane, device) = DrawerOpen("COM-773-H", dialogs);
        pane.FrequencyHz = 10;
        StartLogging(shell);
        var announced = Announcements(pane);

        pane.FrequencySliderPosition = 8;
        pane.FrequencyHz = 11374;

        Assert.Equal(10, device.StreamingFrequency);
        Assert.Empty(dialogs.Shown);
        Assert.Contains(nameof(DevicesPaneViewModel.FrequencyHz), announced);
        Assert.Contains(nameof(DevicesPaneViewModel.FrequencySliderPosition), announced);
    }

    /// <summary>
    /// The shell's guard stays as a safety net for any other caller, without the modal: it refuses
    /// the write and announces the rate so a bound control moves back.
    /// </summary>
    [Fact]
    public void The_shell_refuses_a_rate_during_logging_without_a_dialog()
    {
        var dialogs = new RecordingDialogService();
        var (shell, _, device) = DrawerOpen("COM-773-I", dialogs);
        shell.SelectedStreamingFrequency = 10;
        StartLogging(shell);
        var announced = new List<string?>();
        shell.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        shell.SelectedStreamingFrequency = 11374;

        Assert.Equal(10, device.StreamingFrequency);
        Assert.Empty(dialogs.Shown);
        Assert.Contains(nameof(DaqifiViewModel.SelectedStreamingFrequency), announced);
    }

    [Fact]
    public void The_view_disables_the_control_and_shows_the_hint_from_the_pane()
    {
        const string view = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml";

        BindingFacts.AssertBinds(view, "IsEnabled=\"{Binding CanChangeFrequency}\"");
        BindingFacts.AssertBinds(view, "IsVisible=\"{Binding IsFrequencyLockedByLogging}\"");
        Assert.Contains("Stop logging to change the rate.", BindingFacts.Source(view), StringComparison.Ordinal);
    }
    #endregion

    #region The profile editor's sliders use the same stops
    /// <summary>A captured 7746 Hz profile: the last stop is its own rate, so it stays reachable.</summary>
    [Fact]
    public void A_profile_slider_ends_on_the_profile_ceiling()
    {
        var entry = new ProfileDevice { SamplingFrequency = 7746 };

        Assert.Equal(12, entry.SamplingFrequencySliderMaximum);
        Assert.Equal(12, entry.SamplingFrequencySliderPosition);
    }

    [Fact]
    public void Moving_a_profile_slider_sets_the_stop_rate_and_keeps_the_ceiling()
    {
        var entry = new ProfileDevice { SamplingFrequency = 7746 };

        entry.SamplingFrequencySliderPosition = 6;
        Assert.Equal(100, entry.SamplingFrequency);
        Assert.Equal(12, entry.SamplingFrequencySliderMaximum);

        entry.SamplingFrequencySliderPosition = 12;
        Assert.Equal(7746, entry.SamplingFrequency);
    }

    /// <summary>
    /// The slider writes back the position it renders. A stored rate between two stops must not
    /// become the stop when the editor opens.
    /// </summary>
    [Fact]
    public void A_stored_profile_rate_between_stops_survives_the_slider_writing_back_its_position()
    {
        var entry = new ProfileDevice { SamplingFrequency = 150 };

        entry.SamplingFrequencySliderPosition = entry.SamplingFrequencySliderPosition;

        Assert.Equal(150, entry.SamplingFrequency);
        Assert.Equal(7, entry.SamplingFrequencySliderPosition);
    }

    [Fact]
    public void A_profile_rate_change_announces_the_slider_position_and_a_raised_ceiling_its_maximum()
    {
        var entry = new ProfileDevice { SamplingFrequency = 100 };
        var announced = new List<string?>();
        entry.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        entry.SamplingFrequency = 5000;

        Assert.Contains(nameof(ProfileDevice.SamplingFrequencySliderPosition), announced);
        Assert.Contains(nameof(ProfileDevice.SamplingFrequencySliderMaximum), announced);
        // The maximum must come first, or the slider coerces the new position to the old maximum.
        Assert.True(
            announced.IndexOf(nameof(ProfileDevice.SamplingFrequencySliderMaximum))
            < announced.IndexOf(nameof(ProfileDevice.SamplingFrequencySliderPosition)));
    }

    [Fact]
    public void The_new_profile_slider_moves_through_the_stops_up_to_1000_Hz()
    {
        var pane = new ProfilesPaneViewModel();
        try
        {
            Assert.Equal(9, pane.NewProfileFrequencySliderMaximum);
            Assert.Equal(9, pane.NewProfileFrequencySliderPosition); // 1000 Hz, the default

            pane.NewProfileFrequencySliderPosition = 6;

            Assert.Equal(100, pane.NewProfileFrequency);
        }
        finally
        {
            pane.Cleanup();
        }
    }

    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml")]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml")]
    public void Both_profiles_views_bind_the_new_profile_slider_to_its_stops(string view)
    {
        BindingFacts.AssertBinds(view, "Maximum=\"{Binding NewProfileFrequencySliderMaximum}\"");
        Assert.Contains("Value=\"{Binding NewProfileFrequencySliderPosition", BindingFacts.Source(view), StringComparison.Ordinal);
    }
    #endregion

    #region Helpers
    private (DaqifiViewModel Shell, DevicesPaneViewModel Pane, SerialStreamingDevice Device) DrawerOpen(
        string port, IDialogService? dialogs = null)
    {
        var device = DeviceLoweredRateReadoutTests.DeviceAdvertising(Nq1MaxHz, port);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        var shell = new DaqifiViewModel(dialogs ?? new NullDialogService());
        _disposables.Add(shell);
        // The shell writes a rate only to a device in its connected list.
        shell.ConnectedDevices.Add(device);
        var pane = new DevicesPaneViewModel(shell);
        _disposables.Add(pane);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        return (shell, pane, device);
    }

    /// <summary>
    /// Starts a session the way a device that keeps logging to its SD card reports one: a second
    /// connected device announces SD-card logging, and the shell's <c>IsLogging</c> follows it.
    /// </summary>
    private static RecordingStreamingDevice StartLogging(DaqifiViewModel shell)
    {
        var logger = new RecordingStreamingDevice("Nq1-SD-773") { AnnouncesSdCardLogging = true };
        logger.SwitchMode(DeviceMode.LogToDevice);
        shell.ConnectedDevices.Add(logger);
        logger.StartSdCardLogging();
        return logger;
    }

    private static List<string?> Announcements(DevicesPaneViewModel pane)
    {
        var announced = new List<string?>();
        pane.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        return announced;
    }

    /// <summary>Records each dialog the view model asks for, and shows none.</summary>
    private sealed class RecordingDialogService : IDialogService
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
    #endregion
}
