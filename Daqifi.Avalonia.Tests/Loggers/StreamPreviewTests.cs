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

    /// <summary>A sample as the device path delivers it: through the channel's update event.</summary>
    private void Sample(double value) =>
        _channel.Publish(new DataSample
        {
            Value = value,
            TimestampTicks = DateTime.UtcNow.Ticks,
            DeviceName = "Nq1",
            ChannelName = _channel.Name,
            DeviceSerialNo = Serial,
            Color = "#FF0000",
            Type = ChannelType.Analog,
        });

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

    private sealed class CountingLogger : ILogger
    {
        private int _samples;
        public int Samples => Volatile.Read(ref _samples);
        public void Log(DataSample dataSample) => Interlocked.Increment(ref _samples);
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
        public override ChannelType Type => ChannelType.Analog;
        public override bool IsActive => true;
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
