using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AeroCtl.UI;

/// <summary>
/// What the on-screen display shows.
/// </summary>
/// <param name="Icon">One of <see cref="OsdWindow"/>'s icons: brightness, keyboard, fan, wifi, touchpad, camera.</param>
/// <param name="Title">What changed, e.g. "Keyboard backlight".</param>
/// <param name="Value">The new state, e.g. "High".</param>
/// <param name="Level">0..1 for a level bar (e.g. screen brightness), or null.</param>
/// <param name="Steps">Number of steps for a stepped bar (e.g. 2 for the keyboard: low, high), or 0.</param>
/// <param name="Step">How many steps are lit.</param>
/// <param name="Off">Draws the icon crossed out (e.g. Wi-Fi off).</param>
public sealed record OsdMessage(string Icon, string Title, string Value, double? Level = null, int Steps = 0, int Step = 0, bool Off = false);

/// <summary>
/// A small pop-up at the bottom of the screen for the Fn keys (screen and keyboard brightness, fans, Wi-Fi, ...), like
/// the one Gigabyte Control Center shows. It never takes the focus or the mouse, and fades out after a moment.
/// </summary>
public sealed class OsdWindow : Window
{
	private const double cardWidth = 300.0;
	private const double cardHeight = 74.0;
	private const double shadowMargin = 16.0;
	private const double bottomGap = 56.0;

	private readonly Path icon = new() { Width = 26, Height = 26, Stretch = Stretch.Uniform, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
	private readonly TextBlock title = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
	private readonly TextBlock value = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
	private readonly Grid bar = new() { Height = 4, Margin = new Thickness(0, 10, 0, 0) };
	private readonly DispatcherTimer hideTimer = new() { Interval = TimeSpan.FromMilliseconds(1600) };
	private bool showing;

	public OsdWindow()
	{
		this.WindowStyle = WindowStyle.None;
		this.AllowsTransparency = true;
		this.Background = Brushes.Transparent;
		this.ShowInTaskbar = false;
		this.ShowActivated = false;
		this.Topmost = true;
		this.ResizeMode = ResizeMode.NoResize;
		this.Focusable = false;
		this.IsHitTestVisible = false;
		this.Width = cardWidth + 2 * shadowMargin;
		this.Height = cardHeight + 2 * shadowMargin;
		this.Opacity = 0.0;
		this.Title = "AeroCtl Plus";

		this.title.SetResourceReference(TextBlock.ForegroundProperty, "Theme.Foreground");
		this.value.SetResourceReference(TextBlock.ForegroundProperty, "Theme.ForegroundDim");
		this.icon.SetResourceReference(Shape.StrokeProperty, "Theme.Foreground");

		DockPanel top = new();
		DockPanel.SetDock(this.value, Dock.Right);
		top.Children.Add(this.value);
		top.Children.Add(this.title);

		StackPanel text = new() { VerticalAlignment = VerticalAlignment.Center };
		text.Children.Add(top);
		text.Children.Add(this.bar);

		Grid content = new();
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		this.icon.HorizontalAlignment = HorizontalAlignment.Left;
		this.icon.VerticalAlignment = VerticalAlignment.Center;
		content.Children.Add(this.icon);
		Grid.SetColumn(text, 1);
		content.Children.Add(text);

		Border card = new()
		{
			Margin = new Thickness(shadowMargin),
			CornerRadius = new CornerRadius(10),
			BorderThickness = new Thickness(1),
			Padding = new Thickness(18, 12, 18, 12),
			Child = content,
			Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.35, Color = Colors.Black },
		};
		card.SetResourceReference(Border.BackgroundProperty, "Theme.Surface");
		card.SetResourceReference(Border.BorderBrushProperty, "Theme.Border");
		this.Content = card;

		this.hideTimer.Tick += (_, _) =>
		{
			this.hideTimer.Stop();
			this.fadeOut();
		};
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);

		// Never active, never in Alt+Tab, clicks go through to what's underneath.
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		long style = GetWindowLongPtr(hwnd, gwlExStyle).ToInt64();
		style |= wsExToolWindow | wsExNoActivate | wsExTransparent | wsExLayered | wsExTopmost;
		SetWindowLongPtr(hwnd, gwlExStyle, new IntPtr(style));
	}

	/// <summary>
	/// Shows (or updates) the pop-up.
	/// </summary>
	public void ShowMessage(OsdMessage m)
	{
		this.icon.Data = iconGeometry(m.Icon, m.Off);
		this.icon.Fill = m.Icon == "fan" ? this.icon.Stroke : null;
		this.title.Text = m.Title;
		this.value.Text = m.Value;
		this.buildBar(m);

		if (!this.IsVisible)
			this.Show();

		this.place();

		if (!this.showing)
		{
			this.showing = true;
			this.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
		}

		this.hideTimer.Stop();
		this.hideTimer.Start();
	}

	private void fadeOut()
	{
		DoubleAnimation fade = new(0.0, TimeSpan.FromMilliseconds(300));
		fade.Completed += (_, _) =>
		{
			if (!this.showing)
				this.Hide();
		};
		this.showing = false;
		this.BeginAnimation(OpacityProperty, fade);
	}

	private void buildBar(OsdMessage m)
	{
		this.bar.Children.Clear();
		this.bar.ColumnDefinitions.Clear();

		if (m.Steps > 0)
		{
			// Stepped (e.g. keyboard backlight: off, low, high): one segment per step, lit up to the current one.
			for (int i = 0; i < m.Steps; i++)
			{
				if (i > 0)
					this.bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
				this.bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				Border segment = new() { CornerRadius = new CornerRadius(2) };
				segment.SetResourceReference(Border.BackgroundProperty, i < m.Step ? "Theme.Accent" : "Theme.Input");
				Grid.SetColumn(segment, i * 2);
				this.bar.Children.Add(segment);
			}

			this.bar.Visibility = Visibility.Visible;
		}
		else if (m.Level is double level)
		{
			Border track = new() { CornerRadius = new CornerRadius(2) };
			track.SetResourceReference(Border.BackgroundProperty, "Theme.Input");
			this.bar.Children.Add(track);

			Border fill = new() { CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
			fill.SetResourceReference(Border.BackgroundProperty, "Theme.Accent");
			fill.Width = Math.Clamp(level, 0.0, 1.0) * (cardWidth - 36 - 42);
			this.bar.Children.Add(fill);
			this.bar.Visibility = Visibility.Visible;
		}
		else
		{
			this.bar.Visibility = Visibility.Collapsed;
		}
	}

	/// <summary>
	/// Bottom centre of the screen you're working on (the one with the active window), above the taskbar.
	/// </summary>
	private void place()
	{
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		IntPtr monitor = MonitorFromWindow(GetForegroundWindow(), monitorDefaultToPrimary);
		MonitorInfo info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
		if (!GetMonitorInfo(monitor, ref info))
			return;

		double scale = 1.0;
		if (GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
			scale = dpiX / 96.0;

		int w = (int)Math.Round(this.Width * scale);
		int h = (int)Math.Round(this.Height * scale);
		int x = info.Work.Left + (info.Work.Right - info.Work.Left - w) / 2;
		int y = info.Work.Bottom - h - (int)Math.Round((bottomGap - shadowMargin) * scale);
		SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h, swpNoActivate | swpShowWindow);
	}

	#region Icons

	// 24 x 24 line icons.
	private static Geometry iconGeometry(string name, bool off)
	{
		string data = name switch
		{
			"brightness" => "M12,7.5 A4.5,4.5 0 1 1 11.99,7.5 Z M12,1.5 V3.5 M12,20.5 V22.5 M1.5,12 H3.5 M20.5,12 H22.5 M4.6,4.6 L6,6 M18,18 L19.4,19.4 M4.6,19.4 L6,18 M18,6 L19.4,4.6",
			"keyboard" => off
				? "M2,10 H22 V20 H2 Z M5.5,13.5 H6.5 M9,13.5 H10 M12.5,13.5 H13.5 M16,13.5 H17 M7.5,16.8 H16.5"
				: "M2,10 H22 V20 H2 Z M5.5,13.5 H6.5 M9,13.5 H10 M12.5,13.5 H13.5 M16,13.5 H17 M7.5,16.8 H16.5 M12,2 V5.5 M6,3.5 L7.5,6.5 M18,3.5 L16.5,6.5",
			"wifi" => "M2,9 A15,15 0 0 1 22,9 M5.2,12.6 A10,10 0 0 1 18.8,12.6 M8.6,16.2 A5,5 0 0 1 15.4,16.2 M12,19.8 L12,19.9",
			"touchpad" => "M4,3 H20 V21 H4 Z M4,16 H20 M12,16 V21",
			"camera" => "M2,7 H15.5 V17 H2 Z M15.5,10.5 L22,7 V17 L15.5,13.5",
			_ => "",
		};

		if (name == "fan")
			return fanGeometry();

		Geometry g = Geometry.Parse(data + (off && name != "keyboard" ? " M3,3 L21,21" : ""));
		g.Freeze();
		return g;
	}

	private static Geometry fanGeometry()
	{
		GeometryGroup group = new() { FillRule = FillRule.Nonzero };
		const string blade = "M12,12 C10.6,9.8 10.2,5.4 12.9,4.2 C15.3,3.2 16.9,5.7 15.3,8.1 C14.4,9.5 13.2,10.8 12,12 Z";
		for (int i = 0; i < 3; i++)
		{
			Geometry b = Geometry.Parse(blade).Clone();
			b.Transform = new RotateTransform(i * 120, 12, 12);
			group.Children.Add(b);
		}

		group.Children.Add(new EllipseGeometry(new Point(12, 12), 1.6, 1.6));
		group.Freeze();
		return group;
	}

	#endregion

	#region Native

	private const int gwlExStyle = -20;
	private const long wsExTopmost = 0x8;
	private const long wsExTransparent = 0x20;
	private const long wsExToolWindow = 0x80;
	private const long wsExLayered = 0x80000;
	private const long wsExNoActivate = 0x8000000;
	private const uint swpNoActivate = 0x10;
	private const uint swpShowWindow = 0x40;
	private const uint monitorDefaultToPrimary = 1;

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeRect
	{
		public int Left, Top, Right, Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MonitorInfo
	{
		public int Size;
		public NativeRect Monitor;
		public NativeRect Work;
		public uint Flags;
	}

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

	[DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
	private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

	[DllImport("shcore.dll")]
	private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

	#endregion
}
