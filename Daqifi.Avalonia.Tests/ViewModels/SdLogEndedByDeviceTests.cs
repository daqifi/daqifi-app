using System.Globalization;
using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The device ends a log to the SD card by itself when it can write no file for 60 s, for example on
/// a full card, and it says nothing. The app then showed the full time of its own clock after STOP,
/// with no warning.
/// </summary>
/// <remarks>
/// The real start and stop of the app and of Core, over a scripted USB board. In
/// <see cref="AppHostCollection"/>, as <see cref="SdRecordingOutcomeNoticeTests"/>.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class SdLogEndedByDeviceTests : IDisposable
{
    private const int RateHz = 100;

    private readonly DaqifiViewModel _viewModel;
    private readonly ManualClock _clock = new();

    /// <summary>The usual clock, which stands still while the computer sleeps.</summary>
    private readonly ManualClock _awakeClock = new();
    private readonly ScriptedReplyTransport _transport;
    private readonly TestCoreDevice _core;
    private readonly SdDevice _device;

    /// <summary>What the board answers when it is asked for its counters. Null: no answer.</summary>
    private string? _stats;

    public SdLogEndedByDeviceTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _awakeClock, SdLogClock = _clock };

        var board = ScriptedReplyTransport.Board(null);
        var statsQuery = ScpiMessageProducer.GetStreamStats.Data.Trim();
        _transport = new ScriptedReplyTransport(command =>
            command == statsQuery ? _stats is { } stats ? Encoding.ASCII.GetBytes(stats) : null : board.ReplyFor(command))
        {
            IsUsbConnection = true,
        };
        _core = new TestCoreDevice("sd-ended", _transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 1, AnalogInRes = 65535 });
        _core.Metadata = _core.Metadata with { FirmwareVersion = "3.10.0" };
        _device = new SdDevice(_core) { DeviceSerialNo = "SD-ENDED", SdLogClock = _clock, StreamingFrequency = RateHz };
        _viewModel.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel.Dispose();
        _core.Dispose();
        _transport.Dispose();
    }

    /// <param name="asleep">The part of <paramref name="time"/> in which the computer sleeps.</param>
    private void RecordFor(TimeSpan time, TimeSpan asleep = default)
    {
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        Assert.True(_device.IsLoggingToSdCard);
        _clock.Advance(time);
        _awakeClock.Advance(time - asleep);
        _viewModel.IsRecording = false;
    }

    private async Task<string?> AnswerAsync()
    {
        await Eventually.True(() => _viewModel.RecordingOutcome != DaqifiViewModel.StoppingSdCardLogNotice, saw: () => _viewModel.RecordingOutcome);
        return _viewModel.RecordingOutcome;
    }

    /// <param name="cardBytes">
    /// Written to the card since the last start on the board. A stream to a program leaves 0.
    /// </param>
    private static string StatsAfter(TimeSpan recorded, int rateHz = RateHz, long cardBytes = 1_048_576, long lostBytes = 0, long? allBytes = 75_964) => string.Create(
        CultureInfo.InvariantCulture,
        $"TotalSamplesStreamed=1\r\n{(allBytes is null ? "" : $"TotalBytesStreamed={allBytes}\r\n")}SdDroppedBytes={lostBytes}\r\nTimerISRCalls={(long)(recorded.TotalSeconds * rateHz)}\r\nSdBytesWritten={cardBytes}\r\nSampleLossPercent=0\r\n");

    [Fact]
    public async Task A_log_that_the_device_ended_by_itself_is_a_warning_with_the_time_that_it_recorded()
    {
        _stats = StatsAfter(TimeSpan.FromHours(2));

        RecordFor(TimeSpan.FromHours(8));

        Assert.Equal(
            "The log on the SD card of the device ended before the stop. If no other program used the device, the log holds at most " +
            "the first 2:00:00: check that the card is in the device and has free space. To get the log, open Logged Data, DAQiFi SD CARD.",
            await AnswerAsync());
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public async Task A_log_that_ran_until_the_stop_shows_its_time_and_no_warning()
    {
        _stats = StatsAfter(TimeSpan.FromHours(8));

        RecordFor(TimeSpan.FromHours(8));

        Assert.StartsWith("Logging to the SD card stopped (8:00:00).", await AnswerAsync(), StringComparison.Ordinal);
        Assert.False(_viewModel.IsRecordingOutcomeWarning);
    }

    /// <summary>
    /// #1647: a board on a WiFi network loses data on the way to its card, goes on with the log, and says nothing.
    /// The first numbers are from a real board, one minute at 100 Hz.
    /// </summary>
    [Theory]
    [InlineData(18_399, 75_964L, "about 24 % of it")]
    [InlineData(1, 75_964L, "less than 1 % of it")]
    [InlineData(75_900, 75_964L, "about 99 % of it")]
    [InlineData(75_964, 75_964L, "all of it")] // but the card has data, so the counters do not fit
    [InlineData(18_399, 0L, "all of it")]
    [InlineData(18_399, null, "all of it")]
    public async Task A_log_with_gaps_is_a_warning_with_the_part_that_is_missing(long lostBytes, long? allBytes, string part)
    {
        _stats = StatsAfter(TimeSpan.FromMinutes(1), lostBytes: lostBytes, allBytes: allBytes);

        RecordFor(TimeSpan.FromMinutes(1));

        Assert.Equal(
            $"A part of the log on the SD card is missing: the device could not write {part}. If this happens again, record with " +
            "Stream to App. To get the rest, open Logged Data, DAQiFi SD CARD.",
            await AnswerAsync());
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public async Task A_short_log_that_did_not_reach_the_card_does_not_promise_a_rest()
    {
        _stats = StatsAfter(TimeSpan.FromSeconds(4), cardBytes: 0, lostBytes: 5_000, allBytes: 5_000);

        RecordFor(TimeSpan.FromSeconds(4));

        Assert.Equal(
            "The log is not on the SD card: the device could not write to it. If this happens again, record with Stream to App. " +
            "To check the card, open Logged Data, DAQiFi SD CARD.",
            await AnswerAsync());
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
    }

    /// <summary>A full card loses the last bytes too. The time that the log holds says more than they do.</summary>
    [Fact]
    public async Task A_log_that_ended_early_and_lost_bytes_shows_its_time()
    {
        _stats = StatsAfter(TimeSpan.FromHours(2), lostBytes: 1_000);

        RecordFor(TimeSpan.FromHours(8));

        Assert.Contains("the log holds at most the first 2:00:00", await AnswerAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The usual clock says 10 minutes for the 8 hours, because the computer slept. The time after a
    /// good log must not be shorter than the time of a log that ended early.
    /// </summary>
    [Theory]
    [InlineData(8, "Logging to the SD card stopped (8:00:00).", false)]
    [InlineData(2, "The log on the SD card of the device ended before the stop. If no other program used the device, the log holds at most the first 2:00:00:", true)]
    public async Task Both_notices_count_the_time_that_the_computer_slept(int recordedHours, string notice, bool warns)
    {
        _stats = StatsAfter(TimeSpan.FromHours(recordedHours));

        RecordFor(TimeSpan.FromHours(8), asleep: new TimeSpan(7, 50, 0));

        Assert.StartsWith(notice, await AnswerAsync(), StringComparison.Ordinal);
        Assert.Equal(warns, _viewModel.IsRecordingOutcomeWarning);
    }

    /// <summary>
    /// The board counts from its last start, by any program. After a stream of another program the
    /// count says nothing about our log: too low, too high, or by chance the same.
    /// </summary>
    [Theory]
    [InlineData(1, 100, 0)]
    [InlineData(10, 5000, 0)]
    [InlineData(480, 100, 0)]
    [InlineData(10, 5000, 1_048_576)]
    public async Task A_count_of_another_program_is_a_warning_with_no_length(int minutes, int rateHz, long cardBytes)
    {
        _stats = StatsAfter(TimeSpan.FromMinutes(minutes), rateHz, cardBytes);

        RecordFor(TimeSpan.FromHours(8));

        Assert.Equal(
            "The log on the SD card can be shorter than the recording: another program used the device during that time, or the device " +
            "could not write to the card. To check it, open Logged Data, DAQiFi SD CARD.",
            await AnswerAsync());
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    /// <summary>Firmware before 3.5.0 does not know the question, or does not count the ticks.</summary>
    [Theory]
    [InlineData("**ERROR: -113, \"Undefined header\"\r\n")]
    [InlineData("TotalSamplesStreamed=1\r\nSampleLossPercent=0\r\n")]
    [InlineData(null)]
    public async Task A_device_that_does_not_say_how_long_it_recorded_shows_what_it_showed_before(string? stats)
    {
        _stats = stats;

        RecordFor(TimeSpan.FromHours(8));

        Assert.StartsWith("Logging to the SD card stopped (8:00:00).", await AnswerAsync(), StringComparison.Ordinal);
        Assert.False(_viewModel.IsRecordingOutcomeWarning);
    }

    /// <summary>A disconnect ended the log and said nothing.</summary>
    [Theory]
    [InlineData(MessageBoxResult.Yes, true, false)]
    [InlineData(MessageBoxResult.No, false, true)]
    [InlineData(MessageBoxResult.Cancel, false, false)]
    [InlineData(MessageBoxResult.None, false, false)]
    public async Task A_disconnect_during_a_log_asks_and_ends_the_log_only_after_stop(MessageBoxResult answer, bool goesOn, bool stops)
    {
        var messages = new MessageBoxes(answer);
        _viewModel.MessageBox = messages;
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        var before = _transport.Commands.Count();

        await _viewModel.DisconnectDeviceCommand.ExecuteAsync(_device);

        var name = DeviceLabels.For(_device);
        string[] shown = [DisconnectDuringCardLogQuestion.Text(name), DisconnectDuringCardLogQuestion.KeptStatus(name)];
        Assert.Equal(goesOn ? shown : shown[..1], messages.Shown);
        var sent = _transport.Commands.Skip(before).ToList();
        if (goesOn) { Assert.Empty(sent); }
        Assert.Equal(stops, sent.Contains(ScpiMessageProducer.StopStreaming.Data.Trim()));
        Assert.Equal(goesOn || stops, _device.IsDisconnected);
    }

    /// <summary>After a stop, the app says that a part of the log is missing. After "Stop and disconnect" it said nothing.</summary>
    [Theory]
    [InlineData(18_399, "A part of the log on the SD card is missing: the device could not write about 24 % of it. If this happens again, " +
        "record with Stream to App. To get the rest, connect the device again, then open Logged Data, DAQiFi SD CARD.")]
    [InlineData(0, null)]
    public async Task A_disconnect_that_stops_a_log_says_when_a_part_is_missing(long lostBytes, string? warning)
    {
        var messages = new MessageBoxes(MessageBoxResult.No);
        _viewModel.MessageBox = messages;
        _stats = StatsAfter(TimeSpan.FromMinutes(1), lostBytes: lostBytes);
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        _clock.Advance(TimeSpan.FromMinutes(1));

        await _viewModel.DisconnectDeviceCommand.ExecuteAsync(_device);

        Assert.True(_device.IsDisconnected);
        Assert.Equal(warning is null ? [] : new[] { warning }, messages.Shown.Skip(1));
    }

    /// <summary>The device can record before the app knows it. Without the wait, the disconnect ended that log and did not ask.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disconnect_during_the_start_waits_for_it(bool starts)
    {
        var messages = new MessageBoxes(MessageBoxResult.Cancel);
        _viewModel.MessageBox = messages;
        _viewModel.SelectedLoggingMode = "Log to Device";
        var release = new TaskCompletionSource();
        _viewModel.Run.RunDeviceStart = async start =>
        {
            await release.Task;
            return starts ? start() : new FleetCommandResult([], [new DeviceCommandRefusal(_device, "Nyquist 1", new IOException("the card did not answer"))]);
        };
        _viewModel.IsRecording = true;
        Assert.True(_viewModel.IsStartingRun);

        var disconnect = _viewModel.DisconnectDeviceCommand.ExecuteAsync(_device);
        Assert.False(_device.IsDisconnected);
        release.SetResult();
        await disconnect;

        Assert.Equal(starts, messages.Shown.Contains(DisconnectDuringCardLogQuestion.Text(DeviceLabels.For(_device))));
        Assert.Equal(!starts, _device.IsDisconnected);
    }

    /// <summary>The question is for the end only: during the log it could cost samples.</summary>
    [Fact]
    public async Task The_board_is_asked_only_after_the_stop()
    {
        _stats = StatsAfter(TimeSpan.FromMinutes(1));

        RecordFor(TimeSpan.FromMinutes(1));
        await AnswerAsync();

        var commands = _transport.Commands.ToList();
        var asked = commands.IndexOf(ScpiMessageProducer.GetStreamStats.Data.Trim());
        Assert.True(asked > commands.LastIndexOf(ScpiMessageProducer.StopStreaming.Data.Trim()), string.Join(" | ", commands));
    }

    /// <summary>The margin: 5 s, and what the clocks and the timer of the board can differ.</summary>
    [Theory]
    [InlineData(100, 3600, 3600, false)]
    [InlineData(100, 3600, 3594, false)]
    [InlineData(100, 3600, 3590, true)]
    [InlineData(100, 28800, 28782, false)]
    [InlineData(100, 28800, 28700, true)]
    [InlineData(22000, 28800, 28680, false)]
    [InlineData(1, 60, 58, false)]
    [InlineData(1, 60, 0, true)]
    [InlineData(100, 3, 0, false)]
    public void An_end_is_early_only_when_it_is_clearly_before_the_stop(int rateHz, int ranFor, int recorded, bool early)
    {
        var elapsed = TimeSpan.FromSeconds(ranFor);
        var run = new SdLogRun(0, elapsed, rateHz);

        Assert.Equal(
            early ? new ShortSdLog(TimeSpan.FromSeconds(recorded)) : null,
            run.FindShortLog((ulong)recorded * (ulong)rateHz, 512, 0, 512, elapsed));
        Assert.Null(run.FindShortLog(null, 0, 0, 0, elapsed));
    }

    /// <summary>
    /// A log of this run can have started when the app sent the start, and can have run until the
    /// board got the stop. Only a count above that is not its count.
    /// </summary>
    [Theory]
    [InlineData(3600, 3600, 3600, 512, false)]
    [InlineData(3600, 3615, 3615, 512, false)]
    [InlineData(3600, 3615, 3640, 512, true)]
    [InlineData(28800, 28800, 28815, 512, false)]
    [InlineData(28800, 28800, 28900, 512, true)]
    [InlineData(3600, 3600, 3600, 0, true)]
    [InlineData(3, 3, 3, 0, false)]
    public void A_count_that_no_log_of_this_run_can_have_gives_no_length(int ranFor, int longest, int counted, int cardBytes, bool warns)
    {
        var run = new SdLogRun(0, TimeSpan.FromSeconds(ranFor), RateHz);

        Assert.Equal(
            warns ? new ShortSdLog(null) : null,
            run.FindShortLog((ulong)counted * RateHz, (ulong)cardBytes, 0, 512, TimeSpan.FromSeconds(longest)));
    }

    /// <summary>
    /// The board logs on while the computer sleeps, so the clock of the run must count the sleep. On
    /// macOS and Linux the usual one does not, and it is then behind.
    /// </summary>
    [Fact]
    public void The_clock_of_a_run_counts_the_time_that_the_computer_sleeps()
    {
        var clock = new SdDevice(_core).SdLogClock;
        using var viewModel = new DaqifiViewModel(new NullDialogService());
        Assert.Same(clock, viewModel.SdLogClock);
        Assert.Same(TimeProvider.System, viewModel.LoggingClock);
        if (OperatingSystem.IsWindows())
        {
            Assert.Same(TimeProvider.System, clock);
            return;
        }

        Assert.IsType<ClockThroughSleep>(clock);
        var awake = TimeProvider.System.GetTimestamp() / (double)TimeProvider.System.TimestampFrequency;
        Assert.True(clock.GetTimestamp() / (double)clock.TimestampFrequency >= awake);
    }

    private sealed class MessageBoxes(MessageBoxResult answer) : IMessageBoxService
    {
        public List<string> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add(messageBoxText);
            return Task.FromResult(answer);
        }
    }

    private sealed class SdDevice : AbstractStreamingDevice
    {
        internal SdDevice(TestCoreDevice core) => CoreDevice = core;

        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override DaqifiStreamingDevice? CoreDeviceForSd => CoreDevice;

        public override bool Connect() => true;

        public bool IsDisconnected { get; private set; }

        public override bool Disconnect() => IsDisconnected = base.Disconnect();
    }
}
