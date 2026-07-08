using System;
using System.Globalization;
using System.Windows.Data;

namespace ShowApp;

/// <summary>
/// Multiplies a width by the ConverterParameter (a double) to derive a height,
/// e.g. parameter "0.5625" (9/16) makes a 16:9 box from its width.
/// </summary>
public sealed class AspectRatioConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double w && !double.IsNaN(w) && w > 0)
        {
            double ratio = 0.5625; // default 9/16
            if (parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
                ratio = r;
            return w * ratio;
        }
        return 0d;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
