using LookHere.Core;
using LookHere.Windows.Agent;
using LookHere.Windows.Native;
using LookHere.Windows.Notes;
using LookHere.Windows.Ui;
using Microsoft.Win32;

namespace LookHere.Windows;

/// <summary>The tray application: wires the relay connection to the overlay, transmitter, tray icon, session popup and local agent API. UI thread only.</summary>
internal sealed class App : IDisposable
{
	/// <summary>Pointer size choices in the tray menu (percent).</summary>
	private static readonly (int Size, string Name)[] PointerSizes = [(60, "Small"), (PointerFrame.DefaultSize, "Normal"), (150, "Large"), (220, "Huge")];

	/// <summary>How often to look for a new release while running (24 hours).</summary>
	private const uint UpdateCheckIntervalMs = 24 * 60 * 60 * 1000;

	private readonly Settings m_settings;
	private readonly nint m_gdip;
	private readonly UiDispatcher m_ui;
	private readonly RelayClient m_relay;
	private readonly Target m_target;
	private readonly Overlay m_overlay;
	private readonly Transmitter m_transmitter;
	private readonly TrayIcon m_tray;
	private readonly SessionPopup m_popup;
	private readonly LocalApi m_api;
	private readonly NoteStore m_store;
	private NoteWindow? m_editor;
	private nuint m_cleanup;
	private SessionSnapshot m_snap;
	private nuint m_housekeeping;
	private nuint m_update_timer;
	private Release? m_update;
	private Version? m_update_announced;
	private bool m_update_busy;

	/// <summary>True when an update was installed and the app should start again after closing.</summary>
	public bool RestartRequested { get; private set; }

	/// <summary>Create the app on the UI thread and start connecting. 'join' is a session to join once connected.</summary>
	public App(SessionCode? join, bool show_popup)
	{
		// Settings and GDI+ are needed by everything else
		m_settings = Settings.Load();
		var input = new GdiplusStartupInput { GdiplusVersion = 1 };
		if (Gdip.GdiplusStartup(out m_gdip, input, 0) != 0)
			throw new InvalidOperationException("GDI+ failed to start");

		// The relay client raises events on network threads, so they are marshalled to the UI thread
		m_ui = new UiDispatcher();
		m_relay = new RelayClient(RelayClient.WebSocketConnector(AppConfig.RelayUri), m_settings.Name, m_settings.ColourPref, PeerOptions.Default);
		m_snap = m_relay.Snapshot;
		m_relay.SessionChanged += snap => m_ui.Post(() => OnSession(snap));
		m_relay.PointerReceived += frame => m_ui.Post(() => m_overlay!.OnFrame(frame));
		m_relay.Notice += (level, text) => m_ui.Post(() => m_tray!.ShowBalloon(AppConfig.ProductName, text, level));

		// Receiving side: remote pointers map onto the shared monitor or window
		m_target = new Target();
		m_target.SetMonitor(m_settings.TargetMonitor);
		m_overlay = new Overlay(m_ui, m_target, hide_from_capture: !m_settings.ShowInCapture);

		// Sending side, tray icon and popup
		m_transmitter = new Transmitter(m_ui, m_relay, m_settings);
		m_tray = new TrayIcon();
		m_tray.Clicked += () => m_popup!.Toggle();
		m_tray.MenuRequested += ShowMenu;
		m_tray.SessionLocked += m_transmitter.Cancel;
		m_tray.DisplayChanged += Housekeeping;
		m_popup = new SessionPopup();
		m_popup.JoinRequested += OnJoinRequested;
		m_popup.RenameRequested += OnRename;
		m_popup.LeaveRequested += m_relay.Leave;
		m_popup.NewCodeRequested += m_relay.NewCode;

		// Local agents talk to the app over a named pipe
		var commands = new AgentCommands(m_overlay, m_relay, Activate, m_relay.Join);
		m_store = new NoteStore(m_settings.NoteDays, m_settings.NoteMegabytes, m_settings.FocusLongEdge, m_settings.FocusMinWidth, m_settings.FocusMinHeight);
		m_api = new LocalApi(m_ui, commands, m_store);

		// Test profiles may run side by side but must not compete for the desktop shortcut.
		if (AppConfig.Profile.Length == 0)
		{
			// Keep the focused editor separate from the remote pointing controls.
			m_tray.NoteRequested += BeginNote;
			m_tray.SessionLocked += CancelNote;
			m_tray.DisplayChanged += CancelNote;
			SetNoteKey(m_settings.NoteKey);
			m_cleanup = m_ui.StartTimer(3_600_000, () => CleanupNotes());
			CleanupNotes();
		}

		// Connect, then join the requested session (the relay client queues the join until it is online)
		ProtocolHandler.Refresh();
		OnSession(m_snap);
		m_relay.Start();
		if (join is { } code)
			m_relay.Join(code);

		m_housekeeping = m_ui.StartTimer(1000, Housekeeping);
		Housekeeping();
		if (show_popup)
			m_popup.Show();

		// Look for updates quietly now and daily; the user is only told when there is one
		m_update_timer = m_ui.StartTimer(UpdateCheckIntervalMs, () => CheckForUpdates(quiet: true));
		CheckForUpdates(quiet: true);
	}

	/// <summary>Run the message loop until the user quits.</summary>
	public void Run()
	{
		// The popup gets dialog keyboard handling (Tab, Enter, Esc) while it is visible
		UiDispatcher.Run(() => m_editor == null && m_popup.IsVisible ? m_popup.Handle : 0);
	}

	/// <summary>Leave the session and release everything.</summary>
	public void Dispose()
	{
		// Release the mouse and hooks first, so nothing is left captured if a later step hangs
		m_ui.StopTimer(ref m_housekeeping);
		m_ui.StopTimer(ref m_update_timer);
		m_ui.StopTimer(ref m_cleanup);
		CancelNote();
		m_transmitter.Dispose();
		m_settings.Save();

		// The relay says goodbye so the others see this user leave at once; a dead network must not stop the app closing
		Task.Run(async () =>
		{
			await m_api.DisposeAsync().ConfigureAwait(false);
			await m_relay.DisposeAsync().ConfigureAwait(false);
		}).Wait(TimeSpan.FromSeconds(3));

		// Windows last
		m_popup.Dispose();
		m_tray.Dispose();
		m_overlay.Dispose();
		m_ui.Dispose();
		Gdip.GdiplusShutdown(m_gdip);
	}

	/// <summary>Join a session (used for links and codes forwarded from another launch).</summary>
	public void Join(SessionCode code)
	{
		m_relay.Join(code);
	}

	/// <summary>Bring up the session popup.</summary>
	public void Activate()
	{
		m_popup.Show();
	}

	/// <summary>Show the new session state everywhere.</summary>
	private void OnSession(SessionSnapshot snap)
	{
		// The overlay drops pointers of members who left
		m_snap = snap;
		m_overlay.OnSession(snap);
		m_popup.Update(snap, m_settings.Name, m_settings.HoldKeyName);

		// A chosen recipient who left falls back to automatic
		if (m_transmitter.Recipient != 0 && snap.Members.All(m => m.Id != m_transmitter.Recipient))
			m_transmitter.Recipient = 0;

		// The tray icon is drawn in this user's colour, and its tip summarises the session
		var online = snap.Connection == EConnection.Online;
		m_tray.SetAppearance(snap.Self is { } self ? Palette.Rgb(self.Slot) : 0x9A9A9A, online);
		var state = snap.Connection switch
		{
			EConnection.Online when snap.IsShared => $"{snap.Members.Count} people in {snap.Code?.Display}",
			EConnection.Online => $"Code {snap.Code?.Display}",
			EConnection.Connecting => "Connecting…",
			EConnection.Offline => "Offline",
			_ => throw new ArgumentOutOfRangeException(nameof(snap.Connection), snap.Connection, null),
		};
		m_tray.SetTip($"{AppConfig.Title(AppConfig.ProductName)}\n{state}");
	}

	/// <summary>Join the session typed or pasted into the popup.</summary>
	private void OnJoinRequested(string text)
	{
		// Bad input is reported but left in the box for correction
		if (!SessionCode.TryParse(text, out var code))
		{
			m_tray.ShowBalloon(AppConfig.ProductName, "That isn't a valid session code. Codes look like ABCD-2345.", ENotice.Warning);
			return;
		}
		m_popup.ClearJoin();
		m_relay.Join(code);
	}

	/// <summary>Change this user's display name.</summary>
	private void OnRename(string text)
	{
		// Empty or invalid names keep the current name
		var name = Names.SanitiseOr(text, m_settings.Name);
		if (name == m_settings.Name)
			return;

		m_settings.Name = name;
		m_settings.Save();
		m_relay.Rename(name);
		m_popup.Update(m_snap, name, m_settings.HoldKeyName);
	}

	/// <summary>Periodic checks: tell others about this user's pointing area, and recover from a closed shared window.</summary>
	private void Housekeeping()
	{
		// A closed window can't be pointed at, so revert to the monitor
		if (m_target.IsLost)
		{
			m_target.SetMonitor(m_settings.TargetMonitor);
			m_tray.ShowBalloon(AppConfig.ProductName, "The shared window was closed. Pointers now use your screen.", ENotice.Info);
		}

		// The relay client ignores unchanged values, so this only sends when the area changes shape or name
		m_relay.SetTarget(m_target.Aspect(), m_target.Label());
	}

	/// <summary>Use a different area as this user's pointing target.</summary>
	private void SetMonitorTarget(string device)
	{
		m_settings.TargetMonitor = device;
		m_settings.Save();
		m_target.SetMonitor(device);
		Housekeeping();
	}

	/// <summary>Build and show the tray menu.</summary>
	private void ShowMenu(POINT pt)
	{
		// Session actions first, then settings, then app actions
		var snap = m_snap;
		var others = snap.Members.Where(m => m.Id != snap.Me).ToList();
		var menu = new Menu();
		menu.Item("Show session…", Activate);
		menu.Separator();

		// A local destination is not a member of the remote room.
		if (AppConfig.Profile.Length == 0)
		{
			// Keep an unavailable shortcut visible so the user can choose another.
			var owner = m_api.Notes.OwnerName;
			menu.Label($"Notes go to: {owner ?? "no Copilot session"}");
			if (owner != null)
				menu.Item($"Stop sending to {owner}", m_api.Notes.Detach);

			var shortcuts = new Menu();
			foreach (var (vk, name) in Settings.NoteKeys)
				shortcuts.Item(name, () => SetNoteKey(vk), AppConfig.NoteHotkey == name);

			menu.Sub($"Note shortcut ({AppConfig.NoteHotkey})", shortcuts);
			menu.Item("Delete saved notes now…", DeleteNotes);
			menu.Separator();
		}

		// Who this user's pointer goes to
		var recipients = new Menu();
		if (others.Count != 0)
		{
			recipients.Item("Automatic (whoever is sharing)", () => m_transmitter.Recipient = 0, m_transmitter.Recipient == 0);
			foreach (var m in others)
			{
				var id = m.Id;
				var sharing = m.Label.Length != 0 ? $" — {m.Label}" : string.Empty;
				recipients.Item($"{m.Name}{sharing}", () => m_transmitter.Recipient = id, m_transmitter.Recipient == id);
			}
		}
		menu.Sub($"Point on ({m_settings.HoldKeyName})", recipients);

		// Where other people's pointers appear on this screen
		var area = new Menu();
		var monitors = Monitors.All();
		for (var i = 0; i != monitors.Count; ++i)
		{
			var device = monitors[i].Device;
			var is_target = m_target.Kind == ETargetKind.Monitor && Monitors.Find(m_target.Device).Device == device;
			area.Item($"Screen {i + 1}: {monitors[i].Description}", () => SetMonitorTarget(device), is_target);
		}
		area.Separator();
		if (m_target.Kind == ETargetKind.Window)
			area.Item($"Window: {m_target.Label()}", () => { }, is_checked: true);

		area.Item("Pick a window…", () => m_transmitter.PickWindow(hwnd =>
		{
			// The chosen window's client area becomes the target until it closes or another area is chosen
			m_target.SetWindow(hwnd);
			Housekeeping();
		}));
		menu.Sub("What I'm sharing", area);

		// Frames make this user's pointer map onto part of a window, e.g. the shared screen inside a meeting app
		var frames = new Menu();
		frames.Item("Draw a frame inside a window…", m_transmitter.DrawFrame);
		frames.Item("Clear frames", m_transmitter.ClearFrames, enabled: m_transmitter.HasFrames);
		menu.Sub("Pointing frames", frames);
		menu.Separator();

		// Settings
		var keys = new Menu();
		foreach (var (vk, name) in Settings.HoldKeys)
			keys.Item(name, () => SetHoldKey(vk), m_settings.HoldKey == vk);

		menu.Sub("Hold key to point", keys);
		var sizes = new Menu();
		foreach (var (size, name) in PointerSizes)
			sizes.Item(name, () => SetPointerSize(size), m_settings.PointerSize == size);

		menu.Sub("Pointer size", sizes);
		menu.Item("Show pointers in my screen share", ToggleShowInCapture, m_settings.ShowInCapture);
		menu.Item("Open join links with this app", ToggleProtocolHandler, ProtocolHandler.IsRegistered);
		if (AppConfig.Profile.Length == 0)
			AddStartupOption(menu);

		menu.Separator();

		// Session code and membership
		var has_code = snap.Code is not null;
		menu.Item("Copy code", () => Clipboard.SetText(snap.Code!.Value.Display), enabled: has_code);
		menu.Item("Copy join link", () => Clipboard.SetText(AppConfig.JoinLink(snap.Code!.Value)), enabled: has_code);
		menu.Item("New code", m_relay.NewCode, enabled: snap.IsOwner);
		menu.Item("Leave session", m_relay.Leave, enabled: snap.IsShared || (has_code && !snap.IsOwner));
		var remove = new Menu();
		if (snap.IsOwner)
		{
			foreach (var m in others)
			{
				var id = m.Id;
				remove.Item(m.Name, () => m_relay.Kick(id));
			}
		}
		menu.Sub("Remove", remove);
		menu.Separator();

		// Version and manual downloads are available even if the update check fails
		menu.Label($"Installed version: {AppConfig.Version}");
		if (m_update is { } update)
			menu.Item($"Update to version {update.Version}…", () => InstallUpdate(always_confirm: false), enabled: !m_update_busy);
		else
			menu.Item("Check for updates…", () => CheckForUpdates(quiet: false), enabled: !m_update_busy);

		menu.Item("Download latest release…", OpenReleasesPage);
		menu.Item("Quit", UiDispatcher.Quit);
		m_tray.ShowMenu(menu, pt);
	}

	/// <summary>Register the local editor shortcut without disrupting an existing binding.</summary>
	private void SetNoteKey(int vk)
	{
		// Report conflicts without persisting an unusable replacement.
		var name = Settings.NoteKeys.Single(key => key.Vk == vk).Name;
		if (!m_tray.RegisterNoteKey(vk))
		{
			// Another application may own this shortcut.
			m_tray.ShowBalloon(AppConfig.ProductName, $"Cannot register {name}. Choose another note shortcut in the tray menu.", ENotice.Warning);
			return;
		}
		AppConfig.NoteHotkey = name;
		m_settings.NoteKey = vk;
		m_settings.Save();
	}

	/// <summary>Freeze the desktop only for a session that explicitly enabled notes.</summary>
	private void BeginNote()
	{
		// Bind the draft to its original recipient even if ownership changes while typing.
		if (m_editor != null)
			return;

		if (m_api.Notes.OwnerSessionId is not { } recipient)
		{
			// No capture is made without an owner.
			m_tray.ShowBalloon(AppConfig.ProductName, "No Copilot session is using Look Here.", ENotice.Info);
			return;
		}

		// Keep the remote hold key and pointer graphics out of the local draft.
		m_transmitter.Cancel();
		m_transmitter.EditingNotes = true;
		m_overlay.ClearSprites();
		try
		{
			// Save only on explicit submission, while the editor still owns the bitmap.
			m_editor = new NoteWindow((bitmap, document, text_only) => SubmitNote(recipient, bitmap, document, text_only), EndNote);
		}
		catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
		{
			// Capture failures must not leave pointing disabled.
			EndNote();
			m_tray.ShowBalloon(AppConfig.ProductName, ex.Message, ENotice.Error);
		}
	}

	/// <summary>Deliver a saved note only to the session selected when capture began.</summary>
	private void SubmitNote(string recipient, nint bitmap, NoteDocument document, bool text_only)
	{
		// The pipe checks ownership again after encoding because the connection may have changed.
		var name = m_api.Notes.OwnerName;
		var directory = m_store.Save(bitmap, document, text_only);
		var sent = m_api.Notes.Submit(directory, text_only, recipient);
		m_tray.ShowBalloon(AppConfig.ProductName, sent ? $"Sent to {name}" : "Notes saved but not sent: the original session is no longer attached.", sent ? ENotice.Info : ENotice.Warning);
		CleanupNotes();
	}

	/// <summary>Discard the frozen screen when the desktop becomes invalid.</summary>
	private void CancelNote()
	{
		// Closing the editor also releases its borrowed graphics resources.
		m_editor?.Dispose();
	}

	/// <summary>Restore normal keyboard handling after the note window closes.</summary>
	private void EndNote()
	{
		// Permit a fresh hotkey invocation.
		m_editor = null;
		m_transmitter.EditingNotes = false;
	}

	/// <summary>Confirm before discarding even the newest saved submission.</summary>
	private void DeleteNotes()
	{
		// Copilot may still need an on-demand crop.
		if (User32.MessageBoxW(m_tray.Handle, "Delete all saved notes and screenshots? Copilot will lose access to previous captures.", AppConfig.ProductName, User32.MB_YESNO | User32.MB_ICONWARNING) == User32.IDYES)
			CleanupNotes(all: true);
	}

	/// <summary>Run retention without blocking the message pump or input hooks.</summary>
	private void CleanupNotes(bool all = false)
	{
		// File locks and permission errors must not terminate the tray app.
		_ = Task.Run(() =>
		{
			// All saved crops belong to their submission and expire with it.
			try
			{
				// Storage serialises deletion with saves and crop requests.
				m_store.Cleanup(all);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// The next scheduled sweep can retry.
				m_ui.Post(() => m_tray.ShowBalloon(AppConfig.ProductName, $"Cannot clean saved notes: {ex.Message}", ENotice.Warning));
			}
		});
	}

	/// <summary>Change the hold-to-point key.</summary>
	private void SetHoldKey(int vk)
	{
		m_settings.HoldKey = vk;
		m_settings.Save();
		m_popup.Update(m_snap, m_settings.Name, m_settings.HoldKeyName);
	}

	/// <summary>Change the size of this user's pointer on other screens.</summary>
	private void SetPointerSize(int size)
	{
		m_settings.PointerSize = size;
		m_settings.Save();
	}

	/// <summary>Toggle whether remote pointers appear in this user's screen captures.</summary>
	private void ToggleShowInCapture()
	{
		m_settings.ShowInCapture = !m_settings.ShowInCapture;
		m_settings.Save();
		m_overlay.HideFromCapture = !m_settings.ShowInCapture;
	}

	/// <summary>Offer per-user sign-in launch for this copy of the portable app.</summary>
	private void AddStartupOption(Menu menu)
	{
		// Read the actual registration so opening the menu never opts the user in or redirects another copy.
		const string path = @"Software\Microsoft\Windows\CurrentVersion\Run";
		const string name = "LookHere";
		const string label = "Start with Windows";
		var command = $"\"{Environment.ProcessPath}\" --startup";
		try
		{
			// A moved executable can be registered again from its new location.
			using var key = Registry.CurrentUser.OpenSubKey(path);
			var enabled = string.Equals(key?.GetValue(name) as string, command, StringComparison.OrdinalIgnoreCase);
			menu.Item(label, () => SetStartup(!enabled), enabled);
		}
		catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
		{
			// Keep unrelated tray actions available on restricted machines.
			menu.Item(label, () => SetStartup(true), enabled: false);
			m_tray.ShowBalloon(AppConfig.ProductName, $"Could not read the startup setting: {ex.Message}", ENotice.Error);
		}

		// Only an explicit menu click may change the current user's sign-in command.
		void SetStartup(bool enable)
		{
			// Never remove a registration that another copy has taken over.
			try
			{
				// Store only the quoted executable path and the quiet startup flag.
				using var key = Registry.CurrentUser.CreateSubKey(path);
				if (enable)
					key.SetValue(name, command);
				else if (string.Equals(key.GetValue(name) as string, command, StringComparison.OrdinalIgnoreCase))
					key.DeleteValue(name, throwOnMissingValue: false);
			}
			catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
			{
				// Do not show a successful change if Windows refused the write.
				m_tray.ShowBalloon(AppConfig.ProductName, $"Could not change the startup setting: {ex.Message}", ENotice.Error);
			}
		}
	}

	/// <summary>Register or unregister the lookhere:// link handler.</summary>
	private void ToggleProtocolHandler()
	{
		// Registry failures are reported rather than fatal
		try
		{
			if (ProtocolHandler.IsRegistered)
				ProtocolHandler.Unregister();
			else
				ProtocolHandler.Register();
		}
		catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
		{
			m_tray.ShowBalloon(AppConfig.ProductName, $"Could not change the link handler: {ex.Message}", ENotice.Error);
		}
	}

	/// <summary>Look for a newer release in the background. A quiet check only speaks up when there is a new version, and only once per version.</summary>
	private void CheckForUpdates(bool quiet)
	{
		// One update operation at a time; the result comes back to the UI thread
		if (m_update_busy)
			return;

		m_update_busy = true;
		_ = Task.Run(async () =>
		{
			// Failures are expected (e.g. offline) and only reported when the user asked
			try
			{
				var release = await Updater.CheckAsync().ConfigureAwait(false);
				m_ui.Post(() => OnUpdateChecked(release, quiet));
			}
			catch (UpdateError ex)
			{
				m_ui.Post(() =>
				{
					// The menu item is usable again whatever happened
					m_update_busy = false;
					if (!quiet)
						m_tray.ShowBalloon(AppConfig.ProductName, ex.Message, ENotice.Warning);
				});
			}
		});
	}

	/// <summary>Handle the result of an update check. 'release' is null when this version is the latest.</summary>
	private void OnUpdateChecked(Release? release, bool quiet)
	{
		// The menu offers the update from now on
		m_update_busy = false;
		m_update = release;
		if (release is null)
		{
			if (!quiet)
				m_tray.ShowBalloon(AppConfig.ProductName, $"You have the latest version ({AppConfig.Version}).", ENotice.Info);

			return;
		}

		// A user who asked is offered the update at once; otherwise a reminder is shown once per version
		if (!quiet)
		{
			InstallUpdate(always_confirm: true);
		}
		else if (m_update_announced != release.Version)
		{
			m_update_announced = release.Version;
			m_tray.ShowBalloon(AppConfig.ProductName, $"Version {release.Version} is available. Choose 'Update to version {release.Version}' from the tray menu to install it.", ENotice.Info);
		}
	}

	/// <summary>
	/// Download and install the available update, then restart. Confirmation is asked when 'always_confirm' is set,
	/// or when others are connected, because the restart leaves the session.
	/// </summary>
	private void InstallUpdate(bool always_confirm)
	{
		// Busy covers the confirmation too, because the tray menu still works while the message box is open
		if (m_update_busy || m_update is not { } release)
			return;

		m_update_busy = true;
		if (always_confirm || m_snap.IsShared)
		{
			var leaving = m_snap.IsShared ? $"\n\n{AppConfig.ProductName} will restart, which leaves the current session." : string.Empty;
			var text = $"Update {AppConfig.ProductName} from version {AppConfig.Version} to {release.Version}?{leaving}";
			if (User32.MessageBoxW(0, text, AppConfig.Title(AppConfig.ProductName), User32.MB_YESNO | User32.MB_ICONQUESTION) != User32.IDYES)
			{
				m_update_busy = false;
				return;
			}
		}

		// The download runs in the background; success restarts the app from the message loop
		m_tray.ShowBalloon(AppConfig.ProductName, $"Downloading version {release.Version}…", ENotice.Info);
		_ = Task.Run(async () =>
		{
			// Installation failures leave the current version in place
			try
			{
				await Updater.InstallAsync(release).ConfigureAwait(false);
				m_ui.Post(() =>
				{
					// Program restarts the app once everything has closed
					RestartRequested = true;
					UiDispatcher.Quit();
				});
			}
			catch (UpdateError ex)
			{
				m_ui.Post(() => OnUpdateFailed(ex));
			}
		});
	}

	/// <summary>Report a failed install and offer a manual download instead.</summary>
	private void OnUpdateFailed(UpdateError ex)
	{
		// The update can be retried from the menu
		m_update_busy = false;
		var text = $"{ex.Message}\n\nOpen the download page to update manually?";
		if (User32.MessageBoxW(0, text, AppConfig.Title(AppConfig.ProductName), User32.MB_YESNO | User32.MB_ICONWARNING) == User32.IDYES)
			OpenReleasesPage();
	}

	/// <summary>Open GitHub Releases for a manual download, or show the address if it cannot be opened.</summary>
	private void OpenReleasesPage()
	{
		// Keep the address visible if Windows cannot open a browser
		try
		{
			Updater.OpenReleasesPage();
		}
		catch (UpdateError ex)
		{
			// A browser failure must not make manual downloads unreachable
			User32.MessageBoxW(0, $"{ex.Message}\n\n{AppConfig.ReleasesPage}", AppConfig.Title(AppConfig.ProductName), User32.MB_OK | User32.MB_ICONWARNING);
		}
	}
}