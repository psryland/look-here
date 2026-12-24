namespace LookHere.Core;

/// <summary>Retention for the submission tree. The caller serialises file operations with saves and crops.</summary>
public sealed class NoteRetention(int days, int megabytes)
{
	/// <summary>Only canonical IDs are valid path components, even on a case-insensitive file system.</summary>
	public static bool IsId(string name)
	{
		// Guid parsing alone accepts surrounding whitespace and mixed case.
		return name.Length == 32 && name.All(char.IsAsciiHexDigitLower);
	}

	/// <summary>Recognise only the staging sibling of a canonical submission directory.</summary>
	private static bool IsStaging(string name)
	{
		// Unrelated temporary files are not part of the notes store.
		return name.EndsWith(".tmp", StringComparison.Ordinal) && IsId(name[..^4]);
	}

	/// <summary>Choose expired and over-budget directories, protecting the newest completed capture unless explicitly clearing all.</summary>
	public IEnumerable<string> SelectForDeletion(IEnumerable<(string Id, DateTime CreatedUtc, long Bytes)> entries, DateTime now_utc, bool all = false)
	{
		// A contiguous prefix of the newest completed submissions fits the budget. A smaller older entry must not displace a newer one.
		var remaining = megabytes * 1024L * 1024L;
		var newest = true;
		foreach (var entry in entries.OrderByDescending(entry => entry.CreatedUtc))
		{
			// Incomplete writes have an independent grace period and never count as the newest capture.
			var age = now_utc - entry.CreatedUtc;
			if (IsStaging(entry.Id))
			{
				// Manual clearing runs under the same lock as writers, so no active write can be present.
				if (all || age > TimeSpan.FromHours(1))
					yield return entry.Id;

				continue;
			}
			if (!IsId(entry.Id))
				continue;

			// The newest submission may itself exceed both limits.
			remaining -= entry.Bytes;
			if (all || (!newest && (age.TotalDays > days || remaining < 0)))
				yield return entry.Id;

			newest = false;
		}
	}

	/// <summary>Remove selected submissions without following links. Busy directories are retried on the next pass.</summary>
	public void Cleanup(string root, bool all = false)
	{
		// Inventory only immediate submission directories, and retain the exact file list for non-recursive deletion.
		var parent = new DirectoryInfo(root);
		if (!parent.Exists || IsLink(parent))
			return;

		var entries = new List<(string, DateTime, long)>();
		var files = new Dictionary<string, List<FileInfo>>();
		foreach (var directory in parent.EnumerateDirectories())
		{
			// Never inspect unrelated trees or links, even if their names resemble submissions.
			var id = directory.Name;
			if (IsLink(directory) || !(IsId(id) || IsStaging(id)))
				continue;

			try
			{
				// Only views may contain additional files. Leave unexpected directory layouts untouched.
				var contents = new List<FileInfo>();
				if (!Collect(directory, contents, true))
					continue;

				entries.Add((id, directory.CreationTimeUtc, contents.Sum(file => file.Length)));
				files.Add(id, contents);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// An inaccessible submission should not prevent cleanup of its neighbours.
			}
		}
		foreach (var id in SelectForDeletion(entries, DateTime.UtcNow, all))
		{
			// Check for readers before removing anything so an in-use submission normally remains intact.
			try
			{
				// Directory deletion is non-recursive so it cannot traverse a newly introduced junction.
				foreach (var file in files[id])
					using (file.Open(FileMode.Open, FileAccess.Read, FileShare.None)) { }

				foreach (var file in files[id])
					file.Delete();

				var path = Path.Combine(root, id);
				var views = Path.Combine(path, "views");
				if (Directory.Exists(views))
					Directory.Delete(views);

				Directory.Delete(path);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// Sharing violations and concurrent removals are not fatal.
			}
		}
	}

	/// <summary>Collect regular files only, descending at most one level into views.</summary>
	private static bool Collect(DirectoryInfo directory, List<FileInfo> files, bool allow_views)
	{
		// Reject the entire directory if a child would redirect file access or require unbounded traversal.
		foreach (var item in directory.EnumerateFileSystemInfos())
		{
			// Do not inspect the target of a file or directory link.
			if (IsLink(item))
				return false;

			if (item is FileInfo file)
				files.Add(file);
			else if (!allow_views || item.Name != "views" || !Collect((DirectoryInfo)item, files, false))
				return false;
		}
		return true;
	}

	/// <summary>Detect symbolic links, junctions and other redirects.</summary>
	private static bool IsLink(FileSystemInfo item)
	{
		// LinkTarget alone does not cover all Windows reparse points.
		return (item.Attributes & FileAttributes.ReparsePoint) != 0;
	}
}
