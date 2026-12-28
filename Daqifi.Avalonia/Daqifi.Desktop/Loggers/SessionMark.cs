using System.Text.Json;
using System.Text.Json.Serialization;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>A moment in a recording that the user marked. The app shows it as a marker.</summary>
/// <param name="Ticks">The time of the newest sample then, on the clock of the samples.</param>
/// <param name="Name">What happened. Can be empty.</param>
public sealed record SessionMark(long Ticks, string Name);

/// <summary>Reads and writes <see cref="LoggingSession.Marks"/>.</summary>
/// <remarks>Not to be confused with <see cref="RecordingMarker"/>, the file that says that a recording is running.</remarks>
public static class SessionMarks
{
    private static readonly Lock Gate = new();

    /// <summary>The last write to the database: true when the marks are in it. It ends without an exception.</summary>
    internal static Task<bool> LastSave { get; private set; } = Task.FromResult(true);

    /// <summary>A write has not ended. A quit waits for it.</summary>
    internal static bool IsSaving => !LastSave.IsCompleted;

    /// <summary>The marks in the order of time. Empty for a text that this version cannot read.</summary>
    public static IReadOnlyList<SessionMark> Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) { return []; }
        try
        {
            var marks = JsonSerializer.Deserialize(json, SessionMarkJson.Default.ListSessionMark) ?? [];
            return [.. marks.Where(mark => mark is not null).Select(mark => mark with { Name = mark.Name ?? string.Empty }).OrderBy(mark => mark.Ticks)];
        }
        catch (JsonException ex)
        {
            AppLogger.Instance.Warning(ex, "The markers of a recording could not be read");
            return [];
        }
    }

    public static string? Write(IEnumerable<SessionMark> marks)
    {
        var list = marks.OrderBy(mark => mark.Ticks).ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, SessionMarkJson.Default.ListSessionMark);
    }

    /// <summary>The name of the next mark: Marker 3 after two of them.</summary>
    public static string NextName(IReadOnlyList<SessionMark> marks)
    {
        for (var number = marks.Count + 1; ; number++)
        {
            var name = $"Marker {number}";
            if (marks.All(mark => mark.Name != name)) { return name; }
        }
    }

    /// <summary>
    /// Gives <paramref name="session"/> its marks now, and writes them to the database after that. The writes keep
    /// their order. Call it on the UI thread. False when the database does not have them: the session keeps them, and
    /// <see cref="LoggingSession.HasUnsavedMarks"/> says so until a later write brings them all.
    /// </summary>
    public static Task<bool> Save(IDbContextFactory<LoggingContext> contexts, LoggingSession session, IEnumerable<SessionMark> marks)
    {
        var json = Write(marks);
        lock (Gate)
        {
            session.Marks = json;
            return LastSave = LastSave.ContinueWith(_ => SaveRow(contexts, session, json), TaskScheduler.Default);
        }
    }

    private static bool SaveRow(IDbContextFactory<LoggingContext> contexts, LoggingSession session, string? json)
    {
        var isSaved = TryWriteRow(contexts, session, json);
        lock (Gate)
        {
            // A newer write has these marks too, so its result counts.
            if (ReferenceEquals(session.Marks, json)) { session.HasUnsavedMarks = !isSaved; }
        }

        return isSaved;
    }

    private static bool TryWriteRow(IDbContextFactory<LoggingContext> contexts, LoggingSession session, string? json)
    {
        try
        {
            using var context = contexts.CreateDbContext();
            // Only into the row of this recording: its ID can go to a new one after a delete.
            var recording = session.RecordingId;
            var rows = context.Sessions.Where(s => s.ID == session.ID && s.RecordingId == recording)
                .ExecuteUpdate(set => set.SetProperty(s => s.Marks, json));
            if (rows > 0) { return true; }
            AppLogger.Instance.Warning($"The markers of session {session.ID} have no recording to go to");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"The markers of session {session.ID} could not be saved");
        }

        return false;
    }
}

/// <summary>Source-generated JSON, so the trimmer of the iOS head has nothing to warn about.</summary>
[JsonSerializable(typeof(List<SessionMark>))]
internal sealed partial class SessionMarkJson : JsonSerializerContext;
