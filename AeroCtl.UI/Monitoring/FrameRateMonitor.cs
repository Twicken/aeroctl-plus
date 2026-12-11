using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// Frame rate over the last second, the "1% low" (the frame rate of the slowest 1% of frames over the last 10 s) and
/// the slowest single frame in that time.
/// </summary>
public readonly record struct FrameStats(double Fps, double OnePercentLow, double SlowestFrameMs);

/// <summary>
/// Measures a game's frame rate from the graphics events Windows itself records (Event Tracing for Windows), the same
/// source PresentMon, CapFrameX and NVIDIA FrameView use. Nothing is injected into the game, so it works whichever
/// monitor the game is on and doesn't upset anti-cheat. Covers DirectX 9–12 games, and Vulkan/OpenGL games the NVIDIA
/// driver presents through DXGI. Needs administrator rights (AeroCtl has them).
/// </summary>
public sealed class FrameRateMonitor : IDisposable
{
	private const string sessionName = "AeroCtl Frame Rate";

	// Microsoft-Windows-DXGI: Present_Start = 42, Present_Stop = 43 (DirectX 10–12, and Vulkan/OpenGL through DXGI).
	private static readonly Guid dxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");

	// Microsoft-Windows-D3D9: Present_Start = 1, Present_Stop = 2.
	private static readonly Guid d3d9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");

	// Both providers log their present events with these keywords (analytic channel + "Events").
	private const ulong presentKeywords = 0x8000000000000002;

	private static readonly long keepTicks = TimeSpan.FromSeconds(10).Ticks;

	// Offsets in the native structures (x64, checked against the Windows SDK headers).
	private const int propertiesSize = 120;
	private const int nameSpace = 2048;
	private const int logFileSize = 448;
	private const int recordThreadId = 8, recordProcessId = 12, recordTimeStamp = 16, recordProvider = 24, recordEventId = 40;

	private readonly object sync = new();
	private readonly Dictionary<int, Queue<long>> presents = new();
	private readonly Dictionary<int, (long Start, long Stop)> threads = new();
	private readonly Dictionary<int, long> taken = new(); // Per process: the newest frame already handed out by TakeNewFrameTimes.
	private readonly EventRecordCallback callback;
	private readonly long dxgiLo, dxgiHi, d3d9Lo, d3d9Hi;

	private IntPtr properties;
	private IntPtr loggerName;
	private IntPtr logFile;
	private ulong sessionHandle;
	private ulong traceHandle;
	private Thread thread;

	public FrameRateMonitor()
	{
		this.callback = this.onEvent;
		(this.dxgiLo, this.dxgiHi) = split(dxgiProvider);
		(this.d3d9Lo, this.d3d9Hi) = split(d3d9Provider);
	}

	/// <summary>
	/// Whether frames are being counted.
	/// </summary>
	public bool Running => this.thread != null;

	/// <summary>
	/// Why counting couldn't start, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Starts counting frames (all programs; pick one with <see cref="GetStats"/>).
	/// </summary>
	public void Start()
	{
		if (this.thread != null)
			return;

		try
		{
			this.properties = Marshal.AllocHGlobal(propertiesSize + 2 * nameSpace);
			Guid sessionGuid = Guid.NewGuid();

			this.initProperties(sessionGuid, forStop: false);
			uint err = StartTrace(out this.sessionHandle, sessionName, this.properties);
			if (err == errorAlreadyExists)
			{
				// Left over from an earlier run that didn't close properly.
				this.initProperties(sessionGuid, forStop: true);
				ControlTrace(0, sessionName, this.properties, eventTraceControlStop);
				this.initProperties(sessionGuid, forStop: false);
				err = StartTrace(out this.sessionHandle, sessionName, this.properties);
			}

			if (err != 0)
			{
				this.sessionHandle = 0;
				throw new Win32Exception((int)err);
			}

			Guid dxgi = dxgiProvider, d3d9 = d3d9Provider;
			err = EnableTraceEx2(this.sessionHandle, ref dxgi, eventControlCodeEnableProvider, traceLevelInformation,
				presentKeywords, presentKeywords, 0, IntPtr.Zero);
			if (err != 0)
				throw new Win32Exception((int)err);

			// DirectX 9 is optional (older games only).
			EnableTraceEx2(this.sessionHandle, ref d3d9, eventControlCodeEnableProvider, traceLevelInformation,
				presentKeywords, presentKeywords, 0, IntPtr.Zero);

			this.loggerName = Marshal.StringToHGlobalUni(sessionName);
			this.logFile = Marshal.AllocHGlobal(logFileSize);
			Marshal.Copy(new byte[logFileSize], 0, this.logFile, logFileSize);
			Marshal.WriteIntPtr(this.logFile, 8, this.loggerName); // LoggerName
			Marshal.WriteInt32(this.logFile, 28, processTraceModeRealTime | processTraceModeEventRecord); // ProcessTraceMode
			Marshal.WriteIntPtr(this.logFile, 424, Marshal.GetFunctionPointerForDelegate(this.callback)); // EventRecordCallback

			this.traceHandle = OpenTrace(this.logFile);
			if (this.traceHandle == invalidTraceHandle)
			{
				int last = Marshal.GetLastWin32Error();
				this.traceHandle = 0;
				throw new Win32Exception(last);
			}

			ulong handle = this.traceHandle;
			this.thread = new Thread(() => ProcessTrace([handle], 1, IntPtr.Zero, IntPtr.Zero))
			{
				IsBackground = true,
				Name = "AeroCtl frame rate",
			};
			this.thread.Start();
			this.Error = null;
		}
		catch (Exception ex)
		{
			this.Error = ex.Message;
			this.Stop();
		}
	}

	/// <summary>
	/// Stops counting and forgets what was counted.
	/// </summary>
	public void Stop()
	{
		if (this.sessionHandle != 0 && this.properties != IntPtr.Zero)
		{
			this.initProperties(Guid.Empty, forStop: true);
			ControlTrace(this.sessionHandle, null, this.properties, eventTraceControlStop);
		}

		this.sessionHandle = 0;

		if (this.traceHandle != 0)
			CloseTrace(this.traceHandle);

		this.traceHandle = 0;

		Thread t = this.thread;
		this.thread = null;
		bool finished = t == null || t.Join(TimeSpan.FromSeconds(3));

		// Only free what the trace thread might still be using once it has finished.
		if (finished)
		{
			free(ref this.logFile);
			free(ref this.loggerName);
		}

		free(ref this.properties);

		lock (this.sync)
		{
			this.presents.Clear();
			this.threads.Clear();
		}
	}

	/// <summary>
	/// Frame statistics for a process, or null if it hasn't presented a frame in the last couple of seconds.
	/// </summary>
	public FrameStats? GetStats(int processId)
	{
		long now = DateTime.UtcNow.ToFileTimeUtc();
		long[] times;

		lock (this.sync)
		{
			// Forget programs that stopped drawing.
			List<int> gone = null;
			foreach (KeyValuePair<int, Queue<long>> p in this.presents)
			{
				if (p.Value.Count == 0 || now - last(p.Value) > keepTicks)
					(gone ??= []).Add(p.Key);
			}

			if (gone != null)
			{
				foreach (int pid in gone)
				{
					this.presents.Remove(pid);
					this.taken.Remove(pid);
				}
				if (this.threads.Count > 1000)
					this.threads.Clear();
			}

			if (!this.presents.TryGetValue(processId, out Queue<long> q))
				return null;
			times = q.ToArray();
		}

		// Events arrive up to a second late (Windows delivers them in batches).
		long newest = times[^1];
		if (times.Length < 3 || now - newest > TimeSpan.FromSeconds(2.5).Ticks)
			return null;

		// Frame rate: frames in the second up to the newest one.
		int first = times.Length - 1;
		while (first > 0 && newest - times[first - 1] <= TimeSpan.TicksPerSecond)
			first--;
		double fps;
		if (times.Length - 1 - first >= 2)
			fps = (times.Length - 1 - first) * (double)TimeSpan.TicksPerSecond / (newest - times[first]);
		else
			fps = TimeSpan.TicksPerSecond / (double)Math.Max(1, newest - times[^2]);

		// Slowest frames over the last 10 s.
		long[] gaps = new long[times.Length - 1];
		for (int n = 1; n < times.Length; n++)
			gaps[n - 1] = times[n] - times[n - 1];
		Array.Sort(gaps);
		long p99 = gaps[Math.Clamp((int)Math.Ceiling(gaps.Length * 0.99) - 1, 0, gaps.Length - 1)];
		double low = TimeSpan.TicksPerSecond / (double)Math.Max(1, p99);
		double slowest = gaps[^1] / (double)TimeSpan.TicksPerMillisecond;

		return new FrameStats(fps, Math.Min(low, fps), slowest);
	}

	/// <summary>
	/// How long each of the process's frames took (in 100 ns ticks) since the last call, for whole-session statistics
	/// such as the 1% low of a game.
	/// </summary>
	public List<long> TakeNewFrameTimes(int processId)
	{
		List<long> times = new();
		lock (this.sync)
		{
			if (!this.presents.TryGetValue(processId, out Queue<long> q) || q.Count < 2)
				return times;

			this.taken.TryGetValue(processId, out long mark);
			long previous = 0;
			foreach (long t in q)
			{
				if (previous != 0 && t > mark && t > previous)
					times.Add(t - previous);
				previous = t;
			}

			this.taken[processId] = previous;
		}

		return times;
	}

	/// <summary>
	/// Processes that presented frames in the last few seconds (for diagnostics).
	/// </summary>
	public IReadOnlyList<int> ProcessesDrawing()
	{
		long now = DateTime.UtcNow.ToFileTimeUtc();
		List<int> list = [];
		lock (this.sync)
		{
			foreach (KeyValuePair<int, Queue<long>> p in this.presents)
			{
				if (p.Value.Count > 0 && now - last(p.Value) <= TimeSpan.FromSeconds(2.5).Ticks)
					list.Add(p.Key);
			}
		}

		return list;
	}

	public void Dispose() => this.Stop();

	private void onEvent(IntPtr record)
	{
		try
		{
			long lo = Marshal.ReadInt64(record, recordProvider);
			long hi = Marshal.ReadInt64(record, recordProvider + 8);
			int id = (ushort)Marshal.ReadInt16(record, recordEventId);

			bool start, stop;
			if (lo == this.dxgiLo && hi == this.dxgiHi)
			{
				start = id == 42;
				stop = id == 43;
			}
			else if (lo == this.d3d9Lo && hi == this.d3d9Hi)
			{
				start = id == 1;
				stop = id == 2;
			}
			else
			{
				return;
			}

			if (!start && !stop)
				return;

			int tid = Marshal.ReadInt32(record, recordThreadId);
			long ts = Marshal.ReadInt64(record, recordTimeStamp);

			lock (this.sync)
			{
				this.threads.TryGetValue(tid, out (long Start, long Stop) t);
				if (stop)
				{
					this.threads[tid] = (t.Start, ts);
					return;
				}

				// A present inside another present on the same thread (e.g. one API on top of another) is one frame.
				bool nested = t.Start > t.Stop && ts - t.Start < TimeSpan.TicksPerSecond / 20;
				this.threads[tid] = (ts, t.Stop);
				if (nested)
					return;

				int pid = Marshal.ReadInt32(record, recordProcessId);
				if (!this.presents.TryGetValue(pid, out Queue<long> q))
					this.presents[pid] = q = new Queue<long>();
				q.Enqueue(ts);
				while (q.Count > 0 && ts - q.Peek() > keepTicks)
					q.Dequeue();
			}
		}
		catch
		{
			// Never let anything escape into Windows' event delivery thread.
		}
	}

	private void initProperties(Guid sessionGuid, bool forStop)
	{
		int size = propertiesSize + 2 * nameSpace;
		Marshal.Copy(new byte[size], 0, this.properties, size);
		Marshal.WriteInt32(this.properties, 0, size); // Wnode.BufferSize
		Marshal.StructureToPtr(sessionGuid, this.properties + 24, false); // Wnode.Guid
		Marshal.WriteInt32(this.properties, 40, 1); // Wnode.ClientContext: high-resolution timestamps
		Marshal.WriteInt32(this.properties, 44, wnodeFlagTracedGuid); // Wnode.Flags
		Marshal.WriteInt32(this.properties, 48, 64); // BufferSize (KB)
		Marshal.WriteInt32(this.properties, 52, 4); // MinimumBuffers
		Marshal.WriteInt32(this.properties, 56, 32); // MaximumBuffers
		Marshal.WriteInt32(this.properties, 64, eventTraceRealTimeMode); // LogFileMode
		Marshal.WriteInt32(this.properties, 68, 1); // FlushTimer (s)
		Marshal.WriteInt32(this.properties, 116, propertiesSize); // LoggerNameOffset
		if (forStop)
			Marshal.WriteInt32(this.properties, 112, propertiesSize + nameSpace); // LogFileNameOffset
	}

	private static long last(Queue<long> q)
	{
		long v = 0;
		foreach (long t in q)
			v = t;
		return v;
	}

	private static (long, long) split(Guid g)
	{
		byte[] b = g.ToByteArray();
		return (BitConverter.ToInt64(b, 0), BitConverter.ToInt64(b, 8));
	}

	private static void free(ref IntPtr p)
	{
		if (p != IntPtr.Zero)
			Marshal.FreeHGlobal(p);
		p = IntPtr.Zero;
	}

	private const uint errorAlreadyExists = 183;
	private const uint eventTraceControlStop = 1;
	private const uint eventControlCodeEnableProvider = 1;
	private const byte traceLevelInformation = 4;
	private const int wnodeFlagTracedGuid = 0x00020000;
	private const int eventTraceRealTimeMode = 0x00000100;
	private const int processTraceModeRealTime = 0x00000100;
	private const int processTraceModeEventRecord = 0x10000000;
	private const ulong invalidTraceHandle = ulong.MaxValue;

	[UnmanagedFunctionPointer(CallingConvention.Winapi)]
	private delegate void EventRecordCallback(IntPtr eventRecord);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")]
	private static extern uint StartTrace(out ulong sessionHandle, string sessionName, IntPtr properties);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")]
	private static extern uint ControlTrace(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

	[DllImport("advapi32.dll")]
	private static extern uint EnableTraceEx2(ulong sessionHandle, ref Guid providerId, uint controlCode, byte level,
		ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

	[DllImport("advapi32.dll", SetLastError = true, EntryPoint = "OpenTraceW")]
	private static extern ulong OpenTrace(IntPtr logFile);

	[DllImport("advapi32.dll")]
	private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

	[DllImport("advapi32.dll")]
	private static extern uint CloseTrace(ulong traceHandle);
}
