// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>Severity level for an <see cref="Ic10Diagnostic"/>.</summary>
public enum Ic10DiagnosticSeverity {
	Error = 1,
	Warning = 2,
	Info = 3
}

/// <summary>Structured diagnostic produced by <see cref="Ic10Linter"/>.</summary>
public sealed class Ic10Diagnostic {
	public string Code { get; }
	public Ic10DiagnosticSeverity Severity { get; }
	public string File { get; }
	/// <summary>1-based line number.</summary>
	public int Line { get; }
	/// <summary>1-based column number.</summary>
	public int Column { get; }
	/// <summary>1-based end column (exclusive).</summary>
	public int EndColumn { get; }
	public string Message { get; }

	public Ic10Diagnostic(
		string code,
		Ic10DiagnosticSeverity severity,
		string file,
		int line,
		int column,
		int endColumn,
		string message
	) {
		Code = code ?? string.Empty;
		Severity = severity;
		File = file ?? string.Empty;
		Line = line < 1 ? 1 : line;
		Column = column < 1 ? 1 : column;
		EndColumn = endColumn > Column ? endColumn : Column + 1;
		Message = message ?? string.Empty;
	}

	/// <inheritdoc />
	public override string ToString() {
		string sev = Severity switch {
			Ic10DiagnosticSeverity.Error => "error",
			Ic10DiagnosticSeverity.Warning => "warning",
			_ => "info"
		};
		string loc = string.IsNullOrEmpty(File) ? $"L{Line}:{Column}" : $"{File}:{Line}:{Column}";
		return $"{loc}: {sev} [{Code}]: {Message}";
	}
}

/// <summary>Kind of top-level IC10 symbol extracted from source text.</summary>
public enum Ic10SymbolKind {
	Label = 1,
	Define = 2,
	Alias = 3
}

/// <summary>Symbol declaration located in an IC10 source document.</summary>
public sealed class Ic10SymbolInfo {
	public string Name { get; }
	public Ic10SymbolKind Kind { get; }
	public string Value { get; }
	/// <summary>1-based line number.</summary>
	public int Line { get; }
	/// <summary>1-based column number.</summary>
	public int Column { get; }

	public Ic10SymbolInfo(string name, Ic10SymbolKind kind, string value, int line, int column) {
		Name = name;
		Kind = kind;
		Value = value ?? string.Empty;
		Line = line;
		Column = column;
	}
}

/// <summary>Token text paired with its exact 1-based start column on the source line.</summary>
internal readonly struct Ic10TokenSpan {
	public readonly string Text;
	public readonly int StartCol;

	public Ic10TokenSpan(string text, int startCol) {
		Text = text;
		StartCol = startCol;
	}

	public int EndCol => StartCol + Text.Length;
}

/// <summary>
/// Pure C# IC10 static analyser and symbol extractor shared by the CLI linter and LSP server.
/// </summary>
public static class Ic10Linter {
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is a recognised IC10 instruction or directive.</summary>
	public static bool IsKnownOpcode(string opcode) => KnownOpcodeCatalog.Contains(opcode);

	/// <summary>Returns all known IC10 opcodes and directives.</summary>
	public static IReadOnlyList<string> GetAllKnownOpcodes() => KnownOpcodeCatalog.All;

	/// <summary>Extracts labels, <c>define</c> constants, and <c>alias</c> declarations from <paramref name="source"/>.</summary>
	public static List<Ic10SymbolInfo> ExtractSymbols(string source) {
		List<Ic10SymbolInfo> symbols = new();
		if (string.IsNullOrEmpty(source)) return symbols;

		string[] lines = SplitLines(source);
		for (int i = 0; i < lines.Length; i++) {
			TryExtractLineSymbol(lines[i], i + 1, symbols);
		}
		return symbols;
	}

	/// <summary>Analyses an IC10 script and returns structured errors and warnings.</summary>
	public static List<Ic10Diagnostic> Lint(
		string source,
		string fileName = "<stdin>",
		Ic10ChipProfile profile = null,
		Func<string, string> includeResolver = null
	) {
		Ic10ChipProfile target = profile ?? Ic10ChipProfile.Vanilla;
		List<Ic10Diagnostic> diagnostics = new();
		string safeSource = source ?? string.Empty;
		string[] lines = SplitLines(safeSource);

		LintState state = new(fileName, target, diagnostics);
		ScanSourceLines(lines, state);
		Ic10LinterBudgetChecks.CheckExpandedAndBudget(safeSource, fileName, target, includeResolver, state);
		ReportUnusedDeclarations(state);

		return diagnostics;
	}

	private static void ScanSourceLines(string[] lines, LintState state) {
		bool afterUnconditionalJump = false;

		for (int i = 0; i < lines.Length; i++) {
			int lineNo = i + 1;
			string raw = lines[i];
			CheckLineLength(raw, lineNo, state);

			if (IsIncludeDirective(raw)) {
				afterUnconditionalJump = false;
				continue;
			}
			if (!StripCommentAndCheckQuotes(raw, out string code)) {
				state.Add("IC001", Ic10DiagnosticSeverity.Error, lineNo, 1, raw.Length + 1, "Unclosed quote.");
				continue;
			}

			List<Ic10TokenSpan> tokens = TokeniseWithSpans(code);
			if (tokens.Count == 0) continue;

			afterUnconditionalJump = InspectCodeLine(tokens, lineNo, afterUnconditionalJump, state);
		}
	}

	private static bool IsIncludeDirective(string raw) {
		string trimmed = raw.TrimStart();
		return trimmed.StartsWith("#include", StringComparison.OrdinalIgnoreCase);
	}

	private static void CheckLineLength(string raw, int lineNo, LintState state) {
		if (raw.Length > Ic10SyntaxHighlighter.MaxVanillaLineLength) {
			state.Add(
				"IC002",
				Ic10DiagnosticSeverity.Warning,
				lineNo,
				Ic10SyntaxHighlighter.MaxVanillaLineLength + 1,
				raw.Length + 1,
				$"Line exceeds {Ic10SyntaxHighlighter.MaxVanillaLineLength} chars ({raw.Length})."
			);
		}
	}

	private static bool InspectCodeLine(
		List<Ic10TokenSpan> tokens,
		int lineNo,
		bool afterUnconditionalJump,
		LintState state
	) {
		Ic10TokenSpan first = tokens[0];
		if (first.Text.EndsWith(":", StringComparison.Ordinal) && first.Text.Length > 1) {
			RecordLabel(first, lineNo, state);
			return false;
		}
		if (first.Text == "define" || first.Text == "alias") {
			RecordDirective(first, tokens, lineNo, state);
			return afterUnconditionalJump;
		}
		if (afterUnconditionalJump) {
			state.Add("IC010", Ic10DiagnosticSeverity.Warning, lineNo, first.StartCol, first.EndCol, "Unreachable code.");
		}

		InspectInstruction(tokens, lineNo, state);
		return first.Text == "j" || first.Text == "jr" || first.Text == "hcf";
	}

	private static void RecordLabel(Ic10TokenSpan first, int lineNo, LintState state) {
		string labelName = first.Text.Substring(0, first.Text.Length - 1);
		if (!state.Labels.ContainsKey(labelName)) {
			state.Labels[labelName] = new Ic10SymbolInfo(labelName, Ic10SymbolKind.Label, string.Empty, lineNo, first.StartCol);
		} else {
			state.Add("IC006", Ic10DiagnosticSeverity.Warning, lineNo, first.StartCol, first.StartCol + labelName.Length, $"Duplicate label '{labelName}'.");
		}
	}

	private static void RecordDirective(Ic10TokenSpan first, List<Ic10TokenSpan> tokens, int lineNo, LintState state) {
		if (tokens.Count < 3) {
			state.Add("IC005", Ic10DiagnosticSeverity.Error, lineNo, first.StartCol, first.EndCol, $"Directive '{first.Text}' requires a name and a value.");
			return;
		}
		Ic10TokenSpan nameTok = tokens[1];
		Ic10TokenSpan valTok = tokens[2];
		Ic10SymbolKind kind = first.Text == "define" ? Ic10SymbolKind.Define : Ic10SymbolKind.Alias;
		state.Declarations[nameTok.Text] = new Ic10SymbolInfo(nameTok.Text, kind, valTok.Text, lineNo, nameTok.StartCol);
		state.UsedIdentifiers.Add(valTok.Text);
	}

	private static void InspectInstruction(List<Ic10TokenSpan> tokens, int lineNo, LintState state) {
		Ic10TokenSpan op = tokens[0];
		if (!IsKnownOpcode(op.Text)) {
			state.Add("IC005", Ic10DiagnosticSeverity.Error, lineNo, op.StartCol, op.EndCol, $"Unknown opcode '{op.Text}'.");
		}

		CheckStackAddress(tokens, lineNo, state);
		RecordTokenReferences(op.Text, tokens, lineNo, state);
	}

	private static void CheckStackAddress(List<Ic10TokenSpan> tokens, int lineNo, LintState state) {
		if (!TryExtractStackAddressToken(tokens, out Ic10TokenSpan addrTok)) return;
		if (!double.TryParse(addrTok.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double addr)) return;
		if (double.IsNaN(addr) || double.IsInfinity(addr) || addr < 0.0 || addr >= state.Profile.StackSize) {
			state.Add(
				"IC003",
				Ic10DiagnosticSeverity.Error,
				lineNo,
				addrTok.StartCol,
				addrTok.EndCol,
				$"Stack address {addr:0.##} out of range (0..{state.Profile.StackSize - 1})."
			);
		}
	}

	private static bool TryExtractStackAddressToken(List<Ic10TokenSpan> tokens, out Ic10TokenSpan addrTok) {
		addrTok = default;
		if (tokens.Count < 3) return false;
		if (tokens[0].Text == "poke") { addrTok = tokens[1]; return true; }
		if (tokens.Count < 4) return false;
		if (tokens[0].Text == "get" && tokens[2].Text == "db") { addrTok = tokens[3]; return true; }
		if (tokens[0].Text == "put" && tokens[1].Text == "db") { addrTok = tokens[2]; return true; }
		return false;
	}

	private static void RecordTokenReferences(string op, List<Ic10TokenSpan> tokens, int lineNo, LintState state) {
		for (int i = 1; i < tokens.Count; i++) {
			state.UsedIdentifiers.Add(tokens[i].Text);
		}
		if (Ic10Isa.IsBranchOrJump(op) && !Ic10Isa.IsRelativeJump(op) && tokens.Count >= 2) {
			Ic10TokenSpan target = tokens[tokens.Count - 1];
			if (IsLabelCandidate(target.Text)) {
				state.BranchTargets.Add((target.Text, lineNo, target.StartCol));
			}
		}
	}

	private static bool IsLabelCandidate(string token) {
		if (string.IsNullOrEmpty(token)) return false;
		if (Ic10Isa.TryParseRegister(token, out _) || Ic10Isa.IsIndirectOperand(token)) return false;
		if (Ic10Isa.BuiltinConstants.ContainsKey(token)) return false;
		if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return false;
		if (token.StartsWith("$", StringComparison.Ordinal) || token.StartsWith("%", StringComparison.Ordinal)) return false;
		return true;
	}

	private static void ReportUnusedDeclarations(LintState state) {
		foreach ((string target, int line, int col) in state.BranchTargets.Where(
			b => !state.IsKnownSymbol(b.Target))) {
			state.Add("IC007", Ic10DiagnosticSeverity.Error, line, col, col + target.Length, $"Undefined label '{target}'.");
		}

		foreach (Ic10SymbolInfo label in state.Labels.Values.Where(l => !state.UsedIdentifiers.Contains(l.Name))) {
			state.Add("IC008", Ic10DiagnosticSeverity.Warning, label.Line, label.Column, label.Column + label.Name.Length, $"Unused label '{label.Name}'.");
		}

		foreach (Ic10SymbolInfo decl in state.Declarations.Values.Where(d => !state.UsedIdentifiers.Contains(d.Name))) {
			string kindWord = decl.Kind == Ic10SymbolKind.Define ? "define" : "alias";
			state.Add("IC009", Ic10DiagnosticSeverity.Warning, decl.Line, decl.Column, decl.Column + decl.Name.Length, $"Unused {kindWord} '{decl.Name}'.");
		}
	}

	private static void TryExtractLineSymbol(string rawLine, int lineNo, List<Ic10SymbolInfo> symbols) {
		if (!StripCommentAndCheckQuotes(rawLine, out string code)) return;
		List<Ic10TokenSpan> tokens = TokeniseWithSpans(code);
		if (tokens.Count == 0) return;

		AddSymbolFromTokens(tokens, lineNo, symbols);
	}

	private static void AddSymbolFromTokens(List<Ic10TokenSpan> tokens, int lineNo, List<Ic10SymbolInfo> symbols) {
		Ic10TokenSpan first = tokens[0];
		if (first.Text.EndsWith(":", StringComparison.Ordinal) && first.Text.Length > 1) {
			string name = first.Text.Substring(0, first.Text.Length - 1);
			symbols.Add(new Ic10SymbolInfo(name, Ic10SymbolKind.Label, string.Empty, lineNo, first.StartCol));
			return;
		}
		if (tokens.Count >= 3 && (first.Text == "define" || first.Text == "alias")) {
			Ic10SymbolKind kind = first.Text == "define" ? Ic10SymbolKind.Define : Ic10SymbolKind.Alias;
			symbols.Add(new Ic10SymbolInfo(tokens[1].Text, kind, tokens[2].Text, lineNo, tokens[1].StartCol));
		}
	}

	internal static bool StripCommentAndCheckQuotes(string line, out string code) {
		bool inQuotes = false;
		int codeEnd = line.Length;
		for (int i = 0; i < line.Length; i++) {
			char c = line[i];
			if (c == '"') {
				inQuotes = !inQuotes;
			} else if (c == '#' && !inQuotes) {
				codeEnd = i;
				break;
			}
		}
		code = line.Substring(0, codeEnd);
		return !inQuotes;
	}

	internal static List<Ic10TokenSpan> TokeniseWithSpans(string line) {
		List<Ic10TokenSpan> tokens = new();
		int i = 0;
		while (i < line.Length) {
			while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
			if (i >= line.Length) break;

			int start = i;
			i = AdvanceTokenEnd(line, i);
			tokens.Add(new Ic10TokenSpan(line.Substring(start, i - start), start + 1));
		}
		return tokens;
	}

	private static int AdvanceTokenEnd(string line, int start) {
		bool inQuotes = false;
		int i = start;
		while (i < line.Length) {
			char c = line[i];
			if (c == '"') {
				inQuotes = !inQuotes;
			} else if (!inQuotes && (c == ' ' || c == '\t')) {
				break;
			}
			i++;
		}
		return i;
	}

	private static string[] SplitLines(string source) =>
		source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

	internal sealed class LintState {
		public string FileName { get; }
		public Ic10ChipProfile Profile { get; }
		public List<Ic10Diagnostic> Diagnostics { get; }
		public Dictionary<string, Ic10SymbolInfo> Labels { get; } = new(StringComparer.Ordinal);
		public Dictionary<string, Ic10SymbolInfo> Declarations { get; } = new(StringComparer.Ordinal);
		public HashSet<string> IncludedSymbols { get; } = new(StringComparer.Ordinal);
		public HashSet<string> UsedIdentifiers { get; } = new(StringComparer.Ordinal);
		public List<(string Target, int Line, int Col)> BranchTargets { get; } = new();

		public LintState(string fileName, Ic10ChipProfile profile, List<Ic10Diagnostic> diagnostics) {
			FileName = fileName;
			Profile = profile;
			Diagnostics = diagnostics;
		}

		public bool IsKnownSymbol(string name) =>
			Labels.ContainsKey(name) || Declarations.ContainsKey(name) || IncludedSymbols.Contains(name);

		public void Add(string code, Ic10DiagnosticSeverity severity, int line, int col, int endCol, string message) =>
			Diagnostics.Add(new Ic10Diagnostic(code, severity, FileName, line, col, endCol, message));
	}
}

/// <summary>Single-pass preprocessor expansion, included-symbol harvesting, and chip budget checks.</summary>
internal static class Ic10LinterBudgetChecks {
	public static void CheckExpandedAndBudget(
		string source,
		string fileName,
		Ic10ChipProfile profile,
		Func<string, string> includeResolver,
		Ic10Linter.LintState state
	) {
		if (!Ic10Preprocessor.Expand(source, fileName, includeResolver, out List<Ic10Preprocessor.RawLine> expanded, out string error)) {
			state.Add("IC004", Ic10DiagnosticSeverity.Error, 1, 1, 2, error);
			return;
		}

		HarvestIncludedSymbols(expanded, fileName, state);

		Ic10Program program = Ic10Preprocessor.LowerToIr(expanded);
		int maxOps = Ic10Cfg.EstimateMaxOpsBetweenYields(program);
		if (maxOps > profile.OpsPerTick) {
			state.Add("IC012", Ic10DiagnosticSeverity.Warning, 1, 1, 2,
				$"Estimated {maxOps} ops/tick exceeds {profile.Name} limit ({profile.OpsPerTick}).");
		}

		CheckCompiledSizeBudget(program, profile, state);
	}

	private static void HarvestIncludedSymbols(
		List<Ic10Preprocessor.RawLine> expanded,
		string rootFileName,
		Ic10Linter.LintState state
	) {
		for (int i = 0; i < expanded.Count; i++) {
			Ic10Preprocessor.RawLine raw = expanded[i];
			if (string.Equals(raw.Origin.File, rootFileName, StringComparison.Ordinal)) continue;
			if (!Ic10Linter.StripCommentAndCheckQuotes(raw.RawText, out string code)) continue;

			List<Ic10TokenSpan> tokens = Ic10Linter.TokeniseWithSpans(code);
			if (tokens.Count == 0) continue;

			RecordIncludedLine(tokens, state);
		}
	}

	private static void RecordIncludedLine(List<Ic10TokenSpan> tokens, Ic10Linter.LintState state) {
		string first = tokens[0].Text;
		if (first.EndsWith(":", StringComparison.Ordinal) && first.Length > 1) {
			state.IncludedSymbols.Add(first.Substring(0, first.Length - 1));
			return;
		}
		if ((first == "define" || first == "alias") && tokens.Count >= 3) {
			state.IncludedSymbols.Add(tokens[1].Text);
			state.UsedIdentifiers.Add(tokens[2].Text);
			return;
		}
		for (int i = 1; i < tokens.Count; i++) {
			state.UsedIdentifiers.Add(tokens[i].Text);
		}
	}

	private static void CheckCompiledSizeBudget(Ic10Program program, Ic10ChipProfile profile, Ic10Linter.LintState state) {
		Ic10CompileResult emitted = Ic10CodeGen.Emit(program, enumResolver: null);
		if (!emitted.Success) return;

		if (emitted.LineCount > profile.MaxLines) {
			state.Add("IC011", Ic10DiagnosticSeverity.Warning, 1, 1, 2,
				$"Output is {emitted.LineCount} lines (limit {profile.MaxLines}).");
		}
		if (emitted.ByteCount > profile.MaxBytes) {
			state.Add("IC011", Ic10DiagnosticSeverity.Warning, 1, 1, 2,
				$"Output is {emitted.ByteCount} bytes (limit {profile.MaxBytes}).");
		}
	}
}

/// <summary>Canonical catalog of recognised IC10 opcodes and directives.</summary>
internal static class KnownOpcodeCatalog {
	public static readonly string[] All = {
		"abs", "acos", "add", "alias", "and", "asin", "atan", "atan2",
		"bap", "bapal", "bapz", "bapzal", "bdns", "bdnsal", "bdnvl", "bdnvs", "bdse", "bdseal",
		"beq", "beqal", "beqz", "beqzal", "bge", "bgeal", "bgez", "bgezal", "bgt", "bgtal", "bgtz", "bgtzal",
		"ble", "bleal", "blez", "blezal", "blt", "bltal", "bltz", "bltzal", "bna", "bnaal", "bnan", "bnaz", "bnazal",
		"bne", "bneal", "bnez", "bnezal",
		"brap", "brapz", "brdns", "brdse", "breq", "breqz", "brge", "brgez", "brgt", "brgtz",
		"brle", "brlez", "brlt", "brltz", "brna", "brnan", "brnaz", "brne", "brnez",
		"ceil", "clamp", "clr", "clrd", "cos", "define", "div", "exp", "ext", "floor",
		"get", "getd", "hcf", "ins", "j", "jal", "jr", "l", "lb", "lbn", "lbns", "lbs", "ld", "lerp", "log", "lr", "ls",
		"max", "min", "mod", "move", "mul", "nor", "not", "or", "peek", "poke", "pop", "pow", "push", "put", "putd",
		"rand", "rmap", "rol", "ror", "round", "s", "sap", "sapz", "sb", "sbn", "sbs", "sd", "sdns", "sdse",
		"select", "seq", "seqz", "sge", "sgez", "sgn", "sgt", "sgtz", "sin", "sla", "sle", "sleep", "slez", "sll",
		"slt", "sltz", "sna", "snan", "snanz", "snaz", "sne", "snez", "sqrt", "sra", "srl", "ss", "sub",
		"tan", "trunc", "xor", "yield"
	};

	private static readonly HashSet<string> Lookup = new(All, StringComparer.Ordinal);

	public static bool Contains(string opcode) => !string.IsNullOrEmpty(opcode) && Lookup.Contains(opcode);
}
