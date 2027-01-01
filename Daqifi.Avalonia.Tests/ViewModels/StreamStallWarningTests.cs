using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using DeviceLabels = Daqifi.Desktop.Device.DeviceLabels;
using DeviceMode = Daqifi.Desktop.Device.DeviceMode;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;
using StreamStallWatch = Daqifi.Desktop.Device.StreamStallWatch;
using TakenStreamCheck = Daqifi.Desktop.Device.TakenStreamCheck;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1152: the board's WiFi went mute in the middle of a recording, and for 74 s the Live
/// Graph kept a full window of trace while REC and ELAPSED ran on. Now the elapsed clock's tick
/// judges each streaming device: a warning after <see cref="StreamStallWatch.WarnAfter"/> with no
/// frame, cleared when frames come again, and the drop teardown after
/// <see cref="StreamStallWatch.LostAfter"/>.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/> because the <see cref="DaqifiViewModel.IsLogging"/> setter
/// writes through <c>LoggingManager.Instance</c>. The 1 Hz <see cref="DispatcherTimer"/> never fires
/// without a running dispatcher, so the tests move the clock and raise the tick by hand.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class StreamStallWarningTests : IDisposable
{
    private const int RateHz = 100;

    private readonly ManualClock _clock = new();
    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-WIFI", ConnectionType.Wifi) { StreamingFrequency = RateHz };
    private readonly List<(IStreamingDevice Device, string Reason)> _declaredLost = [];
    private readonly List<IStreamingDevice> _asked = [];
    private Func<Task<bool>> _boardAnswer = () => Task.FromResult(false);

    public StreamStallWarningTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService())
        {
            LoggingClock = _clock,
            TakenStreams = new TakenStreamCheck { Ask = device => { _asked.Add(device); return _boardAnswer(); } },
        };
        _viewModel.DeclareDeviceLost = (device, reason) => _declaredLost.Add((device, reason));
        _viewModel.ConnectedDevices.Add(_device);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI0", _device.DeviceSerialNo));
    }

    /// <summary>The name the app shows for the device.</summary>
    private string Label => DeviceLabels.For(_device);

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel.Dispose();
    }

    [Fact]
    public void A_stream_that_stops_shows_the_warning_after_the_threshold_and_it_clears_when_data_resumes()
    {
        StartStreamWithFrames();

        SilentSeconds(4);
        Assert.False(_viewModel.IsStreamStalled);
        Assert.Equal("", _viewModel.StreamStallMessage);

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.IsStreamStalled));
        SilentSeconds(1);
        Assert.True(_viewModel.IsStreamStalled);
        Assert.Equal($"No data from {Label} for 5 s. Check the WiFi connection.", _viewModel.StreamStallMessage);
        Assert.NotEmpty(announced);

        SilentSeconds(3);
        Assert.Equal($"No data from {Label} for 8 s. Check the WiFi connection.", _viewModel.StreamStallMessage);

        FrameSecond();
        Assert.False(_viewModel.IsStreamStalled);
        Assert.Equal("", _viewModel.StreamStallMessage);
        Assert.True(_viewModel.IsLogging, "The warning must not stop the session.");
        Assert.Empty(_declaredLost);
    }

    [Fact]
    public void A_stream_silent_for_the_lost_time_is_declared_lost_with_a_reason_that_names_the_device()
    {
        StartStreamWithFrames();

        SilentSeconds((int)StreamStallWatch.LostAfter(RateHz).TotalSeconds - 1);
        Assert.Empty(_declaredLost);
        Assert.True(_viewModel.IsStreamStalled);

        SilentSeconds(1);
        var (device, reason) = Assert.Single(_declaredLost);
        Assert.Same(_device, device);
        Assert.Equal($"{Label} sent no data for 30 s, so the app treats its connection as lost.", reason);
        // Until the teardown removes the device, the Live Graph keeps saying why.
        Assert.True(_viewModel.IsStreamStalled);
    }

    /// <summary>
    /// #1645: another program took the stream over WiFi, and the app told the user to check the USB cable. The board is
    /// asked one time for each silence, when the connection would count as lost. It answered, so it is not lost.
    /// </summary>
    [Fact]
    public void A_stream_that_another_program_took_says_so_and_is_not_declared_lost()
    {
        var usb = UseUsbDevice();
        _boardAnswer = () => Task.FromResult(true);
        StartStreamWithFrames(usb);

        SilentSeconds(29);
        Assert.Empty(_asked);
        SilentSeconds(35);

        Assert.Equal(
            $"No data from {DeviceLabels.For(usb)} for 64 s. Another program took the stream of the device. "
            + "Stop it in that program, then press STOP and START here.",
            _viewModel.StreamStallMessage);
        Assert.Same(usb, Assert.Single(_asked));
        Assert.Empty(_declaredLost);

        FrameSecond(usb);
        SilentSeconds(30);
        Assert.Equal(2, _asked.Count);
    }

    /// <summary>
    /// The question takes frames that come at the same time, so a stream that pauses and goes on gets none
    /// (review of PR #1664). A question that waits for its answer holds back the lost connection.
    /// </summary>
    [Fact]
    public async Task A_stream_that_only_paused_is_not_asked_and_a_late_answer_counts()
    {
        var usb = UseUsbDevice();
        var answer = new TaskCompletionSource<bool>();
        _boardAnswer = () => answer.Task;
        StartStreamWithFrames(usb);

        SilentSeconds(29);
        FrameSecond(usb);
        Assert.False(_viewModel.IsStreamStalled);
        Assert.Empty(_asked);

        SilentSeconds(31);
        Assert.Single(_asked);
        Assert.Empty(_declaredLost);

        answer.SetResult(false);
        await Eventually.True(() => _viewModel.TakenStreams.Judge(usb) == TakenStreamCheck.Verdict.NotTaken);
        SilentSeconds(1);
        Assert.Same(usb, Assert.Single(_declaredLost).Device);
    }

    /// <summary>
    /// The same with a real board connection: a stream that pauses for less than the lost time gets no command, and
    /// each frame after the pause arrives.
    /// </summary>
    [Fact]
    public void A_real_device_gets_no_question_in_a_pause_and_keeps_every_later_frame()
    {
        using var harness = CoreDecodingHarness.Create();
        var channel = harness.EnableAnalog(0);
        _viewModel.ConnectedDevices.Remove(_device);
        _viewModel.ActiveInputChannels.Clear();
        _viewModel.ConnectedDevices.Add(harness.Device);
        _viewModel.ActiveInputChannels.Add(channel);
        _boardAnswer = () => harness.Device.IsTakenByAnotherProgramAsync();
        _viewModel.IsLogging = true;
        Assert.Equal(DeviceMode.StreamToApp, harness.Device.Mode);
        Tick();
        var fed = 0u;
        void FeedForASecond()
        {
            for (var i = 0; i < 10; i++)
            {
                harness.Core.Feed(CoreDecodingHarness.FloatFrame(
                    CoreDecodingHarness.FirstCounter + fed++ * harness.TicksPerSample, 1f));
            }

            _clock.Advance(TimeSpan.FromSeconds(1));
            Tick();
        }

        FeedForASecond();
        harness.Transport.ClearSent();

        SilentSeconds(29);
        Assert.True(_viewModel.IsStreamStalled);
        FeedForASecond();

        Assert.False(_viewModel.IsStreamStalled);
        Assert.Equal("", harness.Transport.SentText);
        Assert.Equal(20, harness.Device.ReceivedStreamFrameCount);
    }

    /// <summary>No answer or "no": the advice and the lost connection stay as they were.</summary>
    [Theory]
    [InlineData("no")]
    [InlineData("fails")]
    public void A_silent_usb_board_that_names_no_other_program_is_a_matter_of_the_cable(string answer)
    {
        var usb = UseUsbDevice();
        _boardAnswer = () => answer switch
        {
            "no" => Task.FromResult(false),
            _ => throw new InvalidOperationException("gone"),
        };
        StartStreamWithFrames(usb);

        SilentSeconds(5);
        Assert.Equal($"No data from {DeviceLabels.For(usb)} for 5 s. Check the USB cable. If another program uses the device, stop it there.", _viewModel.StreamStallMessage);
        SilentSeconds(25);
        Assert.Same(usb, Assert.Single(_declaredLost).Device);
        Assert.Single(_asked);
    }

    /// <summary>The question goes over USB only, so a silent WiFi board is lost as before.</summary>
    [Fact]
    public void A_silent_wifi_board_is_not_asked()
    {
        StartStreamWithFrames();

        SilentSeconds(30);

        Assert.Single(_declaredLost);
        Assert.Empty(_asked);
    }

    /// <summary>A lost device never sends data again, so nothing forgets it. The check must not keep it in memory.</summary>
    [Fact]
    public void A_lost_device_is_not_kept_in_memory()
    {
        var check = new TakenStreamCheck { Ask = _ => Task.FromResult(false) };
        var lost = JudgeANewDevice(check);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(lost.IsAlive);
        GC.KeepAlive(check);
    }

    // Its own method, so that no local of the test holds the device.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference JudgeANewDevice(TakenStreamCheck check)
    {
        var device = new RecordingStreamingDevice("Nq1-USB-LOST", ConnectionType.Usb);
        Assert.Equal(TakenStreamCheck.Verdict.NotTaken, check.Judge(device));
        return new WeakReference(device);
    }

    private RecordingStreamingDevice UseUsbDevice()
    {
        _viewModel.ConnectedDevices.Remove(_device);
        _viewModel.ActiveInputChannels.Clear();
        var usb = new RecordingStreamingDevice("Nq1-USB-1645", ConnectionType.Usb) { StreamingFrequency = RateHz };
        _viewModel.ConnectedDevices.Add(usb);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI0", usb.DeviceSerialNo));
        return usb;
    }

    /// <summary>
    /// Seen with two boards: one lost its USB power for 12 s. The app connected it again, and it sent nothing until
    /// STOP while the other one went on. A board that the user connects for the first time in the run is no news.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_board_that_is_connected_again_in_a_run_says_that_it_sends_no_data(bool isSameBoard)
    {
        var usb = new RecordingStreamingDevice("Nq1-USB-BACK", ConnectionType.Usb) { StreamingFrequency = RateHz };
        _viewModel.ConnectedDevices.Add(usb);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI0", usb.DeviceSerialNo));
        StartStreamWithFrames();

        _viewModel.ConnectedDevices.Remove(usb);
        FrameSecond();
        Assert.Equal("", _viewModel.StreamStallMessage);

        var back = new RecordingStreamingDevice(isSameBoard ? usb.DeviceSerialNo : "Nq1-USB-NEW", ConnectionType.Usb) { StreamingFrequency = RateHz };
        _viewModel.ConnectedDevices.Add(back);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI1", back.DeviceSerialNo));
        for (var i = 0; i < 60; i++) { FrameSecond(); }

        Assert.Equal(
            isSameBoard ? $"{DeviceLabels.For(back)} is connected again, but it sends no data in this run. To get its data, press STOP and then START." : "",
            _viewModel.StreamStallMessage);
        Assert.Empty(_declaredLost);

        _viewModel.IsLogging = false;
        Assert.Equal("", _viewModel.StreamStallMessage);
    }

    /// <summary>At 1 Hz the warning time is 20 s, so the 1 s between two samples never shows it.</summary>
    [Fact]
    public void A_one_hertz_stream_shows_no_warning_between_samples()
    {
        _device.StreamingFrequency = 1;
        StartStreamWithFrames();

        for (var i = 0; i < 60; i++)
        {
            FrameSecond();
            Assert.False(_viewModel.IsStreamStalled, $"Warned at second {i}: {_viewModel.StreamStallMessage}");
        }

        SilentSeconds(19);
        Assert.False(_viewModel.IsStreamStalled);
        SilentSeconds(1);
        Assert.True(_viewModel.IsStreamStalled);
    }

    /// <summary>
    /// Review of PR #1162: the device sends a burst before the first tick of the elapsed clock and
    /// then goes mute. The burst puts data on the plot, so the first-sample hint does not show, and
    /// the stall warning must.
    /// </summary>
    [Fact]
    public void A_burst_before_the_first_tick_and_then_silence_shows_the_warning_and_is_declared_lost()
    {
        _device.ReceivedStreamFrameCount = 1000;   // an earlier stream
        _viewModel.IsLogging = true;
        _device.ReceivedStreamFrameCount += 50;

        SilentSeconds(1);
        Assert.False(_viewModel.IsStreamStalled);
        SilentSeconds(5);
        Assert.True(_viewModel.IsStreamStalled, "A burst before the first tick hid the stall.");

        SilentSeconds(24);
        Assert.Empty(_declaredLost);
        SilentSeconds(1);
        Assert.Same(_device, Assert.Single(_declaredLost).Device);
    }

    /// <summary>
    /// The STARTING STREAM state speaks for a stream with no first frame yet (#860), so the warning
    /// waits for the first frame.
    /// </summary>
    [Fact]
    public void A_stream_with_no_first_frame_shows_no_stall_warning()
    {
        _viewModel.IsLogging = true;

        SilentSeconds(60);

        Assert.False(_viewModel.IsStreamStalled);
        Assert.Empty(_declaredLost);
    }

    /// <summary>A device with no input on has nothing to send.</summary>
    [Fact]
    public void A_device_with_no_input_on_is_not_judged()
    {
        StartStreamWithFrames();
        _viewModel.ActiveInputChannels.Clear();

        SilentSeconds(60);

        Assert.False(_viewModel.IsStreamStalled);
        Assert.Empty(_declaredLost);
    }

    [Fact]
    public void Stopping_the_stream_clears_the_warning()
    {
        StartStreamWithFrames();
        SilentSeconds(6);
        Assert.True(_viewModel.IsStreamStalled);

        _viewModel.IsLogging = false;

        Assert.False(_viewModel.IsStreamStalled);
        Assert.Equal("", _viewModel.StreamStallMessage);
    }

    /// <summary>
    /// #1262: on firmware 3.9.1 the board's WiFi console can stop answering at the stream start, and
    /// no sample comes. STOP and START do not bring it back; switching the board off and on does.
    /// A USB stream keeps the STOP and START line.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi,
        "No data yet. The device may have stopped answering. Push STOP. " +
        "Switch the device off and then on, wait 30 s, and connect again.")]
    [InlineData(ConnectionType.Usb,
        "No data yet. Check the device connection, then press STOP and START again.")]
    public void A_stream_with_no_first_sample_names_the_step_for_its_connection(
        ConnectionType connectionType, string expected)
    {
        _viewModel.ConnectedDevices.Remove(_device);
        _viewModel.ActiveInputChannels.Clear();
        var device = new RecordingStreamingDevice("Nq1-FIRST-1262", connectionType);
        _viewModel.ConnectedDevices.Add(device);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI0", device.DeviceSerialNo));
        _viewModel.IsLogging = true;

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.FirstSampleOverdueHint));
        _clock.Advance(DaqifiViewModel.FirstSampleHintDelay);
        Tick();

        Assert.True(_viewModel.IsFirstSampleOverdue);
        Assert.Equal(expected, _viewModel.FirstSampleOverdueHint);
        Assert.NotEmpty(announced);
    }

    /// <summary>Starts a stream and has the device send frames for 2 s.</summary>
    private void StartStreamWithFrames(RecordingStreamingDevice? device = null)
    {
        _viewModel.IsLogging = true;
        Assert.Equal(DeviceMode.StreamToApp, (device ?? _device).Mode);
        Tick();
        FrameSecond(device);
        FrameSecond(device);
    }

    /// <summary>One second in which the device sends frames, then the tick.</summary>
    private void FrameSecond(RecordingStreamingDevice? device = null)
    {
        device ??= _device;
        device.ReceivedStreamFrameCount += device.StreamingFrequency;
        _clock.Advance(TimeSpan.FromSeconds(1));
        Tick();
    }

    /// <summary>Seconds in which the device sends nothing, with a tick at the end of each.</summary>
    private void SilentSeconds(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            Tick();
        }
    }

    /// <summary>Raises the elapsed clock's 1 Hz tick through its handler.</summary>
    private void Tick()
    {
        var timer = (DispatcherTimer?)typeof(DaqifiViewModel)
            .GetField("_loggingElapsedTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_viewModel);
        Assert.NotNull(timer);
        typeof(DaqifiViewModel)
            .GetMethod("OnLoggingElapsedTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_viewModel, [timer, EventArgs.Empty]);
    }

    private List<string> AnnouncementsOf(string propertyName)
    {
        var seen = new List<string>();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == propertyName) { seen.Add(propertyName); }
        };
        return seen;
    }
}
