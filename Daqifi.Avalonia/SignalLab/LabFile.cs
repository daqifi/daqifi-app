using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.SignalLab;

/// <summary>
/// A small JSON file in the data folder. A missing file gives the defaults. A failed save is logged and never
/// stops the lab.
/// </summary>
internal sealed class LabFile<T>(string path, JsonTypeInfo<T> type) where T : class, new()
{
    public T Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? new T() : new T();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.Instance.Warning(ex, $"Could not read '{path}'; using the defaults.");
            return new T();
        }
    }

    public void Save(T value)
    {
        try
        {
            AppDataFile.WriteAtomically(path, temporary => File.WriteAllText(temporary, JsonSerializer.Serialize(value, type)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, $"Could not save '{path}'.");
        }
    }
}
