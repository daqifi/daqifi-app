using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.View.Prototype;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Both heads: the reason a scale expression is refused is on screen while the user types (#1276) ----
    //
    // Focus scrolls the SCALING box into view, but not the text under it. At the 720 x 480 minimum
    // window and on a phone in landscape the reason was then below the edge. This check focuses the
    // box in each pane, types a refused expression, and requires the whole reason inside the window.
    // It uses its own windows and view-models and saves no screen, so the captures are unchanged.
    private static void CheckScaleErrorInView()
    {
        CheckScaleErrorInView(new ChannelsPanePrototype(), 720, 480, 1.0);
        foreach (var scale in new[] { 1.0, FontScale.Max })
        {
            CheckScaleErrorInView(new ChannelsMobileView(), 320, 640, scale);
            CheckScaleErrorInView(new ChannelsMobileView(), 820, 360, scale);
        }
    }

    private static void CheckScaleErrorInView(UserControl view, int width, int height, double scale)
    {
        var name = $"scale-error-in-view {view.GetType().Name} {width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";
        var vm = new ChannelsPaneViewModel();
        view.DataContext = vm;
        var host = new Window
        {
            SizeToContent = SizeToContent.Manual,
            WindowDecorations = WindowDecorations.None,
            Content = view,
        };
        try
        {
            FontScale.Apply(host.Resources, scale);
            Resize(host, width, height);
            Pose(vm);
            vm.OpenSettingsCommand.Execute(vm.AnalogInputs[0]);
            var channel = vm.SelectedChannel!;
            channel.IsScalingActive = true;
            Pump();

            var box = view.FindControl<TextBox>("ScaleExpressionBox")!;
            var error = view.FindControl<TextBlock>("ScaleExpressionErrorText")!;
            // Each reason is longer than the last, and the first one follows a box with no error.
            foreach (var text in new[] { "foo(x)", "x^2^3", new string('z', 90) })
            {
                box.Focus();
                box.Text = text;
                // The desktop box waits 300 ms before it updates the channel. One sleep past that, not
                // short pumps in a loop: a pump before the time is up stops the headless timer.
                if (view is ChannelsPanePrototype) { Thread.Sleep(400); }
                Pump();

                var problem = !box.IsFocused ? "the box has no focus"
                    : channel.ScaleExpression != text ? "the text did not reach the channel"
                    : !error.IsEffectivelyVisible ? "no reason is shown"
                    : error.TextLayout.Height > error.Bounds.Height + 0.5 ? "the reason is cut"
                    : OutsideWindow(error, host);
                if (problem is not null) { _failed = true; }
                Console.WriteLine(problem is null
                    ? $"[OK]   {name}: the reason '{Shorten(error.Text)}' is on screen"
                    : $"[FAIL] {name} '{Shorten(text)}': {problem}");
            }

            // A recording holds the scaling, so the switch and the box are locked, with the reason.
            var toggle = view.FindControl<Control>("ScalingToggle")!;
            var reason = view.FindControl<TextBlock>("ScalingLockedText")!;
            // A valid text first: a refused one adds a notice to the bell, which the captures show.
            channel.ScaleExpression = "x * 2";
            channel.HoldScaling();
            Pump();
            var locked = !toggle.IsEffectivelyEnabled && !box.IsEffectivelyEnabled && reason.IsEffectivelyVisible;
            channel.ReleaseScaling();
            Pump();
            var free = toggle.IsEffectivelyEnabled && box.IsEffectivelyEnabled && !reason.IsEffectivelyVisible;
            if (!locked || !free) { _failed = true; }
            Console.WriteLine($"{(locked && free ? "[OK]  " : "[FAIL]")} {name}: a recording locks the scaling ({locked}), and its end unlocks it ({free})");
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            host.Close();
            view.DataContext = null;
            vm.Dispose();
            Pump();
        }

        static string Shorten(string? text) => text is { Length: > 40 } ? text[..40] + "..." : text ?? "";
    }
}
