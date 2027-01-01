using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.SignalLab.Views;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the boxes of an alarm are above the on-screen keyboard ----
    //
    // The alarms are in a popup, which is not a part of the content area that the shell lifts for the keyboard. On a
    // Galaxy A16 the keyboard covered LEVEL and HYSTERESIS. The rig has no keyboard, so this check gives the shell the
    // area that one covers, in the size of that phone, and looks where the boxes are on the screen. It saves no picture.
    private static void CheckAlarmBoxesAboveKeyboard(MobileMainView mobile, Window host)
    {
        const string name = "alarm-boxes-above-keyboard";
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var (width, height) = (host.Width, host.Height);
        var pill = mobile.FindControl<MobileShellView>("StreamView")?.FindControl<Button>("AlarmsPill");
        var setKeyboard = typeof(MobileMainView).GetMethod("ApplyKeyboardInset", hidden);
        if (pill?.Flyout is not Flyout { Content: Control content } flyout || setKeyboard is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no alarms button, or no ApplyKeyboardInset");
            return;
        }

        // The rig has no device, and without one the button does not show.
        var wasVisible = pill.IsVisible;
        pill.SetCurrentValue(Visual.IsVisibleProperty, true);
        try
        {
            foreach (var (w, h, keyboardHeight) in new[] { (384.0, 832.0, 310.4), (360.0, 640.0, 290.0), (832.0, 384.0, 208.4) })
            {
                (host.Width, host.Height) = (w, h);
                Pump();
                flyout.ShowAt(pill);
                Pump();
                var alarms = (Daqifi.SignalLab.AlarmsViewModel)content.GetVisualDescendants().OfType<AlarmsPhoneView>().Single().DataContext!;
                alarms.AddNewCommand.Execute(null);
                Pump();
                var root = TopLevel.GetTopLevel(content)!;
                var keyboard = new Rect(0, h - keyboardHeight, w, keyboardHeight);
                var problems = new List<string>();
                Rect Place(Visual v) => new Rect(v.Bounds.Size).TransformToAABB(v.TransformToVisual(root)!.Value);
                var boxes = content.GetVisualDescendants().OfType<TextBox>().Where(b => b.IsEffectivelyVisible).ToList();
                var before = boxes.ConvertAll(Place);
                boxes[0].Focus();
                Pump();
                setKeyboard.Invoke(mobile, [keyboard]);
                Pump();
                bool IsOpenForPages() => Daqifi.Avalonia.Views.Mobile.KeyboardState.GetIsOpen(mobile.FindControl<MobileShellView>("StreamView")!);
                if (!IsOpenForPages()) { problems.Add("the pages do not know that the keyboard is open"); }
                foreach (var box in boxes)
                {
                    box.Focus();
                    Pump();
                    var place = Place(box);
                    if (place.Bottom > keyboard.Top || place.Top < 0)
                    {
                        problems.Add($"'{AutomationProperties.GetName(box)}' is at {place}, and the keyboard starts at {keyboard.Top}");
                    }
                }

                setKeyboard.Invoke(mobile, [default(Rect)]);
                Pump();
                if (IsOpenForPages()) { problems.Add("the pages do not know that the keyboard closed"); }
                if (content.FindAncestorOfType<OverlayPopupHost>() is { RenderTransform: not null })
                {
                    problems.Add("the popup is not back in its place after the keyboard closed");
                }

                alarms.CloseEditorCommand.Execute(null);
                // On the Galaxy A16, Back left the app and the panel stayed open.
                host.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(TopLevel.BackRequestedEvent));
                if (flyout.IsOpen) { problems.Add("Back does not close the panel"); }
                flyout.Hide();
                Pump();
                if (boxes.Count != 2) { problems.Add($"{boxes.Count} boxes and not 2"); }
                if (problems.Count > 0) { _failed = true; }
                var at = string.Create(CultureInfo.InvariantCulture, $"{name} {w}x{h}");
                Console.WriteLine(problems.Count == 0
                    ? $"[OK]   {at}: both boxes are above the keyboard (they were at {before[0].Top:0} to {before[0].Bottom:0} before)"
                    : $"[FAIL] {at}: {string.Join("; ", problems)}");
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            flyout.Hide();
            pill.SetCurrentValue(Visual.IsVisibleProperty, wasVisible);
            (host.Width, host.Height) = (width, height);
            Pump();
        }
    }
}
