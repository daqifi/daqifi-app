namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The measures of the digital lanes, for the two renderers that draw them: the OxyPlot plots
/// (<see cref="Daqifi.Desktop.Logger.PlotModelFactory.LayOutValueAxes"/>, issue #1278) and the phone's
/// own live plot (<see cref="Daqifi.Avalonia.Views.LivePlot"/>, issue #1313). Both must look the same.
/// </summary>
public static class DigitalLanes
{
    /// <summary>The value at the bottom of a lane. A trace takes 80 % of its lane, so two do not touch.</summary>
    public const double LOWEST = -0.125;

    /// <summary>The value at the top of a lane.</summary>
    public const double HIGHEST = 1.125;

    /// <summary>The space between the lanes and the analog traces, as a share of the plot height.</summary>
    public const double GAP = 0.03;

    /// <summary>
    /// The widest name, in device-independent pixels, that is drawn in full beside a lane. The user can
    /// give a channel a name of any length, and the plot must keep its width; the legend has the full name.
    /// </summary>
    public const double MAX_LABEL_WIDTH = 96;

    /// <summary>The widest name as a share of the plot's width, for a phone.</summary>
    public const double MAX_LABEL_SHARE = 0.2;

    /// <summary>The lane height, in font sizes, that a name gets where there is room for it.</summary>
    private const double LINE_HEIGHT = 1.25;

    /// <summary>The height of a name, in font sizes, below which two names touch.</summary>
    private const double MIN_LINE_HEIGHT = 1.12;

    /// <summary>
    /// The share of the plot height, from the bottom, that <paramref name="lanes"/> take: all of it with
    /// no analog trace, else 7 % for each lane, but a quarter to a half in all.
    /// </summary>
    public static double Band(int lanes, bool analogUsed) =>
        analogUsed ? Math.Clamp(0.07 * lanes, 0.25, 0.5) : 1;

    /// <summary>
    /// The text size of the names, and each how many lanes one gets a name. The text gets smaller with
    /// the lanes, from <paramref name="fontSize"/> to three quarters of it, but not below 9. With 12 px
    /// text each lane of 10.1 pixels or more has its name. Lower ones, such as 16 beside analog channels
    /// in a small window, have a name on each second or third lane, so that no two overlap; the legend
    /// has them all. The phone can put the names in two columns when its legend does not.
    /// </summary>
    public static (double FontSize, int Every) FitLabels(int lanes, double height, double fontSize)
    {
        if (height <= 0 || lanes == 0)
        {
            return (fontSize, 1);
        }

        var laneHeight = height / lanes;
        var size = Math.Clamp(laneHeight / LINE_HEIGHT, SmallestText(fontSize), fontSize);
        return (size, (int)Math.Ceiling(size * MIN_LINE_HEIGHT / laneHeight));
    }

    /// <summary>
    /// The least height for <paramref name="lanes"/> that puts a name on each lane, in
    /// <paramref name="columns"/> columns.
    /// </summary>
    public static double LeastHeight(int lanes, int columns, double fontSize) =>
        lanes * SmallestText(fontSize) * MIN_LINE_HEIGHT / columns;

    /// <summary>The smallest text that <see cref="FitLabels"/> gives to the names.</summary>
    public static double SmallestText(double fontSize) => Math.Min(fontSize, Math.Max(9, 0.75 * fontSize));
}
