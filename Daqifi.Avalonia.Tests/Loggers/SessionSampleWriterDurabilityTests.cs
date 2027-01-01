using System.Collections.Concurrent;
using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <see cref="SessionSampleWriter"/> — the one path every logged sample takes to disk.
///
/// <para>Everything the user keeps from a logging run goes through this class: <c>DatabaseLogger</c>
/// hands it each <see cref="DataSample"/> and delegates its whole buffer surface
/// (<c>ClearBuffer</c>/<c>DiscardPendingBatch</c>/<c>WaitForIdle</c>/<c>SuspendConsumer</c>/
/// <c>ResumeConsumer</c>) straight through. It is also, alone among the write path, a hand-rolled
/// durability machine: a batch whose commit fails is retained outside the buffer and retried, the
/// retries are backed off exponentially, a waiting <c>WaitForIdle</c> caller overrides that backoff,
/// and a delete-all purge can ask for the retained batch to be dropped. None of that had a test.
/// The class even carries three <c>internal</c> members whose XML docs say they are "exposed for
/// tests" — <see cref="SessionSampleWriter.PendingRetryCount"/>,
/// <c>PollsUntilRetry</c> (since deleted: no test needs it) and
/// <see cref="SessionSampleWriter.IsConsumerThreadAlive"/> — and nothing in the suite referenced any
/// of them, so the seams were there and the tests were not.</para>
///
/// <para>What is at stake if any of it breaks is not an exception the user would see: it is samples
/// that quietly never land (a retained batch abandoned), the same samples landing twice (a batch
/// cleared before its commit proved), a <c>SampleCount</c> persisted from a <c>WaitForIdle</c> that
/// reported idle while rows were still stranded, or a purged database repopulated from a batch that
/// outlived it. So these tests are written against outcomes — rows in the database, attempts against
/// it, what reached the log — rather than against the fields that produce them.</para>
///
/// <para>The failure injected is a <see cref="IDbContextFactory{TContext}.CreateDbContext"/> that
/// throws, which is what a locked or unwritable data directory does and the same seam
/// <c>DeleteAllSessionsRecoveryTests</c> uses. It lands inside the consumer's <c>try</c>, so the
/// production frames under test are the real ones.</para>
///
/// <para>The consumer polls every 100ms, so several of these tests are necessarily wall-clock bound.
/// They are written to assert on relative outcomes (attempts in a window versus attempts in an equal
/// quiet window) rather than absolute timings wherever a relative form was available.</para>
///
/// <para>Each test runs with both formats of the stored samples.</para>
/// </summary>
public abstract class SessionSampleWriterDurabilityTests : IDisposable
{
    public sealed class InRows() : SessionSampleWriterDurabilityTests(compact: false);

    public sealed class InChunks() : SessionSampleWriterDurabilityTests(compact: true);

    private readonly bool _compact;

    /// <summary>The one session every sample in this fixture belongs to.</summary>
    private const int SessionId = 1;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "sample-writer-" + Guid.NewGuid().ToString("N"));

    private readonly FailableContexts _contexts;
    private readonly RecordingAppLogger _appLogger = new();
    private long _nextTick = DateTime.UtcNow.Ticks;

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private SessionSampleWriterDurabilityTests(bool compact)
    {
        _compact = compact;
        Directory.CreateDirectory(_directory);
        _contexts = new FailableContexts(DatabasePath);

        using (var context = Verification())
        {
            context.Database.EnsureCreated();

            // Samples carry a required foreign key to their session, so one has to exist before
            // any of them can be committed.
            context.Sessions.Add(new LoggingSession
            {
                ID = SessionId,
                Name = "Sample writer fixture",
                SessionStart = DateTime.UtcNow
            });
            context.SaveChanges();
        }
    }

    public void Dispose()
    {
        // Nothing to unpool first: TestDatabase's connections are not pooled, so each one has
        // already released its handle on the file by the time it is disposed.
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    /// <summary>
    /// The baseline the rest of this file stands on: a sample handed to the producer is on disk,
    /// with its value intact, once <see cref="SessionSampleWriter.WaitForIdle"/> says the buffer has
    /// drained. Everything below is a variation on this sentence failing to hold.
    /// </summary>
    [Fact]
    public void A_buffered_sample_reaches_the_database()
    {
        using var writer = NewWriter();

        writer.Add(Sample(1.5));
        writer.Add(Sample(2.5));

        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(10)), "the writer did not drain");

        using var context = Verification();
        Assert.Equal([1.5, 2.5], context.AllSamples().Select(sample => sample.Value));
        Assert.Equal([_compact], context.AreCompact());
    }

    /// <summary>
    /// An app update restarts the app, so it waits while <see cref="SessionSampleWriter.HasUnsavedSamples"/>
    /// is true (#503). It must stay true while a failed batch is held for retry, which lives outside
    /// the buffer, and clear once that batch lands.
    /// </summary>
    [Fact]
    public async Task Unsaved_samples_are_reported_until_they_land()
    {
        using var writer = NewWriter();
        Assert.False(writer.HasUnsavedSamples);

        _contexts.FailCreates = true;
        writer.Add(Sample(1.5));
        Assert.True(writer.HasUnsavedSamples);

        // A second attempt shows that the first one failed and that the consumer still holds the batch.
        await Eventually.True(() => _contexts.CreateCount >= 2, "the failed batch was not retried");
        Assert.True(writer.HasUnsavedSamples);

        _contexts.FailCreates = false;
        writer.WaitForIdle(TimeSpan.FromSeconds(10));

        Assert.False(writer.HasUnsavedSamples);
        using var context = Verification();
        Assert.Single(context.AllSamples());
    }

    /// <summary>
    /// A database that takes nothing for some time is told one time, and again when it takes the samples. Before, only
    /// the text log knew it, and the screen went on as if it recorded.
    /// </summary>
    [Fact]
    public async Task A_database_that_stays_away_is_told_one_time_and_so_is_its_return()
    {
        var told = new ConcurrentQueue<SavingFault?>();
        using var writer = new SessionSampleWriter(
            _contexts, _appLogger, () => _compact, pollMilliseconds: 10, tellFaultAfter: TimeSpan.FromMilliseconds(300));
        writer.FaultChanged += told.Enqueue;
        writer.FaultChanged += _ => throw new InvalidOperationException("A listener that fails must not stop the writer.");
        writer.Add(Sample(1));
        await Eventually.True(() => CountSamples() == 1, "the first sample was not stored");
        Assert.Empty(told);

        var before = DateTime.Now;
        _contexts.FailCreates = true;
        writer.Add(Sample(2));
        await Eventually.True(() => !told.IsEmpty, "nobody was told");
        var fault = Assert.Single(told);
        Assert.NotNull(fault);
        Assert.Same(fault, writer.Fault);
        Assert.InRange(fault.Since, before, DateTime.Now - TimeSpan.FromMilliseconds(250));
        var attempts = _contexts.CreateCount;
        await Eventually.True(() => _contexts.CreateCount > attempts, "it does not try again");
        Assert.Single(told);

        _contexts.FailCreates = false;
        await Eventually.True(() => told.Count == 2, "nobody was told of the return");
        Assert.Null(told.Last());
        Assert.Null(writer.Fault);
        Assert.Equal(2, CountSamples());
    }

    /// <summary>A lock of a moment is no news: it ends by itself, and nothing is lost.</summary>
    [Fact]
    public async Task A_short_failure_is_not_told()
    {
        var told = 0;
        using var writer = NewWriter();
        writer.FaultChanged += _ => told++;
        _contexts.FailCreates = true;
        writer.Add(Sample(1));
        await Eventually.True(() => _contexts.CreateCount >= 2, "the failed batch was not retried");
        _contexts.FailCreates = false;
        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, told);
    }

    /// <summary>
    /// The durability contract in one test: a batch whose commit fails is not lost, and when the
    /// database comes back it lands EXACTLY once.
    ///
    /// <para>Both halves matter and they pull in opposite directions. Clearing the batch before the
    /// commit is proved loses the samples outright; clearing it after a commit that actually
    /// succeeded but whose disposal then threw would write every row twice — a session showing
    /// double the samples it recorded, each timestamp duplicated. The production code threads that
    /// needle by clearing inside the <c>using</c>, immediately after <c>transaction.Commit()</c>,
    /// and this pins the outcome rather than the placement.</para>
    /// </summary>
    [Fact]
    public async Task A_batch_whose_commit_fails_is_retried_and_lands_exactly_once()
    {
        _contexts.FailCreates = true;
        using var writer = NewWriter();

        writer.Add(Sample(1));
        writer.Add(Sample(2));
        writer.Add(Sample(3));

        // Drained out of the buffer and stranded in the consumer's own batch — invisible to the
        // buffer count, which is exactly why the writer tracks it separately.
        await Eventually.True(
            () => writer.PendingRetryCount == 3,
            "the failed batch was never retained",
            saw: () => writer.PendingRetryCount);
        Assert.Equal(0, CountSamples());

        _contexts.FailCreates = false;
        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        Assert.Equal(0, writer.PendingRetryCount);

        // Per-sample identity, not a row count: three rows is also what you get from dropping one
        // sample and writing another twice, which is precisely the corruption this test exists to
        // catch. Each submitted value must be present exactly once.
        using var context = Verification();
        Assert.Equal(
            [1d, 2d, 3d],
            context.AllSamples().Select(sample => sample.Value));
    }

    /// <summary>
    /// <see cref="SessionSampleWriter.WaitForIdle"/> must not report idle while a failed batch is
    /// still held, because its caller acts on the answer: <c>LoggingManager</c> follows it with a
    /// <c>SELECT COUNT(*)</c> and persists the result as the session's <c>SampleCount</c>. A
    /// premature return there writes an undercount that the null-only backfill never repairs — the
    /// session list shows the wrong number for that run forever.
    ///
    /// <para>A stranded batch lives outside <c>_buffer</c>, so a drained-buffer test alone would
    /// pass while the rows were still in the air. What this asserts is that the call consumed its
    /// whole timeout rather than returning on an empty buffer.</para>
    /// </summary>
    [Fact]
    public async Task WaitForIdle_does_not_report_idle_while_a_failed_batch_is_stranded()
    {
        _contexts.FailCreates = true;
        using var writer = NewWriter();

        writer.Add(Sample(1));
        await Eventually.True(() => writer.PendingRetryCount > 0, "the failed batch was never retained");

        var stopwatch = Stopwatch.StartNew();
        var drained = writer.WaitForIdle(TimeSpan.FromMilliseconds(600));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed >= TimeSpan.FromMilliseconds(550),
            $"WaitForIdle returned after {stopwatch.ElapsedMilliseconds}ms with rows still unwritten");
        Assert.False(drained, "WaitForIdle reported a drained writer while a batch was stranded");
        Assert.True(writer.PendingRetryCount > 0, "the batch was committed against a failing database");
        Assert.Equal(0, CountSamples());
    }

    /// <summary>
    /// The retry backoff is bounded at ~5s per attempt, which is longer than the timeouts its own
    /// callers use — so a database that recovers while <see cref="SessionSampleWriter.WaitForIdle"/>
    /// is waiting would otherwise sit out the cooldown and let the caller time out anyway, persisting
    /// the undercount the previous test describes. The writer answers that by ignoring the cooldown
    /// entirely while a caller is waiting.
    ///
    /// <para>Asserted as a rate, not a duration: the same wall-clock window is measured twice
    /// against a permanently failing database — once with nobody waiting, once inside
    /// <c>WaitForIdle</c> — and only the second may re-attempt. Comparing the two windows makes the
    /// test independent of how fast the machine happens to be, which an absolute deadline would
    /// not be.</para>
    /// </summary>
    [Fact]
    public async Task WaitForIdle_overrides_the_retry_backoff_so_a_recovered_database_is_not_left_waiting()
    {
        _contexts.FailCreates = true;
        using var writer = NewWriter();

        writer.Add(Sample(1));

        // Five failed attempts puts the cooldown at 16 polls (~1.6s), comfortably longer than
        // either measurement window below.
        await Eventually.True(() => _contexts.CreateCount >= 5, "the batch was not retried", saw: () => _contexts.CreateCount);

        var beforeQuietWindow = _contexts.CreateCount;
        Thread.Sleep(1000);
        var quietAttempts = _contexts.CreateCount - beforeQuietWindow;

        var beforeExpeditedWindow = _contexts.CreateCount;
        writer.WaitForIdle(TimeSpan.FromMilliseconds(1000));
        var expeditedAttempts = _contexts.CreateCount - beforeExpeditedWindow;

        Assert.True(
            expeditedAttempts >= quietAttempts + 2,
            $"the backoff was not overridden: {quietAttempts} attempt(s) while nobody waited, " +
            $"{expeditedAttempts} while WaitForIdle did");
    }

    /// <summary>
    /// The delete-all purge's half of the contract. <c>ClearBuffer</c> empties the producer buffer,
    /// but a batch stranded by a failed commit lives in the consumer's own list and survives it —
    /// so without <c>DiscardPendingBatch</c> the purge would wipe the database, recreate the schema,
    /// and then have the consumer helpfully re-insert rows belonging to sessions the user just
    /// deleted, into a database whose session rows are gone.
    ///
    /// <para>The drop is asynchronous — the consumer honors it the next time it passes the suspend
    /// gate, before any insert — so what is pinned is that the batch is gone by the time the writer
    /// is idle again, and that nothing of it reached the database even though the database was
    /// healed first.</para>
    /// </summary>
    [Fact]
    public async Task DiscardPendingBatch_drops_a_stranded_batch_so_a_purge_cannot_repopulate_the_database()
    {
        _contexts.FailCreates = true;
        using var writer = NewWriter();

        writer.Add(Sample(1));
        writer.Add(Sample(2));
        await Eventually.True(
            () => writer.PendingRetryCount == 2,
            "the failed batch was never retained",
            saw: () => writer.PendingRetryCount);

        // Exactly the sequence LoggingSessionListViewModel's purge issues.
        writer.SuspendConsumer();
        writer.ClearBuffer();
        writer.DiscardPendingBatch();

        // The database is healthy again from here on — so a batch that was NOT dropped would
        // succeed, which is what makes this test able to fail.
        _contexts.FailCreates = false;
        writer.ResumeConsumer();

        await Eventually.True(() => writer.PendingRetryCount == 0, "the stranded batch was never dropped");

        writer.WaitForIdle(TimeSpan.FromSeconds(5));
        Assert.Equal(0, CountSamples());
    }

    /// <summary>
    /// The other half of the purge: samples still in the producer buffer when the user deletes
    /// everything must not arrive afterwards. Suspending first is what makes the clear meaningful —
    /// the consumer drains every 100ms otherwise — and it is the order the purge uses.
    /// </summary>
    [Fact]
    public void ClearBuffer_under_suspension_drops_samples_that_never_reached_the_database()
    {
        using var writer = NewWriter();

        writer.SuspendConsumer();

        writer.Add(Sample(1));
        writer.Add(Sample(2));
        writer.Add(Sample(3));
        writer.ClearBuffer();

        writer.ResumeConsumer();
        writer.WaitForIdle(TimeSpan.FromSeconds(5));

        Assert.Equal(0, CountSamples());
        Assert.Equal(0, writer.PendingRetryCount);
    }

    /// <summary>
    /// A persistently failing database must not flood the log — and, because <c>Error</c> also
    /// reports to Sentry, must not flood Sentry — at the consumer's ~10Hz poll rate. Only the first
    /// failure of a streak is reported, and the recovery is reported once when the batch finally
    /// commits, so a support log shows "it broke, then it came back" rather than several hundred
    /// identical lines.
    ///
    /// <para>The recovery line is the part that could rot silently: it is emitted on the
    /// proven-commit path, inside the <c>using</c>, so that a context or transaction whose disposal
    /// throws cannot swallow it and leave the streak looking unresolved.</para>
    /// </summary>
    [Fact]
    public async Task A_streak_of_failures_is_reported_once_and_so_is_the_recovery()
    {
        _contexts.FailCreates = true;
        using var writer = NewWriter();

        writer.Add(Sample(1));
        await Eventually.True(() => _contexts.CreateCount >= 4, "the batch was not retried", saw: () => _contexts.CreateCount);

        Assert.Single(_appLogger.Errors);

        _contexts.FailCreates = false;
        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        Assert.Equal(1, CountSamples());
        Assert.Single(_appLogger.Errors);
        Assert.Contains("recovered", Assert.Single(_appLogger.Informations), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Shutdown. The consumer thread must actually exit — it holds a database connection and the
    /// app's data directory, and a survivor would keep writing into a database the next run is
    /// migrating — and a producer that outlives the writer must not throw, because
    /// <c>DatabaseLogger.Log</c> is called from the device message thread and cannot know that
    /// shutdown has already run.
    /// </summary>
    [Fact]
    public void Disposing_stops_the_consumer_and_leaves_the_producer_harmless()
    {
        var writer = NewWriter();

        writer.Add(Sample(1));
        writer.WaitForIdle(TimeSpan.FromSeconds(10));
        Assert.Equal(1, CountSamples());

        writer.Dispose();

        Assert.False(writer.IsConsumerThreadAlive, "the consumer thread outlived Dispose");

        // Both are things the app does on the way down: a late sample from the device thread, and a
        // second Dispose from a disposal path that runs twice.
        writer.Add(Sample(2));
        writer.Dispose();

        Thread.Sleep(300);
        Assert.Equal(1, CountSamples());
    }

    /// <summary>
    /// The replacement for PR #247's <c>CHARACTERIZATION, NOT APPROVAL</c> test, which pinned the
    /// opposite outcome: there, one <see cref="double.NaN"/> reading meant the five ordinary samples
    /// offered after it never reached disk, and the whole session sat in memory behind a single
    /// Error line. Its doc comment said its replacement should assert that the five good samples
    /// land. This is that assertion.
    ///
    /// <para>What changed is not the consumer's retry rule — "never abandon the batch" is still
    /// right for the failures it was written against, a full disk or a file another process has
    /// open, because those end and the rows are still wanted when they do. What changed is that the
    /// writer no longer accepts a row that would make the rule a trap. A batch retained for retry
    /// can now only contain rows the database could commit, so retrying it can eventually
    /// succeed.</para>
    ///
    /// <para>The failing row costs exactly itself: one reading, not the session. And nothing is
    /// logged as an <c>Error</c>, because nothing failed — the database was healthy throughout and
    /// every storable row landed.</para>
    /// </summary>
    [Fact]
    public void A_row_the_database_will_never_accept_costs_only_that_row()
    {
        // The database is healthy throughout: the failure is the row, not the storage.
        using var writer = NewWriter();

        writer.Add(Sample(double.NaN));

        // Five perfectly ordinary samples, offered after the bad one.
        for (var value = 1; value <= 5; value++)
        {
            writer.Add(Sample(value));
        }

        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        using var context = Verification();
        Assert.Equal(
            [1d, 2d, 3d, 4d, 5d],
            context.AllSamples().Select(sample => sample.Value));

        // Nothing stranded, so WaitForIdle above returned on a genuinely empty writer rather than
        // on its timeout, and LoggingManager's SampleCount COUNT sees the real total.
        Assert.Equal(0, writer.PendingRetryCount);
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// The other half of the fix: the user has to be able to find out. Dropping the reading silently
    /// would trade one loud failure for a quiet one — a channel that is producing nothing usable
    /// would show up only as a gap in exported data, which is indistinguishable from a channel that
    /// was not recording.
    ///
    /// <para>So the report names the reading it dropped — which device, which channel, what value —
    /// rather than saying only that something was refused.</para>
    /// </summary>
    [Fact]
    public void The_first_dropped_row_is_reported_with_the_channel_it_came_from()
    {
        using var writer = NewWriter();

        writer.Add(Sample(double.NaN));
        writer.WaitForIdle(TimeSpan.FromSeconds(5));

        var warning = Assert.Single(_appLogger.Warnings);
        Assert.Contains("Test Device", warning, StringComparison.Ordinal);
        Assert.Contains("AI0", warning, StringComparison.Ordinal);
        Assert.Contains("NaN", warning, StringComparison.Ordinal);

        // A dropped reading is not a failure of the write path, and reporting it as one would put a
        // healthy session into Sentry.
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// A broken channel does not produce one bad reading, it produces every reading — so a
    /// report-the-first-and-fall-silent rule (the one the consumer's failure streak uses, and the
    /// one that left #247's session with a single line) would hide the size of the loss, while
    /// reporting every drop would flood NLog and Sentry at the sample rate.
    ///
    /// <para>The rate chosen is a new power of ten: a hundred lost readings are three lines, a
    /// million are seven, and each one carries the running total. This pins the rate as well as the
    /// fact of reporting, because a rule that degenerates to either extreme is the defect.</para>
    /// </summary>
    [Fact]
    public void Every_reading_of_a_broken_channel_being_dropped_keeps_being_reported()
    {
        using var writer = NewWriter();

        for (var i = 0; i < 100; i++)
        {
            writer.Add(Sample(double.NaN));
        }

        writer.WaitForIdle(TimeSpan.FromSeconds(5));

        Assert.Equal(3, _appLogger.Warnings.Count);
        Assert.Contains("100", _appLogger.Warnings[2], StringComparison.Ordinal);
        Assert.Equal(0, CountSamples());
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// The guard has to stay as narrow as the constraint that motivates it. SQLite's REAL has no
    /// representation for <see cref="double.NaN"/> and Microsoft.Data.Sqlite refuses it outright
    /// ("Cannot store 'NaN' values."), but the infinities, <see cref="double.MaxValue"/> and
    /// <see cref="double.Epsilon"/> are all stored without complaint — so refusing them would be the
    /// writer discarding readings the database would have kept, on its own opinion about what a
    /// meaningful reading is.
    ///
    /// <para>That is why the check is <c>IsNaN</c> and not <c>IsFinite</c>, even though
    /// <c>AbstractChannel.ActiveSample</c> uses <c>IsFinite</c> for its own, different purpose
    /// (deciding whether a user's scaling expression produced a usable result). Whether an infinite
    /// reading should reach the plot and the exported data is a question for whatever produced it;
    /// it is not a storage question, and this class only answers storage questions.</para>
    ///
    /// <para>This test also documents the measurement the guard rests on: it fails if a future
    /// Microsoft.Data.Sqlite starts refusing one of these too, which would mean the guard has to
    /// grow.</para>
    /// </summary>
    [Fact]
    public void The_extreme_values_the_database_does_accept_are_still_stored()
    {
        using var writer = NewWriter();

        writer.Add(Sample(double.PositiveInfinity));
        writer.Add(Sample(double.NegativeInfinity));
        writer.Add(Sample(double.MaxValue));
        writer.Add(Sample(double.Epsilon));

        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        using var context = Verification();
        Assert.Equal(
            [double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, double.Epsilon],
            context.AllSamples().Select(sample => sample.Value));

        Assert.Equal(0, writer.PendingRetryCount);
        Assert.Empty(_appLogger.Warnings);
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// The same shape as the NaN row, reached a different way: a null in the batch faults the bulk
    /// insert before any SQL is generated, every time it is retried, so it wedges the writer exactly
    /// as a NaN did. <c>DatabaseLogger.Log</c> is a public <c>ILogger</c> member and only one of its
    /// call sites null-checks, so this is the second way an unstorable row can arrive.
    ///
    /// <para>It is pinned here because the invariant the fix installs is about the batch, not about
    /// doubles: no row in the buffer can be rejected on account of its own contents.</para>
    /// </summary>
    [Fact]
    public void A_null_sample_is_refused_at_the_door_rather_than_faulting_every_later_batch()
    {
        using var writer = NewWriter();

        writer.Add(null!);
        writer.Add(Sample(1));

        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        Assert.Equal(1, CountSamples());
        Assert.Equal(0, writer.PendingRetryCount);
        Assert.Single(_appLogger.Warnings);
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// The third way a row can be permanently unstorable, and the one that must NOT be answered by
    /// dropping it. All four text columns are <c>NOT NULL</c>, so a sample whose
    /// <c>DeviceName</c> came through null fails the insert on the constraint every time it is
    /// retried — but the reading itself is perfectly good, and a device whose <c>Name</c> is null is
    /// null for every one of its samples, so dropping them would lose that device's entire session:
    /// the exact failure this change exists to prevent, merely relocated.
    ///
    /// <para>The label is therefore filled in and the reading is kept, which is the same answer
    /// <c>LoggingManager.BuildSessionDeviceMetadata</c> already gives for a null device name on the
    /// sibling table (<c>device.Name ?? string.Empty</c>) — so this is the house policy, not a new
    /// one invented here. The good sample offered afterwards proves the writer was never
    /// wedged.</para>
    /// <para>The device has no serial: only then does the row store the device name (#994).</para>
    /// </summary>
    [Fact]
    public void A_reading_missing_a_required_label_keeps_its_value_instead_of_wedging_the_writer()
    {
        using var writer = NewWriter();

        writer.Add(new DataSample
        {
            LoggingSessionID = SessionId,
            Value = 7.5,
            TimestampTicks = Interlocked.Increment(ref _nextTick),
            DeviceName = null!,
            ChannelName = "AI0",
            DeviceSerialNo = string.Empty,
            Color = "#FF2196F3"
        });
        writer.Add(Sample(1));

        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        using var context = Verification();
        var rows = context.AllSamples();
        Assert.Equal([7.5, 1d], rows.Select(row => row.Value).ToList());
        Assert.Equal(string.Empty, rows[0].DeviceName);

        Assert.Equal(0, writer.PendingRetryCount);
        Assert.Single(_appLogger.Warnings);
        Assert.Empty(_appLogger.Errors);
    }

    /// <summary>
    /// Issue #994: a row of a device with a serial does not store the device name. The session
    /// stores it once (<c>SessionDeviceMetadata</c>), and on every row it was about 20 of the 104
    /// bytes of a sample. The value, time, channel, serial, colour and type stay on the row, and the
    /// sample the caller holds (the one the live plot draws) keeps its device name.
    /// </summary>
    [Fact]
    public void A_row_of_a_device_with_a_serial_stores_no_device_name()
    {
        using var writer = NewWriter();
        var offered = Sample(2.5);

        writer.Add(offered);
        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        using var context = Verification();
        var row = Assert.Single(context.AllSamples());
        Assert.Equal(string.Empty, row.DeviceName);
        Assert.Equal(
            ("AI0", "SN0001", "#FF2196F3", 2.5, offered.TimestampTicks),
            (row.ChannelName, row.DeviceSerialNo, row.Color, row.Value, row.TimestampTicks));
        Assert.Equal(offered.Type, row.Type);

        Assert.Equal("Test Device", offered.DeviceName);
        Assert.Empty(_appLogger.Warnings);
    }

    /// <summary>
    /// A device with no serial keeps its device name on the row (#994). Two such devices share one
    /// metadata row, so the name is what keeps their samples apart.
    /// </summary>
    [Fact]
    public void A_row_of_a_device_with_no_serial_keeps_its_device_name()
    {
        using var writer = NewWriter();

        writer.Add(new DataSample
        {
            LoggingSessionID = SessionId,
            Value = 3.5,
            TimestampTicks = Interlocked.Increment(ref _nextTick),
            DeviceName = "COM7",
            ChannelName = "AI0",
            DeviceSerialNo = string.Empty,
            Color = "#FF2196F3"
        });
        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        using var context = Verification();
        var row = Assert.Single(context.AllSamples());
        Assert.Equal(("COM7", "#FF2196F3"), (row.DeviceName, row.Color));
        Assert.Empty(_appLogger.Warnings);
    }

    /// <summary>
    /// The device name of a device with a serial is not stored, so a null there is no longer a
    /// missing label: nothing is reported, and the reading is stored.
    /// </summary>
    [Fact]
    public void A_null_device_name_of_a_device_with_a_serial_is_not_reported()
    {
        using var writer = NewWriter();

        writer.Add(new DataSample
        {
            LoggingSessionID = SessionId,
            Value = 4.5,
            TimestampTicks = Interlocked.Increment(ref _nextTick),
            DeviceName = null!,
            ChannelName = "AI0",
            DeviceSerialNo = "SN0001",
            Color = "#FF2196F3"
        });
        writer.WaitForIdle(TimeSpan.FromSeconds(15));

        Assert.Equal(1, CountSamples());
        Assert.Empty(_appLogger.Warnings);
    }

    /// <summary>
    /// The rate limiter counts per device/channel, not per writer, because that is the unit that
    /// breaks. A single application-wide total would mean a channel that starts losing readings
    /// after some earlier channel had already lost a few gets no report of its own until an
    /// unrelated global threshold happens to be crossed — so a later, smaller loss could pass
    /// entirely unmentioned, which is the silence this change exists to remove.
    ///
    /// <para>Five drops on the first channel are one line (only the first is a power of ten). The
    /// second channel's very first drop is a line of its own.</para>
    /// </summary>
    [Fact]
    public void A_second_channel_that_starts_dropping_gets_its_own_first_report()
    {
        using var writer = NewWriter();

        for (var i = 0; i < 5; i++)
        {
            writer.Add(Sample(double.NaN, "AI0"));
        }

        writer.Add(Sample(double.NaN, "AI3"));

        writer.WaitForIdle(TimeSpan.FromSeconds(5));

        Assert.Equal(2, _appLogger.Warnings.Count);
        Assert.Contains("AI0", _appLogger.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("AI3", _appLogger.Warnings[1], StringComparison.Ordinal);
        Assert.Empty(_appLogger.Errors);
    }

    #region Fixture
    private SessionSampleWriter NewWriter() => new(_contexts, _appLogger, () => _compact);

    /// <summary>
    /// A sample belonging to the fixture's session. Timestamps ascend so a test can order by them
    /// without relying on insertion order.
    /// </summary>
    private DataSample Sample(double value) => Sample(value, "AI0");

    /// <summary>A sample on a named channel, for the tests that need two of them.</summary>
    private DataSample Sample(double value, string channelName) => new()
    {
        LoggingSessionID = SessionId,
        Value = value,
        TimestampTicks = Interlocked.Increment(ref _nextTick),
        DeviceName = "Test Device",
        ChannelName = channelName,
        DeviceSerialNo = "SN0001",
        Color = "#FF2196F3"
    };

    /// <summary>
    /// A context that bypasses <see cref="FailableContexts"/> entirely, so reading the database back
    /// neither counts as an attempt nor trips the injected failure.
    /// </summary>
    private LoggingContext Verification() => new(TestDatabase.Options(DatabasePath));

    private int CountSamples()
    {
        using var context = Verification();
        return context.AllSamples().Count;
    }

    /// <summary>
    /// The suite's usual SQLite context factory plus a switch that makes <c>CreateDbContext</c> fail
    /// the way a locked or unwritable data directory does, and a count of how many times the
    /// consumer has tried — which is how the backoff is observed without reading its own field.
    /// </summary>
    private sealed class FailableContexts(string databasePath) : IDbContextFactory<LoggingContext>
    {
        private int _createCount;
        private volatile bool _failCreates;

        /// <summary>Attempts made against the database, successful or not. Read from the test thread.</summary>
        internal int CreateCount => Volatile.Read(ref _createCount);

        /// <summary>While set, every attempt fails. Written from the test thread, read by the consumer.</summary>
        internal bool FailCreates
        {
            get => _failCreates;
            set => _failCreates = value;
        }

        public LoggingContext CreateDbContext()
        {
            Interlocked.Increment(ref _createCount);

            if (_failCreates)
            {
                throw new IOException("The process cannot access the file because it is being used by another process.");
            }

            return new LoggingContext(TestDatabase.Options(databasePath));
        }
    }
    #endregion
}
