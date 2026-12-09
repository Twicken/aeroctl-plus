using System.ComponentModel;

namespace AeroCtl.UI;

/// <summary>
/// Fan profiles.
/// </summary>
public enum FanProfile
{
	/// <summary>
	/// Built-in quiet profile. The firmware also turns on the aggressive thermal target with it.
	/// </summary>
	[Description("Quiet")]
	Quiet,

	/// <summary>
	/// Built-in standard profile.
	/// </summary>
	[Description("Normal")]
	Normal,

	/// <summary>
	/// Built-in gaming profile.
	/// </summary>
	[Description("Gaming")]
	Gaming,

	/// <summary>
	/// Fixed fan speed.
	/// </summary>
	[Description("Fixed speed")]
	Fixed,

	/// <summary>
	/// Auto fan speed, has tunable parameter.
	/// </summary>
	[Description("Auto")]
	Auto,

	/// <summary>
	/// Built-in custom hardware based fan curve.
	/// </summary>
	[Description("Custom (hardware)")]
	Custom,

	/// <summary>
	/// Software-based fan curve (internally uses <see cref="Fixed"/> in regular intervals).
	/// </summary>
	[Description("Custom (software)")]
	Software,
}
