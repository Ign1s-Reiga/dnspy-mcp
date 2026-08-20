using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DnSpyMCP.Protocol;

namespace DnSpyMCP.Tools {
	/// <summary>
	/// One MCP tool. Implementations are discovered through MEF, so adding a tool is a matter of
	/// dropping in a new class with <c>[Export(typeof(IMcpTool))]</c>.
	/// </summary>
	interface IMcpTool {
		string Name { get; }
		string Description { get; }
		JsonObject InputSchema { get; }
		Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken);
	}

	/// <summary>Small helpers so tool classes aren't buried in JSON schema boilerplate.</summary>
	static class Schema {
		public static JsonObject Object(params (string Name, JsonObject Property, bool Required)[] properties) {
			var props = new JsonObject();
			var required = new JsonArray();
			foreach (var (name, property, isRequired) in properties) {
				props[name] = property;
				if (isRequired)
					required.Add(name);
			}
			var schema = new JsonObject {
				["type"] = "object",
				["properties"] = props,
			};
			if (required.Count > 0)
				schema["required"] = required;
			return schema;
		}

		public static JsonObject String(string description, string? @default = null) {
			var o = new JsonObject { ["type"] = "string", ["description"] = description };
			if (@default is not null)
				o["default"] = @default;
			return o;
		}

		public static JsonObject Enum(string description, IEnumerable<string> values, string? @default = null) {
			var arr = new JsonArray();
			foreach (var v in values)
				arr.Add(v);
			var o = new JsonObject { ["type"] = "string", ["description"] = description, ["enum"] = arr };
			if (@default is not null)
				o["default"] = @default;
			return o;
		}

		public static JsonObject Integer(string description, int? @default = null, int? minimum = null) {
			var o = new JsonObject { ["type"] = "integer", ["description"] = description };
			if (@default is not null)
				o["default"] = @default.Value;
			if (minimum is not null)
				o["minimum"] = minimum.Value;
			return o;
		}

		public static JsonObject Boolean(string description, bool? @default = null) {
			var o = new JsonObject { ["type"] = "boolean", ["description"] = description };
			if (@default is not null)
				o["default"] = @default.Value;
			return o;
		}
	}

	/// <summary>Lenient reads of the <c>arguments</c> object of a <c>tools/call</c> request.</summary>
	static class Args {
		public static string? GetString(JsonElement args, string name) {
			if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
				return null;
			return value.ValueKind switch {
				JsonValueKind.String => value.GetString(),
				JsonValueKind.Null or JsonValueKind.Undefined => null,
				_ => value.ToString(),
			};
		}

		public static string GetRequiredString(JsonElement args, string name) {
			var value = GetString(args, name);
			if (string.IsNullOrEmpty(value))
				throw new McpToolException($"Missing required argument '{name}'.");
			return value!;
		}

		public static int GetInt(JsonElement args, string name, int fallback) {
			if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
				return fallback;
			if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
				return number;
			if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
				return parsed;
			return fallback;
		}

		public static bool GetBool(JsonElement args, string name, bool fallback) {
			if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
				return fallback;
			return value.ValueKind switch {
				JsonValueKind.True => true,
				JsonValueKind.False => false,
				JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) ? parsed : fallback,
				_ => fallback,
			};
		}
	}

	/// <summary>Thrown for bad input or a miss during lookup; surfaced as an MCP tool error, not a transport error.</summary>
	sealed class McpToolException : System.Exception {
		public McpToolException(string message) : base(message) { }
	}
}
