// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>
/// Validation, line-limit helpers, and deterministic FNV-1a handle encoding for vanilla
/// (1..6 byte) and opt-in VT10 (1..256 ASCII character) <c>STR("...")</c> IC10 literals.
/// </summary>
public static class Ic10StringLiterals {
	/// <summary>Maximum raw character count accepted by vanilla Stationeers <c>PackAscii6</c>.</summary>
	public const int MaxVanillaStringLength = 6;

	/// <summary>Maximum raw character count accepted by VT10's extended <c>STR("...")</c> interner.</summary>
	public const int MaxVt10StringLength = 256;

	/// <summary>Maximum source line length allowed without <c>IC002</c> warnings when a line uses a VT10 <c>STR("...")</c> literal.</summary>
	public const int MaxVt10LineLength = 340;

	/// <summary>Upper 32-bit mask identifying a VT10 interned handle encoded inside an IEEE-754 <see cref="double"/>.</summary>
	public const ulong Vt10HandleTagMask = 0xFFFF_FFFF_0000_0000UL;

	/// <summary>Disjoint VT10 handle tag placed above 48-bit vanilla <c>PackAscii6</c> values and below <c>10^15</c>.</summary>
	public const ulong Vt10HandleTagValue = 0x0001_5000_0000_0000UL;

	private const ulong MaxSafeDoubleInteger = 0x001F_FFFF_FFFF_FFFFUL;
	private const uint FnvOffsetBasis = 2166136261u;
	private const uint FnvPrime = 16777619u;

	/// <summary>Returns the effective line-length budget for <paramref name="line"/>.</summary>
	public static int GetEffectiveLineLengthLimit(string line, bool allowLongStrings) {
		if (!allowLongStrings || string.IsNullOrEmpty(line)) {
			return Ic10SyntaxHighlighter.MaxVanillaLineLength;
		}
		return line.IndexOf("STR(\"", StringComparison.Ordinal) >= 0
			? MaxVt10LineLength
			: Ic10SyntaxHighlighter.MaxVanillaLineLength;
	}

	/// <summary>Returns the effective line-length budget for the slice [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="source"/>.</summary>
	internal static int GetEffectiveLineLengthLimit(string source, int start, int end, bool allowLongStrings) {
		if (!allowLongStrings || string.IsNullOrEmpty(source) || end <= start) {
			return Ic10SyntaxHighlighter.MaxVanillaLineLength;
		}
		return source.IndexOf("STR(\"", start, end - start, StringComparison.Ordinal) >= 0
			? MaxVt10LineLength
			: Ic10SyntaxHighlighter.MaxVanillaLineLength;
	}

	/// <summary>Extracts the raw text inside a well-formed <c>STR("...")</c> token.</summary>
	public static bool TryExtractStrInner(string token, out string inner) {
		inner = null;
		if (string.IsNullOrEmpty(token)
			|| token.Length < 7
			|| !token.StartsWith("STR(\"", StringComparison.Ordinal)
			|| !token.EndsWith("\")", StringComparison.Ordinal)) {
			return false;
		}
		inner = token.Substring(5, token.Length - 7);
		return true;
	}

	/// <summary>
	/// Validates a <c>STR("...")</c> or <c>HASH("...")</c> macro token against Stationeers' parser rules
	/// (forbidding <c>#</c> inside quotes) and vanilla or opt-in VT10 string length/ASCII limits.
	/// Returns <c>true</c> if valid or not a macro literal; <c>false</c> with a diagnostic message otherwise.
	/// </summary>
	public static bool TryValidateMacroToken(string token, bool allowLongStrings, out string errorMessage) {
		errorMessage = null;
		if (string.IsNullOrEmpty(token)) {
			return true;
		}
		if (token.StartsWith("STR(\"", StringComparison.Ordinal)) {
			return ValidateStrToken(token, allowLongStrings, out errorMessage);
		}
		if (token.StartsWith("HASH(\"", StringComparison.Ordinal)) {
			return ValidateHashToken(token, out errorMessage);
		}
		return true;
	}

	/// <summary>Unescapes <c>\n</c>, <c>\t</c>, and <c>\\</c> sequences matching VT10's runtime string table.</summary>
	public static string UnescapeVt10(string rawText) {
		if (string.IsNullOrEmpty(rawText) || rawText.IndexOf('\\') < 0) {
			return rawText ?? string.Empty;
		}
		StringBuilder sb = new(rawText.Length);
		int i = 0;
		while (i < rawText.Length) {
			if (rawText[i] == '\\' && i + 1 < rawText.Length && TryUnescapePair(rawText[i + 1], out char unescaped)) {
				sb.Append(unescaped);
				i += 2;
				continue;
			}
			sb.Append(rawText[i]);
			i++;
		}
		return sb.ToString();
	}

	/// <summary>
	/// Deterministically interns a VT10 <c>STR("...")</c> inner text into the caller-supplied tables
	/// using the same 32-bit FNV-1a linear-probing scheme and IEEE-754 tag as <c>Vt10StringTable</c>.
	/// </summary>
	internal static double InternVt10String(
		string rawInner,
		Dictionary<uint, string> textByHandle,
		Dictionary<string, uint> handleByText
	) {
		string unescaped = UnescapeVt10(rawInner);
		if (handleByText.TryGetValue(unescaped, out uint existing)) {
			return EncodeVt10Handle(existing);
		}

		uint hash = ComputeFnv1a(unescaped);
		if (hash == 0u) hash = 1u;

		while (textByHandle.TryGetValue(hash, out string occupant) && !string.Equals(occupant, unescaped, StringComparison.Ordinal)) {
			hash++;
			if (hash == 0u) hash = 1u;
		}

		textByHandle[hash] = unescaped;
		handleByText[unescaped] = hash;
		return EncodeVt10Handle(hash);
	}

	/// <summary>Attempts to decode a VT10 interned handle from <paramref name="value"/> using <paramref name="textByHandle"/>.</summary>
	internal static bool TryResolveVt10Handle(double value, Dictionary<uint, string> textByHandle, out string text) {
		text = null;
		if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0 || value > MaxSafeDoubleInteger) {
			return false;
		}
		ulong bits = (ulong)Math.Truncate(value);
		if (!Ic10Isa.AreNumbersEqual(bits, value) || (bits & Vt10HandleTagMask) != Vt10HandleTagValue) {
			return false;
		}
		uint handle = (uint)(bits & 0xFFFF_FFFFUL);
		return textByHandle != null && textByHandle.TryGetValue(handle, out text);
	}

	private static bool ValidateStrToken(string token, bool allowLongStrings, out string errorMessage) {
		if (!TryExtractStrInner(token, out string inner)) {
			errorMessage = "Malformed STR(\"...\") literal.";
			return false;
		}
		if (inner.Length == 0) {
			errorMessage = "Empty STR(\"\") literal.";
			return false;
		}
		if (inner.IndexOf('#') >= 0) {
			errorMessage = "STR(\"...\") cannot contain '#' (starts an IC10 comment even inside quotes).";
			return false;
		}
		if (!IsPureAscii(inner)) {
			errorMessage = "STR(\"...\") contains non-ASCII character.";
			return false;
		}
		int maxLen = allowLongStrings ? MaxVt10StringLength : MaxVanillaStringLength;
		if (inner.Length > maxLen) {
			string mode = allowLongStrings ? "VT10" : "vanilla";
			errorMessage = $"STR(\"...\") exceeds {mode} {maxLen}-character limit ({inner.Length} chars).";
			return false;
		}
		errorMessage = null;
		return true;
	}

	private static bool ValidateHashToken(string token, out string errorMessage) {
		if (token.Length < 8 || !token.EndsWith("\")", StringComparison.Ordinal)) {
			errorMessage = "Malformed HASH(\"...\") literal.";
			return false;
		}
		errorMessage = null;
		return true;
	}

	private static bool IsPureAscii(string text) {
		for (int i = 0; i < text.Length; i++) {
			if (text[i] > '\u007f') {
				return false;
			}
		}
		return true;
	}

	private static bool TryUnescapePair(char next, out char unescaped) {
		switch (next) {
			case 'n': unescaped = '\n'; return true;
			case 't': unescaped = '\t'; return true;
			case '\\': unescaped = '\\'; return true;
			default: unescaped = '\0'; return false;
		}
	}

	private static double EncodeVt10Handle(uint handle) => (double)(Vt10HandleTagValue | handle);

	private static uint ComputeFnv1a(string text) {
		uint hash = FnvOffsetBasis;
		for (int i = 0; i < text.Length; i++) {
			hash ^= (byte)text[i];
			hash *= FnvPrime;
		}
		return hash;
	}
}
