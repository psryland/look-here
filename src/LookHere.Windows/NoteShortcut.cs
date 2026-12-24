using System.Runtime.InteropServices;
using LookHere.Windows.Native;

namespace LookHere.Windows;

/// <summary>Keyboard shortcuts expressed as a Windows virtual key and RegisterHotKey modifier flags.</summary>
internal static partial class NoteShortcut
{
	private const uint Alt = 1, Control = 2, Shift = 4, Windows = 8;

	/// <summary>Modifier presses do not complete a shortcut.</summary>
	public static bool IsModifier(int vk)
	{
		// Include both generic and side-specific virtual keys.
		return vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;
	}

	/// <summary>Accept keyboard keys except cancellation, debugger and shell reservations.</summary>
	public static bool IsValid(int vk, uint modifiers)
	{
		// Only Ctrl, Alt and Shift are available to application shortcuts.
		return vk is >= 8 and <= 254 and not (User32.VK_ESCAPE or 0x7B or 0xE5 or 0xE7) && !IsModifier(vk) && (modifiers & ~(Alt | Control | Shift)) == 0;
	}

	/// <summary>Read modifier state at the time of the current keyboard message.</summary>
	public static uint Modifiers()
	{
		// Keep the Windows flag so a reserved chord cannot become a bare key.
		return (User32.GetKeyState(0x11) < 0 ? Control : 0) | (User32.GetKeyState(0x12) < 0 ? Alt : 0) | (User32.GetKeyState(0x10) < 0 ? Shift : 0) | (User32.GetKeyState(0x5B) < 0 || User32.GetKeyState(0x5C) < 0 ? Windows : 0);
	}

	/// <summary>Display a shortcut using the current keyboard layout.</summary>
	public static unsafe string Name(int vk, uint modifiers)
	{
		// Pause shares a scan code with Num Lock. Higher function keys may lack a scan code.
		var prefix = ((modifiers & Control) != 0 ? "Ctrl+" : "") + ((modifiers & Alt) != 0 ? "Alt+" : "") + ((modifiers & Shift) != 0 ? "Shift+" : "");
		if (vk == User32.VK_PAUSE)
			return prefix + "Pause";

		if (vk is >= 0x70 and <= 0x87)
			return prefix + $"F{vk - 0x70 + 1}";

		// MAPVK_VK_TO_VSC_EX returns an E0 prefix for extended keys; GetKeyNameText expects it in bit 24.
		var scan = MapVirtualKeyW((uint)vk, 4);
		var code = (int)((scan & 255) << 16) | ((scan >> 8) == 0xE0 ? 1 << 24 : 0);
		var text = stackalloc char[64];
		var length = scan == 0 ? 0 : GetKeyNameTextW(code, text, 64);
		return prefix + (length > 0 ? new string(text, 0, length) : $"VK 0x{vk:X2}");
	}

	[LibraryImport("user32.dll")]
	private static partial uint MapVirtualKeyW(uint key, uint mapping);

	[LibraryImport("user32.dll")]
	private static unsafe partial int GetKeyNameTextW(int code, char* text, int size);
}
