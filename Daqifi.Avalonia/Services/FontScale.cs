using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Scales the app's type ramp by the phone's system font size: the Android font size (#865) and
/// the iOS text size, Dynamic Type (#1120).
/// </summary>
/// <remarks>
/// Avalonia does not apply the phone's text size by itself, so the views drew every size at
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
    /// The largest scale applied, Android's largest preset before Android 14. Above it the
    /// phone layouts start to clip: measured headless at 1.5, the top command bar needs about
    /// 368 px, more than a 360 dp phone has.
    /// </summary>
    public const double Max = 1.3;

    /// <summary>
    /// The designed size of each scaled font size. All but the last must match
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
        ["FontSizeMicro"] = 10,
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
    /// The point size of iOS body text at the default text size ("Large").
    /// </summary>
    public const double IosDefaultBodySize = 17;

    /// <summary>
    /// The scale for an iOS text size, from the body text size that UIKit gives for it. iOS has
    /// no single font scale, so the body text ratio is the scale: 19 pt ("Extra Large") gives
    /// about 1.12. The result is not clamped; <see cref="Apply"/> clamps it.
    /// </summary>
    public static double FromIosBodySize(double bodyPointSize) => bodyPointSize / IosDefaultBodySize;

    /// <summary>
    /// The designed line pitch of wrapped <c>FontSizeLabel</c> text, the <c>LineHeightLabel</c>
    /// token. A fixed pitch draws larger lines on top of each other, so it scales too.
    /// </summary>
    public const double LineHeightLabel = 18;

    /// <summary>
    /// The designed width of one column of channel check boxes on the phone's profile pages, the
    /// <c>WidthChannelBox</c> token. It scales, so that a larger pin name stays in one column (#1289).
    /// </summary>
    public const double WidthChannelBox = 66;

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

        // A whole-pixel pitch, so that a block of lines is exactly lines x pitch. With 23.4 the
        // layout rounded five lines to one pixel more than the reserved height below.
        var lineHeight = Math.Round(LineHeightLabel * scale);
        resources["LineHeightLabel"] = lineHeight;

        // The phone's connection status keeps the height of its longest message, so the IP row
        // above it does not move when the message changes (#783). Larger text wraps into more
        // lines: measured headless, the longest connect error takes 4 lines at 1.0 and 5 at 1.3.
        resources["MinHeightStatus"] = (scale > Min ? 5 : 4) * lineHeight;
        resources["MinHeightStatusShort"] = 3 * lineHeight;
        // While streaming, the run status and the no-data warning, which takes two lines (#1183).
        resources["MinHeightStatusStreaming"] = 2 * lineHeight;
        resources["WidthChannelBox"] = Math.Round(WidthChannelBox * scale);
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
