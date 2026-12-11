using System;

namespace AeroCtl;

public class FnKeyEventArgs(FnKey key, int value = 0) : EventArgs
{
	public FnKey Key { get; } = key;

	/// <summary>
	/// Extra information for some keys (see <see cref="FnKey"/>).
	/// </summary>
	public int Value { get; } = value;
}