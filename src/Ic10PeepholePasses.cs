// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Stationeers.Compiler;

/// <summary>
/// Peephole fusion and idiom recognition passes for <see cref="Ic10Program"/>:
/// compare-and-branch fusion, sub-and-branch fusion, <c>clamp</c> and clamped-<c>lerp</c> recognition,
/// native <c>nor</c> synthesis, tail-call optimisation, same-tick dead device-write elimination,
/// arithmetic if-conversion, and exact IEEE-754 strength reduction.
/// </summary>
internal static class Ic10PeepholePasses {
	private static readonly Dictionary<string, string> SetToDirectBranch = new(StringComparer.Ordinal) {
		["seq"] = "beq", ["sne"] = "bne",
		["slt"] = "blt", ["sgt"] = "bgt",
		["sle"] = "ble", ["sge"] = "bge",
		["sap"] = "bap", ["sna"] = "bna",
		["seqz"] = "beqz", ["snez"] = "bnez",
		["sltz"] = "bltz", ["sgtz"] = "bgtz",
		["slez"] = "blez", ["sgez"] = "bgez",
		["sapz"] = "bapz", ["snaz"] = "bnaz",
		["snan"] = "bnan"
	};

	private static readonly Dictionary<string, string> SetToInvertedBranch = new(StringComparer.Ordinal) {
		["seq"] = "bne", ["sne"] = "beq",
		["slt"] = "bge", ["sgt"] = "ble",
		["sle"] = "bgt", ["sge"] = "blt",
		["sap"] = "bna", ["sna"] = "bap",
		["seqz"] = "bnez", ["snez"] = "beqz",
		["sltz"] = "bgez", ["sgtz"] = "blez",
		["slez"] = "bgtz", ["sgez"] = "bltz",
		["sapz"] = "bnaz", ["snaz"] = "bapz",
		["snanz"] = "bnan"
	};

	private static readonly Dictionary<string, string> SubZeroBranchToDirect = new(StringComparer.Ordinal) {
		["beqz"] = "beq",
		["bnez"] = "bne",
		["bltz"] = "blt",
		["bgtz"] = "bgt",
		["blez"] = "ble",
		["bgez"] = "bge"
	};

	private static readonly HashSet<string> ArithmeticDiamondOps = new(StringComparer.Ordinal) {
		"add", "sub", "mul", "min", "max", "and", "or", "xor"
	};

	private static readonly HashSet<string> DeviceWriteBarrierOps = new(StringComparer.Ordinal) {
		"yield", "sleep", "hcf",
		"lb", "lbs", "lbn", "lbns", "ld", "sd", "sb", "sbn", "sbs",
		"get", "getd", "put", "putd"
	};

	private static readonly HashSet<string> DirectDeviceReadOps = new(StringComparer.Ordinal) {
		"l", "ls", "lr"
	};

	/// <summary>Runs all peephole fusion and idiom passes once. Returns <c>true</c> if IR changed.</summary>
	public static bool Run(Ic10Program program) {
		bool changed = false;
		if (!program.HasDynamicJumps) {
			if (!program.HasIndirectRegisters) {
				changed |= SimplifyIdentities(program);
				changed |= FuseCompareAndBranch(program);
				changed |= FuseSubAndBranch(program);
				changed |= RecogniseClampIdioms(program);
				changed |= RecogniseClampedLerp(program);
				changed |= SynthesiseNor(program);
				changed |= ConvertArithmeticDiamonds(program);
			}
			changed |= OptimiseTailCalls(program);
			changed |= EliminateDeadDeviceWrites(program);
		}
		changed |= ReduceStrength(program);
		return changed;
	}

	/// <summary>
	/// Simplifies exact single- and two-instruction algebraic identities:
	/// <c>min/max(x,x)</c>, <c>select(c,x,x)</c>, <c>abs(abs(x))</c>,
	/// <c>seqz/snez</c> chains, <c>select(seqz/snez(c), a, b)</c>, and <c>0 - (0 - x)</c>.
	/// </summary>
	public static bool SimplifyIdentities(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count == 0) return false;

		bool changed = SimplifySingleInstructionIdentities(insns);
		if (insns.Count < 2) return changed;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		for (int i = 0; i + 1 < insns.Count; i++) {
			if (TrySimplifyPairIdentityAt(insns, i, liveness.LiveOut[i + 1])) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool SimplifySingleInstructionIdentities(List<Ic10Instruction> insns) {
		bool changed = false;
		for (int i = 0; i < insns.Count; i++) {
			if (TrySimplifySingleIdempotent(insns[i])) {
				changed = true;
			}
		}
		return changed;
	}

	private static bool TrySimplifySingleIdempotent(Ic10Instruction insn) {
		if (insn.IsLabel || insn.Keep || insn.Args.Count < 3 || !insn.Args[0].IsRegister0To15) return false;
		if ((insn.Opcode == "min" || insn.Opcode == "max") && insn.Args.Count == 3 && insn.Args[1].ValueEquals(insn.Args[2])) {
			insn.Opcode = "move";
			insn.Args = new List<Ic10Operand> { insn.Args[0], insn.Args[1] };
			return true;
		}
		if (insn.Opcode == "select" && insn.Args.Count == 4 && insn.Args[2].ValueEquals(insn.Args[3])) {
			insn.Opcode = "move";
			insn.Args = new List<Ic10Operand> { insn.Args[0], insn.Args[2] };
			return true;
		}
		return false;
	}

	private static bool TrySimplifyPairIdentityAt(List<Ic10Instruction> insns, int i, uint liveAfter) {
		Ic10Instruction first = insns[i];
		Ic10Instruction second = insns[i + 1];
		if (!IsModifiablePair(first, second) || first.Args.Count < 2 || second.Args.Count < 2) return false;
		if (!first.Args[0].IsRegister0To15 || !second.Args[0].IsRegister0To15) return false;

		int rT = first.Args[0].RegisterIndex;
		int rD = second.Args[0].RegisterIndex;
		if (!IsDeadOrSame(rT, rD, liveAfter)) return false;

		return TryFoldDoubleAbs(insns, i, first, second, rT)
			|| TryFoldBoolNotChain(insns, i, first, second, rT)
			|| TryFoldSelectBoolCondition(insns, i, first, second, rT)
			|| TryFoldDoubleNegation(insns, i, first, second, rT);
	}

	private static bool TryFoldDoubleAbs(List<Ic10Instruction> insns, int i, Ic10Instruction first, Ic10Instruction second, int rT) {
		if (first.Opcode != "abs" || second.Opcode != "abs" || first.Args.Count != 2 || second.Args.Count != 2) return false;
		if (!OperandUsesReg(second.Args[1], rT)) return false;

		insns[i] = new Ic10Instruction {
			Opcode = "abs",
			Args = new List<Ic10Operand> { second.Args[0].Clone(), first.Args[1].Clone() },
			Origin = first.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool TryFoldBoolNotChain(List<Ic10Instruction> insns, int i, Ic10Instruction first, Ic10Instruction second, int rT) {
		if (!IsZeroTestOp(first.Opcode) || !IsZeroTestOp(second.Opcode) || first.Args.Count != 2 || second.Args.Count != 2) return false;
		if (!OperandUsesReg(second.Args[1], rT)) return false;

		insns[i] = new Ic10Instruction {
			Opcode = first.Opcode == second.Opcode ? "snez" : "seqz",
			Args = new List<Ic10Operand> { second.Args[0].Clone(), first.Args[1].Clone() },
			Origin = first.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool TryFoldSelectBoolCondition(List<Ic10Instruction> insns, int i, Ic10Instruction first, Ic10Instruction second, int rT) {
		if (!IsZeroTestOp(first.Opcode) || first.Args.Count != 2 || second.Opcode != "select" || second.Args.Count != 4) return false;
		if (!OperandUsesReg(second.Args[1], rT) || OperandUsesReg(second.Args[2], rT) || OperandUsesReg(second.Args[3], rT)) {
			return false;
		}

		bool invert = first.Opcode == "seqz";
		insns[i] = new Ic10Instruction {
			Opcode = "select",
			Args = new List<Ic10Operand> {
				second.Args[0].Clone(),
				first.Args[1].Clone(),
				(invert ? second.Args[3] : second.Args[2]).Clone(),
				(invert ? second.Args[2] : second.Args[3]).Clone()
			},
			Origin = first.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool TryFoldDoubleNegation(List<Ic10Instruction> insns, int i, Ic10Instruction first, Ic10Instruction second, int rT) {
		if (!IsZeroSub(first) || !IsZeroSub(second) || !OperandUsesReg(second.Args[2], rT)) return false;

		insns[i] = new Ic10Instruction {
			Opcode = "move",
			Args = new List<Ic10Operand> { second.Args[0].Clone(), first.Args[2].Clone() },
			Origin = first.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool IsZeroTestOp(string op) => op == "seqz" || op == "snez";

	private static bool IsZeroSub(Ic10Instruction insn) =>
		insn.Opcode == "sub" && insn.Args.Count == 3 && insn.Args[1].IsNumber && Ic10Isa.IsZero(insn.Args[1].NumberValue);

	/// <summary>Fuses <c>sCOND rT ...; beqz/bnez rT L</c> into a single branch when <c>rT</c> is dead afterwards.</summary>
	public static bool FuseCompareAndBranch(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 2) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int i = 0; i + 1 < insns.Count; i++) {
			if (TryFuseCompareAndBranchAt(insns, i, liveness.LiveOut[i + 1])) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TryFuseCompareAndBranchAt(List<Ic10Instruction> insns, int i, uint liveAfter) {
		Ic10Instruction cmp = insns[i];
		Ic10Instruction br = insns[i + 1];
		if (!TryMatchCompareBranchFusable(cmp, br, liveAfter, out string fusedOp)) return false;

		List<Ic10Operand> newArgs = new(cmp.Args.Count);
		for (int a = 1; a < cmp.Args.Count; a++) newArgs.Add(cmp.Args[a].Clone());
		newArgs.Add(br.Args[1].Clone());

		insns[i] = new Ic10Instruction { Opcode = fusedOp, Args = newArgs, Origin = cmp.Origin };
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool TryMatchCompareBranchFusable(Ic10Instruction cmp, Ic10Instruction br, uint liveAfter, out string fusedOp) {
		fusedOp = null;
		if (!IsModifiablePair(cmp, br) || cmp.Args.Count < 2 || !cmp.Args[0].IsRegister0To15) return false;
		int tempReg = cmp.Args[0].RegisterIndex;
		if (!IsZeroBranchOnRegister(br, tempReg) || (liveAfter & (1u << tempReg)) != 0u) return false;

		Dictionary<string, string> table = br.Opcode == "bnez" ? SetToDirectBranch : SetToInvertedBranch;
		return table.TryGetValue(cmp.Opcode, out fusedOp);
	}

	private static bool IsZeroBranchOnRegister(Ic10Instruction br, int regIndex) =>
		(br.Opcode == "bnez" || br.Opcode == "beqz")
		&& br.Args.Count == 2
		&& br.Args[0].IsRegister0To15
		&& br.Args[0].RegisterIndex == regIndex;

	/// <summary>Fuses <c>sub rT a b; b*z rT L</c> into <c>b* a b L</c> when <c>rT</c> is dead afterwards.</summary>
	public static bool FuseSubAndBranch(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 2) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int i = 0; i + 1 < insns.Count; i++) {
			if (TryFuseSubAndBranchAt(insns, i, liveness.LiveOut[i + 1])) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TryFuseSubAndBranchAt(List<Ic10Instruction> insns, int i, uint liveAfter) {
		Ic10Instruction sub = insns[i];
		Ic10Instruction br = insns[i + 1];
		if (!IsModifiablePair(sub, br)) return false;
		if (sub.Opcode != "sub" || sub.Args.Count != 3 || !sub.Args[0].IsRegister0To15) return false;
		if (br.Args.Count != 2 || !br.Args[0].IsRegister0To15) return false;
		if (!SubZeroBranchToDirect.TryGetValue(br.Opcode, out string fusedOp)) return false;

		int tempReg = sub.Args[0].RegisterIndex;
		if (br.Args[0].RegisterIndex != tempReg || (liveAfter & (1u << tempReg)) != 0u) return false;

		insns[i] = new Ic10Instruction {
			Opcode = fusedOp,
			Args = new List<Ic10Operand> { sub.Args[1].Clone(), sub.Args[2].Clone(), br.Args[1].Clone() },
			Origin = sub.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	/// <summary>Fuses <c>max rT x lo; min rD rT hi</c> (or swapped) into <c>clamp rD x lo hi</c> when <c>lo &lt;= hi</c>.</summary>
	public static bool RecogniseClampIdioms(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 2) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int i = 0; i + 1 < insns.Count; i++) {
			if (TryFuseClampAt(insns, i, liveness.LiveOut[i + 1])) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TryFuseClampAt(List<Ic10Instruction> insns, int i, uint liveAfter) {
		Ic10Instruction first = insns[i];
		Ic10Instruction second = insns[i + 1];
		if (!TryMatchClampPair(first, second, liveAfter, out bool maxThenMin, out int tempReg)) return false;
		if (!TryExtractClampBounds(first, second, maxThenMin, tempReg, out Ic10Operand xOp, out double lo, out double hi)) {
			return false;
		}

		insns[i] = new Ic10Instruction {
			Opcode = "clamp",
			Args = new List<Ic10Operand> {
				second.Args[0].Clone(), xOp.Clone(), Ic10Operand.FromNumber(lo), Ic10Operand.FromNumber(hi)
			},
			Origin = first.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	private static bool TryMatchClampPair(
		Ic10Instruction first,
		Ic10Instruction second,
		uint liveAfter,
		out bool maxThenMin,
		out int tempReg
	) {
		maxThenMin = first.Opcode == "max" && second.Opcode == "min";
		bool minThenMax = first.Opcode == "min" && second.Opcode == "max";
		tempReg = -1;
		if ((!maxThenMin && !minThenMax) || !IsModifiablePair(first, second)) return false;
		if (!HasBinaryRegDst(first) || !HasBinaryRegDst(second)) return false;

		tempReg = first.Args[0].RegisterIndex;
		return IsDeadOrSame(tempReg, second.Args[0].RegisterIndex, liveAfter);
	}

	private static bool HasBinaryRegDst(Ic10Instruction insn) =>
		insn.Args.Count == 3 && insn.Args[0].IsRegister0To15;

	private static bool TryExtractClampBounds(
		Ic10Instruction first,
		Ic10Instruction second,
		bool maxThenMin,
		int tempReg,
		out Ic10Operand xOp,
		out double lo,
		out double hi
	) {
		lo = 0.0;
		hi = 0.0;
		if (!TrySplitValueAndConst(first.Args[1], first.Args[2], out xOp, out double c1)) return false;
		if (!TrySplitRegAndConst(second.Args[1], second.Args[2], tempReg, out double c2)) return false;

		lo = maxThenMin ? c1 : c2;
		hi = maxThenMin ? c2 : c1;
		return !double.IsNaN(lo) && !double.IsNaN(hi) && lo <= hi;
	}

	/// <summary>
	/// Recognises clamped linear interpolation idioms:
	/// 4-line variable endpoints (<c>clamp rF rawF 0 1; sub rT b a; mul rT rT rF; add rD a rT</c>) and
	/// 3-line constant endpoints (<c>clamp rF rawF 0 1; mul rT delta rF; add rD a rT</c>), collapsing
	/// them into a single native <c>lerp rD a b rawF</c> (matching <c>RocketMath.Lerp</c> semantics).
	/// </summary>
	public static bool RecogniseClampedLerp(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 3) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int i = 0; i + 2 < insns.Count; i++) {
			if (!IsUnitClamp(insns[i])) continue;
			if (TryFuseFourLineLerpAt(insns, i, liveness) || TryFuseThreeLineLerpAt(insns, i, liveness)) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool IsUnitClamp(Ic10Instruction insn) =>
		!insn.IsLabel
		&& !insn.Keep
		&& insn.Opcode == "clamp"
		&& insn.Args.Count == 4
		&& insn.Args[0].IsRegister0To15
		&& insn.Args[2].IsNumber && Ic10Isa.IsZero(insn.Args[2].NumberValue)
		&& insn.Args[3].IsNumber && Ic10Isa.AreNumbersEqual(insn.Args[3].NumberValue, 1.0);

	private static bool TryFuseFourLineLerpAt(List<Ic10Instruction> insns, int i, Ic10Cfg.LivenessInfo liveness) {
		if (i + 3 >= insns.Count) return false;
		Ic10Instruction clp = insns[i];
		Ic10Instruction sub = insns[i + 1];
		Ic10Instruction mul = insns[i + 2];
		Ic10Instruction add = insns[i + 3];

		if (!IsBinaryRegOp(sub, "sub") || !IsBinaryRegOp(mul, "mul") || !IsBinaryRegOp(add, "add")) return false;

		int rF = clp.Args[0].RegisterIndex;
		int rT = sub.Args[0].RegisterIndex;
		int rMul = mul.Args[0].RegisterIndex;
		int rD = add.Args[0].RegisterIndex;
		Ic10Operand bOp = sub.Args[1];
		Ic10Operand aOp = sub.Args[2];

		if (!IsFourLineLerpDataflowValid(mul, add, rF, rT, rMul, aOp, bOp)) return false;
		uint liveAfter = liveness.LiveOut[i + 3];
		if (!IsDeadOrSame(rF, rD, liveAfter) || !IsDeadOrSame(rT, rD, liveAfter) || !IsDeadOrSame(rMul, rD, liveAfter)) {
			return false;
		}

		insns[i] = new Ic10Instruction {
			Opcode = "lerp",
			Args = new List<Ic10Operand> { add.Args[0].Clone(), aOp.Clone(), bOp.Clone(), clp.Args[1].Clone() },
			Origin = clp.Origin
		};
		insns.RemoveRange(i + 1, 3);
		return true;
	}

	private static bool IsFourLineLerpDataflowValid(
		Ic10Instruction mul,
		Ic10Instruction add,
		int rF,
		int rT,
		int rMul,
		Ic10Operand aOp,
		Ic10Operand bOp
	) => rT != rF
		&& OperandsMatchPair(mul.Args[1], mul.Args[2], rT, rF)
		&& OperandsMatchRegAndOp(add.Args[1], add.Args[2], rMul, aOp)
		&& !OperandUsesReg(aOp, rF)
		&& !OperandUsesReg(bOp, rF)
		&& !OperandUsesReg(aOp, rT);

	private static bool TryFuseThreeLineLerpAt(List<Ic10Instruction> insns, int i, Ic10Cfg.LivenessInfo liveness) {
		Ic10Instruction clp = insns[i];
		Ic10Instruction mul = insns[i + 1];
		Ic10Instruction add = insns[i + 2];
		if (!IsBinaryRegOp(mul, "mul") || !IsBinaryRegOp(add, "add")) return false;

		int rF = clp.Args[0].RegisterIndex;
		int rMul = mul.Args[0].RegisterIndex;
		int rD = add.Args[0].RegisterIndex;
		if (!TrySplitRegAndConst(mul.Args[1], mul.Args[2], rF, out double delta)
			|| !TrySplitRegAndConst(add.Args[1], add.Args[2], rMul, out double aConst)) {
			return false;
		}

		double bConst = aConst + delta;
		uint liveAfter = liveness.LiveOut[i + 2];
		if (double.IsNaN(bConst) || double.IsInfinity(bConst)
			|| !IsDeadOrSame(rF, rD, liveAfter) || !IsDeadOrSame(rMul, rD, liveAfter)) {
			return false;
		}

		insns[i] = new Ic10Instruction {
			Opcode = "lerp",
			Args = new List<Ic10Operand> {
				add.Args[0].Clone(), Ic10Operand.FromNumber(aConst), Ic10Operand.FromNumber(bConst), clp.Args[1].Clone()
			},
			Origin = clp.Origin
		};
		insns.RemoveRange(i + 1, 2);
		return true;
	}

	private static bool IsBinaryRegOp(Ic10Instruction insn, string opcode) =>
		!insn.IsLabel && !insn.Keep && insn.Opcode == opcode && insn.Args.Count == 3 && insn.Args[0].IsRegister0To15;

	private static bool IsDeadOrSame(int reg, int dstReg, uint liveAfter) =>
		reg == dstReg || (liveAfter & (1u << reg)) == 0u;

	/// <summary>Collapses <c>or rT a b; not rD rT</c> into IC10's native single-line <c>nor rD a b</c>.</summary>
	public static bool SynthesiseNor(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 2) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int i = 0; i + 1 < insns.Count; i++) {
			if (TrySynthesiseNorAt(insns, i, liveness.LiveOut[i + 1])) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TrySynthesiseNorAt(List<Ic10Instruction> insns, int i, uint liveAfter) {
		Ic10Instruction orInsn = insns[i];
		Ic10Instruction notInsn = insns[i + 1];
		if (!IsBinaryRegOp(orInsn, "or") || notInsn.IsLabel || notInsn.Keep) return false;
		if (notInsn.Opcode != "not" || notInsn.Args.Count != 2 || !notInsn.Args[0].IsRegister0To15 || !notInsn.Args[1].IsRegister0To15) {
			return false;
		}

		int rT = orInsn.Args[0].RegisterIndex;
		int rD = notInsn.Args[0].RegisterIndex;
		if (notInsn.Args[1].RegisterIndex != rT || !IsDeadOrSame(rT, rD, liveAfter)) return false;

		insns[i] = new Ic10Instruction {
			Opcode = "nor",
			Args = new List<Ic10Operand> { notInsn.Args[0].Clone(), orInsn.Args[1].Clone(), orInsn.Args[2].Clone() },
			Origin = orInsn.Origin
		};
		insns.RemoveAt(i + 1);
		return true;
	}

	/// <summary>Tail-call optimisation: collapses <c>jal target; j ra</c> into <c>j target</c>.</summary>
	public static bool OptimiseTailCalls(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		bool changed = false;

		for (int i = 0; i + 1 < insns.Count; i++) {
			if (IsTailCallPair(insns[i], insns[i + 1])) {
				insns[i].Opcode = "j";
				insns.RemoveAt(i + 1);
				changed = true;
			}
		}
		return changed;
	}

	private static bool IsTailCallPair(Ic10Instruction call, Ic10Instruction ret) =>
		IsModifiablePair(call, ret)
		&& call.Opcode == "jal" && call.Args.Count == 1 && call.Args[0].Kind == Ic10OperandKind.LabelRef
		&& ret.IsReturnJump;

	/// <summary>
	/// Deletes an earlier <c>s dev prop A</c> within the same basic block when a later <c>s dev prop B</c>
	/// overwrites the exact same device and property before any read, barrier, branch, or <c>yield</c>.
	/// </summary>
	public static bool EliminateDeadDeviceWrites(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 2) return false;

		HashSet<int> toDelete = FindDeadDeviceWriteIndices(insns);
		if (toDelete.Count == 0) return false;

		List<Ic10Instruction> kept = new(insns.Count - toDelete.Count);
		for (int i = 0; i < insns.Count; i++) {
			if (!toDelete.Contains(i)) kept.Add(insns[i]);
		}
		program.Instructions = kept;
		return true;
	}

	private static HashSet<int> FindDeadDeviceWriteIndices(List<Ic10Instruction> insns) {
		Dictionary<string, int> pendingWrites = new(StringComparer.Ordinal);
		HashSet<int> toDelete = new();

		for (int i = 0; i < insns.Count; i++) {
			TrackDeviceWriteState(insns[i], i, pendingWrites, toDelete);
		}
		return toDelete;
	}

	private static void TrackDeviceWriteState(
		Ic10Instruction insn,
		int index,
		Dictionary<string, int> pendingWrites,
		HashSet<int> toDelete
	) {
		if (insn.IsLabel || Ic10Isa.IsBranchOrJump(insn.Opcode) || DeviceWriteBarrierOps.Contains(insn.Opcode)) {
			pendingWrites.Clear();
			return;
		}
		if (DirectDeviceReadOps.Contains(insn.Opcode)) {
			if (insn.Args.Count >= 2) {
				RemoveDeviceFromPending(pendingWrites, insn.Args[1].Text + insn.Args[1].Suffix);
			}
			return;
		}
		RecordDirectDeviceWrite(insn, index, pendingWrites, toDelete);
	}

	private static void RecordDirectDeviceWrite(
		Ic10Instruction insn,
		int index,
		Dictionary<string, int> pendingWrites,
		HashSet<int> toDelete
	) {
		if (insn.Keep || insn.Opcode != "s" || insn.Args.Count != 3 || insn.Args[0].Kind != Ic10OperandKind.Device) {
			return;
		}
		string fullKey = insn.Args[0].Text + insn.Args[0].Suffix + "\t" + insn.Args[1].Text;
		if (pendingWrites.TryGetValue(fullKey, out int prevIdx)) {
			toDelete.Add(prevIdx);
		}
		pendingWrites[fullKey] = index;
	}

	/// <summary>
	/// Converts arithmetic diamonds (<c>beqz/bnez c else; op rD rD A; j end; else: op rD rD B; end:</c>)
	/// into branchless <c>select rS c A B; op rD rD rS</c> when a spare register <c>rS</c> is dead across the diamond.
	/// </summary>
	public static bool ConvertArithmeticDiamonds(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		if (insns.Count < 6) return false;

		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		Dictionary<string, int> refCounts = Ic10Cfg.CountLabelReferences(insns);
		bool changed = false;

		for (int i = 0; i + 5 < insns.Count; i++) {
			if (TryConvertArithmeticDiamondAt(insns, i, liveness, refCounts)) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
				refCounts = Ic10Cfg.CountLabelReferences(insns);
			}
		}
		return changed;
	}

	private static bool TryConvertArithmeticDiamondAt(
		List<Ic10Instruction> insns,
		int i,
		Ic10Cfg.LivenessInfo liveness,
		Dictionary<string, int> refCounts
	) {
		if (!TryMatchArithmeticDiamondHeader(insns, i, refCounts, out bool isBeqz)) return false;
		if (!TryMatchArithmeticDiamondArms(insns, i, out int rD)) return false;

		uint busy = liveness.LiveIn[i] | liveness.LiveOut[i + 4] | (1u << rD)
			| insns[i + 1].GetReadMask() | insns[i + 4].GetReadMask() | insns[i].GetReadMask();
		int scratchReg = FindFreeRegister(busy);
		if (scratchReg < 0) return false;

		ReplaceArithmeticDiamond(insns, i, isBeqz, rD, scratchReg);
		return true;
	}

	private static bool TryMatchArithmeticDiamondHeader(List<Ic10Instruction> insns, int i, Dictionary<string, int> refCounts, out bool isBeqz) {
		isBeqz = false;
		Ic10Instruction elseLbl = insns[i + 3];
		if (!elseLbl.IsLabel || elseLbl.Keep) return false;
		if (!refCounts.TryGetValue(elseLbl.LabelName, out int elseRefs) || elseRefs != 1) return false;
		if (!TryMatchZeroBranchToLabel(insns[i], elseLbl.LabelName, out isBeqz)) return false;
		return IsJumpToFollowingLabel(insns, i + 2, i + 5);
	}

	private static bool TryMatchZeroBranchToLabel(Ic10Instruction br, string labelName, out bool isBeqz) {
		isBeqz = br.Opcode == "beqz";
		if (br.IsLabel || br.Keep || (!isBeqz && br.Opcode != "bnez")) return false;
		return br.Args.Count == 2
			&& br.Args[0].IsScalar
			&& br.Args[1].Kind == Ic10OperandKind.LabelRef
			&& string.Equals(br.Args[1].Text, labelName, StringComparison.Ordinal);
	}

	private static bool IsJumpToFollowingLabel(List<Ic10Instruction> insns, int jumpIdx, int labelSearchStart) {
		Ic10Instruction jmp = insns[jumpIdx];
		return !jmp.IsLabel && !jmp.Keep
			&& jmp.Opcode == "j" && jmp.Args.Count == 1 && jmp.Args[0].Kind == Ic10OperandKind.LabelRef
			&& Ic10Cfg.HasImmediateFollowingLabel(insns, labelSearchStart, jmp.Args[0].Text);
	}

	private static bool TryMatchArithmeticDiamondArms(List<Ic10Instruction> insns, int i, out int rD) {
		rD = -1;
		Ic10Instruction armA = insns[i + 1];
		Ic10Instruction armB = insns[i + 4];
		if (!IsModifiablePair(armA, armB) || !ArithmeticDiamondOps.Contains(armA.Opcode) || armA.Opcode != armB.Opcode) {
			return false;
		}
		if (!IsSelfAccumulatingArm(armA, out rD)) return false;
		return IsSelfAccumulatingArm(armB, out int rDb) && rDb == rD;
	}

	private static bool IsSelfAccumulatingArm(Ic10Instruction arm, out int rD) {
		rD = -1;
		if (arm.Args.Count != 3 || !arm.Args[0].IsRegister0To15) return false;
		rD = arm.Args[0].RegisterIndex;
		return OperandUsesReg(arm.Args[1], rD) && arm.Args[2].IsScalar;
	}

	private static int FindFreeRegister(uint busyMask) {
		for (int r = 0; r < 16; r++) {
			if ((busyMask & (1u << r)) == 0u) return r;
		}
		return -1;
	}

	private static void ReplaceArithmeticDiamond(List<Ic10Instruction> insns, int i, bool isBeqz, int rD, int scratchReg) {
		Ic10Instruction br = insns[i];
		Ic10Instruction armA = insns[i + 1];
		Ic10Instruction armB = insns[i + 4];

		Ic10Operand valNonZero = isBeqz ? armA.Args[2].Clone() : armB.Args[2].Clone();
		Ic10Operand valZero = isBeqz ? armB.Args[2].Clone() : armA.Args[2].Clone();

		insns[i] = new Ic10Instruction {
			Opcode = "select",
			Args = new List<Ic10Operand> { Ic10Operand.FromRegister(scratchReg), br.Args[0].Clone(), valNonZero, valZero },
			Origin = br.Origin
		};
		insns[i + 1] = new Ic10Instruction {
			Opcode = armA.Opcode,
			Args = new List<Ic10Operand> { Ic10Operand.FromRegister(rD), Ic10Operand.FromRegister(rD), Ic10Operand.FromRegister(scratchReg) },
			Origin = armA.Origin
		};
		insns.RemoveRange(i + 2, 3);
	}

	/// <summary>Rewrites exact binary power-of-two divisions into strictly shorter multiplications (e.g. <c>div x .5</c> -&gt; <c>mul x 2</c>).</summary>
	public static bool ReduceStrength(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		bool changed = false;

		for (int i = 0; i < insns.Count; i++) {
			changed |= TryReduceDivToMul(insns[i]);
		}
		return changed;
	}

	private static bool TryReduceDivToMul(Ic10Instruction insn) {
		if (!TryReadFiniteNonZeroDivisor(insn, out double d)) return false;

		double inv = 1.0 / d;
		if (!IsExactPowerOfTwo(Math.Abs(inv)) || !Ic10Isa.AreNumbersEqual(1.0 / inv, d)) return false;

		string oldTok = Ic10CodeGen.FormatShortestNumber(d, insn.Args[2].Text);
		string newTok = Ic10CodeGen.FormatShortestNumber(inv);
		if (newTok.Length >= oldTok.Length) return false;

		insn.Opcode = "mul";
		insn.Args[2] = Ic10Operand.FromNumber(inv, newTok);
		return true;
	}

	private static bool TryReadFiniteNonZeroDivisor(Ic10Instruction insn, out double divisor) {
		divisor = 0.0;
		if (insn.IsLabel || insn.Keep || insn.Opcode != "div" || insn.Args.Count != 3 || !insn.Args[2].IsNumber) {
			return false;
		}
		double d = insn.Args[2].NumberValue;
		if (Ic10Isa.IsZero(d) || double.IsNaN(d) || double.IsInfinity(d)) return false;
		divisor = d;
		return true;
	}

	private static bool IsModifiablePair(Ic10Instruction a, Ic10Instruction b) =>
		!a.IsLabel && !a.Keep && !b.IsLabel && !b.Keep;

	/// <summary>Returns <c>true</c> if <paramref name="v"/> is a positive exact power of two.</summary>
	private static bool IsExactPowerOfTwo(double v) {
		if (v < 2.0 || v > 1048576.0 || !Ic10Isa.AreNumbersEqual(Math.Truncate(v), v)) return false;
		long lv = (long)v;
		return (lv & (lv - 1)) == 0;
	}

	/// <summary>Splits two commutative operands into one non-constant value and one numeric literal.</summary>
	private static bool TrySplitValueAndConst(Ic10Operand a, Ic10Operand b, out Ic10Operand val, out double c) {
		if (b.IsNumber && !a.IsNumber) { val = a; c = b.NumberValue; return true; }
		if (a.IsNumber && !b.IsNumber) { val = b; c = a.NumberValue; return true; }
		val = null;
		c = 0.0;
		return false;
	}

	/// <summary>Splits two operands into register <paramref name="regIndex"/> and a numeric literal.</summary>
	private static bool TrySplitRegAndConst(Ic10Operand a, Ic10Operand b, int regIndex, out double c) {
		if (a.IsRegister0To15 && a.RegisterIndex == regIndex && b.IsNumber) { c = b.NumberValue; return true; }
		if (b.IsRegister0To15 && b.RegisterIndex == regIndex && a.IsNumber) { c = a.NumberValue; return true; }
		c = 0.0;
		return false;
	}

	/// <summary>Returns <c>true</c> if <paramref name="a"/> and <paramref name="b"/> match registers <paramref name="reg1"/> and <paramref name="reg2"/> in either order.</summary>
	private static bool OperandsMatchPair(Ic10Operand a, Ic10Operand b, int reg1, int reg2) {
		if (!a.IsRegister0To15 || !b.IsRegister0To15) return false;
		return (a.RegisterIndex == reg1 && b.RegisterIndex == reg2) || (a.RegisterIndex == reg2 && b.RegisterIndex == reg1);
	}

	/// <summary>Returns <c>true</c> if <paramref name="a"/> and <paramref name="b"/> match <paramref name="reg"/> and <paramref name="expected"/> in either order.</summary>
	private static bool OperandsMatchRegAndOp(Ic10Operand a, Ic10Operand b, int reg, Ic10Operand expected) {
		if (a.IsRegister0To15 && a.RegisterIndex == reg && b.ValueEquals(expected)) return true;
		if (b.IsRegister0To15 && b.RegisterIndex == reg && a.ValueEquals(expected)) return true;
		return false;
	}

	/// <summary>Returns <c>true</c> if <paramref name="op"/> references register <paramref name="regIndex"/>.</summary>
	private static bool OperandUsesReg(Ic10Operand op, int regIndex) =>
		op.IsRegister0To15 && op.RegisterIndex == regIndex;

	/// <summary>Removes any tracked pending device writes matching <paramref name="devPrefix"/>.</summary>
	private static void RemoveDeviceFromPending(Dictionary<string, int> pending, string devPrefix) {
		string prefix = devPrefix + "\t";
		List<string> stale = null;
		foreach (string key in pending.Keys) {
			CollectIfStartsWith(key, prefix, ref stale);
		}
		if (stale != null) {
			for (int i = 0; i < stale.Count; i++) pending.Remove(stale[i]);
		}
	}

	private static void CollectIfStartsWith(string key, string prefix, ref List<string> stale) {
		if (key.StartsWith(prefix, StringComparison.Ordinal)) {
			stale ??= new List<string>();
			stale.Add(key);
		}
	}
}
