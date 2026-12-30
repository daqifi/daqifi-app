using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;
using AbstractChannel = Daqifi.Desktop.Channel.AbstractChannel;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #803: a renamed tile's accessible name said "Light sensor, active" but not the pin, which
/// the tile footer shows since #779. The name is now the channel name, the pin when the name no
/// longer shows it, the type, the device when the tile shows one, and the state.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class ChannelTileAutomationNameTests
{
    private const string Desktop = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
    private const string Mobile = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

    public ChannelTileAutomationNameTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void A_renamed_channel_names_its_pin_and_type()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "Light sensor" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);

        Assert.Equal("Light sensor, AI5, analog input, inactive", tile.AutomationName);
    }

    /// <summary>A default name is the pin, so the pin is not said twice.</summary>
    [Fact]
    public void A_default_name_does_not_repeat_the_pin()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);

        Assert.Equal("AI5, analog input, inactive", tile.AutomationName);
    }

    [Theory]
    [InlineData(ChannelDirection.Input, "Door switch, DIO3, digital input, inactive")]
    [InlineData(ChannelDirection.Output, "Door switch, DIO3, digital output, inactive")]
    public void A_digital_channel_names_its_direction(ChannelDirection direction, string expected)
    {
        var channel = new FakeDigitalChannel("Door switch", 3) { Direction = direction };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);

        Assert.Equal(expected, tile.AutomationName);
    }

    /// <summary>Two boards both have an AI0, so with two devices the name carries the device.</summary>
    [Fact]
    public void With_two_devices_the_name_carries_the_device()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(0)) { Name = "AI0" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: true);

        Assert.Equal("AI0, analog input, Nyquist 1, inactive", tile.AutomationName);
    }

    /// <summary>On the phone, a screen reader said "⚙" for the gear button of each channel.</summary>
    [Theory]
    [InlineData(false, "AI0 settings")]
    [InlineData(true, "AI0 settings, Nyquist 1")]
    public void The_gear_button_names_its_channel(bool showDeviceLabel, string expected)
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(0)) { Name = "AI0" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel);

        Assert.Equal(expected, tile.SettingsName);
        foreach (var view in new[] { Desktop, Mobile })
        {
            var gear = Assert.Single(System.Xml.Linq.XDocument.Parse(BindingFacts.Source(view)).Descendants(),
                e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ChannelSettingsButton");
            Assert.Equal("{Binding SettingsName}", (string?)gear.Attribute("AutomationProperties.Name"));
        }
    }

    [Fact]
    public void The_name_follows_the_channel_state()
    {
        var channel = new FakeChannel("AI0", "SN1") { Active = false };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Active = true;
        channel.RaiseIsActiveChanged();

        Assert.Contains(nameof(ChannelTileViewModel.AutomationName), raised);
        Assert.Equal("AI0, analog input, active", tile.AutomationName);
    }

    /// <summary>A rename in the settings drawer must reach the name a screen reader says.</summary>
    [Fact]
    public void Renaming_the_channel_updates_the_name()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Name = "Garage door light sensor north";

        Assert.Contains(nameof(ChannelTileViewModel.AutomationName), raised);
        Assert.Equal("Garage door light sensor north, AI5, analog input, inactive", tile.AutomationName);
    }

    /// <summary>A narrow tile cuts a long name, so the tooltip has the names in full (#779, #1429).</summary>
    [Theory]
    [InlineData(false, "Garage door light sensor north")]
    [InlineData(true, "Garage door light sensor north\nKiln 4 third floor, left oven B (1A2B)")]
    public void The_tooltip_shows_the_names_in_full(bool twoDevices, string expected)
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        using var tile = new ChannelTileViewModel(channel, parent: null,
            deviceName: "Kiln 4 third floor, left oven B (1A2B)", showDeviceLabel: twoDevices);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Name = "Garage door light sensor north";

        Assert.Contains(nameof(ChannelTileViewModel.ToolTipText), raised);
        Assert.Equal(expected, tile.ToolTipText);
    }

    /// <summary>
    /// A direction change moves a digital tile between DIGITAL IN and DIGITAL OUT, so the type in
    /// the name must follow it.
    /// </summary>
    [Fact]
    public void A_direction_change_updates_the_name()
    {
        var channel = new FakeDigitalChannel("DIO3", 3);
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Direction = ChannelDirection.Output;

        Assert.Contains(nameof(ChannelTileViewModel.AutomationName), raised);
        Assert.Equal("DIO3, digital output, inactive", tile.AutomationName);
    }

    /// <summary>
    /// Both tile templates declare x:DataType, so the compiler checks that the member exists, but
    /// not that the accessible name uses it: a name put back to {Binding Name} builds green and
    /// drops the pin again.
    /// </summary>
    [Fact]
    public void Both_tiles_take_their_accessible_name_from_AutomationName()
    {
        BindingFacts.AssertBinds(Desktop, "AutomationProperties.Name=\"{Binding AutomationName}\"");
        BindingFacts.AssertBinds(Mobile, "AutomationProperties.Name=\"{Binding AutomationName}\"");
    }

    /// <summary>
    /// A digital channel whose direction a test can set. The production channel changes direction
    /// only through a device command, which no device here sends.
    /// </summary>
    private sealed class FakeDigitalChannel(string name, int index) : AbstractChannel
    {
        private ChannelDirection _direction = ChannelDirection.Input;

        public override string Name { get; set; } = name;

        public override ChannelDirection Direction
        {
            get => _direction;
            set => SetProperty(ref _direction, value);
        }

        public override int Index { get; } = index;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Digital;
        public override bool IsActive => false;
        public override bool IsDigital => true;
        public override bool IsAnalog => false;
    }
}
