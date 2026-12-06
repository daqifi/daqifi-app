using Avalonia.Media;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Converters;
using Daqifi.Desktop.ViewModels;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;
using DigitalChannel = Daqifi.Desktop.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins issue #430: the settings drawer's colour swatches and the colours channels are born with
/// come from ONE palette, so the drawer's "current colour" ring marks every channel's real colour.
///
/// <para>
/// Before the fix the drawer offered 8 inline hexes and <c>ChannelColorManager.NewColor</c> handed
/// out 38 Material colours, with no colour in common: the ring was hidden on every new channel, and
/// the colour the channel was drawn in could not be chosen again once the user picked a swatch.
/// </para>
///
/// <para>
/// The ring is <c>BrushColorMatchConverter</c> over (swatch, <c>SelectedChannel.ChannelColorBrush</c>)
/// on both heads, so these tests ask that converter, through the pane's own <c>Palette</c>, the
/// question the view asks. On the pane-singleton collection because the pane subscribes to
/// <c>ConnectionManager.Instance</c> while alive.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ChannelColorPickerTests : IDisposable
{
    private static readonly BrushColorMatchConverter Ring = new();

    private readonly ChannelsPaneViewModel _pane;

    public ChannelColorPickerTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ChannelsPaneViewModel();
    }

    public void Dispose() => _pane.Dispose();

    /// <summary>
    /// A channel's colour comes from its type and number (<c>ColorFor</c>, #863), out of the
    /// palette's legible default colours. Analog and digital numbers up to twice that count visit
    /// every colour a channel can be born with. Each one must ring exactly one swatch — the analog
    /// and digital constructors are the only two places a channel is born.
    /// </summary>
    [Fact]
    public void Every_colour_a_new_channel_is_born_with_rings_exactly_one_swatch()
    {
        var device = new RecordingStreamingDevice();
        var born = new HashSet<Color>();

        for (var i = 0; i < 2 * ChannelColorManager.Instance.Defaults.Count; i++)
        {
            IChannel channel = i % 2 == 0
                ? new AnalogChannel(device, new CoreAnalogChannel(i))
                : new DigitalChannel(device, new CoreDigitalChannel(i));
            _pane.SelectedChannel = channel;

            born.Add(Assert.IsAssignableFrom<ISolidColorBrush>(channel.ChannelColorBrush).Color);
            Assert.Single(RingedSwatches());
        }

        Assert.Equal(ChannelColorManager.Instance.Defaults.Count, born.Count);
    }

    /// <summary>
    /// The ring is a colour comparison, so two swatches of the same colour would both ring. With
    /// one source the auto-assigned colours and the swatches are the same set; this also pins that
    /// the set holds no duplicates.
    /// </summary>
    [Fact]
    public void The_drawer_offers_the_palette_new_channels_are_coloured_from_with_no_repeats()
    {
        var swatches = _pane.Palette.Select(Colour).ToArray();
        var autoAssigned = ChannelColorManager.Instance.Brushes.Select(Colour).ToArray();

        Assert.Equal(autoAssigned, swatches);
        Assert.Equal(swatches.Length, swatches.Distinct().Count());
    }

    /// <summary>
    /// Picking any swatch moves the ring to that swatch, and picking the channel's original colour
    /// afterwards brings it back — the original colour is no longer lost after the first pick.
    /// </summary>
    [Fact]
    public void Picking_a_swatch_moves_the_ring_to_it_and_the_original_colour_stays_reachable()
    {
        var channel = new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(0));
        _pane.SelectedChannel = channel;
        var original = Assert.Single(RingedSwatches());

        for (var i = 0; i < _pane.Palette.Length; i++)
        {
            _pane.SetColorCommand.Execute(_pane.Palette[i]);
            Assert.Equal([i], RingedSwatches());
        }

        _pane.SetColorCommand.Execute(_pane.Palette[original]);
        Assert.Equal([original], RingedSwatches());
    }

    private int[] RingedSwatches() =>
    [
        .. _pane.Palette
            .Select((swatch, index) => (swatch, index))
            .Where(s => (bool)Ring.Convert(
                [s.swatch, _pane.SelectedChannel?.ChannelColorBrush],
                typeof(bool),
                null,
                System.Globalization.CultureInfo.InvariantCulture))
            .Select(s => s.index)
    ];

    private static Color Colour(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
}
