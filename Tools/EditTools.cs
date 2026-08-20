using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMCP.Host;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Tools {
	/// <summary>
	/// Shared plumbing for the write tools: they all resolve a method, mutate it in memory, and leave
	/// persistence to save_module.
	/// </summary>
	abstract class EditToolBase : McpToolBase {
		protected EditToolBase(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		protected void EnsureEditingEnabled() {
			if (!Settings.EnableEditing)
				throw new McpToolException(
					"Assembly editing is turned off. Enable it in dnSpy under Options -> MCP Server -> " +
					"\"Allow assembly editing\".");
		}

		protected static (MethodDef Method, ModuleDefMD Module) RequireEditable(MethodDef method) {
			if (method.Module is not ModuleDefMD module)
				throw new McpToolException($"'{method.FullName}' is not in an editable module.");
			if (method.Body is null)
				throw new McpToolException($"'{method.FullName}' has no method body (abstract, extern or a P/Invoke).");
			return (method, module);
		}

		/// <summary>The identity arguments every edit tool accepts, matching decompile_method.</summary>
		protected static (string Name, JsonObject Property, bool Required)[] MethodIdentitySchema() => new[] {
			("type", Schema.String("Declaring type name. Not needed when 'token' is given."), false),
			("method", Schema.String("Method name, e.g. 'OnBrickStopped' or '.ctor'. Not needed when 'token' is given."), false),
			("token", Schema.String("Metadata token of the method, e.g. '0x060004EF'. Overrides type/method."), false),
			("assembly", Schema.String("Assembly, module or file name to search in."), false),
			("signature", Schema.String("Substring of the full signature, to disambiguate overloads."), false),
			("parameterCount", Schema.Integer("Parameter count, to disambiguate overloads.", -1), false),
		};

		protected CallToolResult Applied(MethodDef method, string summary) {
			Workspace.RecordEdit(method.Module, summary);
			var listing = DnSpyWorkspace.FormatIL(method);
			return CallToolResult.Text(
				$"OK: {summary}\n\n" +
				"The change is in memory only. Call save_module to write it to disk.\n\n" +
				"--- new IL ---\n" + Truncate(listing));
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class PatchMethodIlTool : EditToolBase {
		[ImportingConstructor]
		PatchMethodIlTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "patch_method_il";

		public override string Description =>
			"Replaces a method body with an assembled CIL listing. The listing uses the same syntax " +
			"get_method_il prints, so read a method, edit the lines, and write them back. Member " +
			"operands (call, ldfld, newobj, ...) are metadata tokens, which get_method_il already " +
			"emits next to each instruction. The change is in memory until save_module is called.";

		public override JsonObject InputSchema => Schema.Object(
			MethodIdentitySchema().Concat(new[] {
				("il", Schema.String("The CIL listing, one instruction per line. 'IL_0000:' labels are optional and only needed as branch targets."), true),
				("addLocals", Schema.String("Comma-separated type tokens to append as new locals, e.g. '0x0100001A,0x02000045'."), false),
				("force", Schema.Boolean("Replace the body even if the original had exception handlers. They are discarded, so only do this if you are re-emitting them yourself.", false), false),
			}).ToArray());

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var (method, module) = RequireEditable(await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false));
			var body = method.Body;

			if (body.HasExceptionHandlers && !Args.GetBool(arguments, "force", false)) {
				throw new McpToolException(
					$"'{method.Name}' has {body.ExceptionHandlers.Count} exception handler(s). Replacing the " +
					"whole body would drop them and produce invalid IL. Use set_il_instruction / nop_il_range " +
					"for a surgical edit, or pass force=true if you are re-emitting the handlers yourself.");
			}

			var addLocals = Args.GetString(arguments, "addLocals");
			var added = new List<string>();
			if (!string.IsNullOrEmpty(addLocals)) {
				foreach (var raw in addLocals!.Split(',')) {
					var text = raw.Trim();
					if (text.Length == 0)
						continue;
					var resolved = module.ResolveToken(DnSpyWorkspace.ParseToken(text));
					if (resolved is not ITypeDefOrRef typeRef)
						throw new McpToolException($"Token {text} is not a type, so it cannot be a local.");
					body.Variables.Add(new Local(typeRef.ToTypeSig()));
					added.Add(typeRef.FullName);
				}
			}

			var instructions = IlAssembler.Assemble(Args.GetRequiredString(arguments, "il"), method, module);

			body.Instructions.Clear();
			foreach (var instruction in instructions)
				body.Instructions.Add(instruction);
			body.ExceptionHandlers.Clear();
			body.UpdateInstructionOffsets();

			var note = added.Count == 0 ? "" : $" (+{added.Count} local: {string.Join(", ", added)})";
			return Applied(method, $"replaced body of {method.FullName} with {instructions.Count} instructions{note}");
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class SetIlInstructionTool : EditToolBase {
		[ImportingConstructor]
		SetIlInstructionTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "set_il_instruction";

		public override string Description =>
			"Rewrites one instruction in place, keeping the instruction count unchanged. Because every " +
			"branch and exception handler still points at the same instruction object, this is the safe " +
			"way to edit methods that have try/catch or async state machines, where replacing the whole " +
			"body would break them.";

		public override JsonObject InputSchema => Schema.Object(
			MethodIdentitySchema().Concat(new[] {
				("offset", Schema.String("IL offset of the instruction to change, e.g. 'IL_0021' or '0x21'."), true),
				("instruction", Schema.String("The replacement, e.g. 'ldc.i4 500', 'nop', 'br IL_0043', 'call 0x0A00012F'."), true),
			}).ToArray());

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var (method, module) = RequireEditable(await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false));
			var body = method.Body;

			var target = FindInstruction(body, Args.GetRequiredString(arguments, "offset"));
			var before = Describe(target);

			var replacement = IlAssembler.AssembleSingle(Args.GetRequiredString(arguments, "instruction"), method, module, body);
			// Mutate in place: everything that references this instruction keeps working.
			target.OpCode = replacement.OpCode;
			target.Operand = replacement.Operand;
			body.UpdateInstructionOffsets();

			return Applied(method, $"{method.Name}: {before} -> {Describe(target)}");
		}

		internal static Instruction FindInstruction(CilBody body, string offsetText) {
			var text = offsetText.Trim();
			if (text.StartsWith("IL_", StringComparison.OrdinalIgnoreCase))
				text = text.Substring(3);
			var offset = DnSpyWorkspace.ParseToken(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text : "0x" + text);
			foreach (var instruction in body.Instructions) {
				if (instruction.Offset == offset)
					return instruction;
			}
			throw new McpToolException($"No instruction at IL_{offset:X4}. Call get_method_il to see the current offsets.");
		}

		internal static string Describe(Instruction instruction) =>
			"IL_" + instruction.Offset.ToString("X4") + ": " + instruction.OpCode.Name +
			(instruction.Operand is null ? "" : " " + instruction.Operand);
	}

	[Export(typeof(IMcpTool))]
	sealed class NopIlRangeTool : EditToolBase {
		[ImportingConstructor]
		NopIlRangeTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "nop_il_range";

		public override string Description =>
			"Turns every instruction between two IL offsets (inclusive) into nop, in place. Useful for " +
			"deleting a call or a condition. Mind the evaluation stack: removing instructions that push " +
			"or pop values will produce invalid IL unless the range is stack-neutral.";

		public override JsonObject InputSchema => Schema.Object(
			MethodIdentitySchema().Concat(new[] {
				("fromOffset", Schema.String("First IL offset to blank, e.g. 'IL_0010'."), true),
				("toOffset", Schema.String("Last IL offset to blank, inclusive."), true),
			}).ToArray());

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var (method, _) = RequireEditable(await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false));
			var body = method.Body;

			var first = SetIlInstructionTool.FindInstruction(body, Args.GetRequiredString(arguments, "fromOffset"));
			var last = SetIlInstructionTool.FindInstruction(body, Args.GetRequiredString(arguments, "toOffset"));
			var start = body.Instructions.IndexOf(first);
			var end = body.Instructions.IndexOf(last);
			if (start > end)
				throw new McpToolException("'fromOffset' comes after 'toOffset'.");

			for (int i = start; i <= end; i++) {
				body.Instructions[i].OpCode = OpCodes.Nop;
				body.Instructions[i].Operand = null;
			}
			body.UpdateInstructionOffsets();

			var count = end - start + 1;
			return Applied(method, $"{method.Name}: blanked {count} instruction(s) from IL_{first.Offset:X4}");
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class SetMethodReturnConstantTool : EditToolBase {
		[ImportingConstructor]
		SetMethodReturnConstantTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "set_method_return_constant";

		public override string Description =>
			"Replaces a method body with one that immediately returns a constant. The usual shortcut for " +
			"forcing a check to pass, stubbing a method out, or pinning a value.";

		public override JsonObject InputSchema => Schema.Object(
			MethodIdentitySchema().Concat(new[] {
				("value", Schema.String("What to return: 'true', 'false', an integer, a quoted string, 'null', or omit for a void method."), false),
			}).ToArray());

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var (method, _) = RequireEditable(await DecompileMethodTool.ResolveMethodAsync(Workspace, arguments).ConfigureAwait(false));
			var body = method.Body;

			var value = Args.GetString(arguments, "value");
			var instructions = new List<Instruction>();
			string summary;

			if (string.IsNullOrEmpty(value)) {
				summary = "return;";
			}
			else if (bool.TryParse(value, out var flag)) {
				instructions.Add(Instruction.Create(flag ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
				summary = $"return {flag.ToString().ToLowerInvariant()};";
			}
			else if (string.Equals(value, "null", StringComparison.OrdinalIgnoreCase)) {
				instructions.Add(Instruction.Create(OpCodes.Ldnull));
				summary = "return null;";
			}
			else if (value!.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"') {
				var text = value.Substring(1, value.Length - 2);
				instructions.Add(Instruction.Create(OpCodes.Ldstr, text));
				summary = $"return \"{text}\";";
			}
			else if (int.TryParse(value, out var number)) {
				instructions.Add(Instruction.Create(OpCodes.Ldc_I4, number));
				summary = $"return {number};";
			}
			else {
				throw new McpToolException($"Don't know how to return '{value}'. Use true/false, an integer, a \"quoted string\", null, or omit it for void.");
			}

			instructions.Add(Instruction.Create(OpCodes.Ret));

			body.Instructions.Clear();
			foreach (var instruction in instructions)
				body.Instructions.Add(instruction);
			body.ExceptionHandlers.Clear();
			body.Variables.Clear();
			body.UpdateInstructionOffsets();

			return Applied(method, $"{method.FullName} now does: {summary}");
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class SaveModuleTool : EditToolBase {
		[ImportingConstructor]
		SaveModuleTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "save_module";

		public override string Description =>
			"Writes a module back to disk, committing every edit made so far. By default it overwrites " +
			"the file it was loaded from and keeps a one-time '<name>.bak' of the original. Pass " +
			"'outputPath' to write elsewhere instead. dnSpy needs write access to the target, which for " +
			"a game under Program Files means running dnSpy elevated.";

		public override JsonObject InputSchema => Schema.Object(
			("assembly", Schema.String("Assembly, module or file name to save."), true),
			("outputPath", Schema.String("Write here instead of overwriting the original file."), false),
			("backup", Schema.Boolean("Keep a one-time .bak copy of the original when overwriting in place.", true), false));

		public override async Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			EnsureEditingEnabled();
			var assembly = Args.GetRequiredString(arguments, "assembly");
			var outputPath = Args.GetString(arguments, "outputPath");
			var backup = Args.GetBool(arguments, "backup", true);

			try {
				var (path, bytes, backupPath) = await Workspace.SaveModuleAsync(assembly, outputPath, backup).ConfigureAwait(false);
				return CallToolResult.Json(new JsonObject {
					["saved"] = path,
					["bytes"] = bytes,
					["backup"] = backupPath,
				});
			}
			catch (UnauthorizedAccessException ex) {
				throw new McpToolException(
					$"Access denied writing the module: {ex.Message}. Restart dnSpy as administrator, or pass " +
					"'outputPath' to save somewhere writable and copy the file in yourself.");
			}
			catch (System.IO.IOException ex) {
				throw new McpToolException($"Could not write the module: {ex.Message}");
			}
		}
	}

	[Export(typeof(IMcpTool))]
	sealed class ListPendingEditsTool : EditToolBase {
		[ImportingConstructor]
		ListPendingEditsTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

		public override string Name => "list_pending_edits";

		public override string Description =>
			"Lists the in-memory changes that have not been written to disk yet, per module.";

		public override JsonObject InputSchema => Schema.Object();

		public override Task<CallToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
			var modules = new JsonArray();
			foreach (var (module, edits) in Workspace.GetPendingEdits()) {
				modules.Add(new JsonObject {
					["module"] = module,
					["count"] = edits.Length,
					["edits"] = new JsonArray(edits.Select(e => (JsonNode)e).ToArray()),
				});
			}
			return Task.FromResult(CallToolResult.Json(new JsonObject {
				["modulesWithChanges"] = modules.Count,
				["modules"] = modules,
			}));
		}
	}
}
