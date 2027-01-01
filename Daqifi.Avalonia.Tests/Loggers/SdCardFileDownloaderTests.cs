using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The rules of <see cref="SdCardFileDownloader"/> that <see cref="SdCardImportConnectionLostTests"/>
/// does not cover: what a stall reports, and which refusals are tried again after a cancel (#1252).
/// </summary>
public sealed class SdCardFileDownloaderTests
{
    private const string FileName = "log_20261206_120000.bin";

    /// <summary>Longer than <see cref="HangGuard"/>, so it never ends a download in these tests.</summary>
    private static readonly TimeSpan LongStallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    #region The stall timeout

    /// <summary>It limits the silence, not the transfer: a slow download that goes on is never cut off.</summary>
    [Fact]
    public async Task Each_chunk_starts_the_stall_timeout_again()
    {
        var clock = new ManualClock();
        var device = Nyquist();
        device.OnDownload = (name, ct) =>
        {
            for (var chunk = 1; chunk <= 12; chunk++)
            {
                clock.Advance(TimeSpan.FromSeconds(1.9));
                clock.FireDueTimers();
                ct.ThrowIfCancellationRequested();
                Receive(device, name, chunk * 100);
            }

            return Task.FromResult(Result(name));
        };

        await DownloadAsync(device, stallTimeout: TimeSpan.FromSeconds(2), clock: clock);
    }

    /// <summary>The report of a stall says how much arrived and how long the app waited.</summary>
    [Fact]
    public async Task A_stall_reports_the_bytes_that_arrived_and_the_stall_timeout()
    {
        var device = Nyquist();
        device.OnDownload = async (name, ct) =>
        {
            Receive(device, name, 4096);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        var stallTimeout = TimeSpan.FromMilliseconds(200);

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => DownloadAsync(device, stallTimeout));

        Assert.Equal(FileName, stalled.FileName);
        Assert.Equal(4096, stalled.BytesReceived);
        Assert.Equal(SdCardTransferStallReason.TransferTimeout, stalled.Reason);
        Assert.Equal(stallTimeout, stalled.Timeout);
    }

    /// <summary>A bare timeout of the transport is a transfer that did not complete, with its cause.</summary>
    [Fact]
    public async Task A_transport_timeout_is_a_stall_with_its_cause()
    {
        var device = Nyquist();
        var timeout = new TimeoutException("The read timed out.");
        device.OnDownload = (name, _) =>
        {
            Receive(device, name, 512);
            throw timeout;
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => DownloadAsync(device));

        Assert.Equal(SdCardTransferStallReason.TransferTimeout, stalled.Reason);
        Assert.Equal(512, stalled.BytesReceived);
        Assert.NotEqual(LongStallTimeout, stalled.Timeout); // the time that passed, not the stall timeout
        Assert.Same(timeout, stalled.InnerException);
    }

    /// <summary>A serial read does not see the token, so a cancel can arrive as a timeout of the transport.</summary>
    [Fact]
    public async Task A_transport_timeout_after_the_user_cancelled_is_a_cancel()
    {
        var device = Nyquist();
        using var userCancel = new CancellationTokenSource();
        device.OnDownload = (_, _) =>
        {
            userCancel.Cancel();
            throw new TimeoutException("The read timed out.");
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(
            () => DownloadAsync(device, ct: userCancel.Token));

        Assert.IsType<TimeoutException>(cancelled.InnerException);
    }

    #endregion

    #region Helpers

    /// <summary>Each call makes its own downloader, as each import in the app does.</summary>
    private static Task DownloadAsync(
        RecordingStreamingDevice device, TimeSpan? stallTimeout = null, CancellationToken ct = default,
        TimeProvider? clock = null) =>
        new SdCardFileDownloader(stallTimeout ?? LongStallTimeout) { Clock = clock ?? TimeProvider.System }
            .DownloadAsync(device, FileName, progress: null, ct)
            .WaitAsync(HangGuard, CancellationToken.None);

    private static void Receive(RecordingStreamingDevice device, string name, long bytes) =>
        device.DownloadProgress!.Report(new SdCardTransferProgress { FileName = name, BytesReceived = bytes });

    private static SdCardDownloadResult Result(string name) =>
        new() { FileName = name, SizeInBytes = 0, Duration = TimeSpan.Zero, FilePath = null };

    private static RecordingStreamingDevice Nyquist() => new("SN-890");

    #endregion
}
