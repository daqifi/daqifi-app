using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The lab shows a recording again as the user left it.</summary>
public sealed class RecordedLabStateTests : IDisposable
{
    private static readonly SignalKey First = new("SN1", "AI0");
    private static readonly SignalKey Second = new("SN1", "AI1");
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"recorded-lab-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + ".lock");
    }

    [Fact]
    public async Task EachRecording_HasItsOwnSettings_AlsoAfterANewStart()
    {
        var (pump, fan) = (Recording(), Recording());
        var lab = Lab();
        Open(lab, pump);
        lab.SelectedSignal = lab.Signals[1];
        lab.IsLimits = true;
        lab.Limits.LevelText = "0.5";
        lab.Limits.HysteresisText = "0.1";
        lab.Limits.Kind = LimitsViewModel.KindChoices[1];
        lab.Capture.Level = 0.7;
        lab.Capture.Kind = CaptureViewModel.KindChoices[1];
        lab.Spectrum.IsPeakHold = true;
        lab.Spectrum.IsDecibels = false;
        lab.Spectrum.IsOverTime = true;
        (lab.Spectrum.FromText, lab.Spectrum.ToText) = ("20", "150.5");
        lab.Spectrum.Length = SpectrumViewModel.LengthChoices[^1];

        Open(lab, fan);
        lab.Spectrum.Length = SpectrumViewModel.LengthChoices[2];
        lab.IsHistogram = true;
        lab.SelectedSignal = lab.Signals[0];
        lab.Capture.Level = -0.2;
        lab.IsOpen = false;
        await lab.Work;

        var next = Lab();
        Open(next, pump);
        Assert.Equal((RecordedTool.Limits, Second), (next.Tool, next.SelectedSignal!.Identity));
        Assert.Equal((AlarmKind.Below, 0.5, 0.1), (next.Limits.Kind.Value, next.Limits.Level, next.Limits.Hysteresis));
        Assert.Equal((TriggerKind.Falling, 0.7), (next.Capture.Kind.Value, next.Capture.Level));
        Assert.Equal((true, false, 65_536), (next.Spectrum.IsPeakHold, next.Spectrum.IsDecibels, next.Spectrum.Length.Value));
        Assert.True(next.Spectrum.IsOverTime);
        Assert.Equal(new FrequencyRange(20, 150.5), next.Spectrum.Range);
        await next.Work;
        Assert.True(next.Limits.HasRows);

        Open(next, fan);
        Assert.Equal((RecordedTool.Histogram, First, -0.2), (next.Tool, next.SelectedSignal!.Identity, next.Capture.Level));
        Assert.Equal(1024, next.Spectrum.Length.Value);
    }

    /// <summary>A level is of one signal of one test. The other settings are how this user likes to look.</summary>
    [Fact]
    public void ANewRecording_StartsWithTheLastSettings_WithoutTheirLevels()
    {
        var lab = Lab();
        Open(lab, Recording());
        lab.IsCapture = true;
        lab.Capture.Level = 0.7;
        lab.Capture.Samples = CaptureViewModel.SamplesChoices[1];
        lab.IsOpen = false;

        var next = Lab();
        Open(next, Recording());
        Assert.Equal((RecordedTool.Capture, 200, (double?)null), (next.Tool, next.Capture.Samples.Value, next.Capture.Level));
    }

    /// <summary>The user compares two tests with the same limit.</summary>
    [Fact]
    public void ANewRecording_KeepsTheLevelsOfTheOneBefore_InOneRunOfTheApp()
    {
        var lab = Lab();
        Open(lab, Recording());
        (lab.Limits.Level, lab.Capture.Level) = (0.5, 0.7);
        Open(lab, Recording());
        Assert.Equal((0.5, 0.7), (lab.Limits.Level, lab.Capture.Level));
    }

    [Fact]
    public async Task AChange_IsWrittenAMomentLater_AndADragOnlyOnce()
    {
        var recording = Recording();
        var lab = Lab();
        Open(lab, recording);
        lab.IsCapture = true;
        for (var level = 0; level <= 10; level++) { lab.Capture.Level = level / 10.0; }
        Assert.False(File.Exists(_path));
        await lab.Saving;
        Assert.Equal(1, new RecordedLabStore(_path).Of(recording.Id!.Value)!.TriggerLevel);
    }

    /// <summary>To zoom out helps in a small part. It does not help when the link lost samples everywhere.</summary>
    [Theory]
    [InlineData(200, 0, "Zoom out to see it")]
    [InlineData(2000, 100, "Too many samples are missing")]
    public async Task NoSpectrum_SaysWhy(int count, int loseEach, string why)
    {
        var frames = Enumerable.Range(0, count).Where(n => loseEach == 0 || n % loseEach != 0).ToArray();
        var lab = Lab();
        Open(lab, new ArrayRecording([.. frames.Select(n => Math.Sin(n / 5.0))], [.. frames.Select(n => ArrayRecording.T0 + n * TimeSpan.TicksPerMillisecond)]) { Id = Guid.NewGuid() });
        lab.SetRange(ArrayRecording.T0, ArrayRecording.T0 + count * TimeSpan.TicksPerMillisecond);
        lab.IsSpectrum = true;
        await lab.Work;
        Assert.False(lab.Spectrum.HasResult);
        Assert.Contains(why, lab.Spectrum.Message);
    }

    /// <summary>To look at the plot of a recording, with the lab closed, writes nothing.</summary>
    [Fact]
    public void AClosedLab_WritesNothing()
    {
        var lab = Lab();
        lab.SetRecording(Recording(), Signals());
        lab.SetRange(ArrayRecording.T0, ArrayRecording.T0 + TimeSpan.TicksPerSecond);
        lab.SetRecording(null, []);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void TheFile_HasAnEnd_AndTheOldestRecordingGoesOut()
    {
        var store = new RecordedLabStore(_path, most: 3);
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids) { store.Save(new RecordedLabState { Recording = id }); }
        store.Save(new RecordedLabState { Recording = ids[2], Tool = RecordedTool.Limits });

        var read = new RecordedLabStore(_path, most: 3);
        Assert.Null(read.Of(ids[0]));
        Assert.All(ids[1..], id => Assert.NotNull(read.Of(id)));
        Assert.Equal((ids[2], RecordedTool.Limits), (read.Newest!.Recording, read.Newest.Tool));
    }

    /// <summary>Two copies of the app are open. Each one saves another recording, and none may lose that of the other.</summary>
    [Fact]
    public void TwoCopiesOfTheApp_KeepTheRecordingsOfEachOther()
    {
        var (one, two) = (new RecordedLabStore(_path), new RecordedLabStore(_path));
        var (a, b) = (new RecordedLabState { Recording = Guid.NewGuid(), LimitLevel = 1.25 }, new RecordedLabState { Recording = Guid.NewGuid(), LimitLevel = 2.25 });
        Assert.Null(one.Newest);
        Assert.Null(two.Newest);
        one.Save(a);
        two.Save(b);
        one.Save(a with { LimitLevel = 1.5 });
        var read = new RecordedLabStore(_path);
        Assert.Equal((1.5, 2.25), (read.Of(a.Recording)?.LimitLevel, read.Of(b.Recording)?.LimitLevel));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "Recordings": [ { "Tool": "Oscilloscope" } ] }""")]
    [InlineData("""{ "Recordings": null }""")]
    public void ABrokenFile_GivesTheDefaults(string text)
    {
        File.WriteAllText(_path, text);
        var lab = Lab();
        Open(lab, Recording());
        Assert.Equal((RecordedTool.Spectrum, First), (lab.Tool, lab.SelectedSignal!.Identity));
    }

    private static ArrayRecording Recording() =>
        new(SignalLab.Signals.Sine(3000, 1000, 10, 1)) { Id = Guid.NewGuid() };

    private static LabSignal[] Signals() => [new(First, Brushes.Red, "V"), new(Second, Brushes.Blue, "V")];

    private static void Open(RecordedLabViewModel lab, IRecording recording)
    {
        lab.SetRecording(recording, Signals());
        lab.SetRange(ArrayRecording.T0, ArrayRecording.T0 + 3 * TimeSpan.TicksPerSecond);
        lab.IsOpen = true;
    }

    private RecordedLabViewModel Lab() =>
        new(action => action(), new CaptureLibrary(Path.Combine(Path.GetTempPath(), "no-captures")), _ => null, new RecordedLabStore(_path));
}
