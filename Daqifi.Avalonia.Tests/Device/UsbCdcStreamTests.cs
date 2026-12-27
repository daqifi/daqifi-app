using Daqifi.Avalonia.Android.Usb;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Device.UsbDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The Android head's USB stream. Android gives the same negative result for a read with no data and
/// for a board that is gone, and the stream reported both as "no data": after an unplug the phone
/// stayed "Connected" for as long as the user did not tap Disconnect.
/// </summary>
public sealed class UsbCdcStreamTests
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task An_unplugged_idle_board_is_a_lost_connection()
    {
        var (device, transport) = ConnectedBoard();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.ConnectionLost += (_, _) => lost.TrySetResult();

        transport.Unplug();

        Assert.True(
            await Task.WhenAny(lost.Task, Task.Delay(StepTimeout)) == lost.Task,
            $"The device reported no lost connection. IsConnected: {device.IsConnected}.");
        Assert.False(device.IsConnected);
        device.Disconnect();
    }

    /// <summary>A board that is idle gives the same read results as one that is gone.</summary>
    [Fact]
    public async Task A_silent_board_that_is_attached_stays_connected()
    {
        var (device, transport) = ConnectedBoard();
        var before = transport.SilentReads;

        await Eventually.True(() => transport.SilentReads >= before + 5);

        Assert.True(device.IsConnected);
        device.Disconnect();
    }

    [Fact]
    public void A_read_and_a_write_on_a_board_that_is_gone_fail_and_report_it_one_time()
    {
        var reports = new List<Exception>();
        var stream = new UsbCdcStream((_, _, _, _) => -1, (_, _, _, _) => -1, () => false, reports.Add);

        Assert.Throws<IOException>(() => stream.Write([1], 0, 1));
        Assert.Throws<IOException>(() => stream.Read(new byte[8], 0, 8));

        Assert.Single(reports);
        Assert.False(stream.CanRead, "Core's reader goes on until the stream says that it cannot be read.");
    }

    /// <summary>A board that is busy does not take the bytes in time. That is not a lost link.</summary>
    [Fact]
    public void A_write_that_fails_while_the_board_is_attached_does_not_report_a_lost_link()
    {
        var reports = new List<Exception>();
        var stream = new UsbCdcStream((_, _, _, _) => -1, (_, _, _, _) => -1, () => true, reports.Add);

        Assert.Throws<IOException>(() => stream.Write([1], 0, 1));

        Assert.Empty(reports);
        Assert.True(stream.CanRead);
    }

    private static (UsbStreamingDevice Device, UsbCdcTransport Transport) ConnectedBoard()
    {
        var transport = new UsbCdcTransport(ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            // Below 3.5.0, so Core does not ask for a capability document this board does not answer.
            DeviceFwRev = "3.4.0",
            DeviceSn = 1001,
            AnalogInPortNum = 1,
        }));

        var device = new UsbStreamingDevice(transport, "DAQiFi");
        Assert.True(device.Connect(), device.LastConnectError?.ToString());
        return (device, transport);
    }
}
