using System.Globalization;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// One choice of the Live Graph's time window: how much time the X axis shows while it follows the
/// live edge. <c>0</c> is Auto, the axis fitting everything buffered (the behaviour before issue #499).
/// </summary>
public sealed record LiveGraphWindow(int Seconds)
{
    public static LiveGraphWindow Auto { get; } = new(0);

    /// <summary>The choices the plot settings offer, in the order shown.</summary>
    public static IReadOnlyList<LiveGraphWindow> All { get; } = [Auto, new(5), new(10), new(30), new(60)];

    /// <summary>The choice for <paramref name="seconds"/>, or Auto when it is not one of <see cref="All"/>.</summary>
    public static LiveGraphWindow FromSeconds(int seconds) => All.FirstOrDefault(w => w.Seconds == seconds) ?? Auto;

    /// <summary>The label the plot settings show.</summary>
    public override string ToString() => Seconds == 0 ? "Auto" : $"{Seconds} s";
}

/// <summary>The Live Graph settings that are kept between runs. The defaults are what a new install shows.</summary>
public sealed record LiveGraphSettings(
    int WindowSeconds = 0,
    int Precision = 4,
    bool MajorXGrid = true,
    bool MinorXGrid = false,
    bool MajorYGrid = true,
    bool MinorYGrid = false)
{
    public const int MAX_PRECISION = 10;
}

/// <summary>
/// Keeps <see cref="LiveGraphSettings"/> in a small <c>key=value</c> text file in the app data
/// directory, which follows <c>DAQIFI_DATA_DIR</c>. A missing, unreadable or partly bad file gives the
/// defaults for what it lacks; a failed save is logged and never stops the plot.
/// </summary>
public sealed class LiveGraphSettingsStore(string path)
{
    public const string FILE_NAME = "LiveGraphSettings.txt";

    /// <summary>The store the app uses: <see cref="FILE_NAME"/> in <see cref="AppDataPaths.DataDirectory"/>.</summary>
    public static LiveGraphSettingsStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FILE_NAME));

    public LiveGraphSettings Load()
    {
        var settings = new LiveGraphSettings();
        string[] lines;
        try
        {
            if (!File.Exists(path))
            {
                return settings;
            }

            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, $"Could not read the Live Graph settings from '{path}'; using the defaults.");
            return settings;
        }

        foreach (var line in lines)
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var value = line[(separator + 1)..].Trim();
            var isInt = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number);
            var isBool = bool.TryParse(value, out var flag);
            settings = line[..separator].Trim() switch
            {
                "window" when isInt => settings with { WindowSeconds = LiveGraphWindow.FromSeconds(number).Seconds },
                "precision" when isInt => settings with { Precision = Math.Clamp(number, 0, LiveGraphSettings.MAX_PRECISION) },
                "majorXGrid" when isBool => settings with { MajorXGrid = flag },
                "minorXGrid" when isBool => settings with { MinorXGrid = flag },
                "majorYGrid" when isBool => settings with { MajorYGrid = flag },
                "minorYGrid" when isBool => settings with { MinorYGrid = flag },
                _ => settings
            };
        }

        return settings;
    }

    public void Save(LiveGraphSettings settings)
    {
        var text = string.Join('\n',
            $"window={settings.WindowSeconds.ToString(CultureInfo.InvariantCulture)}",
            $"precision={settings.Precision.ToString(CultureInfo.InvariantCulture)}",
            $"majorXGrid={settings.MajorXGrid}",
            $"minorXGrid={settings.MinorXGrid}",
            $"majorYGrid={settings.MajorYGrid}",
            $"minorYGrid={settings.MinorYGrid}") + "\n";
        try
        {
            // Write aside and move into place, so a crash mid-write never leaves half a file.
            var temp = path + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, $"Could not save the Live Graph settings to '{path}'.");
        }
    }
}
