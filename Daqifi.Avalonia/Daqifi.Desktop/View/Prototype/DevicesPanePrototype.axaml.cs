using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input.Platform; // Avalonia 12: IClipboard.SetTextAsync is an extension method
using Avalonia.Interactivity;
using Avalonia.Threading;
using Daqifi.Desktop.View.Flyouts;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.ViewModels;
using System.ComponentModel;

namespace Daqifi.Desktop.View.Prototype;

/// <summary>
/// Host UserControl for the unified Devices pane. Owns the
/// <see cref="DevicesPaneViewModel"/> lifecycle — recreates the VM each time
/// the pane is attached (TabControl switches detach and re-attach it) so a
/// returning tab picks up devices connected while it was detached, and
/// disposes the VM on detach to drop the singleton subscription.
/// </summary>
public partial class DevicesPanePrototype : UserControl
{
    /// <summary>Creates the pane; the VM lifecycle follows visual-tree attachment.</summary>
    public DevicesPanePrototype()
    {
        InitializeComponent();
        FirmwareRunPanel.PropertyChanged += OnFirmwareRunPanelPropertyChanged;
        SettingsDrawer.PropertyChanged += OnSettingsDrawerPropertyChanged;
    }

    /// <summary>
    /// The drawer begins at its top each time, also for another device. It is at the close and not at the open, where a
    /// notification can ask for a section.
    /// </summary>
    private void OnSettingsDrawerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && e.NewValue is false) { SettingsDrawerScroll.ScrollToHome(); }
    }

    /// <summary>
    /// Scrolls the firmware status line and CANCEL UPDATE into view when an update starts
    /// (issue #570). They are the items below the UPDATE button and are visible only during an
    /// update, so they appear below the visible area of a drawer that is scrolled to show that
    /// button at its bottom edge — and the cancel button is the only safe control to stop an update.
    /// </summary>
    /// <remarks>
    /// Posted, so it runs after the binding update that made the panel visible, and it runs a
    /// layout pass first: until one runs, the panel and the scroll extent can still have their old
    /// sizes, and a scroll computed from them is wrong. Nothing guarantees that the render timer's
    /// layout pass comes before a posted job.
    /// <para>
    /// The rectangle includes <see cref="FirmwareRunBottomClearance"/> below the panel, so the
    /// button does not sit on the bottom edge of the drawer. A panel that is already fully visible
    /// with that clearance does not move the drawer. Only the hidden-to-visible change acts, so the
    /// scroll position is the user's again for the rest of the update.
    /// </para>
    /// </remarks>
    private void OnFirmwareRunPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || e.NewValue is not true)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (!FirmwareRunPanel.IsEffectivelyVisible)
                {
                    return;
                }

                FirmwareRunPanel.UpdateLayout();
                FirmwareRunPanel.BringIntoView(
                    new Rect(FirmwareRunPanel.Bounds.Size).Inflate(new Thickness(0, 0, 0, FirmwareRunBottomClearance)));
            },
            DispatcherPriority.Loaded);
    }

    private void OnFirmwareReleaseNotesClick(object? sender, RoutedEventArgs e) =>
        NotificationsFlyout.Hyperlink_RequestNavigate(sender, e);

    /// <summary>
    /// Puts the drawer device's info on the clipboard for a bug report or a support ticket, then
    /// shows "Copied". The clipboard belongs to the window, so the copy is done here and not in the
    /// view model.
    /// </summary>
    private async void OnCopyDeviceInfoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DevicesPaneViewModel { SelectedDeviceInfoText: { } text } pane
            || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        // Taken before the write: the drawer can move to another device while it runs.
        var copied = pane.SelectedDevice;
        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Failed to copy device info to the clipboard.");
            return;
        }

        await pane.ShowDeviceInfoCopiedAsync(copied);
    }

    /// <summary>Space kept below CANCEL UPDATE when it is scrolled into view, in pixels.</summary>
    private const double FirmwareRunBottomClearance = 16;

    /// <summary>
    /// Sends the logging mode of a LOGGING MODE button that became checked to
    /// <see cref="DevicesPaneViewModel.SetLoggingModeCommand"/> (issue #578), then sets both buttons
    /// from the mode the app is in after the command. The mode is the button's <c>Tag</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>IsCheckedChanged</c> fires on both buttons of the group: on the one the user checked and
    /// on the one that became unchecked. Only the checked one is sent, because the last call wins
    /// and the unchecked button's mode is the one the user moved away from. The OneWay
    /// <c>IsChecked</c> bindings also raise the event when the mode changes from code; the
    /// <c>SelectedLoggingMode</c> setter ignores the mode it already has, so that echo does nothing.
    /// The DataContext is the host's <c>DaqifiViewModel</c> until attach replaces it, so the type
    /// is checked rather than assumed.
    /// </para>
    /// <para>
    /// The setter can refuse the change: a WiFi device cannot log to an SD card, so a mixed fleet
    /// stays in Stream to App. The clicked button has already checked itself by then, and the
    /// bindings cannot put it back: <c>IsLogToDeviceMode</c> did not change, and a notification
    /// for an unchanged value lands in the middle of the group's own update. The drawer then showed
    /// LOG TO DEVICE over a fleet in Stream to App, and a second click on LOG TO DEVICE did nothing,
    /// because the button was already checked. So the buttons are set from the app's mode in a job
    /// posted after the click, when the group has finished. A mode that was accepted makes this a
    /// no-op.
    /// </para>
    /// </remarks>
    private void OnLoggingModeIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string mode }
            || DataContext is not DevicesPaneViewModel pane)
        {
            return;
        }

        if (pane.SetLoggingModeCommand.CanExecute(mode))
        {
            pane.SetLoggingModeCommand.Execute(mode);
        }

        Dispatcher.UIThread.Post(() => ShowLoggingMode(pane));
    }

    /// <summary>Checks the LOGGING MODE button for the mode the app is in. SetCurrentValue, so the
    /// OneWay bindings stay in place for the next change from code.</summary>
    private void ShowLoggingMode(DevicesPaneViewModel pane)
    {
        if (!ReferenceEquals(DataContext, pane) || pane.Shell is not { } shell)
        {
            return;
        }

        var logToDevice = shell.IsLogToDeviceMode;
        LoggingModeStreamToAppButton.SetCurrentValue(ToggleButton.IsCheckedProperty, !logToDevice);
        LoggingModeLogToDeviceButton.SetCurrentValue(ToggleButton.IsCheckedProperty, logToDevice);
    }

    // Upstream swaps the VM in on Loaded. Avalonia raises Loaded at DispatcherPriority.Loaded,
    // BELOW Render, so the pane was laid out and presented for a frame with the host's
    // DaqifiViewModel (first visit) or null (every later one) — every IsSettingsOpen /
    // HasConnectedDevice gate at its default true, drawer drawn open (#397). Attach runs
    // synchronously, before any layout of the pane, so no frame ever sees the wrong DataContext.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not DevicesPaneViewModel)
        {
            // WPF Window.GetWindow(this) → TopLevel.GetTopLevel(this).
            var shell = (TopLevel.GetTopLevel(this) as Window)?.DataContext as DaqifiViewModel;
            DataContext = new DevicesPaneViewModel(shell);
        }
        FollowDeviceSectionRequests();
        base.OnAttachedToVisualTree(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is DevicesPaneViewModel pane)
        {
            WritePendingRate();
            pane.PropertyChanged -= OnPanePropertyChanged;
            pane.DeviceSectionShown -= OnDeviceSectionShown;
        }
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
            DataContext = null;
        }
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // CloseSettings clears the drawer's device just after this notification.
        if (e.PropertyName == nameof(DevicesPaneViewModel.IsSettingsOpen)
            && sender is DevicesPaneViewModel { IsSettingsOpen: false })
        {
            WritePendingRate();
        }
    }

    /// <summary>
    /// Writes the rate that the FREQUENCY box or slider has not written yet. Both wait 500 ms after
    /// the last change, and a drawer that closed or a tab that changed in that time dropped the rate
    /// with no message. Not for a device that is gone: the shell could then be on another one.
    /// </summary>
    private void WritePendingRate()
    {
        if (DataContext is not DevicesPaneViewModel { SelectedDevice.IsConnected: true }) return;
        BindingOperations.GetBindingExpressionBase(FrequencyBox, TextBox.TextProperty)?.UpdateSource();
        BindingOperations.GetBindingExpressionBase(FrequencySlider, RangeBase.ValueProperty)?.UpdateSource();
    }

    /// <summary>
    /// Subscribes to the view model's drawer-section requests (issues #569 and #644), and serves the
    /// one it took while it was being built, before this subscription existed.
    /// </summary>
    private void FollowDeviceSectionRequests()
    {
        if (DataContext is not DevicesPaneViewModel pane) return;
        pane.PropertyChanged += OnPanePropertyChanged;
        pane.DeviceSectionShown += OnDeviceSectionShown;
        if (pane.TakeSectionScrollRequest() is { } section) ScrollToSection(section);
    }

    private void OnDeviceSectionShown(object? sender, EventArgs e)
    {
        if ((sender as DevicesPaneViewModel)?.TakeSectionScrollRequest() is { } section) ScrollToSection(section);
    }

    /// <summary>
    /// Scrolls the drawer so <paramref name="drawerSection"/> starts at the top of its view: FIRMWARE
    /// (issue #569) or NETWORK (issue #644). The drawer has only now become visible, so this waits for
    /// the layout pass that measures it.
    /// </summary>
    private void ScrollToSection(DeviceDrawerSection drawerSection)
    {
        var name = drawerSection == DeviceDrawerSection.Network ? "NetworkSection" : "FirmwareSection";
        Dispatcher.UIThread.Post(() =>
        {
            var section = this.FindControl<TextBlock>(name);
            if (section == null) return;
            // A rectangle one viewport tall from the label down, so the label lands at the top of
            // the view and not at its bottom edge with the controls under it out of sight.
            var viewer = global::Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ScrollViewer>(section);
            var viewportHeight = viewer?.Viewport.Height ?? 0;
            section.BringIntoView(new Rect(0, 0, section.Bounds.Width, Math.Max(section.Bounds.Height, viewportHeight)));
        }, DispatcherPriority.Loaded);
    }
}
