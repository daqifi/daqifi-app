using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Owns the sample write path extracted from <see cref="DatabaseLogger"/> (issue #592): a
/// producer/consumer buffer, the background consumer thread that bulk-inserts buffered
/// <see cref="DataSample"/>s into SQLite, and the suspend/resume/clear controls the session
/// list relies on when purging storage.
/// <para>
/// The database context factory and application logger are constructor-injected, so the writer
/// has no dependency on WPF or on desktop singletons (<c>App.ServiceProvider</c>,
/// <c>AppLogger.Instance</c>) and is unit-testable in isolation. <see cref="DatabaseLogger"/> is
/// the composition root: it builds the writer with the factory it already receives and delegates
/// its <c>Log</c>/<c>ClearBuffer</c>/<c>WaitForIdle</c>/<c>SuspendConsumer</c>/<c>ResumeConsumer</c>
/// members straight through.
/// </para>
/// </summary>
public sealed class SessionSampleWriter : IDisposable
{
    #region Constants
    /// <summary>
    /// Upper bound, in consumer poll cycles (~100ms each), on the exponential backoff applied to a
    /// persistently failing batch during normal background operation. Caps the re-attempt interval at
    /// roughly 5s so a permanently broken database (disk full, file locked) is retried at a low rate
    /// instead of on every poll, without ever abandoning the batch, and so a transient failure while
    /// logging keeps at most ~5s of samples in memory before they land. While a <see cref="WaitForIdle"/>
    /// caller is waiting for the flush, the backoff is overridden entirely (see <see cref="_expediteRetry"/>)
    /// so a recovered database is committed at the full poll rate within the caller's timeout.
    /// </summary>
    private const int MAX_RETRY_BACKOFF_POLLS = 50;

    /// <summary>The time between two looks of the consumer into the buffer.</summary>
    private const int POLL_MILLISECONDS = 100;
    #endregion

    #region Private Fields
    private readonly BlockingCollection<DataSample> _buffer = new();
    private readonly ManualResetEventSlim _consumerGate = new(true);
    private readonly int _pollMilliseconds;
    private readonly TimeSpan _tellFaultAfter;
    private volatile SavingFault? _fault;
    private readonly CancellationTokenSource _consumerCts = new();
    private readonly IDbContextFactory<LoggingContext> _loggingContext;
    private readonly IAppLogger _appLogger;
    private readonly Func<bool> _newRecordingsInChunks;
    private readonly Thread _consumerThread;
    private volatile bool _disposed;
    private volatile bool _consumerBusy;

    /// <summary>
    /// Number of samples drained from the buffer that have not yet been committed — non-zero only
    /// while a batch is in flight or has been retained for retry after a failed commit. Read by
    /// <see cref="WaitForIdle"/> so it cannot report idle while unsaved rows are stranded in the
    /// consumer's local batch (a failed batch lives outside <see cref="_buffer"/>, so the buffer
    /// count alone cannot see it).
    /// </summary>
    private volatile int _pendingRetryCount;

    /// <summary>
    /// Consumer poll cycles still to skip before the next bulk-insert attempt of a failed batch — the
    /// exponential backoff that throttles retries on a persistently failing database. Written only by
    /// the consumer thread.
    /// </summary>
    private volatile int _pollsUntilRetry;

    /// <summary>
    /// The number of <see cref="WaitForIdle"/> callers that wait for the buffer to flush. The consumer
    /// ignores <see cref="_pollsUntilRetry"/> (the retry backoff) while there is one, so a database that
    /// recovers during the wait is committed at the full poll rate rather than after a multi-second
    /// cooldown that could outlast the caller's timeout and persist a sample undercount.
    /// </summary>
    private volatile int _expediteRetry;

    /// <summary>
    /// The samples of each session that <see cref="Add"/> took and that are not stored, dropped or cleared yet.
    /// The save of a session waits for its own samples only: the ones of the next recording come all the time.
    /// </summary>
    private readonly ConcurrentDictionary<int, StrongBox<long>> _unsavedBySession = new();

    /// <summary>
    /// Set by <see cref="DiscardPendingBatch"/> to ask the consumer to drop any batch retained for
    /// retry instead of committing it. Honored by the consumer the moment it next passes the gate,
    /// so a batch stranded by a failed commit is not re-inserted into a database that a delete-all
    /// purge has just wiped and recreated. Written under suspension by the purge; the consumer is the
    /// only reader/clearer.
    /// </summary>
    private volatile bool _discardRequested;

    /// <summary>
    /// Per-device/channel running totals of rows <see cref="Add"/> could not store as offered,
    /// which is what rate-limits the reports (see <see cref="Report"/>). Concurrent because several
    /// device threads produce at once; the counters are boxed so they can be incremented through
    /// <see cref="Interlocked"/> in place rather than by replacing a dictionary entry.
    /// </summary>
    private readonly ConcurrentDictionary<string, StrongBox<long>> _unstorableByOrigin = new();
    #endregion

    #region Constructor
    /// <summary>
    /// Creates the writer and starts its background consumer thread immediately, matching the
    /// startup timing of the original inline implementation in <see cref="DatabaseLogger"/>.
    /// </summary>
    /// <param name="loggingContext">Factory for the logging database context used by the insert.</param>
    /// <param name="appLogger">Application logger used to report consumer-thread failures.</param>
    public SessionSampleWriter(IDbContextFactory<LoggingContext> loggingContext, IAppLogger appLogger)
        : this(loggingContext, appLogger, () => Models.DaqifiSettings.Instance.CompactRecordings)
    {
    }

    /// <summary>The same, for a test that has its own answer to whether a new recording is stored in chunks
    /// (<see cref="SampleStorage"/>). The writer asks at each commit. A test with hundreds of commits can also
    /// have a shorter <paramref name="pollMilliseconds"/>.</summary>
    internal SessionSampleWriter(
        IDbContextFactory<LoggingContext> loggingContext, IAppLogger appLogger, Func<bool> newRecordingsInChunks,
        int pollMilliseconds = POLL_MILLISECONDS, TimeSpan? tellFaultAfter = null)
    {
        _pollMilliseconds = pollMilliseconds;
        _tellFaultAfter = tellFaultAfter ?? SavingFault.TellAfter;
        _newRecordingsInChunks = newRecordingsInChunks;
        _loggingContext = loggingContext ?? throw new ArgumentNullException(nameof(loggingContext));
        _appLogger = appLogger ?? throw new ArgumentNullException(nameof(appLogger));

        _consumerThread = new Thread(Consumer) { IsBackground = true };
        _consumerThread.Start();
    }
    #endregion

    /// <summary>
    /// The database took no samples for <see cref="SavingFault.TellAfter"/>, or null: it takes them again. Raised one
    /// time for each of the two, on the thread of the writer.
    /// </summary>
    internal event Action<SavingFault?>? FaultChanged;

    /// <summary>What <see cref="FaultChanged"/> told last. It outlives a recording: the next one can have the same fault.</summary>
    internal SavingFault? Fault => _fault;

    private void SetFault(SavingFault? fault)
    {
        if (fault is null == _fault is null) { return; }
        _fault = fault;
        // A listener that throws must not stop the writes.
        try { FaultChanged?.Invoke(fault); }
        catch (Exception ex) { _appLogger.Error(ex, "A listener of the sample writer failed."); }
    }

    #region Enqueue
    /// <summary>
    /// Producer. Enqueues a sample for the background consumer to persist. A no-op once the writer
    /// has been disposed.
    /// <para>
    /// This is also where a row the schema can never accept is dealt with, so that it never reaches
    /// the batch. Everything below this method is built on "never abandon the batch", which is the
    /// right answer for a full disk or a locked file — the failure ends and the rows are still
    /// wanted — and a trap for a row that will be refused every time it is offered: the batch is
    /// retained, every later sample drains onto it, and the whole session stays in memory and never
    /// lands. Handling such a row here is what makes that rule safe, because it makes the invariant
    /// local: no row in the buffer can be rejected on account of its own contents, so a retry can
    /// always eventually succeed.
    /// </para>
    /// <para>
    /// Two things about a row's own contents can make it permanently unstorable, and they deserve
    /// opposite answers. A <see cref="double.NaN"/> reading has nothing to salvage — SQLite's REAL
    /// has no representation for it and Microsoft.Data.Sqlite refuses it outright ("Cannot store
    /// 'NaN' values.") — so it is dropped. A missing label (the four <c>NOT NULL</c> text columns)
    /// leaves the reading itself perfectly good, and dropping it would lose every sample of a device
    /// whose name came through null, which is the very failure this method exists to prevent; so the
    /// label is filled in and the reading is kept, the same answer
    /// <c>LoggingManager.BuildSessionDeviceMetadata</c> already gives for a null device name on the
    /// sibling table.
    /// </para>
    /// <para>
    /// What is deliberately NOT checked here is anything that depends on the state of the database
    /// rather than on the row — a <see cref="DataSample.LoggingSessionID"/> whose session row does
    /// not exist, for instance. That would cost a query per sample, and it is not a permanent
    /// property of the row: the session it refers to may be committed a moment later.
    /// </para>
    /// </summary>
    /// <param name="dataSample">The sample to buffer for insertion.</param>
    public void Add(DataSample dataSample)
    {
        if (_disposed) { return; }

        if (dataSample is null)
        {
            // Not defensive padding: a null in the batch faults the insert of the whole batch,
            // every time it is retried, so it wedges the writer exactly as a NaN did.
            Report(NullSampleOrigin, "a null sample was dropped");
            return;
        }

        if (double.IsNaN(dataSample.Value))
        {
            Report(OriginOf(dataSample), "a reading of NaN was dropped");
            return;
        }

        // Only the infinities and the extremes reach here among the unusual values: they store and
        // read back without complaint, so refusing them would be the writer discarding readings the
        // database would have kept, on its own opinion about what a meaningful reading is.
        if (!HasEveryStoredLabel(dataSample))
        {
            Report(
                OriginOf(dataSample),
                "a reading arrived without all of its labels and was stored with the missing ones empty");
        }

        try
        {
            // Before the sample is in the buffer, so the count is never too low.
            Interlocked.Increment(ref _unsavedBySession.GetOrAdd(dataSample.LoggingSessionID, static _ => new StrongBox<long>()).Value);
            _buffer.Add(ForStorage(dataSample));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Whether the row carries every text column it stores (see <see cref="ForStorage"/>). The schema
    /// declares all four <c>NOT NULL</c>, and a null in any of them fails the insert on the
    /// constraint, permanently and identically on every retry.
    /// </summary>
    private static bool HasEveryStoredLabel(DataSample dataSample) =>
        dataSample.ChannelName is not null && dataSample.DeviceSerialNo is not null && dataSample.Color is not null &&
        (!StoresDeviceName(dataSample) || dataSample.DeviceName is not null);

    /// <summary>
    /// Whether the row stores its device name itself. Only a device with no serial does (#994). For
    /// a device with a serial, the session stores the name once, in
    /// <see cref="SessionDeviceMetadata.DeviceName"/> (one row for each serial), and the readers take
    /// it from there. Repeated on every row, it was about 20 of the 104 bytes that each sample used
    /// on macOS (the serial port path). A device with no serial keeps it on the row: two such
    /// devices share one metadata row, and the device name is what keeps their samples apart.
    /// </summary>
    /// <remarks>
    /// The colour stays on the row. The session's channel list is keyed by the channel name, and
    /// that name does not always agree with the name the samples carry (#1003), so a colour stored
    /// only there could be lost.
    /// </remarks>
    private static bool StoresDeviceName(DataSample dataSample) =>
        string.IsNullOrEmpty(dataSample.DeviceSerialNo);

    /// <summary>
    /// The row the database gets for <paramref name="dataSample"/>: the device name empty when the
    /// session stores it (<see cref="StoresDeviceName"/>), and any missing label filled
    /// in with the empty string, so the reading is kept rather than discarded over a label the
    /// producer failed to supply. A copy rather than a mutation because the properties are
    /// <c>init</c>-only, and because the caller's instance is also the one the plot and the summary
    /// hold. The unmapped members (<see cref="DataSample.FollowsGap"/>,
    /// <see cref="DataSample.CoreChannel"/>) are not carried over: this copy exists only to be
    /// persisted, and the original is what every other consumer received.
    /// </summary>
    private static DataSample ForStorage(DataSample dataSample)
    {
        var storesDeviceName = StoresDeviceName(dataSample);
        if (storesDeviceName && HasEveryStoredLabel(dataSample))
        {
            return dataSample;
        }

        return new DataSample
        {
            LoggingSessionID = dataSample.LoggingSessionID,
            Value = dataSample.Value,
            TimestampTicks = dataSample.TimestampTicks,
            Type = dataSample.Type,
            DeviceName = storesDeviceName ? dataSample.DeviceName ?? string.Empty : string.Empty,
            ChannelName = dataSample.ChannelName ?? string.Empty,
            DeviceSerialNo = dataSample.DeviceSerialNo ?? string.Empty,
            Color = dataSample.Color ?? string.Empty
        };
    }

    /// <summary>
    /// Reports a row the schema could not take as offered, at a rate that stays readable whether it
    /// happens once or on every sample of a broken channel: the first is reported, and thereafter
    /// only when that stream's running total reaches a new power of ten. Both alternative rates are
    /// failures — reporting every one floods NLog and Sentry at the sample rate, and reporting only
    /// the first (the rule the consumer's failure streak uses) is what left a whole silent session
    /// behind a single line. A channel whose every reading is unstorable therefore keeps announcing
    /// itself, ~10 lines per decade of samples, so the loss is visible in a support log instead of
    /// being inferred from a gap in the data.
    /// <para>
    /// Counted per device/channel rather than per writer, because that is the unit that breaks: a
    /// single application-wide total would let a newly affected channel lose readings unreported
    /// until some unrelated global threshold happened to be crossed. Each stream gets its own first
    /// line. The map is bounded by the number of device/channel pairs the run has seen.
    /// </para>
    /// </summary>
    private void Report(string origin, string outcome)
    {
        var counter = _unstorableByOrigin.GetOrAdd(origin, static _ => new StrongBox<long>());

        // Each total is produced exactly once, so testing the value itself needs no lock and cannot
        // double-report when several device threads reject samples of the same channel at once.
        var total = Interlocked.Increment(ref counter.Value);
        if (!IsPowerOfTen(total)) { return; }

        _appLogger.Warning(
            $"{origin}: {outcome}. Logging continued. {total} unstorable row(s) from this source so " +
            $"far; the next report is at {total * 10}.");
    }

    /// <summary>
    /// The stream a row belongs to, used both as the rate-limiter key and as the identifying part
    /// of the report. Names only — no number is formatted here, so there is no culture to pin — and
    /// the null placeholders matter because a missing label is one of the things being reported.
    /// </summary>
    private static string OriginOf(DataSample dataSample) =>
        $"{dataSample.DeviceName ?? "?"}/{dataSample.ChannelName ?? "?"}";

    /// <summary>The rate-limiter key for a sample that is itself null, so has no channel to name.</summary>
    private const string NullSampleOrigin = "(no sample)";

    /// <summary>
    /// True for 1, 10, 100, ... — the totals at which <see cref="Report"/> speaks up. <c>long</c>
    /// rather than <c>int</c> so a run that drops billions of readings keeps reporting instead of
    /// wrapping negative and falling silent. Runs only when a row has already failed the checks
    /// above, so it is off the sample path entirely.
    /// </summary>
    private static bool IsPowerOfTen(long value)
    {
        for (var power = 1L; power <= value; power *= 10)
        {
            if (power == value) { return true; }
            if (power > long.MaxValue / 10) { break; }
        }

        return false;
    }
    #endregion

    #region Consumer
    private void Consumer()
    {
        // Persists across loop iterations on purpose: a batch is cleared only after a successful
        // commit, so a batch whose commit failed is retained here and retried on a later pass.
        var samples = new List<DataSample>();
        int bufferCount;

        // Failure-streak length for a persistently failing batch. Loop-local because the consumer is
        // single-threaded. Drives both log-once (only the first failure of a streak is logged) and the
        // exponential backoff (_pollsUntilRetry). Reset to 0 after a successful commit. The backoff
        // counter itself is the field _pollsUntilRetry so WaitForIdle/tests can observe it.
        var consecutiveFailures = 0;

        // When the first failed write of the streak began. A locked database fails only after 30 s, so the
        // failure itself comes too late to count from.
        var attempt = (At: DateTime.Now, Tick: Environment.TickCount64);
        var firstFailed = attempt;

        while (!_consumerCts.IsCancellationRequested)
        {
            try
            {
                Thread.Sleep(_pollMilliseconds);

                if (_consumerCts.IsCancellationRequested) { break; }

                bufferCount = _buffer.Count;

                // Stay idle only when nothing is buffered AND no previously failed batch is
                // awaiting retry. A retained batch (samples.Count > 0) lives outside the buffer,
                // so without the samples.Count check it would be retried only when *new* samples
                // happened to arrive — stranding unsaved rows indefinitely and letting WaitForIdle
                // report idle while they are still pending.
                if (bufferCount < 1 && samples.Count == 0)
                {
                    // Nothing is held, so any discard request is already satisfied; clear it here so
                    // a request raised while idle cannot linger and affect a future batch.
                    _discardRequested = false;
                    continue;
                }

                // Wait if the consumer is suspended (e.g. during delete-all)
                _consumerGate.Wait(_consumerCts.Token);

                _consumerBusy = true;
                try
                {
                    // Honor a delete-all purge's discard request. Checked here — right after the gate,
                    // before draining or inserting — because a batch stranded by a failed commit is
                    // held by this thread while it is parked at the gate during SuspendConsumer();
                    // dropping it now keeps those stale rows out of the freshly recreated database.
                    if (_discardRequested)
                    {
                        Settle(samples);
                        samples.Clear();
                        _pendingRetryCount = 0;
                        consecutiveFailures = 0;
                        _pollsUntilRetry = 0;
                        _discardRequested = false;
                        SetFault(null);
                        continue;
                    }

                    // Drain whatever is newly buffered onto the (possibly retained) batch. On a
                    // pure retry pass bufferCount is 0 and the existing batch is re-attempted.
                    for (var i = 0; i < bufferCount; i++)
                    {
                        if (_buffer.TryTake(out var sample)) { samples.Add(sample); }
                    }

                    // Publish the at-risk count before opening the connection so WaitForIdle cannot
                    // observe a momentary all-clear: if the insert below throws, this stays non-zero
                    // until a later pass commits the batch.
                    _pendingRetryCount = samples.Count;

                    // Back off a persistently failing batch: skip this DB attempt while the backoff
                    // is cooling down. New samples were still drained above (so the buffer stays
                    // bounded) and _pendingRetryCount is still set (so WaitForIdle keeps waiting),
                    // we just avoid re-opening a connection and re-failing at the full poll rate.
                    // Exception: while a WaitForIdle caller is waiting (_expediteRetry), ignore the
                    // backoff and attempt every poll so a recovered DB is flushed within its timeout.
                    if (_pollsUntilRetry > 0 && _expediteRetry == 0)
                    {
                        _pollsUntilRetry--;
                        continue;
                    }

                    attempt = (DateTime.Now, Environment.TickCount64);
                    using (var context = _loggingContext.CreateDbContext())
                    {
                        // Start a new transaction for the insert
                        using var transaction = context.Database.BeginTransaction();

                        // The transaction has the write lock, so no delete commits and no import takes an ID after this.
                        if (!DropDeletedRecordings(context, samples)) { continue; }
                        _pendingRetryCount = samples.Count;

                        // Perform the insert
                        var inChunks = samples.Count > 0 ? SampleStorage.Insert(context, samples, _newRecordingsInChunks()) : [];

                        // Commit the transaction after the insert
                        transaction.Commit();

                        // Clear only after a successful commit. If disposal of the transaction or
                        // context throws past this point, the batch is already cleared and
                        // _pendingRetryCount is 0, so it is not re-inserted — re-inserting an
                        // already-committed batch would write duplicate rows. A failure before the
                        // commit leaves both intact, so the loop-local batch is retried on a later
                        // pass (the bufferCount < 1 && samples.Count == 0 gate above lets it run
                        // even when no new samples have arrived).
                        Settle(samples);
                        samples.Clear();
                        _pendingRetryCount = 0;

                        // Clear the retry-throttle state and emit a single all-clear on the
                        // proven-commit path — inside the using, before disposal could throw — so a
                        // recovered batch always logs its recovery and re-arms the log-once gate even
                        // if context/transaction Dispose() then fails.
                        if (consecutiveFailures > 0)
                        {
                            _appLogger.Information(
                                $"Consumer thread recovered after {consecutiveFailures} failed batch insert attempt(s).");
                        }
                        consecutiveFailures = 0;
                        _pollsUntilRetry = 0;
                        SetFault(null);

                        SampleStorage.AfterCommit(context, inChunks, _appLogger);
                    }
                }
                finally
                {
                    // Reset busy on every exit path (success or exception) so it can never get
                    // stuck true and wedge WaitForIdle. The retained batch is tracked separately
                    // by _pendingRetryCount, which is only cleared after a committed batch.
                    _consumerBusy = false;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_consumerCts.IsCancellationRequested) { break; }

                // Log only the first failure of a streak. A persistently failing database (disk
                // full, file locked, etc.) would otherwise flood the NLog file — and, because
                // Error() also reports to Sentry, flood Sentry — at the ~10Hz poll rate. The streak
                // resets on the next successful commit, so a later, distinct failure is logged anew.
                consecutiveFailures++;
                if (consecutiveFailures == 1)
                {
                    firstFailed = attempt;
                    const string message = "Failed in Consumer Thread; retaining the batch for retry. Further " +
                        "consecutive failures of this batch are suppressed until it succeeds.";
                    // A full disk is no fault of the app, and the user is told (SavingFault): no Sentry event.
                    if (ex is SqliteException { SqliteErrorCode: SQLitePCL.raw.SQLITE_FULL }) { _appLogger.Warning(ex, message); }
                    else { _appLogger.Error(ex, message); }
                }

                if (Environment.TickCount64 - firstFailed.Tick >= _tellFaultAfter.TotalMilliseconds)
                {
                    SetFault(new SavingFault(firstFailed.At, ex));
                }

                // Re-attempt with bounded exponential backoff (in poll cycles): 1, 2, 4, 8, ...
                // capped at MAX_RETRY_BACKOFF_POLLS, so a permanently failing batch is retried at a
                // decreasing rate instead of on every poll. The shift is clamped to avoid overflow.
                // A waiting WaitForIdle caller overrides this cooldown (see the gate above).
                var shift = Math.Min(consecutiveFailures - 1, 30);
                _pollsUntilRetry = (int)Math.Min(1L << shift, MAX_RETRY_BACKOFF_POLLS);
            }
        }
    }
    #endregion

    /// <summary>Removes the samples of the recordings that the user deleted (<see cref="DeletedRecordings"/>).</summary>
    /// <returns>False while a delete waits for the write lock: give the lock back, and try again.</returns>
    private bool DropDeletedRecordings(LoggingContext context, List<DataSample> samples)
    {
        var deleted = DeletedRecordings.Among(
            context.Database.GetDbConnection(), _unsavedBySession.Where(session => Volatile.Read(ref session.Value.Value) > 0).Select(session => session.Key));
        if (deleted is null) { return false; }
        if (deleted.Count == 0) { return true; }

        var dropped = samples.Where(sample => deleted.Contains(sample.LoggingSessionID)).ToList();
        if (dropped.Count == 0) { return true; }
        samples.RemoveAll(sample => deleted.Contains(sample.LoggingSessionID));
        Settle(dropped);
        _appLogger.Information($"Dropped {dropped.Count} samples that were not stored yet, of deleted recording(s) {string.Join(", ", deleted)}.");
        return true;
    }

    /// <summary>Takes samples that need no save any more off <see cref="_unsavedBySession"/>.</summary>
    private void Settle(List<DataSample> samples)
    {
        foreach (var session in samples.CountBy(sample => sample.LoggingSessionID))
        {
            Interlocked.Add(ref _unsavedBySession[session.Key].Value, -session.Value);
        }
    }

    #region Buffer Controls
    /// <summary>
    /// Drains the sample buffer to prevent stale data from being inserted after a database reset.
    /// </summary>
    public void ClearBuffer()
    {
        while (_buffer.TryTake(out var sample))
        {
            Interlocked.Decrement(ref _unsavedBySession[sample.LoggingSessionID].Value);
        }
    }

    /// <summary>
    /// Drops any batch the consumer has retained for retry after a failed commit, so it is not
    /// re-inserted into the database. <see cref="ClearBuffer"/> only empties the producer buffer; a
    /// failed batch lives in the consumer's local list and survives it. The delete-all storage purge
    /// calls this (under suspension, after <see cref="ClearBuffer"/>) so a stranded batch does not
    /// repopulate the freshly wiped database when the consumer resumes. The drop happens
    /// asynchronously the next time the consumer passes the gate; it is honored before any insert.
    /// </summary>
    public void DiscardPendingBatch()
    {
        _discardRequested = true;
    }

    /// <summary>
    /// Blocks until the buffered samples have been flushed to the database, or
    /// the timeout elapses. Used by <c>LoggingManager</c> when finalizing a
    /// session so the persisted <c>SampleCount</c> reflects every row that was
    /// actually written, not just the rows the consumer happened to have
    /// drained at the moment Active flipped to false.
    /// </summary>
    /// <param name="timeout">Maximum time to wait for the buffer to drain before returning.</param>
    /// <param name="sessionId">The session to wait for, or null to wait for the samples of every session.</param>
    /// <returns>
    /// True when the writer was drained, false when the timeout elapsed first. A sample that arrives
    /// after a true result does not change it (issue #888: the session save reads this, not a later
    /// <see cref="HasUnsavedSamples"/>, which another session's samples can make true).
    /// </returns>
    public bool WaitForIdle(TimeSpan timeout, int? sessionId = null)
    {
        // While we wait, tell the consumer to ignore its retry backoff so a stranded batch whose
        // database has recovered is committed at the full poll rate. Without this, the batch's
        // exponential cooldown could exceed this timeout, leaving rows unflushed when the caller
        // (PersistSessionSampleCount) runs its COUNT — persisting a SampleCount undercount that the
        // null-only backfill never repairs.
        Interlocked.Increment(ref _expediteRetry);
        try
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (IsSaved())
                {
                    // Sleep more than one consumer poll interval to ensure no in-flight item
                    // slipped between TryTake and the busy flag being set.
                    Thread.Sleep(_pollMilliseconds + 20);
                    if (IsSaved()) { return true; }
                }
                Thread.Sleep(_pollMilliseconds / 2);
            }

            return false;
        }
        finally
        {
            Interlocked.Decrement(ref _expediteRetry);
        }

        bool IsSaved() => sessionId is { } id ? !HasUnsavedSamplesOf(id) : IsDrained();
    }

    /// <summary>True while samples of the session <paramref name="sessionId"/> are not in the database yet.</summary>
    public bool HasUnsavedSamplesOf(int sessionId) =>
        _unsavedBySession.TryGetValue(sessionId, out var unsaved) && Volatile.Read(ref unsaved.Value) != 0;

    /// <summary>
    /// True only when there is genuinely nothing left to persist: the buffer is empty, the consumer
    /// is not mid-insert, and no failed batch is retained for retry. The last check is what makes
    /// <see cref="WaitForIdle"/> durability-correct — a batch whose commit failed lives in the
    /// consumer's local list, invisible to <see cref="_buffer"/>, and must not be reported as idle.
    /// </summary>
    private bool IsDrained() => _buffer.Count == 0 && !_consumerBusy && _pendingRetryCount == 0;

    /// <summary>
    /// True while samples are buffered, being written, or held for a retry after a failed commit.
    /// An app update waits on this: restarting now would lose them (#503).
    /// </summary>
    public bool HasUnsavedSamples => !IsDrained();

    /// <summary>
    /// Suspends the background consumer thread so no new database connections are opened.
    /// Must be followed by <see cref="ResumeConsumer"/>.
    /// </summary>
    public void SuspendConsumer()
    {
        _consumerGate.Reset();
        // Give the consumer time to finish any in-flight DB operation
        Thread.Sleep(200);
    }

    /// <summary>
    /// Resumes the background consumer thread after a <see cref="SuspendConsumer"/> call.
    /// </summary>
    public void ResumeConsumer()
    {
        _consumerGate.Set();
    }
    #endregion

    #region Test Seam
    /// <summary>
    /// Whether the background consumer thread is still running. Exposed for tests to confirm that
    /// <see cref="Dispose"/> joins the thread cleanly.
    /// </summary>
    internal bool IsConsumerThreadAlive => _consumerThread.IsAlive;

    /// <summary>
    /// Number of samples drained from the buffer but not yet committed — non-zero while a batch is
    /// in flight or retained for retry after a failed commit. Exposed so failure-injection tests can
    /// observe a stranded batch deterministically rather than racing the consumer's poll interval.
    /// </summary>
    internal int PendingRetryCount => _pendingRetryCount;
    #endregion

    #region IDisposable
    /// <summary>
    /// Signals the consumer thread to stop, completes the producer side, and waits up to two
    /// seconds for the thread to exit before releasing the buffer and synchronization primitives.
    /// Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _consumerCts.Cancel();
        _buffer.CompleteAdding();
        _consumerThread?.Join(TimeSpan.FromSeconds(2));
        _buffer.Dispose();
        _consumerCts.Dispose();
        _consumerGate.Dispose();
    }
    #endregion
}
