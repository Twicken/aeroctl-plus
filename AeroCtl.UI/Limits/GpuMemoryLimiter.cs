using System;
using System.Collections.Generic;
using System.Linq;
using AeroCtl.UI.Monitoring;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Caps the NVIDIA GPU's memory speed through the driver (NVML locked memory clocks), to one of the speeds the
/// driver itself switches between (on the Aero 15 XC's RTX 3070: 6001, 5501, 810 and 405 MHz). Unlike a memory clock
/// offset, which crashed a game when it was changed mid-game, this only picks one of the memory's own speeds. The
/// controller only changes it while no game runs, or once as a game starts.
///
/// Like <see cref="GpuClockLimiter"/>, it only talks to the driver while the GPU is awake (so it never wakes a
/// sleeping GPU) and puts the cap back when the GPU wakes up, in case the driver forgot it while the GPU was off.
/// </summary>
public sealed class GpuMemoryLimiter : IDisposable
{
	private bool nvmlMissing;
	private uint minClock;

	private bool wasAwake;
	private int applied = -1;         // -1 = unknown (e.g. after waking up).
	private bool mayBeLocked;         // A cap may be in force.
	private bool startupCheck = true; // A previous run may have left a cap behind; clear it the first time the GPU is awake.
	private bool clocksTried;

	/// <summary>
	/// The cap currently in force in MHz (0 = none), or null if not known (e.g. GPU asleep).
	/// </summary>
	public int? AppliedMhz => this.applied >= 0 ? this.applied : null;

	/// <summary>
	/// Memory speeds the driver offers (MHz, fastest first), once known.
	/// </summary>
	public IReadOnlyList<int> SupportedClocks { get; private set; } = Array.Empty<int>();

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Raised with a short description whenever the cap is changed or fails.
	/// </summary>
	public event EventHandler<string> Changed;

	/// <summary>
	/// Raised once the memory speeds the driver offers are known.
	/// </summary>
	public event EventHandler ClocksFound;

	/// <summary>
	/// Applies the requested cap (0 = none) if the GPU is awake and it isn't in force yet. Blocking (driver calls),
	/// call from a background thread.
	/// </summary>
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

		if (!this.clocksTried)
		{
			this.clocksTried = true;
			this.call(_ => NvmlNative.Success); // Reads the supported speeds.
		}

		if (!justWoke && mhz == this.applied)
			return;

		// The top speed is no cap at all.
		if (this.SupportedClocks.Count > 0 && mhz >= this.SupportedClocks[0])
			mhz = 0;

		if (mhz == 0)
		{
			if (this.mayBeLocked || this.startupCheck)
			{
				int rc = this.call(NvmlNative.DeviceResetMemoryLockedClocks);
				this.mayBeLocked = false;
				this.startupCheck = false;
				if (rc == NvmlNative.Success)
				{
					this.Error = null;
					if (this.applied > 0)
						this.Changed?.Invoke(this, "GPU memory back to full speed");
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

		int result = this.call(device => NvmlNative.DeviceSetMemoryLockedClocks(device, Math.Min(this.minClock, (uint)mhz), (uint)mhz));
		this.applied = mhz; // Also on failure, so it isn't retried every second.
		this.startupCheck = false;

		if (result == NvmlNative.Success)
		{
			this.mayBeLocked = true;
			this.Error = null;
			this.Changed?.Invoke(this, $"GPU memory limited to {Label(mhz)}");
		}
		else
		{
			this.Error = describe(result);
			this.Changed?.Invoke(this, $"GPU memory limit {Label(mhz)} failed: {this.Error}");
		}
	}

	/// <summary>
	/// Removes the cap (e.g. on exit). Only does something if a cap may be in force.
	/// </summary>
	public void Reset()
	{
		if (!this.mayBeLocked || this.applied == 0)
			return;

		this.call(NvmlNative.DeviceResetMemoryLockedClocks);
		this.mayBeLocked = false;
		this.applied = -1;
	}

	/// <summary>
	/// How a memory speed is shown: the driver's 5501 MHz as "5500 MHz".
	/// </summary>
	public static string Label(int mhz) => mhz <= 0 ? "full speed" : $"{(mhz + 50) / 100 * 100} MHz";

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

			if (this.SupportedClocks.Count == 0)
				this.readClocks(device);

			return action(device);
		}
		catch (DllNotFoundException)
		{
			this.nvmlMissing = true;
			this.Error = "NVIDIA driver (nvml.dll) not found";
			return -1;
		}
		catch (EntryPointNotFoundException)
		{
			this.Error = "the NVIDIA driver is too old for memory speed limits";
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

	private void readClocks(IntPtr device)
	{
		uint count = 16;
		uint[] clocks = new uint[count];
		if (NvmlNative.DeviceGetSupportedMemoryClocks(device, ref count, clocks) != NvmlNative.Success || count == 0)
			return;

		List<int> list = clocks.Take((int)count).Select(c => (int)c).Where(c => c > 0).Distinct().OrderByDescending(c => c).ToList();
		if (list.Count == 0)
			return;

		this.minClock = (uint)list[^1];
		this.SupportedClocks = list;
		this.ClocksFound?.Invoke(this, EventArgs.Empty);
	}

	private static string describe(int rc) => rc switch
	{
		-1 => "couldn't reach the NVIDIA driver",
		3 => "the NVIDIA driver doesn't allow memory speed limits on this laptop",
		4 => "no permission (AeroCtl must run as administrator)",
		_ => NvmlNative.ErrorString(rc),
	};

	public void Dispose()
	{
		this.Reset();
	}
}
