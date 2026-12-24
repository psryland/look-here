using System.Text.Json.Nodes;
using System.Threading.Channels;
using LookHere.Core;

namespace LookHere.Tests;

/// <summary>Ownership must follow a live connection, not a caller-supplied session ID.</summary>
public sealed class NoteOwnerTests
{
	/// <summary>Tray selection is explicit and switching back never restores crop rights.</summary>
	[Fact]
	public void TraySelectsOnlyLiveConnections()
	{
		// Identical names must not make the two recipients interchangeable.
		var owner = new NoteOwner();
		var first = Channel.CreateUnbounded<JsonObject>();
		var second = Channel.CreateUnbounded<JsonObject>();
		owner.Register(first.Writer, "a", "Editor");
		owner.Register(second.Writer, "b", "Editor");
		var menu = owner.Destinations();
		Assert.Null(menu.Owner);
		Assert.True(menu.Choices.Single(c => c.Id == "a").Select());
		Assert.False(menu.Choices.Single(c => c.Id == "b").Select());
		Assert.True(owner.Submit("saved", false, "a"));
		Assert.True(owner.CanCrop(first.Writer, "saved"));
		Assert.False(second.Reader.TryRead(out _));

		// A new selection invalidates the first session's draft and saved permissions.
		Assert.True(owner.Destinations().Choices.Single(c => c.Id == "b").Select());
		Assert.False(owner.Submit("unfinished", false, "a"));
		Assert.False(owner.CanCrop(first.Writer, "saved"));
		Assert.False(owner.CanCrop(second.Writer, "saved"));
		Assert.True(owner.Destinations().Choices.Single(c => c.Id == "a").Select());
		Assert.False(owner.CanCrop(first.Writer, "saved"));

		// A closed pipe disappears, including from an already open menu.
		var stale = owner.Destinations().Choices.Single(c => c.Id == "b");
		owner.Release(second.Writer, forget: false);
		Assert.False(stale.Select());
		Assert.Single(owner.Destinations().Choices);
		Assert.Equal("a", owner.OwnerSessionId);
	}

	/// <summary>Reload can restore a selected session, but not one explicitly disabled.</summary>
	[Fact]
	public void RegisteredSessionResumesOnlyAfterDisconnect()
	{
		// Rename and reconnect the selected session.
		var owner = new NoteOwner();
		var first = Channel.CreateUnbounded<JsonObject>();
		var next = Channel.CreateUnbounded<JsonObject>();
		owner.Register(first.Writer, "a", "First");
		Assert.True(owner.Destinations().Choices.Single().Select());
		owner.Register(first.Writer, "a", "Renamed");
		Assert.Equal("Renamed", owner.OwnerName);
		Assert.True(owner.Release(first.Writer, forget: false));
		owner.Register(next.Writer, "a", "Reloaded");
		Assert.Equal("Reloaded", owner.OwnerName);

		// Stopping leaves the session listed but not selected.
		owner.Detach();
		owner.Register(next.Writer, "a", "Reloaded");
		Assert.Null(owner.OwnerSessionId);
		Assert.True(owner.Destinations().Choices.Single().Select());
	}

	/// <summary>Probes and stale confirmations cannot replace an owner or divert a note in progress.</summary>
	[Fact]
	public void TakeoverRequiresObservedOwner()
	{
		// A probe closing and a stale attach both leave the owner intact.
		var owner = new NoteOwner();
		var first = Channel.CreateUnbounded<JsonObject>();
		var second = Channel.CreateUnbounded<JsonObject>();
		Assert.True(owner.Attach(first.Writer, "a", "First", null));
		Assert.False(owner.Release(second.Writer, forget: false));
		Assert.False(owner.Attach(second.Writer, "b", "Second", null));
		Assert.False(first.Reader.TryRead(out _));

		// Only the confirmed takeover notifies the previous owner.
		Assert.True(owner.Attach(second.Writer, "b", "Second", "a"));
		Assert.True(first.Reader.TryRead(out var message));
		Assert.Equal("taken_over", message["reason"]?.GetValue<string>());
		Assert.Equal("Second", message["by"]?.GetValue<string>());
		Assert.False(owner.Release(first.Writer, forget: true));
		Assert.False(owner.Submit("saved", false, "a"));
		Assert.False(second.Reader.TryRead(out _));
		Assert.Equal("b", owner.OwnerSessionId);
	}

	/// <summary>Reload remembers the session, not its old crop permissions. Explicit detach forgets both.</summary>
	[Fact]
	public void ReloadDoesNotTransferCropAccess()
	{
		// Even a text-only submission permits the original connection to request more detail.
		var owner = new NoteOwner();
		var first = Channel.CreateUnbounded<JsonObject>();
		var second = Channel.CreateUnbounded<JsonObject>();
		Assert.True(owner.Attach(first.Writer, "a", "First", null));
		Assert.True(owner.Submit(Path.Combine("notes", "saved"), true, "a"));
		Assert.True(first.Reader.TryRead(out var message));
		Assert.Equal("saved", message["id"]?.GetValue<string>());
		Assert.True(message["text_only"]?.GetValue<bool>());
		Assert.True(owner.CanCrop(first.Writer, "saved"));
		Assert.False(owner.CanCrop(second.Writer, "saved"));

		// Reload claims the free slot on a new connection.
		Assert.True(owner.Release(first.Writer, forget: false));
		Assert.Null(owner.OwnerSessionId);
		Assert.Equal("a", owner.Status().LastSessionId);
		Assert.False(owner.Attach(second.Writer, "b", "Second", null, resume: true));
		Assert.True(owner.Attach(second.Writer, "a", "First", null, resume: true));
		Assert.False(owner.CanCrop(second.Writer, "saved"));
		Assert.False(owner.CanCrop(first.Writer, "saved"));
		Assert.True(owner.Release(second.Writer, forget: true));
		Assert.Null(owner.Status().LastSessionId);
	}

	/// <summary>Stopping from the tray informs the connected extension and prevents automatic reattachment.</summary>
	[Fact]
	public void TrayDetachForgetsOwner()
	{
		// A reload probe already in flight cannot undo an explicit stop.
		var owner = new NoteOwner();
		var client = Channel.CreateUnbounded<JsonObject>();
		Assert.True(owner.Attach(client.Writer, "a", "First", null));
		owner.Detach();
		Assert.True(client.Reader.TryRead(out var message));
		Assert.Equal("detached", message["event"]?.GetValue<string>());
		Assert.Null(owner.Status().LastSessionId);
		Assert.False(owner.Release(client.Writer, forget: false));
		Assert.False(owner.Attach(client.Writer, "a", "First", null, resume: true));
	}
}
