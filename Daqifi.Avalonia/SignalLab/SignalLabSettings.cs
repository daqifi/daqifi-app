using System.Text.Json;
using System.Text.Json.Serialization;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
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

/// <summary>
/// Keeps <see cref="SignalLabSettings"/> in a file in the data folder. A missing file gives the defaults.
/// A failed save is logged and never stops the lab.
/// </summary>
public sealed class SignalLabSettingsStore(string path)
{
    public const string FileName = "SignalLab.json";

    public static SignalLabSettingsStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FileName));

    public SignalLabSettings Load()
    {
        try
        {
            if (!File.Exists(path)) { return new SignalLabSettings(); }
            return JsonSerializer.Deserialize(File.ReadAllText(path), SignalLabJson.Default.SignalLabSettings) ?? new SignalLabSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.Instance.Warning(ex, $"Could not read the signal lab settings from '{path}'; using the defaults.");
            return new SignalLabSettings();
        }
    }

    public void Save(SignalLabSettings settings)
    {
        try
        {
            AppDataFile.WriteAtomically(path, temporary =>
                File.WriteAllText(temporary, JsonSerializer.Serialize(settings, SignalLabJson.Default.SignalLabSettings)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, $"Could not save the signal lab settings to '{path}'.");
        }
    }
}

/// <summary>Source-generated JSON, so the trimmer of the iOS head has nothing to warn about.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SignalLabSettings))]
internal sealed partial class SignalLabJson : JsonSerializerContext;
