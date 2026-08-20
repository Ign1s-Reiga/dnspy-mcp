using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using DnSpyMCP.Host;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Tools {
	[Export(typeof(IMcpTool))]
	sealed class ListAssembliesTool : McpToolBase {
		[ImportingConstructor]
		ListAssembliesTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_assemblies";

		public override string Description =>
			"Lists every assembly and module currently open in dnSpy, with its file path, version and " +
			"metadata token count. Start here: the names returned are what every other tool's " +
			"'assembly' argument accepts.";

		public override JsonObject InputSchema => Schema.Object();

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var modules = await Workspace.GetDistinctModulesAsync().ConfigureAwait(false);
			var list = new JsonArray();

			foreach (var (document, module) in modules) {
				var assembly = module.Assembly;
				list.Add(new JsonObject {
					["name"] = MetadataJson.Text(assembly?.Name),
					["fullName"] = assembly?.FullName,
					["version"] = assembly?.Version?.ToString(),
					["moduleName"] = MetadataJson.Text(module.Name),
					["path"] = document.Filename,
					["runtimeVersion"] = module.RuntimeVersion,
					["isManifestModule"] = assembly?.ManifestModule == module,
					["topLevelTypes"] = module.Types.Count,
					["autoLoaded"] = document.IsAutoLoaded,
				});
			}

			return CallToolResult.Json(new JsonObject {
				["count"] = list.Count,
				["assemblies"] = list,
			});
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class LoadAssemblyTool : McpToolBase {
		[ImportingConstructor]
		LoadAssemblyTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "load_assembly";

		public override string Description =>
			"Opens a .NET assembly from disk in dnSpy so the other tools can see it. Returns the same " +
			"shape as one entry of list_assemblies.";

		public override JsonObject InputSchema => Schema.Object(
			("path", Schema.String("Absolute path to the .dll or .exe to open."), true));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var path = Args.GetRequiredString(arguments, "path");
			if (!System.IO.File.Exists(path))
				throw new McpToolException($"'{path}' does not exist.");

			var document = await Workspace.LoadAsync(path).ConfigureAwait(false);
			var module = document.ModuleDef;
			if (module is null)
				throw new McpToolException($"'{path}' opened, but it contains no .NET metadata.");

			return CallToolResult.Json(new JsonObject {
				["name"] = MetadataJson.Text(module.Assembly?.Name),
				["fullName"] = module.Assembly?.FullName,
				["moduleName"] = MetadataJson.Text(module.Name),
				["path"] = document.Filename,
				["topLevelTypes"] = module.Types.Count,
			});
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class ListNamespacesTool : McpToolBase {
		[ImportingConstructor]
		ListNamespacesTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_namespaces";

		public override string Description =>
			"Lists the namespaces in one or all loaded assemblies with the number of types in each. " +
			"Useful for orienting yourself before calling list_types.";

		public override JsonObject InputSchema => Schema.Object(
			("assembly", Schema.String("Assembly, module or file name. Omit to cover every loaded assembly."), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var modules = await Workspace.ResolveModulesAsync(Args.GetString(arguments, "assembly")).ConfigureAwait(false);

			var counts = new Dictionary<string, int>(StringComparer.Ordinal);
			foreach (var module in modules) {
				cancellationToken.ThrowIfCancellationRequested();
				foreach (var type in module.GetTypes()) {
					if (type.IsNested)
						continue;
					var ns = MetadataJson.Text(type.Namespace);
					counts[ns] = counts.TryGetValue(ns, out var current) ? current + 1 : 1;
				}
			}

			var list = new JsonArray();
			foreach (var pair in counts.OrderBy(p => p.Key, StringComparer.Ordinal)) {
				list.Add(new JsonObject {
					["namespace"] = pair.Key.Length == 0 ? "<global>" : pair.Key,
					["typeCount"] = pair.Value,
				});
			}

			return CallToolResult.Json(new JsonObject {
				["count"] = list.Count,
				["namespaces"] = list,
			});
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class ListDecompilersTool : McpToolBase {
		[ImportingConstructor]
		ListDecompilersTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_decompilers";

		public override string Description =>
			"Lists the decompiler back-ends dnSpy has loaded. Pass one of the returned 'name' values " +
			"as the 'language' argument of decompile_type or decompile_method.";

		public override JsonObject InputSchema => Schema.Object();

		public override Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var list = new JsonArray();
			foreach (var decompiler in Workspace.AllDecompilers) {
				list.Add(new JsonObject {
					["name"] = decompiler.UniqueNameUI,
					["genericName"] = decompiler.GenericNameUI,
					["fileExtension"] = decompiler.FileExtension,
					["guid"] = decompiler.UniqueGuid.ToString(),
				});
			}
			return Task.FromResult(CallToolResult.Json(new JsonObject {
				["count"] = list.Count,
				["decompilers"] = list,
			}));
		}
	}
}
