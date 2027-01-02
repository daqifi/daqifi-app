using System.Reflection;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Tests for <see cref="SdCardFailureClassifier"/>, which turns an exception from an SD card
/// operation into the sentence the user reads and the decision of whether the rest of a batch
/// import is worth attempting.
///
/// Two things are being pinned. The first is that the advice fits the failure: "power-cycle the
/// device" is expensive advice — it costs a support conversation and an interrupted experiment —
/// and must not be given for a condition that says nothing about the hardware. The second is
/// <see cref="SdCardFailure.IsCardUnavailable"/>, which aborts a batch: because the device lists
/// files in the same order every time, a wrongly card-wide verdict makes every file after the
/// failing one permanently unreachable through Import All.
/// </summary>
public class SdCardFailureClassifierTests
{
    private static SdCardTransferStalledException Stalled(SdCardTransferStallReason reason) =>
        new("log.bin", bytesReceived: 0, reason, TimeSpan.FromSeconds(90));

    #region An empty transfer is not a device fault

    [Fact]
    public void An_empty_transfer_does_not_tell_the_user_to_power_cycle()
    {
        // Core only raises this now for a marker-only transfer of a file its listing called
        // non-empty, or whose size it could not read — still ambiguous enough that a flat
        // "your SD subsystem is not responding" is a claim the app cannot support.
        var failure = SdCardFailureClassifier.Classify(new SdCardEmptyTransferException("log.bin"));

        Assert.Equal(SdCardFailureClassifier.EMPTY_TRANSFER_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.POWER_CYCLE_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void An_empty_transfer_does_not_abandon_the_rest_of_the_batch()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardEmptyTransferException("log.bin", 0));

        Assert.False(failure.IsCardUnavailable);
    }

    #endregion

    #region A busy card

    /// <summary>
    /// A download that was given up while a read hung holds the card until a new connect. Core uses
    /// one type for that and for a log that runs, and the text only said "Stop logging, wait a
    /// moment, and try again": no log runs, and no wait of that length helps.
    /// </summary>
    [Fact]
    public void A_busy_card_names_the_reconnect_that_a_given_up_download_needs()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardBusyException(
            "A previous SD card download is still in flight, or was abandoned after timing out."));

        Assert.EndsWith("disconnect the device and connect it again.", failure.Guidance, StringComparison.Ordinal);
        // The same type means a log that runs, too, and that needs no reconnect: the stop comes first.
        Assert.Contains("stop the log", failure.Guidance, StringComparison.Ordinal);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    /// <summary>
    /// The advice for a busy card, a new connect, can end the recording of the other program. The type
    /// for another program derives from the type for a busy card, so its own arm must win.
    /// </summary>
    [Fact]
    public void A_card_that_another_program_uses_does_not_advise_a_new_connect()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardInUseByOtherClientException());

        Assert.Equal(FailureText.SdCardInUseByAnotherProgram, failure.Guidance);
        Assert.DoesNotContain("connect", failure.Guidance, StringComparison.Ordinal);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    #endregion

    #region A missing file is not a damaged card

    /// <summary>
    /// On firmware v3.9.0 and later, Core 1.10.0 reports a download of a file that is not on the
    /// card as <see cref="SdCardFileNotFoundException"/> (daqifi-core#967). That type derives from
    /// <see cref="SdCardFilesystemException"/>, whose arm tells the user to reformat the card. A
    /// reformat erases every other log, so the missing-file arm must win.
    /// </summary>
    [Theory]
    [InlineData(-256, "-256,\"File name not found\"")]
    [InlineData(-257, "-257,\"File name error\"")]
    public void A_file_the_device_cannot_find_is_not_reported_as_a_corrupt_card(int code, string scpiError)
    {
        var failure = SdCardFailureClassifier.Classify(
            new SdCardFileNotFoundException("log_20261114.bin", code, [scpiError], scpiError));

        Assert.Equal(SdCardFailureClassifier.FILE_NOT_FOUND_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.CARD_FAULT_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain(scpiError, failure.StatusMessage);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
    }

    /// <summary>
    /// #1439: the app told the user to reformat a good card, for example when a log holds the text of
    /// the end-of-file marker. A format erases every recording on the card.
    /// </summary>
    [Theory]
    [MemberData(nameof(NotACardFault))]
    public void An_error_that_is_not_a_card_fault_never_speaks_of_a_format(Exception error, string guidance)
    {
        var failure = SdCardFailureClassifier.Classify(error);

        Assert.Equal(guidance, failure.Guidance);
        Assert.False(failure.IsCardUnavailable);
    }

    /// <summary>#1439: the panel showed only the technical text. It is now the last part of the text.</summary>
    [Fact]
    public void The_technical_text_of_an_error_comes_after_plain_words()
    {
        const string technical = "-200,\"Execution error\"";

        Assert.Equal($"The device did not complete the operation. Details: {technical}",
            SdCardFailureClassifier.Classify(new SdCardOperationException("list failed", [], technical)).StatusMessage);
        Assert.Equal($"The device reported an error of the SD card. Details: {technical}",
            SdCardFailureClassifier.Classify(new SdCardFilesystemException([], technical, technical)).StatusMessage);
        Assert.Equal($"An unexpected error occurred. Details: {technical}",
            SdCardFailureClassifier.Classify(new InvalidOperationException(technical)).StatusMessage);
    }

    public static TheoryData<Exception, string> NotACardFault => new()
    {
        { new SdCardAmbiguousTransferException("log.bin", bytesReceived: 4096), SdCardFailureClassifier.SHORT_TRANSFER_GUIDANCE },
        { new SdCardDirectoryNotFoundException([], null, "[Error:5]Failed to open directory [/DAQiFi]", "/DAQiFi"), SdCardFailureClassifier.FILE_NOT_FOUND_GUIDANCE },
        { new SdCardOperationException("list failed", [], "-200,\"Execution error\""), SdCardFailureClassifier.OPERATION_FAILED_GUIDANCE },
    };

    /// <summary>Only two texts speak of a format, and each says what a format erases and what to do before it.</summary>
    [Fact]
    public void The_texts_with_a_format_say_that_it_erases_all_recordings()
    {
        var texts = typeof(SdCardFailureClassifier)
            .GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(text => text.Contains("format", StringComparison.OrdinalIgnoreCase));

        Assert.Equal([SdCardFailureClassifier.CARD_FAULT_GUIDANCE, SdCardFailureClassifier.PARTIAL_LIST_NOTICE], texts);
        Assert.Contains("erases all recordings on the card, so first copy them", SdCardFailureClassifier.CARD_FAULT_GUIDANCE, StringComparison.Ordinal);
    }

    /// <summary>The list can lack recordings, so an import of its rows is not enough before a format.</summary>
    [Fact]
    public void The_notice_of_a_partial_list_puts_a_checked_copy_of_the_card_before_a_format()
    {
        string[] steps = ["Do not record on it.", "copy the whole card", "check that all your recordings are in the copy", "Only then format", "erases everything on the card"];
        var places = steps.Select(step => SdCardFailureClassifier.PARTIAL_LIST_NOTICE.IndexOf(step, StringComparison.Ordinal)).ToArray();

        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);
    }

    /// <summary>
    /// The control: a filesystem error that is not a missing file keeps the card guidance.
    /// </summary>
    [Fact]
    public void Another_filesystem_error_keeps_the_card_guidance()
    {
        const string scpiError = "-250,\"Mass storage error\"";
        var failure = SdCardFailureClassifier.Classify(
            new SdCardFilesystemException([scpiError], scpiError, scpiError));

        Assert.Equal(SdCardFailureClassifier.CARD_FAULT_GUIDANCE, failure.Guidance);
        Assert.False(failure.IsCardUnavailable);
    }

    #endregion

    #region A stall is described by its reason

    [Fact]
    public void A_closed_transport_is_reported_as_a_lost_connection_not_a_wedged_card()
    {
        var failure = SdCardFailureClassifier.Classify(Stalled(SdCardTransferStallReason.TransportClosed));

        Assert.Equal(SdCardFailureClassifier.TRANSPORT_CLOSED_GUIDANCE, failure.Guidance);
        Assert.Contains("connection to the device dropped", failure.StatusMessage, StringComparison.Ordinal);
        // Core states a retry on a closed transport cannot succeed, so there is nothing to gain
        // from trying the remaining files.
        Assert.True(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_single_quiet_read_is_reported_as_one_incomplete_file()
    {
        // Core's per-read stall fires in well under a second and happens on healthy hardware —
        // an SD read-latency spike, USB backpressure, a GC pause. Aborting the batch on it would
        // skip every later file over a hiccup.
        var failure = SdCardFailureClassifier.Classify(Stalled(SdCardTransferStallReason.NoDataReceived));

        Assert.Equal(SdCardFailureClassifier.INCOMPLETE_TRANSFER_GUIDANCE, failure.Guidance);
        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void An_elapsed_transfer_deadline_is_the_one_stall_that_blames_the_device()
    {
        var failure = SdCardFailureClassifier.Classify(Stalled(SdCardTransferStallReason.TransferTimeout));

        Assert.Equal(SdCardFailureClassifier.POWER_CYCLE_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsCardUnavailable);
    }

    [Fact]
    public void The_three_stall_reasons_do_not_all_read_the_same()
    {
        // The whole point of typing the stall: before this, every stall produced one sentence.
        var guidance = new[]
        {
            SdCardTransferStallReason.TransportClosed,
            SdCardTransferStallReason.NoDataReceived,
            SdCardTransferStallReason.TransferTimeout,
        }.Select(r => SdCardFailureClassifier.Classify(Stalled(r)).Guidance).ToList();

        Assert.Equal(3, guidance.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_stall_is_an_expected_device_condition_rather_than_an_app_defect()
    {
        // IsExpectedDeviceCondition is what keeps a stall off the Error/Sentry path.
        Assert.All(
            new[]
            {
                SdCardTransferStallReason.TransportClosed,
                SdCardTransferStallReason.NoDataReceived,
                SdCardTransferStallReason.TransferTimeout,
            },
            reason => Assert.True(SdCardFailureClassifier.Classify(Stalled(reason)).IsExpectedDeviceCondition));
    }

    #endregion

    #region A read error the device reported is not a transport stall

    [Fact]
    public void A_read_error_the_device_reported_gets_its_own_advice_not_the_reformat_sentence()
    {
        // Core 1.8.0 types the __TRANSFER_ERROR__ marker. Because the new exception derives from
        // SdCardOperationException, an arm placed below that base arm would never execute — this
        // assertion is what catches that: with the arms in the wrong order the guidance is
        // OPERATION_FAILED_GUIDANCE ("refresh the file list"), which is the wrong advice
        // for one unreadable file on an otherwise healthy card.
        var failure = SdCardFailureClassifier.Classify(
            new SdCardTransferErrorException("log.bin", bytesReceived: 4096));

        Assert.Equal(SdCardFailureClassifier.TRANSFER_READ_ERROR_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.OPERATION_FAILED_GUIDANCE, failure.Guidance);
        // Nor the stall's advice: the device answered rather than falling silent, so the SD
        // subsystem is demonstrably alive and the power cycle those arms reach for fixes nothing.
        // Telling a card read error apart from a transport stall is what the new Core type is for.
        Assert.NotEqual(SdCardFailureClassifier.INCOMPLETE_TRANSFER_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.POWER_CYCLE_GUIDANCE, failure.Guidance);
    }

    [Fact]
    public void A_read_error_is_an_expected_device_condition_rather_than_an_app_defect()
    {
        // Keeps it off the Error/Sentry path: a damaged file on a user's card is not a bug here.
        var failure = SdCardFailureClassifier.Classify(
            new SdCardTransferErrorException("log.bin", bytesReceived: 4096));

        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.Equal(SdCardState.Error, failure.State);
    }

    [Fact]
    public void A_read_error_does_not_abandon_the_rest_of_the_batch()
    {
        // One file or one bad region of the card. Because the device lists files in the same
        // order every time, aborting here makes every later healthy file unreachable through
        // Import All.
        var failure = SdCardFailureClassifier.Classify(
            new SdCardTransferErrorException("log.bin", bytesReceived: 4096));

        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_read_error_gets_a_status_line_this_app_owns_rather_than_Core_prose()
    {
        // The base arm's StatusMessage is `LastScpiError ?? Message`, and Core builds this
        // exception with no SCPI error — so without an arm the status line is Core's own
        // paragraph, which carries its own advice and would read alongside the app's.
        var ex = new SdCardTransferErrorException("log.bin", bytesReceived: 4096);

        var failure = SdCardFailureClassifier.Classify(ex);

        Assert.Contains("could not read all of this file", failure.StatusMessage, StringComparison.Ordinal);
        Assert.NotEqual(ex.Message, failure.StatusMessage);
    }

    [Fact]
    public void The_read_error_type_still_derives_from_the_base_operation_type()
    {
        // The premise the arm's ORDER rests on, pinned against the Daqifi.Core the app actually
        // compiles against. Putting the arm below the base arm is caught by the compiler today
        // (CS8510, an unreachable pattern) — but only because the arm is a bare type pattern;
        // add a `when` clause to either arm and the compiler stops being able to prove it. What
        // this pins is the fact underneath: if Core ever reparents this exception, "must sit
        // above the base arm" stops being true and the comment saying so goes stale here.
        Assert.True(typeof(SdCardOperationException)
            .IsAssignableFrom(typeof(SdCardTransferErrorException)));
    }

    #endregion

    #region The arms this port carries that upstream does not

    /// <summary>
    /// #815: over WiFi the listing failed every time while the same link streamed without a gap, and
    /// the pane said "The connection to the device was lost. Reconnect and try again." The device
    /// was connected, so neither sentence may claim a disconnect.
    /// </summary>
    [Fact]
    public void An_unfinished_file_listing_does_not_claim_the_connection_was_lost()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardListIncompleteException([]));

        Assert.Equal(SdCardFailureClassifier.LIST_INCOMPLETE_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.TRANSPORT_GONE_GUIDANCE, failure.Guidance);
        foreach (var text in new[] { failure.StatusMessage, failure.Guidance })
        {
            Assert.DoesNotContain("lost", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("reconnect", text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("Refresh", failure.Guidance, StringComparison.Ordinal);
        Assert.Equal(SdCardState.Error, failure.State);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    /// <summary>A device that is on USB must not be told to connect it by USB.</summary>
    [Fact]
    public void On_USB_an_unfinished_file_listing_does_not_offer_USB()
    {
        var failure = SdCardFailureClassifier.Classify(new SdCardListIncompleteException([]), onUsb: true);

        Assert.Equal(SdCardFailureClassifier.LIST_INCOMPLETE_ON_USB_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("USB", failure.Guidance, StringComparison.Ordinal);
        Assert.DoesNotContain("WiFi", failure.Guidance, StringComparison.Ordinal);
    }

    /// <summary>
    /// #983: an iPhone cannot connect a device by USB. With no USB, the two WiFi SD failures that
    /// offer USB send the user to the desktop app instead. Everything else in the result is the same.
    /// </summary>
    [Fact]
    public void Without_USB_the_WiFi_SD_guidance_names_the_desktop_app()
    {
        var cases = new (Exception Cause, string WithUsb, string WithoutUsb)[]
        {
            (new SdCardListIncompleteException([]),
                SdCardFailureClassifier.LIST_INCOMPLETE_GUIDANCE,
                SdCardFailureClassifier.LIST_INCOMPLETE_NO_USB_GUIDANCE),
            (new FeatureNotSupportedException(DeviceFeature.SdFileTransferOverWifi),
                SdCardFailureClassifier.FIRMWARE_TOO_OLD_FOR_WIFI_SD_GUIDANCE,
                SdCardFailureClassifier.FIRMWARE_TOO_OLD_FOR_WIFI_SD_NO_USB_GUIDANCE),
        };

        foreach (var (cause, withUsbText, withoutUsbText) in cases)
        {
            var withUsb = SdCardFailureClassifier.Classify(cause, canUseUsb: true);
            var withoutUsb = SdCardFailureClassifier.Classify(cause, canUseUsb: false);

            Assert.Equal(withUsbText, withUsb.Guidance);
            Assert.Equal(withoutUsbText, withoutUsb.Guidance);
            Assert.Contains("connect the device by USB", withUsb.Guidance, StringComparison.Ordinal);
            Assert.DoesNotContain("connect the device by USB", withoutUsb.Guidance, StringComparison.Ordinal);
            Assert.Contains("DAQiFi desktop app over USB", withoutUsb.Guidance, StringComparison.Ordinal);
            Assert.Equal(withUsb with { Guidance = withoutUsb.Guidance }, withoutUsb);
        }
    }

    [Fact]
    public void Firmware_too_old_for_sd_over_wifi_is_still_a_firmware_message()
    {
        var failure = SdCardFailureClassifier.Classify(
            new FeatureNotSupportedException(DeviceFeature.SdFileTransferOverWifi));

        Assert.Equal(SdCardFailureClassifier.FIRMWARE_TOO_OLD_FOR_WIFI_SD_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_transport_that_is_gone_is_still_a_reconnect_message()
    {
        var failure = SdCardFailureClassifier.Classify(new TransportNotConnectedException());

        Assert.Equal(SdCardFailureClassifier.TRANSPORT_GONE_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_device_already_known_to_be_disconnected_is_still_a_reconnect_message()
    {
        var failure = SdCardFailureClassifier.Classify(new DeviceNotConnectedException());

        Assert.Equal(SdCardFailureClassifier.TRANSPORT_GONE_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
    }

    [Theory]
    [InlineData(SdOperationBlockedReason.SdCardLogging)]
    [InlineData(SdOperationBlockedReason.Streaming)]
    public void A_busy_device_is_still_shown_as_busy_rather_than_an_error(SdOperationBlockedReason reason)
    {
        var failure = SdCardFailureClassifier.Classify(new SdOperationBlockedException(reason));

        Assert.Equal(SdCardState.Busy, failure.State);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.True(failure.IsCardUnavailable);
        Assert.Equal(
            reason == SdOperationBlockedReason.SdCardLogging
                ? SdCardFailureClassifier.STOP_SD_LOGGING_GUIDANCE
                : SdCardFailureClassifier.STOP_STREAMING_GUIDANCE,
            failure.Guidance);
    }

    #endregion

    #region A file the parser refused is about the file, not the card

    [Fact]
    public void A_log_the_parser_refused_is_an_expected_condition_carrying_the_parsers_own_sentence()
    {
        // The file came off the card intact and the parser would not read it: a log the firmware
        // did not write, or one edited since it was downloaded. Before this had an arm it fell to
        // the default one — an Error, a Sentry issue, and "check the device connection and try
        // again" over a connection that was fine (#515).
        var refusal = "SD card log row '2000,0.123,2000,100' mixes values written with a decimal "
            + "point with whole numbers, so no single unit covers the row.";

        var failure = SdCardFailureClassifier.Classify(new InvalidDataException(refusal));

        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.Equal($"{SdCardLogParseFailureClassifier.EXPLANATION} Details: {refusal}", failure.StatusMessage);
        Assert.Equal(SdCardLogParseFailureClassifier.MALFORMED_LOG_GUIDANCE, failure.Guidance);
        Assert.NotEqual(SdCardFailureClassifier.UNEXPECTED_FAILURE_GUIDANCE, failure.Guidance);
    }

    [Fact]
    public void A_log_the_parser_refused_does_not_write_off_the_card()
    {
        // Nothing is wrong with the card or the device, so one unimportable log must not abandon
        // every file listed after it in a batch, nor paint the card-wide error panel over a file
        // list that is still good.
        var failure = SdCardFailureClassifier.Classify(new InvalidDataException("not a log this device wrote"));

        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_device_condition_still_wins_over_the_parse_arm()
    {
        // The parse arm sits below Core's SD types, above the default. It must not shadow any of
        // them — this one would be the casualty, since a refused transfer is not a refused file.
        var failure = SdCardFailureClassifier.Classify(new SdCardNotPresentException([]));

        Assert.Equal(SdCardState.NotPresent, failure.State);
        Assert.Equal(SdCardFailureClassifier.NO_CARD_GUIDANCE, failure.Guidance);
    }

    #endregion

    #region A local storage fault is about this computer, not the device

    // #698: an import whose database write failed on this computer took the default arm and told
    // the user to "check the device connection" over a device that was fine.

    [Fact]
    public void A_real_sqlite_full_disk_is_an_expected_condition_about_this_computer()
    {
        // A real SQLITE_FULL, not a constructed one: max_page_count makes SQLite report "database
        // or disk is full" exactly as it does for a full disk, so this pins the shape SQLite
        // actually throws, not the shape this test assumes.
        var full = RealSqliteFull();
        Assert.Equal(13, full.SqliteErrorCode);

        var failure = SdCardFailureClassifier.Classify(full);

        Assert.Equal(SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("device", failure.Guidance, StringComparison.OrdinalIgnoreCase);
        // A full disk is the user's environment, not a defect: Warning, no Sentry issue.
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_sqlite_disk_io_error_points_at_this_computer_but_keeps_the_error_path()
    {
        // Reproduced in #682: the dialog said "check the device connection". The cause there was a
        // race in this app, so the guidance changes but the Error/Sentry report must stay.
        var failure = SdCardFailureClassifier.Classify(new SqliteException("SQLite Error 10: 'disk I/O error'.", 10));

        Assert.Equal(SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("device", failure.Guidance, StringComparison.OrdinalIgnoreCase);
        Assert.False(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void A_read_only_database_points_at_this_computer_but_keeps_the_error_path()
    {
        // SQLITE_READONLY is also what SQLite reports when the file is moved while it is open,
        // which an app race can cause, so it is not downgraded.
        var failure = SdCardFailureClassifier.Classify(
            new SqliteException("SQLite Error 8: 'attempt to write a readonly database'.", 8));

        Assert.Equal(SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE, failure.Guidance);
        Assert.False(failure.IsExpectedDeviceCondition);
    }

    [Fact]
    public void A_full_disk_wrapped_by_save_changes_is_still_a_full_disk()
    {
        // EF Core's SaveChanges (the session row the import creates first) wraps the SQLite error.
        var failure = SdCardFailureClassifier.Classify(new DbUpdateException("save failed", RealSqliteFull()));

        Assert.Equal(SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
    }

    [Fact]
    public void A_disk_full_io_exception_is_a_full_disk()
    {
        // The device import writes the download to a temporary file before it parses it.
        var failure = SdCardFailureClassifier.Classify(DiskFullIOException());

        Assert.Equal(SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
    }

    [Theory]
    [InlineData(false, "The log needs 3.9 GB, and the disk of this computer has 1.5 GB free. Nothing was downloaded. Make space on the disk, then import the file again.")]
    [InlineData(true, "The log needs 3.9 GB, and this phone has 1.5 GB free. Nothing was downloaded. Make space on the phone, then import the file again.")]
    public void A_log_that_has_no_space_says_how_much_it_needs(bool onPhone, string text)
    {
        var failure = SdCardFailureClassifier.Classify(new NoSpaceForSdCardLogException(4_187_593_114, 1_610_612_736), onPhone: onPhone);

        Assert.Equal(text, failure.Guidance);
        Assert.True(failure.IsExpectedDeviceCondition);
        // Import All goes on: a smaller log can have enough space.
        Assert.False(failure.IsStorageUnavailable);
        Assert.False(failure.IsCardUnavailable);
    }

    [Fact]
    public void Any_other_io_exception_keeps_the_default_arm()
    {
        // A serial port reports its faults as IOException too, so only the disk-full code is
        // about this computer. The message alone proves nothing.
        var failure = SdCardFailureClassifier.Classify(new IOException("No space left on device"));

        Assert.Equal(SdCardFailureClassifier.UNEXPECTED_FAILURE_GUIDANCE, failure.Guidance);
        Assert.False(failure.IsExpectedDeviceCondition);
    }

    [Fact]
    public void The_import_from_disk_and_the_device_import_give_one_sentence_for_one_fault()
    {
        // IMPORT SD LOG calls ClassifyLocalStorageFault directly; DEVICE LOGS goes through Classify.
        foreach (var fault in new Exception[] { RealSqliteFull(), new SqliteException("disk I/O error", 10), DiskFullIOException() })
        {
            var direct = SdCardFailureClassifier.ClassifyLocalStorageFault(fault);
            Assert.NotNull(direct);
            Assert.Equal(direct, SdCardFailureClassifier.Classify(fault));
        }
    }

    [Theory]
    [InlineData(SdCardFailureClassifier.LOCAL_DISK_FULL_GUIDANCE)]
    [InlineData(SdCardFailureClassifier.LOCAL_DATABASE_GUIDANCE)]
    public void Storage_guidance_says_a_partial_session_may_remain(string guidance)
    {
        // A fault after the first committed batch keeps those samples in an incomplete session,
        // and a retry adds a second session. So the sentence must not claim nothing was saved.
        Assert.Contains("incomplete import", guidance, StringComparison.Ordinal);
        Assert.Contains("import could not finish", guidance, StringComparison.Ordinal);
    }

    /// <summary>The phone has no "this computer", and it does not show the data folder of the app.</summary>
    [Fact]
    public void On_the_phone_a_storage_fault_names_the_phone()
    {
        foreach (var fault in new Exception[] { RealSqliteFull(), new SqliteException("disk I/O error", 10), DiskFullIOException() })
        {
            var failure = SdCardFailureClassifier.Classify(fault, onPhone: true);

            Assert.Equal(failure, SdCardFailureClassifier.ClassifyLocalStorageFault(fault, onPhone: true));
            foreach (var text in new[] { failure.StatusMessage, failure.Guidance })
            {
                Assert.Contains("this phone", text, StringComparison.Ordinal);
                Assert.DoesNotContain("computer", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("disk", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("folder", text, StringComparison.OrdinalIgnoreCase);
            }

            // Only the words differ, not what the failure is.
            var onComputer = SdCardFailureClassifier.Classify(fault);
            Assert.Equal(onComputer, failure with { StatusMessage = onComputer.StatusMessage, Guidance = onComputer.Guidance });
            Storage_guidance_says_a_partial_session_may_remain(failure.Guidance);
        }
    }

    [Fact]
    public void A_device_fault_is_not_a_local_storage_fault()
    {
        Assert.Null(SdCardFailureClassifier.ClassifyLocalStorageFault(new TransportNotConnectedException()));
        Assert.Null(SdCardFailureClassifier.ClassifyLocalStorageFault(new TimeoutException()));
        // Only the SaveChanges shape is unwrapped: a SqliteException carried by something else did
        // not come from the import's own write.
        Assert.Null(SdCardFailureClassifier.ClassifyLocalStorageFault(
            new InvalidOperationException("wrapped", new SqliteException("disk I/O error", 10))));
    }

    /// <summary>A genuine SQLITE_FULL, from an in-memory database capped at two pages.</summary>
    internal static SqliteException RealSqliteFull()
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(":memory:"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA max_page_count = 2; CREATE TABLE t (v BLOB);";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO t VALUES (randomblob(65536));";
        return Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
    }

    /// <summary>The OS code .NET puts on a full-disk IOException: ENOSPC, or Win32 ERROR_DISK_FULL.</summary>
    internal static IOException DiskFullIOException() =>
        new("No space left on device", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);

    #endregion

    #region Everything else keeps the defect path

    [Fact]
    public void A_bare_timeout_is_not_treated_as_an_sd_card_condition()
    {
        // Only the importer normalises the timeout that IS about the card, at the download call
        // site where the scope makes it safe. One arriving from anywhere else must keep the
        // Error/Sentry path rather than be reported as a device fault.
        var failure = SdCardFailureClassifier.Classify(new TimeoutException("something else timed out"));

        Assert.False(failure.IsExpectedDeviceCondition);
        Assert.Equal(SdCardFailureClassifier.UNEXPECTED_FAILURE_GUIDANCE, failure.Guidance);
    }

    [Fact]
    public void A_download_that_produced_no_local_file_is_an_app_defect_not_a_device_condition()
    {
        // The importer raises a plain InvalidOperationException for a broken IStreamingDevice
        // that reports success without writing a file. That belongs on the Error path, not in
        // front of the user as SD card advice.
        var failure = SdCardFailureClassifier.Classify(
            new InvalidOperationException("reported success without producing a local file"));

        Assert.False(failure.IsExpectedDeviceCondition);
        Assert.Equal(SdCardFailureClassifier.UNEXPECTED_FAILURE_GUIDANCE, failure.Guidance);
    }

    [Fact]
    public void Classify_rejects_a_null_exception()
    {
        Assert.Throws<ArgumentNullException>(() => SdCardFailureClassifier.Classify(null!));
    }

    #endregion

    /// <summary>
    /// Review of PR #1189: a download that came short of the listed size (Core's size check) is
    /// one bad transfer, not a bad card. It must not get the reformat advice of the base arm, and
    /// it must not stop a batch.
    /// </summary>
    [Fact]
    public void A_short_download_gets_try_again_advice_and_does_not_stop_a_batch()
    {
        var ex = new SdCardTruncatedTransferException("P001/log_20261217_185744.bin", 1_500_218L, 1_415_869L);
        Assert.IsAssignableFrom<SdCardOperationException>(ex);

        var failure = SdCardFailureClassifier.Classify(ex);

        Assert.Equal(SdCardFailureClassifier.SHORT_TRANSFER_GUIDANCE, failure.Guidance);
        Assert.DoesNotContain("format", failure.Guidance, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("The device sent only part of this file.", failure.StatusMessage);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
        Assert.Equal(SdCardState.Error, failure.State);
    }
}
