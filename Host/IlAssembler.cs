using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMCP.Tools;

namespace DnSpyMCP.Host {
	/// <summary>
	/// A small CIL assembler: turns the same listing <see cref="DnSpyWorkspace.FormatIL"/> produces
	/// back into instructions. Member operands are given as metadata tokens, which is unambiguous and
	/// means a listing read out of one method can be edited and written straight back.
	/// </summary>
	static class IlAssembler {
		static readonly Dictionary<string, OpCode> opCodes = BuildOpCodeTable();

		static Dictionary<string, OpCode> BuildOpCodeTable() {
			var table = new Dictionary<string, OpCode>(StringComparer.OrdinalIgnoreCase);
			foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) {
				if (field.FieldType != typeof(OpCode))
					continue;
				if (field.GetValue(null) is OpCode opCode && opCode.Name is not null)
					table[opCode.Name] = opCode;
			}
			return table;
		}

		/// <summary>
		/// Assembles <paramref name="listing"/> against <paramref name="method"/>. Nothing is written
		/// to the method: the caller decides whether to commit the result.
		/// </summary>
		public static List<Instruction> Assemble(string listing, MethodDef method, ModuleDefMD module) {
			var instructions = new List<Instruction>();
			var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var pending = new List<(Instruction Instruction, string Operand, int Line)>();

			var lineNumber = 0;
			foreach (var rawLine in listing.Replace("\r\n", "\n").Split('\n')) {
				lineNumber++;
				var line = StripComment(rawLine).Trim();
				if (line.Length == 0)
					continue;

				// Optional "IL_0000:" label at the start of the line.
				var colon = line.IndexOf(':');
				if (colon > 0 && !line.Substring(0, colon).Contains(' ')) {
					var label = line.Substring(0, colon).Trim();
					if (labels.ContainsKey(label))
						throw new McpToolException($"Line {lineNumber}: label '{label}' is defined twice.");
					labels[label] = instructions.Count;
					line = line.Substring(colon + 1).Trim();
					if (line.Length == 0)
						continue;
				}

				var space = line.IndexOfAny(new[] { ' ', '\t' });
				var mnemonic = space < 0 ? line : line.Substring(0, space);
				var operandText = space < 0 ? string.Empty : line.Substring(space + 1).Trim();

				if (!opCodes.TryGetValue(mnemonic, out var opCode))
					throw new McpToolException($"Line {lineNumber}: unknown opcode '{mnemonic}'.");

				var instruction = new Instruction(opCode);
				if (IsBranch(opCode)) {
					if (operandText.Length == 0)
						throw new McpToolException($"Line {lineNumber}: '{mnemonic}' needs a target label.");
					pending.Add((instruction, operandText, lineNumber));
				}
				else {
					instruction.Operand = ParseOperand(opCode, operandText, method, module, lineNumber);
				}
				instructions.Add(instruction);
			}

			if (instructions.Count == 0)
				throw new McpToolException("The IL listing is empty.");

			// Second pass: labels are only known once every instruction exists.
			foreach (var (instruction, operandText, line) in pending) {
				if (instruction.OpCode.OperandType == dnlib.DotNet.Emit.OperandType.InlineSwitch) {
					var targets = operandText.Trim('(', ')')
						.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
						.Select(t => Resolve(t.Trim(), line))
						.ToArray();
					instruction.Operand = targets;
				}
				else {
					instruction.Operand = Resolve(operandText, line);
				}
			}

			return instructions;

			Instruction Resolve(string label, int line) {
				if (!labels.TryGetValue(label, out var index))
					throw new McpToolException($"Line {line}: no such label '{label}'.");
				return instructions[index];
			}
		}

		/// <summary>
		/// Assembles one instruction against an existing body. Branch targets are given as the
		/// IL_xxxx offset of an instruction already in that body, which is what makes in-place edits
		/// possible without disturbing exception handlers.
		/// </summary>
		public static Instruction AssembleSingle(string line, MethodDef method, ModuleDefMD module, CilBody body) {
			var text = StripComment(line).Trim();
			var colon = text.IndexOf(':');
			if (colon > 0 && !text.Substring(0, colon).Contains(' '))
				text = text.Substring(colon + 1).Trim();
			if (text.Length == 0)
				throw new McpToolException("No instruction given.");

			var space = text.IndexOfAny(new[] { ' ', '\t' });
			var mnemonic = space < 0 ? text : text.Substring(0, space);
			var operandText = space < 0 ? string.Empty : text.Substring(space + 1).Trim();

			if (!opCodes.TryGetValue(mnemonic, out var opCode))
				throw new McpToolException($"Unknown opcode '{mnemonic}'.");

			var instruction = new Instruction(opCode);
			if (opCode.OperandType == dnlib.DotNet.Emit.OperandType.InlineSwitch)
				throw new McpToolException("'switch' cannot be assembled in place; use patch_method_il instead.");

			if (IsBranch(opCode)) {
				var target = FindByOffset(body, operandText);
				instruction.Operand = target;
			}
			else {
				instruction.Operand = ParseOperand(opCode, operandText, method, module, 1);
			}
			return instruction;
		}

		static Instruction FindByOffset(CilBody body, string label) {
			var text = label.Trim();
			if (text.StartsWith("IL_", StringComparison.OrdinalIgnoreCase))
				text = text.Substring(3);
			if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var offset))
				throw new McpToolException($"'{label}' is not an IL_xxxx offset.");
			foreach (var instruction in body.Instructions) {
				if (instruction.Offset == offset)
					return instruction;
			}
			throw new McpToolException($"No instruction at offset IL_{offset:X4}.");
		}

		static bool IsBranch(OpCode opCode) =>
			opCode.OperandType is dnlib.DotNet.Emit.OperandType.InlineBrTarget
				or dnlib.DotNet.Emit.OperandType.ShortInlineBrTarget
				or dnlib.DotNet.Emit.OperandType.InlineSwitch;

		static string StripComment(string line) {
			var index = line.IndexOf("//", StringComparison.Ordinal);
			if (index < 0)
				return line;
			// Don't treat "//" inside a string literal as a comment.
			var quotes = 0;
			for (int i = 0; i < index; i++) {
				if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
					quotes++;
			}
			return quotes % 2 == 0 ? line.Substring(0, index) : line;
		}

		static object? ParseOperand(OpCode opCode, string text, MethodDef method, ModuleDefMD module, int line) {
			switch (opCode.OperandType) {
			case dnlib.DotNet.Emit.OperandType.InlineNone:
				return null;

			case dnlib.DotNet.Emit.OperandType.ShortInlineI:
				// ldc.i4.s takes a signed byte; the prefix opcodes take an unsigned one.
				if (opCode.Code == Code.Ldc_I4_S)
					return (sbyte)ParseInt64(text, line);
				return (byte)ParseInt64(text, line);

			case dnlib.DotNet.Emit.OperandType.InlineI:
				return (int)ParseInt64(text, line);

			case dnlib.DotNet.Emit.OperandType.InlineI8:
				return ParseInt64(text, line);

			case dnlib.DotNet.Emit.OperandType.ShortInlineR:
				return float.Parse(text, CultureInfo.InvariantCulture);

			case dnlib.DotNet.Emit.OperandType.InlineR:
				return double.Parse(text, CultureInfo.InvariantCulture);

			case dnlib.DotNet.Emit.OperandType.InlineString:
				return ParseString(text, line);

			case dnlib.DotNet.Emit.OperandType.InlineVar:
			case dnlib.DotNet.Emit.OperandType.ShortInlineVar:
				return ParseVariable(opCode, text, method, line);

			case dnlib.DotNet.Emit.OperandType.InlineMethod:
			case dnlib.DotNet.Emit.OperandType.InlineField:
			case dnlib.DotNet.Emit.OperandType.InlineType:
			case dnlib.DotNet.Emit.OperandType.InlineTok:
			case dnlib.DotNet.Emit.OperandType.InlineSig:
				return ParseMember(opCode, text, module, line);

			default:
				throw new McpToolException($"Line {line}: operand type {opCode.OperandType} is not supported by this assembler.");
			}
		}

		static long ParseInt64(string text, int line) {
			text = text.Trim();
			var negative = text.StartsWith("-", StringComparison.Ordinal);
			if (negative)
				text = text.Substring(1).Trim();
			long value;
			if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				if (!long.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
					throw new McpToolException($"Line {line}: '{text}' is not a number.");
			}
			else if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) {
				throw new McpToolException($"Line {line}: '{text}' is not a number.");
			}
			return negative ? -value : value;
		}

		static string ParseString(string text, int line) {
			text = text.Trim();
			if (text.Length < 2 || text[0] != '"' || text[text.Length - 1] != '"')
				throw new McpToolException($"Line {line}: ldstr needs a double-quoted string.");
			var body = text.Substring(1, text.Length - 2);
			var sb = new System.Text.StringBuilder(body.Length);
			for (int i = 0; i < body.Length; i++) {
				if (body[i] != '\\' || i + 1 >= body.Length) {
					sb.Append(body[i]);
					continue;
				}
				i++;
				sb.Append(body[i] switch {
					'n' => '\n',
					'r' => '\r',
					't' => '\t',
					'0' => '\0',
					'\\' => '\\',
					'\"' => '\"',
					_ => body[i],
				});
			}
			return sb.ToString();
		}

		static object ParseVariable(OpCode opCode, string text, MethodDef method, int line) {
			var name = opCode.Name ?? string.Empty;
			var isArgument = name.StartsWith("ldarg", StringComparison.OrdinalIgnoreCase) ||
				name.StartsWith("starg", StringComparison.OrdinalIgnoreCase);

			var token = text.Trim();
			// Accept the forms FormatIL emits: "V_0" for locals, "A_0" for arguments, or a bare index.
			if (token.StartsWith("V_", StringComparison.OrdinalIgnoreCase) || token.StartsWith("A_", StringComparison.OrdinalIgnoreCase))
				token = token.Substring(2);

			if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
				throw new McpToolException($"Line {line}: '{text}' is not a variable index.");

			if (isArgument) {
				if (index < 0 || index >= method.Parameters.Count)
					throw new McpToolException($"Line {line}: argument {index} is out of range (method has {method.Parameters.Count}).");
				return method.Parameters[index];
			}

			var body = method.Body;
			if (body is null || index < 0 || index >= body.Variables.Count)
				throw new McpToolException($"Line {line}: local {index} is out of range (method has {body?.Variables.Count ?? 0}).");
			return body.Variables[index];
		}

		static object ParseMember(OpCode opCode, string text, ModuleDefMD module, int line) {
			var token = text.Trim();
			var space = token.IndexOfAny(new[] { ' ', '\t' });
			if (space > 0)
				token = token.Substring(0, space);

			uint raw;
			try {
				raw = DnSpyWorkspace.ParseToken(token);
			}
			catch (McpToolException) {
				throw new McpToolException(
					$"Line {line}: '{opCode.Name}' needs a metadata token operand such as 0x0A000123. " +
					"get_method_il prints the token for every member operand, so copy it from there.");
			}

			IMDTokenProvider? resolved;
			try {
				resolved = module.ResolveToken(raw);
			}
			catch (Exception) {
				resolved = null;
			}
			if (resolved is null)
				throw new McpToolException($"Line {line}: token {token} does not resolve in '{module.Name}'.");

			// Sanity-check the resolved kind against what the opcode expects, so a mistyped token
			// fails here rather than producing an assembly that won't verify.
			switch (opCode.OperandType) {
			case dnlib.DotNet.Emit.OperandType.InlineMethod:
				if (resolved is not IMethod)
					throw new McpToolException($"Line {line}: token {token} is a {resolved.GetType().Name}, but '{opCode.Name}' needs a method.");
				break;
			case dnlib.DotNet.Emit.OperandType.InlineField:
				if (resolved is not IField)
					throw new McpToolException($"Line {line}: token {token} is a {resolved.GetType().Name}, but '{opCode.Name}' needs a field.");
				break;
			case dnlib.DotNet.Emit.OperandType.InlineType:
				if (resolved is not ITypeDefOrRef)
					throw new McpToolException($"Line {line}: token {token} is a {resolved.GetType().Name}, but '{opCode.Name}' needs a type.");
				break;
			}
			return resolved;
		}
	}
}
