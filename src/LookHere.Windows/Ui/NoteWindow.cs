using System.Runtime.InteropServices;
using LookHere.Core;
using LookHere.Windows.Native;

namespace LookHere.Windows.Ui;

/// <summary>UI-thread-only, focusable note editor. Unlike pointer overlays, this window owns input until closed.</summary>
internal sealed unsafe partial class NoteWindow : NativeWindow
{
	/// <summary>Editor-only state. Comment boxes are UI, not positions in the submitted image.</summary>
	private sealed class Mark(string type, NotePoint start, bool freehand)
	{
		public string Type { get; } = type;
		public List<NotePoint> Points { get; } = [start];
		public bool Freehand { get; } = freehand;
		public nint Edit { get; set; }
	}

	private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_TAB = 9;
	private const uint WM_CAPTURECHANGED = 0x0215, WM_CHAR = 0x0102;
	private const uint WM_SIZING = 0x0214, WM_WINDOWPOSCHANGED = 0x0047;
	private const uint QuerySelect = User32.WM_APP + 1;
	private const uint WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
	private RECT m_before_resize;
	private const int UndoButton = 6, RedoButton = 7, SendButton = 8, CancelButton = 9;
	private static readonly string[] s_tools = ["select", "comment", "highlight", "arrow", "pen", "rectangle"];
	private readonly FrozenMonitor m_capture;
	private readonly Canvas m_canvas;
	private readonly List<Mark> m_marks = [];
	private readonly List<Change> m_undo = [];
	private readonly Stack<Change> m_redo = [];
	private readonly Action<nint, NoteDocument, bool> m_submit;
	private readonly Action m_closed;
	private readonly float m_scale;
	private readonly nint m_font;
	private Mark? m_drag;
	private int m_tool;
	private int m_hover = -1;
	private bool m_confirm_cancel;
	private bool m_toolbar_bottom;
	private bool m_open;
	private bool m_sending;

	/// <summary>Freeze and open. The submit callback borrows an unselected HBITMAP only until it returns.
	/// Closed runs once when a successfully opened editor is destroyed, including explicit disposal.</summary>
	public NoteWindow(Action<nint, NoteDocument, bool> submit, Action closed)
	{
		// Finish all capture work before creating even a hidden editor HWND.
		m_submit = submit;
		m_closed = closed;
		m_capture = new FrozenMonitor();
		var bounds = m_capture.Display.Bounds;
		m_scale = m_capture.Display.Dpi / 96f;
		try
		{
			// Draw only into a separate canvas. Clip out native EDIT children to avoid flicker.
			m_canvas = new Canvas(bounds.Width, bounds.Height);
			m_font = Gdi32.CreateFontW(-Px(16), 0, 0, 0, Gdi32.FW_NORMAL, 0, 0, 0, Gdi32.DEFAULT_CHARSET, 0, 0, Gdi32.CLEARTYPE_QUALITY, 0, "Segoe UI");
			CreateWindow("LH.Note", User32.WS_EX_TOPMOST | User32.WS_EX_TOOLWINDOW, User32.WS_POPUP | User32.WS_CLIPCHILDREN, "Look Here", bounds, cursor: User32.IDC_CROSS);
			User32.ShowWindow(Handle, User32.SW_SHOW);
			User32.SetForegroundWindow(Handle);
			User32.SetFocus(Handle);
			m_open = true;
		}
		catch
		{
			// Failed construction is reported to the opener, not through the normal close callback.
			Dispose();
			m_canvas?.Dispose();
			Gdi32.DeleteObject(m_font);
			m_capture.Dispose();
			throw;
		}
	}

	/// <inheritdoc/>
	protected override void OnDestroyed()
	{
		// NativeWindow clears Handle before this callback, so repeated disposal cannot repeat the notification.
		if (!m_open)
			return;

		m_open = false;
		m_canvas.Dispose();
		Gdi32.DeleteObject(m_font);
		m_capture.Dispose();
		m_closed();
	}

	/// <inheritdoc/>
	protected override nint WndProc(uint msg, nint wparam, nint lparam)
	{
		// Route editor input only from this window and its own controls.
		switch (msg)
		{
			case User32.WM_PAINT:
			{
				// Recompose from frozen pixels, never from the live desktop.
				var paint = default(PAINTSTRUCT);
				var dc = User32.BeginPaint(Handle, &paint);
				try
				{
					// A nested message loop during submission cannot use the borrowed bitmap.
					if (!m_sending)
						Paint(dc);
				}
				finally
				{
					// Always validate the update region.
					User32.EndPaint(Handle, &paint);
				}
				return 0;
			}
			case User32.WM_ERASEBKGND:
			{
				// The canvas covers every client pixel.
				return 1;
			}
			case User32.WM_LBUTTONDOWN:
			{
				// Begin a new gesture only when no earlier gesture owns capture.
				if (!m_sending && m_drag == null && m_move == null)
					Begin(Mouse(lparam));

				return 0;
			}
			case User32.WM_MOUSEMOVE:
			case User32.WM_LBUTTONUP:
			{
				// Include the release position even if Windows coalesced the last move.
				if (m_move != null)
					Translate(Mouse(lparam), msg == User32.WM_LBUTTONUP);
				else if (m_drag != null)
					Move(Mouse(lparam), msg == User32.WM_LBUTTONUP);
				else if (msg == User32.WM_MOUSEMOVE)
				{
					// Avoid recomposing the frozen monitor for motion within the same button.
					var hover = ButtonAt(Local(Mouse(lparam)));
					if (hover != m_hover)
					{
						// Update the hover hint beside the toolbar.
						m_hover = hover;
						Refresh();
					}
				}

				return 0;
			}
			case WM_CAPTURECHANGED:
			{
				// A stolen capture cannot receive a reliable end point.
				m_drag = null;
				if (m_move != null)
					Translate(m_move.Start, false);

				m_move = null;
				Refresh();
				return 0;
			}
			case QuerySelect:
			{
				// The edit border and scrollbar keep their native hit testing.
				return m_tool == 0 ? 1 : 0;
			}
			case User32.WM_KEYDOWN:
			{
				// Ignore key repeats so holding Esc cannot confirm a discard.
				if (!m_sending && (lparam & (1 << 30)) == 0)
					Key((int)wparam);

				return 0;
			}
			case WM_ENTERSIZEMOVE:
			{
				// Record one change for the native sizing loop, not one per mouse move.
				if (wparam != 0)
					User32.GetWindowRect(wparam, out m_before_resize);

				return 0;
			}
			case WM_EXITSIZEMOVE:
			{
				// Restore dimensions before undoing earlier moves near a monitor edge.
				var before = m_before_resize;
				var mark = m_marks.Find(item => item.Edit == wparam);
				if (wparam != 0 && mark != null && User32.GetWindowRect(wparam, out var after) && !before.Equals(after))
				{
					// Cancelled border drags preserve redo history.
					ClearRedo();
					m_undo.Add(new Change(mark, true, after.Left - before.Left, after.Top - before.Top, after.Width - before.Width, after.Height - before.Height));
					m_confirm_cancel = false;
					Refresh();
				}
				return 0;
			}
			case WM_SIZING:
			{
				// The child forwards its proposed screen rectangle during native border drags.
				var box = (RECT*)lparam;
				var monitor = m_capture.MonitorRect;
				var bar = Toolbar();
				var top = monitor.Y + (m_toolbar_bottom ? 0 : bar.Bottom + Px(4));
				var bottom = monitor.Y + (m_toolbar_bottom ? bar.Top - Px(4) : monitor.Height);
				var left = monitor.X + Px(32);
				var right = monitor.X + monitor.Width;
				var width = Math.Min(Px(120), right - left);
				var height = Math.Min(Px(48), bottom - top);

				// Hold the opposite edge fixed when the drag reaches the minimum usable size.
				var from_left = wparam is 1 or 4 or 7;
				var from_top = wparam is 3 or 4 or 5;
				box->Left = Math.Clamp(box->Left, left, right - width);
				box->Right = Math.Clamp(box->Right, left + width, right);
				box->Top = Math.Clamp(box->Top, top, bottom - height);
				box->Bottom = Math.Clamp(box->Bottom, top + height, bottom);
				if (from_left)
					box->Left = Math.Min(box->Left, box->Right - width);
				else
					box->Right = Math.Max(box->Right, box->Left + width);

				if (from_top)
					box->Top = Math.Min(box->Top, box->Bottom - height);
				else
					box->Bottom = Math.Max(box->Bottom, box->Top + height);

				return 1;
			}
			case User32.WM_COMMAND:
			{
				// Opening an empty comment alone does not discard redo history.
				if (User32.HiWord(wparam) == User32.EN_CHANGE && (m_confirm_cancel || m_redo.Count != 0))
				{
					// A text edit starts a new history branch.
					ClearRedo();
					m_confirm_cancel = false;
					Refresh();
				}
				return 0;
			}
			case User32.WM_CLOSE:
			{
				// Alt+F4 follows the same discard rules as Esc.
				if (!m_sending)
					Key(User32.VK_ESCAPE);

				return 0;
			}
			case User32.WM_DESTROY:
			{
				// Request focus before Windows chooses a replacement. Never activate a recycled handle in another process.
				var hwnd = (nint)m_capture.Foreground.Hwnd;
				if (User32.GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == m_capture.Foreground.Pid)
					User32.SetForegroundWindow(hwnd);

				return 0;
			}
			default:
			{
				// Leave activation, cursor and system handling to Win32.
				return base.WndProc(msg, wparam, lparam);
			}
		}
	}

	/// <summary>Resolve editor shortcuts; native text operations remain with the focused EDIT.</summary>
	private void Key(int key)
	{
		// Esc first finishes a comment or abandons a partial stroke.
		if (key == User32.VK_ESCAPE)
		{
			// The second Esc must be a separate press with no intervening edit.
			if (m_drag != null || m_move != null)
				ReleaseCapture();
			else if (User32.GetFocus() != Handle)
				EndEdit();
			else if ((m_marks.Count == 0 && m_redo.Count == 0) || m_confirm_cancel)
				Dispose();
			else
				m_confirm_cancel = true;

			Refresh();
			return;
		}
		if (m_drag != null || m_move != null)
			return;

		// Use message-time modifier state, not the state at some later dispatch.
		var control = GetKeyState(VK_CONTROL) < 0;
		if (control && key == User32.VK_RETURN)
			Send(GetKeyState(VK_SHIFT) < 0);
		else if (control && (key == 'Y' || key == 'Z' && GetKeyState(VK_SHIFT) < 0))
			Redo();
		else if (control && key == 'Z')
			Undo();
		else if (key is >= '0' and <= '5')
			m_tool = key - '0';
		else if (key == VK_TAB)
		{
			// The pointer no longer targets the same button.
			m_hover = -1;
			m_toolbar_bottom = !m_toolbar_bottom;
		}
		else
			return;

		m_confirm_cancel = false;
		Refresh();
	}

	/// <summary>Convert a client mouse message to physical screen coordinates, including for monitors with negative origins.</summary>
	private NotePoint Mouse(nint data)
	{
		// Mouse capture delivers points outside the monitor while dragging.
		var r = m_capture.MonitorRect;
		return new NotePoint(r.X + Math.Clamp(User32.LoWord(data), 0, r.Width - 1), r.Y + Math.Clamp(User32.HiWord(data), 0, r.Height - 1));
	}

	/// <summary>Handle toolbar clicks or start a mark, locking in Shift at mouse-down.</summary>
	private void Begin(NotePoint point)
	{
		// A click outside an EDIT commits its contents and returns shortcuts to the editor.
		EndEdit();
		m_hover = ButtonAt(Local(point));
		if (m_hover == CancelButton)
		{
			// Share Esc's discard confirmation, including the second click.
			Key(User32.VK_ESCAPE);
			return;
		}
		m_confirm_cancel = false;
		if (m_hover == SendButton)
			Send(GetKeyState(VK_SHIFT) < 0);
		else if (m_hover == UndoButton)
			Undo();
		else if (m_hover == RedoButton)
			Redo();
		else if (m_hover >= 0)
			m_tool = m_hover;
		else if (m_tool == 0)
		{
			// Do not create a mark when the selection misses.
			BeginMove(point);
		}
		else
		{
			// A freehand highlight is still a highlight, not a pen annotation.
			var type = s_tools[m_tool];
			m_drag = new Mark(type, point, type == "pen" || type == "highlight" && GetKeyState(VK_SHIFT) < 0);
			SetCapture(Handle);
		}
		Refresh();
	}

	/// <summary>Extend a freehand path or move the active endpoint; commit only on release.</summary>
	private void Move(NotePoint point, bool finish)
	{
		// Keep the original mouse-down pixel even when a drag reverses direction.
		var mark = m_drag!;
		var points = mark.Points;
		if (!mark.Freehand && points.Count == 2)
			points[1] = point;
		else if (points[^1] != point)
			points.Add(point);

		if (finish)
		{
			// ReleaseCapture synchronously sends WM_CAPTURECHANGED.
			m_drag = null;
			ReleaseCapture();
			if (mark.Type == "comment")
			{
				// A click is text only. Drag from the subject to the desired comment position for a leader.
				var anchor = points[0];
				points.Clear();
				if (Math.Max(Math.Abs(anchor.X - point.X), Math.Abs(anchor.Y - point.Y)) >= Px(4))
					points.Add(anchor);

				if (CreateComment(mark, point))
					Place(mark);
			}
			else if (points.Count >= 2 && (mark.Freehand || points[0] != points[1]))
			{
				// Two highlight points mean opposite rectangle corners; even a fast straight stroke must remain a path.
				if (mark.Freehand && mark.Type == "highlight" && points.Count == 2)
					points.Insert(1, Midpoint(points[0], points[1]));

				Place(mark);
			}
		}
		Refresh();
	}

	/// <summary>Place a multiline native editor at the drop point, keeping it inside the captured monitor.</summary>
	private bool CreateComment(Mark mark, NotePoint point)
	{
		// Keep space for the number badge at the left and the current toolbar at the top or bottom.
		const uint ES_MULTILINE = 4, ES_AUTOVSCROLL = 0x40, ES_WANTRETURN = 0x1000, WS_VSCROLL = 0x00200000;
		const uint WS_THICKFRAME = 0x00040000;
		var style = User32.WS_CHILD | User32.WS_VISIBLE | WS_THICKFRAME | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN | WS_VSCROLL;
		var position = Local(point);
		var bar = Toolbar();
		var top = m_toolbar_bottom ? 0 : bar.Bottom + Px(4);
		var bottom = m_toolbar_bottom ? bar.Top - Px(4) : m_canvas.Height;
		var width = Math.Min(Px(310), m_canvas.Width - Px(32));
		var height = Math.Min(Px(96), bottom - top);
		var x = (int)position.X;
		var y = (int)position.Y;
		if (mark.Points.Count != 0)
		{
			// Extend the box away from the subject rather than hiding the anchor after a short drag left or up.
			var anchor = Local(mark.Points[0]);
			if (position.X < anchor.X)
				x -= width;

			if (position.Y < anchor.Y)
				y -= height;
		}
		x = Math.Clamp(x, Px(32), m_canvas.Width - width);
		y = Math.Clamp(y, top, bottom - height);
		mark.Edit = User32.CreateWindowExW(0, "EDIT", "", style, x, y, width, height, Handle, 0, Kernel32.GetModuleHandleW(null), 0);
		if (mark.Edit == 0 || SetWindowSubclass(mark.Edit, &EditProc, 1, Handle) == 0)
		{
			// Do not leave a child that cannot route the send or escape shortcuts.
			if (mark.Edit != 0)
				User32.DestroyWindow(mark.Edit);

			User32.MessageBoxW(Handle, "Unable to create a comment box.", "Look Here", User32.MB_ICONERROR);
			return false;
		}

		// Zero requests the native control's maximum instead of its short default text limit.
		User32.SendMessageW(mark.Edit, User32.EM_LIMITTEXT, 0, 0);
		User32.SendMessageW(mark.Edit, User32.WM_SETFONT, m_font, 1);
		User32.SetFocus(mark.Edit);
		return true;
	}

	/// <summary>Route sizing and editor shortcuts while leaving text input and border dragging to Windows.</summary>
	[UnmanagedCallersOnly]
	private static nint EditProc(nint hwnd, uint msg, nint key, nint data, nuint id, nint parent)
	{
		// Pass client clicks through to the same-thread editor only when moving comments.
		if (msg == User32.WM_NCHITTEST && User32.SendMessageW(parent, QuerySelect, 0, 0) != 0)
		{
			// HTTRANSPARENT lets the parent start a drag instead of selecting text.
			var hit = DefSubclassProc(hwnd, msg, key, data);
			return hit == 1 ? -1 : hit;
		}

		// Let the editor constrain the proposed rectangle and repaint leaders after the actual move.
		if (msg is WM_ENTERSIZEMOVE or WM_EXITSIZEMOVE)
			User32.SendMessageW(parent, msg, hwnd, 0);

		if (msg == WM_SIZING)
			return User32.SendMessageW(parent, msg, key, data);

		if (msg == WM_WINDOWPOSCHANGED)
			User32.InvalidateRect(parent, null, false);

		// The parent can destroy this child synchronously, so no child access follows the send.
		if (msg == User32.WM_KEYDOWN && (key == User32.VK_ESCAPE || key == User32.VK_RETURN && GetKeyState(VK_CONTROL) < 0))
			return User32.SendMessageW(parent, msg, key, data);

		// TranslateMessage may already have queued the character belonging to the shortcut.
		if (msg == WM_CHAR && (key == User32.VK_ESCAPE || key == '\n'))
			return 0;

		return DefSubclassProc(hwnd, msg, key, data);
	}

	/// <summary>Finish text input, removing unused comment controls so they consume no mark number.</summary>
	private void EndEdit()
	{
		// Native controls retain nonempty comments for later edits and scrolling.
		User32.SetFocus(Handle);
		for (var i = m_marks.Count; i != 0; --i)
		{
			// An empty box can also have lost focus directly to another EDIT.
			var edit = m_marks[i - 1].Edit;
			if (edit != 0 && User32.GetWindowTextLengthW(edit) == 0)
			{
				// Remove the mark together with its native child.
				var empty = m_marks[i - 1];
				m_undo.RemoveAll(change => change.Mark == empty);
				User32.DestroyWindow(edit);
				m_marks.RemoveAt(i - 1);
			}
		}
	}

	/// <summary>Register a newly placed mark and its undo entry.</summary>
	private void Place(Mark mark)
	{
		// An empty comment is provisional until its first text change.
		if (mark.Edit == 0)
			ClearRedo();

		m_marks.Add(mark);
		m_undo.Add(new Change(mark));
	}

	/// <summary>Reverse one drag or hide the last placement without losing its native text.</summary>
	private void Undo()
	{
		// Remove empty controls before consulting the history.
		EndEdit();
		if (m_undo.Count == 0)
			return;

		var change = m_undo[^1];
		m_undo.RemoveAt(m_undo.Count - 1);
		if (change.Placement)
		{
			// Placements are undone in reverse drawing order.
			m_marks.Remove(change.Mark);
			if (change.Mark.Edit != 0)
				User32.ShowWindow(change.Mark.Edit, User32.SW_HIDE);
		}
		else
			Shift(change.Mark, change.Box, -change.X, -change.Y, -change.Width, -change.Height);

		m_redo.Push(change);
	}

	/// <summary>Restore the most recently undone mark in its original position.</summary>
	private void Redo()
	{
		// Keep keyboard focus on the editor so repeated redo shortcuts work.
		EndEdit();
		if (!m_redo.TryPop(out var change))
			return;

		if (change.Placement)
		{
			// A hidden control retains its dimensions and text selection.
			m_marks.Add(change.Mark);
			if (change.Mark.Edit != 0)
				User32.ShowWindow(change.Mark.Edit, User32.SW_SHOWNOACTIVATE);
		}
		else
			Shift(change.Mark, change.Box, change.X, change.Y, change.Width, change.Height);

		m_undo.Add(change);
	}

	/// <summary>Release hidden comment controls when an edit replaces the undone marks.</summary>
	private void ClearRedo()
	{
		// The parent owns any controls still present when the editor closes.
		while (m_redo.TryPop(out var change))
		{
			// A move does not own the control it references.
			if (change.Placement && change.Mark.Edit != 0)
				User32.DestroyWindow(change.Mark.Edit);
		}
	}

	/// <summary>Submit only completed geometry and text. No annotations are ever written to the clean image.</summary>
	private void Send(bool text_only)
	{
		// A comment still being typed is part of the submission.
		EndEdit();
		if (m_marks.Count == 0)
			return;

		m_sending = true;
		try
		{
			// A comment without a leader says nothing about its box position.
			var marks = m_marks.Select(ToNote).ToArray();
			m_capture.Submit(m_submit, marks, text_only || marks.All(m => m.Points.Length == 0));
		}
		catch (Exception ex)
		{
			// Keep the draft if storage failed; never propagate exceptions through a native callback.
			m_sending = false;
			Refresh();
			User32.MessageBoxW(Handle, ex.Message, "Look Here — unable to send", User32.MB_ICONERROR);
			return;
		}
		Dispose();
	}

	/// <summary>Resolve the target against the frozen z-order, not whatever is under the editor now.</summary>
	private NoteMark ToNote(Mark mark)
	{
		// The arrow tip, rectangle centre, comment anchor or middle stroke sample identifies the subject.
		var points = mark.Points.ToArray();
		NoteTarget? target = null;
		if (points.Length != 0)
		{
			// Pick an actual path sample rather than the centre of a possibly hollow stroke.
			var subject = mark.Freehand ? points[points.Length / 2] : mark.Type == "arrow" ? points[^1] : Midpoint(points[0], points[^1]);
			target = m_capture.WindowAt(subject);
		}

		// Read the current text even if the user revisited an earlier comment.
		var text = mark.Edit == 0 ? "" : FrozenMonitor.FullText(mark.Edit);
		return new NoteMark(mark.Type, points, text, target);
	}

	/// <summary>Midpoint in physical screen pixels.</summary>
	private static NotePoint Midpoint(NotePoint a, NotePoint b)
	{
		// Round toward the smaller coordinate even on monitors left of the primary.
		return new NotePoint((a.X + b.X) >> 1, (a.Y + b.Y) >> 1);
	}

	/// <summary>Coalesce updates into the next paint, unless the action closed the editor.</summary>
	private void Refresh()
	{
		// InvalidateRect with a null handle would repaint the entire desktop.
		if (Handle != 0)
			User32.InvalidateRect(Handle, null, false);
	}

	[LibraryImport("user32.dll")]
	private static partial short GetKeyState(int key);

	[LibraryImport("user32.dll")]
	private static partial nint SetCapture(nint hwnd);

	[LibraryImport("user32.dll")]
	private static partial int ReleaseCapture();

	[LibraryImport("comctl32.dll")]
	private static partial int SetWindowSubclass(nint hwnd, delegate* unmanaged<nint, uint, nint, nint, nuint, nint, nint> callback, nuint id, nint data);

	[LibraryImport("comctl32.dll")]
	private static partial nint DefSubclassProc(nint hwnd, uint msg, nint wparam, nint lparam);
}
