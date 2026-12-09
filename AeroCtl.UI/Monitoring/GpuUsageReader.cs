using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// Which graphics chip something runs on.
/// </summary>
public enum GpuKind
{
	Other,
	Nvidia,
	Intel,
}

/// <summary>
/// GPU use of one process, per graphics chip (3D engine, %).
/// </summary>
public readonly record struct ProcessGpuUse(double Nvidia, double Intel, double Other)
{
	public double Total => Math.Max(this.Nvidia, Math.Max(this.Intel, this.Other));

	/// <summary>
	/// The chip doing most of the work.
	/// </summary>
	public GpuKind Main => this.Nvidia >= this.Intel && this.Nvidia >= this.Other ? GpuKind.Nvidia
		: this.Intel >= this.Other ? GpuKind.Intel
		: GpuKind.Other;
}

/// <summary>
/// One reading of GPU use.
/// </summary>
public sealed class GpuUsageSnapshot
{
	/// <summary>
	/// Busiest engine of the NVIDIA GPU (like Task Manager's GPU %), or null if not seen.
	/// </summary>
	public double? Nvidia { get; init; }

	/// <summary>
	/// Busiest engine of the Intel GPU, or null if not seen.
	/// </summary>
	public double? Intel { get; init; }

	/// <summary>
	/// 3D engine use per process ID.
	/// </summary>
	public IReadOnlyDictionary<int, ProcessGpuUse> Processes { get; init; } = new Dictionary<int, ProcessGpuUse>();

	public static GpuUsageSnapshot Empty { get; } = new();
}

/// <summary>
/// Reads GPU use from Windows' own GPU performance counters (the ones Task Manager shows). This doesn't involve the
/// NVIDIA driver, so it never wakes a sleeping GPU.
/// </summary>
public sealed class GpuUsageReader
{
	private const string query = "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine";

	private static readonly Regex nameRegex = new(
		@"^pid_(?<pid>\d+)_luid_0x(?<hi>[0-9A-Fa-f]+)_0x(?<lo>[0-9A-Fa-f]+)_phys_(?<phys>\d+)_eng_(?<eng>\d+)_engtype_(?<type>.+)$",
		RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private readonly object sync = new();
	private Dictionary<long, GpuKind> adapters;
	private DateTime adaptersRead = DateTime.MinValue;
	private GpuUsageSnapshot last = GpuUsageSnapshot.Empty;
	private DateTime lastRead = DateTime.MinValue;

	public static GpuUsageReader Shared { get; } = new();

	/// <summary>
	/// Reads current GPU use. Results are reused for up to <paramref name="maxAge"/>. Blocking (WMI), call from a
	/// background thread.
	/// </summary>
	public GpuUsageSnapshot Read(TimeSpan maxAge)
	{
		lock (this.sync)
		{
			DateTime now = DateTime.UtcNow;
			if (now - this.lastRead < maxAge)
				return this.last;

			this.lastRead = now;

			// Adapter IDs change on reboot and when the GPU driver restarts; refresh them now and then.
			if (this.adapters == null || now - this.adaptersRead > TimeSpan.FromMinutes(2))
			{
				this.adapters = readAdapters();
				this.adaptersRead = now;
			}

			try
			{
				this.last = this.readCounters();
			}
			catch (Exception)
			{
				this.last = GpuUsageSnapshot.Empty;
			}

			return this.last;
		}
	}

	private GpuUsageSnapshot readCounters()
	{
		Dictionary<(long luid, string engine), double> engineSums = new();
		Dictionary<int, (double nv, double intel, double other)> processes = new();
		Dictionary<(int pid, long luid, string engine), double> processEngines = new();

		using ManagementObjectSearcher searcher = new(@"root\CIMV2", query);
		using ManagementObjectCollection results = searcher.Get();

		foreach (ManagementBaseObject mo in results)
		{
			using (mo)
			{
				if (mo["Name"] is not string name)
					continue;

				Match m = nameRegex.Match(name);
				if (!m.Success)
					continue;

				double value = Convert.ToDouble(mo["UtilizationPercentage"], CultureInfo.InvariantCulture);
				long luid = (long.Parse(m.Groups["hi"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) << 32) |
				            long.Parse(m.Groups["lo"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

				string engine = $"{m.Groups["phys"].Value}_{m.Groups["eng"].Value}";
				engineSums[(luid, engine)] = engineSums.GetValueOrDefault((luid, engine)) + value;

				// Rendering work: "3D" on older drivers/APIs, "Graphics_N"/"Compute_N" with DirectX 12 and hardware
				// GPU scheduling (e.g. Path of Exile 2). Video, copy and display engines don't count.
				if (value <= 0.0 || !isRenderEngine(m.Groups["type"].Value))
					continue;

				int pid = int.Parse(m.Groups["pid"].Value, CultureInfo.InvariantCulture);
				processEngines[(pid, luid, engine)] = processEngines.GetValueOrDefault((pid, luid, engine)) + value;
			}
		}

		// Per process and chip: its busiest engine (how Task Manager shows per-app GPU use).
		foreach (((int pid, long luid, string _), double value) in processEngines)
		{
			(double nv, double intel, double other) p = processes.GetValueOrDefault(pid);
			switch (this.kindOf(luid))
			{
				case GpuKind.Nvidia:
					p.nv = Math.Max(p.nv, value);
					break;
				case GpuKind.Intel:
					p.intel = Math.Max(p.intel, value);
					break;
				default:
					p.other = Math.Max(p.other, value);
					break;
			}

			processes[pid] = p;
		}

		double? nvidia = null, intel = null;
		foreach (((long luid, string _), double sum) in engineSums)
		{
			double v = Math.Min(100.0, sum);
			switch (this.kindOf(luid))
			{
				case GpuKind.Nvidia:
					nvidia = Math.Max(nvidia ?? 0.0, v);
					break;
				case GpuKind.Intel:
					intel = Math.Max(intel ?? 0.0, v);
					break;
			}
		}

		Dictionary<int, ProcessGpuUse> byPid = new();
		foreach ((int pid, (double nv, double ig, double other)) in processes)
			byPid[pid] = new ProcessGpuUse(nv, ig, other);

		return new GpuUsageSnapshot { Nvidia = nvidia, Intel = intel, Processes = byPid };
	}

	private static bool isRenderEngine(string type) =>
		type.Equals("3D", StringComparison.OrdinalIgnoreCase) ||
		type.StartsWith("Graphics", StringComparison.OrdinalIgnoreCase) ||
		type.StartsWith("Compute", StringComparison.OrdinalIgnoreCase) ||
		type.Equals("Cuda", StringComparison.OrdinalIgnoreCase);

	private GpuKind kindOf(long luid) => this.adapters != null && this.adapters.TryGetValue(luid, out GpuKind k) ? k : GpuKind.Other;

	/// <summary>
	/// Maps adapter IDs (LUIDs) to vendors using the list Windows keeps under HKLM\SOFTWARE\Microsoft\DirectX.
	/// </summary>
	private static Dictionary<long, GpuKind> readAdapters()
	{
		Dictionary<long, GpuKind> result = new();

		try
		{
			using RegistryKey dx = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
			if (dx == null)
				return result;

			foreach (string sub in dx.GetSubKeyNames())
			{
				using RegistryKey k = dx.OpenSubKey(sub);
				if (k?.GetValue("AdapterLuid") is not long luid || k.GetValue("VendorId") is not int vendor)
					continue;

				result[luid] = vendor switch
				{
					0x10DE => GpuKind.Nvidia,
					0x8086 => GpuKind.Intel,
					_ => GpuKind.Other,
				};
			}
		}
		catch (Exception)
		{
			// Unknown adapters count as "other".
		}

		return result;
	}
}
