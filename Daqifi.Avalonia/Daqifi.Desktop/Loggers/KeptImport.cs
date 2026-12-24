using System.Runtime.CompilerServices;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Loggers;

/// <summary>
/// The part of a log that an import stored before it failed (#1478). The importer throws the cause of the
/// failure unchanged, because its type decides what the user is told, and the part goes with that exception.
/// </summary>
/// <param name="Session">The session, which the database has as <see cref="SessionStatus.ImportFailed"/>.</param>
/// <param name="Samples">How many samples it has.</param>
internal sealed record KeptImport(LoggingSession Session, long Samples)
{
    // Not in Exception.Data: that can go into a crash report, and a session has the user's names in it.
    private static readonly ConditionalWeakTable<Exception, KeptImport> ByFailure = new();

    /// <summary>Records what the import that ends with <paramref name="failure"/> kept. Only after the database has it all.</summary>
    internal static void Record(Exception failure, LoggingSession session, long samples) =>
        ByFailure.AddOrUpdate(failure, new KeptImport(session, samples));

    /// <summary>What the import that ended with <paramref name="failure"/> kept, or <c>null</c>.</summary>
    internal static KeptImport? Of(Exception failure) => ByFailure.TryGetValue(failure, out var kept) ? kept : null;

    /// <summary>
    /// Puts what a failed import kept in the list of sessions. Never throws. <c>null</c> when it kept nothing, or
    /// when the list did not take it: the user is then not sent to the list for it.
    /// </summary>
    internal static KeptImport? AddToList(Exception failure, UiThread uiThread, IAppLogger logger)
    {
        if (Of(failure) is not { } kept) { return null; }

        try
        {
            // Waits: the report that follows sends the user to this session.
            uiThread.Invoke(() => LoggingManager.Instance.AddImportedSession(kept.Session));
            return kept;
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"Could not list session {kept.Session.ID}, which a failed import kept");
            return null;
        }
    }

    /// <summary>
    /// How much it is: <c>0:42, 12,000 samples</c>. Only the samples when the length is not known, or is less than
    /// the half second that shows as 0:00. The list reads the length, so ask after <see cref="AddToList"/>.
    /// </summary>
    internal string Amount
    {
        get
        {
            var samples = $"{Samples:N0} {(Samples == 1 ? "sample" : "samples")}";
            return Session.Duration >= TimeSpan.FromSeconds(0.5) ? $"{Session.DurationDisplay}, {samples}" : samples;
        }
    }
}
