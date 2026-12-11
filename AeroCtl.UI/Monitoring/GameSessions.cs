using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// How one game session went.
/// </summary>
public sealed class GameSession
{
	public string Game { get; set; }
	public string Profile { get; set; }
	public DateTime StartUtc { get; set; }
	public DateTime EndUtc { get; set; }

	/// <summary>
	/// Seconds in which the game drew frames.
	/// </summary>
	public int FrameSeconds { get; set; }

	public double AverageFps { get; set; }

	/// <summary>
	/// The frame rate of the slowest 1% of frames over the whole session.
	/// </summary>
	public double OnePercentLowFps { get; set; }

	/// <summary>
	/// The profile's frame rate target at the time (0 = none).
	/// </summary>
	public int TargetFps { get; set; }

	/// <summary>
	/// Share of seconds below the target (%), or null without a target.
	/// </summary>
	public double? UnderTargetPercent { get; set; }

	public double MaxCpuTemp { get; set; }
	public double MaxGpuTemp { get; set; }

	/// <summary>
	/// Share of the time the CPU had a speed limit (%), its most common value and its lowest (MHz).
	/// </summary>
	public double CpuLimitedPercent { get; set; }
	public int CpuLimitTypicalMhz { get; set; }
	public int CpuLimitLowestMhz { get; set; }

	public double ThermalTargetPercent { get; set; }

	/// <summary>
	/// Share of the time the GPU was at NVIDIA's own heat limit (%).
	/// </summary>
	public double GpuHeatLimitPercent { get; set; }

	public double FansFullPercent { get; set; }

	/// <summary>
	/// GPU memory speed cap during the game (MHz, 0 = full speed).
	/// </summary>
	public int GpuMemoryMhz { get; set; }

	/// <summary>
	/// The learned CPU floor in use at the end (MHz, 0 = none).
	/// </summary>
	public int CpuFloorMhz { get; set; }
}

/// <summary>
/// Adds up one game session second by second.
/// </summary>
public sealed class GameSessionRecorder
{
	// Frame times in 0.05 ms steps up to 250 ms (longer ones are pauses, loading or alt-tab, not frames).
	private const double binMs = 0.05;
	private const int bins = 5000;
	private const long maxFrameTicks = TimeSpan.TicksPerSecond / 4;

	private readonly int[] frameTimes = new int[bins];
	private readonly List<double> secondFps = new();
	private readonly Dictionary<int, int> cpuCaps = new();
	private long frames;
	private long frameTicks;
	private int seconds, cpuLimited, thermalTarget, gpuHeat, fansFull;
	private double maxCpu, maxGpu;

	public string Game { get; }
	public string Profile { get; set; }
	public DateTime StartUtc { get; } = DateTime.UtcNow;

	public GameSessionRecorder(string game, string profile)
	{
		this.Game = game;
		this.Profile = profile;
	}

	/// <summary>
	/// Adds one second of play.
	/// </summary>
	public void Add(double? fps, IReadOnlyList<long> newFrameTimes, double cpuTemp, double gpuTemp, int cpuCapMhz,
		bool thermalTargetOn, bool gpuAtHeatLimit, bool fansAtFull)
	{
		this.seconds++;
		if (fps is double f && f > 0.0)
			this.secondFps.Add(f);

		foreach (long t in newFrameTimes)
		{
			if (t <= 0 || t > maxFrameTicks)
				continue;
			this.frames++;
			this.frameTicks += t;
			int bin = (int)(t / (double)TimeSpan.TicksPerMillisecond / binMs);
			this.frameTimes[Math.Min(bin, bins - 1)]++;
		}

		if (cpuTemp > 0.0)
			this.maxCpu = Math.Max(this.maxCpu, cpuTemp);
		if (gpuTemp > 0.0)
			this.maxGpu = Math.Max(this.maxGpu, gpuTemp);

		if (cpuCapMhz > 0)
		{
			this.cpuLimited++;
			int key = cpuCapMhz / 100 * 100;
			this.cpuCaps[key] = this.cpuCaps.GetValueOrDefault(key) + 1;
		}

		if (thermalTargetOn)
			this.thermalTarget++;
		if (gpuAtHeatLimit)
			this.gpuHeat++;
		if (fansAtFull)
			this.fansFull++;
	}

	/// <summary>
	/// The session so far, or null if the game drew frames for less than a minute.
	/// </summary>
	public GameSession Finish(int targetFps, int gpuMemoryMhz, int cpuFloorMhz)
	{
		if (this.secondFps.Count < 60 || this.frames < 100)
			return null;

		double pct(int n) => this.seconds > 0 ? 100.0 * n / this.seconds : 0.0;

		// 1% low: the frame rate at the frame time that 99% of frames beat.
		long need = (long)Math.Ceiling(this.frames * 0.99), run = 0;
		double p99Ms = bins * binMs;
		for (int i = 0; i < bins; i++)
		{
			run += this.frameTimes[i];
			if (run >= need)
			{
				p99Ms = (i + 1) * binMs;
				break;
			}
		}

		return new GameSession
		{
			Game = this.Game,
			Profile = this.Profile,
			StartUtc = this.StartUtc,
			EndUtc = DateTime.UtcNow,
			FrameSeconds = this.secondFps.Count,
			AverageFps = this.frameTicks > 0 ? this.frames * (double)TimeSpan.TicksPerSecond / this.frameTicks : this.secondFps.Average(),
			OnePercentLowFps = 1000.0 / p99Ms,
			TargetFps = targetFps,
			UnderTargetPercent = targetFps > 0 ? 100.0 * this.secondFps.Count(f => f < targetFps) / this.secondFps.Count : null,
			MaxCpuTemp = this.maxCpu,
			MaxGpuTemp = this.maxGpu,
			CpuLimitedPercent = pct(this.cpuLimited),
			CpuLimitTypicalMhz = this.cpuCaps.Count > 0 ? this.cpuCaps.MaxBy(kv => kv.Value).Key : 0,
			CpuLimitLowestMhz = this.cpuCaps.Count > 0 ? this.cpuCaps.Keys.Min() : 0,
			ThermalTargetPercent = pct(this.thermalTarget),
			GpuHeatLimitPercent = pct(this.gpuHeat),
			FansFullPercent = pct(this.fansFull),
			GpuMemoryMhz = gpuMemoryMhz,
			CpuFloorMhz = cpuFloorMhz,
		};
	}
}

/// <summary>
/// The last game sessions, kept in a file next to the settings.
/// </summary>
public sealed class GameSessionStore
{
	private const int keep = 200;
	private readonly string path;
	private readonly List<GameSession> sessions = new();

	public GameSessionStore(string path)
	{
		this.path = path;
		try
		{
			if (File.Exists(path))
				this.sessions = JsonSerializer.Deserialize<List<GameSession>>(File.ReadAllText(path)) ?? new();
		}
		catch (Exception)
		{
			this.sessions = new();
		}
	}

	/// <summary>
	/// Sessions, oldest first.
	/// </summary>
	public IReadOnlyList<GameSession> All => this.sessions;

	public void Add(GameSession session)
	{
		this.sessions.Add(session);
		if (this.sessions.Count > keep)
			this.sessions.RemoveRange(0, this.sessions.Count - keep);

		try
		{
			string tmp = this.path + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(this.sessions, new JsonSerializerOptions { WriteIndented = true }));
			File.Move(tmp, this.path, true);
		}
		catch (Exception)
		{
			// Kept in memory; written with the next session.
		}
	}

	/// <summary>
	/// The newest sessions played with a profile, newest first.
	/// </summary>
	public IEnumerable<GameSession> ForProfile(string profile) =>
		Enumerable.Reverse(this.sessions).Where(s => string.Equals(s.Profile, profile, StringComparison.OrdinalIgnoreCase));
}
