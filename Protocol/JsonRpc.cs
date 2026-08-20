using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DnSpyMCP.Protocol {
	static class JsonRpcErrorCodes {
		public const int ParseError = -32700;
		public const int InvalidRequest = -32600;
		public const int MethodNotFound = -32601;
		public const int InvalidParams = -32602;
		public const int InternalError = -32603;
	}

	/// <summary>
	/// A single incoming JSON-RPC 2.0 message. The same shape covers requests and notifications;
	/// a notification is simply a message without an id.
	/// </summary>
	sealed class JsonRpcRequest {
		[JsonPropertyName("jsonrpc")]
		public string? JsonRpc { get; set; }

		[JsonPropertyName("id")]
		public JsonNode? Id { get; set; }

		[JsonPropertyName("method")]
		public string? Method { get; set; }

		[JsonPropertyName("params")]
		public JsonElement? Params { get; set; }

		[JsonIgnore]
		public bool IsNotification => Id is null;
	}

	sealed class JsonRpcError {
		[JsonPropertyName("code")]
		public int Code { get; set; }

		[JsonPropertyName("message")]
		public string Message { get; set; } = string.Empty;

		[JsonPropertyName("data")]
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public JsonNode? Data { get; set; }
	}

	sealed class JsonRpcResponse {
		[JsonPropertyName("jsonrpc")]
		public string JsonRpc { get; set; } = "2.0";

		/// <summary>Echoed back verbatim. Null is a valid id for errors raised before parsing.</summary>
		[JsonPropertyName("id")]
		public JsonNode? Id { get; set; }

		[JsonPropertyName("result")]
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public object? Result { get; set; }

		[JsonPropertyName("error")]
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public JsonRpcError? Error { get; set; }

		public static JsonRpcResponse Ok(JsonNode? id, object? result) =>
			new JsonRpcResponse { Id = id, Result = result ?? new JsonObject() };

		public static JsonRpcResponse Fail(JsonNode? id, int code, string message, JsonNode? data = null) =>
			new JsonRpcResponse { Id = id, Error = new JsonRpcError { Code = code, Message = message, Data = data } };
	}

	static class McpJson {
		public static readonly JsonSerializerOptions Options = new JsonSerializerOptions {
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
			PropertyNameCaseInsensitive = true,
			// The payloads are inspected by humans as often as by tools; keep them readable.
			WriteIndented = false,
			Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		};

		public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);
	}
}
