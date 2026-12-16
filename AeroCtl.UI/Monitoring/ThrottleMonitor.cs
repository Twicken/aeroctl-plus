using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// What is currently holding the CPU back.
/// </summary>
public enum CpuLimit
{
	Unknown,

	/// <summary>Not limited.</summary>
	Ok,

	/// <summary>Firmware is holding the CPU below its maximum (power limit, current limit or thermal target).</summary>
	Limited,

	/// <summary>The CPU is at or near its maximum temperature.</summary>
	Thermal,
}

/// <summary>
/// What is currently holding the GPU back.
/// </summary>
public enum GpuLimit
{
	Unknown,

	/// <summary>GPU is idle or asleep.</summary>
	Idle,

	/// <summary>GPU is busy and running at full speed.</summary>
	FullSpeed,

	/// <summary>GPU is using all the power it's allowed. Normal under full load.</summary>
	PowerLimit,

	/// <summary>GPU is slowing down because it's too hot.</summary>
	Thermal,

	/// <summary>Hardware slowdown signal (overheating or power brake).</summary>
	HardwareSlowdown,

	/// <summary>
	/// The laptop has cut the GPU's power for a busy CPU (they share it). The driver reports this as a "thermal
	/// slowdown" together with its power cap, even with the GPU cool, so it isn't a heat problem.
	/// </summary>
	SharedWithCpu,
}

/// <summary>
/// One reading of CPU/GPU clocks, temperatures and limit reasons.
/// </summary>
public sealed record ThrottleSample
{
	public DateTime Time { get; init; }

	public double CpuTemperature { get; init; }
	public double? CpuClockMhz { get; init; }
	public double? CpuPerformanceLimit { get; init; }
	public double? CpuUtilization { get; init; }

	/// <summary>
	/// Use of the busiest logical core (%).
	/// </summary>
	public double? CpuBusiestCore { get; init; }
	public CpuLimit Cpu { get; init; }

	public double? GpuTemperature { get; init; }
	public double? GpuClockMhz { get; init; }

	/// <summary>
	/// GPU memory clock (MHz, as NVIDIA reports it: 6001 at full speed on the RTX 3070 Laptop).
	/// </summary>
	public double? GpuMemClockMhz { get; init; }

	public double? GpuPower { get; init; }
	public double? GpuPowerLimit { get; init; }
	public double? GpuUtilization { get; init; }
	public NvmlNative.ClockReasons GpuReasons { get; init; }
	public GpuLimit Gpu { get; init; }

	/// <summary>
	/// True when the NVIDIA GPU wasn't queried (so it can stay asleep).
	/// </summary>
	public bool GpuSkipped { get; init; }

	/// <summary>
	/// CPU package power (W), from Intel's own measurement.
	/// </summary>
	public double? CpuPower { get; init; }

	/// <summary>
	/// Whole laptop power (W): exact on battery, estimated when plugged in.
	/// </summary>
	public double? SystemPower { get; init; }

	/// <summary>
	/// Power going into the battery (W) when charging.
	/// </summary>
	public double? ChargePower { get; init; }

	/// <summary>
	/// Whether the laptop is running on battery.
	/// </summary>
	public bool OnBattery { get; init; }

	/// <summary>
	/// Aggressive thermal target on/off (null if not supported).
	/// </summary>
	public bool? ThermalTarget { get; init; }

	/// <summary>
	/// GPU boost/OC on/off (null if not supported).
	/// </summary>
	public bool? GpuBoost { get; init; }

	/// <summary>
	/// GPU undervolt clock offset added by AeroCtl (MHz), null if unknown.
	/// </summary>
	public int? GpuOffset { get; init; }

	/// <summary>
	/// Intel graphics use (%), from Windows' GPU counters.
	/// </summary>
	public double? IntelUtilization { get; init; }

	/// <summary>
	/// The game's frame rate over the last second, null if not gaming or not measured.
	/// </summary>
	public double? Fps { get; init; }

	/// <summary>
	/// The game's 1% low frame rate over the last 10 s, null if not measured.
	/// </summary>
	public double? FpsLow { get; init; }

	/// <summary>
	/// CPU limit AeroCtl has set (MHz), null if none.
	/// </summary>
	public int? CpuLimitMhz { get; init; }

	/// <summary>
	/// The frame-rate CPU saver's own limit (MHz), null if none.
	/// </summary>
	public int? CpuSaverMhz { get; init; }

	/// <summary>
	/// The game's busiest thread over the last second (%), null if unknown.
	/// </summary>
	public double? GameThreadBusy { get; init; }

	/// <summary>
	/// Whether auto balance had the CPU at full speed for a CPU-heavy moment.
	/// </summary>
	public bool CpuBoost { get; init; }

	public bool IsGpuThermalThrottling => this.Gpu is GpuLimit.Thermal or GpuLimit.HardwareSlowdown;

	/// <summary>
	/// CPU too hot, or slowed down while hot.
	/// </summary>
	public bool IsCpuWarning => this.Cpu == CpuLimit.Thermal || (this.Cpu == CpuLimit.Limited && this.CpuTemperature >= 88.0);
}

/// <summary>
/// Throttling statistics over the recent history window.
/// </summary>
public readonly record struct ThrottleStats(
	TimeSpan Window,
	int Samples,
	int CpuThermal,
	int CpuLimited,
	int GpuBusy,
	int GpuThermal,
	int GpuPowerLimit,
	int GpuHardwareSlowdown)
{
	public static double Percent(int count, int total) => total > 0 ? 100.0 * count / total : 0.0;
}

/// <summary>
/// Samples CPU and GPU limit reasons without any kernel driver:
/// CPU clocks and firmware limits come from Windows performance counters (via WMI),
/// GPU limit reasons, clocks and power come from NVIDIA's NVML library that ships with the driver.
/// </summary>
public sealed class ThrottleMonitor : IDisposable
{
	private const string CpuQuery =
		"SELECT Name, PercentProcessorPerformance, PercentPerformanceLimit, PercentProcessorUtility, ProcessorFrequency " +
		"FROM Win32_PerfFormattedData_Counters_ProcessorInformation";

	private readonly Queue<ThrottleSample> history = new();
	private ManagementObjectSearcher cpuSearcher;
	private bool cpuCountersFailed;

	private bool nvmlInitialized;
	private bool nvmlFailed;
	private DateTime nvmlRetryAt = DateTime.MinValue;
	private int gpuReadFailures;
	private IntPtr gpuHandle;

	/// <summary>
	/// CPU temperature (°C) at which the CPU is considered to be thermal throttling.
	/// The i7-10870H starts throttling at 100 °C; 95 °C leaves a little margin for sensor lag.
	/// </summary>
	public double CpuThermalLimit { get; set; } = 95.0;

	/// <summary>
	/// GPU temperature (°C) at which the GPU is considered to be slowing down because of heat. The RTX 3070 in the
	/// Aero 15 XC holds itself at 87 °C.
	/// </summary>
	public double GpuThermalLimit { get; set; } = 86.0;

	/// <summary>
	/// How far back the statistics go.
	/// </summary>
	public TimeSpan HistoryWindow { get; set; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Path of a CSV log file, or null to disable logging.
	/// </summary>
	public string LogPath { get; set; }

	/// <summary>
	/// Last error that happened while writing the log, if any.
	/// </summary>
	public string LogError { get; private set; }

	/// <summary>
	/// Whether NVIDIA GPU data is available.
	/// </summary>
	public bool GpuAvailable => this.nvmlInitialized;

	/// <summary>
	/// The most recent sample.
	/// </summary>
	public ThrottleSample Latest { get; private set; }

	/// <summary>
	/// Just the GPU's use (%), straight from the NVIDIA driver (quick: for checks between samples). Null when the
	/// driver isn't being asked (the GPU may be asleep).
	/// </summary>
	public double? QuickGpuUtilization()
	{
		if (!this.nvmlInitialized || this.gpuHandle == IntPtr.Zero)
			return null;

		try
		{
			return NvmlNative.DeviceGetUtilizationRates(this.gpuHandle, out NvmlNative.Utilization util) == NvmlNative.Success
				? util.Gpu
				: null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Takes a sample. Blocking (WMI and NVML calls), so call it from a background thread.
	/// </summary>
	/// <param name="cpuTemperature">Current CPU temperature (from the Aero WMI interface).</param>
	/// <param name="queryGpu">Whether to ask the NVIDIA driver for GPU data. Asking can wake up a sleeping GPU
	/// (costing battery), so only do it when the GPU is in use anyway.</param>
	public ThrottleSample Sample(double cpuTemperature, bool queryGpu = true, double gpuSensorTemperature = 0.0, GpuUsageSnapshot usage = null)
	{
		DateTime now = DateTime.Now;

		// CPU.
		double? cpuClock = null, cpuLimit = null, cpuUtil = null, busiestCore = null;
		if (!this.cpuCountersFailed)
		{
			try
			{
				this.cpuSearcher ??= new ManagementObjectSearcher(@"root\CIMV2", CpuQuery);
				using ManagementObjectCollection results = this.cpuSearcher.Get();
				foreach (ManagementBaseObject mo in results)
				{
					using (mo)
					{
						string name = mo["Name"] as string ?? "";
						if (name != "_Total")
						{
							// Individual logical cores ("0,5"): remember the busiest one (a game's main thread).
							if (!name.EndsWith("_Total", StringComparison.Ordinal))
							{
								double core = Math.Min(100.0, Convert.ToDouble(mo["PercentProcessorUtility"], CultureInfo.InvariantCulture));
								busiestCore = Math.Max(busiestCore ?? 0.0, core);
							}

							continue;
						}

						double perf = Convert.ToDouble(mo["PercentProcessorPerformance"], CultureInfo.InvariantCulture);
						double freq = Convert.ToDouble(mo["ProcessorFrequency"], CultureInfo.InvariantCulture);
						cpuLimit = Convert.ToDouble(mo["PercentPerformanceLimit"], CultureInfo.InvariantCulture);
						cpuUtil = Math.Min(100.0, Convert.ToDouble(mo["PercentProcessorUtility"], CultureInfo.InvariantCulture));
						if (freq > 0)
							cpuClock = freq * perf / 100.0;
					}
				}
			}
			catch (Exception)
			{
				// Counters not available on this system, don't try again.
				this.cpuCountersFailed = true;
			}
		}

		// The CPU's own power/heat limits don't show up in Windows' counters, so spot them from the clock: under heavy
		// load, running well below the top speed seen recently means something is holding it back.
		double peakClock = cpuClock ?? 0.0;
		foreach (ThrottleSample h in this.history)
			peakClock = Math.Max(peakClock, h.CpuClockMhz ?? 0.0);

		bool slowedDown = cpuUtil is >= 70.0 && cpuClock.HasValue && peakClock > 0.0 && cpuClock.Value < 0.82 * peakClock;

		CpuLimit cpu;
		if (cpuTemperature >= this.CpuThermalLimit)
			cpu = CpuLimit.Thermal;
		else if (cpuLimit is < 98.0 || slowedDown)
			cpu = CpuLimit.Limited;
		else if (cpuTemperature > 0 || cpuLimit.HasValue)
			cpu = CpuLimit.Ok;
		else
			cpu = CpuLimit.Unknown;

		// GPU.
		double? gpuTemp = null, gpuClock = null, gpuMemClock = null, gpuPower = null, gpuPowerLimit = null, gpuUtil = null;
		NvmlNative.ClockReasons reasons = NvmlNative.ClockReasons.None;
		GpuLimit gpu = GpuLimit.Unknown;

		if (queryGpu && this.ensureNvml())
		{
			try
			{
				if (NvmlNative.DeviceGetUtilizationRates(this.gpuHandle, out NvmlNative.Utilization util) == NvmlNative.Success)
					gpuUtil = util.Gpu;

				// After a display driver reset the driver's handle goes stale (some readings stop working): reconnect,
				// or auto balance would be steering blind for the rest of the session.
				if (gpuUtil != null)
					this.gpuReadFailures = 0;
				else
					this.gpuReadFailures++;

				if (NvmlNative.DeviceGetTemperature(this.gpuHandle, NvmlNative.TemperatureGpu, out uint temp) == NvmlNative.Success)
					gpuTemp = temp;
				if (NvmlNative.DeviceGetClockInfo(this.gpuHandle, NvmlNative.ClockGraphics, out uint mhz) == NvmlNative.Success)
					gpuClock = mhz;
				if (NvmlNative.DeviceGetClockInfo(this.gpuHandle, NvmlNative.ClockMem, out uint memMhz) == NvmlNative.Success)
					gpuMemClock = memMhz;
				if (NvmlNative.DeviceGetPowerUsage(this.gpuHandle, out uint mw) == NvmlNative.Success)
					gpuPower = mw / 1000.0;
				if (NvmlNative.DeviceGetEnforcedPowerLimit(this.gpuHandle, out uint limitMw) == NvmlNative.Success)
					gpuPowerLimit = limitMw / 1000.0;

				bool haveReasons = NvmlNative.DeviceGetClockReasons(this.gpuHandle, out reasons) == NvmlNative.Success;
				gpu = classifyGpu(haveReasons, reasons, gpuUtil);

				// A busy CPU (an app starting, a CPU-heavy moment) makes the laptop take power from the GPU: the driver
				// then flags a thermal slowdown together with its power cap, at any GPU temperature (seen from 35 °C).
				// Only call it heat when the GPU is actually warm; NVIDIA's own heat limit only reports the thermal
				// slowdown on its own.
				if (gpu == GpuLimit.Thermal && (reasons & NvmlNative.ClockReasons.SwPowerCap) != 0 &&
				    (reasons & NvmlNative.ClockReasons.HwThermalSlowdown) == 0 && gpuTemp < this.GpuThermalLimit - 11.0)
					gpu = GpuLimit.SharedWithCpu;

				// NVIDIA's own temperature target on this laptop is 87 °C: sitting there means it's slowing down to
				// stay there, whether or not the driver flags it.
				if (gpu is GpuLimit.FullSpeed or GpuLimit.PowerLimit && gpuTemp >= this.GpuThermalLimit)
					gpu = GpuLimit.Thermal;
			}
			catch (Exception)
			{
				gpu = GpuLimit.Unknown;
			}
		}

		if (this.gpuReadFailures >= 3)
		{
			// Reconnects on the next reading.
			this.gpuReadFailures = 0;
			this.ReleaseGpu();
		}

		ThrottleSample sample = new()
		{
			Time = now,
			CpuTemperature = cpuTemperature,
			CpuClockMhz = cpuClock,
			CpuPerformanceLimit = cpuLimit,
			CpuUtilization = cpuUtil,
			CpuBusiestCore = busiestCore,
			Cpu = cpu,
			GpuTemperature = gpuTemp,
			GpuClockMhz = gpuClock,
			GpuMemClockMhz = gpuMemClock,
			GpuPower = gpuPower,
			GpuPowerLimit = gpuPowerLimit,
			GpuUtilization = gpuUtil,
			GpuReasons = reasons,
			Gpu = gpu,
			GpuSkipped = !queryGpu,
		};

		if (!queryGpu && gpuSensorTemperature > 0.0)
		{
			sample = sample with
			{
				GpuTemperature = gpuSensorTemperature,
				GpuUtilization = usage?.Nvidia,
				Gpu = gpuSensorTemperature >= this.GpuThermalLimit ? GpuLimit.Thermal : GpuLimit.Unknown,
			};
		}

		if (usage != null)
			sample = sample with { IntelUtilization = usage.Intel };

		this.Latest = sample;

		this.history.Enqueue(sample);
		while (this.history.Count > 0 && now - this.history.Peek().Time > this.HistoryWindow)
			this.history.Dequeue();

		return sample;
	}

	private static GpuLimit classifyGpu(bool haveReasons, NvmlNative.ClockReasons reasons, double? utilization)
	{
		if (!haveReasons)
			return utilization is < 10.0 ? GpuLimit.Idle : GpuLimit.Unknown;

		if ((reasons & (NvmlNative.ClockReasons.SwThermalSlowdown | NvmlNative.ClockReasons.HwThermalSlowdown)) != 0)
			return GpuLimit.Thermal;

		if ((reasons & (NvmlNative.ClockReasons.HwSlowdown | NvmlNative.ClockReasons.HwPowerBrakeSlowdown)) != 0)
			return GpuLimit.HardwareSlowdown;

		// Only call it idle when the GPU really isn't doing much: the "GPU idle" flag also flickers on between frames
		// of a light game.
		if (utilization is < 10.0 || (utilization == null && (reasons & NvmlNative.ClockReasons.GpuIdle) != 0))
			return GpuLimit.Idle;

		if ((reasons & NvmlNative.ClockReasons.SwPowerCap) != 0)
			return GpuLimit.PowerLimit;

		return GpuLimit.FullSpeed;
	}

	private bool ensureNvml()
	{
		if (this.nvmlInitialized)
			return true;

		// Not there, or not working right now (e.g. mid driver reset): try again in a while.
		if (this.nvmlFailed && DateTime.UtcNow < this.nvmlRetryAt)
			return false;

		this.nvmlFailed = false;
		this.nvmlRetryAt = DateTime.UtcNow + TimeSpan.FromSeconds(30);

		try
		{
			if (NvmlNative.Init() != NvmlNative.Success)
			{
				this.nvmlFailed = true;
				return false;
			}

			this.nvmlInitialized = true;

			if (NvmlNative.DeviceGetCount(out uint count) != NvmlNative.Success || count == 0 ||
			    NvmlNative.DeviceGetHandleByIndex(0, out this.gpuHandle) != NvmlNative.Success)
			{
				NvmlNative.Shutdown();
				this.nvmlInitialized = false;
				this.nvmlFailed = true;
				return false;
			}

			return true;
		}
		catch (Exception)
		{
			// nvml.dll missing (no NVIDIA driver) or incompatible.
			this.nvmlInitialized = false;
			this.nvmlFailed = true;
			return false;
		}
	}

	/// <summary>
	/// Counts how often each kind of throttling happened within <see cref="HistoryWindow"/>.
	/// </summary>
	public ThrottleStats GetStats()
	{
		int samples = 0, cpuThermal = 0, cpuLimited = 0, gpuBusy = 0, gpuThermal = 0, gpuPower = 0, gpuHw = 0;

		foreach (ThrottleSample s in this.history)
		{
			samples++;

			if (s.Cpu == CpuLimit.Thermal)
				cpuThermal++;
			else if (s.Cpu == CpuLimit.Limited)
				cpuLimited++;

			switch (s.Gpu)
			{
				case GpuLimit.FullSpeed:
					gpuBusy++;
					break;
				case GpuLimit.PowerLimit:
				case GpuLimit.SharedWithCpu:
					gpuBusy++;
					gpuPower++;
					break;
				case GpuLimit.Thermal:
					gpuBusy++;
					gpuThermal++;
					break;
				case GpuLimit.HardwareSlowdown:
					gpuBusy++;
					gpuHw++;
					break;
			}
		}

		return new ThrottleStats(this.HistoryWindow, samples, cpuThermal, cpuLimited, gpuBusy, gpuThermal, gpuPower, gpuHw);
	}

	/// <summary>
	/// Appends a sample to the log file, if logging is on.
	/// </summary>
	private bool logHeaderChecked;

	public void WriteLog(ThrottleSample s)
	{
		string path = this.LogPath;
		if (string.IsNullOrEmpty(path))
			return;

		try
		{
			const string header = "time,cpu_temp_c,cpu_mhz,cpu_perf_limit_pct,cpu_util_pct,cpu_state,gpu_temp_c,gpu_mhz,gpu_power_w,gpu_power_limit_w,gpu_util_pct,gpu_reasons,gpu_state,cpu_power_w,laptop_power_w,charging_w,on_battery,busiest_core_pct,intel_gpu_pct,thermal_target,gpu_boost,gpu_offset_mhz,fps,fps_1pct_low,gpu_mem_mhz,cpu_limit_mhz,cpu_saver_mhz,game_thread_pct,cpu_boost";

			// A log from an older version has different columns: keep it under another name and start a new one.
			if (!this.logHeaderChecked)
			{
				this.logHeaderChecked = true;
				if (File.Exists(path))
				{
					string first;
					using (StreamReader reader = new(path))
						first = reader.ReadLine();
					if (first != header)
						File.Move(path, Path.Combine(Path.GetDirectoryName(path)!,
							$"{Path.GetFileNameWithoutExtension(path)}-{DateTime.Now:yyyyMMdd-HHmmss}.csv"));
				}
			}

			StringBuilder line = new();
			if (!File.Exists(path))
				line.AppendLine(header);

			CultureInfo ci = CultureInfo.InvariantCulture;
			line.Append(s.Time.ToString("yyyy-MM-dd HH:mm:ss", ci)).Append(',');
			line.Append(s.CpuTemperature.ToString("F0", ci)).Append(',');
			line.Append(s.CpuClockMhz?.ToString("F0", ci)).Append(',');
			line.Append(s.CpuPerformanceLimit?.ToString("F0", ci)).Append(',');
			line.Append(s.CpuUtilization?.ToString("F0", ci)).Append(',');
			line.Append(s.Cpu).Append(',');
			line.Append(s.GpuTemperature?.ToString("F0", ci)).Append(',');
			line.Append(s.GpuClockMhz?.ToString("F0", ci)).Append(',');
			line.Append(s.GpuPower?.ToString("F1", ci)).Append(',');
			line.Append(s.GpuPowerLimit?.ToString("F1", ci)).Append(',');
			line.Append(s.GpuUtilization?.ToString("F0", ci)).Append(',');
			line.Append("0x").Append(((ulong)s.GpuReasons).ToString("X", ci)).Append(',');
			line.Append(s.Gpu).Append(',');
			line.Append(s.CpuPower?.ToString("F1", ci)).Append(',');
			line.Append(s.SystemPower?.ToString("F1", ci)).Append(',');
			line.Append(s.ChargePower?.ToString("F1", ci)).Append(',');
			line.Append(s.OnBattery ? '1' : '0').Append(',');
			line.Append(s.CpuBusiestCore?.ToString("F0", ci)).Append(',');
			line.Append(s.IntelUtilization?.ToString("F0", ci)).Append(',');
			line.Append(s.ThermalTarget is bool t ? (t ? "1" : "0") : "").Append(',');
			line.Append(s.GpuBoost is bool b ? (b ? "1" : "0") : "").Append(',');
			line.Append(s.GpuOffset?.ToString(ci)).Append(',');
			line.Append(s.Fps?.ToString("F0", ci)).Append(',');
			line.Append(s.FpsLow?.ToString("F0", ci)).Append(',');
			line.Append(s.GpuSkipped ? null : s.GpuMemClockMhz?.ToString("F0", ci)).Append(',');
			line.Append(s.CpuLimitMhz?.ToString(ci)).Append(',');
			line.Append(s.CpuSaverMhz?.ToString(ci)).Append(',');
			line.Append(s.GameThreadBusy?.ToString("F0", ci)).Append(',');
			line.Append(s.CpuBoost ? '1' : '0').AppendLine();

			File.AppendAllText(path, line.ToString());
			this.LogError = null;
		}
		catch (Exception ex)
		{
			this.LogError = ex.Message;
		}
	}

	#region Text for the UI

	public static string DescribeCpu(ThrottleSample s)
	{
		if (s == null)
			return "-";

		StringBuilder str = new();
		str.Append(s.CpuTemperature.ToString("F0", CultureInfo.CurrentCulture)).Append(" °C");

		if (s.CpuUtilization.HasValue)
			str.Append(" · ").Append(s.CpuUtilization.Value.ToString("F0", CultureInfo.CurrentCulture)).Append('%');

		if (s.CpuClockMhz.HasValue)
			str.Append(" · ").Append((s.CpuClockMhz.Value / 1000.0).ToString("F1", CultureInfo.CurrentCulture)).Append(" GHz");

		str.Append(" – ");
		str.Append(s.Cpu switch
		{
			CpuLimit.Ok => "not throttling",
			CpuLimit.Limited when s.CpuPerformanceLimit is < 98.0 => $"held to {s.CpuPerformanceLimit:F0}% of full speed by a power or heat limit",
			CpuLimit.Limited when s.CpuTemperature >= 88.0 => "SLOWED DOWN – hot, close to its heat limit",
			CpuLimit.Limited => "slowed down by its power limit (normal under heavy load)",
			CpuLimit.Thermal => "THERMAL THROTTLING (too hot)",
			_ => "no data",
		});

		return str.ToString();
	}

	public static string DescribeGpu(ThrottleSample s)
	{
		if (s == null)
			return "-";

		CultureInfo ci = CultureInfo.CurrentCulture;

		if (s.GpuSkipped)
		{
			if (s.GpuTemperature is not > 0.0)
				return "asleep (saving power)";

			string use = s.GpuUtilization.HasValue ? $" · {s.GpuUtilization.Value.ToString("F0", ci)}%" : "";
			string state = s.Gpu == GpuLimit.Thermal ? "AT ITS HEAT LIMIT (slowing down)" : "awake";
			return $"{s.GpuTemperature.Value.ToString("F0", ci)} °C{use} – {state}";
		}

		if (s.Gpu == GpuLimit.Unknown && !s.GpuTemperature.HasValue)
			return "No NVIDIA data (driver's nvml.dll not found).";

		StringBuilder str = new();
		if (s.GpuTemperature.HasValue)
			str.Append(s.GpuTemperature.Value.ToString("F0", ci)).Append(" °C");
		if (s.GpuUtilization.HasValue)
			str.Append(" · ").Append(s.GpuUtilization.Value.ToString("F0", ci)).Append('%');
		if (s.GpuClockMhz.HasValue && s.Gpu != GpuLimit.Idle)
			str.Append(" · ").Append(s.GpuClockMhz.Value.ToString("F0", ci)).Append(" MHz");
		if (s.GpuPower.HasValue && s.Gpu != GpuLimit.Idle)
		{
			str.Append(" · ").Append(s.GpuPower.Value.ToString("F0", ci));
			if (s.GpuPowerLimit.HasValue)
				str.Append('/').Append(s.GpuPowerLimit.Value.ToString("F0", ci));
			str.Append(" W");
		}

		str.Append(" – ");
		str.Append(s.Gpu switch
		{
			GpuLimit.Idle => "idle",
			GpuLimit.FullSpeed => "full speed",
			GpuLimit.PowerLimit => "at its power limit (normal at full load)",
			GpuLimit.Thermal => "AT ITS HEAT LIMIT (slowing down)",
			GpuLimit.HardwareSlowdown => "HARDWARE SLOWDOWN (overheating or power brake)",
			GpuLimit.SharedWithCpu => "giving power to the CPU for a moment (they share it)",
			_ => "unknown",
		});

		return str.ToString();
	}

	public static string DescribeIntel(ThrottleSample s)
	{
		return s?.IntelUtilization is double v ? $"{v.ToString("F0", CultureInfo.CurrentCulture)}% busy" : "-";
	}

	public static string DescribeStats(ThrottleStats st)
	{
		if (st.Samples == 0)
			return "No data yet.";

		CultureInfo ci = CultureInfo.CurrentCulture;
		string minutes = st.Window.TotalMinutes.ToString("F0", ci);

		StringBuilder str = new();
		str.Append("Last ").Append(minutes).Append(" min – CPU: too hot ")
			.Append(ThrottleStats.Percent(st.CpuThermal, st.Samples).ToString("F0", ci)).Append("%, power-limited ")
			.Append(ThrottleStats.Percent(st.CpuLimited, st.Samples).ToString("F0", ci)).Append("% of the time.");

		if (st.GpuBusy > 0)
		{
			str.Append(" GPU (while busy): too hot ")
				.Append(ThrottleStats.Percent(st.GpuThermal + st.GpuHardwareSlowdown, st.GpuBusy).ToString("F0", ci)).Append("%, at power limit ")
				.Append(ThrottleStats.Percent(st.GpuPowerLimit, st.GpuBusy).ToString("F0", ci)).Append("%.");
		}
		else
		{
			str.Append(" GPU: not busy.");
		}

		return str.ToString();
	}

	#endregion

	/// <summary>
	/// Lets go of the NVIDIA driver so the GPU can go back to sleep.
	/// </summary>
	public void ReleaseGpu()
	{
		if (!this.nvmlInitialized)
			return;

		try
		{
			NvmlNative.Shutdown();
		}
		catch (Exception)
		{
			// Ignore.
		}

		this.nvmlInitialized = false;
	}

	public void Dispose()
	{
		if (this.nvmlInitialized)
		{
			try
			{
				NvmlNative.Shutdown();
			}
			catch (Exception)
			{
				// Ignore.
			}

			this.nvmlInitialized = false;
		}

		this.cpuSearcher?.Dispose();
		this.cpuSearcher = null;
	}
}
