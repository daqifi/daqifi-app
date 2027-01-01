using Daqifi.Desktop.Models;
using Daqifi.Desktop.Loggers;
using System.Collections.Concurrent;
using System.Text;
using Daqifi.Avalonia.Android.Usb;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Desktop.Device.UsbDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The Android head's USB stream. Android gives the same negative result for a read with no data and
/// for a board that is gone, and the stream reported both as "no data": after an unplug the phone
/// stayed "Connected" for as long as the user did not tap Disconnect. It also ended an SD card file
/// after 200 ms of silence, because Core takes an asynchronous read of 0 bytes for the end.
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

    /// <summary>
    /// A board that mounts its card again can take longer than one read timeout to send the first
    /// byte of a file. Core allows 20 s.
    /// </summary>
    [Fact]
    public async Task A_file_that_starts_after_some_silent_reads_is_downloaded()
    {
        const string fileName = "log_20261206_120000.bin";
        var get = ScpiMessageProducer.GetSdFile(fileName).Data.Trim();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (device, transport) = ConnectedBoard(command =>
        {
            if (command == get)
            {
                asked.TrySetResult();
            }

            // A download asks who has the stream, and that the echo is off, before it asks for the file.
            // It asks for the identity first, so that no earlier answer is still on its way.
            return command switch
            {
                "*IDN?" => Encoding.ASCII.GetBytes("DAQiFi,Nq1,7B,01-02\r\n"),
                "SYSTem:ECHO?" => Encoding.ASCII.GetBytes("-1\r\n"),
                _ => null,
            };
        });
        var download = Task.Run(() => device.DownloadSdCardFileAsync(fileName));
        Assert.True(await Task.WhenAny(asked.Task, download).WaitAsync(StepTimeout) == asked.Task, $"No request for the file: {download.Exception}");

        var before = transport.SilentReads;
        await Eventually.True(() => transport.SilentReads >= before + 3 || download.IsCompleted);
        transport.Answer(Encoding.ASCII.GetBytes("the log__END_OF_FILE__"));

        var result = await download.WaitAsync(StepTimeout);
        Assert.Equal("the log", await File.ReadAllTextAsync(result.FilePath!));
        // The name by which a later start finds the file when the app is killed.
        Assert.StartsWith(SdCardTempFiles.LogPrefix, Path.GetFileName(result.FilePath));
        File.Delete(result.FilePath!);
        device.Disconnect();
    }

    /// <summary>A large log takes more than an hour over WiFi, and then the disk was full.</summary>
    [Fact]
    public async Task A_log_that_is_larger_than_the_free_space_is_refused_before_the_download()
    {
        var asked = new ConcurrentQueue<string>();
        var (device, _) = ConnectedBoard(command => { asked.Enqueue(command); return null; });
        device.UpdateSdCardFiles([new SdCardFile { FileName = "log.bin", RelativePath = "P001/log.bin", SizeInBytes = long.MaxValue }]);
        asked.Clear();

        var refused = await Assert.ThrowsAsync<NoSpaceForSdCardLogException>(() => device.DownloadSdCardFileAsync("P001/log.bin"));

        Assert.Equal(long.MaxValue, refused.BytesNeeded);
        Assert.Empty(asked);
        device.Disconnect();
    }

    [Fact]
    public async Task A_cancelled_read_ends_and_leaves_no_read_behind()
    {
        var reads = 0;
        var stream = Stream(() => { Interlocked.Increment(ref reads); return -1; });
        using var cancel = new CancellationTokenSource();
        var read = stream.ReadAsync(new byte[8], 0, 8, cancel.Token);
        await Eventually.True(() => Volatile.Read(ref reads) >= 3);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(StepTimeout));

        // One that went on would take the first bytes of the board's next reply.
        var after = Volatile.Read(ref reads);
        await Task.Delay(100);
        Assert.Equal(after, Volatile.Read(ref reads));
    }

    /// <summary>A disconnect does not cancel Core's download, so the closed stream ends its read.</summary>
    [Fact]
    public async Task A_disconnect_ends_a_read_that_waits()
    {
        var reads = 0;
        var stream = Stream(() => { Interlocked.Increment(ref reads); return -1; });
        var read = stream.ReadAsync(new byte[8], 0, 8, CancellationToken.None);
        await Eventually.True(() => Volatile.Read(ref reads) >= 3);

        stream.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(StepTimeout));
    }

    [Fact]
    public async Task An_unplug_ends_a_read_that_waits()
    {
        var attached = true;
        var stream = Stream(() => -1, () => Volatile.Read(ref attached));
        var read = stream.ReadAsync(new byte[8], 0, 8, CancellationToken.None);

        Volatile.Write(ref attached, false);

        await Assert.ThrowsAsync<IOException>(() => read.WaitAsync(StepTimeout));
    }

    private static UsbCdcStream Stream(Func<int> bulkIn, Func<bool>? isAttached = null) =>
        new((_, _, _, _) => bulkIn(), (_, _, count, _) => count, isAttached ?? (() => true), _ => { });

    /// <param name="answers">What the board also answers, apart from what a connect asks.</param>
    private static (UsbStreamingDevice Device, UsbCdcTransport Transport) ConnectedBoard(Func<string, byte[]?>? answers = null)
    {
        var board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            // Below 3.5.0, so Core does not ask for a capability document this board does not answer.
            DeviceFwRev = "3.4.0",
            DeviceSn = 1001,
            AnalogInPortNum = 1,
        });
        var transport = new UsbCdcTransport(new ScriptedReplyTransport(command => answers?.Invoke(command) ?? board.ReplyFor(command)));

        var device = new UsbStreamingDevice(transport, "DAQiFi");
        Assert.True(device.Connect(), device.LastConnectError?.ToString());
        return (device, transport);
    }
}
