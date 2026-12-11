using System;

namespace AeroCtl.UI.Limits;

/// <summary>
/// What the balancer can see each second.
/// </summary>
public readonly record struct BalancerInputs(
	double CpuTemperature,
	double GpuTemperature,
	double? CpuUse,
	double? CpuBusiestCore,
	double? CpuClock,
	double? GpuUse,
	double? GpuClock);

/// <summary>
/// Shares the laptop's cooling between CPU and GPU while gaming.
///
/// On the Aero 15 XC the CPU and GPU share heat pipes and a power budget (NVIDIA Dynamic Boost gives the GPU
/// whatever power the CPU doesn't use). In GPU-heavy games the CPU usually has speed to spare, so the balancer:
/// <list type="number">
/// <item>runs the CPU only as fast as needed to keep the GPU busy (lower CPU speed = less heat in the shared heat
/// pipes and more power for the GPU), and speeds it straight back up when the GPU starts waiting for it;</item>
/// <item>keeps the GPU at its target temperature by nudging its clock in small steps, instead of letting it hit
/// NVIDIA's 87 °C limit where the clock drops suddenly (the frame dips);</item>
/// <item>with the priority slider decides which side gives up heat first when things get too hot;</item>
/// <item>when the GPU has spare capacity (the CPU or a frame cap sets the frame rate), leaves the GPU's clock alone
/// (slowing it saves no power there) and trims the CPU instead, since the GPU's heat then mostly comes from the
/// CPU through the shared heat pipes.</item>
/// </list>
/// </summary>
public sealed class ThermalBalancer
{
	public const int CpuFloor = 2200;
	private const int cpuCeiling = 5000;
	public const int GpuFloor = 600;

	/// <summary>
	/// While the GPU has spare capacity, its clock isn't cut below this. Below about 1200 MHz the GPU is already at
	/// its lowest voltage and does the same work per second whatever its clock, so a lower clock saves no power (in
	/// Rocket League it drew about 62 W at both 1200 and 600 MHz); it only turns the GPU into the bottleneck.
	/// </summary>
	public const int GpuFloorSpare = 1200;

	/// <summary>
	/// While the GPU has spare capacity, its temperature is held no higher than this by trimming the CPU: NVIDIA
	/// starts slowing the GPU hard (to ~450 MHz, the big frame drops) at 85–87 °C.
	/// </summary>
	private const int shareTargetMax = 83;

	/// <summary>
	/// The GPU's top speed, for working out how much of its capacity a game really uses.
	/// </summary>
	private const double gpuTopClock = 1740.0;

	private DateTime cpuLimitedSince = DateTime.MaxValue;
	private DateTime gpuLimitedSince = DateTime.MaxValue;
	private DateTime nextShareChange = DateTime.MinValue;
	private DateTime spareBlockedUntil = DateTime.MinValue;
	private DateTime lastUpdate = DateTime.MinValue;
	private double gpuUseAvg = double.NaN;

	// GPU temperature at the last few CPU ticks (3 s apart), newest last, to see whether it's rising or falling.
	private readonly double[] gpuTempHistory = new double[6];
	private int gpuTempSamples;

	/// <summary>
	/// Whether the GPU has spare capacity, so the frame rate is set by the CPU or a frame cap (e.g. Rocket League at
	/// 174 fps). The GPU's power then barely depends on its clock; its heat mostly comes from the CPU through the
	/// shared heat pipes, so the CPU is what gets trimmed to keep it cool.
	/// </summary>
	public bool CpuLimited { get; private set; }

	/// <summary>
	/// When the GPU was last found to have spare capacity (see <see cref="CpuLimited"/>).
	/// </summary>
	public DateTime SpareSince { get; private set; } = DateTime.MaxValue;

	/// <summary>
	/// The CPU speed the current game needs (learned from its frame rate, see <see cref="CpuFloorLearner"/>; 0 = none).
	/// While the GPU has spare capacity the CPU isn't trimmed below it: the GPU's clock is eased first, and only when
	/// the GPU gets near NVIDIA's own limit (where it would slow down hard) does the CPU go lower.
	/// </summary>
	public int LearnedFloor { get; set; }

	private int spareFloor => Math.Max(CpuFloor, this.LearnedFloor);

	/// <summary>
	/// The GPU has spare capacity but the CPU is already at its lowest: only the thermal target can do more.
	/// </summary>
	public bool CpuShareAtFloor => this.CpuLimited && this.cpuCap <= CpuFloor;
	private const int gpuCeiling = 2100;
	private const int gpuStep = 15; // NVIDIA clocks move in 15 MHz steps.

	private int cpuCap = cpuCeiling;
	private int gpuCap = gpuCeiling;
	private DateTime lastCpu = DateTime.MinValue;
	private DateTime lastGpu = DateTime.MinValue;
	private DateTime cpuHoldUntil = DateTime.MinValue;

	/// <summary>
	/// CPU cap in MHz, or 0 for none.
	/// </summary>
	public int CpuCap => this.cpuCap >= cpuCeiling ? 0 : this.cpuCap;

	/// <summary>
	/// GPU cap in MHz, or 0 for none.
	/// </summary>
	public int GpuCap => this.gpuCap >= gpuCeiling ? 0 : this.gpuCap;

	/// <summary>
	/// Short explanation of what the balancer is doing.
	/// </summary>
	public string Reason { get; private set; } = "";

	public void Reset()
	{
		this.cpuCap = cpuCeiling;
		this.gpuCap = gpuCeiling;
		this.cpuHoldUntil = DateTime.MinValue;
		this.cpuLimitedSince = DateTime.MaxValue;
		this.gpuLimitedSince = DateTime.MaxValue;
		this.nextShareChange = DateTime.MinValue;
		this.spareBlockedUntil = DateTime.MinValue;
		this.lastUpdate = DateTime.MinValue;
		this.gpuUseAvg = double.NaN;
		this.gpuTempSamples = 0;
		this.CpuLimited = false;
		this.SpareSince = DateTime.MaxValue;
		this.Reason = "";
	}

	/// <summary>
	/// Works out the caps for now. Call about once a second while gaming.
	/// </summary>
	/// <param name="i">Current readings.</param>
	/// <param name="gpuPriority">0 = favour the CPU, 1 = favour the GPU, in five steps (0, 0.25, 0.5, 0.75, 1): CPU first,
	/// mostly CPU, even, mostly GPU, GPU first.</param>
	/// <param name="gpuTarget">GPU temperature to stay at or below (°C).</param>
	/// <param name="cpuTarget">CPU temperature to stay at or below (°C).</param>
	/// <param name="thermalTargetOn">Whether the aggressive thermal target is on.</param>
	public void Update(BalancerInputs i, double gpuPriority, int gpuTarget, int cpuTarget, bool thermalTargetOn = false)
	{
		DateTime now = DateTime.UtcNow;

		double gpuUse = i.GpuUse ?? 0.0;
		double gpuOver = i.GpuTemperature - gpuTarget;
		double cpuOver = i.CpuTemperature - cpuTarget;

		// Loading screens, menus, alt-tab: nothing to learn from, keep things as they are.
		bool idle = gpuUse < 30.0 && (i.CpuUse ?? 0.0) < 20.0;

		// The GPU is waiting for the CPU (e.g. a big fight in an ARPG): the CPU is the bottleneck.
		bool cpuBound = gpuUse < 80.0 && (i.CpuBusiestCore is >= 80.0 || i.CpuUse is >= 70.0);
		bool gpuBusy = gpuUse >= 88.0;

		// The slider's five steps.
		int step = Math.Clamp((int)Math.Round(gpuPriority * 4.0), 0, 4);
		bool cpuFirst = step == 0;          // The CPU is never slowed for the GPU, not even with spare GPU capacity.
		bool favourGpu = step >= 2;         // The CPU gives way when the GPU nears its limit ...
		bool cpuGivesFirst = step >= 3;     // ... before the GPU's own clock is lowered.
		int cpuGiveStep = step >= 4 ? 300 : 100;

		// With the thermal target on, the firmware keeps the GPU cool by slowing it down, so its temperature no longer
		// shows how much it's being held back. A busy GPU then counts as being at its limit: the CPU keeps giving up
		// heat and power (Dynamic Boost hands it to the GPU), which is what worked best by hand.
		bool gpuHeld = thermalTargetOn && gpuBusy;

		// GPU use averaged over a few seconds, so single readings (or NVIDIA's brief slowdowns) don't flip the mode.
		double dt = this.lastUpdate == DateTime.MinValue ? 1.0 : Math.Clamp((now - this.lastUpdate).TotalSeconds, 0.1, 10.0);
		this.lastUpdate = now;
		this.gpuUseAvg = double.IsNaN(this.gpuUseAvg) ? gpuUse : this.gpuUseAvg + (1.0 - Math.Exp(-dt / 5.0)) * (gpuUse - this.gpuUseAvg);

		// GPU with spare capacity (e.g. Rocket League at high frame rates, set by the CPU or a frame cap): on average
		// it's clearly not saturated and uses well under half of what it could do at full speed. Measured relative to
		// full speed, because a GPU slowed down (by us or by NVIDIA's heat limit) looks busy without doing more work.
		double gpuClock = i.GpuClock ?? 0.0;
		double gpuWork = this.gpuUseAvg * Math.Min(gpuClock, gpuTopClock) / gpuTopClock;
		if (cpuFirst)
		{
			// Nothing to share: the CPU keeps its speed, the GPU looks after its own heat.
			this.cpuLimitedSince = DateTime.MaxValue;
			if (this.CpuLimited)
			{
				this.CpuLimited = false;
				this.SpareSince = DateTime.MaxValue;
			}
		}
		else if (gpuClock > 0.0 && gpuUse >= 20.0 && this.gpuUseAvg < 85.0 && gpuWork < 50.0 && now >= this.spareBlockedUntil)
		{
			if (this.cpuLimitedSince == DateTime.MaxValue)
				this.cpuLimitedSince = now;
			if (!this.CpuLimited && now - this.cpuLimitedSince >= TimeSpan.FromSeconds(10))
			{
				this.CpuLimited = true;
				this.SpareSince = now;
			}
		}
		else
		{
			this.cpuLimitedSince = DateTime.MaxValue;
		}

		// Ends as soon as the GPU is saturated for a few seconds (e.g. Path of Exile 2 going from town into a fight):
		// then it's the bottleneck and its clock is what has to be eased. Not back for 30 s, so the two ways of
		// cooling don't take turns.
		if (gpuClock > 0.0 && this.gpuUseAvg >= 88.0)
		{
			if (this.gpuLimitedSince == DateTime.MaxValue)
				this.gpuLimitedSince = now;
			if (this.CpuLimited && now - this.gpuLimitedSince >= TimeSpan.FromSeconds(5))
			{
				this.CpuLimited = false;
				this.SpareSince = DateTime.MaxValue;
				this.spareBlockedUntil = now + TimeSpan.FromSeconds(30);
			}
		}
		else
		{
			this.gpuLimitedSince = DateTime.MaxValue;
		}

		int gpuFloor = this.CpuLimited ? GpuFloorSpare : GpuFloor;

		// --- CPU, every 3 s (changing the power plan more often isn't useful) ---
		if (!idle && now - this.lastCpu >= TimeSpan.FromSeconds(3))
		{
			this.lastCpu = now;
			double trend = this.recordGpuTemperature(i.GpuTemperature);

			if (this.CpuLimited)
			{
				this.shareCooling(i, now, gpuTarget, cpuOver, trend);
			}
			else if (cpuOver >= 1.0)
			{
				this.cutCpu(i, 200);
				this.Reason = $"CPU at {i.CpuTemperature:F0} °C, slowing it";
			}
			else if (cpuBound && this.cpuCap < cpuCeiling)
			{
				this.cpuCap += 300;
				this.Reason = "GPU waiting for the CPU, speeding the CPU up";

				// Don't take that speed away again straight after (e.g. mid-fight), or the frame rate would see-saw.
				this.cpuHoldUntil = now + TimeSpan.FromSeconds(15);
			}
			else if (gpuBusy && (gpuOver >= -1.0 || gpuHeld) && favourGpu && now >= this.cpuHoldUntil)
			{
				// The GPU is the bottleneck and near its limit: take heat out of the shared cooling via the CPU first.
				// The stronger the GPU priority, the faster.
				this.cutCpu(i, cpuGiveStep);
				this.Reason = this.cpuCap <= CpuFloor
					? "CPU at its lowest; GPU heat handled by its own clock"
					: gpuOver < -1.0
						? "GPU held back by the thermal target, giving it the CPU's share of the cooling"
						: "GPU near its limit, giving it the CPU's share of the cooling";
			}
			else if (cpuOver <= -4.0 && (cpuFirst || gpuOver <= -4.0) && !gpuHeld && this.cpuCap < cpuCeiling)
			{
				this.cpuCap += 100;
				this.Reason = "Cool enough, giving the CPU some speed back";
			}

			this.cpuCap = Math.Clamp(this.cpuCap, CpuFloor, cpuCeiling);
		}

		// --- GPU, every 2 s ---
		if (gpuUse >= 30.0 && now - this.lastGpu >= TimeSpan.FromSeconds(2))
		{
			this.lastGpu = now;

			// With GPU priority, let the CPU give up its heat first, unless the GPU is well over its target. ("Even":
			// both at once.)
			bool cpuCanStillGive = cpuGivesFirst && this.cpuCap > (this.CpuLimited ? this.spareFloor : CpuFloor) && !cpuBound && now >= this.cpuHoldUntil;
			bool cutGpu = gpuOver >= 1.0 && (!cpuCanStillGive || gpuOver >= 3.0);

			// With CPU priority, a hot CPU also gets help from a cooler GPU (shared heat pipes).
			if (!favourGpu && cpuOver >= 1.0)
				cutGpu = true;

			if (cutGpu && !(this.CpuLimited && this.gpuCap <= gpuFloor))
			{
				if (this.gpuCap >= gpuCeiling)
					this.gpuCap = roundGpu(i.GpuClock ?? 1500) - 3 * gpuStep;
				else
					this.gpuCap -= gpuOver >= 4.0 ? 7 * gpuStep : 3 * gpuStep;

				// With spare capacity, never below the clock where slowing it stops saving power.
				if (this.CpuLimited)
					this.gpuCap = Math.Max(this.gpuCap, gpuFloor);

				if (gpuOver >= 1.0)
					this.Reason = $"GPU at {i.GpuTemperature:F0} °C, easing its clock";
			}
			else if (this.CpuLimited && this.gpuCap < gpuFloor && i.GpuTemperature <= Math.Min(gpuTarget, shareTargetMax) - 1.0)
			{
				// Spare capacity after the clock was eased for heat: back up to that clock bit by bit (not in one go,
				// in case the GPU gets busy again straight away).
				this.gpuCap += 3 * gpuStep;
			}
			else if (gpuOver <= -3.0 && (favourGpu || cpuOver <= -3.0) && this.gpuCap < gpuCeiling)
			{
				this.gpuCap += 2 * gpuStep;
			}
			else if (gpuOver <= -2.0 && favourGpu && !this.CpuLimited && this.gpuCap < gpuCeiling)
			{
				// A little under the target: creep back up, so any heat freed up (e.g. by slowing the GPU's memory)
				// turns into clock speed.
				this.gpuCap += gpuStep;
			}

			this.gpuCap = Math.Clamp(this.gpuCap, GpuFloor, gpuCeiling);
		}

		if (this.Reason.Length == 0)
			this.Reason = "Watching temperatures";
	}

	/// <summary>
	/// While the GPU has spare capacity: its clock no longer matters for its heat, the CPU's does (shared heat pipes).
	/// Trims the CPU just enough to hold the GPU below NVIDIA's limit, in steps paced for the heat pipes (a change
	/// takes 20–30 s to show), and gives speed back as the GPU cools.
	/// </summary>
	private void shareCooling(BalancerInputs i, DateTime now, int gpuTarget, double cpuOver, double trend)
	{
		double hold = Math.Min(gpuTarget, shareTargetMax);
		double gpu = i.GpuTemperature;

		if (cpuOver >= 1.0 && this.cpuCap > CpuFloor)
		{
			this.cutCpu(i, 200);
			this.nextShareChange = now + TimeSpan.FromSeconds(6);
			this.Reason = $"CPU at {i.CpuTemperature:F0} °C, slowing it";
			return;
		}

		// The speed the game needs (learned): kept unless the GPU gets near NVIDIA's limit, where it would slow down
		// hard (much worse than a slower CPU).
		int floor = gpu < hold + 2.0 ? this.spareFloor : CpuFloor;

		// Back up to it after a dip below (or once it's been learned), when the GPU has cooled down a little.
		if (this.LearnedFloor > CpuFloor && this.cpuCap < this.LearnedFloor && gpu <= hold - 1.0 && cpuOver < 0.0)
		{
			this.cpuCap = this.LearnedFloor;
			this.nextShareChange = now + TimeSpan.FromSeconds(6);
			this.Reason = $"GPU has spare capacity; GPU at {gpu:F0} °C, CPU back up to {this.LearnedFloor / 1000.0:0.0#} GHz (the speed this game needs)";
			return;
		}

		if (gpu >= hold + 1.0)
		{
			if (this.cpuCap <= floor)
			{
				this.Reason = floor > CpuFloor
					? $"GPU has spare capacity; GPU at {gpu:F0} °C, CPU kept at {floor / 1000.0:0.0#} GHz (the speed this game needs)"
					: $"GPU has spare capacity; GPU at {gpu:F0} °C with the CPU at its lowest";
				return;
			}

			// Already cooling fast from the last cut: wait for it to show rather than overshoot.
			if (now < this.nextShareChange || (trend <= -2.0 && gpu < hold + 3.0))
				return;

			int amount = gpu >= hold + 4.0 ? 300 : gpu >= hold + 2.0 ? 200 : 100;
			this.cutCpu(i, amount);
			if (this.cpuCap < floor)
				this.cpuCap = floor;
			this.nextShareChange = now + TimeSpan.FromSeconds(gpu >= hold + 4.0 ? 3 : 6);
			this.Reason = $"GPU has spare capacity; GPU at {gpu:F0} °C, trimming the CPU to cool the shared heat pipes";
		}
		else if (gpu <= hold - 2.0 && cpuOver <= -2.0 && trend < 1.0 && this.cpuCap < cpuCeiling)
		{
			if (now < this.nextShareChange)
				return;

			this.cpuCap += gpu <= hold - 5.0 ? 200 : 100;
			this.nextShareChange = now + TimeSpan.FromSeconds(gpu <= hold - 5.0 ? 6 : 9);
			this.Reason = $"GPU has spare capacity; GPU at {gpu:F0} °C, giving the CPU speed back";
		}
		else
		{
			this.Reason = this.cpuCap < cpuCeiling
				? $"GPU has spare capacity; GPU at {gpu:F0} °C, holding the CPU at {this.cpuCap / 1000.0:0.0} GHz"
				: $"GPU has spare capacity; GPU at {gpu:F0} °C";
		}
	}

	/// <summary>
	/// Records the GPU temperature and returns how much it changed over the last ~15 s (0 until known).
	/// </summary>
	private double recordGpuTemperature(double temp)
	{
		int n = this.gpuTempHistory.Length;
		if (this.gpuTempSamples < n)
		{
			this.gpuTempHistory[this.gpuTempSamples++] = temp;
		}
		else
		{
			Array.Copy(this.gpuTempHistory, 1, this.gpuTempHistory, 0, n - 1);
			this.gpuTempHistory[n - 1] = temp;
		}

		return this.gpuTempSamples < n ? 0.0 : temp - this.gpuTempHistory[0];
	}

	private void cutCpu(BalancerInputs i, int amount)
	{
		if (this.cpuCap >= cpuCeiling)
		{
			// First cut: start just below the speed it's running at now (a cap above that does nothing). The reading
			// is an average over all cores and jumps around, so don't start below 4 GHz.
			int now = Math.Max((int)(i.CpuClock ?? 4000), 4000);
			this.cpuCap = now / 100 * 100 - amount;
		}
		else
		{
			this.cpuCap -= amount;
		}
	}

	private static int roundGpu(double mhz) => (int)mhz / gpuStep * gpuStep;
}
