using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins how a channel's live value reads on the Channels pane tile and in the Live Graph legend. A
/// scaled channel used to read "23.500 V" whatever its scale expression turned the volts into.
/// </summary>
public sealed class ChannelValueFormatterTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    // The value is formatted in the user's culture. Fix it here so "1.235" means the same on every
    // machine that runs this. CurrentCulture flows with the test's own execution context.
    public ChannelValueFormatterTests() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

    public void Dispose() => CultureInfo.CurrentCulture = _culture;

    [Theory]
    [InlineData(1.23456, true, false, "1.235 V")]
    [InlineData(-0.5, true, false, "-0.500 V")]
    [InlineData(23.5, true, true, "23.500")]
    [InlineData(1.0, false, false, "HIGH")]
    [InlineData(0.0, false, false, "LOW")]
    [InlineData(1.0, false, true, "HIGH")]
    public void A_value_reads(double value, bool isAnalog, bool isScaled, string expected) =>
        Assert.Equal(expected, ChannelValueFormatter.Format(value, isAnalog, isScaled));

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void No_sample_reads_as_a_dash(bool isAnalog, bool isScaled) =>
        Assert.Equal(ChannelValueFormatter.NoValue, ChannelValueFormatter.Format(null, isAnalog, isScaled));

    [Fact]
    public void A_channel_with_no_scaling_reads_in_volts()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ActiveSample = new DataSample { Value = 2.5 } };

        Assert.Equal("2.500 V", ChannelValueFormatter.Format(channel));
    }

    [Fact]
    public void A_scaled_channel_reads_without_a_unit()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 2.35 };

        Assert.Equal("23.500", ChannelValueFormatter.Format(channel));
    }

    /// <summary>
    /// An active switch over a refused expression scales nothing: the samples stay volts, so the
    /// unit stays.
    /// </summary>
    [Fact]
    public void A_channel_whose_expression_was_refused_still_reads_in_volts()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x *" };
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 2.5 };

        Assert.False(channel.HasValidExpression);
        Assert.Equal("2.500 V", ChannelValueFormatter.Format(channel));
    }

    /// <summary>
    /// The unit follows the stored sample, not the current settings: the user can switch scaling
    /// between two samples, and on a slow stream the old value stays on screen until the next one.
    /// </summary>
    [Fact]
    public void A_raw_sample_keeps_its_unit_when_scaling_is_switched_on_before_the_next_one()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.ActiveSample = new DataSample { Value = 2.5 };

        channel.IsScalingActive = true;

        Assert.Equal("2.500 V", ChannelValueFormatter.Format(channel));
    }

    [Fact]
    public void A_scaled_sample_gets_no_unit_when_scaling_is_switched_off_before_the_next_one()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 2.35 };

        channel.IsScalingActive = false;

        Assert.Equal("23.500", ChannelValueFormatter.Format(channel));
    }

    /// <summary>The next sample takes the new settings.</summary>
    [Fact]
    public void The_next_sample_follows_the_new_settings()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.ActiveSample = new DataSample { Value = 2.5 };
        channel.IsScalingActive = true;

        channel.ActiveSample = new DataSample { Value = 2.35 };

        Assert.Equal("23.500", ChannelValueFormatter.Format(channel));
    }

    /// <summary>The Channels pane tile takes the same text, so a scaled tile loses its "V" too.</summary>
    [Fact]
    public void The_channel_tile_shows_a_scaled_value_without_a_unit()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 2.35 };
        using var tile = new ChannelTileViewModel(channel, parent: null, deviceName: "Nyquist", showDeviceLabel: false);

        Assert.Equal("23.500", tile.Value);
    }
}
