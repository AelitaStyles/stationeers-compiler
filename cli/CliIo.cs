// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;

namespace Stationeers.Compiler.Cli;

/// <summary>
/// Shared CLI helpers for reading sources and resolving <c>#include</c> paths on disk.
/// </summary>
internal static class CliIo {
	/// <summary>Reads source text from a file path or from stdin when <paramref name="path"/> is <c>-</c>.</summary>
	public static bool TryReadSource(string path, out string source, out string displayName, out string error) {
		source = string.Empty;
		displayName = path;
		error = string.Empty;

		if (path == "-") {
			displayName = "<stdin>";
			source = Console.In.ReadToEnd();
			return true;
		}
		if (!File.Exists(path)) {
			error = $"File not found: {path}";
			return false;
		}

		try {
			source = File.ReadAllText(path);
		} catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
			error = $"Could not read '{path}': {ex.Message}";
			return false;
		}
		displayName = path;
		return true;
	}

	/// <summary>Creates a filesystem <c>#include</c> resolver searching the source file's folder and any <c>-I</c> directories.</summary>
	public static Func<string, string> CreateIncludeResolver(string sourcePath, IReadOnlyList<string> includeDirs) {
		List<string> searchRoots = new();
		if (!string.IsNullOrEmpty(sourcePath) && sourcePath != "-") {
			string dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
			if (!string.IsNullOrEmpty(dir)) {
				searchRoots.Add(dir);
			}
		}
		if (includeDirs != null) {
			for (int i = 0; i < includeDirs.Count; i++) {
				searchRoots.Add(includeDirs[i]);
			}
		}
		return target => ResolveIncludeFromDisk(target, searchRoots);
	}

	private static string ResolveIncludeFromDisk(string target, List<string> searchRoots) {
		if (string.IsNullOrWhiteSpace(target)) return null;
		string trimmed = target.Trim().Trim('"');
		for (int i = 0; i < searchRoots.Count; i++) {
			string direct = Path.Combine(searchRoots[i], trimmed);
			if (File.Exists(direct)) return File.ReadAllText(direct);
			if (!trimmed.EndsWith(".ic10", StringComparison.OrdinalIgnoreCase)) {
				string withExt = direct + ".ic10";
				if (File.Exists(withExt)) return File.ReadAllText(withExt);
			}
		}
		return null;
	}

	/// <summary>Consumes the next argument value for an option flag.</summary>
	public static bool TryTakeValue(string[] args, ref int index, string flag, out string value, out string error) {
		error = string.Empty;
		value = string.Empty;
		if (index + 1 >= args.Length) {
			error = $"Option '{flag}' requires a value.";
			return false;
		}
		index++;
		value = args[index];
		return true;
	}
}
