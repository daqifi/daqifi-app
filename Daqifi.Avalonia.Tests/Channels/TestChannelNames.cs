using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// The pin name ("AI5", "DIO3") for a test double of <see cref="Daqifi.Desktop.Channel.AbstractChannel"/>,
/// asked from Core, so a double names its pin as a real channel does (daqifi-core#1104).
/// </summary>
internal static class TestChannelNames
{
    public static string Physical(ChannelType type, int index) => type == ChannelType.Digital
        ? new Daqifi.Core.Channel.DigitalChannel(index).PhysicalName
        : new Daqifi.Core.Channel.AnalogChannel(index).PhysicalName;
}
