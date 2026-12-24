using System.Runtime.InteropServices;
using LookHere.Core;
using LookHere.Windows.Native;

namespace LookHere.Windows.Notes;

/// <summary>Owns a GDI+ image, never the caller's capture bitmap. Requires GDI+ for its entire lifetime.</summary>
internal sealed partial class NoteImage : IDisposable
{
	private static readonly Guid s_png = new("557cf406-1a04-11d3-9a73-0000f81ef32e");
	private readonly nint m_image;

	/// <summary>Take ownership of one successful GDI+ image allocation.</summary>
	private NoteImage(nint image)
	{
		// The same release function handles captured, decoded and scaled bitmaps.
		m_image = image;
	}

	/// <summary>Copy a clean HBITMAP while it is not selected into any device context.</summary>
	public static NoteImage Capture(nint bitmap)
	{
		// GDI+ owns the copy only. The caller keeps the original alive until this image is disposed.
		Check(GdipCreateBitmapFromHBITMAP(bitmap, 0, out var image));
		return new(image);
	}

	/// <summary>Open an existing clean image and retain the decoder until disposal.</summary>
	public static NoteImage Load(string path)
	{
		// Keep decoding local to this request, not the lifetime of the submission.
		Check(GdipLoadImageFromFile(path, out var image));
		return new(image);
	}

	/// <summary>Write this entire bitmap as a lossless PNG.</summary>
	public void Save(string path)
	{
		// The system PNG encoder has a fixed CLSID.
		Check(GdipSaveImageToFile(m_image, path, s_png, 0));
	}

	/// <summary>Write a clean, scaled view in monitor-relative source pixels and return its encoded dimensions.</summary>
	public (int Width, int Height) Crop(string path, NoteRect monitor, NoteRect rect, double scale)
	{
		// Even a thin crop at a small positive scale must contain at least one pixel on each axis.
		var width = Math.Max(1, (int)Math.Round(rect.Width * scale));
		var height = Math.Max(1, (int)Math.Round(rect.Height * scale));
		Check(Gdip.GdipCreateBitmapFromScan0(width, height, 0, Gdip.PixelFormat32bppPARGB, 0, out var bitmap));
		using var target = new NoteImage(bitmap);
		Check(Gdip.GdipGetImageGraphicsContext(bitmap, out var graphics));
		try
		{
			// Sample pixel centres. High-quality bicubic filters small text when reducing; exact copies need no filtering.
			Check(Gdip.GdipSetPixelOffsetMode(graphics, Gdip.PixelOffsetModeHalf));
			Check(GdipSetInterpolationMode(graphics, scale == 1 ? 5 : 7));
			var origin = monitor.ToImage(new(rect.X, rect.Y), 1);
			Check(GdipDrawImageRectRectI(graphics, m_image, 0, 0, width, height, origin.X, origin.Y, rect.Width, rect.Height, Gdip.UnitPixel, 0, 0, 0));
		}
		finally
		{
			// Finish drawing before handing the target to the encoder.
			Gdip.GdipDeleteGraphics(graphics);
		}
		target.Save(path);
		return (width, height);
	}

	/// <summary>Release the bitmap and any source file held by its decoder.</summary>
	public void Dispose()
	{
		// Every owned image is scoped to a single using declaration.
		Gdip.GdipDisposeImage(m_image);
	}

	/// <summary>Prevent a failed conversion or encode from being published as a valid image.</summary>
	private static void Check(int status)
	{
		// GDI+ returns its own status, not a Win32 last error.
		if (status != 0)
			throw new IOException($"GDI+ image operation failed (status {status}).");
	}

	/// <summary>Import an opaque capture.</summary>
	[LibraryImport("gdiplus.dll")]
	private static partial int GdipCreateBitmapFromHBITMAP(nint bitmap, nint palette, out nint image);

	/// <summary>Open an encoded image.</summary>
	[LibraryImport("gdiplus.dll", StringMarshalling = StringMarshalling.Utf16)]
	private static partial int GdipLoadImageFromFile(string path, out nint image);

	/// <summary>Encode an image with a system codec.</summary>
	[LibraryImport("gdiplus.dll", StringMarshalling = StringMarshalling.Utf16)]
	private static partial int GdipSaveImageToFile(nint image, string path, in Guid encoder, nint parameters);

	/// <summary>Choose the resampling filter.</summary>
	[LibraryImport("gdiplus.dll")]
	private static partial int GdipSetInterpolationMode(nint graphics, int mode);

	/// <summary>Draw only the selected source rectangle into the output bitmap.</summary>
	[LibraryImport("gdiplus.dll")]
	private static partial int GdipDrawImageRectRectI(nint graphics, nint image, int x, int y, int width, int height, int src_x, int src_y, int src_width, int src_height, int unit, nint attributes, nint callback, nint data);
}
