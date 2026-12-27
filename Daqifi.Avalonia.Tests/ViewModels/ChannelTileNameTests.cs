using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;
using DigitalChannel = Daqifi.Desktop.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #779: a channel the user renames ("Light sensor") must still show its physical channel
/// ("AI5") on the tile, because the name replaces the "AI5" text the tile showed before. The tile
/// footer carries it: "AI5 · ANALOG IN". A tile that keeps its default name keeps the footer it had.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class ChannelTileNameTests
{
    private const string Desktop = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
    private const string Mobile = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

    public ChannelTileNameTests() => Daqifi.Desktop.App.InitializeMobile();

    [Fact]
    public void A_channel_with_its_default_name_keeps_the_type_footer()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist", showDeviceLabel: false);

        Assert.Equal("AI5", tile.PhysicalLabel);
        Assert.False(tile.HasCustomName);
        Assert.Equal("ANALOG IN", tile.FooterLabel);
    }

    [Fact]
    public void A_renamed_analog_channel_shows_its_physical_channel_in_the_footer()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "Light sensor" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist", showDeviceLabel: false);

        Assert.True(tile.HasCustomName);
        Assert.Equal("AI5 · ANALOG IN", tile.FooterLabel);
    }

    [Fact]
    public void A_renamed_digital_channel_shows_its_DIO_label_in_the_footer()
    {
        var channel = new DigitalChannel(new RecordingStreamingDevice(), new CoreDigitalChannel(3)) { Name = "Door switch" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist", showDeviceLabel: false);

        Assert.Equal("DIO3", tile.PhysicalLabel);
        Assert.Equal($"DIO3 · {tile.TypeLabel}", tile.FooterLabel);
    }

    /// <summary>A rename in the settings drawer must update the open tile, both ways.</summary>
    [Fact]
    public void Renaming_the_channel_updates_the_footer_and_back()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(5)) { Name = "AI5" };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist", showDeviceLabel: false);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.Name = "Light sensor";
        Assert.Contains(nameof(ChannelTileViewModel.FooterLabel), raised);
        Assert.Contains(nameof(ChannelTileViewModel.HasCustomName), raised);
        Assert.Equal("AI5 · ANALOG IN", tile.FooterLabel);

        channel.Name = "AI5";
        Assert.Equal("ANALOG IN", tile.FooterLabel);
    }

    /// <summary>
    /// Both tile templates declare x:DataType, so the compiler checks that the members exist. It
    /// cannot check that the footer shows them: a footer put back to TypeLabel builds green and
    /// hides the pin again. Pin that each head's footer binds FooterLabel.
    /// </summary>
    [Fact]
    public void Both_tiles_bind_the_footer_label()
    {
        BindingFacts.AssertBinds(Desktop, "Text=\"{Binding FooterLabel}\"");
        BindingFacts.AssertBinds(Mobile, "Text=\"{Binding FooterLabel}\"");
        BindingFacts.AssertBinds(Desktop, "Classes.customName=\"{Binding HasCustomName}\"");
    }
}
