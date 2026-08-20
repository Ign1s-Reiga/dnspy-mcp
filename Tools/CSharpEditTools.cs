using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DnSpyMCP.Host;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Tools {
	[Export(typeof(IMcpTool))]
	sealed class PatchMethodCSharpTool : EditToolBase {
		[ImportingConstructor]
		PatchMethodCSharpTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "patch_method_csharp";

		public override string Description =>
			"Replaces a method body with compiled C#. Pass the statements only, not the signature: the " +
			"declaring type's fields and methods are available on 'this' (private ones included), along " +
			"with public members of every other loaded assembly. Prefer this over patch_method_il for " +
			"anything non-trivial. The change is in memory until save_module is called.";

		public override JsonObject InputSchema => Schema.Object(
			MethodIdentitySchema().Concat(new[] {
				("code", Schema.String("The new method body: statements only, no signature and no surrounding braces."), true),
				("showSource", Schema.Boolean("Also return the generated source that was compiled. Useful when the compile fails.", false), false),
			}).ToArray());

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var (method, _) = RequireEditable(await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false));
			var code = Args.GetRequiredString(arguments, "code");
			var showSource = Args.GetBool(arguments, "showSource", false);

			var documents = await Workspace.GetDistinctModulesAsync().ConfigureAwait(false);
			var references = BuildReferenceSet(documents, method.Module);

			CSharpPatchResult result;
			try {
				result = await Task.Run(() => CSharpPatcher.Patch(method, code, references, cancellationToken), cancellationToken).ConfigureAwait(false);
			}
			catch (McpToolException) {
				throw;
			}
			catch (CSharpTypeWriter.UnwritableTypeException ex) {
				throw new McpToolException($"Could not build a compilable mirror of '{method.DeclaringType.FullName}': {ex.Message}. Use patch_method_il instead.");
			}

			var summary = $"recompiled {method.FullName} from C# ({result.InstructionCount} instructions)";
			Workspace.RecordEdit(method.Module, summary);

			var text = new StringBuilder();
			text.Append("OK: ").AppendLine(summary);
			foreach (var warning in result.Warnings)
				text.Append("warning: ").AppendLine(warning);
			text.AppendLine();
			text.AppendLine("The change is in memory only. Call save_module to write it to disk.");
			text.AppendLine();
			text.AppendLine("--- decompiled back from the new IL ---");
			try {
				var decompiler = Workspace.ResolveDecompiler("C#");
				text.AppendLine(DnSpyWorkspace.Decompile(decompiler, method, cancellationToken));
			}
			catch (Exception ex) {
				text.AppendLine($"(could not decompile for verification: {ex.Message})");
			}
			if (showSource) {
				text.AppendLine("--- generated source ---");
				text.AppendLine(result.GeneratedSource);
			}
			return CallToolResult.Text(Truncate(text.ToString()));
		}

		/// <summary>
		/// Picks the assemblies to compile against.
		///
		/// Throwing every loaded assembly at Roslyn does not work: dnSpy has its own .NET 10
		/// System.Private.CoreLib open alongside the game's .NET Framework mscorlib, and with two
		/// core libraries in scope Roslyn cannot decide which one defines System.Object, so every
		/// predefined type comes back undefined. A .NET application's dependencies all sit next to
		/// it, so the assembly's own directory is exactly one coherent framework.
		/// </summary>
		static List<string> BuildReferenceSet(List<(dnSpy.Contracts.Documents.IDsDocument Document, dnlib.DotNet.ModuleDef Module)> documents, dnlib.DotNet.ModuleDef targetModule) {
			// Index everything dnSpy has open by assembly simple name.
			var loaded = new Dictionary<string, (string Path, dnlib.DotNet.ModuleDef Module)>(StringComparer.OrdinalIgnoreCase);
			string? targetPath = null;
			foreach (var pair in documents) {
				if (ReferenceEquals(pair.Module, targetModule))
					targetPath = pair.Document.Filename;
				var name = pair.Module.Assembly?.Name?.ToString();
				if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(pair.Document.Filename) && !loaded.ContainsKey(name!))
					loaded[name!] = (pair.Document.Filename, pair.Module);
			}

			string? directory = null;
			try {
				if (!string.IsNullOrEmpty(targetPath))
					directory = System.IO.Path.GetDirectoryName(targetPath);
			}
			catch (Exception) {
			}

			// Walk the assembly-reference graph out from the target. Taking only what the target
			// actually depends on is what keeps dnSpy's own .NET 10 core library out of the set: a
			// second assembly defining System.Object leaves Roslyn unable to pick a core library at
			// all, and every predefined type comes back undefined.
			var references = new List<string>();
			var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var queue = new Queue<dnlib.DotNet.ModuleDef>();
			queue.Enqueue(targetModule);
			if (!string.IsNullOrEmpty(targetPath))
				references.Add(targetPath!);

			while (queue.Count > 0) {
				var module = queue.Dequeue();
				foreach (var assemblyRef in module.GetAssemblyRefs()) {
					var name = assemblyRef.Name?.ToString();
					if (string.IsNullOrEmpty(name) || !visited.Add(name!))
						continue;

					if (loaded.TryGetValue(name!, out var hit)) {
						references.Add(hit.Path);
						queue.Enqueue(hit.Module);
						continue;
					}
					// Not open in dnSpy: applications ship their dependencies beside them.
					if (directory is not null) {
						var candidate = System.IO.Path.Combine(directory, name + ".dll");
						if (System.IO.File.Exists(candidate))
							references.Add(candidate);
					}
				}
			}
			return references;
		}
	}
}
