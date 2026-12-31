// Copyright (c) 2026 Aelita Styles
// IC10 token classification concepts adapted from StationeersIC10Editor by aproposmath (MIT License)
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>
/// Single-pass IC10 syntax highlighter emitting TextMeshPro <c>&lt;color=#...&gt;</c> markup in a
/// restrained terminal palette while preserving exact 1:1 visible character counts and line breaks.
/// </summary>
public static class Ic10SyntaxHighlighter {
	public const int MaxVanillaLineLength = 90;

	private const string ColorOpcode = "#F0F2F5";
	private const string ColorRegisterDevice = "#E2C08D";
	private const string ColorLiteralDirective = "#E5A55D";
	private const string ColorLabel = "#AEB8C8";
	private const string ColorComment = "#7EA888";
	private const string ColorError = "#E06C6C";
	private const string ColorActiveLine = "#F5A64B";

	private static readonly HashSet<string> Directives = new(StringComparer.OrdinalIgnoreCase) {
		"define", "alias"
	};

	/// <summary>
	/// Formats IC10 source into TMP rich text for live editing or read-only preview using vanilla line limits.
	/// </summary>
	public static string Highlight(string source) => Highlight(source, allowLongStrings: false);

	/// <summary>
	/// Formats IC10 source into TMP rich text for live editing or read-only preview, optionally
	/// relaxing the 90-character overflow highlight on lines carrying VT10 <c>STR("...")</c> literals.
	/// </summary>
	public static string Highlight(string source, bool allowLongStrings) {
		if (string.IsNullOrEmpty(source)) {
			return string.Empty;
		}

		StringBuilder sb = new(source.Length * 2);
		int pos = 0;
		int len = source.Length;

		while (pos < len) {
			int lineEnd = source.IndexOf('\n', pos);
			bool hasNewline = lineEnd >= 0;
			int end = hasNewline ? lineEnd : len;

			HighlightLine(source, pos, end, allowLongStrings, sb);
			if (hasNewline) {
				sb.Append('\n');
				pos = lineEnd + 1;
			} else {
				break;
			}
		}

		return sb.ToString();
	}

	/// <summary>Builds a 1-based line-number gutter string matching the number of lines in <paramref name="source"/>.</summary>
	public static string BuildLineNumbers(string source, int highlightZeroBasedLine = -1, int activeZeroBasedLine = -1) {
		int lines = CountLines(source);
		StringBuilder sb = new(lines * 5);
		for (int i = 0; i < lines; i++) {
			if (i > 0) sb.Append('\n');
			if (i == highlightZeroBasedLine) {
				sb.Append("<b><color=").Append(ColorError).Append('>').Append(i + 1).Append("</color></b>");
			} else if (i == activeZeroBasedLine) {
				sb.Append("<b><color=").Append(ColorActiveLine).Append('>').Append(i + 1).Append("</color></b>");
			} else {
				sb.Append(i + 1);
			}
		}
		return sb.ToString();
	}

	/// <summary>Counts logical lines in <paramref name="source"/> (minimum 1).</summary>
	public static int CountLines(string source) {
		if (string.IsNullOrEmpty(source)) return 1;
		int count = 1;
		for (int i = 0; i < source.Length; i++) {
			if (source[i] == '\n') count++;
		}
		return count;
	}

	/// <summary>Appends TMP colour-tagged tokens for a single line slice [<paramref name="start"/>, <paramref name="end"/>).</summary>
	private static void HighlightLine(string source, int start, int end, bool allowLongStrings, StringBuilder sb) {
		int lineLen = end - start;
		if (lineLen <= 0) return;

		int i = AppendLeadingWhitespace(source, start, end, sb);
		if (i >= end) return;

		if (Ic10Lexer.StartsWithInclude(source, i, end)) {
			AppendColored(sb, source, i, end, ColorLiteralDirective);
			return;
		}

		int lineLimit = Ic10StringLiterals.GetEffectiveLineLengthLimit(source, start, end, allowLongStrings);
		HighlightLineTokens(source, start, i, end, lineLen > lineLimit ? lineLimit : 0, sb);
	}

	private static int AppendLeadingWhitespace(string source, int start, int end, StringBuilder sb) {
		int i = start;
		while (i < end && (source[i] == ' ' || source[i] == '\t')) {
			sb.Append(source[i++]);
		}
		return i;
	}

	private static void HighlightLineTokens(string source, int lineStart, int start, int end, int overflowLimit, StringBuilder sb) {
		bool isFirstToken = true;
		int i = start;
		while (i < end) {
			char ch = source[i];
			if (ch == ' ' || ch == '\t') {
				sb.Append(ch);
				i++;
				continue;
			}
			if (ch == '#') {
				AppendColored(sb, source, i, end, ColorComment);
				return;
			}
			int tokEnd = Ic10Lexer.ReadTokenEnd(source, i, end, stopOnHash: true);
			string color = ClassifyToken(source, lineStart, i, tokEnd, isFirstToken, overflowLimit);
			AppendColored(sb, source, i, tokEnd, color);
			isFirstToken = false;
			i = tokEnd;
		}
	}

	/// <summary>Returns the hex highlight colour for a token based on its role (opcode, label, register, number, or identifier).</summary>
	private static string ClassifyToken(string s, int lineStart, int start, int end, bool isFirstToken, int overflowLimit) {
		if (overflowLimit > 0 && end - lineStart > overflowLimit) {
			return ColorError;
		}

		string tok = s.Substring(start, end - start);
		if (isFirstToken) {
			if (tok.EndsWith(":", StringComparison.Ordinal)) {
				return ColorLabel;
			}
			if (Directives.Contains(tok)) {
				return ColorLiteralDirective;
			}
			return ColorOpcode;
		}

		if (IsRegisterOrDevice(tok)) {
			return ColorRegisterDevice;
		}
		if (IsNumericOrHashLiteral(tok)) {
			return ColorLiteralDirective;
		}
		return ColorLabel;
	}

	/// <summary>Returns <c>true</c> if <paramref name="tok"/> is an IC10 register (<c>r*</c>, <c>ra</c>, <c>sp</c>) or device pin (<c>db</c>, <c>d0..d5</c>, <c>dr*</c>).</summary>
	internal static bool IsRegisterOrDevice(string tok) {
		if (string.IsNullOrEmpty(tok)) return false;
		if (Ic10Isa.TryParseRegister(tok, out _) || Ic10Isa.IsIndirectOperand(tok)) return true;
		int colon = tok.IndexOf(':');
		string head = colon > 0 ? tok.Substring(0, colon) : tok;
		return head.Length > 0 && head[0] == 'd'
			&& (Ic10Isa.IsDirectDevice(head) || Ic10Isa.IsIndirectOperand(head));
	}

	/// <summary>Returns <c>true</c> if <paramref name="tok"/> is a numeric literal, hex/binary constant, or <c>HASH(...)</c>/<c>STR(...)</c> macro.</summary>
	internal static bool IsNumericOrHashLiteral(string tok) {
		if (string.IsNullOrEmpty(tok)) return false;
		char c = tok[0];
		if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '$' || c == '%') {
			return true;
		}
		return Ic10Lexer.IsMacroLiteral(tok);
	}

	/// <summary>Wraps a source slice in a TextMeshPro <c>&lt;color&gt;</c> tag and appends it to <paramref name="sb"/>.</summary>
	private static void AppendColored(StringBuilder sb, string source, int start, int end, string hexColor) {
		sb.Append("<color=").Append(hexColor).Append('>');
		for (int i = start; i < end; i++) {
			char c = source[i];
			if (c == '<') {
				// Zero-width nop keeps 1:1 visible character index while preventing TMP tag injection.
				sb.Append("<noparse><</noparse>");
			} else {
				sb.Append(c);
			}
		}
		sb.Append("</color>");
	}
}
