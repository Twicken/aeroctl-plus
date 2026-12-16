using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AeroCtl.UI.Limits;
using AeroCtl.UI.Monitoring;

namespace AeroCtl.UI;

/// <summary>
/// GPU memory speed, the learned CPU floor, game summaries and the live graph.
/// </summary>
public partial class AeroController
{
	#region GPU memory speed

	private readonly GpuMemoryLimiter memLimiter = new();

	/// <summary>
	/// The "while gaming" memory speed taken when the current game started: changes only apply at the next game, so the
	/// memory speed never changes mid-game (a memory clock change mid-game crashed one).
	/// </summary>
	private int memGameInForce;

	private IReadOnlyList<LimitChoice> gpuMemChoices;

	/// <summary>
	/// The memory speeds to choose from: full speed, and the driver's own lower speeds that are still fast enough for
	/// games (the slowest ones are for an idle GPU).
	/// </summary>
	public IReadOnlyList<LimitChoice> GpuMemChoices => this.gpuMemChoices ??= this.buildMemChoices();

	private IReadOnlyList<LimitChoice> buildMemChoices()
	{
		List<LimitChoice> list = [new(0, "No limit")];
		foreach (int mhz in (AeroSettings.Default.GpuMemoryClocks ?? []).OrderByDescending(c => c).Skip(1).Where(c => c >= 1000))
			list.Add(new LimitChoice(mhz, GpuMemoryLimiter.Label(mhz)));

		// A speed chosen before that isn't offered now (e.g. another driver) stays visible.
		foreach (int v in new[] { this.gpuMemMhzNormal, this.gpuMemMhzGaming })
		{
			if (v > 0 && list.All(l => l.Value != v))
				list.Add(new LimitChoice(v, GpuMemoryLimiter.Label(v)));
		}

		return list;
	}

	private void onMemClocksFound(object sender, EventArgs e)
	{
		List<int> clocks = this.memLimiter.SupportedClocks.ToList();
		if (clocks.SequenceEqual(AeroSettings.Default.GpuMemoryClocks ?? []))
			return;

		AeroSettings.Default.GpuMemoryClocks = clocks;
		AeroSettings.Save();
		this.gpuMemChoices = null;
		this.OnPropertyChanged(nameof(this.GpuMemChoices));
	}

	private int gpuMemMhzNormal;

	/// <summary>
	/// GPU memory speed cap (MHz, 0 = full speed) when no game is running.
	/// </summary>
	public int GpuMemMhzNormal
	{
		get => this.gpuMemMhzNormal;
		set
		{
			bool changed = value != this.gpuMemMhzNormal;
			this.setLimit(ref this.gpuMemMhzNormal, value, s => s.GpuMemMhzNormal = value);
			if (changed && !this.loading)
				AeroLog.Write($"GPU memory when not gaming set to {GpuMemoryLimiter.Label(value)}");
		}
	}

	private int gpuMemMhzGaming;

	/// <summary>
	/// GPU memory speed cap (MHz, 0 = full speed) while gaming: set once when a game starts.
	/// </summary>
	public int GpuMemMhzGaming
	{
		get => this.gpuMemMhzGaming;
		set
		{
			bool changed = value != this.gpuMemMhzGaming;
			this.setLimit(ref this.gpuMemMhzGaming, value, s => s.GpuMemMhzGaming = value);
			if (changed && !this.loading)
				AeroLog.Write($"GPU memory while gaming set to {GpuMemoryLimiter.Label(value)}" + (this.gameWatcher.IsActive ? " (from the next game on)" : ""));
		}
	}

	/// <summary>
	/// Puts the memory speed for now in force (only does something when it changes or the GPU wakes up).
	/// </summary>
	private async Task updateMemoryAsync(bool gpuAwake)
	{
		int desired = this.gameWatcher.IsActive ? this.memGameInForce : this.gpuMemMhzNormal;
		if (desired > 0 || this.memLimiter.AppliedMhz is not 0)
			await Task.Run(() => this.memLimiter.Update(desired, gpuAwake));
	}

	/// <summary>
	/// The memory speed for the game that just started (once, right at the start).
	/// </summary>
	private void takeGameMemorySpeed()
	{
		this.memGameInForce = this.gpuMemMhzGaming;
	}

	#endregion

	#region Learned CPU floor

	private readonly CpuFloorLearner floorLearner = new(Path.Combine(AeroSettings.Folder, "cpu-floor-learning.json"));
	private (string Game, int Target, DateTime At, int Floor) floorCache;

	private bool learnCpuFloor = true;

	/// <summary>
	/// With auto balance: don't slow the CPU below the speed each game needs (learned from its frame rate).
	/// </summary>
	public bool LearnCpuFloor
	{
		get => this.learnCpuFloor;
		set
		{
			bool changed = value != this.learnCpuFloor;
			this.learnCpuFloor = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.LearnCpuFloor = value;
				AeroSettings.Save();
				if (changed)
					AeroLog.Write($"Learned CPU floor turned {(value ? "on" : "off")} by the user");
				this.refreshCpuFloorStatus();
			}
		}
	}

	private string cpuFloorStatus = "";

	/// <summary>
	/// What was learned for the profile's games (or the running game).
	/// </summary>
	public string CpuFloorStatus
	{
		get => this.cpuFloorStatus;
		private set
		{
			if (this.cpuFloorStatus == value)
				return;
			this.cpuFloorStatus = value;
			this.OnPropertyChanged();
		}
	}

	private string[] cpuFloorGames = [];

	/// <summary>
	/// Whether there's learned data shown that can be forgotten.
	/// </summary>
	public bool CanForgetCpuFloor => this.cpuFloorGames.Length > 0;

	/// <summary>
	/// Forgets what was learned for the games shown.
	/// </summary>
	public void ForgetCpuFloor()
	{
		foreach (string game in this.cpuFloorGames)
		{
			this.floorLearner.Forget(game);
			AeroLog.Write($"Learned CPU floor for {game} forgotten");
		}

		this.floorCache = default;
		this.refreshCpuFloorStatus();
	}

	/// <summary>
	/// The CPU speed the running game needs (0 = none known), worked out at most every 30 s.
	/// </summary>
	private int currentCpuFloor()
	{
		string game = this.gameWatcher.GameName;
		if (!this.gameWatcher.IsActive || game == null)
			return 0;

		DateTime now = DateTime.UtcNow;
		if (this.floorCache.Game != game || this.floorCache.Target != this.frameRateTarget || now - this.floorCache.At > TimeSpan.FromSeconds(30))
		{
			int floor = this.floorLearner.Analyse(game, this.frameRateTarget)?.FloorMhz ?? 0;
			if (floor != this.floorCache.Floor || this.floorCache.Game != game)
			{
				if (floor > 0)
					AeroLog.Write($"Learned CPU floor for {game}: {floor / 1000.0:0.0#} GHz");
				else if (this.floorCache.Game == game && this.floorCache.Floor > 0)
					AeroLog.Write($"Learned CPU floor for {game}: none needed any more");
			}

			this.floorCache = (game, this.frameRateTarget, now, floor);
			this.refreshCpuFloorStatus();
		}

		return this.floorCache.Floor;
	}

	private void refreshCpuFloorStatus()
	{
		AeroSettings s = AeroSettings.Default;
		List<string> games = [];
		if (this.gameWatcher.IsActive && this.gameWatcher.GameName is string running)
		{
			games.Add(running);
		}
		else
		{
			games.AddRange(s.Profiles[s.ActiveProfile].Apps.Where(this.floorLearner.Knows));
			if (games.Count == 0)
			{
				games.AddRange(this.sessionStore.ForProfile(this.ProfileName).Select(x => x.Game)
					.Where(this.floorLearner.Knows).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
			}
		}

		List<string> lines = [];
		List<string> known = [];
		foreach (string game in games)
		{
			CpuFloorResult r = this.floorLearner.Analyse(game, this.frameRateTarget);
			if (r == null)
				continue;

			known.Add(game);
			lines.Add(r.FloorMhz > 0
				? $"{game}: kept at {r.FloorMhz / 1000.0:0.0#} GHz or faster while the GPU has spare capacity ({r.Text}; {r.Minutes:F0} min learned)."
				: $"{game}: no floor needed so far ({r.Text}; {r.Minutes:F0} min learned).");
		}

		if (lines.Count == 0)
			lines.Add("Nothing learned yet for this profile's games. While you play, AeroCtl notes the frame rate at each CPU speed (only while the GPU has spare capacity, so the CPU is what sets the frame rate).");
		else if (!this.learnCpuFloor)
			lines.Insert(0, "Not used while unticked. Learned so far:");

		this.cpuFloorGames = known.ToArray();
		this.CpuFloorStatus = string.Join("\n", lines);
		this.OnPropertyChanged(nameof(this.CanForgetCpuFloor));
	}

	#endregion

	#region Game summary

	public static IReadOnlyList<LimitChoice> FrameRateTargetChoices { get; } =
	[
		new(0, "None"),
		new(30, "30 fps"),
		new(60, "60 fps"),
		new(75, "75 fps"),
		new(90, "90 fps"),
		new(100, "100 fps"),
		new(120, "120 fps"),
		new(144, "144 fps"),
		new(160, "160 fps"),
		new(165, "165 fps"),
		new(170, "170 fps"),
		new(175, "175 fps"),
		new(200, "200 fps"),
		new(240, "240 fps"),
		new(300, "300 fps"),
	];

	private int frameRateTarget;

	/// <summary>
	/// The frame rate this profile's games should reach (0 = none): the game summary shows how often it wasn't, and
	/// the learned CPU floor uses it.
	/// </summary>
	public int FrameRateTarget
	{
		get => this.frameRateTarget;
		set
		{
			bool changed = value != this.frameRateTarget;
			this.setLimit(ref this.frameRateTarget, value, s => s.FrameRateTarget = value);
			if (changed && !this.loading)
			{
				AeroLog.Write(value > 0 ? $"Frame rate target set to {value} fps" : "Frame rate target removed");
				this.floorCache = default;
				this.refreshCpuFloorStatus();
			}
		}
	}

	private readonly GameSessionStore sessionStore = new(Path.Combine(AeroSettings.Folder, "game-sessions.json"));
	private GameSessionRecorder session;

	/// <summary>
	/// The last few minutes of readings, for the live graph.
	/// </summary>
	public LiveHistory History { get; } = new(TimeSpan.FromMinutes(5));

	private void startSession()
	{
		this.session = this.gameWatcher.GameName is string game ? new GameSessionRecorder(game, this.ProfileName) : null;
	}

	/// <summary>
	/// Ends the session of the game that was running: keeps its summary (if it ran long enough) and saves what was
	/// learned. Call before switching away from the game's profile.
	/// </summary>
	private GameSession finishSession()
	{
		GameSessionRecorder r = this.session;
		this.session = null;
		this.floorLearner.Save();
		if (r == null)
			return null;

		GameSession s = r.Finish(this.frameRateTarget, this.memGameInForce, this.balancer.LearnedFloor);
		if (s == null)
			return null;

		this.sessionStore.Add(s);
		AeroLog.Write($"Game summary: {s.Game} ({s.Profile} profile), {duration(s)}, {describeFrames(s)}; {describeHeat(s)}; {describeCpu(s)}");
		this.refreshGameSummary();
		return s;
	}

	/// <summary>
	/// Adds this second to the live graph, the game's summary and what's learned about its CPU needs.
	/// </summary>
	private void recordSecond(ThrottleSample sample, FrameStats? frames, bool gaming, double cpuTemp, double gpuTemp)
	{
		int cpuCap = this.cpuLimiter.AppliedMhz is int cap && cap > 0 ? cap : 0;
		this.History.Add(new LiveSample(DateTime.UtcNow, cpuTemp, gpuTemp, sample.CpuClockMhz, cpuCap,
			sample.GpuSkipped ? null : sample.GpuClockMhz, frames?.Fps, gaming ? this.frameRateTarget : 0,
			sample.CpuPower, gpuTemp <= 0.0 ? 0.0 : sample.GpuSkipped ? null : sample.GpuPower, sample.SystemPower, !sample.OnBattery,
			this.cpuFrameMs, this.gpuFrameMs));

		if (!gaming || this.gameWatcher.GamePid is not int pid || this.gameWatcher.GameName is not string game)
			return;

		// Also when AeroCtl started while the game was already running.
		if (this.session == null || !string.Equals(this.session.Game, game, StringComparison.OrdinalIgnoreCase))
			this.startSession();

		List<long> times = this.frameRate.Running ? this.frameRate.TakeNewFrameTimes(pid) : [];
		bool fansFull = this.swFanController is { } fan && !double.IsNaN(fan.CurrentSpeed) && fan.CurrentSpeed >= 0.95;
		this.session?.Add(frames?.Fps, times, cpuTemp, gpuTemp, cpuCap, this.gpuThermalTarget, sample.IsGpuThermalThrottling, fansFull);

		// What the CPU speed does to the frame rate, while the GPU has spare capacity (so the CPU sets the frame rate).
		// Not in the first half minute (loading), nor in menus where the GPU hardly works.
		if (this.autoBalance && this.balancer.CpuLimited && frames?.Fps is double fps && this.session != null
		    && DateTime.UtcNow - this.session.StartUtc > TimeSpan.FromSeconds(30) && sample.GpuUtilization is >= 20.0)
			this.floorLearner.Add(game, cpuCap, fps);
	}

	private bool hasLastGame;
	private string lastGameTitle;
	private IReadOnlyList<string> lastGameLines = [];
	private IReadOnlyList<string> recentGames = [];

	/// <summary>
	/// Whether a game has been played with this profile.
	/// </summary>
	public bool HasLastGame => this.hasLastGame;

	public string LastGameTitle => this.lastGameTitle;

	public IReadOnlyList<string> LastGameLines => this.lastGameLines;

	/// <summary>
	/// The games before the last one (newest first).
	/// </summary>
	public IReadOnlyList<string> RecentGames => this.recentGames;

	public bool HasRecentGames => this.recentGames.Count > 0;

	private void refreshGameSummary()
	{
		List<GameSession> list = this.sessionStore.ForProfile(this.ProfileName).Take(8).ToList();
		this.hasLastGame = list.Count > 0;
		if (this.hasLastGame)
		{
			GameSession s = list[0];
			this.lastGameTitle = $"{s.Game} · {when(s.StartUtc)} · {duration(s)}";
			List<string> lines = [describeFrames(s), describeHeat(s), describeCpu(s)];
			List<string> extras = [];
			if (s.GpuMemoryMhz > 0)
				extras.Add($"GPU memory at {GpuMemoryLimiter.Label(s.GpuMemoryMhz)}");
			if (s.CpuFloorMhz > 0)
				extras.Add($"CPU kept at {s.CpuFloorMhz / 1000.0:0.0#} GHz or faster (learned)");
			if (extras.Count > 0)
				lines.Add(string.Join(" · ", extras));
			this.lastGameLines = lines;
		}
		else
		{
			this.lastGameTitle = null;
			this.lastGameLines = [];
		}

		this.recentGames = list.Skip(1).Select(s =>
			$"{when(s.StartUtc)} · {s.Game} · {duration(s)} · {s.AverageFps:F0} fps"
			+ (s.UnderTargetPercent is double u ? $" · {u:0.#}% under {s.TargetFps}" : "")
			+ $" · 1% low {s.OnePercentLowFps:F0}").ToList();

		this.OnPropertyChanged(nameof(this.HasLastGame));
		this.OnPropertyChanged(nameof(this.LastGameTitle));
		this.OnPropertyChanged(nameof(this.LastGameLines));
		this.OnPropertyChanged(nameof(this.RecentGames));
		this.OnPropertyChanged(nameof(this.HasRecentGames));
	}

	private static string when(DateTime utc)
	{
		DateTime local = utc.ToLocalTime();
		string day = local.Date == DateTime.Today ? "today"
			: local.Date == DateTime.Today.AddDays(-1) ? "yesterday"
			: local.ToString("ddd d MMM", CultureInfo.CurrentCulture);
		return $"{day} {local:HH:mm}";
	}

	private static string duration(GameSession s)
	{
		TimeSpan d = s.EndUtc - s.StartUtc;
		return d.TotalMinutes < 60.0 ? $"{Math.Max(1, (int)Math.Round(d.TotalMinutes))} min" : $"{(int)d.TotalHours} h {d.Minutes:00} min";
	}

	private static string describeFrames(GameSession s) =>
		$"{s.AverageFps:F0} fps average · 1% low {s.OnePercentLowFps:F0} fps"
		+ (s.UnderTargetPercent is double u ? $" · under {s.TargetFps} fps {u:0.#}% of the time" : "");

	private static string describeHeat(GameSession s)
	{
		string text = $"Hottest: CPU {s.MaxCpuTemp:F0} °C, GPU {s.MaxGpuTemp:F0} °C";
		if (s.GpuHeatLimitPercent >= 0.5)
			text += $" · GPU at NVIDIA's heat limit {s.GpuHeatLimitPercent:F0}% of the time";
		if (s.FansFullPercent >= 0.5)
			text += $" · fans at full {s.FansFullPercent:F0}% of the time";
		return text;
	}

	private static string describeCpu(GameSession s)
	{
		string text = s.CpuLimitedPercent < 0.5
			? "CPU never slowed"
			: $"CPU slowed {s.CpuLimitedPercent:F0}% of the time (mostly to {s.CpuLimitTypicalMhz / 1000.0:0.0} GHz, lowest {s.CpuLimitLowestMhz / 1000.0:0.0} GHz)";
		if (s.ThermalTargetPercent >= 0.5)
			text += $" · thermal target on {s.ThermalTargetPercent:F0}% of the time";
		return text;
	}

	/// <summary>
	/// A one-line summary for the "game mode off" notification.
	/// </summary>
	private static string shortSummary(GameSession s) =>
		s == null ? "" : $" {s.Game}: {s.AverageFps:F0} fps average" + (s.UnderTargetPercent is double u ? $", under {s.TargetFps} fps {u:0.#}% of the time" : "") + ".";

	#endregion
}
