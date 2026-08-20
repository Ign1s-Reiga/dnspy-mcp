using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;
using DnSpyMCP.Tools;
using DnSpyMCP.Transport;

namespace SmokeTest {
	sealed class EchoTool : IMcpTool {
		public string Name => "echo";
		public string Description => "Echoes its input.";
		public JsonObject InputSchema => Schema.Object(("text", Schema.String("Text to echo."), true));
		public Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken ct) =>
			Task.FromResult(CallToolResult.Text("echo: " + Args.GetRequiredString(arguments, "text")));
	}

	static class Program {
		static int passed, failed;
		const int Port = 5199;
		static readonly string Base = $"http://127.0.0.1:{Port}";

		static void Check(string name, bool ok, string? detail = null) {
			if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); }
			else { failed++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  -- " + detail)}"); }
		}

		static async Task<int> Main() {
			Logger.Sink = (level, line) => Console.WriteLine($"        [{level}] {line}");

			var settings = new McpSettings { Port = Port, BindAddress = "127.0.0.1", AutoStart = false };
			var dispatcher = new McpDispatcher(new IMcpTool[] { new EchoTool() });
			using var server = new McpHttpServer(dispatcher, settings);

			Console.WriteLine("== starting server ==");
			try {
				server.Start();
			}
			catch (Exception ex) {
				Console.WriteLine("FATAL: could not bind: " + ex.Message);
				return 2;
			}
			Check("HttpListener binds 127.0.0.1 without elevation", server.IsRunning);

			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

			Console.WriteLine("== /health ==");
			var health = await http.GetAsync(Base + "/health");
			var healthBody = await health.Content.ReadAsStringAsync();
			Check("GET /health -> 200", (int)health.StatusCode == 200, healthBody);
			Check("health reports the tool", healthBody.Contains("\"tools\":1"), healthBody);
			Check("health reports the assembly version",
				McpConstants.ServerVersion != "0.0.0" && healthBody.Contains($"\"version\":\"{McpConstants.ServerVersion}\""),
				McpConstants.ServerVersion + " / " + healthBody);

			Console.WriteLine("== streamable http: initialize ==");
			var initReq = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent(
					"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}""",
					Encoding.UTF8, "application/json"),
			};
			initReq.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
			var init = await http.SendAsync(initReq);
			var initBody = await init.Content.ReadAsStringAsync();
			Check("POST /mcp initialize -> 200", (int)init.StatusCode == 200, initBody);

			string? sessionId = init.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? FirstOf(ids) : null;
			Check("initialize returns Mcp-Session-Id", !string.IsNullOrEmpty(sessionId), sessionId);
			Check("initialize echoes the requested protocol version",
				initBody.Contains("\"protocolVersion\":\"2025-03-26\""), initBody);
			Check("initialize advertises tools capability", initBody.Contains("\"tools\""), initBody);
			Check("initialize response is a single object, not an array", initBody.TrimStart().StartsWith("{"), initBody);

			Console.WriteLine("== streamable http: notification -> 202 ==");
			var noteReq = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json"),
			};
			noteReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
			var note = await http.SendAsync(noteReq);
			Check("notification -> 202 Accepted", (int)note.StatusCode == 202, ((int)note.StatusCode).ToString());
			Check("notification body is empty", (await note.Content.ReadAsStringAsync()).Length == 0);

			Console.WriteLine("== streamable http: tools/list + tools/call ==");
			var listBody = await PostJson(http, sessionId, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
			Check("tools/list contains 'echo'", listBody.Contains("\"echo\""), listBody);
			Check("tools/list carries the input schema", listBody.Contains("\"inputSchema\""), listBody);

			var callBody = await PostJson(http, sessionId, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo","arguments":{"text":"hi"}}}""");
			Check("tools/call runs the tool", callBody.Contains("echo: hi"), callBody);

			var badCall = await PostJson(http, sessionId, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"echo","arguments":{}}}""");
			Check("missing argument -> isError result, not a protocol error",
				badCall.Contains("\"isError\":true") && !badCall.Contains("\"error\""), badCall);

			var unknown = await PostJson(http, sessionId, """{"jsonrpc":"2.0","id":5,"method":"no/such/method"}""");
			Check("unknown method -> -32601", unknown.Contains("-32601"), unknown);

			var pingBody = await PostJson(http, sessionId, """{"jsonrpc":"2.0","id":6,"method":"ping"}""");
			Check("ping -> empty result", pingBody.Contains("\"result\":{}"), pingBody);

			Console.WriteLine("== streamable http: batch ==");
			var batch = await PostJson(http, sessionId, """[{"jsonrpc":"2.0","id":7,"method":"ping"},{"jsonrpc":"2.0","id":8,"method":"ping"}]""");
			Check("batch request -> array response", batch.TrimStart().StartsWith("["), batch);

			Console.WriteLine("== streamable http: malformed json ==");
			var badReq = new StringContent("{ not json", Encoding.UTF8, "application/json");
			var bad = await http.PostAsync(Base + "/mcp", badReq);
			Check("malformed body -> 400 with -32700", (int)bad.StatusCode == 400 && (await bad.Content.ReadAsStringAsync()).Contains("-32700"));

			Console.WriteLine("== streamable http: unknown session ==");
			var ghostReq = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":9,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			ghostReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", "0123456789abcdef0123456789abcdef");
			var ghost = await http.SendAsync(ghostReq);
			Check("unknown session id -> 404", (int)ghost.StatusCode == 404, ((int)ghost.StatusCode).ToString());

			Console.WriteLine("== streamable http: SSE-only Accept ==");
			var sseOnly = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":10,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			sseOnly.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
			sseOnly.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
			var sseResp = await http.SendAsync(sseOnly, HttpCompletionOption.ResponseHeadersRead);
			var sseText = await sseResp.Content.ReadAsStringAsync();
			Check("Accept: text/event-stream only -> SSE response",
				sseResp.Content.Headers.ContentType?.MediaType == "text/event-stream" && sseText.Contains("event: message"),
				sseResp.Content.Headers.ContentType?.MediaType + " / " + sseText.Replace("\n", "\\n"));

			Console.WriteLine("== streamable http: GET stream ==");
			var getStream = new HttpRequestMessage(HttpMethod.Get, Base + "/mcp");
			getStream.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
			getStream.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
			using (var streamResp = await http.SendAsync(getStream, HttpCompletionOption.ResponseHeadersRead)) {
				Check("GET /mcp opens an event stream",
					(int)streamResp.StatusCode == 200 && streamResp.Content.Headers.ContentType?.MediaType == "text/event-stream",
					(int)streamResp.StatusCode + " " + streamResp.Content.Headers.ContentType?.MediaType);

				// Reconnecting on the same session takes over the stream instead of being refused.
				var second = new HttpRequestMessage(HttpMethod.Get, Base + "/mcp");
				second.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
				second.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
				var secondResp = await http.SendAsync(second, HttpCompletionOption.ResponseHeadersRead);
				Check("reconnecting GET on the same session takes over the stream",
					(int)secondResp.StatusCode == 200 && secondResp.Content.Headers.ContentType?.MediaType == "text/event-stream",
					((int)secondResp.StatusCode).ToString());
				secondResp.Dispose();
			}

			var noAccept = new HttpRequestMessage(HttpMethod.Get, Base + "/mcp");
			noAccept.Headers.TryAddWithoutValidation("Accept", "application/json");
			var noAcceptResp = await http.SendAsync(noAccept);
			Check("GET /mcp without event-stream Accept -> 406", (int)noAcceptResp.StatusCode == 406, ((int)noAcceptResp.StatusCode).ToString());

			Console.WriteLine("== legacy http+sse ==");
			await TestLegacySse(http);

			Console.WriteLine("== DELETE /mcp ==");
			var del = new HttpRequestMessage(HttpMethod.Delete, Base + "/mcp");
			del.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
			var delResp = await http.SendAsync(del);
			Check("DELETE with a live session -> 204", (int)delResp.StatusCode == 204, ((int)delResp.StatusCode).ToString());

			Console.WriteLine("== origin validation ==");
			var evil = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":11,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			evil.Headers.TryAddWithoutValidation("Origin", "http://evil.example.com");
			var evilResp = await http.SendAsync(evil);
			Check("non-local Origin -> 403", (int)evilResp.StatusCode == 403, ((int)evilResp.StatusCode).ToString());

			var friendly = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":12,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			friendly.Headers.TryAddWithoutValidation("Origin", "http://localhost:6274");
			var friendlyResp = await http.SendAsync(friendly);
			Check("localhost Origin allowed (MCP Inspector)", (int)friendlyResp.StatusCode == 200, ((int)friendlyResp.StatusCode).ToString());

			Console.WriteLine("== bearer token ==");
			settings.AuthToken = "s3cret";
			var noAuth = await http.PostAsync(Base + "/mcp", new StringContent("""{"jsonrpc":"2.0","id":13,"method":"ping"}""", Encoding.UTF8, "application/json"));
			Check("token set, no header -> 401", (int)noAuth.StatusCode == 401, ((int)noAuth.StatusCode).ToString());

			var withAuth = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":14,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			withAuth.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "s3cret");
			var withAuthResp = await http.SendAsync(withAuth);
			Check("correct bearer token -> 200", (int)withAuthResp.StatusCode == 200, ((int)withAuthResp.StatusCode).ToString());

			var wrongAuth = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") {
				Content = new StringContent("""{"jsonrpc":"2.0","id":15,"method":"ping"}""", Encoding.UTF8, "application/json"),
			};
			wrongAuth.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-length-token");
			var wrongAuthResp = await http.SendAsync(wrongAuth);
			Check("wrong bearer token -> 401 (no length-mismatch crash)", (int)wrongAuthResp.StatusCode == 401, ((int)wrongAuthResp.StatusCode).ToString());
			settings.AuthToken = "";

			Console.WriteLine("== stop / restart ==");
			server.Stop();
			Check("Stop() releases the port", !server.IsRunning);
			server.Start();
			Check("Start() rebinds after Stop()", server.IsRunning);
			server.Stop();

			Console.WriteLine();
			Console.WriteLine($"== {passed} passed, {failed} failed ==");
			return failed == 0 ? 0 : 1;
		}

		static async Task TestLegacySse(HttpClient http) {
			var request = new HttpRequestMessage(HttpMethod.Get, Base + "/sse");
			request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
			var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
			Check("GET /sse -> 200 text/event-stream",
				(int)response.StatusCode == 200 && response.Content.Headers.ContentType?.MediaType == "text/event-stream");

			var stream = await response.Content.ReadAsStreamAsync();
			var reader = new StreamReader(stream, Encoding.UTF8);

			var endpoint = await ReadEventAsync(reader, TimeSpan.FromSeconds(5));
			Check("first SSE event is 'endpoint'", endpoint.Name == "endpoint", endpoint.Name + " / " + endpoint.Data);
			Check("endpoint points at /messages?sessionId=",
				endpoint.Data.StartsWith("/messages?sessionId="), endpoint.Data);

			var post = await http.PostAsync(Base + endpoint.Data,
				new StringContent("""{"jsonrpc":"2.0","id":100,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
			Check("POST /messages -> 202 Accepted", (int)post.StatusCode == 202, ((int)post.StatusCode).ToString());

			var message = await ReadEventAsync(reader, TimeSpan.FromSeconds(10));
			Check("response arrives on the SSE stream",
				message.Name == "message" && message.Data.Contains("\"echo\""), message.Name + " / " + message.Data);

			var orphan = await http.PostAsync(Base + "/messages?sessionId=deadbeef",
				new StringContent("""{"jsonrpc":"2.0","id":101,"method":"ping"}""", Encoding.UTF8, "application/json"));
			Check("POST /messages with an unknown session -> 404", (int)orphan.StatusCode == 404, ((int)orphan.StatusCode).ToString());

			reader.Dispose();
			response.Dispose();
		}

		static async Task<(string Name, string Data)> ReadEventAsync(StreamReader reader, TimeSpan timeout) {
			using var cts = new CancellationTokenSource(timeout);
			var name = string.Empty;
			var data = new StringBuilder();
			while (true) {
				var lineTask = reader.ReadLineAsync();
				var completed = await Task.WhenAny(lineTask, Task.Delay(timeout, cts.Token));
				if (completed != (Task)lineTask)
					return ("<timeout>", data.ToString());
				var line = await lineTask;
				if (line is null)
					return ("<eof>", data.ToString());
				if (line.StartsWith(":"))
					continue;  // keep-alive comment
				if (line.Length == 0) {
					if (name.Length > 0 || data.Length > 0)
						return (name, data.ToString());
					continue;
				}
				if (line.StartsWith("event: "))
					name = line.Substring(7);
				else if (line.StartsWith("data: "))
					data.Append(line.Substring(6));
			}
		}

		static async Task<string> PostJson(HttpClient http, string? sessionId, string json) {
			var content = new StringContent(json, Encoding.UTF8, "application/json");
			var request = new HttpRequestMessage(HttpMethod.Post, Base + "/mcp") { Content = content };
			request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
			if (!string.IsNullOrEmpty(sessionId))
				request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
			var response = await http.SendAsync(request);
			return await response.Content.ReadAsStringAsync();
		}

		static string? FirstOf(IEnumerable<string> values) {
			foreach (var v in values)
				return v;
			return null;
		}
	}
}
