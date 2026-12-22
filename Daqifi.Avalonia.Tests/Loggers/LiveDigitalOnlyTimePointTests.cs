using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #817: every live session with analog and digital channels started with a digital-only
/// time point. Up to Core 2.0, Core withheld the analog values of the firmware's short warm-up
/// frame (daqifi-core#351) and still decoded its digital values. So the database got one DI row
/// more than each AI row, and the CSV got a first row with empty analog cells. Core 2.1.0 withholds
/// the warm-up frame's digital values too (daqifi-core#1093). A frame with digital data and no
/// analog values later in the stream is still a digital-only time point, and in a session with
/// analog channels the app publishes no digital sample of it. This is the rule the SD import
/// applies (#800).
/// </summary>
/// <remarks>
/// <para>
/// Every row runs the whole live path: a real Core device decodes the frames
/// (<see cref="CoreDecodingHarness"/>), the app publishes the samples, and a real
/// <see cref="LoggingManager"/> hands them to a real <see cref="DatabaseLogger"/> over a migrated
/// SQLite file and to a real <see cref="PlotLogger"/>. The CSV is the file the production exporter
/// writes.
/// </para>
/// <para>
/// On the app-host collection because <see cref="PlotLogger"/> creates its series through
/// <c>LoggingManager.Instance</c>.
/// </para>
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class LiveDigitalOnlyTimePointTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "qa817-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly PlotLogger _plot;
    private readonly CoreDecodingHarness _harness;

    public LiveDigitalOnlyTimePointTests()
    {
        Daqifi.Desktop.App.InitializeMobile();

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"))
        {
            CurrentMode = LoggingMode.Stream,
            MarshalToUiThread = action => action()
        };
        _writer = new DatabaseLogger(_contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_writer, (Action<Action>)(action => action()));
        _plot = new PlotLogger();
        _manager.AddLogger(_plot);

        _harness = CoreDecodingHarness.Create(analogPorts: 3, digitalPorts: 8);
        // Where the app sends each frame's device message, which ends the frame (#1037).
        _harness.Device.DeviceMessageDispatched = message => _manager.HandleDeviceMessage(_harness.Device, message);
    }

    public void Dispose()
    {
        _harness.Dispose();
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The issue's session: AI0, AI1 and DIO0. The warm-up frame comes first, and one frame in the
    /// middle carries digital data and no analog values. Neither is a time point of the analog
    /// channels, so neither gets a row. Every channel gets one row per analog time point.
    /// </summary>
    [Fact]
    public async Task A_session_with_analog_and_digital_channels_has_equal_row_counts()
    {
        var ai0 = _harness.EnableAnalog(0);
        var ai1 = _harness.EnableAnalog(1);
        var di0 = _harness.EnableDigital(0);
        var framesCoreWithheld = 0;
        _harness.Core.StreamFrameDiscarded += (_, _) => framesCoreWithheld++;
        _harness.Device.InitializeStreaming();

        var session = await Record([ai0, ai1, di0], () =>
        {
            // The warm-up frame: one analog value for two analog channels.
            Feed(0, 1f);
            for (uint period = 1; period <= 20; period++)
            {
                Feed(period, 1f, 2f);
            }

            Feed(21);
            for (uint period = 22; period <= 30; period++)
            {
                Feed(period, 1f, 2f);
            }
        });
        const int analogTimePoints = 29;

        // The premise: Core took the first frame as the warm-up frame.
        Assert.Equal(1, framesCoreWithheld);

        Assert.Equal(
            new Dictionary<string, int> { ["AI0"] = analogTimePoints, ["AI1"] = analogTimePoints, ["DIO0"] = analogTimePoints },
            RowCounts(session));

        var rows = ExportRows(session);
        Assert.Equal(analogTimePoints, rows.Count);
        Assert.All(rows, row => Assert.DoesNotContain(string.Empty, row));

        _plot.DrainPendingSamples();
        Assert.Equal(3, _plot.LoggedPoints.Count);
        Assert.All(_plot.LoggedPoints.Values, points => Assert.Equal(analogTimePoints, points.Count));
    }

    /// <summary>
    /// A gap in front of a digital-only time point still breaks the line (review of PR #823). The
    /// time point publishes no sample, so the next published frame carries the gap mark, and each
    /// series breaks once, in front of that frame.
    /// </summary>
    /// <remarks>
    /// Full frames at periods 0 to 3, then periods 4 and 5 are lost, then a digital-only frame at
    /// period 6 (the gap frame) and full frames at periods 7 and 8.
    /// </remarks>
    [Fact]
    public async Task A_gap_in_front_of_a_digital_only_time_point_breaks_each_line_once()
    {
        var ai0 = _harness.EnableAnalog(0);
        var di0 = _harness.EnableDigital(0);
        var gapsCoreRaised = 0;
        _harness.Core.GapDetected += (_, _) => gapsCoreRaised++;
        _harness.Device.InitializeStreaming();

        var session = await Record([ai0, di0], () =>
        {
            for (uint period = 0; period <= 3; period++)
            {
                Feed(period, 1f);
            }

            Feed(6);
            Feed(7, 1f);
            Feed(8, 1f);
        });

        // The premise: Core found one gap, at the digital-only frame.
        Assert.Equal(1, gapsCoreRaised);
        Assert.Equal(new Dictionary<string, int> { ["AI0"] = 6, ["DIO0"] = 6 }, RowCounts(session));

        _plot.DrainPendingSamples();
        Assert.Equal(2, _plot.LoggedPoints.Count);
        Assert.All(_plot.LoggedPoints.Values, points =>
        {
            Assert.Equal(7, points.Count);
            Assert.Equal(new[] { 4 }, Enumerable.Range(0, points.Count).Where(i => double.IsNaN(points[i].X)));
        });
    }

    /// <summary>
    /// A session with no analog channel is a digital-only session: every frame is a time point and
    /// keeps its digital rows, as before.
    /// </summary>
    [Fact]
    public async Task A_digital_only_session_keeps_every_frame()
    {
        var di0 = _harness.EnableDigital(0);
        var di1 = _harness.EnableDigital(1);
        _harness.Device.InitializeStreaming();

        var session = await Record([di0, di1], () =>
        {
            for (uint period = 0; period < 25; period++)
            {
                Feed(period);
            }
        });

        Assert.Equal(new Dictionary<string, int> { ["DIO0"] = 25, ["DIO1"] = 25 }, RowCounts(session));

        _plot.DrainPendingSamples();
        Assert.Equal(2, _plot.LoggedPoints.Count);
        Assert.All(_plot.LoggedPoints.Values, points => Assert.Equal(25, points.Count));
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>
    /// One logging session over <paramref name="channels"/>, started and stopped the way the phone's
    /// recorder does it, which waits until the writer has committed every sample.
    /// </summary>
    private async Task<LoggingSession> Record(IReadOnlyList<IChannel> channels, Action duringSession)
    {
        var recorder = new LoggingManagerStreamRecorder(
            () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
        Assert.Null(recorder.Start(channels));
        var session = _manager.Session;

        duringSession();

        var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(result.IsSaved, result.Problem);
        return session;
    }

    /// <summary>
    /// Feeds one frame at <paramref name="periods"/> whole sample periods from the start, with
    /// these analog values and digital channels 0 and 1 high.
    /// </summary>
    private void Feed(uint periods, params float[] volts)
    {
        var frame = CoreDecodingHarness.FloatFrame(
            CoreDecodingHarness.FirstCounter + periods * _harness.TicksPerSample, volts);
        frame.DigitalData = ByteString.CopyFrom(0b0000_0011);
        _harness.Core.Feed(frame);
    }

    /// <summary>The number of database rows of each channel of <paramref name="session"/>.</summary>
    private Dictionary<string, int> RowCounts(LoggingSession session)
    {
        using var context = _contexts.CreateDbContext();
        return context.Samples
            .Where(sample => sample.LoggingSessionID == session.ID)
            .GroupBy(sample => sample.ChannelName)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionary(group => group.Key, group => group.Count);
    }

    /// <summary>
    /// Exports <paramref name="session"/> with the production exporter and reads back the data
    /// cells of each row (the time column left out).
    /// </summary>
    private List<string[]> ExportRows(LoggingSession session)
    {
        var path = Path.Combine(_directory, $"session-{session.ID}.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            session, path, exportRelativeTime: false, new Progress<int>(), CancellationToken.None, 0, 1));

        return File.ReadAllLines(path)
            .Where(line => line.Length > 0)
            .Skip(1)
            .Select(line => line.Split(',').Skip(1).ToArray())
            .ToList();
    }
}
