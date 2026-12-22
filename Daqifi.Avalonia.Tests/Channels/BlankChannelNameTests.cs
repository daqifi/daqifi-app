using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// Issue #1297: a channel whose name the user cleared had no name on its tile and in the Live Graph
/// list. A blank name now reads as the hardware name on the channel itself, so no screen can show it
/// blank. The NAME box has its own text, which stays empty while the user types a new name.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class BlankChannelNameTests
{
    public BlankChannelNameTests() => Daqifi.Desktop.App.InitializeMobile();

    private static AbstractChannel NewChannel(string hardwareName)
    {
        var device = new RecordingStreamingDevice();
        return hardwareName.StartsWith("AI", StringComparison.Ordinal)
            ? new AnalogChannel(device, new CoreAnalogChannel(int.Parse(hardwareName[2..])))
            : new DigitalChannel(device, new CoreDigitalChannel(int.Parse(hardwareName[3..])));
    }

    [Theory]
    [InlineData("AI0", "")]
    [InlineData("AI0", "   ")]
    [InlineData("AI0", null)]
    [InlineData("DIO3", "")]
    [InlineData("DIO3", " \t")]
    public void A_blank_name_is_the_hardware_name_on_every_screen(string hardwareName, string? blank)
    {
        var channel = NewChannel(hardwareName);
        channel.Name = "Temp probe";
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist 1", showDeviceLabel: false);
        using var legend = new LegendChannelViewModel(channel);
        using var phonePicker = new ChannelToggle(new RecordingStreamingDevice(), channel);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.NameText = blank!;

        Assert.Equal(hardwareName, channel.Name);
        Assert.Equal(hardwareName, tile.Name);
        Assert.StartsWith(hardwareName, tile.AutomationName, StringComparison.Ordinal);
        Assert.StartsWith(hardwareName, legend.ToolTipText, StringComparison.Ordinal);
        Assert.Equal(hardwareName, phonePicker.Name);
        Assert.Equal(hardwareName, channel.RecordedName);
        Assert.Contains(nameof(ChannelTileViewModel.Name), raised);
    }

    /// <summary>The box stays empty, or the hardware name would come before the next name typed (#681).</summary>
    [Fact]
    public void The_name_box_stays_empty_until_the_user_types_a_new_name()
    {
        var channel = NewChannel("AI0");
        var raised = new List<string?>();
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.NameText = "";
        Assert.Equal("", channel.NameText);

        channel.NameText = "T";
        Assert.Equal("T", channel.NameText);
        Assert.Equal("T", channel.Name);
        Assert.Contains(nameof(IChannel.Name), raised);
        Assert.Contains(nameof(IChannel.NameText), raised);
    }

    /// <summary>An earlier version could save an empty name, so it must not come back blank.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_name_saved_by_an_earlier_version_comes_back_as_the_hardware_name(string saved)
    {
        var channel = NewChannel("AI2");

        ConnectionManager.ApplyChannelSettings(channel, new ChannelUserSettings(saved, null, false, null));

        Assert.Equal("AI2", channel.Name);
        // It is the default again, so nothing is remembered for this input.
        Assert.Null(ConnectionManager.ChannelSettingsOf(channel));
    }
}
