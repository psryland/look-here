using System.Text.Json;
using LookHere.Core;

namespace LookHere.Tests;

/// <summary>Checks the local notes file, screen geometry and retention independently of the Windows UI.</summary>
public class NoteStorageTests
{
	private static readonly NoteRect s_monitor = new(-2048, -100, 2048, 1080);
	private static readonly NoteTarget s_window = new(0x123456789, 42, "editor.exe", "文書", "EditorClass", s_monitor, 144);

	/// <summary>Preserve window context, mark order and directed geometry across the source-generated JSON boundary.</summary>
	[Fact]
	public void NotesRoundTripWithScreenCoordinates()
	{
		// A comment without an anchor must not expand the adjacent arrow's focus.
		var document = new NoteDocument(s_monitor, s_window, [new("comment", [], "why?", null), new("arrow", [new(-1, 0), new(-2048, 0)], "", s_window)]);
		var notes = NoteSubmission.Create(document, 1024, 400, 300);
		var json = JsonSerializer.Serialize(notes, NoteJson.Default.NoteSubmission);
		using var file = JsonDocument.Parse(json);
		Assert.Equal("EditorClass", file.RootElement.GetProperty("foreground").GetProperty("class_name").GetString());
		Assert.Equal(2048, file.RootElement.GetProperty("focus").GetProperty("width").GetInt32());

		// The output maps back to physical screen positions even when both origins are negative.
		var loaded = JsonSerializer.Deserialize(json, NoteJson.Default.NoteSubmission)!;
		Assert.Equal(s_window, loaded.Foreground);
		Assert.Equal(s_window, loaded.Marks[1].Window);
		Assert.Equal(2, loaded.Marks[1].Number);
		Assert.Equal(document.Marks[1].Points, loaded.Marks[1].Points);
		Assert.Null(loaded.Marks[0].Bounds);
		Assert.Equal(new NoteRect(-2048, -100, 2048, 300), loaded.Focus);
		Assert.Equal(0.5, loaded.Scale);
		var image = loaded.Focus.ToImage(new(-1024, 0), loaded.Scale);
		Assert.Equal(new NotePoint(512, 50), image);
		Assert.Equal(new NotePoint(-1024, 0), loaded.Focus.ToScreen(image, loaded.Scale));
	}

	/// <summary>Retain the minimum surrounding context near edges without enlarging the image or the per-mark close-up.</summary>
	[Fact]
	public void AnchorsAndExplicitRegionsAreClippedToTheMonitor()
	{
		// The rightmost pixel has only one pixel of room before the monitor's exclusive boundary.
		var document = new NoteDocument(s_monitor, s_window, [new("comment", [new(-1, 979)], "here", s_window)]);
		var notes = NoteSubmission.Create(document, 1024, 400, 300);
		Assert.Equal(new NoteRect(-400, 680, 400, 300), notes.Region(null, null));
		Assert.Equal(1, notes.Scale);
		Assert.Equal(new NoteRect(-97, 883, 97, 97), notes.Region(null, 1));
		Assert.Equal(new NoteRect(-10, 900, 10, 80), notes.Region(new(-10, 900, int.MaxValue, int.MaxValue), null));
		Assert.Throws<ArgumentException>(() => notes.Region(null, 0));
		Assert.Throws<ArgumentException>(() => notes.Region(s_monitor, 1));
		Assert.Throws<ArgumentException>(() => notes.Region(new(int.MaxValue, 1, 42, 12), null));
	}

	/// <summary>Preserve bends and original bounds without turning a straight highlighter stroke into a rectangle.</summary>
	[Fact]
	public void FreehandStrokesAreCompactAndUnambiguous()
	{
		// A closed path has a zero-length chord and a single significant turn.
		var stroke = Enumerable.Range(0, 100).Select(i => new NotePoint(-1000 + i, i)).ToArray();
		var document = new NoteDocument(s_monitor, s_window, [new("pen", [.. stroke, .. stroke.Reverse()], "", null), new("highlight", stroke, "", null)]);
		var notes = NoteSubmission.Create(document, 1024, 400, 300);
		Assert.Equal(new[] { stroke[0], stroke[^1], stroke[0] }, notes.Marks[0].Points);
		Assert.Equal(new NoteRect(-1000, 0, 100, 100), notes.Marks[0].Bounds);
		Assert.Equal(3, notes.Marks[1].Points.Length);
	}

	/// <summary>Only referenced screen locations contribute to the union; unanchored notes still allow an explicit view.</summary>
	[Fact]
	public void FocusUsesTheOriginalUnionWithIndependentAxisMargins()
	{
		// No on-screen target means a full-resolution monitor view can still be requested later.
		var plain = new NoteMark("comment", [], "context", null);
		var document = new NoteDocument(s_monitor, s_window, [plain]);
		var notes = NoteSubmission.Create(document, 1024, 400, 300);
		Assert.Equal(s_monitor, notes.Region(null, null));
		Assert.Throws<ArgumentException>(() => notes.Region(null, 1));

		// A 1000 by 500 pixel union pads by 100 and 50 pixels per side respectively.
		var marked = document with { Marks = [plain, new("comment", [new(-1600, 100)], "", null), new("rectangle", [new(-601, 599), new(-700, 500)], "", null)] };
		notes = NoteSubmission.Create(marked, 1024, 400, 300);
		Assert.Equal(new NoteRect(-1700, 50, 1200, 600), notes.Focus);
		Assert.Equal(1024, notes.Focus.Width * notes.Scale, 8);
	}

	/// <summary>Age and size apply to complete captures, not staging writes or unrelated folders.</summary>
	[Fact]
	public void RetentionKeepsNewestAndOnlyExpiresOldStaging()
	{
		// The old small item cannot displace a more recent over-budget item.
		var now = DateTime.UtcNow;
		var policy = new NoteRetention(3, 1);
		var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
		var deleted = policy.SelectForDeletion([
			(ids[0], now, 800000), (ids[1], now.AddMinutes(-1), 500000), (ids[2], now.AddHours(-1), 1),
			(ids[3] + ".tmp", now.AddMinutes(-59), 1), (ids[4] + ".tmp", now.AddMinutes(-61), 1),
			("other.tmp", now.AddDays(-6), 1), (".." + ids[5], now.AddDays(-6), 1)
		], now);
		Assert.Equal(new[] { ids[1], ids[2], ids[4] + ".tmp" }, deleted);
		Assert.Equal(new[] { ids[1] }, policy.SelectForDeletion([(ids[0], now.AddDays(-4), 1), (ids[1], now.AddDays(-5), 1)], now));
		Assert.Empty(policy.SelectForDeletion([(ids[0], now.AddDays(-4), 2000000)], now));
	}

	/// <summary>A busy file protects its submission until the next pass, without preventing cleanup elsewhere.</summary>
	[Fact]
	public void CleanupRetriesBusyFilesAndIgnoresUnrelatedDirectories()
	{
		// Scope all file operations to a fresh tree under the test output directory.
		var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
		try
		{
			// Include a reader inside views to exercise non-recursive deletion of the complete submission.
			var policy = new NoteRetention(3, 500);
			var busy = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
			var other = root.CreateSubdirectory("unrelated");
			var closed = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
			var clean = Path.Combine(busy.FullName, "clean.png");
			File.WriteAllText(clean, "example");
			using (File.Create(Path.Combine(busy.CreateSubdirectory("views").FullName, "view.png")))
			{
				// The first pass must not partially delete a locked submission.
				policy.Cleanup(root.FullName, true);
				Assert.True(File.Exists(clean));
				Assert.False(Directory.Exists(closed.FullName));
			}

			// Retry after the reader closes; leave non-submission directories intact.
			policy.Cleanup(root.FullName, true);
			Assert.False(Directory.Exists(busy.FullName));
			Assert.True(Directory.Exists(other.FullName));
		}
		finally
		{
			// Only this test's private fixture is removed.
			root.Delete(true);
		}
	}
}
