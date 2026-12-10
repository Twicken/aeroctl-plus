using System;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Keeps the CPU at or below a chosen temperature while gaming without auto balance (auto balance does this itself):
/// lowers its speed cap a little at a time when it's too hot, and gives speed back when there's room.
/// </summary>
public sealed class CpuTemperatureGovernor
{
	private const int maxClock = 5000;
	private const int minClock = 2200; // The base speed: lower than that costs games far more than it saves.
	private const int step = 100;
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
	/// <param name="cpuTemperature">Current CPU temperature.</param>
	/// <param name="cpuUse">CPU use (%), if known.</param>
	/// <param name="cpuClock">Current CPU clock (MHz), if known.</param>
	/// <returns>Cap to apply in MHz, 0 = none.</returns>
	public int Update(int targetTemperature, double cpuTemperature, double? cpuUse, double? cpuClock)
	{
		if (targetTemperature <= 0 || cpuTemperature <= 0.0)
		{
			this.cap = maxClock;
			return 0;
		}

		DateTime now = DateTime.UtcNow;
		if (now - this.lastAdjust < TimeSpan.FromSeconds(3))
			return this.Cap;
		this.lastAdjust = now;

		double over = cpuTemperature - targetTemperature;
		if (over >= 1.0)
		{
			if (this.cap >= maxClock)
				this.cap = (int)(cpuClock ?? 4000) / step * step - 2 * step; // Start just below where it runs now.
			else
				this.cap -= over >= 4.0 ? 4 * step : 2 * step;
		}
		else if (over <= -4.0 && this.cap < maxClock)
		{
			this.cap += step;
		}

		this.cap = Math.Clamp(this.cap, minClock, maxClock);
		return this.Cap;
	}

	public void Reset() => this.cap = maxClock;
}
