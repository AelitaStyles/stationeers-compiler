// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Stationeers.Compiler;
using Stationeers.Compiler.Cli;
using Stationeers.Compiler.Vm;
using Xunit;

namespace Stationeers.Compiler.Tests;

public sealed class Ic10Vt10StringsTests {
	[Fact]
	public void LinterAndHighlighter_GateLongStrLiteralsBehindOptInAndRejectHashInQuotes() {
		string longStr = "AIRLOCK STATUS READY FOR DECOMPRESSION CYCLE";
		string src = $"put d0 1 STR(\"{longStr}\")\nyield\n";

		// Vanilla default rejects STR("...") > 6 chars with IC013
		List<Ic10Diagnostic> vanillaDiags = Ic10Linter.Lint(src, "vt10.ic10", Ic10ChipProfile.Vanilla);
		Assert.Contains(vanillaDiags, d => d.Code == "IC013" && d.Message.Contains("vanilla 6-character"));

		// Opt-in VT10 accepts 7..256-char STR("...") cleanly
		List<Ic10Diagnostic> vt10Diags = Ic10Linter.Lint(src, "vt10.ic10", Ic10ChipProfile.Vanilla, allowLongStrings: true);
		Assert.Empty(vt10Diags);

		// Long line (> 90 chars) with VT10 STR("...") avoids IC002 and red overflow highlight when opted in
		string wideLine = $"put d0 1 STR(\"{new string('A', 95)}\")\nyield\n";
		Assert.Contains(Ic10Linter.Lint(wideLine, "wide.ic10", Ic10ChipProfile.Vanilla, allowLongStrings: false), d => d.Code == "IC002");
		Assert.DoesNotContain(Ic10Linter.Lint(wideLine, "wide.ic10", Ic10ChipProfile.Vanilla, allowLongStrings: true), d => d.Code == "IC002");
		Assert.Contains("#E06C6C", Ic10SyntaxHighlighter.Highlight(wideLine, allowLongStrings: false));
		Assert.DoesNotContain("#E06C6C", Ic10SyntaxHighlighter.Highlight(wideLine, allowLongStrings: true));

		// '#' inside STR("...") is always an error (even when VT10 is enabled)
		string hashInStr = "put d0 1 STR(\"Bay #1\")\nyield\n";
		List<Ic10Diagnostic> hashDiags = Ic10Linter.Lint(hashInStr, "hash.ic10", Ic10ChipProfile.Vanilla, allowLongStrings: true);
		Assert.Single(hashDiags, d => d.Code == "IC013" && d.Message.Contains("'#'"));

		// Empty, non-ASCII, and >256-char STR("...") are rejected even with VT10 opt-in
		string badStrings = $"put d0 1 STR(\"\")\nput d0 1 STR(\"caf\u00e9\")\nput d0 1 STR(\"{new string('X', 257)}\")\nyield\n";
		List<Ic10Diagnostic> badDiags = Ic10Linter.Lint(badStrings, "bad.ic10", Ic10ChipProfile.Vanilla, allowLongStrings: true);
		Assert.Equal(3, badDiags.FindAll(d => d.Code == "IC013").Count);
	}

	[Fact]
	public void CompilerAndVm_PreserveAndInternOptInVt10StringsDeterministically() {
		string src = string.Join("\n",
			"define BANNER STR(\"AIRLOCK\\nSTATUS\")",
			"move r0 BANNER",
			"put d0 1 r0",
			"put d0 1 STR(\"AIRLOCK\\nSTATUS\")",
			"yield"
		);

		Ic10CompileResult compiled = Ic10Compiler.Compile(src, "vt10_vm.ic10", minify: true);
		Assert.True(compiled.Success);
		Assert.Contains("STR(\"AIRLOCK\\nSTATUS\")", compiled.Code);

		// Vanilla VM rejects long STR("...")
		Ic10ReferenceVm vanillaVm = new(allowLongStrings: false);
		vanillaVm.Load(compiled.Code);
		Assert.Throws<InvalidOperationException>(() => vanillaVm.RunTicks(1));

		// Opt-in VT10 VM interns identical handles for define and inline literal and resolves unescaped text
		Ic10ReferenceVm vt10Vm = new(allowLongStrings: true);
		vt10Vm.Load(src);
		vt10Vm.RunTicks(1);
		Assert.Equal(vt10Vm.Registers[0], vt10Vm.Stack[1]);
		Assert.True(vt10Vm.TryResolveVt10String(vt10Vm.Registers[0], out string resolved));
		Assert.Equal("AIRLOCK\nSTATUS", resolved);

		// LSP session honours allowLongStrings opt-in
		List<JsonObject> sent = new();
		LspSession session = new(json => sent.Add(JsonNode.Parse(json).AsObject()), Ic10ChipProfile.Vanilla, allowLongStrings: true);
		string openMsg = new JsonObject {
			["jsonrpc"] = "2.0",
			["method"] = "textDocument/didOpen",
			["params"] = new JsonObject {
				["textDocument"] = new JsonObject {
					["uri"] = "file:///tmp/vt10.ic10",
					["text"] = "put d0 1 STR(\"Hello VT10 World\")\nyield\n"
				}
			}
		}.ToJsonString();
		session.HandleRawJson(openMsg);
		Assert.Empty(sent[0]["params"]["diagnostics"].AsArray());
	}
}
