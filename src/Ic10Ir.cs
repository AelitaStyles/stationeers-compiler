// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stationeers.Compiler;

/// <summary>Operand classification inside the IC10 optimising compiler IR.</summary>
internal enum Ic10OperandKind {
	Raw,
	Register,
	Device,
	Number,
	LabelRef,
	Identifier
}

/// <summary>Typed operand in an <see cref="Ic10Instruction"/>.</summary>
internal sealed class Ic10Operand {
	public Ic10OperandKind Kind { get; set; }
	public string Text { get; set; } = string.Empty;
	public string Suffix { get; set; } = string.Empty;
	public int RegisterIndex { get; set; } = -1; // 0..15 = r0..r15, 16 = sp, 17 = ra
	public double NumberValue { get; set; }

	public bool IsRegister0To15 => Kind == Ic10OperandKind.Register && RegisterIndex >= 0 && RegisterIndex <= 15;
	public bool IsNumber => Kind == Ic10OperandKind.Number;
	public bool IsScalar => IsNumber || Kind == Ic10OperandKind.Register;

	/// <summary>Returns a deep copy of this operand.</summary>
	public Ic10Operand Clone() => new() {
		Kind = Kind,
		Text = Text,
		Suffix = Suffix,
		RegisterIndex = RegisterIndex,
		NumberValue = NumberValue
	};

	/// <summary>Creates a register operand for <paramref name="index"/> with optional indirect <paramref name="suffix"/>.</summary>
	public static Ic10Operand FromRegister(int index, string suffix = "") => new() {
		Kind = Ic10OperandKind.Register,
		RegisterIndex = index,
		Text = Ic10Isa.FormatRegisterName(index),
		Suffix = suffix ?? string.Empty
	};

	/// <summary>Creates a numeric literal operand for <paramref name="value"/>.</summary>
	public static Ic10Operand FromNumber(double value, string text = null) => new() {
		Kind = Ic10OperandKind.Number,
		NumberValue = value,
		Text = text ?? value.ToString("R", CultureInfo.InvariantCulture)
	};

	/// <summary>Creates a label reference operand for <paramref name="labelName"/>.</summary>
	public static Ic10Operand FromLabel(string labelName) => new() {
		Kind = Ic10OperandKind.LabelRef,
		Text = labelName ?? string.Empty
	};

	/// <summary>Returns <c>true</c> if <paramref name="other"/> represents the same operand value.</summary>
	public bool ValueEquals(Ic10Operand other) {
		if (other == null || Kind != other.Kind) return false;
		return Kind switch {
			Ic10OperandKind.Register => RegisterIndex == other.RegisterIndex
				&& string.Equals(Suffix, other.Suffix, StringComparison.Ordinal),
			Ic10OperandKind.Number => BitConverter.DoubleToInt64Bits(NumberValue) == BitConverter.DoubleToInt64Bits(other.NumberValue),
			_ => string.Equals(Text, other.Text, StringComparison.Ordinal)
		};
	}
}

/// <summary>Single IC10 IR instruction or label pseudo-node carrying original source provenance.</summary>
internal sealed class Ic10Instruction {
	public string Opcode { get; set; } = string.Empty;
	public List<Ic10Operand> Args { get; set; } = new();
	public Ic10SourceLocation Origin { get; set; }
	public bool Keep { get; set; }
	public string LabelName { get; set; }

	public bool IsLabel => !string.IsNullOrEmpty(LabelName);

	/// <summary>Returns <c>true</c> if this instruction is a subroutine return jump (<c>j ra</c>).</summary>
	public bool IsReturnJump =>
		!IsLabel
		&& Opcode == "j"
		&& Args.Count == 1
		&& Args[0].Kind == Ic10OperandKind.Register
		&& Args[0].RegisterIndex == Ic10Isa.RegRa;

	/// <summary>Returns a deep copy of this instruction and all its operands.</summary>
	public Ic10Instruction Clone() {
		List<Ic10Operand> clonedArgs = new(Args.Count);
		for (int i = 0; i < Args.Count; i++) {
			clonedArgs.Add(Args[i].Clone());
		}
		return new Ic10Instruction {
			Opcode = Opcode,
			Args = clonedArgs,
			Origin = Origin,
			Keep = Keep,
			LabelName = LabelName
		};
	}

	/// <summary>Returns the register bitmask (bits 0..17) written by this instruction.</summary>
	public uint GetWriteMask() {
		if (IsLabel) return 0u;
		uint mask = 0u;
		if (Ic10Isa.WritesFirstArg(Opcode) && Args.Count > 0 && Args[0].Kind == Ic10OperandKind.Register && Args[0].RegisterIndex >= 0) {
			mask |= 1u << Args[0].RegisterIndex;
		}
		if (Ic10Isa.IsCall(Opcode)) {
			mask |= 1u << Ic10Isa.RegRa;
		}
		if (Opcode == "push" || Opcode == "pop") {
			mask |= 1u << Ic10Isa.RegSp;
		}
		return mask;
	}

	/// <summary>Returns the register bitmask (bits 0..17) read by this instruction.</summary>
	public uint GetReadMask() {
		if (IsLabel) return 0u;
		uint mask = 0u;
		// `ins` is read-modify-write on Args[0] (reads the existing bitfield before inserting).
		int startArg = (Ic10Isa.WritesFirstArg(Opcode) && Opcode != "ins") ? 1 : 0;
		for (int i = startArg; i < Args.Count; i++) {
			if (Args[i].Kind == Ic10OperandKind.Register && Args[i].RegisterIndex >= 0) {
				mask |= 1u << Args[i].RegisterIndex;
			}
		}
		if (Opcode == "push" || Opcode == "pop" || Opcode == "peek") {
			mask |= 1u << Ic10Isa.RegSp;
		}
		return mask;
	}

	/// <summary>Returns the jump/branch target operand if this instruction is a jump, branch, or call.</summary>
	public Ic10Operand GetBranchTargetOperand() {
		if (IsLabel || Args.Count == 0) return null;
		return Ic10Isa.IsBranchOrJump(Opcode) ? Args[Args.Count - 1] : null;
	}
}

/// <summary>Mutable IC10 program IR passed through all optimisation passes.</summary>
internal sealed class Ic10Program {
	public List<Ic10Instruction> Instructions { get; set; } = new();
	public bool HasIndirectRegisters { get; set; }
	public bool HasDynamicJumps { get; set; }
	/// <summary>Number of stack slots reserved at addresses <c>0..N-1</c> by compiler-generated LUTs.</summary>
	public int CompilerAllocatedStackSlots { get; set; }

	private int _inlineLabelCounter;
	private int _outlineLabelCounter;
	private int _transformLabelCounter;

	public int NextInlineLabelId() => ++_inlineLabelCounter;
	public int NextOutlineLabelId() => ++_outlineLabelCounter;
	public int NextTransformLabelId() => ++_transformLabelCounter;
}

/// <summary>Static IC10 ISA metadata covering opcodes, purity, inversions, zero variants, and constants.</summary>
internal static class Ic10Isa {
	public const int RegSp = 16;
	public const int RegRa = 17;
	public const uint AllGeneralRegistersMask = 0xFFFFu; // r0..r15

	/// <summary>Canonical catalog of recognised IC10 opcodes and directives.</summary>
	public static readonly string[] AllKnownOpcodes = {
		"abs", "acos", "add", "alias", "and", "asin", "atan", "atan2",
		"bap", "bapal", "bapz", "bapzal", "bdns", "bdnsal", "bdnvl", "bdnvs", "bdse", "bdseal",
		"beq", "beqal", "beqz", "beqzal", "bge", "bgeal", "bgez", "bgezal", "bgt", "bgtal", "bgtz", "bgtzal",
		"ble", "bleal", "blez", "blezal", "blt", "bltal", "bltz", "bltzal", "bna", "bnaal", "bnan", "bnaz", "bnazal",
		"bne", "bneal", "bnez", "bnezal",
		"brap", "brapz", "brdns", "brdse", "breq", "breqz", "brge", "brgez", "brgt", "brgtz",
		"brle", "brlez", "brlt", "brltz", "brna", "brnan", "brnaz", "brne", "brnez",
		"ceil", "clamp", "clr", "clrd", "cos", "define", "div", "exp", "ext", "floor",
		"get", "getd", "hcf", "ins", "j", "jal", "jr", "l", "lb", "lbn", "lbns", "lbs", "ld", "lerp", "log", "lr", "ls",
		"max", "min", "mod", "move", "mul", "nor", "not", "or", "peek", "poke", "pop", "pow", "push", "put", "putd",
		"rand", "rmap", "rol", "ror", "round", "s", "sap", "sapz", "sb", "sbn", "sbs", "sd", "sdns", "sdse",
		"select", "seq", "seqz", "sge", "sgez", "sgn", "sgt", "sgtz", "sin", "sla", "sle", "sleep", "slez", "sll",
		"slt", "sltz", "sna", "snan", "snanz", "snaz", "sne", "snez", "sqrt", "sra", "srl", "ss", "sub",
		"tan", "trunc", "xor", "yield"
	};

	private static readonly HashSet<string> KnownOpcodesLookup = new(AllKnownOpcodes, StringComparer.Ordinal);

	public static readonly HashSet<string> BooleanOps = new(StringComparer.Ordinal) {
		"seq", "sne", "slt", "sgt", "sle", "sge", "sap", "sna",
		"seqz", "snez", "sltz", "sgtz", "slez", "sgez", "sapz", "snaz",
		"snan", "snanz"
	};

	public static readonly HashSet<string> CommutativeGvnOps = new(StringComparer.Ordinal) {
		"add", "mul", "min", "max", "and", "or", "xor", "nor", "seq", "sne"
	};

	public static readonly HashSet<string> StackOps = new(StringComparer.Ordinal) {
		"push", "pop", "peek", "poke", "get", "put", "getd", "putd", "clr", "clrd"
	};

	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is a recognised IC10 instruction or directive.</summary>
	public static bool IsKnownOpcode(string opcode) => !string.IsNullOrEmpty(opcode) && KnownOpcodesLookup.Contains(opcode);

	/// <summary>Formats a canonical register index as its IC10 mnemonic (<c>r0..r15</c>, <c>sp</c>, or <c>ra</c>).</summary>
	public static string FormatRegisterName(int regIndex) => regIndex switch {
		RegSp => "sp",
		RegRa => "ra",
		_ => "r" + regIndex.ToString(CultureInfo.InvariantCulture)
	};

	public static readonly Dictionary<string, double> BuiltinConstants = new(StringComparer.Ordinal) {
		["pi"] = Math.PI,
		["tau"] = Math.PI * 2.0,
		["deg2rad"] = 0.01745329238474369,
		["rad2deg"] = 57.295780181884766,
		["rgas"] = 8.31446261815324,
		["epsilon"] = double.Epsilon,
		["nan"] = double.NaN,
		["pinf"] = double.PositiveInfinity,
		["ninf"] = double.NegativeInfinity
	};

	/// <summary>Matches Stationeers <c>ProgrammableChip.LongToDouble</c> (54-bit two's complement).</summary>
	public static double LongToDouble(long l) {
		bool neg = (l & 0x20000000000000L) != 0;
		l &= 0x1FFFFFFFFFFFFFL;
		if (neg) {
			l |= -9007199254740992L;
		}
		return l;
	}

	/// <summary>Matches Stationeers <c>ProgrammableChip.DoubleToLong</c> (54-bit signed/unsigned).</summary>
	public static long DoubleToLong(double d, bool signed = true) {
		long num = (long)(d % 9007199254740992.0);
		if (!signed) {
			num &= 0x3FFFFFFFFFFFFFL;
		}
		return num;
	}

	private static readonly HashSet<string> PureFirstArgWriters = new(StringComparer.Ordinal) {
		"move", "add", "sub", "mul", "div", "mod", "pow",
		"sqrt", "round", "trunc", "ceil", "floor", "max", "min", "abs", "log", "exp", "sgn", "clamp", "lerp",
		"sin", "asin", "tan", "atan", "cos", "acos", "atan2",
		"and", "or", "xor", "nor", "not", "srl", "sra", "sll", "sla", "rol", "ror", "ext", "ins",
		"slt", "sgt", "sle", "sge", "seq", "sne", "sap", "sna",
		"sltz", "sgtz", "slez", "sgez", "seqz", "snez", "sapz", "snaz", "snan", "snanz",
		"select"
	};

	private static readonly HashSet<string> ImpureFirstArgWriters = new(StringComparer.Ordinal) {
		"l", "ls", "lr", "lb", "lbs", "lbn", "lbns", "ld",
		"sdse", "sdns", "rand", "peek", "pop", "get", "getd", "rmap"
	};

	private static readonly HashSet<string> UnconditionalJumps = new(StringComparer.Ordinal) {
		"j", "jr"
	};

	private static readonly HashSet<string> CallOps = new(StringComparer.Ordinal) {
		"jal", "bltzal", "bgezal", "blezal", "bgtzal", "beqal", "bneal",
		"bdseal", "bdnsal", "bltal", "bgtal", "bleal", "bgeal",
		"bapal", "bnaal", "beqzal", "bnezal", "bapzal", "bnazal"
	};

	private static readonly HashSet<string> RelativeJumps = new(StringComparer.Ordinal) {
		"jr", "brap", "brapz", "brdns", "brdse", "breq", "breqz", "brge", "brgez",
		"brgt", "brgtz", "brle", "brlez", "brlt", "brltz", "brna", "brnan", "brnaz",
		"brne", "brnez"
	};

	private static readonly HashSet<string> ConditionalBranches = new(StringComparer.Ordinal) {
		"bltz", "bgez", "blez", "bgtz", "bdse", "bdns", "beq", "bne", "bap", "bna",
		"blt", "bgt", "ble", "bge", "beqz", "bnez", "bapz", "bnaz", "bnan",
		"bdnvl", "bdnvs",
		"brdse", "brdns", "brltz", "brgez", "brlez", "brgtz", "breq", "brne", "brap", "brna",
		"brlt", "brgt", "brle", "brge", "breqz", "brnez", "brapz", "brnaz", "brnan",
		"bltzal", "bgezal", "blezal", "bgtzal", "beqal", "bneal",
		"bdseal", "bdnsal", "bltal", "bgtal", "bleal", "bgeal",
		"bapal", "bnaal", "beqzal", "bnezal", "bapzal", "bnazal"
	};

	public static readonly Dictionary<string, string> ZeroVariantBranches = new(StringComparer.Ordinal) {
		["beq"] = "beqz",
		["bne"] = "bnez",
		["blt"] = "bltz",
		["bgt"] = "bgtz",
		["ble"] = "blez",
		["bge"] = "bgez",
		["bap"] = "bapz",
		["bna"] = "bnaz",
		["breq"] = "breqz",
		["brne"] = "brnez",
		["brlt"] = "brltz",
		["brgt"] = "brgtz",
		["brle"] = "brlez",
		["brge"] = "brgez",
		// Note: vanilla ProgrammableChip._LineOfCode has an arity bug on brapz, brnaz, bapzal, bnazal
		// (checks Length != 3 then indexes array[3]), so never lower into those four opcodes.
		["beqal"] = "beqzal",
		["bneal"] = "bnezal",
		["bltal"] = "bltzal",
		["bgtal"] = "bgtzal",
		["bleal"] = "blezal",
		["bgeal"] = "bgezal"
	};

	public static readonly Dictionary<string, string> ZeroVariantSets = new(StringComparer.Ordinal) {
		["seq"] = "seqz",
		["sne"] = "snez",
		["slt"] = "sltz",
		["sgt"] = "sgtz",
		["sle"] = "slez",
		["sge"] = "sgez",
		["sap"] = "sapz",
		["sna"] = "snaz"
	};

	public static readonly Dictionary<string, string> InvertedBranches = new(StringComparer.Ordinal) {
		["beq"] = "bne", ["bne"] = "beq",
		["blt"] = "bge", ["bge"] = "blt",
		["bgt"] = "ble", ["ble"] = "bgt",
		["beqz"] = "bnez", ["bnez"] = "beqz",
		["bltz"] = "bgez", ["bgez"] = "bltz",
		["bgtz"] = "blez", ["blez"] = "bgtz",
		["bdse"] = "bdns", ["bdns"] = "bdse",
		["bap"] = "bna", ["bna"] = "bap",
		["bapz"] = "bnaz", ["bnaz"] = "bapz",
		["breq"] = "brne", ["brne"] = "breq",
		["brlt"] = "brge", ["brge"] = "brlt",
		["brgt"] = "brle", ["brle"] = "brgt",
		["breqz"] = "brnez", ["brnez"] = "breqz",
		["brltz"] = "brgez", ["brgez"] = "brltz",
		["brgtz"] = "brlez", ["brlez"] = "brgtz",
		["brdse"] = "brdns", ["brdns"] = "brdse",
		["brap"] = "brna", ["brna"] = "brap",
		["brapz"] = "brnaz", ["brnaz"] = "brapz"
	};

	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is side-effect-free and writes its first argument.</summary>
	public static bool IsPure(string opcode) => PureFirstArgWriters.Contains(opcode);
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> writes its first argument (pure or impure).</summary>
	public static bool WritesFirstArg(string opcode) => PureFirstArgWriters.Contains(opcode) || ImpureFirstArgWriters.Contains(opcode);
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is a link-and-jump call instruction.</summary>
	public static bool IsCall(string opcode) => CallOps.Contains(opcode);
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> uses a PC-relative jump offset.</summary>
	public static bool IsRelativeJump(string opcode) => RelativeJumps.Contains(opcode);
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is a conditional branch.</summary>
	public static bool IsConditionalBranch(string opcode) => ConditionalBranches.Contains(opcode);
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> is any branch or jump.</summary>
	public static bool IsBranchOrJump(string opcode) => UnconditionalJumps.Contains(opcode) || ConditionalBranches.Contains(opcode) || opcode == "jal";
	/// <summary>Returns <c>true</c> if <paramref name="opcode"/> terminates a basic block.</summary>
	public static bool IsTerminator(string opcode) => UnconditionalJumps.Contains(opcode) || ConditionalBranches.Contains(opcode) || opcode == "hcf";

	/// <summary>Converts a relative branch opcode to its absolute equivalent when rewriting targets to labels.</summary>
	public static string RelativeToAbsolute(string opcode) => opcode switch {
		"jr" => "j",
		"breq" => "beq",
		"brne" => "bne",
		"brlt" => "blt",
		"brgt" => "bgt",
		"brle" => "ble",
		"brge" => "bge",
		"breqz" => "beqz",
		"brnez" => "bnez",
		"brltz" => "bltz",
		"brgtz" => "bgtz",
		"brlez" => "blez",
		"brgez" => "bgez",
		"brdse" => "bdse",
		"brdns" => "bdns",
		"brap" => "bap",
		"brna" => "bna",
		"brapz" => "bapz",
		"brnaz" => "bnaz",
		"brnan" => "bnan",
		_ => opcode
	};

	/// <summary>Tries to parse a direct register token (<c>r0</c>.. <c>r15</c>, <c>sp</c>, <c>ra</c>).</summary>
	public static bool TryParseRegister(string token, out int regIndex) {
		regIndex = -1;
		if (string.IsNullOrEmpty(token)) return false;
		if (token == "sp") { regIndex = RegSp; return true; }
		if (token == "ra") { regIndex = RegRa; return true; }
		if (token.Length >= 2 && token[0] == 'r' && int.TryParse(token.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 0 && n <= 15) {
			regIndex = n;
			return true;
		}
		return false;
	}

	/// <summary>Returns <c>true</c> if <paramref name="token"/> uses indirect register/device addressing (<c>rr*</c>, <c>dr*</c>, <c>rsp</c>, <c>rra</c>).</summary>
	public static bool IsIndirectOperand(string token) {
		if (string.IsNullOrEmpty(token) || token.Length < 3) return false;
		if (token[0] != 'r' && token[0] != 'd') return false;
		for (int i = 1; i < token.Length; i++) {
			if (TryParseRegister(token.Substring(i), out _)) return true;
			if (token[i] != 'r') return false;
		}
		return false;
	}

	/// <summary>Returns <c>true</c> for direct device tokens (<c>db</c>, <c>d0</c>..<c>d5</c>).</summary>
	public static bool IsDirectDevice(string token) {
		if (string.IsNullOrEmpty(token)) return false;
		if (token == "db") return true;
		return token.Length == 2 && token[0] == 'd' && token[1] >= '0' && token[1] <= '5';
	}

	/// <summary>Returns <c>true</c> if two IEEE-754 numbers are equal (NaN returns <c>false</c>; <c>-0.0</c> equals <c>+0.0</c>).</summary>
	public static bool AreNumbersEqual(double a, double b) => !double.IsNaN(a) && !double.IsNaN(b) && a.CompareTo(b) == 0;

	/// <summary>Returns <c>true</c> if <paramref name="value"/> is exact zero (<c>0.0</c> or <c>-0.0</c>).</summary>
	public static bool IsZero(double value) => AreNumbersEqual(value, 0.0);

	/// <summary>Matches Stationeers <c>ProgrammableChip</c> approximate equality (<c>sap</c>/<c>bap</c>).</summary>
	public static bool IsApprox(double a, double b, double c) =>
		Math.Abs(a - b) <= Math.Max(c * Math.Max(Math.Abs(a), Math.Abs(b)), double.Epsilon * 8.0);

	/// <summary>Normalises relative (<c>br*</c>) and link (<c>*al</c>) conditional branch opcodes to their canonical <c>b*</c> predicate form.</summary>
	public static string NormaliseBranchOpcode(string op) {
		if (string.IsNullOrEmpty(op)) return string.Empty;
		string result = op;
		if (result.Length > 2 && result[0] == 'b' && result[1] == 'r') {
			result = "b" + result.Substring(2);
		}
		if (result.Length > 3 && result.EndsWith("al", StringComparison.Ordinal)) {
			result = result.Substring(0, result.Length - 2);
		}
		return result;
	}

	private static readonly Dictionary<string, Func<double, bool>> UnaryBranchPredicates = new(StringComparer.Ordinal) {
		["beqz"] = a => IsZero(a),
		["bnez"] = a => !IsZero(a),
		["bltz"] = a => a < 0.0,
		["bgtz"] = a => a > 0.0,
		["blez"] = a => a <= 0.0,
		["bgez"] = a => a >= 0.0,
		["bnan"] = a => double.IsNaN(a)
	};

	private static readonly Dictionary<string, Func<double, double, bool>> BinaryBranchPredicates = new(StringComparer.Ordinal) {
		["beq"] = (a, b) => AreNumbersEqual(a, b),
		["bne"] = (a, b) => !AreNumbersEqual(a, b),
		["blt"] = (a, b) => a < b,
		["bgt"] = (a, b) => a > b,
		["ble"] = (a, b) => a <= b,
		["bge"] = (a, b) => a >= b,
		["bapz"] = (a, c) => IsApprox(a, 0.0, c),
		["bnaz"] = (a, c) => !IsApprox(a, 0.0, c)
	};

	private static readonly Dictionary<string, Func<double, double, double, bool>> TernaryBranchPredicates = new(StringComparer.Ordinal) {
		["bap"] = (a, b, c) => IsApprox(a, b, c),
		["bna"] = (a, b, c) => !IsApprox(a, b, c)
	};

	/// <summary>Evaluates any unary conditional branch opcode (<c>b*z</c>/<c>br*z</c>/<c>b*zal</c>/<c>bnan</c>).</summary>
	public static bool TryEvalUnaryBranch(string op, double a, out bool taken) {
		taken = false;
		if (!UnaryBranchPredicates.TryGetValue(NormaliseBranchOpcode(op), out Func<double, bool> pred)) return false;
		taken = pred(a);
		return true;
	}

	/// <summary>Evaluates any binary conditional branch opcode (<c>beq</c>..<c>bge</c>, <c>bapz</c>/<c>bnaz</c>, and relative/link forms).</summary>
	public static bool TryEvalBinaryBranch(string op, double a, double b, out bool taken, bool includeApprox = true) {
		taken = false;
		string norm = NormaliseBranchOpcode(op);
		if (!includeApprox && (norm == "bapz" || norm == "bnaz")) return false;
		if (!BinaryBranchPredicates.TryGetValue(norm, out Func<double, double, bool> pred)) return false;
		taken = pred(a, b);
		return true;
	}

	/// <summary>Evaluates any ternary conditional branch opcode (<c>bap</c>/<c>bna</c> and relative/link forms).</summary>
	public static bool TryEvalTernaryBranch(string op, double a, double b, double c, out bool taken) {
		taken = false;
		if (!TernaryBranchPredicates.TryGetValue(NormaliseBranchOpcode(op), out Func<double, double, double, bool> pred)) return false;
		taken = pred(a, b, c);
		return true;
	}

	private static double BoolToDouble(bool cond) => cond ? 1.0 : 0.0;
	private static double? EvalSqrt(double a) => a >= 0.0 ? Math.Sqrt(a) : null;
	private static double? EvalAsin(double a) => a >= -1.0 && a <= 1.0 ? Math.Asin(a) : null;
	private static double? EvalAcos(double a) => a >= -1.0 && a <= 1.0 ? Math.Acos(a) : null;
	private static double? EvalLog(double a) => a > 0.0 ? Math.Log(a) : null;

	private static readonly Dictionary<string, Func<double, double>> RuntimeUnaryOverrides = new(StringComparer.Ordinal) {
		["move"] = a => a,
		["sqrt"] = a => Math.Sqrt(a),
		["asin"] = a => Math.Asin(a),
		["acos"] = a => Math.Acos(a),
		["log"] = a => Math.Log(a)
	};

	private static readonly Dictionary<string, Func<double, double, double>> RuntimeBinaryOverrides = new(StringComparer.Ordinal) {
		["div"] = (a, b) => a / b,
		["mod"] = EvalModUnchecked
	};

	private static readonly Dictionary<string, Func<double, double, double, double>> TernaryEvaluators = new(StringComparer.Ordinal) {
		["select"] = (a, b, c) => !IsZero(a) ? b : c,
		["clamp"] = (a, b, c) => Math.Min(Math.Max(a, b), c),
		["lerp"] = (a, b, c) => a + (b - a) * Math.Max(0.0, Math.Min(1.0, c)),
		["sap"] = (a, b, c) => BoolToDouble(IsApprox(a, b, c)),
		["sna"] = (a, b, c) => BoolToDouble(!IsApprox(a, b, c))
	};

	private static readonly Dictionary<string, Func<double, double?>> UnaryEvaluators = new(StringComparer.Ordinal) {
		["abs"] = a => Math.Abs(a),
		["ceil"] = a => Math.Ceiling(a),
		["floor"] = a => Math.Floor(a),
		["round"] = a => Math.Round(a),
		["trunc"] = a => Math.Truncate(a),
		["sqrt"] = EvalSqrt,
		["sin"] = a => Math.Sin(a),
		["cos"] = a => Math.Cos(a),
		["tan"] = a => Math.Tan(a),
		["asin"] = EvalAsin,
		["acos"] = EvalAcos,
		["atan"] = a => Math.Atan(a),
		["log"] = EvalLog,
		["exp"] = a => Math.Exp(a),
		["sgn"] = EvalSign,
		["not"] = a => LongToDouble(~DoubleToLong(a)),
		["seqz"] = a => BoolToDouble(IsZero(a)),
		["snez"] = a => BoolToDouble(!IsZero(a)),
		["sltz"] = a => BoolToDouble(a < 0.0),
		["sgtz"] = a => BoolToDouble(a > 0.0),
		["slez"] = a => BoolToDouble(a <= 0.0),
		["sgez"] = a => BoolToDouble(a >= 0.0),
		["snan"] = a => BoolToDouble(double.IsNaN(a)),
		["snanz"] = a => BoolToDouble(!double.IsNaN(a))
	};

	private static readonly Dictionary<string, Func<double, double, double?>> BinaryEvaluators = new(StringComparer.Ordinal) {
		["add"] = (a, b) => a + b,
		["sub"] = (a, b) => a - b,
		["mul"] = (a, b) => a * b,
		["div"] = (a, b) => !IsZero(b) ? a / b : null,
		["mod"] = EvalMod,
		["pow"] = (a, b) => Math.Pow(a, b),
		["min"] = (a, b) => Math.Min(a, b),
		["max"] = (a, b) => Math.Max(a, b),
		["atan2"] = (a, b) => Math.Atan2(a, b),
		["and"] = (a, b) => LongToDouble(DoubleToLong(a) & DoubleToLong(b)),
		["or"] = (a, b) => LongToDouble(DoubleToLong(a) | DoubleToLong(b)),
		["xor"] = (a, b) => LongToDouble(DoubleToLong(a) ^ DoubleToLong(b)),
		["nor"] = (a, b) => LongToDouble(~(DoubleToLong(a) | DoubleToLong(b))),
		["sll"] = (a, b) => LongToDouble(DoubleToLong(a) << (int)b),
		["sla"] = (a, b) => LongToDouble(DoubleToLong(a) << (int)b),
		["sra"] = (a, b) => LongToDouble(DoubleToLong(a) >> (int)b),
		["srl"] = (a, b) => LongToDouble(DoubleToLong(a, signed: false) >> (int)b),
		["seq"] = (a, b) => AreNumbersEqual(a, b) ? 1.0 : 0.0,
		["sne"] = (a, b) => !AreNumbersEqual(a, b) ? 1.0 : 0.0,
		["slt"] = (a, b) => a < b ? 1.0 : 0.0,
		["sgt"] = (a, b) => a > b ? 1.0 : 0.0,
		["sle"] = (a, b) => a <= b ? 1.0 : 0.0,
		["sge"] = (a, b) => a >= b ? 1.0 : 0.0
	};

	private static double? EvalSign(double a) {
		if (a > 0.0) return 1.0;
		if (a < 0.0) return -1.0;
		return 0.0;
	}

	private static double EvalModUnchecked(double a, double b) {
		double m = a % b;
		return m < 0.0 ? m + Math.Abs(b) : m;
	}

	private static double? EvalMod(double a, double b) => IsZero(b) ? null : EvalModUnchecked(a, b);

	/// <summary>Evaluates a pure unary IC10 operation matching Stationeers <c>ProgrammableChip</c> semantics.</summary>
	public static bool TryEvalUnary(string op, double a, out double result, bool allowDomainErrors = false) {
		result = 0.0;
		if (allowDomainErrors && RuntimeUnaryOverrides.TryGetValue(op, out Func<double, double> runtimeEval)) {
			result = runtimeEval(a);
			return true;
		}
		if (!UnaryEvaluators.TryGetValue(op, out Func<double, double?> eval)) return false;
		double? val = eval(a);
		if (!val.HasValue) return false;
		result = val.Value;
		return true;
	}

	/// <summary>Evaluates a pure binary IC10 operation matching Stationeers <c>ProgrammableChip</c> semantics.</summary>
	public static bool TryEvalBinary(string op, double a, double b, out double result, bool allowDomainErrors = false) {
		result = 0.0;
		if (allowDomainErrors && RuntimeBinaryOverrides.TryGetValue(op, out Func<double, double, double> runtimeEval)) {
			result = runtimeEval(a, b);
			return true;
		}
		if (!BinaryEvaluators.TryGetValue(op, out Func<double, double, double?> eval)) return false;
		double? val = eval(a, b);
		if (!val.HasValue) return false;
		result = val.Value;
		return true;
	}

	/// <summary>Evaluates a pure ternary IC10 operation matching Stationeers <c>ProgrammableChip</c> semantics.</summary>
	public static bool TryEvalTernary(string op, double a, double b, double c, out double result, bool includeApprox = false) {
		result = 0.0;
		if (!includeApprox && (op == "sap" || op == "sna")) return false;
		if (!TernaryEvaluators.TryGetValue(op, out Func<double, double, double, double> eval)) return false;
		result = eval(a, b, c);
		return true;
	}
}
