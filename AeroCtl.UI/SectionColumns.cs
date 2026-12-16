using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AeroCtl.UI;

/// <summary>
/// Lays the window's sections out in up to three columns. With <see cref="EvenColumns"/> on, every column is the same
/// height (at most <see cref="MaxAreaHeight"/>): a column that's too tall takes the height from its tallest sections
/// (they scroll inside), and one that's too short lets its last open section grow, so the boxes line up. Otherwise
/// each section is as tall as it needs, up to <see cref="MaxSectionHeight"/>.
/// </summary>
public sealed class SectionColumns : Panel
{
	// The shortest a section that's open gets when the column is short of room: its header and a few lines.
	private const double minOpenHeight = 110.0;

	// The shortest a list (see ShrinkFirst) gets before the other sections give up height too.
	private const double listFloor = 150.0;

	/// <summary>
	/// Marks a section that's mostly a list or a chart (the game summary, the live graph): when its column is short of
	/// room, it gives up height first (down to a few lines), so the settings around it can stay whole.
	/// </summary>
	public static readonly DependencyProperty ShrinkFirstProperty = DependencyProperty.RegisterAttached(
		"ShrinkFirst", typeof(bool), typeof(SectionColumns),
		new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

	public static bool GetShrinkFirst(DependencyObject d) => (bool)d.GetValue(ShrinkFirstProperty);

	public static void SetShrinkFirst(DependencyObject d, bool value) => d.SetValue(ShrinkFirstProperty, value);

	private FrameworkElement[][] layout = [];
	private int count = 1;
	private readonly Dictionary<UIElement, double> heights = new();
	private double naturalHeight, firmHeight;

	/// <summary>
	/// Which sections go in which column (top to bottom), and how many columns there are.
	/// </summary>
	public void SetLayout(FrameworkElement[][] columns, int columnCount)
	{
		this.layout = columns;
		this.count = Math.Clamp(columnCount, 1, columns.Length);
		this.InvalidateMeasure();
	}

	private bool evenColumns;

	/// <summary>
	/// All columns the same height.
	/// </summary>
	public bool EvenColumns
	{
		get => this.evenColumns;
		set
		{
			if (this.evenColumns == value)
				return;
			this.evenColumns = value;
			this.InvalidateMeasure();
		}
	}

	private double maxAreaHeight = double.PositiveInfinity;

	/// <summary>
	/// The most the columns get with <see cref="EvenColumns"/> on.
	/// </summary>
	public double MaxAreaHeight
	{
		get => this.maxAreaHeight;
		set
		{
			if (Math.Abs(this.maxAreaHeight - value) < 0.5)
				return;
			this.maxAreaHeight = value;
			this.InvalidateMeasure();
		}
	}

	private double maxSectionHeight = double.PositiveInfinity;

	/// <summary>
	/// The most one section gets with <see cref="EvenColumns"/> off.
	/// </summary>
	public double MaxSectionHeight
	{
		get => this.maxSectionHeight;
		set
		{
			if (Math.Abs(this.maxSectionHeight - value) < 0.5)
				return;
			this.maxSectionHeight = value;
			this.InvalidateMeasure();
		}
	}

	private double firstColumnMinWidth;

	/// <summary>
	/// The narrowest the first column gets with three columns (the other two share the rest).
	/// </summary>
	public double FirstColumnMinWidth
	{
		get => this.firstColumnMinWidth;
		set
		{
			this.firstColumnMinWidth = value;
			this.InvalidateMeasure();
		}
	}

	/// <summary>
	/// The tallest column with every section at its full height.
	/// </summary>
	public double NaturalHeight => this.naturalHeight;

	/// <summary>
	/// The tallest column with its lists (see ShrinkFirst) cut down to a few lines and everything else at full height.
	/// </summary>
	public double FirmHeight => this.firmHeight;

	/// <summary>
	/// Raised (after layout) when <see cref="NaturalHeight"/> or <see cref="FirmHeight"/> changes, e.g. a section was
	/// opened or closed.
	/// </summary>
	public event EventHandler NaturalHeightChanged;

	private double[] columnWidths(double total)
	{
		double[] w = new double[this.layout.Length];
		if (this.count == 3)
		{
			w[0] = Math.Min(total, Math.Max(this.firstColumnMinWidth, total / 3.0));
			w[1] = w[2] = Math.Max(0.0, (total - w[0]) / 2.0);
		}
		else
		{
			for (int i = 0; i < this.count; ++i)
				w[i] = total / this.count;
		}

		return w;
	}

	private bool inLayout(UIElement child)
	{
		for (int i = 0; i < this.count; ++i)
		{
			if (Array.IndexOf(this.layout[i], child) >= 0)
				return true;
		}

		return false;
	}

	protected override Size MeasureOverride(Size available)
	{
		this.heights.Clear();
		if (this.layout.Length == 0)
			return new Size();

		double total = double.IsInfinity(available.Width) ? 1500.0 : available.Width;
		double[] widths = this.columnWidths(total);

		foreach (UIElement child in this.InternalChildren)
		{
			if (!this.inLayout(child))
				child.Measure(new Size(0, 0));
		}

		// Every section at its full height first.
		double[][] natural = new double[this.count][];
		bool[][] lists = new bool[this.count][];
		double tallest = 0.0, firm = 0.0;
		for (int c = 0; c < this.count; ++c)
		{
			FrameworkElement[] items = this.layout[c];
			natural[c] = new double[items.Length];
			lists[c] = new bool[items.Length];
			double columnFirm = 0.0;
			for (int i = 0; i < items.Length; ++i)
			{
				items[i].Measure(new Size(widths[c], double.PositiveInfinity));
				natural[c][i] = items[i].DesiredSize.Height;
				lists[c][i] = GetShrinkFirst(items[i]) && items[i] is Expander { IsExpanded: true };
				columnFirm += lists[c][i] ? Math.Min(natural[c][i], listFloor) : natural[c][i];
			}

			tallest = Math.Max(tallest, natural[c].Sum());
			firm = Math.Max(firm, columnFirm);
		}

		if (Math.Abs(tallest - this.naturalHeight) >= 0.5 || Math.Abs(firm - this.firmHeight) >= 0.5)
		{
			this.naturalHeight = tallest;
			this.firmHeight = firm;
			this.Dispatcher.BeginInvoke(() => this.NaturalHeightChanged?.Invoke(this, EventArgs.Empty));
		}

		double areaHeight = this.evenColumns ? Math.Min(this.maxAreaHeight, tallest) : double.NaN;
		double used = 0.0;
		for (int c = 0; c < this.count; ++c)
		{
			FrameworkElement[] items = this.layout[c];
			bool[] open = items.Select(x => x is Expander { IsExpanded: true } && x.Visibility == Visibility.Visible).ToArray();
			double[] given = this.evenColumns
				? share(natural[c], areaHeight, open, lists[c])
				: natural[c].Select(h => Math.Min(h, this.maxSectionHeight)).ToArray();

			for (int i = 0; i < items.Length; ++i)
			{
				if (given[i] < natural[c][i] - 0.5)
					items[i].Measure(new Size(widths[c], given[i]));
				this.heights[items[i]] = given[i];
			}

			used = Math.Max(used, given.Sum());
		}

		return new Size(total, used);
	}

	/// <summary>
	/// Splits a column's height between its sections. Room to spare goes to the last open section. When short, lists
	/// give up height first (down to a few lines), then the tallest open sections, down to an even share (and never
	/// below a few lines).
	/// </summary>
	private static double[] share(double[] natural, double height, bool[] open, bool[] lists)
	{
		int n = natural.Length;
		double[] given = (double[])natural.Clone();
		double sum = natural.Sum();
		if (n == 0)
			return given;

		if (sum <= height)
		{
			int last = Array.FindLastIndex(open, o => o);
			if (last >= 0)
				given[last] += height - sum;
			return given;
		}

		// Lists first.
		double excess = sum - height;
		for (int i = 0; i < n && excess > 0; ++i)
		{
			if (!lists[i] || natural[i] <= listFloor)
				continue;
			double cut = Math.Min(excess, natural[i] - listFloor);
			given[i] -= cut;
			excess -= cut;
		}

		if (excess <= 0)
			return given;

		// Closed sections keep their header, and lists stay at their few lines; the other open ones share what's
		// left, the shortest first.
		double remaining = height;
		List<int> flexible = new();
		for (int i = 0; i < n; ++i)
		{
			if (open[i] && !lists[i])
				flexible.Add(i);
			else
				remaining -= given[i];
		}

		flexible.Sort((a, b) => natural[a].CompareTo(natural[b]));
		for (int k = 0; k < flexible.Count; ++k)
		{
			int i = flexible[k];
			double even = remaining / (flexible.Count - k);
			given[i] = natural[i] <= even ? natural[i] : Math.Max(Math.Min(natural[i], minOpenHeight), even);
			remaining -= given[i];
		}

		return given;
	}

	protected override Size ArrangeOverride(Size final)
	{
		double[] widths = this.columnWidths(final.Width);
		double x = 0.0;
		for (int c = 0; c < this.count; ++c)
		{
			double y = 0.0;
			foreach (FrameworkElement item in this.layout[c])
			{
				double h = this.heights.TryGetValue(item, out double given) ? given : item.DesiredSize.Height;
				item.Arrange(new Rect(x, y, widths[c], h));
				y += h;
			}

			x += widths[c];
		}

		foreach (UIElement child in this.InternalChildren)
		{
			if (!this.inLayout(child))
				child.Arrange(new Rect(0, 0, 0, 0));
		}

		return final;
	}
}

/// <summary>
/// The scrolling body of a section. The mouse wheel only scrolls it while there's something to scroll in that
/// direction; otherwise the wheel goes on to the page around it.
/// </summary>
public sealed class SectionScrollViewer : ScrollViewer
{
	protected override void OnMouseWheel(MouseWheelEventArgs e)
	{
		bool canScroll = this.ScrollableHeight > 0.5 &&
		                 (e.Delta > 0 ? this.VerticalOffset > 0.5 : this.VerticalOffset < this.ScrollableHeight - 0.5);
		if (canScroll)
			base.OnMouseWheel(e);
	}
}
