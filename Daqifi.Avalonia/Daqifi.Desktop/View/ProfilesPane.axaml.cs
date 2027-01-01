using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

/// <summary>
/// Code-behind for the unified Profiles pane. Owns only the minimal lifecycle
/// wiring: constructs a <see cref="ProfilesPaneViewModel"/> when the pane is
/// attached if one has not already been injected, and tears it down on detach.
/// All profile state and commands live on the view model.
/// </summary>
public partial class ProfilesPane : UserControl
{
    private ProfilesPaneViewModel? _vm;

    /// <summary>Initializes the view; the view model follows visual-tree attachment.</summary>
    public ProfilesPane()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnOverlayKeyDown, RoutingStrategies.Tunnel);
        TrackDrawerFocus();
        DataContextChanged += (_, _) => HookViewModel();
    }

    private void HookViewModel()
    {
        if (_vm is not null) { _vm.DrawerTopRequested -= OnDrawerTopRequested; }
        _vm = DataContext as ProfilesPaneViewModel;
        if (_vm is not null) { _vm.DrawerTopRequested += OnDrawerTopRequested; }
    }

    // The buttons are at the end of the drawer and the reason for a refusal is at its top, out of view
    // in a low window. Posted: the binding shows the error first.
    private void OnDrawerTopRequested() =>
        Dispatcher.UIThread.Post(ProfileDrawerScroll.ScrollToHome, DispatcherPriority.Loaded);

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not ProfilesPaneViewModel vm) { return; }

        if (vm.ConfirmOverlay.IsOpen) { vm.ConfirmOverlay.NegativeCommand.Execute(null); }
        else if (vm.Setups.IsOpen) { vm.Setups.GoBackCommand.Execute(null); }
        else if (vm.IsDrawerOpen) { vm.CloseDrawerCommand.Execute(null); }
        else { return; }
        e.Handled = true;
    }

    // Enter on the gear must not leave keyboard focus (and its focus ring) on the tile
    // underneath the drawer. BusyCover does this for the confirmation.
    private void TrackDrawerFocus()
    {
        Control? previous = null;
        var method = NavigationMethod.Unspecified;
        ProfileDrawer.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty || !IsLoaded) { return; }
            var opening = ProfileDrawer.IsVisible;
            var restore = previous;
            previous = opening ? TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control : null;
            if (opening) { method = FocusReturn.MethodFor(previous); }
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsEffectivelyVisible || opening != ProfileDrawer.IsVisible || ProfileConfirmation.IsVisible) { return; }
                if (opening)
                {
                    // Show the distinguishing suffix of a long name without changing the edit.
                    var name = EditProfileName.IsEffectivelyVisible ? EditProfileName : CreateProfileName;
                    name.Focus();
                    name.CaretIndex = name.Text?.Length ?? 0;
                }
                else
                {
                    RestoreFocus(restore, method);
                }
            }, DispatcherPriority.Loaded);
        };
    }

    private void RestoreFocus(Control? previous, NavigationMethod method)
    {
        if (previous is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true }
            && previous.IsAttachedToVisualTree()
            && previous.Focus(method))
        {
            return;
        }

        // A confirmed delete removes the original gear. Creating the first profile or
        // deleting the last swaps which Add button is present.
        (AddProfileButton.IsEffectivelyVisible ? AddProfileButton : AddProfileButtonEmpty).Focus(method);
    }

    private void WriteTypedRate() => KeptNumber.Write(this);

    // On attach, not on Loaded as upstream does: Loaded runs below Render, so the pane was
    // presented for a frame with the host's DaqifiViewModel or null as its DataContext (#397).
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not ProfilesPaneViewModel)
            DataContext = new ProfilesPaneViewModel();
        ((ProfilesPaneViewModel)DataContext).DrawerValuesNeeded += WriteTypedRate;
        ((ProfilesPaneViewModel)DataContext).Setups.Lab = () => (TopLevel.GetTopLevel(this)?.DataContext as DaqifiViewModel)?.SignalLab;
        base.OnAttachedToVisualTree(e);
    }

    // A different tab detaches the pane with the drawer possibly still open. Cleanup saves that
    // edit; when the write fails the drawer is gone, so the reason goes to the app's
    // notifications, which outlive the pane (#541).
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is ProfilesPaneViewModel vm &&
            vm.Cleanup() is { } unsaved &&
            (e.RootVisual as StyledElement)?.DataContext is DaqifiViewModel shell)
        {
            shell.AddAppNotification(unsaved);
        }
        if (DataContext is ProfilesPaneViewModel gone) { gone.DrawerValuesNeeded -= WriteTypedRate; }
        DataContext = null;
    }
}
