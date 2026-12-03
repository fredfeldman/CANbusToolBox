using System.Globalization;
using System.Windows.Data;

namespace CanToolBox.App;

/// <summary>Turns true into false and back, for IsEnabled bindings.</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}
