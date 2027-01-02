using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;
using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Daqifi.Desktop;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppLogger _appLogger = AppLogger.Instance;

    // Window placement (size, position, maximized, tab) kept between runs. Downstream-only.
    private readonly string _placementPath = WindowPlacement.DefaultPath;
    private readonly DispatcherTimer _placementSaveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _isTrackingPlacement;
    private readonly WindowPlacementTracker _placement = new();

    /// <summary>
    /// "DAQiFi v3.3.0-beta.39": the version a release was tagged with, prerelease label included,
    /// so a beta tester can tell which beta they are on (#533). Build metadata (<c>+sha</c>) is
    /// left out, as on the mobile screen. Falls back to the assembly version if none resolves.
    /// </summary>
    // Downstream-only: upstream showed Major.Minor.Build of the entry assembly.
    internal static string WindowTitle(string? semantic, Version? assemblyVersion) =>
        semantic is not null
            ? $"DAQiFi v{semantic}"
            : assemblyVersion is null
                ? "DAQiFi"
                : $"DAQiFi v{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";

    public MainWindow()
    {
        try
        {
            InitializeComponent();

            Title = WindowTitle(AppVersion.Semantic, Assembly.GetExecutingAssembly().GetName().Version);

            Activated += (_, _) => (DataContext as DaqifiViewModel)?.OnWindowActivated();

            // Closed, not Closing: a close can be cancelled, and a quit during a run cancels the
            // first one while it ends the run (#1218).
            Closed += (sender, e) =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                {
                    lifetime.ShutdownRequested -= OnShutdownRequested;

                    // The app ends with its last window, and the console is a window of its own, so
                    // it would keep the app running with no main window.
                    foreach (var console in lifetime.Windows.OfType<DebugWindow>().ToList()) { console.Close(); }
                }

                if (DataContext is DaqifiViewModel viewModel)
                {
                    viewModel.Dispose();
                }
            };

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownRequested += OnShutdownRequested;
            }
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Error in MainWindow");
        }

        DataContext = new DaqifiViewModel();
        RestorePlacement();
    }

    /// <summary>
    /// Opens the window where it was when it last closed: the same size and position (moved onto a
    /// screen that is still connected), maximized if it was, on the same tab. With nothing saved, it
    /// opens centred at a size that fits the screen. Then starts saving any change, one second after
    /// the last one, so a crash loses at most that second.
    /// </summary>
    // Downstream-only: upstream always opened at 800x600 on the first tab.
    private void RestorePlacement()
    {
        try
        {
            _placement.SetNormalBounds(Position, new Size(Width, Height));

            if (DataContext is not DaqifiViewModel viewModel) { return; }

            var screens = Screens.All.Select(s => new ScreenArea(s.WorkingArea, s.Scaling, s.IsPrimary)).ToList();
            var saved = WindowPlacement.Load(_placementPath);
            // No saved placement: the first start, or a damaged file. Open at a size that fits the
            // screen instead of the view model's 800x600 (#771).
            var bounds = saved is null
                ? WindowPlacement.FirstStart(screens, new Size(MinWidth, MinHeight))
                : saved.FitTo(screens);
            if (bounds is { } fitted)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = fitted.Position;
                _placement.SetNormalBounds(fitted.Position, fitted.Size);
                // Width and Height are bound to these.
                viewModel.Width = (int)Math.Round(fitted.Size.Width);
                viewModel.Height = (int)Math.Round(fitted.Size.Height);
            }

            if (saved is not null)
            {
                if (saved.SelectedTab < MainTabs.ItemCount)
                {
                    viewModel.SelectedIndex = saved.SelectedTab;
                }

                if (saved.IsMaximized)
                {
                    _placement.RestoreMaximized(isPending: OperatingSystem.IsLinux());
                    if (_placement.IsMaximizePending)
                    {
                        MaximizeAfterShow();
                    }
                    else
                    {
                        SetCurrentValue(WindowStateProperty, WindowState.Maximized);
                    }
                }
            }

            _placementSaveTimer.Tick += (_, _) => SavePlacement();
            PositionChanged += (_, _) => OnPlacementChanged();
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DaqifiViewModel.SelectedIndex)) { SchedulePlacementSave(); }
                if (e.PropertyName == nameof(DaqifiViewModel.IsAnyDrawerOpen)) { UpdateDrawerFocus(viewModel); }
            };
            _isTrackingPlacement = true;
        }
        catch (Exception ex)
        {
            _appLogger.Error(ex, "Could not restore the window placement");
        }
    }

    /// <summary>
    /// Maximizes the window on Linux when the window manager has placed it (#1311). GNOME's window
    /// manager (mutter) before version 49 loses the maximized state of an X11 window that has it
    /// when it first shows: the window opens at its normal size, and the first move by the title bar
    /// then maximizes it (mutter issue 3385). A request that comes after the placement works.
    /// </summary>
    /// <remarks>
    /// <c>Opened</c> is too early: it comes before the window manager has seen the window. The window
    /// gets the focus only after its placement, so the first <c>Activated</c> is the moment. The timer
    /// is for a window that opens without the focus.
    /// </remarks>
    private void MaximizeAfterShow()
    {
        Activated += (_, _) => RequestPendingMaximize();
        Opened += (_, _) =>
        {
            var requestsLeft = 3;
            DispatcherTimer.Run(() =>
            {
                if (requestsLeft-- > 0)
                {
                    RequestPendingMaximize();
                }
                else
                {
                    _placement.StopWaitingForMaximize();
                }

                return _placement.IsMaximizePending && _isTrackingPlacement;
            }, TimeSpan.FromSeconds(1));
        };
    }

    private void RequestPendingMaximize()
    {
        // Normal only: a request would also bring back a window that the user has minimized.
        if (_placement.IsMaximizePending && _isTrackingPlacement && WindowState == WindowState.Normal)
        {
            SetCurrentValue(WindowStateProperty, WindowState.Maximized);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            _placement.OnWindowStateChanged(WindowState);
        }

        if (change.Property == ClientSizeProperty || change.Property == WindowStateProperty)
        {
            OnPlacementChanged();
        }
    }

    /// <summary>
    /// Records the normal bounds one dispatcher turn after a move, resize or state change, and saves
    /// a second after the last one. The turn matters: a maximize can change the size before the state
    /// in the same turn, and reading the size then would keep the maximized size as the normal one.
    /// Recording on every change, not only when the save runs, keeps a move or resize that is followed
    /// by a maximize within the second.
    /// </summary>
    private void OnPlacementChanged()
    {
        if (!_isTrackingPlacement) { return; }
        Dispatcher.UIThread.Post(CaptureNormalBounds, DispatcherPriority.Background);
        SchedulePlacementSave();
    }

    /// <summary>The run has ended and the devices are disconnected: the next close goes ahead (#1218).</summary>
    private bool _isReadyToClose;

    /// <summary>A quit is asking its question or ending the run (#1218).</summary>
    private bool _isPreparingToQuit;

    /// <summary>
    /// The app shutdown that closes this window now can be cancelled (review of #1231). The macOS
    /// Quit item and Cmd+Q call <c>TryShutdown()</c>, which raises <c>ShutdownRequested</c> first
    /// and then closes each window as a programmatic close, exactly as the forced
    /// <c>Shutdown()</c> does. Only this event tells the two apart.
    /// </summary>
    private bool _isCancellableShutdown;

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        _isCancellableShutdown = true;
        // For a shutdown that another handler cancels before any window closes.
        Dispatcher.UIThread.Post(() => _isCancellableShutdown = false);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The close button, Cmd+Q, the app menu's Quit and Alt+F4 all come here (#1218). A quit
        // used to leave the board streaming and the session with no sample count.
        if (!_isReadyToClose && DataContext is DaqifiViewModel viewModel && viewModel.HasWorkBeforeQuit)
        {
            var cancellable = _isCancellableShutdown;
            _isCancellableShutdown = false;
            if (MustCloseWithoutWaiting(e.CloseReason, cancellable))
            {
                viewModel.Shutdown();
            }
            else
            {
                e.Cancel = true;
                if (!_isPreparingToQuit)
                {
                    _isPreparingToQuit = true;
                    // Posted: this close (and a shutdown that asked for it) must end before the
                    // next one starts, also when nothing is left to wait for.
                    var reason = e.CloseReason;
                    Dispatcher.UIThread.Post(() => _ = QuitAfterRunEndsAsync(viewModel, reason));
                }

                base.OnClosing(e);
                return;
            }
        }

        if (_isTrackingPlacement)
        {
            SavePlacement();
            _isTrackingPlacement = false;
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// True when a question or a wait cannot finish before the window closes: the forced app
    /// shutdown (<c>Shutdown()</c> closes each window whatever <c>Closing</c> says), and the
    /// shutdown of the operating system, which gives an app a few seconds only. Cmd+Q and the
    /// macOS Quit item (<c>TryShutdown()</c>) and the close button go through the question.
    /// </summary>
    /// <param name="reason">Why the window closes.</param>
    /// <param name="isCancellableShutdown">An app shutdown raised <c>ShutdownRequested</c> first.</param>
    internal static bool MustCloseWithoutWaiting(WindowCloseReason reason, bool isCancellableShutdown) =>
        reason == WindowCloseReason.OSShutdown
        || (reason == WindowCloseReason.ApplicationShutdown && !isCancellableShutdown);

    /// <summary>
    /// Asks while a recording or a firmware update runs, ends it, and then closes again (#1218). A quit of the
    /// whole app (Cmd+Q, the app menu's Quit) quits the app again; a close of the window closes it.
    /// </summary>
    private async Task QuitAfterRunEndsAsync(DaqifiViewModel viewModel, WindowCloseReason reason)
    {
        try
        {
            if (!await viewModel.PrepareToQuitAsync(ConfirmQuitAsync))
            {
                // Cancel: the recording or the update continues, and nothing changed.
                return;
            }
        }
        catch (Exception ex)
        {
            // The user asked to quit. A failure to end the run is logged, and the app quits.
            _appLogger.Error(ex, "Could not end the run before the quit");
        }
        finally
        {
            _isPreparingToQuit = false;
        }

        _isReadyToClose = true;
        if (reason == WindowCloseReason.ApplicationShutdown
            && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.TryShutdown();
        }
        else
        {
            Close();
        }
    }

    /// <summary>
    /// "Stop and Quit" or "Cancel". Test mode asks nothing and stops, because an unattended run has
    /// nobody to answer.
    /// </summary>
    private static async Task<bool> ConfirmQuitAsync(string message)
    {
        if (AppDataPaths.IsTestMode)
        {
            return true;
        }

        var answer = await new AvaloniaMessageBoxService().ShowAsync(
            message, "Quit DAQiFi?", MessageBoxButton.OKCancel, MessageBoxImage.Warning, okLabel: "Stop and Quit");
        return answer == MessageBoxResult.OK;
    }

    private void SchedulePlacementSave()
    {
        if (!_isTrackingPlacement) { return; }
        _placementSaveTimer.Stop();
        _placementSaveTimer.Start();
    }

    private void CaptureNormalBounds()
    {
        if (_isTrackingPlacement) { _placement.Capture(WindowState, Position, ClientSize); }
    }

    private void SavePlacement()
    {
        _placementSaveTimer.Stop();
        CaptureNormalBounds();
        var selectedTab = DataContext is DaqifiViewModel viewModel ? Math.Max(viewModel.SelectedIndex, 0) : 0;
        new WindowPlacement(_placement.NormalPosition.X, _placement.NormalPosition.Y,
                _placement.NormalSize.Width, _placement.NormalSize.Height, _placement.IsMaximized, selectedTab)
            .Save(_placementPath);
    }

    private Control? _drawerOpener;
    private NavigationMethod _drawerNavigation;

    // The SplitView scrim stops clicks but leaves covered commands keyboard-accessible (#1086).
    // The pane cycles Tab after focus enters it. IsAnyDrawerOpen also notifies on a panel
    // switch, when SplitView stays open and its PaneOpened event does not fire again.
    private void UpdateDrawerFocus(DaqifiViewModel shell)
    {
        if (shell.IsAnyDrawerOpen)
        {
            if (!DrawerPane.IsKeyboardFocusWithin && FocusManager?.GetFocusedElement() is Control source)
            {
                _drawerOpener = source;
                _drawerNavigation = FocusReturn.MethodFor(source);
            }
            // Let visibility bindings and the newly visible header's template settle first.
            Dispatcher.UIThread.Post(() =>
            {
                if (shell.IsAnyDrawerOpen && !DrawerPane.IsKeyboardFocusWithin)
                {
                    FocusDrawer(_drawerNavigation);
                }
            }, DispatcherPriority.Loaded);
            return;
        }

        var opener = _drawerOpener;
        _drawerOpener = null;
        if (opener is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } ||
            TopLevel.GetTopLevel(opener) != this || !opener.Focus(_drawerNavigation))
        {
            SettingsButton.Focus(_drawerNavigation);
        }
    }

    private void FocusDrawer(NavigationMethod method) =>
        DrawerPane.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable)?
            .Focus(method);

    /// <summary>
    /// The drawer pane closes itself on a click outside it and on Escape (#615). It does that with
    /// SetCurrentValue, which leaves the view-model flags true: the pane would close on screen while
    /// the flags still said "open", and the next click on that same panel's button would set a flag
    /// that is already set and open nothing. So a close the view did not ask for is cancelled here
    /// and turned into the flag change, which closes the pane through its binding. A close that the
    /// flags asked for finds them already false and goes ahead.
    /// </summary>
    // Downstream-only: upstream's MahApps flyouts had no shared host.
    /// <summary>
    /// Escape closes the open right-side panel wherever focus is (#615). The SplitView handles
    /// Escape itself only when the key reaches it, which it does not when focus stays on the
    /// top-bar button that opened the panel, so the window takes it on the way up. A key the
    /// pane (or a control inside it, such as an open dropdown) already handled never gets here.
    /// </summary>
    // Downstream-only: upstream's MahApps flyouts closed on their own.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        // The top bar is outside the scrim. A pointer click there (e.g. Help)
        // must not let the next Tab take a shortcut back into the covered page.
        if (!e.Handled && e.Key == Key.Tab && DrawerHost.IsPaneOpen && !DrawerPane.IsKeyboardFocusWithin)
        {
            FocusDrawer(NavigationMethod.Tab);
            e.Handled = true;
        }
        if (!e.Handled && e.Key == Key.Escape && DataContext is DaqifiViewModel viewModel
            && viewModel.DismissDrawer())
        {
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private void OnPaneClosing(object? sender, CancelRoutedEventArgs e)
    {
        if (DataContext is DaqifiViewModel viewModel && viewModel.IsAnyDrawerOpen)
        {
            e.Cancel = true;
            // Posted, not inline: this runs inside the pane's IsPaneOpen coercion.
            Dispatcher.UIThread.Post(viewModel.CloseDrawers);
        }
    }
}
