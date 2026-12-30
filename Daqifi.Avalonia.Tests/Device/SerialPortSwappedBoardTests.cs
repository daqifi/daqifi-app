using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A connect over USB takes only the board that the search found on the port (#1190). If another board is
/// there by then, for example after the cable was moved, it keeps its stream and its settings.
/// </summary>
public sealed class SerialPortSwappedBoardTests
{
    private const string Port = "COM-TEST-SWAPPED";

    [Fact]
    public async Task Another_board_on_the_port_is_only_asked_which_one_it_is()
    {
        using var board = Board(serial: 456);
        var device = Found("123", board);

        Assert.False(await Task.Run(device.Connect));

        Assert.IsType<DeviceIdentityMismatchException>(device.LastConnectError);
        Assert.All(board.Commands, command => Assert.EndsWith("?", command));
        Assert.StartsWith(
            "A different device is on this port now.",
            ConnectionDialogViewModel.DescribeSerialConnectFailure(device.LastConnectError, "guess", []));
    }

    /// <summary>A port that the user typed has no serial number, and a board can send none (0).</summary>
    [Theory]
    [InlineData("123")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData(null)]
    public async Task The_board_that_was_found_connects(string? found)
    {
        using var board = Board(serial: 123);
        var device = Found(found, board);

        Assert.True(await Task.Run(device.Connect), device.LastConnectError?.ToString());

        device.Disconnect();
    }

    private static SerialStreamingDevice Found(string? serial, ScriptedReplyTransport board) =>
        new(Port, "Nq1", serial, "3.10.0") { CreateTransport = _ => board, FindOtherPortHolders = _ => [] };

    private static ScriptedReplyTransport Board(ulong serial) => ScriptedReplyTransport.Board(new DaqifiOutMessage
    {
        DevicePn = "Nq1", DeviceSn = serial, DeviceFwRev = "3.4.0", AnalogInPortNum = 8, AnalogInRes = 4095, DigitalPortNum = 2,
    });
}
