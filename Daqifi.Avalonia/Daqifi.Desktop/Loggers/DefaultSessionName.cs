// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// The name a new live recording gets: "Session 1", "Session 2" and so on (issue #836).
/// </summary>
/// <remarks>
/// The name used to be "Session_" and the database ID, so the first recording was "Session_0", and
/// an SD import, which takes an ID too, left a gap ("Session_2" after "Session_0"). The number now
/// counts the recordings that carry such a name: it is one more than the highest number in a stored
/// "Session N" or "Session_N" name. An import ("SD Import - …") or a renamed session does not use a
/// number, so it makes no gap. A session whose name was cleared shows "Session" and its ID
/// (<see cref="LoggingSession.Name"/>), so that number counts as used too, and no two sessions show
/// one name. Existing names do not change.
/// </remarks>
internal static partial class DefaultSessionName
{
    /// <summary>The next name, from the sessions stored in <paramref name="context"/>.</summary>
    internal static string Next(LoggingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stored = context.Sessions.AsNoTracking()
            .Select(s => new { s.ID, StoredName = EF.Property<string?>(s, nameof(LoggingSession.Name)) })
            .AsEnumerable()
            .Select(s => (s.ID, s.StoredName));
        return Next(stored);
    }

    /// <summary>The next name after the stored <c>(ID, name)</c> pairs.</summary>
    internal static string Next(IEnumerable<(int Id, string? StoredName)> sessions)
    {
        var highest = 0;
        foreach (var (id, storedName) in sessions)
        {
            var shown = string.IsNullOrWhiteSpace(storedName) ? "Session " + id : storedName;
            var match = NumberedName().Match(shown.Trim());
            if (match.Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number > highest)
            {
                highest = number;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"Session {highest + 1}");
    }

    [GeneratedRegex("^Session[ _]([0-9]{1,9})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedName();
}
