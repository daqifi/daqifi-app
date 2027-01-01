using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Device;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>The question on the phone before a connect takes over a board that is in use.</summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileTakeOverQuestionTests : IDisposable
{
    /// <summary>Only a guard against a hang. No assertion depends on it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly MobileShellViewModel _shell = new() { PostToUiThread = action => action() };
    private readonly IMobileUsbConnector? _connector = MobileUsbConnector.Current;
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MobileTakeOverQuestionTests() =>
        _shell.TakeOverQuestionOverlay.PropertyChanged += (_, _) =>
        {
            if (_shell.TakeOverQuestionOverlay.IsOpen) { _opened.TrySetResult(); }
        };

    public void Dispose()
    {
        _shell.Dispose();
        MobileUsbConnector.Current = _connector;
    }

    [Theory]
    [InlineData("0", "Another program gets data from this board now. If you take over, its stream or recording ends.")]
    [InlineData("2", "This board is recording to its SD card. If you take over, that recording ends.")]
    public async Task CANCEL_is_no_failure(string streamsTo, string text)
    {
        using var board = new BoardInUse(ConnectionType.Wifi, streamsTo);
        var connect = ConnectOverUsb(board);
        await _opened.Task.WaitAsync(HangGuard);
        var question = _shell.TakeOverQuestionOverlay;
        Assert.Equal("This board is in use", question.Title);
        Assert.Equal("DAQiFi device (127.0.0.1)\n" + text, question.Message);
        Assert.Equal("TAKE OVER", question.AffirmativeLabel);
        Assert.False(_shell.ConnectUsbCommand.CanExecute(null), "A second connect can start behind the question.");

        question.NegativeCommand.Execute(null);
        await connect.WaitAsync(HangGuard);

        Assert.Equal("Connection cancelled.", _shell.Status);
        Assert.False(_shell.IsConnected);
        Assert.Equal([], board.Changes);
    }

    /// <summary>
    /// The answer of B is late, and the screen shows A when it comes. The question names B, as it was at
    /// the tap, and a CANCEL sends nothing to B or to A. The change of the tab in that time is in
    /// <c>TakeOverNamesTheBoard.cs</c> of AvaloniaCapture: the tabs are not in the view model.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "0", "Cold room (127.0.0.1)")]
    [InlineData(ConnectionType.Usb, "1", "Cold room (USB)")]
    public async Task The_question_names_the_board_that_connects_and_not_the_one_on_the_screen(
        ConnectionType link, string streamsTo, string name)
    {
        var a = new ShellTestDevice("A") { Connected = true, FriendlyName = "Kiln rig", IpAddress = "192.0.2.10", DeviceSerialNo = "521" };
        IReadOnlyList<string> sentToA = [];
        using var b = new BoardInUse(link, streamsTo, serial: 522);
        b.Device.FriendlyName = "Cold room";
        b.OnAsked = () =>
        {
            b.OnAsked = null;
            b.Device.FriendlyName = "Other name";
            a.AdoptInto(_shell);
            sentToA = a.Sent;
        };

        var connect = ConnectOverUsb(b);
        await _opened.Task.WaitAsync(HangGuard);

        Assert.Equal("Kiln rig", _shell.ConnectedDeviceName);
        Assert.Equal(
            name + "\nAnother program gets data from this board now. If you take over, its stream or recording ends.",
            _shell.TakeOverQuestionOverlay.Message);

        _shell.TakeOverQuestionOverlay.NegativeCommand.Execute(null);
        await connect.WaitAsync(HangGuard);

        Assert.Equal([], b.Changes);
        Assert.Equal(sentToA, a.Sent);
        Assert.True(_shell.IsConnected);
        Assert.Equal(0, a.DisconnectCalls);
    }

    /// <summary>The phone records a board over WiFi, and the user plugs in the cable of the same one.</summary>
    [Fact]
    public async Task The_question_says_that_it_can_be_the_board_that_this_app_records()
    {
        var own = new ShellTestDevice("A") { Connected = true, FriendlyName = "Kiln rig", IpAddress = "192.0.2.10", DeviceSerialNo = "521" };
        own.AdoptInto(_shell);
        own.IsStreaming = true;
        _shell.IsAddingDevice = true;
        using var board = new BoardInUse(ConnectionType.Usb, "1", serial: 521);
        var connect = ConnectOverUsb(board);
        await _opened.Task.WaitAsync(HangGuard);

        Assert.EndsWith(
            "\nThis app uses Kiln rig now. If this is the same board, you end your own stream or recording.",
            _shell.TakeOverQuestionOverlay.Message, StringComparison.Ordinal);

        _shell.TakeOverQuestionOverlay.NegativeCommand.Execute(null);
        await connect.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task TAKE_OVER_lets_the_connect_go_on()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        var connect = ConnectOverUsb(board);
        await _opened.Task.WaitAsync(HangGuard);

        _shell.TakeOverQuestionOverlay.AffirmativeCommand.Execute(null);
        await connect.WaitAsync(HangGuard);

        Assert.Null(board.Device.LastConnectError);
        Assert.Null(board.StreamsTo);
    }

    [Fact]
    public async Task A_lost_link_closes_the_question_and_says_so()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        var connect = ConnectOverUsb(board);
        await _opened.Task.WaitAsync(HangGuard);

        board.Transport.Disconnect();
        await connect.WaitAsync(HangGuard);

        Assert.False(_shell.TakeOverQuestionOverlay.IsOpen);
        Assert.Contains("The connection to the board was lost. Connect again.", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>The view is gone, so nobody can answer. The connect must not wait forever.</summary>
    [Fact]
    public async Task A_closed_shell_answers_CANCEL()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        var connect = ConnectOverUsb(board);
        await _opened.Task.WaitAsync(HangGuard);

        _shell.Dispose();
        await connect.WaitAsync(HangGuard);

        Assert.True(board.Device.WasTakeOverDeclined);
        Assert.Equal([], board.Changes);
    }

    /// <summary>The WiFi connect of the phone sets the same question, and shows the text of a mute board.</summary>
    [Fact]
    public async Task A_board_over_WiFi_that_does_not_say_who_uses_it_gives_the_short_text()
    {
        using var board = new SilentLoopbackBoard(saysItIsFree: false);
        _shell.ManualIp = "127.0.0.1";
        _shell.ManualPort = board.Port.ToString();

        await _shell.ManualConnectCommand.ExecuteAsync(null).WaitAsync(HangGuard);

        Assert.Equal(
            $"Could not connect to 127.0.0.1:{board.Port}. The board did not answer. Wait 30 s and connect again. If nobody uses it or records with it, connect over USB or switch it off and on.", _shell.Status);
    }

    /// <summary>The connect by USB of the phone, with the scripted board in the place of the Android connector.</summary>
    private Task ConnectOverUsb(BoardInUse board)
    {
        MobileUsbConnector.Current = new Connector(board);
        return _shell.ConnectUsbCommand.ExecuteAsync(null);
    }

    /// <summary>Does what <c>UsbDeviceConnector</c> of the Android head does with the result.</summary>
    private sealed class Connector(BoardInUse board) : IMobileUsbConnector
    {
        public bool IsDeviceAttached => true;

        public async Task<UsbConnectResult> ConnectAsync(Func<TakeOverQuestion, CancellationToken, Task<bool>> askToTakeOver)
        {
            board.Device.AskToTakeOver = askToTakeOver;
            return await Task.Run(board.Device.Connect)
                ? new UsbConnectResult(null, "connected")
                : board.Device.WasTakeOverDeclined ? UsbConnectResult.Declined : UsbConnectResult.Failed(board.Device.LastConnectError);
        }
    }
}
