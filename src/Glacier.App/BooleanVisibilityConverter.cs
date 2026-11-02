using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace Glacier.App;

public sealed class BooleanVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        ((value is true) != string.Equals(parameter?.ToString(), "Invert", StringComparison.Ordinal))
            ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
