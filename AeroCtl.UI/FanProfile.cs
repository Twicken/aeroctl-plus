using System.ComponentModel;

namespace AeroCtl.UI;

/// <summary>
/// Fan profiles. The numbers are stored in the settings, so they must not change.
/// </summary>
public enum FanProfile
{
	/// <summary>
	/// Built-in quiet profile. The firmware also turns on the aggressive thermal target with it.
	/// </summary>
	[Description("Quiet")]
	Quiet = 0,

	/// <summary>
	/// Built-in standard profile.
	/// </summary>
	[Description("Normal")]
	Normal = 1,

	/// <summary>
	/// Built-in gaming profile.
	/// </summary>
	[Description("Gaming")]
	Gaming = 2,

	/// <summary>
	/// Fixed fan speed.
	/// </summary>
	[Description("Fixed speed")]
	Fixed = 3,

	/// <summary>
	/// Auto fan speed, has tunable parameter.
	/// </summary>
	[Description("Auto")]
	Auto = 4,

	/// <summary>
	/// Built-in custom hardware based fan curve.
	/// </summary>
	[Description("Firmware curve")]
	Custom = 5,

	/// <summary>
	/// Before 1.8: the software fan, with one curve for gaming and another for the rest of the time. Settings that
	/// still have it are moved to the profiles below when they're loaded; it isn't offered any more.
	/// </summary>
	[Description("Custom (software)")]
	Software = 6,

	/// <summary>
	/// Software fan with AeroCtl's quiet curve: fans off until about 55 °C, then a slow, gentle ramp.
	/// </summary>
	[Description("Silent")]
	Silent = 7,

	/// <summary>
	/// Software fan with AeroCtl's curve tuned against throttling.
	/// </summary>
	[Description("Anti-throttle")]
	AntiThrottle = 8,

	/// <summary>
	/// Software fan with the user's first curve.
	/// </summary>
	[Description("Custom curve 1")]
	Curve1 = 9,

	/// <summary>
	/// Software fan with the user's second curve.
	/// </summary>
	[Description("Custom curve 2")]
	Curve2 = 10,
}

public static class FanProfiles
{
	/// <summary>
	/// Whether the profile is AeroCtl's software fan (runs only while AeroCtl does).
	/// </summary>
	public static bool IsSoftware(FanProfile profile) =>
		profile is FanProfile.Software or FanProfile.Silent or FanProfile.AntiThrottle or FanProfile.Curve1 or FanProfile.Curve2;

	/// <summary>
	/// The profile's name as the window shows it.
	/// </summary>
	public static string Name(FanProfile profile) =>
		typeof(FanProfile).GetField(profile.ToString())?.GetCustomAttributes(typeof(DescriptionAttribute), false) is [DescriptionAttribute d, ..]
			? d.Description
			: profile.ToString();

	/// <summary>
	/// What a stored fan profile from before 1.8 becomes. The old software fan profile used one curve while gaming
	/// and another the rest of the time, so it becomes Anti-throttle or Silent when that curve is still the
	/// preset, otherwise the custom curve that holds it (1 = the old gaming curve, 2 = the old one for the rest of
	/// the time). Unknown numbers become Normal. Everything else stays as it is.
	/// </summary>
	public static int Migrate(int stored, bool gamingSlot, bool desktopCurveIsSilent, bool gamingCurveIsAntiThrottle)
	{
		if (stored == (int)FanProfile.Software)
		{
			if (gamingSlot)
				return (int)(gamingCurveIsAntiThrottle ? FanProfile.AntiThrottle : FanProfile.Curve1);

			return (int)(desktopCurveIsSilent ? FanProfile.Silent : FanProfile.Curve2);
		}

		return System.Enum.IsDefined(typeof(FanProfile), stored) ? stored : (int)FanProfile.Normal;
	}
}
