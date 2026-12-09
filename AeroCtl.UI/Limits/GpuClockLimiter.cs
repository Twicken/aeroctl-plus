using System;
using AeroCtl.UI.Monitoring;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Caps the NVIDIA GPU's core clock through the driver (NVML locked clocks). Only talks to the driver while the
/// GPU is awake, so it never wakes up a sleeping GPU, and lets go of the driver between calls. The cap is re-applied
/// every time the GPU wakes up, in case the driver forgot it while the GPU was powered off.
/// </summary>
public sealed class GpuClockLimiter : IDisposable
{
	private bool nvmlMissing;
	private uint minClock;

	private bool wasAwake;
	private int applied = -1;        // -1 = unknown (e.g. after waking up).
	private bool mayBeLocked;        // A cap may be in force.
	private bool startupCheck = true; // A previous run may have left a cap behind; clear it the first time the GPU is awake.

	/// <summary>
	/// The cap currently in force in MHz (0 = none), or null if not known (e.g. GPU asleep).
	/// </summary>
	public int? AppliedMhz => this.applied >= 0 ? this.applied : null;

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Raised with a short description whenever the cap is changed or fails.
	/// </summary>
	public event EventHandler<string> Changed;

	/// <summary>
	/// Applies the requested cap (0 = none) if the GPU is awake. Blocking (driver calls), call from a background
	/// thread.
	/// </summary>
	/// <param name="mhz">Requested cap.</param>
	/// <param name="gpuAwake">Whether the GPU is currently powered on.</param>
	public void Update(int mhz, bool gpuAwake)
	{
		mhz = Math.Max(0, mhz);

		if (!gpuAwake)
		{
			// Forget what was applied: the driver may lose it while the GPU is off.
			this.wasAwake = false;
			if (this.applied > 0)
				this.mayBeLocked = true;
			this.applied = -1;
			return;
		}

		bool justWoke = !this.wasAwake;
		this.wasAwake = true;

		if (!justWoke && mhz == this.applied)
			return;

		if (mhz == 0)
		{
			if (this.mayBeLocked || this.startupCheck)
			{
				int rc = this.call(NvmlNative.DeviceResetGpuLockedClocks);
				this.mayBeLocked = false;
				this.startupCheck = false;
				if (rc == NvmlNative.Success)
				{
					this.Error = null;
					if (this.applied != 0)
						this.Changed?.Invoke(this, "GPU limit removed");
				}
				else if (rc != 3)
				{
					// 3 = not supported: nothing was locked anyway.
					this.Error = describe(rc);
				}
			}

			this.applied = 0;
			return;
		}

		int result = this.call(device => NvmlNative.DeviceSetGpuLockedClocks(device, Math.Min(this.minClock, (uint)mhz), (uint)mhz));
		this.applied = mhz; // Also on failure, so it isn't retried every second.
		this.startupCheck = false;

		if (result == NvmlNative.Success)
		{
			this.mayBeLocked = true;
			this.Error = null;
			this.Changed?.Invoke(this, $"GPU limited to {mhz} MHz");
		}
		else
		{
			this.Error = describe(result);
			this.Changed?.Invoke(this, $"GPU limit {mhz} MHz failed: {this.Error}");
		}
	}

	/// <summary>
	/// Removes the cap (e.g. on exit). Only does something if a cap may be in force.
	/// </summary>
	public void Reset()
	{
		if (!this.mayBeLocked || this.applied == 0)
			return;

		this.call(NvmlNative.DeviceResetGpuLockedClocks);
		this.mayBeLocked = false;
		this.applied = -1;
	}

	/// <summary>
	/// Opens the driver, runs one call and closes it again (an open driver session could keep the GPU awake).
	/// </summary>
	private int call(Func<IntPtr, int> action)
	{
		if (this.nvmlMissing)
		{
			this.Error = "NVIDIA driver (nvml.dll) not found";
			return -1;
		}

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

			if (this.minClock == 0)
				this.minClock = findMinClock(device);

			return action(device);
		}
		catch (DllNotFoundException)
		{
			this.nvmlMissing = true;
			this.Error = "NVIDIA driver (nvml.dll) not found";
			return -1;
		}
		catch (Exception ex)
		{
			this.Error = ex.Message;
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
		-1 => "couldn't reach the NVIDIA driver",
		3 => "the NVIDIA driver doesn't allow GPU clock limits on this laptop",
		4 => "no permission (AeroCtl must run as administrator)",
		_ => NvmlNative.ErrorString(rc),
	};

	private static uint findMinClock(IntPtr device)
	{
		try
		{
			uint memCount = 16;
			uint[] mem = new uint[memCount];
			if (NvmlNative.DeviceGetSupportedMemoryClocks(device, ref memCount, mem) != NvmlNative.Success || memCount == 0)
				return 210;

			uint gfxCount = 512;
			uint[] gfx = new uint[gfxCount];
			if (NvmlNative.DeviceGetSupportedGraphicsClocks(device, mem[0], ref gfxCount, gfx) != NvmlNative.Success || gfxCount == 0)
				return 210;

			uint min = uint.MaxValue;
			for (int i = 0; i < gfxCount; ++i)
				min = Math.Min(min, gfx[i]);

			return min == uint.MaxValue ? 210 : min;
		}
		catch (Exception)
		{
			return 210;
		}
	}

	public void Dispose()
	{
		this.Reset();
	}
}
