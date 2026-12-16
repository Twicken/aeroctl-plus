using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AeroCtl.UI.GameMode;
using AeroCtl.UI.Lighting;
using AeroCtl.UI.Limits;
using AeroCtl.UI.Monitoring;
using AeroCtl.UI.SoftwareFan;

namespace AeroCtl.UI;

/// <summary>
/// Contain the current state of the laptop for data binding and controls its various properties.
/// </summary>
public partial class AeroController : INotifyPropertyChanged
{
	#region Fields

	private SoftwareFanController swFanController;
	private readonly AutoStaticControl autoStaticControl;
	private readonly AsyncLocal<bool> updating;
	private bool loading;
	private readonly ConcurrentQueue<Func<Task>> updates;

	// Game mode.
	private readonly GameModeWatcher gameWatcher = new();
	private bool gameFanOverride;          // The user picked a different fan profile while the game was running.
	private bool gameThermalOverride;      // The user changed the thermal target while the game was running.
	private bool? pendingThermalTarget;    // Thermal target to apply after the fan profile (fan profiles change it).
	private bool? thermalTargetChoice;     // The user's remembered thermal target choice (null = not chosen yet).

	// Performance limits.
	private readonly CpuFrequencyLimiter cpuLimiter;
	private readonly CpuEfficiency cpuEfficiency;
	private readonly GpuClockLimiter gpuLimiter = new();
	private readonly GpuTemperatureGovernor gpuGovernor = new();
	private readonly CpuTemperatureGovernor cpuGovernor = new();
	private readonly ThermalBalancer balancer = new();

	// Auto balance's own use of the thermal target (while gaming).
	private bool autoThermalOn;
	private DateTime autoThermalCpuBoundSince = DateTime.MaxValue;
	private DateTime autoThermalCoolSince = DateTime.MaxValue;
	private DateTime autoThermalOffAt = DateTime.MinValue;
	private DateTime autoThermalLastTick;
	private double autoThermalGpuUse = double.NaN;
	private bool gpuStateRead;
	private DateTime autoThermalHotSince = DateTime.MaxValue;
	private DateTime autoThermalLightSince = DateTime.MaxValue;
	private DateTime autoThermalOnAt;
	private bool gpuQueried;
	private double? lastGpuUse, lastGpuClock, lastCpuUse, lastCpuBusiest, lastCpuClock, lastGpuDieTemp;
	private DateTime lastCpuLimitLog = DateTime.MinValue;
	private DateTime lastGpuLimitLog = DateTime.MinValue;

	// Keyboard lighting.
	private readonly KeyboardLighting keyboard;

	// Throttle monitor.
	private readonly ThrottleMonitor throttleMonitor = new();
	private readonly CpuPowerReader cpuPower = new();
	private readonly System.Collections.Generic.Queue<(DateTime time, double watts)> powerHistory = new();
	private long temperatureTimestamp;
	private volatile bool gpuThermalThrottling;

	#endregion

	#region Aero

	/// <summary>
	/// The wrapped <see cref="Aero"/> instance.
	/// </summary>
	public Aero Aero { get; }

	#endregion

	#region StartMinimized

	private bool startMinimized;

	public bool StartMinimized
	{
		get => this.startMinimized;
		set
		{
			this.startMinimized = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.StartMinimized = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region BaseBoard

	private string baseBoard;

	public string BaseBoard
	{
		get => this.baseBoard;
		private set
		{
			this.baseBoard = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region Sku

	private string sku;

	public string Sku
	{
		get => this.sku;
		private set
		{
			this.sku = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region BiosVersion

	private string biosVersion;

	public string BiosVersion
	{
		get => this.biosVersion;
		private set
		{
			this.biosVersion = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region SerialNumber

	private string serialNumber;

	public string SerialNumber
	{
		get => this.serialNumber;
		private set
		{
			this.serialNumber = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region KeyboardFWVersion

	private Version keyboardFwVersion;

	public Version KeyboardFwVersion
	{
		get => this.keyboardFwVersion;
		private set
		{
			this.keyboardFwVersion = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region CpuTemperature

	private double cpuTemperature;

	public double CpuTemperature
	{
		get => this.cpuTemperature;
		private set
		{
			this.cpuTemperature = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region GpuTemperature

	private double gpuTemperature;

	public double GpuTemperature
	{
		get => this.gpuTemperature;
		private set
		{
			this.gpuTemperature = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.GpuTemperatureText));
		}
	}

	#endregion

	#region FanRpm1

	private int fanRpm1;

	public int FanRpm1
	{
		get => this.fanRpm1;
		private set
		{
			this.fanRpm1 = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region FanRpm2

	private int fanRpm2;

	public int FanRpm2
	{
		get => this.fanRpm2;
		private set
		{
			this.fanRpm2 = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region FanPwm

	private double fanPwm;

	public double FanPwm
	{
		get => this.fanPwm;
		private set
		{
			this.fanPwm = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region DisplayBrightness

	private int displayBrightness;

	public int DisplayBrightness
	{
		get => this.displayBrightness;
		set
		{
			this.displayBrightness = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.Aero.Display.Brightness = value;
		}
	}

	#endregion

	#region AutoStaticControl

	public bool AutoStaticControl
	{
		get => this.autoStaticControl.IsEnabled;
		set
		{
			this.autoStaticControl.IsEnabled = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.AutoStaticControl = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region WifiEnabled

	private bool? wifiEnabled;

	public bool? WifiEnabled
	{
		get => this.wifiEnabled;
		set
		{
			this.wifiEnabled = value;
			this.OnPropertyChanged();

			if (this.updating.Value) return;
			if (!value.HasValue) return;

			bool en = value.Value;
			this.updates.Enqueue(async () => await this.Aero.SetWifiEnabledAsync(en));
		}
	}

	#endregion

	#region CameraEnabled

	private bool? cameraEnabled;

	public bool? CameraEnabled
	{
		get => this.cameraEnabled;
		set
		{
			this.cameraEnabled = value;
			this.OnPropertyChanged();

			if (this.updating.Value) return;
			if (!value.HasValue) return;

			bool en = value.Value;
			this.updates.Enqueue(async () => await this.Aero.SetCameraEnabledAsync(en));
		}
	}

	#endregion

	#region SleepUsbCharge

	private bool? sleepUsbCharge;

	public bool? SleepUsbCharge
	{
		get => this.sleepUsbCharge;
		set
		{
			this.sleepUsbCharge = value;
			this.OnPropertyChanged();

			if (this.updating.Value) return;
			if (!value.HasValue) return;

			bool en = value.Value;
			this.updates.Enqueue(async () => await this.Aero.SetSleepUsbCharge(en));
		}
	}

	private bool sleepUsbChargeSupported;

	public bool SleepUsbChargeSupported
	{
		get => this.sleepUsbChargeSupported;
		private set
		{
			this.sleepUsbChargeSupported = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region HibernationUsbCharge

	private bool? hibernationUsbCharge;

	public bool? HibernationUsbCharge
	{
		get => this.hibernationUsbCharge;
		set
		{
			this.hibernationUsbCharge = value;
			this.OnPropertyChanged();

			if (this.updating.Value) return;
			if (!value.HasValue) return;

			bool en = value.Value;
			this.updates.Enqueue(async () => await this.Aero.SetHibernationUsbCharge(en));
		}
	}

	private bool hibernationUsbChargeSupported;

	public bool HibernationUsbChargeSupported
	{
		get => this.hibernationUsbChargeSupported;
		private set
		{
			this.hibernationUsbChargeSupported = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region BluetoothEnabled

	private bool bluetoothEnabled;

	public bool BluetoothEnabled
	{
		get => this.bluetoothEnabled;
		set
		{
			this.bluetoothEnabled = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.updates.Enqueue(() => this.Aero.Bluetooth.SetEnabledAsync(value));
		}
	}

	#endregion

	#region PowerLineStatus

	private BatteryState batteryState;

	public BatteryState BatteryState
	{
		get => this.batteryState;
		private set
		{
			this.batteryState = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region BatteryString

	public string BatteryString
	{
		get
		{
			StringBuilder str = new StringBuilder();

			str.Append("Charge: ");
			str.Append(this.BatteryChargePercent);
			str.Append(" % (");
			str.Append(this.BatteryCharge.ToString("F1", CultureInfo.InvariantCulture));
			str.Append(" Wh");

			if (Math.Abs(this.BatteryChargeRate) > 0.0)
			{
				str.Append(" +");
				str.Append(this.batteryChargeRate.ToString("F1", CultureInfo.InvariantCulture));
				str.Append(" W");
			}

			if (Math.Abs(this.BatteryDischargeRate) > 0.0)
			{
				str.Append(" -");
				str.Append(this.BatteryDischargeRate.ToString("F1", CultureInfo.InvariantCulture));
				str.Append(" W");
			}

			if (Math.Abs(this.BatteryVoltage) > 0.0)
			{
				str.Append(" @ ");
				str.Append(this.BatteryVoltage.ToString("F2", CultureInfo.InvariantCulture));
				str.Append(" V");
			}

			str.Append(")");

			return str.ToString();
		}
	}

	#endregion

	#region BatteryCycles

	private int? batteryCycles;

	public int? BatteryCycles
	{
		get => this.batteryCycles;
		private set
		{
			this.batteryCycles = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryChargePercent

	private int batteryChargePercent;

	public int BatteryChargePercent
	{
		get => this.batteryChargePercent;
		private set
		{
			this.batteryChargePercent = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryCharge

	private double batteryCharge;

	public double BatteryCharge
	{
		get => this.batteryCharge;
		private set
		{
			this.batteryCharge = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryChargeRate

	private double batteryChargeRate;

	public double BatteryChargeRate
	{
		get => this.batteryChargeRate;
		private set
		{
			this.batteryChargeRate = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryDischargeRate

	private double batteryDischargeRate;

	public double BatteryDischargeRate
	{
		get => this.batteryDischargeRate;
		private set
		{
			this.batteryDischargeRate = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryVoltage

	private double batteryVoltage;

	public double BatteryVoltage
	{
		get => this.batteryVoltage;
		private set
		{
			this.batteryVoltage = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.BatteryString));
		}
	}

	#endregion

	#region BatteryHealth

	private int? batteryHealth;

	public int? BatteryHealth
	{
		get => this.batteryHealth;
		private set
		{
			this.batteryHealth = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region SmartCharge

	private bool smartCharge;

	public bool SmartCharge
	{
		get => this.smartCharge;
		set
		{
			this.smartCharge = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.updates.Enqueue(() => this.Aero.Battery.SetSmargeChargeAsync(value));
		}
	}

	#endregion

	#region ChargeStopEnabled

	private bool chargeStopEnabled;

	public bool ChargeStopEnabled
	{
		get => this.chargeStopEnabled;
		set
		{
			this.chargeStopEnabled = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.updates.Enqueue(() => this.Aero.Battery.SetChargePolicyAsync(value ? ChargePolicy.CustomStop : ChargePolicy.Full));

			if (!this.loading && !this.updating.Value)
			{
				AeroSettings.Default.ChargeStop = this.ChargeStopEnabled ? this.ChargeStop : -1;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region ChargeStop

	private int chargeStop;

	public int ChargeStop
	{
		get => this.chargeStop;
		set
		{
			this.chargeStop = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.updates.Enqueue(() => this.Aero.Battery.SetChargeStopAsync(value));

			if (!this.loading && !this.updating.Value)
			{
				AeroSettings.Default.ChargeStop = this.ChargeStopEnabled ? this.ChargeStop : -1;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region FanProfileInvalid

	private bool fanProfileInvalid;

	public bool FanProfileInvalid
	{
		get => this.fanProfileInvalid;
		set
		{
			this.fanProfileInvalid = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region FanProfile

	private FanProfile fanProfile;

	public FanProfile FanProfile
	{
		get => this.fanProfile;
		set
		{
			this.fanProfile = value;
			this.OnPropertyChanged();

			this.FanProfileInvalid = true;

			if (!this.loading)
			{
				// Picking a fan profile while a game is running overrides game mode's fan profile for this game.
				if (this.gameWatcher.IsActive)
					this.gameFanOverride = true;

				AeroSettings.Default.FanProfile = (int)value;
				AeroSettings.Save();
			}

			this.raiseFanViews();
			this.onGameStateChanged();
		}
	}

	/// <summary>
	/// The fan profile that is actually applied: the game fan profile while game mode is on, otherwise <see cref="FanProfile"/>.
	/// </summary>
	public FanProfile EffectiveFanProfile =>
		this.gameWatcher.IsActive && !this.gameFanOverride ? this.gameFanProfile : this.fanProfile;

	/// <summary>
	/// The fan profile running now, and why, for the Fans section and the Status tab.
	/// </summary>
	public string FanNowText
	{
		get
		{
			string name = FanProfiles.Name(this.EffectiveFanProfile);

			if (!this.gameWatcher.IsActive)
				return name;

			return this.gameFanOverride ? $"{name} (picked during the game)" : $"{name} (game mode)";
		}
	}

	#endregion

	#region FanException

	private Exception fanException;

	public Exception FanException
	{
		get => this.fanException;
		set
		{
			this.fanException = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region FanProfileAlt

	private FanProfile fanProfileAlt;

	public FanProfile FanProfileAlt
	{
		get => this.fanProfileAlt;
		set
		{
			this.fanProfileAlt = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.FanProfileAlt = (int)value;
				AeroSettings.Save();
			}

			this.raiseFanViews();
		}
	}

	#endregion

	#region Fan settings shown under each choice

	// The Fans section shows the settings of each choice (fixed speed, auto adjustment, firmware curve, custom
	// curves) right under it. They're shared by all three drop-downs, so each is shown only once, under the first one
	// that picks it. Silent and Anti-throttle are fixed presets, so they get a short description instead.
	public bool FanNormalFixed => this.fanProfile == FanProfile.Fixed;
	public bool FanNormalAuto => this.fanProfile == FanProfile.Auto;
	public bool FanNormalHardware => this.fanProfile == FanProfile.Custom;
	public bool FanNormalCurve1 => this.fanProfile == FanProfile.Curve1;
	public bool FanNormalCurve2 => this.fanProfile == FanProfile.Curve2;
	public bool FanGameFixed => this.gameFanProfile == FanProfile.Fixed && !this.FanNormalFixed;
	public bool FanGameAuto => this.gameFanProfile == FanProfile.Auto && !this.FanNormalAuto;
	public bool FanGameHardware => this.gameFanProfile == FanProfile.Custom && !this.FanNormalHardware;
	public bool FanGameCurve1 => this.gameFanProfile == FanProfile.Curve1 && !this.FanNormalCurve1;
	public bool FanGameCurve2 => this.gameFanProfile == FanProfile.Curve2 && !this.FanNormalCurve2;
	public bool FanAltFixed => this.fanProfileAlt == FanProfile.Fixed && !this.FanNormalFixed && !this.FanGameFixed;
	public bool FanAltAuto => this.fanProfileAlt == FanProfile.Auto && !this.FanNormalAuto && !this.FanGameAuto;
	public bool FanAltHardware => this.fanProfileAlt == FanProfile.Custom && !this.FanNormalHardware && !this.FanGameHardware;
	public bool FanAltCurve1 => this.fanProfileAlt == FanProfile.Curve1 && !this.FanNormalCurve1 && !this.FanGameCurve1;
	public bool FanAltCurve2 => this.fanProfileAlt == FanProfile.Curve2 && !this.FanNormalCurve2 && !this.FanGameCurve2;
	public string FanNormalNote => presetNote(this.fanProfile);
	public string FanGameNote => presetNote(this.gameFanProfile);
	public string FanAltNote => presetNote(this.fanProfileAlt);

	private static string presetNote(FanProfile profile) => profile switch
	{
		FanProfile.Silent => "Fans off until about 55 °C, then a slow, gentle ramp.",
		FanProfile.AntiThrottle => "Ramps up early and reaches full speed before the CPU or GPU throttles.",
		_ => null,
	};

	private void raiseFanViews()
	{
		foreach (string name in new[]
		         {
			         nameof(this.FanNormalFixed), nameof(this.FanNormalAuto), nameof(this.FanNormalHardware),
			         nameof(this.FanNormalCurve1), nameof(this.FanNormalCurve2), nameof(this.FanNormalNote),
			         nameof(this.FanGameFixed), nameof(this.FanGameAuto), nameof(this.FanGameHardware),
			         nameof(this.FanGameCurve1), nameof(this.FanGameCurve2), nameof(this.FanGameNote),
			         nameof(this.FanAltFixed), nameof(this.FanAltAuto), nameof(this.FanAltHardware),
			         nameof(this.FanAltCurve1), nameof(this.FanAltCurve2), nameof(this.FanAltNote),
		         })
			this.OnPropertyChanged(name);
	}

	#endregion

	#region FixedFanSpeed

	private double fixedFanSpeed = 0.25;

	public double FixedFanSpeed
	{
		get => this.fixedFanSpeed;
		set
		{
			this.fixedFanSpeed = value;
			this.OnPropertyChanged();

			this.FanProfileInvalid = true;

			if (!this.loading)
			{
				AeroSettings.Default.FixedFanSpeed = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region AutoFanAdjust

	private double autoFanAdjust = 0.25;

	public double AutoFanAdjust
	{
		get => this.autoFanAdjust;
		set
		{
			this.autoFanAdjust = value;
			this.OnPropertyChanged();

			this.FanProfileInvalid = true;

			if (!this.loading)
			{
				AeroSettings.Default.AutoFanAdjust = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region Custom fan curves

	private FanConfig customFanConfig1;

	/// <summary>
	/// The software fan's "Custom curve 1" (stored as SoftwareFanConfig: before 1.8 it was the gaming curve).
	/// </summary>
	public FanConfig CustomFanConfig1
	{
		get => this.customFanConfig1;
		set
		{
			this.customFanConfig1 = value;
			this.OnPropertyChanged();

			this.FanProfileInvalid = true;

			if (!this.loading)
			{
				AeroSettings.Default.SoftwareFanConfig = value;
				AeroSettings.Save();
			}
		}
	}

	private FanConfig customFanConfig2;

	/// <summary>
	/// The software fan's "Custom curve 2" (stored as DesktopFanConfig: before 1.8 it was the curve for when not gaming).
	/// </summary>
	public FanConfig CustomFanConfig2
	{
		get => this.customFanConfig2;
		set
		{
			this.customFanConfig2 = value;
			this.OnPropertyChanged();

			this.FanProfileInvalid = true;

			if (!this.loading)
			{
				AeroSettings.Default.DesktopFanConfig = value;
				AeroSettings.Save();
			}
		}
	}

	/// <summary>
	/// The curve and settings a software fan profile runs with.
	/// </summary>
	private FanConfig softwareFanConfigFor(FanProfile profile) => profile switch
	{
		FanProfile.Silent => FanConfig.CreateQuietPreset(),
		FanProfile.AntiThrottle => FanConfig.CreateAntiThrottlePreset(),
		FanProfile.Curve2 => this.customFanConfig2,
		_ => this.customFanConfig1,
	};

	#endregion

	#region GpuConfigAvailable

	private bool gpuConfigAvailable;

	public bool GpuConfigAvailable
	{
		get => this.gpuConfigAvailable;
		private set
		{
			this.gpuConfigAvailable = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region GpuAiBoost

	private bool gpuAiBoost;
	private bool gpuAiBoostSupported;

	public bool GpuAiBoost
	{
		get => this.gpuAiBoost;
		set
		{
			bool changed = this.gpuAiBoost != value;
			this.gpuAiBoost = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
			{
				if (changed)
					AeroLog.Write($"GPU boost/OC set to {(value ? "on" : "off")} by the user");
				this.updates.Enqueue(() => ((P7GpuController)this.Aero.Gpu).SetAiBoostEnabledAsync(value));
			}
		}
	}

	public bool GpuAiBoostSupported
	{
		get => this.gpuAiBoostSupported;
		private set
		{
			if (this.gpuAiBoostSupported == value) return;
			this.gpuAiBoostSupported = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region GpuAiBoost

	private bool gpuDynamicBoost;
	private bool gpuDynamicBoostSupported;

	public bool GpuDynamicBoost
	{
		get => this.gpuDynamicBoost;
		set
		{
			this.gpuDynamicBoost = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
				this.updates.Enqueue(() => ((P7GpuController)this.Aero.Gpu).SetDynamicBoostAsync(value));
		}
	}

	public bool GpuDynamicBoostSupported
	{
		get => this.gpuDynamicBoostSupported;
		private set
		{
			this.gpuDynamicBoostSupported = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region GpuPowerConfig

	private bool gpuPowerConfig;
	private bool gpuPowerConfigSupported;
	private bool? gpuTurboApplied;
	private string gpuPowerLimitText = "";

	/// <summary>
	/// GPU "Turbo" (+10 W NVIDIA power limit), kept per profile. Set in the firmware by
	/// <see cref="applyGpuTurboAsync"/> whenever it differs from what was last set there.
	/// </summary>
	public bool GpuPowerConfig
	{
		get => this.gpuPowerConfig;
		set
		{
			bool changed = this.gpuPowerConfig != value;
			this.gpuPowerConfig = value;
			this.OnPropertyChanged();

			if (!this.loading && !this.updating.Value)
			{
				AeroSettings.Default.GpuTurbo = value;
				AeroSettings.Save();
				if (changed)
					AeroLog.Write($"GPU Turbo (+10 W) turned {(value ? "on" : "off")} by the user");
			}
		}
	}

	/// <summary>
	/// The NVIDIA power limit right now (moves with Dynamic Boost; 10 W higher with Turbo).
	/// </summary>
	public string GpuPowerLimitText
	{
		get => this.gpuPowerLimitText;
		private set
		{
			if (this.gpuPowerLimitText == value)
				return;
			this.gpuPowerLimitText = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Sets Turbo again on the next update (after resume from sleep or hibernation).
	/// </summary>
	public void InvalidateGpuTurbo() => this.gpuTurboApplied = null;

	private async Task applyGpuTurboAsync(P7GpuController gpu)
	{
		if (!this.gpuPowerConfigSupported || this.gpuTurboApplied == this.gpuPowerConfig)
			return;

		bool value = this.gpuPowerConfig;
		bool first = this.gpuTurboApplied == null;
		this.gpuTurboApplied = value; // Not retried every second if the firmware refuses.
		try
		{
			await gpu.SetPowerConfigAsync(value);
			if (!first || value)
				AeroLog.Write($"GPU Turbo (+10 W) {(value ? "on" : "off")}");
		}
		catch (Exception ex)
		{
			AeroLog.Write($"GPU Turbo could not be set: {ex.GetBaseException().Message}");
		}
	}

	public bool GpuPowerConfigSupported
	{
		get => this.gpuPowerConfigSupported;
		private set
		{
			if (this.gpuPowerConfigSupported == value)
				return;
			this.gpuPowerConfigSupported = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region GpuThermalTarget

	private bool gpuThermalTarget;
	private bool gpuThermalTargetSupported;

	public bool GpuThermalTarget
	{
		get => this.gpuThermalTarget;
		set
		{
			bool changed = this.gpuThermalTarget != value;
			this.gpuThermalTarget = value;
			this.OnPropertyChanged();

			if (!this.updating.Value)
			{
				// The user ticked/unticked it: remember the choice so fan profile changes, sleep etc. can't undo it.
				if (this.gameWatcher.IsActive)
					this.gameThermalOverride = true;

				this.pendingThermalTarget = null;
				this.thermalTargetChoice = value;
				AeroSettings.Default.ThermalTarget = value;
				AeroSettings.Save();
				AeroLog.Write($"Thermal target set to {(value ? "on" : "off")} by the user");

				this.updates.Enqueue(() => ((P7GpuController)this.Aero.Gpu).SetThermalTargetEnabledAsync(value));
			}

			if (changed)
			{
				this.OnPropertyChanged(nameof(this.GameModeSummary));
				if (this.thermalTargetChoice == null)
					this.OnPropertyChanged(nameof(this.NormalThermalTarget));
			}
		}
	}

	/// <summary>
	/// The thermal target the user wants when not gaming (the "Normally" box). While gaming, game mode or auto
	/// balance may switch the actual setting (<see cref="GpuThermalTarget"/>) without changing this.
	/// </summary>
	public bool NormalThermalTarget
	{
		get => this.thermalTargetChoice ?? this.gpuThermalTarget;
		set
		{
			if (this.thermalTargetChoice == value)
				return;

			this.thermalTargetChoice = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.ThermalTarget = value;
				AeroSettings.Save();
				AeroLog.Write($"Normal thermal target set to {(value ? "on" : "off")} by the user");
			}

			this.requestThermalTarget();
		}
	}

	public bool GpuThermalTargetSupported
	{
		get => this.gpuThermalTargetSupported;
		private set
		{
			if (this.gpuThermalTargetSupported == value) return;
			this.gpuThermalTargetSupported = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.GameThermalTargetEditable));
			this.OnPropertyChanged(nameof(this.AutoThermalTargetEditable));
		}
	}

	#endregion

	#region Game mode

	private bool autoGameMode;

	/// <summary>
	/// Whether to switch to the game fan profile / thermal target automatically while a game is running.
	/// </summary>
	public bool AutoGameMode
	{
		get => this.autoGameMode;
		set
		{
			this.autoGameMode = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.AutoGameMode = value;
				AeroSettings.Save();
			}
		}
	}

	private FanProfile gameFanProfile = FanProfile.Gaming;

	/// <summary>
	/// Fan profile to use while a game is running.
	/// </summary>
	public FanProfile GameFanProfile
	{
		get => this.gameFanProfile;
		set
		{
			FanProfile before = this.EffectiveFanProfile;
			this.gameFanProfile = value;
			this.OnPropertyChanged();

			if (this.EffectiveFanProfile != before)
				this.FanProfileInvalid = true;

			if (!this.loading)
			{
				AeroSettings.Default.GameFanProfile = (int)value;
				AeroSettings.Save();
			}

			this.raiseFanViews();
			this.onGameStateChanged();
		}
	}

	private bool gameThermalTarget = true;

	/// <summary>
	/// Whether to turn on the aggressive thermal target while a game is running.
	/// </summary>
	public bool GameThermalTarget
	{
		get => this.gameThermalTarget;
		set
		{
			this.gameThermalTarget = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.GameThermalTarget = value;
				AeroSettings.Save();
			}
		}
	}

	/// <summary>
	/// Whether to detect games from GPU use (otherwise only listed games count).
	/// </summary>
	public bool GameDetectByGpu
	{
		get => this.gameWatcher.Detector.DetectByGpu;
		set
		{
			this.gameWatcher.Detector.DetectByGpu = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.GameDetectByGpu = value;
				AeroSettings.Save();
			}
		}
	}

	/// <summary>
	/// Apps (exe names) that switch to the profile in use while they run; they always count as games.
	/// </summary>
	public System.Collections.ObjectModel.ObservableCollection<string> GameList { get; } = new();

	/// <summary>
	/// Apps that never count as games.
	/// </summary>
	public System.Collections.ObjectModel.ObservableCollection<string> NotGameList { get; } = new();

	private void loadList(System.Collections.ObjectModel.ObservableCollection<string> list, string stored)
	{
		list.Clear();
		foreach (string name in GameDetector.ParseExeList(stored))
			list.Add(name);
	}

	private void saveGameLists()
	{
		AeroSettings s = AeroSettings.Default;
		if (!this.loading)
			s.Profiles[s.ActiveProfile].Apps = this.GameList.ToList();

		// Every profile's apps count as games (and switch to their profile).
		string[] all = s.Profiles.SelectMany(p => p.Apps).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		this.gameWatcher.Detector.GameExes = all;
		this.gameWatcher.Detector.NeverExes = this.NotGameList.ToArray();
		this.OnPropertyChanged(nameof(this.HasNotGames));
		this.refreshProfileTabs();

		if (this.loading)
			return;

		s.GameExeList = string.Join(", ", all); // For older versions, which read this list.
		s.NotGameList = string.Join(", ", this.NotGameList);
		AeroSettings.Save();
	}

	public bool HasNotGames => this.NotGameList.Count > 0;

	/// <summary>
	/// Adds an app to the games list (and takes it off the "not games" list).
	/// </summary>
	public void AddGame(string name)
	{
		name = GameDetector.ParseExeList(name).FirstOrDefault();
		if (name == null)
			return;

		this.removeFrom(this.NotGameList, name);

		// An app belongs to one profile only: take it off any other.
		AeroSettings s = AeroSettings.Default;
		for (int i = 0; i < s.Profiles.Count; i++)
		{
			if (i != s.ActiveProfile && s.Profiles[i].Apps.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) > 0)
				AeroLog.Write($"{name} moved from the {s.Profiles[i].Name} profile");
		}

		if (!this.GameList.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
			this.GameList.Add(name);

		this.saveGameLists();
		this.gameWatcher.CheckSoon();
		AeroLog.Write($"{name} now uses the {this.ProfileName} profile");
	}

	public void RemoveGame(string name)
	{
		this.removeFrom(this.GameList, name);
		this.saveGameLists();
	}

	public void RemoveNotGame(string name)
	{
		this.removeFrom(this.NotGameList, name);
		this.saveGameLists();
	}

	#region Profiles

	/// <summary>
	/// A tab at the top of the window.
	/// </summary>
	public sealed record ProfileTab(int Index, string Name, bool IsActive, bool CanDelete, string ToolTip);

	/// <summary>
	/// A choice in the "new profile" list: a running app (the profile is then used for it), or a blank profile.
	/// </summary>
	public sealed record NewProfileChoice(string Exe, string Label);

	private bool profilesStarted;

	private IReadOnlyList<ProfileTab> profileTabs = Array.Empty<ProfileTab>();

	/// <summary>
	/// One tab per profile, the default profile first.
	/// </summary>
	public IReadOnlyList<ProfileTab> ProfileTabs
	{
		get => this.profileTabs;
		private set
		{
			this.profileTabs = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Name of the profile in use.
	/// </summary>
	public string ProfileName => AeroSettings.Default.Profiles[AeroSettings.Default.ActiveProfile].Name;

	/// <summary>
	/// Whether the profile in use is the default one (which can't be renamed or deleted).
	/// </summary>
	public bool ProfileIsDefault => AeroSettings.Default.ActiveProfile == 0;

	/// <summary>
	/// Whether the profile in use can be renamed (all but the default one).
	/// </summary>
	public bool ProfileCanEdit => !this.ProfileIsDefault;

	/// <summary>
	/// The profile in use's name, for editing (the default profile's can't be changed).
	/// </summary>
	public string ProfileNameEdit
	{
		get => this.ProfileName;
		set
		{
			AeroSettings s = AeroSettings.Default;
			string name = value?.Trim();
			if (s.ActiveProfile == 0 || string.IsNullOrEmpty(name) || name == this.ProfileName)
			{
				this.OnPropertyChanged();
				return;
			}

			AeroLog.Write($"Profile {this.ProfileName} renamed to {name}");
			s.Profiles[s.ActiveProfile].Name = name;
			AeroSettings.Save();
			this.refreshProfileTabs();
		}
	}

	/// <summary>
	/// What the "used for" list does, for the profile in use.
	/// </summary>
	public string ProfileAppsHint => this.ProfileIsDefault
		? "Games and apps that aren't in another profile use this profile. Apps listed here always switch game mode on."
		: "While one of these runs, AeroCtl switches to this profile (and game mode on). An app can only be in one profile.";

	private void refreshProfileTabs()
	{
		AeroSettings s = AeroSettings.Default;
		List<ProfileTab> tabs = new();
		for (int i = 0; i < s.Profiles.Count; i++)
		{
			SettingsProfile p = s.Profiles[i];
			string apps = p.Apps.Count > 0 ? string.Join(", ", p.Apps) : null;
			string tip = i == 0
				? "Used when you pick it, and for games that aren't in another profile." + (apps != null ? $" Always treated as games: {apps}." : "")
				: apps != null ? $"Used when you pick it, and while {apps} runs." : "Used when you pick it.";
			if (i == s.ActiveProfile && i != this.baseProfileIndex)
				tip += $" In use now because {this.gameWatcher.GameName ?? "an app"} is running; back to {this.afterGameProfileName} when it closes.";
			tabs.Add(new ProfileTab(i, p.Name, i == s.ActiveProfile, i != 0, tip));
		}

		this.ProfileTabs = tabs;
		this.OnPropertyChanged(nameof(this.ProfileName));
		this.OnPropertyChanged(nameof(this.ProfileNameEdit));
		this.OnPropertyChanged(nameof(this.ProfileIsDefault));
		this.OnPropertyChanged(nameof(this.ProfileCanEdit));
		this.OnPropertyChanged(nameof(this.ProfileAppsHint));
	}

	private int baseProfileIndex => Math.Clamp(AeroSettings.Default.BaseProfile, 0, AeroSettings.Default.Profiles.Count - 1);

	/// <summary>
	/// After loading the settings: tabs, and (first time only) back to the profile picked by hand if AeroCtl last
	/// closed while an app's own profile was in use.
	/// </summary>
	private void refreshProfiles()
	{
		this.refreshProfileTabs();

		if (this.profilesStarted)
			return;

		this.profilesStarted = true;
		if (AeroSettings.Default.ActiveProfile != this.baseProfileIndex)
			this.switchProfile(this.baseProfileIndex, "AeroCtl started", true);
	}

	/// <summary>
	/// Switches to a profile picked by hand (its tab clicked). It stays in use until another one is picked or a game
	/// starts (then the game's profile, or Default; afterwards see <see cref="ReturnToDefaultAfterGame"/>).
	/// </summary>
	public void SelectProfile(int index)
	{
		AeroSettings s = AeroSettings.Default;
		if (index < 0 || index >= s.Profiles.Count)
			return;

		s.BaseProfile = index;
		this.switchProfile(index, "picked by you", true);
	}

	/// <summary>
	/// When a game or app starts: use the profile it's in, or the default one.
	/// </summary>
	private void profileForApp(string exe)
	{
		AeroSettings s = AeroSettings.Default;
		int index = s.Profiles.FindIndex(p => p.Apps.Any(a => string.Equals(a, exe, StringComparison.OrdinalIgnoreCase)));
		if (index < 0)
			index = 0;

		this.switchProfile(index, $"{exe} started", true);
	}

	/// <summary>
	/// When the game or app has closed: back to the default profile, or (if the user said so) the one picked by hand.
	/// </summary>
	private void profileAfterApp()
	{
		if (AeroSettings.Default.ReturnToDefaultAfterGame)
			AeroSettings.Default.BaseProfile = 0;
		this.switchProfile(this.baseProfileIndex, "game closed", true);
	}

	/// <summary>
	/// Whether to switch to the default profile when a game closes (otherwise back to the profile picked by hand).
	/// </summary>
	public bool ReturnToDefaultAfterGame
	{
		get => AeroSettings.Default.ReturnToDefaultAfterGame;
		set
		{
			AeroSettings.Default.ReturnToDefaultAfterGame = value;
			AeroSettings.Save();
			this.OnPropertyChanged();
			this.refreshProfileTabs();
		}
	}

	private string afterGameProfileName => AeroSettings.Default.ReturnToDefaultAfterGame
		? "Default"
		: AeroSettings.Default.Profiles[this.baseProfileIndex].Name;

	/// <summary>
	/// Makes a profile the one in use: all its settings are loaded and applied.
	/// </summary>
	/// <param name="keepCurrent">Save the current settings into the profile in use first (not when it was just deleted).</param>
	private void switchProfile(int index, string why, bool keepCurrent)
	{
		AeroSettings s = AeroSettings.Default;
		if (index == s.ActiveProfile && keepCurrent)
		{
			AeroSettings.Save();
			this.refreshProfileTabs();
			return;
		}

		if (keepCurrent)
			AeroSettings.Save(); // The current settings go into the profile in use.

		s.ActiveProfile = index;
		s.RestoreProfile(s.Profiles[index].Settings);
		AeroSettings.Save();

		// Loads every setting into the window; the fans, limits, keyboard, display and battery follow from there.
		this.Load();

		this.gpuGovernor.Reset();
		this.cpuGovernor.Reset();
		this.cpuSaver.Reset();
		this.balancer.Reset();
		this.resetAutoThermal();
		this.requestThermalTarget();
		this.keyboard.Invalidate();
		this.OnPropertyChanged(nameof(this.GameModeSummary));

		AeroLog.Write($"Profile {s.Profiles[index].Name} in use ({why})");
	}

	/// <summary>
	/// Running apps for a new profile, with a blank profile first.
	/// </summary>
	public async Task<IReadOnlyList<NewProfileChoice>> GetNewProfileChoicesAsync()
	{
		List<NewProfileChoice> choices = new() { new NewProfileChoice(null, "Blank profile (add games or apps later)") };
		foreach (GameDetector.RunningApp app in await this.GetRunningAppsAsync())
			choices.Add(new NewProfileChoice(app.Name, app.Label));
		return choices;
	}

	/// <summary>
	/// Adds a profile, starting as a copy of the settings in use, and switches to it. With an app, the profile is
	/// named after it and used whenever it runs.
	/// </summary>
	public void AddProfile(string exe)
	{
		AeroSettings s = AeroSettings.Default;
		exe = exe == null ? null : GameDetector.ParseExeList(exe).FirstOrDefault();

		string name = exe;
		if (name == null)
		{
			int n = s.Profiles.Count + 1;
			while (s.Profiles.Any(p => p.Name == $"Profile {n}"))
				n++;
			name = $"Profile {n}";
		}

		AeroSettings.Save();
		SettingsProfile profile = new() { Name = name, Settings = s.CaptureProfile() };
		s.Profiles.Add(profile);
		AeroLog.Write($"Profile {name} added (a copy of {this.ProfileName})");
		this.SelectProfile(s.Profiles.Count - 1);

		if (exe != null)
			this.AddGame(exe);
	}

	/// <summary>
	/// Deletes a profile (not the default one). Its apps then use the default profile.
	/// </summary>
	public void DeleteProfile(int index)
	{
		AeroSettings s = AeroSettings.Default;
		if (index <= 0 || index >= s.Profiles.Count)
			return;

		string name = s.Profiles[index].Name;
		bool wasActive = index == s.ActiveProfile;
		s.Profiles.RemoveAt(index);
		AeroLog.Write($"Profile {name} deleted");

		if (s.BaseProfile == index)
			s.BaseProfile = 0;
		else if (s.BaseProfile > index)
			s.BaseProfile--;

		if (wasActive)
		{
			// Its settings go with it: switch without saving them anywhere.
			s.ActiveProfile = -1;
			int next = 0;
			if (this.gameWatcher.IsActive && this.gameWatcher.GameName is string game)
			{
				next = s.Profiles.FindIndex(p => p.Apps.Any(a => string.Equals(a, game, StringComparison.OrdinalIgnoreCase)));
				if (next < 0)
					next = 0;
			}
			else
			{
				next = this.baseProfileIndex;
			}

			this.switchProfile(next, "the profile in use was deleted", false);
		}
		else
		{
			if (s.ActiveProfile > index)
				s.ActiveProfile--;
			AeroSettings.Save();
			this.saveGameLists();
		}
	}

	#endregion

	/// <summary>
	/// The running "game" isn't a game: remember that and turn game mode off.
	/// </summary>
	public void MarkCurrentNotAGame()
	{
		if (this.gameWatcher.GameName is not string name)
			return;

		this.removeFrom(this.GameList, name);
		foreach (SettingsProfile p in AeroSettings.Default.Profiles)
			p.Apps.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
		if (!this.NotGameList.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
			this.NotGameList.Add(name);

		this.saveGameLists();
		this.gameWatcher.CheckSoon();
		AeroLog.Write($"{name} marked as not a game");
	}

	private void removeFrom(System.Collections.ObjectModel.ObservableCollection<string> list, string name)
	{
		foreach (string n in list.Where(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)).ToList())
			list.Remove(n);
	}

	/// <summary>
	/// Running apps the user can add to the games list.
	/// </summary>
	public Task<IReadOnlyList<GameDetector.RunningApp>> GetRunningAppsAsync() => Task.Run(() => this.gameWatcher.Detector.GetRunningApps());

	private string gameModeStatus = "Off";

	public string GameModeStatus
	{
		get => this.gameModeStatus;
		private set
		{
			if (this.gameModeStatus == value)
				return;

			this.gameModeStatus = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Whether game mode is currently active.
	/// </summary>
	public bool GameModeActive => this.gameWatcher.IsActive;

	/// <summary>
	/// One-line summary shown in the fan section while game mode is active, otherwise null.
	/// </summary>
	public string GameModeSummary
	{
		get
		{
			if (!this.gameWatcher.IsActive)
				return null;

			string fans = this.gameFanOverride
				? $"your choice ({describeProfile(this.fanProfile)})"
				: describeProfile(this.gameFanProfile);

			string thermal;
			if (!this.gpuThermalTargetSupported)
				thermal = "";
			else if (this.gpuThermalTarget)
				thermal = this.autoThermalOn ? ", thermal target on (auto)" : ", aggressive thermal target on";
			else if (this.autoBalance && this.autoBalanceThermalTarget && this.BalanceAllowsCpuSlowing && !this.gameThermalOverride)
				thermal = $", thermal target off (last resort: comes on if the GPU is the bottleneck, at {this.balancerGpuTarget - 2} °C with the fans at full)";
			else
				thermal = "";

			string undervolt = this.offsetActive ? $", GPU undervolt +{this.offsetApplied} MHz" : "";
			return $"🎮 Game mode for {this.gameWatcher.GameName} ({this.ProfileName} profile): fans on {fans}{thermal}{undervolt}.";
		}
	}

	/// <summary>
	/// Set when the running game uses the Intel graphics instead of the NVIDIA GPU, otherwise null.
	/// </summary>
	public string GameGpuHint
	{
		get
		{
			if (!this.gameWatcher.IsActive || this.gameWatcher.GameGpu != GpuKind.Intel)
				return null;

			return this.gpuPreferenceSetFor == this.gameWatcher.GamePid
				? $"{this.gameWatcher.GameName} will use the NVIDIA GPU the next time it starts."
				: $"{this.gameWatcher.GameName} is running on the Intel graphics, not the NVIDIA GPU. Fine for light games; heavier games run much better on the NVIDIA GPU.";
		}
	}

	/// <summary>
	/// Whether the "use the NVIDIA GPU" button should be offered.
	/// </summary>
	public bool CanSetGameGpuPreference =>
		this.gameWatcher.IsActive && this.gameWatcher.GameGpu == GpuKind.Intel && this.gpuPreferenceSetFor != this.gameWatcher.GamePid;

	private int? gpuPreferenceSetFor;

	/// <summary>
	/// Tells Windows to run the current game on the NVIDIA GPU (same as Settings > System > Display > Graphics >
	/// High performance). Takes effect the next time the game starts.
	/// </summary>
	public string SetGameGpuPreference()
	{
		if (this.gameWatcher.GamePid is not int pid)
			return "No game is running.";

		string path = GameDetector.GetProcessPath(pid);
		if (string.IsNullOrEmpty(path))
			return "Couldn't find where the game's exe is.";

		try
		{
			using Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
			string existing = key.GetValue(path) as string ?? "";

			// Keep other per-app settings Windows stores in the same value (e.g. Auto HDR).
			List<string> parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries)
				.Where(p => !p.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
				.ToList();
			parts.Add("GpuPreference=2");
			key.SetValue(path, string.Join(";", parts) + ";", Microsoft.Win32.RegistryValueKind.String);

			this.gpuPreferenceSetFor = pid;
			this.OnPropertyChanged(nameof(this.GameGpuHint));
			this.OnPropertyChanged(nameof(this.CanSetGameGpuPreference));
			AeroLog.Write($"GPU preference set to NVIDIA (high performance) for {path}");
			return $"Done. Restart {this.gameWatcher.GameName} to switch it to the NVIDIA GPU.";
		}
		catch (Exception ex)
		{
			return $"Couldn't set it: {ex.Message}";
		}
	}

	/// <summary>
	/// Raised with a short message when game mode turns on or off.
	/// </summary>
	public event EventHandler<string> GameModeChanged;

	private static string describeProfile(FanProfile profile) => FanProfiles.Name(profile);

	/// <summary>
	/// A fan profile's name as the window shows it.
	/// </summary>
	public static string FanProfileName(FanProfile profile) => FanProfiles.Name(profile);

	private void onGameStateChanged()
	{
		this.OnPropertyChanged(nameof(this.GameModeActive));
		this.OnPropertyChanged(nameof(this.EffectiveFanProfile));
		this.OnPropertyChanged(nameof(this.FanNowText));
		this.OnPropertyChanged(nameof(this.GameModeSummary));
		this.OnPropertyChanged(nameof(this.GameGpuHint));
		this.OnPropertyChanged(nameof(this.CanSetGameGpuPreference));
	}

	/// <summary>
	/// Works out which thermal target should be in force now and queues it to be applied after the fan profile.
	/// </summary>
	private void requestThermalTarget()
	{
		bool? desired = this.thermalTargetChoice;

		if (this.gameWatcher.IsActive && !this.gameThermalOverride)
		{
			if (this.autoBalance && this.autoBalanceThermalTarget)
				desired = this.autoThermalOn || this.thermalTargetChoice == true; // Auto balance decides (see updateAutoThermalTarget).
			else if (this.gameThermalTarget)
				desired = true;
		}

		if (desired != null)
			this.pendingThermalTarget = desired;
	}

	/// <summary>
	/// GPU temperature auto balance aims for.
	/// </summary>
	private int balancerGpuTarget => this.gpuTempTargetGaming > 0 ? this.gpuTempTargetGaming : nvidiaGpuLimit;

	/// <summary>
	/// CPU temperature auto balance aims for ("No limit" = Intel's own limit).
	/// </summary>
	private int balancerCpuTarget => this.cpuTempTarget > 0 ? this.cpuTempTarget : intelCpuLimit;

	// Where the chips slow themselves down: NVIDIA's limit on the Aero 15 XC's RTX 3070, Intel's TjMax.
	private const int nvidiaGpuLimit = 87;
	private const int intelCpuLimit = 100;

	private void resetAutoThermal()
	{
		this.autoThermalOn = false;
		this.autoThermalOffAt = DateTime.MinValue;
		this.autoThermalGpuUse = double.NaN;
		this.autoThermalHotSince = DateTime.MaxValue;
		this.autoThermalLightSince = DateTime.MaxValue;
	}

	/// <summary>
	/// Auto balance's last resort: the aggressive thermal target, which holds the CPU to about 14 W (~2 GHz) and so
	/// leaves the shared cooling and Dynamic Boost's power to the GPU. Great for games the GPU limits (Path of Exile
	/// 2), bad for games one CPU thread limits (Rocket League at high frame rates), so:
	/// - on only when the GPU is the bottleneck (busy on average, not a brief spike), near its limit, and the fans are
	///   already at full speed (fans first);
	/// - off again when the GPU stops being the bottleneck, or when it has cooled well below its limit while the fans
	///   have room to slow down (it isn't needed any more);
	/// - after switching off, not back on for 2 minutes unless NVIDIA's own heat limit hits.
	/// </summary>
	private void updateAutoThermalTarget(int gpuTarget)
	{
		DateTime now = DateTime.UtcNow;
		double temp = this.GpuTemperature;
		double use = this.lastGpuUse ?? 0.0;

		// GPU use averaged over about 15 s, so a busy moment doesn't count as "GPU-limited".
		double dt = this.autoThermalLastTick == default ? 1.0 : Math.Clamp((now - this.autoThermalLastTick).TotalSeconds, 0.1, 10.0);
		this.autoThermalLastTick = now;
		this.autoThermalGpuUse = double.IsNaN(this.autoThermalGpuUse)
			? use
			: this.autoThermalGpuUse + (1.0 - Math.Exp(-dt / 15.0)) * (use - this.autoThermalGpuUse);

		if (!this.autoBalanceThermalTarget || !this.GpuThermalTargetSupported || this.gameThermalOverride || this.thermalTargetChoice == true
		    || !this.BalanceAllowsCpuSlowing)
			return;

		double avgUse = this.autoThermalGpuUse;
		bool cpuLimited = this.balancer.CpuLimited;
		bool gpuBound = avgUse >= 85.0 && !cpuLimited;

		// GPU with spare capacity (e.g. Rocket League): auto balance trims the CPU to cool the GPU; the thermal target
		// (the CPU at ~14 W) is only for when the CPU is already at its lowest and the GPU is still too hot.
		bool shareSpent = this.balancer.CpuShareAtFloor;
		bool needsHelp = gpuBound || shareSpent;
		bool nvidiaLimit = needsHelp && this.gpuThermalThrottling && temp >= gpuTarget - 6;

		// With a hardware fan profile there's no way to tell; assume the firmware is doing what it can.
		bool fansMaxed = this.swFanController is not { } fan || double.IsNaN(fan.CurrentSpeed) || fan.CurrentSpeed >= 0.95;

		if (!this.autoThermalOn)
		{
			bool heldBack = this.balancer.GpuEased;
			bool hot = fansMaxed && (gpuBound && (nvidiaLimit || temp >= gpuTarget - 2 || heldBack)
				|| shareSpent && (nvidiaLimit || temp >= Math.Min(gpuTarget, 83) + 1));
			if (now - this.autoThermalOffAt < TimeSpan.FromMinutes(2) && !nvidiaLimit)
				hot = false;

			if (!hot)
			{
				this.autoThermalHotSince = DateTime.MaxValue;
				return;
			}

			if (this.autoThermalHotSince == DateTime.MaxValue)
				this.autoThermalHotSince = now;

			if (nvidiaLimit || now - this.autoThermalHotSince >= TimeSpan.FromSeconds(10))
			{
				this.autoThermalOn = true;
				this.autoThermalOnAt = now;
				this.autoThermalLightSince = DateTime.MaxValue;
				this.autoThermalCpuBoundSince = DateTime.MaxValue;
				this.autoThermalCoolSince = DateTime.MaxValue;
				string why = nvidiaLimit ? ", at NVIDIA's heat limit" : temp < gpuTarget - 2 ? ", GPU clock being held back" : "";
				AeroLog.Write($"Auto balance: thermal target on (GPU {temp:F0} °C, {avgUse:F0}% busy, fans at full{why})");
				this.OnPropertyChanged(nameof(this.GameModeSummary));
				this.requestThermalTarget();
			}

			return;
		}

		bool minOnTime = now - this.autoThermalOnAt >= TimeSpan.FromSeconds(60);

		// The GPU has had spare capacity for a while and auto balance can cool it by trimming the CPU (it's above its
		// lowest): that holds the CPU back only as much as needed, where the thermal target takes it all the way down.
		// Not straight away: in Path of Exile 2 a minute in town shouldn't switch it off before the next fight.
		if (cpuLimited && !shareSpent && minOnTime && now - this.balancer.SpareSince >= TimeSpan.FromSeconds(30))
		{
			this.switchAutoThermalOff("GPU has spare capacity; trimming the CPU instead");
			return;
		}

		// Not GPU-limited any more (e.g. a CPU-heavy game): the CPU needs its power back.
		if (avgUse < 70.0)
		{
			if (this.autoThermalCpuBoundSince == DateTime.MaxValue)
				this.autoThermalCpuBoundSince = now;
			if (minOnTime && now - this.autoThermalCpuBoundSince >= TimeSpan.FromSeconds(20))
			{
				this.switchAutoThermalOff($"the GPU isn't the bottleneck, {avgUse:F0}% busy");
				return;
			}
		}
		else
		{
			this.autoThermalCpuBoundSince = DateTime.MaxValue;
		}

		// Cooled well below the limit and the fans could slow down: the fans can handle it without the thermal target.
		if (temp > 0.0 && temp <= gpuTarget - 6 && !fansMaxed)
		{
			if (this.autoThermalCoolSince == DateTime.MaxValue)
				this.autoThermalCoolSince = now;
			if (minOnTime && now - this.autoThermalCoolSince >= TimeSpan.FromSeconds(60))
			{
				this.switchAutoThermalOff($"GPU down to {temp:F0} °C with the fans below full");
				return;
			}
		}
		else
		{
			this.autoThermalCoolSince = DateTime.MaxValue;
		}

		bool light = temp <= 0.0 || (use < 60.0 && temp <= gpuTarget - 8);
		if (!light)
		{
			this.autoThermalLightSince = DateTime.MaxValue;
			return;
		}

		if (this.autoThermalLightSince == DateTime.MaxValue)
			this.autoThermalLightSince = now;

		if (now - this.autoThermalLightSince >= TimeSpan.FromMinutes(3) && minOnTime)
			this.switchAutoThermalOff($"GPU lightly loaded, {temp:F0} °C");
	}

	private void switchAutoThermalOff(string why)
	{
		this.autoThermalOn = false;
		this.autoThermalOffAt = DateTime.UtcNow;
		this.autoThermalCpuBoundSince = DateTime.MaxValue;
		this.autoThermalCoolSince = DateTime.MaxValue;
		this.autoThermalLightSince = DateTime.MaxValue;
		AeroLog.Write($"Auto balance: thermal target off ({why})");
		this.OnPropertyChanged(nameof(this.GameModeSummary));
		this.requestThermalTarget();
	}

	/// <summary>
	/// Checks for games and switches game mode on or off. Must run while not <see cref="updating"/>, so that
	/// thermal target changes are queued.
	/// </summary>
	private async Task updateGameModeAsync()
	{
		GameModeTransition transition;
		try
		{
			transition = await this.gameWatcher.TickAsync(this.autoGameMode);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Game detection failed: {ex}");
			return;
		}

		switch (transition)
		{
			case GameModeTransition.Started:
			{
				this.gameFanOverride = false;
				this.gameThermalOverride = false;
				this.profileForApp(this.gameWatcher.GameName);
				this.takeGameMemorySpeed();
				this.startSession();
				this.resetAutoThermal();
				this.refreshCpuFloorStatus();
				this.startQuickChecks();

				if (this.gameFanProfile != this.fanProfile)
					this.FanProfileInvalid = true;

				// Applied after the fan profile, because the firmware's Quiet/Normal/Gaming fan modes switch the
				// thermal target themselves (Quiet turns it on, Normal and Gaming turn it off).
				this.requestThermalTarget();
				string thermalNote =
					!this.GpuThermalTargetSupported ? "."
					: this.thermalTargetChoice == true ? ", aggressive thermal target on."
					: this.autoBalance && this.autoBalanceThermalTarget ? ", thermal target as soon as the GPU gets hot."
					: this.gameThermalTarget ? ", aggressive thermal target on."
					: ".";
				AeroLog.Write($"Game mode on for {this.gameWatcher.GameName} ({this.ProfileName} profile)");

				this.onGameStateChanged();
				this.GameModeChanged?.Invoke(this,
					$"Game mode on for {this.gameWatcher.GameName} ({this.ProfileName} profile): fans on {describeProfile(this.gameFanProfile)}{thermalNote}");
				break;
			}

			case GameModeTransition.Switched:
			{
				// Another game took over: its profile (or Default), and a fresh start for its settings.
				this.finishSession();
				this.gameFanOverride = false;
				this.gameThermalOverride = false;
				this.profileForApp(this.gameWatcher.GameName);
				this.takeGameMemorySpeed();
				this.startSession();
				this.refreshCpuFloorStatus();
				this.resetAutoThermal();
				this.balancer.Reset();
				this.cpuSaver.Reset();
				this.startQuickChecks();
				if (this.gameFanProfile != this.fanProfile)
					this.FanProfileInvalid = true;
				this.requestThermalTarget();
				AeroLog.Write($"Game mode now for {this.gameWatcher.GameName} ({this.ProfileName} profile)");

				this.onGameStateChanged();
				this.GameModeChanged?.Invoke(this,
					$"Game mode now for {this.gameWatcher.GameName} ({this.ProfileName} profile): fans on {describeProfile(this.gameFanProfile)}.");
				break;
			}

			case GameModeTransition.Ended:
			{
				GameSession finished = this.finishSession();
				this.stopQuickChecks();
				FanProfile wasEffective = this.gameFanOverride ? this.fanProfile : this.gameFanProfile;
				if (wasEffective != this.fanProfile)
					this.FanProfileInvalid = true;

				this.gameFanOverride = false;
				this.gameThermalOverride = false;
				this.resetAutoThermal();

				// Back to the user's remembered choice (after the user's fan profile has been re-applied).
				this.requestThermalTarget();
				AeroLog.Write("Game mode off");
				this.profileAfterApp();

				this.onGameStateChanged();
				this.refreshCpuFloorStatus();
				this.GameModeChanged?.Invoke(this, $"Game mode off: fans back to {describeProfile(this.fanProfile)}.{shortSummary(finished)}");
				break;
			}
		}

		this.GameModeStatus = this.autoGameMode ? this.gameWatcher.Status : "Off";
		this.OnPropertyChanged(nameof(this.GameGpuHint));
		this.OnPropertyChanged(nameof(this.CanSetGameGpuPreference));
	}

	#endregion

	#region Quick CPU checks

	// Four times a second while a game runs, between the once-a-second updates: has the game suddenly started waiting
	// for the CPU? Then auto balance gives it full speed straight away (ThermalBalancer.BoostNow) instead of at the
	// next update or three. Cheap readings only: the GPU's use from the NVIDIA driver, and the game's threads.
	private System.Windows.Threading.DispatcherTimer quickTimer;
	private readonly GameThreadMonitor gameThreads = new();
	private readonly Queue<(DateTime Time, double Use)> quickGpu = new();
	private double threadWhileGpuBusy;
	private int quickTick;
	private DateTime quickLogged = DateTime.MinValue;

	/// <summary>
	/// Whether the game's busiest thread can be taken as "the CPU holding the game back": not when it's about as busy
	/// while the GPU is maxed out too (a thread that spins while it waits, which some games have).
	/// </summary>
	private bool gameThreadsTrusted => this.threadWhileGpuBusy < 90.0;

	private void startQuickChecks()
	{
		if (this.quickTimer == null)
		{
			this.quickTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
			{
				Interval = TimeSpan.FromMilliseconds(250)
			};
			this.quickTimer.Tick += (_, _) => this.quickCheck();
		}

		this.quickGpu.Clear();
		this.gameThreads.Reset();
		this.threadWhileGpuBusy = 0.0;
		this.quickTimer.Start();
	}

	private void stopQuickChecks()
	{
		this.quickTimer?.Stop();
		this.quickGpu.Clear();
		this.gameThreads.Reset();
	}

	private void quickCheck()
	{
		if (!this.gameWatcher.IsActive || this.gameWatcher.GamePid is not int pid)
			return;

		try
		{
			// The game's threads twice a second (Windows counts their time in steps of about 16 ms: shorter would be
			// too coarse).
			if (++this.quickTick % 2 == 0)
				this.gameThreads.Sample(pid);

			double? use = this.gpuQueried ? this.throttleMonitor.QuickGpuUtilization() : null;
			if (use is not double gpu)
				return;

			DateTime now = DateTime.UtcNow;
			this.quickGpu.Enqueue((now, gpu));
			while (this.quickGpu.Count > 0 && now - this.quickGpu.Peek().Time > TimeSpan.FromSeconds(4))
				this.quickGpu.Dequeue();

			double? thread = this.gameThreads.Busiest;
			if (gpu >= 95.0 && thread is double busyWhileGpuMaxed)
				this.threadWhileGpuBusy += 0.02 * (busyWhileGpuMaxed - this.threadWhileGpuBusy);

			if (!this.autoBalance)
				return;

			// A loading screen: GPU nearly idle and hardly any frames (the frame rate arrives up to a second late).
			if (gpu < 40.0 && this.LastFrames is not { Fps: >= 25.0 })
				this.balancer.NoteLoading();

			string why = null;
			bool threadMaxed = false;
			int earlier = 0;
			double earlierUse = 0.0;
			foreach ((DateTime Time, double Use) q in this.quickGpu)
			{
				if (now - q.Time >= TimeSpan.FromSeconds(1))
				{
					earlier++;
					earlierUse += q.Use;
				}
			}

			if (gpu < 50.0 && earlier >= 8 && earlierUse / earlier >= 85.0)
				why = "GPU suddenly idle (a loading screen or a CPU-heavy moment)";
			else if (thread is >= 90.0 && gpu < 85.0 && this.gameThreadsTrusted)
			{
				why = $"the game's busiest thread at {thread:F0}% (waiting for the CPU)";
				threadMaxed = true;
			}

			if (why == null || !this.balancer.BoostNow(why, threadMaxed))
				return;

			this.cpuLimiter.Apply(this.balancer.CpuCap, this.lastCpuClock);
			if (now - this.quickLogged > TimeSpan.FromSeconds(20))
			{
				this.quickLogged = now;
				AeroLog.Write($"Quick CPU check: {this.balancer.Reason}");
			}
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Quick CPU check failed: {ex}");
		}
	}

	#endregion

	#region Software fan status

	private string softwareFanStatus;

	/// <summary>
	/// What the software fan is doing, or null when it isn't running.
	/// </summary>
	public string SoftwareFanStatus
	{
		get => this.softwareFanStatus;
		private set
		{
			if (this.softwareFanStatus == value)
				return;

			this.softwareFanStatus = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region Throttling

	private bool throttleLogging;

	/// <summary>
	/// Whether to write throttle samples to a CSV log file.
	/// </summary>
	public bool ThrottleLogging
	{
		get => this.throttleLogging;
		set
		{
			this.throttleLogging = value;
			this.throttleMonitor.LogPath = value ? this.ThrottleLogPath : null;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.ThrottleLogging = value;
				AeroSettings.Save();
			}
		}
	}

	/// <summary>
	/// Where the throttle log is written.
	/// </summary>
	public string ThrottleLogPath => System.IO.Path.Combine(AeroSettings.Folder, "performance-log.csv");

	private string cpuThrottleText = "Reading…";

	public string CpuThrottleText
	{
		get => this.cpuThrottleText;
		private set
		{
			if (this.cpuThrottleText == value) return;
			this.cpuThrottleText = value;
			this.OnPropertyChanged();
		}
	}

	private string gpuThrottleText = "Reading…";

	public string GpuThrottleText
	{
		get => this.gpuThrottleText;
		private set
		{
			if (this.gpuThrottleText == value) return;
			this.gpuThrottleText = value;
			this.OnPropertyChanged();
		}
	}

	private string intelGpuText = "Reading…";

	/// <summary>
	/// Intel graphics use.
	/// </summary>
	public string IntelGpuText
	{
		get => this.intelGpuText;
		private set
		{
			if (this.intelGpuText == value) return;
			this.intelGpuText = value;
			this.OnPropertyChanged();
		}
	}

	private string throttleHistoryText = "No data yet.";

	public string ThrottleHistoryText
	{
		get => this.throttleHistoryText;
		private set
		{
			if (this.throttleHistoryText == value) return;
			this.throttleHistoryText = value;
			this.OnPropertyChanged();
		}
	}

	private bool cpuThrottling;

	/// <summary>
	/// Whether the CPU is currently too hot.
	/// </summary>
	public bool CpuThrottling
	{
		get => this.cpuThrottling;
		private set
		{
			if (this.cpuThrottling == value) return;
			this.cpuThrottling = value;
			this.OnPropertyChanged();
		}
	}

	private bool gpuThrottlingFlag;

	/// <summary>
	/// Whether the GPU currently reports thermal throttling.
	/// </summary>
	public bool GpuThrottling
	{
		get => this.gpuThrottlingFlag;
		private set
		{
			if (this.gpuThrottlingFlag == value) return;
			this.gpuThrottlingFlag = value;
			this.OnPropertyChanged();
		}
	}

	private async Task updateThrottleMonitorAsync()
	{
		double cpuTemp = this.CpuTemperature;
		double gpuSensorTemp = this.GpuTemperature;
		bool gaming = this.gameWatcher.IsActive;
		bool wasQueried = this.gpuQueried;
		ThrottleSample sample;

		BatteryStatus battery = default;
		bool onBattery = false;
		try
		{
			onBattery = this.Aero.Battery.State == BatteryState.DC;
			battery = await this.Aero.Battery.GetStatusAsync();
		}
		catch (Exception)
		{
			// Battery readings are only used for the power total.
		}

		try
		{
			(sample, this.gpuQueried) = await Task.Run(() =>
			{
				// GPU use per chip from Windows' counters (doesn't wake the GPU).
				GpuUsageSnapshot usage = GpuUsageReader.Shared.Read(TimeSpan.FromSeconds(0.9));

				// Asking the NVIDIA driver for details would wake a sleeping GPU, so only do it while something keeps
				// it busy anyway (a game, or anything using it a lot), or while it drives a screen (then it can't sleep).
				bool queryGpu = gpuSensorTemp > 0.0 && (gaming || usage.Nvidia is >= 20.0 || DisplayAdapters.NvidiaDrivesDisplay());
				if (wasQueried && !queryGpu)
					this.throttleMonitor.ReleaseGpu();

				ThrottleSample s = this.throttleMonitor.Sample(cpuTemp, queryGpu, gpuSensorTemp, usage);
				return (s with { CpuPower = this.cpuPower.Read() }, queryGpu);
			});
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Throttle monitor failed: {ex}");
			this.gpuThermalThrottling = false;
			return;
		}

		FrameStats? frames = this.updateFrameRate(gaming);
		sample = this.addPower(sample, battery, onBattery, gpuSensorTemp) with
		{
			ThermalTarget = this.gpuThermalTargetSupported ? this.gpuThermalTarget : null,
			GpuBoost = this.gpuAiBoostSupported ? this.gpuAiBoost : null,
			GpuOffset = this.offsetApplied >= 0 ? this.offsetApplied : null,
			Fps = frames?.Fps,
			FpsLow = frames?.OnePercentLow,
			CpuLimitMhz = this.cpuLimiter.AppliedMhz > 0 ? this.cpuLimiter.AppliedMhz : null,
			CpuSaverMhz = this.cpuSaver.Cap > 0 ? this.cpuSaver.Cap : null,
			GameThreadBusy = gaming ? this.gameThreads.BusiestLastSecond : null,
			CpuBoost = gaming && this.autoBalance && this.balancer.CpuBoosted,
		};
		this.throttleMonitor.WriteLog(sample);
		this.updateFrameTime(frames, sample, gaming);
		this.recordSecond(sample, frames, gaming, cpuTemp, gpuSensorTemp);

		this.gpuThermalThrottling = sample.IsGpuThermalThrottling;
		this.lastGpuUse = sample.GpuUtilization;
		this.lastGpuDieTemp = sample.GpuSkipped ? null : sample.GpuTemperature;
		this.lastGpuClock = sample.GpuSkipped ? null : sample.GpuClockMhz;
		this.learnStockTop(sample);
		this.lastCpuUse = sample.CpuUtilization;
		this.lastCpuBusiest = sample.CpuBusiestCore;

		// A game's main thread that's always busy but hops between cores shows as half busy on each of them: its own
		// time shows it (see GameThreadMonitor).
		if (gaming && this.gameThreadsTrusted && this.gameThreads.BusiestLastSecond is double gameThread)
			this.lastCpuBusiest = Math.Max(this.lastCpuBusiest ?? 0.0, gameThread);
		this.lastCpuClock = sample.CpuClockMhz;
		this.CpuThrottling = sample.IsCpuWarning;
		this.GpuThrottling = sample.IsGpuThermalThrottling;
		this.CpuThrottleText = ThrottleMonitor.DescribeCpu(sample);
		this.GpuThrottleText = ThrottleMonitor.DescribeGpu(sample);
		this.IntelGpuText = ThrottleMonitor.DescribeIntel(sample);

		string history = ThrottleMonitor.DescribeStats(this.throttleMonitor.GetStats());
		if (this.throttleLogging && this.throttleMonitor.LogError is string err)
			history += $" (Log error: {err})";
		this.ThrottleHistoryText = history;
	}

	#endregion

	#region Frame rate

	private readonly FrameRateMonitor frameRate = new();
	private int? frameRatePid;
	private string frameRateText;

	/// <summary>
	/// The game's frame rate, or null when no game is running.
	/// </summary>
	public string FrameRateText
	{
		get => this.frameRateText;
		private set
		{
			if (this.frameRateText == value) return;
			this.frameRateText = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// The game's frame rate as a number, or null.
	/// </summary>
	public FrameStats? LastFrames { get; private set; }

	#region Frame time: how much of each frame the CPU and the GPU work

	// Like a game's own CPU/GPU frame time bars (Path of Exile 2's F1 overlay), from outside the game: the frame time
	// from the frame rate, the GPU's part from how busy the NVIDIA driver says it was, and the CPU's part from how busy
	// the game's busiest thread was (the one that holds the frame up when the CPU is the limit). Averages over the last
	// second, not single frames.
	private double? cpuFrameMs, gpuFrameMs;

	/// <summary>
	/// Whether there's a game with frames to show the frame time bars for.
	/// </summary>
	public bool FrameTimeShown { get; private set; }

	/// <summary>
	/// How much of each frame the CPU (the game's busiest thread) works, 0 to 1.
	/// </summary>
	public double CpuFrameShare { get; private set; }

	/// <summary>
	/// How much of each frame the GPU works, 0 to 1.
	/// </summary>
	public double GpuFrameShare { get; private set; }

	public string CpuFrameMsText { get; private set; }

	public string GpuFrameMsText { get; private set; }

	/// <summary>
	/// The frame time and what holds the frame rate back.
	/// </summary>
	public string FrameTimeVerdict { get; private set; }

	private void updateFrameTime(FrameStats? frames, ThrottleSample sample, bool gaming)
	{
		this.cpuFrameMs = null;
		this.gpuFrameMs = null;
		double? frameMs = gaming && frames?.Fps is double fps && fps >= 1.0 ? 1000.0 / fps : null;
		double? thread = gaming ? this.gameThreads.BusiestLastSecond : null;

		if (frameMs is double ms)
		{
			if (sample.GpuUtilization is double gpu)
				this.gpuFrameMs = ms * Math.Clamp(gpu, 0.0, 100.0) / 100.0;
			if (thread is double t && this.gameThreadsTrusted)
				this.cpuFrameMs = ms * Math.Clamp(t, 0.0, 100.0) / 100.0;

			this.FrameTimeShown = true;
			this.GpuFrameShare = this.gpuFrameMs is double g ? g / ms : 0.0;
			this.CpuFrameShare = this.cpuFrameMs is double c ? c / ms : 0.0;
			this.GpuFrameMsText = this.gpuFrameMs is double gt ? $"{gt:F1} ms" : "unknown";
			this.CpuFrameMsText = this.cpuFrameMs is double ct ? $"{ct:F1} ms"
				: thread != null ? "can't tell (its busiest thread spins while it waits)"
				: "unknown";

			string verdict =
				this.GpuFrameShare >= 0.92 ? "GPU-bound: the GPU works the whole frame"
				: this.CpuFrameShare >= 0.88 ? "CPU-bound: the game's busiest thread works the whole frame"
				: this.gpuFrameMs == null ? "GPU use unknown"
				: "neither is maxed out: a frame cap or V-Sync, or the game waits on something else";
			this.FrameTimeVerdict = $"{ms:F1} ms a frame · {verdict}";
		}
		else
		{
			this.FrameTimeShown = false;
			this.CpuFrameShare = 0.0;
			this.GpuFrameShare = 0.0;
			this.CpuFrameMsText = null;
			this.GpuFrameMsText = null;
			this.FrameTimeVerdict = null;
		}

		foreach (string name in new[]
		         {
			         nameof(this.FrameTimeShown), nameof(this.CpuFrameShare), nameof(this.GpuFrameShare),
			         nameof(this.CpuFrameMsText), nameof(this.GpuFrameMsText), nameof(this.FrameTimeVerdict),
		         })
			this.OnPropertyChanged(name);
	}

	#endregion

	/// <summary>
	/// Counts the game's frames while game mode is on (Windows' own graphics events, see <see cref="FrameRateMonitor"/>).
	/// </summary>
	private FrameStats? updateFrameRate(bool gaming)
	{
		int? pid = gaming ? this.gameWatcher.GamePid : null;
		if (pid is not int gamePid)
		{
			if (this.frameRate.Running)
				this.frameRate.Stop();
			this.frameRatePid = null;
			this.FrameRateText = null;
			this.LastFrames = null;
			return null;
		}

		// Try once per game (if it can't start, say why rather than retrying every second).
		if (this.frameRatePid != gamePid)
		{
			this.frameRatePid = gamePid;
			if (!this.frameRate.Running)
				this.frameRate.Start();
		}

		FrameStats? f = this.frameRate.Running ? this.frameRate.GetStats(gamePid) : null;
		this.LastFrames = f;
		if (f is FrameStats s)
			this.FrameRateText = $"{s.Fps:F0} fps · 1% low {s.OnePercentLow:F0} fps · slowest frame {s.SlowestFrameMs:F0} ms";
		else if (this.frameRate.Error is string err)
			this.FrameRateText = $"Can't measure ({err})";
		else
			this.FrameRateText = "Waiting for frames (none in the last few seconds; a Vulkan or OpenGL game may not be visible)";

		return f;
	}

	#endregion

	#region Power

	private string powerText = "Reading…";

	/// <summary>
	/// CPU, GPU and whole-laptop power.
	/// </summary>
	public string PowerText
	{
		get => this.powerText;
		private set
		{
			if (this.powerText == value) return;
			this.powerText = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Works out the whole-laptop power. On battery it's measured exactly (the battery's discharge rate); the part
	/// that isn't CPU or GPU (screen, memory, SSD, fans, Wi-Fi, conversion losses) is learned from that and then used
	/// to estimate the total when plugged in.
	/// </summary>
	private ThrottleSample addPower(ThrottleSample sample, BatteryStatus battery, bool onBattery, double gpuSensorTemp)
	{
		AeroSettings settings = AeroSettings.Default;
		double? cpuW = sample.CpuPower;
		double? gpuW = gpuSensorTemp <= 0.0 ? 0.0 : sample.GpuSkipped ? null : sample.GpuPower;
		double? total = null;

		if (onBattery && battery.DischargeRate > 1.0)
		{
			total = battery.DischargeRate;

			// Learn the "rest of the laptop" while on battery, when CPU and GPU are both known.
			if (cpuW is double c && gpuW is double g)
			{
				double rest = Math.Clamp(battery.DischargeRate - c - g, 3.0, 60.0);
				settings.RestOfSystemWatts = settings.RestOfSystemWatts * 0.98 + rest * 0.02;
				this.restLearned++;
				if (this.restLearned % 120 == 0)
					AeroSettings.Save();
			}
		}
		else if (!onBattery && cpuW is double c2)
		{
			// Awake but idle GPU (not queried, so it can go back to sleep): roughly 8 W.
			total = c2 + (gpuW ?? 8.0) + settings.RestOfSystemWatts;
		}

		double charging = !onBattery && battery.ChargeRate > 0.5 ? battery.ChargeRate : 0.0;
		double? fromCharger = onBattery ? null : total + charging;

		// Peak over the last 5 minutes (what a smaller power supply would have to cope with).
		DateTime now = DateTime.UtcNow;
		double? shown = onBattery ? total : fromCharger;
		if (shown is double w)
			this.powerHistory.Enqueue((now, w));
		while (this.powerHistory.Count > 0 && now - this.powerHistory.Peek().time > TimeSpan.FromMinutes(5))
			this.powerHistory.Dequeue();
		double peak = this.powerHistory.Count > 0 ? this.powerHistory.Max(p => p.watts) : 0.0;

		if (sample.GpuPowerLimit is double limitW && gpuSensorTemp > 0.0)
			this.GpuPowerLimitText = $"limit now {limitW:F0} W";

		string cpuText = cpuW is double cw ? $"CPU {cw:F0} W" : "CPU ?";
		string gpuText = gpuSensorTemp <= 0.0 ? "GPU asleep" : gpuW is double gw ? $"GPU {gw:F0} W" : "GPU idle";
		string totalText;
		if (onBattery)
			totalText = total is double t ? $"{t:F0} W from the battery" : "on battery";
		else if (fromCharger is double f)
			totalText = $"≈ {f:F0} W from the charger" + (charging > 0.5 ? $" (incl. {charging:F0} W charging)" : "");
		else
			totalText = "total unknown";

		this.PowerText = $"{cpuText} · {gpuText} · {totalText}" + (peak > 0 ? $" · peak {peak:F0} W (5 min)" : "");

		return sample with
		{
			GpuPower = gpuW ?? sample.GpuPower,
			SystemPower = total,
			ChargePower = charging > 0 ? charging : null,
			OnBattery = onBattery,
		};
	}

	private int restLearned;

	#endregion

	#region GPU undervolt

	public static IReadOnlyList<LimitChoice> GpuOffsetChoices { get; } =
	[
		new(0, "Off"),
		new(50, "+50 MHz"),
		new(75, "+75 MHz"),
		new(100, "+100 MHz"),
		new(125, "+125 MHz"),
		new(150, "+150 MHz"),
		new(175, "+175 MHz"),
		new(200, "+200 MHz"),
		new(225, "+225 MHz"),
		new(250, "+250 MHz"),
		new(275, "+275 MHz"),
		new(300, "+300 MHz"),
		new(325, "+325 MHz"),
		new(350, "+350 MHz"),
		new(375, "+375 MHz"),
		new(400, "+400 MHz"),
	];

	// The RTX 3070 in the Aero 15 XC tops out at about 1740 MHz. Higher tops (other GPUs) are learned while the
	// undervolt is off, see learnStockTop.
	private const int defaultStockTopMhz = 1740;

	private readonly GpuClockOffset gpuOffset = new();
	private int gpuOffsetMhz;
	private int offsetApplied;              // Offset AeroCtl has added (0 = none, -1 = unknown).
	private int offsetBaseline;             // Offset that was there before (e.g. from the firmware's GPU boost).
	private DateTime offsetEventsSince;     // Crashes logged after this count against the current offset.
	private DateTime lastOffsetCheck = DateTime.MinValue;
	private DateTime lastStableTick = DateTime.MinValue;
	private int stableSaveCounter;
	private bool offsetChecking;
	private bool offsetStartupChecked;
	private string offsetError;
	private string offsetGameExe;
	private (DateTime Due, DateTime Since, string Exe, int Offset)? offsetFinalCheck;

	/// <summary>
	/// Raised with a short message for the user (shown as a notification).
	/// </summary>
	public event EventHandler<string> Notice;

	/// <summary>
	/// GPU core clock offset to use while gaming (MHz, 0 = off). With the GPU's top speed held at its normal
	/// maximum, this works as an undervolt: each speed runs at a lower voltage.
	/// </summary>
	public int GpuClockOffsetMhz
	{
		get => this.gpuOffsetMhz;
		set
		{
			value = Math.Clamp(value, 0, 500);
			if (this.gpuOffsetMhz == value)
				return;

			this.gpuOffsetMhz = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.GpuClockOffset = value;
				AeroSettings.Default.GpuOffsetStableMinutes = 0;
				AeroSettings.Save();
				AeroLog.Write(value > 0 ? $"GPU undervolt set to +{value} MHz" : "GPU undervolt turned off");
			}

			this.updateOffsetStatus();
		}
	}

	private string gpuOffsetStatus = "";

	/// <summary>
	/// What the GPU undervolt is doing, how long it has been stable, and the last problem.
	/// </summary>
	public string GpuOffsetStatus
	{
		get => this.gpuOffsetStatus;
		private set
		{
			if (this.gpuOffsetStatus == value) return;
			this.gpuOffsetStatus = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// The GPU's normal top speed (MHz); the undervolt never lets it go above this.
	/// </summary>
	private int stockTopMhz => Math.Max(AeroSettings.Default.GpuStockMaxMhz, defaultStockTopMhz);

	private bool offsetActive => this.offsetApplied > 0 && this.offsetError == null;

	private void updateOffsetStatus()
	{
		AeroSettings s = AeroSettings.Default;
		string stable = formatMinutes(s.GpuOffsetStableMinutes);
		string text;
		if (this.offsetError != null)
			text = $"Not working: {this.offsetError}.";
		else if (this.gpuOffsetMhz == 0)
			text = "Off.";
		else if (this.offsetApplied > 0)
			text = $"On now: +{this.offsetApplied} MHz, GPU held at or below {this.stockTopMhz} MHz. {stable} of gaming at this setting without problems.";
		else
			text = $"+{this.gpuOffsetMhz} MHz while gaming. {stable} of gaming at this setting without problems so far.";

		if (!string.IsNullOrEmpty(s.GpuOffsetLastProblem))
			text += $" Last problem: {s.GpuOffsetLastProblem}.";

		this.GpuOffsetStatus = text;
	}

	private static string formatMinutes(double minutes) =>
		minutes < 60.0 ? $"{minutes:F0} min" : $"{(int)(minutes / 60.0)} h {(int)(minutes % 60.0)} min";

	/// <summary>
	/// Applies the offset while gaming and removes it afterwards; watches the Windows logs for crashes while it's
	/// on and steps it down if one happens.
	/// </summary>
	private async Task updateGpuOffsetAsync()
	{
		AeroSettings s = AeroSettings.Default;
		DateTime now = DateTime.UtcNow;

		if (!this.offsetStartupChecked)
		{
			this.offsetStartupChecked = true;
			if (s.GpuOffsetInUse > 0)
			{
				// AeroCtl didn't get to remove the offset last time: it was closed abnormally, or Windows crashed or
				// shut down.
				int bad = s.GpuOffsetInUse;
				DateTime since = s.GpuOffsetSinceUtc ?? now.AddHours(-12);
				StabilityProblem problem = await Task.Run(() => StabilityEvents.Find(since, null));
				s.GpuOffsetInUse = 0;
				s.GpuOffsetSinceUtc = null;
				AeroSettings.Save();
				this.offsetApplied = -1; // Still in force if only AeroCtl was closed; cleared once the GPU is awake.

				if (problem != null)
					this.stepDownOffset(problem, bad);
				else
					AeroLog.Write("GPU undervolt: AeroCtl wasn't closed normally while it was on, but Windows logged no crash");
			}
		}

		// A last look for a crash shortly after a gaming session (the game may have crashed and closed).
		if (this.offsetFinalCheck is { } fc && now >= fc.Due)
		{
			this.offsetFinalCheck = null;
			StabilityProblem problem = await Task.Run(() => StabilityEvents.Find(fc.Since, fc.Exe));
			if (problem != null)
				this.stepDownOffset(problem, fc.Offset);
		}

		bool gaming = this.gameWatcher.IsActive;
		if (gaming && this.gameWatcher.GameName != null)
			this.offsetGameExe = this.gameWatcher.GameName + ".exe";

		int desired = gaming ? this.gpuOffsetMhz : 0;

		if (this.GpuTemperature <= 0.0)
		{
			// Asleep: talking to it would wake it up, and the driver may forget the offset while it's off.
			if (this.offsetApplied > 0)
				this.offsetApplied = -1;
			this.lastStableTick = DateTime.MinValue;
			this.updateOffsetStatus();
			return;
		}

		if (desired != this.offsetApplied)
		{
			int was = this.offsetApplied;

			if (desired > 0 && was <= 0)
			{
				// Start of a session: keep any offset that was already there (e.g. the firmware's GPU boost).
				int? current = await Task.Run(() => this.gpuOffset.Read());
				this.offsetBaseline = was == 0 ? current ?? 0 : 0;
				if (was == 0 || this.offsetEventsSince == default)
					this.offsetEventsSince = now;
			}

			if (desired > 0)
			{
				// Written before applying, so a crash right after is noticed on the next start.
				s.GpuOffsetInUse = desired;
				s.GpuOffsetSinceUtc = this.offsetEventsSince;
				AeroSettings.Save();
			}

			int total = desired > 0 ? this.offsetBaseline + desired : was > 0 ? this.offsetBaseline : 0;
			bool ok = await Task.Run(() => this.gpuOffset.Set(total));
			this.offsetError = ok ? null : this.gpuOffset.Error;
			this.offsetApplied = desired; // Also on failure, so it isn't retried every second.

			if (desired > 0)
			{
				if (ok)
				{
					AeroLog.Write($"GPU undervolt on: +{desired} MHz clock offset, GPU held at or below {this.stockTopMhz} MHz");
				}
				else
				{
					AeroLog.Write($"GPU undervolt failed: {this.offsetError}");
					s.GpuOffsetInUse = 0;
					s.GpuOffsetSinceUtc = null;
					AeroSettings.Save();
				}
			}
			else
			{
				if (ok)
				{
					s.GpuOffsetInUse = 0;
					s.GpuOffsetSinceUtc = null;
					AeroSettings.Save();
					if (was > 0)
						AeroLog.Write("GPU undervolt off");
				}

				if (was > 0 && this.offsetEventsSince != default)
					this.offsetFinalCheck = (now.AddSeconds(15), this.offsetEventsSince, this.offsetGameExe, was);
				this.offsetEventsSince = default;
			}
		}

		if (this.offsetActive)
		{
			// Time at this setting without problems.
			if (this.lastStableTick != DateTime.MinValue)
				s.GpuOffsetStableMinutes += Math.Min(1.0, (now - this.lastStableTick).TotalMinutes);
			this.lastStableTick = now;
			if (++this.stableSaveCounter % 300 == 0)
				AeroSettings.Save();

			// Every 15 s: crashes in the Windows logs, and whether the driver still has the offset.
			if (!this.offsetChecking && now - this.lastOffsetCheck >= TimeSpan.FromSeconds(15))
			{
				this.lastOffsetCheck = now;
				this.offsetChecking = true;
				DateTime since = this.offsetEventsSince;
				string exe = this.offsetGameExe;
				int expected = this.offsetBaseline + this.offsetApplied;
				(StabilityProblem problem, int? actual) = await Task.Run(() => (StabilityEvents.Find(since, exe), this.gpuOffset.Read()));
				this.offsetChecking = false;

				if (problem != null)
				{
					this.stepDownOffset(problem, this.offsetApplied);
				}
				else if (actual is int a && a != expected && this.offsetApplied > 0)
				{
					// E.g. the driver restarted. Put it back (crashes are still looked for from the original time).
					AeroLog.Write($"GPU undervolt: the driver dropped the offset (now {a} MHz), putting it back");
					this.offsetApplied = -1;
				}
			}
		}
		else
		{
			this.lastStableTick = DateTime.MinValue;
		}

		this.updateOffsetStatus();
	}

	/// <summary>
	/// Lowers the offset after a crash: by 50 MHz for a driver or Windows crash, 25 MHz if only the game crashed.
	/// </summary>
	private void stepDownOffset(StabilityProblem problem, int bad)
	{
		AeroSettings s = AeroSettings.Default;
		int step = problem.Serious ? 50 : 25;
		int next = Math.Max(0, (bad - step) / 25 * 25);

		s.GpuOffsetLastBad = bad;
		s.GpuOffsetLastProblem = $"{problem.Description} at +{bad} MHz ({DateTime.Now:d MMM HH:mm})";
		// After a driver error the game often crashes in the next few seconds: that's the same problem, not a new
		// one at the lower offset (on 14 Dec a game crash 16 s after a driver error at +300 was blamed on +250).
		this.offsetEventsSince = DateTime.UtcNow.AddSeconds(problem.Serious ? 60 : 0);
		AeroLog.Write($"GPU undervolt: {problem.Description} at +{bad} MHz, lowering it to +{next} MHz");

		// It's the GPU that couldn't take that offset, whichever profile was in use: lower it in every profile using it.
		foreach (SettingsProfile p in s.Profiles)
		{
			if (p.Settings != null && p.Settings.TryGetPropertyValue(nameof(AeroSettings.GpuClockOffset), out var node)
			    && node is not null && node.GetValue<int>() >= bad)
				p.Settings[nameof(AeroSettings.GpuClockOffset)] = next;
		}

		if (this.gpuOffsetMhz >= bad)
		{
			this.gpuOffsetMhz = next;
			s.GpuClockOffset = next;
			this.OnPropertyChanged(nameof(this.GpuClockOffsetMhz));
		}

		s.GpuOffsetStableMinutes = 0;
		AeroSettings.Save();

		this.Notice?.Invoke(this, next > 0
			? $"{problem.Description} with the GPU undervolt at +{bad} MHz. AeroCtl lowered it to +{next} MHz."
			: $"{problem.Description} with the GPU undervolt at +{bad} MHz. AeroCtl turned the undervolt off.");
		this.updateOffsetStatus();
	}

	/// <summary>
	/// Remembers the highest GPU clock seen without the undervolt (the GPU's normal top speed).
	/// </summary>
	private void learnStockTop(ThrottleSample sample)
	{
		if (this.offsetApplied != 0 || sample.GpuSkipped || sample.GpuClockMhz is not double clock)
			return;
		if ((this.gpuLimiter.AppliedMhz ?? 0) != 0 || clock >= 3000.0)
			return;
		if (clock > AeroSettings.Default.GpuStockMaxMhz)
			AeroSettings.Default.GpuStockMaxMhz = (int)clock;
	}

	#endregion

	#region Performance limits

	/// <summary>
	/// A choice in a limit drop-down.
	/// </summary>
	public sealed record LimitChoice(int Value, string Label);

	public static IReadOnlyList<LimitChoice> CpuLimitChoices { get; } =
	[
		new(0, "No limit"),
		new(4500, "4.5 GHz"),
		new(4200, "4.2 GHz"),
		new(4000, "4.0 GHz"),
		new(3800, "3.8 GHz"),
		new(3500, "3.5 GHz"),
		new(3200, "3.2 GHz"),
		new(3000, "3.0 GHz"),
		new(2800, "2.8 GHz"),
		new(2500, "2.5 GHz"),
		new(2200, "2.2 GHz"),
		// Below the base speed: through the power plan's processor state, tuned from the measured speed.
		new(2000, "2.0 GHz"),
		new(1800, "1.8 GHz"),
		new(1600, "1.6 GHz"),
		new(1400, "1.4 GHz"),
		new(1200, "1.2 GHz"),
		new(1000, "1.0 GHz"),
	];

	public static IReadOnlyList<LimitChoice> GpuLimitChoices { get; } =
	[
		new(0, "No limit"),
		new(1800, "1800 MHz"),
		new(1700, "1700 MHz"),
		new(1600, "1600 MHz"),
		new(1500, "1500 MHz"),
		new(1400, "1400 MHz"),
		new(1300, "1300 MHz"),
		new(1200, "1200 MHz"),
		new(1100, "1100 MHz"),
		new(1000, "1000 MHz"),
		new(900, "900 MHz"),
	];

	private int cpuMaxMhzNormal;

	/// <summary>
	/// CPU clock cap (MHz, 0 = none) when no game is running.
	/// </summary>
	public int CpuMaxMhzNormal
	{
		get => this.cpuMaxMhzNormal;
		set => this.setLimit(ref this.cpuMaxMhzNormal, value, s => s.CpuMaxMhzNormal = value);
	}

	private int cpuMaxMhzGaming;

	/// <summary>
	/// CPU clock cap (MHz, 0 = none) while a game is running. With auto balance on, its top speed: it works below it.
	/// </summary>
	public int CpuMaxMhzGaming
	{
		get => this.cpuMaxMhzGaming;
		set => this.setLimit(ref this.cpuMaxMhzGaming, value, s => s.CpuMaxMhzGaming = value);
	}

	private int gpuMaxMhzNormal;

	/// <summary>
	/// GPU clock cap (MHz, 0 = none) when no game is running.
	/// </summary>
	public int GpuMaxMhzNormal
	{
		get => this.gpuMaxMhzNormal;
		set => this.setLimit(ref this.gpuMaxMhzNormal, value, s => s.GpuMaxMhzNormal = value);
	}

	private int gpuMaxMhzGaming;

	/// <summary>
	/// GPU clock cap (MHz, 0 = none) while a game is running. With auto balance on, its top clock: it works below it.
	/// </summary>
	public int GpuMaxMhzGaming
	{
		get => this.gpuMaxMhzGaming;
		set => this.setLimit(ref this.gpuMaxMhzGaming, value, s => s.GpuMaxMhzGaming = value);
	}

	private void setLimit(ref int field, int value, Action<AeroSettings> save, [CallerMemberName] string name = null)
	{
		field = Math.Max(0, value);
		this.OnPropertyChanged(name);

		if (!this.loading)
		{
			save(AeroSettings.Default);
			AeroSettings.Save();
		}
	}

	public static IReadOnlyList<LimitChoice> GpuTempTargetChoices { get; } =
	[
		new(0, "No limit"),
		new(85, "85 °C"),
		new(84, "84 °C"),
		new(83, "83 °C"),
		new(82, "82 °C"),
		new(81, "81 °C"),
		new(80, "80 °C"),
		new(79, "79 °C"),
		new(78, "78 °C"),
		new(77, "77 °C"),
		new(76, "76 °C"),
		new(75, "75 °C"),
		new(73, "73 °C"),
		new(70, "70 °C"),
	];

	private int gpuTempTargetGaming;

	/// <summary>
	/// While gaming, keep the GPU at or below this temperature by adjusting its clock (0 = off).
	/// </summary>
	public int GpuTempTargetGaming
	{
		get => this.gpuTempTargetGaming;
		set
		{
			this.setLimit(ref this.gpuTempTargetGaming, value, s => s.GpuTempTargetGaming = value);
			if (value <= 0)
				this.gpuGovernor.Reset();
		}
	}

	private int gpuTempTargetNormal;

	/// <summary>
	/// Outside games, keep the GPU at or below this temperature by adjusting its clock (0 = no limit).
	/// </summary>
	public int GpuTempTargetNormal
	{
		get => this.gpuTempTargetNormal;
		set
		{
			this.setLimit(ref this.gpuTempTargetNormal, value, s => s.GpuTempTargetNormal = value);
			if (value <= 0)
				this.gpuGovernor.Reset();
		}
	}

	private int cpuTempTargetNormal;

	/// <summary>
	/// Outside games, keep the CPU at or below this temperature by adjusting its speed (0 = no limit).
	/// </summary>
	public int CpuTempTargetNormal
	{
		get => this.cpuTempTargetNormal;
		set
		{
			this.setLimit(ref this.cpuTempTargetNormal, value, s => s.CpuTempTargetNormal = value);
			if (value <= 0)
				this.cpuGovernor.Reset();
		}
	}

	private bool autoBalance = true;

	/// <summary>
	/// While gaming, share the cooling between CPU and GPU automatically (replaces the fixed gaming limits).
	/// </summary>
	public bool AutoBalance
	{
		get => this.autoBalance;
		set
		{
			this.autoBalance = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.GameThermalTargetEditable));
			if (!this.loading)
			{
				AeroSettings.Default.AutoBalance = value;
				AeroSettings.Save();

				// Mid-game: hand the thermal target over to (or back from) auto balance.
				this.resetAutoThermal();
				if (this.gameWatcher.IsActive)
					this.requestThermalTarget();
			}
		}
	}


	private bool cpuPowerSaving = true;

	/// <summary>
	/// Outside games, let the CPU slow down when it isn't busy (instead of the power plan's always-full-speed).
	/// </summary>
	public bool CpuPowerSaving
	{
		get => this.cpuPowerSaving;
		set
		{
			this.cpuPowerSaving = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.CpuPowerSaving = value;
				AeroSettings.Save();
			}
		}
	}

	#region Power plan

	private bool ownPowerPlan = true;
	private bool powerPlanManaged;

	/// <summary>
	/// Use AeroCtl Plus's own power plan while it runs (see <see cref="AeroPowerPlan"/>).
	/// </summary>
	public bool OwnPowerPlan
	{
		get => this.ownPowerPlan;
		set
		{
			this.ownPowerPlan = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.OwnPowerPlan = value;
				AeroSettings.Save();
				if (this.powerPlanManaged)
					this.ApplyPowerPlan();
			}
		}
	}

	/// <summary>
	/// Which power plan is in use, shown under the setting.
	/// </summary>
	public string PowerPlanStatus { get; private set; } = "";

	/// <summary>
	/// Switches to AeroCtl Plus's own power plan (creating it the first time), or back from it, as the setting says.
	/// Called once at startup and when the setting changes.
	/// </summary>
	public void ApplyPowerPlan()
	{
		this.powerPlanManaged = true;
		try
		{
			if (this.ownPowerPlan)
			{
				Guid? before = AeroPowerPlan.Use(out bool created);
				if (before is Guid b)
				{
					// (After a crash ours is still active: keep the plan remembered from before it.)
					AeroSettings.Default.PowerPlanBefore = b.ToString();
					AeroSettings.Save();
					AeroLog.Write($"Power plan: {(created ? "created and switched to" : "switched to")} \"{AeroPowerPlan.Name}\" (was \"{AeroPowerPlan.NameOf(b)}\")");
				}

				this.PowerPlanStatus = $"In use: {AeroPowerPlan.Name}. The plan before it comes back when AeroCtl closes.";
			}
			else
			{
				this.leavePowerPlan();
				this.PowerPlanStatus = $"In use: {AeroPowerPlan.NameOf(AeroPowerPlan.Active)}.";
			}
		}
		catch (Exception ex)
		{
			this.PowerPlanStatus = $"Couldn't set up the power plan: {ex.Message}";
			AeroLog.Write($"Power plan problem: {ex.Message}");
		}

		this.OnPropertyChanged(nameof(this.PowerPlanStatus));
	}

	private void leavePowerPlan()
	{
		Guid? before = Guid.TryParse(AeroSettings.Default.PowerPlanBefore, out Guid b) ? b : null;
		if (AeroPowerPlan.Leave(before) is Guid back)
			AeroLog.Write($"Power plan: back to \"{AeroPowerPlan.NameOf(back)}\"");
		if (AeroSettings.Default.PowerPlanBefore != null)
		{
			AeroSettings.Default.PowerPlanBefore = null;
			AeroSettings.Save();
		}
	}

	#endregion

	private readonly FrameRateCpuSaver cpuSaver = new();
	private bool frameRateCpuSaver;

	/// <summary>
	/// While gaming with auto balance: use the frame rate to run the CPU only as fast as the game needs (see
	/// <see cref="Limits.FrameRateCpuSaver"/>). Off by default.
	/// </summary>
	public bool FrameRateCpuSaver
	{
		get => this.frameRateCpuSaver;
		set
		{
			if (this.frameRateCpuSaver == value) return;
			this.frameRateCpuSaver = value;
			this.OnPropertyChanged();
			if (!value)
				this.cpuSaver.Reset();
			if (!this.loading)
			{
				AeroSettings.Default.FrameRateCpuSaver = value;
				AeroSettings.Save();
				AeroLog.Write($"CPU saver (GPU heat) set to {(value ? "on" : "off")} by the user");
			}
		}
	}

	private bool steadyGpuClock;
	private readonly SteadyGpuClock steadyGpu = new();
	private readonly SteadyGpuClockStore steadyStore = new(System.IO.Path.Combine(AeroSettings.Folder, "gpu-steady-clock.json"));
	private string steadyGame;

	/// <summary>
	/// While gaming: find the highest GPU clock the cooling can hold steadily (see <see cref="Limits.SteadyGpuClock"/>).
	/// </summary>
	public bool SteadyGpuClock
	{
		get => this.steadyGpuClock;
		set
		{
			if (this.steadyGpuClock == value) return;
			this.steadyGpuClock = value;
			this.OnPropertyChanged();
			if (!value)
				this.endSteadyGpu();
			if (!this.loading)
			{
				AeroSettings.Default.SteadyGpuClock = value;
				AeroSettings.Save();
				AeroLog.Write($"Steady GPU clock set to {(value ? "on" : "off")} by the user");
			}

			this.refreshSteadyGpuStatus();
		}
	}

	private string steadyGpuStatus = "";

	/// <summary>
	/// What the steady GPU clock is doing, or found for the profile's games.
	/// </summary>
	public string SteadyGpuStatus
	{
		get => this.steadyGpuStatus;
		private set
		{
			if (this.steadyGpuStatus == value) return;
			this.steadyGpuStatus = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Runs the steady GPU clock for this second. Returns its cap (MHz, 0 = none).
	/// </summary>
	private int updateSteadyGpu(bool gaming)
	{
		string game = this.gameWatcher.GameName;
		if (!gaming || !this.steadyGpuClock || game == null)
		{
			if (this.steadyGame != null)
			{
				this.endSteadyGpu();
				this.refreshSteadyGpuStatus();
			}

			return 0;
		}

		if (!string.Equals(this.steadyGame, game, StringComparison.OrdinalIgnoreCase))
		{
			this.endSteadyGpu();
			this.steadyGame = game;
			this.steadyGpu.Start(this.steadyStore.Get(game));
		}

		int was = this.steadyGpu.Cap;
		int ceiling = this.gpuMaxMhzGaming > 0 ? Math.Min(this.gpuMaxMhzGaming, this.stockTopMhz) : this.stockTopMhz;
		// The GPU chip's own temperature (the one NVIDIA's heat limit goes by), else the laptop's sensor.
		this.steadyGpu.Update(this.lastGpuUse, this.lastGpuClock, this.lastGpuDieTemp ?? this.GpuTemperature, this.gpuThermalThrottling,
			ceiling, this.autoBalance && this.balancer.CpuBoosted);
		if (this.steadyGpu.Change is string change)
			AeroLog.Write(change);
		if (this.steadyGpu.Cap != was)
			this.steadyStore.Set(game, this.steadyGpu.Learned);

		this.refreshSteadyGpuStatus();
		return this.steadyGpu.Cap;
	}

	/// <summary>
	/// The game ended (or the steady clock was turned off): keep what was found.
	/// </summary>
	private void endSteadyGpu()
	{
		if (this.steadyGame != null)
			this.steadyStore.Set(this.steadyGame, this.steadyGpu.Learned);
		this.steadyGame = null;
		this.steadyGpu.Reset();
	}

	private void refreshSteadyGpuStatus()
	{
		if (!this.steadyGpuClock)
		{
			this.SteadyGpuStatus = "";
			return;
		}

		if (this.steadyGame != null)
		{
			this.SteadyGpuStatus = $"{this.steadyGame}: {this.steadyGpu.Reason}";
			return;
		}

		AeroSettings s = AeroSettings.Default;
		List<string> found = s.ActiveProfile >= 0 && s.ActiveProfile < s.Profiles.Count
			? s.Profiles[s.ActiveProfile].Apps.Where(this.steadyStore.Knows).Select(g => $"{g} {this.steadyStore.Get(g)} MHz").ToList()
			: [];
		this.SteadyGpuStatus = found.Count > 0
			? $"Held last time: {string.Join(", ", found)} (the start for next time)"
			: "Nothing found yet: it starts the first time a game's clock keeps dropping at NVIDIA's heat limit.";
	}

	/// <summary>
	/// Whether the "while gaming" thermal target box is in use (otherwise auto balance switches it itself).
	/// </summary>
	public bool GameThermalTargetEditable => !(this.autoBalance && this.autoBalanceThermalTarget) && this.gpuThermalTargetSupported;

	private bool autoBalanceThermalTarget = true;

	/// <summary>
	/// Whether auto balance may turn the aggressive thermal target on when the GPU gets near its limit.
	/// </summary>
	public bool AutoBalanceThermalTarget
	{
		get => this.autoBalanceThermalTarget;
		set
		{
			this.autoBalanceThermalTarget = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.GameThermalTargetEditable));
			if (!this.loading)
			{
				AeroSettings.Default.AutoBalanceThermalTarget = value;
				AeroSettings.Save();

				this.resetAutoThermal();
				if (this.gameWatcher.IsActive)
					this.requestThermalTarget();
			}
		}
	}

	private int balancePriority = 75;

	/// <summary>
	/// 0 = give the cooling to the CPU, 100 = give it to the GPU, in 5 steps (see <see cref="BalanceSteps"/>).
	/// </summary>
	public int BalancePriority
	{
		get => this.balancePriority;
		set
		{
			int step = Math.Clamp((int)Math.Round(value / 25.0), 0, 4) * 25;
			bool wasCpuFirst = this.balancePriority <= 0;
			this.setLimit(ref this.balancePriority, step, s => s.BalancePriority = step);
			this.OnPropertyChanged(nameof(this.BalanceStepText));
			this.OnPropertyChanged(nameof(this.BalanceAllowsCpuSlowing));
			this.OnPropertyChanged(nameof(this.AutoThermalTargetEditable));

			// "CPU first" never slows the CPU for the GPU: no thermal target (CPU at ~14 W) either.
			if (!this.loading && (step <= 0) != wasCpuFirst)
			{
				this.resetAutoThermal();
				this.cpuSaver.Reset();
				if (this.gameWatcher.IsActive)
					this.requestThermalTarget();
			}
		}
	}

	/// <summary>
	/// A position of the "More cooling for" slider.
	/// </summary>
	public sealed record BalanceStep(int Value, string Name, string Summary, string Description);

	public static IReadOnlyList<BalanceStep> BalanceSteps { get; } =
	[
		new(0, "CPU first", "the CPU is never slowed to help the GPU",
			"The CPU runs as fast as its own temperature limit allows and is never slowed to help the GPU, not even when the GPU has spare capacity. "
			+ "The GPU lowers its own clock to stay under its limit. The thermal target (last resort) and the CPU saver stay off. "
			+ "For CPU-heavy games with uncapped frame rates (e.g. CS2)."),
		new(25, "Mostly CPU", "the GPU slows itself when it's hot",
			"The CPU isn't slowed when the GPU gets hot; the GPU lowers its own clock instead. "
			+ "When the GPU has spare capacity (e.g. a frame cap), the CPU is still trimmed a little to cool the shared heat pipes, "
			+ "and if the CPU goes over its limit, the GPU slows a little too to help."),
		new(50, "Even", "both give way when the GPU nears its limit",
			"When the GPU nears its limit, both give way together: the CPU slows 100 MHz at a time and the GPU lowers its clock as soon as it's over its limit."),
		new(75, "Mostly GPU", "the CPU slows first, 100 MHz at a time",
			"When the GPU nears its limit, the CPU slows first (100 MHz at a time, down to 2.2 GHz), so its share of the cooling goes to the GPU. "
			+ "The GPU's clock is only lowered once the CPU is at 2.2 GHz or the GPU is well over its limit."),
		new(100, "GPU first", "the CPU slows first, 300 MHz at a time",
			"Like 'Mostly GPU', but the CPU gives way faster (300 MHz at a time). "
			+ "Best for GPU-heavy games (e.g. Path of Exile 2) and frame-capped ones (e.g. Rocket League)."),
	];

	/// <summary>
	/// The slider's step for a value.
	/// </summary>
	public static BalanceStep BalanceStepFor(int value) => BalanceSteps[Math.Clamp((int)Math.Round(value / 25.0), 0, 4)];

	/// <summary>
	/// The current slider step, shown under the slider.
	/// </summary>
	public string BalanceStepText
	{
		get
		{
			BalanceStep s = BalanceStepFor(this.balancePriority);
			return $"{s.Name}: {s.Summary}.";
		}
	}

	/// <summary>
	/// Whether auto balance may slow the CPU for the GPU (thermal target, CPU saver): not with "CPU first".
	/// </summary>
	public bool BalanceAllowsCpuSlowing => this.balancePriority > 0;

	/// <summary>
	/// Whether the "thermal target as a last resort" box can be used.
	/// </summary>
	public bool AutoThermalTargetEditable => this.gpuThermalTargetSupported && this.BalanceAllowsCpuSlowing;

	/// <summary>
	/// Fan profiles for the drop-downs, the software fan (recommended) first.
	/// </summary>
	public static IReadOnlyList<EnumerationExtension.EnumerationMember> FanProfileChoices { get; } =
	[
		new(FanProfile.Silent, FanProfiles.Name(FanProfile.Silent)),
		new(FanProfile.AntiThrottle, FanProfiles.Name(FanProfile.AntiThrottle)),
		new(FanProfile.Curve1, FanProfiles.Name(FanProfile.Curve1)),
		new(FanProfile.Curve2, FanProfiles.Name(FanProfile.Curve2)),
		new(FanProfile.Quiet, FanProfiles.Name(FanProfile.Quiet)),
		new(FanProfile.Normal, FanProfiles.Name(FanProfile.Normal)),
		new(FanProfile.Gaming, FanProfiles.Name(FanProfile.Gaming)),
		new(FanProfile.Fixed, FanProfiles.Name(FanProfile.Fixed)),
		new(FanProfile.Auto, FanProfiles.Name(FanProfile.Auto)),
		new(FanProfile.Custom, FanProfiles.Name(FanProfile.Custom)),
	];

	public static IReadOnlyList<LimitChoice> CpuTempTargetChoices { get; } =
	[
		new(0, "No limit"),
		new(95, "95 °C"),
		new(92, "92 °C"),
		new(90, "90 °C"),
		new(88, "88 °C"),
		new(85, "85 °C"),
		new(82, "82 °C"),
		new(80, "80 °C"),
		new(78, "78 °C"),
		new(75, "75 °C"),
		new(72, "72 °C"),
		new(70, "70 °C"),
	];

	private int cpuTempTarget = 85;

	/// <summary>
	/// While gaming, keep the CPU at or below this temperature (°C, 0 = no limit of AeroCtl's own).
	/// </summary>
	public int CpuTempTarget
	{
		get => this.cpuTempTarget;
		set
		{
			this.setLimit(ref this.cpuTempTarget, value, s => s.CpuTempTarget = value);
			if (value <= 0)
				this.cpuGovernor.Reset();
		}
	}

	private string limitStatus = "";

	/// <summary>
	/// What the CPU/GPU limits are doing right now.
	/// </summary>
	public string LimitStatus
	{
		get => this.limitStatus;
		private set
		{
			if (this.limitStatus == value) return;
			this.limitStatus = value;
			this.OnPropertyChanged();
		}
	}

	private bool limitError;

	public bool LimitError
	{
		get => this.limitError;
		private set
		{
			if (this.limitError == value) return;
			this.limitError = value;
			this.OnPropertyChanged();
		}
	}

	// Whether auto balance had the CPU at its top speed for a CPU-heavy moment at the last update.
	private bool cpuBoostSeen;

	/// <summary>
	/// The lower of two limits (MHz, 0 = none).
	/// </summary>
	private static int minLimit(int a, int b) => a > 0 && b > 0 ? Math.Min(a, b) : Math.Max(a, b);

	private async Task updateLimitsAsync(int gpuLimit, bool gpuLimitInUse)
	{
		bool gaming = this.gameWatcher.IsActive;
		bool balancing = gaming && this.autoBalance;
		int cpuLimit = gaming ? this.cpuMaxMhzGaming : this.cpuMaxMhzNormal;
		bool gpuAwake = this.GpuTemperature > 0.0;
		int target = gaming ? this.gpuTempTargetGaming : this.gpuTempTargetNormal;
		int governorCap = 0;
		int fixedCap = gpuLimit;
		int steadyCap = this.updateSteadyGpu(gaming);

		if (balancing)
		{
			// Auto balance replaces the GPU temperature target, and works below the "while gaming" limits.
			int gpuTarget = this.balancerGpuTarget;
			this.updateAutoThermalTarget(gpuTarget);
			int learnedFloor = this.currentCpuFloor();
			this.balancer.LearnedFloor = this.learnCpuFloor ? learnedFloor : 0;
			this.balancer.Update(
				new BalancerInputs(this.CpuTemperature, this.GpuTemperature, this.lastCpuUse, this.lastCpuBusiest,
					this.lastCpuClock, this.lastGpuUse, this.lastGpuClock, this.LastFrames?.Fps,
					this.gameThreadsTrusted ? this.gameThreads.BusiestLastSecond : null),
				this.balancePriority / 100.0, gpuTarget, this.balancerCpuTarget, this.gpuThermalTarget,
				this.cpuMaxMhzGaming, minLimit(this.gpuMaxMhzGaming, steadyCap), this.steadyGpu.Holding, this.gpuThermalThrottling);

			cpuLimit = this.balancer.CpuCap;
			gpuLimit = this.balancer.GpuCap;
			target = gpuTarget;
			this.gpuGovernor.Reset();
			this.cpuGovernor.Reset();

			// Optional: while heat holds the GPU back, slow the CPU further if it has room (never higher than auto
			// balance), so its heat goes to the GPU. Not with "CPU first".
			// When a CPU-heavy moment ends, the saver's old limit from before it would pull the CPU straight down from
			// where the moment ended (e.g. 2.5 to 1.6 GHz just after leaving town, 15 Dec: 66 then 49 fps until the
			// quick checks sent it back up). Drop it: the saver works its way down again, checking as it goes.
			bool boostOver = this.cpuBoostSeen && !this.balancer.CpuBoosted;
			this.cpuBoostSeen = this.balancer.CpuBoosted;
			if (boostOver)
			{
				this.cpuSaver.Release();
				AeroLog.Write(this.balancer.Reason.Contains("moment over") ? this.balancer.Reason : $"CPU-heavy moment over: {this.balancer.Reason}");
			}

			if (this.frameRateCpuSaver && this.BalanceAllowsCpuSlowing && this.balancer.CpuBoosted)
			{
				// The game turned CPU-heavy and auto balance has sped the CPU straight up: the saver steps aside (and
				// keeps what it learned) until the GPU is the busy one again.
			}
			else if (this.frameRateCpuSaver && this.BalanceAllowsCpuSlowing)
			{
				bool gpuHeldByHeat = (this.balancer.GpuEased && this.balancer.GpuCap is > 0 and < 1500 || this.gpuThermalTarget || this.steadyGpu.Holding
				                      || this.balancer.GpuAtHeatLimit)
				                     && !this.balancer.CpuLimited;
				this.cpuSaver.Update(this.lastGpuUse, this.lastCpuBusiest, this.lastCpuUse, this.lastCpuClock, cpuLimit, gpuHeldByHeat);
				if (this.cpuSaver.Cap > 0)
					cpuLimit = cpuLimit > 0 ? Math.Min(cpuLimit, this.cpuSaver.Cap) : this.cpuSaver.Cap;
			}
			else
			{
				this.cpuSaver.Reset();
			}
		}
		else
		{
			this.balancer.Reset();
			this.cpuSaver.Reset();
			this.cpuBoostSeen = false;
			if (this.autoThermalOn)
				this.resetAutoThermal();

			// Temperature target (while gaming): its cap and the fixed cap, whichever is lower.
			governorCap = this.gpuGovernor.Update(target, this.GpuTemperature, this.lastGpuUse, this.lastGpuClock);
			if (governorCap > 0)
				gpuLimit = gpuLimit > 0 ? Math.Min(gpuLimit, governorCap) : governorCap;

			// Same for the CPU's temperature limit.
			int cpuGovernorCap = this.cpuGovernor.Update(gaming ? this.cpuTempTarget : this.cpuTempTargetNormal, this.CpuTemperature, this.lastCpuUse, this.lastCpuClock);
			if (cpuGovernorCap > 0)
				cpuLimit = cpuLimit > 0 ? Math.Min(cpuLimit, cpuGovernorCap) : cpuGovernorCap;

			// And the steady GPU clock.
			gpuLimit = minLimit(gpuLimit, steadyCap);
		}

		// GPU undervolt: keep the GPU at or below its normal top speed, so the offset only ever lowers the voltage
		// (higher-than-normal clocks in light scenes are where offsets usually crash).
		if (this.offsetActive)
			gpuLimit = gpuLimit > 0 ? Math.Min(gpuLimit, this.stockTopMhz) : this.stockTopMhz;

		// Outside games, let the CPU slow down when it isn't busy; while gaming, the plan's full-speed settings (with
		// the minimum state equal to a CPU limit below the base speed, or Windows would ignore that limit).
		this.cpuLimiter.Apply(cpuLimit, this.lastCpuClock);
		this.cpuEfficiency.Apply(this.cpuPowerSaving && !gaming, this.cpuLimiter.AppliedState);

		if (gpuLimitInUse || target > 0 || balancing || steadyCap > 0 || this.offsetActive || this.gpuLimiter.AppliedMhz is > 0)
			await Task.Run(() => this.gpuLimiter.Update(gpuLimit, gpuAwake));

		await this.updateMemoryAsync(gpuAwake);
		string memNote = this.memLimiter.AppliedMhz is int mem && mem > 0
			? $" · GPU memory {GpuMemoryLimiter.Label(mem)}"
			: this.memLimiter.Error is string memErr && (gaming ? this.memGameInForce : this.gpuMemMhzNormal) > 0
				? $" · GPU memory limit failed: {memErr}"
				: "";

		if (balancing)
		{
			string c = cpuLimit > 0 ? $"CPU {cpuLimit / 1000.0:0.0} GHz" : "CPU free";
			if (this.cpuMaxMhzGaming > 0)
				c += $" (max {this.cpuMaxMhzGaming / 1000.0:0.0})";
			string g = gpuLimit > 0 ? $"GPU {gpuLimit} MHz" : "GPU free";
			if (steadyCap > 0 && (this.gpuMaxMhzGaming <= 0 || steadyCap < this.gpuMaxMhzGaming))
				g += $" (steady {steadyCap})";
			else if (this.gpuMaxMhzGaming > 0)
				g += $" (max {this.gpuMaxMhzGaming})";
			if (this.gpuThermalTarget)
				g += this.autoThermalOn ? ", thermal target on (auto)" : ", thermal target on";
			string err = this.cpuLimiter.Error ?? this.gpuLimiter.Error;
			this.LimitStatus = err != null
				? $"Auto balance problem: {err}"
				: $"Auto balance: {c}, {g}{memNote} · CPU {this.CpuTemperature:F0} °C, GPU {this.GpuTemperature:F0} °C (target {target} °C) · {this.balancer.Reason}"
				  + (this.frameRateCpuSaver && this.balancer.CpuBoosted ? " · CPU saver: paused while the game needs the CPU"
					  : this.frameRateCpuSaver && this.cpuSaver.Reason.Length > 0 ? $" · CPU saver: {this.cpuSaver.Reason}" : "")
				  + (cpuLimit is > 0 and < 2200 && this.cpuLimiter.BelowBaseIgnored ? " · Windows isn't applying CPU limits below 2.2 GHz (power plan)" : "");
			this.LimitError = err != null;
			return;
		}

		// Status line.
		string when = gaming ? "while gaming" : "now";
		string cpu = this.cpuLimiter.Error != null
			? $"CPU limit failed: {this.cpuLimiter.Error}"
			: cpuLimit > 0 ? $"CPU capped at {cpuLimit / 1000.0:0.0} GHz {when}" : $"CPU not limited {when}";

		string gpu;
		if (steadyCap > 0 && steadyCap == gpuLimit && this.gpuLimiter.Error == null)
			gpu = $"GPU held at {steadyCap} MHz (steady clock)";
		else if (governorCap > 0 && governorCap == gpuLimit && this.gpuLimiter.Error == null)
			gpu = $"GPU held at {governorCap} MHz to stay near {target} °C";
		else if (target > 0 && gpuLimit <= 0)
			gpu = fixedCap > 0 ? $"GPU capped at {fixedCap} MHz" : $"GPU free (below {target} °C)";
		else if (gpuLimit <= 0)
			gpu = "GPU not limited";
		else if (this.gpuLimiter.Error != null)
			gpu = $"GPU limit failed: {this.gpuLimiter.Error}";
		else if (!gpuAwake)
			gpu = $"GPU cap {gpuLimit} MHz (applied when the GPU wakes up)";
		else
			gpu = $"GPU capped at {gpuLimit} MHz";

		this.LimitStatus = $"{cpu} · {gpu}{memNote}";
		if (cpuLimit > 0 && this.cpuLimiter.BelowBaseIgnored)
			this.LimitStatus += " · Windows isn't applying CPU limits below 2.2 GHz (power plan)";
		if (this.cpuEfficiency.Error != null)
			this.LimitStatus += $" · CPU power saving failed: {this.cpuEfficiency.Error}";
		this.LimitError = this.cpuLimiter.Error != null || this.cpuEfficiency.Error != null || (gpuLimit > 0 && this.gpuLimiter.Error != null);
	}

	#endregion

	#region Keyboard lighting

	public static IReadOnlyList<KeyboardEffectChoice> KeyboardEffectChoices => KeyboardLighting.Choices;

	public sealed record PresetColorChoice(RgbEffectColor Value, string Label);

	public static IReadOnlyList<PresetColorChoice> KeyboardPresetColors { get; } =
	[
		new(RgbEffectColor.White, "White"),
		new(RgbEffectColor.Red, "Red"),
		new(RgbEffectColor.Orange, "Orange"),
		new(RgbEffectColor.Yellow, "Yellow"),
		new(RgbEffectColor.Green, "Green"),
		new(RgbEffectColor.Blue, "Blue"),
		new(RgbEffectColor.Purple, "Purple"),
		new(RgbEffectColor.Random, "Random"),
	];

	public static IReadOnlyList<LimitChoice> KeyboardDirections { get; } =
	[
		new(1, "→ Right"),
		new(2, "← Left"),
		new(3, "↑ Up"),
		new(4, "↓ Down"),
	];

	private string keyboardEffect = KeyboardLighting.LeaveId;

	public string KeyboardEffect
	{
		get => this.keyboardEffect;
		set
		{
			this.keyboardEffect = KeyboardLighting.Find(value).Id;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.KeyboardChoice));
			this.saveKeyboard();
		}
	}

	/// <summary>
	/// The selected effect (for showing only the settings it uses).
	/// </summary>
	public KeyboardEffectChoice KeyboardChoice => KeyboardLighting.Find(this.keyboardEffect);

	private RgbEffectColor keyboardPresetColor = RgbEffectColor.White;

	public RgbEffectColor KeyboardPresetColor
	{
		get => this.keyboardPresetColor;
		set
		{
			this.keyboardPresetColor = value;
			this.OnPropertyChanged();
			this.saveKeyboard();
		}
	}

	private int keyboardSpeed = 5;

	public int KeyboardSpeed
	{
		get => this.keyboardSpeed;
		set
		{
			this.keyboardSpeed = Math.Clamp(value, 1, 10);
			this.OnPropertyChanged();
			this.saveKeyboard();
		}
	}

	private int keyboardDirection = 1;

	public int KeyboardDirection
	{
		get => this.keyboardDirection;
		set
		{
			this.keyboardDirection = Math.Clamp(value, 1, 4);
			this.OnPropertyChanged();
			this.saveKeyboard();
		}
	}

	private string keyboardColor1 = "#00A0FF";

	public string KeyboardColor1
	{
		get => this.keyboardColor1;
		set
		{
			this.keyboardColor1 = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.KeyboardColor1Brush));
			this.saveKeyboard();
		}
	}

	private string keyboardColor2 = "#FF2878";

	public string KeyboardColor2
	{
		get => this.keyboardColor2;
		set
		{
			this.keyboardColor2 = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.KeyboardColor2Brush));
			this.saveKeyboard();
		}
	}

	private string keyboardGameKeysColor = "#FF5000";

	public string KeyboardGameKeysColor
	{
		get => this.keyboardGameKeysColor;
		set
		{
			this.keyboardGameKeysColor = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.KeyboardGameKeysBrush));
			this.saveKeyboard();
		}
	}

	private bool keyboardHighlightGameKeys = true;

	public bool KeyboardHighlightGameKeys
	{
		get => this.keyboardHighlightGameKeys;
		set
		{
			this.keyboardHighlightGameKeys = value;
			this.OnPropertyChanged();
			this.saveKeyboard();
		}
	}

	public System.Windows.Media.Brush KeyboardColor1Brush => toBrush(this.keyboardColor1);
	public System.Windows.Media.Brush KeyboardColor2Brush => toBrush(this.keyboardColor2);
	public System.Windows.Media.Brush KeyboardGameKeysBrush => toBrush(this.keyboardGameKeysColor);

	private static System.Windows.Media.Brush toBrush(string hex)
	{
		try
		{
			return new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
		}
		catch (Exception)
		{
			return System.Windows.Media.Brushes.Gray;
		}
	}

	private string keyboardStatus;

	/// <summary>
	/// Keyboard lighting problem, or null.
	/// </summary>
	public string KeyboardStatus
	{
		get => this.keyboardStatus;
		private set
		{
			if (this.keyboardStatus == value) return;
			this.keyboardStatus = value;
			this.OnPropertyChanged();
		}
	}

	public static IReadOnlyList<LimitChoice> KeyboardBrightnessChoices { get; } =
	[
		new(0, "Off"),
		new(1, "Low"),
		new(2, "High"),
	];

	private int keyboardBrightness = -1; // The profile's level (-1 = none chosen yet: as the keyboard has it).
	private int keyboardLevelNow = -1;   // The level the keyboard has (read from it).
	private DateTime keyboardLevelReadAt = DateTime.MinValue;

	/// <summary>
	/// Keyboard backlight level: 0 = off, 1 = low, 2 = high. Fn + Space changes it too (and it's remembered in the
	/// profile in use).
	/// </summary>
	public int KeyboardBrightness
	{
		get => this.keyboardBrightness >= 0 ? this.keyboardBrightness : this.keyboardLevelNow;
		set
		{
			value = Math.Clamp(value, 0, 2);
			if (value == this.keyboardBrightness)
				return;
			this.keyboardBrightness = value;
			this.OnPropertyChanged();
			if (!this.loading)
				AeroLog.Write($"Keyboard backlight set to {KeyboardBrightnessChoices[value].Label.ToLowerInvariant()}");
			this.saveKeyboard();
		}
	}

	/// <summary>
	/// Fn + Space was pressed: remembers the new level in the profile and applies it (in case the keyboard didn't
	/// itself). Returns the level.
	/// </summary>
	public async Task<int> KeyboardBacklightKeyAsync(int level)
	{
		level = Math.Clamp(level, 0, 2);
		this.keyboardLevelNow = level;
		if (this.keyboardBrightness != level)
		{
			this.keyboardBrightness = level;
			this.saveKeyboard();
		}

		this.OnPropertyChanged(nameof(this.KeyboardBrightness));
		await this.updateKeyboardAsync();
		return level;
	}

	private bool fnKeyPopups = true;

	/// <summary>
	/// Show a pop-up when an Fn key changes something (screen or keyboard brightness, fans, Wi-Fi, ...).
	/// </summary>
	public bool FnKeyPopups
	{
		get => this.fnKeyPopups;
		set
		{
			if (value == this.fnKeyPopups)
				return;
			this.fnKeyPopups = value;
			this.OnPropertyChanged();
			if (!this.loading)
			{
				AeroSettings.Default.FnKeyPopups = value;
				AeroSettings.Save();
			}
		}
	}

	private bool gigabyteOsdRunning;
	private DateTime gigabyteOsdCheckedAt = DateTime.MinValue;

	/// <summary>
	/// Whether Gigabyte Control Center's own pop-up program (OSDwindow.exe) is running, so both would show.
	/// </summary>
	public bool GigabyteOsdRunning
	{
		get => this.gigabyteOsdRunning;
		private set
		{
			if (value == this.gigabyteOsdRunning)
				return;
			this.gigabyteOsdRunning = value;
			this.OnPropertyChanged();
		}
	}

	private void checkGigabyteOsd()
	{
		DateTime now = DateTime.UtcNow;
		if (now - this.gigabyteOsdCheckedAt < TimeSpan.FromSeconds(30))
			return;
		this.gigabyteOsdCheckedAt = now;
		try
		{
			System.Diagnostics.Process[] p = System.Diagnostics.Process.GetProcessesByName("OSDwindow");
			this.GigabyteOsdRunning = p.Length > 0;
			foreach (System.Diagnostics.Process x in p)
				x.Dispose();
		}
		catch (Exception)
		{
			// Ignore.
		}
	}

	private void saveKeyboard()
	{
		if (this.loading)
			return;

		AeroSettings s = AeroSettings.Default;
		s.KeyboardBrightness = this.keyboardBrightness;
		s.KeyboardEffect = this.keyboardEffect;
		s.KeyboardPresetColor = (int)this.keyboardPresetColor;
		s.KeyboardSpeed = this.keyboardSpeed;
		s.KeyboardDirection = this.keyboardDirection;
		s.KeyboardColor1 = this.keyboardColor1;
		s.KeyboardColor2 = this.keyboardColor2;
		s.KeyboardGameKeysColor = this.keyboardGameKeysColor;
		s.KeyboardHighlightGameKeys = this.keyboardHighlightGameKeys;
		AeroSettings.Save();
	}

	/// <summary>
	/// Sends the keyboard lighting again (e.g. after sleep, when the keyboard may have reset itself).
	/// </summary>
	public void InvalidateKeyboard() => this.keyboard.Invalidate();

	private async Task updateKeyboardAsync(bool readLevel = false)
	{
		KeyboardLightingSettings settings = new(
			this.keyboardEffect, this.keyboardPresetColor, this.keyboardSpeed, this.keyboardDirection,
			this.keyboardColor1, this.keyboardColor2, this.keyboardHighlightGameKeys, this.keyboardGameKeysColor,
			this.keyboardBrightness);

		await this.keyboard.ApplyAsync(settings, Math.Max(this.CpuTemperature, this.GpuTemperature), this.gameWatcher.IsActive);
		this.KeyboardStatus = this.keyboard.Error;

		// While the window is open, check now and then what the keyboard has (in case Fn + Space changed it without
		// AeroCtl hearing about it), so the drop-down shows the truth.
		if (readLevel && this.Aero.Keyboard.Rgb != null && DateTime.UtcNow - this.keyboardLevelReadAt > TimeSpan.FromSeconds(5))
		{
			this.keyboardLevelReadAt = DateTime.UtcNow;
			await this.keyboard.ReadLevelAsync();
		}

		int now = this.keyboard.Level ?? -1;
		if (now != this.keyboardLevelNow)
		{
			this.keyboardLevelNow = now;

			// Changed on the keyboard (Fn + Space): remember it in the profile.
			if (now >= 0 && this.keyboardBrightness >= 0 && now != this.keyboardBrightness)
			{
				this.keyboardBrightness = now;
				this.saveKeyboard();
			}

			this.OnPropertyChanged(nameof(this.KeyboardBrightness));
		}
	}

	#endregion

	#region Tray icon

	public static IReadOnlyList<LimitChoice> TrayIconModes { get; } =
	[
		new(0, "AeroCtl logo"),
		new(1, "CPU and GPU temps"),
		new(2, "Hottest temp"),
		new(3, "CPU temp"),
		new(4, "GPU temp"),
	];

	private int trayIconMode = 1;

	/// <summary>
	/// What the tray icon shows (see <see cref="TrayIconModes"/>).
	/// </summary>
	public int TrayIconMode
	{
		get => this.trayIconMode;
		set
		{
			this.trayIconMode = Math.Clamp(value, 0, 4);
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.TrayIconMode = this.trayIconMode;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region Readable status

	/// <summary>
	/// GPU temperature for display; the laptop reports 0 while the GPU is switched off.
	/// </summary>
	public string GpuTemperatureText => this.GpuTemperature > 0.0 ? $"{this.GpuTemperature:F0} °C" : "asleep";

	/// <summary>
	/// Short status for the tray icon tooltip (max. 127 characters).
	/// </summary>
	public string TrayText
	{
		get
		{
			string text = $"AeroCtl Plus – CPU {this.CpuTemperature:F0} °C, GPU {this.GpuTemperatureText}\nFans: {describeProfile(this.EffectiveFanProfile)}";
			if (this.gameWatcher.IsActive)
				text += $"\nGame mode: {this.gameWatcher.GameName}";
			return text.Length > 127 ? text[..127] : text;
		}
	}

	#endregion

	#region DisplayAvailable

	private bool displayAvailable;

	public bool DisplayAvailable
	{
		get => this.displayAvailable;
		private set
		{
			this.displayAvailable = value;
			this.OnPropertyChanged();
		}
	}

	#endregion

	#region DisplayFrequency

	private uint? displayFrequency;

	public uint? DisplayFrequency
	{
		get => this.displayFrequency;
		set
		{
			this.displayFrequency = value;
			this.OnPropertyChanged();

			if (!this.updating.Value && value.HasValue)
				this.updates.Enqueue(() => Task.Run(() => { this.Aero.Display.SetIntegratedDisplayFrequency(value.Value); }));
		}
	}

	#endregion

	#region DisplayFrequencies

	private IReadOnlyList<uint> displayFrequencies;

	public IReadOnlyList<uint> DisplayFrequencies
	{
		get => this.displayFrequencies;
		private set
		{
			this.displayFrequencies = value;
			this.OnPropertyChanged();
			this.OnPropertyChanged(nameof(this.DisplayFrequencyChoices));
		}
	}

	public IReadOnlyList<uint> DisplayFrequencyChoices
	{
		get
		{
			List<uint> frequencies = new((this.DisplayFrequencies?.Count ?? 0) + 1) { 0 };

			if (this.DisplayFrequencies != null)
			{
				frequencies.AddRange(this.DisplayFrequencies);
			}

			return frequencies;
		}
	}

	#endregion

	#region DisplayFrequencyAc

	private uint displayFrequencyAc;

	public uint DisplayFrequencyAc
	{
		get => this.displayFrequencyAc;
		set
		{
			this.displayFrequencyAc = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.DisplayFrequencyAc = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region DisplayFrequencyDc

	private uint displayFrequencyDc;

	public uint DisplayFrequencyDc
	{
		get => this.displayFrequencyDc;
		set
		{
			this.displayFrequencyDc = value;
			this.OnPropertyChanged();

			if (!this.loading)
			{
				AeroSettings.Default.DisplayFrequencyDc = value;
				AeroSettings.Save();
			}
		}
	}

	#endregion

	#region RgbControlAvailable

	public bool RgbControlAvailable => this.Aero.Keyboard.Rgb != null;

	#endregion

	#region Constructors

	public AeroController(Aero aero)
	{
		this.Aero = aero;
		this.autoStaticControl = new AutoStaticControl(this);
		this.updating = new AsyncLocal<bool>();
		this.updates = new ConcurrentQueue<Func<Task>>();

		AeroSettings.Default.CpuFrequencyOriginals ??= new Dictionary<string, uint[]>();
		this.cpuLimiter = new CpuFrequencyLimiter(AeroSettings.Default.CpuFrequencyOriginals, AeroSettings.Save);
		AeroSettings.Default.CpuEfficiencyOriginals ??= new Dictionary<string, uint[]>();
		this.cpuEfficiency = new CpuEfficiency(AeroSettings.Default.CpuEfficiencyOriginals, AeroSettings.Save);
		this.cpuEfficiency.Changed += (_, msg) => AeroLog.Write(msg);
		this.cpuLimiter.Changed += (_, msg) =>
		{
			// Auto balance moves the CPU limit every few seconds; don't fill the log with that.
			DateTime now = DateTime.UtcNow;
			if (msg.Contains("removed") || now - this.lastCpuLimitLog > TimeSpan.FromSeconds(30))
			{
				this.lastCpuLimitLog = now;
				AeroLog.Write(msg);
			}
		};
		this.keyboard = new KeyboardLighting(() => this.Aero.Keyboard.Rgb);
		this.memLimiter.Changed += (_, msg) => AeroLog.Write(msg);
		this.memLimiter.ClocksFound += this.onMemClocksFound;
		this.gpuLimiter.Changed += (_, msg) =>
		{
			// The temperature target nudges the cap every few seconds; don't fill the log with that.
			DateTime now = DateTime.UtcNow;
			if (msg.Contains("failed") || msg.Contains("removed") || now - this.lastGpuLimitLog > TimeSpan.FromSeconds(30))
			{
				this.lastGpuLimitLog = now;
				AeroLog.Write(msg);
			}
		};
	}

	#endregion

	#region Methods

	public void Load()
	{
		this.loading = true;
		try
		{
			AeroSettings s = AeroSettings.Default;
			this.StartMinimized = s.StartMinimized;
			// The settings are already moved over to the 1.8 fan profiles when they're loaded; this only guards
			// against anything that slipped through.
			bool desktopSilent = s.DesktopFanConfig == null || s.DesktopFanConfig.SameAs(FanConfig.CreateQuietPreset());
			bool gamingAntiThrottle = s.SoftwareFanConfig?.SameAs(FanConfig.CreateAntiThrottlePreset()) == true;
			FanProfile loadFan(int stored, bool gamingSlot) =>
				(FanProfile)FanProfiles.Migrate(stored, gamingSlot, desktopSilent, gamingAntiThrottle);

			this.FanProfile = loadFan(s.FanProfile, false);
			this.FanProfileAlt = loadFan(s.FanProfileAlt, false);
			this.FixedFanSpeed = s.FixedFanSpeed;
			this.AutoFanAdjust = s.AutoFanAdjust;
			this.DisplayFrequencyAc = s.DisplayFrequencyAc;
			this.DisplayFrequencyDc = s.DisplayFrequencyDc;
			this.ChargeStopEnabled = s.ChargeStop >= 0;
			this.ChargeStop = s.ChargeStop >= 0 ? s.ChargeStop : 97;
			// Unused custom curves start as copies of the presets.
			this.CustomFanConfig1 = s.SoftwareFanConfig ?? FanConfig.CreateAntiThrottlePreset();
			this.CustomFanConfig2 = s.DesktopFanConfig ?? FanConfig.CreateQuietPreset();
			this.AutoStaticControl = s.AutoStaticControl;
			this.AutoGameMode = s.AutoGameMode;
			this.GameFanProfile = Enum.IsDefined(typeof(FanProfile), s.GameFanProfile) ? loadFan(s.GameFanProfile, true) : FanProfile.Gaming;
			this.GameThermalTarget = s.GameThermalTarget;
			this.GameDetectByGpu = s.GameDetectByGpu;
			this.GameList.Clear();
			foreach (string app in s.Profiles[s.ActiveProfile].Apps)
				this.GameList.Add(app);
			this.loadList(this.NotGameList, s.NotGameList);
			this.saveGameLists();
			this.ThrottleLogging = s.ThrottleLogging;
			this.thermalTargetChoice = s.ThermalTarget;
			this.OnPropertyChanged(nameof(this.NormalThermalTarget));
			this.TrayIconMode = s.TrayIconMode;
			this.CpuMaxMhzNormal = s.CpuMaxMhzNormal;
			this.CpuMaxMhzGaming = s.CpuMaxMhzGaming;
			this.GpuMaxMhzNormal = s.GpuMaxMhzNormal;
			this.GpuMaxMhzGaming = s.GpuMaxMhzGaming;
			this.GpuTempTargetGaming = s.GpuTempTargetGaming;
			this.AutoBalance = s.AutoBalance;
			this.AutoBalanceThermalTarget = s.AutoBalanceThermalTarget;
			this.GpuClockOffsetMhz = s.GpuClockOffset;
			this.CpuPowerSaving = s.CpuPowerSaving;
			this.OwnPowerPlan = s.OwnPowerPlan;
			this.FrameRateCpuSaver = s.FrameRateCpuSaver;
			this.BalancePriority = s.BalancePriority;
			this.CpuTempTarget = s.CpuTempTarget is 0 or (>= 70 and <= 100) ? s.CpuTempTarget : 85;
			this.CpuTempTargetNormal = s.CpuTempTargetNormal is 0 or (>= 70 and <= 100) ? s.CpuTempTargetNormal : 0;
			this.GpuTempTargetNormal = s.GpuTempTargetNormal is 0 or (>= 60 and <= 90) ? s.GpuTempTargetNormal : 0;
			this.KeyboardEffect = s.KeyboardEffect;
			this.KeyboardPresetColor = Enum.IsDefined(typeof(RgbEffectColor), s.KeyboardPresetColor) ? (RgbEffectColor)s.KeyboardPresetColor : RgbEffectColor.White;
			this.KeyboardSpeed = s.KeyboardSpeed;
			this.KeyboardDirection = s.KeyboardDirection;
			this.KeyboardColor1 = s.KeyboardColor1;
			this.KeyboardColor2 = s.KeyboardColor2;
			this.KeyboardGameKeysColor = s.KeyboardGameKeysColor;
			this.KeyboardHighlightGameKeys = s.KeyboardHighlightGameKeys;
			this.keyboardBrightness = s.KeyboardBrightness is >= 0 and <= 2 ? s.KeyboardBrightness : -1;
			this.OnPropertyChanged(nameof(this.KeyboardBrightness));
			this.FnKeyPopups = s.FnKeyPopups;
			this.GpuMemMhzNormal = Math.Max(0, s.GpuMemMhzNormal);
			this.GpuMemMhzGaming = Math.Max(0, s.GpuMemMhzGaming);
			this.FrameRateTarget = Math.Max(0, s.FrameRateTarget);
			this.LearnCpuFloor = s.LearnCpuFloor;
			this.SteadyGpuClock = s.SteadyGpuClock;
			this.GpuPowerConfig = s.GpuTurbo; // Set in the firmware on the next update if it changed.
		}
		finally
		{
			this.FanProfileInvalid = true;
			this.loading = false;
		}

		this.gpuMemChoices = null;
		this.OnPropertyChanged(nameof(this.GpuMemChoices));
		this.refreshProfiles();
		this.refreshGameSummary();
		this.refreshCpuFloorStatus();
		this.refreshSteadyGpuStatus();
	}

	private async Task applyFanProfileAsync()
	{
		FanProfile newProfile = this.EffectiveFanProfile;
		Debug.WriteLine($"Applying fan profile {newProfile}");

		if (this.swFanController != null)
		{
			SoftwareFanController swCtl = this.swFanController;
			this.swFanController = null;

			await swCtl.StopAsync();
		}

		if (FanProfiles.IsSoftware(newProfile))
		{
			// Make sure the temperatures are fresh before the software fan starts.
			await this.readTemperaturesAsync();
			this.swFanController = new SoftwareFanController(this.softwareFanConfigFor(newProfile), new FanProviderImpl(this))
			{
				Log = AeroLog.Write,
			};
			AeroLog.Write($"Fan profile {FanProfiles.Name(newProfile)} applied (software fan)");

			// Some firmware fan modes also switch the thermal target; keep the user's (or game mode's) choice.
			this.requestThermalTarget();
			return;
		}

		await this.setHardwareFanProfileAsync(newProfile);

		AeroLog.Write($"Fan profile {newProfile} applied");

		// The hardware fan modes switch the thermal target too (Quiet = on, Normal/Gaming = off). Put back the
		// remembered choice (or game mode's) every time a profile is applied, e.g. after sleep or unlocking the PC.
		this.requestThermalTarget();
	}

	private async Task applyPendingThermalTargetAsync()
	{
		if (this.pendingThermalTarget is not bool value)
			return;

		this.pendingThermalTarget = null;

		if (this.Aero.Gpu is not P7GpuController gpu || !this.GpuThermalTargetSupported)
			return;

		try
		{
			await gpu.SetThermalTargetEnabledAsync(value);

			// Called while updating, so this only updates the UI.
			this.GpuThermalTarget = value;
			this.OnPropertyChanged(nameof(this.GameModeSummary));
			AeroLog.Write($"Thermal target set to {(value ? "on" : "off")}");

			// Changing the thermal target can make the firmware take fan control back; remind it of the software fan speed.
			this.swFanController?.Reassert();
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Could not set thermal target: {ex}");
		}
	}

	private async Task setHardwareFanProfileAsync(FanProfile newProfile)
	{
		switch (newProfile)
		{
			case FanProfile.Quiet:
				await this.Aero.Fans.SetQuietAsync();
				break;
			case FanProfile.Normal:
				await this.Aero.Fans.SetNormalAsync();
				break;
			case FanProfile.Gaming:
				await this.Aero.Fans.SetGamingAsync();
				break;
			case FanProfile.Fixed:
				await this.Aero.Fans.SetFixedAsync(this.FixedFanSpeed);
				break;
			case FanProfile.Auto:
				await this.Aero.Fans.SetAutoAsync(this.AutoFanAdjust);
				break;
			case FanProfile.Custom:
				await this.Aero.Fans.SetCustomAsync();
				break;
			default:
				throw new InvalidEnumArgumentException(nameof(this.FanProfile), (int)newProfile, typeof(FanProfile));
		}
	}

	private async Task readTemperaturesAsync()
	{
		this.CpuTemperature = await this.Aero.Cpu.GetTemperatureAsync();
		this.GpuTemperature = await this.Aero.Gpu.GetTemperatureAsync() ?? 0.0;
		Interlocked.Exchange(ref this.temperatureTimestamp, Stopwatch.GetTimestamp());
	}

	public async Task UpdateAsync(UpdateMode mode)
	{
		// Game detection first, so its changes are applied in this same update.
		await this.updateGameModeAsync();

		bool changedSomething = false;
		while (this.updates.TryDequeue(out Func<Task> updateFunc))
		{
			await updateFunc();
			changedSomething = true;
		}

		// Firmware settings changed by the user (thermal target, GPU boost, ...) can reset the fans; re-send the
		// software fan speed.
		if (changedSomething)
			this.swFanController?.Reassert();

		Debug.Assert(!this.updating.Value);

		this.updating.Value = true;
		try
		{
			if (mode >= UpdateMode.Full)
			{
				this.BaseBoard = this.Aero.BaseBoard;
				this.Sku = this.Aero.Sku;
				this.SerialNumber = this.Aero.SerialNumber;
				this.BiosVersion = string.Join("; ", this.Aero.BiosVersions);
				this.BatteryState = this.Aero.Battery.State;

				if (this.Aero.Keyboard.Rgb != null)
					this.KeyboardFwVersion = await this.Aero.Keyboard.Rgb.GetFirmwareVersionAsync();
			}

			// Apply fan profile changes in any mode (game mode can switch profiles while the window is hidden).
			if (this.FanProfileInvalid)
			{
				this.FanProfileInvalid = false;
				try
				{
					await this.applyFanProfileAsync();
					this.FanException = null;
				}
				catch (Exception ex)
				{
					this.FanException = ex;
				}
			}

			if (this.Aero.Gpu is P7GpuController gpuCaps)
			{
				// Needed from the start, not only once the window has been opened: without it, the thermal target
				// wasn't put back after startup (Quiet mode left it on) and auto balance couldn't switch it from the tray.
				this.GpuThermalTargetSupported = gpuCaps.ThermalTargetSupported ?? true;
				this.GpuAiBoostSupported = gpuCaps.AiBoostSupported ?? true;

				if (!this.gpuStateRead)
				{
					this.gpuStateRead = true;
					try
					{
						if (this.GpuAiBoostSupported)
							this.GpuAiBoost = await gpuCaps.GetAiBoostEnabledAsync();
						if (this.GpuThermalTargetSupported && this.pendingThermalTarget == null)
							this.GpuThermalTarget = await gpuCaps.GetThermalTargetEnabledAsync();
					}
					catch (Exception ex)
					{
						Debug.WriteLine($"Could not read GPU settings: {ex}");
					}

					// Only tells whether Turbo can be set; the choice itself is AeroCtl's (per profile).
					if (gpuCaps.PowerConfigSupported != false)
					{
						try
						{
							await gpuCaps.GetPowerConfigAsync();
						}
						catch (Exception ex)
						{
							Debug.WriteLine($"Could not check GPU Turbo: {ex}");
						}
					}
				}

				this.GpuPowerConfigSupported = gpuCaps.PowerConfigSupported == true;
				await this.applyGpuTurboAsync(gpuCaps);
			}

			await this.applyPendingThermalTargetAsync();

			if (mode >= UpdateMode.Normal)
			{
				if (this.Aero.Gpu is P7GpuController newGpu)
				{
					this.GpuConfigAvailable = true;

					// Default to true for undetermined support status.
					this.GpuAiBoostSupported = newGpu.AiBoostSupported ?? true;
					this.GpuDynamicBoostSupported = newGpu.DynamicBoostSupported ?? true;
					this.GpuThermalTargetSupported = newGpu.ThermalTargetSupported ?? true;

					// Update GPU settings for those that are supported. (Turbo isn't read back: AeroCtl keeps it.)
					this.GpuAiBoost = this.GpuAiBoostSupported && await newGpu.GetAiBoostEnabledAsync();
					this.GpuDynamicBoost = this.GpuDynamicBoostSupported && await newGpu.GetDynamicBoostAsync();
					this.GpuThermalTarget = this.GpuThermalTargetSupported && await newGpu.GetThermalTargetEnabledAsync();

					// First run with this version: remember whatever the current fan profile set up.
					if (this.thermalTargetChoice == null && this.GpuThermalTargetSupported && this.pendingThermalTarget == null)
					{
						this.thermalTargetChoice = this.gpuThermalTarget;
						AeroSettings.Default.ThermalTarget = this.gpuThermalTarget;
						AeroSettings.Save();
						this.OnPropertyChanged(nameof(this.NormalThermalTarget));
					}
				}

				(this.FanRpm1, this.FanRpm2) = await this.Aero.Fans.GetRpmAsync();
				this.FanPwm = await this.Aero.Fans.GetPwmAsync() * 100;
				this.DisplayBrightness = this.Aero.Display.Brightness;
				this.DisplayFrequency = this.Aero.Display.GetIntegratedDisplayFrequency();
				this.DisplayAvailable = this.DisplayFrequency != null;
				this.DisplayFrequencies = this.Aero.Display.GetIntegratedDisplayFrequencies().OrderBy(hz => hz).ToImmutableArray();

				this.SmartCharge = await this.Aero.Battery.GetSmartChargeAsync();
				this.ChargeStopEnabled = await this.Aero.Battery.GetChargePolicyAsync() == ChargePolicy.CustomStop;
				this.ChargeStop = await this.Aero.Battery.GetChargeStopAsync();
				this.BatteryCycles = await this.Aero.Battery.GetCyclesAsync();
				this.BatteryHealth = await this.Aero.Battery.GetHealthAsync();

				BatteryStatus status = await this.Aero.Battery.GetStatusAsync();
				this.BatteryCharge = status.Charge;
				this.BatteryChargePercent = status.ChargePercent;
				this.BatteryChargeRate = status.ChargeRate;
				this.BatteryDischargeRate = status.DischargeRate;
				this.BatteryVoltage = status.Voltage;

				this.WifiEnabled = await this.Aero.GetWifiEnabledAsync();
				this.BluetoothEnabled = await this.Aero.Bluetooth.GetEnabledAsync();
				this.CameraEnabled = await this.Aero.GetCameraEnabledAsync();
				this.SleepUsbCharge = await this.Aero.GetSleepUsbCharge();
				this.SleepUsbChargeSupported = this.SleepUsbCharge != null;
				this.HibernationUsbCharge = await this.Aero.GetHibernationUsbCharge();
				this.HibernationUsbChargeSupported = this.HibernationUsbCharge != null;
			}

			bool softwareFan = this.swFanController != null;
			bool monitor = mode >= UpdateMode.Normal || this.gameWatcher.IsActive || this.throttleLogging;
			int gpuLimit = this.gameWatcher.IsActive ? this.gpuMaxMhzGaming : this.gpuMaxMhzNormal;
			bool gpuLimitInUse = this.gpuMaxMhzGaming > 0 || this.gpuMaxMhzNormal > 0;

			bool keyboardTemps = this.keyboardEffect == KeyboardLighting.TemperatureId;
			bool trayTemps = this.trayIconMode != 0;

			if (monitor || softwareFan || gpuLimitInUse || keyboardTemps || trayTemps)
			{
				// Only update if UI is visible, software fan is on, a game is running, the log is on, or the GPU limit
				// needs to know whether the GPU is awake. (These come from the laptop's controller chip and don't wake the GPU.)
				await this.readTemperaturesAsync();
			}

			if (monitor)
				await this.updateThrottleMonitorAsync();
			else
				this.gpuThermalThrottling = false;

			await this.updateGpuOffsetAsync();
			await this.updateLimitsAsync(gpuLimit, gpuLimitInUse);
			await this.updateKeyboardAsync(mode >= UpdateMode.Normal);
			if (mode >= UpdateMode.Normal)
				this.checkGigabyteOsd();

			this.SoftwareFanStatus = this.swFanController?.Status;
			this.OnPropertyChanged(nameof(this.GameModeSummary));

			if (mode >= UpdateMode.Normal || this.DisplayFrequencyDc > 0 || this.DisplayFrequencyAc > 0)
			{
				// Only update if UI is visible or display Hz per battery mode is set.
				BatteryState prevBatteryState = this.BatteryState;
				this.BatteryState = this.Aero.Battery.State;

				if (this.BatteryState != prevBatteryState)
				{
					if (this.BatteryState == BatteryState.DC && this.DisplayFrequencyDc > 0)
					{
						Debug.WriteLine($"Changing display frequency to {this.DisplayFrequencyDc}");
						this.Aero.Display.SetIntegratedDisplayFrequency(this.DisplayFrequencyDc);
					}

					if (this.BatteryState != BatteryState.DC && this.DisplayFrequencyAc > 0)
					{
						Debug.WriteLine($"Changing display frequency to {this.DisplayFrequencyAc}");
						this.Aero.Display.SetIntegratedDisplayFrequency(this.DisplayFrequencyAc);
					}
				}
			}
		}
		finally
		{
			this.updating.Value = false;
		}
	}

	public event PropertyChangedEventHandler PropertyChanged;

	protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
	{
		this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
	}

	public async ValueTask DisposeAsync()
	{
		this.finishSession(); // The game's summary so far, and what was learned.
		bool gameWasActive = this.gameWatcher.IsActive;
		FanProfile effective = this.EffectiveFanProfile;
		this.gameWatcher.Reset();
		this.stopQuickChecks();
		this.gameThreads.Dispose();
		this.frameRate.Dispose();

		if (this.swFanController != null)
		{
			await this.swFanController.StopAsync();
			this.swFanController = null;
		}

		if (gameWasActive)
		{
			// Undo game mode so the laptop is left the way the user set it. Fan profile first, because the
			// hardware fan modes change the thermal target too.
			try
			{
				// The software fan is reset to 'Normal' by the app on exit, so only hardware profiles need restoring here.
				if (effective != this.fanProfile && !FanProfiles.IsSoftware(this.fanProfile))
					await this.setHardwareFanProfileAsync(this.fanProfile);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Could not restore fan profile: {ex}");
			}

			try
			{
				if (this.thermalTargetChoice is bool choice && this.Aero.Gpu is P7GpuController gpu)
					await gpu.SetThermalTargetEnabledAsync(choice);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Could not restore thermal target: {ex}");
			}
		}

		// Leave the CPU and GPU unlimited when AeroCtl isn't running, and the power plan as it was.
		this.cpuLimiter.Restore();
		this.cpuEfficiency.Restore();
		if (this.powerPlanManaged && this.ownPowerPlan)
		{
			try
			{
				this.leavePowerPlan();
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Could not put the power plan back: {ex}");
			}
		}

		if (this.offsetApplied != 0)
		{
			int restore = this.offsetApplied > 0 ? this.offsetBaseline : 0;
			if (await Task.Run(() => this.gpuOffset.Set(restore)))
			{
				AeroSettings.Default.GpuOffsetInUse = 0;
				AeroSettings.Default.GpuOffsetSinceUtc = null;
				AeroSettings.Save();
			}
		}
		await Task.Run(() => this.gpuLimiter.Dispose());
		await Task.Run(() => this.memLimiter.Dispose());
		AeroLog.Write("AeroCtl closed, limits removed");

		this.throttleMonitor.Dispose();
	}

	public async ValueTask<bool> ResetKeyboard()
	{
		await this.Aero.Keyboard.Rgb.ResetAsync();
		return true;
	}

	#endregion

	#region Nested Types

	/// <summary>
	/// <see cref="ISoftwareFanProvider"/> implementation for the software fan.
	/// </summary>
	private sealed class FanProviderImpl : ISoftwareFanProvider
	{
		private readonly AeroController controller;

		public FanProviderImpl(AeroController controller)
		{
			this.controller = controller;
		}

		public ValueTask<double> GetTemperatureAsync(CancellationToken cancellationToken)
		{
			return new ValueTask<double>(Math.Max(this.controller.CpuTemperature, this.controller.GpuTemperature));
		}

		public ValueTask<FanInputs> GetInputsAsync(CancellationToken cancellationToken)
		{
			return new ValueTask<FanInputs>(new FanInputs(
				this.controller.CpuTemperature,
				this.controller.GpuTemperature,
				Interlocked.Read(ref this.controller.temperatureTimestamp),
				this.controller.gpuThermalThrottling));
		}

		public async ValueTask SetSpeedOnlyAsync(double speed, CancellationToken cancellationToken)
		{
			if (this.controller.Aero.Fans is P7FanController p7)
				p7.SetFixedSpeedOnly(speed);
			else
				await this.SetSpeedAsync(speed, cancellationToken);
		}

		public async ValueTask SetSpeedAsync(double speed, CancellationToken cancellationToken)
		{
			if (this.controller.Aero.Fans is IFanControllerSync syncController)
			{
				syncController.SetFixed(speed);
			}
			else
			{
				await this.controller.Aero.Fans.SetFixedAsync(speed);
			}
		}
	}

	#endregion
}
