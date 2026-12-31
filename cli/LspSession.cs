// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stationeers.Compiler.Cli;

/// <summary>
/// Stateful in-process IC10 Language Server session handling LSP JSON-RPC requests and notifications.
/// </summary>
internal sealed class LspSession {
	private readonly Dictionary<string, string> _documents = new(StringComparer.Ordinal);
	private readonly Action<string> _send;
	private readonly Ic10ChipProfile _profile;
	private readonly IReadOnlyList<string> _includeDirs;
	private readonly bool _allowLongStrings;

	public bool ShutdownRequested { get; private set; }
	public bool ExitRequested { get; private set; }

	public LspSession(
		Action<string> sendMessage,
		Ic10ChipProfile profile = null,
		IReadOnlyList<string> includeDirs = null,
		bool allowLongStrings = false
	) {
		_send = sendMessage ?? throw new ArgumentNullException(nameof(sendMessage));
		_profile = profile ?? Ic10ChipProfile.Vanilla;
		_includeDirs = includeDirs;
		_allowLongStrings = allowLongStrings;
	}

	/// <summary>Processes a single JSON-RPC 2.0 request or notification payload.</summary>
	public void HandleRawJson(string json) {
		if (string.IsNullOrWhiteSpace(json)) return;

		JsonNode root;
		try {
			root = JsonNode.Parse(json);
		} catch (JsonException ex) {
			SendError(null, -32700, $"Parse error: {ex.Message}");
			return;
		}
		if (root is not JsonObject obj) return;

		string method = ExtractStringProperty(obj, "method");
		JsonNode id = obj["id"];
		JsonObject @params = obj["params"] as JsonObject;

		if (id != null) {
			HandleRequest(id, method, @params);
		} else {
			HandleNotification(method, @params);
		}
	}

	private void HandleRequest(JsonNode id, string method, JsonObject @params) {
		switch (method) {
			case "initialize": SendResponse(id, BuildInitializeResult()); return;
			case "shutdown": ShutdownRequested = true; SendResponse(id, null); return;
			case "textDocument/hover": SendResponse(id, HandleHover(@params)); return;
			case "textDocument/definition": SendResponse(id, HandleDefinition(@params)); return;
			case "textDocument/documentSymbol": SendResponse(id, HandleDocumentSymbols(@params)); return;
			case "textDocument/completion": SendResponse(id, HandleCompletion(@params)); return;
			default: SendError(id, -32601, $"Method not found: {method}"); return;
		}
	}

	private void HandleNotification(string method, JsonObject @params) {
		switch (method) {
			case "exit": ExitRequested = true; break;
			case "textDocument/didOpen": OnDidOpen(@params); break;
			case "textDocument/didChange": OnDidChange(@params); break;
			case "textDocument/didClose": OnDidClose(@params); break;
		}
	}

	private static JsonObject BuildInitializeResult() => new() {
		["capabilities"] = new JsonObject {
			["textDocumentSync"] = 1,
			["hoverProvider"] = true,
			["definitionProvider"] = true,
			["documentSymbolProvider"] = true,
			["completionProvider"] = new JsonObject {
				["triggerCharacters"] = new JsonArray(" ", "#")
			}
		},
		["serverInfo"] = new JsonObject {
			["name"] = "ic10c-lsp",
			["version"] = "0.1.0"
		}
	};

	private void OnDidOpen(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		string text = ExtractStringProperty(@params?["textDocument"] as JsonObject, "text");
		if (string.IsNullOrEmpty(uri)) return;
		_documents[uri] = text;
		PublishDiagnostics(uri, text);
	}

	private void OnDidChange(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		JsonArray changes = @params?["contentChanges"] as JsonArray;
		if (string.IsNullOrEmpty(uri) || changes == null || changes.Count == 0) return;

		string text = ExtractStringProperty(changes[changes.Count - 1] as JsonObject, "text");
		_documents[uri] = text;
		PublishDiagnostics(uri, text);
	}

	private void OnDidClose(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		if (string.IsNullOrEmpty(uri)) return;
		_documents.Remove(uri);
		SendNotification("textDocument/publishDiagnostics", new JsonObject {
			["uri"] = uri,
			["diagnostics"] = new JsonArray()
		});
	}

	private void PublishDiagnostics(string uri, string text) {
		string path = UriToPath(uri);
		Func<string, string> resolver = CliIo.CreateIncludeResolver(path, _includeDirs);
		List<Ic10Diagnostic> diags = Ic10Linter.Lint(text, path, _profile, resolver, allowLongStrings: _allowLongStrings);

		JsonArray items = new();
		for (int i = 0; i < diags.Count; i++) {
			Ic10Diagnostic d = diags[i];
			items.Add(new JsonObject {
				["range"] = MakeRange(d.Line - 1, d.Column - 1, d.Line - 1, d.EndColumn - 1),
				["severity"] = (int)d.Severity,
				["code"] = d.Code,
				["source"] = "ic10c",
				["message"] = d.Message
			});
		}

		SendNotification("textDocument/publishDiagnostics", new JsonObject {
			["uri"] = uri,
			["diagnostics"] = items
		});
	}

	private JsonNode HandleHover(JsonObject @params) {
		if (!TryGetWordAtPosition(@params, out string text, out string word)) return null;
		string markdown = LspSymbolLookup.BuildHoverMarkdown(text, word);
		if (string.IsNullOrEmpty(markdown)) return null;

		return new JsonObject {
			["contents"] = new JsonObject {
				["kind"] = "markdown",
				["value"] = markdown
			}
		};
	}

	private JsonNode HandleDefinition(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		if (!TryGetWordAtPosition(@params, out string text, out string word)) return null;

		Ic10SymbolInfo sym = LspSymbolLookup.FindSymbol(text, word);
		if (sym == null) return null;

		return new JsonObject {
			["uri"] = uri,
			["range"] = MakeRange(sym.Line - 1, sym.Column - 1, sym.Line - 1, sym.Column - 1 + sym.Name.Length)
		};
	}

	private JsonNode HandleDocumentSymbols(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		if (string.IsNullOrEmpty(uri) || !_documents.TryGetValue(uri, out string text)) return new JsonArray();

		List<Ic10SymbolInfo> symbols = Ic10Linter.ExtractSymbols(text);
		JsonArray result = new();
		for (int i = 0; i < symbols.Count; i++) {
			Ic10SymbolInfo s = symbols[i];
			int lspKind = s.Kind switch {
				Ic10SymbolKind.Label => 12,
				Ic10SymbolKind.Define => 14,
				_ => 13
			};
			JsonObject range = MakeRange(s.Line - 1, s.Column - 1, s.Line - 1, s.Column - 1 + s.Name.Length);
			result.Add(new JsonObject {
				["name"] = s.Name,
				["detail"] = s.Value,
				["kind"] = lspKind,
				["range"] = range,
				["selectionRange"] = range.DeepClone()
			});
		}
		return result;
	}

	private JsonNode HandleCompletion(JsonObject @params) {
		string uri = ExtractDocumentUri(@params);
		string text = (!string.IsNullOrEmpty(uri) && _documents.TryGetValue(uri, out string doc)) ? doc : string.Empty;
		TryExtractPosition(@params, out int line, out int character);
		return LspSymbolLookup.BuildCompletionList(text, line, character);
	}

	private bool TryGetWordAtPosition(JsonObject @params, out string text, out string word) {
		text = string.Empty;
		word = string.Empty;
		string uri = ExtractDocumentUri(@params);
		if (string.IsNullOrEmpty(uri) || !_documents.TryGetValue(uri, out text)) return false;

		if (!TryExtractPosition(@params, out int line, out int character)) return false;
		word = LspSymbolLookup.ExtractWordAt(text, line, character);
		return !string.IsNullOrEmpty(word);
	}

	private static string ExtractDocumentUri(JsonObject @params) =>
		ExtractStringProperty(@params?["textDocument"] as JsonObject, "uri");

	private static string ExtractStringProperty(JsonObject obj, string name) =>
		obj != null && obj[name] != null ? obj[name].GetValue<string>() : string.Empty;

	private static bool TryExtractPosition(JsonObject @params, out int line, out int character) {
		line = -1;
		character = -1;
		if (@params?["position"] is not JsonObject pos) return false;
		if (pos["line"] == null || pos["character"] == null) return false;
		line = pos["line"].GetValue<int>();
		character = pos["character"].GetValue<int>();
		return true;
	}

	private void SendResponse(JsonNode id, JsonNode result) {
		JsonObject resp = new() {
			["jsonrpc"] = "2.0",
			["id"] = id.DeepClone(),
			["result"] = result
		};
		_send(resp.ToJsonString());
	}

	private void SendError(JsonNode id, int code, string message) {
		JsonObject resp = new() {
			["jsonrpc"] = "2.0",
			["id"] = id?.DeepClone(),
			["error"] = new JsonObject {
				["code"] = code,
				["message"] = message
			}
		};
		_send(resp.ToJsonString());
	}

	private void SendNotification(string method, JsonObject @params) {
		JsonObject notif = new() {
			["jsonrpc"] = "2.0",
			["method"] = method,
			["params"] = @params
		};
		_send(notif.ToJsonString());
	}

	private static JsonObject MakeRange(int startLine, int startChar, int endLine, int endChar) => new() {
		["start"] = new JsonObject { ["line"] = Math.Max(0, startLine), ["character"] = Math.Max(0, startChar) },
		["end"] = new JsonObject { ["line"] = Math.Max(0, endLine), ["character"] = Math.Max(0, endChar) }
	};

	private static string UriToPath(string uri) {
		if (Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed) && parsed.IsFile) {
			return parsed.LocalPath;
		}
		return uri;
	}
}

/// <summary>Word extraction, hover, definition, and position-aware completion helpers for <see cref="LspSession"/>.</summary>
internal static class LspSymbolLookup {
	private static readonly Dictionary<string, string> OpcodeSignatures = new(StringComparer.Ordinal) {
		["alias"] = "alias <name> <r?|d?>",
		["define"] = "define <name> <num>",
		["move"] = "move <r?> <a(r?|num)>",
		["l"] = "l <r?> <d?> <param>",
		["s"] = "s <d?> <param> <r?|num>",
		["ls"] = "ls <r?> <d?> <slot> <param>",
		["ss"] = "ss <d?> <slot> <param> <r?|num>",
		["lr"] = "lr <r?> <d?> <mode> <reagentHash>",
		["lb"] = "lb <r?> <deviceHash> <param> <batchMode>",
		["sb"] = "sb <deviceHash> <param> <r?|num>",
		["lbn"] = "lbn <r?> <deviceHash> <nameHash> <param> <batchMode>",
		["sbn"] = "sbn <deviceHash> <nameHash> <param> <r?|num>",
		["lbs"] = "lbs <r?> <deviceHash> <slot> <param> <batchMode>",
		["lbns"] = "lbns <r?> <deviceHash> <nameHash> <slot> <param> <batchMode>",
		["ld"] = "ld <r?> <refId> <param>",
		["sd"] = "sd <refId> <param> <r?|num>",
		["get"] = "get <r?> <d?> <addr>",
		["put"] = "put <d?> <addr> <r?|num>",
		["getd"] = "getd <r?> <refId> <addr>",
		["putd"] = "putd <refId> <addr> <r?|num>",
		["poke"] = "poke <addr> <r?|num>",
		["push"] = "push <r?|num>",
		["pop"] = "pop <r?>",
		["peek"] = "peek <r?>",
		["clr"] = "clr <d?>",
		["clrd"] = "clrd <refId>",
		["select"] = "select <r?> <cond> <whenTrue> <whenFalse>",
		["clamp"] = "clamp <r?> <val> <min> <max>",
		["lerp"] = "lerp <r?> <a> <b> <t>",
		["ext"] = "ext <r?> <val> <offset> <len>",
		["ins"] = "ins <r?> <val> <offset> <len>",
		["j"] = "j <target>",
		["jr"] = "jr <offset>",
		["jal"] = "jal <target>",
		["yield"] = "yield",
		["sleep"] = "sleep <seconds>",
		["hcf"] = "hcf"
	};

	public static string ExtractWordAt(string text, int zeroBasedLine, int zeroBasedChar) {
		if (!TryGetLine(text, zeroBasedLine, out string line) || zeroBasedChar < 0) return string.Empty;

		int codeEnd = FindCommentStart(line);
		if (zeroBasedChar >= codeEnd) return string.Empty;

		string slice = line.Substring(0, codeEnd);
		if (slice.Length == 0) return string.Empty;

		int idx = Math.Min(zeroBasedChar, slice.Length - 1);
		if (!IsWordChar(slice[idx]) && idx > 0 && IsWordChar(slice[idx - 1])) {
			idx--;
		}
		if (!IsWordChar(slice[idx])) return string.Empty;

		return SliceWordAround(slice, idx);
	}

	private static int FindCommentStart(string line) {
		bool inQuotes = false;
		for (int i = 0; i < line.Length; i++) {
			if (line[i] == '"') inQuotes = !inQuotes;
			else if (line[i] == '#' && !inQuotes) return i;
		}
		return line.Length;
	}

	private static bool TryGetLine(string text, int zeroBasedLine, out string line) {
		line = string.Empty;
		if (string.IsNullOrEmpty(text) || zeroBasedLine < 0) return false;
		string[] lines = text.Replace("\r\n", "\n").Split('\n');
		if (zeroBasedLine >= lines.Length || lines[zeroBasedLine].Length == 0) return false;
		line = lines[zeroBasedLine];
		return true;
	}

	private static string SliceWordAround(string line, int idx) {
		int start = idx;
		while (start > 0 && IsWordChar(line[start - 1])) start--;
		int end = idx + 1;
		while (end < line.Length && IsWordChar(line[end])) end++;
		return line.Substring(start, end - start);
	}

	public static Ic10SymbolInfo FindSymbol(string text, string word) {
		List<Ic10SymbolInfo> symbols = Ic10Linter.ExtractSymbols(text);
		for (int i = 0; i < symbols.Count; i++) {
			if (string.Equals(symbols[i].Name, word, StringComparison.Ordinal)) {
				return symbols[i];
			}
		}
		return null;
	}

	public static string BuildHoverMarkdown(string text, string word) {
		Ic10SymbolInfo sym = FindSymbol(text, word);
		if (sym != null) {
			return sym.Kind switch {
				Ic10SymbolKind.Label => $"`label {sym.Name}:` (line {sym.Line})",
				Ic10SymbolKind.Define => $"`define {sym.Name} {sym.Value}` (line {sym.Line})",
				_ => $"`alias {sym.Name} {sym.Value}` (line {sym.Line})"
			};
		}
		if (Ic10Isa.BuiltinConstants.TryGetValue(word, out double c)) {
			return $"`{word}` = `{c.ToString("G12", CultureInfo.InvariantCulture)}`";
		}
		if (Ic10Isa.TryParseRegister(word, out int reg)) {
			return $"`{word}` ({DescribeRegister(reg)})";
		}
		if (Ic10Isa.IsDirectDevice(word)) {
			return word == "db" ? "`db` (housing device)" : $"`{word}` (device pin)";
		}
		if (Ic10Linter.IsKnownOpcode(word)) {
			return $"`{FormatOpcodeSignature(word)}`";
		}
		return string.Empty;
	}

	public static JsonArray BuildCompletionList(string text, int line, int character) {
		JsonArray items = new();
		string prefix = GetLinePrefix(text, line, character).TrimStart();

		if (prefix.StartsWith("#", StringComparison.Ordinal)) {
			items.Add(new JsonObject { ["label"] = "#include", ["detail"] = "Include another IC10 file", ["kind"] = 14 });
			items.Add(new JsonObject { ["label"] = "#keep", ["detail"] = "Preserve instruction during optimisation", ["kind"] = 14 });
			return items;
		}

		bool atFirstToken = prefix.IndexOf(' ') < 0 && prefix.IndexOf('\t') < 0;
		if (atFirstToken) {
			AddOpcodeCompletions(items);
		} else {
			AddRegisterAndDeviceCompletions(items);
			AddConstantCompletions(items);
			AddSymbolCompletions(items, Ic10Linter.ExtractSymbols(text));
		}
		return items;
	}

	private static string GetLinePrefix(string text, int line, int character) {
		if (!TryGetLine(text, line, out string raw) || character <= 0) return string.Empty;
		int len = Math.Min(character, raw.Length);
		return raw.Substring(0, len);
	}

	private static void AddOpcodeCompletions(JsonArray items) {
		IReadOnlyList<string> opcodes = Ic10Linter.GetAllKnownOpcodes();
		for (int i = 0; i < opcodes.Count; i++) {
			items.Add(new JsonObject {
				["label"] = opcodes[i],
				["detail"] = FormatOpcodeSignature(opcodes[i]),
				["kind"] = 14
			});
		}
	}

	private static void AddRegisterAndDeviceCompletions(JsonArray items) {
		for (int i = 0; i < 16; i++) {
			items.Add(new JsonObject { ["label"] = $"r{i}", ["kind"] = 6 });
		}
		items.Add(new JsonObject { ["label"] = "sp", ["kind"] = 6 });
		items.Add(new JsonObject { ["label"] = "ra", ["kind"] = 6 });
		for (int i = 0; i < 6; i++) {
			items.Add(new JsonObject { ["label"] = $"d{i}", ["kind"] = 6 });
		}
		items.Add(new JsonObject { ["label"] = "db", ["kind"] = 6 });
	}

	private static void AddConstantCompletions(JsonArray items) {
		foreach (string name in Ic10Isa.BuiltinConstants.Keys) {
			items.Add(new JsonObject { ["label"] = name, ["kind"] = 21 });
		}
	}

	private static void AddSymbolCompletions(JsonArray items, List<Ic10SymbolInfo> symbols) {
		for (int i = 0; i < symbols.Count; i++) {
			Ic10SymbolInfo s = symbols[i];
			items.Add(new JsonObject {
				["label"] = s.Name,
				["detail"] = s.Value,
				["kind"] = s.Kind == Ic10SymbolKind.Label ? 3 : 21
			});
		}
	}

	private static string FormatOpcodeSignature(string op) {
		if (OpcodeSignatures.TryGetValue(op, out string sig)) return sig;
		if (Ic10Isa.IsConditionalBranch(op)) {
			return op.EndsWith("z", StringComparison.Ordinal) || op.EndsWith("zal", StringComparison.Ordinal)
				? $"{op} <a> <target>"
				: $"{op} <a> <b> <target>";
		}
		if (Ic10Isa.IsPure(op)) return $"{op} <r?> <a(r?|num)> [b(r?|num)]";
		return $"{op} ...";
	}

	private static string DescribeRegister(int reg) => reg switch {
		Ic10Isa.RegSp => "stack pointer",
		Ic10Isa.RegRa => "return address",
		_ => $"register {reg}"
	};

	private static bool IsWordChar(char c) =>
		char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-';
}
