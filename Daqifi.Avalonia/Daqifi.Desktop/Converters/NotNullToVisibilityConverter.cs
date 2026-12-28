using System.Globalization;
using Avalonia.Data.Converters;

namespace Daqifi.Desktop.Converters;

// WPF returned Visibility; Avalonia visibility is a bool (IsVisible), so this is
// not-null -> bool in the Avalonia dialect.
public class NotNullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value != null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
