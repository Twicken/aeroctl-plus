using System;
using System.Threading.Tasks;

namespace AeroCtl.UI.GameMode;

/// <summary>
/// What changed after a <see cref="GameModeWatcher.TickAsync"/> call.
/// </summary>
public enum GameModeTransition
{
	None,
	Started,
	Ended,

	/// <summary>
	/// Game mode stays on, for another game (e.g. one game closed and another started, or another listed game was
	/// brought to the front).
	/// </summary>
	Switched,
}

/// <summary>
/// Decides when game mode starts and ends, with some delay so short spikes or alt-tabbing don't flip the fans back and forth.
/// </summary>
public sealed class GameModeWatcher
{
	private DateTime lastCheck = DateTime.MinValue;
	private DateTime lastSeen = DateTime.MinValue;
	private int streak;
	private string candidate;

	public GameDetector Detector { get; } = new();

	/// <summary>
	/// How often to look for games.
	/// </summary>
	public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(3);

	/// <summary>
	/// How many checks in a row a GPU-detected game must be seen before game mode starts (listed games start immediately).
	/// </summary>
	public int StartAfterChecks { get; set; } = 2;

	/// <summary>
	/// How long after the game was last seen game mode ends (immediately if the game has closed).
	/// </summary>
	public TimeSpan EndAfter { get; set; } = TimeSpan.FromSeconds(45);

	/// <summary>
	/// Whether game mode is active.
	/// </summary>
	public bool IsActive { get; private set; }

	/// <summary>
	/// Process name of the game game mode is active for.
	/// </summary>
	public string GameName { get; private set; }

	/// <summary>
	/// Process ID of the game game mode is active for.
	/// </summary>
	public int? GamePid { get; private set; }

	/// <summary>
	/// Which graphics chip the active game was last seen using.
	/// </summary>
	public AeroCtl.UI.Monitoring.GpuKind GameGpu { get; private set; }

	/// <summary>
	/// Human-readable status.
	/// </summary>
	public string Status { get; private set; } = "Off";

	/// <summary>
	/// Call regularly (e.g. every update tick). Runs detection when due.
	/// </summary>
	public async Task<GameModeTransition> TickAsync(bool enabled)
	{
		DateTime now = DateTime.UtcNow;

		if (!enabled)
		{
			this.streak = 0;
			this.candidate = null;
			this.Status = "Off";

			if (this.IsActive)
				return this.end();

			return GameModeTransition.None;
		}

		// The user said this one isn't a game: stop right away.
		if (this.IsActive && this.Detector.IsNeverGame(this.GameName))
			return this.end();

		if (now - this.lastCheck < this.CheckInterval)
			return GameModeTransition.None;

		this.lastCheck = now;

		int? activePid = this.IsActive ? this.GamePid : null;
		GameDetection d = await Task.Run(() => this.Detector.Detect(activePid));

		if (this.IsActive)
		{
			bool activeRunning = this.GamePid is int activeGamePid && GameDetector.IsRunning(activeGamePid);

			// Another game took over: a listed game in front of this one, or any game once this one has closed.
			if (d.IsGame && d.ProcessId != this.GamePid && (d.Reason == GameDetector.ListedReason || !activeRunning))
			{
				this.GameName = d.ProcessName;
				this.GamePid = d.ProcessId;
				this.GameGpu = d.Gpu;
				this.lastSeen = now;
				this.Status = $"Game mode ON for {this.GameName} ({d.Reason}).";
				return GameModeTransition.Switched;
			}

			if (d.IsGame)
			{
				this.lastSeen = now;
				if (d.Gpu != AeroCtl.UI.Monitoring.GpuKind.Other)
					this.GameGpu = d.Gpu;
				this.Status = $"Game mode ON for {this.GameName} ({d.Reason}).";
				return GameModeTransition.None;
			}

			// Game closed: end right away.
			if (!activeRunning)
				return this.end();

			TimeSpan left = this.EndAfter - (now - this.lastSeen);
			if (left <= TimeSpan.Zero)
				return this.end();

			this.Status = $"Game mode ON for {this.GameName} – ending in {Math.Ceiling(left.TotalSeconds):F0} s unless it's used again.";
			return GameModeTransition.None;
		}

		if (!d.IsGame)
		{
			this.streak = 0;
			this.candidate = null;
			this.Status = "Watching for games…";
			return GameModeTransition.None;
		}

		// Count consecutive sightings of the same app.
		if (string.Equals(this.candidate, d.ProcessName, StringComparison.OrdinalIgnoreCase))
			this.streak++;
		else
			this.streak = 1;

		this.candidate = d.ProcessName;

		bool listed = d.Reason == GameDetector.ListedReason;
		if (listed || this.streak >= this.StartAfterChecks)
		{
			this.IsActive = true;
			this.GameName = d.ProcessName;
			this.GamePid = d.ProcessId;
			this.GameGpu = d.Gpu;
			this.lastSeen = now;
			this.streak = 0;
			this.candidate = null;
			this.Status = $"Game mode ON for {this.GameName} ({d.Reason}).";
			return GameModeTransition.Started;
		}

		this.Status = $"{d.ProcessName} looks like a game ({d.Reason}), checking…";
		return GameModeTransition.None;
	}

	/// <summary>
	/// Makes the next <see cref="TickAsync"/> check right away.
	/// </summary>
	public void CheckSoon() => this.lastCheck = DateTime.MinValue;

	/// <summary>
	/// Forces game mode off (e.g. on shutdown).
	/// </summary>
	public GameModeTransition Reset()
	{
		return this.IsActive ? this.end() : GameModeTransition.None;
	}

	private GameModeTransition end()
	{
		this.IsActive = false;
		this.Status = this.GameName != null ? $"{this.GameName} finished – game mode off. Watching for games…" : "Watching for games…";
		this.GameName = null;
		this.GamePid = null;
		this.GameGpu = AeroCtl.UI.Monitoring.GpuKind.Other;
		this.streak = 0;
		this.candidate = null;
		return GameModeTransition.Ended;
	}
}
