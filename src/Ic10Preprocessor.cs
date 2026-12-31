// Copyright (c) 2026 Aelita Styles
// IC10 preprocessing and define/alias rules adapted from StationeersIC10Editor by aproposmath (MIT License)
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stationeers.Compiler;

/// <summary>
/// Expands <c>#include</c> directives (with deduplication and cycle detection), parses IC10 lines
/// into typed <see cref="Ic10Program"/> IR, substitutes safe <c>define</c>/<c>alias</c> bindings,
/// and lifts hardcoded numeric relative jump offsets into synthetic labels so later passes can
/// freely insert or delete instructions without breaking jumps.
/// </summary>
internal static class Ic10Preprocessor {
	/// <summary>Single expanded source line with provenance and lexical classification flags.</summary>
	internal sealed class RawLine {
		public string RawText;
		public Ic10SourceLocation Origin;
		public List<string> Tokens;
		public bool Keep;
		public bool IsLabel;
		public bool IsDefine;
		public bool IsAlias;
	}

	/// <summary>Expands all <c>#include</c> directives into a flat list of parsed raw lines.</summary>
	public static bool Expand(
		string source,
		string rootFileName,
		Func<string, string> includeResolver,
		out List<RawLine> expanded,
		out string error
	) {
		expanded = new List<RawLine>();
		HashSet<string> stack = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> includedOnce = new(StringComparer.OrdinalIgnoreCase);
		return ExpandRecursive(source ?? string.Empty, rootFileName ?? "Buffer", includeResolver, stack, includedOnce, expanded, out error);
	}

	/// <summary>Lowers expanded raw lines into a typed <see cref="Ic10Program"/> ready for optimisation passes.</summary>
	public static Ic10Program LowerToIr(List<RawLine> expanded) {
		CollectDefinitions(expanded, out HashSet<string> definedLabels, out Dictionary<string, string> defines, out HashSet<string> reassignedAliases);
		Dictionary<int, string> syntheticLabelsAtLine = CreateSyntheticRelativeLabels(expanded, defines, definedLabels);

		Ic10Program program = new();
		for (int i = 0; i < expanded.Count; i++) {
			EmitSyntheticLabelIfPresent(program, syntheticLabelsAtLine, i, expanded[i].Origin);
			LowerRawLine(expanded[i], i, expanded.Count, definedLabels, defines, reassignedAliases, syntheticLabelsAtLine, program);
		}

		Ic10SourceLocation endOrigin = expanded.Count > 0 ? expanded[expanded.Count - 1].Origin : new Ic10SourceLocation("Buffer", 1);
		EmitSyntheticLabelIfPresent(program, syntheticLabelsAtLine, expanded.Count, endOrigin);
		return program;
	}

	private static void CollectDefinitions(
		List<RawLine> expanded,
		out HashSet<string> definedLabels,
		out Dictionary<string, string> defines,
		out HashSet<string> reassignedAliases
	) {
		definedLabels = new HashSet<string>(StringComparer.Ordinal);
		defines = new Dictionary<string, string>(StringComparer.Ordinal);
		reassignedAliases = new HashSet<string>(StringComparer.Ordinal);
		HashSet<string> seenAliases = new(StringComparer.Ordinal);

		for (int i = 0; i < expanded.Count; i++) {
			CollectLineDefinition(expanded[i], definedLabels, defines, reassignedAliases, seenAliases);
		}
	}

	private static void CollectLineDefinition(
		RawLine line,
		HashSet<string> definedLabels,
		Dictionary<string, string> defines,
		HashSet<string> reassignedAliases,
		HashSet<string> seenAliases
	) {
		if (line.IsLabel) {
			string lbl = line.Tokens[0].TrimEnd(':');
			if (!string.IsNullOrEmpty(lbl)) definedLabels.Add(lbl);
		}
		if (line.Keep) return;

		if (line.IsDefine && line.Tokens.Count >= 3) {
			defines[line.Tokens[1]] = line.Tokens[2];
		} else if (line.IsAlias && line.Tokens.Count >= 3) {
			string name = line.Tokens[1];
			if (!seenAliases.Add(name) || defines.ContainsKey(name)) {
				reassignedAliases.Add(name);
				defines.Remove(name);
			} else {
				defines[name] = line.Tokens[2];
			}
		}
	}

	private static Dictionary<int, string> CreateSyntheticRelativeLabels(
		List<RawLine> expanded,
		Dictionary<string, string> defines,
		HashSet<string> definedLabels
	) {
		Dictionary<int, string> syntheticLabelsAtLine = new();
		int syntheticId = 0;
		for (int i = 0; i < expanded.Count; i++) {
			if (!TryGetRelativeJumpTargetIndex(expanded[i], i, expanded.Count, defines, out int targetIdx)) {
				continue;
			}
			if (!syntheticLabelsAtLine.ContainsKey(targetIdx)) {
				string synName = $"__rel_{syntheticId++}";
				syntheticLabelsAtLine[targetIdx] = synName;
				definedLabels.Add(synName);
			}
		}
		return syntheticLabelsAtLine;
	}

	private static bool TryGetRelativeJumpTargetIndex(
		RawLine line,
		int lineIndex,
		int expandedCount,
		Dictionary<string, string> defines,
		out int targetIdx
	) {
		targetIdx = 0;
		if (line.Tokens.Count < 2 || !Ic10Isa.IsRelativeJump(line.Tokens[0].ToLowerInvariant())) {
			return false;
		}
		string lastTok = line.Tokens[line.Tokens.Count - 1];
		if (defines.TryGetValue(lastTok, out string rep) && rep != null) lastTok = rep;
		if (!int.TryParse(lastTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int relOffset)) {
			return false;
		}
		targetIdx = Math.Max(0, Math.Min(expandedCount, lineIndex + relOffset));
		return true;
	}

	private static void EmitSyntheticLabelIfPresent(
		Ic10Program program,
		Dictionary<int, string> syntheticLabelsAtLine,
		int lineIndex,
		Ic10SourceLocation origin
	) {
		if (syntheticLabelsAtLine.TryGetValue(lineIndex, out string synLabel)) {
			program.Instructions.Add(new Ic10Instruction {
				LabelName = synLabel,
				Origin = origin
			});
		}
	}

	private static void LowerRawLine(
		RawLine line,
		int lineIndex,
		int expandedCount,
		HashSet<string> definedLabels,
		Dictionary<string, string> defines,
		HashSet<string> reassignedAliases,
		Dictionary<int, string> syntheticLabelsAtLine,
		Ic10Program program
	) {
		if (line.Tokens.Count == 0) return;

		if (line.IsLabel) {
			program.Instructions.Add(new Ic10Instruction {
				LabelName = line.Tokens[0].TrimEnd(':'),
				Origin = line.Origin,
				Keep = line.Keep
			});
			return;
		}

		if (ShouldDropSubstitutedDirective(line, reassignedAliases)) {
			return;
		}

		string effectiveOpcode = line.Tokens[0].ToLowerInvariant();
		List<Ic10Operand> args = LowerInstructionArgs(
			line, lineIndex, expandedCount, definedLabels, defines, syntheticLabelsAtLine, program, ref effectiveOpcode
		);

		program.Instructions.Add(new Ic10Instruction {
			Opcode = effectiveOpcode,
			Args = args,
			Origin = line.Origin,
			Keep = line.Keep
		});
	}

	private static bool ShouldDropSubstitutedDirective(RawLine line, HashSet<string> reassignedAliases) {
		if (line.Keep || line.Tokens.Count < 3) return false;
		if (line.IsDefine) return true;
		return line.IsAlias && !reassignedAliases.Contains(line.Tokens[1]);
	}

	private static List<Ic10Operand> LowerInstructionArgs(
		RawLine line,
		int lineIndex,
		int expandedCount,
		HashSet<string> definedLabels,
		Dictionary<string, string> defines,
		Dictionary<int, string> syntheticLabelsAtLine,
		Ic10Program program,
		ref string effectiveOpcode
	) {
		string opcode = effectiveOpcode;
		bool isRelJump = Ic10Isa.IsRelativeJump(opcode);
		List<Ic10Operand> args = new(line.Tokens.Count - 1);

		for (int t = 1; t < line.Tokens.Count; t++) {
			bool isLast = t == line.Tokens.Count - 1;
			SplitTokenSuffix(line.Tokens[t], out string tok, out string suffix);
			if (defines.TryGetValue(tok, out string replacement) && replacement != null) {
				tok = replacement;
			}

			if (isRelJump && isLast && TryLiftRelativeJumpTarget(tok, opcode, lineIndex, expandedCount, definedLabels, syntheticLabelsAtLine, out string absOpcode, out Ic10Operand lifted)) {
				effectiveOpcode = absOpcode;
				args.Add(lifted);
				continue;
			}

			Ic10Operand operand = ParseOperand(tok, suffix, definedLabels, program);
			RecordDynamicJumpIfApplicable(effectiveOpcode, isLast, operand, program);
			args.Add(operand);
		}
		return args;
	}

	private static void RecordDynamicJumpIfApplicable(string opcode, bool isLast, Ic10Operand operand, Ic10Program program) {
		if (isLast && Ic10Isa.IsBranchOrJump(opcode) && operand.Kind == Ic10OperandKind.Register && operand.RegisterIndex != Ic10Isa.RegRa) {
			program.HasDynamicJumps = true;
		}
	}

	private static void SplitTokenSuffix(string rawTok, out string tok, out string suffix) {
		int colon = rawTok.IndexOf(':');
		if (colon > 0 && !Ic10Lexer.IsMacroLiteral(rawTok)) {
			suffix = rawTok.Substring(colon);
			tok = rawTok.Substring(0, colon);
		} else {
			suffix = string.Empty;
			tok = rawTok;
		}
	}

	private static bool TryLiftRelativeJumpTarget(
		string tok,
		string opcode,
		int lineIndex,
		int expandedCount,
		HashSet<string> definedLabels,
		Dictionary<int, string> syntheticLabelsAtLine,
		out string absOpcode,
		out Ic10Operand lifted
	) {
		absOpcode = opcode;
		lifted = null;
		if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int relOff)) {
			int targetIdx = Math.Max(0, Math.Min(expandedCount, lineIndex + relOff));
			if (syntheticLabelsAtLine.TryGetValue(targetIdx, out string targetLbl)) {
				absOpcode = Ic10Isa.RelativeToAbsolute(opcode);
				lifted = Ic10Operand.FromLabel(targetLbl);
				return true;
			}
		}
		if (definedLabels.Contains(tok)) {
			absOpcode = Ic10Isa.RelativeToAbsolute(opcode);
			lifted = Ic10Operand.FromLabel(tok);
			return true;
		}
		return false;
	}

	/// <summary>Parses a single raw IC10 operand token into a typed <see cref="Ic10Operand"/>.</summary>
	private static Ic10Operand ParseOperand(string tok, string suffix, HashSet<string> definedLabels, Ic10Program program) {
		if (Ic10Isa.IsIndirectOperand(tok)) {
			program.HasIndirectRegisters = true;
			return new Ic10Operand { Kind = Ic10OperandKind.Raw, Text = tok, Suffix = suffix };
		}

		if (Ic10Isa.TryParseRegister(tok, out int regIdx)) {
			return Ic10Operand.FromRegister(regIdx, suffix);
		}

		if (Ic10Isa.IsDirectDevice(tok)) {
			return new Ic10Operand { Kind = Ic10OperandKind.Device, Text = tok, Suffix = suffix };
		}

		if (definedLabels.Contains(tok)) {
			return Ic10Operand.FromLabel(tok);
		}

		if (Ic10Lexer.TryParseLiteral(tok, out double numVal)) {
			return Ic10Operand.FromNumber(numVal, tok);
		}

		if (Ic10Isa.BuiltinConstants.TryGetValue(tok, out double constVal)) {
			return Ic10Operand.FromNumber(constVal, tok);
		}

		return new Ic10Operand { Kind = Ic10OperandKind.Identifier, Text = tok, Suffix = suffix };
	}

	/// <summary>Recursively expands <c>#include</c> directives while detecting include cycles and depth limits.</summary>
	private static bool ExpandRecursive(
		string text,
		string fileName,
		Func<string, string> resolver,
		HashSet<string> stack,
		HashSet<string> includedOnce,
		List<RawLine> output,
		out string error
	) {
		error = string.Empty;
		string[] rawLines = Ic10Lexer.SplitLines(text);

		for (int i = 0; i < rawLines.Length; i++) {
			string raw = rawLines[i];
			if (TryParseIncludeTarget(raw.Trim(), out string includeTarget)) {
				if (!TryExpandInclude(includeTarget, fileName, i + 1, resolver, stack, includedOnce, output, out error)) {
					return false;
				}
				continue;
			}

			output.Add(ParseRawLine(raw, new Ic10SourceLocation(fileName, i + 1)));
		}

		return true;
	}

	private static bool TryExpandInclude(
		string includeTarget,
		string fileName,
		int lineNumber,
		Func<string, string> resolver,
		HashSet<string> stack,
		HashSet<string> includedOnce,
		List<RawLine> output,
		out string error
	) {
		error = string.Empty;
		if (string.IsNullOrWhiteSpace(includeTarget)) {
			error = $"{fileName}:{lineNumber}: Empty #include path";
			return false;
		}
		if (stack.Contains(includeTarget)) {
			error = $"{fileName}:{lineNumber}: Circular #include '{includeTarget}'";
			return false;
		}
		if (includedOnce.Contains(includeTarget)) {
			return true;
		}
		if (!TryResolveIncludeCode(includeTarget, fileName, lineNumber, resolver, out string includedCode, out error)) {
			return false;
		}

		includedOnce.Add(includeTarget);
		stack.Add(includeTarget);
		bool ok = ExpandRecursive(includedCode, includeTarget, resolver, stack, includedOnce, output, out error);
		stack.Remove(includeTarget);
		return ok;
	}

	private static bool TryResolveIncludeCode(
		string includeTarget,
		string fileName,
		int lineNumber,
		Func<string, string> resolver,
		out string includedCode,
		out string error
	) {
		includedCode = null;
		error = string.Empty;
		if (resolver == null) {
			error = $"{fileName}:{lineNumber}: Cannot resolve #include '{includeTarget}'";
			return false;
		}
		includedCode = resolver(includeTarget);
		if (includedCode == null) {
			error = $"{fileName}:{lineNumber}: Include not found '{includeTarget}'";
			return false;
		}
		return true;
	}

	/// <summary>Extracts the include path from a <c>#include "..."</c> directive line.</summary>
	internal static bool TryParseIncludeTarget(string trimmedLine, out string target) {
		target = string.Empty;
		if (!Ic10Lexer.StartsWithInclude(trimmedLine, 0, trimmedLine.Length)) {
			return false;
		}
		string rest = trimmedLine.Substring(8).Trim();
		int commentIdx = Ic10Lexer.FindUnquotedHash(rest);
		if (commentIdx >= 0) {
			rest = rest.Substring(0, commentIdx).Trim();
		}
		if (rest.Length >= 2 && rest[0] == '"' && rest[rest.Length - 1] == '"') {
			rest = rest.Substring(1, rest.Length - 2).Trim();
		}
		target = rest;
		return true;
	}

	/// <summary>Strips comments, parses <c># KEEP</c> markers, and tokenises a single source line.</summary>
	private static RawLine ParseRawLine(string raw, Ic10SourceLocation origin) {
		bool keep = raw.TrimEnd().EndsWith("# KEEP", StringComparison.OrdinalIgnoreCase);
		int commentIdx = Ic10Lexer.FindUnquotedHash(raw);
		string codePart = commentIdx >= 0 ? raw.Substring(0, commentIdx) : raw;
		List<string> tokens = Ic10Lexer.TokeniseCode(codePart);

		bool isLabel = tokens.Count == 1 && tokens[0].EndsWith(":", StringComparison.Ordinal);
		bool isDefine = tokens.Count >= 3 && tokens[0].Equals("define", StringComparison.OrdinalIgnoreCase);
		bool isAlias = tokens.Count >= 3 && tokens[0].Equals("alias", StringComparison.OrdinalIgnoreCase);

		return new RawLine {
			RawText = raw,
			Origin = origin,
			Tokens = tokens,
			Keep = keep && tokens.Count > 0,
			IsLabel = isLabel,
			IsDefine = isDefine,
			IsAlias = isAlias
		};
	}
}
