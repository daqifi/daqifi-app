using BindingFlags = System.Reflection.BindingFlags;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform;
using OxyPlot;
using OxyPlot.Avalonia;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1174, item 2: the vendored <c>PlotBase</c> (third_party/oxyplot-avalonia,
/// PlotBase.Events.cs) removed a finger only on release. When the system cancels a touch, Avalonia
/// disposes the pointer, which raises only PointerCaptureLost. The finger stayed in the list, and the
/// next one-finger drag counted as a pinch. These tests raise the pointer events on a real
/// <see cref="PlotView"/> and record what the plot sends to its controller.
/// </summary>
/// <remarks>
/// The plot is not in a window, so every pointer position is (0, 0). The tests look at which
/// controller calls occur and how many fingers each delta has, not at positions.
/// </remarks>
public class PlotBaseTouchTests
{
    [Fact]
    public void A_cancelled_touch_ends_the_gesture_and_the_next_finger_starts_a_new_one()
    {
        var (plot, controller) = NewPlot();
        var cancelled = Touch();
        Press(plot, cancelled);

        // Avalonia's TouchDevice on TouchCancel: it disposes the pointer and sends no release.
        cancelled.Dispose();

        Assert.Equal(["started", "completed"], controller.Calls);

        var next = Touch();
        Press(plot, next);
        Move(plot, next);

        Assert.Equal(["started", "completed", "started", "delta"], controller.Calls);
        // One finger: no pinch. With the stale finger the delta had two points at the same place,
        // and its scale was not 1.
        Assert.Equal(new ScreenVector(1, 1), controller.LastDelta!.DeltaScale);
    }

    [Fact]
    public void A_capture_taken_by_another_element_ends_the_gesture()
    {
        var (plot, controller) = NewPlot();
        var finger = Touch();
        Press(plot, finger);

        finger.Capture(new global::Avalonia.Controls.Border());

        Assert.Equal(["started", "completed"], controller.Calls);
    }

    [Fact]
    public void A_released_touch_ends_the_gesture_one_time_and_the_release_is_handled()
    {
        var (plot, controller) = NewPlot();
        var finger = Touch();
        Press(plot, finger);
        Move(plot, finger);

        var release = Release(plot, finger);

        Assert.Equal(["started", "delta", "completed"], controller.Calls);
        Assert.True(release.Handled);
        Assert.Null(finger.Captured);
    }

    [Fact]
    public void A_cancelled_second_finger_leaves_the_first_one_on_the_plot()
    {
        var (plot, controller) = NewPlot();
        var first = Touch();
        var second = Touch();
        Press(plot, first);
        Press(plot, second);

        second.Dispose();
        Move(plot, first);

        Assert.Equal(["started", "delta"], controller.Calls);
        Assert.Equal(new ScreenVector(1, 1), controller.LastDelta!.DeltaScale);
    }

    private static (PlotView Plot, RecordingController Controller) NewPlot()
    {
        var controller = new RecordingController();
        return (new PlotView { Controller = controller }, controller);
    }

    /// <summary>
    /// PlotBase's static cursor defaults need a cursor factory, and these tests run with no Avalonia
    /// platform. Avalonia does not let user code implement ICursorFactory and keeps its service
    /// locator internal, so this registers the previewer's own stub by reflection, one time. A rename
    /// in a new Avalonia makes it throw here, not pass in silence. It swaps in a copy of the registry,
    /// so a test that reads the locator at the same time never sees a half-written dictionary.
    /// </summary>
    static PlotBaseTouchTests()
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var locator = typeof(AvaloniaLocator).GetProperty("Current", Any)!.GetValue(null)!;
        var field = typeof(AvaloniaLocator).GetField("_registry", Any)!;
        var registry = (Dictionary<Type, Func<object>>)field.GetValue(locator)!;
        if (registry.ContainsKey(typeof(ICursorFactory))) { return; }

        var stub = Activator.CreateInstance(
            Type.GetType("Avalonia.DesignerSupport.Remote.CursorFactoryStub, Avalonia.DesignerSupport",
                throwOnError: true)!,
            nonPublic: true)!;
        field.SetValue(locator, new Dictionary<Type, Func<object>>(registry) { [typeof(ICursorFactory)] = () => stub });
    }

    private static Pointer Touch() => new(Pointer.GetNextFreeId(), PointerType.Touch, true);

    private static readonly PointerPointProperties Pressed =
        new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);

    private static void Press(PlotView plot, IPointer pointer) =>
        plot.RaiseEvent(new PointerPressedEventArgs(plot, pointer, plot, default, 0, Pressed, KeyModifiers.None));

    private static void Move(PlotView plot, IPointer pointer) =>
        plot.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, plot, pointer, plot, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

    private static PointerReleasedEventArgs Release(PlotView plot, IPointer pointer)
    {
        var args = new PointerReleasedEventArgs(plot, pointer, plot, default, 0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left);
        plot.RaiseEvent(args);
        return args;
    }

    /// <summary>Records the touch calls; each returns handled, as the touch controller does for a pan.</summary>
    private sealed class RecordingController : PlotController
    {
        public List<string> Calls { get; } = [];
        public OxyTouchEventArgs? LastDelta { get; private set; }

        public override bool HandleTouchStarted(IView view, OxyTouchEventArgs args)
        {
            Calls.Add("started");
            return true;
        }

        public override bool HandleTouchDelta(IView view, OxyTouchEventArgs args)
        {
            Calls.Add("delta");
            LastDelta = args;
            return true;
        }

        public override bool HandleTouchCompleted(IView view, OxyTouchEventArgs args)
        {
            Calls.Add("completed");
            return true;
        }

    }
}
