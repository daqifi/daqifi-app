// Avalonia-only: no upstream counterpart, so no @port marker.

using System.Globalization;
using Avalonia.Data.Converters;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Converters;

/// <summary>
/// Shows a device in a picker as its short name and its connection: "Nyquist 1 E898 · USB"
/// (issue #776). The rule is <see cref="DeviceLabels.WithConnection"/>; this is only its binding
/// adapter. Anything that is not a device shows as an empty string.
/// </summary>
public sealed class DevicePickerLabelConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IStreamingDevice device ? DeviceLabels.WithConnection(device) : string.Empty;

    /// <summary>
    /// Not supported: the label is one-way display text.
    /// </summary>
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
