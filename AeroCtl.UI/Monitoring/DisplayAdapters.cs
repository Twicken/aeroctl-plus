using System;
using System.Runtime.InteropServices;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// Which graphics chip drives the screens in use.
/// </summary>
public static class DisplayAdapters
{
	private const int attachedToDesktop = 0x1;

	private static DateTime checkedAt = DateTime.MinValue;
	private static bool nvidiaDrives;

	/// <summary>
	/// Whether the NVIDIA GPU drives a screen in use (e.g. a monitor on the laptop's mini DisplayPort, which is wired to
	/// the NVIDIA GPU). It then can't sleep anyway, so asking its driver for readings costs nothing extra. Checked at
	/// most every 30 s.
	/// </summary>
	public static bool NvidiaDrivesDisplay()
	{
		DateTime now = DateTime.UtcNow;
		if (now - checkedAt < TimeSpan.FromSeconds(30))
			return nvidiaDrives;

		checkedAt = now;
		bool found = false;
		try
		{
			DisplayDevice d = new() { Size = Marshal.SizeOf<DisplayDevice>() };
			for (uint i = 0; EnumDisplayDevices(null, i, ref d, 0); i++)
			{
				if ((d.StateFlags & attachedToDesktop) != 0 && d.DeviceString?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true)
				{
					found = true;
					break;
				}

				d = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
			}
		}
		catch (Exception)
		{
			found = false;
		}

		nvidiaDrives = found;
		return found;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DisplayDevice
	{
		public int Size;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string DeviceName;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceString;

		public int StateFlags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceId;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceKey;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
	private static extern bool EnumDisplayDevices(string device, uint devNum, ref DisplayDevice displayDevice, uint flags);
}
