using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// How busy a game's busiest thread is: the share of the time it was running, 100% when it never paused.
///
/// A game is held back by the CPU when one of its threads (usually the main or render thread) can't keep up. Windows
/// keeps moving that thread from core to core, so in the per-core counters a thread that's always busy can show as
/// about 50% on each of two cores; measured per thread it shows as 100%. Reads every process's threads in one system
/// call (well under a millisecond's work), keeps the game's, and compares their running time with the last readings.
/// </summary>
public sealed class GameThreadMonitor : IDisposable
{
	private const int systemProcessInformation = 5;
	private const uint statusInfoLengthMismatch = 0xC0000004;

	// SYSTEM_PROCESS_INFORMATION and SYSTEM_THREAD_INFORMATION on x64.
	private const int processNext = 0x00, processThreads = 0x04, processId = 0x50, processSize = 0x100;
	private const int threadKernel = 0x00, threadUser = 0x08, threadId = 0x30, threadSize = 0x50;

	private readonly Queue<(long Time, Dictionary<long, long> Cpu)> readings = new();
	private IntPtr buffer;
	private int bufferSize;
	private int pid;
	private bool failed;

	/// <summary>
	/// The busiest thread over the last half second or so (%), or null when unknown.
	/// </summary>
	public double? Busiest { get; private set; }

	/// <summary>
	/// The busiest thread over the last second or so (%), or null when unknown.
	/// </summary>
	public double? BusiestLastSecond { get; private set; }

	/// <summary>
	/// Takes a reading of the game's threads. Call a few times a second while it runs.
	/// </summary>
	public void Sample(int gamePid)
	{
		if (this.failed)
			return;

		if (gamePid != this.pid)
		{
			this.Reset();
			this.pid = gamePid;
		}

		Dictionary<long, long> cpu = this.readThreads(gamePid);
		long now = Stopwatch.GetTimestamp();
		if (cpu == null || cpu.Count == 0)
		{
			this.Busiest = null;
			this.BusiestLastSecond = null;
			return;
		}

		this.readings.Enqueue((now, cpu));
		while (this.readings.Count > 0 && now - this.readings.Peek().Time > 2 * Stopwatch.Frequency)
			this.readings.Dequeue();

		this.Busiest = this.busiestSince(now, cpu, 0.4);
		this.BusiestLastSecond = this.busiestSince(now, cpu, 0.9);
	}

	public void Reset()
	{
		this.readings.Clear();
		this.pid = 0;
		this.Busiest = null;
		this.BusiestLastSecond = null;
	}

	public void Dispose()
	{
		if (this.buffer != IntPtr.Zero)
		{
			Marshal.FreeHGlobal(this.buffer);
			this.buffer = IntPtr.Zero;
		}
	}

	/// <summary>
	/// The busiest thread between the newest reading and the latest one at least <paramref name="seconds"/> older.
	/// </summary>
	private double? busiestSince(long now, Dictionary<long, long> cpu, double seconds)
	{
		(long Time, Dictionary<long, long> Cpu)? older = null;
		foreach ((long Time, Dictionary<long, long> Cpu) r in this.readings)
		{
			if (now - r.Time >= seconds * Stopwatch.Frequency)
				older = r;
		}

		if (older is not { } o)
			return null;

		// Thread times are in 100 ns units.
		double wall = (now - o.Time) * 1e7 / Stopwatch.Frequency;
		long most = 0;
		foreach (KeyValuePair<long, long> t in cpu)
		{
			if (o.Cpu.TryGetValue(t.Key, out long before))
				most = Math.Max(most, t.Value - before);
		}

		return Math.Clamp(100.0 * most / wall, 0.0, 100.0);
	}

	private Dictionary<long, long> readThreads(int gamePid)
	{
		try
		{
			if (this.buffer == IntPtr.Zero)
			{
				this.bufferSize = 1 << 20;
				this.buffer = Marshal.AllocHGlobal(this.bufferSize);
			}

			uint status;
			for (int attempt = 0; ; attempt++)
			{
				status = NtQuerySystemInformation(systemProcessInformation, this.buffer, this.bufferSize, out int needed);
				if (status != statusInfoLengthMismatch || attempt >= 3)
					break;

				Marshal.FreeHGlobal(this.buffer);
				this.bufferSize = Math.Max(this.bufferSize * 2, needed + (256 << 10));
				this.buffer = Marshal.AllocHGlobal(this.bufferSize);
			}

			if (status != 0)
				return null;

			int offset = 0;
			for (; ; )
			{
				IntPtr p = this.buffer + offset;
				if (Marshal.ReadIntPtr(p, processId).ToInt64() == gamePid)
				{
					int count = Marshal.ReadInt32(p, processThreads);
					Dictionary<long, long> cpu = new(count);
					for (int n = 0; n < count; n++)
					{
						IntPtr t = p + processSize + n * threadSize;
						cpu[Marshal.ReadIntPtr(t, threadId).ToInt64()] = Marshal.ReadInt64(t, threadKernel) + Marshal.ReadInt64(t, threadUser);
					}

					return cpu;
				}

				int next = Marshal.ReadInt32(p, processNext);
				if (next == 0)
					return null;
				offset += next;
				if (offset >= this.bufferSize)
					return null;
			}
		}
		catch (Exception)
		{
			// Not available here: the per-core counters remain.
			this.failed = true;
			return null;
		}
	}

	[DllImport("ntdll.dll")]
	private static extern uint NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int length, out int returnLength);
}
