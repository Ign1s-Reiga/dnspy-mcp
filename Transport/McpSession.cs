using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace DnSpyMCP.Transport {
	enum TransportKind {
		/// <summary>The 2025-03-26 and later single-endpoint transport served on /mcp.</summary>
		StreamableHttp,
		/// <summary>The 2024-11-05 transport: an SSE stream on /sse plus POSTs to /messages.</summary>
		HttpSse,
	}

	sealed class McpSession {
		public string Id { get; }
		public TransportKind Kind { get; }
		public DateTime CreatedUtc { get; }
		public DateTime LastSeenUtc { get; private set; }
		public string ProtocolVersion { get; set; } = Protocol.McpConstants.LatestProtocolVersion;
		public bool Initialized { get; set; }

		/// <summary>
		/// The stream server-to-client messages go out on. Always set for HttpSse sessions; set for
		/// Streamable HTTP only while the client holds a GET /mcp stream open.
		/// </summary>
		public SseChannel? Stream { get; set; }

		public McpSession(string id, TransportKind kind) {
			Id = id;
			Kind = kind;
			CreatedUtc = DateTime.UtcNow;
			LastSeenUtc = CreatedUtc;
		}

		public void Touch() => LastSeenUtc = DateTime.UtcNow;
	}

	sealed class SessionManager {
		/// <summary>Sessions nobody has touched for this long are reaped.</summary>
		static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(2);

		readonly ConcurrentDictionary<string, McpSession> sessions = new ConcurrentDictionary<string, McpSession>(StringComparer.Ordinal);

		public int Count => sessions.Count;

		public McpSession Create(TransportKind kind) {
			Reap();
			var session = new McpSession(Guid.NewGuid().ToString("N"), kind);
			sessions[session.Id] = session;
			return session;
		}

		public McpSession? Find(string? id) {
			if (string.IsNullOrEmpty(id))
				return null;
			if (!sessions.TryGetValue(id!, out var session))
				return null;
			session.Touch();
			return session;
		}

		public bool Remove(string? id) {
			if (string.IsNullOrEmpty(id) || !sessions.TryRemove(id!, out var session))
				return false;
			session.Stream?.Dispose();
			return true;
		}

		public void Clear() {
			foreach (var session in sessions.Values)
				session.Stream?.Dispose();
			sessions.Clear();
		}

		void Reap() {
			var cutoff = DateTime.UtcNow - IdleTimeout;
			List<string>? stale = null;
			foreach (var pair in sessions) {
				if (pair.Value.LastSeenUtc < cutoff)
					(stale ??= new List<string>()).Add(pair.Key);
			}
			if (stale is null)
				return;
			foreach (var id in stale)
				Remove(id);
		}
	}
}
