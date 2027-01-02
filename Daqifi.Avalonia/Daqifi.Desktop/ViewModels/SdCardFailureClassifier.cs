using Daqifi.Core.Communication.Transport; // TransportNotConnectedException (typed link-loss)
using Daqifi.Core.Device; // FeatureNotSupportedException (firmware feature gating, Core ADR 0001)
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device; // SdOperationBlockedException (the app's own quiescence guard)
using Daqifi.Desktop.Exporter; // DestinationFailureClassifier.IsDiskFull (a full local disk)
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Loggers; // SdCardLogParseFailureClassifier (the file half of this classification)
using Daqifi.Desktop.Models;
using Microsoft.Data.Sqlite; // SqliteException (a fault of the local database, not the device)
using Microsoft.EntityFrameworkCore; // DbUpdateException (how SaveChanges wraps a SqliteException)

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// How an SD card operation failed, expressed in terms the UI can act on.
/// </summary>
/// <param name="State">
/// The <see cref="SdCardState"/> the card should be shown in. Only applied when
/// <paramref name="IsExpectedDeviceCondition"/> is <c>true</c> — an unexpected failure
/// (an app bug) says nothing about the card, so the existing state is left alone.
/// </param>
/// <param name="StatusMessage">
/// Terse description bound to <see cref="DeviceLogsViewModel.SdCardErrorMessage"/> (the error
/// panel; the status line says only "SD card error", #1119). Empty when the state itself already says everything, as for a missing card.
/// </param>
/// <param name="Guidance">
/// The actionable sentence shown to the user: what they should do about it.
/// </param>
/// <param name="IsExpectedDeviceCondition">
/// <c>true</c> for conditions the desktop cannot prevent: device/environmental ones (no card,
/// wedged SD subsystem, filesystem error) and a log file whose contents the parser refuses, which
/// is a property of the file rather than of this app. These are logged at Warning so they do not
/// raise Sentry issues; anything else is a genuine defect and keeps the Error path.
/// </param>
/// <param name="IsCardUnavailable">
/// <c>true</c> only when the SD subsystem — not just this one file — is unmistakably unusable, so
/// further file operations against the same device would fail the same way. Batch imports stop
/// early on these rather than retrying every remaining file through the same multi-second failure.
///
/// Deliberately narrow. A condition that <i>might</i> be specific to one file must not set this:
/// <c>ImportAllFiles</c> abandons the rest of the batch, and because the file list comes back in
/// the same order every time, the files after the failing one become unreachable through Import
/// All entirely. Skipping the one file and carrying on costs a failed download; aborting costs the
/// user every later healthy file.
/// </param>
public sealed record SdCardFailure(
    SdCardState State,
    string StatusMessage,
    string Guidance,
    bool IsExpectedDeviceCondition,
    bool IsCardUnavailable)
{
    /// <summary>
    /// The disk or the database of the app takes no more data, so each further import would fail too. IMPORT ALL stops,
    /// as at a card that is not available, but the card is good and keeps its panel.
    /// </summary>
    public bool IsStorageUnavailable { get; init; }
}

/// <summary>
/// Maps exceptions raised by SD card operations onto the user-facing
/// <see cref="SdCardState"/> surface, and decides whether a failure is an expected device
/// condition (log at Warning, no Sentry issue) or a genuine defect (log at Error).
///
/// Daqifi.Core throws typed, already-actionable exceptions for the device conditions
/// (<see cref="SdCardNotPresentException"/>, <see cref="SdCardEmptyTransferException"/>, …).
/// Before issue #754 the desktop let those escape to the generic Error path, which filed a
/// Sentry issue for what is really "power-cycle the device" — and told the user nothing.
/// </summary>
public static class SdCardFailureClassifier
{
    #region Constants
    // An import, a CSV export of a file on the card and a delete show the same texts after a line that
    // names the operation. So a text about the device or its card must not name one (#1443).

    /// <summary>
    /// Guidance for an error of the card's file system, the only evidence of a card fault the device
    /// gives. Only this text and <see cref="PARTIAL_LIST_NOTICE"/> speak of a format, and never without what a format erases (#1439).
    /// </summary>
    internal const string CARD_FAULT_GUIDANCE =
        "Refresh the file list. If the error stays, the card can have a fault. Use a different card, " +
        "or format this one as FAT32 in a computer. Formatting erases all recordings on the card, so first copy them " +
        "to the computer.";

    /// <summary>
    /// Guidance for an operation that the device refused or did not confirm. The device says nothing
    /// about the card then, so this must not send the user to a format of a good card (#1439).
    /// </summary>
    internal const string OPERATION_FAILED_GUIDANCE =
        "Refresh the file list and try again. If that does not help, switch the device off and then " +
        "on, and connect to it again.";

    /// <summary>
    /// Guidance for the wedged-SD-subsystem family. The device answers SCPI and lists files but
    /// serves no data; only a power cycle clears it (firmware issue daqifi-nyquist-firmware#567).
    /// </summary>
    internal const string POWER_CYCLE_GUIDANCE =
        "The SD card in the device does not respond. " + DeviceRestart.Steps;

    /// <summary>
    /// Guidance for a transfer that delivered nothing at all for one file. Core cannot always tell
    /// a genuinely empty (0-byte) log — routinely left behind on a FAT card by an interrupted
    /// logging session — from an SD subsystem that was not ready when it opened the file, so the
    /// advice has to cover both: this file is skipped, and the power cycle is only worth reaching
    /// for when every file behaves the same way. Sending the user to power-cycle a healthy device
    /// over one empty log costs support time and fixes nothing.
    /// </summary>
    internal const string EMPTY_TRANSFER_GUIDANCE =
        "The device sent no data for this file, which may simply be an empty log. If every file " +
        "fails the same way, the device needs a restart. " + DeviceRestart.Steps;

    /// <summary>
    /// Guidance for a transfer that stopped part-way. Distinct from
    /// <see cref="EMPTY_TRANSFER_GUIDANCE"/> because a stall can interrupt a transfer that was
    /// already delivering data, and how much arrived is not knowable here — so this must not
    /// diagnose an empty file the way that one does.
    /// </summary>
    internal const string INCOMPLETE_TRANSFER_GUIDANCE =
        "The device stopped sending this file before it was complete. Try this file on its own; " +
        "if every file fails the same way, the device needs a restart. " + DeviceRestart.Steps;

    /// <summary>
    /// Guidance for a file the device could not finish reading off its own card. Distinct from
    /// <see cref="INCOMPLETE_TRANSFER_GUIDANCE"/> — which covers a transfer that simply went quiet
    /// and cannot say whether the card or the link was at fault — because here the device names
    /// itself: it reported the read error rather than falling silent. So the advice is about this
    /// one file and this one region of the card, and it must not send the user to the power cycle
    /// that a transport-side fault warrants, nor to the reformat that
    /// <see cref="CARD_FAULT_GUIDANCE"/> implies for a card whose contents are unreadable
    /// wholesale.
    /// </summary>
    internal const string TRANSFER_READ_ERROR_GUIDANCE =
        "The device could not finish reading this file off its SD card. Try this file again on its " +
        "own; if it keeps failing, that file or that part of the card may be damaged.";

    /// <summary>
    /// Guidance for a download that ended before the size the listing gave (review of PR #1189).
    /// The end-of-file marker arrived, so the device did not go quiet, but fewer bytes came than
    /// the file holds. On the bench this occurred once in ten downloads of one 1.5 MB log; the
    /// other downloads of the same file were complete. So it says nothing about the card, and it
    /// must not give the reformat advice of <see cref="CARD_FAULT_GUIDANCE"/>: a reformat erases
    /// the only copy of this log and every other log on the card. Core deletes the partial file,
    /// so nothing was imported, and a new download can succeed.
    /// </summary>
    internal const string SHORT_TRANSFER_GUIDANCE =
        "The device sent only part of this file. Refresh the file list and try again.";

    /// <summary>
    /// Guidance for a file the device could not find on its card. The listing the user picked it
    /// from is out of date, or the file sits outside the device's log directory, which is the only
    /// place a download looks. Nothing is wrong with the card, so this must not give the reformat
    /// advice of <see cref="CARD_FAULT_GUIDANCE"/>: a reformat erases every other log on it.
    /// </summary>
    internal const string FILE_NOT_FOUND_GUIDANCE =
        "The device could not find this file on its SD card. Refresh the file list and try again.";

    /// <summary>
    /// Guidance for a transfer whose transport went away mid-file. Distinct from the two above
    /// because the card is not the problem: Core states that retrying on the same transport cannot
    /// succeed, so the user has to re-establish the connection first.
    /// </summary>
    internal const string TRANSPORT_CLOSED_GUIDANCE =
        "The connection to the device was lost during the transfer. Reconnect the device and try again.";

    /// <summary>
    /// Guidance for a log that another device recorded (#777). Nothing is wrong with the card or
    /// the file; only the recording device can give its values correctly.
    /// </summary>
    internal const string OTHER_DEVICE_LOG_GUIDANCE =
        "Put the SD card back in the device that recorded this log, connect that device, and try again.";

    /// <summary>Guidance for a device with no card in the slot.</summary>
    internal const string NO_CARD_GUIDANCE =
        "No SD card is installed in the device. Insert a card and refresh.";

    /// <summary>Guidance for a failure the desktop could not attribute to the card.</summary>
    internal const string UNEXPECTED_FAILURE_GUIDANCE =
        "Please check the device connection and try again.";

    /// <summary>
    /// Guidance for an import that failed because the disk of this computer is full. The device
    /// and the file are not the problem, so this must not send the user to either of them.
    /// </summary>
    /// <remarks>
    /// It must not say that nothing was saved. Once one batch is committed, the importer keeps
    /// those samples in a session flagged as an incomplete import, and a retry adds a second
    /// session beside it. So the sentence says that samples may remain, and where. No count: the
    /// exception does not carry one, and Import All prints each distinct guidance sentence once.
    /// </remarks>
    internal const string LOCAL_DISK_FULL_GUIDANCE =
        "The disk on this computer is full, so the import could not finish. " + SAMPLES_MAY_REMAIN +
        "Make space on the disk, then import the file again.";

    /// <summary>
    /// Guidance for an import that failed because the app's database on this computer refused the
    /// write (see <see cref="ClassifyLocalStorageFault"/>). It names the two causes a user can
    /// correct: a full disk and a data folder that cannot be written to. Like
    /// <see cref="LOCAL_DISK_FULL_GUIDANCE"/>, it says that a partial session may remain.
    /// </summary>
    internal const string LOCAL_DATABASE_GUIDANCE =
        "The app could not write to its database on this computer, so the import could not " +
        "finish. " + SAMPLES_MAY_REMAIN + "Make sure that the disk has free space and that the " +
        "app's data folder is not read-only, then import the file again.";

    /// <summary>
    /// The part of the two texts above that <see cref="SdCardImportReport"/> takes out when it says
    /// which part of the log is saved (#1478).
    /// </summary>
    internal const string SAMPLES_MAY_REMAIN =
        "Samples saved before that may remain in a session marked as an incomplete import. ";

    /// <summary><see cref="LOCAL_DISK_FULL_GUIDANCE"/> for the phone.</summary>
    internal const string PHONE_STORAGE_FULL_GUIDANCE =
        "The storage of this phone is full, so the import could not finish. Samples saved " +
        "before that may remain in a session marked as an incomplete import. Make space on the " +
        "phone, then import the file again.";

    /// <summary>
    /// <see cref="LOCAL_DATABASE_GUIDANCE"/> for the phone. It does not name the data folder of the
    /// app, which a phone does not show.
    /// </summary>
    internal const string PHONE_DATABASE_GUIDANCE =
        "The app could not write to its database on this phone, so the import could not " +
        "finish. Samples saved before that may remain in a session marked as an incomplete " +
        "import. Make sure that the phone has free storage space, then import the file again.";

    /// <summary>SQLite's primary result code for "database or disk is full".</summary>
    private const int SQLITE_FULL = 13;

    /// <summary>SQLite's codes for a database that cannot be written or opened: read-only, I/O error, cannot open.</summary>
    private static readonly int[] SQLITE_UNUSABLE = [8, 10, 14];

    /// <summary>
    /// Guidance for a device whose firmware predates SD file transfer over WiFi. The firmware
    /// gained it in v3.7.0 (daqifi-nyquist-firmware #598/#599); older units still serve SD over a
    /// USB cable, which is the immediate workaround.
    /// </summary>
    internal const string FIRMWARE_TOO_OLD_FOR_WIFI_SD_GUIDANCE =
        "This device's firmware is too old for SD card access over WiFi. Update the firmware, " +
        "or connect the device by USB to read its SD card.";

    /// <summary>
    /// <see cref="FIRMWARE_TOO_OLD_FOR_WIFI_SD_GUIDANCE"/> for an app that cannot connect a device by
    /// USB (iOS, #983). The firmware update and the USB read are both done from the desktop app.
    /// </summary>
    internal const string FIRMWARE_TOO_OLD_FOR_WIFI_SD_NO_USB_GUIDANCE =
        "This device's firmware is too old for SD card access over WiFi. To update the firmware or " +
        "to read the SD card, connect the device to the DAQiFi desktop app over USB.";

    /// <summary>
    /// Guidance for a file listing that did not finish (#815). The device was still answering, so
    /// this must not say that the connection was lost: over WiFi the listing failed while the same
    /// link streamed without a gap, and "reconnect" sent the user to a reconnect that cannot help.
    /// USB is the fallback that the user can act on now.
    /// </summary>
    internal const string LIST_INCOMPLETE_GUIDANCE =
        "Refresh to try again. If the listing keeps failing over WiFi, connect the device by USB " +
        "to read its SD card.";

    /// <summary>
    /// <see cref="LIST_INCOMPLETE_GUIDANCE"/> for an app that cannot connect a device by USB (iOS,
    /// #983): the USB fallback is the desktop app.
    /// </summary>
    internal const string LIST_INCOMPLETE_NO_USB_GUIDANCE =
        "Refresh to try again. If the listing keeps failing over WiFi, connect the device to the " +
        "DAQiFi desktop app over USB to read its SD card.";

    /// <summary><see cref="LIST_INCOMPLETE_GUIDANCE"/> for a device that is already on USB.</summary>
    internal const string LIST_INCOMPLETE_ON_USB_GUIDANCE =
        "Refresh to try again. If the listing keeps failing, the SD card may be damaged. Put it in the " +
        "card reader of a computer and copy your recordings.";

    /// <summary>
    /// The notice above a list from a device that had to skip a part of its card, as it does for a
    /// damaged folder entry. An import of the listed files does not save the missing ones, so the copy of
    /// the whole card comes first, and a format only after a check of that copy.
    /// </summary>
    internal const string PARTIAL_LIST_NOTICE =
        "This list is not complete. The device could not read a part of the SD card, so the card may be " +
        "damaged. Do not record on it. Put it in the card reader of a computer, copy the whole card, and check " +
        "that all your recordings are in the copy. Only then format the card as FAT32. Formatting erases " +
        "everything on the card, also recordings that are missing here.";

    /// <summary>Guidance when the user disconnected the device while a file downloaded (#890).</summary>
    internal const string DISCONNECTED_DURING_IMPORT_GUIDANCE =
        "The device was disconnected before the file was complete. Connect the device and try again.";

    /// <summary>Guidance when the link died out from under an in-flight SD operation.</summary>
    internal const string TRANSPORT_GONE_GUIDANCE =
        "The connection to the device was lost. Reconnect and try again.";

    /// <summary>Guidance for an SD operation refused because the device is streaming.</summary>
    internal const string STOP_STREAMING_GUIDANCE =
        "The device is streaming. Stop streaming to work with files on its SD card.";

    /// <summary>Guidance for an SD operation refused because the device is logging to its card.</summary>
    internal const string STOP_SD_LOGGING_GUIDANCE =
        "The device is logging to its SD card. Stop logging to work with the files on it.";
    #endregion

    #region Public Methods
    /// <summary>
    /// Classifies an exception thrown by an SD card refresh, download, or import.
    /// </summary>
    /// <param name="ex">The exception to classify. Never null.</param>
    /// <param name="canUseUsb">
    /// False when this app cannot connect a device by USB (iOS, #983). The guidance then sends the
    /// user to the desktop app instead of to a USB connection on this device.
    /// </param>
    /// <param name="onPhone">True on a phone: a storage fault then names the phone, not a computer.</param>
    /// <param name="onUsb">True for a device on USB: the guidance then does not offer USB.</param>
    /// <returns>The UI-facing description of the failure.</returns>
    public static SdCardFailure Classify(
        Exception ex, bool canUseUsb = true, bool onPhone = false, bool onUsb = false)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            SdCardNotPresentException => new SdCardFailure(
                State: SdCardState.NotPresent,
                // The NotPresent panel is self-explanatory, so it carries no secondary message.
                StatusMessage: string.Empty,
                Guidance: NO_CARD_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The device opened the file and closed it again without sending a byte, after Core
            // exhausted its own retries.
            //
            // Since Core v1.4.0 this is size-aware: the receiver compares the marker-only transfer
            // against the directory listing's reported size and only raises this for a file the
            // listing calls non-empty, or whose listed size it could not determine
            // (daqifi-core#398 gap 2). A genuinely 0-byte log — routinely left on a FAT card by an
            // interrupted logging session — now downloads as a legitimate empty file and never
            // reaches here. What does reach here is still ambiguous enough that the guidance must
            // not assert a device fault: hence EMPTY_TRANSFER_GUIDANCE rather than the flat
            // power-cycle instruction this used to give.
            //
            // Still per-file rather than card-wide: the unknown-listed-size case keeps Core's
            // conservative throw, and one wedged file must not make every file listed after it
            // unimportable through Import All.
            SdCardEmptyTransferException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device returned no data for this file.",
                Guidance: EMPTY_TRANSFER_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            // The transfer stopped making progress before the end-of-file marker arrived. Core
            // raises this directly for a transport that returned an empty read or closed;
            // SdCardFileDownloader raises it when the device sends nothing or went away.
            //
            // Reason is what decides how far the failure generalises — the typed replacement for
            // this port's old binary "was the device quiet for the full window" measurement
            // (daqifi-core#398 gap 1), which gave "your cable dropped" and "your device is wedged"
            // the same sentence. It must precede the SdCardOperationException arm below, which is
            // its base type.
            SdCardTransferStalledException stalled => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: stalled.Reason == SdCardTransferStallReason.TransportClosed
                    ? "The connection to the device dropped during the transfer."
                    : "The device stopped responding during the transfer.",
                Guidance: stalled.Reason switch
                {
                    // The whole transfer deadline elapsed with the file incomplete. That is
                    // evidence about the device, and far too expensive to pay again per file.
                    SdCardTransferStallReason.TransferTimeout => POWER_CYCLE_GUIDANCE,

                    // The transport is gone; Core states a retry on it cannot succeed.
                    SdCardTransferStallReason.TransportClosed => TRANSPORT_CLOSED_GUIDANCE,

                    // NoDataReceived — over USB serial this is the ordinary per-read stall and
                    // fires in well under a second, so it can be one unreadable file.
                    _ => INCOMPLETE_TRANSFER_GUIDANCE
                },
                IsExpectedDeviceCondition: true,
                // Deliberately narrow: only the two reasons that are unmistakably about the device
                // rather than about this one file stop a batch. The per-read stall also fires on a
                // momentary inter-chunk gap on a healthy device (an SD read-latency spike, USB
                // backpressure, a GC pause), so aborting on it would skip every later healthy file.
                IsCardUnavailable: stalled.Reason is SdCardTransferStallReason.TransferTimeout
                    or SdCardTransferStallReason.TransportClosed),

            // Another program streams or records on the device, and Core changed nothing. MUST precede the
            // SdCardBusyException arm below: this type derives from it, and a new connect, which that arm
            // advises, can end the recording of the other program.
            SdCardInUseByOtherClientException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "Another program uses the device.",
                Guidance: FailureText.SdCardInUseByAnotherProgram,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // Unambiguously device-wide: something holds the card, so no file on it can be downloaded
            // until that ends. Core uses this type for a log or a format, and also for a download
            // that was given up while a read hung. That one can hold the card until a new connect,
            // so the text names both steps: Core gives no typed reason to tell them apart.
            SdCardBusyException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device's SD card is busy.",
                Guidance: "The device is still using the SD card. If it records a log, stop the log. Wait a few " +
                    "seconds and try again. If that does not help, disconnect the device and connect it again.",
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The device says the file is not there (-256) or that it cannot use the name (-257).
            // Core 1.10.0 raises this from firmware v3.9.0 on, where the device queues that SCPI
            // error after an empty download (daqifi-core#967). Older firmware sends the same empty
            // reply with no error, and Core still raises SdCardEmptyTransferException there.
            //
            // MUST precede the SdCardFilesystemException arm below: this type derives from it, and
            // that arm would show the raw SCPI error with the reformat advice. Per file, not card
            // wide: one stale name says nothing about the other files in a batch.
            // A missing directory is the same for the user. Core gives it only for a delete: a listing
            // of a card with no log directory is an empty card.
            SdCardFileNotFoundException or SdCardDirectoryNotFoundException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device could not find this file on its SD card.",
                Guidance: FILE_NOT_FOUND_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            // A filesystem error can be the whole card or one corrupt directory entry, and the
            // device message does not say which — so skip this file rather than write off the rest.
            SdCardFilesystemException filesystem => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: FailureText.WithDetails("The device reported an error of the SD card.", filesystem.DeviceMessage ?? filesystem.Message),
                Guidance: CARD_FAULT_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            // The listing did not arrive in full: the device never answered the file-list query,
            // or stopped answering part-way through it. Core 1.7.0 can finally tell that apart
            // from a healthy empty card — it appends a SYSTem:ERRor? terminator to the same text
            // exchange and reads the firmware's own end-of-listing marker, so "the reply arrived
            // whole" is a fact rather than an inference (daqifi-core#396).
            //
            // Until that landed this app had no type to match, so RefreshSdCardFiles spent a
            // second round-trip (GetSdCardStorageAsync) on every empty listing to prove the device
            // was answering at all. That only narrowed the ambiguity — a later reply says nothing
            // about whether the listing itself was complete — and it is gone now that Core answers
            // the question directly. This arm is what replaces it.
            //
            // MUST precede the SdCardOperationException arm below: this type derives from it, and
            // the base arm would say "the device refused" about a list that did not arrive in full.
            //
            // Not the transport-lost text (#815). Over WiFi the listing failed every time while the
            // same link streamed 4 900 samples without a gap, so "the connection was lost" was false.
            // A link that really dropped throws TransportNotConnectedException or
            // DeviceNotConnectedException, and those arms keep the reconnect advice.
            //
            // Card-wide: an unfinished listing is a statement about the link or the device, not
            // about any one file, so a batch import stops instead of re-failing every remaining file.
            SdCardListIncompleteException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device did not finish listing the SD card.",
                Guidance: onUsb ? LIST_INCOMPLETE_ON_USB_GUIDANCE : canUseUsb ? LIST_INCOMPLETE_GUIDANCE : LIST_INCOMPLETE_NO_USB_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The device hit a read error part-way through serving the file and said so, ending
            // the transfer at the __TRANSFER_ERROR__ marker firmware v3.7.3 gained
            // (daqifi-nyquist-firmware#725). Core 1.8.0 types it (daqifi-core#720/#721); before
            // that the same fault reached this app as a stall with NoDataReceived, because a
            // read-side failure sent nothing and the host could only notice the silence — so the
            // app blamed the transport for a card read error. Telling the two apart is the point.
            //
            // MUST precede the SdCardOperationException arm below: this type derives from it, so
            // an arm placed underneath would never execute and the base arm would hand a single
            // unreadable file the advice for a refused command.
            //
            // BytesReceived is deliberately NOT surfaced here, though Core states those bytes are
            // genuine file content already written to the destination stream (unlike
            // SdCardTruncatedTransferException, where they are a short reply standing in for the
            // file). There is nowhere for a per-file number to go that a user would read: this
            // record's StatusMessage reaches the UI only through ApplyFailureState, which a
            // per-file failure does not trigger, and Guidance is deduplicated across skipped files
            // by BuildImportAllSummary — a count baked into it would print one paragraph per
            // failing file instead of one per distinct reason. Using the partial bytes at all —
            // importing them as a session flagged incomplete — is a product decision about the
            // import pipeline rather than a classification, and nothing downstream can label a
            // session partial today. So this arm reports the fault and leaves the bytes alone.
            //
            // Per-file, not card-wide: a read error names one file or one bad region, and the
            // device is still answering. Setting IsCardUnavailable here would abandon every file
            // listed after it in a batch import over one damaged log.
            SdCardTransferErrorException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device could not read all of this file.",
                Guidance: TRANSFER_READ_ERROR_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            // The end-of-file marker came before the size the listing gave (Core's size check), or it
            // is also in the text of the log and the listing gave no size to find the end with. A new
            // listing gives the size. MUST precede the SdCardOperationException arm below: these
            // types derive from it. Per file, not card wide: the next download of the same file can
            // be complete.
            SdCardTruncatedTransferException or SdCardAmbiguousTransferException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device sent only part of this file.",
                Guidance: SHORT_TRANSFER_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            SdCardOperationException operation => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: FailureText.WithDetails("The device did not complete the operation.", operation.LastScpiError ?? operation.Message),
                Guidance: OPERATION_FAILED_GUIDANCE,
                IsExpectedDeviceCondition: true,
                // A rejected SCPI command can be specific to one file, so the rest of the card
                // is still worth trying.
                IsCardUnavailable: false),

            // Core gates SD file transfer over WiFi behind DeviceFeature.SdFileTransferOverWifi
            // (min firmware v3.7.0, per its ADR 0001) and throws this when the connected device's
            // firmware predates it. Core's general floor is 3.5.0, so a perfectly healthy 3.5.x/3.6.x
            // unit — which streams fine and connects over WiFi — lands here the moment the SD pane
            // opens. That is an ordinary device condition, not an app defect: log at Warning (no
            // Sentry issue) and tell the user the actionable thing (update firmware, or use USB).
            // Card-wide, so a batch import aborts instead of re-hitting the identical gate per file.
            FeatureNotSupportedException featureNotSupported => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: featureNotSupported.RequiredVersion is { } required
                    ? $"SD card access over WiFi requires device firmware {required} or newer."
                    : "SD card access over WiFi is not supported by this device's firmware.",
                Guidance: canUseUsb
                    ? FIRMWARE_TOO_OLD_FOR_WIFI_SD_GUIDANCE
                    : FIRMWARE_TOO_OLD_FOR_WIFI_SD_NO_USB_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The link died under an in-flight SD operation — the user unplugged the device, or a
            // WiFi/TCP session ended. Matched by TYPE, not by inspecting ambient device state at the
            // call site: whether an exception is a disconnect artifact is a property of the
            // exception, and deciding it from "was the device still connected when this was caught"
            // would also downgrade a genuine app defect that merely coincided with a disconnect,
            // losing its Error/Sentry report.
            //
            // Deliberately ONLY the typed transport error. ObjectDisposedException was tried here and
            // is far too broad: an import also disposes a DbContext and file streams, so a disposal
            // defect in parsing or database write would be silently downgraded to "reconnect and try
            // again" and hide a real bug. A suppressed Error costs more than a noisy one, so anything
            // less specific than this type keeps the Error path.
            // Device-wide, so a batch import stops instead of re-failing every remaining file.
            TransportNotConnectedException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The connection to the device was lost.",
                Guidance: TRANSPORT_GONE_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // Core's own up-front connectivity guards, as distinct from the transport error above:
            // the device was already known to be gone when the call was made, rather than the link
            // dying under an operation already in flight. Same user-facing outcome — an ordinary
            // disconnect mid-refresh must not raise an Error and a Sentry issue, which is the exact
            // false-positive this classifier exists to prevent.
            //
            // Matched by TYPE since Core 1.7.0 (daqifi-core#395). This arm used to match exception
            // MESSAGES — "Device is not connected" and "…disposing or disconnecting" — because Core
            // threw a plain InvalidOperationException from these guards and exposed no type to match.
            // It now throws DeviceNotConnectedException from ConnectionGuard.EnsureConnected and from
            // both TextExchangeEngine sites, so the string matching is gone.
            //
            // Note this type derives from InvalidOperationException, so it must stay ABOVE any
            // broader InvalidOperationException arm. Core still throws plain ones for genuinely
            // different conditions (SD logging over LAN, a download already in flight, double
            // enumeration of a parse stream); those keep the default Error path, as before.
            DeviceNotConnectedException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The connection to the device was lost.",
                Guidance: TRANSPORT_GONE_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The user disconnected the device while a file downloaded (#890). The user chose
            // this, so nothing was lost: say why the import stopped and how to finish it.
            Daqifi.Desktop.Loggers.SdCardImportDisconnectedException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: "The device was disconnected during the transfer.",
                Guidance: DISCONNECTED_DURING_IMPORT_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The app's OWN quiescence guard: an SD file operation was attempted while the device
            // was streaming or logging to its card. Ordinary and self-inflicted in the harmless
            // sense — the Device Logs pane fires a refresh the moment a device is selected, so
            // simply opening it mid-stream lands here without the user asking for anything.
            //
            // Untyped, this fell through to the default arm below and was reported as an app
            // defect: an Error, a Sentry issue, and "check the device connection and try again"
            // over a connection that was fine, directly contradicting the status line right above
            // it (issue #146). Typing the guard is the same fix applied to the connectivity guards
            // in #133/#134 — an app-owned condition the classifier can only recognise if the app
            // gives it a type.
            //
            // Card-wide: the device is busy, which has nothing to do with any one file, so a batch
            // import stops rather than re-failing every remaining file against the same guard.
            //
            // Note this derives from InvalidOperationException, as DeviceNotConnectedException
            // above does. Neither derives from the other, so their relative order is free; both
            // must stay above any broader InvalidOperationException arm, should one ever be added.
            SdOperationBlockedException blocked => new SdCardFailure(
                // Busy, not Error: the card is healthy and the condition clears the moment the user
                // stops what the device is doing. Painting the red "SD CARD ERROR" panel over that
                // is the same misreport as filing a Sentry issue for it (Qodo "Busy still shown as
                // error").
                State: SdCardState.Busy,
                StatusMessage: blocked.Message,
                Guidance: blocked.Reason == SdOperationBlockedReason.SdCardLogging
                    ? STOP_SD_LOGGING_GUIDANCE
                    : STOP_STREAMING_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: true),

            // The file came off the card intact and the PARSER refused it: a log that is not one
            // the firmware wrote, or was edited after it was downloaded. Delegated to the
            // importer's own classifier so the device import and the import-from-disk path cannot
            // disagree about which exceptions are a refused file or about what the user is told
            // (#515) — before this arm existed, a malformed file fell to the default arm below and
            // was reported as an app defect: an Error, a Sentry issue, and "check the device
            // connection and try again" over a connection that was fine.
            //
            // Expected, so it logs at Warning, but NOT card-wide: nothing is wrong with the card
            // or the device, and one unimportable log must not abandon every file listed after it
            // in a batch. IsCardUnavailable: false also keeps HandleImportFailure from painting
            // the card-wide error panel, which would hide the file list over one bad file; State
            // is carried only for the shape of the record.
            //
            // Placed below Core's SD types on purpose. None of them is matched here, so the order
            // is free today — but should the parse classifier ever
            // recognise a type under SdCardOperationException, that arm would win and this one
            // would go dead. It recognises System.IO parse exceptions only, which no SD type
            // derives from.
            // A card moved to another device (#777): an ordinary, expected condition with one
            // remedy, and per-file, so Import All goes on with the rest of the card.
            SdCardLogFromAnotherDeviceException => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: ex.Message,
                Guidance: OTHER_DEVICE_LOG_GUIDANCE,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            _ when SdCardLogParseFailureClassifier.Classify(ex) is { } parseFailure => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: FailureText.WithDetails(SdCardLogParseFailureClassifier.EXPLANATION, parseFailure.Details),
                Guidance: parseFailure.Guidance,
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false),

            // The import could not save on THIS computer: the local database refused the write,
            // or the disk is full. Before this arm it fell to the default one and told the user to
            // "check the device connection" over a device that was fine (#698).
            _ when ClassifyLocalStorageFault(ex, onPhone) is { } storageFault => storageFault,

            // A bare TimeoutException is deliberately NOT matched: one reaching here from some
            // other layer is not evidence that the SD subsystem is wedged and must keep the Error
            // path. The importer normalises the one timeout that IS about the card — Core's hard
            // download deadline — onto SdCardTransferStalledException at the call site, where the
            // scope makes it safe.
            _ => new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: FailureText.WithDetails("An unexpected error occurred.", ex.Message),
                Guidance: UNEXPECTED_FAILURE_GUIDANCE,
                IsExpectedDeviceCondition: false,
                IsCardUnavailable: false)
        };
    }

    /// <summary>
    /// Classifies a failure of the storage on this computer: the app's SQLite database, or a full
    /// disk. Shared by the device import (through <see cref="Classify"/>) and the import of a log
    /// file from disk, so the two surfaces cannot tell the user different things for one fault.
    /// </summary>
    /// <param name="ex">The exception to classify. Never null.</param>
    /// <param name="onPhone">True on a phone: the texts then name the phone, not a computer.</param>
    /// <returns>The failure, or <c>null</c> when the exception is not a local storage fault.</returns>
    /// <remarks>
    /// <para>Two shapes are recognised, and nothing broader:</para>
    /// <list type="bullet">
    /// <item>A <see cref="SqliteException"/>, thrown directly (the bulk sample insert, the
    /// conditional status update, opening the file) or as the inner exception of the
    /// <see cref="DbUpdateException"/> that EF Core's <c>SaveChanges</c> wraps it in. Every SQLite
    /// error is about the database file on this computer, never about the device.</item>
    /// <item>An <see cref="IOException"/> for a full disk, by the operating system's own code
    /// (<see cref="DestinationFailureClassifier.IsDiskFull"/>). The device import writes the
    /// download to a temporary file first, so a full disk can also arrive this way. Any other
    /// IOException is NOT matched: a serial port reports its faults as IOException too.</item>
    /// </list>
    /// <para>Only a full disk (<c>SQLITE_FULL</c>, or the disk-full IOException) is an expected
    /// condition, logged at Warning: it is the user's environment, not a fault in this app. Every
    /// other SQLite error keeps the Error path, because one can be an app defect — the "disk I/O
    /// error" of #682 was a race in this app, and "readonly database" is also what SQLite reports
    /// when the file is moved while it is open.</para>
    /// <para>Never card-wide. The card is fine, and <see cref="SdCardFailure.IsCardUnavailable"/>
    /// would paint the SD error panel over a file list that is still good.</para>
    /// </remarks>
    public static SdCardFailure? ClassifyLocalStorageFault(Exception ex, bool onPhone = false)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is NoSpaceForSdCardLogException space)
        {
            var place = onPhone ? "this phone" : "the disk of this computer";
            var status = $"The log needs {SdCardFile.SizeText(space.BytesNeeded)}, and {place} has {SdCardFile.SizeText(space.BytesFree)} free.";
            // Not a fault of the storage for the other logs: a smaller one can have enough space.
            return new SdCardFailure(
                State: SdCardState.Error,
                StatusMessage: status,
                Guidance: $"{status} Nothing was downloaded. Make space on {(onPhone ? "the phone" : "the disk")}, then import the file again.",
                IsExpectedDeviceCondition: true,
                IsCardUnavailable: false);
        }

        var sqlite = ex switch
        {
            SqliteException direct => direct,
            DbUpdateException { InnerException: SqliteException inner } => inner,
            _ => null
        };

        var diskFull = sqlite?.SqliteErrorCode == SQLITE_FULL || DestinationFailureClassifier.IsDiskFull(ex);
        if (sqlite is null && !diskFull)
        {
            return null;
        }

        return new SdCardFailure(
            State: SdCardState.Error,
            StatusMessage: (diskFull, onPhone) switch
            {
                (true, false) => "The disk on this computer is full.",
                (true, true) => "The storage of this phone is full.",
                (false, false) => "The app could not write to its database on this computer.",
                (false, true) => "The app could not write to its database on this phone.",
            },
            Guidance: (diskFull, onPhone) switch
            {
                (true, false) => LOCAL_DISK_FULL_GUIDANCE,
                (true, true) => PHONE_STORAGE_FULL_GUIDANCE,
                (false, false) => LOCAL_DATABASE_GUIDANCE,
                (false, true) => PHONE_DATABASE_GUIDANCE,
            },
            IsExpectedDeviceCondition: diskFull,
            IsCardUnavailable: false)
        {
            // Not for each error of SQLite: a broken constraint can be about one log.
            IsStorageUnavailable = diskFull || SQLITE_UNUSABLE.Contains(sqlite!.SqliteErrorCode),
        };
    }
    #endregion
}
