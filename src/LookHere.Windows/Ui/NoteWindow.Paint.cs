using LookHere.Core;
using LookHere.Windows.Native;

namespace LookHere.Windows.Ui;

/// <summary>Editor composition. Only decorations scale with DPI; the desktop stays at 1:1.</summary>
internal sealed partial class NoteWindow
{
	private const uint Ink = 0xFFFF405E, Yellow = 0x78FFDC19, Accent = 0xFF63E3D3, Panel = 0xFF142031;
	private static readonly string[] s_buttons = ["Select (1) · Drag a mark, comment or anchor", "Comment (2) · Drag to anchor", "Highlight (3) · Shift: freehand", "Arrow (4)", "Pen (5)", "Rectangle (6)", "Undo (Ctrl+Z)", "Redo (Ctrl+Y)", "Send (Ctrl+Enter) · Shift: text only", "Cancel (Esc)"];

	/// <summary>Convert an editor measurement at 96 DPI to monitor pixels.</summary>
	private int Px(int size)
	{
		// Round once at the layout boundary.
		return (int)MathF.Round(size * m_scale);
	}

	/// <summary>Map a physical screen pixel to the origin of the captured monitor.</summary>
	private PointF Local(NotePoint point)
	{
		// Do not rescale coordinates obtained from the desktop.
		return new PointF(point.X - m_capture.MonitorRect.X, point.Y - m_capture.MonitorRect.Y);
	}

	/// <summary>Fit the toolbar on narrow portrait displays.</summary>
	private int ButtonWidth()
	{
		// Send spans two columns for its label and return arrow.
		return Math.Min(Px(46), m_canvas.Width / (s_buttons.Length + 1));
	}

	/// <summary>Toolbar bounds in editor pixels. Tab moves the bar out of the way.</summary>
	private RECT Toolbar()
	{
		// Keep drawing and input on the same integer grid.
		var width = ButtonWidth() * (s_buttons.Length + 1);
		var left = (m_canvas.Width - width) / 2;
		var top = m_toolbar_bottom ? m_canvas.Height - Px(54) : Px(10);
		return new RECT(left, top, left + width, top + Px(44));
	}

	/// <summary>Return the button under a client point, including both halves of Send.</summary>
	private int ButtonAt(PointF point)
	{
		// Hover and click must agree after moving the bar with Tab.
		var bar = Toolbar();
		if (!bar.Contains((int)point.X, (int)point.Y))
			return -1;

		var column = ((int)point.X - bar.Left) / ButtonWidth();
		return column > SendButton ? column - 1 : column;
	}

	/// <summary>Compose the editor in memory and present the result in one copy.</summary>
	private void Paint(nint dc)
	{
		// Clip the foreground rectangle to the captured monitor before shading the four surrounding strips.
		m_capture.CopyTo(m_canvas);
		var r = m_capture.Foreground.Bounds;
		var origin = Local(new NotePoint(r.X, r.Y));
		var w = m_canvas.Width;
		var h = m_canvas.Height;
		var left = Math.Clamp(origin.X, 0, w);
		var right = Math.Clamp(origin.X + r.Width, 0, w);
		var top = Math.Clamp(origin.Y, 0, h);
		var bottom = Math.Clamp(origin.Y + r.Height, 0, h);
		Dim(0, 0, w, top);
		Dim(0, bottom, w, h);
		Dim(0, top, left, bottom);
		Dim(right, top, w, bottom);

		// The temporary stroke has the next number until it is committed or abandoned.
		for (var i = 0; i != m_marks.Count; ++i)
			DrawMark(m_marks[i], i + 1);

		if (m_drag != null)
			DrawMark(m_drag, m_marks.Count + 1);

		DrawToolbar();
		FrozenMonitor.Present(m_canvas, dc);
	}

	/// <summary>Dim a nonempty strip outside the focused window.</summary>
	private void Dim(float left, float top, float right, float bottom)
	{
		// Empty strips are common when the foreground window is maximised.
		if (right > left && bottom > top)
			m_canvas.FillPolygon([new(left, top), new(right, top), new(right, bottom), new(left, bottom)], 0x46000000);
	}

	/// <summary>Draw a mark or gesture preview and its editor-only number.</summary>
	private void DrawMark(Mark mark, int number)
	{
		// Comment text is rendered by the native control, so only its leader and badge need painting.
		if (mark.Edit != 0)
		{
			// Follow the native child as its borders move, without changing the subject anchor.
			if (!User32.GetWindowRect(mark.Edit, out var box))
				return;

			var origin = Local(new NotePoint(box.Left, box.Top));
			if (mark.Points.Count != 0)
				Leader(Local(mark.Points[0]), new PointF(origin.X + box.Width / 2, origin.Y + box.Height / 2));

			Badge(new PointF(origin.X - Px(16), origin.Y + Px(14)), number);
			return;
		}

		// Geometry remains in physical pixels, including during a live drag.
		var a = Local(mark.Points[0]);
		var b = Local(mark.Points[^1]);
		if (mark.Freehand)
		{
			// A translucent broad stroke distinguishes a highlighter path from a pen.
			var highlighter = mark.Type == "highlight";
			var path = new PointF[mark.Points.Count];
			for (var i = 0; i != path.Length; ++i)
				path[i] = Local(mark.Points[i]);

			m_canvas.DrawLines(path, highlighter ? Yellow : Ink, Px(highlighter ? 20 : 3));
		}
		else if (mark.Type == "comment")
		{
			// During dragging, preview the anchor and the direction of the leader.
			Leader(a, b);
		}
		else if (mark.Type == "arrow")
		{
			// Draw an arrowhead at the release point, including for reverse-direction drags.
			var dx = b.X - a.X;
			var dy = b.Y - a.Y;
			var length = MathF.Sqrt(dx * dx + dy * dy);
			if (length > 0)
			{
				// Shorten the head for arrows shorter than a normal head.
				var scale = Math.Min(1f, Px(17) / length);
				dx *= scale;
				dy *= scale;
				m_canvas.DrawLines([a, b], Ink, Px(3));
				m_canvas.FillPolygon([b, new(b.X - dx + dy * .45f, b.Y - dy - dx * .45f), new(b.X - dx - dy * .45f, b.Y - dy + dx * .45f)], Ink);
			}
		}
		else
		{
			// Preserve drag direction in the document while drawing a closed box in either direction.
			ReadOnlySpan<PointF> corners = [a, new(b.X, a.Y), b, new(a.X, b.Y)];
			if (mark.Type == "highlight")
				m_canvas.FillPolygon(corners, Yellow);

			m_canvas.DrawPolygon(corners, mark.Type == "highlight" ? 0xFFFFBF00 : Ink, Px(2));
		}
		Badge(new PointF(a.X - Px(14), a.Y - Px(14)), number);
	}

	/// <summary>Show the exact pixel referenced by a comment.</summary>
	private void Leader(PointF anchor, PointF end)
	{
		// A dark outline keeps the line visible over light windows.
		m_canvas.DrawLines([anchor, end], Panel, Px(4));
		m_canvas.DrawLines([anchor, end], Accent, Px(2));
		m_canvas.FillCircle(anchor.X, anchor.Y, Px(5), Accent);
		m_canvas.DrawCircle(anchor.X, anchor.Y, Px(5), Panel, Px(2));
	}

	/// <summary>Keep each mark's number visible at monitor edges.</summary>
	private void Badge(PointF at, int number)
	{
		// Grow the badge for multi-digit labels.
		var font = Font.Get("Segoe UI", Px(13), true);
		var text = number.ToString();
		var size = m_canvas.MeasureText(text, font);
		var radius = Math.Max(Px(11), size.Width / 2 + Px(3));
		var x = Math.Clamp(at.X, radius + 1, m_canvas.Width - radius - 1);
		var y = Math.Clamp(at.Y, radius + 1, m_canvas.Height - radius - 1);
		m_canvas.FillCircle(x, y, radius, Panel);
		m_canvas.DrawCircle(x, y, radius, Accent, Px(1));
		m_canvas.DrawText(text, font, x - size.Width / 2, y - size.Height / 2, 0xFFFFFFFF);
	}

	/// <summary>Draw each icon on a centred 24-unit grid without requiring a symbol font.</summary>
	private void DrawIcon(int button, float x, float y, uint colour)
	{
		// Scale strokes with geometry so the outlines stay distinct at fractional DPI.
		var scale = Math.Min(m_scale, (ButtonWidth() - Px(8)) / 24f);
		var stroke = 2 * scale;

		// Convert a design point to canvas pixels.
		PointF P(int u, int v)
		{
			// Keep the same optical centre for all tools.
			return new PointF(x + (button == RedoButton ? 12 - u : u - 12) * scale, y + (v - 12) * scale);
		}
		switch (button)
		{
			case 0:
			{
				// Pointer silhouette.
				m_canvas.FillPolygon([P(4, 2), P(21, 14), P(13, 14), P(17, 21), P(13, 23), P(9, 15), P(4, 20)], colour);
				break;
			}
			case 1:
			{
				// Speech bubble with a text line.
				m_canvas.DrawPolygon([P(2, 4), P(22, 4), P(22, 17), P(11, 17), P(5, 22), P(5, 17), P(2, 17)], colour, stroke);
				m_canvas.DrawLines([P(7, 10), P(17, 10)], colour, stroke);
				break;
			}
			case 2:
			{
				// Chisel nib and yellow swatch.
				m_canvas.DrawPolygon([P(5, 13), P(16, 2), P(22, 8), P(11, 19)], colour, stroke);
				m_canvas.FillPolygon([P(6, 14), P(2, 18), P(9, 18)], colour);
				m_canvas.DrawLines([P(2, 22), P(14, 22)], 0xFFFFDC19, 3 * scale);
				break;
			}
			case 3:
			{
				// Diagonal arrow with an open head.
				m_canvas.DrawLines([P(4, 20), P(20, 4)], colour, stroke);
				m_canvas.DrawLines([P(9, 4), P(20, 4), P(20, 15)], colour, stroke);
				break;
			}
			case 4:
			{
				// Pointed pen with a separate cap.
				m_canvas.DrawPolygon([P(3, 21), P(4, 16), P(17, 3), P(21, 7), P(8, 20)], colour, stroke);
				m_canvas.DrawLines([P(14, 6), P(18, 10)], colour, stroke);
				break;
			}
			case 5:
			{
				// Match the unfilled rectangle annotation.
				m_canvas.DrawPolygon([P(2, 5), P(22, 5), P(22, 19), P(2, 19)], colour, stroke);
				break;
			}
			case UndoButton:
			case RedoButton:
			{
				// Mirror the undo arrow for redo.
				m_canvas.DrawLines([P(9, 3), P(3, 9), P(9, 15)], colour, stroke);
				m_canvas.DrawLines([P(3, 9), P(15, 9), P(19, 11), P(21, 15), P(21, 20)], colour, stroke);
				break;
			}
			case SendButton:
			{
				// Return key with the horizontal stroke pointing left.
				m_canvas.DrawLines([P(21, 5), P(21, 14), P(3, 14)], colour, stroke);
				m_canvas.DrawLines([P(9, 8), P(3, 14), P(9, 20)], colour, stroke);
				break;
			}
			case CancelButton:
			{
				// Close without sending.
				m_canvas.DrawLines([P(5, 5), P(19, 19)], colour, stroke);
				m_canvas.DrawLines([P(5, 19), P(19, 5)], colour, stroke);
				break;
			}
			default: throw new ArgumentOutOfRangeException(nameof(button));
		}
	}

	/// <summary>Draw tool icons, current selection and gesture help without covering the target permanently.</summary>
	private void DrawToolbar()
	{
		// Keep the active tool distinct from the hovered action.
		var bar = Toolbar();
		var width = ButtonWidth();
		m_canvas.RoundRect(new RectF(bar.Left, bar.Top, bar.Width, bar.Height), Px(9), Panel, 0xFF607287, 1);
		for (var i = 0; i != s_buttons.Length; ++i)
		{
			// Use a contrasting foreground on the selected background.
			var x = bar.Left + width * (i > SendButton ? i + 1 : i);
			var button_width = i == SendButton ? 2 * width : width;
			if (i == m_tool || i == m_hover || i == SendButton)
				m_canvas.RoundRect(new RectF(x + Px(4), bar.Top + Px(4), button_width - Px(8), Px(36)), Px(6), i == m_tool ? Accent : i == m_hover ? 0xFF34485F : 0xFF215452, 0, 0);

			// Keep the primary action labelled alongside its Enter glyph.
			if (i == SendButton)
			{
				// Centre the pair as a unit, including the gap between text and icon.
				var font = Font.Get("Segoe UI", Math.Min(Px(15), width / 3f), true);
				var size = m_canvas.MeasureText("Send", font);
				var left = x + width - (size.Width + Px(28)) / 2;
				m_canvas.DrawText("Send", font, left, bar.Top + Px(22) - size.Height / 2, 0xFFFFFFFF);
				DrawIcon(i, left + size.Width + Px(16), bar.Top + Px(22), 0xFFFFFFFF);
				continue;
			}
			var disabled = (i == UndoButton && m_undo.Count == 0) || (i == RedoButton && m_redo.Count == 0);
			DrawIcon(i, x + width / 2f, bar.Top + Px(22), disabled ? 0xFF8191A4 : i == m_tool ? Panel : 0xFFFFFFFF);
		}

		// Temporary messages sit beside the single row, never over the controls.
		var hint = m_confirm_cancel ? "Click Cancel or press Esc again to discard" :
			m_hover >= 0 ? s_buttons[m_hover] :
			m_capture.Foreground.Exe.Length == 0 ? "Limited access: application path unavailable" : "";
		if (hint.Length == 0)
			return;

		var small = Font.Get("Segoe UI", Px(13));
		var extent = m_canvas.MeasureText(hint, small);
		var hint_x = bar.Right + Px(6);
		var hint_y = bar.Top + Px(22);
		if (hint_x + extent.Width + Px(16) > m_canvas.Width)
		{
			// On portrait monitors reserve the opposite edge only for essential warnings.
			if (!m_confirm_cancel && m_hover >= 0)
				return;

			hint_x = (int)(m_canvas.Width - extent.Width) / 2 - Px(8);
			hint_y = m_canvas.Height - hint_y;
		}
		m_canvas.RoundRect(new RectF(hint_x, hint_y - Px(14), extent.Width + Px(16), Px(28)), Px(6), Panel, 0, 0);
		m_canvas.DrawText(hint, small, hint_x + Px(8), hint_y - extent.Height / 2, m_confirm_cancel ? 0xFFFFBB63 : 0xFFC5DBEC);
	}
}
