using System.Globalization;
using Avalonia.Media;
using Daqifi.Avalonia.Services;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class KeptCaptureTests : IDisposable
{
    private static readonly long Trigger = new DateTime(2026, 12, 24, 9, 30, 15, 250).Ticks;
    private static readonly SignalKey Ai0 = new("SN1", "AI0");
    private static readonly SignalKey Ai1 = new("SN1", "AI1");

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"daqifi-captures-{Guid.NewGuid():N}");
    private readonly CaptureLibrary _library;
    private readonly SignalLabEngine _engine = new();
    private readonly List<NamedCapture> _exported = [];
    private string? _exportError;

    public KeptCaptureTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        _library = new CaptureLibrary(_folder);
    }

    public void Dispose()
    {
        _engine.Dispose();
        if (Directory.Exists(_folder)) { Directory.Delete(_folder, recursive: true); }
    }

    [Fact]
    public void Csv_HasOneRowForEachTime_AndAnEmptyPlaceForASampleThatIsMissing()
    {
        var capture = new Capture(Ai0, Trigger, true, 0.5, 0.1,
            [new(Ai0, [-0.001, 0, 0.0010000004], [0.1, 1.0 / 3, double.NaN]), new(Ai1, [-0.001, 0.0010000004], [-2, 5e-7])]);

        Assert.Equal(
            "Time from trigger (s),Pump (V),\"Flow, left\"\r\n-0.001,0.1,-2\r\n0.0,0.3333333333333333,\r\n0.001,,5E-07\r\n",
            Csv(new NamedCapture(capture, [Named(Ai0, "Pump", "V"), Named(Ai1, "Flow, left", "")]), ','));
    }

    [Theory]
    [InlineData("=1+1", "'=1+1 (V)")]
    [InlineData(" @x", "' @x (V)")]
    [InlineData("a;b", "\"a;b (V)\"")]
    [InlineData("5\" pipe", "\"5\"\" pipe (V)\"")]
    public void Csv_AChannelName_IsNoFormula_AndNoNewColumn(string name, string expected)
    {
        var capture = new Capture(Ai0, Trigger, false, double.NaN, 0, [new(Ai0, [0, 1], [1, 2])]);
        Assert.StartsWith($"Time (s);{expected}\r\n", Csv(new NamedCapture(capture, [Named(Ai0, name, "V")]), ';'));
    }

    [Fact]
    public void Library_GivesBackTheSameCapture()
    {
        var named = Example(level: double.NaN);
        var kept = _library.Keep(named);

        var again = _library.Open(Assert.Single(new CaptureLibrary(_folder).List()))!;
        Assert.Equal(named.Signals, again.Signals);
        Assert.Equal(named.Capture.Traces.Select(t => t.Signal), again.Capture.Traces.Select(t => t.Signal));
        Assert.Equal(named.Capture.Traces.SelectMany(t => t.Seconds.Concat(t.Values)), again.Capture.Traces.SelectMany(t => t.Seconds.Concat(t.Values)));
        Assert.Equal(named.Capture with { Traces = [] }, again.Capture with { Traces = [] });
        Assert.Equal([500, 499], kept.Header.Counts);
    }

    [Fact]
    public void Library_LeavesADamagedFile_AndListsTheOthers()
    {
        var older = _library.Keep(Example(triggerTicks: Trigger - 1));
        var newer = _library.Keep(Example());
        File.WriteAllText(Path.Combine(_folder, "text.capture"), "not a capture");
        var cut = Path.Combine(_folder, "cut.capture");
        File.WriteAllBytes(cut, File.ReadAllBytes(newer.Path)[..^2000]);

        // The header of the cut file is whole, so only opening it shows that the samples are not there.
        Assert.Equal([newer.Path, cut, older.Path], _library.List().OrderByDescending(k => k.Header.TriggerTicks).ThenBy(k => k.Path == cut).Select(k => k.Path));
        Assert.Null(_library.Open(new KeptCapture(cut, newer.Header)));
        Assert.True(File.Exists(Path.Combine(_folder, "text.capture")));
    }

    [Fact]
    public async Task KeptCapture_ShowsWithItsOwnColourAndUnit_WithNoChannelOn()
    {
        _library.Keep(Example());
        var view = NewView([]);
        await view.Kept.LoadCommand.ExecuteAsync(null);
        await view.Kept.OpenCommand.ExecuteAsync(Assert.Single(view.Kept.Items));

        Assert.Equal("KEPT", view.Status);
        Assert.Equal("2.000 mA", view.PeakToPeak);
        Assert.Equal("50.00 Hz", view.Frequency);
        Assert.Equal(Colors.Orange, Assert.IsAssignableFrom<ISolidColorBrush>(view.SourceColor).Color);
        Assert.False(view.IsRunning);
        Assert.False(view.Kept.KeepCommand.CanExecute(null));
        Assert.True(view.Kept.ExportCommand.CanExecute(null));

        view.StartRun();
        Assert.Equal("KEPT", view.Status);
        view.ToggleRunCommand.Execute(null);
        Assert.False(view.HasResult);
        Assert.NotEqual("KEPT", view.Status);
    }

    [Fact]
    public async Task Keep_AddsWhatShows_AndDeleteAsksFirst()
    {
        var view = NewView([new LabSignal(Ai0, Brushes.Orange, "mA")]);
        await view.Kept.LoadCommand.ExecuteAsync(null);
        Assert.False(view.Kept.KeepCommand.CanExecute(null));
        view.ShowKept(Example());
        view.IsKept = false;

        await view.Kept.KeepCommand.ExecuteAsync(null);
        var item = Assert.Single(view.Kept.Items);
        Assert.Equal("Pump", item.Name);
        Assert.Contains("500 samples", item.Detail);
        Assert.False(view.Kept.IsEmpty);

        await view.Kept.OpenCommand.ExecuteAsync(item);
        await view.Kept.DeleteCommand.ExecuteAsync(item);
        Assert.True(item.IsAsking);
        Assert.Single(_library.List());
        await view.Kept.LoadCommand.ExecuteAsync(null);
        Assert.False(item.IsAsking);

        await view.Kept.DeleteCommand.ExecuteAsync(item);
        await view.Kept.DeleteCommand.ExecuteAsync(item);
        Assert.Empty(_library.List());
        Assert.True(view.Kept.IsEmpty);
        // Its picture stays, and it can be kept again.
        Assert.Equal("HELD", view.Status);
        Assert.True(view.Kept.KeepCommand.CanExecute(null));
        // It is still of another day: it goes when the user goes back to the stream.
        view.ToggleRunCommand.Execute(null);
        Assert.False(view.HasResult);
    }

    [Fact]
    public async Task Keep_ShowsThatItIsDone_AndDoesNotKeepOneCaptureTwoTimes()
    {
        var view = NewView([]);
        view.ShowKept(Example());
        view.IsKept = false;
        Assert.False(view.Kept.IsShownKept);
        Assert.False(view.Kept.HasAny);

        await view.Kept.KeepCommand.ExecuteAsync(null);
        Assert.Equal((true, true), (view.Kept.IsShownKept, view.Kept.HasAny));
        Assert.False(view.Kept.KeepCommand.CanExecute(null));
        await view.Kept.KeepCommand.ExecuteAsync(null);
        Assert.Single(_library.List());

        var row = view.Kept.Items[0];
        await view.Kept.DeleteCommand.ExecuteAsync(row);
        await view.Kept.DeleteCommand.ExecuteAsync(row);
        Assert.Equal((false, false), (view.Kept.IsShownKept, view.Kept.HasAny));
        Assert.True(view.Kept.KeepCommand.CanExecute(null));
    }

    /// <summary>Two copies of the app have one folder.</summary>
    [Fact]
    public async Task List_IsReadAgainEachTimeItShows()
    {
        var older = _library.Keep(Example(triggerTicks: Trigger - 2));
        var view = NewView([]);
        Assert.True(view.Kept.HasAny);
        await view.Kept.LoadCommand.ExecuteAsync(null);
        await view.Kept.OpenCommand.ExecuteAsync(view.Kept.Items[0]);

        var newer = _library.Keep(Example());
        var between = _library.Keep(Example(triggerTicks: Trigger - 1));
        await view.Kept.LoadCommand.ExecuteAsync(null);
        Assert.Equal([newer.Path, between.Path, older.Path], view.Kept.Items.Select(i => i.Kept.Path));
        Assert.True(view.IsKept);

        _library.Delete(older);
        await view.Kept.LoadCommand.ExecuteAsync(null);
        Assert.Equal([newer.Path, between.Path], view.Kept.Items.Select(i => i.Kept.Path));
        // Its picture stays, and the user can keep it again.
        Assert.False(view.IsKept);
        Assert.True(view.Kept.CanKeep);
    }

    [Fact]
    public async Task Keep_SaysWhenItCannot()
    {
        await File.WriteAllTextAsync(_folder, "a file in the place of the folder");
        try
        {
            var view = NewView([]);
            view.ShowKept(Example());
            view.IsKept = false;
            await view.Kept.KeepCommand.ExecuteAsync(null);
            Assert.StartsWith("The capture could not be kept.", view.Kept.Error);
            Assert.True(view.Kept.IsEmpty);
        }
        finally
        {
            File.Delete(_folder);
        }
    }

    [Fact]
    public async Task Export_GivesTheCaptureThatShows_AndSaysWhatWentWrong()
    {
        var view = NewView([]);
        view.ShowKept(Example());
        _exportError = "The disk is full.";
        await view.Kept.ExportCommand.ExecuteAsync(null);

        Assert.Equal("The disk is full.", view.Kept.Error);
        Assert.Equal("Pump 2026-12-24_09-30-15", Assert.Single(_exported).FileName);
    }

    [Fact]
    public async Task Share_WritesTheFileInAFolderOfItsOwn()
    {
        var sharer = new Sharer(_folder);
        Assert.Null(await CaptureExport.ShareAsync(Example(), sharer));
        Assert.Null(await CaptureExport.ShareAsync(Example(), sharer));

        Assert.Equal(2, sharer.Shared.Distinct().Count());
        Assert.All(sharer.Shared, path =>
        {
            Assert.Equal("Pump 2026-12-24_09-30-15.csv", Path.GetFileName(path));
            Assert.Equal(501, File.ReadLines(path).Count());
        });
    }

    private CaptureViewModel NewView(IReadOnlyList<LabSignal> signals) =>
        new(_engine, new SignalLabSettings(), () => 0, () => signals, _library, named =>
        {
            _exported.Add(named);
            return Task.FromResult(_exportError);
        });

    /// <summary>50 Hz of 1 mA at 1 kHz, and a second signal with one sample less.</summary>
    private static NamedCapture Example(double level = 0, long? triggerTicks = null)
    {
        double[] seconds = [.. Enumerable.Range(0, 500).Select(n => (n - 125) / 1000.0)];
        var values = Signals.Sine(500, 1000, 50, 0.001);
        var capture = new Capture(Ai0, triggerTicks ?? Trigger, true, level, 1e-4, [new(Ai0, seconds, values), new(Ai1, seconds[..^1], values[..^1])]);
        return new NamedCapture(capture, [new(Ai0, "Pump", Colors.Orange.ToString(), "A"), Named(Ai1, "AI1", "V")]);
    }

    private static CaptureSignal Named(SignalKey key, string name, string unit) => new(key, name, "#FFD3D3D3", unit);

    private static string Csv(NamedCapture named, char delimiter)
    {
        using var writer = new StringWriter();
        CaptureCsv.Write(writer, named, delimiter);
        return writer.ToString();
    }

    private sealed class Sharer(string folder) : IFileSharer
    {
        public List<string> Shared { get; } = [];

        public string ShareDirectory => folder;

        public Task ShareAsync(string path, string mimeType, global::Avalonia.Rect? anchor)
        {
            Shared.Add(path);
            return Task.CompletedTask;
        }
    }
}
