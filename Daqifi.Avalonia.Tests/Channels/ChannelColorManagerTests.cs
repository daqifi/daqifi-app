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
    /// The 16 analog inputs of a Nyquist all have different colours, and AI0 to AI3 keep the red,
    /// blue, green and orange they had on a first connect before the fix. DI0 to DI10 take the 11
    /// legible colours that no analog input has; DI11 to DI15 wrap round to AI0 to AI4.
    /// </summary>
    [Fact]
    public void Each_analog_input_of_a_Nyquist_has_its_own_colour()
    {
        var device = new RecordingStreamingDevice();
        var analog = Enumerable.Range(0, 16)
            .Select(i => new AnalogChannel(device, new CoreAnalogChannel(i)).ChannelColorBrush)
            .ToArray();
        var digital = Enumerable.Range(0, 16)
            .Select(i => new DigitalChannel(device, new CoreDigitalChannel(i)).ChannelColorBrush)
            .ToArray();

        Assert.Equal(16, analog.Distinct().Count());
        Assert.Equal(Manager.Brushes[..4], analog[..4]);
        Assert.Equal(27, analog.Concat(digital[..11]).Distinct().Count());
        Assert.Equal(analog[..5], digital[11..]);
        Assert.All(analog.Concat(digital), brush => Assert.Contains(brush, Manager.Brushes));
    }

    /// <summary>
    /// The A16 retest on #863: the live plot draws each legend name and value in the channel
    /// colour on the dark <c>SurfaceRaised</c> card, and the dark purples, indigos and greys were
    /// hard to read there. Every colour a channel can be born with must have a contrast of at
    /// least 3:1 against it (WCAG 2 relative luminance).
    /// </summary>
    [Fact]
    public void Every_default_colour_is_legible_on_the_dark_card()
    {
        var surfaceRaised = Color.Parse("#171A20"); // DesignTokens.axaml, both themes

        foreach (var type in new[] { ChannelType.Analog, ChannelType.Digital })
        {
            for (var i = 0; i < 64; i++)
            {
                var colour = Assert.IsAssignableFrom<ISolidColorBrush>(Manager.ColorFor(type, i)).Color;
                Assert.True(Contrast(colour, surfaceRaised) >= 3.0,
                    $"{type} {i}: {colour} has {Contrast(colour, surfaceRaised):F2}:1");
            }
        }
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
        Assert.Same(Manager.Brushes[0], ai0First);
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

    /// <summary>One length of the default colours further on is the same colour again.</summary>
    [Fact]
    public void Indices_past_the_default_colours_wrap_round()
    {
        var length = Manager.Defaults.Count;

        Assert.Same(Manager.ColorFor(ChannelType.Analog, 0), Manager.ColorFor(ChannelType.Analog, length));
        Assert.Same(
            Manager.ColorFor(ChannelType.Digital, 5),
            Manager.ColorFor(ChannelType.Digital, 5 + length));
    }

    private static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
