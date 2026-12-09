using System.Windows;
using AeroCtl.UI.SoftwareFan;

namespace AeroCtl.UI;

/// <summary>
/// Interaction logic for FanConfigEditor.xaml
/// </summary>
public partial class FanConfigEditor : Window
{
	public FanConfig Config { get; }

	public FanConfigEditor(FanConfig config)
	{
		this.Config = config;
		this.InitializeComponent();
	}

	private void onPresetClicked(object sender, RoutedEventArgs e)
	{
		this.Config.CopyFrom(FanConfig.CreateAntiThrottlePreset());
	}

	private void onOkClicked(object sender, RoutedEventArgs e)
	{
		if (!this.Config.IsValid)
		{
			System.Windows.MessageBox.Show("Some values are out of range (ramp speeds must be above 0, nothing can be negative).",
				"Fan configuration", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		this.DialogResult = true;
		this.Close();
	}
}
