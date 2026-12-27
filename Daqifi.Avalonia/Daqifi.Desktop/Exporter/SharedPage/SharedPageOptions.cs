// Avalonia-only: no upstream counterpart, so no @port marker.

using System.IO;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>What a shared page says and how large it may get.</summary>
public sealed record SharedPageOptions
{
    /// <summary>The name of the recording, which the page shows as its title.</summary>
    public required string Title { get; init; }

    /// <summary>
    /// True to put the label and the serial number of each board in the file. False by default: the
    /// page then says "Board 1", and neither fact is anywhere in the file.
    /// </summary>
    public bool IncludeBoard { get; init; }

    /// <summary>
    /// The UTC offset of the recorded clock at the start. One offset holds for the whole recording, also
    /// across a daylight-saving change; see <see cref="LoggingSessionSampleSource.UtcOffsetAtStart"/>.
    /// </summary>
    public TimeSpan UtcOffset { get; init; }

    /// <summary>True when the session is only the first part of a log (<c>LoggingSession.IsIncompleteImport</c>).</summary>
    public bool IsIncomplete { get; init; }

    /// <summary>The separator of the CSV file that the page saves.</summary>
    public char CsvDelimiter { get; init; } = ',';

    /// <summary>The version of the app, for the facts on the page.</summary>
    public string? AppVersion { get; init; }

    /// <summary>The writer stops with <see cref="SharedPageTooLongException"/> when the file gets larger.</summary>
    public long MaxBytes { get; init; } = DEFAULT_MAX_BYTES;

    /// <summary>
    /// The largest file. Chrome and Firefox open much larger ones, but the WebKit of macOS 26.5 copies its
    /// list of received pieces for each new piece: 3 s for 112 MB, 12 s for 224 MB and 34 s for 373 MB.
    /// </summary>
    public const long DEFAULT_MAX_BYTES = 120_000_000;

    /// <summary>Many mail services refuse a message with more than this attached.</summary>
    public const long MAIL_BYTES = 18_000_000;
}

/// <summary>The recording does not fit in one page of <see cref="SharedPageOptions.MaxBytes"/>.</summary>
public sealed class SharedPageTooLongException(long maxBytes)
    : IOException($"The page would be larger than {maxBytes / 1_000_000} MB.");

/// <summary>The recording has something that a shared page cannot show correctly, for example a time that is no clock reading.</summary>
public sealed class SharedPageNotPossibleException(string reason) : IOException(reason)
{
    /// <summary>The reason, in a sentence for the user.</summary>
    public string Reason { get; } = reason;
}

/// <summary>The recording has a name that the user did not see before the export (<see cref="SharedPageContents.Covers"/>).</summary>
public sealed class SharedPageNotShownException() : IOException("The recording has a name that the list of the contents did not show.");

/// <summary>What <see cref="SharedPageWriter"/> wrote.</summary>
public sealed record SharedPageResult(long Bytes, long Rows, long Samples);
