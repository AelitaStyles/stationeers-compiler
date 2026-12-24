// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Stationeers.Compiler;

/// <summary>
/// Dataflow optimisation passes on <see cref="Ic10Program"/>: local constant/copy propagation,
/// compile-time constant folding, algebraic simplification, constant branch folding, and
/// liveness-driven dead-store elimination.
/// </summary>
internal static class Ic10DataflowPasses {
	private static readonly Dictionary<string, Func<double, bool>> UnaryBranchEvaluators = new(StringComparer.Ordinal) {
		["beqz"] = a => Ic10Isa.IsZero(a),
		["bnez"] = a => !Ic10Isa.IsZero(a),
		["bltz"] = a => a < 0.0,
		["bgtz"] = a => a > 0.0,
		["blez"] = a => a <= 0.0,
		["bgez"] = a => a >= 0.0,
		["bnan"] = a => double.IsNaN(a)
	};

	private static readonly Dictionary<string, Func<double, double, bool>> BinaryBranchEvaluators = new(StringComparer.Ordinal) {
		["beq"] = (a, b) => Ic10Isa.AreNumbersEqual(a, b),
		["bne"] = (a, b) => !Ic10Isa.AreNumbersEqual(a, b),
		["blt"] = (a, b) => a < b,
		["bgt"] = (a, b) => a > b,
		["ble"] = (a, b) => a <= b,
		["bge"] = (a, b) => a >= b
	};

	/// <summary>Runs all dataflow passes once; returns <c>true</c> if the program changed.</summary>
	public static bool Run(Ic10Program program) {
		bool changed = false;
		changed |= PropagateAndFoldBlocks(program);
		changed |= EliminateDeadStores(program);
		return changed;
	}

	/// <summary>
	/// Performs intra-block constant propagation, copy propagation, constant folding, algebraic
	/// identities, and constant branch folding.
	/// </summary>
	private static bool PropagateAndFoldBlocks(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		bool changed = false;
		Dictionary<int, double> knownConst = new();
		Dictionary<int, int> knownCopy = new();

		int i = 0;
		while (i < insns.Count) {
			Ic10Instruction insn = insns[i];
			if (insn.IsLabel) {
				ClearFacts(knownConst, knownCopy);
				i++;
				continue;
			}

			changed |= SubstituteKnownOperands(program, insn, knownConst, knownCopy);
			if (ProcessPureInstruction(program, insns, i, ref changed)) {
				continue;
			}
			if (ProcessConstantBranch(program, insns, i, knownConst, knownCopy, ref changed, out bool removed)) {
				if (!removed) i++;
				continue;
			}

			UpdateDataflowState(insn, knownConst, knownCopy);
			i++;
		}

		return changed;
	}

	private static void ClearFacts(Dictionary<int, double> knownConst, Dictionary<int, int> knownCopy) {
		knownConst.Clear();
		knownCopy.Clear();
	}

	private static bool SubstituteKnownOperands(
		Ic10Program program,
		Ic10Instruction insn,
		Dictionary<int, double> knownConst,
		Dictionary<int, int> knownCopy
	) {
		if (program.HasIndirectRegisters || program.HasDynamicJumps || insn.Keep) {
			return false;
		}
		bool changed = false;
		int startArg = Ic10Isa.WritesFirstArg(insn.Opcode) ? 1 : 0;
		bool isJumpTargetLast = Ic10Isa.IsBranchOrJump(insn.Opcode);
		for (int a = startArg; a < insn.Args.Count; a++) {
			if (isJumpTargetLast && a == insn.Args.Count - 1) continue;
			changed |= TrySubstituteOperand(insn.Args, a, knownConst, knownCopy);
		}
		return changed;
	}

	private static bool TrySubstituteOperand(
		List<Ic10Operand> args,
		int argIdx,
		Dictionary<int, double> knownConst,
		Dictionary<int, int> knownCopy
	) {
		Ic10Operand arg = args[argIdx];
		if (!arg.IsRegister0To15) return false;

		if (knownConst.TryGetValue(arg.RegisterIndex, out double cVal) && !double.IsNaN(cVal) && !double.IsInfinity(cVal)) {
			args[argIdx] = Ic10Operand.FromNumber(cVal);
			return true;
		}
		if (knownCopy.TryGetValue(arg.RegisterIndex, out int srcReg)) {
			args[argIdx] = Ic10Operand.FromRegister(srcReg);
			return true;
		}
		return false;
	}

	private static bool ProcessPureInstruction(
		Ic10Program program,
		List<Ic10Instruction> insns,
		int index,
		ref bool changed
	) {
		Ic10Instruction insn = insns[index];
		if (insn.Keep || !Ic10Isa.IsPure(insn.Opcode) || insn.Args.Count < 2 || !insn.Args[0].IsRegister0To15) {
			return false;
		}

		if (TryFoldPureInstruction(insn, out double folded)) {
			RewriteToMove(insn, insn.Args[0], Ic10Operand.FromNumber(folded));
			changed = true;
		} else if (TrySimplifyAlgebraic(insn)) {
			changed = true;
		}

		if (!program.HasDynamicJumps && IsSelfMove(insn)) {
			insns.RemoveAt(index);
			changed = true;
			return true;
		}
		return false;
	}

	private static bool IsSelfMove(Ic10Instruction insn) =>
		insn.Opcode == "move"
		&& insn.Args.Count == 2
		&& insn.Args[0].Kind == Ic10OperandKind.Register
		&& insn.Args[1].Kind == Ic10OperandKind.Register
		&& insn.Args[0].RegisterIndex == insn.Args[1].RegisterIndex;

	private static bool ProcessConstantBranch(
		Ic10Program program,
		List<Ic10Instruction> insns,
		int index,
		Dictionary<int, double> knownConst,
		Dictionary<int, int> knownCopy,
		ref bool changed,
		out bool removed
	) {
		removed = false;
		Ic10Instruction insn = insns[index];
		if (insn.Keep || !Ic10Isa.IsConditionalBranch(insn.Opcode) || Ic10Isa.IsCall(insn.Opcode)) {
			return false;
		}
		if (!TryEvaluateConstantBranch(insn, out bool alwaysTaken)) {
			return false;
		}

		if (alwaysTaken) {
			Ic10Operand target = insn.Args[insn.Args.Count - 1];
			insn.Opcode = Ic10Isa.IsRelativeJump(insn.Opcode) ? "jr" : "j";
			insn.Args = new List<Ic10Operand> { target };
			changed = true;
			ClearFacts(knownConst, knownCopy);
			return true;
		}

		if (!program.HasDynamicJumps) {
			insns.RemoveAt(index);
			changed = true;
			removed = true;
			ClearFacts(knownConst, knownCopy);
			return true;
		}
		return false;
	}

	private static void UpdateDataflowState(
		Ic10Instruction insn,
		Dictionary<int, double> knownConst,
		Dictionary<int, int> knownCopy
	) {
		if (Ic10Isa.IsTerminator(insn.Opcode) || Ic10Isa.IsCall(insn.Opcode) || insn.Opcode == "yield" || insn.Opcode == "sleep") {
			ClearFacts(knownConst, knownCopy);
			return;
		}

		uint written = insn.GetWriteMask();
		if (written == 0u) return;

		InvalidateWritten(written, knownConst, knownCopy);
		RecordMoveFact(insn, knownConst, knownCopy);
	}

	private static void RecordMoveFact(
		Ic10Instruction insn,
		Dictionary<int, double> knownConst,
		Dictionary<int, int> knownCopy
	) {
		if (insn.Opcode != "move" || insn.Args.Count != 2 || !insn.Args[0].IsRegister0To15) {
			return;
		}
		int dstReg = insn.Args[0].RegisterIndex;
		if (insn.Args[1].IsNumber) {
			knownConst[dstReg] = insn.Args[1].NumberValue;
		} else if (insn.Args[1].IsRegister0To15 && insn.Args[1].RegisterIndex != dstReg) {
			knownCopy[dstReg] = insn.Args[1].RegisterIndex;
		}
	}

	/// <summary>Clears constant and copy facts for any register written in <paramref name="writeMask"/>.</summary>
	private static void InvalidateWritten(uint writeMask, Dictionary<int, double> knownConst, Dictionary<int, int> knownCopy) {
		for (int r = 0; r < 16; r++) {
			if ((writeMask & (1u << r)) == 0u) continue;
			knownConst.Remove(r);
			knownCopy.Remove(r);
			RemoveCopiesTargeting(knownCopy, r);
		}
	}

	private static void RemoveCopiesTargeting(Dictionary<int, int> knownCopy, int sourceReg) {
		List<int> stale = null;
		foreach (var kvp in knownCopy) {
			if (kvp.Value == sourceReg) {
				stale ??= new List<int>();
				stale.Add(kvp.Key);
			}
		}
		if (stale != null) {
			for (int s = 0; s < stale.Count; s++) knownCopy.Remove(stale[s]);
		}
	}

	/// <summary>Evaluates a pure instruction with all-constant inputs at compile time.</summary>
	private static bool TryFoldPureInstruction(Ic10Instruction insn, out double result) {
		result = 0.0;
		List<Ic10Operand> args = insn.Args;

		if (args.Count == 2 && args[1].IsNumber) {
			return Ic10Isa.TryEvalUnary(insn.Opcode, args[1].NumberValue, out result);
		}
		if (args.Count == 3 && args[1].IsNumber && args[2].IsNumber) {
			return Ic10Isa.TryEvalBinary(insn.Opcode, args[1].NumberValue, args[2].NumberValue, out result);
		}
		if (args.Count == 4 && args[1].IsNumber && args[2].IsNumber && args[3].IsNumber) {
			return Ic10Isa.TryEvalTernary(insn.Opcode, args[1].NumberValue, args[2].NumberValue, args[3].NumberValue, out result);
		}

		return false;
	}

	/// <summary>Applies exact algebraic identities (e.g. <c>add r x 0</c>, <c>mul r x 1</c>) in place.</summary>
	private static bool TrySimplifyAlgebraic(Ic10Instruction insn) {
		if (insn.Args.Count == 3 && TryMatchBinaryIdentity(insn.Opcode, insn.Args[1], insn.Args[2], out Ic10Operand kept)) {
			RewriteToMove(insn, insn.Args[0], kept);
			return true;
		}
		if (insn.Opcode == "select" && insn.Args.Count == 4 && insn.Args[1].IsNumber) {
			Ic10Operand chosen = !Ic10Isa.IsZero(insn.Args[1].NumberValue) ? insn.Args[2] : insn.Args[3];
			RewriteToMove(insn, insn.Args[0], chosen);
			return true;
		}
		return false;
	}

	private static bool TryMatchBinaryIdentity(string op, Ic10Operand a, Ic10Operand b, out Ic10Operand kept) {
		kept = null;
		// Note: `or` and `xor` with 0 truncate fractional doubles to 54-bit integers in Stationeers IC10,
		// so they must not be rewritten to `move`.
		if (op == "add") return TryMatchNeutral(a, b, 0.0, commutative: true, out kept);
		if (op == "sub") return TryMatchNeutral(a, b, 0.0, commutative: false, out kept);
		if (op == "mul") return TryMatchNeutral(a, b, 1.0, commutative: true, out kept);
		if (op == "div") return TryMatchNeutral(a, b, 1.0, commutative: false, out kept);
		return false;
	}

	private static bool TryMatchNeutral(Ic10Operand a, Ic10Operand b, double identity, bool commutative, out Ic10Operand kept) {
		if (b.IsNumber && Ic10Isa.AreNumbersEqual(b.NumberValue, identity)) {
			kept = a;
			return true;
		}
		if (commutative && a.IsNumber && Ic10Isa.AreNumbersEqual(a.NumberValue, identity)) {
			kept = b;
			return true;
		}
		kept = null;
		return false;
	}

	private static void RewriteToMove(Ic10Instruction insn, Ic10Operand dst, Ic10Operand src) {
		insn.Opcode = "move";
		insn.Args = new List<Ic10Operand> { dst, src };
	}

	/// <summary>Evaluates a conditional branch whose compared operands are compile-time constants.</summary>
	private static bool TryEvaluateConstantBranch(Ic10Instruction insn, out bool taken) {
		taken = false;
		string op = Ic10Isa.RelativeToAbsolute(insn.Opcode);
		List<Ic10Operand> args = insn.Args;

		if (args.Count == 2 && args[0].IsNumber && UnaryBranchEvaluators.TryGetValue(op, out Func<double, bool> uEval)) {
			taken = uEval(args[0].NumberValue);
			return true;
		}
		if (args.Count == 3 && args[0].IsNumber && args[1].IsNumber && BinaryBranchEvaluators.TryGetValue(op, out Func<double, double, bool> bEval)) {
			taken = bEval(args[0].NumberValue, args[1].NumberValue);
			return true;
		}
		return false;
	}

	/// <summary>
	/// Deletes any pure instruction whose destination register is not live in <c>LiveOut</c>.
	/// Guarded against indirect register addressing (<c>rr*</c>).
	/// </summary>
	private static bool EliminateDeadStores(Ic10Program program) {
		if (program.HasIndirectRegisters || program.HasDynamicJumps || program.Instructions.Count == 0) {
			return false;
		}

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		List<Ic10Instruction> insns = program.Instructions;
		bool removedAny = false;
		List<Ic10Instruction> kept = new(insns.Count);

		for (int i = 0; i < insns.Count; i++) {
			if (IsDeadPureStore(insns[i], liveness.LiveOut[i])) {
				removedAny = true;
			} else {
				kept.Add(insns[i]);
			}
		}

		if (removedAny) {
			program.Instructions = kept;
		}
		return removedAny;
	}

	private static bool IsDeadPureStore(Ic10Instruction insn, uint liveOut) {
		if (insn.IsLabel || insn.Keep || !Ic10Isa.IsPure(insn.Opcode)) return false;
		if (insn.Args.Count == 0 || !insn.Args[0].IsRegister0To15) return false;
		uint dstBit = 1u << insn.Args[0].RegisterIndex;
		return (liveOut & dstBit) == 0u;
	}
}
