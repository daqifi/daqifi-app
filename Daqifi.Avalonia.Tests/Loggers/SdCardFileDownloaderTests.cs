using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The rules of one SD card download that <see cref="SdCardImportConnectionLostTests"/> does not
/// cover: what a stall reports, and which refusals are tried again after a cancel (#1252).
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
        var device = Nyquist();
        device.OnDownload = async (name, ct) =>
        {
            for (var chunk = 1; chunk <= 12; chunk++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
                Receive(device, name, chunk * 100);
            }

            return Result(name);
        };

        await DownloadAsync(device, stallTimeout: TimeSpan.FromSeconds(2));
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

        var cancelled = await Assert.ThrowsAsync<SdCardDownloadCancelledException>(
            () => DownloadAsync(device, ct: userCancel.Token));

        Assert.IsType<TimeoutException>(cancelled.InnerException);
    }

    #endregion

    #region After a cancel (daqifi-core#1215)

    /// <summary>A download that ended normally proves that the cancelled one is gone.</summary>
    [Fact]
    public async Task After_a_good_download_a_busy_card_fails_at_once_again()
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);
        device.OnDownload = (name, _) => Task.FromResult(Result(name));
        await DownloadAsync(device);

        Assert.Equal(1, await TriesUntilFailureAsync<SdCardBusyException>(device, Busy));
    }

    /// <summary>A cancel on one device says nothing about another one.</summary>
    [Fact]
    public async Task A_cancel_on_one_device_does_not_make_another_wait()
    {
        await CancelADownloadOnAsync(Nyquist());

        Assert.Equal(1, await TriesUntilFailureAsync<SdCardBusyException>(Nyquist(), Busy));
    }

    /// <summary>
    /// Only the echo-off step with no SCPI error is the rest of the cancelled file. An error code is
    /// an answer of the board, and another command did not read the file.
    /// </summary>
    [Theory]
    [InlineData("SYSTem:ECHO -1", -200)]
    [InlineData("SYSTem:STORage:SD:ENAble 1", null)]
    public async Task Another_command_failure_after_a_cancel_fails_at_once(string command, int? errorCode)
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);

        var tries = await TriesUntilFailureAsync<DeviceCommandFailedException>(device, () => errorCode is { } code
            ? new DeviceCommandFailedException(command, code, "file bytes")
            : new DeviceCommandFailedException(command, "file bytes"));

        Assert.Equal(1, tries);
    }

    /// <summary>The user can cancel the wait too.</summary>
    [Fact]
    public async Task A_cancel_stops_the_tries()
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);
        using var userCancel = new CancellationTokenSource();
        var tries = 0;
        device.OnDownload = (_, _) =>
        {
            if (++tries == 2) { userCancel.Cancel(); }
            throw Busy();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadAsync(device, ct: userCancel.Token));

        Assert.Equal(2, tries);
    }

    #endregion

    #region Helpers

    /// <summary>Each call makes its own importer, as each import in the app does.</summary>
    private static async Task DownloadAsync(
        RecordingStreamingDevice device, TimeSpan? stallTimeout = null, CancellationToken ct = default)
    {
        var importer = new SdCardSessionImporter(null!, stallTimeout ?? LongStallTimeout, new RecordingAppLogger());
        try
        {
            await importer.ImportFromDeviceAsync(device, FileName, ct: ct).WaitAsync(HangGuard, CancellationToken.None);
        }
        catch (InvalidOperationException ex) when (ex.Message.EndsWith("reported success without producing a local file."))
        {
            // The download ended. Its result here names no file, so the import goes no further.
        }
    }

    private static SdCardBusyException Busy() => new("A previous SD card download is still in flight.");

    private static async Task<int> TriesUntilFailureAsync<TException>(RecordingStreamingDevice device, Func<Exception> failure)
        where TException : Exception
    {
        var tries = 0;
        device.OnDownload = (_, _) =>
        {
            tries++;
            throw failure();
        };
        await Assert.ThrowsAsync<TException>(() => DownloadAsync(device));
        return tries;
    }

    private static async Task CancelADownloadOnAsync(RecordingStreamingDevice device)
    {
        using var userCancel = new CancellationTokenSource();
        device.OnDownload = async (_, ct) =>
        {
            await userCancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        await Assert.ThrowsAsync<SdCardDownloadCancelledException>(() => DownloadAsync(device, ct: userCancel.Token));
    }

    private static void Receive(RecordingStreamingDevice device, string name, long bytes) =>
        device.DownloadProgress!.Report(new SdCardTransferProgress { FileName = name, BytesReceived = bytes });

    private static SdCardDownloadResult Result(string name) =>
        new() { FileName = name, SizeInBytes = 0, Duration = TimeSpan.Zero, FilePath = null };

    private static RecordingStreamingDevice Nyquist() => new("SN-890")
    {
        SdCardConfiguration = new SdCardDeviceConfiguration
        {
            AnalogPortCount = 1,
            DigitalPortCount = 0,
            TimestampFrequencyHz = 42_000_000,
            DeviceSerialNumber = "SN-890",
            DevicePartNumber = "Nq1",
            FirmwareVersion = "3.9.1",
            CalibrationValues = [(1.0, 0.0)],
            FullScaleCount = 4096,
            PortRange = [10.0],
            InternalScaleM = [1.0],
        },
    };

    #endregion
}
