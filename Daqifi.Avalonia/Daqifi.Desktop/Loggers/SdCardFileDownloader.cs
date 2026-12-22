using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Common.Loggers;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;
using ConnectionLostEventArgs = Daqifi.Desktop.Device.ConnectionLostEventArgs;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Downloads one log from the SD card of a device to a temporary file. It ends a download that stalls
/// or whose device went away.
/// </summary>
/// <remarks>
/// Core 2.1.0 has an idle limit and sees a lost connection (daqifi-core#1102), but that is not
/// enough. The idle limit does not end a USB read that hangs: then only Core's limit of 30 minutes
/// does. And a DISCONNECT by the user waits for the download.
/// </remarks>
internal sealed class SdCardFileDownloader(IAppLogger logger, TimeSpan stallTimeout)
{
    /// <summary>
    /// How long the device can send nothing before the download ends. Each chunk starts it again, so
    /// it limits a stall and not the transfer.
    /// </summary>
    /// <remarks>
    /// Longer than Core's own window for a transfer that stays empty (about 50 s observed), because
    /// Core's <see cref="SdCardEmptyTransferException"/> tells the user more. This is for the
    /// transfer that never ends and that Core does not see (#754).
    /// </remarks>
    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT
    internal static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Downloads <paramref name="fileName"/>, and reports each chunk to <paramref name="progress"/>.
    /// After a cancel on the same device it first waits until that download has gone (see the end of
    /// this class).
    /// </summary>
    /// <exception cref="SdCardTransferStalledException">
    /// No data arrived for the stall timeout, the transport timed out, or Core found a stall itself.
    /// The reason is <see cref="SdCardTransferStallReason.TransportClosed"/> when the device lost its
    /// connection (#890): a power cycle does not correct that.
    /// </exception>
    /// <exception cref="SdCardImportDisconnectedException">The user disconnected the device.</exception>
    /// <exception cref="SdCardDownloadCancelledException">The user cancelled the download.</exception>
    internal async Task<SdCardDownloadResult> DownloadAsync(
        IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var result = await DownloadOnceAsync(device, fileName, progress, ct);
                CancelledDownloads.Remove(device);
                return result;
            }
            catch (SdCardDownloadCancelledException)
            {
                CancelledDownloads.AddOrUpdate(device, new StrongBox<long>(Stopwatch.GetTimestamp()));
                throw;
            }
            catch (Exception ex) when (IsTheCancelledDownload(device, ex))
            {
                logger.Information($"{device.DeviceSerialNo} is still busy with a cancelled download ({ex.GetType().Name}); trying '{fileName}' again.");
                await Task.Delay(AfterCancelRetryInterval, ct);
            }
        }
    }

    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.DownloadWithStallWatchdogAsync
    private async Task<SdCardDownloadResult> DownloadOnceAsync(
        IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        using var stallCts = new CancellationTokenSource();
        // Core races the transfer against its token, so a cancel ends the download at once, also when
        // its worker is parked in serial I/O.
        using var goneCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, stallCts.Token, goneCts.Token);

        // Written on the threads of Core, read in the catch blocks.
        long bytesReceived = 0;
        var dropped = false;
        var elapsed = Stopwatch.StartNew();

        SdCardTransferStalledException Stalled(TimeSpan time, Exception? cause = null) => new(
            fileName, Volatile.Read(ref bytesReceived),
            device.IsConnected ? SdCardTransferStallReason.TransferTimeout : SdCardTransferStallReason.TransportClosed,
            time, cause);

        // The teardown of ConnectionManager is on the same event, so nothing may throw into it, and
        // CancelAsync runs the unwind of the download on the pool.
        void EndDownload()
        {
            try { _ = goneCts.CancelAsync(); }
            catch (ObjectDisposedException) { /* The download has already ended. */ }
        }

        // Raised for a drop only. A DISCONNECT by the user changes IsConnected and nothing else.
        void OnConnectionLost(object? sender, ConnectionLostEventArgs e)
        {
            Volatile.Write(ref dropped, true);
            EndDownload();
        }

        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IStreamingDevice.IsConnected) && !device.IsConnected) { EndDownload(); }
        }

        var chunks = new InlineProgress<SdCardTransferProgress>(report =>
        {
            Volatile.Write(ref bytesReceived, report.BytesReceived);
            try { stallCts.CancelAfter(stallTimeout); }
            catch (ObjectDisposedException) { /* The download has already ended. */ }

            progress?.Report(ImportProgress.Downloading(report.BytesReceived));
        });

        var notifier = device as INotifyPropertyChanged;
        device.ConnectionLost += OnConnectionLost;
        if (notifier != null) { notifier.PropertyChanged += OnPropertyChanged; }

        stallCts.CancelAfter(stallTimeout);
        try
        {
            // A drop just before the subscriptions raised no event here, so ask once.
            if (!device.IsConnected)
            {
                Volatile.Write(ref dropped, true);
                goneCts.Cancel();
            }

            return await device.DownloadSdCardFileAsync(fileName, chunks, linkedCts.Token);
        }
        // The user's cancel wins over each other cause. A serial read does not see the token, so the
        // cancel can also arrive as a timeout of the transport.
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
        {
            throw new SdCardDownloadCancelledException(fileName, ex, ct);
        }
        // Whatever the download threw after the device went away, that is the cause. A DISCONNECT can
        // make it throw DeviceNotConnectedException before the IsConnected change arrives.
        catch (Exception ex) when (!ct.IsCancellationRequested
            && (goneCts.IsCancellationRequested || ex is DeviceNotConnectedException))
        {
            throw Volatile.Read(ref dropped)
                ? new SdCardTransferStalledException(
                    fileName, Volatile.Read(ref bytesReceived), SdCardTransferStallReason.TransportClosed, elapsed.Elapsed, ex)
                : new SdCardImportDisconnectedException(fileName, ex);
        }
        // TransferTimeout and not NoDataReceived: that one is Core's stall of one read, which gives
        // up in less than a second and says less about the device (see SdCardFailureClassifier).
        catch (OperationCanceledException) when (stallCts.IsCancellationRequested)
        {
            throw Stalled(stallTimeout);
        }
        // A guard (#923): Core reports its own deadline as SdCardTransferStalledException, but a read
        // of the transport can still time out. From this call that is a transfer that did not
        // complete; as a bare TimeoutException it would be reported as a fault of the app.
        catch (TimeoutException ex)
        {
            throw Stalled(elapsed.Elapsed, ex);
        }
        finally
        {
            device.ConnectionLost -= OnConnectionLost;
            if (notifier != null) { notifier.PropertyChanged -= OnPropertyChanged; }
        }
    }

    /// <summary>
    /// Calls its handler at once. <see cref="Progress{T}"/> posts to the UI thread, and behind a busy
    /// UI thread the stall timeout would end a download that is going well.
    /// </summary>
    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    #region After a cancel: goes away with daqifi-core#1221

    // Core 2.2.0 leaves a cancelled download to end on its own, and the board sends the rest of the
    // file (daqifi-core#1215). daqifi-core#1221 makes Core discard that file, and daqifi-core#1223
    // must be in the same release. Then delete this region, the loop and the catch blocks of
    // DownloadAsync (DownloadOnceAsync takes its place), and SdCardDownloadCancelledException.ReconnectAdvice.

    /// <summary>How long Core can refuse a new download as busy: its worker returns after one read of 500 ms.</summary>
    private static readonly TimeSpan BusyAfterCancelWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the rest of the cancelled file can arrive. Measured: 13 to 20 s for half of a 7.5 MB
    /// file. It is a limit; a try succeeds as soon as the link is quiet.
    /// </summary>
    private static readonly TimeSpan RestOfFileWindow = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan AfterCancelRetryInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// When the user last cancelled a download on each device. Static, because each import makes a
    /// new importer. Weak, so it does not keep a device alive.
    /// </summary>
    private static readonly ConditionalWeakTable<IStreamingDevice, StrongBox<long>> CancelledDownloads = new();

    /// <summary>
    /// Whether <paramref name="ex"/> comes from the cancelled download and not from a new fault: Core
    /// is busy, or its echo-off step read bytes of the file as the answer. A step with no answer is a
    /// silent device, and one with an error code is an answer of the board.
    /// </summary>
    private static bool IsTheCancelledDownload(IStreamingDevice device, Exception ex)
    {
        if (!CancelledDownloads.TryGetValue(device, out var cancelledAt)) { return false; }

        var since = Stopwatch.GetElapsedTime(cancelledAt.Value);
        return ex switch
        {
            SdCardBusyException => since < BusyAfterCancelWindow,
            DeviceCommandFailedException { ErrorCode: null } failure =>
                failure.Command == ScpiMessageProducer.DisableDeviceEcho.Data
                && failure.RawDeviceResponse.Count > 0
                && since < RestOfFileWindow,
            _ => false,
        };
    }

    #endregion
}
