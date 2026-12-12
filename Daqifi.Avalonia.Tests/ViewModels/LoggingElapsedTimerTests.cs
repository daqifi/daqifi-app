using System.Globalization;
using System.Reflection;
using Avalonia.Threading;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using DeviceMode = Daqifi.Desktop.Device.DeviceMode;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The ELAPSED chip in the Live Graph header. It used to show only for SD-card logging, so a lab
/// tech streaming to the app could not see how long the run had been going. It now runs for any
/// logging session: it starts at zero when the session starts, counts on a monotonic clock, and
/// stops when the session ends.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/> because the <see cref="DaqifiViewModel.IsLogging"/> setter
/// writes through <c>LoggingManager.Instance</c>, which needs the app host. The 1 Hz
/// <see cref="DispatcherTimer"/> never fires without a running dispatcher, so these tests move the
/// clock by hand and raise the tick through its handler.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class LoggingElapsedTimerTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly ManualClock _clock = new();
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public LoggingElapsedTimerTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        // The logger is shared with tests that switch it to SD recording.
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock };
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel.Dispose();
    }

    [Fact]
    public void AStreamingSession_StartsTheClockAtZero_AndCountsUpOnceASecond()
    {
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-STREAM"));
        Assert.Null(RunningTimer());

        _viewModel.IsLogging = true;

        Assert.False(_viewModel.IsSdCardLoggingActive);
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        var timer = RunningTimer();
        Assert.NotNull(timer);
        Assert.True(timer.IsEnabled);
        Assert.Equal(TimeSpan.FromSeconds(1), timer.Interval);

        _clock.Advance(TimeSpan.FromSeconds(65));
        Assert.True(TickAnnouncesElapsed());
        Assert.Equal("00:01:05", _viewModel.LoggingElapsed);
    }

    [Fact]
    public void StoppingAStreamingSession_StopsTheClock_AndTheNextSessionStartsFromZero()
    {
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-STREAM"));
        _viewModel.IsLogging = true;
        _clock.Advance(TimeSpan.FromMinutes(3));

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.LoggingElapsed));
        _viewModel.IsLogging = false;

        Assert.Null(RunningTimer());
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        Assert.True(announced.Count > 0, "The stop must re-announce LoggingElapsed so the header re-reads it.");

        _clock.Advance(TimeSpan.FromMinutes(10));
        _viewModel.IsLogging = true;
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("00:00:02", _viewModel.LoggingElapsed);
    }

    [Theory]
    [InlineData("HH:mm:ss", "03:01:05")]
    [InlineData("h:mm:ss tt", "3:01:05 AM")]
    public void LastStreamStopTime_UsesLocalTime_AndIsNotRewrittenByReconnectingWithAnSdRun(
        string clockPattern, string expected)
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.LongTimePattern = clockPattern;
        CultureInfo.CurrentCulture = culture;

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.LastStreamStopTime));
        var streaming = new RecordingStreamingDevice("Nq1-STREAM");
        _viewModel.ConnectedDevices.Add(streaming);
        _viewModel.IsLogging = true;
        _clock.Advance(TimeSpan.FromSeconds(65));
        Assert.Empty(announced);

        _viewModel.IsLogging = false;
        Assert.Equal(expected, _viewModel.LastStreamStopTime);
        Assert.Single(announced);

        _viewModel.ConnectedDevices.Remove(streaming);
        _clock.Advance(TimeSpan.FromHours(1));
        var device = new RecordingStreamingDevice("Nq1-SD") { AnnouncesSdCardLogging = true };
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();
        _viewModel.ConnectedDevices.Add(device);
        Assert.True(_viewModel.IsLogging);
        device.StopSdCardLogging();

        Assert.False(_viewModel.IsLogging);
        Assert.Equal(expected, _viewModel.LastStreamStopTime);
        Assert.Single(announced);
    }

    [Fact]
    public void TheHoursKeepCountingPastADay()
    {
        _viewModel.IsLogging = true;

        _clock.Advance(new TimeSpan(1, 1, 2, 3));

        Assert.Equal("25:02:03", _viewModel.LoggingElapsed);
    }

    /// <summary>
    /// A start that every device refuses is unwound inside the setter, after the setter has already
    /// announced <see cref="DaqifiViewModel.IsLogging"/> as true once. The clock must not keep
    /// running behind a header that says nothing is logging.
    /// </summary>
    [Fact]
    public void AStartThatEveryDeviceRefuses_LeavesNoClockRunning()
    {
        var refusing = new RecordingStreamingDevice("Nq1-REFUSE");
        refusing.Refusals["InitializeStreaming"] = new DeviceNotConnectedException();
        _viewModel.ConnectedDevices.Add(refusing);

        _viewModel.IsLogging = true;

        Assert.False(_viewModel.IsLogging);
        Assert.Null(RunningTimer());
    }

    [Fact]
    public void AnSdCardSession_RunsTheClockWhileTheCardLogs_AndStopsItAfter()
    {
        var device = new RecordingStreamingDevice("Nq1-SD") { AnnouncesSdCardLogging = true };
        _viewModel.ConnectedDevices.Add(device);
        _viewModel.SelectedLoggingMode = "Log to Device";

        _viewModel.IsLogging = true;

        Assert.True(_viewModel.IsSdCardLoggingActive);
        Assert.NotNull(RunningTimer());
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        _clock.Advance(TimeSpan.FromSeconds(42));
        Assert.Equal("00:00:42", _viewModel.LoggingElapsed);

        _viewModel.IsLogging = false;

        Assert.False(_viewModel.IsSdCardLoggingActive);
        Assert.Null(RunningTimer());
    }

    /// <summary>
    /// A device that kept logging to its card across a desktop restart: nothing is toggled in this
    /// app, and the clock starts from zero when the device appears, as it did before.
    /// </summary>
    [Fact]
    public void ADeviceAlreadyLoggingToItsCard_StartsTheClockWhenItConnects()
    {
        var device = new RecordingStreamingDevice("Nq1-SD") { AnnouncesSdCardLogging = true };
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();

        _viewModel.ConnectedDevices.Add(device);

        Assert.True(_viewModel.IsLogging);
        Assert.NotNull(RunningTimer());
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);

        device.StopSdCardLogging();

        Assert.False(_viewModel.IsLogging);
        Assert.Null(RunningTimer());
    }

    /// <summary>
    /// Issue #860: the STARTING STREAM state says what to do when no sample has come after
    /// <see cref="DaqifiViewModel.FirstSampleHintDelay"/>. The flag is read again on the elapsed
    /// clock's tick, so the tick must announce it.
    /// </summary>
    [Fact]
    public void AStreamWithNoSample_IsOverdueAtTheHintDelay_AndTheTickAnnouncesIt()
    {
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-STREAM"));
        _viewModel.IsLogging = true;
        Assert.False(_viewModel.IsFirstSampleOverdue);

        _clock.Advance(DaqifiViewModel.FirstSampleHintDelay - TimeSpan.FromSeconds(1));
        Tick();
        Assert.False(_viewModel.IsFirstSampleOverdue);

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.IsFirstSampleOverdue));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Tick();
        Assert.True(_viewModel.IsFirstSampleOverdue);
        Assert.True(announced.Count > 0, "The tick must announce IsFirstSampleOverdue so the pane re-reads it.");
    }

    /// <summary>Issue #860: the first sample on the plot clears the hint.</summary>
    [Fact]
    public void TheFirstSampleOnThePlot_ClearsTheHint()
    {
        var plotter = new PlotLogger();
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.Plotter))!.SetValue(_viewModel, plotter);
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-STREAM"));
        _viewModel.IsLogging = true;
        _clock.Advance(DaqifiViewModel.FirstSampleHintDelay);
        Assert.True(_viewModel.IsFirstSampleOverdue);

        plotter.Log(new DataSample
        {
            ChannelName = "AI0",
            DeviceName = "Nyquist",
            DeviceSerialNo = "SN-1",
            Type = ChannelType.Analog,
            Color = "#FFD32F2F",
            Value = 1.25,
            TimestampTicks = 638000000000000000
        });
        plotter.DrainPendingSamples();

        Assert.False(_viewModel.IsFirstSampleOverdue);
    }

    /// <summary>
    /// Issue #860: a stop clears the hint and announces it, and the next stream waits the full
    /// delay again.
    /// </summary>
    [Fact]
    public void StoppingTheStream_ClearsTheHint_AndTheNextStreamWaitsTheFullDelay()
    {
        _viewModel.ConnectedDevices.Add(new RecordingStreamingDevice("Nq1-STREAM"));
        _viewModel.IsLogging = true;
        _clock.Advance(DaqifiViewModel.FirstSampleHintDelay);
        Assert.True(_viewModel.IsFirstSampleOverdue);

        var announced = AnnouncementsOf(nameof(DaqifiViewModel.IsFirstSampleOverdue));
        _viewModel.IsLogging = false;

        Assert.False(_viewModel.IsFirstSampleOverdue);
        Assert.True(announced.Count > 0, "The stop must announce IsFirstSampleOverdue so the pane re-reads it.");

        _viewModel.IsLogging = true;
        _clock.Advance(DaqifiViewModel.FirstSampleHintDelay - TimeSpan.FromSeconds(1));
        Assert.False(_viewModel.IsFirstSampleOverdue);
    }

    private DispatcherTimer? RunningTimer()
        => (DispatcherTimer?)typeof(DaqifiViewModel)
            .GetField("_loggingElapsedTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_viewModel);

    /// <summary>Raises the 1 Hz tick and reports whether it re-announced the elapsed text.</summary>
    private bool TickAnnouncesElapsed()
    {
        var announced = AnnouncementsOf(nameof(DaqifiViewModel.LoggingElapsed));
        Tick();
        return announced.Count > 0;
    }

    /// <summary>Raises the 1 Hz tick through its handler.</summary>
    private void Tick()
        => typeof(DaqifiViewModel)
            .GetMethod("OnLoggingElapsedTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_viewModel, [RunningTimer(), EventArgs.Empty]);

    private List<string> AnnouncementsOf(string propertyName)
    {
        var seen = new List<string>();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == propertyName) { seen.Add(propertyName); }
        };
        return seen;
    }

    /// <summary>A monotonic clock that moves only when the test moves it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerHour;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(2), "Test", "Test");

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
