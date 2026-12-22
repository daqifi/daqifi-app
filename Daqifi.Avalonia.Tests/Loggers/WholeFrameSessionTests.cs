using System.Diagnostics;
using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Channel;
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
            CurrentMode = LoggingMode.Stream,
            MarshalToUiThread = action => action()
        };
        _writer = new DatabaseLogger(_contexts);
        typeof(DatabaseLogger)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_writer, (Action<Action>)(action => action()));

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

    // ---- helpers -------------------------------------------------------------------------------

    private void StartPreview()
    {
        _manager.AddLogger(_writer);
        foreach (var channel in _channels)
        {
            _manager.Subscribe(channel);
        }

        _manager.IsPreview = true;
        _manager.Active = true;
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
}
