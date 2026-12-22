using System.Data.Common;
using System.Reflection;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OxyPlot;
using OxyPlot.Series;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The property under test: every channel that has samples stored in a session gets a trace in
/// Logged Data. Each row records a session through the live path (channel scaling, then
/// <see cref="LoggingManager"/>, then the real <see cref="DatabaseLogger"/> writing a migrated
/// SQLite file), then opens it through the two readers the panes use:
/// <see cref="DatabaseLogger.DisplayLoggingSession"/> (desktop) and
/// <see cref="SessionDataRepository.LoadInitialSession"/> (the mobile viewer).
/// </summary>
public sealed class LoggedDataChannelDiscoveryTests : IDisposable
{
    private static readonly long Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>10 ms between frames: a 100 Hz stream.</summary>
    private const long FramePeriodTicks = 100_000;

    private const int Frames = 50;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "discovery-" + Guid.NewGuid().ToString("N"));

    public LoggedDataChannelDiscoveryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>One channel of one row: who owns it, when its first frame arrives, and what it reads.</summary>
    public sealed record ChannelSpec(
        string Serial, string Name, long FirstFrameOffsetTicks, string? Scale, double FirstRaw, double LaterRaw);

    public static TheoryData<string, ChannelSpec[]> Rows => new()
    {
        {
            "R1 one device, two channels, both in every frame",
            [new("S1", "AI0", 0, null, 1, 1), new("S1", "AI1", 0, null, 2, 2)]
        },
        {
            "R2 two devices, first frames at the same tick",
            [new("S1", "AI0", 0, null, 1, 1), new("S2", "AI0", 0, null, 2, 2)]
        },
        {
            "R3 two devices, the second device's first frame 3 ms later",
            [new("S1", "AI0", 0, null, 1, 1), new("S2", "AI0", 30_000, null, 2, 2)]
        },
        {
            "R4 two devices, the second device's first frame 3 ms earlier",
            [new("S1", "AI0", 30_000, null, 1, 1), new("S2", "AI0", 0, null, 2, 2)]
        },
        {
            "R5 one device, AI1 scaled Sqrt(x), first reading positive",
            [new("S1", "AI0", 0, null, 1, 1), new("S1", "AI1", 0, "Sqrt(x)", 4, 4)]
        },
        {
            "R6 one device, AI1 scaled Sqrt(x), first reading -0.01 (refused), then 4",
            [new("S1", "AI0", 0, null, 1, 1), new("S1", "AI1", 0, "Sqrt(x)", -0.01, 4)]
        },
        {
            "R7 one device, AI1 scaled 1 / x, first reading 0 (refused), then 2",
            [new("S1", "AI0", 0, null, 1, 1), new("S1", "AI1", 0, "1 / x", 0, 2)]
        },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Every_channel_with_stored_samples_gets_a_trace(string row, ChannelSpec[] specs)
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var manager = new LoggingManager(contexts, Path.Combine(_directory, "profiles.xml"))
        {
            CurrentMode = LoggingMode.Stream
        };
        using var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        manager.AddLogger(logger);

        var channels = specs.Select(s =>
        {
            var channel = new TestChannel(s.Name, s.Serial);
            if (s.Scale != null)
            {
                channel.ScaleExpression = s.Scale;
                channel.IsScalingActive = true;
            }
            manager.Subscribe(channel);
            return (Spec: s, Channel: channel);
        }).ToList();

        manager.Active = true;
        Assert.Null(manager.SessionStartFailure);
        var session = manager.Session;

        // Publish in arrival order, as the device threads would.
        var frames = channels
            .SelectMany(c => Enumerable.Range(0, Frames).Select(k => (c.Spec, c.Channel, Frame: k,
                Ticks: Start + c.Spec.FirstFrameOffsetTicks + k * FramePeriodTicks)))
            .OrderBy(f => f.Ticks)
            .ToList();
        foreach (var frame in frames.GroupBy(f => f.Ticks))
        {
            foreach (var f in frame)
            {
                f.Channel.ActiveSample = new DataSample
                {
                    DeviceName = "Nq1",
                    DeviceSerialNo = f.Spec.Serial,
                    ChannelName = f.Spec.Name,
                    Type = ChannelType.Analog,
                    Color = "#FFFF0000",
                    Value = f.Frame == 0 ? f.Spec.FirstRaw : f.Spec.LaterRaw,
                    TimestampTicks = f.Ticks,
                };
            }

            // The device message that ends the frame (#1037).
            manager.HandleDeviceMessage(this, new DeviceMessage { DeviceName = "Nq1" });
        }

        logger.WaitForIdle(TimeSpan.FromSeconds(20));
        Assert.False(logger.HasUnsavedSamples, $"{row}: the writer did not commit in time");

        var expected = specs.Select(s => (s.Serial, s.Name)).OrderBy(k => k).ToList();

        // Premise: every channel's data is in the database.
        using (var context = contexts.CreateDbContext())
        {
            foreach (var (serial, name) in expected)
            {
                var stored = context.Samples.Count(x =>
                    x.LoggingSessionID == session.ID && x.DeviceSerialNo == serial && x.ChannelName == name);
                Assert.True(stored >= Frames - 1, $"{row}: {serial}/{name} has only {stored} stored samples");
            }
        }

        // Consequence, mobile reader.
        var discovered = new SessionDataRepository(contexts, new RecordingAppLogger())
            .LoadInitialSession(session.ID).Channels
            .Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList();

        // Consequence, desktop Logged Data pane.
        logger.DisplayLoggingSession(session);
        var traces = logger.PlotModel.Series.OfType<LineSeries>()
            .Select(s => s.Tag is (string serial, string name) ? (serial, name) : ("?", "?"))
            .OrderBy(k => k).ToList();

        var legendDevices = logger.DeviceLegendGroups.Select(g => g.DeviceSerialNo).OrderBy(s => s).ToList();
        var expectedDevices = specs.Select(s => s.Serial).Distinct().OrderBy(s => s).ToList();

        Assert.True(
            expected.SequenceEqual(discovered) && expected.SequenceEqual(traces)
                && expectedDevices.SequenceEqual(legendDevices),
            $"{row}: stored {Describe(expected)}; mobile viewer found {Describe(discovered)}; " +
            $"Logged Data drew {Describe(traces)}; legend device groups [{string.Join(", ", legendDevices)}]; " +
            $"header sample count {logger.CurrentSessionSampleCount}");
    }

    /// <summary>
    /// The same property over many sessions that no hand-written row would think of. A fixed seed
    /// makes 40 sessions: one to three devices, each on its own clock offset and frame period; one to
    /// four channels per device; a third of the channels start mid-session (a refused first reading, a
    /// late device); and an occasional duplicate row at one timestamp (the #572 shape). Every session
    /// fits in the Phase-1 batch, so two things must hold exactly: the series are the distinct
    /// (serial, channel) keys of the stored rows, and every stored row is a point of its own series,
    /// in order, at the right delta time.
    /// </summary>
    [Fact]
    public void Random_sessions_get_one_series_per_stored_channel_and_every_sample_lands_in_it()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var random = new Random(677);
        var sessions = Enumerable.Range(1, 40).Select(id => (Id: id, Rows: RandomSession(random))).ToList();
        foreach (var (id, rows) in sessions)
        {
            Insert(path, id, rows);
        }

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
        using var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));

        foreach (var (id, rows) in sessions)
        {
            var firstTicks = rows.Min(r => r.Ticks);
            var expected = rows
                .GroupBy(r => (r.Serial, r.Name))
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(r => r.Ticks)
                        .Select(r => new DataPoint((r.Ticks - firstTicks) / 10000.0, r.Value))
                        .ToList());

            var load = repository.LoadInitialSession(id);

            Assert.True(load.ReadWholeSession);
            Assert.Equal(rows.Count, repository.CountReadableSamples(id));
            Assert.Equal(
                expected.Keys.OrderBy(k => k).ToList(),
                load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());
            Assert.Equal(expected.Keys.OrderBy(k => k).ToList(), load.Points.Keys.OrderBy(k => k).ToList());
            foreach (var (key, points) in expected)
            {
                Assert.True(
                    points.SequenceEqual(load.Points[key]),
                    $"session {id}: {key.Serial}/{key.Name} stored {points.Count} samples, " +
                    $"its series holds {load.Points[key].Count}, or they differ in time or value");
            }

            logger.DisplayLoggingSession(new LoggingSession(id, $"Session {id}"));
            Assert.Equal(
                expected.Keys.OrderBy(k => k).ToList(),
                logger.PlotModel.Series.OfType<LineSeries>()
                    .Select(s => s.Tag is (string serial, string name) ? (serial, name) : ("?", "?"))
                    .OrderBy(k => k).ToList());
            Assert.Equal(
                expected.Keys.Select(k => k.Serial).Distinct().OrderBy(s => s).ToList(),
                logger.DeviceLegendGroups.Select(g => g.DeviceSerialNo).OrderBy(s => s).ToList());
        }
    }

    /// <summary>
    /// A session larger than the Phase-1 batch takes the full-range load (Phase 2), which fills only
    /// the point lists of the channels Phase 1 found. Two devices, the second 3 ms behind the first:
    /// both must be found, and Phase 2 must give both a sampled trace that covers the whole session.
    /// </summary>
    [Fact]
    public void A_two_device_session_larger_than_the_initial_batch_fills_both_traces_in_the_full_range_load()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        const int framesPerDevice = 60_000;
        var rows = new List<Row>(2 * framesPerDevice);
        for (var frame = 0; frame < framesPerDevice; frame++)
        {
            rows.Add(new Row("S1", "AI0", Start + frame * FramePeriodTicks, 1));
            rows.Add(new Row("S2", "AI0", Start + 30_000 + frame * FramePeriodTicks, 2));
        }

        Insert(path, 1, rows);

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
        var load = repository.LoadInitialSession(1);
        Assert.False(load.ReadWholeSession);
        Assert.Equal(
            [("S1", "AI0"), ("S2", "AI0")],
            load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());

        var seeded = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(repository.LoadSampledData(1, load.Channels.Count, seeded));

        var lastDelta = (Start + 30_000 + (framesPerDevice - 1) * FramePeriodTicks - Start) / 10000.0;
        foreach (var (key, points) in seeded)
        {
            Assert.True(points.Count > 1000, $"{key}: Phase 2 gave {points.Count} points");
            Assert.True(points[^1].X > 0.99 * lastDelta, $"{key}: Phase 2 stops at {points[^1].X} ms of {lastDelta}");
        }
    }

    /// <summary>
    /// The phone viewer does not draw the Phase-1 batch of a session larger than
    /// <see cref="SessionDataRepository.INITIAL_LOAD_POINTS"/>, so it stops the read when it has found
    /// each channel that the session lists (#1136). With no list, with an empty one, or when a device
    /// starts late, it reads on. The plot must stay the same: the channels, in the order the full batch
    /// gives them, and for each of them the points of the full-range load, each one a stored row. Two
    /// late devices have the same inputs, so only the place of their first rows gives their order. The
    /// names and serials differ only in their last characters, because the loader compares their bytes.
    /// </summary>
    [Theory]
    [InlineData("all", 0, 9)]
    [InlineData("all", 5_000, 15_009)]
    [InlineData("empty", 0, SessionDataRepository.INITIAL_LOAD_POINTS)]
    [InlineData("none", 0, SessionDataRepository.INITIAL_LOAD_POINTS)]
    [InlineData("none", 5_000, SessionDataRepository.INITIAL_LOAD_POINTS)]
    public void The_phone_plots_a_large_session_without_the_batch_it_does_not_draw(
        string storedLists, int lateDevicesStart, int expectedRowsRead)
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        string[] names = ["AI1", "AI10", "AI1 °C"];
        const int frames = 30_000;
        string[] serials = ["S1", "S12", "S123"];
        var rows = new List<Row>(serials.Length * names.Length * frames);
        for (var frame = 0; frame < frames; frame++)
        {
            foreach (var serial in frame < lateDevicesStart ? ["S1"] : serials)
            {
                foreach (var name in names)
                {
                    rows.Add(new Row(serial, name, Start + frame * FramePeriodTicks, rows.Count % 1009));
                }
            }
        }

        Insert(path, 1, rows);
        if (storedLists != "none")
        {
            foreach (var serial in serials) { ListChannels(path, 1, serial, storedLists == "all" ? names : []); }
        }

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
        var phaseOne = repository.LoadInitialSession(1, drawsPartialBatch: false);
        Assert.False(phaseOne.ReadWholeSession);
        Assert.Equal(expectedRowsRead, phaseOne.Points.Values.Sum(p => p.Count));

        var fullBatch = repository.LoadInitialSession(1);
        Assert.Equal(SessionDataRepository.INITIAL_LOAD_POINTS, fullBatch.Points.Values.Sum(p => p.Count));
        Assert.Equal(fullBatch.Channels, phaseOne.Channels);
        var fullRange = fullBatch.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(repository.LoadSampledData(1, fullBatch.Channels.Count, fullRange));

        var viewer = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; });
        var plot = viewer.BuildSessionPlot(repository, new LoggingSession(1, "Session"), CancellationToken.None);

        Assert.NotNull(plot);
        var stored = rows.ToLookup(r => (r.Serial, r.Name), r => new DataPoint((r.Ticks - Start) / 10000.0, r.Value));
        var series = plot.Value.model.Series.OfType<LineSeries>().ToList();
        Assert.Equal(fullBatch.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)), series.Select(s => ((string, string))s.Tag));
        foreach (var line in series)
        {
            var key = ((string Serial, string Name))line.Tag;
            // Without the gap markers.
            var points = ((IEnumerable<DataPoint>)line.ItemsSource).Where(p => p.IsDefined()).ToList();
            Assert.Equal(fullRange[key], points);
            Assert.True(points.Count > SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL / 2, $"{key}: {points.Count} points");
            Assert.Empty(points.Except(stored[key]));
        }
    }

    /// <summary>
    /// The batch can end in the middle of one timestamp. An SD import whose timestamps could not be
    /// rebuilt puts every row on one tick, so 100,000 rows of one channel can come before the first
    /// row of another. The old first-timestamp query found both, so the batch scan must too (review
    /// of #737). The late channel has no point in the batch; the single-tick value spread draws it.
    /// Both the stored channel list (#805) and the older session without one must find it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_channel_after_the_batch_cut_on_the_same_timestamp_is_still_found_and_drawn(bool listsChannels)
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var rows = Enumerable.Range(0, SessionDataRepository.INITIAL_LOAD_POINTS)
            .Select(i => new Row("S1", "AI0", Start, i % 7))
            .Append(new Row("S2", "AI0", Start, 42))
            .ToList();
        Insert(path, 1, rows);
        if (listsChannels)
        {
            ListChannels(path, 1, "S1", "AI0");
            ListChannels(path, 1, "S2", "AI0");
        }

        var load = new SessionDataRepository(contexts, new RecordingAppLogger()).LoadInitialSession(1);
        Assert.False(load.ReadWholeSession);
        Assert.Equal(
            [("S1", "AI0"), ("S2", "AI0")],
            load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());

        using var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));

        var s2 = Assert.Single(logger.PlotModel.Series.OfType<LineSeries>(),
            s => s.Tag is (string serial, string _) && serial == "S2");
        Assert.Contains(((IEnumerable<DataPoint>)s2.ItemsSource!), p => p.Y == 42);
    }

    /// <summary>
    /// A channel whose first row comes after the Phase-1 batch (#677): here a second device that
    /// starts when the first has written more than <see cref="SessionDataRepository.INITIAL_LOAD_POINTS"/>
    /// rows. It must get a series, and the full-range load (Phase 2) must give it a trace to the end of
    /// the session. A session recorded since #805 lists its channels; then the look-up must not ask
    /// for the distinct channels of the rows (no index covers the channel columns, so that reads each
    /// row), and a listed channel with no rows gets no series. An older session or an import lists
    /// none, and must ask for them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_second_device_that_starts_after_the_initial_batch_gets_a_trace(bool listsChannels)
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(path), path);
        var contexts = new CommandRecordingContexts(path);

        const int leadFrames = SessionDataRepository.INITIAL_LOAD_POINTS + 20_000;
        const int sharedFrames = 20_000;
        var rows = new List<Row>(leadFrames + 3 * sharedFrames);
        for (var frame = 0; frame < leadFrames + sharedFrames; frame++)
        {
            var ticks = Start + frame * FramePeriodTicks;
            rows.Add(new Row("S1", "AI0", ticks, 1));
            if (frame >= leadFrames)
            {
                rows.Add(new Row("S2", "AI0", ticks + 30_000, 2));
                rows.Add(new Row("S2", "AI1", ticks + 30_000, 3));
            }
        }

        Insert(path, 1, rows);
        if (listsChannels)
        {
            ListChannels(path, 1, "S1", "AI0");
            ListChannels(path, 1, "S2", "AI0", "AI1", "AI2");
        }

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
        contexts.Commands.Clear();
        var load = repository.LoadInitialSession(1);

        Assert.False(load.ReadWholeSession);
        Assert.Equal(
            [("S1", "AI0"), ("S2", "AI0"), ("S2", "AI1")],
            load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());
        Assert.Equal(listsChannels ? 0 : 1, contexts.Commands.Count(c => c.Contains("DISTINCT", StringComparison.Ordinal)));
        Assert.Empty(load.Points[("S2", "AI0")]);
        Assert.Equal(SessionDataRepository.INITIAL_LOAD_POINTS, load.Points[("S1", "AI0")].Count);

        var seeded = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(repository.LoadSampledData(1, load.Channels.Count, seeded));
        var lastDelta = (rows[^1].Ticks - Start) / 10000.0;
        foreach (var (key, points) in seeded)
        {
            Assert.True(points.Count > 1000, $"{key}: Phase 2 gave {points.Count} points");
            Assert.True(points[^1].X > 0.99 * lastDelta, $"{key}: Phase 2 stops at {points[^1].X} ms of {lastDelta}");
        }

        using var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));

        var s2 = logger.PlotModel.Series.OfType<LineSeries>()
            .Where(s => s.Tag is (string serial, string _) && serial == "S2")
            .ToList();
        Assert.Equal(2, s2.Count);
        Assert.All(s2, series => Assert.Contains((IEnumerable<DataPoint>)series.ItemsSource!, p => p.Y is 2 or 3));
        Assert.Equal(["S1", "S2"], logger.DeviceLegendGroups.Select(g => g.DeviceSerialNo).OrderBy(s => s).ToList());
    }

    /// <summary>
    /// A channel list that does not name every device is not trusted (#938 review). A build that
    /// wrote no metadata row for a board with a blank serial stored a list for the first board only.
    /// That board's channels and the blank-serial board's AI0 are in the batch; the blank-serial
    /// board's AI1 starts after it. All three must be found.
    /// </summary>
    [Fact]
    public void A_channel_list_that_misses_a_device_in_the_batch_falls_back_to_the_stored_rows()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        const int leadFrames = SessionDataRepository.INITIAL_LOAD_POINTS;
        var rows = new List<Row>();
        for (var frame = 0; frame < leadFrames + 1_000; frame++)
        {
            var ticks = Start + frame * FramePeriodTicks;
            rows.Add(new Row("S1", "AI0", ticks, 1));
            rows.Add(new Row("", "AI0", ticks + 30_000, 2));
            if (frame >= leadFrames)
            {
                rows.Add(new Row("", "AI1", ticks + 30_000, 3));
            }
        }

        Insert(path, 1, rows);
        ListChannels(path, 1, "S1", "AI0");

        var load = new SessionDataRepository(contexts, new RecordingAppLogger()).LoadInitialSession(1);
        Assert.Equal(
            [("", "AI0"), ("", "AI1"), ("S1", "AI0")],
            load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());
    }

    /// <summary>
    /// A channel list written by an earlier development build is not trusted (#938 review). That
    /// build wrote no metadata row for a board with a blank serial, and here the blank-serial board
    /// starts after the batch, so the batch cannot show that the list is incomplete. The session
    /// lists S1 only, in the bare-list form of that build; the blank-serial board's AI0 must still
    /// be found and drawn.
    /// </summary>
    [Fact]
    public void A_late_device_missing_from_an_earlier_builds_channel_list_is_still_found()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var rows = Enumerable.Range(0, SessionDataRepository.INITIAL_LOAD_POINTS + 1)
            .Select(i => new Row("S1", "AI0", Start + i * FramePeriodTicks, 1))
            .ToList();
        var lateStart = Start + (SessionDataRepository.INITIAL_LOAD_POINTS + 1) * FramePeriodTicks + 30_000;
        rows.Add(new Row("", "AI0", lateStart, 2));
        rows.Add(new Row("", "AI0", lateStart + FramePeriodTicks, 3));
        Insert(path, 1, rows);
        ListChannelsAsAnEarlierBuild(path, 1, "S1", "AI0");

        var load = new SessionDataRepository(contexts, new RecordingAppLogger()).LoadInitialSession(1);
        Assert.Equal(
            [("", "AI0"), ("S1", "AI0")],
            load.Channels.Select(c => (c.DeviceSerialNo, c.ChannelName)).OrderBy(k => k).ToList());

        using var logger = new DatabaseLogger(contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));
        var late = Assert.Single(logger.PlotModel.Series.OfType<LineSeries>(),
            series => series.Tag is (string serial, string _) && serial == "");
        Assert.Equal([2.0, 3.0], ((IEnumerable<DataPoint>)late.ItemsSource!).Select(p => p.Y));
    }

    /// <summary>
    /// A sparse channel can fall between every Phase 2 seek window (#938 review): here a second
    /// device with two rows just after the batch, and then a long gap to the session's last row.
    /// Phase 1 finds it, so Phase 2 must give it a trace: its oldest and newest rows at least.
    /// </summary>
    [Fact]
    public void A_sparse_late_channel_between_the_seek_windows_still_gets_its_first_and_last_rows()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var rows = Enumerable.Range(0, SessionDataRepository.INITIAL_LOAD_POINTS + 1)
            .Select(i => new Row("S1", "AI0", Start + i * FramePeriodTicks, 1))
            .ToList();
        var lateStart = Start + (SessionDataRepository.INITIAL_LOAD_POINTS + 1) * FramePeriodTicks + 30_000;
        rows.Add(new Row("S2", "AI0", lateStart, 2));
        rows.Add(new Row("S2", "AI0", lateStart + FramePeriodTicks, 3));
        // The last row is 1,234,567 s in: the seeks are about 411 s apart and each reads about 1 s,
        // so no seek window reaches the two rows of S2 at about 1000 s.
        rows.Add(new Row("S1", "AI0", Start + 1_234_567 * TimeSpan.TicksPerSecond, 1));
        Insert(path, 1, rows);

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger());
        var load = repository.LoadInitialSession(1);
        Assert.Contains(load.Channels, c => c is { DeviceSerialNo: "S2", ChannelName: "AI0" });

        var seeded = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(repository.LoadSampledData(1, load.Channels.Count, seeded));
        Assert.Equal(
            [new DataPoint((lateStart - Start) / 10000.0, 2), new DataPoint((lateStart + FramePeriodTicks - Start) / 10000.0, 3)],
            seeded[("S2", "AI0")]);
    }

    /// <summary>
    /// #945: a slow device next to a fast one. The shared Phase 2 seeks read 100 rows of all
    /// devices together, so S2 (one channel at 1 Hz) next to S1 (four channels at 1000 Hz) gets only
    /// its share of them: about 75 of its 150 rows. The top-up must give S2 at least 90 % of its rows
    /// and leave the S1 point lists as the shared seeks made them. The zoom refresh calls the same
    /// top-up over the visible range, so a zoom to the second half must give S2 its rows there too.
    /// The budget is set high here, so a busy test machine cannot cut the top-up short.
    /// </summary>
    [Fact]
    public async Task A_slow_device_next_to_a_fast_one_gets_its_rows_in_the_full_range_load()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        // S2 has a period of 1013 ms, not 1 s. A whole-second period is a multiple of the seek step
        // (session length / 3000), so each seek would start just before an S2 row and catch it. Real
        // devices start at different times, so their rows do not align with the seeks.
        const int seconds = 150;
        const long fastPeriod = TimeSpan.TicksPerMillisecond;
        const long slowPeriod = 1013 * TimeSpan.TicksPerMillisecond;
        var rows = new List<Row>(seconds * 4001);
        for (long t = 0; t < seconds * TimeSpan.TicksPerSecond; t += fastPeriod)
        {
            if (t % slowPeriod == 0)
            {
                rows.Add(new Row("S2", "AI0", Start + t + 3_000, 2));
            }

            for (var channel = 0; channel < 4; channel++)
            {
                rows.Add(new Row("S1", $"AI{channel}", Start + t, 1));
            }
        }

        Insert(path, 1, rows);
        var slowRows = rows.Count(r => r.Serial == "S2");

        var shared = new SessionDataRepository(contexts, new RecordingAppLogger()) { TopUpBudget = TimeSpan.Zero };
        var load = shared.LoadInitialSession(1);
        Assert.Equal(5, load.Channels.Count);
        var sharedOnly = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(shared.LoadSampledData(1, load.Channels.Count, sharedOnly));
        Assert.True(sharedOnly[("S2", "AI0")].Count < 0.9 * slowRows,
            $"premise: the shared seeks alone gave S2 {sharedOnly[("S2", "AI0")].Count} of {slowRows} rows");

        var toppedUp = new SessionDataRepository(contexts, new RecordingAppLogger()) { TopUpBudget = TimeSpan.FromMinutes(1) };
        var full = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(toppedUp.LoadSampledData(1, load.Channels.Count, full));

        var slow = full[("S2", "AI0")];
        Assert.True(slow.Count >= 0.9 * slowRows, $"S2 got {slow.Count} of {slowRows} rows");
        Assert.All(slow, p => Assert.Equal(2, p.Y));
        Assert.Equal(slow.OrderBy(p => p.X).Select(p => p.X).Distinct(), slow.Select(p => p.X));
        foreach (var channel in Enumerable.Range(0, 4).Select(i => ("S1", $"AI{i}")))
        {
            Assert.True(full[channel].Count >= SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL, $"{channel}: {full[channel].Count} points");
            Assert.Equal(sharedOnly[channel], full[channel]);
        }

        // The zoom refresh: the second half of the session. The S1 channels have the points the shared
        // seeks gave them there; S2 has none.
        var half = Start + seconds / 2 * TimeSpan.TicksPerSecond;
        var end = Start + seconds * TimeSpan.TicksPerSecond;
        var halfX = (half - Start) / 10000.0;
        var zoom = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>> { [("S2", "AI0")] = [] };
        foreach (var channel in Enumerable.Range(0, 4).Select(i => ("S1", $"AI{i}")))
        {
            zoom[channel] = full[channel].Where(p => p.X >= halfX).ToList();
        }

        var fastBefore = zoom.Where(kv => kv.Key.Item1 == "S1").ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        using (var context = contexts.CreateDbContext())
        {
            var connection = context.Database.GetDbConnection();
            connection.Open();
            SessionDataRepository.TopUpUnderSampledChannels(
                connection, 1, half, end, Start, zoom, 2000, TimeSpan.FromMinutes(1));
        }

        var inHalf = rows.Count(r => r.Serial == "S2" && r.Ticks >= half);
        Assert.True(zoom[("S2", "AI0")].Count >= 0.9 * inHalf, $"zoom: S2 got {zoom[("S2", "AI0")].Count} of {inHalf} rows");
        Assert.All(zoom[("S2", "AI0")], p => Assert.InRange(p.X, halfX, (end - Start) / 10000.0));
        Assert.All(fastBefore, kv => Assert.Equal(kv.Value, zoom[kv.Key]));

        // The desktop Logged Data pane: the full-range trace, then the zoom refresh over the second
        // half. With the limit of the app, a busy test machine got 128 of the 149 rows (#1315).
        using var logger = new DatabaseLogger(contexts) { TopUpBudget = TimeSpan.FromMinutes(1) };
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        logger.DisplayLoggingSession(new LoggingSession(1, "Session 1"));
        await RefreshEnd();
        int TracePoints() => ((IEnumerable<DataPoint>)Assert.Single(logger.PlotModel.Series.OfType<LineSeries>(),
            s => s.Tag is (string serial, string _) && serial == "S2").ItemsSource!).Count();
        Assert.True(TracePoints() >= 0.9 * slowRows, $"desktop: S2 trace has {TracePoints()} of {slowRows} rows");

        typeof(DatabaseLogger)
            .GetMethod("FetchViewportDataFromDb", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(logger, [halfX, (end - Start) / 10000.0]);

        await RefreshEnd();
        Assert.True(TracePoints() >= 0.9 * inHalf, $"desktop zoom: S2 trace has {TracePoints()} of {inHalf} rows");

        // Await the refresh; do not spin for it (#1179). The refresh is a Task.Run from this
        // pool thread, so it waits in this thread's own queue. A spin keeps the thread, and on a
        // busy pool no other thread takes the work: the refresh did not finish in 30 s.
        async Task RefreshEnd()
        {
            var refreshEnd = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (logger.IsRefiningData)
            {
                Assert.True(DateTime.UtcNow < refreshEnd, "the refresh did not finish");
                await Task.Delay(10);
            }
        }
    }

    /// <summary>The app stops the top-up after 1 s, so that a very large session still opens fast (#945).</summary>
    [Fact]
    public void The_app_gives_the_top_up_one_second()
    {
        var contexts = TestDatabase.Contexts(Path.Combine(_directory, "DAQiFiDatabase.db"));

        Assert.Equal(TimeSpan.FromSeconds(1), new SessionDataRepository(contexts, new RecordingAppLogger()).TopUpBudget);
        using var logger = new DatabaseLogger(contexts);
        Assert.Equal(TimeSpan.FromSeconds(1), logger.TopUpBudget);
    }

    [Fact]
    public void A_faster_under_sampled_device_does_not_take_the_reads_of_a_slower_one()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        // 100 s. S3 has 50 rows a second, S2 has 1 row in the middle of each second. One query over
        // both devices would get only S3 rows in each part.
        var rows = new List<Row>();
        for (var second = 0; second < 100; second++)
        {
            for (var i = 0; i < 50; i++)
            {
                rows.Add(new Row("S3", "AI0", Start + second * TimeSpan.TicksPerSecond + i * 20 * TimeSpan.TicksPerMillisecond, 3));
            }

            rows.Add(new Row("S2", "AI0", Start + second * TimeSpan.TicksPerSecond + 500 * TimeSpan.TicksPerMillisecond + 1, 2));
        }

        Insert(path, 1, rows);
        var points = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>
        {
            // A fast device that the shared seeks gave a point in each part.
            [("S1", "AI0")] = Enumerable.Range(0, 100).Select(i => new DataPoint(i * 1000.0, 1)).ToList(),
            [("S2", "AI0")] = [],
            [("S3", "AI0")] = [],
        };

        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        SessionDataRepository.TopUpUnderSampledChannels(
            connection, 1, Start, Start + 100 * TimeSpan.TicksPerSecond - 1, Start, points, 100, TimeSpan.FromMinutes(1));

        Assert.Equal(100, points[("S2", "AI0")].Count);
        Assert.All(points[("S2", "AI0")], p => Assert.Equal(2, p.Y));
        Assert.Equal(100, points[("S3", "AI0")].Count);
        Assert.Equal(100, points[("S1", "AI0")].Count);
    }

    [Fact]
    public void The_top_up_reads_no_row_after_the_end_of_a_range_shorter_than_its_parts()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);
        Insert(path, 1, Enumerable.Range(0, 20).Select(t => new Row("S2", "AI0", Start + t, 2)).ToList());
        var points = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>
        {
            [("S1", "AI0")] = Enumerable.Range(0, 100).Select(i => new DataPoint(i, 1)).ToList(),
            [("S2", "AI0")] = [],
        };

        using var context = contexts.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        SessionDataRepository.TopUpUnderSampledChannels(connection, 1, Start, Start + 9, Start, points, 100, TimeSpan.FromMinutes(1));

        Assert.Equal(Enumerable.Range(0, 10).Select(t => t / 10000.0), points[("S2", "AI0")].Select(p => p.X));
    }

    /// <summary>
    /// #957 review: a recording with a long gap. S1 has 16 channels at 1000 Hz for 12 s and one more
    /// row at 600 s. S2 has 1 channel at 1 Hz from 0.1 s, with one reading of 42. The seeks in the gap
    /// find only the last row, so no channel gets half of the target points. But the seeks in the
    /// first 12 s did not read every row, so S2 must get its rows from the top-up.
    /// The budget is set high here, so a busy test machine cannot cut the top-up short (#1315).
    /// </summary>
    [Fact]
    public void A_slow_channel_keeps_its_readings_when_the_recording_has_a_long_gap()
    {
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);

        var rows = new List<Row>(16 * 12_000 + 13);
        for (long ms = 0; ms < 12_000; ms++)
        {
            for (var channel = 0; channel < 16; channel++)
            {
                rows.Add(new Row("S1", $"AI{channel}", Start + ms * TimeSpan.TicksPerMillisecond, 1));
            }
        }

        for (var second = 0; second < 12; second++)
        {
            rows.Add(new Row("S2", "AI0", Start + (100 + second * 1000) * TimeSpan.TicksPerMillisecond, second == 5 ? 42 : 2));
        }

        rows.Add(new Row("S1", "AI0", Start + 600 * TimeSpan.TicksPerSecond, 1));
        Insert(path, 1, rows.OrderBy(r => r.Ticks).ToList());

        var repository = new SessionDataRepository(contexts, new RecordingAppLogger()) { TopUpBudget = TimeSpan.FromMinutes(1) };
        var load = repository.LoadInitialSession(1);
        var seeded = load.Channels.ToDictionary(c => (c.DeviceSerialNo, c.ChannelName), _ => new List<DataPoint>());
        Assert.NotNull(repository.LoadSampledData(1, load.Channels.Count, seeded));

        Assert.True(seeded.Values.Max(p => p.Count) < SessionDataRepository.SAMPLED_POINTS_PER_CHANNEL / 2,
            $"premise: the busiest channel has {seeded.Values.Max(p => p.Count)} points");
        var slow = seeded[("S2", "AI0")];
        Assert.Equal(Enumerable.Range(0, 12).Select(second => (100 + second * 1000.0, second == 5 ? 42.0 : 2.0)),
            slow.Select(p => (p.X, p.Y)));
    }

    [Theory]
    [InlineData(99, 5, 10, true)]   // fewer rows than the limit: it read to the end of the range
    [InlineData(100, 10, 10, true)] // the last row is at the next seek position
    [InlineData(100, 11, 10, true)] // the last row is after the next seek position
    [InlineData(100, 9, 10, false)] // rows between the last row and the next seek position are unread
    public void Seek_coverage_is_lost_only_when_a_full_seek_stops_before_the_next_one(int rowsRead, long lastTicks, long nextSeekTicks, bool readEveryRow)
    {
        var coverage = new SessionDataRepository.SeekCoverage(100);
        coverage.Record(rowsRead, lastTicks, nextSeekTicks);
        coverage.Record(1, 20, 30);
        Assert.Equal(readEveryRow, coverage.ReadEveryRow);
    }

    /// <summary>One stored sample row.</summary>
    private sealed record Row(string Serial, string Name, long Ticks, double Value);

    /// <summary>A random session in the shape described on the randomized test.</summary>
    private static List<Row> RandomSession(Random random)
    {
        var rows = new List<Row>();
        var devices = random.Next(1, 4);
        for (var device = 1; device <= devices; device++)
        {
            var serial = $"SN-{device}";
            var offset = random.Next(0, 50_000);
            var period = new long[] { 10_000, 20_000, 100_000 }[random.Next(3)];
            var frames = random.Next(20, 200);
            var channels = Enumerable.Range(0, 8).OrderBy(_ => random.Next()).Take(random.Next(1, 5))
                .Select(index => (Name: $"AI{index}", FirstFrame: random.Next(3) == 0 ? random.Next(1, frames) : 0))
                .ToList();

            for (var frame = 0; frame < frames; frame++)
            {
                var ticks = Start + offset + frame * period;
                foreach (var (name, firstFrame) in channels.Where(c => c.FirstFrame <= frame))
                {
                    rows.Add(new Row(serial, name, ticks, Math.Round(random.NextDouble() * 10, 3)));
                    if (random.Next(200) == 0)
                    {
                        rows.Add(new Row(serial, name, ticks, Math.Round(random.NextDouble() * 10, 3)));
                    }
                }
            }
        }

        return rows;
    }

    /// <summary>Writes a session and its rows in one transaction, in list order.</summary>
    private static void Insert(string path, int sessionId, IReadOnlyList<Row> rows)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var transaction = connection.BeginTransaction();

        using (var session = connection.CreateCommand())
        {
            session.CommandText = "INSERT INTO Sessions (ID, SessionStart, Name) VALUES ($id, '2026-01-01 00:00:00', $name)";
            session.Parameters.AddWithValue("$id", sessionId);
            session.Parameters.AddWithValue("$name", $"Session {sessionId}");
            session.ExecuteNonQuery();
        }

        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            "VALUES ($session, $channel, 'Nq1', $serial, '#FFD32F2F', 0, $value, $ticks)";
        var sessionParameter = insert.Parameters.Add("$session", SqliteType.Integer);
        var channel = insert.Parameters.Add("$channel", SqliteType.Text);
        var serial = insert.Parameters.Add("$serial", SqliteType.Text);
        var value = insert.Parameters.Add("$value", SqliteType.Real);
        var ticks = insert.Parameters.Add("$ticks", SqliteType.Integer);
        sessionParameter.Value = sessionId;
        foreach (var row in rows)
        {
            channel.Value = row.Name;
            serial.Value = row.Serial;
            value.Value = row.Value;
            ticks.Value = row.Ticks;
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// Stores the channel list a session records at its start (<see cref="SessionDeviceMetadata.Channels"/>,
    /// #805) for one device.
    /// </summary>
    private static void ListChannels(string path, int sessionId, string serial, params string[] names)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO SessionDeviceMetadata (LoggingSessionID, DeviceSerialNo, DeviceName, SamplingFrequencyHz, Channels) " +
            "VALUES ($session, $serial, 'Nq1', 100, $channels)";
        insert.Parameters.AddWithValue("$session", sessionId);
        insert.Parameters.AddWithValue("$serial", serial);
        insert.Parameters.AddWithValue("$channels",
            SessionDeviceMetadata.SerializeChannels(names.Select(n => new RecordedChannel(n, n, Scaled: false))));
        insert.ExecuteNonQuery();
    }

    /// <summary>
    /// Stores a channel list in the bare-list form that the first #805 builds wrote, before the
    /// session start wrote a row for every device (#938).
    /// </summary>
    private static void ListChannelsAsAnEarlierBuild(string path, int sessionId, string serial, params string[] names)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText =
            "INSERT INTO SessionDeviceMetadata (LoggingSessionID, DeviceSerialNo, DeviceName, SamplingFrequencyHz, Channels) " +
            "VALUES ($session, $serial, 'Nq1', 100, $channels)";
        insert.Parameters.AddWithValue("$session", sessionId);
        insert.Parameters.AddWithValue("$serial", serial);
        insert.Parameters.AddWithValue("$channels",
            "[" + string.Join(",", names.Select(n => $"{{\"Name\":\"{n}\",\"Input\":\"{n}\",\"Scaled\":false}}")) + "]");
        insert.ExecuteNonQuery();
    }

    /// <summary>The test context factory, also recording the text of every query it runs.</summary>
    private sealed class CommandRecordingContexts(string path) : IDbContextFactory<LoggingContext>
    {
        private readonly CommandRecorder _recorder = new();

        public List<string> Commands => _recorder.Commands;

        public LoggingContext CreateDbContext() => new(
            new DbContextOptionsBuilder<LoggingContext>(TestDatabase.Options(path)).AddInterceptors(_recorder).Options);

        private sealed class CommandRecorder : DbCommandInterceptor
        {
            public List<string> Commands { get; } = [];

            public override DbDataReader ReaderExecuted(
                DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
            {
                Commands.Add(command.CommandText);
                return result;
            }
        }
    }

    private static string Describe(IEnumerable<(string, string)> keys) =>
        "[" + string.Join(", ", keys.Select(k => $"{k.Item1}/{k.Item2}")) + "]";

    private sealed class TestChannel : AbstractChannel
    {
        private string _name;

        public TestChannel(string name, string serial)
        {
            _name = name;
            Index = int.Parse(name[2..], System.Globalization.CultureInfo.InvariantCulture);
            DeviceSerialNo = serial;
        }

        public override string Name
        {
            get => _name;
            set => _name = value;
        }

        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        /// <summary>The input number in the name ("AI1" is 1). Channels compare equal by type, index and
        /// device, so two channels of one device with the same index would subscribe as one.</summary>
        public override int Index { get; }
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Analog;
        public override bool IsActive => true;
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
