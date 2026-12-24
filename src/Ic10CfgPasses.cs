// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>
/// Control-flow graph optimisation passes for <see cref="Ic10Program"/>:
/// zero-variant lowering, jump threading, fallthrough elimination, branch inversion,
/// branchless <c>select</c> if-conversion, leaf inlining, tail merging, and machine outlining.
/// </summary>
internal static class Ic10CfgPasses {
	private static int _inlineCounter;
	private static int _outlineCounter;

	/// <summary>Runs one iteration of all non-outlining CFG passes. Returns <c>true</c> if IR changed.</summary>
	public static bool Run(Ic10Program program) {
		bool changed = LowerZeroVariants(program);
		if (!program.HasDynamicJumps) {
			changed |= ThreadJumps(program);
			changed |= MergeTails(program);
			changed |= EliminateFallthroughJumps(program);
			changed |= InvertBranchesOverJumps(program);
			changed |= ConvertDiamondsToSelect(program);
			changed |= InlineLeafSubroutines(program);
			changed |= RemoveUnusedLabels(program);
		}
		return changed;
	}

	/// <summary>Rewrites two-operand comparisons against literal <c>0</c> into single-operand <c>*z</c> variants.</summary>
	public static bool LowerZeroVariants(Ic10Program program) {
		bool changed = false;
		List<Ic10Instruction> insns = program.Instructions;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel && !insns[i].Keep) {
				changed |= TryLowerZeroInstruction(insns[i]);
			}
		}
		return changed;
	}

	private static bool TryLowerZeroInstruction(Ic10Instruction insn) {
		if (Ic10Isa.ZeroVariantBranches.TryGetValue(insn.Opcode, out string zeroBranch)) {
			return TryLowerZeroOperands(insn, zeroBranch, firstIdx: 0, secondIdx: 1, symmetricFourArg: insn.Args.Count == 4);
		}
		if (Ic10Isa.ZeroVariantSets.TryGetValue(insn.Opcode, out string zeroSet)) {
			return TryLowerZeroOperands(insn, zeroSet, firstIdx: 1, secondIdx: 2, symmetricFourArg: insn.Args.Count == 4);
		}
		return false;
	}

	private static bool TryLowerZeroOperands(
		Ic10Instruction insn,
		string zeroOp,
		int firstIdx,
		int secondIdx,
		bool symmetricFourArg
	) {
		if (insn.Args.Count != 3 && !symmetricFourArg) return false;
		if (IsLiteralZero(insn.Args[secondIdx])) {
			insn.Opcode = zeroOp;
			insn.Args.RemoveAt(secondIdx);
			return true;
		}
		if (!IsLiteralZero(insn.Args[firstIdx])) return false;

		if (symmetricFourArg) {
			insn.Opcode = zeroOp;
			insn.Args.RemoveAt(firstIdx);
			return true;
		}
		if (TryFlipZeroComparisonOpcode(insn.Opcode, out string flipped)) {
			insn.Opcode = flipped;
			insn.Args.RemoveAt(firstIdx);
			return true;
		}
		return false;
	}

	/// <summary>Retargets jumps and branches that land on an immediate unconditional <c>j L2</c> trampoline.</summary>
	public static bool ThreadJumps(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, string> redirects = BuildJumpRedirects(insns);
		if (redirects.Count == 0) return false;
		return ApplyJumpRedirects(insns, redirects);
	}

	private static Dictionary<string, string> BuildJumpRedirects(List<Ic10Instruction> insns) {
		Dictionary<string, string> redirects = new(StringComparer.Ordinal);
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) continue;
			int firstReal = FindNextRealInstructionIndex(insns, i + 1);
			if (firstReal < 0) continue;

			Ic10Instruction next = insns[firstReal];
			if (IsUnconditionalLabelJump(next) && !string.Equals(next.Args[0].Text, insns[i].LabelName, StringComparison.Ordinal)) {
				redirects[insns[i].LabelName] = next.Args[0].Text;
			}
		}
		return redirects;
	}

	private static bool ApplyJumpRedirects(List<Ic10Instruction> insns, Dictionary<string, string> redirects) {
		bool changed = false;
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel || insn.Keep) continue;

			Ic10Operand target = insn.GetBranchTargetOperand();
			if (target == null || target.Kind != Ic10OperandKind.LabelRef) continue;

			string resolved = ResolveRedirectChain(target.Text, redirects);
			if (!string.Equals(resolved, target.Text, StringComparison.Ordinal)) {
				target.Text = resolved;
				changed = true;
			}
		}
		return changed;
	}

	/// <summary>Deletes non-call jumps and conditional branches whose target is the immediately following instruction.</summary>
	public static bool EliminateFallthroughJumps(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		bool changed = false;

		for (int i = insns.Count - 1; i >= 0; i--) {
			if (IsRemovableFallthroughJump(insns, i)) {
				insns.RemoveAt(i);
				changed = true;
			}
		}
		return changed;
	}

	private static bool IsRemovableFallthroughJump(List<Ic10Instruction> insns, int index) {
		Ic10Instruction insn = insns[index];
		if (insn.IsLabel || insn.Keep || Ic10Isa.IsCall(insn.Opcode) || !Ic10Isa.IsBranchOrJump(insn.Opcode)) {
			return false;
		}
		Ic10Operand target = insn.GetBranchTargetOperand();
		return target != null
			&& target.Kind == Ic10OperandKind.LabelRef
			&& HasImmediateFollowingLabel(insns, index + 1, target.Text);
	}

	private static bool HasImmediateFollowingLabel(List<Ic10Instruction> insns, int startIndex, string labelName) {
		for (int j = startIndex; j < insns.Count && insns[j].IsLabel; j++) {
			if (string.Equals(insns[j].LabelName, labelName, StringComparison.Ordinal)) {
				return true;
			}
		}
		return false;
	}

	/// <summary>Collapses <c>bCOND ... skip; j far; skip:</c> into <c>bINVCOND ... far</c>.</summary>
	public static bool InvertBranchesOverJumps(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		bool changed = false;
		for (int i = 0; i + 2 < insns.Count; i++) {
			changed |= TryInvertBranchOverJump(insns, i);
		}
		return changed;
	}

	private static bool TryInvertBranchOverJump(List<Ic10Instruction> insns, int i) {
		Ic10Instruction br = insns[i];
		Ic10Instruction jmp = insns[i + 1];
		if (br.IsLabel || br.Keep || Ic10Isa.IsCall(br.Opcode) || !IsUnconditionalLabelJump(jmp)) {
			return false;
		}
		if (!Ic10Isa.InvertedBranches.TryGetValue(br.Opcode, out string inverted)) return false;

		Ic10Operand brTarget = br.GetBranchTargetOperand();
		if (brTarget == null || brTarget.Kind != Ic10OperandKind.LabelRef) return false;
		if (!HasImmediateFollowingLabel(insns, i + 2, brTarget.Text)) return false;

		br.Opcode = Ic10Isa.RelativeToAbsolute(inverted);
		brTarget.Text = jmp.Args[0].Text;
		insns.RemoveAt(i + 1);
		return true;
	}

	/// <summary>
	/// Converts 4-instruction <c>beqz/bnez + move + j + else: move + end:</c> diamonds
	/// into a single branchless <c>select</c> instruction.
	/// </summary>
	public static bool ConvertDiamondsToSelect(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> refCounts = Ic10Cfg.CountLabelReferences(insns);
		bool changed = false;

		for (int i = 0; i + 5 < insns.Count; i++) {
			changed |= TryConvertDiamondAt(insns, i, refCounts);
		}
		return changed;
	}

	private static bool TryConvertDiamondAt(List<Ic10Instruction> insns, int i, Dictionary<string, int> refCounts) {
		if (!TryMatchDiamondHeader(insns, i, refCounts, out bool isBeqz)) return false;
		if (!TryMatchDiamondMovesAndEnd(insns, i)) return false;

		Ic10Instruction br = insns[i];
		Ic10Instruction moveThen = insns[i + 1];
		Ic10Instruction moveElse = insns[i + 4];

		Ic10Operand cond = br.Args[0].Clone();
		Ic10Operand valNonZero = isBeqz ? moveThen.Args[1].Clone() : moveElse.Args[1].Clone();
		Ic10Operand valZero = isBeqz ? moveElse.Args[1].Clone() : moveThen.Args[1].Clone();

		insns[i] = new Ic10Instruction {
			Opcode = "select",
			Args = new List<Ic10Operand> { moveThen.Args[0].Clone(), cond, valNonZero, valZero },
			Origin = br.Origin
		};
		insns.RemoveRange(i + 1, 4);
		return true;
	}

	private static bool TryMatchDiamondHeader(List<Ic10Instruction> insns, int i, Dictionary<string, int> refCounts, out bool isBeqz) {
		Ic10Instruction elseLbl = insns[i + 3];
		if (!elseLbl.IsLabel || elseLbl.Keep) {
			isBeqz = false;
			return false;
		}
		if (!TryMatchZeroBranchToLabel(insns[i], elseLbl.LabelName, out isBeqz)) return false;
		return refCounts.TryGetValue(elseLbl.LabelName, out int elseRefs) && elseRefs == 1;
	}

	private static bool TryMatchZeroBranchToLabel(Ic10Instruction br, string labelName, out bool isBeqz) {
		isBeqz = br.Opcode == "beqz";
		if (br.IsLabel || br.Keep || (!isBeqz && br.Opcode != "bnez")) return false;
		return br.Args.Count == 2
			&& IsScalarValueOperand(br.Args[0])
			&& br.Args[1].Kind == Ic10OperandKind.LabelRef
			&& string.Equals(br.Args[1].Text, labelName, StringComparison.Ordinal);
	}

	private static bool TryMatchDiamondMovesAndEnd(List<Ic10Instruction> insns, int i) {
		Ic10Instruction moveThen = insns[i + 1];
		Ic10Instruction jmpEnd = insns[i + 2];
		Ic10Instruction moveElse = insns[i + 4];
		if (!IsScalarRegisterMove(moveThen) || !IsScalarRegisterMove(moveElse)) return false;
		if (moveThen.Args[0].RegisterIndex != moveElse.Args[0].RegisterIndex) return false;
		if (!IsUnconditionalLabelJump(jmpEnd)) return false;
		return HasImmediateFollowingLabel(insns, i + 5, jmpEnd.Args[0].Text);
	}

	private static bool IsScalarRegisterMove(Ic10Instruction insn) =>
		!insn.IsLabel
		&& !insn.Keep
		&& insn.Opcode == "move"
		&& insn.Args.Count == 2
		&& insn.Args[0].IsRegister0To15
		&& IsScalarValueOperand(insn.Args[1]);

	/// <summary>
	/// Inlines non-recursive leaf subroutines (<c>sub: ... j ra</c>) when called once
	/// or when their body is at most 2 instructions and inlining does not grow code size.
	/// </summary>
	public static bool InlineLeafSubroutines(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> jalRefs = CountJalReferences(insns);
		if (jalRefs.Count == 0) return false;

		Dictionary<string, int> totalRefs = Ic10Cfg.CountLabelReferences(insns);
		Dictionary<string, List<Ic10Instruction>> inlineBodies = CollectInlineableLeafBodies(insns, totalRefs, jalRefs);
		if (inlineBodies.Count == 0) return false;

		return ExpandInlineableCalls(insns, inlineBodies);
	}

	private static Dictionary<string, int> CountJalReferences(List<Ic10Instruction> insns) {
		Dictionary<string, int> jalRefs = new(StringComparer.Ordinal);
		for (int i = 0; i < insns.Count; i++) {
			if (IsLabelJalCall(insns[i])) {
				string target = insns[i].Args[0].Text;
				jalRefs.TryGetValue(target, out int count);
				jalRefs[target] = count + 1;
			}
		}
		return jalRefs;
	}

	private static Dictionary<string, List<Ic10Instruction>> CollectInlineableLeafBodies(
		List<Ic10Instruction> insns,
		Dictionary<string, int> totalRefs,
		Dictionary<string, int> jalRefs
	) {
		Dictionary<string, List<Ic10Instruction>> inlineBodies = new(StringComparer.Ordinal);
		for (int i = 0; i < insns.Count; i++) {
			if (TryGetInlineableLeafBody(insns, i, totalRefs, jalRefs, out string subName, out List<Ic10Instruction> body)) {
				inlineBodies[subName] = body;
			}
		}
		return inlineBodies;
	}

	private static bool TryGetInlineableLeafBody(
		List<Ic10Instruction> insns,
		int labelIdx,
		Dictionary<string, int> totalRefs,
		Dictionary<string, int> jalRefs,
		out string subName,
		out List<Ic10Instruction> body
	) {
		subName = null;
		body = null;
		if (!insns[labelIdx].IsLabel || insns[labelIdx].Keep) return false;

		subName = insns[labelIdx].LabelName;
		if (!HasOnlyJalReferences(subName, totalRefs, jalRefs, out int callCount)) return false;
		if (!PrecededByUnconditionalTerminator(insns, labelIdx)) return false;
		if (!TryExtractLeafBody(insns, labelIdx, totalRefs, out body, out int realCount)) return false;

		return callCount == 1 || (realCount <= 2 && callCount * realCount <= callCount + realCount + 1);
	}

	private static bool HasOnlyJalReferences(
		string subName,
		Dictionary<string, int> totalRefs,
		Dictionary<string, int> jalRefs,
		out int callCount
	) => jalRefs.TryGetValue(subName, out callCount)
		&& callCount > 0
		&& totalRefs.TryGetValue(subName, out int allRefs)
		&& allRefs == callCount;

	private static bool ExpandInlineableCalls(List<Ic10Instruction> insns, Dictionary<string, List<Ic10Instruction>> inlineBodies) {
		bool changed = false;
		for (int i = insns.Count - 1; i >= 0; i--) {
			Ic10Instruction insn = insns[i];
			if (insn.Keep || !IsLabelJalCall(insn) || !inlineBodies.TryGetValue(insn.Args[0].Text, out List<Ic10Instruction> body)) {
				continue;
			}
			int id = ++_inlineCounter;
			List<Ic10Instruction> cloned = CloneBodyWithSuffixedLabels(body, "__inl" + id.ToString(CultureInfo.InvariantCulture));
			insns.RemoveAt(i);
			insns.InsertRange(i, cloned);
			changed = true;
		}
		return changed;
	}

	private static bool IsLabelJalCall(Ic10Instruction insn) =>
		!insn.IsLabel && insn.Opcode == "jal" && insn.Args.Count == 1 && insn.Args[0].Kind == Ic10OperandKind.LabelRef;

	private static bool IsUnconditionalLabelJump(Ic10Instruction insn) =>
		!insn.IsLabel && !insn.Keep && insn.Opcode == "j" && insn.Args.Count == 1 && insn.Args[0].Kind == Ic10OperandKind.LabelRef;

	/// <summary>
	/// Hoists identical instructions immediately preceding every unconditional <c>j mergeLbl</c>
	/// into <c>mergeLbl:</c> when all incoming paths to <c>mergeLbl</c> are unconditional jumps.
	/// </summary>
	public static bool MergeTails(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> labelMap = Ic10Cfg.BuildLabelMap(program);
		return labelMap.Any(kvp => TryMergeTailAtLabel(insns, kvp.Key, kvp.Value));
	}

	private static bool TryMergeTailAtLabel(List<Ic10Instruction> insns, string mergeLbl, int lblIdx) {
		if (!CanHostTailMerge(insns, lblIdx)) return false;
		if (!TryCollectTailPredecessors(insns, mergeLbl, lblIdx, out List<int> predIndicesList)) return false;
		if (!TryValidateIdenticalPredecessors(insns, predIndicesList, out HashSet<int> predIndices, out Ic10Instruction template)) {
			return false;
		}

		HoistTailInstruction(insns, lblIdx + 1, template, predIndices);
		return true;
	}

	private static bool CanHostTailMerge(List<Ic10Instruction> insns, int lblIdx) {
		if (lblIdx <= 0 || lblIdx >= insns.Count || insns[lblIdx].Keep) return false;
		if (insns[lblIdx - 1].IsLabel || (lblIdx + 1 < insns.Count && insns[lblIdx + 1].IsLabel)) return false;
		return FindPrecedingRealInstructionIndex(insns, lblIdx) >= 0;
	}

	private static int FindPrecedingRealInstructionIndex(List<Ic10Instruction> insns, int beforeIndex) {
		for (int i = beforeIndex - 1; i >= 0; i--) {
			if (!insns[i].IsLabel) return i;
		}
		return -1;
	}

	private static bool TryCollectTailPredecessors(List<Ic10Instruction> insns, string mergeLbl, int lblIdx, out List<int> predIndicesList) {
		predIndicesList = new List<int>();
		if (!PrecededByUnconditionalTerminator(insns, lblIdx)) {
			int ftIdx = FindPrecedingRealInstructionIndex(insns, lblIdx);
			if (ftIdx < 0) return false;
			predIndicesList.Add(ftIdx);
		}

		for (int i = 0; i < insns.Count; i++) {
			if (!TryRecordJumpPredecessor(insns[i], i, mergeLbl, predIndicesList)) {
				return false;
			}
		}
		return predIndicesList.Count >= 2;
	}

	private static bool TryRecordJumpPredecessor(Ic10Instruction insn, int index, string mergeLbl, List<int> predIndicesList) {
		if (insn.IsLabel) return true;
		Ic10Operand target = insn.GetBranchTargetOperand();
		if (target == null || target.Kind != Ic10OperandKind.LabelRef || !string.Equals(target.Text, mergeLbl, StringComparison.Ordinal)) {
			return true;
		}
		if (insn.Keep || insn.Opcode != "j" || index - 1 < 0) return false;
		predIndicesList.Add(index - 1);
		return true;
	}

	private static bool TryValidateIdenticalPredecessors(
		List<Ic10Instruction> insns,
		List<int> predIndicesList,
		out HashSet<int> predIndices,
		out Ic10Instruction template
	) {
		predIndices = new HashSet<int>();
		template = null;
		for (int s = 0; s < predIndicesList.Count; s++) {
			int predIdx = predIndicesList[s];
			if (!predIndices.Add(predIdx)) return false;
			Ic10Instruction pred = insns[predIdx];
			if (!IsHoistableTailInsn(pred)) return false;
			if (template == null) {
				template = pred;
			} else if (!InstructionsEqual(template, pred)) {
				return false;
			}
		}
		return template != null;
	}

	private static bool IsHoistableTailInsn(Ic10Instruction insn) =>
		!insn.IsLabel && !insn.Keep && !Ic10Isa.IsBranchOrJump(insn.Opcode) && insn.Opcode != "hcf";

	private static void HoistTailInstruction(List<Ic10Instruction> insns, int insertPos, Ic10Instruction template, HashSet<int> predIndices) {
		insns.Insert(insertPos, template.Clone());
		List<int> removeList = new(predIndices);
		removeList.Sort();
		for (int r = removeList.Count - 1; r >= 0; r--) {
			int idx = removeList[r];
			if (idx >= insertPos) idx++;
			insns.RemoveAt(idx);
		}
	}

	/// <summary>
	/// Size-driven machine outliner: factors repeated contiguous sequences of pure/side-effect
	/// straight-line instructions into a shared <c>__out_N:</c> subroutine when <c>ra</c> is dead
	/// across every occurrence and net line count strictly decreases.
	/// </summary>
	public static bool OutlineRepeatedBlocks(Ic10Program program, int targetMaxLines = 128, int targetOpsPerTick = 128) {
		if (program.HasDynamicJumps || program.Instructions.Count < 10) return false;
		if (HasComfortableHeadroom(program.Instructions, targetMaxLines, targetOpsPerTick)) return false;

		int lastReal = FindLastRealInstructionIndex(program.Instructions);
		if (lastReal < 0 || !IsUnconditionalTerminator(program.Instructions[lastReal])) {
			return false;
		}

		bool outlinedAny = false;
		for (int round = 0; round < 4; round++) {
			if (!TryRunOutlineRound(program)) break;
			outlinedAny = true;
		}
		return outlinedAny;
	}

	private static bool HasComfortableHeadroom(List<Ic10Instruction> insns, int targetMaxLines, int targetOpsPerTick) {
		if (targetMaxLines < 512 || targetOpsPerTick > 128) return false;
		int realLines = 0;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) realLines++;
		}
		return realLines <= (int)(targetMaxLines * 0.85);
	}

	private static bool TryRunOutlineRound(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		ComputeOutlineEligibility(program, out bool[] eligible, out string[] keys);
		if (!TryFindBestOutlineSequence(eligible, keys, out int bestLen, out List<int> bestStarts)) {
			return false;
		}
		ApplyOutlineReplacement(insns, bestLen, bestStarts);
		return true;
	}

	private static void ComputeOutlineEligibility(Ic10Program program, out bool[] eligible, out string[] keys) {
		List<Ic10Instruction> insns = program.Instructions;
		int n = insns.Count;
		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		eligible = new bool[n];
		keys = new string[n];

		for (int i = 0; i < n; i++) {
			if (IsOutlineEligibleInstruction(insns[i], liveness.LiveIn[i], liveness.LiveOut[i])) {
				eligible[i] = true;
				keys[i] = BuildInstructionKey(insns[i]);
			}
		}
	}

	private static bool IsOutlineEligibleInstruction(Ic10Instruction insn, uint liveIn, uint liveOut) {
		const uint raMask = 1u << Ic10Isa.RegRa;
		if (!IsHoistableTailInsn(insn)) return false;
		if ((insn.GetReadMask() & raMask) != 0 || (insn.GetWriteMask() & raMask) != 0) return false;
		return (liveIn & raMask) == 0 && (liveOut & raMask) == 0;
	}

	private static bool TryFindBestOutlineSequence(bool[] eligible, string[] keys, out int bestLen, out List<int> bestStarts) {
		int bestSavings = 0;
		bestLen = 0;
		bestStarts = null;

		int maxLen = Math.Min(12, eligible.Length / 2);
		for (int len = maxLen; len >= 3; len--) {
			Dictionary<string, List<int>> buckets = CollectOutlineBuckets(eligible, keys, len);
			SelectBestBucket(buckets, len, ref bestSavings, ref bestLen, ref bestStarts);
		}
		return bestSavings > 0 && bestStarts != null;
	}

	private static Dictionary<string, List<int>> CollectOutlineBuckets(bool[] eligible, string[] keys, int len) {
		Dictionary<string, List<int>> buckets = new(StringComparer.Ordinal);
		for (int start = 0; start + len <= eligible.Length; start++) {
			if (!AreAllEligible(eligible, start, len)) continue;
			string sig = JoinKeys(keys, start, len);
			RecordNonOverlappingStart(buckets, sig, start, len);
		}
		return buckets;
	}

	private static bool AreAllEligible(bool[] eligible, int start, int len) {
		for (int k = 0; k < len; k++) {
			if (!eligible[start + k]) return false;
		}
		return true;
	}

	private static string JoinKeys(string[] keys, int start, int len) {
		StringBuilder sb = new();
		for (int k = 0; k < len; k++) {
			if (k > 0) sb.Append('\n');
			sb.Append(keys[start + k]);
		}
		return sb.ToString();
	}

	private static void RecordNonOverlappingStart(Dictionary<string, List<int>> buckets, string sig, int start, int len) {
		if (!buckets.TryGetValue(sig, out List<int> starts)) {
			starts = new List<int>();
			buckets[sig] = starts;
		}
		if (starts.Count == 0 || start >= starts[starts.Count - 1] + len) {
			starts.Add(start);
		}
	}

	private static void SelectBestBucket(
		Dictionary<string, List<int>> buckets,
		int len,
		ref int bestSavings,
		ref int bestLen,
		ref List<int> bestStarts
	) {
		foreach (List<int> starts in buckets.Values) {
			int k = starts.Count;
			if (k < 2) continue;
			int savings = k * len - (k + len + 1);
			if (savings > bestSavings) {
				bestSavings = savings;
				bestLen = len;
				bestStarts = starts;
			}
		}
	}

	private static void ApplyOutlineReplacement(List<Ic10Instruction> insns, int bestLen, List<int> bestStarts) {
		string subLabel = "__out_" + (++_outlineCounter).ToString(CultureInfo.InvariantCulture);
		List<Ic10Instruction> subBody = BuildOutlinedSubroutine(insns, bestStarts[0], bestLen, subLabel);

		for (int s = bestStarts.Count - 1; s >= 0; s--) {
			int start = bestStarts[s];
			Ic10SourceLocation callOrigin = insns[start].Origin;
			insns.RemoveRange(start, bestLen);
			insns.Insert(start, new Ic10Instruction {
				Opcode = "jal",
				Args = new List<Ic10Operand> { Ic10Operand.FromLabel(subLabel) },
				Origin = callOrigin
			});
		}
		insns.AddRange(subBody);
	}

	private static List<Ic10Instruction> BuildOutlinedSubroutine(List<Ic10Instruction> insns, int firstStart, int len, string subLabel) {
		List<Ic10Instruction> subBody = new(len + 2) {
			new Ic10Instruction { LabelName = subLabel, Origin = insns[firstStart].Origin }
		};
		for (int k = 0; k < len; k++) {
			subBody.Add(insns[firstStart + k].Clone());
		}
		subBody.Add(new Ic10Instruction {
			Opcode = "j",
			Args = new List<Ic10Operand> { Ic10Operand.FromRegister(Ic10Isa.RegRa) },
			Origin = insns[firstStart + len - 1].Origin
		});
		return subBody;
	}

	/// <summary>Removes label pseudo-instructions that are no longer referenced by any branch or jump.</summary>
	public static bool RemoveUnusedLabels(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Dictionary<string, int> refs = Ic10Cfg.CountLabelReferences(insns);
		bool changed = false;

		for (int i = insns.Count - 1; i >= 0; i--) {
			Ic10Instruction insn = insns[i];
			if (!insn.IsLabel || insn.Keep) continue;
			if (!refs.ContainsKey(insn.LabelName)) {
				insns.RemoveAt(i);
				changed = true;
			}
		}

		return changed;
	}

	/// <summary>Returns <c>true</c> if <paramref name="op"/> is the numeric literal zero.</summary>
	private static bool IsLiteralZero(Ic10Operand op) => op.IsNumber && Ic10Isa.IsZero(op.NumberValue);

	/// <summary>Returns <c>true</c> if <paramref name="op"/> is a numeric literal or register operand.</summary>
	private static bool IsScalarValueOperand(Ic10Operand op) =>
		op.IsNumber || op.Kind == Ic10OperandKind.Register;

	/// <summary>Maps a two-operand zero comparison opcode to its operand-swapped equivalent.</summary>
	private static bool TryFlipZeroComparisonOpcode(string opcode, out string flipped) {
		flipped = opcode switch {
			"beq" => "beqz",
			"bne" => "bnez",
			"blt" => "bgtz",
			"bgt" => "bltz",
			"ble" => "bgez",
			"bge" => "blez",
			"breq" => "breqz",
			"brne" => "brnez",
			"brlt" => "brgtz",
			"brgt" => "brltz",
			"brle" => "brgez",
			"brge" => "brlez",
			"beqal" => "beqzal",
			"bneal" => "bnezal",
			"bltal" => "bgtzal",
			"bgtal" => "bltzal",
			"bleal" => "bgezal",
			"bgeal" => "blezal",
			"seq" => "seqz",
			"sne" => "snez",
			"slt" => "sgtz",
			"sgt" => "sltz",
			"sle" => "sgez",
			"sge" => "slez",
			_ => null
		};
		return flipped != null;
	}

	/// <summary>Returns the index of the next non-label instruction at or after <paramref name="startIndex"/>, or -1.</summary>
	private static int FindNextRealInstructionIndex(List<Ic10Instruction> insns, int startIndex) {
		for (int i = startIndex; i < insns.Count; i++) {
			if (!insns[i].IsLabel) return i;
		}
		return -1;
	}

	/// <summary>Returns the index of the last non-label instruction in <paramref name="insns"/>, or -1.</summary>
	private static int FindLastRealInstructionIndex(List<Ic10Instruction> insns) {
		for (int i = insns.Count - 1; i >= 0; i--) {
			if (!insns[i].IsLabel) return i;
		}
		return -1;
	}

	/// <summary>Returns <c>true</c> if <paramref name="insn"/> unconditionally transfers control.</summary>
	private static bool IsUnconditionalTerminator(Ic10Instruction insn) =>
		!insn.IsLabel && (insn.Opcode == "j" || insn.Opcode == "jr" || insn.Opcode == "hcf");

	/// <summary>Returns <c>true</c> if the nearest preceding non-label instruction is an unconditional terminator.</summary>
	private static bool PrecededByUnconditionalTerminator(List<Ic10Instruction> insns, int index) {
		int prev = FindPrecedingRealInstructionIndex(insns, index);
		return prev >= 0 && IsUnconditionalTerminator(insns[prev]);
	}

	/// <summary>Follows label alias redirections to their terminal target while guarding against cycles.</summary>
	private static string ResolveRedirectChain(string label, Dictionary<string, string> redirects) {
		string cur = label;
		HashSet<string> visited = new(StringComparer.Ordinal);
		while (redirects.TryGetValue(cur, out string next) && visited.Add(cur)) {
			cur = next;
		}
		return cur;
	}

	/// <summary>Extracts the instruction body of a leaf subroutine ending in <c>j ra</c>, if eligible for inlining.</summary>
	private static bool TryExtractLeafBody(
		List<Ic10Instruction> insns,
		int labelIdx,
		Dictionary<string, int> totalRefs,
		out List<Ic10Instruction> body,
		out int realCount
	) {
		body = null;
		if (!TryScanLeafBodyRange(insns, labelIdx, out int retIdx, out realCount, out HashSet<string> internalLabels)) {
			return false;
		}
		if (!AreInternalLabelsSelfContained(insns, labelIdx + 1, retIdx, internalLabels, totalRefs)) {
			return false;
		}

		body = new List<Ic10Instruction>(retIdx - labelIdx - 1);
		for (int i = labelIdx + 1; i < retIdx; i++) {
			body.Add(insns[i]);
		}
		return true;
	}

	private static bool TryScanLeafBodyRange(
		List<Ic10Instruction> insns,
		int labelIdx,
		out int retIdx,
		out int realCount,
		out HashSet<string> internalLabels
	) {
		retIdx = -1;
		realCount = 0;
		internalLabels = new HashSet<string>(StringComparer.Ordinal);
		const uint raMask = 1u << Ic10Isa.RegRa;

		for (int i = labelIdx + 1; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.Keep) return false;
			if (insn.IsLabel) {
				internalLabels.Add(insn.LabelName);
				continue;
			}
			if (IsReturnJump(insn)) {
				retIdx = i;
				return true;
			}
			if (Ic10Isa.IsCall(insn.Opcode) || (insn.GetReadMask() & raMask) != 0 || (insn.GetWriteMask() & raMask) != 0) {
				return false;
			}
			if (++realCount > 24) return false;
		}
		return false;
	}

	private static bool IsReturnJump(Ic10Instruction insn) =>
		insn.Opcode == "j"
		&& insn.Args.Count == 1
		&& insn.Args[0].Kind == Ic10OperandKind.Register
		&& insn.Args[0].RegisterIndex == Ic10Isa.RegRa;

	private static bool AreInternalLabelsSelfContained(
		List<Ic10Instruction> insns,
		int startIdx,
		int endIdx,
		HashSet<string> internalLabels,
		Dictionary<string, int> totalRefs
	) {
		Dictionary<string, int> internalRefCounts = new(StringComparer.Ordinal);
		for (int i = startIdx; i < endIdx; i++) {
			if (insns[i].IsLabel) continue;
			Ic10Operand target = insns[i].GetBranchTargetOperand();
			if (target == null) continue;
			if (target.Kind != Ic10OperandKind.LabelRef || !internalLabels.Contains(target.Text)) {
				return false;
			}
			internalRefCounts.TryGetValue(target.Text, out int c);
			internalRefCounts[target.Text] = c + 1;
		}

		foreach (string internalLbl in internalLabels) {
			totalRefs.TryGetValue(internalLbl, out int allCount);
			internalRefCounts.TryGetValue(internalLbl, out int localCount);
			if (allCount != localCount) return false;
		}
		return true;
	}

	/// <summary>Clones a subroutine body while suffixing any internal labels to avoid collisions.</summary>
	private static List<Ic10Instruction> CloneBodyWithSuffixedLabels(List<Ic10Instruction> body, string suffix) {
		HashSet<string> localLabels = new(StringComparer.Ordinal);
		for (int i = 0; i < body.Count; i++) {
			if (body[i].IsLabel) localLabels.Add(body[i].LabelName);
		}

		List<Ic10Instruction> cloned = new(body.Count);
		for (int i = 0; i < body.Count; i++) {
			Ic10Instruction copy = body[i].Clone();
			if (copy.IsLabel) {
				copy.LabelName = string.Concat(copy.LabelName, suffix);
			} else {
				SuffixLocalLabelArgs(copy, localLabels, suffix);
			}
			cloned.Add(copy);
		}
		return cloned;
	}

	private static void SuffixLocalLabelArgs(Ic10Instruction insn, HashSet<string> localLabels, string suffix) {
		for (int a = 0; a < insn.Args.Count; a++) {
			if (insn.Args[a].Kind == Ic10OperandKind.LabelRef && localLabels.Contains(insn.Args[a].Text)) {
				insn.Args[a].Text = string.Concat(insn.Args[a].Text, suffix);
			}
		}
	}

	/// <summary>Returns <c>true</c> when two non-label instructions have identical opcodes and operands.</summary>
	private static bool InstructionsEqual(Ic10Instruction a, Ic10Instruction b) {
		if (!string.Equals(a.Opcode, b.Opcode, StringComparison.Ordinal)) return false;
		if (a.Args.Count != b.Args.Count) return false;
		for (int i = 0; i < a.Args.Count; i++) {
			if (!a.Args[i].ValueEquals(b.Args[i])) return false;
		}
		return true;
	}

	/// <summary>Builds a canonical string key for value/instruction deduplication.</summary>
	private static string BuildInstructionKey(Ic10Instruction insn) {
		StringBuilder sb = new(insn.Opcode);
		for (int i = 0; i < insn.Args.Count; i++) {
			sb.Append('\t');
			Ic10Operand op = insn.Args[i];
			sb.Append((int)op.Kind);
			sb.Append(':');
			if (op.Kind == Ic10OperandKind.Register) {
				sb.Append(op.RegisterIndex);
				sb.Append(op.Suffix);
			} else if (op.Kind == Ic10OperandKind.Number) {
				sb.Append(BitConverter.DoubleToInt64Bits(op.NumberValue));
			} else {
				sb.Append(op.Text);
			}
		}
		return sb.ToString();
	}
}
