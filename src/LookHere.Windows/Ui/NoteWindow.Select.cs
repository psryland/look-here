using System.Numerics;
using LookHere.Core;
using LookHere.Windows.Native;

namespace LookHere.Windows.Ui;

/// <summary>Move annotations in physical screen pixels without changing their drawing order.</summary>
internal sealed partial class NoteWindow
{
	// A zero displacement records placement. Clicks without movement never enter the history.
	private sealed record Change(Mark Mark, bool Box = false, int X = 0, int Y = 0, int Width = 0, int Height = 0)
	{
		public bool Placement => X == 0 && Y == 0 && Width == 0 && Height == 0;
	}

	/// <summary>Track displacement relative to mouse-down, so reversing at an edge does not cause drift.</summary>
	private sealed record Drag(Mark Mark, bool Box, NotePoint Start, RECT Limits)
	{
		public int X;
		public int Y;
	}

	private Drag? m_move;

	/// <summary>Prefer native comment boxes, then the last painted mark under the pointer.</summary>
	private void BeginMove(NotePoint point)
	{
		// Comment controls are above all painted strokes. Move the box independently of its anchor.
		var monitor = m_capture.MonitorRect;
		for (var i = m_marks.Count - 1; i >= 0; --i)
		{
			// Retain space for the number to the left of the box.
			var mark = m_marks[i];
			if (mark.Edit == 0 || !User32.GetWindowRect(mark.Edit, out var box) || !box.Contains(point.X, point.Y))
				continue;

			// Tab can move the toolbar over an existing comment. Allow it to move out without jumping on mouse-down.
			var bar = Toolbar();
			var top = monitor.Y + (m_toolbar_bottom ? 0 : bar.Bottom + Px(4));
			var bottom = monitor.Y + (m_toolbar_bottom ? bar.Top - Px(4) : monitor.Height);
			var limits = new RECT(monitor.X + Px(32) - box.Left, Math.Min(0, top - box.Top), monitor.X + monitor.Width - box.Right, Math.Max(0, bottom - box.Bottom));
			m_move = new Drag(mark, true, point, limits);
			SetCapture(Handle);
			return;
		}

		// Clamp the whole shape rather than clipping individual vertices at the screen edge.
		for (var i = m_marks.Count - 1; i >= 0; --i)
		{
			// An unanchored comment has no geometry outside its native box.
			var mark = m_marks[i];
			if (mark.Points.Count == 0 || !Hit(mark, point))
				continue;

			var points = mark.Points;
			var limits = new RECT(monitor.X - points.Min(p => p.X), monitor.Y - points.Min(p => p.Y),
				monitor.X + monitor.Width - 1 - points.Max(p => p.X), monitor.Y + monitor.Height - 1 - points.Max(p => p.Y));
			m_move = new Drag(mark, false, point, limits);
			SetCapture(Handle);
			return;
		}
	}

	/// <summary>Hit test a filled region, outline, stroke or comment anchor.</summary>
	private bool Hit(Mark mark, NotePoint point)
	{
		// Allow a few pixels of pointing error on thin strokes.
		var points = mark.Points;
		var a = points[0];
		var b = points[^1];
		var tolerance = Px(6);
		if (mark.Type == "comment")
			return Vector2.Distance(new(point.X, point.Y), new(a.X, a.Y)) <= Px(9);

		if (!mark.Freehand && mark.Type != "arrow")
		{
			// Leave the hollow centre of a rectangle available to marks underneath.
			var dx = Math.Min(point.X - Math.Min(a.X, b.X), Math.Max(a.X, b.X) - point.X);
			var dy = Math.Min(point.Y - Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y) - point.Y);
			return Math.Min(dx, dy) >= -tolerance && (mark.Type == "highlight" || Math.Min(dx, dy) <= tolerance);
		}

		// Project onto each finite segment, including sparse samples from fast pen movement.
		var radius = mark.Type == "highlight" ? Px(12) : tolerance;
		for (var i = 1; i < points.Count; ++i)
		{
			// A repeated sample is a single point, not a direction.
			var start = points[i - 1];
			var line = new Vector2(points[i].X - start.X, points[i].Y - start.Y);
			var offset = new Vector2(point.X - start.X, point.Y - start.Y);
			var t = line == Vector2.Zero ? 0 : Math.Clamp(Vector2.Dot(offset, line) / line.LengthSquared(), 0, 1);
			if ((offset - line * t).LengthSquared() <= radius * radius)
				return true;
		}
		return false;
	}

	/// <summary>Preview a constrained translation and record one change on release.</summary>
	private void Translate(NotePoint point, bool finish)
	{
		// Apply only the difference from the previous preview.
		var drag = m_move!;
		var x = Math.Clamp(point.X - drag.Start.X, drag.Limits.Left, drag.Limits.Right);
		var y = Math.Clamp(point.Y - drag.Start.Y, drag.Limits.Top, drag.Limits.Bottom);
		Shift(drag.Mark, drag.Box, x - drag.X, y - drag.Y);
		drag.X = x;
		drag.Y = y;
		if (finish)
		{
			// Clear the preview before synchronous capture loss can roll it back.
			m_move = null;
			ReleaseCapture();
			if (x != 0 || y != 0)
			{
				// A simple click preserves the redo stack.
				ClearRedo();
				m_undo.Add(new Change(drag.Mark, drag.Box, x, y));
			}
		}
		Refresh();
	}

	/// <summary>Apply a relative move to either the native box or the submitted points.</summary>
	private void Shift(Mark mark, bool box, int dx, int dy, int dw = 0, int dh = 0)
	{
		// SetWindowPos expects parent coordinates for a child window.
		if (box)
		{
			// Preserve focus and the order of overlapping comments.
			User32.GetWindowRect(mark.Edit, out var bounds);
			var monitor = m_capture.MonitorRect;
			User32.SetWindowPos(mark.Edit, 0, bounds.Left - monitor.X + dx, bounds.Top - monitor.Y + dy, bounds.Width + dw, bounds.Height + dh, User32.SWP_NOZORDER | User32.SWP_NOACTIVATE);
			return;
		}

		// Move every vertex equally to preserve freehand shape and arrow direction.
		for (var i = 0; i != mark.Points.Count; ++i)
		{
			// Submission resolves the target from these translated screen coordinates.
			var p = mark.Points[i];
			mark.Points[i] = new NotePoint(p.X + dx, p.Y + dy);
		}
	}
}
