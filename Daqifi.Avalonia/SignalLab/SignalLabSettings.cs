using System.Text.Json.Serialization;
using Daqifi.Desktop.Common;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>What the signal lab keeps between runs of the app. The defaults are what a new install shows.</summary>
public sealed record SignalLabSettings
{
    public bool IsOpen { get; init; }
    public LabTool Tool { get; init; }
    public WindowKind Window { get; init; }
    public int Length { get; init; } = new SpectrumSettings().Length;
    public SpectrumAveraging Averaging { get; init; }
    public int AverageFrames { get; init; } = 1;
    public bool IsDecibels { get; init; } = true;
    public bool IsLogFrequency { get; init; }
    public bool IsOverTime { get; init; }

    /// <summary>The frequencies that the spectrum shows, or null for an end that the user did not give.</summary>
    public double? SpectrumFromHz { get; init; }
    public double? SpectrumToHz { get; init; }
    public int HistogramSeconds { get; init; } = 10;
    public TriggerKind TriggerKind { get; init; }
    public TriggerMode TriggerMode { get; init; }
    public int CaptureSamples { get; init; } = 1000;
    public int PercentBefore { get; init; } = 25;
    public IReadOnlyList<MathDefinition> Math { get; init; } = [];
    public IReadOnlyList<AlarmDefinition> Alarms { get; init; } = [];
    public bool AlarmSound { get; init; }
    public bool AlarmNotification { get; init; }
}

/// <summary>Keeps <see cref="SignalLabSettings"/> in a file in the data folder.</summary>
public sealed class SignalLabSettingsStore(string path)
{
    public const string FileName = "SignalLab.json";

    private readonly LabFile<SignalLabSettings> _file = new(path, SignalLabJson.Default.SignalLabSettings);

    public static SignalLabSettingsStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FileName));

    public SignalLabSettings Load() => _file.Load();

    public void Save(SignalLabSettings settings) => _file.Save(settings);
}

/// <summary>Source-generated JSON, so the trimmer of the iOS head has nothing to warn about.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SignalLabSettings))]
[JsonSerializable(typeof(RecordedLabStates))]
[JsonSerializable(typeof(LimitSetFile))]
internal sealed partial class SignalLabJson : JsonSerializerContext;
