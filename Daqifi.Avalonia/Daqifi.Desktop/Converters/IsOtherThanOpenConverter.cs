using System.Globalization;
using Avalonia.Data.Converters;

namespace Daqifi.Desktop.Converters;

/// <summary>
/// For the first value, the item of a row, and the second one, the item that is open: true when something is open and
/// it is not this row. It shows the compare button of a recorded session.
/// </summary>
// Downstream-only: no upstream counterpart.
public class IsOtherThanOpenConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [{ } row, { } open] && open is not global::Avalonia.UnsetValueType && !ReferenceEquals(row, open);
}
