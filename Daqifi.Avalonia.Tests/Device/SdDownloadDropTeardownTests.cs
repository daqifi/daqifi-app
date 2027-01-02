using System.Collections.Concurrent;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.UsbDevice;
using Daqifi.Desktop.Loggers;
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
///
/// <para>
/// Each test here waits 2 s to 9 s for Core. xUnit runs the tests of one class one after the other,
/// and as one class these held up the full run of the suite for 45 s. So each subject has its own
/// class, and those run at the same time. No test shares a link with another.
/// </para>
/// </summary>
public static class SdDownloadDropTeardownTests
{
    private const string FileName = "log_20261206_120000.bin";

    /// <summary>
    /// How long a step may take. The limit only stops a hang: no test here judges a time, because
    /// on a loaded CI runner a step that is ready at once can wait more than 1 s for a thread
    /// (#1294). Each test instead holds something (the read, or the closing link) until it ends,
    /// so code that waits for that thing never finishes its step. It is shorter than the 20 s after
    /// which Core gives up on a silent card, so that cannot pass for the cancel.
    /// </summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    public sealed class Teardown
    {
        [Fact]
        public async Task The_drop_teardown_does_not_wait_for_a_cancelled_SD_download()
        {
            var (device, transport) = ConnectedBoard();
            var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                using var cancel = new CancellationTokenSource();
                device.ConnectionLost += (_, _) => cancel.Cancel();
                transport.OnDisconnectAsync = () => letGo.Task;
                var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
                await UntilTheDownloadWaitsInItsRead(transport, download);

                // The unplug: the link reports itself gone. Core reports the device lost, and the
                // ConnectionLost handler cancels the download, as the importer does.
                transport.Disconnect();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));

                // What ConnectionManager's drop teardown calls on the UI thread. The read is still
                // parked and the link cannot finish closing, so a teardown that waits never returns.
                await TheTeardownEnds(device);

                Assert.False(transport.AsyncRead!.IsCompleted, "The parked read ended before the teardown did.");
                Assert.False(device.IsConnected);
            }
            finally
            {
                // Ends the parked read, so the release that runs on the pool can finish.
                letGo.TrySetResult();
                transport.Dispose();
            }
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

                await TheTeardownEnds(device);

                Assert.False(device.IsConnected);
            }
            finally
            {
                letGo.TrySetResult();
                transport.Dispose();
            }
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

        /// <summary>
        /// #1252: the SD pane's Cancel relies on this. A cancel while the board is still connected ends
        /// Core's download at once, also while its read is parked on a card that sends nothing: the
        /// download ends and the read is still waiting.
        /// </summary>
        [Fact]
        public async Task A_cancel_ends_the_download_at_once_while_its_read_is_parked()
        {
            // An extension of this run only: all tests share the temporary folder, and other runs too.
            var extension = ".cancelled" + Guid.NewGuid().ToString("N");
            var fileName = "log_20261206_120000" + extension;
            var (device, transport) = ConnectedBoard();
            try
            {
                using var cancel = new CancellationTokenSource();
                var download = Task.Run(() => device.DownloadSdCardFileAsync(fileName, null, cancel.Token));
                await UntilTheDownloadWaitsInItsRead(transport, download, fileName);
                Assert.Single(TempFiles());

                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));

                Assert.False(transport.AsyncRead!.IsCompleted, "The read ended, so the cancel is not proved to end the download.");
                Assert.True(device.IsConnected);
                // It can have up to 4 GB.
                Assert.Empty(TempFiles());

                string[] TempFiles() => Directory.GetFiles(Path.GetTempPath(), SdCardTempFiles.LogPrefix + "*" + extension);
            }
            finally
            {
                transport.Dispose();
            }
        }
    }

    public sealed class NextConnect
    {
        /// <summary>
        /// The release that went to the pool still owns the old link, so a new connect of the same
        /// link waits for it and never races the port while it closes: from the same wrapper, and
        /// from a new wrapper, which is what a reconnect builds.
        /// </summary>
        /// <remarks>
        /// The test holds the closing link. The parked read does not hold the release: Core does not wait
        /// for a cancelled download, and it closes the link after about 1 s.
        /// </remarks>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_new_connect_waits_for_the_release_that_runs_on_the_pool(bool newWrapper)
        {
            var (device, transport) = ConnectedBoard();
            var reconnecting = newWrapper ? new UsbStreamingDevice(transport, "DAQiFi") : device;
            var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await DropDuringADownload(device, transport, letGo);
                var release = device.PendingRelease;

                var commandsBefore = transport.Commands.Count;
                var opens = new ConcurrentQueue<string>();
                transport.StatusChanged += (_, e) =>
                {
                    if (e.IsConnected) { opens.Enqueue(letGo.Task.IsCompleted ? "after the release" : "during the release"); }
                };
                var reconnect = Task.Run(reconnecting.Connect);

                // Gives a connect that does not wait the time to show it. A longer time changes nothing
                // for a connect that waits.
                await Task.Delay(TimeSpan.FromMilliseconds(500));

                // Nothing of the new session reached the link: no connect, no command.
                Assert.False(release.IsCompleted, "The release did not wait for the link, so this proves nothing.");
                Assert.False(reconnect.IsCompleted, "The connect did not wait for the release of the old link.");
                Assert.False(transport.IsConnected);
                Assert.Equal(commandsBefore, transport.Commands.Count);

                // The release ends, and the connect then opens the link. Its result does not matter here:
                // the release disposed the scripted link.
                letGo.SetResult();
                await reconnect.WaitAsync(TimeSpan.FromSeconds(60));
                Assert.Equal(["after the release"], opens);
            }
            finally
            {
                letGo.TrySetResult();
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
    }

    public sealed class OtherLink
    {
        /// <summary>
        /// A release on one link does not hold up a connect of another link.
        /// </summary>
        [Fact]
        public async Task A_release_on_one_link_does_not_hold_up_another_link()
        {
            var (device, transport) = ConnectedBoard();
            var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ScriptedReplyTransport? other = null;
            try
            {
                await DropDuringADownload(device, transport, letGo);

                // The first link still closes; the second board connects all the same.
                var (otherDevice, otherTransport) = ConnectedBoard();
                other = otherTransport;
                Assert.True(otherDevice.IsConnected);
                Assert.False(device.PendingRelease.IsCompleted, "The first release ended before the second board connected.");
                otherDevice.Disconnect();
            }
            finally
            {
                letGo.TrySetResult();
                transport.Dispose();
                other?.Dispose();
            }
        }
    }

    private static (UsbStreamingDevice Device, ScriptedReplyTransport Transport) ConnectedBoard()
    {
        var board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            // Below 3.5.0, so Core does not ask at each connect for a capability document that this
            // board does not answer, and does not wait 3 s for it.
            DeviceFwRev = "3.4.0",
            DeviceSn = 1001,
            TimestampFreq = 42_000_000,
            AnalogInPortNum = 1,
        });

        // The board also says who it is, and that SD logging is off: a connect asks, and waits 2 s longer
        // for a board that says nothing. And it confirms its echo is off, which a download checks before
        // it asks for the file. It never answers the request for the file, so the download waits in its
        // read.
        var transport = new ScriptedReplyTransport(command => command switch
        {
            "*IDN?" => Encoding.ASCII.GetBytes("DAQiFi,Nq1,3E9,01-02\r\n"),
            "SYSTem:STORage:SD:ENAble?" => Encoding.ASCII.GetBytes("0\r\n"),
            "SYSTem:ECHO?" => Encoding.ASCII.GetBytes("-1\r\n"),
            _ => board.ReplyFor(command),
        })
        {
            IsUsbConnection = true,
        };

        var device = new UsbStreamingDevice(transport, "DAQiFi");
        Assert.True(device.Connect(), device.LastConnectError?.ToString());
        return (device, transport);
    }

    /// <summary>
    /// An unplug during a download, and the teardown that follows it. Returns when the release on the
    /// pool closes the link, which it cannot finish until the test completes <paramref name="letGo"/>.
    /// </summary>
    private static async Task DropDuringADownload(
        UsbStreamingDevice device, ScriptedReplyTransport transport, TaskCompletionSource letGo)
    {
        using var cancel = new CancellationTokenSource();
        device.ConnectionLost += (_, _) => cancel.Cancel();

        // Only the close of the release waits. A new connect closes the link too before it opens it,
        // and a connect that does not wait for the release must not wait here in its place.
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnDisconnectAsync = () => closing.TrySetResult() ? letGo.Task : Task.CompletedTask;
        var download = Task.Run(() => device.DownloadSdCardFileAsync(FileName, null, cancel.Token));
        await UntilTheDownloadWaitsInItsRead(transport, download);
        transport.Disconnect();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(StepTimeout));
        device.Disconnect();
        await closing.Task.WaitAsync(StepTimeout);
    }

    /// <summary>
    /// Runs the teardown on a worker, so one that waits for the held link fails here instead of
    /// hanging the test.
    /// </summary>
    private static async Task TheTeardownEnds(UsbStreamingDevice device)
    {
        var teardown = Task.Run(device.Disconnect);
        Assert.True(
            await Task.WhenAny(teardown, Task.Delay(StepTimeout)) == teardown,
            "The teardown waited for the old link.");
        await teardown;
    }

    private static async Task UntilTheDownloadWaitsInItsRead(
        ScriptedReplyTransport transport, Task download, string fileName = FileName)
    {
        var get = ScpiMessageProducer.GetSdFile(fileName).Data.Trim();
        await Eventually.True(() =>
        {
            Assert.False(download.IsCompleted, $"The download ended before it waited for the file: {download.Exception}");
            return transport.Commands.Contains(get) && transport.AsyncRead is not null;
        }, "The download never waited for the file.");
    }
}
