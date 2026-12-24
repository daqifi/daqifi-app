using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Services;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Another program streams on the board, or logs to its SD card. Firmware 3.10.0 then refuses REBOOT
/// and the step into the bootloader. The app showed a restart that did not occur, and an update
/// failed with the advice to pull the cable.
/// </summary>
/// <remarks>
/// The app's real commands, over a scripted board that answers the two questions as the real one
/// does. In the <c>ConnectionManager</c> collection, because the commands use that singleton.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class BoardInUseByAnotherProgramTests : IDisposable
{
    private const string InUse =
        "It streams or logs data now, probably for another program. Stop that first, then try again. " +
        "If no other program uses the device, disconnect it here and connect it again.";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly ScriptedReplyTransport _transport;
    private readonly TestCoreDevice _core;
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-board-in-use-").FullName;

    private const string NoAnswer =
        "The device did not say whether it streams or logs data. If another program records with it, ";

    private const string StreamStateQuestion = "SYSTem:StreamData?";
    private static readonly string s_destinationQuestion = ScpiMessageProducer.GetStreamInterface.Data.Trim();

    /// <summary>1 while the board streams or logs, 0 when not. Null: it does not answer.</summary>
    private int? _streams = 1;

    /// <summary>Where its stream goes: 0 is USB, 1 is WiFi and 2 is the SD card.</summary>
    private int _goesTo = 1;

    /// <summary>Runs when the app asks the board.</summary>
    private Action? _onQuestion;

    /// <summary>What comes on the link before the identity of the board: an answer that is late.</summary>
    private string _lateAnswer = "";

    public BoardInUseByAnotherProgramTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _transport = NewLink();
        _core = new TestCoreDevice("board-in-use", _transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 1, AnalogInRes = 65535 });
    }

    public void Dispose()
    {
        _core.Dispose();
        _transport.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A link to the board, which answers from the fields above.</summary>
    private ScriptedReplyTransport NewLink()
    {
        var board = ScriptedReplyTransport.Board(null);
        return new ScriptedReplyTransport(command =>
        {
            if (command == StreamStateQuestion)
            {
                _onQuestion?.Invoke();
                return _streams is { } streams ? Encoding.ASCII.GetBytes($"{streams}\r\n") : null;
            }

            if (command == StopStream && _streams == 1) { _streams = 0; }

            return command == Identity ? Encoding.ASCII.GetBytes($"{_lateAnswer}DAQiFi,Nq1,1,01-02\r\n")
                : command == "SYSTem:STORage:SD:ENAble?" ? Encoding.ASCII.GetBytes("0\r\n")
                : command == s_destinationQuestion ? Encoding.ASCII.GetBytes($"{_goesTo}\r\n")
                // A stream at 1 Hz whose first sample time did not come yet.
                : command == ScpiMessageProducer.GetStreamStats.Data.Trim()
                    ? Encoding.ASCII.GetBytes("TotalSamplesStreamed=0\r\nTimerISRCalls=0\r\nSampleLossPercent=0\r\n")
                : board.ReplyFor(command);
        })
        {
            IsUsbConnection = true,
        };
    }

    /// <summary>A stream over WiFi, or a log to the SD card, that this app did not start.</summary>
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, true)]
    public async Task Reboot_on_the_computer_is_refused_only_while_the_board_streams(int streams, int goesTo, bool refused)
    {
        (_streams, _goesTo) = (streams, goesTo);

        var (left, messages, sent) = await RebootOnTheComputerAsync(new SerialStreamingDevice("COM-TEST-IN-USE", _core));

        Assert.Equal(!refused, left);
        Assert.Equal(refused ? [$"The device did not reboot. {InUse}"] : [], messages);
        Assert.Equal(!refused, sent.Contains(Reboot));
        if (refused) { Assert.Equal([StreamStateQuestion, s_destinationQuestion], sent); }
    }

    /// <summary>
    /// The board does not tell this app when another program takes its stream, so the app still has
    /// its own preview on. Only the board knows where the stream goes now.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Our_own_preview_is_no_reason_to_refuse_until_another_program_takes_the_stream(int goesTo, bool taken)
    {
        _goesTo = goesTo;
        var device = await OwnPreviewAsync();

        var (left, messages, sent) = await RebootOnTheComputerAsync(device);

        Assert.Equal(!taken, left);
        Assert.Equal(taken ? [$"The device did not reboot. {InUse}"] : [], messages);
        Assert.Equal(!taken, sent.Contains(StopStream));
        Assert.Equal(!taken, sent.Contains(Reboot));
        if (taken) { Assert.Equal([StreamStateQuestion, s_destinationQuestion], sent); }
    }

    /// <summary>The board says that it writes to its card. This app started that, so the user can stop it here.</summary>
    [Fact]
    public async Task Our_own_log_to_the_card_must_be_stopped_before_a_reboot()
    {
        _goesTo = 2;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();
        Assert.True(device.IsLoggingToSdCard);

        var (left, messages, sent) = await RebootOnTheComputerAsync(device);

        Assert.False(left);
        Assert.Equal(["The device did not reboot. It logs data to its SD card now. Stop that recording first, then try again."], messages);
        Assert.Equal([StreamStateQuestion, s_destinationQuestion], sent);
    }

    /// <summary>A board that hangs gives no answer, and it can need the restart.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_that_does_not_answer_gets_a_reboot_only_when_the_user_says_yes(bool yes)
    {
        _streams = null;

        var (left, messages, sent) = await RebootOnTheComputerAsync(
            new SerialStreamingDevice("COM-TEST-IN-USE", _core), yes ? MessageBoxResult.Yes : MessageBoxResult.No);

        Assert.Equal([$"{NoAnswer}a reboot ends that recording. Reboot it anyway?"], messages);
        Assert.Equal(yes, left);
        Assert.Equal(yes, sent.Contains(Reboot));
        if (!yes) { Assert.Equal([StreamStateQuestion], sent); }
    }

    /// <summary>
    /// Frames say nothing about whose stream runs. Old ones can wait behind a slow subscriber and come
    /// out during the check, so the board is asked with a sustained stream too.
    /// </summary>
    [Theory]
    [InlineData(true, 0, OtherProgramUse.None)]
    [InlineData(true, 1, OtherProgramUse.Known)]
    [InlineData(false, 0, OtherProgramUse.None)]
    [InlineData(false, 1, OtherProgramUse.Known)]
    public async Task The_board_is_asked_also_while_frames_come_in(bool sustained, int goesTo, OtherProgramUse expected)
    {
        _goesTo = goesTo;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        using var firstFrame = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim(sustained);
        using var end = new CancellationTokenSource();
        device.DeviceMessageDispatched = _ =>
        {
            firstFrame.Set();
            release.Wait(Patience);
        };
        var frames = Task.Run(async () =>
        {
            for (uint i = 0; !end.IsCancellationRequested && (sustained || i < 12); i++)
            {
                core.Feed(Frame(i));
                if (sustained) { await Task.Delay(10); }
            }
        });
        Assert.True(firstFrame.Wait(Patience));
        var before = link.Commands.Count;

        var asked = device.AskOtherProgramUseAsync();
        if (!sustained)
        {
            await Task.Delay(1190);
            release.Set();
        }

        Assert.Equal(expected, await asked.WaitAsync(Patience));
        await end.CancelAsync();
        await frames.WaitAsync(Patience);
        Assert.Equal([StreamStateQuestion, s_destinationQuestion], link.Commands.Skip(before));
    }

    /// <summary>
    /// On the wire, the frames of a preview hide the answer: Core reads them as a part of the line. The
    /// preview is not stopped to get an answer, because that can be the stream of another program now.
    /// </summary>
    [Fact]
    public async Task When_the_frames_hide_the_answer_the_user_is_asked_and_nothing_is_stopped()
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        await AskWhileFramesHideTheAnswerAsync(device, link);
    }

    /// <summary>The late "0" answers the first REBOOT. By the second one, another program can stream.</summary>
    [Fact]
    public async Task A_late_answer_is_not_taken_for_the_answer_to_the_next_reboot()
    {
        _streams = null;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        await RebootOnTheComputerAsync(device, MessageBoxResult.No);
        _onQuestion = () => _transport.Answer("0\r\n"u8.ToArray());

        var (left, messages, sent) = await RebootOnTheComputerAsync(device, MessageBoxResult.No);

        Assert.False(left);
        Assert.Equal([$"{NoAnswer}a reboot ends that recording. Reboot it anyway?"], messages);
        Assert.Empty(sent);
    }

    /// <summary>
    /// START, REBOOT and UPDATE share one connection, so they share a question without an answer too: the
    /// late answer to one of them would be read by the next one.
    /// </summary>
    [Fact]
    public async Task A_start_and_a_reboot_share_the_missed_answer()
    {
        _streams = null;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        Assert.Throws<CaptureStartBlockedException>(device.InitializeStreaming);
        _streams = 0;

        var (left, messages, sent) = await RebootOnTheComputerAsync(device, MessageBoxResult.No);

        Assert.False(left);
        Assert.Equal([$"{NoAnswer}a reboot ends that recording. Reboot it anyway?"], messages);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_start_does_not_ask_again_after_a_reboot_without_an_answer()
    {
        _streams = null;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        await RebootOnTheComputerAsync(device, MessageBoxResult.No);
        _streams = 0;
        var before = _transport.Commands.Count;

        var refusal = Assert.Throws<CaptureStartBlockedException>(device.InitializeStreaming);

        Assert.Equal(AbstractStreamingDevice.StartRefusedWithoutAnswer, refusal.Message);
        Assert.Empty(_transport.Commands.Skip(before));
    }

    /// <summary>
    /// The user presses REBOOT during a preview, whose frames hide the answer, and then NO. That must not
    /// block the next start. A late "0" must not be the answer to its question.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_reboot_question_during_a_preview_the_next_start_asks_again(bool taken)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        await AskWhileFramesHideTheAnswerAsync(device, link);
        device.StopStreaming();
        await Eventually.True(() => link.Commands.Contains(StopStream));
        (_streams, _goesTo, _lateAnswer) = (taken ? 1 : 0, 1, "0\r\n");
        var before = link.Commands.Count;

        var refusal = Record.Exception(device.InitializeStreaming);

        Assert.Equal(taken ? AbstractStreamingDevice.StartRefusedForAnotherProgram : null, refusal?.Message);
        Assert.Equal(!taken, device.IsStreaming);
        Assert.Equal([Identity, StreamStateQuestion], link.Commands.Skip(before).Take(2));
    }

    /// <summary>
    /// Only one program can be on our link, so an earlier one left this stream. Firmware 3.10.0 refuses
    /// the restart until it is stopped.
    /// </summary>
    [Fact]
    public async Task A_stream_that_was_left_on_our_link_is_stopped_before_the_reboot()
    {
        _goesTo = 0;

        var (left, messages, sent) = await RebootOnTheComputerAsync(new SerialStreamingDevice("COM-TEST-IN-USE", _core));

        Assert.True(left);
        Assert.Empty(messages);
        Assert.InRange(sent.IndexOf(StopStream), 0, sent.IndexOf(Reboot) - 1);
    }

    /// <summary>The user presses DISCONNECT while the app waits for the answer of the board.</summary>
    [Fact]
    public async Task A_device_that_leaves_during_the_question_gets_no_reboot()
    {
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core) { DeviceSerialNo = "" };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _onQuestion = () => ConnectionManager.Instance.UnregisterConnectedDevice(device);
        var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = new MessageBoxes(MessageBoxResult.OK) };

        await RunAsync(shell.RebootDeviceCommand, device);

        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
        Assert.DoesNotContain(Reboot, _transport.Commands);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(null, false)]
    public async Task Reboot_on_the_phone_is_refused_only_while_the_board_streams(int? streams, bool refused)
    {
        // Not over WiFi, where the phone would be the program that gets the stream.
        (_streams, _goesTo) = (streams, 0);
        var device = new ShellTestDevice("DAQiFi-TEST");
        device.AttachCore(_core);
        device.SyncFromCore(_core);
        device.IpAddress = "192.168.4.1"; // After the sync, which replaces it: the release is filed under it.
        using var shell = new MobileShellViewModel { ChannelSets = new(), PostToUiThread = action => action() };
        device.AdoptInto(shell);
        shell.OpenDeviceSheetCommand.Execute(null);
        var sheet = shell.DeviceSheet!;

        sheet.RebootCommand.Execute(null);
        await RunAsync(sheet.ConfirmRebootCommand, null);
        if (streams is null)
        {
            Assert.True(shell.IsConnected);
            Assert.True(sheet.IsRebootConfirmationShown);
            Assert.Equal($"{NoAnswer}a reboot ends that recording. Reboot it anyway?", sheet.RebootQuestion);
            Assert.DoesNotContain(Reboot, device.Sent.Select(command => command.Trim()));
            await RunAsync(sheet.ConfirmRebootCommand, null);
        }

        Assert.Equal(refused, shell.IsConnected);
        Assert.Equal(refused ? $"The device did not reboot. {InUse}" : null, sheet.RebootError);
        await shell.PendingRelease("192.168.4.1").WaitAsync(Patience);
        Assert.Equal(!refused, device.Sent.Select(command => command.Trim()).Contains(Reboot));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public async Task A_firmware_update_does_not_start_while_the_board_streams(int? streams, bool yes, bool starts)
    {
        _streams = streams;
        var file = Path.Combine(_directory, "firmware.hex");
        await File.WriteAllTextAsync(file, ":00000001FF");
        var host = new AskedHost(yes)
        {
            SelectedDevice = new SerialStreamingDevice("COM-TEST-IN-USE", _core),
            FirmwareFilePath = file,
        };
        var updates = new FakeFirmwareUpdateService();
        var coordinator = new FirmwareUpdateCoordinator(
            host, updates, new FakeFirmwareDownloadService(), NullLogger<FirmwareUpdateService>.Instance,
            new RecordingAppLogger(), _directory, wifiUpdateModeSettleDelay: TimeSpan.Zero, canFlashWifiModule: false,
            readPostRestartVersion: (_, _) => Task.FromResult<string?>("3.10.0"),
            readPostRestartNetworkSettings: (_, _) => Task.FromResult<ReportedNetworkSettings?>(null));

        await coordinator.UploadFirmwareAsync().WaitAsync(Patience);

        Assert.Equal(starts ? 1 : 0, updates.Pic32FlashCount);
        Assert.Equal(streams == 1 ? [$"The firmware update did not start. {InUse}"] : [], host.ErrorMessages);
        Assert.Equal(streams == 1, host.HasErrorOccured);
        Assert.Equal(streams is null ? [$"{NoAnswer}the update ends that recording. Update it anyway?"] : [], host.Questions);
        Assert.False(host.IsFirmwareUploading);
        Assert.Null(host.DeviceBeingUpdated);
        Assert.True(_core.IsConnected);
    }

    private static string Identity => ScpiMessageProducer.GetDeviceIdentity.Data.Trim();

    private static string Reboot => ScpiMessageProducer.RebootDevice.Data.Trim();

    private static string StopStream => ScpiMessageProducer.StopStreaming.Data.Trim();

    /// <summary>A device whose preview the user started, and that gets no frame now.</summary>
    private async Task<SerialStreamingDevice> OwnPreviewAsync()
    {
        await StartWhenTheCardIsOffAsync(_core.StartStreaming);
        await StartIsOnTheWireAsync(_transport);
        return new SerialStreamingDevice("COM-TEST-IN-USE", _core) { IsStreaming = true };
    }

    /// <summary>A preview at 100 Hz of AI0 whose frames the app counts.</summary>
    private async Task<CoreDecodingHarness.ProbeDevice> PreviewWithFramesAsync(
        CoreDecodingHarness.FrameFeedingCoreDevice core, ScriptedReplyTransport link)
    {
        core.Connect();
        core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = 1, AnalogInRes = 65535, TimestampFreq = CoreDecodingHarness.TicksPerSecond,
        });
        var device = new CoreDecodingHarness.ProbeDevice();
        device.Attach(core);
        device.StreamingFrequency = 100;
        device.AddChannel(device.DataChannels.Single());
        // The board is free until this start.
        var streams = _streams;
        _streams = 0;
        await StartWhenTheCardIsOffAsync(device.InitializeStreaming);
        await StartIsOnTheWireAsync(link);
        _streams = streams;
        return device;
    }

    /// <summary>Asks as REBOOT does while frames come in on the link. The user must be asked, and nothing is stopped.</summary>
    private static async Task AskWhileFramesHideTheAnswerAsync(CoreDecodingHarness.ProbeDevice device, ScriptedReplyTransport link)
    {
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var end = new CancellationTokenSource();
        var frames = Task.Run(async () =>
        {
            for (uint i = 0; !end.IsCancellationRequested; i++)
            {
                using var bytes = new MemoryStream();
                Frame(i).WriteDelimitedTo(bytes);
                link.Answer(bytes.ToArray());
                firstFrame.TrySetResult();
                await Task.Delay(10);
            }
        });
        await firstFrame.Task.WaitAsync(Patience);
        var before = link.Commands.Count;

        var use = await device.AskOtherProgramUseAsync().WaitAsync(Patience);
        await end.CancelAsync();
        await frames.WaitAsync(Patience);

        Assert.Equal(OtherProgramUse.Possible, use);
        Assert.Equal([StreamStateQuestion], link.Commands.Skip(before));
    }

    private static DaqifiOutMessage Frame(uint index) => CoreDecodingHarness.FloatFrame(
        CoreDecodingHarness.FirstCounter + index * (CoreDecodingHarness.TicksPerSecond / 100), 1f);

    /// <summary>Core writes from a queue of its own.</summary>
    private static Task StartIsOnTheWireAsync(ScriptedReplyTransport link) => Eventually.True(
        () => link.Commands.Any(c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)));

    private static Task StartWhenTheCardIsOffAsync(Action start) => Eventually.True(() =>
    {
        try
        {
            start();
            return true;
        }
        catch (SdCardBusyException)
        {
            // Core asks the board first whether its card is off.
            return false;
        }
    });

    /// <summary>REBOOT in the desktop drawer.</summary>
    /// <returns>Whether the device left the list, what the user read, and what went to the board.</returns>
    private async Task<(bool Left, List<string> Messages, List<string> Sent)> RebootOnTheComputerAsync(
        SerialStreamingDevice device, MessageBoxResult answer = MessageBoxResult.OK)
    {
        device.DeviceSerialNo = "";
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        try
        {
            var messages = new MessageBoxes(answer);
            var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = messages, SelectedDevice = device };
            var before = _transport.Commands.Count;

            await RunAsync(shell.RebootDeviceCommand, device);

            var left = !ConnectionManager.Instance.ConnectedDevices.Contains(device);
            Assert.Equal(left, !ReferenceEquals(device, shell.SelectedDevice));
            return (left, messages.Shown, _transport.Commands.Skip(before).ToList());
        }
        finally
        {
            ConnectionManager.Instance.UnregisterConnectedDevice(device);
        }
    }

    private static async Task RunAsync(ICommand command, object? parameter)
    {
        command.Execute(parameter);
        if (command is IAsyncRelayCommand { ExecutionTask: { } run })
        {
            await run.WaitAsync(Patience);
        }
    }

    private sealed class MessageBoxes(MessageBoxResult answer) : IMessageBoxService
    {
        internal List<string> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add(messageBoxText);
            return Task.FromResult(answer);
        }
    }
    /// <summary>Says yes to the usual question before an update, and answers the ones after it.</summary>
    private sealed class AskedHost(bool yes) : FakeFirmwareUpdateHost
    {
        private bool _started;

        internal List<string> Questions { get; } = [];

        public override Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken)
        {
            if (!_started)
            {
                _started = true;
                return Task.FromResult(true);
            }

            Questions.Add(message);
            return Task.FromResult(yes);
        }
    }
}
