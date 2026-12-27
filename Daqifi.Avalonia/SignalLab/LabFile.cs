using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.SignalLab;

/// <summary>
/// A small JSON file in the data folder. A missing file gives the defaults. A failed save is logged and never
/// stops the lab. A damaged file is moved to another name, and is not written over: the user can still read it.
/// </summary>
internal sealed class LabFile<T>(string path, JsonTypeInfo<T> type) where T : class, new()
{
    /// <summary>
    /// The file is there and could not be read, or is damaged and could not be moved. To save now would delete what is in it.
    /// </summary>
    private bool _isLocked;

    public T Load() => Read() ?? new T();

    public void Save(T value)
    {
        if (!_isLocked) { Try(() => Write(value)); }
    }

    /// <summary>
    /// Changes what is in the file now, which another copy of the app can have written. Without the lock, each copy
    /// would drop what the other one saved.
    /// </summary>
    /// <param name="change">Gets what is in the file, or null when it was damaged and is now at another name.</param>
    public void Update(Func<T?, T> change) => Try(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = AppDataFile.HoldWriteLock(path);
        var inFile = Read();
        if (!_isLocked) { Write(change(inFile)); }
    });

    private T? Read()
    {
        _isLocked = false;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) ?? new T() : new T();
        }
        catch (JsonException ex)
        {
            var aside = AppDataFile.MoveAside(path, $"{path}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}");
            _isLocked = aside is null;
            AppLogger.Instance.Warning(ex, aside is null
                ? $"'{path}' is damaged and could not be moved; using the defaults, and not saving them."
                : $"'{path}' is damaged; using the defaults. It is now '{aside}'.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _isLocked = true;
            AppLogger.Instance.Warning(ex, $"Could not read '{path}'; using the defaults, and not saving them.");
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
