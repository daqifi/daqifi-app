using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.DiskSpace;
using Daqifi.Avalonia.Tests.SignalLab;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.DiskSpace;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #761: a second device disconnected the first one. Here two devices, each with its own Core
/// device on a transport that never answers, are in one shell.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellSeveralDevicesTests : IDisposable
{
    private sealed class Board : IDisposable
    {
        public CapturingTransport Transport { get; } = new();
        public CoreStreamingDevice Core { get; }
        public ShellTestDevice Device { get; }

        public Board(string name, string serial, string ip)
        {
            Core = new TestCoreDevice(name, Transport, NullLogger.Instance);
            Core.Connect();
            Core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535, DigitalPortNum = 4 });
            Device = new ShellTestDevice(name);
            Device.Metadata = Device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
            Device.AttachCore(Core);
            Device.SyncFromCore(Core);
            Device.IpAddress = ip;
            Device.DeviceSerialNo = serial;
            foreach (var channel in Device.DataChannels) { channel.DeviceSerialNo = serial; }
            Device.FriendlyName = name;
        }

        public IChannel Input(int index) =>
            Device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

        public void Publish(int index, double value, long ticks) => Input(index).ActiveSample = new DataSample
        {
            DeviceSerialNo = Device.DeviceSerialNo, ChannelName = Input(index).RecordedName, Value = value, TimestampTicks = ticks,
        };

        public void DropLink()
        {
            Device.Connected = false;
            Device.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        }

        public void Dispose()
        {
            Transport.CloseStream();
            Core.Dispose();
            Transport.Dispose();
        }
    }

    private const int WatchdogPolls = 170;

    private readonly Board _kiln = new("Kiln", "9090539562006014104", "192.168.4.10");
    private readonly Board _pump = new("Pump", "9090539562006014105", "192.168.4.11");
    private readonly ManualClock _clock = new();
    private readonly MobileShellStartOffUiThreadTests.CountingRecorder _recorder = new();
    private readonly MobileShellViewModel _shell = new()
    {
        ChannelSets = new(), StreamingFrequencyMemory = TestSettings.Private(),
    };

    public MobileShellSeveralDevicesTests()
    {
        _shell.WatchdogClock = _clock;
        _shell.PostToUiThread = action => action();
        _shell.Recorder = _recorder;
        _kiln.Device.AdoptInto(_shell);
        Add(_pump);
        Assert.Equal(["Kiln", "Pump"], _shell.Boards.Select(b => b.Name));
    }

    public void Dispose()
    {
        // The lab keeps its math channels in the settings that the next test reads.
        _shell.SignalLab.Math.DeleteAll();
        _shell.Dispose();
        _kiln.Dispose();
        _pump.Dispose();
    }

    private void Add(Board board)
    {
        _shell.IsAddingDevice = true;
        board.Device.AdoptInto(_shell);
    }

    private void Start()
    {
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, _shell.Status);
    }

    /// <summary>A formula belongs to one board: its trace has the name of that board, and goes away with it.</summary>
    [Fact]
    public void A_math_channel_leaves_the_graph_with_its_board()
    {
        _shell.SignalLab.Math.Load([new("Half", "AI0 / 2", "#FFFFD54F", Device: _pump.Device.DeviceSerialNo)]);
        Start();
        Assert.Contains("Half Pump", _shell.Series.Select(s => s.Name));
        _pump.DropLink();
        Assert.True(_shell.IsStreaming);
        Assert.DoesNotContain("Half Pump", _shell.Series.Select(s => s.Name));
        Assert.NotEmpty(_shell.Series);
    }

    /// <summary>The lab listed the channels of a device that was gone, and named the other device as if both were on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_lab_lists_only_the_channels_of_the_devices_that_are_left(bool isDisconnect)
    {
        _shell.SignalLab.Math.Load([new("Half", "AI0 / 2", "#FFFFD54F", Device: _kiln.Device.DeviceSerialNo)]);
        _shell.SelectBoard(_shell.Boards.Single(b => ReferenceEquals(b.Device, _pump.Device)));
        Start();
        Assert.Contains(_shell.SignalLab.Signals, s => s.Key.DeviceSerial == _pump.Device.DeviceSerialNo);
        Assert.Contains(_shell.SignalLab.Signals, s => s.NamesDevice);
        var half = _shell.SignalLab.Math.Channels.Single().Task;
        Assert.NotNull(half);

        if (isDisconnect) { _shell.DisconnectCommand.Execute(null); }
        else { _pump.DropLink(); }

        Assert.True(_shell.IsStreaming);
        Assert.NotEmpty(_shell.SignalLab.Signals);
        Assert.All(_shell.SignalLab.Signals, s => Assert.Equal(_kiln.Device.DeviceSerialNo, s.Key.DeviceSerial));
        Assert.DoesNotContain(_shell.SignalLab.Signals, s => s.NamesDevice);
        // The formula of the other device goes on, with what it has counted so far.
        Assert.Same(half, _shell.SignalLab.Math.Channels.Single().Task);
    }

    private void Poll(int polls, Board? sends = null)
    {
        for (var i = 0; i < polls; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(50));
            sends?.Publish(0, 1, i + 1);
            _shell.PollActiveSamples();
        }
    }

    [Fact]
    public void A_second_device_keeps_the_first_one_and_is_selected()
    {
        Assert.Equal(0, _kiln.Device.DisconnectCalls);
        Assert.Contains(_kiln.Device, ConnectionManager.Instance.ConnectedDevices);
        Assert.Contains(_pump.Device, ConnectionManager.Instance.ConnectedDevices);
        Assert.Equal("Pump", _shell.ConnectedDeviceName);
        Assert.False(_shell.IsAddingDevice);
        Assert.True(_shell.ShowBoardSelector);
        Assert.Equal("2 devices", _shell.BackgroundActivity.DeviceName);
    }

    [Fact]
    public void Adding_shows_the_ways_to_connect_and_back_shows_the_device_again()
    {
        _shell.IsAddingDevice = true;

        Assert.True(_shell.IsConnected);
        Assert.False(_shell.ShowsDevice);
        Assert.True(_shell.ShowDeviceList);
        Assert.False(_shell.ShowChannelSelector);
        Assert.True(_shell.ManualConnectCommand.CanExecute(null));
        Assert.False(_shell.StreamToggleCommand.CanExecute(null));

        Assert.True(_shell.CloseAddDevice());

        Assert.True(_shell.ShowsDevice);
        Assert.False(_shell.ManualConnectCommand.CanExecute(null));
        Assert.True(_shell.StreamToggleCommand.CanExecute(null));
        Assert.False(_shell.CloseAddDevice());
    }

    [Fact]
    public async Task A_connected_device_is_not_connected_a_second_time()
    {
        _shell.IsAddingDevice = true;
        _shell.ManualIp = _kiln.Device.IpAddress!;

        await _shell.ManualConnectCommand.ExecuteAsync(null);

        Assert.Equal("Kiln is already connected.", _shell.Status);
        Assert.Equal(2, _shell.Boards.Count);
    }

    /// <summary>The scan says which board it is. A connect would ask the user to end the stream of this app.</summary>
    [Fact]
    public async Task A_board_that_the_scan_found_at_another_address_is_not_connected_a_second_time()
    {
        _shell.IsAddingDevice = true;
        using var found = new SilentLoopbackBoard(saysItIsFree: false);

        await _shell.ConnectAsync(new MobileDeviceItem(_shell, new Daqifi.Core.Device.Discovery.DeviceInfo
        {
            IpAddress = System.Net.IPAddress.Loopback, Port = found.Port, SerialNumber = _kiln.Device.DeviceSerialNo,
        }, "127.0.0.1"));

        Assert.Equal("Kiln is already connected.", _shell.Status);
        Assert.Equal(2, _shell.Boards.Count);
    }

    /// <summary>A serial number of 0 is none, so two boards can have it.</summary>
    [Fact]
    public void Two_boards_without_a_serial_number_are_not_the_same_board()
    {
        _kiln.Device.DeviceSerialNo = "0";
        using var old = new Board("Old", "0", "192.168.4.12");

        Add(old);

        Assert.Equal(["Kiln", "Pump", "Old"], _shell.Boards.Select(b => b.Name));
    }

    [Fact]
    public void The_same_board_over_another_link_is_let_go()
    {
        using var again = new Board("Kiln", _kiln.Device.DeviceSerialNo, "192.168.4.99");

        Add(again);

        Assert.Equal("Kiln is already connected.", _shell.Status);
        Assert.Equal(2, _shell.Boards.Count);
        Assert.Contains(ConnectionManager.Instance.ConnectedDevices, d => ReferenceEquals(d, _kiln.Device));
    }

    [Fact]
    public void Each_device_keeps_its_own_rate_and_channels()
    {
        _shell.SampleRate = 500;
        _shell.Boards[0].SelectCommand.Execute(null);

        Assert.Equal("Kiln", _shell.ConnectedDeviceName);
        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, _shell.SampleRate);
        _shell.SampleRate = 50;
        _shell.Channels[1].IsSelected = false;
        Start();

        Assert.Equal(50, _kiln.Device.StreamingFrequency);
        Assert.Equal(500, _pump.Device.StreamingFrequency);
        Assert.False(_kiln.Input(1).IsActive);
        Assert.True(_pump.Input(1).IsActive);
        // Different rates, so the text names none. The gap rule follows the slowest device.
        Assert.Equal("Streaming 3 channels from 2 devices", _shell.Status);
        Assert.Equal(1.0 / 50, _shell.PlotPointPeriod, 12);
    }

    [Fact]
    public void Start_and_stop_run_both_devices_and_the_plot_keeps_their_channels_apart()
    {
        Start();

        Assert.True(_kiln.Device.IsStreaming);
        Assert.True(_pump.Device.IsStreaming);
        Assert.Equal(["AI0 Kiln", "AI1 Kiln", "AI0 Pump", "AI1 Pump"], _shell.Series.Select(s => s.Name));
        // Both have the default colour of AI0. The first device keeps it.
        Assert.Equal(MobileShellViewModel.SeriesColorArgb(_kiln.Input(0)), _shell.Series[0].ColorArgb);
        Assert.Equal(4, _shell.Series.Select(s => s.ColorArgb).Distinct().Count());
        var colors = _shell.Series.Select(s => s.ColorArgb).ToList();
        _pump.Input(0).Name = "Flow";
        _shell.PollActiveSamples();
        Assert.Equal(["AI0 Kiln", "AI1 Kiln", "Flow Pump", "AI1 Pump"], _shell.Series.Select(s => s.Name));
        Assert.Equal(colors, _shell.Series.Select(s => s.ColorArgb));
        _kiln.Publish(0, 1.5, 1_000_000);
        _pump.Publish(0, 2.5, 1_000_000);
        Assert.Equal(1.5, _shell.Series[0].Latest);
        Assert.Equal(2.5, _shell.Series[2].Latest);
        Assert.Equal(2, _shell.TotalSamples);

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_kiln.Device.IsStreaming);
        Assert.False(_pump.Device.IsStreaming);
        Assert.False(_shell.IsStreaming);
        _kiln.Publish(0, 3, 2_000_000);
        Assert.Equal(2, _shell.TotalSamples);
    }

    [Fact]
    public void A_recording_goes_on_with_the_other_device_when_one_is_lost()
    {
        _shell.RecordStream = true;
        Start();
        _kiln.Publish(0, 1, 1);
        _shell.PollActiveSamples();

        _pump.DropLink();

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.True(_kiln.Device.IsStreaming);
        Assert.Equal("Kiln", _shell.ConnectedDeviceName);
        Assert.Single(_shell.Boards);
        Assert.Equal("Lost connection to Pump. The recording goes on without it.", _shell.RecordingOutcome);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.Equal(["AI0 Kiln", "AI1 Kiln"], _shell.Series.Select(s => s.Name));
        Assert.DoesNotContain(_pump.Device, ConnectionManager.Instance.ConnectedDevices);

        _kiln.DropLink();

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.False(_shell.IsConnected);
        Assert.Empty(_shell.Boards);
    }

    [Fact]
    public void Only_the_silent_device_is_dropped()
    {
        Start();

        Poll(110, sends: _kiln);
        Assert.Contains("Pump", _shell.StallWarning, StringComparison.Ordinal);
        Poll(WatchdogPolls - 110, sends: _kiln);

        Assert.True(_shell.IsStreaming);
        Assert.Equal("Kiln", Assert.Single(_shell.Boards).Name);
        Assert.StartsWith("Lost connection to Pump.", _shell.Status, StringComparison.Ordinal);
        Assert.Equal("", _shell.StallWarning);
    }

    [Fact]
    public void Disconnect_lets_go_of_the_selected_device_only()
    {
        Start();

        _shell.DisconnectCommand.Execute(null);

        Assert.False(_pump.Device.IsStreaming);
        Assert.True(_kiln.Device.IsStreaming);
        Assert.True(_shell.IsStreaming);
        Assert.Equal("Kiln", _shell.ConnectedDeviceName);
        Assert.StartsWith("Disconnected from Pump. Streaming 2 channels @", _shell.Status, StringComparison.Ordinal);

        _shell.DisconnectCommand.Execute(null);
        Assert.False(_shell.IsConnected);
        Assert.False(_kiln.Device.IsStreaming);
    }

    /// <summary>The alarms saw the pins of the selected device only, so the output of a device that the user let go stayed on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_alarm_switches_the_output_of_each_device_and_lets_it_go_at_the_end(bool isSelected)
    {
        _shell.SelectBoard(_shell.Boards[isSelected ? 0 : 1]);
        var pin = _kiln.Device.DataChannels.OfType<DigitalChannel>().Single(c => c.Index == 3);
        pin.IsOutput = true;
        Start();
        var alarms = _shell.SignalLab.Alarms;
        alarms.BeginAdd(_shell.SignalLab.Signals.First(s => s.Key.DeviceSerial == _kiln.Device.DeviceSerialNo));
        alarms.EditLevel = "3";
        alarms.EditOutput = alarms.EditOutputs.Single(o => o.Value?.Pin == Daqifi.SignalLab.AlarmOutputs.KeyOf(pin));
        alarms.SaveCommand.Execute(null);
        var ticks = 0L;
        await Eventually.True(() =>
        {
            _kiln.Publish(0, 4, ticks += 1000);
            alarms.Outputs.Refresh();
            return pin.IsDigitalOn;
        });
        Assert.True(_kiln.Transport.WaitForSentText("DIO:PORt:STATe 3,1", TimeSpan.FromSeconds(10)), _kiln.Transport.SentText);
        _kiln.Transport.ClearSent();

        // The Device sheet lets the selected device go. STOP ends the stream of both.
        if (isSelected) { _shell.DisconnectCommand.Execute(null); }
        else { _shell.StreamToggleCommand.Execute(null); }
        Assert.Equal(isSelected, _shell.IsStreaming);
        Assert.True(_kiln.Transport.WaitForSentText("DIO:PORt:STATe 3,0", TimeSpan.FromSeconds(10)), _kiln.Transport.SentText);
        Assert.False(pin.IsDigitalOn);
        Assert.Empty(alarms.Outputs.ProblemOf(Daqifi.SignalLab.AlarmOutputs.KeyOf(pin)));
    }

    /// <summary>No sample comes from a device that left the run, so its alarm stayed on until the stream stopped.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task The_alarm_of_a_device_ends_when_the_device_leaves_the_run(bool isDisconnect, bool isInSample)
    {
        // Before the start, so this comes before the plot gets the same sample.
        Action? inSample = null;
        _kiln.Input(0).OnChannelUpdated += (_, _) => inSample?.Invoke();
        _shell.SelectBoard(_shell.Boards[0]);
        Start();
        var alarms = _shell.SignalLab.Alarms;
        foreach (var board in new[] { _kiln, _pump })
        {
            alarms.BeginAdd(_shell.SignalLab.Signals.First(s => s.Key.DeviceSerial == board.Device.DeviceSerialNo));
            alarms.EditLevel = "3";
            alarms.SaveCommand.Execute(null);
        }

        // The lab keeps its alarms, so those of a test before this one can be there too.
        var added = alarms.Alarms.TakeLast(2).ToList();
        var ticks = 0L;
        await Eventually.True(() =>
        {
            ticks += 1000;
            _kiln.Publish(0, 4, ticks);
            _pump.Publish(0, 4, ticks);
            alarms.Refresh();
            return added.All(a => a.IsActive);
        });

        if (isInSample)
        {
            inSample = () =>
            {
                inSample = null;
                Leave();
            };
            _kiln.Publish(0, 5, ticks += 1000);
        }
        else { Leave(); }

        // Long enough for the worker thread to see a sample that came late.
        var seen = alarms.Alarms[^1].Task!;
        for (var i = 0; i < 2; i++)
        {
            _pump.Publish(0, 4 + i, ticks += 1000);
            await Eventually.True(() => seen.State.Extreme >= 4 + i);
        }

        alarms.Refresh();
        Assert.True(_shell.IsStreaming);
        Assert.Equal([false, true], added.Select(a => a.IsActive));
        // The notice stays, and says that it is over.
        Assert.Equal([true, true], added.Select(a => a.IsShown));

        void Leave()
        {
            if (isDisconnect) { _shell.DisconnectCommand.Execute(null); }
            else { _kiln.DropLink(); }
        }
    }

    [Fact]
    public void A_device_with_no_input_on_is_not_started()
    {
        _shell.SelectNoChannelsCommand.Execute(null);

        Start();

        Assert.True(_kiln.Device.IsStreaming);
        Assert.False(_pump.Device.IsStreaming);
        Assert.Equal(["AI0", "AI1"], _shell.Series.Select(s => s.Name));
    }

    [Theory]
    [InlineData(false, "stream")]
    [InlineData(true, "recording")]
    public void When_one_device_does_not_start_the_others_run_and_the_notice_names_it(bool record, string run)
    {
        _pump.Device.DetachCore();
        _shell.RecordStream = record;

        Start();

        Assert.True(_kiln.Device.IsStreaming);
        Assert.Equal(record, _shell.IsRecording);
        Assert.Equal(_kiln.Device.DataChannels.Count(c => c.IsActive), _shell.Series.Count);
        Assert.Equal($"Pump did not start. The {run} runs without it.", _shell.Status);
        Assert.Equal(_shell.Status, _shell.RecordingOutcome);
        Assert.Contains("Pump: The connection to the device closed.", _shell.RecordingOutcomeDetails, StringComparison.Ordinal);

        // The silent Pump is not taken for a lost device.
        Poll(WatchdogPolls, _kiln);
        Assert.True(_shell.IsStreaming);
        Assert.Equal(2, _shell.Boards.Count);
    }

    /// <summary>The user can look at the phone for the first time after the recording.</summary>
    [Fact]
    public async Task The_result_of_a_recording_says_which_device_did_not_start()
    {
        _recorder.Result = new RecordingResult("Session 7", 1000, null);
        _pump.Device.DetachCore();
        _shell.RecordStream = true;
        Start();

        _shell.StreamToggleCommand.Execute(null);
        await _shell.RecordingSaveTask;

        Assert.Equal("Session 7 saved: 1,000 samples. Pump did not start. To see the recording, open Logged Data, IN THIS APP.", _shell.RecordingOutcome);
        Assert.True(_shell.RecordingSaved);
    }

    /// <summary>Raw values must not pass for scaled ones because another device is missing.</summary>
    [Theory]
    [InlineData(false, false, "Pump did not start.", "recording")]
    [InlineData(true, false, "Lost connection to Pump.", "recording")]
    [InlineData(false, true, "Pump did not start.", "stream")]
    [InlineData(true, true, "Lost connection to Pump.", "stream")]
    public void A_missing_device_does_not_hide_what_is_wrong_with_the_recording(
        bool lostLater, bool recordDuringStream, string missing, string run)
    {
        const long megabyte = 1024 * 1024;
        var storage = new FakeDiskSpaceMonitor { PreLoggingResult = new(300 * megabyte, DiskSpaceLevel.Warning) };
        _shell.CreateStorageMonitor = () => storage;
        _shell.RecordStream = !recordDuringStream;
        _kiln.Input(0).ScaleExpression = "x**2**3";
        _kiln.Input(0).IsScalingActive = true;
        if (!lostLater) { _pump.Device.DetachCore(); }

        Start();
        if (lostLater) { _pump.DropLink(); }
        if (recordDuringStream) { _shell.ToggleRecordingCommand.Execute(null); }

        AssertTellsAll(300);
        storage.RaiseLow(80 * megabyte);
        AssertTellsAll(80);

        // The next run has both devices, or only the one that is left, and nothing old to tell.
        _kiln.Input(0).IsScalingActive = false;
        storage.PreLoggingResult = new(1000 * megabyte, DiskSpaceLevel.Ok);
        _shell.StreamToggleCommand.Execute(null);
        if (!lostLater) { _pump.Device.AttachCore(_pump.Core); }
        Start();
        Assert.Equal("", _shell.RecordingOutcome);

        void AssertTellsAll(int free)
        {
            Assert.True(_shell.IsRecording);
            Assert.StartsWith($"{missing} {free} MB free. Not scaled: ", _shell.RecordingOutcome, StringComparison.Ordinal);
            var details = _shell.RecordingOutcomeDetails;
            Assert.Contains($"{missing} The {run} ", details, StringComparison.Ordinal);
            Assert.Contains($"Only {free} MB of storage is free.", details, StringComparison.Ordinal);
            Assert.Contains("raw values, not scaled", details, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_device_that_is_lost_during_the_start_does_not_stop_the_others()
    {
        _shell.RunDeviceStart = work =>
        {
            var failure = work();
            _pump.DropLink();
            return Task.FromResult(failure);
        };

        Start();

        Assert.True(_kiln.Device.IsStreaming);
        Assert.Equal("Kiln", Assert.Single(_shell.Boards).Name);
        Assert.Equal(_kiln.Device.DataChannels.Count(c => c.IsActive), _shell.Series.Count);
        Assert.StartsWith("Pump did not start.", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void When_no_device_starts_the_status_names_each_one_and_gives_a_shared_reason_once()
    {
        _kiln.Device.DetachCore();
        _pump.Device.DetachCore();

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.StartsWith("Could not start the stream. Kiln, Pump: ", _shell.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void A_channel_change_restarts_both_devices()
    {
        Start();

        _shell.RestartPreview(() => _kiln.Device.RemoveChannel(_kiln.Input(1)));

        Assert.True(_shell.IsStreaming);
        Assert.True(_kiln.Device.IsStreaming);
        Assert.True(_pump.Device.IsStreaming);
        Assert.Equal(3, _shell.Series.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void When_one_device_refuses_the_stop_for_a_change_it_stays_in_the_stream_and_Stop_ends_it(bool rate)
    {
        Start();
        var runningRate = _shell.SampleRate;
        _pump.Device.DetachCore();

        if (rate) { _shell.SampleRate = 50; }
        else { _shell.RestartPreview(() => Assert.Fail("The channels changed during a stream.")); }

        Assert.False(_kiln.Device.IsStreaming);
        Assert.True(_pump.Device.IsStreaming);
        Assert.True(_shell.IsStreaming);
        Assert.Equal(_pump.Device.DataChannels.Count(c => c.IsActive), _shell.Series.Count);
        Assert.Equal(runningRate, _shell.SampleRate);
        Assert.Contains("because the stream of Pump did not stop.", _shell.Status, StringComparison.Ordinal);
        Assert.EndsWith(" Kiln stopped.", _shell.Status, StringComparison.Ordinal);

        // Still watched: its samples count, and the silent Kiln is not taken for a lost device.
        Poll(WatchdogPolls, sends: _pump);
        Assert.True(_shell.IsStreaming);
        Assert.Equal(2, _shell.Boards.Count);

        _pump.Device.AttachCore(_pump.Core);
        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_pump.Device.IsStreaming);

        Start();
        Assert.True(_kiln.Device.IsStreaming);
        Assert.True(_pump.Device.IsStreaming);
    }

    /// <summary>INV-REC-7: the run ends, and the user knows that a device can still send.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_device_that_does_not_confirm_the_stop_is_named(bool both)
    {
        _shell.RecordStream = true;
        Start();
        _pump.Device.DetachCore();
        if (both) { _kiln.Device.DetachCore(); }

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(both, _kiln.Device.IsStreaming);
        Assert.StartsWith(both
            ? "Stopped, but these devices did not confirm it and can still send data. Kiln, Pump: "
            : "Stopped, but the device did not confirm it and can still send data. Pump: ", _shell.Status, StringComparison.Ordinal);

        // A second run stops what still sends.
        _pump.Device.AttachCore(_pump.Core);
        if (both) { _kiln.Device.AttachCore(_kiln.Core); }
        Start();
        _shell.StreamToggleCommand.Execute(null);
        Assert.Equal("Streaming stopped.", _shell.Status);
        Assert.False(_pump.Device.IsStreaming);
    }

    [Fact]
    public void A_device_that_refused_the_stop_and_then_sends_nothing_is_let_go()
    {
        Start();
        _pump.Device.DetachCore();
        _shell.SampleRate = 50;

        Poll(WatchdogPolls);

        Assert.False(_shell.IsStreaming);
        Assert.Equal("Kiln", Assert.Single(_shell.Boards).Name);
    }

    [Fact]
    public void Log_to_device_needs_one_device() =>
        Assert.Equal(MobileShellViewModel.LogToDeviceNeedsOneDevice, _shell.SetLoggingMode(logToDevice: true));

    [Fact]
    public void Closing_the_app_lets_go_of_both_devices()
    {
        _shell.Dispose();

        Assert.DoesNotContain(_kiln.Device, ConnectionManager.Instance.ConnectedDevices);
        Assert.DoesNotContain(_pump.Device, ConnectionManager.Instance.ConnectedDevices);
    }
}
