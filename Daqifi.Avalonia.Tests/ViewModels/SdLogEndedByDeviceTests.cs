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
    private readonly ScriptedReplyTransport _transport;
    private readonly TestCoreDevice _core;
    private readonly SdDevice _device;

    /// <summary>What the board answers when it is asked for its counters. Null: no answer.</summary>
    private string? _stats;

    public SdLogEndedByDeviceTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock };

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

    private void RecordFor(TimeSpan time)
    {
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        Assert.True(_device.IsLoggingToSdCard);
        _clock.Advance(time);
        _viewModel.IsRecording = false;
    }

    private async Task<string?> AnswerAsync()
    {
        await Eventually.True(() => _viewModel.RecordingOutcome != DaqifiViewModel.StoppingSdCardLogNotice, saw: () => _viewModel.RecordingOutcome);
        return _viewModel.RecordingOutcome;
    }

    private static string StatsAfter(TimeSpan recorded) => string.Create(
        CultureInfo.InvariantCulture,
        $"TotalSamplesStreamed=1\r\nTimerISRCalls={(long)(recorded.TotalSeconds * RateHz)}\r\nSampleLossPercent=0\r\n");

    [Fact]
    public async Task A_log_that_the_device_ended_by_itself_is_a_warning_with_the_time_that_it_recorded()
    {
        _stats = StatsAfter(TimeSpan.FromHours(2));

        RecordFor(TimeSpan.FromHours(8));

        Assert.Equal(
            "The device ended the log on its SD card by itself, before the stop. The log holds at most the first 2:00:00. " +
            "Check that the card is in the device and has free space. To get the log, open Logged Data, DAQiFi SD CARD.",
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
        var run = new SdLogRun(TimeSpan.FromSeconds(ranFor), rateHz);

        Assert.Equal(early ? TimeSpan.FromSeconds(recorded) : null, run.EndedEarlyAfter((ulong)recorded * (ulong)rateHz));
        Assert.Null(run.EndedEarlyAfter(null));
    }

    private sealed class SdDevice : AbstractStreamingDevice
    {
        internal SdDevice(TestCoreDevice core) => CoreDevice = core;

        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override DaqifiStreamingDevice? CoreDeviceForSd => CoreDevice;

        public override bool Connect() => true;

        public override bool Disconnect() => true;
    }
}
