namespace Daqifi.Desktop.Loggers;

/// <summary>The notes that an import of an SD card log or of a CSV gives to the user.</summary>
internal static class SdCardImportGuidance
{
    /// <summary>
    /// What the user is told when a log's values were kept as raw counts because another folder
    /// holds a log of the same name (#1085). Not <see cref="CalibrationUnknownRawCounts"/>: this log
    /// was read through the device that recorded it, and the reason is the name.
    /// </summary>
    internal const string SameNameRawCounts =
        "Another folder on the SD card holds a log with the same name, so the app cannot tell which "
        + "channels this log recorded. Its values are raw counts, not volts.";

    /// <summary>What the user is told when an import left out NaN readings but kept the rest.</summary>
    internal const string NaNReadingsLeftOut =
        "Some readings in the log were NaN (they had no numeric value) and were left out; "
        + "every other reading was imported.";

    /// <summary>
    /// What the user is told when the app has no record of the scaling of a log and the device has a
    /// channel with SCALING on now (#1345): the log is from another computer, or from before the app
    /// kept the scaling.
    /// </summary>
    internal const string NoRecordOfScaling =
        "The log was imported without scaling: the app has no record of the scale expressions that "
        + "were on during the recording.";

    /// <summary>What the user is told when a recorded scale expression was not used (#1345).</summary>
    internal const string RecordedScalingNotUsed =
        "The log was imported without scaling for one or more channels: the app could not use the "
        + "scale expression of the recording.";

    /// <summary>What the user is told when a scale expression had no result for some readings (#1345).</summary>
    internal const string ReadingsNotScaledLeftOut =
        "The scale expression gave no valid result for some readings, and they were left out.";

    /// <summary>What the user is told when a log with no calibration has raw counts and volts (#1345).</summary>
    internal const string OtherUnitLeftOut =
        "The log has raw counts and volts. The readings that do not have the unit of the first reading were left out.";

    /// <summary>What the user is told when the analog values could not be scaled to volts (#801).</summary>
    internal const string CalibrationUnknownRawCounts =
        "Calibration unknown: values are raw counts, not volts. To get volts, import the log "
        + "through the device that recorded it.";

    /// <summary>What the user is told when nothing says which channel each analog value is.</summary>
    internal const string AnalogNamesByPosition =
        "The log does not say which analog channels it recorded, so the analog channels are named "
        + "by their position in the log (AI0, AI1, ...), not by their channel number.";
}
