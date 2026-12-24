using LookHere.Core;
using LookHere.Windows.Native;
using LookHere.Windows.Ui;

namespace LookHere.Windows;

/// <summary>
/// The main window: this user's code, a box to join someone else's code, the member list and the user's name.
/// </summary>
internal sealed unsafe class SessionWindow : TrayWindow
{
	// Control ids
	private const int IdCode = 100, IdCopy = 101, IdCopyLink = 102, IdJoinText = 103, IdJoin = 104, IdMembers = 105;
	private const int IdName = 106, IdRename = 107, IdLeave = 108, IdNewCode = 109, IdHint = 110, IdTitle = 111, IdCodeLabel = 112, IdJoinLabel = 113, IdNameLabel = 114, IdMinimise = 115;

	// Layout at 96 DPI
	private const int Width96 = 340, Pad96 = 12, Row96 = 26, Gap96 = 8, Button96 = 80;

	private SessionSnapshot? m_snap;

	/// <summary>Create the hidden session window.</summary>
	public SessionWindow() : base("LH.Session", AppConfig.ProductName)
	{
		// Create the controls; their positions are set by Layout. The heading omits the test tag, which only labels the window title
		Add("STATIC", AppConfig.ProductName, User32.SS_LEFT | User32.SS_NOPREFIX, IdTitle);
		Add("STATIC", "Your code — share it with the people you want to point with you:", User32.SS_LEFT, IdCodeLabel);
		Add("EDIT", "", User32.ES_READONLY | User32.ES_CENTER | User32.WS_TABSTOP, IdCode, User32.WS_EX_CLIENTEDGE);
		Add("BUTTON", "Copy", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdCopy);
		Add("BUTTON", "Copy link", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdCopyLink);
		Add("STATIC", "Join someone else's session:", User32.SS_LEFT, IdJoinLabel);
		Add("EDIT", "", User32.ES_AUTOHSCROLL | User32.WS_TABSTOP, IdJoinText, User32.WS_EX_CLIENTEDGE);
		Add("BUTTON", "Join", User32.BS_DEFPUSHBUTTON | User32.WS_TABSTOP, IdJoin);
		Add("STATIC", "", User32.SS_LEFT | User32.SS_NOPREFIX, IdMembers);
		Add("STATIC", "Your name:", User32.SS_LEFT, IdNameLabel);
		Add("EDIT", "", User32.ES_AUTOHSCROLL | User32.WS_TABSTOP, IdName, User32.WS_EX_CLIENTEDGE);
		Add("BUTTON", "Set", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdRename);
		Add("BUTTON", "Leave session", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdLeave);
		Add("BUTTON", "New code", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdNewCode);
		Add("STATIC", "", User32.SS_LEFT | User32.SS_NOPREFIX, IdHint);
		Add("BUTTON", "Minimise to tray", User32.BS_PUSHBUTTON | User32.WS_TABSTOP, IdMinimise);
		User32.SendMessageW(Ctl(IdName), User32.EM_LIMITTEXT, Protocol.MaxNameLength, 0);
		User32.SendMessageW(Ctl(IdJoinText), User32.EM_LIMITTEXT, 256, 0);
		fixed (char* cue = "Paste a code or link")
			User32.SendMessageW(Ctl(IdJoinText), User32.EM_SETCUEBANNER, 1, (nint)cue);
	}

	/// <summary>Raised when the user asks to join the text in the join box.</summary>
	public event Action<string>? JoinRequested;

	/// <summary>Raised when the user sets a new name.</summary>
	public event Action<string>? RenameRequested;

	/// <summary>Raised when the user clicks Leave.</summary>
	public event Action? LeaveRequested;

	/// <summary>Raised when the user clicks New code.</summary>
	public event Action? NewCodeRequested;

	/// <summary>Show or activate the session window without moving it back to the primary screen.</summary>
	public void Show()
	{
		// Offer a code from the clipboard so joining is just one click
		var join = Ctl(IdJoinText);
		if (User32.GetWindowTextLengthW(join) == 0 && Clipboard.GetText() is { } clip && SessionCode.TryParse(clip, out var code) && code != m_snap?.Code)
			User32.SetWindowTextW(join, code.Display);

		// Focus Join when the clipboard supplied a valid code.
		ShowWindow();
		User32.SetFocus(Ctl(User32.GetWindowTextLengthW(join) != 0 ? IdJoin : IdJoinText));
	}

	/// <summary>Show the current session state.</summary>
	public void Update(SessionSnapshot snap, string name, string hold_key)
	{
		// The code box shows the room's code, or the connection state when there isn't one
		var resize = m_snap?.Members.Count != snap.Members.Count;
		m_snap = snap;
		if (resize && IsVisible)
			Resize();

		var code_text = snap.Connection switch
		{
			EConnection.Online => snap.Code?.Display ?? "…",
			EConnection.Connecting => "Connecting…",
			EConnection.Offline => "Offline — retrying",
			_ => throw new ArgumentOutOfRangeException(nameof(snap.Connection), snap.Connection, null),
		};
		SetText(IdCode, code_text);
		User32.EnableWindow(Ctl(IdCopy), snap.Code is not null);
		User32.EnableWindow(Ctl(IdCopyLink), snap.Code is not null);
		User32.EnableWindow(Ctl(IdLeave), snap.IsShared || (snap.Code is not null && !snap.IsOwner));
		User32.EnableWindow(Ctl(IdNewCode), snap.IsOwner);

		// Members, with this user, the owner, and how pointer samples reach each other member marked
		var lines = snap.Members.Count == 0
			? "Not connected"
			: snap.IsShared
				? "In this session:\n" + string.Join("\n", snap.Members.Select(m => $"  ● {m.Name} ({Palette.Name(m.Slot)}){(m.Id == snap.Me ? " — you" : $" — {PathLabel(snap.PathTo(m.Id))}")}{(m.Id == snap.Owner ? " — owner" : string.Empty)}"))
				: "No one has joined yet.\n ";
		SetText(IdMembers, lines);

		// Only replace the name if the user isn't editing it
		if (User32.GetFocus() != Ctl(IdName))
			SetText(IdName, name);

		SetText(IdHint, $"Hold {hold_key} to point on their screen. Left-click: ripple and laser. Right-click: pulse. Wheel: size. Esc: cancel.");
	}

	/// <summary>The join box text.</summary>
	public void ClearJoin()
	{
		SetText(IdJoinText, string.Empty);
	}

	/// <summary>The member-list label for a pointer path.</summary>
	private static string PathLabel(EPath path)
	{
		switch (path)
		{
			case EPath.Direct:
			{
				return "direct";
			}
			case EPath.Relayed:
			{
				return "relayed";
			}
			default:
			{
				throw new ArgumentOutOfRangeException(nameof(path), path, null);
			}
		}
	}

	/// <summary>Handle a control command.</summary>
	protected override void OnCommand(int id)
	{
		// Enter acts on the focused edit field.
		switch (id)
		{
			case User32.IDOK:
			{
				// Enter applies whichever box has focus
				if (User32.GetFocus() == Ctl(IdName))
					RenameRequested?.Invoke(User32.GetWindowText(Ctl(IdName)));
				else
					JoinRequested?.Invoke(User32.GetWindowText(Ctl(IdJoinText)));

				break;
			}
			case IdMinimise:
			{
				Hide();
				break;
			}
			case IdJoin:
			{
				JoinRequested?.Invoke(User32.GetWindowText(Ctl(IdJoinText)));
				break;
			}
			case IdCopy:
			{
				if (m_snap?.Code is { } code)
					Clipboard.SetText(code.Display);

				break;
			}
			case IdCopyLink:
			{
				if (m_snap?.Code is { } code)
					Clipboard.SetText(AppConfig.JoinLink(code));

				break;
			}
			case IdRename:
			{
				RenameRequested?.Invoke(User32.GetWindowText(Ctl(IdName)));
				break;
			}
			case IdLeave:
			{
				LeaveRequested?.Invoke();
				break;
			}
			case IdNewCode:
			{
				NewCodeRequested?.Invoke();
				break;
			}
		}
	}

	/// <summary>Position the controls and return the required client size.</summary>
	protected override SIZE Layout()
	{
		// One column of rows; buttons sit at the right end of their row
		var pad = Scale(Pad96);
		var gap = Scale(Gap96);
		var row = Scale(Row96);
		var line = Scale(16);
		var width = Scale(Width96);
		var inner = width - 2 * pad;
		var button = Scale(Button96);
		var y = pad;

		Place(IdTitle, pad, y, inner, line + Scale(2));
		y += line + gap;
		Place(IdCodeLabel, pad, y, inner, line * 2);
		y += line * 2 + Scale(2);
		Place(IdCode, pad, y, inner - 2 * (button + gap), Scale(34));
		Place(IdCopy, width - pad - 2 * button - gap, y + Scale(4), button, row);
		Place(IdCopyLink, width - pad - button, y + Scale(4), button, row);
		y += Scale(34) + gap * 2;
		Place(IdJoinLabel, pad, y, inner, line);
		y += line + Scale(2);
		Place(IdJoinText, pad, y, inner - button - gap, row);
		Place(IdJoin, width - pad - button, y, button, row);
		y += row + gap * 2;
		var members = line * Math.Max(2, (m_snap?.Members.Count ?? 0) + 1);
		Place(IdMembers, pad, y, inner, members);
		y += members + gap;
		Place(IdNameLabel, pad, y + Scale(5), Scale(70), line);
		Place(IdName, pad + Scale(72), y, inner - Scale(72) - button - gap, row);
		Place(IdRename, width - pad - button, y, button, row);
		y += row + gap;
		Place(IdLeave, pad, y, (inner - gap) / 2, row);
		Place(IdNewCode, pad + (inner + gap) / 2, y, (inner - gap) / 2, row);
		y += row + gap;
		Place(IdHint, pad, y, inner, line * 3);
		y += line * 3 + gap;
		Place(IdMinimise, width - pad - 2 * button - gap, y, 2 * button + gap, row);
		y += row + pad;

		// The shared window frame accounts for the caption and borders.
		return new SIZE { CX = width, CY = y };
	}

	/// <summary>Emphasise the heading and the code to share.</summary>
	protected override nint FontFor(int id)
	{
		// Use the standard dialog font for other controls.
		return id switch { IdTitle => m_bold, IdCode => m_big, _ => m_font };
	}
}

/// <summary>Movable, DPI-aware windows that close to the tray rather than quitting the app.</summary>
internal abstract unsafe class TrayWindow : NativeWindow
{
	private const uint Style = User32.WS_CAPTION | User32.WS_SYSMENU | User32.WS_CLIPCHILDREN;
	private const uint ExStyle = User32.WS_EX_CONTROLPARENT;
	private readonly Dictionary<int, nint> m_controls = [];
	protected nint m_font, m_bold, m_big;
	private uint m_dpi;

	/// <summary>Create a standard top-level window with a title bar and keyboard navigation.</summary>
	protected TrayWindow(string class_name, string title)
	{
		// Start hidden until the derived window has created its controls.
		CreateWindow(class_name, ExStyle, Style, AppConfig.Title(title), new RECT(0, 0, 400, 400), background: User32.GetSysColorBrush(User32.COLOR_BTNFACE));
	}

	/// <summary>True while the window is on screen.</summary>
	public bool IsVisible => User32.IsWindowVisible(Handle);

	/// <summary>Return to the tray without destroying the controls.</summary>
	public void Hide()
	{
		// Preserve the location and any unfinished edits.
		User32.ShowWindow(Handle, User32.SW_HIDE);
	}

	/// <summary>Centre on first use and recover windows from disconnected displays.</summary>
	protected void ShowWindow()
	{
		// Preserve a reachable caption when reopening the window.
		User32.GetWindowRect(Handle, out var rect);
		var centre = m_dpi == 0 || !Monitors.All().Any(mon => mon.WorkArea.Contains(rect.Left + rect.Width / 2, rect.Top + Scale(12)));
		Resize(centre ? Monitors.Primary().Dpi : User32.GetDpiForWindow(Handle), centre: centre);
		User32.ShowWindow(Handle, User32.SW_SHOW);
		User32.SetForegroundWindow(Handle);
	}

	/// <summary>Size the frame to the controls, keeping the current position unless Windows supplies a new one.</summary>
	protected void Resize(uint dpi = 0, RECT? suggested = null, bool centre = false)
	{
		// Fonts depend on DPI, so they are recreated when it changes.
		if (dpi != 0 && dpi != m_dpi)
		{
			// Replace fonts before laying out controls on the new monitor.
			m_dpi = dpi;
			DeleteFonts();
			m_font = MakeFont(9, Gdi32.FW_NORMAL);
			m_bold = MakeFont(10, Gdi32.FW_SEMIBOLD);
			m_big = MakeFont(16, Gdi32.FW_SEMIBOLD);
			foreach (var (id, hwnd) in m_controls)
				User32.SendMessageW(hwnd, User32.WM_SETFONT, FontFor(id), 1);
		}

		// Include non-client dimensions at the destination DPI.
		var size = Layout();
		var frame = new RECT(0, 0, size.CX, size.CY);
		User32.AdjustWindowRectExForDpi(ref frame, Style, false, ExStyle, m_dpi);
		var flags = User32.SWP_NOZORDER | User32.SWP_NOACTIVATE;
		var x = suggested?.Left ?? 0;
		var y = suggested?.Top ?? 0;
		if (centre)
		{
			// The primary work area excludes the taskbar.
			var work = Monitors.Primary().WorkArea;
			x = work.Left + (work.Width - frame.Width) / 2;
			y = work.Top + (work.Height - frame.Height) / 2;
		}
		else if (suggested == null)
			flags |= User32.SWP_NOMOVE;

		User32.SetWindowPos(Handle, 0, x, y, frame.Width, frame.Height, flags);
	}

	/// <summary>Place controls and return their required client size.</summary>
	protected abstract SIZE Layout();

	/// <summary>Choose the font for a child control.</summary>
	protected abstract nint FontFor(int id);

	/// <summary>Handle a button click or Enter.</summary>
	protected abstract void OnCommand(int id);

	/// <inheritdoc/>
	protected override nint WndProc(uint msg, nint wparam, nint lparam)
	{
		// Only Close and Escape hide the window. Changing focus leaves it visible.
		switch (msg)
		{
			case User32.WM_COMMAND when User32.HiWord(wparam) == User32.BN_CLICKED:
			{
				// IsDialogMessage maps Escape to IDCANCEL.
				var id = User32.LoWord(wparam);
				if (id == User32.IDCANCEL)
					Hide();
				else
					OnCommand(id);

				return 0;
			}
			case User32.WM_CLOSE:
			{
				// Quit is a separate tray action.
				Hide();
				return 0;
			}
			case User32.WM_DPICHANGED when m_dpi != 0:
			{
				// Honour the suggested position as the user drags between monitors.
				Resize((uint)User32.LoWord(wparam), *(RECT*)lparam);
				return 0;
			}
			default:
			{
				// Windows owns caption dragging and system commands.
				return base.WndProc(msg, wparam, lparam);
			}
		}
	}

	/// <inheritdoc/>
	public override void Dispose()
	{
		// Fonts are not owned by the controls.
		base.Dispose();
		DeleteFonts();
	}

	/// <summary>Create a child control.</summary>
	protected void Add(string cls, string text, uint style, int id, uint ex = 0)
	{
		var hwnd = User32.CreateWindowExW(ex, cls, text, User32.WS_CHILD | User32.WS_VISIBLE | style, 0, 0, 0, 0, Handle, id, Kernel32.GetModuleHandleW(null), 0);
		m_controls[id] = hwnd;
	}

	/// <summary>A control's handle.</summary>
	protected nint Ctl(int id)
	{
		return m_controls[id];
	}

	/// <summary>Set a control's text if it changed (avoids flicker and caret resets).</summary>
	protected void SetText(int id, string text)
	{
		var hwnd = Ctl(id);
		if (User32.GetWindowText(hwnd) != text)
			User32.SetWindowTextW(hwnd, text);
	}

	/// <summary>Move a control.</summary>
	protected void Place(int id, int x, int y, int w, int h)
	{
		User32.SetWindowPos(Ctl(id), 0, x, y, w, h, User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);
	}

	/// <summary>Scale a 96-DPI length to the current DPI.</summary>
	protected int Scale(int value)
	{
		return (int)Math.Round(value * (m_dpi == 0 ? 96 : m_dpi) / 96.0);
	}

	/// <summary>Create a Segoe UI font of the given point size for the current DPI.</summary>
	private nint MakeFont(int points, int weight)
	{
		var height = -(int)Math.Round(points * m_dpi / 72.0);
		return Gdi32.CreateFontW(height, 0, 0, 0, weight, 0, 0, 0, Gdi32.DEFAULT_CHARSET, 0, 0, Gdi32.CLEARTYPE_QUALITY, 0, "Segoe UI");
	}

	/// <summary>Free the fonts.</summary>
	private void DeleteFonts()
	{
		foreach (var font in new[] { m_font, m_bold, m_big })
			if (font != 0)
				Gdi32.DeleteObject(font);

		m_font = m_bold = m_big = 0;
	}
}

/// <summary>Plain-text clipboard access.</summary>
internal static unsafe class Clipboard
{
	/// <summary>The clipboard text, or null if there is none (or the clipboard is busy).</summary>
	public static string? GetText()
	{
		// The clipboard is shared, so it may be briefly unavailable
		if (!User32.OpenClipboard(0))
			return null;

		try
		{
			var mem = User32.GetClipboardData(User32.CF_UNICODETEXT);
			if (mem == 0)
				return null;

			var ptr = Kernel32.GlobalLock(mem);
			if (ptr == 0)
				return null;

			try
			{
				// Bound the read so a huge clipboard doesn't cost anything; codes and links are short
				var text = new string((char*)ptr);
				return text.Length > 512 ? null : text;
			}
			finally
			{
				Kernel32.GlobalUnlock(mem);
			}
		}
		finally
		{
			User32.CloseClipboard();
		}
	}

	/// <summary>Replace the clipboard contents with 'text'.</summary>
	public static void SetText(string text)
	{
		// Retry briefly because another application may be holding the clipboard
		var opened = User32.OpenClipboard(0);
		for (var attempt = 0; attempt != 5 && !opened; ++attempt)
		{
			Thread.Sleep(20);
			opened = User32.OpenClipboard(0);
		}
		if (!opened)
			return;

		try
		{
			// The clipboard takes ownership of the memory on success
			User32.EmptyClipboard();
			var bytes = (nuint)((text.Length + 1) * sizeof(char));
			var mem = Kernel32.GlobalAlloc(Kernel32.GMEM_MOVEABLE, bytes);
			var ptr = (char*)Kernel32.GlobalLock(mem);
			text.AsSpan().CopyTo(new Span<char>(ptr, text.Length));
			ptr[text.Length] = '\0';
			Kernel32.GlobalUnlock(mem);
			if (User32.SetClipboardData(User32.CF_UNICODETEXT, mem) == 0)
				Kernel32.GlobalFree(mem);
		}
		finally
		{
			User32.CloseClipboard();
		}
	}
}
