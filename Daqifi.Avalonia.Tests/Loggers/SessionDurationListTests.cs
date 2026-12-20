using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #1220: the desktop Logged Data list and the header of the open session showed no recording
/// length, and the SAMPLES figure counts the samples of all channels together, so 3,824 samples
/// at 100 Hz read as 38 s for a 9.55 s recording of 4 channels. Each desktop list load now reads
/// the duration, as the phone's list does (#1008), and the SAMPLES tooltip says what it counts.
/// </summary>
/// <remarks>
/// A real <see cref="LoggingManager"/> and <see cref="DatabaseLogger"/> over a migrated SQLite file.
/// The stop of a recording also reads the duration (in <c>PersistSessionSampleCount</c>), but that
/// path sets it through <c>Dispatcher.UIThread.Invoke</c>, which never returns in this project
/// (no Avalonia lifetime), so it is checked on the device, not here.
/// </remarks>
public sealed class SessionDurationListTests : IDisposable
{
    private const string Serial = "SERIAL-1220";

    /// <summary>9.55 s: 956 readings 10 ms apart, as the recording of the issue.</summary>
    private static readonly TimeSpan RecordingLength = TimeSpan.FromMilliseconds(9550);

    private static readonly long Nine = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "duration-1220-" + Guid.NewGuid().ToString("N"));

    private readonly string _path;
    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public SessionDurationListTests()
    {
        // The tooltip writes thousands separators in the user's culture.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(_path);
        DatabaseMigrator.ApplyMigrations(_contexts, _path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"));
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    #region The SAMPLES tooltip
    [Theory]
    [InlineData(3824L, 4, "3,824 samples from 4 channels, an average of 956 per channel")]
    [InlineData(3826L, 4, "3,826 samples from 4 channels, an average of 957 per channel")]
    [InlineData(956L, 1, "956 samples from 1 channel")]
    [InlineData(3824L, 0, "3,824 samples")]
    [InlineData(0L, 0, "0 samples")]
    public void The_sample_count_says_how_many_channels_it_covers(long count, int channels, string expected) =>
        Assert.Equal(expected, LoggingSession.DescribeSampleCount(count, channels));

    /// <summary>The row's tooltip gets the channel count from the lists the session start wrote, for each device.</summary>
    [Fact]
    public void The_row_tooltip_counts_the_channels_every_device_listed()
    {
        var session = new LoggingSession(1, "Session") { SampleCount = 3824 };
        session.DeviceMetadata.Add(Metadata("A", "AI0", "AI1", "AI2"));
        session.DeviceMetadata.Add(Metadata("B", "AI0"));

        Assert.Equal(4, session.RecordedChannelCount);
        Assert.Equal("3,824 samples from 4 channels, an average of 956 per channel", session.SampleCountTooltip);
    }

    /// <summary>
    /// With no list, or a list from the first builds (which can leave a device out, #938), the
    /// channel count is not known, so the tooltip gives only the total.
    /// </summary>
    [Fact]
    public void The_row_tooltip_gives_only_the_total_when_the_channels_are_not_known()
    {
        var legacy = new LoggingSession(1, "Session") { SampleCount = 3824 };
        legacy.DeviceMetadata.Add(new SessionDeviceMetadata { DeviceSerialNo = "A", SamplingFrequencyHz = 100 });

        var firstBuild = new LoggingSession(2, "Session") { SampleCount = 3824 };
        firstBuild.DeviceMetadata.Add(new SessionDeviceMetadata
        {
            DeviceSerialNo = "A", SamplingFrequencyHz = 100,
            Channels = """[{"Name":"AI0","Input":"AI0","Scaled":false}]""",
        });

        Assert.Equal("3,824 samples", legacy.SampleCountTooltip);
        Assert.Equal("3,824 samples", firstBuild.SampleCountTooltip);
        Assert.Equal("3,824 samples", new LoggingSession(3, "Session") { SampleCount = 3824 }.SampleCountTooltip);
    }

    /// <summary>The header counts the channels the open session put on the plot.</summary>
    [Fact]
    public void The_header_tooltip_counts_the_channels_on_the_plot()
    {
        var session = StoreSession(1, channels: 4, readings: 956);

        using var logger = new DatabaseLogger(_contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));

        logger.DisplayLoggingSession(session);
        Assert.Equal(4, logger.CurrentSessionChannelCount);
        Assert.Equal("3,824 samples from 4 channels, an average of 956 per channel", logger.CurrentSessionSampleCountTooltip);

        logger.ClearPlot();
        Assert.Equal(0, logger.CurrentSessionChannelCount);
        Assert.Equal("0 samples", logger.CurrentSessionSampleCountTooltip);
    }
    /// <summary>
    /// Review of PR #1235: 20 readings on one channel and 18 on the other give a total of 38, which
    /// divides by 2. Neither tooltip may say "19 from each": the figure per channel is an average.
    /// </summary>
    [Fact]
    public void Unequal_channel_counts_with_an_even_total_read_as_an_average()
    {
        using (var context = _contexts.CreateDbContext())
        {
            context.Sessions.Add(new LoggingSession(9, "Unequal") { SampleCount = 38 });
            context.SessionDeviceMetadata.Add(Metadata(Serial, ["AI0", "AI1"], 9));
            foreach (var (name, readings) in new[] { ("AI0", 20), ("AI1", 18) })
            {
                for (var r = 0; r < readings; r++)
                {
                    context.Samples.Add(new DataSample
                    {
                        LoggingSessionID = 9, DeviceName = "Nq1", DeviceSerialNo = Serial, ChannelName = name,
                        Color = "#FF0000", Type = ChannelType.Analog, Value = r,
                        TimestampTicks = Nine + r * TimeSpan.TicksPerMillisecond * 10,
                    });
                }
            }
            context.SaveChanges();
        }

        const string expected = "38 samples from 2 channels, an average of 19 per channel";
        var session = Assert.Single(_manager.LoadPersistedLoggingSessions());
        Assert.Equal(expected, session.SampleCountTooltip);

        using var logger = new DatabaseLogger(_contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(logger, (Action<Action>)(action => action()));
        logger.DisplayLoggingSession(session);
        Assert.Equal(expected, logger.CurrentSessionSampleCountTooltip);
        Assert.DoesNotContain("each", logger.CurrentSessionSampleCountTooltip, StringComparison.Ordinal);
    }
    #endregion

    #region The duration on the desktop list
    /// <summary>The list the desktop loads at the start gives each session its duration.</summary>
    [Fact]
    public void The_desktop_list_load_gives_each_session_its_duration()
    {
        StoreSession(1, channels: 4, readings: 956);

        var session = Assert.Single(_manager.LoadPersistedLoggingSessions());

        Assert.Equal(RecordingLength, session.Duration);
        Assert.Equal("0:10", session.DurationDisplay);
        Assert.True(session.HasDurationDisplay);
        Assert.Equal("3,824 samples from 4 channels, an average of 956 per channel", session.SampleCountTooltip);
    }

    /// <summary>A session that another writer stored (the import of earlier sessions) is listed with its duration.</summary>
    [Fact]
    public void A_session_another_writer_stored_is_listed_with_its_duration()
    {
        StoreSession(5, channels: 1, readings: 956);

        _manager.ApplyPersistedSessionChanges([], [5]);

        var session = Assert.Single(_manager.LoggingSessions);
        Assert.Equal(RecordingLength, session.Duration);
    }

    /// <summary>
    /// An SD or file import hands over its own object, with no metadata, because the importer
    /// writes the metadata in a context of its own. The list adds the duration and the metadata.
    /// </summary>
    [Fact]
    public void An_imported_session_is_listed_with_its_duration_and_its_channels()
    {
        StoreSession(3, channels: 2, readings: 956);
        var imported = new LoggingSession(3, "Imported") { SampleCount = 1912 };

        _manager.AddImportedSession(imported);

        Assert.Same(imported, Assert.Single(_manager.LoggingSessions));
        Assert.Equal(RecordingLength, imported.Duration);
        Assert.Equal("1,912 samples from 2 channels, an average of 956 per channel", imported.SampleCountTooltip);
    }

    /// <summary>The row binds to the duration, so a duration set after the row shows must notify it.</summary>
    [Fact]
    public void A_duration_set_later_updates_the_chip_and_the_spoken_summary()
    {
        var session = new LoggingSession(1, "Session");
        var changed = new List<string?>();
        ((INotifyPropertyChanged)session).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        session.Duration = RecordingLength;

        Assert.Contains(nameof(LoggingSession.DurationDisplay), changed);
        Assert.Contains(nameof(LoggingSession.HasDurationDisplay), changed);
        Assert.Contains(nameof(LoggingSession.AccessibilitySummary), changed);
        Assert.Contains("duration 0:10", session.AccessibilitySummary, StringComparison.Ordinal);
    }

    /// <summary>
    /// The duration ends at the last sample, one sample period before the recording ends, so the
    /// chip rounds to the nearest second: 10 s at 100 Hz is 9.99 s and shows 0:10, not 0:09.
    /// </summary>
    [Theory]
    [InlineData(9_990L, "0:10")]
    [InlineData(9_550L, "0:10")]
    [InlineData(9_499L, "0:09")]
    [InlineData(400L, "0:00")]
    [InlineData(59_600L, "1:00")]
    [InlineData(3_723_000L, "1:02:03")]
    [InlineData(35_999_667L, "10:00:00")]
    public void The_duration_rounds_to_the_nearest_second(long milliseconds, string expected) =>
        Assert.Equal(expected, new LoggingSession { Duration = TimeSpan.FromMilliseconds(milliseconds) }.DurationDisplay);
    #endregion

    /// <summary>
    /// A finished session of <paramref name="channels"/> channels with <paramref name="readings"/>
    /// readings 10 ms apart, its channel list written as a session start writes it.
    /// </summary>
    private LoggingSession StoreSession(int id, int channels, int readings)
    {
        var names = Enumerable.Range(0, channels).Select(i => "AI" + i).ToArray();
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession(id, "Session " + id) { SampleCount = (long)channels * readings };
        context.Sessions.Add(session);
        context.SessionDeviceMetadata.Add(Metadata(Serial, names, id));
        for (var r = 0; r < readings; r++)
        {
            foreach (var name in names)
            {
                context.Samples.Add(new DataSample
                {
                    LoggingSessionID = id, DeviceName = "Nq1", DeviceSerialNo = Serial, ChannelName = name,
                    Color = "#FF0000", Type = ChannelType.Analog, Value = r,
                    TimestampTicks = Nine + r * TimeSpan.TicksPerMillisecond * 10,
                });
            }
        }
        context.SaveChanges();
        return session;
    }

    private static SessionDeviceMetadata Metadata(string serial, params string[] channels) => Metadata(serial, channels, 0);

    private static SessionDeviceMetadata Metadata(string serial, string[] channels, int sessionId) => new()
    {
        LoggingSessionID = sessionId,
        DeviceSerialNo = serial,
        DeviceName = "Nq1",
        SamplingFrequencyHz = 100,
        Channels = SessionDeviceMetadata.SerializeChannels(channels.Select(c => new RecordedChannel(c, c, Scaled: false))),
    };
}
