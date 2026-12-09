using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AeroCtl.UI;

/// <summary>
/// Writes firmware-report.txt (next to the settings): what each of the laptop firmware's read-only "Get" functions
/// returns on this model, to see which Control Center features the firmware actually supports. Only reads; runs once
/// per AeroCtl version.
/// </summary>
public static class FirmwareReport
{
	private static readonly string[] getters =
	[
		"GetCPUFanDuty", "GetGPUFanDuty", "GetBatteryCount", "GetMaxCharge", "GetPEGorSG", "GetPEG2orSG2", "GetNvPowerConfig",
		"GetThermalData", "GetNvThermalTarget", "CheckHeavyLoading", "GetDeepFan", "GetBatteryHealth", "GetFanHealth",
		"GetPowerOnTime", "GetFirstDate", "GetChargePolicy", "GetChargeStop", "GetStepFanStatus", "GetVRStatus",
		"GetFixedFanStatus", "GetFixedFanSpeed", "IsDeviceExist", "GetFanPWMStatus", "GetFanAdjustStatus", "GetAutoFanStatus",
		"GetSleepUSBCharge", "GetHibernationUSBCharge", "CheckUCFSupport", "GetFanSpeed", "GetCamera2", "GetTouchScreenSupport",
		"GetAIBoostStatus", "GetEcValueBoostStatus", "GetWhisperMode", "GetBrightness", "GetBluetooth", "GetWiFi", "GetW35G",
		"GetBirightnessOff", "GetCamera", "GetTouchPad", "GetWinkeyBlocking", "GetTurboMode", "GetSmartCharge",
		"CheckSmartCharge", "CheckSmartTurbo", "GetSmartTurbo", "GetSmartTurboStatus", "GetUSB30", "CheckUSB30",
		"GetDockingStatus", "CheckDocking", "GetTouchScreen", "GetLid1Status", "GetGSensorStatus", "GetOnboardLANStatus",
		"GetKeyBoardBackLight", "QueryLightSensor", "QueryThermalSensor", "GetSmartCool", "GetLightSensorVersion",
		"CheckBIOSMode", "Check3GModule", "GetDynamicBoostStatus", "getCpuTemp", "getGpuTemp1", "getGpuTemp2",
	];

	public static string Path => System.IO.Path.Combine(AeroSettings.Folder, "firmware-report.txt");

	public static Task WriteOnceAsync(Aero aero)
	{
		return Task.Run(() =>
		{
			try
			{
				string version = typeof(FirmwareReport).Assembly.ManifestModule.ModuleVersionId.ToString();
				if (File.Exists(Path) && File.ReadLines(Path).FirstOrDefault()?.Contains(version) == true)
					return;

				StringBuilder str = new();
				str.AppendLine($"AeroCtl firmware report, build {version}");
				str.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}  {aero.BaseBoard} / {aero.Sku} / {string.Join("; ", aero.BiosVersions)}");
				str.AppendLine();

				foreach (string name in getters)
				{
					try
					{
						var result = aero.Wmi.Invoke(name);
						string values = string.Join(", ", result.Where(p => p.Key != "ReturnValue").Select(p => $"{p.Key}={format(p.Value)}"));
						str.AppendLine($"{name}: {values}");
					}
					catch (Exception ex)
					{
						str.AppendLine($"{name}: not available ({ex.GetBaseException().Message.Trim()})");
					}
				}

				File.WriteAllText(Path, str.ToString());
			}
			catch (Exception ex)
			{
				AeroLog.Write($"Firmware report failed: {ex.Message}");
			}
		});
	}

	private static string format(object value) => value switch
	{
		null => "null",
		Array a => "[" + string.Join(" ", a.Cast<object>()) + "]",
		_ => value.ToString(),
	};
}
