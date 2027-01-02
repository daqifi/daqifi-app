using System.Reflection;
using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Review of PR #950 (#628): before the Device sheet the phone could not start an SD log, so the
/// Channels tab never had to lock for one. With LOG TO DEVICE it can, and the tab stayed editable,
/// because its lock reads <see cref="LoggingManager.Active"/> and the phone's SD log did not set it.
/// The shell now puts a phone-started SD log in that state, as the desktop's <c>OpenRun</c> does for
/// an SD-card run, so the tab locks the same way.
/// </summary>
/// <remarks>
/// The real shell, sheet and Channels tab (with the shell as its host, as on the phone) over the
/// app's device wrapper and a real Core device on a transport that answers only the error queue and the counters. The app
/// services are set up, because the run state is the process-wide <see cref="LoggingManager"/>.
/// The device half of the start is replaced through <see cref="MobileShellViewModel.RunDeviceStart"/>,
/// because a real start waits for the device to answer.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileDeviceLogChannelLockTests : IDisposable
{
    private const int AnalogPorts = 4;

    private readonly ScriptedReplyTransport _transport;

    /// <summary>What the board answers to the question after a stop: how many errors it has.</summary>
    private volatile string _errorCount = "0";

    /// <summary>How many sample times the board counted. Null: it does not say.</summary>
    private long? _timerTicks;

    /// <summary>What the board could not write to the card, of 1,000 bytes.</summary>
    private long _lostBytes;

    private readonly TestCoreDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { ChannelSets = new() };
    private ChannelsPaneViewModel? _channelsTab;

    public MobileDeviceLogChannelLockTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var countQuery = ScpiMessageProducer.GetSystemErrorCount.Data.Trim();
        var statsQuery = ScpiMessageProducer.GetStreamStats.Data.Trim();
        // Core asks whose stream the board runs before it starts a log, so the board answers that too.
        var board = ScriptedReplyTransport.Board(null);
        _transport = new ScriptedReplyTransport(command =>
            command == countQuery ? Encoding.ASCII.GetBytes(_errorCount + "\r\n")
            : command == statsQuery && _timerTicks is { } ticks ? Encoding.ASCII.GetBytes($"TotalBytesStreamed=1000\r\nSdDroppedBytes={_lostBytes}\r\nTimerISRCalls={ticks}\r\nSampleLossPercent=0\r\n")
            : board.ReplyFor(command))
        {
            IsUsbConnection = true,
        };
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.Metadata = _core.Metadata with { FirmwareVersion = "3.10.0" };
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        });

        _device = new ShellTestDevice("DAQiFi-SD-LOCK") { Connection = ConnectionType.Usb, ServesSd = true };
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.DeviceSerialNo = "SD-LOCK-950";

        _shell.PostToUiThread = action => action();
    }

    public void Dispose()
    {
        _channelsTab?.Dispose();
        _shell.Dispose();
        foreach (var channel in LoggingManager.Instance.SubscribedChannels.ToList())
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.CurrentMode = LoggingMode.Stream; } catch { /* best-effort cleanup */ }
        _core.Dispose();
        _transport.Dispose();
    }

    /// <summary>The Channels tab with the shell as its host, as on the phone.</summary>
    private ChannelsPaneViewModel ChannelsTab => _channelsTab ??= new ChannelsPaneViewModel(_shell);

    private ChannelTileViewModel AnalogTile(int index) =>
        ChannelsTab.AnalogInputs.Single(t => t.Channel.Type == ChannelType.Analog && t.Channel.Index == index);

    /// <summary>Connects over USB, selects LOG TO DEVICE on the sheet and starts the log from Live Graph.</summary>
    private void StartLogFromTheSheet(Action? duringStart = null)
    {
        _device.AdoptInto(_shell);
        _shell.OpenDeviceSheetCommand.Execute(null);
        var sheet = Assert.IsType<Daqifi.Avalonia.Views.Mobile.MobileDeviceSheetViewModel>(_shell.DeviceSheet);
        sheet.SelectLogToDeviceCommand.Execute(null);
        Assert.Null(sheet.LoggingModeError);
        _shell.CloseDeviceSheet();

        Assert.False(ChannelsTab.IsSelectionLocked, "The tab was locked before the log started.");
        Assert.True(ChannelsTab.ToggleChannelCommand.CanExecute(AnalogTile(0)));

        _shell.RunDeviceStart = _ =>
        {
            duringStart?.Invoke();
            typeof(AbstractStreamingDevice)
                .GetProperty(nameof(AbstractStreamingDevice.IsLoggingToSdCard))!
                .GetSetMethod(nonPublic: true)!
                .Invoke(_device, [true]);
            return Task.FromResult<Exception?>(null);
        };
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsLoggingToDevice, _shell.Status);
    }

    private void AssertLocked()
    {
        Assert.True(LoggingManager.Instance.Active);
        Assert.Equal(LoggingMode.SdCard, LoggingManager.Instance.CurrentMode);
        Assert.False(LoggingManager.Instance.IsPreview);
        Assert.True(ChannelsTab.IsSelectionLocked);
        Assert.NotNull(ChannelsTab.SelectionLockedText);
        Assert.False(ChannelsTab.ToggleChannelCommand.CanExecute(AnalogTile(0)));
        Assert.False(ChannelsTab.SelectAllCommand.CanExecute("AI"));
        Assert.False(ChannelsTab.ClearAllCommand.CanExecute(null));
        Assert.True(ChannelsTab.CanStopRecording);
    }

    private void AssertUnlocked()
    {
        Assert.False(LoggingManager.Instance.Active);
        Assert.False(ChannelsTab.IsSelectionLocked);
        Assert.True(ChannelsTab.ToggleChannelCommand.CanExecute(AnalogTile(0)));
    }

    /// <summary>
    /// The empty Logged Data list, over the real run state, as <c>StorageMobileView</c> connects it.
    /// </summary>
    private static async Task<Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel> OpenEmptyLoggedDataAsync()
    {
        var appLogs = new Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel(
            () => [], action => { action(); return Task.CompletedTask; },
            Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel.AppRecordingMode);
        await Eventually.True(() => appLogs is { Loaded: true, IsBusy: false });
        Assert.True(appLogs.HasNoSessions);
        return appLogs;
    }

    /// <summary>
    /// Review of PR #1275: an SD log is a recording too, but it never joins the list, so the empty
    /// list must send the user to DAQiFi SD CARD, not promise a session.
    /// </summary>
    [Fact]
    public async Task An_empty_Logged_Data_sends_an_SD_log_to_the_SD_card_tab()
    {
        StartLogFromTheSheet();
        var appLogs = await OpenEmptyLoggedDataAsync();
        LoggingManager.Instance.PropertyChanged += appLogs.OnRunStateChanged;
        try
        {
            Assert.Equal("RECORDING IN PROGRESS", appLogs.NoSessionsTitle);
            Assert.Equal(LoggedDataViewModel.RecordingOnSdCardText, appLogs.NoSessionsText);

            _shell.IsLoggingToDevice = false;

            Assert.Equal("NO LOGGED SESSIONS", appLogs.NoSessionsTitle);
        }
        finally { LoggingManager.Instance.PropertyChanged -= appLogs.OnRunStateChanged; }
    }

    /// <summary>
    /// Opens and closes the app-wide run as the phone's recorder does, with no sample writer: a
    /// <c>DatabaseLogger</c> has UI timers and would stay in the process-wide manager after the test.
    /// </summary>
    private sealed class RunStateRecorder : IMobileStreamRecorder
    {
        public string? Start(IReadOnlyList<Daqifi.Desktop.Channel.IChannel> channels)
        {
            LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
            LoggingManager.Instance.Active = true;
            return null;
        }

        public void RecordStreamingRate(Daqifi.Desktop.Device.IStreamingDevice device)
        {
        }

        public Task<RecordingResult> StopAsync()
        {
            LoggingManager.Instance.Active = false;
            return Task.FromResult(new RecordingResult(null, 0, null));
        }
    }

    /// <summary>
    /// Review of PR #1275: Logged Data is open while the device starts a recording, and the start
    /// fails. The stream never ran and no sample was saved, so the shell announces neither, and the
    /// list must still go back to how to record.
    /// </summary>
    [Fact]
    public async Task An_empty_Logged_Data_goes_back_when_a_recording_start_fails()
    {
        _shell.Recorder = new RunStateRecorder();
        _device.AdoptInto(_shell);
        _shell.RecordStream = true;
        var start = new TaskCompletionSource<Exception?>();
        _shell.RunDeviceStart = _ => start.Task;
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsRecording, _shell.Status);
        Assert.True(_shell.IsStartingStream);

        var appLogs = await OpenEmptyLoggedDataAsync();
        LoggingManager.Instance.PropertyChanged += appLogs.OnRunStateChanged;
        try
        {
            Assert.Equal("RECORDING IN PROGRESS", appLogs.NoSessionsTitle);
            Assert.Equal(LoggedDataViewModel.RecordingShowsHereText, appLogs.NoSessionsText);

            start.SetResult(new IOException("the device did not start"));
            await Eventually.True(() => !_shell.IsRecording && appLogs.RecordingMode is null);

            Assert.False(_shell.IsStreaming);
            Assert.Equal("NO LOGGED SESSIONS", appLogs.NoSessionsTitle);
            Assert.StartsWith("In Live Graph, turn on", appLogs.NoSessionsText, StringComparison.Ordinal);
        }
        finally { LoggingManager.Instance.PropertyChanged -= appLogs.OnRunStateChanged; }
    }

    [Fact]
    public void A_phone_started_SD_log_locks_the_Channels_tab_until_the_log_stops()
    {
        StartLogFromTheSheet();
        AssertLocked();

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsLoggingToDevice, _shell.Status);
        AssertUnlocked();
    }

    /// <summary>
    /// #1168: the tab keeps taps for the end of a preview start. An SD log keeps one channel set, so
    /// its start keeps the lock, the banner and the disabled tiles.
    /// </summary>
    [Fact]
    public void The_start_of_a_phone_started_SD_log_keeps_the_Channels_tab_locked()
    {
        var checkedDuringStart = false;
        StartLogFromTheSheet(() =>
        {
            Assert.True(ChannelsTab.IsStreamStarting);
            Assert.True(ChannelsTab.IsSelectionLocked);
            Assert.True(ChannelsTab.ShowSelectionLockNotice);
            Assert.False(ChannelsTab.ToggleChannelCommand.CanExecute(AnalogTile(0)));
            Assert.False(ChannelsTab.SelectAllCommand.CanExecute("AI"));
            checkedDuringStart = true;
        });

        Assert.True(checkedDuringStart);
        AssertLocked();
        Assert.True(ChannelsTab.ShowSelectionLockNotice);
    }

    /// <summary>The locked tab offers a stop; for a phone-started SD log it stops the log.</summary>
    [Fact]
    public void The_Channels_tab_stop_ends_a_phone_started_SD_log()
    {
        StartLogFromTheSheet();
        AssertLocked();

        ChannelsTab.StopRecordingCommand.Execute(null);

        Assert.False(_shell.IsLoggingToDevice, _shell.Status);
        AssertUnlocked();
    }

    /// <summary>
    /// Core only queues the stop. With the cable out it never reaches the board, which can log on
    /// with its own supply, so the shell must not say that the log stopped.
    /// </summary>
    [Fact]
    public async Task A_stop_that_the_device_did_not_get_does_not_say_that_the_log_stopped()
    {
        StartLogFromTheSheet();
        var failedSends = 0;
        _core.SendFailed += (_, _) => Interlocked.Increment(ref failedSends);
        _transport.FailsWrites = true;

        _shell.StreamToggleCommand.Execute(null);
        await Eventually.True(() => Volatile.Read(ref failedSends) > 0);

        Assert.DoesNotContain("Logging stopped", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stop_says_that_the_log_stopped_when_the_device_confirms_it()
    {
        StartLogFromTheSheet();

        _shell.StreamToggleCommand.Execute(null);

        await Eventually.True(() => _shell.Status.StartsWith("Logging stopped. ", StringComparison.Ordinal), saw: () => _shell.Status);
    }

    /// <summary>For example "SD off" refused, because the card was still busy.</summary>
    [Fact]
    public async Task A_stop_that_the_device_does_not_confirm_says_so()
    {
        StartLogFromTheSheet();
        _errorCount = "1";

        _shell.StreamToggleCommand.Execute(null);

        await Eventually.True(() => _shell.Status == DaqifiViewModel.SdCardNotConfirmedNotice, saw: () => _shell.Status);
    }

    /// <summary>A full card, or a card that was taken out: the device ended the log long before the stop.</summary>
    [Fact]
    public async Task A_log_that_the_device_ended_by_itself_is_not_reported_as_a_normal_stop()
    {
        var clock = new ManualClock();
        _device.SdLogClock = clock;
        StartLogFromTheSheet(() => _device.StartSdCardLogging());
        _timerTicks = 2 * 3600L * _device.RunningStreamingFrequency;
        clock.Advance(TimeSpan.FromHours(8));

        _shell.StreamToggleCommand.Execute(null);

        await Eventually.True(() => _shell.Status == DaqifiViewModel.ShortSdCardLogNotice(new ShortSdLog(TimeSpan.FromHours(2))), saw: () => _shell.Status);
    }

    /// <summary>A disconnect ended the log and said nothing.</summary>
    [Theory]
    [InlineData("keep")]
    [InlineData("stop")]
    [InlineData("cancel")]
    public async Task A_disconnect_during_a_log_asks_first(string answer)
    {
        StartLogFromTheSheet();
        var question = _shell.TakeOverQuestionOverlay;

        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);
        Assert.True(question.IsOpen && question.HasAlternative);
        Assert.Equal("KEEP RECORDING", question.AffirmativeLabel);
        Assert.True(_shell.IsLoggingToDevice);
        (answer switch { "keep" => question.AffirmativeCommand, "stop" => question.AlternativeCommand, _ => question.NegativeCommand })
            .Execute(null);
        await disconnect;

        Assert.Equal(answer == "cancel", _shell.IsConnected);
        Assert.Equal(answer == "cancel", _shell.IsLoggingToDevice);
        Assert.Equal(answer == "keep", _device.KeepsSdCardLogOnDisconnect);
        Assert.Equal(answer == "keep", _shell.Status.EndsWith("It continues to record to its SD card.", StringComparison.Ordinal));
    }

    /// <summary>The device can record before the phone knows it. Without the wait, the disconnect ended that log and did not ask.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disconnect_during_the_start_of_a_log_waits_for_it(bool starts)
    {
        StartLogFromTheSheet();
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsLoggingToDevice);
        var start = new TaskCompletionSource<Exception?>();
        _shell.RunDeviceStart = _ => start.Task;
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStartingStream);

        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);
        Assert.True(_shell.IsConnected);
        typeof(AbstractStreamingDevice).GetProperty(nameof(AbstractStreamingDevice.IsLoggingToSdCard))!
            .GetSetMethod(nonPublic: true)!.Invoke(_device, [starts]);
        start.SetResult(starts ? null : new IOException("the card did not answer"));
        if (starts)
        {
            await Eventually.True(() => _shell.TakeOverQuestionOverlay.IsOpen);
            _shell.TakeOverQuestionOverlay.NegativeCommand.Execute(null);
        }
        await disconnect;

        Assert.Equal(starts, _shell.IsConnected);
        Assert.Equal(starts, _shell.IsLoggingToDevice);
    }

    [Fact]
    public async Task A_lost_cable_closes_the_question_about_the_log()
    {
        StartLogFromTheSheet();
        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);

        _device.Connected = false;
        _device.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        await disconnect;

        Assert.False(_shell.TakeOverQuestionOverlay.IsOpen);
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);
        Assert.False(_device.KeepsSdCardLogOnDisconnect);
    }

    /// <summary>#1647: the log ran until the stop, but a part of it did not reach the card.</summary>
    [Fact]
    public async Task A_log_with_gaps_is_not_reported_as_a_normal_stop()
    {
        var clock = new ManualClock();
        _device.SdLogClock = clock;
        StartLogFromTheSheet(() => _device.StartSdCardLogging());
        _timerTicks = 60L * _device.RunningStreamingFrequency;
        _lostBytes = 240;
        clock.Advance(TimeSpan.FromMinutes(1));

        _shell.StreamToggleCommand.Execute(null);

        await Eventually.True(() => _shell.Status == DaqifiViewModel.ShortSdCardLogNotice(new ShortSdLog(null, new SdLogLoss(0.24))), saw: () => _shell.Status);
    }

    /// <summary>The same after "Stop and disconnect", which said only that it disconnected.</summary>
    [Fact]
    public async Task A_disconnect_that_stops_a_log_says_when_a_part_is_missing()
    {
        var clock = new ManualClock();
        _device.SdLogClock = clock;
        StartLogFromTheSheet(() => _device.StartSdCardLogging());
        _timerTicks = 60L * _device.RunningStreamingFrequency;
        _lostBytes = 240;
        clock.Advance(TimeSpan.FromMinutes(1));

        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);
        _shell.TakeOverQuestionOverlay.AlternativeCommand.Execute(null);
        await disconnect;

        Assert.False(_shell.IsConnected);
        Assert.EndsWith(
            DaqifiViewModel.ShortSdCardLogNotice(new ShortSdLog(null, new SdLogLoss(0.24)), disconnected: true), _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>The answer about the last log must not replace what the next start says.</summary>
    [Fact]
    public async Task A_start_during_the_question_ends_it()
    {
        StartLogFromTheSheet();
        _errorCount = "";
        _shell.StreamToggleCommand.Execute(null);
        Assert.Equal(DaqifiViewModel.StoppingSdCardLogNotice, _shell.Status);
        var question = _shell.DeviceLogStopConfirmation;

        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsLoggingToDevice, _shell.Status);
        var running = _shell.Status;
        await question.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(running, _shell.Status);
    }

    /// <summary>A disconnect during the log ends the run state too, so the tab does not stay locked.</summary>
    [Fact]
    public async Task A_disconnect_during_a_phone_started_SD_log_unlocks_the_Channels_tab()
    {
        StartLogFromTheSheet();
        AssertLocked();

        var disconnect = _shell.DisconnectCommand.ExecuteAsync(null);
        _shell.TakeOverQuestionOverlay.AlternativeCommand.Execute(null);
        await disconnect;

        Assert.False(LoggingManager.Instance.Active);
        Assert.False(ChannelsTab.IsSelectionLocked);
    }
}
