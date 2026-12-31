// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Stationeers.Compiler.Cli;

/// <summary>Implements the <c>ic10c lint</c> subcommand.</summary>
internal static class LintCommand {
	private sealed class LintArgs {
		public List<string> Inputs { get; } = new();
		public List<string> IncludeDirs { get; } = new();
		public Ic10ChipProfile Profile { get; set; } = Ic10ChipProfile.Vanilla;
		public bool JsonOutput { get; set; }
		public bool Strict { get; set; }
		public bool AllowLongStrings { get; set; }
	}

	public static int Execute(string[] args) {
		if (!TryParseArgs(args, out LintArgs opts, out string parseError)) {
			Console.Error.WriteLine(parseError);
			return 2;
		}
		if (opts.Inputs.Count == 0) {
			Console.Error.WriteLine("Usage: ic10c lint <file...|-> [--chip <name>] [-I <dir>] [--vt10] [--json] [--strict]");
			return 2;
		}

		List<Ic10Diagnostic> allDiagnostics = new();
		for (int i = 0; i < opts.Inputs.Count; i++) {
			if (!CliIo.TryReadSource(opts.Inputs[i], out string source, out string displayName, out string readErr)) {
				Console.Error.WriteLine(readErr);
				return 1;
			}
			Func<string, string> resolver = CliIo.CreateIncludeResolver(opts.Inputs[i], opts.IncludeDirs);
			allDiagnostics.AddRange(Ic10Linter.Lint(source, displayName, opts.Profile, resolver, allowLongStrings: opts.AllowLongStrings));
		}

		EmitDiagnostics(allDiagnostics, opts.JsonOutput);
		return ComputeExitCode(allDiagnostics, opts.Strict);
	}

	private static void EmitDiagnostics(List<Ic10Diagnostic> diagnostics, bool json) {
		if (json) {
			string payload = JsonSerializer.Serialize(diagnostics, new JsonSerializerOptions { WriteIndented = true });
			Console.WriteLine(payload);
			return;
		}
		for (int i = 0; i < diagnostics.Count; i++) {
			Console.WriteLine(diagnostics[i].ToString());
		}
	}

	private static int ComputeExitCode(List<Ic10Diagnostic> diagnostics, bool strict) {
		for (int i = 0; i < diagnostics.Count; i++) {
			if (diagnostics[i].Severity == Ic10DiagnosticSeverity.Error) return 1;
			if (strict && diagnostics[i].Severity == Ic10DiagnosticSeverity.Warning) return 1;
		}
		return 0;
	}

	private static bool TryParseArgs(string[] args, out LintArgs opts, out string error) {
		opts = new LintArgs();
		error = string.Empty;
		for (int i = 0; i < args.Length; i++) {
			string arg = args[i];
			if (!TryHandleFlag(args, ref i, arg, opts, out error)) {
				return false;
			}
		}
		return true;
	}

	private static bool TryHandleFlag(string[] args, ref int i, string arg, LintArgs opts, out string error) {
		error = string.Empty;
		if (arg == "--json") { opts.JsonOutput = true; return true; }
		if (arg == "--strict") { opts.Strict = true; return true; }
		if (arg == "--vt10") { opts.AllowLongStrings = true; return true; }
		if (arg == "-I" || arg == "--include") return TryParseInclude(args, ref i, arg, opts, out error);
		if (arg == "--chip") return TryParseChip(args, ref i, opts, out error);
		if (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1) {
			error = $"Unknown option '{arg}'.";
			return false;
		}
		opts.Inputs.Add(arg);
		return true;
	}

	private static bool TryParseInclude(string[] args, ref int i, string arg, LintArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, arg, out string dir, out error)) return false;
		opts.IncludeDirs.Add(dir);
		return true;
	}

	private static bool TryParseChip(string[] args, ref int i, LintArgs opts, out string error) {
		if (!CliIo.TryTakeValue(args, ref i, "--chip", out string name, out error)) return false;
		if (!Ic10ChipProfile.TryParse(name, out Ic10ChipProfile profile)) {
			error = $"Unknown chip profile '{name}'.";
			return false;
		}
		opts.Profile = profile;
		return true;
	}
}
