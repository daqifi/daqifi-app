using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #798: the profile editor's rate control.
///
/// <para>
/// A new profile started at 1000 Hz, the FREQ sliders were linear (1 Hz to 1000 Hz or the profile
/// maximum, about 4 Hz per pixel), and there was no box to type a rate. Now each slider moves
/// through <see cref="FrequencySliderStops"/> with the profile or device maximum as the last stop,
/// each slider has an exact-rate box, and a new profile starts at
/// <see cref="AbstractStreamingDevice.DefaultStreamingFrequency"/>. A stored rate between two stops
/// (150 Hz) stays as it is when the editor opens, and the box can select it again; that loss is
/// why the stops were taken out of #784.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileRateControlTests : IDisposable
{
    private const string DesktopProfilesView = "Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml";
    private const string MobileProfilesView = "Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml";

    private readonly List<ProfilesPaneViewModel> _panes = [];
    private readonly List<IStreamingDevice> _registered = [];

    public ProfileRateControlTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        foreach (var pane in _panes) pane.Cleanup();
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
        }
    }

    #region A saved profile entry
    /// <summary>A captured 7746 Hz profile: the last stop is its own rate, so it stays reachable.</summary>
    [Fact]
    public void An_entry_slider_ends_on_the_profile_ceiling()
    {
        var entry = new ProfileDevice { SamplingFrequency = 7746 };

        Assert.Equal(12, entry.SamplingFrequencySliderMaximum);
        Assert.Equal(12, entry.SamplingFrequencySliderPosition);
    }

    [Fact]
    public void An_entry_slider_steps_through_the_stops()
    {
        var entry = new ProfileDevice { SamplingFrequency = 1000 };

        Assert.Equal(9, entry.SamplingFrequencySliderMaximum);

        entry.SamplingFrequencySliderPosition = 3;
        Assert.Equal(10, entry.SamplingFrequency);

        entry.SamplingFrequencySliderPosition = 6;
        Assert.Equal(100, entry.SamplingFrequency);
        Assert.Equal(1000, entry.MaxSamplingFrequency);
    }

    /// <summary>
    /// The slider writes back the position it renders. A stored rate between two stops must not
    /// become the stop when the editor opens.
    /// </summary>
    [Fact]
    public void A_stored_rate_between_stops_survives_the_slider_writing_back_its_position()
    {
        var entry = new ProfileDevice { SamplingFrequency = 150 };

        entry.SamplingFrequencySliderPosition = entry.SamplingFrequencySliderPosition;

        Assert.Equal(150, entry.SamplingFrequency);
        Assert.Equal(7, entry.SamplingFrequencySliderPosition); // shown at 200 Hz, the nearest stop
        Assert.Equal(150, entry.SamplingFrequencyInput);
    }

    /// <summary>The box selects a between-stop rate again after a slider move.</summary>
    [Fact]
    public void The_entry_box_takes_an_exact_rate()
    {
        var entry = new ProfileDevice { SamplingFrequency = 150 };
        entry.SamplingFrequencySliderPosition = 6;
        Assert.Equal(100, entry.SamplingFrequency);

        entry.SamplingFrequencyInput = 150;

        Assert.Equal(150, entry.SamplingFrequency);
    }

    /// <summary>
    /// The box does not raise the ceiling: the editor has no device to read a higher one from. A
    /// held value is announced, so the box shows the rate the profile keeps.
    /// </summary>
    [Theory]
    [InlineData(5000, 1000)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    public void The_entry_box_holds_a_rate_outside_the_slider_range(int typed, int kept)
    {
        var entry = new ProfileDevice { SamplingFrequency = 100 };

        entry.SamplingFrequencyInput = typed;

        Assert.Equal(kept, entry.SamplingFrequency);
        Assert.Equal(1000, entry.MaxSamplingFrequency);
    }

    [Fact]
    public void A_held_box_value_equal_to_the_rate_is_announced_so_the_box_shows_the_rate()
    {
        var entry = new ProfileDevice { SamplingFrequency = 1000 };
        var announced = new List<string?>();
        entry.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        entry.SamplingFrequencyInput = 5000;

        Assert.Equal(1000, entry.SamplingFrequency);
        Assert.Contains(nameof(ProfileDevice.SamplingFrequencyInput), announced);
    }

    [Fact]
    public void A_rate_change_announces_the_box_the_slider_and_a_raised_ceiling_first()
    {
        var entry = new ProfileDevice { SamplingFrequency = 100 };
        var announced = new List<string?>();
        entry.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        entry.SamplingFrequency = 5000;

        Assert.Contains(nameof(ProfileDevice.SamplingFrequencyInput), announced);
        Assert.Contains(nameof(ProfileDevice.SamplingFrequencySliderPosition), announced);
        // The maximum must come first, or the slider coerces the new position to the old maximum.
        Assert.True(
            announced.IndexOf(nameof(ProfileDevice.SamplingFrequencySliderMaximum))
            < announced.IndexOf(nameof(ProfileDevice.SamplingFrequencySliderPosition)));
    }
    #endregion

    #region The new-profile form
    [Fact]
    public void A_new_profile_starts_at_the_device_default()
    {
        var pane = Pane();

        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, pane.NewProfileFrequency);
    }

    [Fact]
    public void Opening_the_new_profile_form_starts_at_100_Hz_with_the_device_maximum_as_the_last_stop()
    {
        Connect("PROFILE-RATE-FAST", maxHz: 22000);
        var pane = Pane();
        pane.NewProfileFrequency = 5000;

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal(100, pane.NewProfileFrequency);
        Assert.Equal(22000, pane.NewProfileMaxFrequency);
        Assert.Equal(13, pane.NewProfileFrequencySliderMaximum);
        Assert.Equal(22000, FrequencySliderStops.RateAt(pane.NewProfileFrequencySliderMaximum, FrequencySliderStops.For(22000)));
        Assert.Equal(6, pane.NewProfileFrequencySliderPosition);
    }

    [Fact]
    public void The_new_profile_default_is_held_to_a_slow_device_maximum()
    {
        Connect("PROFILE-RATE-SLOW", maxHz: 50);
        var pane = Pane();

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal(50, pane.NewProfileFrequency);
        Assert.Equal(50, pane.NewProfileMaxFrequency);
    }

    /// <summary>
    /// PR #813 review: the saved rate goes to every selected board, so the range is the lowest
    /// maximum of the selected boards. An unselected fast board must not widen it.
    /// </summary>
    [Fact]
    public void Selecting_only_the_slower_board_holds_the_rate_to_its_maximum()
    {
        Connect("PROFILE-RATE-MIX-FAST", maxHz: 22000);
        Connect("PROFILE-RATE-MIX-SLOW", maxHz: 1000);
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        Item(pane, "PROFILE-RATE-MIX-FAST").IsSelected = true;
        Assert.Equal(22000, pane.NewProfileMaxFrequency);
        pane.NewProfileFrequency = 5000;

        Item(pane, "PROFILE-RATE-MIX-FAST").IsSelected = false;
        Item(pane, "PROFILE-RATE-MIX-SLOW").IsSelected = true;

        Assert.Equal(1000, pane.NewProfileMaxFrequency);
        Assert.Equal(1000, pane.NewProfileFrequency);
        Assert.Equal(9, pane.NewProfileFrequencySliderMaximum);
        pane.NewProfileFrequency = 5000;
        Assert.Equal(1000, pane.NewProfileFrequency);
    }

    [Fact]
    public void Selecting_both_boards_holds_the_rate_to_the_slower_maximum()
    {
        Connect("PROFILE-RATE-BOTH-FAST", maxHz: 22000);
        Connect("PROFILE-RATE-BOTH-SLOW", maxHz: 1000);
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        Item(pane, "PROFILE-RATE-BOTH-FAST").IsSelected = true;
        pane.NewProfileFrequency = 5000;

        Item(pane, "PROFILE-RATE-BOTH-SLOW").IsSelected = true;

        Assert.Equal(1000, pane.NewProfileMaxFrequency);
        Assert.Equal(1000, pane.NewProfileFrequency);
    }

    /// <summary>The selection, not the connection list, sets the range; deselecting widens it again.</summary>
    [Fact]
    public void Selecting_only_the_faster_board_offers_its_maximum()
    {
        Connect("PROFILE-RATE-ONE-FAST", maxHz: 22000);
        Connect("PROFILE-RATE-ONE-SLOW", maxHz: 1000);
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        Assert.Equal(1000, pane.NewProfileMaxFrequency); // nothing selected: the lowest connected

        Item(pane, "PROFILE-RATE-ONE-FAST").IsSelected = true;

        Assert.Equal(22000, pane.NewProfileMaxFrequency);
        Assert.Equal(13, pane.NewProfileFrequencySliderMaximum);
    }

    [Fact]
    public void A_profile_saved_with_the_slower_board_selected_carries_a_rate_it_can_run()
    {
        Connect("PROFILE-RATE-SAVE-FAST", maxHz: 22000);
        Connect("PROFILE-RATE-SAVE-SLOW", maxHz: 1000);
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        pane.NewProfileName = "Rate 813";
        Item(pane, "PROFILE-RATE-SAVE-FAST").IsSelected = true;
        pane.NewProfileFrequency = 5000;
        Item(pane, "PROFILE-RATE-SAVE-SLOW").IsSelected = true;
        Item(pane, "PROFILE-RATE-SAVE-SLOW").ChannelItems[0].IsSelected = true;
        Item(pane, "PROFILE-RATE-SAVE-FAST").IsSelected = false;

        pane.SaveNewProfileCommand.Execute(null);

        try
        {
            var saved = Assert.Single(LoggingManager.Instance.SubscribedProfiles, p => p.Name == "Rate 813");
            var entry = Assert.Single(saved.Devices);
            Assert.Equal("PROFILE-RATE-SAVE-SLOW", entry.DeviceSerialNo);
            Assert.Equal(1000, entry.SamplingFrequency);
        }
        finally
        {
            foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.Name == "Rate 813").ToList())
            {
                LoggingManager.Instance.UnsubscribeProfile(profile);
            }
        }
    }

    [Fact]
    public void With_no_device_the_new_profile_form_offers_the_profile_default_ceiling()
    {
        var pane = Pane();

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal(ProfileDevice.DefaultMaxSamplingFrequency, pane.NewProfileMaxFrequency);
        Assert.Equal(9, pane.NewProfileFrequencySliderMaximum);
    }

    [Fact]
    public void The_new_profile_slider_steps_and_the_box_keeps_an_exact_rate()
    {
        var pane = Pane();

        pane.NewProfileFrequencySliderPosition = 3;
        Assert.Equal(10, pane.NewProfileFrequency);

        pane.NewProfileFrequency = 150;
        pane.NewProfileFrequencySliderPosition = pane.NewProfileFrequencySliderPosition;

        Assert.Equal(150, pane.NewProfileFrequency);
        Assert.Equal(7, pane.NewProfileFrequencySliderPosition);
    }

    [Theory]
    [InlineData(5000, 1000)]
    [InlineData(0, 1)]
    public void The_new_profile_box_holds_a_rate_outside_the_range(int typed, int kept)
    {
        var pane = Pane();
        var announced = new List<string?>();
        pane.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        pane.NewProfileFrequency = typed;

        Assert.Equal(kept, pane.NewProfileFrequency);
        Assert.Contains(nameof(ProfilesPaneViewModel.NewProfileFrequency), announced);
    }

    [Fact]
    public void A_held_new_profile_value_equal_to_the_rate_is_announced_so_the_box_shows_the_rate()
    {
        var pane = Pane();
        pane.NewProfileFrequency = 1000;
        var announced = new List<string?>();
        pane.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        pane.NewProfileFrequency = 5000;

        Assert.Equal(1000, pane.NewProfileFrequency);
        Assert.Contains(nameof(ProfilesPaneViewModel.NewProfileFrequency), announced);
    }

    /// <summary>The box value is the one the saved profile carries.</summary>
    [Fact]
    public void A_new_profile_is_saved_at_the_typed_rate()
    {
        Connect("PROFILE-RATE-SAVE", maxHz: 22000);
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        pane.NewProfileName = "Rate 798";
        Item(pane, "PROFILE-RATE-SAVE").IsSelected = true;
        Item(pane, "PROFILE-RATE-SAVE").ChannelItems[0].IsSelected = true;
        pane.NewProfileFrequency = 10;

        pane.SaveNewProfileCommand.Execute(null);

        try
        {
            var saved = Assert.Single(LoggingManager.Instance.SubscribedProfiles, p => p.Name == "Rate 798");
            Assert.Equal(10, Assert.Single(saved.Devices).SamplingFrequency);
        }
        finally
        {
            foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.Name == "Rate 798").ToList())
            {
                LoggingManager.Instance.UnsubscribeProfile(profile);
            }
        }
    }
    #endregion

    #region The views
    [Theory]
    [InlineData(DesktopProfilesView)]
    [InlineData(MobileProfilesView)]
    public void Both_views_bind_the_entry_slider_to_its_stops_and_the_box_to_the_exact_rate(string view)
    {
        BindingFacts.AssertBinds(view, "Maximum=\"{Binding SamplingFrequencySliderMaximum}\"");
        BindingFacts.AssertBinds(view, "Value=\"{Binding SamplingFrequencySliderPosition");
        BindingFacts.AssertBinds(view, "Text=\"{Binding SamplingFrequencyInput}\"");
        BindingFacts.AssertExposes(typeof(ProfileDevice), nameof(ProfileDevice.SamplingFrequencySliderMaximum));
        BindingFacts.AssertExposes(typeof(ProfileDevice), nameof(ProfileDevice.SamplingFrequencySliderPosition));
        BindingFacts.AssertExposes(typeof(ProfileDevice), nameof(ProfileDevice.SamplingFrequencyInput));
    }

    [Theory]
    [InlineData(DesktopProfilesView)]
    [InlineData(MobileProfilesView)]
    public void Both_views_bind_the_new_profile_slider_to_its_stops_and_the_box_to_the_exact_rate(string view)
    {
        BindingFacts.AssertBinds(view, "Maximum=\"{Binding NewProfileFrequencySliderMaximum}\"");
        BindingFacts.AssertBinds(view, "Value=\"{Binding NewProfileFrequencySliderPosition");
        BindingFacts.AssertBinds(view, "Text=\"{Binding NewProfileFrequency}\"");
        Assert.DoesNotContain("Maximum=\"1000\"", BindingFacts.Source(view), StringComparison.Ordinal);
    }
    #endregion

    #region Helpers
    private ProfilesPaneViewModel Pane()
    {
        var pane = new ProfilesPaneViewModel();
        _panes.Add(pane);
        return pane;
    }

    private static NewProfileDeviceItem Item(ProfilesPaneViewModel pane, string serial) =>
        pane.NewDeviceItems.Single(item => item.Device.DeviceSerialNo == serial);

    private sealed class BenchDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message) { }
    }

    private void Connect(string serial, int maxHz)
    {
        var device = new BenchDevice { Name = serial, DeviceSerialNo = serial };
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = maxHz } };
        // A profile needs a channel to be saved (#1002).
        device.DataChannels.Add(new AnalogChannel(device, new CoreAnalogChannel(0)) { Name = "AI0" });
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }
    #endregion
}
