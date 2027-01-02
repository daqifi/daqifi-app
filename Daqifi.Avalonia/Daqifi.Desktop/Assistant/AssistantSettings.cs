using Daqifi.Desktop.Common;
using Daqifi.SignalLab;

namespace Daqifi.Desktop.Assistant;

/// <summary>Whether an assistant may connect. The default is no.</summary>
internal sealed record AssistantSettings
{
    public bool IsAllowed { get; init; }
}

internal sealed class AssistantSettingsStore(string path)
{
    private readonly LabFile<AssistantSettings> _file = new(path, AssistantJson.Default.AssistantSettings);

    public static AssistantSettingsStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, "Assistant.json"));

    public AssistantSettings Load() => _file.Load();

    public void Save(AssistantSettings settings) => _file.Save(settings);
}
