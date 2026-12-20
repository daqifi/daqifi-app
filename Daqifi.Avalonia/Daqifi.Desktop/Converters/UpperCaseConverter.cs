// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Globalization;
using Avalonia.Data.Converters;

namespace Daqifi.Desktop.Converters;

/// <summary>
/// Shows a label in capitals (issue #1216). The pill and dialog button themes pass their content
/// through it, so a view keeps a label in sentence case and only the text on screen is in capitals.
/// </summary>
/// <remarks>
/// <para>
/// Only a string changes. Other content, such as an icon beside a <c>TextBlock</c>, goes through as it
/// is, so the template shows it exactly as before.
/// </para>
/// <para>
/// The label stays in sentence case because a screen reader reads a button's name from its
/// <c>Content</c>, and it can read a word in capitals letter by letter. The invariant culture is
/// correct here: every label is English, and a Turkish culture would change "i" into a dotted "İ".
/// </para>
/// </remarks>
public sealed class UpperCaseConverter : IValueConverter
{
    /// <summary>The one instance the views and themes bind through <c>x:Static</c>.</summary>
    public static UpperCaseConverter Instance { get; } = new();

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string label ? label.ToUpperInvariant() : value;

    /// <summary>
    /// Not supported: every label binding is one-way display text.
    /// </summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
