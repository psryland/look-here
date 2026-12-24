using System.Text.Json;
using LookHere.Core;

namespace LookHere.Windows.Notes;

/// <summary>Local-only submission storage shared by all profiles of the same Windows user.</summary>
internal sealed class NoteStore(int days, int megabytes, int long_edge, int min_width, int min_height)
{
	private readonly NoteRetention m_retention = new(days, megabytes);

	/// <summary>Publish a complete submission and return its absolute directory. The caller owns the unselected HBITMAP throughout.</summary>
	public string Save(nint bitmap, NoteDocument document, bool text_only)
	{
		// No file becomes visible to the owner until all image encodes and the metadata write succeed.
		var notes = NoteSubmission.Create(document, long_edge, min_width, min_height);
		using var access = new StoreAccess();
		var root = Root();
		var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
		var staging = path + ".tmp";
		Directory.CreateDirectory(staging);
		CheckPath(staging);
		using (var image = NoteImage.Capture(bitmap))
		{
			// Text-only suppresses the attachment, not local storage for later explicit requests.
			image.Save(Path.Combine(staging, "clean.png"));
			if (!text_only && notes.Marks.Any(mark => mark.Bounds != null))
				image.Crop(Path.Combine(staging, "focus.png"), document.Monitor, notes.Focus, notes.Scale);
		}

		// Failures leave only a staging directory, eligible for cleanup after the crash grace period.
		File.WriteAllBytes(Path.Combine(staging, "notes.json"), JsonSerializer.SerializeToUtf8Bytes(notes, NoteJson.Default.NoteSubmission));
		Directory.Move(staging, path);
		return path;
	}

	/// <summary>Apply automatic retention, or clear all saved notes on an explicit tray request.</summary>
	public void Cleanup(bool all = false)
	{
		// No profile can be generating a view or publishing a new submission during removal.
		using var access = new StoreAccess();
		m_retention.Cleanup(Root(), all);
	}

	/// <summary>Render an on-demand view by submission ID. Omitted scale requests original pixels; larger scales never enlarge.</summary>
	public (string Path, NoteRect Rect, double Scale, int Width, int Height) Crop(string submission, NoteRect? rect, int? mark, double? scale)
	{
		// Never combine a caller-supplied path, even a relative one, with the storage root.
		if (!NoteRetention.IsId(submission))
			throw new ArgumentException("submission expired");

		var factor = Math.Min(1, scale ?? 1);
		if (!double.IsFinite(scale ?? 1) || factor <= 0)
			throw new ArgumentException("Scale must be positive and finite.");

		// Resolve the submission under the same lock used by retention.
		using var access = new StoreAccess();
		var path = Path.Combine(Root(), submission);
		var metadata = Path.Combine(path, "notes.json");
		var source = Path.Combine(path, "clean.png");
		try
		{
			// Check each component before accessing any child.
			CheckPath(path);
			CheckPath(metadata);
			CheckPath(source);
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			// A missing capture is a normal consequence of retention.
			throw new ArgumentException("submission expired");
		}

		// Use the capture's original focus, not today's budget settings. Unique filenames keep previous results readable.
		var notes = JsonSerializer.Deserialize(File.ReadAllBytes(metadata), NoteJson.Default.NoteSubmission) ?? throw new InvalidDataException("Missing note metadata.");
		var area = notes.Region(rect, mark);
		var views = Path.Combine(path, "views");
		Directory.CreateDirectory(views);
		CheckPath(views);
		var output = Path.Combine(views, $"{Guid.NewGuid():N}.png");
		using var image = NoteImage.Load(source);
		var (width, height) = image.Crop(output, notes.Monitor, area, factor);
		return (output, area, factor, width, height);
	}

	/// <summary>Resolve the user's local submission tree without traversing redirected application folders.</summary>
	private static string Root()
	{
		// The Windows known folder is the trust boundary; never fall back to the working directory.
		var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		if (!Path.IsPathFullyQualified(local))
			throw new IOException("Local application data is unavailable.");

		var app = Directory.CreateDirectory(Path.Combine(local, "LookHere")).FullName;
		CheckPath(app);
		var root = Directory.CreateDirectory(Path.Combine(app, "submissions")).FullName;
		CheckPath(root);
		return root;
	}

	/// <summary>Reject redirects before reading a note or writing into its directories.</summary>
	private static void CheckPath(string path)
	{
		// Includes directory junctions as well as file symlinks.
		if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
			throw new IOException("Redirected note storage is not supported.");
	}

	/// <summary>Serialise synchronous note operations across app profiles and logon sessions.</summary>
	private sealed class StoreAccess : IDisposable
	{
		private readonly Mutex m_mutex = new(false, "LookHere-Submissions", new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });

		/// <summary>Acquire exclusive access to this user's submission tree.</summary>
		public StoreAccess()
		{
			// After a crash the next waiter owns the mutex; staging folders are recovered by retention.
			try
			{
				// Never race a long encode or a manual clear.
				m_mutex.WaitOne();
			}
			catch (AbandonedMutexException)
			{
				// Ownership has already transferred to this thread.
			}
		}

		/// <summary>Release access on the thread that acquired it.</summary>
		public void Dispose()
		{
			// No open handles are required between operations.
			m_mutex.ReleaseMutex();
			m_mutex.Dispose();
		}
	}
}
