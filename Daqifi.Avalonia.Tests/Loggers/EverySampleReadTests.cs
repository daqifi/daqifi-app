using System.Collections.Concurrent;
using System.Reflection;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Helpers;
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

        private static double AnalogValue(int i) => Pulses.Contains(i) ? 6.0 : 1.01 + i % 9 * 0.01;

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

    [Fact]
    public async Task The_desktop_plot_shows_each_pulse_after_the_read_of_every_sample()
    {
        using var logger = OpenOnDesktop(out var ui);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: false);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: false);
        Assert.True(logger.IsRefiningData);

        await ui.RunUntil(() => !logger.IsRefiningData);

        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: true);
        AssertPulses(LongSession.Pulses, Drawn(logger.MinimapPlotModel.Series.OfType<LineSeries>().First()), shown: true);
        Assert.Equal(string.Empty, logger.PlotModel.Subtitle);

        // The statistics have the pulse, and a mean of all samples: not of the lowest and highest of each part.
        ((IPlotModel)logger.PlotModel).Update(true);
        logger.RefreshVisibleRangeStats();
        var stats = logger.LegendItems.Single(item => item.ChannelName == "AI0").VisibleStats;
        Assert.Equal(6.0, stats.Max);
        Assert.Equal(LongSession.AnalogMean, stats.Mean, 6);
        Assert.False(stats.IsExact);
    }

    [Fact]
    public async Task A_zoom_on_the_desktop_shows_each_pulse_at_once_and_then_with_every_sample_next_to_it()
    {
        using var logger = OpenOnDesktop(out var ui);
        await ui.RunUntil(() => !logger.IsRefiningData);
        double from = 7_000, to = 23_000;
        var inView = LongSession.Pulses.Where(p => p >= from && p <= to).ToArray();
        Assert.Equal(2, inView.Length);

        logger.PlotModel.Axes.First(a => a.Key == "Time").Zoom(from, to);
        ((IPlotModel)logger.PlotModel).Update(true);
        typeof(DatabaseLogger).GetMethod("UpdateMainPlotViewport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(logger, [true]);
        AssertPulses(inView, Points(logger.PlotModel, Analog), shown: true);
        Assert.True(logger.IsRefiningData);

        await ui.RunUntil(() => !logger.IsRefiningData);

        foreach (var channel in new[] { Analog, Digital })
        {
            var points = Points(logger.PlotModel, channel);
            AssertPulses(inView, points, shown: true);
            // The held value of a digital pulse ends at the next part of 8 samples, not at the next of 100.
            Assert.All(inView, p => Assert.Contains(points, point => point.X > p && point.X <= p + 9 && point.Y < 2));
        }
    }

    [Fact]
    public async Task The_phone_plot_shows_each_pulse_after_the_read_of_every_sample()
    {
        var repository = new SessionDataRepository(TestDatabase.Contexts(session.Database), new RecordingAppLogger());
        var viewer = new LoggedSessionsMobileViewModel(static () => [], static action => { action(); return Task.CompletedTask; });
        var built = viewer.BuildSessionPlot(repository, new LoggingSession(1, "Session 1"), CancellationToken.None)!.Value;
        AssertPulses(LongSession.Pulses, Points(built.model, Analog), shown: false);
        var before = Points(built.model, Analog).Count;

        var draw = await Task.Run(() => LoggedSessionsMobileViewModel.ReadEverySample(
            repository, 1, built.sampledFrom!.Value, built.model, CancellationToken.None));
        AssertPulses(LongSession.Pulses, Points(built.model, Analog), shown: false);
        draw();

        AssertPulses(LongSession.Pulses, Points(built.model, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(built.model, Digital), shown: true);
        // The phone draws about as many points as before, so a pan stays as fast.
        Assert.InRange(Points(built.model, Analog).Count, 1, before);
    }

    [Fact]
    public async Task Another_session_stops_the_read_and_a_purge_waits_for_it()
    {
        using var logger = OpenOnDesktop(out var ui);
        logger.ClearPlot();
        Assert.False(logger.IsRefiningData);
        await ui.RunUntilIdle(EnvelopeRead(logger));
        Assert.Empty(logger.PlotModel.Series);

        using var purged = OpenOnDesktop(out ui);
        purged.SuspendConsumer();
        Assert.True(EnvelopeRead(purged).IsCompleted);
        purged.ResumeConsumer();

        // The purge can fail, and the session is then still open: the plot must not say that it is complete.
        await ui.RunUntil(() => !purged.IsRefiningData);
        // On a slow test machine, the read can end before the purge stops it.
        var stopped = await (Task<SessionDataRepository.SampleEnvelope?>)EnvelopeRead(purged) is null;
        Assert.Equal(stopped, purged.PlotModel.Subtitle.Contains("Short pulses can be missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_recording_opened_again_during_the_read_shows_each_pulse_once_it_is_read()
    {
        using var logger = OpenOnDesktop(out var ui);
        var first = EnvelopeRead(logger);
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));
        Assert.True(logger.IsRefiningData);
        await ui.RunUntil(() => !logger.IsRefiningData);
        await ui.RunUntilIdle(first);

        Assert.Equal(2, logger.PlotModel.Series.Count);
        Assert.Equal(2, logger.MinimapPlotModel.Series.Count);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Analog), shown: true);
        AssertPulses(LongSession.Pulses, Points(logger.PlotModel, Digital), shown: true);
        Assert.Equal(string.Empty, logger.PlotModel.Subtitle);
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
            var read = Task.Run(() => repository.LoadEnvelope(1, new DateTime(Start),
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
            1, new DateTime(Start), new Dictionary<(string, string), bool> { [Analog] = false }, 3000, new CancellationToken(true)));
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
                1, new DateTime(Start), channels.ToDictionary(c => c, c => c.Item2 == "DIO0"), parts, CancellationToken.None)!;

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

    private DatabaseLogger OpenOnDesktop(out UiQueue ui)
    {
        ui = new UiQueue();
        var logger = new DatabaseLogger(TestDatabase.Contexts(session.Database)) { UiThread = ui };
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));
        return logger;
    }

    /// <summary>Stands in for the UI thread: the work of a background read waits until the test runs it.</summary>
    private sealed class UiQueue : UiThread
    {
        private readonly int _testThread = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _waiting = new();

        public override bool IsCurrent => Environment.CurrentManagedThreadId == _testThread;

        public override void Post(Action action) => _waiting.Enqueue(action);

        public override void Invoke(Action action)
        {
            if (IsCurrent) { action(); } else { Post(action); }
        }

        public async Task RunUntil(Func<bool> done)
        {
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (!done())
            {
                Assert.True(DateTime.UtcNow < end, "the read did not finish");
                if (_waiting.TryDequeue(out var action)) { action(); } else { await Task.Delay(5); }
            }
        }

        public async Task RunUntilIdle(Task read)
        {
            await read;
            await Task.Delay(50);
            while (_waiting.TryDequeue(out var action)) { action(); }
        }
    }

    private static Task EnvelopeRead(DatabaseLogger logger) => (Task)typeof(DatabaseLogger)
        .GetField("_envelopeRead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(logger)!;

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
