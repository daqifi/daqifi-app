using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: low storage and a channel that is not scaled are both on the screen ----
    //
    // During a stream the notice has two lines in portrait and one in landscape. The text of the low
    // storage took them all, so nothing on the screen said that a channel records raw values (review of
    // PR #1658). Whether both fit is a question of text measurement, so a unit test cannot see it.
    //
    // This check takes the notice from the view model, for one channel and for all 16, and reads the
    // lines that are drawn. Then it taps the notice, which must show the full text with all channels. It
    // saves no screen, and it puts the view model, the text size and the window back.
    private static void CheckRecordingNoticeFits(MobileMainView mobile, Window host)
    {
        const string name = "recording-notice-fits";
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var channels = typeof(MobileShellViewModel).GetField("_rawChannels", hidden);
        var lowStorage = typeof(MobileShellViewModel).GetField("_lowStorage", hidden);
        var compose = typeof(MobileShellViewModel).GetMethod("ComposeNotice", hidden);
        if (shell?.DataContext is not MobileShellViewModel vm || channels is null || lowStorage is null || compose is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model, _rawChannels, _lowStorage or ComposeNotice");
            return;
        }

        var (savedWidth, savedHeight) = ((int)host.Width, (int)host.Height);
        var saving = typeof(MobileShellViewModel).GetField("_saving", hidden)!;
        var savingFault = typeof(MobileShellViewModel).GetMethod("TakeSavingFault", hidden)!;
        var fault = Activator.CreateInstance(savingFault.GetParameters()[0].ParameterType,
            new DateTime(2027, 1, 1, 23, 15, 0), new IOException("The file is locked."));
        vm.IsConnected = vm.IsStreaming = vm.IsRecording = true;
        try
        {
            foreach (var (width, height) in new[] { (384, 800), (320, 568), (874, 402), (640, 360) })
            foreach (var scale in new[] { FontScale.Min, FontScale.Max })
            foreach (var count in new[] { 1, 16 })
            {
                FontScale.ApplyToApplication(scale);
                Resize(host, width, height);
                var names = string.Join(", ", Enumerable.Range(count == 1 ? 3 : 0, count).Select(i => $"AI{i}"));
                channels.SetValue(vm, names);
                lowStorage.SetValue(vm, 300L);
                vm.RecordingOutcome = (string)compose.Invoke(vm, [true])!;
                Pump();

                var notice = shell.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == vm.RecordingOutcome);
                // The text that is drawn: without the part that the ellipsis replaces.
                var drawn = notice is null ? "" : string.Concat(notice.TextLayout.TextLines
                    .SelectMany(line => line.TextRuns).Select(run => run.Text.ToString()));
                // The pill of landscape has no room for a name at large text. The tap gives it.
                var start = width > height && scale > 1 ? "Not scaled:" : $"Not scaled: {names.Split(',')[0]}";
                var fits = drawn.Contains("300 MB free. ", StringComparison.Ordinal)
                    && drawn.Contains(start, StringComparison.Ordinal);

                var details = vm.RecordingOutcomeDetails;
                var button = notice?.FindAncestorOfType<Button>();
                button?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                var full = host.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == details);
                var opens = button is { IsEffectivelyEnabled: true } && full is not null
                    && details.Contains(names, StringComparison.Ordinal) && details.Contains("stops at 50 MB", StringComparison.Ordinal)
                    && full.TranslatePoint(new(full.Bounds.Width, full.Bounds.Height), host) is { } end
                    && end.X <= width && end.Y <= height;
                full?.FindLogicalPopup()?.Close();
                Pump();

                if (!fits || !opens) { _failed = true; }
                Console.WriteLine($"[{(fits && opens ? "OK" : "FAIL")}]{(fits && opens ? "  " : "")} {name} {width}x{height} " +
                                  $"@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x, {count} channel(s): drawn '{drawn}', " +
                                  $"tap {(opens ? "shows" : "does NOT show")} the full text");

                // A recording that is not saved as well: what is wrong and since when must be drawn, and the tap gives the rest.
                savingFault.Invoke(vm, [fault]);
                vm.RecordingOutcome = (string)compose.Invoke(vm, [true])!;
                Pump();
                var line = shell.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == vm.RecordingOutcome);
                var seen = line is null ? "" : string.Concat(line.TextLayout.TextLines.SelectMany(l => l.TextRuns).Select(run => run.Text.ToString()));
                var tells = seen.StartsWith($"Not saved since {new DateTime(2027, 1, 1, 23, 15, 0):t}", StringComparison.Ordinal);
                if (!tells) { _failed = true; }
                saving.SetValue(vm, null);
                Console.WriteLine($"[{(tells ? "OK" : "FAIL")}]{(tells ? "  " : "")} {name} {width}x{height} "
                                  + $"@{scale.ToString("0.0", CultureInfo.InvariantCulture)}x, not saved: drawn '{seen}'");
            }
        }
        finally
        {
            FontScale.ApplyToApplication(FontScale.Min);
            channels.SetValue(vm, "");
            lowStorage.SetValue(vm, null);
            vm.RecordingOutcome = "";
            vm.IsRecording = vm.IsStreaming = vm.IsConnected = false;
            Resize(host, savedWidth, savedHeight);
        }
    }

    private static Popup? FindLogicalPopup(this Control inside) =>
        inside.GetVisualAncestors().OfType<OverlayPopupHost>().FirstOrDefault()?.Parent as Popup;
}
