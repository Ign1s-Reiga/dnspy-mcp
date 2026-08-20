using System;
using System.ComponentModel.Composition;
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
	sealed class DecompileTypeTool : McpToolBase {
		[ImportingConstructor]
		DecompileTypeTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "decompile_type";

		public override string Description =>
			"Decompiles a whole type, including every member, and returns the source. Large types can " +
			"be long; use decompile_method when you only care about one member.";

		public override JsonObject InputSchema => Schema.Object(
			("type", Schema.String("Type name. Full name ('System.Text.StringBuilder'), nested name ('Outer/Nested' or 'Outer+Nested') or a bare name when unambiguous."), true),
			("assembly", Schema.String("Assembly, module or file name to search in."), false),
			("language", Schema.String("Decompiler to use, e.g. 'C#', 'Visual Basic', 'IL'. Defaults to the one selected in dnSpy. See list_decompilers.", "C#"), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var type = await Workspace.FindTypeAsync(Args.GetString(arguments, "assembly"), Args.GetRequiredString(arguments, "type")).ConfigureAwait(false);
			var decompiler = Workspace.ResolveDecompiler(Args.GetString(arguments, "language"));

			// Decompilation is CPU-bound and can take a while: keep it off the UI thread so dnSpy
			// stays responsive while a model reads a big type.
			var source = await Task.Run(() => DnSpyWorkspace.Decompile(decompiler, type, cancellationToken), cancellationToken).ConfigureAwait(false);

			var header = $"// {type.FullName}\n" +
				$"// Assembly: {MetadataJson.Text(type.Module?.Assembly?.Name)}\n" +
				$"// Token: {MetadataJson.Token(type)}\n" +
				$"// Decompiler: {decompiler.UniqueNameUI}\n\n";
			return CallToolResult.Text(Truncate(header + source));
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class DecompileMethodTool : McpToolBase {
		[ImportingConstructor]
		DecompileMethodTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "decompile_method";

		public override string Description =>
			"Decompiles a single method. Identify it either by 'type' + 'method' (add 'signature' or " +
			"'parameterCount' to pick between overloads) or by its metadata 'token' from " +
			"list_members / search_members.";

		public override JsonObject InputSchema => Schema.Object(
			("type", Schema.String("Declaring type name. Not needed when 'token' is given."), false),
			("method", Schema.String("Method name, e.g. 'ToString' or '.ctor'. Not needed when 'token' is given."), false),
			("token", Schema.String("Metadata token of the method, e.g. '0x06000123'. Overrides type/method."), false),
			("assembly", Schema.String("Assembly, module or file name to search in."), false),
			("signature", Schema.String("Substring of the full signature, used to disambiguate overloads."), false),
			("parameterCount", Schema.Integer("Parameter count, used to disambiguate overloads.", -1), false),
			("language", Schema.String("Decompiler to use. Defaults to the one selected in dnSpy.", "C#"), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var method = await ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false);
			var decompiler = Workspace.ResolveDecompiler(Args.GetString(arguments, "language"));

			var source = await Task.Run(() => DnSpyWorkspace.Decompile(decompiler, method, cancellationToken), cancellationToken).ConfigureAwait(false);

			var header = $"// {method.FullName}\n" +
				$"// Assembly: {MetadataJson.Text(method.Module?.Assembly?.Name)}\n" +
				$"// Token: {MetadataJson.Token(method)}\n" +
				$"// Decompiler: {decompiler.UniqueNameUI}\n\n";
			return CallToolResult.Text(Truncate(header + source));
		}

		/// <summary>Shared by decompile_method and get_method_il.</summary>
		internal static async Task<MethodDef> ResolveMethodAsync(DnSpyWorkspace workspace, JsonElement arguments) {
			var assembly = Args.GetString(arguments, "assembly");
			var token = Args.GetString(arguments, "token");

			if (!string.IsNullOrEmpty(token)) {
				var resolved = await workspace.ResolveTokenAsync(assembly, token!).ConfigureAwait(false);
				if (resolved is MethodDef fromToken)
					return fromToken;
				throw new McpToolException($"Token '{token}' resolves to a {resolved.GetType().Name}, not a method.");
			}

			var typeName = Args.GetString(arguments, "type");
			var methodName = Args.GetString(arguments, "method");
			if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(methodName))
				throw new McpToolException("Provide either 'token', or both 'type' and 'method'.");

			var type = await workspace.FindTypeAsync(assembly, typeName!).ConfigureAwait(false);
			return DnSpyWorkspace.FindMethod(type, methodName!,
				Args.GetString(arguments, "signature"),
				Args.GetInt(arguments, "parameterCount", -1));
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class GetMethodIlTool : McpToolBase {
		[ImportingConstructor]
		GetMethodIlTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "get_method_il";

		public override string Description =>
			"Returns the raw CIL instruction listing of a method straight from the metadata: offsets, " +
			"opcodes, operands, locals and exception handlers. Use this when the decompiled C# is " +
			"obfuscated, wrong, or hides what you need to see.";

		public override JsonObject InputSchema => Schema.Object(
			("type", Schema.String("Declaring type name. Not needed when 'token' is given."), false),
			("method", Schema.String("Method name, e.g. 'ToString' or '.ctor'. Not needed when 'token' is given."), false),
			("token", Schema.String("Metadata token of the method, e.g. '0x06000123'. Overrides type/method."), false),
			("assembly", Schema.String("Assembly, module or file name to search in."), false),
			("signature", Schema.String("Substring of the full signature, used to disambiguate overloads."), false),
			("parameterCount", Schema.Integer("Parameter count, used to disambiguate overloads.", -1), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var method = await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false);
			var listing = DnSpyWorkspace.FormatIL(method);
			return CallToolResult.Text(Truncate(listing));
		}
	}
}
