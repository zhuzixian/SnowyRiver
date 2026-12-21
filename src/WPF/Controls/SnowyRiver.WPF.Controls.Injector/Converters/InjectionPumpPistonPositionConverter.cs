using System.Globalization;
using System.Windows.Data;

namespace SnowyRiver.WPF.Controls.Injector.Converters;
public class InjectionPumpPistonPositionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [double height, double pistonSize, double minimum, double maximum, double value, ..] ||
            !double.IsFinite(height) || !double.IsFinite(pistonSize) || !double.IsFinite(minimum) ||
            !double.IsFinite(maximum) || !double.IsFinite(value) ||
            pistonSize < 0 || height <= pistonSize || maximum <= minimum)
        {
            return 0d;
        }

        var position = Math.Clamp(value, minimum, maximum);
        var range = maximum - minimum;
        var fraction = double.IsFinite(range)
            ? (position - minimum) / range
            : (position / 2 - minimum / 2) / (maximum / 2 - minimum / 2);
        return (height - pistonSize) * fraction;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
