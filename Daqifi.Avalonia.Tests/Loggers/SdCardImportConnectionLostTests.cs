using System.Diagnostics;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #890: a USB unplug during an SD card import.
///
/// <para>
/// The app knew in about 1.7 s that the board was gone, but nothing told the download. It showed
/// "Downloading" until the 20 s stall watchdog fired, and the watchdog reported
/// <see cref="SdCardTransferStallReason.TransferTimeout"/>, whose guidance tells the user to
/// power-cycle the device. The cable came out; the device was fine.
/// </para>
///
/// <para>
/// The fake download here does what Core's does with its token: it waits on it. Core races the
/// transfer against the caller's token (<c>RunWithHardDeadlineAsync</c>), so a cancel ends the
/// download at once even when the worker is parked in serial I/O.
/// </para>
/// </summary>
public sealed class SdCardImportConnectionLostTests : IDisposable
{
    private const string FileName = "log_20261206_120000.bin";

    /// <summary>Far longer than any assertion below waits, so only the drop can end the download.</summary>
    private static readonly TimeSpan LongStallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The issue's acceptance bound: the import must end in less than 3 s.</summary>
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan ShortStallTimeout = TimeSpan.FromMilliseconds(200);

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-connection-lost-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public SdCardImportConnectionLostTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    #region The connection drops during the download

    /// <summary>
    /// The defect. A drop during the download ends it at once, as
    /// <see cref="SdCardTransferStallReason.TransportClosed"/>, and saves no session.
    /// </summary>
    [Fact]
    public async Task A_drop_during_the_download_ends_the_import_at_once_as_transport_closed()
    {
        var device = Nyquist();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnDownload = async (_, ct) =>
        {
            downloading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        var import = Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName);
        await downloading.Task.WaitAsync(Promptly);

        var clock = Stopwatch.StartNew();
        device.LoseConnection();
        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => import.WaitAsync(Promptly));
        clock.Stop();

        Assert.Equal(SdCardTransferStallReason.TransportClosed, stalled.Reason);
        Assert.True(clock.Elapsed < Promptly, $"The import took {clock.Elapsed} to end after the drop.");

        using var context = Factory().CreateDbContext();
        Assert.Empty(context.Sessions.AsNoTracking().ToList());
    }

    /// <summary>
    /// The user's DISCONNECT raises no ConnectionLost, only an IsConnected change. It must end the
    /// download at once too, and not leave the import holding its claim until the stall timeout.
    /// </summary>
    [Fact]
    public async Task A_disconnect_by_the_user_during_the_download_ends_the_import_at_once()
    {
        var device = Nyquist();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnDownload = async (_, ct) =>
        {
            downloading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        var import = Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName);
        await downloading.Task.WaitAsync(Promptly);

        device.DisconnectByUser();
        var stopped = await Assert.ThrowsAsync<SdCardImportDisconnectedException>(() => import.WaitAsync(Promptly));

        Assert.Equal(FileName, stopped.FileName);
        Assert.Equal(0, device.PropertyChangedHandlerCount);
        using var context = Factory().CreateDbContext();
        Assert.Empty(context.Sessions.AsNoTracking().ToList());
    }

    /// <summary>
    /// The order the bench showed (#890): the DISCONNECT disposes the Core device, and the download
    /// throws Core's DeviceNotConnectedException before the IsConnected change reaches the
    /// importer. With no ConnectionLost, that is the user's disconnect too.
    /// </summary>
    [Fact]
    public async Task A_disconnect_that_Core_reports_before_IsConnected_changes_is_still_a_disconnect()
    {
        var device = Nyquist();
        device.OnDownload = (_, _) => throw new Daqifi.Core.Device.DeviceNotConnectedException(
            "ExecuteRawCaptureAsync cannot run while the device is disposing or disconnecting.");

        var stopped = await Assert.ThrowsAsync<SdCardImportDisconnectedException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName));

        Assert.IsType<Daqifi.Core.Device.DeviceNotConnectedException>(stopped.InnerException);
    }

    /// <summary>
    /// The same exception after a drop is the drop: ConnectionLost came first.
    /// </summary>
    [Fact]
    public async Task The_same_exception_after_a_drop_is_reported_as_transport_closed()
    {
        var device = Nyquist();
        device.OnDownload = (_, _) =>
        {
            device.LoseConnection();
            throw new Daqifi.Core.Device.DeviceNotConnectedException();
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName));

        Assert.Equal(SdCardTransferStallReason.TransportClosed, stalled.Reason);
    }

    /// <summary>
    /// The user chose to disconnect, so the message says the import stopped because the device
    /// was disconnected, not that the connection was lost.
    /// </summary>
    [Fact]
    public void A_disconnect_by_the_user_is_not_called_a_lost_connection()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardImportDisconnectedException(FileName));

        Assert.Equal(SdCardFailureClassifier.DISCONNECTED_DURING_IMPORT_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("lost", failure.Guidance, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Power-cycle", failure.Guidance, StringComparison.OrdinalIgnoreCase);
        Assert.True(failure.IsExpectedDeviceCondition);
    }

    /// <summary>
    /// What the user reads for it: the connection dropped, reconnect. No power cycle.
    /// </summary>
    [Fact]
    public async Task A_drop_during_the_download_never_asks_for_a_power_cycle()
    {
        var device = Nyquist();
        device.OnDownload = async (_, ct) =>
        {
            device.LoseConnection();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));

        var failure = SdCardFailureClassifier.Classify(stalled);
        Assert.Equal(SdCardFailureClassifier.TRANSPORT_CLOSED_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("Power-cycle", failure.Guidance, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A transport fault that the download throws after the drop is the drop too, not a defect
    /// for the generic Error path.
    /// </summary>
    [Fact]
    public async Task A_fault_the_download_throws_after_the_drop_is_reported_as_transport_closed()
    {
        var device = Nyquist();
        device.OnDownload = (_, _) =>
        {
            device.LoseConnection();
            throw new IOException("The port is closed.");
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName));

        Assert.Equal(SdCardTransferStallReason.TransportClosed, stalled.Reason);
        Assert.IsType<IOException>(stalled.InnerException);
    }

    /// <summary>
    /// #1252: the SD pane's Cancel during a download that receives nothing. The import ends at once
    /// as <see cref="SdCardDownloadCancelledException"/>, still a cancel, so the pane can say that
    /// the board can need a reconnect (daqifi-core#1215). No session is saved.
    /// </summary>
    [Fact]
    public async Task A_user_cancel_during_the_download_ends_the_import_at_once_as_a_download_cancel()
    {
        var device = Nyquist();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnDownload = async (_, ct) =>
        {
            downloading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        using var userCancel = new CancellationTokenSource();

        var import = Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName, ct: userCancel.Token);
        await downloading.Task.WaitAsync(Promptly);
        var clock = Stopwatch.StartNew();
        await userCancel.CancelAsync();
        var cancelled = await Assert.ThrowsAsync<SdCardDownloadCancelledException>(() => import.WaitAsync(Promptly));
        clock.Stop();

        Assert.True(clock.Elapsed < Promptly, $"The import took {clock.Elapsed} to stop.");
        Assert.Equal(userCancel.Token, cancelled.CancellationToken);
        using var context = Factory().CreateDbContext();
        Assert.Empty(context.Sessions.AsNoTracking().ToList());
    }

    /// <summary>
    /// Review of PR #1259: an import started at once after a Cancel. Core 2.2.0 refuses it with
    /// <see cref="SdCardBusyException"/> until the cancelled transfer unwinds (daqifi-core#1215).
    /// The importer tries again until Core takes it, so the import does not fail for that reason.
    /// </summary>
    [Fact]
    public async Task An_import_at_once_after_a_cancel_waits_out_the_cancelled_transfer()
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);

        // Busy twice, as Core is while the cancelled worker unwinds, then a reply. The reply is a
        // device fault here only so that the test can tell that the download went through.
        var attempts = 0;
        device.OnDownload = (name, _) => ++attempts <= 2
            ? throw new SdCardBusyException("A previous SD card download is still in flight.")
            : throw new SdCardTransferErrorException(name, bytesReceived: 0);

        await Assert.ThrowsAsync<SdCardTransferErrorException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));
        Assert.Equal(3, attempts);
    }

    /// <summary>
    /// The board keeps sending the rest of a cancelled file. On a real Nyquist, an import at once
    /// after a Cancel about halfway into a 7.5 MB file failed 2 times of 2 after 13.6 to 15.2 s:
    /// Core's echo-off step read the rest of the file as its answer and threw
    /// <see cref="DeviceCommandFailedException"/> (daqifi-core#1215). The import must try again
    /// until the link is quiet, not tell the user to check the connection.
    /// </summary>
    [Fact]
    public async Task An_import_at_once_after_a_cancel_waits_out_the_rest_of_the_cancelled_file()
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);

        var attempts = 0;
        device.OnDownload = (name, _) => ++attempts <= 2
            ? throw TheRestOfTheFileAsTheEchoAnswer()
            : throw new SdCardTransferErrorException(name, bytesReceived: 0);

        await Assert.ThrowsAsync<SdCardTransferErrorException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));
        Assert.Equal(3, attempts);
    }

    /// <summary>
    /// After a cancel, an echo-off failure with no answer at all is a silent device, not the rest
    /// of a file. It reaches the caller at once.
    /// </summary>
    [Fact]
    public async Task A_silent_device_after_a_cancel_fails_at_once()
    {
        var device = Nyquist();
        await CancelADownloadOnAsync(device);

        var attempts = 0;
        device.OnDownload = (_, _) =>
        {
            attempts++;
            throw new DeviceCommandFailedException(EchoOff);
        };

        await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));
        Assert.Equal(1, attempts);
    }

    /// <summary>
    /// The control: with no cancel before it, an echo-off failure reaches the caller at once, as
    /// before.
    /// </summary>
    [Fact]
    public async Task An_echo_off_failure_with_no_cancel_before_it_fails_at_once()
    {
        var device = Nyquist();
        var attempts = 0;
        device.OnDownload = (_, _) =>
        {
            attempts++;
            throw TheRestOfTheFileAsTheEchoAnswer();
        };

        await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));
        Assert.Equal(1, attempts);
    }

    private const string EchoOff = "SYSTem:ECHO -1";

    // What Core 2.2.0 throws when its echo-off step reads file bytes: no SCPI code, and an answer.
    private static DeviceCommandFailedException TheRestOfTheFileAsTheEchoAnswer()
        => new(EchoOff, string.Join("\n", Enumerable.Repeat("\u0001\u0002,1234,5678", 50)));

    /// <summary>Starts a download on <paramref name="device"/> and cancels it as the user does.</summary>
    private async Task CancelADownloadOnAsync(RecordingStreamingDevice device)
    {
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.OnDownload = async (_, ct) =>
        {
            downloading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        using var userCancel = new CancellationTokenSource();
        var cancelled = Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName, ct: userCancel.Token);
        await downloading.Task.WaitAsync(Promptly);
        await userCancel.CancelAsync();
        await Assert.ThrowsAsync<SdCardDownloadCancelledException>(() => cancelled.WaitAsync(Promptly));
    }

    /// <summary>
    /// The control: with no cancel before it, a busy refusal (a log, a format) reaches the caller at
    /// once, as before. Only a cancel by this app makes the importer wait.
    /// </summary>
    [Fact]
    public async Task A_busy_card_with_no_cancel_before_it_fails_at_once()
    {
        var device = Nyquist();
        var attempts = 0;
        device.OnDownload = (_, _) =>
        {
            attempts++;
            throw new SdCardBusyException("The device is logging to the SD card.");
        };

        await Assert.ThrowsAsync<SdCardBusyException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));
        Assert.Equal(1, attempts);
    }

    /// <summary>A user cancel still reads as a cancel, even when the connection also dropped.</summary>
    [Fact]
    public async Task A_user_cancel_wins_over_the_drop()
    {
        var device = Nyquist();
        using var userCancel = new CancellationTokenSource();
        device.OnDownload = async (_, ct) =>
        {
            await userCancel.CancelAsync();
            device.LoseConnection();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName, ct: userCancel.Token));
    }

    /// <summary>
    /// The handler goes when the download ends, so a later drop does not reach a finished import
    /// and the device does not hold the importer alive.
    /// </summary>
    [Fact]
    public async Task The_download_stops_listening_for_a_drop_when_it_ends()
    {
        var device = Nyquist();
        device.OnDownload = (_, _) => throw new IOException("The port is closed.");

        await Assert.ThrowsAnyAsync<Exception>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName));

        Assert.Equal(0, device.ConnectionLostHandlerCount);
        Assert.Equal(0, device.PropertyChangedHandlerCount);
        device.LoseConnection();
    }

    #endregion

    #region The download runs out of time

    /// <summary>
    /// The watchdog fires on a device that is no longer connected: the link is gone, so the
    /// reason is <see cref="SdCardTransferStallReason.TransportClosed"/>.
    /// </summary>
    [Fact]
    public async Task A_stall_on_a_device_that_is_no_longer_connected_is_transport_closed()
    {
        var device = Nyquist();
        device.OnDownload = async (_, ct) =>
        {
            // Gone without an event, as a silent drop is.
            device.IsConnected = false;
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(ShortStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));

        Assert.Equal(SdCardTransferStallReason.TransportClosed, stalled.Reason);
    }

    /// <summary>
    /// Core's own deadline, a bare <see cref="TimeoutException"/>, on a device that is no longer
    /// connected is the same.
    /// </summary>
    [Fact]
    public async Task Cores_deadline_on_a_device_that_is_no_longer_connected_is_transport_closed()
    {
        var device = Nyquist();
        device.OnDownload = (_, _) =>
        {
            device.IsConnected = false;
            throw new TimeoutException("The download did not finish in time.");
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(LongStallTimeout).ImportFromDeviceAsync(device, FileName));

        Assert.Equal(SdCardTransferStallReason.TransportClosed, stalled.Reason);
    }

    /// <summary>
    /// The control: a stall on a device that is still connected keeps
    /// <see cref="SdCardTransferStallReason.TransferTimeout"/>. That device did stop responding.
    /// </summary>
    [Fact]
    public async Task A_stall_on_a_connected_device_is_still_a_transfer_timeout()
    {
        var device = Nyquist();
        device.OnDownload = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        var stalled = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => Importer(ShortStallTimeout).ImportFromDeviceAsync(device, FileName).WaitAsync(Promptly));

        Assert.Equal(SdCardTransferStallReason.TransferTimeout, stalled.Reason);
    }

    #endregion

    #region Helpers

    /// <summary>A connected device with a configuration, so the import gets as far as the download.</summary>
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
        }
    };

    private SdCardSessionImporter Importer(TimeSpan stallTimeout) =>
        new(Factory(), stallTimeout, new RecordingAppLogger());

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);

    #endregion
}
