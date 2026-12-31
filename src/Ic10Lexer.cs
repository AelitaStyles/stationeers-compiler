// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stationeers.Compiler;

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
/// Shared IC10 source line splitting, comment/quote scanning, tokenisation,
/// <c>#include</c> directive detection, and numeric/macro literal parsing consumed by
/// the preprocessor, linter, syntax highlighter, and reference VM.
/// </summary>
internal static class Ic10Lexer {
	/// <summary>Splits <paramref name="source"/> into logical lines normalising CRLF and CR endings.</summary>
	public static string[] SplitLines(string source) =>
		(source ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

	/// <summary>Returns <c>true</c> if the slice [<paramref name="start"/>, <paramref name="end"/>) starts with a <c>#include</c> directive followed by whitespace or EOL.</summary>
	public static bool StartsWithInclude(string s, int start, int end) {
		const string prefix = "#include";
		if (string.IsNullOrEmpty(s) || end - start < prefix.Length) return false;
		for (int k = 0; k < prefix.Length; k++) {
			if (char.ToLowerInvariant(s[start + k]) != prefix[k]) return false;
		}
		return end - start == prefix.Length || s[start + prefix.Length] == ' ' || s[start + prefix.Length] == '\t';
	}

	/// <summary>Returns <c>true</c> if <paramref name="rawLine"/> is a <c>#include</c> directive line.</summary>
	public static bool IsIncludeDirective(string rawLine) {
		if (string.IsNullOrEmpty(rawLine)) return false;
		int start = SkipWhitespace(rawLine, 0, rawLine.Length);
		return StartsWithInclude(rawLine, start, rawLine.Length);
	}

	/// <summary>Returns the index of the first <c>#</c> comment delimiter outside quoted strings, or <c>-1</c>.</summary>
	public static int FindUnquotedHash(string s) {
		if (string.IsNullOrEmpty(s)) return -1;
		bool inQuotes = false;
		for (int i = 0; i < s.Length; i++) {
			if (s[i] == '"') {
				inQuotes = !inQuotes;
			} else if (!inQuotes && s[i] == '#') {
				return i;
			}
		}
		return -1;
	}

	/// <summary>
	/// Strips any unquoted trailing comment from <paramref name="line"/> into <paramref name="code"/>.
	/// Returns <c>false</c> if <paramref name="line"/> contains an unclosed double quote before any comment.
	/// </summary>
	public static bool StripCommentAndCheckQuotes(string line, out string code) {
		if (string.IsNullOrEmpty(line)) {
			code = string.Empty;
			return true;
		}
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

	/// <summary>Splits a comment-free IC10 line into tokens while preserving quoted macro arguments.</summary>
	public static List<string> TokeniseCode(string code) {
		List<string> tokens = new();
		if (string.IsNullOrEmpty(code)) return tokens;
		int i = 0;
		int len = code.Length;
		while (i < len) {
			i = SkipWhitespace(code, i, len);
			if (i >= len) break;
			int start = i;
			i = ReadTokenEnd(code, i, len, stopOnHash: false);
			tokens.Add(code.Substring(start, i - start));
		}
		return tokens;
	}

	/// <summary>Splits a comment-free IC10 line into tokens paired with their 1-based start columns.</summary>
	public static List<Ic10TokenSpan> TokeniseWithSpans(string line) {
		List<Ic10TokenSpan> tokens = new();
		if (string.IsNullOrEmpty(line)) return tokens;
		int i = 0;
		int len = line.Length;
		while (i < len) {
			i = SkipWhitespace(line, i, len);
			if (i >= len) break;
			int start = i;
			i = ReadTokenEnd(line, i, len, stopOnHash: false);
			tokens.Add(new Ic10TokenSpan(line.Substring(start, i - start), start + 1));
		}
		return tokens;
	}

	/// <summary>Advances past spaces and tabs starting at <paramref name="i"/> within <paramref name="end"/>.</summary>
	public static int SkipWhitespace(string s, int i, int end) {
		while (i < end && (s[i] == ' ' || s[i] == '\t')) i++;
		return i;
	}

	/// <summary>Scans to the end of the current token while preserving double-quoted macro strings.</summary>
	public static int ReadTokenEnd(string s, int start, int end, bool stopOnHash) {
		bool inQuotes = false;
		int i = start;
		while (i < end) {
			char c = s[i];
			if (c == '"') {
				inQuotes = !inQuotes;
			} else if (!inQuotes && (c == ' ' || c == '\t' || (stopOnHash && c == '#'))) {
				break;
			}
			i++;
		}
		return i;
	}

	/// <summary>Returns <c>true</c> if <paramref name="tok"/> is a <c>HASH("...")</c> or <c>STR("...")</c> macro token.</summary>
	public static bool IsMacroLiteral(string tok) =>
		!string.IsNullOrEmpty(tok)
		&& (tok.StartsWith("HASH(\"", StringComparison.Ordinal) || tok.StartsWith("STR(\"", StringComparison.Ordinal));

	/// <summary>
	/// Parses Stationeers IC10 decimal (<see cref="NumberStyles.Number"/>, rejecting scientific notation
	/// matching <c>ProgrammableChip</c>), hex (<c>$</c>/<c>-$</c>), binary (<c>%</c>), and <c>HASH</c>/<c>STR</c> macros.
	/// </summary>
	public static bool TryParseLiteral(string tok, out double value) {
		value = 0.0;
		if (string.IsNullOrEmpty(tok)) return false;
		if (TryParsePrefixedIntLiteral(tok, out value)) return true;
		if (TryParseMacroLiteral(tok, out value)) return true;
		return double.TryParse(tok, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
	}

	private static bool TryParsePrefixedIntLiteral(string tok, out double value) {
		value = 0.0;
		if (tok.Length > 1 && tok[0] == '%') {
			return TryParseBinaryLiteral(tok.Substring(1), out value);
		}
		if (tok.Length > 1 && tok[0] == '$') {
			return TryParseHexLiteral(tok.Substring(1), negative: false, out value);
		}
		if (tok.Length > 2 && tok[0] == '-' && tok[1] == '$') {
			return TryParseHexLiteral(tok.Substring(2), negative: true, out value);
		}
		return false;
	}

	private static bool TryParseBinaryLiteral(string rawBits, out double value) {
		value = 0.0;
		string bits = rawBits.Replace("_", string.Empty);
		if (bits.Length == 0 || bits.Length > 63) return false;
		try {
			value = Convert.ToInt64(bits, 2);
			return true;
		} catch {
			return false;
		}
	}

	private static bool TryParseHexLiteral(string rawHex, bool negative, out double value) {
		value = 0.0;
		string hex = rawHex.Replace("_", string.Empty);
		if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hexVal)) {
			return false;
		}
		value = negative ? -hexVal : hexVal;
		return true;
	}

	private static bool TryParseMacroLiteral(string tok, out double value) {
		value = 0.0;
		if (tok.StartsWith("HASH(\"", StringComparison.Ordinal) && tok.EndsWith("\")", StringComparison.Ordinal) && tok.Length >= 8) {
			value = Ic10CodeGen.ComputeCrc32Signed(tok.Substring(6, tok.Length - 8));
			return true;
		}
		if (tok.StartsWith("STR(\"", StringComparison.Ordinal) && tok.EndsWith("\")", StringComparison.Ordinal) && tok.Length >= 7) {
			string inner = tok.Substring(5, tok.Length - 7);
			if (inner.Length <= 6 && Ic10CodeGen.TryPackAsciiString(inner, out long packed)) {
				value = packed;
				return true;
			}
		}
		return false;
	}
}
