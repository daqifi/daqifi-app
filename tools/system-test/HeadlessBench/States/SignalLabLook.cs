using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Daqifi.SignalLab.Views;

// --scripted signal-lab-look: no board. Three channels with signals that look like real ones, and the
// pictures of the signal lab that a reviewer looks at. The checks are for what a picture cannot show
// alone: that nothing of the panel is outside of the window.

internal static partial class HeadlessBench
{
    /// <summary>Two recordings of the signals: one that the plot holds in full, and one that is too long for that.</summary>
    private static (int Sessions, long Samples) SeedSignalLabLook(LoggingContext db, DateTime start)
    {
        // Here, because the app is not built yet: the alarms show a switch only for what is registered.
        AlarmSignaler.Current = LookSignaler;
        const int Channels = 3;
        string[] colors = ["#FFEF5350", "#FF1E88E5", "#FF43A047"];
        var samples = 0L;
        foreach (var (id, name, frames) in new[] { (1, "Pump at idle", 10_000), (2, "Pump under load", 120_000) })
        {
            db.Sessions.Add(NewSession(id, start.AddHours(id), name, (long)frames * Channels));
            db.SessionDeviceMetadata.Add(NewMetadata(id, LabRateHz));
            db.SaveChanges();
            SeedSamples(Enumerable.Range(0, frames).SelectMany(n => Enumerable.Range(0, Channels).Select(c =>
                NewSample(id, start.AddHours(id).AddTicks(n * TimeSpan.TicksPerSecond / LabRateHz), LookValue(c, n), $"AI{c}", color: colors[c]))));
            samples += (long)frames * Channels;
        }

        return (2, samples);
    }

    /// <summary>In the place of the platform. The rig makes no sound.</summary>
    private static readonly SilentSignaler LookSignaler = new();

    private sealed class SilentSignaler : IAlarmSignaler
    {
        public int Sounds { get; set; }
        public int Notifications { get; set; }
        public bool IsAllowed { get; set; } = true;
        public bool CanPlaySound => true;
        public bool CanNotify => true;
        public bool IsAppInFront => false;
        // The longest texts of the platforms.
        public string NotificationHint => "The notification comes while the app is not on the screen. iOS stops the stream about 30 s after you leave the app, and then no alarm comes.";
        public string RefusedText => "Allow the notifications of DAQiFi, and its category \"Alarms\", in the Android settings. Then turn this on again.";
        public Action? OpenSettings => static () => { };
        public void PlaySound() => Sounds++;
        public Task<bool> AskToNotifyAsync() => Task.FromResult(IsAllowed);
        public void Withdraw(int id) => Notifications--;

        public void Notify(int id, string title, string text, bool withSound)
        {
            Notifications++;
            if (withSound) { Sounds++; }
        }
    }

    private static double LookValue(int channel, long frame) => LookValue(channel, frame / (double)LabRateHz);

    internal static double LookValue(int channel, double t) => Daqifi.Demo.DemoSignals.Volts(Math.Min(channel, 3), t);

    private static bool HasNewestColumn(Spectrogram? spectrogram)
    {
        if (spectrogram is null) { return false; }
        var cells = new float[spectrogram.Columns * Spectrogram.Rows];
        spectrogram.Copy(cells);
        return !float.IsNaN(cells[^1]);
    }

    /// <summary>
    /// A machine that starts and stops: its speed and two harmonics go up and down, through a resonance at 140 Hz. A bearing
    /// knocks four times in a second. Some samples are missing.
    /// </summary>
    private static void LookAtOverTime()
    {
        const int rate = 1000, seconds = 120;
        var values = new List<double>();
        var ticks = new List<long>();
        var (random, turns) = (new Random(1), 0.0);
        for (var n = 0; n < rate * seconds; n++)
        {
            var t = n / (double)rate;
            var hz = 5 + 55 * Math.Clamp(Math.Min((t - 5) / 35, (115 - t) / 25), 0, 1);
            turns += hz / rate;
            double Order(int order, double height)
            {
                var near = 1 + 8 / (1 + Math.Pow((order * hz - 140) / 6, 2));
                return height * near * Math.Sin(2 * Math.PI * order * turns);
            }

            var knock = 0.15 * Math.Exp(-t * 4 % 1 * 25) * Math.Sin(2 * Math.PI * 380 * t);
            if (t is >= 78 and < 81) { continue; }
            values.Add(2.5 + Order(1, 0.5) + Order(2, 0.06) + Order(3, 0.03) + 0.01 * Math.Sin(2 * Math.PI * 60 * t) + (t is > 45 and < 85 ? knock : 0) + 0.004 * (random.NextDouble() - 0.5));
            ticks.Add(1_000_000_000 + n * TimeSpan.TicksPerSecond / rate);
        }

        foreach (var (name, width, height, range) in new (string, int, int, FrequencyRange)[]
        {
            ("wide", 1100, 340, default), ("log", 1100, 340, new(IsLog: true)), ("phone", 344, 380, default), ("range", 1100, 340, new(100, 200)), ("log-range", 1100, 340, new(20, 200, IsLog: true)),
        })
        {
            var clock = Stopwatch.StartNew();
            var result = RecordedSpectrum.Of(values.ToArray(), ticks.ToArray(), new SpectrumSettings(1024), columns: 600, range: range)!;
            var elapsed = clock.ElapsedMilliseconds;
            var plot = new SpectrogramPlot { Spectrogram = result.OverTime, Origin = ticks[0], Unit = "V", IsLogFrequency = range.IsLog };
            var host = new Window { Width = width, Height = height, Content = plot };
            host.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            if (name == "log") { host.MouseMove(new Point(470, 120)); PumpFor(TimeSpan.FromMilliseconds(100)); }
            var shot = Capture(host, $"lab-17-machine-{name}");
            Step(1, "LAB-LOOK", $"over-time-{name}", plot.RenderCount > 0, $"{elapsed} ms to compute, {plot.LastRenderMs:F1} ms to draw", shot, 0);
            host.Close();
        }

        var settings = new SpectrumViewModel(null, new SignalLabSettings { SpectrumFromHz = 200, SpectrumToHz = 100 }, static () => 0);
        var flyout = new Window { Width = 260, SizeToContent = SizeToContent.Height, Padding = new Thickness(15), Content = new SpectrumSettingsView { DataContext = settings } };
        flyout.Show();
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "LAB-LOOK", "spectrum-settings", settings.RangeHint.Length > 0 && flyout.Bounds.Height < 620, $"{flyout.Bounds.Height:F0} px high", Capture(flyout, "lab-18-spectrum-settings"), 0);
        flyout.Close();
        CaptureBands([.. values], [.. ticks]);
        CapturePeaks([.. values], [.. ticks]);
    }

    /// <summary>The levels of the same machine in bands: on the desktop, and on a phone upright and on its side.</summary>
    private static void CaptureBands(double[] values, long[] ticks)
    {
        var clock = Stopwatch.StartNew();
        var result = RecordedBands.Of(values, ticks, new BandChoice(BandKind.ThirdOctave))!;
        var elapsed = clock.ElapsedMilliseconds;
        var bands = new BandsViewModel();
        bands.Show(new LabSignal(new SignalKey(ScriptedSerial, "AI0"), Avalonia.Media.Brushes.DeepSkyBlue, "V"));
        bands.Show(result, ticks[0]);
        // The knocks come at 45 s.
        bands.Selected = bands.Rows.Single(r => r.Name == "400 Hz");
        foreach (var (name, width, height, isDecibels) in new[] { ("wide", 1100, 340, true), ("linear", 1100, 340, false), ("low", 900, 180, true), ("phone", 344, 480, true), ("phone-small", 344, 250, true), ("phone-side", 700, 250, true), ("phone-side-small", 560, 170, true) })
        {
            bands.IsDecibels = isDecibels;
            bands.Show(result, ticks[0]);
            var view = new BandsView { DataContext = bands };
            view.Classes.Set("touch", name.StartsWith("phone", StringComparison.Ordinal));
            var host = new Window { Width = width, Height = height, Content = view };
            host.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            if (name == "wide") { host.MouseMove(new Point(400, 250)); PumpFor(TimeSpan.FromMilliseconds(100)); }
            var plots = view.GetVisualDescendants().OfType<LabPlot>().Where(p => p.IsEffectivelyVisible).ToList();
            Step(1, "LAB-LOOK", $"bands-{name}", plots.Count == (name is "low" or "phone-side-small" ? 1 : 2) && plots.All(p => p.Bounds.Height > 80),
                $"{result.Levels.Count} bands in {elapsed} ms, {plots.Max(p => p.LastRenderMs):F1} ms to draw", Capture(host, $"lab-19-bands-{name}"), 0);
            CheckTableOrGraphs(host, view, "bands", name);
            host.Close();
        }

        bands.Kind = BandsViewModel.KindChoices[2];
        bands.OwnText = "100-10";
        var flyout = new Window { Width = 260, SizeToContent = SizeToContent.Height, Padding = new Thickness(15), Content = new BandSettingsView { DataContext = bands } };
        flyout.Show();
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "LAB-LOOK", "band-settings", bands.OwnHint.Length > 0 && flyout.Bounds.Height < 560, $"{flyout.Bounds.Height:F0} px high", Capture(flyout, "lab-19-band-settings"), 0);
        flyout.Close();
    }

    /// <summary>Every size shows the numbers of the selected row, and the table at once or with one press of the button.</summary>
    private static void CheckTableOrGraphs(Window host, Control view, string tool, string name)
    {
        var line = view.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) is "BandSelected" or "PeakSelected");
        var table = view.GetVisualDescendants().OfType<ListBox>().Single();
        var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TableOrGraphs");
        var hasLine = line.IsEffectivelyVisible && line.Bounds.Height > 10;
        var hasButton = button.IsEffectivelyVisible;
        var isRight = hasLine && hasButton != table.IsEffectivelyVisible;
        string? shot = null;
        if (hasButton)
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            PumpFor(TimeSpan.FromMilliseconds(200));
            shot = Capture(host, $"lab-table-{tool}-{name}");
            isRight &= table.IsEffectivelyVisible && table.Bounds.Height > 60 && (!name.StartsWith("phone", StringComparison.Ordinal) || button.Bounds.Height >= 44);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            PumpFor(TimeSpan.FromMilliseconds(200));
            isRight &= !table.IsEffectivelyVisible && view.GetVisualDescendants().OfType<LabPlot>().Any(p => p.IsEffectivelyVisible);
        }

        Step(1, "LAB-LOOK", $"{tool}-{name}-table", isRight, $"the line is {line.Bounds.Height:F0} high; button: {hasButton}; table {table.Bounds.Height:F0} high", shot, 0);
    }

    /// <summary>The peaks of the same machine, which goes through 60 Hz of the mains, against a quieter one that has a tone at 200 Hz.</summary>
    private static void CapturePeaks(double[] values, long[] ticks)
    {
        var settings = new SpectrumSettings(1024);
        var clock = Stopwatch.StartNew();
        var now = PeakTracks.Of(values, ticks, settings)!;
        var elapsed = clock.ElapsedMilliseconds;
        var before = PeakTracks.Of([.. values.Select((v, n) => 0.5 * v + 0.05 * Math.Sin(2 * Math.PI * 200 * n / 1000))], ticks, settings)!;
        var peaks = new PeaksViewModel(new SpectrumViewModel(null, new SignalLabSettings(), static () => 0));
        peaks.Show(new LabSignal(new SignalKey(ScriptedSerial, "AI0"), Avalonia.Media.Brushes.DeepSkyBlue, "V"));
        foreach (var (name, width, height, isComparing) in new[] { ("wide", 1100, 340, false), ("compared", 1100, 340, true), ("low", 900, 180, true), ("phone", 344, 480, true), ("phone-small", 344, 250, true), ("phone-side", 700, 250, false), ("phone-side-small", 560, 170, true) })
        {
            peaks.Show(new FoundPeaks(now, isComparing ? before : null, isComparing ? "Session 12" : null, ticks[0], (ticks[0], ticks[^1])));
            var view = new PeaksView { DataContext = peaks };
            view.Classes.Set("touch", name.StartsWith("phone", StringComparison.Ordinal));
            var host = new Window { Width = width, Height = height, Content = view };
            host.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            if (name == "wide") { host.MouseMove(new Point(400, 100)); PumpFor(TimeSpan.FromMilliseconds(100)); }
            var plots = view.GetVisualDescendants().OfType<LabPlot>().Where(p => p.IsEffectivelyVisible).ToList();
            Step(1, "LAB-LOOK", $"peaks-{name}", plots.Count == (name is "low" or "phone-side-small" ? 1 : 2) && plots.All(p => p.Bounds.Height > 75) && peaks.Rows.Any(r => r.IsGone) == isComparing,
                $"{now.Tracks.Count} peaks in {elapsed} ms, {plots.Max(p => p.LastRenderMs):F1} ms to draw", Capture(host, $"lab-20-peaks-{name}"), 0);
            CheckTableOrGraphs(host, view, "peaks", name);
            host.Close();
        }

        var flyout = new Window { Width = 260, SizeToContent = SizeToContent.Height, Padding = new Thickness(15), Content = new PeakSettingsView { DataContext = peaks } };
        flyout.Show();
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "LAB-LOOK", "peak-settings", flyout.Bounds.Height < 560, $"{flyout.Bounds.Height:F0} px high", Capture(flyout, "lab-20-peak-settings"), 0);
        flyout.Close();
    }

    private static void RunSignalLabLookRow(Window main, DaqifiViewModel shell)
    {
        var lab = shell.SignalLab ?? throw new InvalidOperationException("the shell has no signal lab");
        var device = new ScriptedDevice(ScriptedSerial) { StreamingFrequency = LabRateHz };
        var channels = Enumerable.Range(0, 4).Select(IChannel (i) => device.AddAnalogInput(i)).ToArray();
        LabSender? sender = null;
        // An earlier run with the same output folder left its math channels.
        while (lab.Alarms.Alarms.Count > 0)
        {
            lab.Alarms.BeginEditCommand.Execute(lab.Alarms.Alarms[0]);
            lab.Alarms.DeleteCommand.Execute(null);
            lab.Alarms.DeleteCommand.Execute(null);
        }

        TurnSignalsOff(lab.Alarms.Signaling);
        while (lab.Math.Channels.Count > 0)
        {
            lab.Math.BeginEdit(lab.Math.Channels[0]);
            lab.Math.DeleteCommand.Execute(null);
            lab.Math.DeleteCommand.Execute(null);
        }

        CaptureLabOnPhone();
        try
        {
            ConnectScripted(shell, device);
            using (var pane = new ChannelsPaneViewModel())
            {
                Pump();
                foreach (var channel in channels) { pane.ToggleChannelCommand.Execute(FindTile(pane, channel)); }
                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            shell.Plotter.TimeWindow = shell.Plotter.TimeWindows.First(w => w.Seconds == 5);
            shell.StartLiveViewCommand.Execute(null);
            PumpUntil(() => LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
            sender = new LabSender(device, channels, LookValue);
            sender.Start();
            PumpFor(TimeSpan.FromSeconds(1));
            Capture(main, "lab-0-closed");

            Press(main, "SignalLabButton");
            PumpFor(TimeSpan.FromSeconds(5));
            var full = Capture(main, "lab-1-spectrum");
            var fits = FitsInWindow(main, out var where);
            Step(1, "LAB-LOOK", "open", fits && lab.Spectrum.HasResult && lab.Spectrum.Peaks.Count >= 3, $"{lab.Spectrum.Peaks.Count} peaks; {where}", full, 0);

            Press(main, "LabPanelOverTime");
            PumpFor(TimeSpan.FromSeconds(2));
            var overTime = Capture(main, "lab-17-over-time");
            Step(1, "LAB-LOOK", "over-time", FitsInWindow(main, out where) && lab.Spectrum.IsOverTime && HasNewestColumn(lab.Spectrum.OverTime)
                && main.GetVisualDescendants().OfType<SpectrogramPlot>().Any(p => p.IsEffectivelyVisible && p.RenderCount > 5), where, overTime, 0);
            lab.Spectrum.IsDecibelCurve = true;
            LookAtOverTime();

            Press(main, "AddMathChannel");
            Pump();
            lab.Math.EditFormula = "AI0 - AI1";
            PumpFor(TimeSpan.FromMilliseconds(300));
            var box = main.GetVisualDescendants().OfType<MathChannelsView>().First();
            var editor = EditorOf(box);
            var editorShot = editor is null ? null : CaptureVisual(editor, "lab-2-math-editor");
            Step(1, "LAB-LOOK", "editor", editor is not null && lab.Math.EditResult.StartsWith('=') && lab.Math.SaveCommand.CanExecute(null),
                $"the editor is open: {editor is not null}; result {lab.Math.EditResult}", editorShot, 0);
            lab.Math.EditFormula = "AI0 - AI9";
            Pump();
            if (editor is not null) { CaptureVisual(editor, "lab-3-math-error"); }
            lab.Math.EditFormula = "AI0 - AI1";
            LookAtMathButtons(main, lab.Math, box);
            PumpFor(TimeSpan.FromSeconds(3));

            lab.SelectedSignal = lab.Signals[^1];
            PumpFor(TimeSpan.FromSeconds(5));
            Capture(main, "lab-4-math");
            lab.Spectrum.IsDecibels = false;
            lab.Spectrum.IsLogFrequency = true;
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(main, "lab-5-linear-log");
            lab.Spectrum.IsDecibels = true;
            lab.Spectrum.IsLogFrequency = false;

            Press(main, "LabHistogram");
            lab.SelectedSignal = lab.Signals[3];
            PumpFor(TimeSpan.FromSeconds(1.5));
            var histogram = Capture(main, "lab-7-histogram");
            Step(1, "LAB-LOOK", "histogram", FitsInWindow(main, out where) && lab.Histogram.Histogram is { Step: > 0.0012 and < 0.00123 },
                $"{lab.Histogram.Count} samples, step {lab.Histogram.Histogram?.Step * 1000:F3} mV; {where}", histogram, 0);

            Press(main, "LabCapture");
            lab.SelectedSignal = lab.Signals[0];
            lab.Capture.Samples = CaptureViewModel.SamplesChoices[1];
            PumpFor(TimeSpan.FromSeconds(1.5));
            var capture = Capture(main, "lab-8-capture");
            Step(1, "LAB-LOOK", "capture", FitsInWindow(main, out where) && lab.Capture is { Status: "TRIGGERED", Frequency: ['2', '9', '.', '4' or '5', ..] },
                $"{lab.Capture.Status}, {lab.Capture.Frequency}; {where}", capture, 0);
            CheckCursors(main, "CaptureCursors", lab.Capture.Cursors, "capture-cursors");
            lab.Capture.Cursors.IsOn = false;
            var settings = new CaptureSettingsView { DataContext = lab.Capture, Width = 260 };
            var settingsHost = new Window { Width = 300, Height = 420, Content = settings };
            settingsHost.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(settingsHost, "lab-9-capture-settings");
            settingsHost.Close();
            CheckKeptCaptures(main, lab.Capture);
            CheckLongestCapture();

            lab.IsOpen = false;
            CheckAlarms(main, shell);
            CheckCursors(main, "LiveCursorsButton", shell.Plotter.Cursors, "live-cursors");
            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            PumpFor(TimeSpan.FromSeconds(1));
            Capture(main, "lab-10-live-cursors-smallest");
            var isHeld = shell.Plotter.IsPaused;
            shell.Plotter.FollowLiveCommand.Execute(null);
            Pump();
            Step(1, "LAB-LOOK", "live-cursors-hold", isHeld && !shell.Plotter.Cursors.IsOn, $"held {isHeld}, cursors after Follow live: {shell.Plotter.Cursors.IsOn}", null, 0);
            lab.IsOpen = true;

            main.Width = main.MinWidth;
            main.Height = main.MinHeight;
            PumpFor(TimeSpan.FromSeconds(1));
            Capture(main, "lab-6-smallest-capture");
            var captureFits = FitsInWindow(main, out var whereCapture);
            Press(main, "LabHistogram");
            PumpFor(TimeSpan.FromSeconds(1));
            var small = Capture(main, "lab-6-smallest");
            var bothFit = captureFits & FitsInWindow(main, out where);
            Press(main, "LabSpectrum");
            PumpFor(TimeSpan.FromSeconds(1));
            var smallSpectrum = Capture(main, "lab-6-smallest-spectrum");
            bothFit &= FitsInWindow(main, out var whereSpectrum);
            CheckHeaderWidths<LabPanel>(main, "header", "LabSignal", tool => Press(main, "Lab" + tool), ["Spectrum", "Histogram", "Capture"],
                [LabPanel.WidthForNames, LabPanel.WidthForBeta, LabPanel.WidthForReadouts]);
            Step(1, "LAB-LOOK", "smallest", bothFit, $"capture: {whereCapture}; histogram: {where}; spectrum: {whereSpectrum}", small ?? smallSpectrum, 0);
        }
        finally
        {
            sender?.Stop();
            lab.IsOpen = false;
            EndScriptedRow(shell, "LAB-LOOK", device);
            CheckLoggedCursors(main, shell);
            CheckRecordedLabOnPhone(shell.LoggedData.LoggingSessions);
        }
    }

    /// <summary>Keeps the capture that shows, and opens it again as one that is not of the stream.</summary>
    private static void CheckKeptCaptures(Window main, CaptureViewModel capture)
    {
        var list = new Window { Width = 300, Height = 300, Content = new KeptCapturesView { DataContext = capture.Kept, Width = 270 } };
        list.Show();
        PumpFor(TimeSpan.FromMilliseconds(300));
        Capture(list, "lab-kept-none");
        for (var i = 1; i <= 2; i++)
        {
            capture.Kept.KeepCommand.Execute(null);
            PumpUntil(() => capture.Kept.Items.Count == i, TimeSpan.FromSeconds(5));
            PumpFor(TimeSpan.FromSeconds(1));
        }

        capture.Kept.DeleteCommand.Execute(capture.Kept.Items[1]);
        capture.Kept.OpenCommand.Execute(capture.Kept.Items[0]);
        PumpUntil(() => capture.IsKept, TimeSpan.FromSeconds(5));
        PumpFor(TimeSpan.FromMilliseconds(300));
        Capture(list, "lab-kept-list");
        list.Close();
        var shot = Capture(main, "lab-kept-open");
        Step(1, "LAB-LOOK", "kept", FitsInWindow(main, out var where) && capture is { Status: "KEPT", Kept.Items.Count: 2 }, $"{capture.Status}; {where}", shot, 0);
        capture.ToggleRunCommand.Execute(null);
        PumpUntil(() => capture.HasResult, TimeSpan.FromSeconds(5));
    }

    /// <summary>The phone view of the spectrum: upright, on its side, and beside a trace. No device: the
    /// samples go to the lab of the phone shell as its stream gives them.</summary>
    private static void CaptureLabOnPhone()
    {
        var phone = new MobileMainView();
        var host = new Window { Width = 384, Height = 800, Content = phone };
        host.Show();
        PumpFor(TimeSpan.FromMilliseconds(300));
        var view = phone.FindControl<MobileShellView>("StreamView")!;
        var shell = (MobileShellViewModel)view.DataContext!;
        var device = new ScriptedDevice(ScriptedSerial);
        var channels = Enumerable.Range(0, 4).Select(IChannel (i) => device.AddAnalogInput(i)).ToArray();
        try
        {
            shell.ConnectedDeviceName = "Nyquist 1 E898";
            shell.ConnectedDeviceDetail = "FW 3.9.1  •  192.168.1.30";
            shell.IsConnected = true;
            // The rate of the samples below. The picker must say the same as the spectrum.
            shell.SampleRate = LabRateHz;
            shell.IsStreaming = true;
            foreach (var channel in channels)
            {
                shell.Series.Add(new ChannelSeries(channel.Name, ((Avalonia.Media.ISolidColorBrush)channel.ChannelColorBrush).Color.ToUInt32(), 1000));
            }

            shell.SignalLab.SetChannels(channels);
            void Feed(long from, long to)
            {
                for (var frame = from; frame < to; frame++)
                {
                    for (var c = 0; c < channels.Length; c++)
                    {
                        var value = LookValue(c, frame);
                        shell.Series[c].Append(value, frame / (double)LabRateHz, false);
                        shell.SignalLab.Engine.Log(new DataSample
                        {
                            DeviceSerialNo = channels[c].DeviceSerialNo, ChannelName = channels[c].RecordedName, Value = value,
                            TimestampTicks = 1 + frame * TimeSpan.TicksPerSecond / LabRateHz,
                        });
                    }
                }
            }

            Feed(0, 1000);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Capture(host, "lab-phone-0-trace");
            var pill = view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("labPill"));
            CheckPillInSmallWindows(host, view, shell, pill);
            pill.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Feed(1000, 7000);
            var shown = PumpUntil(() => shell.SignalLab.Spectrum is { HasResult: true, IsFilling: false }, TimeSpan.FromSeconds(10));
            PumpFor(TimeSpan.FromMilliseconds(500));
            CheckPhoneSizes("");
            shell.SignalLab.IsHistogram = true;
            shell.SignalLab.SelectedSignal = shell.SignalLab.Signals[3];
            shown = PumpUntil(() => shell.SignalLab.Histogram.HasResult, TimeSpan.FromSeconds(10));
            CheckPhoneSizes("histogram-");
            shell.SignalLab.SelectedSignal = shell.SignalLab.Signals[0];
            shell.SignalLab.Capture.Samples = CaptureViewModel.SamplesChoices[1];
            shell.SignalLab.IsCapture = true;
            Feed(7000, 9000);
            shown = PumpUntil(() => shell.SignalLab.Capture is { HasResult: true, Frequency.Length: > 0 }, TimeSpan.FromSeconds(10));
            CheckPhoneSizes("capture-");
            shell.SignalLab.Capture.Cursors.IsOn = true;
            CheckPhoneSizes("cursors-");
            shell.SignalLab.Capture.Cursors.IsOn = false;
            var alarms = shell.SignalLab.Alarms;
            alarms.BeginAdd(shell.SignalLab.Signals[0]);
            alarms.EditLevel = "3.4";
            var form = new Window { Width = 300, Height = 330, Content = new AlarmsPhoneView { DataContext = alarms, Margin = new Thickness(15) } };
            form.Show();
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(form, "lab-phone-alarm-editor");
            var rows = RowsOfTheLists(form);
            Step(1, "LAB-LOOK", "phone-alarm-lists", rows.Count == 3 && rows.All(h => h >= 44),
                $"the rows of the {rows.Count} lists are {string.Join(", ", rows)} high", null, 0);
            alarms.SaveCommand.Execute(null);
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(form, "lab-phone-alarm-list");
            CheckAlarmSwitchesOnPhone(host, view, form, alarms);
            Feed(9000, 9600);
            var hasAlarm = PumpUntil(() => alarms.HasNotices, TimeSpan.FromSeconds(5));
            host.Width = 384;
            host.Height = 800;
            shell.SignalLab.IsOpen = false;
            PumpFor(TimeSpan.FromMilliseconds(500));
            var notices = view.GetVisualDescendants().OfType<AlarmNotices>().Single();
            Step(1, "LAB-LOOK", "phone-alarm", hasAlarm && notices.IsEffectivelyVisible && notices.Bounds.Height > 40,
                $"\"{alarms.Notices.FirstOrDefault()?.Title}\"", Capture(host, "lab-phone-alarm"), 0);
            CheckNoticesLeaveTheGraph(notices);
            CheckPhoneWithNoStream();
            foreach (var notice in alarms.Notices.ToList()) { alarms.DismissCommand.Execute(notice); }
            shell.SignalLab.IsOpen = true;

            // Four alarms at one time: a third of the graph, with the newest one whole, and the rest by scrolling.
            void CheckNoticesLeaveTheGraph(AlarmNotices notices)
            {
                var more = Enumerable.Range(0, 3).Select(_ => alarms.Notices[0]).ToList();
                more.ForEach(alarms.Notices.Add);
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    FontScale.ApplyToApplication(scale);
                    foreach (var (width, height, name) in new[] { (384, 800, "upright"), (820, 360, "side"), (640, 320, "small-side") })
                    {
                        (host.Width, host.Height) = (width, height);
                        PumpFor(TimeSpan.FromMilliseconds(500));
                        var graph = view.FindControl<Panel>("PlotArea")!.Bounds.Height;
                        var scroller = notices.GetVisualDescendants().OfType<ScrollViewer>().First();
                        var notice = notices.GetVisualDescendants().OfType<ItemsControl>().First().ContainerFromIndex(0)!.Bounds.Height;
                        var isOk = scroller.Bounds.Height >= notice && scroller.Bounds.Height <= Math.Max(notice, graph / 3) + 1
                            && scroller.Extent.Height > scroller.Viewport.Height;
                        Step(1, "LAB-LOOK", $"phone-alarms-{name}-{scale}", isOk,
                            $"{scroller.Bounds.Height:F0} of {graph:F0} px of the graph, one notice is {notice:F0} px",
                            Capture(host, $"lab-phone-alarms-{name}-{scale}"), 0);
                    }
                }

                var list = notices.GetVisualDescendants().OfType<ScrollViewer>().First();
                list.ScrollToEnd();
                PumpFor(TimeSpan.FromMilliseconds(300));
                var scrolled = list.Offset.Y;
                alarms.Notices.Insert(0, alarms.Notices[0]);
                PumpFor(TimeSpan.FromMilliseconds(300));
                Step(1, "LAB-LOOK", "phone-alarms-new", scrolled > 0 && list.Offset.Y == 0,
                    $"scrolled down by {scrolled:F0} px, and by {list.Offset.Y:F0} px after a new alarm", null, 0);
                alarms.Notices.RemoveAt(0);

                FontScale.ApplyToApplication(1);
                more.ForEach(_ => alarms.Notices.RemoveAt(alarms.Notices.Count - 1));
                (host.Width, host.Height) = (384, 800);
                PumpFor(TimeSpan.FromMilliseconds(500));
            }

            // The test is over, and then the board is gone: the user still sees the alarm and what the lab has.
            void CheckPhoneWithNoStream()
            {
                var lab = view.GetVisualDescendants().OfType<LabPhoneView>().Single();
                shell.IsStreaming = false;
                PumpFor(TimeSpan.FromMilliseconds(500));
                Step(1, "LAB-LOOK", "phone-stopped-alarm", notices.IsEffectivelyVisible && !lab.IsEffectivelyVisible && pill.IsEffectivelyVisible,
                    "the notice of the alarm is there after the stream", Capture(host, "lab-phone-stopped"), 0);
                phone.FindControl<Grid>("NotificationsOverlay")!.IsVisible = true;
                PumpFor(TimeSpan.FromMilliseconds(300));
                var inBell = ((MobileNotificationsViewModel)phone.FindControl<Grid>("NotificationsOverlay")!.DataContext!).NotificationList;
                var closes = phone.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Content is "CLOSE");
                Step(1, "LAB-LOOK", "phone-bell", inBell.Count == 1 && closes == 1, $"{inBell.Count} notice in the bell, with {closes} button to close it", Capture(host, "lab-phone-bell"), 0);
                phone.FindControl<Grid>("NotificationsOverlay")!.IsVisible = false;
                foreach (var notice in alarms.Notices.ToList()) { alarms.DismissCommand.Execute(notice); }

                pill.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                PumpFor(TimeSpan.FromMilliseconds(500));
                Step(1, "LAB-LOOK", "phone-stopped-lab", inBell.Count == 0 && lab.IsEffectivelyVisible && shell.SignalLab.Capture.HasResult,
                    "the last capture is there after the stream", Capture(host, "lab-phone-stopped-lab"), 0);

                shell.IsConnected = false;
                PumpFor(TimeSpan.FromMilliseconds(500));
                Step(1, "LAB-LOOK", "phone-no-board-lab", lab.IsEffectivelyVisible && lab.Bounds.Height >= 200,
                    $"with no board the lab is {lab.Bounds.Height:F0} px high", Capture(host, "lab-phone-no-board"), 0);
                (shell.IsConnected, shell.IsStreaming) = (true, true);
                PumpFor(TimeSpan.FromMilliseconds(300));
            }

            void CheckPhoneSizes(string tool)
            {
                foreach (var (width, height, name) in new[] { (384, 800, "upright"), (820, 360, "side"), (360, 640, "small") })
                {
                    host.Width = width;
                    host.Height = height;
                    PumpFor(TimeSpan.FromMilliseconds(500));
                    var lab = view.GetVisualDescendants().OfType<LabPhoneView>().Single();
                    var place = new Rect(lab.Bounds.Size).TransformToAABB(lab.TransformToVisual(host)!.Value);
                    var plot = lab.GetVisualDescendants().OfType<LabPlot>().Single(p => p.IsEffectivelyVisible);
                    var fits = lab.IsEffectivelyVisible && new Rect(host.Bounds.Size).Contains(place) && plot.Bounds.Height >= 100;
                    var beta = BetaMarkOf(lab, out var isMarked);
                    Step(1, "LAB-LOOK", $"phone-{tool}{name}", shown && fits && isMarked,
                        $"{width} x {height}: the lab is {place.Width:F0} x {place.Height:F0} at {place.X:F0}, {place.Y:F0}; its plot is {plot.Bounds.Height:F0} px high; {beta}",
                        Capture(host, $"lab-phone-{tool}{name}"), 0);
                }
            }

            shell.SignalLab.IsSpectrum = true;
            PumpFor(TimeSpan.FromMilliseconds(300));
            shell.StallWarning = "No data for 21 s. Check the WiFi connection.";
            PumpFor(TimeSpan.FromMilliseconds(300));
            var warning = view.FindControl<Border>("SpectrumNoData")!;
            Step(1, "LAB-LOOK", "phone-no-data", warning.IsEffectivelyVisible && warning.Bounds.Width > 100,
                $"the no-data warning shows over the spectrum: {warning.IsEffectivelyVisible}", Capture(host, "lab-phone-no-data"), 0);
            shell.StallWarning = "";
        }
        finally
        {
            shell.IsStreaming = false;
            shell.IsConnected = false;
            host.Close();
        }
    }

    /// <summary>The button that opens the lab, while it is closed: on a small phone and in small windows, also beside a recording.</summary>
    private static void CheckPillInSmallWindows(Window host, MobileShellView view, MobileShellViewModel shell, Button pill)
    {
        var (lastWidth, lastHeight) = (host.Width, host.Height);
        var record = view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("recToggle"));
        var bell = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AlarmsPill");
        var live = view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("livePill"));
        var plot = view.GetVisualDescendants().OfType<LivePlot>().Single(p => p.Name == "Plot");
        foreach (var state in new[] { "idle", "recording", "held" })
        {
            shell.IsRecording = state != "idle";
            // What a finger on the plot does: it holds the trace, and LIVE comes into the row.
            if (state == "held") { typeof(LivePlot).GetMethod("Freeze", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(plot, null); }
            foreach (var (width, height) in new[] { (384, 800), (320, 800), (320, 568), (260, 480), (220, 400) })
            {
                host.Width = width;
                host.Height = height;
                PumpFor(TimeSpan.FromMilliseconds(300));
                var (alarm, lab, rec, back) = (PlaceOf(bell), PlaceOf(pill), PlaceOf(record), PlaceOf(live));
                // Not the height: the page of the smallest windows scrolls to the graph.
                // A phone has room for both buttons. A small pop-up window can have none: then it is not there.
                var hasButton = lab is { Width: >= 44, Height: >= 44, X: >= 0 };
                var hasBell = alarm is { Width: >= 44, Height: >= 44, X: >= 0 } && alarm.Right <= lab.X;
                var fits = (hasButton || (width < 320 && lab == default)) && (hasBell || (width < 320 && alarm == default)) && rec.Width >= 44 && lab.Right <= rec.X && rec.Right <= width
                    && (state != "held" || (back.Width >= 44 && lab.Right <= back.X && back.Right <= rec.X));
                Step(1, "LAB-LOOK", $"phone-pill-{width}x{height}-{state}", fits,
                    $"{state}: the alarm button is at {alarm.X:F0}, the spectrum button is {lab.Width:F0} x {lab.Height:F0} at {lab.X:F0}, REC is {rec.Width:F0} wide at {rec.X:F0}, time '{shell.RecordingElapsed}'",
                    Capture(host, $"lab-phone-pill-{width}x{height}-{state}"), 0);
            }
        }

        shell.IsRecording = false;
        plot.ResumeLive();
        (host.Width, host.Height) = (lastWidth, lastHeight);
        PumpFor(TimeSpan.FromMilliseconds(300));

        Rect PlaceOf(Button button) => button.IsEffectivelyVisible ? new Rect(button.Bounds.Size).TransformToAABB(button.TransformToVisual(host)!.Value) : default;
    }

    private static void Press(Window main, string automationId)
    {
        var button = main.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == automationId);
        if (button is RadioButton radio) { radio.IsChecked = true; }
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        button.Command?.Execute(button.CommandParameter);
        Pump();
    }

    /// <summary>
    /// Saves a formula, changes it, deletes the channel and saves it again, each with the pointer on the real buttons.
    /// Closing the editor first took the command away from the button, and the pencil opened an empty editor.
    /// </summary>
    private static void LookAtMathButtons(Window main, MathChannelsViewModel math, MathChannelsView view)
    {
        var where = new List<string> { ClickShown(main, "MathSave") };
        var isSaved = !view.IsEditorOpen && math.Channels is [{ Formula: "AI0 - AI1" }];

        where.Add(ClickShown(main, "Change M1"));
        var formula = ByAutomationId(main, "MathFormula") as TextBox;
        var isFilled = formula?.Text == "AI0 - AI1";
        if (formula is not null) { formula.Text = "AI0 + AI1"; }
        where.Add(ClickShown(main, "MathSave"));
        var isChanged = !view.IsEditorOpen && math.Channels is [{ Formula: "AI0 + AI1" }];

        where.Add(ClickShown(main, "Change M1"));
        where.Add(ClickShown(main, "MathDelete"));
        var isAsking = view.IsEditorOpen && math is { IsAskingDelete: true, Channels.Count: 1 };
        where.Add(ClickShown(main, "MathDelete"));
        var isDeleted = !view.IsEditorOpen && math.Channels.Count == 0;

        where.Add(ClickShown(main, "AddMathChannel"));
        math.EditFormula = "AI0 - AI1";
        where.Add(ClickShown(main, "MathSave"));
        Step(1, "LAB-LOOK", "math-buttons", isSaved && isFilled && isChanged && isAsking && isDeleted && math.Channels.Count == 1,
            $"saved {isSaved}, editor filled {isFilled}, changed {isChanged}, asked {isAsking}, deleted {isDeleted}; {string.Join("; ", where)}", null, 0);
    }

    /// <summary>Clicks the button with this automation id or name.</summary>
    private static string ClickShown(Window main, string idOrName)
    {
        PumpFor(TimeSpan.FromMilliseconds(300));
        var button = main.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible
            && (AutomationProperties.GetAutomationId(b) == idOrName || AutomationProperties.GetName(b) == idOrName));
        return button is null ? $"{idOrName} not shown" : $"{idOrName} {Click(main, button)}";
    }

    private static Visual? EditorOf(MathChannelsView view) => view.IsEditorOpen ? view.EditorContent : null;

    /// <summary>Whether the panel, each of its buttons and each of its texts is inside the window and in the panel.</summary>
    private static bool FitsInWindow(Window main, out string message) => FitsInWindow<LabPanel>(main, out message);

    private static bool FitsInWindow<TPanel>(Window main, out string message) where TPanel : DockedPanel
    {
        var panel = main.GetVisualDescendants().OfType<TPanel>().First();
        var window = new Rect(main.Bounds.Size);
        // What is outside of the panel is cut off, also when the window is wider. A list that scrolls can be longer.
        var room = window.Intersect(new Rect(panel.Bounds.Size).TransformToAABB(panel.TransformToVisual(main)!.Value));
        // What scrolls up and down can go on below the window, but not beside it.
        var page = new Rect(window.X, -10_000, window.Width, 20_000);
        var outside = panel.GetVisualDescendants().OfType<Control>().Prepend(panel)
            .Where(c => c.IsEffectivelyVisible && c is TextBlock or Button or ComboBox or RadioButton or LabPlot or DockedPanel)
            .Where(c => c.FindAncestorOfType<BetaMark>() is null)
            .Where(c => c.Bounds.Width > 0 && c.TransformToVisual(main) is { } place
                && !(c.FindAncestorOfType<ScrollViewer>() is { } scroll ? scroll.Extent.Height > scroll.Viewport.Height + 1 ? page : window : room).Inflate(0.5).Contains(new Rect(c.Bounds.Size).TransformToAABB(place)))
            .Select(c => c is TextBlock text ? $"\"{text.Text}\"" : c.GetType().Name).ToList();
        message = $"panel {panel.Bounds.Width:F0} x {panel.Bounds.Height:F0} in a window of {window.Width:F0} x {window.Height:F0}; outside: {(outside.Count == 0 ? "nothing" : string.Join(", ", outside))}; {BetaMarkOf(panel, out var isMarked)}";
        return outside.Count == 0 && isMarked;
    }

    /// <summary>
    /// The header where its layout changes: at each of these widths of the panel and one pixel below it, with the
    /// longest name of a channel too. The row must fit there with each tool.
    /// </summary>
    private static void CheckHeaderWidths<TPanel>(Window main, string name, string channelBox, Action<string> choose, string[] tools, double[] widths) where TPanel : DockedPanel
    {
        var panel = main.GetVisualDescendants().OfType<TPanel>().First();
        var box = panel.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetAutomationId(c) == channelBox);
        var beside = main.Bounds.Width - panel.Bounds.Width;
        foreach (var tool in tools)
        {
            choose(tool);
            PumpFor(TimeSpan.FromSeconds(1));
            var bad = new List<string>();
            // The longest name of a setting there too, whatever it is now.
            var settings = panel.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("settingName")).ToList();
            foreach (var text in settings) { text.MinWidth = text.MaxWidth; }
            foreach (var width in widths.SelectMany(w => new[] { w - 1, w }))
            {
                foreach (var isLongName in new[] { false, true })
                {
                    box.MinWidth = 0;
                    main.Width = beside + width;
                    PumpFor(TimeSpan.FromMilliseconds(200));
                    box.MinWidth = isLongName ? box.MaxWidth : 0;
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    if (Math.Abs(panel.Bounds.Width - width) > 0.5) { bad.Add($"the panel is {panel.Bounds.Width:F0} wide, not {width:F0}"); }
                    if (!FitsInWindow<TPanel>(main, out var where)) { bad.Add($"{width:F0}{(isLongName ? " with a long name" : "")}: {where}"); }
                    if (isLongName) { Capture(main, $"{name}-{tool}-{width:F0}"); }
                }
            }

            box.MinWidth = 0;
            foreach (var text in settings) { text.MinWidth = 0; }
            Step(1, "LAB-LOOK", $"{name}-{tool}", bad.Count == 0, bad.Count == 0 ? $"the header fits at {string.Join(", ", widths)} px and one below each" : string.Join(" | ", bad), null, 0);
        }
    }

    /// <summary>The lab says that it is a beta version: one mark, in the view (which cuts off the rest), which covers nothing, and which a screen reader can say.</summary>
    private static string BetaMarkOf(Control view, out bool isRight)
    {
        isRight = false;
        if (view.GetVisualDescendants().OfType<BetaMark>().Where(m => m.IsEffectivelyVisible).ToList() is not [var mark]) { return "not one Beta mark"; }
        var place = PlaceIn(mark);
        var covered = view.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible && (c is TextBlock or ComboBox || c.GetType().Name == "Icon") && !mark.IsVisualAncestorOf(c))
            .Where(c => PlaceIn(c).Deflate(0.5).Intersects(place)).Select(c => c is TextBlock text ? $"\"{text.Text}\"" : c.GetType().Name).ToList();
        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(mark);
        var said = string.Join(" ", peer.GetChildren().Where(c => c.IsContentElement()).Prepend(peer).Select(c => c.GetName()));
        isRight = covered.Count == 0 && said == BetaMark.Meaning && peer.IsContentElement() && new Rect(view.Bounds.Size).Inflate(0.5).Contains(place);
        return $"the Beta mark is {place.Width:F0} x {place.Height:F0} at {place.X:F0}, {place.Y:F0}, covers {(covered.Count == 0 ? "nothing" : string.Join(", ", covered))}, and says \"{said}\"";

        Rect PlaceIn(Visual visual) => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(view)!.Value);
    }

    /// <summary>
    /// Turns the cursors on, drags the second one with the mouse, and reads the numbers. Beside a cursor the
    /// pointer must still reach the plot below.
    /// </summary>
    private static void CheckCursors(Window main, string button, CursorsViewModel cursors, string name)
    {
        Press(main, button);
        PumpUntil(() => cursors.Rows.Count > 0, TimeSpan.FromSeconds(5));
        var overlay = main.GetVisualDescendants().OfType<CursorOverlay>().First(o => o.IsEffectivelyVisible);
        var toWindow = overlay.TransformToVisual(main)!.Value;
        var middle = overlay.Bounds.Height / 2;
        double? placeOfB = null;
        var takes = 0;
        for (var x = 0.0; x < overlay.Bounds.Width; x++)
        {
            if (!overlay.HitTest(new Point(x, middle))) { continue; }
            takes++;
            placeOfB = x;
        }

        var before = cursors.B;
        if (placeOfB is { } edge)
        {
            var from = new Point(edge - 11, middle).Transform(toWindow);
            main.MouseDown(from, MouseButton.Left);
            main.MouseMove(from + new Point(60, 0));
            main.MouseUp(from + new Point(60, 0), MouseButton.Left);
        }

        PumpFor(TimeSpan.FromMilliseconds(400));
        var shot = Capture(main, $"lab-10-{name}");
        Step(1, "LAB-LOOK", name, cursors.B > before && cursors.First is { A: not "—", Mean: not "—" } && takes is > 10 and < 60,
            $"B went from {before:F3} to {cursors.B:F3}; {cursors.DeltaTime}, {cursors.Rate}; {cursors.Rows.Count} lines; the cursors take {takes} px of {overlay.Bounds.Width:F0}", shot, 0);
    }

    /// <summary>
    /// Adds an alarm in the editor, sees its notice on the graph and in the notifications, and closes it.
    /// The third signal goes past its limit 50 times in a second.
    /// </summary>
    private static void CheckAlarms(Window main, DaqifiViewModel shell)
    {
        var alarms = shell.SignalLab!.Alarms;
        var before = shell.NotificationCount;
        Press(main, "AddAlarm");
        PumpFor(TimeSpan.FromMilliseconds(300));
        var view = main.GetVisualDescendants().OfType<AlarmsView>().First();
        alarms.EditSignal = alarms.Signals[1];
        alarms.EditLevel = "high";
        alarms.SaveCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(200));
        var hasRefused = alarms.IsEditorOpen && alarms.HasEditError;
        alarms.EditLevel = "1.95";
        alarms.EditHysteresis = "0.05";
        PumpFor(TimeSpan.FromMilliseconds(200));
        var form = view.OpenEditor is { } editor ? CaptureVisual(editor, "lab-11-alarm-editor") : null;
        alarms.SaveCommand.Execute(null);
        alarms.BeginAdd(alarms.Signals[3]);
        alarms.EditLevel = "0.6";
        alarms.EditKind = AlarmsViewModel.KindChoices[1];
        alarms.SaveCommand.Execute(null);
        var isActive = PumpUntil(() => alarms.IsAnyActive, TimeSpan.FromSeconds(5));
        PumpFor(TimeSpan.FromMilliseconds(500));
        var shot = Capture(main, "lab-11-alarm");
        var title = alarms.Notices.FirstOrDefault()?.Title;
        var isPast = PumpUntil(() => !alarms.IsAnyActive, TimeSpan.FromSeconds(5));
        PumpFor(TimeSpan.FromMilliseconds(200));
        Capture(main, "lab-11-alarm-past");
        Step(1, "LAB-LOOK", "alarm", hasRefused && isActive && isPast && alarms.Notices.Count == 1 && shell.NotificationCount == before + 1,
            $"refused a text as the level: {hasRefused}; \"{title}\", then \"{alarms.Notices.FirstOrDefault()?.Title}\"; {alarms.Notices.Count} notice, {shell.NotificationCount - before} in the bell", shot ?? form, 0);
        CheckAlarmSwitches(main, alarms);
        shell.NotificationList[^1].Dismiss?.Execute(null);
        Pump();
        Step(1, "LAB-LOOK", "alarm-dismiss", !alarms.HasNotices && shell.NotificationCount == before, "closed in the bell: it is gone from the graph too", null, 0);
    }

    /// <summary>The sound and the notification: off at first, on with a click, and off again when the system refuses.</summary>
    private static void CheckAlarmSwitches(Window main, AlarmsViewModel alarms)
    {
        var signaling = alarms.Signaling;
        var wereOff = !signaling.IsSoundOn && !signaling.IsNotificationOn && LookSignaler is { Sounds: 0, Notifications: 0 };
        Press(main, "AlarmSound");
        Press(main, "AlarmNotification");
        var example = LookSignaler.Sounds;
        var hasSignal = PumpUntil(() => LookSignaler is { Sounds: > 1, Notifications: 1 }, TimeSpan.FromSeconds(15));
        Step(1, "LAB-LOOK", "alarm-signals", wereOff && example == 1 && hasSignal,
            $"off at first: {wereOff}; {example} sound when it goes on; then {LookSignaler.Sounds - example} sound and {LookSignaler.Notifications} notification", Capture(main, "lab-15-alarm-signals"), 0);
        LookSignaler.IsAllowed = false;
        Press(main, "AlarmNotification");
        Press(main, "AlarmNotification");
        PumpUntil(() => signaling.HasProblem, TimeSpan.FromSeconds(5));
        Capture(main, "lab-15-alarm-refused");
        (main.Width, main.Height) = (main.MinWidth, main.MinHeight);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var beta = BetaMarkOf(main.GetVisualDescendants().OfType<AlarmsView>().First(), out var isMarked);
        var betaOfMath = BetaMarkOf(main.GetVisualDescendants().OfType<MathChannelsView>().First(), out var isMathMarked);
        var sideWidth = main.GetVisualDescendants().OfType<AlarmsView>().First().Bounds.Width;
        Step(1, "LAB-LOOK", "side-panel-beta", isMarked && isMathMarked && sideWidth <= 180, $"{sideWidth:F0} wide; alarms: {beta}; math: {betaOfMath}", null, 0);
        Step(1, "LAB-LOOK", "alarm-refused", !signaling.IsNotificationOn && signaling.HasProblem, signaling.Problem, Capture(main, "lab-15-alarm-refused-smallest"), 0);
        (main.Width, main.Height) = (1440, 900);
        LookSignaler.IsAllowed = true;
        TurnSignalsOff(signaling);
        PumpFor(TimeSpan.FromMilliseconds(300));
    }

    private static void CheckAlarmSwitchesOnPhone(Window host, MobileShellView view, Window form, AlarmsViewModel alarms)
    {
        var signaling = alarms.Signaling;
        TurnSignalsOff(signaling);
        LookSignaler.IsAllowed = false;
        signaling.ToggleNotificationCommand.Execute(null);
        PumpUntil(() => signaling.HasProblem, TimeSpan.FromSeconds(5));
        PumpFor(TimeSpan.FromMilliseconds(200));
        Capture(form, "lab-phone-alarm-refused");
        LookSignaler.IsAllowed = true;
        signaling.ToggleNotificationCommand.Execute(null);
        signaling.ToggleSoundCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(200));
        Capture(form, "lab-phone-alarm-signals");
        form.Close();

        // The flyout itself, with a long list, also where the phone has the least height.
        for (var i = 0; i < 5; i++)
        {
            alarms.BeginAdd(alarms.Signals[1]);
            alarms.EditLevel = "90";
            alarms.SaveCommand.Execute(null);
        }

        var bell = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AlarmsPill");
        foreach (var (width, height, name) in new[] { (384, 800, "upright"), (820, 360, "side"), (320, 568, "small") })
        {
            (host.Width, host.Height) = (width, height);
            PumpFor(TimeSpan.FromMilliseconds(300));
            bell.Flyout!.ShowAt(bell);
            PumpFor(TimeSpan.FromMilliseconds(400));
            var content = (Control)((Flyout)bell.Flyout).Content!;
            var add = content.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "AddAlarm");
            add.BringIntoView();
            PumpFor(TimeSpan.FromMilliseconds(200));
            var root = TopLevel.GetTopLevel(content)!;
            var place = new Rect(add.Bounds.Size).TransformToAABB(add.TransformToVisual(root)!.Value);
            Step(1, "LAB-LOOK", $"phone-alarm-flyout-{name}", new Rect(root.Bounds.Size).Contains(place),
                $"{width} x {height}: the last button is at {place} of {root.Bounds.Size}", CaptureVisual(content, $"lab-phone-alarm-flyout-{name}"), 0);
            Capture(host, $"lab-phone-alarm-flyout-host-{name}");
            bell.Flyout.Hide();
        }

        while (alarms.Alarms.Count > 1)
        {
            alarms.BeginEditCommand.Execute(alarms.Alarms[^1]);
            alarms.DeleteCommand.Execute(null);
            alarms.DeleteCommand.Execute(null);
        }

        TurnSignalsOff(signaling);
        (LookSignaler.Sounds, LookSignaler.Notifications) = (0, 0);
    }

    private static void TurnSignalsOff(AlarmSignalsViewModel signaling)
    {
        if (signaling.IsSoundOn) { signaling.ToggleSoundCommand.Execute(null); }
        if (signaling.IsNotificationOn) { signaling.ToggleNotificationCommand.Execute(null); }
    }

    /// <summary>The cursors on a recording: exact numbers, for the long one after a read of all its samples.</summary>
    private static void CheckLoggedCursors(Window main, DaqifiViewModel shell)
    {
        main.Width = 1440;
        main.Height = 900;
        shell.SelectedIndex = LoggedDataTabIndex;
        foreach (var id in new[] { 1, 2 })
        {
            var opening = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(shell.LoggedData.LoggingSessions.First(s => s.ID == id));
            PumpUntil(() => opening.IsCompleted && !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(60));
            PumpFor(TimeSpan.FromMilliseconds(500));
            CheckCursors(main, "LoggedCursorsButton", shell.DbLogger.Cursors, id == 1 ? "logged-cursors" : "logged-cursors-long");
            var cursors = shell.DbLogger.Cursors;
            var wall = Stopwatch.StartNew();
            var isRead = PumpUntil(() => !cursors.IsReading, TimeSpan.FromSeconds(20));
            // The same numbers again, from the signals that made the recording.
            var (from, to) = ((int)Math.Round(Math.Min(cursors.A, cursors.B)), (int)Math.Round(Math.Max(cursors.A, cursors.B)));
            var isRight = cursors.Rows.Count == 3;
            for (var c = 0; c < cursors.Rows.Count; c++)
            {
                double[] all = [.. Enumerable.Range(from, to - from + 1).Select(n => LookValue(c, n))];
                isRight &= cursors.Rows[c].Mean == LabFormat.Value(all.Average(), "V")
                    && cursors.Rows[c].Rms == LabFormat.Value(Math.Sqrt(all.Average(v => v * v)), "V")
                    && cursors.Rows[c].PeakToPeak == LabFormat.Value(all.Max() - all.Min(), "V");
            }

            Step(1, "LAB-LOOK", $"session-{id}-exact", isRead && isRight,
                $"{to - from + 1} samples of {cursors.Rows.Count} lines, {wall.ElapsedMilliseconds} ms after the picture: mean {cursors.First?.Mean}, RMS {cursors.First?.Rms}; {cursors.First?.Hint.ReplaceLineEndings(" ")}",
                Capture(main, $"lab-10-exact-{id}"), 0);
            CheckRecordedLab(main, shell, id);
            shell.DbLogger.Cursors.IsOn = false;
            shell.DbLogger.Lab.IsOpen = false;
        }

        shell.SelectedIndex = LiveGraphTabIndex;
        Pump();
    }

    /// <summary>In the window of the first start the list of peaks has too little room. It printed over THD and SNR.</summary>
    private static void CheckPeaksInFirstWindow(Window main, int id)
    {
        var (width, height) = (main.Width, main.Height);
        (main.Width, main.Height) = (1120, 720);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var shot = Capture(main, $"lab-12-recorded-first-window-{id}");
        var purity = new[] { "SpectrumThd", "SpectrumSnr" }.Select(name => ShownAt(main.GetVisualDescendants().OfType<TextBlock>()
            .First(t => t.IsEffectivelyVisible && AutomationProperties.GetAutomationId(t) == name))).ToList();
        var peaks = main.GetVisualDescendants().OfType<ItemsControl>()
            .First(list => list.IsEffectivelyVisible && AutomationProperties.GetName(list) == "Largest peaks")
            .GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(ShownAt).ToList();
        var bottom = peaks.Max(p => p.Bottom);
        var bar = main.GetVisualDescendants().OfType<ScrollViewer>()
            .First(s => s.IsEffectivelyVisible && AutomationProperties.GetAutomationId(s) == "SpectrumPeakScroll")
            .GetVisualDescendants().OfType<ScrollBar>().Where(b => b.IsEffectivelyVisible && b.Orientation == Orientation.Vertical).Select(ShownAt).FirstOrDefault();
        var right = peaks.Max(p => p.Right);
        Step(1, "LAB-LOOK", $"recorded-first-window-{id}", purity.All(p => p.Height > 0 && p.Top >= bottom) && bar.Width > 0 && bar.Left >= right,
            $"{peaks.Count} texts of peaks end at {bottom:F0}; THD is at {purity[0].Top:F0}, SNR at {purity[1].Top:F0}; "
            + $"the texts reach {right:F0}, the scroll bar goes from {bar.Left:F0} to {bar.Right:F0}", shot, 0);
        (main.Width, main.Height) = (width, height);
        PumpFor(TimeSpan.FromMilliseconds(300));

        static Rect ShownAt(Visual visual) => visual.GetTransformedBounds() is { } at ? at.Bounds.TransformToAABB(at.Transform).Intersect(at.Clip) : default;
    }

    /// <summary>The spectrum and the histogram of a recording: of what is between the cursors, then of all of it.</summary>
    private static void CheckRecordedLab(Window main, DaqifiViewModel shell, int id)
    {
        var lab = shell.DbLogger.Lab;
        var clock = Stopwatch.StartNew();
        Press(main, "RecordedLabButton");
        var isDone = PumpUntil(() => lab.Spectrum.HasResult && !lab.IsBusy, TimeSpan.FromSeconds(30));
        var between = (lab.Range, clock.ElapsedMilliseconds);
        PumpFor(TimeSpan.FromMilliseconds(300));
        Capture(main, $"lab-12-recorded-cursors-{id}");
        shell.DbLogger.Cursors.IsOn = false;
        clock.Restart();
        PumpFor(TimeSpan.FromMilliseconds(30));
        isDone &= PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        var whole = (lab.Range, clock.ElapsedMilliseconds);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var shot = Capture(main, $"lab-12-recorded-spectrum-{id}");
        var expected = shell.DbLogger.CurrentSessionSampleCount / 3;
        var peak = lab.Spectrum.Peaks.FirstOrDefault()?.Frequency ?? "";
        Step(1, "LAB-LOOK", $"recorded-spectrum-{id}", isDone && whole.Range.StartsWith(expected.ToString("N0"), StringComparison.Ordinal) && peak.StartsWith("29.5", StringComparison.Ordinal),
            $"between the cursors {between.Range} in {between.ElapsedMilliseconds} ms; all {whole.Range} in {whole.ElapsedMilliseconds} ms; the largest peak is at {peak}", shot, 0);
        CheckPeaksInFirstWindow(main, id);
        clock.Restart();
        Press(main, "RecordedLabPanelOverTime");
        isDone = PumpUntil(() => lab.Spectrum.OverTime is not null && !lab.IsBusy, TimeSpan.FromSeconds(30));
        var elapsed = clock.ElapsedMilliseconds;
        PumpFor(TimeSpan.FromMilliseconds(300));
        shot = Capture(main, $"lab-17-recorded-over-time-{id}");
        Step(1, "LAB-LOOK", $"recorded-over-time-{id}", isDone && lab.Spectrum.IsOverTime, $"{whole.Range} in {elapsed} ms", shot, 0);
        lab.Spectrum.IsDecibelCurve = true;
        lab.IsBands = true;
        isDone = PumpUntil(() => lab.Bands.HasRows && !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        shot = Capture(main, $"lab-19-recorded-bands-{id}");
        // The pump turns at 29.5 Hz.
        Step(1, "LAB-LOOK", $"recorded-bands-{id}", isDone && lab.Bands.Selected?.Name.StartsWith("31", StringComparison.Ordinal) == true,
            $"{lab.Bands.Rows.Count} bands; the most is in {lab.Bands.Selected}", shot, 0);
        lab.IsPeaks = true;
        isDone = PumpUntil(() => lab.Peaks.HasRows && !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        shot = Capture(main, $"lab-20-recorded-peaks-{id}");
        Step(1, "LAB-LOOK", $"recorded-peaks-{id}", isDone && lab.Peaks.Rows[0].Frequency.StartsWith("29.5", StringComparison.Ordinal),
            $"{lab.Peaks.Rows.Count} peaks; the strongest is {lab.Peaks.Rows[0]}", shot, 0);
        lab.IsHistogram = true;
        isDone = PumpUntil(() => lab.Histogram.HasResult && !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        shot = Capture(main, $"lab-12-recorded-histogram-{id}");
        Step(1, "LAB-LOOK", $"recorded-histogram-{id}", isDone && lab.Histogram.Count == expected.ToString("N0"),
            $"{lab.Histogram.Count} samples, mean {lab.Histogram.Mean}, RMS {lab.Histogram.Rms}", shot, 0);
        CheckRecordedTriggers(main, lab, id, expected);
        CheckRecordedLimits(main, lab, id, expected);
        CheckRecordedTest(main, lab, id, expected);
        lab.IsSpectrum = true;
        PumpFor(TimeSpan.FromMilliseconds(300));
        if (id != 1) { return; }
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        PumpFor(TimeSpan.FromMilliseconds(400));
        lab.IsCapture = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(400));
        Step(1, "LAB-LOOK", "recorded-triggers-smallest", FitsInWindow<RecordedLabPanel>(main, out var triggerFit), triggerFit,
            Capture(main, "lab-14-recorded-triggers-smallest"), 0);
        lab.IsLimits = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(400));
        Step(1, "LAB-LOOK", "recorded-limits-smallest", FitsInWindow<RecordedLabPanel>(main, out var limitFit), limitFit,
            Capture(main, "lab-16-recorded-limits-smallest"), 0);
        lab.IsTest = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(400));
        Step(1, "LAB-LOOK", "recorded-test-smallest", FitsInWindow<RecordedLabPanel>(main, out var testFit), testFit,
            Capture(main, "lab-18-recorded-test-smallest"), 0);
        lab.IsSpectrum = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(400));
        shot = Capture(main, "lab-12-recorded-smallest");
        shell.DbLogger.Lab.Warning = "This is only the first 1048.6 s of the part. Zoom in on the rest to include it.";
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "LAB-LOOK", "recorded-warning", FitsInWindow<RecordedLabPanel>(main, out var warningFit), warningFit, Capture(main, "lab-14-recorded-warning"), 0);
        shell.DbLogger.Lab.Warning = string.Empty;
        Step(1, "LAB-LOOK", "recorded-smallest", FitsInWindow<RecordedLabPanel>(main, out var fit), fit, shot, 0);
        CheckHeaderWidths<RecordedLabPanel>(main, "recorded-header", "RecordedLabSignal", tool =>
            {
                // Not the buttons: the smallest panel has a list in their place.
                (lab.IsCapture, lab.IsLimits, lab.IsTest, lab.IsHistogram, lab.IsBands, lab.IsPeaks, lab.IsSpectrum) = (tool == "Capture", tool == "Limits", tool == "Test", tool == "Histogram", tool == "Bands", tool == "Peaks", tool == "Spectrum");
                PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
            }, ["Capture", "Limits", "Test", "Histogram", "Bands", "Peaks", "Spectrum"],
            [RecordedLabPanel.WidthForNames, RecordedLabPanel.WidthForBeta, RecordedLabPanel.WidthForReadouts, RecordedLabPanel.WidthForLevels, RecordedLabPanel.WidthForBin]);
        main.Width = 1440;
        main.Height = 900;
        PumpFor(TimeSpan.FromMilliseconds(300));
    }

    /// <summary>Each cycle of the pump is a trigger. The step goes to the next one, and the plot shows where that is.</summary>
    private static void CheckRecordedTriggers(Window main, RecordedLabViewModel lab, int id, long samples)
    {
        var clock = Stopwatch.StartNew();
        lab.IsCapture = true;
        var isDone = PumpUntil(() => lab.Capture.HasResult && !lab.IsBusy, TimeSpan.FromSeconds(30));
        var search = clock.ElapsedMilliseconds;
        for (var n = 0; n < 9; n++) { Press(main, "NextTrigger"); }
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        clock.Restart();
        Press(main, "NextTrigger");
        isDone &= PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        var step = clock.ElapsedMilliseconds;
        PumpFor(TimeSpan.FromMilliseconds(300));
        var shot = Capture(main, $"lab-14-recorded-triggers-{id}");
        // The pump turns at 29.5 Hz.
        var expected = samples / (double)LabRateHz * 29.5;
        var count = double.Parse(lab.TriggerPosition.Split('/')[^1], System.Globalization.NumberStyles.Number);
        Step(1, "LAB-LOOK", $"recorded-triggers-{id}",
            isDone && lab.TriggerPosition.StartsWith("11 /", StringComparison.Ordinal) && Math.Abs(count - expected) <= 2 && double.IsFinite(lab.MarkerAt),
            $"{lab.TriggerPosition} of about {expected:F0}; the search took {search} ms and a step {step} ms", shot, 0);
    }

    /// <summary>Each cycle of the pump goes past a limit near its top. The plot shows the time of the row that the user selects.</summary>
    private static void CheckRecordedLimits(Window main, RecordedLabViewModel lab, int id, long samples)
    {
        lab.IsLimits = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        Capture(main, $"lab-16-recorded-limits-empty-{id}");
        var clock = Stopwatch.StartNew();
        TypeAndEnter(main, "Level of the limit", "3.3");
        TypeAndEnter(main, "Hysteresis of the limit", "0.2");
        var isDone = PumpUntil(() => lab.Limits.HasRows && !lab.IsBusy, TimeSpan.FromSeconds(30));
        var search = clock.ElapsedMilliseconds;
        // A text that is no number changes nothing, so it must not stay in the box.
        var (level, shown) = (lab.Limits.Level, TypeAndEnter(main, "Level of the limit", "3.3.3"));
        Step(1, "LAB-LOOK", $"limit-no-number-{id}", shown == "3.3" && lab.Limits.Level == level, $"the box shows '{shown}' after '3.3.3'", null, 0);
        lab.Limits.Selected = lab.Limits.Rows.ElementAtOrDefault(3);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var shot = Capture(main, $"lab-16-recorded-limits-{id}");
        var expected = samples / (double)LabRateHz * 29.5;
        var count = lab.Limits.HasRows ? double.Parse(lab.Limits.Count, System.Globalization.NumberStyles.Number) : 0;
        Step(1, "LAB-LOOK", $"recorded-limits-{id}", isDone && Math.Abs(count - expected) <= 2 && lab.MarkerTo > lab.MarkerAt,
            $"{lab.Limits.Count} of about {expected:F0}, {lab.Limits.Total} in all, {lab.Limits.Farthest}; the search took {search} ms", shot, 0);
    }

    /// <summary>A test with two channels: one passes and one does not. The report has both.</summary>
    private static void CheckRecordedTest(Window main, RecordedLabViewModel lab, int id, long samples)
    {
        lab.IsTest = true;
        PumpUntil(() => !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        Capture(main, $"lab-18-recorded-test-start-{id}");
        var clock = Stopwatch.StartNew();
        if (lab.Test.Rows.Count == 0)
        {
            foreach (var (signal, low, high) in new[] { ("AI0", "0.5", "3.3"), ("AI2", "3", "4") })
            {
                lab.SelectedSignal = lab.Signals.Single(s => s.Name == signal);
                Pump();
                Press(main, "AddTestLimit");
                PumpFor(TimeSpan.FromMilliseconds(100));
                TypeAndEnter(main, $"Lowest value of {signal}", low);
                TypeAndEnter(main, $"Highest value of {signal}", high);
            }

            TypeAndEnter(main, "Name of the test", "Pump acceptance");
            // This box has no number, so Enter does not apply it: leaving it does.
            main.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Highest value of AI2").Focus();
        }

        var isDone = PumpUntil(() => lab.Test.HasVerdict && !lab.IsBusy, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        var elapsed = clock.ElapsedMilliseconds;
        lab.Test.Rows[0].ShowFirstCommand.Execute(null);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var shot = Capture(main, $"lab-18-recorded-test-{id}");
        Step(1, "LAB-LOOK", $"recorded-test-{id}",
            isDone && lab.Test is { VerdictText: "FAIL", Name: "Pump acceptance" } && lab.Test.Rows[0].IsFail && lab.Test.Rows[1].IsPass && double.IsFinite(lab.MarkerAt),
            $"{lab.Test.Summary} {lab.Test.Rows[0].Detail} {samples:N0} samples of each channel in {elapsed} ms", shot, 0);
        CheckHalfWrittenLimit(main, lab, id);
        CheckSavedNoteIsInView(main, lab, id);
        lab.SelectedSignal = lab.Signals[0];
    }

    /// <summary>The note that says where the report is came below the visible part of the panel, so a save seemed to do nothing.</summary>
    private static void CheckSavedNoteIsInView(Window main, RecordedLabViewModel lab, int id)
    {
        var save = main.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "SaveTestReport");
        save.BringIntoView();
        PumpFor(TimeSpan.FromMilliseconds(100));
        // The save itself opens a window of the system.
        typeof(TestViewModel).GetProperty(nameof(TestViewModel.Saved))!.SetValue(lab.Test, "Saved in Reports: Pump acceptance.pdf");
        PumpFor(TimeSpan.FromMilliseconds(300));
        var note = main.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == "TestReportSaved");
        var scroll = note.FindAncestorOfType<ScrollViewer>()!;
        var top = note.TranslatePoint(default, scroll)!.Value.Y;
        Step(1, "LAB-LOOK", $"recorded-test-saved-{id}", note.IsEffectivelyVisible && top >= 0 && top + note.Bounds.Height <= scroll.Bounds.Height + 0.5,
            $"the note is at {top:F0} to {top + note.Bounds.Height:F0} px of {scroll.Bounds.Height:F0} px", Capture(main, $"lab-18-recorded-test-saved-{id}"), 0);
    }

    /// <summary>Beside a limit that the user is still writing there was the PASS of the old one, until the focus left the box.</summary>
    private static void CheckHalfWrittenLimit(Window main, RecordedLabViewModel lab, int id)
    {
        var box = main.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Highest value of AI2");
        var save = main.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "SaveTestReport");
        var row = lab.Test.Rows[1];
        box.Focus();
        box.SelectAll();
        Pump();
        main.KeyTextInput("3.3");
        Pump();
        var (written, verdict, ofRow, canSave) = (box.Text, lab.Test.VerdictText, row.VerdictText, save.IsEffectivelyEnabled);
        var shot = Capture(main, $"lab-18-recorded-test-typing-{id}");
        main.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
        main.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
        PumpUntil(() => lab.Test.HasVerdict && !lab.IsBusy, TimeSpan.FromSeconds(30));
        var after = row.VerdictText;
        TypeAndEnter(main, "Highest value of AI2", "4");
        PumpUntil(() => lab.Test.HasVerdict && !lab.IsBusy, TimeSpan.FromSeconds(30));
        // The same number in other digits. The limit does not change, but the writing ends.
        TypeAndEnter(main, "Highest value of AI2", "4.0");
        Step(1, "LAB-LOOK", $"recorded-test-typing-{id}",
            (written, verdict, ofRow, canSave) == ("3.3", "NOT CHECKED", string.Empty, false) && after == "FAIL" && row.IsPass && lab.Test.IsFail,
            $"with \"{written}\" in the box: {verdict}, the row says \"{ofRow}\", save is {(canSave ? "on" : "off")}; after Tab the row says {after}, and with the old limit {row.VerdictText}",
            shot, 0);
    }

    /// <summary>What a person does: a tap on the box, the number in place of the old one, and Enter. The focus stays in the box.</summary>
    /// <returns>What the box shows then.</returns>
    private static string? TypeAndEnter(Window window, string box, string text)
    {
        var target = window.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == box);
        target.Focus();
        target.SelectAll();
        Pump();
        window.KeyTextInput(text);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Pump();
        return target.Text;
    }

    /// <summary>The height of a row of each list that opens.</summary>
    private static List<double> RowsOfTheLists(Window window)
    {
        var rows = new List<double>();
        foreach (var list in window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible).ToList())
        {
            list.IsDropDownOpen = true;
            PumpFor(TimeSpan.FromMilliseconds(200));
            rows.Add(list.ContainerFromIndex(0)?.Bounds.Height ?? 0);
            list.IsDropDownOpen = false;
            Pump();
        }

        return rows;
    }

    /// <summary>The same in the session viewer of the phone. The lab takes the place of the plot.</summary>
    private static void CheckRecordedLabOnPhone(IEnumerable<LoggingSession> sessions)
    {
        var viewer = new LoggedSessionsMobileViewModel();
        var view = new LoggedSessionsMobileView { DataContext = viewer };
        var host = new Window { Width = 384, Height = 700, Content = view };
        host.Show();
        foreach (var session in sessions.OrderBy(s => s.ID).ToList())
        {
            var opening = viewer.ViewSessionCommand.ExecuteAsync(session);
            PumpUntil(() => opening.IsCompleted, TimeSpan.FromSeconds(60));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(host, $"lab-phone-recorded-plot-{session.ID}");
            Press(host, "ViewerLabButton");
            var isDone = PumpUntil(() => viewer.Lab.Spectrum.HasResult && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            var shot = Capture(host, $"lab-phone-recorded-spectrum-{session.ID}");
            var expected = (session.SampleCount ?? 0) / 3;
            var range = viewer.Lab.Range;
            var isWhole = range.StartsWith(expected.ToString("N0"), StringComparison.Ordinal);
            var peak = viewer.Lab.Spectrum.Peaks.FirstOrDefault()?.Frequency ?? "";
            viewer.Lab.Spectrum.NextViewCommand.Execute(null);
            viewer.Lab.Spectrum.NextViewCommand.Execute(null);
            isDone &= PumpUntil(() => viewer.Lab.Spectrum.OverTime is not null && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(host, $"lab-phone-recorded-over-time-{session.ID}");
            viewer.Lab.Spectrum.NextViewCommand.Execute(null);
            viewer.Lab.IsHistogram = true;
            isDone &= PumpUntil(() => viewer.Lab.Histogram.HasResult && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(host, $"lab-phone-recorded-histogram-{session.ID}");
            viewer.Lab.IsCapture = true;
            isDone &= PumpUntil(() => viewer.Lab.Capture.HasResult && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(host, $"lab-phone-recorded-triggers-{session.ID}");
            viewer.Lab.IsLimits = true;
            PumpFor(TimeSpan.FromMilliseconds(300));
            if (viewer.Lab.Limits.LevelText.Length == 0) { TypeAndEnter(host, "Level of the limit", "3.3"); }
            isDone &= PumpUntil(() => viewer.Lab.Limits.HasRows && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            Capture(host, $"lab-phone-recorded-limits-{session.ID}");
            var row = host.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.DataContext is LimitRow).Bounds.Height;
            Step(1, "LAB-LOOK", $"phone-recorded-limits-{session.ID}", isDone && row >= 44, $"a row is {row:F0} high", null, 0);
            CheckPhoneLimitBoxes(host, view, viewer, session.ID);
            var rows = RowsOfTheLists(host);
            Step(1, "LAB-LOOK", $"phone-recorded-lists-{session.ID}", rows.Count > 1 && rows.All(h => h >= 44),
                $"the rows of the {rows.Count} lists are {string.Join(", ", rows)} high", null, 0);
            viewer.Lab.Limits.Selected = viewer.Lab.Limits.Rows[^1];
            PumpFor(TimeSpan.FromMilliseconds(200));
            Capture(host, $"lab-phone-recorded-limits-selected-{session.ID}");
            Press(host, "LabShowOnPlot");
            PumpFor(TimeSpan.FromMilliseconds(400));
            var marker = host.GetVisualDescendants().OfType<PlotMarker>().Single();
            Step(1, "LAB-LOOK", $"phone-recorded-mark-{session.ID}", !viewer.Lab.IsOpen && marker.IsEffectivelyVisible && double.IsFinite(marker.At),
                $"the mark is at {marker.At:F0} ms", Capture(host, $"lab-phone-recorded-mark-{session.ID}"), 0);
            Press(host, "ViewerLabButton");
            viewer.Lab.IsTest = true;
            var isTested = PumpUntil(() => viewer.Lab.Test.HasVerdict && !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(300));
            var small = host.GetVisualDescendants().OfType<TestView>().Single().GetVisualDescendants().OfType<Control>()
                .Where(c => c is Button or TextBox or ComboBox).Where(c => c.IsEffectivelyVisible && c.TemplatedParent is null && c.Bounds.Height < 44).ToArray();
            Step(1, "LAB-LOOK", $"phone-recorded-test-{session.ID}", isTested && viewer.Lab.Test.IsFail && small.Length == 0,
                $"{viewer.Lab.Test.Summary} Targets that are too small: {small.Length}", Capture(host, $"lab-phone-recorded-test-{session.ID}"), 0);
            viewer.Lab.IsSpectrum = true;
            Step(1, "LAB-LOOK", $"phone-recorded-{session.ID}", isDone && isWhole && peak.StartsWith("29.5", StringComparison.Ordinal),
                $"{range}; the largest peak is at {peak}", shot, 0);
        }

        (host.Width, host.Height) = (740, 340);
        PumpFor(TimeSpan.FromMilliseconds(400));
        Capture(host, "lab-phone-recorded-side");
        viewer.Lab.Warning = "This is only the first 1048.6 s of the part. Zoom in on the rest to include it.";
        foreach (var (width, height) in new[] { (740, 340), (384, 800), (320, 568) })
        {
            foreach (var tool in Enum.GetValues<RecordedTool>())
            {
                (host.Width, host.Height) = (width, height);
                viewer.Lab.Tool = tool;
                PumpUntil(() => !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
                // The result of the computation takes the text away.
                viewer.Lab.Warning = "This is only the first 1048.6 s of the part. Zoom in on the rest to include it.";
                PumpFor(TimeSpan.FromMilliseconds(400));
                var text = host.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == "RecordedLabWarning");
                var place = new Rect(text.Bounds.Size).TransformToAABB(text.TransformToVisual(host)!.Value);
                // The limits have a table in place of a plot.
                Control plot = tool == RecordedTool.Test
                    ? host.GetVisualDescendants().OfType<TestView>().Single()
                    : tool == RecordedTool.Limits
                    ? host.GetVisualDescendants().OfType<ListBox>().First(l => AutomationProperties.GetAutomationId(l) == "LimitRows")
                    : host.GetVisualDescendants().OfType<LabPlot>().First(p => p.IsEffectivelyVisible);
                var beta = BetaMarkOf(host.GetVisualDescendants().OfType<RecordedLabPhoneView>().Single(), out var isMarked);
                Step(1, "LAB-LOOK", $"phone-recorded-warning-{width}x{height}-{tool}",
                    isMarked && text.IsEffectivelyVisible && new Rect(host.Bounds.Size).Contains(place) && plot.Bounds.Height >= 80,
                    $"the text is {place.Width:F0} x {place.Height:F0}, the plot is {plot.Bounds.Height:F0} high; {beta}",
                    Capture(host, $"lab-phone-recorded-warning-{width}x{height}-{tool}"), 0);
            }
        }

        // A recording of 16 channels, in what the bars of the app leave of a phone of 384 x 800 and of 740 x 360. The
        // chips, the measurements and the notice took all but 40 px.
        var chips = viewer.ViewerChannels.ToList();
        for (var i = chips.Count; i < 16; i++) { viewer.ViewerChannels.Add(chips[i % chips.Count]); }
        viewer.Lab.Tool = RecordedTool.Capture;
        foreach (var (width, height) in new[] { (384, 560), (740, 300) })
        {
            (host.Width, host.Height) = (width, height);
            PumpUntil(() => !viewer.Lab.IsBusy, TimeSpan.FromSeconds(30));
            viewer.Lab.Warning = "Only the first 100,000 triggers. Zoom in on the rest.";
            PumpFor(TimeSpan.FromMilliseconds(400));
            var plot = host.GetVisualDescendants().OfType<LabPlot>().First(p => p.IsEffectivelyVisible);
            Step(1, "LAB-LOOK", $"phone-recorded-16-channels-{width}x{height}", plot.Bounds.Height >= 90, $"the plot is {plot.Bounds.Height:F0} high",
                Capture(host, $"lab-phone-recorded-16-channels-{width}x{height}"), 0);
        }

        while (viewer.ViewerChannels.Count > chips.Count) { viewer.ViewerChannels.RemoveAt(chips.Count); }

        viewer.CloseViewerCommand.Execute(null);
        Pump();
        Step(1, "LAB-LOOK", "phone-recorded-close", !viewer.Lab.IsOpen && !viewer.Lab.HasSignal, "to close the viewer closes the lab", null, 0);
        host.Close();
    }

    /// <summary>The longest capture of 16 channels: the most that one picture has to draw.</summary>
    private static void CheckLongestCapture()
    {
        const int Samples = 20_000;
        double[] seconds = [.. Enumerable.Range(0, Samples).Select(n => (n - 5000) / 1000.0)];
        var traces = Enumerable.Range(0, 16).Select(channel => new CaptureTrace(new SignalKey("SN", $"AI{channel}"), seconds,
            [.. seconds.Select(t => Math.Sin(t * (20 + channel * 40)) + channel * 0.1)])).ToList();
        var plot = new CapturePlot { Unit = "V", Capture = new Capture(traces[0].Signal, 0, true, 0, 0.1, traces) };
        var window = new Window { Width = 1200, Height = 300, Content = plot };
        window.Show();
        var times = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            plot.InvalidateVisual();
            PumpFor(TimeSpan.FromMilliseconds(20));
            times.Add(plot.LastRenderMs);
        }

        window.Close();
        times.Sort();
        Step(1, "LAB-LOOK", "longest-capture", times[10] < 8, $"16 x {Samples} samples: a picture takes {times[10]:F2} ms (median)", null, 0);
    }
}
