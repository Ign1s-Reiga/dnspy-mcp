using System;
using System.Collections.Generic;
using System.Text;
using dnlib.DotNet;

namespace DnSpyMCP.Host {
	/// <summary>
	/// Renders dnlib type signatures as C# source. Only needed to build the mirror class that
	/// <see cref="CSharpPatcher"/> compiles, so it aims for "always fully qualified and unambiguous"
	/// rather than pretty.
	/// </summary>
	static class CSharpTypeWriter {
		/// <summary>Thrown when a signature has no legal C# spelling (compiler-generated names, mostly).</summary>
		public sealed class UnwritableTypeException : Exception {
			public UnwritableTypeException(string message) : base(message) { }
		}

		static readonly Dictionary<ElementType, string> keywords = new Dictionary<ElementType, string> {
			[ElementType.Void] = "void",
			[ElementType.Boolean] = "bool",
			[ElementType.Char] = "char",
			[ElementType.I1] = "sbyte",
			[ElementType.U1] = "byte",
			[ElementType.I2] = "short",
			[ElementType.U2] = "ushort",
			[ElementType.I4] = "int",
			[ElementType.U4] = "uint",
			[ElementType.I8] = "long",
			[ElementType.U8] = "ulong",
			[ElementType.R4] = "float",
			[ElementType.R8] = "double",
			[ElementType.String] = "string",
			[ElementType.Object] = "object",
			[ElementType.I] = "global::System.IntPtr",
			[ElementType.U] = "global::System.UIntPtr",
			[ElementType.TypedByRef] = "global::System.TypedReference",
		};

		public static string Write(TypeSig? sig) {
			if (sig is null)
				throw new UnwritableTypeException("null type signature");

			switch (sig) {
			case CorLibTypeSig corLib when keywords.TryGetValue(corLib.ElementType, out var keyword):
				return keyword;

			case ClassSig cls:
				return WriteTypeDefOrRef(cls.TypeDefOrRef);

			case ValueTypeSig value:
				return WriteTypeDefOrRef(value.TypeDefOrRef);

			case GenericInstSig generic: {
				var args = new List<string>();
				foreach (var arg in generic.GenericArguments)
					args.Add(Write(arg));
				return WriteTypeDefOrRef(generic.GenericType?.TypeDefOrRef, args);
			}

			case SZArraySig szArray:
				return Write(szArray.Next) + "[]";

			case ArraySig array:
				return Write(array.Next) + "[" + new string(',', Math.Max(0, (int)array.Rank - 1)) + "]";

			case ByRefSig byRef:
				// Direction is decided by the parameter, not the signature.
				return Write(byRef.Next);

			case PtrSig ptr:
				return Write(ptr.Next) + "*";

			case PinnedSig pinned:
				return Write(pinned.Next);

			case ModifierSig modifier:
				return Write(modifier.Next);

			case GenericVar genericVar:
				return "T" + genericVar.Number.ToString();

			case GenericMVar genericMVar:
				return "TM" + genericMVar.Number.ToString();

			default:
				if (sig.IsCorLibType && keywords.TryGetValue(sig.ElementType, out var fallback))
					return fallback;
				throw new UnwritableTypeException($"cannot write '{sig}' as C#");
			}
		}

		public static string WriteTypeDefOrRef(ITypeDefOrRef? type, List<string>? genericArguments = null) {
			if (type is null)
				throw new UnwritableTypeException("null type reference");

			if (type is TypeSpec spec)
				return Write(spec.TypeSig);

			// Build the nested chain outermost-first: Outer/Inner becomes Outer.Inner in C#.
			var parts = new List<ITypeDefOrRef>();
			var current = type;
			while (current is not null) {
				parts.Insert(0, current);
				current = current.DeclaringType;
			}

			var sb = new StringBuilder();
			var ns = parts[0].Namespace?.ToString() ?? string.Empty;
			sb.Append("global::");
			if (ns.Length > 0)
				sb.Append(ns).Append('.');

			var consumed = 0;
			for (int i = 0; i < parts.Count; i++) {
				if (i > 0)
					sb.Append('.');
				var name = UTF8String.ToSystemStringOrEmpty(parts[i].Name);
				var arity = 0;
				var tick = name.LastIndexOf('`');
				if (tick >= 0 && int.TryParse(name.Substring(tick + 1), out var parsed)) {
					arity = parsed;
					name = name.Substring(0, tick);
				}
				Validate(name);
				sb.Append(name);

				// Generic arguments belong to whichever nesting level declared them.
				if (arity > 0 && genericArguments is not null) {
					var take = Math.Min(arity - consumed, genericArguments.Count - consumed);
					if (take > 0) {
						sb.Append('<');
						for (int a = 0; a < take; a++) {
							if (a > 0)
								sb.Append(", ");
							sb.Append(genericArguments[consumed + a]);
						}
						sb.Append('>');
						consumed += take;
					}
				}
			}
			return sb.ToString();
		}

		/// <summary>Compiler-generated members are named things like &lt;Enter&gt;d__9, which C# cannot spell.</summary>
		public static void Validate(string identifier) {
			if (identifier.Length == 0)
				throw new UnwritableTypeException("empty identifier");
			foreach (var c in identifier) {
				if (!char.IsLetterOrDigit(c) && c != '_')
					throw new UnwritableTypeException($"'{identifier}' is not a legal C# identifier");
			}
			if (char.IsDigit(identifier[0]))
				throw new UnwritableTypeException($"'{identifier}' is not a legal C# identifier");
		}

		public static bool IsWritableIdentifier(string identifier) {
			try {
				Validate(identifier);
				return true;
			}
			catch (UnwritableTypeException) {
				return false;
			}
		}
	}
}
