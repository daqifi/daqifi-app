using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Daqifi.Desktop.View;

/// <summary>
/// Makes a busy cover a real lock (#1404). Set <c>view:BusyCover.IsCover="True"</c> on the cover. While
/// it shows, all that its parent panel draws below it is disabled: no click, no key, no Tab stop and no
/// screen reader gets there. A cover that only draws over its pane lets Tab and Enter through.
/// </summary>
/// <remarks>
/// If the focus was below the cover, it goes to the cover's <c>IsCancel</c> button, and back again
/// afterwards. A cover without that button takes no focus, and Tab goes to its first control. The
/// button that started the work can stay off for some time after the cover, until its command ends, so
/// the focus waits for it, unless the user puts the focus on a different control first.
/// </remarks>
public static class BusyCover
{
    public static readonly AttachedProperty<bool> IsCoverProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsCover", typeof(BusyCover));

    public static bool GetIsCover(Control cover) => cover.GetValue(IsCoverProperty);

    public static void SetIsCover(Control cover, bool value) => cover.SetValue(IsCoverProperty, value);

    static BusyCover() => IsCoverProperty.Changed.AddClassHandler<Control>((cover, e) =>
    {
        if (e.NewValue is true) { _ = new Lock(cover); }
    });

    private sealed class Lock
    {
        private readonly Control _cover;
        private readonly List<IDisposable> _disabled = [];
        private TopLevel? _window;
        private Control? _return;
        private NavigationMethod _returnMethod;

        /// <summary>The key that is down now, and the one that was down when the cover came.</summary>
        private Key? _down, _held;

        public Lock(Control cover)
        {
            _cover = cover;
            cover.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty) { Update(); }
            };
            cover.AttachedToVisualTree += (_, _) =>
            {
                _window = TopLevel.GetTopLevel(cover);
                _window?.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                _window?.AddHandler(InputElement.KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
                if (_window is WindowBase window) { window.Deactivated += OnDeactivated; }
                Update();
            };
            cover.DetachedFromVisualTree += (_, _) =>
            {
                _window?.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
                _window?.RemoveHandler(InputElement.KeyUpEvent, OnKeyUp);
                if (_window is WindowBase window) { window.Deactivated -= OnDeactivated; }
                _window = null;
                _down = _held = null;
                ForgetReturn();
            };
        }

        private Control? Focused => _window?.FocusManager?.GetFocusedElement() as Control;

        private void Update()
        {
            if (_window is null || _cover.IsVisible == _disabled.Count > 0) { return; }

            if (_cover.IsVisible) { Close(); }
            else { Open(); }
        }

        private void Close()
        {
            if (_cover.Parent is not Panel panel) { return; }

            var index = panel.Children.IndexOf(_cover);
            var below = panel.Children
                .Where((c, i) => c != _cover && (c.ZIndex < _cover.ZIndex || (c.ZIndex == _cover.ZIndex && i < index)))
                .ToList();

            var focused = Focused;
            if (focused is not null && below.Any(c => c == focused || c.IsVisualAncestorOf(focused)))
            {
                ForgetReturn();
                _return = focused;
                _returnMethod = FocusReturn.MethodFor(focused);
                _held = _down;
            }

            // Above a local value and a binding of IsEnabled, which come back when this is disposed.
            _disabled.AddRange(below.Select(c => c.SetValue(InputElement.IsEnabledProperty, false, BindingPriority.Animation)!));

            // Later: Cancel can appear just after the cover.
            if (_return is not null) { Dispatcher.UIThread.Post(FocusCancel, DispatcherPriority.Input); }
        }

        private void FocusCancel()
        {
            if (_disabled.Count == 0 || IsElsewhere(Focused)) { return; }

            _cover.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b is { IsCancel: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true })?
                .Focus(_returnMethod);
        }

        private void Open()
        {
            foreach (var disabled in _disabled) { disabled.Dispose(); }
            _disabled.Clear();
            _held = null;
            if (_return is null) { return; }

            _return.PropertyChanged += OnReturnChanged;
            Dispatcher.UIThread.Post(ReturnFocus, DispatcherPriority.Input);
        }

        private void OnReturnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == InputElement.IsEffectivelyEnabledProperty) { ReturnFocus(); }
        }

        private void ReturnFocus()
        {
            if (_disabled.Count > 0 || _return is null) { return; }
            if (IsElsewhere(Focused) || _return.Focus(_returnMethod)) { ForgetReturn(); }
        }

        private void ForgetReturn()
        {
            if (_return is not null) { _return.PropertyChanged -= OnReturnChanged; }
            _return = null;
        }

        /// <summary>The user, or a dialog, put the focus on a control that is not the cover's.</summary>
        private bool IsElsewhere(Control? focused) =>
            focused is { IsEffectivelyVisible: true } && focused != _window && !_cover.IsVisualAncestorOf(focused);

        // Enter pushes a button when it goes down, and repeats while it is down. The Enter that started
        // the work must not push the Cancel that takes the focus.
        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == _held) { e.Handled = true; }
            _down = e.Key;
        }

        // Only its own release ends the block: Shift can go down and up while Enter is down.
        private void OnKeyUp(object? sender, KeyEventArgs e)
        {
            if (e.Key == _held) { _held = null; }
            if (e.Key == _down) { _down = null; }
        }

        // The save dialog that Enter opened gets the release of that Enter.
        private void OnDeactivated(object? sender, EventArgs e) => _down = _held = null;
    }
}
