using System;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Json;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace AeroCtl.UI.SoftwareFan;

/// <summary>
/// Configures the software fan controller.
/// </summary>
public class FanConfig : INotifyPropertyChanged
{
	private ImmutableArray<FanPoint> curve;
	private TimeSpan interval;
	private double rampUpSpeed;
	private double rampDownSpeed;
	private FanSchedulingMode schedulingMode;
	private double lookaheadSeconds;
	private double smoothingSeconds;
	private double cpuGuardTemperature;
	private double gpuGuardTemperature;
	private double guardHoldSeconds;
	private double rampDownDelaySeconds;

	/// <summary>
	/// Gets or sets the fan curve.
	/// </summary>
	public ImmutableArray<FanPoint> Curve
	{
		get => this.curve;
		set
		{
			this.curve = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Time between updates.
	/// </summary>
	public TimeSpan Interval
	{
		get => this.interval;
		set
		{
			this.interval = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Maximum fan ramp up speed per second.
	/// </summary>
	public double RampUpSpeed
	{
		get => this.rampUpSpeed;
		set
		{
			this.rampUpSpeed = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Maximum fan ramp down speed per second.
	/// </summary>
	public double RampDownSpeed
	{
		get => this.rampDownSpeed;
		set
		{
			this.rampDownSpeed = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// The fan controller scheduling mode.
	/// </summary>
	public FanSchedulingMode SchedulingMode
	{
		get => this.schedulingMode;
		set
		{
			this.schedulingMode = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// How many seconds ahead to predict the temperature from how fast it is rising.
	/// The fans speed up for the predicted temperature, so they're already spinning before it gets hot. 0 = off.
	/// </summary>
	public double LookaheadSeconds
	{
		get => this.lookaheadSeconds;
		set
		{
			this.lookaheadSeconds = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Smooths out short temperature spikes (seconds). Rising temperatures still count immediately.
	/// </summary>
	public double SmoothingSeconds
	{
		get => this.smoothingSeconds;
		set
		{
			this.smoothingSeconds = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Jump straight to full fan speed when the CPU reaches this temperature (°C). 0 = off.
	/// </summary>
	public double CpuGuardTemperature
	{
		get => this.cpuGuardTemperature;
		set
		{
			this.cpuGuardTemperature = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// Jump straight to full fan speed when the GPU reaches this temperature (°C), or reports thermal throttling. 0 = off.
	/// </summary>
	public double GpuGuardTemperature
	{
		get => this.gpuGuardTemperature;
		set
		{
			this.gpuGuardTemperature = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// How long to keep full speed after the guard temperature was last reached (seconds).
	/// </summary>
	public double GuardHoldSeconds
	{
		get => this.guardHoldSeconds;
		set
		{
			this.guardHoldSeconds = value;
			this.OnPropertyChanged();
		}
	}

	/// <summary>
	/// How long the fans wait before slowing down (seconds). Stops the fans from pumping up and down.
	/// </summary>
	public double RampDownDelaySeconds
	{
		get => this.rampDownDelaySeconds;
		set
		{
			this.rampDownDelaySeconds = value;
			this.OnPropertyChanged();
		}
	}

	private double fanStopHysteresis;

	/// <summary>
	/// For curves that stop the fans (0% at low temperatures): once running, the fans keep going until the
	/// temperature is this many °C below where they started, so they don't keep switching on and off. 0 = off.
	/// </summary>
	public double FanStopHysteresis
	{
		get => this.fanStopHysteresis;
		set
		{
			this.fanStopHysteresis = value;
			this.OnPropertyChanged();
		}
	}

	[JsonIgnore]
	public bool IsValid
	{
		get
		{
			if (this.Curve.IsDefaultOrEmpty)
				return false;

			if (this.Curve.Any(p => p.FanSpeed is < 0.0 or > 1.0))
				return false;

			if (this.RampDownSpeed <= 0.0)
				return false;

			if (this.RampUpSpeed <= 0.0)
				return false;

			if (!Enum.IsDefined(typeof(FanSchedulingMode), this.SchedulingMode))
				return false;

			if (this.LookaheadSeconds < 0.0 || this.SmoothingSeconds < 0.0 || this.GuardHoldSeconds < 0.0 || this.RampDownDelaySeconds < 0.0)
				return false;

			if (this.CpuGuardTemperature < 0.0 || this.GpuGuardTemperature < 0.0)
				return false;

			return true;
		}
	}

	public FanConfig()
	{
		this.Curve = [new FanPoint(0.0, 0.0), new FanPoint(100.0, 1.0)];
		this.Interval = TimeSpan.FromSeconds(1.0 / 3.0);
		this.RampUpSpeed = 0.10;
		this.RampDownSpeed = 0.03;
		this.SchedulingMode = FanSchedulingMode.AboveNormalThread;
		this.LookaheadSeconds = 6.0;
		this.SmoothingSeconds = 2.0;
		this.CpuGuardTemperature = 93.0;
		this.GpuGuardTemperature = 82.0;
		this.GuardHoldSeconds = 20.0;
		this.RampDownDelaySeconds = 8.0;
	}

	public FanConfig(FanConfig other)
	{
		this.CopyFrom(other);
	}

	/// <summary>
	/// Whether the other config has exactly the same curve and settings (as they're stored).
	/// </summary>
	public bool SameAs(FanConfig other) =>
		other != null && System.Text.Json.JsonSerializer.Serialize(this) == System.Text.Json.JsonSerializer.Serialize(other);

	/// <summary>
	/// Copies all settings from another config.
	/// </summary>
	public void CopyFrom(FanConfig other)
	{
		this.Curve = other.Curve;
		this.Interval = other.interval;
		this.RampUpSpeed = other.RampUpSpeed;
		this.RampDownSpeed = other.RampDownSpeed;
		this.SchedulingMode = other.SchedulingMode;
		this.LookaheadSeconds = other.LookaheadSeconds;
		this.SmoothingSeconds = other.SmoothingSeconds;
		this.CpuGuardTemperature = other.CpuGuardTemperature;
		this.GpuGuardTemperature = other.GpuGuardTemperature;
		this.GuardHoldSeconds = other.GuardHoldSeconds;
		this.RampDownDelaySeconds = other.RampDownDelaySeconds;
		this.FanStopHysteresis = other.FanStopHysteresis;
	}

	/// <summary>
	/// Fan curve and settings tuned to stop the i7-10870H / RTX 3070 Aero from reaching its throttle temperatures:
	/// the fans ramp up early and fast, go to full speed before the chips get too hot, and slow down gently.
	/// </summary>
	public static FanConfig CreateAntiThrottlePreset()
	{
		return new FanConfig
		{
			Curve =
			[
				new FanPoint(0.0, 0.20),
				new FanPoint(50.0, 0.25),
				new FanPoint(60.0, 0.35),
				new FanPoint(68.0, 0.50),
				new FanPoint(75.0, 0.70),
				new FanPoint(82.0, 0.90),
				new FanPoint(88.0, 1.00),
				new FanPoint(100.0, 1.00),
			],
			Interval = TimeSpan.FromSeconds(1.0 / 3.0),
			RampUpSpeed = 0.15,
			RampDownSpeed = 0.03,
			SchedulingMode = FanSchedulingMode.AboveNormalThread,
			LookaheadSeconds = 8.0,
			SmoothingSeconds = 2.0,
			CpuGuardTemperature = 92.0,
			GpuGuardTemperature = 80.0,
			GuardHoldSeconds = 20.0,
			RampDownDelaySeconds = 10.0,
		};
	}

	/// <summary>
	/// Quiet curve for when not gaming: the fans stay off until the hottest chip passes about 55 °C, then start
	/// slowly and only speed up gently. Short spikes (opening an app) are ignored, and once on they keep running
	/// until things have cooled down by 8 °C. The full-speed guards still protect the CPU and GPU.
	/// </summary>
	public static FanConfig CreateQuietPreset()
	{
		return new FanConfig
		{
			Curve =
			[
				new FanPoint(0.0, 0.0),
				new FanPoint(55.0, 0.0),
				new FanPoint(57.0, 0.20),
				new FanPoint(65.0, 0.25),
				new FanPoint(72.0, 0.35),
				new FanPoint(80.0, 0.55),
				new FanPoint(88.0, 0.85),
				new FanPoint(95.0, 1.00),
				new FanPoint(100.0, 1.00),
			],
			Interval = TimeSpan.FromSeconds(1.0),
			RampUpSpeed = 0.05,
			RampDownSpeed = 0.02,
			SchedulingMode = FanSchedulingMode.NormalThread,
			LookaheadSeconds = 0.0,
			SmoothingSeconds = 10.0,
			CpuGuardTemperature = 95.0,
			GpuGuardTemperature = 85.0,
			GuardHoldSeconds = 20.0,
			RampDownDelaySeconds = 30.0,
			FanStopHysteresis = 8.0,
		};
	}

	public JsonObject ToJson()
	{
		JsonArray curve = [];
		foreach (FanPoint p in this.Curve)
		{
			curve.Add(new JsonObject()
			{
				["temperature"] = p.Temperature,
				["speed"] = p.FanSpeed
			});
		}

		return new JsonObject
		{
			["curve"] = curve,
			["rampUpSpeed"] = this.RampUpSpeed,
			["rampDownSpeed"] = this.RampDownSpeed,
			["interval"] = this.Interval.ToString("G", CultureInfo.InvariantCulture),
			["schedMode"] = this.SchedulingMode.ToString(),
			["lookahead"] = this.LookaheadSeconds,
			["smoothing"] = this.SmoothingSeconds,
			["cpuGuard"] = this.CpuGuardTemperature,
			["gpuGuard"] = this.GpuGuardTemperature,
			["guardHold"] = this.GuardHoldSeconds,
			["rampDownDelay"] = this.RampDownDelaySeconds,
			["fanStopHysteresis"] = this.FanStopHysteresis,
		};
	}

	public static FanConfig FromJson(JsonObject obj)
	{
		ImmutableArray<FanPoint>.Builder curve = ImmutableArray.CreateBuilder<FanPoint>();

		foreach (JsonObject p in ((JsonArray)obj["curve"]).OfType<JsonObject>())
		{
			curve.Add(new FanPoint((double)p["temperature"], (double)p["speed"]));
		}

		FanConfig defaults = new();

		double optional(string key, double fallback) => obj.ContainsKey(key) ? (double)obj[key] : fallback;

		return new FanConfig
		{
			Curve = curve.ToImmutable(),
			RampUpSpeed = obj["rampUpSpeed"],
			RampDownSpeed = obj["rampDownSpeed"],
			Interval = TimeSpan.Parse(obj["interval"], CultureInfo.InvariantCulture),
			SchedulingMode = (FanSchedulingMode)Enum.Parse(typeof(FanSchedulingMode), obj["schedMode"], true),
			LookaheadSeconds = optional("lookahead", defaults.LookaheadSeconds),
			SmoothingSeconds = optional("smoothing", defaults.SmoothingSeconds),
			CpuGuardTemperature = optional("cpuGuard", defaults.CpuGuardTemperature),
			GpuGuardTemperature = optional("gpuGuard", defaults.GpuGuardTemperature),
			GuardHoldSeconds = optional("guardHold", defaults.GuardHoldSeconds),
			RampDownDelaySeconds = optional("rampDownDelay", defaults.RampDownDelaySeconds),
			FanStopHysteresis = optional("fanStopHysteresis", defaults.FanStopHysteresis),
		};
	}

	public event PropertyChangedEventHandler PropertyChanged;

	protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = null)
	{
		this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
	}
}
