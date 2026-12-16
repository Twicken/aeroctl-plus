using System;
using System.Collections.Generic;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// One reading for the live graph.
/// </summary>
/// <param name="TimeUtc">When it was taken.</param>
/// <param name="CpuTemp">CPU temperature (°C).</param>
/// <param name="GpuTemp">GPU temperature (°C, 0 while the GPU sleeps).</param>
/// <param name="CpuClockMhz">CPU speed.</param>
/// <param name="CpuCapMhz">CPU speed limit in force (0 = none).</param>
/// <param name="GpuClockMhz">GPU clock (null while it isn't read, e.g. GPU idle or asleep).</param>
/// <param name="Fps">The game's frame rate (null without a game).</param>
/// <param name="TargetFps">The profile's frame rate target (0 = none).</param>
/// <param name="CpuPower">CPU power (W).</param>
/// <param name="GpuPower">GPU power (W; 0 while it sleeps, null while it isn't read).</param>
/// <param name="TotalPower">The whole laptop's power (W).</param>
/// <param name="TotalEstimated">Whether the total is an estimate (plugged in) rather than measured (on battery).</param>
/// <param name="CpuFrameMs">How long the CPU (the game's busiest thread) works on each frame (ms, null without a game).</param>
/// <param name="GpuFrameMs">How long the GPU works on each frame (ms, null without a game).</param>
public readonly record struct LiveSample(
	DateTime TimeUtc,
	double CpuTemp,
	double GpuTemp,
	double? CpuClockMhz,
	int CpuCapMhz,
	double? GpuClockMhz,
	double? Fps,
	int TargetFps,
	double? CpuPower,
	double? GpuPower,
	double? TotalPower,
	bool TotalEstimated,
	double? CpuFrameMs = null,
	double? GpuFrameMs = null);

/// <summary>
/// The last few minutes of readings, for the live graph.
/// </summary>
public sealed class LiveHistory
{
	private readonly object sync = new();
	private readonly LiveSample[] ring;
	private int next, count;

	public LiveHistory(TimeSpan span)
	{
		this.Span = span;
		this.ring = new LiveSample[(int)span.TotalSeconds + 30];
	}

	/// <summary>
	/// How far back the graph goes.
	/// </summary>
	public TimeSpan Span { get; }

	/// <summary>
	/// Raised after each new reading.
	/// </summary>
	public event EventHandler Changed;

	public void Add(LiveSample sample)
	{
		lock (this.sync)
		{
			this.ring[this.next] = sample;
			this.next = (this.next + 1) % this.ring.Length;
			this.count = Math.Min(this.count + 1, this.ring.Length);
		}

		this.Changed?.Invoke(this, EventArgs.Empty);
	}

	/// <summary>
	/// The readings, oldest first.
	/// </summary>
	public List<LiveSample> Snapshot()
	{
		lock (this.sync)
		{
			List<LiveSample> list = new(this.count);
			int start = (this.next - this.count + this.ring.Length) % this.ring.Length;
			for (int i = 0; i < this.count; i++)
				list.Add(this.ring[(start + i) % this.ring.Length]);
			return list;
		}
	}
}
