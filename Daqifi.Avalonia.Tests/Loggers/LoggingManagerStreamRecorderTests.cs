using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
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
/// PR #609 review: the phone's recorder reported a session as saved as soon as it entered the
/// in-memory list, before the background writer had committed its samples. APP LOGS lists only a
/// session with a committed sample, so the user could open it and find nothing. These tests drive
/// the REAL <see cref="LoggingManagerStreamRecorder"/> over a real <see cref="LoggingManager"/>, a
/// real <see cref="DatabaseLogger"/> and a migrated SQLite file, with the writer paused.
/// </summary>
public sealed class LoggingManagerStreamRecorderTests : IDisposable
{
    private const string Serial = "SERIAL-REC";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "recorder-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly ConnectionManager _connections = new(() => [], _ => { });
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly TestChannel _channel = new("AI0", Serial);

    public LoggingManagerStreamRecorderTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"), _connections)
        {
            CurrentMode = LoggingMode.Stream
        };
        _writer = new DatabaseLogger(_contexts);
    }

    public void Dispose()
    {
        _writer.ResumeConsumer();
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private LoggingManagerStreamRecorder Recorder(TimeSpan commitWait) =>
        new(() => _manager, () => _contexts, _ => _writer, commitWait);

    /// <summary>One whole frame: the sample, then the device message that ends the frame (#1037).</summary>
    private void Sample(double value)
    {
        _manager.HandleChannelUpdate(_channel, new DataSample
        {
            Value = value,
            TimestampTicks = DateTime.UtcNow.Ticks,
            DeviceName = "Nq1",
            ChannelName = _channel.Name,
            DeviceSerialNo = Serial,
            Color = "#FF0000",
            Type = ChannelType.Analog,
        });
        _manager.HandleDeviceMessage(_channel, new DeviceMessage { DeviceName = "Nq1", DeviceSerialNo = Serial });
    }

    /// <summary>
    /// #1039, Codex review of #1042: the session row is saved on the UI thread, so a start must not wait
    /// there for a rewrite that does not stop. It refuses and says why. A later start works, and it
    /// holds the store only while its session opens.
    /// </summary>
    [Fact]
    public async Task A_start_beside_a_rewrite_that_does_not_stop_is_refused_and_a_later_start_works()
    {
        var gate = new SessionStoreGate();
        gate.ImportEnded += () => Assert.Fail("The start of a recording is not the end of an import.");
        var recorder = new LoggingManagerStreamRecorder(() => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(5), gate);

        using (var rewrite = gate.TryBeginRewrite())
        {
            Assert.NotNull(rewrite);
            Assert.Equal(LoggingManagerStreamRecorder.WaitsForDeleteMessage, recorder.Start([_channel]));
            Assert.False(_manager.Active);
        }

        Assert.Null(recorder.Start([_channel]));
        Assert.True(_manager.Active);
        Assert.False(gate.IsImportRunning, "The open recording must not keep the store claimed.");
        Assert.Same(gate, _manager.SessionStore); // for the late save of a sample count (#1676)
        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Stop_is_not_confirmed_until_the_paused_writer_commits_the_samples()
    {
        var recorder = Recorder(TimeSpan.FromSeconds(20));
        Assert.Null(recorder.Start([_channel]));
        _writer.SuspendConsumer();
        Sample(1.5);

        var stop = recorder.StopAsync();
        Assert.False(_manager.Active, "The session must close at once, on the calling thread.");
        await Task.Delay(500);
        Assert.False(stop.IsCompleted, "The stop was confirmed while the sample was not yet in SQLite.");

        _writer.ResumeConsumer();
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(result.IsSaved);
        Assert.Equal(1, result.CommittedSamples);
        Assert.Equal(_manager.Session.Name, result.SessionName);
        await using var context = await _contexts.CreateDbContextAsync();
        Assert.Equal(1, await context.Samples.CountAsync(s => s.LoggingSessionID == _manager.Session.ID));
    }

    [Fact]
    public async Task A_writer_that_does_not_finish_in_time_is_reported_and_never_called_saved()
    {
        var recorder = Recorder(TimeSpan.FromMilliseconds(400));
        Assert.Null(recorder.Start([_channel]));
        _writer.SuspendConsumer();
        Sample(2.5);

        var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(result.IsSaved);
        Assert.NotNull(result.Problem);
    }

    /// <summary>
    /// The next recording started while the stop of the last one waited for the writer. The wait was
    /// for the samples of every recording, and the next one brings samples all the time, so the phone
    /// said that a saved recording was not saved (#1505 corrected this for the desktop).
    /// </summary>
    /// <remarks>The writer is paused with one sample of another recording, so that sample is there
    /// during the whole wait.</remarks>
    [Fact]
    public async Task Stop_is_confirmed_while_the_writer_holds_a_sample_of_the_next_recording()
    {
        var recorder = Recorder(TimeSpan.FromSeconds(3));
        Assert.Null(recorder.Start([_channel]));
        Sample(1.5);
        var session = _manager.Session;
        Assert.True(_writer.WaitForIdle(TimeSpan.FromSeconds(20), session.ID), "The writer did not store the sample.");
        _writer.SuspendConsumer();
        try
        {
            _writer.Log(new DataSample
            {
                LoggingSessionID = session.ID + 1,
                Value = 2.5,
                TimestampTicks = DateTime.UtcNow.Ticks,
                DeviceName = "Nq1",
                ChannelName = _channel.Name,
                DeviceSerialNo = Serial,
                Color = "#FF0000",
                Type = ChannelType.Analog,
            });

            var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(_writer.HasUnsavedSamples, "The sample of the next recording is gone.");
            Assert.Null(result.Problem);
            Assert.Equal(session.Name, result.SessionName);
            Assert.Equal(1, result.CommittedSamples);
        }
        finally
        {
            _writer.ClearBuffer(); // The other recording has no row in the database.
            _writer.ResumeConsumer();
        }
    }

    [Fact]
    public async Task A_recording_with_no_sample_is_not_saved_and_has_no_problem()
    {
        var recorder = Recorder(TimeSpan.FromSeconds(5));
        Assert.Null(recorder.Start([_channel]));

        var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(result.IsSaved);
        Assert.Null(result.Problem);
        Assert.Equal(0, result.CommittedSamples);
    }

    [Fact]
    public async Task Stop_with_no_open_session_completes_at_once()
    {
        var result = await Recorder(TimeSpan.FromSeconds(5)).StopAsync();

        Assert.Null(result.SessionName);
        Assert.False(result.IsSaved);
    }

    /// <summary>
    /// The picker on Live Graph turns a channel off at the board only, so the channel of the last
    /// recording was still subscribed. The next session then listed a channel that has no samples.
    /// </summary>
    [Fact]
    public async Task A_channel_that_was_turned_off_is_not_in_the_next_recording()
    {
        var recorder = Recorder(TimeSpan.FromSeconds(20));
        var turnedOff = new TestChannel("AI1", Serial);
        _connections.ConnectedDevices.Add(new RecordingStreamingDevice(Serial));
        Assert.Null(recorder.Start([_channel, turnedOff]));
        Assert.Equal(["AI0", "AI1"], await ChannelsOfTheSessionAsync());
        await recorder.StopAsync();

        Assert.Null(recorder.Start([_channel]));

        Assert.Equal(["AI0"], await ChannelsOfTheSessionAsync());
        await recorder.StopAsync();
    }

    private async Task<IEnumerable<string>> ChannelsOfTheSessionAsync()
    {
        await using var context = await _contexts.CreateDbContextAsync();
        var device = await context.SessionDeviceMetadata.SingleAsync(m => m.LoggingSessionID == _manager.Session.ID);
        return device.ReadChannels().Select(c => c.Name).Order();
    }

    private sealed class TestChannel : AbstractChannel
    {
        private string _name;

        public TestChannel(string name, string serial)
        {
            _name = name;
            DeviceSerialNo = serial;
        }

        public override string Name
        {
            get => _name;
            set => _name = value;
        }

        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        public override int Index => _name == "AI1" ? 1 : 0;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type => ChannelType.Analog;
        // Core 2.0 makes the production IsActive read-only; a test sets this double's.
        public override bool IsActive => Active;

        public bool Active { get; set; }
        public override bool IsDigital => false;
        public override bool IsAnalog => true;
    }
}
