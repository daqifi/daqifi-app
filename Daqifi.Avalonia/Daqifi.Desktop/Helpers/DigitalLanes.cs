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

    /// <summary>The height of a label, in font sizes, below which two labels touch.</summary>
    private const double LABEL_LINE_HEIGHT = 1.25;

    /// <summary>
    /// The share of the plot height, from the bottom, that <paramref name="lanes"/> take: all of it with
    /// no analog trace, else 5 % for each lane, but a quarter to a half in all.
    /// </summary>
    public static double Band(int lanes, bool analogUsed) =>
        analogUsed ? Math.Clamp(0.05 * lanes, 0.25, 0.5) : 1;

    /// <summary>
    /// Each how many lanes one gets a name: 1 when the lanes are as high as a label, else 2 or more, so
    /// that no two names overlap.
    /// </summary>
    public static int LabelEvery(int lanes, double height, double fontSize) =>
        height > 0 ? Math.Max(1, (int)Math.Ceiling(fontSize * LABEL_LINE_HEIGHT * lanes / height)) : 1;
}
