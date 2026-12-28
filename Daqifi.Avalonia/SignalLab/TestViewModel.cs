using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The limit of one channel in the table of a test, and what the recording says about it.</summary>
public sealed partial class TestLimitViewModel(ChannelLimit limit, string board, Action<TestLimitViewModel> changed, Action<TestLimitViewModel> removed, Action<LimitEvent> chosen)
    : ObservableObject
{
    private LimitEvent? _first;
    private string? _measuredSerial;

    public ChannelLimit Limit { get; private set; } = limit;

    public string Channel => Limit.Channel;

    /// <summary>
    /// The device when the test has more than one, or an empty text. The report has the same number for it. While there is a result,
    /// this is the device that was measured, which can be another one than the device of the limit.
    /// </summary>
    public string Board =>
        board.Length == 0 ? string.Empty
        : _measuredSerial is { } measured && measured != Limit.DeviceSerial
            ? $"{board}, {DeviceSerials.ToDisplay(measured)}\nin place of {DeviceSerials.ToDisplay(Limit.DeviceSerial)}"
        : $"{board}, {DeviceSerials.ToDisplay(Limit.DeviceSerial)}";

    public string Unit => Limit.Unit;

    private string Name => board.Length == 0 ? Channel : $"{Channel} of {board}";

    public string LowName => $"Lowest value of {Name}";

    public string HighName => $"Highest value of {Name}";

    public string RemoveName => $"Remove the limit of {Name}";

    public string ShowName => $"Show on the plot where {Name} was past the limit first";

    public string LowText { get => TextOf(Limit.Low); set => Change(Limit with { Low = LimitsViewModel.Read(value, Limit.Low) }); }

    public string HighText { get => TextOf(Limit.High); set => Change(Limit with { High = LimitsViewModel.Read(value, Limit.High) }); }

    /// <summary>Null while nothing is known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerdictText), nameof(IsPass), nameof(IsFail), nameof(IsIncomplete))]
    private TestVerdict? _verdict;

    /// <summary>The lowest and the highest value that the recording has.</summary>
    [ObservableProperty]
    private string _measured = string.Empty;

    /// <summary>When it was past the limit, or why it could not be checked.</summary>
    [ObservableProperty]
    private string _detail = string.Empty;

    public string VerdictText => TestText.Of(Verdict);

    public bool IsPass => Verdict == TestVerdict.Pass;

    public bool IsFail => Verdict == TestVerdict.Fail;

    public bool IsIncomplete => Verdict == TestVerdict.Incomplete;

    [RelayCommand]
    private void Remove() => removed(this);

    [RelayCommand]
    private void ShowFirst()
    {
        if (_first is { } first) { chosen(first); }
    }

    internal void Show(ChannelResult? result, long origin)
    {
        _first = result?.First;
        _measuredSerial = result?.Signal?.DeviceSerial;
        OnPropertyChanged(nameof(Board));
        Verdict = result?.Verdict;
        Measured = result is null ? string.Empty : TestText.Measured(result);
        Detail = result is null ? string.Empty : TestText.Detail(result, origin);
    }

    private void Change(ChannelLimit limit)
    {
        if (limit == Limit) { return; }
        Limit = limit;
        OnPropertyChanged(nameof(LowText));
        OnPropertyChanged(nameof(HighText));
        changed(this);
    }

    private static string TextOf(double? level) => level?.ToString("R", CultureInfo.CurrentCulture) ?? string.Empty;
}

/// <summary>What the table and the report say of a result.</summary>
internal static class TestText
{
    public static string Of(TestVerdict? verdict) => verdict switch
    {
        TestVerdict.Pass => "PASS",
        TestVerdict.Fail => "FAIL",
        TestVerdict.Incomplete => "INCOMPLETE",
        _ => string.Empty,
    };

    public static string Measured(ChannelResult result) => result.Samples.Count == 0 ? "–"
        : $"{RecordedTest.TextOf(result.Samples.Minimum, result.Limit)} to {RecordedTest.TextOf(result.Samples.Maximum, result.Limit)}";

    /// <param name="origin">The time of 0 on the axis of the plot.</param>
    public static string Detail(ChannelResult result, long origin)
    {
        if (result.Problem.Length > 0) { return result.Problem; }
        var parts = new List<string>();
        if (result.First is { } first)
        {
            // It was longer than what the samples show.
            var about = first.IsOpen ? "at least " : string.Empty;
            var samples = result.Samples;
            var interval = (samples.LastTicks - samples.FirstTicks) / (double)TimeSpan.TicksPerMillisecond / Math.Max(1, samples.Count - 1);
            var at = ElapsedTimeFormat.FormatPrecise(
                (first.FromTicks - origin) / (double)TimeSpan.TicksPerMillisecond, CultureInfo.CurrentCulture, sampleIntervalMs: interval);
            parts.Add(result.Times == 1
                ? $"Past the limit one time, at {at} for {about}{Length(result.PastTicks)}."
                : $"Past the limit {result.Times.ToString("N0", CultureInfo.CurrentCulture)} times, {Length(result.PastTicks)} in all. The first time is at {at}.");
        }

        if (result.Gaps > 0)
        {
            parts.Add(result.Gaps == 1
                ? $"No samples for {Length(result.GapTicks)}, so that time is not checked."
                : $"No samples in {result.Gaps.ToString("N0", CultureInfo.CurrentCulture)} places, {Length(result.GapTicks)} in all, so that time is not checked.");
        }

        return string.Join(' ', parts);
    }

    /// <summary>What the user must know of the recording itself, or an empty text.</summary>
    public static string Recording(RecordingFacts? facts)
    {
        var parts = new List<string>();
        if (facts is { IsComplete: false }) { parts.Add("The recording is not complete, because its import stopped before the end."); }
        if (facts is { Missing.Length: > 0 }) { parts.Add($"Samples are missing from the recording: {facts.Missing}."); }
        return string.Join(' ', parts);
    }

    public static string Length(long ticks) => LabFormat.Duration(ticks / (double)TimeSpan.TicksPerSecond);
}

/// <summary>The tests of the user, and whether the recording passes the one that is selected.</summary>
public sealed partial class TestViewModel : ObservableObject
{
    private readonly LimitSetStore _store;
    private readonly Func<string, IRecording, RecordedTest, long, bool, Task<string?>> _export;
    private bool _isLoaded;
    private bool _isFilling;
    private LabSignal? _signal;
    private Guid? _wanted;
    private (IRecording Recording, RecordedTest Result, long Origin)? _shown;

    /// <param name="export">Writes the report, for tests.</param>
    public TestViewModel(LimitSetStore store, Func<string, IRecording, RecordedTest, long, bool, Task<string?>>? export = null)
    {
        _store = store;
        _export = export ?? TestReportExport.RunAsync;
    }

    /// <summary>The limits are others now, or another test is selected.</summary>
    public event Action? Changed;

    /// <summary>The user wants to see on the plot where a channel failed.</summary>
    internal event Action<LimitEvent>? FailureChosen;

    public ObservableCollection<LimitSet> Tests { get; } = [];

    /// <summary>One row for each limit.</summary>
    public ObservableCollection<TestLimitViewModel> Rows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTest), nameof(Name), nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(AskToDeleteCommand), nameof(AddLimitCommand))]
    private LimitSet? _selected;

    /// <summary>Null while nothing is known: a verdict of the limits from before must not stay.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerdictText), nameof(HasVerdict), nameof(IsPass), nameof(IsFail), nameof(IsIncomplete), nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private TestVerdict? _verdict;

    /// <summary>How many channels passed, and what is not right with the recording.</summary>
    [ObservableProperty]
    private string _summary = string.Empty;

    /// <summary>What went wrong, or an empty text.</summary>
    [ObservableProperty]
    private string _problem = string.Empty;

    /// <summary>
    /// The report names the device by its serial number. For one report only, because a report is often sent to others, and a
    /// box that stays checked is easy to miss at the next recording.
    /// </summary>
    [ObservableProperty]
    private bool _isSerialInReport;

    /// <summary>The app asks if it may delete the test.</summary>
    [ObservableProperty]
    private bool _isAskingToDelete;

    public bool HasTest => Selected is not null;

    public bool HasVerdict => Verdict is not null;

    public string VerdictText => TestText.Of(Verdict);

    public bool IsPass => Verdict == TestVerdict.Pass;

    public bool IsFail => Verdict == TestVerdict.Fail;

    public bool IsIncomplete => Verdict == TestVerdict.Incomplete;

    /// <summary>The name of the test. An empty one changes nothing.</summary>
    public string Name
    {
        get => Selected?.Name ?? string.Empty;
        set
        {
            if (Selected is not { } test || string.IsNullOrWhiteSpace(value) || value.Trim() == test.Name) { return; }
            // The result has the name too, for the report.
            Replace(test with { Name = value.Trim() });
        }
    }

    public string AddText => _signal is { } signal ? $"Add limit for {signal.Name}" : "Add limit";

    /// <summary>What to do next when there are no limits.</summary>
    public string Hint => Selected is { Limits.Count: > 0 } ? string.Empty
        : "A test checks the whole recording against your limits. Choose a channel above and add its limit. You can use the test again on each recording.";

    [RelayCommand]
    private void New() => Add(new LimitSet(Guid.NewGuid(), NextName(), []));

    [RelayCommand(CanExecute = nameof(CanAddLimit))]
    private void AddLimit()
    {
        if (_signal is not { } signal) { return; }
        if (Selected is null) { New(); }
        var test = Selected!;
        Replace(test with { Limits = [.. test.Limits, new ChannelLimit(signal.Identity.Name, signal.Identity.DeviceSerial, signal.Unit, null, null)] });
    }

    /// <summary>One limit for each channel. A second one would only say something else about the same thing.</summary>
    private bool CanAddLimit => _signal is { } signal
        && Selected?.Limits.Any(l => l.Channel == signal.Identity.Name && l.DeviceSerial == signal.Identity.DeviceSerial) != true;

    [RelayCommand(CanExecute = nameof(HasTest))]
    private void AskToDelete() => IsAskingToDelete = true;

    [RelayCommand]
    private void KeepTest() => IsAskingToDelete = false;

    [RelayCommand]
    private void Delete()
    {
        IsAskingToDelete = false;
        if (Selected is not { } test) { return; }
        _store.Delete(test.Id);
        var at = Tests.IndexOf(test);
        Tests.Remove(test);
        Selected = Tests.Count == 0 ? null : Tests[Math.Clamp(at, 0, Tests.Count - 1)];
    }

    [RelayCommand(CanExecute = nameof(HasVerdict))]
    private async Task Export()
    {
        if (_shown is not var (recording, result, origin)) { return; }
        Problem = string.Empty;
        Problem = await _export(result.Test.Name, recording, result, origin, IsSerialInReport) ?? string.Empty;
        // After a problem the user tries again and wants the same report.
        if (Problem.Length == 0) { IsSerialInReport = false; }
    }

    /// <summary>The channel that a new limit is for.</summary>
    internal void Show(LabSignal? signal)
    {
        _signal = signal;
        OnPropertyChanged(nameof(AddText));
        AddLimitCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Selects the test that the user had for a recording. When it is not there any more, nothing changes.</summary>
    internal void Restore(Guid? id)
    {
        _wanted = id;
        if (_isLoaded) { SelectWanted(); }
    }

    /// <summary>Reads the tests the first time that somebody looks at them.</summary>
    internal void Load()
    {
        if (_isLoaded) { return; }
        _isLoaded = true;
        foreach (var test in _store.Load()) { Tests.Add(test); }
        SelectWanted();
        if (Selected is null) { SelectQuietly(Tests.FirstOrDefault()); }
    }

    internal void Show(IRecording recording, RecordedTest result, long origin)
    {
        _shown = (recording, result, origin);
        for (var i = 0; i < Rows.Count; i++) { Rows[i].Show(result.Channels.ElementAtOrDefault(i), origin); }
        Verdict = result.Verdict;
        var passed = result.Channels.Count(c => c.Verdict == TestVerdict.Pass);
        var channels = $"{passed} of {result.Channels.Count} {(result.Channels.Count == 1 ? "channel passes" : "channels pass")}.";
        Summary = string.Join(' ', new[] { channels, TestText.Recording(result.Facts) }.Where(t => t.Length > 0));
        Problem = string.Empty;
    }

    internal void ShowNothing(string problem)
    {
        _shown = null;
        Verdict = null;
        (Summary, Problem) = (string.Empty, problem);
        foreach (var row in Rows) { row.Show(null, 0); }
    }

    partial void OnSelectedChanged(LimitSet? value)
    {
        if (!_isFilling) { Fill(); }
    }

    private void Fill()
    {
        IsAskingToDelete = false;
        Rows.Clear();
        foreach (var limit in Selected?.Limits ?? []) { Rows.Add(new TestLimitViewModel(limit, Selected!.BoardOf(limit), OnLimitChanged, Remove, first => FailureChosen?.Invoke(first))); }
        ShowNothing(string.Empty);
        Changed?.Invoke();
    }

    private void OnLimitChanged(TestLimitViewModel row)
    {
        if (Selected is { } test) { Replace(test with { Limits = [.. Rows.Select(r => r.Limit)] }); }
    }

    private void Remove(TestLimitViewModel row)
    {
        if (Selected is { } test) { Replace(test with { Limits = [.. Rows.Where(r => r != row).Select(r => r.Limit)] }); }
    }

    private void Add(LimitSet test)
    {
        Load();
        _store.Save(test);
        Tests.Add(test);
        Selected = test;
    }

    /// <summary>Another version of the selected test. The rows stay when their limits do, so the box that the user is in keeps the focus.</summary>
    private void Replace(LimitSet test)
    {
        _store.Save(test);
        _isFilling = true;
        Tests[Tests.IndexOf(Selected!)] = test;
        Selected = test;
        _isFilling = false;
        if (test.Limits.SequenceEqual(Rows.Select(r => r.Limit)))
        {
            ShowNothing(string.Empty);
            Changed?.Invoke();
        }
        else
        {
            Fill();
        }
    }

    private void SelectWanted()
    {
        if (Tests.FirstOrDefault(t => t.Id == _wanted) is { } test) { SelectQuietly(test); }
    }

    /// <summary>Selects a test before the lab computes, which it does next.</summary>
    private void SelectQuietly(LimitSet? test)
    {
        if (test == Selected) { return; }
        var changed = Changed;
        Changed = null;
        Selected = test;
        Changed = changed;
    }

    private string NextName()
    {
        for (var n = Tests.Count + 1; ; n++)
        {
            var name = $"Test {n.ToString(CultureInfo.CurrentCulture)}";
            if (Tests.All(t => t.Name != name)) { return name; }
        }
    }
}
