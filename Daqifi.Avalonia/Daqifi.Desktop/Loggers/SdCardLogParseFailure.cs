using System.IO;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// A log file the parser refused, in the terms an import surface reports it.
/// </summary>
/// <param name="Guidance">
/// What to do about it. Deliberately free of the row text and the file name, like every other
/// user-facing guidance sentence in the import surfaces, so a batch import that skips several
/// files for the same reason reads it out once (see
/// <c>SdCardImportReport.BuildImportAllSummary</c>).
/// </param>
/// <param name="Details">
/// Why the file was refused, as the parser itself put it: Core's parse exceptions name the
/// offending row and say what is wrong with it. The app cannot write this half for itself, but its
/// words are technical, so it comes last (#1439). Can be blank.
/// </param>
public sealed record SdCardLogParseFailure(string Guidance, string Details)
{
    /// <summary>
    /// Builds the body of the "Import Failed" dialog: what occurred and what to do about it, then the
    /// parser's own explanation. Named after <see cref="ImportTimestampQuality.BuildUserWarning"/>, and here
    /// for the same reason — so the wording can be pinned by a test without a dialog.
    /// </summary>
    public string BuildUserMessage() => FailureText.WithDetails($"{SdCardLogParseFailureClassifier.EXPLANATION} {Guidance}", Details);
}

/// <summary>
/// Decides whether an exception from an SD card log import is the parser refusing the file —
/// an expected condition for input the user chose — or something else.
///
/// <para>The counterpart of <c>SdCardFailureClassifier</c> for the file rather than the device,
/// and it draws the same distinction: a refused file is a property of the user's input, so it is
/// logged at Warning and never raises a Sentry issue, while anything else keeps the Error path.
/// A user picking a hand-edited, truncated or non-firmware log is not a fault in this app.</para>
///
/// <para>It lives here next to the importer, rather than beside the device-side classifier in
/// the view models, because the importer needs it too: the parse is lazy, so a row Core refuses
/// surfaces from inside <c>SdCardSessionImporter.WriteSamplesAsync</c>, which logged its own
/// Error for it before anything reached a view model.</para>
/// </summary>
public static class SdCardLogParseFailureClassifier
{
    #region Constants
    /// <summary>
    /// What to do about a file the parser refused. The two causes it has to cover are a file that
    /// never came off a DAQiFi device and one that was edited after it did — a spreadsheet round
    /// trip rewrites value formatting, which is exactly what Core's unit rule refuses — so the
    /// advice is to import the file as the device wrote it, and to fetch it again if that copy is
    /// gone.
    /// </summary>
    internal const string MALFORMED_LOG_GUIDANCE =
        "This file is not a log the device wrote, or it was changed after it was downloaded. " +
        "Import the file as the device wrote it, or download it from the device's SD card again.";

    /// <summary>What occurred, in the words of the app.</summary>
    internal const string EXPLANATION = "The app cannot read this log file.";
    #endregion

    #region Public Methods
    /// <summary>
    /// Classifies an exception raised while importing an SD card log file.
    /// </summary>
    /// <param name="ex">The exception to classify. Never null.</param>
    /// <returns>
    /// The refusal, or <c>null</c> when the failure is not the parser refusing the file — in which
    /// case the caller keeps whatever it does today, which for every import surface is an Error
    /// and the generic failure dialog.
    /// </returns>
    public static SdCardLogParseFailure? Classify(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            // Core's parse-level refusal, from the CSV/JSON value and unit rules: a row whose
            // values mix the volts form with whole numbers states no single unit, and reading it
            // either way would report a voltage wrong by a factor of 1000
            // (SdCardAnalogValueUnitRule, daqifi-core#868). Matched by TYPE and only this type:
            // an exception from the database write or the transport says nothing about the file
            // and must keep the Error path, and a suppressed Error costs more than a noisy one.
            //
            // Note the type is deliberately NOT chased through InnerException. Core throws this
            // from the parse itself, so an InvalidDataException wrapped in something else did not
            // come from here, and unwrapping would classify a defect that merely happened to
            // carry one.
            InvalidDataException => new SdCardLogParseFailure(
                Guidance: MALFORMED_LOG_GUIDANCE,
                Details: ex.Message),

            _ => null
        };
    }
    #endregion
}
