using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the controls of the device row do not overlap in a small window (#1302) ----
    //
    // In Android split screen and in a pop-up window, the app gets a window that is wider than it
    // is high and only 326 to 384 dp wide. The view used its phone-landscape row there: STOP
    // RECORDING covered Disconnect, and the device name was gone. A unit test cannot see that: it
    // is a question of text measurement.
    //
    // This check poses a connected device on the real app view at the window sizes of a Galaxy A16
    // (384 x 832 dp), down to its smallest pop-up (220 x 220 dp), at text 1.0 and 1.3, idle,
    // streaming, recording and logging to the device. It compares the bounds: no control of the
    // device row covers another one, Disconnect and the stream button have a gap, no text of the two
    // is cut, and the device name shows at least its start. The stream button is whole on the screen
    // with no scroll at all sizes, and Disconnect from 280 dp of height. The plot of 16 channels
    // keeps its traces, and REC is whole in its row, also while the plot is held and LIVE shows.
    // It saves no screen, and it puts the view model, the text size and the window back.
    private static readonly (int Width, int Height, string What)[] SmallWindows =
    [
        (384, 416, "split, half"),
        (384, 330, "split, less than half"),
        (384, 250, "split, the smallest part"),
        (326, 416, "pop-up"),
        (416, 326, "pop-up, landscape"),
        (326, 310, "pop-up, landscape, with the rail"),
        (320, 300, "pop-up, landscape, with the rail"),
        (300, 280, "pop-up, landscape, with the rail"),
        (280, 220, "pop-up, landscape, with the rail"),
        (240, 220, "pop-up, landscape, with the rail"),
        (221, 220, "pop-up, the smallest one, with the rail"),
        (220, 220, "pop-up, the smallest one"),
        (240, 240, "pop-up, small"),
        (380, 220, "split and pop-up, low"),
        (260, 416, "pop-up, narrow"),
        (410, 360, "landscape split, half"),
        (560, 360, "landscape split, the large part"),
        (250, 360, "landscape split, the smallest part"),
        (640, 360, "a small phone in landscape"),
        (384, 800, "full screen"),
        (820, 360, "full screen, landscape"),
    ];

    private static void CheckSmallWindowControls(MobileMainView mobile, Window host)
    {
        const string name = "small-window-controls";
        const double leastGap = 20;   // as on a phone with the full screen
        const int leastNameLength = 4;
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var plot = shell?.FindControl<LivePlot>("Plot");
        var redraw = typeof(MobileShellView).GetMethod("RedrawPlot", BindingFlags.Instance | BindingFlags.NonPublic);
        var freeze = typeof(LivePlot).GetMethod("Freeze", BindingFlags.Instance | BindingFlags.NonPublic);
        if (shell?.DataContext is not MobileShellViewModel vm || plot is null || redraw is null || freeze is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model, Plot, MobileShellView.RedrawPlot or LivePlot.Freeze");
            return;
        }

        Rect On(Control control) => new(control.TranslatePoint(default, host) ?? default, control.Bounds.Size);

        // REC, LIVE and the recording result: whole targets of 44 px that do not overlap, in the plot,
        // and the text REC is whole.
        void CheckRecRow(string when, List<string> problems)
        {
            var pills = shell.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("plotPill")).ToList();
            var area = On(plot);
            foreach (var pill in pills)
            {
                var at = On(pill);
                var id = pill.Classes.First(c => c.EndsWith("Pill") && c != "plotPill" || c == "recToggle");
                if (at.Left < area.Left - 0.5 || at.Right > area.Right + 0.5) { problems.Add($"{when}: {id} is cut at the side"); }
                if (at.Width < 43.5 || at.Height < 43.5) { problems.Add(Invariant($"{when}: {id} is {at.Width:0} x {at.Height:0} px")); }
                if (pills.Any(other => other != pill && On(other).Intersects(at))) { problems.Add($"{when}: {id} covers a different control"); }
            }

            var rec = pills.Single(b => b.Classes.Contains("recToggle"));
            var text = rec.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "REC");
            if (text.TextLayout.WidthIncludingTrailingWhitespace > text.Bounds.Width + 0.5 || !On(rec).Contains(On(text)))
            {
                problems.Add(Invariant($"{when}: the text REC has {text.Bounds.Width:0} of {text.TextLayout.WidthIncludingTrailingWhitespace:0} px"));
            }
        }

        const string device = "Nyquist 1 E898";
        vm.ConnectedDeviceName = device;
        vm.ConnectedDeviceDetail = "FW 3.9.1  •  192.168.1.30";
        vm.IsConnected = true;
        var recordStream = vm.RecordStream;
        for (var i = 0; i < 16; i++)
        {
            var series = new ChannelSeries($"AI{i}", 0xFF1976D2, 100);
            for (var k = 0; k < 100; k++) { series.Append(i + Math.Sin(k * 0.1), k * 0.01); }
            vm.Series.Add(series);
        }
        try
        {
            foreach (var (width, height, what) in SmallWindows)
            {
                Resize(host, width, height);
                foreach (var scale in new[] { FontScale.Min, FontScale.Max })
                {
                    FontScale.ApplyToApplication(scale);
                    foreach (var state in new[] { "idle", "streaming", "recording", "logging to the device" })
                    {
                        vm.RecordStream = state != "streaming";
                        vm.IsStreaming = state is "streaming" or "recording";
                        vm.IsLoggingToDevice = state == "logging to the device";
                        vm.IsRecording = state == "recording";
                        // A result beside REC, as after REC ends a recording and the stream goes on (#1144).
                        vm.RecordingSaved = state == "streaming";
                        vm.RecordingOutcome = state == "streaming" ? "Session 3 saved. Open Logged Data." : "";
                        Pump();

                        var shown = shell.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible).ToList();
                        var stream = shown.OfType<Button>().Single(b => b.Classes.Contains("streamToggle"));
                        var disconnect = shown.OfType<Button>().Single(b => b.Command == vm.DisconnectCommand);
                        var settings = shown.OfType<Button>().Single(b => b.Command == vm.OpenDeviceSheetCommand);
                        var row = new List<(string What, Rect Bounds)>
                        {
                            (vm.StreamButtonText, On(stream)), ("Disconnect", On(disconnect)), ("the device", On(settings)),
                        };
                        if (vm.IsStreaming)
                        {
                            row.Add(("the rate", On(shown.OfType<Grid>().Single(g => g.Classes.Contains("rateRow")))));
                        }

                        var problems = new List<string>();
                        for (var i = 0; i < row.Count; i++)
                        {
                            for (var j = i + 1; j < row.Count; j++)
                            {
                                if (row[i].Bounds.Intersects(row[j].Bounds)) { problems.Add($"{row[i].What} covers {row[j].What}"); }
                            }
                        }

                        var (a, b) = (row[0].Bounds, row[1].Bounds);
                        var gap = Math.Max(Math.Max(b.Left - a.Right, a.Left - b.Right), Math.Max(b.Top - a.Bottom, a.Top - b.Bottom));
                        if (gap < leastGap) { problems.Add(Invariant($"the gap to Disconnect is {gap:0} px")); }

                        // The page scrolls, so "on the screen" is the part of the view it shows now. In a
                        // window under 280 px high, Disconnect can need a scroll; the stream button never.
                        var page = On(shell.FindControl<ScrollViewer>("ShellScroll")!);
                        foreach (var (control, bounds) in row)
                        {
                            if (bounds.Left < page.Left - 0.5 || bounds.Right > page.Right + 0.5) { problems.Add($"{control} is cut at the side"); }
                        }

                        foreach (var (control, bounds) in row.Take(height < 280 ? 1 : 2))
                        {
                            if (!page.Inflate(0.5).Contains(bounds)) { problems.Add($"{control} is not whole on the screen"); }
                        }

                        var card = On(shown.OfType<Border>().Single(c => c.Classes.Contains("deviceBar")));
                        if (!card.Contains(row[1].Bounds) || !card.Contains(row[2].Bounds)) { problems.Add("the device card is too small for its controls"); }

                        foreach (var button in new[] { stream, disconnect })
                        {
                            var text = button.GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && t.Bounds.Width > 0);
                            var at = On(text);
                            if (text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.Width > text.Bounds.Width + 0.5)
                                || !On(button).Contains(at))
                            {
                                problems.Add($"the text '{text.Text}' is cut");
                            }
                        }

                        if (vm.IsStreaming) { CheckRecRow("REC", problems); }

                        if (vm.IsStreaming)
                        {
                            // The floor follows the legend height of the last render, and the legend can
                            // wrap again at the new height. The app redraws many times each second.
                            for (var pass = 0; pass < 3; pass++)
                            {
                                Encode(host);
                                redraw.Invoke(shell, [true]);
                                Pump();
                            }

                            Encode(host);
                            if (plot.TracesHeight < 1) { problems.Add("the plot shows no traces"); }
                        }

                        if (vm.IsStreaming)
                        {
                            // A long press on the plot holds it, and LIVE then shows in the row of REC.
                            var held = freeze.Invoke(plot, null) is true;
                            Pump();
                            if (held) { CheckRecRow("REC beside LIVE", problems); } else { problems.Add("the plot was not held"); }
                            plot.ResumeLive();
                            Pump();
                        }

                        var title = shown.OfType<TextBlock>().Single(t => t.Classes.Contains("deviceName"));
                        var seen = title.Bounds.Width < 1 ? "" : ShownText(title).TrimEnd('…');
                        if (seen.Length < leastNameLength) { problems.Add($"the device name shows '{seen}'"); }
                        if (ControlAutomationPeer.CreatePeerForElement(title).GetName() != device)
                        {
                            problems.Add("the screen reader does not get the whole device name");
                        }

                        if (problems.Count > 0) { _failed = true; }
                        Console.WriteLine(Invariant(
                            $"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name} {width}x{height} ({what}) {scale:0.0}x {state}: ") +
                            (problems.Count == 0
                                ? Invariant($"name '{seen}', gap {gap:0} px{(vm.IsStreaming ? Invariant($", traces {plot.TracesHeight:0} px") : "")}")
                                : string.Join("; ", problems)));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            FontScale.ApplyToApplication(FontScale.Min);
            vm.IsRecording = false;
            vm.IsStreaming = false;
            vm.IsLoggingToDevice = false;
            vm.RecordingSaved = false;
            vm.RecordingOutcome = "";
            vm.RecordStream = recordStream;
            vm.Series.Clear();
            vm.IsConnected = false;
            vm.ConnectedDeviceName = "";
            vm.ConnectedDeviceDetail = "";
            Resize(host, 384, 800);
        }
    }

    // ---- Mobile: in the smallest windows the analog legend gives way to STOP, REC and the traces (#1351) ----
    //
    // A recording with 1 to 16 analog channels. In this order: STOP is whole on the screen with no
    // scroll; with the page at the top of the plot, REC is whole on the screen; the traces keep some
    // height; and the legend names the channels that fit and counts the others ("+12 more"). So
    // REC does not depend on the number of channels. A pop-up window of 220 x 220 shows only about
    // 100 px of the page, and the plot fits there without its axis labels. At 384 x 405 and 406 and at
    // 560 x 334 the plot almost fits below the controls, and must not take that place with traces of
    // 16 px (review of PR #1357). 384 x 800 and 820 x 360 are a normal phone. More than 16 channels are two
    // boards. On its side, with them or with large text, the legend counts some channels there too: the names of
    // all left the traces 0 to 22 px.
    private static void CheckSmallWindowLegend(MobileMainView mobile, Window host)
    {
        const string name = "small-window-legend";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var plot = shell?.FindControl<LivePlot>("Plot");
        var scroll = shell?.FindControl<ScrollViewer>("ShellScroll");
        var redraw = typeof(MobileShellView).GetMethod("RedrawPlot", BindingFlags.Instance | BindingFlags.NonPublic);
        if (shell?.DataContext is not MobileShellViewModel vm || plot is null || scroll is null || redraw is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model, Plot, ShellScroll or MobileShellView.RedrawPlot");
            return;
        }

        bool IsOnScreen(Control control) => new Rect(scroll.Bounds.Size).Inflate(0.5)
            .Contains(new Rect(control.TranslatePoint(default, scroll) ?? default, control.Bounds.Size));
        Button Shown(string style) => shell.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Classes.Contains(style));

        var recordStream = vm.RecordStream;
        vm.ConnectedDeviceName = "Nyquist 1 E898";
        vm.ConnectedDeviceDetail = "FW 3.9.1  •  192.168.1.30";
        vm.IsConnected = true;
        vm.RecordStream = true;
        try
        {
            // A long custom name must leave room for the count of the others (review of PR #1357).
            foreach (var (count, first) in new[] { (1, "AI0"), (2, "AI0"), (4, "AI0"), (16, "AI0"), (4, "Motor temperature"), (16, "Motor temperature"), (19, "AI0 E898"), (32, "AI0 E898") })
            {
                foreach (var (width, height) in new[] { (220, 220), (221, 220), (240, 220), (240, 240), (320, 300), (326, 235), (250, 360), (384, 405), (384, 406), (560, 334), (384, 800), (820, 360) })
                {
                    foreach (var scale in new[] { FontScale.Min, FontScale.Max })
                    {
                        vm.Series.Clear();
                        for (var i = 0; i < count; i++)
                        {
                            var series = new ChannelSeries(i == 0 ? first : count > 16 ? $"AI{i % 16} {(i < 16 ? "E898" : "Demo board")}" : $"AI{i}", 0xFF1976D2, 100);
                            for (var k = 0; k < 100; k++) { series.Append(i - 5 + Math.Sin(k * 0.1), k * 0.01); }
                            vm.Series.Add(series);
                        }
                        vm.IsStreaming = true;
                        vm.IsRecording = true;
                        FontScale.ApplyToApplication(scale);
                        Resize(host, width, height);
                        for (var pass = 0; pass < 5; pass++)
                        {
                            redraw.Invoke(shell, [true]);
                            Pump();
                            Encode(host);
                        }

                        var problems = new List<string>();
                        scroll.Offset = default;
                        Pump();
                        if (!IsOnScreen(Shown("streamToggle"))) { problems.Add("STOP is not whole on the screen"); }
                        scroll.Offset = new Vector(0, plot.TranslatePoint(default, (Visual)scroll.Content!)?.Y ?? 0);
                        Pump();
                        if (!IsOnScreen(Shown("recToggle"))) { problems.Add("REC is not on the screen with the plot"); }
                        // Two boards in a small window or at large text have traces as low as in the smallest windows.
                        var least = width == 820 ? 80 : height > 300 && width > 326 && count <= 16 ? 50 : 28;
                        if (plot.TracesHeight < least) { problems.Add("the traces are too low"); }
                        if (plot.NamedAnalogInputs < 1 || plot.NamedAnalogInputs + plot.UnnamedAnalogInputs != count)
                        {
                            problems.Add("an input has no name and is not counted");
                        }
                        if (plot.UnnamedCountRight > plot.Bounds.Width - 5) { problems.Add(Invariant($"the count ends at {plot.UnnamedCountRight:0} of {plot.Bounds.Width:0} px")); }
                        if ((height == 800 || (width == 820 && count <= 16 && scale == FontScale.Min)) && plot.UnnamedAnalogInputs > 0) { problems.Add("a normal phone must name each input"); }
                        scroll.Offset = default;

                        if (problems.Count > 0) { _failed = true; }
                        Console.WriteLine(Invariant(
                            $"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name} {width}x{height} {scale:0.0}x {count} AI ({first}): ") +
                            Invariant($"page {scroll.Viewport.Height:0} px, plot {plot.Bounds.Height:0} px, traces {plot.TracesHeight:0} px, ") +
                            Invariant($"{plot.NamedAnalogInputs} named, {plot.UnnamedAnalogInputs} more {string.Join("; ", problems)}"));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            FontScale.ApplyToApplication(FontScale.Min);
            vm.IsRecording = false;
            vm.IsStreaming = false;
            vm.RecordStream = recordStream;
            plot.MinHeight = 0;
            vm.Series.Clear();
            vm.IsConnected = false;
            vm.ConnectedDeviceName = "";
            vm.ConnectedDeviceDetail = "";
            Resize(host, 384, 800);
        }
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
