using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DnSpyMCP.Tools;
using DnSpyMCP.Transport;

namespace DnSpyMCP.Protocol {
	/// <summary>
	/// Transport-independent MCP method handling. Both the Streamable HTTP and the legacy HTTP+SSE
	/// endpoints funnel their JSON-RPC messages through here.
	/// </summary>
	[Export(typeof(McpDispatcher))]
	sealed class McpDispatcher {
		const string Instructions =
			"This server exposes the assemblies currently open in dnSpy. Start with list_assemblies to " +
			"see what is loaded, then narrow down with list_namespaces / list_types / search_members, " +
			"and finally read code with decompile_type, decompile_method or get_method_il. Every tool " +
			"that takes an 'assembly' argument accepts the assembly's simple name, its module name or " +
			"its file name; omitting it searches all loaded assemblies.";

		readonly Dictionary<string, IMcpTool> tools;

		[ImportingConstructor]
		public McpDispatcher([ImportMany] IEnumerable<IMcpTool> tools) {
			this.tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
		}

		public int ToolCount => tools.Count;

		/// <summary>
		/// Handles one message. Returns null for notifications, which by definition get no response.
		/// </summary>
		public async Task<JsonRpcResponse?> DispatchAsync(JsonRpcRequest request, McpSession session, CancellationToken cancellationToken) {
			// No method means this is a JSON-RPC response, not a call. We never send requests to the
			// client, so nothing here is waiting on one: drop it instead of answering with an error.
			if (request.Method is null)
				return null;

			try {
				switch (request.Method) {
				case "initialize":
					return JsonRpcResponse.Ok(request.Id, Initialize(request, session));

				case "notifications/initialized":
					session.Initialized = true;
					return null;

				case "notifications/cancelled":
				case "notifications/roots/list_changed":
					return null;

				case "ping":
					return JsonRpcResponse.Ok(request.Id, new JsonObject());

				case "tools/list":
					return JsonRpcResponse.Ok(request.Id, ListTools());

				case "tools/call":
					return JsonRpcResponse.Ok(request.Id, await CallToolAsync(request, cancellationToken).ConfigureAwait(false));

				// Not advertised in the capabilities, but several clients probe for them anyway and
				// handle an empty list better than a "method not found".
				case "resources/list":
					return JsonRpcResponse.Ok(request.Id, new JsonObject { ["resources"] = new JsonArray() });
				case "resources/templates/list":
					return JsonRpcResponse.Ok(request.Id, new JsonObject { ["resourceTemplates"] = new JsonArray() });
				case "prompts/list":
					return JsonRpcResponse.Ok(request.Id, new JsonObject { ["prompts"] = new JsonArray() });

				default:
					if (request.IsNotification)
						return null;
					return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.MethodNotFound, $"Unknown method '{request.Method}'.");
				}
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception ex) {
				Logger.Error($"'{request.Method}' failed", ex);
				if (request.IsNotification)
					return null;
				return JsonRpcResponse.Fail(request.Id, JsonRpcErrorCodes.InternalError, ex.Message);
			}
		}

		InitializeResult Initialize(JsonRpcRequest request, McpSession session) {
			var requested = request.Params.HasValue && request.Params.Value.ValueKind == JsonValueKind.Object &&
				request.Params.Value.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String
					? pv.GetString()
					: null;

			// Echo the client's version when we speak it, otherwise steer it to our newest.
			var negotiated = requested is not null && McpConstants.SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal)
				? requested
				: McpConstants.LatestProtocolVersion;
			session.ProtocolVersion = negotiated;

			return new InitializeResult {
				ProtocolVersion = negotiated,
				Capabilities = new ServerCapabilities { Tools = new ToolsCapability { ListChanged = false } },
				ServerInfo = new Implementation {
					Name = McpConstants.ServerName,
					Title = "dnSpy",
					Version = McpConstants.ServerVersion,
				},
				Instructions = Instructions,
			};
		}

		ListToolsResult ListTools() {
			var result = new ListToolsResult();
			foreach (var tool in tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal)) {
				result.Tools.Add(new ToolDescriptor {
					Name = tool.Name,
					Description = tool.Description,
					InputSchema = tool.InputSchema,
				});
			}
			return result;
		}

		async Task<CallToolResult> CallToolAsync(JsonRpcRequest request, CancellationToken cancellationToken) {
			if (!request.Params.HasValue || request.Params.Value.ValueKind != JsonValueKind.Object)
				return CallToolResult.Error("tools/call requires a params object with 'name' and 'arguments'.");

			var parameters = request.Params.Value;
			if (!parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
				return CallToolResult.Error("tools/call requires a tool 'name'.");

			var name = nameElement.GetString()!;
			if (!tools.TryGetValue(name, out var tool)) {
				var known = string.Join(", ", tools.Keys.OrderBy(k => k, StringComparer.Ordinal));
				return CallToolResult.Error($"Unknown tool '{name}'. Available tools: {known}.");
			}

			var arguments = parameters.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind == JsonValueKind.Object
				? argsElement
				: EmptyObject();

			try {
				return await tool.ExecuteAsync(arguments, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (McpToolException ex) {
				// A bad argument or a lookup miss: the model can recover from this, so report it as a
				// tool result rather than a protocol error.
				return CallToolResult.Error(ex.Message);
			}
			catch (Exception ex) {
				Logger.Error($"Tool '{name}' threw", ex);
				return CallToolResult.Error($"{ex.GetType().Name}: {ex.Message}");
			}
		}

		static JsonElement EmptyObject() {
			using var doc = JsonDocument.Parse("{}");
			return doc.RootElement.Clone();
		}
	}
}
