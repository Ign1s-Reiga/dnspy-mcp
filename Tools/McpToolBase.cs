using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Tools {
	abstract class McpToolBase : IMcpTool {
		protected McpToolBase(Host.DnSpyWorkspace workspace, McpSettings settings) {
			Workspace = workspace;
			Settings = settings;
		}

		protected Host.DnSpyWorkspace Workspace { get; }
		protected McpSettings Settings { get; }

		public abstract string Name { get; }
		public abstract string Description { get; }
		public abstract JsonObject InputSchema { get; }
		public abstract Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken);

		/// <summary>
		/// Keeps a single decompiled type from blowing past the model's context window. The cut is
		/// announced in the text so nobody mistakes a truncated file for a complete one.
		/// </summary>
		protected string Truncate(string text) {
			var limit = Settings.MaxResponseCharacters;
			if (limit <= 0 || text.Length <= limit)
				return text;
			return text.Substring(0, limit) +
				$"\n\n// ---- truncated: {text.Length - limit:N0} more characters. " +
				"Raise 'Max response chars' in Options -> MCP Server, or request a single member instead. ----";
		}

		protected static JsonObject Ok(JsonNode payload) => payload as JsonObject ?? new JsonObject { ["result"] = payload };
	}

	/// <summary>Turns dnlib metadata into the small JSON shapes the tools hand back.</summary>
	static class MetadataJson {
		public static string Text(UTF8String? value) => UTF8String.ToSystemStringOrEmpty(value);

		public static string Token(IMDTokenProvider member) => "0x" + member.MDToken.Raw.ToString("X8");

		public static string TypeKind(TypeDef type) {
			if (type.IsInterface)
				return "interface";
			if (type.IsEnum)
				return "enum";
			if (type.IsDelegate)
				return "delegate";
			if (type.IsValueType)
				return "struct";
			return "class";
		}

		public static string Visibility(TypeDef type) {
			if (type.IsNested)
				return type.IsNestedPublic ? "public"
					: type.IsNestedFamily ? "protected"
					: type.IsNestedAssembly ? "internal"
					: type.IsNestedFamilyOrAssembly ? "protected internal"
					: type.IsNestedFamilyAndAssembly ? "private protected"
					: "private";
			return type.IsPublic ? "public" : "internal";
		}

		public static string Visibility(MethodDef method) =>
			method.IsPublic ? "public"
			: method.IsFamily ? "protected"
			: method.IsAssembly ? "internal"
			: method.IsFamilyOrAssembly ? "protected internal"
			: method.IsFamilyAndAssembly ? "private protected"
			: "private";

		public static string Visibility(FieldDef field) =>
			field.IsPublic ? "public"
			: field.IsFamily ? "protected"
			: field.IsAssembly ? "internal"
			: field.IsFamilyOrAssembly ? "protected internal"
			: field.IsFamilyAndAssembly ? "private protected"
			: "private";

		public static JsonObject Type(TypeDef type) => new JsonObject {
			["fullName"] = type.FullName,
			["namespace"] = Text(type.Namespace),
			["name"] = Text(type.Name),
			["kind"] = TypeKind(type),
			["visibility"] = Visibility(type),
			["baseType"] = type.BaseType?.FullName,
			["token"] = Token(type),
			["assembly"] = Text(type.Module?.Assembly?.Name),
			["isAbstract"] = type.IsAbstract,
			["isSealed"] = type.IsSealed,
			["isNested"] = type.IsNested,
		};

		public static JsonObject Method(MethodDef method) => new JsonObject {
			["name"] = Text(method.Name),
			["signature"] = method.FullName,
			["returnType"] = method.MethodSig?.RetType?.FullName,
			// Parameters includes the hidden 'this' for instance methods; IsNormalMethodParameter
			// filters it (and the return parameter) back out.
			["parameters"] = new JsonArray(method.Parameters
				.Where(p => p.IsNormalMethodParameter)
				.Select(p => (JsonNode)new JsonObject {
					["name"] = Text(p.Name),
					["type"] = p.Type?.FullName,
				}).ToArray()),
			["visibility"] = Visibility(method),
			["isStatic"] = method.IsStatic,
			["isAbstract"] = method.IsAbstract,
			["isVirtual"] = method.IsVirtual,
			["isConstructor"] = method.IsConstructor,
			["hasBody"] = method.HasBody,
			["token"] = Token(method),
		};

		public static JsonObject Field(FieldDef field) => new JsonObject {
			["name"] = Text(field.Name),
			["type"] = field.FieldType?.FullName,
			["visibility"] = Visibility(field),
			["isStatic"] = field.IsStatic,
			["isLiteral"] = field.IsLiteral,
			["isInitOnly"] = field.IsInitOnly,
			["constant"] = field.Constant?.Value?.ToString(),
			["token"] = Token(field),
		};

		public static JsonObject Property(PropertyDef property) => new JsonObject {
			["name"] = Text(property.Name),
			["type"] = property.PropertySig?.RetType?.FullName,
			["hasGetter"] = property.GetMethod is not null,
			["hasSetter"] = property.SetMethod is not null,
			["isStatic"] = property.GetMethod?.IsStatic ?? property.SetMethod?.IsStatic ?? false,
			["token"] = Token(property),
		};

		public static JsonObject Event(EventDef @event) => new JsonObject {
			["name"] = Text(@event.Name),
			["type"] = @event.EventType?.FullName,
			["token"] = Token(@event),
		};
	}
}
