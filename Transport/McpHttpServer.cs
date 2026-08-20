using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Transport {
	/// <summary>
	/// Hosts the MCP endpoints on a single <see cref="HttpListener"/>:
	///
	///   POST/GET/DELETE /mcp        Streamable HTTP (2025-03-26 and later)
	///   GET  /sse  +  POST /messages  HTTP+SSE (2024-11-05, kept for older clients)
	///   GET  /health                plain status JSON, handy for a curl smoke test
	/// </summary>
	sealed class McpHttpServer : IDisposable {
		readonly McpDispatcher dispatcher;
		readonly McpSettings settings;
		readonly SessionManager sessions = new SessionManager();

		HttpListener? listener;
		CancellationTokenSource? shutdown;
		Task? acceptLoop;

		public bool IsRunning { get; private set; }
		public string BaseUrl { get; private set; } = string.Empty;
		public int ActiveSessions => sessions.Count;

		public McpHttpServer(McpDispatcher dispatcher, McpSettings settings) {
			this.dispatcher = dispatcher;
			this.settings = settings;
		}

		public void Start() {
			if (IsRunning)
				return;

			var host = string.IsNullOrWhiteSpace(settings.BindAddress) ? "127.0.0.1" : settings.BindAddress.Trim();
			var prefix = $"http://{host}:{settings.Port}/";

			var newListener = new HttpListener();
			newListener.Prefixes.Add(prefix);
			try {
				newListener.Start();
			}
			catch (HttpListenerException ex) {
				newListener.Close();
				throw TranslateBindFailure(ex, prefix);
			}

			listener = newListener;
			shutdown = new CancellationTokenSource();
			IsRunning = true;
			BaseUrl = prefix.TrimEnd('/');
			acceptLoop = Task.Run(() => AcceptLoopAsync(newListener, shutdown.Token));

			Logger.Info($"MCP server listening on {BaseUrl} ({dispatcher.ToolCount} tools)");
			if (settings.EnableStreamableHttp)
				Logger.Info($"  Streamable HTTP: {BaseUrl}/mcp");
			if (settings.EnableLegacySse)
				Logger.Info($"  HTTP+SSE (legacy): {BaseUrl}/sse");
		}

		static Exception TranslateBindFailure(HttpListenerException ex, string prefix) {
			// 5 = ERROR_ACCESS_DENIED, 183 = ERROR_ALREADY_EXISTS (port already reserved/in use).
			if (ex.ErrorCode == 5) {
				return new InvalidOperationException(
					$"Access denied binding {prefix}. Either run dnSpy elevated, keep the bind address on " +
					$"127.0.0.1/localhost, or reserve the URL once from an elevated prompt:\n" +
					$"  netsh http add urlacl url={prefix} user={Environment.UserDomainName}\\{Environment.UserName}", ex);
			}
			if (ex.ErrorCode == 183 || ex.ErrorCode == 32) {
				return new InvalidOperationException(
					$"Another process is already listening on {prefix}. Pick a different port in " +
					$"Options -> MCP Server.", ex);
			}
			return new InvalidOperationException($"Could not bind {prefix}: {ex.Message} (WinHTTP error {ex.ErrorCode}).", ex);
		}

		public void Stop() {
			if (!IsRunning)
				return;
			IsRunning = false;

			try {
				shutdown?.Cancel();
			}
			catch (Exception) {
			}
			sessions.Clear();
			try {
				listener?.Stop();
				listener?.Close();
			}
			catch (Exception) {
			}
			listener = null;

			try {
				acceptLoop?.Wait(TimeSpan.FromSeconds(2));
			}
			catch (Exception) {
			}
			acceptLoop = null;

			shutdown?.Dispose();
			shutdown = null;
			BaseUrl = string.Empty;
			Logger.Info("MCP server stopped");
		}

		async Task AcceptLoopAsync(HttpListener activeListener, CancellationToken cancellationToken) {
			while (!cancellationToken.IsCancellationRequested) {
				HttpListenerContext context;
				try {
					context = await activeListener.GetContextAsync().ConfigureAwait(false);
				}
				catch (HttpListenerException) {
					break;  // Listener stopped.
				}
				catch (ObjectDisposedException) {
					break;
				}
				catch (Exception ex) {
					Logger.Error("Accept failed", ex);
					break;
				}

				// Deliberately not awaited: one slow decompilation must not stall other clients.
				_ = Task.Run(() => HandleContextAsync(context, cancellationToken), CancellationToken.None);
			}
		}

		async Task HandleContextAsync(HttpListenerContext context, CancellationToken cancellationToken) {
			var request = context.Request;
			var path = request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
			if (path.Length == 0)
				path = "/";

			try {
				ApplyCorsHeaders(context);

				if (string.Equals(request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase)) {
					Respond(context, 204);
					return;
				}

				if (!IsOriginAllowed(request)) {
					Logger.Warning($"Rejected request from origin '{request.Headers["Origin"]}'");
					await RespondJsonAsync(context, 403, "{\"error\":\"origin not allowed\"}").ConfigureAwait(false);
					return;
				}

				if (!IsAuthorized(request)) {
					context.Response.Headers["WWW-Authenticate"] = "Bearer";
					await RespondJsonAsync(context, 401, "{\"error\":\"unauthorized\"}").ConfigureAwait(false);
					return;
				}

				switch (path) {
				case "/mcp":
					if (!settings.EnableStreamableHttp) {
						await RespondJsonAsync(context, 404, "{\"error\":\"streamable http transport is disabled\"}").ConfigureAwait(false);
						return;
					}
					await HandleStreamableHttpAsync(context, cancellationToken).ConfigureAwait(false);
					return;

				case "/sse":
					if (!settings.EnableLegacySse) {
						await RespondJsonAsync(context, 404, "{\"error\":\"http+sse transport is disabled\"}").ConfigureAwait(false);
						return;
					}
					await HandleLegacySseAsync(context).ConfigureAwait(false);
					return;

				case "/messages":
					if (!settings.EnableLegacySse) {
						await RespondJsonAsync(context, 404, "{\"error\":\"http+sse transport is disabled\"}").ConfigureAwait(false);
						return;
					}
					await HandleLegacyMessageAsync(context, cancellationToken).ConfigureAwait(false);
					return;

				case "/health":
				case "/":
					await RespondJsonAsync(context, 200, BuildHealthJson()).ConfigureAwait(false);
					return;

				default:
					await RespondJsonAsync(context, 404, "{\"error\":\"not found\"}").ConfigureAwait(false);
					return;
				}
			}
			catch (Exception ex) {
				Logger.Error($"Unhandled error serving {request.HttpMethod} {path}", ex);
				try {
					await RespondJsonAsync(context, 500, "{\"error\":\"internal server error\"}").ConfigureAwait(false);
				}
				catch (Exception) {
				}
			}
		}

		// ---------------------------------------------------------------- Streamable HTTP

		async Task HandleStreamableHttpAsync(HttpListenerContext context, CancellationToken cancellationToken) {
			switch (context.Request.HttpMethod.ToUpperInvariant()) {
			case "POST":
				await HandleStreamablePostAsync(context, cancellationToken).ConfigureAwait(false);
				return;
			case "GET":
				await HandleStreamableGetAsync(context).ConfigureAwait(false);
				return;
			case "DELETE":
				var removed = sessions.Remove(context.Request.Headers[McpConstants.SessionIdHeader]);
				Respond(context, removed ? 204 : 404);
				return;
			default:
				context.Response.Headers["Allow"] = "GET, POST, DELETE, OPTIONS";
				await RespondJsonAsync(context, 405, "{\"error\":\"method not allowed\"}").ConfigureAwait(false);
				return;
			}
		}

		async Task HandleStreamablePostAsync(HttpListenerContext context, CancellationToken cancellationToken) {
			var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
			if (string.IsNullOrWhiteSpace(body)) {
				await RespondRpcErrorAsync(context, 400, JsonRpcErrorCodes.InvalidRequest, "Empty request body.").ConfigureAwait(false);
				return;
			}

			List<JsonRpcRequest> messages;
			bool wasBatch;
			try {
				messages = ParseMessages(body, out wasBatch);
			}
			catch (JsonException ex) {
				await RespondRpcErrorAsync(context, 400, JsonRpcErrorCodes.ParseError, ex.Message).ConfigureAwait(false);
				return;
			}

			var sessionId = context.Request.Headers[McpConstants.SessionIdHeader];
			var session = sessions.Find(sessionId);
			var isInitialize = messages.Exists(m => m.Method == "initialize");

			if (session is null) {
				if (isInitialize) {
					session = sessions.Create(TransportKind.StreamableHttp);
					context.Response.Headers[McpConstants.SessionIdHeader] = session.Id;
				}
				else if (!string.IsNullOrEmpty(sessionId)) {
					// The spec's contract: an unknown session id means "re-initialize".
					await RespondRpcErrorAsync(context, 404, JsonRpcErrorCodes.InvalidRequest, "Unknown session; send 'initialize' again.").ConfigureAwait(false);
					return;
				}
				else {
					// No session header at all. Some clients (and curl) never send one, so serve them
					// from a throwaway session rather than refusing outright.
					session = sessions.Create(TransportKind.StreamableHttp);
					context.Response.Headers[McpConstants.SessionIdHeader] = session.Id;
				}
			}

			var responses = new List<JsonRpcResponse>();
			foreach (var message in messages) {
				var response = await dispatcher.DispatchAsync(message, session, cancellationToken).ConfigureAwait(false);
				if (response is not null)
					responses.Add(response);
			}

			if (responses.Count == 0) {
				// Notifications and responses only: nothing to send back.
				Respond(context, 202);
				return;
			}

			if (PrefersEventStream(context.Request)) {
				using var channel = SseChannel.Start(context);
				foreach (var response in responses)
					await channel.SendMessageAsync(McpJson.Serialize(response)).ConfigureAwait(false);
				return;
			}

			var payload = wasBatch || responses.Count > 1
				? McpJson.Serialize(responses)
				: McpJson.Serialize(responses[0]);
			await RespondJsonAsync(context, 200, payload).ConfigureAwait(false);
		}

		async Task HandleStreamableGetAsync(HttpListenerContext context) {
			var accept = context.Request.Headers["Accept"] ?? string.Empty;
			if (accept.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0) {
				await RespondJsonAsync(context, 406, "{\"error\":\"GET /mcp requires Accept: text/event-stream\"}").ConfigureAwait(false);
				return;
			}

			var session = sessions.Find(context.Request.Headers[McpConstants.SessionIdHeader]);
			if (session is null) {
				session = sessions.Create(TransportKind.StreamableHttp);
				context.Response.Headers[McpConstants.SessionIdHeader] = session.Id;
			}
			// A session gets one stream. When a client reconnects after a dropped connection we can't
			// tell the old stream is dead until a write to it fails (up to one keep-alive interval
			// away), so replace it rather than refusing the reconnect with a 409.
			var previous = session.Stream;
			if (previous is not null) {
				Logger.Info($"Replacing the open stream for session {session.Id}");
				session.Stream = null;
				previous.Dispose();
			}

			var channel = SseChannel.Start(context);
			session.Stream = channel;
			Logger.Info($"Streamable HTTP stream opened (session {session.Id})");
			try {
				await channel.Completion.ConfigureAwait(false);
			}
			finally {
				// Only clear the slot if a reconnect hasn't already claimed it.
				if (ReferenceEquals(session.Stream, channel))
					session.Stream = null;
				channel.Dispose();
				Logger.Info($"Streamable HTTP stream closed (session {session.Id})");
			}
		}

		// ---------------------------------------------------------------- Legacy HTTP+SSE

		async Task HandleLegacySseAsync(HttpListenerContext context) {
			if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)) {
				context.Response.Headers["Allow"] = "GET, OPTIONS";
				await RespondJsonAsync(context, 405, "{\"error\":\"method not allowed\"}").ConfigureAwait(false);
				return;
			}

			var session = sessions.Create(TransportKind.HttpSse);
			var channel = SseChannel.Start(context);
			session.Stream = channel;

			// The client learns where to POST from this first event; it is the whole handshake.
			await channel.SendAsync("endpoint", $"/messages?sessionId={session.Id}").ConfigureAwait(false);
			Logger.Info($"HTTP+SSE stream opened (session {session.Id})");

			try {
				await channel.Completion.ConfigureAwait(false);
			}
			finally {
				sessions.Remove(session.Id);
				channel.Dispose();
				Logger.Info($"HTTP+SSE stream closed (session {session.Id})");
			}
		}

		async Task HandleLegacyMessageAsync(HttpListenerContext context, CancellationToken cancellationToken) {
			if (!string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)) {
				context.Response.Headers["Allow"] = "POST, OPTIONS";
				await RespondJsonAsync(context, 405, "{\"error\":\"method not allowed\"}").ConfigureAwait(false);
				return;
			}

			var sessionId = context.Request.QueryString["sessionId"] ?? context.Request.Headers[McpConstants.SessionIdHeader];
			var session = sessions.Find(sessionId);
			if (session?.Stream is null) {
				await RespondJsonAsync(context, 404, "{\"error\":\"unknown or closed session; reconnect to /sse\"}").ConfigureAwait(false);
				return;
			}

			var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
			List<JsonRpcRequest> messages;
			try {
				messages = ParseMessages(body, out _);
			}
			catch (JsonException ex) {
				await RespondRpcErrorAsync(context, 400, JsonRpcErrorCodes.ParseError, ex.Message).ConfigureAwait(false);
				return;
			}

			// This transport answers over the SSE stream, so the POST itself just acknowledges.
			Respond(context, 202);

			foreach (var message in messages) {
				var response = await dispatcher.DispatchAsync(message, session, cancellationToken).ConfigureAwait(false);
				if (response is null)
					continue;
				var stream = session.Stream;
				if (stream is null)
					break;
				await stream.SendMessageAsync(McpJson.Serialize(response)).ConfigureAwait(false);
			}
		}

		// ---------------------------------------------------------------- Plumbing

		static List<JsonRpcRequest> ParseMessages(string body, out bool wasBatch) {
			var messages = new List<JsonRpcRequest>();
			using var document = JsonDocument.Parse(body);
			var root = document.RootElement;

			if (root.ValueKind == JsonValueKind.Array) {
				wasBatch = true;
				foreach (var element in root.EnumerateArray()) {
					var message = Deserialize(element);
					if (message is not null)
						messages.Add(message);
				}
				return messages;
			}

			wasBatch = false;
			var single = Deserialize(root);
			if (single is not null)
				messages.Add(single);
			return messages;
		}

		static JsonRpcRequest? Deserialize(JsonElement element) {
			if (element.ValueKind != JsonValueKind.Object)
				return null;
			// Round-tripping through the raw text detaches the JsonElement from the JsonDocument we
			// are about to dispose.
			return JsonSerializer.Deserialize<JsonRpcRequest>(element.GetRawText(), McpJson.Options);
		}

		static async Task<string> ReadBodyAsync(HttpListenerRequest request) {
			using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
			return await reader.ReadToEndAsync().ConfigureAwait(false);
		}

		/// <summary>True when the client will take an event stream but not plain JSON.</summary>
		static bool PrefersEventStream(HttpListenerRequest request) {
			var accept = request.Headers["Accept"];
			if (string.IsNullOrEmpty(accept))
				return false;
			var wantsStream = accept!.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0;
			var wantsJson = accept.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0 ||
				accept.IndexOf("*/*", StringComparison.Ordinal) >= 0;
			return wantsStream && !wantsJson;
		}

		bool IsOriginAllowed(HttpListenerRequest request) {
			if (!settings.ValidateOrigin)
				return true;
			var origin = request.Headers["Origin"];
			if (string.IsNullOrEmpty(origin))
				return true;  // Not a browser request.
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
				return false;
			return uri.IsLoopback ||
				string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
		}

		bool IsAuthorized(HttpListenerRequest request) {
			var expected = settings.AuthToken;
			if (string.IsNullOrEmpty(expected))
				return true;

			var header = request.Headers["Authorization"];
			if (!string.IsNullOrEmpty(header) && header!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
				var presented = header.Substring("Bearer ".Length).Trim();
				if (FixedTimeEquals(presented, expected))
					return true;
			}
			var query = request.QueryString["access_token"];
			return !string.IsNullOrEmpty(query) && FixedTimeEquals(query!, expected);
		}

		/// <summary>Comparison whose duration doesn't leak how much of the token matched.</summary>
		static bool FixedTimeEquals(string a, string b) =>
			System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
				Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

		static void ApplyCorsHeaders(HttpListenerContext context) {
			var origin = context.Request.Headers["Origin"];
			var response = context.Response;
			response.Headers["Access-Control-Allow-Origin"] = string.IsNullOrEmpty(origin) ? "*" : origin!;
			response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
			response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization, Accept, Last-Event-ID, " +
				McpConstants.SessionIdHeader + ", " + McpConstants.ProtocolVersionHeader;
			// Browser clients can't read the session id back without this.
			response.Headers["Access-Control-Expose-Headers"] = McpConstants.SessionIdHeader;
		}

		string BuildHealthJson() {
			var json = new System.Text.Json.Nodes.JsonObject {
				["server"] = McpConstants.ServerName,
				["version"] = McpConstants.ServerVersion,
				["protocolVersion"] = McpConstants.LatestProtocolVersion,
				["tools"] = dispatcher.ToolCount,
				["sessions"] = sessions.Count,
				["transports"] = new System.Text.Json.Nodes.JsonObject {
					["streamableHttp"] = settings.EnableStreamableHttp ? BaseUrl + "/mcp" : null,
					["httpSse"] = settings.EnableLegacySse ? BaseUrl + "/sse" : null,
				},
			};
			return json.ToJsonString();
		}

		static void Respond(HttpListenerContext context, int statusCode) {
			try {
				context.Response.StatusCode = statusCode;
				context.Response.ContentLength64 = 0;
				context.Response.Close();
			}
			catch (Exception) {
			}
		}

		static async Task RespondJsonAsync(HttpListenerContext context, int statusCode, string json) {
			var bytes = Encoding.UTF8.GetBytes(json);
			try {
				context.Response.StatusCode = statusCode;
				context.Response.ContentType = "application/json; charset=utf-8";
				context.Response.ContentLength64 = bytes.Length;
				await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
			}
			catch (Exception) {
				// Client disconnected mid-write.
			}
			finally {
				try {
					context.Response.Close();
				}
				catch (Exception) {
				}
			}
		}

		static Task RespondRpcErrorAsync(HttpListenerContext context, int statusCode, int code, string message) =>
			RespondJsonAsync(context, statusCode, McpJson.Serialize(JsonRpcResponse.Fail(null, code, message)));

		public void Dispose() => Stop();
	}
}
