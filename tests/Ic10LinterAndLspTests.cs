// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Text.Json.Nodes;
using Stationeers.Compiler;
using Stationeers.Compiler.Cli;
using Stationeers.Compiler.Vm;
using Xunit;

namespace Stationeers.Compiler.Tests;

public sealed class Ic10LinterAndLspTests {
	[Fact]
	public void Linter_ReportsUnknownOpcodeUndefinedBranchAndUnusedDeclarations() {
		string src = string.Join("\n",
			"define UNUSED_CONST 42",
			"alias usedReg r0",
			"unused_label:",
			"move usedReg 1",
			"bogusop r0 2",
			"j missing_target",
			"move r1 99"
		);

		List<Ic10Diagnostic> diags = Ic10Linter.Lint(src, "test.ic10", Ic10ChipProfile.Vanilla);

		Assert.Contains(diags, d => d.Code == "IC005" && d.Message.Contains("bogusop"));
		Assert.Contains(diags, d => d.Code == "IC007" && d.Message.Contains("missing_target"));
		Assert.Contains(diags, d => d.Code == "IC008" && d.Message.Contains("unused_label"));
		Assert.Contains(diags, d => d.Code == "IC009" && d.Message.Contains("UNUSED_CONST"));
		Assert.Contains(diags, d => d.Code == "IC010" && d.Line == 7);
	}

	[Fact]
	public void Linter_AllowsDirectivesAfterJumpAndChainedDefines() {
		string src = string.Join("\n",
			"define BASE 10",
			"define LIMIT BASE",
			"loop:",
			"move r0 LIMIT",
			"yield",
			"j loop",
			"define TAIL_CONST 5",
			"alias tailReg r1"
		);

		List<Ic10Diagnostic> diags = Ic10Linter.Lint(src, "chained.ic10", Ic10ChipProfile.Vanilla);

		Assert.DoesNotContain(diags, d => d.Code == "IC010");
		Assert.DoesNotContain(diags, d => d.Code == "IC009" && d.Message.Contains("BASE"));
	}

	[Fact]
	public void Linter_ResolvesIncludedLabelsAndMarksRootSymbolsUsedInIncludes() {
		string root = string.Join("\n",
			"define SHARED 99",
			"j helper",
			"#include \"lib.ic10\""
		);
		string lib = "helper:\nmove r0 SHARED\nyield\nj helper\n";

		List<Ic10Diagnostic> diags = Ic10Linter.Lint(
			root,
			"main.ic10",
			Ic10ChipProfile.Vanilla,
			target => target == "lib.ic10" ? lib : null
		);

		Assert.Empty(diags);
	}

	[Fact]
	public void Linter_ComputesExactTokenColumnsWithoutSubstringCollisions() {
		string src = string.Join("\n",
			"define e 1",
			"beq r0 r1 eq"
		);

		List<Ic10Diagnostic> diags = Ic10Linter.Lint(src, "spans.ic10", Ic10ChipProfile.Vanilla);

		Ic10Diagnostic unusedE = Assert.Single(diags, d => d.Code == "IC009");
		Assert.Equal(8, unusedE.Column);
		Assert.Equal(9, unusedE.EndColumn);

		Ic10Diagnostic undefEq = Assert.Single(diags, d => d.Code == "IC007");
		Assert.Equal(11, undefEq.Column);
		Assert.Equal(13, undefEq.EndColumn);
	}

	[Fact]
	public void Linter_CleanScriptProducesNoDiagnostics() {
		string src = string.Join("\n",
			"define TARGET 294.15",
			"alias temp r0",
			"loop:",
			"l temp d0 Temperature",
			"slt r1 temp TARGET",
			"s d1 On r1",
			"yield",
			"j loop"
		);

		List<Ic10Diagnostic> diags = Ic10Linter.Lint(src, "thermostat.ic10", Ic10ChipProfile.Vanilla);
		Assert.Empty(diags);
	}

	[Fact]
	public void ReferenceVm_RespectsChipStackAndOpsPerTickAndInfinityComparison() {
		Ic10ReferenceVm vm = new(Ic10ChipProfile.Ic2S.StackSize, Ic10ChipProfile.Ic2S.OpsPerTick);
		vm.Load("poke 1024 42\nget r0 db 1024\nyield");
		vm.RunTicks(1);
		Assert.Equal(42.0, vm.Registers[0]);

		Assert.True(RunCommand.ValuesMatch(double.PositiveInfinity, double.PositiveInfinity));
		Assert.True(RunCommand.ValuesMatch(double.NegativeInfinity, double.NegativeInfinity));
		Assert.False(RunCommand.ValuesMatch(double.PositiveInfinity, double.NegativeInfinity));
	}

	[Fact]
	public void Compiler_DoesNotMisclassifyDrPrefixedLabelsAsIndirectOperands() {
		string src = string.Join("\n",
			"l r0 d0 Setting",
			"beqz r0 drive_klaxon",
			"s d1 On 1",
			"drive_klaxon:",
			"s d2 On 0",
			"yield"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "dr_label.ic10", minify: true);
		Assert.True(res.Success);
		Assert.DoesNotContain("drive_klaxon", res.Code);
		Assert.True(Ic10Isa.IsIndirectOperand("dr0"));
		Assert.True(Ic10Isa.IsIndirectOperand("drr1"));
		Assert.True(Ic10Isa.IsIndirectOperand("rsp"));
		Assert.False(Ic10Isa.IsIndirectOperand("drive_klaxon"));
		Assert.False(Ic10Isa.IsIndirectOperand("drain"));
	}

	[Fact]
	public void ReferenceVm_SupportsBatchNamedSlotAndApproxOpcodes() {
		Ic10ReferenceVm vm = new();
		vm.SetDevice("batch:100:200", "Setting", 12.5);
		vm.Load(string.Join("\n",
			"lbn r0 100 200 Setting 0",
			"sbn 100 200 Setting r0",
			"sap r1 r0 12.5 0.001",
			"yield"
		));
		vm.RunTicks(1);
		Assert.Equal(12.5, vm.Registers[0]);
		Assert.Equal(1.0, vm.Registers[1]);
		Assert.Single(vm.WriteTrace);
		Assert.Equal("batch:100:200", vm.WriteTrace[0].Device);
	}

	[Fact]
	public void LspSession_PublishesDiagnosticsAndHandlesErrorsAndLifecycle() {
		List<JsonObject> sent = new();
		LspSession session = new(json => sent.Add(JsonNode.Parse(json).AsObject()), Ic10ChipProfile.Ic2S);

		session.HandleRawJson("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
		Assert.Single(sent);
		Assert.NotNull(sent[0]["result"]["capabilities"]["hoverProvider"]);

		// Stack slot 1024 is valid on Ic2S (2048 stack)
		OpenSampleDoc(session, "poke 1024 1\nyield\n");
		Assert.Equal("textDocument/publishDiagnostics", sent[1]["method"].GetValue<string>());
		Assert.Empty(sent[1]["params"]["diagnostics"].AsArray());

		// Unknown request returns JSON-RPC -32601 MethodNotFound
		session.HandleRawJson("""{"jsonrpc":"2.0","id":9,"method":"textDocument/nonexistent","params":{}}""");
		Assert.Equal(-32601, sent[2]["error"]["code"].GetValue<int>());

		// Malformed JSON returns -32700 instead of throwing
		session.HandleRawJson("{broken json");
		Assert.Equal(-32700, sent[3]["error"]["code"].GetValue<int>());

		session.HandleRawJson("""{"jsonrpc":"2.0","id":5,"method":"shutdown","params":null}""");
		session.HandleRawJson("""{"jsonrpc":"2.0","method":"exit","params":null}""");
		Assert.True(session.ShutdownRequested);
		Assert.True(session.ExitRequested);
	}

	[Fact]
	public void LspSession_ServesSignatureHoverSuppressesCommentsAndContextCompletes() {
		List<JsonObject> sent = new();
		LspSession session = new(json => sent.Add(JsonNode.Parse(json).AsObject()));

		OpenSampleDoc(session, "define TARGET 100\nloop:\nmove r0 TARGET # TARGET in comment\n#\nj loop\n");

		// Hover on opcode `move` returns operand signature
		session.HandleRawJson("""{"jsonrpc":"2.0","id":2,"method":"textDocument/hover","params":{"textDocument":{"uri":"file:///tmp/sample.ic10"},"position":{"line":2,"character":1}}}""");
		Assert.Contains("move <r?>", sent[1]["result"]["contents"]["value"].GetValue<string>());

		// Hover inside comment returns null
		session.HandleRawJson("""{"jsonrpc":"2.0","id":3,"method":"textDocument/hover","params":{"textDocument":{"uri":"file:///tmp/sample.ic10"},"position":{"line":2,"character":20}}}""");
		Assert.Null(sent[2]["result"]);

		// Completion on `#` line suggests #include and #keep only
		session.HandleRawJson("""{"jsonrpc":"2.0","id":4,"method":"textDocument/completion","params":{"textDocument":{"uri":"file:///tmp/sample.ic10"},"position":{"line":3,"character":1}}}""");
		JsonArray hashItems = sent[3]["result"].AsArray();
		Assert.Equal(2, hashItems.Count);
		Assert.Equal("#include", hashItems[0]["label"].GetValue<string>());

		// Go to definition on `loop` at line 4, char 3
		session.HandleRawJson("""{"jsonrpc":"2.0","id":5,"method":"textDocument/definition","params":{"textDocument":{"uri":"file:///tmp/sample.ic10"},"position":{"line":4,"character":3}}}""");
		Assert.Equal(1, sent[4]["result"]["range"]["start"]["line"].GetValue<int>());
	}

	[Fact]
	public void Linter_DoesNotTreatIncludePrefixedCommentAsDirectiveAndSupportsSkippingBudgetChecks() {
		// `#includefoo` is an ordinary comment, not a `#include` directive, so unreachable code after `j` stays unreachable.
		string src = string.Join("\n",
			"loop:",
			"j loop",
			"#includefoo",
			"move r0 1"
		);
		List<Ic10Diagnostic> diags = Ic10Linter.Lint(src, "comment.ic10", Ic10ChipProfile.Vanilla);
		Assert.Contains(diags, d => d.Code == "IC010" && d.Line == 4);

		// Skipping budget checks suppresses IC011/IC012 while keeping syntax/opcode/label checks.
		List<string> lines = new(135);
		for (int i = 0; i < 134; i++) lines.Add("push 1");
		lines.Add("bogusop r0");
		string overBudgetSrc = string.Join("\n", lines);

		List<Ic10Diagnostic> withBudget = Ic10Linter.Lint(overBudgetSrc, "big.ic10", Ic10ChipProfile.Vanilla, includeBudgetChecks: true);
		Assert.Contains(withBudget, d => d.Code == "IC011");
		Assert.Contains(withBudget, d => d.Code == "IC005");

		List<Ic10Diagnostic> noBudget = Ic10Linter.Lint(overBudgetSrc, "big.ic10", Ic10ChipProfile.Vanilla, includeBudgetChecks: false);
		Assert.DoesNotContain(noBudget, d => d.Code == "IC011" || d.Code == "IC012");
		Assert.Contains(noBudget, d => d.Code == "IC005");
	}

	private static void OpenSampleDoc(LspSession session, string docText) {
		string openMsg = new JsonObject {
			["jsonrpc"] = "2.0",
			["method"] = "textDocument/didOpen",
			["params"] = new JsonObject {
				["textDocument"] = new JsonObject {
					["uri"] = "file:///tmp/sample.ic10",
					["text"] = docText
				}
			}
		}.ToJsonString();
		session.HandleRawJson(openMsg);
	}
}
