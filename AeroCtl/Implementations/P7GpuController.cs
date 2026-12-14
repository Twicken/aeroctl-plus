using System.Management;
using System.Threading.Tasks;

namespace AeroCtl;

/// <summary>
/// Controller for the newer Aero models that expose additional GPU settings.
/// </summary>
public class P7GpuController : NvGpuController
{
	private readonly AeroWmi wmi;

	public P7GpuController(AeroWmi wmi)
	{
		this.wmi = wmi;
		this.PowerConfigSupported = this.wmi.HasMethod("GetNvPowerConfig");
		this.DynamicBoostSupported = this.wmi.HasMethod("GetDynamicBoostStatus");
		this.AiBoostSupported = this.wmi.HasMethod("GetAIBoostStatus");
		this.ThermalTargetSupported = this.wmi.HasMethod("GetNvThermalTarget");
	}

	public override async ValueTask<double?> GetTemperatureAsync()
	{
		// Not sure what the difference between these two is. Query both, just in case.
		try
		{
			return await this.wmi.InvokeGetAsync<ushort>("getGpuTemp1");
		}
		catch (ManagementException)
		{
			try
			{
				return await this.wmi.InvokeGetAsync<ushort>("getGpuTemp2");
			}
			catch (ManagementException)
			{
				return null;
			}
		}
	}

	public bool? PowerConfigSupported { get; private set; }

	/// <summary>
	/// The firmware can set the power config (Control Center's GPU "Turbo", +10 W) but can't report it. On the
	/// Aero 15 XC its read function points at a value that doesn't exist ("Generic failure"), while the write
	/// works. A firmware without the function at all answers "Invalid object" instead.
	/// </summary>
	public bool PowerConfigWriteOnly { get; private set; }

	/// <summary>
	/// Reads the power config; null when the firmware can only set it (see <see cref="PowerConfigWriteOnly"/>).
	/// </summary>
	public async Task<bool?> GetPowerConfigAsync()
	{
		try
		{
			bool res = await this.wmi.InvokeGetAsync<byte>("GetNvPowerConfig") != 0;
			this.PowerConfigSupported = true;
			this.PowerConfigWriteOnly = false;
			return res;
		}
		catch (ManagementException ex)
		{
			ManagementStatus code = (ex.InnerException as ManagementException)?.ErrorCode ?? ex.ErrorCode;
			if (code == ManagementStatus.Failed && this.wmi.HasSetMethod("SetNvPowerConfig"))
			{
				this.PowerConfigSupported = true;
				this.PowerConfigWriteOnly = true;
				return null;
			}

			this.PowerConfigSupported = false;
			return false;
		}
	}

	public async Task SetPowerConfigAsync(bool value)
	{
		await this.wmi.InvokeSetAsync<byte>("SetNvPowerConfig", value ? (byte)1 : (byte)0);
	}

	public bool? DynamicBoostSupported { get; private set; }

	public async Task<bool> GetDynamicBoostAsync()
	{
		try
		{
			bool res = await this.wmi.InvokeGetAsync<byte>("GetDynamicBoostStatus") != 1;
			this.DynamicBoostSupported = true;
			return res;
		}
		catch (ManagementException)
		{
			this.DynamicBoostSupported = false;
			return false;
		}
	}

	public async Task SetDynamicBoostAsync(bool value)
	{
		await this.wmi.InvokeSetAsync<byte>("SetDynamicBoostStatus", value ? (byte)1 : (byte)0);
	}

	public bool? AiBoostSupported { get; private set; }

	public async Task<bool> GetAiBoostEnabledAsync()
	{
		try
		{
			bool res = await this.wmi.InvokeGetAsync<byte>("GetAIBoostStatus") != 0;
			this.AiBoostSupported = true;
			return res;
		}
		catch (ManagementException)
		{
			this.AiBoostSupported = false;
			return false;
		}
	}

	public async Task SetAiBoostEnabledAsync(bool value)
	{
		await this.wmi.InvokeSetAsync<byte>("SetAIBoostStatus", value ? (byte)1 : (byte)0);
	}

	public bool? ThermalTargetSupported { get; private set; }

	public async Task<bool> GetThermalTargetEnabledAsync()
	{
		try
		{
			bool res = await this.wmi.InvokeGetAsync<byte>("GetNvThermalTarget") != 0;
			this.ThermalTargetSupported = true;
			return res;
		}
		catch (ManagementException)
		{
			this.ThermalTargetSupported = false;
			return false;
		}
	}

	public async Task SetThermalTargetEnabledAsync(bool value)
	{
		await this.wmi.InvokeSetAsync<byte>("SetNvThermalTarget", value ? (byte)1 : (byte)0);
	}
}