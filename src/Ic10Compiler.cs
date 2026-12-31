// Copyright (c) 2026 Aelita Styles
// IC10 minification concepts adapted from StationeersIC10Editor by aproposmath (MIT License)
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Stationeers.Compiler;

/// <summary>Original source file and 1-based line number for an emitted IC10 output line.</summary>
public readonly struct Ic10SourceLocation {
	public readonly string File;
	public readonly int Line;

	public Ic10SourceLocation(string file, int line) {
		File = file ?? string.Empty;
		Line = line;
	}

	/// <inheritdoc />
	public override string ToString() => string.IsNullOrEmpty(File) ? $"L{Line}" : $"{File}:{Line}";
}

/// <summary>Maps 0-based emitted IC10 chip line numbers back to their original source file and 1-based line.</summary>
public sealed class Ic10SourceMap {
	private readonly List<Ic10SourceLocation> _lines;

	public Ic10SourceMap() {
		_lines = new List<Ic10SourceLocation>();
	}

	public Ic10SourceMap(List<Ic10SourceLocation> lines) {
		_lines = lines ?? new List<Ic10SourceLocation>();
	}

	/// <summary>Appends a source mapping for the next emitted 0-based output line.</summary>
	public void AddMapping(Ic10SourceLocation location) => _lines.Add(location);

	/// <summary>Resolves a 0-based chip error line index to its original source location.</summary>
	public bool TryResolve(int zeroBasedOutputLine, out Ic10SourceLocation location) {
		if (zeroBasedOutputLine >= 0 && zeroBasedOutputLine < _lines.Count) {
			location = _lines[zeroBasedOutputLine];
			return true;
		}
		location = default;
		return false;
	}
}

/// <summary>Result of preprocessing and optionally optimising an IC10 script.</summary>
public sealed class Ic10CompileResult {
	public bool Success { get; set; }
	public string ErrorMessage { get; set; } = string.Empty;
	public string Code { get; set; } = string.Empty;
	public int LineCount { get; set; }
	public int ByteCount { get; set; }
	/// <summary>Worst-case acyclic instruction count between <c>yield</c>/<c>sleep</c> boundaries.</summary>
	public int EstimatedMaxOpsPerTick { get; set; }
	public Ic10SourceMap SourceMap { get; set; }
}

/// <summary>
/// Multi-pass optimising IC10 compiler driver with fast-preview vs full-export modes and
/// a hard 1024-line / 32768-byte guardrail for modded chips.
/// </summary>
public static class Ic10Compiler {
	public const int MaxOptimisedLines = 1024;
	public const int MaxRawInputBytes = 131072;
	private const int MaxFixedPointIterations = 6;

	/// <summary>
	/// Expands <c>#include</c> directives and optionally runs the optimising compiler pipeline on
	/// <paramref name="source"/> using the limits defined by <paramref name="profile"/>.
	/// </summary>
	public static Ic10CompileResult Compile(
		string source,
		string rootFileName,
		bool minify,
		Ic10ChipProfile profile,
		Func<string, string> includeResolver = null,
		Func<string, int?> enumResolver = null,
		bool aggressive = true
	) {
		Ic10ChipProfile target = profile ?? Ic10ChipProfile.Vanilla;
		return Compile(
			source,
			rootFileName,
			minify,
			includeResolver,
			enumResolver,
			aggressive,
			target.MaxLines,
			target.StackSize,
			target.OpsPerTick
		);
	}

	/// <summary>
	/// Expands <c>#include</c> directives and optionally runs the optimising compiler pipeline on
	/// <paramref name="source"/>. Set <paramref name="aggressive"/> to <c>false</c> for instant
	/// live-typing previews and <c>true</c> for full export optimisation.
	/// </summary>
	public static Ic10CompileResult Compile(
		string source,
		string rootFileName,
		bool minify,
		Func<string, string> includeResolver = null,
		Func<string, int?> enumResolver = null,
		bool aggressive = true,
		int targetMaxLines = 128,
		int targetStackSize = 512,
		int targetOpsPerTick = 128
	) {
		if (!Ic10Preprocessor.Expand(source, rootFileName, includeResolver, out List<Ic10Preprocessor.RawLine> expanded, out string error)) {
			return new Ic10CompileResult {
				Success = false,
				ErrorMessage = error
			};
		}

		if (!minify) {
			Ic10Program unminProg = Ic10Preprocessor.LowerToIr(expanded);
			Ic10CompileResult unminRes = BuildUnminifiedResult(expanded);
			unminRes.EstimatedMaxOpsPerTick = Ic10Cfg.EstimateMaxOpsBetweenYields(unminProg);
			return unminRes;
		}

		Ic10Program program = Ic10Preprocessor.LowerToIr(expanded);

		// Hard guardrail: allow heavily commented raw source up to 128 KB and lowered IR up to max(1024, 2 * targetMaxLines).
		int inputBytes = Encoding.UTF8.GetByteCount(source ?? string.Empty);
		int irLineLimit = Math.Min(2048, Math.Max(MaxOptimisedLines, targetMaxLines * 2));
		if (program.Instructions.Count > irLineLimit || inputBytes > MaxRawInputBytes) {
			Ic10CompileResult linear = Ic10CodeGen.Emit(program, enumResolver);
			linear.EstimatedMaxOpsPerTick = Ic10Cfg.EstimateMaxOpsBetweenYields(program);
			return linear;
		}

		RunFixedPointPasses(program, aggressive, targetMaxLines, targetStackSize);

		if (aggressive) {
			RunAggressiveBackend(program, targetMaxLines, targetOpsPerTick);
		}

		Ic10CompileResult result = Ic10CodeGen.Emit(program, enumResolver);
		result.EstimatedMaxOpsPerTick = Ic10Cfg.EstimateMaxOpsBetweenYields(program);
		return result;
	}

	/// <summary>Iterates core optimisation passes until convergence or the iteration cap.</summary>
	private static void RunFixedPointPasses(Ic10Program program, bool aggressive, int targetMaxLines, int targetStackSize) {
		int maxIters = aggressive ? MaxFixedPointIterations : 3;
		for (int iter = 0; iter < maxIters; iter++) {
			bool changed = RunSingleFixedPointIteration(program, aggressive, targetMaxLines, targetStackSize);
			if (!changed) break;
		}
	}

	/// <summary>Runs one fixed-point iteration of CFG, SSA, dataflow, peephole, and transform passes.</summary>
	private static bool RunSingleFixedPointIteration(Ic10Program program, bool aggressive, int targetMaxLines, int targetStackSize) {
		bool changed = Ic10Cfg.PruneUnreachable(program);
		if (aggressive) {
			changed |= Ic10SsaPasses.Run(program);
		}
		changed |= Ic10DataflowPasses.Run(program);
		changed |= Ic10PeepholePasses.Run(program);
		changed |= Ic10CfgPasses.Run(program);
		changed |= aggressive
			? Ic10TransformPasses.Run(program, targetMaxLines, targetStackSize)
			: Ic10RegisterAllocator.Run(program);
		return changed;
	}

	/// <summary>Runs post-convergence outlining and aggressive register allocation.</summary>
	private static void RunAggressiveBackend(Ic10Program program, int targetMaxLines, int targetOpsPerTick) {
		if (Ic10CfgPasses.OutlineRepeatedBlocks(program, targetMaxLines, targetOpsPerTick)) {
			Ic10Cfg.PruneUnreachable(program);
			Ic10CfgPasses.RemoveUnusedLabels(program);
		}
		Ic10RegisterAllocator.RunAggressiveBackend(program, targetMaxLines);
	}

	/// <summary>Emits expanded lines without minification while recording the 1:1 source map.</summary>
	private static Ic10CompileResult BuildUnminifiedResult(List<Ic10Preprocessor.RawLine> expanded) {
		StringBuilder sb = new();
		List<Ic10SourceLocation> map = new(expanded.Count);

		for (int i = 0; i < expanded.Count; i++) {
			if (i > 0) sb.Append('\n');
			sb.Append(expanded[i].RawText);
			map.Add(expanded[i].Origin);
		}

		string code = sb.ToString();
		return new Ic10CompileResult {
			Success = true,
			Code = code,
			LineCount = expanded.Count,
			ByteCount = Encoding.UTF8.GetByteCount(code),
			SourceMap = new Ic10SourceMap(map)
		};
	}
}
