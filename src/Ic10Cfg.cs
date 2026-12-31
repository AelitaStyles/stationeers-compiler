// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Stationeers.Compiler;

/// <summary>
/// Control-flow graph, call-graph reachability (<c>#include</c> tree-shaking), and iterative
/// backward register liveness analysis for <see cref="Ic10Program"/>.
/// </summary>
internal static class Ic10Cfg {
	/// <summary>Per-instruction liveness bitmasks (bits 0..15 = r0..r15, 16 = sp, 17 = ra).</summary>
	internal sealed class LivenessInfo {
		public uint[] LiveIn { get; }
		public uint[] LiveOut { get; }
		public List<int>[] Successors { get; }

		public LivenessInfo(int count) {
			LiveIn = new uint[count];
			LiveOut = new uint[count];
			Successors = new List<int>[count];
			for (int i = 0; i < count; i++) {
				Successors[i] = new List<int>(2);
			}
		}
	}

	/// <summary>Maps every label name in <paramref name="program"/> to its instruction index.</summary>
	public static Dictionary<string, int> BuildLabelMap(Ic10Program program) {
		Dictionary<string, int> map = new(StringComparer.Ordinal);
		List<Ic10Instruction> insns = program.Instructions;
		for (int i = 0; i < insns.Count; i++) {
			if (insns[i].IsLabel && !map.ContainsKey(insns[i].LabelName)) {
				map[insns[i].LabelName] = i;
			}
		}
		return map;
	}

	/// <summary>Computes exact instruction-level CFG edges and backward register liveness bitmasks.</summary>
	public static LivenessInfo ComputeLiveness(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		int n = insns.Count;
		LivenessInfo info = new(n);
		if (n == 0) return info;

		Dictionary<string, int> labelMap = BuildLabelMap(program);
		List<int> callReturnSites = CollectCallReturnSites(insns);
		PopulateAllSuccessors(program, labelMap, callReturnSites, info);
		SolveBackwardLiveness(insns, info);
		return info;
	}

	/// <summary>
	/// Tree-shakes unreachable blocks and unused <c>#include</c> subroutines via BFS from entry (index 0).
	/// Returns <c>true</c> if any instruction was removed.
	/// </summary>
	public static bool PruneUnreachable(Ic10Program program) {
		if (program.HasDynamicJumps || program.Instructions.Count == 0) {
			return false;
		}

		LivenessInfo cfg = ComputeLiveness(program);
		bool[] reachable = ComputeReachableMask(program.Instructions, cfg);
		return FilterReachableInstructions(program, reachable);
	}

	/// <summary>Per-subroutine interprocedural Mod/Ref summary over registers <c>r0..r15</c>.</summary>
	internal readonly struct SubroutineSummary {
		public readonly uint ReadMask;
		public readonly uint WriteMask;
		public readonly bool HasDeviceSideEffects;

		public SubroutineSummary(uint readMask, uint writeMask, bool hasDeviceSideEffects) {
			ReadMask = readMask;
			WriteMask = writeMask;
			HasDeviceSideEffects = hasDeviceSideEffects;
		}
	}

	/// <summary>
	/// Computes exact read/write register bitmasks for every non-recursive leaf/acyclic subroutine
	/// so dataflow and GVN passes can see across <c>jal</c> calls that leave other registers untouched.
	/// </summary>
	public static Dictionary<string, SubroutineSummary> ComputeSubroutineSummaries(Ic10Program program) {
		Dictionary<string, SubroutineSummary> summaries = new(StringComparer.Ordinal);
		if (program.HasDynamicJumps || program.HasIndirectRegisters || program.Instructions.Count == 0) {
			return summaries;
		}

		Dictionary<string, int> labelMap = BuildLabelMap(program);
		HashSet<string> callees = CollectJalCallees(program.Instructions);
		LivenessInfo cfg = ComputeLiveness(program);

		foreach (string callee in callees) {
			if (labelMap.TryGetValue(callee, out int entryIdx)
				&& TrySummariseSubroutine(program.Instructions, cfg, entryIdx, out SubroutineSummary summary)) {
				summaries[callee] = summary;
			}
		}

		return summaries;
	}

	/// <summary>Returns <c>true</c> if <paramref name="labelName"/> appears among the contiguous labels starting at <paramref name="startIndex"/>.</summary>
	public static bool HasImmediateFollowingLabel(List<Ic10Instruction> insns, int startIndex, string labelName) {
		for (int i = startIndex; i < insns.Count && insns[i].IsLabel; i++) {
			if (string.Equals(insns[i].LabelName, labelName, StringComparison.Ordinal)) {
				return true;
			}
		}
		return false;
	}

	/// <summary>Counts non-label executable instructions in <paramref name="insns"/>.</summary>
	public static int CountRealInstructions(List<Ic10Instruction> insns) {
		int count = 0;
		for (int i = 0; i < insns.Count; i++) {
			if (!insns[i].IsLabel) count++;
		}
		return count;
	}

	/// <summary>Counts label references across all operands in <paramref name="insns"/>.</summary>
	public static Dictionary<string, int> CountLabelReferences(List<Ic10Instruction> insns) {
		Dictionary<string, int> counts = new(StringComparer.Ordinal);
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) continue;
			for (int a = 0; a < insn.Args.Count; a++) {
				if (insn.Args[a].Kind == Ic10OperandKind.LabelRef) {
					string lbl = insn.Args[a].Text;
					counts[lbl] = counts.TryGetValue(lbl, out int c) ? c + 1 : 1;
				}
			}
		}
		return counts;
	}

	/// <summary>
	/// Estimates the worst-case acyclic instruction count executed in a single tick between program
	/// entry or <c>yield</c>/<c>sleep</c> boundaries. Loop back-edges are not traversed repeatedly,
	/// so this serves as a fast lower bound on single-tick execution length.
	/// </summary>
	public static int EstimateMaxOpsBetweenYields(Ic10Program program) {
		if (program == null || program.Instructions.Count == 0) {
			return 0;
		}

		YieldOpsEstimator estimator = new(program.Instructions, BuildLabelMap(program));
		int maxOps = estimator.Eval(0);
		List<Ic10Instruction> insns = program.Instructions;
		for (int i = 0; i < insns.Count - 1; i++) {
			if (IsYieldBoundary(insns[i])) {
				maxOps = Math.Max(maxOps, estimator.Eval(i + 1));
			}
		}
		return maxOps;
	}

	private static bool IsYieldBoundary(Ic10Instruction insn) =>
		!insn.IsLabel && (insn.Opcode == "yield" || insn.Opcode == "sleep");

	private static List<int> CollectCallReturnSites(List<Ic10Instruction> insns) {
		List<int> callReturnSites = new();
		int n = insns.Count;
		for (int i = 0; i < n; i++) {
			if (!insns[i].IsLabel && Ic10Isa.IsCall(insns[i].Opcode) && i + 1 < n) {
				callReturnSites.Add(i + 1);
			}
		}
		return callReturnSites;
	}

	private static void PopulateAllSuccessors(
		Ic10Program program,
		Dictionary<string, int> labelMap,
		List<int> callReturnSites,
		LivenessInfo info
	) {
		List<Ic10Instruction> insns = program.Instructions;
		for (int i = 0; i < insns.Count; i++) {
			PopulateInstructionSuccessors(program, insns[i], i, labelMap, callReturnSites, info.Successors[i]);
		}
	}

	private static void PopulateInstructionSuccessors(
		Ic10Program program,
		Ic10Instruction insn,
		int idx,
		Dictionary<string, int> labelMap,
		List<int> callReturnSites,
		List<int> succ
	) {
		int n = program.Instructions.Count;
		int nextIdx = idx + 1;

		if (insn.IsLabel) {
			if (nextIdx < n) succ.Add(nextIdx);
			return;
		}
		if (insn.Opcode == "hcf") return;

		if (insn.IsReturnJump) {
			AddAllUnique(succ, callReturnSites);
			return;
		}

		Ic10Operand target = insn.GetBranchTargetOperand();
		if (target != null) {
			AddBranchSuccessors(program, insn, target, nextIdx, labelMap, succ);
			return;
		}

		if (nextIdx < n) succ.Add(nextIdx);
	}

	private static void AddBranchSuccessors(
		Ic10Program program,
		Ic10Instruction insn,
		Ic10Operand target,
		int nextIdx,
		Dictionary<string, int> labelMap,
		List<int> succ
	) {
		int n = program.Instructions.Count;
		bool resolved = TryAddResolvedBranchTarget(insn, target, n, labelMap, succ);
		if (!resolved && program.HasDynamicJumps) {
			AddAllUnique(succ, labelMap.Values);
		}
		if ((Ic10Isa.IsConditionalBranch(insn.Opcode) || insn.Opcode == "jal") && nextIdx < n && !succ.Contains(nextIdx)) {
			succ.Add(nextIdx);
		}
	}

	private static bool TryAddResolvedBranchTarget(
		Ic10Instruction insn,
		Ic10Operand target,
		int insnCount,
		Dictionary<string, int> labelMap,
		List<int> succ
	) {
		if (target.Kind == Ic10OperandKind.LabelRef && labelMap.TryGetValue(target.Text, out int targetIdx)) {
			succ.Add(targetIdx);
			return true;
		}
		if (target.Kind == Ic10OperandKind.Number && !Ic10Isa.IsRelativeJump(insn.Opcode)) {
			int abs = (int)target.NumberValue;
			if (abs >= 0 && abs < insnCount) {
				succ.Add(abs);
				return true;
			}
		}
		return false;
	}

	private static void AddAllUnique(List<int> dest, IEnumerable<int> values) {
		foreach (int val in values) {
			AddUnique(dest, val);
		}
	}

	private static void AddUnique(List<int> dest, int val) {
		if (!dest.Contains(val)) dest.Add(val);
	}

	private static void SolveBackwardLiveness(List<Ic10Instruction> insns, LivenessInfo info) {
		int n = insns.Count;
		uint[] useMasks = new uint[n];
		uint[] defMasks = new uint[n];
		for (int i = 0; i < n; i++) {
			useMasks[i] = insns[i].GetReadMask();
			defMasks[i] = insns[i].GetWriteMask();
		}

		bool changed = true;
		int guard = 0;
		while (changed && guard++ < 64) {
			changed = RunBackwardLivenessPass(n, useMasks, defMasks, info);
		}
	}

	private static bool RunBackwardLivenessPass(int n, uint[] useMasks, uint[] defMasks, LivenessInfo info) {
		bool changed = false;
		for (int i = n - 1; i >= 0; i--) {
			uint liveOut = ComputeLiveOut(info.Successors[i], info.LiveIn);
			uint liveIn = useMasks[i] | (liveOut & ~defMasks[i]);
			if (liveOut != info.LiveOut[i] || liveIn != info.LiveIn[i]) {
				info.LiveOut[i] = liveOut;
				info.LiveIn[i] = liveIn;
				changed = true;
			}
		}
		return changed;
	}

	private static uint ComputeLiveOut(List<int> succ, uint[] liveIn) {
		uint liveOut = 0u;
		for (int s = 0; s < succ.Count; s++) {
			liveOut |= liveIn[succ[s]];
		}
		return liveOut;
	}

	private static bool[] ComputeReachableMask(List<Ic10Instruction> insns, LivenessInfo cfg) {
		int n = insns.Count;
		bool[] reachable = new bool[n];
		Queue<int> queue = new();
		SeedReachableQueue(insns, reachable, queue);

		while (queue.Count > 0) {
			int cur = queue.Dequeue();
			EnqueueReachableSuccessors(cfg.Successors[cur], n, reachable, queue);
		}
		return reachable;
	}

	private static void SeedReachableQueue(List<Ic10Instruction> insns, bool[] reachable, Queue<int> queue) {
		reachable[0] = true;
		queue.Enqueue(0);
		for (int i = 0; i < insns.Count; i++) {
			if (insns[i].Keep && !reachable[i]) {
				reachable[i] = true;
				queue.Enqueue(i);
			}
		}
	}

	private static void EnqueueReachableSuccessors(List<int> succ, int n, bool[] reachable, Queue<int> queue) {
		for (int s = 0; s < succ.Count; s++) {
			int next = succ[s];
			if (next >= 0 && next < n && !reachable[next]) {
				reachable[next] = true;
				queue.Enqueue(next);
			}
		}
	}

	private static bool FilterReachableInstructions(Ic10Program program, bool[] reachable) {
		List<Ic10Instruction> insns = program.Instructions;
		List<Ic10Instruction> kept = new(insns.Count);
		bool removedAny = false;
		for (int i = 0; i < insns.Count; i++) {
			if (reachable[i]) {
				kept.Add(insns[i]);
			} else {
				removedAny = true;
			}
		}
		if (removedAny) {
			program.Instructions = kept;
		}
		return removedAny;
	}

	private static HashSet<string> CollectJalCallees(List<Ic10Instruction> insns) {
		HashSet<string> callees = new(StringComparer.Ordinal);
		for (int i = 0; i < insns.Count; i++) {
			Ic10Instruction insn = insns[i];
			if (!insn.IsLabel && insn.Opcode == "jal" && insn.Args.Count == 1 && insn.Args[0].Kind == Ic10OperandKind.LabelRef) {
				callees.Add(insn.Args[0].Text);
			}
		}
		return callees;
	}

	private static bool TrySummariseSubroutine(
		List<Ic10Instruction> insns,
		LivenessInfo cfg,
		int entryIdx,
		out SubroutineSummary summary
	) {
		HashSet<int> visited = new() { entryIdx };
		Queue<int> queue = new();
		queue.Enqueue(entryIdx);

		uint readMask = 0u;
		uint writeMask = 0u;
		bool hasSideEffects = false;

		while (queue.Count > 0) {
			int cur = queue.Dequeue();
			Ic10Instruction insn = insns[cur];
			if (!insn.IsLabel) {
				if (insn.IsReturnJump) continue;
				if (Ic10Isa.IsCall(insn.Opcode)) {
					summary = default;
					return false;
				}
				AccumulateSubroutineEffects(insn, ref readMask, ref writeMask, ref hasSideEffects);
			}
			EnqueueUnvisitedSuccessors(cfg.Successors[cur], insns.Count, visited, queue);
		}

		summary = new SubroutineSummary(readMask, writeMask, hasSideEffects);
		return true;
	}

	private static void AccumulateSubroutineEffects(
		Ic10Instruction insn,
		ref uint readMask,
		ref uint writeMask,
		ref bool hasSideEffects
	) {
		readMask |= insn.GetReadMask() & Ic10Isa.AllGeneralRegistersMask;
		writeMask |= insn.GetWriteMask() & Ic10Isa.AllGeneralRegistersMask;
		if (!Ic10Isa.IsPure(insn.Opcode) && !Ic10Isa.IsBranchOrJump(insn.Opcode)) {
			hasSideEffects = true;
		}
	}

	private static void EnqueueUnvisitedSuccessors(List<int> succ, int count, HashSet<int> visited, Queue<int> queue) {
		for (int s = 0; s < succ.Count; s++) {
			int next = succ[s];
			if (next >= 0 && next < count && visited.Add(next)) {
				queue.Enqueue(next);
			}
		}
	}

	/// <summary>Memoised acyclic single-tick op estimator between yield/sleep boundaries.</summary>
	private sealed class YieldOpsEstimator {
		private readonly List<Ic10Instruction> _insns;
		private readonly Dictionary<string, int> _labelMap;
		private readonly int[] _memo;
		private readonly bool[] _visiting;

		/// <summary>Creates a memoised ops-per-tick estimator for <paramref name="insns"/>.</summary>
		public YieldOpsEstimator(List<Ic10Instruction> insns, Dictionary<string, int> labelMap) {
			_insns = insns;
			_labelMap = labelMap;
			_memo = new int[insns.Count];
			for (int i = 0; i < insns.Count; i++) _memo[i] = -1;
			_visiting = new bool[insns.Count];
		}

		/// <summary>Evaluates the worst-case instruction count from <paramref name="idx"/> until a yield or sleep boundary.</summary>
		public int Eval(int idx) {
			if (idx < 0 || idx >= _insns.Count || _visiting[idx]) return 0;
			if (_memo[idx] >= 0) return _memo[idx];

			Ic10Instruction insn = _insns[idx];
			if (insn.IsLabel) {
				int next = EvalWithCycleGuard(idx, () => Eval(idx + 1));
				_memo[idx] = next;
				return next;
			}

			string op = insn.Opcode;
			if (op == "yield" || op == "sleep" || op == "hcf") {
				_memo[idx] = 1;
				return 1;
			}

			int best = EvalWithCycleGuard(idx, () => EvalContinuation(insn, idx));
			int total = 1 + best;
			_memo[idx] = total;
			return total;
		}

		private int EvalWithCycleGuard(int idx, Func<int> body) {
			_visiting[idx] = true;
			try {
				return body();
			} finally {
				_visiting[idx] = false;
			}
		}

		private int EvalContinuation(Ic10Instruction insn, int idx) {
			string op = insn.Opcode;
			if (op == "j" && insn.Args.Count == 1) {
				return EvalLabelTarget(insn.Args[0]);
			}
			if (op == "jal" && insn.Args.Count == 1 && insn.Args[0].Kind == Ic10OperandKind.LabelRef) {
				return EvalLabelTarget(insn.Args[0]) + Eval(idx + 1);
			}
			if (Ic10Isa.IsConditionalBranch(op)) {
				int fallthrough = Eval(idx + 1);
				int taken = EvalLabelTarget(insn.GetBranchTargetOperand());
				return Math.Max(fallthrough, taken);
			}
			return Eval(idx + 1);
		}

		private int EvalLabelTarget(Ic10Operand target) {
			if (target != null && target.Kind == Ic10OperandKind.LabelRef && _labelMap.TryGetValue(target.Text, out int targetIdx)) {
				return Eval(targetIdx);
			}
			return 0;
		}
	}
}
