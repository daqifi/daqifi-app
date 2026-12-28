using System.Security.Principal;

namespace Daqifi.Desktop.Common;

/// <summary>
/// Single source of truth for where DAQiFi stores its application data (database and logs).
///
/// Every run uses the per-user <c>LocalApplicationData</c> location (<c>%LocalAppData%</c> on
/// Windows), whether or not the process is elevated. Upstream WPF switched to the machine-wide
/// <c>CommonApplicationData</c> (<c>%ProgramData%</c>) for elevated runs because its release
/// build always ran as administrator; this app does not (#353):
/// <list type="bullet">
/// <item>An install for the whole PC runs un-elevated, so following elevation would split one
/// person's data across two folders depending on how they launched it — sessions logged during
/// a "Run as administrator" launch would seem to vanish at the next normal one.</item>
/// <item><c>%ProgramData%\DAQiFi</c> is where the release WPF app keeps its database. An
/// elevated launch of this app would have opened and migrated it.</item>
/// </list>
///
/// Keeping the database and the logs under the same root avoids split or lost data. Sessions an
/// earlier elevated launch left in <c>%ProgramData%\DAQiFi</c> stay there; the app offers once to
/// import them (<see cref="Daqifi.Desktop.Logger.PreviousSessionImport"/>).
/// </summary>
public static class AppDataPaths
{
    /// <summary>
    /// <c>true</c> when launched in unattended UI-test mode (environment variable
    /// <c>DAQIFI_TEST_MODE=1</c>).
    /// </summary>
    public static bool IsTestMode { get; } =
        string.Equals(Environment.GetEnvironmentVariable("DAQIFI_TEST_MODE"), "1", StringComparison.Ordinal);

    /// <summary>
    /// Optional UI-test export target directory. When the environment variable
    /// <c>DAQIFI_TEST_EXPORT_PATH</c> is set, the logging-session export commands write
    /// straight into this directory (one <c>{session}.csv</c> per session) and skip the
    /// interactive <c>SaveFileDialog</c>/<c>FolderBrowserDialog</c> entirely, so the FlaUI
    /// harness can export to a known location with zero modal interaction. <c>null</c> in
    /// normal and production runs, where the dialog behaviour is unchanged. Mirrors
    /// <see cref="IsTestMode"/> — a one-liner the harness sets on the child process,
    /// impossible to trigger accidentally in production (the variable is never set there).
    /// </summary>
    public static string? TestExportPath { get; } = ResolveTestExportPath();

    /// <summary><c>true</c> when the current process is running with administrator rights.</summary>
    public static bool IsElevated { get; } = ComputeIsElevated();

    // Resolved ONCE, into a private field declared BEFORE the two properties that project it,
    // because static field initializers (auto-property initializers included) run in textual
    // order. An explicit static constructor would NOT work here: the compiler emits every field
    // initializer ahead of the cctor body, so LogDirectory below would be built from an unassigned
    // DataDirectory.
    private static readonly (string Directory, Exception? Fault) ResolvedDataDirectory = ResolveDataDirectory();

    /// <summary>
    /// Root DAQiFi data directory. Honors an explicit <c>DAQIFI_DATA_DIR</c> override
    /// (absolute-ised) when set; otherwise <see cref="DefaultDataDirectory"/>. The override lets a
    /// test/tooling boot (e.g. the parity-audit capture harness) point the database and logs at
    /// an isolated throwaway directory so it never reads or migrates the developer's real
    /// <c>DAQiFiDatabase.db</c>. Mirrors <see cref="TestExportPath"/>: a one-liner the harness
    /// sets on the child process, impossible to trigger accidentally in production (the variable
    /// is never set there).
    /// <para>
    /// When an override IS set but unusable this is the quarantine directory, not the default
    /// store, and <see cref="DataDirectoryFault"/> holds the reason — see
    /// <see cref="ThrowIfDataDirectoryUnusable"/> for how that failure is still made loud.
    /// </para>
    /// </summary>
    public static string DataDirectory { get; } = ResolvedDataDirectory.Directory;

    /// <summary>
    /// Why <c>DAQIFI_DATA_DIR</c> could not be used, or <c>null</c> when the override is absent
    /// or usable. Parked here rather than thrown, so that resolving these paths CANNOT fail.
    /// </summary>
    /// <remarks>
    /// This type's initialization has to be total. Every member here is a static initializer, so
    /// anything that escapes becomes a <see cref="TypeInitializationException"/> and the CLR
    /// permanently poisons <c>AppDataPaths</c> — and with it every type that reads it from its own
    /// static initializer, which is most of the app's roots: <c>AppLogger.Instance</c>,
    /// <c>App.DatabasePath</c>, <c>DaqifiSettings</c>, <c>LoggingManager</c>. <c>AppLogger</c> was
    /// the one that mattered, because it is what everything else reports failures through: a bad
    /// override took ALL file logging down for the life of the process, and the global exception
    /// handlers then rethrew on their own logging call, so the app died with no trail anywhere
    /// (#127). The loud failure the override promises is delivered by
    /// <see cref="ThrowIfDataDirectoryUnusable"/> instead, from a real call site at startup where
    /// a working logger can record it.
    /// </remarks>
    public static Exception? DataDirectoryFault { get; } = ResolvedDataDirectory.Fault;

    /// <summary>
    /// Throws <see cref="DataDirectoryFault"/> if <c>DAQIFI_DATA_DIR</c> was set to something
    /// unusable; does nothing otherwise. This is where a misconfigured override fails CLOSED —
    /// call it once, early in startup, before any data-directory-backed work.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <c>DAQIFI_DATA_DIR</c> is set and could not be used as a writable data directory. The
    /// message names the variable and the offending value; the inner exception carries the
    /// underlying filesystem error.
    /// </exception>
    public static void ThrowIfDataDirectoryUnusable()
    {
        if (DataDirectoryFault is { } fault)
        {
            // The parked instance itself, NOT a wrapper around it: it was never thrown, so there
            // is no stack to lose, and `throw` stamps this call site onto it. Wrapping instead
            // would print the same actionable sentence twice — once on the wrapper, once on the
            // inner — for no added information.
            throw fault;
        }
    }

    // Downstream addition (no upstream counterpart): resolves the data root, preferring the
    // DAQIFI_DATA_DIR override before falling back to the per-user default. Returns
    // the failure instead of throwing it — see DataDirectoryFault for why this must not throw.
    private static (string Directory, Exception? Fault) ResolveDataDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            // An explicit override fails CLOSED with a DIAGNOSTIC error. Absolute-ise it (a relative
            // value resolves against the current working directory — the conventional CLI behavior;
            // callers such as the capture harness pass an absolute path, and a relative one stays
            // co-located with the harness's own cwd-relative output since the harness IS this
            // process) and eagerly create it, so any bad value — invalid path syntax, a missing
            // drive, an inaccessible root, or a path that is actually a file — surfaces as a clear
            // exception naming the env var and value. The whole point of the override is to NOT
            // touch the developer's real DAQiFiDatabase.db, so a bad override must fail loudly:
            // neither a silent fallback to the real store (a headless test would then read/migrate
            // it) nor an opaque type-init/CreateDirectory crash deep in startup is acceptable. The
            // default path below is unchanged — App.Initialize/InitializeMobile create it as before.
            try
            {
                var resolved = Path.GetFullPath(overrideDir.Trim());
                Directory.CreateDirectory(resolved);
                // CreateDirectory also succeeds on a pre-existing but read-only directory, so probe
                // actual writability with a create-and-delete temp file. Without this, an ACL/
                // permission problem would defer the failure downstream to SQLite/logging and lose
                // this DAQIFI_DATA_DIR-specific diagnostic — the whole point of failing closed here.
                var probe = Path.Combine(resolved, ".daqifi-write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, string.Empty);
                // The successful write already proved the directory is writable; deleting the probe
                // is best-effort cleanup. A transient delete failure must NOT abort startup (nor is a
                // leftover dotfile in a throwaway/override dir worth crashing over), so swallow it.
                try { File.Delete(probe); } catch { /* best-effort cleanup */ }
                return (resolved, null);
            }
            catch (Exception ex)
            {
                return (QuarantineDirectory(), new InvalidOperationException(
                    $"DAQIFI_DATA_DIR is set to '{overrideDir}', which could not be used as a " +
                    "writable application data directory. Set it to a writable directory path, or unset it.", ex));
            }
        }

        // No override: the default store, and nothing here can fail. GetFolderPath takes a
        // compile-time-valid enum and Path.Combine no longer rejects characters, so the
        // no-override path performs no filesystem work and cannot throw — App.Initialize /
        // InitializeMobile still create the directory, exactly as before.
        return (DefaultDataDirectory(), null);
    }

    /// <summary>
    /// The data root when no override is set: <c>DAQiFi</c> under the per-user
    /// <c>LocalApplicationData</c> folder. Deliberately independent of <see cref="IsElevated"/>
    /// and <see cref="IsTestMode"/> — see the type remarks for why elevation must not move it.
    /// </summary>
    // Downstream change (#353): upstream picks CommonApplicationData when elevated.
    internal static string DefaultDataDirectory() => DefaultDataDirectory(Environment.GetFolderPath);

    /// <summary>
    /// <see cref="DefaultDataDirectory()"/> over a given <c>GetFolderPath</c>, so a test can stand
    /// in for a platform where the per-user folder does not exist yet.
    /// </summary>
    /// <remarks>
    /// <c>DoNotVerify</c> is the fix for #351. With the default option, .NET on Linux returns an
    /// empty string when <c>~/.local/share</c> does not exist (a new account, a minimal desktop),
    /// so the data folder became the RELATIVE path <c>DAQiFi</c>. SQLite then resolved the database
    /// under a folder nobody created, and the AppImage stopped at startup with "unable to open
    /// database file". <c>DoNotVerify</c> returns the path either way; App.Initialize creates it.
    /// It changes nothing where the folder exists, which is every Windows and macOS account.
    /// </remarks>
    internal static string DefaultDataDirectory(
        Func<Environment.SpecialFolder, Environment.SpecialFolderOption, string> getFolderPath) =>
        Path.Combine(
            getFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "DAQiFi");

    // Where a run is pointed when DAQIFI_DATA_DIR is set but unusable. Deliberately NOT the
    // default store: the override exists to keep a test/tooling boot away from the developer's
    // real DAQiFiDatabase.db, so a broken one must not quietly land back on it — the name says
    // what happened, and ThrowIfDataDirectoryUnusable is about to refuse the run anyway. Nothing
    // is created here; this only has to be a usable NAME, so that the logger reporting the
    // refusal has somewhere to write. NLog creates it on demand (FileTarget.CreateDirs) and
    // swallows its own target failures, so even an unwritable temp root degrades rather than
    // reintroducing the throw this whole method exists to avoid.
    private static string QuarantineDirectory()
    {
        try
        {
            return Path.Combine(Path.GetTempPath(), "DAQiFi-invalid-DAQIFI_DATA_DIR");
        }
        catch
        {
            // GetTempPath is the only call above that can fail (a TMPDIR/%TEMP% the runtime
            // cannot resolve). Fall back to the app's own directory rather than throwing.
            return Path.Combine(AppContext.BaseDirectory, "DAQiFi-invalid-DAQIFI_DATA_DIR");
        }
    }

    /// <summary>Directory where application logs are written.</summary>
    public static string LogDirectory { get; } = Path.Combine(DataDirectory, "Logs");

    /// <summary>
    /// Directory where Sentry buffers undelivered event envelopes. Kept under the same root as
    /// the logs so a support bundle picks up both. Sentry creates it on demand.
    /// </summary>
    public static string SentryCacheDirectory { get; } = Path.Combine(DataDirectory, "SentryCache");

    private static string? ResolveTestExportPath()
    {
        var raw = Environment.GetEnvironmentVariable("DAQIFI_TEST_EXPORT_PATH");
        if (string.IsNullOrWhiteSpace(raw)) { return null; }

        // Absolute-ised here, against the folder the app started in, like DAQIFI_DATA_DIR: on
        // Windows the app then leaves that folder (#1165, ExternalLaunch.LeaveInstallFolder). A
        // path the runtime cannot parse stays as written and fails where the export uses it.
        try
        {
            return Path.GetFullPath(raw.Trim());
        }
        catch (Exception)
        {
            return raw.Trim();
        }
    }

    private static bool ComputeIsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            // If the elevation check fails for any reason, treat the process as un-elevated, so
            // nothing that needs administrator rights (the firewall rule) is attempted.
            return false;
        }
    }
}
