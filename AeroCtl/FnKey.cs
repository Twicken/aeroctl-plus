namespace AeroCtl;

/// <summary>
/// The proprietary/non-standard Fn keys.
/// </summary>
public enum FnKey
{
	ToggleFan,
	ToggleWifi,
	ToggleTouchpad,
	ToggleScreen,
	DecreaseBrightness,
	IncreaseBrightness,

	/// <summary>
	/// Keyboard backlight (Fn + Space). <see cref="FnKeyEventArgs.Value"/> is the new level: 0 = off, 1 = low, 2 = high.
	/// </summary>
	KeyboardBacklight,

	/// <summary>
	/// Webcam on/off key (not on every model).
	/// </summary>
	ToggleCamera,

	/// <summary>
	/// A key report AeroCtl doesn't know (<see cref="FnKeyEventArgs.Value"/> is the raw report), for diagnostics.
	/// </summary>
	Unknown,
}