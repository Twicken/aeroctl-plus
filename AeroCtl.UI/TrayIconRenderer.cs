using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace AeroCtl.UI;

/// <summary>
/// Draws the tray icon with live temperatures. Only redraws when a shown number or colour changes, so the cost is a
/// tiny bitmap every few seconds at most.
/// </summary>
internal sealed class TrayIconRenderer : IDisposable
{
	private Icon current, previous;
	private IntPtr currentHandle, previousHandle;
	private string lastKey;

	/// <summary>
	/// Returns a new icon if anything changed, otherwise null.
	/// </summary>
	/// <param name="mode">1 = CPU and GPU, 2 = hottest, 3 = CPU, 4 = GPU.</param>
	/// <param name="cpu">CPU temperature.</param>
	/// <param name="gpu">GPU temperature (0 = GPU asleep).</param>
	/// <param name="size">Icon size in pixels.</param>
	public Icon Render(int mode, double cpu, double gpu, int size)
	{
		int c = (int)Math.Round(Math.Clamp(cpu, 0, 99));
		int g = (int)Math.Round(Math.Clamp(gpu, 0, 99));
		string key = $"{mode}|{c}|{g}|{size}";
		if (key == this.lastKey)
			return null;

		this.lastKey = key;

		using Bitmap bmp = new(size, size);
		using (Graphics gfx = Graphics.FromImage(bmp))
		{
			gfx.SmoothingMode = SmoothingMode.AntiAlias;
			gfx.TextRenderingHint = TextRenderingHint.AntiAlias;
			gfx.Clear(Color.Transparent);

			switch (mode)
			{
				case 1:
					float half = size / 2f;
					drawValue(gfx, new RectangleF(0, 0, size, half - 0.5f), c, false, size);
					drawValue(gfx, new RectangleF(0, half + 0.5f, size, half - 0.5f), g, g <= 0, size);
					break;
				case 3:
					drawValue(gfx, new RectangleF(0, 0, size, size), c, false, size);
					break;
				case 4:
					drawValue(gfx, new RectangleF(0, 0, size, size), g, g <= 0, size);
					break;
				default:
					drawValue(gfx, new RectangleF(0, 0, size, size), Math.Max(c, g), false, size);
					break;
			}
		}

		IntPtr handle = bmp.GetHicon();
		Icon icon = Icon.FromHandle(handle);

		// The icon before the current one is no longer shown by now (the caller set the current one); free it.
		freeIcon(ref this.previous, ref this.previousHandle);
		this.previous = this.current;
		this.previousHandle = this.currentHandle;
		this.current = icon;
		this.currentHandle = handle;
		return icon;
	}

	/// <summary>
	/// Forgets the last drawing so the next <see cref="Render"/> draws again.
	/// </summary>
	public void Reset() => this.lastKey = null;

	private static void drawValue(Graphics gfx, RectangleF area, int temperature, bool asleep, int iconSize)
	{
		Color back = asleep ? Color.FromArgb(0x4B, 0x55, 0x63)
			: temperature < 60 ? Color.FromArgb(0x25, 0x63, 0xEB)
			: temperature < 75 ? Color.FromArgb(0x16, 0xA3, 0x4A)
			: temperature < 85 ? Color.FromArgb(0xEA, 0x58, 0x0C)
			: Color.FromArgb(0xDC, 0x26, 0x26);

		float radius = Math.Max(1.5f, iconSize / 8f);
		using (GraphicsPath box = roundedRect(area, radius))
		using (SolidBrush brush = new(back))
			gfx.FillPath(brush, box);

		if (asleep)
		{
			// A short dash for "GPU asleep".
			float w = area.Width * 0.36f, h = Math.Max(1.5f, area.Height * 0.16f);
			gfx.FillRectangle(Brushes.White, area.X + (area.Width - w) / 2f, area.Y + (area.Height - h) / 2f, w, h);
			return;
		}

		string text = temperature.ToString();

		// Draw the digits as shapes so they can be centred exactly and fill the space.
		using GraphicsPath glyphs = new();
		using FontFamily family = new("Segoe UI");
		glyphs.AddString(text, family, (int)FontStyle.Bold, 100f, PointF.Empty, StringFormat.GenericTypographic);
		RectangleF bounds = glyphs.GetBounds();
		if (bounds.Width <= 0 || bounds.Height <= 0)
			return;

		float pad = Math.Max(1f, area.Height * 0.14f);
		float scale = Math.Min((area.Width - 2 * pad) / bounds.Width, (area.Height - 2 * pad) / bounds.Height);
		using Matrix m = new();
		m.Translate(area.X + area.Width / 2f, area.Y + area.Height / 2f);
		m.Scale(scale, scale);
		m.Translate(-(bounds.X + bounds.Width / 2f), -(bounds.Y + bounds.Height / 2f));
		glyphs.Transform(m);
		gfx.FillPath(Brushes.White, glyphs);
	}

	private static GraphicsPath roundedRect(RectangleF r, float radius)
	{
		float d = radius * 2;
		GraphicsPath p = new();
		p.AddArc(r.X, r.Y, d, d, 180, 90);
		p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
		p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
		p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
		p.CloseFigure();
		return p;
	}

	[DllImport("user32.dll")]
	private static extern bool DestroyIcon(IntPtr handle);

	private static void freeIcon(ref Icon icon, ref IntPtr handle)
	{
		icon?.Dispose();
		icon = null;
		if (handle != IntPtr.Zero)
		{
			DestroyIcon(handle);
			handle = IntPtr.Zero;
		}
	}

	public void Dispose()
	{
		freeIcon(ref this.previous, ref this.previousHandle);
		freeIcon(ref this.current, ref this.currentHandle);
	}
}
