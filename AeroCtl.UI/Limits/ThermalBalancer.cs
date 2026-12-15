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
/// fight into town, or a loading screen), the CPU goes straight to its top speed instead of a step at a time, and eases
/// back down to where it was once the GPU is the busy one again. The controller's quick checks between updates (GPU
/// suddenly idle, or the game's busiest thread maxed out) can start that sooner, see <see cref="BoostNow"/>.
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
	private DateTime gpuBackSince = DateTime.MaxValue;
	private DateTime gpuBackSeen = DateTime.MinValue;
	private int boostRestore;
	private bool cpuBoost;
	private int easeTo;
	private DateTime loadingSeen = DateTime.MinValue;

	// After a CPU-heavy moment: did slowing the CPU back down cost frames? (See checkEasing.)
	private readonly System.Collections.Generic.Queue<(DateTime Time, double Fps)> frames = new();
	private double fpsAtFullSpeed;
	private DateTime easingWatchUntil = DateTime.MinValue;
	private DateTime noEasingUntil = DateTime.MinValue;
	private int easingFailures;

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
	/// Whether the CPU is running at its top speed because the game turned CPU-heavy (see <see cref="updateCpuBoost"/>).
	/// Other things that slow the CPU (the CPU saver) step aside meanwhile.
	/// </summary>
	public bool CpuBoosted => this.cpuBoost || this.easeTo > 0;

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
		this.gpuBackSince = DateTime.MaxValue;
		this.gpuBackSeen = DateTime.MinValue;
		this.boostRestore = 0;
		this.cpuBoost = false;
		this.easeTo = 0;
		this.loadingSeen = DateTime.MinValue;
		this.frames.Clear();
		this.fpsAtFullSpeed = 0.0;
		this.easingWatchUntil = DateTime.MinValue;
		this.noEasingUntil = DateTime.MinValue;
		this.easingFailures = 0;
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
	public void Update(BalancerInputs i, double gpuPriority, int gpuTarget, int cpuTarget, bool thermalTargetOn = false,
		int cpuMax = 0, int gpuMax = 0, bool steadyClockHolding = false)
	{
		DateTime now = this.Clock();
		this.setTops(cpuMax, gpuMax);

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
		// however much heat the CPU sends its way); the CPU giving up heat lets that clock go up.
		bool gpuHeld = (thermalTargetOn || steadyClockHolding) && gpuBusy;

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
			else if (cpuBound && this.cpuCap < this.cpuTop)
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
						? steadyClockHolding && !thermalTargetOn
							? "GPU at its steady clock (just under NVIDIA's heat limit), giving it the CPU's share of the cooling"
							: "GPU held back by the thermal target, giving it the CPU's share of the cooling"
						: "GPU near its limit, giving it the CPU's share of the cooling";
			}
			else if (cpuOver <= -4.0 && (cpuFirst || gpuOver <= -4.0) && !gpuHeld && this.cpuCap < this.cpuTop)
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
			this.easeTo = Math.Min(this.easeTo, cpuTop);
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
	/// busiest thread maxed out): full speed now. Returns whether it changed anything.
	/// </summary>
	public bool BoostNow(string why)
	{
		DateTime now = this.Clock();
		if (this.CpuLimited || this.cpuCap > this.cpuTop - 300)
			return false;

		this.startBoost(now, why);
		return true;
	}

	/// <summary>
	/// A loading screen is showing (GPU nearly idle, frame rate collapsed). The CPU stays at full speed until a while
	/// after it ends: a town is at its busiest right after you arrive.
	/// </summary>
	public void NoteLoading() => this.loadingSeen = this.Clock();

	private void startBoost(DateTime now, string why)
	{
		this.easeTo = 0;
		if (!this.cpuBoost)
			this.boostRestore = this.cpuCap;
		this.cpuBoost = true;
		this.cpuCap = this.cpuTop;
		this.cpuHoldUntil = now + TimeSpan.FromSeconds(15);
		this.lastCpu = now;
		this.gpuBackSince = DateTime.MaxValue;
		this.Reason = this.cpuTop >= cpuCeiling
			? $"{why}: CPU straight to full speed"
			: $"{why}: CPU straight to {this.cpuTop / 1000.0:0.0} GHz (the profile's max)";
	}

	/// <summary>
	/// While the CPU eases back down after a CPU-heavy moment (and 15 s after): if the frame rate falls more than 10%
	/// below what it was at full speed, the game still needs the CPU (still in town, just with the GPU busy too: in
	/// Path of Exile 2 a town ran 71 fps at 3.6 GHz and 60 fps at 2.2 GHz, where a fight ran the same at both). Then
	/// the CPU goes back up to 900 MHz above where the frames gave way (not full speed: at 4 GHz the same town was
	/// GPU-bound and the CPU's heat cost the GPU its clock), and no easing down again for a minute (two, three on
	/// further tries). Returns whether it did.
	/// </summary>
	private bool checkEasing(DateTime now)
	{
		if (now >= this.easingWatchUntil || this.fpsAtFullSpeed <= 0.0)
		{
			if (this.easingWatchUntil != DateTime.MinValue && now >= this.easingWatchUntil)
			{
				// Eased down without losing frames: it was the right call.
				this.easingWatchUntil = DateTime.MinValue;
				this.easingFailures = 0;
			}

			return false;
		}

		double fpsNow = this.averageFps(now, 3);
		if (fpsNow <= 0.0 || fpsNow >= 0.9 * this.fpsAtFullSpeed)
			return false;

		this.easingFailures = Math.Min(this.easingFailures + 1, 3);
		this.easingWatchUntil = DateTime.MinValue;
		this.noEasingUntil = now + TimeSpan.FromMinutes(this.easingFailures);
		this.easeTo = 0;

		// Still CPU-heavy, but it needs about the speed where the frames gave way (the frame rate arrives a second or
		// two late), not necessarily full speed: the rest of the heat is better left to the GPU.
		int at = this.cpuCap;
		this.cpuBoost = true;
		this.cpuCap = Math.Max(this.cpuCap, Math.Min(this.cpuTop, (at + 900) / 100 * 100));
		this.cpuHoldUntil = this.noEasingUntil;
		this.lastCpu = now;
		this.gpuBackSince = DateTime.MaxValue;
		this.Reason = $"frame rate fell from {this.fpsAtFullSpeed:F0} to {fpsNow:F0} fps as the CPU slowed to {at / 1000.0:0.0} GHz (still CPU-heavy): CPU held at {this.cpuCap / 1000.0:0.0} GHz";
		return true;
	}

	private double averageFps(DateTime now, int seconds)
	{
		double sum = 0.0;
		int count = 0;
		foreach ((DateTime Time, double Fps) f in this.frames)
		{
			if (now - f.Time <= TimeSpan.FromSeconds(seconds))
			{
				sum += f.Fps;
				count++;
			}
		}

		return count >= 2 ? sum / count : 0.0;
	}

	/// <summary>
	/// The CPU's quick way back up when the game turns CPU-heavy. While the GPU is the bottleneck, auto balance slows the
	/// CPU right down to give the GPU its cooling; when the game then needs the CPU (Path of Exile 2 going from a fight
	/// into town, a loading screen), stepping it back up 300 MHz every 3 s took 15–30 s of low frame rates (seen in
	/// the 14 Dec performance log). So once the GPU has clearly been waiting for the CPU for 3 s (or sooner, through the
	/// quick checks, see <see cref="BoostNow"/>), the CPU goes straight to its top speed (the profile's max while gaming,
	/// or full speed). Once the GPU has been the busy one again for 5 s with the CPU no longer near busy (and not within
	/// 10 s of a loading screen), it eases back down to the speed it had before, 300 MHz a second, instead of heating the
	/// shared heat pipes for the next 20–30 s; unless that costs frames (see checkEasing).
	/// </summary>
	private void updateCpuBoost(BalancerInputs i, DateTime now, bool cpuBound, bool gpuBusy)
	{
		if (i.Fps is double fps && fps > 0.0)
			this.frames.Enqueue((now, fps));
		while (this.frames.Count > 0 && now - this.frames.Peek().Time > TimeSpan.FromSeconds(8))
			this.frames.Dequeue();
		if (this.checkEasing(now))
			return;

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

		// After a boost: down a step (300 MHz) a second rather than all at once, so a moment that needs the CPU again
		// soon after lands softly. Needing it again stops the easing.
		if (this.easeTo > 0)
		{
			if (cpuBound || this.CpuLimited)
			{
				this.easeTo = 0;
			}
			else
			{
				this.cpuCap = Math.Max(this.easeTo, this.cpuCap - 300);
				this.cpuHoldUntil = now + TimeSpan.FromSeconds(3);
				this.lastCpu = now;
				if (this.cpuCap <= this.easeTo)
					this.easeTo = 0;
			}
		}

		if (!this.cpuBoost)
		{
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

		// Still CPU-heavy: keep the speed (no cuts for GPU heat meanwhile), and full speed if held below it and the
		// GPU is clearly waiting for the CPU again.
		if (cpuBound && this.cpuHoldUntil < now + TimeSpan.FromSeconds(10))
			this.cpuHoldUntil = now + TimeSpan.FromSeconds(10);
		if (cpuBound && this.cpuCap <= this.cpuTop - 300 && this.cpuBoundSince != DateTime.MaxValue
		    && now - this.cpuBoundSince >= TimeSpan.FromSeconds(3))
			this.startBoost(now, "GPU waiting for the CPU");

		// The GPU is the busy one again (e.g. back into a fight) and the CPU has room: back to where it was, easing
		// down. Not until 10 s after a loading screen, though.
		// "Room": the game's busiest thread well under busy (when known; at full speed other programs keep some core
		// or other near 100%, which used to keep the CPU at full speed long after a town), else no core near busy.
		bool cpuRoom = (i.GameThread is double thread ? thread < 75.0 : (i.CpuBusiestCore ?? 0.0) < 90.0) && (i.CpuUse ?? 0.0) < 85.0;
		bool afterLoading = now - this.loadingSeen < TimeSpan.FromSeconds(10);
		if (afterLoading || now < this.noEasingUntil)
		{
			this.gpuBackSince = DateTime.MaxValue;
			if (afterLoading && this.cpuHoldUntil < now + TimeSpan.FromSeconds(3))
				this.cpuHoldUntil = now + TimeSpan.FromSeconds(3);
			return;
		}

		// For 5 s, gaps of up to 2 s allowed (the readings jump around).
		bool back = gpuBusy && !cpuBound && cpuRoom;
		if (back)
		{
			if (this.gpuBackSince == DateTime.MaxValue)
				this.gpuBackSince = now;
			this.gpuBackSeen = now;
		}
		else if (now - this.gpuBackSeen > TimeSpan.FromSeconds(2))
		{
			this.gpuBackSince = DateTime.MaxValue;
		}

		if (!back || this.gpuBackSince == DateTime.MaxValue || now - this.gpuBackSince < TimeSpan.FromSeconds(5))
			return;

		int restoreTo = Math.Min(this.cpuCap, Math.Max(this.boostRestore, Math.Min(CpuFloor, this.cpuTop)));
		this.cpuBoost = false;
		this.gpuBackSince = DateTime.MaxValue;
		if (restoreTo < this.cpuCap)
		{
			// Watch the frame rate on the way down (and for a little while after).
			this.fpsAtFullSpeed = this.averageFps(now, 5);
			this.easingWatchUntil = now + TimeSpan.FromSeconds(Math.Ceiling((this.cpuCap - restoreTo) / 300.0) + 15);
			this.easeTo = restoreTo;
			this.cpuCap = Math.Max(restoreTo, this.cpuCap - 300);
			this.cpuHoldUntil = now + TimeSpan.FromSeconds(3);
			this.lastCpu = now;
			if (this.cpuCap <= restoreTo)
				this.easeTo = 0;
			this.Reason = $"GPU busy again: CPU easing back down to {restoreTo / 1000.0:0.0} GHz";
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
