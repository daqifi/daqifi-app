using System.Diagnostics;
using System.Reflection;
using Daqifi.Core.Communication.Messages;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1037: a recording ended with a part of a frame. Core raises the samples of one device
/// frame one channel at a time, and <see cref="LoggingManager"/> admitted each one for itself. A
/// stop that came between two of them saved the frame's first channels only: 7 of 16 on the phone,
/// a last CSV row with 9 empty cells, and a sample count that is not a multiple of 16. A Record on
/// during a preview could start a session in the same way, in the middle of a frame.
/// </summary>
/// <remarks>
/// <para>
/// Every row runs the whole live path: a real Core device decodes the frames
/// (<see cref="CoreDecodingHarness"/>), the app publishes the samples and sends each frame's device
/// message, and a real <see cref="LoggingManager"/> hands them to a real <see cref="DatabaseLogger"/>
/// over a migrated SQLite file. The stop and the Record on come from a channel's update handler,
/// which runs on the thread that delivers the frame, between two of its channels. That is the
/// moment the UI thread's stop can come at on a device.
/// </para>
/// </remarks>
public sealed class WholeFrameSessionTests : IDisposable
{
    private const int Channels = 16;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "qa1037-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly CoreDecodingHarness _harness;
    private readonly List<AnalogChannel> _channels;

    public WholeFrameSessionTests()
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

        _harness = CoreDecodingHarness.Create(analogPorts: Channels);
        _harness.Device.DeviceMessageDispatched = message => _manager.HandleDeviceMessage(_harness.Device, message);
        _channels = Enumerable.Range(0, Channels).Select(_harness.EnableAnalog).ToList();
        _harness.Device.InitializeStreaming();
    }

    public void Dispose()
    {
        _manager.Active = false;
        _harness.Dispose();
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The issue: the phone's Stop comes after AI6 of frame 10 and before AI7. The session keeps
    /// frames 0 to 9, each with all 16 channels, and none of frame 10. Frame 10 never ends for the
    /// logger, so the next recording must not take its first frame as the rest of frame 10.
    /// </summary>
    /// <remarks>
    /// No await until every frame is fed: a device delivers all its frames on one thread, and the
    /// part frame is held for that thread.
    /// </remarks>
    [Fact]
    public async Task A_stop_between_two_channels_of_a_frame_saves_whole_frames_only()
    {
        var recorder = new LoggingManagerStreamRecorder(
            () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
        Assert.Null(recorder.Start(_channels));
        var session = _manager.Session;

        Task<RecordingResult>? stopped = null;
        var frame = 0;
        _channels[6].OnChannelUpdated += (_, _) =>
        {
            if (frame == 10) { stopped ??= recorder.StopAsync(); }
        };
        for (; frame <= 12; frame++)
        {
            Feed(frame);
        }

        Assert.NotNull(stopped);
        Assert.Null(recorder.Start(_channels));
        var next = _manager.Session;
        for (; frame <= 15; frame++)
        {
            Feed(frame);
        }

        var nextStopped = recorder.StopAsync();

        var result = await stopped!.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(result.IsSaved, result.Problem);
        Assert.Equal(10 * Channels, result.CommittedSamples);
        AssertWholeFrames(session, frames: 10);

        var nextResult = await nextStopped.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(nextResult.IsSaved, nextResult.Problem);
        AssertWholeFrames(next, frames: 3);
    }

    /// <summary>
    /// Issue #1455: the phone's Start comes after AI6 of frame 3, while the device streams. Nothing
    /// listened to AI0 to AI6, so AI7 looked like the first sample of a frame, and the recording
    /// began with 9 of 16 channels. It begins with frame 4.
    /// </summary>
    [Fact]
    public async Task A_start_between_two_channels_of_a_frame_begins_at_the_next_frame()
    {
        var recorder = new LoggingManagerStreamRecorder(
            () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
        var frame = 0;
        _channels[6].OnChannelUpdated += (_, _) =>
        {
            if (frame == 3) { Assert.Null(recorder.Start(_channels)); }
        };
        for (; frame < 10; frame++)
        {
            Feed(frame);
        }

        var session = _manager.Session;
        var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(result.IsSaved, result.Problem);
        AssertWholeFrames(session, frames: 6);
    }

    /// <summary>A start after the last channel of frame 3 takes no part of it, and all of frame 4.</summary>
    /// <remarks>A start before the first channel of a frame is in every other test: it keeps that frame.</remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(Channels - 1)]
    public void Active_between_two_channels_of_a_frame_begins_at_the_next_frame(int after)
    {
        SubscribeAll();
        var frame = 0;
        _channels[after].OnChannelUpdated += (_, _) =>
        {
            if (frame == 3) { _manager.Active = true; }
        };
        for (; frame < 10; frame++)
        {
            Feed(frame);
        }

        AssertWholeFrames(Stop(), frames: 6);
    }

    /// <summary>
    /// A whole frame arrives while the start connects the channels, half of them connected. The
    /// recording has no part of it.
    /// </summary>
    [Fact]
    public void A_frame_that_arrives_while_the_start_connects_the_channels_is_not_saved_in_part()
    {
        _manager.AddLogger(_writer);
        var connecting = false;
        for (var i = 0; i < Channels; i++)
        {
            _manager.Subscribe(i == Channels / 2
                ? ChannelThatReportsAConnect.Wrap(_channels[i], () =>
                {
                    if (connecting) { Feed(0); }
                })
                : _channels[i]);
        }

        connecting = true;
        _manager.Active = true;
        connecting = false;
        for (var frame = 1; frame < 5; frame++)
        {
            Feed(frame);
        }

        AssertWholeFrames(Stop(), frames: 4);
    }

    /// <summary>The device starts to stream after the recording, as on the desktop: no frame is lost.</summary>
    [Fact]
    public void The_first_frame_of_a_stream_that_starts_after_the_recording_is_saved()
    {
        StartRecording();
        for (var frame = 0; frame < 5; frame++)
        {
            Feed(frame);
        }

        AssertWholeFrames(Stop(), frames: 5);
    }

    /// <summary>
    /// The device sends one time point in two messages: AI0 to AI7 in the first, and AI8 to AI15 in
    /// the second. A start inside it takes nothing of it, whichever message it comes in.
    /// </summary>
    /// <remarks>
    /// Through the manager's own entry points, because Core gives all enabled analog channels of a
    /// message a value and so cannot decode half of them.
    /// </remarks>
    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(11)]
    public void A_start_inside_a_time_point_of_two_messages_begins_at_the_next_time_point(int after)
    {
        SubscribeAll();
        var start = DateTime.Now;
        for (var point = 0; point < 6; point++)
        {
            for (var i = 0; i < Channels; i++)
            {
                _channels[i].ActiveSample = new DataSample(_harness.Device, _channels[i], start.AddMilliseconds(point), i);
                if (point == 2 && i == after) { _manager.Active = true; }
                if (i is Channels / 2 - 1 or Channels - 1) { _manager.HandleDeviceMessage(_harness.Device, new DeviceMessage()); }
            }
        }

        AssertWholeFrames(Stop(), frames: 3);
    }

    /// <summary>
    /// Record on in the first of the two messages of a time point during a preview: the second
    /// message is a part of the time point too.
    /// </summary>
    [Fact]
    public void Record_on_inside_a_time_point_of_two_messages_begins_at_the_next_time_point()
    {
        StartPreview();
        var start = DateTime.Now;
        for (var point = 0; point < 6; point++)
        {
            for (var i = 0; i < Channels; i++)
            {
                _channels[i].ActiveSample = new DataSample(_harness.Device, _channels[i], start.AddMilliseconds(point), i);
                if (point == 2 && i == 3) { _manager.IsPreview = false; }
                if (i is Channels / 2 - 1 or Channels - 1) { _manager.HandleDeviceMessage(_harness.Device, new DeviceMessage()); }
            }
        }

        AssertWholeFrames(Stop(), frames: 3);
    }

    /// <summary>
    /// Two devices send a frame with the same timestamp on one thread. The first one had its frame
    /// before the start, the second one after it: the frame of the second is whole, and saved.
    /// </summary>
    [Fact]
    public void A_frame_of_another_device_with_the_same_timestamp_does_not_make_a_frame_a_part()
    {
        using var other = CoreDecodingHarness.Create(analogPorts: 2);
        other.Device.DeviceSerialNo = "SN-OTHER";
        var others = Enumerable.Range(0, 2).Select(other.EnableAnalog).ToList();
        SubscribeAll();
        foreach (var channel in others)
        {
            channel.DeviceSerialNo = other.Device.DeviceSerialNo;
            _manager.Subscribe(channel);
        }

        var time = DateTime.Now;
        SendTimePoint(_harness.Device, _channels, time);
        _manager.Active = true;
        SendTimePoint(other.Device, others, time);
        SendTimePoint(_harness.Device, _channels, time.AddMilliseconds(1));
        SendTimePoint(other.Device, others, time.AddMilliseconds(1));

        var session = Stop();
        using var context = _contexts.CreateDbContext();
        var samples = context.Samples.Where(s => s.LoggingSessionID == session.ID).ToList();
        Assert.Equal(2 * others.Count, samples.Count(s => s.DeviceSerialNo == "SN-OTHER"));
        Assert.Equal(Channels, samples.Count(s => s.DeviceSerialNo != "SN-OTHER"));
    }

    /// <summary>
    /// AI15 joins the recording after AI6 of frame 3. No other channel loses a sample, and AI15 has
    /// one from that frame on.
    /// </summary>
    [Fact]
    public void A_channel_that_joins_the_recording_inside_a_frame_costs_no_sample()
    {
        _manager.AddLogger(_writer);
        foreach (var channel in _channels.SkipLast(1)) { _manager.Subscribe(channel); }
        _manager.Active = true;
        var frame = 0;
        _channels[6].OnChannelUpdated += (_, _) =>
        {
            if (frame == 3) { _manager.Subscribe(_channels[^1]); }
        };
        for (; frame < 10; frame++)
        {
            Feed(frame);
        }

        var session = Stop();
        using var context = _contexts.CreateDbContext();
        var perChannel = context.Samples.Where(s => s.LoggingSessionID == session.ID)
            .GroupBy(s => s.ChannelName).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(7, perChannel[_channels[^1].RecordedName]);
        Assert.All(_channels.SkipLast(1), c => Assert.Equal(10, perChannel[c.RecordedName]));
    }

    /// <summary>
    /// The device sends nothing for 20 sample periods in the recording. The first frame after the
    /// gap is whole, and saved.
    /// </summary>
    [Fact]
    public void The_first_frame_after_a_gap_is_saved()
    {
        StartRecording();
        for (var frame = 0; frame < 5; frame++) { Feed(frame); }
        for (var frame = 25; frame < 30; frame++) { Feed(frame); }

        AssertWholeFrames(Stop(), frames: 10);
    }

    /// <summary>
    /// The start comes between a time point with digital values only, which is not saved (#817), and
    /// the frame after it. That frame is whole, and saved with its digital value.
    /// </summary>
    [Fact]
    public void A_start_after_a_digital_only_time_point_saves_the_next_frame()
    {
        using var harness = CoreDecodingHarness.Create(analogPorts: 2, digitalPorts: 1);
        harness.Device.DeviceMessageDispatched = message => _manager.HandleDeviceMessage(harness.Device, message);
        IChannel[] channels = [harness.EnableAnalog(0), harness.EnableAnalog(1), harness.EnableDigital(0)];
        harness.Device.InitializeStreaming();
        _manager.AddLogger(_writer);
        foreach (var channel in channels) { _manager.Subscribe(channel); }

        void Send(int frame, bool analog)
        {
            var message = new DaqifiOutMessage
            {
                MsgTimeStamp = CoreDecodingHarness.FirstCounter + (uint)frame * harness.TicksPerSample,
                DigitalData = Google.Protobuf.ByteString.CopyFrom(1)
            };
            if (analog) { message.AnalogInDataFloat.AddRange([1f, 2f]); }
            harness.Core.Feed(message);
        }

        Send(0, analog: true);
        Send(1, analog: false);
        _manager.Active = true;
        Send(2, analog: false);
        Send(3, analog: true);
        Send(4, analog: true);

        var session = Stop();
        using var context = _contexts.CreateDbContext();
        var points = context.Samples.Where(s => s.LoggingSessionID == session.ID)
            .GroupBy(s => s.TimestampTicks).Select(g => g.Count()).ToList();
        Assert.Equal([channels.Length, channels.Length], points);
    }

    /// <summary>
    /// Record on during a preview comes after AI6 of frame 3. The session starts at frame 4, the
    /// first frame that starts after it, and has no part of frame 3.
    /// </summary>
    [Fact]
    public void Record_on_between_two_channels_of_a_frame_starts_at_the_next_frame()
    {
        StartPreview();
        var frame = 0;
        _channels[6].OnChannelUpdated += (_, _) =>
        {
            if (frame == 3) { _manager.IsPreview = false; }
        };
        for (; frame < 10; frame++)
        {
            Feed(frame);
        }

        var session = _manager.Session;
        _manager.Active = false;

        WaitForWriter();
        AssertWholeFrames(session, frames: 6);
    }

    /// <summary>
    /// Record off and on again, both after AI6 of frame 3. The first session ends with frame 2, the
    /// second starts with frame 4, and frame 3, which started in the first, is in neither.
    /// </summary>
    [Fact]
    public void Record_off_and_on_inside_one_frame_gives_that_frame_to_neither_session()
    {
        StartPreview();
        _manager.IsPreview = false;
        var first = _manager.Session;
        var frame = 0;
        _channels[6].OnChannelUpdated += (_, _) =>
        {
            if (frame == 3 && _manager.Session == first)
            {
                _manager.IsPreview = true;
                _manager.IsPreview = false;
            }
        };
        for (; frame < 10; frame++)
        {
            Feed(frame);
        }

        var second = _manager.Session;
        _manager.Active = false;

        WaitForWriter();
        Assert.NotSame(first, second);
        AssertWholeFrames(first, frames: 3);
        AssertWholeFrames(second, frames: 6);
    }

    /// <summary>
    /// The race itself: frames stream on another thread while the test thread switches Record on and
    /// off. Whatever point each switch lands at, every saved timestamp has all 16 channels.
    /// </summary>
    /// <remarks>
    /// Each Record-on window stays open until a frame that started after Record on has been fed
    /// whole, so every window records, however late the scheduler runs the feeder. Fixed 3 ms
    /// windows recorded nothing on a busy CI runner (#1170). The feeder has its own thread, as a
    /// device's consumer has, and the test thread awaits between checks instead of blocking.
    /// </remarks>
    [Fact]
    public async Task Record_on_and_off_while_frames_stream_saves_whole_frames_only()
    {
        StartPreview();
        using var stop = new CancellationTokenSource();
        using var firstRecordOn = new ManualResetEventSlim();
        var fed = 0;
        // Below the device counter's wrap (2^32 ticks is about 10,000 frames at 100 Hz). From the
        // first Record on, so the frames cannot all go by in the preview.
        var feeder = Task.Factory.StartNew(() =>
        {
            if (!firstRecordOn.Wait(TimeSpan.FromSeconds(60)))
            {
                return;
            }

            for (var frame = 0; frame < 9_000 && !stop.IsCancellationRequested; frame++)
            {
                Feed(frame);
                Volatile.Write(ref fed, frame + 1);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var stalled = Stopwatch.StartNew();
        for (var i = 0; i < 8 && !feeder.IsCompleted; i++)
        {
            _manager.IsPreview = false;
            firstRecordOn.Set();

            // The frame being fed now can have started before Record on; the one after it cannot.
            var wholeFrameFed = Volatile.Read(ref fed) + 2;
            while (Volatile.Read(ref fed) < wholeFrameFed && !feeder.IsCompleted)
            {
                Assert.True(stalled.Elapsed < TimeSpan.FromSeconds(60), "The feeder stalled.");
                await Task.Delay(1);
            }

            _manager.IsPreview = true;
            await Task.Delay(1);
        }

        stop.Cancel();
        await feeder.WaitAsync(TimeSpan.FromSeconds(60));
        _manager.Active = false;

        WaitForWriter();
        using var context = _contexts.CreateDbContext();
        Assert.True(context.Samples.Any(), "No session recorded a sample; the test raced nothing.");
        var partFrames = context.Samples
            .GroupBy(s => new { s.LoggingSessionID, s.TimestampTicks })
            .Count(g => g.Count() != Channels);
        Assert.Equal(0, partFrames);
    }

    /// <summary>
    /// The same race with the run itself: Start and Stop land anywhere in a frame, also while the
    /// start connects the channels.
    /// </summary>
    [Fact]
    public async Task Start_and_stop_while_frames_stream_saves_whole_frames_only()
    {
        SubscribeAll();
        using var stop = new CancellationTokenSource();
        using var firstStarted = new ManualResetEventSlim();
        var fed = 0;
        // From the end of the first start on. All the frames take less time than that start can take, because it
        // is the one that opens the database. The later starts are short, and land in the stream.
        var feeder = Task.Factory.StartNew(() =>
        {
            if (!firstStarted.Wait(TimeSpan.FromSeconds(60)))
            {
                return;
            }

            for (var frame = 0; frame < 9_000 && !stop.IsCancellationRequested; frame++)
            {
                Feed(frame);
                Volatile.Write(ref fed, frame + 1);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var stalled = Stopwatch.StartNew();
        for (var i = 0; i < 20 && !feeder.IsCompleted; i++)
        {
            _manager.Active = true;
            firstStarted.Set();

            var wholeFrameFed = Volatile.Read(ref fed) + 2;
            while (Volatile.Read(ref fed) < wholeFrameFed && !feeder.IsCompleted)
            {
                Assert.True(stalled.Elapsed < TimeSpan.FromSeconds(60), "The feeder stalled.");
                await Task.Yield();
            }

            _manager.Active = false;
        }

        stop.Cancel();
        await feeder.WaitAsync(TimeSpan.FromSeconds(60));

        WaitForWriter();
        using var context = _contexts.CreateDbContext();
        Assert.True(context.Samples.Any(), "No session recorded a sample; the test raced nothing.");
        Assert.Equal(0, context.Samples
            .GroupBy(s => new { s.LoggingSessionID, s.TimestampTicks })
            .Count(g => g.Count() != Channels));
    }

    // ---- helpers -------------------------------------------------------------------------------

    private void SubscribeAll()
    {
        _manager.AddLogger(_writer);
        foreach (var channel in _channels)
        {
            _manager.Subscribe(channel);
        }
    }

    private void StartPreview()
    {
        SubscribeAll();
        _manager.IsPreview = true;
        _manager.Active = true;
    }

    private void StartRecording()
    {
        SubscribeAll();
        _manager.Active = true;
    }

    /// <summary>Stops the recording, waits until its samples are saved, and gives its session.</summary>
    private LoggingSession Stop()
    {
        var session = _manager.Session;
        _manager.Active = false;
        WaitForWriter();
        return session;
    }

    /// <summary>One value for each of <paramref name="channels"/>, and the device message that ends the frame.</summary>
    private void SendTimePoint(IStreamingDevice device, IReadOnlyList<IChannel> channels, DateTime time)
    {
        foreach (var channel in channels)
        {
            channel.ActiveSample = new DataSample(device, channel, time, 1);
        }

        _manager.HandleDeviceMessage(device, new DeviceMessage());
    }

    /// <summary>Feeds the frame at <paramref name="frame"/> sample periods from the start, one value per channel.</summary>
    private void Feed(int frame) =>
        _harness.Core.Feed(CoreDecodingHarness.FloatFrame(
            CoreDecodingHarness.FirstCounter + (uint)frame * _harness.TicksPerSample,
            [.. Enumerable.Range(0, Channels).Select(c => c / 8f)]));

    private void WaitForWriter()
    {
        _writer.WaitForIdle(TimeSpan.FromSeconds(20));
        Assert.False(_writer.HasUnsavedSamples, "The database writer did not finish.");
    }

    /// <summary>
    /// <paramref name="session"/> holds <paramref name="frames"/> timestamps, and each one has a
    /// sample of every channel.
    /// </summary>
    private void AssertWholeFrames(LoggingSession session, int frames)
    {
        using var context = _contexts.CreateDbContext();
        var perTimestamp = context.Samples
            .Where(s => s.LoggingSessionID == session.ID)
            .GroupBy(s => s.TimestampTicks)
            .Select(g => new { g.Key, Channels = g.Select(s => s.ChannelName).Distinct().Count(), Samples = g.Count() })
            .ToList();

        Assert.Equal(frames, perTimestamp.Count);
        Assert.All(perTimestamp, t =>
        {
            Assert.Equal(Channels, t.Channels);
            Assert.Equal(Channels, t.Samples);
        });
    }

    /// <summary>A channel that says when something connects to its samples. All else is the real channel.</summary>
    public class ChannelThatReportsAConnect : DispatchProxy
    {
        private IChannel _channel = null!;
        private Action _connect = null!;

        public static IChannel Wrap(IChannel channel, Action connect)
        {
            var proxy = Create<IChannel, ChannelThatReportsAConnect>();
            var self = (ChannelThatReportsAConnect)(object)proxy;
            self._channel = channel;
            self._connect = connect;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "add_" + nameof(IChannel.OnChannelUpdated)) { _connect(); }
            return targetMethod.Invoke(_channel, args);
        }
    }
}
