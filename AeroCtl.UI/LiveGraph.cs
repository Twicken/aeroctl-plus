using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AeroCtl.UI.Monitoring;
using AeroCtl.UI.Themes;

namespace AeroCtl.UI;

/// <summary>
/// The last few minutes of temperatures, speeds, power, frame rate and frame time, as small line charts sharing one time axis
/// (one unit per chart). The values at the left are the latest ones, or those under the mouse.
/// </summary>
public sealed class LiveGraph : FrameworkElement
{
	public static readonly DependencyProperty HistoryProperty = DependencyProperty.Register(
		nameof(History), typeof(LiveHistory), typeof(LiveGraph), new PropertyMetadata(null, onHistoryChanged));

	public LiveHistory History
	{
		get => (LiveHistory)this.GetValue(HistoryProperty);
		set => this.SetValue(HistoryProperty, value);
	}

	private const double labelWidth = 128.0;
	private const double rowHeight = 46.0;
	private const double rowGap = 12.0;
	private const double axisHeight = 18.0;
	private const double topPad = 6.0; // Room for the top scale label.
	private const double gutter = 58.0; // Scale labels, right of the plots.
	private static readonly TimeSpan maxGap = TimeSpan.FromSeconds(3.5);

	private double? hoverX;

	/// <summary>
	/// The charts there are, in the order they're shown.
	/// </summary>
	public static readonly string[] AllRows = ["temp", "cpu", "gpu", "power", "fps", "ms"];

	private string[] rows = ["temp", "power", "fps"];

	/// <summary>
	/// The charts to show (see <see cref="AllRows"/>).
	/// </summary>
	public IReadOnlyList<string> Rows
	{
		get => this.rows;
		set
		{
			this.rows = AllRows.Where(r => value?.Contains(r) == true).ToArray();
			this.Height = this.totalHeight();
			this.InvalidateVisual();
		}
	}

	private static double heightOf(string row) => row is "power" or "ms" ? 58.0 : rowHeight;

	private double totalHeight() =>
		topPad + this.rows.Sum(heightOf) + Math.Max(0, this.rows.Length - 1) * rowGap + axisHeight;

	public LiveGraph()
	{
		this.Height = this.totalHeight();
		this.ClipToBounds = true;
		this.Loaded += (_, _) => ThemeManager.ThemeChanged += this.onThemeChanged;
		this.Unloaded += (_, _) => ThemeManager.ThemeChanged -= this.onThemeChanged;
		this.IsVisibleChanged += (_, _) => this.InvalidateVisual();
	}

	private void onThemeChanged(object sender, EventArgs e) => this.InvalidateVisual();

	private static void onHistoryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		LiveGraph g = (LiveGraph)d;
		if (e.OldValue is LiveHistory old)
			old.Changed -= g.onNewSample;
		if (e.NewValue is LiveHistory now)
			now.Changed += g.onNewSample;
		g.InvalidateVisual();
	}

	private void onNewSample(object sender, EventArgs e)
	{
		if (this.Dispatcher.CheckAccess())
		{
			if (this.IsVisible)
				this.InvalidateVisual();
		}
		else
		{
			this.Dispatcher.BeginInvoke(() =>
			{
				if (this.IsVisible)
					this.InvalidateVisual();
			});
		}
	}

	protected override void OnMouseMove(MouseEventArgs e)
	{
		base.OnMouseMove(e);
		this.hoverX = e.GetPosition(this).X;
		this.InvalidateVisual();
	}

	protected override void OnMouseLeave(MouseEventArgs e)
	{
		base.OnMouseLeave(e);
		this.hoverX = null;
		this.InvalidateVisual();
	}

	private Brush brush(string key, Color fallback) => this.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

	protected override void OnRender(DrawingContext dc)
	{
		double width = this.ActualWidth, height = this.ActualHeight;
		dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height)); // For the mouse.

		double plotLeft = labelWidth, plotRight = width - gutter, plotWidth = plotRight - plotLeft;
		if (plotWidth < 40.0)
			return;

		Brush fg = this.brush("Theme.Foreground", Colors.White);
		Brush dim = this.brush("Theme.ForegroundDim", Colors.Gray);
		Brush gridBrush = this.brush("Theme.Border", Colors.DimGray);
		Brush cpuBrush = this.brush("Chart.Cpu", Color.FromRgb(0x33, 0x8C, 0xED));
		Brush gpuBrush = this.brush("Chart.Gpu", Color.FromRgb(0xE7, 0x66, 0x24));
		Brush fpsBrush = this.brush("Chart.Fps", Color.FromRgb(0x00, 0xA8, 0x88));
		double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

		Pen gridPen = new(gridBrush, 1.0);
		gridPen.Freeze();
		Pen limitPen = new(dim, 1.0) { DashStyle = new DashStyle([3.0, 3.0], 0.0) };
		limitPen.Freeze();

		LiveHistory history = this.History;
		List<LiveSample> samples = history?.Snapshot() ?? new List<LiveSample>();
		TimeSpan span = history?.Span ?? TimeSpan.FromMinutes(5);
		DateTime end = DateTime.UtcNow;
		DateTime start = end - span;
		double x(DateTime t) => plotLeft + (t - start).TotalSeconds / span.TotalSeconds * plotWidth;

		// The reading the labels show: under the mouse, or the latest.
		LiveSample? shown = null;
		DateTime? hoverTime = null;
		if (this.hoverX is double hx && hx >= plotLeft && hx <= plotRight)
		{
			hoverTime = start + TimeSpan.FromSeconds((hx - plotLeft) / plotWidth * span.TotalSeconds);
			double best = double.MaxValue;
			foreach (LiveSample s in samples)
			{
				double d = Math.Abs((s.TimeUtc - hoverTime.Value).TotalSeconds);
				if (d < best && d <= 2.5)
				{
					best = d;
					shown = s;
				}
			}
		}
		else if (samples.Count > 0 && end - samples[^1].TimeUtc < TimeSpan.FromSeconds(6))
		{
			shown = samples[^1];
		}

		FormattedText text(string content, Brush color, double size, bool bold = false) => new(content, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
			new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, color, dip);

		void valueLine(double top, Brush swatch, string value, Brush valueBrush)
		{
			if (swatch != null)
				dc.DrawRoundedRectangle(swatch, null, new Rect(0, top + 7.0, 10.0, 3.0), 1.5, 1.5);
			dc.DrawText(text(value, valueBrush, 12.0), new Point(swatch != null ? 15.0 : 0.0, top));
		}

		void line(double top, double height, double min, double max, Func<LiveSample, double?> value, Brush stroke, double thickness, Pen pen = null)
		{
			StreamGeometry g = new();
			using (StreamGeometryContext ctx = g.Open())
			{
				bool open = false;
				DateTime last = DateTime.MinValue;
				foreach (LiveSample s in samples)
				{
					if (s.TimeUtc < start - maxGap)
						continue;
					double? v = value(s);
					if (v is not double val || double.IsNaN(val))
					{
						open = false;
						continue;
					}

					double y = top + height - (Math.Clamp(val, min, max) - min) / (max - min) * height;
					Point p = new(x(s.TimeUtc), y);
					if (!open || s.TimeUtc - last > maxGap)
						ctx.BeginFigure(p, false, false);
					else
						ctx.LineTo(p, true, true);
					open = true;
					last = s.TimeUtc;
				}
			}

			g.Freeze();
			if (pen == null)
			{
				pen = new Pen(stroke, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
				pen.Freeze();
			}

			dc.PushClip(new RectangleGeometry(new Rect(plotLeft, top - 2.0, plotWidth, height + 4.0)));
			dc.DrawGeometry(null, pen, g);
			dc.Pop();
		}

		void grid(double top, double height, double min, double max, IEnumerable<(double Value, string Label)> lines)
		{
			foreach ((double v, string label) in lines)
			{
				double y = Math.Round(top + height - (v - min) / (max - min) * height) + 0.5;
				dc.DrawLine(gridPen, new Point(plotLeft, y), new Point(plotRight, y));
				FormattedText t = text(label, dim, 9.5);
				dc.DrawText(t, new Point(plotRight + 6.0, y - t.Height / 2.0));
			}
		}

		// A scale for values from 0 up: a "nice" top and two lines.
		(double Top, List<(double, string)> Lines) scale(double highest, double atLeast, string unit)
		{
			double topValue = niceCeiling(Math.Max(highest * 1.08, atLeast));
			double step = niceCeiling(topValue / 2.0);
			List<(double, string)> lines = new();
			for (double v = step; v <= topValue + 0.1; v += step)
				lines.Add((v, $"{v:F0} {unit}"));
			return (topValue, lines);
		}

		double top = topPad;
		foreach (string row in this.rows)
		{
			double h = heightOf(row);
			switch (row)
			{
				case "temp":
				{
					// Temperatures (°C): CPU and GPU.
					dc.DrawText(text("Temperature", dim, 11.0), new Point(0, top - 2.0));
					grid(top, h, 30, 100, [(50, "50 °C"), (75, "75 °C"), (100, "100 °C")]);
					line(top, h, 30, 100, s => s.CpuTemp > 0 ? s.CpuTemp : null, cpuBrush, 2.0);
					line(top, h, 30, 100, s => s.GpuTemp > 0 ? s.GpuTemp : null, gpuBrush, 2.0);
					valueLine(top + 13.0, cpuBrush, shown is LiveSample ta && ta.CpuTemp > 0 ? $"CPU {ta.CpuTemp:F0} °C" : "CPU –", fg);
					valueLine(top + 28.0, gpuBrush, shown is LiveSample tb && tb.GpuTemp > 0 ? $"GPU {tb.GpuTemp:F0} °C" : "GPU asleep", fg);
					break;
				}

				case "cpu":
				{
					// CPU speed (GHz), with its limit dashed.
					dc.DrawText(text("CPU speed", dim, 11.0), new Point(0, top - 2.0));
					grid(top, h, 0, 5000, [(2000, "2 GHz"), (4000, "4 GHz")]);
					line(top, h, 0, 5000, s => s.CpuCapMhz > 0 ? s.CpuCapMhz : null, null, 1.0, limitPen);
					line(top, h, 0, 5000, s => s.CpuClockMhz, cpuBrush, 2.0);
					valueLine(top + 13.0, cpuBrush, shown?.CpuClockMhz is double cc ? $"{cc / 1000.0:0.00} GHz" : "–", fg);
					if (shown is LiveSample cs && cs.CpuCapMhz > 0)
						valueLine(top + 28.0, null, $"limit {cs.CpuCapMhz / 1000.0:0.0#} GHz (dashed)", dim);
					break;
				}

				case "gpu":
				{
					// GPU clock (MHz).
					dc.DrawText(text("GPU clock", dim, 11.0), new Point(0, top - 2.0));
					grid(top, h, 0, 2100, [(1000, "1000 MHz"), (2000, "2000 MHz")]);
					line(top, h, 0, 2100, s => s.GpuClockMhz, gpuBrush, 2.0);
					valueLine(top + 13.0, gpuBrush, shown?.GpuClockMhz is double gc ? $"{gc:F0} MHz" : "not read (idle)", shown?.GpuClockMhz != null ? fg : dim);
					break;
				}

				case "power":
				{
					// Power (W): CPU, GPU and the whole laptop (grey: it's the sum, not a chip).
					dc.DrawText(text("Power", dim, 11.0), new Point(0, top - 2.0));
					double highest = 0.0;
					foreach (LiveSample s in samples)
					{
						if (s.TimeUtc >= start)
							highest = Math.Max(highest, Math.Max(s.TotalPower ?? 0.0, Math.Max(s.CpuPower ?? 0.0, s.GpuPower ?? 0.0)));
					}

					(double powerTop, List<(double, string)> powerLines) = scale(highest, 60.0, "W");
					grid(top, h, 0, powerTop, powerLines);
					line(top, h, 0, powerTop, s => s.TotalPower, dim, 2.0);
					line(top, h, 0, powerTop, s => s.GpuPower, gpuBrush, 2.0);
					line(top, h, 0, powerTop, s => s.CpuPower, cpuBrush, 2.0);
					valueLine(top + 13.0, cpuBrush, shown?.CpuPower is double cw ? $"CPU {cw:F0} W" : "CPU –", fg);
					valueLine(top + 28.0, gpuBrush, shown is LiveSample gs ? gs.GpuTemp <= 0 ? "GPU asleep" : gs.GpuPower is double gw ? $"GPU {gw:F0} W" : "GPU not read (idle)" : "GPU –", fg);
					valueLine(top + 43.0, dim, shown?.TotalPower is double tw ? $"Total {(shown.Value.TotalEstimated ? "≈ " : "")}{tw:F0} W" : "Total –", fg);
					break;
				}

				case "fps":
				{
					// Frame rate (fps), with the target dashed.
					dc.DrawText(text("Frame rate", dim, 11.0), new Point(0, top - 2.0));
					double fpsMax = 0.0;
					int target = 0;
					foreach (LiveSample s in samples)
					{
						if (s.TimeUtc < start)
							continue;
						if (s.Fps is double f)
							fpsMax = Math.Max(fpsMax, f);
						if (s.TargetFps > 0 && s.Fps != null)
							target = s.TargetFps;
					}

					(double fpsTop, List<(double, string)> fpsLines) = scale(Math.Max(fpsMax, target), 30.0, "fps");
					grid(top, h, 0, fpsTop, fpsLines);
					line(top, h, 0, fpsTop, s => s.Fps != null && s.TargetFps > 0 ? s.TargetFps : null, null, 1.0, limitPen);
					line(top, h, 0, fpsTop, s => s.Fps, fpsBrush, 2.0);
					if (shown?.Fps is double fr)
					{
						valueLine(top + 13.0, fpsBrush, $"{fr:F0} fps", fg);
						if (shown.Value.TargetFps > 0)
							valueLine(top + 28.0, null, $"target {shown.Value.TargetFps} (dashed)", dim);
					}
					else
					{
						valueLine(top + 13.0, null, "no game running", dim);
					}

					break;
				}

				case "ms":
				{
					// Frame time (ms): the whole frame (grey), and how long the CPU (the game's busiest thread) and the
					// GPU work on it. The one that takes the whole frame is what holds the frame rate back.
					dc.DrawText(text("Frame time", dim, 11.0), new Point(0, top - 2.0));
					double longest = 0.0;
					foreach (LiveSample s in samples)
					{
						if (s.TimeUtc >= start && s.Fps is double f && f >= 1.0)
							longest = Math.Max(longest, 1000.0 / f);
					}

					(double msTop, List<(double, string)> msLines) = scale(Math.Min(longest, 100.0), 10.0, "ms");
					grid(top, h, 0, msTop, msLines);
					line(top, h, 0, msTop, s => s.Fps is double f && f >= 1.0 ? 1000.0 / f : null, dim, 2.0);
					line(top, h, 0, msTop, s => s.GpuFrameMs, gpuBrush, 2.0);
					line(top, h, 0, msTop, s => s.CpuFrameMs, cpuBrush, 2.0);
					if (shown?.Fps is double sf && sf >= 1.0)
					{
						valueLine(top + 13.0, cpuBrush, shown.Value.CpuFrameMs is double cm ? $"CPU {cm:F1} ms" : "CPU –", fg);
						valueLine(top + 28.0, gpuBrush, shown.Value.GpuFrameMs is double gm ? $"GPU {gm:F1} ms" : "GPU –", fg);
						valueLine(top + 43.0, dim, $"Frame {1000.0 / sf:F1} ms", fg);
					}
					else
					{
						valueLine(top + 13.0, null, "no game running", dim);
					}

					break;
				}
			}

			top += h + rowGap;
		}

		// Time axis.
		double axisTop = top - rowGap + 3.0;
		dc.DrawText(text($"{span.TotalMinutes:F0} min ago", dim, 10.0), new Point(plotLeft, axisTop));
		FormattedText nowText = text("now", dim, 10.0);
		dc.DrawText(nowText, new Point(plotRight - nowText.Width, axisTop));

		if (hoverTime is DateTime ht && this.hoverX is double hxx)
		{
			Pen cross = new(dim, 1.0);
			cross.Freeze();
			double cx = Math.Round(hxx) + 0.5;
			dc.DrawLine(cross, new Point(cx, 0), new Point(cx, axisTop));
			TimeSpan ago = end - ht;
			FormattedText agoText = text(ago.TotalSeconds < 60 ? $"{ago.TotalSeconds:F0} s ago" : $"{(int)ago.TotalMinutes}:{ago.Seconds:00} ago", fg, 10.0, true);
			double tx = Math.Clamp(cx - agoText.Width / 2.0, plotLeft, plotRight - agoText.Width);
			dc.DrawRectangle(this.brush("Theme.Background", Colors.Black), null, new Rect(tx - 3.0, axisTop, agoText.Width + 6.0, agoText.Height));
			dc.DrawText(agoText, new Point(tx, axisTop));
		}
	}

	/// <summary>
	/// The next "nice" number (1, 2, 2.5 or 5 times a power of ten) at or above a value.
	/// </summary>
	private static double niceCeiling(double v)
	{
		double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
		foreach (double m in new[] { 1.0, 2.0, 2.5, 5.0, 10.0 })
		{
			if (m * p >= v)
				return m * p;
		}

		return 10.0 * p;
	}
}
