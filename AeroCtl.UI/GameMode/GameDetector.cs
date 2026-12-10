using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using AeroCtl.UI.Monitoring;

namespace AeroCtl.UI.GameMode;

/// <summary>
/// Result of one game detection pass.
/// </summary>
public readonly record struct GameDetection(bool IsGame, int ProcessId, string ProcessName, string Reason, GpuKind Gpu = GpuKind.Other);

/// <summary>
/// Detects whether a game is running, either because a listed exe is running or because the app in the
/// foreground is putting a heavy load on the GPU's 3D engine.
/// GPU usage comes from Windows' own GPU performance counters (the same ones Task Manager uses), which
/// doesn't wake up a sleeping NVIDIA GPU.
/// </summary>
public sealed class GameDetector
{
	/// <summary>
	/// Apps that can use the GPU heavily but aren't games.
	/// </summary>
	public static readonly IReadOnlyList<string> DefaultIgnored =
	[
		"explorer", "dwm", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "ApplicationFrameHost", "TextInputHost",
		"chrome", "msedge", "msedgewebview2", "firefox", "opera", "brave", "vivaldi", "iexplore",
		"Claude", "Discord", "Spotify", "Teams", "ms-teams", "Slack", "Zoom", "Code", "devenv", "rider64",
		"vlc", "mpc-hc64", "mpc-be64", "PotPlayerMini64", "Netflix", "obs64", "steamwebhelper", "steam",
		"EpicGamesLauncher", "EpicWebHelper", "Battle.net", "GalaxyClient", "EADesktop", "Overwolf", "CurseForge",
		"Photoshop", "Premiere Pro", "AfterFX", "Resolve", "blender", "Unity", "Unity Hub",
		"AeroCtl", "AeroCtl.UI", "MSIAfterburner", "RTSS", "HWiNFO64", "ThrottleStop",
	];

	private readonly HashSet<string> ignored = new(DefaultIgnored, StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Exe names that always count as games (with or without ".exe").
	/// </summary>
	public IReadOnlyCollection<string> GameExes { get; set; } = [];

	/// <summary>
	/// Exe names that never count as games (the user said "not a game").
	/// </summary>
	public IReadOnlyCollection<string> NeverExes { get; set; } = [];

	/// <summary>
	/// Whether an exe name is on the "not games" list.
	/// </summary>
	public bool IsNeverGame(string processName) =>
		processName != null && this.NeverExes.Any(n => string.Equals(normalizeExeName(n), processName, StringComparison.OrdinalIgnoreCase));

	private bool isIgnored(string processName) => this.ignored.Contains(processName) || this.IsNeverGame(processName);

	/// <summary>
	/// Whether to detect games automatically from GPU use.
	/// </summary>
	public bool DetectByGpu { get; set; } = true;

	/// <summary>
	/// 3D engine use (%) of the foreground app above which it counts as a game.
	/// </summary>
	public double GpuThreshold { get; set; } = 30.0;

	/// <summary>
	/// Runs one detection pass. Blocking (process list and WMI query), call from a background thread.
	/// </summary>
	/// <param name="activeGamePid">PID of the game that game mode is currently active for, if any.</param>
	/// <summary>
	/// <see cref="GameDetection.Reason"/> for a game on the games list.
	/// </summary>
	public const string ListedReason = "on your games list";

	public GameDetection Detect(int? activeGamePid)
	{
		// 1. Listed games. With more than one running, the one in front wins, then the one game mode is already on
		// for (so switching between games switches game mode, and with it the profile, to the game being played).
		List<(int Id, string Name)> listed = new();
		foreach (string exe in this.GameExes)
		{
			string name = normalizeExeName(exe);
			if (name.Length == 0)
				continue;

			Process[] procs = Process.GetProcessesByName(name);
			try
			{
				foreach (Process p in procs)
					listed.Add((p.Id, p.ProcessName));
			}
			finally
			{
				foreach (Process p in procs)
					p.Dispose();
			}
		}

		if (listed.Count > 0)
		{
			int front = getForegroundProcessId();
			(int Id, string Name) pick = listed.FirstOrDefault(g => g.Id == front);
			if (pick.Name == null)
				pick = listed.FirstOrDefault(g => g.Id == activeGamePid);
			if (pick.Name == null)
				pick = listed[0];

			GpuKind gpu = this.DetectByGpu && readUsage().Processes.TryGetValue(pick.Id, out ProcessGpuUse use) && use.Total > 0.0
				? use.Main
				: GpuKind.Other;
			return new GameDetection(true, pick.Id, pick.Name, ListedReason, gpu);
		}

		if (!this.DetectByGpu)
			return default;

		GpuUsageSnapshot usage = null;

		// 2. A game we already detected keeps game mode on while it's still using the GPU, even in the background
		// (e.g. alt-tabbed to a browser).
		if (activeGamePid is int pid && isRunning(pid, out string activeName) && !this.IsNeverGame(activeName))
		{
			usage = readUsage();
			if (usage.Processes.TryGetValue(pid, out ProcessGpuUse u) && u.Total >= this.GpuThreshold * 0.5)
				return new GameDetection(true, pid, activeName, $"{describe(u)}", u.Main);
		}

		// 3. Foreground app with heavy GPU use.
		int fgPid = getForegroundProcessId();
		if (fgPid <= 0 || fgPid == Environment.ProcessId)
			return default;

		if (!isRunning(fgPid, out string fgName) || this.isIgnored(fgName))
			return default;

		usage ??= readUsage();
		usage.Processes.TryGetValue(fgPid, out ProcessGpuUse fgUsage);
		if (fgUsage.Total >= this.GpuThreshold)
			return new GameDetection(true, fgPid, fgName, describe(fgUsage), fgUsage.Main);

		// 4. Fullscreen app while the NVIDIA GPU is busy: covers games whose GPU work Windows doesn't put under
		// the app itself.
		if (usage.Nvidia is >= 40.0 && isForegroundFullscreen())
			return new GameDetection(true, fgPid, fgName, $"fullscreen, NVIDIA GPU {usage.Nvidia:F0}% busy", GpuKind.Nvidia);

		return default;
	}

	/// <summary>
	/// A running app the user can add to the games list.
	/// </summary>
	public sealed record RunningApp(string Name, string Title, double GpuUse)
	{
		public string Label => this.GpuUse >= 1.0 ? $"{this.Name} – {this.Title} (GPU {this.GpuUse:F0}%)" : $"{this.Name} – {this.Title}";
	}

	/// <summary>
	/// Apps with a window that could be games, busiest GPU users first. Blocking, call from a background thread.
	/// </summary>
	public IReadOnlyList<RunningApp> GetRunningApps()
	{
		GpuUsageSnapshot usage = readUsage();
		List<RunningApp> apps = new();
		HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

		foreach (Process p in Process.GetProcesses())
		{
			using (p)
			{
				try
				{
					if (p.Id == Environment.ProcessId || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle))
						continue;

					if (this.ignored.Contains(p.ProcessName) || !seen.Add(p.ProcessName))
						continue;

					usage.Processes.TryGetValue(p.Id, out ProcessGpuUse use);
					apps.Add(new RunningApp(p.ProcessName, p.MainWindowTitle.Trim(), use.Total));
				}
				catch (Exception)
				{
					// Process went away or can't be inspected.
				}
			}
		}

		return apps.OrderByDescending(a => a.GpuUse).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
	}

	#region Fullscreen check

	[StructLayout(LayoutKind.Sequential)]
	private struct Rect
	{
		public int Left, Top, Right, Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MonitorInfo
	{
		public int Size;
		public Rect Monitor;
		public Rect Work;
		public uint Flags;
	}

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

	[DllImport("user32.dll")]
	private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

	private static bool isForegroundFullscreen()
	{
		IntPtr hwnd = GetForegroundWindow();
		if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out Rect w))
			return false;

		MonitorInfo mi = new() { Size = Marshal.SizeOf<MonitorInfo>() };
		IntPtr monitor = MonitorFromWindow(hwnd, 2 /* nearest */);
		if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref mi))
			return false;

		return w.Left <= mi.Monitor.Left && w.Top <= mi.Monitor.Top && w.Right >= mi.Monitor.Right && w.Bottom >= mi.Monitor.Bottom;
	}

	#endregion

	private static GpuUsageSnapshot readUsage() => GpuUsageReader.Shared.Read(TimeSpan.FromSeconds(0.9));

	private static string describe(ProcessGpuUse u) => u.Main switch
	{
		GpuKind.Nvidia => $"NVIDIA GPU use {u.Nvidia:F0}%",
		GpuKind.Intel => $"Intel graphics use {u.Intel:F0}%",
		_ => $"GPU use {u.Total:F0}%",
	};

	/// <summary>
	/// Full path of a process's exe, or null.
	/// </summary>
	public static string GetProcessPath(int pid)
	{
		try
		{
			using Process p = Process.GetProcessById(pid);
			return p.MainModule?.FileName;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>
	/// Returns whether a process with the given ID is still running.
	/// </summary>
	public static bool IsRunning(int pid) => isRunning(pid, out _);

	private static bool isRunning(int pid, out string name)
	{
		try
		{
			using Process p = Process.GetProcessById(pid);
			name = p.ProcessName;
			return !p.HasExited;
		}
		catch (Exception)
		{
			name = null;
			return false;
		}
	}

	private static string normalizeExeName(string exe)
	{
		exe = exe?.Trim() ?? "";
		if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
			exe = exe[..^4];
		return Path.GetFileName(exe);
	}

	/// <summary>
	/// Parses a comma/semicolon/newline separated list of exe names.
	/// </summary>
	public static IReadOnlyCollection<string> ParseExeList(string list)
	{
		if (string.IsNullOrWhiteSpace(list))
			return [];

		return list
			.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(normalizeExeName)
			.Where(s => s.Length > 0)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

	private static int getForegroundProcessId()
	{
		IntPtr hwnd = GetForegroundWindow();
		if (hwnd == IntPtr.Zero)
			return 0;

		GetWindowThreadProcessId(hwnd, out uint pid);
		return (int)pid;
	}
}
