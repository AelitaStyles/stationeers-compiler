// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Stationeers.Compiler.Cli;

/// <summary>Implements the <c>ic10c compile</c> subcommand.</summary>
internal static class CompileCommand {
	private sealed class CompileArgs {
		public string InputPath { get; set; }
		public string OutputPath { get; set; }
		public bool Minify { get; set; } = true;
		public bool Aggressive { get; set; } = true;
		public bool PrintStats { get; set; }
		public bool PrintSourceMap { get; set; }
		public Ic10ChipProfile Profile { get; set; } = Ic10ChipProfile.Vanilla;
		public int? MaxLinesOverride { get; set; }
		public int? MaxStackOverride { get; set; }
		public int? MaxOpsOverride { get; set; }
		public List<string> IncludeDirs { get; } = new();
	}

	public static int Execute(string[] args) {
		if (!TryParseArgs(args, out CompileArgs opts, out string parseError)) {
			Console.Error.WriteLine(parseError);
			return 2;
		}
		if (string.IsNullOrEmpty(opts.InputPath)) {
			Console.Error.WriteLine("Usage: ic10c compile <file|-> [-o <out>] [--no-minify] [--fast] [--chip <name>] [-I <dir>] [--stats] [--sourcemap]");
			return 2;
		}
		if (!CliIo.TryReadSource(opts.InputPath, out string source, out string displayName, out string readErr)) {
			Console.Error.WriteLine(readErr);
			return 1;
		}

		Func<string, string> resolver = CliIo.CreateIncludeResolver(opts.InputPath, opts.IncludeDirs);
		Ic10CompileResult result = Ic10Compiler.Compile(
			source,
			displayName,
			minify: opts.Minify,
			includeResolver: resolver,
			aggressive: opts.Aggressive,
			targetMaxLines: opts.MaxLinesOverride ?? opts.Profile.MaxLines,
			targetStackSize: opts.MaxStackOverride ?? opts.Profile.StackSize,
			targetOpsPerTick: opts.MaxOpsOverride ?? opts.Profile.OpsPerTick
		);

		if (!result.Success) {
			Console.Error.WriteLine($"compile error: {result.ErrorMessage}");
			return 1;
		}

		try {
			WriteOutput(opts, source, result);
		} catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
			Console.Error.WriteLine($"Could not write '{opts.OutputPath}': {ex.Message}");
			return 1;
		}
		return 0;
	}

	private static void WriteOutput(CompileArgs opts, string source, Ic10CompileResult result) {
		if (!string.IsNullOrEmpty(opts.OutputPath)) {
			File.WriteAllText(opts.OutputPath, result.Code + "\n");
		} else {
			Console.WriteLine(result.Code);
		}

		if (opts.PrintStats) {
			int rawLines = Ic10SyntaxHighlighter.CountLines(source);
			Console.Error.WriteLine(
				$"stats [{opts.Profile.Name}]: {rawLines} -> {result.LineCount} lines, {result.ByteCount} bytes, ~{result.EstimatedMaxOpsPerTick} max ops/tick"
			);
		}

		if (opts.PrintSourceMap && result.SourceMap != null) {
			for (int i = 0; i < result.LineCount; i++) {
				if (result.SourceMap.TryResolve(i, out Ic10SourceLocation loc)) {
					Console.Error.WriteLine($"  out L{i + 1} <- {loc}");
				}
			}
		}
	}

	private static bool TryParseArgs(string[] args, out CompileArgs opts, out string error) {
		opts = new CompileArgs();
		error = string.Empty;

		for (int i = 0; i < args.Length; i++) {
			string arg = args[i];
			if (!TryHandleFlag(args, ref i, arg, opts, out error)) {
				return false;
			}
		}
		return true;
	}

	private static bool TryHandleFlag(string[] args, ref int i, string arg, CompileArgs opts, out string error) {
		error = string.Empty;
		if (TryHandleToggleFlag(arg, opts)) return true;
		if (TryHandleValueFlag(args, ref i, arg, opts, out bool matched, out error)) {
			if (matched) return true;
		} else {
			return false;
		}
		if (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1) {
			error = $"Unknown option '{arg}'.";
			return false;
		}
		if (!string.IsNullOrEmpty(opts.InputPath)) {
			error = $"Unexpected extra input '{arg}'. Compile accepts a single input file.";
			return false;
		}
		opts.InputPath = arg;
		return true;
	}

	private static bool TryHandleToggleFlag(string arg, CompileArgs opts) {
		switch (arg) {
			case "--no-minify": opts.Minify = false; return true;
			case "--fast": opts.Aggressive = false; return true;
			case "--stats": opts.PrintStats = true; return true;
			case "--sourcemap": opts.PrintSourceMap = true; return true;
			default: return false;
		}
	}

	private static bool TryHandleValueFlag(string[] args, ref int i, string arg, CompileArgs opts, out bool matched, out string error) {
		matched = true;
		error = string.Empty;
		if (arg == "-o" || arg == "--output") return TryTakeAndAssign(args, ref i, arg, v => opts.OutputPath = v, out error);
		if (arg == "-I" || arg == "--include") return TryTakeAndAssign(args, ref i, arg, v => opts.IncludeDirs.Add(v), out error);
		if (arg == "--chip") return TryParseChipFlag(args, ref i, opts, out error);
		if (arg == "--max-lines") return TryParseIntFlag(args, ref i, arg, v => opts.MaxLinesOverride = v, out error);
		if (arg == "--max-stack") return TryParseIntFlag(args, ref i, arg, v => opts.MaxStackOverride = v, out error);
		if (arg == "--max-ops") return TryParseIntFlag(args, ref i, arg, v => opts.MaxOpsOverride = v, out error);
		matched = false;
		return true;
	}

	private static bool TryTakeAndAssign(string[] args, ref int i, string arg, Action<string> assign, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, arg, out string val, out error)) return false;
		assign(val);
		return true;
	}

	private static bool TryParseChipFlag(string[] args, ref int i, CompileArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, "--chip", out string chipName, out error)) return false;
		if (!Ic10ChipProfile.TryParse(chipName, out Ic10ChipProfile profile)) {
			error = $"Unknown chip profile '{chipName}'. Valid: vanilla, ic08, ic10, ic8s, ic20, ic1s, ic2s, ic1x.";
			return false;
		}
		opts.Profile = profile;
		return true;
	}

	private static bool TryParseIntFlag(string[] args, ref int i, string flag, Action<int> assign, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, flag, out string raw, out error)) return false;
		if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) || val <= 0) {
			error = $"Option '{flag}' expects a positive integer, got '{raw}'.";
			return false;
		}
		assign(val);
		return true;
	}
}
