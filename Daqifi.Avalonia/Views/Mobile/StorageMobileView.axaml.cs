using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// Storage tab pivot host (#7): APP LOGS (locally-logged sessions) / DEVICE LOGS
/// (SD-card offload). Each half owns its own DataContext; the SD half is built
/// lazily on first open, mirroring the shell's lazy pane pattern.
/// </summary>
public partial class StorageMobileView : UserControl
{
    private bool _deviceLogsReady;
    private readonly LoggedSessionsMobileViewModel _appLogs;

    public StorageMobileView()
    {
        InitializeComponent();
        var appLogs = new LoggedSessionsMobileViewModel();
        appLogs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoggedSessionsMobileViewModel.IsViewerOpen)) { UpdatePivotStrip(); }
        };
        AppLogsHost.DataContext = _appLogs = appLogs;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdatePivotStrip();
    }

    /// <summary>
    /// In landscape the storage strip took height that the session
    /// plot needs (#1021). It is hidden while the viewer shows a session on a wide pane; Close and
    /// Back bring it back. The test uses this pane's own size, which hiding the strip does not
    /// change, so the strip cannot hide and show again in a loop.
    /// </summary>
    private void UpdatePivotStrip() =>
        PivotStrip.IsVisible = ShowsPivotStrip(Bounds.Size, VisibleAppLogs?.IsViewerOpen == true);

    internal static bool ShowsPivotStrip(Size size, bool viewerOpen) =>
        !(viewerOpen && LoggedSessionsMobileView.IsWide(size));

    /// <summary>Re-hydrate the locally-logged session list. Called each time the APP LOGS half
    /// becomes visible: by the shell when the Storage pane is shown, and by <see cref="OnAppLogs"/>
    /// when the user pivots back from DEVICE LOGS. The pane is cached (built once), so its ctor
    /// reload runs only once — without this, a session logged since the last visit stays hidden
    /// until the user manually taps Refresh.</summary>
    public void Refresh()
    {
        if (AppLogsHost.DataContext is LoggedSessionsMobileViewModel vm && vm.ReloadCommand.CanExecute(null))
        {
            vm.ReloadCommand.Execute(null);
        }
    }

    /// <summary>
    /// A phone recording is committed to SQLite while this pane is built (review of PR #609). The
    /// user can open Logged Data while Live Graph still says "Saving the recording…", and the visit's
    /// snapshot is then read before the commit. Re-read the list in place: unlike <see cref="Refresh"/>
    /// this keeps a session viewer the user opened meanwhile. The shell hides this pane with
    /// <c>IsVisible</c> rather than detaching it, so the subscription also covers a hidden list,
    /// which is cheap and means the next visit starts from a current list as well.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RecordingResultNotice.RecordingCommitted += OnRecordingCommitted;
        MobileShellViewModel.StreamingStopped += OnStreamingStopped;
        SessionStoreGate.Phone.ImportEnded += OnImportEnded;
        // The empty state says when a recording runs (#1265).
        LoggingManager.Instance.PropertyChanged += _appLogs.OnRunStateChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RecordingResultNotice.RecordingCommitted -= OnRecordingCommitted;
        MobileShellViewModel.StreamingStopped -= OnStreamingStopped;
        SessionStoreGate.Phone.ImportEnded -= OnImportEnded;
        LoggingManager.Instance.PropertyChanged -= _appLogs.OnRunStateChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnRecordingCommitted()
    {
        if (AppLogsHost.DataContext is LoggedSessionsMobileViewModel vm) { vm.RefreshSessions(); }
    }

    /// <summary>
    /// The user can open IN THIS APP during an import. The list was then read before the session was
    /// there, or before it was complete, so it is read again as after a recording.
    /// </summary>
    private void OnImportEnded() => Dispatcher.UIThread.Post(OnRecordingCommitted);

    /// <summary>A DEVICE LOGS list the device refused while it streamed can be listed now (#780).</summary>
    private void OnStreamingStopped()
    {
        if (DeviceLogsHost.Content is Control { DataContext: DeviceLogsViewModel vm }) { vm.NotifyStreamingStopped(); }
    }

    /// <summary>
    /// The APP LOGS view model while that half is the visible one; otherwise <c>null</c>. The shell's
    /// Back handling (#588) closes the session plot or a confirm overlay through it, and must not
    /// close one that the DEVICE LOGS half hides.
    /// </summary>
    internal LoggedSessionsMobileViewModel? VisibleAppLogs =>
        AppLogsHost.IsVisible ? AppLogsHost.DataContext as LoggedSessionsMobileViewModel : null;

    /// <summary>
    /// The DEVICE LOGS view model while that half is the visible one; otherwise <c>null</c>. Back
    /// closes its delete question through it (#1286).
    /// </summary>
    internal DeviceLogsViewModel? VisibleDeviceLogs =>
        DeviceLogsHost.IsVisible ? (DeviceLogsHost.Content as Control)?.DataContext as DeviceLogsViewModel : null;

    /// <summary>Shows the APP LOGS half, as a tap on IN THIS APP does (#1194).</summary>
    internal void ShowAppLogs()
    {
        if (AppLogsHost.IsVisible) { return; }
        AppLogsTab.IsChecked = true;
        OnAppLogs(AppLogsTab, new RoutedEventArgs());
    }

    /// <summary>
    /// Open session on an SD import's notice (#1214): shows IN THIS APP and opens the new session
    /// in its viewer, once the list that the pivot reloads has it (see
    /// <see cref="LoggedSessionsMobileViewModel.OpenImportedSessionAsync"/>).
    /// </summary>
    private void OpenImportedSession(LoggingSession session)
    {
        ShowAppLogs();
        if (AppLogsHost.DataContext is LoggedSessionsMobileViewModel vm)
        {
            _ = vm.OpenImportedSessionAsync(session, () => AppLogsHost.IsAttachedToVisualTree() && AppLogsHost.IsEffectivelyVisible);
        }
    }

    private void OnAppLogs(object? sender, RoutedEventArgs e)
    {
        AppLogsHost.IsVisible = true;
        DeviceLogsHost.IsVisible = false;
        UpdatePivotStrip();

        // The pivot is the one route into this half that the shell's Refresh does not cover, and
        // it is the route an SD import takes: importing happens on the DEVICE LOGS half, over its
        // own DataContext, and nothing bridges the two (#463). Without this the user comes back to
        // "NO LOGGED SESSIONS" and is told the import produced nothing, when it produced a session
        // that is already persisted. Reload is safe to re-run — it reads GetLoggingSessionsSnapshot,
        // which purges nothing.
        Refresh();
    }

    private void OnDeviceLogs(object? sender, RoutedEventArgs e)
    {
        // Build the SD pane on demand. Its DeviceLogsViewModel touches the device layer,
        // which can throw if that layer isn't ready — so fall back to a placeholder rather
        // than letting this click handler crash the app (mirrors the shell's defensive
        // BuildPage pattern). A failed build stays RETRYABLE: we only latch _deviceLogsReady
        // on success, so a later tap rebuilds once the layer is available (the placeholder
        // is not cached as the permanent content).
        if (!_deviceLogsReady)
        {
            try
            {
                // An iPhone cannot connect a device by USB (#983): only a head with a USB connector can.
                // The phone's one gate, so that a delete on the other half sees a running import.
                var viewModel = new DeviceLogsViewModel(SessionStoreGate.Phone) { CanUseUsb = MobileUsbConnector.IsAvailable, IsOnPhone = true };
                viewModel.OpenSessionRequested += OpenImportedSession;
                DeviceLogsHost.Content = new DeviceLogsMobileView { DataContext = viewModel };
                _deviceLogsReady = true;
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "Mobile: failed to build the Device Logs pane");
                DeviceLogsHost.Content = new TextBlock
                {
                    Text = "DAQiFi SD card logs are unavailable right now. Tap again to retry.",
                    Margin = new Thickness(24),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }
        }
        AppLogsHost.IsVisible = false;
        DeviceLogsHost.IsVisible = true;
        UpdatePivotStrip();
    }
}
