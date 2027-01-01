namespace Daqifi.Desktop.Logger;

/// <summary>
/// The one owner of "who may write sessions into the database file now" in this app (#682).
/// DELETE ALL's purge replaces the file; an import writes sessions into it. The two must not
/// overlap: an import that writes while the purge moves the file fails with "disk I/O error" and
/// then writes on into the new file, and an import that writes into the new file before the purge
/// ends is deleted with it (#682 review).
/// </summary>
/// <remarks>
/// <para>A recording start claims an import too, while it saves its session row on another thread
/// (review of #914): a purge in that time would delete the row the recording then records into.</para>
/// <para>So does a late try to save the sample count of a recording (<see cref="TryBeginLateSave"/>, #1676).</para>
/// <para>Every import entry point claims an import before it writes, and the purge claims the store
/// before it starts. A claim is atomic, so there is no window between a check and the work. Imports
/// may overlap each other (two devices at once); the purge needs the store to itself. Dispose the
/// claim when the work ends, success or failure.</para>
/// <para>One instance per app shell (<c>DaqifiViewModel</c>), shared by the DEVICE LOGS pane, the
/// Logged Data pane and the import of earlier sessions. It does not cover a second DAQiFi process;
/// see <c>DatabaseMigrator.ReplaceWithEmptyDatabase</c>.</para>
/// <para>The phone has <see cref="Phone"/>. Its deletes replace no file, so they do not claim the
/// store. They only look for a running import, because a delete would take the row that it writes.</para>
/// <para>The rewrite that lets a delete give its space back (#1039) needs the store too, but it is
/// only housekeeping: it stops when anything else wants the store (<see cref="TryBeginRewrite"/>).</para>
/// </remarks>
public sealed class SessionStoreGate
{
    /// <summary>What an import that DELETE ALL, or the rewrite after a delete, holds back tells the user.</summary>
    public const string WaitForDeleteAll = "DAQiFi is finishing a delete. Import again in a few seconds.";

    /// <summary>
    /// How long an import or a recording start waits for a rewrite to stop. It stops in some 20 ms,
    /// or not at all while SQLite writes its result. The caller can be the UI thread, so the wait is short.
    /// </summary>
    internal static readonly TimeSpan RewriteStopLimit = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The phone's one gate, for both halves of its Storage tab. The phone has no shell view model
    /// that lives as long as the process, and an import goes on when Android makes the view again.
    /// </summary>
    public static SessionStoreGate Phone { get; } = new();

    private readonly Lock _sync = new();
    private int _imports;
    private int _unfinishedImports;
    private bool _purging;
    private Rewrite? _rewrite;

    /// <summary>True while at least one import holds a claim.</summary>
    public bool IsImportRunning
    {
        get { lock (_sync) { return _imports > 0; } }
    }

    /// <summary>
    /// True while an import of the user runs. Not for the start of a recording or a late save, which hold the same claim.
    /// </summary>
    internal bool HasUnfinishedImport
    {
        get { lock (_sync) { return _unfinishedImports > 0; } }
    }

    /// <summary>The rewrite that holds the store now, or null. For tests.</summary>
    internal Rewrite? RunningRewrite
    {
        get { lock (_sync) { return _rewrite; } }
    }

    /// <summary>
    /// An import gave its claim back: it stored its session, failed or was cancelled. The phone reads
    /// its session list again then. Raised on the thread of the import.
    /// </summary>
    public event Action? ImportEnded;

    /// <summary>
    /// Claims a place for an import. Null while DELETE ALL holds the store, or a rewrite that did not
    /// stop in <see cref="RewriteStopLimit"/>: the import must not start.
    /// </summary>
    public IDisposable? TryBeginImport() => Begin(isImport: true);

    /// <summary>
    /// The same claim for the start of a recording. Its end does not raise
    /// <see cref="ImportEnded"/>, which would read the phone's session list again at each start.
    /// </summary>
    internal IDisposable? TryBeginRecordingStart() => Begin(isImport: false);

    /// <summary>
    /// The same claim for a late try to save the sample count of a recording. Null while anything else has the
    /// store to itself. It does not stop a rewrite, because that gives space back, and a full storage is the usual
    /// reason for the late try.
    /// </summary>
    internal IDisposable? TryBeginLateSave()
    {
        lock (_sync)
        {
            if (_purging || _rewrite is not null) { return null; }
            _imports++;
        }

        return new Claim(() => { lock (_sync) { _imports--; } });
    }

    private Claim? Begin(bool isImport)
    {
        Rewrite? rewrite;
        lock (_sync) { rewrite = _rewrite; }
        rewrite?.Stop().Wait(RewriteStopLimit);

        lock (_sync)
        {
            if (_purging || _rewrite is not null) { return null; }
            _imports++;
            if (isImport) { _unfinishedImports++; }
        }

        return new Claim(() =>
        {
            lock (_sync)
            {
                _imports--;
                if (isImport) { _unfinishedImports--; }
            }

            if (isImport) { ImportEnded?.Invoke(); }
        });
    }

    /// <summary>
    /// Claims the store for DELETE ALL's purge. Null while an import (or another purge) holds a claim:
    /// the purge must not start. While the claim is held, no import can start. A rewrite is told to
    /// stop, and <see cref="DeletedSamplePurge.Stop"/>, which the purge calls first, waits for its end.
    /// </summary>
    public IDisposable? TryBeginPurge()
    {
        lock (_sync)
        {
            if (_purging || _imports > 0) { return null; }
            _purging = true;
            _rewrite?.Stop();
        }

        return new Claim(() => { lock (_sync) { _purging = false; } });
    }

    /// <summary>
    /// Claims the store for a rewrite of the database file. Null while anything else holds a claim.
    /// The holder must end soon after its <see cref="Rewrite.Stopping"/> is cancelled.
    /// </summary>
    internal Rewrite? TryBeginRewrite()
    {
        lock (_sync)
        {
            if (_purging || _imports > 0 || _rewrite is not null) { return null; }
            return _rewrite = new Rewrite(this);
        }
    }

    /// <summary>The claim of a rewrite. Dispose it when the rewrite has ended.</summary>
    internal sealed class Rewrite(SessionStoreGate gate) : IDisposable
    {
        // Not disposed: Stop can still use it after the end, and it holds no OS handle.
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Stopping => _stopping.Token;

        /// <summary>Tells the rewrite to stop. The result completes at its end.</summary>
        public Task Stop()
        {
            _stopping.Cancel();
            return _ended.Task;
        }

        public void Dispose()
        {
            lock (gate._sync) { if (gate._rewrite == this) { gate._rewrite = null; } }
            _ended.TrySetResult();
        }
    }

    /// <summary>Releases once, however many times it is disposed.</summary>
    private sealed class Claim(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
