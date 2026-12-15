using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Limits;

/// <summary>
/// Lets the CPU slow down when it isn't busy, through the active Windows power plan: "Minimum processor state" and
/// "Processor energy performance preference". Gigabyte's "Smartmanager High performance" plan sets these to 100% and
/// 0 (always full speed, even when idle) when plugged in. The plan's own values are remembered (also across
/// crashes, in the settings file) and put back when switched off and by <see cref="Restore"/>.
/// </summary>
public sealed class CpuEfficiency
{
	private static readonly Guid subProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
	private static readonly Guid minState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
	private static readonly Guid energyPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

	/// <summary>
	/// Minimum processor state (%) while saving power (Windows' Balanced plan uses 5%).
	/// </summary>
	public const uint EfficientMinState = 5;

	/// <summary>
	/// Energy performance preference while saving power (0 = always fastest, 100 = most efficient).
	/// </summary>
	public const uint EfficientPreference = 50;

	private readonly Dictionary<string, uint[]> originals; // Per plan: min state AC, DC, preference AC, DC.
	private readonly Action saveOriginals;
	private bool? lastRequested;
	private uint lastMaxState = 100;
	private DateTime lastCheck = DateTime.MinValue;

	public CpuEfficiency(Dictionary<string, uint[]> originals, Action saveOriginals)
	{
		this.originals = originals ?? new Dictionary<string, uint[]>();
		this.saveOriginals = saveOriginals;
	}

	/// <summary>
	/// Whether power saving is in force, or null if unknown.
	/// </summary>
	public bool? Active { get; private set; }

	/// <summary>
	/// Last error, or null.
	/// </summary>
	public string Error { get; private set; }

	/// <summary>
	/// Raised with a short description when power saving is switched on or off.
	/// </summary>
	public event EventHandler<string> Changed;

	/// <summary>
	/// Makes sure the active power plan saves power (or not). Cheap to call often: the plan is only checked every
	/// few seconds unless the request changes.
	/// </summary>
	/// <param name="efficient">Whether to save power.</param>
	/// <param name="maxState">The "Maximum processor state" in force (%): the minimum state is kept at or below it,
	/// since Windows ignores a maximum below the minimum.</param>
	public void Apply(bool efficient, uint maxState = 100)
	{
		DateTime now = DateTime.UtcNow;
		if (efficient == this.lastRequested && maxState == this.lastMaxState && now - this.lastCheck < TimeSpan.FromSeconds(10))
			return;

		bool? before = this.Active;
		this.lastRequested = efficient;
		this.lastMaxState = maxState;
		this.lastCheck = now;

		try
		{
			Guid scheme = getActiveScheme();
			string key = scheme.ToString();
			uint[] current = readAll(scheme);

			if (efficient)
			{
				if (!this.originals.TryGetValue(key, out uint[] original) || original is not { Length: 4 })
				{
					// First change to this plan: remember how it was.
					original = current;
					this.originals[key] = current;
					this.saveOriginals?.Invoke();
				}

				// Never less efficient than the plan already is.
				uint[] wanted =
				[
					Math.Min(original[0], EfficientMinState),
					Math.Min(original[1], EfficientMinState),
					Math.Max(original[2], EfficientPreference),
					Math.Max(original[3], EfficientPreference),
				];

				if (!current.SequenceEqual(wanted))
					writeAll(scheme, wanted);
			}
			else if (maxState < 100)
			{
				// Full speed, but the CPU limit is below its base speed: the minimum state goes to that limit, so the
				// CPU runs at exactly that speed (the plan's own values are remembered and put back once it goes).
				if (!this.originals.TryGetValue(key, out uint[] original) || original is not { Length: 4 })
				{
					original = current;
					this.originals[key] = current;
					this.saveOriginals?.Invoke();
				}

				uint[] wanted = [Math.Min(original[0], maxState), Math.Min(original[1], maxState), original[2], original[3]];
				if (!current.SequenceEqual(wanted))
					writeAll(scheme, wanted);
			}
			else
			{
				if (this.originals.TryGetValue(key, out uint[] original) && original is { Length: 4 })
				{
					if (!current.SequenceEqual(original))
						writeAll(scheme, original);
					this.originals.Remove(key);
					this.saveOriginals?.Invoke();
				}
			}

			this.Active = efficient;
			this.Error = null;
			if (before != efficient && (before != null || efficient))
				this.Changed?.Invoke(this, efficient ? "CPU power saving on" : "CPU power saving off (full speed)");
		}
		catch (Exception ex)
		{
			this.Active = null;
			this.Error = ex.Message;
		}
	}

	/// <summary>
	/// Puts back the power plans' own values.
	/// </summary>
	public void Restore()
	{
		if (this.originals.Count == 0)
			return;

		try
		{
			foreach ((string key, uint[] values) in this.originals)
			{
				// (A plan that's gone, e.g. removed with Gigabyte Control Center, has nothing to put back.)
				if (Guid.TryParse(key, out Guid scheme) && values is { Length: 4 } && AeroPowerPlan.Exists(scheme))
					writeAll(scheme, values);
			}

			this.originals.Clear();
			this.saveOriginals?.Invoke();
			this.Active = false;
			this.lastRequested = null;
		}
		catch (Exception ex)
		{
			this.Error = ex.Message;
		}
	}

	#region Native

	private static uint[] readAll(Guid scheme) =>
	[
		read(scheme, minState, true),
		read(scheme, minState, false),
		read(scheme, energyPreference, true),
		read(scheme, energyPreference, false),
	];

	private static void writeAll(Guid scheme, uint[] values)
	{
		write(scheme, minState, true, values[0]);
		write(scheme, minState, false, values[1]);
		write(scheme, energyPreference, true, values[2]);
		write(scheme, energyPreference, false, values[3]);

		// Re-activating the plan makes Windows apply the new values now.
		Guid active = getActiveScheme();
		check(PowerSetActiveScheme(IntPtr.Zero, ref active), "PowerSetActiveScheme");
	}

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
