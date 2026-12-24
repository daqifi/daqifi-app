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
    /// A scale that gives small numbers, for example the current through a shunt in A, read "0.000"
    /// live while Logged Data showed 0.000200. The decimals come from the expression, not from the
    /// value, so the text keeps its decimals and its width while the signal moves, also through zero.
    /// </summary>
    [Theory]
    [InlineData("x / 10000", "0.000200", "0.000490", "0.000000", "-0.000100")]
    [InlineData("x / 1000", "0.00200", "0.00490", "0.00000", "-0.00100")]
    [InlineData("x / 100", "0.0200", "0.0490", "0.0000", "-0.0100")]
    // These have three decimals, as before.
    [InlineData("x / 10", "0.200", "0.490", "0.000", "-0.100")]
    [InlineData("x * 100 - 50", "150.000", "440.000", "-50.000", "-150.000")]
    // No result below zero, and one number for all inputs.
    [InlineData("sqrt(x)", "1.414", "2.214", "0.000", "0.000")]
    [InlineData("x * 0 + 1", "1.000", "1.000", "1.000", "1.000")]
    public void A_scaled_value_has_the_decimals_that_its_expression_needs(
        string expression, string at2, string at4Point9, string atZero, string atMinus1)
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = expression };
        channel.IsScalingActive = true;
        string Read(double volts)
        {
            channel.ActiveSample = new DataSample { Value = volts };
            return ChannelValueFormatter.Format(channel);
        }

        Assert.Equal([at2, at4Point9, atZero, atMinus1], new[] { Read(2), Read(4.9), Read(0), Read(-1) });
    }

    /// <summary>A board that connects again during a recording keeps the decimals with the scale of the recording.</summary>
    [Fact]
    public void A_channel_that_joins_a_recording_reads_with_the_decimals_of_the_recorded_scale()
    {
        var recorded = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x / 10000" };
        recorded.IsScalingActive = true;
        recorded.HoldScaling();
        var joined = new FakeChannel("AI0", "SN-1");

        joined.HoldScalingOf(recorded);
        joined.ActiveSample = new DataSample { Value = 2 };

        Assert.Equal("0.000200", ChannelValueFormatter.Format(joined));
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

    /// <summary>
    /// A sample keeps its own scaled status after a newer, raw one is published, so a reader holding
    /// the older sample formats it with the right unit.
    /// </summary>
    [Fact]
    public void A_sample_keeps_its_scaled_status_after_a_newer_raw_sample()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 10" };
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 2.35 };
        var held = channel.ActiveSample!;

        channel.IsScalingActive = false;
        channel.ActiveSample = new DataSample { Value = 0.5 };

        Assert.True(held.IsScaled);
        Assert.False(channel.ActiveSample!.IsScaled);
        Assert.Equal("23.500", ChannelValueFormatter.Format(held.Value, isAnalog: true, held.IsScaled));
    }

    /// <summary>
    /// The value and its unit come from one sample while the reader thread publishes. Every raw
    /// sample is 0.5 V and every scaled one is 50, so a value with the other sample's unit
    /// ("50.000 V" or "0.500") can only come from a torn read. Bounded by a count, not by time.
    /// </summary>
    [Fact]
    public async Task The_value_and_its_unit_come_from_the_same_sample_while_samples_arrive()
    {
        var channel = new FakeChannel("AI0", "SN-1") { ScaleExpression = "x * 100" };
        channel.ActiveSample = new DataSample { Value = 0.5 };
        using var done = new CancellationTokenSource();

        var writer = Task.Run(() =>
        {
            var scaled = false;
            while (!done.IsCancellationRequested)
            {
                scaled = !scaled;
                channel.IsScalingActive = scaled;
                channel.ActiveSample = new DataSample { Value = 0.5 };
            }
        });

        var seen = new HashSet<string>();
        try
        {
            for (var i = 0; i < 200_000; i++)
            {
                seen.Add(ChannelValueFormatter.Format(channel));
            }
        }
        finally
        {
            done.Cancel();
            await writer;
        }

        Assert.Subset(new HashSet<string> { "0.500 V", "50.000" }, seen);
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
