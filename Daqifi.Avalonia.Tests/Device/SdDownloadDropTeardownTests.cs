using System.Diagnostics;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.UsbDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #890: the drop teardown froze the UI thread while an SD download ran.
///
/// <para>
/// The import cancels its download when the device reports the connection lost, and Core's
/// download returns at once. But Core leaves the download's worker parked in its read, holding
/// the operation lock, and Core's <c>Disconnect</c> waits for that lock. The drop teardown calls it
/// on the UI thread, so on the bench the app froze for about 2.1 s after a USB unplug during an
/// import (18.5 s before the import cancelled its download).
/// </para>
///
/// <para>
/// These run a real Core device over a scripted USB link whose reads wait, without a timeout and
/// without observing a token, until the link is disposed: the worker stays parked for as long as
/// the test lets it. Against the unfixed device the teardown took 21 s.
/// </para>
/// </summary>
public sealed class SdDownloadDropTeardownTests
{
    private const string FileName = "log_20261206_120000.bin";

    /// <summary>The bar from the issue. The teardown itself must take far less.</summary>
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a setup step may take: the download ending on its cancel, or the device reporting
    /// the link lost. These steps are not what the tests measure, and on a loaded CI runner they
    /// took more than 1 s (a TimeoutException at the cancelled download's wait). The limit only
    /// stops a hang. The teardown itself is still held to <see cref="Promptly"/>.
    /// </summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task The_drop_teardown_does_not_wait_for_a_cancelled_SD_download()
    {
        var (device, transport) = ConnectedBoard();
        try
        {
            using var cancel = new CancellationTokenSource();
            device.ConnectionLost += (_, _) => cancel.Cancel();
            var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
            await UntilTheBoardWasAskedForTheFile(transport, download);

            // The unplug: the link reports itself gone. Core reports the device lost, and the
            // ConnectionLost handler cancels the download, as the importer does.
            transport.Disconnect();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));

            // What ConnectionManager's drop teardown calls on the UI thread.
            var clock = Stopwatch.StartNew();
            device.Disconnect();
            clock.Stop();

            Assert.True(clock.Elapsed < Promptly, $"The teardown blocked for {clock.Elapsed}.");
            Assert.False(device.IsConnected);
        }
        finally
        {
            // Ends the parked read, so the release that runs on the pool can finish.
            transport.Dispose();
        }
    }

    /// <summary>
    /// The release that went to the pool still owns the old link, so a new connect of the same
    /// link waits for it and never races the port while it closes: from the same wrapper, and
    /// from a new wrapper, which is what a reconnect builds.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_connect_waits_for_the_release_that_runs_on_the_pool(bool newWrapper)
    {
        var (device, transport) = ConnectedBoard();
        var reconnecting = newWrapper ? new UsbStreamingDevice(transport, "DAQiFi") : device;
        Task<bool>? reconnect = null;
        try
        {
            using var cancel = new CancellationTokenSource();
            device.ConnectionLost += (_, _) => cancel.Cancel();
            var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
            await UntilTheBoardWasAskedForTheFile(transport, download);
            transport.Disconnect();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));
            device.Disconnect();

            var commandsBefore = transport.Commands.Count;
            var linkBefore = transport.IsConnected;
            reconnect = Task.Run(reconnecting.Connect);
            await Task.Delay(TimeSpan.FromMilliseconds(500));

            // Nothing of the new session reached the link: no connect, no command.
            Assert.False(reconnect.IsCompleted, "The connect did not wait for the release of the old link.");
            Assert.Equal(linkBefore, transport.IsConnected);
            Assert.Equal(commandsBefore, transport.Commands.Count);
        }
        finally
        {
            transport.Dispose();
        }

        // The release ends with the parked read; the connect then goes on. Its result does not
        // matter here: the scripted link is gone.
        await reconnect!.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// A drop with no SD operation running is released off the calling thread too. On the bench
    /// an unplug just after a download finished still froze the UI for 2.09 s: Core was still
    /// busy with the link. Here closing the link blocks until the test lets it go.
    /// </summary>
    [Fact]
    public async Task A_drop_with_no_SD_operation_running_does_not_block_the_teardown_either()
    {
        var (device, transport) = ConnectedBoard();
        var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            device.ConnectionLost += (_, _) => lost.TrySetResult();
            transport.OnDisconnectAsync = () => letGo.Task;

            transport.Disconnect();
            await lost.Task.WaitAsync(StepTimeout);

            // On a worker, so a regression fails here instead of hanging on the held close.
            var teardown = Task.Run(device.Disconnect);
            var ended = await Task.WhenAny(teardown, Task.Delay(Promptly)) == teardown;

            Assert.True(ended, "The teardown waited for the link to close.");
            Assert.False(device.IsConnected);
        }
        finally
        {
            letGo.TrySetResult();
            transport.Dispose();
        }
    }

    /// <summary>
    /// A release on one link does not hold up a connect of another link.
    /// </summary>
    [Fact]
    public async Task A_release_on_one_link_does_not_hold_up_another_link()
    {
        var (device, transport) = ConnectedBoard();
        ScriptedReplyTransport? other = null;
        try
        {
            using var cancel = new CancellationTokenSource();
            device.ConnectionLost += (_, _) => cancel.Cancel();
            var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
            await UntilTheBoardWasAskedForTheFile(transport, download);
            transport.Disconnect();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));
            device.Disconnect();

            // The first link's release is still parked; the second board connects all the same.
            var (otherDevice, otherTransport) = ConnectedBoard();
            other = otherTransport;
            Assert.True(otherDevice.IsConnected);
            otherDevice.Disconnect();
        }
        finally
        {
            transport.Dispose();
            other?.Dispose();
        }
    }

    /// <summary>
    /// #1252: the SD pane's Cancel relies on this. A cancel while the board is still connected ends
    /// Core's download at once, also while its read is parked on a card that sends nothing.
    /// </summary>
    [Fact]
    public async Task A_cancel_ends_the_download_at_once_while_its_read_is_parked()
    {
        var (device, transport) = ConnectedBoard();
        try
        {
            using var cancel = new CancellationTokenSource();
            var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
            await UntilTheBoardWasAskedForTheFile(transport, download);

            var clock = Stopwatch.StartNew();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));
            clock.Stop();

            Assert.True(clock.Elapsed < Promptly, $"The cancelled download took {clock.Elapsed} to end.");
            Assert.True(device.IsConnected);
        }
        finally
        {
            transport.Dispose();
        }
    }

    /// <summary>
    /// On Windows a discovered <c>COM7</c> and a typed <c>com7</c> are one port, so a reconnect
    /// typed in the other case still waits for the release. Device paths elsewhere keep their case.
    /// </summary>
    [Fact]
    public void Windows_port_names_in_either_case_share_one_release_key()
    {
        Assert.Equal(
            SerialStreamingDevice.ReleaseKeyFor("COM7", windows: true),
            SerialStreamingDevice.ReleaseKeyFor("com7", windows: true));
        Assert.NotEqual(
            SerialStreamingDevice.ReleaseKeyFor("/dev/cu.usbmodemAB1", windows: false),
            SerialStreamingDevice.ReleaseKeyFor("/dev/cu.usbmodemab1", windows: false));
        Assert.NotEqual(
            SerialStreamingDevice.ReleaseKeyFor("COM7", windows: true),
            SerialStreamingDevice.ReleaseKeyFor("COM8", windows: true));
    }

    /// <summary>
    /// The control: a teardown with no SD operation in flight releases the link before it
    /// returns, as before, so a reconnect never races a port that is still closing.
    /// </summary>
    [Fact]
    public void A_teardown_with_no_SD_operation_releases_the_link_before_it_returns()
    {
        var (device, transport) = ConnectedBoard();
        try
        {
            device.Disconnect();

            Assert.False(transport.IsConnected);
        }
        finally
        {
            transport.Dispose();
        }
    }

    private static (UsbStreamingDevice Device, ScriptedReplyTransport Transport) ConnectedBoard()
    {
        var board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceFwRev = "3.9.1",
            DeviceSn = 1001,
            TimestampFreq = 42_000_000,
            AnalogInPortNum = 1,
        });

        // The board also confirms its echo is off, which a download checks before it asks for the
        // file. It never answers the request for the file, so the download waits in its read.
        var transport = new ScriptedReplyTransport(command =>
            command == "SYSTem:ECHO?"
                ? Encoding.ASCII.GetBytes("-1\r\n")
                : board.ReplyFor(command))
        {
            IsUsbConnection = true,
        };

        var device = new UsbStreamingDevice(transport, "DAQiFi");
        Assert.True(device.Connect(), device.LastConnectError?.ToString());
        return (device, transport);
    }

    private static async Task UntilTheBoardWasAskedForTheFile(ScriptedReplyTransport transport, Task download)
    {
        var get = ScpiMessageProducer.GetSdFile(FileName).Data.Trim();
        var clock = Stopwatch.StartNew();
        while (!transport.Commands.Contains(get))
        {
            Assert.False(download.IsCompleted, $"The download ended before it asked for the file: {download.Exception}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "The download never asked for the file.");
            await Task.Delay(20);
        }
    }
}
