using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using SQLitePCL;
using System.Data.Common;
using System.Diagnostics;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Channel identity and presentation info discovered from a session's sample rows.
/// </summary>
/// <param name="ChannelName">Channel identifier (e.g., "AI0").</param>
/// <param name="DeviceSerialNo">Serial number of the device that owns the channel.</param>
/// <param name="Type">Channel type used to pick the Y axis.</param>
/// <param name="Color">Series color stored with the samples.</param>
/// <param name="DeviceName">
/// The device name stored with the samples (the part number, "Nq1"), from which the legend labels
/// the device (issue #836). Null when the row holds none.
/// </param>
internal sealed record SessionChannelInfo(
    string ChannelName, string DeviceSerialNo, ChannelType Type, string Color, string? DeviceName = null)
{
    // Both viewers need the same fallback for missing metadata, including a renamed
    // channel on a device whose recording lists other channels (#1003).
    internal string? RecordedUnit(
        IReadOnlyDictionary<(string DeviceSerialNo, string Name), RecordedChannel> recorded, string? analogUnit) =>
        RecordedChannel.UnitOf(Type, recorded.GetValueOrDefault((DeviceSerialNo, ChannelName)), analogUnit,
            deviceListsChannels: recorded.Keys.Any(key => key.DeviceSerialNo == DeviceSerialNo));
}

/// <summary>
/// Result of the fast Phase-1 session load: the channels of the session, an
/// initial point batch for each of them, the session's first timestamp, and whether the batch holds
/// the whole session. <see cref="IsEmpty"/> is true for a session with no samples.
/// </summary>
/// <param name="Channels">Channels that have a row in the session, in hardware order (#1038) and de-duplicated.</param>
/// <param name="Points">One point list per discovered channel, filled with its rows in the initial batch (empty for a channel that starts after it).</param>
/// <param name="FirstTime">The session's earliest readable timestamp (the delta-time origin), or null for an empty session.</param>
/// <param name="ReadWholeSession">
/// True when <paramref name="Points"/> holds every sample row of the session that can be placed on a
/// time axis. When it is false, the caller must do a full-range load. Rows whose stored tick value is
/// not a representable date do not count, because rows that will never be drawn must not cause that
/// load (#237). This is not a COUNT of the session: a COUNT of a 9.6 million row session takes
/// 1.5 s or more, and the decision needs one more row only (#1136).
/// </param>
internal sealed record InitialSessionLoad(
    IReadOnlyList<SessionChannelInfo> Channels,
    Dictionary<(string deviceSerial, string channelName), List<DataPoint>> Points,
    DateTime? FirstTime,
    bool ReadWholeSession)
{
    /// <summary>True when the session had no samples to discover channels from.</summary>
    public bool IsEmpty => Channels.Count == 0;

    /// <summary>
    /// A fresh empty-session result: no channels, no points, no time origin. Returns a new instance on
    /// each access so the empty sentinel never shares its mutable <see cref="Points"/> dictionary across
    /// loads (a cached singleton would leak any accidental mutation into every later empty-session load).
    /// </summary>
    public static InitialSessionLoad Empty => new([], new(), null, true);
}

/// <summary>
/// Owns the session read/delete path extracted from <see cref="DatabaseLogger"/> (issue #592): the
/// EF/ADO.NET queries that turn a session id into point lists (channel discovery, the fast initial
/// batch, the full-range sampled load, the single-timestamp value spread, per-device frequency) and
/// the transactional delete of a session's storage.
/// <para>
/// The database context factory and application logger are constructor-injected, so the repository
/// has no dependency on WPF or on desktop singletons (<c>App.ServiceProvider</c>,
/// <c>AppLogger.Instance</c>) and is unit-testable in isolation against a real temp-SQLite factory.
/// <see cref="DatabaseLogger"/> is the composition root: it builds the repository with the factory it
/// already receives and orchestrates plot construction around the point data the repository returns.
/// </para>
/// </summary>
public sealed class SessionDataRepository
{
    #region Constants
    /// <summary>
    /// Upper bound on rows loaded by the fast Phase-1 batch (<see cref="LoadInitialSession"/>) for
    /// immediate display. <see cref="DatabaseLogger"/> compares a session's total sample count against
    /// this to decide whether a Phase-2 full-range load is needed.
    /// </summary>
    internal const int INITIAL_LOAD_POINTS = 100_000;

    /// <summary>
    /// Number of time-range segments <see cref="LoadSampledData"/> seeks across, i.e. the approximate
    /// number of points produced per channel for the full-range view. <see cref="DatabaseLogger"/>'s
    /// viewport-density heuristic reads the same constant so the "is this channel sampled vs. fully
    /// loaded" decision stays consistent with how this repository samples.
    /// </summary>
    internal const int SAMPLED_POINTS_PER_CHANNEL = 3000;

    /// <summary>
    /// The longest time <see cref="TopUpUnderSampledChannels"/> may read for one load (#945). The
    /// shared seeks give a slow device next to a fast one only its share of their rows; the top-up
    /// adds rows of that device, and stops here so that a very large session still opens fast.
    /// </summary>
    internal static readonly TimeSpan TOP_UP_BUDGET = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The stored tick values this repository can put on a time axis — exactly what
    /// <c>new DateTime(long)</c> accepts.
    /// <para>
    /// The guard exists because the stored value is not trustworthy. <c>Samples.TimestampTicks</c> is a
    /// plain SQLite <c>INTEGER</c> with no <c>CHECK</c> constraint, so it holds anything a
    /// <see cref="long"/> can. No current write path can put an unreadable value there — every producer
    /// starts from a <see cref="DateTime"/> — but SQLite does not re-validate rows already sitting in an
    /// existing database file, so a store written before the current schema can (issue #237; the same
    /// reachability argument #231 makes for <c>Samples.Color</c>).
    /// </para>
    /// <para>
    /// Rows outside the range are SKIPPED rather than clamped. The plot's X axis is a delta from the
    /// session's first timestamp, so clamping would move the origin and shift every point on the graph
    /// — trading a load that fails loudly for one that succeeds and is wrong.
    /// </para>
    /// </summary>
    private static readonly long MIN_READABLE_TICKS = DateTime.MinValue.Ticks;

    /// <summary>Upper end of the range described on <see cref="MIN_READABLE_TICKS"/>.</summary>
    private static readonly long MAX_READABLE_TICKS = DateTime.MaxValue.Ticks;
    #endregion

    #region Private Fields
    private readonly IDbContextFactory<LoggingContext> _loggingContext;
    private readonly IAppLogger _appLogger;
    #endregion

    /// <summary>The time limit of the top-up in <see cref="LoadSampledData"/>; a test sets its own.</summary>
    internal TimeSpan TopUpBudget { get; set; } = TOP_UP_BUDGET;

    #region Constructor
    /// <summary>
    /// Creates the repository.
    /// </summary>
    /// <param name="loggingContext">Factory for the logging database context used by every query.</param>
    /// <param name="appLogger">Application logger used to report skipped and unreadable samples.</param>
    public SessionDataRepository(IDbContextFactory<LoggingContext> loggingContext, IAppLogger appLogger)
    {
        _loggingContext = loggingContext ?? throw new ArgumentNullException(nameof(loggingContext));
        _appLogger = appLogger ?? throw new ArgumentNullException(nameof(appLogger));
    }
    #endregion

    #region Channel discovery + initial load
    /// <summary>
    /// Phase 1 of a session display (&lt;1s): loads a small initial batch of points for immediate
    /// display, discovers the session's channels, and finds whether the batch holds the whole
    /// session. Designed to be called from a background thread; performs no UI or plot work.
    /// Returns <see cref="InitialSessionLoad.Empty"/> for a session with no samples.
    /// <para>
    /// Every (serial, channel) key with a row in the session is a channel, whatever timestamp its first
    /// row has. The batch finds most of them. When the batch does not hold the whole session, the
    /// channels whose rows all come after it are found too (<see cref="FindChannelsAfterBatch"/>), and
    /// their point lists start empty. Discovery used to read the first timestamp only, which lost a
    /// second device (each device's clock starts at its own first frame) and a channel whose first
    /// scaled reading was refused (#677).
    /// </para>
    /// <para>
    /// A channel can have several rows at one timestamp (firmware that emits multiple messages per
    /// sample period, or SD imports whose timestamps could not be reconstructed). Series and legend
    /// items are keyed by (serial, channel), so such a channel still gets exactly one entry (#572).
    /// </para>
    /// <para>
    /// Samples whose stored tick value is outside <see cref="MIN_READABLE_TICKS"/>..<see cref="MAX_READABLE_TICKS"/>
    /// are skipped and reported once, rather than converted (#237). They are excluded before the batch
    /// is read, so a damaged row can neither become the delta-time origin nor be discovered as a
    /// channel.
    /// </para>
    /// </summary>
    /// <param name="sessionId">The session to load.</param>
    /// <param name="drawsPartialBatch">
    /// False for a caller that draws the batch only when it is the whole session, as the phone viewer.
    /// The read of a larger session then stops when it has found every channel that the session lists,
    /// which is nearly always in the first frame (#1136). The channels are the same in both cases.
    /// </param>
    /// <returns>The discovered channels, their seeded-and-filled point lists, the first timestamp, and whether the batch holds the whole session.</returns>
    internal InitialSessionLoad LoadInitialSession(int sessionId, bool drawsPartialBatch = true)
    {
        using var context = _loggingContext.CreateDbContext();
        context.ChangeTracker.AutoDetectChangesEnabled = false;

        // One snapshot with the session row, so a session that a delete removes during the load gives
        // all its samples or none (#1138).
        context.Database.OpenConnection();
        using var snapshot = TryBeginSessionSnapshot(context.Database.GetDbConnection(), sessionId);
        if (snapshot is null)
        {
            return InitialSessionLoad.Empty;
        }

        using (var chunked = ChunkedSession.TryOpen(context.Database.GetDbConnection(), sessionId))
        {
            if (chunked is not null) { return LoadInitialSession(chunked, sessionId, drawsPartialBatch); }
        }

        var baseQuery = context.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == sessionId);

        // Everything below reads the session through this, so a row the time axis cannot hold is gone
        // before anything can convert or plot it.
        var readableQuery = baseQuery
            .Where(s => s.TimestampTicks >= MIN_READABLE_TICKS && s.TimestampTicks <= MAX_READABLE_TICKS);

        // The session's stored tick bounds, read UNFILTERED and only so that skipping can be reported.
        // Both are one ordered row off the composite index — the same "instant" seek the first-timestamp
        // read here has always been, taken from each end. Deliberately not a second COUNT: that would
        // have added a whole index pass to every healthy load to detect a row almost no load has.
        var lowestTicks = FirstTicks(baseQuery, descending: false);
        if (lowestTicks is null)
        {
            return InitialSessionLoad.Empty;
        }

        var highestTicks = FirstTicks(baseQuery, descending: true);
        var hasUnreadableRows = lowestTicks < MIN_READABLE_TICKS || highestTicks > MAX_READABLE_TICKS;
        if (hasUnreadableRows)
        {
            // A skipped sample is a dropped data point, so it may not be silent — this is what explains
            // a shorter graph to whoever looks. Once per load, naming the session.
            _appLogger.Warning(
                $"Session {sessionId}: sample timestamps outside the range a date can represent " +
                $"(stored ticks {lowestTicks}..{highestTicks}); those samples are skipped and the " +
                "rest of the session is loaded.");
        }

        // With nothing out of range the readable minimum IS the session minimum already read above, so
        // only a damaged session pays for the third seek.
        var firstReadableTicks = hasUnreadableRows
            ? FirstTicks(readableQuery, descending: false)
            : lowestTicks;

        if (firstReadableTicks is null)
        {
            // Every row in the session is unreadable. Same answer as a session with no samples, which
            // the callers already handle.
            return InitialSessionLoad.Empty;
        }

        var firstTicks = firstReadableTicks.Value;

        // The batch holds the whole session when no readable row comes after INITIAL_LOAD_POINTS of
        // them: one step past that many rows on the composite index, not a COUNT.
        var readWholeSession = !readableQuery.OrderBy(s => s.TimestampTicks).Skip(INITIAL_LOAD_POINTS).Any();

        // The listed channels that the batch has not found yet, when it can stop at the last of them.
        // Null when it cannot, also when a row has a channel that no list names.
        HashSet<(string DeviceSerialNo, string Name)>? notFound = null;
        if (!readWholeSession && !drawsPartialBatch
            && LoadChannelLists(sessionId) is { ListsEveryDevice: true } lists)
        {
            notFound = lists.Channels.ToHashSet();
        }

        // Load the initial batch for fast display and discover the channels in the same pass: a
        // (serial, channel) key gets its point list, and its Type and Color, from the first row the
        // batch reads for it. A channel need not have a row at the first timestamp — a second device
        // starts on its own clock, and a scale expression can refuse a channel's first reading (#540) —
        // so discovery must not look at that one timestamp only (#677). Keying the dictionary also
        // collapses duplicate rows of a channel to one series (#572).
        //
        // The origin is known before the loop starts — it is the readable minimum, and the batch is
        // ordered by the same column — so the delta is a subtraction of two values already inside the
        // DateTime range and cannot overflow.
        var discovered = new List<SessionChannelInfo>();
        var points = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>();
        var firstTime = new DateTime(firstTicks);
        var lastTicks = firstTicks;
        using (var batch = context.Database.GetDbConnection().CreateCommand())
        {
            batch.CommandText = @"
                SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value, Type, Color, DeviceName
                FROM Samples
                WHERE LoggingSessionID = @id
                  AND TimestampTicks >= @from
                  AND TimestampTicks <= @maxReadable
                ORDER BY TimestampTicks
                LIMIT @limit";
            AddParameter(batch, "@id", sessionId);
            AddParameter(batch, "@from", firstTicks);
            AddParameter(batch, "@maxReadable", MAX_READABLE_TICKS);
            AddParameter(batch, "@limit", INITIAL_LOAD_POINTS);

            using var reader = (SqliteDataReader)batch.ExecuteReader();
            var rows = new SampleRows<List<DataPoint>>((deviceSerial, channelName) =>
            {
                if (notFound?.Remove((deviceSerial, channelName)) == false) { notFound = null; }

                // A legacy store can hold NULL in Color (#231) and in DeviceName.
                discovered.Add(new SessionChannelInfo(
                    channelName, deviceSerial, (ChannelType)reader.GetInt32(4),
                    (reader.IsDBNull(5) ? null : reader.GetString(5))!,
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
                return points[(deviceSerial, channelName)] = [];
            });
            while (reader.Read())
            {
                rows.Read(reader, out lastTicks, out var value)!.Add(new DataPoint((lastTicks - firstTicks) / 10000.0, value));
                if (notFound is { Count: 0 }) { break; }
            }
        }

        // The batch did not read the whole session, so a channel whose first row comes after it (a
        // second device that started late, a channel whose readings were refused for a long time, or a
        // channel after the cut on one timestamp of an SD import) is not in it yet (#677). Its points
        // come later: Phase 2 seeks, or the single-tick value spread.
        if (!readWholeSession)
        {
            foreach (var channel in FindChannelsAfterBatch(sessionId, readableQuery, lastTicks, points))
            {
                points[(channel.DeviceSerialNo, channel.ChannelName)] = [];
                discovered.Add(channel);
            }
        }

        var channels = WithSessionDeviceNames(sessionId, DeduplicateChannelInfo(discovered, LoadRecordedChannels(sessionId)));

        return new InitialSessionLoad(channels, points, firstTime, readWholeSession);
    }

    /// <summary>
    /// The initial load of a recording of <see cref="SampleChunkStore"/>, which lists its channels, so none
    /// has to be looked for.
    /// </summary>
    private InitialSessionLoad LoadInitialSession(ChunkedSession chunked, int sessionId, bool drawsPartialBatch)
    {
        var points = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>();
        var ofChannel = new List<DataPoint>[chunked.Channels.Count];
        for (var i = 0; i < ofChannel.Length; i++)
        {
            // A channel whose colour changed is there two times. It is one line.
            var key = KeyOf(chunked.Channels[i]);
            if (!points.TryGetValue(key, out var list)) { points[key] = list = []; }
            ofChannel[i] = list;
        }

        var readWholeSession = chunked.Rows <= INITIAL_LOAD_POINTS;
        if (readWholeSession || drawsPartialBatch)
        {
            var rows = chunked.ReadRows();
            for (var n = 0; n < INITIAL_LOAD_POINTS && rows.Read(); n++)
            {
                ofChannel[rows.Channel].Add(new DataPoint((rows.Ticks - chunked.FirstTicks) / 10000.0, rows.Value));
            }
        }

        var channels = chunked.Channels.Select(channel => new SessionChannelInfo(
            channel.Label.ChannelName, channel.Label.DeviceSerialNo, channel.Label.Type, channel.Label.Color, channel.Label.DeviceName));
        return new InitialSessionLoad(
            WithSessionDeviceNames(sessionId, DeduplicateChannelInfo(channels, LoadRecordedChannels(sessionId))),
            points, new DateTime(chunked.FirstTicks), readWholeSession);
    }

    private static (string deviceSerial, string channelName) KeyOf(ChunkedChannel channel) =>
        (channel.Label.DeviceSerialNo, channel.Label.ChannelName);

    /// <summary>
    /// Whether the database still holds this recording at its ID. Ask it after the reads, before their
    /// result is shown. The reads are by ID, which another window can delete and give to a new recording;
    /// a <see cref="LoggingSession.RecordingId"/> is given once. So a yes proves that every read before
    /// this call was from this recording. A session with no identity is never a match.
    /// </summary>
    internal bool IsStillStored(LoggingSession session)
    {
        using var context = _loggingContext.CreateDbContext();
        return context.Sessions.Any(s => s.ID == session.ID && s.RecordingId != null && s.RecordingId == session.RecordingId);
    }

    /// <summary>
    /// The number of the session's sample rows that can be placed on a time axis (#237). This reads
    /// the whole session index (about 1.5 s for 9.6 million rows), so a caller must use the stored
    /// <see cref="LoggingSession.SampleCount"/> when it has one (#1136).
    /// </summary>
    internal int CountReadableSamples(int sessionId)
    {
        using var context = _loggingContext.CreateDbContext();
        context.Database.OpenConnection();
        using var snapshot = BeginSnapshot(context.Database.GetDbConnection());
        if (SampleChunkStore.ReadTotals(context.Database.GetDbConnection(), sessionId).TryGetValue(sessionId, out var chunked))
        {
            return (int)Math.Min(int.MaxValue, chunked.Rows);
        }

        return context.Samples.AsNoTracking().Count(s => s.LoggingSessionID == sessionId
            && s.TimestampTicks >= MIN_READABLE_TICKS && s.TimestampTicks <= MAX_READABLE_TICKS);
    }

    /// <summary>
    /// The channels of a session that have rows but none in the initial batch, which ended at
    /// <paramref name="batchEndTicks"/> (#677). <paramref name="known"/> holds the channels the batch found.
    /// <para>
    /// The candidates are the channels the session lists (<see cref="SessionDeviceMetadata.Channels"/>,
    /// written since #805; the channel selection is locked while a session records, so the list is
    /// complete), or for an older session or an import made before #1158, the distinct channels of the rows after the
    /// batch. Each candidate the batch missed is then looked for newest row first, off the composite
    /// index: a channel that runs to the end of the session, as a late second device does, is found at
    /// once, and the look-ups together never walk the session more than once. A listed channel with no
    /// rows gets no series, as before. This runs on the loader's background thread, and only for a
    /// session larger than the batch.
    /// </para>
    /// </summary>
    private List<SessionChannelInfo> FindChannelsAfterBatch(
        int sessionId,
        IQueryable<DataSample> readableQuery,
        long batchEndTicks,
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> known)
    {
        // A session recorded since #805 lists its channels. The lists are trusted only when this build's
        // session start wrote them, which writes a row for every device that records
        // (SessionDeviceMetadata.ListsEveryDevice), and when they name the device of every channel in
        // the batch. An earlier build wrote no row for a device with a blank serial, so its lists can
        // leave out a whole board (#938 review). Otherwise, and for an older session or an import made before #1158,
        // the candidates are the distinct channels of the rows from the batch end on. No index covers
        // the channel columns, so that reads each of those rows; asking for the key only keeps it to
        // about 0.15 s per million rows (grouping with the type and colour as well took five times as
        // long).
        var (recorded, listsEveryDevice) = LoadChannelLists(sessionId);
        var listedSerials = recorded.Select(k => k.DeviceSerialNo).ToHashSet(StringComparer.Ordinal);
        var candidates = listsEveryDevice && known.Keys.All(k => listedSerials.Contains(k.deviceSerial))
            ? recorded
            : readableQuery
                .Where(s => s.TimestampTicks >= batchEndTicks)
                .Select(s => new { s.DeviceSerialNo, s.ChannelName })
                .Distinct()
                .AsEnumerable()
                .Select(k => (k.DeviceSerialNo, k.ChannelName))
                .ToList();

        return EdgeRows(readableQuery, candidates.Where(k => !known.ContainsKey(k)), newest: true)
            .Select(row => new SessionChannelInfo(row.ChannelName, row.DeviceSerialNo, row.Type, row.Color!, row.DeviceName))
            .ToList();
    }

    /// <summary>
    /// The channels a session lists, and whether every list was written by a session start that
    /// lists every device (false when the session has none).
    /// </summary>
    private (List<(string DeviceSerialNo, string Name)> Channels, bool ListsEveryDevice) LoadChannelLists(int sessionId)
    {
        try
        {
            using var context = _loggingContext.CreateDbContext();
            var lists = context.SessionDeviceMetadata.AsNoTracking()
                .Where(m => m.LoggingSessionID == sessionId && m.Channels != null)
                .ToList();
            return (
                lists.SelectMany(m => m.ReadChannels().Select(c => (m.DeviceSerialNo ?? string.Empty, c.Name))).ToList(),
                lists.Count > 0 && lists.All(m => m.ListsEveryDevice()));
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to load the recorded channels");
            return ([], false);
        }
    }

    /// <summary>
    /// Reads the sample rows of a query that starts with ChannelName, DeviceSerialNo, TimestampTicks,
    /// Value, and gives the point list for the channel of each row.
    /// <para>
    /// A session load reads up to 300,000 rows of a few channels. Two new strings and a dictionary
    /// lookup for each row were most of the time to open a recording on a phone, and SQLite itself was
    /// a small part (#1136). So this compares the bytes of the two columns with the channels seen
    /// before, and makes strings only for a new channel. The rows of a frame repeat in one order, so
    /// the channel after the last one is nearly always the right one.
    /// </para>
    /// </summary>
    /// <param name="pointsOf">
    /// Gives the point list of a channel (serial, name) at its first row, or null when the caller does
    /// not want the channel.
    /// </param>
    private sealed class SampleRows<TPoints>(Func<string, string, TPoints?> pointsOf) where TPoints : class
    {
        private readonly List<(byte[] Name, byte[] Serial, TPoints? Points)> _seen = [];
        private int _next;

        public TPoints? Read(SqliteDataReader reader, out long ticks, out double value)
        {
            var row = reader.Handle!;
            ticks = raw.sqlite3_column_int64(row, 2);
            value = raw.sqlite3_column_double(row, 3);
            var name = raw.sqlite3_column_blob(row, 0);
            var serial = raw.sqlite3_column_blob(row, 1);
            for (var i = 0; i < _seen.Count; i++)
            {
                if (_next == _seen.Count) { _next = 0; }
                var seen = _seen[_next++];
                if (name.SequenceEqual(seen.Name) && serial.SequenceEqual(seen.Serial)) { return seen.Points; }
            }

            byte[] nameBytes = name.ToArray(), serialBytes = serial.ToArray();
            var points = pointsOf(reader.GetString(1), reader.GetString(0));
            _seen.Add((nameBytes, serialBytes, points));
            _next = _seen.Count;
            return points;
        }
    }

    /// <summary>One sample row as <see cref="EdgeRows"/> reads it.</summary>
    private sealed record EdgeRow(
        string ChannelName, string DeviceSerialNo, ChannelType Type, string? Color, string? DeviceName,
        long TimestampTicks, double Value);

    /// <summary>
    /// The newest (or, when <paramref name="newest"/> is false, the oldest) row of each channel in
    /// <paramref name="keys"/> that has a row in <paramref name="samples"/>, off the composite index.
    /// Each query asks for the first row, in that direction, of any channel still missing. The row
    /// each other missing channel wants comes at or after it in the walk, so the next query starts
    /// there, and the queries together walk the session once at most. A channel with no row costs
    /// that one walk.
    /// </summary>
    private static List<EdgeRow> EdgeRows(
        IQueryable<DataSample> samples, IEnumerable<(string deviceSerial, string channelName)> keys, bool newest)
    {
        // One key string per channel, so one query can ask for all of them. A device serial holds no
        // line break, so two channels cannot make the same key.
        var missing = keys.Select(k => k.deviceSerial + "\n" + k.channelName).ToHashSet(StringComparer.Ordinal);
        var found = new List<EdgeRow>();
        var bound = newest ? MAX_READABLE_TICKS : MIN_READABLE_TICKS;
        while (missing.Count > 0)
        {
            var wanted = missing.ToList();
            var matching = samples.Where(s => wanted.Contains(s.DeviceSerialNo + "\n" + s.ChannelName));
            var ordered = newest
                ? matching.Where(s => s.TimestampTicks <= bound).OrderByDescending(s => s.TimestampTicks)
                : matching.Where(s => s.TimestampTicks >= bound).OrderBy(s => s.TimestampTicks);
            var row = ordered
                // The same nullable reads as the batch, for the same reason (#231).
                .Select(s => new
                {
                    s.ChannelName,
                    s.DeviceSerialNo,
                    s.Type,
                    Color = s.TimestampTicks >= MIN_READABLE_TICKS ? s.Color : null,
                    DeviceName = s.TimestampTicks >= MIN_READABLE_TICKS ? s.DeviceName : null,
                    s.TimestampTicks,
                    s.Value
                })
                .FirstOrDefault();
            if (row is null || !missing.Remove(row.DeviceSerialNo + "\n" + row.ChannelName))
            {
                break;
            }

            found.Add(new EdgeRow(
                row.ChannelName, row.DeviceSerialNo, row.Type, row.Color, row.DeviceName, row.TimestampTicks, row.Value));
            bound = row.TimestampTicks;
        }

        return found;
    }

    /// <summary>
    /// The lowest (or, <paramref name="descending"/>, the highest) <c>TimestampTicks</c> in
    /// <paramref name="samples"/>, or null when it is empty.
    /// </summary>
    /// <remarks>
    /// Ordered-and-take-one rather than <c>MIN</c>/<c>MAX</c>, because that is the form SQLite is
    /// certain to answer off <c>IX_Samples_LoggingSessionID_TimestampTicks</c> without walking the
    /// session — it walks the index from whichever end is asked for and stops at the first row. The
    /// aggregate form only avoids the walk when SQLite's min/max optimization applies, which the
    /// session filter is not guaranteed to leave available.
    /// </remarks>
    private static long? FirstTicks(IQueryable<DataSample> samples, bool descending) =>
        (descending
            ? samples.OrderByDescending(s => s.TimestampTicks)
            : samples.OrderBy(s => s.TimestampTicks))
        .Select(s => (long?)s.TimestampTicks)
        .FirstOrDefault();

    /// <summary>
    /// Fills in the device name of each channel whose rows do not store it, from the session's
    /// <see cref="SessionDeviceMetadata"/> row for its serial. Since #994 a recorded sample of a
    /// device with a serial stores no device name. A row that stores one (an older session, an
    /// import, a device with no serial) keeps its own. When the session has no metadata either, the
    /// legend labels the device by its serial.
    /// </summary>
    private List<SessionChannelInfo> WithSessionDeviceNames(int sessionId, List<SessionChannelInfo> channels)
    {
        if (channels.TrueForAll(c => !string.IsNullOrEmpty(c.DeviceName)))
        {
            return channels;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var context = _loggingContext.CreateDbContext();
            foreach (var metadata in context.SessionDeviceMetadata.AsNoTracking()
                         .Where(m => m.LoggingSessionID == sessionId && m.DeviceName != "")
                         .Select(m => new { m.DeviceSerialNo, m.DeviceName })
                         .ToList())
            {
                names.TryAdd(metadata.DeviceSerialNo ?? string.Empty, metadata.DeviceName);
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to load the stored device names");
        }

        return channels.ConvertAll(c =>
            string.IsNullOrEmpty(c.DeviceName) && names.TryGetValue(c.DeviceSerialNo, out var name)
                ? c with { DeviceName = name }
                : c);
    }

    /// <summary>
    /// Collapses duplicate (device serial, channel name) rows to a single entry,
    /// keeping the first occurrence, and orders the result by hardware place
    /// (<see cref="ChannelOrder.ByRecordedPlace"/>, #1038): a renamed AI0 stays first.
    /// A session can contain several samples for one channel at a single timestamp
    /// (duplicate device messages, SD imports without reconstructable timestamps);
    /// series and legend construction require exactly one entry per channel.
    /// </summary>
    /// <param name="rows">Channel rows discovered from a session's samples.</param>
    /// <param name="recorded">
    /// The session's channel lists (<see cref="LoadRecordedChannels"/>), which give the input of each
    /// name. Without one, a channel takes the natural order of its name.
    /// </param>
    /// <returns>One entry per (device serial, channel name), in hardware order.</returns>
    internal static List<SessionChannelInfo> DeduplicateChannelInfo(
        IEnumerable<SessionChannelInfo> rows,
        IReadOnlyDictionary<(string DeviceSerialNo, string Name), RecordedChannel>? recorded = null)
    {
        return ChannelOrder.ByRecordedPlace(
                rows.DistinctBy(r => (r.DeviceSerialNo, r.ChannelName)),
                r => r.Type,
                r => recorded?.GetValueOrDefault((r.DeviceSerialNo, r.ChannelName))?.Input,
                r => r.ChannelName)
            .ToList();
    }
    #endregion

    #region Full-range sampled load
    /// <summary>The points of a session that is larger than the initial batch.</summary>
    /// <param name="Points">One point list for each channel.</param>
    /// <param name="FirstTime">
    /// The time of X = 0, or null when all samples have one time. Then <paramref name="Points"/> has the
    /// lowest and the highest value of each channel.
    /// </param>
    /// <param name="Coverage">What the seeks read, for <see cref="LoggedPlotGaps.Find"/>.</param>
    internal sealed record FullRange(
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> Points,
        DateTime? FirstTime,
        SeekCoverage? Coverage);

    /// <summary>
    /// Reads points from the full time range of a session of which <see cref="LoadInitialSession"/> read
    /// only the start: samples at even distances, or the lowest and the highest value of each channel
    /// when all samples have one time. The initial batch can miss the extremes of such a session.
    /// </summary>
    internal FullRange LoadFullRange(
        int sessionId, IReadOnlyCollection<(string deviceSerial, string channelName)> channels)
    {
        var points = channels.ToDictionary(key => key, _ => new List<DataPoint>());
        var firstTime = LoadSampledData(sessionId, points.Count, points, out var coverage);
        return firstTime is null
            ? new FullRange(LoadSingleTickValueSpread(_loggingContext, sessionId, [.. channels]), null, coverage)
            : new FullRange(points, firstTime, coverage);
    }

    /// <summary>
    /// Loads a uniformly sampled subset of data covering the full time range
    /// using targeted index seeks. Instead of reading all N million rows,
    /// divides the time range into <see cref="SAMPLED_POINTS_PER_CHANNEL"/> segments and
    /// seeks to each segment boundary via the composite index. Each seek
    /// reads one batch of interleaved channel data (~channelCount rows).
    /// Result: 3000 or more points per channel in less than 1 s, whatever the size of the session (#1136).
    /// <para>
    /// Samples outside <see cref="MIN_READABLE_TICKS"/>..<see cref="MAX_READABLE_TICKS"/> are excluded
    /// from both the bounds query and the seeks, the same skip <see cref="LoadInitialSession"/> applies
    /// (#237). Nothing is logged here: both callers run Phase 1 on the session first, and it has already
    /// named it.
    /// </para>
    /// </summary>
    /// <param name="sessionId">The session to load.</param>
    /// <param name="channelCount">Number of channels, used to size each seek batch.</param>
    /// <param name="localPoints">Pre-seeded (one entry per channel key) point lists to fill.</param>
    /// <returns>The session's first readable timestamp, or null when the session has no usable time range.</returns>
    public DateTime? LoadSampledData(
        int sessionId,
        int channelCount,
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> localPoints) =>
        LoadSampledData(sessionId, channelCount, localPoints, out _);

    internal DateTime? LoadSampledData(
        int sessionId,
        int channelCount,
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> localPoints,
        out SeekCoverage? coverage)
    {
        coverage = null;
        using var context = _loggingContext.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();

        // As in LoadInitialSession: all of a session that a delete removes, or nothing (#1138).
        using var snapshot = TryBeginSessionSnapshot(connection, sessionId);
        if (snapshot is null)
        {
            return null;
        }

        using (var chunked = ChunkedSession.TryOpen(connection, sessionId))
        {
            if (chunked is not null) { return LoadSampledData(chunked, localPoints, out coverage); }
        }

        // Get time bounds via index (instant). Bounding both ends by the readable range is what keeps
        // `new DateTime(minTicks)` below from throwing, and it also settles the seek arithmetic: with
        // minTicks and maxTicks both inside the DateTime range, `minTicks + i * tickStep` stays below
        // maxTicks by construction and cannot leave `long`.
        //
        // Two subqueries, not MIN() and MAX() in one SELECT: SQLite reads a lone MIN or MAX as one
        // index lookup, but the pair scans every sample of the session. On a 10-minute 16-channel
        // session (9.6 million rows) the pair took 1.2 to 2.7 s, most of the time to open it (#1136).
        long minTicks, maxTicks;
        using (var boundsCmd = connection.CreateCommand())
        {
            boundsCmd.CommandText = @"
                SELECT
                    (SELECT MIN(TimestampTicks) FROM Samples
                     WHERE LoggingSessionID = @id AND TimestampTicks BETWEEN @minReadable AND @maxReadable),
                    (SELECT MAX(TimestampTicks) FROM Samples
                     WHERE LoggingSessionID = @id AND TimestampTicks BETWEEN @minReadable AND @maxReadable)";
            AddParameter(boundsCmd, "@id", sessionId);
            AddParameter(boundsCmd, "@minReadable", MIN_READABLE_TICKS);
            AddParameter(boundsCmd, "@maxReadable", MAX_READABLE_TICKS);

            using var reader = boundsCmd.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0))
            {
                return null;
            }

            minTicks = reader.GetInt64(0);
            maxTicks = reader.GetInt64(1);
        }

        if (minTicks >= maxTicks)
        {
            return null;
        }

        var localFirstTime = new DateTime(minTicks);
        var tickStep = Math.Max(1, (maxTicks - minTicks) / SAMPLED_POINTS_PER_CHANNEL);
        // At least two rows per channel. That gives each channel a sample only when the devices have
        // similar rates; TopUpUnderSampledChannels below adds rows for a slow device (#945).
        var batchSize = Math.Max(channelCount * 2, 100);

        // Prepared statement for repeated seeks. Only the upper end of the readable range is restated:
        // @t never falls below minTicks, which the bounds query has already put inside the range, so a
        // row below it cannot come back — but a row above it can, since the seek is open-ended.
        using var seekCmd = connection.CreateCommand();
        seekCmd.CommandText = @"
            SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value
            FROM Samples
            WHERE LoggingSessionID = @id
              AND TimestampTicks >= @t
              AND TimestampTicks <= @maxReadable
            ORDER BY TimestampTicks
            LIMIT @limit";

        AddParameter(seekCmd, "@id", sessionId);
        var seekTParam = AddParameter(seekCmd, "@t", minTicks);
        AddParameter(seekCmd, "@maxReadable", MAX_READABLE_TICKS);
        AddParameter(seekCmd, "@limit", batchSize);

        seekCmd.Prepare();

        var rows = new SampleRows<List<DataPoint>>((deviceSerial, channelName) => localPoints.GetValueOrDefault((deviceSerial, channelName)));

        // Use <= so the final iteration (i == SAMPLED_POINTS_PER_CHANNEL)
        // seeks at maxTicks, ensuring the session tail is always included
        long SeekAt(int i) => i < SAMPLED_POINTS_PER_CHANNEL ? minTicks + i * tickStep
            : i == SAMPLED_POINTS_PER_CHANNEL ? maxTicks
            : maxTicks + 1;
        coverage = new SeekCoverage(batchSize, minTicks);
        for (var i = 0; i <= SAMPLED_POINTS_PER_CHANNEL; i++)
        {
            var seekTimestamp = SeekAt(i);
            seekTParam.Value = seekTimestamp;

            using var reader = (SqliteDataReader)seekCmd.ExecuteReader();
            var rowsRead = 0;
            var lastTicks = seekTimestamp;
            while (reader.Read())
            {
                var points = rows.Read(reader, out lastTicks, out var value);
                rowsRead++;

                // Overlapping batches read some rows twice. Keep one point for each timestamp.
                var deltaTime = (lastTicks - minTicks) / 10000.0;
                if (points is not null && (points.Count == 0 || deltaTime > points[^1].X))
                {
                    points.Add(new DataPoint(deltaTime, value));
                }
            }

            coverage.Record(rowsRead, lastTicks, SeekAt(i + 1));
        }

        if (!coverage.ReadEveryRow)
        {
            TopUpUnderSampledChannels(
                connection, sessionId, minTicks, maxTicks, minTicks, localPoints, SAMPLED_POINTS_PER_CHANNEL, TopUpBudget);
        }

        // A sparse channel, such as a late device with a few rows, can fall between every seek window
        // and get no point here, although Phase 1 found it (#938 review). A line needs two points, so
        // each channel with fewer than two gets its oldest and newest rows.
        var sparse = localPoints.Where(kv => kv.Value.Count < 2).Select(kv => kv.Key).ToList();
        if (sparse.Count > 0)
        {
            var readable = context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == sessionId
                && s.TimestampTicks >= MIN_READABLE_TICKS && s.TimestampTicks <= MAX_READABLE_TICKS);
            foreach (var row in EdgeRows(readable, sparse, newest: false))
            {
                var points = localPoints[(row.DeviceSerialNo, row.ChannelName)];
                var point = new DataPoint((row.TimestampTicks - minTicks) / 10000.0, row.Value);
                if (points.Count == 0 || point.X < points[0].X)
                {
                    points.Insert(0, point);
                }
            }

            foreach (var row in EdgeRows(readable, sparse, newest: true))
            {
                var points = localPoints[(row.DeviceSerialNo, row.ChannelName)];
                var point = new DataPoint((row.TimestampTicks - minTicks) / 10000.0, row.Value);
                if (point.X > points[^1].X)
                {
                    points.Add(point);
                }
            }
        }

        return localFirstTime;
    }

    /// <summary>
    /// The most samples of a chunked recording that its first picture reads in full: about 0.1 s on a
    /// desktop and 0.2 s on a phone.
    /// </summary>
    private const long MAX_DECODED_FOR_FIRST_PICTURE = 16_000_000;

    /// <summary>
    /// The full-range picture of a recording of <see cref="SampleChunkStore"/>: the lowest and the highest of each part of the time range, or for
    /// a long one the first, lowest, highest and last sample of each chunk, which is about one second.
    /// </summary>
    internal static DateTime? LoadSampledData(
        ChunkedSession chunked, Dictionary<(string deviceSerial, string channelName), List<DataPoint>> localPoints,
        out SeekCoverage? coverage, long maxDecoded = MAX_DECODED_FOR_FIRST_PICTURE)
    {
        coverage = null;
        long first = chunked.FirstTicks, last = chunked.LastTicks;
        if (first >= last) { return null; }

        // The points are not all samples, so a step between two of them is not a gap in the recording.
        coverage = new SeekCoverage(0, first);
        coverage.Record(1, first, last + 1);
        if (chunked.Rows <= maxDecoded)
        {
            var envelope = ReadEnvelope(
                chunked, first, last, first, localPoints.ToDictionary(channel => channel.Key, _ => false),
                new Dictionary<string, int>(), SAMPLED_POINTS_PER_CHANNEL / 2, CancellationToken.None);
            foreach (var (key, points) in envelope.Points) { localPoints[key].AddRange(points); }
        }
        else
        {
            // Two samples can have one time, and two chunks one range of time, so the order is known only when all are here.
            // One sample can be more than one of the four.
            foreach (var channel in chunked.ReadSummaries().GroupBy(part => KeyOf(chunked.Channels[part.Channel]), part => part.Summary))
            {
                if (!localPoints.TryGetValue(channel.Key, out var points)) { continue; }
                points.AddRange(channel
                    .SelectMany(summary => new[] { summary.First, summary.Min, summary.Max, summary.Last })
                    .Distinct()
                    .OrderBy(sample => sample.Ticks)
                    .Select(sample => new DataPoint((sample.Ticks - first) / 10000.0, sample.Value)));
            }
        }

        return new DateTime(first);
    }

    /// <summary>
    /// Reads every sample of a session and gives, for each channel, the lowest and the highest of each of
    /// <paramref name="parts"/> parts of the time range, and the gaps. <see cref="LoadSampledData"/> is
    /// fast because it leaves rows out (97% of a 10-minute 16-channel session), so a pulse of one sample
    /// is mostly not in it. A viewer shows that picture first and this one after it.
    /// </summary>
    /// <param name="session">The session to read.</param>
    /// <param name="firstTime">The time of X = 0, which <see cref="LoadSampledData"/> returned.</param>
    /// <param name="holdsValue">The channels to read, and whether the line of each holds its value (digital).</param>
    /// <param name="parts">The number of parts of the time range.</param>
    /// <param name="cancellationToken">Stops the read, which takes some seconds for a long session.</param>
    /// <returns>Null when the database does not hold this recording any more (<see cref="IsStillStored"/>).</returns>
    internal SampleEnvelope? LoadEnvelope(
        LoggingSession session, DateTime firstTime,
        IReadOnlyDictionary<(string deviceSerial, string channelName), bool> holdsValue, int parts,
        CancellationToken cancellationToken)
    {
        var rates = LoadSessionDeviceFrequency(session.ID);
        using var context = _loggingContext.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        using var snapshot = TryBeginSessionSnapshot(connection, session.ID);
        if (snapshot is null) { return null; }

        var lastTicks = SampleChunkStore.ReadTotals(connection, session.ID).TryGetValue(session.ID, out var chunked)
            ? chunked.LastTicks
            : FirstTicks(context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == session.ID
                && s.TimestampTicks >= MIN_READABLE_TICKS && s.TimestampTicks <= MAX_READABLE_TICKS), descending: true);
        if (lastTicks is null) { return null; }

        var envelope = ReadEnvelope(connection, session.ID, firstTime.Ticks, lastTicks.Value,
            firstTime.Ticks, holdsValue, rates, parts, cancellationToken);
        return IsStillStored(session) ? envelope : null;
    }

    /// <summary>
    /// The read of <see cref="LoadEnvelope"/> for a part of a session, for a caller that has no connection of its own.
    /// The times are those of the X axis, with <paramref name="firstTime"/> at 0; for the rest see
    /// <see cref="ReadEnvelope(DbConnection, int, long, long, long, IReadOnlyDictionary{ValueTuple{string, string}, bool}, IReadOnlyDictionary{string, int}, int, CancellationToken, double, double)"/>.
    /// </summary>
    /// <returns>Null when the database does not hold this recording any more (<see cref="IsStillStored"/>).</returns>
    internal SampleEnvelope? LoadRange(
        LoggingSession session, DateTime firstTime, double from, double to,
        IReadOnlyDictionary<(string deviceSerial, string channelName), bool> holdsValue, int parts,
        double visibleFrom, double visibleTo, CancellationToken cancellationToken)
    {
        var rates = LoadSessionDeviceFrequency(session.ID);
        using var context = _loggingContext.CreateDbContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        var range = ReadEnvelope(connection, session.ID, firstTime.Ticks + (long)Math.Floor(from * 10000.0),
            firstTime.Ticks + (long)Math.Ceiling(to * 10000.0), firstTime.Ticks, holdsValue, rates, parts, cancellationToken,
            visibleFrom, visibleTo);
        return IsStillStored(session) ? range : null;
    }

    /// <summary>
    /// The read of <see cref="LoadEnvelope"/> for a part of a session, from <paramref name="fromTicks"/>
    /// to <paramref name="toTicks"/> (included). About 0.3 s for a million rows on a desktop. It holds
    /// only the reduced points in memory. A zoom also reads a little next to the visible range, for the ends
    /// of the line. The samples outside <paramref name="visibleFrom"/> to <paramref name="visibleTo"/> on the
    /// X axis have parts of their own, so a pulse there does not hide a lower one in the visible range, and
    /// they are not in the means.
    /// </summary>
    internal static SampleEnvelope ReadEnvelope(
        DbConnection connection, int sessionId, long fromTicks, long toTicks, long originTicks,
        IReadOnlyDictionary<(string deviceSerial, string channelName), bool> holdsValue,
        IReadOnlyDictionary<string, int> rates, int parts, CancellationToken cancellationToken,
        double visibleFrom = double.NegativeInfinity, double visibleTo = double.PositiveInfinity)
    {
        fromTicks = Math.Max(fromTicks, MIN_READABLE_TICKS);
        toTicks = Math.Min(toTicks, MAX_READABLE_TICKS);
        using var snapshot = BeginSnapshot(connection);
        using (var chunked = ChunkedSession.TryOpen(connection, sessionId))
        {
            if (chunked is not null)
            {
                return ReadEnvelope(
                    chunked, fromTicks, toTicks, originTicks, holdsValue, rates, parts, cancellationToken, visibleFrom, visibleTo);
            }
        }

        var envelopes = EnvelopesOf(holdsValue, rates);
        var parting = new Parts(fromTicks, toTicks, originTicks, parts, visibleFrom, visibleTo);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value
            FROM Samples
            WHERE LoggingSessionID = @id
              AND TimestampTicks BETWEEN @from AND @to
            ORDER BY TimestampTicks";
        AddParameter(command, "@id", sessionId);
        AddParameter(command, "@from", fromTicks);
        AddParameter(command, "@to", toTicks);

        using (var reader = (SqliteDataReader)command.ExecuteReader())
        {
            var rows = new SampleRows<ChannelEnvelope>((deviceSerial, channelName) => envelopes.GetValueOrDefault((deviceSerial, channelName)));
            for (var n = 0; reader.Read(); n++)
            {
                if (n % 1024 == 0) { cancellationToken.ThrowIfCancellationRequested(); }

                var channel = rows.Read(reader, out var ticks, out var value);
                if (channel is not null) { parting.Add(channel, ticks, value); }
            }
        }

        return Finish(envelopes);
    }

    /// <summary>The envelope of a recording of <see cref="SampleChunkStore"/>, with one thread for each channel.</summary>
    private static SampleEnvelope ReadEnvelope(
        ChunkedSession chunked, long fromTicks, long toTicks, long originTicks,
        IReadOnlyDictionary<(string deviceSerial, string channelName), bool> holdsValue,
        IReadOnlyDictionary<string, int> rates, int parts, CancellationToken cancellationToken,
        double visibleFrom = double.NegativeInfinity, double visibleTo = double.PositiveInfinity)
    {
        var envelopes = EnvelopesOf(holdsValue, rates);
        var parting = new Parts(fromTicks, toTicks, originTicks, parts, visibleFrom, visibleTo);
        var ofChannel = chunked.Channels.Select(channel => envelopes.GetValueOrDefault(KeyOf(channel))).ToArray();

        // Two channels with one key (a colour that changed, say) are one line, so their samples must come in
        // one time order. So must those of a device whose clock went back.
        if (chunked.HasColumnsInOrder() && chunked.Channels.DistinctBy(KeyOf).Count() == ofChannel.Length)
        {
            chunked.ReadColumns(fromTicks, toTicks, (channel, ticks, values) =>
            {
                if (ofChannel[channel] is not { } envelope) { return; }
                for (var i = 0; i < ticks.Length; i++) { parting.Add(envelope, ticks[i], values[i]); }
            }, cancellationToken);
            return Finish(envelopes);
        }

        var rows = chunked.ReadRows(fromTicks, toTicks);
        for (var n = 0; rows.Read(); n++)
        {
            if (n % 1024 == 0) { cancellationToken.ThrowIfCancellationRequested(); }
            if (ofChannel[rows.Channel] is { } envelope) { parting.Add(envelope, rows.Ticks, rows.Value); }
        }

        return Finish(envelopes);
    }

    private static Dictionary<(string deviceSerial, string channelName), ChannelEnvelope> EnvelopesOf(
        IReadOnlyDictionary<(string deviceSerial, string channelName), bool> holdsValue, IReadOnlyDictionary<string, int> rates) =>
        holdsValue.ToDictionary(channel => channel.Key, channel => new ChannelEnvelope(
            channel.Value, rates.TryGetValue(channel.Key.deviceSerial, out var hz) && hz > 0 ? new(hz) : null));

    private static SampleEnvelope Finish(Dictionary<(string deviceSerial, string channelName), ChannelEnvelope> envelopes)
    {
        var gaps = new LoggedPlotGaps();
        return new SampleEnvelope(
            envelopes.ToDictionary(channel => channel.Key, channel => channel.Value.Finish(gaps, channel.Key)), gaps,
            envelopes.ToDictionary(channel => channel.Key, channel => channel.Value.Means));
    }

    /// <summary>Gives each sample to its part of the time range.</summary>
    private readonly struct Parts(long fromTicks, long toTicks, long originTicks, int parts, double visibleFrom, double visibleTo)
    {
        private readonly long _partTicks = Math.Max(1, (toTicks - fromTicks) / parts + 1);

        public void Add(ChannelEnvelope channel, long ticks, double value)
        {
            var x = (ticks - originTicks) / 10000.0;
            var side = x < visibleFrom ? 0 : x > visibleTo ? 2 : 1;
            channel.Add((ticks - fromTicks) / _partTicks * 3 + side, new DataPoint(x, value), isInMean: side == 1);
        }
    }

    /// <summary>What a read of every sample gives: the reduced line of each channel, the gaps, and the mean
    /// of each part. The mean of the reduced line itself is wrong: one pulse in 200 samples is half of the
    /// two points that stand for them.</summary>
    internal sealed record SampleEnvelope(
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> Points, LoggedPlotGaps Gaps,
        Dictionary<(string deviceSerial, string channelName), List<PartMean>> Means);

    /// <summary>The reduced line of one channel while <see cref="ReadEnvelope"/> reads its samples.</summary>
    private sealed class ChannelEnvelope(bool holdsValue, LoggedPlotGaps.Finder? gapFinder)
    {
        private readonly List<DataPoint> _points = [];
        private MinMaxBucket _bucket;
        private PartMean _mean;
        private long _part = -1;
        private DataPoint _last;

        public List<PartMean> Means { get; } = [];

        public void Add(long part, DataPoint point, bool isInMean)
        {
            if (_part < 0)
            {
                // The line starts and ends at the first and the last sample, not at an extreme near them.
                _points.Add(point);
            }
            else
            {
                gapFinder?.Add(_last.X, point.X);
            }

            if (part != _part)
            {
                MoveBucket();
                _part = part;
            }

            _bucket.Add(point);
            if (isInMean) { _mean.Add(point); }
            _last = point;
        }

        public List<DataPoint> Finish(LoggedPlotGaps gaps, (string deviceSerial, string channelName) key)
        {
            gapFinder?.Finish(gaps, key);
            MoveBucket();
            if (_points.Count > 0 && _last.X > _points[^1].X) { _points.Add(_last); }
            return _points;
        }

        private void MoveBucket()
        {
            _bucket.MoveTo(_points, holdsValue);
            if (_mean.Count > 0) { Means.Add(_mean); }
            _mean = default;
            // The first sample can be an extreme of the first part too.
            if (_points.Count > 1 && _points[1].Equals(_points[0])) { _points.RemoveAt(1); }
        }
    }

    /// <summary>
    /// Adds rows to each channel that the shared seeks gave fewer than half of
    /// <paramref name="segments"/> points (#945). The shared seeks read a fixed number of rows of
    /// all devices together, so a slow device next to a fast one gets only its share of them: about
    /// 19 points for a 1 Hz device next to 16 channels at 1000 Hz.
    /// <para>
    /// The range from <paramref name="fromTicks"/> to <paramref name="toTicks"/> is cut into
    /// <paramref name="segments"/> parts. In each part, one query for each device reads the first
    /// row of each of its channels, off the composite index, and stops at the end of the part. No
    /// index covers the channel columns, so each query reads the rows of the other devices on its
    /// way; the queries of one device together read the range once at most. The parts are read in an order that spreads
    /// them over the whole range (bit-reversed), so that when <paramref name="budget"/> runs out the
    /// rows found so far still cover the range. The points of the other channels do not change.
    /// </para>
    /// <para>
    /// The callers do not call it when <see cref="SeekCoverage"/> tells them that the shared seeks
    /// read every row of the range (a deep zoom, or a short session).
    /// </para>
    /// </summary>
    /// <param name="connection">An open connection to the logging database.</param>
    /// <param name="sessionId">The session to read.</param>
    /// <param name="fromTicks">The start of the range.</param>
    /// <param name="toTicks">The end of the range, included.</param>
    /// <param name="originTicks">The time of X = 0.</param>
    /// <param name="points">The point lists from the shared seeks; the under-sampled ones get the new rows, in time order.</param>
    /// <param name="segments">The number of parts, which is also the target number of points of a channel.</param>
    /// <param name="budget">The longest time to read for.</param>
    /// <param name="cancellationToken">Stops the reads early; the rows found so far are kept.</param>
    internal static void TopUpUnderSampledChannels(
        DbConnection connection,
        int sessionId,
        long fromTicks,
        long toTicks,
        long originTicks,
        Dictionary<(string deviceSerial, string channelName), List<DataPoint>> points,
        int segments,
        TimeSpan budget,
        CancellationToken cancellationToken = default)
    {
        var wanted = points.Where(kv => kv.Value.Count < segments / 2).Select(kv => kv.Key).ToList();
        fromTicks = Math.Max(fromTicks, MIN_READABLE_TICKS);
        toTicks = Math.Min(toTicks, MAX_READABLE_TICKS - 1);

        // One query per device: the channels of one device share their timestamps, so the first rows
        // of a part are one row of each of them. A query over two devices could fill its row limit
        // with the faster one.
        var queries = wanted
            .GroupBy(k => k.deviceSerial, StringComparer.Ordinal)
            .Select(device => DeviceQuery(connection, sessionId, device.Key, device.Select(k => k.channelName).ToList()))
            .ToList();
        var found = wanted.ToDictionary(k => k, _ => new List<DataPoint>());
        var step = Math.Max(1, (toTicks - fromTicks) / segments);
        var bits = 0;
        while ((1 << bits) < segments)
        {
            bits++;
        }

        var clock = Stopwatch.StartNew();
        try
        {
            for (var n = 0; n < 1 << bits && clock.Elapsed < budget && !cancellationToken.IsCancellationRequested; n++)
            {
                // A range shorter than the number of parts has a step of one tick, so its last parts
                // start after the range.
                var part = ReverseBits(n, bits);
                var partStart = fromTicks + part * step;
                if (part >= segments || partStart > toTicks)
                {
                    continue;
                }

                var partEnd = part == segments - 1 ? toTicks + 1 : Math.Min(toTicks + 1, partStart + step);
                foreach (var (command, from, to) in queries)
                {
                    from.Value = partStart;
                    to.Value = partEnd;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        found[(reader.GetString(1), reader.GetString(0))]
                            .Add(new DataPoint((reader.GetInt64(2) - originTicks) / 10000.0, reader.GetDouble(3)));
                    }
                }
            }
        }
        finally
        {
            foreach (var (command, _, _) in queries)
            {
                command.Dispose();
            }
        }

        foreach (var (key, rows) in found)
        {
            if (rows.Count == 0)
            {
                continue;
            }

            // In time order, and one point per timestamp: a shared seek can have read the same row.
            var merged = points[key].Concat(rows).OrderBy(p => p.X).ToList();
            points[key].Clear();
            foreach (var point in merged)
            {
                if (points[key].Count == 0 || point.X > points[key][^1].X)
                {
                    points[key].Add(point);
                }
            }
        }
    }

    /// <summary>
    /// The prepared query of <see cref="TopUpUnderSampledChannels"/> for one device: the first rows of
    /// <paramref name="channelNames"/> from <c>@from</c> on and before <c>@to</c>, one for each channel.
    /// </summary>
    private static (DbCommand Command, DbParameter From, DbParameter To) DeviceQuery(
        DbConnection connection, int sessionId, string deviceSerial, List<string> channelNames)
    {
        var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT ChannelName, DeviceSerialNo, TimestampTicks, Value
            FROM Samples
            WHERE LoggingSessionID = @id
              AND TimestampTicks >= @from
              AND TimestampTicks < @to
              AND DeviceSerialNo = @serial
              AND ChannelName IN ({string.Join(", ", channelNames.Select((_, i) => $"@c{i}"))})
            ORDER BY TimestampTicks
            LIMIT @limit";
        AddParameter(command, "@id", sessionId);
        var from = AddParameter(command, "@from", 0L);
        var to = AddParameter(command, "@to", 0L);
        AddParameter(command, "@serial", deviceSerial);
        AddParameter(command, "@limit", channelNames.Count);
        for (var i = 0; i < channelNames.Count; i++)
        {
            AddParameter(command, $"@c{i}", channelNames[i]);
        }

        command.Prepare();
        return (command, from, to);
    }

    /// <summary>
    /// Tells whether a series of shared seeks read every row of its range (#957 review). A seek reads
    /// up to its row limit from its position on, in timestamp order. When it reads fewer rows than the
    /// limit, it read every row to the end of the range. When it reads the limit, it read every row
    /// before its last timestamp, and the rows from the next seek position on belong to the next seek.
    /// So rows stay unread only when a seek reads the limit and its last row comes before the next seek
    /// position. A point count cannot tell this: a long gap with no rows lowers every count.
    /// </summary>
    /// <param name="limit">The row limit of each seek.</param>
    /// <param name="originTicks">Session time origin for recording unread ranges in plot milliseconds.</param>
    internal sealed class SeekCoverage(int limit, long originTicks = 0)
    {
        private readonly List<(double Start, double End)> _unread = [];

        /// <summary>Whether a pair can establish a sample period. Advance in timestamp order.</summary>
        internal bool ReadThrough(double left, double right, ref int index)
        {
            while (index < _unread.Count && _unread[index].End <= left) { index++; }
            return index == _unread.Count || _unread[index].Start >= right;
        }

        /// <summary>True if any uninterrupted stretch between consecutive channel timestamps
        /// was read in full and exceeds the expected gap tolerance. Scan forward once per channel.
        /// An interval left unread by a capped seek is never evidence of missing samples.</summary>
        internal bool ObservedGap(double left, double right, double threshold, ref int index)
        {
            while (index < _unread.Count && _unread[index].Start < right)
            {
                var (start, end) = _unread[index];
                if (start - left > threshold) { return true; }
                if (end >= right) { return false; }
                left = Math.Max(left, end);
                index++;
            }
            return right - left > threshold;
        }

        /// <summary>True until a seek leaves rows unread.</summary>
        public bool ReadEveryRow => _unread.Count == 0;

        /// <summary>Records one seek.</summary>
        /// <param name="rowsRead">The number of rows that the seek returned.</param>
        /// <param name="lastTicks">The timestamp of the last row that the seek returned.</param>
        /// <param name="nextSeekTicks">The position of the next seek, or the end of the range plus one tick after the last seek.</param>
        public void Record(int rowsRead, long lastTicks, long nextSeekTicks)
        {
            if (rowsRead >= limit && lastTicks < nextSeekTicks)
            {
                _unread.Add(((lastTicks - originTicks) / (double)TimeSpan.TicksPerMillisecond,
                    (nextSeekTicks - originTicks) / (double)TimeSpan.TicksPerMillisecond));
            }
        }
    }

    /// <summary>The lowest <paramref name="bits"/> bits of <paramref name="value"/>, in reverse order.</summary>
    private static int ReverseBits(int value, int bits)
    {
        var result = 0;
        for (var i = 0; i < bits; i++)
        {
            result = (result << 1) | ((value >> i) & 1);
        }

        return result;
    }

    /// <summary>
    /// Binds a named parameter to <paramref name="command"/> and returns it, so the four-line ADO.NET
    /// dance is written once. The return value matters for the one parameter whose value is reassigned
    /// between executions (the seek position).
    /// </summary>
    internal static DbParameter AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    /// <summary>
    /// Builds per-channel value spreads for a session whose samples all share a
    /// single timestamp. Phase 1 caps how many rows it loads, so this aggregates
    /// MIN/MAX over every row in SQL — exact without materializing the rows —
    /// and represents each channel as a two-point vertical segment at delta-time
    /// zero (one point when the value never changes).
    /// <para>
    /// It aggregates over the readable rows only, for the same reason the other two loads read
    /// through that filter (#237). This is the fallback both callers take when
    /// <see cref="LoadSampledData"/> finds no time range, and a skipped row that still contributed
    /// its VALUE here would be back on the plot as a channel's minimum or maximum — skipped on one
    /// path and drawn on another is worse than either answer taken consistently.
    /// </para>
    /// </summary>
    /// <param name="contextFactory">Factory for the logging database context.</param>
    /// <param name="sessionId">The session whose samples are aggregated.</param>
    /// <param name="channelKeys">The channels discovered for the session.</param>
    /// <returns>One point list per requested channel key.</returns>
    internal static Dictionary<(string deviceSerial, string channelName), List<DataPoint>> LoadSingleTickValueSpread(
        IDbContextFactory<LoggingContext> contextFactory,
        int sessionId,
        List<(string deviceSerial, string channelName)> channelKeys)
    {
        var result = new Dictionary<(string deviceSerial, string channelName), List<DataPoint>>();
        foreach (var key in channelKeys)
        {
            result[key] = [];
        }

        using var context = contextFactory.CreateDbContext();
        context.Database.OpenConnection();
        using var snapshot = BeginSnapshot(context.Database.GetDbConnection());
        using (var chunked = ChunkedSession.TryOpen(context.Database.GetDbConnection(), sessionId))
        {
            if (chunked is not null)
            {
                foreach (var channel in chunked.ReadSummaries().GroupBy(part => KeyOf(chunked.Channels[part.Channel]), part => part.Summary))
                {
                    if (result.TryGetValue(channel.Key, out var points)) { AddSpread(points, channel.Min(s => s.Min.Value), channel.Max(s => s.Max.Value)); }
                }

                return result;
            }
        }

        var spreads = context.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == sessionId)
            .Where(s => s.TimestampTicks >= MIN_READABLE_TICKS && s.TimestampTicks <= MAX_READABLE_TICKS)
            .GroupBy(s => new { s.DeviceSerialNo, s.ChannelName })
            .Select(g => new
            {
                g.Key.DeviceSerialNo,
                g.Key.ChannelName,
                MinValue = g.Min(s => s.Value),
                MaxValue = g.Max(s => s.Value)
            })
            .ToList();

        foreach (var spread in spreads)
        {
            if (!result.TryGetValue((spread.DeviceSerialNo, spread.ChannelName), out var points))
            {
                continue;
            }

            AddSpread(points, spread.MinValue, spread.MaxValue);
        }

        return result;

        static void AddSpread(List<DataPoint> points, double min, double max)
        {
            points.Add(new DataPoint(0, min));
            if (max > min) { points.Add(new DataPoint(0, max)); }
        }
    }
    #endregion

    #region Session metadata
    /// <summary>
    /// Loads the device labels a session stored when it started
    /// (<see cref="SessionDeviceMetadata.DeviceLabel"/>, issue #836). Empty for a session recorded
    /// before that column existed and for an import from a device the app does not know; the legend
    /// then makes each label from the stored name and serial.
    /// </summary>
    /// <param name="sessionId">The session whose device labels to load.</param>
    /// <returns>Map of device serial number to its stored label.</returns>
    public Dictionary<string, string> LoadSessionDeviceLabels(int sessionId)
    {
        var result = new Dictionary<string, string>();
        try
        {
            using var context = _loggingContext.CreateDbContext();
            foreach (var entry in context.SessionDeviceMetadata.AsNoTracking()
                         .Where(m => m.LoggingSessionID == sessionId && m.DeviceLabel != null && m.DeviceLabel != "")
                         .Select(m => new { m.DeviceSerialNo, m.DeviceLabel })
                         .ToList())
            {
                result[entry.DeviceSerialNo] = entry.DeviceLabel!;
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to load the stored device labels");
        }
        return result;
    }

    /// <summary>
    /// Loads the channels a session recorded (<see cref="SessionDeviceMetadata.Channels"/>), keyed
    /// by device serial number and recorded name, so the statistics can tell a scaled channel from
    /// one in volts (issue #862). Empty for a session recorded before that column existed and for
    /// an import; their analog values are then taken as volts, as the plot takes them.
    /// </summary>
    /// <param name="sessionId">The session whose recorded channels to load.</param>
    public Dictionary<(string DeviceSerialNo, string Name), RecordedChannel> LoadRecordedChannels(int sessionId)
    {
        var result = new Dictionary<(string, string), RecordedChannel>();
        try
        {
            using var context = _loggingContext.CreateDbContext();
            foreach (var metadata in context.SessionDeviceMetadata.AsNoTracking()
                         .Where(m => m.LoggingSessionID == sessionId && m.Channels != null)
                         .ToList())
            {
                foreach (var channel in metadata.ReadChannels())
                {
                    result.TryAdd((metadata.DeviceSerialNo ?? string.Empty, channel.Name), channel);
                }
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to load the recorded channels");
        }
        return result;
    }

    /// <summary>
    /// Loads per-device sampling frequency for a session from <c>SessionDeviceMetadata</c>.
    /// Returns an empty dictionary for legacy sessions logged before metadata was persisted —
    /// the legend will simply omit the frequency line for those.
    /// </summary>
    /// <param name="sessionId">The session whose device metadata to load.</param>
    /// <returns>Map of device serial number to configured sampling frequency in Hz.</returns>
    public Dictionary<string, int> LoadSessionDeviceFrequency(int sessionId)
    {
        var result = new Dictionary<string, int>();
        try
        {
            using var context = _loggingContext.CreateDbContext();
            var metadata = context.SessionDeviceMetadata.AsNoTracking()
                .Where(m => m.LoggingSessionID == sessionId)
                .Select(m => new { m.DeviceSerialNo, m.SamplingFrequencyHz })
                .ToList();

            foreach (var entry in metadata)
            {
                if (!string.IsNullOrEmpty(entry.DeviceSerialNo))
                {
                    result[entry.DeviceSerialNo] = entry.SamplingFrequencyHz;
                }
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to load SessionDeviceMetadata");
        }
        return result;
    }
    #endregion

    #region Delete
    /// <summary>
    /// Starts a read transaction on the open <paramref name="connection"/>, if it has none. A read that first asks
    /// which store has a recording needs it: <see cref="RecordingConverter"/> can move the recording, and the purge can
    /// remove rows, between the answer and the read.
    /// </summary>
    internal static IDisposable BeginSnapshot(DbConnection connection)
    {
        if (SQLitePCL.raw.sqlite3_get_autocommit(((SqliteConnection)connection).Handle) == 0) { return new Restore(() => { }); }
        using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN";
            begin.ExecuteNonQuery();
        }

        return new Restore(() =>
        {
            try
            {
                using var end = connection.CreateCommand();
                end.CommandText = "ROLLBACK";
                end.ExecuteNonQuery();
            }
            catch (Exception)
            {
                // SQLite already ended it (an error in a read does that). Nothing was written.
            }
        });
    }

    /// <summary>
    /// Starts a read transaction on <paramref name="connection"/> and checks, as its first read, that
    /// session <paramref name="sessionId"/> has its row (and, when <paramref name="recordingId"/> is
    /// given, that the row is that recording). Every read before the result is disposed then sees the
    /// same snapshot. Null when the row is not there: the caller must read nothing (#1138).
    /// </summary>
    /// <remarks>
    /// A delete removes the session row first and the samples later, in batches
    /// (<see cref="DeletedSamplePurge"/>). A read of the samples by ID alone, after the row delete,
    /// can therefore get a part of the session, which an export would save as a complete file (Codex
    /// review of #1138). In a snapshot that has the row, no purge batch has run yet, so every sample is
    /// there. The transaction is a plain <c>BEGIN</c> (deferred: no lock until the first read, and it
    /// never writes), so the caller's commands need no transaction object. Open the connection first,
    /// and dispose the result after the last reader.
    /// </remarks>
    internal static IDisposable? TryBeginSessionSnapshot(DbConnection connection, int sessionId, Guid? recordingId = null)
    {
        var snapshot = BeginSnapshot(connection);
        try
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT RecordingId FROM Sessions WHERE ID = @id";
            AddParameter(check, "@id", sessionId);
            using var reader = check.ExecuteReader();
            if (reader.Read() && (recordingId is null || (!reader.IsDBNull(0) && reader.GetGuid(0) == recordingId)))
            {
                return snapshot;
            }
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }

        snapshot.Dispose();
        return null;
    }

    /// <summary>
    /// Asks for a background removal of deleted sessions' samples (<see cref="DeletedSamplePurge"/>). With
    /// <paramref name="idle"/>, it can also rewrite a database from before #1039. The result completes when
    /// the samples are gone and their space is given back, which waits for a reader. Only tests wait for it.
    /// </summary>
    internal Task WhenDeletedSamplesRemoved(DeletedSamplePurge.IdleStore? idle = null) =>
        DeletedSamplePurge.Request(_loggingContext, _appLogger, idle);

    /// <summary>
    /// Turns foreign keys off on <paramref name="connection"/> until the result is disposed, then puts
    /// back the state it had. With foreign keys on, a <c>Sessions</c> delete cascades into
    /// <c>Samples</c>. The pragma has no effect inside a transaction, so dispose the result after the
    /// transaction, before the pooled connection goes back to the pool.
    /// </summary>
    private static IDisposable ForeignKeysOff(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys";
        var wasOn = command.ExecuteScalar() is long on && on != 0;
        command.CommandText = "PRAGMA foreign_keys = OFF";
        command.ExecuteNonQuery();
        return new Restore(() =>
        {
            using var restore = connection.CreateCommand();
            restore.CommandText = $"PRAGMA foreign_keys = {(wasOn ? "ON" : "OFF")}";
            restore.ExecuteNonQuery();
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    /// Deletes a session: its row and its device metadata in one short transaction, then its samples
    /// in the background (<see cref="DeletedSamplePurge"/>, #1138). On failure the transaction is
    /// rolled back, the error is logged, and the exception is rethrown so the caller can keep the
    /// session's bound UI row instead of silently dropping a row whose data still exists in the
    /// database (#592). The completion timing is always logged.
    /// </summary>
    /// <remarks>
    /// When this returns, no list, plot or export finds the session: each reads by the session row.
    /// The samples stay in the file until the background purge removes them. Removing them here, in
    /// the transaction, took 15 to 18 s for a 10-minute 16-channel session at 1 kHz (9.6 million
    /// rows), and the Logged Data pane waited all that time (#1138). The row delete takes some
    /// milliseconds.
    /// </remarks>
    /// <param name="session">The session to delete.</param>
    /// <exception cref="SessionReplacedException">
    /// The stored row with the session's ID is gone, holds another recording (another
    /// <see cref="LoggingSession.RecordingId"/>), or either side has no identity. Nothing was deleted.
    /// </exception>
    /// <exception cref="SessionNotFinishedException">
    /// The recording has no saved end, and another window is open that can still record it. Nothing was
    /// deleted.
    /// </exception>
    /// <exception cref="Exception">Rethrown when the delete transaction fails.</exception>
    public void DeleteSession(LoggingSession session)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var context = _loggingContext.CreateDbContext();
            var connection = context.Database.GetDbConnection();
            _ = DeletedSamplePurge.StopRewrite(connection.DataSource);
            connection.Open();

            // Off, so that the Sessions delete does not cascade into Samples: that is the slow delete
            // (#1138). Declared before the transaction, so it is disposed after it.
            using var foreignKeys = ForeignKeysOff(connection);
            using var deletion = DeletedRecordings.Begin(connection, session.ID);
            using var transaction = connection.BeginTransaction();

            // The stored row with this ID must still be the recording the caller holds (#680 review).
            // A deleted session's ID goes to the next session, and another writer (a second DAQiFi
            // instance, say) can delete this recording and store a new one at its ID while the
            // confirmation is open; a delete by ID alone would then remove the new recording.
            // RecordingId tells the two apart: a GUID given once, when the row is created. The start
            // does not (second review: two boards' files with the same name get the same start). The
            // read is in the delete's transaction, which takes the write lock at BEGIN, so the row
            // cannot change between this check and the deletes below. A missing identity on either
            // side is never a match (third review): the database gives every inserted row one (the
            // migration's trigger), so a missing one means something unexpected, and a destructive
            // delete does not guess.
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT RecordingId, SampleCount FROM Sessions WHERE ID = @id";
                AddParameter(cmd, "@id", session.ID);
                using var reader = cmd.ExecuteReader();
                var stored = reader.Read() && !reader.IsDBNull(0) ? reader.GetGuid(0) : (Guid?)null;
                if (stored is null || session.RecordingId is null || stored != session.RecordingId)
                {
                    throw new SessionReplacedException(session.ID);
                }

                // A recording has no sample count until its window saved the last sample. Another window
                // can still write to such a row: a delete would lose the rest of its samples, or put
                // them into the next recording that gets the ID.
                if (reader.IsDBNull(1) && DatabaseMigrator.AnotherWindowCanWrite(connection.DataSource))
                {
                    throw new SessionNotFinishedException(session.ID);
                }
            }

            // Before the session row, which is kept while the recording has chunks.
            SampleChunkStore.Delete(connection, session.ID);

            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = @id";
                AddParameter(cmd, "@id", session.ID);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM Sessions WHERE ID = @id";
                AddParameter(cmd, "@id", session.ID);
                cmd.ExecuteNonQuery();
            }

            // The samples go in the background (#1138). The record commits with the row delete, so
            // the purge removes only the samples of a confirmed delete, and goes on after a restart.
            DeletedSamplePurge.RecordPending(connection, transaction, session.ID);

            transaction.Commit();
            deletion.Committed();
        }
        catch (Exception ex) when (ex is SessionReplacedException or SessionNotFinishedException)
        {
            // Nothing was deleted (the transaction rolls back unused). Expected, not a fault: the
            // caller tells the user and shows what is stored now.
            throw;
        }
        catch (Exception ex)
        {
            // Log here for the low-level DB context, then propagate. Swallowing this (the pre-#592
            // behavior) let the session-list view model remove the bound row even when the delete
            // failed, so a row whose data still existed reappeared on the next reload.
            _appLogger.Error(ex, "Failed in DeleteLoggingSession");
            throw;
        }
        finally
        {
            stopwatch.Stop();
            _appLogger.Information($"DeleteLoggingSession completed in {stopwatch.ElapsedMilliseconds}ms");
        }

        DeletedSamplePurge.Request(_loggingContext, _appLogger);
    }
    #endregion
}
