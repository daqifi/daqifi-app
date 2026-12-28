using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.ViewModels;
using System.ComponentModel;

namespace Daqifi.Desktop.View.Prototype;

public partial class ChannelsPanePrototype : UserControl
{
    public ChannelsPanePrototype()
    {
        InitializeComponent();
        ErrorReveal.Attach(ScaleExpressionBox, ScaleExpressionErrorText);
    }

    // On attach, not on Loaded as upstream does: Loaded runs below Render, so the pane was
    // presented for a frame with the host's DaqifiViewModel or null and its IsSettingsOpen
    // drawer gate at its default true (#397). Tab switches detach and re-attach the pane, so
    // this still recreates the VM — and its Rebuild — on every return to the tab. The window's
    // DaqifiViewModel is the host that restarts a live preview for a channel change (#859). It is
    // read from the window, because after a detach this view's own DataContext is null.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is not ChannelsPaneViewModel)
        {
            var host = DataContext as IChannelSelectionHost
                ?? TopLevel.GetTopLevel(this)?.DataContext as IChannelSelectionHost;
            DataContext = new ChannelsPaneViewModel(host);
        }
        if (DataContext is ChannelsPaneViewModel pane) { pane.PropertyChanged += OnPanePropertyChanged; }
        base.OnAttachedToVisualTree(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is ChannelsPaneViewModel pane)
        {
            WritePendingDutyCycle();
            pane.PropertyChanged -= OnPanePropertyChanged;
        }
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
            DataContext = null;
        }
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // CloseSettings clears the drawer's channel just after this notification.
        if (e.PropertyName == nameof(ChannelsPaneViewModel.IsSettingsOpen)
            && sender is ChannelsPaneViewModel { IsSettingsOpen: false })
        {
            WritePendingDutyCycle();
        }
    }

    /// <summary>
    /// Writes the duty cycle that the slider has not written yet. It waits 500 ms after the last
    /// change, and a drawer that closed or a tab that changed in that time dropped it with no message.
    /// </summary>
    private void WritePendingDutyCycle()
    {
        if (DataContext is not ChannelsPaneViewModel { SelectedDevice.IsConnected: true }) return;
        BindingOperations.GetBindingExpressionBase(PwmDutyCycleSlider, RangeBase.ValueProperty)?.UpdateSource();
    }
}

/// <summary>
/// The control under a channel tile. It gives the tile keyboard focus, Space and Enter, and a
/// toggle-button automation peer, so a keyboard or screen-reader user can switch a channel.
/// </summary>
/// <remarks>
/// The checked state is bound to the channel's <c>IsActive</c> and nothing else sets it. A click
/// runs <c>ToggleChannelCommand</c> but does not flip the state itself. Core 2.0 can apply the
/// switch after the click returns, and it can refuse it, so a state that flipped on the click
/// would tell a screen reader "active" for a channel that is not.
/// </remarks>
public sealed class ChannelTileToggle : ToggleButton
{
    protected override void Toggle()
    {
    }
}
