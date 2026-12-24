using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Views;
using DesktopApp = Daqifi.Desktop.App;

// --scripted signal-lab: no board. A ScriptedDevice sends 16 channels at 1 kHz from its own thread,
// through the sample path of a real device, and the app records it. The same input is recorded two
// times: with the signal lab closed, and with its spectrum open and a math channel on. The two recordings must be equal, and
// the lab must stay inside the limits of docs/signal-lab.md.

internal static partial class HeadlessBench
{
    private const int LabChannels = 16;
    private const int LabRateHz = 1000;

    /// <summary>The highest rate of the board with all its channels.</summary>
    private const int LabMaximumRateHz = 3518;

    /// <summary>What one run of the load did.</summary>
    private sealed record LabRun(
        long Frames, double Seconds, double LongestPushMs, double RedrawsPerSecond, int SessionId,
        double SpectraPerSecond, double LabWorkMedianMs, double LabWorkShare, double WorkerShare, string? Shot);

    private static void RunSignalLabRow(Window main, DaqifiViewModel shell)
    {
        var lab = shell.SignalLab ?? throw new InvalidOperationException("the shell has no signal lab");
        MeasureLabIngest();

        var device = new ScriptedDevice(ScriptedSerial) { StreamingFrequency = LabRateHz };
        var channels = Enumerable.Range(0, LabChannels).Select(IChannel (i) => device.AddAnalogInput(i)).ToArray();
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
            var seconds = Math.Max(6, _seconds);
            // The first run of the app is slower than the others: the graph must draw its first frames.
            RecordLabLoad(main, shell, device, channels, 3, null);
            var closed = RecordLabLoad(main, shell, device, channels, seconds, null);
            lab.IsOpen = true;
            lab.Math.BeginAdd();
            lab.Math.EditFormula = "AI0 - AI1";
            lab.Math.SaveCommand.Execute(null);
            var open = RecordLabLoad(main, shell, device, channels, seconds, "t1-signal-lab");

            Step(1, "LAB-LOAD", "limits",
                open.LabWorkMedianMs <= 3 && open.LabWorkShare <= 0.10 && open.WorkerShare <= 0.15
                && open.RedrawsPerSecond >= 0.9 * closed.RedrawsPerSecond && open.SpectraPerSecond >= 10
                && open.LongestPushMs < MaxIngestBlockMs,
                $"{LabChannels} ch x {LabRateHz} Hz for {seconds} s; spectra {open.SpectraPerSecond:F1}/s; " +
                $"lab on the UI thread: median {open.LabWorkMedianMs:F2} ms a redraw, {open.LabWorkShare:P1} of the time; " +
                $"worker {open.WorkerShare:P1} of one core; plot redraws {closed.RedrawsPerSecond:F1}/s closed, {open.RedrawsPerSecond:F1}/s open; " +
                $"longest frame on the device thread {closed.LongestPushMs:F1} ms closed, {open.LongestPushMs:F1} ms open",
                open.Shot, open.Seconds);

            // The math channel has a value for each frame, and only the device's channels are in the recording.
            var math = lab.Math.Channels[0].Task!;
            Step(1, "LAB-LOAD", "math", math.Computed == open.Frames && math.Rejected == 0,
                $"{math.Computed} values of AI0 - AI1 for {open.Frames} frames", null, 0);

            CheckLabAtMaximumRate(main, shell, device, channels);
            var difference = CompareRecordings(closed.SessionId, open.SessionId, Math.Min(closed.Frames, open.Frames), out var compared);
            Step(1, "LAB-LOAD", "recording", difference is null && compared > 0,
                $"{compared} rows compared between session {closed.SessionId} (lab closed) and {open.SessionId} (lab open): {difference ?? "all equal"}",
                null, 0);
        }
        finally
        {
            lab.IsOpen = false;
            EndScriptedRow(shell, "LAB-LOAD", device);
        }
    }

    /// <summary>
    /// All the channels at the highest rate of the board, recorded, with four math channels and four alarms on, and each tool at
    /// its largest setting. The time is that of the UI thread with the live graph. It is that of the app only with --draw-nothing.
    /// </summary>
    private static void CheckLabAtMaximumRate(Window main, DaqifiViewModel shell, ScriptedDevice device, IChannel[] channels)
    {
        var lab = shell.SignalLab!;
        FillLab(lab);
        device.StreamingFrequency = LabMaximumRateHz;
        lab.IsOpen = false;
        var closed = MeasureFrames(main, shell, device, channels, null);
        lab.IsOpen = true;
        foreach (var tool in Enum.GetValues<LabTool>())
        {
            lab.Tool = tool;
            var open = MeasureFrames(main, shell, device, channels, $"t1-signal-lab-maximum-{tool}");
            Step(1, "LAB-LOAD", $"maximum-{tool}", open.Worker <= 0.5 && (!_drawNothing || (open.High <= 33 && open.Redraws >= 0.75 * closed.Redraws)),
                $"{LabChannels} ch x {LabMaximumRateHz} Hz, {lab.Math.Channels.Count} math channels, {lab.Alarms.Alarms.Count} alarms; UI thread {open.Share:P0} of the time (closed: {closed.Share:P0}); one turn of it: " +
                $"median {open.Median:F1} ms, 95 % {open.High:F1} ms, longest {open.Longest:F1} ms (closed: {closed.Median:F1}, {closed.High:F1}, {closed.Longest:F1}); " +
                $"the lab's plot {open.Plot:F1} ms; graph {open.Redraws:F1}/s (closed: {closed.Redraws:F1}); worker {open.Worker:P1} of one core; memory {open.Pause} (closed: {closed.Pause}); {open.Frames} frames sent",
                open.Shot, 8);
        }

        device.StreamingFrequency = LabRateHz;
    }

    /// <summary>Four math channels, four alarms, and each tool at its largest setting.</summary>
    private static void FillLab(SignalLabViewModel lab)
    {
        foreach (var formula in new[] { "sqrt(AI0^2 + AI1^2)", "AI2 * AI3 / 50", "abs(AI4 - AI5)", "AI0 - AI1" }.Take(4 - lab.Math.Channels.Count))
        {
            lab.Math.BeginAdd();
            lab.Math.EditFormula = formula;
            lab.Math.SaveCommand.Execute(null);
        }

        foreach (var signal in lab.Signals.Take(4).ToList())
        {
            lab.Alarms.AddNewCommand.Execute(null);
            lab.Alarms.EditSignal = signal;
            lab.Alarms.EditLevel = "3.4";
            lab.Alarms.SaveCommand.Execute(null);
        }

        lab.Spectrum.Length = SpectrumViewModel.LengthChoices[^1];
        lab.Histogram.Span = HistogramViewModel.SpanChoices[^1];
        lab.Capture.Samples = CaptureViewModel.SamplesChoices[^1];
    }

    private sealed record LabFrames(string Pause, double Share, double Median, double High, double Longest, double Plot, double Redraws, double Worker, long Frames, string? Shot);

    private static LabFrames MeasureFrames(Window main, DaqifiViewModel shell, ScriptedDevice device, IChannel[] channels, string? shot)
    {
        shell.IsRecording = true;
        PumpUntil(() => shell.IsRecording && !shell.IsStartingRun && LoggingManager.Instance.Active, TimeSpan.FromSeconds(15));
        var sender = new LabSender(device, channels, LabValue, LabMaximumRateHz);
        sender.Start();
        // The longest spectrum needs 19 s of samples for its first picture.
        PumpFor(TimeSpan.FromSeconds(20));
        var redraws = 0;
        EventHandler countRedraw = (_, _) => redraws++;
#pragma warning disable CS0618 // Updated is obsolete in OxyPlot 2.2 but still raised once per update.
        shell.Plotter.PlotModel.Updated += countRedraw;
        var plot = main.GetVisualDescendants().OfType<LabPlot>().FirstOrDefault(p => p.IsEffectivelyVisible);
        var busy = shell.SignalLab!.Engine.BusyTime;
        var plots = new List<double>();
        var first = PumpLatenciesMs.Count;
        var (paused, collections) = (GC.GetTotalPauseDuration(), GC.CollectionCount(2));
        var wall = Stopwatch.StartNew();
        while (wall.Elapsed.TotalSeconds < 8)
        {
            Pump();
            if (plot is not null) { plots.Add(plot.LastRenderMs); }
            Thread.Sleep(5);
        }

        var elapsed = wall.Elapsed.TotalSeconds;
        var worker = (shell.SignalLab.Engine.BusyTime - busy).TotalSeconds / elapsed;
        // A real window draws on a thread of its own and with the graphics chip. Here the picture is drawn in software
        // on this thread, so its time is kept apart.
        var frames = PumpLatenciesMs[first..];
        var picture = shot is null ? null : Capture(main, shot);
        shell.Plotter.PlotModel.Updated -= countRedraw;
#pragma warning restore CS0618
        sender.Stop();
        shell.IsLogging = false;
        PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(60));
        PumpFor(TimeSpan.FromSeconds(1));
        var pause = $"{(GC.GetTotalPauseDuration() - paused).TotalMilliseconds / 1000 / elapsed:P1} in {GC.CollectionCount(2) - collections} full collections";
        var share = frames.Sum() / 1000 / elapsed;
        frames.RemoveAll(ms => ms < 1);
        frames.Sort();
        plots.Sort();
        return new LabFrames(pause, share, At(frames, 0.5), At(frames, 0.95), At(frames, 1), At(plots, 0.5), redraws / elapsed, worker, sender.Frames, picture);

        static double At(List<double> sorted, double part) => sorted.Count == 0 ? 0 : sorted[(int)((sorted.Count - 1) * part)];
    }

    /// <summary>The cost of <c>ILogger.Log</c> for the device thread, while the worker reads the same rings.</summary>
    private static void MeasureLabIngest()
    {
        const int rate = LabMaximumRateHz, seconds = 20, count = LabChannels * rate * seconds;
        using var engine = new SignalLabEngine();
        var samples = Enumerable.Range(0, LabChannels).Select(c => new SignalKey(ScriptedSerial, $"AI{c}")).ToArray();
        foreach (var key in samples) { engine.Add(new SpectrumTask(key, new(), samples.Length)); }
        var feed = new DataSample[LabChannels * 64];
        for (var i = 0; i < feed.Length; i++)
        {
            feed[i] = new DataSample
            {
                DeviceSerialNo = ScriptedSerial, ChannelName = $"AI{i % LabChannels}",
                Value = Math.Sin(i), TimestampTicks = 1 + i / LabChannels * TimeSpan.TicksPerSecond / rate,
            };
        }

        foreach (var sample in feed) { engine.Log(sample); }
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var from = Stopwatch.GetTimestamp();
        long longest = 0, bytesHalfWay = 0;
        for (var i = 0; i < count; i += feed.Length)
        {
            if (bytesHalfWay == 0 && i >= count / 2) { bytesHalfWay = GC.GetAllocatedBytesForCurrentThread(); }
            var block = Stopwatch.GetTimestamp();
            foreach (var sample in feed) { engine.Log(sample); }
            longest = Math.Max(longest, Stopwatch.GetTimestamp() - block);
        }

        var spent = Stopwatch.GetElapsedTime(from);
        // A steady cost is what fills the heap. The runtime makes one buffer the first time that two
        // threads meet at a lock, so the two halves are counted apart.
        var bytesSecondHalf = GC.GetAllocatedBytesForCurrentThread() - bytesHalfWay;
        var bytesFirstHalf = bytesHalfWay - bytes;
        var sent = (long)feed.Length * (1 + (count + feed.Length - 1) / feed.Length);
        var got = samples.Sum(key => engine.RingOf(key).Written);
        var mean = spent.TotalMicroseconds / (sent - feed.Length);
        var longestMs = longest * 1000.0 / Stopwatch.Frequency;
        Step(1, "LAB-LOAD", "ingest", got == sent && mean <= 1 && bytesSecondHalf == 0 && longestMs < MaxIngestBlockMs,
            $"{got} of {sent} samples reached the lab with 16 spectra open; {mean:F3} µs a sample, {bytesFirstHalf} bytes in the first half and {bytesSecondHalf} in the second; " +
            $"longest block of {feed.Length} samples {longestMs:F2} ms", null, spent.TotalSeconds);
    }

    /// <summary>Sends frames at <see cref="LabRateHz"/> from a thread of its own, as the reader of a device does.</summary>
    private sealed class LabSender(ScriptedDevice device, IReadOnlyList<IChannel> channels, Func<int, long, double> value, int rate = LabRateHz, DateTime? from = null)
    {
        private Thread? _thread;
        private volatile bool _stop;
        private Exception? _fault;
        private long _longest;

        public long Frames { get; private set; }

        public double LongestPushMs => _longest * 1000.0 / Stopwatch.Frequency;

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "signal-lab sender" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            _thread?.Join(TimeSpan.FromSeconds(10));
            if (_fault is not null) { throw new InvalidOperationException("the sender failed", _fault); }
        }

        private void Run()
        {
            try
            {
                var values = new double[channels.Count];
                var startedAt = from ?? new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
                var clock = Stopwatch.StartNew();
                while (!_stop)
                {
                    if (Frames >= clock.Elapsed.TotalSeconds * rate) { Thread.Sleep(1); continue; }
                    for (var c = 0; c < values.Length; c++) { values[c] = value(c, Frames); }
                    var from = Stopwatch.GetTimestamp();
                    device.PushFrame(channels, startedAt.AddTicks(Frames * TimeSpan.TicksPerSecond / rate), values);
                    _longest = Math.Max(_longest, Stopwatch.GetTimestamp() - from);
                    Frames++;
                }
            }
            catch (Exception ex) { _fault = ex; }
        }
    }

    private static double LabValue(int channel, long frame)
    {
        // Each channel is a tone, its harmonics and some noise that is the same in each run.
        var t = frame / (double)LabRateHz;
        var hz = 13.0 + channel * 9.7;
        var noise = Math.Sin(frame * 12.9898 + channel * 78.233) * 43758.5453;
        return 2.5 + Math.Sin(2 * Math.PI * hz * t) + 0.2 * Math.Sin(2 * Math.PI * 2 * hz * t)
            + 0.05 * Math.Sin(2 * Math.PI * 3 * hz * t) + 0.02 * (noise - Math.Floor(noise) - 0.5);
    }

    private static LabRun RecordLabLoad(
        Window main, DaqifiViewModel shell, ScriptedDevice device, IChannel[] channels, int seconds, string? shot)
    {
        shell.IsRecording = true;
        if (!PumpUntil(() => shell.IsRecording && !shell.IsStartingRun && LoggingManager.Instance.Active, TimeSpan.FromSeconds(15)))
        {
            throw new InvalidOperationException("the recording did not start");
        }

        var session = LoggingManager.Instance.Session.ID;
        var sender = new LabSender(device, channels, LabValue);
        var redraws = 0;
        EventHandler countRedraw = (_, _) => redraws++;
#pragma warning disable CS0618 // Updated is obsolete in OxyPlot 2.2 but still raised once per update.
        shell.Plotter.PlotModel.Updated += countRedraw;
#pragma warning restore CS0618
        var lab = shell.SignalLab!;
        var plot = main.GetVisualDescendants().OfType<SpectrumPlot>().FirstOrDefault(p => p.IsEffectivelyVisible);
        var spectra = 0;
        System.ComponentModel.PropertyChangedEventHandler countSpectrum = (_, e) => { if (e.PropertyName == nameof(lab.Spectrum.Frame)) { spectra++; } };
        lab.Spectrum.PropertyChanged += countSpectrum;
        var work = new List<double>();
        var drawn = plot?.RenderCount ?? 0;
        var busy = lab.Engine.BusyTime;
        var wall = Stopwatch.StartNew();
        sender.Start();
        while (wall.Elapsed.TotalSeconds < seconds)
        {
            Pump();
            if (plot is not null && plot.RenderCount != drawn)
            {
                drawn = plot.RenderCount;
                var from = Stopwatch.GetTimestamp();
                lab.Refresh();
                work.Add(plot.LastRenderMs + Stopwatch.GetElapsedTime(from).TotalMilliseconds);
            }

            Thread.Sleep(5);
        }

        var elapsed = wall.Elapsed.TotalSeconds;
        var worker = (lab.Engine.BusyTime - busy).TotalSeconds / elapsed;
        var picture = shot is null ? null : Capture(main, shot);
        sender.Stop();
#pragma warning disable CS0618
        shell.Plotter.PlotModel.Updated -= countRedraw;
#pragma warning restore CS0618
        lab.Spectrum.PropertyChanged -= countSpectrum;
        shell.IsLogging = false;
        PumpUntil(() => !LoggingManager.Instance.Active, TimeSpan.FromSeconds(20));
        PumpFor(TimeSpan.FromSeconds(1));
        work.Sort();
        return new LabRun(sender.Frames, elapsed, sender.LongestPushMs, redraws / elapsed, session, spectra / elapsed,
            work.Count == 0 ? 0 : work[work.Count / 2], work.Sum() / 1000 / elapsed, worker, picture);
    }

    /// <summary>Null when the first <paramref name="frames"/> frames of two sessions have the same rows.</summary>
    private static string? CompareRecordings(int first, int second, long frames, out long compared)
    {
        using var context = new SeedContextFactory(DesktopApp.DatabasePath).CreateDbContext();
        List<(string, long, double)> Read(int session) =>
        [
            .. context.Samples.Where(s => s.LoggingSessionID == session)
                .OrderBy(s => s.TimestampTicks).ThenBy(s => s.ChannelName)
                .Select(s => new { s.ChannelName, s.TimestampTicks, s.Value }).Take((int)frames * LabChannels)
                .AsEnumerable().Select(s => (s.ChannelName, s.TimestampTicks, s.Value)),
        ];
        var a = Read(first);
        var b = Read(second);
        compared = Math.Min(a.Count, b.Count);
        if (a.Count != b.Count || a.Count != frames * LabChannels) { return $"{a.Count} and {b.Count} rows for {frames} frames"; }
        var names = b.Select(row => row.Item1).Distinct().Count();
        if (names != LabChannels) { return $"{names} channel names"; }
        for (var i = 0; i < a.Count; i++) { if (a[i] != b[i]) { return $"row {i}: {a[i]} and {b[i]}"; } }
        return null;
    }
}
