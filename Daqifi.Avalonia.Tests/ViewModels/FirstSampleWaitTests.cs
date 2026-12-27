using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1108: the header said REC ON and its clock ran while no sample had arrived, so a user could
/// believe that the time was recorded. Until the first sample the header now says that it waits, and
/// the clock starts at that sample.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/>, and with the tick raised by hand, for the reasons in
/// <see cref="StreamStallWarningTests"/>.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class FirstSampleWaitTests : IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly DaqifiViewModel _viewModel;
    private readonly LivePlotFeed _plot;
    private readonly RecordingStreamingDevice _device = new("Nq1-WAIT-A", ConnectionType.Wifi) { StreamingFrequency = 100 };
    private readonly RecordingStreamingDevice _second = new("Nq1-WAIT-B") { StreamingFrequency = 100 };
    private readonly List<IStreamingDevice> _declaredLost = [];

    public FirstSampleWaitTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock, SdLogClock = _clock };
        _viewModel.DeclareDeviceLost = (device, _) => _declaredLost.Add(device);
        _plot = new LivePlotFeed(_viewModel);
        Connect(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel.Dispose();
        _plot.Dispose();
    }

    [Fact]
    public void A_late_first_sample_ends_the_wait_and_starts_the_clock()
    {
        _viewModel.IsRecording = true;
        Seconds(7);

        Assert.True(_viewModel.IsRecording);
        Assert.True(_viewModel.IsWaitingForFirstSample);
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);

        var announced = new List<string?>();
        _viewModel.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        SampleFrom(_device);

        Assert.False(_viewModel.IsWaitingForFirstSample);
        Assert.Contains(nameof(DaqifiViewModel.IsWaitingForFirstSample), announced);
        Assert.Contains(nameof(DaqifiViewModel.LoggingElapsed), announced);
        Seconds(30, _device);
        Assert.Equal("00:00:30", _viewModel.LoggingElapsed);
    }

    [Fact]
    public void A_stream_that_never_sends_keeps_waiting_and_says_what_to_do()
    {
        _viewModel.IsRecording = true;
        Seconds(60);

        Assert.True(_viewModel.IsWaitingForFirstSample);
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        Assert.True(_viewModel.IsFirstSampleOverdue);
        Assert.StartsWith("No data yet.", _viewModel.FirstSampleOverdueHint, StringComparison.Ordinal);
        Assert.False(_viewModel.IsStreamStalled);
    }

    [Fact]
    public void A_stop_before_the_first_sample_ends_the_wait_and_the_next_run_waits_again()
    {
        _viewModel.IsRecording = true;
        Seconds(3);

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.IsWaitingForFirstSample);
        Assert.False(_viewModel.IsLogging);
        Assert.Equal(DaqifiViewModel.NoSamplesRecordedNotice, _viewModel.RecordingOutcome);

        _viewModel.IsRecording = true;
        Assert.True(_viewModel.IsWaitingForFirstSample);
    }

    /// <summary>The trace of the last run is still on the plot when the next run starts.</summary>
    [Fact]
    public void A_run_after_an_earlier_run_waits_for_its_own_first_sample()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        _viewModel.ToggleStreamCommand.Execute(null);
        Assert.True(_viewModel.Plotter.HasPlotData);

        _viewModel.IsRecording = true;
        Seconds(4);
        Assert.True(_viewModel.IsWaitingForFirstSample);

        SampleFrom(_device);
        Seconds(2, _device);
        Assert.Equal("00:00:02", _viewModel.LoggingElapsed);
    }

    [Fact]
    public void Rec_on_during_a_running_stream_counts_at_once()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        Seconds(20, _device);

        _viewModel.IsRecording = true;

        Assert.False(_viewModel.IsWaitingForFirstSample);
        Seconds(5, _device);
        Assert.Equal("00:00:05", _viewModel.LoggingElapsed);
    }

    /// <summary>The hint counts from the start of the stream, so REC does not hold it back.</summary>
    [Fact]
    public void Rec_on_while_a_preview_waits_goes_on_waiting()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        Seconds(8);

        _viewModel.IsRecording = true;
        Seconds(2);

        Assert.True(_viewModel.IsWaitingForFirstSample);
        Assert.True(_viewModel.IsFirstSampleOverdue);
        SampleFrom(_device);
        Seconds(3, _device);
        Assert.Equal("00:00:03", _viewModel.LoggingElapsed);
    }

    /// <summary>The plot has data, but the recording has none until the stream comes back.</summary>
    [Fact]
    public void Rec_on_while_the_stream_is_silent_waits_until_data_comes_again()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        Seconds(1, _device);
        Seconds(8);
        Assert.True(_viewModel.IsStreamStalled);

        _viewModel.IsRecording = true;
        Seconds(4);
        Assert.True(_viewModel.IsWaitingForFirstSample);
        Assert.True(_viewModel.IsStreamStalled);

        Seconds(1, _device);
        Assert.False(_viewModel.IsWaitingForFirstSample);
        Seconds(5, _device);
        Assert.Equal("00:00:05", _viewModel.LoggingElapsed);
    }

    /// <summary>
    /// Review of PR #1365: a pause of the tick clears the no-data warning, and no data came. The
    /// pause can be before REC or after it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pause_of_the_tick_does_not_end_the_wait_of_a_silent_stream(bool pauseBeforeRec)
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        Seconds(1, _device);
        Seconds(8);
        Assert.True(_viewModel.IsStreamStalled);

        if (pauseBeforeRec) { Pause(); }
        _viewModel.IsRecording = true;
        if (!pauseBeforeRec) { Pause(); }
        Seconds(2);

        Assert.True(_viewModel.IsWaitingForFirstSample);
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);

        Seconds(1, _device);
        Assert.False(_viewModel.IsWaitingForFirstSample);
        Seconds(3, _device);
        Assert.Equal("00:00:03", _viewModel.LoggingElapsed);

        void Pause()
        {
            _clock.Advance(StreamStallWatch.PauseGap + TimeSpan.FromSeconds(2));
            Seconds(1);
            Assert.False(_viewModel.IsStreamStalled);
        }
    }

    /// <summary>Data that came back between the last tick and REC: the stream sends, so nothing waits.</summary>
    [Fact]
    public void Rec_on_just_after_a_silent_stream_sends_again_counts_at_once()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        Seconds(1, _device);
        Seconds(8);
        SampleFrom(_device);

        _viewModel.IsRecording = true;

        Assert.False(_viewModel.IsWaitingForFirstSample);
    }

    [Fact]
    public void A_second_device_that_never_sends_gets_a_warning_and_the_recording_counts()
    {
        Connect(_second);
        _viewModel.IsRecording = true;
        Seconds(3);
        SampleFrom(_device);
        Seconds(5, _device);
        Assert.False(_viewModel.IsWaitingForFirstSample);
        Assert.False(_viewModel.IsStreamStalled);

        Seconds(1, _device);
        Assert.Equal(
            $"Waiting for the first data from {DeviceLabels.For(_second)}. Check the USB cable.",
            _viewModel.StreamStallMessage);

        Seconds(60, _device);
        Assert.Empty(_declaredLost);
        Assert.True(_viewModel.IsRecording);

        Seconds(1, _device, _second);
        Assert.False(_viewModel.IsStreamStalled);
    }

    [Fact]
    public void A_device_that_connects_during_the_run_gets_no_warning()
    {
        _viewModel.IsRecording = true;
        SampleFrom(_device);
        Connect(_second);

        Seconds(20, _device);

        Assert.False(_viewModel.IsStreamStalled);
    }

    /// <summary>
    /// A REC during a preview starts a device that connected during that preview. Its wait counts
    /// from REC, not from its connect.
    /// </summary>
    [Fact]
    public void A_device_that_rec_starts_during_a_preview_gets_the_warning_only_after_its_own_wait()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        SampleFrom(_device);
        Connect(_second);
        var channel = new FakeChannel("AI0", _second.DeviceSerialNo);
        _second.DataChannels.Add(channel);
        LoggingManager.Instance.Subscribe(channel);
        try
        {
            Seconds(20, _device);
            _viewModel.IsRecording = true;
            Assert.Contains("InitializeStreaming", _second.Commands);

            Seconds(5, _device);
            Assert.False(_viewModel.IsStreamStalled);

            Seconds(1, _device);
            Assert.Equal(
                $"Waiting for the first data from {DeviceLabels.For(_second)}. Check the USB cable.",
                _viewModel.StreamStallMessage);

            Seconds(1, _device, _second);
            Assert.False(_viewModel.IsStreamStalled);
        }
        finally
        {
            LoggingManager.Instance.Unsubscribe(channel);
        }
    }

    [Fact]
    public void A_recording_to_the_sd_card_does_not_wait()
    {
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-WAIT-SD") { AnnouncesSdCardLogging = true });
        _viewModel.SelectedLoggingMode = "Log to Device";

        _viewModel.IsRecording = true;
        Seconds(5);

        Assert.False(_viewModel.IsWaitingForFirstSample);
        Assert.Equal("00:00:05", _viewModel.LoggingElapsed);
    }

    private void Connect(RecordingStreamingDevice device)
    {
        _viewModel.ConnectedDevices.Add(device);
        _viewModel.ActiveInputChannels.Add(new FakeChannel("AI0", device.DeviceSerialNo));
    }

    /// <summary>One frame from the device, on the plot at once as the render tick puts it.</summary>
    private void SampleFrom(RecordingStreamingDevice device)
    {
        device.ReceivedStreamFrameCount++;
        _plot.Sample();
    }

    /// <summary>Seconds in which only <paramref name="sending"/> send, with a tick at the end of each.</summary>
    private void Seconds(int seconds, params RecordingStreamingDevice[] sending)
    {
        for (var i = 0; i < seconds; i++)
        {
            foreach (var device in sending) { SampleFrom(device); }
            _clock.Advance(TimeSpan.FromSeconds(1));
            typeof(DaqifiViewModel)
                .GetMethod("OnLoggingElapsedTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_viewModel, [null, EventArgs.Empty]);
        }
    }
}
