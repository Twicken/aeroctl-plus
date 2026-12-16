using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
	/// The software fan's Custom curve 1 (before 1.8: its curve while gaming).
	/// </summary>
	public FanConfig SoftwareFanConfig { get; set; }

	/// <summary>
	/// The software fan's Custom curve 2 (before 1.8: its curve when not gaming).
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

	/// <summary>
	/// Outside games: keep the CPU / GPU at or below these temperatures (°C, 0 = no limit).
	/// </summary>
	public int CpuTempTargetNormal { get; set; }
	public int GpuTempTargetNormal { get; set; }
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
	/// Use AeroCtl Plus's own power plan while it runs (see <see cref="Limits.AeroPowerPlan"/>).
	/// </summary>
	public bool OwnPowerPlan { get; set; } = true;

	/// <summary>
	/// The power plan that was active before AeroCtl switched to its own, to put back when it closes.
	/// </summary>
	public string PowerPlanBefore { get; set; }

	/// <summary>
	/// Outside games, let the CPU slow down when it isn't busy.
	/// </summary>
	public bool CpuPowerSaving { get; set; } = true;

	/// <summary>
	/// While gaming with auto balance: use the frame rate to run the CPU only as fast as the game needs.
	/// </summary>
	public bool FrameRateCpuSaver { get; set; }

	/// <summary>
	/// 1.5's separate top speeds for auto balance (MHz, 0 = none). Only read, to move them into the "while gaming"
	/// limits (see <see cref="mergeTopSpeeds"/>).
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int BalanceCpuMaxMhz { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int BalanceGpuMaxMhz { get; set; }

	/// <summary>
	/// Whether the settings have been moved to "the 'while gaming' limits are auto balance's top speeds" (1.5.1).
	/// </summary>
	public bool GamingLimitsAreBalanceTops { get; set; }

	/// <summary>
	/// GPU memory speed cap (MHz, 0 = full speed) when no game is running.
	/// </summary>
	public int GpuMemMhzNormal { get; set; }

	/// <summary>
	/// GPU memory speed cap (MHz, 0 = full speed) while gaming. Applied once when a game starts, never mid-game.
	/// </summary>
	public int GpuMemMhzGaming { get; set; }

	/// <summary>
	/// The frame rate the profile's games should reach (0 = none), for the game summary and the learned CPU floor.
	/// </summary>
	public int FrameRateTarget { get; set; }

	/// <summary>
	/// With auto balance: don't slow the CPU below the speed each game needs (learned from its frame rate).
	/// </summary>
	public bool LearnCpuFloor { get; set; } = true;

	/// <summary>
	/// Control Center's GPU "Turbo": +10 W NVIDIA power limit. The firmware forgets it at every restart and (on the
	/// Aero 15 XC) can't report it, so AeroCtl keeps the choice and sets it again each time it starts.
	/// </summary>
	public bool GpuTurbo { get; set; }

	/// <summary>
	/// While gaming: find the highest GPU clock the cooling can hold, so NVIDIA's heat limit doesn't keep cutting the
	/// clock and letting it jump back (see <see cref="Limits.SteadyGpuClock"/>).
	/// </summary>
	public bool SteadyGpuClock { get; set; }

	/// <summary>
	/// Memory speeds the NVIDIA driver offers (MHz), remembered so the choices are there while the GPU sleeps.
	/// </summary>
	public List<int> GpuMemoryClocks { get; set; } = new();

	/// <summary>
	/// What the live graph shows: temp, cpu, gpu, power, fps.
	/// </summary>
	public List<string> GraphRows { get; set; } = ["temp", "power", "fps"];

	/// <summary>
	/// Window sections the user has collapsed.
	/// </summary>
	public List<string> CollapsedSections { get; set; } = new();

	/// <summary>
	/// Power plans' own minimum processor state and energy preference (AC, DC, AC, DC), to put back.
	/// </summary>
	public Dictionary<string, uint[]> CpuEfficiencyOriginals { get; set; } = new();

	/// <summary>
	/// Profiles: each holds its own copy of the settings in <see cref="ProfileKeys"/>. The first one is the default
	/// profile. The settings above are always those of the profile in use (<see cref="ActiveProfile"/>).
	/// </summary>
	public List<SettingsProfile> Profiles { get; set; } = new();

	/// <summary>
	/// Index of the profile in use.
	/// </summary>
	public int ActiveProfile { get; set; }

	/// <summary>
	/// Index of the profile picked by hand (in use whenever no app has switched to its own).
	/// </summary>
	public int BaseProfile { get; set; }

	/// <summary>
	/// After a game or app closes, switch to the default profile (otherwise back to the one picked by hand).
	/// </summary>
	public bool ReturnToDefaultAfterGame { get; set; } = true;

	/// <summary>
	/// The settings each profile has its own copy of. The rest (theme, tray icon, game detection, ...) are shared.
	/// </summary>
	public static readonly string[] ProfileKeys =
	[
		// Fans
		nameof(FanProfile), nameof(FixedFanSpeed), nameof(AutoFanAdjust), nameof(FanProfileAlt),
		nameof(SoftwareFanConfig), nameof(DesktopFanConfig),
		// Display and battery
		nameof(DisplayFrequencyAc), nameof(DisplayFrequencyDc), nameof(AutoStaticControl), nameof(ChargeStop),
		// Game mode and performance
		nameof(GameFanProfile), nameof(GameThermalTarget), nameof(ThermalTarget),
		nameof(CpuMaxMhzNormal), nameof(CpuMaxMhzGaming), nameof(GpuMaxMhzNormal), nameof(GpuMaxMhzGaming),
		nameof(GpuTempTargetGaming), nameof(CpuTempTarget), nameof(GpuTempTargetNormal), nameof(CpuTempTargetNormal), nameof(AutoBalance), nameof(AutoBalanceThermalTarget),
		nameof(BalancePriority), nameof(FrameRateCpuSaver), nameof(GpuClockOffset), nameof(CpuPowerSaving),
		nameof(GpuMemMhzNormal), nameof(GpuMemMhzGaming), nameof(FrameRateTarget), nameof(LearnCpuFloor),
		nameof(GpuTurbo), nameof(SteadyGpuClock),
		// Keyboard lighting
		nameof(KeyboardEffect), nameof(KeyboardPresetColor), nameof(KeyboardSpeed), nameof(KeyboardDirection),
		nameof(KeyboardColor1), nameof(KeyboardColor2), nameof(KeyboardGameKeysColor), nameof(KeyboardHighlightGameKeys),
		nameof(KeyboardBrightness),
	];

	private static readonly PropertyInfo[] profileProperties =
		ProfileKeys.Select(k => typeof(AeroSettings).GetProperty(k)).ToArray();

	/// <summary>
	/// A copy of the current per-profile settings.
	/// </summary>
	public JsonObject CaptureProfile()
	{
		JsonObject o = new();
		foreach (PropertyInfo p in profileProperties)
			o[p.Name] = JsonSerializer.SerializeToNode(p.GetValue(this), p.PropertyType);
		return o;
	}

	/// <summary>
	/// Makes a profile's settings the current ones (settings the profile doesn't have stay as they are).
	/// </summary>
	public void RestoreProfile(JsonObject o)
	{
		if (o == null)
			return;

		foreach (PropertyInfo p in profileProperties)
		{
			if (!o.TryGetPropertyValue(p.Name, out JsonNode node))
				continue;

			try
			{
				p.SetValue(this, node == null ? null : node.Deserialize(p.PropertyType));
			}
			catch (Exception)
			{
				// Unreadable value: keep the current one.
			}
		}
	}

	/// <summary>
	/// Sets up the default profile the first time (from the settings so far), and keeps the indexes valid.
	/// </summary>
	private void ensureProfiles()
	{
		this.Profiles ??= new();
		this.Profiles.RemoveAll(p => p == null);
		if (this.Profiles.Count == 0)
		{
			this.Profiles.Add(new SettingsProfile
			{
				Name = "Default",
				// The old "My games" list: those apps keep switching game mode on, with the default settings.
				Apps = GameMode.GameDetector.ParseExeList(this.GameExeList).ToList(),
				Settings = this.CaptureProfile(),
			});
			this.ActiveProfile = 0;
			this.BaseProfile = 0;
		}

		this.Profiles[0].Name = "Default";
		this.mergeTopSpeeds();
		this.migrateFanProfiles();

		// Settings added in a later version: every profile starts with their default, rather than whatever the
		// profile in use happened to have when switching to it.
		JsonObject defaults = new AeroSettings().CaptureProfile();
		foreach (SettingsProfile p in this.Profiles)
		{
			p.Apps ??= new();
			if (p.Settings == null)
				continue;
			foreach (KeyValuePair<string, JsonNode> d in defaults)
			{
				if (!p.Settings.ContainsKey(d.Key))
					p.Settings[d.Key] = d.Value?.DeepClone();
			}

			migrateFanProfiles(p.Settings);
		}

		this.GpuMemoryClocks ??= new();
		this.CollapsedSections ??= new();
		if (this.GraphRows == null || this.GraphRows.Count == 0)
			this.GraphRows = ["temp", "power", "fps"];

		if (this.ActiveProfile < 0 || this.ActiveProfile >= this.Profiles.Count)
			this.ActiveProfile = 0;
		if (this.BaseProfile < 0 || this.BaseProfile >= this.Profiles.Count)
			this.BaseProfile = 0;
	}

	/// <summary>
	/// Before 1.8 the software fan was one fan profile with two curves: SoftwareFanConfig while gaming and
	/// DesktopFanConfig the rest of the time. Wherever it's picked, it becomes Anti-throttle or Silent if that curve is
	/// still the preset, otherwise the custom curve that holds it (1 = the old gaming curve, 2 = the old desktop
	/// curve), so the fans run exactly as before. For the settings in use; profiles are done by the overload below.
	/// </summary>
	private void migrateFanProfiles()
	{
		bool silent = this.DesktopFanConfig == null || this.DesktopFanConfig.SameAs(FanConfig.CreateQuietPreset());
		bool antiThrottle = this.SoftwareFanConfig?.SameAs(FanConfig.CreateAntiThrottlePreset()) == true;

		this.FanProfile = FanProfiles.Migrate(this.FanProfile, false, silent, antiThrottle);
		this.FanProfileAlt = FanProfiles.Migrate(this.FanProfileAlt, false, silent, antiThrottle);
		this.GameFanProfile = FanProfiles.Migrate(this.GameFanProfile, true, silent, antiThrottle);

		// A gaming curve that was never edited was the plain default; keep it rather than the new default.
		int curve1 = (int)global::AeroCtl.UI.FanProfile.Curve1;
		if (this.SoftwareFanConfig == null && (this.FanProfile == curve1 || this.FanProfileAlt == curve1 || this.GameFanProfile == curve1))
			this.SoftwareFanConfig = new FanConfig();
	}

	/// <summary>
	/// <see cref="migrateFanProfiles()"/> for a stored profile.
	/// </summary>
	private static void migrateFanProfiles(JsonObject o)
	{
		static FanConfig readConfig(JsonObject o, string key)
		{
			try
			{
				return o[key]?.Deserialize<FanConfig>();
			}
			catch (Exception)
			{
				return null;
			}
		}

		static int? readInt(JsonObject o, string key)
		{
			try
			{
				return o[key]?.GetValue<int>();
			}
			catch (Exception)
			{
				return null;
			}
		}

		FanConfig desktop = readConfig(o, nameof(DesktopFanConfig));
		FanConfig gaming = readConfig(o, nameof(SoftwareFanConfig));
		bool silent = desktop == null || desktop.SameAs(FanConfig.CreateQuietPreset());
		bool antiThrottle = gaming?.SameAs(FanConfig.CreateAntiThrottlePreset()) == true;
		bool usesCurve1 = false;

		foreach ((string key, bool gamingSlot) in new[] { (nameof(FanProfile), false), (nameof(FanProfileAlt), false), (nameof(GameFanProfile), true) })
		{
			if (readInt(o, key) is not int stored)
				continue;

			int migrated = FanProfiles.Migrate(stored, gamingSlot, silent, antiThrottle);
			if (migrated != stored)
				o[key] = migrated;
			usesCurve1 |= migrated == (int)global::AeroCtl.UI.FanProfile.Curve1;
		}

		if (usesCurve1 && gaming == null)
			o[nameof(SoftwareFanConfig)] = JsonSerializer.SerializeToNode(new FanConfig());
	}

	/// <summary>
	/// From 1.5.1 the "while gaming" CPU and GPU limits are also auto balance's top speeds. Before, auto balance
	/// ignored them (and 1.5 had separate top speeds for it), so profiles with auto balance on get the top speeds they
	/// had (none before 1.5) and work exactly as before; profiles without auto balance keep their limits. Runs once.
	/// </summary>
	private void mergeTopSpeeds()
	{
		if (this.GamingLimitsAreBalanceTops)
			return;
		this.GamingLimitsAreBalanceTops = true;

		if (this.AutoBalance)
		{
			this.CpuMaxMhzGaming = this.BalanceCpuMaxMhz;
			this.GpuMaxMhzGaming = this.BalanceGpuMaxMhz;
		}

		this.BalanceCpuMaxMhz = 0;
		this.BalanceGpuMaxMhz = 0;

		foreach (SettingsProfile p in this.Profiles)
		{
			JsonObject s = p.Settings;
			if (s == null)
				continue;

			// A profile without the setting has auto balance's default (on).
			bool auto = !s.TryGetPropertyValue(nameof(AutoBalance), out JsonNode a) || a is not JsonValue av
			                                                                      || !av.TryGetValue(out bool on) || on;
			if (auto)
			{
				s[nameof(CpuMaxMhzGaming)] = intIn(s, nameof(BalanceCpuMaxMhz));
				s[nameof(GpuMaxMhzGaming)] = intIn(s, nameof(BalanceGpuMaxMhz));
			}

			s.Remove(nameof(BalanceCpuMaxMhz));
			s.Remove(nameof(BalanceGpuMaxMhz));
		}
	}

	private static int intIn(JsonObject o, string key) =>
		o.TryGetPropertyValue(key, out JsonNode n) && n is JsonValue v && v.TryGetValue(out int i) ? i : 0;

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
	/// Keyboard backlight level: 0 = off, 1 = low, 2 = high, -1 = as the keyboard has it (set with Fn + Space).
	/// </summary>
	public int KeyboardBrightness { get; set; } = -1;

	/// <summary>
	/// Show a pop-up when an Fn key changes something (screen or keyboard brightness, fans, Wi-Fi, ...).
	/// </summary>
	public bool FnKeyPopups { get; set; } = true;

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

		if (Default == null)
			Default = new();
		Default.ensureProfiles();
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
				// The profile in use gets the current settings.
				if (Default.ActiveProfile >= 0 && Default.ActiveProfile < Default.Profiles.Count)
					Default.Profiles[Default.ActiveProfile].Settings = Default.CaptureProfile();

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

/// <summary>
/// A named set of settings, used when picked by hand or when one of its apps starts.
/// </summary>
public class SettingsProfile
{
	public string Name { get; set; }

	/// <summary>
	/// Apps (exe names) that switch to this profile while they run. An app is in at most one profile.
	/// </summary>
	public List<string> Apps { get; set; } = new();

	/// <summary>
	/// The profile's own copy of the settings in <see cref="AeroSettings.ProfileKeys"/>.
	/// </summary>
	public JsonObject Settings { get; set; }
}
