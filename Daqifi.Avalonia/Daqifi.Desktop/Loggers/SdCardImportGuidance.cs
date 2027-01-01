namespace Daqifi.Desktop.Loggers;

/// <summary>
/// The notes that an import of an SD card log or of a CSV gives to the user. No note has a count or a
/// file name in it, so Import All can show it one time for all the files it applies to.
/// </summary>
internal static class SdCardImportGuidance
{
    /// <summary>The values could not be converted to volts (#801).</summary>
    internal const string CalibrationUnknownRawCounts =
        "Calibration unknown: values are raw counts, not volts. To get volts, import the log "
        + "through the device that recorded it.";

    /// <summary>
    /// The values are raw counts because another folder holds a log of the same name (#1085). Not
    /// <see cref="CalibrationUnknownRawCounts"/>: this log was read through the device that recorded it.
    /// </summary>
    internal const string SameNameRawCounts =
        "Another folder on the SD card holds a log with the same name, so the app cannot tell which "
        + "channels this log recorded. Its values are raw counts, not volts.";

    /// <summary>A recorded scale expression was not used (#1345).</summary>
    internal const string RecordedScalingNotUsed =
        "The log was imported without scaling for one or more channels: the app could not use the "
        + "scale expression of the recording.";

    /// <summary>
    /// The device has a channel with SCALING on now, and the log is from another computer or from
    /// before the app kept the scaling (#1345).
    /// </summary>
    internal const string NoRecordOfScaling =
        "The log was imported without scaling: the app has no record of the scale expressions that "
        + "were on during the recording.";

    internal const string ReadingsNotScaledLeftOut =
        "The scale expression gave no valid result for some readings, and they were left out.";

    /// <summary>A log with no calibration has raw counts and volts (#1345).</summary>
    internal const string OtherUnitLeftOut =
        "The log has raw counts and volts. The readings that do not have the unit of the first reading were left out.";

    /// <summary>A name that is a guess must say so, or the user reads "AI0" as a fact (#777).</summary>
    internal const string AnalogNamesByPosition =
        "The log does not say which analog channels it recorded, so the analog channels are named "
        + "by their position in the log (AI0, AI1, ...), not by their channel number.";

    /// <summary>Not that all other readings were imported: another note can say that more were left out.</summary>
    internal const string NaNReadingsLeftOut =
        "Some readings in the log were NaN (they had no numeric value) and were left out.";

    /// <summary>
    /// The name of a later part has only the start of the recording, and the clock in the log starts again
    /// after about 100 s, so nothing says how long after the start the part began (#1638, #1643), or how many
    /// readings the device lost between the parts: a board lost about 5 s at two splits.
    /// </summary>
    internal const string LaterPartOfARecording =
        "The device split this recording into more than one log. A log with \"part\" in its session name is a later "
        + "part. Its times start at the start of the recording, because the log does not say when the part began. "
        + "Some seconds of readings between two parts can be missing, because the device can lose them when it changes to a new log.";

    /// <summary>The device split the recording, and the app put it together by the clock of the device.</summary>
    internal static string PartsJoined(int logs) =>
        $"The device split this recording into {logs} logs. They are one recording in the app. "
        + "Some seconds of readings between two logs can be missing, because the device can lose them when it changes to a new log.";

    /// <summary>The new session has all samples of the earlier one (#1209).</summary>
    internal const string IncompleteImportReplaced =
        "The earlier incomplete import of this log was removed.";

    /// <summary>A CSV export that was sorted, edited or joined after the export.</summary>
    internal const string RowsGoBackInTime =
        "Some rows of the file have an earlier time than the row before them. The app kept the times of "
        + "the file. If the file is two exports joined together, import each one on its own.";

    /// <summary>The samples are stored, but the session could not be marked as finished, so the next start of the app shows it as incomplete.</summary>
    internal const string SessionNotFinished =
        "The samples were imported, but the session could not be recorded as finished. "
        + "It will appear in the session list as an incomplete import. Import the file "
        + "again for a complete session, then delete the incomplete one.";

    /// <summary>The notes that apply, in this order; a note that does not apply is <c>null</c>.</summary>
    internal static string Join(params IEnumerable<string?> notes) => string.Join(' ', notes.OfType<string>());

    /// <summary>What an import that stored no sample says.</summary>
    /// <param name="why">Why there was nothing to store, with no full stop.</param>
    /// <param name="entryRemoved">Whether the empty session went away again.</param>
    internal static string NothingStored(string why, bool entryRemoved) => entryRemoved
        ? $"{why}, so no session was created."
        : $"{why}. The empty session entry it had already created could not be removed, so it will appear in "
          + "the session list as an incomplete import until you delete it.";
}
