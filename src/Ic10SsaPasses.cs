// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>
/// SSA-based optimisation passes over <see cref="Ic10SsaGraph"/>:
/// Wegman-Zadeck Sparse Conditional Constant Propagation (SCCP) combined with
/// interval / finite / known-bits abstract interpretation, dominator-tree Global Value Numbering (GVN),
/// and Loop-Invariant Code Motion (LICM).
/// </summary>
internal static class Ic10SsaPasses {
	private static readonly HashSet<string> BooleanOps = new(StringComparer.Ordinal) {
		"seq", "sne", "slt", "sgt", "sle", "sge", "sap", "sna",
		"seqz", "snez", "sltz", "sgtz", "slez", "sgez", "sapz", "snaz",
		"snan", "snanz"
	};

	private static readonly HashSet<string> CommutativeGvnOps = new(StringComparer.Ordinal) {
		"add", "mul", "min", "max", "and", "or", "xor", "nor", "seq", "sne"
	};

	private static readonly Dictionary<string, Func<ValueFact, int?>> UnaryBranchDirections = new(StringComparer.Ordinal) {
		["beqz"] = a => EvalZeroEqualityDirection(a, branchIfEqual: true),
		["bnez"] = a => EvalZeroEqualityDirection(a, branchIfEqual: false),
		["bltz"] = a => EvalIntervalDirection(a.Max < 0.0, a.Min >= 0.0),
		["bgtz"] = a => EvalIntervalDirection(a.Min > 0.0, a.Max <= 0.0),
		["blez"] = a => EvalIntervalDirection(a.Max <= 0.0, a.Min > 0.0),
		["bgez"] = a => EvalIntervalDirection(a.Min >= 0.0, a.Max < 0.0),
		["bnan"] = _ => 0
	};

	private static readonly Dictionary<string, Func<ValueFact, ValueFact, int?>> BinaryBranchDirections = new(StringComparer.Ordinal) {
		["beq"] = (a, b) => EvalPairEqualityDirection(a, b, branchIfEqual: true),
		["bne"] = (a, b) => EvalPairEqualityDirection(a, b, branchIfEqual: false),
		["blt"] = (a, b) => EvalIntervalDirection(a.Max < b.Min, a.Min >= b.Max),
		["bgt"] = (a, b) => EvalIntervalDirection(a.Min > b.Max, a.Max <= b.Min),
		["ble"] = (a, b) => EvalIntervalDirection(a.Max <= b.Min, a.Min > b.Max),
		["bge"] = (a, b) => EvalIntervalDirection(a.Min >= b.Max, a.Max < b.Min)
	};

	/// <summary>Three-point SCCP abstract interpretation lattice state.</summary>
	internal enum LatticeState {
		Top,
		Known,
		Bottom
	}

	/// <summary>Abstract value fact combining constant, interval, finiteness, boolean, and known-bits domains.</summary>
	internal struct ValueFact : IEquatable<ValueFact> {
		public LatticeState State;
		public bool IsConst;
		public double ConstVal;
		public double Min;
		public double Max;
		public bool IsFinite;
		public bool IsBoolean;
		public ulong KnownZeros; // bits guaranteed 0 in 53-bit unsigned int representation
		public ulong KnownOnes;  // bits guaranteed 1 in 53-bit unsigned int representation

		public static ValueFact Top => new() { State = LatticeState.Top };
		public static ValueFact Bottom => new() { State = LatticeState.Bottom, Min = double.NegativeInfinity, Max = double.PositiveInfinity };

		/// <summary>Creates a constant lattice fact for <paramref name="v"/>.</summary>
		public static ValueFact FromConst(double v) {
			bool finite = !double.IsNaN(v) && !double.IsInfinity(v);
			ulong kz = 0UL;
			ulong ko = 0UL;
			if (finite && v >= 0.0 && v <= 9007199254740991.0 && Ic10Isa.AreNumbersEqual(Math.Truncate(v), v)) {
				ulong uv = (ulong)(long)v;
				ko = uv;
				kz = (~uv) & 0x1FFFFFFFFFFFFFUL;
			}
			return new ValueFact {
				State = LatticeState.Known,
				IsConst = true,
				ConstVal = v,
				Min = v,
				Max = v,
				IsFinite = finite,
				IsBoolean = Ic10Isa.IsZero(v) || Ic10Isa.AreNumbersEqual(v, 1.0),
				KnownZeros = kz,
				KnownOnes = ko
			};
		}

		/// <summary>Creates a bounded lattice fact for a boolean 0/1 result.</summary>
		public static ValueFact BooleanRange() => new() {
			State = LatticeState.Known,
			IsConst = false,
			Min = 0.0,
			Max = 1.0,
			IsFinite = true,
			IsBoolean = true,
			KnownZeros = (~1UL) & 0x1FFFFFFFFFFFFFUL,
			KnownOnes = 0UL
		};

		/// <summary>Creates a finite interval lattice fact spanning [<paramref name="min"/>, <paramref name="max"/>].</summary>
		public static ValueFact FiniteRange(double min, double max) => new() {
			State = LatticeState.Known,
			IsConst = false,
			Min = min,
			Max = max,
			IsFinite = !double.IsNaN(min) && !double.IsNaN(max) && !double.IsInfinity(min) && !double.IsInfinity(max),
			IsBoolean = false,
			KnownZeros = 0UL,
			KnownOnes = 0UL
		};

		/// <summary>Computes the lattice meet (join) of two value facts at a control-flow merge point.</summary>
		public static ValueFact Meet(ValueFact a, ValueFact b) {
			if (a.State == LatticeState.Top) return b;
			if (b.State == LatticeState.Top) return a;
			if (a.State == LatticeState.Bottom || b.State == LatticeState.Bottom) return Bottom;
			if (AreSameConst(a, b)) return a;
			if (!a.IsFinite || !b.IsFinite) return Bottom;

			return new ValueFact {
				State = LatticeState.Known,
				IsConst = false,
				Min = Math.Min(a.Min, b.Min),
				Max = Math.Max(a.Max, b.Max),
				IsFinite = true,
				IsBoolean = a.IsBoolean && b.IsBoolean,
				KnownZeros = a.KnownZeros & b.KnownZeros,
				KnownOnes = a.KnownOnes & b.KnownOnes
			};
		}

		private static bool AreSameConst(ValueFact a, ValueFact b) =>
			a.IsConst && b.IsConst && BitConverter.DoubleToInt64Bits(a.ConstVal) == BitConverter.DoubleToInt64Bits(b.ConstVal);

		/// <summary>Returns <c>true</c> if two lattice facts have identical kind, constant, and bounds.</summary>
		public bool Equals(ValueFact other) =>
			State == other.State
			&& IsConst == other.IsConst
			&& BitConverter.DoubleToInt64Bits(ConstVal) == BitConverter.DoubleToInt64Bits(other.ConstVal)
			&& BitConverter.DoubleToInt64Bits(Min) == BitConverter.DoubleToInt64Bits(other.Min)
			&& BitConverter.DoubleToInt64Bits(Max) == BitConverter.DoubleToInt64Bits(other.Max)
			&& IsFinite == other.IsFinite
			&& IsBoolean == other.IsBoolean
			&& KnownZeros == other.KnownZeros
			&& KnownOnes == other.KnownOnes;
	}

	/// <summary>Runs SCCP + Interval/Known-Bits, Dominator-Tree GVN, and LICM. Returns <c>true</c> if IR changed.</summary>
	public static bool Run(Ic10Program program) {
		Ic10SsaGraph ssa = Ic10SsaGraph.Build(program);
		if (ssa == null) return false;

		bool changed = RunSccpAndAbstractInterpretation(program, ssa);
		if (changed) {
			ssa = Ic10SsaGraph.Build(program);
			if (ssa == null) return true;
		}
		changed |= RunDominatorGvn(ssa);
		changed |= RunLicm(program, ssa);
		return changed;
	}

	/// <summary>Runs Wegman-Zadeck sparse conditional constant propagation with interval abstract interpretation.</summary>
	private static bool RunSccpAndAbstractInterpretation(Ic10Program program, Ic10SsaGraph ssa) {
		ValueFact[] facts = InitialiseFacts(ssa);
		bool[] execBlock = new bool[ssa.Blocks.Count];
		HashSet<(int From, int To)> execEdge = new();
		execBlock[0] = true;

		SolveSccpLattice(ssa, facts, execBlock, execEdge);
		return ApplySccpRewrites(program, ssa, facts, execBlock);
	}

	private static ValueFact[] InitialiseFacts(Ic10SsaGraph ssa) {
		ValueFact[] facts = new ValueFact[ssa.Values.Count];
		for (int i = 0; i < facts.Length; i++) {
			facts[i] = ssa.Values[i].IsOpaqueDef ? ValueFact.Bottom : ValueFact.Top;
		}
		return facts;
	}

	private static void SolveSccpLattice(
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		bool[] execBlock,
		HashSet<(int From, int To)> execEdge
	) {
		bool iterating = true;
		int guard = 0;
		while (iterating && guard++ < 48) {
			iterating = RunSccpIteration(ssa, facts, execBlock, execEdge);
		}
	}

	private static bool RunSccpIteration(
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		bool[] execBlock,
		HashSet<(int From, int To)> execEdge
	) {
		bool iterating = false;
		for (int b = 0; b < ssa.Blocks.Count; b++) {
			if (!execBlock[b]) continue;
			Ic10SsaGraph.BasicBlock blk = ssa.Blocks[b];
			iterating |= EvaluateBlockPhis(b, blk, facts, execEdge);
			iterating |= EvaluateBlockInstructions(b, blk, ssa, facts);
			iterating |= MarkOutgoingEdges(b, blk, ssa, facts, execBlock, execEdge);
		}
		return iterating;
	}

	private static bool EvaluateBlockPhis(
		int blockId,
		Ic10SsaGraph.BasicBlock blk,
		ValueFact[] facts,
		HashSet<(int From, int To)> execEdge
	) {
		bool changed = false;
		foreach (Ic10SsaGraph.PhiNode phi in blk.Phis.Values) {
			ValueFact merged = MergeExecutablePhiInputs(blockId, phi, facts, execEdge);
			if (!merged.Equals(facts[phi.ResultSsaId])) {
				facts[phi.ResultSsaId] = merged;
				changed = true;
			}
		}
		return changed;
	}

	private static ValueFact MergeExecutablePhiInputs(
		int blockId,
		Ic10SsaGraph.PhiNode phi,
		ValueFact[] facts,
		HashSet<(int From, int To)> execEdge
	) {
		ValueFact merged = ValueFact.Top;
		foreach (KeyValuePair<int, int> inc in phi.Incoming) {
			merged = MergeSinglePhiInput(merged, blockId, inc, facts, execEdge);
		}
		return merged;
	}

	private static ValueFact MergeSinglePhiInput(
		ValueFact current,
		int blockId,
		KeyValuePair<int, int> inc,
		ValueFact[] facts,
		HashSet<(int From, int To)> execEdge
	) => execEdge.Contains((inc.Key, blockId)) ? ValueFact.Meet(current, facts[inc.Value]) : current;

	private static bool EvaluateBlockInstructions(
		int blockId,
		Ic10SsaGraph.BasicBlock blk,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		bool changed = false;
		for (int i = 0; i < blk.Instructions.Count; i++) {
			if (!ssa.DefSsaId.TryGetValue((blockId, i), out int defId) || ssa.Values[defId].IsOpaqueDef) {
				continue;
			}
			ValueFact evaluated = EvaluateInstructionFact(blk.Instructions[i], blockId, i, ssa, facts);
			if (!evaluated.Equals(facts[defId])) {
				facts[defId] = evaluated;
				changed = true;
			}
		}
		return changed;
	}

	private static bool MarkOutgoingEdges(
		int blockId,
		Ic10SsaGraph.BasicBlock blk,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		bool[] execBlock,
		HashSet<(int From, int To)> execEdge
	) {
		if (blk.Successors.Count == 1) {
			return MarkEdge(blockId, blk.Successors[0], execBlock, execEdge);
		}
		if (blk.Successors.Count == 2 && blk.Instructions.Count > 0) {
			return MarkConditionalEdges(blockId, blk, ssa, facts, execBlock, execEdge);
		}
		bool changed = false;
		for (int s = 0; s < blk.Successors.Count; s++) {
			changed |= MarkEdge(blockId, blk.Successors[s], execBlock, execEdge);
		}
		return changed;
	}

	private static bool MarkConditionalEdges(
		int blockId,
		Ic10SsaGraph.BasicBlock blk,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		bool[] execBlock,
		HashSet<(int From, int To)> execEdge
	) {
		int termIdx = blk.Instructions.Count - 1;
		int? branchDir = EvaluateBranchDirection(blk.Instructions[termIdx], blockId, termIdx, ssa, facts);
		if (branchDir == 1) return MarkEdge(blockId, blk.Successors[0], execBlock, execEdge);
		if (branchDir == 0) return MarkEdge(blockId, blk.Successors[1], execBlock, execEdge);
		bool changed = MarkEdge(blockId, blk.Successors[0], execBlock, execEdge);
		changed |= MarkEdge(blockId, blk.Successors[1], execBlock, execEdge);
		return changed;
	}

	private static bool ApplySccpRewrites(
		Ic10Program program,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		bool[] execBlock
	) {
		bool changed = false;
		HashSet<int> toDeleteProgIdx = new();

		for (int b = 0; b < ssa.Blocks.Count; b++) {
			if (!execBlock[b]) continue;
			changed |= RewriteBlockFromFacts(b, ssa.Blocks[b], ssa, facts, toDeleteProgIdx);
		}

		if (toDeleteProgIdx.Count > 0) {
			RemoveDeletedInstructions(program, toDeleteProgIdx);
		}
		return changed;
	}

	private static bool RewriteBlockFromFacts(
		int blockId,
		Ic10SsaGraph.BasicBlock blk,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		HashSet<int> toDeleteProgIdx
	) {
		bool changed = false;
		for (int i = 0; i < blk.Instructions.Count; i++) {
			Ic10Instruction insn = blk.Instructions[i];
			if (insn.Keep) continue;

			changed |= ReplaceConstantReads(insn, blockId, i, ssa, facts);
			if (TryRewriteMulByZero(insn, blockId, i, ssa, facts)
				|| TryRewriteRedundantClamp(insn, blockId, i, ssa, facts)
				|| TryRewriteKnownBitsAnd(insn, blockId, i, ssa, facts)) {
				changed = true;
				continue;
			}
			changed |= TryRewriteBranchFromFacts(insn, blockId, i, blk.ProgramIndices[i], ssa, facts, toDeleteProgIdx);
		}
		return changed;
	}

	private static bool ReplaceConstantReads(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		bool changed = false;
		int startRead = Ic10Isa.WritesFirstArg(insn.Opcode) ? 1 : 0;
		bool isBranch = Ic10Isa.IsBranchOrJump(insn.Opcode);
		for (int a = startRead; a < insn.Args.Count; a++) {
			if (isBranch && a == insn.Args.Count - 1) continue;
			if (!insn.Args[a].IsRegister0To15 || !ssa.UseSsaId.TryGetValue((blockId, insnIdx, a), out int useId)) continue;

			ValueFact f = facts[useId];
			if (f.State == LatticeState.Known && f.IsConst && f.IsFinite) {
				insn.Args[a] = Ic10Operand.FromNumber(f.ConstVal);
				changed = true;
			}
		}
		return changed;
	}

	private static bool TryRewriteMulByZero(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		if (insn.Opcode != "mul" || insn.Args.Count != 3 || !insn.Args[0].IsRegister0To15) return false;
		bool rightZero = insn.Args[2].IsNumber && Ic10Isa.IsZero(insn.Args[2].NumberValue)
			&& GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts).IsFinite;
		bool leftZero = insn.Args[1].IsNumber && Ic10Isa.IsZero(insn.Args[1].NumberValue)
			&& GetOperandFact(insn.Args[2], blockId, insnIdx, 2, ssa, facts).IsFinite;
		if (!rightZero && !leftZero) return false;

		insn.Opcode = "move";
		insn.Args = new List<Ic10Operand> { insn.Args[0], Ic10Operand.FromNumber(0.0) };
		return true;
	}

	private static bool TryRewriteRedundantClamp(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		if (insn.Opcode != "clamp" || insn.Args.Count != 4 || !insn.Args[2].IsNumber || !insn.Args[3].IsNumber) {
			return false;
		}
		ValueFact xf = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		if (xf.State != LatticeState.Known || !xf.IsFinite) return false;
		if (xf.Min < insn.Args[2].NumberValue || xf.Max > insn.Args[3].NumberValue) return false;

		insn.Opcode = "move";
		insn.Args = new List<Ic10Operand> { insn.Args[0], insn.Args[1] };
		return true;
	}

	private static bool TryRewriteKnownBitsAnd(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		if (insn.Opcode != "and" || insn.Args.Count != 3 || !insn.Args[2].IsNumber) return false;
		double mv = insn.Args[2].NumberValue;
		if (mv < 0.0 || mv > 9007199254740991.0 || !Ic10Isa.AreNumbersEqual(Math.Truncate(mv), mv)) return false;

		ulong mask = (ulong)(long)mv;
		ulong clearedByMask = (~mask) & 0x1FFFFFFFFFFFFFUL;
		ValueFact xf = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		if (xf.State != LatticeState.Known || !xf.IsFinite || (xf.KnownZeros & clearedByMask) != clearedByMask) {
			return false;
		}

		insn.Opcode = "move";
		insn.Args = new List<Ic10Operand> { insn.Args[0], insn.Args[1] };
		return true;
	}

	private static bool TryRewriteBranchFromFacts(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		int progIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		HashSet<int> toDeleteProgIdx
	) {
		if (!Ic10Isa.IsConditionalBranch(insn.Opcode) || Ic10Isa.IsCall(insn.Opcode)) return false;
		int? dir = EvaluateBranchDirection(insn, blockId, insnIdx, ssa, facts);
		if (dir == 1) {
			Ic10Operand target = insn.Args[insn.Args.Count - 1];
			insn.Opcode = "j";
			insn.Args = new List<Ic10Operand> { target };
			return true;
		}
		if (dir == 0) {
			toDeleteProgIdx.Add(progIdx);
			return true;
		}
		return false;
	}

	private static void RemoveDeletedInstructions(Ic10Program program, HashSet<int> toDeleteProgIdx) {
		List<Ic10Instruction> kept = new(program.Instructions.Count);
		for (int i = 0; i < program.Instructions.Count; i++) {
			if (!toDeleteProgIdx.Contains(i)) kept.Add(program.Instructions[i]);
		}
		program.Instructions = kept;
	}

	/// <summary>Runs dominator-tree global value numbering to eliminate redundant pure computations.</summary>
	private static bool RunDominatorGvn(Ic10SsaGraph ssa) {
		bool changed = false;
		Dictionary<string, (int SsaId, int OrigReg)> exprTable = new(StringComparer.Ordinal);
		VisitGvnBlock(0, ssa, exprTable, ref changed);
		return changed;
	}

	/// <summary>Recursively visits <paramref name="blockId"/> in dominator-tree order with a scoped GVN table.</summary>
	private static void VisitGvnBlock(
		int blockId,
		Ic10SsaGraph ssa,
		Dictionary<string, (int SsaId, int OrigReg)> exprTable,
		ref bool changed
	) {
		Ic10SsaGraph.BasicBlock blk = ssa.Blocks[blockId];
		List<string> addedKeys = new();

		for (int i = 0; i < blk.Instructions.Count; i++) {
			changed |= ProcessGvnInstruction(blk.Instructions[i], blockId, i, ssa, exprTable, addedKeys);
		}

		for (int c = 0; c < blk.DomChildren.Count; c++) {
			VisitGvnBlock(blk.DomChildren[c], ssa, exprTable, ref changed);
		}

		for (int k = 0; k < addedKeys.Count; k++) {
			exprTable.Remove(addedKeys[k]);
		}
	}

	private static bool ProcessGvnInstruction(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		Dictionary<string, (int SsaId, int OrigReg)> exprTable,
		List<string> addedKeys
	) {
		if (!IsGvnCandidate(insn) || !ssa.DefSsaId.TryGetValue((blockId, insnIdx), out int defSsaId)) {
			return false;
		}
		string key = BuildCanonicalGvnKey(insn, blockId, insnIdx, ssa);
		if (key == null) return false;

		if (exprTable.TryGetValue(key, out var existing)) {
			if (ssa.LiveRegSsaAtInsn.TryGetValue((blockId, insnIdx, existing.OrigReg), out int curSsaInReg)
				&& curSsaInReg == existing.SsaId) {
				insn.Opcode = "move";
				insn.Args = new List<Ic10Operand> { insn.Args[0], Ic10Operand.FromRegister(existing.OrigReg) };
				return true;
			}
			return false;
		}

		exprTable[key] = (defSsaId, insn.Args[0].RegisterIndex);
		addedKeys.Add(key);
		return false;
	}

	private static bool IsGvnCandidate(Ic10Instruction insn) =>
		!insn.Keep
		&& Ic10Isa.IsPure(insn.Opcode)
		&& insn.Opcode != "move"
		&& insn.Opcode != "ins"
		&& insn.Args.Count >= 2
		&& insn.Args[0].IsRegister0To15;

	/// <summary>Hoists pure loop-invariant instructions out of single-preheader natural loops when safe.</summary>
	private static bool RunLicm(Ic10Program program, Ic10SsaGraph ssa) {
		if (ssa.Loops.Count == 0) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		for (int l = 0; l < ssa.Loops.Count; l++) {
			if (TryHoistFromLoop(program, ssa, ssa.Loops[l], liveness)) {
				return true;
			}
		}
		return false;
	}

	private static bool TryHoistFromLoop(
		Ic10Program program,
		Ic10SsaGraph ssa,
		Ic10SsaGraph.NaturalLoop loop,
		Ic10Cfg.LivenessInfo liveness
	) {
		if (loop.PreheaderId < 0) return false;
		Ic10SsaGraph.BasicBlock preheader = ssa.Blocks[loop.PreheaderId];
		if (preheader.ProgramIndices.Count == 0) return false;

		int[] writeCountInLoop = CountLoopRegisterWrites(ssa, loop);
		Ic10SsaGraph.BasicBlock header = ssa.Blocks[loop.HeaderId];
		int preLastProgIdx = preheader.ProgramIndices[preheader.ProgramIndices.Count - 1];

		for (int i = 0; i < header.Instructions.Count; i++) {
			if (TryHoistHeaderInstruction(program, ssa, loop, header, i, writeCountInLoop, preLastProgIdx, liveness)) {
				return true;
			}
		}
		return false;
	}

	private static int[] CountLoopRegisterWrites(Ic10SsaGraph ssa, Ic10SsaGraph.NaturalLoop loop) {
		int[] writeCountInLoop = new int[16];
		foreach (int bId in loop.BodyBlocks) {
			AccumulateBlockWriteCounts(ssa.Blocks[bId].Instructions, writeCountInLoop);
		}
		return writeCountInLoop;
	}

	private static void AccumulateBlockWriteCounts(List<Ic10Instruction> insns, int[] writeCountInLoop) {
		for (int i = 0; i < insns.Count; i++) {
			uint wm = insns[i].GetWriteMask() & Ic10Isa.AllGeneralRegistersMask;
			for (int r = 0; r < 16; r++) {
				if ((wm & (1u << r)) != 0u) writeCountInLoop[r]++;
			}
			if (Ic10Isa.IsCall(insns[i].Opcode)) {
				for (int r = 0; r < 16; r++) writeCountInLoop[r] += 2;
			}
		}
	}

	private static bool TryHoistHeaderInstruction(
		Ic10Program program,
		Ic10SsaGraph ssa,
		Ic10SsaGraph.NaturalLoop loop,
		Ic10SsaGraph.BasicBlock header,
		int insnIdx,
		int[] writeCountInLoop,
		int preLastProgIdx,
		Ic10Cfg.LivenessInfo liveness
	) {
		Ic10Instruction insn = header.Instructions[insnIdx];
		if (!IsLicmCandidate(insn, writeCountInLoop, preLastProgIdx, liveness)) return false;
		if (!AreAllReadsLoopInvariant(insn, loop, insnIdx, ssa)) return false;

		int srcProgIdx = header.ProgramIndices[insnIdx];
		Ic10Instruction preLast = program.Instructions[preLastProgIdx];
		int insertProgIdx = Ic10Isa.IsTerminator(preLast.Opcode) ? preLastProgIdx : (preLastProgIdx + 1);
		if (insertProgIdx == srcProgIdx) return false;

		Ic10Instruction hoisted = insn.Clone();
		program.Instructions.RemoveAt(srcProgIdx);
		if (insertProgIdx > srcProgIdx) insertProgIdx--;
		program.Instructions.Insert(insertProgIdx, hoisted);
		return true;
	}

	private static bool IsLicmCandidate(
		Ic10Instruction insn,
		int[] writeCountInLoop,
		int preLastProgIdx,
		Ic10Cfg.LivenessInfo liveness
	) {
		if (insn.Keep || !Ic10Isa.IsPure(insn.Opcode) || insn.Opcode == "ins") return false;
		if (insn.Args.Count < 2 || !insn.Args[0].IsRegister0To15) return false;
		int dstReg = insn.Args[0].RegisterIndex;
		return writeCountInLoop[dstReg] == 1 && (liveness.LiveOut[preLastProgIdx] & (1u << dstReg)) == 0u;
	}

	private static bool AreAllReadsLoopInvariant(
		Ic10Instruction insn,
		Ic10SsaGraph.NaturalLoop loop,
		int insnIdx,
		Ic10SsaGraph ssa
	) {
		for (int a = 1; a < insn.Args.Count; a++) {
			Ic10Operand op = insn.Args[a];
			if (op.IsNumber) continue;
			if (!op.IsRegister0To15 || !ssa.UseSsaId.TryGetValue((loop.HeaderId, insnIdx, a), out int useId)) {
				return false;
			}
			int defBlk = ssa.Values[useId].DefBlockId;
			if (defBlk >= 0 && loop.BodyBlocks.Contains(defBlk)) {
				return false;
			}
		}
		return true;
	}

	/// <summary>Abstractly evaluates a single instruction's output lattice fact from its operand facts.</summary>
	private static ValueFact EvaluateInstructionFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		string op = insn.Opcode;
		if (op == "move" && insn.Args.Count == 2) {
			return GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		}
		if (BooleanOps.Contains(op)) {
			return EvaluateBooleanOpFact(insn, blockId, insnIdx, ssa, facts);
		}
		return insn.Args.Count switch {
			2 => EvaluateUnaryFact(insn, blockId, insnIdx, ssa, facts),
			3 => EvaluateBinaryFact(insn, blockId, insnIdx, ssa, facts),
			4 => EvaluateTernaryFact(insn, blockId, insnIdx, ssa, facts),
			_ => ValueFact.Bottom
		};
	}

	private static ValueFact EvaluateBooleanOpFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) => insn.Args.Count switch {
		2 => EvaluateUnaryBooleanFact(insn, blockId, insnIdx, ssa, facts),
		3 => EvaluateBinaryBooleanFact(insn, blockId, insnIdx, ssa, facts),
		_ => ValueFact.BooleanRange()
	};

	private static ValueFact EvaluateUnaryBooleanFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		ValueFact a = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		if (a.State == LatticeState.Top) return ValueFact.Top;
		if (a.IsConst && Ic10Isa.TryEvalUnary(insn.Opcode, a.ConstVal, out double c)) return ValueFact.FromConst(c);
		return ValueFact.BooleanRange();
	}

	private static ValueFact EvaluateBinaryBooleanFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		ValueFact a = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		ValueFact b = GetOperandFact(insn.Args[2], blockId, insnIdx, 2, ssa, facts);
		if (a.State == LatticeState.Top || b.State == LatticeState.Top) return ValueFact.Top;
		if (a.IsConst && b.IsConst && Ic10Isa.TryEvalBinary(insn.Opcode, a.ConstVal, b.ConstVal, out double c)) {
			return ValueFact.FromConst(c);
		}
		return ValueFact.BooleanRange();
	}

	private static ValueFact EvaluateUnaryFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		ValueFact a = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		if (a.State == LatticeState.Top) return ValueFact.Top;
		if (a.IsConst && Ic10Isa.TryEvalUnary(insn.Opcode, a.ConstVal, out double c)) return ValueFact.FromConst(c);
		if (!a.IsFinite) return ValueFact.Bottom;

		return insn.Opcode switch {
			"abs" => EvaluateAbsRange(a),
			"sqrt" when a.Min >= 0.0 => ValueFact.FiniteRange(Math.Sqrt(a.Min), Math.Sqrt(a.Max)),
			"sgn" => ValueFact.FiniteRange(SignOf(a.Min), SignOf(a.Max)),
			_ => ValueFact.Bottom
		};
	}

	private static ValueFact EvaluateAbsRange(ValueFact a) {
		double maxAbs = Math.Max(Math.Abs(a.Min), Math.Abs(a.Max));
		double minAbs = (a.Min <= 0.0 && a.Max >= 0.0) ? 0.0 : Math.Min(Math.Abs(a.Min), Math.Abs(a.Max));
		return ValueFact.FiniteRange(minAbs, maxAbs);
	}

	private static double SignOf(double value) {
		if (value > 0.0) return 1.0;
		if (value < 0.0) return -1.0;
		return 0.0;
	}

	private static ValueFact EvaluateBinaryFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		ValueFact a = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		ValueFact b = GetOperandFact(insn.Args[2], blockId, insnIdx, 2, ssa, facts);
		if (a.State == LatticeState.Top || b.State == LatticeState.Top) return ValueFact.Top;
		if (a.IsConst && b.IsConst && Ic10Isa.TryEvalBinary(insn.Opcode, a.ConstVal, b.ConstVal, out double c)) {
			return ValueFact.FromConst(c);
		}
		if (!a.IsFinite || !b.IsFinite) return ValueFact.Bottom;

		return insn.Opcode switch {
			"add" => ValueFact.FiniteRange(a.Min + b.Min, a.Max + b.Max),
			"sub" => ValueFact.FiniteRange(a.Min - b.Max, a.Max - b.Min),
			"min" => ValueFact.FiniteRange(Math.Min(a.Min, b.Min), Math.Min(a.Max, b.Max)),
			"max" => ValueFact.FiniteRange(Math.Max(a.Min, b.Min), Math.Max(a.Max, b.Max)),
			"mul" => EvaluateMulRange(a, b),
			"and" => EvaluateAndFact(a, b),
			_ => ValueFact.Bottom
		};
	}

	private static ValueFact EvaluateMulRange(ValueFact a, ValueFact b) {
		double p1 = a.Min * b.Min;
		double p2 = a.Min * b.Max;
		double p3 = a.Max * b.Min;
		double p4 = a.Max * b.Max;
		return ValueFact.FiniteRange(Math.Min(Math.Min(p1, p2), Math.Min(p3, p4)), Math.Max(Math.Max(p1, p2), Math.Max(p3, p4)));
	}

	private static ValueFact EvaluateAndFact(ValueFact a, ValueFact b) {
		// Two's-complement 54-bit AND is non-negative only when at least one operand is non-negative.
		double minVal = (a.Min >= 0.0 || b.Min >= 0.0) ? 0.0 : -9007199254740992.0;
		return new ValueFact {
			State = LatticeState.Known,
			IsFinite = true,
			IsBoolean = a.IsBoolean || b.IsBoolean || (b.IsConst && Ic10Isa.AreNumbersEqual(b.ConstVal, 1.0)),
			Min = minVal,
			Max = 9007199254740991.0,
			KnownZeros = a.KnownZeros | b.KnownZeros,
			KnownOnes = a.KnownOnes & b.KnownOnes
		};
	}

	private static ValueFact EvaluateTernaryFact(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		ValueFact a = GetOperandFact(insn.Args[1], blockId, insnIdx, 1, ssa, facts);
		ValueFact b = GetOperandFact(insn.Args[2], blockId, insnIdx, 2, ssa, facts);
		ValueFact c = GetOperandFact(insn.Args[3], blockId, insnIdx, 3, ssa, facts);
		if (a.State == LatticeState.Top || b.State == LatticeState.Top || c.State == LatticeState.Top) {
			return ValueFact.Top;
		}
		return insn.Opcode switch {
			"clamp" => EvaluateClampFact(a, b, c),
			"select" => EvaluateSelectFact(a, b, c),
			"ext" => EvaluateExtFact(c),
			_ => ValueFact.Bottom
		};
	}

	private static ValueFact EvaluateSelectFact(ValueFact cond, ValueFact whenTrue, ValueFact whenFalse) {
		if (!cond.IsConst) return ValueFact.Meet(whenTrue, whenFalse);
		return !Ic10Isa.IsZero(cond.ConstVal) ? whenTrue : whenFalse;
	}

	private static ValueFact EvaluateClampFact(ValueFact a, ValueFact b, ValueFact c) {
		if (!b.IsConst || !c.IsConst || !b.IsFinite || !c.IsFinite || b.ConstVal > c.ConstVal) {
			return ValueFact.Bottom;
		}
		if (a.IsConst && a.IsFinite) {
			return ValueFact.FromConst(Math.Min(Math.Max(a.ConstVal, b.ConstVal), c.ConstVal));
		}
		if (!a.IsFinite) return ValueFact.Bottom;
		double lo = Math.Min(Math.Max(a.Min, b.ConstVal), c.ConstVal);
		double hi = Math.Min(Math.Max(a.Max, b.ConstVal), c.ConstVal);
		return ValueFact.FiniteRange(lo, hi);
	}

	private static ValueFact EvaluateExtFact(ValueFact widthFact) {
		if (!widthFact.IsConst || widthFact.ConstVal < 1.0 || widthFact.ConstVal > 53.0) {
			return ValueFact.Bottom;
		}
		int width = (int)widthFact.ConstVal;
		ulong maxVal = width == 53 ? 9007199254740991UL : ((1UL << width) - 1UL);
		return new ValueFact {
			State = LatticeState.Known,
			IsFinite = true,
			IsBoolean = width == 1,
			Min = 0.0,
			Max = maxVal,
			KnownZeros = (~maxVal) & 0x1FFFFFFFFFFFFFUL,
			KnownOnes = 0UL
		};
	}

	/// <summary>Determines if a conditional branch outcome is statically known (1 = taken, 0 = fallthrough, null = unknown).</summary>
	private static int? EvaluateBranchDirection(
		Ic10Instruction br,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts
	) {
		if (br.Args.Count == 2 && UnaryBranchDirections.TryGetValue(br.Opcode, out Func<ValueFact, int?> uEval)) {
			ValueFact a = GetOperandFact(br.Args[0], blockId, insnIdx, 0, ssa, facts);
			return IsKnownFinite(a) ? uEval(a) : null;
		}
		if (br.Args.Count == 3 && BinaryBranchDirections.TryGetValue(br.Opcode, out Func<ValueFact, ValueFact, int?> bEval)) {
			return EvaluateBinaryBranchDirection(br, blockId, insnIdx, ssa, facts, bEval);
		}
		return null;
	}

	private static int? EvaluateBinaryBranchDirection(
		Ic10Instruction br,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		ValueFact[] facts,
		Func<ValueFact, ValueFact, int?> bEval
	) {
		ValueFact a = GetOperandFact(br.Args[0], blockId, insnIdx, 0, ssa, facts);
		ValueFact b = GetOperandFact(br.Args[1], blockId, insnIdx, 1, ssa, facts);
		return IsKnownFinite(a) && IsKnownFinite(b) ? bEval(a, b) : null;
	}

	private static bool IsKnownFinite(ValueFact f) => f.State == LatticeState.Known && f.IsFinite;

	private static int? EvalZeroEqualityDirection(ValueFact a, bool branchIfEqual) {
		if (a.IsConst) {
			bool taken = branchIfEqual == Ic10Isa.IsZero(a.ConstVal);
			return taken ? 1 : 0;
		}
		if (a.Min > 0.0 || a.Max < 0.0) {
			return branchIfEqual ? 0 : 1;
		}
		return null;
	}

	private static int? EvalPairEqualityDirection(ValueFact a, ValueFact b, bool branchIfEqual) {
		if (a.IsConst && b.IsConst) {
			bool taken = branchIfEqual == Ic10Isa.AreNumbersEqual(a.ConstVal, b.ConstVal);
			return taken ? 1 : 0;
		}
		if (a.Max < b.Min || a.Min > b.Max) {
			return branchIfEqual ? 0 : 1;
		}
		return null;
	}

	private static int? EvalIntervalDirection(bool definitelyTaken, bool definitelyFallthrough) {
		if (definitelyTaken) return 1;
		if (definitelyFallthrough) return 0;
		return null;
	}

	/// <summary>Resolves the current lattice fact for an operand from either a literal or its SSA use value.</summary>
	private static ValueFact GetOperandFact(Ic10Operand op, int blockId, int insnIdx, int argIdx, Ic10SsaGraph ssa, ValueFact[] facts) {
		if (op.IsNumber) return ValueFact.FromConst(op.NumberValue);
		if (op.IsRegister0To15 && ssa.UseSsaId.TryGetValue((blockId, insnIdx, argIdx), out int id)) {
			return facts[id];
		}
		return ValueFact.Bottom;
	}

	/// <summary>Marks CFG edge (<paramref name="from"/> -> <paramref name="to"/>) executable and returns <c>true</c> if newly discovered.</summary>
	private static bool MarkEdge(int from, int to, bool[] execBlock, HashSet<(int, int)> execEdge) {
		bool added = execEdge.Add((from, to));
		if (!execBlock[to]) {
			execBlock[to] = true;
			added = true;
		}
		return added;
	}

	/// <summary>Builds a canonical GVN expression key (commuting operand order for symmetric opcodes).</summary>
	private static string BuildCanonicalGvnKey(Ic10Instruction insn, int blockId, int insnIdx, Ic10SsaGraph ssa) {
		if (!TryCollectGvnArgKeys(insn, blockId, insnIdx, ssa, out List<string> argKeys)) return null;

		if (CommutativeGvnOps.Contains(insn.Opcode) && argKeys.Count == 2 && string.CompareOrdinal(argKeys[0], argKeys[1]) > 0) {
			(argKeys[0], argKeys[1]) = (argKeys[1], argKeys[0]);
		}

		StringBuilder sb = new(insn.Opcode);
		for (int i = 0; i < argKeys.Count; i++) {
			sb.Append('|').Append(argKeys[i]);
		}
		return sb.ToString();
	}

	private static bool TryCollectGvnArgKeys(
		Ic10Instruction insn,
		int blockId,
		int insnIdx,
		Ic10SsaGraph ssa,
		out List<string> argKeys
	) {
		argKeys = new List<string>(insn.Args.Count - 1);
		for (int a = 1; a < insn.Args.Count; a++) {
			Ic10Operand op = insn.Args[a];
			if (op.IsNumber) {
				argKeys.Add("N:" + BitConverter.DoubleToInt64Bits(op.NumberValue));
			} else if (op.IsRegister0To15 && ssa.UseSsaId.TryGetValue((blockId, insnIdx, a), out int id)) {
				argKeys.Add("V:" + id);
			} else {
				return false;
			}
		}
		return true;
	}
}
