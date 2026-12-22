using System.Runtime.CompilerServices;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// Downloads one log from the SD card of a device to a temporary file, and ends a download that
/// the device does not finish.
/// </summary>
internal sealed class SdCardFileDownloader
{
    /// <summary>
    /// How long the desktop waits for the device to deliver more of an SD card file before it
    /// gives up. The deadline is reset on every chunk received, so this bounds a stall, not the
    /// total transfer — a large file downloading steadily is never cut off.
    ///
    /// Deliberately longer than Core's own empty-transfer retry window (~50s observed): when the
    /// SD subsystem is wedged, Core's typed SdCardEmptyTransferException carries a better message
    /// than a bare timeout, so it must be allowed to win the race. This watchdog is the backstop
    /// for the case Core cannot detect — a transfer that simply never completes, which otherwise
    /// left the UI sitting on a busy overlay indefinitely (issue #754).
    /// </summary>
    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT
    internal static readonly TimeSpan DOWNLOAD_STALL_TIMEOUT = TimeSpan.FromSeconds(90);

    private readonly IAppLogger _logger;
    private readonly TimeSpan _downloadStallTimeout;

    internal SdCardFileDownloader(IAppLogger logger, TimeSpan downloadStallTimeout)
    {
        _logger = logger;
        _downloadStallTimeout = downloadStallTimeout;
    }

    /// <summary>
    /// How long after this app cancelled a download on a device a busy refusal from Core is taken
    /// as that download still unwinding (#1252), and how often the new download is tried again in
    /// that time.
    /// </summary>
    internal static readonly TimeSpan BusyAfterCancelWindow = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan BusyAfterCancelRetryInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long after this app cancelled a download on a device a failed echo-off step full of
    /// device output is taken as the rest of the cancelled file still arriving (#1252,
    /// daqifi-core#1215). The board sends the whole file whatever the host does; after a cancel
    /// about halfway into a 7.5 MB file, the rest took between 13 and 20 s. This is the limit, not
    /// the wait: each try ends as soon as the link is quiet and echo-off is confirmed.
    /// </summary>
    internal static readonly TimeSpan TrailingFileAfterCancelWindow = TimeSpan.FromMinutes(2);

    // When this app last cancelled a download on each device. Weak, so a device that goes away is
    // not kept alive by it.
    private static readonly ConditionalWeakTable<IStreamingDevice, StrongBox<long>>
        CancelledDownloads = new();

    /// <summary>
    /// Downloads as <see cref="DownloadWithStallWatchdogAsync"/> does, and tries again while a
    /// download that the user cancelled on this device has not finished on the board. Two cases
    /// (both daqifi-core#1215, Core 2.2.0):
    /// <list type="bullet">
    /// <item><description>
    /// Core refuses a new download with <see cref="SdCardBusyException"/> until the cancelled
    /// transfer's worker returns from its read, which on USB takes up to one 500 ms read. Tried
    /// again only in <see cref="BusyAfterCancelWindow"/>: any other busy refusal (a log, a format)
    /// reaches the caller at once, as before.
    /// </description></item>
    /// <item><description>
    /// The board keeps sending the rest of the cancelled file. The next download's echo-off step
    /// reads those bytes as its answer, and Core fails it with
    /// <see cref="Daqifi.Core.Device.DeviceCommandFailedException"/> after about 14 s (bench, PR #1259). Each such try
    /// takes in more of the file, so the next try finds a quieter link. Tried again only in
    /// <see cref="TrailingFileAfterCancelWindow"/>, only for the echo-off command, and only when the
    /// device did answer something: a silent device is a real fault and reaches the caller at once.
    /// </description></item>
    /// </list>
    /// The user's Cancel stops the wait as it stops the download.
    /// </summary>
    internal async Task<SdCardDownloadResult> DownloadAfterACancelAsync(
        IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var result = await DownloadWithStallWatchdogAsync(device, fileName, progress, ct);
                CancelledDownloads.Remove(device);
                return result;
            }
            catch (SdCardBusyException) when (SinceTheLastCancel(device) < BusyAfterCancelWindow)
            {
                _logger.Information($"The SD card of {device.DeviceSerialNo} is still busy with a cancelled download; trying '{fileName}' again.");
                await Task.Delay(BusyAfterCancelRetryInterval, ct);
            }
            catch (Daqifi.Core.Device.DeviceCommandFailedException ex) when (IsTheRestOfACancelledFile(device, ex))
            {
                _logger.Information($"{device.DeviceSerialNo} still sends the rest of a cancelled download ({ex.RawDeviceResponse.Sum(line => line.Length)} characters in the answer to '{ex.Command}'); trying '{fileName}' again.");
                await Task.Delay(BusyAfterCancelRetryInterval, ct);
            }
        }
    }

    private static TimeSpan SinceTheLastCancel(IStreamingDevice device)
        => CancelledDownloads.TryGetValue(device, out var at)
            ? System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref at.Value))
            : TimeSpan.MaxValue;

    private static bool IsTheRestOfACancelledFile(IStreamingDevice device, Daqifi.Core.Device.DeviceCommandFailedException ex)
        => ex.ErrorCode == null
            && ex.Command == ScpiMessageProducer.DisableDeviceEcho.Data
            && ex.RawDeviceResponse.Count > 0
            && SinceTheLastCancel(device) < TrailingFileAfterCancelWindow;

    private static SdCardDownloadCancelledException DownloadCancelled(
        IStreamingDevice device, string fileName, Exception inner, CancellationToken ct)
    {
        CancelledDownloads.AddOrUpdate(device, new StrongBox<long>(System.Diagnostics.Stopwatch.GetTimestamp()));
        return new SdCardDownloadCancelledException(fileName, inner, ct);
    }

    /// <summary>
    /// Downloads <paramref name="fileName"/> while watching for a stalled transfer: the deadline
    /// restarts every time the device delivers another chunk, so only a device that goes quiet
    /// trips it.
    /// </summary>
    /// <exception cref="SdCardTransferStalledException">
    /// Thrown when no data arrives for <see cref="_downloadStallTimeout"/>, or when Core abandons
    /// the download on its own hard deadline. Core's own stalls — a transport that returned an
    /// empty read or closed — already arrive as this type and pass through untouched, carrying the
    /// <see cref="SdCardTransferStalledException.Reason"/> that decides what the user is told.
    /// The reason is <see cref="SdCardTransferStallReason.TransportClosed"/> when the device
    /// reports its connection lost or is disconnected during the download, or is no longer
    /// connected when the download runs out of time (#890).
    /// </exception>
    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.DownloadWithStallWatchdogAsync
    internal async Task<SdCardDownloadResult> DownloadWithStallWatchdogAsync(
        IStreamingDevice device,
        string fileName,
        IProgress<ImportProgress>? progress,
        CancellationToken ct)
    {
        using var stallCts = new CancellationTokenSource();

        // Cancelled when the device goes away during the download (#890): Core reports the
        // connection lost (a USB unplug, known in about 2 s), or the user disconnects it, which
        // raises no ConnectionLost, only an IsConnected change. Before this nothing told the
        // download, so it ran on to the stall deadline and then told the user to power-cycle a
        // device whose cable came out. Core races the transfer against this token, so the
        // download ends at once even when its worker is parked in serial I/O.
        using var connectionLostCts = new CancellationTokenSource();
        void CancelOnDrop()
        {
            // ConnectionLost is raised on Core's transport thread, and ConnectionManager's
            // teardown handler is on the same event. CancelAsync runs the download's unwind on the
            // pool, not here, and nothing may throw into the event: that would stop the teardown.
            try
            {
                _ = connectionLostCts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The download already ended; nothing is left to cancel.
            }
        }

        // A drop raises ConnectionLost before anything cancels the download; the user's
        // DISCONNECT never raises it. So this tells the two apart for the message.
        var dropped = false;
        void OnConnectionLost(object? sender, ConnectionLostEventArgs e)
        {
            Volatile.Write(ref dropped, true);
            CancelOnDrop();
        }

        void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IStreamingDevice.IsConnected) && !device.IsConnected)
            {
                CancelOnDrop();
            }
        }

        var notifier = device as System.ComponentModel.INotifyPropertyChanged;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct, stallCts.Token, connectionLostCts.Token);

        // How much of the file arrived before it stalled, so the stall report carries the same
        // diagnostic Core's own stalls do. Written from the progress callback and read from the
        // catch blocks, which can be different threads.
        long bytesReceived = 0;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        stallCts.CancelAfter(_downloadStallTimeout);
        var transferProgress = new SynchronousProgress<SdCardTransferProgress>(report =>
        {
            // Another chunk arrived, so the device is alive — restart the deadline.
            Volatile.Write(ref bytesReceived, report.BytesReceived);

            try
            {
                stallCts.CancelAfter(_downloadStallTimeout);
            }
            catch (ObjectDisposedException)
            {
                // The download already finished and disposed the source; nothing left to extend.
            }

            progress?.Report(ImportProgress.Downloading(report.BytesReceived));
        });

        device.ConnectionLost += OnConnectionLost;
        if (notifier != null)
        {
            notifier.PropertyChanged += OnPropertyChanged;
        }

        try
        {
            // A drop just before the subscriptions raised no event here, so ask once.
            if (!device.IsConnected)
            {
                Volatile.Write(ref dropped, true);
                connectionLostCts.Cancel();
            }

            return await device.DownloadSdCardFileAsync(fileName, transferProgress, linkedCts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && (connectionLostCts.IsCancellationRequested || ex is Daqifi.Core.Device.DeviceNotConnectedException))
        {
            // DeviceNotConnectedException: the user's DISCONNECT disposes the Core device, and the
            // download can throw this ("disposing or disconnecting") before the IsConnected change
            // reaches the handler above. A drop raises ConnectionLost first, so `dropped` still
            // tells the two apart.
            // Whatever the download threw after the device went away (the cancel above, a
            // transport fault, a stall), that is the cause. The user must be told that, not that
            // the device stopped responding. A user cancel still wins.
            if (!Volatile.Read(ref dropped))
            {
                throw new SdCardImportDisconnectedException(fileName, ex);
            }

            throw new SdCardTransferStalledException(
                fileName,
                Volatile.Read(ref bytesReceived),
                SdCardTransferStallReason.TransportClosed,
                elapsed.Elapsed,
                ex);
        }
        catch (OperationCanceledException) when (stallCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Distinguish our watchdog from a caller-requested cancel: only the watchdog becomes a
            // stall, so a genuine user cancel still propagates as OperationCanceledException.
            //
            // Reported as TransferTimeout rather than NoDataReceived because that is what it means
            // to the classifier: the deadline this importer imposes on a transfer elapsed with the
            // file incomplete. NoDataReceived is Core's ordinary per-read stall, which gives up in
            // well under a second and says far less about the device (see SdCardFailureClassifier).
            throw new SdCardTransferStalledException(
                fileName,
                Volatile.Read(ref bytesReceived),
                StallReasonFor(device),
                _downloadStallTimeout);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // The user cancelled the download (#1252). Its own type, so the caller can say that the
            // board may need a reconnect (daqifi-core#1215).
            throw DownloadCancelled(device, fileName, ex, ct);
        }
        catch (TimeoutException ex)
        {
            // Core 2.0 reports its own overall download deadline as a typed
            // SdCardTransferStalledException with Reason TransferTimeout (SdCardFileReceiver), so
            // that case no longer comes through here. Core 1.7.0 surfaced it as a bare
            // TimeoutException, which is why this catch was added. It stays as a guard: a transport
            // read can still throw TimeoutException out of the download (issue #923).
            // Unnormalised, that would fall through to the classifier's default arm — a Sentry issue
            // plus "check the device connection" — the exact #754 regression this catch exists to
            // prevent.
            //
            // Caught by type rather than by message, and deliberately not tied to one Core throw
            // site. What makes the normalisation safe is the *scope*: a timeout out of the download
            // call is by definition a transfer that did not complete, whereas a TimeoutException
            // from anywhere else in the import says nothing about the SD card and must keep the
            // generic Error path. Core's exception is preserved as the inner one.
            //
            // Note that Core's own typed stalls do not come through here at all:
            // SdCardTransferStalledException derives from SdCardOperationException, not
            // TimeoutException, so it propagates to the classifier untouched — with its Reason,
            // which is the whole point of the type.
            //
            // A caller-requested cancel wins over all of that. Over serial the read does not
            // observe the token, so pressing cancel can surface as a transport timeout rather than
            // a cancellation — and reporting that back as a device fault would tell the user their
            // hardware failed when in fact they stopped it themselves.
            if (ct.IsCancellationRequested)
            {
                throw DownloadCancelled(device, fileName, ex, ct);
            }

            // The elapsed time, not the desktop's stall window: reaching a deadline here means
            // progress kept arriving inside every one of this importer's windows, so reporting the
            // window would misstate how long the user actually waited.
            throw new SdCardTransferStalledException(
                fileName,
                Volatile.Read(ref bytesReceived),
                StallReasonFor(device),
                elapsed.Elapsed,
                ex);
        }
        finally
        {
            device.ConnectionLost -= OnConnectionLost;
            if (notifier != null)
            {
                notifier.PropertyChanged -= OnPropertyChanged;
            }
        }
    }

    /// <summary>
    /// Why a download that ran out of time stopped. A device that is no longer connected lost its
    /// link (#890), and a power cycle does not fix that; a connected one stopped responding.
    /// </summary>
    private static SdCardTransferStallReason StallReasonFor(IStreamingDevice device) =>
        device.IsConnected
            ? SdCardTransferStallReason.TransferTimeout
            : SdCardTransferStallReason.TransportClosed;

    /// <summary>
    /// An <see cref="IProgress{T}"/> that invokes its handler inline instead of posting to the
    /// captured <see cref="SynchronizationContext"/> like <see cref="Progress{T}"/> does. The
    /// stall watchdog must observe progress the moment it happens; a callback queued behind a
    /// busy UI thread would let the deadline expire on a healthy transfer.
    /// </summary>
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
