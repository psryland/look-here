using System.Text.Json;
using System.Text.Json.Serialization;
using LookHere.Core;

namespace LookHere.Windows;

/// <summary>User settings, stored as JSON in %APPDATA%\LookHere. Values are validated on load; invalid values fall back to defaults.</summary>
internal sealed class Settings
{
	/// <summary>Display name shown on this user's pointer.</summary>
	public string Name { get; set; } = string.Empty;

	/// <summary>Preferred palette slot, or -1 for "any free colour".</summary>
	public int ColourPref { get; set; } = -1;

	/// <summary>Virtual key held to point at someone else's screen.</summary>
	public int HoldKey { get; set; } = Native.User32.VK_RCONTROL;

	/// <summary>Device name of the monitor shared as the pointing target, or null for the primary monitor.</summary>
	public string? TargetMonitor { get; set; }

	/// <summary>Size of this user's pointer on other screens, as a percentage.</summary>
	public int PointerSize { get; set; } = PointerFrame.DefaultSize;

	/// <summary>Whether remote pointers appear in screen captures (and therefore in this user's screen share).</summary>
	public bool ShowInCapture { get; set; } = true;

	// Keep capture shortcuts distinct from keys used to transmit remote pointers.
	public int NoteKey { get; set; } = Native.User32.VK_PAUSE;
	public uint NoteModifiers { get; set; }
	public int NoteDays { get; set; } = 3;
	public int NoteMegabytes { get; set; } = 500;
	public int FocusLongEdge { get; set; } = 1024;
	public int FocusMinWidth { get; set; } = 400;
	public int FocusMinHeight { get; set; } = 300;

	/// <summary>Load settings from the profile directory, or defaults if missing or unreadable.</summary>
	public static Settings Load()
	{
		// A corrupt file is replaced by defaults rather than stopping the app
		Settings settings;
		try
		{
			var json = File.ReadAllBytes(FilePath);
			settings = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings) ?? new Settings();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			settings = new Settings();
		}

		// Clamp everything into the valid domain
		settings.Name = Names.SanitiseOr(settings.Name, Names.SanitiseOr(Environment.UserName, "Anonymous"));
		if (!Palette.IsValidSlot(settings.ColourPref))
			settings.ColourPref = -1;

		// Reset an invalid combination as a unit rather than registering an unintended bare key.
		if (!NoteShortcut.IsValid(settings.NoteKey, settings.NoteModifiers))
		{
			// Pause is the default even for profiles without a modifier field.
			settings.NoteKey = Native.User32.VK_PAUSE;
			settings.NoteModifiers = 0;
		}
		if (settings.HoldKey is < 1 or > 254 || settings.HoldKey == settings.NoteKey)
			settings.HoldKey = Native.User32.VK_RCONTROL;

		// Only positive storage and crop limits are meaningful.
		settings.NoteDays = Math.Clamp(settings.NoteDays, 1, TimeSpan.MaxValue.Days);
		settings.NoteMegabytes = Math.Max(1, settings.NoteMegabytes);
		settings.FocusLongEdge = Math.Max(1, settings.FocusLongEdge);
		settings.FocusMinWidth = Math.Max(1, settings.FocusMinWidth);
		settings.FocusMinHeight = Math.Max(1, settings.FocusMinHeight);
		settings.PointerSize = Math.Clamp(settings.PointerSize, PointerFrame.MinSize, PointerFrame.MaxSize);
		return settings;
	}

	/// <summary>Save settings. Failures are ignored because settings are a convenience.</summary>
	public void Save()
	{
		// Write to a temporary file first so a crash cannot leave a half-written file
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			var tmp = FilePath + ".tmp";
			File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, SettingsJson.Default.Settings));
			File.Move(tmp, FilePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}
	}

	/// <summary>Path of the settings file.</summary>
	private static string FilePath => Path.Combine(AppConfig.DataDirectory, "settings.json");

	/// <summary>
	/// Keys offered as the hold-to-point key. Keys that do something on release (Alt opens menus, the Menu key opens context menus) are left out,
	/// because the hold key is passed through to the focused application.
	/// </summary>
	public static readonly (int Vk, string Name)[] HoldKeys =
	[
		(Native.User32.VK_RCONTROL, "Right Ctrl"),
		(Native.User32.VK_RSHIFT, "Right Shift"),
		(Native.User32.VK_SCROLL, "Scroll Lock"),
	];

	/// <summary>The display name of the hold key.</summary>
	[JsonIgnore]
	public string HoldKeyName
	{
		get
		{
			// Keys set by editing the file directly are shown by code
			foreach (var (vk, name) in HoldKeys)
			{
				if (vk == HoldKey)
					return name;
			}
			return $"key 0x{HoldKey:X2}";
		}
	}
}

/// <summary>Source-generated JSON for <see cref="Settings"/> (required for trimming and NativeAOT).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext
{
}
