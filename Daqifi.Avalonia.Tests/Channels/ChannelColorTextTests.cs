using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Xunit;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// A live sample records its channel's colour as text. The text used to be rendered from the brush
/// for every sample, which at 16 channels and 1 kHz is 16,000 new strings a second, each one then
/// stored and compared by the live plot. The channel now renders it once each time its colour
/// changes, and every sample takes that one string.
/// </summary>
public class ChannelColorTextTests
{
    private readonly RecordingStreamingDevice _device = new("SN-COLOR");
    private readonly FakeChannel _channel = new("AI0", "SN-COLOR");

    // Not named colours: Avalonia renders a named colour as its cached name ("Red"), which is one
    // instance however often it is rendered. A palette colour such as these is a new "#aarrggbb"
    // string on every render, which is the case the cache exists for.
    private static readonly Color Teal = Color.FromArgb(0xFF, 0x12, 0xAB, 0xEF);
    private static readonly Color Amber = Color.FromArgb(0xFF, 0xE0, 0x9A, 0x21);

    private DataSample Sample() => new(_device, _channel, DateTime.UtcNow, 1.0);

    /// <summary>The recorded text is the same text the per-sample render produced.</summary>
    [Fact]
    public void A_sample_records_the_brush_colour_in_the_persisted_format()
    {
        _channel.ChannelColorBrush = new ImmutableSolidColorBrush(Teal);

        Assert.Equal("#ff12abef", Sample().Color);
    }

    /// <summary>
    /// A colour change mid-session reaches the samples that follow it, and leaves the samples taken
    /// before it on the old colour.
    /// </summary>
    [Fact]
    public void A_colour_change_updates_the_colour_of_the_samples_after_it()
    {
        _channel.ChannelColorBrush = new ImmutableSolidColorBrush(Teal);
        var before = Sample();

        _channel.ChannelColorBrush = new ImmutableSolidColorBrush(Amber);
        var after = Sample();

        Assert.Equal("#ff12abef", before.Color);
        Assert.Equal("#ffe09a21", after.Color);
    }

    /// <summary>
    /// Between colour changes every sample carries the same string instance, so nothing is allocated
    /// per sample and the live plot's ordinal comparison ends on the reference check.
    /// </summary>
    [Fact]
    public void Samples_between_colour_changes_share_one_colour_string()
    {
        _channel.ChannelColorBrush = new ImmutableSolidColorBrush(Teal);

        Assert.Same(Sample().Color, Sample().Color);
    }

    /// <summary>
    /// A mutable brush can change colour without being reassigned, so nothing fires the colour-change
    /// hook. The sample after an in-place change still records the new colour.
    /// </summary>
    [Fact]
    public void A_mutable_brush_changed_in_place_updates_the_colour_of_the_samples_after_it()
    {
        var brush = new SolidColorBrush(Teal);
        _channel.ChannelColorBrush = brush;
        var before = Sample();

        brush.Color = Amber;
        var after = Sample();

        Assert.Equal("#ff12abef", before.Color);
        Assert.Equal("#ffe09a21", after.Color);
    }

    /// <summary>A channel that was never given a brush records no colour; the plot draws it grey.</summary>
    [Fact]
    public void A_channel_without_a_brush_records_no_colour()
    {
        Assert.Null(Sample().Color);
    }
}
