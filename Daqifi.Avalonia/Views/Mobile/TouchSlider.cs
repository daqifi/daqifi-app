using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// A <see cref="Slider"/> in a phone scroll that a vertical swipe does not change (issue #915):
/// <c>mobile:TouchSlider.ScrollSafe="True"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Avalonia's slider moves its value to the finger when the finger touches the track, and follows
/// the finger until the scroll takes the gesture some pixels later. So a swipe that started on the
/// Profiles drawer's FREQ slider scrolled the drawer and also moved the profile from 10 to 50 Hz,
/// and closing the drawer saved that.
/// </para>
/// <para>
/// For a touch or a pen, this stops the slider's own press handling and waits for the first
/// movement (<see cref="TouchSliderGesture"/>). A vertical movement goes to the scroll and the value
/// does not change. A horizontal movement takes the pointer from the scroll and moves the value with
/// the finger. A tap that does not move sets the value at the tap on release. A mouse is not changed.
/// </para>
/// </remarks>
// Downstream-only: upstream has no phone shell.
public static class TouchSlider
{
    public static readonly AttachedProperty<bool> ScrollSafeProperty =
        AvaloniaProperty.RegisterAttached<Slider, bool>("ScrollSafe", typeof(TouchSlider));

    static TouchSlider() =>
        ScrollSafeProperty.Changed.AddClassHandler<Slider>((slider, e) =>
        {
            if (e.NewValue is true) { _ = new Handler(slider); }
        });

    public static bool GetScrollSafe(Slider slider) => slider.GetValue(ScrollSafeProperty);

    public static void SetScrollSafe(Slider slider, bool value) => slider.SetValue(ScrollSafeProperty, value);

    /// <summary>
    /// The slider value at a point on its track, snapped to a tick when the slider snaps, as the
    /// slider's own press does.
    /// </summary>
    internal static double ValueAt(double rawValue, double minimum, double tickFrequency, bool snapToTick) =>
        snapToTick && tickFrequency > 0
            ? minimum + Math.Round((rawValue - minimum) / tickFrequency) * tickFrequency
            : rawValue;

    private sealed class Handler
    {
        private readonly Slider _slider;
        private TouchSliderGesture? _gesture;

        public Handler(Slider slider)
        {
            _slider = slider;
            // Tunnel on the slider runs before the handlers its template parts add (the track
            // buttons' tunnel press, the thumb's press), so handling the press here stops them.
            slider.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
            slider.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
            slider.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
            slider.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
        }

        private void OnPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Pointer.Type is not (PointerType.Touch or PointerType.Pen)
                || !e.GetCurrentPoint(_slider).Properties.IsLeftButtonPressed)
            {
                return;
            }

            // The scroll's own start distance, so the two decide on the same movement.
            var lockDistance = (Application.Current?.PlatformSettings?.GetTapSize(PointerType.Touch).Height ?? 10) / 2;
            _gesture = new TouchSliderGesture(e.Pointer, e.GetPosition(_slider), lockDistance);
            // Handled stops the slider's press. The scroll's gesture recognizer still sees it.
            e.Handled = true;
        }

        private void OnMoved(object? sender, PointerEventArgs e)
        {
            if (_gesture is null || _gesture.Pointer != e.Pointer) { return; }

            var wasAdjusting = _gesture.Intent == TouchSliderIntent.Adjust;
            if (!_gesture.Move(e.GetPosition(_slider))) { return; }

            if (!wasAdjusting)
            {
                // The drag is the slider's now: keep the pointer, and stop the scroll seeing it.
                e.Pointer.Capture(_slider);
                e.PreventGestureRecognition();
            }

            MoveTo(e);
        }

        private void OnReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (_gesture is null || _gesture.Pointer != e.Pointer) { return; }

            if (_gesture.Release()) { MoveTo(e); }
            _gesture = null;
            e.Handled = true;
        }

        private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            // Taking the pointer for a drag also raises this, from the part that had it.
            if (_gesture is null || _gesture.Pointer != e.Pointer || e.Pointer.Captured == _slider) { return; }

            _gesture = null;
        }

        private void MoveTo(PointerEventArgs e)
        {
            if (_slider.GetVisualDescendants().OfType<Track>().FirstOrDefault() is not { } track) { return; }

            var value = ValueAt(track.ValueFromPoint(e.GetPosition(track)),
                _slider.Minimum, _slider.TickFrequency, _slider.IsSnapToTickEnabled);
            _slider.SetCurrentValue(RangeBase.ValueProperty, value);
        }
    }
}

/// <summary>What a touch that started on a <see cref="TouchSlider"/> is for.</summary>
internal enum TouchSliderIntent
{
    /// <summary>The finger has not moved far enough to tell.</summary>
    Undecided,

    /// <summary>It moved vertically first: a scroll. The value must not change.</summary>
    Scroll,

    /// <summary>It moved horizontally first: the user drags the slider.</summary>
    Adjust,
}

/// <summary>
/// One touch on a <see cref="TouchSlider"/>: decides, from the first movement past
/// <see cref="LockDistance"/>, whether the touch scrolls or adjusts, and keeps that decision until
/// the finger lifts (issue #915).
/// </summary>
internal sealed class TouchSliderGesture
{
    private readonly Point _start;

    public TouchSliderGesture(IPointer? pointer, Point start, double lockDistance)
    {
        Pointer = pointer;
        _start = start;
        LockDistance = lockDistance;
    }

    public IPointer? Pointer { get; }

    public double LockDistance { get; }

    public TouchSliderIntent Intent { get; private set; }

    /// <summary>
    /// Records a movement to <paramref name="position"/>. Returns <see langword="true"/> when the
    /// slider value must follow it: only once the touch is an <see cref="TouchSliderIntent.Adjust"/>.
    /// Vertical wins a tie, so a diagonal swipe scrolls and leaves the value as it was.
    /// </summary>
    public bool Move(Point position)
    {
        if (Intent == TouchSliderIntent.Undecided)
        {
            var dx = Math.Abs(position.X - _start.X);
            var dy = Math.Abs(position.Y - _start.Y);
            if (dy > LockDistance && dy >= dx) { Intent = TouchSliderIntent.Scroll; }
            else if (dx > LockDistance) { Intent = TouchSliderIntent.Adjust; }
        }

        return Intent == TouchSliderIntent.Adjust;
    }

    /// <summary>
    /// The finger lifts. Returns <see langword="true"/> when the slider value must go to the lift
    /// point: a tap that never moved past <see cref="LockDistance"/>. A drag has already set the
    /// value, and a scroll must not.
    /// </summary>
    public bool Release() => Intent == TouchSliderIntent.Undecided;
}
