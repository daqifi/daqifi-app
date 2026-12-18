using System.ComponentModel;
using System.Globalization;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1182: right after Status on, the Log Summary showed the figures of one device message:
/// "Total Samples/s 0" and a negative latency. They stayed until the next refresh, 1000 messages
/// later: 10 s at 100 Hz, 100 s at 10 Hz.
/// </summary>
public class SummaryMeasuringTests
{
    private readonly ManualClock _clock = new();

    private static DeviceMessage AMessage() => new()
    {
        DeviceName = "Nq1-TEST",
        DeviceSerialNo = "SN-0001",
        DeviceStatus = 0,
    };

    private SummaryLogger ALogger(int sampleSize = 1000) =>
        new() { Clock = _clock, Enabled = true, SampleSize = sampleSize };

    /// <summary>Counts the publishes: each one replaces the list the flyout binds.</summary>
    private static Func<int> CountPublishes(SummaryLogger logger)
    {
        var publishes = 0;
        ((INotifyPropertyChanged)logger).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SummaryLogger.Devices)) { publishes++; }
        };
        return () => publishes;
    }

    [Fact]
    public void The_first_reading_says_measuring_in_place_of_the_rate_and_the_latencies()
    {
        var logger = ALogger();

        logger.Log(AMessage());

        var device = Assert.Single(logger.Devices);
        Assert.True(device.IsMeasuring);
        Assert.Equal("Measuring…", device.SampleRateText);
        Assert.Equal("—", device.MinimumLatencyText);
        Assert.Equal("—", device.MeanLatencyText);
        Assert.Equal("—", device.MaximumLatencyText);
    }

    /// <summary>
    /// The tolerance is 50 ms (<see cref="SummaryLogger.TimingTolerance"/>): 949 ms is still less
    /// than one second.
    /// </summary>
    [Fact]
    public void Less_than_one_second_of_messages_is_still_measuring()
    {
        var logger = ALogger(sampleSize: 1);

        logger.Log(AMessage());
        _clock.Advance(TimeSpan.FromMilliseconds(949));
        logger.Log(AMessage());

        Assert.True(Assert.Single(logger.Devices).IsMeasuring);
    }

    /// <summary>
    /// The refresh after one second comes from the clock, not from the 1000-message threshold, and
    /// it shows the figures.
    /// </summary>
    [Fact]
    public void One_second_after_the_first_message_the_figures_show()
    {
        var logger = ALogger();
        logger.Log(AMessage());
        var first = Assert.Single(logger.Devices);

        _clock.Advance(TimeSpan.FromSeconds(1));
        logger.Log(AMessage());

        var device = Assert.Single(logger.Devices);
        Assert.NotSame(first, device);
        Assert.False(device.IsMeasuring);
        Assert.NotEqual("Measuring…", device.SampleRateText);
        Assert.NotEqual("—", device.MeanLatencyText);
    }

    /// <summary>At 10 Hz the flyout refreshes once a second, not once in 100 s.</summary>
    [Fact]
    public void A_slow_stream_refreshes_about_once_a_second()
    {
        var logger = ALogger();
        var publishes = CountPublishes(logger);

        // 5 s at 10 Hz: 51 messages, at 0.0 s, 0.1 s ... 5.0 s.
        logger.Log(AMessage());
        for (var i = 0; i < 50; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            logger.Log(AMessage());
        }

        // The first message, then one each at 1, 2, 3, 4 and 5 s.
        Assert.Equal(6, publishes());
    }

    /// <summary>
    /// At 1 Hz on a Nyquist the messages came a few ms less than 1 s apart, and a strict "1 s or
    /// more" skipped every second one: a refresh every 2 s, and figures only after 2.4 s. Each
    /// message now refreshes, and the second one ends the measuring time.
    /// </summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(995)]
    public void A_1_Hz_stream_refreshes_at_each_message_and_measures_for_one_message(int spacingMs)
    {
        var logger = ALogger();
        var publishes = CountPublishes(logger);

        logger.Log(AMessage());
        Assert.True(Assert.Single(logger.Devices).IsMeasuring);

        _clock.Advance(TimeSpan.FromMilliseconds(spacingMs));
        logger.Log(AMessage());
        Assert.False(Assert.Single(logger.Devices).IsMeasuring);

        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(spacingMs));
            logger.Log(AMessage());
        }

        // Five messages, five publishes.
        Assert.Equal(5, publishes());
    }

    /// <summary>The tolerance is small: a message 0.9 s after the last refresh does not refresh.</summary>
    [Fact]
    public void A_message_well_before_one_second_does_not_refresh()
    {
        var logger = ALogger();
        var publishes = CountPublishes(logger);

        logger.Log(AMessage());
        _clock.Advance(TimeSpan.FromMilliseconds(900));
        logger.Log(AMessage());

        Assert.Equal(1, publishes());
        Assert.True(Assert.Single(logger.Devices).IsMeasuring);
    }

    /// <summary>The rate shows three decimals, as its neighbours. It showed "400.38524558175664".</summary>
    [Fact]
    public void The_rate_shows_three_decimals()
    {
        var logger = ALogger();
        logger.Log(AMessage());
        _clock.Advance(TimeSpan.FromSeconds(1));
        logger.Log(AMessage());

        var device = Assert.Single(logger.Devices);
        Assert.Equal(device.SampleRate.ToString("F3", CultureInfo.CurrentCulture), device.SampleRateText);
    }

    /// <summary>A fast stream still refreshes at the message threshold, before a second goes by.</summary>
    [Fact]
    public void The_message_threshold_still_refreshes_before_one_second()
    {
        var logger = ALogger(sampleSize: 3);
        var publishes = CountPublishes(logger);

        for (var i = 0; i < 7; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            logger.Log(AMessage());
        }

        // The first message, then the 4th and the 7th.
        Assert.Equal(3, publishes());
    }

    [Fact]
    public void A_restarted_window_measures_again()
    {
        var logger = ALogger(sampleSize: 1);
        logger.Log(AMessage());
        _clock.Advance(TimeSpan.FromSeconds(2));
        logger.Log(AMessage());
        Assert.False(Assert.Single(logger.Devices).IsMeasuring);

        logger.ToggleEnabledCommand.Execute(null);   // stop
        logger.ToggleEnabledCommand.Execute(null);   // start: a new, empty window
        logger.Log(AMessage());

        Assert.True(Assert.Single(logger.Devices).IsMeasuring);
    }

    /// <summary>
    /// Core allows a latency below zero when the device clock is ahead of the host clock. The cell
    /// says so, and never shows a negative number of milliseconds.
    /// </summary>
    [Theory]
    [InlineData(-1.191, "< 0")]
    [InlineData(-0.0001, "< 0")]
    public void A_latency_below_zero_shows_as_below_zero(double milliseconds, string expected) =>
        Assert.Equal(expected, SummaryLogger.FormatLatency(TimeSpan.FromMilliseconds(milliseconds), isMeasuring: false));

    [Theory]
    [InlineData(0.0)]
    [InlineData(2.5)]
    public void A_latency_of_zero_or_more_shows_in_milliseconds(double milliseconds) =>
        Assert.Equal(
            milliseconds.ToString("F3", CultureInfo.CurrentCulture),
            SummaryLogger.FormatLatency(TimeSpan.FromMilliseconds(milliseconds), isMeasuring: false));

    [Fact]
    public void A_latency_while_measuring_shows_no_figure() =>
        Assert.Equal("—", SummaryLogger.FormatLatency(TimeSpan.FromMilliseconds(-1.191), isMeasuring: true));
}
