using System;

namespace AeroCtl.UI.Limits;

/// <summary>
/// What the balancer can see each second (<see cref="Fps"/>: the game's frame rate, up to a second late;
/// <see cref="GameThread"/>: the game's busiest thread over the last second (%), when it can be trusted).
/// </summary>
public readonly record struct BalancerInputs(
	double CpuTemperature,
	double GpuTemperature,
	double? CpuUse,
	double? CpuBusiestCore,
	double? CpuClock,
	double? GpuUse,
	double? GpuClock,
	double? Fps = null,
	double? GameThread = null);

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
/// The profile's max CPU and GPU speeds while gaming are its top speeds: auto balance works below them and never above
/// (a lower top means less heat and steadier clocks). And when a game turns CPU-heavy (e.g. Path of Exile 2 going from a
/// fight into town, or a loading screen), the CPU goes straight to its top speed instead of a step at a time, then
/// looks for the lowest speed that keeps the GPU fully busy, back down to where it was once the GPU is the bottleneck
/// at that speed. The controller's quick checks between updates (GPU suddenly idle, or the game's busiest thread maxed
/// out) can start that sooner, see <see cref="BoostNow"/>.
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

	private int spareFloor => Math.Min(this.cpuTop, Math.Max(CpuFloor, this.LearnedFloor));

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

	// The profile's top speeds for auto balance (the ceilings when none are set).
	private int cpuTop = cpuCeiling;
	private int gpuTop = gpuCeiling;

	// The CPU's quick way back up when the game turns CPU-heavy (see updateCpuBoost).
	private DateTime cpuBoundSince = DateTime.MaxValue;
	private DateTime cpuBoundSeen = DateTime.MinValue;

	private int boostRestore;
	private bool cpuBoost;
	private DateTime loadingSeen = DateTime.MinValue;

	// In a CPU-heavy moment: the search for the lowest CPU speed that keeps the GPU fully busy (see searchCpu).
	private readonly System.Collections.Generic.Queue<(DateTime Time, double Fps, double Gpu, double? Thread)> moment = new();
	private DateTime nextSearch = DateTime.MinValue;
	private DateTime noSearchDownUntil = DateTime.MinValue;
	private int searchUps;

	/// <summary>
	/// CPU cap in MHz, or 0 for none.
	/// </summary>
	public int CpuCap => this.cpuCap >= cpuCeiling ? 0 : this.cpuCap;

	/// <summary>
	/// GPU cap in MHz, or 0 for none.
	/// </summary>
	public int GpuCap => this.gpuCap >= gpuCeiling ? 0 : this.gpuCap;

	/// <summary>
	/// Whether the GPU's clock is eased below its top speed (the profile's max while gaming, or none).
	/// </summary>
	public bool GpuEased => this.gpuCap < this.gpuTop;

	/// <summary>
	/// Whether NVIDIA's own heat limit has been slowing the GPU in the last 10 s (with the GPU hot: the driver also
	/// reports it at a game's start with the GPU still cool).
	/// </summary>
	public bool GpuAtHeatLimit => this.Clock() - this.lastHeatLimit < TimeSpan.FromSeconds(10);

	private DateTime lastHeatLimit = DateTime.MinValue;

	/// <summary>
	/// Whether the CPU is running at its top speed because the game turned CPU-heavy (see <see cref="updateCpuBoost"/>).
	/// Other things that slow the CPU (the CPU saver) step aside meanwhile.
	/// </summary>
	public bool CpuBoosted => this.cpuBoost;

	/// <summary>
	/// Where the time comes from (replaceable for replaying a performance log).
	/// </summary>
	public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

	/// <summary>
	/// Short explanation of what the balancer is doing.
	/// </summary>
	public string Reason { get; private set; } = "";

	public void Reset()
	{
		this.cpuCap = cpuCeiling;
		this.gpuCap = gpuCeiling;
		this.cpuTop = cpuCeiling;
		this.gpuTop = gpuCeiling;
		this.cpuBoundSince = DateTime.MaxValue;
		this.cpuBoundSeen = DateTime.MinValue;
		this.boostRestore = 0;
		this.cpuBoost = false;
		this.loadingSeen = DateTime.MinValue;
		this.moment.Clear();
		this.nextSearch = DateTime.MinValue;
		this.noSearchDownUntil = DateTime.MinValue;
		this.searchUps = 0;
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
	/// <param name="cpuMax">The profile's max CPU speed while gaming (MHz, 0 = none).</param>
	/// <param name="gpuMax">The profile's max GPU clock while gaming, or the steady GPU clock if lower (MHz, 0 = none).</param>
	/// <param name="steadyClockHolding">Whether the steady GPU clock (<see cref="SteadyGpuClock"/>) is what holds the GPU
	/// back right now: it's at its heat limit, just kept under it.</param>
	/// <param name="gpuHeatLimited">Whether NVIDIA's heat limit is slowing the GPU in this reading.</param>
	public void Update(BalancerInputs i, double gpuPriority, int gpuTarget, int cpuTarget, bool thermalTargetOn = false,
		int cpuMax = 0, int gpuMax = 0, bool steadyClockHolding = false, bool gpuHeatLimited = false)
	{
		DateTime now = this.Clock();
		this.setTops(cpuMax, gpuMax);
		if (gpuHeatLimited && i.GpuTemperature >= 78.0)
			this.lastHeatLimit = now;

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
		// heat and power (Dynamic Boost hands it to the GPU), which is what worked best by hand. Same while the steady
		// GPU clock holds the GPU just under NVIDIA's heat limit (its temperature then stays a little under the target
		// however much heat the CPU sends its way); the CPU giving up heat lets that clock go up. And while NVIDIA's own
		// heat limit is slowing it: that starts at 83–85 °C on this GPU, under the 87 °C NVIDIA states, so the
		// temperature alone looked like room to spare (15 Dec: the CPU crept from 2.2 to 4.9 GHz, 100 MHz at a time,
		// with the GPU at 83–84 °C and slowed by the heat limit, costing 10–15 fps).
		bool heatLimited = this.GpuAtHeatLimit;
		bool gpuHeld = (thermalTargetOn || steadyClockHolding || heatLimited) && gpuBusy;

		// GPU use averaged over a few seconds, so single readings (or NVIDIA's brief slowdowns) don't flip the mode.
		double dt = this.lastUpdate == DateTime.MinValue ? 1.0 : Math.Clamp((now - this.lastUpdate).TotalSeconds, 0.1, 10.0);
		this.lastUpdate = now;
		this.gpuUseAvg = double.IsNaN(this.gpuUseAvg) ? gpuUse : this.gpuUseAvg + (1.0 - Math.Exp(-dt / 5.0)) * (gpuUse - this.gpuUseAvg);

		// GPU with spare capacity (e.g. Rocket League at high frame rates, set by the CPU or a frame cap): on average
		// it's clearly not saturated and uses well under half of what it could do at full speed. Measured relative to
		// full speed, because a GPU slowed down (by us or by NVIDIA's heat limit) looks busy without doing more work.
		// With a max clock set for the profile, relative to that instead (the GPU can't do more than it).
		double gpuClock = i.GpuClock ?? 0.0;
		double gpuFull = Math.Min(gpuTopClock, this.gpuTop);
		double gpuWork = this.gpuUseAvg * Math.Min(gpuClock, gpuFull) / gpuFull;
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

		int gpuFloor = Math.Min(this.CpuLimited ? GpuFloorSpare : GpuFloor, this.gpuTop);

		// Game turned CPU-heavy (or back): the CPU's quick way up and down.
		this.updateCpuBoost(i, now, cpuBound, gpuBusy);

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
			else if (cpuBound && this.cpuCap < this.cpuTop && !this.cpuBoost)
			{
				// (In a CPU-heavy moment the search sees to this, see searchCpu.)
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
						? thermalTargetOn
							? "GPU held back by the thermal target, giving it the CPU's share of the cooling"
							: steadyClockHolding
								? "GPU at its steady clock (just under NVIDIA's heat limit), giving it the CPU's share of the cooling"
								: "GPU slowed by NVIDIA's heat limit, giving it the CPU's share of the cooling"
						: "GPU near its limit, giving it the CPU's share of the cooling";
			}
			else if (cpuOver <= -4.0 && (cpuFirst || gpuOver <= -4.0 && !heatLimited) && !gpuHeld && this.cpuCap < this.cpuTop
			         && !this.cpuBoost) // (In a CPU-heavy moment the search sees to the CPU's speed, see searchCpu.)
			{
				this.cpuCap += 100;
				this.Reason = "Cool enough, giving the CPU some speed back";
			}

			this.cpuCap = Math.Clamp(this.cpuCap, Math.Min(CpuFloor, this.cpuTop), this.cpuTop);
			if (this.cpuBoost && this.cpuCap <= this.boostRestore)
				this.cpuBoost = false; // Cut back down for heat already: nothing left to restore.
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
				if (this.gpuCap >= this.gpuTop)
					this.gpuCap = Math.Min(this.gpuTop, roundGpu(i.GpuClock ?? 1500)) - 3 * gpuStep;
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
			else if (gpuOver <= -3.0 && (favourGpu || cpuOver <= -3.0) && this.gpuCap < this.gpuTop)
			{
				this.gpuCap += 2 * gpuStep;
			}
			else if (gpuOver <= -2.0 && favourGpu && !this.CpuLimited && this.gpuCap < this.gpuTop)
			{
				// A little under the target: creep back up, so any heat freed up (e.g. by slowing the GPU's memory)
				// turns into clock speed.
				this.gpuCap += gpuStep;
			}

			this.gpuCap = Math.Clamp(this.gpuCap, Math.Min(GpuFloor, this.gpuTop), this.gpuTop);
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
		if (this.spareFloor > CpuFloor && this.cpuCap < this.spareFloor && gpu <= hold - 1.0 && cpuOver < 0.0)
		{
			this.cpuCap = this.spareFloor;
			this.nextShareChange = now + TimeSpan.FromSeconds(6);
			this.Reason = $"GPU has spare capacity; GPU at {gpu:F0} °C, CPU back up to {this.spareFloor / 1000.0:0.0#} GHz (the speed this game needs)";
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
		else if (gpu <= hold - 2.0 && cpuOver <= -2.0 && trend < 1.0 && this.cpuCap < this.cpuTop)
		{
			if (now < this.nextShareChange)
				return;

			this.cpuCap = Math.Min(this.cpuTop, this.cpuCap + (gpu <= hold - 5.0 ? 200 : 100));
			this.nextShareChange = now + TimeSpan.FromSeconds(gpu <= hold - 5.0 ? 6 : 9);
			this.Reason = $"GPU has spare capacity; GPU at {gpu:F0} °C, giving the CPU speed back";
		}
		else
		{
			this.Reason = this.cpuCap < this.cpuTop
				? $"GPU has spare capacity; GPU at {gpu:F0} °C, holding the CPU at {this.cpuCap / 1000.0:0.0} GHz"
				: $"GPU has spare capacity; GPU at {gpu:F0} °C";
		}
	}

	/// <summary>
	/// Takes in the profile's max speeds while gaming (0 = none). Lowering a top brings the caps down to it straight
	/// away; raising it (or removing it) lifts caps that were at the old top, and leaves lower caps to come back up as
	/// usual.
	/// </summary>
	private void setTops(int cpuMax, int gpuMax)
	{
		int cpuTop = cpuMax > 0 ? Math.Min(cpuMax, cpuCeiling) : cpuCeiling;
		if (cpuTop != this.cpuTop)
		{
			if (this.cpuCap >= this.cpuTop || this.cpuCap > cpuTop)
				this.cpuCap = cpuTop;
			this.boostRestore = Math.Min(this.boostRestore, cpuTop);
			this.cpuTop = cpuTop;
		}

		int gpuTop = gpuMax > 0 ? Math.Min(gpuMax, gpuCeiling) : gpuCeiling;
		if (gpuTop != this.gpuTop)
		{
			if (this.gpuCap >= this.gpuTop || this.gpuCap > gpuTop)
				this.gpuCap = gpuTop;
			this.gpuTop = gpuTop;
		}
	}

	/// <summary>
	/// The game suddenly needs the CPU (seen by the quick checks between updates: the GPU suddenly idle, or the game's
	/// busiest thread maxed out): full speed now. Already in a CPU-heavy moment, with the CPU held lower by the search
	/// for the lowest speed that keeps the GPU busy (see searchCpu), a maxed-out game thread (<paramref name="threadMaxed"/>)
	/// means the search went a bit too low, or a short burst of work: 600 MHz up at once instead (at most every 2 s),
	/// and the search doesn't try lower for a while. Returns whether it changed anything.
	/// </summary>
	public bool BoostNow(string why, bool threadMaxed = false)
	{
		DateTime now = this.Clock();
		if (this.CpuLimited)
			return false;

		if (this.cpuBoost && threadMaxed)
		{
			if (this.cpuCap >= this.cpuTop || now - this.lastQuickStep < TimeSpan.FromSeconds(2))
				return false;

			this.lastQuickStep = now;
			this.cpuCap = Math.Min(this.cpuTop, this.cpuCap + 600);
			this.noSearchDownUntil = Max(this.noSearchDownUntil, now + TimeSpan.FromSeconds(10));
			this.nextSearch = now + TimeSpan.FromSeconds(3);
			this.moment.Clear(); // Judged afresh at the new speed.
			this.Reason = $"{why}: CPU up to {this.cpuCap / 1000.0:0.0} GHz";
			return true;
		}

		if (this.cpuCap > this.cpuTop - 300)
			return false;

		this.startBoost(now, why);
		return true;
	}

	private DateTime lastQuickStep = DateTime.MinValue;

	private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

	/// <summary>
	/// A loading screen is showing (GPU nearly idle, frame rate collapsed). The CPU stays at full speed until a while
	/// after it ends: a town is at its busiest right after you arrive.
	/// </summary>
	public void NoteLoading() => this.loadingSeen = this.Clock();

	private void startBoost(DateTime now, string why)
	{
		if (!this.cpuBoost)
			this.boostRestore = this.cpuCap;
		this.cpuBoost = true;
		this.cpuCap = this.cpuTop;
		this.cpuHoldUntil = now + TimeSpan.FromSeconds(15);
		this.lastCpu = now;
		this.nextSearch = now + TimeSpan.FromSeconds(5);
		this.noSearchDownUntil = now + TimeSpan.FromSeconds(5);
		this.searchUps = 0;
		this.Reason = this.cpuTop >= cpuCeiling
			? $"{why}: CPU straight to full speed"
			: $"{why}: CPU straight to {this.cpuTop / 1000.0:0.0} GHz (the profile's max)";
	}

	/// <summary>
	/// The CPU's quick way back up when the game turns CPU-heavy. While the GPU is the bottleneck, auto balance slows the
	/// CPU right down to give the GPU its cooling; when the game then needs the CPU (Path of Exile 2 going from a fight
	/// into town, a loading screen), stepping it back up 300 MHz every 3 s took 15–30 s of low frame rates (seen in
	/// the 14 Dec performance log). So once the GPU has clearly been waiting for the CPU for 3 s (or sooner, through the
	/// quick checks, see <see cref="BoostNow"/>), the CPU goes straight to its top speed (the profile's max while gaming,
	/// or full speed). From 10 s after any loading screen, it then looks for the lowest speed that keeps the GPU fully
	/// busy (see searchCpu), and the moment is over once that's back down at the speed it had before.
	/// </summary>
	private void updateCpuBoost(BalancerInputs i, DateTime now, bool cpuBound, bool gpuBusy)
	{
		// Waiting on the CPU, with gaps of up to 2 s allowed (the readings jump around).
		if (cpuBound)
		{
			if (this.cpuBoundSince == DateTime.MaxValue)
				this.cpuBoundSince = now;
			this.cpuBoundSeen = now;
		}
		else if (now - this.cpuBoundSeen > TimeSpan.FromSeconds(2))
		{
			this.cpuBoundSince = DateTime.MaxValue;
		}

		if (!this.cpuBoost)
		{
			this.moment.Clear();

			// Clearly CPU-heavy: for 3 s, with the GPU's average use well down too, so a dip of a second or two in a
			// fight doesn't count. (With spare GPU capacity the CPU is handled by shareCooling instead. The quick checks
			// between updates usually get there first, see BoostNow.)
			bool clearly = this.cpuBoundSince != DateTime.MaxValue && now - this.cpuBoundSince >= TimeSpan.FromSeconds(3)
			               && this.gpuUseAvg < 80.0;
			if (clearly && !this.CpuLimited && this.cpuCap <= this.cpuTop - 300)
				this.startBoost(now, "GPU waiting for the CPU");

			return;
		}

		if (this.CpuLimited)
		{
			// The GPU has spare capacity now: shareCooling looks after the CPU from here.
			this.cpuBoost = false;
			return;
		}

		if (i.GpuUse is double gpuNow)
			this.moment.Enqueue((now, i.Fps ?? 0.0, gpuNow, i.GameThread));
		while (this.moment.Count > 0 && now - this.moment.Peek().Time > TimeSpan.FromSeconds(3.5))
			this.moment.Dequeue();

		// Clearly waiting on the CPU again while held below full speed: full speed.
		if (cpuBound && this.cpuCap <= this.cpuTop - 300 && this.cpuBoundSince != DateTime.MaxValue
		    && now - this.cpuBoundSince >= TimeSpan.FromSeconds(3))
		{
			this.startBoost(now, "GPU waiting for the CPU");
			return;
		}

		// Full speed until 10 s after a loading screen (a town is at its busiest right after you arrive).
		if (now - this.loadingSeen < TimeSpan.FromSeconds(10))
		{
			this.cpuHoldUntil = now + TimeSpan.FromSeconds(3);
			this.nextSearch = now + TimeSpan.FromSeconds(3);
			return;
		}

		this.searchCpu(i, now);
	}

	/// <summary>
	/// During a CPU-heavy moment, every 3 s: the lowest CPU speed that keeps the GPU fully busy, from how each frame's
	/// time splits between the two (what Path of Exile 2 shows with F1): the GPU's share is its busy %, the CPU's
	/// share the game's busiest thread's busy %.
	/// <list type="bullet">
	/// <item>GPU fully busy (95% or more) with the game thread short of maxed out (under 85%): the GPU is the
	/// bottleneck, so CPU speed beyond that is only heat in the shared heat pipes (and power Dynamic Boost takes from
	/// the GPU). Down a step: 300 MHz with plenty of room (game thread under 70%), 200 under 80%, else 100. (The game
	/// thread's % hardly changes with CPU speed while the GPU is the bottleneck, since part of it is waiting for the
	/// GPU, so it can't say how low the CPU can go; the GPU's busy % can.)</item>
	/// <item>The GPU waiting for the CPU (GPU under 94% with the game thread at 65% or more, or GPU under 88%): up
	/// 300 MHz, and no step down for 15 s, then 30 s each further time in the moment: the edge has been found, so no
	/// more trying below it every few seconds. (A maxed-out game thread between updates goes up 600 MHz at once and
	/// pauses the search 10 s, see <see cref="BoostNow"/>: often a short burst of work.)</item>
	/// </list>
	/// Back down at the speed it had before the moment, with the GPU still fully busy 3 s later: the moment is over.
	/// (In Path of Exile 2's towns, 15 Dec: 84 fps at 2.4–2.9 GHz with the GPU 95% busy, the same as at 3.0–3.5 GHz,
	/// and 78.5 fps above 3.5 GHz, the GPU then losing more to the CPU's heat than it gained. In the busiest town the
	/// edge was 2.7–2.8 GHz: the GPU 89–93% busy at 2.5–2.7, hence waiting counted from under 94%.)
	/// </summary>
	private void searchCpu(BalancerInputs i, DateTime now)
	{
		this.cpuHoldUntil = now + TimeSpan.FromSeconds(3); // No other CPU changes meanwhile.
		if (now < this.nextSearch || this.moment.Count < 2)
			return;
		this.nextSearch = now + TimeSpan.FromSeconds(3);
		this.lastCpu = now;

		double gpu = 0.0, fps = 0.0;
		double threadSum = 0.0;
		int threads = 0, frames = 0;
		foreach ((DateTime Time, double Fps, double Gpu, double? Thread) m in this.moment)
		{
			gpu += m.Gpu;
			if (m.Fps > 0.0)
			{
				fps += m.Fps;
				frames++;
			}

			if (m.Thread is double t)
			{
				threadSum += t;
				threads++;
			}
		}

		gpu /= this.moment.Count;
		double? thread = threads >= 2 ? threadSum / threads : null;
		string split = frames > 0 && thread is double th
			? $" (per frame: GPU {gpu / 100.0 * 1000.0 / (fps / frames):F1} ms, CPU {th / 100.0 * 1000.0 / (fps / frames):F1} ms of {1000.0 / (fps / frames):F1})"
			: $" (GPU {gpu:F0}% busy{(thread is double t2 ? $", game thread {t2:F0}%" : "")})";

		// Start from the speed it's actually running at, not a cap above it.
		int running = (int)Math.Round((i.CpuClock ?? this.cpuCap) / 100.0) * 100; // 2495 MHz measured = 2.5 GHz
		bool waiting = thread is double busy ? gpu < 94.0 && busy >= 65.0 || gpu < 88.0 : gpu < 90.0;
		bool gpuBound = gpu >= 95.0 && (thread is double room ? room < 85.0 : (i.CpuBusiestCore ?? 0.0) < 90.0);
		int floor = Math.Min(Math.Max(this.boostRestore, Math.Min(CpuFloor, this.cpuTop)), this.cpuTop);

		if (waiting)
		{
			if (this.cpuCap < this.cpuTop)
			{
				this.cpuCap = Math.Min(this.cpuTop, this.cpuCap + 300);
				this.Reason = $"CPU-heavy moment, GPU waiting for the CPU{split}: CPU up to {this.cpuCap / 1000.0:0.0} GHz";
			}

			// The search went too low: no trying below this for 15 s, then 30 s.
			this.searchUps++;
			this.noSearchDownUntil = now + TimeSpan.FromSeconds(this.searchUps > 1 ? 30 : 15);
			return;
		}

		if (!gpuBound || now < this.noSearchDownUntil)
			return;

		int from = Math.Min(this.cpuCap, Math.Max(running, floor));
		if (from <= floor)
		{
			// The GPU still fully busy at the speed it had before: the CPU-heavy moment is over.
			this.cpuCap = floor;
			this.cpuBoost = false;
			this.Reason = $"GPU the bottleneck again{split}: CPU-heavy moment over, CPU back to {floor / 1000.0:0.0} GHz";
			return;
		}

		// Down to that speed at most, and the moment only ends once the GPU has stayed fully busy there.
		int next = Math.Max(floor, from - (thread is double light ? light < 70.0 ? 300 : light < 80.0 ? 200 : 100 : 200));
		this.cpuCap = next;
		this.Reason = $"CPU-heavy moment, GPU the bottleneck{split}: CPU down to {next / 1000.0:0.0} GHz (looking for the lowest speed that keeps the GPU busy)";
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
		if (this.cpuCap >= this.cpuTop)
		{
			// First cut: start just below the speed it's running at now (a cap above that does nothing). The reading
			// is an average over all cores and jumps around, so don't start below 4 GHz; nor above the profile's top.
			int now = Math.Min(this.cpuTop, Math.Max((int)(i.CpuClock ?? 4000), 4000));
			this.cpuCap = now / 100 * 100 - amount;
		}
		else
		{
			this.cpuCap -= amount;
		}
	}

	private static int roundGpu(double mhz) => (int)mhz / gpuStep * gpuStep;
}
