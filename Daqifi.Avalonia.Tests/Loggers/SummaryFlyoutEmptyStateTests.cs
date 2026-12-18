using System.ComponentModel;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #249: with nothing reporting, the lower two thirds of the Log Summary flyout rendered as
/// bare panel. The pane now swaps between the per-device sections and a named empty state on
/// <see cref="SummaryLogger.HasDevices"/>.
///
/// <para>The swap itself is XAML and is verified by the parity-audit capture, not here. When this
/// class was written the view carried no <c>x:DataType</c>, so its <c>IsVisible</c> binding resolved
/// by reflection and no test in this project could see the member name at all; it now declares one
/// (issue #327), and which member each half is gated on is pinned by
/// <c>SummaryFlyoutBindingTests</c>. What was always testable here, and is what these tests pin, is
/// the contract that binding depends on: that the property exists under the exact name the XAML
/// binds, that it agrees with the collection rendered beside it, and above all that it
/// change-notifies on every transition — the last of which no compiler will ever check.</para>
///
/// <para>That last point is the one with teeth. <see cref="SummaryLogger.Devices"/> is an
/// <c>IEnumerable</c> over a list replaced wholesale on each publish rather than an observable
/// collection, so nothing else in the pane would notice the window emptying. Were
/// <c>HasDevices</c> to stop notifying, the flyout would keep whichever half it drew first — an
/// empty state stranded over live per-channel figures, or, after <c>Reset</c>, a table of numbers
/// from a window the user has just discarded. The second is the worse of the two and is the
/// reason <see cref="Reset_returns_to_the_empty_state_and_notifies"/> exists.</para>
/// </summary>
public class SummaryFlyoutEmptyStateTests
{
    private static DeviceMessage AMessageFrom(string deviceName = "Nq1-TEST", string serialNumber = "SN-0001") => new()
    {
        DeviceName = deviceName,
        DeviceSerialNo = serialNumber,
        DeviceStatus = 0,
    };

    /// <summary>
    /// Recording, and republishing on every single device message so a test does not have to send
    /// a thousand of them to see the panel refresh.
    /// </summary>
    private static SummaryLogger ARecordingLogger() => new() { Enabled = true, SampleSize = 1 };

    /// <summary>Records every <c>HasDevices</c> change notification the logger raises.</summary>
    private static List<string> WatchHasDevices(SummaryLogger logger)
    {
        var raised = new List<string>();
        ((INotifyPropertyChanged)logger).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SummaryLogger.HasDevices)) { raised.Add(e.PropertyName!); }
        };
        return raised;
    }

    /// <summary>
    /// The state the flyout is in every time a user opens it with nothing connected — the state
    /// that rendered as bare panel, and the one the capture in this PR shows named.
    /// </summary>
    [Fact]
    public void A_fresh_logger_has_no_devices()
    {
        var logger = new SummaryLogger();

        Assert.Empty(logger.Devices);
        Assert.False(logger.HasDevices);
    }

    [Fact]
    public void The_first_reporting_device_flips_the_flag_and_notifies()
    {
        var logger = ARecordingLogger();
        var raised = WatchHasDevices(logger);

        logger.Log(AMessageFrom());

        Assert.True(logger.HasDevices);
        Assert.Single(logger.Devices);
        Assert.NotEmpty(raised);
    }

    /// <summary>
    /// Reset discards the window, so the sections it was showing go with it. This is the
    /// transition a view could not observe for itself: <c>Devices</c> is handed back a different,
    /// empty list rather than being mutated, and raises no collection change of its own.
    /// </summary>
    [Fact]
    public void Reset_returns_to_the_empty_state_and_notifies()
    {
        var logger = ARecordingLogger();
        logger.Log(AMessageFrom());
        Assert.True(logger.HasDevices);

        var raised = WatchHasDevices(logger);
        logger.ResetCommand.Execute(null);

        Assert.False(logger.HasDevices);
        Assert.Empty(logger.Devices);
        Assert.NotEmpty(raised);
    }

    /// <summary>
    /// Stopping is not resetting. The final publish in <c>Stop</c> is what the user reads the
    /// finished window off, so the sections have to stay — an empty state here would throw away
    /// the figures the moment the toggle was flicked.
    /// </summary>
    [Fact]
    public void Stopping_keeps_the_devices_the_window_finished_with()
    {
        var logger = ARecordingLogger();
        logger.Log(AMessageFrom());

        logger.ToggleEnabledCommand.Execute(null);   // Enabled was true, so this stops it

        Assert.False(logger.Enabled);
        Assert.True(logger.HasDevices);
        Assert.Single(logger.Devices);
    }

    /// <summary>
    /// The flag describes what has been PUBLISHED, not what has been accumulated, because that is
    /// what the sections beside it render, so the two can never contradict each other.
    ///
    /// <para>
    /// The first device message of a window publishes at once (#1154). Before, a device that had
    /// not yet crossed the refresh threshold left the empty state up, and its text said no device
    /// reported while one streamed: ten seconds at 100 Hz with the default 1000 messages. After
    /// that first publish the threshold applies again, so the cadence the user set still holds.
    /// </para>
    /// </summary>
    [Fact]
    public void The_first_message_of_a_window_publishes_at_once_and_later_ones_wait_for_the_threshold()
    {
        // A clock that does not move: since #1182 a second also refreshes, and a slow test host
        // must not turn that into a flaky failure here.
        var logger = new SummaryLogger { Clock = new ManualClock(), Enabled = true, SampleSize = 3 };

        logger.Log(AMessageFrom());

        Assert.True(logger.HasDevices);
        var first = Assert.Single(logger.Devices);

        // The count restarts at that publish: the next two messages wait, the third refreshes.
        logger.Log(AMessageFrom());
        logger.Log(AMessageFrom());

        Assert.Same(first, Assert.Single(logger.Devices));

        logger.Log(AMessageFrom());

        Assert.NotSame(first, Assert.Single(logger.Devices));
    }

    /// <summary>
    /// After a restart the window is empty again, so its first message publishes at once too.
    /// </summary>
    [Fact]
    public void A_restarted_window_publishes_its_first_message_at_once()
    {
        var logger = new SummaryLogger { Enabled = true, SampleSize = 1000 };
        logger.Log(AMessageFrom());
        logger.ToggleEnabledCommand.Execute(null);   // stop
        logger.ToggleEnabledCommand.Execute(null);   // start: a new, empty window
        Assert.False(logger.HasDevices);

        logger.Log(AMessageFrom());

        Assert.True(logger.HasDevices);
    }

    /// <summary>
    /// #1154. Status is off by default, and while it is off the logger admits no sample, so no
    /// device can report. The empty state must say that and point at the switch, not tell a user
    /// whose board streams to wait for it to stream.
    /// </summary>
    [Fact]
    public void A_stopped_logger_says_it_is_stopped_and_how_to_start_it()
    {
        var logger = new SummaryLogger();

        Assert.False(logger.Enabled);
        Assert.Equal("SUMMARY STOPPED", logger.EmptyStateTitle);
        Assert.Equal("Turn on Status above to count samples, rates and latencies.", logger.EmptyStateBody);
    }

    /// <summary>
    /// A stopped logger drops what a streaming device sends, so its empty state stays the stopped
    /// one and never claims that no device reports.
    /// </summary>
    [Fact]
    public void A_stopped_logger_keeps_the_stopped_text_while_a_device_streams()
    {
        var logger = new SummaryLogger { SampleSize = 1 };

        logger.Log(AMessageFrom());

        Assert.False(logger.HasDevices);
        Assert.Equal("SUMMARY STOPPED", logger.EmptyStateTitle);
    }

    [Fact]
    public void A_running_logger_with_nothing_reporting_says_no_devices_report()
    {
        var logger = new SummaryLogger();
        logger.ToggleEnabledCommand.Execute(null);

        Assert.True(logger.Enabled);
        Assert.False(logger.HasDevices);
        Assert.Equal("NO DEVICES REPORTING", logger.EmptyStateTitle);
        Assert.Equal(
            "Sample counts, rates and latencies appear here once a connected device starts streaming.",
            logger.EmptyStateBody);
    }

    /// <summary>
    /// The text is computed, so the view sees a change only if the logger raises one. Every path
    /// that moves <c>Enabled</c> — Status on, Status off, Reset — must raise both.
    /// </summary>
    [Fact]
    public void Every_status_change_notifies_the_empty_state_text()
    {
        var logger = new SummaryLogger();
        logger.Log(AMessageFrom());
        var raised = new List<string?>();
        ((INotifyPropertyChanged)logger).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        logger.ToggleEnabledCommand.Execute(null);   // start
        Assert.Contains(nameof(SummaryLogger.EmptyStateTitle), raised);
        Assert.Contains(nameof(SummaryLogger.EmptyStateBody), raised);
        Assert.Equal("NO DEVICES REPORTING", logger.EmptyStateTitle);

        raised.Clear();
        logger.ToggleEnabledCommand.Execute(null);   // stop
        Assert.Contains(nameof(SummaryLogger.EmptyStateTitle), raised);
        Assert.Contains(nameof(SummaryLogger.EmptyStateBody), raised);
        Assert.Equal("SUMMARY STOPPED", logger.EmptyStateTitle);

        logger.ToggleEnabledCommand.Execute(null);   // start again, so Reset has something to stop
        raised.Clear();
        logger.ResetCommand.Execute(null);
        Assert.Contains(nameof(SummaryLogger.EmptyStateTitle), raised);
        Assert.Contains(nameof(SummaryLogger.EmptyStateBody), raised);
        Assert.Equal("SUMMARY STOPPED", logger.EmptyStateTitle);
    }

    /// <summary>
    /// Two boards get two sections, not one merged row — the same per-device split the rest of
    /// this logger is built around, restated here because it is what makes the list worth swapping
    /// in at all.
    /// </summary>
    [Fact]
    public void Two_reporting_devices_produce_two_sections()
    {
        var logger = ARecordingLogger();

        // Two boards: each has its own serial. One serial is one board (#955).
        logger.Log(AMessageFrom("Nq1-AAAA", "SN-AAAA"));
        logger.Log(AMessageFrom("Nq1-BBBB", "SN-BBBB"));

        Assert.True(logger.HasDevices);
        Assert.Collection(
            logger.Devices,
            first => Assert.Equal("Nq1-AAAA", first.Name),
            second => Assert.Equal("Nq1-BBBB", second.Name));
    }
}
