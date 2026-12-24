using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace LookHere.Core;

/// <summary>Routes notes to one local connection. Session IDs identify a destination, not permission to read its submissions.</summary>
public sealed class NoteOwner
{
	private readonly Lock m_lock = new();
	private readonly Dictionary<ChannelWriter<JsonObject>, (string Id, string Name)> m_sessions = [];
	private readonly HashSet<string> m_submissions = new(StringComparer.Ordinal);
	private ChannelWriter<JsonObject>? m_connection;
	private string? m_name;
	private string? m_last_id;

	/// <summary>Read all owner fields together so a status reply cannot mix two owners.</summary>
	public (string? Name, string? SessionId, string? LastSessionId) Status()
	{
		// Only a connected owner may receive new notes.
		lock (m_lock)
		{
			// Remember the session ID across extension reloads.
			return (m_name, m_connection != null ? m_last_id : null, m_last_id);
		}
	}

	/// <summary>Display name for the tray.</summary>
	public string? OwnerName => Status().Name;

	/// <summary>Destination to capture when opening a note.</summary>
	public string? OwnerSessionId => Status().SessionId;

	/// <summary>Offer a live connection in the tray without granting it access to notes.</summary>
	public void Register(ChannelWriter<JsonObject> connection, string id, string name)
	{
		// Only a disconnected, previously selected destination can resume without a user action.
		lock (m_lock)
		{
			// A connection's identity is fixed, but the session can be renamed.
			if (m_sessions.TryGetValue(connection, out var current) && current.Id != id)
				throw new InvalidOperationException("Session identity changed");

			m_sessions[connection] = (id, name);
			if (m_connection == connection || (m_connection == null && m_last_id == id))
				Attach(connection, id, name, m_connection == null ? null : id, resume: true);
		}
	}

	/// <summary>Capture the live destinations and owner together for one menu invocation.</summary>
	public (string? Owner, string? Name, (string Id, string Name, Func<bool> Select)[] Choices) Destinations()
	{
		// Bind each action to its original connection, not just a possibly reused display name.
		lock (m_lock)
		{
			// Recheck the observed owner after the menu closes.
			var owner = Status();
			var choices = m_sessions.OrderBy(pair => pair.Value.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(pair => (pair.Value.Id, pair.Value.Name, (Func<bool>)(() => Select(pair.Key, owner.SessionId)))).ToArray();
			return (owner.SessionId, owner.Name, choices);
		}
	}

	/// <summary>Accept a tray selection only while the listed pipe is still connected.</summary>
	private bool Select(ChannelWriter<JsonObject> connection, string? expected_owner)
	{
		// Selection and disconnect must not race.
		lock (m_lock)
		{
			// Bind to the same connection even if the session has been renamed.
			return m_sessions.TryGetValue(connection, out var session) && Attach(connection, session.Id, session.Name, expected_owner);
		}
	}

	/// <summary>Claim ownership only if the owner seen before confirmation is still current. Each connection has a distinct outbound queue.</summary>
	public bool Attach(ChannelWriter<JsonObject> connection, string session_id, string name, string? expected_owner_session_id, bool resume = false)
	{
		// One lock orders takeover events, crop permissions and submissions without waiting for pipe I/O.
		lock (m_lock)
		{
			// A stale confirmation cannot displace a different session.
			if ((m_connection != null ? m_last_id : null) != expected_owner_session_id || (resume && m_last_id != session_id) ||
				(m_sessions.TryGetValue(connection, out var session) && session.Id != session_id))
				return false;

			// A new connection cannot inherit the previous connection's submissions, even after a reload.
			if (m_connection != connection)
				NotifyDetached("taken_over", name);

			// A renamed session on the same connection keeps its access.
			if (m_connection != connection || m_last_id != session_id)
				m_submissions.Clear();

			// Publish the destination and remember it for a reload.
			m_connection = connection;
			m_name = name;
			m_last_id = session_id;
		}
		return true;
	}

	/// <summary>Revoke ownership from the tray, including permission to reattach on reload.</summary>
	public void Detach()
	{
		// The tray acts for the user, not a particular connection.
		Release(null, true);
	}

	/// <summary>Release only this connection's ownership. Unexpected disconnects retain the remembered session for reload.</summary>
	public bool Release(ChannelWriter<JsonObject>? connection, bool forget)
	{
		// A status probe or a replaced owner may close at any time.
		lock (m_lock)
		{
			// Closing a pipe removes its listing. Disabling delivery leaves a live session selectable.
			if (!forget && connection != null)
				m_sessions.Remove(connection);

			// Only the tray can release an owner other than itself.
			if (connection != null && connection != m_connection)
				return false;

			// Explicitly stopping from the tray must also stop automatic reattachment.
			if (forget)
			{
				// A pipe caller receives a command response instead of an unsolicited event.
				if (connection == null)
					NotifyDetached("detached", null);

				// No reload after an intentional detach.
				m_last_id = null;
			}
			m_name = null;
			m_connection = null;
			m_submissions.Clear();
		}
		return true;
	}

	/// <summary>Queue a saved submission only if the intended destination is still attached.</summary>
	public bool Submit(string directory, bool text_only, string expected_session_id)
	{
		// Only a successfully queued submission can be requested as a crop.
		var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
		lock (m_lock)
		{
			// Don't redirect an in-progress note on takeover.
			if (m_connection == null || m_last_id != expected_session_id)
				return false;

			// Send paths, never image data.
			if (!m_connection.TryWrite(new JsonObject { ["event"] = "submission", ["id"] = id, ["dir"] = directory, ["text_only"] = text_only }))
				return false;

			// Only the receiving connection can read this ID.
			m_submissions.Add(id);
			return true;
		}
	}

	/// <summary>Only the current owner may crop submissions delivered during its attachment.</summary>
	public bool CanCrop(ChannelWriter<JsonObject> connection, string submission)
	{
		// Check both permissions in one snapshot.
		lock (m_lock)
		{
			// Never accept an arbitrary file path.
			return m_connection == connection && m_submissions.Contains(submission);
		}
	}

	/// <summary>Notify a displaced owner while its queue is still current.</summary>
	private void NotifyDetached(string reason, string? by)
	{
		// A closed connection needs no notification.
		m_connection?.TryWrite(new JsonObject { ["event"] = "detached", ["reason"] = reason, ["by"] = by });
	}
}
