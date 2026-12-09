using System;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Keeps the GPU at or below a chosen temperature by nudging its clock cap down when it's too hot and back up when
/// there's room. The NVIDIA driver's own limit (87 °C on the Aero 15 XC) works by suddenly dropping the clock a lot,
/// which shows up as frame dips; small, early steps keep the frame rate steady instead.
/// </summary>
public sealed class GpuTemperatureGovernor
{
	private const int maxClock = 2100;
	private const int minClock = 900;
	private const int step = 15; // NVIDIA clocks move in 15 MHz steps.

	private int cap = maxClock;
	private DateTime lastAdjust = DateTime.MinValue;

	/// <summary>
	/// The cap in force (MHz), or 0 if none is needed.
	/// </summary>
	public int Cap => this.cap >= maxClock ? 0 : this.cap;

	/// <summary>
	/// Works out the cap for now. Call regularly (e.g. every second).
	/// </summary>
	/// <param name="targetTemperature">Target in °C, 0 = off.</param>
	/// <param name="gpuTemperature">Current GPU temperature (0 = asleep).</param>
	/// <param name="gpuUse">GPU use (%), if known.</param>
	/// <param name="gpuClock">Current GPU clock (MHz), if known.</param>
	/// <returns>Cap to apply in MHz, 0 = none.</returns>
	public int Update(int targetTemperature, double gpuTemperature, double? gpuUse, double? gpuClock)
	{
		if (targetTemperature <= 0 || gpuTemperature <= 0.0)
		{
			this.cap = maxClock;
			return 0;
		}

		DateTime now = DateTime.UtcNow;
		if (now - this.lastAdjust < TimeSpan.FromSeconds(2))
			return this.Cap;

		this.lastAdjust = now;

		// Only steer while the GPU is actually working (loading screens and menus say nothing about the heat).
		if (gpuUse is < 30.0)
			return this.Cap;

		double over = gpuTemperature - targetTemperature;

		if (over >= 1.0)
		{
			if (this.cap >= maxClock)
			{
				// First time it gets too hot: start just below the clock it's running at now.
				this.cap = roundDown((int)(gpuClock ?? 1650)) - 3 * step;
			}
			else
			{
				// Step down, faster the hotter it is.
				this.cap -= over >= 4.0 ? 7 * step : 3 * step;
			}
		}
		else if (over <= -3.0 && this.cap < maxClock)
		{
			// Comfortably below the target: give some speed back.
			this.cap += 2 * step;
		}

		this.cap = Math.Clamp(this.cap, minClock, maxClock);
		return this.Cap;
	}

	public void Reset() => this.cap = maxClock;

	private static int roundDown(int mhz) => mhz / step * step;
}
