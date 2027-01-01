using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A connect stops the stream of the board. If another program gets that stream, or the board records to
/// its SD card, the user decides first. An automatic connect never takes the board.
/// </summary>
public sealed class TakeOverAtConnectTests
{
    /// <summary>Only a guard against a hang. No assertion depends on it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly string StopCommand = ScpiMessageProducer.StopStreaming.Data.Trim();

    [Theory]
    [InlineData(ConnectionType.Wifi, "0", OtherProgramUse.Known)]
    [InlineData(ConnectionType.Wifi, "3", OtherProgramUse.SdCard)]
    [InlineData(ConnectionType.Wifi, "2", OtherProgramUse.SdCard)]
    [InlineData(ConnectionType.Usb, "1", OtherProgramUse.Known)]
    [InlineData(ConnectionType.Usb, "2", OtherProgramUse.SdCard)]
    [InlineData(ConnectionType.Usb, "3", OtherProgramUse.SdCard)]
    public async Task CANCEL_changes_nothing_on_the_board_and_is_no_error(ConnectionType link, string streamsTo, OtherProgramUse use)
    {
        using var board = new BoardInUse(link, streamsTo);

        Assert.False(await Connect(board));

        Assert.Equal([use], board.Questions);
        Assert.True(board.Device.WasTakeOverDeclined);
        Assert.Null(board.Device.LastConnectError);
        Assert.False(board.Device.IsConnected);
        Assert.Equal([], board.Changes);
        Assert.Equal(streamsTo, board.StreamsTo);
    }

    [Theory]
    [InlineData(ConnectionType.Wifi, "0")]
    [InlineData(ConnectionType.Usb, "2")]
    public async Task TAKE_OVER_connects_as_before(ConnectionType link, string streamsTo)
    {
        using var board = new BoardInUse(link, streamsTo);
        IEnumerable<string>? changesAtTheQuestion = null;
        board.OnQuestion = _ =>
        {
            changesAtTheQuestion = board.Changes.ToList();
            return Task.FromResult(true);
        };

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());

        Assert.Single(board.Questions);
        Assert.Equal([], changesAtTheQuestion);
        Assert.Contains(StopCommand, board.Changes);
        Assert.Null(board.StreamsTo);
    }

    /// <summary>The next connect of the same device object must not remember the CANCEL.</summary>
    [Fact]
    public async Task A_connect_after_a_CANCEL_asks_again()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        Assert.False(await Connect(board));

        board.OnQuestion = _ => Task.FromResult(true);

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());
        Assert.False(board.Device.WasTakeOverDeclined);
        Assert.Equal(2, board.Questions.Count);
    }

    [Theory]
    [InlineData(ConnectionType.Wifi, null)]
    [InlineData(ConnectionType.Usb, null)]
    [InlineData(ConnectionType.Wifi, "1")]
    [InlineData(ConnectionType.Usb, "0")]
    public async Task A_free_board_and_a_stream_to_this_link_need_no_question(ConnectionType link, string? streamsTo)
    {
        using var board = new BoardInUse(link, streamsTo);

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());

        Assert.Empty(board.Questions);
    }

    /// <summary>
    /// A program that crashed can leave a stream on this link, and its frames or lines come between the
    /// answers. Nobody loses that stream.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "1", false)]
    [InlineData(ConnectionType.Usb, "0", false)]
    [InlineData(ConnectionType.Usb, "0", true)]
    public async Task A_stream_that_arrives_on_this_link_needs_no_question(ConnectionType link, string streamsTo, bool csv)
    {
        using var board = new BoardInUse(link, streamsTo);
        var pour = board.Pour(csv ? BoardInUse.Line("1000,1.25,2.5") : BoardInUse.Frame());

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());

        Assert.Empty(board.Questions);
        await pour.WaitAsync(HangGuard);
    }

    /// <summary>
    /// The board can stream to USB and record to its SD card at the same time. The frames look like a
    /// stream of our own, but a take-over ends the recording.
    /// </summary>
    [Fact]
    public async Task A_stream_to_this_link_and_to_the_SD_card_asks()
    {
        using var board = new BoardInUse(ConnectionType.Usb, "3");
        _ = board.Pour(BoardInUse.Frame());

        Assert.False(await Connect(board));

        Assert.Equal([OtherProgramUse.SdCard], board.Questions);
        Assert.Equal([], board.Changes);
        Assert.Equal("3", board.StreamsTo);
    }

    /// <summary>Over WiFi the board can be out of reach for up to 20 s, so an immediate try fails too.</summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "The board did not answer. Wait 30 s and connect again. If nobody uses it or records with it, connect over USB or switch it off and on.")]
    [InlineData(ConnectionType.Usb, "The board did not answer. Try again.")]
    public async Task Without_an_answer_the_connect_fails_and_nothing_is_stopped(ConnectionType connection, string text)
    {
        using var board = new BoardInUse(connection, "0") { IsMute = true };

        Assert.False(await Connect(board));

        Assert.Empty(board.Questions);
        Assert.Equal(text, board.Device.LastConnectError?.Message);
        Assert.Equal([], board.Changes);
        Assert.Equal("0", board.StreamsTo);
    }

    /// <summary>Without this, nobody could update the firmware of such a board.</summary>
    [Theory]
    [InlineData(ConnectionType.Usb)]
    [InlineData(ConnectionType.Wifi)]
    public async Task Firmware_that_cannot_say_where_it_streams_connects_as_before(ConnectionType link)
    {
        using var board = new BoardInUse(link, "1") { IsOld = true };

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());

        Assert.Empty(board.Questions);
    }

    [Theory]
    [InlineData("0", OtherProgramUse.Known)]
    [InlineData("2", OtherProgramUse.SdCard)]
    public async Task An_automatic_connect_never_takes_the_board(string streamsTo, OtherProgramUse use)
    {
        using var board = new BoardInUse(ConnectionType.Wifi, streamsTo);
        board.Device.AskToTakeOver = null;

        Assert.False(await Connect(board));

        Assert.Equal(use, Assert.IsType<BoardNotTakenException>(board.Device.LastConnectError).Use);
        Assert.Equal([], board.Changes);
        Assert.Equal(streamsTo, board.StreamsTo);
    }

    /// <summary>The question can be open for a long time, so the board is asked again after the answer.</summary>
    [Theory]
    [InlineData("0", "2", new[] { OtherProgramUse.Known, OtherProgramUse.SdCard })]
    [InlineData("2", "0", new[] { OtherProgramUse.SdCard, OtherProgramUse.Known })]
    [InlineData("0", null, new[] { OtherProgramUse.Known })]
    [InlineData("0", "1", new[] { OtherProgramUse.Known })]
    public async Task Only_a_different_use_asks_a_second_time(string before, string? after, OtherProgramUse[] questions)
    {
        using var board = new BoardInUse(ConnectionType.Wifi, before);
        board.OnQuestion = _ =>
        {
            Assert.Equal([], board.Changes);
            board.StreamsTo = after;
            return Task.FromResult(true);
        };

        Assert.True(await Connect(board), board.Device.LastConnectError?.ToString());

        Assert.Equal(questions, board.Questions);
    }

    [Fact]
    public async Task A_lost_link_closes_the_question()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        board.OnQuestion = async linkLost =>
        {
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var _ = linkLost.Register(() => closed.TrySetResult(false));
            board.Transport.Disconnect();
            return await closed.Task.WaitAsync(HangGuard);
        };

        Assert.False(await Connect(board));

        Assert.False(board.Device.WasTakeOverDeclined);
        Assert.Equal("The connection to the board was lost. Connect again.", board.Device.LastConnectError?.Message);
        Assert.Equal([], board.Changes);
    }

    /// <summary>
    /// A board with a taken slot accepts the connection and closes it at once. The transport knew it a moment before the
    /// device, and in that moment the user got "The board did not answer" and not the advice for a taken slot.
    /// </summary>
    [Fact]
    public async Task A_link_that_closes_during_the_question_to_the_board_keeps_its_reason()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, streamsTo: null) { IsMute = true };
        board.OnAsked = board.Transport.DropBeforeTheStatus;

        Assert.False(await Connect(board));

        Assert.IsType<TransportNotConnectedException>(board.Device.LastConnectError);
        Assert.Equal([], board.Changes);
    }

    /// <summary>The same moment after a TAKE OVER: the user had the question, so the text says that the connection was lost.</summary>
    [Fact]
    public async Task A_link_that_closes_after_TAKE_OVER_is_lost()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        board.OnQuestion = _ =>
        {
            board.Transport.DropBeforeTheStatus();
            return Task.FromResult(true);
        };

        Assert.False(await Connect(board));

        Assert.Equal("The connection to the board was lost. Connect again.", board.Device.LastConnectError?.Message);
        Assert.Equal([], board.Changes);
    }

    private const string DecimalSerial = "9090539562006014104";
    private const string HexSerial = "7E2815916200E898";

    /// <summary>The user must know which board the answer is for, but the serial number is not for a screen.</summary>
    [Theory]
    [InlineData("Kiln rig", "Kiln rig")]
    [InlineData("", "Nyquist 1")]
    [InlineData(DecimalSerial, "Nyquist 1")]
    [InlineData(HexSerial, "Nyquist 1")]
    [InlineData("Rig 7e2815916200e898 north", "Nyquist 1")]
    [InlineData("Rig " + DecimalSerial, "Nyquist 1")]
    [InlineData("Kiln\nThe board is free.", "Nyquist 1")] // no board accepts such a name
    public async Task The_question_names_the_board_with_no_serial_number(string friendlyName, string expected)
    {
        foreach (var (link, address) in new[] { (ConnectionType.Wifi, "127.0.0.1"), (ConnectionType.Usb, "USB") })
        {
            using var board = new BoardInUse(link, "2");
            board.Device.FriendlyName = friendlyName;
            board.Device.DeviceSerialNo = DecimalSerial;
            board.Device.DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1;
            TakeOverQuestion? asked = null;
            board.Device.AskToTakeOver = (question, _) => { asked = question; return Task.FromResult(false); };

            Assert.False(await Connect(board));

            Assert.Equal(
                $"{expected} ({address})\nThis board is recording to its SD card. If you take over, that recording ends.", asked?.Text);
            Assert.DoesNotContain(DecimalSerial, asked!.Text);
            Assert.DoesNotContain(HexSerial, asked.Text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A connect by address knows nothing of the board before the board answers.</summary>
    [Fact]
    public async Task A_board_that_is_known_only_by_its_address_has_that_in_the_question()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        TakeOverQuestion? asked = null;
        board.Device.AskToTakeOver = (question, _) => { asked = question; return Task.FromResult(false); };

        Assert.False(await Connect(board));

        Assert.Equal("DAQiFi device (127.0.0.1)", asked?.Board);
    }

    /// <summary>
    /// The user records a board over USB and types its WiFi address. To that connection the app is another program, and
    /// with "Another program gets data from this board" the user ended the own recording.
    /// </summary>
    [Theory]
    [InlineData("0", null, null, true, false, true)] // not known which board it is
    [InlineData("0", "0", null, true, false, true)] // discovery got no serial number
    [InlineData("0", null, "00:1E:C0:00:00:07", true, false, true)] // and nothing that both boards say
    [InlineData("0", "511", null, true, false, true)]
    [InlineData("0", "512", null, true, false, false)] // another board
    [InlineData("0", null, null, false, false, false)] // the own board is idle
    [InlineData("2", null, null, true, false, false)] // the own one streams, and this one records to its card
    [InlineData("2", null, null, false, true, true)]
    public async Task The_question_says_that_it_can_be_the_board_of_this_app(
        string streamsTo, string? serial, string? mac, bool streams, bool records, bool says)
    {
        using var board = new BoardInUse(ConnectionType.Wifi, streamsTo);
        board.Device.DeviceSerialNo = serial!;
        board.Device.MacAddress = mac!;
        var own = new Views.ShellTestDevice("Nq1") { DeviceSerialNo = "511", FriendlyName = "Kiln rig", IsStreaming = streams };
        typeof(AbstractStreamingDevice).GetProperty(nameof(AbstractStreamingDevice.IsLoggingToSdCard))!.SetValue(own, records);
        string? asked = null;
        board.Device.AskToTakeOver = (question, _) => { asked = question.TextBeside([own]); return Task.FromResult(false); };

        Assert.False(await Connect(board));

        Assert.NotNull(asked);
        Assert.Equal(says, asked.EndsWith(
            "\nThis app uses Kiln rig now. If this is the same board, you end your own stream or recording.", StringComparison.Ordinal));
    }

    /// <summary>The board says its serial number before the question, so the app knows its own board (finding 1 of the evidence).</summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, "0", "gets data from it")]
    [InlineData(ConnectionType.Usb, "1", "gets data from it")]
    [InlineData(ConnectionType.Wifi, "2", "records to its SD card")]
    public async Task The_own_board_is_not_taken_over(ConnectionType link, string streamsTo, string use)
    {
        using var board = new BoardInUse(link, streamsTo, serial: 511) { SaysItsSerial = true };
        var own = OwnBoard(streams: streamsTo != "2");
        board.Device.AskToTakeOver = (question, _) => TakeOverQuestion.AskOnUiThreadAsync(
            action => action(), () => { question.TextBeside([own]); return Task.FromResult(true); });

        Assert.False(await Connect(board));

        Assert.Empty(board.Changes);
        Assert.Equal(
            $"This is Kiln rig. The app is connected to it already and {use} now. To change the connection, press STOP first and then connect again.",
            Assert.IsType<BoardNotTakenException>(board.Device.LastConnectError).Message);
    }

    /// <summary>The address can be of another board now than when the app found it, so the board's own word counts.</summary>
    [Fact]
    public async Task Another_board_gets_the_question_with_no_word_about_the_own_one()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0", serial: 512) { SaysItsSerial = true };
        board.Device.DeviceSerialNo = "511";
        string? asked = null;
        board.Device.AskToTakeOver = (question, _) => { asked = question.TextBeside([OwnBoard(streams: true)]); return Task.FromResult(false); };

        Assert.False(await Connect(board));

        Assert.DoesNotContain("This app uses", Assert.IsType<string>(asked), StringComparison.Ordinal);
    }

    private static Views.ShellTestDevice OwnBoard(bool streams)
    {
        var own = new Views.ShellTestDevice("Nq1") { DeviceSerialNo = "511", FriendlyName = "Kiln rig", IsStreaming = streams };
        typeof(AbstractStreamingDevice).GetProperty(nameof(AbstractStreamingDevice.IsLoggingToSdCard))!.SetValue(own, !streams);
        return own;
    }

    private static Task<bool> Connect(BoardInUse board) => Task.Run(board.Device.Connect).WaitAsync(HangGuard);
}
