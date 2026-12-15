using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Caps the CPU's maximum clock using Windows' own power plan settings: "Maximum processor frequency", and for limits
/// below the CPU's base speed (which that setting can't go under) also "Maximum processor state". How a state
/// percentage turns into a speed isn't linear on this CPU (73% gave 1.16 GHz, not 1.6), so for those the state is
/// tuned from the measured speed and what each state gave is remembered. No drivers or Intel XTU needed. The original values are remembered (also across crashes, in the
/// settings file) and put back by <see cref="Restore"/>.
/// </summary>
public sealed class CpuFrequencyLimiter
{
	private static readonly Guid subProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
	private static readonly Guid procFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
	private static readonly Guid procStateMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

	/// <summary>
	/// The CPU's base speed in MHz (2200 on the i7-10870H), as Windows reports it.
	/// </summary>
	public static int BaseMhz { get; } = readBaseMhz();

	private static bool belowBase(int mhz) => mhz > 0 && BaseMhz > 0 && mhz < BaseMhz;

	// Processor state tuning for limits below the base speed.
	private readonly Dictionary<uint, double> stateSpeeds = new(); // state (%) → measured MHz
	private uint state = 100;
	private int stateTarget;
	private DateTime stateSince = DateTime.MinValue;

	/// <summary>
	/// The "Maximum processor state" (%) in force: below 100 only for limits below the base speed. The minimum
	/// processor state has to be at or below it, or Windows ignores it.
	/// </summary>
	public uint AppliedState => this.state;

	/// <summary>
	/// Whether a limit below the base speed was found to have no effect (the CPU still at its base speed).
	/// </summary>
	public bool BelowBaseIgnored { get; private set; }

	private readonly Dictionary<string, uint[]> originals;
	private readonly Action saveOriginals;
	private int lastRequested = -1;
	private DateTime lastCheck = DateTime.MinValue;

	/// <param name="originals">Original (AC, DC) values per power plan, persisted by the caller.</param>
	/// <param name="saveOriginals">Called after <paramref name="originals"/> changed.</param>
	public CpuFrequencyLimiter(Dictionary<string, uint[]> originals, Action saveOriginals)
	{
		this.originals = originals ?? new Dictionary<string, uint[]>();
		this.saveOriginals = saveOriginals;
	}

	/// <summary>
	/// The limit currently in force in MHz (0 = none), or null if unknown.
	/// </summary>
	public int? AppliedMhz { get; private set; }

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Raised with a short description whenever the limit is changed.
	/// </summary>
	public event EventHandler<string> Changed;

	/// <summary>
	/// Makes sure the active power plan has the given limit (0 = no limit). Cheap to call often: the power plan is
	/// only checked every few seconds unless the requested limit changes.
	/// </summary>
	/// <param name="mhz">The limit.</param>
	/// <param name="measuredMhz">The CPU's current speed, for tuning limits below the base speed.</param>
	public void Apply(int mhz, double? measuredMhz = null)
	{
		mhz = Math.Max(0, mhz);
		DateTime now = DateTime.UtcNow;
		uint wantedState = belowBase(mhz) ? this.tuneState(mhz, measuredMhz, now) : 100u;

		if (mhz == this.lastRequested && wantedState == this.state && now - this.lastCheck < TimeSpan.FromSeconds(10))
			return;

		this.lastRequested = mhz;
		this.lastCheck = now;

		try
		{
			Guid scheme = getActiveScheme();
			uint ac = read(scheme, procFreqMax, true);
			uint dc = read(scheme, procFreqMax, false);
			uint stateAc = read(scheme, procStateMax, true);
			uint stateDc = read(scheme, procStateMax, false);

			string key = scheme.ToString();
			if (!this.originals.TryGetValue(key, out uint[] original) || original is not { Length: 4 })
			{
				// First change to this plan: remember how it was. (Older versions only kept the frequency.)
				original = original is { Length: 2 } ? new[] { original[0], original[1], stateAc, stateDc } : new[] { ac, dc, stateAc, stateDc };
			}

			// Below the base speed the frequency setting does nothing: use the processor state instead.
			bool below = wantedState < 100;
			uint state = below ? wantedState : original[2];
			uint stateDcWanted = below ? wantedState : original[3];
			this.state = below ? wantedState : 100u;

			if (ac == mhz && dc == mhz && stateAc == state && stateDc == stateDcWanted)
			{
				this.AppliedMhz = mhz;
				this.Error = null;
				return;
			}

			if (!this.originals.TryGetValue(key, out uint[] saved) || saved is not { Length: 4 })
			{
				this.originals[key] = original;
				this.saveOriginals?.Invoke();
			}

			write(scheme, procFreqMax, true, (uint)mhz);
			write(scheme, procFreqMax, false, (uint)mhz);
			write(scheme, procStateMax, true, state);
			write(scheme, procStateMax, false, stateDcWanted);
			check(PowerSetActiveScheme(IntPtr.Zero, ref scheme), "PowerSetActiveScheme");

			this.AppliedMhz = mhz;
			this.Error = null;
			string how = below
				? this.stateSpeeds.TryGetValue(state, out double seen) ? $" (processor state {state}%, measured {seen:F0} MHz)" : $" (processor state {state}%)"
				: "";
			this.Changed?.Invoke(this, mhz > 0 ? $"CPU limited to {mhz} MHz{how}" : "CPU limit removed");
		}
		catch (Exception ex)
		{
			this.AppliedMhz = null;
			this.Error = ex.Message;
		}
	}

	/// <summary>
	/// The processor state for a limit below the base speed: the best one seen so far, then nudged by what the CPU's
	/// measured speed shows (the minimum state is kept equal to it, so the CPU runs at exactly that speed).
	/// </summary>
	private uint tuneState(int target, double? measured, DateTime now)
	{
		if (target != this.stateTarget || this.state >= 100)
		{
			this.stateTarget = target;
			this.stateSince = now;
			return this.bestKnownState(target) ?? (uint)Math.Clamp((int)Math.Round(100.0 * target / BaseMhz), 5, 99);
		}

		// Give each state a few seconds to take effect before judging it.
		if (measured is not double speed || speed <= 0.0 || now - this.stateSince < TimeSpan.FromSeconds(4))
			return this.state;

		this.stateSpeeds[this.state] = speed;

		// Still at the base speed well below 100%: Windows isn't applying the state (e.g. something else sets the
		// CPU's own limits). Going lower changes nothing until it suddenly does, and then far too much: stay put.
		this.BelowBaseIgnored = this.state <= 90 && speed >= BaseMhz - 60;
		if (this.BelowBaseIgnored)
			return this.state;

		double error = target - speed;
		if (Math.Abs(error) <= 80.0)
			return this.state;

		// Too slow, but the next state up is known to overshoot: this is as close as it gets.
		if (error > 0.0 && this.stateSpeeds.TryGetValue(this.state + 1, out double up) && up > target + 80.0)
			return this.state;

		int step = (int)Math.Round(error / BaseMhz * 100.0 * 0.7);
		if (step == 0)
			step = Math.Sign(error);
		uint next = (uint)Math.Clamp((int)this.state + Math.Clamp(step, -10, 10), 5, 99);

		// Don't step past a state known to overshoot.
		if (error > 0.0)
		{
			foreach ((uint s, double f) in this.stateSpeeds)
			{
				if (s > this.state && s <= next && f > target + 80.0)
					next = Math.Max(this.state + 1, s - 1);
			}
		}

		if (next != this.state)
			this.stateSince = now;
		return next;
	}

	private uint? bestKnownState(int target)
	{
		uint? best = null;
		double bestError = double.MaxValue;
		foreach ((uint s, double f) in this.stateSpeeds)
		{
			double error = Math.Abs(target - f);
			if (f <= target + 80.0 && error < bestError)
			{
				best = s;
				bestError = error;
			}
		}

		return bestError <= 150.0 ? best : null;
	}

	/// <summary>
	/// Puts back the original power plan values.
	/// </summary>
	public void Restore()
	{
		if (this.originals.Count == 0)
			return;

		try
		{
			Guid active = getActiveScheme();

			foreach ((string key, uint[] values) in this.originals)
			{
				// (A plan that's gone, e.g. removed with Gigabyte Control Center, has nothing to put back.)
				if (!Guid.TryParse(key, out Guid scheme) || values is not { Length: 2 or 4 } || !AeroPowerPlan.Exists(scheme))
					continue;

				write(scheme, procFreqMax, true, values[0]);
				write(scheme, procFreqMax, false, values[1]);
				if (values.Length == 4)
				{
					write(scheme, procStateMax, true, values[2]);
					write(scheme, procStateMax, false, values[3]);
				}
			}

			check(PowerSetActiveScheme(IntPtr.Zero, ref active), "PowerSetActiveScheme");
			this.originals.Clear();
			this.saveOriginals?.Invoke();
			this.AppliedMhz = null;
			this.lastRequested = -1;
		}
		catch (Exception ex)
		{
			this.Error = ex.Message;
		}
	}

	#region Native

	private static Guid getActiveScheme()
	{
		check(PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr), "PowerGetActiveScheme");
		try
		{
			return Marshal.PtrToStructure<Guid>(ptr);
		}
		finally
		{
			LocalFree(ptr);
		}
	}

	private static int readBaseMhz()
	{
		try
		{
			using Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
			return key?.GetValue("~MHz") is int mhz && mhz > 0 ? mhz / 100 * 100 : 0;
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static uint read(Guid scheme, Guid setting, bool ac)
	{
		Guid sub = subProcessor;
		uint value;
		uint rc = ac
			? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value)
			: PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value);
		check(rc, "PowerReadValueIndex");
		return value;
	}

	private static void write(Guid scheme, Guid setting, bool ac, uint value)
	{
		Guid sub = subProcessor;
		uint rc = ac
			? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value)
			: PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value);
		check(rc, "PowerWriteValueIndex");
	}

	private static void check(uint rc, string what)
	{
		if (rc != 0)
			throw new InvalidOperationException($"{what} failed (error {rc}).");
	}

	[DllImport("powrprof.dll")]
	private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

	[DllImport("powrprof.dll")]
	private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

	[DllImport("powrprof.dll")]
	private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

	[DllImport("powrprof.dll")]
	private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

	[DllImport("kernel32.dll")]
	private static extern IntPtr LocalFree(IntPtr mem);

	#endregion
}
