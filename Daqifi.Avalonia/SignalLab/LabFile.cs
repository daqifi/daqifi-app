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
    public T Load() => Read() ?? new T();

    public void Save(T value) => Try(() => Write(value));

    /// <summary>
    /// Changes what is in the file now, which another copy of the app can have written. Without the lock, each copy
    /// would drop what the other one saved.
    /// </summary>
    /// <param name="change">Gets what is in the file, or null when it could not be read.</param>
    public void Update(Func<T?, T> change) => Try(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = AppDataFile.HoldWriteLock(path);
        Write(change(Read()));
    });

    private T? Read()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? new T() : new T();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.Instance.Warning(ex, $"Could not read '{path}'; using the defaults.");
            return null;
        }
    }

    private void Write(T value) =>
        AppDataFile.WriteAtomically(path, temporary => File.WriteAllText(temporary, JsonSerializer.Serialize(value, type)));

    private void Try(Action save)
    {
        try
        {
            save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, $"Could not save '{path}'.");
        }
    }
}
