using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AeroCtl.UI.Limits;

/// <summary>
/// AeroCtl Plus's own Windows power plan, like the one Gigabyte Control Center sets up: a copy of Windows' High
/// performance plan called "AeroCtl Plus", made active while AeroCtl runs (the plan that was active before comes back
/// when it closes). That way AeroCtl always works on the same plan, whatever plans the laptop has: uninstalling
/// Control Center takes its plan with it and leaves only Windows' Balanced one, which Windows' power mode (Best
/// performance etc.) is laid over. The copy is made on first use, so a fresh install works out of the box; the
/// uninstaller removes it.
/// </summary>
public static class AeroPowerPlan
{
	/// <summary>
	/// The plan's GUID (fixed, so the uninstaller can find it).
	/// </summary>
	public static readonly Guid Id = new("ed9378bf-c3c9-49f0-b4b0-1035e9a519ea");

	public const string Name = "AeroCtl Plus";

	private const string description =
		"Created by AeroCtl Plus (a copy of Windows' High performance plan). Removed when AeroCtl Plus is uninstalled.";

	private static readonly Guid highPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
	private static readonly Guid balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
	private static readonly Guid subProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
	private static readonly Guid minState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
	private static readonly Guid energyPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
	private static readonly Guid boostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

	/// <summary>
	/// The active power plan.
	/// </summary>
	public static Guid Active
	{
		get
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
	}

	/// <summary>
	/// Whether a power plan exists.
	/// </summary>
	public static bool Exists(Guid scheme)
	{
		uint size = 0;
		return PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) == 0;
	}

	/// <summary>
	/// A power plan's name, as Windows shows it.
	/// </summary>
	public static string NameOf(Guid scheme)
	{
		uint size = 0;
		if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) != 0 || size == 0)
			return scheme.ToString();

		IntPtr buffer = Marshal.AllocHGlobal((int)size);
		try
		{
			if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0)
				return scheme.ToString();
			return Marshal.PtrToStringUni(buffer) ?? scheme.ToString();
		}
		finally
		{
			Marshal.FreeHGlobal(buffer);
		}
	}

	/// <summary>
	/// Makes the plan active, creating it first if it doesn't exist.
	/// </summary>
	/// <param name="created">Whether it had to be created.</param>
	/// <returns>The plan that was active before, or null if this one already was.</returns>
	public static Guid? Use(out bool created)
	{
		created = false;
		if (!Exists(Id))
		{
			create();
			created = true;
		}

		Guid active = Active;
		if (active == Id)
			return null;

		Guid id = Id;
		check(PowerSetActiveScheme(IntPtr.Zero, ref id), "PowerSetActiveScheme");
		return active;
	}

	/// <summary>
	/// If this plan is active, makes another one active instead: <paramref name="previous"/> if it still exists,
	/// otherwise Windows' Balanced plan.
	/// </summary>
	/// <returns>The plan made active, or null if this one wasn't active.</returns>
	public static Guid? Leave(Guid? previous)
	{
		if (Active != Id)
			return null;

		Guid back = previous is Guid p && p != Id && Exists(p) ? p : balanced;
		check(PowerSetActiveScheme(IntPtr.Zero, ref back), "PowerSetActiveScheme");
		return back;
	}

	private static void create()
	{
		// A copy of High performance. Where Windows doesn't offer that one (some laptops with Modern Standby), a copy
		// of Balanced set up the same way when plugged in: CPU at full speed, fastest energy preference, aggressive
		// boost. (AeroCtl's "Save CPU power when not gaming" lets the CPU slow down outside games.)
		if (!duplicate(highPerformance))
		{
			if (!duplicate(balanced))
				throw new InvalidOperationException("Windows wouldn't copy a power plan");

			writeAc(minState, 100);
			writeAc(energyPreference, 0);
			writeAc(boostMode, 2);
		}

		Guid id = Id;
		byte[] name = Encoding.Unicode.GetBytes(Name + "\0");
		check(PowerWriteFriendlyName(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, name, (uint)name.Length), "PowerWriteFriendlyName");
		byte[] text = Encoding.Unicode.GetBytes(description + "\0");
		PowerWriteDescription(IntPtr.Zero, ref id, IntPtr.Zero, IntPtr.Zero, text, (uint)text.Length);
	}

	// Copies a plan under this plan's GUID (as "powercfg /duplicatescheme <source> <guid>" does).
	private static bool duplicate(Guid source)
	{
		IntPtr wanted = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
		try
		{
			Marshal.StructureToPtr(Id, wanted, false);
			IntPtr dest = wanted;
			uint result = PowerDuplicateScheme(IntPtr.Zero, ref source, ref dest);
			if (dest != wanted && dest != IntPtr.Zero)
			{
				// Windows made up its own GUID instead: remove that copy (the uninstaller wouldn't find it).
				Guid other = Marshal.PtrToStructure<Guid>(dest);
				LocalFree(dest);
				if (result == 0 && other != Id)
					PowerDeleteScheme(IntPtr.Zero, ref other);
			}

			return result == 0 && Exists(Id);
		}
		finally
		{
			Marshal.FreeHGlobal(wanted);
		}
	}

	private static void writeAc(Guid setting, uint value)
	{
		Guid id = Id;
		Guid sub = subProcessor;
		check(PowerWriteACValueIndex(IntPtr.Zero, ref id, ref sub, ref setting, value), "PowerWriteACValueIndex");
	}

	private static void check(uint result, string what)
	{
		if (result != 0)
			throw new InvalidOperationException($"{what} failed ({result})");
	}

	[DllImport("powrprof.dll")]
	private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerDuplicateScheme(IntPtr rootPowerKey, ref Guid sourceSchemeGuid, ref IntPtr destinationSchemeGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerDeleteScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

	[DllImport("powrprof.dll")]
	private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
		IntPtr powerSettingGuid, IntPtr buffer, ref uint bufferSize);

	[DllImport("powrprof.dll")]
	private static extern uint PowerWriteFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
		IntPtr powerSettingGuid, byte[] buffer, uint bufferSize);

	[DllImport("powrprof.dll")]
	private static extern uint PowerWriteDescription(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
		IntPtr powerSettingGuid, byte[] buffer, uint bufferSize);

	[DllImport("powrprof.dll")]
	private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid,
		ref Guid powerSettingGuid, uint acValueIndex);

	[DllImport("kernel32.dll")]
	private static extern IntPtr LocalFree(IntPtr hMem);
}
