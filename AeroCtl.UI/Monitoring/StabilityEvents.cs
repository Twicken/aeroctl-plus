using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace AeroCtl.UI.Monitoring;

/// <summary>
/// A sign that the GPU undervolt may be too much.
/// </summary>
/// <param name="Description">What happened, e.g. "The display driver stopped responding and restarted".</param>
/// <param name="Serious">Driver or system crash (as opposed to only the game crashing).</param>
public sealed record StabilityProblem(string Description, bool Serious);

/// <summary>
/// Looks in the Windows event logs for crashes that an unstable GPU undervolt typically causes.
/// </summary>
public static class StabilityEvents
{
	/// <summary>
	/// Returns the first problem logged since <paramref name="sinceUtc"/>, or null if none (or if the logs can't be
	/// read). Blocking.
	/// </summary>
	/// <param name="sinceUtc">Only look at events from this time on.</param>
	/// <param name="gameExe">Exe name of the game (e.g. "Game.exe") to also count its crashes, or null.</param>
	public static StabilityProblem Find(DateTime sinceUtc, string gameExe)
	{
		try
		{
			string t = sinceUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

			string system = $"*[System[TimeCreated[@SystemTime>='{t}'] and (" +
			                "(Provider[@Name='Display'] and EventID=4101) or " +
			                "(Provider[@Name='nvlddmkm'] and (Level=1 or Level=2)) or " +
			                "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
			                "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001))]]";

			foreach (EventRecord e in read("System", system))
			{
				using (e)
				{
					return e.ProviderName switch
					{
						"Display" => new StabilityProblem("The display driver stopped responding and restarted", true),
						"nvlddmkm" => new StabilityProblem($"NVIDIA driver error (event {e.Id})", true),
						"Microsoft-Windows-Kernel-Power" => new StabilityProblem("Windows shut down unexpectedly", true),
						_ => new StabilityProblem("Windows crashed (blue screen)", true),
					};
				}
			}

			if (!string.IsNullOrEmpty(gameExe))
			{
				string app = $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[@SystemTime>='{t}']]]";
				foreach (EventRecord e in read("Application", app))
				{
					using (e)
					{
						string name = e.Properties.Count > 0 ? e.Properties[0].Value as string : null;
						if (string.Equals(name, gameExe, StringComparison.OrdinalIgnoreCase))
							return new StabilityProblem($"{gameExe} crashed", false);
					}
				}
			}
		}
		catch (Exception)
		{
			// Event log not readable: nothing to report.
		}

		return null;
	}

	private static IEnumerable<EventRecord> read(string log, string query)
	{
		EventLogQuery q = new(log, PathType.LogName, query);
		using EventLogReader reader = new(q);
		for (EventRecord e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
			yield return e;
	}
}
