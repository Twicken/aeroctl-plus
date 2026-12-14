using System;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Optional add-on to auto balance, for games where heat holds the GPU back and the GPU is the bottleneck (e.g. Path
/// of Exile 2): slows the CPU further than auto balance does, as long as no CPU core is anywhere near busy. The CPU's
/// heat then goes to the GPU (they share heat pipes), which auto balance turns into GPU clock. Where the GPU has
/// spare capacity or isn't held back by heat (e.g. Rocket League) it does nothing.
/// <para>
/// It only ever adds a lower CPU limit on top of auto balance's own (the lower of the two applies). To keep frame dips
/// rare it only lowers the CPU once the game has settled, then holds wherever it got to; if a CPU core gets busy it
/// gives speed back straight away and waits 10 minutes before trying lower again.
/// </para>
/// </summary>
public sealed class FrameRateCpuSaver
{
	private const int floorMhz = 1600;
	private const int ceilingMhz = 5000;
	private const int stepMhz = 100;
	private const int backOffMhz = 300;
	private static readonly TimeSpan settle = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan retryAfter = TimeSpan.FromMinutes(10);

	private int cap = ceilingMhz;
	private int learnedFloor;
	private DateTime startedAt = DateTime.MinValue;
	private DateTime heatSince = DateTime.MaxValue;
	private DateTime nextStep = DateTime.MinValue;
	private DateTime relaxAt = DateTime.MinValue;
	private int busySeconds;

	/// <summary>
	/// CPU limit in MHz, or 0 for none.
	/// </summary>
	public int Cap => this.cap >= ceilingMhz ? 0 : this.cap;

	/// <summary>
	/// Where the time comes from (replaceable for replaying a performance log).
	/// </summary>
	public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

	/// <summary>
	/// Short explanation of what it's doing.
	/// </summary>
	public string Reason { get; private set; } = "";

	public void Reset()
	{
		this.cap = ceilingMhz;
		this.learnedFloor = 0;
		this.startedAt = DateTime.MinValue;
		this.heatSince = DateTime.MaxValue;
		this.nextStep = DateTime.MinValue;
		this.relaxAt = DateTime.MinValue;
		this.busySeconds = 0;
		this.Reason = "";
	}

	/// <summary>
	/// Drops the limit (what was learned, and the wait before trying lower again, are kept): the game has turned
	/// CPU-heavy with spare GPU capacity, so the CPU's speed matters more than its heat for now.
	/// </summary>
	public void Release()
	{
		this.cap = ceilingMhz;
		this.heatSince = DateTime.MaxValue;
		this.busySeconds = 0;
		this.Reason = "";
	}

	/// <summary>
	/// Call about once a second while gaming.
	/// </summary>
	/// <param name="gpuUse">GPU use (%).</param>
	/// <param name="busiestCore">Use of the busiest CPU core (%).</param>
	/// <param name="cpuUse">Overall CPU use (%).</param>
	/// <param name="cpuClock">CPU speed now (MHz).</param>
	/// <param name="autoBalanceCap">Auto balance's own CPU limit (MHz, 0 = none).</param>
	/// <param name="gpuHeldByHeat">Whether auto balance is holding the GPU's clock down for heat (or the thermal target
	/// is on) in a game where the GPU is the bottleneck.</param>
	public void Update(double? gpuUse, double? busiestCore, double? cpuUse, double? cpuClock, int autoBalanceCap, bool gpuHeldByHeat)
	{
		DateTime now = this.Clock();
		if (this.startedAt == DateTime.MinValue)
			this.startedAt = now;

		double gpu = gpuUse ?? 0.0;
		double busiest = busiestCore ?? 0.0;

		// Loading screens, menus, alt-tab: nothing to learn from.
		if (gpu < 30.0 && (cpuUse ?? 0.0) < 20.0)
		{
			this.busySeconds = 0;
			return;
		}

		// A CPU core near its limit means the CPU is (about to be) holding the game back: speed back straight away,
		// but only if it's the saver's limit that's in force (auto balance may be holding the CPU lower for heat).
		bool inForce = this.cap < ceilingMhz && (autoBalanceCap <= 0 || this.cap < autoBalanceCap);
		this.busySeconds = inForce && busiest >= 85.0 ? this.busySeconds + 1 : 0;
		if (this.busySeconds >= 2)
		{
			this.learnedFloor = Math.Max(this.learnedFloor, this.cap + 200);
			this.cap = Math.Min(ceilingMhz, this.cap + backOffMhz);
			this.nextStep = now + retryAfter;
			this.relaxAt = now + retryAfter;
			this.busySeconds = 0;
			this.Reason = $"a CPU core got busy ({busiest:F0}%), CPU back up to {this.describeCap()}; trying lower again in 10 minutes";
			return;
		}

		// Only while heat holds the GPU back and it's the bottleneck, and only once that has lasted a while.
		bool gpuHeat = gpuHeldByHeat && gpu >= 90.0;
		if (!gpuHeat)
			this.heatSince = DateTime.MaxValue;
		else if (this.heatSince == DateTime.MaxValue)
			this.heatSince = now;

		bool settled = this.heatSince != DateTime.MaxValue && now - this.heatSince >= settle && now - this.startedAt >= settle;
		if (!settled || now < this.nextStep || busiest >= 70.0)
		{
			this.Reason = this.cap < ceilingMhz
				? $"holding the CPU at {this.describeCap()}"
				: gpuHeat ? "waiting for the game to settle" : "GPU not held back by heat: CPU left to auto balance";
			return;
		}

		// Every 10 minutes after backing off, allow one step lower than the lowest limit that held (scenes change).
		if (this.learnedFloor > 0 && now >= this.relaxAt)
		{
			this.learnedFloor -= stepMhz;
			this.relaxAt = now + retryAfter;
		}

		// One step below the speed the CPU is actually allowed: the first time, the speed it's running at (the reading
		// is an all-core average that jumps around, so only then); after that, its own limit or auto balance's,
		// whichever is lower.
		int current = this.cap >= ceilingMhz ? (int)Math.Round((cpuClock ?? 4000.0) / stepMhz) * stepMhz : this.cap;
		if (autoBalanceCap > 0)
			current = Math.Min(current, autoBalanceCap);
		int next = current - stepMhz;

		if (next < Math.Max(floorMhz, this.learnedFloor))
		{
			this.Reason = $"holding the CPU at {this.describeCap()} (as low as it goes)";
			return;
		}

		this.cap = next;
		this.nextStep = now + TimeSpan.FromSeconds(6);
		this.Reason = $"GPU held back by heat and the CPU has room ({busiest:F0}% on its busiest core): CPU down to {this.describeCap()}";
	}

	private string describeCap() => this.cap >= ceilingMhz ? "full speed" : $"{this.cap / 1000.0:0.0} GHz";
}
