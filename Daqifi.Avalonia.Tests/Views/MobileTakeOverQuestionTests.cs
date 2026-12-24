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
        Assert.Equal(text, question.Message);
        Assert.Equal("TAKE OVER", question.AffirmativeLabel);
        Assert.False(_shell.ConnectUsbCommand.CanExecute(null), "A second connect can start behind the question.");

        question.NegativeCommand.Execute(null);
        await connect.WaitAsync(HangGuard);

        Assert.Equal("Connection cancelled.", _shell.Status);
        Assert.False(_shell.IsConnected);
        Assert.Equal([], board.Changes);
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
            $"Could not connect to 127.0.0.1:{board.Port}. The board did not answer. Try again.", _shell.Status);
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

        public async Task<UsbConnectResult> ConnectAsync(Func<OtherProgramUse, CancellationToken, Task<bool>> askToTakeOver)
        {
            board.Device.AskToTakeOver = askToTakeOver;
            return await Task.Run(board.Device.Connect)
                ? new UsbConnectResult(null, "connected")
                : board.Device.WasTakeOverDeclined ? UsbConnectResult.Declined : UsbConnectResult.Failed(board.Device.LastConnectError);
        }
    }
}
