// Projected by portomatic from Daqifi.Desktop.View.Prototype.ChannelsPanePrototype over shared VM Daqifi.Desktop.ViewModels.ChannelsPaneViewModel.
//
// SKELETON code-behind for a projected mobile view. The binding contract
// it reproduces is fixed by the projection spec; layout is authored by the
// apply loop from the mobile dialect brief.
using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class ChannelsMobileView : UserControl
{
    private ChannelsPaneViewModel? _vm;
    private IInputPane? _inputPane;

    public ChannelsMobileView()
    {
        InitializeComponent();
        ErrorReveal.Attach(ScaleExpressionBox, ScaleExpressionErrorText);
        // Flow the channel tiles into a responsive grid: 1 column (full-width rows)
        // in portrait, more in landscape (like the desktop tile grid). The tiles
        // STRETCH to the column width (UniformGrid), so the tile's internal Grid
        // always gets the full column and never clips — unlike a fixed tile width.
        SizeChanged += (_, _) => UpdateTileColumns();
        DataContextChanged += (_, _) => HookViewModel();
        HookViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _inputPane = TopLevel.GetTopLevel(this)?.InputPane;
        if (_inputPane is not null) { _inputPane.StateChanged += OnInputPaneStateChanged; }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_inputPane is not null) { _inputPane.StateChanged -= OnInputPaneStateChanged; }
        _inputPane = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// The Done key in the PWM frequency box. The box writes its number when it loses the focus, and
    /// Done alone closes the keyboard but leaves the focus in the box.
    /// </summary>
    private void OnPwmFrequencyKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) { return; }
        e.Handled = true;
        TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
    }

    private void OnPwmFrequencyLostFocus(object? sender, RoutedEventArgs e) => EndPwmFrequencyEdit();

    /// <summary>
    /// Writes the frequency that the user typed. A text that is not a number of whole hertz, for
    /// example "50,000", goes back to the frequency that still applies. Without this, the box kept the
    /// text and showed the words of an exception.
    /// </summary>
    private void EndPwmFrequencyEdit()
    {
        if (BindingOperations.GetBindingExpressionBase(PwmFrequencyBox, TextBox.TextProperty) is not { } binding) { return; }
        binding.UpdateSource();
        if (DataValidationErrors.GetHasErrors(PwmFrequencyBox)) { binding.UpdateTarget(); }
    }

    /// <summary>
    /// The Back key of Android closes the keyboard and leaves the focus in the box, so the frequency
    /// that the user typed is written here.
    /// </summary>
    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (e.NewState == InputPaneState.Closed && PwmFrequencyBox.IsFocused)
        {
            EndPwmFrequencyEdit();
        }
    }

    private void HookViewModel()
    {
        if (_vm is not null) { _vm.PropertyChanged -= OnViewModelChanged; }
        _vm = DataContext as ChannelsPaneViewModel;
        if (_vm is not null) { _vm.PropertyChanged += OnViewModelChanged; }
    }

    /// <summary>
    /// Each open of the channel settings page starts at the top, with Back and the channel name
    /// on screen (#1022). The page keeps its scroll position while it is closed, so without this
    /// a second channel opened at the place where the user left the first one.
    /// </summary>
    /// <remarks>
    /// The focus goes to Back on open, because the list that had it is hidden, and back to the
    /// channel's gear on close, so a keyboard user continues from the same tile. Posted: the
    /// IsVisible bindings that show the page and the list update on the same notification.
    /// </remarks>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChannelsPaneViewModel.IsSettingsOpen) || _vm is null) { return; }
        if (_vm.IsSettingsOpen)
        {
            SettingsPage.Offset = default;
            Dispatcher.UIThread.Post(() => BackToChannelsButton.Focus());
        }
        else
        {
            // Read now: CloseSettings clears SelectedChannel just after this notification.
            var channel = _vm.SelectedChannel;
            Dispatcher.UIThread.Post(() => SettingsButtonOf(channel)?.Focus());
        }
    }

    private Button? SettingsButtonOf(IChannel? channel) => channel is null
        ? null
        : ChannelListScroller.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            AutomationProperties.GetAutomationId(b) == "ChannelSettingsButton"
            && b.DataContext is ChannelTileViewModel tile
            && ReferenceEquals(tile.Channel, channel));

    private void UpdateTileColumns()
    {
        var b = Bounds;
        if (b.Width <= 0 || b.Height <= 0) { return; }
        // Portrait → 1 (readable full-width rows). Landscape → fit ~440px columns
        // (2–4 depending on width) so the section uses the horizontal space.
        var columns = b.Width <= b.Height ? 1 : Math.Max(2, (int)(b.Width / 440));
        foreach (var grid in this.GetVisualDescendants().OfType<UniformGrid>())
        {
            if (grid.Tag as string == "tileGrid")
            {
                grid.Columns = columns;
            }
        }
    }
}
