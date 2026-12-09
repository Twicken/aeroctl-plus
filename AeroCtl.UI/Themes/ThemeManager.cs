using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AeroCtl.UI.Themes;

/// <summary>
/// Switches between the dark and light themes and keeps window title bars matching.
/// </summary>
public static class ThemeManager
{
	public const string Dark = "Dark";
	public const string Light = "Light";

	private static bool hooked;

	/// <summary>
	/// The current theme name.
	/// </summary>
	public static string Current { get; private set; } = Dark;

	public static bool IsDark => Current == Dark;

	/// <summary>
	/// Raised after the theme changed.
	/// </summary>
	public static event EventHandler ThemeChanged;

	/// <summary>
	/// Applies a theme ("Dark" or "Light") to the whole app.
	/// </summary>
	public static void Apply(string theme)
	{
		theme = string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase) ? Light : Dark;
		Current = theme;

		Application app = Application.Current;
		if (app == null)
			return;

		// The palette is the first merged dictionary in App.xaml.
		ResourceDictionary palette = new() { Source = new Uri($"Themes/{theme}.xaml", UriKind.Relative) };
		var merged = app.Resources.MergedDictionaries;
		if (merged.Count > 0)
			merged[0] = palette;
		else
			merged.Insert(0, palette);

		if (!hooked)
		{
			// Give every window a matching title bar as it opens.
			EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
			{
				if (s is Window w)
					ApplyTitleBar(w);
			}));
			hooked = true;
		}

		foreach (Window w in app.Windows)
			ApplyTitleBar(w);

		ThemeChanged?.Invoke(null, EventArgs.Empty);
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

	/// <summary>
	/// Makes the window's title bar dark or light (Windows 10 20H1 and newer).
	/// </summary>
	public static void ApplyTitleBar(Window window)
	{
		try
		{
			IntPtr hwnd = new WindowInteropHelper(window).Handle;
			if (hwnd == IntPtr.Zero)
				return;

			int dark = IsDark ? 1 : 0;
			if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
				DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int)); // Older Windows 10 builds.
		}
		catch (Exception)
		{
			// Cosmetic only.
		}
	}
}
