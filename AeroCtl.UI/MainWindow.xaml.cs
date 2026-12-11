using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using AeroCtl.UI.SoftwareFan;
using AeroCtl.UI.Themes;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace AeroCtl.UI;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
	public AeroController Controller { get; }

	// The original AeroCtl version this fork is based on (git tags in this repo are AeroCtl Plus's own releases).
	public string GitInfo => $"AeroCtl Plus {App.Version} (based on AeroCtl v0.5.1)";

	public MainWindow(AeroController controller)
	{
		this.Controller = controller;
		this.InitializeComponent();
		this.restoreSections();
		this.restoreGraphRows();
		this.updateThemeButton();
		ThemeManager.ThemeChanged += this.onThemeChanged;
	}

	protected override void OnStateChanged(EventArgs e)
	{
		base.OnStateChanged(e);

		// Minimizing (or closing) only closes the window; AeroCtl keeps running in the tray.
		if (this.WindowState == WindowState.Minimized)
			this.Close();
	}

	protected override void OnClosed(EventArgs e)
	{
		ThemeManager.ThemeChanged -= this.onThemeChanged;
		base.OnClosed(e);
	}

	private void onThemeChanged(object sender, EventArgs e) => this.updateThemeButton();

	private void updateThemeButton()
	{
		this.ThemeButton.Content = ThemeManager.IsDark ? "☀ Light mode" : "☾ Dark mode";
	}

	private void onThemeClicked(object sender, RoutedEventArgs e)
	{
		ThemeManager.Apply(ThemeManager.IsDark ? ThemeManager.Light : ThemeManager.Dark);
		AeroSettings.Default.Theme = ThemeManager.Current;
		AeroSettings.Save();
	}

	private void onExitClicked(object sender, RoutedEventArgs e)
	{
		((App)Application.Current).ExitApp();
	}

	private int columns;

	/// <summary>
	/// Three columns when there's room, two when the window is narrower, one when it's narrow. Sections keep their
	/// order; the tall "Performance limits" gets a column of its own when there are three.
	/// </summary>
	private void onContentSizeChanged(object sender, SizeChangedEventArgs e)
	{
		int n = e.NewSize.Width >= 1500 ? 3 : e.NewSize.Width >= 820 ? 2 : 1;
		if (n == this.columns)
			return;

		this.columns = n;
		FrameworkElement[][] page = n switch
		{
			3 => [[this.SecPerf], [this.SecFans, this.SecGame, this.SecBattery], [this.SecSummary, this.SecKeyboard, this.SecDisplay]],
			2 => [[this.SecPerf, this.SecGame, this.SecBattery], [this.SecFans, this.SecSummary, this.SecKeyboard, this.SecDisplay], []],
			_ => [[this.SecPerf, this.SecSummary, this.SecFans, this.SecGame, this.SecKeyboard, this.SecDisplay, this.SecBattery], [], []],
		};
		FrameworkElement[][] bottom = n switch
		{
			3 => [[this.SecStatus], [this.SecGraph], [this.SecSystem]],
			2 => [[this.SecStatus], [this.SecGraph, this.SecSystem], []],
			_ => [[this.SecStatus, this.SecGraph, this.SecSystem], [], []],
		};

		place([this.Col0, this.Col1, this.Col2], [this.Col0Def, this.Col1Def, this.Col2Def], page, n);
		place([this.BCol0, this.BCol1, this.BCol2], [this.BCol0Def, this.BCol1Def, this.BCol2Def], bottom, n);

		// With three columns, "Performance limits" needs room for its table of drop-downs.
		this.Col0Def.MinWidth = n == 3 ? 680 : 0;
	}

	private static void place(System.Windows.Controls.StackPanel[] panels, System.Windows.Controls.ColumnDefinition[] defs,
		FrameworkElement[][] layout, int count)
	{
		foreach (System.Windows.Controls.StackPanel panel in panels)
			panel.Children.Clear();

		for (int i = 0; i < panels.Length; i++)
		{
			foreach (FrameworkElement section in layout[i])
				panels[i].Children.Add(section);
			defs[i].Width = i < count ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
		}
	}

	/// <summary>
	/// Sections the user folded up stay folded (remembered for all profiles).
	/// </summary>
	private void restoreSections()
	{
		List<string> collapsed = AeroSettings.Default.CollapsedSections ??= new();
		foreach (System.Windows.Controls.Expander section in new[]
		         {
			         this.SecPerf, this.SecFans, this.SecGame, this.SecBattery, this.SecSummary, this.SecKeyboard, this.SecDisplay,
			         this.SecStatus, this.SecGraph, this.SecSystem,
		         })
		{
			section.IsExpanded = !collapsed.Contains(section.Name);
			section.Expanded += this.onSectionToggled;
			section.Collapsed += this.onSectionToggled;
		}
	}

	private void onSectionToggled(object sender, RoutedEventArgs e)
	{
		if (sender is not System.Windows.Controls.Expander section || !ReferenceEquals(e.OriginalSource, section))
			return;

		List<string> collapsed = AeroSettings.Default.CollapsedSections ??= new();
		collapsed.Remove(section.Name);
		if (!section.IsExpanded)
			collapsed.Add(section.Name);
		AeroSettings.Save();
	}

	private bool restoringGraph;

	/// <summary>
	/// Ticks the charts the user picked last time (shared by all profiles).
	/// </summary>
	private void restoreGraphRows()
	{
		this.restoringGraph = true;
		List<string> rows = AeroSettings.Default.GraphRows;
		foreach (System.Windows.Controls.CheckBox box in this.GraphToggles.Children.OfType<System.Windows.Controls.CheckBox>())
			box.IsChecked = rows.Contains(box.Tag as string);
		this.Graph.Rows = rows;
		this.restoringGraph = false;
	}

	private void onGraphToggled(object sender, RoutedEventArgs e)
	{
		if (this.restoringGraph || this.Graph == null)
			return;

		List<string> rows = this.GraphToggles.Children.OfType<System.Windows.Controls.CheckBox>()
			.Where(b => b.IsChecked == true).Select(b => b.Tag as string).ToList();

		// At least one chart.
		if (rows.Count == 0 && sender is System.Windows.Controls.CheckBox last)
		{
			this.restoringGraph = true;
			last.IsChecked = true;
			this.restoringGraph = false;
			return;
		}

		this.Graph.Rows = rows;
		AeroSettings.Default.GraphRows = rows;
		AeroSettings.Save();
	}

	private void onForgetCpuFloorClicked(object sender, RoutedEventArgs e)
	{
		MessageBoxResult answer = MessageBox.Show(this,
			"Forget what AeroCtl learned about the CPU speed these games need? It starts learning again from the next game.",
			"Learned CPU floor", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
		if (answer == MessageBoxResult.OK)
			this.Controller.ForgetCpuFloor();
	}

	private static string pickColor(string current)
	{
		using ColorDialog dialog = new() { FullOpen = true, AnyColor = true };
		try
		{
			dialog.Color = ColorTranslator.FromHtml(current);
		}
		catch (Exception)
		{
			// Start with the default colour.
		}

		return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
			? $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}"
			: null;
	}

	private void onKeyboardColor1Clicked(object sender, RoutedEventArgs e)
	{
		if (pickColor(this.Controller.KeyboardColor1) is string c)
			this.Controller.KeyboardColor1 = c;
	}

	private void onKeyboardColor2Clicked(object sender, RoutedEventArgs e)
	{
		if (pickColor(this.Controller.KeyboardColor2) is string c)
			this.Controller.KeyboardColor2 = c;
	}

	private void onKeyboardGameKeysColorClicked(object sender, RoutedEventArgs e)
	{
		if (pickColor(this.Controller.KeyboardGameKeysColor) is string c)
			this.Controller.KeyboardGameKeysColor = c;
	}

	private bool refreshingApps;

	private async void onAddGameDropDownOpened(object sender, EventArgs e)
	{
		this.refreshingApps = true;
		try
		{
			this.AddGameBox.ItemsSource = await this.Controller.GetRunningAppsAsync();
			this.AddGameBox.SelectedItem = null;
		}
		finally
		{
			this.refreshingApps = false;
		}
	}

	private void onAddGameSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		if (this.refreshingApps || this.AddGameBox.SelectedItem is not AeroCtl.UI.GameMode.GameDetector.RunningApp app)
			return;

		this.Controller.AddGame(app.Name);

		// Back to the "Add a running app" placeholder.
		this.Dispatcher.BeginInvoke(() =>
		{
			this.refreshingApps = true;
			this.AddGameBox.SelectedItem = null;
			this.refreshingApps = false;
		});
	}

	#region Profiles

	private void onProfileTabClicked(object sender, RoutedEventArgs e)
	{
		if (sender is FrameworkElement { Tag: int index })
			this.Controller.SelectProfile(index);
	}

	private void onDeleteProfileClicked(object sender, RoutedEventArgs e)
	{
		e.Handled = true;
		if (sender is not FrameworkElement { Tag: int index } || index <= 0 || index >= this.Controller.ProfileTabs.Count)
			return;

		string name = this.Controller.ProfileTabs[index].Name;
		MessageBoxResult answer = MessageBox.Show(this,
			$"Delete the {name} profile? Its games and apps then use the Default profile.",
			"Delete profile", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
		if (answer == MessageBoxResult.OK)
			this.Controller.DeleteProfile(index);
	}

	private void onProfileNameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
	{
		if (e.Key != System.Windows.Input.Key.Enter || sender is not System.Windows.Controls.TextBox box)
			return;

		box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
		e.Handled = true;
	}

	private bool refreshingProfileApps;

	private async void onAddProfileDropDownOpened(object sender, EventArgs e)
	{
		this.refreshingProfileApps = true;
		try
		{
			this.AddProfileBox.ItemsSource = await this.Controller.GetNewProfileChoicesAsync();
			this.AddProfileBox.SelectedItem = null;
		}
		finally
		{
			this.refreshingProfileApps = false;
		}
	}

	private void onAddProfileSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		if (this.refreshingProfileApps || this.AddProfileBox.SelectedItem is not AeroController.NewProfileChoice choice)
			return;

		this.Controller.AddProfile(choice.Exe);

		// Back to the "New profile" placeholder.
		this.Dispatcher.BeginInvoke(() =>
		{
			this.refreshingProfileApps = true;
			this.AddProfileBox.SelectedItem = null;
			this.refreshingProfileApps = false;
		});
	}

	private System.Windows.Controls.ToolTip balanceTip;

	/// <summary>
	/// Explains the slider notch under the mouse.
	/// </summary>
	private void onBalanceSliderMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
	{
		if (sender is not System.Windows.Controls.Slider slider || slider.ActualWidth <= 14.0)
			return;

		if (this.balanceTip == null)
		{
			this.balanceTip = new System.Windows.Controls.ToolTip { MaxWidth = 420 };
			slider.ToolTip = this.balanceTip;
			System.Windows.Controls.ToolTipService.SetInitialShowDelay(slider, 150);
			System.Windows.Controls.ToolTipService.SetShowDuration(slider, 60000);
		}

		// The thumb is 14 px wide, so the notches run from 7 px in from each end.
		double x = e.GetPosition(slider).X;
		double fraction = Math.Clamp((x - 7.0) / (slider.ActualWidth - 14.0), 0.0, 1.0);
		AeroController.BalanceStep step = AeroController.BalanceStepFor((int)Math.Round(fraction * 100.0));
		bool current = step.Value == this.Controller.BalancePriority;
		this.balanceTip.Content = new System.Windows.Controls.TextBlock
		{
			TextWrapping = TextWrapping.Wrap,
			Text = $"{step.Name}{(current ? " (selected)" : "")}: {step.Description}",
		};
	}

	#endregion

	private void onRemoveChipClicked(object sender, RoutedEventArgs e)
	{
		if (sender is not FrameworkElement { Tag: string name } button)
			return;

		// Which list the chip belongs to is set on its ItemsControl's Tag.
		string kind = findParent<System.Windows.Controls.ItemsControl>(button)?.Tag as string ?? "game";

		if (kind == "notgame")
			this.Controller.RemoveNotGame(name);
		else
			this.Controller.RemoveGame(name);
	}

	private static T findParent<T>(DependencyObject child) where T : DependencyObject
	{
		for (DependencyObject d = System.Windows.Media.VisualTreeHelper.GetParent(child); d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
		{
			if (d is T t)
				return t;
		}

		return null;
	}

	private void onNotAGameClicked(object sender, RoutedEventArgs e)
	{
		this.Controller.MarkCurrentNotAGame();
	}

	private void onUseNvidiaClicked(object sender, RoutedEventArgs e)
	{
		string result = this.Controller.SetGameGpuPreference();
		MessageBox.Show(result, "Game GPU", MessageBoxButton.OK, MessageBoxImage.Information);
	}

	private bool hwEditorOpen;

	private async void onEditHwCurveClicked(object sender, RoutedEventArgs e)
	{
		if (this.hwEditorOpen) return;
		this.hwEditorOpen = true;
		try
		{
			IFanCurve curve;
			FanPoint[] points;

			// Try to read the curve from hardware.
			try
			{
				curve = this.Controller.Aero.Fans.GetFanCurve();
				points = new FanPoint[curve.Count];
				for (int i = 0; i < points.Length; ++i)
					points[i] = await curve.GetPointAsync(i);
			}
			catch (Exception ex)
			{
				this.Controller.FanException = ex;
				return;
			}

			// Open editor.
			FanCurveEditor editor = new FanCurveEditor(points, FanCurveKind.Step);
			editor.Owner = this;

			editor.CurveApplied += async (_, _) =>
			{
				// Apply curve back to hardware.
				try
				{
					for (int i = 0; i < curve.Count; ++i)
					{
						await curve.SetPointAsync(i, points[i]);
					}
				}
				catch (Exception ex)
				{
					this.Controller.FanException = ex;
				}
			};

			editor.ShowDialog();
		}
		finally
		{
			this.hwEditorOpen = false;
		}
	}

	private void editCurve(FanConfig current, Action<FanConfig> apply, Action<FanCurveEditor> addPresets = null)
	{
		FanConfig cfg = new FanConfig(current);
		List<FanPoint> curve = [..cfg.Curve];
		FanCurveEditor editor = new FanCurveEditor(curve, FanCurveKind.Linear);
		editor.Owner = this;
		addPresets?.Invoke(editor);
		editor.CurveApplied += (_, _) =>
		{
			cfg.Curve = [..curve];
			apply(cfg);
		};
		editor.ShowDialog();
	}

	private void editConfig(FanConfig current, Action<FanConfig> apply)
	{
		FanConfig cfg = new FanConfig(current);
		FanConfigEditor editor = new FanConfigEditor(cfg);
		editor.Owner = this;

		if (editor.ShowDialog() == true)
			apply(cfg);
	}

	// Desktop (not gaming) software curve, with the quiet preset.
	private void onEditSwCurveClicked(object sender, RoutedEventArgs e) =>
		this.editCurve(this.Controller.DesktopFanConfig, c => this.Controller.DesktopFanConfig = c,
			editor => editor.AddPreset("Quiet (fans off)",
				"Fans off until the CPU or GPU passes about 55 °C, then a slow, gentle ramp.",
				"When you're not gaming, the fans will use AeroCtl's quiet curve: they stay off until the CPU or GPU passes " +
				"about 55 °C, then start slowly and only speed up gently. Once on, they keep running until things have " +
				"cooled down a bit, so they don't keep switching on and off. The full-speed guards still protect the CPU " +
				"and GPU.\n\nThis replaces your current desktop curve and its settings, and switches the normal fan profile to " +
				"'Custom (software)'. Continue?",
				() =>
				{
					this.Controller.DesktopFanConfig = FanConfig.CreateQuietPreset();
					this.Controller.FanProfile = FanProfile.Software;
				}));

	private void onEditSwConfigClicked(object sender, RoutedEventArgs e) =>
		this.editConfig(this.Controller.DesktopFanConfig, c => this.Controller.DesktopFanConfig = c);

	// Gaming software curve, with the anti-throttle preset.
	private void onEditGameCurveClicked(object sender, RoutedEventArgs e) =>
		this.editCurve(this.Controller.SoftwareFanConfig, c => this.Controller.SoftwareFanConfig = c,
			editor => editor.AddPreset("Anti-throttle",
				"A curve tuned against throttling: ramps up early, reacts to how fast the temperature is rising, and goes to full speed before the CPU or GPU hits its limit.",
				"Games will use the software fan with the anti-throttle curve: the fans ramp up early, react to how fast " +
				"the temperature is rising, and go to full speed before the CPU or GPU reaches its limit.\n\n" +
				"This replaces your current gaming curve and its settings. Continue?",
				() =>
				{
					this.Controller.SoftwareFanConfig = FanConfig.CreateAntiThrottlePreset();
					this.Controller.GameFanProfile = FanProfile.Software;
				}));

	private void onEditGameConfigClicked(object sender, RoutedEventArgs e) =>
		this.editConfig(this.Controller.SoftwareFanConfig, c => this.Controller.SoftwareFanConfig = c);

	private void onOpenLogFolderClicked(object sender, RoutedEventArgs e)
	{
		Process.Start(new ProcessStartInfo(AeroSettings.Folder)
		{
			UseShellExecute = true
		});
	}

	private async void onResetKeyboardClicked(object sender, RoutedEventArgs e)
	{
		MessageBoxResult messageBoxResult = MessageBox.Show(
			"This will reset all keyboard settings (e.g. RGB LED colors). Are you sure?",
			"Reset keyboard",
			MessageBoxButton.YesNo,
			MessageBoxImage.Question);

		if (messageBoxResult == MessageBoxResult.Yes)
			await this.Controller.ResetKeyboard();
	}

	private async void onKeyboardRgbClicked(object sender, RoutedEventArgs e)
	{
		if (this.Controller.Aero.Keyboard.Rgb is not { } rgb)
			return;

		using ColorDialog dialog = new();

		if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
			return;

		// TODO: add more effects and whatnot. This is just basic solid color code but the principle is the same for
		// other effects as well.
		byte[] image = new byte[512];

		void setColor(int key, Color color)
		{
			image[4 * key + 0] = (byte)key;
			image[4 * key + 1] = color.R;
			image[4 * key + 2] = color.G;
			image[4 * key + 3] = color.B;
		}

		for (int i = 0; i < 128; ++i)
			setColor(i, dialog.Color);

		// Read current brightness from controller. This can be changed independently of this app by the user through
		// the keyboard brightness shortcut (Fn + Space).
		int brightness = (await rgb.GetEffectAsync()).Brightness;

		// Set new image.
		await rgb.SetImageAsync(1, image);
		await rgb.SetEffectAsync(new RgbEffect
		{
			Type = RgbEffectType.Custom1,
			Brightness = brightness,
		});
	}

	private void onLinkClicked(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
	{
		Process.Start(new ProcessStartInfo(e.Uri.ToString())
		{
			UseShellExecute = true
		});
	}

	private void onFanExceptionInfoClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
	{
		Exception ex = this.Controller.FanException;
		if (ex == null)
			return;

		MessageBox.Show(ex.ToString(), "Fan exception");
	}
}
