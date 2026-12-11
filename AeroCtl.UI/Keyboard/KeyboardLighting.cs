using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AeroCtl.UI.Lighting;

/// <summary>
/// A keyboard lighting choice for the drop-down.
/// </summary>
/// <param name="Id">Stored in the settings.</param>
/// <param name="Label">Shown to the user.</param>
/// <param name="Factory">Effect built into the keyboard's own firmware (runs without AeroCtl).</param>
/// <param name="HardwareType">The firmware effect, if any.</param>
/// <param name="Colors">How many custom colours it uses (AeroCtl effects).</param>
/// <param name="UsesPresetColor">Uses one of the firmware's preset colours.</param>
/// <param name="UsesSpeed">Has a speed setting.</param>
/// <param name="UsesDirection">Has a direction setting.</param>
public sealed record KeyboardEffectChoice(
	string Id,
	string Label,
	bool Factory,
	RgbEffectType? HardwareType = null,
	int Colors = 0,
	bool UsesPresetColor = false,
	bool UsesSpeed = false,
	bool UsesDirection = false)
{
	public bool HasColor1 => this.Colors >= 1;
	public bool HasColor2 => this.Colors >= 2;

	/// <summary>
	/// Whether AeroCtl draws this effect itself (per-key colours).
	/// </summary>
	public bool IsCustom => !this.Factory && this.Id is not (KeyboardLighting.LeaveId or KeyboardLighting.OffId);
}

/// <summary>
/// Keyboard backlight effects: the keyboard firmware's own effects plus a few drawn by AeroCtl key by key.
/// </summary>
public sealed class KeyboardLighting
{
	public const string LeaveId = "leave";
	public const string OffId = "off";
	public const string SolidId = "solid";
	public const string GradientId = "gradient";
	public const string RainbowId = "rainbow";
	public const string TemperatureId = "temperature";

	/// <summary>
	/// Custom image slot AeroCtl uses (Custom1).
	/// </summary>
	private const int imageSlot = 1;

	public static IReadOnlyList<KeyboardEffectChoice> Choices { get; } =
	[
		new(LeaveId, "Leave as it is", false),
		new(OffId, "Off", false),

		new(SolidId, "Any colour", false, Colors: 1),
		new(GradientId, "Gradient (left to right)", false, Colors: 2),
		new(RainbowId, "Rainbow (still)", false),
		new(TemperatureId, "Temperature (blue = cool, red = hot)", false),

		new("hw:Static", "Static colour", true, RgbEffectType.Static, UsesPresetColor: true),
		new("hw:Breathing", "Breathing", true, RgbEffectType.Breathing, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Wave", "Wave", true, RgbEffectType.Wave, UsesSpeed: true, UsesDirection: true),
		new("hw:FadeOnKeyPress", "Fade on key press", true, RgbEffectType.FadeOnKeyPress, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Marquee", "Marquee", true, RgbEffectType.Marquee, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Ripple", "Ripple", true, RgbEffectType.Ripple, UsesPresetColor: true, UsesSpeed: true),
		new("hw:FlashOnKeyPress", "Flash on key press", true, RgbEffectType.FlashOnKeyPress, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Neon", "Neon", true, RgbEffectType.Neon, UsesSpeed: true),
		new("hw:RainbowMarquee", "Rainbow marquee", true, RgbEffectType.RainbowMarquee, UsesSpeed: true, UsesDirection: true),
		new("hw:Raindrop", "Raindrop", true, RgbEffectType.Raindrop, UsesPresetColor: true, UsesSpeed: true),
		new("hw:CircleMarquee", "Circle marquee", true, RgbEffectType.CircleMarquee, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Hedge", "Hedge", true, RgbEffectType.Hedge, UsesPresetColor: true, UsesSpeed: true),
		new("hw:Rotate", "Rotate", true, RgbEffectType.Rotate, UsesPresetColor: true, UsesSpeed: true),
	];

	public static KeyboardEffectChoice Find(string id)
	{
		foreach (KeyboardEffectChoice c in Choices)
		{
			if (c.Id == id)
				return c;
		}

		return Choices[0];
	}

	/// <summary>
	/// LED slots of the WASD and arrow keys (the LED slots follow the keyboard matrix: 6 rows per column).
	/// </summary>
	private static readonly int[] gameKeys = [21, 14, 20, 26, 91, 90, 84, 96];

	private readonly Func<IRgbController> getController;
	private readonly SemaphoreSlim gate = new(1, 1); // One conversation with the keyboard at a time.
	private string applied;

	/// <summary>
	/// The keyboard firmware's brightness for each backlight level (off, low, high), as Fn + Space sets them.
	/// </summary>
	private static readonly int[] levelBrightness = [0, 0x19, 0x32];

	public static int LevelToBrightness(int level) => levelBrightness[Math.Clamp(level, 0, 2)];

	public static int BrightnessToLevel(int brightness) => brightness <= 0 ? 0 : brightness < 0x26 ? 1 : 2;

	/// <summary>
	/// The backlight level last read from (or sent to) the keyboard: 0 = off, 1 = low, 2 = high; null if not known.
	/// </summary>
	public int? Level { get; private set; }

	public KeyboardLighting(Func<IRgbController> getController)
	{
		this.getController = getController;
	}

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Makes the next <see cref="ApplyAsync"/> send everything again (e.g. after sleep, when the keyboard may have
	/// reset itself).
	/// </summary>
	public void Invalidate() => this.applied = null;

	/// <summary>
	/// Applies the chosen effect if anything changed since last time. Cheap to call often.
	/// </summary>
	public async Task ApplyAsync(KeyboardLightingSettings s, double temperature, bool gameActive)
	{
		await this.gate.WaitAsync();
		try
		{
			await this.applyAsync(s, temperature, gameActive);
		}
		finally
		{
			this.gate.Release();
		}
	}

	/// <summary>
	/// Reads the backlight level from the keyboard (see <see cref="Level"/>).
	/// </summary>
	public async Task<int?> ReadLevelAsync()
	{
		await this.gate.WaitAsync();
		try
		{
			IRgbController rgb = this.getController();
			if (rgb == null)
				return null;
			this.Level = BrightnessToLevel((await rgb.GetEffectAsync()).Brightness);
			return this.Level;
		}
		catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
		{
			return null;
		}
		finally
		{
			this.gate.Release();
		}
	}

	private async Task applyAsync(KeyboardLightingSettings s, double temperature, bool gameActive)
	{
		KeyboardEffectChoice choice = Find(s.Effect);
		if (choice.Id == LeaveId && s.Brightness < 0)
		{
			this.applied = LeaveId;
			return;
		}

		IRgbController rgb;
		try
		{
			rgb = this.getController();
		}
		catch (Exception ex)
		{
			this.Error = ex.Message;
			return;
		}

		if (rgb == null)
		{
			this.Error = "No RGB keyboard controller found.";
			return;
		}

		bool highlight = choice.IsCustom && s.HighlightGameKeys && gameActive;
		int tempStep = choice.Id == TemperatureId ? (int)Math.Round(temperature / 2.0) : 0;
		string state = string.Join("|", choice.Id, s.PresetColor, s.Speed, s.Direction, s.Color1, s.Color2, highlight, s.GameKeysColor, tempStep, s.Brightness);
		if (state == this.applied)
			return;

		try
		{
			// The profile's backlight level, or (if it has none yet) the one the user set with Fn + Space.
			RgbEffect current = await rgb.GetEffectAsync();
			int brightness = s.Brightness >= 0 ? LevelToBrightness(s.Brightness) : current.Brightness;
			this.Level = BrightnessToLevel(brightness);

			if (choice.Id == LeaveId)
			{
				// Only the brightness: the effect stays as it is.
				if (current.Brightness != brightness)
				{
					await rgb.SetEffectAsync(new RgbEffect
					{
						Type = current.Type,
						Speed = current.Speed,
						Color = current.Color,
						Direction = current.Direction,
						Brightness = brightness,
					});
				}
			}
			else if (choice.Id == OffId)
			{
				// Every key black. (The firmware's static effect with its "black" colour left the keys lit.)
				byte[] image = new byte[512];
				for (int key = 0; key < 128; ++key)
					image[4 * key] = (byte)key;
				await rgb.SetImageAsync(imageSlot, image);
				await rgb.SetEffectAsync(new RgbEffect { Type = RgbEffectType.Custom1, Brightness = brightness });
			}
			else if (choice.HardwareType is RgbEffectType type)
			{
				await rgb.SetEffectAsync(new RgbEffect
				{
					Type = type,
					Color = s.PresetColor,
					Speed = Math.Clamp(s.Speed, 1, 10),
					Direction = Math.Clamp(s.Direction, 1, 4),
					Brightness = brightness,
				});
			}
			else
			{
				byte[] image = this.draw(choice.Id, s, temperature, highlight);
				await rgb.SetImageAsync(imageSlot, image);
				await rgb.SetEffectAsync(new RgbEffect { Type = RgbEffectType.Custom1, Brightness = brightness });
			}

			this.applied = state;
			this.Error = null;
		}
		catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
		{
			// The keyboard controller sometimes disappears for a moment (e.g. after sleep). Try again next time.
			this.applied = null;
			this.Error = ex.Message;
		}
	}

	#region Drawing

	private readonly record struct Rgb(double R, double G, double B)
	{
		public static Rgb Lerp(Rgb a, Rgb b, double t)
		{
			t = Math.Clamp(t, 0.0, 1.0);
			return new Rgb(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
		}
	}

	private byte[] draw(string id, KeyboardLightingSettings s, double temperature, bool highlight)
	{
		Rgb c1 = parse(s.Color1, new Rgb(0, 160, 255));
		Rgb c2 = parse(s.Color2, new Rgb(255, 40, 120));
		Rgb hl = parse(s.GameKeysColor, new Rgb(255, 80, 0));
		Rgb tempColor = temperatureColor(temperature);

		byte[] image = new byte[512];
		for (int key = 0; key < 128; ++key)
		{
			// Rough position: the LED slots go column by column, 6 keys per column, 21 columns.
			int col = key < 6 ? 0 : (key - 6) / 6;
			double x = col / 20.0;

			Rgb color = id switch
			{
				SolidId => c1,
				GradientId => Rgb.Lerp(c1, c2, x),
				RainbowId => hsv(x * 300.0),
				TemperatureId => tempColor,
				_ => c1,
			};

			if (highlight && Array.IndexOf(gameKeys, key) >= 0)
				color = hl;

			// The LEDs aren't colour balanced (green is much weaker than red and blue), so scale like the
			// calibration sample does to make white look white.
			image[4 * key + 0] = (byte)key;
			image[4 * key + 1] = toByte(color.R * 60.0 / 255.0);
			image[4 * key + 2] = toByte(color.G);
			image[4 * key + 3] = toByte(color.B * 90.0 / 255.0);
		}

		return image;
	}

	private static byte toByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

	private static Rgb temperatureColor(double t)
	{
		(double temp, Rgb color)[] stops =
		[
			(40, new Rgb(0, 90, 255)),
			(60, new Rgb(0, 220, 170)),
			(75, new Rgb(255, 200, 0)),
			(85, new Rgb(255, 100, 0)),
			(95, new Rgb(255, 0, 0)),
		];

		if (t <= stops[0].temp)
			return stops[0].color;

		for (int i = 0; i < stops.Length - 1; ++i)
		{
			if (t <= stops[i + 1].temp)
				return Rgb.Lerp(stops[i].color, stops[i + 1].color, (t - stops[i].temp) / (stops[i + 1].temp - stops[i].temp));
		}

		return stops[^1].color;
	}

	private static Rgb hsv(double hue)
	{
		hue %= 360.0;
		double x = 1 - Math.Abs(hue / 60.0 % 2 - 1);
		(double r, double g, double b) = (int)(hue / 60) switch
		{
			0 => (1.0, x, 0.0),
			1 => (x, 1.0, 0.0),
			2 => (0.0, 1.0, x),
			3 => (0.0, x, 1.0),
			4 => (x, 0.0, 1.0),
			_ => (1.0, 0.0, x),
		};
		return new Rgb(r * 255, g * 255, b * 255);
	}

	private static Rgb parse(string hex, Rgb fallback)
	{
		if (string.IsNullOrEmpty(hex))
			return fallback;

		hex = hex.TrimStart('#');
		if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v))
			return fallback;

		return new Rgb((v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
	}

	#endregion
}

/// <summary>
/// The keyboard lighting settings AeroCtl applies.
/// </summary>
/// <param name="Brightness">Backlight level: 0 = off, 1 = low, 2 = high, -1 = leave it as the keyboard has it.</param>
public sealed record KeyboardLightingSettings(
	string Effect,
	RgbEffectColor PresetColor,
	int Speed,
	int Direction,
	string Color1,
	string Color2,
	bool HighlightGameKeys,
	string GameKeysColor,
	int Brightness = -1);
