using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Views;

// --scripted signal-lab-link: no board. The app connects by IP to the SimulatedBoard, which runs in this process, so the
// samples come through the real link and the real decoder. It shows what a property of the board does to the lab.

internal static partial class HeadlessBench
{
    /// <summary>The port that the app uses for an address with no port.</summary>
    private const int BoardPort = 9760;

    private static void RunSignalLabLinkRow(Window main, DaqifiViewModel shell)
    {
        var lab = shell.SignalLab ?? throw new InvalidOperationException("the shell has no signal lab");
        var behaviour = new SimulatedBoard.Behaviour(SameHz: 50);
        using var listener = new TcpListener(IPAddress.Loopback, BoardPort);
        listener.Start();
        new Thread(() => SimulatedBoard.Serve(listener, () => behaviour, static _ => { })) { IsBackground = true, Name = "simulated boards" }.Start();
        try
        {
            var device = ConnectSimulated(shell);
            device.StreamingFrequency = LabRateHz;
            using (var pane = new ChannelsPaneViewModel())
            {
                Pump();
                foreach (var channel in device.DataChannels.Where(c => c.PhysicalName is "AI0" or "AI4" or "AI8").ToArray())
                {
                    pane.ToggleChannelCommand.Execute(FindTile(pane, channel));
                }

                Pump();
            }

            shell.SelectedIndex = LiveGraphTabIndex;
            shell.Plotter.TimeWindow = shell.Plotter.TimeWindows.First(w => w.Seconds == 5);
            foreach (var formula in (string[])["AI0 - AI4", "AI4 - AI8"])
            {
                lab.Math.BeginAdd();
                lab.Math.EditFormula = formula;
                lab.Math.SaveCommand.Execute(null);
            }

            lab.IsOpen = true;
            CheckSampleMoments(main, shell, lab, late => behaviour = behaviour with { IsScanLate = late });
            behaviour = new SimulatedBoard.Behaviour();
            foreach (var rate in (int[])[LabRateHz, 100])
            {
                device.StreamingFrequency = rate;
                foreach (var lost in (double[])[0, 0.1, 1, 5])
                {
                    behaviour = behaviour with { LostPercent = lost };
                    MeasureLostFrames(main, shell, lab, rate, lost);
                }
            }
        }
        finally
        {
            StopAndDisconnect(shell);
            listener.Stop();
        }
    }

    /// <summary>The same sine on three inputs: AI0 is scanned, AI4 and AI8 have a converter each.</summary>
    private static void CheckSampleMoments(Window main, DaqifiViewModel shell, SignalLabViewModel lab, Action<bool> setScanLate)
    {
        foreach (var isLate in (bool[])[false, true])
        {
            setScanLate(isLate);
            StartSimulated(shell);
            var mixed = LargestPeakOf(lab, "M1");
            var shot = Capture(main, isLate ? "link-scan-late" : "link-scan-in-time");
            var onTheTick = LargestPeakOf(lab, "M2");
            // One sample before the tick, and 12 us after it: 2 sin(pi x 50 Hz x 0.988 ms).
            var expected = isLate ? 0.309 : 0;
            Step(1, "LAB-LINK", isLate ? "scan-late" : "scan-in-time", Math.Abs(mixed - expected) < 0.003 && onTheTick < 0.003,
                $"50 Hz of 1 V on AI0, AI4 and AI8 at {LabRateHz} Hz: AI0 - AI4 has {mixed:F4} V, AI4 - AI8 has {onTheTick:F4} V", shot, 0);
            StopSimulated(shell);
        }

        Press(main, "AddMathChannel");
        Pump();
        lab.Math.EditFormula = "AI0 - AI4";
        PumpFor(TimeSpan.FromMilliseconds(300));
        var box = main.GetVisualDescendants().OfType<MathChannelsView>().First();
        var editor = EditorOf(box);
        Step(1, "LAB-LINK", "note", lab.Math.EditTimingNote.StartsWith("AI0 can be one sample older than AI4", StringComparison.Ordinal),
            lab.Math.EditTimingNote, editor is null ? null : CaptureVisual(editor, "link-math-note"), 0);
        box.CloseEditor();
        lab.Tool = LabTool.Spectrum;
        Pump();
        var settings = main.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetAutomationId(b) == "SpectrumSettings");
        var flyout = (Flyout)settings.Flyout!;
        flyout.ShowAt(settings);
        PumpFor(TimeSpan.FromMilliseconds(500));
        var view = (SpectrumSettingsView)flyout.Content!;
        var screen = main.Bounds.Height;
        Step(1, "LAB-LINK", "settings", view.IsEffectivelyVisible && view.Bounds.Height < screen, $"the settings are {view.Bounds.Height:F0} px high in a window of {screen:F0} px",
            CaptureVisual(view, "link-settings"), 0);
        flyout.Hide();
    }

    /// <summary>How often the spectrum gets a new picture while a part of the frames is lost. At 100 Hz it takes six times as long.</summary>
    private static void MeasureLostFrames(Window main, DaqifiViewModel shell, SignalLabViewModel lab, int rate, double lost)
    {
        lab.SelectedSignal = lab.Signals.First(s => s.Name == "AI0");
        StartSimulated(shell);
        var lengths = new List<int>();
        var (clock, last, longest, fresh) = (Stopwatch.StartNew(), 0.0, 0.0, 0.0);
        void Count(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SpectrumViewModel.Frame) || lab.Spectrum.Frame is not { } frame) { return; }
            lengths.Add(2 * (frame.Power.Count - 1));
            Close(clock.Elapsed.TotalSeconds);
        }

        void Close(double now)
        {
            longest = Math.Max(longest, now - last);
            fresh += Math.Min(1, now - last);
            last = now;
        }

        lab.Spectrum.PropertyChanged += Count;
        PumpFor(TimeSpan.FromSeconds(rate < LabRateHz ? 6 * _seconds : _seconds));
        lab.Spectrum.PropertyChanged -= Count;
        var seconds = clock.Elapsed.TotalSeconds;
        Close(seconds);
        lengths.Sort();
        var shot = Capture(main, $"link-lost-{lost.ToString(CultureInfo.InvariantCulture)}-{rate}");
        // The user must see why the frame does not fill, also when there are pictures of short frames.
        var says = lab.Spectrum.IsFilling ? lab.Spectrum.FillText : lab.Spectrum.HasResult ? "" : lab.Spectrum.Message;
        var isRight = lost == 0 ? lengths.Count > 0 && !lab.Spectrum.IsLosingSamples : lab.Spectrum.IsLosingSamples && says.Contains("missing", StringComparison.Ordinal);
        Step(1, "LAB-LINK", $"lost-{lost.ToString(CultureInfo.InvariantCulture)}-at-{rate}", isRight,
            $"{lost} % of the frames lost at {rate} Hz for {seconds:F0} s: {lengths.Count / seconds:F2} pictures/s, a picture of the last second in {fresh / seconds:P0} of the time, " +
            $"the longest wait {longest:F1} s, samples in a frame: median {(lengths.Count == 0 ? 0 : lengths[lengths.Count / 2])}, largest {lengths.LastOrDefault()}, " +
            $"full {(lengths.Count == 0 ? 0 : lengths.Count(n => n == 4096) / (double)lengths.Count):P0}; on screen '{says}'",
            shot, seconds);
        StopSimulated(shell);
    }

    private static IStreamingDevice ConnectSimulated(DaqifiViewModel shell)
    {
        var connecting = new ConnectionDialogViewModel { ManualIpAddress = "127.0.0.1" }.ConnectManualWifiCommand.ExecuteAsync(null);
        return PumpUntil(() => connecting.IsCompleted && shell.ConnectedDevices.Count > 0, TimeSpan.FromSeconds(30))
            ? shell.ConnectedDevices[0]
            : throw new InvalidOperationException("the app did not connect to the simulated board in 30 s");
    }

    private static void StartSimulated(DaqifiViewModel shell)
    {
        shell.StartLiveViewCommand.Execute(null);
        if (!PumpUntil(() => shell.ConnectedDevices[0].DataChannels.Any(c => c.ActiveSample is not null) && LoggingManager.Instance.Active, TimeSpan.FromSeconds(20)))
        {
            throw new InvalidOperationException("no sample came from the simulated board in 20 s");
        }
    }

    private static void StopSimulated(DaqifiViewModel shell)
    {
        shell.IsLogging = false;
        PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(10));
        PumpFor(TimeSpan.FromSeconds(1));
    }

    /// <summary>The height of the largest peak of a full frame, or 0 when there is no peak.</summary>
    private static double LargestPeakOf(SignalLabViewModel lab, string signal)
    {
        lab.Tool = LabTool.Spectrum;
        lab.SelectedSignal = lab.Signals.Single(s => s.Name == signal);
        PumpFor(TimeSpan.FromMilliseconds(300));
        if (!PumpUntil(() => lab.Spectrum is { IsFilling: false, Frame: not null }, TimeSpan.FromSeconds(15)))
        {
            throw new InvalidOperationException($"the spectrum of {signal} is not full after 15 s");
        }

        PumpFor(TimeSpan.FromMilliseconds(500));
        return lab.Spectrum.Frame!.Peaks.Where(p => p.IsMeasured).Select(p => p.Amplitude).DefaultIfEmpty().Max();
    }
}
