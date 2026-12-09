using System;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// Reads the CPU package power from Windows' built-in "Energy Meter" counters, which come from Intel's own power
/// measurement (RAPL). No driver needed.
/// </summary>
public sealed class CpuPowerReader : IDisposable
{
	private const string counterPath = @"\Energy Meter(RAPL_Package0_PKG)\Power";
	private const uint formatDouble = 0x00000200;

	private IntPtr query;
	private IntPtr counter;
	private bool failed;

	/// <summary>
	/// Current CPU package power in watts, or null if not available. Call about once a second (the first call only
	/// starts the measurement).
	/// </summary>
	public double? Read()
	{
		if (this.failed)
			return null;

		try
		{
			if (this.query == IntPtr.Zero)
			{
				if (PdhOpenQuery(null, IntPtr.Zero, out this.query) != 0 ||
				    PdhAddEnglishCounter(this.query, counterPath, IntPtr.Zero, out this.counter) != 0)
				{
					this.failed = true;
					return null;
				}

				PdhCollectQueryData(this.query);
				return null;
			}

			if (PdhCollectQueryData(this.query) != 0)
				return null;

			if (PdhGetFormattedCounterValue(this.counter, formatDouble, out _, out CounterValue value) != 0 || value.Status != 0)
				return null;

			// The counter is in milliwatts.
			return value.Double / 1000.0;
		}
		catch (Exception)
		{
			this.failed = true;
			return null;
		}
	}

	[StructLayout(LayoutKind.Explicit)]
	private struct CounterValue
	{
		[FieldOffset(0)] public uint Status;
		[FieldOffset(8)] public double Double;
	}

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern uint PdhOpenQuery(string dataSource, IntPtr userData, out IntPtr query);

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern uint PdhAddEnglishCounter(IntPtr query, string counterPath, IntPtr userData, out IntPtr counter);

	[DllImport("pdh.dll")]
	private static extern uint PdhCollectQueryData(IntPtr query);

	[DllImport("pdh.dll")]
	private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);

	[DllImport("pdh.dll")]
	private static extern uint PdhCloseQuery(IntPtr query);

	public void Dispose()
	{
		if (this.query != IntPtr.Zero)
		{
			PdhCloseQuery(this.query);
			this.query = IntPtr.Zero;
		}
	}
}
