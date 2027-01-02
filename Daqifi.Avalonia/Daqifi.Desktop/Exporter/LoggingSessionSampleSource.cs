using System.Runtime.CompilerServices;
using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Exporter;

/// <summary>
/// Adapts a desktop <see cref="LoggingSession"/> to the core
/// <see cref="ISampleSource"/> seam consumed by <see cref="CsvExporter"/>.
/// Supports two modes: an EF Core path backed by <see cref="LoggingContext"/>
/// (production) and an in-memory path over a pre-populated
/// <see cref="LoggingSession.DataSamples"/> collection (used by tests).
/// </summary>
public sealed class LoggingSessionSampleSource : ISampleSource
{
    #region Private Fields
    private readonly LoggingSession _session;
    private readonly IDbContextFactory<LoggingContext> _contextFactory;
    private readonly ICollection<DataSample>? _inMemorySamples;
    private IReadOnlyList<ChannelDescriptor>? _channelsCache;
    // The keys of _channelsCache when it came from the session's channel lists, which
    // StreamSamplesAsync checks each row against (see ListedChannelsFromFirstRows). Null otherwise.
    private HashSet<string>? _listedKeys;
    private long? _countCache;
    #endregion

    #region Constructors
    /// <summary>
    /// Creates a sample source that reads from the persisted EF Core store.
    /// </summary>
    /// <param name="session">The session whose samples should be exported.</param>
    /// <param name="contextFactory">Factory that produces short-lived <see cref="LoggingContext"/>s.</param>
    public LoggingSessionSampleSource(LoggingSession session, IDbContextFactory<LoggingContext> contextFactory)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    /// <summary>
    /// Creates a sample source backed by a pre-populated in-memory sample collection.
    /// Used by tests that don't have a real database available.
    /// </summary>
    /// <param name="session">
    /// The session the samples belong to. Its <see cref="LoggingSession.ID"/> and its
    /// <see cref="LoggingSession.DeviceMetadata"/> (the device names, inputs and units) are read.
    /// </param>
    /// <param name="inMemorySamples">Sample rows to enumerate.</param>
    public LoggingSessionSampleSource(LoggingSession session, ICollection<DataSample> inMemorySamples)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _inMemorySamples = inMemorySamples ?? throw new ArgumentNullException(nameof(inMemorySamples));
    }
    #endregion

    #region ISampleSource
    /// <summary>
    /// Returns the ordered set of channels present in this session. Channels are deduped by
    /// <c>(DeviceName, DeviceSerialNo, ChannelName)</c>; the <see cref="ChannelDescriptor.ChannelType"/>
    /// is taken from the first observed sample for that channel. Both the in-memory and DB paths use
    /// the same dedup logic so the resulting descriptor sets match, and both order the result
    /// through <see cref="InCsvColumnOrder"/> so the sequences match too.
    /// </summary>
    public IReadOnlyList<ChannelDescriptor> Channels => LoadChannels(CancellationToken.None);

    /// <summary>
    /// The unit of the analog values, which Core writes after each analog column's name. "raw
    /// counts" for a session whose analog values are raw ADC counts (#801), so a count never reads
    /// as a volt. <c>null</c> otherwise: the headers stay as they were.
    /// </summary>
    public string? ValueUnit => _session.AnalogValuesAreRawCounts ? RAW_COUNTS_UNIT : null;

    /// <summary>The unit <see cref="ValueUnit"/> names for raw ADC counts.</summary>
    public const string RAW_COUNTS_UNIT = "raw counts";

    /// <summary>
    /// <see cref="Channels"/>, read once and then cached. The exporter calls this with its token
    /// before Core asks for <see cref="Channels"/>, so the scan (<see cref="ScanChannels"/>), which
    /// can take seconds, stops when the user cancels.
    /// </summary>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <param name="fromChannelLists">
    /// True to read the channels of a session that lists them from its first rows
    /// (<see cref="ListedChannelsFromFirstRows"/>). Then <see cref="StreamSamplesAsync"/> can throw
    /// <see cref="UnlistedChannelException"/>, which the caller must catch and export again after
    /// <see cref="ScanChannelsAgain"/>. Only the exporter does that, so only it asks for this.
    /// </param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal IReadOnlyList<ChannelDescriptor> LoadChannels(CancellationToken cancellationToken, bool fromChannelLists = false)
    {
        if (_channelsCache != null)
        {
            return _channelsCache;
        }

        // The metadata gives the column order: the device name a recorded sample does not store
        // since #994, and the input of each channel name (#1038).
        var metadata = LoadDeviceMetadata();
        if (_inMemorySamples != null)
        {
            _channelsCache = InCsvColumnOrder(_inMemorySamples
                .GroupBy(s => new { s.DeviceName, s.DeviceSerialNo, s.ChannelName })
                .Select(g => new ChannelDescriptor(
                    g.Key.DeviceName,
                    g.Key.DeviceSerialNo,
                    g.Key.ChannelName,
                    g.First().Type)), metadata);
            return _channelsCache;
        }

        using var context = _contextFactory.CreateDbContext();
        context.ChangeTracker.AutoDetectChangesEnabled = false;

        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.BeginSnapshot(context.Database.GetDbConnection());
        var listed = fromChannelLists ? ListedChannelsFromFirstRows(context, metadata, cancellationToken) : null;
        _channelsCache = InCsvColumnOrder(listed ?? ReadAllChannels(context, cancellationToken), metadata);
        _listedKeys = listed?.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        return _channelsCache;
    }

    /// <summary>Each channel that has a sample, in the store that has the recording in this snapshot.</summary>
    private List<ChannelDescriptor> ReadAllChannels(LoggingContext context, CancellationToken cancellationToken) =>
        ReadChunkedChannels(context) ?? ScanChannels(context, cancellationToken);

    /// <summary>
    /// The channels of a recording of <see cref="SampleChunkStore"/>, which lists each channel that has a sample,
    /// or null for a recording in <c>Samples</c>.
    /// </summary>
    private List<ChannelDescriptor>? ReadChunkedChannels(LoggingContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (!SampleChunkStore.Holds(connection, _session.ID)) { return null; }
        return ChunkedChannel.ReadAll(connection, _session.ID)
            .GroupBy(c => (c.Label.DeviceName, c.Label.DeviceSerialNo, c.Label.ChannelName), c => c.Label.Type)
            .Select(g => new ChannelDescriptor(g.Key.DeviceName, g.Key.DeviceSerialNo, g.Key.ChannelName, g.Min()))
            .ToList();
    }

    /// <summary>
    /// Reads <see cref="Channels"/> again from every row of the session, after
    /// <see cref="StreamSamplesAsync"/> threw <see cref="UnlistedChannelException"/>.
    /// </summary>
    internal void ScanChannelsAgain(CancellationToken cancellationToken)
    {
        using var context = _contextFactory.CreateDbContext();
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.BeginSnapshot(context.Database.GetDbConnection());
        _channelsCache = InCsvColumnOrder(ReadAllChannels(context, cancellationToken), LoadDeviceMetadata());
        _listedKeys = null;
    }

    /// <summary>
    /// The rows <see cref="ListedChannelsFromFirstRows"/> reads at most, from the start of the
    /// session. A 16-channel session has every channel in its first 16 rows. The limit allows for a
    /// second, slower device that starts its first sample a few seconds after the first one. SQLite
    /// reads that many rows in about 0.3 s (measured on a 60 M-row session), which is what a session
    /// whose first rows do not have every channel costs more than a scan.
    /// </summary>
    internal const int LISTED_CHANNELS_ROW_LIMIT = 1_000_000;

    /// <summary>
    /// The channels of a session that lists them (<see cref="SessionDeviceMetadata.Channels"/>), from
    /// the first rows of the session in time order, or null when the session must be scanned
    /// (<see cref="ScanChannels"/>). On a long recording this is the difference between a few rows and
    /// all of them: 13.6 s for 60 M rows, before the first row of the file (#1248).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lists are trusted with the rule Logged Data uses (<c>SessionDataRepository.LoadChannelLists</c>):
    /// every device of the session has one, written by a session start that lists every device
    /// (<see cref="SessionDeviceMetadata.ListsEveryDevice"/>). The channel selection is locked while
    /// a session records, so the list names every channel that has rows. Also, no device has a blank
    /// serial: two such devices share one metadata row, and only the device name on their rows keeps
    /// them apart.
    /// </para>
    /// <para>
    /// The list gives only the serial and the name. The device name and the type come from the rows,
    /// because the device name the rows store depends on the build that recorded them (#994). So the
    /// session's rows are read from the start until every listed channel has a row. The columns are
    /// the distinct channels of the rows read. If the first <see cref="LISTED_CHANNELS_ROW_LIMIT"/>
    /// rows do not have every listed channel (a listed channel with no rows, a device that starts
    /// late, or the name mismatch of #1003), the result is null and the caller scans.
    /// </para>
    /// <para>
    /// The list can still leave out a channel that has rows: #1003, and a test session that lists
    /// only some of its channels. A column for it would be missing, and Core drops a row whose
    /// channel has no column without a word. So <see cref="StreamSamplesAsync"/> checks the channel
    /// of each row, and throws <see cref="UnlistedChannelException"/> at the first row that has none.
    /// The exporter then scans (<see cref="ScanChannelsAgain"/>) and exports again, so the file is
    /// the one a scan gives in every case.
    /// </para>
    /// <para>
    /// The type of a channel comes from its first rows, the lowest if they differ. A scan takes the
    /// lowest of all its rows, so the two differ only for a channel whose type changes during the
    /// session, which a recording does not do.
    /// </para>
    /// </remarks>
    private List<ChannelDescriptor>? ListedChannelsFromFirstRows(
        LoggingContext context, IReadOnlyList<SessionDeviceMetadata> metadata, CancellationToken cancellationToken)
    {
        if (metadata.Count == 0 || SampleChunkStore.Holds(context.Database.GetDbConnection(), _session.ID) ||
            !metadata.All(m => !string.IsNullOrEmpty(m.DeviceSerialNo) && m.ListsEveryDevice()))
        {
            return null;
        }

        var missing = metadata
            .SelectMany(m => m.ReadChannels().Select(c => (m.DeviceSerialNo, c.Name)))
            .ToHashSet();
        var seen = new HashSet<(string DeviceName, string DeviceSerialNo, string ChannelName, ChannelType Type)>();

        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();
        using var command = connection.CreateCommand();
        // The WHERE and ORDER BY of StreamSamplesAsync, so SQLite walks the session's time index from
        // its start and stops at the limit.
        command.CommandText =
            "SELECT DeviceName, DeviceSerialNo, ChannelName, Type FROM Samples " +
            "WHERE LoggingSessionID = $session ORDER BY TimestampTicks LIMIT $limit";
        AddParameter(command, "$session", _session.ID);
        AddParameter(command, "$limit", LISTED_CHANNELS_ROW_LIMIT);

        using var reader = command.ExecuteReader();
        while (missing.Count > 0 && reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = (reader.GetString(0), reader.GetString(1), reader.GetString(2), (ChannelType)reader.GetInt32(3));
            seen.Add(row);
            missing.Remove((row.Item2, row.Item3));
        }

        return missing.Count > 0
            ? null
            : seen.GroupBy(s => (s.DeviceName, s.DeviceSerialNo, s.ChannelName))
                .Select(g => new ChannelDescriptor(g.Key.DeviceName, g.Key.DeviceSerialNo, g.Key.ChannelName, g.Min(s => s.Type)))
                .ToList();
    }

    /// <summary>
    /// The distinct channels of every row of the session: for a session with no channel lists (one
    /// recorded before #805, or an import made before #1158), or one whose lists
    /// <see cref="ListedChannelsFromFirstRows"/> cannot use. This reads each row of the session.
    /// </summary>
    /// <remarks>Cancel stops the scan at once (<see cref="StopQueryOnCancel"/>). It ran to its end before (#1248).</remarks>
    private List<ChannelDescriptor> ScanChannels(LoggingContext context, CancellationToken cancellationToken)
    {
        using var stop = new StopQueryOnCancel(context, cancellationToken);
        try
        {
            // A cancel that is already here does not start the scan. One from now on stops it.
            cancellationToken.ThrowIfCancellationRequested();

            // DISTINCT over the four columns instead of GROUP BY + MIN aggregate: SQLite executes
            // the former ~4x faster on million-sample sessions (measured on real device data), and
            // a channel virtually always has a single Type, so the result set is the same size.
            // The (pathological) multi-type collapse and the ordering happen client-side on the
            // handful of resulting rows.
            var channels = context.Samples
                .AsNoTracking()
                .Where(s => s.LoggingSessionID == _session.ID)
                .Select(s => new { s.DeviceName, s.DeviceSerialNo, s.ChannelName, s.Type })
                .Distinct()
                .AsEnumerable()
                .GroupBy(s => new { s.DeviceName, s.DeviceSerialNo, s.ChannelName })
                .Select(g => new ChannelDescriptor(
                    g.Key.DeviceName,
                    g.Key.DeviceSerialNo,
                    g.Key.ChannelName,
                    g.Min(s => s.Type)))
                .ToList();
            cancellationToken.ThrowIfCancellationRequested();
            return channels;
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
    }

    /// <summary>
    /// Opens the context's connection and, until it is disposed, makes SQLite look at
    /// <paramref name="cancellationToken"/> while it runs a query. A query that finds it cancelled
    /// throws a <see cref="SqliteException"/>, which the caller turns into an
    /// <see cref="OperationCanceledException"/>. Dispose it before the context.
    /// </summary>
    /// <remarks>
    /// SQLite's ADO provider does not stop a running query for a token: its async calls look at the
    /// token only before they start, and <c>SqliteCommand.Cancel</c> does nothing
    /// (Microsoft.Data.Sqlite 10). SQLite asks for the token here, and the cancel does not call
    /// <c>sqlite3_interrupt</c>: that does nothing on an idle connection, so a cancel between the
    /// last check of the token and the start of the query was lost, and the query ran to its end
    /// (#1300).
    /// </remarks>
    internal sealed class StopQueryOnCancel : IDisposable
    {
        /// <summary>
        /// How many steps of its program SQLite runs between two looks at the token: about a
        /// thousand rows, so a cancel is quick and the looks cost nothing against the scan.
        /// </summary>
        private const int STEPS_BETWEEN_LOOKS = 10_000;

        private readonly SQLitePCL.sqlite3 _handle;

        public StopQueryOnCancel(LoggingContext context, CancellationToken cancellationToken)
            : this(context, () => cancellationToken.IsCancellationRequested)
        {
        }

        public StopQueryOnCancel(LoggingContext context, Func<bool> mustStop)
        {
            context.Database.OpenConnection();
            _handle = ((SqliteConnection)context.Database.GetDbConnection()).Handle!;
            SQLitePCL.raw.sqlite3_progress_handler(
                _handle, STEPS_BETWEEN_LOOKS, _ => mustStop() ? 1 : 0, null);
        }

        // The connection goes back to the provider's pool, so it must not keep the token.
        public void Dispose() => SQLitePCL.raw.sqlite3_progress_handler(_handle, 0, null, null);
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>
    /// The session's <see cref="SessionDeviceMetadata"/> rows, which <see cref="CsvColumnHeaders"/>
    /// reads for each channel's input and unit: from the database, or on the in-memory path from
    /// <see cref="LoggingSession.DeviceMetadata"/>.
    /// </summary>
    internal IReadOnlyList<SessionDeviceMetadata> LoadDeviceMetadata()
    {
        if (_inMemorySamples != null)
        {
            return _session.DeviceMetadata?.ToList() ?? [];
        }

        using var context = _contextFactory.CreateDbContext();
        return context.SessionDeviceMetadata
            .AsNoTracking()
            .Where(m => m.LoggingSessionID == _session.ID)
            .ToList();
    }

    /// <summary>The <see cref="LoggingSession.UtcOffsetMinutes"/> of the session, from its row: the list can hand over an old copy.</summary>
    internal TimeSpan? RecordedUtcOffset()
    {
        var minutes = _session.UtcOffsetMinutes;
        if (_inMemorySamples == null)
        {
            using var context = _contextFactory.CreateDbContext();
            minutes = context.Sessions.AsNoTracking().Where(s => s.ID == _session.ID).Select(s => s.UtcOffsetMinutes).FirstOrDefault();
        }

        // A value that no export can write, from a damaged row, is no offset.
        return minutes is >= -14 * 60 and <= 14 * 60 ? TimeSpan.FromMinutes(minutes.Value) : null;
    }

    /// <summary>
    /// The one UTC offset that an export gives each time of the session: the one that the session stores, or, when that
    /// is not known, the one <paramref name="localZone"/> has at the first time. Null for a session with no valid time.
    /// </summary>
    internal TimeSpan? UtcOffsetAtStart(TimeZoneInfo localZone) =>
        RecordedUtcOffset() ?? (FirstTimestampTicks() is { } ticks ? localZone.GetUtcOffset(new DateTime(ticks)) : null);

    /// <summary>
    /// The number of different times of a session in chunks, without a read of its samples, or null for another one. It is
    /// a little too high when two devices or two chunks have the same time.
    /// </summary>
    internal long? CountTimesAtMost(CancellationToken cancellationToken)
    {
        if (_inMemorySamples != null) { return null; }

        using var context = _contextFactory.CreateDbContext();
        context.Database.OpenConnection();
        using var chunked = ChunkedSession.TryOpen(context.Database.GetDbConnection(), _session.ID);
        return chunked?.CountTimesAtMost(cancellationToken);
    }

    /// <summary>
    /// The first time of the session that is a valid clock reading, or null when it has none. The
    /// session's time index, or the times of its chunks, give it without a scan.
    /// </summary>
    internal long? FirstTimestampTicks()
    {
        var last = DateTime.MaxValue.Ticks;
        if (_inMemorySamples != null)
        {
            return _inMemorySamples.Where(s => s.TimestampTicks >= 0 && s.TimestampTicks <= last)
                .Min(s => (long?)s.TimestampTicks);
        }

        using var context = _contextFactory.CreateDbContext();
        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.BeginSnapshot(context.Database.GetDbConnection());
        if (SampleChunkStore.ReadTotals(context.Database.GetDbConnection(), _session.ID).TryGetValue(_session.ID, out var chunked))
        {
            return chunked.FirstTicks; // The store refuses a sample whose time is not a clock reading.
        }

        return context.Samples
            .AsNoTracking()
            .Where(s => s.LoggingSessionID == _session.ID && s.TimestampTicks >= 0 && s.TimestampTicks <= last)
            .OrderBy(s => s.TimestampTicks)
            .Select(s => (long?)s.TimestampTicks)
            .FirstOrDefault();
    }

    /// <summary>
    /// The column order <see cref="CsvExporter"/> writes (Core writes the columns in the order of
    /// <see cref="ISampleSource.Channels"/>): device name, then serial number, then the hardware
    /// place of the channel (<see cref="ChannelOrder.ByRecordedPlace"/>): analog before digital,
    /// then the input number that the session's channel list stores for the name. A channel that
    /// the list does not name (an older session, or an import) comes after the others of its type,
    /// in the natural order of its name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Until #1038 the last key was the channel name (Core's <see cref="ChannelDescriptorComparer"/>),
    /// so a rename moved the column of an input: AI0 named "Temp" came after AI15. The column of an
    /// input now stays where its input is, whatever its name. A session with the default names
    /// has the same columns as before.
    /// </para>
    /// <para>
    /// Device name and serial number are compared ORDINALLY, matching the BINARY collation the
    /// DB path's rows are read under, so the two paths cannot disagree and a session's exported
    /// bytes do not depend on the exporting machine's locale. Both paths above route through
    /// this method, which is what keeps them in step.
    /// </para>
    /// <para>
    /// <paramref name="metadata"/> also orders a channel whose rows store no device name (#994)
    /// under the session's name for its device, so the columns come in the order they would with
    /// the name on each row. The descriptor itself keeps the stored, empty name: its key must match
    /// the key <see cref="StreamSamplesAsync"/> reads from the same rows.
    /// </para>
    /// </remarks>
    private static List<ChannelDescriptor> InCsvColumnOrder(
        IEnumerable<ChannelDescriptor> channels, IReadOnlyList<SessionDeviceMetadata> metadata)
    {
        var deviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var inputs = new Dictionary<(string, string), string>();
        foreach (var device in metadata)
        {
            var serial = device.DeviceSerialNo ?? string.Empty;
            deviceNames.TryAdd(serial, device.DeviceName);
            foreach (var channel in device.ReadChannels())
            {
                inputs.TryAdd((serial, channel.Name), channel.Input);
            }
        }

        string DeviceNameOf(ChannelDescriptor c) =>
            string.IsNullOrEmpty(c.DeviceName) && deviceNames.TryGetValue(c.DeviceSerialNumber ?? string.Empty, out var name)
                ? name ?? string.Empty
                : c.DeviceName ?? string.Empty;

        return
        [
            .. ChannelOrder.ThenByRecordedPlace(
                channels
                    .OrderBy(DeviceNameOf, StringComparer.Ordinal)
                    .ThenBy(c => c.DeviceSerialNumber ?? string.Empty, StringComparer.Ordinal),
                c => c.ChannelType,
                c => inputs.GetValueOrDefault((c.DeviceSerialNumber ?? string.Empty, c.ChannelName)),
                c => c.ChannelName)
        ];
    }

    /// <summary>
    /// Returns the total sample count for this session. Used by core's <see cref="CsvExporter"/>
    /// to drive progress reporting. Honors <paramref name="cancellationToken"/> on the DB path.
    /// </summary>
    public async ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
    {
        if (_countCache.HasValue)
        {
            return _countCache.Value;
        }

        if (_inMemorySamples != null)
        {
            _countCache = _inMemorySamples.Count;
            return _countCache.Value;
        }

        await using var context = _contextFactory.CreateDbContext();
        context.ChangeTracker.AutoDetectChangesEnabled = false;

        if (SampleChunkStore.ReadTotals(context.Database.GetDbConnection(), _session.ID).TryGetValue(_session.ID, out var chunked))
        {
            _countCache = chunked.Rows;
            return _countCache.Value;
        }

        // A finished session already carries its count: LoggingManager persists it when a recording
        // stops and backfills it for older sessions, and the SD and previous-version imports store
        // the rows they committed. Reading that one row replaces a scan of the session's whole index
        // range. It counts what COUNT counts — every row of the session, including the out-of-range
        // timestamps the plot skips (#237).
        // Anything less certain falls back to COUNT: no count yet (a recording still running or not
        // yet finalized), zero (a session being exported has rows, so zero is wrong), or an import
        // that is still writing or that failed part way.
        // The count only drives the progress bar — CsvExporter asks for it only when it has a
        // progress sink, and caps the reported value at 99 until the end — so a stale count (a
        // finalization that gave up waiting for the writer, say) can bend the bar but cannot change
        // a byte of the file.
        var persisted = await context.Sessions
            .AsNoTracking()
            .Where(s => s.ID == _session.ID)
            .Select(s => new { s.SampleCount, s.Status })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (persisted is { Status: SessionStatus.Complete, SampleCount: > 0 })
        {
            _countCache = persisted.SampleCount.Value;
            return _countCache.Value;
        }

        // A scan of the session's index: 7.5 s for 60 M rows from a cold disk. Cancel stops it.
        using var stop = new StopQueryOnCancel(context, cancellationToken);
        try
        {
            _countCache = await context.Samples
                .AsNoTracking()
                .LongCountAsync(s => s.LoggingSessionID == _session.ID, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }

        return _countCache.Value;
    }

    /// <summary>
    /// Streams all samples for this session in ascending timestamp order. The database path reads
    /// the rows synchronously (row-by-row, without materializing the result set) inside the async
    /// iterator: SQLite's provider is synchronous under the hood, so an async pipeline adds only
    /// per-row overhead — measurably slower on million-sample sessions. Cancellation is honored
    /// via per-row token checks, matching the legacy exporter's responsiveness.
    /// </summary>
    public async IAsyncEnumerable<SampleRow> StreamSamplesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_inMemorySamples != null)
        {
            foreach (var s in _inMemorySamples.OrderBy(d => d.TimestampTicks))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SampleRow(
                    s.TimestampTicks,
                    $"{s.DeviceName}:{s.DeviceSerialNo}:{s.ChannelName}",
                    s.Value);
            }
            yield break;
        }

        await using var context = _contextFactory.CreateDbContext();

        // A plain data reader rather than an EF query, and the channel key joined in SQL. This is
        // the one loop that runs once per sample: EF's materializer plus three column strings and a
        // fourth built from them allocated about 420 bytes per row, where this allocates only the
        // key string (about 70 for a typical key) and reads the rows about 40% faster (measured on
        // a 500k-row session). The three columns are NOT NULL, so SQLite's || gives exactly the
        // text the interpolation on the in-memory path gives.
        // The WHERE and ORDER BY are the ones EF generated, so SQLite walks IX_Samples_SessionTime
        // the same way and rows that share a timestamp arrive in the same order. That order is
        // visible in the file: the exporter keeps the last of two readings at one position, and an
        // averaged window counts rows (ExportGoldenOutputTests pins both).
        var connection = context.Database.GetDbConnection();
        context.Database.OpenConnection();

        // The session row and the samples in one snapshot (#1138): a delete removes the row first and
        // the samples later, in batches, so a read by ID alone could save a part of a deleted session
        // as a complete file. A session that is gone fails the export of its file instead.
        using var snapshot = SessionDataRepository.TryBeginSessionSnapshot(connection, _session.ID, _session.RecordingId)
            ?? throw new SessionDeletedException(_session.ID);

        // Read once: ScanChannelsAgain, from the catch of an export, cannot change it mid-read.
        var listedKeys = _listedKeys;
        using (var chunked = ChunkedSession.TryOpen(connection, _session.ID))
        {
            if (chunked is not null)
            {
                var keys = chunked.Channels
                    .Select(c => $"{c.Label.DeviceName}:{c.Label.DeviceSerialNo}:{c.Label.ChannelName}")
                    .ToArray();
                // The channels came from the rows, and the recording is in chunks since then.
                if (listedKeys != null && keys.FirstOrDefault(key => !listedKeys.Contains(key)) is { } unlisted)
                {
                    throw new UnlistedChannelException(unlisted);
                }

                for (var rows = chunked.ReadRows(); rows.Read();)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new SampleRow(rows.Ticks, keys[rows.Channel], rows.Value);
                }

                yield break;
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT TimestampTicks, DeviceName || ':' || DeviceSerialNo || ':' || ChannelName, Value " +
            "FROM Samples WHERE LoggingSessionID = $session ORDER BY TimestampTicks";
        var session = command.CreateParameter();
        session.ParameterName = "$session";
        session.Value = _session.ID;
        command.Parameters.Add(session);

        await using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = reader.GetString(1);
            if (listedKeys != null && !listedKeys.Contains(key))
            {
                throw new UnlistedChannelException(key);
            }

            yield return new SampleRow(reader.GetInt64(0), key, reader.GetDouble(2));
        }
    }
    #endregion
}

/// <summary>The user deleted the session, here or in another window, while its export ran.</summary>
internal sealed class SessionDeletedException(int sessionId)
    : InvalidOperationException($"Session {sessionId} was deleted, so it was not exported.");

/// <summary>
/// A row of the session has a channel that the session's channel lists do not name, so the columns
/// read from the lists are not all the session's columns (<see cref="LoggingSessionSampleSource.StreamSamplesAsync"/>).
/// The exporter catches it and exports again with the channels of every row.
/// </summary>
internal sealed class UnlistedChannelException(string channelKey)
    : Exception($"The session has rows of channel '{channelKey}', which its channel lists do not name.");
