using System.Globalization;
using System.Xml.Linq;

namespace Daqifi.Desktop.Models;

/// <summary>
/// The settings that the user gives one input of one device (issue #999). <see cref="DaqifiSettings"/>
/// remembers them, and the app gives them back when the same device connects again, also after a
/// restart. A saved profile holds them too (<see cref="ProfileChannel.Settings"/>).
/// </summary>
/// <param name="Name">The channel name.</param>
/// <param name="ScaleExpression">The scaling expression, or <c>null</c> when the user typed none.</param>
/// <param name="IsScalingActive">Whether scaling is on.</param>
/// <param name="Color">
/// The colour the user picked, as <c>DataSample.FormatColor</c> writes it (<c>#aarrggbb</c>), or
/// <c>null</c> for the default colour of the input. A <c>null</c> follows the default palette when
/// it changes; a colour the user picked does not.
/// </param>
/// <param name="ScaledUnit">The unit of the scaled values, or <c>null</c> when the user typed none.</param>
/// <param name="Plot">The plot of Live Graph that draws the channel, from 1.</param>
/// <remarks>Downstream-only: no upstream counterpart.</remarks>
public sealed record ChannelUserSettings(
    string Name,
    string? ScaleExpression,
    bool IsScalingActive,
    string? Color,
    string? ScaledUnit = null,
    int Plot = 1)
{
    private const string ScaleExpressionAttribute = "scaleExpression";
    private const string ScalingActiveAttribute = "scalingActive";
    private const string ColorAttribute = "color";
    private const string ScaledUnitAttribute = "scaledUnit";
    private const string PlotAttribute = "plot";

    /// <summary>
    /// The settings in the attributes of <paramref name="element"/>, for the input named
    /// <paramref name="name"/>. The expression and the colour are checked where they are applied.
    /// </summary>
    internal static ChannelUserSettings FromXml(string name, XElement element) => new(
        name,
        (string?)element.Attribute(ScaleExpressionAttribute),
        bool.TryParse((string?)element.Attribute(ScalingActiveAttribute), out var active) && active,
        (string?)element.Attribute(ColorAttribute),
        (string?)element.Attribute(ScaledUnitAttribute),
        int.TryParse((string?)element.Attribute(PlotAttribute), NumberStyles.None, CultureInfo.InvariantCulture, out var plot) ? plot : 1);

    /// <summary>The attributes that <see cref="FromXml"/> reads. The name is not one of them.</summary>
    internal IEnumerable<XAttribute> ToXmlAttributes()
    {
        if (ScaleExpression is not null) { yield return new XAttribute(ScaleExpressionAttribute, ScaleExpression); }
        yield return new XAttribute(ScalingActiveAttribute, IsScalingActive);
        if (Color is not null) { yield return new XAttribute(ColorAttribute, Color); }
        if (ScaledUnit is not null) { yield return new XAttribute(ScaledUnitAttribute, ScaledUnit); }
        if (Plot != 1) { yield return new XAttribute(PlotAttribute, Plot.ToString(CultureInfo.InvariantCulture)); }
    }
}
