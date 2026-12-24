using LookHere.Windows.Native;

namespace LookHere.Windows;

/// <summary>A settings control with a live action, a choice list, or a checked state.</summary>
internal sealed record Setting(string Label, Action? Click = null, Menu? Choices = null, bool? Checked = null, bool Enabled = true);

/// <summary>Immediate settings and session tools. Each section occupies a pair of columns.</summary>
internal sealed class SettingsWindow(Func<List<Setting>> options) : TrayWindow("LH.Settings", "Look Here settings")
{
	private const int First = 100;
	private const int Close = 3;
	private List<Setting> m_rows = [];
	private Action<int, uint>? m_record;
	private nint m_record_button;

	/// <summary>Show current values, including Windows registrations and the live session.</summary>
	public void Show()
	{
		// The set of controls is fixed for the lifetime of this profile.
		if (m_rows.Count == 0)
		{
			// Heading rows have no action; values and availability can change while open.
			m_rows = options();
			for (var i = 0; i != m_rows.Count; ++i)
			{
				// Native controls keep keyboard navigation and accessibility.
				var row = m_rows[i];
				if (row.Click == null && row.Choices == null)
					Add("STATIC", row.Label, User32.SS_NOPREFIX, First + i);
				else
					Add("BUTTON", "", User32.WS_TABSTOP | (row.Checked.HasValue ? User32.BS_CHECKBOX : User32.BS_PUSHBUTTON), First + i);
			}
			Add("BUTTON", "Close", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, Close);
		}

		// Keep previously created controls when reopening.
		Refresh();
		ShowWindow();
		User32.SetFocus(Ctl(First + 1));
	}

	/// <summary>Reflect changes without moving focus or recreating the window.</summary>
	public void Refresh()
	{
		// Ignore session updates before the dialog has been opened.
		if (m_rows.Count == 0)
			return;

		m_rows = options();
		for (var i = 0; i != m_rows.Count; ++i)
		{
			// All checked states come from the actual setting, including after failed registry writes.
			var row = m_rows[i];
			var control = Ctl(First + i);
			SetText(First + i, control == m_record_button ? "Press shortcut (Esc cancels)" : row.Label + (row.Choices != null ? "  ▾" : ""));
			User32.EnableWindow(control, row.Enabled);
			if (row.Checked is bool value)
				User32.SendMessageW(control, User32.BM_SETCHECK, value ? 1 : 0, 0);
		}
	}

	/// <summary>Listen for one shortcut on the focused settings button.</summary>
	public void ChooseHotkey(Action<int, uint> apply)
	{
		// Restrict capture to the button that started it.
		m_record_button = User32.GetFocus();
		m_record = apply;
	}

	/// <summary>End recording without changing the existing global shortcut.</summary>
	public bool CancelHotkey()
	{
		// The active global shortcut arrives as WM_HOTKEY instead of a button key down.
		if (m_record == null)
			return false;

		// Restore the registered name even when the dialog stays open.
		m_record = null;
		m_record_button = 0;
		Refresh();
		return true;
	}

	/// <summary>Consume the next non-modifier key before normal dialog navigation.</summary>
	public bool RecordKey(MSG msg)
	{
		// A focus change must never turn input for another control into a global shortcut.
		if (m_record is not { } apply)
			return false;

		if (User32.GetFocus() != m_record_button)
		{
			// Preserve the new control's normal input.
			CancelHotkey();
			return false;
		}
		if (msg.hwnd != m_record_button || msg.message is not (User32.WM_KEYDOWN or User32.WM_SYSKEYDOWN))
			return false;

		// Ignore auto-repeat from the key that activated the button and wait through modifiers.
		var vk = (int)msg.wParam;
		if ((msg.lParam & (1 << 30)) != 0 || NoteShortcut.IsModifier(vk))
			return true;

		// Leave recording mode before any modal warning or registration attempt.
		var modifiers = NoteShortcut.Modifiers();
		CancelHotkey();
		if (vk == User32.VK_ESCAPE)
			return true;

		if (!NoteShortcut.IsValid(vk, modifiers))
		{
			// Windows reserves some shortcuts for the shell or debugger.
			User32.MessageBoxW(Handle, "Choose a different key. F12 and Windows key shortcuts are reserved.", AppConfig.ProductName, User32.MB_OK | User32.MB_ICONWARNING);
			return true;
		}

		// Avoid silently taking a normal typing or navigation key away from every application.
		if (modifiers == 0 && vk is not (User32.VK_PAUSE or >= 0x70 and <= 0x87) && User32.MessageBoxW(Handle, $"Use {NoteShortcut.Name(vk, modifiers)} alone? Other apps will no longer receive this key.", AppConfig.ProductName, User32.MB_YESNO | User32.MB_ICONWARNING) != User32.IDYES)
			return true;

		// The settings source reflects only successful registrations.
		apply(vk, modifiers);
		Refresh();
		return true;
	}

	/// <inheritdoc/>
	protected override nint WndProc(uint msg, nint wparam, nint lparam)
	{
		// Never resume recording when the user returns from another application.
		if (msg == User32.WM_CLOSE || (msg == User32.WM_ACTIVATE && User32.LoWord(wparam) == 0))
			CancelHotkey();

		return base.WndProc(msg, wparam, lparam);
	}

	/// <inheritdoc/>
	protected override void OnCommand(int id)
	{
		// Clicking the listening button again cancels; other buttons still perform their action.
		var toggle = m_record_button != 0 && id >= First && Ctl(id) == m_record_button;
		if (CancelHotkey() && toggle)
			return;

		// Close is non-destructive; settings already applied when chosen.
		if (id == Close || id == User32.IDOK)
		{
			// Return to the tray on the default dialog action.
			Hide();
			return;
		}

		// Refresh volatile choices such as participants and monitors immediately before use.
		Refresh();
		var row = m_rows[id - First];
		if (!row.Enabled)
			return;

		if (row.Choices is { } menu)
		{
			// Position choices below the button even when opened from the keyboard.
			User32.GetWindowRect(Ctl(id), out var rect);
			menu.Show(Handle, new POINT(rect.Left, rect.Bottom));
		}
		else
			row.Click!();

		Refresh();
	}

	/// <inheritdoc/>
	protected override nint FontFor(int id)
	{
		// Distinguish headings from interactive rows.
		return id >= First && m_rows[id - First] is { Click: null, Choices: null } ? m_bold : m_font;
	}

	/// <inheritdoc/>
	protected override SIZE Layout()
	{
		// A heading starts a new full-width row; choices below it fill left to right.
		var pad = Scale(14);
		var gap = Scale(8);
		var width = Scale(222);
		var height = Scale(30);
		var y = 0;
		var right = false;
		for (var i = 0; i != m_rows.Count; ++i)
		{
			// Finish an incomplete pair before placing a heading.
			if (m_rows[i] is { Click: null, Choices: null })
			{
				// Leave a little extra space above each section.
				y += pad + (right ? height : 0);
				Place(First + i, pad, y, 2 * width + gap, Scale(22));
				y += Scale(24);
				right = false;
				continue;
			}

			// Each pair shares a baseline.
			Place(First + i, pad + (right ? width + gap : 0), y, width, height);
			if (right)
				y += height + gap;

			right = !right;
		}

		// Keep Close below all options, aligned to the right edge.
		y += gap + (right ? height : 0);
		Place(Close, pad + 2 * width + gap - Scale(90), y, Scale(90), height);
		return new SIZE { CX = 2 * (pad + width) + gap, CY = y + height + pad };
	}
}
