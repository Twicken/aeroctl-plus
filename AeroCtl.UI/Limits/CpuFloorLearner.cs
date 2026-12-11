using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AeroCtl.UI.Limits;

/// <summary>
/// What was learned about one game: seconds of play per CPU speed cap and frame rate.
/// </summary>
public sealed class CpuFloorData
{
	/// <summary>
	/// Seconds of play per CPU cap (MHz, in <see cref="CpuFloorLearner.BucketMhz"/> steps) and frame rate (fps, in
	/// 2 fps steps). Older seconds count less and less (see <see cref="CpuFloorLearner"/>).
	/// </summary>
	public Dictionary<int, Dictionary<int, double>> Seconds { get; set; } = new();
}

/// <summary>
/// What the learned data says about a game.
/// </summary>
/// <param name="FloorMhz">Don't slow the CPU below this while the GPU has spare capacity (0 = no floor needed).</param>
/// <param name="Minutes">Minutes of play learned from.</param>
/// <param name="ReferenceFps">The frame rate counted as "on target".</param>
/// <param name="Text">A short explanation.</param>
public sealed record CpuFloorResult(int FloorMhz, double Minutes, double ReferenceFps, string Text);

/// <summary>
/// Learns, per game, how slow the CPU can run before the frame rate drops, so auto balance doesn't trim it further
/// than that. In games where one CPU thread sets the frame rate (Rocket League at high frame rates), every bit of CPU
/// speed counts: on the Aero 15 XC, Rocket League held its frame rate with the CPU at 3.75 GHz or more and dropped
/// below 165 fps in about a quarter of the seconds below that.
///
/// Only seconds where the GPU had spare capacity count (then the CPU sets the frame rate; when the GPU is the
/// bottleneck, a low frame rate says nothing about the CPU). For each CPU cap it works out the share of seconds
/// below the frame rate target (or, without one, 93% of the game's usual frame rate), smooths that so a faster CPU is
/// never worse than a slower one, and picks the lowest speed where at most 5% of seconds are slow, as long as it has
/// actually seen the frame rate drop below that speed.
/// </summary>
public sealed class CpuFloorLearner
{
	public const int BucketMhz = 250;
	private const int fpsStep = 2;
	private const double slowShareLimit = 0.05;
	private const double dropShareMin = 0.10;
	private const double halveAbove = 4000.0; // seconds
	private const int maxFloor = 4500;

	private readonly string path;
	private readonly Dictionary<string, CpuFloorData> games;
	private bool dirty;

	public CpuFloorLearner(string path)
	{
		this.path = path;
		try
		{
			if (File.Exists(path))
			{
				Dictionary<string, CpuFloorData> loaded = JsonSerializer.Deserialize<Dictionary<string, CpuFloorData>>(File.ReadAllText(path));
				if (loaded != null)
					this.games = new Dictionary<string, CpuFloorData>(loaded, StringComparer.OrdinalIgnoreCase);
			}
		}
		catch (Exception)
		{
			// Start again.
		}

		this.games ??= new Dictionary<string, CpuFloorData>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Records a second of play with the GPU having spare capacity.
	/// </summary>
	/// <param name="game">The game's exe name.</param>
	/// <param name="cpuCapMhz">Auto balance's CPU cap (0 = none).</param>
	/// <param name="fps">The frame rate over that second.</param>
	public void Add(string game, int cpuCapMhz, double fps)
	{
		if (string.IsNullOrEmpty(game) || fps <= 0.0 || double.IsNaN(fps))
			return;

		if (!this.games.TryGetValue(game, out CpuFloorData data))
			this.games[game] = data = new CpuFloorData();

		int bucket = cpuCapMhz > 0 ? cpuCapMhz / BucketMhz * BucketMhz : 0;
		int bin = (int)Math.Min(fps, 1000.0) / fpsStep * fpsStep;
		if (!data.Seconds.TryGetValue(bucket, out Dictionary<int, double> bins))
			data.Seconds[bucket] = bins = new Dictionary<int, double>();
		bins[bin] = bins.GetValueOrDefault(bin) + 1.0;
		this.dirty = true;

		// Older play counts less, so the result follows changes (a new driver, a game update, a hotter room).
		if (data.Seconds.Values.Sum(b => b.Values.Sum()) > halveAbove)
		{
			foreach (Dictionary<int, double> b in data.Seconds.Values)
			{
				foreach (int k in b.Keys.ToList())
				{
					b[k] *= 0.5;
					if (b[k] < 0.25)
						b.Remove(k);
				}
			}
		}
	}

	/// <summary>
	/// Whether anything was learned about a game.
	/// </summary>
	public bool Knows(string game) => !string.IsNullOrEmpty(game) && this.games.ContainsKey(game);

	/// <summary>
	/// Forgets what was learned about a game.
	/// </summary>
	public void Forget(string game)
	{
		if (!string.IsNullOrEmpty(game) && this.games.Remove(game))
		{
			this.dirty = true;
			this.Save();
		}
	}

	/// <summary>
	/// The lowest CPU speed the game needs, from what was learned so far. Null if nothing was learned about it.
	/// </summary>
	/// <param name="game">The game's exe name.</param>
	/// <param name="targetFps">The profile's frame rate target (0 = use 93% of the game's usual frame rate).</param>
	public CpuFloorResult Analyse(string game, int targetFps)
	{
		if (string.IsNullOrEmpty(game) || !this.games.TryGetValue(game, out CpuFloorData data))
			return null;

		double all = data.Seconds.Values.Sum(b => b.Values.Sum());
		double minutes = all / 60.0;
		if (all < 1.0)
			return null;

		double reference = targetFps > 0 ? targetFps : 0.93 * median(data.Seconds.Values.SelectMany(b => b));
		if (reference <= 0.0)
			return new CpuFloorResult(0, minutes, 0.0, "still learning");

		// Seconds and slow seconds per CPU cap (only capped seconds: the uncapped ones include menus and loading).
		List<(int Cap, double N, double Slow)> caps = data.Seconds
			.Where(kv => kv.Key > 0)
			.Select(kv => (kv.Key, kv.Value.Values.Sum(), kv.Value.Where(b => b.Key + fpsStep <= reference).Sum(b => b.Value)))
			.Where(c => c.Item2 > 0.0)
			.OrderBy(c => c.Key)
			.ToList();

		double capped = caps.Sum(c => c.N);
		if (capped < 120.0)
			return new CpuFloorResult(0, minutes, reference, "still learning: auto balance hasn't slowed the CPU much yet");

		// Smooth: a faster CPU can't make the frame rate worse (pool neighbours that say otherwise).
		double[] fitted = fitNonIncreasing(caps.Select(c => c.Slow / c.N).ToArray(), caps.Select(c => c.N).ToArray());

		int first = Array.FindIndex(fitted, f => f <= slowShareLimit);
		if (first < 0)
			return new CpuFloorResult(0, minutes, reference, $"the frame rate is often below {reference:F0} fps whatever the CPU speed, so the CPU isn't what holds it back");

		double nBelow = caps.Take(first).Sum(c => c.N);
		double slowBelow = caps.Take(first).Sum(c => c.Slow);
		double nAbove = capped - nBelow;
		if (nBelow < 20.0 || slowBelow / nBelow < dropShareMin || nAbove < 60.0)
		{
			int lowest = caps.Where(c => c.N >= 20.0).Select(c => c.Cap).DefaultIfEmpty(caps[0].Cap).Min();
			return new CpuFloorResult(0, minutes, reference, $"no clear frame rate drop at lower CPU speeds, down to {lowest / 1000.0:0.0#} GHz");
		}

		int floor = Math.Min(caps[first].Cap, maxFloor);
		return new CpuFloorResult(floor, minutes, reference,
			$"below {floor / 1000.0:0.0#} GHz the frame rate was under {reference:F0} fps {100.0 * slowBelow / nBelow:F0}% of the time");
	}

	/// <summary>
	/// Writes what was learned to disk (if anything changed).
	/// </summary>
	public void Save()
	{
		if (!this.dirty)
			return;

		try
		{
			string tmp = this.path + ".tmp";
			File.WriteAllText(tmp, JsonSerializer.Serialize(this.games, new JsonSerializerOptions { WriteIndented = false }));
			File.Move(tmp, this.path, true);
			this.dirty = false;
		}
		catch (Exception)
		{
			// Try again next time.
		}
	}

	private static double median(IEnumerable<KeyValuePair<int, double>> bins)
	{
		List<KeyValuePair<int, double>> sorted = bins.GroupBy(b => b.Key)
			.Select(g => new KeyValuePair<int, double>(g.Key, g.Sum(x => x.Value)))
			.OrderBy(b => b.Key).ToList();
		double total = sorted.Sum(b => b.Value);
		double half = total / 2.0, run = 0.0;
		foreach (KeyValuePair<int, double> b in sorted)
		{
			run += b.Value;
			if (run >= half)
				return b.Key + fpsStep / 2.0;
		}

		return 0.0;
	}

	/// <summary>
	/// Weighted least-squares fit that never increases (pool adjacent violators).
	/// </summary>
	private static double[] fitNonIncreasing(double[] values, double[] weights)
	{
		List<(double Sum, double Weight, int Count)> blocks = new();
		for (int i = 0; i < values.Length; i++)
		{
			blocks.Add((values[i] * weights[i], weights[i], 1));
			while (blocks.Count >= 2)
			{
				(double s2, double w2, int c2) = blocks[^1];
				(double s1, double w1, int c1) = blocks[^2];
				if (s1 / w1 >= s2 / w2)
					break;
				blocks.RemoveAt(blocks.Count - 1);
				blocks[^1] = (s1 + s2, w1 + w2, c1 + c2);
			}
		}

		double[] fitted = new double[values.Length];
		int k = 0;
		foreach ((double s, double w, int c) in blocks)
		{
			for (int j = 0; j < c; j++)
				fitted[k++] = s / w;
		}

		return fitted;
	}
}
