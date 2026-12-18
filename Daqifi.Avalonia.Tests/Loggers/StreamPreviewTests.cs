using System.ComponentModel;
using System.Reflection;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #845: a stream run can be a preview. It feeds the live plot and writes nothing to the database;
/// Record on during the stream opens one session from that moment, and Record off closes it while
/// the stream continues. A run that nobody marks as a preview records, exactly as before.
/// </summary>
/// <remarks>
/// A real <see cref="LoggingManager"/>, a real <see cref="DatabaseLogger"/> and a migrated SQLite
/// file. A counting logger stands in for <see cref="PlotLogger"/>, which needs a UI thread; the
/// manager treats every logger that is not the database logger the same way.
/// </remarks>
public sealed class StreamPreviewTests : IDisposable
{
    private const string Serial = "SERIAL-PREVIEW";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "preview-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly CountingLogger _plot = new();
    private readonly TestChannel _channel = new("AI0", Serial);

    public StreamPreviewTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"))
        {
            CurrentMode = LoggingMode.Stream
        };
        _writer = new DatabaseLogger(_contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_writer, (Action<Action>)(action => action()));
        _manager.AddLogger(_plot);
        _manager.AddLogger(_writer);
        _manager.Subscribe(_channel);
    }

    public void Dispose()
    {
        _manager.Active = false;
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// A one-channel frame as the device path delivers it: the sample through the channel's update
    /// event, then the device message that ends the frame (#1037).
    /// </summary>
    private void Sample(double value) => Sample(value, DateTime.UtcNow.Ticks);

    /// <inheritdoc cref="Sample(double)"/>
    private void Sample(double value, long ticks)
    {
        _channel.Publish(new DataSample
        {
            Value = value,
            TimestampTicks = ticks,
            DeviceName = "Nq1",
            ChannelName = _channel.Name,
            DeviceSerialNo = Serial,
            Color = "#FF0000",
            Type = ChannelType.Analog,
        });
        _manager.HandleDeviceMessage(_channel, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
    }

    private (int Sessions, int Samples) Rows()
    {
        _writer.WaitForIdle(TimeSpan.FromSeconds(10));
        Assert.False(_writer.HasUnsavedSamples, "The database writer did not finish.");
        using var context = _contexts.CreateDbContext();
        return (context.Sessions.Count(), context.Samples.Count());
    }

    private void StartPreview()
    {
        _manager.IsPreview = true;
        _manager.Active = true;
    }

    [Fact]
    public void A_preview_feeds_the_plot_and_writes_no_row()
    {
        StartPreview();
        Sample(1);
        Sample(2);
        Sample(3);

        Assert.Equal(3, _plot.Samples);
        Assert.False(_manager.IsRecording);
        Assert.Null(_manager.SessionStartFailure);
        Assert.Equal((0, 0), Rows());

        _manager.Active = false;

        Assert.Equal((0, 0), Rows());
        Assert.Empty(_manager.LoggingSessions);
    }

    /// <summary>
    /// Review of #882 (#871): START and REC save the session row on another thread before the run
    /// starts. The samples of that run must land in that row.
    /// </summary>
    [Fact]
    public async Task A_recording_into_a_row_saved_on_another_thread_keeps_its_samples()
    {
        await Task.Run(_manager.PrepareApplicationSession);
        Assert.Equal((1, 0), Rows());

        _manager.Active = true;
        Sample(1);
        Sample(2);
        _manager.Active = false;

        Assert.Equal((1, 2), Rows());
        var session = Assert.Single(_manager.LoggingSessions);
        using var context = _contexts.CreateDbContext();
        Assert.Equal(2, context.Samples.Count(s => s.LoggingSessionID == session.ID));
    }

    [Fact]
    public void Record_on_during_a_preview_records_one_session_from_that_moment()
    {
        StartPreview();
        Sample(1); // before Record: shown, not recorded

        _manager.IsPreview = false;
        Assert.True(_manager.IsRecording);
        Sample(2);
        Sample(3);

        _manager.IsPreview = true; // Record off: the session closes, the stream continues
        Assert.True(_manager.Active);
        Assert.False(_manager.IsRecording);
        Sample(4); // after Record: shown, not recorded

        Assert.Equal(4, _plot.Samples);
        Assert.Equal((1, 2), Rows());
        var session = Assert.Single(_manager.LoggingSessions);
        using var context = _contexts.CreateDbContext();
        Assert.Equal(2, context.Samples.Count(s => s.LoggingSessionID == session.ID));
    }

    [Fact]
    public void Record_on_and_off_twice_in_one_stream_gives_two_sessions()
    {
        StartPreview();
        _manager.IsPreview = false;
        Sample(1);
        _manager.IsPreview = true;
        Sample(2);
        _manager.IsPreview = false;
        Sample(3);
        Sample(4);
        _manager.Active = false; // Stop while recording closes the second session

        Assert.Equal((2, 3), Rows());
        Assert.Equal(2, _manager.LoggingSessions.Count);
        Assert.NotEqual(_manager.LoggingSessions[0].ID, _manager.LoggingSessions[1].ID);
    }

    [Fact]
    public void Record_off_before_any_sample_leaves_no_session()
    {
        StartPreview();
        _manager.IsPreview = false;
        _manager.IsPreview = true;
        Sample(1);

        Assert.Equal((0, 0), Rows());
        Assert.Empty(_manager.LoggingSessions);
    }

    [Fact]
    public void A_start_that_nobody_marks_as_a_preview_records_as_before()
    {
        _manager.Active = true;
        Assert.True(_manager.IsRecording);
        Sample(1);
        _manager.Active = false;

        Assert.Equal((1, 1), Rows());
    }

    [Fact]
    public void A_stop_puts_the_preview_back_so_the_next_start_records()
    {
        StartPreview();
        _manager.Active = false;
        Assert.False(_manager.IsPreview);

        _manager.Active = true;
        Sample(1);
        _manager.Active = false;

        Assert.Equal((1, 1), Rows());
    }

    [Fact]
    public void A_preview_flag_set_between_runs_does_not_open_or_close_anything()
    {
        _manager.IsPreview = true;
        _manager.IsPreview = false;

        Assert.False(_manager.Active);
        Assert.Equal((0, 0), Rows());
    }

    [Fact]
    public void IsRecording_is_announced_when_either_flag_moves()
    {
        var announced = new List<string?>();
        _manager.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        StartPreview();
        _manager.IsPreview = false;
        _manager.IsPreview = true;
        _manager.Active = false;

        // Preview set, Active set, Record on, Record off, Active cleared (with the preview reset).
        Assert.True(announced.Count(n => n == nameof(LoggingManager.IsRecording)) >= 5,
            string.Join(", ", announced));
    }

    /// <summary>
    /// Review of PR #848, P1: a display logger that is slow with a sample (the plot, under load) must
    /// not let REC off finalise the session before that sample reaches the database. The pausing
    /// logger is FIRST in the list, as the plot is in the app, and holds the second frame's sample
    /// while the UI thread switches REC off.
    /// </summary>
    /// <remarks>
    /// Since #1037 the database takes a frame at its end, the device message after its last sample.
    /// The held frame has not ended when REC goes off, so it is not saved; the first frame is. The
    /// count must still equal the rows.
    /// </remarks>
    [Fact]
    public async Task Rec_off_while_a_display_logger_holds_a_sample_still_counts_every_stored_row()
    {
        var pausing = new PausingLogger();
        var manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles2.xml"))
        {
            CurrentMode = LoggingMode.Stream
        };
        manager.AddLogger(pausing);
        manager.AddLogger(_writer);
        var channel = new TestChannel("AI1", Serial);
        manager.Subscribe(channel);
        manager.IsPreview = true;
        manager.Active = true;
        manager.IsPreview = false; // REC on
        var session = manager.Session;

        void Frame(double value)
        {
            channel.Publish(new DataSample
            {
                Value = value,
                TimestampTicks = DateTime.UtcNow.Ticks,
                DeviceName = "Nq1",
                ChannelName = channel.Name,
                DeviceSerialNo = Serial,
                Color = "#FF0000",
                Type = ChannelType.Analog,
            });
            manager.HandleDeviceMessage(channel, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
        }

        Frame(1);
        var publish = Task.Run(() => Frame(2));
        Assert.True(pausing.Entered.Wait(TimeSpan.FromSeconds(10)), "The sample never reached the display logger.");

        manager.IsPreview = true; // REC off while the sample is still being routed
        pausing.Release.Set();
        await publish.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilSaved();

        using var context = _contexts.CreateDbContext();
        var rows = context.Samples.LongCount(s => s.LoggingSessionID == session.ID);
        var stored = context.Sessions.Single(s => s.ID == session.ID).SampleCount;
        Assert.Equal(1, rows);
        Assert.Equal(rows, stored);
        manager.Active = false;
    }

    /// <summary>
    /// The same guarantee under load: a stream that never pauses while REC goes on and off again and
    /// again. Every session's saved count must equal its rows.
    /// <para>
    /// A count that is still missing at the deadline is tolerated (about one run in five, one of the
    /// six sessions here): this project parks each finalisation on the UI marshal, so the pool is
    /// short of threads. The app repairs a missing count at the next load; it never repairs a wrong one.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Rec_on_and_off_during_a_busy_stream_saves_counts_that_match_the_rows()
    {
        StartPreview();
        using var stop = new CancellationTokenSource();
        var value = 0;
        var publisher = Task.Run(() =>
        {
            // About a device's rate, not a flood: a flood only measures how long the writer takes.
            while (!stop.IsCancellationRequested) { Sample(Interlocked.Increment(ref value)); Thread.Sleep(1); }
        });

        // Few rounds: each finalisation parks a pool thread on the UI marshal (see WaitUntilSaved).
        for (var i = 0; i < 6; i++)
        {
            _manager.IsPreview = false;
            await Task.Delay(20);
            _manager.IsPreview = true;
            await Task.Delay(2);
        }

        stop.Cancel();
        await publisher.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilSaved(requireAll: false);

        using var context = _contexts.CreateDbContext();
        var saved = context.Sessions.Where(s => s.SampleCount != null).ToList();
        Assert.True(saved.Count >= 2, "Fewer than two sessions were saved.");
        foreach (var session in saved)
        {
            Assert.Equal(context.Samples.LongCount(s => s.LoggingSessionID == session.ID), session.SampleCount);
        }
        // Every stored row belongs to a session row: no preview sample reached the database.
        Assert.Equal(0, context.Samples.Count(s => !context.Sessions.Any(x => x.ID == s.LoggingSessionID)));
        Assert.True(context.Sessions.Count() >= 2, "The stream recorded fewer than two sessions.");
    }

    /// <summary>
    /// Review of PR #848, P2: while REC waits for its session row, the live trace keeps getting
    /// samples. The database is held with BEGIN IMMEDIATE so that the session row cannot be written,
    /// and a sample is published while REC on is waiting.
    /// </summary>
    [Fact]
    public async Task The_plot_gets_samples_while_rec_on_waits_for_the_session_row()
    {
        StartPreview();
        Sample(1);

        using var blocker = _contexts.CreateDbContext();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlRawAsync("UPDATE Sessions SET Name = Name WHERE 0");

        var recOn = Task.Run(() => _manager.IsPreview = false);
        await Task.Delay(300); // REC on is now waiting for the write lock
        Assert.False(recOn.IsCompleted, "REC on did not wait for the database; the test held nothing.");
        Sample(2);
        Assert.Equal(2, _plot.Samples);

        await transaction.CommitAsync();
        await recOn.WaitAsync(TimeSpan.FromSeconds(30));
        Sample(3);

        Assert.Equal(3, _plot.Samples);
        Assert.True(_manager.IsRecording);
    }

    /// <summary>
    /// Review of PR #848, P2: device messages reach the display loggers (the Summary flyout) in a
    /// preview, and write nothing.
    /// </summary>
    [Fact]
    public void A_preview_forwards_device_messages_to_the_display_loggers()
    {
        StartPreview();

        _manager.HandleDeviceMessage(this, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
        _manager.HandleDeviceMessage(this, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });

        Assert.Equal(2, _plot.Messages);
        Assert.Equal((0, 0), Rows());
    }

    #region The phone's session list (#1008)
    private static readonly long Nine = new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>
    /// The session that records now says RECORDING: its count is written at the stop and its
    /// duration still grows. After the stop the same row shows its duration.
    /// </summary>
    [Fact]
    public void The_session_list_marks_the_recording_session_then_gives_it_its_duration()
    {
        _manager.Active = true;
        Sample(1, Nine);
        Sample(2, Nine + TimeSpan.FromSeconds(83).Ticks);
        Rows();

        var recording = Assert.Single(_manager.GetLoggingSessionsSnapshot());
        Assert.True(recording.IsRecording);
        Assert.False(recording.HasDurationDisplay);

        _manager.Active = false;

        var saved = Assert.Single(_manager.GetLoggingSessionsSnapshot());
        Assert.False(saved.IsRecording);
        Assert.Equal(TimeSpan.FromSeconds(83), saved.Duration);
        Assert.Equal("1:23", saved.DurationDisplay);
    }

    /// <summary>A preview opens no session, so no saved session reads as recording during one.</summary>
    [Fact]
    public void A_preview_marks_no_session_as_recording()
    {
        _manager.Active = true;
        Sample(1, Nine);
        Sample(2, Nine + TimeSpan.FromSeconds(5).Ticks);
        _manager.Active = false;
        StartPreview();
        Sample(3);
        Rows();

        var saved = Assert.Single(_manager.GetLoggingSessionsSnapshot());
        Assert.False(saved.IsRecording);
        Assert.Equal(TimeSpan.FromSeconds(5), saved.Duration);
    }

    /// <summary>A stored tick value no DateTime can hold is left out of the duration, as the plot leaves it out (#237).</summary>
    [Fact]
    public void The_duration_leaves_out_a_tick_value_no_date_can_hold()
    {
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(7, "Damaged") { SampleCount = 3 });
            foreach (var ticks in new[] { -1L, Nine, Nine + TimeSpan.FromMinutes(12).Ticks + TimeSpan.FromSeconds(5).Ticks, long.MaxValue })
            {
                context.Samples.Add(new DataSample
                {
                    LoggingSessionID = 7, DeviceName = "Nq1", DeviceSerialNo = Serial, ChannelName = "AI0",
                    Color = "#FF0000", Type = ChannelType.Analog, Value = 1, TimestampTicks = ticks,
                });
            }
            context.SaveChanges();
        }

        var session = Assert.Single(_manager.GetLoggingSessionsSnapshot());
        Assert.Equal("12:05", session.DurationDisplay);
    }

    /// <summary>
    /// #1181: a recording that ended with its process (a force-stop or a crash) never wrote its
    /// count, and the phone listed it with no SAMPLES chip. The list read counts it.
    /// </summary>
    [Fact]
    public void The_session_list_counts_a_recording_that_ended_with_its_process()
    {
        StoreSessionOfAnotherProcess(13, SessionStatus.Complete, samples: 3);

        var session = Assert.Single(_manager.GetLoggingSessionsSnapshot());

        Assert.Equal(3, session.SampleCount);
        Assert.True(session.HasSampleCountDisplay);
        Assert.Equal(3, StoredSampleCount(13));
    }

    /// <summary>
    /// #1181: the count of the recording open now is written when it stops. A count taken
    /// earlier is too low, and a count is written only once, so the list read must not take it.
    /// </summary>
    [Fact]
    public void The_session_list_leaves_the_count_of_the_recording_open_now()
    {
        _manager.Active = true;
        Sample(1);
        Sample(2);
        Rows();

        var recording = Assert.Single(_manager.GetLoggingSessionsSnapshot());

        Assert.Null(StoredSampleCount(recording.ID));
    }

    /// <summary>#1181: an import writes its own count when it ends, so the list read leaves its row.</summary>
    [Fact]
    public void The_session_list_leaves_the_count_of_a_session_an_import_writes()
    {
        StoreSessionOfAnotherProcess(4, SessionStatus.Importing, samples: 2);

        _manager.GetLoggingSessionsSnapshot();

        Assert.Null(StoredSampleCount(4));
    }

    /// <summary>A session row with no count, as a process that ended during the session leaves it.</summary>
    private void StoreSessionOfAnotherProcess(int id, SessionStatus status, int samples)
    {
        using var context = _contexts.CreateDbContext();
        context.Sessions.Add(new LoggingSession(id, $"Session {id}") { Status = status });
        for (var i = 0; i < samples; i++)
        {
            context.Samples.Add(new DataSample
            {
                LoggingSessionID = id, DeviceName = "Nq1", DeviceSerialNo = Serial, ChannelName = "AI0",
                Color = "#FF0000", Type = ChannelType.Analog, Value = i, TimestampTicks = Nine + i,
            });
        }
        context.SaveChanges();
    }

    private long? StoredSampleCount(int id)
    {
        using var context = _contexts.CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == id).SampleCount;
    }

    [Theory]
    [InlineData(0L, "0:00")]
    [InlineData(42L, "0:42")]
    [InlineData(725L, "12:05")]
    [InlineData(3723L, "1:02:03")]
    [InlineData(90000L, "25:00:00")]
    public void The_duration_reads_as_minutes_and_seconds_with_hours_when_there_are_any(long seconds, string expected) =>
        Assert.Equal(expected, new LoggingSession { Duration = TimeSpan.FromSeconds(seconds) }.DurationDisplay);

    [Fact]
    public void A_session_with_no_duration_shows_no_chip()
    {
        var session = new LoggingSession();
        Assert.False(session.HasDurationDisplay);
        Assert.Equal(string.Empty, session.DurationDisplay);
    }

    #endregion

    /// <summary>
    /// Waits until every session row that has samples also has its saved count. Read from SQLite,
    /// not from <see cref="LoggingManager.IsSavingSession"/>: the finalisation writes the count and
    /// then marshals the in-memory copy to a UI thread that this project does not run, so its task
    /// never ends here.
    /// </summary>
    /// <param name="requireAll">
    /// False: return at the deadline even if some count is still missing. A missing count is
    /// repaired by the backfill at the next load; a WRONG count is never repaired, and that is what
    /// the caller checks.
    /// </param>
    private async Task WaitUntilSaved(bool requireAll = true)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var context = await _contexts.CreateDbContextAsync();
            var unsaved = await context.Sessions.CountAsync(s =>
                s.SampleCount == null && context.Samples.Any(x => x.LoggingSessionID == s.ID));
            if (unsaved == 0 && !_writer.HasUnsavedSamples) { return; }
            await Task.Delay(50);
        }

        if (!requireAll && !_writer.HasUnsavedSamples) { return; }

        await using var final = await _contexts.CreateDbContextAsync();
        var state = string.Join("; ", final.Sessions.ToList().Select(s =>
            $"{s.ID}: count={s.SampleCount?.ToString() ?? "null"} rows={final.Samples.LongCount(x => x.LoggingSessionID == s.ID)}"));
        Assert.Fail($"A stopped session's count was not saved in time. {state}; writer busy={_writer.HasUnsavedSamples}");
    }

    private sealed class CountingLogger : ILogger
    {
        private int _samples;
        private int _messages;
        public int Samples => Volatile.Read(ref _samples);
        public int Messages => Volatile.Read(ref _messages);
        public void Log(DataSample dataSample) => Interlocked.Increment(ref _samples);
        public void Log(DeviceMessage dataSample) => Interlocked.Increment(ref _messages);
    }

    /// <summary>Holds the second sample it is given until the test releases it.</summary>
    private sealed class PausingLogger : ILogger
    {
        private int _seen;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public void Log(DataSample dataSample)
        {
            if (Interlocked.Increment(ref _seen) != 2) { return; }
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
        }

        public void Log(DeviceMessage dataSample) { }
    }

    private sealed class TestChannel : AbstractChannel
    {
        private string _name;

        public TestChannel(string name, string serial)
        {
            _name = name;
            DeviceSerialNo = serial;
        }

        public void Publish(DataSample sample) => NotifyChannelUpdated(this, sample);

        // Core 2.0 makes the production IsActive read-only; this double is always on.
        public override string Name
        {
            get => _name;
            set => _name = value;
        }

        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        public override int Index => 0;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Analog;
        public override bool IsActive => true;
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
