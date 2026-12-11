using System;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// Minimal bindings for the NVIDIA Management Library (nvml.dll), which is installed with the NVIDIA driver.
/// Only read-only queries are used.
/// </summary>
public static class NvmlNative
{
	private const string Dll = "nvml.dll";

	public const int Success = 0;
	public const int TemperatureGpu = 0;
	public const int ClockGraphics = 0;
	public const int ClockMem = 2;

	/// <summary>
	/// Reasons why the GPU clocks are currently reduced (nvmlClocksEventReasons / nvmlClocksThrottleReasons).
	/// </summary>
	[Flags]
	public enum ClockReasons : ulong
	{
		None = 0,
		GpuIdle = 0x1,
		ApplicationsClocksSetting = 0x2,
		SwPowerCap = 0x4,
		HwSlowdown = 0x8,
		SyncBoost = 0x10,
		SwThermalSlowdown = 0x20,
		HwThermalSlowdown = 0x40,
		HwPowerBrakeSlowdown = 0x80,
		DisplayClockSetting = 0x100,
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct Utilization
	{
		public uint Gpu;
		public uint Memory;
	}

	[DllImport(Dll, EntryPoint = "nvmlInit_v2")]
	public static extern int Init();

	[DllImport(Dll, EntryPoint = "nvmlShutdown")]
	public static extern int Shutdown();

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")]
	public static extern int DeviceGetCount(out uint count);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
	public static extern int DeviceGetHandleByIndex(uint index, out IntPtr device);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetTemperature")]
	public static extern int DeviceGetTemperature(IntPtr device, int sensorType, out uint temperature);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetUtilizationRates")]
	public static extern int DeviceGetUtilizationRates(IntPtr device, out Utilization utilization);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetPowerUsage")]
	public static extern int DeviceGetPowerUsage(IntPtr device, out uint milliwatts);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")]
	public static extern int DeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetClockInfo")]
	public static extern int DeviceGetClockInfo(IntPtr device, int clockType, out uint mhz);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetSupportedMemoryClocks")]
	public static extern int DeviceGetSupportedMemoryClocks(IntPtr device, ref uint count, [Out] uint[] clocksMhz);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetSupportedGraphicsClocks")]
	public static extern int DeviceGetSupportedGraphicsClocks(IntPtr device, uint memoryClockMhz, ref uint count, [Out] uint[] clocksMhz);

	/// <summary>
	/// Locks the GPU core clock to a range (needs admin). Stays in force until reset or the driver restarts.
	/// </summary>
	[DllImport(Dll, EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
	public static extern int DeviceSetGpuLockedClocks(IntPtr device, uint minGpuClockMhz, uint maxGpuClockMhz);

	[DllImport(Dll, EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
	public static extern int DeviceResetGpuLockedClocks(IntPtr device);

	/// <summary>
	/// Locks the GPU memory clock to a range of its supported speeds (needs admin). Stays in force until reset or the
	/// driver restarts.
	/// </summary>
	[DllImport(Dll, EntryPoint = "nvmlDeviceSetMemoryLockedClocks")]
	public static extern int DeviceSetMemoryLockedClocks(IntPtr device, uint minMemClockMhz, uint maxMemClockMhz);

	[DllImport(Dll, EntryPoint = "nvmlDeviceResetMemoryLockedClocks")]
	public static extern int DeviceResetMemoryLockedClocks(IntPtr device);

	/// <summary>
	/// nvmlClockOffset_v1_t: clock offset for one clock domain and performance state.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct ClockOffset
	{
		public uint Version;
		public int Type;
		public int Pstate;
		public int OffsetMhz;
		public int MinOffsetMhz;
		public int MaxOffsetMhz;
	}

	/// <summary>
	/// NVML_STRUCT_VERSION(ClockOffset, 1).
	/// </summary>
	public const uint ClockOffsetVersion1 = 24u | (1u << 24);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetClockOffsets")]
	public static extern int DeviceGetClockOffsets(IntPtr device, ref ClockOffset info);

	[DllImport(Dll, EntryPoint = "nvmlDeviceSetClockOffsets")]
	public static extern int DeviceSetClockOffsets(IntPtr device, ref ClockOffset info);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetGpcClkVfOffset")]
	public static extern int DeviceGetGpcClkVfOffset(IntPtr device, out int offsetMhz);

	[DllImport(Dll, EntryPoint = "nvmlDeviceSetGpcClkVfOffset")]
	public static extern int DeviceSetGpcClkVfOffset(IntPtr device, int offsetMhz);

	[DllImport(Dll, EntryPoint = "nvmlErrorString")]
	private static extern IntPtr ErrorStringNative(int result);

	/// <summary>
	/// Text for an NVML result code.
	/// </summary>
	public static string ErrorString(int result)
	{
		try
		{
			return Marshal.PtrToStringAnsi(ErrorStringNative(result)) ?? $"error {result}";
		}
		catch (Exception)
		{
			return $"error {result}";
		}
	}

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetCurrentClocksEventReasons")]
	private static extern int DeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);

	[DllImport(Dll, EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons")]
	private static extern int DeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);

	private static bool? useEventReasons;

	/// <summary>
	/// Newer drivers call these "clock event reasons", older ones "throttle reasons". Both return the same bit mask.
	/// </summary>
	public static int DeviceGetClockReasons(IntPtr device, out ClockReasons reasons)
	{
		ulong value;
		int result;

		if (useEventReasons != false)
		{
			try
			{
				result = DeviceGetCurrentClocksEventReasons(device, out value);
				useEventReasons = true;
				reasons = (ClockReasons)value;
				return result;
			}
			catch (EntryPointNotFoundException)
			{
				useEventReasons = false;
			}
		}

		result = DeviceGetCurrentClocksThrottleReasons(device, out value);
		reasons = (ClockReasons)value;
		return result;
	}
}
