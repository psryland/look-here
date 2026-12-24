using System.Text.Json.Serialization;

namespace LookHere.Core;

/// <summary>A physical screen pixel, including negative coordinates on secondary monitors.</summary>
public readonly record struct NotePoint(int X, int Y);

/// <summary>A screen rectangle with exclusive right and bottom edges, in physical pixels.</summary>
public readonly record struct NoteRect(int X, int Y, int Width, int Height)
{
	/// <summary>Map a screen position to pixels in this scaled view.</summary>
	public NotePoint ToImage(NotePoint screen, double scale)
	{
		// Translate in screen space before applying the image budget.
		return new((int)Math.Round((screen.X - X) * scale), (int)Math.Round((screen.Y - Y) * scale));
	}

	/// <summary>Map a view pixel back to the nearest physical screen position.</summary>
	public NotePoint ToScreen(NotePoint pixel, double scale)
	{
		// The inverse is approximate when downsampling has merged several pixels.
		return new(X + (int)Math.Round(pixel.X / scale), Y + (int)Math.Round(pixel.Y / scale));
	}
}

/// <summary>Window identity and placement at capture time.</summary>
public sealed record NoteTarget(long Hwnd, int Pid, string Exe, string Title, string ClassName, NoteRect Bounds, int Dpi);

/// <summary>Ordered corners, arrow endpoints, stroke samples or a single optional comment anchor. The text box itself is not a target.</summary>
public sealed record NoteMark(string Type, NotePoint[] Points, string Text, NoteTarget? Window);

/// <summary>One frozen monitor and its annotations in drawing order.</summary>
public sealed record NoteDocument(NoteRect Monitor, NoteTarget Foreground, NoteMark[] Marks);

/// <summary>One-based annotation with original bounds and a compact path for the prompt.</summary>
public sealed record SavedMark(int Number, string Type, NotePoint[] Points, string Text, NoteTarget? Window, NoteRect? Bounds);

/// <summary>Metadata in notes.json. Without an anchor the default on-demand view covers the monitor.</summary>
public sealed record NoteSubmission(NoteRect Monitor, NoteTarget Foreground, SavedMark[] Marks, NoteRect Focus, double Scale)
{
	/// <summary>Compute the default view before reducing the stroke samples, preserving the full extent of every mark.</summary>
	public static NoteSubmission Create(NoteDocument document, int long_edge, int min_width, int min_height)
	{
		// Keep empty anchors in the numbering but exclude them from the image.
		var marks = document.Marks.Select((mark, index) => new SavedMark(index + 1, mark.Type, Simplify(mark), mark.Text, mark.Window, Bounds(mark.Points))).ToArray();
		var bounds = Bounds(document.Marks.SelectMany(mark => mark.Points));
		var focus = bounds is NoteRect area ? Expand(area, document.Monitor, min_width, min_height) : document.Monitor;
		var scale = Math.Min(1, (double)long_edge / Math.Max(focus.Width, focus.Height));
		return new(document.Monitor, document.Foreground, marks, focus, scale);
	}

	/// <summary>Resolve either an explicit screen rectangle or a one-based mark to a non-empty region on the captured monitor.</summary>
	public NoteRect Region(NoteRect? rect, int? mark)
	{
		// A close-up needs only the mark margin, not the default view's minimum size.
		if (mark is int number)
		{
			// An unanchored comment has no location on the screen.
			if (rect != null || number <= 0 || number > Marks.Length || Marks[number - 1].Bounds is not NoteRect bounds)
				throw new ArgumentException("Specify one valid, anchored mark or a screen rectangle.");

			return Expand(bounds, Monitor, 1, 1);
		}

		// Use wide arithmetic for untrusted screen coordinates supplied over the pipe.
		var request = rect ?? Focus;
		var x = Math.Max(request.X, Monitor.X);
		var y = Math.Max(request.Y, Monitor.Y);
		var right = Math.Min((long)request.X + request.Width, (long)Monitor.X + Monitor.Width);
		var bottom = Math.Min((long)request.Y + request.Height, (long)Monitor.Y + Monitor.Height);
		if (right <= x || bottom <= y)
			throw new ArgumentException("The crop must overlap the captured monitor.");

		return new(x, y, (int)(right - x), (int)(bottom - y));
	}

	/// <summary>Include both endpoints, even for a single pixel or a horizontal stroke.</summary>
	private static NoteRect? Bounds(IEnumerable<NotePoint> points)
	{
		// Points come from the frozen monitor and fit within its pixel dimensions.
		var left = int.MaxValue;
		var top = int.MaxValue;
		var right = int.MinValue;
		var bottom = int.MinValue;
		foreach (var point in points)
		{
			// Direction matters to arrows but not to their bounds.
			left = Math.Min(left, point.X);
			top = Math.Min(top, point.Y);
			right = Math.Max(right, point.X);
			bottom = Math.Max(bottom, point.Y);
		}
		return right < left ? null : new(left, top, right - left + 1, bottom - top + 1);
	}

	/// <summary>Add context around a mark or group, shifting the minimum view inward at monitor edges.</summary>
	private static NoteRect Expand(NoteRect area, NoteRect monitor, int min_width, int min_height)
	{
		// Pad each axis independently, keeping the view inside the original capture.
		var (x, width) = Axis(area.X, area.Width, monitor.X, monitor.Width, min_width);
		var (y, height) = Axis(area.Y, area.Height, monitor.Y, monitor.Height, min_height);
		return new(x, y, width, height);

		// Size and centre a single axis in physical pixels.
		static (int, int) Axis(int start, int length, int origin, int extent, int minimum)
		{
			// Round the 10% margin outwards so the requested context is never shortened by truncation.
			var padding = Math.Max(48, (length + 9) / 10);
			var size = Math.Min(extent, Math.Max(minimum, length + 2 * padding));
			return (Math.Clamp(start - (size - length) / 2, origin, origin + extent - size), size);
		}
	}

	/// <summary>Keep endpoints and the most significant bends, with at most 32 points per prompt stroke.</summary>
	private static NotePoint[] Simplify(NoteMark mark)
	{
		// Two-point marks already encode exact geometry, including the direction of arrows.
		var points = mark.Points;
		if (points.Length <= 2)
			return points;

		// Split the least accurate segment first until every sample is within two pixels or the prompt budget is spent.
		var segments = new PriorityQueue<(int Start, int Bend, int End), double>();
		var keep = new SortedSet<int> { 0, points.Length - 1 };
		Measure(0, points.Length - 1);
		while (keep.Count < 32 && segments.TryDequeue(out var segment, out _))
		{
			// Both new segments inherit the bend as an endpoint.
			keep.Add(segment.Bend);
			Measure(segment.Start, segment.Bend);
			Measure(segment.Bend, segment.End);
		}

		// Two highlight points mean a box, so retain a third sample even on a straight freehand stroke.
		if (mark.Type == "highlight" && keep.Count == 2)
			keep.Add(points.Length / 2);

		return keep.Select(i => points[i]).ToArray();

		// Queue the sample furthest from this finite line segment, including paths that turn back on themselves.
		void Measure(int start, int end)
		{
			// A closed stroke has coincident endpoints; measure from that single pixel first.
			var a = points[start];
			double dx = points[end].X - a.X, dy = points[end].Y - a.Y;
			var length_sq = dx * dx + dy * dy;
			var worst = 4.0;
			var bend = start;
			for (var i = start + 1; i != end; ++i)
			{
				// Project onto the segment and compare squared distances without taking square roots.
				var x = points[i].X - a.X;
				var y = points[i].Y - a.Y;
				var t = length_sq == 0 ? 0 : Math.Clamp((x * dx + y * dy) / length_sq, 0, 1);
				var error = (x - t * dx) * (x - t * dx) + (y - t * dy) * (y - t * dy);
				if (error > worst)
				{
					// Retain only the largest deviation for the next split.
					worst = error;
					bend = i;
				}
			}
			if (bend != start)
				segments.Enqueue((start, bend, end), -worst);
		}
	}
}

/// <summary>NativeAOT metadata for the local notes file.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(NoteSubmission))]
public partial class NoteJson : JsonSerializerContext;
