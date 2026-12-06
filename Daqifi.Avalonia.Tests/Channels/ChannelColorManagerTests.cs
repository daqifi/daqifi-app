using Avalonia.Media;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;
using DigitalChannel = Daqifi.Desktop.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// Issue #863: a channel's default colour is a function of its input, not of how many channels the
/// app built before it.
///
/// <para>
/// <c>ChannelColorManager.NewColor</c> handed out the next palette entry from one counter for the
/// whole process. So AI0 was red in a live session and blue in the SD import that followed it, and
/// a second connect in one app run gave AI0 a new colour again.
/// </para>
/// </summary>
public class ChannelColorManagerTests
{
    private static readonly ChannelColorManager Manager = ChannelColorManager.Instance;

    /// <summary>
    /// Analog input n takes palette entry n and digital channel n takes entry 16 + n, so the 16
    /// analog and 16 digital channels of a Nyquist all have different colours, and AI0 keeps the
    /// red it had on a first connect before the fix.
    /// </summary>
    [Fact]
    public void Each_input_of_a_Nyquist_has_its_own_palette_entry()
    {
        var device = new RecordingStreamingDevice();
        var colours = new List<IBrush>();

        for (var i = 0; i < 16; i++)
        {
            var analog = new AnalogChannel(device, new CoreAnalogChannel(i)).ChannelColorBrush;
            Assert.Same(Manager.Brushes[i], analog);
            colours.Add(analog);
        }
        for (var i = 0; i < 16; i++)
        {
            var digital = new DigitalChannel(device, new CoreDigitalChannel(i)).ChannelColorBrush;
            Assert.Same(Manager.Brushes[ChannelColorManager.DIGITAL_FIRST_COLOR + i], digital);
            colours.Add(digital);
        }

        Assert.Equal(32, colours.Distinct().Count());
    }

    /// <summary>
    /// The issue's first check: channels of two devices built in any order, with other channels
    /// built between them, give AI0 the same colour each time. Against the counter each new AI0
    /// took the next entry.
    /// </summary>
    [Fact]
    public void AI0_has_one_colour_on_every_device_and_in_any_build_order()
    {
        var first = new RecordingStreamingDevice("SN-1");
        var second = new RecordingStreamingDevice("SN-2");

        var ai0First = new AnalogChannel(first, new CoreAnalogChannel(0)).ChannelColorBrush;
        _ = new DigitalChannel(second, new CoreDigitalChannel(7));
        _ = new AnalogChannel(second, new CoreAnalogChannel(3));
        var ai0Second = new AnalogChannel(second, new CoreAnalogChannel(0)).ChannelColorBrush;

        Assert.Same(ai0First, ai0Second);
        Assert.Same(ai0First, Manager.ColorFor(ChannelType.Analog, 0));
    }

    /// <summary>
    /// The issue's second check: a reconnect builds new channel objects, and they must have the
    /// colours of the first connect.
    /// </summary>
    [Fact]
    public void A_reconnect_gives_every_channel_the_colour_of_the_first_connect()
    {
        var device = new RecordingStreamingDevice();

        IChannel[] Connect() =>
        [
            .. Enumerable.Range(0, 16).Select(i => (IChannel)new AnalogChannel(device, new CoreAnalogChannel(i))),
            .. Enumerable.Range(0, 16).Select(i => (IChannel)new DigitalChannel(device, new CoreDigitalChannel(i))),
        ];

        var firstConnect = Connect().Select(c => c.ChannelColorBrush).ToArray();
        var reconnect = Connect().Select(c => c.ChannelColorBrush).ToArray();

        Assert.Equal(firstConnect, reconnect);
    }

    /// <summary>
    /// Past the end of the palette the entries wrap round, and an index Core should never give
    /// (negative, or near <c>int.MaxValue</c>) still gets a palette colour instead of throwing.
    /// </summary>
    [Theory]
    [InlineData(ChannelType.Analog, -1)]
    [InlineData(ChannelType.Analog, int.MinValue)]
    [InlineData(ChannelType.Analog, int.MaxValue)]
    [InlineData(ChannelType.Digital, int.MaxValue)]
    [InlineData(ChannelType.Digital, -17)]
    public void Any_index_gets_a_palette_colour(ChannelType type, int index) =>
        Assert.Contains(Manager.ColorFor(type, index), Manager.Brushes);

    /// <summary>One palette length further on is the same colour again.</summary>
    [Fact]
    public void Indices_past_the_palette_wrap_round()
    {
        var length = Manager.Brushes.Length;

        Assert.Same(Manager.Brushes[0], Manager.ColorFor(ChannelType.Analog, length));
        Assert.Same(
            Manager.ColorFor(ChannelType.Digital, 5),
            Manager.ColorFor(ChannelType.Digital, 5 + length));
    }
}
