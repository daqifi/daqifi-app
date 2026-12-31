using System.Collections.Concurrent;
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
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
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

    private const string PreviewQuestion =
        "This device streams to the app now. A reboot ends that stream. If another program records with the device, " +
        "that recording ends too. Reboot it anyway?";

    private const string RecordingQuestion =
        "The app records from this device now. A reboot ends that recording. If another program records with the device, " +
        "its recording ends too. Reboot it anyway?";

    private const string UpdateQuestion =
        "This device streams to the app now. The update ends that stream. If another program records with the device, " +
        "that recording ends too. Update it anyway?";

    private const string StreamStateQuestion = "SYSTem:StreamData?";
    private static readonly string s_destinationQuestion = ScpiMessageProducer.GetStreamInterface.Data.Trim();

    /// <summary>1 while the board streams or logs, 0 when not. Null: it does not answer.</summary>
    private int? _streams = 1;

    /// <summary>Where its stream goes: 0 is USB, 1 is WiFi and 2 is the SD card.</summary>
    private int _goesTo = 1;

    /// <summary>The board takes commands, and its answers come later, in order.</summary>
    private volatile bool _hangs;

    /// <summary>Runs when the app asks the board.</summary>
    private Action? _onQuestion;

    /// <summary>Runs when the app asks the user, before the answer.</summary>
    private Func<Task>? _onUserQuestion;

    /// <summary>The numbered samples that came to the app.</summary>
    private readonly ConcurrentQueue<int> _numbers = [];

    public BoardInUseByAnotherProgramTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _transport = NewLink();
        _core = new TestCoreDevice("board-in-use", _transport);
        _core.Connect();
        // Core takes the board over at the connect, so another program starts after that.
        _streams = 0;
        _core.InitializeAsync().WaitAsync(Patience).GetAwaiter().GetResult();
        _streams = 1;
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
        var board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1", DeviceSn = 1, DeviceFwRev = "3.4.0",
            AnalogInPortNum = 1, AnalogInRes = 65535, TimestampFreq = CoreDecodingHarness.TicksPerSecond,
        });
        var late = new List<byte>();
        return new ScriptedReplyTransport(command =>
        {
            late.AddRange(Answer(command) ?? []);
            if (_hangs) { return null; }

            byte[] answers = [.. late];
            late.Clear();
            return answers;
        })
        {
            IsUsbConnection = true,
        };

        byte[]? Answer(string command)
        {
            if (command == StreamStateQuestion)
            {
                _onQuestion?.Invoke();
                return _streams is { } streams ? Encoding.ASCII.GetBytes($"{streams}\r\n") : null;
            }

            if (command == StopStream && _streams == 1) { _streams = 0; }

            return command == "SYSTem:STORage:SD:ENAble?" ? Encoding.ASCII.GetBytes("0\r\n")
                : command == s_destinationQuestion ? Encoding.ASCII.GetBytes($"{_goesTo}\r\n")
                // A stream at 1 Hz whose first sample time did not come yet.
                : command == ScpiMessageProducer.GetStreamStats.Data.Trim()
                    ? Encoding.ASCII.GetBytes("TotalSamplesStreamed=0\r\nTimerISRCalls=0\r\nSampleLossPercent=0\r\n")
                : board.ReplyFor(command);
        }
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
    /// The app has its own preview on, and no frame comes. The board does not tell this app when another
    /// program takes its stream. So after the user gave up the preview, the board is asked where the
    /// stream goes now. A refusal keeps no one from the next start.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task When_no_frame_comes_the_board_is_asked_after_the_yes(int goesTo, bool taken)
    {
        _goesTo = goesTo;
        var device = await OwnPreviewAsync();

        var (left, messages, sent) = await RebootOnTheComputerAsync(device, MessageBoxResult.Yes);

        Assert.Equal(!taken, left);
        Assert.Equal(taken ? [PreviewQuestion, $"The device did not reboot. {InUse}"] : [PreviewQuestion], messages);
        Assert.Equal(!taken, sent.Contains(StopStream));
        Assert.Equal(!taken, sent.Contains(Reboot));
        Assert.Equal([StreamStateQuestion, s_destinationQuestion], sent.Take(2));
        if (!taken) { return; }

        Assert.Equal(2, sent.Count);
        device.StopStreaming();
        await Eventually.True(() => _transport.Commands.Contains(StopStream));
        _streams = 0;
        Assert.Null(Record.Exception(device.InitializeStreaming));
    }

    /// <summary>The same for UPDATE.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task When_no_frame_comes_an_update_asks_the_board_after_the_yes(int goesTo, bool taken)
    {
        _goesTo = goesTo;
        var (coordinator, host, updates) = await NewUpdateAsync(await OwnPreviewAsync(), yes: true);
        var before = _transport.Commands.Count;

        await coordinator.UploadFirmwareAsync().WaitAsync(Patience);

        Assert.Equal([UpdateQuestion], host.Questions);
        Assert.Equal(taken ? [$"The firmware update did not start. {InUse}"] : [], host.ErrorMessages);
        Assert.Equal(taken ? 0 : 1, updates.Pic32FlashCount);
        Assert.Equal([StreamStateQuestion, s_destinationQuestion], WithoutIdentity(_transport.Commands.Skip(before)));
    }

    /// <summary>The board says that it writes to its card. This app started that, so the user can stop it here.</summary>
    [Fact]
    public async Task Our_own_log_to_the_card_must_be_stopped_before_a_reboot()
    {
        (_streams, _goesTo) = (0, 2);
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();
        _streams = 1;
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
    /// A question to the board during our own stream gets no answer that the app can read, and it cost
    /// 5 s of samples. So the user is asked at once, and NO changes nothing.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reboot_during_our_own_stream_asks_the_user_and_loses_no_sample(bool recording, bool yes)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        var question = new MessageBoxes(yes ? MessageBoxResult.Yes : MessageBoxResult.No, OnUserQuestion);
        using var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = question };
        try
        {
            if (!shell.ConnectedDevices.Contains(device)) { shell.ConnectedDevices.Add(device); }
            if (recording) { shell.IsRecording = true; } else { shell.StartLiveViewCommand.Execute(null); }
            Assert.Equal((true, recording), (shell.IsLogging, LoggingManager.Instance.IsRecording));

            var sent = await WhileNumberedSamplesComeInAsync(
                device, link, () => RunAsync(shell.RebootDeviceCommand, device), streamGoesOn: !yes);

            Assert.Equal([recording ? RecordingQuestion : PreviewQuestion], question.Shown);
            Assert.Equal(!yes, ConnectionManager.Instance.ConnectedDevices.Contains(device));
            if (yes)
            {
                Assert.InRange(sent.IndexOf(StopStream), 0, sent.IndexOf(Reboot) - 1);
            }
            else
            {
                Assert.Empty(sent);
                Assert.Equal((true, recording), (shell.IsLogging, LoggingManager.Instance.IsRecording));
            }
        }
        finally
        {
            shell.IsLogging = false;
            LoggingManager.Instance.Active = false;
            ConnectionManager.Instance.UnregisterConnectedDevice(device);
        }
    }

    /// <summary>The same for UPDATE. It is locked during a run, so this is a run that started at the last moment.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_during_our_own_stream_asks_the_user_and_loses_no_sample(bool yes)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        var (coordinator, host, updates) = await NewUpdateAsync(device, yes);

        // The write is a fake, so the stream goes on after YES too.
        var sent = await WhileNumberedSamplesComeInAsync(
            device, link, () => coordinator.UploadFirmwareAsync().WaitAsync(Patience), streamGoesOn: true);

        Assert.Equal([UpdateQuestion], host.Questions);
        Assert.Equal(yes ? 1 : 0, updates.Pic32FlashCount);
        if (!yes) { Assert.Empty(sent); }
    }

    /// <summary>
    /// The frames pause, and come again during a question. A question to the board would hide them from the
    /// app, so it goes out only after the user gave up the stream.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_paused_frames_come_again_a_no_loses_no_sample_and_the_next_start_works(bool update)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        var pause = new TaskCompletionSource();
        // The first question of the app, to the user or to the board, ends the pause.
        _onQuestion = () => pause.TrySetResult();
        _onUserQuestion = () => ResumeAsync(pause);

        var sent = await WhileNumberedSamplesComeInAsync(
            device, link, await PressAsync(device, update, yes: false), streamGoesOn: true, pause);

        Assert.Empty(sent);
        device.StopStreaming();
        await Eventually.True(() => link.Commands.Last() == StopStream);
        _streams = 0;
        Assert.Null(Record.Exception(device.InitializeStreaming));
        Assert.True(device.IsStreaming);
    }

    /// <summary>
    /// The same, with YES. When the frames come again before the YES, the board is not asked. When they
    /// hide its answer, the reboot or the update goes on, because the user was told about other programs.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task When_paused_frames_come_again_a_yes_goes_on(bool update, bool duringTheQuestionToTheBoard)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        var pause = new TaskCompletionSource();
        if (duringTheQuestionToTheBoard) { _onQuestion = () => pause.TrySetResult(); }
        else { _onUserQuestion = () => ResumeAsync(pause); }

        var sent = await WhileNumberedSamplesComeInAsync(
            device, link, await PressAsync(device, update, yes: true), streamGoesOn: false, pause);

        // Core reads some of the answers between the frames, and then it asks where the stream goes too.
        var questions = sent.Where(command => command is StreamStateQuestion || command == s_destinationQuestion).Distinct();
        Assert.Equal(duringTheQuestionToTheBoard ? [StreamStateQuestion] : [], questions.Take(1));
        if (!update) { Assert.InRange(sent.IndexOf(StopStream), 0, sent.IndexOf(Reboot) - 1); }
    }

    /// <summary>At 1 Hz a frame that is 1.9 s old is the last one, and not a sign of a stop.</summary>
    [Theory]
    [InlineData(1, 2000)]
    [InlineData(2, 1000)]
    [InlineData(1000, 1000)]
    public void A_stream_runs_now_when_a_frame_came_in_the_last_two_periods(int rateHz, long milliseconds) =>
        Assert.Equal(milliseconds, AbstractStreamingDevice.OwnStreamLimitMilliseconds(rateHz));

    /// <summary>
    /// The board hangs behind the question, and says later that it was free then. By the next REBOOT another
    /// program streams, and that late answer must not count.
    /// </summary>
    [Fact]
    public async Task A_late_answer_is_not_taken_for_the_answer_to_the_next_reboot()
    {
        _streams = 0;
        _onQuestion = () => _hangs = true;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        var (_, messages, _) = await RebootOnTheComputerAsync(device, MessageBoxResult.No);
        Assert.Equal([$"{NoAnswer}a reboot ends that recording. Reboot it anyway?"], messages);
        (_streams, _onQuestion, _hangs) = (1, null, false);

        (var left, messages, var sent) = await RebootOnTheComputerAsync(device, MessageBoxResult.No);

        Assert.False(left);
        Assert.Equal([$"The device did not reboot. {InUse}"], messages);
        Assert.Equal([StreamStateQuestion, s_destinationQuestion], sent);
    }

    /// <summary>A question without an answer does not block the next one when the board answers again.</summary>
    [Fact]
    public async Task A_board_that_answers_again_can_start_after_a_reboot_without_an_answer()
    {
        _hangs = true;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);
        Assert.Equal(
            AbstractStreamingDevice.StartRefusedWithoutAnswer,
            Assert.Throws<CaptureStartBlockedException>(device.InitializeStreaming).Message);
        await RebootOnTheComputerAsync(device, MessageBoxResult.No);
        (_streams, _hangs) = (0, false);

        await StartWhenTheCardIsOffAsync(device.InitializeStreaming);

        Assert.True(device.IsStreaming);
    }

    /// <summary>The user presses REBOOT during a preview, and then NO. The next start asks the board as usual.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_reboot_question_during_a_preview_the_next_start_asks_again(bool taken)
    {
        _goesTo = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        var device = await PreviewWithFramesAsync(core, link);
        using var end = new CancellationTokenSource();
        var frames = SendFramesAsync(link, end.Token);
        await device.AskOtherProgramUseAsync().WaitAsync(Patience);
        await end.CancelAsync();
        await frames.WaitAsync(Patience);
        var before = link.Commands.Count;
        device.StopStreaming();
        // Core asks who the board is before it sends the stop, so the first command is not the stop.
        await Eventually.True(() => link.Commands.Skip(before).Contains(StopStream));
        var start = link.Commands.Count;
        (_streams, _goesTo) = (taken ? 1 : 0, 1);

        var refusal = Record.Exception(device.InitializeStreaming);

        Assert.Equal(taken ? AbstractStreamingDevice.StartRefusedForAnotherProgram : null, refusal?.Message);
        Assert.Equal(!taken, device.IsStreaming);
        Assert.Equal(StreamStateQuestion, WithoutIdentity(link.Commands.Skip(start)).First());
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

    /// <summary>
    /// The board refuses the reboot. The app removed the device from the list anyway, and said nothing.
    /// </summary>
    [Fact]
    public async Task A_refused_reboot_on_the_computer_keeps_the_device_and_says_so()
    {
        _streams = 0;
        _transport.RefusesReboot = true;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core);

        var (left, messages, sent) = await RebootOnTheComputerAsync(device);

        Assert.False(left);
        Assert.Equal([AbstractStreamingDevice.RebootRefused], messages);
        Assert.Contains(Reboot, sent);
        Assert.True(device.IsConnected);

        // The next one works.
        _transport.RefusesReboot = false;
        (left, messages, _) = await RebootOnTheComputerAsync(device);
        Assert.True(left);
        Assert.Empty(messages);
        Assert.False(device.IsConnected);
    }

    [Fact]
    public async Task A_refused_reboot_on_the_phone_keeps_the_device_and_says_so()
    {
        _streams = 0;
        _transport.RefusesReboot = true;
        var device = new ShellTestDevice("DAQiFi-TEST");
        device.AttachCore(_core);
        device.SyncFromCore(_core);
        using var shell = new MobileShellViewModel { ChannelSets = new(), PostToUiThread = action => action() };
        device.AdoptInto(shell);
        shell.OpenDeviceSheetCommand.Execute(null);
        var sheet = shell.DeviceSheet!;

        sheet.RebootCommand.Execute(null);
        await RunAsync(sheet.ConfirmRebootCommand, null);

        Assert.True(shell.IsConnected);
        Assert.Same(sheet, shell.DeviceSheet);
        Assert.Equal(AbstractStreamingDevice.RebootRefused, sheet.RebootError);
        Assert.Contains(Reboot, _transport.Commands);
        Assert.Equal(0, device.DisconnectCalls);
    }

    /// <summary>
    /// The link goes down while the reboot waits for another operation. No command went out, so it is a
    /// lost connection like any other, and the reboot failed (review of PR #1691).
    /// </summary>
    [Fact]
    public async Task The_link_that_drops_before_the_reboot_command_is_reported_as_lost()
    {
        _streams = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        core.Connect();
        await core.InitializeAsync();
        var device = new UsbDevice(core);
        var lost = 0;
        device.ConnectionLost += (_, _) => Interlocked.Increment(ref lost);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var free = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = core.RunExclusiveAsync(async _ =>
        {
            held.SetResult();
            await free.Task;
        });
        await held.Task.WaitAsync(Patience);

        var reboot = device.RebootAsync();
        link.Disconnect();
        free.SetResult();
        await other.WaitAsync(Patience);

        await Assert.ThrowsAnyAsync<Exception>(() => reboot.WaitAsync(Patience));
        Assert.DoesNotContain(Reboot, link.Commands);
        Assert.Equal(1, lost);
        await Assert.ThrowsAsync<Daqifi.Core.Device.DeviceNotConnectedException>(device.RebootAsync);
        Assert.Equal(1, lost);
        device.Disconnect();
    }

    /// <summary>The link that ends with a reboot is no lost connection: no message, and no reconnect.</summary>
    [Fact]
    public async Task The_link_that_drops_during_a_reboot_is_not_reported_as_lost()
    {
        _streams = 0;
        using var link = NewLink();
        using var core = new CoreDecodingHarness.FrameFeedingCoreDevice(link);
        core.Connect();
        await core.InitializeAsync();
        var device = new UsbDevice(core);
        var lost = 0;
        device.ConnectionLost += (_, _) => Interlocked.Increment(ref lost);

        var reboot = device.RebootAsync();
        await Eventually.True(() => link.Commands.Contains(Reboot));
        link.Disconnect();
        await reboot.WaitAsync(Patience);

        Assert.False(device.IsConnected);
        Assert.Equal(0, lost);
        device.Disconnect();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(null, false)]
    public async Task Reboot_on_the_phone_is_refused_only_while_the_board_streams(int? streams, bool refused)
    {
        // Over WiFi: this link of the test is USB, and a stream to that one would be left from this app.
        (_streams, _goesTo) = (streams, 1);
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
            Assert.DoesNotContain(Reboot, _transport.Commands);
            await RunAsync(sheet.ConfirmRebootCommand, null);
        }

        Assert.Equal(refused, shell.IsConnected);
        Assert.Equal(refused ? $"The device did not reboot. {InUse}" : null, sheet.RebootError);
        await shell.PendingRelease("192.168.4.1").WaitAsync(Patience);
        Assert.Equal(!refused, _transport.Commands.Contains(Reboot));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public async Task A_firmware_update_does_not_start_while_the_board_streams(int? streams, bool yes, bool starts)
    {
        _streams = streams;
        var (coordinator, host, updates) = await NewUpdateAsync(new SerialStreamingDevice("COM-TEST-IN-USE", _core), yes);

        await coordinator.UploadFirmwareAsync().WaitAsync(Patience);

        Assert.Equal(starts ? 1 : 0, updates.Pic32FlashCount);
        Assert.Equal(streams == 1 ? [$"The firmware update did not start. {InUse}"] : [], host.ErrorMessages);
        Assert.Equal(streams == 1, host.HasErrorOccured);
        Assert.Equal(streams is null ? [$"{NoAnswer}the update ends that recording. Update it anyway?"] : [], host.Questions);
        Assert.False(host.IsFirmwareUploading);
        Assert.Null(host.DeviceBeingUpdated);
        Assert.True(_core.IsConnected);
    }

    /// <summary>The number of the last sample before a pause.</summary>
    private const int PauseAfter = 30;

    private static string Reboot => ScpiMessageProducer.RebootDevice.Data.Trim();

    private static string StopStream => ScpiMessageProducer.StopStreaming.Data.Trim();

    /// <summary>UPDATE with a file of the user, over a fake write.</summary>
    private async Task<(FirmwareUpdateCoordinator, AskedHost, FakeFirmwareUpdateService)> NewUpdateAsync(
        SerialStreamingDevice device, bool yes)
    {
        device.DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1;
        var file = Path.Combine(_directory, "firmware.hex");
        await File.WriteAllTextAsync(file, ":00000001FF");
        var host = new AskedHost(yes, OnUserQuestion) { SelectedDevice = device, FirmwareFilePath = file };
        var updates = new FakeFirmwareUpdateService();
        var coordinator = new FirmwareUpdateCoordinator(
            host, updates, new FakeFirmwareDownloadService(), NullLogger<FirmwareUpdateService>.Instance,
            new RecordingAppLogger(), _directory, wifiUpdateModeSettleDelay: TimeSpan.Zero, canFlashWifiModule: false,
            readPostRestartVersion: (_, _) => Task.FromResult<string?>("3.10.0"),
            readPostRestartNetworkSettings: (_, _) => Task.FromResult<ReportedNetworkSettings?>(null))
        {
            CalibrationOf = _ => null
        };
        return (coordinator, host, updates);
    }

    /// <summary>
    /// Sends numbered samples on the link, as a board does, and runs <paramref name="press"/> among them.
    /// When the stream goes on, each number up to the last one must have come, in order.
    /// </summary>
    /// <param name="pause">No sample comes after number 30 until this ends. The press comes 1,150 ms after it.</param>
    /// <returns>What went to the board since the press.</returns>
    private async Task<List<string>> WhileNumberedSamplesComeInAsync(
        SerialStreamingDevice device, ScriptedReplyTransport link, Func<Task> press, bool streamGoesOn,
        TaskCompletionSource? pause = null)
    {
        device.DataChannels.Single().OnChannelUpdated += (_, sample) => _numbers.Enqueue((int)sample.Value);
        using var end = new CancellationTokenSource();
        var frames = SendFramesAsync(link, end.Token, pause?.Task);
        await Eventually.True(() => pause is null ? _numbers.Count >= 10 : _numbers.LastOrDefault() == PauseAfter);
        if (pause is not null) { await Task.Delay(1150); }
        var before = link.Commands.Count;

        await press();

        if (streamGoesOn)
        {
            var atTheEnd = _numbers.Count;
            await Eventually.True(() => _numbers.Count >= atTheEnd + 10);
        }

        await end.CancelAsync();
        var last = await frames.WaitAsync(Patience);
        if (streamGoesOn)
        {
            await Eventually.True(() => _numbers.LastOrDefault() == last);
            Assert.Equal(Enumerable.Range(_numbers.First(), last - _numbers.First() + 1), _numbers);
            Assert.Equal(0, device.StreamGapCount);
            Assert.True(device.IsStreaming);
        }

        return WithoutIdentity(link.Commands.Skip(before));
    }

    /// <summary>The frames come again, and the app gets one before the user answers.</summary>
    private async Task ResumeAsync(TaskCompletionSource pause)
    {
        pause.TrySetResult();
        await Eventually.True(() => _numbers.LastOrDefault() > PauseAfter);
    }

    private Task OnUserQuestion() => _onUserQuestion?.Invoke() ?? Task.CompletedTask;

    /// <summary>REBOOT in the desktop drawer, or UPDATE, and the answer of the user.</summary>
    private async Task<Func<Task>> PressAsync(SerialStreamingDevice device, bool update, bool yes)
    {
        if (update)
        {
            var (coordinator, _, updates) = await NewUpdateAsync(device, yes);
            return async () =>
            {
                await coordinator.UploadFirmwareAsync().WaitAsync(Patience);
                Assert.Equal(yes ? 1 : 0, updates.Pic32FlashCount);
            };
        }

        return async () =>
        {
            var shell = new DaqifiViewModel(new NullDialogService())
            {
                MessageBox = new MessageBoxes(yes ? MessageBoxResult.Yes : MessageBoxResult.No, OnUserQuestion),
            };
            ConnectionManager.Instance.RegisterConnectedDevice(device);
            try
            {
                await RunAsync(shell.RebootDeviceCommand, device);
                Assert.Equal(!yes, ConnectionManager.Instance.ConnectedDevices.Contains(device));
            }
            finally
            {
                ConnectionManager.Instance.UnregisterConnectedDevice(device);
            }
        };
    }

    /// <summary>A device whose preview the user started, and that gets no frame now.</summary>
    private async Task<SerialStreamingDevice> OwnPreviewAsync()
    {
        await StartWhenTheCardIsOffAsync(_core.StartStreaming);
        await StartIsOnTheWireAsync(_transport);
        return new SerialStreamingDevice("COM-TEST-IN-USE", _core) { IsStreaming = true };
    }

    /// <summary>A preview at 100 Hz of AI0 whose frames the app counts.</summary>
    private async Task<UsbDevice> PreviewWithFramesAsync(
        CoreDecodingHarness.FrameFeedingCoreDevice core, ScriptedReplyTransport link)
    {
        // The board is free until this start.
        var streams = _streams;
        _streams = 0;
        core.Connect();
        // Before this, Core drops each frame that comes on the link.
        await core.InitializeAsync();
        var device = new UsbDevice(core) { DeviceSerialNo = "" };
        device.StreamingFrequency = 100;
        device.AddChannel(device.DataChannels.Single());
        await StartWhenTheCardIsOffAsync(device.InitializeStreaming);
        await StartIsOnTheWireAsync(link);
        _streams = streams;
        return device;
    }

    /// <summary>
    /// Sends the frames of a stream at 100 Hz on the link. The value of each is its number.
    /// </summary>
    /// <returns>The number of the last frame.</returns>
    private static Task<int> SendFramesAsync(ScriptedReplyTransport link, CancellationToken end, Task? pause = null) => Task.Run(async () =>
    {
        for (var i = 1; ; i++)
        {
            if (Streams(link))
            {
                using var bytes = new MemoryStream();
                Frame((uint)i).WriteDelimitedTo(bytes);
                link.Answer(bytes.ToArray());
            }

            if (end.IsCancellationRequested) { return i; }
            if (i == PauseAfter && pause is not null) { await pause; }
            await Task.Delay(10);
        }
    });

    /// <summary>False when the last start of the app has been stopped.</summary>
    private static bool Streams(ScriptedReplyTransport link)
    {
        var commands = link.Commands.ToList();
        return commands.FindLastIndex(c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
            >= commands.LastIndexOf(StopStream);
    }

    private static DaqifiOutMessage Frame(uint index) => CoreDecodingHarness.FloatFrame(
        CoreDecodingHarness.FirstCounter + index * (CoreDecodingHarness.TicksPerSecond / 100), index);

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

    /// <summary>These commands without the <c>*IDN?</c> that Core puts around its questions.</summary>
    private static List<string> WithoutIdentity(IEnumerable<string> commands) => commands.Where(command => command != "*IDN?").ToList();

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
            return (left, messages.Shown, WithoutIdentity(_transport.Commands.Skip(before)));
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

    /// <summary>The app's USB device, wired to Core as a connect does it.</summary>
    private sealed class UsbDevice : SerialStreamingDevice
    {
        internal UsbDevice(Daqifi.Core.Device.DaqifiStreamingDevice core)
            : base("COM-TEST-IN-USE", core)
        {
            SubscribeCoreDeviceEvents(core);
            InitializeProtocolHandler();
            SyncFromCoreDevice(core);
        }
    }

    private sealed class MessageBoxes(MessageBoxResult answer, Func<Task>? beforeTheAnswer = null) : IMessageBoxService
    {
        internal List<string> Shown { get; } = [];

        public async Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add(messageBoxText);
            if (beforeTheAnswer is not null) { await beforeTheAnswer(); }
            return answer;
        }
    }

    /// <summary>Says yes to the usual question before an update, and answers the ones after it.</summary>
    private sealed class AskedHost(bool yes, Func<Task> beforeTheAnswer) : FakeFirmwareUpdateHost
    {
        private bool _started;

        internal List<string> Questions { get; } = [];

        public override async Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken)
        {
            if (!_started)
            {
                _started = true;
                return true;
            }

            Questions.Add(message);
            await beforeTheAnswer();
            return yes;
        }
    }
}
