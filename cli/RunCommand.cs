// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Stationeers.Compiler.Vm;

namespace Stationeers.Compiler.Cli;

/// <summary>Implements the <c>ic10c run</c> reference-VM runner and differential equivalence verifier.</summary>
internal static class RunCommand {
	private sealed class RunArgs {
		public string InputPath { get; set; }
		public int Ticks { get; set; } = 1;
		public bool CompileFirst { get; set; }
		public bool VerifyEquivalence { get; set; }
		public bool AllowLongStrings { get; set; }
		public Ic10ChipProfile Profile { get; set; } = Ic10ChipProfile.Vanilla;
		public List<string> IncludeDirs { get; } = new();
		public List<(string Device, string Property, double Value)> DeviceInputs { get; } = new();
	}

	public static int Execute(string[] args) {
		if (!TryParseArgs(args, out RunArgs opts, out string parseError)) {
			Console.Error.WriteLine(parseError);
			return 2;
		}
		if (string.IsNullOrEmpty(opts.InputPath)) {
			Console.Error.WriteLine("Usage: ic10c run <file|-> [--ticks N] [--compile] [--verify] [--vt10] [--chip <name>] [--device d0:Prop=Val]");
			return 2;
		}
		if (!CliIo.TryReadSource(opts.InputPath, out string source, out string displayName, out string readErr)) {
			Console.Error.WriteLine(readErr);
			return 1;
		}

		Func<string, string> resolver = CliIo.CreateIncludeResolver(opts.InputPath, opts.IncludeDirs);
		if (opts.VerifyEquivalence) {
			return ExecuteVerify(source, displayName, opts, resolver);
		}
		return ExecuteSingle(source, displayName, opts, resolver);
	}

	private static int ExecuteSingle(string source, string displayName, RunArgs opts, Func<string, string> resolver) {
		Ic10CompileResult compiled = Ic10Compiler.Compile(
			source,
			displayName,
			minify: opts.CompileFirst,
			includeResolver: resolver,
			targetMaxLines: opts.Profile.MaxLines,
			targetStackSize: opts.Profile.StackSize,
			targetOpsPerTick: opts.Profile.OpsPerTick
		);
		if (!compiled.Success) {
			Console.Error.WriteLine($"compile error: {compiled.ErrorMessage}");
			return 1;
		}

		try {
			Ic10ReferenceVm vm = CreateVm(opts, compiled.Code);
			vm.RunTicks(opts.Ticks);
			PrintVmState(vm);
			return 0;
		} catch (Exception ex) when (ex is InvalidOperationException || ex is IndexOutOfRangeException || ex is NotSupportedException) {
			Console.Error.WriteLine($"runtime error: {ex.Message}");
			return 1;
		}
	}

	private static int ExecuteVerify(string source, string displayName, RunArgs opts, Func<string, string> resolver) {
		Ic10CompileResult baseline = Ic10Compiler.Compile(source, displayName, minify: false, includeResolver: resolver);
		Ic10CompileResult optimised = Ic10Compiler.Compile(
			source,
			displayName,
			minify: true,
			includeResolver: resolver,
			targetMaxLines: opts.Profile.MaxLines,
			targetStackSize: opts.Profile.StackSize,
			targetOpsPerTick: opts.Profile.OpsPerTick
		);
		if (!baseline.Success || !optimised.Success) {
			Console.Error.WriteLine($"compile error: {(baseline.Success ? optimised.ErrorMessage : baseline.ErrorMessage)}");
			return 1;
		}

		try {
			Ic10ReferenceVm vmBase = CreateVm(opts, baseline.Code);
			Ic10ReferenceVm vmOpt = CreateVm(opts, optimised.Code);
			vmBase.RunTicks(opts.Ticks);
			vmOpt.RunTicks(opts.Ticks);
			return CompareWriteTraces(vmBase, vmOpt, baseline.LineCount, optimised.LineCount);
		} catch (Exception ex) when (ex is InvalidOperationException || ex is IndexOutOfRangeException || ex is NotSupportedException) {
			Console.Error.WriteLine($"runtime error: {ex.Message}");
			return 1;
		}
	}

	private static Ic10ReferenceVm CreateVm(RunArgs opts, string code) {
		Ic10ReferenceVm vm = new(opts.Profile.StackSize, opts.Profile.OpsPerTick, opts.AllowLongStrings);
		for (int i = 0; i < opts.DeviceInputs.Count; i++) {
			(string dev, string prop, double val) = opts.DeviceInputs[i];
			vm.SetDevice(dev, prop, val);
		}
		vm.Load(code);
		return vm;
	}

	private static int CompareWriteTraces(Ic10ReferenceVm vmBase, Ic10ReferenceVm vmOpt, int baseLines, int optLines) {
		if (vmBase.WriteTrace.Count != vmOpt.WriteTrace.Count) {
			Console.Error.WriteLine(
				$"MISMATCH write trace length: baseline={vmBase.WriteTrace.Count}, optimised={vmOpt.WriteTrace.Count}"
			);
			return 1;
		}

		for (int i = 0; i < vmBase.WriteTrace.Count; i++) {
			var a = vmBase.WriteTrace[i];
			var b = vmOpt.WriteTrace[i];
			if (a.Device != b.Device || a.Property != b.Property || !ValuesMatch(a.Value, b.Value)) {
				Console.Error.WriteLine(
					$"MISMATCH trace[{i}]: baseline=({a.Device}.{a.Property}={a.Value:R}), optimised=({b.Device}.{b.Property}={b.Value:R})"
				);
				return 1;
			}
		}

		Console.WriteLine(
			$"OK: {vmBase.WriteTrace.Count} writes match ({baseLines} -> {optLines} lines, {vmBase.InstructionsExecuted} -> {vmOpt.InstructionsExecuted} ops)."
		);
		return 0;
	}

	internal static bool ValuesMatch(double a, double b) {
		if (double.IsNaN(a) && double.IsNaN(b)) return true;
		if (double.IsInfinity(a) || double.IsInfinity(b)) {
			return double.IsPositiveInfinity(a) == double.IsPositiveInfinity(b)
				&& double.IsNegativeInfinity(a) == double.IsNegativeInfinity(b);
		}
		return Math.Abs(a - b) <= 1e-9;
	}

	private static void PrintVmState(Ic10ReferenceVm vm) {
		Console.WriteLine($"Executed: {vm.InstructionsExecuted} instructions");
		Console.WriteLine("Registers:");
		for (int i = 0; i < 16; i++) {
			if (Math.Abs(vm.Registers[i]) > 0.0 || double.IsNaN(vm.Registers[i])) {
				Console.WriteLine($"  r{i} = {vm.Registers[i]:R}");
			}
		}
		Console.WriteLine($"  sp = {vm.Registers[16]:R}, ra = {vm.Registers[17]:R}");
		if (vm.WriteTrace.Count > 0) {
			Console.WriteLine("Device writes:");
			for (int i = 0; i < vm.WriteTrace.Count; i++) {
				var w = vm.WriteTrace[i];
				Console.WriteLine($"  {w.Device}.{w.Property} = {w.Value:R}");
			}
		}
	}

	private static bool TryParseArgs(string[] args, out RunArgs opts, out string error) {
		opts = new RunArgs();
		error = string.Empty;
		for (int i = 0; i < args.Length; i++) {
			if (!TryHandleFlag(args, ref i, args[i], opts, out error)) {
				return false;
			}
		}
		return true;
	}

	private static bool TryHandleFlag(string[] args, ref int i, string arg, RunArgs opts, out string error) {
		error = string.Empty;
		if (arg == "--compile") { opts.CompileFirst = true; return true; }
		if (arg == "--verify") { opts.VerifyEquivalence = true; return true; }
		if (arg == "--vt10") { opts.AllowLongStrings = true; return true; }
		if (arg == "--ticks") return TryParseTicks(args, ref i, opts, out error);
		if (arg == "--device") return TryParseDeviceInput(args, ref i, opts, out error);
		if (arg == "-I" || arg == "--include") return TryParseInclude(args, ref i, arg, opts, out error);
		if (arg == "--chip") return TryParseChip(args, ref i, opts, out error);
		return TryAssignInput(arg, opts, out error);
	}

	private static bool TryAssignInput(string arg, RunArgs opts, out string error) {
		error = string.Empty;
		if (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1) {
			error = $"Unknown option '{arg}'.";
			return false;
		}
		if (!string.IsNullOrEmpty(opts.InputPath)) {
			error = $"Unexpected extra input '{arg}'. Run accepts a single input file.";
			return false;
		}
		opts.InputPath = arg;
		return true;
	}

	private static bool TryParseTicks(string[] args, ref int i, RunArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, "--ticks", out string ticksRaw, out error)) return false;
		if (!int.TryParse(ticksRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ticks) || ticks <= 0) {
			error = $"Invalid --ticks value '{ticksRaw}'.";
			return false;
		}
		opts.Ticks = ticks;
		return true;
	}

	private static bool TryParseInclude(string[] args, ref int i, string arg, RunArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, arg, out string dir, out error)) return false;
		opts.IncludeDirs.Add(dir);
		return true;
	}

	private static bool TryParseChip(string[] args, ref int i, RunArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, "--chip", out string chip, out error)) return false;
		if (!Ic10ChipProfile.TryParse(chip, out Ic10ChipProfile profile)) {
			error = $"Unknown chip profile '{chip}'.";
			return false;
		}
		opts.Profile = profile;
		return true;
	}

	private static bool TryParseDeviceInput(string[] args, ref int i, RunArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, "--device", out string spec, out error)) return false;
		int colon = spec.IndexOf(':');
		int eq = spec.IndexOf('=');
		if (colon <= 0 || eq <= colon + 1 || eq >= spec.Length - 1) {
			error = $"Expected --device d0:Property=Value, got '{spec}'.";
			return false;
		}
		string dev = spec.Substring(0, colon);
		string prop = spec.Substring(colon + 1, eq - colon - 1);
		string valText = spec.Substring(eq + 1);
		if (!double.TryParse(valText, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)) {
			error = $"Invalid numeric device value '{valText}'.";
			return false;
		}
		opts.DeviceInputs.Add((dev, prop, val));
		return true;
	}
}
