using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using NetBridge.Models;
using NetBridge.Services;

namespace NetBridge.Converters;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : value;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : value;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class VerifyTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var l = Localizer.Instance;
        return value is VerifyState s
            ? s switch
            {
                VerifyState.Ok => "✔ " + l["Verified"],
                VerifyState.Checking => "… " + l["Checking"],
                VerifyState.Failed => "✖ " + l["Failed"],
                _ => l["Unverified"],
            }
            : "";
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class VerifyBrushConverter : IValueConverter
{
    private static readonly Brush Green = Make("#00E676");
    private static readonly Brush Red = Make("#FF5252");
    private static readonly Brush Amber = Make("#F5A623");
    private static readonly Brush Gray = Make("#8B949E");

    private static Brush Make(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is VerifyState s
            ? s switch { VerifyState.Ok => Green, VerifyState.Failed => Red, VerifyState.Checking => Amber, _ => Gray }
            : Gray;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
