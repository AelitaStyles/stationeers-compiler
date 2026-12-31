// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;

namespace Stationeers.Compiler.Cli;

/// <summary>
/// Entry point for the <c>ic10c</c> standalone IC10 compiler, linter, reference VM runner, and LSP server.
/// </summary>
public static class Program {
	public static int Main(string[] args) {
		if (args == null || args.Length == 0) {
			PrintUsage();
			return 0;
		}

		string cmd = args[0].ToLowerInvariant();
		string[] rest = SliceArgs(args, 1);
		return cmd switch {
			"compile" => CompileCommand.Execute(rest),
			"lint" => LintCommand.Execute(rest),
			"run" => RunCommand.Execute(rest),
			"lsp" => LspServer.RunStdio(rest),
			"help" or "-h" or "--help" => PrintUsage(),
			"--version" or "-v" => PrintVersion(),
			_ => UnknownCommand(args[0])
		};
	}

	private static string[] SliceArgs(string[] args, int start) {
		string[] result = new string[args.Length - start];
		Array.Copy(args, start, result, 0, result.Length);
		return result;
	}

	private static int UnknownCommand(string command) {
		Console.Error.WriteLine($"Unknown command '{command}'. Run 'ic10c --help' for usage.");
		return 2;
	}

	private static int PrintVersion() {
		Console.WriteLine("ic10c (stationeers-compiler) 0.1.0");
		return 0;
	}

	private static int PrintUsage() {
		Console.WriteLine("ic10c - Stationeers IC10 compiler, linter, VM, and LSP");
		Console.WriteLine();
		Console.WriteLine("Commands:");
		Console.WriteLine("  compile <file|-> [options]   Preprocess and optimise IC10");
		Console.WriteLine("  lint <file...|-> [options]   Check syntax, labels, and chip limits");
		Console.WriteLine("  run <file|-> [options]       Run in reference VM (--verify checks optimisation)");
		Console.WriteLine("  lsp [options]                Run LSP server on stdio");
		Console.WriteLine();
		Console.WriteLine("Options:");
		Console.WriteLine("  --chip <name>    vanilla, ic08, ic10, ic8s, ic20, ic1s, ic2s, ic1x");
		Console.WriteLine("  --vt10           Opt-in to VT10 long STR(\"...\") literals (up to 256 chars)");
		Console.WriteLine("  -I <dir>         Add #include search directory");
		return 0;
	}
}
