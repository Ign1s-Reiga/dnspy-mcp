using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DnSpyMCP.Protocol {
	static class McpConstants {
		public const string LatestProtocolVersion = "2025-06-18";

		/// <summary>Newest first. An unknown version from the client falls back to the newest.</summary>
		public static readonly string[] SupportedProtocolVersions = {
			"2025-06-18",
			"2025-03-26",
			"2024-11-05",
		};

		public const string ServerName = "dnspy-mcp";
		public const string ServerVersion = "1.0.0";

		public const string SessionIdHeader = "Mcp-Session-Id";
		public const string ProtocolVersionHeader = "MCP-Protocol-Version";
	}

	sealed class Implementation {
		[JsonPropertyName("name")]
		public string Name { get; set; } = string.Empty;

		[JsonPropertyName("title")]
		public string? Title { get; set; }

		[JsonPropertyName("version")]
		public string Version { get; set; } = string.Empty;
	}

	sealed class ToolsCapability {
		[JsonPropertyName("listChanged")]
		public bool ListChanged { get; set; }
	}

	sealed class ServerCapabilities {
		[JsonPropertyName("tools")]
		public ToolsCapability? Tools { get; set; }
	}

	sealed class InitializeResult {
		[JsonPropertyName("protocolVersion")]
		public string ProtocolVersion { get; set; } = McpConstants.LatestProtocolVersion;

		[JsonPropertyName("capabilities")]
		public ServerCapabilities Capabilities { get; set; } = new ServerCapabilities();

		[JsonPropertyName("serverInfo")]
		public Implementation ServerInfo { get; set; } = new Implementation();

		[JsonPropertyName("instructions")]
		public string? Instructions { get; set; }
	}

	sealed class ToolDescriptor {
		[JsonPropertyName("name")]
		public string Name { get; set; } = string.Empty;

		[JsonPropertyName("title")]
		public string? Title { get; set; }

		[JsonPropertyName("description")]
		public string Description { get; set; } = string.Empty;

		[JsonPropertyName("inputSchema")]
		public JsonNode InputSchema { get; set; } = new JsonObject();
	}

	sealed class ListToolsResult {
		[JsonPropertyName("tools")]
		public List<ToolDescriptor> Tools { get; set; } = new List<ToolDescriptor>();
	}

	sealed class TextContent {
		[JsonPropertyName("type")]
		public string Type { get; set; } = "text";

		[JsonPropertyName("text")]
		public string Text { get; set; } = string.Empty;
	}

	sealed class CallToolResult {
		[JsonPropertyName("content")]
		public List<TextContent> Content { get; set; } = new List<TextContent>();

		[JsonPropertyName("structuredContent")]
		public JsonNode? StructuredContent { get; set; }

		[JsonPropertyName("isError")]
		public bool IsError { get; set; }

		public static CallToolResult Text(string text) =>
			new CallToolResult { Content = { new TextContent { Text = text } } };

		/// <summary>
		/// Renders a JSON payload as text content. We deliberately do not also set
		/// structuredContent: none of these tools declare an outputSchema, and duplicating the
		/// payload would double the size of every response for no benefit.
		/// </summary>
		public static CallToolResult Json(JsonNode? node) {
			var text = node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "null";
			return new CallToolResult { Content = { new TextContent { Text = text } } };
		}

		public static CallToolResult Error(string message) =>
			new CallToolResult { Content = { new TextContent { Text = message } }, IsError = true };
	}
}
