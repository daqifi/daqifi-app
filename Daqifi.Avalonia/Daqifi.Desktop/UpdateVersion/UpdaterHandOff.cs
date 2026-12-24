using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.UpdateVersion;

/// <summary>
/// The last step of "Restart to update": starts the updater, does the work of a quit, closes the
/// app's logging, and exits.
/// </summary>
/// <remarks>
/// <para>
/// The updater exits the app itself, so the lifetime <c>Exit</c> event does not occur and
/// <c>App.OnExit</c> does not run. Before this step was added, the app did not end its Sentry
/// session on an update, and Sentry recorded the session of the old version as <c>abnormal</c>
/// on each update. So this step does the work of <c>App.OnExit</c> itself, after the updater has
/// started and before the app exits.
/// </para>
/// <para>
/// Velopack 1.3.39 <c>ApplyUpdatesAndRestart</c> is <c>WaitExitThenApplyUpdates</c> and then
/// <c>Environment.Exit(0)</c>. The first starts <c>Update.exe</c>, which waits for this process to
/// exit, and Velopack documents it for an app that must clean up before it exits. The service gives
/// those two calls to this method separately.
/// </para>
/// </remarks>
public static class UpdaterHandOff
{
    /// <summary>
    /// Starts the updater, then does the work of a quit, then closes logging, then exits. If the
    /// updater does not start, nothing else occurs: the exception goes to the caller, and the app and
    /// its logging continue.
    /// </summary>
    /// <param name="startUpdater">Starts the updater, which waits for this process to exit. Throws if it cannot start it.</param>
    /// <param name="beforeExit">Stops and disconnects the devices. The main window does not close, so its own quit does not run.</param>
    /// <param name="closeLogging">Ends the error-reporting session and sends the pending reports.</param>
    /// <param name="exit">Exits the process.</param>
    public static void Run(Action startUpdater, Action beforeExit, Action closeLogging, Action exit)
    {
        startUpdater();

        // The updater runs now and waits for this process, so the app must exit whatever happens
        // here.
        try
        {
            beforeExit();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Could not stop the devices before the restart to update");
        }

        // The logging that failed is the only place to report it to, and a session that does not end
        // only shows in Sentry as abnormal, as before.
        try
        {
            closeLogging();
        }
        catch (Exception)
        {
            // Exit all the same: see above.
        }

        exit();
    }
}
