// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Stationeers.Compiler;

namespace Stationeers.Compiler.Vm;

/// <summary>
/// Deterministic in-process IC10 virtual machine used to verify semantic equivalence
/// between unminified and optimised compiler outputs across multi-tick execution.
/// </summary>
public sealed class Ic10ReferenceVm {
	private static double BoolToDouble(bool cond) => cond ? 1.0 : 0.0;

	private static readonly Dictionary<string, Func<double, double>> UnaryOps = new(StringComparer.Ordinal) {
		["move"] = a => a,
		["abs"] = a => Math.Abs(a),
		["sqrt"] = a => Math.Sqrt(a),
		["round"] = a => Math.Round(a),
		["trunc"] = a => Math.Truncate(a),
		["ceil"] = a => Math.Ceiling(a),
		["floor"] = a => Math.Floor(a),
		["log"] = a => Math.Log(a),
		["exp"] = a => Math.Exp(a),
		["sin"] = a => Math.Sin(a),
		["cos"] = a => Math.Cos(a),
		["tan"] = a => Math.Tan(a),
		["asin"] = a => Math.Asin(a),
		["acos"] = a => Math.Acos(a),
		["atan"] = a => Math.Atan(a),
		["sgn"] = EvalSign,
		["not"] = a => Ic10Isa.LongToDouble(~Ic10Isa.DoubleToLong(a)),
		["seqz"] = a => BoolToDouble(Ic10Isa.IsZero(a)),
		["snez"] = a => BoolToDouble(!Ic10Isa.IsZero(a)),
		["sltz"] = a => BoolToDouble(a < 0.0),
		["sgtz"] = a => BoolToDouble(a > 0.0),
		["slez"] = a => BoolToDouble(a <= 0.0),
		["sgez"] = a => BoolToDouble(a >= 0.0),
		["snan"] = a => BoolToDouble(double.IsNaN(a)),
		["snanz"] = a => BoolToDouble(!double.IsNaN(a))
	};

	private static readonly Dictionary<string, Func<double, double, double>> BinaryOps = new(StringComparer.Ordinal) {
		["add"] = (a, b) => a + b,
		["sub"] = (a, b) => a - b,
		["mul"] = (a, b) => a * b,
		["div"] = (a, b) => a / b,
		["mod"] = EvalMod,
		["pow"] = (a, b) => Math.Pow(a, b),
		["min"] = (a, b) => Math.Min(a, b),
		["max"] = (a, b) => Math.Max(a, b),
		["atan2"] = (a, b) => Math.Atan2(a, b),
		["and"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) & Ic10Isa.DoubleToLong(b)),
		["or"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) | Ic10Isa.DoubleToLong(b)),
		["xor"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) ^ Ic10Isa.DoubleToLong(b)),
		["nor"] = (a, b) => Ic10Isa.LongToDouble(~(Ic10Isa.DoubleToLong(a) | Ic10Isa.DoubleToLong(b))),
		["sll"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) << (int)b),
		["sla"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) << (int)b),
		["srl"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a, signed: false) >> (int)b),
		["sra"] = (a, b) => Ic10Isa.LongToDouble(Ic10Isa.DoubleToLong(a) >> (int)b),
		["seq"] = (a, b) => Ic10Isa.AreNumbersEqual(a, b) ? 1.0 : 0.0,
		["sne"] = (a, b) => !Ic10Isa.AreNumbersEqual(a, b) ? 1.0 : 0.0,
		["slt"] = (a, b) => a < b ? 1.0 : 0.0,
		["sgt"] = (a, b) => a > b ? 1.0 : 0.0,
		["sle"] = (a, b) => a <= b ? 1.0 : 0.0,
		["sge"] = (a, b) => a >= b ? 1.0 : 0.0
	};

	private static readonly Dictionary<string, Func<double, double, double, double>> TernaryOps = new(StringComparer.Ordinal) {
		["clamp"] = (v, lo, hi) => Math.Min(Math.Max(v, lo), hi),
		["lerp"] = (a, b, t) => a + (b - a) * Math.Max(0.0, Math.Min(1.0, t)),
		["select"] = (c, whenTrue, whenFalse) => !Ic10Isa.IsZero(c) ? whenTrue : whenFalse,
		["sap"] = (a, b, c) => BoolToDouble(IsApprox(a, b, c)),
		["sna"] = (a, b, c) => BoolToDouble(!IsApprox(a, b, c))
	};

	private static bool IsApprox(double a, double b, double c) =>
		Math.Abs(a - b) <= Math.Max(c * Math.Max(Math.Abs(a), Math.Abs(b)), double.Epsilon * 8.0);

	private static readonly Dictionary<string, Func<double, bool>> UnaryBranchPredicates = new(StringComparer.Ordinal) {
		["beqz"] = a => Ic10Isa.IsZero(a),
		["bnez"] = a => !Ic10Isa.IsZero(a),
		["bltz"] = a => a < 0.0,
		["bgtz"] = a => a > 0.0,
		["blez"] = a => a <= 0.0,
		["bgez"] = a => a >= 0.0,
		["bnan"] = a => double.IsNaN(a),
		["breqz"] = a => Ic10Isa.IsZero(a),
		["brnez"] = a => !Ic10Isa.IsZero(a),
		["brltz"] = a => a < 0.0,
		["brgtz"] = a => a > 0.0,
		["brlez"] = a => a <= 0.0,
		["brgez"] = a => a >= 0.0,
		["brnan"] = a => double.IsNaN(a),
		["beqzal"] = a => Ic10Isa.IsZero(a),
		["bnezal"] = a => !Ic10Isa.IsZero(a),
		["bltzal"] = a => a < 0.0,
		["bgtzal"] = a => a > 0.0,
		["blezal"] = a => a <= 0.0,
		["bgezal"] = a => a >= 0.0
	};

	private static readonly Dictionary<string, Func<double, double, bool>> BinaryBranchPredicates = new(StringComparer.Ordinal) {
		["beq"] = (a, b) => Ic10Isa.AreNumbersEqual(a, b),
		["bne"] = (a, b) => !Ic10Isa.AreNumbersEqual(a, b),
		["blt"] = (a, b) => a < b,
		["bgt"] = (a, b) => a > b,
		["ble"] = (a, b) => a <= b,
		["bge"] = (a, b) => a >= b,
		["bapz"] = (a, c) => IsApprox(a, 0.0, c),
		["bnaz"] = (a, c) => !IsApprox(a, 0.0, c),
		["breq"] = (a, b) => Ic10Isa.AreNumbersEqual(a, b),
		["brne"] = (a, b) => !Ic10Isa.AreNumbersEqual(a, b),
		["brlt"] = (a, b) => a < b,
		["brgt"] = (a, b) => a > b,
		["brle"] = (a, b) => a <= b,
		["brge"] = (a, b) => a >= b,
		["brapz"] = (a, c) => IsApprox(a, 0.0, c),
		["brnaz"] = (a, c) => !IsApprox(a, 0.0, c),
		["beqal"] = (a, b) => Ic10Isa.AreNumbersEqual(a, b),
		["bneal"] = (a, b) => !Ic10Isa.AreNumbersEqual(a, b),
		["bltal"] = (a, b) => a < b,
		["bgtal"] = (a, b) => a > b,
		["bleal"] = (a, b) => a <= b,
		["bgeal"] = (a, b) => a >= b,
		["bapzal"] = (a, c) => IsApprox(a, 0.0, c),
		["bnazal"] = (a, c) => !IsApprox(a, 0.0, c)
	};

	private static readonly Dictionary<string, Func<double, double, double, bool>> TernaryBranchPredicates = new(StringComparer.Ordinal) {
		["bap"] = (a, b, c) => IsApprox(a, b, c),
		["bna"] = (a, b, c) => !IsApprox(a, b, c),
		["brap"] = (a, b, c) => IsApprox(a, b, c),
		["brna"] = (a, b, c) => !IsApprox(a, b, c),
		["bapal"] = (a, b, c) => IsApprox(a, b, c),
		["bnaal"] = (a, b, c) => !IsApprox(a, b, c)
	};

	private static readonly Dictionary<string, Action<Ic10ReferenceVm, string[], int>> SpecialOps = new(StringComparer.Ordinal) {
		["ext"] = (vm, tok, _) => vm.ExecExt(tok),
		["ins"] = (vm, tok, _) => vm.ExecIns(tok),
		["poke"] = (vm, tok, _) => vm.ExecPoke(tok),
		["get"] = (vm, tok, _) => vm.ExecGet(tok),
		["put"] = (vm, tok, _) => vm.ExecPut(tok),
		["sapz"] = (vm, tok, _) => vm.WriteReg(tok[1], BoolToDouble(IsApprox(vm.ReadVal(tok[2]), 0.0, vm.ReadVal(tok[3])))),
		["snaz"] = (vm, tok, _) => vm.WriteReg(tok[1], BoolToDouble(!IsApprox(vm.ReadVal(tok[2]), 0.0, vm.ReadVal(tok[3])))),
		["l"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice(vm.ResolveAlias(tok[2]), tok[3])),
		["s"] = (vm, tok, _) => vm.ExecDeviceWrite(vm.ResolveAlias(tok[1]), tok[2], vm.ReadVal(tok[3])),
		["ls"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice(vm.ResolveAlias(tok[2]) + ":slot" + vm.FormatVal(tok[3]), tok[4])),
		["ss"] = (vm, tok, _) => vm.ExecDeviceWrite(vm.ResolveAlias(tok[1]) + ":slot" + vm.FormatVal(tok[2]), tok[3], vm.ReadVal(tok[4])),
		["lr"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice(vm.ResolveAlias(tok[2]) + ":reagent:" + tok[3], vm.FormatVal(tok[4]))),
		["lb"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("batch:" + vm.FormatVal(tok[2]), tok[3])),
		["sb"] = (vm, tok, _) => vm.ExecDeviceWrite("batch:" + vm.FormatVal(tok[1]), tok[2], vm.ReadVal(tok[3])),
		["lbn"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("batch:" + vm.FormatVal(tok[2]) + ":" + vm.FormatVal(tok[3]), tok[4])),
		["sbn"] = (vm, tok, _) => vm.ExecDeviceWrite("batch:" + vm.FormatVal(tok[1]) + ":" + vm.FormatVal(tok[2]), tok[3], vm.ReadVal(tok[4])),
		["lbs"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("batch:" + vm.FormatVal(tok[2]) + ":slot" + vm.FormatVal(tok[3]), tok[4])),
		["lbns"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("batch:" + vm.FormatVal(tok[2]) + ":" + vm.FormatVal(tok[3]) + ":slot" + vm.FormatVal(tok[4]), tok[5])),
		["ld"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("ref:" + vm.FormatVal(tok[2]), tok[3])),
		["sd"] = (vm, tok, _) => vm.ExecDeviceWrite("ref:" + vm.FormatVal(tok[1]), tok[2], vm.ReadVal(tok[3])),
		["getd"] = (vm, tok, _) => vm.WriteReg(tok[1], vm.GetDevice("ref:" + vm.FormatVal(tok[2]) + ":stack", vm.FormatVal(tok[3]))),
		["putd"] = (vm, tok, _) => vm.ExecDeviceWrite("ref:" + vm.FormatVal(tok[1]) + ":stack", vm.FormatVal(tok[2]), vm.ReadVal(tok[3])),
		["sdse"] = (vm, tok, _) => vm.WriteReg(tok[1], BoolToDouble(vm.Devices.ContainsKey(vm.ResolveAlias(tok[2])))),
		["sdns"] = (vm, tok, _) => vm.WriteReg(tok[1], BoolToDouble(!vm.Devices.ContainsKey(vm.ResolveAlias(tok[2])))),
		["bdse"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: true),
		["bdns"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: false),
		["brdse"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: true),
		["brdns"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: false),
		["bdseal"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: true),
		["bdnsal"] = (vm, tok, curPc) => vm.ExecDeviceBranch(tok[0], tok[1], tok[2], curPc, expectSet: false),
		["clr"] = (vm, tok, _) => vm.ExecClear(vm.ResolveAlias(tok[1])),
		["clrd"] = (vm, tok, _) => vm.ExecClear("ref:" + vm.FormatVal(tok[1])),
		["rand"] = (vm, tok, _) => vm.WriteReg(tok[1], 0.5),
		["push"] = (vm, tok, _) => vm.ExecPush(tok),
		["pop"] = (vm, tok, _) => vm.ExecPop(tok),
		["peek"] = (vm, tok, _) => vm.ExecPeek(tok),
		["j"] = (vm, tok, _) => vm._pc = (int)vm.ReadTarget(tok[1]),
		["jr"] = (vm, tok, curPc) => vm._pc = curPc + (int)vm.ReadTarget(tok[1]),
		["jal"] = (vm, tok, curPc) => { vm.Registers[Ic10Isa.RegRa] = curPc + 1; vm._pc = (int)vm.ReadTarget(tok[1]); }
	};

	public readonly double[] Registers = new double[18]; // 0..15 = r0..r15, 16 = sp, 17 = ra
	public double[] Stack { get; }
	public int MaxOpsPerTick { get; }
	public Dictionary<string, Dictionary<string, double>> Devices { get; } = new(StringComparer.Ordinal);
	public List<(string Device, string Property, double Value)> WriteTrace { get; } = new();
	public int InstructionsExecuted { get; private set; }

	public Ic10ReferenceVm(int stackSize = 512, int maxOpsPerTick = 128) {
		Stack = new double[stackSize > 0 ? stackSize : 512];
		MaxOpsPerTick = maxOpsPerTick > 0 ? maxOpsPerTick : 128;
	}

	private readonly Dictionary<string, double> _defines = new(StringComparer.Ordinal);
	private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
	private readonly List<string[]> _lines = new();
	private int _pc;

	private static double EvalSign(double v) {
		if (v > 0.0) return 1.0;
		if (v < 0.0) return -1.0;
		return 0.0;
	}

	private static double EvalMod(double a, double b) {
		double rem = a % b;
		return rem < 0.0 ? rem + Math.Abs(b) : rem;
	}

	/// <summary>Sets a device property value in the simulated network.</summary>
	public void SetDevice(string device, string property, double value) {
		if (!Devices.TryGetValue(device, out Dictionary<string, double> props)) {
			props = new Dictionary<string, double>(StringComparer.Ordinal);
			Devices[device] = props;
		}
		props[property] = value;
	}

	/// <summary>Reads a device property value from the simulated network, defaulting to <c>0</c>.</summary>
	public double GetDevice(string device, string property) {
		if (Devices.TryGetValue(device, out Dictionary<string, double> props) && props.TryGetValue(property, out double val)) {
			return val;
		}
		return 0.0;
	}

	/// <summary>Loads and parses an IC10 script into the VM.</summary>
	public void Load(string code) {
		_defines.Clear();
		_aliases.Clear();
		_labels.Clear();
		_lines.Clear();
		_pc = 0;
		InstructionsExecuted = 0;

		string[] rawLines = (code ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
		for (int i = 0; i < rawLines.Length; i++) {
			string raw = rawLines[i];
			int hash = FindUnquotedHash(raw);
			string cleaned = (hash >= 0 ? raw.Substring(0, hash) : raw).Trim();
			string[] tokens = Tokenise(cleaned);
			_lines.Add(tokens);

			if (tokens.Length == 1 && tokens[0].EndsWith(":", StringComparison.Ordinal)) {
				string lbl = tokens[0].TrimEnd(':');
				if (!string.IsNullOrEmpty(lbl)) _labels[lbl] = i;
			} else if (tokens.Length >= 3 && tokens[0].Equals("define", StringComparison.OrdinalIgnoreCase) && TryEvalLiteral(tokens[2], out double val)) {
				_defines[tokens[1]] = val;
			}
		}
	}

	/// <summary>Executes up to <paramref name="ticks"/> ticks (each tick runs up to 128 instructions or until <c>yield</c>).</summary>
	public void RunTicks(int ticks, Action<int, Ic10ReferenceVm> beforeTick = null) {
		for (int tick = 0; tick < ticks; tick++) {
			beforeTick?.Invoke(tick, this);
			if (!RunSingleTick()) return;
		}
	}

	private bool RunSingleTick() {
		int steps = 0;
		while (steps < MaxOpsPerTick && _pc >= 0 && _pc < _lines.Count) {
			string[] tok = _lines[_pc];
			int curPc = _pc;
			_pc++;
			steps++;
			InstructionsExecuted++;

			TickStepResult step = ExecuteStep(tok, curPc);
			if (step == TickStepResult.Yield) break;
			if (step == TickStepResult.Halt) return false;
		}
		return true;
	}

	private enum TickStepResult {
		Continue,
		Yield,
		Halt
	}

	private TickStepResult ExecuteStep(string[] tok, int curPc) {
		if (tok.Length == 0 || (tok.Length == 1 && tok[0].EndsWith(":", StringComparison.Ordinal))) {
			return TickStepResult.Continue;
		}
		string op = tok[0];
		if (op == "define") return TickStepResult.Continue;
		if (op == "alias" && tok.Length >= 3) {
			_aliases[tok[1]] = tok[2];
			return TickStepResult.Continue;
		}
		if (op == "yield" || op == "sleep") return TickStepResult.Yield;
		if (op == "hcf") return TickStepResult.Halt;

		ExecuteInstruction(op, tok, curPc);
		return TickStepResult.Continue;
	}

	private void ExecuteInstruction(string op, string[] tok, int curPc) {
		if (UnaryOps.TryGetValue(op, out Func<double, double> unary)) {
			WriteReg(tok[1], unary(ReadVal(tok[2])));
			return;
		}
		if (BinaryOps.TryGetValue(op, out Func<double, double, double> binary)) {
			WriteReg(tok[1], binary(ReadVal(tok[2]), ReadVal(tok[3])));
			return;
		}
		if (TernaryOps.TryGetValue(op, out Func<double, double, double, double> ternary)) {
			WriteReg(tok[1], ternary(ReadVal(tok[2]), ReadVal(tok[3]), ReadVal(tok[4])));
			return;
		}
		if (TryExecuteBranch(op, tok, curPc)) {
			return;
		}
		if (SpecialOps.TryGetValue(op, out Action<Ic10ReferenceVm, string[], int> special)) {
			special(this, tok, curPc);
			return;
		}
		throw new NotSupportedException($"IC10 Reference VM does not implement opcode '{op}' at line {curPc}");
	}

	private bool TryExecuteBranch(string op, string[] tok, int curPc) {
		if (UnaryBranchPredicates.TryGetValue(op, out Func<double, bool> unaryPred)) {
			if (unaryPred(ReadVal(tok[1]))) {
				ApplyBranchJump(op, tok[2], curPc);
			}
			return true;
		}
		if (BinaryBranchPredicates.TryGetValue(op, out Func<double, double, bool> binaryPred)) {
			if (binaryPred(ReadVal(tok[1]), ReadVal(tok[2]))) {
				ApplyBranchJump(op, tok[3], curPc);
			}
			return true;
		}
		if (TernaryBranchPredicates.TryGetValue(op, out Func<double, double, double, bool> ternaryPred)) {
			if (ternaryPred(ReadVal(tok[1]), ReadVal(tok[2]), ReadVal(tok[3]))) {
				ApplyBranchJump(op, tok[4], curPc);
			}
			return true;
		}
		return false;
	}

	private string FormatVal(string token) => ReadVal(token).ToString(CultureInfo.InvariantCulture);

	private void ExecDeviceBranch(string op, string devTok, string targetTok, int curPc, bool expectSet) {
		bool isSet = Devices.ContainsKey(ResolveAlias(devTok));
		if (isSet == expectSet) {
			ApplyBranchJump(op, targetTok, curPc);
		}
	}

	private void ExecClear(string dev) {
		if (dev == "db") {
			Array.Clear(Stack, 0, Stack.Length);
			Registers[Ic10Isa.RegSp] = 0.0;
		}
		Devices.Remove(dev);
	}

	private void ApplyBranchJump(string op, string targetToken, int curPc) {
		if (Ic10Isa.IsCall(op)) {
			Registers[Ic10Isa.RegRa] = curPc + 1;
		}
		int target = (int)ReadTarget(targetToken);
		_pc = Ic10Isa.IsRelativeJump(op) ? (curPc + target) : target;
	}

	private void ExecExt(string[] tok) {
		long raw = Ic10Isa.DoubleToLong(ReadVal(tok[2]), signed: false) & 0x1FFFFFFFFFFFFFL;
		int off = (int)ReadVal(tok[3]);
		int len = (int)ReadVal(tok[4]);
		if (off < 0 || off >= 53 || len <= 0 || off + len > 53) throw new InvalidOperationException("ext out of range");
		ulong mask = (ulong)(((len == 53) ? 9007199254740991L : ((1L << len) - 1)) << off);
		WriteReg(tok[1], Ic10Isa.LongToDouble((long)(((ulong)raw & mask) >> off)));
	}

	private void ExecIns(string[] tok) {
		int dstIdx = ResolveRegisterIndex(tok[1]);
		long val = Ic10Isa.DoubleToLong(ReadVal(tok[2]), signed: false) & 0x1FFFFFFFFFFFFFL;
		int off = (int)ReadVal(tok[3]);
		int len = (int)ReadVal(tok[4]);
		if (off < 0 || off >= 53 || len <= 0 || off + len > 53) throw new InvalidOperationException("ins out of range");
		ulong full = 9007199254740991UL;
		long baseVal = Ic10Isa.DoubleToLong(Registers[dstIdx], signed: false) & (long)full;
		ulong fieldMask = len == 53 ? full : (ulong)((1L << len) - 1);
		ulong shiftedMask = fieldMask << off;
		ulong res = (((ulong)baseVal & ~shiftedMask) | ((((ulong)val & fieldMask) << off) & shiftedMask)) & full;
		Registers[dstIdx] = Ic10Isa.LongToDouble((long)res);
	}

	private void ExecPoke(string[] tok) {
		int addr = (int)ReadVal(tok[1]);
		if (addr < 0 || addr >= Stack.Length) throw new InvalidOperationException("poke out of bounds");
		Stack[addr] = ReadVal(tok[2]);
	}

	private void ExecGet(string[] tok) {
		int addr = (int)ReadVal(tok[3]);
		if (addr < 0 || addr >= Stack.Length) throw new InvalidOperationException("get out of bounds");
		WriteReg(tok[1], Stack[addr]);
	}

	private void ExecPut(string[] tok) {
		int addr = (int)ReadVal(tok[2]);
		if (addr < 0 || addr >= Stack.Length) throw new InvalidOperationException("put out of bounds");
		Stack[addr] = ReadVal(tok[3]);
	}

	private void ExecDeviceWrite(string dev, string prop, double val) {
		SetDevice(dev, prop, val);
		WriteTrace.Add((dev, prop, val));
	}

	private void ExecPush(string[] tok) {
		int sp = (int)Registers[Ic10Isa.RegSp];
		Stack[sp] = ReadVal(tok[1]);
		Registers[Ic10Isa.RegSp] = sp + 1;
	}

	private void ExecPop(string[] tok) {
		int sp = (int)Registers[Ic10Isa.RegSp] - 1;
		Registers[Ic10Isa.RegSp] = sp;
		WriteReg(tok[1], Stack[sp]);
	}

	private void ExecPeek(string[] tok) {
		int sp = (int)Registers[Ic10Isa.RegSp] - 1;
		WriteReg(tok[1], Stack[sp]);
	}

	private string ResolveAlias(string token) {
		string cur = token;
		int guard = 0;
		while (_aliases.TryGetValue(cur, out string next) && guard++ < 8) {
			cur = next;
		}
		return cur;
	}

	private int ResolveRegisterIndex(string token) {
		string resolved = ResolveAlias(token);
		if (Ic10Isa.TryParseRegister(resolved, out int idx)) {
			return idx;
		}
		if (resolved.Length >= 3 && resolved[0] == 'r' && resolved[1] == 'r') {
			int inner = ResolveRegisterIndex(resolved.Substring(1));
			return (int)Registers[inner];
		}
		throw new InvalidOperationException($"Invalid register '{token}' (resolved '{resolved}')");
	}

	private void WriteReg(string token, double value) {
		int idx = ResolveRegisterIndex(token);
		Registers[idx] = value;
	}

	private double ReadTarget(string token) {
		if (_labels.TryGetValue(token, out int lineIdx)) return lineIdx;
		return ReadVal(token);
	}

	private double ReadVal(string token) {
		string resolved = ResolveAlias(token);
		if (_defines.TryGetValue(resolved, out double defVal)) return defVal;
		if (_labels.TryGetValue(resolved, out int lblLine)) return lblLine;
		if (Ic10Isa.BuiltinConstants.TryGetValue(resolved, out double builtin)) return builtin;
		if (Ic10Isa.TryParseRegister(resolved, out int idx)) return Registers[idx];
		if (resolved.Length >= 3 && resolved[0] == 'r' && resolved[1] == 'r') {
			int indirectIdx = ResolveRegisterIndex(resolved);
			return Registers[indirectIdx];
		}
		if (TryEvalLiteral(resolved, out double lit)) return lit;
		throw new InvalidOperationException($"Cannot evaluate IC10 operand '{token}'");
	}

	private static bool TryEvalLiteral(string token, out double value) {
		value = 0.0;
		if (string.IsNullOrEmpty(token)) return false;
		if (TryEvalMacroLiteral(token, out value)) return true;
		if (TryEvalPrefixedLiteral(token, out value)) return true;
		// Match ProgrammableChip.DoubleValueVariable: NumberStyles.Number rejects scientific notation (1e5).
		return double.TryParse(token, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
	}

	private static bool TryEvalMacroLiteral(string token, out double value) {
		value = 0.0;
		if (token.StartsWith("HASH(\"", StringComparison.Ordinal) && token.EndsWith("\")", StringComparison.Ordinal)) {
			value = Ic10CodeGen.ComputeCrc32Signed(token.Substring(6, token.Length - 8));
			return true;
		}
		if (token.StartsWith("STR(\"", StringComparison.Ordinal)
			&& token.EndsWith("\")", StringComparison.Ordinal)
			&& Ic10CodeGen.TryPackAsciiString(token.Substring(5, token.Length - 7), out long packed)) {
			value = packed;
			return true;
		}
		return false;
	}

	private static bool TryEvalPrefixedLiteral(string token, out double value) {
		value = 0.0;
		if (token[0] == '%' && token.Length > 1) {
			value = Convert.ToInt64(token.Substring(1).Replace("_", string.Empty), 2);
			return true;
		}
		if (token[0] == '$' && token.Length > 1) {
			value = Convert.ToInt64(token.Substring(1).Replace("_", string.Empty), 16);
			return true;
		}
		if (token.Length > 2 && token[0] == '-' && token[1] == '$') {
			value = -Convert.ToInt64(token.Substring(2).Replace("_", string.Empty), 16);
			return true;
		}
		return false;
	}

	private static int FindUnquotedHash(string s) {
		bool inQuotes = false;
		for (int i = 0; i < s.Length; i++) {
			if (s[i] == '"') inQuotes = !inQuotes;
			else if (!inQuotes && s[i] == '#') return i;
		}
		return -1;
	}

	private static string[] Tokenise(string code) {
		if (string.IsNullOrWhiteSpace(code)) return Array.Empty<string>();
		List<string> tokens = new();
		int i = 0;
		while (i < code.Length) {
			i = SkipWhitespace(code, i);
			if (i >= code.Length) break;
			int start = i;
			i = ReadTokenEnd(code, i);
			tokens.Add(code.Substring(start, i - start));
		}
		return tokens.ToArray();
	}

	private static int SkipWhitespace(string code, int i) {
		while (i < code.Length && (code[i] == ' ' || code[i] == '\t')) i++;
		return i;
	}

	private static int ReadTokenEnd(string code, int i) {
		bool inQuotes = false;
		while (i < code.Length) {
			char c = code[i];
			if (c == '"') {
				inQuotes = !inQuotes;
			} else if (!inQuotes && (c == ' ' || c == '\t')) {
				break;
			}
			i++;
		}
		return i;
	}
}
