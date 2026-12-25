// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using System.Diagnostics;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Moves the recordings that are there to the compact format, one after the other in the background
/// (<see cref="RecordingConverter"/>). <b>Off:</b> the user must write both <see cref="DaqifiSettings.CompactRecordings"/>
/// and <see cref="DaqifiSettings.ConvertOldRecordings"/> into the settings file.
/// </summary>
/// <remarks>
/// <para>The smallest recording comes first, so that a disk with little space does as many as it can. The rows of one are
/// gone before the next one starts, and SQLite uses their space again.</para>
/// <para>It waits while the app records, saves or imports, and while another window of the app is open. It pauses in the
/// middle of a recording too, and goes on from there later, also after the app was closed.</para>
/// <para>It does nothing in a damaged database (<see cref="IsSound"/>).</para>
/// </remarks>
internal static class OldRecordings
{
    private const string IsDamaged = "The database is damaged, so the old recordings are not converted.";

    /// <summary>The start of the app comes first.</summary>
    private static readonly TimeSpan WaitAfterStart = TimeSpan.FromSeconds(30);

    /// <summary>How often it asks again whether the app needs the database.</summary>
    internal static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private static readonly Lock Sync = new();
    private static readonly Dictionary<string, (CancellationTokenSource Cancel, Task Task)> Running = new(StringComparer.Ordinal);

    /// <summary>Starts it when the settings file says so. Never throws.</summary>
    internal static void StartIfTurnedOn(IDbContextFactory<LoggingContext> contexts, IAppLogger logger, DaqifiSettings? settings = null)
    {
        try
        {
            settings ??= DaqifiSettings.Instance;
            if (!settings.CompactRecordings || !settings.ConvertOldRecordings)
            {
                _ = Task.Run(() => RemoveCopies(contexts, logger));
                return;
            }

            var path = PathOf(contexts);
            Start(contexts, logger, () => AppNeedsDatabase(path), WaitAfterStart);
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Could not start the conversion of the old recordings");
        }
    }

    /// <summary>Starts it, unless it runs. The task ends with the number of recordings that it converted, and never fails.</summary>
    internal static Task<int> Start(IDbContextFactory<LoggingContext> contexts, IAppLogger logger, Func<bool> mustWait, TimeSpan wait)
    {
        var path = PathOf(contexts);
        lock (Sync)
        {
            if (Running.TryGetValue(path, out var running)) { return (Task<int>)running.Task; }

            var cancel = new CancellationTokenSource();
            var task = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(wait, cancel.Token);
                    return await ConvertAllAsync(contexts, logger, OnceInAWhile(mustWait), cancel.Token);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB)
                {
                    logger.Warning(ex, IsDamaged);
                    return 0;
                }
                catch (Exception ex)
                {
                    logger.Warning(ex, "The conversion of the old recordings stopped. The next start goes on.");
                    return 0;
                }
                finally
                {
                    lock (Sync) { Running.Remove(path); }
                }
            });
            Running[path] = (cancel, task);
            return task;
        }
    }

    /// <summary>
    /// Stops it and waits until it has no open connection. DELETE ALL calls this before it replaces the file.
    /// </summary>
    internal static void Stop(string databasePath)
    {
        (CancellationTokenSource Cancel, Task Task) running;
        lock (Sync)
        {
            if (!Running.TryGetValue(Path.GetFullPath(databasePath), out running)) { return; }
        }

        running.Cancel.Cancel();
        running.Task.Wait();
    }

    /// <summary>The user turned it off while a recording had a part of its copy. Nothing reads that part, and it uses space.</summary>
    internal static void RemoveCopies(IDbContextFactory<LoggingContext> contexts, IAppLogger logger)
    {
        try
        {
            using var context = contexts.CreateDbContext();
            context.Database.OpenConnection();
            SampleChunkStore.DeleteCopies(context.Database.GetDbConnection());
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "The copy of an old recording could not be removed yet");
        }
    }

    private static async Task<int> ConvertAllAsync(
        IDbContextFactory<LoggingContext> contexts, IAppLogger logger, Func<bool> mustWait, CancellationToken cancellationToken)
    {
        var converter = new RecordingConverter(contexts, logger);
        var (converted, failed) = (0, 0);
        var toConvert = ToConvert(contexts);
        bool? isSound = null;
        if (toConvert.Count > 0)
        {
            // The start of the app asks for this too. Its rewrite of a large database (#1039) can hold the write lock for minutes.
            await DeletedSamplePurge.Request(contexts, logger).WaitAsync(cancellationToken);
        }

        while (toConvert.Count > 0 && isSound is null)
        {
            while (mustWait()) { await Task.Delay(LookInterval, cancellationToken); }
            isSound = IsSound(contexts, mustWait, cancellationToken);
        }

        if (isSound == false)
        {
            logger.Warning(IsDamaged);
            return 0;
        }

        foreach (var id in toConvert)
        {
            ConversionResult result;
            try
            {
                do
                {
                    while (mustWait()) { await Task.Delay(LookInterval, cancellationToken); }
                    result = converter.Convert(id, cancellationToken, mustWait);
                }
                while (result == ConversionResult.Paused);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ++failed < 3)
            {
                // One bad recording must not stop the others at each start. More than two are a problem of the database.
                logger.Warning(ex, $"Recording {id} was not converted. It stays as it is.");
                continue;
            }

            if (result == ConversionResult.NotEnoughSpace)
            {
                logger.Information("The disk has no space to convert more old recordings. They stay as they are.");
                break;
            }

            if (result != ConversionResult.Converted) { continue; }
            converted++;
            await DeletedSamplePurge.Request(contexts, logger).WaitAsync(cancellationToken);
        }

        return converted;
    }

    private static List<int> ToConvert(IDbContextFactory<LoggingContext> contexts)
    {
        using var context = contexts.CreateDbContext();
        var compact = SampleChunkStore.ReadSessionIds(context).ToHashSet();
        // PreviousSessionImport knows its copy of an earlier recording by the rows, and would offer the import again.
        return context.Sessions.AsNoTracking()
            .Where(s => s.PreviousFirstSampleId == null && s.RecordingId != null && s.SampleCount > 0 && s.Status != SessionStatus.Importing)
            .OrderBy(s => s.SampleCount).ThenBy(s => s.ID).Select(s => s.ID).AsEnumerable()
            .Where(id => !compact.Contains(id)).ToList();
    }

    /// <summary>
    /// Whether SQLite can follow each table and index. A write in a damaged database can damage more of it, and the user did not
    /// ask for these writes. Null when the app needed the database before the end.
    /// </summary>
    internal static bool? IsSound(IDbContextFactory<LoggingContext> contexts, Func<bool> mustWait, CancellationToken cancellationToken)
    {
        using var context = contexts.CreateDbContext();
        using var stop = new LoggingSessionSampleSource.StopQueryOnCancel(context, () => cancellationToken.IsCancellationRequested || mustWait());
        using var command = SampleChunkStore.Command(context.Database.GetDbConnection(), "PRAGMA quick_check(1)");
        try
        {
            return command.ExecuteScalar() is "ok";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB)
        {
            return false;
        }
    }

    private static bool AppNeedsDatabase(string path)
    {
        if (LoggingManager.Instance is { } manager && (manager.Active || manager.IsSavingSession)) { return true; }
        if (DatabaseMigrator.AnotherWindowCanWrite(path)) { return true; }

        // Null while an import holds its lease.
        using var noImport = ImportLease.TryReclaim(path);
        return noImport is null;
    }

    /// <summary><paramref name="ask"/>, but the last answer again for <see cref="LookInterval"/>: it opens files.</summary>
    private static Func<bool> OnceInAWhile(Func<bool> ask)
    {
        long? asked = null;
        var answer = false;
        return () =>
        {
            if (asked is { } at && Stopwatch.GetElapsedTime(at) < LookInterval) { return answer; }
            answer = ask();
            asked = Stopwatch.GetTimestamp();
            return answer;
        };
    }

    private static string PathOf(IDbContextFactory<LoggingContext> contexts)
    {
        using var context = contexts.CreateDbContext();
        return Path.GetFullPath(context.Database.GetDbConnection().DataSource);
    }
}
