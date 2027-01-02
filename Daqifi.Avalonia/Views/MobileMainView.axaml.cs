using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Orientation-adaptive mobile shell. LANDSCAPE renders the desktop's left nav
/// rail + content (~1:1 with the desktop app); PORTRAIT falls back to a bottom
/// tab bar. The content area is SHARED between both layouts (Grid col 1, row 0) —
/// only the nav chrome swaps, so the live Stream view and the lazily-built panes
/// are never re-parented or torn down on rotation.
///
/// The Stream tab stays ALWAYS attached (IsVisible-toggled) so switching panes
/// never disposes its ViewModel / drops the connection. Secondary panes build
/// lazily + defensively: some shared pane ViewModels need the mobile data-layer
/// host (App.InitializeMobile); if one fails to construct, a placeholder shows
/// instead of crashing (only the Stream tab needs no data layer).
/// </summary>
public partial class MobileMainView : UserControl
{
    private Control? _storagePage;
    private Control? _channelsPage;
    private Control? _profilesPage;
    private TopLevel? _backSource;
    private Button[] _navButtons = Array.Empty<Button>();
    private Button[] _railButtons = Array.Empty<Button>();
    private IActivatableLifetime? _activatable;
    private IInputPane? _inputPane;
    private IInsetsManager? _insets;
    private bool _keyboardRefreshPending;
    private Rect _keyboard;
    private readonly PopupAboveKeyboard _popupAboveKeyboard = new();
    private readonly OpenPopups _openPopups = new(TimeProvider.System);

    // Standalone, WPF-free notifications VM (like the mobile SettingsViewModel). Shared between the
    // top-bar bell badge and the Notifications overlay list (#11).
    private readonly MobileNotificationsViewModel _notifications = new();

    // Settings > ABOUT and the Open-source licenses page (#1004).
    private readonly MobileAboutViewModel _about = new();

    public MobileMainView()
    {
        Services.StartupTimeline.Mark("MobileMainView: XAML (with the Live Graph view) start");
        InitializeComponent();
        Services.StartupTimeline.Mark("MobileMainView: XAML done");
        // Both the bell badge (in TopCommandBar) and the overlay list bind to the one VM instance.
        TopCommandBar.DataContext = _notifications;
        NotificationsOverlay.DataContext = _notifications;
        AboutSection.DataContext = _about;

        ShowAlarmsInBell();
        StreamView.DataContextChanged += (_, _) => ShowAlarmsInBell();

        _ = ReportQuarantinedDatabaseAsync();
        _ = ReportCutRecordingsAsync();
        _navButtons = [NavStream, NavStorage, NavChannels, NavProfiles];
        _railButtons = [RailStream, RailStorage, RailChannels, RailProfiles];
        ShowStream();
        SizeChanged += (_, _) => UpdateOrientation();
        ContentSlot.SizeChanged += (_, _) => RefreshKeyboardInset();
        // A turn or an inset changes the rail's height. Android changes the system font size in
        // place, with no resize, so the tabs' height changes with the label's size (#1232).
        RailScroll.SizeChanged += (_, _) => UpdateRailDensity();
        RailStreamLabel.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBlock.FontSizeProperty) { UpdateRailDensity(); UpdateTopBarDensity(); }
        };
        TopBar.SizeChanged += (_, _) => UpdateTopBarDensity();
        // Discovery can insert a result above a focused IP or port after the keyboard
        // has settled. Only watch this row, not every layout pass of the live graph.
        StreamView.ManualConnectRow.PropertyChanged += (_, change) =>
        {
            if (change.Property == BoundsProperty && StreamView.ManualConnectRow.IsKeyboardFocusWithin)
            {
                RevealKeyboardFocus();
            }
        };
        UpdateOrientation();
        ApplySafeArea();
        // Handled taps too: a tap on a button or a list row must close the keyboard as well.
        AddHandler(TappedEvent, OnTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        // A tab with no device: its Scan for devices button goes to Live Graph and scans (#819, #1217).
        AddHandler(Mobile.MobileEmptyState.ScanRequestedEvent, (_, _) => ShowStreamAndScan());
        // Closing the app stopped a recording: its result is on Live Graph (#1015 review).
        AddHandler(MobileShellView.RecordingStoppedByCloseEvent, (_, _) => ShowStream());
        // A tap on a saved recording result on Live Graph: the session is in IN THIS APP (#1194).
        AddHandler(MobileShellView.OpenLoggedDataRequestedEvent, (_, _) => ShowAppLogs());
    }

    /// <summary>Takes the alarms of the last view model out of the bell, if there was one.</summary>
    private Action? _takeAlarmsOut;

    /// <summary>
    /// The alarms of the signal lab in the bell, so the user sees one on each tab. A new Android activity gives the
    /// stream view a new view model, with its own alarms (#763).
    /// </summary>
    private void ShowAlarmsInBell()
    {
        _takeAlarmsOut?.Invoke();
        _takeAlarmsOut = StreamView.DataContext is MobileShellViewModel shell
            ? Daqifi.Desktop.ViewModels.AlarmsInBell.Show(shell.SignalLab.Alarms,
                () => new Daqifi.Desktop.ViewModels.NotificationCenter.Slot(_notifications.NotificationList, isNewestFirst: true),
                line => AppLogger.Instance.Information(line))
            : null;
    }

    /// <summary>
    /// The first frame is on its way (#844). The callback runs before that frame's layout and
    /// render, so the start-up work is released from a background-priority post, which the
    /// dispatcher runs after the work it has queued at higher priority: the logger, Sentry and the
    /// database migration must not compete with the first frame. Neither mark proves that the frame
    /// was shown; compare builds with Android's <c>Displayed</c> line.
    /// </summary>
    private static void OnFirstFrame()
    {
        Services.StartupTimeline.FirstFrame();
        Dispatcher.UIThread.Post(static () =>
        {
            Services.StartupTimeline.Mark("dispatcher: background-priority post queued by the first animation callback; start-up work released");
            Daqifi.Desktop.App.ReleaseMobileStartupWork();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// If the start-up migration found DAQiFiDatabase.db unreadable and moved it aside, says so.
    /// Without this the phone's Storage pane is simply empty, which reads as deleted data rather
    /// than a damaged file the app preserved. Same sentence the desktop notification uses.
    /// </summary>
    /// <remarks>
    /// The migration runs on a pool thread and can still be running when this view is built
    /// (#844), so this waits for it. When it is already done, the notice is added at once.
    /// </remarks>
    private async Task ReportQuarantinedDatabaseAsync()
    {
        await Daqifi.Desktop.App.MobileDatabaseReady;
        if (DatabaseMigrator.DescribeQuarantineForUser() is { } quarantineNotice)
        {
            _notifications.Add(new Notifications { Message = quarantineNotice });
        }
    }

    /// <summary>
    /// Says that a crash, a force-stop or Android ended the process during a recording, and what is
    /// saved (#1181). On Live Graph and, as each recording that ended early, in the notifications.
    /// </summary>
    private async Task ReportCutRecordingsAsync()
    {
        await Daqifi.Desktop.App.MobileDatabaseReady;
        if (Daqifi.Desktop.App.ServiceProvider?.GetService<IDbContextFactory<LoggingContext>>() is not { } contexts) { return; }

        // Invoke, not Post: the notice is done only when it is on the screen.
        await Task.Run(() => RecordingMarker.ReportCut(contexts, notice => Dispatcher.UIThread.Invoke(() =>
        {
            _notifications.Add(new Notifications { Message = notice });
            StreamView.ShowCutRecording(notice);
        })));
    }

    /// <summary>
    /// The phone's half of #540: a channel's scale expression had no valid result for a sample, and
    /// the app dropped it. Subscribed while the shell is on screen, so a view the capture harness
    /// builds and throws away does not stay rooted by the static event.
    /// </summary>
    /// <remarks>
    /// Also listens for the app going to the background (#560). Android can stop a background app
    /// at any time after that and gives no further signal, so it is the last point an edit left
    /// open in the Profiles drawer can be saved. No lifetime offers the feature in the capture
    /// harness, so there it is simply not subscribed.
    /// </remarks>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The Android Back gesture (#588). Only a phone top level raises it.
        _backSource = TopLevel.GetTopLevel(this);
        _backSource?.RequestAnimationFrame(_ => OnFirstFrame());
        if (_backSource is not null) { _backSource.BackRequested += OnBackRequested; }
        _openPopups.Attach();
        _backSource?.AddHandler(GotFocusEvent, OnFocusMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        AbstractChannel.ScaleResultsRejected += OnScaleResultsRejected;
        AbstractStreamingDevice.StreamGapDetected += OnStreamGapDetected;
        Services.BackgroundActivityStatus.RecordingEndedEarly += OnRecordingEndedEarly;
        // The on-screen keyboard (#589). Only a phone top level has an input pane.
        _inputPane = TopLevel.GetTopLevel(this)?.InputPane;
        if (_inputPane is not null) { _inputPane.StateChanged += OnInputPaneStateChanged; }
        // The shell draws edge to edge and places the safe area itself (#1124). On Android the
        // new IME insets can also arrive after the window has already rotated.
        _insets = _backSource?.InsetsManager;
        if (_insets is not null) { _insets.SafeAreaChanged += OnSafeAreaChanged; }
        ApplySafeArea();
        _activatable = Application.Current?.TryGetFeature<IActivatableLifetime>();
        if (_activatable is not null) { _activatable.Deactivated += OnAppDeactivated; }
        if (_activatable is not null) { _activatable.Activated += OnAppActivated; }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_backSource is not null) { _backSource.BackRequested -= OnBackRequested; }
        _backSource?.RemoveHandler(GotFocusEvent, OnFocusMoved);
        _popupAboveKeyboard.Release();
        _openPopups.Dispose();
        _keyboard = default;
        _backSource = null;
        AbstractChannel.ScaleResultsRejected -= OnScaleResultsRejected;
        AbstractStreamingDevice.StreamGapDetected -= OnStreamGapDetected;
        Services.BackgroundActivityStatus.RecordingEndedEarly -= OnRecordingEndedEarly;
        if (_inputPane is not null) { _inputPane.StateChanged -= OnInputPaneStateChanged; }
        _inputPane = null;
        if (_insets is not null) { _insets.SafeAreaChanged -= OnSafeAreaChanged; }
        _insets = null;
        ContentArea.Margin = default;
        Mobile.KeyboardState.SetIsOpen(ContentArea, false);
        if (_activatable is not null) { _activatable.Deactivated -= OnAppDeactivated; }
        if (_activatable is not null) { _activatable.Activated -= OnAppActivated; }
        _activatable = null;
        // A destroyed activity takes the shell with it; save the open edit as desktop does when its
        // pane detaches (#560).
        SaveProfileEdit();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// The on-screen keyboard opened, closed or changed its height (#589).
    /// </summary>
    /// <remarks>
    /// On Android 15 and later the app is edge-to-edge, and the window does not resize for the
    /// keyboard. Without this the keyboard covers the manual IP row and its Connect button, and the
    /// user types the address blind. The content area is lifted by the part of it that the keyboard
    /// covers, so each pane's scroll viewer shrinks to the visible part of the screen. Then the
    /// focused text box is scrolled into view: it got the focus before the keyboard opened, when it
    /// was still on screen, so the scroll viewer had nothing to do at that time. The bottom nav stays
    /// under the keyboard, as in a native app.
    /// </remarks>
    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e) =>
        ApplyKeyboardInset(e.NewState == InputPaneState.Open ? e.EndRect : default);

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
    {
        ApplySafeArea();
        RefreshKeyboardInset();
    }

    /// <summary>
    /// Gives each screen edge's safe-area inset to the part at that edge (#1124), so the top bar,
    /// the tab bar and the rail fill the screen to its edges and their controls stay clear of the
    /// status bar, the Dynamic Island and the home indicator. Zero insets when there is no
    /// top level, or no insets manager (desktop and the capture harness).
    /// </summary>
    private void ApplySafeArea()
    {
        var safe = _insets?.SafeAreaPadding ?? default;
        TopBar.Padding = SafeAreaLayout.TopBar(safe);
        UpdateTopBarDensity();
        SideNav.Padding = SafeAreaLayout.SideNav(safe);
        BottomNav.Padding = SafeAreaLayout.BottomNav(safe);
        ContentSlot.Margin = SafeAreaLayout.Content(safe, landscape: SideNav.IsVisible);
        SettingsDrawer.Padding = NotificationsDrawer.Padding = SafeAreaLayout.Drawer(safe);
        SettingsDrawer.Width = NotificationsDrawer.Width = SafeAreaLayout.DrawerWidth + safe.Right;
        LicensesOverlay.Padding = safe;
    }

    // The IME can remain open across rotation without a StateChanged event (#1052).
    // Wait for the new layout, including the switch between bottom tabs and side rail,
    // then ask for the current keyboard bounds in the new top-level coordinates.
    private void RefreshKeyboardInset()
    {
        if (_inputPane is null || _keyboardRefreshPending) { return; }
        _keyboardRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _keyboardRefreshPending = false;
            if (_inputPane is not { } pane) { return; }
            ApplyKeyboardInset(pane.State == InputPaneState.Open ? pane.OccludedRect : default);
        }, DispatcherPriority.Background);
    }

    private void ApplyKeyboardInset(Rect keyboard)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) { return; }

        _keyboard = keyboard;
        _popupAboveKeyboard.Update(top, keyboard, _insets?.SafeAreaPadding.Top ?? 0);

        var slotBottom = ContentSlot.TranslatePoint(new Point(0, ContentSlot.Bounds.Height), top);
        if (slotBottom is null) { return; }

        var overlap = KeyboardInset.Overlap(slotBottom.Value.Y, keyboard);
        ContentArea.Margin = new Thickness(0, 0, 0, overlap);
        Mobile.KeyboardState.SetIsOpen(ContentArea, overlap > 0);
        RevealKeyboardFocus();
    }

    /// <summary>The user went to another box while the keyboard is open, possibly one in a popup.</summary>
    private void OnFocusMoved(object? sender, RoutedEventArgs e)
    {
        if (_keyboard.Height > 0 && TopLevel.GetTopLevel(this) is { } top)
        {
            _popupAboveKeyboard.Update(top, _keyboard, _insets?.SafeAreaPadding.Top ?? 0);
        }
    }

    private void RevealKeyboardFocus()
    {
        if (ContentArea.Margin.Bottom <= 0) { return; }
        // Wait for the scroll viewer to have the new viewport and content extent.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (ContentArea.Margin.Bottom > 0 &&
                    TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control focused &&
                    ContentArea.IsVisualAncestorOf(focused))
                {
                    focused.BringIntoView();
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// A tap outside the text box that has the focus closes the on-screen keyboard (#783).
    /// </summary>
    /// <remarks>
    /// The number pads that the IP and port boxes open have no Done key on iOS, so before this the
    /// keyboard stayed open over the Connect button until the app was closed. A tap is a press and
    /// release that did not move, so a drag that scrolls the page keeps the keyboard open. A tap on
    /// a button closes it too: the button may not take the focus.
    /// </remarks>
    private void OnTapped(object? sender, TappedEventArgs e)
    {
        var focus = TopLevel.GetTopLevel(this)?.FocusManager;
        if (focus?.GetFocusedElement() is not TextBox) { return; }
        if (e.Source is Visual tapped && tapped.FindAncestorOfType<TextBox>(includeSelf: true) is not null) { return; }
        // No text box has the focus after this, so the phone closes its keyboard.
        focus.Focus(null);
    }

    /// <summary>The app went to the background: HOME, the app switcher, a call (#560).</summary>
    private void OnAppDeactivated(object? sender, ActivatedEventArgs e)
    {
        SaveProfileEdit();
        // A discovery sweep must not keep the multicast lock while nobody can see it (#591).
        StreamView.OnAppDeactivated();
    }

    /// <summary>
    /// The app came back to the foreground (#590). A layout change made while it was in the
    /// background (the drawer that <see cref="OnAppDeactivated"/> closes, or the busy overlay that
    /// changes while the save picker is open) was arranged 0 wide, and the pane showed nothing
    /// until a rotation. This lays out the whole shell again, as a rotation does.
    /// </summary>
    /// <remarks>
    /// <see cref="ResumeRelayout.ScheduleAfterResume"/> says when, and why more than once.
    /// </remarks>
    private void OnAppActivated(object? sender, ActivatedEventArgs e)
    {
        StreamView.OnAppActivated();
        if (TopLevel.GetTopLevel(this) is { } top) { ResumeRelayout.ScheduleAfterResume(top, this); }
    }

    /// <summary>
    /// Saves an edit left open in the Profiles drawer (#560). The Profiles page is built once and
    /// kept, so leaving it never detaches it and desktop's <c>Cleanup</c> never runs; this goes
    /// through the close button's path instead. A failed write keeps the drawer open with the
    /// reason, and the reason also goes to the notifications, because the drawer is not on screen.
    /// <c>AddOnce</c>: every later tab change tries again and would stack copies of one sentence.
    /// </summary>
    private void SaveProfileEdit()
    {
        if (_profilesPage is { DataContext: ProfilesPaneViewModel profiles } &&
            MobileProfileEdit.SaveOnLeave(profiles) is { } unsaved)
        {
            AppLogger.Instance.Warning(PrivateDetails.InText(unsaved));
            _notifications.AddOnce(new Notifications { Message = unsaved });
        }
    }

    /// <summary>
    /// Raised from the streaming thread. <see cref="MobileNotificationsViewModel.AddOnce"/>
    /// marshals to the UI thread and does not stack a second copy of the same sentence.
    /// </summary>
    private void OnScaleResultsRejected(AbstractChannel channel) =>
        _notifications.AddOnce(new Notifications { Message = channel.RejectedScaleResultsNotification });

    /// <summary>
    /// The phone's half of #595: Core found a gap in a device's stream. <c>Add</c>, not
    /// <c>AddOnce</c>: the device raises this once per device per session, and two devices with one
    /// friendly name can raise the same text (review of PR #663). <c>Add</c> marshals too.
    /// </summary>
    private void OnStreamGapDetected(AbstractStreamingDevice device, Notifications notice) =>
        _notifications.Add(notice);

    /// <summary>
    /// A recording ended and the user did not stop it (#1283). Only the final text, which says what
    /// is saved. The user can be on another tab, where the banner on Live Graph does not show.
    /// </summary>
    private void OnRecordingEndedEarly(Services.EarlyRecordingEnd end)
    {
        if (!end.Saving) { _notifications.Add(new Notifications { Message = end.Text }); }
    }

    /// <summary>Landscape → desktop-style left rail; portrait → bottom nav.</summary>
    private void UpdateOrientation()
    {
        var b = Bounds;
        if (b.Width <= 0 || b.Height <= 0) { return; }
        var landscape = b.Width > b.Height;
        SideNav.IsVisible = landscape;
        BottomNav.IsVisible = !landscape;
        ApplySafeArea();
    }

    /// <summary>
    /// The height of the four rail tabs at the designed text size: 308 px, measured headless, and
    /// 4 px to spare.
    /// </summary>
    internal const double RailTabsHeight = 312;

    /// <summary>
    /// Whether the rail tabs must be compact to fit (#1232): when the rail is shorter than the tabs
    /// at this text size. The text grows with the system font, so the height does too; at 1.3x
    /// "Logged Data" also takes two lines, and the tabs measured 343 px, less than 1.3 x 312.
    /// </summary>
    internal static bool CompactsRail(double railHeight, double textScale) =>
        railHeight < RailTabsHeight * Math.Max(1, textScale);

    private double TextScale => RailStreamLabel.FontSize / Services.FontScale.DesignedSizes["FontSizeSmall"];

    private void UpdateRailDensity() =>
        SideNav.Classes.Set("compact", CompactsRail(RailScroll.Bounds.Height, TextScale));

    /// <summary>
    /// Whether the top bar buttons must be compact to fit (#1305). Measured headless, the bar is
    /// 142 px of icons and space and 167 px of words, which grow with the system font. Each word
    /// takes whole pixels, which adds up to 1 px. A "99+" badge adds 15 px.
    /// </summary>
    internal static bool CompactsTopBar(double barWidth, double textScale) =>
        barWidth < 143 + 15 + 167 * Math.Max(1, textScale);

    /// <summary>
    /// Whether the top bar has no room for the words even when compact, so it shows only the icons:
    /// a small split-screen or pop-up window (#1305). The compact bar has 57 px less space.
    /// </summary>
    internal static bool ShowsTopBarIconsOnly(double barWidth, double textScale) =>
        CompactsTopBar(barWidth + 57, textScale);

    private void UpdateTopBarDensity()
    {
        var width = TopBar.Bounds.Width - TopBar.Padding.Left - TopBar.Padding.Right;
        if (width <= 0) { return; } // before the first layout
        var iconsOnly = ShowsTopBarIconsOnly(width, TextScale);
        TopCommandBar.Classes.Set("iconsOnly", iconsOnly);
        TopCommandBar.Classes.Set("compact", !iconsOnly && CompactsTopBar(width, TextScale));
    }

    private void ShowStream()
    {
        SaveProfileEdit();
        StreamView.IsVisible = true;
        StreamView.RedrawPlot(force: true);
        SecondaryHost.IsVisible = false;
        SetActive(0);
    }

    /// <summary>
    /// The Scan for devices button of an empty state on another tab (#1217): Live Graph holds the
    /// scan, the device list and connect-by-IP. A scan that runs already goes on, because a second
    /// Scan command stops it.
    /// </summary>
    private void ShowStreamAndScan()
    {
        ShowStream();
        if (StreamView.DataContext is MobileShellViewModel { IsConnected: false, IsScanning: false } shell)
        {
            shell.ScanCommand.Execute(null);
        }
    }

    private void ShowSecondary(Control page, int index)
    {
        // Leaving Profiles for another tab hides the cached page with its drawer still open (#560).
        // Also on a tap of Profiles itself: the edit is saved and the user sees the list.
        SaveProfileEdit();
        SecondaryHost.Content = page;
        StreamView.IsVisible = false;
        SecondaryHost.IsVisible = true;
        SetActive(index);
    }

    /// <summary>Opens the DAQiFi support page via the platform launcher (the
    /// desktop top bar's help button; Process.Start on desktop → LaunchUriAsync
    /// cross-platform).</summary>
    private void OnHelp(object? sender, RoutedEventArgs e) => _ = WebLink.OpenAsync(MobileAboutViewModel.SupportUri.AbsoluteUri, this);

    private void OnPrivacyPolicy(object? sender, RoutedEventArgs e) => _ = WebLink.OpenAsync(MobileAboutViewModel.PrivacyPolicyUri.AbsoluteUri, this);

    private void OnSupport(object? sender, RoutedEventArgs e) => _ = WebLink.OpenAsync(MobileAboutViewModel.SupportUri.AbsoluteUri, this);

    /// <summary>
    /// Opens the share sheet with the app log (#1176). On an iPad the popover points at the item.
    /// </summary>
    private void OnShareLogs(object? sender, RoutedEventArgs e)
    {
        Rect? anchor = TopLevel.GetTopLevel(ShareLogsButton) is { } top
                       && ShareLogsButton.TranslatePoint(default, top) is { } origin
            ? new Rect(origin, ShareLogsButton.Bounds.Size)
            : null;
        _ = _about.ShareLogsAsync(anchor);
    }

    /// <summary>Opens the Open-source licenses page over Settings (#1004).</summary>
    private void OnLicenses(object? sender, RoutedEventArgs e)
    {
        LicensesOverlay.DataContext ??= _about;
        LicensesOverlay.IsVisible = true;
    }

    private void OnCloseLicenses(object? sender, RoutedEventArgs e) =>
        LicensesOverlay.IsVisible = false;

    /// <summary>Opens the settings overlay (#11) — the mobile analog of the desktop
    /// settings drawer. Binds a standalone <see cref="SettingsViewModel"/> (backed by
    /// DaqifiSettings.Instance, no DaqifiViewModel host needed).</summary>
    private void OnSettings(object? sender, RoutedEventArgs e)
    {
        // Only one full-screen overlay at a time — close the other so keyboard/switch-access
        // navigation can't leave both stacked (their scrims block touch but not Tab focus).
        NotificationsOverlay.IsVisible = false;
        LicensesOverlay.IsVisible = false;
        SettingsOverlay.DataContext ??= new SettingsViewModel();
        (SettingsOverlay.DataContext as SettingsViewModel)?.FollowErrorReports();
        SettingsOverlay.IsVisible = true;
    }

    private void OnCloseSettings(object? sender, RoutedEventArgs e) =>
        SettingsOverlay.IsVisible = false;

    /// <summary>Opens the notifications overlay (#11) — the mobile analog of the desktop bell +
    /// flyout. The overlay's DataContext (the shared notifications VM) is set in the ctor.</summary>
    private void OnNotifications(object? sender, RoutedEventArgs e)
    {
        // Mutually exclusive with the settings overlay (see OnSettings).
        SettingsOverlay.IsVisible = false;
        LicensesOverlay.IsVisible = false;
        NotificationsOverlay.IsVisible = true;
    }

    private void OnCloseNotifications(object? sender, RoutedEventArgs e) =>
        NotificationsOverlay.IsVisible = false;

    /// <summary>
    /// The Android Back gesture or key (#588). Closes the top-most open item and marks the event
    /// handled. With nothing open on Live Graph and a device connected, the app goes to the
    /// background as Home does (#1015). Otherwise the event stays unhandled and Android decides.
    /// </summary>
    /// <remarks>
    /// An unhandled Back can FINISH the activity (measured on a Galaxy A16, Android 16), not only
    /// move it to the background. A finished activity detaches the stream view, and the detach
    /// stops the stream and the recording and disconnects the device (#763), with no warning.
    /// </remarks>
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (CloseTopmost()
            || MobileBackNavigation.LeaveLikeHome(
                StreamView.DataContext is MobileShellViewModel { IsConnected: true },
                () => _activatable?.TryEnterBackground() == true))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Closes ONE item, the top-most first, and returns <c>true</c> when it did: the question before a
    /// connect takes a board over (it covers all), a panel or a list that opened from a button, the settings or
    /// notifications overlay (they cover the whole shell; the licenses page first, because it covers
    /// Settings and goes back to it), then an item inside the visible pane
    /// (<see cref="MobileBackNavigation"/>, or the Device sheet on Live Graph), then a secondary
    /// tab, which goes back to Live Graph.
    /// The hidden panes are not touched: an item the user cannot see is not the top-most one.
    /// </summary>
    private bool CloseTopmost()
    {
        if (StreamView.DataContext is MobileShellViewModel shell
            && MobileBackNavigation.Close(shell.TakeOverQuestionOverlay)) { return true; }
        if (WebLinkAnswer.CloseOpen()) { return true; }
        if (_openPopups.CloseNewest()) { return true; }
        if (LicensesOverlay.IsVisible) { LicensesOverlay.IsVisible = false; return true; }
        if (SettingsOverlay.IsVisible) { SettingsOverlay.IsVisible = false; return true; }
        if (NotificationsOverlay.IsVisible) { NotificationsOverlay.IsVisible = false; return true; }
        // On Live Graph: the Device sheet (#628), or the list of ADD DEVICE (#761).
        if (!SecondaryHost.IsVisible)
        {
            return StreamView.CloseDeviceSheet()
                || (StreamView.DataContext is MobileShellViewModel live && live.CloseAddDevice());
        }

        var closedInPane = SecondaryHost.Content switch
        {
            Control { DataContext: ProfilesPaneViewModel profiles } => MobileBackNavigation.Close(profiles),
            Control { DataContext: ChannelsPaneViewModel channels } => MobileBackNavigation.Close(channels),
            Mobile.StorageMobileView { VisibleAppLogs: { } sessions } => MobileBackNavigation.Close(sessions),
            Mobile.StorageMobileView { VisibleDeviceLogs: { } logs } => MobileBackNavigation.Close(logs.ConfirmOverlay),
            _ => false,
        };
        if (!closedInPane) { ShowStream(); }
        return true;
    }

    /// <summary>Opens a notification's link (e.g. a firmware "learn more"), mirroring the desktop
    /// flyout's link button.</summary>
    private void OnNotificationLink(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url }) { _ = WebLink.OpenAsync(url, this); }
    }

    private void OnStream(object? sender, RoutedEventArgs e) => ShowStream();

    private void OnStorage(object? sender, RoutedEventArgs e)
    {
        // Storage tab = the desktop Logged Data pane's APP LOGS / DEVICE LOGS pivot (#7);
        // StorageMobileView hosts both halves and builds its own DataContexts.
        _storagePage ??= BuildPage("Logged Data", static () => new Mobile.StorageMobileView());
        // Refresh the logged-session list on every visit: the pane is cached (built once),
        // so its ctor reload runs only once — a session logged since the last visit would
        // otherwise stay hidden until a manual Refresh.
        if (_storagePage is Mobile.StorageMobileView storage) { storage.Refresh(); }
        ShowSecondary(_storagePage, 1);
    }

    /// <summary>Logged Data on its IN THIS APP half, where a recording on the phone is (#1194).</summary>
    private void ShowAppLogs()
    {
        OnStorage(this, new RoutedEventArgs());
        (_storagePage as Mobile.StorageMobileView)?.ShowAppLogs();
    }

    private void OnChannels(object? sender, RoutedEventArgs e) =>
        ShowSecondary(
            _channelsPage ??= BuildPage(
                "Channels",
                () => new ChannelsMobileView { DataContext = new ChannelsPaneViewModel(StreamHost) }),
            2);

    private void OnProfiles(object? sender, RoutedEventArgs e) =>
        ShowSecondary(
            _profilesPage ??= BuildPage(
                "Profiles",
                () =>
                {
                    var profiles = new ProfilesPaneViewModel(StreamHost);
                    profiles.Setups.Lab = () => (StreamView.DataContext as MobileShellViewModel)?.SignalLab;
                    return new ProfilesMobileView { DataContext = profiles };
                }),
            3);

    /// <summary>
    /// The Channels and Profiles tabs change a stream with no recording through the Stream tab's
    /// shell, which stops it, applies the change and starts it again (#898).
    /// </summary>
    private IChannelSelectionHost StreamHost => _streamHost ??= new CurrentShellHost(() => StreamView.DataContext as IChannelSelectionHost);

    private IChannelSelectionHost? _streamHost;

    /// <summary>
    /// Sends each call to the shell the Stream tab shows now. The tabs are built once, but the
    /// Stream tab binds a new shell when it attaches again (#763). With no shell, no stream runs.
    /// </summary>
    private sealed class CurrentShellHost(Func<IChannelSelectionHost?> current) : IChannelSelectionHost
    {
        public bool IsPreviewRunning => current()?.IsPreviewRunning == true;

        public bool IsPreviewWaitingForInput => current()?.IsPreviewWaitingForInput == true;

        public void RestartPreview(Action applyChange) => current()?.RestartPreview(applyChange);

        public void StopRecording() => current()?.StopRecording();

        public bool IsStartingPreview => current()?.IsStartingPreview == true;
    }

    /// <summary>
    /// Build a projected pane, or a placeholder if its shared ViewModel fails to
    /// construct (e.g. the mobile data layer didn't initialize). A safety net so a
    /// pane can never crash the whole app.
    /// </summary>
    private static Control BuildPage(string title, Func<Control> factory)
    {
        try
        {
            return factory();
        }
        catch (Exception ex)
        {
            return BuildPlaceholder(title, ex);
        }
    }

    private static Control BuildPlaceholder(string title, Exception ex)
    {
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 10,
            Margin = new Thickness(24),
        };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "This pane is temporarily unavailable. The app database "
                 + "didn't open. Streaming and the DAQiFi SD card are unaffected.",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 320,
        });
        return panel;
    }

    /// <summary>Highlight the active pane in BOTH nav chromes (bottom bar + rail).</summary>
    private void SetActive(int index)
    {
        for (var i = 0; i < _navButtons.Length; i++)
        {
            _navButtons[i].Classes.Set("active", i == index);
        }
        for (var i = 0; i < _railButtons.Length; i++)
        {
            _railButtons[i].Classes.Set("active", i == index);
        }
    }
}
