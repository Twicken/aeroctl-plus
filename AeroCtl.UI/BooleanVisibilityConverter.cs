using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AeroCtl.UI;

public class BooleanVisibilityConverter : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
	{
		// ConverterParameter="Invert": visible when false.
		bool visible = value is true;
		if (parameter is string p && p == "Invert")
			visible = !visible;

		return visible ? Visibility.Visible : Visibility.Collapsed;
	}

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
	{
		if (value is Visibility.Visible)
			return true;

		return false;
	}
}