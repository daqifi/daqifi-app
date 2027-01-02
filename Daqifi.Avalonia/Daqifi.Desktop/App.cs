using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Daqifi.Avalonia.Services;

namespace Daqifi.Desktop;

/// <summary>
/// Startup host for the ported application logic. Upstream this was the WPF
/// <c>Application</c> subclass; in the Avalonia port the ONE Application is the
/// <c>Daqifi.Avalonia.App</c> bootstrap, which calls <see cref="Initialize"/> from
/// OnFrameworkInitializationCompleted and <see cref="OnExit"/> on lifetime exit
/// (absorption decision — instance state becomes static host state).
/// </summary>
public static class App
{
    private static SplashWindow? SplashScreen { get; set; }

    public static IServiceProvider ServiceProvider { get; private set; }

    // Upstream's App.DaqifiDataDirectory, App.IsTestMode and App.IsElevated only returned the
    // AppDataPaths member of the same meaning, so callers read AppDataPaths directly (#448).

    /// <summary>
    /// Full path to the SQLite database file.
    /// </summary>
    public static string DatabasePath { get; } = Path.Combine(AppDataPaths.DataDirectory, "DAQiFiDatabase.db");

    public static bool IsWindowInit { get; set; }

    /// <summary>
    /// True once <see cref="Initialize"/> has run — the host analog of WPF's
    /// <c>Application.Current as App != null</c> test (false in unit-test hosts).
    /// </summary>
    public static bool IsStarted { get; private set; }

    /// <summary>
    /// Whether <see cref="InitializeMobile"/> has already attached the global exception handlers.
    /// Tracked apart from <see cref="ServiceProvider"/> because a failed initialisation leaves
    /// that null and permits a re-entry that would double-subscribe them.
    /// </summary>
    private static bool _mobileCrashHandlersInstalled;

    private static int _reportsCrashes;

    /// <summary>
    /// Attaches the handlers that log and report an exception nobody catches. The desktop program calls this before it
    /// starts Avalonia: a start that fails there (no screen on Linux, a library of the system that is missing) left no
    /// line in the log and no report. A second call does nothing, or one crash would be reported two times.
    /// </summary>
    public static void ReportCrashes()
    {
        if (Interlocked.Exchange(ref _reportsCrashes, 1) != 0) { return; }
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>
    /// WPF OnStartup → host initialization, invoked by the Daqifi.Avalonia bootstrap from
    /// OnFrameworkInitializationCompleted. Wires the global exception handlers the WPF App
    /// ctor installed, builds the DI container, migrates the database, and shows MainWindow.
    /// </summary>
    public static void Initialize(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // WPF ctor wiring: DispatcherUnhandledException → Dispatcher.UIThread.UnhandledException.
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        ReportCrashes();

        // A misconfigured DAQIFI_DATA_DIR must still stop the app — failing closed is the whole
        // point of the override (AppDataPaths.ResolveDataDirectory) — but it has to stop it HERE,
        // from a real call site, rather than from a static initializer. AppDataPaths used to throw
        // during type init, which the CLR wraps as TypeInitializationException and which
        // PERMANENTLY poisons the type; the first thing to touch it was AppLogger's own static
        // initializer, so the misconfiguration took all file logging down with it and the three
        // handlers just wired above rethrew on their own logging call, leaving no trail anywhere
        // (#127). AppDataPaths now parks that diagnostic instead of throwing it, so by the time we
        // reach this line the logger is alive and can record why the app is refusing to start.
        //
        // Written to the log EXPLICITLY, not left to the handlers above. They only fire for an
        // exception that reaches the runtime unhandled, and the one caller that actually sets this
        // variable — the parity-audit capture harness — wraps its whole app boot in a try/catch, so
        // the throw below is caught synchronously and no handler ever sees it. Logging first is
        // what puts the diagnostic in DAQifiAppLog.log on both paths. On the uncaught path this
        // does mean OnUnhandledException logs it a second time (and raises a second Sentry event);
        // that duplicate is a fair price for a dev-only misconfiguration that would otherwise leave
        // the tooling path with no file trail at all — which is the whole bug being fixed.
        if (AppDataPaths.DataDirectoryFault is { } dataDirectoryFault)
        {
            AppLogger.Instance.Error(dataDirectoryFault,
                "Refusing to start: the DAQIFI_DATA_DIR override is unusable");
        }

        AppDataPaths.ThrowIfDataDirectoryUnusable();

        if (ShouldShowSplash(OperatingSystem.IsWindows(), AppDataPaths.IsTestMode))
        {
            ShowSplashScreen(desktop);
        }

        try
        {
            InitializeServicesAndShowMainWindow(desktop);
        }
        catch
        {
            // Whatever reports this failure must not sit behind a topmost logo.
            CloseSplashScreenNow();
            throw;
        }

        // Upstream's auto-close: wait until the dispatcher has caught up with the main window.
        if (SplashScreen is { } splash)
        {
            SplashScreen = null;
            Dispatcher.UIThread.Post(splash.FadeOutAndClose, DispatcherPriority.Background);
        }
    }

    private static void InitializeServicesAndShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        Directory.CreateDirectory(AppDataPaths.DataDirectory);
        AppDomain.CurrentDomain.SetData("DataDirectory", AppDataPaths.DataDirectory);

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddDbContextFactory<LoggingContext>(options =>
            options.UseSqlite($"Data source={DatabasePath}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        );

        // Route Core's Microsoft.Extensions.Logging output (e.g. the firmware update service's
        // WiFi flash tool output / progress) into the desktop NLog file via AppLogger. Restrict
        // forwarding to DAQiFi/Core categories at Information+ so framework noise (EF Core,
        // HttpClient, etc.) doesn't flood DAQiFiAppLog.log and bury the flash diagnostics.
        serviceCollection.AddLogging(builder =>
        {
            builder.AddProvider(new AppLoggerLoggerProvider());
            // Scope the filter to this provider so it only governs what reaches the NLog file and
            // never suppresses logs for any other provider added later. Always surface Error+ from
            // any category (framework errors are worth keeping), plus DAQiFi/Core diagnostics at
            // Information+; non-DAQiFi informational noise (EF Core, HttpClient, …) is dropped.
            builder.AddFilter<AppLoggerLoggerProvider>((category, level) =>
                level is >= LogLevel.Error and < LogLevel.None
                || (category is not null
                    && category.StartsWith("Daqifi", StringComparison.OrdinalIgnoreCase)
                    && level is >= LogLevel.Information and < LogLevel.None));
        });

        serviceCollection.AddSingleton<IFirmwareDownloadService>(_ => new GitHubFirmwareDownloadService(new HttpClient()));
        // Core's PIC32 bootloader transport: 30 s HID timeouts and an exclusive open (issue #575,
        // daqifi-core#1112).
        serviceCollection.AddSingleton<IHidTransport>(_ => HidTransport.ForPic32Bootloader());
        serviceCollection.AddSingleton<IExternalProcessRunner, ProcessExternalProcessRunner>();
        serviceCollection.AddSingleton<IFirmwareUpdateService>(provider => new FirmwareUpdateService(
            provider.GetRequiredService<IHidTransport>(),
            provider.GetRequiredService<IFirmwareDownloadService>(),
            provider.GetRequiredService<IExternalProcessRunner>(),
            provider.GetRequiredService<ILogger<FirmwareUpdateService>>()));
        // App-global bootloader watcher: discovers EVERY sitting HID bootloader and holds each one's
        // handle open (its own exclusive transport, keyed by device path) with a keep-alive read so
        // Windows USB selective-suspend can't wedge it before flashing (daqifi-nyquist-firmware#568).
        // The connection dialog binds to its list; the firmware dialog flashes a chosen one by path while
        // the others stay held. Each hold gets a FRESH transport (not the flasher's DI singleton) so
        // holding N devices never contends with the flasher or with each other.
        serviceCollection.AddSingleton<IBootloaderWatcher>(_ => new BootloaderWatcher(
            new HidBootloaderDiscovery(Common.Loggers.AppLogger.Instance),
            (devicePath, deviceName) => new BootloaderHoldService(
                HidTransport.ForPic32Bootloader(),
                Common.Loggers.AppLogger.Instance,
                keepAliveReadTimeout: null,
                devicePath: devicePath,
                deviceName: deviceName),
            Common.Loggers.AppLogger.Instance));

        serviceCollection.AddSingleton<LoggingManager>();
        // Constructed lazily on first resolve and shared from then on, which is what lets the
        // IsRegisteredView attached property and the view models agree on one view registry.
        serviceCollection.AddSingleton<IDialogService, DialogService.DialogService>();

        ServiceProvider = serviceCollection.BuildServiceProvider();

        // Start holding any sitting HID bootloaders app-wide, right away — before the user opens the
        // connection dialog — so a device left in bootloader mode can't selective-suspend/wedge (#568)
        // while it waits. The watcher runs for the app's lifetime.
        //
        // Skipped in test/tooling mode (like the message-box service above): a headless/automation
        // boot has no reason to start hardware discovery. Start() is what enumerates HID bootloaders
        // and takes an *exclusive* HID handle on each — the actual side effect we want to avoid. (The
        // watcher singleton may still be lazily constructed later by the connection/firmware dialogs,
        // but construction is inert: no discovery runs and no handle is taken until Start().) (#18)
        if (!AppDataPaths.IsTestMode)
        {
            ServiceProvider.GetRequiredService<IBootloaderWatcher>().Start();
        }

        // Register this window on the database before any database access (#740). From then on,
        // another window does not migrate, replace or quarantine the database while this one runs.
        // The registration waits while another window migrates or replaces it: at once in the usual
        // case, and with the status window when it must wait. It returns the migration file lock,
        // held to the end of the startup migration, so a second launch waits for this one's
        // migration and does not register before it. A registration that cannot be made stops
        // startup with an IOException that names the folder.
        IDisposable startupLock;
        try
        {
            startupLock = DatabaseMigrator.RegisterWindow(DatabasePath, otherProcessWaitLimit: TimeSpan.Zero);
        }
        catch (TimeoutException)
        {
            startupLock = RunWithStatusWindow(desktop, waiting => DatabaseMigrator.RegisterWindow(DatabasePath, waiting));
        }

        using (startupLock)
        {
            // Apply database migrations before any DB access.
            var contextFactory = ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
            if (DatabaseMigrator.PrepareMigration(contextFactory, DatabasePath))
            {
                RunWithStatusWindow(desktop, waiting =>
                {
                    DatabaseMigrator.ApplyMigrations(contextFactory, DatabasePath, waitingForOtherProcess: waiting);
                    return true;
                });
            }
        }

        // So an export or the Logged Data pane can read while the logger writes. Never throws.
        DatabaseMigrator.EnableWriteAheadLog(DatabasePath);

        // Goes on with the removal of deleted sessions' samples that a quit stopped (#1138). In the
        // background; never throws.
        DeletedSamplePurge.Request(ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>(), AppLogger.Instance);
        OldRecordings.StartIfTurnedOn(ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>(), AppLogger.Instance);
        _ = Task.Run(() => SdCardTempFiles.DeleteLeftovers(AppLogger.Instance));

        // The MainWindow ctor constructs DaqifiViewModel, whose one-time init is gated on the
        // host having started (upstream: Application.Current as App != null).
        IsStarted = true;

        // Create and show main window
        var view = new MainWindow();
        desktop.MainWindow = view;
        view.Show();

        AppLogger.Instance.AddBreadcrumb("app", "App startup complete");
    }

    /// <summary>
    /// Runs <paramref name="work"/> off the UI thread while the migration status window shows, so the
    /// window keeps drawing and can say why it waits (#849). The work gets the action that switches
    /// the window to its "waiting for another DAQiFi window" text, and its result is returned.
    /// </summary>
    /// <remarks>
    /// The shutdown mode is <see cref="ShutdownMode.OnExplicitShutdown"/> meanwhile, so closing the
    /// status window does not end the application.
    /// </remarks>
    private static T RunWithStatusWindow<T>(IClassicDesktopStyleApplicationLifetime desktop, Func<Action, T> work)
    {
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // The status window carries the same logo and says why startup is taking a while.
        CloseSplashScreenNow();

        var statusWindow = new MigrationStatusWindow();
        statusWindow.Show();

        T result;
        try
        {
            var task = Task.Run(() => work(() => Dispatcher.UIThread.Post(statusWindow.ShowWaitingForOtherProcess)));
            MigrationStatusWindow.WaitWhileResponsive(task);
            result = task.GetAwaiter().GetResult();
        }
        finally
        {
            // Also on a failure: whatever reports it must not sit behind a topmost window.
            statusWindow.Close();
        }

        desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
        return result;
    }

    /// <summary>
    /// Completes when the mobile database is migrated and ready (#844). Every context from the
    /// mobile factory waits for it, so no caller has to; it is here for work that is not a
    /// context, such as the notice about a database that the migration moved aside. Already
    /// complete until <see cref="InitializeMobile"/> starts the work, and on desktop. Never faults.
    /// </summary>
    public static Task MobileDatabaseReady { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Opens when the mobile start-up work may begin. See <see cref="ReleaseMobileStartupWork"/>.
    /// </summary>
    private static readonly TaskCompletionSource MobileStartupWorkGate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The longest the mobile start-up work waits for <see cref="ReleaseMobileStartupWork"/>, so a
    /// host that never draws a frame (a test, or an app sent to the background during its launch)
    /// still gets its logger and its database.
    /// </summary>
    private static readonly TimeSpan MobileStartupWorkWaitLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Lets the mobile start-up work begin: the logger with Sentry, and the database migration.
    /// </summary>
    /// <remarks>
    /// <c>MobileMainView</c> calls this after its first frame is drawn (#844). On a Galaxy
    /// A16 this work, started at once on pool threads, still held the UI thread back: the view
    /// attached only after the logger was ready, and the first frame was drawn about 1.2 s after
    /// Avalonia asked for it. The phone has CPU cores to spare, so the cost is the contention in
    /// the runtime (type loading and JIT) and in the Sentry SDK, not the work itself. A database
    /// request releases the work too, so a user action never waits for a frame, and a caller of
    /// <c>AppLogger.Instance</c> starts the logger itself.
    /// </remarks>
    public static void ReleaseMobileStartupWork() => MobileStartupWorkGate.TrySetResult();

    /// <summary>Waits until <see cref="ReleaseMobileStartupWork"/> or the wait limit.</summary>
    private static Task MobileStartupWorkMayBegin() =>
        Task.WhenAny(MobileStartupWorkGate.Task, Task.Delay(MobileStartupWorkWaitLimit));

    /// <summary>
    /// Minimal host init for the MOBILE heads (Android/iOS). The desktop
    /// <see cref="Initialize"/> pulls in serial/HID/bootloader/WMI services and a
    /// MainWindow that don't exist on mobile; the shared pane ViewModels only need
    /// <see cref="ServiceProvider"/> to resolve an
    /// <c>IDbContextFactory&lt;LoggingContext&gt;</c> — LoggingManager.Instance's one
    /// constructor dependency — so this builds JUST that (a SQLite factory at the
    /// app-private data path) and applies the migrations without the desktop
    /// MigrationStatusWindow. Once it runs, the projected Channels/Profiles panes
    /// (which touch LoggingManager) construct on mobile instead of throwing.
    /// Downstream-only: no upstream counterpart (WPF is desktop-only). Idempotent.
    /// </summary>
    /// <remarks>
    /// The slow work runs on pool threads, not on the UI thread, and only after the first frame
    /// (#844, see <see cref="ReleaseMobileStartupWork"/>). This method runs inside Android's
    /// <c>Application.OnCreate</c>, before the first frame, and a Galaxy A16 showed the UI thread
    /// blocked for about 3 s there. The first screen (Live Graph) needs neither the logger nor the
    /// database: the logger starts NLog and Sentry, and the database runs the EF Core migrations.
    /// Each one is still ready before anything uses it. The first use of <c>AppLogger.Instance</c>
    /// runs or waits for its static constructor, and every database context waits for the
    /// migration.
    /// </remarks>
    public static void InitializeMobile()
    {
        if (ServiceProvider is not null) { return; }   // already initialized

        // Crash reporting, before anything below can throw.
        //
        // Two separate things, both previously missing on mobile, and each useless without
        // the other:
        //
        // 1. AppLogger.Instance is a lazy static — SentrySdk.Init runs in its constructor, on
        //    FIRST ACCESS. Nothing on the mobile boot path touched it (the only reference in
        //    this method sits inside a catch block), so on a healthy start Sentry was never
        //    initialised at all. The DSN being resolvable (see AppLogger.ResolveSentryDsn) does
        //    not help if Init is never reached. Touching Instance here is what starts it — now on
        //    a pool thread after the first frame (#844), so its NLog and Sentry start-up does not
        //    hold the first frame back.
        //
        // 2. The desktop path wires these two handlers in Initialize(); mobile never did, so an
        //    unhandled exception went straight to the platform with nothing capturing it.
        //
        // The handlers go first, as on desktop: they need the logger only when an exception
        // arrives, and then AppLogger.Instance starts the logger, or waits for the start below. This
        // also puts them ahead of Sentry's own handler, which OnUnhandledException expects.
        // Guarded separately from ServiceProvider. The early-return above only fires once
        // initialisation SUCCEEDED; if the DI/database work below throws, ServiceProvider stays
        // null and a later call re-enters this method — attaching a second copy of every handler,
        // so one crash would be logged twice and reported to Sentry twice.
        if (!_mobileCrashHandlersInstalled)
        {
            ReportCrashes();
            Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
            _mobileCrashHandlersInstalled = true;
            Task.Run(async () =>
            {
                await MobileStartupWorkMayBegin();
                StartMobileLogger();
            });
        }

        // Whole-body guard: this runs from the mobile bootstrap, so a failure to
        // stand up the DI/SQLite layer must NOT crash the app boot — the Stream
        // tab needs no data layer, and panes that DO need it fall back to a
        // placeholder (MobileMainView.BuildPage). Leaving ServiceProvider null on
        // failure is the correct degraded state.
        try
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", AppDataPaths.DataDirectory);

            var contexts = new MobileContextFactory();
            var databaseReady = Task.Run(async () =>
            {
                await MobileStartupWorkMayBegin();
                // Before the database is ready, so no import or export can have begun.
                SdCardTempFiles.DeleteLeftovers(AppLogger.Instance);
                PrepareMobileDatabase(contexts, DatabasePath);
            });
            var serviceCollection = new ServiceCollection();
            serviceCollection.AddSingleton<IDbContextFactory<LoggingContext>>(
                new MigratedContextFactory(contexts, databaseReady, ReleaseMobileStartupWork));
            ServiceProvider = serviceCollection.BuildServiceProvider();
            MobileDatabaseReady = databaseReady;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Mobile host init failed — data-layer panes will show a placeholder");
        }
    }

    /// <summary>Starts NLog and Sentry, off the UI thread (#844).</summary>
    private static void StartMobileLogger()
    {
        AppLogger.Instance.Information("Mobile startup — crash reporting initialised.");
        StartupTimeline.Mark("logger and Sentry ready");
        StartupTimeline.WriteToAppLog();

        // Same fault as the desktop gate above, reported rather than thrown. A phone app has no
        // process environment for anyone to set DAQIFI_DATA_DIR in, so this is defence, not a live
        // path — and if it somehow is set and broken, killing the app at launch over a dev-only
        // knob is worse than running against the quarantine directory (which, by construction, is
        // never the real store). Desktop is where the override is actually settable and where
        // refusing to start is the documented contract.
        if (AppDataPaths.DataDirectoryFault is { } dataDirectoryFault)
        {
            AppLogger.Instance.Error(dataDirectoryFault,
                "DAQIFI_DATA_DIR is unusable — this run's data is quarantined outside the normal store");
        }
    }

    /// <summary>
    /// Migrates the mobile database, off the UI thread (#844). Never throws: every context waits
    /// for this, so a fault here would break each of them.
    /// </summary>
    /// <param name="contexts">The contexts of the database, without the wait for this method.</param>
    /// <param name="databasePath">The database file: <see cref="DatabasePath"/> in the app.</param>
    /// <param name="settings">For a test. The app uses <see cref="Models.DaqifiSettings.Instance"/>.</param>
    internal static void PrepareMobileDatabase(IDbContextFactory<LoggingContext> contexts, string databasePath, Models.DaqifiSettings? settings = null)
    {
        try
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!); } catch { /* best-effort */ }

            // A phone runs one process, so no other one can be migrating this file: a lock row
            // here is one that a killed launch left, and EF would wait for it for ever.
            DatabaseMigrator.ReleaseStaleMigrationLock(databasePath);

            // Apply migrations directly (no MigrationStatusWindow on mobile).
            // Inner guard: a migration failure still leaves the factory usable, so
            // the pane ViewModels construct (LoggingManager.Instance needs only the
            // factory) — only DB-backed features degrade.
            try
            {
                // Same corruption recovery the desktop path gets inside PrepareMigration/
                // ApplyMigrations, which mobile does not call (there is no MigrationStatusWindow to
                // drive). Without it an unreadable DAQiFiDatabase.db is caught below and merely
                // logged — so the app boots, but every DB-backed pane stays broken on this and EVERY
                // later launch, because nothing ever moves the bad file out of the way.
                DatabaseMigrator.MigrateWithCorruptionRecovery(contexts, databasePath);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "Mobile database migration failed");
            }

            // Same as the desktop session-list load, which the phone does not run. An SD import
            // that the OS stopped part way (a force-stop, a crash, or Android ending the app in
            // the background) left its row as Importing. Mark it as a failed import. Never
            // throws, and does nothing while an import holds its lease.
            using (var context = contexts.CreateDbContext())
            {
                LoggingManager.MarkAbandonedImportsFailed(context);
            }

            // Same as the desktop path. Never throws.
            DatabaseMigrator.EnableWriteAheadLog(databasePath);
            DeletedSamplePurge.Request(contexts, AppLogger.Instance,
                new DeletedSamplePurge.IdleStore(SessionStoreGate.Phone, () => LoggingManager.IsAppWritingSession));
            OldRecordings.StartIfTurnedOn(contexts, AppLogger.Instance, settings);
            StartupTimeline.Mark("database migrated");
        }
        catch (Exception ex)
        {
            try { AppLogger.Instance.Error(ex, "Mobile database preparation failed"); } catch { /* nowhere to report */ }
        }
    }

    /// <summary>
    /// The mobile SQLite contexts, with the options the desktop registers through
    /// <c>AddDbContextFactory</c>. The options are built on first use, so the UI thread does not
    /// load EF Core during start-up (#844).
    /// </summary>
    private sealed class MobileContextFactory : IDbContextFactory<LoggingContext>
    {
        private readonly Lazy<DbContextOptions<LoggingContext>> _options = new(static () =>
            new DbContextOptionsBuilder<LoggingContext>()
                .UseSqlite($"Data source={DatabasePath}")
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options);

        public LoggingContext CreateDbContext() => new(_options.Value);
    }

    /// <summary>
    /// Hands out a context only after the start-up migration is done (#844), so a pane or a
    /// recording that opens the database early waits for it instead of finding no tables.
    /// <paramref name="beforeWait"/> runs first: the app passes
    /// <see cref="ReleaseMobileStartupWork"/>, so an early request does not also wait for the
    /// first frame.
    /// </summary>
    internal sealed class MigratedContextFactory(
        IDbContextFactory<LoggingContext> contexts, Task migrated, Action? beforeWait = null)
        : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext()
        {
            beforeWait?.Invoke();
            migrated.Wait();
            return contexts.CreateDbContext();
        }
    }

    /// <summary>Without this mark the report says "handled", and nobody can list the crashes.</summary>
    private static void MarkUnhandled(Exception ex, string caughtBy, bool endsTheApp)
    {
        // The mark goes into Exception.Data, which an exception can make read-only. The report itself matters more.
        try { ex.SetSentryMechanism(caughtBy, handled: false, terminal: endsTheApp); } catch { /* reported without the mark */ }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MarkUnhandled(e.Exception, "Dispatcher.UnhandledException", endsTheApp: true);
        AppLogger.Instance.Error(e.Exception, "Unhandled dispatcher exception");
    }

    // Internal for the release-health tests (SentrySessionEndTests).
    internal static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            MarkUnhandled(ex, "AppDomain.UnhandledException", e.IsTerminating);
            AppLogger.Instance.Error(ex, "Unhandled AppDomain exception");
        }

        // Crashed, not the Exited of a normal close: this handler runs before Sentry's own, which
        // then finds the hub disposed and cannot mark the session as crashed itself.
        if (e.IsTerminating)
        {
            try { AppLogger.Instance.Shutdown(SessionEndStatus.Crashed); } catch { }
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLogger.Instance.Error(e.Exception, "Unobserved task exception");
        e.SetObserved();
    }

    public static void OnExit()
    {
        AppLogger.Instance.Shutdown();
    }

    /// <summary>
    /// Whether to show the splash. Windows only, as upstream's WPF splash was; test mode shows none,
    /// so unattended runs and captures are not covered by a topmost window.
    /// </summary>
    internal static bool ShouldShowSplash(bool isWindows, bool isTestMode) => isWindows && !isTestMode;

    private static void ShowSplashScreen(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // The splash is the only window here, and closing the last window ends the app: by failure
        // below, or by a close message while it waits to paint. That would shut the dispatcher down
        // with startup still to run, leaving a process with no window and no main loop.
        var shutdownMode = desktop.ShutdownMode;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            SplashScreen = new SplashWindow();
            MatchSplashToBackdrop(SplashScreen);
            SplashScreen.ShowAndWaitForPaint();
        }
        catch (Exception ex)
        {
            // As upstream: a failed splash never stops startup.
            AppLogger.Instance.Warning(ex, "Could not show the splash screen");
            CloseSplashScreenNow();
        }
        finally
        {
            desktop.ShutdownMode = shutdownMode;
        }
    }

    /// <summary>
    /// Lets the splash pick its logo for the desktop under it. A failure keeps the default logo:
    /// it never costs the splash.
    /// </summary>
    private static void MatchSplashToBackdrop(SplashWindow splash)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var luminance = splash.MatchBackdrop();
            AppLogger.Instance.AddBreadcrumb("app", luminance is { } value
                ? FormattableString.Invariant($"Splash backdrop luminance {value:0.000}")
                : "Splash backdrop could not be measured");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not measure the splash backdrop");
        }
    }

    private static void CloseSplashScreenNow()
    {
        var splash = SplashScreen;
        SplashScreen = null;
        try
        {
            splash?.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not close the splash screen");
        }
    }
}
