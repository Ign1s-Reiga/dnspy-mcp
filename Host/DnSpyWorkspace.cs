using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using dnlib.DotNet;
using dnlib.PE;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using DnSpyMCP.Tools;

namespace DnSpyMCP.Host {
	/// <summary>
	/// Everything the tools need from dnSpy in one place: which assemblies are loaded, how to find a
	/// type or method inside them, and which decompiler to run.
	/// </summary>
	[Export(typeof(DnSpyWorkspace))]
	sealed class DnSpyWorkspace {
		readonly IDsDocumentService documentService;
		readonly IDecompilerService decompilerService;
		readonly Dispatcher dispatcher;

		[ImportingConstructor]
		DnSpyWorkspace(IDsDocumentService documentService, IDecompilerService decompilerService) {
			this.documentService = documentService;
			this.decompilerService = decompilerService;
			// MEF composes on dnSpy's UI thread, so this is the dispatcher we need to marshal back to.
			dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
		}

		/// <summary>
		/// Runs <paramref name="func"/> on dnSpy's UI thread. The document list is owned by that
		/// thread; reading it straight from an HTTP worker is a race.
		/// </summary>
		public Task<T> OnUIThreadAsync<T>(Func<T> func) {
			if (dispatcher.CheckAccess())
				return Task.FromResult(func());
			return dispatcher.InvokeAsync(func).Task;
		}

		/// <summary>Every loaded document, with multi-module assemblies flattened into their modules.</summary>
		public Task<List<IDsDocument>> GetDocumentsAsync() =>
			OnUIThreadAsync(() => {
				var result = new List<IDsDocument>();
				foreach (var doc in documentService.GetDocuments())
					AddRecursive(doc, result);
				return result;
			});

		static void AddRecursive(IDsDocument doc, List<IDsDocument> result) {
			result.Add(doc);
			foreach (var child in doc.Children)
				AddRecursive(child, result);
		}

		public Task<IDsDocument> LoadAsync(string filename) =>
			OnUIThreadAsync(() => {
				var info = DsDocumentInfo.CreateDocument(filename);
				var doc = documentService.TryGetOrCreate(info, isAutoLoaded: false);
				if (doc is null)
					throw new McpToolException($"dnSpy could not load '{filename}'.");
				return doc;
			});

		/// <summary>
		/// Every loaded document paired with its module, with each module appearing exactly once.
		///
		/// dnSpy models an assembly's manifest module twice: once as the assembly document itself and
		/// again as one of its children. Enumerating documents naively therefore visits the same
		/// ModuleDef twice, which duplicates every search hit and makes ordinary type lookups look
		/// ambiguous.
		/// </summary>
		public async Task<List<(IDsDocument Document, ModuleDef Module)>> GetDistinctModulesAsync() {
			var docs = await GetDocumentsAsync().ConfigureAwait(false);
			var seen = new HashSet<ModuleDef>(ReferenceComparer<ModuleDef>.Instance);
			var result = new List<(IDsDocument, ModuleDef)>();
			foreach (var doc in docs) {
				var module = doc.ModuleDef;
				if (module is not null && seen.Add(module))
					result.Add((doc, module));
			}
			return result;
		}

		/// <summary>All distinct modules of all loaded documents.</summary>
		public async Task<List<ModuleDef>> GetModulesAsync() =>
			(await GetDistinctModulesAsync().ConfigureAwait(false)).Select(pair => pair.Module).ToList();

		/// <summary>
		/// Resolves the <c>assembly</c> tool argument. Matches on assembly simple name, module name
		/// or file name; a null or empty value means "search everything".
		/// </summary>
		public async Task<List<ModuleDef>> ResolveModulesAsync(string? assembly) {
			var pairs = await GetDistinctModulesAsync().ConfigureAwait(false);
			var modules = new List<ModuleDef>();
			foreach (var (doc, module) in pairs) {
				if (string.IsNullOrEmpty(assembly) || Matches(doc, module, assembly!))
					modules.Add(module);
			}
			if (modules.Count == 0 && !string.IsNullOrEmpty(assembly))
				throw new McpToolException($"No loaded assembly matches '{assembly}'. Call list_assemblies to see what dnSpy has open.");
			return modules;
		}

		sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class {
			public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
			public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
			public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
		}

		static bool Matches(IDsDocument doc, ModuleDef module, string needle) =>
			string.Equals(module.Assembly?.Name, needle, StringComparison.OrdinalIgnoreCase) ||
			string.Equals(module.Name, needle, StringComparison.OrdinalIgnoreCase) ||
			string.Equals(System.IO.Path.GetFileName(doc.Filename), needle, StringComparison.OrdinalIgnoreCase) ||
			string.Equals(System.IO.Path.GetFileNameWithoutExtension(doc.Filename), needle, StringComparison.OrdinalIgnoreCase) ||
			string.Equals(doc.Filename, needle, StringComparison.OrdinalIgnoreCase);

		public IEnumerable<IDecompiler> AllDecompilers => decompilerService.AllDecompilers;

		/// <summary>
		/// Picks a decompiler by unique name ("C#", "IL", ...), generic name or guid. Falls back to
		/// whatever is selected in dnSpy's UI when nothing is asked for.
		/// </summary>
		public IDecompiler ResolveDecompiler(string? language) {
			if (string.IsNullOrWhiteSpace(language))
				return decompilerService.Decompiler;

			if (Guid.TryParse(language, out var guid)) {
				var byGuid = decompilerService.Find(guid);
				if (byGuid is not null)
					return byGuid;
			}

			var all = decompilerService.AllDecompilers.ToList();
			var match = all.FirstOrDefault(d => string.Equals(d.UniqueNameUI, language, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(d => string.Equals(d.GenericNameUI, language, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(d => d.UniqueNameUI.StartsWith(language, StringComparison.OrdinalIgnoreCase));
			if (match is null) {
				var names = string.Join(", ", all.Select(d => d.UniqueNameUI));
				throw new McpToolException($"Unknown decompiler '{language}'. Available: {names}.");
			}
			return match;
		}

		/// <summary>
		/// Finds a type by full name. Accepts dnlib names (Ns.Outer/Nested), reflection names
		/// (Ns.Outer+Nested) and a bare type name when it is unambiguous.
		/// </summary>
		public async Task<TypeDef> FindTypeAsync(string? assembly, string typeName) {
			var modules = await ResolveModulesAsync(assembly).ConfigureAwait(false);
			var candidates = FindTypes(modules, typeName);
			if (candidates.Count == 0)
				throw new McpToolException($"Type '{typeName}' was not found in {DescribeScope(assembly)}.");
			if (candidates.Count > 1) {
				var names = string.Join(", ", candidates.Take(10).Select(t => (t.Module?.Assembly?.Name?.ToString() ?? "?") + "!" + t.FullName));
				throw new McpToolException($"Type '{typeName}' is ambiguous ({candidates.Count} matches): {names}. Pass 'assembly' to narrow it down.");
			}
			return candidates[0];
		}

		public static List<TypeDef> FindTypes(IEnumerable<ModuleDef> modules, string typeName) {
			var dnlibName = typeName.Replace('+', '/');
			var results = new List<TypeDef>();
			foreach (var module in modules) {
				var direct = module.Find(dnlibName, isReflectionName: false) ?? module.Find(typeName, isReflectionName: true);
				if (direct is not null) {
					results.Add(direct);
					continue;
				}
				// Fall back to a bare-name match so callers can say "MyClass" instead of the full name.
				foreach (var type in module.GetTypes()) {
					if (string.Equals(type.Name, typeName, StringComparison.Ordinal) ||
						string.Equals(type.FullName, dnlibName, StringComparison.Ordinal))
						results.Add(type);
				}
			}
			return results;
		}

		/// <summary>Finds a method on a type by name, disambiguated by full signature or parameter count.</summary>
		public static MethodDef FindMethod(TypeDef type, string methodName, string? signature, int parameterCount) {
			var matches = type.Methods.Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal)).ToList();
			if (matches.Count == 0)
				throw new McpToolException($"Method '{methodName}' was not found on '{type.FullName}'.");
			if (matches.Count == 1)
				return matches[0];

			if (!string.IsNullOrEmpty(signature)) {
				var bySignature = matches.FirstOrDefault(m => m.FullName.IndexOf(signature!, StringComparison.Ordinal) >= 0);
				if (bySignature is not null)
					return bySignature;
			}
			if (parameterCount >= 0) {
				var byCount = matches.Where(m => (m.MethodSig?.Params.Count ?? 0) == parameterCount).ToList();
				if (byCount.Count == 1)
					return byCount[0];
			}

			var overloads = string.Join("\n  ", matches.Select(m => m.FullName));
			throw new McpToolException($"'{methodName}' has {matches.Count} overloads on '{type.FullName}'. Pass 'signature' or 'parameterCount':\n  {overloads}");
		}

		/// <summary>Resolves a metadata token (decimal or 0x-prefixed hex) inside a module.</summary>
		public async Task<IMDTokenProvider> ResolveTokenAsync(string? assembly, string token) {
			var raw = ParseToken(token);
			var modules = await ResolveModulesAsync(assembly).ConfigureAwait(false);
			foreach (var module in modules) {
				if (module is not ModuleDefMD md)
					continue;
				try {
					var resolved = md.ResolveToken(raw);
					if (resolved is not null)
						return resolved;
				}
				catch (Exception) {
					// The token isn't valid for this module; try the next one.
				}
			}
			throw new McpToolException($"Token '{token}' did not resolve in {DescribeScope(assembly)}.");
		}

		public static uint ParseToken(string token) {
			var text = token.Trim();
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				text = text.Substring(2);
			else if (uint.TryParse(text, out var dec))
				return dec;
			if (uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var hex))
				return hex;
			throw new McpToolException($"'{token}' is not a metadata token. Use 0x06000001 or a decimal value.");
		}

		static string DescribeScope(string? assembly) =>
			string.IsNullOrEmpty(assembly) ? "any loaded assembly" : $"'{assembly}'";

		// ---------------------------------------------------------------- Editing

		readonly ConcurrentDictionary<ModuleDef, List<string>> pendingEdits =
			new ConcurrentDictionary<ModuleDef, List<string>>(ReferenceComparer<ModuleDef>.Instance);

		/// <summary>
		/// Notes an in-memory change. Nothing reaches disk until save_module runs, so this doubles as
		/// the "unsaved work" list the caller can inspect.
		/// </summary>
		public void RecordEdit(ModuleDef module, string description) {
			var list = pendingEdits.GetOrAdd(module, _ => new List<string>());
			lock (list)
				list.Add(description);
			Transport.Logger.Info($"edit {UTF8String.ToSystemStringOrEmpty(module.Name)}: {description}");
		}

		public List<(string Module, string[] Edits)> GetPendingEdits() {
			var result = new List<(string, string[])>();
			foreach (var pair in pendingEdits) {
				string[] snapshot;
				lock (pair.Value)
					snapshot = pair.Value.ToArray();
				result.Add((UTF8String.ToSystemStringOrEmpty(pair.Key.Name), snapshot));
			}
			return result;
		}

		/// <summary>
		/// Writes a module back to disk.
		///
		/// dnSpy maps assemblies with memory-mapped I/O, which keeps a handle on the file and makes
		/// overwriting it impossible. DisableMemoryMappedIO pulls the whole image into memory and
		/// releases the handle, which is what lets us write over the file we loaded from.
		/// </summary>
		public async Task<(string Path, long Bytes, string? Backup)> SaveModuleAsync(string assembly, string? outputPath, bool backup) {
			if (string.IsNullOrEmpty(assembly))
				throw new McpToolException("save_module needs an 'assembly' to save.");

			var pairs = await GetDistinctModulesAsync().ConfigureAwait(false);
			var matches = pairs.Where(p => Matches(p.Document, p.Module, assembly)).ToList();
			if (matches.Count == 0)
				throw new McpToolException($"No loaded assembly matches '{assembly}'.");
			if (matches.Count > 1)
				throw new McpToolException($"'{assembly}' matches {matches.Count} modules; be more specific.");

			var document = matches[0].Document;
			var module = matches[0].Module;
			var target = string.IsNullOrEmpty(outputPath) ? document.Filename : outputPath!;
			if (string.IsNullOrEmpty(target))
				throw new McpToolException("That module has no file name; pass 'outputPath'.");

			var inPlace = string.Equals(target, document.Filename, StringComparison.OrdinalIgnoreCase);
			string? backupPath = null;
			if (backup && inPlace && File.Exists(target)) {
				backupPath = target + ".bak";
				// Keep the very first backup: it's the only pristine copy once we start overwriting.
				if (!File.Exists(backupPath))
					File.Copy(target, backupPath);
			}

			await OnUIThreadAsync<object?>(() => {
				// dnSpy's own MemoryMappedIOHelper is internal, but it only forwards to dnlib, and
				// this is the call that matters: it copies the image into memory and drops the handle.
				(document.PEImage as IInternalPEImage)?.UnsafeDisableMemoryMappedIO();
				if (module is ModuleDefMD md)
					(md.Metadata?.PEImage as IInternalPEImage)?.UnsafeDisableMemoryMappedIO();
				return null;
			}).ConfigureAwait(false);

			await Task.Run(() => {
				if (!module.IsILOnly && module is ModuleDefMD native)
					native.NativeWrite(target);
				else
					module.Write(target);
			}).ConfigureAwait(false);

			pendingEdits.TryRemove(module, out _);
			var bytes = new FileInfo(target).Length;
			Transport.Logger.Info($"saved {UTF8String.ToSystemStringOrEmpty(module.Name)} -> {target} ({bytes:N0} bytes)");
			return (target, bytes, backupPath);
		}

		/// <summary>Runs a decompiler over one member and returns the text.</summary>
		public static string Decompile(IDecompiler decompiler, object member, CancellationToken cancellationToken) {
			var output = new StringBuilderDecompilerOutput();
			var context = new DecompilationContext {
				CancellationToken = cancellationToken,
				CalculateILSpans = false,
			};
			switch (member) {
			case TypeDef type:
				decompiler.Decompile(type, output, context);
				break;
			case MethodDef method:
				decompiler.Decompile(method, output, context);
				break;
			case FieldDef field:
				decompiler.Decompile(field, output, context);
				break;
			case PropertyDef property:
				decompiler.Decompile(property, output, context);
				break;
			case EventDef @event:
				decompiler.Decompile(@event, output, context);
				break;
			case ModuleDef module:
				decompiler.Decompile(module, output, context);
				break;
			case AssemblyDef assembly:
				decompiler.Decompile(assembly, output, context);
				break;
			default:
				throw new McpToolException($"Cannot decompile a {member.GetType().Name}.");
			}
			return output.ToString();
		}

		/// <summary>Formats a method body as an IL listing straight from dnlib, no decompiler involved.</summary>
		public static string FormatIL(MethodDef method) {
			var sb = new StringBuilder();
			sb.Append("// ").Append(method.FullName).AppendLine();
			sb.Append("// Token: 0x").Append(method.MDToken.Raw.ToString("X8")).AppendLine();
			if (!method.HasBody) {
				sb.AppendLine("// (no method body)");
				return sb.ToString();
			}

			var body = method.Body;
			sb.Append("// Max stack: ").Append(body.MaxStack)
				.Append(", init locals: ").Append(body.InitLocals).AppendLine();

			if (body.HasVariables) {
				sb.AppendLine(".locals init (");
				for (int i = 0; i < body.Variables.Count; i++) {
					var local = body.Variables[i];
					sb.Append("    [").Append(i).Append("] ").Append(local.Type?.FullName ?? "?");
					if (!string.IsNullOrEmpty(local.Name))
						sb.Append(' ').Append(local.Name);
					sb.AppendLine(i == body.Variables.Count - 1 ? "" : ",");
				}
				sb.AppendLine(")");
			}

			foreach (var instr in body.Instructions) {
				sb.Append("IL_").Append(instr.Offset.ToString("X4")).Append(": ").Append(instr.OpCode.Name);
				var operand = FormatOperand(instr.Operand);
				if (operand is not null)
					sb.Append(' ').Append(operand);
				sb.AppendLine();
			}

			if (body.HasExceptionHandlers) {
				sb.AppendLine();
				sb.AppendLine("// Exception handlers:");
				foreach (var handler in body.ExceptionHandlers) {
					sb.Append("//   ").Append(handler.HandlerType)
						.Append(" try IL_").Append((handler.TryStart?.Offset ?? 0).ToString("X4"))
						.Append("..IL_").Append((handler.TryEnd?.Offset ?? 0).ToString("X4"))
						.Append(" handler IL_").Append((handler.HandlerStart?.Offset ?? 0).ToString("X4"))
						.Append("..IL_").Append((handler.HandlerEnd?.Offset ?? 0).ToString("X4"));
					if (handler.CatchType is not null)
						sb.Append(" catch ").Append(handler.CatchType.FullName);
					sb.AppendLine();
				}
			}

			return sb.ToString();
		}

		/// <summary>
		/// Formats an operand so the listing can be fed back to <see cref="IlAssembler"/>. Member
		/// operands are printed as metadata tokens with the readable name in a trailing comment.
		/// </summary>
		static string? FormatOperand(object? operand) {
			switch (operand) {
			case null:
				return null;
			case dnlib.DotNet.Emit.Instruction target:
				return "IL_" + target.Offset.ToString("X4");
			case dnlib.DotNet.Emit.Instruction[] targets:
				return "(" + string.Join(", ", targets.Select(t => "IL_" + t.Offset.ToString("X4"))) + ")";
			case string text:
				return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"")
					.Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
			case dnlib.DotNet.Emit.Local local:
				return "V_" + local.Index.ToString() + " // " + (local.Type?.FullName ?? "?");
			case Parameter parameter:
				return "A_" + parameter.Index.ToString() + " // " + UTF8String.ToSystemStringOrEmpty(parameter.Name);
			case IMDTokenProvider member:
				return "0x" + member.MDToken.Raw.ToString("X8") + " // " + member;
			default:
				return operand.ToString();
			}
		}
	}
}
