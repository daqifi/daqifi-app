using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>The markers of a recording: the time of the newest sample, kept with the session, and named in Logged Data.</summary>
/// <remarks>Each frame goes through Core's real decode, and a real manager and writer store it.</remarks>
public sealed class SessionMarksTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-marks-").FullName;
    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly CoreDecodingHarness _harness = CoreDecodingHarness.Create(analogPorts: 1);

    public SessionMarksTests()
    {
        _path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };
        _writer = new DatabaseLogger(_contexts);
        _manager.AddLogger(_writer);
        _harness.Device.DeviceSerialNo = "SERIAL-1";
        _harness.Device.DeviceMessageDispatched = message => _manager.HandleDeviceMessage(_harness.Device, message);
        _manager.Subscribe(_harness.EnableAnalog(0));
        _harness.Device.InitializeStreaming();
    }

    public void Dispose()
    {
        _manager.Active = false;
        _harness.Dispose();
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    [Fact]
    public async Task A_marker_has_the_time_of_a_sample_and_is_there_after_a_restart()
    {
        Assert.Null(_manager.AddMark());
        _manager.IsPreview = false;
        _manager.Active = true;
        Assert.Null(_manager.AddMark());

        Feed(0, 1, 2);
        var first = _manager.AddMark();
        Feed(3, 4, 5);
        var second = _manager.AddMark();
        await Stop();
        Assert.Null(_manager.AddMark());

        Assert.Equal(("Marker 1", "Marker 2"), (first!.Name, second!.Name));
        Assert.True(first.Ticks < second.Ticks);
        Assert.Equal([first, second], await StoredMarks());
        // The samples of a compact recording are in chunks, so the duration is what the test can ask.
        var session = _manager.Session;
        Assert.InRange(second.Ticks - first.Ticks, 1, session.Duration!.Value.Ticks);
    }

    /// <summary>INV-AI-9: a part of a test is no pass after a restart of the app either.</summary>
    [Fact]
    public async Task The_early_end_of_a_test_is_there_after_a_restart()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2);
        var session = _manager.Session;
        await _manager.PersistTestEndAsync(session, "The app closed before the end of the test.");
        await Stop();
        Assert.Equal("The app closed before the end of the test.", Stored().Facts.TestEndedEarly);

        await _manager.PersistTestEndAsync(session, null);
        Assert.True(Stored().Facts.IsWhole);

        Daqifi.SignalLab.DatabaseRecording Stored()
        {
            using var context = _contexts.CreateDbContext();
            return new(context.Sessions.Single(s => s.ID == session.ID), _contexts);
        }
    }

    [Fact]
    public async Task The_user_names_adds_and_deletes_a_marker_of_a_session()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        _manager.AddMark();
        await Stop();
        _writer.DisplayLoggingSession(_manager.Session);

        var marks = _writer.Marks;
        var item = Assert.Single(marks.Items);
        Assert.Single(_writer.PlotModel.Annotations);
        item.Name = "Pump \"on\", ü";
        Assert.Equal("Pump \"on\", ü", Assert.Single(await StoredMarks()).Name);

        marks.DeleteCommand.Execute(item);
        Assert.Empty(await StoredMarks());
        Assert.Empty(_writer.PlotModel.Annotations);
        Assert.False(marks.HasAny);

        // The next session does not have the markers of this one.
        _writer.ClearPlot();
        Assert.Empty(marks.Items);
        Assert.Empty(_writer.PlotModel.Annotations);
    }

    /// <summary>An alarm can start recordings one after the other while the user looks at an earlier one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_recording_leaves_the_open_one_open(bool duringPreview)
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        await Stop();
        var shown = _manager.Session;
        _writer.DisplayLoggingSession(shown);

        _manager.IsPreview = duringPreview;
        _manager.Active = true;
        _manager.IsPreview = false;
        Feed(4, 5);

        Assert.NotSame(shown, _manager.Session);
        Assert.Same(shown, _writer.CurrentSession);
        Assert.True(_writer.HasSessionData);
    }

    [Fact]
    public async Task A_second_click_on_add_at_the_same_moment_makes_no_second_marker()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        await Stop();
        _writer.DisplayLoggingSession(_manager.Session);
        var marks = _writer.Marks;

        marks.AddCommand.Execute(null);
        var first = marks.Newest;
        marks.AddCommand.Execute(null);

        Assert.Same(first, Assert.Single(marks.Items));
        Assert.Same(first, marks.Newest);
        Assert.Single(await StoredMarks());
    }

    /// <summary>The database refuses the write, as a full disk does. The user sees it, and can try again.</summary>
    [Fact]
    public async Task A_marker_that_is_not_saved_says_so_until_a_write_succeeds()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        Sql("CREATE TRIGGER refuse BEFORE UPDATE OF Marks ON Sessions BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        Assert.NotNull(_manager.AddMark());
        Assert.False(await SessionMarks.LastSave);
        await Stop();

        _writer.DisplayLoggingSession(_manager.Session);
        Assert.True(_writer.Marks.IsUnsaved);
        Assert.Single(_writer.Marks.Items);
        Assert.Empty(await StoredMarks());
        // Another start of the app has only what the database has.
        using (var other = new DatabaseLogger(_contexts))
        {
            other.DisplayLoggingSession(_manager.LoadPersistedLoggingSessions().Single());
            Assert.Empty(other.Marks.Items);
            Assert.False(other.Marks.IsUnsaved);
        }

        _writer.Marks.Items[0].Name = "Pump on";
        await SessionMarks.LastSave;
        Assert.True(_writer.Marks.IsUnsaved);

        Sql("DROP TRIGGER refuse;");
        _writer.Marks.SaveCommand.Execute(null);
        Assert.Equal("Pump on", Assert.Single(await StoredMarks()).Name);
        await Eventually.True(() => !_writer.Marks.IsUnsaved, "the notice stays after a write that worked");
    }

    /// <summary>Two windows show one recording. Neither loses what the other wrote.</summary>
    [Fact]
    public async Task Two_copies_of_a_session_keep_the_markers_of_both()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        var start = _manager.AddMark()!;
        await Stop();
        LoggingSession first = Copy(), second = Copy();
        SessionMark pump = new(start.Ticks + 1, "Pump started"), valve = new(start.Ticks + 2, "Valve open"), end = new(start.Ticks + 3, "End");

        Assert.True(await SessionMarks.Save(_contexts, first, [start, pump]));
        Assert.False(SessionMarks.TakeStored(first));
        Assert.True(await SessionMarks.Save(_contexts, second, [start, valve]));
        Assert.Equal([start, pump, valve], await StoredMarks());

        // A click before the window shows the marker of the other one deletes only what the user saw.
        Assert.True(await SessionMarks.Save(_contexts, second, [valve, end]));
        Assert.Equal([pump, valve, end], await StoredMarks());
        Assert.True(SessionMarks.TakeStored(second));
        Assert.Equal([pump, valve, end], SessionMarks.Read(second.Marks));

        // The first window still has the marker that the second one deleted, and it does not come back.
        Assert.True(await SessionMarks.Save(_contexts, first, [start, pump with { Name = "Pump on" }]));
        Assert.Equal([pump with { Name = "Pump on" }, valve, end], await StoredMarks());

        // A write that failed does not count as known, so the next one has its changes too.
        Assert.True(SessionMarks.TakeStored(first));
        Sql("CREATE TRIGGER refuse BEFORE UPDATE OF Marks ON Sessions BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        Assert.False(await SessionMarks.Save(_contexts, first, [valve, end]));
        Assert.False(SessionMarks.TakeStored(first));
        Sql("DROP TRIGGER refuse;");
        Assert.True(await SessionMarks.Save(_contexts, second, [pump, valve]));
        Assert.True(await SessionMarks.Save(_contexts, first, [valve, end]));
        Assert.Equal([valve], await StoredMarks());
    }

    /// <summary>After a save, the window also shows the marker of the other window.</summary>
    [Fact]
    public async Task The_list_shows_the_marker_of_another_copy_after_a_save()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        var start = _manager.AddMark()!;
        await Stop();
        _writer.DisplayLoggingSession(Copy());
        Assert.True(await SessionMarks.Save(_contexts, Copy(), [start, new SessionMark(start.Ticks + 1, "Valve open")]));

        _writer.Marks.Items[0].Name = "Pump on";

        await Eventually.True(() => _writer.Marks.Items.Select(item => item.Name).SequenceEqual(["Pump on", "Valve open"]), "the list has no marker of the other copy");
        Assert.Equal(2, _writer.PlotModel.Annotations.Count);
        Assert.False(_writer.Marks.IsUnsaved);
    }

    /// <summary>A slow write of another session does not keep a window from its new marker.</summary>
    [Fact]
    public async Task A_waiting_write_of_another_session_does_not_hold_the_markers_of_this_one()
    {
        _manager.IsPreview = false;
        _manager.Active = true;
        Feed(0, 1, 2, 3);
        var start = _manager.AddMark()!;
        await Stop();
        LoggingSession first = Copy(), second = Copy();
        SessionMark valve = new(start.Ticks + 1, "Valve open"), end = new(start.Ticks + 2, "End");
        Assert.True(await SessionMarks.Save(_contexts, first, [start, valve]));
        Assert.True(await SessionMarks.Save(_contexts, second, [start, end]));

        using var held = new HeldContexts(_contexts);
        var other = SessionMarks.Save(held, new LoggingSession(77, "Other"), [end]);

        Assert.True(SessionMarks.TakeStored(second));
        Assert.Equal([start, valve, end], SessionMarks.Read(second.Marks));
        held.Release();
        Assert.False(await other.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    /// <summary>A database that does not answer until <see cref="Release"/>.</summary>
    private sealed class HeldContexts(IDbContextFactory<LoggingContext> contexts) : IDbContextFactory<LoggingContext>, IDisposable
    {
        private readonly TaskCompletionSource _free = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _free.TrySetResult();

        public LoggingContext CreateDbContext()
        {
            _free.Task.Wait();
            return contexts.CreateDbContext();
        }

        public void Dispose() => Release();
    }

    private LoggingSession Copy()
    {
        using var context = _contexts.CreateDbContext();
        return context.Sessions.AsNoTracking().Single();
    }

    [Fact]
    public async Task Markers_of_a_recording_that_is_gone_are_not_saved()
    {
        var gone = new LoggingSession(77, "Gone");
        Assert.False(await SessionMarks.Save(_contexts, gone, [new SessionMark(1, "Marker 1")]));
        Assert.True(gone.HasUnsavedMarks);
    }

    private void Sql(string text)
    {
        using var context = _contexts.CreateDbContext();
        context.Database.ExecuteSqlRaw(text);
    }

    [Fact]
    public void A_list_has_the_order_of_time_and_a_free_name_for_the_next()
    {
        var changes = new List<IReadOnlyList<SessionMark>>();
        double middle = 500, shown = 0;
        var marks = new SessionMarksViewModel(x => shown = x, () => middle, changes.Add);
        marks.AddCommand.Execute(null);
        Assert.Empty(changes);

        var start = new DateTime(2026, 1, 1);
        marks.Load(start, [new(start.AddSeconds(2).Ticks, "Marker 2")]);
        marks.AddCommand.Execute(null);
        Assert.Equal(["Marker 3", "Marker 2"], changes[^1].Select(mark => mark.Name));
        Assert.Equal([500, 2000], marks.Items.Select(item => item.X));

        marks.ShowCommand.Execute(marks.Items[1]);
        Assert.Equal(2000, shown);

        middle = -1;
        marks.AddCommand.Execute(null);
        Assert.Equal(2, marks.Items.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[null]")]
    public void A_text_without_marks_gives_none(string? json) => Assert.Empty(SessionMarks.Read(json));

    /// <summary>A database of the version before this one opens, and an older build can still write to the new one.</summary>
    [Fact]
    public void An_earlier_database_and_an_earlier_app_both_work()
    {
        var old = Path.Combine(_directory, "old.db");
        var contexts = TestDatabase.Contexts(old);
        using (var context = contexts.CreateDbContext())
        {
            context.GetInfrastructure().GetRequiredService<IMigrator>().Migrate("20261224030000_AddSessionSourceLogBytes");
            context.Database.ExecuteSqlRaw("INSERT INTO Sessions (ID, SessionStart, Name, Status, AnalogValuesAreRawCounts) VALUES (1, '2026-01-01 00:00:00', 'Old', 0, 0);");
        }

        DatabaseMigrator.ApplyMigrations(contexts, old);
        using var after = contexts.CreateDbContext();
        after.Database.ExecuteSqlRaw("INSERT INTO Sessions (ID, SessionStart, Name, Status) VALUES (2, '2026-01-01 00:00:00', 'Older build', 0);");
        Assert.All(after.Sessions.ToList(), session => Assert.Equal((null, null, null), (session.Marks, session.PartialSourceLogPath, session.TestEndedEarly)));
    }

    private void Feed(params uint[] periodsFromStart)
    {
        foreach (var periods in periodsFromStart)
        {
            _harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + periods * _harness.TicksPerSample, 1f));
        }
    }

    /// <summary>Ends the recording. After it the database has the session and its markers, which are two writes.</summary>
    private async Task Stop()
    {
        _manager.Active = false;
        Assert.NotNull(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
        await SessionMarks.LastSave.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>What another start of the app reads. The write is in the background.</summary>
    private async Task<IReadOnlyList<SessionMark>> StoredMarks()
    {
        await SessionMarks.LastSave.WaitAsync(TimeSpan.FromSeconds(60));
        using var context = _contexts.CreateDbContext();
        return SessionMarks.Read(context.Sessions.AsNoTracking().Single().Marks);
    }
}
