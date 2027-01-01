using System.Text.Json.Serialization;
using Daqifi.Desktop.Common;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What the lab showed for one recording: the tool, the channel, and the settings of each tool.</summary>
public sealed record RecordedLabState
{
    public Guid Recording { get; init; }
    public RecordedTool Tool { get; init; }
    public SignalKey? Signal { get; init; }
    public WindowKind Window { get; init; }

    /// <summary>The samples in a frame of the spectrum, or 0 in a file that is older than this.</summary>
    public int Length { get; init; }
    public bool IsPeakHold { get; init; }
    public bool IsDecibels { get; init; } = true;
    public bool IsLogFrequency { get; init; }
    public bool IsOverTime { get; init; }
    public double? SpectrumFromHz { get; init; }
    public double? SpectrumToHz { get; init; }
    public TriggerKind TriggerKind { get; init; }
    public double? TriggerLevel { get; init; }
    public double? TriggerHysteresis { get; init; }
    public int CaptureSamples { get; init; }
    public int PercentBefore { get; init; }
    public AlarmKind LimitKind { get; init; }
    public double? LimitLevel { get; init; }
    public double LimitHysteresis { get; init; }

    /// <summary>The tool was the bands, and <see cref="Tool"/> is the spectrum: see <see cref="IsTest"/>.</summary>
    public bool IsBands { get; init; }
    public BandKind BandKind { get; init; } = BandKind.ThirdOctave;
    public string OwnBands { get; init; } = string.Empty;
    public bool IsBandsDecibels { get; init; } = true;

    /// <summary>The value that is 0 dB in the bands, or null for 1.</summary>
    public double? BandReference { get; init; }

    /// <summary>The tool was the peaks, and <see cref="Tool"/> is the spectrum: see <see cref="IsTest"/>.</summary>
    public bool IsPeaks { get; init; }
    public bool IsPeaksDecibels { get; init; } = true;

    /// <summary>
    /// The tool was the test, and <see cref="Tool"/> is the limits. An older app would not know the name of the test, and
    /// would take the file for a damaged one.
    /// </summary>
    public bool IsTest { get; init; }

    /// <summary>The test that was selected.</summary>
    public Guid? TestId { get; init; }
}

/// <summary>The file of <see cref="RecordedLabStore"/>.</summary>
public sealed record RecordedLabStates
{
    public IReadOnlyList<RecordedLabState> Recordings { get; init; } = [];
}

/// <summary>
/// Keeps a <see cref="RecordedLabState"/> for each recording that the user looked at with the lab, the newest
/// first. It is a file of its own and not a part of the recording: a recording is what the device measured,
/// and to look at it does not change it.
/// </summary>
/// <param name="most">The number of recordings that it keeps. The oldest one goes out.</param>
public sealed class RecordedLabStore(string path, int most = 200)
{
    public const string FileName = "SignalLabRecordings.json";

    private readonly LabFile<RecordedLabStates> _file = new(path, SignalLabJson.Default.RecordedLabStates);
    private readonly Lock _gate = new();
    private IReadOnlyList<RecordedLabState>? _states;

    public static RecordedLabStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FileName));

    /// <summary>What the lab showed for <paramref name="recording"/>, or null.</summary>
    public RecordedLabState? Of(Guid recording)
    {
        lock (_gate) { return States.FirstOrDefault(s => s.Recording == recording); }
    }

    /// <summary>What the lab showed last, for the settings of a recording that is new.</summary>
    public RecordedLabState? Newest
    {
        get
        {
            lock (_gate) { return States.FirstOrDefault(); }
        }
    }

    public void Save(RecordedLabState state)
    {
        lock (_gate)
        {
            if (States.FirstOrDefault() == state) { return; }
            _states = WithNew(States);
            _file.Update(inFile => new RecordedLabStates { Recordings = _states = WithNew(inFile is null ? _states : inFile.Recordings ?? []) });
        }

        IReadOnlyList<RecordedLabState> WithNew(IReadOnlyList<RecordedLabState> states) =>
            [state, .. states.Where(s => s.Recording != state.Recording).Take(most - 1)];
    }

    private IReadOnlyList<RecordedLabState> States => _states ??= _file.Load().Recordings ?? [];
}
