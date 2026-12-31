// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Stationeers.Compiler;
using Stationeers.Compiler.Vm;
using Xunit;

namespace Stationeers.Compiler.Tests;

public sealed class Ic10CompilerTests {
	[Fact]
	public void SyntaxHighlighter_PreservesLineCountAndEscapesAngleBrackets() {
		string src = "# header\nmain:\ndefine MAX 100\nslt r0 r1 MAX # a < b\nj main";
		string highlighted = Ic10SyntaxHighlighter.Highlight(src);

		Assert.Equal(5, Ic10SyntaxHighlighter.CountLines(src));
		Assert.Equal(5, Ic10SyntaxHighlighter.CountLines(highlighted));
		Assert.Contains("<noparse><</noparse>", highlighted);
		Assert.Contains("main:", highlighted);
	}

	[Fact]
	public void SyntaxHighlighter_RecognisesIndirectReturnRegisterAndOverLengthColumn() {
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("rra"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("rrra"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("rsp"));
		Assert.False(Ic10SyntaxHighlighter.IsRegisterOrDevice("ra0"));

		// A line longer than 90 chars should only flag tokens that cross column 90, not single-char tokens earlier on the line.
		string longLine = "move r0 1 " + new string(' ', 80) + "overflowTok";
		string highlighted = Ic10SyntaxHighlighter.Highlight(longLine);
		Assert.DoesNotContain("<color=#E06C6C>1</color>", highlighted);
		Assert.Contains("<color=#E06C6C>overflowTok</color>", highlighted);

		var overDiags = Ic10Linter.Lint(longLine, includeBudgetChecks: false);
		Assert.Contains(overDiags, d => d.Line == 1 && d.Message.Contains("90"));

		var quoteDiags = Ic10Linter.Lint("move r0 1\ndefine H HASH(\"unclosed", includeBudgetChecks: false);
		Assert.Contains(quoteDiags, d => d.Line == 2 && d.Message.Contains("quote", StringComparison.OrdinalIgnoreCase));

		var cleanDiags = Ic10Linter.Lint("move r0 1 # \"comment quotes ignored\"", includeBudgetChecks: false);
		Assert.DoesNotContain(cleanDiags, d => d.Severity == Ic10DiagnosticSeverity.Error);
	}

	[Fact]
	public void Compiler_MinifiesCommentsDefinesAliasesLabelsAndEmitsSourceMap() {
		string src = string.Join("\n",
			"# Solar script",
			"define TARGET 100",
			"alias temp r0",
			"",
			"loop:",
			"l temp d0 Temperature",
			"blt temp TARGET loop",
			"yield",
			"j loop"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "Solar", minify: true);
		Assert.True(res.Success);
		Assert.Equal(4, res.LineCount);
		Assert.Equal("l r0 d0 Temperature\nblt r0 100 0\nyield\nj 0", res.Code);

		Assert.True(res.SourceMap.TryResolve(0, out Ic10SourceLocation loc0));
		Assert.Equal("Solar", loc0.File);
		Assert.Equal(6, loc0.Line);

		Assert.True(res.SourceMap.TryResolve(3, out Ic10SourceLocation loc3));
		Assert.Equal(9, loc3.Line);
	}

	[Fact]
	public void Compiler_LiftsRelativeBranchesAndPreservesTargets() {
		string src = string.Join("\n",
			"# start",
			"l r0 d0 Setting",
			"breq r0 1 3",
			"# comment between",
			"s d1 Setting r0",
			"yield"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "RelTest", minify: true);
		Assert.True(res.Success);
		// Relative branch lifts to shorter absolute `beq` targeting line 3 (yield).
		Assert.Equal("l r0 d0 Setting\nbeq r0 1 3\ns d1 Setting r0\nyield", res.Code);
		AssertVmEquivalent(src, res.Code, ticks: 4, (t, vm) => vm.SetDevice("d0", "Setting", t % 2));
	}

	[Fact]
	public void Compiler_KeepsReassignedAliasesSafely() {
		string src = string.Join("\n",
			"alias x r0",
			"l x d0 Setting",
			"s d1 Setting x",
			"alias x r1",
			"target:",
			"l x d0 Setting",
			"s d2 Setting x",
			"j target"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "AliasTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("alias x r0", res.Code);
		Assert.Contains("alias x r1", res.Code);
	}

	[Fact]
	public void Compiler_ExpandsIncludesWithDeduplicationAndCycleDetection() {
		Dictionary<string, string> libs = new() {
			["Lib/Math"] = "# math lib\ndefine PI 3.14\nadd r0 r0 PI",
			["CycleA"] = "#include \"CycleB\"\nyield",
			["CycleB"] = "#include \"CycleA\"\nyield"
		};

		string main = "#include \"Lib/Math\"\n#include \"Lib/Math\"\ns d0 Setting r0\nyield";
		Ic10CompileResult res = Ic10Compiler.Compile(main, "Main", minify: true, path => libs.TryGetValue(path, out string c) ? c : null);
		Assert.True(res.Success);
		Assert.Equal("add r0 r0 3.14\ns d0 Setting r0\nyield", res.Code);
		Assert.True(res.SourceMap.TryResolve(0, out Ic10SourceLocation mathLoc));
		Assert.Equal("Lib/Math", mathLoc.File);
		Assert.Equal(3, mathLoc.Line);

		Ic10CompileResult cycleRes = Ic10Compiler.Compile("#include \"CycleA\"", "Main", minify: true, path => libs.TryGetValue(path, out string c) ? c : null);
		Assert.False(cycleRes.Success);
		Assert.Contains("Circular #include", cycleRes.ErrorMessage);
	}

	[Fact]
	public void CodeGen_EvaluatesHashCrc32StrPackingAndShortestNumbers() {
		// Standard IEEE CRC-32 for "123456789" is 0xCBF43926 = -873187034 signed 32-bit.
		Assert.Equal(unchecked((int)0xCBF43926u), Ic10CodeGen.ComputeCrc32Signed("123456789"));

		// Big-endian ASCII packing for "ABC" = 0x414243 = 4276803.
		Assert.True(Ic10CodeGen.TryPackAsciiString("ABC", out long packed));
		Assert.Equal(0x414243L, packed);
		Assert.False(Ic10CodeGen.TryPackAsciiString("TOOLONG", out _));

		// Stationeers DoubleValueVariable uses NumberStyles.Number: never emit scientific notation!
		Assert.Equal("100000", Ic10CodeGen.FormatShortestNumber(100000));
		Assert.Equal(".5", Ic10CodeGen.FormatShortestNumber(0.5));
		Assert.Equal(".00005", Ic10CodeGen.FormatShortestNumber(0.00005));
		Assert.Equal("$FFFFFF", Ic10CodeGen.FormatShortestNumber(16777215));
		Assert.Equal("-$7FFFFFFF", Ic10CodeGen.FormatShortestNumber(-2147483647));
		Assert.Equal("nan", Ic10CodeGen.FormatShortestNumber(double.NaN));

		string src = "s d0 Setting HASH(\"Item#1\") # comment\ns d1 Setting %1010_0101\ns d2 Setting STR(\"OK\")\nyield";
		Ic10CompileResult res = Ic10Compiler.Compile(src, "LitTest", minify: true);
		Assert.True(res.Success);
		Assert.DoesNotContain("HASH(", res.Code);
		Assert.DoesNotContain("STR(", res.Code);
		Assert.Contains("165", res.Code);
		Assert.Contains(((int)'O' << 8 | 'K').ToString(), res.Code);
	}

	[Fact]
	public void CodeGen_AvoidsSameLineHexPrefixCollisionBug() {
		// Vanilla ProgrammableChip._LineOfCode does naive string.Replace("$F", "15") which corrupts $FF -> 15F.
		string src = "add r0 $10000 $100000\ns d0 Setting r0\nyield";
		Ic10CompileResult res = Ic10Compiler.Compile(src, "HexCollision", minify: true, aggressive: false);
		Assert.True(res.Success);
		Assert.DoesNotContain("$10000 $100000", res.Code);
	}

	[Fact]
	public void Peephole_FusesCompareSubClampClampedLerpNorTcoAndDeadWrites() {
		string cmpSrc = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"slt r1 r0 50",
			"bnez r1 hot",
			"s d1 Setting 999", // Dead device write overwritten immediately below
			"s d1 Setting 0",
			"yield",
			"j main",
			"hot:",
			"s d1 Setting 1",
			"yield",
			"j main"
		);
		Ic10CompileResult cmpRes = Ic10Compiler.Compile(cmpSrc, "CmpFuse", minify: true);
		Assert.True(cmpRes.Success);
		Assert.Contains("blt r0 50", cmpRes.Code);
		Assert.DoesNotContain("slt", cmpRes.Code);
		Assert.DoesNotContain("999", cmpRes.Code);
		// Verify identical end-of-tick device state (dead write `999` is unobservable across ticks).
		Ic10ReferenceVm vmA = new(), vmB = new();
		vmA.Load(cmpSrc);
		vmB.Load(cmpRes.Code);
		for (int t = 0; t < 6; t++) {
			vmA.SetDevice("d0", "Setting", t * 20);
			vmB.SetDevice("d0", "Setting", t * 20);
			vmA.RunTicks(1);
			vmB.RunTicks(1);
			Assert.Equal(vmA.GetDevice("d1", "Setting"), vmB.GetDevice("d1", "Setting"));
		}

		// Clamped 4-to-1 lerp megafusion + native nor synthesis.
		string lerpSrc = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"clamp r1 r0 0 1",
			"sub r2 200 100",
			"mul r2 r2 r1",
			"add r3 100 r2",
			"s d1 Setting r3",
			"or r4 r0 3",
			"not r4 r4",
			"s d2 Setting r4",
			"yield",
			"j main"
		);
		Ic10CompileResult lerpRes = Ic10Compiler.Compile(lerpSrc, "LerpNor", minify: true);
		Assert.True(lerpRes.Success);
		Assert.Contains("lerp", lerpRes.Code);
		Assert.Contains("nor", lerpRes.Code);
		AssertVmEquivalent(lerpSrc, lerpRes.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", -0.5 + t * 0.4));
	}

	[Fact]
	public void Peephole_TailCallOptimisationAndInsReadModifyWriteSafety() {
		// TCO: jal inner; j ra -> j inner (preserving return address when inner returns via j ra).
		string tcoSrc = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"jal wrapper",
			"s d1 Setting r0",
			"yield",
			"j main",
			"wrapper:",
			"add r0 r0 1",
			"jal inner",
			"j ra",
			"inner:",
			"mul r0 r0 2",
			"j ra"
		);
		Ic10CompileResult tcoRes = Ic10Compiler.Compile(tcoSrc, "TcoTest", minify: true, aggressive: false);
		Assert.True(tcoRes.Success);
		// Wrapper tail-calls inner (`j inner` instead of `jal inner; j ra`).
		Assert.DoesNotContain("jal", tcoRes.Code);

		// ins RMW safety: initial value of r0 MUST NOT be deleted by DSE before `ins r0 ...`.
		string insSrc = string.Join("\n",
			"main:",
			"l r1 d0 Setting",
			"move r0 16",
			"ins r0 r1 0 3",
			"s d1 Setting r0",
			"yield",
			"j main"
		);
		Ic10CompileResult insRes = Ic10Compiler.Compile(insSrc, "InsRmw", minify: true);
		Assert.True(insRes.Success);
		Assert.Contains("ins", insRes.Code);
		AssertVmEquivalent(insSrc, insRes.Code, ticks: 5, (t, vm) => vm.SetDevice("d0", "Setting", t));
	}

	[Fact]
	public void Ssa_SccpUnlocksFiniteMulZeroAndDominatorGvnAndLicm() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"slt r1 r0 50", // Proven finite {0, 1} via comparison -> never NaN/Inf!
			"mul r2 r1 0",  // Unlocked to 0 by SSA finite-value lattice!
			"add r3 r1 5",
			"add r4 r1 5",  // GVN duplicate!
			"add r5 r3 r4",
			"add r5 r5 r2",
			"s d1 Setting r5",
			"yield",
			"j main"
		);
		Ic10CompileResult res = Ic10Compiler.Compile(src, "SsaTest", minify: true);
		Assert.True(res.Success);
		Assert.DoesNotContain("mul", res.Code);
		AssertVmEquivalent(src, res.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", t * 30 - 10));
	}

	[Fact]
	public void Transforms_UnrollsSmallCountedLoopAndLowersDenseSwitchToPokeLut() {
		string loopSrc = string.Join("\n",
			"move r1 0",
			"move r0 0",
			"loop:",
			"add r1 r1 r0",
			"add r0 r0 1",
			"blt r0 4 loop",
			"s d0 Setting r1",
			"yield"
		);
		Ic10CompileResult loopRes = Ic10Compiler.Compile(loopSrc, "UnrollTest", minify: true);
		Assert.True(loopRes.Success);
		// Unrolling 0+1+2+3 = 6 folds the ENTIRE loop into `s d0 Setting 6; yield`!
		Assert.Equal("s d0 Setting 6\nyield", loopRes.Code);
		AssertVmEquivalent(loopSrc, loopRes.Code, ticks: 1);

		string switchSrc = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"beq r0 0 c0",
			"beq r0 1 c1",
			"beq r0 2 c2",
			"beq r0 3 c3",
			"beq r0 4 c4",
			"move r1 99",
			"j done",
			"c0:",
			"move r1 10",
			"j done",
			"c1:",
			"move r1 20",
			"j done",
			"c2:",
			"move r1 30",
			"j done",
			"c3:",
			"move r1 40",
			"j done",
			"c4:",
			"move r1 50",
			"j done",
			"done:",
			"s d1 Setting r1",
			"yield",
			"j main"
		);
		Ic10CompileResult swRes = Ic10Compiler.Compile(switchSrc, "SwitchLut", minify: true);
		Assert.True(swRes.Success);
		Assert.Contains("poke", swRes.Code);
		Assert.Contains("get", swRes.Code);
		Assert.True(swRes.LineCount <= 16, $"Expected LUT switch to shrink lines, got {swRes.LineCount}:\n{swRes.Code}");
		AssertVmEquivalent(switchSrc, swRes.Code, ticks: 10, (t, vm) => {
			double v = t switch {
				8 => double.NaN,
				9 => 1.5,
				_ => t - 1
			};
			vm.SetDevice("d0", "Setting", v);
		});
	}

	[Fact]
	public void EGraphAndSuperoptimiser_CollapseRedundantDoubleNegationAndIdempotence() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"abs r1 r0",
			"abs r2 r1",
			"s d1 Setting r2",
			"seqz r3 r0",
			"seqz r4 r3",
			"s d2 Setting r4",
			"yield",
			"j main"
		);
		Ic10CompileResult res = Ic10Compiler.Compile(src, "EGraphTest", minify: true);
		Assert.True(res.Success);
		Assert.Equal(1, res.Code.Split("abs").Length - 1);
		Assert.Contains("snez", res.Code);
		AssertVmEquivalent(src, res.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", t - 2));
	}

	[Fact]
	public void Backend_HoistsRepeatedHashConstantAndRespects1024LineCeiling() {
		string hashSrc = string.Join("\n",
			"main:",
			"sb HASH(\"StructureSolarPanelDual\") Horizontal 45",
			"sb HASH(\"StructureSolarPanelDual\") Vertical 30",
			"sb HASH(\"StructureSolarPanelDual\") Mode 1",
			"sb HASH(\"StructureSolarPanelDual\") On 1",
			"yield",
			"j main"
		);
		Ic10CompileResult hashRes = Ic10Compiler.Compile(hashSrc, "HashPool", minify: true);
		Assert.True(hashRes.Success);
		Assert.StartsWith("move ", hashRes.Code);
		AssertVmEquivalent(hashSrc, hashRes.Code, ticks: 2);

		// Ceiling guardrail: > 1024 instructions bypasses heavy passes cleanly without crashing or stalling.
		List<string> huge = new(1100);
		for (int i = 0; i < 1050; i++) huge.Add("s d0 Setting 1");
		Ic10CompileResult hugeRes = Ic10Compiler.Compile(string.Join("\n", huge), "Huge", minify: true);
		Assert.True(hugeRes.Success);
		Assert.Equal(1050, hugeRes.LineCount);
	}

	[Fact]
	public void Compiler_TreeShakesUnusedIncludeSubroutines() {
		Dictionary<string, string> libs = new() {
			["Lib/Helpers"] = string.Join("\n",
				"used_helper:",
				"add r0 r0 5",
				"j ra",
				"unused_helper_1:",
				"mul r1 r1 99",
				"add r1 r1 42",
				"j ra",
				"unused_helper_2:",
				"sub r2 r2 1",
				"j ra"
			)
		};

		string main = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"jal used_helper",
			"s d1 Setting r0",
			"yield",
			"j main",
			"#include \"Lib/Helpers\""
		);

		Ic10CompileResult res = Ic10Compiler.Compile(main, "Main", minify: true, path => libs.TryGetValue(path, out string c) ? c : null);
		Assert.True(res.Success);
		Assert.DoesNotContain("99", res.Code);
		Assert.DoesNotContain("42", res.Code);
		// used_helper is single-call leaf, so it is also inlined into main!
		Assert.DoesNotContain("jal", res.Code);
		Assert.Equal(5, res.LineCount);
	}

	[Fact]
	public void Compiler_ConstantFoldsAndEliminatesDeadStores() {
		string src = string.Join("\n",
			"define GAIN 2.5",
			"define OFFSET 10",
			"move r0 GAIN",
			"mul r1 r0 4",
			"add r2 r1 OFFSET",
			"move r3 999", // Dead store: never read
			"s d0 Setting r2",
			"yield"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "FoldTest", minify: true);
		Assert.True(res.Success);
		Assert.Equal("s d0 Setting 20\nyield", res.Code);
	}

	[Fact]
	public void Compiler_RespectsNanSafetyOnAlgebraicIdentities() {
		string src = string.Join("\n",
			"l r0 d0 Setting",
			"mul r1 r0 0", // Must NOT fold to 0 because r0 could be NaN or Infinity
			"s d1 Setting r1",
			"yield"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "NanTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("mul", res.Code);
	}

	[Fact]
	public void Compiler_LowersZeroVariantsAndConvertsDiamondsToSelect() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"beq r0 0 is_zero",
			"move r1 100",
			"j done",
			"is_zero:",
			"move r1 200",
			"done:",
			"s d1 Setting r1",
			"yield",
			"j main"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "SelectTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("select", res.Code);
		Assert.Equal(5, res.LineCount);
		AssertVmEquivalent(src, res.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", t % 2));
	}

	[Fact]
	public void Compiler_InvertsBranchesOverJumpsAndThreadsJumps() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"blt r0 10 skip",
			"j trampoline",
			"skip:",
			"s d1 Setting 0",
			"yield",
			"j main",
			"trampoline:",
			"j alarm",
			"alarm:",
			"s d1 Setting 1",
			"yield",
			"j main"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "CfgTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("bge r0 10", res.Code);
		Assert.True(res.LineCount <= 8);
		AssertVmEquivalent(src, res.Code, ticks: 8, (t, vm) => vm.SetDevice("d0", "Setting", t * 3));
	}

	[Fact]
	public void Compiler_MergesIdenticalTails() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"beqz r0 branch_b",
			"s d1 Setting 1",
			"s d2 On 1",
			"j finish",
			"branch_b:",
			"s d1 Setting 2",
			"s d2 On 1",
			"j finish",
			"finish:",
			"yield",
			"j main"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "TailTest", minify: true);
		Assert.True(res.Success);
		// `s d2 On 1` should be hoisted once into finish instead of appearing twice.
		int occurrences = res.Code.Split("s d2 On 1").Length - 1;
		Assert.Equal(1, occurrences);
		AssertVmEquivalent(src, res.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", t % 2));
	}

	[Fact]
	public void Compiler_OutlinesRepeatedBlocksAndPreservesVmEquivalence() {
		string block = "l r0 d0 Setting\nadd r0 r0 1\nmul r0 r0 2\ns d1 Setting r0\nyield";
		string src = string.Join("\n",
			"main:",
			block,
			"s d2 Setting 10",
			block,
			"s d2 Setting 20",
			block,
			"j main"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "OutlineTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("jal", res.Code);
		Assert.Contains("j ra", res.Code);
		Assert.True(res.LineCount < 16, $"Expected outlining to shrink lines, got {res.LineCount}:\n{res.Code}");
		AssertVmEquivalent(src, res.Code, ticks: 6, (t, vm) => vm.SetDevice("d0", "Setting", t + 1));
	}

	[Fact]
	public void Compiler_CoalescesMovesAndPacksHotRegistersIntoTwoByteNames() {
		string src = string.Join("\n",
			"main:",
			"l r14 d0 Setting",
			"move r15 r14",
			"add r15 r15 1",
			"mul r15 r15 2",
			"s d1 Setting r15",
			"yield",
			"j main"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "RegAllocTest", minify: true);
		Assert.True(res.Success);
		Assert.DoesNotContain("move", res.Code);
		Assert.DoesNotContain("r14", res.Code);
		Assert.DoesNotContain("r15", res.Code);
		Assert.Contains("r0", res.Code);
		AssertVmEquivalent(src, res.Code, ticks: 5, (t, vm) => vm.SetDevice("d0", "Setting", t * 4));
	}

	[Fact]
	public void Compiler_BypassesDseAndRegAllocWhenIndirectRegistersArePresent() {
		string src = string.Join("\n",
			"move r10 42",
			"move r11 10",
			"s d0 Setting rr11",
			"yield"
		);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "IndirectTest", minify: true);
		Assert.True(res.Success);
		Assert.Contains("r10", res.Code);
		Assert.Contains("rr11", res.Code);
		AssertVmEquivalent(src, res.Code, ticks: 2);
	}

	[Fact]
	public void Compiler_LowersEnumIdentifiersWhenResolverProvidesShorterIntegers() {
		Dictionary<string, int> enums = new() {
			["Temperature"] = 6,
			["On"] = 28 // "28" is same length as "On", so "On" stays as "On".
		};

		string src = "l r0 d0 Temperature\ns d1 On r0\nyield";
		Ic10CompileResult res = Ic10Compiler.Compile(src, "EnumTest", minify: true, enumResolver: n => enums.TryGetValue(n, out int v) ? v : (int?)null);
		Assert.True(res.Success);
		Assert.Equal("l r0 d0 6\ns d1 On r0\nyield", res.Code);
	}

	[Fact]
	public void Compiler_VmEquivalence_RealisticSolarTrackerAndThermostat() {
		Dictionary<string, string> libs = new() {
			["Lib/Clamp"] = string.Join("\n",
				"clamp_angle:",
				"clamp r0 r0 0 180",
				"j ra",
				"unused_debug_fn:",
				"s d5 Setting 999",
				"j ra"
			)
		};

		string solarSrc = string.Join("\n",
			"# Dual-axis solar tracker with dead code and verbose registers",
			"define HORIZ_OFFSET 90",
			"define SCALE 1.5",
			"alias sensor d0",
			"alias panel d1",
			"alias rawAngle r12",
			"alias adjAngle r13",
			"",
			"main:",
			"l rawAngle sensor Horizontal",
			"add adjAngle rawAngle HORIZ_OFFSET",
			"move r0 adjAngle",
			"jal clamp_angle",
			"mul r14 r0 SCALE",
			"move r15 12345", // Dead store
			"s panel Horizontal r14",
			"yield",
			"j main",
			"#include \"Lib/Clamp\""
		);

		Ic10CompileResult unmin = Ic10Compiler.Compile(solarSrc, "Solar", minify: false, path => libs.TryGetValue(path, out string c) ? c : null);
		Ic10CompileResult opt = Ic10Compiler.Compile(solarSrc, "Solar", minify: true, path => libs.TryGetValue(path, out string c) ? c : null);

		Assert.True(unmin.Success);
		Assert.True(opt.Success);
		Assert.True(opt.LineCount < 10, $"Expected compact output, got {opt.LineCount} lines:\n{opt.Code}");
		Assert.True(opt.ByteCount < unmin.ByteCount / 2);

		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 10, (t, vm) => vm.SetDevice("d0", "Horizontal", -30 + t * 25));
	}

	[Fact]
	public void Optimiser_PreservesBitwiseTruncationNegativeAndSmallThresholdsAndPureCalls() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Setting",
			"or r1 r0 0",
			"s d1 Setting r1",
			"sub r2 r0 0.0001",
			"sgtz r2 r2",
			"s d2 Setting r2",
			"move r3 -1",
			"l r4 d0 Mode",
			"and r5 r3 r4",
			"bltz r5 neg",
			"s d3 Setting 0",
			"j after_neg",
			"neg:",
			"s d3 Setting 1",
			"after_neg:",
			"move r6 7",
			"jal double_r6",
			"s d4 Setting r6",
			"yield",
			"j main",
			"double_r6:",
			"add r6 r6 r6",
			"j ra"
		);
		Ic10CompileResult unmin = Ic10Compiler.Compile(src, "ParityTest", minify: false);
		Ic10CompileResult opt = Ic10Compiler.Compile(src, "ParityTest", minify: true);
		Assert.True(unmin.Success);
		Assert.True(opt.Success);

		double[] settings = { 3.7, 0.00005, 0.0002, -4.9 };
		double[] modes = { -2.0, -5.0, 3.0, -1.0 };
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: settings.Length, (t, vm) => {
			vm.SetDevice("d0", "Setting", settings[t]);
			vm.SetDevice("d0", "Mode", modes[t]);
		});
	}

	[Fact]
	public void Compiler_PreservesLineIndicesWhenDynamicOrRelativeJumpsArePresent() {
		string src = string.Join("\n",
			"l r2 d0 Mode",
			"move r0 12345678",
			"s d0 Setting 12345678",
			"s d1 Setting 12345678",
			"s d2 Setting 12345678",
			"move r1 1",
			"brlt 1 5 r2",
			"s d3 Setting 999",
			"s d3 Setting 42",
			"yield"
		);

		Ic10CompileResult unmin = Ic10Compiler.Compile(src, "DynJumpTest", minify: false);
		Ic10CompileResult opt = Ic10Compiler.Compile(src, "DynJumpTest", minify: true);
		Assert.True(unmin.Success);
		Assert.True(opt.Success);
		Assert.Contains("jr ", opt.Code);
		Assert.Equal(unmin.LineCount, opt.LineCount);
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 2, (_, vm) => vm.SetDevice("d0", "Mode", 2));
	}

	[Fact]
	public void Compiler_DoesNotPropagateOrReorderAcrossUnlabelledDynamicJumpTargets() {
		string src = string.Join("\n",
			"l r0 d0 Mode",
			"move r1 5",
			"jr r0",
			"move r1 10",
			"add r3 r1 1",
			"s d0 Setting r3",
			"yield"
		);

		Ic10CompileResult unmin = Ic10Compiler.Compile(src, "DynJumpConstPropTest", minify: false);
		Ic10CompileResult opt = Ic10Compiler.Compile(src, "DynJumpConstPropTest", minify: true, aggressive: true);
		Assert.True(unmin.Success);
		Assert.True(opt.Success);
		Assert.Equal(unmin.LineCount, opt.LineCount);
		// Mode=2 jumps from line 2 (`jr r0`) directly to line 4 (`add r3 r1 1`), skipping `move r1 10` -> writes 6.
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 2, (_, vm) => vm.SetDevice("d0", "Mode", 2));
		// Mode=1 falls into line 3 (`move r1 10`) -> writes 11.
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 2, (_, vm) => vm.SetDevice("d0", "Mode", 1));
	}

	[Fact]
	public void HoistLargeConstants_RespectsTargetMaxLines() {
		// Build a 128-line script with 4 distinct uses of a long constant so hoisting saves bytes by inserting +1 line.
		// Using `push` ensures the filler lines are observable side effects that earlier passes will not eliminate.
		List<string> lines128 = new(128);
		for (int i = 0; i < 4; i++) {
			lines128.Add($"sb 1234567890 Setting {i}");
		}
		for (int i = 4; i < 127; i++) {
			lines128.Add($"push {i}");
		}
		lines128.Add("yield");
		string src128 = string.Join("\n", lines128);

		// Vanilla 128-line target must NOT hoist and push the script to 129 lines.
		Ic10CompileResult at128 = Ic10Compiler.Compile(src128, "TargetLimit128", minify: true, aggressive: true, targetMaxLines: 128);
		Assert.True(at128.Success);
		Assert.Equal(128, at128.LineCount);

		// A 256-line target (IC08/IC8S) CAN hoist at 128 lines to save bytes.
		Ic10CompileResult at256From128 = Ic10Compiler.Compile(src128, "TargetLimit256", minify: true, aggressive: true, targetMaxLines: 256);
		Assert.True(at256From128.Success);
		Assert.Equal(129, at256From128.LineCount);
		Assert.True(at256From128.ByteCount < at128.ByteCount, "Expected constant hoisting to reduce byte count when targetMaxLines is 256.");

		// Build a 256-line script; targeting 256 lines must NOT push it to 257 lines.
		List<string> lines256 = new(256);
		for (int i = 0; i < 4; i++) {
			lines256.Add($"sb 1234567890 Setting {i}");
		}
		for (int i = 4; i < 255; i++) {
			lines256.Add($"push {i}");
		}
		lines256.Add("yield");
		string src256 = string.Join("\n", lines256);

		Ic10CompileResult at256Exact = Ic10Compiler.Compile(src256, "TargetLimit256Exact", minify: true, aggressive: true, targetMaxLines: 256);
		Assert.True(at256Exact.Success);
		Assert.Equal(256, at256Exact.LineCount);
	}

	[Fact]
	public void LowerSwitchesToPokeLut_SupportsMultipleSwitchesOffsetBaseAndRespectsStackLimit() {
		string src = string.Join("\n",
			"main:",
			"l r0 d0 Mode",
			"beq r0 10 a0",
			"beq r0 11 a1",
			"beq r0 12 a2",
			"beq r0 13 a3",
			"beq r0 14 a4",
			"move r1 -1",
			"j afterA",
			"a0:",
			"move r1 100",
			"j afterA",
			"a1:",
			"move r1 200",
			"j afterA",
			"a2:",
			"move r1 300",
			"j afterA",
			"a3:",
			"move r1 400",
			"j afterA",
			"a4:",
			"move r1 500",
			"j afterA",
			"afterA:",
			"s d0 Setting r1",
			"l r2 d1 Mode",
			"beq r2 0 b0",
			"beq r2 1 b1",
			"beq r2 2 b2",
			"beq r2 3 b3",
			"beq r2 4 b4",
			"move r3 -2",
			"j afterB",
			"b0:",
			"move r3 11",
			"j afterB",
			"b1:",
			"move r3 22",
			"j afterB",
			"b2:",
			"move r3 33",
			"j afterB",
			"b3:",
			"move r3 44",
			"j afterB",
			"b4:",
			"move r3 55",
			"j afterB",
			"afterB:",
			"s d1 Setting r3",
			"yield",
			"j main"
		);

		Ic10CompileResult unmin = Ic10Compiler.Compile(src, "MultiSwitchLut", minify: false);
		Ic10CompileResult opt = Ic10Compiler.Compile(src, "MultiSwitchLut", minify: true, aggressive: true, targetMaxLines: 256, targetStackSize: 256);
		Assert.True(unmin.Success);
		Assert.True(opt.Success);
		// Both 5-case switches should lower into 10 startup `poke` instructions (addresses 0..9).
		int pokeCount = System.Linq.Enumerable.Count(opt.Code.Split('\n'), l => l.StartsWith("poke ", StringComparison.Ordinal));
		Assert.Equal(10, pokeCount);

		// Verify exact runtime parity for in-range, out-of-range, and fractional selectors.
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 3, (_, vm) => { vm.SetDevice("d0", "Mode", 12); vm.SetDevice("d1", "Mode", 3); });
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 3, (_, vm) => { vm.SetDevice("d0", "Mode", 10); vm.SetDevice("d1", "Mode", 0); });
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 3, (_, vm) => { vm.SetDevice("d0", "Mode", 9); vm.SetDevice("d1", "Mode", 5); });
		AssertVmEquivalent(unmin.Code, opt.Code, ticks: 3, (_, vm) => { vm.SetDevice("d0", "Mode", 11.5); vm.SetDevice("d1", "Mode", -1); });

		// When targetStackSize only fits 6 slots, at most the first 5-slot switch may lower (never exceeding 6 slots).
		Ic10CompileResult tinyStack = Ic10Compiler.Compile(src, "MultiSwitchLutTiny", minify: true, aggressive: true, targetMaxLines: 256, targetStackSize: 6);
		Assert.True(tinyStack.Success);
		int tinyPokeCount = System.Linq.Enumerable.Count(tinyStack.Code.Split('\n'), l => l.StartsWith("poke ", StringComparison.Ordinal));
		Assert.Equal(5, tinyPokeCount);
	}

	[Fact]
	public void Linter_ChecksLocalStackBoundsAgainstChipStackSize() {
		string code = "poke 256 42\nyield";
		// Valid on 512-slot IC10, invalid on 256-slot IC08.
		Assert.DoesNotContain(Ic10Linter.Lint(code, profile: Ic10ChipProfile.Ic10, includeBudgetChecks: false), d => d.Severity == Ic10DiagnosticSeverity.Error);
		var ic08Diags = Ic10Linter.Lint(code, profile: Ic10ChipProfile.Ic08, includeBudgetChecks: false);
		Assert.Contains(ic08Diags, d => d.Line == 1 && d.Message.Contains("256") && d.Message.Contains("0..255"));

		// `get r0 db 300` and `put db 300 r0` are checked, while `get r0 d0 300` (external device) is allowed.
		Assert.Contains(Ic10Linter.Lint("get r0 db 300", profile: Ic10ChipProfile.Ic08, includeBudgetChecks: false), d => d.Severity == Ic10DiagnosticSeverity.Error);
		Assert.Contains(Ic10Linter.Lint("put db 300 r0", profile: Ic10ChipProfile.Ic08, includeBudgetChecks: false), d => d.Severity == Ic10DiagnosticSeverity.Error);
		Assert.DoesNotContain(Ic10Linter.Lint("get r0 d0 300", profile: Ic10ChipProfile.Ic08, includeBudgetChecks: false), d => d.Severity == Ic10DiagnosticSeverity.Error);
		Assert.DoesNotContain(Ic10Linter.Lint("get r0 db 1024", profile: Ic10ChipProfile.Ic2S, includeBudgetChecks: false), d => d.Severity == Ic10DiagnosticSeverity.Error);
	}

	[Fact]
	public void Compiler_OptimisesHeavilyCommentedRawSourceAbove32KB() {
		// > 40 KB of comments followed by a foldable 4-line program must still run full optimisation.
		string commentBlock = string.Join("\n", System.Linq.Enumerable.Repeat("# " + new string('x', 80), 520));
		string src = commentBlock + "\nmove r0 2\nadd r1 r0 3\ns d0 Setting r1\nyield";
		Assert.True(src.Length > 32768);

		Ic10CompileResult res = Ic10Compiler.Compile(src, "BigCommented", minify: true, aggressive: true, targetMaxLines: 1024, targetStackSize: 1024, targetOpsPerTick: 128);
		Assert.True(res.Success);
		Assert.Contains("s d0 Setting 5", res.Code);
		Assert.Equal(2, res.LineCount);
	}

	[Fact]
	public void OutlineRepeatedBlocks_SkipsOnHighRomBaseClockChipWithHeadroom() {
		string block = "l r0 d0 Setting\nadd r0 r0 1\nmul r0 r0 2\ns d1 Setting r0\nyield";
		string src = string.Join("\n",
			"main:",
			block,
			"s d2 Setting 10",
			block,
			"s d2 Setting 20",
			block,
			"j main"
		);

		// IC20 (1024L, 128 ops/tick) has huge ROM headroom -> skip `jal`/`j ra` outlining to preserve tick budget.
		Ic10CompileResult ic20 = Ic10Compiler.Compile(src, "OutlineIc20", minify: true, aggressive: true, targetMaxLines: 1024, targetStackSize: 1024, targetOpsPerTick: 128);
		Assert.True(ic20.Success);
		Assert.DoesNotContain("jal", ic20.Code);

		// IC2S (1024L, 256 ops/tick) has double clock speed -> outlining runs normally.
		Ic10CompileResult ic2s = Ic10Compiler.Compile(src, "OutlineIc2S", minify: true, aggressive: true, targetMaxLines: 1024, targetStackSize: 2048, targetOpsPerTick: 256);
		Assert.True(ic2s.Success);
		Assert.Contains("jal", ic2s.Code);
	}

	[Fact]
	public void EstimateMaxOpsBetweenYields_ComputesWorstCaseTickPath() {
		List<string> longTick = new(152);
		for (int i = 0; i < 150; i++) {
			longTick.Add($"push {i}");
		}
		longTick.Add("yield");
		Ic10CompileResult resLong = Ic10Compiler.Compile(string.Join("\n", longTick), "LongTick", minify: false);
		Assert.True(resLong.Success);
		Assert.Equal(151, resLong.EstimatedMaxOpsPerTick);

		// Splitting with a mid-loop `yield` cuts the worst-case single-tick segment in half.
		longTick.Insert(75, "yield");
		Ic10CompileResult resSplit = Ic10Compiler.Compile(string.Join("\n", longTick), "SplitTick", minify: false);
		Assert.True(resSplit.Success);
		Assert.Equal(76, resSplit.EstimatedMaxOpsPerTick);
	}

	[Fact]
	public void Compiler_PreservesShiftedRangeCheckAndFoldsSoundTwoInstructionIdentities() {
		// Regression test for removed unsound e-graph superoptimiser:
		// a shifted range check (150 < r0 + 25 < 160 -> 125 < r0 < 135) must NEVER collapse to 0.
		string rangeSrc = string.Join("\n",
			"l r0 d0 Setting",
			"add r1 r0 25",
			"sgt r2 r1 150",
			"slt r3 r1 160",
			"and r0 r2 r3",
			"s d1 Setting r0",
			"yield"
		);
		Ic10CompileResult rangeOpt = Ic10Compiler.Compile(rangeSrc, "ShiftedRange", minify: true, profile: Ic10ChipProfile.Vanilla);
		Assert.True(rangeOpt.Success);
		AssertVmEquivalent(rangeSrc, rangeOpt.Code, ticks: 1, (_, vm) => vm.SetDevice("d0", "Setting", 130.0));
		AssertVmEquivalent(rangeSrc, rangeOpt.Code, ticks: 1, (_, vm) => vm.SetDevice("d0", "Setting", 100.0));

		// Sound identities folded in Ic10PeepholePasses:
		string idSrc = string.Join("\n",
			"l r0 d0 Setting",
			"abs r1 r0",
			"abs r2 r1",
			"min r3 r2 r2",
			"seqz r4 r3",
			"seqz r5 r4",
			"select r6 r5 10 20",
			"sub r7 0 r6",
			"sub r8 0 r7",
			"s d1 Setting r8",
			"yield"
		);
		Ic10CompileResult idOpt = Ic10Compiler.Compile(idSrc, "Identities", minify: true, profile: Ic10ChipProfile.Vanilla);
		Assert.True(idOpt.Success);
		Assert.True(idOpt.LineCount <= 5, $"Expected sound identities to collapse, got:\n{idOpt.Code}");
		AssertVmEquivalent(idSrc, idOpt.Code, ticks: 1, (_, vm) => vm.SetDevice("d0", "Setting", -7.5));
		AssertVmEquivalent(idSrc, idOpt.Code, ticks: 1, (_, vm) => vm.SetDevice("d0", "Setting", 0.0));
	}

	[Fact]
	public void SyntaxHighlighter_MatchesIsaDevicePinRange() {
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("d0"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("d5"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("db"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("d0:0"));
		Assert.True(Ic10SyntaxHighlighter.IsRegisterOrDevice("dr0:1"));
		Assert.False(Ic10SyntaxHighlighter.IsRegisterOrDevice("d6"));
		Assert.False(Ic10SyntaxHighlighter.IsRegisterOrDevice("d15"));
	}


	private static void AssertVmEquivalent(
		string unminifiedCode,
		string optimisedCode,
		int ticks,
		Action<int, Ic10ReferenceVm> beforeTick = null) {

		Ic10ReferenceVm vmOrig = new();
		vmOrig.Load(unminifiedCode);
		vmOrig.RunTicks(ticks, beforeTick);

		Ic10ReferenceVm vmOpt = new();
		vmOpt.Load(optimisedCode);
		vmOpt.RunTicks(ticks, beforeTick);

		Assert.Equal(vmOrig.WriteTrace.Count, vmOpt.WriteTrace.Count);
		for (int i = 0; i < vmOrig.WriteTrace.Count; i++) {
			var a = vmOrig.WriteTrace[i];
			var b = vmOpt.WriteTrace[i];
			Assert.Equal(a.Device, b.Device);
			Assert.Equal(a.Property, b.Property);
			if (double.IsNaN(a.Value)) {
				Assert.True(double.IsNaN(b.Value));
			} else {
				Assert.Equal(a.Value, b.Value, precision: 12);
			}
		}
	}
}
