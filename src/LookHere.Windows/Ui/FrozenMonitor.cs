using System.ComponentModel;
using System.Runtime.InteropServices;
using LookHere.Core;
using LookHere.Windows.Native;

namespace LookHere.Windows.Ui;

/// <summary>Clean, full-resolution pixels and window context from before the editor took focus.</summary>
internal sealed unsafe partial class FrozenMonitor : IDisposable
{
	private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
	private readonly List<NoteTarget> m_windows = [];
	private nint m_dc;
	private readonly nint m_previous;
	private nint m_bitmap;

	/// <summary>Capture the monitor containing the largest part of the foreground window. Hide sprites before calling.</summary>
	public FrozenMonitor()
	{
		// Use the monitor DPI for editor controls, not the target's DPI, which can be virtualised.
		var hwnd = User32.GetForegroundWindow();
		if (hwnd == 0 || !User32.GetWindowRect(hwnd, out var bounds) || bounds.IsEmpty)
			throw new InvalidOperationException("No foreground window to capture.");

		var monitor = MonitorFromWindow(hwnd, User32.MONITOR_DEFAULTTONEAREST);
		Display = Monitors.All().First(m => m.Handle == monitor);
		Foreground = Describe(hwnd, bounds);
		var rect = Display.Bounds;
		MonitorRect = new NoteRect(rect.Left, rect.Top, rect.Width, rect.Height);

		// Wait for the compositor to remove hidden pointers, then freeze the desktop before gathering other windows' details.
		DwmFlush();
		var screen = User32.GetDC(0);
		if (screen == 0)
			throw new InvalidOperationException("The desktop is unavailable.");

		try
		{
			// The canvas uses top-down premultiplied BGRA. Make the unused high byte opaque once, before any blending.
			var info = new BITMAPINFOHEADER
			{
				biSize = (uint)sizeof(BITMAPINFOHEADER),
				biWidth = rect.Width,
				biHeight = -rect.Height,
				biPlanes = 1,
				biBitCount = 32,
			};
			m_dc = Gdi32.CreateCompatibleDC(screen);
			m_bitmap = Gdi32.CreateDIBSection(screen, &info, Gdi32.DIB_RGB_COLORS, out var bits, 0, 0);
			if (m_dc == 0 || m_bitmap == 0 || (m_previous = Gdi32.SelectObject(m_dc, m_bitmap)) == 0)
				throw new InvalidOperationException("Unable to allocate the monitor capture.");

			if (BitBlt(m_dc, 0, 0, rect.Width, rect.Height, screen, rect.Left, rect.Top, SRCCOPY | CAPTUREBLT) == 0)
				throw new Win32Exception(Marshal.GetLastPInvokeError(), "Unable to capture the desktop.");

			GdiFlush();
			var pixels = new Span<uint>((void*)bits, checked(rect.Width * rect.Height));
			foreach (ref var pixel in pixels)
				pixel |= 0xFF000000;

			// Snapshot handles in z-order before querying titles, which can cause other windows to run message handlers.
			var handles = new List<nint>();
			var context = GCHandle.Alloc(handles);
			try
			{
				// EnumWindows calls the collector synchronously on this thread.
				if (EnumWindows(&Collect, GCHandle.ToIntPtr(context)) == 0)
					throw new InvalidOperationException("Unable to snapshot desktop windows.");
			}
			finally
			{
				// No callback can retain the collector after enumeration.
				context.Free();
			}
			foreach (var window in handles)
			{
				// Minimized and cloaked windows (including other virtual desktops) aren't part of the captured image.
				const uint DWMWA_CLOAKED = 14;
				if (!User32.IsWindowVisible(window) || User32.IsIconic(window) || !User32.GetWindowRect(window, out var area) || area.IsEmpty)
					continue;

				if (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
					continue;

				if (area.Right > rect.Left && area.Bottom > rect.Top && area.Left < rect.Right && area.Top < rect.Bottom)
					m_windows.Add(window == hwnd ? Foreground : Describe(window, area));
			}
		}
		catch
		{
			// Failed captures must leave no bitmap or DC behind.
			Dispose();
			throw;
		}
		finally
		{
			// The screen DC is not used for any editor paints.
			User32.ReleaseDC(0, screen);
		}
	}

	public Monitor Display { get; }
	public NoteRect MonitorRect { get; }
	public NoteTarget Foreground { get; }

	/// <summary>Return the first visible top-level window covering a physical screen pixel at capture time.</summary>
	public NoteTarget? WindowAt(NotePoint point)
	{
		// A bounding-box hit is approximate for non-rectangular and transparent windows.
		foreach (var window in m_windows)
		{
			// The right and bottom edges of a Win32 rectangle are exclusive.
			var r = window.Bounds;
			if (point.X >= r.X && point.X < r.X + r.Width && point.Y >= r.Y && point.Y < r.Y + r.Height)
				return window;
		}
		return null;
	}

	/// <summary>Restore the clean background into the separate editor canvas.</summary>
	public void CopyTo(Canvas canvas)
	{
		// Complete GDI writes before GDI+ accesses the canvas memory.
		BitBlt(canvas.Hdc, 0, 0, canvas.Width, canvas.Height, m_dc, 0, 0, SRCCOPY);
		GdiFlush();
	}

	/// <summary>Present the canvas to a paint DC, respecting its invalid region and child clipping.</summary>
	public static void Present(Canvas canvas, nint dc)
	{
		// Only the screen DC receives the editor's marks.
		BitBlt(dc, 0, 0, canvas.Width, canvas.Height, canvas.Hdc, 0, 0, SRCCOPY);
	}

	/// <summary>Borrow the clean bitmap outside any DC for the duration of the synchronous submission.</summary>
	public void Submit(Action<nint, NoteDocument, bool> submit, NoteMark[] marks, bool text_only)
	{
		// GDI+ image import requires an unselected HBITMAP.
		Gdi32.SelectObject(m_dc, m_previous);
		try
		{
			// No canvas or editor resources are exposed to storage.
			submit(m_bitmap, new NoteDocument(MonitorRect, Foreground, marks), text_only);
		}
		finally
		{
			// Restore the source even if the caller reports a save failure.
			if (m_bitmap != 0)
				Gdi32.SelectObject(m_dc, m_bitmap);
		}
	}

	/// <summary>Release the capture without persisting any pixels.</summary>
	public void Dispose()
	{
		// Deleting the memory DC also deselects its bitmap.
		if (m_dc != 0)
			Gdi32.DeleteDC(m_dc);

		if (m_bitmap != 0)
			Gdi32.DeleteObject(m_bitmap);

		m_dc = 0;
		m_bitmap = 0;
	}

	/// <summary>Collect EnumWindows results without letting managed exceptions cross the native boundary.</summary>
	[UnmanagedCallersOnly]
	private static int Collect(nint hwnd, nint data)
	{
		// Returning zero aborts the enumeration and reports the failure to the constructor.
		try
		{
			// Keep the original front-to-back order.
			((List<nint>)GCHandle.FromIntPtr(data).Target!).Add(hwnd);
			return 1;
		}
		catch
		{
			// Discard an incomplete snapshot.
			return 0;
		}
	}

	/// <summary>Read the window context while the original application still owns focus.</summary>
	private static NoteTarget Describe(nint hwnd, RECT rect)
	{
		// Keep the foreground application identity even if the image path is inaccessible.
		User32.GetWindowThreadProcessId(hwnd, out var pid);
		return new NoteTarget(hwnd, (int)pid, ImagePath(pid), FullText(hwnd), User32.GetClassName(hwnd), new NoteRect(rect.Left, rect.Top, rect.Width, rect.Height), (int)User32.GetDpiForWindow(hwnd));
	}

	/// <summary>Read a full document title or native comment, without the tray helper's 255-character limit.</summary>
	internal static string FullText(nint hwnd)
	{
		// Win32 lengths count UTF-16 code units, excluding the terminating null.
		var buffer = new char[User32.GetWindowTextLengthW(hwnd) + 1];
		fixed (char* text = buffer)
			return new string(text, 0, User32.GetWindowTextW(hwnd, text, buffer.Length));
	}

	/// <summary>Return the executable path, or an empty string when the process has exited or access is restricted.</summary>
	private static string ImagePath(uint pid)
	{
		// Only request permission to query basic process metadata.
		const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
		var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
		if (process == 0)
			return "";

		try
		{
			// Allow a full extended-length Windows path.
			var length = 32768;
			var path = stackalloc char[length];
			return QueryFullProcessImageNameW(process, 0, path, ref length) != 0 ? new string(path, 0, length) : "";
		}
		finally
		{
			// No process handle survives the snapshot.
			CloseHandle(process);
		}
	}

	[LibraryImport("user32.dll")]
	private static partial nint MonitorFromWindow(nint hwnd, uint flags);

	[LibraryImport("user32.dll")]
	private static partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint data);

	[LibraryImport("dwmapi.dll")]
	private static partial int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int size);

	[LibraryImport("dwmapi.dll")]
	private static partial int DwmFlush();

	[LibraryImport("gdi32.dll", SetLastError = true)]
	private static partial int BitBlt(nint dst, int x, int y, int width, int height, nint src, int sx, int sy, uint operation);

	[LibraryImport("gdi32.dll")]
	private static partial int GdiFlush();

	[LibraryImport("kernel32.dll")]
	private static partial nint OpenProcess(uint access, int inherit, uint pid);

	[LibraryImport("kernel32.dll")]
	private static partial int QueryFullProcessImageNameW(nint process, uint flags, char* path, ref int length);

	[LibraryImport("kernel32.dll")]
	private static partial int CloseHandle(nint handle);
}
