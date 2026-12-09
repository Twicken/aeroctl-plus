using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace AeroCtl.UI.SoftwareFan;

/// <summary>
/// Inputs for the software fan controller.
/// </summary>
/// <param name="CpuTemperature">CPU temperature in °C.</param>
/// <param name="GpuTemperature">GPU temperature in °C.</param>
/// <param name="SampleTimestamp"><see cref="Stopwatch"/> timestamp of when the temperatures were read.</param>
/// <param name="GpuThermalThrottling">Whether the GPU reports that it is slowing down because of heat.</param>
public readonly record struct FanInputs(double CpuTemperature, double GpuTemperature, long SampleTimestamp, bool GpuThermalThrottling)
{
	public double MaxTemperature => Math.Max(this.CpuTemperature, this.GpuTemperature);
}

/// <summary>
/// Temperature input and fan speed output provider.
/// </summary>
public interface ISoftwareFanProvider
{
	/// <summary>
	/// Gets the input temperature for the fan controller.
	/// </summary>
	/// <param name="cancellationToken"></param>
	/// <returns></returns>
	ValueTask<double> GetTemperatureAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Changes only the speed, when the firmware is already in the software fan's mode (fewer firmware calls).
	/// </summary>
	ValueTask SetSpeedOnlyAsync(double speed, CancellationToken cancellationToken) => this.SetSpeedAsync(speed, cancellationToken);

	/// <summary>
	/// Gets the separate CPU/GPU inputs for the fan controller.
	/// </summary>
	async ValueTask<FanInputs> GetInputsAsync(CancellationToken cancellationToken)
	{
		double t = await this.GetTemperatureAsync(cancellationToken);
		return new FanInputs(t, t, Stopwatch.GetTimestamp(), false);
	}

	/// <summary>
	/// Assigns the fan speed.
	/// </summary>
	/// <param name="speed"></param>
	/// <param name="cancellationToken"></param>
	/// <returns></returns>
	ValueTask SetSpeedAsync(double speed, CancellationToken cancellationToken);
}
