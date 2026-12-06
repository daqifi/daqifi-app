using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Scales the app's type ramp by the phone's system font size (#865).
/// </summary>
/// <remarks>
/// Avalonia does not apply Android's font scale by itself, so the views drew every size at
/// 1.0 whatever the user picked in Settings. The views read the ramp through
/// <c>DynamicResource</c>, so writing scaled values over the tokens at the application level
/// resizes the text in place, with no view rebuilt and no state lost.
/// </remarks>
public static class FontScale
{
    /// <summary>
    /// The smallest scale applied. The layouts are designed at 1.0, so a smaller system font
    /// leaves the app as designed.
    /// </summary>
    public const double Min = 1.0;

    /// <summary>
    /// The largest scale applied. Above it the fixed-width phone layouts start to clip.
    /// </summary>
    public const double Max = 1.5;

    /// <summary>
    /// The designed size of each scaled resource. The <c>FontSize*</c> values must match
    /// <c>Resources/DesignTokens.axaml</c> (a test pins them). <c>ControlContentThemeFontSize</c>
    /// is the Fluent theme's size for buttons, text boxes and text that sets no size.
    /// </summary>
    public static IReadOnlyDictionary<string, double> DesignedSizes { get; } = new Dictionary<string, double>
    {
        ["FontSizeDisplay"] = 34,
        ["FontSizeTitle"] = 24,
        ["FontSizeHeadline"] = 22,
        ["FontSizeSubtitle"] = 17,
        ["FontSizeBody"] = 15,
        ["FontSizeLabel"] = 14,
        ["FontSizeCaption"] = 13,
        ["FontSizeSmall"] = 12,
        ["FontSizeFootnote"] = 11,
        ["FontSizeOverline"] = 9,
        ["ControlContentThemeFontSize"] = 14,
    };

    /// <summary>
    /// Limits a system font scale to the range the layouts support. A value that is not a
    /// number gives 1.0.
    /// </summary>
    public static double Clamp(double systemScale) =>
        double.IsFinite(systemScale) ? Math.Clamp(systemScale, Min, Max) : Min;

    /// <summary>
    /// Writes each designed size multiplied by the clamped scale into <paramref name="resources"/>.
    /// </summary>
    public static void Apply(IResourceDictionary resources, double systemScale)
    {
        var scale = Clamp(systemScale);
        foreach (var (key, size) in DesignedSizes)
        {
            resources[key] = size * scale;
        }
    }

    /// <summary>
    /// Applies <paramref name="systemScale"/> to the running application's resources. Call it
    /// on the UI thread. Does nothing before the application exists.
    /// </summary>
    public static void ApplyToApplication(double systemScale)
    {
        if (Application.Current is { } app)
        {
            Apply(app.Resources, systemScale);
        }
    }
}
