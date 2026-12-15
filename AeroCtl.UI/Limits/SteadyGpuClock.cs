using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Finds the highest GPU clock the cooling can hold steadily while gaming.
///
/// At NVIDIA's heat limit (about 83 °C on the Aero 15 XC's RTX 3070) the driver cuts the clock hard for a second or
/// two (often to 450–900 MHz), the GPU cools a little, the clock jumps back up, and the frame rate swings with it. With
/// the clock capped a little lower, the GPU stays just under that temperature and the clock (and frame rate) stay put.
/// In Path of Exile 2 a cap of 1100 MHz averaged about 1050 MHz with only short dips, where without a cap the clock
/// averaged 900–1000 MHz, swinging between 450 and 1200 MHz.
///
/// So: when the clock keeps dropping at the heat limit (3 drops of 90 MHz or more within 20 s of busy GPU), the cap
/// goes to about the average clock of those 20 s; if it still drops with the cap, the cap goes down another 30–90 MHz
/// (to the average, but no more than 90 MHz at a time, so one bad stretch doesn't throw it far down). When the GPU has
/// then run at the cap while clearly cool (3 °C or more under the heat limit, or 1.5 °C with the temperature not
/// rising), the cap goes up 15 MHz every 10 s (30 when 5 °C or more under); closer to the limit, 15 MHz after 30 s
/// without reaching it (the temperature lags the clock by tens of seconds, so climbing fast right up to the limit
/// overshoots and sets NVIDIA off). So it gets to what the cooling can hold within a minute or three (it used to take
/// 15 MHz every 30–45 s all the way: 7 minutes from 810 to 945 MHz in Path of Exile 2, 15 Dec).
/// Not in the first 60 s after a cut, and for 3 minutes not back up to a clock that kept dropping, unless the GPU now
/// runs cool enough that it would stay under the limit there (about 2.5 °C per 100 MHz, from Path of Exile 2: 80 °C
/// at 810 MHz, 83 °C at 945): most cuts come just after a CPU-heavy moment, with the heat pipes still hot from the CPU,
/// and the GPU then settles 2–3 °C cooler (15 Dec: it took 2–15 minutes to get back to the clock it held before).
/// It settles at the highest clock that doesn't set NVIDIA off.
///
/// Where NVIDIA's heat limit is: the driver's own figure for this GPU is 87 °C ("target temperature"), but on the Aero
/// 15 XC its thermal slowdown starts at 83–85 °C. So it's learned from when the driver says it's slowing the GPU for
/// heat, at 78 °C or more only (the driver also says so for a few seconds while a game starts, with the GPU still
/// cold), and kept between 80 and 87 °C.
///
/// While auto balance has the CPU at full speed for a CPU-heavy moment (a town, a loading screen), the CPU's heat
/// leaves the GPU less room, so those moments get a cap of their own, learned the same way (the first one starts from
/// the usual cap). It only takes over once the clock actually keeps dropping at NVIDIA's heat limit (20 s or more into
/// the moment), so a short CPU spike doesn't lower the GPU's clock for nothing. When the CPU slows down again the usual cap is back, untouched: a step (15 MHz) a
/// second from the CPU-heavy moment's cap, pausing while NVIDIA cuts the clock (the heat pipes are still hot from the
/// CPU for a little while), within a minute at most. In Path of Exile 2 the town's cuts used to drag the usual clock
/// down from 1110 to 750 MHz over half an hour, and it then sat 6 minutes at 840 MHz at 80 °C (15 Dec log).
///
/// What it found for the usual moments (the clock it held most of the time, not the last one) is kept per game
/// (<see cref="SteadyGpuClockStore"/>) as the start for next time.
/// </summary>
public sealed class SteadyGpuClock
{
	private const int step = 15; // NVIDIA clocks move in 15 MHz steps.
	private const int minCap = 750;
	private const double busyUse = 85.0;
	private const double dropMhz = 90.0;
	private const int dropsToCut = 3;
	private static readonly TimeSpan window = TimeSpan.FromSeconds(20);
	private static readonly TimeSpan settle = TimeSpan.FromSeconds(20);
	private static readonly TimeSpan keep = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan raiseWindow = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan noRaiseAfterCut = TimeSpan.FromSeconds(60);
	private static readonly TimeSpan rememberDrops = TimeSpan.FromMinutes(3);
	private const double degreesPerMhz = 0.025; // How much hotter the GPU settles per MHz more (rough, on the safe side).

	/// <summary>
	/// The cap and what goes with it, for one kind of moment (usual, or the CPU at full speed).
	/// </summary>
	private sealed class Context
	{
		public int Cap = -1; // -1: not set yet.
		public int DroppedAt;
		public DateTime DropsUntil = DateTime.MinValue;
		public DateTime RaiseFrom = DateTime.MinValue;
	}

	// Busy seconds of the last 30 s.
	private readonly List<(DateTime Time, double Clock, bool Heat, double Temp)> samples = new();
	private readonly Dictionary<int, int> usualSeconds = new(); // Cap → busy seconds at it (usual moments only).
	private Context usual = new();
	private Context boosted = new();
	private Context now;
	private DateTime lastBusy = DateTime.MinValue;
	private DateTime judgeFrom = DateTime.MinValue;
	private DateTime lastDrop = DateTime.MinValue;
	private DateTime rampEnd = DateTime.MinValue;
	private double previousClock;
	private int rampCap; // On the way back up to the usual cap (0 = not).
	private DateTime lastRaise = DateTime.MinValue;
	private bool boostedApplied; // Whether the CPU-heavy moment's cap has taken over (NVIDIA started cutting).
	private int startCap;
	private bool learned;

	public SteadyGpuClock()
	{
		this.now = this.usual;
	}

	/// <summary>
	/// The temperature where NVIDIA starts slowing the GPU, as seen so far (averaged).
	/// </summary>
	public double HeatTemperature { get; private set; } = 83.0;

	/// <summary>
	/// The cap in MHz, or 0 for none.
	/// </summary>
	public int Cap
	{
		get
		{
			int cap = this.now == this.boosted && !this.boostedApplied ? this.usual.Cap : this.now.Cap;
			if (this.rampCap > 0)
				return cap > 0 ? Math.Min(cap, this.rampCap) : this.rampCap;
			return Math.Max(0, cap);
		}
	}

	/// <summary>
	/// Whether the cap is what holds the GPU back right now (a busy GPU running at it).
	/// </summary>
	public bool Holding { get; private set; }

	/// <summary>
	/// What it's doing, for the status line.
	/// </summary>
	public string Reason { get; private set; } = "";

	/// <summary>
	/// A change worth a line in the event log, from the last update (null = none).
	/// </summary>
	public string Change { get; private set; }

	/// <summary>
	/// What to remember for the game: the usual cap it held for the most time (0 = none needed), or what it started
	/// from if nothing was learned.
	/// </summary>
	public int Learned
	{
		get
		{
			if (!this.learned)
				return this.startCap;

			int total = this.usualSeconds.Values.Sum();
			if (total < 120)
				return Math.Max(0, this.usual.Cap);

			// The time-weighted middle: half the busy time at or below it. ("No cap" counts as the highest.)
			int seen = 0;
			foreach (KeyValuePair<int, int> kv in this.usualSeconds.OrderBy(kv => kv.Key <= 0 ? int.MaxValue : kv.Key))
			{
				seen += kv.Value;
				if (seen * 2 >= total)
					return Math.Max(0, kv.Key);
			}

			return Math.Max(0, this.usual.Cap);
		}
	}

	/// <summary>
	/// Where the time comes from (replaceable for tests).
	/// </summary>
	public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

	/// <summary>
	/// A game starts: from what it held last time (0 = nothing known).
	/// </summary>
	public void Start(int lastTime)
	{
		this.Reset();
		this.startCap = lastTime;
		if (lastTime > 0)
		{
			// A step higher, in case it can do more today.
			this.usual.Cap = Math.Max(minCap, lastTime + step);
			this.Reason = $"starting at {this.usual.Cap} MHz (this game held {lastTime} MHz last time)";
		}
		else
		{
			this.usual.Cap = 0;
			this.Reason = "watching for the clock dropping at NVIDIA's heat limit";
		}
	}

	public void Reset()
	{
		this.samples.Clear();
		this.usualSeconds.Clear();
		this.usual = new Context { Cap = 0 };
		this.boosted = new Context();
		this.now = this.usual;
		this.lastBusy = DateTime.MinValue;
		this.judgeFrom = DateTime.MinValue;
		this.lastDrop = DateTime.MinValue;
		this.rampEnd = DateTime.MinValue;
		this.previousClock = 0.0;
		this.rampCap = 0;
		this.lastRaise = DateTime.MinValue;
		this.boostedApplied = false;
		this.startCap = 0;
		this.learned = false;
		this.Holding = false;
		this.Reason = "";
		this.Change = null;
	}

	/// <summary>
	/// Call about once a second while gaming.
	/// </summary>
	/// <param name="gpuUse">GPU use (%).</param>
	/// <param name="gpuClock">GPU clock (MHz).</param>
	/// <param name="gpuTemp">GPU temperature (°C).</param>
	/// <param name="heatLimited">Whether NVIDIA reports it's slowing the GPU for heat.</param>
	/// <param name="ceiling">The highest the GPU may run anyway (its top speed, or the profile's max): a cap at or
	/// above it is no cap.</param>
	/// <param name="cpuBoosted">Whether auto balance has the CPU at full speed for a CPU-heavy moment.</param>
	public void Update(double? gpuUse, double? gpuClock, double gpuTemp, bool heatLimited, int ceiling, bool cpuBoosted = false)
	{
		DateTime time = this.Clock();
		this.Change = null;

		// Usual moments, or a CPU-heavy one: each has its own cap.
		Context wanted = cpuBoosted ? this.boosted : this.usual;
		if (wanted != this.now)
		{
			// The first CPU-heavy moment starts from the usual cap; later ones wait for NVIDIA to start cutting the
			// clock before their own (lower) cap takes over.
			int from = this.Cap;
			this.boostedApplied = wanted.Cap < 0;
			if (wanted.Cap < 0)
				wanted.Cap = this.now.Cap;

			// CPU-heavy moment over: up from its cap, a step at a time.
			this.rampCap = !cpuBoosted && from > 0 && (wanted.Cap <= 0 || from < wanted.Cap) ? from : 0;
			this.rampEnd = time + TimeSpan.FromMinutes(1);
			this.now = wanted;
			this.samples.Clear();
			this.judgeFrom = time + settle;
			if (wanted.RaiseFrom < time + raiseWindow)
				wanted.RaiseFrom = time + raiseWindow;
			this.Holding = false;
			this.Reason = cpuBoosted
				? "CPU-heavy moment: CPU at full speed, GPU clock unchanged unless it starts dropping at NVIDIA's heat limit"
				: this.now.Cap > 0
					? $"CPU-heavy moment over: GPU clock back to {this.now.Cap} MHz"
					: "CPU-heavy moment over: GPU clock back to no cap";
		}

		Context c = this.now;
		if (c.Cap > 0 && ceiling > 0 && c.Cap >= ceiling)
			c.Cap = 0;

		// NVIDIA cutting the clock at its heat limit right now.
		if (gpuClock is double reading)
		{
			if (heatLimited && reading <= this.previousClock - dropMhz)
				this.lastDrop = time;
			this.previousClock = reading;
		}

		if (this.rampCap > 0)
		{
			int target = c.Cap > 0 ? c.Cap : ceiling;
			if (time - this.lastDrop >= TimeSpan.FromSeconds(3))
				this.rampCap += step;
			if (target <= 0 || this.rampCap >= target || time >= this.rampEnd)
				this.rampCap = 0;

			// No cuts or raises on the way, nor for a little while after.
			if (this.judgeFrom < time + settle)
				this.judgeFrom = time + settle;
			if (c.RaiseFrom < time + raiseWindow)
				c.RaiseFrom = time + raiseWindow;
			this.Reason = this.rampCap > 0
				? $"CPU-heavy moment over: GPU clock coming back up, {this.Cap} MHz on the way to {(c.Cap > 0 ? $"{c.Cap} MHz" : "full speed")}"
				: $"CPU-heavy moment over: GPU clock back to {(c.Cap > 0 ? $"{c.Cap} MHz" : "no cap")}";
		}

		bool busy = gpuUse is >= busyUse && gpuClock is > 0.0;
		if (!busy)
		{
			this.Holding = false;

			// A loading screen, menu or town: start over with fresh readings afterwards.
			if (time - this.lastBusy > TimeSpan.FromSeconds(10))
				this.samples.Clear();
			return;
		}

		this.lastBusy = time;
		if (c == this.usual)
			this.usualSeconds[c.Cap] = this.usualSeconds.GetValueOrDefault(c.Cap) + 1;

		double clock = gpuClock.Value;
		this.samples.Add((time, clock, heatLimited, gpuTemp));
		this.samples.RemoveAll(s => time - s.Time > keep);
		if (heatLimited && gpuTemp >= 78.0)
			this.HeatTemperature = Math.Clamp(this.HeatTemperature + 0.05 * (gpuTemp - this.HeatTemperature), 80.0, 87.0);

		this.Holding = this.Cap > 0 && clock >= this.Cap - 2 * step;
		if (time < this.judgeFrom)
			return;

		// --- The clock keeps dropping at the heat limit: cap it at about what it averages ---
		List<(DateTime Time, double Clock, bool Heat, double Temp)> recent = this.samples.Where(s => time - s.Time < window).ToList();
		if (recent.Count >= 10)
		{
			int drops = 0;
			for (int k = 1; k < recent.Count; k++)
			{
				if (recent[k].Clock <= recent[k - 1].Clock - dropMhz && (recent[k].Heat || recent[k - 1].Heat)
				    && recent[k].Time - recent[k - 1].Time <= TimeSpan.FromSeconds(3))
					drops++;
			}

			if (drops >= dropsToCut)
			{
				// A CPU-heavy moment (20 s or more in) and the clock bouncing: its own clock takes over first.
				if (c == this.boosted && !this.boostedApplied)
				{
					this.boostedApplied = true;
					if (c.Cap > 0 && (this.usual.Cap <= 0 || c.Cap < this.usual.Cap))
					{
						this.samples.Clear();
						this.judgeFrom = time + settle;
						this.Holding = true;
						this.Reason = $"CPU-heavy moment, clock dropping at NVIDIA's heat limit: GPU at {c.Cap} MHz (its clock for these moments)";
						this.Change = $"Steady GPU clock: {c.Cap} MHz for the CPU-heavy moment (the clock kept dropping at NVIDIA's heat limit)";
						return;
					}

					c.Cap = this.usual.Cap;
				}

				int average = roundDown(recent.Average(s => s.Clock));
				int was = c.Cap;
				if (was > 0 && was <= minCap)
				{
					this.judgeFrom = time + settle;
					this.samples.Clear();
					this.Reason = $"at its lowest ({minCap} MHz) and the clock still drops at NVIDIA's heat limit";
					return;
				}

				c.DroppedAt = was > 0 ? was : roundDown(recent.Max(s => s.Clock));
				c.Cap = Math.Max(minCap, was > 0 ? Math.Max(Math.Min(was - 2 * step, average), was - 6 * step) : average);
				c.DropsUntil = time + rememberDrops;
				c.RaiseFrom = time + noRaiseAfterCut;
				if (ceiling > 0 && c.Cap >= ceiling)
					c.Cap = Math.Max(minCap, roundDown(ceiling) - 2 * step);
				this.judgeFrom = time + settle;
				this.learned = true;
				this.samples.Clear();
				this.Holding = true;
				string moment = cpuBoosted ? " (CPU-heavy moment)" : "";
				this.Reason = $"the clock kept dropping at NVIDIA's heat limit ({this.HeatTemperature:F0} °C){moment}: held at {c.Cap} MHz";
				this.Change = was > 0
					? $"Steady GPU clock: {c.Cap} MHz{moment} (still dropping at NVIDIA's heat limit at {was} MHz)"
					: $"Steady GPU clock: {c.Cap} MHz{moment} (the clock kept dropping at NVIDIA's heat limit, averaging {average} MHz)";
				return;
			}
		}

		// --- At the cap without reaching the heat limit: up (quickly while clearly cool) ---
		if (c.Cap <= 0 || time < c.RaiseFrom)
			return;

		List<(DateTime Time, double Clock, bool Heat, double Temp)> since = this.samples.Where(s => s.Time > this.lastRaise).ToList();
		if (since.Count < 8 || time - since[0].Time < raiseWindow - TimeSpan.FromSeconds(2))
			return;

		double hottest = since.Max(s => s.Temp);
		double headroom = this.HeatTemperature - hottest;
		bool atCap = since.Count(s => s.Clock >= c.Cap - 2 * step) >= 0.8 * since.Count;
		bool noHeat = since.All(s => !s.Heat);

		// Temperature over the last 10 s, and whether it's still climbing (it lags the clock).
		List<(DateTime Time, double Clock, bool Heat, double Temp)> last10 = since.Where(s => time - s.Time < raiseWindow).ToList();
		double recentTemp = last10.Count > 0 ? last10.Average(s => s.Temp) : hottest;
		bool rising = last10.Count >= 6
		              && last10.Skip(last10.Count - 3).Average(s => s.Temp) - last10.Take(3).Average(s => s.Temp) >= 0.7;
		bool quick = headroom >= 3.0 || headroom >= 1.5 && !rising;
		bool slowOk = headroom >= 1.0 && time - since[0].Time >= keep - TimeSpan.FromSeconds(2);
		if (!noHeat || !atCap || !(quick || slowOk))
		{
			if (!noHeat || headroom < 1.0)
				this.Reason = $"held at {c.Cap} MHz, just under NVIDIA's heat limit";
			return;
		}

		int next = c.Cap + (headroom >= 5.0 ? 2 * step : step);
		if (time < c.DropsUntil && next >= c.DroppedAt)
		{
			// Cool enough now that the clock that dropped would stay under the limit: try it again.
			if (!rising && recentTemp + degreesPerMhz * (c.DroppedAt - c.Cap) <= this.HeatTemperature - 1.0)
				c.DropsUntil = DateTime.MinValue;
			else
				next = c.DroppedAt - step;
		}

		if (next <= c.Cap)
		{
			this.Reason = $"held at {c.Cap} MHz (it kept dropping at {c.DroppedAt} MHz a few minutes ago)";
			return;
		}

		this.learned = true;
		this.lastRaise = time;
		c.RaiseFrom = time + raiseWindow;
		if (ceiling > 0 && next >= ceiling)
		{
			c.Cap = 0;
			this.Holding = false;
			this.Reason = "cool enough at full speed: no cap";
			this.Change = "Steady GPU clock: no cap needed (the GPU stays under NVIDIA's heat limit at full speed)";
		}
		else
		{
			c.Cap = next;
			this.Reason = $"cool enough: up to {c.Cap} MHz";
		}
	}

	private static int roundDown(double mhz) => (int)(mhz / step) * step;
}

/// <summary>
/// The steady GPU clock found for each game (MHz; a game without one needed no cap or wasn't learned yet).
/// </summary>
public sealed class SteadyGpuClockStore
{
	private readonly string path;
	private readonly Dictionary<string, int> clocks = new(StringComparer.OrdinalIgnoreCase);

	public SteadyGpuClockStore(string path)
	{
		this.path = path;
		try
		{
			if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) is { } loaded)
			{
				foreach (KeyValuePair<string, int> kv in loaded)
					this.clocks[kv.Key] = kv.Value;
			}
		}
		catch (Exception)
		{
			// Unreadable: start again.
		}
	}

	public int Get(string game) => game != null && this.clocks.TryGetValue(game, out int mhz) ? mhz : 0;

	public bool Knows(string game) => this.Get(game) > 0;

	/// <summary>
	/// Remembers a game's steady clock (0 = forget it) and saves.
	/// </summary>
	public void Set(string game, int mhz)
	{
		if (game == null || this.Get(game) == Math.Max(mhz, 0))
			return;

		if (mhz > 0)
			this.clocks[game] = mhz;
		else
			this.clocks.Remove(game);

		try
		{
			string tmp = this.path + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(this.clocks));
			File.Move(tmp, this.path, true);
		}
		catch (Exception)
		{
			// Try again with the next change.
		}
	}
}
