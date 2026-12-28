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
        Assert.All(after.Sessions.ToList(), session => Assert.Null(session.Marks));
    }

    private void Feed(params uint[] periodsFromStart)
    {
        foreach (var periods in periodsFromStart)
        {
            _harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter + periods * _harness.TicksPerSample, 1f));
        }
    }

    private async Task Stop()
    {
        _manager.Active = false;
        Assert.NotNull(await _manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    /// <summary>What another start of the app reads. The write is in the background.</summary>
    private async Task<IReadOnlyList<SessionMark>> StoredMarks()
    {
        await SessionMarks.LastSave.WaitAsync(TimeSpan.FromSeconds(60));
        using var context = _contexts.CreateDbContext();
        return SessionMarks.Read(context.Sessions.AsNoTracking().Single().Marks);
    }
}
