using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.Desktop.View;

/// <summary>
/// A small status window shown during database migration to inform the user
/// that an upgrade is in progress. Only displayed when there are pending migrations.
/// </summary>
public partial class MigrationStatusWindow : Window
{
    /// <summary>
    /// What the window says while it waits for another DAQiFi window: one that migrates the same
    /// database, or one (perhaps an older version) that must close first (#849).
    /// </summary>
    internal const string WaitingForOtherProcessText =
        "Another DAQiFi window is using the database. Waiting for it...\nIf this does not end, close the other DAQiFi window.";

    public MigrationStatusWindow()
    {
        InitializeComponent();
    }

    /// <summary>Tells the user that the upgrade waits for another DAQiFi window (#849).</summary>
    public void ShowWaitingForOtherProcess() => StatusText.Text = WaitingForOtherProcessText;

    /// <summary>
    /// Keeps the UI thread drawing this window and handling input until <paramref name="work"/>
    /// completes, then returns. It does not throw: the caller reads the task's result.
    /// </summary>
    /// <remarks>
    /// A nested dispatcher frame, as <see cref="SplashWindow.ShowAndWaitForPaint"/> uses, and not an
    /// <c>await</c>: the app's startup continues synchronously after the migration, so every host
    /// that boots it (the app, HeadlessBench, the capture harness) still finds the main window
    /// when the boot returns.
    /// </remarks>
    public static void WaitWhileResponsive(Task work)
    {
        var frame = new DispatcherFrame();
        work.ContinueWith(
            _ => Dispatcher.UIThread.Post(() => frame.Continue = false),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        Dispatcher.UIThread.PushFrame(frame);
    }
}
