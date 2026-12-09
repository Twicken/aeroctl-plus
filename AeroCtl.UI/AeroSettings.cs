using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using AeroCtl.UI.SoftwareFan;

namespace AeroCtl.UI;

/// <summary>
/// Contains the user settings of the app.
/// </summary>
public class AeroSettings
{
	public int FanProfile { get; set; } = 1;
	public double FixedFanSpeed { get; set; }
	public double AutoFanAdjust { get; set; }
	public bool StartMinimized { get; set; }
	public int FanProfileAlt { get; set; }
	/// <summary>
	/// Software fan curve while gaming.
	/// </summary>
	public FanConfig SoftwareFanConfig { get; set; }

	/// <summary>
	/// Software fan curve when not gaming.
	/// </summary>
	public FanConfig DesktopFanConfig { get; set; }
	public uint DisplayFrequencyAc { get; set; }
	public uint DisplayFrequencyDc { get; set; }
	public int ChargeStop { get; set; } = -1;
	public bool AutoStaticControl { get; set; }
	public bool AutoGameMode { get; set; } = true;
	public int GameFanProfile { get; set; } = (int)global::AeroCtl.UI.FanProfile.Gaming;
	public bool GameThermalTarget { get; set; } = true;
	public bool GameDetectByGpu { get; set; } = true;
	public string GameExeList { get; set; } = "";
	public string NotGameList { get; set; } = "";
	public int TrayIconMode { get; set; } = 1;
	public bool ThrottleLogging { get; set; }

	/// <summary>
	/// Remembered "Aggressive thermal target" choice (null = not chosen yet).
	/// </summary>
	public bool? ThermalTarget { get; set; }

	public int CpuMaxMhzNormal { get; set; }
	public int CpuMaxMhzGaming { get; set; } = 3500;
	public int GpuMaxMhzNormal { get; set; }
	public int GpuMaxMhzGaming { get; set; }
	public int GpuTempTargetGaming { get; set; }
	public bool AutoBalance { get; set; } = true;

	/// <summary>
	/// Whether auto balance may switch the aggressive thermal target.
	/// </summary>
	public bool AutoBalanceThermalTarget { get; set; } = true;

	/// <summary>
	/// GPU clock offset (undervolt) while gaming, MHz (0 = off).
	/// </summary>
	public int GpuClockOffset { get; set; }

	/// <summary>
	/// Offset currently applied (cleared when AeroCtl removes it); left set means the last session ended abnormally.
	/// </summary>
	public int GpuOffsetInUse { get; set; }

	public DateTime? GpuOffsetSinceUtc { get; set; }

	public int GpuOffsetLastBad { get; set; }

	public string GpuOffsetLastProblem { get; set; }

	/// <summary>
	/// Gaming time at the current offset without problems (minutes).
	/// </summary>
	public double GpuOffsetStableMinutes { get; set; }

	/// <summary>
	/// Highest GPU clock seen without the undervolt (MHz).
	/// </summary>
	public int GpuStockMaxMhz { get; set; }
	public int BalancePriority { get; set; } = 75;
	public int CpuTempTarget { get; set; } = 85;

	/// <summary>
	/// Learned power of everything except CPU and GPU (W), used to estimate the total when plugged in.
	/// </summary>
	public double RestOfSystemWatts { get; set; } = 15.0;

	/// <summary>
	/// Power plan values from before AeroCtl limited the CPU, per power plan (AC, DC), so they can be put back.
	/// </summary>
	public Dictionary<string, uint[]> CpuFrequencyOriginals { get; set; } = new();

	/// <summary>
	/// Outside games, let the CPU slow down when it isn't busy.
	/// </summary>
	public bool CpuPowerSaving { get; set; } = true;

	/// <summary>
	/// While gaming with auto balance: use the frame rate to run the CPU only as fast as the game needs.
	/// </summary>
	public bool FrameRateCpuSaver { get; set; }

	/// <summary>
	/// Power plans' own minimum processor state and energy preference (AC, DC, AC, DC), to put back.
	/// </summary>
	public Dictionary<string, uint[]> CpuEfficiencyOriginals { get; set; } = new();

	public string Theme { get; set; } = "Dark";

	public string KeyboardEffect { get; set; } = "leave";
	public int KeyboardPresetColor { get; set; } = 7; // White
	public int KeyboardSpeed { get; set; } = 5;
	public int KeyboardDirection { get; set; } = 1;
	public string KeyboardColor1 { get; set; } = "#00A0FF";
	public string KeyboardColor2 { get; set; } = "#FF2878";
	public string KeyboardGameKeysColor { get; set; } = "#FF5000";
	public bool KeyboardHighlightGameKeys { get; set; } = true;

	/// <summary>
	/// Whether the "still running in the tray" hint was shown.
	/// </summary>
	public bool TrayHintShown { get; set; }

	/// <summary>
	/// Folder the settings (and the throttle log) are stored in.
	/// </summary>
	public static string Folder => Path.GetDirectoryName(configPath);

	private static readonly string configPath;
	public static AeroSettings Default { get; } = new();

	/// <summary>
	/// Loads settings from a json file in local app data.
	/// </summary>
	static AeroSettings()
	{
		string dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		dir = Path.Combine(dir, "AeroCtl");
		Directory.CreateDirectory(dir);

		configPath = Path.Combine(dir, "AeroCtl.json");

		try
		{
			using Stream stream = new FileStream(configPath, FileMode.Open, FileAccess.Read);
			Default = JsonSerializer.Deserialize<AeroSettings>(stream);
		}
		catch (FileNotFoundException)
		{
			Default = new();
		}
		catch (Exception ex)
		{
			StringBuilder str = new StringBuilder();
			str.AppendLine("Failed to load configuration file:");
			str.AppendLine(configPath);
			str.AppendLine();
			str.Append(ex.Message);
			MessageBox.Show(str.ToString(), "Configuration error", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	/// <summary>
	/// Saves the settings in a json file in local app data.
	/// </summary>
	private static readonly object saveLock = new();

	public static void Save()
	{
		lock (saveLock)
		{
			try
			{
				// Write to a temporary file first so a crash can't leave a half-written settings file.
				string tmp = configPath + ".tmp";
				using (Stream stream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
				{
					JsonSerializer.Serialize(stream, Default, new JsonSerializerOptions
					{
						WriteIndented = true
					});
				}

				File.Move(tmp, configPath, true);
			}
			catch (IOException)
			{
				// Try again with the next change.
			}
		}
	}
}
