using System.Reflection;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using OxyPlot.Series;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// A long recording opens from a part of its rows, so that it opens fast. The two viewers then read every
/// row, and a pulse of one sample shows on the plot.
/// </summary>
public sealed class EverySampleReadTests(EverySampleReadTests.LongSession session)
    : IClassFixture<EverySampleReadTests.LongSession>
{
    private static readonly long Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly (string, string) Analog = ("S1", "AI0");
    private static readonly (string, string) Digital = ("S1", "DIO0");

    /// <summary>300 s of one analog and one digital channel at 1 kHz: 600,000 rows. Each seek of the fast load
    /// reads 50 of the 100 samples of its part, and each pulse is one sample in the other 50.</summary>
    public sealed class LongSession : IDisposable
    {
        public const int Samples = 300_000;
        public static readonly int[] Pulses = [.. Enumerable.Range(0, 20).Select(i => 15_000 * i + 7_075)];

        /// <summary>The mean of all samples of the analog channel.</summary>
        public static readonly double AnalogMean = Enumerable.Range(0, Samples).Average(AnalogValue);

        public static double AnalogValue(int i) => Pulses.Contains(i) ? 6.0 : 1.01 + i % 9 * 0.01;

        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "every-sample-" + Guid.NewGuid().ToString("N"));

        public LongSession()
        {
            Directory.CreateDirectory(_directory);
            Database = CreateDatabase(_directory);
            var pulses = Pulses.ToHashSet();
            Insert(Database, 1, 1000, Enumerable.Range(0, Samples).SelectMany(i => new[]
            {
                (Analog, Start + i * 10_000L, AnalogValue(i)),
                (Digital, Start + i * 10_000L, pulses.Contains(i) ? 1.0 : 0)
            }));
        }

        public string Database { get; }

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// The phone lines up with a pulse that its first picture misses. It does so only after the read of every sample,
    /// and to the millisecond, although it draws parts of 200 ms.
    /// </summary>
    [Fact]
    public async Task The_phone_lines_up_only_after_the_read_of_every_sample()
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            File.Copy(session.Database, path);
            Insert(path, 2, 1000, Enumerable.Range(0, 5000).Select(i => (Analog, Start + i * 10_000L, i == 3000 ? 6.0 : 1.01 + i % 9 * 0.01)));
            var (viewer, readEverySample) = OpenPhoneViewer(path);
            viewer.IsViewerRefining = true;
            await viewer.CompareWithCommand.ExecuteAsync(new LoggingSession(2, "Session 2").AsStored(path));
            ZoomPhone(viewer, 5000, 10_000);
            Assert.False(viewer.Comparison.LineUpCommand.CanExecute(null));

            readEverySample().Draw();
            viewer.IsViewerRefining = false;

            Assert.True(viewer.Comparison.LineUpCommand.CanExecute(null));
            await viewer.Comparison.LineUpCommand.ExecuteAsync(null);
            Assert.Equal(4.075, double.Parse(viewer.Comparison.ComparisonShiftText, System.Globalization.CultureInfo.CurrentCulture), 0.002);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// The phone drew the line between the lowest and the highest sample of each part of 200 ms at any zoom. A zoom to 50 ms
    /// showed one straight line, where the recording goes up and down all the time.
    /// </summary>
    [Fact]
    public async Task A_zoom_on_the_phone_shows_every_sample_of_the_range_and_keeps_the_rest_for_a_pan()
    {
        var (viewer, readEverySample) = OpenPhoneViewer(session.Database);
        var line = viewer.ViewerChannels.First(channel => channel.ChannelName == "AI0").ActualSeries;
        // The user can zoom before the read of every sample ends.
        ZoomPhone(viewer, 100_000, 100_050);
        viewer.OnViewerSettled();
        await viewer.ViewerDetailRead;
        viewer.ShowEverySample(readEverySample());
        await viewer.ViewerDetailRead;

        AssertHasEverySample(100_000, 100_050);
        Assert.False(viewer.IsViewerRefining);
        var all = Drawn(line);
        Assert.Equal((0, LongSession.Samples - 1), (all[0].X, all[^1].X));
        Assert.Equal(all.Select(point => point.X).Order(), all.Select(point => point.X));
        AssertPulses(LongSession.Pulses, all, shown: true);
        var item = viewer.ViewerChannels.First(channel => channel.ActualSeries == line);
        var stats = ((IComparedPlot)viewer).StatsOf(item, 100_000, 100_050);
        Assert.Equal(Enumerable.Range(100_000, 51).Average(LongSession.AnalogValue), stats.Mean, 9);

        ZoomPhone(viewer, 200_000, 200_100);
        viewer.OnViewerSettled();
        await viewer.ViewerDetailRead;
        AssertHasEverySample(200_000, 200_100);
        Assert.True(Within(100_000, 100_050).Count < 5);

        ZoomPhone(viewer, 0, 300_000);
        viewer.OnViewerSettled();
        await viewer.ViewerDetailRead;
        Assert.True(Within(200_000, 200_100).Count < 5);

        // A closed viewer forgets a read that still runs.
        ZoomPhone(viewer, 100_000, 100_050);
        viewer.OnViewerSettled();
        var running = viewer.ViewerDetailRead;
        viewer.CloseViewerCommand.Execute(null);
        await running;
        Assert.False(viewer.IsViewerRefining);

        List<DataPoint> Within(double from, double to) => Drawn(line).FindAll(point => point.X >= from && point.X <= to);

        void AssertHasEverySample(int from, int to)
        {
            var visible = Within(from, to);
            Assert.Equal(Enumerable.Range(from, to - from + 1).Select(i => new DataPoint(i, LongSession.AnalogValue(i))), visible);
        }
    }

    /// <summary>The user zooms elsewhere and comes back before the read of the other range ends.</summary>
    [Fact]
    public async Task A_late_read_on_the_phone_does_not_replace_the_range_that_shows_again()
    {
        using var contexts = new HeldContexts(session.Database);
        contexts.LetGo();
        var (viewer, readEverySample) = OpenPhoneViewer(session.Database, contexts);
        ZoomPhone(viewer, 100_000, 100_050);
        viewer.ShowEverySample(readEverySample());
        await viewer.ViewerDetailRead;

        contexts.Hold();
        ZoomPhone(viewer, 200_000, 200_050);
        viewer.OnViewerSettled();
        var late = viewer.ViewerDetailRead;
        Assert.True(viewer.IsViewerRefining);
        ZoomPhone(viewer, 100_000, 100_050);
        viewer.OnViewerSettled();
        Assert.False(viewer.IsViewerRefining);
        contexts.LetGo();
        await late;

        var line = viewer.ViewerChannels.First(channel => channel.ChannelName == "AI0").ActualSeries;
        Assert.Equal(51, Drawn(line).Count(point => point.X is >= 100_000 and <= 100_050));
        Assert.False(viewer.IsViewerRefining);
    }

    [Fact]
    public async Task A_zoom_on_the_phone_shows_every_sample_of_the_compared_session_too()
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            File.Copy(session.Database, path);
            Insert(path, 2, 1000, Enumerable.Range(0, LongSession.Samples).Select(i => (Analog, Start + i * 10_000L, 2 + i % 7 * 0.01)));
            // The two recordings are read at the same time, and one thread draws both, as in the app.
            using var ui = new SerialTestUi();
            await await ui.Get(() => CompareAndZoom(path));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }

        async Task CompareAndZoom(string path)
        {
            await Task.Yield(); // the limit of the test thread is for the start only
            var (viewer, readEverySample) = OpenPhoneViewer(path);
            await viewer.CompareWithCommand.ExecuteAsync(new LoggingSession(2, "Session 2").AsStored(path));
            viewer.ShowEverySample(readEverySample());
            var compared = viewer.SessionPlotModel!.Series.OfType<ChannelLineSeries>().Single(line => line.Under is not null && ((ValueTuple<string, string>)line.Under.Tag) == Analog);
            await Eventually.True(() => !viewer.Comparison.IsReadingComparison, "the compared session was not read");
            Assert.True(Within().Count < 5);

            ZoomPhone(viewer, 100_000, 100_050);
            viewer.OnViewerSettled();
            await viewer.ViewerDetailRead;
            await Eventually.True(() => !viewer.Comparison.IsReadingComparison, "the samples of the zoom were not read");

            Assert.Equal(Enumerable.Range(100_000, 51).Select(i => new DataPoint(i, 2 + i % 7 * 0.01)), Within());
            var change = viewer.ViewerChannels.First(channel => channel.ChannelName == "AI0").Change;
            Assert.Equal(Enumerable.Range(100_000, 51).Average(i => 2 + i % 7 * 0.01), change!.Compared.Mean, 9);
            Assert.Equal(Enumerable.Range(100_000, 51).Average(LongSession.AnalogValue), change.Open.Mean, 9);

            List<DataPoint> Within() => Drawn(compared).FindAll(point => point.X is >= 100_000 and <= 100_050);
        }
    }

    /// <summary>The line of a compared recording goes the same way, and keeps the breaks at the gaps.</summary>
    [Fact]
    public void A_part_with_every_sample_goes_into_a_line_with_its_gaps()
    {
        DataPoint P(double x) => new(x, x);
        List<DataPoint> line = [P(0), P(10), DataPoint.Undefined, P(50), P(60), DataPoint.Undefined, P(90), P(100)];
        ComparedRecording.Detail Every(params double[] times) => new(0, 0, new(new() { [Analog] = [.. times.Select(P)] }, new(), []));

        Assert.Equal([P(0), P(10), DataPoint.Undefined, P(51), P(52), P(60), DataPoint.Undefined, P(90), P(100)], Fix(Every(51, 52).Into(line, Analog)));
        Assert.Equal([P(0), P(10), DataPoint.Undefined, P(50), P(55), P(60), DataPoint.Undefined, P(90), P(100)], Every(50, 55, 60).Into(line, Analog));
        Assert.Equal([P(0), P(1), P(2), P(10), DataPoint.Undefined, P(50), P(60), DataPoint.Undefined, P(90), P(100)], Every(0, 1, 2).Into(line, Analog));
        Assert.Equal([.. line[..7], P(95), P(100)], Every(95, 100).Into(line, Analog));
        Assert.Same(line, Every().Into(line, Analog));

        static List<DataPoint> Fix(List<DataPoint> points) => points.FindAll(point => point.X != 50);
    }

    private static (LoggedSessionsMobileViewModel Viewer, Func<LoggedSessionsMobileViewModel.EverySample> ReadEverySample) OpenPhoneViewer(
        string path, IDbContextFactory<LoggingContext>? contexts = null)
    {
        var repository = new SessionDataRepository(contexts ?? TestDatabase.Contexts(path), new RecordingAppLogger());
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });
        typeof(LoggedSessionsMobileViewModel).GetField("_repository", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(viewer, repository);
        var opened = Stored(path);
        var built = viewer.BuildSessionPlot(repository, opened, CancellationToken.None)!.Value;
        foreach (var channel in built.channels) { viewer.ViewerChannels.Add(channel); }
        viewer.SessionPlotModel = built.model;
        typeof(LoggedSessionsMobileViewModel).GetField("_viewerOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(viewer, built.firstTime);
        viewer.OpenForComparison(opened, built.model, isExact: false);
        return (viewer, () => LoggedSessionsMobileViewModel.ReadEverySample(repository, opened, built.sampledFrom!.Value, built.model,
            built.model.Series.OfType<ChannelLineSeries>().Where(line => line.Under is null), CancellationToken.None)!);
    }

    private static void ZoomPhone(LoggedSessionsMobileViewModel viewer, double from, double to)
    {
        viewer.SessionPlotModel!.Axes.First(axis => axis.Key == PlotModelFactory.TIME_AXIS_KEY).Zoom(from, to);
        ((IPlotModel)viewer.SessionPlotModel).Update(true);
    }

    [Fact]
    public async Task The_desktop_plot_shows_each_pulse_after_the_read_of_every_sample()
    {
        using var contexts = new HeldContexts(session.Database);
        using var logger = OpenOnDesktop(contexts);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: false);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: false);
        Assert.True(logger.IsRefiningData);
        // Nothing lines up with a pulse that the plot does not show yet.
        Assert.False(logger.Comparison.LineUpCommand.CanExecute(null));

        contexts.LetGo();
        await ReadEnds(logger);

        Assert.True(logger.Comparison.LineUpCommand.CanExecute(null));
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: true);
        AssertPulses(LongSession.Pulses, Drawn(logger.MinimapPlotModel.Series.OfType<LineSeries>().First()), shown: true);
        Assert.Equal(string.Empty, logger.PlotModel.Subtitle);

        // The statistics have the pulse, and a mean of all samples: not of the lowest and highest of each part.
        var stats = StatsOf(logger, "AI0");
        Assert.Equal(6.0, stats.Max);
        Assert.Equal(LongSession.AnalogMean, stats.Mean, 6);
        Assert.False(stats.IsExact);
    }

    [Fact]
    public async Task A_zoom_on_the_desktop_shows_each_pulse_at_once_and_then_with_every_sample_next_to_it()
    {
        using var contexts = new HeldContexts(session.Database);
        using var logger = OpenOnDesktop(contexts);
        contexts.LetGo();
        await ReadEnds(logger);
        double from = 7_000, to = 23_000;
        var inView = LongSession.Pulses.Where(p => p >= from && p <= to).ToArray();
        Assert.Equal(2, inView.Length);

        contexts.Hold();
        Zoom(logger, from, to);
        AssertPulses(inView, Points(logger.PlotModel, Analog), shown: true);
        Assert.True(logger.IsRefiningData);

        contexts.LetGo();
        await ReadEnds(logger);

        foreach (var channel in new[] { Analog, Digital })
        {
            var points = Points(logger.PlotModel, channel);
            AssertPulses(inView, points, shown: true);
            // The held value of a digital pulse ends at the next part of 8 samples, not at the next of 100.
            Assert.All(inView, p => Assert.Contains(points, point => point.X > p && point.X <= p + 9 && point.Y < 2));
        }
    }

    /// <summary>A zoom also reads a little next to the visible range. A pulse there is not in the mean.</summary>
    [Theory]
    [InlineData(1, 6_000, false)]
    [InlineData(0, 6_000, true)]
    [InlineData(-1, 6_000, true)]
    [InlineData(1, 200_000, false)] // so wide that the zoom reads only the parts at its ends
    public async Task The_visible_mean_has_only_the_visible_samples(int startsAfterPulse, int width, bool hasPulse)
    {
        using var contexts = new HeldContexts(session.Database);
        using var logger = OpenOnDesktop(contexts);
        contexts.LetGo();
        await ReadEnds(logger);
        double from = LongSession.Pulses[0] + startsAfterPulse, to = from + width;

        Zoom(logger, from, to);
        await ReadEnds(logger);

        var stats = StatsOf(logger, "AI0");
        var visible = Enumerable.Range((int)from, width + 1).Select(LongSession.AnalogValue).ToList();
        if (width < 10_000) { Assert.Equal(hasPulse ? 6.0 : 1.09, stats.Max, 9); }
        Assert.Equal(visible.Average(), stats.Mean, 9);
    }

    /// <summary>
    /// A pulse in the range, next to its start or its end, and a higher one just outside the range. Both can
    /// be in one part of the read, and that part has only one highest point.
    /// </summary>
    [Theory]
    [InlineData(50_000, 55_000, 49_999, 50_000)]
    [InlineData(50_000, 59_000, 49_999, 50_001)]
    [InlineData(50_000, 55_000, 55_001, 55_000)]
    [InlineData(50_000, 250_000, 49_999, 50_010)]
    [InlineData(50_000, 250_000, 49_999, 50_000)]
    [InlineData(50_000, 250_000, 250_001, 249_990)]
    [InlineData(50_000, 250_000, 250_001, 250_000)]
    [InlineData(1_000, 309_000, 999, 1_001)]
    public async Task A_higher_pulse_outside_the_zoom_does_not_hide_one_inside_it(int from, int to, int outside, int inside)
    {
        double Value(int i) => i == outside ? 6 : i == inside ? 5 : 1;
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = CreateDatabase(directory);
            Insert(path, 1, 1000, Enumerable.Range(0, 310_000).Select(i => (Analog, Start + i * 10_000L, Value(i))));
            using var contexts = new HeldContexts(path);
            using var logger = OpenOnDesktop(contexts, path);
            contexts.LetGo();
            await ReadEnds(logger);

            Zoom(logger, from, to);
            await ReadEnds(logger);

            var points = Points(logger.PlotModel, Analog);
            Assert.Contains(points, p => p.X == inside && p.Y == 5);
            Assert.Equal(points.OrderBy(p => p.X).Select(p => p.X), points.Select(p => p.X));
            var stats = StatsOf(logger, "AI0");
            Assert.Equal(5, stats.Max);
            Assert.Equal(Enumerable.Range(from, to - from + 1).Average(Value), stats.Mean, 9);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// An SD log can have two readings of a channel with one timestamp. The fast load keeps the first, also
    /// when it reads every row, as it does with these 120,000.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pulse_with_the_timestamp_of_the_sample_before_it_shows(bool sameTime)
    {
        const int pulse = 110_001;
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = CreateDatabase(directory);
            Insert(path, 1, 1000, Enumerable.Range(0, 120_000).Select(i =>
                (Analog, Start + (sameTime && i == pulse ? i - 1 : i) * 10_000L, i == pulse ? 6.0 : 1.0)));
            using var contexts = new HeldContexts(path);
            using var logger = OpenOnDesktop(contexts, path);
            contexts.LetGo();
            await ReadEnds(logger);
            Assert.Contains(Points(logger.PlotModel, Analog), p => p.Y == 6);
            Assert.Equal(6, StatsOf(logger, "AI0").Max);

            var (model, draw) = OpenOnPhone(path);
            draw!();
            Assert.Contains(Points(model, Analog), p => p.Y == 6);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void The_phone_plot_shows_each_pulse_after_the_read_of_every_sample()
    {
        var (model, draw) = OpenOnPhone(session.Database);
        AssertPulses(LongSession.Pulses, Points(model, Analog), shown: false);
        var before = Points(model, Analog).Count;
        // A few thousand, or the first picture of a long session of 16 inputs holds the app for seconds.
        Assert.InRange(before, 1000, 3100);
        draw!();

        AssertPulses(LongSession.Pulses, Points(model, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(model, Digital), shown: true);
        // The phone draws about as many points as before, so a pan stays as fast.
        Assert.InRange(Points(model, Analog).Count, 1, 3100);
    }

    [Fact]
    public async Task A_plot_that_is_cleared_stays_empty_and_a_purge_waits_for_the_read()
    {
        using var contexts = new HeldContexts(session.Database);
        using var logger = OpenOnDesktop(contexts);
        logger.ClearPlot();
        Assert.False(logger.IsRefiningData);
        contexts.LetGo();
        await EnvelopeRead(logger);
        Assert.Empty(logger.PlotModel.Series);

        contexts.Hold();
        using var purged = OpenOnDesktop(contexts);
        contexts.LetGo();
        purged.SuspendConsumer();
        Assert.True(EnvelopeRead(purged).IsCompleted);
        purged.ResumeConsumer();

        // The purge can fail, and the session is then still open: the plot must not say that it is complete.
        await ReadEnds(purged);
        // On a slow test machine, the read can end before the purge stops it.
        var stopped = await EnvelopeRead(purged) is null;
        Assert.Equal(stopped, purged.PlotModel.Subtitle.Contains("Short pulses can be missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_recording_opened_again_during_the_read_shows_each_pulse()
    {
        using var contexts = new HeldContexts(session.Database);
        using var logger = OpenOnDesktop(contexts);
        var first = EnvelopeRead(logger);
        contexts.Open(() => logger.DisplayLoggingSession(new LoggingSession(1, "Session 1").AsStored(session.Database)));
        contexts.LetGo();
        Assert.Null(await first);
        await ReadEnds(logger);

        Assert.Equal(2, logger.PlotModel.Series.Count);
        Assert.Equal(2, logger.MinimapPlotModel.Series.Count);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: true);
        Assert.Equal(string.Empty, logger.PlotModel.Subtitle);
    }

    /// <summary>
    /// The first part of the recording opens and the read of the rest fails, for example on a damaged
    /// database. The plot must not say "Loading full dataset..." for ever, and must say what it shows.
    /// </summary>
    [Fact]
    public void A_recording_whose_rest_cannot_be_read_says_that_the_plot_has_only_its_start()
    {
        DatabaseLogger? opened = null;
        using var logger = opened = new DatabaseLogger(
            new FailingContexts(session.Database, () => opened?.IsSessionOpen == true));

        logger.DisplayLoggingSession(Stored(session.Database));

        Assert.True(logger.HasSessionData);
        Assert.Equal("\nOnly the start of this session could be read. Open it again.", logger.PlotModel.Subtitle);
    }

    /// <summary>
    /// Another window deletes the recording and stores a new one at its ID (#1385) while the app reads every
    /// sample: before the read opens its first connection, its second one, and the one that looks for it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_recording_that_is_replaced_during_the_read_leaves_the_plot(int beforeConnection)
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            File.Copy(session.Database, path);
            using var contexts = new HeldContexts(path);
            var connections = 0;
            var replaced = false;
            contexts.BeforeConnection = () =>
            {
                if (Interlocked.Increment(ref connections) != beforeConnection) { return; }

                Replace(path);
                replaced = true;
            };
            using var logger = OpenOnDesktop(contexts, path);
            var gone = new List<int>();
            logger.RecordingGone += gone.Add;
            Assert.NotEmpty(logger.PlotModel.Series);

            contexts.LetGo();
            await ReadEnds(logger);

            Assert.True(replaced);
            Assert.Equal([1], gone);
            Assert.Null(logger.CurrentSession);
            Assert.Empty(logger.PlotModel.Series);
            Assert.False(logger.HasSessionData);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void The_phone_does_not_draw_a_recording_that_was_replaced_during_the_read()
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            File.Copy(session.Database, path);
            var (_, draw) = OpenOnPhone(path, beforeRead: () => Replace(path));
            Assert.Null(draw);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>A recording that runs writes to the same database while the app reads a finished one.</summary>
    [Fact]
    public async Task The_read_and_a_recording_that_runs_do_not_stop_each_other()
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.db");
            File.Copy(session.Database, path);
            var repository = new SessionDataRepository(TestDatabase.Contexts(path), new RecordingAppLogger());
            var read = Task.Run(() => repository.LoadEnvelope(Stored(path), new DateTime(Start),
                new Dictionary<(string, string), bool> { [Analog] = false, [Digital] = true }, 3000, CancellationToken.None));

            var recorded = 1;
            do
            {
                recorded++;
                Insert(path, recorded, 1000, [(Analog, Start + recorded, 1.0)]);
            }
            while (!read.IsCompleted);

            var envelope = (await read)!;
            AssertPulses(LongSession.Pulses, envelope.Points[Analog], shown: true);
            AssertPulses(LongSession.Pulses, envelope.Points[Digital], shown: true);
            using var context = TestDatabase.Contexts(path).CreateDbContext();
            Assert.Equal(recorded - 1, context.Samples.Count(s => s.LoggingSessionID > 1));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void A_cancelled_read_stops()
    {
        var repository = new SessionDataRepository(TestDatabase.Contexts(session.Database), new RecordingAppLogger());
        Assert.Throws<OperationCanceledException>(() => repository.LoadEnvelope(
            Stored(session.Database), new DateTime(Start), new Dictionary<(string, string), bool> { [Analog] = false }, 3000, new CancellationToken(true)));
    }

    /// <summary>
    /// The user leaves the page while the phone reads. The capture check <c>session-viewer-closes-on-leave</c>
    /// has the ways to leave; this has what each of them does. A read that goes on would wait here for a UI
    /// thread to draw on, which this process does not have.
    /// </summary>
    [Fact]
    public async Task The_phone_stops_the_read_when_the_user_leaves_the_page()
    {
        using var contexts = new HeldContexts(session.Database);
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });
        typeof(LoggedSessionsMobileViewModel).GetField("_repository", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewer, new SessionDataRepository(contexts, new RecordingAppLogger()));
        viewer.SetViewVisible(true);
        var read = viewer.ViewSessionCommand.ExecuteAsync(Stored(session.Database));
        Assert.True(viewer.IsViewerOpen);

        viewer.SetViewVisible(false);
        contexts.LetGo();

        await read.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(viewer.IsViewerOpen);
        Assert.Null(viewer.SessionPlotModel);
    }

    /// <summary>Random sessions, each compared with a plain search of all its rows.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Each_part_keeps_its_lowest_and_its_highest_sample_and_the_gaps_are_those_of_all_samples(int seed)
    {
        var random = new Random(seed);
        var directory = Directory.CreateTempSubdirectory("daqifi-every-sample-").FullName;
        try
        {
            var path = CreateDatabase(directory);
            var channels = new[] { ("S1", "AI0"), ("S1", "DIO0"), ("S2", "AI0") };
            var rows = new List<((string, string) Channel, long Ticks, double Value)>();
            foreach (var channel in channels)
            {
                var ticks = Start + random.Next(0, 50_000);
                for (var i = 0; i < 4_000; i++)
                {
                    rows.Add((channel, ticks, channel.Item2 == "DIO0" ? random.Next(0, 40) / 39 : random.NextDouble()));
                    ticks += 10_000 * (random.Next(0, 300) == 0 ? random.Next(2, 90) : 1) + random.Next(-900, 900);
                }
            }

            Insert(path, 1, 1000, rows.OrderBy(r => r.Ticks));
            var contexts = TestDatabase.Contexts(path);
            var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
            const int parts = 137;
            var envelope = repository.LoadEnvelope(
                Stored(path), new DateTime(Start), channels.ToDictionary(c => c, c => c.Item2 == "DIO0"), parts, CancellationToken.None)!;

            var all = channels.ToDictionary(c => c, c => rows.Where(r => r.Channel == c)
                .Select(r => new DataPoint((r.Ticks - Start) / 10000.0, r.Value)).ToList());
            var gapsOfAll = LoggedPlotGaps.Find(all, new Dictionary<string, int> { ["S1"] = 1000, ["S2"] = 1000 });
            var partTicks = (rows.Max(r => r.Ticks) - Start) / parts + 1;
            foreach (var channel in channels)
            {
                var points = envelope.Points[channel];
                Assert.Equal(points.OrderBy(p => p.X), points);
                Assert.Subset(all[channel].ToHashSet(), points.ToHashSet());
                Assert.Equal(all[channel][0], points[0]);
                Assert.Equal(all[channel][^1], points[^1]);
                foreach (var part in all[channel].GroupBy(p => (long)Math.Round(p.X * 10000) / partTicks))
                {
                    var kept = points.Where(p => (long)Math.Round(p.X * 10000) / partTicks == part.Key).ToList();
                    Assert.InRange(kept.Count, 1, 5);
                    Assert.Equal(part.Min(p => p.Y), kept.Min(p => p.Y));
                    Assert.Equal(part.Max(p => p.Y), kept.Max(p => p.Y));
                    // A digital line holds its last point, so it must end on the value that the signal ended on.
                    if (channel.Item2 == "DIO0") { Assert.Equal(part.Last().Y, kept[^1].Y); }
                }

                var breaks = gapsOfAll.Apply(channel, all[channel]);
                Assert.Contains(breaks, p => double.IsNaN(p.X));
                Assert.Equal(breaks, envelope.Gaps.Apply(channel, all[channel]));
            }
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>Opens the first picture. The read of every sample waits until <paramref name="contexts"/> lets it go.</summary>
    private DatabaseLogger OpenOnDesktop(HeldContexts contexts, string? path = null)
    {
        var logger = new DatabaseLogger(contexts);
        contexts.Open(() => logger.DisplayLoggingSession(Stored(path ?? session.Database)));
        return logger;
    }

    /// <summary>The first picture of the phone, and the change that the read of every sample makes to it.</summary>
    private static (PlotModel Model, Action? Draw) OpenOnPhone(string path, Action? beforeRead = null)
    {
        var repository = new SessionDataRepository(TestDatabase.Contexts(path), new RecordingAppLogger());
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });
        var opened = Stored(path);
        var built = viewer.BuildSessionPlot(repository, opened, CancellationToken.None)!.Value;
        beforeRead?.Invoke();
        return (built.model, LoggedSessionsMobileViewModel.ReadEverySample(
            repository, opened, built.sampledFrom!.Value, built.model, built.model.Series.OfType<ChannelLineSeries>(), CancellationToken.None)?.Draw);
    }

    private static LoggingSession Stored(string path) => new LoggingSession(1, "Session 1").AsStored(path);

    private static void Replace(string path)
    {
        using (var connection = new SqliteConnection(TestDatabase.ConnectionString(path)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Samples WHERE LoggingSessionID = 1; " +
                "DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = 1; DELETE FROM Sessions WHERE ID = 1";
            command.ExecuteNonQuery();
        }

        Insert(path, 1, 1000, Enumerable.Range(0, 10).Select(i => (Analog, Start + i * 10_000L, 3.0)));
    }

    private static void Zoom(DatabaseLogger logger, double from, double to)
    {
        logger.PlotModel.Axes.First(a => a.Key == PlotModelFactory.TIME_AXIS_KEY).Zoom(from, to);
        ((IPlotModel)logger.PlotModel).Update(true);
        typeof(DatabaseLogger).GetMethod("UpdateMainPlotViewport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(logger, [true]);
    }

    private static VisibleRangeStats StatsOf(DatabaseLogger logger, string channel)
    {
        ((IPlotModel)logger.PlotModel).Update(true);
        logger.RefreshVisibleRangeStats();
        return logger.LegendItems.Single(item => item.ChannelName == channel).VisibleStats;
    }

    private static Task ReadEnds(DatabaseLogger logger) =>
        Eventually.True(() => !logger.IsRefiningData, "The read of the samples did not finish.");

    private static Task<SessionDataRepository.SampleEnvelope?> EnvelopeRead(DatabaseLogger logger) =>
        (Task<SessionDataRepository.SampleEnvelope?>)typeof(DatabaseLogger)
            .GetField("_envelopeRead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(logger)!;

    /// <summary>
    /// The contexts of a database, where a background read waits for its connection until the test lets it
    /// go. So a test sees the plot as it is before that read, and there is no race with it.
    /// </summary>
    private sealed class HeldContexts(string path) : IDbContextFactory<LoggingContext>, IDisposable
    {
        private readonly ManualResetEventSlim _letGo = new();
        private readonly ThreadLocal<bool> _isOpening = new();

        /// <summary>Runs before each connection of a background read.</summary>
        public Action? BeforeConnection { get; set; }

        /// <summary>Runs <paramref name="open"/>, whose own reads on this thread do not wait.</summary>
        public void Open(Action open)
        {
            _isOpening.Value = true;
            try { open(); }
            finally { _isOpening.Value = false; }
        }

        public void Hold() => _letGo.Reset();

        public void LetGo() => _letGo.Set();

        public LoggingContext CreateDbContext()
        {
            if (!_isOpening.Value)
            {
                _letGo.Wait(TimeSpan.FromSeconds(60));
                BeforeConnection?.Invoke();
            }

            return TestDatabase.Contexts(path).CreateDbContext();
        }

        // A test that failed can have a read that still waits.
        public void Dispose() => _letGo.Set();
    }

    /// <summary>A database that cannot be read while <paramref name="fails"/> is true.</summary>
    private sealed class FailingContexts(string path, Func<bool> fails) : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            fails() ? throw new IOException("The disk could not be read.") : TestDatabase.Contexts(path).CreateDbContext();
    }

    private static List<DataPoint> Points(PlotModel model, (string, string) channel) =>
        Drawn(model.Series.OfType<LineSeries>().Single(s => channel.Equals(s.Tag)));

    private static List<DataPoint> Drawn(LineSeries series) => [.. (IEnumerable<DataPoint>)series.ItemsSource];

    private static void AssertPulses(int[] pulses, List<DataPoint> points, bool shown)
    {
        // 6 V, or the digital 1: the analog signal is between 1.01 V and 1.09 V.
        var high = points.Where(p => p.Y > 5 || p.Y == 1).Select(p => p.X).ToHashSet();
        var drawn = pulses.Count(p => high.Contains(p));
        Assert.Equal(shown ? pulses.Length : 0, drawn);
    }

    private static string CreateDatabase(string directory)
    {
        var path = Path.Combine(directory, "test.db");
        using var context = TestDatabase.Contexts(path).CreateDbContext();
        context.Database.Migrate();
        return path;
    }

    private static void Insert(string path, int sessionId, int hz, IEnumerable<((string Serial, string Name) Channel, long Ticks, double Value)> rows)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        Run($"INSERT INTO Sessions (ID, SessionStart, Name) VALUES ({sessionId}, '2026-01-01 00:00:00', 'Session {sessionId}')");
        foreach (var serial in new[] { "S1", "S2" })
        {
            Run("INSERT INTO SessionDeviceMetadata (LoggingSessionID, DeviceSerialNo, DeviceName, SamplingFrequencyHz) " +
                $"VALUES ({sessionId}, '{serial}', 'Nq1', {hz})");
        }

        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            $"VALUES ({sessionId}, $channel, 'Nq1', $serial, '#FFD32F2F', $type, $value, $ticks)";
        var channel = insert.Parameters.Add("$channel", SqliteType.Text);
        var serialNo = insert.Parameters.Add("$serial", SqliteType.Text);
        var type = insert.Parameters.Add("$type", SqliteType.Integer);
        var value = insert.Parameters.Add("$value", SqliteType.Real);
        var ticks = insert.Parameters.Add("$ticks", SqliteType.Integer);
        foreach (var row in rows)
        {
            channel.Value = row.Channel.Name;
            serialNo.Value = row.Channel.Serial;
            type.Value = row.Channel.Name.StartsWith("AI", StringComparison.Ordinal) ? 1 : 0;
            value.Value = row.Value;
            ticks.Value = row.Ticks;
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
