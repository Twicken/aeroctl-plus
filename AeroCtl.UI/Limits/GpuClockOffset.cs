using System;
using AeroCtl.UI.Monitoring;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Reads and sets the NVIDIA GPU's core clock offset through the driver (NVML). A positive offset moves the GPU's
/// clock/voltage curve up, so each clock runs at a lower voltage. Like <see cref="GpuClockLimiter"/>, it opens the
/// driver for each call and closes it again. Blocking: call from a background thread.
/// </summary>
public sealed class GpuClockOffset
{
	private bool nvmlMissing;
	private bool newApiMissing;

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// The current offset in MHz, or null if it couldn't be read.
	/// </summary>
	public int? Read()
	{
		int value = 0;
		int rc = this.call(device => this.get(device, out value));
		if (rc != NvmlNative.Success)
		{
			this.Error = describe(rc);
			return null;
		}

		return value;
	}

	/// <summary>
	/// Sets the offset (MHz). Returns whether it worked; see <see cref="Error"/> if not.
	/// </summary>
	public bool Set(int mhz)
	{
		int rc = this.call(device =>
		{
			if (!this.newApiMissing)
			{
				try
				{
					NvmlNative.ClockOffset info = p0();
					int r = NvmlNative.DeviceGetClockOffsets(device, ref info);
					if (r == NvmlNative.Success)
					{
						info.OffsetMhz = Math.Clamp(mhz, info.MinOffsetMhz, info.MaxOffsetMhz);
						return NvmlNative.DeviceSetClockOffsets(device, ref info);
					}

					if (r != 3)
						return r;
				}
				catch (EntryPointNotFoundException)
				{
					this.newApiMissing = true;
				}
			}

			// Older drivers.
			return NvmlNative.DeviceSetGpcClkVfOffset(device, mhz);
		});

		this.Error = rc == NvmlNative.Success ? null : describe(rc);
		return rc == NvmlNative.Success;
	}

	private int get(IntPtr device, out int value)
	{
		value = 0;
		if (!this.newApiMissing)
		{
			try
			{
				NvmlNative.ClockOffset info = p0();
				int r = NvmlNative.DeviceGetClockOffsets(device, ref info);
				if (r == NvmlNative.Success)
				{
					value = info.OffsetMhz;
					return r;
				}

				if (r != 3)
					return r;
			}
			catch (EntryPointNotFoundException)
			{
				this.newApiMissing = true;
			}
		}

		return NvmlNative.DeviceGetGpcClkVfOffset(device, out value);
	}

	// Graphics clock, performance state P0 (the one used while gaming).
	private static NvmlNative.ClockOffset p0() => new()
	{
		Version = NvmlNative.ClockOffsetVersion1,
		Type = NvmlNative.ClockGraphics,
		Pstate = 0,
	};

	private int call(Func<IntPtr, int> action)
	{
		if (this.nvmlMissing)
			return -2;

		bool initialized = false;
		try
		{
			int rc = NvmlNative.Init();
			if (rc != NvmlNative.Success)
				return rc;

			initialized = true;

			if (NvmlNative.DeviceGetCount(out uint count) != NvmlNative.Success || count == 0 ||
			    NvmlNative.DeviceGetHandleByIndex(0, out IntPtr device) != NvmlNative.Success)
				return -1;

			return action(device);
		}
		catch (DllNotFoundException)
		{
			this.nvmlMissing = true;
			return -2;
		}
		catch (EntryPointNotFoundException)
		{
			return 3;
		}
		catch (Exception)
		{
			return -1;
		}
		finally
		{
			if (initialized)
			{
				try
				{
					NvmlNative.Shutdown();
				}
				catch (Exception)
				{
					// Ignore.
				}
			}
		}
	}

	private static string describe(int rc) => rc switch
	{
		-2 => "NVIDIA driver (nvml.dll) not found",
		-1 => "couldn't reach the NVIDIA driver",
		3 => "the NVIDIA driver doesn't allow clock offsets on this laptop",
		4 => "no permission (AeroCtl needs to run as administrator)",
		_ => NvmlNative.ErrorString(rc),
	};
}
