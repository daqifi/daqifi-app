using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View.Prototype;

/// <summary>
/// Interaction logic for LoggedDataPanePrototype.xaml
/// </summary>
public partial class LoggedDataPanePrototype : UserControl
{
    private readonly AppLogger _logger = AppLogger.Instance;
    private CancellationTokenSource? _renameSessionCts;
    private NavigationMethod _drawerReturnMethod;

    /// <summary>The view model whose selected session the NAME box shows. Null while the pane is
    /// not loaded, so an unloaded pane holds no subscription on it.</summary>
    private DaqifiViewModel? _nameBoxHost;

    /// <summary>True while <see cref="ShowSessionName"/> writes the NAME box. The rename handler
    /// runs on TextChanging, which the box raises inside that write, so this is how the handler
    /// knows that the text did not come from the user.</summary>
    private bool _showingSessionName;

    /// <summary>The plot area height at or below which it counts as short. Matches the
    /// <c>max-height:300</c> ContainerQuery in the AXAML, which hides the overview.</summary>
    internal const double PlotAreaShortHeight = 300;

    /// <summary>With the signal lab open, a lower pane shows no list of sessions.</summary>
    private const double ShortPaneHeight = 560;

    /// <summary>The search box and two sessions.</summary>
    private const double ListHeightBesideLab = 164;

    /// <summary>The height of one VISIBLE RANGE statistics row. Matches the row Grid's
    /// <c>Height="18"</c> in the AXAML, of which each StatsScroll MaxHeight is a multiple (#1148).</summary>
    internal const double StatsRowHeight = 18;

    /// <summary>The part of a statistics row that small wheel deltas (a touchpad) have moved but
    /// that has not yet made a whole row.</summary>
    private double _statsWheelRows;

    /// <summary>The height of the plot area's row in the APP LOGS grid (#806). With a session open
    /// the plot gets 3/4 of the height and the list 1/4 (#771). With none open the row is only as
    /// high as the empty state, so the list fills the pane.</summary>
    internal static GridLength PlotRowHeight(bool sessionOpen) =>
        sessionOpen ? new GridLength(3, GridUnitType.Star) : GridLength.Auto;

    public LoggedDataPanePrototype()
    {
        InitializeComponent();

        // WPF-only UIA hack dropped: upstream disabled VirtualizingStackPanel virtualization on
        // SessionList under the UI-test harness so off-screen rows appeared in the UIA tree.
        // Avalonia's headless automation drives the ItemsControl directly, so no analog is needed;
        // production virtualization behavior is unchanged.

        // Tunnelling: Enter on a focused row never reached a bubbling handler on the list (measured,
        // HeadlessBench LOGGED-KEYS/enter), so the list's own key handling marks it handled first.
        // The search box tunnels too: the TextBox uses Escape and Down itself.
        SessionList.AddHandler(KeyDownEvent, OnSessionListKeyDown, RoutingStrategies.Tunnel);
        SessionSearchBox.AddHandler(KeyDownEvent, OnSessionSearchKeyDown, RoutingStrategies.Tunnel);

        SessionDrawer.AddHandler(KeyDownEvent, OnDrawerKeyDown, RoutingStrategies.Tunnel);
        SessionDrawer.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsLoaded)
            {
                // The row may have been filtered out by a rename by the time layout settles.
                var opening = SessionDrawer.IsVisible;
                var session = _nameBoxHost?.LoggedData.SelectedLoggingSession;
                if (opening)
                {
                    _drawerReturnMethod = FocusReturn.MethodFor(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control);
                }
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsEffectivelyVisible || opening != SessionDrawer.IsVisible || ConfirmOverlayHost.IsVisible)
                    {
                        return;
                    }

                    if (opening)
                    {
                        SessionNameTextBox.Focus();
                        SessionNameTextBox.SelectAll();
                    }
                    else
                    {
                        FocusSessionOrSearch(session, _drawerReturnMethod);
                    }
                }, DispatcherPriority.Loaded);
            }
        };

        // #771: a short plot area starts with the VISIBLE RANGE card closed. Not while no session
        // is open: the plot area is then only the empty state's height (#806), which says nothing
        // about the room a plot will get.
        PlotArea.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Height > 0 && !NoSessionOpenState.IsVisible
                && DataContext is DaqifiViewModel { DbLogger: { } logger })
            {
                logger.FitStatsPanelToPlotArea(e.NewSize.Height <= PlotAreaShortHeight);
            }
        };

        // #1148: the wheel scrolls the statistics one row per notch. The default 50 px step is not a
        // whole number of rows and skipped a row in a 2-row box. Tunnelling, so this runs before the
        // ScrollViewer's own wheel handling, which then sees the event handled.
        StatsScroll.AddHandler(PointerWheelChangedEvent, OnStatsWheel, RoutingStrategies.Tunnel);

        // #806: with no session open, the plot area holds one line of text and the list gets the
        // rest of the height. With a session open, the plot gets 3/4 again (#771). Set once here
        // too: the panel starts visible, so a pane that opens with no session sees no change.
        // The signal lab below the plot needs room. The list then has two rows, and in a short window none.
        void FitPlotRow()
        {
            var isLabOpen = RecordedLab.IsVisible;
            var hidesList = isLabOpen && AppLogsContent.Bounds.Height < ShortPaneHeight;
            AppLogsContent.RowDefinitions[0].Height = PlotRowHeight(sessionOpen: !NoSessionOpenState.IsVisible);
            AppLogsContent.RowDefinitions[2].MinHeight = hidesList ? 0 : 110;
            AppLogsContent.RowDefinitions[2].Height =
                hidesList ? new GridLength(0) : isLabOpen ? new GridLength(ListHeightBesideLab) : new GridLength(1, GridUnitType.Star);
            SessionListArea.IsVisible = !hidesList;
            PlotArea.Classes.Set("besideLab", hidesList);
        }

        FitPlotRow();
        RecordedLab.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) { FitPlotRow(); } };
        AppLogsContent.SizeChanged += (_, e) => { if (RecordedLab.IsVisible && e.HeightChanged) { FitPlotRow(); } };
        NoSessionOpenState.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
            {
                FitPlotRow();
            }
        };

        Loaded += (_, _) => FollowNameBoxHost(DataContext as DaqifiViewModel);
        DataContextChanged += (_, _) =>
        {
            if (IsLoaded)
            {
                FollowNameBoxHost(DataContext as DaqifiViewModel);
            }
        };

        // Unloading does not cancel a rename that the 250 ms debounce still holds back: the write
        // belongs to LoggingManager, not to this view, and it completes after the pane has gone.
        // The cancel that was here lost a name typed just before a tab switch, with Enter or not:
        // the app showed it, and the next launch showed the old name (review of #684).
        Unloaded += (_, _) => FollowNameBoxHost(null);
    }

    private void OnStatsWheel(object? sender, PointerWheelEventArgs e)
    {
        var maxOffset = StatsScroll.Extent.Height - StatsScroll.Viewport.Height;
        if (e.Delta.Y == 0 || maxOffset <= 0)
        {
            return;
        }

        (var offset, _statsWheelRows) = StatsWheelStep(StatsScroll.Offset.Y, maxOffset, e.Delta.Y, _statsWheelRows);
        StatsScroll.Offset = new Vector(StatsScroll.Offset.X, offset);
        e.Handled = true;
    }

    /// <summary>
    /// The statistics offset after a wheel event of <paramref name="deltaY"/> notches (negative is
    /// down): one row per notch, always on a row edge, inside 0 to <paramref name="maxOffset"/>.
    /// A fraction of a notch is kept in the returned remainder until it makes a whole row.
    /// </summary>
    internal static (double Offset, double Remainder) StatsWheelStep(double offset, double maxOffset, double deltaY, double remainder)
    {
        var rows = remainder - deltaY;
        var whole = Math.Truncate(rows);
        var lastRow = Math.Floor(maxOffset / StatsRowHeight + 0.5);
        var row = Math.Clamp(Math.Round(offset / StatsRowHeight) + whole, 0, lastRow);
        return (row * StatsRowHeight, rows - whole);
    }

    private void FocusSessionOrSearch(LoggingSession? session, NavigationMethod method)
    {
        if (session is null || SessionList.ContainerFromItem(session)?.Focus(method) != true)
        {
            SessionSearchBox.Focus(method);
        }
    }

    /// <summary>
    /// The session list's keys. Enter opens the highlighted session on the plot, as a click on its
    /// row does. Delete (and Backspace, the key a Mac keyboard labels "delete") asks to delete it,
    /// through the same command and confirmation as the row's trash button. F2 opens its settings
    /// with the name selected, so the user can type a new name at once.
    /// </summary>
    /// <remarks>
    /// The arrow keys only move the highlight; they do not open a session. Opening one reads all
    /// its samples behind a busy overlay that covers the pane, so opening on every arrow press
    /// would make the user wait for each session they pass on the way to the one they want.
    /// </remarks>
    private void OnSessionListKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && MoveInRow(e))
        {
            e.Handled = true;
            return;
        }

        // A row's own action buttons keep their keys: Enter on the focused cog opens the settings.
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || DataContext is not DaqifiViewModel vm
            || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        // The row that has the focus, else the selected row.
        var session = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as LoggingSession
                      ?? SessionList.SelectedItem as LoggingSession;
        if (session is null)
        {
            return;
        }

        System.Windows.Input.ICommand? command = e.Key switch
        {
            Key.Enter => vm.LoggedData.DisplayLoggingSessionCommand,
            Key.Delete or Key.Back => vm.LoggedData.DeleteLoggingSessionCommand,
            Key.F2 => vm.LoggedData.OpenLoggingSessionSettingsCommand,
            _ => null,
        };
        if (command is null)
        {
            return;
        }

        e.Handled = true;

        // The busy overlay stops a click while a session loads or deletes, but not a key. A second
        // Enter during a load started a second load, and either one's end cleared the overlay while
        // the other still ran (#732 review). So a key does what a click could do then: nothing.
        if (vm.LoggedData.IsLoggedDataBusy || !command.CanExecute(session))
        {
            return;
        }

        command.Execute(session);
    }

    /// <summary>The button goes away with the comparison, so the focus goes to the highlighted row.</summary>
    private void OnStopComparing(object? sender, RoutedEventArgs e)
    {
        var method = FocusReturn.MethodFor(sender as Control);
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null)
            {
                FocusSessionOrSearch((DataContext as DaqifiViewModel)?.LoggedData.SelectedLoggingSession, method);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Moves the focus between a row and its buttons: Right or Tab to the next one, Left, Shift+Tab or Escape back.
    /// Tab from the last button leaves the list, and Shift+Tab from the row too, as the list itself does it. Without this
    /// no key reached the buttons, because the whole list is one stop for Tab.
    /// </summary>
    private static bool MoveInRow(KeyEventArgs e)
    {
        var isTab = e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift;
        if ((!isTab && e.KeyModifiers != KeyModifiers.None)
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } row)
        {
            return false;
        }

        var buttons = row.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(panel => panel.Classes.Contains("rowActions"))
            ?.Children.OfType<Button>().Where(button => button is { IsVisible: true, IsEffectivelyEnabled: true }).ToList();
        if (buttons is null) { return false; }

        // -1 is the row itself.
        var at = buttons.FindIndex(button => button.IsKeyboardFocusWithin);
        var to = e.Key switch
        {
            Key.Right => Math.Min(at + 1, buttons.Count - 1),
            Key.Left => Math.Max(at - 1, -1),
            Key.Tab => e.KeyModifiers == KeyModifiers.Shift ? at - 1 : at + 1,
            Key.Escape when at >= 0 => -1,
            _ => int.MinValue,
        };
        if (to < -1 || to >= buttons.Count) { return false; }

        return (to < 0 ? row : (InputElement)buttons[to]).Focus(isTab ? NavigationMethod.Tab : NavigationMethod.Directional);
    }

    private void OnDrawerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _nameBoxHost is { LoggedData.IsLoggingSessionSettingsOpen: true } host
            && SessionNameTextBox.ContextFlyout?.IsOpen != true && SessionNameTextBox.ContextMenu?.IsOpen != true)
        {
            e.Handled = true;
            host.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
        }
    }

    /// <summary>Escape empties the search box. Down moves to the list, onto the highlighted
    /// session or else the first one, so the user can type, press Down, then Enter.</summary>
    private void OnSessionSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when DataContext is DaqifiViewModel { LoggedData.SessionSearchText.Length: > 0 } vm:
                vm.LoggedData.ClearSessionSearchCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Down when SessionList.ItemCount > 0:
                if (SessionList.SelectedIndex < 0)
                {
                    SessionList.SelectedIndex = 0;
                }
                SessionList.ContainerFromIndex(SessionList.SelectedIndex)?.Focus(NavigationMethod.Directional);
                e.Handled = true;
                break;
        }
    }

    // Wired to TextChanging, not TextChanged (#681): Avalonia raises TextChanged later, through the
    // dispatcher, when the pane's own write is long over and nothing can tell it from typing. Two
    // of those deferred events saved text the user never typed: "Session {ID}" over an empty name,
    // and, in review of #684, an empty string over a saved name when the pane unloaded on a tab
    // switch. TextChanging is raised inside the write, so _showingSessionName is still set.
    private async void OnSessionNameChanged(object? sender, TextChangingEventArgs e)
    {
        // Only the user's own edits rename the session. The pane showing a name is not an edit, and
        // a pane that is not loaded has no host, so it renames nothing.
        if (_showingSessionName ||
            _nameBoxHost?.LoggedData.SelectedLoggingSession is not LoggingSession session ||
            sender is not TextBox textBox)
        {
            return;
        }

        // Treat blank input as "reset to default" so the DB and the Name getter
        // (which renders whitespace as "Session {ID}") stay consistent on reload. Empty, not null:
        // Sessions.Name is NOT NULL, so a null read the same in memory but could never be saved
        // (#427), which left the pane showing the default and the next launch showing the old name.
        // The box itself keeps what the user typed, even when that is nothing: it shows the getter's
        // "Session {ID}" only when the edit ends (ShowSessionName), never while the user types (#681).
        var newName = textBox.Text?.Trim() ?? string.Empty;
        session.Name = newName;

        _renameSessionCts?.Cancel();
        _renameSessionCts?.Dispose();

        var renameCts = new CancellationTokenSource();
        _renameSessionCts = renameCts;

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), renameCts.Token);

            // The write itself belongs to LoggingManager, which owns the sessions this pane lists
            // and the database they live in. A view knowing the Sessions table was the only place
            // in the app where markup code-behind opened a DbContext.
            await LoggingManager.Instance.PersistSessionNameAsync(session, newName, renameCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, $"Failed to update logging session name for session {session.ID}.");
        }
        finally
        {
            if (ReferenceEquals(_renameSessionCts, renameCts))
            {
                _renameSessionCts = null;
            }

            renameCts.Dispose();
        }
    }

    /// <summary>Leaving the NAME box ends the edit: an emptied box now shows "Session {ID}".</summary>
    private void OnSessionNameLostFocus(object? sender, RoutedEventArgs e)
    {
        // The box's own Cut/Copy/Paste menu takes the focus too, and the user is still editing while
        // it is open. TextBox.OnLostFocus makes the same exception before it clears the selection.
        if (SessionNameTextBox.ContextFlyout?.IsOpen == true || SessionNameTextBox.ContextMenu?.IsOpen == true)
        {
            return;
        }

        ShowSessionName();
    }

    /// <summary>Enter ends the edit the same way, and selects the name it shows, so a name typed
    /// next replaces it instead of going in front of it.</summary>
    private void OnSessionNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        ShowSessionName();
        SessionNameTextBox.SelectAll();
        e.Handled = true;
    }

    private void FollowNameBoxHost(DaqifiViewModel? host)
    {
        if (_nameBoxHost is not null)
        {
            _nameBoxHost.PropertyChanged -= OnNameBoxHostPropertyChanged;
            _nameBoxHost.LoggedData.PropertyChanged -= OnNameBoxHostPropertyChanged;
        }

        _nameBoxHost = host;

        // On unload (no host) the box keeps its text: there is no session to show, and the pane
        // must not write a name it does not have (review of #684).
        if (host is not null)
        {
            host.PropertyChanged += OnNameBoxHostPropertyChanged;
            host.LoggedData.PropertyChanged += OnNameBoxHostPropertyChanged;
            ShowSessionName();
            ShowSessionsOnThisComputerIfAsked();
        }
    }

    /// <summary>
    /// Open session on the SD card import dialog (#1214) asks the view model to show ON THIS
    /// COMPUTER. Read on load too: the pane is not loaded when the user went to another tab during
    /// the import.
    /// </summary>
    private void ShowSessionsOnThisComputerIfAsked()
    {
        if (_nameBoxHost is { ShowSessionsOnThisComputer: true } host)
        {
            AppLogsTab.IsChecked = true;
            host.ShowSessionsOnThisComputer = false;
        }
    }

    private void OnNameBoxHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The box now edits another session, so it shows that session's name. The drawer closing
        // needs nothing here, though a click on the scrim takes no focus: Avalonia takes the focus
        // from the box when the drawer hides, so LostFocus ends that edit (measured, #681).
        if (e.PropertyName == nameof(DaqifiViewModel.ShowSessionsOnThisComputer))
        {
            ShowSessionsOnThisComputerIfAsked();
            return;
        }

        if (e.PropertyName == nameof(LoggedDataViewModel.SelectedLoggingSession))
        {
            if (_nameBoxHost is { LoggedData: { IsLoggingSessionSettingsOpen: true, SelectedLoggingSession: null } } host)
            {
                host.LoggedData.CloseLoggedSessionSettingsCommand.Execute(null);
            }

            ShowSessionName();
        }
    }

    /// <summary>
    /// Puts the selected session's name in the NAME box: "Session {ID}" for a session with no name.
    /// </summary>
    /// <remarks>
    /// The box has no binding to <see cref="LoggingSession.Name"/> on purpose (#681). That getter
    /// returns "Session {ID}" for an empty name, so a binding put the default back into the box the
    /// moment the user emptied it, with the caret at the start, and the next name typed was saved as
    /// "Pump testSession 2". The pane writes the box only here, when an edit ends or a different
    /// session is shown, and never while the user types. This write is not a rename: the flag makes
    /// <see cref="OnSessionNameChanged"/> ignore the TextChanging it raises.
    /// </remarks>
    private void ShowSessionName()
    {
        _showingSessionName = true;
        try
        {
            SessionNameTextBox.Text = _nameBoxHost?.LoggedData.SelectedLoggingSession?.Name ?? string.Empty;
        }
        finally
        {
            _showingSessionName = false;
        }
    }
}
