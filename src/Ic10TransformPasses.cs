// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stationeers.Compiler;

/// <summary>
/// High-level CFG transformations for <see cref="Ic10Program"/>:
/// loop rotation (while-to-do-while inversion), bounded constant-trip loop unrolling,
/// leaf subroutine specialisation (partial evaluation), and bounds-safe <c>poke</c> switch-to-stack-LUT lowering.
/// </summary>
internal static class Ic10TransformPasses {
	private static readonly HashSet<string> StackOps = new(StringComparer.Ordinal) {
		"push", "pop", "peek", "poke", "get", "put", "getd", "putd", "clr", "clrd"
	};

	private static int _labelCounter;

	/// <summary>Runs all high-level loop/call/switch transforms once. Returns <c>true</c> if IR changed.</summary>
	public static bool Run(Ic10Program program, int targetMaxLines = 128, int targetStackSize = 512) {
		if (program.HasDynamicJumps || program.HasIndirectRegisters || program.Instructions.Count == 0) {
			return false;
		}

		bool changed = false;
		changed |= RotateLoops(program);
		changed |= UnrollSmallCountedLoops(program, targetMaxLines);
		changed |= SpecialiseConstantCalls(program);
		changed |= LowerSwitchesToPokeLut(program, targetStackSize);
		return changed;
	}

	/// <summary>
	/// Rotates simple single-block while-loops (<c>loop: bCOND exit; body; j loop; exit:</c>) into
	/// guarded do-while loops (<c>bCOND exit; bodyLbl: body; bINVCOND bodyLbl; exit:</c>),
	/// removing the unconditional <c>j</c> inside the hot loop.
	/// </summary>
	public static bool RotateLoops(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> refCounts = Ic10Cfg.CountLabelReferences(insns);

		for (int i = 0; i + 3 < insns.Count; i++) {
			if (TryRotateLoopAt(insns, i, refCounts)) {
				return true;
			}
		}
		return false;
	}

	private static bool TryRotateLoopAt(List<Ic10Instruction> insns, int i, Dictionary<string, int> refCounts) {
		if (!IsSingleRefLabel(insns[i], refCounts, out string loopLbl)) return false;

		Ic10Instruction headerBr = insns[i + 1];
		if (!TryGetInvertibleHeaderBranch(headerBr, out string invOp, out string exitLbl)) return false;

		int backJumpIdx = FindStraightLineBackJump(insns, i + 2, loopLbl);
		if (backJumpIdx < i + 3 || !HasImmediateLabel(insns, backJumpIdx + 1, exitLbl)) return false;

		string bodyLbl = "__rot_" + (++_labelCounter).ToString(CultureInfo.InvariantCulture);
		Ic10Instruction guardBr = headerBr.Clone();
		Ic10Instruction latchBr = headerBr.Clone();
		latchBr.Opcode = Ic10Isa.RelativeToAbsolute(invOp);
		latchBr.Args[latchBr.Args.Count - 1] = Ic10Operand.FromLabel(bodyLbl);

		insns[i] = guardBr;
		insns[i + 1] = new Ic10Instruction { LabelName = bodyLbl, Origin = insns[i + 2].Origin };
		insns[backJumpIdx] = latchBr;
		return true;
	}

	private static bool IsSingleRefLabel(Ic10Instruction insn, Dictionary<string, int> refCounts, out string labelName) {
		labelName = null;
		if (!insn.IsLabel || insn.Keep) return false;
		if (!refCounts.TryGetValue(insn.LabelName, out int refs) || refs != 1) return false;
		labelName = insn.LabelName;
		return true;
	}

	private static bool TryGetInvertibleHeaderBranch(Ic10Instruction headerBr, out string invOp, out string exitLbl) {
		invOp = null;
		exitLbl = null;
		if (headerBr.IsLabel || headerBr.Keep || Ic10Isa.IsCall(headerBr.Opcode)) return false;
		if (!Ic10Isa.InvertedBranches.TryGetValue(headerBr.Opcode, out invOp)) return false;
		Ic10Operand exitTarget = headerBr.GetBranchTargetOperand();
		if (exitTarget == null || exitTarget.Kind != Ic10OperandKind.LabelRef) return false;
		exitLbl = exitTarget.Text;
		return true;
	}

	private static int FindStraightLineBackJump(List<Ic10Instruction> insns, int startIdx, string loopLbl) {
		for (int k = startIdx; k < insns.Count; k++) {
			Ic10Instruction cur = insns[k];
			if (cur.IsLabel || cur.Keep) return -1;
			if (cur.Opcode == "j" && cur.Args.Count == 1 && cur.Args[0].Kind == Ic10OperandKind.LabelRef
				&& string.Equals(cur.Args[0].Text, loopLbl, StringComparison.Ordinal)) {
				return k;
			}
			if (Ic10Isa.IsBranchOrJump(cur.Opcode) || cur.Opcode == "hcf") return -1;
		}
		return -1;
	}

	private static bool HasImmediateLabel(List<Ic10Instruction> insns, int startIdx, string labelName) {
		for (int k = startIdx; k < insns.Count && insns[k].IsLabel; k++) {
			if (string.Equals(insns[k].LabelName, labelName, StringComparison.Ordinal)) {
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// Unrolls small constant-trip counted do-while loops (<c>move rI start; loop: body; add rI rI step; b* rI end loop</c>)
	/// when trip count is 1..6 and total unrolled instructions &lt;= 24, exposing the body to constant folding.
	/// </summary>
	public static bool UnrollSmallCountedLoops(Ic10Program program, int targetMaxLines = 128) {
		List<Ic10Instruction> insns = program.Instructions;
		int effectiveMaxLines = targetMaxLines > 0 ? targetMaxLines : 128;
		int currentRealLines = CountRealInstructions(insns);
		Dictionary<string, int> refCounts = Ic10Cfg.CountLabelReferences(insns);

		for (int i = 1; i + 3 < insns.Count; i++) {
			if (TryUnrollCountedLoopAt(insns, i, refCounts, currentRealLines, effectiveMaxLines)) {
				return true;
			}
		}
		return false;
	}

	private static int CountRealInstructions(List<Ic10Instruction> insns) {
		int count = 0;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) count++;
		}
		return count;
	}

	private static bool TryUnrollCountedLoopAt(
		List<Ic10Instruction> insns,
		int i,
		Dictionary<string, int> refCounts,
		int currentRealLines,
		int effectiveMaxLines
	) {
		if (!IsSingleRefLabel(insns[i], refCounts, out string loopLbl)) return false;
		if (!TryReadConstantInit(insns[i - 1], out int indReg, out double startVal)) return false;

		int latchIdx = FindLoopLatchBranch(insns, i, loopLbl);
		if (latchIdx < i + 2) return false;
		if (!TryReadInductionStep(insns[latchIdx - 1], indReg, out double step)) return false;

		int bodyLen = (latchIdx - 1) - (i + 1);
		if (bodyLen <= 0 || bodyLen > 4 || RangeWritesRegister(insns, i + 1, latchIdx - 1, indReg)) return false;
		if (!TryEvaluateUnrollTripCount(insns[latchIdx], indReg, startVal, step, bodyLen, currentRealLines, effectiveMaxLines, out int tripCount)) {
			return false;
		}

		ApplyLoopUnroll(insns, i, latchIdx, bodyLen, tripCount);
		return true;
	}

	private static bool TryReadConstantInit(Ic10Instruction init, out int indReg, out double startVal) {
		indReg = -1;
		startVal = 0.0;
		if (!IsConstRegMove(init)) return false;
		double v = init.Args[1].NumberValue;
		if (double.IsNaN(v) || double.IsInfinity(v)) return false;
		indReg = init.Args[0].RegisterIndex;
		startVal = v;
		return true;
	}

	private static int FindLoopLatchBranch(List<Ic10Instruction> insns, int labelIdx, string loopLbl) {
		for (int k = labelIdx + 1; k < insns.Count && k <= labelIdx + 7; k++) {
			Ic10Instruction cur = insns[k];
			if (cur.IsLabel || cur.Keep) return -1;
			if (Ic10Isa.IsConditionalBranch(cur.Opcode) && !Ic10Isa.IsCall(cur.Opcode)) {
				return IsBranchTargetingLabel(cur, loopLbl) ? k : -1;
			}
			if (Ic10Isa.IsBranchOrJump(cur.Opcode) || cur.Opcode == "hcf") return -1;
		}
		return -1;
	}

	private static bool IsBranchTargetingLabel(Ic10Instruction insn, string labelName) {
		Ic10Operand target = insn.GetBranchTargetOperand();
		return target != null && target.Kind == Ic10OperandKind.LabelRef && string.Equals(target.Text, labelName, StringComparison.Ordinal);
	}

	private static bool TryReadInductionStep(Ic10Instruction stepInsn, int indReg, out double step) {
		step = 0.0;
		if (!IsSelfInductionStepOp(stepInsn, indReg)) return false;

		double raw = stepInsn.Opcode == "add" ? stepInsn.Args[2].NumberValue : -stepInsn.Args[2].NumberValue;
		if (Ic10Isa.IsZero(raw) || double.IsNaN(raw) || double.IsInfinity(raw)) return false;
		step = raw;
		return true;
	}

	private static bool IsSelfInductionStepOp(Ic10Instruction insn, int indReg) =>
		(insn.Opcode == "add" || insn.Opcode == "sub")
		&& insn.Args.Count == 3
		&& insn.Args[0].IsRegister0To15 && insn.Args[0].RegisterIndex == indReg
		&& insn.Args[1].IsRegister0To15 && insn.Args[1].RegisterIndex == indReg
		&& insn.Args[2].IsNumber;

	private static bool RangeWritesRegister(List<Ic10Instruction> insns, int startIdx, int endExclusive, int regIndex) {
		uint mask = 1u << regIndex;
		for (int k = startIdx; k < endExclusive; k++) {
			if ((insns[k].GetWriteMask() & mask) != 0u) return true;
		}
		return false;
	}

	private static bool TryEvaluateUnrollTripCount(
		Ic10Instruction latch,
		int indReg,
		double startVal,
		double step,
		int bodyLen,
		int currentRealLines,
		int effectiveMaxLines,
		out int tripCount
	) {
		tripCount = 0;
		if (latch.Args.Count != 3 || !latch.Args[0].IsRegister0To15 || latch.Args[0].RegisterIndex != indReg || !latch.Args[1].IsNumber) {
			return false;
		}
		if (!TryComputeExactTripCount(startVal, step, latch.Opcode, latch.Args[1].NumberValue, out tripCount)) return false;
		if (tripCount < 1 || tripCount > 6 || tripCount * (bodyLen + 1) > 24) return false;
		int addedLines = tripCount * (bodyLen + 1) - (bodyLen + 2);
		return addedLines <= 0 || currentRealLines + addedLines <= effectiveMaxLines;
	}

	private static void ApplyLoopUnroll(List<Ic10Instruction> insns, int labelIdx, int latchIdx, int bodyLen, int tripCount) {
		List<Ic10Instruction> unrolled = new(tripCount * (bodyLen + 1));
		for (int t = 0; t < tripCount; t++) {
			for (int k = labelIdx + 1; k <= latchIdx - 1; k++) {
				unrolled.Add(insns[k].Clone());
			}
		}
		insns.RemoveRange(labelIdx, latchIdx - labelIdx + 1);
		insns.InsertRange(labelIdx, unrolled);
	}

	/// <summary>
	/// Partial evaluation: specialises a <c>jal sub</c> call site when preceded by constant register
	/// setup and folding the specialised copy produces &lt;= 2 instructions.
	/// </summary>
	public static bool SpecialiseConstantCalls(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> labelMap = Ic10Cfg.BuildLabelMap(program);

		for (int i = 1; i < insns.Count; i++) {
			if (TrySpecialiseCallAt(insns, i, labelMap)) {
				return true;
			}
		}
		return false;
	}

	private static bool TrySpecialiseCallAt(List<Ic10Instruction> insns, int i, Dictionary<string, int> labelMap) {
		Ic10Instruction call = insns[i];
		Ic10Instruction prev = insns[i - 1];
		if (!IsModifiableLabelJal(call) || !IsConstRegMove(prev)) return false;
		if (!labelMap.TryGetValue(call.Args[0].Text, out int subIdx)) return false;
		if (!TryExtractSimplePureLeaf(insns, subIdx, out List<Ic10Instruction> body)) return false;

		List<Ic10Instruction> folded = FoldSpecialisedCallTrial(prev, body);
		if (folded.Count == 0 || folded.Count > 2) return false;

		insns.RemoveRange(i - 1, 2);
		insns.InsertRange(i - 1, folded);
		return true;
	}

	private static bool IsModifiableLabelJal(Ic10Instruction insn) =>
		!insn.IsLabel && !insn.Keep && insn.Opcode == "jal" && insn.Args.Count == 1 && insn.Args[0].Kind == Ic10OperandKind.LabelRef;

	private static List<Ic10Instruction> FoldSpecialisedCallTrial(Ic10Instruction prev, List<Ic10Instruction> body) {
		Ic10Program trial = new();
		trial.Instructions.Add(prev.Clone());
		uint writtenMask = prev.GetWriteMask() & Ic10Isa.AllGeneralRegistersMask;
		for (int b = 0; b < body.Count; b++) {
			Ic10Instruction cloned = body[b].Clone();
			writtenMask |= cloned.GetWriteMask() & Ic10Isa.AllGeneralRegistersMask;
			trial.Instructions.Add(cloned);
		}

		Ic10Instruction sentinel = BuildKeepLiveSentinel(writtenMask);
		trial.Instructions.Add(sentinel);
		Ic10DataflowPasses.Run(trial);
		trial.Instructions.Remove(sentinel);
		return trial.Instructions;
	}

	private static Ic10Instruction BuildKeepLiveSentinel(uint writtenMask) {
		List<Ic10Operand> sentinelArgs = new();
		for (int r = 0; r < 16; r++) {
			if ((writtenMask & (1u << r)) != 0u) {
				sentinelArgs.Add(Ic10Operand.FromRegister(r));
			}
		}
		return new Ic10Instruction { Opcode = "__keep_live", Args = sentinelArgs, Keep = true };
	}

	/// <summary>
	/// Lowers dense contiguous integer switch ladders (<c>base..base+K-1</c>, <c>K &gt;= 5</c>) in
	/// originally stack-free scripts into one-time startup <c>poke</c> lookup tables + bounds-guarded
	/// <c>get rD db rAddr</c>, respecting <paramref name="targetStackSize"/> and packing multiple LUTs consecutively.
	/// </summary>
	public static bool LowerSwitchesToPokeLut(Ic10Program program, int targetStackSize = 512) {
		List<Ic10Instruction> insns = program.Instructions;
		int effectiveStackSize = targetStackSize > 0 ? targetStackSize : 512;
		if (insns.Count < 15) return false;
		if (program.CompilerAllocatedStackSlots == 0 && UsesAnyStackOps(insns)) return false;

		int lutBase = program.CompilerAllocatedStackSlots;
		if (lutBase >= effectiveStackSize) return false;

		Dictionary<string, int> labelMap = Ic10Cfg.BuildLabelMap(program);
		Dictionary<string, int> refCounts = Ic10Cfg.CountLabelReferences(insns);

		for (int i = 0; i + 5 < insns.Count; i++) {
			if (TryLowerSwitchAt(program, i, lutBase, effectiveStackSize, labelMap, refCounts)) {
				return true;
			}
		}
		return false;
	}

	private static bool TryLowerSwitchAt(
		Ic10Program program,
		int i,
		int lutBase,
		int effectiveStackSize,
		Dictionary<string, int> labelMap,
		Dictionary<string, int> refCounts
	) {
		List<Ic10Instruction> insns = program.Instructions;
		if (!TryMatchAnyIntegerSwitchBranch(insns[i], out int firstCase, out int selReg, out _)) return false;

		List<double> caseValues = CollectContiguousSwitchValues(insns, i, firstCase, selReg, labelMap, refCounts, out int dstReg, out string endLbl);
		int k = caseValues.Count;
		if (k < 5 || dstReg < 0 || string.IsNullOrEmpty(endLbl) || lutBase + k > effectiveStackSize || selReg == dstReg) {
			return false;
		}

		int scratchReg = FindUnusedGlobalRegister(insns, selReg, dstReg);
		if (scratchReg < 0) return false;

		Ic10SourceLocation origin = insns[i].Origin;
		List<Ic10Instruction> dispatch = BuildSwitchDispatch(firstCase, lutBase, k, selReg, dstReg, scratchReg, endLbl, origin);
		insns.RemoveRange(i, k);
		insns.InsertRange(i, dispatch);

		List<Ic10Instruction> pokes = BuildStartupPokes(lutBase, caseValues, origin);
		insns.InsertRange(0, pokes);
		program.CompilerAllocatedStackSlots = lutBase + k;
		return true;
	}

	private static List<double> CollectContiguousSwitchValues(
		List<Ic10Instruction> insns,
		int startIdx,
		int firstCase,
		int selReg,
		Dictionary<string, int> labelMap,
		Dictionary<string, int> refCounts,
		out int dstReg,
		out string endLbl
	) {
		List<double> values = new();
		dstReg = -1;
		endLbl = null;

		int cur = startIdx;
		int expectedCase = firstCase;
		while (cur < insns.Count && TryMatchNextSwitchCase(insns, cur, expectedCase, selReg, labelMap, refCounts, ref dstReg, ref endLbl, out double cVal)) {
			values.Add(cVal);
			cur++;
			expectedCase++;
		}
		return values;
	}

	private static bool TryMatchNextSwitchCase(
		List<Ic10Instruction> insns,
		int cur,
		int expectedCase,
		int selReg,
		Dictionary<string, int> labelMap,
		Dictionary<string, int> refCounts,
		ref int dstReg,
		ref string endLbl,
		out double constVal
	) {
		constVal = 0.0;
		if (!TryMatchSwitchCaseBranch(insns[cur], expectedCase, out int sReg, out string armLbl) || sReg != selReg) return false;
		if (!IsSingleRefSwitchArm(armLbl, labelMap, refCounts, out int armIdx)) return false;
		if (!TryMatchConstSwitchArm(insns, armIdx, out int dReg, out constVal, out string eLbl)) return false;
		if (!IsConsistentSwitchArm(dReg, eLbl, dstReg, endLbl)) return false;

		dstReg = dReg;
		endLbl = eLbl;
		return true;
	}

	private static bool IsSingleRefSwitchArm(
		string armLbl,
		Dictionary<string, int> labelMap,
		Dictionary<string, int> refCounts,
		out int armIdx
	) {
		armIdx = -1;
		return refCounts.TryGetValue(armLbl, out int armRefs) && armRefs == 1 && labelMap.TryGetValue(armLbl, out armIdx);
	}

	private static bool IsConsistentSwitchArm(int dReg, string eLbl, int dstReg, string endLbl) =>
		(dstReg < 0 || dstReg == dReg) && (endLbl == null || string.Equals(endLbl, eLbl, StringComparison.Ordinal));

	private static int FindUnusedGlobalRegister(List<Ic10Instruction> insns, int selReg, int dstReg) {
		uint usedMask = (1u << selReg) | (1u << dstReg);
		for (int u = 0; u < insns.Count; u++) {
			if (!insns[u].IsLabel) {
				usedMask |= insns[u].GetReadMask() | insns[u].GetWriteMask();
			}
		}
		for (int r = 0; r < 16; r++) {
			if ((usedMask & (1u << r)) == 0u) return r;
		}
		return -1;
	}

	private static List<Ic10Instruction> BuildSwitchDispatch(
		int firstCase,
		int lutBase,
		int count,
		int selReg,
		int dstReg,
		int scratchReg,
		string endLbl,
		Ic10SourceLocation origin
	) {
		string fallthroughLbl = "__swdef_" + (++_labelCounter).ToString(CultureInfo.InvariantCulture);
		List<Ic10Instruction> dispatch = new() {
			new Ic10Instruction { Opcode = "trunc", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(scratchReg), Ic10Operand.FromRegister(selReg) }, Origin = origin },
			new Ic10Instruction { Opcode = "bne", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(scratchReg), Ic10Operand.FromRegister(selReg), Ic10Operand.FromLabel(fallthroughLbl) }, Origin = origin }
		};

		int addrReg = (firstCase == 0 && lutBase == 0) ? selReg : scratchReg;
		if (firstCase != 0) {
			dispatch.Add(new Ic10Instruction { Opcode = "sub", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(scratchReg), Ic10Operand.FromRegister(selReg), Ic10Operand.FromNumber(firstCase) }, Origin = origin });
		}
		dispatch.Add(new Ic10Instruction { Opcode = "bltz", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(addrReg), Ic10Operand.FromLabel(fallthroughLbl) }, Origin = origin });
		dispatch.Add(new Ic10Instruction { Opcode = "bge", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(addrReg), Ic10Operand.FromNumber(count), Ic10Operand.FromLabel(fallthroughLbl) }, Origin = origin });
		if (lutBase != 0) {
			dispatch.Add(new Ic10Instruction { Opcode = "add", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(scratchReg), Ic10Operand.FromRegister(scratchReg), Ic10Operand.FromNumber(lutBase) }, Origin = origin });
		}
		dispatch.Add(new Ic10Instruction { Opcode = "get", Args = new List<Ic10Operand> { Ic10Operand.FromRegister(dstReg), new Ic10Operand { Kind = Ic10OperandKind.Device, Text = "db" }, Ic10Operand.FromRegister(addrReg) }, Origin = origin });
		dispatch.Add(new Ic10Instruction { Opcode = "j", Args = new List<Ic10Operand> { Ic10Operand.FromLabel(endLbl) }, Origin = origin });
		dispatch.Add(new Ic10Instruction { LabelName = fallthroughLbl, Origin = origin });
		return dispatch;
	}

	private static List<Ic10Instruction> BuildStartupPokes(int lutBase, List<double> caseValues, Ic10SourceLocation origin) {
		List<Ic10Instruction> pokes = new(caseValues.Count);
		for (int c = 0; c < caseValues.Count; c++) {
			pokes.Add(new Ic10Instruction {
				Opcode = "poke",
				Args = new List<Ic10Operand> { Ic10Operand.FromNumber(lutBase + c), Ic10Operand.FromNumber(caseValues[c]) },
				Origin = origin
			});
		}
		return pokes;
	}

	/// <summary>Computes the exact constant iteration count of a counted loop, or returns <c>false</c> if non-constant/unbounded.</summary>
	private static bool TryComputeExactTripCount(double start, double step, string cmpOp, double bound, out int trips) {
		trips = 0;
		double cur = start;
		for (int iter = 1; iter <= 8; iter++) {
			cur += step;
			bool cont = cmpOp switch {
				"blt" => cur < bound,
				"ble" => cur <= bound,
				"bgt" => cur > bound,
				"bge" => cur >= bound,
				"bne" => !Ic10Isa.AreNumbersEqual(cur, bound),
				_ => false
			};
			if (!cont) {
				trips = iter;
				return true;
			}
		}
		return false;
	}

	/// <summary>Extracts the body of a short pure leaf subroutine ending in <c>j ra</c> for loop/call specialisation.</summary>
	private static bool TryExtractSimplePureLeaf(List<Ic10Instruction> insns, int subIdx, out List<Ic10Instruction> body) {
		body = null;
		List<Ic10Instruction> list = new();

		for (int i = subIdx + 1; i < insns.Count && list.Count <= 8; i++) {
			Ic10Instruction cur = insns[i];
			if (cur.IsLabel || cur.Keep) return false;
			if (IsReturnJump(cur)) {
				body = list;
				return list.Count > 0;
			}
			if (!Ic10Isa.IsPure(cur.Opcode) || TouchesReturnAddress(cur)) return false;
			list.Add(cur);
		}
		return false;
	}

	private static bool IsReturnJump(Ic10Instruction insn) =>
		insn.Opcode == "j"
		&& insn.Args.Count == 1
		&& insn.Args[0].Kind == Ic10OperandKind.Register
		&& insn.Args[0].RegisterIndex == Ic10Isa.RegRa;

	private static bool TouchesReturnAddress(Ic10Instruction insn) {
		const uint raMask = 1u << Ic10Isa.RegRa;
		return (insn.GetReadMask() & raMask) != 0u || (insn.GetWriteMask() & raMask) != 0u;
	}

	/// <summary>Returns <c>true</c> if any instruction in the program touches the IC10 stack (<c>push</c>/<c>pop</c>/<c>peek</c>/<c>poke</c>/<c>get</c>/<c>put</c>/<c>sp</c>).</summary>
	private static bool UsesAnyStackOps(List<Ic10Instruction> insns) {
		const uint spMask = 1u << Ic10Isa.RegSp;
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			if (StackOps.Contains(insn.Opcode) || (insn.GetReadMask() & spMask) != 0u || (insn.GetWriteMask() & spMask) != 0u) {
				return true;
			}
		}
		return false;
	}

	/// <summary>Matches a <c>beqz</c> or <c>beq</c> switch dispatch branch against any integer constant.</summary>
	private static bool TryMatchAnyIntegerSwitchBranch(Ic10Instruction insn, out int caseVal, out int selReg, out string armLbl) {
		caseVal = 0;
		selReg = -1;
		armLbl = null;
		if (insn.IsLabel || insn.Keep) return false;

		if (insn.Opcode == "beqz" && insn.Args.Count == 2
			&& insn.Args[0].IsRegister0To15 && insn.Args[1].Kind == Ic10OperandKind.LabelRef) {
			selReg = insn.Args[0].RegisterIndex;
			armLbl = insn.Args[1].Text;
			return true;
		}
		if (insn.Opcode == "beq" && insn.Args.Count == 3 && insn.Args[2].Kind == Ic10OperandKind.LabelRef) {
			return TryMatchRegAndSafeInt(insn.Args[0], insn.Args[1], insn.Args[2].Text, out caseVal, out selReg, out armLbl);
		}
		return false;
	}

	private static bool TryMatchRegAndSafeInt(
		Ic10Operand first,
		Ic10Operand second,
		string targetLabel,
		out int caseVal,
		out int selReg,
		out string armLbl
	) {
		if (first.IsRegister0To15 && second.IsNumber && TryGetSafeInt(second.NumberValue, out caseVal)) {
			selReg = first.RegisterIndex;
			armLbl = targetLabel;
			return true;
		}
		if (second.IsRegister0To15 && first.IsNumber && TryGetSafeInt(first.NumberValue, out caseVal)) {
			selReg = second.RegisterIndex;
			armLbl = targetLabel;
			return true;
		}
		caseVal = 0;
		selReg = -1;
		armLbl = null;
		return false;
	}

	private static bool TryGetSafeInt(double val, out int intVal) {
		if (!double.IsNaN(val) && !double.IsInfinity(val)
			&& Ic10Isa.AreNumbersEqual(Math.Truncate(val), val)
			&& val >= -1000000.0 && val <= 1000000.0) {
			intVal = (int)val;
			return true;
		}
		intVal = 0;
		return false;
	}

	/// <summary>Matches a <c>beq rSel expectedCase armLbl</c> switch dispatch branch.</summary>
	private static bool TryMatchSwitchCaseBranch(Ic10Instruction insn, int expectedCase, out int selReg, out string armLbl) {
		if (TryMatchAnyIntegerSwitchBranch(insn, out int caseVal, out selReg, out armLbl) && caseVal == expectedCase) {
			return true;
		}
		selReg = -1;
		armLbl = null;
		return false;
	}

	/// <summary>Matches a switch arm of the form <c>move rDst const; j endLbl</c>.</summary>
	private static bool TryMatchConstSwitchArm(List<Ic10Instruction> insns, int armLblIdx, out int dstReg, out double constVal, out string endLbl) {
		dstReg = -1;
		constVal = 0.0;
		endLbl = null;
		if (armLblIdx + 2 >= insns.Count) return false;

		Ic10Instruction mov = insns[armLblIdx + 1];
		if (!IsConstRegMove(mov) || !TryGetSwitchArmEndLabel(insns[armLblIdx + 2], out endLbl)) return false;

		dstReg = mov.Args[0].RegisterIndex;
		constVal = mov.Args[1].NumberValue;
		return !double.IsNaN(constVal) && !double.IsInfinity(constVal);
	}

	private static bool IsConstRegMove(Ic10Instruction insn) =>
		!insn.IsLabel && !insn.Keep && insn.Opcode == "move" && insn.Args.Count == 2
		&& insn.Args[0].IsRegister0To15 && insn.Args[1].IsNumber;

	private static bool TryGetSwitchArmEndLabel(Ic10Instruction next, out string endLbl) {
		if (next.IsLabel) {
			endLbl = next.LabelName;
			return true;
		}
		if (!next.Keep && next.Opcode == "j" && next.Args.Count == 1 && next.Args[0].Kind == Ic10OperandKind.LabelRef) {
			endLbl = next.Args[0].Text;
			return true;
		}
		endLbl = null;
		return false;
	}
}
