using System;
using System.IO;

namespace AeroCtl.UI;

/// <summary>
/// A small event log (events.log next to the settings) recording what AeroCtl changed and when, so problems can be
/// traced afterwards. Kept under ~256 KB.
/// </summary>
public static class AeroLog
{
	private const long maxSize = 256 * 1024;
	private static readonly object sync = new();

	public static string Path => System.IO.Path.Combine(AeroSettings.Folder, "events.log");

	public static void Write(string message)
	{
		try
		{
			lock (sync)
			{
				string path = Path;
				FileInfo info = new(path);
				if (info.Exists && info.Length > maxSize)
				{
					string old = path + ".old";
					File.Copy(path, old, true);
					File.Delete(path);
				}

				File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
			}
		}
		catch (Exception)
		{
			// Logging must never break anything.
		}
	}
}
