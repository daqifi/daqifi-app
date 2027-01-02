using NLog;
using NLog.Config;
using NLog.Targets;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Daqifi.Desktop.Common.Loggers;

public class AppLogger : IAppLogger
{
    #region Private Data
    // Qualified: in the merged single assembly the `Daqifi.Desktop.Logger` namespace
    // (upstream Loggers files) shadows NLog.Logger from any Daqifi.Desktop.* scope.
    private readonly NLog.Logger? _logger;
    private static readonly bool IsTestMode = IsRunningInTestEnvironment();

    /// <summary>How long <see cref="Shutdown"/> waits for pending reports to be sent.</summary>
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Matches the account segment of a home directory — <c>/Users/<i>name</i></c>,
    /// <c>C:\Users\<i>name</i></c>, <c>/home/<i>name</i></c>.
    /// </summary>
    private static readonly Regex HomeDirectoryAccount = new(
        @"(?<prefix>[/\\](?:Users|home)[/\\])(?<account>[^/\\]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>This user's profile directory, for a profile that is not under the usual root.</summary>
    private static readonly string UserProfileDirectory = ResolveUserProfileDirectory();
    #endregion

    public static AppLogger Instance { get; } = new();

    /// <summary>The user's choice about error reports.</summary>
    internal ErrorReports Reports { get; }

    // Not empty by mistake. Without a static constructor, the runtime may run the initializers above
    // before the first use. Precompiled (AOT) code does: it runs them when a method that contains a
    // use starts, also when that use is in a catch block that never runs. On Android that started
    // NLog and Sentry on the UI thread before the first frame, 0.37 s on a Galaxy A16 (#844).
    static AppLogger() { }

    /// <summary>
    /// Finds the Sentry DSN from the first source that has one.
    /// </summary>
    private static string? ResolveSentryDsn()
    {
        // Baked in at build time from the SentryDsn MSBuild property, so every head gets a
        // DSN without shipping a config file. Absent property -> no attribute -> disabled.
        var builtIn = MetadataValue("SentryDsn");

        return ChooseSentryDsn(
            Environment.GetEnvironmentVariable("DAQIFI_SENTRY_DSN"), AppDataPaths.IsTestMode, builtIn);
    }

    /// <summary>
    /// <c>DAQIFI_SENTRY_DSN</c> first, then the built-in default, except in unattended test runs
    /// (<c>DAQIFI_TEST_MODE=1</c>: HeadlessBench, the parity capture).
    /// </summary>
    /// <remarks>
    /// Those runs fail on purpose, and with the built-in default each run was reported to the
    /// production project as a new user's error. An explicit DSN still applies, for testing
    /// reporting itself.
    /// </remarks>
    internal static string? ChooseSentryDsn(string? fromEnvironment, bool testMode, string? builtIn)
    {
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) { return fromEnvironment; }
        return testMode ? null : builtIn;
    }

    /// <summary>
    /// The environment this build reports events under.
    /// </summary>
    /// <remarks>
    /// Set explicitly for the same reason <c>SendDefaultPii</c> is: it decides which events
    /// count as real. Left to the SDK's own inference, a developer's Debug run, a CI smoke run
    /// and a shipped store build all land in one undifferentiated stream, so the issue list —
    /// and any alert built on it — mixes crashes nobody has hit with crashes users are hitting
    /// right now. That is the difference between a report worth handing to someone to fix and
    /// a report someone has to triage first.
    /// <para>
    /// Overridable, so a local or CI run can label itself without editing the build:
    /// <c>DAQIFI_SENTRY_ENVIRONMENT</c> first, matching the <c>DAQIFI_SENTRY_DSN</c> override
    /// above, then <c>SENTRY_ENVIRONMENT</c> — the variable the SDK itself would have read had
    /// this been left unset, kept working so setting it explicitly costs nothing.
    /// </para>
    /// </remarks>
    private static string ResolveEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable("DAQIFI_SENTRY_ENVIRONMENT")
                         ?? Environment.GetEnvironmentVariable("SENTRY_ENVIRONMENT");
        if (!string.IsNullOrWhiteSpace(configured)) { return configured; }

#if DEBUG
        return "development";
#else
        return ReleaseEnvironment(MetadataValue("DaqifiPublishedBuild"));
#endif
    }

    /// <summary>
    /// "local" for a Release build that somebody made from a working copy. Its errors came in as "production",
    /// so no list and no alert could tell them from those of a customer.
    /// </summary>
    internal static string ReleaseEnvironment(string? publishedBuild) =>
        string.Equals(publishedBuild, "true", StringComparison.OrdinalIgnoreCase) ? "production" : "local";

    private static string? MetadataValue(string key) => typeof(AppLogger).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == key)?.Value;

    /// <summary>
    /// The first line of each run. Without it a log that a customer sends names neither the version nor the system,
    /// and both change between two runs in one file.
    /// </summary>
    internal static string StartLine() =>
        $"DAQiFi {AppVersion.Informational} started on {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})";

    private static bool IsRunningInTestEnvironment()
    {
        try
        {
            // Check if we're running under a test runner by looking for test assemblies
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var testAssemblies = new[] { "Microsoft.VisualStudio.TestPlatform", "nunit.framework", "xunit" };

            return assemblies.Any(a => testAssemblies.Any(t => a.FullName?.Contains(t) == true));
        }
        catch
        {
            // If anything goes wrong checking the assemblies, assume we're not in test mode
            return false;
        }
    }

    private AppLogger()
    {
        if (IsTestMode)
        {
            // In test mode, don't initialize real logging
            _logger = null;
            Reports = ReportsFor(() => null);
            return;
        }

        // The thread in this mark says who started the logger: a UI-thread start on a phone
        // holds the first frame back (#844).
        Daqifi.Avalonia.Services.StartupTimeline.Mark("AppLogger: start");

        // Step 1. Create configuration object
        var config = new LoggingConfiguration();

        // Step 2. Create targets and add them to the configuration
        var fileTarget = new FileTarget();
        config.AddTarget("file", fileTarget);

        // Step 3. Set target properties
        fileTarget.CreateDirs = true;
        // Write logs alongside the rest of the app data (see AppDataPaths), so a support bundle
        // finds the logs and the database under one per-user root.
        //
        // This is the first thing in the whole app to touch AppDataPaths, and it does so from
        // inside a static readonly initializer, so AppDataPaths' own initialization MUST be
        // total: anything it throws arrives here as a TypeInitializationException and poisons
        // AppLogger for the life of the process — no file logging, and the global exception
        // handlers rethrowing on their own logging call. A bad DAQIFI_DATA_DIR did exactly that
        // (#127); AppDataPaths now parks that diagnostic in DataDirectoryFault and App.Initialize
        // raises it from a real call site. Keep it that way: resolving these paths must not throw.
        fileTarget.FileName = Path.Combine(AppDataPaths.LogDirectory, "DAQifiAppLog.log");
        fileTarget.Layout = "${longdate} LEVEL=${level:upperCase=true}: ${message}${newline} (${stacktrace}) ${exception:format=tostring} ${newline}";
        fileTarget.KeepFileOpen = false;

        // Setup Archiving
        fileTarget.ArchiveFileName = Path.Combine(AppDataPaths.LogDirectory, "DAQifiAppLog.{#}.log");

        // Archive the log if it gets above 10MB
        fileTarget.ArchiveAboveSize = 10000000;
        fileTarget.ArchiveSuffixFormat = "{#}";

        // Keep a maximum of 5 archives
        fileTarget.MaxArchiveFiles = 5;

        // Step 4. Define rules
        var rule = new LoggingRule("*", LogLevel.Debug, fileTarget);
        config.LoggingRules.Add(rule);

        // Step 5. Activate the configuration
        LogManager.Configuration = config;

        _logger = LogManager.GetCurrentClassLogger();
        _logger.Info(StartLine());

        // Step 6. Start the error reports, unless the user turned them off.
        Reports = ReportsFor(StartSentry);
        Reports.Start();
        if (!Reports.IsOn) { _logger.Info("Error reports are off, as chosen in the settings"); }
    }

    private static ErrorReports ReportsFor(Func<IDisposable?> start)
    {
        // With an unusable DAQIFI_DATA_DIR the app stops soon. The choice is then the one in the usual folder.
        var folder = AppDataPaths.DataDirectoryFault is null ? AppDataPaths.DataDirectory : AppDataPaths.DefaultDataDirectory();
        List<string> waiting = [AppDataPaths.SentryCacheDirectory];
        // Apple's part of Sentry keeps its crashes in a folder of its own.
        if (OperatingSystem.IsIOS())
        {
            waiting.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.InternetCache), "io.sentry"));
        }
        return new ErrorReports(Path.Combine(folder, "ErrorReportsOff.txt"), waiting, start);
    }

    private IDisposable? StartSentry()
    {
        // Step 6. Initialize Sentry SDK — explicit CaptureException calls in Error() are the
        // sole capture path; SentryTarget is intentionally omitted to avoid double-reporting.
        var dsn = ResolveSentryDsn();
        // Deliberate divergence from upstream's
        //     Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0"
        // which is safe in a single-head WPF app and is not here: the entry assembly is the
        // platform head, and on Android there is no managed entry assembly at all, so every
        // mobile event was tagged with the literal fallback release "0.0.0" (#126). AppVersion
        // reads the shared assembly instead — same answer on every head. See its remarks.
        var version = AppVersion.Informational;

        if (string.IsNullOrWhiteSpace(dsn))
        {
            _logger?.Warn("No Sentry DSN resolved — Sentry error reporting is disabled");
            return null;
        }

        // Init is guarded because it now writes to the filesystem, and this constructor runs
        // inside a static readonly initializer. SentrySdk.Init does not catch: it builds the
        // caching transport, which calls CreateDirectory on CacheDirectoryPath unguarded. An
        // unwritable directory — a locked-down profile folder or redirected %LocalAppData%, an
        // Android storage failure — would therefore escape the constructor, and the CLR would
        // wrap it as TypeInitializationException and poison the type for the life of the
        // process. Every later AppLogger.Instance access would throw, taking NLog file logging
        // down with it, and on mobile the first touch happens in InitializeMobile() BEFORE the
        // global exception handlers are installed, so the app would die at launch with no trail
        // at all. Degrade the way the missing-DSN path above already does: no Sentry, but the
        // logger still works.
        try
        {
            Daqifi.Avalonia.Services.StartupTimeline.Mark("AppLogger: NLog ready, Sentry start");
            return InitializeSentry(
                options => ConfigureSentryOptions(options, dsn, version),
                ex => _logger?.Warn(ex, "No folder for error reports that wait for the network — they are sent at once or not at all"));
        }
        catch (Exception ex)
        {
            _logger?.Warn(ex, "Sentry initialisation failed — error reporting is disabled, logging continues");
            return null;
        }
    }

    /// <summary>
    /// Starts Sentry, without the folder for waiting reports if that can't be made.
    /// </summary>
    /// <remarks>
    /// Mostly the folder of the app can't be used at all then, and the start fails a moment later: the one report that
    /// matters. So it goes on with the network alone.
    /// </remarks>
    internal static IDisposable InitializeSentry(Action<SentryOptions> configure, Action<Exception> tellNoFolder)
    {
        try
        {
            return SentrySdk.Init(configure);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tellNoFolder(ex);
            return SentrySdk.Init(options =>
            {
                configure(options);
                options.CacheDirectoryPath = null;
            });
        }
    }

    /// <summary>
    /// Applies this app's Sentry configuration to <paramref name="options"/>.
    /// </summary>
    /// <remarks>
    /// Named rather than inlined into <see cref="InitializeSentry"/> so a test can drive a
    /// throwaway client through the SAME configuration the app ships. Asserting against a
    /// hand-built options object would prove only that the scrubbers work — which is precisely
    /// the gap #366 was: <see cref="RedactAccountNames"/> was correct and simply never called
    /// on the event path.
    /// </remarks>
    internal static void ConfigureSentryOptions(SentryOptions options, string dsn, string? version)
    {
        options.Dsn = dsn;
        // Left unset when the version cannot be resolved rather than sent as a placeholder.
        // An unset Release lets the SDK apply its own detection; a stand-in like "0.0.0" is
        // indistinguishable in Sentry from a release that genuinely is 0.0.0, which is
        // precisely how #126 stayed invisible until someone read a crash report closely.
        if (!string.IsNullOrWhiteSpace(version)) { options.Release = version; }
        options.AutoSessionTracking = true;
        options.IsGlobalModeEnabled = true;
        options.Environment = ResolveEnvironment();
        // Explicit, not relying on the SDK default: this app ships to app stores, where
        // "what is collected" is a declaration we have to make and stand behind. No
        // usernames, no email, no IP address attached to events. Sentry's server-side
        // setting scrubs IPs as well; both belt and braces.
        options.SendDefaultPii = false;
        // The last thing every event and every breadcrumb passes through, so no call site has
        // to remember (#366). See ScrubAccountNames for what each hook can and cannot reach.
        options.SetBeforeSend(problem => ErrorReports.AreOff ? null : ScrubAccountNames(problem));
        options.SetBeforeBreadcrumb(step => ErrorReports.AreOff ? null : ScrubAccountNames(step));
        options.CreateHttpMessageHandler = () => new ErrorReports.Gate(new HttpClientHandler());
        // Persist envelopes to disk so an event survives having nowhere to send it.
        //
        // This is not a nicety on mobile: a DAQiFi is usually reached over its own soft-AP
        // (SSID "DAQiFi-xxxx", 192.168.1.1), and joining it takes the phone OFF the internet
        // for the whole session. Measured on a Galaxy A16 mid-stream: 100% packet loss to
        // 8.8.8.8. Without a cache directory the SDK holds events in memory only, so they
        // die with the process — a probe captured mid-stream never reached Sentry at all,
        // taking its breadcrumb trail with it, which is precisely the activity this app
        // exists for. With one, the same probe landed on disk and was delivered on the next
        // run once the phone was back on a routable network.
        options.CacheDirectoryPath = ErrorReports.IsLink(AppDataPaths.SentryCacheDirectory) ? null : AppDataPaths.SentryCacheDirectory;
        // Zero, not the SDK's 1s default: any positive value makes Init block the calling
        // thread on a flush attempt, and it waits out the FULL timeout when there is no
        // route — which is exactly the state of a phone still on the soft-AP with a backlog
        // pending. That is the UI thread during cold start, so the cost lands on precisely
        // the sessions this cache exists to serve, on every launch. Zero skips the wait and
        // leaves delivery to the background worker; the envelopes are already durable on
        // disk, so nothing is lost by not waiting for them.
        options.InitCacheFlushTimeout = TimeSpan.Zero;
        // The cache is bounded by MaxCacheItems (measured: 30 by default), so a phone that
        // stays offline discards oldest-first rather than growing without limit.
    }

    #region Logger Methods
    public void Information(string message)
    {
        _logger?.Info(message);
    }

    public void Warning(string message)
    {
        _logger?.Warn(message);
        LeaveBreadcrumb(message, Sentry.BreadcrumbLevel.Warning);
    }

    public void Warning(Exception ex, string message)
    {
        // Intentionally no SentrySdk.CaptureException here — the whole point of the
        // exception-aware warning is to keep stack traces in the local log for
        // expected user/environmental conditions without raising a Sentry event.
        _logger?.Warn(ex, message);
        // A breadcrumb is not an event, so this does not undo the line above: it raises no
        // issue and costs no quota. It means that when something DOES get captured later, the
        // expected-but-relevant condition that preceded it is visible in the timeline —
        // the exception type included, since that is the part the message usually omits.
        LeaveBreadcrumb($"{message} — {ex.GetType().Name}: {ex.Message}", Sentry.BreadcrumbLevel.Warning);
    }

    public void Error(string message)
    {
        _logger?.Error(message);
        // A dedicated carrier type rather than the bare System.Exception the scaffold used —
        // see AppLogErrorException for what that buys and, just as important, what it does not.
        SentrySdk.CaptureException(new AppLogErrorException(message));
    }

    public void Error(Exception ex, string message)
    {
        _logger?.Error(ex, message);
        SentrySdk.CaptureException(ex, scope => scope.SetExtra("message", message));
    }

    /// <summary>
    /// Records a warning as a Sentry breadcrumb, so an event captured later carries the
    /// lead-up to it and not just its own stack trace.
    /// </summary>
    /// <remarks>
    /// Warnings only, and the two exclusions are the point.
    /// <para>
    /// <b>Not errors.</b> The SDK already writes a breadcrumb for every captured exception —
    /// verified against 6.8.0, which emits one with category "Exception" carrying the
    /// exception's message. Adding our own would put the same failure in the timeline twice.
    /// The contextual message that the SDK's breadcrumb does not carry is not lost either: it
    /// travels on the event itself, via the <c>SetExtra("message", …)</c> above.
    /// </para>
    /// <para>
    /// <b>Not information.</b> It is the highest-volume level and the lowest-value one, the
    /// breadcrumb ring is bounded (SDK default 100), and the app already places explicit
    /// <see cref="AddBreadcrumb"/> calls at the moments that actually matter — connect,
    /// disconnect, streaming start/stop, firmware transitions, discovery, export. Letting
    /// routine chatter push those out of the ring would trade the informative half of the
    /// timeline for the dull half.
    /// </para>
    /// <para>
    /// Warnings are the real gap: <see cref="Warning(Exception, string)"/> deliberately does
    /// not capture, so nothing else records it, and it is exactly the expected-but-relevant
    /// condition — a refused SD operation, a dropped connection, a retry — that explains the
    /// crash that follows it.
    /// </para>
    /// <para>
    /// No redaction here any more: the <c>BeforeBreadcrumb</c> hook does it for every breadcrumb,
    /// from this method, from <see cref="AddBreadcrumb"/> and from the SDK itself. See the
    /// <c>Breadcrumb</c> overload of <see cref="ScrubAccountNames(Breadcrumb)"/>.
    /// </para>
    /// </remarks>
    private static void LeaveBreadcrumb(string message, Sentry.BreadcrumbLevel level) =>
        SentrySdk.AddBreadcrumb(message: message, category: "log", level: level);

    private static string ResolveUserProfileDirectory()
    {
        try
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        catch
        {
            // Not resolvable on every head; the regex below is the general case anyway.
            return string.Empty;
        }
    }

    /// <summary>
    /// Removes the account name from any home-directory path in text bound for Sentry.
    /// </summary>
    /// <remarks>
    /// Log messages are written by call sites that reasonably assume they stay on the machine,
    /// and several of them interpolate a path the user chose — an export destination, a temp
    /// file, the app-data directory. A home directory contains the account name, so uploading
    /// one verbatim would send a username, which is the specific thing
    /// <c>SendDefaultPii = false</c> and the app store data declaration say we do not do. That
    /// option only governs what the SDK attaches on its own; it does not touch content the
    /// application supplies.
    /// <para>
    /// The account segment goes, the rest of the path stays: <c>/Users/jane/Documents/run.csv</c>
    /// becomes <c>/Users/&lt;account&gt;/Documents/run.csv</c>. Which folder and which file is the
    /// half that explains a failure, and only the name identifies anybody.
    /// </para>
    /// <para>
    /// Anchored on the <c>/Users/</c>, <c>\Users\</c> or <c>/home/</c> prefix, not on the account
    /// name as a bare word, so an account called <c>sam</c> does not turn every "same" and
    /// "sample" in a message into <c>&lt;account&gt;</c>. The one unanchored substitution is the
    /// full profile directory, which is long enough to be unambiguous.
    /// </para>
    /// <para>
    /// Order matters, and it used to be the other way round. The regex only ever eats ONE segment
    /// below the home root, so where a profile sits deeper — a domain-joined Linux box puts it at
    /// <c>/home/&lt;domain&gt;/&lt;account&gt;</c> — running it first rewrote <c>/home/&lt;domain&gt;</c>
    /// and left the account name standing, with nothing left for the exact replacement to find.
    /// That also made the exact replacement almost unreachable: for a profile anywhere under
    /// <c>/Users</c> or <c>/home</c>, the regex had already destroyed the string it searches for.
    /// </para>
    /// <para>
    /// Deliberately narrow: account names only. <see cref="RemovePrivateDetails"/> runs it first, then
    /// <see cref="PrivateDetails"/> takes out files, folders, addresses, serial numbers and device names.
    /// Stack frames get this rule alone, because their paths are source files.
    /// </para>
    /// </remarks>
    [return: NotNullIfNotNull(nameof(message))]
    private static string? RedactAccountNames(string? message) =>
        RedactAccountNames(message, UserProfileDirectory);

    [return: NotNullIfNotNull(nameof(message))]
    private static string? RemovePrivateDetails(string? message) =>
        PrivateDetails.Remove(RedactAccountNames(message));

    /// <inheritdoc cref="RedactAccountNames(string?)"/>
    /// <param name="message">The text to redact.</param>
    /// <param name="profileDirectory">
    /// This machine's profile directory, normally <see cref="UserProfileDirectory"/>. A parameter
    /// only so a test can pin a nested profile — <c>/home/&lt;domain&gt;/&lt;account&gt;</c>, the case
    /// the ordering above exists for — which no machine this suite runs on actually has.
    /// </param>
    [return: NotNullIfNotNull(nameof(message))]
    internal static string? RedactAccountNames(string? message, string profileDirectory)
    {
        if (string.IsNullOrEmpty(message)) { return message; }

        // The exact profile directory first: it is the longest and least ambiguous form, and the
        // only one that copes with a profile more than one segment below the home root.
        //
        // Anchored on a path boundary, not a bare substring: a profile of /Users/sam would
        // otherwise eat the front of /Users/sam2/run.csv and leave "~2/run.csv", corrupting
        // another account's path instead of redacting it. With the boundary, that path falls
        // through to the general rule below and comes out intact as /Users/<account>/run.csv.
        // Regex.Escape because a home directory may contain regex metacharacters, and the static
        // Regex.Replace because it caches by pattern — in production this pattern never varies.
        var redacted = string.IsNullOrEmpty(profileDirectory)
            ? message
            : Regex.Replace(
                message,
                Regex.Escape(profileDirectory) + @"(?=[/\\]|$)",
                "~",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Then the general case, which still has to run: it catches any OTHER account's home path
        // — another user on this machine, or a path that arrived from somewhere else entirely.
        return HomeDirectoryAccount.Replace(redacted, "${prefix}<account>");
    }

    /// <summary>
    /// Redacts the <b>string</b> elements of a structured log message's parameter list, which
    /// serialises as <c>logentry.params</c>. Every other element is passed on as it arrived.
    /// </summary>
    /// <remarks>
    /// Strings only, deliberately. <c>Params</c> is a collection of arbitrary objects, and running
    /// the rest through the redactor would mean stringifying them first — which would change the
    /// serialised payload for every parameter list in the app, sending a number as <c>"42"</c>
    /// instead of <c>42</c>. That is a behaviour change well past a scrub, and it buys nothing: a
    /// path arrives here as a string. Same rule, and the same reasoning, as the <c>Extra</c> loop
    /// in <see cref="ScrubAccountNames(SentryEvent)"/>, which also touches only string values.
    /// <para>
    /// The list is materialised rather than left as a lazy projection, so the serializer walks it
    /// once and cannot re-run a caller's enumerable a second time on its way onto the wire.
    /// </para>
    /// </remarks>
    private static IEnumerable<object>? RedactAccountNames(IEnumerable<object>? parameters) =>
        parameters?
            .Select(parameter => parameter is string text ? RemovePrivateDetails(text) : parameter)
            .ToList();

    /// <summary>
    /// <c>BeforeSend</c> hook: removes account names from an assembled event, at the last point
    /// before it leaves the process.
    /// </summary>
    /// <remarks>
    /// Here rather than at the ~89 <see cref="Error(Exception, string)"/> call sites, because
    /// per-call-site redaction cannot close this. The account name does not only arrive in a
    /// message we wrote: .NET builds <c>UnauthorizedAccessException</c>'s own text from the path,
    /// so an event whose message contains no path at all still ships one (#366 observed exactly
    /// that). A call site cannot redact a string it never sees, and a new call site added next
    /// year cannot forget a hook it never has to call.
    /// <para>
    /// Covered here: <see cref="SentryEvent.Message"/> (the template, the formatted form and the
    /// string parameters), every <c>SentryException.Value</c> — the exception text, and the half
    /// the call sites cannot reach — every stack frame's <c>FileName</c> and <c>AbsolutePath</c>,
    /// which on a local build are the compiling machine's home directory, the string values in
    /// <see cref="SentryEvent.Extra"/>, where <c>Error</c>'s own message travels, and
    /// <c>ServerName</c>, which <c>SendDefaultPii = false</c> should already leave unset.
    /// </para>
    /// <para>
    /// NOT covered here, deliberately: breadcrumbs, because <c>IEventLike.Breadcrumbs</c> is
    /// read-only and a hook handed the assembled event cannot rewrite them. They are scrubbed a
    /// step earlier instead — see the <c>Breadcrumb</c> overload. Also untouched are tags
    /// (<see cref="SetDeviceContext"/> sends the model, the firmware, the kind of link and a count)
    /// and non-string <c>Extra</c> values, which no call site populates with a path.
    /// </para>
    /// </remarks>
    internal static SentryEvent ScrubAccountNames(SentryEvent @event)
    {
        if (@event.Message is { } message)
        {
            @event.Message = new SentryMessage
            {
                Message = RemovePrivateDetails(message.Message),
                Formatted = RemovePrivateDetails(message.Formatted),
                Params = RedactAccountNames(message.Params)
            };
        }

        foreach (var exception in @event.SentryExceptions ?? [])
        {
            exception.Value = RemovePrivateDetails(exception.Value);

            foreach (var frame in exception.Stacktrace?.Frames ?? [])
            {
                frame.FileName = RedactAccountNames(frame.FileName);
                frame.AbsolutePath = RedactAccountNames(frame.AbsolutePath);
            }
        }

        // Materialised first: SetExtra writes back into the dictionary being read.
        foreach (var (key, value) in @event.Extra.ToList())
        {
            if (value is string text) { @event.SetExtra(key, RemovePrivateDetails(text)); }
        }

        @event.ServerName = RedactAccountNames(@event.ServerName);

        return @event;
    }

    /// <summary>
    /// <c>BeforeBreadcrumb</c> hook: removes account names from a breadcrumb before it joins
    /// the ring.
    /// </summary>
    /// <remarks>
    /// A second hook rather than one, because a breadcrumb is frozen by the time an event
    /// carries it: <c>Breadcrumb</c> exposes no setters and <c>IEventLike.Breadcrumbs</c> no
    /// way to replace the collection, so the only place a breadcrumb can still be rewritten is
    /// on its way in.
    /// <para>
    /// This reaches strictly more than the <see cref="LeaveBreadcrumb"/> call it replaces. The
    /// SDK writes its own breadcrumb for every captured exception, carrying that exception's
    /// message — the same text, and the same account name, that the <c>BeforeSend</c> hook
    /// above scrubs off the event itself. Nothing in this app could reach that one; this does.
    /// </para>
    /// </remarks>
    internal static Breadcrumb ScrubAccountNames(Breadcrumb breadcrumb)
    {
        var message = RemovePrivateDetails(breadcrumb.Message);
        var data = breadcrumb.Data?.ToDictionary(entry => entry.Key, entry => RemovePrivateDetails(entry.Value));

        // The original when nothing needed redacting, which is nearly every breadcrumb — and it
        // is the original that keeps its own timestamp. Breadcrumb's public constructor takes
        // none, so a rebuilt one is stamped "now"; on the rare path that does redact, "now" is
        // microseconds later, because this hook runs as the breadcrumb is added.
        if (message == breadcrumb.Message
            && (data is null || data.All(entry => entry.Value == breadcrumb.Data![entry.Key])))
        {
            return breadcrumb;
        }

        // Suppressed, not defaulted: Breadcrumb's own Message and Type properties are nullable
        // and the SDK serialises either as absent, but its public constructor annotates both
        // parameters as non-null. Passing the breadcrumb's real values through is the faithful
        // copy; substituting "" would invent content the original did not have.
        return new Breadcrumb(message!, breadcrumb.Type!, data, breadcrumb.Category, breadcrumb.Level);
    }

    /// <inheritdoc />
    public void AddBreadcrumb(string category, string message, BreadcrumbLevel level = BreadcrumbLevel.Info)
    {
        SentrySdk.AddBreadcrumb(
            message: message,
            category: category,
            level: MapBreadcrumbLevel(level));
    }

    /// <inheritdoc />
    public void SetDeviceContext(string model, string serialNumber, string firmwareVersion, string connectionType, int activeChannels)
    {
        PrivateDetails.Hide(serialNumber, "<serial>");
        SentrySdk.ConfigureScope(scope =>
        {
            scope.SetTag("daqifi.device_model", model ?? "unknown");
            scope.SetTag("daqifi.firmware_version", firmwareVersion ?? "unknown");
            scope.SetTag("daqifi.connection_type", connectionType);
            scope.SetTag("daqifi.active_channels", activeChannels.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
    }

    /// <inheritdoc />
    public void ClearDeviceContext()
    {
        SentrySdk.ConfigureScope(scope =>
        {
            scope.UnsetTag("daqifi.device_model");
            scope.UnsetTag("daqifi.firmware_version");
            scope.UnsetTag("daqifi.connection_type");
            scope.UnsetTag("daqifi.active_channels");
        });
    }

    /// <inheritdoc />
    public void Shutdown() => Shutdown(SessionEndStatus.Exited);

    /// <summary>
    /// <see cref="Shutdown()"/> with the status that ends the Sentry session: <c>Exited</c> for a
    /// normal close or a hand-off to the updater, <c>Crashed</c> for an exception that terminates
    /// the process.
    /// </summary>
    /// <remarks>
    /// The app's AppDomain handler is added before Sentry starts, so it runs before Sentry's own
    /// handler and disposes the hub first. Sentry's handler then cannot mark the session as crashed,
    /// so the app's handler must give that status here.
    /// </remarks>
    public void Shutdown(SessionEndStatus status)
    {
        EndSentrySession(status, ShutdownFlushTimeout);
        Reports.Dispose();
    }

    /// <summary>
    /// Ends the Sentry session with <paramref name="status"/>, then waits up to
    /// <paramref name="flushTimeout"/> for the reports to go.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Sentry 7.1.0 does not end the session when the SDK is disposed or when the process exits.
    /// It keeps the open session in a <c>.session</c> file in the cache folder, and the next start
    /// sends that session with the status <c>abnormal</c>. So a session that this method does not
    /// end counts as unhealthy in Sentry's release health, for the version that ran it. Measured
    /// with a console on Sentry 7.1.0 and this app's options: after <c>Init</c> and <c>Dispose</c>,
    /// and after <c>Init</c> and <c>Environment.Exit</c>, the <c>.session</c> file stayed. After
    /// <c>EndSession</c> and a flush, it was gone and the cache held an <c>exited</c> update.
    /// </para>
    /// <para>
    /// With no network, the update stays in the cache folder and goes on the next start, and the
    /// flush waits the full timeout. Nothing happens when Sentry is off.
    /// </para>
    /// </remarks>
    internal static void EndSentrySession(SessionEndStatus status, TimeSpan flushTimeout)
    {
        SentrySdk.EndSession(status);
        SentrySdk.FlushAsync(flushTimeout).GetAwaiter().GetResult();
    }

    private static Sentry.BreadcrumbLevel MapBreadcrumbLevel(BreadcrumbLevel level)
    {
        return level switch
        {
            BreadcrumbLevel.Debug => Sentry.BreadcrumbLevel.Debug,
            BreadcrumbLevel.Info => Sentry.BreadcrumbLevel.Info,
            BreadcrumbLevel.Warning => Sentry.BreadcrumbLevel.Warning,
            BreadcrumbLevel.Error => Sentry.BreadcrumbLevel.Error,
            BreadcrumbLevel.Critical => Sentry.BreadcrumbLevel.Error,
            _ => Sentry.BreadcrumbLevel.Info
        };
    }
    #endregion
}
