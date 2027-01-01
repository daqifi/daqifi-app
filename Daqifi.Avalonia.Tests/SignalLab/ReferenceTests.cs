using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using OxyPlot;
using Xunit;
using Xunit.Abstractions;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>
/// The numbers of the lab against <c>tools/signal-lab/reference.py</c>, which computes them again from the
/// definitions with numpy. Each limit has its reason in that file. The results are in
/// docs/signal-lab-accuracy.md.
/// </summary>
[Collection(Signals.SignalLabWorker)]
public sealed class ReferenceTests(ITestOutputHelper output)
{
    private static readonly Fixture Reference = JsonSerializer.Deserialize<Fixture>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SignalLab", "Reference", "reference.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } })!;

    public static TheoryData<int, string> Spectra => Rows(Reference.Spectra, r => $"{r.Name}, {r.Signal}, {r.Window} {r.Length}");
    public static TheoryData<int, string> Purity => Rows(Reference.Purity, r => $"{r.Name}, {r.Signal}, {r.Window} {r.Length}");
    public static TheoryData<int, string> Sweeps => Rows(Reference.Sweeps, r => $"{r.Window} {r.Name}");
    public static TheoryData<int, string> Recorded => Rows(Reference.Recorded, r => r.Name);
    public static TheoryData<int, string> OverTime => Rows(Reference.OverTime, r => r.Name);
    public static TheoryData<int, string> PeaksOverTime => Rows(Reference.PeaksOverTime, r => r.Name);

    public static TheoryData<int, string> Bands => Rows(Reference.Bands, r => r.Name);
    public static TheoryData<int, string> Timings => Rows(Reference.Timings, r => r.Name);
    public static TheoryData<int, string> Statistics => Rows(Reference.Statistics, r => r.Name);
    public static TheoryData<int, string> Histograms => Rows(Reference.Histograms, r => r.Name);
    public static TheoryData<int, string> Cycles => Rows(Reference.Cycles, r => $"{r.Name}, {r.F} Hz");
    public static TheoryData<int, string> Triggers => Rows(Reference.Triggers, r => $"{r.Name}, {r.Level}");
    public static TheoryData<int, string> Alarms => Rows(Reference.Alarms, r => $"{r.Name}, {r.Level}");
    public static TheoryData<int, string> Limits => Rows(Reference.Limits, r => r.Name);
    public static TheoryData<int, string> Cursors => Rows(Reference.Cursors, r => r.Name);
    public static TheoryData<int, string> Captures => Rows(Reference.Captures, r => r.Name);
    public static TheoryData<int, string> Formulas => Rows(Reference.Formulas.Rows, r => r.Text);

    [Theory]
    [MemberData(nameof(Spectra))]
    public void Spectrum(int index, string name)
    {
        var run = Reference.Spectra[index];
        var frame = NewestFrame(run);
        Compare("Spectrum", name, run.Checks, check => Read(frame, check));
    }

    [Theory]
    [MemberData(nameof(Purity))]
    public void HarmonicsAndNoise(int index, string name)
    {
        var run = Reference.Purity[index];
        var harmonics = NewestFrame(run).Harmonics;
        Compare("Harmonics", name, run.Checks, check => check.What switch
        {
            "hasHarmonics" => harmonics is null ? 0 : 1,
            "thd" => harmonics!.Thd,
            "snr" => harmonics!.SignalToNoise,
            "sinad" => -20 * Math.Log10(harmonics!.ThdAndNoise),
            "found" => harmonics!.Lines.Count(h => h.IsFound),
            "isFound" => harmonics!.Lines[check.At - 2].IsFound ? 1 : 0,
            "harmonic" => harmonics!.Lines[check.At - 2].Rms * Math.Sqrt(2),
            _ => throw new ArgumentException(check.What),
        });
    }

    private static SpectrumFrame NewestFrame(SpectrumRun run)
    {
        var (values, _) = Make(run.Signal);
        var analyzer = new SpectrumAnalyzer(new SpectrumSettings(run.Length, run.Window, run.Averaging, run.Frames));
        SpectrumFrame frame = null!;
        for (var start = 0; start + run.Length <= run.Samples; start += run.Hop)
        {
            frame = analyzer.Add(values.AsSpan(start, run.Length), Reference.Signals[run.Signal].Rate, run.Hop);
        }

        return frame;
    }

    /// <summary>
    /// The worst error of a sine at any place between two bins and any phase. The app can say that a sine is too
    /// slow or too fast for the frame, but only near 0 Hz and near half of the rate.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sweeps))]
    public void SineAnywhere(int index, string name)
    {
        var run = Reference.Sweeps[index];
        var analyzer = new SpectrumAnalyzer(new SpectrumSettings(run.Length, run.Window));
        var worst = new Dictionary<string, double> { ["bins"] = 0, ["amplitude"] = 0, ["acRms"] = 0, ["peaks"] = 1, ["falsePeak"] = 0 };
        for (var step = 0; step <= run.Steps; step++)
        {
            var at = run.First + (run.Last - run.First) * step / run.Steps;
            for (var phase = 0; phase < run.Phases; phase++)
            {
                var frame = analyzer.Add(Signals.Sine(run.Length, run.Length, at, 1, 2 * Math.PI * phase / run.Phases), run.Length, run.Length);
                if (frame.Peaks.Count > 1) { Keep("falsePeak", frame.Peaks[1].Amplitude); }
                if (frame.Peaks.Count == 0)
                {
                    worst["peaks"] = 0;
                    continue;
                }

                if (!frame.Peaks[0].IsMeasured)
                {
                    Assert.True(at < run.Lowest || at > run.Length / 2 - run.Lowest, $"{name}: {at} bins has no result");
                    continue;
                }

                Keep("peaks", frame.Peaks.Count);
                Keep("bins", frame.Peaks[0].FrequencyHz - at);
                Keep("amplitude", frame.Peaks[0].Amplitude - 1);
                Keep("acRms", frame.AcRms * Math.Sqrt(2) - 1);
            }
        }

        Compare("Sine at any place", name, run.Checks, check => worst[check.What]);

        void Keep(string what, double error) => worst[what] = Math.Max(worst[what], Math.Abs(error));
    }

    [Theory]
    [MemberData(nameof(Recorded))]
    public void Recording(int index, string name)
    {
        var run = Reference.Recorded[index];
        var (values, ticks) = Make(run.Signal);
        var result = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(
            run.Length, run.Window, run.Hold ? SpectrumAveraging.PeakHold : SpectrumAveraging.None))!;
        Compare("Recording", name, run.Checks, check => check.What switch
        {
            "frames" => result.Frames,
            "otherRates" => result.AtOtherRates,
            "rate" => result.Frame.SampleRateHz,
            _ => Read(result.Frame, check),
        });
    }

    [Theory]
    [MemberData(nameof(OverTime))]
    public void SpectrumOverTime(int index, string name)
    {
        var run = Reference.OverTime[index];
        var (values, ticks) = Make(run.Signal);
        var spectrogram = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(run.Length, run.Window), columns: run.Columns,
            range: new FrequencyRange(run.FromHz, run.ToHz, run.IsLog))!.OverTime!;
        var cells = new float[run.Columns * Spectrogram.Rows];
        var scale = spectrogram.Copy(cells).Scale;
        Compare("Spectrum over time", name, run.Checks, check => check.What switch
        {
            "ridge" => scale.Hz((Column(check.At).IndexOf(cells.Skip(check.At * Spectrogram.Rows).Take(Spectrogram.Rows).Max()) + 0.5) / Spectrogram.Rows),
            "empty" => float.IsNaN(Column(check.At)[0]) ? 1 : 0,
            "cell" => cells[check.At],
            _ => throw new ArgumentException(check.What),
        });

        Span<float> Column(int column) => cells.AsSpan(column * Spectrogram.Rows, Spectrogram.Rows);
    }

    [Theory]
    [MemberData(nameof(Bands))]
    public void LevelsInBands(int index, string name)
    {
        var run = Reference.Bands[index];
        var (values, ticks) = Make(run.Signal);
        var bands = RecordedBands.Of(values, ticks, new BandChoice(run.Kind, [.. run.Own.Select(b => new FrequencyBand(b[0], b[1], ""))]))!;
        Compare("Bands", name, run.Checks, check => check.What switch
        {
            "count" => bands.Levels.Count,
            "from" => bands.Levels[check.At].Band.FromHz,
            "to" => bands.Levels[check.At].Band.ToHz,
            "rms" => bands.Levels[check.At].Rms,
            "highest" => bands.Levels[check.At].Highest,
            "acRms" => bands.AcRms,
            _ => throw new ArgumentException(check.What),
        });
    }

    [Theory]
    [MemberData(nameof(PeaksOverTime))]
    public void PeaksThatMove(int index, string name)
    {
        var run = Reference.PeaksOverTime[index];
        var (values, ticks) = Make(run.Signal);
        var peaks = PeakTracks.Of(values, ticks, new SpectrumSettings(run.Length), run.Moments)!;
        Compare("Peaks over time", name, run.Checks, check => check.What switch
        {
            "count" => peaks.Tracks.Count,
            _ => (check.What[..^1], peaks.Tracks[check.What[^1] - '0']) switch
            {
                ("presence", var track) => track.Presence,
                ("hz", var track) => At(track, check.At).FrequencyHz,
                ("rms", var track) => At(track, check.At).Rms,
                ("frameHz", var track) => track.Moments[check.At].FrequencyHz,
                ("frameRms", var track) => track.Moments[check.At].Rms,
                _ => throw new ArgumentException(check.What),
            },
        });

        static PeakMoment At(PeakTrack track, int seconds) => track.Moments.MinBy(m => Math.Abs(m.Ticks - FirstTick - seconds * TimeSpan.TicksPerSecond));
    }

    [Theory]
    [MemberData(nameof(Timings))]
    public void Timing(int index, string name)
    {
        var run = Reference.Timings[index];
        var timing = SampleTiming.Read(Make(run.Signal).Ticks);
        Compare("Sample rate", name, run.Checks, check => check.What == "count" ? timing.UniformCount : timing.RateHz);
    }

    [Theory]
    [MemberData(nameof(Statistics))]
    public void Statistic(int index, string name)
    {
        var run = Reference.Statistics[index];
        var statistics = SampleStatistics.Of(Make(run.Signal).Values);
        Compare("Statistics", name, run.Checks, check => Read(statistics, check));
    }

    [Theory]
    [MemberData(nameof(Histograms))]
    public void HistogramBins(int index, string name)
    {
        var run = Reference.Histograms[index];
        var histogram = Histogram.Build(Make(run.Signal).Values)!;
        Compare("Histogram", name,
        [
            new Check("step", 0, run.Step, 1e-9 * run.Width, "the converter"),
            new Check("width", 0, run.Width, 1e-9 * run.Width, "the rule of Rice, as a round number"),
        ], check => check.What == "step" ? histogram.Step : histogram.BinWidth);

        if (run.Step == 0)
        {
            Assert.Equal(run.Low, histogram.Low, 1e-6 * run.Width);
            Assert.Equal(run.Counts, histogram.Counts);
            return;
        }

        // The app can start a bin at another step than numpy. The counts between any two of its edges are the same.
        var values = Make(run.Signal).Values;
        for (var bin = 0; bin < histogram.Counts.Count; bin++)
        {
            var (from, to) = (histogram.EdgeOf(bin), histogram.EdgeOf(bin + 1));
            Assert.Equal(0.5, Math.Abs(from / run.Step - Math.Floor(from / run.Step)), 1e-3);
            Assert.Equal(values.Count(v => v >= from && v < to), histogram.Counts[bin]);
        }
    }

    [Theory]
    [MemberData(nameof(Cycles))]
    public void CycleFrequency(int index, string name)
    {
        var run = Reference.Cycles[index];
        double[] seconds = [.. Enumerable.Range(0, run.Count).Select(n => n / run.Rate)];
        var worst = double.NaN;
        for (var phase = 0; phase < run.Phases; phase++)
        {
            var values = Values(new Signal(run.Count, run.Rate, [new Part(run.Kind, 1, run.F, (double)phase / run.Phases), new Part("noise", run.Noise, Seed: (ulong)phase)]), seconds);
            var statistics = SampleStatistics.Of(values);
            // As the capture does it.
            var hz = CycleTiming.Frequency(seconds, values, (statistics.Minimum + statistics.Maximum) / 2, statistics.PeakToPeak / 5);
            if (run.Known != "maybe") { Assert.Equal(run.Known == "no", double.IsNaN(hz)); }
            if (double.IsNaN(hz)) { continue; }
            if (!(Math.Abs(hz - run.F) <= Math.Abs(worst - run.F))) { worst = hz; }
        }

        if (run.Known != "no") { Compare("Frequency of a capture", name, run.Checks, _ => worst); }
    }

    [Theory]
    [MemberData(nameof(Triggers))]
    public void TriggerPlaces(int index, string name)
    {
        var run = Reference.Triggers[index];
        var values = Make(run.Signal).Values;
        var detector = new TriggerDetector(Enum.Parse<TriggerKind>(run.Kind), run.Level, run.Hysteresis);
        var found = new List<int>();
        for (var at = detector.Find(values, 0); at >= 0; at = detector.Find(values, at + 1)) { found.Add(at); }

        Compare("Trigger", name, [new Check("events", 0, run.Count, 0, "counted")], _ => found.Count);
        Assert.Equal(run.Sum, found.Sum(at => (long)at));
        Assert.Equal(run.First, found.Take(run.First!.Length));
    }

    [Theory]
    [MemberData(nameof(Alarms))]
    public void AlarmCount(int index, string name)
    {
        var run = Reference.Alarms[index];
        var detector = new AlarmDetector(Enum.Parse<AlarmKind>(run.Kind), run.Level, run.Hysteresis);
        // In blocks, as the samples come.
        foreach (var block in Make(run.Signal).Values.Chunk(97)) { detector.Feed(block); }

        Compare("Alarm", name, [new Check("events", 0, run.Count, 0, "counted")], _ => detector.Count);
        Assert.Equal(run.Extreme ?? double.NaN, detector.Extreme, 1e-12);
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public void LimitTimes(int index, string name)
    {
        var run = Reference.Limits[index];
        var (values, ticks) = Make(run.Signal);
        var search = new LimitSearch(Enum.Parse<AlarmKind>(run.Kind), run.Level, run.Hysteresis);
        for (var from = 0; from < values.Length; from += 97)
        {
            var count = Math.Min(97, values.Length - from);
            search.Feed(values.AsSpan(from, count), ticks.AsSpan(from, count));
        }

        search.End();
        Compare("Limit", name, [new Check("events", 0, run.Count, 0, "counted")], _ => search.Count);
        Assert.Equal((run.Total, run.Longest), (search.TotalTicks, search.Longest?.Ticks ?? 0));
        Assert.Equal(run.Farthest ?? double.NaN, search.Farthest?.Extreme ?? double.NaN, 1e-12);
        // The first ones and the last ones. The clock of the numpy file starts at 1,000,000.
        var shift = FirstTick - 1_000_000;
        Assert.Equal(run.Events.Select(e => e with { FromTicks = e.FromTicks + shift, ToTicks = e.ToTicks + shift }), search.Events.Take(4).Concat(search.Events.Skip(4).TakeLast(4)), (expected, actual) =>
            expected with { Extreme = 0 } == actual with { Extreme = 0 } && Math.Abs(expected.Extreme - actual.Extreme) <= 1e-12);
    }

    /// <summary>The same edges as a direct search, also when they come in blocks as from a recording.</summary>
    [Theory]
    [MemberData(nameof(Triggers))]
    public void TriggersOfARecording(int index, string name)
    {
        var run = Reference.Triggers[index];
        var (values, ticks) = Make(run.Signal);
        var search = new TriggerSearch(Enum.Parse<TriggerKind>(run.Kind), run.Level, run.Hysteresis, 0);
        for (var from = 0; from < values.Length; from += 97)
        {
            var count = Math.Min(97, values.Length - from);
            search.Feed(values.AsSpan(from, count), ticks.AsSpan(from, count));
        }

        search.End();
        Compare("Trigger of a recording", name, [new Check("events", 0, run.Count, 0, "counted")], _ => search.Places.Count);
        Assert.Equal(run.Sum, search.Places.Sum(p => (long)Array.BinarySearch(ticks, p.Ticks)));
    }

    [Theory]
    [MemberData(nameof(Cursors))]
    public void Cursor(int index, string name)
    {
        var run = Reference.Cursors[index];
        var (values, ticks) = Make(run.Signal);
        DataPoint[] points = [.. values.Zip(ticks, (v, t) => new DataPoint((t - FirstTick) / (double)TimeSpan.TicksPerSecond, v))];
        var measured = CursorMeasurement.Of(points, run.A, run.B);
        Compare("Cursors", name, run.Checks, check => check.What switch
        {
            "a" => measured.ValueA,
            "b" => measured.ValueB,
            "delta" => measured.Delta,
            _ => Read(measured.Between, check),
        });
    }

    /// <summary>The time zero of a capture is where the true signal met the level.</summary>
    [Theory]
    [MemberData(nameof(Captures))]
    public void CaptureZero(int index, string name)
    {
        var run = Reference.Captures[index];
        var (values, ticks) = Make(run.Signal);
        using var engine = new SignalLabEngine();
        var key = new SignalKey("SN1", "AI0");
        var task = new CaptureTask(key, [], new CaptureSettings(Enum.Parse<TriggerKind>(run.Kind), TriggerMode.Single, run.Level, 0.1, 1000, 1000));
        engine.Add(task);
        for (var n = 0; n < values.Length; n++)
        {
            engine.Log(new DataSample { DeviceSerialNo = key.DeviceSerial, ChannelName = key.Name, Value = values[n], TimestampTicks = ticks[n] });
        }

        Assert.True(SpinWait.SpinUntil(() => task.State.Status == CaptureStatus.Done, TimeSpan.FromSeconds(10)));
        var capture = task.State.Newest!;
        var zero = (capture.TriggerTicks - FirstTick) / (double)TimeSpan.TicksPerSecond - capture.SourceTrace.Seconds[1000];
        var cycles = Math.Round((zero - run.Crossing) * run.F);
        Compare("Capture", name, [new Check("zero", 0, 0, run.Limit, run.Why)], _ => zero - run.Crossing - cycles / run.F);
        var first = Array.IndexOf(ticks, capture.TriggerTicks) - 1000;
        for (var n = 0; n < 2000; n++)
        {
            Assert.Equal((ticks[first + n] - FirstTick) / (double)TimeSpan.TicksPerSecond - zero, capture.SourceTrace.Seconds[n], 1e-9);
        }
    }

    [Theory]
    [MemberData(nameof(Formulas))]
    public void Formula(int index, string name)
    {
        var (text, expected) = Reference.Formulas.Rows[index];
        Assert.True(MathExpression.TryRead(text, ["AI0", "AI1"], out var expression, out var error), error);
        var inputs = expression!.Inputs.Select(i => i == "AI0" ? Reference.Formulas.A : Reference.Formulas.B).ToArray();
        var worst = 0.0;
        for (var n = 0; n < expected.Length; n++)
        {
            var actual = expression.Evaluate([.. inputs.Select(i => i[n])]);
            Assert.True(expected[n] is null == double.IsNaN(actual), $"{text} of {string.Join(", ", inputs.Select(i => i[n]))}: {actual}, expected {expected[n]}");
            // A difference of two large numbers loses the digits that they have in common.
            if (expected[n] is { } value) { worst = Math.Max(worst, Math.Abs(actual - value) / Math.Max(1, Math.Abs(value))); }
        }

        Compare("Math channel", name, [new Check("error", 0, 0, 1e-12, "docs N6")], _ => worst);
    }

    /// <summary>The text that the user reads is the value, to half of its last digit, and has four digits.</summary>
    [Theory]
    [InlineData("V")]
    [InlineData("")]
    public void ValueText_IsTheValue(string unit)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        for (var exponent = -9.0; exponent < 8; exponent += 0.00317)
        {
            foreach (var value in (double[])[Math.Pow(10, exponent), -Math.Pow(10, exponent), Math.Pow(10, Math.Round(exponent)) * 0.99996])
            {
                AssertShows(value, LabFormat.Value(value, unit), 0.000501);
            }
        }

        AssertShows(0, LabFormat.Value(0, unit), 0);
    }

    [Fact]
    public void TimeAndRateText_IsTheValue()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        for (var exponent = -6.0; exponent < 5; exponent += 0.00317)
        {
            var value = Math.Pow(10, exponent);
            AssertShows(value, LabFormat.Duration(value), 0.0000501);
            // The slowest signal that two cursors can hold: one cycle in a day.
            if (exponent > -4.9) { AssertShows(value, LabFormat.Rate(value), exponent < -2 ? 0.06 : 0.000501); }
        }
    }

    /// <summary>The digits of a frequency tell two bins apart, at each rate and length that the app has.</summary>
    [Fact]
    public void FrequencyText_IsFinerThanABin()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        foreach (var rate in (double[])[1, 10, 100, 1000, 3518, 10_000])
        {
            foreach (var length in SpectrumSettings.Lengths)
            {
                var bin = rate / length;
                for (var part = 0.001; part < 0.5; part += 0.0123)
                {
                    var shown = Shown(LabFormat.Frequency(part * rate, bin));
                    Assert.True(Math.Abs(shown - part * rate) <= bin / 10, $"{part * rate} Hz at {rate} Hz and {length}: {LabFormat.Frequency(part * rate, bin)}");
                }

                AssertShows(bin, LabFormat.Frequency(bin, bin), 0.06);
            }
        }
    }

    /// <summary>The panels show the numbers of the results, each one at its own label.</summary>
    [Fact]
    public void Panels_ShowTheNumbers()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var (values, ticks) = Make("clipped sine");
        var signal = new LabSignal(new SignalKey("SN1", "AI0"), Brushes.Red, "V");
        var spectrum = new SpectrumViewModel(null, new SignalLabSettings(), () => 0);
        spectrum.Show(signal);
        var frame = RecordedSpectrum.Of(values, ticks, new SpectrumSettings())!.Frame;
        spectrum.ShowRecorded(frame);
        AssertShows(frame.Dc, spectrum.Dc, 0.0006);
        AssertShows(frame.AcRms, spectrum.AcRms, 0.0006);
        AssertShows(frame.Peaks[1].Amplitude, spectrum.Peaks[1].Amplitude, 0.0006);
        Assert.Equal(frame.Peaks[1].FrequencyHz, Shown(spectrum.Peaks[1].Frequency), frame.BinWidthHz / 10);

        var histogram = new HistogramViewModel(null, new SignalLabSettings(), () => 0);
        histogram.Show(signal);
        histogram.ShowRecorded(Histogram.Build(values));
        var checks = Reference.Statistics.Single(r => r.Signal == "clipped sine").Checks.ToDictionary(c => c.What, c => c.Expected);
        AssertShows(checks["mean"], histogram.Mean, 0.0006);
        AssertShows(checks["deviation"], histogram.Deviation, 0.0006);
        AssertShows(checks["rms"], histogram.Rms, 0.0006);
        AssertShows(checks["minimum"], histogram.Minimum, 0.0006);
        AssertShows(checks["maximum"], histogram.Maximum, 0.0006);
        AssertShows(checks["peakToPeak"], histogram.PeakToPeak, 0.0006);
    }

    /// <summary>The numbers below a capture are of the samples in it. The signal has another value for each one.</summary>
    [Fact]
    public void CapturePanel_ShowsTheNumbers()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var engine = new SignalLabEngine();
        var signal = new LabSignal(new SignalKey("SN1", "AI0"), Brushes.Red, "V");
        var panel = new CaptureViewModel(engine, new SignalLabSettings { TriggerMode = TriggerMode.Single }, () => 0, () => [signal],
            new CaptureLibrary(Path.Combine(Path.GetTempPath(), "no-captures")));
        panel.Show(signal);
        var (values, ticks) = Make("capture: sine");
        for (var n = 0; n < values.Length; n++)
        {
            engine.Log(new DataSample { DeviceSerialNo = "SN1", ChannelName = "AI0", Value = Math.Min(values[n], 2.5), TimestampTicks = ticks[n] });
        }

        Assert.True(SpinWait.SpinUntil(() =>
        {
            panel.Refresh();
            return panel.Capture is not null;
        }, TimeSpan.FromSeconds(10)));
        var trace = panel.Capture!.SourceTrace.Values;
        AssertShows(50.05, panel.Frequency, 0.0006);
        AssertShows(trace.Max() - trace.Min(), panel.PeakToPeak, 0.0006);
        AssertShows(Math.Sqrt(trace.Average(v => v * v)), panel.Rms, 0.0006);
        AssertShows(trace.Average(), panel.Mean, 0.0006);
        AssertShows(trace.Min(), panel.Minimum, 0.0006);
        AssertShows(trace.Max(), panel.Maximum, 0.0006);
        AssertShows((trace.Length - 1) / 1000.0, panel.Duration, 0.01);
        panel.Show(null);
    }

    /// <summary>A date of today. A double that holds such a time has steps of 12.8 µs, and a small number hides that.</summary>
    private static readonly long FirstTick = new DateTime(2026, 12, 24).Ticks;

    private static void AssertShows(double value, string text, double part)
    {
        var shown = Shown(text);
        var number = text.TrimStart('≈').Split(' ')[0];
        var (digits, power) = number.Split('E') is [var mantissa, var exponent] ? (mantissa, int.Parse(exponent, CultureInfo.InvariantCulture)) : (number, 0);
        var last = Math.Pow(10, power - (digits.Contains('.') ? digits.Length - digits.IndexOf('.') - 1 : 0)) * Factor(text);
        Assert.True(Math.Abs(shown - value) <= last * 0.5000001, $"{value:R} shows as {text}");
        Assert.True(Math.Abs(shown - value) <= part * Math.Abs(value), $"{value:R} shows as {text}, which has too few digits");
    }

    private static double Shown(string text) =>
        double.Parse(text.TrimStart('≈').Split(' ')[0], CultureInfo.InvariantCulture) * Factor(text);

    private static double Factor(string text) => text.Split(' ') is [_, var unit]
        ? unit switch { ['n', _, ..] => 1e-9, ['µ', _, ..] => 1e-6, ['m', _, ..] => 1e-3, ['k', _, ..] => 1e3, _ => 1 }
        : 1;

    private static double Read(SpectrumFrame frame, Check check) => check.What switch
    {
        "bin" => Math.Sqrt(frame.Power[check.At]),
        "acRms" => frame.AcRms,
        "dc" => frame.Dc,
        "binWidth" => frame.BinWidthHz,
        "peaks" => frame.Peaks.Count,
        "lowestHz" => frame.LowestHz,
        _ when check.At >= frame.Peaks.Count => double.NaN,
        "isTooSlow" => frame.Peaks[0].IsTooSlow ? 1 : 0,
        "peakHz" => frame.Peaks[check.At].FrequencyHz,
        "peakAmplitude" => frame.Peaks[check.At].Amplitude,
        "peakDb" => 20 * Math.Log10(frame.Peaks[check.At].Rms),
        _ => throw new ArgumentException(check.What),
    };

    private static double Read(SampleStatistics statistics, Check check) => check.What switch
    {
        "count" => statistics.Count,
        "mean" => statistics.Mean,
        "deviation" => statistics.Deviation,
        "rms" => statistics.Rms,
        "minimum" => statistics.Minimum,
        "maximum" => statistics.Maximum,
        "peakToPeak" => statistics.PeakToPeak,
        _ => throw new ArgumentException(check.What),
    };

    /// <summary>Writes a line of the table of docs/signal-lab-accuracy.md for each number, and fails when one is out of its limit.</summary>
    private void Compare(string measurement, string name, IEnumerable<Check> checks, Func<Check, double> read)
    {
        var wrong = new List<string>();
        foreach (var check in checks)
        {
            var actual = read(check);
            var line = FormattableString.Invariant(
                $"| {measurement} | {name} | {check.What}{(check.At > 0 ? $" {check.At}" : "")} | {actual:G9} | {check.Expected:G9} | {actual - check.Expected:G2} | {check.Limit:G2} |");
            output.WriteLine(line);
            if (!(Math.Abs(actual - check.Expected) <= check.Limit)) { wrong.Add($"{line} {check.Why}"); }
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>Makes the signal that reference.py makes from the same description.</summary>
    private static (double[] Values, long[] Ticks) Make(string name)
    {
        var signal = Reference.Signals[name];
        var seconds = Enumerable.Range(0, signal.Count).Select(n => n / signal.Rate);
        if (signal.Then is [var more, var rate])
        {
            seconds = seconds.Concat(Enumerable.Range(0, (int)more).Select(n => signal.Count / signal.Rate + n / rate));
        }

        double[] times = [.. seconds];
        var values = Values(signal, times);
        var jitter = Uniform(77, times.Length);
        long[] ticks = [.. times.Select((t, n) => FirstTick + (long)Math.Floor(t * TimeSpan.TicksPerSecond + 0.5)
            + (long)Math.Floor((jitter[n] - 0.5) * signal.Jitter * TimeSpan.TicksPerSecond / signal.Rate))];
        int[] keep = [.. Enumerable.Range(0, times.Length).Where(n => !(signal.Missing ?? []).Any(m => n >= m[0] && n < m[0] + m[1]))];
        return ([.. keep.Select(n => values[n])], [.. keep.Select(n => ticks[n])]);
    }

    private static double[] Values(Signal signal, double[] times)
    {
        var values = new double[times.Length];
        Array.Fill(values, signal.Dc);
        foreach (var part in signal.Parts)
        {
            if (part.Kind == "spike")
            {
                values[part.At] += part.A;
                continue;
            }

            var uniform = part.Kind == "noise" ? Uniform(part.Seed, 2 * times.Length) : [];
            for (var n = 0; n < times.Length; n++)
            {
                var cycles = part.F * times[n] + part.Phase + part.Slope / 2 * times[n] * times[n];
                var place = cycles - Math.Floor(cycles);
                values[n] += part.A * part.Kind switch
                {
                    "sine" => Math.Sin(2 * Math.PI * cycles),
                    "square" => place < 0.5 ? 1 : -1,
                    "triangle" => 1 - 4 * Math.Abs(place - 0.5),
                    "noise" => Math.Sqrt(-2 * Math.Log(1 - uniform[2 * n])) * Math.Cos(2 * Math.PI * uniform[2 * n + 1]),
                    _ => throw new ArgumentException(part.Kind),
                };
            }
        }

        for (var n = 0; n < values.Length; n++)
        {
            if (signal.Clip > 0) { values[n] = Math.Clamp(values[n], -signal.Clip, signal.Clip); }
            if (signal.Step > 0) { values[n] = Math.Floor(values[n] / signal.Step + 0.5) * signal.Step; }
        }

        return values;
    }

    /// <summary>SplitMix64, which numpy does with the same result.</summary>
    private static double[] Uniform(ulong seed, int count)
    {
        var values = new double[count];
        for (var n = 0; n < count; n++)
        {
            var z = seed + (ulong)(n + 1) * 0x9E3779B97F4A7C15;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            values[n] = ((z ^ (z >> 31)) >> 11) * Math.Pow(2, -53);
        }

        return values;
    }

    private static TheoryData<int, string> Rows<T>(T[] runs, Func<T, string> name)
    {
        var rows = new TheoryData<int, string>();
        for (var i = 0; i < runs.Length; i++) { rows.Add(i, FormattableString.Invariant($"{name(runs[i])}")); }
        return rows;
    }

    private sealed record Fixture(
        Dictionary<string, Signal> Signals, SpectrumRun[] Spectra, SpectrumRun[] Purity, SweepRun[] Sweeps, RecordedRun[] Recorded, OverTimeRun[] OverTime, BandRun[] Bands, PeaksRun[] PeaksOverTime, SimpleRun[] Timings, SimpleRun[] Statistics,
        HistogramRun[] Histograms, CycleRun[] Cycles, EventRun[] Triggers, EventRun[] Alarms, LimitRun[] Limits, CursorRun[] Cursors, CaptureRun[] Captures, FormulaRuns Formulas);

    private sealed record Signal(
        int Count, double Rate, Part[] Parts, double Dc = 0, double Clip = 0, double Step = 0, int[][]? Missing = null, double Jitter = 0, double[]? Then = null);

    private sealed record Part(string Kind, double A, double F = 0, double Phase = 0, ulong Seed = 0, int At = 0, double Slope = 0);

    /// <param name="Limit">The largest error that is still right. <paramref name="Why"/> says where it comes from.</param>
    private sealed record Check(string What, int At, double Expected, double Limit, string Why);

    private sealed record SpectrumRun(
        string Name, string Signal, WindowKind Window, int Length, SpectrumAveraging Averaging, int Frames, int Hop, int Samples, Check[] Checks);

    private sealed record SweepRun(string Name, WindowKind Window, int Length, double First, double Last, int Lowest, int Steps, int Phases, Check[] Checks);

    private sealed record RecordedRun(string Name, string Signal, WindowKind Window, int Length, bool Hold, Check[] Checks);

    private sealed record OverTimeRun(string Name, string Signal, WindowKind Window, int Length, int Columns, Check[] Checks, double? FromHz = null, double? ToHz = null, bool IsLog = false);

    private sealed record PeaksRun(string Name, string Signal, int Length, int Moments, Check[] Checks);

    private sealed record BandRun(string Name, string Signal, BandKind Kind, double[][] Own, Check[] Checks);

    private sealed record SimpleRun(string Name, string Signal, Check[] Checks);

    private sealed record HistogramRun(string Name, string Signal, double Step, double Width, double Low, int[] Counts);

    private sealed record CycleRun(string Name, string Kind, double F, double Noise, int Count, double Rate, int Phases, string Known, Check[] Checks);

    private sealed record EventRun(string Name, string Signal, string Kind, double Level, double Hysteresis, int Count, long Sum = 0, int[]? First = null, double? Extreme = null);

    private sealed record LimitRun(
        string Name, string Signal, string Kind, double Level, double Hysteresis, int Count, long Total, long Longest, double? Farthest, LimitEvent[] Events);

    private sealed record CursorRun(string Name, string Signal, double A, double B, Check[] Checks);

    private sealed record CaptureRun(string Name, string Signal, string Kind, double Level, double F, double Crossing, double Limit, string Why);

    private sealed record FormulaRuns(double[] A, double[] B, FormulaRun[] Rows);

    private sealed record FormulaRun(string Text, double?[] Values);
}
