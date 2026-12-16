using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AeroCtl.UI;

/// <summary>
/// Shows the Gigabyte factory badge for fan profiles that are built into the laptop's firmware (all except the
/// software fan). Accepts a <see cref="FanProfile"/> or an enumeration member wrapping one.
/// </summary>
public class FactoryProfileVisibilityConverter : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
	{
		if (value is EnumerationExtension.EnumerationMember member)
			value = member.Value;

		return value is FanProfile p && !FanProfiles.IsSoftware(p) ? Visibility.Visible : Visibility.Collapsed;
	}

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
