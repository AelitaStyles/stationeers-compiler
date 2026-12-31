// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stationeers.Compiler;

/// <summary>
/// Backend register optimisation over <see cref="Ic10Program"/>:
/// Sethi-Ullman pure-block scheduling, interference-graph move coalescing, Chaitin-Briggs graph
/// colouring with 2-byte <c>r0..r9</c> + <c>ra</c>/<c>sp</c> register hijacking, and
/// large-constant (<c>HASH</c>) register pooling.
/// Automatically bypassed when indirect register addressing (<c>rr*</c>) is present.
/// </summary>
internal static class Ic10RegisterAllocator {
	/// <summary>Runs move coalescing and 2-byte packing (fast mode for live preview).</summary>
	public static bool Run(Ic10Program program) {
		if (program.HasIndirectRegisters || program.Instructions.Count == 0) {
			return false;
		}

		bool changed = false;
		changed |= CoalesceMoves(program);
		changed |= PackHotRegisters(program);
		return changed;
	}

	/// <summary>
	/// Runs the full export backend: Sethi-Ullman pure-block scheduling, Chaitin-Briggs graph
	/// colouring (allocating idle <c>ra</c>/<c>sp</c> 2-byte registers before 3-byte <c>r10..r15</c>),
	/// and large-constant (<c>HASH</c>) register pooling.
	/// </summary>
	public static bool RunAggressiveBackend(Ic10Program program, int targetMaxLines = 128) {
		if (program.HasIndirectRegisters || program.HasDynamicJumps || program.Instructions.Count == 0) {
			return false;
		}

		bool changed = false;
		changed |= SchedulePureBlocks(program);
		while (CoalesceMoves(program)) {
			changed = true;
		}
		changed |= ColourWithChaitinBriggs(program);
		changed |= HoistLargeConstants(program, targetMaxLines);
		return changed;
	}

	/// <summary>
	/// Reorders independent adjacent pure instructions inside straight-line spans to minimise
	/// live-range overlaps (Sethi-Ullman / Ershov sink-towards-use heuristic).
	/// </summary>
	public static bool SchedulePureBlocks(Ic10Program program) {
		if (program.HasDynamicJumps) return false;
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 3) return false;

		bool changed = false;
		for (int i = 0; i + 2 < insns.Count; i++) {
			if (CanSinkFirstCloserToConsumer(insns[i], insns[i + 1], insns[i + 2])) {
				(insns[i], insns[i + 1]) = (insns[i + 1], insns[i]);
				changed = true;
			}
		}
		return changed;
	}

	private static bool CanSinkFirstCloserToConsumer(Ic10Instruction a, Ic10Instruction b, Ic10Instruction c) {
		if (c.IsLabel || !AreIndependentPurePair(a, b)) return false;
		uint cRead = c.GetReadMask();
		return (a.GetWriteMask() & cRead) != 0u && (b.GetWriteMask() & cRead) == 0u;
	}

	private static bool AreIndependentPurePair(Ic10Instruction a, Ic10Instruction b) {
		if (a.IsLabel || b.IsLabel || a.Keep || b.Keep) return false;
		if (!Ic10Isa.IsPure(a.Opcode) || !Ic10Isa.IsPure(b.Opcode)) return false;
		uint aWrite = a.GetWriteMask();
		uint bWrite = b.GetWriteMask();
		return (aWrite & b.GetReadMask()) == 0u
			&& (bWrite & a.GetReadMask()) == 0u
			&& (aWrite & bWrite) == 0u;
	}

	/// <summary>
	/// Coalesces non-interfering <c>move rD rS</c> register pairs across the program and removes
	/// the resulting redundant self-moves, contracting the interference graph in-place so multiple
	/// independent moves coalesce per liveness pass.
	/// </summary>
	public static bool CoalesceMoves(Ic10Program program) {
		if (program.HasDynamicJumps) return false;
		List<Ic10Instruction> insns = program.Instructions;
		ushort pinnedMask = CollectPinnedMask(insns);
		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		ushort[] interference = BuildInterferenceGraph(insns, liveness);

		bool changed = false;
		int i = 0;
		while (i < insns.Count) {
			if (TryCoalesceMoveAt(insns, i, pinnedMask, interference)) {
				changed = true;
			} else {
				i++;
			}
		}
		return changed;
	}

	private static bool TryCoalesceMoveAt(List<Ic10Instruction> insns, int index, ushort pinnedMask, ushort[] interference) {
		if (!TryReadPlainRegisterMove(insns[index], out int d, out int s)) return false;
		if (d == s) {
			insns.RemoveAt(index);
			return true;
		}
		if (((pinnedMask >> d) & 1) != 0 || ((pinnedMask >> s) & 1) != 0) return false;
		if (((interference[d] >> s) & 1) != 0) return false;

		MergeInterferenceNodes(interference, d, s);
		ReplaceRegister(insns, d, s);
		insns.RemoveAt(index);
		return true;
	}

	private static void MergeInterferenceNodes(ushort[] graph, int fromReg, int intoReg) {
		ushort merged = (ushort)((graph[intoReg] | graph[fromReg]) & ~(1 << intoReg) & ~(1 << fromReg));
		graph[intoReg] = merged;
		graph[fromReg] = 0;
		ushort fromBit = (ushort)(1 << fromReg);
		ushort intoBit = (ushort)(1 << intoReg);
		for (int k = 0; k < 16; k++) {
			if ((graph[k] & fromBit) != 0) {
				graph[k] = (ushort)((graph[k] & ~fromBit) | (k != intoReg ? intoBit : 0));
			}
		}
	}

	private static bool TryReadPlainRegisterMove(Ic10Instruction insn, out int dstReg, out int srcReg) {
		dstReg = -1;
		srcReg = -1;
		if (insn.IsLabel || insn.Keep || insn.Opcode != "move" || insn.Args.Count != 2) return false;
		Ic10Operand dst = insn.Args[0];
		Ic10Operand src = insn.Args[1];
		if (!dst.IsRegister0To15 || !src.IsRegister0To15) return false;
		if (!string.IsNullOrEmpty(dst.Suffix) || !string.IsNullOrEmpty(src.Suffix)) return false;
		dstReg = dst.RegisterIndex;
		srcReg = src.RegisterIndex;
		return true;
	}

	/// <summary>
	/// Chaitin-Briggs interference-graph colouring over <c>r0..r15</c>, prioritising 2-byte registers
	/// (<c>r0..r9</c>, plus idle <c>ra</c> when no calls exist and idle <c>sp</c> when no stack ops exist)
	/// before 3-byte <c>r10..r15</c>.
	/// </summary>
	public static bool ColourWithChaitinBriggs(Ic10Program program) {
		if (program.HasDynamicJumps) return false;
		List<Ic10Instruction> insns = program.Instructions;
		ushort pinnedMask = CollectPinnedMask(insns);
		int[] refCounts = CountRegisterRefs(insns);

		List<int> active = CollectActiveRegistersByHotness(refCounts, pinnedMask);
		if (active.Count == 0) return false;

		ushort[] graph = BuildInterferenceGraph(insns, Ic10Cfg.ComputeLiveness(program));
		List<int> palette = BuildColourPalette(!UsesCallsOrRa(insns), !UsesStackOrSp(insns));
		if (!TryAssignGreedyColours(active, pinnedMask, graph, palette, out int[] colour)) return false;
		if (!ImprovesRegisterByteCount(refCounts, colour)) return false;

		return ApplyRegisterRemap(insns, colour);
	}

	private static List<int> BuildColourPalette(bool canHijackRa, bool canHijackSp) {
		List<int> palette = new(18);
		for (int r = 0; r <= 9; r++) palette.Add(r);
		if (canHijackRa) palette.Add(Ic10Isa.RegRa);
		if (canHijackSp) palette.Add(Ic10Isa.RegSp);
		for (int r = 10; r <= 15; r++) palette.Add(r);
		return palette;
	}

	private static List<int> CollectActiveRegistersByHotness(int[] refCounts, ushort pinnedMask) {
		List<int> active = new(16);
		for (int r = 0; r < 16; r++) {
			if (refCounts[r] > 0 && ((pinnedMask >> r) & 1) == 0) {
				active.Add(r);
			}
		}
		active.Sort((a, b) => {
			int cmp = refCounts[b].CompareTo(refCounts[a]);
			return cmp != 0 ? cmp : a.CompareTo(b);
		});
		return active;
	}

	private static bool TryAssignGreedyColours(
		List<int> active,
		ushort pinnedMask,
		ushort[] graph,
		List<int> palette,
		out int[] colour
	) {
		colour = new int[16];
		for (int r = 0; r < 16; r++) {
			colour[r] = ((pinnedMask >> r) & 1) != 0 ? r : -1;
		}

		for (int i = 0; i < active.Count; i++) {
			int reg = active[i];
			uint forbidden = CollectForbiddenColours(reg, graph, colour);
			int chosen = PickFirstAllowedColour(palette, forbidden);
			if (chosen < 0) return false;
			colour[reg] = chosen;
		}
		return true;
	}

	private static uint CollectForbiddenColours(int reg, ushort[] graph, int[] colour) {
		uint forbidden = 0u;
		for (int other = 0; other < 16; other++) {
			if (other != reg && ((graph[reg] >> other) & 1) != 0 && colour[other] >= 0) {
				forbidden |= 1u << colour[other];
			}
		}
		return forbidden;
	}

	private static int PickFirstAllowedColour(List<int> palette, uint forbidden) {
		for (int p = 0; p < palette.Count; p++) {
			if ((forbidden & (1u << palette[p])) == 0u) return palette[p];
		}
		return -1;
	}

	private static bool ImprovesRegisterByteCount(int[] refCounts, int[] colour) {
		int beforeBytes = 0;
		int afterBytes = 0;
		for (int r = 0; r < 16; r++) {
			if (refCounts[r] == 0) continue;
			beforeBytes += refCounts[r] * RegisterTokenLength(r);
			afterBytes += refCounts[r] * RegisterTokenLength(colour[r]);
		}
		return afterBytes < beforeBytes;
	}

	/// <summary>
	/// Hoists repeated long numeric literals (&gt;= 7 bytes, &gt;= 3 uses, such as folded <c>HASH(...)</c>)
	/// into a completely unused 2-byte register initialised once at startup when net bytes strictly drop.
	/// </summary>
	public static bool HoistLargeConstants(Ic10Program program, int targetMaxLines = 128) {
		if (program.HasDynamicJumps) return false;
		List<Ic10Instruction> insns = program.Instructions;
		int realLines = Ic10Cfg.CountRealInstructions(insns);
		int lineCeiling = targetMaxLines > 0 ? Math.Min(targetMaxLines, Ic10Compiler.MaxOptimisedLines) : 128;
		if (realLines < 4 || realLines >= lineCeiling || realLines >= Ic10Compiler.MaxOptimisedLines - 2) return false;

		int poolReg = FindFirstFreeTwoByteRegister(insns);
		if (poolReg < 0) return false;

		Dictionary<long, (double Val, string Formatted, int Count)> longConsts = CountLongConstants(insns);
		if (!TrySelectBestPooledConstant(longConsts, out long bestBits, out double bestVal)) return false;

		ReplacePooledConstant(insns, bestBits, poolReg);
		insns.Insert(0, new Ic10Instruction {
			Opcode = "move",
			Args = new List<Ic10Operand> { Ic10Operand.FromRegister(poolReg), Ic10Operand.FromNumber(bestVal) },
			Origin = insns[0].Origin
		});
		return true;
	}

	private static int FindFirstFreeTwoByteRegister(List<Ic10Instruction> insns) {
		uint usedRegs = 0u;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) {
				usedRegs |= insns[i].GetReadMask() | insns[i].GetWriteMask();
			}
		}
		for (int r = 0; r <= 9; r++) {
			if ((usedRegs & (1u << r)) == 0u) return r;
		}
		if (!UsesCallsOrRa(insns) && (usedRegs & (1u << Ic10Isa.RegRa)) == 0u) {
			return Ic10Isa.RegRa;
		}
		return -1;
	}

	private static Dictionary<long, (double Val, string Formatted, int Count)> CountLongConstants(List<Ic10Instruction> insns) {
		Dictionary<long, (double Val, string Formatted, int Count)> longConsts = new();
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (!IsPoolEligibleInsn(insn)) continue;
			AccumulateInstructionLongConstants(insn, longConsts);
		}
		return longConsts;
	}

	private static bool IsPoolEligibleInsn(Ic10Instruction insn) =>
		!insn.IsLabel && !insn.Keep && insn.Opcode != "define" && insn.Opcode != "alias";

	private static void AccumulateInstructionLongConstants(
		Ic10Instruction insn,
		Dictionary<long, (double Val, string Formatted, int Count)> longConsts
	) {
		int startArg = Ic10Isa.WritesFirstArg(insn.Opcode) ? 1 : 0;
		int endArg = Ic10Isa.IsBranchOrJump(insn.Opcode) ? insn.Args.Count - 1 : insn.Args.Count;
		for (int a = startArg; a < endArg; a++) {
			Ic10Operand op = insn.Args[a];
			if (!op.IsNumber || double.IsNaN(op.NumberValue) || double.IsInfinity(op.NumberValue)) continue;
			string fmt = Ic10CodeGen.FormatShortestNumber(op.NumberValue, op.Text);
			if (fmt.Length < 7) continue;

			long bits = BitConverter.DoubleToInt64Bits(op.NumberValue);
			longConsts[bits] = longConsts.TryGetValue(bits, out var entry)
				? (entry.Val, entry.Formatted, entry.Count + 1)
				: (op.NumberValue, fmt, 1);
		}
	}

	private static bool TrySelectBestPooledConstant(
		Dictionary<long, (double Val, string Formatted, int Count)> longConsts,
		out long bestBits,
		out double bestVal
	) {
		bestBits = 0;
		bestVal = 0.0;
		int bestSavings = 0;
		foreach (var kvp in longConsts) {
			int count = kvp.Value.Count;
			if (count < 3) continue;
			int len = kvp.Value.Formatted.Length;
			int savings = count * (len - 2) - (len + 9);
			if (savings > bestSavings) {
				bestSavings = savings;
				bestBits = kvp.Key;
				bestVal = kvp.Value.Val;
			}
		}
		return bestSavings > 0;
	}

	private static void ReplacePooledConstant(List<Ic10Instruction> insns, long bestBits, int poolReg) {
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (!IsPoolEligibleInsn(insn)) continue;
			int startArg = Ic10Isa.WritesFirstArg(insn.Opcode) ? 1 : 0;
			int endArg = Ic10Isa.IsBranchOrJump(insn.Opcode) ? insn.Args.Count - 1 : insn.Args.Count;
			for (int a = startArg; a < endArg; a++) {
				if (insn.Args[a].IsNumber && BitConverter.DoubleToInt64Bits(insn.Args[a].NumberValue) == bestBits) {
					insn.Args[a] = Ic10Operand.FromRegister(poolReg);
				}
			}
		}
	}

	/// <summary>
	/// Bijectively remaps unpinned <c>r0..r15</c> registers by descending reference frequency so the
	/// hottest registers occupy 2-byte names (<c>r0..r9</c>) instead of 3-byte names (<c>r10..r15</c>).
	/// </summary>
	public static bool PackHotRegisters(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		ushort pinnedMask = CollectPinnedMask(insns);
		int[] counts = CountRegisterRefs(insns);

		List<int> unpinnedSlots = CollectUnpinnedSlots(pinnedMask);
		List<int> byHotness = new(unpinnedSlots);
		byHotness.Sort((a, b) => {
			int cmp = counts[b].CompareTo(counts[a]);
			return cmp != 0 ? cmp : a.CompareTo(b);
		});

		if (!TryBuildProfitableHotRemap(unpinnedSlots, byHotness, counts, out int[] remap)) {
			return false;
		}
		return ApplyRegisterRemap(insns, remap);
	}

	private static List<int> CollectUnpinnedSlots(ushort pinnedMask) {
		List<int> unpinned = new(16);
		for (int r = 0; r < 16; r++) {
			if (((pinnedMask >> r) & 1) == 0) unpinned.Add(r);
		}
		return unpinned;
	}

	private static bool TryBuildProfitableHotRemap(List<int> unpinnedSlots, List<int> byHotness, int[] counts, out int[] remap) {
		remap = new int[16];
		for (int r = 0; r < 16; r++) remap[r] = r;

		int beforeThreeByteRefs = 0;
		int afterThreeByteRefs = 0;
		for (int i = 0; i < byHotness.Count; i++) {
			int oldReg = byHotness[i];
			int newReg = unpinnedSlots[i];
			remap[oldReg] = newReg;
			if (oldReg >= 10) beforeThreeByteRefs += counts[oldReg];
			if (newReg >= 10) afterThreeByteRefs += counts[oldReg];
		}
		return afterThreeByteRefs < beforeThreeByteRefs;
	}

	private static bool ApplyRegisterRemap(List<Ic10Instruction> insns, int[] remap) {
		bool changed = false;
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			for (int a = 0; a < insn.Args.Count; a++) {
				Ic10Operand op = insn.Args[a];
				if (!op.IsRegister0To15) continue;
				int mapped = remap[op.RegisterIndex];
				if (mapped >= 0 && mapped != op.RegisterIndex) {
					op.RegisterIndex = mapped;
					op.Text = Ic10Isa.FormatRegisterName(mapped);
					changed = true;
				}
			}
		}
		return changed;
	}

	/// <summary>Counts total operand references for each register <c>r0..r15</c>.</summary>
	private static int[] CountRegisterRefs(List<Ic10Instruction> insns) {
		int[] counts = new int[16];
		for (int i = 0; i < insns.Count; i++) {
			if (insns[i].IsLabel) continue;
			for (int a = 0; a < insns[i].Args.Count; a++) {
				if (insns[i].Args[a].IsRegister0To15) {
					counts[insns[i].Args[a].RegisterIndex]++;
				}
			}
		}
		return counts;
	}

	/// <summary>Returns <c>true</c> if the program executes any call instruction or directly touches <c>ra</c>.</summary>
	private static bool UsesCallsOrRa(List<Ic10Instruction> insns) {
		const uint raMask = 1u << Ic10Isa.RegRa;
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			if (Ic10Isa.IsCall(insn.Opcode)) return true;
			if ((insn.GetReadMask() & raMask) != 0u || (insn.GetWriteMask() & raMask) != 0u) return true;
		}
		return false;
	}

	/// <summary>Returns <c>true</c> if the program executes any stack instruction or directly touches <c>sp</c>.</summary>
	private static bool UsesStackOrSp(List<Ic10Instruction> insns) {
		const uint spMask = 1u << Ic10Isa.RegSp;
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			string op = insn.Opcode;
			if (op == "push" || op == "pop" || op == "peek" || op == "clr") return true;
			if ((insn.GetReadMask() & spMask) != 0u || (insn.GetWriteMask() & spMask) != 0u) return true;
		}
		return false;
	}

	/// <summary>Returns the encoded UTF-8 byte length of a register name (<c>2</c> for <c>r0..r9/ra/sp</c>, <c>3</c> for <c>r10..r15</c>).</summary>
	private static int RegisterTokenLength(int regIdx) =>
		(regIdx <= 9 || regIdx == Ic10Isa.RegSp || regIdx == Ic10Isa.RegRa) ? 2 : 3;

	/// <summary>Returns a bitmask of registers touched by <c># KEEP</c> or indirect-suffix instructions.</summary>
	private static ushort CollectPinnedMask(List<Ic10Instruction> insns) {
		ushort mask = 0;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].Keep || insns[i].IsLabel) continue;
			for (int a = 0; a < insns[i].Args.Count; a++) {
				if (insns[i].Args[a].IsRegister0To15) {
					mask |= (ushort)(1 << insns[i].Args[a].RegisterIndex);
				}
			}
		}
		return mask;
	}

	/// <summary>Builds the 16-register interference adjacency bitmask from instruction liveness.</summary>
	private static ushort[] BuildInterferenceGraph(List<Ic10Instruction> insns, Ic10Cfg.LivenessInfo liveness) {
		ushort[] graph = new ushort[16];
		AddClique(graph, (ushort)(liveness.LiveIn[0] & 0xFFFFu));

		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) {
				AddInstructionInterference(graph, insns[i], liveness.LiveOut[i]);
			}
		}
		return graph;
	}

	private static void AddInstructionInterference(ushort[] graph, Ic10Instruction insn, uint liveOutMask) {
		ushort def = (ushort)(insn.GetWriteMask() & 0xFFFFu);
		ushort liveOut = (ushort)(liveOutMask & 0xFFFFu);
		if (def == 0 || liveOut == 0) return;

		int moveSrc = (insn.Opcode == "move" && insn.Args.Count == 2 && insn.Args[1].IsRegister0To15)
			? insn.Args[1].RegisterIndex
			: -1;

		for (int d = 0; d < 16; d++) {
			if (((def >> d) & 1) == 0) continue;
			AddDefLiveOutEdges(graph, d, moveSrc, liveOut);
		}
	}

	private static void AddDefLiveOutEdges(ushort[] graph, int defReg, int moveSrc, ushort liveOut) {
		for (int k = 0; k < 16; k++) {
			if (k == defReg || k == moveSrc || ((liveOut >> k) & 1) == 0) continue;
			graph[defReg] |= (ushort)(1 << k);
			graph[k] |= (ushort)(1 << defReg);
		}
	}

	/// <summary>Marks every pair of registers in <paramref name="mask"/> as mutually interfering.</summary>
	private static void AddClique(ushort[] graph, ushort mask) {
		for (int a = 0; a < 16; a++) {
			if (((mask >> a) & 1) == 0) continue;
			for (int b = a + 1; b < 16; b++) {
				if (((mask >> b) & 1) == 0) continue;
				graph[a] |= (ushort)(1 << b);
				graph[b] |= (ushort)(1 << a);
			}
		}
	}

	/// <summary>Rewrites all occurrences of register <paramref name="fromReg"/> to <paramref name="toReg"/>.</summary>
	private static void ReplaceRegister(List<Ic10Instruction> insns, int fromReg, int toReg) {
		string toText = Ic10Isa.FormatRegisterName(toReg);
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			for (int a = 0; a < insn.Args.Count; a++) {
				Ic10Operand op = insn.Args[a];
				if (op.IsRegister0To15 && op.RegisterIndex == fromReg) {
					op.RegisterIndex = toReg;
					op.Text = toText;
				}
			}
		}
	}
}
