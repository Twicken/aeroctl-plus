using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace AeroCtl.UI.SoftwareFan;

public class SoftwareFanController
{
	private readonly FanConfig config;
	private readonly ISoftwareFanProvider provider;
	private readonly ImmutableArray<FanPoint> curve;

	private readonly CancellationTokenSource cts;
	private readonly Task task;
	private readonly Thread thread;

	private readonly Stopwatch watch;
	private readonly Stopwatch clock;
	private double currentSpeed;

	// Smart fan state.
	private double smoothedTemperature = double.NaN;
	private double slope; // °C per second, smoothed.
	private long lastSampleTimestamp;
	private double guardUntil = double.NegativeInfinity;
	private double lastDemandTime = double.NegativeInfinity;
	private int consecutiveErrors;
	private int cpuHotSamples;

	// Re-sending the speed: the firmware can take fan control back by itself (e.g. when the thermal target or a fan
	// mode changes), and the fan would then stay wherever the firmware puts it.
	// Firmware calls can cause tiny stutters in games, so the speed is only sent when it changed noticeably, the
	// full fan-mode setup only every so often (the firmware sometimes takes the fans back), and a reminder now and
	// then.
	private static readonly TimeSpan keepAlive = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan fullResend = TimeSpan.FromSeconds(15);
	private const double minChange = 0.02;
	private double lastSent = double.NegativeInfinity;
	private double lastFullSent = double.NegativeInfinity;
	private double lastSentSpeed = double.NaN;
	private volatile bool reassert;
	private bool wasGuard;

	/// <summary>
	/// Called with a short message when something worth logging happens (e.g. full speed because of heat).
	/// </summary>
	public Action<string> Log { get; set; }

	/// <summary>
	/// Sends the current speed again on the next update (e.g. after other firmware settings changed).
	/// </summary>
	public void Reassert() => this.reassert = true;

	/// <summary>
	/// What the controller is currently doing, for display.
	/// </summary>
	public string Status { get; private set; } = "Starting…";

	/// <summary>
	/// Current fan speed (0 to 1), or NaN before the first update.
	/// </summary>
	public double CurrentSpeed => this.currentSpeed;

	public SoftwareFanController(FanConfig config, ISoftwareFanProvider provider)
	{
		if (config == null)
			throw new ArgumentNullException(nameof(config));

		if (!config.IsValid)
			throw new ArgumentException(@"Invalid fan config.", nameof(config));

		this.config = new FanConfig(config);
		this.curve = config.Curve;
		this.provider = provider ?? throw new ArgumentNullException(nameof(provider));

		this.watch = new Stopwatch();
		this.clock = Stopwatch.StartNew();
		this.currentSpeed = double.NaN;

		this.cts = new CancellationTokenSource();

		switch (config.SchedulingMode)
		{
			case FanSchedulingMode.AsyncTask:
				this.task = this.runAsync(this.cts.Token);
				break;

			case FanSchedulingMode.NormalThread:
				this.thread = new Thread(() => this.runThread(this.cts.Token))
				{
					Priority = ThreadPriority.Normal
				};
				break;

			case FanSchedulingMode.AboveNormalThread:
				this.thread = new Thread(() => this.runThread(this.cts.Token))
				{
					Priority = ThreadPriority.AboveNormal
				};
				break;

			case FanSchedulingMode.HighestThread:
				this.thread = new Thread(() => this.runThread(this.cts.Token))
				{
					Priority = ThreadPriority.Highest
				};
				break;
		}

		this.thread?.Start();
	}

	public async Task StopAsync()
	{
		this.cts.Cancel();

		try
		{
			if (this.task != null)
				await this.task;
		}
		catch (OperationCanceledException)
		{

		}

		this.thread?.Join();
	}

	/// <summary>
	/// Interpolates the fan curve at the given temperature.
	/// </summary>
	private double evaluateCurve(double temperature)
	{
		if (this.curve.Length == 0)
			return 1.0;

		if (temperature <= this.curve[0].Temperature)
			return this.curve[0].FanSpeed;

		for (int i = 0; i < this.curve.Length - 1; ++i)
		{
			FanPoint a = this.curve[i];
			FanPoint b = this.curve[i + 1];

			if (temperature <= b.Temperature)
			{
				double span = b.Temperature - a.Temperature;
				double t = span > 0.0 ? Math.Clamp((temperature - a.Temperature) / span, 0.0, 1.0) : 1.0;
				return a.FanSpeed * (1.0 - t) + b.FanSpeed * t;
			}
		}

		return this.curve[^1].FanSpeed;
	}

	private async ValueTask update(CancellationToken cancellationToken)
	{
		const double epsilon = 0.002;
		const double maxSlope = 5.0; // °C/s, ignore anything faster as sensor noise.
		const double maxLookaheadRise = 15.0; // °C, never predict more than this much above the current temperature.

		cancellationToken.ThrowIfCancellationRequested();

		double secondsPassed = this.watch.Elapsed.TotalSeconds;
		this.watch.Restart();
		double now = this.clock.Elapsed.TotalSeconds;

		FanInputs inputs = await this.provider.GetInputsAsync(cancellationToken);
		double raw = inputs.MaxTemperature;

		// Smooth the temperature and track how fast it's rising. Only when there's a new reading, because the
		// temperatures are read less often than this loop runs.
		if (inputs.SampleTimestamp != this.lastSampleTimestamp)
		{
			double dt = this.lastSampleTimestamp != 0
				? (inputs.SampleTimestamp - this.lastSampleTimestamp) / (double)Stopwatch.Frequency
				: 0.0;
			this.lastSampleTimestamp = inputs.SampleTimestamp;

			// The CPU temperature spikes for a moment whenever something starts up; only count it as "hot" when it
			// stays there for two readings in a row.
			if (this.config.CpuGuardTemperature > 0.0 && inputs.CpuTemperature >= this.config.CpuGuardTemperature)
				this.cpuHotSamples++;
			else
				this.cpuHotSamples = 0;

			if (double.IsNaN(this.smoothedTemperature) || dt <= 0.0 || dt > 30.0)
			{
				this.smoothedTemperature = raw;
				this.slope = 0.0;
			}
			else
			{
				double tau = this.config.SmoothingSeconds;
				double alpha = tau > 0.0 ? 1.0 - Math.Exp(-dt / tau) : 1.0;
				double previous = this.smoothedTemperature;
				this.smoothedTemperature += alpha * (raw - this.smoothedTemperature);

				double instantSlope = Math.Clamp((this.smoothedTemperature - previous) / dt, -maxSlope, maxSlope);
				double slopeTau = Math.Max(tau, 2.0);
				double slopeAlpha = 1.0 - Math.Exp(-dt / slopeTau);
				this.slope += slopeAlpha * (instantSlope - this.slope);
			}
		}

		if (double.IsNaN(this.smoothedTemperature))
			return;

		// Look ahead: if the temperature is rising, act on where it's heading.
		double rise = Math.Min(maxLookaheadRise, this.config.LookaheadSeconds * Math.Max(0.0, this.slope));
		double predicted = this.smoothedTemperature + rise;
		double newTarget = this.evaluateCurve(predicted);

		// Fan stop: once running, keep the fans at their lowest running speed until the temperature has dropped a few
		// degrees below where they started, so they don't keep switching on and off.
		if (this.config.FanStopHysteresis > 0.0 && newTarget < epsilon && this.currentSpeed > epsilon &&
		    this.fanStartPoint() is { } start && this.smoothedTemperature > start.Temperature - this.config.FanStopHysteresis)
		{
			newTarget = start.FanSpeed;
		}

		// Guard: about to throttle -> full speed straight away, and stay there for a while.
		bool cpuHot = this.cpuHotSamples >= 2;
		bool gpuHot = this.config.GpuGuardTemperature > 0.0 &&
		              (inputs.GpuTemperature >= this.config.GpuGuardTemperature || inputs.GpuThermalThrottling);

		// Once at full speed, stay there while the GPU is still within 4 °C of the guard temperature. Without this the
		// fans pulse when something holds the GPU right at that temperature (e.g. auto balance with an 80 °C target).
		bool gpuStillWarm = this.wasGuard && this.config.GpuGuardTemperature > 0.0 &&
		                    inputs.GpuTemperature >= this.config.GpuGuardTemperature - 4.0;

		if (cpuHot || gpuHot || gpuStillWarm)
			this.guardUntil = now + this.config.GuardHoldSeconds;

		bool guard = now < this.guardUntil;
		if (guard != this.wasGuard)
		{
			this.wasGuard = guard;
			this.Log?.Invoke(guard
				? $"Software fan: full speed (CPU {inputs.CpuTemperature:F0} °C, GPU {inputs.GpuTemperature:F0} °C)"
				: "Software fan: back to the curve");
		}

		if (guard)
		{
			newTarget = 1.0;
			this.Status = cpuHot ? "CPU near its limit – full speed" :
				gpuHot ? "GPU near its limit – full speed" :
				$"Holding full speed for {Math.Ceiling(this.guardUntil - now):F0} s";
		}
		else if (rise >= 1.0)
		{
			this.Status = $"{this.smoothedTemperature:F0} °C, rising – fans set for {predicted:F0} °C";
		}
		else
		{
			this.Status = $"{this.smoothedTemperature:F0} °C";
		}

		bool resend = this.reassert || now - this.lastSent >= keepAlive.TotalSeconds;

		if (double.IsNaN(this.currentSpeed))
		{
			this.currentSpeed = newTarget;
			this.lastDemandTime = now;
		}
		else
		{
			double diff = newTarget - this.currentSpeed;

			// Remember the last time the fans were asked to stay at (or go above) the current speed.
			if (diff > -epsilon)
				this.lastDemandTime = now;

			if (guard && diff > epsilon)
			{
				// Jump straight up.
			}
			else if (diff > epsilon)
			{
				diff = Math.Min(diff, this.config.RampUpSpeed * secondsPassed);
			}
			else if (diff < -epsilon)
			{
				// Wait a bit before slowing down so the fans don't pump up and down.
				if (now - this.lastDemandTime < this.config.RampDownDelaySeconds)
				{
					if (resend)
						await this.send(now, cancellationToken);
					return;
				}

				diff = -Math.Min(-diff, this.config.RampDownSpeed * secondsPassed);
			}
			else
			{
				// No change needed, but keep reminding the firmware every few seconds.
				if (resend)
					await this.send(now, cancellationToken);
				return;
			}

			this.currentSpeed = Math.Clamp(this.currentSpeed + diff, 0.0, 1.0);
		}

		// Only bother the firmware when the speed changed noticeably, it reached its target or an end, or it's time
		// for a reminder.
		bool reached = Math.Abs(newTarget - this.currentSpeed) <= epsilon || this.currentSpeed <= 0.0 || this.currentSpeed >= 1.0;
		bool changed = double.IsNaN(this.lastSentSpeed) ||
		               Math.Abs(this.currentSpeed - this.lastSentSpeed) >= minChange ||
		               (reached && Math.Abs(this.currentSpeed - this.lastSentSpeed) > epsilon);
		if (changed || resend)
			await this.send(now, cancellationToken);
	}

	private async ValueTask send(double now, CancellationToken cancellationToken)
	{
		bool full = this.reassert || now - this.lastFullSent >= fullResend.TotalSeconds;
		this.reassert = false;
		this.lastSent = now;
		this.lastSentSpeed = this.currentSpeed;
		if (full)
		{
			this.lastFullSent = now;
			await this.provider.SetSpeedAsync(this.currentSpeed, cancellationToken);
		}
		else
		{
			await this.provider.SetSpeedOnlyAsync(this.currentSpeed, cancellationToken);
		}
	}

	/// <summary>
	/// The point where the curve first leaves 0% (the fans start), or null if it never stops the fans.
	/// </summary>
	private FanPoint? fanStartPoint()
	{
		for (int i = 0; i < this.curve.Length; i++)
		{
			if (this.curve[i].FanSpeed > 0.0)
				return i > 0 ? this.curve[i] : null;
		}

		return null;
	}

	private async ValueTask safeUpdate(CancellationToken cancellationToken)
	{
		try
		{
			await this.update(cancellationToken);
			this.consecutiveErrors = 0;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			// Don't let one failed WMI call kill the fan loop (the fans would be stuck at their last speed).
			this.consecutiveErrors++;
			this.Status = $"Error: {ex.Message}";
			Debug.WriteLine($"Software fan update failed: {ex}");

			if (this.consecutiveErrors == 5)
			{
				// Something is persistently wrong: try to leave the fans at full speed rather than wherever they were.
				try
				{
					await this.provider.SetSpeedAsync(1.0, cancellationToken);
					this.currentSpeed = 1.0;
				}
				catch (Exception)
				{
					// Nothing more we can do.
				}
			}
		}
	}

	private async Task runAsync(CancellationToken cancellationToken)
	{
		for (; ; )
		{
			await Task.Delay(this.config.Interval, cancellationToken);
			await this.safeUpdate(cancellationToken);
		}
	}

	private void runThread(CancellationToken cancellationToken)
	{
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				Thread.Sleep(this.config.Interval);

				ValueTask t = this.safeUpdate(cancellationToken);
				if (!t.IsCompletedSuccessfully)
					t.AsTask().Wait(cancellationToken);
			}
		}
		catch (OperationCanceledException)
		{

		}
	}
}
