using System.Collections.Specialized;
using System.Reflection;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1409: each visit to the phone's Logged Data list reads the sessions again. The list then changes
/// only the rows of the sessions that changed. Before, it built all rows again, and with 100
/// recordings the phone stopped for more than a second.
/// </summary>
public sealed class MobileSessionListRefreshTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Local);

    private IReadOnlyList<LoggingSession> _stored = [];

    [Fact]
    public async Task The_same_sessions_change_no_row()
    {
        var changes = await ChangesOfTheListAsync([Session(1), Session(2), Session(3)], [Session(1), Session(2), Session(3)]);

        Assert.Empty(changes);
    }

    [Fact]
    public async Task A_new_recording_goes_on_top_and_the_other_rows_stay()
    {
        var changes = await ChangesOfTheListAsync([Session(1), Session(2)], [Session(1), Session(2), Session(3)]);

        Assert.Equal(["Add 3 at 0"], changes);
    }

    [Theory]
    [InlineData(2, "Remove 2 at 1")]
    [InlineData(1, "Remove 1 at 2")]
    public async Task A_session_that_is_gone_takes_only_its_row_away(int id, string change)
    {
        LoggingSession[] all = [Session(1), Session(2), Session(3)];

        var changes = await ChangesOfTheListAsync(all, [.. all.Where(s => s.ID != id).Select(s => Session(s.ID))]);

        Assert.Equal([change], changes);
    }

    [Fact]
    public async Task No_session_left_empties_the_list()
    {
        var changes = await ChangesOfTheListAsync([Session(1), Session(2)], []);

        Assert.Equal(["Reset"], changes);
    }

    /// <summary>The app gives the ID of a deleted recording to the next one (#680, #1385).</summary>
    [Fact]
    public async Task Another_recording_with_the_same_ID_and_the_same_data_gets_a_new_row()
    {
        var other = Session(2);
        other.RecordingId = Guid.NewGuid();

        var changes = await ChangesOfTheListAsync([Session(1), Session(2)], [Session(1), other]);

        Assert.Equal(["Remove 2 at 0", "Add 2 at 0"], changes);
    }

    [Fact]
    public async Task The_end_of_a_recording_changes_its_row()
    {
        var recording = Session(2);
        recording.IsRecording = true;
        recording.SampleCount = null;
        recording.Duration = null;
        var list = await OpenAsync(Session(1), recording);
        Assert.Equal((true, false, false), RowOf(list, 2));

        await ReloadAsync(list, Session(1), Session(2));

        Assert.Equal((false, true, true), RowOf(list, 2));
    }

    [Fact]
    public async Task A_new_name_shows()
    {
        var renamed = Session(1);
        renamed.Name = "Motor test";
        var list = await OpenAsync(Session(1));

        await ReloadAsync(list, renamed);

        Assert.Equal("Motor test", Assert.Single(list.Sessions).Name);
    }

    /// <summary>
    /// One case for each property that the database or the list read can change. A new property that
    /// the comparison does not know fails here, and a session that lost its change would show old data.
    /// </summary>
    [Theory]
    [MemberData(nameof(StoredProperties))]
    public async Task A_change_of_any_stored_property_gives_the_row_the_new_data(string type, string property)
    {
        var changed = Session(1);
        object owner = type == nameof(LoggingSession) ? changed : changed.DeviceMetadata.Single();
        var info = owner.GetType().GetProperty(property)!;
        info.SetValue(owner, Other(info.GetValue(owner), info.PropertyType));
        var list = await OpenAsync(Session(1));

        await ReloadAsync(list, changed);

        Assert.Same(changed, Assert.Single(list.Sessions));
    }

    public static TheoryData<string, string> StoredProperties()
    {
        // LoggingSessionID of the metadata is the ID of its session. The rest are the objects that
        // the two tables point at.
        string[] links = [nameof(LoggingSession.DataSamples), nameof(LoggingSession.DeviceMetadata),
                          nameof(SessionDeviceMetadata.LoggingSession), nameof(SessionDeviceMetadata.LoggingSessionID)];
        var data = new TheoryData<string, string>();
        foreach (var type in new[] { typeof(LoggingSession), typeof(SessionDeviceMetadata) })
        {
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .Where(p => p.SetMethod is { IsPublic: true } && !links.Contains(p.Name)))
            {
                data.Add(type.Name, property.Name);
            }
        }

        return data;
    }

    private static object Other(object? value, Type type) => (Nullable.GetUnderlyingType(type) ?? type) switch
    {
        var t when t == typeof(string) => value + " 2",
        var t when t == typeof(int) => (int)(value ?? 0) + 1,
        var t when t == typeof(long) => (long)(value ?? 0L) + 1,
        var t when t == typeof(double) => (double)(value ?? 0.0) + 1,
        var t when t == typeof(bool) => !(bool)(value ?? false),
        var t when t == typeof(Guid) => Guid.NewGuid(),
        var t when t == typeof(DateTime) => ((DateTime)value!).AddMinutes(1),
        var t when t == typeof(TimeSpan) => ((TimeSpan)(value ?? TimeSpan.Zero)).Add(TimeSpan.FromSeconds(1)),
        var t when t == typeof(SessionStatus) => SessionStatus.Importing,
        var t => throw new NotSupportedException($"This test has no other value for {t}."),
    };

    private static (bool Recording, bool Duration, bool Samples) RowOf(LoggedSessionsMobileViewModel list, int id)
    {
        var row = list.Sessions.Single(s => s.ID == id);
        return (row.IsRecording, row.HasDurationDisplay, row.HasSampleCountDisplay);
    }

    private async Task<List<string>> ChangesOfTheListAsync(LoggingSession[] before, LoggingSession[] after)
    {
        var list = await OpenAsync(before);
        var changes = new List<string>();
        list.Sessions.CollectionChanged += (_, e) => changes.Add(e.Action switch
        {
            NotifyCollectionChangedAction.Add => $"Add {((LoggingSession)e.NewItems![0]!).ID} at {e.NewStartingIndex}",
            NotifyCollectionChangedAction.Remove => $"Remove {((LoggingSession)e.OldItems![0]!).ID} at {e.OldStartingIndex}",
            _ => e.Action.ToString(),
        });

        await ReloadAsync(list, after);

        Assert.Equal(after.Select(s => s.ID).OrderDescending(), list.Sessions.Select(s => s.ID));
        return changes;
    }

    private async Task<LoggedSessionsMobileViewModel> OpenAsync(params LoggingSession[] stored)
    {
        _stored = stored;
        var list = new LoggedSessionsMobileViewModel(() => _stored, action => { action(); return Task.CompletedTask; });
        await Eventually.True(() => Task.FromResult(list.Loaded && !list.IsBusy), "the first load never finished");
        Assert.Equal(stored.Length, list.Sessions.Count);
        return list;
    }

    private async Task ReloadAsync(LoggedSessionsMobileViewModel list, params LoggingSession[] stored)
    {
        _stored = stored;
        await list.ReloadCommand.ExecuteAsync(null);
    }

    /// <summary>A stored session as a new read of the database gives it: a new object each time.</summary>
    private static LoggingSession Session(int id) => new(id, $"Session {id}")
    {
        RecordingId = new Guid(id, 0, 0, new byte[8]),
        SessionStart = Start.AddHours(id),
        SampleCount = 1_000,
        Duration = TimeSpan.FromSeconds(10),
        DeviceMetadata =
        [
            new SessionDeviceMetadata
            {
                LoggingSessionID = id, DeviceSerialNo = "SERIAL-A", DeviceName = "Nq1", SamplingFrequencyHz = 100,
                DeviceLabel = "Nyquist 1", Channels = "{}",
            },
        ],
    };
}
