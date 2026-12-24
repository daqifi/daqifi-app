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
/// Issue #1181: the start after a crash or a force-stop says, one time, which recording it cut and
/// how many samples are saved.
/// </summary>
/// <remarks>
/// A real <see cref="LoggingManager"/> and <see cref="DatabaseLogger"/> record to a SQLite file. A
/// crash is a copy of the data folder during the recording: the files are as the process left
/// them, and nothing holds a lock on the copy.
/// </remarks>
public sealed class RecordingMarkerTests : IDisposable
{
    private const string Serial = "SERIAL-1181";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "marker-1181-" + Guid.NewGuid().ToString("N"));
    private readonly List<App> _apps = [];
    private int _folders;

    public void Dispose()
    {
        foreach (var app in _apps) { app.Dispose(); }
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void The_next_start_says_one_time_which_recording_the_crash_cut()
    {
        var app = Start(NewFolder());
        app.Record(samples: 3);

        var next = Crash(app);

        Assert.Equal([$"The recording \"Session 1\" stopped when the app closed. {3:N0} samples are saved in Logged Data."], Report(next));
        Assert.Empty(Report(next));
        Assert.Empty(Markers(next));
    }

    /// <summary>The count comes from the store that the recording is in.</summary>
    [Fact]
    public void A_compact_recording_that_a_crash_cut_is_reported_with_its_samples()
    {
        var app = Start(NewFolder());
        app.Record(samples: 0);
        using (var context = app.Contexts.CreateDbContext())
        {
            context.Database.OpenConnection();
            using var transaction = context.Database.BeginTransaction();
            SampleStorage.Insert(context, [.. Enumerable.Range(0, 3).Select(i => new DataSample
            {
                LoggingSessionID = context.Sessions.Single().ID, Value = i, TimestampTicks = DateTime.UtcNow.Ticks + i, DeviceName = "Nq1",
                ChannelName = "AI0", DeviceSerialNo = Serial, Color = "#FF0000", Type = ChannelType.Analog,
            })], newInChunks: true);
            transaction.Commit();
            Assert.Equal(SampleChunkStore.MarkerChannel, Assert.Single(context.Samples).ChannelName);
        }

        Assert.Contains($"{3:N0} samples are saved", Assert.Single(Report(Crash(app))), StringComparison.Ordinal);
    }

    /// <summary>A stop that the user made is not a cut, also when the app closed before the count was saved.</summary>
    [Fact]
    public async Task A_recording_that_was_stopped_is_not_reported()
    {
        var app = Start(NewFolder());
        app.Record(samples: 3);
        app.Manager.Active = false;
        await app.Manager.LastSessionSave.WaitAsync(TimeSpan.FromSeconds(60));
        using (var context = app.Contexts.CreateDbContext())
        {
            context.Sessions.ExecuteUpdate(s => s.SetProperty(x => x.SampleCount, (long?)null));
        }

        Assert.Empty(Report(Crash(app)));
    }

    /// <summary>A second window starts while this one records: that recording is not cut.</summary>
    [Fact]
    public void A_recording_that_still_runs_is_not_reported_until_its_process_ends()
    {
        var app = Start(NewFolder());
        app.Record(samples: 2);

        Assert.Empty(Report(app.Folder));
        Assert.Single(Markers(app.Folder));

        Assert.Single(Report(Crash(app)));
    }

    /// <summary>
    /// The second crash comes before or after the first start could show its notice. Each recording is
    /// reported one time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_two_crashes_each_recording_is_reported_one_time(bool firstWasShown)
    {
        var first = Start(NewFolder());
        first.Record(samples: 2);
        var folder = Crash(first);
        if (firstWasShown) { Assert.Single(Report(folder)); }

        var second = Start(folder);
        second.Record(samples: 4);
        var notices = Report(Crash(second));

        var expected = new List<string> { RecordingMarker.Describe("Session 2", 4) };
        if (!firstWasShown) { expected.Insert(0, RecordingMarker.Describe("Session 1", 2)); }
        Assert.Equal(expected, notices);
    }

    /// <summary>
    /// A session with no count from an earlier version, and one that an import wrote, have no marker.
    /// </summary>
    [Theory]
    [InlineData(SessionStatus.Complete)]
    [InlineData(SessionStatus.Importing)]
    [InlineData(SessionStatus.ImportFailed)]
    public void A_session_of_an_earlier_version_or_of_an_import_is_not_reported(SessionStatus status)
    {
        var app = Start(NewFolder());
        app.Record(samples: 2);
        var next = Crash(app);
        foreach (var marker in Markers(next)) { File.Delete(marker); }
        using (var context = Contexts(next).CreateDbContext())
        {
            context.Sessions.ExecuteUpdate(s => s.SetProperty(x => x.Status, status));
        }

        Assert.Empty(Report(next));
    }

    /// <summary>The app ends before the notice is on the screen: the next start shows it.</summary>
    [Fact]
    public void A_notice_that_did_not_show_is_given_again()
    {
        var app = Start(NewFolder());
        app.Record(samples: 2);
        var next = Crash(app);

        RecordingMarker.ReportCut(Contexts(next), _ => throw new InvalidOperationException("not shown"));

        Assert.Single(Report(next));
    }

    /// <summary>The app ends after a stop or a notice wrote the byte, and before it removed the file.</summary>
    [Fact]
    public void A_marker_that_is_done_but_was_not_removed_is_not_reported()
    {
        var app = Start(NewFolder());
        app.Record(samples: 2);
        var next = Crash(app);
        File.WriteAllBytes(Assert.Single(Markers(next)), [1]);

        Assert.Empty(Report(next));
        Assert.Empty(Markers(next));
    }

    [Fact]
    public void A_recording_with_no_samples_is_not_reported()
    {
        var app = Start(NewFolder());
        app.Record(samples: 0);
        var next = Crash(app);

        Assert.Empty(Report(next));
        Assert.Empty(Markers(next));
    }

    /// <summary>The ID of a deleted session goes to a new session, which is not the one that was cut.</summary>
    [Fact]
    public void Another_session_with_the_ID_of_the_cut_one_is_not_reported()
    {
        var app = Start(NewFolder());
        app.Record(samples: 2);
        var next = Crash(app);
        using (var context = Contexts(next).CreateDbContext())
        {
            context.Sessions.ExecuteUpdate(s => s.SetProperty(x => x.RecordingId, Guid.NewGuid()));
        }

        Assert.Empty(Report(next));
        Assert.Empty(Markers(next));
    }

    /// <summary>A row that was saved for a start that did not occur leaves no marker, nor does a stop with no samples.</summary>
    [Fact]
    public void A_row_that_is_removed_takes_its_marker_with_it()
    {
        var app = Start(NewFolder());
        app.Manager.PrepareApplicationSession();
        Assert.Single(Markers(app.Folder));
        app.Manager.DiscardPreparedApplicationSession();
        Assert.Empty(Markers(app.Folder));

        app.Record(samples: 0);
        Assert.Single(Markers(app.Folder));
        app.Manager.Active = false;
        Assert.Empty(Markers(app.Folder));
    }

    private string NewFolder()
    {
        var folder = Path.Combine(_root, (++_folders).ToString());
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string DatabaseIn(string folder) => Path.Combine(folder, "DAQiFiDatabase.db");

    private static IDbContextFactory<LoggingContext> Contexts(string folder) => TestDatabase.Contexts(DatabaseIn(folder));

    private static string[] Markers(string folder) =>
        Directory.Exists(RecordingMarker.DirectoryFor(DatabaseIn(folder))!)
            ? Directory.GetFiles(RecordingMarker.DirectoryFor(DatabaseIn(folder))!)
            : [];

    private static List<string> Report(string folder)
    {
        var shown = new List<string>();
        RecordingMarker.ReportCut(Contexts(folder), shown.Add);
        return shown;
    }

    private App Start(string folder)
    {
        var app = new App(folder);
        _apps.Add(app);
        return app;
    }

    /// <summary>The data folder as a crash of <paramref name="app"/> leaves it now.</summary>
    private string Crash(App app)
    {
        var folder = NewFolder();
        File.Copy(DatabaseIn(app.Folder), DatabaseIn(folder));
        Directory.CreateDirectory(RecordingMarker.DirectoryFor(DatabaseIn(folder))!);
        foreach (var marker in Markers(app.Folder))
        {
            // Its length, not its content: Windows does not let another reader open a locked file.
            File.WriteAllBytes(
                Path.Combine(RecordingMarker.DirectoryFor(DatabaseIn(folder))!, Path.GetFileName(marker)),
                new byte[new FileInfo(marker).Length]);
        }

        return folder;
    }

    /// <summary>One run of the app on a data folder.</summary>
    private sealed class App : IDisposable
    {
        private readonly DatabaseLogger _writer;
        private readonly TestChannel _channel = new();

        public App(string folder)
        {
            Folder = folder;
            Contexts = TestDatabase.Contexts(DatabaseIn(folder));
            DatabaseMigrator.ApplyMigrations(Contexts, DatabaseIn(folder));
            Manager = new LoggingManager(Contexts, Path.Combine(folder, "profiles.xml"))
            {
                CurrentMode = LoggingMode.Stream,
                UiThread = new TestUiThread(),
            };
            _writer = new DatabaseLogger(Contexts);
            Manager.AddLogger(_writer);
            Manager.Subscribe(_channel);
        }

        public string Folder { get; }
        public IDbContextFactory<LoggingContext> Contexts { get; }
        public LoggingManager Manager { get; }

        /// <summary>Starts a recording and stores <paramref name="samples"/> samples. It stays open.</summary>
        public void Record(int samples)
        {
            Manager.Active = true;
            for (var i = 0; i < samples; i++)
            {
                _channel.Publish(new DataSample
                {
                    Value = i,
                    TimestampTicks = DateTime.UtcNow.Ticks + i,
                    DeviceName = "Nq1",
                    ChannelName = _channel.Name,
                    DeviceSerialNo = Serial,
                    Color = "#FF0000",
                    Type = ChannelType.Analog,
                });
                Manager.HandleDeviceMessage(_channel, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
            }

            Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(60)), "The writer did not finish.");
        }

        public void Dispose()
        {
            Manager.Active = false;
            _writer.Dispose();
        }
    }

    private sealed class TestChannel : AbstractChannel
    {
        public TestChannel() => DeviceSerialNo = Serial;

        public void Publish(DataSample sample) => NotifyChannelUpdated(this, sample);

        public override string Name { get; set; } = "AI0";
        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        public override int Index => 0;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Analog;
        public override bool IsActive => true;
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
