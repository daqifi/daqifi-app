using Daqifi.Desktop.Common.Loggers;
using System.IO;

namespace Daqifi.Desktop.DiskSpace;

/// <summary>
/// Monitors available disk space on the drive containing the DAQiFi data directory
/// and raises events when predefined thresholds are crossed.
/// </summary>
public class DiskSpaceMonitor : IDiskSpaceMonitor
{
    #region Constants
    /// <summary>Pre-session warning: 500 MB.</summary>
    public const long PRE_SESSION_WARNING_BYTES = 500L * 1024 * 1024;

    /// <summary>Active session warning: 100 MB.</summary>
    public const long WARNING_THRESHOLD_BYTES = 100L * 1024 * 1024;

    /// <summary>Hard stop: 50 MB.</summary>
    public const long CRITICAL_THRESHOLD_BYTES = 50L * 1024 * 1024;

    private const int MONITOR_INTERVAL_MS = 15_000;
    #endregion

    #region Private Fields
    private readonly AppLogger _appLogger = AppLogger.Instance;
    private readonly string _monitoredPath;
    private readonly Func<string, long> _getAvailableFreeSpace;
    private readonly object _lock = new();
    private System.Threading.Timer? _timer;
    private bool _disposed;
    private bool _warningRaised;

    /// <summary>
    /// Identifies the current run of the timer. Bumped by every start and every stop, and handed
    /// to each timer as its callback state, so a tick can tell whether the run it belongs to is
    /// still the current one. Only ever touched under <see cref="_lock"/>.
    /// </summary>
    private long _generation;
    #endregion

    #region Events
    public event EventHandler<DiskSpaceEventArgs>? LowSpaceWarning;
    public event EventHandler<DiskSpaceEventArgs>? CriticalSpaceReached;
    #endregion

    #region Properties
    /// <summary>
    /// Whether monitoring is currently active — that is, whether a further tick will happen.
    /// False once <see cref="StopMonitoring"/> or <see cref="IDisposable.Dispose"/> has been
    /// called, and false after the critical threshold's hard stop, which ends monitoring too.
    /// </summary>
    public bool IsMonitoring => _timer != null;
    #endregion

    #region Constructor
    /// <summary>
    /// Creates a new disk space monitor for the specified path.
    /// </summary>
    /// <param name="monitoredPath">Path on the drive to monitor (typically the data directory).</param>
    public DiskSpaceMonitor(string monitoredPath)
        : this(monitoredPath, GetAvailableFreeSpaceForPath)
    {
    }

    /// <summary>
    /// Creates a new disk space monitor with an injectable free-space provider for testing.
    /// </summary>
    internal DiskSpaceMonitor(string monitoredPath, Func<string, long> getAvailableFreeSpace)
    {
        _monitoredPath = monitoredPath ?? throw new ArgumentNullException(nameof(monitoredPath));
        _getAvailableFreeSpace = getAvailableFreeSpace ?? throw new ArgumentNullException(nameof(getAvailableFreeSpace));
    }
    #endregion

    #region Public Methods
    /// <inheritdoc />
    public DiskSpaceCheckResult CheckPreLoggingSpace()
    {
        try
        {
            var available = GetAvailableSpace();
            var level = ClassifyLevel(available, preSession: true);

            _appLogger.Information($"Pre-logging disk space check: {available / (1024 * 1024)} MB available, level={level}");

            return new DiskSpaceCheckResult(available, level);
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Failed to check disk space — assuming OK to avoid blocking logging");
            return new DiskSpaceCheckResult(long.MaxValue, DiskSpaceLevel.Ok);
        }
    }

    /// <inheritdoc />
    public void StartMonitoring(bool suppressInitialWarning = false)
    {
        lock (_lock)
        {
            // A disposed monitor stays disposed. Without this the call created a fresh timer that
            // nothing could ever stop: Dispose has already latched _disposed, so a second Dispose
            // returns without touching it, and the timer went on probing the disk every 15 s for
            // the life of the process — holding this instance and its captured provider alive and
            // still able to raise CriticalSpaceReached into handlers the owner had torn down (#208).
            //
            // This returns rather than throwing ObjectDisposedException on purpose. The whole class
            // fails open — a probe that throws is swallowed in both CheckPreLoggingSpace and
            // OnTimerTick — and its one production call chain is DaqifiViewModel's IsLogging setter,
            // which is written both by a two-way bound toggle and by the disk-space hard stop's own
            // Dispatcher.UIThread.Post. An exception escaping that setter reaches the dispatcher and
            // ends the process; #183 and #214 are both that failure. Trading a leaked timer for a
            // new way to crash mid-session is not a trade this class should make.
            if (_disposed)
            {
                _appLogger.Warning("Ignoring StartMonitoring on a disposed disk space monitor");
                return;
            }

            if (_timer != null)
            {
                return;
            }

            _warningRaised = suppressInitialWarning;
            var generation = ++_generation;
            _timer = new System.Threading.Timer(OnTimerTick, generation, TimeSpan.Zero, TimeSpan.FromMilliseconds(MONITOR_INTERVAL_MS));
            _appLogger.Information("Disk space monitoring started");
        }
    }

    /// <inheritdoc />
    public void StopMonitoring()
    {
        lock (_lock)
        {
            if (_timer == null)
            {
                return;
            }

            _timer.Dispose();
            _timer = null;
            // Retire the run. Timer.Dispose() does not wait for a callback that is already
            // running, so a tick from this run can still be out on its probe; bumping the
            // generation is what tells it, when it finally lands, that it is stale.
            _generation++;
            _warningRaised = false;
            _appLogger.Information("Disk space monitoring stopped");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Under the lock so that the flag StartMonitoring now reads is written where that read
        // happens, rather than being published by nothing in particular. lock is reentrant, so the
        // StopMonitoring below takes it again on this same thread without ceremony.
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            StopMonitoring();
            _disposed = true;
        }

        GC.SuppressFinalize(this);
    }
    #endregion

    #region Private Methods
    private void OnTimerTick(object? state)
    {
        try
        {
            var available = GetAvailableSpace();
            var level = ClassifyLevel(available, preSession: false);

            lock (_lock)
            {
                // The probe above deliberately runs outside the lock, and it is the one slow
                // thing here — statvfs on a network mount can take a while. By the time it
                // lands, the run this tick belongs to may already have been stopped, restarted
                // or disposed, and the reading then describes a session that no longer exists.
                // Acting on it would tear down whichever timer is current NOW and report a hard
                // stop the current session never saw, which is exactly the restartability this
                // class is supposed to guarantee. Every start and stop retires the generation,
                // so a tick only ever acts on its own.
                if (state is not long generation || generation != _generation)
                {
                    return;
                }

                switch (level)
                {
                    case DiskSpaceLevel.Critical:
                        _appLogger.Warning($"Disk space critically low: {available / (1024 * 1024)} MB — triggering hard stop");

                        // Stop before raising, so the handler cannot see a monitor that is still
                        // armed and so no further tick is scheduled before the UI thread gets round
                        // to ending the session.
                        //
                        // This used to be _timer?.Change(Infinite, Infinite), which pauses the timer
                        // but leaves the field set. IsMonitoring is `_timer != null`, so it went on
                        // answering true for a monitor that would never tick again — and worse,
                        // StartMonitoring took its already-running early return, so the instance was
                        // only restartable if someone happened to call StopMonitoring first. Nothing
                        // in this class enforced that ordering (#208). Tearing the timer down here is
                        // the same guarantee the pause gave, and leaves the invariant true.
                        //
                        // Safe to call from the tick: lock is reentrant, and Timer.Dispose() from
                        // inside the timer's own callback returns without waiting (only the
                        // Dispose(WaitHandle) overload blocks).
                        StopMonitoring();

                        CriticalSpaceReached?.Invoke(this, new DiskSpaceEventArgs(available, DiskSpaceLevel.Critical));
                        break;

                    case DiskSpaceLevel.Warning when !_warningRaised:
                        _appLogger.Warning($"Disk space low: {available / (1024 * 1024)} MB");
                        _warningRaised = true;
                        LowSpaceWarning?.Invoke(this, new DiskSpaceEventArgs(available, DiskSpaceLevel.Warning));
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Error checking disk space during monitoring");
        }
    }

    private long GetAvailableSpace()
    {
        return _getAvailableFreeSpace(_monitoredPath);
    }

    internal static DiskSpaceLevel ClassifyLevel(long availableBytes, bool preSession)
    {
        if (availableBytes < CRITICAL_THRESHOLD_BYTES)
        {
            return DiskSpaceLevel.Critical;
        }

        if (availableBytes < WARNING_THRESHOLD_BYTES)
        {
            return DiskSpaceLevel.Warning;
        }

        if (preSession && availableBytes < PRE_SESSION_WARNING_BYTES)
        {
            return DiskSpaceLevel.PreSessionWarning;
        }

        return DiskSpaceLevel.Ok;
    }

    /// <summary>
    /// The default free-space provider: how much room is left on the volume that
    /// <paramref name="path"/> lives on.
    /// </summary>
    /// <remarks>
    /// This used to be <c>new DriveInfo(Path.GetPathRoot(path)!)</c>, which is correct on Windows
    /// — where <c>Path.GetPathRoot</c> returns the drive letter — and wrong
    /// everywhere else, because on Unix it returns <c>"/"</c> for every rooted path. Both desktop
    /// heads that are not Windows therefore measured the root filesystem no matter where the data
    /// directory actually was (#215). Handing <see cref="DriveInfo"/> the path itself fixes that:
    /// on Unix .NET resolves it with <c>statvfs</c>, which reports the filesystem the path is on;
    /// on Windows <see cref="DriveInfo"/> normalises a rooted path to its drive letter internally,
    /// so the answer there is unchanged.
    /// </remarks>
    internal static long GetAvailableFreeSpaceForPath(string path)
    {
        return new DriveInfo(ResolveVolumeProbePath(path)).AvailableFreeSpace;
    }

    /// <summary>
    /// Turns a configured data-directory path into a path that is safe to ask
    /// <see cref="DriveInfo"/> about, without changing which volume is being asked about.
    /// </summary>
    /// <remarks>
    /// Three things have to happen before the query, and none of them is optional:
    /// <list type="bullet">
    /// <item><description>
    /// <b>Absolutise.</b> <c>statvfs</c> on a relative path resolves it against the process's
    /// current directory, which is not necessarily where the data directory is; and the old code
    /// threw outright on one. <c>Path.GetFullPath</c> pins it.
    /// </description></item>
    /// <item><description>
    /// <b>Walk up to something that exists.</b> <c>statvfs</c> fails with <c>ENOENT</c> for a path
    /// that is not there, which .NET surfaces as <see cref="DriveNotFoundException"/>. The data
    /// directory is created at startup, but it can be deleted underneath a running app — and the
    /// nearest existing ancestor is on the same volume in every case that matters, so answering
    /// from it is both safe and strictly more informative than failing.
    /// </description></item>
    /// <item><description>
    /// <b>Follow a link.</b> Pointing the data directory at another volume through a symlink or a
    /// Windows junction is a normal way to move it. Unix would have followed it anyway inside
    /// <c>statvfs</c>; Windows would not, because <see cref="DriveInfo"/> reduces the path to its
    /// drive letter purely lexically.
    /// </description></item>
    /// </list>
    /// If nothing on the way up exists — only reachable on Windows, with a drive that is gone —
    /// the original full path is returned so that <see cref="DriveInfo"/> raises the real error
    /// rather than this method inventing an answer. The callers treat a throw as "space unknown"
    /// and fail open.
    /// </remarks>
    internal static string ResolveVolumeProbePath(string path)
    {
        var fullPath = Path.GetFullPath(path);

        for (string? candidate = fullPath; !string.IsNullOrEmpty(candidate); candidate = Path.GetDirectoryName(candidate))
        {
            if (Directory.Exists(candidate))
            {
                return ResolveLinkTarget(candidate);
            }
        }

        return fullPath;
    }

    /// <summary>
    /// The final target of <paramref name="directory"/> if it is a symlink or junction, otherwise
    /// <paramref name="directory"/> itself. A link that cannot be followed — broken, cyclic, or
    /// unreadable — falls back to the link itself, which still names a real filesystem.
    /// </summary>
    private static string ResolveLinkTarget(string directory)
    {
        try
        {
            // returnFinalTarget follows the whole chain and yields an absolute path, so a target
            // stored as a path relative to the link is already resolved by the time it gets here.
            if (Directory.ResolveLinkTarget(directory, returnFinalTarget: true) is not { } target)
            {
                return directory;
            }

            return Directory.Exists(target.FullName) ? target.FullName : directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return directory;
        }
    }
    #endregion
}
