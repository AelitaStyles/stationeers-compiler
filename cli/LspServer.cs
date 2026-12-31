// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;

namespace Stationeers.Compiler.Cli;

/// <summary>Runs <see cref="LspSession"/> over standard input and output.</summary>
internal static class LspServer {
	public static int RunStdio(string[] args) {
		if (!TryParseArgs(args, out Ic10ChipProfile profile, out List<string> includeDirs, out bool allowLongStrings, out string error)) {
			Console.Error.WriteLine(error);
			return 2;
		}

		using Stream input = Console.OpenStandardInput();
		using Stream output = Console.OpenStandardOutput();
		LspSession session = new(json => LspTransport.WriteMessage(output, json), profile, includeDirs, allowLongStrings);

		while (!session.ExitRequested) {
			string msg = LspTransport.ReadMessage(input);
			if (msg == null) break;
			session.HandleRawJson(msg);
		}
		return session.ShutdownRequested ? 0 : 1;
	}

	private static bool TryParseArgs(
		string[] args,
		out Ic10ChipProfile profile,
		out List<string> includeDirs,
		out bool allowLongStrings,
		out string error
	) {
		profile = Ic10ChipProfile.Vanilla;
		includeDirs = new List<string>();
		allowLongStrings = false;
		error = string.Empty;
		if (args == null) return true;

		for (int i = 0; i < args.Length; i++) {
			if (!TryHandleFlag(args, ref i, ref profile, includeDirs, ref allowLongStrings, out error)) {
				return false;
			}
		}
		return true;
	}

	private static bool TryHandleFlag(
		string[] args,
		ref int i,
		ref Ic10ChipProfile profile,
		List<string> includeDirs,
		ref bool allowLongStrings,
		out string error
	) {
		string arg = args[i];
		error = string.Empty;
		if (arg == "--vt10") {
			allowLongStrings = true;
			return true;
		}
		if (arg == "-I" || arg == "--include") {
			if (!CliIo.TryTakeValue(args, ref i, arg, out string dir, out error)) return false;
			includeDirs.Add(dir);
			return true;
		}
		if (arg == "--chip") {
			if (!CliIo.TryTakeValue(args, ref i, arg, out string chip, out error)) return false;
			if (!Ic10ChipProfile.TryParse(chip, out profile)) {
				error = $"Unknown chip profile '{chip}'.";
				return false;
			}
			return true;
		}
		error = $"Unknown option '{arg}'.";
		return false;
	}
}
