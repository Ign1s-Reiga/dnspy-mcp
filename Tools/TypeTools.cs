using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using DnSpyMCP.Host;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Tools {
	[Export(typeof(IMcpTool))]
	sealed class ListTypesTool : McpToolBase {
		[ImportingConstructor]
		ListTypesTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_types";

		public override string Description =>
			"Lists types in the loaded assemblies, optionally filtered by namespace and by a substring " +
			"of the name. Results are paged; the response reports the total so you can walk it with " +
			"'offset'.";

		public override JsonObject InputSchema => Schema.Object(
			("assembly", Schema.String("Assembly, module or file name. Omit to cover every loaded assembly."), false),
			("namespace", Schema.String("Exact namespace to list. Use '<global>' for the global namespace."), false),
			("filter", Schema.String("Case-insensitive substring the type name must contain."), false),
			("includeNested", Schema.Boolean("Include nested types.", false), false),
			("limit", Schema.Integer("Maximum types to return.", 200, 1), false),
			("offset", Schema.Integer("Number of matches to skip.", 0, 0), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var modules = await Workspace.ResolveModulesAsync(Args.GetString(arguments, "assembly")).ConfigureAwait(false);
			var wantedNamespace = Args.GetString(arguments, "namespace");
			if (string.Equals(wantedNamespace, "<global>", StringComparison.Ordinal))
				wantedNamespace = string.Empty;
			var filter = Args.GetString(arguments, "filter");
			var includeNested = Args.GetBool(arguments, "includeNested", false);
			var limit = Math.Max(1, Args.GetInt(arguments, "limit", 200));
			var offset = Math.Max(0, Args.GetInt(arguments, "offset", 0));

			var total = 0;
			var list = new JsonArray();
			foreach (var module in modules) {
				cancellationToken.ThrowIfCancellationRequested();
				foreach (var type in module.GetTypes()) {
					if (!includeNested && type.IsNested)
						continue;
					if (wantedNamespace is not null && !string.Equals(MetadataJson.Text(type.Namespace), wantedNamespace, StringComparison.Ordinal))
						continue;
					if (!string.IsNullOrEmpty(filter) && MetadataJson.Text(type.Name).IndexOf(filter!, StringComparison.OrdinalIgnoreCase) < 0)
						continue;

					total++;
					if (total <= offset || list.Count >= limit)
						continue;
					list.Add(MetadataJson.Type(type));
				}
			}

			return CallToolResult.Json(new JsonObject {
				["total"] = total,
				["offset"] = offset,
				["returned"] = list.Count,
				["types"] = list,
			});
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class ListMembersTool : McpToolBase {
		[ImportingConstructor]
		ListMembersTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_members";

		public override string Description =>
			"Lists the methods, fields, properties, events and nested types declared on one type, each " +
			"with its metadata token. Cheaper than decompiling when you only need to know what a type " +
			"contains or to pick an overload.";

		public override JsonObject InputSchema => Schema.Object(
			("type", Schema.String("Type name. Full name ('System.Text.StringBuilder'), nested name ('Outer/Nested' or 'Outer+Nested') or a bare name when unambiguous."), true),
			("assembly", Schema.String("Assembly, module or file name to search in."), false),
			("kinds", Schema.String("Comma-separated subset of: methods, fields, properties, events, nestedTypes. Defaults to all."), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var type = await Workspace.FindTypeAsync(Args.GetString(arguments, "assembly"), Args.GetRequiredString(arguments, "type")).ConfigureAwait(false);

			var kinds = Args.GetString(arguments, "kinds");
			bool Wants(string kind) => string.IsNullOrEmpty(kinds) ||
				kinds!.Split(',').Any(k => string.Equals(k.Trim(), kind, StringComparison.OrdinalIgnoreCase));

			var result = new JsonObject {
				["type"] = MetadataJson.Type(type),
				["interfaces"] = new JsonArray(type.Interfaces.Select(i => (JsonNode)(i.Interface?.FullName ?? "?")).ToArray()),
			};

			if (Wants("methods"))
				result["methods"] = new JsonArray(type.Methods.Select(m => (JsonNode)MetadataJson.Method(m)).ToArray());
			if (Wants("fields"))
				result["fields"] = new JsonArray(type.Fields.Select(f => (JsonNode)MetadataJson.Field(f)).ToArray());
			if (Wants("properties"))
				result["properties"] = new JsonArray(type.Properties.Select(p => (JsonNode)MetadataJson.Property(p)).ToArray());
			if (Wants("events"))
				result["events"] = new JsonArray(type.Events.Select(e => (JsonNode)MetadataJson.Event(e)).ToArray());
			if (Wants("nestedTypes"))
				result["nestedTypes"] = new JsonArray(type.NestedTypes.Select(n => (JsonNode)MetadataJson.Type(n)).ToArray());

			return CallToolResult.Json(result);
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class SearchMembersTool : McpToolBase {
		[ImportingConstructor]
		SearchMembersTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "search_members";

		public override string Description =>
			"Searches type and member names across the loaded assemblies by substring or regular " +
			"expression. This is the tool to reach for when you know roughly what something is called " +
			"but not where it lives.";

		public override JsonObject InputSchema => Schema.Object(
			("query", Schema.String("Text to look for in the member name."), true),
			("kind", Schema.Enum("What to search.", new[] { "any", "type", "method", "field", "property", "event" }, "any"), false),
			("assembly", Schema.String("Assembly, module or file name to search in. Omit to search everything."), false),
			("regex", Schema.Boolean("Treat 'query' as a .NET regular expression.", false), false),
			("matchCase", Schema.Boolean("Case-sensitive matching.", false), false),
			("limit", Schema.Integer("Maximum matches to return.", 100, 1), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var query = Args.GetRequiredString(arguments, "query");
			var kind = Args.GetString(arguments, "kind") ?? "any";
			var useRegex = Args.GetBool(arguments, "regex", false);
			var matchCase = Args.GetBool(arguments, "matchCase", false);
			var limit = Math.Max(1, Args.GetInt(arguments, "limit", 100));
			var modules = await Workspace.ResolveModulesAsync(Args.GetString(arguments, "assembly")).ConfigureAwait(false);

			Regex? regex = null;
			if (useRegex) {
				try {
					regex = new Regex(query, matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
				}
				catch (ArgumentException ex) {
					throw new McpToolException($"'{query}' is not a valid regular expression: {ex.Message}");
				}
			}
			var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

			bool IsMatch(string name) => regex is not null
				? regex.IsMatch(name)
				: name.IndexOf(query, comparison) >= 0;

			bool Searching(string what) => string.Equals(kind, "any", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(kind, what, StringComparison.OrdinalIgnoreCase);

			var matches = new JsonArray();
			var total = 0;

			void Add(string memberKind, string name, string declaringType, string signature, IMDTokenProvider member, ModuleDef module) {
				total++;
				if (matches.Count >= limit)
					return;
				matches.Add(new JsonObject {
					["kind"] = memberKind,
					["name"] = name,
					["declaringType"] = declaringType,
					["signature"] = signature,
					["token"] = MetadataJson.Token(member),
					["assembly"] = MetadataJson.Text(module.Assembly?.Name),
				});
			}

			foreach (var module in modules) {
				foreach (var type in module.GetTypes()) {
					cancellationToken.ThrowIfCancellationRequested();

					if (Searching("type") && IsMatch(MetadataJson.Text(type.Name)))
						Add("type", MetadataJson.Text(type.Name), type.FullName, type.FullName, type, module);

					if (Searching("method")) {
						foreach (var method in type.Methods) {
							if (IsMatch(MetadataJson.Text(method.Name)))
								Add("method", MetadataJson.Text(method.Name), type.FullName, method.FullName, method, module);
						}
					}
					if (Searching("field")) {
						foreach (var field in type.Fields) {
							if (IsMatch(MetadataJson.Text(field.Name)))
								Add("field", MetadataJson.Text(field.Name), type.FullName, field.FullName, field, module);
						}
					}
					if (Searching("property")) {
						foreach (var property in type.Properties) {
							if (IsMatch(MetadataJson.Text(property.Name)))
								Add("property", MetadataJson.Text(property.Name), type.FullName, property.FullName, property, module);
						}
					}
					if (Searching("event")) {
						foreach (var @event in type.Events) {
							if (IsMatch(MetadataJson.Text(@event.Name)))
								Add("event", MetadataJson.Text(@event.Name), type.FullName, @event.FullName, @event, module);
						}
					}
				}
			}

			return CallToolResult.Json(new JsonObject {
				["total"] = total,
				["returned"] = matches.Count,
				["truncated"] = total > matches.Count,
				["matches"] = matches,
			});
		}
	}
}
