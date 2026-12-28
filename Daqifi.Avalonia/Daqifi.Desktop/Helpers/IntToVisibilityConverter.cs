using System.Globalization;
using Avalonia.Data.Converters;

namespace Daqifi.Desktop.Helpers;

// WPF returned Visibility; Avalonia visibility is a bool (IsVisible), so this is
// count > 0 -> bool in the Avalonia dialect.
public class IntToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int count)
        {
            return count > 0;
        }
        return false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
